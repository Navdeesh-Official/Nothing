using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nothing;

internal sealed class InferenceException(string message, bool retryOnCpu = false, string? diagnostic = null) : Exception(message)
{
    public bool RetryOnCpu { get; } = retryOnCpu;
    public string? Diagnostic { get; } = diagnostic;
}

internal sealed record EngineStatus(string Text, bool Ready = false);

internal sealed partial class InferenceEngine : IAsyncDisposable
{
    private readonly AppPaths _paths;
    private readonly ChatStore _store;
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(2),
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly SemaphoreSlim _gate;
    private readonly ChatGptSubscriptionAuth _chatGptAuth;
    private readonly RemoteProviderClient _remote;
    private readonly HashSet<string> _gpuFailures = [];
    private Session? _current;
#if NOTHING_LAPTOP
    private readonly SemaphoreSlim _vocaelaGate = new(1);
    private Session? _vocaelaSession;
#endif
    private const long DevicesCacheTtlMs = 15_000;
    private Device[]? _devices;
    private long _devicesProbedTick;
    private ModelSlot? _lastSessionModel;
    internal Action? UnloadImageModelWhileLocked { get; set; }

    public ChatGptSubscriptionAuth ChatGptAuth => _chatGptAuth;

    public InferenceEngine(AppPaths paths, ChatStore store, SemaphoreSlim? computeGate = null)
    {
        _paths = paths;
        _store = store;
        _gate = computeGate ?? new(1);
        _chatGptAuth = new(paths.Data);
        _remote = new() { SubscriptionAuth = _chatGptAuth };
    }

    public SystemHardwareInfo.HardwareProfile DetectHardwareProfile()
    {
        Device? best = _devices?.OrderByDescending(d => Dedicated().IsMatch(d.Name)).ThenByDescending(d => d.FreeMiB).FirstOrDefault();
        return SystemHardwareInfo.Detect(best?.FreeMiB ?? 0, best?.Name);
    }

    /// <summary>Closes the running models so their files can be replaced or deleted.</summary>
    public async Task UnloadAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            UnloadImageModelWhileLocked?.Invoke();
            Reset();
        }
        finally { _gate.Release(); }
    }

    public void ClearGpuFailures(string? modelFile = null)
    {
        lock (_gpuFailures)
        {
            if (modelFile is null) _gpuFailures.Clear();
            else _gpuFailures.Remove(modelFile);
        }
    }

    internal bool HasGpuFailure(string modelFile)
    {
        lock (_gpuFailures) return _gpuFailures.Contains(modelFile);
    }

    private void RecordGpuFailure(string modelFile)
    {
        lock (_gpuFailures) _gpuFailures.Add(modelFile);
    }

    /// <summary>
    /// Non-blocking crash-handler shutdown of child inference processes without waiting on _gate.
    /// </summary>
    public void EmergencyStop()
    {
        try
        {
            Session? cur = Interlocked.Exchange(ref _current, null);
            cur?.Process.Dispose();
        }
        catch { }
#if NOTHING_LAPTOP
        try
        {
            Session? voc = Interlocked.Exchange(ref _vocaelaSession, null);
            voc?.Process.Dispose();
        }
        catch { }
#endif
    }

    public Task<(bool Ok, string[] Models, string? Error)> ListProviderModelsAsync(ProviderConfig provider, CancellationToken cancellation) =>
        _remote.ListModelsAsync(provider, ProviderSecrets.Unprotect(provider.ProtectedApiKey), cancellation);

    public async Task WarmAsync(ModelSlot model, bool cpuOnly, Action<EngineStatus> status, CancellationToken cancellation)
    {
        if (model.RemoteProvider is { } provider)
        {
            status(new(provider.IsConfigured ? $"{provider.Name} ready" : $"Add {provider.Name} API key", provider.IsConfigured));
            return;
        }
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try { await EnsureSession(model, model.InitialContext, cpuOnly, status, cancellation).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    public async Task<ModelPass> GenerateAsync(ModelSlot model, ChatMessage[] history, IReadOnlyList<ModelExchange> exchanges,
        string? instruction, string? continuation, ModelTool[] tools, int minimumContext, bool cpuOnly, bool thinking,
        Action<EngineStatus> status, Action<bool, string> append, CancellationToken cancellation, bool requireTool = false,
        int maxTokens = -1, bool grounded = false, InferSsdReasoning qwenReasoning = InferSsdReasoning.XHigh,
        ThinkingLevel? providerThinking = null)
    {
        object[] definitions = tools.Select(tool => tool.Definition).ToArray();
        int extraTokens = (int)InferencePlan.Estimate((instruction ?? "") + (continuation ?? ""));
        if (definitions.Length > 0) extraTokens += (int)InferencePlan.Estimate(JsonSerializer.Serialize(definitions));
        InferencePlan plan = InferencePlan.Create(model, history, exchanges, extraTokens, minimumContext);

        if (model.RemoteProvider is { } remoteProvider)
        {
            status(new($"Sending to {remoteProvider.Name}…"));
            string apiKey = ProviderSecrets.Unprotect(remoteProvider.ProtectedApiKey);
            var wireMsgs = new List<(string Role, object Content, ModelToolCall[]? ToolCalls, string? ToolCallId)>();
            foreach (ChatMessage msg in plan.Messages)
                wireMsgs.Add((msg.Role, await MessageContentAsync(msg, model.Vision, cancellation).ConfigureAwait(false), null, null));
            foreach (ModelExchange ex in plan.Exchanges)
            {
                wireMsgs.Add(("assistant", ex.Text, ex.Calls, null));
                for (int i = 0; i < ex.Calls.Length; i++)
                    wireMsgs.Add(("tool", ex.Results[i].Text, null, ex.Calls[i].Id));
            }
            if (continuation is not null)
                wireMsgs.Add(("user", continuation, null, null));

            string? sys = plan.EarlierActions.Length > 0
                ? (instruction ?? "") + "\n\nActions previously completed in this task:\n" + string.Join("\n", plan.EarlierActions)
                : instruction;
            double? temp = grounded ? 0.15 : definitions.Length > 0 ? 0.25 : model.Temperature;
            ThinkingLevel level = providerThinking ?? remoteProvider.DefaultThinking;
            try
            {
                ModelPass pass = await _remote.StreamChatAsync(
                    remoteProvider, apiKey, model.Alias, sys, wireMsgs, definitions, requireTool,
                    maxTokens, temp, level, append, () => { }, cancellation).ConfigureAwait(false);
                status(new($"{remoteProvider.Name} ready", true));
                return pass;
            }
            catch (HttpRequestException ex)
            {
                throw new InferenceException($"Couldn't reach {remoteProvider.Name}: {ProviderSecrets.Redact(ex.Message, apiKey)}");
            }
            catch (IOException ex)
            {
                throw new InferenceException($"{remoteProvider.Name} connection interrupted: {ProviderSecrets.Redact(ex.Message, apiKey)}");
            }
        }
        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            bool retriedContext = false;
            bool received = false;
            while (true)
            {
                Session session = await EnsureSession(model, plan.Context, cpuOnly, status, cancellation).ConfigureAwait(false);
                try
                {
                    return await Request(session, model, plan, instruction, continuation, definitions, thinking, requireTool,
                        maxTokens, grounded, qwenReasoning, append, () => received = true, cancellation).ConfigureAwait(false);
                }
                catch (ContextException error) when (!received && !retriedContext)
                {
                    retriedContext = true;
                    int retryContext = Math.Min(model.ContextLimit, Math.Max(plan.Context * 2, error.Tokens + 1024));
                    int overflow = retryContext > plan.Context ? 0 : Math.Max(768, error.Tokens - session.Context + 768);
                    plan = InferencePlan.Create(model, history, exchanges, extraTokens, retryContext, overflow);
                }
                catch (ContextException) { throw ContextTooLong(); }
                catch (InferenceException error) when (!received && session.Gpu && error.RetryOnCpu)
                {
                    RecordGpuFailure(model.File);
                    Reset();
                    status(new("GPU unavailable. Switching to CPU…"));
                }
                catch (Exception error) when (!received && session.Gpu && error is HttpRequestException or IOException)
                {
                    RecordGpuFailure(model.File);
                    Reset();
                    status(new("GPU unavailable. Switching to CPU…"));
                }
                catch (HttpRequestException)
                {
                    string details = session.Process.LastLog;
                    Reset();
                    throw new InferenceException("The model connection closed. Use Retry to reconnect.", diagnostic: details);
                }
                catch (IOException)
                {
                    string details = session.Process.LastLog;
                    Reset();
                    throw new InferenceException("The model response was interrupted. Use Retry to continue.", diagnostic: details);
                }
            }
        }
        finally { _gate.Release(); }
    }

    private static InferenceException ContextTooLong() =>
        new("The model ran out of context. Try a shorter question or fewer attachments in one chat.");

    private async Task<Session> EnsureSession(ModelSlot model, int context, bool cpuOnly, Action<EngineStatus> status,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        UnloadImageModelWhileLocked?.Invoke();
        if (_current is { } running && running.Model == model && running.Context >= context &&
            (model.UsesInferSsd || running.CpuOnly == cpuOnly) && !running.Process.HasExited)
        {
            status(new(model.UsesInferSsd ? "InferSSD ready" : running.Gpu ? "GPU ready" : "CPU ready", true));
            return running;
        }

        bool sessionSwitch = _lastSessionModel != model;
        _lastSessionModel = model;
        Reset();
#if NOTHING_LAPTOP
        if (model.UsesInferSsd)
        {
            status(new($"Loading {model.DisplayName}…"));
            _current = await StartInferSsdAsync(model, cancellation).ConfigureAwait(false);
            status(new("InferSSD ready", true));
            return _current;
        }
#endif
        if (model.MissingFile is { } missing)
            throw new InferenceException($"Missing {missing}. Check the Models folder.");
        if (!File.Exists(model.File) || (model.Vision && !File.Exists(model.Projector)))
            throw new InferenceException("Couldn't find the model files. Check the drive and reload the models.");
        status(new($"Loading {model.DisplayName}…"));
        if (!cpuOnly && !HasGpuFailure(model.File) && File.Exists(_paths.Server(vulkan: true)))
        {
            Device? device = await ChooseDevice(model, context, cancellation, forceRefresh: sessionSwitch).ConfigureAwait(false);
            if (device is not null)
            {
                bool isDedicated = Dedicated().IsMatch(device.Name);
                status(new(isDedicated
                    ? $"Loading {model.DisplayName} on {device.Name}…"
                    : $"Loading {model.DisplayName} on {device.Name} (shared RAM — slower)…"));
                try
                {
                    _current = await Start(model, context, cpuOnly, device, cancellation).ConfigureAwait(false);
                    status(new(isDedicated ? "GPU ready" : "Shared GPU ready", true));
                    return _current;
                }
                catch (InferenceException)
                {
                    RecordGpuFailure(model.File);
                    status(new("GPU unavailable. Switching to CPU…"));
                }
            }
            else
            {
                status(new($"Loading {model.DisplayName} on CPU (insufficient free GPU VRAM)…"));
            }
        }
        else if (cpuOnly)
        {
            status(new($"Loading {model.DisplayName} on CPU…"));
        }

        _current = await Start(model, context, cpuOnly, null, cancellation).ConfigureAwait(false);
        status(new("CPU ready", true));
        return _current;
    }

    private async Task<Device?> ChooseDevice(ModelSlot model, int context, CancellationToken cancellation, bool forceRefresh = false)
    {
        long nowTick = Environment.TickCount64;
        if (forceRefresh || _devices is null || (nowTick - Volatile.Read(ref _devicesProbedTick)) >= DevicesCacheTtlMs)
        {
            _devices = await DetectDevices(cancellation).ConfigureAwait(false);
            Volatile.Write(ref _devicesProbedTick, Environment.TickCount64);
        }
        long modelSize = new FileInfo(model.File).Length;
        if (model.Vision) modelSize += new FileInfo(model.Projector!).Length;
        long requiredMiB = modelSize / (1024 * 1024) + 384L + context / 32;
        Device? bestSingle = _devices.Where(device => device.FreeMiB >= requiredMiB)
            .OrderByDescending(device => Dedicated().IsMatch(device.Name))
            .ThenByDescending(device => device.FreeMiB).FirstOrDefault();

        // When a model slightly exceeds a dedicated GPU (e.g. Qwen3.5-4B vision on 4 GB GTX 1650),
        // split layers across dedicated + integrated Vulkan GPUs so the mmproj vision encoder and
        // most transformer layers run on fast GDDR6 instead of falling back wholly to slower iGPU RAM.
        if (bestSingle is not null && !Dedicated().IsMatch(bestSingle.Name))
        {
            Device? dedicated = _devices
                .Where(d => d.Id != bestSingle.Id && Dedicated().IsMatch(d.Name) && d.FreeMiB >= 2048)
                .OrderByDescending(d => d.FreeMiB)
                .FirstOrDefault();
            if (dedicated is not null && dedicated.FreeMiB + bestSingle.FreeMiB >= requiredMiB + 512)
                return new Device($"{dedicated.Id},{bestSingle.Id}", $"{dedicated.Name} + {bestSingle.Name}",
                    dedicated.FreeMiB + bestSingle.FreeMiB, SplitLayer: true);
        }
        return bestSingle;
    }

    private async Task<Device[]> DetectDevices(CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        using var probe = new Process { StartInfo = EngineProcess.Startup(_paths.Server(true), ["--list-devices", "--offline"]) };
        try
        {
            probe.Start();
            Task<string> stdout = probe.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> stderr = probe.StandardError.ReadToEndAsync(timeout.Token);
            await probe.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string output = (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false));
            return DeviceLine().Matches(output).Select(match => new Device(match.Groups[1].Value, match.Groups[2].Value,
                int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture))).ToArray();
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return []; }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException) { return []; }
        finally
        {
            try { if (!probe.HasExited) probe.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
        }
    }

    private async Task<Session> Start(ModelSlot model, int context, bool cpuOnly, Device? gpu, CancellationToken cancellation,
        int? imageMaxTokensOverride = null)
    {
        string server = _paths.Server(gpu is not null);
        if (!File.Exists(server))
            throw new InferenceException("Couldn't find the local engine. Keep the engine folder next to Nothing.exe.");
        int cores = Environment.ProcessorCount;
        int threads = Math.Clamp(RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? cores - 1 : (cores + 1) / 2, 1, 12);
        var arguments = new List<string>
        {
            "--model", model.File, "--alias", model.Alias, "--offline", "--no-ui",
            "--slots", "--jinja", "--reasoning", "auto", "--reasoning-format", "deepseek", "--no-reasoning-preserve", "--parallel", "1",
            "--ctx-size", context.ToString(CultureInfo.InvariantCulture), "--cache-ram", "256", "--cache-prompt", "--no-context-shift",
            "--threads", threads.ToString(CultureInfo.InvariantCulture), "--load-mode", "none",
            "--poll", "5", "--batch-size", "512", "--ubatch-size", "256",
        };
        bool isMageVl = model.Name.Contains("Mage-VL", StringComparison.OrdinalIgnoreCase);
        if (gpu is not null)
        {
            arguments.AddRange(["--flash-attn", "auto", "--cache-type-k", "q8_0"]);
            if (isMageVl) arguments.AddRange(["--cache-type-v", "q8_0"]);
        }
        int fitTarget = isMageVl ? 512 : gpu is { SplitLayer: true } ? 256 : (gpu is { FreeMiB: <= 4608 } ? 512 : 384);
        arguments.AddRange(gpu is null ? ["--gpu-layers", "0", "--device", "none"]
            : ["--gpu-layers", "auto", "--device", gpu.Id, "--split-mode", gpu.SplitLayer ? "layer" : "none", "--fit-target", fitTarget.ToString(CultureInfo.InvariantCulture)]);
        if (model.Vision)
        {
            int imgLimit = imageMaxTokensOverride ?? (model.Name.Contains("Vocaela", StringComparison.OrdinalIgnoreCase)
                ? 1024 : isMageVl ? 512 : InferencePlan.ImageTokenLimit);
            arguments.AddRange(["--mmproj", model.Projector!, "--image-max-tokens",
                imgLimit.ToString(CultureInfo.InvariantCulture)]);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        EngineProcess? process = null;
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var running = new EngineProcess(server, arguments);
                process = running;
                while (!running.HasExited)
                {
                    if (await AdvertisesModelAsync(running, model.Alias, timeout.Token).ConfigureAwait(false))
                    {
                        var session = new Session(running, model, context, cpuOnly, gpu is not null);
                        process = null;
                        return session;
                    }
                    await Task.Delay(180, timeout.Token).ConfigureAwait(false);
                }
                string logs = running.LastLog;
                if (attempt == 0 && (logs.Contains("bind", StringComparison.OrdinalIgnoreCase) ||
                                     logs.Contains("cache-type", StringComparison.OrdinalIgnoreCase) ||
                                     logs.Contains("q8_0", StringComparison.OrdinalIgnoreCase)))
                {
                    // Drop q8_0 KV cache flags gracefully if the model/backend rejects them.
                    int ctkIdx = arguments.IndexOf("--cache-type-k");
                    if (ctkIdx >= 0 && ctkIdx + 1 < arguments.Count)
                        arguments.RemoveRange(ctkIdx, 2);
                    int ctvIdx = arguments.IndexOf("--cache-type-v");
                    if (ctvIdx >= 0 && ctvIdx + 1 < arguments.Count)
                        arguments.RemoveRange(ctvIdx, 2);
                    running.Dispose();
                    process = null;
                    continue;
                }
                throw new InferenceException($"Couldn't load {model.DisplayName}. Check the model files and available memory.",
                    diagnostic: logs);
            }
            throw new InferenceException("Couldn't open the local model connection.");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new InferenceException($"{model.DisplayName} took too long to load. Check the drive and try again.",
                diagnostic: process?.LastLog);
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            throw new InferenceException("Couldn't start the local engine. Check that the engine folder is intact.",
                diagnostic: error.Message);
        }
        finally { process?.Dispose(); }
    }

    private async Task<bool> AdvertisesModelAsync(EngineProcess process, string model, CancellationToken cancellation)
    {
        using JsonDocument? body = await ReadReadinessAsync(process, "v1/models", cancellation).ConfigureAwait(false);
        return body?.RootElement is { ValueKind: JsonValueKind.Object } root &&
            root.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Array &&
            data.EnumerateArray().Any(info => Text(info, "id") == model);
    }

    private async Task<JsonDocument?> ReadReadinessAsync(EngineProcess process, string path, CancellationToken cancellation)
    {
        using var check = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        check.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var request = MakeRequest(process, HttpMethod.Get, path);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, check.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<JsonDocument>(check.Token).ConfigureAwait(false)
                : null;
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested &&
            error is HttpRequestException or OperationCanceledException or JsonException) { return null; }
    }

    private async Task<object> MessageContentAsync(ChatMessage message, bool vision, CancellationToken cancellation)
    {
        DocumentAttachment[] documents = message.Documents ?? [];
        bool withImages = vision && (message.Photos.Length > 0 || documents.Any(document => document.HasVisuals));
        const string start = "Text and visuals from attached documents:";
        const string end = "End of attached documents.";
        if (!withImages)
        {
            if (documents.Length == 0) return message.Text;
            IEnumerable<string> excerpts = documents.SelectMany(document => document.Sections.Select(document.Content));
            return $"{start}\n\n{string.Join("\n\n", excerpts)}\n\n{end}\n\n{message.Text}";
        }

        var parts = new List<object>();
        foreach (Photo photo in message.Photos)
            parts.Add(await ImagePartAsync(photo, cancellation).ConfigureAwait(false));
        if (documents.Length > 0)
        {
            parts.Add(new { type = "text", text = start + "\n" });
            foreach (DocumentAttachment document in documents)
            {
                foreach (DocumentSection section in document.Sections)
                {
                    parts.Add(new { type = "text", text = "\n\n" + document.Content(section) + "\n" });
                    if (section.Visual is { } visual)
                        parts.Add(await ImagePartAsync(visual, cancellation).ConfigureAwait(false));
                }
            }
            parts.Add(new { type = "text", text = "\n\n" + end + "\n\n" });
        }
        parts.Add(new { type = "text", text = message.Text });
        return parts;
    }

    private async Task<object> ImagePartAsync(Photo photo, CancellationToken cancellation)
    {
        byte[] bytes;
        try { bytes = await _store.ReadPhotoAsync(photo, cancellation).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InferenceException($"Couldn't read an attachment ({photo.Name}). Reattach it and retry.");
        }
        return new { type = "image_url", image_url = new { url = $"data:{photo.MimeType()};base64," + Convert.ToBase64String(bytes) } };
    }

    private async Task<Dictionary<string, object>> ChatBodyAsync(ModelSlot model, InferencePlan plan, string? instruction,
        string? continuation, object[] definitions, bool thinking, bool requireTool, int maxTokens, bool grounded,
        InferSsdReasoning qwenReasoning, CancellationToken cancellation)
    {
        var messages = new List<object>(plan.Messages.Length + 1);
        if (plan.EarlierActions.Length > 0)
        {
            instruction += "\n\nActions previously completed in this task:\n" + string.Join("\n", plan.EarlierActions);
        }
        if (instruction is not null) messages.Add(new { role = "system", content = instruction });
        foreach (ChatMessage message in plan.Messages)
        {
            object content = await MessageContentAsync(message, model.Vision, cancellation).ConfigureAwait(false);
            messages.Add(new { role = message.Role, content });
        }
        foreach (ModelExchange exchange in plan.Exchanges)
        {
            messages.Add(new { role = "assistant", content = exchange.Text, tool_calls = exchange.Calls.Select(call => call.Definition) });
            for (int index = 0; index < exchange.Calls.Length; index++)
                messages.Add(new { role = "tool", tool_call_id = exchange.Calls[index].Id, content = exchange.Results[index].Text });
        }
        if (continuation is not null) messages.Add(new { role = "user", content = continuation });

        var body = new Dictionary<string, object>
        {
            ["model"] = model.Alias,
            ["messages"] = messages,
            ["stream"] = true,
            ["max_tokens"] = maxTokens,
            ["temperature"] = grounded ? 0.15 : definitions.Length > 0 ? 0.25 : model.Temperature ?? (model.Vision ? 0.7 : 0.75),
            ["top_p"] = definitions.Length > 0 ? 0.90 : model.Vision ? 0.8 : 0.95,
            ["top_k"] = 20,
            ["min_p"] = 0.0,
            ["presence_penalty"] = !grounded && definitions.Length == 0 && model.Vision ? 1.5 : 0.0,
            ["cache_prompt"] = true,
            ["chat_template_kwargs"] = new { enable_thinking = thinking },
        };
        if (model.UsesInferSsd) body["chat_template_kwargs"] = InferSsdThinking(qwenReasoning);
        else if (!thinking) body["reasoning_effort"] = "none";
        if (definitions.Length > 0)
        {
            body["tools"] = definitions;
            body["tool_choice"] = requireTool ? "required" : "auto";
        }
        return body;
    }

    internal static object InferSsdThinking(InferSsdReasoning reasoning) => reasoning switch
    {
        InferSsdReasoning.High => new { reasoning_effort = "high" },
        InferSsdReasoning.Low => new { reasoning_effort = "low" },
        InferSsdReasoning.Off => new { reasoning_effort = "off", enable_thinking = false },
        _ => new { reasoning_effort = "xhigh" },
    };

    private async Task<ModelPass> Request(Session session, ModelSlot model, InferencePlan plan, string? instruction,
        string? continuation, object[] definitions, bool thinking, bool requireTool, int maxTokens, bool grounded,
        InferSsdReasoning qwenReasoning, Action<bool, string> append, Action received, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        TimeSpan idleTimeout = TimeSpan.FromMinutes(15);
        timeout.CancelAfter(idleTimeout);
        try
        {
            Dictionary<string, object> body;
            while (true)
            {
                body = await ChatBodyAsync(model, plan, instruction, continuation, definitions, thinking, requireTool,
                    maxTokens, grounded, qwenReasoning, timeout.Token).ConfigureAwait(false);
#if NOTHING_LAPTOP
                if (model.UsesInferSsd)
                {
                    int available = session.Context - await InferSsdPromptTokensAsync(session.Process, body, timeout.Token).ConfigureAwait(false);
                    int reserve = maxTokens < 0 ? 1024 : Math.Min(1024, maxTokens);
                    if (available < reserve && plan.TrimOldest() is { } trimmed)
                    {
                        plan = trimmed;
                        continue;
                    }
                    if (available <= 0) throw ContextTooLong();
                    body["max_tokens"] = maxTokens < 0 ? available : Math.Min(available, maxTokens);
                }
#endif
                break;
            }
            using var request = MakeRequest(session.Process, HttpMethod.Post, "v1/chat/completions");
            request.Content = JsonContent.Create(body, options: EngineProcess.RequestJson);
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string errorBody = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                throw ToInferenceError(errorBody, (int)response.StatusCode >= 500);
            }

            using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            var responseText = new StringBuilder();
            var reasoning = new StringBuilder();
            bool showReasoning = model.UsesInferSsd ? qwenReasoning != InferSsdReasoning.Off : thinking;
            var inline = model.UsesInferSsd ? new ThinkTagStream(Emit) : null;
            bool structuredReasoning = false;
            var calls = new SortedDictionary<int, CallDelta>();
            string? finish = null;
            while (await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
            {
                timeout.CancelAfter(idleTimeout);
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                string payload = line[5..].TrimStart();
                if (payload == "[DONE]")
                {
                    inline?.Flush();
                    ModelToolCall[] requested = calls.Values.Select(call => call.Build()).ToArray();
                    return new(responseText.ToString(), reasoning.ToString(), requested, finish, session.Context, plan.ShortenedHistory);
                }
                using JsonDocument packet = JsonDocument.Parse(payload);
                if (packet.RootElement.TryGetProperty("error", out _)) throw ToInferenceError(payload, true);
                if (!packet.RootElement.TryGetProperty("choices", out JsonElement choices) || choices.GetArrayLength() == 0)
                    continue;
                JsonElement choice = choices[0];
                finish = Text(choice, "finish_reason") ?? finish;
                if (!choice.TryGetProperty("delta", out JsonElement delta)) continue;
                if ((thinking || model.UsesInferSsd) && Text(delta, "reasoning_content") is { Length: > 0 } thought)
                {
                    inline?.Flush();
                    structuredReasoning = true;
                    Emit(true, thought);
                }
                if (Text(delta, "content") is { Length: > 0 } token)
                {
                    if (inline is not null && !structuredReasoning) inline.Append(token);
                    else Emit(false, token);
                }
                if (delta.TryGetProperty("tool_calls", out JsonElement changes) && changes.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement change in changes.EnumerateArray())
                    {
                        if (!change.TryGetProperty("index", out JsonElement position) || !position.TryGetInt32(out int index))
                            throw new JsonException("Missing tool call index.");
                        if (!calls.TryGetValue(index, out CallDelta? call)) calls.Add(index, call = new());
                        call.Add(change);
                        received();
                    }
                }
            }
            inline?.Flush();
            throw new InferenceException("The model closed the stream early. Use Retry to generate again.", retryOnCpu: true);

            void Emit(bool isThought, string text)
            {
                received();
                if (isThought && !showReasoning) return;
                (isThought ? reasoning : responseText).Append(text);
                append(isThought, text);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new InferenceException("The model stopped responding. Use Retry to try again.", retryOnCpu: true);
        }
        catch (JsonException)
        {
            throw new InferenceException("The model returned an unreadable response. Use Retry to try again.", retryOnCpu: true);
        }
    }

    private static string? Text(JsonElement value, string property) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(property, out JsonElement found) && found.ValueKind == JsonValueKind.String ? found.GetString() : null;

    private sealed class CallDelta
    {
        private string? _id;
        private readonly StringBuilder _name = new();
        private readonly StringBuilder _arguments = new();

        public void Add(JsonElement update)
        {
            _id ??= Text(update, "id");
            if (!update.TryGetProperty("function", out JsonElement function)) return;
            _name.Append(Text(function, "name"));
            _arguments.Append(Text(function, "arguments"));
        }

        public ModelToolCall Build() => new(_id ?? $"call_{Guid.NewGuid():N}", _name.ToString(), _arguments.ToString());
    }

    internal void LogDiagnosticError(string context, string message, string? detail = null)
    {
        try
        {
            string logDir = Path.Combine(_paths.Data, "logs");
            Directory.CreateDirectory(logDir);
            string logPath = Path.Combine(logDir, "cu-errors.log");
            if (File.Exists(logPath) && new FileInfo(logPath).Length > 256 * 1024)
                File.WriteAllText(logPath, "");
            string safeMsg = message;
            string safeDetail = detail ?? "";
#if NOTHING_LAPTOP
            safeMsg = Nothing.ComputerUse.PrivacyRedactor.RedactForLog(safeMsg);
            safeDetail = Nothing.ComputerUse.PrivacyRedactor.RedactForLog(safeDetail);
#else
            safeMsg = safeMsg.ReplaceLineEndings(" ");
            safeDetail = safeDetail.ReplaceLineEndings(" ");
#endif
            if (safeDetail.Length > 1200) safeDetail = safeDetail[^1200..];
            File.AppendAllText(logPath,
                $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] [{context}] {safeMsg}{(safeDetail.Length > 0 ? $" | {safeDetail}" : "")}{Environment.NewLine}");
        }
        catch { }
    }

    private static Exception ToInferenceError(string payload, bool retryOnCpu, int statusCode = 0)
    {
        string prefix = statusCode > 0 ? $"HTTP {statusCode}: " : "";
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            if (document.RootElement.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.Object)
            {
                string detail = error.TryGetProperty("message", out JsonElement message) ? message.GetString() ?? "" : "";
                if (error.TryGetProperty("type", out JsonElement type) && type.GetString() == "exceed_context_size_error" ||
                    ContextError().IsMatch(detail))
                    return new ContextException(error.TryGetProperty("n_prompt_tokens", out JsonElement tokens) &&
                        tokens.TryGetInt32(out int count) ? count : 0);
                return new InferenceException("The model couldn't process this prompt. Try again or switch models.",
                    retryOnCpu, prefix + detail);
            }
        }
        catch (JsonException) { }
        string fallbackDetail = payload.Length > 400 ? payload[..400] : payload;
        return new InferenceException("The local engine rejected the request. Use Retry or switch models.",
            retryOnCpu, prefix + fallbackDetail);
    }

    private static HttpRequestMessage MakeRequest(EngineProcess process, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri(process.Address, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", process.Token);
        return request;
    }

    internal void Reset()
    {
        _current?.Process.Dispose();
        _current = null;
    }

#if NOTHING_LAPTOP
    internal void ResetVocaela()
    {
        _vocaelaSession?.Process.Dispose();
        _vocaelaSession = null;
    }
#endif

    public async ValueTask DisposeAsync()
    {
#if NOTHING_LAPTOP
        await _vocaelaGate.WaitAsync().ConfigureAwait(false);
        try { ResetVocaela(); }
        finally { _vocaelaGate.Release(); }
#endif
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Reset();
            _http.Dispose();
            _remote.Dispose();
            _chatGptAuth.Dispose();
        }
        finally { _gate.Release(); }
    }

    private sealed record Session(EngineProcess Process, ModelSlot Model, int Context, bool CpuOnly, bool Gpu);
    private sealed record Device(string Id, string Name, int FreeMiB, bool SplitLayer = false);
    private sealed class ContextException(int tokens) : Exception
    {
        public int Tokens { get; } = tokens;
    }

    [GeneratedRegex(@"(?m)^\s*(Vulkan\d+): ([^\r\n]+?) \(\d+ MiB, (\d+) MiB free\)")]
    private static partial Regex DeviceLine();
    [GeneratedRegex(@"NVIDIA|GeForce|Radeon RX|Radeon Pro|Arc [AB]\d", RegexOptions.IgnoreCase)]
    private static partial Regex Dedicated();
    [GeneratedRegex(@"context size|context window|exceed.*context|context.*too (?:small|long)", RegexOptions.IgnoreCase)]
    private static partial Regex ContextError();
}
