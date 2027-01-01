using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Nothing;

internal enum ProviderEndpointType
{
    OpenAiChatCompletions,
    AnthropicMessages,
    GeminiGenerateContent,
    ChatGptSubscription,
}

internal enum ThinkingLevel
{
    Off,
    Instant,
    Low,
    Medium,
    High,
    XHigh,
}

internal sealed record ProviderConfig(
    string Id,
    string Name,
    ProviderEndpointType EndpointType,
    string EndpointUrl,
    string Model,
    bool Enabled = true,
    bool SupportsVision = false,
    bool SupportsTools = true,
    int ContextLimit = 128000,
    ThinkingLevel DefaultThinking = ThinkingLevel.Low,
    bool SendReasoningSummary = false,
    string? ProtectedApiKey = null,
    string[]? ProtectedApiKeys = null,
    string? FallbackModel = null)
{
    [JsonIgnore]
    public bool HasApiKey => !string.IsNullOrWhiteSpace(ProtectedApiKey) ||
        (ProtectedApiKeys is { Length: > 0 } && ProtectedApiKeys.Any(k => !string.IsNullOrWhiteSpace(k)));

    public string[] GetAllProtectedKeys()
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(ProtectedApiKey)) list.Add(ProtectedApiKey);
        if (ProtectedApiKeys is { Length: > 0 })
        {
            foreach (string k in ProtectedApiKeys)
                if (!string.IsNullOrWhiteSpace(k) && !list.Contains(k, StringComparer.Ordinal))
                    list.Add(k);
        }
        return list.ToArray();
    }

    [JsonIgnore]
    public bool RequiresApiKey => EndpointType != ProviderEndpointType.ChatGptSubscription && !ProviderUrls.IsLoopback(EndpointUrl);

    [JsonIgnore]
    public bool IsConfigured =>
        Enabled &&
        !string.IsNullOrWhiteSpace(Model) &&
        !string.IsNullOrWhiteSpace(EndpointUrl) &&
        (EndpointType != ProviderEndpointType.ChatGptSubscription || HasApiKey) &&
        (!RequiresApiKey || HasApiKey);

    public string MissingReason =>
        !Enabled ? "Disabled"
        : string.IsNullOrWhiteSpace(EndpointUrl) ? "endpoint URL"
        : string.IsNullOrWhiteSpace(Model) ? "model ID"
        : EndpointType == ProviderEndpointType.ChatGptSubscription && !HasApiKey ? "ChatGPT sign-in"
        : RequiresApiKey && !HasApiKey ? "API key"
        : "";
}

internal static class ProviderSecrets
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Nothing.ProviderSecrets.v1");

    public static string? Protect(string? plaintext)
    {
        if (string.IsNullOrWhiteSpace(plaintext)) return null;
        byte[] raw = Encoding.UTF8.GetBytes(plaintext.Trim());
        byte[] enc = ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(enc);
    }

    public static string Unprotect(string? protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64)) return "";
        try
        {
            byte[] enc = Convert.FromBase64String(protectedBase64);
            byte[] raw = ProtectedData.Unprotect(enc, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(raw);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return "";
        }
    }

    public static string MaskKey(string? protectedBase64)
    {
        string plain = Unprotect(protectedBase64);
        if (plain.Length == 0) return "";
        return plain.Length <= 4 ? "••••" : "••••" + plain[^4..];
    }

    public static string Redact(string text, string? secret)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(secret) || secret.Length < 4)
            return text;
        return text.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
    }

    public static string[] UnprotectAll(ProviderConfig provider)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (string prot in provider.GetAllProtectedKeys())
        {
            string plain = Unprotect(prot);
            if (!string.IsNullOrWhiteSpace(plain) && seen.Add(plain))
                result.Add(plain);
        }
        return result.ToArray();
    }
}

/// <summary>
/// Thread-safe round-robin API key pool with automatic per-key HTTP 429 / quota cooldown backoff.
/// Keys are indexed strictly by SHA-256 fingerprint — plaintext key material is never logged or retained in error text.
/// </summary>
internal sealed class ApiKeyPool
{
    private sealed class KeyState
    {
        public DateTimeOffset CooldownUntil = DateTimeOffset.MinValue;
        public int Consecutive429s;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, int> _cursors = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, KeyState> _states = new(StringComparer.Ordinal);

    public IReadOnlyList<string> OrderCandidates(string providerId, IReadOnlyList<string> keys, DateTimeOffset now)
    {
        if (keys.Count == 0) return [];
        if (keys.Count == 1) return keys;

        lock (_lock)
        {
            int start = _cursors.TryGetValue(providerId, out int c) ? c % keys.Count : 0;
            _cursors[providerId] = (start + 1) % keys.Count;

            var healthy = new List<string>(keys.Count);
            var cooling = new List<(string Key, DateTimeOffset Until)>(keys.Count);
            for (int i = 0; i < keys.Count; i++)
            {
                string k = keys[(start + i) % keys.Count];
                string fp = Fingerprint(providerId, k);
                if (_states.TryGetValue(fp, out KeyState? st) && st.CooldownUntil > now)
                    cooling.Add((k, st.CooldownUntil));
                else
                    healthy.Add(k);
            }
            if (cooling.Count > 0)
            {
                cooling.Sort((a, b) => a.Until.CompareTo(b.Until));
                foreach (var item in cooling) healthy.Add(item.Key);
            }
            return healthy;
        }
    }

    public TimeSpan MarkRateLimited(string providerId, string key, TimeSpan? retryAfter, DateTimeOffset now)
    {
        lock (_lock)
        {
            string fp = Fingerprint(providerId, key);
            if (!_states.TryGetValue(fp, out KeyState? st))
                _states[fp] = st = new KeyState();
            st.Consecutive429s = Math.Min(st.Consecutive429s + 1, 6);
            double backoffSec = Math.Min(300, 15 * Math.Pow(2, st.Consecutive429s - 1));
            TimeSpan delay = retryAfter is { TotalSeconds: > 0 } ra
                ? TimeSpan.FromSeconds(Math.Min(300, ra.TotalSeconds))
                : TimeSpan.FromSeconds(backoffSec);
            st.CooldownUntil = now + delay;
            return delay;
        }
    }

    public void MarkSuccess(string providerId, string key)
    {
        lock (_lock)
        {
            string fp = Fingerprint(providerId, key);
            if (_states.TryGetValue(fp, out KeyState? st))
            {
                st.Consecutive429s = 0;
                st.CooldownUntil = DateTimeOffset.MinValue;
            }
        }
    }

    public bool IsCoolingDown(string providerId, string key, DateTimeOffset now)
    {
        lock (_lock)
        {
            string fp = Fingerprint(providerId, key);
            return _states.TryGetValue(fp, out KeyState? st) && st.CooldownUntil > now;
        }
    }

    private static string Fingerprint(string providerId, string key) =>
        $"{providerId}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16]}";
}

internal static class ProviderUrls
{
    public static bool IsLoopback(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out Uri? uri)) return false;
        return uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
    }

    public static string? Validate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Enter an endpoint URL.";
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out Uri? uri))
            return "Endpoint URL is not a valid absolute URL.";
        if (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return null;
        if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && IsLoopback(raw)) return null;
        return "Use https:// for remote APIs (http:// is allowed only for localhost/127.0.0.1).";
    }

    public static string PreferIpv4Loopback(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return url;
        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) &&
               uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
               uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            ? new UriBuilder(uri) { Host = "127.0.0.1" }.Uri.ToString().TrimEnd('/')
            : url.Trim().TrimEnd('/');
    }

    public static Uri BuildRequestUri(ProviderConfig provider, bool stream)
    {
        string raw = PreferIpv4Loopback(provider.EndpointUrl);
        int qIdx = raw.IndexOf('?');
        string pathPart = (qIdx >= 0 ? raw[..qIdx] : raw).TrimEnd('/');
        string queryPart = qIdx >= 0 ? raw[qIdx..] : "";
        return provider.EndpointType switch
        {
            ProviderEndpointType.OpenAiChatCompletions =>
                new Uri((pathPart.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
                    ? pathPart
                    : pathPart.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                        ? pathPart + "/chat/completions"
                        : pathPart + "/v1/chat/completions") + queryPart),
            ProviderEndpointType.AnthropicMessages =>
                new Uri((pathPart.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)
                    ? pathPart
                    : pathPart.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                        ? pathPart + "/messages"
                        : pathPart + "/v1/messages") + queryPart),
            ProviderEndpointType.GeminiGenerateContent => BuildGeminiUri(pathPart, queryPart, provider.Model.Trim(), stream),
            ProviderEndpointType.ChatGptSubscription => new Uri(ChatGptSubscriptionAuth.ResponsesEndpoint),
            _ => new Uri(raw),
        };
    }

    public static Uri BuildModelsUri(ProviderConfig provider)
    {
        string raw = PreferIpv4Loopback(provider.EndpointUrl);
        int qIdx = raw.IndexOf('?');
        string trimmed = (qIdx >= 0 ? raw[..qIdx] : raw).TrimEnd('/');
        string queryPart = qIdx >= 0 ? raw[qIdx..] : "";
        if (provider.EndpointType == ProviderEndpointType.GeminiGenerateContent)
        {
            int modelsIdx = trimmed.IndexOf("/models", StringComparison.OrdinalIgnoreCase);
            if (modelsIdx >= 0) return new Uri(trimmed[..(modelsIdx + 7)] + queryPart);
            if (trimmed.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase) ||
                trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                return new Uri(trimmed + "/models" + queryPart);
            return new Uri(trimmed + "/v1beta/models" + queryPart);
        }

        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^"/chat/completions".Length];
        else if (trimmed.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^"/messages".Length];
        else if (trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            return new Uri(trimmed + queryPart);

        return new Uri((trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? trimmed + "/models"
            : trimmed + "/v1/models") + queryPart);
    }

    private static Uri BuildGeminiUri(string baseOrFull, string queryPart, string model, bool stream)
    {
        string method = stream ? "streamGenerateContent?alt=sse" : "generateContent";
        if (baseOrFull.Contains(":generateContent", StringComparison.OrdinalIgnoreCase) ||
            baseOrFull.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase))
            return new Uri(baseOrFull + queryPart);
        string safeModel = Uri.EscapeDataString(model.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? model[7..] : model);
        string combinedQuery = string.IsNullOrEmpty(queryPart) ? "" : (method.Contains('?') ? "&" + queryPart[1..] : queryPart);
        if (baseOrFull.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            return new Uri($"{baseOrFull}/{safeModel}:{method}{combinedQuery}");
        if (baseOrFull.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase) ||
            baseOrFull.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return new Uri($"{baseOrFull}/models/{safeModel}:{method}{combinedQuery}");
        return new Uri($"{baseOrFull}/v1beta/models/{safeModel}:{method}{combinedQuery}");
    }
}

internal sealed record ProviderPreset(
    string Key,
    string Label,
    ProviderEndpointType EndpointType,
    string EndpointUrl,
    string DefaultModel,
    bool SupportsVision,
    bool SupportsTools,
    int ContextLimit,
    ThinkingLevel DefaultThinking,
    bool SendReasoningSummary = false);

internal static class ProviderPresets
{
    public static readonly ProviderPreset[] All =
    [
        new("chatgpt", "ChatGPT Subscription (OAuth)", ProviderEndpointType.ChatGptSubscription,
            ChatGptSubscriptionAuth.ResponsesEndpoint, ChatGptSubscriptionAuth.DefaultModel,
            SupportsVision: true, SupportsTools: true, ContextLimit: 256000,
            DefaultThinking: ThinkingLevel.Off),
        new("openai", "OpenAI API", ProviderEndpointType.OpenAiChatCompletions,
            "https://api.openai.com/v1/chat/completions", "gpt-4.1-mini",
            SupportsVision: true, SupportsTools: true, ContextLimit: 128000,
            DefaultThinking: ThinkingLevel.Off),
        new("anthropic", "Anthropic Claude", ProviderEndpointType.AnthropicMessages,
            "https://api.anthropic.com/v1/messages", "claude-sonnet-4-5",
            SupportsVision: true, SupportsTools: true, ContextLimit: 200000,
            DefaultThinking: ThinkingLevel.Off),
        new("gemini", "Google Gemini", ProviderEndpointType.GeminiGenerateContent,
            "https://generativelanguage.googleapis.com/v1beta/models", "gemini-2.5-flash",
            SupportsVision: true, SupportsTools: true, ContextLimit: 1000000,
            DefaultThinking: ThinkingLevel.Low),
        new("openrouter", "OpenRouter", ProviderEndpointType.OpenAiChatCompletions,
            "https://openrouter.ai/api/v1/chat/completions", "openai/gpt-4.1-mini",
            SupportsVision: false, SupportsTools: true, ContextLimit: 128000,
            DefaultThinking: ThinkingLevel.Off),
        new("groq", "Groq", ProviderEndpointType.OpenAiChatCompletions,
            "https://api.groq.com/openai/v1/chat/completions", "llama-3.3-70b-versatile",
            SupportsVision: false, SupportsTools: true, ContextLimit: 128000,
            DefaultThinking: ThinkingLevel.Off),
        new("deepseek", "DeepSeek", ProviderEndpointType.OpenAiChatCompletions,
            "https://api.deepseek.com/v1/chat/completions", "deepseek-chat",
            SupportsVision: false, SupportsTools: true, ContextLimit: 64000,
            DefaultThinking: ThinkingLevel.Off),
        new("mistral", "Mistral AI", ProviderEndpointType.OpenAiChatCompletions,
            "https://api.mistral.ai/v1/chat/completions", "mistral-small-latest",
            SupportsVision: false, SupportsTools: true, ContextLimit: 128000,
            DefaultThinking: ThinkingLevel.Off),
        new("xai", "xAI Grok", ProviderEndpointType.OpenAiChatCompletions,
            "https://api.x.ai/v1/chat/completions", "grok-3-mini",
            SupportsVision: false, SupportsTools: true, ContextLimit: 128000,
            DefaultThinking: ThinkingLevel.Off),
        new("ollama", "Ollama (Local)", ProviderEndpointType.OpenAiChatCompletions,
            "http://localhost:11434/v1/chat/completions", "",
            SupportsVision: false, SupportsTools: true, ContextLimit: 32768,
            DefaultThinking: ThinkingLevel.Off),
        new("lmstudio", "LM Studio (Local)", ProviderEndpointType.OpenAiChatCompletions,
            "http://localhost:1234/v1/chat/completions", "",
            SupportsVision: false, SupportsTools: true, ContextLimit: 32768,
            DefaultThinking: ThinkingLevel.Off),
        new("custom", "Custom OpenAI-Compatible", ProviderEndpointType.OpenAiChatCompletions,
            "http://localhost:8000/v1/chat/completions", "",
            SupportsVision: false, SupportsTools: true, ContextLimit: 32768,
            DefaultThinking: ThinkingLevel.Off),
    ];

    public static bool IsChatGptSubscription(ProviderConfig? provider) =>
        provider is not null &&
        (provider.EndpointType == ProviderEndpointType.ChatGptSubscription ||
         provider.Id.Equals(ChatGptSubscriptionAuth.ProviderId, StringComparison.OrdinalIgnoreCase) ||
         provider.EndpointUrl.Contains("chatgpt.com/backend-api/codex", StringComparison.OrdinalIgnoreCase));

    public static bool IsCloudSubscriptionSlot(ModelSlot? model) =>
        model?.RemoteProvider is { } rp && IsChatGptSubscription(rp);

    public static ProviderConfig CreateFromPreset(ProviderPreset preset, string? id = null) => new(
        Id: id ?? $"{preset.Key}-{Guid.NewGuid().ToString("N")[..6]}",
        Name: preset.Label.Split('(')[0].Trim(),
        EndpointType: preset.EndpointType,
        EndpointUrl: preset.EndpointUrl,
        Model: preset.DefaultModel,
        Enabled: true,
        SupportsVision: preset.SupportsVision,
        SupportsTools: preset.SupportsTools,
        ContextLimit: preset.ContextLimit,
        DefaultThinking: preset.DefaultThinking,
        SendReasoningSummary: preset.SendReasoningSummary);

    public static ThinkingLevel[] SupportedThinkingLevels(ProviderConfig provider) =>
        provider.EndpointType switch
        {
            ProviderEndpointType.AnthropicMessages => [ThinkingLevel.Off, ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High],
            ProviderEndpointType.GeminiGenerateContent => [ThinkingLevel.Off, ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High],
            _ => [ThinkingLevel.Off, ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High, ThinkingLevel.XHigh],
        };

    public static string ThinkingLabel(ThinkingLevel level) => level switch
    {
        ThinkingLevel.Off => "Off",
        ThinkingLevel.Instant => "Instant",
        ThinkingLevel.Low => "Low",
        ThinkingLevel.Medium => "Medium",
        ThinkingLevel.High => "High",
        ThinkingLevel.XHigh => "XHigh",
        _ => level.ToString(),
    };

    public static string EndpointLabel(ProviderEndpointType type) => type switch
    {
        ProviderEndpointType.OpenAiChatCompletions => "OpenAI Chat Completions",
        ProviderEndpointType.AnthropicMessages => "Anthropic Messages",
        ProviderEndpointType.GeminiGenerateContent => "Google Gemini",
        ProviderEndpointType.ChatGptSubscription => "ChatGPT Subscription (OAuth)",
        _ => type.ToString(),
    };
}
