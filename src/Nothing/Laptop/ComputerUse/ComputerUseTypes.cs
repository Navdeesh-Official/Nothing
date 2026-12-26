using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nothing.ComputerUse;

internal enum MouseSpeed { Instant, Fast, Smooth, Slow }

internal enum ModelSpeed { Fastest, Balanced, Smart }

/// <summary>
/// First-class execution posture governing whether Computer Use only teaches, previews, or acts.
/// </summary>
internal enum ExecutionPosture
{
    /// <summary>Full guarded execution (default existing behavior).</summary>
    Drive,
    /// <summary>Plans and previews every action on-screen without injecting clicks or keystrokes.</summary>
    DryRun,
    /// <summary>Observes and draws click-through guides/callouts; hard-blocks actuator mutations.</summary>
    Tutor,
}

/// <summary>
/// Controls confirmation prompts for local Computer Use actions.
/// External MCP clients always enforce a separate human-only confirmation gate.
/// </summary>
internal enum SecurityLevel
{
    /// <summary>AI/deterministic safety guard decides when to ask (default).</summary>
    Smart,
    /// <summary>Asks for confirmation before every mutating action.</summary>
    Asking,
    /// <summary>Full access with no confirmation prompts or guardrails in local Computer Use.</summary>
    Turbo,
}

internal enum HudState
{
    Hidden,
    Ready,
    Listening,
    Thinking,
    Acting,
    Speaking,
    Guiding,
    WaitingForReply,
    PausedByUser,
    PausedApproval,
    Interrupted,
    Done,
    Error,
}

internal enum LabelStyle { Auto, Pill, Plain, Card, ConfirmBadge, Banner, Badge }

internal sealed record CalloutEntry(
    string Text,
    string? TargetRef,
    ScreenRect TargetBounds,
    ScreenRect LabelBounds);

internal sealed record LiveLabelState(
    string Id,
    string Kind, // "label" | "checklist" | "callout" | "confirm" | "scoreboard" | "timer" | "clock"
    LabelStyle Style,
    string Text,
    string Anchor = "center",
    string? TargetRef = null,
    ScreenRect Bounds = default,
    string? ColorHex = null,
    string? BackdropMode = null, // null/"auto" | "dark" | "light" | "none" | "glass"
    bool ResolvedDarkBackdrop = true,
    double Scale = 1.0,
    bool IsStreaming = false,
    bool WaitForReply = false,
    bool Pinned = false,
    DateTimeOffset? ExpiresAtUtc = null,
    string[]? Items = null,
    int[]? CheckedIndices = null,
    CalloutEntry[]? Callouts = null,
    long ScaleFlashStartTicks = 0,
    long FadeStartTicks = 0,
    long LastCheckAnimTicks = 0,
    int LastCheckedItem = -1,
    double Opacity = 1.0,
    string? BackgroundHex = null,
    double? FontPt = null,
    bool Bold = true,
    string? ScoreAName = null,
    int ScoreA = 0,
    string? ScoreBName = null,
    int ScoreB = 0,
    int Round = 0,
    DateTimeOffset? TimerEndUtc = null,
    bool TimerRunning = false,
    int TimerRemainingSec = 0,
    string? StatusText = null,
    bool IsSingleCounter = false,
    bool AllowRoundControls = false,
    bool IsPaused = false,
    bool IsDetailed = false,
    string? TaskTopic = null,
    nint SourceHwnd = 0,
    string? SourceProcess = null);

internal enum ElementSource { Uia, Cdp, Ocr, VisionSoM }

internal enum ApprovalDecision { Deny, AllowOnce, AllowForAppThisTask }

internal enum AnnotationKind { PointAt, HighlightRect, HighlightCircle, Arrow, Note, NumberedPath, RectOutline, Freehand, Checkmark, Cross, CurvedArrow, Underline, Line, Bracket, Star, Text }

internal sealed record ComputerUseCombo(
    string Id,
    string Name,
    string? PrimaryModelKey = null,   // null/"auto" = Automatic, "chat" = Follow chat, "local:<slot>" or "provider:<id>"
    string? FallbackModelKey = null,  // null/"auto" = Automatic, "off" = None, "local:<slot>" or "provider:<id>"
    bool UseVocaelaHelper = true)
{
    public const string AutoKey = "auto";
    public const string FollowChatKey = "chat";
    public const string OffKey = "off";

    public static string KeyFor(ModelSlot model) =>
        model.IsRemote && model.RemoteProvider is { } rp
            ? $"provider:{rp.Id}"
            : $"local:{model.Slot}";

    public static ModelSlot? ResolveSlot(ModelSlot[] all, string? key)
    {
        if (string.IsNullOrWhiteSpace(key) ||
            key.Equals(AutoKey, StringComparison.OrdinalIgnoreCase) ||
            key.Equals(FollowChatKey, StringComparison.OrdinalIgnoreCase) ||
            key.Equals(OffKey, StringComparison.OrdinalIgnoreCase))
            return null;

        if (key.StartsWith("provider:", StringComparison.OrdinalIgnoreCase))
        {
            string id = key["provider:".Length..];
            return all.FirstOrDefault(m => m.IsAvailable && m.IsRemote &&
                string.Equals(m.RemoteProvider?.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        if (key.StartsWith("local:", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(key["local:".Length..], out int slot))
        {
            return all.FirstOrDefault(m => m.IsAvailable && !m.IsRemote && m.Slot == slot);
        }

        return null;
    }

    public static string DescribeKey(ModelSlot[] all, string? key, bool isFallback = false)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Equals(AutoKey, StringComparison.OrdinalIgnoreCase))
            return isFallback ? "Auto fallback" : "Auto (Cloud / Local)";
        if (key.Equals(OffKey, StringComparison.OrdinalIgnoreCase))
            return "No fallback";
        if (key.Equals(FollowChatKey, StringComparison.OrdinalIgnoreCase))
            return "Chat model";
        ModelSlot? match = ResolveSlot(all, key);
        if (match is not null)
            return match.IsRemote ? $"{match.DisplayName} ({match.RemoteProvider!.Name})" : match.DisplayName;
        return key.StartsWith("provider:", StringComparison.OrdinalIgnoreCase) ? "Removed provider" : "Unavailable model";
    }
}

internal sealed record ComputerUseSettings(
    MouseSpeed MouseSpeed = MouseSpeed.Fast,
    bool Tier2SafetyCheck = false,
    bool AutoOcrFallback = true,
    bool PreferCdp = true,
    int MaxSteps = 0, // 0 = unlimited until done or interrupted
    string WhisperModel = "parakeet",
    bool KeepWindowOnTop = true,
    bool FullAccess = false,
    int? PreferredModelSlot = null, // null = auto (Cloud subscription or best local model); -1 = follow chat model; 0..9 / 100+ = pinned slot
    bool EnableVocaelaSidecar = true,
    int? VisionQaModelSlot = null, // null = smallest local vision model; -1 = disabled; 0..9 / 100+ = pinned
    string? AudioDeviceName = null, // null = system default recording device
    ModelSpeed ModelSpeed = ModelSpeed.Balanced,
    string CustomInstructions = "",
    bool ContinuousVoice = false,
    bool EnableWebcamVision = true,
    bool HideCapsuleFromCapture = true,
    bool EnableVoiceReply = false,
    int? EscalationModelSlot = null, // null = auto (remote -> InferSSD -> largest 4B); -1 = disabled; 0..9 / 100+ = pinned
    bool AutoEscalation = true,
    string? ActiveComboId = null,
    ComputerUseCombo[]? Combos = null,
    string? LiveCallVoice = "en-US-AriaNeural",
    bool LiveCallBargeIn = true,
    bool ShowLiveText = true,
    string ExecutionMode = "cloud", // "cloud" (ChatGPT subscription or configured cloud model) | "local" (best auto-selected on-device model)
    string LocalProfile = "smart", // "smart" (Qwen3.5-4B vision) | "fast" (Qwen3.8-4B + Vocaela-500M sidecar)
    bool AutoChromeCdp = false,
    string VoiceLanguage = "en",
    string? PreferredLabelAnchor = null,
    string? CloudModel = null,
    ThinkingLevel CloudThinkingLevel = ThinkingLevel.Off,
    bool GuidedOnly = false,
    ExecutionPosture Posture = ExecutionPosture.Drive,
    bool BlackoutSensitiveWindows = true,
    bool BackgroundMode = false,
    bool RealtimeVoiceEnabled = false,
    string RealtimeProvider = "gemini",
    string? RealtimeModel = null,
    SecurityLevel? SecurityLevel = null)
{
    public const string CloudMode = "cloud";
    public const string LocalMode = "local";
    public const string LocalSmartProfile = "smart";
    public const string LocalFastProfile = "fast";
    public const int FollowChatModelSentinel = -1;
    public const int DisabledSentinel = -1;
    public static ComputerUseSettings Default { get; } = new();

    public bool IsLocalMode => string.Equals(ExecutionMode, LocalMode, StringComparison.OrdinalIgnoreCase);
    public bool IsLocalFastProfile => string.Equals(LocalProfile, LocalFastProfile, StringComparison.OrdinalIgnoreCase);
    public SecurityLevel EffectiveSecurityLevel =>
        SecurityLevel ?? (FullAccess ? ComputerUse.SecurityLevel.Turbo : ComputerUse.SecurityLevel.Smart);

    public string EffectivePreferredLabelAnchor =>
        string.IsNullOrWhiteSpace(PreferredLabelAnchor) ? "center" : PreferredLabelAnchor.Trim();

    public ComputerUseCombo? GetActiveCombo() =>
        string.IsNullOrWhiteSpace(ActiveComboId) || Combos is null
            ? null
            : Combos.FirstOrDefault(c => string.Equals(c.Id, ActiveComboId, StringComparison.OrdinalIgnoreCase));

    public static string? KeyFromLegacySlot(ModelSlot[] all, int? slot, bool isFallback = false)
    {
        if (slot is null) return ComputerUseCombo.AutoKey;
        if (isFallback && slot == DisabledSentinel) return ComputerUseCombo.OffKey;
        if (!isFallback && slot == FollowChatModelSentinel) return ComputerUseCombo.FollowChatKey;
        ModelSlot? match = all.FirstOrDefault(m => m.Slot == slot);
        return match is not null ? ComputerUseCombo.KeyFor(match) : ComputerUseCombo.AutoKey;
    }
}

internal readonly record struct ScreenRect(int X, int Y, int Width, int Height)
{
    public static ScreenRect Empty { get; } = new(0, 0, 0, 0);
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public int CenterX => X + Width / 2;
    public int CenterY => Y + Height / 2;
    public long Area => Math.Max(0, Width) * (long)Math.Max(0, Height);
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public bool Contains(int x, int y) => x >= X && x < Right && y >= Y && y < Bottom;
    public bool Intersects(ScreenRect other) =>
        !IsEmpty && !other.IsEmpty && X < other.Right && Right > other.X && Y < other.Bottom && Bottom > other.Y;
    public string ToCompactString() => $"[{X},{Y},{Width},{Height}]";
}

internal sealed record SemanticElement(
    string RefId,
    ElementSource Source,
    string Role,
    string Name,
    string? Value,
    ScreenRect Bounds,
    nint Hwnd,
    string? RuntimeKey,
    int Depth,
    bool HasChildren,
    bool IsExpanded,
    bool IsEnabled,
    bool IsFocused,
    bool? IsChecked,
    bool IsPassword,
    bool IsRedacted,
    bool IsInteractive,
    string[] Patterns,
    string? AutomationId = null,
    string? ClassName = null,
    string? ParentRefId = null,
    int? CdpBackendNodeId = null,
    string? CdpUrl = null,
    bool? IsSelected = null,
    bool IsReadOnly = false,
    string? Landmark = null,
    string Zone = "MAIN PANE",
    string? ContextLabel = null)
{
    [JsonIgnore]
    internal IUIAutomationElement? Uia3Handle { get; init; }

    public string ShortRoleLabel() => Role switch
    {
        "edit" => "Input",
        "button" => "Button",
        "splitbutton" => "Button",
        "tabitem" => "Tab",
        "listitem" => "Row",
        "treeitem" => "TreeItem",
        "dataitem" => "Row",
        "checkbox" => "Checkbox",
        "radiobutton" => "Radio",
        "combobox" => "Dropdown",
        "hyperlink" => "Link",
        "menuitem" => "Menu",
        "slider" => "Slider",
        "spinner" => "Spinner",
        "document" => "Doc",
        "ocr_text" => "Text",
        "text" => "Text",
        "textbox" => "Input",
        "searchbox" => "Search",
        "link" => "Link",
        "switch" => "Toggle",
        "tab" => "Tab",
        "option" => "Option",
        _ => Role.Length > 0 ? char.ToUpperInvariant(Role[0]) + Role[1..] : "Item",
    };

    public string FormatCompactLine()
    {
        var states = new List<string>(4);
        if (!IsEnabled) states.Add("disabled");
        if (IsSelected == true) states.Add("selected");
        if (IsFocused) states.Add("focused");
        if (IsChecked == true) states.Add("checked");
        else if (IsChecked == false && Role is "checkbox" or "radiobutton" or "switch") states.Add("unchecked");
        if (IsPassword || IsRedacted) states.Add("redacted");
        if (Role is "edit" or "textbox" or "searchbox" && string.IsNullOrEmpty(Value) && !IsPassword) states.Add("empty");

        string label = string.IsNullOrWhiteSpace(Name) ? "" : $" \"{Truncate(Name, 48)}\"";
        string val = !string.IsNullOrWhiteSpace(Value) && !string.Equals(Value.Trim(), Name?.Trim(), StringComparison.OrdinalIgnoreCase)
            ? $" = \"{Truncate(Value, 42)}\"" : "";
        string ctx = !string.IsNullOrWhiteSpace(ContextLabel) ? $" (in: \"{Truncate(ContextLabel, 38)}\")" : "";
        string st = states.Count > 0 ? $" ({string.Join(", ", states)})" : "";
        return $"[{RefId}] {ShortRoleLabel()}{label}{ctx}{val}{st}";
    }

    public string FormatLine() => FormatCompactLine();

    private static string Truncate(string text, int max)
    {
        string flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length <= max ? flat : flat[..(max - 1)] + "…";
    }
}

internal sealed record SemanticSnapshot(
    string WindowTitle,
    string ProcessName,
    nint Hwnd,
    ScreenRect WindowBounds,
    double DpiScale,
    DateTimeOffset TimestampUtc,
    SemanticElement[] Elements,
    bool IsSparseTree,
    bool OcrTriggered,
    bool CdpAttached,
    string? CdpUrl,
    string FormattedSkeleton,
    int TotalScannedNodes,
    int SkeletonNodeCount,
    int TokenEstimate,
    string[] Warnings,
    double SnapshotMs = 0)
{
    public double ReductionRatio => TotalScannedNodes <= 0 ? 0
        : Math.Clamp(1d - (double)SkeletonNodeCount / TotalScannedNodes, 0d, 1d);
}

internal sealed record StateDelta(
    bool WindowChanged,
    string? NewWindowTitle,
    string? FocusedRef,
    SemanticElement[] Added,
    string[] RemovedRefs,
    SemanticElement[] Changed,
    bool HasChanges,
    string FormattedDelta,
    SemanticSnapshot? Snapshot = null);

internal sealed record RiskAssessment(
    RiskTier Tier,
    string Category,
    string Reason,
    string Preview,
    bool RequiresTier2 = false)
{
    public bool NeedsApproval(bool fullAccess) =>
        Tier == RiskTier.ConfirmRequired && (!fullAccess || SafetyGuard.IsScopeApprovalForbidden(Category));

    public bool NeedsApproval(SecurityLevel securityLevel, bool isMutating = true) => securityLevel switch
    {
        SecurityLevel.Turbo => false,
        SecurityLevel.Asking => isMutating || Tier is RiskTier.ConfirmRequired or RiskTier.Blocked,
        _ => Tier == RiskTier.ConfirmRequired,
    };

    public static RiskAssessment Safe(string preview) => new(RiskTier.Safe, "safe", "Low-risk action", preview, false);
}

internal sealed record AnnotationItem(
    string Id,
    AnnotationKind Kind,
    ScreenRect Bounds,
    string? Text = null,
    string? TargetRef = null,
    string? FromRef = null,
    int? FromX = null,
    int? FromY = null,
    int? ToX = null,
    int? ToY = null,
    string? BgColor = null,
    string? TextColor = null,
    string? AccentColor = null,
    bool AdvanceOnClick = false,
    int? StepNumber = null,
    (int X, int Y, string? Label)[]? PathPoints = null,
    nint AnchorHwnd = 0,
    double StrokeWidth = 3.0,
    long CreatedTicks = 0,
    bool Filled = false,
    double AutoFadeMs = 0);

internal sealed record CursorTargetContext(
    int PointX,
    int PointY,
    nint TargetHwnd,
    SemanticElement? Element,
    string? ParentRole,
    string? ParentName,
    ScreenRect ParentBounds,
    bool IsSparseOrOwnerDrawn,
    ScreenRect CropBounds = default,
    byte[]? CropPngBytes = null)
{
    public string FormatPromptLine()
    {
        if (Element is null)
        {
            string cropTag = !CropBounds.IsEmpty ? $", crop={CropBounds.Width}x{CropBounds.Height}" : "";
            return $"[CURSOR TARGET: sparse/owner-drawn @ ({PointX},{PointY}){cropTag}]";
        }
        string namePart = string.IsNullOrWhiteSpace(Element.Name) ? "" : $" \"{Truncate(Element.Name, 40)}\"";
        string parentPart = !string.IsNullOrWhiteSpace(ParentRole)
            ? $" in {ParentRole}{(!string.IsNullOrWhiteSpace(ParentName) ? $" \"{Truncate(ParentName, 32)}\"" : "")}"
            : "";
        string sparsePart = IsSparseOrOwnerDrawn
            ? $" (sparse{(!CropBounds.IsEmpty ? $", crop={CropBounds.Width}x{CropBounds.Height}" : "")})"
            : "";
        return $"[CURSOR TARGET: {Element.Role}{namePart}{parentPart} @ ({PointX},{PointY}) {Element.Bounds.ToCompactString()}{sparsePart}]";
    }

    private static string Truncate(string s, int max)
    {
        string flat = s.ReplaceLineEndings(" ").Trim();
        return flat.Length <= max ? flat : flat[..(max - 1)] + "…";
    }
}

internal sealed record InferenceTimings(
    int CacheTokens,
    int PromptTokens,
    double PromptMs,
    int PredictedTokens,
    double PredictedMs,
    double TokensPerSec,
    double TotalMs)
{
    public double CacheHitRate => (CacheTokens + PromptTokens) > 0
        ? CacheTokens * 100.0 / (CacheTokens + PromptTokens) : 0;
}

internal sealed record ComputerUseAction(
    string Action,
    string? Ref = null,
    int? X = null,
    int? Y = null,
    string? Button = null,
    bool DoubleClick = false,
    string? Text = null,
    bool ClearFirst = true,
    bool PressEnter = false,
    string? Keys = null,
    string? Direction = null,
    int? Amount = null,
    int? EndX = null,
    int? EndY = null,
    string? BrowserOp = null,
    string? Url = null,
    string? Selector = null,
    string? OsTool = null,
    string? Arg = null,
    string? Arg2 = null,
    string? AnnotationKind = null,
    string? ToRef = null,
    string? Color = null,
    string? BgColor = null,
    string? TextColor = null,
    string? Reason = null,
    string? Summary = null,
    string? Query = null,
    int? Nx = null,
    int? Ny = null,
    string? Target = null,
    string? Zone = null,
    string? Op = null,
    string? LabelId = null,
    string? Style = null,
    string? Anchor = null,
    string? ColorHex = null,
    double? Scale = null,
    bool WaitForReply = false,
    double? TtlSec = null,
    string[]? Items = null,
    int[]? CheckIndices = null,
    (string Text, string TargetId)[]? CalloutItems = null,
    bool CaptureWithOverlays = false,
    string? BackgroundHex = null,
    double? FontPt = null,
    bool? Pinned = null,
    string? WidgetKind = null,
    int? Delta = null,
    int? DurationSec = null,
    double? NormX = null,
    double? NormY = null,
    double? ToNormX = null,
    double? ToNormY = null,
    (double X, double Y)[]? StrokePoints = null)
{
    public string CompactSummary() => Action switch
    {
        "interact" => $"interact({Ref},{Op ?? "click"}{(Text is not null ? $",\"{Short(Text, 24)}\"" : "")}{(PressEnter ? ",submit" : "")})",
        "find_act" => $"find_act(\"{Short(Query ?? Target ?? "", 24)}\"{(Zone is not null ? $",{Zone}" : "")},{Op ?? "click"}{(PressEnter ? ",submit" : "")})",
        "keys" => $"keys({Keys ?? $"\"{Short(Text ?? "", 24)}\""})",
        "app" => $"app({Op ?? "open"},\"{Short(Target ?? Arg ?? "", 24)}\")",
        "web" => $"web({Op ?? BrowserOp},\"{Short(Url ?? Target ?? Query ?? Text ?? "", 28)}\")",
        "see" => $"see({Op ?? "ocr"}{(Zone is not null ? $",{Zone}" : "")}{(CaptureWithOverlays ? ",with_overlays" : "")})",
        "say" => $"say({LabelId ?? "new"},{Style ?? "auto"},\"{Short(Text ?? "", 24)}\"{(WaitForReply ? ",wait" : "")})",
        "checklist" => $"checklist({LabelId ?? "new"},{Items?.Length ?? 0} items,{CheckIndices?.Length ?? 0} done)",
        "callout" => $"callout({CalloutItems?.Length ?? 0} notes)",
        "clear_label" => $"clear_label({LabelId ?? Target ?? "all"})",
        "os" => $"os({Op ?? OsTool},\"{Short(Arg ?? Target ?? "", 28)}\")",
        "click" => $"click({Ref ?? (Nx.HasValue && Ny.HasValue ? $"norm:{Nx},{Ny}" : $"{X},{Y}")})",
        "right_click" => $"right_click({Ref ?? $"{X},{Y}"})",
        "double_click" => $"double_click({Ref ?? $"{X},{Y}"})",
        "visual_click" => $"visual_click({Target ?? Text ?? Query})",
        "drag" => $"drag({Ref ?? $"{X},{Y}"}->{ToRef ?? $"{EndX},{EndY}"})",
        "type" => $"type({Ref ?? "focused"}, {Math.Min(Text?.Length ?? 0, 999)} chars{(PressEnter ? ",enter" : "")})",
        "hotkey" => $"hotkey({Keys})",
        "scroll" => $"scroll({Ref ?? "window"},{Direction ?? "down"},{Amount ?? 4})",
        "guide" or "annotate" => $"guide({Op ?? AnnotationKind ?? "highlight"},{Ref ?? "screen"},\"{Short(Text ?? "", 24)}\")",
        "draw" => $"draw({Op ?? "rect"},{FmtCoords()})",
        "click_at" => $"click_at({Op ?? "click"},{FmtPoint(NormX, NormY)})",
        "drag_at" => $"drag_at({FmtPoint(NormX, NormY)}->{FmtPoint(ToNormX, ToNormY)})",
        "draw_canvas" => $"draw_canvas({Op ?? "clock"},{FmtPoint(NormX, NormY)})",
        "board" => $"board({Op ?? "move"},\"{Short(Target ?? Text ?? Query ?? "", 16)}\")",
        "macro" => $"macro({Op ?? "run"},\"{Short(Target ?? "", 18)}\",{Amount ?? 1})",
        "label_edit" => $"label_edit({LabelId ?? Target ?? "last"})",
        "widget" => $"widget({Op ?? "scoreboard"},\"{Short(Text ?? "", 18)}\")",
        "mcp" => $"mcp({Short(Target ?? Query ?? "", 24)})",
        "ask" or "ask_user" => $"ask({Reason ?? Text})",
        "done" => $"done({Short(Summary ?? Text ?? "", 40)})",
        _ => Action,
    };

    private string FmtCoords() =>
        ToNormX.HasValue && ToNormY.HasValue ? $"{FmtPoint(NormX, NormY)}->{FmtPoint(ToNormX, ToNormY)}" : FmtPoint(NormX, NormY);

    private static string FmtPoint(double? x, double? y) =>
        x.HasValue && y.HasValue ? $"{x.Value:0},{y.Value:0}" : "?,?";

    private static string Short(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
}

internal sealed record AgentStepRecord(
    int StepNumber,
    ComputerUseAction Action,
    bool Succeeded,
    string Observation,
    bool StateChanged,
    DateTimeOffset TimestampUtc,
    double LatencyMs = 0);

internal enum RiskTier { Safe, ConfirmRequired, Blocked, Reversible }

internal sealed record RoutineStep(
    string Action,
    string? TargetRole = null,
    string? TargetName = null,
    string? TargetAutomationId = null,
    string? TargetRefHint = null,
    string? Text = null,
    string? Keys = null,
    string? Direction = null,
    int? Amount = null,
    string? BrowserOp = null,
    string? Url = null,
    string? Selector = null,
    string? OsTool = null,
    string? Arg = null,
    string? Arg2 = null,
    string? ExpectedWindowContains = null,
    string? ExpectedElementName = null,
    ScreenRect? RelativeBounds = null,
    string? CdpSelector = null,
    string[]? Items = null,
    int? DurationSec = null,
    string? Anchor = null,
    int[]? CheckIndices = null);

internal sealed record RoutineDefinition(
    string Name,
    string Description,
    string? TargetProcess,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? LastRunUtc,
    RoutineStep[] Steps,
    string[] VoiceAliases);

internal sealed record ApprovalRequest(
    string Title,
    string Category,
    string Reason,
    string ActionPreview,
    bool Tier2Flagged,
    string? Tier2Detail = null,
    ScreenRect? TargetBounds = null,
    bool CanScopeApprove = true,
    string? AppProcess = null);

internal sealed record HudStatusUpdate(
    HudState State,
    string Headline,
    string? Detail = null,
    string? TargetWindow = null,
    string? GroundingBadge = null,
    int? Step = null,
    int? MaxSteps = null,
    double? LastStepMs = null);

internal sealed record ToolExecutionResult(
    bool Succeeded,
    string Message,
    bool StateMayHaveChanged = true,
    bool UsedHardwareFallback = false,
    string? ExtractedData = null);

internal sealed record CdpTarget(
    string Id,
    string Title,
    string Url,
    string Type,
    string WebSocketDebuggerUrl,
    int Port,
    string BrowserName);

internal static class ComputerUseJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    public static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static string? GetString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() : null;

    public static int? GetInt(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out JsonElement p)) return null;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v)) return v;
        if (p.ValueKind == JsonValueKind.String && int.TryParse(p.GetString()?.Trim().TrimStart('e', 'w', '[', ']').TrimEnd(']'), out int sv)) return sv;
        return null;
    }

    public static bool? GetNullableBool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out JsonElement p)
            ? p.ValueKind == JsonValueKind.True ? true : p.ValueKind == JsonValueKind.False ? false : null
            : null;

    public static bool GetBool(JsonElement obj, string name, bool fallback = false) =>
        GetNullableBool(obj, name) ?? fallback;
}
