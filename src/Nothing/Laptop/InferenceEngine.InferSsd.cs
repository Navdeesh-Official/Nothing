using System.ComponentModel;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace Nothing;

internal sealed partial class InferenceEngine
{
    private async Task<Session> StartInferSsdAsync(ModelSlot model, CancellationToken cancellation)
    {
        if (InferSsdQwen.CreateSlot(model.Slot).MissingFile is { } missing)
            throw new InferenceException($"Missing {missing} in the local InferSSD installation. Check the files and reload models.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        EngineProcess? process = null;
        try
        {
            if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(listener => listener.Port == InferSsdQwen.Port))
                throw new InferenceException($"InferSSD needs port {InferSsdQwen.Port}. Close WiCi Infer or the server using that port, then retry.");

            var running = InferSsdQwen.Start();
            process = running;
            while (!running.HasExited)
            {
                using JsonDocument? health = await ReadReadinessAsync(running, "health", timeout.Token).ConfigureAwait(false);
                if (health is not null && Text(health.RootElement, "status") == "ok" &&
                    await AdvertisesModelAsync(running, model.Alias, timeout.Token).ConfigureAwait(false) && !running.HasExited)
                {
                    process = null;
                    return new(running, model, InferSsdQwen.Context, CpuOnly: false, Gpu: false);
                }
                await Task.Delay(200, timeout.Token).ConfigureAwait(false);
            }
            throw new InferenceException($"InferSSD couldn't load {model.DisplayName}. Check the model files and available memory.",
                diagnostic: running.LastLog);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new InferenceException($"InferSSD took too long to load {model.DisplayName}. Try reloading the model.",
                diagnostic: process?.LastLog);
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            throw new InferenceException("Couldn't start InferSSD. Check the local installation and try again.", diagnostic: error.Message);
        }
        finally { process?.Dispose(); }
    }

    private async Task<int> InferSsdPromptTokensAsync(EngineProcess process, Dictionary<string, object> body, CancellationToken cancellation)
    {
        using var request = MakeRequest(process, HttpMethod.Post, "apply-template");
        request.Content = JsonContent.Create(body, options: EngineProcess.RequestJson);
        using var response = await _http.SendAsync(request, cancellation).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw ToInferenceError(await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false), retryOnCpu: false);
        using JsonDocument? result = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellation).ConfigureAwait(false);
        if (result?.RootElement is not { ValueKind: JsonValueKind.Object } root ||
            !root.TryGetProperty("tokens", out JsonElement tokens) || tokens.ValueKind != JsonValueKind.Array || tokens.GetArrayLength() == 0)
            throw new InferenceException("InferSSD couldn't count the prompt tokens. Check the installed InferSSD version and retry.");
        return tokens.GetArrayLength();
    }
}
