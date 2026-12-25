#if NOTHING_LAPTOP
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Nothing.ComputerUse;

/// <summary>
/// Opt-in loopback-only Computer Use MCP server mounted at http://127.0.0.1:17870/mcp/computer-use.
/// Uses stateless MCP JSON-RPC 2.0 over HTTP so it stays completely isolated from the image MCP server
/// at /mcp, uses a separate DPAPI-encrypted bearer key, honors Tutor/DryRun postures, applies sensitive
/// window blackout to screenshots, and enforces an unbypassable local human-only Confirm gate on
/// high-risk/destructive calls.
/// </summary>
internal sealed class ComputerUseMcpServer
{
    public const string RoutePath = "/mcp/computer-use";
    public const string EndpointAddress = LocalServer.Address + RoutePath;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Func<CancellationToken, Task<string>> _listApps;
    private readonly Func<string?, int, CancellationToken, Task<string>> _getAppState;
    private readonly Func<string?, CancellationToken, Task<(byte[]? Png, string? Note, bool CoveredBySensitive)>> _captureScreen;
    private readonly Func<string, string?, string?, string?, CancellationToken, Task<ToolExecutionResult>> _annotate;
    private readonly Func<string, string, bool, CancellationToken, Task<ToolExecutionResult>> _clickRef;
    private readonly Func<string?, string, bool, bool, CancellationToken, Task<ToolExecutionResult>> _typeText;
    private readonly Func<string, CancellationToken, Task<ToolExecutionResult>> _pressKey;
    private readonly Func<string?, string, int, CancellationToken, Task<ToolExecutionResult>> _scroll;
    private readonly Func<CancellationToken, Task<ToolExecutionResult>> _undoLast;
    private readonly Func<ApprovalRequest, CancellationToken, Task<bool>> _requestHumanConfirm;
    private readonly Func<ExecutionPosture> _getPosture;
    private readonly Func<string, RiskAssessment> _classifyRisk;

    public ComputerUseMcpServer(
        Func<CancellationToken, Task<string>> listApps,
        Func<string?, int, CancellationToken, Task<string>> getAppState,
        Func<string?, CancellationToken, Task<(byte[]? Png, string? Note, bool CoveredBySensitive)>> captureScreen,
        Func<string, string?, string?, string?, CancellationToken, Task<ToolExecutionResult>> annotate,
        Func<string, string, bool, CancellationToken, Task<ToolExecutionResult>> clickRef,
        Func<string?, string, bool, bool, CancellationToken, Task<ToolExecutionResult>> typeText,
        Func<string, CancellationToken, Task<ToolExecutionResult>> pressKey,
        Func<string?, string, int, CancellationToken, Task<ToolExecutionResult>> scroll,
        Func<CancellationToken, Task<ToolExecutionResult>> undoLast,
        Func<ApprovalRequest, CancellationToken, Task<bool>> requestHumanConfirm,
        Func<ExecutionPosture> getPosture,
        Func<string, RiskAssessment>? classifyRisk = null)
    {
        _listApps = listApps;
        _getAppState = getAppState;
        _captureScreen = captureScreen;
        _annotate = annotate;
        _clickRef = clickRef;
        _typeText = typeText;
        _pressKey = pressKey;
        _scroll = scroll;
        _undoLast = undoLast;
        _requestHumanConfirm = requestHumanConfirm;
        _getPosture = getPosture;
        _classifyRisk = classifyRisk ?? (summary => new RiskAssessment(RiskTier.ConfirmRequired, "mcp_mutation",
            $"External MCP client requested: {summary}", summary, RequiresTier2: false));
    }

    public static bool IsMutatingTool(string toolName) =>
        toolName is "click_ref" or "type_text" or "press_key" or "scroll" or "undo_last";

    public static bool ToolRequiresHumanConfirm(string toolName, JsonElement args, RiskAssessment risk)
    {
        if (risk.Tier == RiskTier.Blocked) return true;
        if (risk.Tier == RiskTier.ConfirmRequired) return true;
        if (toolName == "press_key")
        {
            string k = (GetStr(args, "keys") ?? "").ToLowerInvariant();
            if (k.Contains("shift+del") || k.Contains("alt+f4") || k.Contains("win+r") || k.Contains("win+x"))
                return true;
        }
        return false;
    }

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapPost(RoutePath, HandleJsonRpcAsync);
        app.MapGet(RoutePath, () => Results.Ok(new
        {
            server = "nothing-computer-use",
            endpoint = EndpointAddress,
            transport = "streamable-http-stateless",
            posture = _getPosture().ToString(),
        }));
    }

    private async Task HandleJsonRpcAsync(HttpContext context)
    {
        using JsonDocument doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
        JsonElement root = doc.RootElement;
        JsonElement id = root.TryGetProperty("id", out JsonElement idEl) ? idEl.Clone() : default;
        string method = GetStr(root, "method") ?? "";
        JsonElement @params = root.TryGetProperty("params", out JsonElement pEl) ? pEl : default;

        if (method == "notifications/initialized")
        {
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            return;
        }

        object response = method switch
        {
            "initialize" => new
            {
                jsonrpc = "2.0",
                id = IdOrNull(id),
                result = new
                {
                    protocolVersion = "2025-03-26",
                    serverInfo = new
                    {
                        name = "nothing-computer-use",
                        title = "Nothing Computer Use",
                        version = typeof(ComputerUseMcpServer).Assembly.GetName().Version?.ToString(3) ?? "2.0.2",
                    },
                    capabilities = new { tools = new { listChanged = false } },
                    instructions = "Observe, annotate, and safely control Windows apps through Nothing. High-risk/destructive actions require local human confirmation in the Nothing HUD. Honors Tutor (Read-Only) and Dry Run modes.",
                },
            },
            "ping" => new { jsonrpc = "2.0", id = IdOrNull(id), result = new { } },
            "tools/list" => new { jsonrpc = "2.0", id = IdOrNull(id), result = new { tools = BuildToolDefinitions() } },
            "tools/call" => new
            {
                jsonrpc = "2.0",
                id = IdOrNull(id),
                result = await DispatchToolCallAsync(@params, context.RequestAborted).ConfigureAwait(false),
            },
            _ => new
            {
                jsonrpc = "2.0",
                id = IdOrNull(id),
                error = new { code = -32601, message = $"Unknown MCP method: {method}" },
            },
        };

        context.Response.ContentType = "application/json";
        await JsonSerializer.SerializeAsync(context.Response.Body, response, JsonOpts, context.RequestAborted).ConfigureAwait(false);
    }

    internal async Task<object> DispatchToolCallAsync(JsonElement @params, CancellationToken cancellation)
    {
        string name = GetStr(@params, "name") ?? "";
        JsonElement args = @params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("arguments", out JsonElement aEl)
            ? aEl : default;

        // Explicitly IGNORE any client-supplied auto-approval / bypass fields (DeskDive invariant).
        ExecutionPosture posture = _getPosture();
        if (IsMutatingTool(name))
        {
            if (posture == ExecutionPosture.Tutor)
                return TextResult($"Blocked: Nothing is in Tutor (Read-Only) mode. '{name}' is disabled; use get_app_state, capture_screen, or annotate instead.", isError: true);
            if (posture == ExecutionPosture.DryRun)
            {
                string preview = FormatMcpDryRunPreview(name, args);
                return TextResult(preview, isError: false);
            }
        }

        try
        {
            switch (name)
            {
                case "list_apps":
                {
                    string apps = await _listApps(cancellation).ConfigureAwait(false);
                    return TextResult(PrivacyRedactor.WrapUntrustedData("window_list", PrivacyRedactor.RedactSecrets(apps)), isError: false);
                }

                case "get_app_state":
                {
                    string? target = GetStr(args, "app");
                    int maxChars = Math.Clamp(GetInt(args, "max_chars") ?? 3200, 400, 8000);
                    string state = await _getAppState(target, maxChars, cancellation).ConfigureAwait(false);
                    return TextResult(PrivacyRedactor.WrapUntrustedData("app_state", PrivacyRedactor.RedactSecrets(state)), isError: false);
                }

                case "capture_screen":
                {
                    string? target = GetStr(args, "app");
                    var (png, note, covered) = await _captureScreen(target, cancellation).ConfigureAwait(false);
                    if (covered)
                        return TextResult(note ?? "Capture paused: a sensitive window (password manager/auth prompt) covers the target window.", isError: true);
                    if (png is null || png.Length == 0)
                        return TextResult(note ?? "Could not capture target screen.", isError: true);
                    return new
                    {
                        content = new object[]
                        {
                            new { type = "text", text = note ?? "Captured blackout-filtered screen (sensitive windows masked)." },
                            new { type = "image", data = Convert.ToBase64String(png), mimeType = "image/png" },
                        },
                        isError = false,
                    };
                }

                case "annotate":
                {
                    string kind = GetStr(args, "kind") ?? "highlight_rect";
                    string? refId = GetStr(args, "ref");
                    string? text = GetStr(args, "text");
                    string? color = GetStr(args, "color");
                    ToolExecutionResult res = await _annotate(kind, refId, text, color, cancellation).ConfigureAwait(false);
                    return TextResult(res.Message, !res.Succeeded);
                }

                case "click_ref":
                {
                    string refId = GetStr(args, "ref") ?? "";
                    if (string.IsNullOrWhiteSpace(refId))
                        return TextResult("click_ref requires 'ref'.", isError: true);
                    string button = GetStr(args, "button") ?? "left";
                    bool dbl = GetBool(args, "double_click");
                    string preview = $"MCP click_ref([{refId}], {button}{(dbl ? ", double" : "")})";
                    if (!await EnsureHumanApprovalIfNeededAsync(name, args, preview, cancellation).ConfigureAwait(false))
                        return TextResult("Denied by local user or blocked by SafetyGuard.", isError: true);
                    ToolExecutionResult res = await _clickRef(refId, button, dbl, cancellation).ConfigureAwait(false);
                    return TextResult(PrivacyRedactor.RedactSecrets(res.Message), !res.Succeeded);
                }

                case "type_text":
                {
                    string? refId = GetStr(args, "ref");
                    string text = GetStr(args, "text") ?? "";
                    bool clearFirst = GetBool(args, "clear_first", fallback: true);
                    bool pressEnter = GetBool(args, "press_enter");
                    string preview = $"MCP type_text({refId ?? "focused"}, {text.Length} chars{(pressEnter ? ", Enter" : "")})";
                    if (!await EnsureHumanApprovalIfNeededAsync(name, args, preview, cancellation).ConfigureAwait(false))
                        return TextResult("Denied by local user or blocked by SafetyGuard.", isError: true);
                    ToolExecutionResult res = await _typeText(refId, text, clearFirst, pressEnter, cancellation).ConfigureAwait(false);
                    return TextResult(PrivacyRedactor.RedactSecrets(res.Message), !res.Succeeded);
                }

                case "press_key":
                {
                    string keys = GetStr(args, "keys") ?? "";
                    if (string.IsNullOrWhiteSpace(keys))
                        return TextResult("press_key requires 'keys'.", isError: true);
                    string preview = $"MCP press_key({keys})";
                    if (!await EnsureHumanApprovalIfNeededAsync(name, args, preview, cancellation).ConfigureAwait(false))
                        return TextResult("Denied by local user or blocked by SafetyGuard.", isError: true);
                    ToolExecutionResult res = await _pressKey(keys, cancellation).ConfigureAwait(false);
                    return TextResult(res.Message, !res.Succeeded);
                }

                case "scroll":
                {
                    string? refId = GetStr(args, "ref");
                    string dir = GetStr(args, "direction") ?? "down";
                    int amount = Math.Clamp(GetInt(args, "amount") ?? 4, 1, 20);
                    ToolExecutionResult res = await _scroll(refId, dir, amount, cancellation).ConfigureAwait(false);
                    return TextResult(res.Message, !res.Succeeded);
                }

                case "wait":
                {
                    int ms = Math.Clamp(GetInt(args, "ms") ?? 500, 50, 10_000);
                    await Task.Delay(ms, cancellation).ConfigureAwait(false);
                    return TextResult($"Waited {ms} ms.", isError: false);
                }

                case "undo_last":
                {
                    string preview = "MCP undo_last()";
                    if (!await EnsureHumanApprovalIfNeededAsync(name, args, preview, cancellation).ConfigureAwait(false))
                        return TextResult("Denied by local user.", isError: true);
                    ToolExecutionResult res = await _undoLast(cancellation).ConfigureAwait(false);
                    return TextResult(res.Message, !res.Succeeded);
                }

                default:
                    return TextResult($"Unknown Computer Use MCP tool '{name}'.", isError: true);
            }
        }
        catch (OperationCanceledException)
        {
            return TextResult("Tool call canceled.", isError: true);
        }
        catch (Exception ex)
        {
            return TextResult($"Tool error: {PrivacyRedactor.RedactForLog(ex.Message)}", isError: true);
        }
    }

    private async Task<bool> EnsureHumanApprovalIfNeededAsync(string toolName, JsonElement args, string preview, CancellationToken cancellation)
    {
        RiskAssessment risk = _classifyRisk(preview);
        if (risk.Tier == RiskTier.Blocked) return false;
        if (!ToolRequiresHumanConfirm(toolName, args, risk)) return true;

        // Unbypassable local human-only confirmation: CanScopeApprove MUST ALWAYS be false.
        var req = new ApprovalRequest(
            Title: $"External MCP: approve {toolName}?",
            Category: risk.Category,
            Reason: $"An external MCP client requested a gated action. Click Allow Once directly on screen to confirm. {risk.Reason}",
            ActionPreview: PrivacyRedactor.RedactSecrets(preview),
            Tier2Flagged: true,
            CanScopeApprove: false,
            AppProcess: "MCP client");
        return await _requestHumanConfirm(req, cancellation).ConfigureAwait(false);
    }

    private static string FormatMcpDryRunPreview(string name, JsonElement args)
    {
        string summary = name switch
        {
            "click_ref" => $"click [{GetStr(args, "ref")}] ({GetStr(args, "button") ?? "left"})",
            "type_text" => $"type {(GetStr(args, "text")?.Length ?? 0)} chars into {GetStr(args, "ref") ?? "focused"}",
            "press_key" => $"press_key {GetStr(args, "keys")}",
            "scroll" => $"scroll {GetStr(args, "direction") ?? "down"} ({GetInt(args, "amount") ?? 4})",
            "undo_last" => "undo_last",
            _ => name,
        };
        return $"[DRY RUN] Would execute MCP tool: {PrivacyRedactor.RedactSecrets(summary)}";
    }

    private static object[] BuildToolDefinitions() =>
    [
        Def("list_apps", "List visible top-level Windows apps (redacted titles, process names, hwnd, bounds).", Obj(new()), readOnly: true),
        Def("get_app_state", "Get a redacted progressive UIA3/CDP snapshot of the active or named app.", Obj(new { app = Str("Optional window title or process name."), max_chars = Int("Max chars (400-8000).", 400, 8000) }), readOnly: true),
        Def("capture_screen", "Capture a blackout-filtered PNG screenshot (sensitive windows masked solid black).", Obj(new { app = Str("Optional window title or process name.") }), readOnly: true),
        Def("annotate", "Draw a click-through guide overlay (highlight_rect, highlight_circle, point_at, note, clear).", Obj(new { kind = Str("Overlay kind."), @ref = Str("Target element ref."), text = Str("Callout text."), color = Str("Optional hex color.") }), readOnly: false),
        Def("click_ref", "Click an element ref from get_app_state. High-risk controls pause for human confirmation.", Obj(new { @ref = Str("Element ref ID."), button = Str("left|right|middle"), double_click = Bool("Double click.") }, "ref"), readOnly: false),
        Def("type_text", "Type text into a ref or focused control. Sensitive fields pause for human confirmation.", Obj(new { @ref = Str("Optional element ref ID."), text = Str("Text to type."), clear_first = Bool("Clear existing text."), press_enter = Bool("Press Enter after typing.") }, "text"), readOnly: false),
        Def("press_key", "Send a hotkey or key press (e.g. ctrl+s, enter). Destructive combos require human confirmation.", Obj(new { keys = Str("Key or chord.") }, "keys"), readOnly: false),
        Def("scroll", "Scroll a window or element ref.", Obj(new { @ref = Str("Optional element ref ID."), direction = Str("up|down|left|right"), amount = Int("Ticks (1-20).", 1, 20) }), readOnly: false),
        Def("wait", "Pause briefly for UI settling (50-10000 ms).", Obj(new { ms = Int("Milliseconds.", 50, 10_000) }), readOnly: true),
        Def("undo_last", "Undo the last recorded reversible Computer Use run (requires human confirmation).", Obj(new()), readOnly: false),
    ];

    private static object Def(string name, string desc, object schema, bool readOnly) => new
    {
        name,
        description = desc,
        inputSchema = schema,
        annotations = new { readOnlyHint = readOnly, openWorldHint = false },
    };

    private static object Obj(object props, params string[] required) => new
    {
        type = "object",
        properties = props,
        required,
        additionalProperties = false,
    };

    private static object Str(string description) => new { type = "string", description };
    private static object Bool(string description) => new { type = "boolean", description };
    private static object Int(string description, int min, int max) => new { type = "integer", description, minimum = min, maximum = max };

    private static object TextResult(string text, bool isError) => new
    {
        content = new[] { new { type = "text", text } },
        isError,
    };

    private static object? IdOrNull(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.Number => id.TryGetInt64(out long l) ? l : id.GetDouble(),
        JsonValueKind.String => id.GetString(),
        _ => null,
    };

    private static string? GetStr(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out JsonElement p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() : null;

    private static int? GetInt(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out JsonElement p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v)
            ? v : null;

    private static bool GetBool(JsonElement el, string prop, bool fallback = false) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out JsonElement p)
            ? p.ValueKind == JsonValueKind.True ? true : p.ValueKind == JsonValueKind.False ? false : fallback
            : fallback;

    public static string BuildClientConfigSnippet(string client, string bearerKey)
    {
        string safeKey = string.IsNullOrWhiteSpace(bearerKey) ? "<YOUR_CU_MCP_KEY>" : bearerKey;
        return client.Trim().ToLowerInvariant() switch
        {
            "codex" => $"""
                [mcp_servers.nothing_cu]
                url = "{EndpointAddress}"
                bearer_token = "{safeKey}"
                """,
            "opencode" => $$"""
                {
                  "mcp": {
                    "nothing-cu": {
                      "type": "remote",
                      "url": "{{EndpointAddress}}",
                      "headers": { "Authorization": "Bearer {{safeKey}}" }
                    }
                  }
                }
                """,
            "gemini" or "gemini-cli" => $$"""
                {
                  "mcpServers": {
                    "nothing-cu": {
                      "httpUrl": "{{EndpointAddress}}",
                      "headers": { "Authorization": "Bearer {{safeKey}}" }
                    }
                  }
                }
                """,
            "cursor" => $$"""
                {
                  "mcpServers": {
                    "nothing-cu": {
                      "url": "{{EndpointAddress}}",
                      "headers": { "Authorization": "Bearer {{safeKey}}" }
                    }
                  }
                }
                """,
            _ => $$"""
                claude mcp add --transport http nothing-cu {{EndpointAddress}} --header "Authorization: Bearer {{safeKey}}"
                """,
        };
    }
}
#endif
