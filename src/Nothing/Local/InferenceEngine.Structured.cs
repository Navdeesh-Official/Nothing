#if NOTHING_LAPTOP
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace Nothing;

internal interface IInferenceBackend
{
    Nothing.ComputerUse.InferenceTimings? LastTimings { get; }

    Task<string> CompleteStructuredAsync(
        ModelSlot model,
        string systemInstruction,
        string userPrompt,
        JsonElement? jsonSchema,
        bool cpuOnly,
        int maxTokens,
        double temperature,
        Action<EngineStatus> status,
        CancellationToken cancellation,
        byte[]? optionalImagePng = null,
        InferSsdReasoning qwenReasoning = InferSsdReasoning.Off,
        bool allowThinking = false);

    Task<string> CompleteMultiTurnStructuredAsync(
        ModelSlot model,
        IReadOnlyList<(string Role, object Content)> messages,
        JsonElement? jsonSchema,
        bool cpuOnly,
        int maxTokens,
        double temperature,
        Action<EngineStatus> status,
        CancellationToken cancellation,
        bool hasImage = false,
        InferSsdReasoning qwenReasoning = InferSsdReasoning.Off,
        bool allowThinking = false,
        int slotId = 0,
        ThinkingLevel? thinkingOverride = null);

    Task<string> CompleteQuickTextAsync(
        ModelSlot model,
        string systemInstruction,
        string userPrompt,
        bool cpuOnly,
        int maxTokens,
        double temperature,
        Action<EngineStatus> status,
        CancellationToken cancellation);
}

internal sealed partial class InferenceEngine : IInferenceBackend
{
    public Nothing.ComputerUse.InferenceTimings? LastTimings { get; private set; }
    public bool HasActiveMainSession => _current is { Process.HasExited: false };

    public Task WarmRemoteConnectionAsync(ModelSlot model, CancellationToken cancellation = default)
    {
        if (model.RemoteProvider is not { } rp) return Task.CompletedTask;
        string apiKey = ProviderSecrets.Unprotect(rp.ProtectedApiKey);
        return _remote.WarmConnectionAsync(rp, apiKey, cancellation);
    }

    public Task<string> CompleteStructuredAsync(
        ModelSlot model,
        string systemInstruction,
        string userPrompt,
        JsonElement? jsonSchema,
        bool cpuOnly,
        int maxTokens,
        double temperature,
        Action<EngineStatus> status,
        CancellationToken cancellation,
        byte[]? optionalImagePng = null,
        InferSsdReasoning qwenReasoning = InferSsdReasoning.Off,
        bool allowThinking = false)
    {
        object userContent = optionalImagePng is not null && model.Vision
            ? new object[]
            {
                new { type = "image_url", image_url = new { url = "data:image/png;base64," + Convert.ToBase64String(optionalImagePng) } },
                new { type = "text", text = userPrompt },
            }
            : userPrompt;
        return CompleteMultiTurnStructuredAsync(
            model,
            [("system", systemInstruction), ("user", userContent)],
            jsonSchema,
            cpuOnly,
            maxTokens,
            temperature,
            status,
            cancellation,
            hasImage: optionalImagePng is not null && model.Vision,
            qwenReasoning: qwenReasoning,
            allowThinking: allowThinking);
    }

    /// <summary>
    /// Multi-turn structured completion keeping prefix messages 100% byte-identical across turns,
    /// pinning id_slot=0 with cache_prompt=true on llama-server for >85% KV-cache reuse.
    /// </summary>
    public async Task<string> CompleteMultiTurnStructuredAsync(
        ModelSlot model,
        IReadOnlyList<(string Role, object Content)> messages,
        JsonElement? jsonSchema,
        bool cpuOnly,
        int maxTokens,
        double temperature,
        Action<EngineStatus> status,
        CancellationToken cancellation,
        bool hasImage = false,
        InferSsdReasoning qwenReasoning = InferSsdReasoning.Off,
        bool allowThinking = false,
        int slotId = 0,
        ThinkingLevel? thinkingOverride = null)
    {
        var wallSw = Stopwatch.StartNew();

        if (model.RemoteProvider is { } remoteProvider)
        {
            string apiKey = ProviderSecrets.Unprotect(remoteProvider.ProtectedApiKey);
            ThinkingLevel level = thinkingOverride ?? (allowThinking ? remoteProvider.DefaultThinking : ThinkingLevel.Off);
            int budgetTokens = level is not (ThinkingLevel.Off or ThinkingLevel.Instant)
                ? Math.Max(maxTokens, 1024) : maxTokens;
            string res = await _remote.CompleteMultiTurnStructuredAsync(
                remoteProvider, apiKey, messages, jsonSchema,
                budgetTokens, temperature, level, cancellation).ConfigureAwait(false);
            wallSw.Stop();
            LastTimings = new(0, 0, 0, 0, 0, 0, wallSw.Elapsed.TotalMilliseconds);
            return res;
        }

        int charSum = 0;
        foreach (var (_, c) in messages)
            if (c is string s) charSum += s.Length;
        int est = (charSum / 3) + Math.Max(256, maxTokens) + 512;
        if (hasImage) est += InferencePlan.ImageTokenLimit;
        int context = Math.Clamp(Math.Max(model.InitialContext, est), 4096, model.ContextLimit);

        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            Session session = await EnsureSession(model, context, cpuOnly, status, cancellation).ConfigureAwait(false);
            var wireMsgs = messages.Select(m => (object)new { role = m.Role, content = m.Content }).ToArray();

            bool isMageVlVision = hasImage && Nothing.ComputerUse.MageVlAdapter.IsMageVlModel(model);
            var body = new Dictionary<string, object>
            {
                ["model"] = model.Alias,
                ["messages"] = wireMsgs,
                ["stream"] = false,
                ["max_tokens"] = Math.Clamp(isMageVlVision ? Math.Max(maxTokens, 512) : maxTokens, 64, 4096),
                ["temperature"] = isMageVlVision ? Math.Max(temperature, 0.2) : temperature,
                ["top_p"] = 0.90,
                ["top_k"] = 20,
                ["cache_prompt"] = true,
                ["id_slot"] = slotId,
            };
            if (isMageVlVision)
                body["repeat_penalty"] = 1.05;

            if (model.UsesInferSsd)
                body["chat_template_kwargs"] = InferSsdThinking(qwenReasoning);
            else
            {
                body["chat_template_kwargs"] = new { enable_thinking = allowThinking };
                if (!allowThinking) body["reasoning_effort"] = "none";
            }

            if (jsonSchema.HasValue && !model.UsesInferSsd)
            {
                body["response_format"] = new
                {
                    type = "json_schema",
                    json_schema = new { name = "computer_use_action", strict = true, schema = jsonSchema.Value },
                };
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(150));

            try
            {
                HttpResponseMessage response;
                try
                {
                    response = await SendOnceAsync(session, body, timeout.Token).ConfigureAwait(false);
                }
                catch (HttpRequestException) when (session.Process.HasExited && !timeout.IsCancellationRequested)
                {
                    Reset();
                    session = await EnsureSession(model, context, cpuOnly, status, timeout.Token).ConfigureAwait(false);
                    response = await SendOnceAsync(session, body, timeout.Token).ConfigureAwait(false);
                }
                using (response)
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        string err = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                        throw ToInferenceError(err, (int)response.StatusCode >= 500);
                    }

                    JsonDocument? doc = await response.Content.ReadFromJsonAsync<JsonDocument>(timeout.Token).ConfigureAwait(false);
                    using (doc)
                    {
                        wallSw.Stop();
                        if (doc is not null)
                        {
                            LastTimings = ReadTimings(doc.RootElement, wallSw.Elapsed.TotalMilliseconds);
                            if (doc.RootElement.TryGetProperty("choices", out JsonElement choices) &&
                                choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
                                choices[0].TryGetProperty("message", out JsonElement message))
                            {
                                string? content = Text(message, "content");
                                if (!string.IsNullOrWhiteSpace(content))
                                {
                                    int thinkEnd = content.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
                                    if (thinkEnd >= 0)
                                    {
                                        string stripped = content[(thinkEnd + 8)..].Trim();
                                        if (!string.IsNullOrWhiteSpace(stripped)) return stripped;
                                    }
                                    return content;
                                }
                                string? reasoning = Text(message, "reasoning_content");
                                if (!string.IsNullOrWhiteSpace(reasoning)) return reasoning;
                            }
                        }
                    }
                    throw new InferenceException("The local model returned an empty structured response.");
                }
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new InferenceException($"Timed out waiting for local model ({model.DisplayName}) after 150s.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static Nothing.ComputerUse.InferenceTimings ReadTimings(JsonElement root, double wallMs)
    {
        if (!root.TryGetProperty("timings", out JsonElement t))
            return new(0, 0, 0, 0, 0, 0, wallMs);
        int cacheN = t.TryGetProperty("cache_n", out var cn) && cn.TryGetInt32(out int cnv) ? cnv : 0;
        int promptN = t.TryGetProperty("prompt_n", out var pn) && pn.TryGetInt32(out int pnv) ? pnv : 0;
        double promptMs = t.TryGetProperty("prompt_ms", out var pm) && pm.TryGetDouble(out double pmv) ? pmv : 0;
        int predN = t.TryGetProperty("predicted_n", out var prn) && prn.TryGetInt32(out int prnv) ? prnv : 0;
        double predMs = t.TryGetProperty("predicted_ms", out var prm) && prm.TryGetDouble(out double prmv) ? prmv : 0;
        double tps = t.TryGetProperty("predicted_per_second", out var pt) && pt.TryGetDouble(out double ptv) ? ptv : 0;
        return new(cacheN, promptN, promptMs, predN, predMs, tps, wallMs);
    }

    private async Task<HttpResponseMessage> SendOnceAsync(Session session, Dictionary<string, object> body, CancellationToken cancellation)
    {
        using var request = MakeRequest(session.Process, HttpMethod.Post, "v1/chat/completions");
        request.Content = JsonContent.Create(body, options: EngineProcess.RequestJson);
        return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellation).ConfigureAwait(false);
    }

    public bool HasWarmVocaela => _vocaelaSession is { Process.HasExited: false };

    public async Task<string> CompleteVocaelaActionAsync(
        ModelSlot vocaelaModel,
        string systemPrompt,
        string instruction,
        byte[] imagePng,
        bool cpuOnly,
        CancellationToken cancellation)
    {
        await _vocaelaGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            Session session = await EnsureVocaelaSidecarAsync(vocaelaModel, cpuOnly, cancellation).ConfigureAwait(false);
            var body = new Dictionary<string, object>
            {
                ["model"] = vocaelaModel.Alias,
                ["messages"] = new object[]
                {
                    new { role = "system", content = systemPrompt },
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "image_url", image_url = new { url = "data:image/png;base64," + Convert.ToBase64String(imagePng) } },
                            new { type = "text", text = instruction },
                        },
                    },
                },
                ["stream"] = false,
                ["max_tokens"] = 96,
                ["temperature"] = 0.0,
                ["cache_prompt"] = true,
                ["id_slot"] = 0,
                ["stop"] = new[] { "</Action>", "<|reserved_special_token_51|>", "<end_of_utterance>" },
            };

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                using HttpResponseMessage response = await SendOnceAsync(session, body, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    string err = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                    throw ToInferenceError(err, (int)response.StatusCode >= 500);
                }
                JsonDocument? doc = await response.Content.ReadFromJsonAsync<JsonDocument>(timeout.Token).ConfigureAwait(false);
                using (doc)
                {
                    if (doc is not null && doc.RootElement.TryGetProperty("choices", out JsonElement choices) &&
                        choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
                        choices[0].TryGetProperty("message", out JsonElement message))
                    {
                        string? content = Text(message, "content");
                        if (!string.IsNullOrWhiteSpace(content)) return content;
                    }
                }
                throw new InferenceException("Vocaela-500M returned an empty action response.");
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new InferenceException("Timed out waiting for Vocaela-500M after 45s.");
            }
        }
        finally
        {
            _vocaelaGate.Release();
        }
    }

    private async Task<Session> EnsureVocaelaSidecarAsync(ModelSlot model, bool cpuOnly, CancellationToken cancellation)
    {
        const int sidecarContext = 2048;
        if (_vocaelaSession is { } running && running.Model == model && running.CpuOnly == cpuOnly && !running.Process.HasExited)
            return running;

        ResetVocaela();
        if (model.MissingFile is { } missing)
            throw new InferenceException($"Missing {missing}. Check the Models folder.");
        if (!File.Exists(model.File) || (model.Vision && !File.Exists(model.Projector)))
            throw new InferenceException("Couldn't find Vocaela-500M model files.");

        // Reserve headroom on the detected GPU VRAM budget before starting a sidecar.
        if (!cpuOnly && File.Exists(_paths.Server(vulkan: true)))
        {
            Device[] liveDevices = await DetectDevices(cancellation).ConfigureAwait(false);
            long modelMiB = (new FileInfo(model.File).Length + (model.Vision ? new FileInfo(model.Projector!).Length : 0)) / (1024 * 1024);
            long needMiB = modelMiB + 750L;
            Device? gpu = liveDevices.Where(d => d.FreeMiB >= needMiB)
                .OrderByDescending(d => Dedicated().IsMatch(d.Name))
                .ThenByDescending(d => d.FreeMiB).FirstOrDefault();
            if (gpu is not null)
            {
                try
                {
                    _vocaelaSession = await Start(model, sidecarContext, cpuOnly: false, gpu, cancellation, imageMaxTokensOverride: 1024).ConfigureAwait(false);
                    return _vocaelaSession;
                }
                catch (InferenceException) { }
            }
        }

        _vocaelaSession = await Start(model, sidecarContext, cpuOnly: true, gpu: null, cancellation, imageMaxTokensOverride: 1024).ConfigureAwait(false);
        return _vocaelaSession;
    }

    public async Task<string> CompleteQuickTextAsync(
        ModelSlot model,
        string systemInstruction,
        string userPrompt,
        bool cpuOnly,
        int maxTokens,
        double temperature,
        Action<EngineStatus> status,
        CancellationToken cancellation) =>
        await CompleteStructuredAsync(model, systemInstruction, userPrompt, null, cpuOnly, maxTokens, temperature,
            status, cancellation, allowThinking: false).ConfigureAwait(false);

    /// <summary>
    /// Ultra-low-latency streaming plain-text completion for Live Call voice replies.
    /// Zero thinking-token bloat, works with both remote providers (ChatGPT/OpenAI/Claude/Gemini)
    /// and local llama-server SSE with KV-cache reuse.
    /// </summary>
    public async Task<string> StreamQuickTextAsync(
        ModelSlot model,
        string systemInstruction,
        IReadOnlyList<(string Role, string Content)> history,
        bool cpuOnly,
        int maxTokens,
        double temperature,
        Action<string> onToken,
        CancellationToken cancellation)
    {
        if (model.RemoteProvider is { } remoteProvider)
        {
            string apiKey = ProviderSecrets.Unprotect(remoteProvider.ProtectedApiKey);
            var msgs = history
                .Select(m => (m.Role, (object)m.Content, (ModelToolCall[]?)null, (string?)null))
                .ToList();
            var sb = new System.Text.StringBuilder();
            ModelPass pass = await _remote.StreamChatAsync(
                remoteProvider, apiKey, model.Alias, systemInstruction, msgs,
                toolDefinitions: [], requireTool: false,
                maxTokens: Math.Clamp(maxTokens, 64, 512),
                temperature: temperature,
                thinking: ThinkingLevel.Off,
                append: (isThought, chunk) =>
                {
                    if (isThought || string.IsNullOrEmpty(chunk)) return;
                    sb.Append(chunk);
                    onToken(chunk);
                },
                received: () => { },
                cancellation: cancellation).ConfigureAwait(false);
            return sb.Length > 0 ? sb.ToString() : pass.Text;
        }

        int est = systemInstruction.Length / 3 + maxTokens + 512;
        foreach (var (_, c) in history) est += c.Length / 3;
        int context = Math.Clamp(Math.Max(model.InitialContext, est), 4096, model.ContextLimit);

        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            Session session = await EnsureSession(model, context, cpuOnly, _ => { }, cancellation).ConfigureAwait(false);
            var wireMsgs = new List<object>(history.Count + 1)
            {
                new { role = "system", content = systemInstruction },
            };
            foreach (var (role, content) in history)
                wireMsgs.Add(new { role, content });

            var body = new Dictionary<string, object>
            {
                ["model"] = model.Alias,
                ["messages"] = wireMsgs,
                ["stream"] = true,
                ["max_tokens"] = Math.Clamp(maxTokens, 64, 512),
                ["temperature"] = temperature,
                ["top_p"] = 0.90,
                ["cache_prompt"] = true,
                ["id_slot"] = 0,
            };
            if (model.UsesInferSsd)
                body["chat_template_kwargs"] = InferSsdThinking(InferSsdReasoning.Off);
            else
            {
                body["chat_template_kwargs"] = new { enable_thinking = false };
                body["reasoning_effort"] = "none";
            }

            using var req = MakeRequest(session.Process, HttpMethod.Post, "v1/chat/completions");
            req.Content = JsonContent.Create(body, options: EngineProcess.RequestJson);
            using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                string err = await resp.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
                throw ToInferenceError(err, (int)resp.StatusCode >= 500);
            }

            using Stream stream = await resp.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            var sb = new System.Text.StringBuilder();
            var reasoningSb = new System.Text.StringBuilder();
            var rawTagBuf = new System.Text.StringBuilder();
            bool inThink = false;
            while (await reader.ReadLineAsync(cancellation).ConfigureAwait(false) is { } line)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                string payload = line[5..].TrimStart();
                if (payload == "[DONE]" || payload.Length == 0) break;
                using JsonDocument pkt = JsonDocument.Parse(payload);
                if (!pkt.RootElement.TryGetProperty("choices", out JsonElement choices) || choices.GetArrayLength() == 0) continue;
                if (!choices[0].TryGetProperty("delta", out JsonElement delta)) continue;
                if (Text(delta, "reasoning_content") is { Length: > 0 } rc)
                    reasoningSb.Append(rc);
                string? chunk = Text(delta, "content");
                if (string.IsNullOrEmpty(chunk)) continue;

                // Buffer partial <think> / </think> tags across SSE chunks cleanly so nothing leaks or gets swallowed.
                rawTagBuf.Append(chunk);
                while (rawTagBuf.Length > 0)
                {
                    string cur = rawTagBuf.ToString();
                    if (inThink)
                    {
                        int end = cur.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
                        if (end >= 0)
                        {
                            rawTagBuf.Remove(0, end + 8);
                            inThink = false;
                            continue;
                        }
                        if (cur.Length > 8) rawTagBuf.Remove(0, cur.Length - 8);
                        break;
                    }
                    int start = cur.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
                    if (start >= 0)
                    {
                        if (start > 0)
                        {
                            string before = cur[..start];
                            sb.Append(before);
                            onToken(before);
                        }
                        rawTagBuf.Remove(0, start + 7);
                        inThink = true;
                        continue;
                    }
                    int maybeOpen = cur.LastIndexOf('<');
                    if (maybeOpen >= 0 && cur.Length - maybeOpen <= 7 &&
                        "<think>".StartsWith(cur[maybeOpen..], StringComparison.OrdinalIgnoreCase))
                    {
                        if (maybeOpen > 0)
                        {
                            string safe = cur[..maybeOpen];
                            sb.Append(safe);
                            onToken(safe);
                            rawTagBuf.Remove(0, maybeOpen);
                        }
                        break;
                    }
                    sb.Append(cur);
                    onToken(cur);
                    rawTagBuf.Clear();
                }
            }
            if (!inThink && rawTagBuf.Length > 0)
            {
                string tail = rawTagBuf.ToString();
                sb.Append(tail);
                onToken(tail);
            }
            string finalOut = sb.ToString();
            if (string.IsNullOrWhiteSpace(finalOut) && reasoningSb.Length > 0)
                return reasoningSb.ToString().Trim();
            return finalOut;
        }
        finally
        {
            _gate.Release();
        }
    }
}
#endif
