using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nothing;

internal sealed record PinnedAsset(string Name, string Url, string Sha256, string? Category, string? Target)
{
    public HubFile File => new(Name, 0, Sha256, Url);
}

/// <summary>Adds and removes the models stored in this installation's Models folder.</summary>
internal sealed class ModelLibrary(AppPaths paths)
{
    internal const int LastSlot = 98;
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private readonly object _catalogLock = new();

    public string CatalogFile => Path.Combine(paths.Models, "models.json");
    public string Speech => Path.Combine(paths.Models, "stt");
    public string ImageEngine => Path.Combine(paths.Models, "Images", "Engine");

    public string FileFor(HubModel model, HubFile file) =>
        Path.Combine(paths.Models, model.Id.Replace("/", "--"), Path.GetFileName(file.Name));

    public void RequireSpace(long bytes)
    {
        Directory.CreateDirectory(paths.Models);
        long free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(paths.Models))!).AvailableFreeSpace;
        if (free < bytes + 1_000_000_000)
            throw new IOException($"Not enough disk space. This needs {bytes / 1e9:0.0} GB plus 1 GB spare, and {free / 1e9:0.0} GB is free.");
    }

    public async Task<int> DownloadChatAsync(HubModel model, HubVariant variant, Action<TransferProgress> progress, CancellationToken cancellation)
    {
        HubFile[] files = variant.Projector is { } projector ? [variant.Weights, projector] : [variant.Weights];
        await DownloadAsync(files.Select(file => (file, FileFor(model, file))).ToArray(), progress, cancellation).ConfigureAwait(false);
        return Register(model, variant);
    }

    public async Task DownloadAsync((HubFile File, string Destination)[] files, Action<TransferProgress> progress, CancellationToken cancellation)
    {
        long total = files.Sum(item => item.File.Size), done = 0;
        RequireSpace(files.Where(item => !File.Exists(item.Destination))
            .Sum(item => item.File.Size - (File.Exists(item.Destination + ".part") ? new FileInfo(item.Destination + ".part").Length : 0)));
        foreach ((HubFile file, string destination) in files)
        {
            await HuggingFace.DownloadAsync(file, destination, bytes => progress(new(done + bytes, total)), cancellation).ConfigureAwait(false);
            done += new FileInfo(destination).Length;
            progress(new(done, total));
        }
    }

    internal int Register(HubModel model, HubVariant variant)
    {
        lock (_catalogLock)
        {
            JsonObject root = ReadCatalog();
            JsonObject slots = Slots(root);
            string file = Relative(FileFor(model, variant.Weights));
            int slot = slots.Where(pair => string.Equals(Text(pair.Value, "file")?.Replace('\\', '/'), file, StringComparison.OrdinalIgnoreCase))
                .Select(pair => int.TryParse(pair.Key, out int number) ? number : -1).FirstOrDefault(-1);
            if (slot < 0) slot = Enumerable.Range(0, LastSlot + 1).FirstOrDefault(number => !slots.ContainsKey(number.ToString()), -1);
            if (slot < 0) throw new InvalidOperationException("The library is full. Delete a model first.");
            slots[slot.ToString()] = new JsonObject
            {
                ["name"] = model.Id,
                ["file"] = file,
                ["vision"] = variant.Projector is not null,
                ["mmproj"] = variant.Projector is { } projector ? Relative(FileFor(model, projector)) : "",
                ["enabled"] = true,
                ["quantization"] = variant.Quantization,
                ["context"] = model.Context > 0 ? Math.Min(8192, model.Context) : 8192,
                ["max_context"] = model.Context > 0 ? Math.Min(32768, model.Context) : 32768,
            };
            if (!slots.ContainsKey(Text(root, "default_slot") ?? "")) root["default_slot"] = slot.ToString();
            WriteCatalog(root);
            return slot;
        }
    }

    public void Remove(int slot)
    {
        lock (_catalogLock)
        {
            JsonObject root = ReadCatalog();
            JsonObject slots = Slots(root);
            if (slots[slot.ToString()] is not JsonObject entry) return;
            string[] files = [.. new[] { Text(entry, "file"), Text(entry, "mmproj") }.OfType<string>().Where(name => name.Length > 0).Select(paths.ModelFile)];
            slots.Remove(slot.ToString());
            var shared = slots.Select(pair => pair.Value).SelectMany(value => new[] { Text(value, "file"), Text(value, "mmproj") })
                .OfType<string>().Where(name => name.Length > 0).Select(paths.ModelFile).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string file in files.Where(file => !shared.Contains(file))) DeleteFile(file);
            foreach (string key in new[] { "default_slot", "last_vision_slot" })
                if (Text(root, key) == slot.ToString()) root[key] = slots.Select(pair => pair.Key).FirstOrDefault() ?? "0";
            WriteCatalog(root);
        }
    }

    public void DeleteFile(string file)
    {
        if (File.Exists(file)) File.Delete(file);
        if (File.Exists(file + ".part")) File.Delete(file + ".part");
        string? folder = Path.GetDirectoryName(file);
        if (folder is not null && !string.Equals(folder, paths.Models, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }

    public string[] SpeechModels() => new[] { Speech, Path.Combine(paths.Root, "engine", "stt") }.Where(Directory.Exists)
        .SelectMany(folder => Directory.EnumerateFiles(folder, "ggml-*.bin")).DistinctBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>The name the speech engine uses to look a model file up, such as "small.en".</summary>
    internal static string SpeechName(string file)
    {
        string name = Path.GetFileNameWithoutExtension(file);
        if (name.StartsWith("ggml-", StringComparison.OrdinalIgnoreCase)) name = name[5..];
        int quant = name.LastIndexOf("-q", StringComparison.OrdinalIgnoreCase);
        return quant > 0 ? name[..quant] : name;
    }

    public async Task InstallImagesAsync(Action<TransferProgress> progress, CancellationToken cancellation)
    {
        // Published sizes keep the progress bar and the disk check honest; the hashes decide whether a file is accepted.
        long[] sizes = await Task.WhenAll(ImageAssets().Select(asset => SizeAsync(asset.Url, cancellation))).ConfigureAwait(false);
        var files = ImageAssets().Zip(sizes, (asset, size) => (File: asset.File with { Size = size },
            Destination: asset.Category is { } category ? Path.Combine(paths.Models, "Images", category, asset.Name) : Path.Combine(paths.Models, "Images", asset.Name))).ToArray();
        if (File.Exists(Path.Combine(ImageEngine, "sd-server.exe"))) files = files.Where(item => !item.Destination.EndsWith(".zip")).ToArray();
        await DownloadAsync(files, progress, cancellation).ConfigureAwait(false);
        foreach (var (_, archive) in files.Where(item => item.Destination.EndsWith(".zip")))
        {
            Unpack(archive, ImageEngine, "sd-server.exe");
            File.Delete(archive);
        }
    }

    public bool HasChatEngine => File.Exists(paths.Server(vulkan: false));

    /// <summary>Adds the llama.cpp engine to the slim edition, which ships without it.</summary>
    public async Task InstallChatEngineAsync(Action<TransferProgress> progress, CancellationToken cancellation)
    {
        string prefix = Path.GetRelativePath(paths.Root, Path.GetDirectoryName(Path.GetDirectoryName(paths.Server(false)))!).Replace('\\', '/');
        PinnedAsset[] assets = Pinned("engines").Where(asset => asset.Target!.StartsWith(prefix + "/", StringComparison.Ordinal)).ToArray();
        long[] sizes = await Task.WhenAll(assets.Select(asset => SizeAsync(asset.Url, cancellation))).ConfigureAwait(false);
        var files = assets.Zip(sizes, (asset, size) => (File: asset.File with { Size = size }, Destination: Path.Combine(paths.Models, asset.Name))).ToArray();
        await DownloadAsync(files, progress, cancellation).ConfigureAwait(false);
        for (int index = assets.Length - 1; index >= 0; index--)
        {
            Unpack(files[index].Destination, Path.Combine(paths.Root, assets[index].Target!.Replace('/', Path.DirectorySeparatorChar)), "llama-server.exe");
            File.Delete(files[index].Destination);
        }
    }

    private void Unpack(string archive, string folder, string executable)
    {
        string staging = folder + ".staging";
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        using (ZipArchive zip = ZipFile.OpenRead(archive))
            foreach (ZipArchiveEntry entry in zip.Entries.Where(entry => entry.Name.Equals(executable, StringComparison.OrdinalIgnoreCase) ||
                entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || entry.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
                entry.ExtractToFile(Path.Combine(staging, entry.Name), overwrite: true);
        if (!File.Exists(Path.Combine(staging, executable))) throw new InvalidDataException($"The download didn't contain {executable}.");
        // The engines need Microsoft's C++ runtime, which a new PC may not have. The speech engine ships it.
        foreach (string runtime in new[] { "msvcp140.dll", "msvcp140_codecvt_ids.dll", "vcruntime140.dll", "vcruntime140_1.dll", "vcomp140.dll" })
            if (Path.Combine(paths.Root, "engine", "stt", runtime) is var source && File.Exists(source))
                File.Copy(source, Path.Combine(staging, runtime), overwrite: true);
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        Directory.Move(staging, folder);
    }

    private static Task<long> SizeAsync(string url, CancellationToken cancellation) => HuggingFace.SizeAsync(url, cancellation);

    internal static PinnedAsset[] ImageAssets() => [.. Pinned("image_runtime"), .. Pinned("image_weights")];

    private static PinnedAsset[] Pinned(string section)
    {
        using Stream stream = typeof(ModelLibrary).Assembly.GetManifestResourceStream("Nothing.downloads.json")!;
        JsonNode node = JsonNode.Parse(stream)![section]!;
        return (node is JsonArray list ? list.OfType<JsonNode>() : [node]).Select(item =>
            new PinnedAsset(Text(item, "name")!, Text(item, "url")!, Text(item, "sha256")!, Text(item, "category"), Text(item, "target"))).ToArray();
    }

    private string Relative(string file) => Path.GetRelativePath(paths.Models, file).Replace('\\', '/');

    private JsonObject ReadCatalog() => !File.Exists(CatalogFile) ? [] : JsonNode.Parse(File.ReadAllText(CatalogFile)) as JsonObject
        ?? throw new InvalidDataException("Models/models.json isn't a valid model list.");

    private static JsonObject Slots(JsonObject root)
    {
        if (root["slots"] is JsonObject slots) return slots;
        root["slots"] = slots = [];
        return slots;
    }

    private void WriteCatalog(JsonObject root)
    {
        Directory.CreateDirectory(paths.Models);
        string staged = CatalogFile + ".new";
        File.WriteAllText(staged, root.ToJsonString(Indented));
        File.Move(staged, CatalogFile, overwrite: true);
    }

    private static string? Text(JsonNode? node, string key) => node is JsonObject item && item[key] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}
