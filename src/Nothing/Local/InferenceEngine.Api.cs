using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Nothing;

internal sealed partial class InferenceEngine
{
    internal async Task<ModelPass> CompleteRemoteApiAsync(ModelSlot model, ApiChatRequest completion,
        Action<bool, string>? append, CancellationToken cancellation)
    {
        ProviderConfig provider = model.RemoteProvider
            ?? throw new LocalApiException("Model is not a remote provider.", "invalid_request", 400);
        string apiKey = ProviderSecrets.Unprotect(provider.ProtectedApiKey);

        string? systemPrompt = null;
        var sysSb = new StringBuilder();
        var wireMsgs = new List<(string Role, object Content, ModelToolCall[]? ToolCalls, string? ToolCallId)>();
        if (completion.Body.TryGetValue("messages", out object? rawMsgs) && rawMsgs is List<object> list)
        {
            foreach (object item in list)
            {
                if (item is not Dictionary<string, object?> msg) continue;
                string role = msg.TryGetValue("role", out object? r) ? (r as string ?? "user") : "user";
                object content = UnwrapApiContent(msg.TryGetValue("content", out object? c) ? c : null);
                if (role == "system")
                {
                    string sysText = content as string ?? ExtractTextFromParts(content);
                    if (!string.IsNullOrWhiteSpace(sysText))
                    {
                        if (sysSb.Length > 0) sysSb.Append("\n\n");
                        sysSb.Append(sysText);
                    }
                    continue;
                }
                ModelToolCall[]? calls = null;
                if (role == "assistant" && msg.TryGetValue("tool_calls", out object? rawCalls) && rawCalls is JsonElement callsEl && callsEl.ValueKind == JsonValueKind.Array)
                {
                    var parsedCalls = new List<ModelToolCall>();
                    foreach (JsonElement tc in callsEl.EnumerateArray())
                    {
                        string id = tc.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
                            ? idEl.GetString()! : $"call_{Guid.NewGuid():N}";
                        string name = "";
                        string args = "{}";
                        if (tc.TryGetProperty("function", out JsonElement fn) && fn.ValueKind == JsonValueKind.Object)
                        {
                            if (fn.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String)
                                name = nEl.GetString()!;
                            if (fn.TryGetProperty("arguments", out JsonElement aEl))
                                args = aEl.ValueKind == JsonValueKind.String ? aEl.GetString()! : aEl.GetRawText();
                        }
                        if (!string.IsNullOrEmpty(name))
                            parsedCalls.Add(new ModelToolCall(id, name, args));
                    }
                    if (parsedCalls.Count > 0) calls = parsedCalls.ToArray();
                }
                string? toolCallId = msg.TryGetValue("tool_call_id", out object? tid) && tid is JsonElement tidEl && tidEl.ValueKind == JsonValueKind.String
                    ? tidEl.GetString() : null;
                wireMsgs.Add((role, content, calls, toolCallId));
            }
        }
        if (sysSb.Length > 0) systemPrompt = sysSb.ToString();

        object[] toolDefs = [];
        if (completion.Body.TryGetValue("tools", out object? rawTools) && rawTools is JsonElement toolsEl && toolsEl.ValueKind == JsonValueKind.Array)
            toolDefs = toolsEl.EnumerateArray().Select(t => (object)t.Clone()).ToArray();
        bool requireTool = completion.Body.TryGetValue("tool_choice", out object? tcChoice) &&
            tcChoice is JsonElement tcEl && tcEl.ValueKind == JsonValueKind.String &&
            string.Equals(tcEl.GetString(), "required", StringComparison.OrdinalIgnoreCase);

        ThinkingLevel level = completion.ReasoningEffort switch
        {
            "off" or "none" => ThinkingLevel.Off,
            "minimal" or "low" => ThinkingLevel.Low,
            "medium" => ThinkingLevel.Medium,
            "high" => ThinkingLevel.High,
            "xhigh" => ThinkingLevel.XHigh,
            _ => provider.DefaultThinking,
        };

        try
        {
            return await _remote.StreamChatAsync(
                provider, apiKey, model.Alias, systemPrompt, wireMsgs, toolDefs, requireTool,
                completion.MaxTokens ?? -1, completion.Temperature, level,
                append ?? ((_, _) => { }), () => { }, cancellation).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new InferenceException($"Couldn't reach {provider.Name}: {ProviderSecrets.Redact(ex.Message, apiKey)}");
        }
        catch (IOException ex)
        {
            throw new InferenceException($"{provider.Name} connection interrupted: {ProviderSecrets.Redact(ex.Message, apiKey)}");
        }
    }

    private static object UnwrapApiContent(object? raw) => raw switch
    {
        null => "",
        string s => s,
        JsonElement el when el.ValueKind == JsonValueKind.String => el.GetString() ?? "",
        JsonElement el when el.ValueKind == JsonValueKind.Null => "",
        JsonElement el => el.Clone(),
        _ => raw,
    };

    private static string ExtractTextFromParts(object content)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(content));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return content.ToString() ?? "";
            var sb = new StringBuilder();
            foreach (JsonElement el in doc.RootElement.EnumerateArray())
            {
                if (Text(el, "type") == "text" && Text(el, "text") is { Length: > 0 } t)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(t);
                }
            }
            return sb.ToString();
        }
        catch { return content.ToString() ?? ""; }
    }

    internal async Task CompleteApiAsync(ModelSlot model, ApiChatRequest completion, bool cpuOnly,
        Func<HttpResponseMessage, Task> write, CancellationToken cancellation)
    {
        long requestedContext = (long)completion.EstimatedPromptTokens + (completion.MaxTokens ?? 1024) + 256;
        int context = model.InitialContext;
        while (context < requestedContext && context < model.ContextLimit)
            context = Math.Min(context * 2, model.ContextLimit);

        await _gate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            bool retriedContext = false;
            bool retriedWithoutThinking = false;
            while (true)
            {
                Session session = await EnsureSession(model, context, cpuOnly, _ => { }, cancellation).ConfigureAwait(false);
                bool startedWriting = false;
                try
                {
#if NOTHING_LAPTOP
                    if (model.UsesInferSsd)
                    {
                        int prompt = await InferSsdPromptTokensAsync(session.Process, completion.Body, cancellation).ConfigureAwait(false);
                        int available = session.Context - prompt;
                        if (available <= 0) throw new ContextException(prompt);
                        completion.Body["max_tokens"] = Math.Min(available, completion.MaxTokens ?? available);
                    }
#endif
                    using var request = MakeRequest(session.Process, HttpMethod.Post, "v1/chat/completions");
                    request.Content = JsonContent.Create(completion.Body, options: EngineProcess.RequestJson);
                    using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                        cancellation).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        string rawError = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
                        bool serverError = (int)response.StatusCode >= 500;
                        Exception error = ToInferenceError(rawError, serverError, (int)response.StatusCode);
                        if (error is ContextException || serverError) throw error;

                        string diag = (error as InferenceException)?.Diagnostic ?? rawError;
                        if (!retriedWithoutThinking && (int)response.StatusCode is 400 or 422 &&
                            (diag.Contains("reasoning_effort", StringComparison.OrdinalIgnoreCase) ||
                             diag.Contains("chat_template_kwargs", StringComparison.OrdinalIgnoreCase)))
                        {
                            retriedWithoutThinking = true;
                            completion.Body.Remove("reasoning_effort");
                            completion.Body.Remove("chat_template_kwargs");
                            continue;
                        }
                        string safeDetail = diag.Replace(session.Process.Token, "[local key]", StringComparison.Ordinal);
#if NOTHING_LAPTOP
                        safeDetail = Nothing.ComputerUse.PrivacyRedactor.RedactForLog(safeDetail);
#else
                        safeDetail = safeDetail.ReplaceLineEndings(" ");
#endif
                        if (safeDetail.Length > 360) safeDetail = safeDetail[..360] + "…";
                        string message = string.IsNullOrWhiteSpace(safeDetail)
                            ? "The model rejected the messages, tools, or generation settings."
                            : $"The model rejected the request: {safeDetail}";
                        throw new LocalApiException(message, "backend_rejected",
                            (int)(response.StatusCode == HttpStatusCode.BadRequest ? HttpStatusCode.BadRequest : HttpStatusCode.UnprocessableEntity));
                    }
                    startedWriting = true;
                    await write(response).ConfigureAwait(false);
                    return;
                }
                catch (ContextException error) when (!retriedContext && context < model.ContextLimit)
                {
                    retriedContext = true;
                    context = Math.Min(model.ContextLimit, Math.Max(context * 2, error.Tokens + 1024));
                }
                catch (ContextException)
                {
                    throw new LocalApiException($"The request exceeds the model's {model.ContextLimit:N0}-token context.",
                        "context_length_exceeded");
                }
                catch (Exception error) when (!startedWriting && !cancellation.IsCancellationRequested && session.Gpu &&
                    (error is HttpRequestException or IOException || error is InferenceException { RetryOnCpu: true }))
                {
                    RecordGpuFailure(model.File);
                    Reset();
                }
                catch (Exception error) when (!cancellation.IsCancellationRequested && error is HttpRequestException or IOException)
                {
                    Reset();
                    throw new InferenceException("The local model connection closed. Retry the request.");
                }
            }
        }
        finally { _gate.Release(); }
    }
}
