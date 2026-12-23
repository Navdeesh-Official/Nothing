using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Nothing;

internal sealed record DiffusionResult(byte[][] Images, string Device);

internal sealed class DiffusionEngine(DiffusionLibrary library, SemaphoreSlim computeGate, Action unloadLanguageModelWhileLocked) : IAsyncDisposable
{
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(2),
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private Session? _current;
    private Device? _gpu;
    private bool _detected;

    public async Task<DiffusionResult> GenerateAsync(string prompt, ImageSettings settings, long seed,
        PendingPhoto[] inputs, Action<string> progress, CancellationToken cancellation)
    {
        if (library.Validate(settings, inputs.Length) is { } invalid) throw new InferenceException(invalid);
        await computeGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            string model = library.Resolve(settings.Checkpoint) ?? throw new InferenceException("The image model was moved or removed.");
            unloadLanguageModelWhileLocked();
            Device? device = settings.Backend == "cpu" ? null : await FindGpuAsync(cancellation).ConfigureAwait(false);
            bool restartedCpu = false;
            while (true)
            {
                try
                {
                    Session session = await OpenAsync(model, settings, device, progress, cancellation).ConfigureAwait(false);
                    return new(await RenderAsync(session, prompt, settings, seed, inputs, progress, cancellation).ConfigureAwait(false),
                        device?.Name ?? "CPU");
                }
                catch (InferenceException error) when (error.RetryOnCpu && !cancellation.IsCancellationRequested &&
                    (device is not null || !restartedCpu))
                {
                    CloseEngine();
                    progress(device is not null ? "Image GPU unavailable. Switching to CPU…" : "Restarting the local image engine…");
                    restartedCpu = device is null;
                    device = null;
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            CloseEngine();
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or FormatException or OperationCanceledException)
        {
            CloseEngine();
            throw new InferenceException("The local image engine stopped responding. Try generating the image again.", diagnostic: error.Message);
        }
        finally { computeGate.Release(); }
    }

    private async Task<Device?> FindGpuAsync(CancellationToken cancellation)
    {
        if (_detected) return _gpu;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var probe = new Process { StartInfo = EngineProcess.Startup(library.Server, ["--list-devices"]) };
        try
        {
            probe.Start();
            Task<string> result = probe.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> diagnostics = probe.StandardError.ReadToEndAsync(timeout.Token);
            await probe.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            _ = await diagnostics.ConfigureAwait(false);
            var devices = (await result.ConfigureAwait(false)).Split('\n')
                .Select(line => line.Trim().Split('\t', 2)).Where(fields => fields.Length == 2 &&
                    fields[0].StartsWith("Vulkan", StringComparison.OrdinalIgnoreCase))
                .Select(fields => new Device(fields[0], fields[1]));
            _gpu = devices.OrderByDescending(device => device.Name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                device.Name.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase) ||
                device.Name.Contains("Intel Arc", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested && error is Win32Exception or IOException or OperationCanceledException) { }
        finally
        {
            try { if (!probe.HasExited) probe.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
        }
        _detected = true;
        return _gpu;
    }

    private async Task<Session> OpenAsync(string model, ImageSettings settings, Device? device, Action<string> progress,
        CancellationToken cancellation)
    {
        string backend = device?.NameId ?? "CPU";
        var configuration = new Configuration(model, backend, settings.WeightType, settings.Rng);
        if (_current is { } current && current.Configuration == configuration && !current.Process.HasExited) return current;

        CloseEngine();
        Directory.CreateDirectory(library.Styles);
        Directory.CreateDirectory(library.Output);
        progress("Starting the local image engine…");
        var args = new List<string>
        {
            "--model", model, "--backend", backend, "--mmap", "--rng", settings.Rng,
            "--lora-model-dir", library.Styles, "--model-dir", library.Root, "--output-dir", library.Output,
            "--max-pending-jobs", "1", "--completed-ttl-seconds", "60", "--weight-residency-ttl", "120", "--no-media-view",
        };
        if (settings.WeightType != "default") args.AddRange(["--type", settings.WeightType]);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        EngineProcess? process = null;
        try
        {
            var running = new EngineProcess(library.Server, args, "--listen-ip", "--listen-port");
            process = running;
            while (!running.HasExited)
            {
                deadline.Token.ThrowIfCancellationRequested();
                try
                {
                    using var request = Request(running, HttpMethod.Get, "sdcpp/v1/capabilities");
                    using var response = await _http.SendAsync(request, deadline.Token).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                    {
                        _current = new(running, configuration);
                        process = null;
                        return _current;
                    }
                }
                catch (HttpRequestException) when (!deadline.IsCancellationRequested) { }
                await Task.Delay(150, deadline.Token).ConfigureAwait(false);
            }
            throw new InferenceException("Couldn't start the local image engine.", retryOnCpu: device is not null, diagnostic: running.LastLog);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new InferenceException("The image engine took too long to start.", retryOnCpu: device is not null, diagnostic: process?.LastLog);
        }
        catch (Win32Exception error)
        {
            throw new InferenceException("Couldn't launch the bundled image engine.", diagnostic: error.Message);
        }
        finally { process?.Dispose(); }
    }

    private async Task<byte[][]> RenderAsync(Session session, string prompt, ImageSettings settings, long seed,
        PendingPhoto[] inputs, Action<string> progress, CancellationToken cancellation)
    {
        using JsonDocument queued = await SendAsync(session.Process, HttpMethod.Post, "sdcpp/v1/img_gen",
            Job(prompt, settings, seed, inputs), cancellation).ConfigureAwait(false);
        string id = ReadText(queued.RootElement, "id") ?? throw new JsonException("Missing image job ID.");
        string path = "sdcpp/v1/jobs/" + Uri.EscapeDataString(id);
        string? previous = null;
        while (true)
        {
            using JsonDocument snapshot = await SendAsync(session.Process, HttpMethod.Get, path, null, cancellation).ConfigureAwait(false);
            JsonElement current = snapshot.RootElement;
            switch (ReadText(current, "status"))
            {
                case "completed":
                    if (!current.TryGetProperty("result", out JsonElement result) || result.ValueKind != JsonValueKind.Object ||
                        !result.TryGetProperty("images", out JsonElement images) || images.ValueKind != JsonValueKind.Array)
                        throw new JsonException("Missing generated images.");
                    var decoded = new byte[images.GetArrayLength()][];
                    int index = 0;
                    foreach (JsonElement image in images.EnumerateArray())
                    {
                        if (image.ValueKind != JsonValueKind.Object || !image.TryGetProperty("b64_json", out JsonElement value) ||
                            value.ValueKind != JsonValueKind.String || !value.TryGetBytesFromBase64(out byte[]? bytes))
                            throw new JsonException("Missing or invalid image bytes.");
                        decoded[index++] = bytes;
                    }
                    return decoded;
                case "failed":
                    string message = ErrorText(current);
                    string diagnostic = message + "\n" + session.Process.LastLog;
                    throw new InferenceException("The image job failed. " + message, retryOnCpu: LooksLikeGpuFailure(diagnostic), diagnostic: diagnostic);
                case "cancelled":
                    throw new InferenceException("The image engine cancelled the job.");
                case "queued" or "generating": break;
                default: throw new JsonException("Missing or unknown image job state.");
            }
            string next = ProgressText(current);
            if (next != previous) progress(next);
            previous = next;
            await Task.Delay(225, cancellation).ConfigureAwait(false);
        }
    }

    internal static object Job(string prompt, ImageSettings settings, long seed, PendingPhoto[] inputs)
    {
        var sample = new Dictionary<string, object>
        {
            ["scheduler"] = settings.Scheduler, ["sample_method"] = settings.Sampler, ["sample_steps"] = settings.Steps,
            ["guidance"] = new { txt_cfg = settings.Guidance },
        };
        if (settings.Eta is double eta) sample["eta"] = eta;
        var body = new Dictionary<string, object>
        {
            ["prompt"] = prompt, ["negative_prompt"] = settings.NegativePrompt, ["clip_skip"] = settings.ClipSkip,
            ["width"] = settings.Width, ["height"] = settings.Height, ["seed"] = seed, ["batch_count"] = settings.Count,
            ["strength"] = settings.Strength, ["sample_params"] = sample, ["embed_image_metadata"] = settings.EmbedMetadata,
            ["preview"] = "none", ["output_format"] = settings.Encoding == ImageEncoding.Png ? "png" : "jpeg",
            ["output_compression"] = settings.JpegQuality, ["vae_tiling_params"] = new { enabled = settings.TiledDecode },
        };
        if (inputs.Length > 0) body["init_image"] = ImageData(inputs[0]);
        if (inputs.Length > 1) body["mask_image"] = ImageData(inputs[1]);
        if (settings.Style is { } style) body["lora"] = new[] { new { path = style, multiplier = settings.StyleWeight } };
        if (settings.HighResolution) body["hires"] = new
        {
            enabled = true, upscaler = "Latent", scale = settings.Upscale, steps = settings.UpscaleSteps,
            denoising_strength = settings.UpscaleStrength,
        };
        return body;
    }

    private static string ImageData(PendingPhoto input) => $"data:{input.Photo.MimeType()};base64," + Convert.ToBase64String(input.Bytes);

    private async Task<JsonDocument> SendAsync(EngineProcess process, HttpMethod method, string path, object? body,
        CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = Request(process, method, path);
        if (body is not null) request.Content = JsonContent.Create(body, options: EngineProcess.RequestJson);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        using Stream content = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        JsonDocument result = await JsonDocument.ParseAsync(content, cancellationToken: timeout.Token).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return result;
        using (result)
        {
            string message = ErrorText(result.RootElement);
            throw new InferenceException("The image engine rejected the request. " + message,
                retryOnCpu: LooksLikeGpuFailure(message), diagnostic: process.LastLog);
        }
    }

    private static HttpRequestMessage Request(EngineProcess process, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(process.Address, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", process.Token);
        return request;
    }

    private static string ProgressText(JsonElement job)
    {
        if (!job.TryGetProperty("progress", out var progress) || progress.ValueKind != JsonValueKind.Object) return "Waiting for the image engine…";
        return ReadText(progress, "stage") switch
        {
            "loading" => "Loading image model…",
            "conditioning" => "Encoding the prompt…",
            "sampling" when ReadCount(progress, "total") is int total && ReadCount(progress, "completed") is int done =>
                $"Generating image ({done}/{total} steps)…",
            "sampling" => "Generating image…",
            "vae_encode" => "Encoding the source image…",
            "vae_decode" or "encoding" => "Rendering the image…",
            "upscaling" => "Upscaling the image…",
            "queued" or "waiting" => "Waiting for the image engine…",
            _ => "Preparing image generation…",
        };
    }

    private static string ErrorText(JsonElement job)
    {
        string? message = null;
        if (job.ValueKind == JsonValueKind.Object && job.TryGetProperty("error", out JsonElement error))
            message = error.ValueKind == JsonValueKind.String ? error.GetString() : ReadText(error, "message");
        return message ?? ReadText(job, "message") ?? "Check the model and settings.";
    }

    private static string? ReadText(JsonElement source, string field) => source.ValueKind == JsonValueKind.Object && source.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? ReadCount(JsonElement source, string field) => source.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int count) ? count : null;

    private static bool LooksLikeGpuFailure(string text) => text.Contains("Vulkan", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("out of memory", StringComparison.OrdinalIgnoreCase) || text.Contains("allocat", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("prompt encoding failed", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("diffusion compute failed", StringComparison.OrdinalIgnoreCase);

    internal void CloseEngine()
    {
        _current?.Process.Dispose();
        _current = null;
    }

    public async Task UnloadAsync()
    {
        await computeGate.WaitAsync().ConfigureAwait(false);
        try { CloseEngine(); }
        finally { computeGate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await UnloadAsync().ConfigureAwait(false);
        _http.Dispose();
    }

    private sealed record Device(string NameId, string Name);
    private sealed record Configuration(string Model, string Backend, string WeightType, string Rng);
    private sealed record Session(EngineProcess Process, Configuration Configuration);
}
