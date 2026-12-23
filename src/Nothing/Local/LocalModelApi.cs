using System.Net.Http;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Nothing;

internal sealed record ApiModel(string Id, string Name, string Kind, string Backend, bool Vision, int? ContextLength)
{
    public static ApiModel From(ModelSlot slot) =>
        new(slot.Alias, slot.DisplayName, "chat", slot.UsesInferSsd ? "InferSSD" : "llama.cpp", slot.Vision, slot.ContextLimit);

    public object ToResponse() => new
    {
        id = Id, @object = "model", created = 0L, owned_by = "nothing",
        name = Name, kind = Kind, backend = Backend, vision = Vision, context_length = ContextLength,
    };
}

internal sealed record LocalModelSnapshot(ModelCatalog Catalog, bool CpuOnly, bool Thinking, InferSsdReasoning QwenReasoning);

internal sealed class LocalModelApi(InferenceEngine engine, Func<LocalModelSnapshot> readModels, SemaphoreSlim work)
{
    public ApiModel[] Models() => [.. readModels().Catalog.Slots.Where(slot => slot.IsAvailable).Select(ApiModel.From)];

    public void Map(IEndpointRouteBuilder app, Func<ApiModel[]> allModels)
    {
        app.MapGet("/v1/models", () => Results.Json(new { @object = "list", data = allModels().Select(model => model.ToResponse()) }));
        app.MapGet("/v1/models/{id}", (HttpContext context, string id) =>
        {
            ApiModel? model = allModels().FirstOrDefault(model => model.Id == id);
            return model is null ? Error(context, "Unknown model ID. Use GET /v1/models to list available models.", "model_not_found", 404)
                : Results.Json(model.ToResponse());
        });
        app.MapPost("/v1/chat/completions", CompleteAsync);
    }

    private async Task CompleteAsync(HttpContext context)
    {
        CancellationToken cancellation = context.RequestAborted;
        if (!work.Wait(0))
            throw new LocalApiException("The local model is busy. Retry after a request finishes.", "server_busy", 429);
        try
        {
            using JsonDocument payload = await ReadJsonAsync(context).ConfigureAwait(false);
            JsonElement body = payload.RootElement;
            string modelId = ApiChatRequest.String(body, "model") ?? throw new LocalApiException("Provide the model ID.");
            LocalModelSnapshot snapshot = readModels();
            ModelSlot model = snapshot.Catalog.Slots.FirstOrDefault(slot => slot.IsAvailable && slot.Alias == modelId)
                ?? throw new LocalApiException("Unknown chat model ID. Use GET /v1/models to list available models.", "model_not_found", 404);
            ApiChatRequest request = ApiChatRequest.Read(body, model, snapshot.Thinking, snapshot.QwenReasoning);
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

    private static async Task WriteCompletionAsync(HttpContext context, HttpResponseMessage response,
        CancellationTokenSource timeout, TimeSpan idle)
    {
        bool streaming = response.Content.Headers.ContentType?.MediaType == "text/event-stream";
        context.Response.ContentType = streaming ? "text/event-stream" : "application/json";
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
}
