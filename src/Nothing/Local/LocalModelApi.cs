using System.Net.Http;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Nothing;

internal sealed record ApiModel(string Id, string Name, string Kind, string Backend, bool Vision, int? ContextLength,
    bool IsRemote = false, bool ComputerUseOnly = false)
{
    public static ApiModel From(ModelSlot slot, string? idOverride = null) =>
        new(idOverride ?? slot.Alias, slot.DisplayName, "chat",
            slot.RemoteProvider is { } rp ? rp.Name : slot.UsesInferSsd ? "InferSSD" : "llama.cpp",
            slot.Vision, slot.ContextLimit, slot.IsRemote, slot.IsComputerUseOnly);

    public object ToResponse() => new
    {
        id = Id, @object = "model", created = 0L, owned_by = "nothing",
        name = Name, kind = Kind, backend = Backend, vision = Vision, context_length = ContextLength,
        is_remote = IsRemote, computer_use_only = ComputerUseOnly,
    };
}

internal sealed record LocalModelSnapshot(ModelCatalog Catalog, bool CpuOnly, bool Thinking, InferSsdReasoning QwenReasoning);

internal sealed class LocalModelApi(
    InferenceEngine engine,
    Func<LocalModelSnapshot> readModels,
    SemaphoreSlim work,
    SemaphoreSlim? remoteWork = null,
    Func<object>? readStatus = null,
    Func<string[]>? readImageModelIds = null)
{
    private readonly SemaphoreSlim _remoteWork = remoteWork ?? new SemaphoreSlim(4);

    internal static (ApiModel Model, ModelSlot Slot)[] ResolveChatModels(ModelCatalog catalog)
    {
        var available = catalog.Slots.Where(slot => slot.IsAvailable).ToArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolved = new List<(ApiModel, ModelSlot)>(available.Length);
        foreach (ModelSlot slot in available)
        {
            string id = slot.Alias;
            if (!seen.Add(id))
            {
                string suffix = slot.RemoteProvider?.Id ?? $"slot-{slot.Slot}";
                id = $"{slot.Alias}@{suffix}";
                if (!seen.Add(id)) id = $"{slot.Alias}@{suffix}-{slot.Slot}";
            }
            resolved.Add((ApiModel.From(slot, id), slot));
        }
        return resolved.ToArray();
    }

    public ApiModel[] Models() => [.. ResolveChatModels(readModels().Catalog).Select(entry => entry.Model)];

    public void Map(IEndpointRouteBuilder app, Func<ApiModel[]> allModels)
    {
        app.MapGet("/v1/health", () =>
        {
            var status = readStatus?.Invoke();
            if (status is not null) return Results.Json(status);
            ApiModel[] models = allModels();
            return Results.Json(new
            {
                status = "ok",
                version = typeof(LocalModelApi).Assembly.GetName().Version?.ToString(3) ?? "2.7.0",
                busy = work.CurrentCount == 0,
                models = new
                {
                    chat = models.Count(m => m.Kind == "chat"),
                    remote = models.Count(m => m.IsRemote),
                    image = models.Count(m => m.Kind == "image"),
                },
            });
        });
        app.MapGet("/v1/models", () => Results.Json(new { @object = "list", data = allModels().Select(model => model.ToResponse()) }));
        app.MapGet("/v1/models/{**id}", (HttpContext context, string id) =>
        {
            string decoded = Uri.UnescapeDataString(id);
            ApiModel? model = allModels().FirstOrDefault(m => string.Equals(m.Id, decoded, StringComparison.Ordinal))
                ?? allModels().FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal));
            return model is null ? Error(context, "Unknown model ID. Use GET /v1/models to list available models.", "model_not_found", 404)
                : Results.Json(model.ToResponse());
        });
        app.MapPost("/v1/chat/completions", CompleteAsync);
    }

    private async Task CompleteAsync(HttpContext context)
    {
        CancellationToken cancellation = context.RequestAborted;
        using JsonDocument payload = await ReadJsonAsync(context).ConfigureAwait(false);
        JsonElement body = payload.RootElement;
        string modelId = ApiChatRequest.String(body, "model") ?? throw new LocalApiException("Provide the model ID.");
        LocalModelSnapshot snapshot = readModels();
        var entries = ResolveChatModels(snapshot.Catalog);
        var match = entries.FirstOrDefault(entry => string.Equals(entry.Model.Id, modelId, StringComparison.Ordinal));
        if (match.Slot is null)
        {
            if (readImageModelIds?.Invoke().Contains(modelId, StringComparer.OrdinalIgnoreCase) == true)
                throw new LocalApiException("This model ID is an image checkpoint. Use POST /v1/images/generations instead.", "wrong_model_kind", 400);
            throw new LocalApiException("Unknown chat model ID. Use GET /v1/models to list available models.", "model_not_found", 404);
        }

        ApiModel apiModel = match.Model;
        ModelSlot model = match.Slot;
        ApiChatRequest request = ApiChatRequest.Read(body, model, snapshot.Thinking, snapshot.QwenReasoning);

        if (model.IsRemote)
        {
            if (!_remoteWork.Wait(0))
                throw new LocalApiException("Too many concurrent remote API requests. Retry shortly.", "server_busy", 429);
            try { await CompleteRemoteAsync(context, apiModel, model, request, cancellation).ConfigureAwait(false); }
            finally { _remoteWork.Release(); }
            return;
        }

        if (!work.Wait(0))
            throw new LocalApiException("The local model is busy. Retry after a request finishes.", "server_busy", 429);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            TimeSpan idle = TimeSpan.FromMinutes(15);
            timeout.CancelAfter(idle);
            try
            {
                await engine.CompleteApiAsync(model, request, snapshot.CpuOnly,
                    response => WriteCompletionAsync(context, response, timeout, idle), timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new LocalApiException("The local model stopped responding.", "model_timeout", 504);
            }
        }
        finally { work.Release(); }
    }

    private async Task CompleteRemoteAsync(HttpContext context, ApiModel apiModel, ModelSlot model,
        ApiChatRequest request, CancellationToken cancellation)
    {
        string completionId = "chatcmpl-" + Guid.NewGuid().ToString("N")[..24];
        long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));

        try
        {
            if (!request.Stream)
            {
                ModelPass nonStreamPass = await engine.CompleteRemoteApiAsync(model, request, append: null, timeout.Token).ConfigureAwait(false);
                int completionTokens = (int)InferencePlan.Estimate(nonStreamPass.Text + nonStreamPass.Thought);
                string finish = NormalizeFinishReason(nonStreamPass.Finish, nonStreamPass.Calls.Length > 0);
                var message = new Dictionary<string, object?> { ["role"] = "assistant", ["content"] = nonStreamPass.Calls.Length > 0 && nonStreamPass.Text.Length == 0 ? null : nonStreamPass.Text };
                if (!string.IsNullOrEmpty(nonStreamPass.Thought)) message["reasoning_content"] = nonStreamPass.Thought;
                if (nonStreamPass.Calls.Length > 0) message["tool_calls"] = nonStreamPass.Calls.Select(c => c.Definition).ToArray();
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsJsonAsync(new
                {
                    id = completionId,
                    @object = "chat.completion",
                    created,
                    model = apiModel.Id,
                    choices = new[] { new { index = 0, message, finish_reason = finish } },
                    usage = new
                    {
                        prompt_tokens = request.EstimatedPromptTokens,
                        completion_tokens = completionTokens,
                        total_tokens = request.EstimatedPromptTokens + completionTokens,
                    },
                }, timeout.Token).ConfigureAwait(false);
                return;
            }

            var channel = Channel.CreateUnbounded<(bool IsThought, string Text)>(new UnboundedChannelOptions { SingleReader = true });
            int completionChars = 0;
            bool startedSse = false;

            async Task EnsureSseStartedAsync()
            {
                if (startedSse) return;
                startedSse = true;
                context.Response.ContentType = "text/event-stream; charset=utf-8";
                context.Response.Headers["X-Accel-Buffering"] = "no";
                await WriteSseEventAsync(context, new
                {
                    id = completionId,
                    @object = "chat.completion.chunk",
                    created,
                    model = apiModel.Id,
                    choices = new[] { new { index = 0, delta = new { role = "assistant" }, finish_reason = (string?)null } },
                }, timeout.Token).ConfigureAwait(false);
            }

            async Task PumpAsync()
            {
                await foreach (var (isThought, text) in channel.Reader.ReadAllAsync(timeout.Token).ConfigureAwait(false))
                {
                    await EnsureSseStartedAsync().ConfigureAwait(false);
                    completionChars += text.Length;
                    object delta = isThought ? new { reasoning_content = text } : new { content = text };
                    await WriteSseEventAsync(context, new
                    {
                        id = completionId,
                        @object = "chat.completion.chunk",
                        created,
                        model = apiModel.Id,
                        choices = new[] { new { index = 0, delta, finish_reason = (string?)null } },
                    }, timeout.Token).ConfigureAwait(false);
                }
            }

            Task pump = PumpAsync();
            ModelPass pass;
            try
            {
                pass = await engine.CompleteRemoteApiAsync(model, request,
                    (isThought, chunk) => channel.Writer.TryWrite((isThought, chunk)), timeout.Token).ConfigureAwait(false);
                channel.Writer.TryComplete();
                await pump.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
                try { await pump.ConfigureAwait(false); } catch { }
                throw;
            }

            await EnsureSseStartedAsync().ConfigureAwait(false);

            if (pass.Calls.Length > 0)
            {
                object[] toolDeltas = pass.Calls.Select((c, i) => (object)new
                {
                    index = i,
                    id = c.Id,
                    type = "function",
                    function = new { name = c.Name, arguments = c.Arguments },
                }).ToArray();
                await WriteSseEventAsync(context, new
                {
                    id = completionId,
                    @object = "chat.completion.chunk",
                    created,
                    model = apiModel.Id,
                    choices = new[] { new { index = 0, delta = new { tool_calls = toolDeltas }, finish_reason = (string?)null } },
                }, timeout.Token).ConfigureAwait(false);
            }

            string finishReason = NormalizeFinishReason(pass.Finish, pass.Calls.Length > 0);
            await WriteSseEventAsync(context, new
            {
                id = completionId,
                @object = "chat.completion.chunk",
                created,
                model = apiModel.Id,
                choices = new[] { new { index = 0, delta = new { }, finish_reason = finishReason } },
            }, timeout.Token).ConfigureAwait(false);

            if (request.IncludeUsage)
            {
                int completionTokens = completionChars > 0 ? Math.Max(1, (completionChars + 2) / 3) : 0;
                await WriteSseEventAsync(context, new
                {
                    id = completionId,
                    @object = "chat.completion.chunk",
                    created,
                    model = apiModel.Id,
                    choices = Array.Empty<object>(),
                    usage = new
                    {
                        prompt_tokens = request.EstimatedPromptTokens,
                        completion_tokens = completionTokens,
                        total_tokens = request.EstimatedPromptTokens + completionTokens,
                    },
                }, timeout.Token).ConfigureAwait(false);
            }
            await context.Response.WriteAsync("data: [DONE]\n\n", timeout.Token).ConfigureAwait(false);
            await context.Response.Body.FlushAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new LocalApiException("The remote model timed out.", "model_timeout", 504);
        }
    }

    private static async Task WriteSseEventAsync(HttpContext context, object payload, CancellationToken cancellation)
    {
        string json = JsonSerializer.Serialize(payload, EngineProcess.RequestJson);
        await context.Response.WriteAsync($"data: {json}\n\n", cancellation).ConfigureAwait(false);
        await context.Response.Body.FlushAsync(cancellation).ConfigureAwait(false);
    }

    private static string NormalizeFinishReason(string? raw, bool hasToolCalls)
    {
        if (hasToolCalls) return "tool_calls";
        return (raw ?? "stop").ToLowerInvariant() switch
        {
            "max_tokens" or "length" => "length",
            "tool_use" or "tool_calls" => "tool_calls",
            "content_filter" or "safety" => "content_filter",
            _ => "stop",
        };
    }

    private static async Task WriteCompletionAsync(HttpContext context, HttpResponseMessage response,
        CancellationTokenSource timeout, TimeSpan idle)
    {
        bool streaming = response.Content.Headers.ContentType?.MediaType == "text/event-stream";
        context.Response.ContentType = streaming ? "text/event-stream; charset=utf-8" : "application/json; charset=utf-8";
        if (streaming) context.Response.Headers["X-Accel-Buffering"] = "no";
        await using Stream input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var buffer = new byte[16 * 1024];
        int length;
        while ((length = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) != 0)
        {
            timeout.CancelAfter(idle);
            await context.Response.Body.WriteAsync(buffer.AsMemory(0, length), timeout.Token).ConfigureAwait(false);
            if (streaming) await context.Response.Body.FlushAsync(timeout.Token).ConfigureAwait(false);
        }
    }

    public static async Task<JsonDocument> ReadJsonAsync(HttpContext context)
    {
        if (!context.Request.HasJsonContentType())
            throw new LocalApiException("Send an application/json request.", "unsupported_media_type", 415);
        JsonDocument document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted)
            .ConfigureAwait(false);
        if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
        document.Dispose();
        throw new LocalApiException("Send a JSON object.");
    }

    public static IResult Error(HttpContext context, string message, string code, int status)
    {
        if (status == 401) context.Response.Headers.WWWAuthenticate = "Bearer";
        string type = status >= 500 ? "server_error" : "invalid_request_error";
        return Results.Json(new { error = new { message, type, code } }, statusCode: status);
    }

    public static string BuildApiSnippet(string client, string bearerKey, string? apiBase = null)
    {
        string endpoint = string.IsNullOrWhiteSpace(apiBase) ? LocalServer.ApiAddress : apiBase.TrimEnd('/');
        string safeKey = string.IsNullOrWhiteSpace(bearerKey) ? "<YOUR_API_KEY>" : bearerKey;
        return client.Trim().ToLowerInvariant() switch
        {
            "python" => $$"""
                from openai import OpenAI

                client = OpenAI(base_url="{{endpoint}}", api_key="{{safeKey}}")
                reply = client.chat.completions.create(
                    model="nothing-0",
                    messages=[{"role": "user", "content": "Hello from Nothing!"}],
                )
                print(reply.choices[0].message.content)
                """,
            "js" or "node" or "openai" => $$"""
                import OpenAI from "openai";

                const client = new OpenAI({ baseURL: "{{endpoint}}", apiKey: "{{safeKey}}" });
                const reply = await client.chat.completions.create({
                  model: "nothing-0",
                  messages: [{ role: "user", content: "Hello from Nothing!" }],
                });
                console.log(reply.choices[0].message.content);
                """,
            "env" => $"""
                OPENAI_BASE_URL={endpoint}
                OPENAI_API_KEY={safeKey}
                """,
            _ => $$"""
                curl {{endpoint}}/chat/completions \
                  -H "Authorization: Bearer {{safeKey}}" \
                  -H "Content-Type: application/json" \
                  -d '{"model":"nothing-0","messages":[{"role":"user","content":"Hello from Nothing!"}]}'
                """,
        };
    }
}
