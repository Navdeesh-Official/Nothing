using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using WpfApp = System.Windows.Application;

namespace Nothing.ComputerUse;

/// <summary>
/// Manages Skydive-style live on-screen labels & widgets using tight-bounded pooled
/// FloatingLabelWindow instances (zero fullscreen 60 fps repaint lag, native spring enter/exit
/// animations, inline X, drag-to-move, smart reading-time auto-fade TTLs unless pinned,
/// exact 9-grid / element-relative / coordinate placement, rich color/size/pin mutations,
/// scoreboards, timers, clocks, interactive checklists, and Bezier callout leader lines).
/// </summary>
internal sealed partial class LabelOverlayManager
{
    private readonly IOverlayRenderer _overlay;
    private readonly ElementRefTable _refs;
    private readonly ScreenCaptureEngine _capture;
    private readonly Func<ScreenRect> _getHudRect;
    private readonly object _lock = new();
    private readonly Dictionary<string, LiveLabelState> _labels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FloatingLabelWindow> _windows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stack<FloatingLabelWindow> _pool = new();
    private Timer? _expiryTimer;
    private int _nextId = 1;
    private string? _lastCreatedId;
    private string _defaultAnchor = "center";

    public event Action<string, string>? TranscriptEvent; // (role, text)
    public event Action<string>? PreferredAnchorChanged;
    public event Action<string>? WidgetDismissedByUser;
    public event Action<string>? ScoreboardNextRequested;
    public event Action<string>? ScoreboardResetRequested;
    public event Action<string>? ScoreboardPauseToggleRequested;
    public event Action<LiveLabelState>? ScoreboardChanged;
    public event Action<int>? ActiveCountChanged;

    public string DefaultAnchor
    {
        get { lock (_lock) return _defaultAnchor; }
        set
        {
            string norm = string.IsNullOrWhiteSpace(value) ? "center" : LabelLayoutEngine.NormalizeAnchorName(value);
            lock (_lock) _defaultAnchor = norm;
        }
    }

    public int ActiveCount { get { lock (_lock) return _labels.Count; } }
    internal int ActiveWindowCount { get { lock (_lock) return _windows.Count; } }

    public void ApplyCaptureExclusion(bool exclude)
    {
        FloatingLabelWindow.ExcludeFromCapture = exclude;
        FloatingLabelWindow[] wins;
        lock (_lock)
            wins = _windows.Values.Concat(_pool).Distinct().ToArray();
        if (wins.Length == 0) return;
        var disp = TryGetUiDispatcher();
        if (disp is null || disp.HasShutdownStarted || disp.HasShutdownFinished) return;
        disp.BeginInvoke(() =>
        {
            foreach (var w in wins)
                w.ApplyCapturePreference(exclude);
        });
    }

    public LabelOverlayManager(
        IOverlayRenderer overlay,
        ElementRefTable refs,
        ScreenCaptureEngine capture,
        Func<ScreenRect> getHudRect)
    {
        _overlay = overlay;
        _refs = refs;
        _capture = capture;
        _getHudRect = getHudRect;
        _overlay.LabelDismissedByUser += id => Dismiss(id, emitTranscript: false, fromUser: true);
        _overlay.TrackedWindowMoved += (dx, dy) => ApplyWindowDelta(dx, dy);
    }

    private void NotifyActiveCount()
    {
        int count;
        lock (_lock) count = _labels.Count;
        ActiveCountChanged?.Invoke(count);
    }

    public void SetPreferredAnchor(string anchor, bool notify = true)
    {
        string norm = string.IsNullOrWhiteSpace(anchor) ? "center" : LabelLayoutEngine.NormalizeAnchorName(anchor);
        if (norm is "auto" or "hud" or "confirm") norm = "center";
        bool changed;
        lock (_lock)
        {
            changed = !string.Equals(_defaultAnchor, norm, StringComparison.OrdinalIgnoreCase);
            _defaultAnchor = norm;
        }
        if (notify && changed)
            PreferredAnchorChanged?.Invoke(norm);
    }

    private string ResolveAnchorForSay(string? requested, LiveLabelState? existing, bool rememberIfExplicit)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            string trimmed = requested.Trim();
            string low = trimmed.ToLowerInvariant();
            if (low is "auto" or "hud")
            {
                if (existing is not null && !string.IsNullOrWhiteSpace(existing.Anchor) && !existing.Anchor.Equals("hud", StringComparison.OrdinalIgnoreCase))
                    return existing.Anchor;
                return DefaultAnchor;
            }
            if (rememberIfExplicit && LabelLayoutEngine.IsGlobalPreferenceAnchor(trimmed))
                SetPreferredAnchor(trimmed, notify: true);
            return LabelLayoutEngine.IsGlobalPreferenceAnchor(trimmed)
                ? LabelLayoutEngine.NormalizeAnchorName(trimmed)
                : trimmed;
        }
        if (existing is not null && !string.IsNullOrWhiteSpace(existing.Anchor) && !existing.Anchor.Equals("hud", StringComparison.OrdinalIgnoreCase))
            return existing.Anchor;
        return DefaultAnchor;
    }

    private static double GetDpiForTarget(nint targetHwnd)
    {
        if (targetHwnd != 0) return UiaGroundingEngine.GetDpiScale(targetHwnd);
        try
        {
            using var g = System.Drawing.Graphics.FromHwnd(0);
            return Math.Clamp(g.DpiX / 96.0, 1.0, 3.0);
        }
        catch { }
        return 1.25;
    }

    public void ApplyWindowDelta(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        bool changed = false;
        lock (_lock)
        {
            foreach (string key in _labels.Keys.ToArray())
            {
                LiveLabelState cur = _labels[key];
                LiveLabelState next = ApplyWindowDelta(cur, dx, dy);
                if (!ReferenceEquals(cur, next))
                {
                    _labels[key] = next;
                    changed = true;
                }
            }
        }
        if (changed) PushToHosts();
    }

    internal static LiveLabelState ApplyWindowDelta(LiveLabelState label, int dx, int dy)
    {
        if (dx == 0 && dy == 0) return label;
        string a = label.Anchor;
        // Keep HUD-pinned, grid-corner, and explicitly dragged pixel labels stationary when app windows move!
        if (a.Equals("hud", StringComparison.OrdinalIgnoreCase) ||
            a.StartsWith("top", StringComparison.OrdinalIgnoreCase) ||
            a.StartsWith("bottom", StringComparison.OrdinalIgnoreCase) ||
            a.StartsWith("at:", StringComparison.OrdinalIgnoreCase) ||
            a.StartsWith("px:", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("side_left", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("side_right", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("center", StringComparison.OrdinalIgnoreCase))
            return label;

        ScreenRect nextBounds = label.Bounds.IsEmpty
            ? label.Bounds
            : new ScreenRect(label.Bounds.X + dx, label.Bounds.Y + dy, label.Bounds.Width, label.Bounds.Height);
        CalloutEntry[]? nextCallouts = label.Callouts is { Length: > 0 } cs
            ? cs.Select(c => c with
            {
                TargetBounds = c.TargetBounds.IsEmpty ? c.TargetBounds : new ScreenRect(c.TargetBounds.X + dx, c.TargetBounds.Y + dy, c.TargetBounds.Width, c.TargetBounds.Height),
                LabelBounds = c.LabelBounds.IsEmpty ? c.LabelBounds : new ScreenRect(c.LabelBounds.X + dx, c.LabelBounds.Y + dy, c.LabelBounds.Width, c.LabelBounds.Height),
            }).ToArray()
            : label.Callouts;
        return label with { Bounds = nextBounds, Callouts = nextCallouts };
    }

    public LiveLabelState[] Snapshot()
    {
        lock (_lock) return _labels.Values.ToArray();
    }

    public string? LastActiveId
    {
        get { lock (_lock) return _lastCreatedId is not null && _labels.ContainsKey(_lastCreatedId) ? _lastCreatedId : _labels.Keys.LastOrDefault(); }
    }

    public string FormatActiveLabelsSummary()
    {
        LiveLabelState[] active;
        lock (_lock)
            active = _labels.Values.Where(l => l.FadeStartTicks == 0 && l.Kind != "confirm").ToArray();
        if (active.Length == 0) return "";
        var sb = new StringBuilder("ACTIVE LABELS: ");
        for (int i = 0; i < active.Length; i++)
        {
            if (i > 0) sb.Append(" | ");
            LiveLabelState l = active[i];
            if (l.Kind == "checklist")
                sb.Append($"[{l.Id}] checklist \"{Trim(l.Text, 24)}\" ({l.CheckedIndices?.Length ?? 0}/{l.Items?.Length ?? 0} done)");
            else if (l.Kind == "scoreboard")
                sb.Append($"[{l.Id}] scoreboard {l.ScoreAName ?? "You"} {l.ScoreA}-{l.ScoreB} {l.ScoreBName ?? "Nothing"}");
            else if (l.Kind is "timer" or "clock")
                sb.Append($"[{l.Id}] {l.Kind} \"{Trim(l.Text, 20)}\" ({l.Anchor})");
            else if (l.Kind == "callout")
                sb.Append($"[{l.Id}] callout ({l.Callouts?.Length ?? 0} notes)");
            else
            {
                string col = !string.IsNullOrWhiteSpace(l.ColorHex) ? l.ColorHex : (l.ResolvedDarkBackdrop ? "white" : "dark");
                string pin = l.Pinned ? ",pinned" : "";
                sb.Append($"[{l.Id}] {l.Style.ToString().ToLowerInvariant()} \"{Trim(l.Text, 28)}\" ({l.Anchor},{col},{l.Scale:0.0}x{pin})");
            }
        }
        return sb.ToString();
    }

    public LiveLabelState Say(
        string text,
        string? labelId = null,
        string? anchor = null,
        string? style = null,
        string? colorHex = null,
        string? backdropMode = null,
        double? scale = null,
        bool isStreaming = false,
        bool waitForReply = false,
        double? ttlSec = null,
        bool? pinned = null,
        nint targetHwnd = 0,
        bool emitTranscript = true,
        string? backgroundHex = null,
        double? fontPt = null,
        bool? bold = null,
        double? opacity = null,
        bool rememberAnchor = false,
        bool allowDetailed = false,
        string? taskTopic = null,
        string? sourceProcess = null)
    {
        LiveLabelState? existing = null;
        string id;
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(labelId) && _labels.TryGetValue(labelId.Trim(), out existing))
                id = existing.Id;
            else if (!string.IsNullOrWhiteSpace(labelId))
                id = labelId.Trim().ToUpperInvariant();
            else
                id = $"L{_nextId++}";
        }

        string effectiveAnchor = ResolveAnchorForSay(anchor, existing, rememberAnchor);
        string? targetRef = ParseElementTargetRef(effectiveAnchor) ?? existing?.TargetRef;
        ScreenRect? targetBounds = ResolveAnchorTargetBounds(targetRef);

        SemanticElement? focusedEl = _refs.All().FirstOrDefault(e => e.IsFocused && !e.Bounds.IsEmpty);
        double dpi = GetDpiForTarget(targetHwnd);
        double effectiveScale = Math.Clamp(scale ?? existing?.Scale ?? 1.0, 0.5, 6.0);
        double? effectiveFontPt = fontPt ?? existing?.FontPt;
        LabelStyle reqStyle = !string.IsNullOrWhiteSpace(style)
            ? LabelLayoutEngine.ParseStyle(style, "label")
            : existing?.Style ?? LabelStyle.Card;
        string? effectiveColor = colorHex ?? existing?.ColorHex;
        string? effectiveBgHex = backgroundHex ?? existing?.BackgroundHex;
        string? effectiveBackdrop = backdropMode ?? existing?.BackdropMode;
        bool effectiveBold = bold ?? existing?.Bold ?? true;
        double effectiveOpacity = Math.Clamp(opacity ?? existing?.Opacity ?? 1.0, 0.2, 1.0);
        bool effectivePinned = pinned ?? existing?.Pinned ?? false;
        bool effectiveDetailed = allowDetailed || existing?.IsDetailed == true;
        string displayText = isStreaming || waitForReply || effectiveDetailed
            ? text
            : LabelLayoutEngine.CompactLabelText(text, allowDetailed: false, reqStyle == LabelStyle.Auto ? LabelStyle.Plain : reqStyle);
        string? effProc = !string.IsNullOrWhiteSpace(sourceProcess)
            ? sourceProcess
            : targetHwnd != 0 && ElementRefTable.IsWindowAlive(targetHwnd)
                ? UiaGroundingEngine.GetProcessName(targetHwnd)
                : existing?.SourceProcess;
        nint effHwnd = targetHwnd != 0 ? targetHwnd : existing?.SourceHwnd ?? 0;
        string? effTopic = !string.IsNullOrWhiteSpace(taskTopic) ? taskTopic : existing?.TaskTopic;

        (int physW, int physH) = LabelLayoutEngine.MeasureLabelPhysSize(
            displayText, reqStyle == LabelStyle.Auto ? LabelStyle.Plain : reqStyle, effectiveScale, dpi,
            isStreaming || waitForReply, fontPt: effectiveFontPt, isDetailed: effectiveDetailed);

        ScreenRect hudRect = _getHudRect();
        ScreenRect[] others;
        lock (_lock)
            others = _labels.Values.Where(l => l.Id != id && l.FadeStartTicks == 0).Select(l => l.Bounds).ToArray();

        bool movingOrScaling = existing is not null && (
            (anchor is not null && !LabelLayoutEngine.NormalizeAnchorName(anchor).Equals(existing.Anchor, StringComparison.OrdinalIgnoreCase)) ||
            (scale.HasValue && Math.Abs(scale.Value - existing.Scale) > 0.05) ||
            (fontPt.HasValue && Math.Abs(fontPt.Value - (existing.FontPt ?? 0)) > 0.5));

        ScreenRect placed = (existing is not null && anchor is null && !movingOrScaling && !existing.Bounds.IsEmpty)
            ? ReanchorOnResize(existing.Anchor, existing.Bounds, physW, physH, targetHwnd, hudRect, dpi)
            : LabelLayoutEngine.PlaceLabel(
                effectiveAnchor, physW, physH, targetHwnd, hudRect, targetBounds, focusedEl?.Bounds, others, dpi);

        var (resolvedStyle, darkBackdrop) = LabelLayoutEngine.ResolveVisualContrast(
            reqStyle, effectiveBackdrop, _capture, placed, targetHwnd);

        if (resolvedStyle != reqStyle)
        {
            displayText = isStreaming || waitForReply || effectiveDetailed
                ? text
                : LabelLayoutEngine.CompactLabelText(text, allowDetailed: false, resolvedStyle);
            (physW, physH) = LabelLayoutEngine.MeasureLabelPhysSize(
                displayText, resolvedStyle, effectiveScale, dpi, isStreaming || waitForReply, fontPt: effectiveFontPt, isDetailed: effectiveDetailed);
            placed = ReanchorOnResize(effectiveAnchor, placed, physW, physH, targetHwnd, hudRect, dpi);
        }

        // Ephemeral auto-fade by default unless explicitly pinned or awaiting user reply!
        double? effTtl = ttlSec is > 0
            ? Math.Clamp(ttlSec.Value, 1.0, 300.0)
            : (pinned == true ? null
                : (existing?.Pinned == true && pinned is null ? null
                    : LabelLayoutEngine.ComputeDefaultTtlSeconds(displayText, resolvedStyle, "label", isStreaming, waitForReply, effectivePinned)));
        DateTimeOffset? expires = effTtl.HasValue ? DateTimeOffset.UtcNow.AddSeconds(effTtl.Value) : null;

        long flashTicks = movingOrScaling ? Stopwatch.GetTimestamp() : (existing?.ScaleFlashStartTicks ?? 0);
        var state = new LiveLabelState(
            Id: id,
            Kind: "label",
            Style: resolvedStyle,
            Text: displayText,
            Anchor: effectiveAnchor,
            TargetRef: targetRef,
            Bounds: placed,
            ColorHex: effectiveColor,
            BackdropMode: effectiveBackdrop,
            ResolvedDarkBackdrop: darkBackdrop,
            Scale: effectiveScale,
            IsStreaming: isStreaming,
            WaitForReply: waitForReply,
            Pinned: effectivePinned,
            ExpiresAtUtc: expires,
            ScaleFlashStartTicks: flashTicks,
            FadeStartTicks: 0,
            Opacity: effectiveOpacity,
            BackgroundHex: effectiveBgHex,
            FontPt: effectiveFontPt,
            Bold: effectiveBold,
            IsDetailed: effectiveDetailed,
            TaskTopic: effTopic,
            SourceHwnd: effHwnd,
            SourceProcess: effProc);

        bool isNew = existing is null;
        lock (_lock)
        {
            _labels[id] = state;
            _lastCreatedId = id;
        }
        if (targetHwnd != 0 && !LabelLayoutEngine.IsGlobalPreferenceAnchor(effectiveAnchor))
            _overlay.SetTrackedWindow(targetHwnd);
        PushOneToWindow(state, animateEnter: isNew, flashUpdate: movingOrScaling);
        ScheduleNextExpiry();
        if (isNew) NotifyActiveCount();
        if (emitTranscript && !isStreaming && !string.IsNullOrWhiteSpace(displayText))
            TranscriptEvent?.Invoke("assistant", $"[Label {id}] {displayText}");
        return state;
    }

    private static ScreenRect ReanchorOnResize(string anchor, ScreenRect cur, int newW, int newH, nint targetHwnd, ScreenRect hudRect, double dpi)
    {
        string a = anchor.Trim().ToLowerInvariant();
        if (a is "center" or "middle" or "auto")
            return LabelLayoutEngine.PlaceLabel("center", newW, newH, targetHwnd, hudRect, null, null, [], dpi);
        if (a is "top_center" or "bottom_center")
            return cur with { X = cur.CenterX - newW / 2, Width = newW, Height = newH };
        return cur with { Width = newW, Height = newH };
    }

    public void UpdateStreamingText(string labelId, string text, bool done, nint targetHwnd = 0)
    {
        LiveLabelState? updated = null;
        lock (_lock)
        {
            if (!_labels.TryGetValue(labelId, out LiveLabelState? cur)) return;
            double dpi = GetDpiForTarget(targetHwnd);
            (int physW, int physH) = LabelLayoutEngine.MeasureLabelPhysSize(text, cur.Style, cur.Scale, dpi, !done, fontPt: cur.FontPt, isDetailed: cur.IsDetailed);
            ScreenRect nextBounds = ReanchorOnResize(cur.Anchor, cur.Bounds, physW, physH, targetHwnd, _getHudRect(), dpi);
            double? readTtl = LabelLayoutEngine.ComputeDefaultTtlSeconds(text, cur.Style, cur.Kind, isStreaming: false, waitForReply: false, pinned: false);
            DateTimeOffset? nextExp = done && !cur.Pinned && !cur.WaitForReply && readTtl.HasValue
                ? DateTimeOffset.UtcNow.AddSeconds(readTtl.Value)
                : cur.ExpiresAtUtc;
            updated = cur with { Text = text, IsStreaming = !done, Bounds = nextBounds, ExpiresAtUtc = nextExp };
            _labels[labelId] = updated;
        }
        if (updated is not null)
        {
            PushOneToWindow(updated, animateEnter: false, flashUpdate: false);
            ScheduleNextExpiry();
            if (done && !string.IsNullOrWhiteSpace(updated.Text))
                TranscriptEvent?.Invoke("assistant", $"[Label {labelId}] {updated.Text}");
        }
    }

    public LiveLabelState UpsertChecklist(
        string? labelId,
        string? title,
        string[]? items,
        int[]? checkIndices,
        string? anchor = "side_right",
        nint targetHwnd = 0)
    {
        LiveLabelState? existing = null;
        string id;
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(labelId) && _labels.TryGetValue(labelId.Trim(), out existing))
                id = existing.Id;
            else if (!string.IsNullOrWhiteSpace(labelId))
                id = labelId.Trim().ToUpperInvariant();
            else
                id = $"L{_nextId++}";
        }

        string[] finalItems = items is { Length: > 0 } ? items : existing?.Items ?? [];
        string finalTitle = !string.IsNullOrWhiteSpace(title) ? title.Trim() : existing?.Text ?? "Checklist";
        var mergedChecks = new HashSet<int>(existing?.CheckedIndices ?? []);
        int newestChecked = -1;
        if (checkIndices is not null)
        {
            foreach (int rawIdx in checkIndices)
            {
                int idx = rawIdx >= 0 && rawIdx < finalItems.Length ? rawIdx : -1;
                if (idx >= 0 && mergedChecks.Add(idx)) newestChecked = idx;
            }
        }

        string effAnchor = !string.IsNullOrWhiteSpace(anchor) ? anchor.Trim() : existing?.Anchor ?? "side_right";
        double dpi = targetHwnd != 0 ? UiaGroundingEngine.GetDpiScale(targetHwnd) : 1.25;
        (int physW, int physH) = LabelLayoutEngine.MeasureLabelPhysSize(finalTitle, LabelStyle.Card, existing?.Scale ?? 1.0, dpi, false, finalItems, "checklist");
        ScreenRect[] others;
        lock (_lock) others = _labels.Values.Where(l => l.Id != id && l.FadeStartTicks == 0).Select(l => l.Bounds).ToArray();
        ScreenRect placed = existing is not null && !existing.Bounds.IsEmpty && anchor is null
            ? existing.Bounds with { Width = physW, Height = physH }
            : LabelLayoutEngine.PlaceLabel(effAnchor, physW, physH, targetHwnd, _getHudRect(), null, null, others, dpi);

        var state = new LiveLabelState(
            Id: id,
            Kind: "checklist",
            Style: LabelStyle.Card,
            Text: finalTitle,
            Anchor: effAnchor,
            Bounds: placed,
            ResolvedDarkBackdrop: true,
            Scale: existing?.Scale ?? 1.0,
            Pinned: true,
            Items: finalItems,
            CheckedIndices: mergedChecks.OrderBy(i => i).ToArray(),
            LastCheckAnimTicks: newestChecked >= 0 ? Stopwatch.GetTimestamp() : (existing?.LastCheckAnimTicks ?? 0),
            LastCheckedItem: newestChecked >= 0 ? newestChecked : (existing?.LastCheckedItem ?? -1),
            Opacity: 1.0);

        bool isNew = existing is null;
        lock (_lock) { _labels[id] = state; _lastCreatedId = id; }
        PushOneToWindow(state, animateEnter: isNew, flashUpdate: newestChecked >= 0);
        if (isNew) NotifyActiveCount();
        TranscriptEvent?.Invoke("assistant", $"[Checklist {id}] {finalTitle}: {mergedChecks.Count}/{finalItems.Length} done");
        return state;
    }

    public LiveLabelState UpsertScoreboard(
        string? labelId,
        string? title = "Scoreboard",
        string? nameA = null,
        int? scoreA = null,
        string? nameB = null,
        int? scoreB = null,
        int? round = null,
        string? anchor = "top_right",
        nint targetHwnd = 0,
        string? statusText = null,
        bool? isSingleCounter = null,
        bool? allowRoundControls = null,
        bool? isPaused = null)
    {
        LiveLabelState? existing = null;
        string id;
        lock (_lock)
        {
            existing = !string.IsNullOrWhiteSpace(labelId) && _labels.TryGetValue(labelId.Trim(), out var found)
                ? found
                : _labels.Values.FirstOrDefault(l => l.Kind == "scoreboard" && l.FadeStartTicks == 0);
            id = existing?.Id ?? (!string.IsNullOrWhiteSpace(labelId) ? labelId.Trim().ToUpperInvariant() : $"L{_nextId++}");
        }

        string effAnchor = !string.IsNullOrWhiteSpace(anchor) ? anchor.Trim() : existing?.Anchor ?? "top_right";
        double scale = existing?.Scale ?? 1.0;
        double dpi = GetDpiForTarget(targetHwnd);
        (int w, int h) = LabelLayoutEngine.MeasureLabelPhysSize(title ?? "Scoreboard", LabelStyle.Card, scale, dpi, false, kind: "scoreboard");
        ScreenRect[] others;
        lock (_lock) others = _labels.Values.Where(l => l.Id != id && l.FadeStartTicks == 0).Select(l => l.Bounds).ToArray();
        ScreenRect placed = existing is not null && !existing.Bounds.IsEmpty && anchor is null
            ? existing.Bounds with { Width = w, Height = h }
            : LabelLayoutEngine.PlaceLabel(effAnchor, w, h, targetHwnd, _getHudRect(), null, null, others, dpi);

        var state = new LiveLabelState(
            Id: id,
            Kind: "scoreboard",
            Style: LabelStyle.Card,
            Text: title ?? existing?.Text ?? "Scoreboard",
            Anchor: effAnchor,
            Bounds: placed,
            ColorHex: existing?.ColorHex,
            BackgroundHex: existing?.BackgroundHex,
            ResolvedDarkBackdrop: true,
            Scale: scale,
            Pinned: true,
            ScoreAName: nameA ?? existing?.ScoreAName ?? "You",
            ScoreA: scoreA ?? existing?.ScoreA ?? 0,
            ScoreBName: nameB ?? existing?.ScoreBName ?? "Nothing",
            ScoreB: scoreB ?? existing?.ScoreB ?? 0,
            Round: round ?? existing?.Round ?? 1,
            Opacity: 1.0,
            StatusText: statusText ?? existing?.StatusText,
            IsSingleCounter: isSingleCounter ?? existing?.IsSingleCounter ?? false,
            AllowRoundControls: allowRoundControls ?? existing?.AllowRoundControls ?? false,
            IsPaused: isPaused ?? existing?.IsPaused ?? false);

        bool isNew = existing is null;
        lock (_lock) { _labels[id] = state; _lastCreatedId = id; }
        PushOneToWindow(state, animateEnter: isNew, flashUpdate: !isNew);
        if (isNew) NotifyActiveCount();
        ScoreboardChanged?.Invoke(state);
        return state;
    }

    public LiveLabelState UpsertTimer(string? labelId, string title, int durationSec, bool running = true, string? anchor = "top_right", nint targetHwnd = 0)
    {
        LiveLabelState? existing = null;
        string id;
        lock (_lock)
        {
            existing = !string.IsNullOrWhiteSpace(labelId) && _labels.TryGetValue(labelId.Trim(), out var found)
                ? found
                : _labels.Values.FirstOrDefault(l => l.Kind == "timer" && l.FadeStartTicks == 0);
            id = existing?.Id ?? (!string.IsNullOrWhiteSpace(labelId) ? labelId.Trim().ToUpperInvariant() : $"L{_nextId++}");
        }

        int secs = Math.Max(1, durationSec);
        string effAnchor = !string.IsNullOrWhiteSpace(anchor) ? anchor.Trim() : existing?.Anchor ?? "top_right";
        double scale = existing?.Scale ?? 1.0;
        double dpi = targetHwnd != 0 ? UiaGroundingEngine.GetDpiScale(targetHwnd) : 1.25;
        (int w, int h) = LabelLayoutEngine.MeasureLabelPhysSize(title, LabelStyle.Card, scale, dpi, false, kind: "timer");
        ScreenRect[] others;
        lock (_lock) others = _labels.Values.Where(l => l.Id != id && l.FadeStartTicks == 0).Select(l => l.Bounds).ToArray();
        ScreenRect placed = existing is not null && !existing.Bounds.IsEmpty && anchor is null
            ? existing.Bounds with { Width = w, Height = h }
            : LabelLayoutEngine.PlaceLabel(effAnchor, w, h, targetHwnd, _getHudRect(), null, null, others, dpi);

        var state = new LiveLabelState(
            Id: id,
            Kind: "timer",
            Style: LabelStyle.Card,
            Text: string.IsNullOrWhiteSpace(title) ? "Timer" : title.Trim(),
            Anchor: effAnchor,
            Bounds: placed,
            ColorHex: existing?.ColorHex,
            BackgroundHex: existing?.BackgroundHex,
            ResolvedDarkBackdrop: true,
            Scale: scale,
            Pinned: true,
            TimerEndUtc: running ? DateTimeOffset.UtcNow.AddSeconds(secs) : null,
            TimerRunning: running,
            TimerRemainingSec: secs,
            Opacity: 1.0);

        bool isNew = existing is null;
        lock (_lock) { _labels[id] = state; _lastCreatedId = id; }
        PushOneToWindow(state, animateEnter: isNew, flashUpdate: !isNew);
        if (isNew) NotifyActiveCount();
        return state;
    }

    public LiveLabelState UpsertClock(string? labelId, string? subtitle = null, string? anchor = "top_right", nint targetHwnd = 0)
    {
        LiveLabelState? existing = null;
        string id;
        lock (_lock)
        {
            existing = !string.IsNullOrWhiteSpace(labelId) && _labels.TryGetValue(labelId.Trim(), out var found)
                ? found
                : _labels.Values.FirstOrDefault(l => l.Kind == "clock" && l.FadeStartTicks == 0);
            id = existing?.Id ?? (!string.IsNullOrWhiteSpace(labelId) ? labelId.Trim().ToUpperInvariant() : $"L{_nextId++}");
        }

        string effAnchor = !string.IsNullOrWhiteSpace(anchor) ? anchor.Trim() : existing?.Anchor ?? "top_right";
        double scale = existing?.Scale ?? 1.0;
        double dpi = targetHwnd != 0 ? UiaGroundingEngine.GetDpiScale(targetHwnd) : 1.25;
        (int w, int h) = LabelLayoutEngine.MeasureLabelPhysSize(subtitle ?? "", LabelStyle.Card, scale, dpi, false, kind: "clock");
        ScreenRect[] others;
        lock (_lock) others = _labels.Values.Where(l => l.Id != id && l.FadeStartTicks == 0).Select(l => l.Bounds).ToArray();
        ScreenRect placed = existing is not null && !existing.Bounds.IsEmpty && anchor is null
            ? existing.Bounds with { Width = w, Height = h }
            : LabelLayoutEngine.PlaceLabel(effAnchor, w, h, targetHwnd, _getHudRect(), null, null, others, dpi);

        var state = new LiveLabelState(
            Id: id,
            Kind: "clock",
            Style: LabelStyle.Card,
            Text: subtitle ?? existing?.Text ?? "",
            Anchor: effAnchor,
            Bounds: placed,
            ColorHex: existing?.ColorHex,
            BackgroundHex: existing?.BackgroundHex,
            ResolvedDarkBackdrop: true,
            Scale: scale,
            Pinned: true,
            Opacity: 1.0);

        bool isNew = existing is null;
        lock (_lock) { _labels[id] = state; _lastCreatedId = id; }
        PushOneToWindow(state, animateEnter: isNew, flashUpdate: !isNew);
        return state;
    }

    public LiveLabelState? EditLabel(
        string? idOrQuery,
        string? text = null,
        string? anchor = null,
        string? style = null,
        string? colorHex = null,
        string? backgroundHex = null,
        string? backdropMode = null,
        double? scale = null,
        double? fontPt = null,
        bool? pinned = null,
        double? ttlSec = null,
        double? opacity = null,
        nint targetHwnd = 0)
    {
        LiveLabelState? cur = ResolveTargetLabel(idOrQuery);
        if (cur is null) return null;

        if (cur.Kind == "label")
        {
            return Say(
                text ?? cur.Text, cur.Id, anchor, style, colorHex, backdropMode, scale,
                isStreaming: false, waitForReply: cur.WaitForReply, ttlSec: ttlSec,
                pinned: pinned, targetHwnd: targetHwnd, emitTranscript: false,
                backgroundHex: backgroundHex, fontPt: fontPt, opacity: opacity);
        }

        double effScale = Math.Clamp(scale ?? cur.Scale, 0.5, 6.0);
        string effAnchor = !string.IsNullOrWhiteSpace(anchor) ? anchor.Trim() : cur.Anchor;
        double dpi = targetHwnd != 0 ? UiaGroundingEngine.GetDpiScale(targetHwnd) : 1.25;
        (int w, int h) = LabelLayoutEngine.MeasureLabelPhysSize(
            text ?? cur.Text, cur.Style, effScale, dpi, false, cur.Items, cur.Kind, fontPt ?? cur.FontPt);
        ScreenRect[] others;
        lock (_lock) others = _labels.Values.Where(l => l.Id != cur.Id && l.FadeStartTicks == 0).Select(l => l.Bounds).ToArray();
        ScreenRect placed = !string.IsNullOrWhiteSpace(anchor) || scale.HasValue
            ? LabelLayoutEngine.PlaceLabel(effAnchor, w, h, targetHwnd, _getHudRect(), ResolveAnchorTargetBounds(ParseElementTargetRef(effAnchor)), null, others, dpi)
            : cur.Bounds with { Width = w, Height = h };

        bool effPinned = pinned ?? cur.Pinned;
        DateTimeOffset? exp = ttlSec is > 0 ? DateTimeOffset.UtcNow.AddSeconds(ttlSec.Value) : (effPinned ? null : cur.ExpiresAtUtc);
        var next = cur with
        {
            Text = text ?? cur.Text,
            Anchor = effAnchor,
            Bounds = placed,
            ColorHex = colorHex ?? cur.ColorHex,
            BackgroundHex = backgroundHex ?? cur.BackgroundHex,
            BackdropMode = backdropMode ?? cur.BackdropMode,
            Scale = effScale,
            FontPt = fontPt ?? cur.FontPt,
            Pinned = effPinned,
            ExpiresAtUtc = exp,
            Opacity = Math.Clamp(opacity ?? cur.Opacity, 0.2, 1.0),
            ScaleFlashStartTicks = Stopwatch.GetTimestamp(),
        };
        lock (_lock) { _labels[cur.Id] = next; _lastCreatedId = cur.Id; }
        PushOneToWindow(next, animateEnter: false, flashUpdate: true);
        ScheduleNextExpiry();
        return next;
    }

    public LiveLabelState ShowCallouts(
        IReadOnlyList<(string Text, string TargetId)> items,
        string? sideHint = "auto",
        nint targetHwnd = 0)
    {
        var raw = new List<(string Text, string? TargetRef, ScreenRect TargetBounds)>(items.Count);
        foreach (var (text, targetId) in items)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            SemanticElement? el = !string.IsNullOrWhiteSpace(targetId) ? _refs.Get(targetId) : null;
            raw.Add((text.Trim(), el?.RefId ?? targetId, el?.Bounds ?? ScreenRect.Empty));
        }

        double dpi = targetHwnd != 0 ? UiaGroundingEngine.GetDpiScale(targetHwnd) : 1.25;
        ScreenRect[] others;
        lock (_lock) others = _labels.Values.Where(l => l.Kind != "callout" && l.FadeStartTicks == 0).Select(l => l.Bounds).ToArray();
        CalloutEntry[] placed = LabelLayoutEngine.LayoutCallouts(raw, sideHint, targetHwnd, _getHudRect(), others, dpi);

        string id;
        lock (_lock) id = $"L{_nextId++}";

        var state = new LiveLabelState(
            Id: id,
            Kind: "callout",
            Style: LabelStyle.Card,
            Text: $"{placed.Length} callouts",
            Anchor: sideHint ?? "auto",
            ResolvedDarkBackdrop: true,
            Callouts: placed,
            Pinned: true,
            ExpiresAtUtc: null,
            Opacity: 1.0);

        lock (_lock) { _labels[id] = state; _lastCreatedId = id; }
        if (targetHwnd != 0) _overlay.SetTrackedWindow(targetHwnd);
        PushCalloutsToVectorOverlay();
        ScheduleNextExpiry();
        TranscriptEvent?.Invoke("assistant", $"[Callouts {id}] " + string.Join(" · ", placed.Select(p => p.Text)));
        return state;
    }

    public void ShowConfirmBadge(ScreenRect targetBounds, string promptText, nint targetHwnd = 0)
    {
        double dpi = targetHwnd != 0 ? UiaGroundingEngine.GetDpiScale(targetHwnd) : 1.25;
        string caption = $"✓ {promptText} — Tab or \"yes\"";
        (int w, int h) = LabelLayoutEngine.MeasureLabelPhysSize(caption, LabelStyle.ConfirmBadge, 1.0, dpi, false);
        ScreenRect placed = LabelLayoutEngine.PlaceLabel("confirm", w, h, targetHwnd, _getHudRect(), targetBounds, null, [], dpi);
        var state = new LiveLabelState(
            Id: "CONFIRM",
            Kind: "confirm",
            Style: LabelStyle.ConfirmBadge,
            Text: caption,
            Anchor: "confirm",
            Bounds: placed,
            ResolvedDarkBackdrop: true,
            WaitForReply: true,
            Opacity: 1.0);
        lock (_lock) _labels["CONFIRM"] = state;
        PushOneToWindow(state, animateEnter: true, flashUpdate: false);
    }

    public void ClearConfirmBadge() => Dismiss("CONFIRM", emitTranscript: false);

    public bool TryMutateNaturalCommand(string input, nint targetHwnd = 0)
    {
        string trimmed = input.Trim();
        string low = trimmed.ToLowerInvariant().TrimEnd('.', '!', '?');
        if (low.Length == 0) return false;

        // Clear all / clear targeted widget (accepts natural variations like "remove all the labels on screen")
        if (IsClearAllLabelsCommand(trimmed))
        {
            Dismiss("all");
            return true;
        }

        // Reset or explicitly persist default label position preference!
        if (Regex.IsMatch(low, @"^(?:reset|restore)\s+(?:the\s+)?(?:default\s+)?label\s+position(?:\s+to\s+center)?$"))
        {
            SetPreferredAnchor("center", notify: true);
            Say("Labels reset to center.", anchor: "center", style: "pill", ttlSec: 3.5, targetHwnd: targetHwnd, emitTranscript: false);
            return true;
        }
        if (Regex.IsMatch(low, @"\b(?:always|remember\s+to|from\s+now\s+on|by\s+default)\b") && low.Contains("label"))
        {
            string? prefAnchor = LabelLayoutEngine.ParseNaturalAnchor(low);
            if (prefAnchor is not null && LabelLayoutEngine.IsGlobalPreferenceAnchor(prefAnchor))
            {
                SetPreferredAnchor(prefAnchor, notify: true);
                LiveLabelState? latest = ResolveTargetLabel("last");
                if (latest is not null && latest.Kind == "label")
                    EditLabel(latest.Id, anchor: prefAnchor, targetHwnd: targetHwnd);
                else
                    Say($"Remembered: new labels will appear at {LabelLayoutEngine.DescribeAnchor(prefAnchor)}.",
                        anchor: prefAnchor, style: "pill", ttlSec: 4.0, targetHwnd: targetHwnd, emitTranscript: false);
                return true;
            }
        }

        // Instant zero-LLM widget creation & updates!
        Match timerMatch = TimerCommandRegex().Match(low);
        if (timerMatch.Success)
        {
            string nStr = !string.IsNullOrEmpty(timerMatch.Groups["n1"].Value) ? timerMatch.Groups["n1"].Value : timerMatch.Groups["n2"].Value;
            string unit = !string.IsNullOrEmpty(timerMatch.Groups["u1"].Value) ? timerMatch.Groups["u1"].Value : timerMatch.Groups["u2"].Value;
            if (int.TryParse(nStr, out int tn) && tn > 0)
            {
                int secs = unit.StartsWith("h", StringComparison.Ordinal) ? tn * 3600
                    : unit.StartsWith("m", StringComparison.Ordinal) ? tn * 60 : tn;
                UpsertTimer(null, "Timer", secs, running: true, anchor: LabelLayoutEngine.ParseNaturalAnchor(low) ?? "top_right", targetHwnd: targetHwnd);
                return true;
            }
        }
        if (ClockCommandRegex().IsMatch(low))
        {
            UpsertClock(null, null, anchor: LabelLayoutEngine.ParseNaturalAnchor(low) ?? "top_right", targetHwnd: targetHwnd);
            return true;
        }
        Match counterMatch = CounterCreateRegex().Match(trimmed);
        if (counterMatch.Success)
        {
            string label = counterMatch.Groups["name"].Value.Trim().Trim('"', '\'', '.');
            if (label.Length >= 2)
            {
                string? anc = LabelLayoutEngine.ParseNaturalAnchor(low);
                if (anc is not null && LabelLayoutEngine.IsGlobalPreferenceAnchor(anc))
                    SetPreferredAnchor(anc, notify: true);
                UpsertScoreboard(null, label, label, 0, "", 0, 0, anchor: anc ?? "top_right", targetHwnd: targetHwnd, isSingleCounter: true);
                return true;
            }
        }
        if (low.Contains("keep score") || low.Contains("start scoreboard") || low.Contains("show scoreboard") ||
            low.Contains("open scoreboard") || low.Contains("create a scoreboard") || low.Contains("create scoreboard") ||
            low.Contains("add a scoreboard") || low.Contains("create a scorecard") || low.Contains("show scorecard"))
        {
            string? sbAnc = LabelLayoutEngine.ParseNaturalAnchor(low);
            if (sbAnc is not null && LabelLayoutEngine.IsGlobalPreferenceAnchor(sbAnc))
                SetPreferredAnchor(sbAnc, notify: true);
            string pA = "You", pB = "Nothing";
            Match forNames = Regex.Match(trimmed, @"\bfor\s+([a-z]{2,16})\s+and\s+([a-z]{2,16})\b", RegexOptions.IgnoreCase);
            if (forNames.Success) { pA = forNames.Groups[1].Value; pB = forNames.Groups[2].Value; }
            UpsertScoreboard(null, "Scoreboard", pA, 0, pB, 0, 1, anchor: sbAnc ?? "top_right", targetHwnd: targetHwnd, isSingleCounter: false);
            return true;
        }
        if (HasActiveKind("scoreboard"))
        {
            if (low is "i won" or "point for me" or "plus one for me" or "+1 for me" or "score me" or "my point")
            {
                BumpScore("a", +1, targetHwnd);
                return true;
            }
            if (low is "you won" or "point for you" or "plus one for you" or "+1 for you")
            {
                BumpScore("b", +1, targetHwnd);
                return true;
            }
            if (low is "reset score" or "reset scoreboard")
            {
                UpsertScoreboard(null, scoreA: 0, scoreB: 0, round: 1, anchor: null, targetHwnd: targetHwnd);
                return true;
            }
        }

        // Direct persistent annotation/illustration management (clear, remove by color/shape, undo, recolor, draw!)
        if (TryHandleAnnotationCommand(trimmed, low, targetHwnd))
            return true;

        // Direct natural label creation:
        // "put a red label saying Hi in the top right"
        // "create a permanent label saying Exam Tomorrow"
        // "you need to add a label under the video that says this is a video related to the communication chapter within my IT subject"
        Match createMatch = CreateLabelRegex().Match(trimmed);
        if (createMatch.Success)
        {
            string body = createMatch.Groups["text"].Value.Trim().Trim('"', '\'', '.');
            if (body.Length >= 1)
            {
                string preLoc = createMatch.Groups["loc"].Value.Trim().ToLowerInvariant();
                string? cColor = ExtractColorFromPhrase(low, out string? cBg, out string? cBackdrop);
                string? cAnchor = LabelLayoutEngine.ParseNaturalAnchor(string.IsNullOrEmpty(preLoc) ? low : preLoc)
                    ?? LabelLayoutEngine.ParseNaturalAnchor(low);
                bool cPin = low.Contains("pin") || low.Contains("permanent") || low.Contains("sticky") || low.Contains("keep it") || low.Contains("stay on screen");
                double? cScale = ExtractScaleFromPhrase(low, 1.0, out double? cPt);
                bool explicitGlobal = cAnchor is not null && LabelLayoutEngine.IsGlobalPreferenceAnchor(cAnchor);
                // If user asked "under the video" and no UIA element named "video" exists, place cleanly at bottom_center without overwriting default!
                if (cAnchor is not null && ParseElementTargetRef(cAnchor) is { } elRef && ResolveAnchorTargetBounds(elRef) is null)
                {
                    cAnchor = cAnchor.StartsWith("above:", StringComparison.OrdinalIgnoreCase) ? "top_center" : "bottom_center";
                    explicitGlobal = false;
                }
                Say(body, anchor: cAnchor ?? DefaultAnchor, style: cBg is not null || cPin ? "card" : "pill",
                    colorHex: cColor, backdropMode: cBackdrop, scale: cScale, pinned: cPin,
                    targetHwnd: targetHwnd, backgroundHex: cBg, fontPt: cPt, rememberAnchor: explicitGlobal,
                    allowDetailed: true, taskTopic: string.Join(" ", ExtractTopicKeywords(trimmed)));
                return true;
            }
        }

        // Resolve target label (explicit ID, keyword like "score"/"timer"/"checklist", or LastActiveId)
        LiveLabelState? target = ResolveTargetFromPhrase(low);
        if (target is null) return false;

        if (Regex.IsMatch(low, @"^(?:get rid of|remove|dismiss|hide|delete|clear)\b"))
        {
            Dismiss(target.Id);
            return true;
        }

        // Pin / unpin / explicit TTL
        bool? pinChange = null;
        double? ttlChange = null;
        if (low.Contains("unpin") || low.Contains("auto hide") || low.Contains("auto-hide") || low.Contains("let it fade"))
        {
            pinChange = false;
            ttlChange = 4.0;
        }
        else if (low.Contains("keep this") || low.Contains("keep it") || low.Contains("keep that") ||
                 low.Contains("pin ") || low is "pin" || low.Contains("permanent") || low.Contains("don't fade") || low.Contains("stay on screen"))
        {
            pinChange = true;
        }
        Match ttlMatch = TtlRegex().Match(low);
        if (ttlMatch.Success && int.TryParse(ttlMatch.Groups["sec"].Value, out int ts) && ts > 0)
        {
            pinChange = false;
            ttlChange = Math.Clamp(ts, 1, 300);
        }

        string? color = ExtractColorFromPhrase(low, out string? bgColor, out string? backdrop);
        double? scale = ExtractScaleFromPhrase(low, target.Scale, out double? fontPt);
        string? anchor = LabelLayoutEngine.ParseNaturalAnchor(low);

        // Nudge directions ("move it up", "shift left", "slightly down")
        string? nudgeDir = null;
        if (low.Contains("move it up") || low.Contains("shift up") || low.Contains("nudge up")) nudgeDir = "up";
        else if (low.Contains("move it down") || low.Contains("shift down") || low.Contains("nudge down") || low.Contains("a bit lower")) nudgeDir = "down";
        else if (low.Contains("move left") || low.Contains("shift left") || low.Contains("nudge left")) nudgeDir = "left";
        else if (low.Contains("move right") || low.Contains("shift right") || low.Contains("nudge right")) nudgeDir = "right";

        if (nudgeDir is not null && !target.Bounds.IsEmpty)
        {
            double dpi = targetHwnd != 0 ? UiaGroundingEngine.GetDpiScale(targetHwnd) : 1.25;
            ScreenRect nudged = LabelLayoutEngine.NudgeRect(target.Bounds, nudgeDir, targetHwnd, _getHudRect(), dpi);
            anchor = $"px:{nudged.X},{nudged.Y}";
        }

        if (color is not null || bgColor is not null || backdrop is not null || scale.HasValue || fontPt.HasValue ||
            anchor is not null || pinChange.HasValue || ttlChange.HasValue)
        {
            if (anchor is not null && LabelLayoutEngine.IsGlobalPreferenceAnchor(anchor))
                SetPreferredAnchor(anchor, notify: true);
            EditLabel(target.Id, anchor: anchor, colorHex: color, backgroundHex: bgColor, backdropMode: backdrop,
                scale: scale, fontPt: fontPt, pinned: pinChange, ttlSec: ttlChange, targetHwnd: targetHwnd);
            return true;
        }

        return false;
    }

    public string FormatActiveAnnotationsSummary() => _overlay.FormatActiveAnnotationsSummary();

    public bool TryHandleAnnotationCommand(string trimmed, string low, nint targetHwnd)
    {
        // 1. Clear / erase ALL persistent annotations (and callouts)
        if (Regex.IsMatch(low, @"^(?:clear|remove|erase|delete|hide|wipe)\s+(?:all\s+)?(?:the\s+)?(?:annotations?|drawings?|illustrations?|sketches|shapes|marks|everything\s+drawn)$") ||
            low is "clear screen" or "erase screen" or "wipe screen")
        {
            _overlay.ClearItemsOnly();
            var calloutIds = Snapshot().Where(l => l.Kind == "callout").Select(l => l.Id).ToArray();
            foreach (string cid in calloutIds) Dismiss(cid, emitTranscript: false);
            return true;
        }

        // 2. Undo last drawn annotation
        if (Regex.IsMatch(low, @"^(?:undo|remove|erase|delete)\s+(?:the\s+)?last\s+(?:annotation|drawing|shape|arrow|circle|box|line|underline|star|illustration)$") ||
            low is "undo drawing" or "undo annotation")
        {
            return _overlay.UndoLastAnnotation() > 0;
        }

        // 3. Remove specific annotation(s) by color/shape (e.g. "remove the red circle", "erase the blue arrow")
        if (Regex.IsMatch(low, @"^(?:remove|erase|delete|clear|hide)\s+(?:the\s+|all\s+)?"))
        {
            AnnotationKind? remKind = ParseShapeKindFromPhrase(low);
            if (remKind.HasValue || low.Contains("annotation") || low.Contains("drawing") || low.Contains("illustration"))
            {
                string? remColor = ExtractColorFromPhrase(low, out _, out _);
                if (_overlay.RemoveMatching(remColor, remKind, null, removeAll: false) > 0)
                    return true;
            }
        }

        // 4. Recolor existing annotation(s) (e.g. "make the circle green", "change the arrow to yellow")
        if (low.StartsWith("make ", StringComparison.Ordinal) || low.StartsWith("change ", StringComparison.Ordinal) || low.StartsWith("turn ", StringComparison.Ordinal))
        {
            AnnotationKind? editKind = ParseShapeKindFromPhrase(low);
            if (editKind.HasValue && _overlay.AnnotationCount > 0)
            {
                string? newColor = ExtractColorFromPhrase(low, out _, out _);
                if (newColor is not null && _overlay.RecolorMatching(newColor, null, editKind, null) > 0)
                    return true;
            }
        }

        // 5. Instant multi-color shape drawing anywhere on screen ("draw a red circle in the center", "draw a blue arrow from top left to bottom right")
        if (Regex.IsMatch(low, @"^(?:draw|sketch|add|put|place)\s+(?:a\s+|an\s+|the\s+)?"))
        {
            AnnotationKind? drawKind = ParseShapeKindFromPhrase(low);
            if (drawKind.HasValue)
            {
                string? drawColor = ExtractColorFromPhrase(low, out _, out _) ?? DefaultShapeColor(drawKind.Value);
                ScreenRect canvas = targetHwnd != 0 && ElementRefTable.IsWindowAlive(targetHwnd)
                    ? ScreenCaptureEngine.GetClientScreenBounds(targetHwnd)
                    : new ScreenRect(
                        System.Windows.Forms.SystemInformation.VirtualScreen.Left,
                        System.Windows.Forms.SystemInformation.VirtualScreen.Top,
                        System.Windows.Forms.SystemInformation.VirtualScreen.Width,
                        System.Windows.Forms.SystemInformation.VirtualScreen.Height);
                if (canvas.IsEmpty) return false;

                string? caption = null;
                Match sayM = Regex.Match(trimmed, @"\b(?:saying|labeled|labelled|with\s+text|reading)\s+[""']?([^""']+)[""']?$", RegexOptions.IgnoreCase);
                if (sayM.Success) caption = sayM.Groups[1].Value.Trim();

                (double nx, double ny) center = (500, 500);
                (double fx, double fy) fromPt = (240, 300);
                (double tx, double ty) toPt = (720, 560);

                Match arrowDir = Regex.Match(low, @"from\s+(?:the\s+)?(top\s*left|top\s*right|bottom\s*left|bottom\s*right|top|bottom|left|right|center|middle)\s+to\s+(?:the\s+)?(top\s*left|top\s*right|bottom\s*left|bottom\s*right|top|bottom|left|right|center|middle)", RegexOptions.IgnoreCase);
                if (arrowDir.Success)
                {
                    fromPt = AnchorToNormPoint(arrowDir.Groups[1].Value);
                    toPt = AnchorToNormPoint(arrowDir.Groups[2].Value);
                }
                else
                {
                    string? loc = LabelLayoutEngine.ParseNaturalAnchor(low);
                    if (loc is not null)
                    {
                        center = AnchorToNormPoint(loc.Replace('_', ' '));
                        if (drawKind is AnnotationKind.Arrow or AnnotationKind.CurvedArrow or AnnotationKind.Line)
                        {
                            fromPt = (Math.Max(80, center.nx - 160), Math.Max(80, center.ny - 80));
                            toPt = (Math.Min(920, center.nx + 160), Math.Min(920, center.ny + 80));
                        }
                    }
                }

                int halfW = drawKind is AnnotationKind.Underline or AnnotationKind.Line ? 180 : drawKind is AnnotationKind.Bracket ? 24 : 95;
                int halfH = drawKind is AnnotationKind.Underline or AnnotationKind.Line ? 12 : drawKind is AnnotationKind.Bracket ? 120 : 95;
                var (px0, py0) = ActionActuator.MapNormalizedToClient(canvas, center.nx - halfW, center.ny - halfH);
                var (px1, py1) = ActionActuator.MapNormalizedToClient(canvas, center.nx + halfW, center.ny + halfH);
                var (afx, afy) = ActionActuator.MapNormalizedToClient(canvas, fromPt.fx, fromPt.fy);
                var (atx, aty) = ActionActuator.MapNormalizedToClient(canvas, toPt.tx, toPt.ty);

                ScreenRect bounds = drawKind is AnnotationKind.Arrow or AnnotationKind.CurvedArrow or AnnotationKind.Line
                    ? new ScreenRect(Math.Min(afx, atx), Math.Min(afy, aty), Math.Max(20, Math.Abs(atx - afx)), Math.Max(20, Math.Abs(aty - afy)))
                    : new ScreenRect(px0, py0, Math.Max(28, px1 - px0), Math.Max(24, py1 - py0));

                _overlay.AddOrReplace(new AnnotationItem(
                    $"draw_{Guid.NewGuid():N}"[..12],
                    drawKind.Value,
                    bounds,
                    Text: caption,
                    FromX: afx, FromY: afy, ToX: atx, ToY: aty,
                    AccentColor: drawColor,
                    AnchorHwnd: targetHwnd,
                    StrokeWidth: 3.6,
                    Filled: low.Contains("filled") || low.Contains("solid")));
                return true;
            }
        }
        return false;
    }

    internal static AnnotationKind? ParseShapeKindFromPhrase(string low)
    {
        if (low.Contains("curved arrow")) return AnnotationKind.CurvedArrow;
        if (low.Contains("arrow")) return AnnotationKind.Arrow;
        if (low.Contains("circle") || low.Contains("ring") || low.Contains("oval") || low.Contains("loop")) return AnnotationKind.HighlightCircle;
        if (low.Contains("underline")) return AnnotationKind.Underline;
        if (low.Contains("bracket") || low.Contains("brace")) return AnnotationKind.Bracket;
        if (low.Contains("checkmark") || low.Contains("check mark") || Regex.IsMatch(low, @"\btick\b")) return AnnotationKind.Checkmark;
        if (low.Contains("star")) return AnnotationKind.Star;
        if (Regex.IsMatch(low, @"\b(?:cross|x mark)\b")) return AnnotationKind.Cross;
        if (Regex.IsMatch(low, @"\b(?:box|rectangle|rect|square|frame|outline)\b")) return AnnotationKind.RectOutline;
        if (Regex.IsMatch(low, @"\bline\b")) return AnnotationKind.Line;
        return null;
    }

    private static string DefaultShapeColor(AnnotationKind kind) => kind switch
    {
        AnnotationKind.Checkmark => "#34C759",
        AnnotationKind.Cross => "#FF453A",
        AnnotationKind.Star => "#FFD60A",
        AnnotationKind.Arrow or AnnotationKind.CurvedArrow => "#3B9EFF",
        _ => "#34C759",
    };

    private static (double nx, double ny) AnchorToNormPoint(string phrase)
    {
        string p = Regex.Replace(phrase.Trim().ToLowerInvariant(), @"\s+", " ");
        return p switch
        {
            "top left" => (180, 180),
            "top right" => (820, 180),
            "top" or "top center" => (500, 170),
            "bottom left" => (180, 820),
            "bottom right" => (820, 820),
            "bottom" or "bottom center" => (500, 820),
            "left" or "left center" => (170, 500),
            "right" or "right center" => (830, 500),
            _ => (500, 500),
        };
    }

    public int Dismiss(string idOrAll, bool emitTranscript = false, bool fromUser = false)
    {
        int removed = 0;
        var toExit = new List<LiveLabelState>();
        long now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(idOrAll) || idOrAll.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                _overlay.ClearItemsOnly();
                foreach (string k in _labels.Keys.ToArray())
                {
                    LiveLabelState l = _labels[k];
                    if (l.FadeStartTicks == 0)
                    {
                        var fading = l with { FadeStartTicks = now };
                        _labels[k] = fading;
                        toExit.Add(fading);
                        removed++;
                    }
                }
            }
            else if (ResolveTargetLabelLocked(idOrAll.Trim()) is { FadeStartTicks: 0 } found)
            {
                var fading = found with { FadeStartTicks = now };
                _labels[found.Id] = fading;
                toExit.Add(fading);
                removed = 1;
            }
        }
        if (removed > 0)
        {
            foreach (LiveLabelState item in toExit)
            {
                if (item.Kind == "callout") PushCalloutsToVectorOverlay();
                else AnimateWindowExit(item.Id);
                if (fromUser) WidgetDismissedByUser?.Invoke(item.Id);
            }
            ScheduleNextExpiry();
            if (emitTranscript) TranscriptEvent?.Invoke("assistant", $"[Cleared {removed} label(s)]");
        }
        return removed;
    }

    private static readonly HashSet<string> TopicStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "that", "this", "from", "into", "about", "what", "when", "where",
        "who", "why", "how", "can", "you", "could", "would", "please", "just", "now", "open", "launch",
        "start", "show", "find", "search", "click", "press", "type", "switch", "focus", "bring", "turn",
        "make", "put", "add", "create", "label", "labels", "note", "notes", "screen", "window", "tab",
        "page", "app", "here", "there", "all", "new", "back", "next", "previous", "prev", "close",
        "remove", "clear", "hide", "tell", "give", "help", "over", "under", "above", "below", "near",
    };

    public static bool IsClearAllLabelsCommand(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return false;
        string s = input.Trim();
        s = Regex.Replace(s, @"^(?:please\s+|can\s+you\s+|could\s+you\s+|would\s+you\s+|just\s+|now\s+)+", "", RegexOptions.IgnoreCase);
        s = s.TrimEnd('.', '!', '?', ',').Trim();
        s = Regex.Replace(s, @"\s+(?:please|for\s+me|right\s+now|now)$", "", RegexOptions.IgnoreCase).Trim();
        string low = s.ToLowerInvariant();
        if (low.Contains(" and ") || low.Contains(" then ")) return false;
        if (low is "clear screen" or "clean up screen" or "clean up the screen" or "clear the screen" or
            "clear everything on screen" or "clear everything on the screen" or "erase screen" or "wipe screen")
            return true;
        return ClearAllLabelsRegex().IsMatch(low);
    }

    public static bool IsLabelFollowUpOrMetaCommand(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return true;
        string low = prompt.Trim().ToLowerInvariant().TrimEnd('.', '!', '?');
        if (low.Length <= 2) return true;
        if (low is "yes" or "yeah" or "yep" or "no" or "nope" or "ok" or "okay" or "done" or "next" or "back" or "stop" or
            "continue" or "skip" or "cancel" or "bigger" or "larger" or "smaller" or "pin" or "pin it" or "unpin" or "unpin it" or
            "keep it" or "keep that" or "i won" or "you won" or "reset score" or "reset scoreboard")
            return true;
        string[] metaTokens =
        [
            "label", "labels", "note", "notes", "checklist", "callout", "scoreboard", "score", "timer", "clock",
            "make it ", "change color", "change the color", "move it ", "shift it ", "nudge ", "fade in", "font size",
            "keep it", "pin it", "pin that", "unpin", "top left", "top right", "bottom left", "bottom right",
            "left side", "right side", "this video", "this page", "this tab", "it bigger", "it smaller",
        ];
        return metaTokens.Any(t => low.Contains(t, StringComparison.Ordinal));
    }

    public static string[] ExtractTopicKeywords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        return Regex.Matches(text.ToLowerInvariant(), @"[a-z0-9]{3,}")
            .Select(m => m.Value)
            .Where(w => !TopicStopWords.Contains(w))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(16)
            .ToArray();
    }

    public static bool IsLabelUnrelatedToNewTask(LiveLabelState label, string newGoal, nint newHwnd, string? newProcess)
    {
        if (label.FadeStartTicks != 0 || label.WaitForReply) return false;
        // Standing desktop widgets persist until explicitly dismissed.
        if (label.Kind is "confirm" or "clock" or "timer" or "scoreboard") return false;
        // User-pinned standalone text notes stay until explicitly removed, while task callouts/unpinned labels auto-clean!
        if (label.Pinned && label.Kind == "label") return false;
        if (IsLabelFollowUpOrMetaCommand(newGoal)) return false;

        string goalLow = (newGoal ?? "").Trim().ToLowerInvariant();
        string[] newKeywords = ExtractTopicKeywords(goalLow);
        string[] labelKeywords = ExtractTopicKeywords($"{label.TaskTopic} {label.Text}");

        bool hasOverlap = newKeywords.Length > 0 && labelKeywords.Length > 0 &&
                          newKeywords.Any(nk => labelKeywords.Contains(nk, StringComparer.OrdinalIgnoreCase));
        if (hasOverlap) return false;

        // Switching to a different app window (e.g. Chrome -> Notepad/VS Code/Calculator) clears stale task labels.
        bool procChanged = !string.IsNullOrWhiteSpace(newProcess) &&
                           !newProcess.Equals("Nothing", StringComparison.OrdinalIgnoreCase) &&
                           !string.IsNullOrWhiteSpace(label.SourceProcess) &&
                           !label.SourceProcess.Equals("Nothing", StringComparison.OrdinalIgnoreCase) &&
                           !string.Equals(label.SourceProcess, newProcess, StringComparison.OrdinalIgnoreCase);
        if (procChanged)
        {
            if (goalLow.Contains(label.SourceProcess!, StringComparison.OrdinalIgnoreCase))
                return false;
            return true;
        }

        // Starting a distinct new top-level task with zero keyword overlap removes the old task's label.
        if (label.Kind is "label" or "callout" or "checklist" && newKeywords.Length > 0)
        {
            bool isNewTaskVerb = Regex.IsMatch(goalLow,
                @"^(?:please\s+|can\s+you\s+|could\s+you\s+|now\s+)?(?:open|launch|start|go\s+to|visit|navigate|switch\s+to|focus|bring\s+up|search|play|calculate|create|write|build|check|read|summarize|explain|what\s+is|who\s+is|close|minimize|maximize)\b");
            if (isNewTaskVerb) return true;
        }

        return false;
    }

    public int ClearStaleTaskLabels(string newGoal, nint newHwnd, string? newProcess = null)
    {
        if (string.IsNullOrWhiteSpace(newGoal)) return 0;
        string? proc = !string.IsNullOrWhiteSpace(newProcess)
            ? newProcess
            : newHwnd != 0 && ElementRefTable.IsWindowAlive(newHwnd)
                ? UiaGroundingEngine.GetProcessName(newHwnd)
                : null;

        long now = Stopwatch.GetTimestamp();
        var toExit = new List<LiveLabelState>();
        lock (_lock)
        {
            foreach (string k in _labels.Keys.ToArray())
            {
                LiveLabelState l = _labels[k];
                if (IsLabelUnrelatedToNewTask(l, newGoal, newHwnd, proc))
                {
                    var fading = l with { FadeStartTicks = now };
                    _labels[k] = fading;
                    toExit.Add(fading);
                }
            }
        }
        if (toExit.Count > 0)
        {
            foreach (var item in toExit)
            {
                if (item.Kind == "callout") PushCalloutsToVectorOverlay();
                else AnimateWindowExit(item.Id);
            }
            ScheduleNextExpiry();
            NotifyActiveCount();
        }
        return toExit.Count;
    }

    public void ClearTransient()
    {
        long now = Stopwatch.GetTimestamp();
        var toExit = new List<LiveLabelState>();
        lock (_lock)
        {
            foreach (string k in _labels.Keys.ToArray())
            {
                LiveLabelState l = _labels[k];
                if (!l.Pinned && l.FadeStartTicks == 0)
                {
                    var fading = l with { FadeStartTicks = now };
                    _labels[k] = fading;
                    toExit.Add(fading);
                }
            }
        }
        if (toExit.Count > 0)
        {
            foreach (var item in toExit)
            {
                if (item.Kind == "callout") PushCalloutsToVectorOverlay();
                else AnimateWindowExit(item.Id);
            }
            ScheduleNextExpiry();
        }
    }

    public void ClearAllImmediate()
    {
        FloatingLabelWindow[] wins;
        lock (_lock)
        {
            _labels.Clear();
            wins = _windows.Values.ToArray();
            _windows.Clear();
            _expiryTimer?.Dispose();
            _expiryTimer = null;
        }
        PushCalloutsToVectorOverlay();
        NotifyActiveCount();
        var disp = TryGetUiDispatcher();
        if (disp is not null && !disp.HasShutdownStarted)
        {
            disp.BeginInvoke(() =>
            {
                foreach (var w in wins)
                {
                    w.ResetForPool();
                    lock (_lock) _pool.Push(w);
                }
            });
        }
    }

    public byte[]? CaptureCompositePng(ScreenRect? cropBounds, nint hintHwnd) =>
        _overlay.CaptureWithLabelsCompositePng(_capture, Snapshot(), cropBounds, hintHwnd);

    private void PushToHosts()
    {
        LiveLabelState[] copy;
        lock (_lock) copy = _labels.Values.ToArray();
        bool anyCallout = false;
        foreach (var l in copy)
        {
            if (l.Kind == "callout") anyCallout = true;
            else if (l.FadeStartTicks == 0) PushOneToWindow(l, animateEnter: false, flashUpdate: false);
        }
        if (anyCallout) PushCalloutsToVectorOverlay();
    }

    private void PushCalloutsToVectorOverlay()
    {
        LiveLabelState[] callouts;
        lock (_lock) callouts = _labels.Values.Where(l => l.Kind == "callout").ToArray();
        _overlay.SetLiveLabels(callouts);
    }

    private void PushOneToWindow(LiveLabelState state, bool animateEnter, bool flashUpdate)
    {
        var disp = TryGetUiDispatcher();
        if (disp is null || disp.HasShutdownStarted || disp.HasShutdownFinished) return;
        disp.BeginInvoke(() =>
        {
            FloatingLabelWindow win;
            lock (_lock)
            {
                if (!_windows.TryGetValue(state.Id, out win!))
                {
                    win = _pool.Count > 0 ? _pool.Pop() : CreatePooledWindow();
                    _windows[state.Id] = win;
                }
            }
            win.BindAndShow(state, animateEnter, flashUpdate);
        });
    }

    private void AnimateWindowExit(string id)
    {
        var disp = TryGetUiDispatcher();
        if (disp is null || disp.HasShutdownStarted || disp.HasShutdownFinished)
        {
            lock (_lock) _windows.Remove(id);
            return;
        }
        disp.BeginInvoke(() =>
        {
            FloatingLabelWindow? win;
            lock (_lock)
            {
                if (!_windows.Remove(id, out win)) return;
            }
            win.AnimateExitAndHide(() =>
            {
                lock (_lock)
                {
                    if (_pool.Count < 10) _pool.Push(win);
                    else { try { win.Close(); } catch { } }
                }
            });
        });
    }

    private FloatingLabelWindow CreatePooledWindow()
    {
        var w = new FloatingLabelWindow();
        w.DismissRequested += id => Dismiss(id, emitTranscript: false, fromUser: true);
        w.PositionDragged += (id, pxX, pxY) =>
        {
            lock (_lock)
            {
                if (_labels.TryGetValue(id, out var cur))
                    _labels[id] = cur with { Anchor = $"px:{pxX},{pxY}", Bounds = cur.Bounds with { X = pxX, Y = pxY }, Pinned = true, ExpiresAtUtc = null };
            }
        };
        w.PinToggled += (id, pin) =>
        {
            EditLabel(id, pinned: pin, ttlSec: pin ? null : 5.0);
        };
        w.SetDefaultPositionRequested += id =>
        {
            string? anchorToSave = null;
            lock (_lock)
            {
                if (_labels.TryGetValue(id, out var cur))
                    anchorToSave = cur.Bounds.IsEmpty ? cur.Anchor : $"px:{cur.Bounds.X},{cur.Bounds.Y}";
            }
            if (!string.IsNullOrWhiteSpace(anchorToSave))
                SetPreferredAnchor(anchorToSave, notify: true);
        };
        w.ResetDefaultPositionRequested += () =>
        {
            SetPreferredAnchor("center", notify: true);
        };
        w.ChecklistItemClicked += (id, idx) =>
        {
            LiveLabelState? updated = null;
            lock (_lock)
            {
                if (_labels.TryGetValue(id, out var cur) && cur.Kind == "checklist")
                {
                    var set = new HashSet<int>(cur.CheckedIndices ?? []);
                    if (!set.Add(idx)) set.Remove(idx);
                    updated = cur with { CheckedIndices = set.OrderBy(i => i).ToArray(), LastCheckedItem = idx, LastCheckAnimTicks = Stopwatch.GetTimestamp() };
                    _labels[id] = updated;
                }
            }
            if (updated is not null) PushOneToWindow(updated, animateEnter: false, flashUpdate: false);
        };
        w.ScoreDeltaClicked += (id, who, delta) =>
        {
            if (who == "a") BumpScore("a", delta, 0, id);
            else BumpScore("b", delta, 0, id);
        };
        w.ScoreResetClicked += id =>
        {
            ScoreboardResetRequested?.Invoke(id);
            UpsertScoreboard(id, scoreA: 0, scoreB: 0, round: 1, statusText: null, anchor: null);
        };
        w.ScoreNextClicked += id => ScoreboardNextRequested?.Invoke(id);
        w.ScorePauseToggleClicked += id => ScoreboardPauseToggleRequested?.Invoke(id);
        w.TimerToggleClicked += id =>
        {
            LiveLabelState? updated = null;
            lock (_lock)
            {
                if (_labels.TryGetValue(id, out var cur) && cur.Kind == "timer")
                {
                    if (cur.TimerRunning && cur.TimerEndUtc is { } end)
                    {
                        int rem = Math.Max(0, (int)Math.Ceiling((end - DateTimeOffset.UtcNow).TotalSeconds));
                        updated = cur with { TimerRunning = false, TimerEndUtc = null, TimerRemainingSec = rem };
                    }
                    else
                    {
                        int rem = Math.Max(1, cur.TimerRemainingSec);
                        updated = cur with { TimerRunning = true, TimerEndUtc = DateTimeOffset.UtcNow.AddSeconds(rem) };
                    }
                    _labels[id] = updated;
                }
            }
            if (updated is not null) PushOneToWindow(updated, animateEnter: false, flashUpdate: false);
        };
        w.TimerAddSecondsClicked += (id, addSec) =>
        {
            LiveLabelState? updated = null;
            lock (_lock)
            {
                if (_labels.TryGetValue(id, out var cur) && cur.Kind == "timer")
                {
                    if (cur.TimerRunning && cur.TimerEndUtc is { } end)
                    {
                        DateTimeOffset baseEnd = end > DateTimeOffset.UtcNow ? end : DateTimeOffset.UtcNow;
                        DateTimeOffset nextEnd = baseEnd.AddSeconds(addSec);
                        updated = cur with { TimerEndUtc = nextEnd, TimerRemainingSec = (int)Math.Ceiling((nextEnd - DateTimeOffset.UtcNow).TotalSeconds) };
                    }
                    else
                    {
                        updated = cur with { TimerRemainingSec = Math.Max(1, cur.TimerRemainingSec + addSec) };
                    }
                    _labels[id] = updated;
                }
            }
            if (updated is not null) PushOneToWindow(updated, animateEnter: false, flashUpdate: false);
        };
        return w;
    }

    private void BumpScore(string who, int delta, nint hwnd, string? explicitId = null)
    {
        LiveLabelState? sb;
        lock (_lock)
            sb = explicitId is not null && _labels.TryGetValue(explicitId, out var f) ? f
                : _labels.Values.FirstOrDefault(l => l.Kind == "scoreboard" && l.FadeStartTicks == 0);
        if (sb is null) return;
        int a = who == "a" ? Math.Max(0, sb.ScoreA + delta) : sb.ScoreA;
        int b = who == "b" ? Math.Max(0, sb.ScoreB + delta) : sb.ScoreB;
        int r = delta > 0 ? sb.Round + 1 : sb.Round;
        UpsertScoreboard(sb.Id, sb.Text, sb.ScoreAName, a, sb.ScoreBName, b, r, anchor: null, targetHwnd: hwnd);
    }

    /// <summary>
    /// Zero-polling exact-timestamp expiry timer (sleeps completely until the next label actually expires!).
    /// </summary>
    private void ScheduleNextExpiry()
    {
        int dueMs = int.MaxValue;
        long nowTicks = Stopwatch.GetTimestamp();
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

        lock (_lock)
        {
            foreach (var l in _labels.Values)
            {
                if (l.FadeStartTicks > 0)
                {
                    double rem = 230.0 - (nowTicks - l.FadeStartTicks) * 1000.0 / Stopwatch.Frequency;
                    dueMs = Math.Min(dueMs, Math.Max(15, (int)Math.Ceiling(rem)));
                }
                else if (l.ExpiresAtUtc is { } exp)
                {
                    double rem = (exp - nowUtc).TotalMilliseconds;
                    dueMs = Math.Min(dueMs, Math.Max(15, (int)Math.Ceiling(rem)));
                }
            }
            if (dueMs == int.MaxValue)
            {
                _expiryTimer?.Dispose();
                _expiryTimer = null;
                return;
            }
            if (_expiryTimer is null)
                _expiryTimer = new Timer(_ => OnExpiryTick(), null, dueMs, Timeout.Infinite);
            else
                _expiryTimer.Change(dueMs, Timeout.Infinite);
        }
    }

    private void OnExpiryTick()
    {
        long nowTicks = Stopwatch.GetTimestamp();
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        bool calloutsChanged = false;
        var toExit = new List<LiveLabelState>();

        lock (_lock)
        {
            foreach (string key in _labels.Keys.ToArray())
            {
                LiveLabelState l = _labels[key];
                if (l.FadeStartTicks > 0 && (nowTicks - l.FadeStartTicks) * 1000.0 / Stopwatch.Frequency >= 220)
                {
                    _labels.Remove(key);
                    if (l.Kind == "callout") calloutsChanged = true;
                }
                else if (l.FadeStartTicks == 0 && l.ExpiresAtUtc is { } exp && nowUtc >= exp)
                {
                    if (_windows.TryGetValue(key, out FloatingLabelWindow? hoverWin) && hoverWin.IsHovered)
                    {
                        // Pause auto-fade while the user's cursor hovers over the label to keep reading!
                        _labels[key] = l with { ExpiresAtUtc = nowUtc.AddSeconds(2.0) };
                        continue;
                    }
                    var fading = l with { FadeStartTicks = nowTicks };
                    _labels[key] = fading;
                    toExit.Add(fading);
                    if (l.Kind == "callout") calloutsChanged = true;
                }
            }
        }

        foreach (var item in toExit)
        {
            if (item.Kind != "callout") AnimateWindowExit(item.Id);
        }
        if (calloutsChanged) PushCalloutsToVectorOverlay();
        NotifyActiveCount();
        ScheduleNextExpiry();
    }

    private bool HasActiveKind(string kind)
    {
        lock (_lock) return _labels.Values.Any(l => l.Kind == kind && l.FadeStartTicks == 0);
    }

    private LiveLabelState? ResolveTargetLabel(string? idOrQuery)
    {
        lock (_lock) return ResolveTargetLabelLocked(idOrQuery);
    }

    private LiveLabelState? ResolveTargetLabelLocked(string? idOrQuery)
    {
        if (string.IsNullOrWhiteSpace(idOrQuery) || idOrQuery.Equals("last", StringComparison.OrdinalIgnoreCase))
            return _lastCreatedId is not null && _labels.TryGetValue(_lastCreatedId, out var last) ? last : _labels.Values.LastOrDefault(l => l.FadeStartTicks == 0);
        if (_labels.TryGetValue(idOrQuery.Trim(), out var exact))
            return exact;
        return _labels.Values.FirstOrDefault(l => l.FadeStartTicks == 0 &&
            (l.Kind.Equals(idOrQuery, StringComparison.OrdinalIgnoreCase) ||
             l.Text.Contains(idOrQuery, StringComparison.OrdinalIgnoreCase)));
    }

    private LiveLabelState? ResolveTargetFromPhrase(string low)
    {
        lock (_lock)
        {
            Match idM = Regex.Match(low, @"\b(l\d+)\b");
            if (idM.Success && _labels.TryGetValue(idM.Groups[1].Value, out var byId))
                return byId;
            if (low.Contains("scoreboard") || low.Contains("score"))
                return _labels.Values.FirstOrDefault(l => l.Kind == "scoreboard" && l.FadeStartTicks == 0);
            if (low.Contains("timer"))
                return _labels.Values.FirstOrDefault(l => l.Kind == "timer" && l.FadeStartTicks == 0);
            if (low.Contains("clock"))
                return _labels.Values.FirstOrDefault(l => l.Kind == "clock" && l.FadeStartTicks == 0);
            if (low.Contains("checklist"))
                return _labels.Values.FirstOrDefault(l => l.Kind == "checklist" && l.FadeStartTicks == 0);
            return _lastCreatedId is not null && _labels.TryGetValue(_lastCreatedId, out var last) ? last : _labels.Values.LastOrDefault(l => l.FadeStartTicks == 0);
        }
    }

    private static string? ExtractColorFromPhrase(string low, out string? bgColor, out string? backdrop)
    {
        bgColor = null;
        backdrop = null;
        if (low.Contains("no background") || low.Contains("transparent background") || low.Contains("transparent")) backdrop = "none";
        else if (low.Contains("dark background") || low.Contains("background to dark") || low.Contains("background dark")) backdrop = "dark";
        else if (low.Contains("light background") || low.Contains("background to light") || low.Contains("background light")) backdrop = "light";

        string? fg = null;
        Match bgM = Regex.Match(low, @"(?:([a-z]+)\s+background|background\s+(?:to\s+|color\s+)?([a-z]+|#[0-9a-f]{6}))");
        if (bgM.Success)
        {
            string tok = !string.IsNullOrEmpty(bgM.Groups[1].Value) ? bgM.Groups[1].Value : bgM.Groups[2].Value;
            if (tok is not ("dark" or "light" or "no" or "transparent") && LabelLayoutEngine.TryParseColor(tok) is not null)
                bgColor = tok;
        }

        Match hexM = Regex.Match(low, @"#[0-9a-f]{6}\b");
        if (hexM.Success && bgColor != hexM.Value) fg = hexM.Value;

        if (fg is null)
        {
            foreach (string c in LabelLayoutEngine.ColorNames)
            {
                if (string.Equals(c, bgColor, StringComparison.OrdinalIgnoreCase)) continue;
                if (Regex.IsMatch(low, $@"(?:\b(?:in|to|color|make\s+(?:it|this|that|the\s+[a-z0-9]+|l\d+)|turn\s+(?:it|this|that|the\s+[a-z0-9]+)|set|text)\s+(?:color\s+(?:to\s+)?)?{c}\b|\b{c}\s+(?:text|label|font|color)\b|^{c}$)"))
                {
                    fg = c;
                    break;
                }
            }
        }
        return fg;
    }

    private static double? ExtractScaleFromPhrase(string low, double curScale, out double? fontPt)
    {
        fontPt = null;
        Match ptM = Regex.Match(low, @"(?:font\s*(?:size)?|size)\s*(\d{1,2})\s*(?:pt|px)?\b");
        if (ptM.Success && int.TryParse(ptM.Groups[1].Value, out int pt) && pt is >= 9 and <= 96)
        {
            fontPt = pt;
            return null;
        }
        Match xM = Regex.Match(low, @"(\d+(?:\.\d+)?)\s*x\b");
        if (xM.Success && double.TryParse(xM.Groups[1].Value, out double xv) && xv is >= 0.5 and <= 6.0)
            return xv;
        if (low.Contains("reset size") || low.Contains("normal size") || low.Contains("default size")) return 1.0;
        if (low.Contains("twice as big") || low.Contains("double the size") || low.Contains("2 times")) return Math.Min(6.0, curScale * 2.0);
        if (low.Contains("half size") || low.Contains("half the size")) return Math.Max(0.5, curScale * 0.5);
        if (low.Contains("super big") || low.Contains("huge") || low.Contains("giant")) return Math.Min(6.0, Math.Max(3.0, curScale * 1.6));
        if (low.Contains("way bigger") || low.Contains("much bigger")) return Math.Min(6.0, Math.Max(2.2, curScale * 1.55));
        if (low.Contains("bigger") || low.Contains("larger") || low.Contains("increase") || low.Contains("scale up") || low.Contains("can't see")) return Math.Min(6.0, curScale * 1.4);
        if (low.Contains("smaller") || low.Contains("decrease") || low.Contains("tiny") || low.Contains("shrink")) return Math.Max(0.5, curScale * 0.72);
        return null;
    }

    private ScreenRect? ResolveAnchorTargetBounds(string? targetRef)
    {
        if (string.IsNullOrWhiteSpace(targetRef)) return null;
        SemanticElement? el = _refs.Get(targetRef)
            ?? _refs.All().FirstOrDefault(e => !e.Bounds.IsEmpty && !string.IsNullOrWhiteSpace(e.Name) &&
                e.Name.Contains(targetRef, StringComparison.OrdinalIgnoreCase));
        return el is { Bounds.IsEmpty: false } ? el.Bounds : null;
    }

    private static string? ParseElementTargetRef(string anchor)
    {
        foreach (string pfx in new[] { "near:", "above:", "below:", "left_of:", "right_of:" })
            if (anchor.StartsWith(pfx, StringComparison.OrdinalIgnoreCase))
                return anchor[pfx.Length..].Trim();
        return null;
    }

    private static System.Windows.Threading.Dispatcher? TryGetUiDispatcher() => WpfApp.Current?.Dispatcher;
    private static string Trim(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";

    [GeneratedRegex(@"^(?:remove|clear|delete|dismiss|hide|close|wipe|drop|get\s+rid\s+of)\s+(?:all\s+)?(?:of\s+)?(?:the\s+|my\s+)?(?:active\s+|current\s+|existing\s+|floating\s+|on[- ]?screen\s+|screen\s+)?(?:labels?|overlays?|notes?|sticky\s+notes?|callouts?|screen\s+marks?)(?:\s+(?:on|from|off)\s+(?:the\s+|my\s+)?screen)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ClearAllLabelsRegex();

    [GeneratedRegex(@"(?:(?<n1>\d+)\s*(?<u1>s|sec|secs|second|seconds|m|min|mins|minute|minutes|h|hr|hrs|hour|hours)\s+timer|timer\s+(?:for\s+)?(?<n2>\d+)\s*(?<u2>s|sec|secs|second|seconds|m|min|mins|minute|minutes|h|hr|hrs|hour|hours))\b", RegexOptions.IgnoreCase)]
    private static partial Regex TimerCommandRegex();

    [GeneratedRegex(@"\b(?:show|put|add|display)\s+(?:a\s+|the\s+)?(?:live\s+)?clock\b", RegexOptions.IgnoreCase)]
    private static partial Regex ClockCommandRegex();

    [GeneratedRegex(@"(?:put|add|show|create|place)\s+(?:a\s+|an\s+)?(?:[a-z]+\s+){0,3}(?:label|note)(?:\s+(?<loc>(?:under|below|above|over|next\s+to|near|beside|in|at|on)\s+(?:the\s+)?[a-z0-9\s%.,_-]+?))?\s+(?:that\s+says|which\s+says|saying|reading|with\s+text)\s+(?<text>.+?)(?:\s+(?:in|at|on|to)\s+(?:the\s+)?(?:top\s*left|top\s*right|top\s*center|top\s*middle|upper\s*left|upper\s*right|bottom\s*left|bottom\s*right|bottom\s*center|bottom\s*middle|lower\s*left|lower\s*right|left\s+side|right\s+side|center(?:\s+of\s+the\s+screen)?|middle(?:\s+of\s+the\s+screen)?|top|bottom|left|right|\d{1,3}\s*%\s*(?:,|and|\s+)\s*\d{1,3}\s*%)|$)", RegexOptions.IgnoreCase)]
    private static partial Regex CreateLabelRegex();

    [GeneratedRegex(@"\b(?:add|create|show|start|keep)\s+(?:a\s+|an\s+)?(?:permanent\s+|live\s+)?(?:score\s+)?(?:counter|tally)\s+(?:for|called|named|saying)\s+(?<name>[a-z0-9\s'-]+?)(?:\s+(?:in|at|on)\s+(?:the\s+)?(?:top|bottom|left|right|center).*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex CounterCreateRegex();

    [GeneratedRegex(@"\b(?:fade|disappear|hide|dismiss)\s+(?:in|after)\s+(?<sec>\d+)\s*(?:s|sec|secs|seconds)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex TtlRegex();
}
