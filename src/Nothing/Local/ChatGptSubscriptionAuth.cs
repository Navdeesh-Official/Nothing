using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nothing;

internal sealed record ChatGptAccountState(
    string? ProtectedAccessToken = null,
    string? ProtectedRefreshToken = null,
    DateTimeOffset ExpiresAtUtc = default,
    string? AccountId = null,
    string? Email = null,
    string? PlanType = null,
    string SelectedModel = ChatGptSubscriptionAuth.DefaultModel,
    ThinkingLevel DefaultThinking = ThinkingLevel.Off,
    string[]? CachedModels = null)
{
    [JsonIgnore]
    public bool IsSignedIn => !string.IsNullOrWhiteSpace(ProtectedAccessToken);

    [JsonIgnore]
    public bool IsExpiredOrSoon =>
        ExpiresAtUtc == default || DateTimeOffset.UtcNow >= ExpiresAtUtc.AddMinutes(-2);

    [JsonIgnore]
    public string DisplaySummary
    {
        get
        {
            if (!IsSignedIn) return "Not connected";
            string who = !string.IsNullOrWhiteSpace(Email) ? Email : "ChatGPT account";
            return !string.IsNullOrWhiteSpace(PlanType) ? $"{who} ({PlanType})" : who;
        }
    }
}

internal sealed record ChatGptModelInfo(
    string Slug,
    string DisplayName,
    int ContextWindow,
    ThinkingLevel[] SupportedThinking,
    bool SupportsVision = true);

/// <summary>
/// Direct OpenAI ChatGPT subscription authentication using standard OAuth 2.0 PKCE
/// (matching the public OpenAI Codex CLI flow). Tokens are stored strictly encrypted
/// via Windows DPAPI (CurrentUser scope) inside Data\chatgpt-auth.json — zero third-party
/// routers, zero plaintext secrets, automatic token refresh, and live account model discovery.
/// </summary>
internal sealed class ChatGptSubscriptionAuth : IDisposable
{
    public const string ClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
    public const string AuthorizeEndpoint = "https://auth.openai.com/oauth/authorize";
    public const string TokenEndpoint = "https://auth.openai.com/oauth/token";
    public const string ResponsesEndpoint = "https://chatgpt.com/backend-api/codex/responses";
    public const string ModelsEndpoint = "https://chatgpt.com/backend-api/codex/models";
    public const string RedirectUri = "http://localhost:1455/auth/callback";
    public const string Scopes = "openid profile email offline_access";
    public const string Originator = "codex_cli_rs";
    public const string ProviderId = "chatgpt-subscription";
    public const string DefaultModel = "gpt-5.4-mini";

    public static readonly ChatGptModelInfo[] FallbackModels =
    [
        new("gpt-5.4", "GPT-5.4", 400000, [ThinkingLevel.Off, ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High, ThinkingLevel.XHigh], true),
        new("gpt-5.4-mini", "GPT-5.4 Mini", 400000, [ThinkingLevel.Off, ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High], true),
        new("gpt-5.3-codex", "GPT-5.3 Codex", 400000, [ThinkingLevel.Off, ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High, ThinkingLevel.XHigh], true),
        new("gpt-5.2-codex", "GPT-5.2 Codex", 400000, [ThinkingLevel.Off, ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High, ThinkingLevel.XHigh], true),
        new("gpt-5.2", "GPT-5.2", 400000, [ThinkingLevel.Off, ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High], true),
        new("gpt-5.1-codex-mini", "GPT-5.1 Codex Mini", 200000, [ThinkingLevel.Off, ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High], true),
        new("o4-mini", "o4-mini", 200000, [ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High], true),
        new("o3", "o3", 200000, [ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High], true),
    ];

    private readonly string _authFile;
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        UseProxy = true,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    }) { Timeout = TimeSpan.FromSeconds(30) };
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly object _stateLock = new();
    private ChatGptAccountState _state = new();

    public event Action<ChatGptAccountState>? StateChanged;

    public ChatGptAccountState Current
    {
        get { lock (_stateLock) return _state; }
    }

    public ChatGptSubscriptionAuth(string dataDir)
    {
        _authFile = Path.Combine(dataDir, "chatgpt-auth.json");
        Load();
    }

    public ProviderConfig? BuildProviderConfig(ThinkingLevel? thinkingOverride = null)
    {
        ChatGptAccountState s = Current;
        if (!s.IsSignedIn) return null;
        string model = string.IsNullOrWhiteSpace(s.SelectedModel) ? DefaultModel : s.SelectedModel.Trim();
        return new ProviderConfig(
            Id: ProviderId,
            Name: "ChatGPT",
            EndpointType: ProviderEndpointType.ChatGptSubscription,
            EndpointUrl: ResponsesEndpoint,
            Model: model,
            Enabled: true,
            SupportsVision: true,
            SupportsTools: true,
            ContextLimit: 256000,
            DefaultThinking: thinkingOverride ?? s.DefaultThinking,
            SendReasoningSummary: (thinkingOverride ?? s.DefaultThinking) is not (ThinkingLevel.Off or ThinkingLevel.Instant),
            ProtectedApiKey: s.ProtectedAccessToken);
    }

    public void UpdateSelection(string? model, ThinkingLevel? thinking)
    {
        ChatGptAccountState next;
        lock (_stateLock)
        {
            next = _state with
            {
                SelectedModel = string.IsNullOrWhiteSpace(model) ? _state.SelectedModel : model.Trim(),
                DefaultThinking = thinking ?? _state.DefaultThinking,
            };
            _state = next;
            SaveLocked();
        }
        StateChanged?.Invoke(next);
    }

    public async Task<(bool Ok, string Message)> SignInWithBrowserAsync(
        Action<string>? status = null,
        CancellationToken cancellation = default)
    {
        string verifier = GeneratePkceVerifier();
        string challenge = GeneratePkceChallenge(verifier);
        string state = GenerateRandomUrlSafe(24);
        string authUrl = BuildAuthorizeUrl(challenge, state);

        using var listener = new HttpListener();
        listener.Prefixes.Add("http://localhost:1455/auth/callback/");
        listener.Prefixes.Add("http://127.0.0.1:1455/auth/callback/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            return (false, $"Could not start local login callback on port 1455 ({ex.Message}). Close any other Codex/ChatGPT login window and retry.");
        }

        try
        {
            status?.Invoke("Opening ChatGPT sign-in in your browser…");
            Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            listener.Stop();
            return (false, $"Could not open browser: {ex.Message}");
        }

        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            waitCts.CancelAfter(TimeSpan.FromMinutes(3));
            using var reg = waitCts.Token.Register(() => { try { listener.Stop(); } catch { } });

            status?.Invoke("Complete sign-in in your browser, then return to Nothing…");
            HttpListenerContext ctx = await listener.GetContextAsync().ConfigureAwait(false);
            var query = ParseQuery(ctx.Request.Url?.Query ?? "");
            string? error = query.GetValueOrDefault("error_description") ?? query.GetValueOrDefault("error");
            string? gotState = query.GetValueOrDefault("state");
            string? code = query.GetValueOrDefault("code");

            if (!string.IsNullOrWhiteSpace(error))
            {
                await WriteCallbackPageAsync(ctx.Response, false, "Sign-in canceled", error).ConfigureAwait(false);
                return (false, $"ChatGPT sign-in failed: {error}");
            }
            if (!string.Equals(gotState, state, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(code))
            {
                await WriteCallbackPageAsync(ctx.Response, false, "Invalid sign-in response", "State check failed or authorization code missing.").ConfigureAwait(false);
                return (false, "Invalid OAuth callback received. Please try signing in again.");
            }

            status?.Invoke("Exchanging login token…");
            var (ok, tokenMsg) = await ExchangeAuthorizationCodeAsync(code, verifier, waitCts.Token).ConfigureAwait(false);
            await WriteCallbackPageAsync(ctx.Response, ok,
                ok ? "Connected to Nothing" : "Sign-in failed",
                ok ? "You can close this tab and return to Nothing." : tokenMsg).ConfigureAwait(false);
            return (ok, tokenMsg);
        }
        catch (OperationCanceledException)
        {
            return (false, cancellation.IsCancellationRequested ? "Sign-in canceled." : "Sign-in timed out after 3 minutes.");
        }
        catch (ObjectDisposedException)
        {
            return (false, "Sign-in canceled.");
        }
        catch (HttpListenerException)
        {
            return (false, cancellation.IsCancellationRequested ? "Sign-in canceled." : "Login callback listener stopped before receiving the token.");
        }
        finally
        {
            try { listener.Stop(); } catch { }
        }
    }

    /// <summary>
    /// Explicitly imports an existing local OpenAI Codex CLI login (~/.codex/auth.json)
    /// when requested by the user — never accessed automatically without user action.
    /// </summary>
    public (bool Ok, string Message) ImportFromCodexCli()
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string codexAuth = Path.Combine(home, ".codex", "auth.json");
            if (!File.Exists(codexAuth))
                return (false, "No existing Codex CLI login found at ~/.codex/auth.json. Use Sign in with ChatGPT instead.");

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(codexAuth));
            if (!doc.RootElement.TryGetProperty("tokens", out JsonElement tokens))
                return (false, "Existing Codex auth file does not contain ChatGPT OAuth tokens.");

            string? access = Text(tokens, "access_token");
            string? refresh = Text(tokens, "refresh_token");
            string? idToken = Text(tokens, "id_token");
            string? accountId = Text(tokens, "account_id");
            if (string.IsNullOrWhiteSpace(access))
                return (false, "No access token found in ~/.codex/auth.json.");

            var (jwtEmail, jwtPlan, jwtAcct, jwtExp) = ParseJwtMetadata(idToken ?? access);
            ChatGptAccountState next;
            lock (_stateLock)
            {
                next = _state with
                {
                    ProtectedAccessToken = ProviderSecrets.Protect(access),
                    ProtectedRefreshToken = string.IsNullOrWhiteSpace(refresh) ? null : ProviderSecrets.Protect(refresh),
                    ExpiresAtUtc = jwtExp ?? DateTimeOffset.UtcNow.AddHours(1),
                    AccountId = !string.IsNullOrWhiteSpace(accountId) ? accountId : jwtAcct,
                    Email = jwtEmail,
                    PlanType = jwtPlan,
                };
                _state = next;
                SaveLocked();
            }
            StateChanged?.Invoke(next);
            return (true, $"Connected as {next.DisplaySummary}.");
        }
        catch (Exception ex)
        {
            return (false, $"Could not read ~/.codex/auth.json: {ex.Message}");
        }
    }

    public void SignOut()
    {
        ChatGptAccountState cleared;
        lock (_stateLock)
        {
            cleared = new ChatGptAccountState(
                SelectedModel: _state.SelectedModel,
                DefaultThinking: _state.DefaultThinking);
            _state = cleared;
            try { if (File.Exists(_authFile)) File.Delete(_authFile); } catch { }
        }
        StateChanged?.Invoke(cleared);
    }

    public async Task<(string AccessToken, string? AccountId)> GetValidAccessTokenAsync(
        bool forceRefresh = false,
        CancellationToken cancellation = default)
    {
        ChatGptAccountState snap = Current;
        if (!snap.IsSignedIn)
            throw new InferenceException("Connect your ChatGPT account in Settings → Computer Use first.");

        if (!forceRefresh && !snap.IsExpiredOrSoon)
            return (ProviderSecrets.Unprotect(snap.ProtectedAccessToken), snap.AccountId);

        await _refreshGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            snap = Current;
            if (!snap.IsSignedIn)
                throw new InferenceException("Connect your ChatGPT account in Settings → Computer Use first.");
            if (!forceRefresh && !snap.IsExpiredOrSoon)
                return (ProviderSecrets.Unprotect(snap.ProtectedAccessToken), snap.AccountId);

            string refresh = ProviderSecrets.Unprotect(snap.ProtectedRefreshToken);
            if (string.IsNullOrWhiteSpace(refresh))
            {
                if (!forceRefresh)
                    return (ProviderSecrets.Unprotect(snap.ProtectedAccessToken), snap.AccountId);
                throw new InferenceException("Your ChatGPT session expired. Please sign in again in Settings.");
            }

            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = ClientId,
                ["refresh_token"] = refresh,
            };
            using var resp = await _http.PostAsync(TokenEndpoint, new FormUrlEncodedContent(form), cancellation).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new InferenceException($"Could not refresh ChatGPT session (HTTP {(int)resp.StatusCode}). Please sign in again in Settings.");

            ApplyTokenJson(body);
            ChatGptAccountState updated = Current;
            return (ProviderSecrets.Unprotect(updated.ProtectedAccessToken), updated.AccountId);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public async Task<(bool Ok, ChatGptModelInfo[] Models, string? Note)> FetchAvailableModelsAsync(CancellationToken cancellation = default)
    {
        try
        {
            var (token, accountId) = await GetValidAccessTokenAsync(false, cancellation).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{ModelsEndpoint}?client_version=0.100.0");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.TryAddWithoutValidation("originator", Originator);
            req.Headers.TryAddWithoutValidation("User-Agent", "Nothing/1.0");
            if (!string.IsNullOrWhiteSpace(accountId))
                req.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", accountId);

            using var resp = await _http.SendAsync(req, cancellation).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, FallbackModels, $"Using recommended models (account list returned HTTP {(int)resp.StatusCode}).");

            string json = await resp.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
            ChatGptModelInfo[] parsed = ParseModelsPayload(json);
            if (parsed.Length == 0)
                return (false, FallbackModels, "Using recommended models.");

            lock (_stateLock)
            {
                _state = _state with { CachedModels = parsed.Select(m => m.Slug).ToArray() };
                SaveLocked();
            }
            return (true, parsed, $"Loaded {parsed.Length} model(s) from your ChatGPT account.");
        }
        catch (Exception ex)
        {
            return (false, FallbackModels, $"Using recommended models ({ex.Message}).");
        }
    }

    internal static ChatGptModelInfo[] ParseModelsPayload(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement arr = doc.RootElement.TryGetProperty("models", out var mEl) && mEl.ValueKind == JsonValueKind.Array ? mEl
                : doc.RootElement.TryGetProperty("data", out var dEl) && dEl.ValueKind == JsonValueKind.Array ? dEl
                : default;
            if (arr.ValueKind != JsonValueKind.Array) return [];

            var list = new List<ChatGptModelInfo>();
            foreach (JsonElement item in arr.EnumerateArray())
            {
                string? slug = Text(item, "slug") ?? Text(item, "id");
                if (string.IsNullOrWhiteSpace(slug)) continue;
                string display = Text(item, "display_name") ?? slug;
                int ctx = item.TryGetProperty("max_context_window", out var cEl) && cEl.TryGetInt32(out int cv) ? cv : 256000;
                var efforts = new List<ThinkingLevel> { ThinkingLevel.Off };
                if (item.TryGetProperty("supported_reasoning_efforts", out var rEl) && rEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement e in rEl.EnumerateArray())
                    {
                        string? ev = e.ValueKind == JsonValueKind.String ? e.GetString() : Text(e, "effort");
                        ThinkingLevel? parsedLevel = ev?.ToLowerInvariant() switch
                        {
                            "none" => ThinkingLevel.Off,
                            "low" => ThinkingLevel.Low,
                            "medium" => ThinkingLevel.Medium,
                            "high" => ThinkingLevel.High,
                            "xhigh" => ThinkingLevel.XHigh,
                            _ => null,
                        };
                        if (parsedLevel.HasValue && !efforts.Contains(parsedLevel.Value))
                            efforts.Add(parsedLevel.Value);
                    }
                }
                else
                {
                    efforts.AddRange([ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High, ThinkingLevel.XHigh]);
                }
                list.Add(new ChatGptModelInfo(slug, display, ctx, efforts.ToArray(), SupportsVision: true));
            }
            return list.DistinctBy(m => m.Slug, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch { return []; }
    }

    private async Task<(bool Ok, string Message)> ExchangeAuthorizationCodeAsync(string code, string verifier, CancellationToken ct)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = ClientId,
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = RedirectUri,
        };
        using var resp = await _http.PostAsync(TokenEndpoint, new FormUrlEncodedContent(form), ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return (false, $"Token exchange failed (HTTP {(int)resp.StatusCode}).");
        ApplyTokenJson(body);
        return (true, $"Connected as {Current.DisplaySummary}.");
    }

    private void ApplyTokenJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        string? access = Text(root, "access_token");
        if (string.IsNullOrWhiteSpace(access))
            throw new InferenceException("OAuth response did not contain an access token.");
        string? refresh = Text(root, "refresh_token");
        string? idToken = Text(root, "id_token");
        int expiresIn = root.TryGetProperty("expires_in", out var exEl) && exEl.TryGetInt32(out int sec) ? Math.Max(60, sec) : 3600;
        var (jwtEmail, jwtPlan, jwtAcct, _) = ParseJwtMetadata(idToken ?? access);

        ChatGptAccountState next;
        lock (_stateLock)
        {
            next = _state with
            {
                ProtectedAccessToken = ProviderSecrets.Protect(access),
                ProtectedRefreshToken = !string.IsNullOrWhiteSpace(refresh)
                    ? ProviderSecrets.Protect(refresh)
                    : _state.ProtectedRefreshToken,
                ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(expiresIn),
                AccountId = !string.IsNullOrWhiteSpace(jwtAcct) ? jwtAcct : _state.AccountId,
                Email = !string.IsNullOrWhiteSpace(jwtEmail) ? jwtEmail : _state.Email,
                PlanType = !string.IsNullOrWhiteSpace(jwtPlan) ? jwtPlan : _state.PlanType,
            };
            _state = next;
            SaveLocked();
        }
        StateChanged?.Invoke(next);
    }

    internal static (string? Email, string? PlanType, string? AccountId, DateTimeOffset? Exp) ParseJwtMetadata(string? jwt)
    {
        if (string.IsNullOrWhiteSpace(jwt)) return (null, null, null, null);
        try
        {
            string[] parts = jwt.Split('.');
            if (parts.Length < 2) return (null, null, null, null);
            string b64 = parts[1].Replace('-', '+').Replace('_', '/');
            int pad = (4 - b64.Length % 4) % 4;
            if (pad > 0) b64 += new string('=', pad);
            using JsonDocument doc = JsonDocument.Parse(Convert.FromBase64String(b64));
            JsonElement root = doc.RootElement;
            string? email = Text(root, "email");
            string? plan = null;
            string? acct = null;
            if (root.TryGetProperty("https://api.openai.com/auth", out JsonElement authObj) && authObj.ValueKind == JsonValueKind.Object)
            {
                acct = Text(authObj, "chatgpt_account_id");
                plan = Text(authObj, "chatgpt_plan_type");
            }
            DateTimeOffset? exp = root.TryGetProperty("exp", out var expEl) && expEl.TryGetInt64(out long unix)
                ? DateTimeOffset.FromUnixTimeSeconds(unix)
                : null;
            return (email, plan, acct, exp);
        }
        catch { return (null, null, null, null); }
    }

    public static string BuildAuthorizeUrl(string codeChallenge, string state)
    {
        var qs = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = ClientId,
            ["redirect_uri"] = RedirectUri,
            ["scope"] = Scopes,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["state"] = state,
            ["id_token_add_organizations"] = "true",
            ["codex_cli_simplified_flow"] = "true",
            ["originator"] = Originator,
        };
        return AuthorizeEndpoint + "?" + string.Join("&", qs.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
    }

    internal static string GeneratePkceVerifier() => GenerateRandomUrlSafe(32);

    internal static string GeneratePkceChallenge(string verifier)
    {
        byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Base64UrlEncode(hash);
    }

    private static string GenerateRandomUrlSafe(int bytes)
    {
        byte[] buf = new byte[bytes];
        RandomNumberGenerator.Fill(buf);
        return Base64UrlEncode(buf);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            string k = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
            string v = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            map[k] = v;
        }
        return map;
    }

    private static async Task WriteCallbackPageAsync(HttpListenerResponse resp, bool ok, string title, string detail)
    {
        string accent = ok ? "#34c759" : "#ff5a5f";
        string html = $$"""
            <!doctype html><html><head><meta charset="utf-8"><title>{{WebUtility.HtmlEncode(title)}}</title>
            <style>body{margin:0;height:100vh;display:flex;align-items:center;justify-content:center;background:#0b0b0e;color:#f5f5f7;font-family:Segoe UI,system-ui,sans-serif;}
            .card{background:#151519;border:1px solid #2b2b33;border-radius:16px;padding:32px 36px;max-width:420px;text-align:center;}
            .dot{width:12px;height:12px;border-radius:6px;background:{{accent}};margin:0 auto 14px;}
            h1{font-size:20px;margin:0 0 8px;font-weight:600;}p{color:#a8a8b3;font-size:13.5px;margin:0;line-height:1.5;}</style></head>
            <body><div class="card"><div class="dot"></div><h1>{{WebUtility.HtmlEncode(title)}}</h1><p>{{WebUtility.HtmlEncode(detail)}}</p></div></body></html>
            """;
        byte[] bytes = Encoding.UTF8.GetBytes(html);
        resp.StatusCode = ok ? 200 : 400;
        resp.ContentType = "text/html; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        resp.Close();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_authFile)) return;
            var loaded = JsonSerializer.Deserialize<ChatGptAccountState>(File.ReadAllText(_authFile));
            if (loaded is not null)
                lock (_stateLock) _state = loaded;
        }
        catch { }
    }

    private void SaveLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_authFile)!);
            string tmp = _authFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, _authFile, overwrite: true);
        }
        catch { }
    }

    private static string? Text(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public void Dispose()
    {
        _http.Dispose();
        _refreshGate.Dispose();
    }
}
