using System.Collections.Concurrent;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Nothing.ComputerUse;

internal sealed record McpServerConfig(
    string Name,
    string Transport = "stdio", // "stdio" | "http"
    string? Command = null,
    string[]? Args = null,
    string? Endpoint = null,
    string? WorkingDirectory = null,
    bool Enabled = true,
    Dictionary<string, string>? Headers = null,
    Dictionary<string, string>? Env = null);

internal sealed record McpDiscoveredTool(string ServerName, string ToolName, string Description, JsonElement? InputSchema = null);

internal sealed record McpServerStatus(string Name, string Transport, bool Enabled, bool Connected, int ToolCount, string? LastError);

/// <summary>
/// Connects Nothing Computer Use to user-configured external MCP servers (Data/mcp-clients.json)
/// via ModelContextProtocol.Client (already bundled in Nothing.csproj).
/// Runs silently over stdio/HTTP without touching the user's cursor or stealing window focus.
/// Also manages non-blocking Background Headless CDP jobs.
/// </summary>
internal sealed class McpConnectorClient : IAsyncDisposable
{
    private static readonly TimeSpan FailedServerBackoff = TimeSpan.FromSeconds(30);
    private readonly string _configPath;
    private readonly ConcurrentDictionary<string, (McpClient Client, string Fingerprint)> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, McpDiscoveredTool[]> _toolCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _serverErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _retryAfter = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, string, IReadOnlyDictionary<string, object?>, CancellationToken, Task<ToolExecutionResult>>? _mockDispatcher;
    private readonly SemaphoreSlim _connectLock = new(1);
    private readonly SemaphoreSlim _discoverLock = new(1);

    public string ConfigPath => _configPath;

    public IReadOnlyDictionary<string, string> LastErrors => _serverErrors;

    public McpConnectorClient(
        string dataDirectory,
        Func<string, string, IReadOnlyDictionary<string, object?>, CancellationToken, Task<ToolExecutionResult>>? mockDispatcher = null)
    {
        _configPath = Path.Combine(dataDirectory, "mcp-clients.json");
        _mockDispatcher = mockDispatcher;
    }

    public McpServerConfig[] LoadConfig()
    {
        try
        {
            if (!File.Exists(_configPath)) return [];
            string json = File.ReadAllText(_configPath, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<McpServerConfig[]>(json, ComputerUseJson.Options);
            return list?.Where(c => !string.IsNullOrWhiteSpace(c.Name)).ToArray() ?? [];
        }
        catch (Exception ex)
        {
            _serverErrors["_config"] = $"Could not read mcp-clients.json: {PrivacyRedactor.RedactForLog(ex.Message)}";
            return [];
        }
    }

    public void SaveConfig(McpServerConfig[] servers)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
        string staged = _configPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(staged, JsonSerializer.Serialize(servers, ComputerUseJson.Options), new UTF8Encoding(false));
            File.Move(staged, _configPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(staged)) File.Delete(staged); } catch { }
        }

        // Invalidate cached tools, errors, backoff timers, and removed/modified client sessions immediately.
        var desired = servers.Where(s => s.Enabled)
            .ToDictionary(s => s.Name.Trim(), ConfigFingerprint, StringComparer.OrdinalIgnoreCase);
        foreach (string existing in _clients.Keys.ToArray())
        {
            if (!desired.TryGetValue(existing, out string? fp) ||
                (_clients.TryGetValue(existing, out var entry) && entry.Fingerprint != fp))
            {
                EvictClient(existing);
            }
        }
        _toolCache.Clear();
        _serverErrors.Clear();
        _retryAfter.Clear();
    }

    public McpServerStatus[] GetServerStatus()
    {
        McpServerConfig[] servers = LoadConfig();
        return servers.Select(cfg => new McpServerStatus(
            cfg.Name,
            (cfg.Transport ?? "stdio").ToLowerInvariant(),
            cfg.Enabled,
            _clients.ContainsKey(cfg.Name),
            _toolCache.TryGetValue(cfg.Name, out var tools) ? tools.Length : 0,
            _serverErrors.TryGetValue(cfg.Name, out var err) ? err : null)).ToArray();
    }

    public static (bool Ok, string? Error, McpServerConfig[]? Servers) ValidateConfigJson(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return (true, null, []);
        try
        {
            var parsed = JsonSerializer.Deserialize<McpServerConfig[]>(rawJson, ComputerUseJson.Options);
            if (parsed is null) return (false, "Expected a JSON array of MCP server configs.", null);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in parsed)
            {
                if (string.IsNullOrWhiteSpace(s.Name))
                    return (false, "Each MCP server entry requires a non-empty 'name'.", null);
                if (!names.Add(s.Name.Trim()))
                    return (false, $"Duplicate MCP server name '{s.Name}'. Each server name must be unique.", null);
                string t = (s.Transport ?? "stdio").Trim().ToLowerInvariant();
                if (t == "http")
                {
                    if (string.IsNullOrWhiteSpace(s.Endpoint) ||
                        !Uri.TryCreate(s.Endpoint, UriKind.Absolute, out Uri? uri) ||
                        (uri.Scheme != "http" && uri.Scheme != "https"))
                        return (false, $"HTTP MCP server '{s.Name}' requires a valid http:// or https:// 'endpoint' URL.", null);
                }
                else if (t == "stdio")
                {
                    if (string.IsNullOrWhiteSpace(s.Command))
                        return (false, $"Stdio MCP server '{s.Name}' requires a 'command'.", null);
                }
                else
                {
                    return (false, $"MCP server '{s.Name}' uses unsupported transport '{s.Transport}'. Use 'stdio' or 'http'.", null);
                }
            }
            return (true, null, parsed);
        }
        catch (JsonException ex)
        {
            return (false, $"Invalid JSON: {ex.Message}", null);
        }
    }

    public async Task<McpDiscoveredTool[]> DiscoverToolsAsync(CancellationToken cancellation = default, bool forceRefresh = false)
    {
        McpServerConfig[] servers = LoadConfig().Where(s => s.Enabled).ToArray();
        if (servers.Length == 0) return [];

        if (!await _discoverLock.WaitAsync(0, cancellation).ConfigureAwait(false))
        {
            // Avoid overlapping discovery stampedes from repeated agent turns; return cached tools.
            return _toolCache.Values.SelectMany(x => x).ToArray();
        }
        try
        {
            var tasks = servers.Select(cfg => DiscoverServerToolsAsync(cfg, forceRefresh, cancellation)).ToArray();
            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            return results.SelectMany(x => x).ToArray();
        }
        finally
        {
            _discoverLock.Release();
        }
    }

    public async Task<(McpServerStatus[] Statuses, McpDiscoveredTool[] Tools)> TestAllAsync(CancellationToken cancellation = default)
    {
        _retryAfter.Clear();
        _toolCache.Clear();
        McpDiscoveredTool[] tools = await DiscoverToolsAsync(cancellation, forceRefresh: true).ConfigureAwait(false);
        return (GetServerStatus(), tools);
    }

    private async Task<McpDiscoveredTool[]> DiscoverServerToolsAsync(McpServerConfig cfg, bool forceRefresh, CancellationToken cancellation)
    {
        if (!forceRefresh && _toolCache.TryGetValue(cfg.Name, out var cached))
            return cached;
        if (!forceRefresh && _retryAfter.TryGetValue(cfg.Name, out var until) && until > DateTimeOffset.UtcNow)
            return [];

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                McpClient? client = await GetOrConnectAsync(cfg, timeout.Token).ConfigureAwait(false);
                if (client is null)
                {
                    _retryAfter[cfg.Name] = DateTimeOffset.UtcNow + FailedServerBackoff;
                    return [];
                }
                var tools = await client.ListToolsAsync(cancellationToken: timeout.Token).ConfigureAwait(false);
                var mapped = tools.Select(t => new McpDiscoveredTool(
                    cfg.Name,
                    t.Name,
                    (t.Description ?? "").Trim(),
                    t.JsonSchema.ValueKind == JsonValueKind.Object ? t.JsonSchema.Clone() : null)).ToArray();
                _toolCache[cfg.Name] = mapped;
                _serverErrors.TryRemove(cfg.Name, out _);
                _retryAfter.TryRemove(cfg.Name, out _);
                return mapped;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                EvictClient(cfg.Name);
                _serverErrors[cfg.Name] = PrivacyRedactor.RedactForLog(ex.Message);
                if (attempt == 1)
                    _retryAfter[cfg.Name] = DateTimeOffset.UtcNow + FailedServerBackoff;
            }
        }
        return [];
    }

    public string FormatToolsForPrompt(int maxTokens = 120)
    {
        McpDiscoveredTool[] tools = _toolCache.Values.SelectMany(x => x).ToArray();
        if (tools.Length == 0) return "";
        int maxChars = Math.Max(40, maxTokens * 4 - 4);
        var sb = new StringBuilder("MCP TOOLS (background, zero focus steal): ");
        int count = 0;
        foreach (var t in tools.Take(16))
        {
            string desc = string.IsNullOrWhiteSpace(t.Description) ? "" : $" ({Truncate(t.Description.ReplaceLineEndings(" "), 38)})";
            string entry = count == 0 ? $"{t.ServerName}:{t.ToolName}{desc}" : $", {t.ServerName}:{t.ToolName}{desc}";
            if (sb.Length + entry.Length > maxChars)
            {
                string compact = count == 0 ? $"{t.ServerName}:{t.ToolName}" : $", {t.ServerName}:{t.ToolName}";
                if (sb.Length + compact.Length > maxChars) break;
                entry = compact;
            }
            sb.Append(entry);
            count++;
        }
        return count > 0 ? sb.ToString() : "";
    }

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..(maxLen - 1)].TrimEnd() + "…";

    public async Task<ToolExecutionResult> CallToolAsync(
        string serverName,
        string toolName,
        string? argumentsJson,
        CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(serverName) || string.IsNullOrWhiteSpace(toolName))
            return new(false, "mcp requires server and tool name (e.g. target=\"notes:search\").", StateMayHaveChanged: false);

        IReadOnlyDictionary<string, object?> args = ParseArguments(argumentsJson);

        if (_mockDispatcher is not null)
            return await _mockDispatcher(serverName.Trim(), toolName.Trim(), args, cancellation).ConfigureAwait(false);

        McpServerConfig? cfg = LoadConfig().FirstOrDefault(s =>
            s.Enabled && s.Name.Equals(serverName.Trim(), StringComparison.OrdinalIgnoreCase));
        if (cfg is null)
            return new(false, $"MCP server '{serverName}' is not configured or enabled in Data\\mcp-clients.json.", StateMayHaveChanged: false);

        Exception? lastErr = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                McpClient? client = await GetOrConnectAsync(cfg, cancellation).ConfigureAwait(false);
                if (client is null)
                {
                    string reason = _serverErrors.TryGetValue(cfg.Name, out var e) ? $" ({e})" : "";
                    return new(false, $"Could not connect to MCP server '{cfg.Name}'{reason}.", StateMayHaveChanged: false);
                }

                CallToolResult res = await client.CallToolAsync(toolName.Trim(), args, cancellationToken: cancellation).ConfigureAwait(false);
                bool isErr = res.IsError == true;
                string payload = ExtractToolResultText(res);
                string safePayload = PrivacyRedactor.RedactSecrets(payload);
                _serverErrors.TryRemove(cfg.Name, out _);
                string shortErr = isErr && safePayload.Length > 0
                    ? $": {(safePayload.Length > 140 ? safePayload[..139] + "…" : safePayload)}"
                    : ".";
                return new(
                    Succeeded: !isErr,
                    Message: isErr ? $"MCP {cfg.Name}:{toolName} returned an error{shortErr}" : $"MCP {cfg.Name}:{toolName} succeeded.",
                    StateMayHaveChanged: false,
                    ExtractedData: string.IsNullOrEmpty(safePayload) ? null : safePayload);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (attempt == 0 && ex is IOException or HttpRequestException or ObjectDisposedException or InvalidOperationException)
            {
                lastErr = ex;
                EvictClient(cfg.Name);
                _toolCache.TryRemove(cfg.Name, out _);
            }
            catch (Exception ex)
            {
                lastErr = ex;
                break;
            }
        }
        string errText = PrivacyRedactor.RedactForLog(lastErr?.Message ?? "Unknown error");
        _serverErrors[cfg.Name] = errText;
        return new(false, $"MCP call {serverName}:{toolName} failed: {errText}", StateMayHaveChanged: false);
    }

    private static string ExtractToolResultText(CallToolResult res)
    {
        var sb = new StringBuilder();
        if (res.Content is not null)
        {
            foreach (ContentBlock block in res.Content)
            {
                switch (block)
                {
                    case TextContentBlock tb when !string.IsNullOrEmpty(tb.Text):
                        sb.AppendLine(tb.Text);
                        break;
                    case EmbeddedResourceBlock emb when emb.Resource is TextResourceContents tr && !string.IsNullOrEmpty(tr.Text):
                        sb.AppendLine(tr.Text);
                        break;
                    case ResourceLinkBlock link when !string.IsNullOrEmpty(link.Uri):
                        sb.AppendLine($"Resource: {link.Name ?? link.Uri} ({link.Uri})");
                        break;
                }
            }
        }
        if (sb.Length == 0 && res.StructuredContent is JsonElement structured &&
            structured.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            sb.AppendLine(structured.GetRawText());
        }
        return sb.ToString().Trim();
    }

    internal static (string Server, string Tool) SplitServerAndTool(string? target, string? query)
    {
        string raw = (target ?? "").Trim();
        int sep = raw.IndexOf(':');
        if (sep < 0) sep = raw.IndexOf('/');
        if (sep > 0 && sep + 1 < raw.Length)
            return (raw[..sep].Trim(), raw[(sep + 1)..].Trim());
        return (raw, (query ?? "").Trim());
    }

    internal static IReadOnlyDictionary<string, object?> ParseArguments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, object?>();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return new Dictionary<string, object?>();
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (JsonProperty p in doc.RootElement.EnumerateObject())
                dict[p.Name] = UnwrapJson(p.Value);
            return dict;
        }
        catch
        {
            return new Dictionary<string, object?>();
        }
    }

    private static object? UnwrapJson(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Number => el.TryGetInt64(out long l) ? l : el.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null => null,
        _ => el.Clone(),
    };

    private static string ConfigFingerprint(McpServerConfig cfg) =>
        JsonSerializer.Serialize(cfg, ComputerUseJson.Options);

    private void EvictClient(string name)
    {
        if (_clients.TryRemove(name, out var removed))
        {
            _ = Task.Run(async () =>
            {
                try { await removed.Client.DisposeAsync().ConfigureAwait(false); } catch { }
            });
        }
    }

    private async Task<McpClient?> GetOrConnectAsync(McpServerConfig cfg, CancellationToken cancellation)
    {
        string fp = ConfigFingerprint(cfg);
        if (_clients.TryGetValue(cfg.Name, out var existing) && existing.Fingerprint == fp)
            return existing.Client;

        await _connectLock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (_clients.TryGetValue(cfg.Name, out existing) && existing.Fingerprint == fp)
                return existing.Client;
            if (existing.Client is not null)
                EvictClient(cfg.Name);

            IClientTransport transport;
            if ((cfg.Transport ?? "stdio").Equals("http", StringComparison.OrdinalIgnoreCase))
            {
                transport = new HttpClientTransport(new HttpClientTransportOptions
                {
                    Endpoint = new Uri(cfg.Endpoint!),
                    Name = cfg.Name,
                    AdditionalHeaders = cfg.Headers,
                    ConnectionTimeout = TimeSpan.FromSeconds(10),
                });
            }
            else
            {
                transport = new StdioClientTransport(new StdioClientTransportOptions
                {
                    Name = cfg.Name,
                    Command = cfg.Command!,
                    Arguments = cfg.Args?.ToList() ?? [],
                    WorkingDirectory = string.IsNullOrWhiteSpace(cfg.WorkingDirectory) ? null : cfg.WorkingDirectory,
                    InheritEnvironmentVariables = true,
                    EnvironmentVariables = cfg.Env?.ToDictionary(kv => kv.Key, kv => (string?)kv.Value, StringComparer.Ordinal),
                });
            }

            McpClient client = await McpClient.CreateAsync(transport, cancellationToken: cancellation).ConfigureAwait(false);
            _clients[cfg.Name] = (client, fp);
            _serverErrors.TryRemove(cfg.Name, out _);
            return client;
        }
        catch (Exception ex)
        {
            _serverErrors[cfg.Name] = PrivacyRedactor.RedactForLog(ex.Message);
            return null;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var kv in _clients)
        {
            try { await kv.Value.Client.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _clients.Clear();
        _toolCache.Clear();
        _serverErrors.Clear();
        _retryAfter.Clear();
        _connectLock.Dispose();
        _discoverLock.Dispose();
    }
}

/// <summary>
/// Executes non-blocking research/extract jobs in a hidden background Chromium tab via CDP
/// without touching the user's cursor or stealing window focus.
/// </summary>
internal sealed class BackgroundCdpJobRunner
{
    private static readonly HttpClient LoopbackHttp = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(3),
    }) { Timeout = TimeSpan.FromSeconds(5) };

    private int _activeJobs;
    public int ActiveJobCount => Volatile.Read(ref _activeJobs);

    internal static bool TryNormalizeHttpUrl(string? raw, out string normalized, out string? error)
    {
        normalized = "";
        error = null;
        string trimmed = (raw ?? "").Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            error = "URL required for background tab.";
            return false;
        }
        if (trimmed.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? parsed) ||
                (parsed.Scheme != "http" && parsed.Scheme != "https"))
            {
                error = "Only http:// and https:// URLs are allowed for background tabs.";
                return false;
            }
            normalized = parsed.ToString();
            return true;
        }
        if (trimmed.Contains(':', StringComparison.Ordinal) &&
            (trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
             trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase)))
        {
            error = "Only http:// and https:// URLs are allowed for background tabs.";
            return false;
        }
        string candidate = "https://" + trimmed;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            error = "Invalid URL for background tab.";
            return false;
        }
        normalized = uri.ToString();
        return true;
    }

    public Task<ToolExecutionResult> RunBackgroundExtractAsync(
        string url,
        Action<int>? onActiveCountChanged,
        Action<string, string>? onDeliveredToChat,
        CancellationToken cancellation = default)
    {
        if (!TryNormalizeHttpUrl(url, out string safeUrl, out string? urlError))
            return Task.FromResult(new ToolExecutionResult(false, urlError!, StateMayHaveChanged: false));

        Interlocked.Increment(ref _activeJobs);
        onActiveCountChanged?.Invoke(ActiveJobCount);

        return Task.Run(async () =>
        {
            string? createdTargetId = null;
            int? port = null;
            try
            {
                var tempRefs = new ElementRefTable();
                await using var cdp = new CdpBridge(tempRefs);
                CdpTarget[] targets = await cdp.DiscoverTargetsAsync(cancellation: cancellation).ConfigureAwait(false);
                CdpTarget? browserHost = targets.FirstOrDefault();
                if (browserHost is null)
                    return new ToolExecutionResult(false, "No Chromium DevTools port found for background tab job.", StateMayHaveChanged: false);
                port = browserHost.Port;

                // Open a silent background tab via CDP HTTP endpoint (does NOT steal focus!).
                string newJson;
                using (HttpResponseMessage resp = await LoopbackHttp.PutAsync(
                    $"http://127.0.0.1:{port}/json/new?{Uri.EscapeDataString(safeUrl)}", null, cancellation).ConfigureAwait(false))
                {
                    newJson = resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false) : "";
                }
                if (!string.IsNullOrWhiteSpace(newJson))
                {
                    using var doc = JsonDocument.Parse(newJson);
                    createdTargetId = ComputerUseJson.GetString(doc.RootElement, "id");
                    string? wsUrl = ComputerUseJson.GetString(doc.RootElement, "webSocketDebuggerUrl");
                    if (!string.IsNullOrWhiteSpace(wsUrl))
                    {
                        var bgTarget = new CdpTarget(createdTargetId ?? "", "", safeUrl, "page", wsUrl, port.Value, $"cdp:{port}");
                        if (await cdp.ConnectTargetAsync(bgTarget, cancellation).ConfigureAwait(false))
                        {
                            await Task.Delay(1800, cancellation).ConfigureAwait(false);
                            ToolExecutionResult extracted = await cdp.ExtractTextAsync(6000, cancellation).ConfigureAwait(false);
                            string summary = extracted.Succeeded && !string.IsNullOrWhiteSpace(extracted.ExtractedData)
                                ? extracted.ExtractedData
                                : "Background tab loaded, no readable text extracted.";
                            onDeliveredToChat?.Invoke($"[Background Job] {safeUrl}", PrivacyRedactor.RedactSecrets(summary));
                            return new ToolExecutionResult(extracted.Succeeded, $"Background extract completed: {safeUrl}", StateMayHaveChanged: false, ExtractedData: summary);
                        }
                    }
                }
                return new ToolExecutionResult(false, $"Could not attach background CDP tab for {safeUrl}.", StateMayHaveChanged: false);
            }
            catch (OperationCanceledException)
            {
                return new ToolExecutionResult(false, "Background web job canceled.", StateMayHaveChanged: false);
            }
            catch (Exception ex)
            {
                return new ToolExecutionResult(false, $"Background web job failed: {PrivacyRedactor.RedactForLog(ex.Message)}", StateMayHaveChanged: false);
            }
            finally
            {
                if (createdTargetId is not null && port.HasValue)
                {
                    try
                    {
                        using HttpResponseMessage _ = await LoopbackHttp.GetAsync(
                            $"http://127.0.0.1:{port.Value}/json/close/{Uri.EscapeDataString(createdTargetId)}", CancellationToken.None).ConfigureAwait(false);
                    }
                    catch { }
                }
                Interlocked.Decrement(ref _activeJobs);
                onActiveCountChanged?.Invoke(ActiveJobCount);
            }
        }, cancellation);
    }

    /// <summary>
    /// Lists open Chromium tabs over CDP loopback without stealing focus or moving the user's cursor.
    /// </summary>
    public async Task<ToolExecutionResult> ListBackgroundTabsAsync(CancellationToken cancellation = default)
    {
        try
        {
            var tempRefs = new ElementRefTable();
            await using var cdp = new CdpBridge(tempRefs);
            CdpTarget[] targets = await cdp.DiscoverTargetsAsync(cancellation: cancellation).ConfigureAwait(false);
            if (targets.Length == 0)
                return new(false, "No Chromium DevTools tabs found on loopback.", StateMayHaveChanged: false);
            string list = string.Join("\n", targets.Select((t, i) => $"{i + 1}. {PrivacyRedactor.RedactSecrets(t.Title)} — {PrivacyRedactor.RedactSecrets(t.Url)}"));
            return new(true, $"Found {targets.Length} tab(s) in background.", StateMayHaveChanged: false, ExtractedData: list);
        }
        catch (Exception ex)
        {
            return new(false, $"Background tab listing failed: {PrivacyRedactor.RedactForLog(ex.Message)}", StateMayHaveChanged: false);
        }
    }

    /// <summary>
    /// Opens a URL silently in a background Chromium tab without focusing Chrome or moving the cursor.
    /// </summary>
    public async Task<ToolExecutionResult> OpenBackgroundTabAsync(string url, CancellationToken cancellation = default)
    {
        if (!TryNormalizeHttpUrl(url, out string safeUrl, out string? urlError))
            return new(false, urlError!, StateMayHaveChanged: false);
        try
        {
            var tempRefs = new ElementRefTable();
            await using var cdp = new CdpBridge(tempRefs);
            CdpTarget[] targets = await cdp.DiscoverTargetsAsync(cancellation: cancellation).ConfigureAwait(false);
            CdpTarget? host = targets.FirstOrDefault();
            if (host is null)
                return new(false, "No Chromium DevTools port open on loopback.", StateMayHaveChanged: false);
            using HttpResponseMessage resp = await LoopbackHttp.PutAsync(
                $"http://127.0.0.1:{host.Port}/json/new?{Uri.EscapeDataString(safeUrl)}", null, cancellation).ConfigureAwait(false);
            return resp.IsSuccessStatusCode
                ? new(true, $"Opened background tab: {safeUrl}", StateMayHaveChanged: false)
                : new(false, $"CDP returned HTTP {(int)resp.StatusCode}.", StateMayHaveChanged: false);
        }
        catch (Exception ex)
        {
            return new(false, $"Could not open background tab: {PrivacyRedactor.RedactForLog(ex.Message)}", StateMayHaveChanged: false);
        }
    }
}
