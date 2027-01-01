using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Nothing;

internal sealed class RemoteProviderClient : IDisposable
{
    public ChatGptSubscriptionAuth? SubscriptionAuth { get; set; }
    public ApiKeyPool KeyPool { get; } = new();

    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseProxy = true,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        EnableMultipleHttp2Connections = true,
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient _loopbackHttp = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private HttpClient ClientFor(Uri uri) =>
        uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? _loopbackHttp : _http;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public async Task<ModelPass> StreamChatAsync(
        ProviderConfig provider,
        string apiKey,
        string modelId,
        string? systemPrompt,
        IReadOnlyList<(string Role, object Content, ModelToolCall[]? ToolCalls, string? ToolCallId)> messages,
        object[] toolDefinitions,
        bool requireTool,
        int maxTokens,
        double? temperature,
        ThinkingLevel thinking,
        Action<bool, string> append,
        Action received,
        CancellationToken cancellation)
    {
        if (provider.EndpointType == ProviderEndpointType.ChatGptSubscription)
        {
            EnsureAuthorizedAndValid(provider, apiKey);
            return await StreamCodexResponsesAsync(provider, apiKey, modelId, systemPrompt,
                messages, toolDefinitions, requireTool, maxTokens, thinking, append, received, cancellation).ConfigureAwait(false);
        }

        string[] poolKeys = ResolveKeys(provider, apiKey);
        return await ExecuteWithKeyPoolAsync(
            provider,
            poolKeys,
            modelId,
            (activeModel, chosenKey, ct) =>
            {
                EnsureAuthorizedAndValid(provider, chosenKey);
                return provider.EndpointType switch
                {
                    ProviderEndpointType.OpenAiChatCompletions => StreamOpenAiAsync(provider, chosenKey, activeModel, systemPrompt,
                        messages, toolDefinitions, requireTool, maxTokens, temperature, thinking, append, received, ct),
                    ProviderEndpointType.AnthropicMessages => StreamAnthropicAsync(provider, chosenKey, activeModel, systemPrompt,
                        messages, toolDefinitions, maxTokens, thinking, append, received, ct),
                    ProviderEndpointType.GeminiGenerateContent => StreamGeminiAsync(provider, chosenKey, activeModel, systemPrompt,
                        messages, toolDefinitions, maxTokens, thinking, append, received, ct),
                    _ => throw new InferenceException($"Unsupported endpoint type: {provider.EndpointType}."),
                };
            },
            cancellation).ConfigureAwait(false);
    }

    private static string[] ResolveKeys(ProviderConfig provider, string suppliedKey)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(suppliedKey) && seen.Add(suppliedKey.Trim()))
            list.Add(suppliedKey.Trim());
        foreach (string k in ProviderSecrets.UnprotectAll(provider))
            if (seen.Add(k)) list.Add(k);
        return list.Count > 0 ? list.ToArray() : [""];
    }

    internal async Task<T> ExecuteWithKeyPoolAsync<T>(
        ProviderConfig provider,
        IReadOnlyList<string> keys,
        string primaryModel,
        Func<string, string, CancellationToken, Task<T>> invoke,
        CancellationToken cancellation)
    {
        string[] models = !string.IsNullOrWhiteSpace(provider.FallbackModel) &&
                          !string.Equals(provider.FallbackModel.Trim(), primaryModel.Trim(), StringComparison.OrdinalIgnoreCase)
            ? [primaryModel, provider.FallbackModel.Trim()]
            : [primaryModel];

        Exception? lastErr = null;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (string activeModel in models)
        {
            IReadOnlyList<string> ordered = KeyPool.OrderCandidates(provider.Id, keys, now);
            foreach (string key in ordered)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    T result = await invoke(activeModel, key, cancellation).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(key)) KeyPool.MarkSuccess(provider.Id, key);
                    return result;
                }
                catch (InferenceException ex) when (IsRateLimitOrQuotaError(ex))
                {
                    lastErr = ex;
                    if (!string.IsNullOrEmpty(key))
                        KeyPool.MarkRateLimited(provider.Id, key, retryAfter: null, DateTimeOffset.UtcNow);
                }
            }
        }
        throw lastErr ?? new InferenceException($"{provider.Name} failed across all configured API keys.");
    }

    internal static bool IsRateLimitOrQuotaError(Exception ex)
    {
        string msg = ex.Message ?? "";
        return msg.Contains("(429)", StringComparison.Ordinal) ||
               msg.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("rate_limit", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("quota exceeded", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("too many requests", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string> CompleteStructuredAsync(
        ProviderConfig provider,
        string apiKey,
        string systemInstruction,
        string userPrompt,
        JsonElement? jsonSchema,
        int maxTokens,
        double temperature,
        ThinkingLevel thinking,
        byte[]? optionalImagePng,
        CancellationToken cancellation)
    {
        EnsureAuthorizedAndValid(provider, apiKey);
        object userContent = optionalImagePng is not null && provider.SupportsVision
            ? new object[]
            {
                new { type = "image_url", image_url = new { url = "data:image/png;base64," + Convert.ToBase64String(optionalImagePng) } },
                new { type = "text", text = userPrompt },
            }
            : userPrompt;

        var msgs = new List<(string, object, ModelToolCall[]?, string?)> { ("user", userContent, null, null) };
        if (provider.EndpointType == ProviderEndpointType.OpenAiChatCompletions)
        {
            return await CompleteOpenAiNonStreamAsync(provider, apiKey, [("system", systemInstruction), ("user", userContent)], jsonSchema,
                maxTokens, temperature, thinking, cancellation).ConfigureAwait(false);
        }

        // Anthropic & Gemini cleanly reuse the streaming adapters with buffered output.
        var sb = new StringBuilder();
        ModelPass pass = await StreamChatAsync(provider, apiKey, provider.Model, systemInstruction, msgs,
            [], false, maxTokens, temperature, thinking,
            (isThought, chunk) => { if (!isThought) sb.Append(chunk); }, () => { }, cancellation).ConfigureAwait(false);
        return sb.Length > 0 ? sb.ToString() : pass.Text;
    }

    public async Task<string> CompleteMultiTurnStructuredAsync(
        ProviderConfig provider,
        string apiKey,
        IReadOnlyList<(string Role, object Content)> messages,
        JsonElement? jsonSchema,
        int maxTokens,
        double temperature,
        ThinkingLevel thinking,
        CancellationToken cancellation)
    {
        EnsureAuthorizedAndValid(provider, apiKey);
        if (provider.EndpointType == ProviderEndpointType.OpenAiChatCompletions)
        {
            string[] poolKeys = ResolveKeys(provider, apiKey);
            return await ExecuteWithKeyPoolAsync(
                provider,
                poolKeys,
                provider.Model,
                (activeModel, chosenKey, ct) => CompleteOpenAiNonStreamAsync(
                    provider with { Model = activeModel }, chosenKey, messages, jsonSchema,
                    maxTokens, temperature, thinking, ct),
                cancellation).ConfigureAwait(false);
        }

        string? sys = messages.FirstOrDefault(m => m.Role == "system").Content as string;
        var rest = messages.Where(m => m.Role != "system")
            .Select(m => (m.Role, m.Content, (ModelToolCall[]?)null, (string?)null))
            .ToList();
        var sb = new StringBuilder();
        ModelPass pass = await StreamChatAsync(provider, apiKey, provider.Model, sys, rest,
            [], false, maxTokens, temperature, thinking,
            (isThought, chunk) => { if (!isThought) sb.Append(chunk); }, () => { }, cancellation).ConfigureAwait(false);
        return sb.Length > 0 ? sb.ToString() : pass.Text;
    }

    public async Task<(bool Ok, string Message, long ElapsedMs)> TestConnectionAsync(
        ProviderConfig provider,
        string apiKey,
        ThinkingLevel thinking,
        CancellationToken cancellation)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            EnsureAuthorizedAndValid(provider, apiKey);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            string reply = await CompleteStructuredAsync(provider, apiKey,
                "Reply with OK only.", "ping", null, 64, 0.0, thinking, null, timeout.Token).ConfigureAwait(false);
            string trimmed = reply.ReplaceLineEndings(" ").Trim();
            if (trimmed.Length > 60) trimmed = trimmed[..59] + "…";
            return (true, $"Connected in {sw.ElapsedMilliseconds} ms ({(trimmed.Length == 0 ? "empty reply" : trimmed)})", sw.ElapsedMilliseconds);
        }
        catch (HttpRequestException ex) when (ProviderUrls.IsLoopback(provider.EndpointUrl))
        {
            Uri target = ProviderUrls.BuildModelsUri(provider);
            return (false, $"Cannot reach {target.Authority}. Ensure the local server is running. ({ProviderSecrets.Redact(ex.Message, apiKey)})", sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            string safe = ProviderSecrets.Redact(ex.Message, apiKey);
            return (false, safe, sw.ElapsedMilliseconds);
        }
    }

    /// <summary>
    /// Opens a persistent TCP/TLS socket to the remote provider with zero LLM tokens so Turn 1 skips handshake latency.
    /// </summary>
    public async Task WarmConnectionAsync(ProviderConfig provider, string apiKey, CancellationToken cancellation = default)
    {
        try
        {
            if (provider.EndpointType == ProviderEndpointType.ChatGptSubscription)
            {
                if (SubscriptionAuth is null || !SubscriptionAuth.Current.IsSignedIn) return;
                var (token, acct) = await SubscriptionAuth.GetValidAccessTokenAsync(false, cancellation).ConfigureAwait(false);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                cts.CancelAfter(TimeSpan.FromSeconds(4));
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{ChatGptSubscriptionAuth.ModelsEndpoint}?client_version=0.100.0");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.TryAddWithoutValidation("originator", ChatGptSubscriptionAuth.Originator);
                if (!string.IsNullOrWhiteSpace(acct)) req.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", acct);
                using HttpResponseMessage resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                return;
            }
            Uri uri = ProviderUrls.BuildModelsUri(provider);
            using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            cts2.CancelAfter(TimeSpan.FromSeconds(3));
            using var req2 = new HttpRequestMessage(HttpMethod.Get, uri);
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                if (provider.EndpointType == ProviderEndpointType.AnthropicMessages)
                {
                    req2.Headers.Add("x-api-key", apiKey);
                    req2.Headers.Add("anthropic-version", "2023-06-01");
                }
                else if (provider.EndpointType == ProviderEndpointType.GeminiGenerateContent)
                {
                    req2.Headers.Add("x-goog-api-key", apiKey);
                }
                else
                {
                    req2.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }
            }
            using HttpResponseMessage resp2 = await ClientFor(uri).SendAsync(req2, HttpCompletionOption.ResponseHeadersRead, cts2.Token).ConfigureAwait(false);
        }
        catch { }
    }

    private async Task<string> CompleteOpenAiNonStreamAsync(
        ProviderConfig provider,
        string apiKey,
        IReadOnlyList<(string Role, object Content)> messages,
        JsonElement? jsonSchema,
        int maxTokens,
        double temperature,
        ThinkingLevel thinking,
        CancellationToken cancellation)
    {
        Uri uri = ProviderUrls.BuildRequestUri(provider, stream: false);
        var body = new Dictionary<string, object>
        {
            ["model"] = provider.Model.Trim(),
            ["messages"] = messages.Select(m => (object)new { role = m.Role, content = m.Content }).ToArray(),
            ["stream"] = false,
            ["temperature"] = temperature,
        };
        body["max_tokens"] = Math.Clamp(maxTokens, 64, 8192);

        ApplyOpenAiThinking(body, provider, thinking, includeSummary: false);
        if (jsonSchema.HasValue)
        {
            body["response_format"] = new
            {
                type = "json_schema",
                json_schema = new { name = "computer_use_action", strict = false, schema = jsonSchema.Value },
            };
        }

        const int timeoutSec = 150;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
            try
            {
                HttpResponseMessage response = await SendOpenAiAsync(uri, apiKey, body, timeout.Token).ConfigureAwait(false);
                try
                {
                    // Gracefully strip reasoning_effort if an upstream OpenAI-compatible proxy rejects it.
                    if (!response.IsSuccessStatusCode && body.ContainsKey("reasoning_effort") &&
                        (int)response.StatusCode is 400 or 422)
                    {
                        string peek = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                        if (LooksLikeReasoningEffortRejection(peek))
                        {
                            response.Dispose();
                            body.Remove("reasoning_effort");
                            response = await SendOpenAiAsync(uri, apiKey, body, timeout.Token).ConfigureAwait(false);
                        }
                        else if (jsonSchema.HasValue && body.ContainsKey("response_format"))
                        {
                            response.Dispose();
                            body["response_format"] = new { type = "json_object" };
                            response = await SendOpenAiAsync(uri, apiKey, body, timeout.Token).ConfigureAwait(false);
                            if (!response.IsSuccessStatusCode && (int)response.StatusCode is 400 or 422)
                            {
                                response.Dispose();
                                body.Remove("response_format");
                                response = await SendOpenAiAsync(uri, apiKey, body, timeout.Token).ConfigureAwait(false);
                            }
                        }
                        else
                        {
                            throw BuildRemoteError(provider.Name, (int)response.StatusCode, peek, apiKey);
                        }
                    }
                    if (!response.IsSuccessStatusCode && jsonSchema.HasValue && body.ContainsKey("response_format") &&
                        (int)response.StatusCode is 400 or 422)
                    {
                        response.Dispose();
                        body["response_format"] = new { type = "json_object" };
                        response = await SendOpenAiAsync(uri, apiKey, body, timeout.Token).ConfigureAwait(false);
                        if (!response.IsSuccessStatusCode && (int)response.StatusCode is 400 or 422)
                        {
                            response.Dispose();
                            body.Remove("response_format");
                            response = await SendOpenAiAsync(uri, apiKey, body, timeout.Token).ConfigureAwait(false);
                        }
                    }

                    string rawBody = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                    int code = (int)response.StatusCode;
                    if (!response.IsSuccessStatusCode)
                    {
                        if (attempt == 0 && !cancellation.IsCancellationRequested && code is 408 or 429 or 502 or 503 or 504)
                        {
                            await Task.Delay(700, cancellation).ConfigureAwait(false);
                            continue;
                        }
                        throw BuildRemoteError(provider.Name, code, rawBody, apiKey);
                    }

                    using JsonDocument doc = JsonDocument.Parse(rawBody);
                    if (doc.RootElement.TryGetProperty("choices", out JsonElement choices) &&
                        choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0 &&
                        choices[0].TryGetProperty("message", out JsonElement msg))
                    {
                        string? content = ExtractMessageText(msg);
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
                        string? reasoning = Text(msg, "reasoning_content") ?? Text(msg, "reasoning");
                        if (!string.IsNullOrWhiteSpace(reasoning)) return reasoning;
                    }
                    throw new InferenceException($"{provider.Name} returned an empty response.");
                }
                finally
                {
                    response.Dispose();
                }
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                if (attempt == 0)
                {
                    await Task.Delay(700, cancellation).ConfigureAwait(false);
                    continue;
                }
                throw new InferenceException($"Timed out waiting for {provider.Name} ({timeoutSec}s).");
            }
            catch (IOException) when (attempt == 0 && !cancellation.IsCancellationRequested)
            {
                await Task.Delay(700, cancellation).ConfigureAwait(false);
            }
        }
        throw new InferenceException($"Timed out waiting for {provider.Name} ({timeoutSec}s).");
    }

    private async Task<ModelPass> StreamOpenAiAsync(
        ProviderConfig provider,
        string apiKey,
        string modelId,
        string? systemPrompt,
        IReadOnlyList<(string Role, object Content, ModelToolCall[]? ToolCalls, string? ToolCallId)> messages,
        object[] toolDefinitions,
        bool requireTool,
        int maxTokens,
        double? temperature,
        ThinkingLevel thinking,
        Action<bool, string> append,
        Action received,
        CancellationToken cancellation)
    {
        Uri uri = ProviderUrls.BuildRequestUri(provider, stream: true);
        var wireMsgs = new List<object>(messages.Count + 1);
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            wireMsgs.Add(new { role = "system", content = systemPrompt });

        foreach (var (role, content, calls, toolId) in messages)
        {
            if (calls is { Length: > 0 })
                wireMsgs.Add(new { role = "assistant", content, tool_calls = calls.Select(c => c.Definition) });
            else if (role == "tool" && toolId is not null)
                wireMsgs.Add(new { role = "tool", tool_call_id = toolId, content });
            else
                wireMsgs.Add(new { role, content });
        }

        var body = new Dictionary<string, object>
        {
            ["model"] = modelId.Trim(),
            ["messages"] = wireMsgs,
            ["stream"] = true,
        };
        if (maxTokens > 0)
            body["max_tokens"] = maxTokens;
        if (temperature.HasValue)
            body["temperature"] = temperature.Value;

        ApplyOpenAiThinking(body, provider, thinking, includeSummary: provider.SendReasoningSummary && thinking != ThinkingLevel.Instant && thinking != ThinkingLevel.Off);
        if (toolDefinitions.Length > 0 && provider.SupportsTools)
        {
            body["tools"] = toolDefinitions;
            body["tool_choice"] = requireTool ? "required" : "auto";
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        TimeSpan idle = TimeSpan.FromMinutes(3);
        timeout.CancelAfter(idle);

        HttpResponseMessage response = await SendOpenAiAsync(uri, apiKey, body, timeout.Token).ConfigureAwait(false);
        try
        {
            // Some OpenAI-compatible servers (Ollama, LM Studio, older proxies) reject "reasoning_effort": "none".
            if (!response.IsSuccessStatusCode && body.ContainsKey("reasoning_effort") && (int)response.StatusCode is 400 or 422)
            {
                string peek = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (LooksLikeReasoningEffortRejection(peek))
                {
                    response.Dispose();
                    body.Remove("reasoning_effort");
                    response = await SendOpenAiAsync(uri, apiKey, body, timeout.Token).ConfigureAwait(false);
                }
                else
                {
                    throw BuildRemoteError(provider.Name, (int)response.StatusCode, peek, apiKey);
                }
            }
            if (!response.IsSuccessStatusCode)
            {
                string err = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                throw BuildRemoteError(provider.Name, (int)response.StatusCode, err, apiKey);
            }

            using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            var textSb = new StringBuilder();
            var thinkSb = new StringBuilder();
            var callsMap = new SortedDictionary<int, (string? Id, StringBuilder Name, StringBuilder Args)>();
            bool showReasoning = thinking != ThinkingLevel.Off && thinking != ThinkingLevel.Instant;
            string? finish = null;

            while (await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
            {
                timeout.CancelAfter(idle);
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                string payload = line[5..].TrimStart();
                if (payload == "[DONE]") break;
                if (string.IsNullOrEmpty(payload)) continue;

                JsonDocument packet;
                try { packet = JsonDocument.Parse(payload); }
                catch (JsonException) { continue; }
                using (packet)
                {
                    if (packet.RootElement.TryGetProperty("error", out _))
                        throw BuildRemoteError(provider.Name, 500, payload, apiKey);
                    if (!packet.RootElement.TryGetProperty("choices", out JsonElement choices) || choices.GetArrayLength() == 0)
                        continue;

                    JsonElement choice = choices[0];
                    finish = Text(choice, "finish_reason") ?? finish;
                    if (!choice.TryGetProperty("delta", out JsonElement delta)) continue;

                    string? thought = Text(delta, "reasoning_content") ?? Text(delta, "reasoning");
                    if (!string.IsNullOrEmpty(thought))
                    {
                        received();
                        if (showReasoning) { thinkSb.Append(thought); append(true, thought); }
                    }
                    if (Text(delta, "content") is { Length: > 0 } token)
                    {
                        received();
                        textSb.Append(token);
                        append(false, token);
                    }
                    if (delta.TryGetProperty("tool_calls", out JsonElement tcArr) && tcArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement tc in tcArr.EnumerateArray())
                        {
                            int idx = tc.TryGetProperty("index", out JsonElement pIdx) && pIdx.TryGetInt32(out int v) ? v : callsMap.Count;
                            if (!callsMap.TryGetValue(idx, out var state))
                                callsMap[idx] = state = (null, new(), new());
                            string? id = Text(tc, "id");
                            if (state.Id is null && id is not null) state.Id = id;
                            if (tc.TryGetProperty("function", out JsonElement fn))
                            {
                                if (Text(fn, "name") is { } n) state.Name.Append(n);
                                if (Text(fn, "arguments") is { } a) state.Args.Append(a);
                            }
                            callsMap[idx] = state;
                            received();
                        }
                    }
                }
            }

            ModelToolCall[] toolCalls = callsMap.Values
                .Select(c => new ModelToolCall(c.Id ?? $"call_{Guid.NewGuid():N}", c.Name.ToString(), c.Args.ToString()))
                .ToArray();
            return new(textSb.ToString(), thinkSb.ToString(), toolCalls, finish, provider.ContextLimit, false);
        }
        finally
        {
            response.Dispose();
        }
    }

    private async Task<ModelPass> StreamAnthropicAsync(
        ProviderConfig provider,
        string apiKey,
        string modelId,
        string? systemPrompt,
        IReadOnlyList<(string Role, object Content, ModelToolCall[]? ToolCalls, string? ToolCallId)> messages,
        object[] toolDefinitions,
        int maxTokens,
        ThinkingLevel thinking,
        Action<bool, string> append,
        Action received,
        CancellationToken cancellation)
    {
        Uri uri = ProviderUrls.BuildRequestUri(provider, stream: true);
        var wireMsgs = new List<object>();
        foreach (var (role, content, calls, toolId) in messages)
        {
            if (calls is { Length: > 0 })
            {
                var blocks = new List<object>();
                if (content is string s && !string.IsNullOrEmpty(s))
                    blocks.Add(new { type = "text", text = s });
                foreach (ModelToolCall c in calls)
                {
                    object inputObj = ParseJsonOrEmptyObject(c.Arguments);
                    blocks.Add(new { type = "tool_use", id = c.Id, name = c.Name, input = inputObj });
                }
                wireMsgs.Add(new { role = "assistant", content = blocks });
            }
            else if (role == "tool" && toolId is not null)
            {
                wireMsgs.Add(new { role = "user", content = new object[] { new { type = "tool_result", tool_use_id = toolId, content = content?.ToString() ?? "" } } });
            }
            else
            {
                wireMsgs.Add(new { role = role == "assistant" ? "assistant" : "user", content = ToAnthropicContent(content) });
            }
        }

        int budget = thinking switch
        {
            ThinkingLevel.Low => 2048,
            ThinkingLevel.Medium => 8192,
            ThinkingLevel.High or ThinkingLevel.XHigh => 16384,
            _ => 0,
        };
        int outTokens = maxTokens > 0 ? Math.Max(maxTokens, budget > 0 ? budget + 1024 : maxTokens) : (budget > 0 ? budget + 4096 : 4096);

        var body = new Dictionary<string, object>
        {
            ["model"] = modelId.Trim(),
            ["messages"] = wireMsgs,
            ["max_tokens"] = outTokens,
            ["stream"] = true,
        };
        if (!string.IsNullOrWhiteSpace(systemPrompt)) body["system"] = systemPrompt;
        if (budget > 0) body["thinking"] = new { type = "enabled", budget_tokens = budget };
        if (toolDefinitions.Length > 0 && provider.SupportsTools)
        {
            var aTools = new List<object>();
            foreach (object td in toolDefinitions)
            {
                using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(td));
                if (doc.RootElement.TryGetProperty("function", out JsonElement fn))
                {
                    aTools.Add(new
                    {
                        name = Text(fn, "name") ?? "",
                        description = Text(fn, "description") ?? "",
                        input_schema = fn.TryGetProperty("parameters", out JsonElement prms) ? prms.Clone() : JsonDocument.Parse("{}").RootElement,
                    });
                }
            }
            body["tools"] = aTools;
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, uri);
        if (!string.IsNullOrEmpty(apiKey)) req.Headers.Add("x-api-key", apiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");
        req.Content = JsonContent.Create(body, options: JsonOpts);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using HttpResponseMessage response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string err = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            throw BuildRemoteError(provider.Name, (int)response.StatusCode, err, apiKey);
        }

        using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var textSb = new StringBuilder();
        var thinkSb = new StringBuilder();
        var callsMap = new SortedDictionary<int, (string Id, string Name, StringBuilder Args)>();
        string? finish = null;

        while (await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string payload = line[5..].TrimStart();
            if (string.IsNullOrEmpty(payload)) continue;
            using JsonDocument pkt = JsonDocument.Parse(payload);
            string? evtType = Text(pkt.RootElement, "type");
            if (evtType == "content_block_start" &&
                pkt.RootElement.TryGetProperty("content_block", out JsonElement blk) &&
                Text(blk, "type") == "tool_use")
            {
                int idx = pkt.RootElement.GetProperty("index").GetInt32();
                callsMap[idx] = (Text(blk, "id") ?? $"call_{Guid.NewGuid():N}", Text(blk, "name") ?? "", new());
            }
            else if (evtType == "content_block_delta" && pkt.RootElement.TryGetProperty("delta", out JsonElement delta))
            {
                string? dt = Text(delta, "type");
                if (dt == "text_delta" && Text(delta, "text") is { Length: > 0 } t)
                {
                    received(); textSb.Append(t); append(false, t);
                }
                else if (dt == "thinking_delta" && Text(delta, "thinking") is { Length: > 0 } th)
                {
                    received(); if (budget > 0) { thinkSb.Append(th); append(true, th); }
                }
                else if (dt == "input_json_delta" && Text(delta, "partial_json") is { } pj)
                {
                    int idx = pkt.RootElement.GetProperty("index").GetInt32();
                    if (callsMap.TryGetValue(idx, out var c)) c.Args.Append(pj);
                    received();
                }
            }
            else if (evtType == "message_delta" && pkt.RootElement.TryGetProperty("delta", out JsonElement md))
            {
                finish = Text(md, "stop_reason") ?? finish;
            }
        }

        ModelToolCall[] callsOut = callsMap.Values.Select(c => new ModelToolCall(c.Id, c.Name, c.Args.Length == 0 ? "{}" : c.Args.ToString())).ToArray();
        return new(textSb.ToString(), thinkSb.ToString(), callsOut, finish, provider.ContextLimit, false);
    }

    private async Task<ModelPass> StreamGeminiAsync(
        ProviderConfig provider,
        string apiKey,
        string modelId,
        string? systemPrompt,
        IReadOnlyList<(string Role, object Content, ModelToolCall[]? ToolCalls, string? ToolCallId)> messages,
        object[] toolDefinitions,
        int maxTokens,
        ThinkingLevel thinking,
        Action<bool, string> append,
        Action received,
        CancellationToken cancellation)
    {
        Uri uri = ProviderUrls.BuildRequestUri(provider, stream: true);
        var contents = new List<object>();
        foreach (var (role, content, calls, toolId) in messages)
        {
            var parts = new List<object>();
            if (calls is { Length: > 0 })
            {
                if (content is string s && !string.IsNullOrEmpty(s)) parts.Add(new { text = s });
                foreach (ModelToolCall c in calls)
                    parts.Add(new { functionCall = new { name = c.Name, args = ParseJsonOrEmptyObject(c.Arguments) } });
                contents.Add(new { role = "model", parts });
            }
            else if (role == "tool" && toolId is not null)
            {
                parts.Add(new { functionResponse = new { name = toolId, response = new { result = content?.ToString() ?? "" } } });
                contents.Add(new { role = "user", parts });
            }
            else
            {
                contents.Add(new { role = role == "assistant" ? "model" : "user", parts = ToGeminiParts(content) });
            }
        }

        int budget = thinking switch
        {
            ThinkingLevel.Off or ThinkingLevel.Instant => 0,
            ThinkingLevel.Low => 1024,
            ThinkingLevel.Medium => 8192,
            ThinkingLevel.High or ThinkingLevel.XHigh => 24576,
            _ => -1,
        };
        var genConfig = new Dictionary<string, object>();
        if (maxTokens > 0) genConfig["maxOutputTokens"] = maxTokens;
        if (budget >= 0) genConfig["thinkingConfig"] = new { thinkingBudget = budget, includeThoughts = budget > 0 };

        var body = new Dictionary<string, object>
        {
            ["contents"] = contents,
            ["generationConfig"] = genConfig,
        };
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            body["systemInstruction"] = new { parts = new[] { new { text = systemPrompt } } };

        using var req = new HttpRequestMessage(HttpMethod.Post, uri);
        if (!string.IsNullOrEmpty(apiKey)) req.Headers.Add("x-goog-api-key", apiKey);
        req.Content = JsonContent.Create(body, options: JsonOpts);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using HttpResponseMessage response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string err = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            throw BuildRemoteError(provider.Name, (int)response.StatusCode, err, apiKey);
        }

        using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var textSb = new StringBuilder();
        var thinkSb = new StringBuilder();
        var callsOut = new List<ModelToolCall>();
        string? finish = null;

        while (await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            string payload = line[5..].TrimStart();
            if (string.IsNullOrEmpty(payload)) continue;
            using JsonDocument pkt = JsonDocument.Parse(payload);
            if (!pkt.RootElement.TryGetProperty("candidates", out JsonElement cands) || cands.GetArrayLength() == 0) continue;
            JsonElement cand = cands[0];
            finish = Text(cand, "finishReason") ?? finish;
            if (!cand.TryGetProperty("content", out JsonElement cObj) || !cObj.TryGetProperty("parts", out JsonElement parts)) continue;
            foreach (JsonElement part in parts.EnumerateArray())
            {
                bool isThought = part.TryGetProperty("thought", out JsonElement thFlag) && thFlag.ValueKind == JsonValueKind.True;
                if (Text(part, "text") is { Length: > 0 } t)
                {
                    received();
                    if (isThought) { if (budget > 0) { thinkSb.Append(t); append(true, t); } }
                    else { textSb.Append(t); append(false, t); }
                }
                if (part.TryGetProperty("functionCall", out JsonElement fc))
                {
                    string name = Text(fc, "name") ?? "";
                    string args = fc.TryGetProperty("args", out JsonElement a) ? a.GetRawText() : "{}";
                    callsOut.Add(new(name, name, args));
                    received();
                }
            }
        }
        return new(textSb.ToString(), thinkSb.ToString(), callsOut.ToArray(), finish, provider.ContextLimit, false);
    }

    private async Task<HttpResponseMessage> SendOpenAiAsync(Uri uri, string apiKey, Dictionary<string, object> body, CancellationToken cancellation)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, uri);
        if (!string.IsNullOrEmpty(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Content = JsonContent.Create(body, options: JsonOpts);
        try
        {
            return await ClientFor(uri).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        }
        catch (HttpRequestException) when (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            throw new InferenceException($"Cannot reach local endpoint at {uri.Authority}. Start the local API server and retry.");
        }
    }

    private async Task<ModelPass> StreamCodexResponsesAsync(
        ProviderConfig provider,
        string fallbackToken,
        string modelId,
        string? systemPrompt,
        IReadOnlyList<(string Role, object Content, ModelToolCall[]? ToolCalls, string? ToolCallId)> messages,
        object[] toolDefinitions,
        bool requireTool,
        int maxTokens,
        ThinkingLevel thinking,
        Action<bool, string> append,
        Action received,
        CancellationToken cancellation)
    {
        string token = fallbackToken;
        string? accountId = null;
        if (SubscriptionAuth is not null && SubscriptionAuth.Current.IsSignedIn)
            (token, accountId) = await SubscriptionAuth.GetValidAccessTokenAsync(false, cancellation).ConfigureAwait(false);
        else if (string.IsNullOrWhiteSpace(token))
            throw new InferenceException("Connect your ChatGPT account in Settings → Computer Use first.");

        var inputItems = new List<object>(messages.Count);
        foreach (var (role, content, calls, toolId) in messages)
        {
            if (calls is { Length: > 0 })
            {
                if (content is string s && !string.IsNullOrEmpty(s))
                    inputItems.Add(new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = s } } });
                foreach (ModelToolCall c in calls)
                    inputItems.Add(new { type = "function_call", call_id = c.Id, name = c.Name, arguments = string.IsNullOrWhiteSpace(c.Arguments) ? "{}" : c.Arguments });
            }
            else if (role == "tool" && toolId is not null)
            {
                inputItems.Add(new { type = "function_call_output", call_id = toolId, output = content?.ToString() ?? "" });
            }
            else
            {
                bool isAssistant = role.Equals("assistant", StringComparison.OrdinalIgnoreCase);
                inputItems.Add(new { type = "message", role = isAssistant ? "assistant" : "user", content = ToResponsesContent(content, isAssistant) });
            }
        }

        var body = new Dictionary<string, object>
        {
            ["model"] = string.IsNullOrWhiteSpace(modelId) ? ChatGptSubscriptionAuth.DefaultModel : modelId.Trim(),
            ["instructions"] = string.IsNullOrWhiteSpace(systemPrompt) ? "You are a helpful assistant." : systemPrompt,
            ["input"] = inputItems,
            ["store"] = false,
            ["stream"] = true,
        };
        if (thinking is not (ThinkingLevel.Off or ThinkingLevel.Instant))
        {
            string effort = thinking switch
            {
                ThinkingLevel.Low => "low",
                ThinkingLevel.Medium => "medium",
                ThinkingLevel.High => "high",
                ThinkingLevel.XHigh => "xhigh",
                _ => "medium",
            };
            body["reasoning"] = provider.SendReasoningSummary
                ? new Dictionary<string, object> { ["effort"] = effort, ["summary"] = "auto" }
                : new Dictionary<string, object> { ["effort"] = effort };
        }
        if (toolDefinitions.Length > 0 && provider.SupportsTools)
        {
            var rTools = new List<object>();
            foreach (object td in toolDefinitions)
            {
                using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(td));
                if (doc.RootElement.TryGetProperty("function", out JsonElement fn))
                {
                    rTools.Add(new
                    {
                        type = "function",
                        name = Text(fn, "name") ?? "",
                        description = Text(fn, "description") ?? "",
                        parameters = fn.TryGetProperty("parameters", out JsonElement prms) ? prms.Clone() : JsonDocument.Parse("{}").RootElement,
                    });
                }
            }
            if (rTools.Count > 0)
            {
                body["tools"] = rTools;
                body["tool_choice"] = requireTool ? "required" : "auto";
            }
        }

        Uri uri = new(ChatGptSubscriptionAuth.ResponsesEndpoint);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            using var req = new HttpRequestMessage(HttpMethod.Post, uri);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            req.Headers.TryAddWithoutValidation("originator", ChatGptSubscriptionAuth.Originator);
            req.Headers.TryAddWithoutValidation("User-Agent", $"codex_cli_rs/{ChatGptSubscriptionAuth.ClientVersion}");
            if (!string.IsNullOrWhiteSpace(accountId))
                req.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", accountId);
            req.Content = JsonContent.Create(body, options: JsonOpts);

            using HttpResponseMessage response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if ((int)response.StatusCode == 401 && attempt == 0 && SubscriptionAuth is not null)
            {
                (token, accountId) = await SubscriptionAuth.GetValidAccessTokenAsync(forceRefresh: true, cancellation).ConfigureAwait(false);
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                string err = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                // Some ChatGPT subscription models reject reasoning.summary; retry once without summary before failing!
                if ((int)response.StatusCode == 400 && attempt == 0 &&
                    err.Contains("summary", StringComparison.OrdinalIgnoreCase) &&
                    body.TryGetValue("reasoning", out object? rObj) &&
                    rObj is Dictionary<string, object> rDict && rDict.Remove("summary"))
                {
                    continue;
                }
                throw BuildRemoteError("ChatGPT", (int)response.StatusCode, err, token);
            }

            using Stream stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            var textSb = new StringBuilder();
            var thinkSb = new StringBuilder();
            var calls = new List<ModelToolCall>();
            bool showReasoning = thinking is not (ThinkingLevel.Off or ThinkingLevel.Instant);
            string? currentEvent = null;
            string? finish = null;

            while (await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(3));
                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    currentEvent = line[6..].Trim();
                    continue;
                }
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                string payload = line[5..].TrimStart();
                if (payload == "[DONE]") break;
                if (string.IsNullOrEmpty(payload)) continue;

                JsonDocument? pkt = null;
                try { pkt = JsonDocument.Parse(payload); }
                catch (JsonException) { continue; }
                using (pkt)
                {
                    string evtType = Text(pkt.RootElement, "type") ?? currentEvent ?? "";
                    if (evtType == "response.output_text.delta")
                    {
                        if (Text(pkt.RootElement, "delta") is { Length: > 0 } delta)
                        {
                            received();
                            textSb.Append(delta);
                            append(false, delta);
                        }
                    }
                    else if (evtType == "response.reasoning_summary_text.delta")
                    {
                        if (Text(pkt.RootElement, "delta") is { Length: > 0 } rDelta)
                        {
                            received();
                            if (showReasoning)
                            {
                                thinkSb.Append(rDelta);
                                append(true, rDelta);
                            }
                        }
                    }
                    else if (evtType == "response.output_item.done" &&
                             pkt.RootElement.TryGetProperty("item", out JsonElement item) &&
                             Text(item, "type") == "function_call")
                    {
                        string callId = Text(item, "call_id") ?? Text(item, "id") ?? $"call_{Guid.NewGuid():N}";
                        string name = Text(item, "name") ?? "";
                        string args = Text(item, "arguments") ?? "{}";
                        calls.Add(new ModelToolCall(callId, name, args));
                        received();
                    }
                    else if (evtType == "response.completed")
                    {
                        finish = "stop";
                    }
                    else if (evtType is "error" or "response.failed")
                    {
                        throw BuildRemoteError("ChatGPT", 500, payload, token);
                    }
                }
            }
            return new(textSb.ToString(), thinkSb.ToString(), calls.ToArray(), finish, provider.ContextLimit, false);
        }
        throw new InferenceException("ChatGPT authorization expired. Sign in again in Settings.");
    }

    private static object[] ToResponsesContent(object content, bool isAssistant)
    {
        if (content is string s)
            return [new { type = isAssistant ? "output_text" : "input_text", text = s }];
        try
        {
            using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(content));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return [new { type = isAssistant ? "output_text" : "input_text", text = content.ToString() ?? "" }];
            var list = new List<object>();
            foreach (JsonElement el in doc.RootElement.EnumerateArray())
            {
                string? t = Text(el, "type");
                if (t == "text")
                    list.Add(new { type = isAssistant ? "output_text" : "input_text", text = Text(el, "text") ?? "" });
                else if (t == "image_url" && el.TryGetProperty("image_url", out JsonElement iu) && Text(iu, "url") is { Length: > 0 } dataUrl)
                    list.Add(new { type = "input_image", image_url = dataUrl });
            }
            return list.Count > 0 ? list.ToArray() : [new { type = isAssistant ? "output_text" : "input_text", text = "" }];
        }
        catch
        {
            return [new { type = isAssistant ? "output_text" : "input_text", text = content?.ToString() ?? "" }];
        }
    }

    public async Task<(bool Ok, string[] Models, string? Error)> ListModelsAsync(
        ProviderConfig provider,
        string apiKey,
        CancellationToken cancellation)
    {
        try
        {
            if (provider.EndpointType == ProviderEndpointType.ChatGptSubscription)
            {
                if (SubscriptionAuth is null || !SubscriptionAuth.Current.IsSignedIn)
                    return (false, ChatGptSubscriptionAuth.FallbackModels.Select(m => m.Slug).ToArray(), "Sign in to your ChatGPT account first.");
                var (ok, models, note) = await SubscriptionAuth.FetchAvailableModelsAsync(cancellation).ConfigureAwait(false);
                return (true, models.Select(m => m.Slug).ToArray(), ok ? null : note);
            }
            if (ProviderUrls.Validate(provider.EndpointUrl) is { } urlErr)
                return (false, [], urlErr);

            Uri uri = ProviderUrls.BuildModelsUri(provider);
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            if (!string.IsNullOrEmpty(apiKey))
            {
                if (provider.EndpointType == ProviderEndpointType.AnthropicMessages)
                {
                    req.Headers.Add("x-api-key", apiKey);
                    req.Headers.Add("anthropic-version", "2023-06-01");
                }
                else if (provider.EndpointType == ProviderEndpointType.GeminiGenerateContent)
                {
                    req.Headers.Add("x-goog-api-key", apiKey);
                }
                else
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            using HttpResponseMessage resp = await ClientFor(uri).SendAsync(req, timeout.Token).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, [], $"HTTP {(int)resp.StatusCode} from {uri.Host}. Check endpoint URL and API key.");

            using JsonDocument doc = JsonDocument.Parse(body);
            var list = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in data.EnumerateArray())
                    if (Text(item, "id") is { Length: > 0 } id) list.Add(id);
            }
            else if (doc.RootElement.TryGetProperty("models", out JsonElement models) && models.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in models.EnumerateArray())
                {
                    string? raw = Text(item, "name") ?? Text(item, "id");
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    list.Add(raw.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? raw[7..] : raw);
                }
            }

            string[] distinct = list.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray();
            return distinct.Length > 0
                ? (true, distinct, null)
                : (false, [], $"No models returned by {uri.Host}. Enter the model ID manually.");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return (false, [], "Fetching models timed out.");
        }
        catch (HttpRequestException ex) when (ProviderUrls.IsLoopback(provider.EndpointUrl))
        {
            Uri target = ProviderUrls.BuildModelsUri(provider);
            return (false, [], $"Cannot reach {target.Authority}. Ensure the local server is running. ({ProviderSecrets.Redact(ex.Message, apiKey)})");
        }
        catch (Exception ex)
        {
            return (false, [], ProviderSecrets.Redact(ex.Message, apiKey));
        }
    }

    private static bool LooksLikeReasoningEffortRejection(string body) =>
        body.Contains("reasoning_effort", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("unrecognized", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("unknown field", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("unknown parameter", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("extra_forbidden", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
        body.Contains("invalid", StringComparison.OrdinalIgnoreCase);

    internal static void ApplyOpenAiThinking(Dictionary<string, object> body, ProviderConfig provider, ThinkingLevel thinking, bool includeSummary)
    {
        // Explicitly disable server-side thinking tokens when Off/Instant (saves 2–8s per Computer Use turn!).
        body["reasoning_effort"] = thinking switch
        {
            ThinkingLevel.Off or ThinkingLevel.Instant => "none",
            ThinkingLevel.Low => "low",
            ThinkingLevel.Medium => "medium",
            ThinkingLevel.High => "high",
            ThinkingLevel.XHigh => "xhigh",
            _ => "none",
        };
    }

    private static object ToAnthropicContent(object content)
    {
        if (content is string s) return s;
        using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(content));
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return content.ToString() ?? "";
        var parts = new List<object>();
        foreach (JsonElement el in doc.RootElement.EnumerateArray())
        {
            string? type = Text(el, "type");
            if (type == "text") parts.Add(new { type = "text", text = Text(el, "text") ?? "" });
            else if (type == "image_url" && el.TryGetProperty("image_url", out JsonElement iu) &&
                     TryParseDataUri(Text(iu, "url"), out string mime, out string b64))
                parts.Add(new { type = "image", source = new { type = "base64", media_type = mime, data = b64 } });
        }
        return parts;
    }

    private static object[] ToGeminiParts(object content)
    {
        if (content is string s) return [new { text = s }];
        using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(content));
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [new { text = content.ToString() ?? "" }];
        var parts = new List<object>();
        foreach (JsonElement el in doc.RootElement.EnumerateArray())
        {
            string? type = Text(el, "type");
            if (type == "text") parts.Add(new { text = Text(el, "text") ?? "" });
            else if (type == "image_url" && el.TryGetProperty("image_url", out JsonElement iu) &&
                     TryParseDataUri(Text(iu, "url"), out string mime, out string b64))
                parts.Add(new { inlineData = new { mimeType = mime, data = b64 } });
        }
        return parts.ToArray();
    }

    private static bool TryParseDataUri(string? uri, out string mime, out string base64)
    {
        mime = "image/png";
        base64 = "";
        if (string.IsNullOrEmpty(uri) || !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return false;
        int semi = uri.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
        if (semi <= 5) return false;
        mime = uri[5..semi];
        base64 = uri[(semi + 8)..];
        return true;
    }

    private static object ParseJsonOrEmptyObject(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : JsonDocument.Parse("{}").RootElement;
        }
        catch (JsonException) { return JsonDocument.Parse("{}").RootElement; }
    }

    private static string? ExtractMessageText(JsonElement msg)
    {
        if (!msg.TryGetProperty("content", out JsonElement c)) return null;
        if (c.ValueKind == JsonValueKind.String) return c.GetString();
        if (c.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (JsonElement part in c.EnumerateArray())
                if (Text(part, "text") is { } t) sb.Append(t);
            return sb.ToString();
        }
        return null;
    }

    private static void EnsureAuthorizedAndValid(ProviderConfig provider, string apiKey)
    {
        if (provider.EndpointType == ProviderEndpointType.ChatGptSubscription) return;
        if (ProviderUrls.Validate(provider.EndpointUrl) is { } urlErr)
            throw new InferenceException(urlErr);
        if (provider.RequiresApiKey && string.IsNullOrWhiteSpace(apiKey))
            throw new InferenceException($"Add an API key for {provider.Name} in AI providers settings.");
    }

    private static InferenceException BuildRemoteError(string providerName, int statusCode, string body, string apiKey)
    {
        string safe = ProviderSecrets.Redact(body, apiKey);
        string msg = $"{providerName} API error ({statusCode})";
        try
        {
            using JsonDocument doc = JsonDocument.Parse(safe);
            if (doc.RootElement.TryGetProperty("error", out JsonElement e))
            {
                string? detail = e.ValueKind == JsonValueKind.String ? e.GetString() : Text(e, "message");
                if (!string.IsNullOrWhiteSpace(detail))
                    msg = $"{providerName} ({statusCode}): {detail}";
            }
            else if (Text(doc.RootElement, "message") is { Length: > 0 } m)
            {
                msg = $"{providerName} ({statusCode}): {m}";
            }
        }
        catch (JsonException)
        {
            if (!string.IsNullOrWhiteSpace(safe))
                msg = $"{providerName} ({statusCode}): {(safe.Length > 200 ? safe[..200] + "…" : safe)}";
        }
        return new InferenceException(msg, retryOnCpu: false, diagnostic: safe);
    }

    private static string? Text(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public void Dispose()
    {
        _http.Dispose();
        _loopbackHttp.Dispose();
    }
}
