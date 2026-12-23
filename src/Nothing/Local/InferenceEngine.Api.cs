using System.Net;
using System.Net.Http;
using System.Net.Http.Json;

namespace Nothing;

internal sealed partial class InferenceEngine
{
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
                        bool serverError = (int)response.StatusCode >= 500;
                        Exception error = ToInferenceError(await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false), serverError);
                        if (error is ContextException || serverError) throw error;
                        throw new LocalApiException("The model rejected the messages, tools, or generation settings.", "backend_rejected",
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
                    _gpuFailures.Add(model.File);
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
