using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nothing;

internal sealed record HubModel(string Id, long Downloads, bool Gated, string? Architecture, int Context, string? Task);

internal sealed record HubFile(string Path, long Size, string? Sha256, string Url)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

internal sealed record HubVariant(HubFile Weights, HubFile? Projector, string Quantization)
{
    public long Size => Weights.Size + (Projector?.Size ?? 0);
}

internal enum ModelFit { Good, Slow, TooLarge }

internal readonly record struct TransferProgress(long Received, long Total);

internal static partial class HuggingFace
{
    private const string Host = "https://huggingface.co";
    private static readonly HttpClient Client = CreateClient();
    private static readonly string[] ChatTasks = ["text-generation", "image-text-to-text", "any-to-any", "conversational"];
    private static readonly string[] Preferred =
        ["Q4_K_M", "UD-Q4_K_XL", "Q4_K_S", "Q4_0", "IQ4_XS", "Q5_K_M", "Q3_K_M", "UD-Q3_K_XL", "Q8_0"];

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(20),
            AutomaticDecompression = DecompressionMethods.None,
        }) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Nothing-ModelLibrary/1.0");
        return client;
    }

    public static async Task<HubModel[]> SearchAsync(string query, Func<string, bool> supported, CancellationToken cancellation)
    {
        query = query.Trim();
        if (RepoId(query) is { } id)
            return await ModelAsync(id, cancellation).ConfigureAwait(false) is { } exact && IsChatModel(exact, supported) ? [exact] : [];

        const string expand = "&expand[]=gguf&expand[]=gated&expand[]=downloads&expand[]=pipeline_tag";
        using JsonDocument document = await JsonAsync(
            $"{Host}/api/models?filter=gguf&sort=downloads&direction=-1&limit=60&search={Uri.EscapeDataString(query)}{expand}", cancellation).ConfigureAwait(false);
        return document.RootElement.EnumerateArray().Select(Parse).OfType<HubModel>()
            .Where(model => IsChatModel(model, supported)).Take(24).ToArray();
    }

    public static async Task<HubModel?> ModelAsync(string id, CancellationToken cancellation)
    {
        try
        {
            using JsonDocument document = await JsonAsync($"{Host}/api/models/{id}", cancellation).ConfigureAwait(false);
            return Parse(document.RootElement);
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized) { return null; }
    }

    public static async Task<HubFile[]> FilesAsync(string id, CancellationToken cancellation)
    {
        using JsonDocument document = await JsonAsync($"{Host}/api/models/{id}/tree/main?recursive=true", cancellation).ConfigureAwait(false);
        return ParseFiles(id, document.RootElement);
    }

    internal static HubFile[] ParseFiles(string id, JsonElement root)
    {
        var files = new List<HubFile>();
        foreach (JsonElement entry in root.EnumerateArray())
        {
            if (!entry.TryGetProperty("path", out JsonElement path) || path.GetString() is not { Length: > 0 } name ||
                !entry.TryGetProperty("size", out JsonElement size) || !size.TryGetInt64(out long bytes) || bytes <= 0) continue;
            string? sha = entry.TryGetProperty("lfs", out JsonElement lfs) && lfs.TryGetProperty("oid", out JsonElement oid) ? oid.GetString() : null;
            string url = $"{Host}/{id}/resolve/main/{string.Join('/', name.Split('/').Select(Uri.EscapeDataString))}";
            files.Add(new(name, bytes, sha, url));
        }
        return files.ToArray();
    }

    internal static HubModel? Parse(JsonElement entry)
    {
        if (!entry.TryGetProperty("id", out JsonElement idValue) || idValue.GetString() is not { } id || RepoId(id) is null) return null;
        long downloads = entry.TryGetProperty("downloads", out JsonElement count) && count.TryGetInt64(out long value) ? value : 0;
        bool gated = entry.TryGetProperty("gated", out JsonElement gate) && gate.ValueKind is JsonValueKind.True or JsonValueKind.String;
        string? task = entry.TryGetProperty("pipeline_tag", out JsonElement tag) ? tag.GetString() : null;
        string? architecture = null;
        int context = 0;
        if (entry.TryGetProperty("gguf", out JsonElement gguf) && gguf.ValueKind == JsonValueKind.Object)
        {
            architecture = gguf.TryGetProperty("architecture", out JsonElement arch) ? arch.GetString() : null;
            if (gguf.TryGetProperty("context_length", out JsonElement length) && length.TryGetInt64(out long tokens))
                context = (int)Math.Clamp(tokens, 0, int.MaxValue);
        }
        return new(id, downloads, gated, architecture, context, task);
    }

    internal static bool IsChatModel(HubModel model, Func<string, bool> supported) =>
        model.Architecture is { } architecture
            ? supported(architecture) && (model.Task is null || ChatTasks.Contains(model.Task))
            : ChatTasks.Contains(model.Task);

    /// <summary>Accepts "owner/name" or a pasted huggingface.co link.</summary>
    internal static string? RepoId(string text)
    {
        text = text.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out Uri? link))
        {
            if (link.Host is not ("huggingface.co" or "www.huggingface.co" or "hf.co")) return null;
            string[] parts = link.AbsolutePath.Trim('/').Split('/');
            text = parts.Length >= 2 ? parts[0] + "/" + parts[1] : "";
        }
        return Repo().IsMatch(text) && !text.Contains("..") ? text : null;
    }

    public static HubVariant[] Variants(IEnumerable<HubFile> files)
    {
        HubFile[] weights = files.Where(file => file.Name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)).ToArray();
        HubFile? projector = weights.Where(IsProjector)
            .OrderBy(file => file.Name.Contains("BF16", StringComparison.OrdinalIgnoreCase) ? 1
                : file.Name.Contains("F16", StringComparison.OrdinalIgnoreCase) ? 0
                : file.Name.Contains("Q8", StringComparison.OrdinalIgnoreCase) ? 2 : 3)
            .FirstOrDefault();
        return weights.Where(file => !IsProjector(file) && !Unusable().IsMatch(file.Path))
            .Select(file => new HubVariant(file, projector, Quant().Match(file.Name) is { Success: true } match ? match.Value.ToUpperInvariant() : "GGUF"))
            .OrderBy(variant => variant.Size).ToArray();
    }

    private static bool IsProjector(HubFile file) => file.Name.Contains("mmproj", StringComparison.OrdinalIgnoreCase);

    public static ModelFit Fit(long bytes, SystemHardwareInfo.HardwareProfile hardware)
    {
        double needed = bytes * 1.1 + 600e6;
        if (hardware.BestGpuFreeMiB * 1048576.0 >= needed) return ModelFit.Good;
        if (needed <= Math.Min(hardware.TotalRamBytes * 0.5, 7e9)) return ModelFit.Good;
        return needed <= hardware.TotalRamBytes * 0.75 ? ModelFit.Slow : ModelFit.TooLarge;
    }

    public static HubVariant? Recommend(HubVariant[] variants, SystemHardwareInfo.HardwareProfile hardware)
    {
        static int Rank(HubVariant variant) => Array.IndexOf(Preferred, variant.Quantization) is >= 0 and var index ? index : Preferred.Length;
        return variants.OrderBy(variant => Fit(variant.Size, hardware)).ThenBy(Rank).ThenBy(variant => variant.Size).FirstOrDefault();
    }

    /// <summary>Downloads to a .part file, resumes after interruptions, and only publishes a file that passes its checks.</summary>
    public static async Task DownloadAsync(HubFile file, string destination, Action<long> received, CancellationToken cancellation)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination) && (file.Size <= 0 || new FileInfo(destination).Length == file.Size))
        {
            received(new FileInfo(destination).Length);
            return;
        }
        string partial = destination + ".part";
        int failures = 0;
        while (true)
        {
            long start = File.Exists(partial) ? new FileInfo(partial).Length : 0;
            if (file.Size > 0 && start > file.Size) { File.Delete(partial); start = 0; }
            if (file.Size > 0 && start == file.Size) break;
            long position = start;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
                if (start > 0) request.Headers.Range = new RangeHeaderValue(start, null);
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                stall.CancelAfter(TimeSpan.FromSeconds(60));
                using HttpResponseMessage response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.StatusCode != HttpStatusCode.PartialContent) position = 0;
                await using Stream source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                await using var output = new FileStream(partial, position == 0 ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.Read, 1 << 20, useAsync: true);
                byte[] buffer = new byte[1 << 18];
                int read;
                while (true)
                {
                    stall.CancelAfter(TimeSpan.FromSeconds(60));
                    if ((read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) == 0) break;
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                    position += read;
                    received(position);
                }
                if (file.Size <= 0 || position == file.Size) break;
                throw new IOException("The connection closed early.");
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new InvalidOperationException("The author requires you to accept their terms on Hugging Face, so this model can't be downloaded here.", error);
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.NotFound)
            {
                throw new InvalidOperationException("This file is no longer on Hugging Face.", error);
            }
            catch (Exception error) when (!cancellation.IsCancellationRequested && !IsDiskFull(error) &&
                error is HttpRequestException or IOException or OperationCanceledException)
            {
                failures = position > start ? 1 : failures + 1;
                if (failures >= 6) throw new IOException("The download keeps failing. Check your connection and try again; it will continue where it stopped.", error);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(20, 1 << failures)), cancellation).ConfigureAwait(false);
            }
        }

        if (file.Sha256 is { } expected)
        {
            await using (FileStream stream = File.OpenRead(partial))
                if (!Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                    expected = "";
            if (expected.Length == 0)
            {
                File.Delete(partial);
                throw new InvalidDataException("The downloaded file was damaged and has been removed. Try again.");
            }
        }
        File.Move(partial, destination, overwrite: true);
    }

    public static async Task<long> SizeAsync(string url, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        using HttpResponseMessage response = await Client.SendAsync(request, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return response.Content.Headers.ContentLength ?? 0;
    }

    private static bool IsDiskFull(Exception error) => error is IOException && (error.HResult & 0xFFFF) is 112 or 39;

    private static async Task<JsonDocument> JsonAsync(string url, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            using HttpResponseMessage response = await Client.GetAsync(url, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new HttpRequestException("Hugging Face took too long to respond.");
        }
    }

    /// <summary>Asks the bundled llama.cpp which model architectures it can load.</summary>
    public static Func<string, bool> EngineSupport(string server)
    {
        byte[] library = [];
        string path = Path.Combine(Path.GetDirectoryName(server)!, "llama.dll");
        try { if (File.Exists(path)) library = File.ReadAllBytes(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return architecture => library.Length == 0 ||
            library.AsSpan().IndexOf(Encoding.ASCII.GetBytes("\0" + architecture + "\0")) >= 0;
    }

    [GeneratedRegex(@"^[A-Za-z0-9][\w.-]*/[A-Za-z0-9][\w.-]*$")] private static partial Regex Repo();
    [GeneratedRegex(@"(?:UD-)?I?Q\d(?:_[A-Z0-9]+)*|BF16|F16|F32", RegexOptions.IgnoreCase)] private static partial Regex Quant();
    [GeneratedRegex(@"-\d{5}-of-\d{5}|imatrix|(?:^|[-_./])(?:mtp|draft|dflash|eagle3?)(?:[-_./]|$)|Q4_0_\d_\d", RegexOptions.IgnoreCase)] private static partial Regex Unusable();
}
