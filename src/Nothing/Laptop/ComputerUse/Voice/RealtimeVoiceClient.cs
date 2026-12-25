#if NOTHING_LAPTOP
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Nothing.ComputerUse;

/// <summary>
/// Optional streaming WebSocket voice/vision adapter for Gemini Live and OpenAI Realtime APIs.
/// Zero new NuGet dependencies (built-in ClientWebSocket). Strictly RAM-only: audio PCM and
/// blackout-filtered diff-gated screen frames are never written to disk, and keys are passed
/// only in-memory from DPAPI-protected provider settings.
/// Keeps the local Parakeet/Whisper -> LLM -> Edge/OneCore pipeline as the default offline path.
/// </summary>
internal sealed class RealtimeVoiceClient : IAsyncDisposable
{
    public const string ProviderGemini = "gemini";
    public const string ProviderOpenAi = "openai";

    private readonly LiveCallWorkingMemory? _workingMemory;
    private readonly ClientWebSocket _ws = new();
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveTask;
    private ulong _lastSentFrameHash;
    private bool _hasSentFrame;
    private bool _disposed;

    public string Provider { get; private set; } = ProviderGemini;
    public bool IsConnected => _ws.State == WebSocketState.Open;

    public event Action<byte[]>? AudioOutputReceived;
    public event Action<string>? TranscriptReceived;
    public event Action<string>? StatusChanged;

    public RealtimeVoiceClient(LiveCallWorkingMemory? workingMemory = null)
    {
        _workingMemory = workingMemory;
    }

    public static Uri BuildEndpointUri(string provider, string apiKey, string? model = null)
    {
        string p = (provider ?? ProviderGemini).Trim().ToLowerInvariant();
        if (p == ProviderOpenAi)
        {
            string m = string.IsNullOrWhiteSpace(model) ? "gpt-4o-realtime-preview" : model.Trim();
            return new Uri($"wss://api.openai.com/v1/realtime?model={Uri.EscapeDataString(m)}");
        }
        return new Uri($"wss://generativelanguage.googleapis.com/ws/google.ai.generativelanguage.v1alpha.GenerativeService.BidiGenerateContent?key={Uri.EscapeDataString(apiKey)}");
    }

    public static bool ShouldSendDiffFrame(ulong previousHash, bool hasPrevious, ulong currentHash, int minHammingDelta = 8) =>
        !hasPrevious || ScreenCaptureEngine.HammingDistance(previousHash, currentHash) >= minHammingDelta;

    public async Task ConnectAsync(string provider, string apiKey, string? model, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Add an API key for the Realtime voice provider first.");

        Provider = (provider ?? ProviderGemini).Trim().ToLowerInvariant();
        Uri uri = BuildEndpointUri(Provider, apiKey, model);

        if (Provider == ProviderOpenAi)
        {
            _ws.Options.SetRequestHeader("Authorization", $"Bearer {apiKey}");
            _ws.Options.SetRequestHeader("OpenAI-Beta", "realtime=v1");
        }

        await _ws.ConnectAsync(uri, cancellation).ConfigureAwait(false);
        StatusChanged?.Invoke($"Connected ({Provider} realtime)");

        if (Provider == ProviderGemini)
        {
            string targetModel = string.IsNullOrWhiteSpace(model) ? "models/gemini-2.0-flash-exp" : model.Trim();
            if (!targetModel.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                targetModel = "models/" + targetModel;
            string setup = JsonSerializer.Serialize(new
            {
                setup = new
                {
                    model = targetModel,
                    generationConfig = new { responseModalities = new[] { "AUDIO" } },
                },
            });
            await SendTextAsync(setup, cancellation).ConfigureAwait(false);
        }
        else
        {
            string sessionUpdate = JsonSerializer.Serialize(new
            {
                type = "session.update",
                session = new
                {
                    modalities = new[] { "audio", "text" },
                    input_audio_format = "pcm16",
                    output_audio_format = "pcm16",
                },
            });
            await SendTextAsync(sessionUpdate, cancellation).ConfigureAwait(false);
        }

        _receiveCts = new CancellationTokenSource();
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_receiveCts.Token), CancellationToken.None);
    }

    public async Task SendAudioChunkAsync(byte[] pcm16, CancellationToken cancellation)
    {
        if (!IsConnected || pcm16.Length == 0) return;
        string b64 = Convert.ToBase64String(pcm16);
        string json = Provider == ProviderGemini
            ? JsonSerializer.Serialize(new
            {
                realtimeInput = new
                {
                    mediaChunks = new[] { new { mimeType = "audio/pcm;rate=16000", data = b64 } },
                },
            })
            : JsonSerializer.Serialize(new { type = "input_audio_buffer.append", audio = b64 });
        await SendTextAsync(json, cancellation).ConfigureAwait(false);
    }

    /// <summary>
    /// Diff-gated screen frame upload: skips identical/near-identical frames so bandwidth and tokens stay minimal.
    /// Caller MUST pass blackout-filtered frames from ScreenCaptureEngine.
    /// </summary>
    public async Task<bool> TrySendScreenFrameAsync(CapturedFrame blackoutFilteredFrame, int maxDim, CancellationToken cancellation)
    {
        if (!IsConnected) return false;
        if (!ShouldSendDiffFrame(_lastSentFrameHash, _hasSentFrame, blackoutFilteredFrame.PerceptualHash))
            return false;

        byte[] png = blackoutFilteredFrame.CropToPng(null, Math.Clamp(maxDim, 320, 1280), out _, padding: 0);
        string b64 = Convert.ToBase64String(png);
        string json = Provider == ProviderGemini
            ? JsonSerializer.Serialize(new
            {
                realtimeInput = new
                {
                    mediaChunks = new[] { new { mimeType = "image/png", data = b64 } },
                },
            })
            : JsonSerializer.Serialize(new
            {
                type = "conversation.item.create",
                item = new
                {
                    type = "message",
                    role = "user",
                    content = new[] { new { type = "input_image", image_url = "data:image/png;base64," + b64 } },
                },
            });
        await SendTextAsync(json, cancellation).ConfigureAwait(false);
        _lastSentFrameHash = blackoutFilteredFrame.PerceptualHash;
        _hasSentFrame = true;
        return true;
    }

    /// <summary>Instant barge-in: tells the remote realtime stream to stop generating immediately.</summary>
    public async Task CancelResponseAsync(CancellationToken cancellation = default)
    {
        if (!IsConnected) return;
        string json = Provider == ProviderOpenAi
            ? JsonSerializer.Serialize(new { type = "response.cancel" })
            : JsonSerializer.Serialize(new { clientContent = new { turnComplete = true } });
        try { await SendTextAsync(json, cancellation).ConfigureAwait(false); } catch { }
    }

    private async Task SendTextAsync(string json, CancellationToken cancellation)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        await _ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellation).ConfigureAwait(false);
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var sb = new StringBuilder();
        try
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                WebSocketReceiveResult res = await _ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (res.MessageType == WebSocketMessageType.Close) break;
                sb.Append(Encoding.UTF8.GetString(buffer, 0, res.Count));
                if (!res.EndOfMessage) continue;
                string payload = sb.ToString();
                sb.Clear();
                ParseIncomingMessage(payload);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"Realtime disconnected: {PrivacyRedactor.RedactForLog(ex.Message)}");
        }
    }

    private void ParseIncomingMessage(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (Provider == ProviderOpenAi)
            {
                string type = ComputerUseJson.GetString(root, "type") ?? "";
                if (type == "response.audio.delta" && ComputerUseJson.GetString(root, "delta") is { Length: > 0 } b64)
                    AudioOutputReceived?.Invoke(Convert.FromBase64String(b64));
                else if (type == "response.audio_transcript.delta" && ComputerUseJson.GetString(root, "delta") is { Length: > 0 } txt)
                {
                    TranscriptReceived?.Invoke(txt);
                    _workingMemory?.RecordUtterance("assistant", txt);
                }
            }
            else if (root.TryGetProperty("serverContent", out JsonElement sc) &&
                     sc.TryGetProperty("modelTurn", out JsonElement turn) &&
                     turn.TryGetProperty("parts", out JsonElement parts) && parts.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement p in parts.EnumerateArray())
                {
                    if (ComputerUseJson.GetString(p, "text") is { Length: > 0 } t)
                    {
                        TranscriptReceived?.Invoke(t);
                        _workingMemory?.RecordUtterance("assistant", t);
                    }
                    if (p.TryGetProperty("inlineData", out JsonElement inline) &&
                        ComputerUseJson.GetString(inline, "data") is { Length: > 0 } ab64)
                    {
                        AudioOutputReceived?.Invoke(Convert.FromBase64String(ab64));
                    }
                }
            }
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { _receiveCts?.Cancel(); } catch { }
        if (_ws.State == WebSocketState.Open)
        {
            try { await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false); }
            catch { }
        }
        if (_receiveTask is not null)
        {
            try { await _receiveTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
        }
        _receiveCts?.Dispose();
        _ws.Dispose();
    }
}
#endif
