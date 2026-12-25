using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.WebSockets;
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
    Dictionary<string, string>? Headers = null);

internal sealed record McpDiscoveredTool(string ServerName, string ToolName, string Description, JsonElement? InputSchema = null);

/// <summary>
/// Connects Nothing Computer Use to user-configured external MCP servers (Data/mcp-clients.json)
/// via ModelContextProtocol.Client (already bundled in Nothing.csproj).
/// Runs silently over stdio/HTTP without touching the user's cursor or stealing window focus.
/// Also manages non-blocking Background Headless CDP jobs.
/// </summary>
internal sealed class McpConnectorClient : IAsyncDisposable
{
    private readonly string _configPath;
    private readonly ConcurrentDictionary<string, McpClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, McpDiscoveredTool[]> _toolCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, string, IReadOnlyDictionary<string, object?>, CancellationToken, Task<ToolExecutionResult>>? _mockDispatcher;
    private readonly SemaphoreSlim _connectLock = new(1);

    public string ConfigPath => _configPath;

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
        catch { return []; }
    }

    public void SaveConfig(McpServerConfig[] servers)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
        File.WriteAllText(_configPath, JsonSerializer.Serialize(servers, ComputerUseJson.Options), new UTF8Encoding(false));
    }

    public static (bool Ok, string? Error, McpServerConfig[]? Servers) ValidateConfigJson(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return (true, null, []);
        try
        {
            var parsed = JsonSerializer.Deserialize<McpServerConfig[]>(rawJson, ComputerUseJson.Options);
            if (parsed is null) return (false, "Expected a JSON array of MCP server configs.", null);
            foreach (var s in parsed)
            {
                if (string.IsNullOrWhiteSpace(s.Name))
                    return (false, "Each MCP server entry requires a non-empty 'name'.", null);
                string t = (s.Transport ?? "stdio").ToLowerInvariant();
                if (t == "http")
                {
                    if (string.IsNullOrWhiteSpace(s.Endpoint) || !Uri.TryCreate(s.Endpoint, UriKind.Absolute, out _))
                        return (false, $"HTTP MCP server '{s.Name}' requires a valid absolute 'endpoint' URL.", null);
                }
                else if (string.IsNullOrWhiteSpace(s.Command))
                {
                    return (false, $"Stdio MCP server '{s.Name}' requires a 'command'.", null);
                }
            }
            return (true, null, parsed);
        }
        catch (JsonException ex)
        {
            return (false, $"Invalid JSON: {ex.Message}", null);
        }
    }

    public async Task<McpDiscoveredTool[]> DiscoverToolsAsync(CancellationToken cancellation = default)
    {
        McpServerConfig[] servers = LoadConfig().Where(s => s.Enabled).ToArray();
        if (servers.Length == 0) return [];

        var all = new List<McpDiscoveredTool>();
        foreach (McpServerConfig cfg in servers)
        {
            if (_toolCache.TryGetValue(cfg.Name, out var cached))
            {
                all.AddRange(cached);
                continue;
            }
            try
            {
                McpClient? client = await GetOrConnectAsync(cfg, cancellation).ConfigureAwait(false);
                if (client is null) continue;
                var tools = await client.ListToolsAsync(cancellationToken: cancellation).ConfigureAwait(false);
                var mapped = tools.Select(t => new McpDiscoveredTool(
                    cfg.Name,
                    t.Name,
                    (t.Description ?? "").Trim(),
                    t.JsonSchema.ValueKind == JsonValueKind.Object ? t.JsonSchema.Clone() : null)).ToArray();
                _toolCache[cfg.Name] = mapped;
                all.AddRange(mapped);
            }
            catch { }
        }
        return all.ToArray();
    }

    public string FormatToolsForPrompt(int maxTokens = 120)
    {
        McpDiscoveredTool[] tools = _toolCache.Values.SelectMany(x => x).ToArray();
        if (tools.Length == 0) return "";
        int maxChars = Math.Max(40, maxTokens * 4 - 4);
        var sb = new StringBuilder("MCP TOOLS (background, zero focus steal): ");
        int count = 0;
        foreach (var t in tools.Take(12))
        {
            string entry = count == 0 ? $"{t.ServerName}:{t.ToolName}" : $", {t.ServerName}:{t.ToolName}";
            if (sb.Length + entry.Length > maxChars) break;
            sb.Append(entry);
            count++;
        }
        return count > 0 ? sb.ToString() : "";
    }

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

        try
        {
            McpClient? client = await GetOrConnectAsync(cfg, cancellation).ConfigureAwait(false);
            if (client is null)
                return new(false, $"Could not connect to MCP server '{cfg.Name}'.", StateMayHaveChanged: false);

            CallToolResult res = await client.CallToolAsync(toolName.Trim(), args, cancellationToken: cancellation).ConfigureAwait(false);
            bool isErr = res.IsError == true;
            var sb = new StringBuilder();
            if (res.Content is not null)
            {
                foreach (ContentBlock block in res.Content)
                {
                    if (block is TextContentBlock tb && !string.IsNullOrEmpty(tb.Text))
                        sb.AppendLine(tb.Text);
                }
            }
            string payload = PrivacyRedactor.RedactSecrets(sb.ToString().Trim());
            return new(
                Succeeded: !isErr,
                Message: isErr ? $"MCP {cfg.Name}:{toolName} returned an error." : $"MCP {cfg.Name}:{toolName} succeeded.",
                StateMayHaveChanged: false,
                ExtractedData: string.IsNullOrEmpty(payload) ? null : payload);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new(false, $"MCP call {serverName}:{toolName} failed: {PrivacyRedactor.RedactForLog(ex.Message)}", StateMayHaveChanged: false);
        }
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

    private async Task<McpClient?> GetOrConnectAsync(McpServerConfig cfg, CancellationToken cancellation)
    {
        if (_clients.TryGetValue(cfg.Name, out var existing))
            return existing;

        await _connectLock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (_clients.TryGetValue(cfg.Name, out existing))
                return existing;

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
                });
            }

            McpClient client = await McpClient.CreateAsync(transport, cancellationToken: cancellation).ConfigureAwait(false);
            _clients[cfg.Name] = client;
            return client;
        }
        catch
        {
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
            try { await kv.Value.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _clients.Clear();
        _toolCache.Clear();
        _connectLock.Dispose();
    }
}

/// <summary>
/// Executes non-blocking research/extract jobs in a hidden background Chromium tab via CDP
/// without touching the user's cursor or stealing window focus.
/// </summary>
internal sealed class BackgroundCdpJobRunner
{
    private int _activeJobs;
    public int ActiveJobCount => Volatile.Read(ref _activeJobs);

    public Task<ToolExecutionResult> RunBackgroundExtractAsync(
        string url,
        Action<int>? onActiveCountChanged,
        Action<string, string>? onDeliveredToChat,
        CancellationToken cancellation = default)
    {
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url;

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
                {
                    return new ToolExecutionResult(false, "No Chromium DevTools port found for background tab job.", StateMayHaveChanged: false);
                }
                port = browserHost.Port;

                // Open a silent background tab via CDP HTTP endpoint (does NOT steal focus!).
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                string newJson = await http.PutAsync(
                    $"http://127.0.0.1:{port}/json/new?{Uri.EscapeDataString(url)}", null, cancellation)
                    .ConfigureAwait(false) is var resp && resp.IsSuccessStatusCode
                    ? await resp.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false)
                    : "";
                if (!string.IsNullOrWhiteSpace(newJson))
                {
                    using var doc = JsonDocument.Parse(newJson);
                    createdTargetId = ComputerUseJson.GetString(doc.RootElement, "id");
                    string? wsUrl = ComputerUseJson.GetString(doc.RootElement, "webSocketDebuggerUrl");
                    if (!string.IsNullOrWhiteSpace(wsUrl))
                    {
                        var bgTarget = new CdpTarget(createdTargetId ?? "", "", url, "page", wsUrl, port.Value, $"cdp:{port}");
                        if (await cdp.ConnectTargetAsync(bgTarget, cancellation).ConfigureAwait(false))
                        {
                            await Task.Delay(1800, cancellation).ConfigureAwait(false);
                            ToolExecutionResult extracted = await cdp.ExtractTextAsync(6000, cancellation).ConfigureAwait(false);
                            string summary = extracted.Succeeded && !string.IsNullOrWhiteSpace(extracted.ExtractedData)
                                ? extracted.ExtractedData
                                : "Background tab loaded, no readable text extracted.";
                            onDeliveredToChat?.Invoke($"[Background Job] {url}", PrivacyRedactor.RedactSecrets(summary));
                            return new ToolExecutionResult(extracted.Succeeded, $"Background extract completed: {url}", StateMayHaveChanged: false, ExtractedData: summary);
                        }
                    }
                }
                return new ToolExecutionResult(false, $"Could not attach background CDP tab for {url}.", StateMayHaveChanged: false);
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
                        using var closeHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                        await closeHttp.GetAsync($"http://127.0.0.1:{port.Value}/json/close/{createdTargetId}", CancellationToken.None).ConfigureAwait(false);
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
        if (string.IsNullOrWhiteSpace(url))
            return new(false, "URL required for background tab.", StateMayHaveChanged: false);
        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "https://" + url;
        try
        {
            var tempRefs = new ElementRefTable();
            await using var cdp = new CdpBridge(tempRefs);
            CdpTarget[] targets = await cdp.DiscoverTargetsAsync(cancellation: cancellation).ConfigureAwait(false);
            CdpTarget? host = targets.FirstOrDefault();
            if (host is null)
                return new(false, "No Chromium DevTools port open on loopback.", StateMayHaveChanged: false);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using HttpResponseMessage resp = await http.PutAsync(
                $"http://127.0.0.1:{host.Port}/json/new?{Uri.EscapeDataString(url)}", null, cancellation).ConfigureAwait(false);
            return resp.IsSuccessStatusCode
                ? new(true, $"Opened background tab: {url}", StateMayHaveChanged: false)
                : new(false, $"CDP returned HTTP {(int)resp.StatusCode}.", StateMayHaveChanged: false);
        }
        catch (Exception ex)
        {
            return new(false, $"Could not open background tab: {PrivacyRedactor.RedactForLog(ex.Message)}", StateMayHaveChanged: false);
        }
    }
}
