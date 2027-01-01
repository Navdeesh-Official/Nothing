#if NOTHING_LAPTOP
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Nothing.ComputerUse;

/// <summary>
/// Opt-in loopback-only Computer Use MCP server mounted at http://127.0.0.1:17870/mcp/computer-use.
/// Uses stateless MCP JSON-RPC 2.0 over Streamable HTTP so it stays completely isolated from the image MCP server
/// at /mcp, uses a separate DPAPI-encrypted bearer key, honors Tutor/DryRun postures, applies sensitive
/// window blackout to screenshots, and enforces an unbypassable local human-only Confirm gate on
/// high-risk/destructive calls.
/// </summary>
internal sealed class ComputerUseMcpServer
{
    public const string RoutePath = "/mcp/computer-use";
    public const string EndpointAddress = LocalServer.Address + RoutePath;
    public const string LatestProtocolVersion = "2025-11-25";

    private static readonly string[] SupportedProtocolVersions =
    [
        "2025-11-25",
        "2025-06-18",
        "2025-03-26",
        "2024-11-05",
    ];

    // MCP JSON-RPC wire format strictly requires camelCase keys (protocolVersion, serverInfo, isError, mimeType, inputSchema, etc.).
    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = null,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly SemaphoreSlim _execGate = new(1);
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
    private readonly Func<string, JsonElement, string, RiskAssessment>? _classifyToolRisk;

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
        Func<string, RiskAssessment>? classifyRisk = null,
        Func<string, JsonElement, string, RiskAssessment>? classifyToolRisk = null)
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
        _classifyToolRisk = classifyToolRisk;
    }

    public static bool IsMutatingTool(string toolName) =>
        toolName is "click_ref" or "type_text" or "press_key" or "scroll" or "undo_last";

    public static string NegotiateProtocolVersion(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            string trimmed = requested.Trim();
            foreach (string version in SupportedProtocolVersions)
                if (string.Equals(version, trimmed, StringComparison.Ordinal))
                    return version;
        }
        return "2025-06-18";
    }

    public static bool ToolRequiresHumanConfirm(string toolName, JsonElement args, RiskAssessment risk)
    {
        if (risk.Tier == RiskTier.Blocked) return true;
        if (risk.Tier == RiskTier.ConfirmRequired) return true;
        if (toolName == "press_key")
        {
            string normalized = NormalizeChord(GetStr(args, "keys") ?? "");
            if (IsHighRiskKeyChord(normalized))
                return true;
        }
        return false;
    }

    private static string NormalizeChord(string raw) =>
        string.Join("+", raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.ToLowerInvariant()));

    private static bool IsHighRiskKeyChord(string normalized)
    {
        if (string.IsNullOrEmpty(normalized)) return false;
        string[] parts = normalized.Split('+', StringSplitOptions.RemoveEmptyEntries);
        bool hasCtrl = parts.Contains("ctrl") || parts.Contains("control");
        bool hasAlt = parts.Contains("alt");
        bool hasShift = parts.Contains("shift");
        bool hasWin = parts.Contains("win") || parts.Contains("meta") || parts.Contains("super");
        bool hasDelete = parts.Contains("del") || parts.Contains("delete");
        bool hasEnter = parts.Contains("enter") || parts.Contains("return");
        if (hasDelete) return true;
        if (hasAlt && parts.Contains("f4")) return true;
        if (hasWin && parts.Any(p => p is "r" or "x" or "l")) return true;
        if (hasCtrl && hasEnter) return true;
        if (hasCtrl && hasShift && parts.Contains("esc")) return true;
        if (hasCtrl && hasAlt && hasDelete) return true;
        if (hasShift && hasDelete) return true;
        return false;
    }

    public void Map(IEndpointRouteBuilder app, Func<string>? getBaseAddress = null)
    {
        app.MapPost(RoutePath, HandleJsonRpcAsync);
        app.MapGet(RoutePath, (HttpContext context) =>
        {
            // Per MCP Streamable HTTP spec, stateless servers without standalone SSE return 405 for SSE GET probes.
            string accept = context.Request.Headers.Accept.ToString();
            if (accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) &&
                !accept.Contains("application/json", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Headers.Allow = "POST, GET, OPTIONS";
                return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
            }
            string baseUrl = getBaseAddress?.Invoke() ?? LocalServer.Address;
            return Results.Ok(new
            {
                server = "nothing-computer-use",
                endpoint = baseUrl.TrimEnd('/') + RoutePath,
                transport = "streamable-http-stateless",
                protocolVersions = SupportedProtocolVersions,
                posture = _getPosture().ToString(),
            });
        });
        app.MapDelete(RoutePath, (HttpContext context) =>
        {
            context.Response.Headers.Allow = "POST, GET, OPTIONS";
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        });
    }

    private async Task HandleJsonRpcAsync(HttpContext context)
    {
        if (!context.Request.HasJsonContentType())
        {
            context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            await WriteJsonRpcAsync(context, new
            {
                jsonrpc = "2.0",
                id = (object?)null,
                error = new { code = -32600, message = "Content-Type must be application/json." },
            }).ConfigureAwait(false);
            return;
        }

        string? reqProto = context.Request.Headers["MCP-Protocol-Version"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(reqProto) && SupportedProtocolVersions.Contains(reqProto.Trim(), StringComparer.Ordinal))
            context.Response.Headers["MCP-Protocol-Version"] = reqProto.Trim();

        JsonDocument doc;
        try
        {
            doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteJsonRpcAsync(context, new
            {
                jsonrpc = "2.0",
                id = (object?)null,
                error = new { code = -32700, message = "Parse error: invalid JSON payload." },
            }).ConfigureAwait(false);
            return;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonRpcAsync(context, new
                {
                    jsonrpc = "2.0",
                    id = (object?)null,
                    error = new { code = -32600, message = "Invalid Request: expected a JSON-RPC 2.0 object." },
                }).ConfigureAwait(false);
                return;
            }

            bool hasId = root.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind != JsonValueKind.Undefined;
            JsonElement id = hasId ? idEl.Clone() : default;
            string? method = GetStr(root, "method");
            if (string.IsNullOrEmpty(method))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await WriteJsonRpcAsync(context, new
                {
                    jsonrpc = "2.0",
                    id = IdOrNull(id),
                    error = new { code = -32600, message = "Invalid Request: missing string 'method'." },
                }).ConfigureAwait(false);
                return;
            }

            // Per JSON-RPC 2.0 & MCP Streamable HTTP: notifications carry no id and receive 202 Accepted with empty body.
            if (!hasId || idEl.ValueKind == JsonValueKind.Null && method.StartsWith("notifications/", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status202Accepted;
                return;
            }

            JsonElement @params = root.TryGetProperty("params", out JsonElement pEl) ? pEl : default;
            object response;
            switch (method)
            {
                case "initialize":
                {
                    string negotiated = NegotiateProtocolVersion(GetStr(@params, "protocolVersion"));
                    context.Response.Headers["MCP-Protocol-Version"] = negotiated;
                    response = new
                    {
                        jsonrpc = "2.0",
                        id = IdOrNull(id),
                        result = new
                        {
                            protocolVersion = negotiated,
                            serverInfo = new
                            {
                                name = "nothing-computer-use",
                                title = "Nothing Computer Use",
                                version = typeof(ComputerUseMcpServer).Assembly.GetName().Version?.ToString(3) ?? "2.7.0",
                            },
                            capabilities = new { tools = new { listChanged = false } },
                            instructions = "Observe, annotate, and safely control Windows apps through Nothing. High-risk/destructive actions require local human confirmation in the Nothing HUD. Honors Tutor (Read-Only) and Dry Run modes.",
                        },
                    };
                    break;
                }
                case "ping":
                    response = new { jsonrpc = "2.0", id = IdOrNull(id), result = new { } };
                    break;
                case "tools/list":
                    response = new { jsonrpc = "2.0", id = IdOrNull(id), result = new { tools = BuildToolDefinitions() } };
                    break;
                case "tools/call":
                {
                    if (@params.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(GetStr(@params, "name")))
                    {
                        response = new
                        {
                            jsonrpc = "2.0",
                            id = IdOrNull(id),
                            error = new { code = -32602, message = "Invalid params: tools/call requires a non-empty 'name'." },
                        };
                        break;
                    }
                    response = new
                    {
                        jsonrpc = "2.0",
                        id = IdOrNull(id),
                        result = await DispatchToolCallAsync(@params, context.RequestAborted).ConfigureAwait(false),
                    };
                    break;
                }
                default:
                    response = new
                    {
                        jsonrpc = "2.0",
                        id = IdOrNull(id),
                        error = new { code = -32601, message = $"Unknown MCP method: {method}" },
                    };
                    break;
            }

            await WriteJsonRpcAsync(context, response).ConfigureAwait(false);
        }
    }

    private static Task WriteJsonRpcAsync(HttpContext context, object payload)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        return JsonSerializer.SerializeAsync(context.Response.Body, payload, JsonOpts, context.RequestAborted);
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

        if (name == "wait")
        {
            int ms = Math.Clamp(GetInt(args, "ms") ?? 500, 50, 10_000);
            try
            {
                await Task.Delay(ms, cancellation).ConfigureAwait(false);
                return TextResult($"Waited {ms} ms.", isError: false);
            }
            catch (OperationCanceledException)
            {
                return TextResult("Tool call canceled.", isError: true);
            }
        }

        await _execGate.WaitAsync(cancellation).ConfigureAwait(false);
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
                    return TextResult(PrivacyRedactor.RedactSecrets(res.Message), !res.Succeeded);
                }

                case "click_ref":
                {
                    string refId = GetStr(args, "ref") ?? "";
                    if (string.IsNullOrWhiteSpace(refId))
                        return TextResult("click_ref requires 'ref'.", isError: true);
                    string button = (GetStr(args, "button") ?? "left").ToLowerInvariant();
                    if (button is not ("left" or "right" or "middle"))
                        return TextResult("button must be 'left', 'right', or 'middle'.", isError: true);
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
                    if (text.Length > 32_000)
                        return TextResult("type_text payload exceeds 32,000 characters.", isError: true);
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
                    return TextResult(PrivacyRedactor.RedactSecrets(res.Message), !res.Succeeded);
                }

                case "scroll":
                {
                    string? refId = GetStr(args, "ref");
                    string dir = (GetStr(args, "direction") ?? "down").ToLowerInvariant();
                    if (dir is not ("up" or "down" or "left" or "right"))
                        return TextResult("direction must be 'up', 'down', 'left', or 'right'.", isError: true);
                    int amount = Math.Clamp(GetInt(args, "amount") ?? 4, 1, 20);
                    string preview = $"MCP scroll({refId ?? "focused"}, {dir}, {amount})";
                    if (!await EnsureHumanApprovalIfNeededAsync(name, args, preview, cancellation).ConfigureAwait(false))
                        return TextResult("Denied by local user or blocked by SafetyGuard.", isError: true);
                    ToolExecutionResult res = await _scroll(refId, dir, amount, cancellation).ConfigureAwait(false);
                    return TextResult(PrivacyRedactor.RedactSecrets(res.Message), !res.Succeeded);
                }

                case "undo_last":
                {
                    string preview = "MCP undo_last()";
                    if (!await EnsureHumanApprovalIfNeededAsync(name, args, preview, cancellation).ConfigureAwait(false))
                        return TextResult("Denied by local user.", isError: true);
                    ToolExecutionResult res = await _undoLast(cancellation).ConfigureAwait(false);
                    return TextResult(PrivacyRedactor.RedactSecrets(res.Message), !res.Succeeded);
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
        finally
        {
            _execGate.Release();
        }
    }

    private async Task<bool> EnsureHumanApprovalIfNeededAsync(string toolName, JsonElement args, string preview, CancellationToken cancellation)
    {
        RiskAssessment risk = _classifyToolRisk is not null
            ? _classifyToolRisk(toolName, args, preview)
            : _classifyRisk(preview);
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
        Def("list_apps", "List Apps", "List visible top-level Windows apps (redacted titles, process names, hwnd, bounds).", Obj(new()), readOnly: true, idempotent: true),
        Def("get_app_state", "Get App State", "Get a redacted progressive UIA3/CDP snapshot of the active or named app.", Obj(new { app = Str("Optional window title or process name."), max_chars = Int("Max chars (400-8000).", 400, 8000) }), readOnly: true, idempotent: true),
        Def("capture_screen", "Capture Screen", "Capture a blackout-filtered PNG screenshot (sensitive windows masked solid black).", Obj(new { app = Str("Optional window title or process name.") }), readOnly: true, idempotent: true),
        Def("annotate", "Annotate Screen", "Draw a click-through guide overlay (highlight_rect, highlight_circle, point_at, note, clear).", Obj(new { kind = Choice("Overlay kind.", ["highlight_rect", "highlight_circle", "point_at", "note", "clear"]), @ref = Str("Target element ref."), text = Str("Callout text."), color = Str("Optional hex color.") }), readOnly: false, idempotent: true),
        Def("click_ref", "Click Element", "Click an element ref from get_app_state. High-risk controls pause for human confirmation.", Obj(new { @ref = Str("Element ref ID."), button = Choice("Mouse button.", ["left", "right", "middle"]), double_click = Bool("Double click.") }, "ref"), readOnly: false, destructive: true),
        Def("type_text", "Type Text", "Type text into a ref or focused control. Sensitive fields and external MCP typing pause for human confirmation.", Obj(new { @ref = Str("Optional element ref ID."), text = Str("Text to type."), clear_first = Bool("Clear existing text."), press_enter = Bool("Press Enter after typing.") }, "text"), readOnly: false, destructive: true),
        Def("press_key", "Press Key", "Send a hotkey or key press (e.g. ctrl+s, enter). Destructive or submit combos require human confirmation.", Obj(new { keys = Str("Key or chord.") }, "keys"), readOnly: false, destructive: true),
        Def("scroll", "Scroll View", "Scroll a window or element ref.", Obj(new { @ref = Str("Optional element ref ID."), direction = Choice("Scroll direction.", ["up", "down", "left", "right"]), amount = Int("Ticks (1-20).", 1, 20) }), readOnly: false, idempotent: false),
        Def("wait", "Wait", "Pause briefly for UI settling (50-10000 ms).", Obj(new { ms = Int("Milliseconds.", 50, 10_000) }), readOnly: true, idempotent: true),
        Def("undo_last", "Undo Last Run", "Undo the last recorded reversible Computer Use run (requires human confirmation).", Obj(new()), readOnly: false, destructive: true),
    ];

    private static object Def(string name, string title, string desc, object schema, bool readOnly, bool destructive = false, bool idempotent = false) => new
    {
        name,
        title,
        description = desc,
        inputSchema = schema,
        annotations = new { readOnlyHint = readOnly, destructiveHint = destructive, idempotentHint = idempotent, openWorldHint = false },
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
    private static object Choice(string description, string[] values) => new { type = "string", description, @enum = values };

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

    public static string BuildClientConfigSnippet(string client, string bearerKey, string? endpoint = null)
    {
        string url = string.IsNullOrWhiteSpace(endpoint) ? EndpointAddress : endpoint.TrimEnd('/');
        string safeKey = string.IsNullOrWhiteSpace(bearerKey) ? "<YOUR_CU_MCP_KEY>" : bearerKey;
        return client.Trim().ToLowerInvariant() switch
        {
            "codex" => $$"""
                [mcp_servers.nothing_cu]
                url = "{{url}}"
                http_headers = { Authorization = "Bearer {{safeKey}}" }
                """,
            "opencode" => $$"""
                {
                  "mcp": {
                    "nothing-cu": {
                      "type": "remote",
                      "url": "{{url}}",
                      "headers": { "Authorization": "Bearer {{safeKey}}" }
                    }
                  }
                }
                """,
            "gemini" or "gemini-cli" => $$"""
                {
                  "mcpServers": {
                    "nothing-cu": {
                      "httpUrl": "{{url}}",
                      "headers": { "Authorization": "Bearer {{safeKey}}" }
                    }
                  }
                }
                """,
            "cursor" => $$"""
                {
                  "mcpServers": {
                    "nothing-cu": {
                      "url": "{{url}}",
                      "headers": { "Authorization": "Bearer {{safeKey}}" }
                    }
                  }
                }
                """,
            _ => $"claude mcp add --transport http nothing-cu {url} --header \"Authorization: Bearer {safeKey}\"",
        };
    }
}
#endif
