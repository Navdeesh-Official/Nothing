using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Nothing.ComputerUse;

/// <summary>
/// Zero-lag DrawingVisual overlay host with WDA_EXCLUDEFROMCAPTURE, frozen brushes/pens/geometries,
/// zero fullscreen continuous aura/shaders, collapsed when idle (0% CPU / 0% GPU), and a tiny
/// dedicated AI cursor window moved directly via SetWindowPos so cursor glides composite ~200x fewer pixels.
/// </summary>
internal interface IOverlayRenderer
{
    event Action<string>? LabelDismissedByUser;
    event Action<int, int>? TrackedWindowMoved;
    int AnnotationCount { get; }
    void SetTrackedWindow(nint hwnd);
    string FormatActiveAnnotationsSummary();
    void ClearItemsOnly();
    int UndoLastAnnotation();
    int RemoveMatching(string? colorHexFilter, AnnotationKind? kindFilter, string? textFilter, bool removeAll);
    int RecolorMatching(string newColorHex, string? colorHexFilter, AnnotationKind? kindFilter, string? textFilter);
    void AddOrReplace(AnnotationItem item);
    void SetLiveLabels(IReadOnlyList<LiveLabelState> labels);
    byte[]? CaptureWithLabelsCompositePng(ScreenCaptureEngine capture, IReadOnlyList<LiveLabelState> labels, ScreenRect? cropBounds, nint hintHwnd);
}

internal sealed class AnnotationOverlay : Window, IOverlayRenderer
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const int OBJID_WINDOW = 0;

    private static readonly Typeface UiTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Brush CardBgBrush = FreezeBrush(Color.FromArgb(242, 0x0E, 0x0E, 0x11));
    private static readonly Brush CardBorderBrush = FreezeBrush(Color.FromArgb(200, 0xE8, 0xEA, 0xED));
    private static readonly Brush AccentWhiteBrush = FreezeBrush(Color.FromRgb(0xF5, 0xF5, 0xF7));
    private static readonly Brush AccentDarkBrush = FreezeBrush(Color.FromRgb(0x0B, 0x0B, 0x0D));
    private static readonly Brush HighlightFillBrush = FreezeBrush(Color.FromArgb(26, 0xFF, 0xFF, 0xFF));
    private static readonly Pen HighlightPen = FreezePen(AccentWhiteBrush, 2.2);
    private static readonly Pen SubtleBorderPen = FreezePen(FreezeBrush(Color.FromArgb(140, 0xFF, 0xFF, 0xFF)), 1.0);

    private readonly DrawingVisualHost _host = new();
    private readonly List<AnnotationItem> _items = [];
    private readonly List<AnnotationItem> _itemsMirror = [];
    private readonly object _mirrorLock = new();
    private readonly List<LiveLabelState> _liveLabels = [];
    private readonly List<TransientRipple> _ripples = [];
    private readonly List<TransientFlash> _flashes = [];
    private readonly Dictionary<string, (Window Win, nint Hwnd, int LastX, int LastY, Action OnClose)> _closeButtons = [];
    private readonly HashSet<string> _usedButtonIds = [];
    private readonly HashSet<string> _pendingButtonIds = [];
    private readonly Dictionary<uint, (Brush Solid, Brush SoftFill, Pen StrokePen)> _accentCache = [];
    private long _lastRenderFrameTicks;
    private bool _boundsInitialized;
    private int _lastVirtX, _lastVirtY, _lastVirtW, _lastVirtH;

    private AiCursorWindow? _cursorWin;
    private bool _renderLoopActive;
    private bool _isExcluded;
    private nint _hwnd;
    private nint _trackedHwnd;
    private ScreenRect _trackedWinBounds;
    private nint _locationHook;
    private WinEventProc? _locationHookProc;
    private long _lastLocationTick;

    public event Action<string>? LabelDismissedByUser;
    public event Action<int, int>? TrackedWindowMoved;
    public Func<ScreenRect>? GetHudAvoidRect { get; set; }
    public int ActiveCount => _items.Count + _liveLabels.Count;
    public int AnnotationCount { get { lock (_mirrorLock) return _itemsMirror.Count; } }
    public bool IsExcludedFromCapture => _isExcluded;
    internal bool IsLocationHookActive => _locationHook != 0;
    internal bool IsRenderLoopActive => _renderLoopActive;

    public AnnotationOverlay()
    {
        Title = "Nothing Live Overlay";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        _host.Visibility = Visibility.Collapsed;

        Content = _host;
        Loaded += (_, _) =>
        {
            if (!_isExcluded) _isExcluded = ScreenCaptureEngine.ExcludeWindowFromCapture(_hwnd);
        };
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            ApplyOverlayStyles(clickThrough: true);
            _isExcluded = ScreenCaptureEngine.ExcludeWindowFromCapture(_hwnd);
        };
    }

    public void SetTrackedWindow(nint hwnd)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd))
            {
                DetachLocationHook();
                _trackedHwnd = 0;
                _trackedWinBounds = ScreenRect.Empty;
                return;
            }
            if (_trackedHwnd == hwnd && _locationHook != 0) return;
            DetachLocationHook();
            _trackedHwnd = hwnd;
            _trackedWinBounds = UiaGroundingEngine.GetWindowBounds(hwnd);
            if (_items.Count > 0 || _liveLabels.Count > 0)
                AttachLocationHook(hwnd);
        });
    }

    public static AnnotationItem ApplyWindowDelta(AnnotationItem item, int dx, int dy)
    {
        if (dx == 0 && dy == 0) return item;
        ScreenRect movedBounds = item.Bounds.IsEmpty
            ? item.Bounds
            : new ScreenRect(item.Bounds.X + dx, item.Bounds.Y + dy, item.Bounds.Width, item.Bounds.Height);
        (int X, int Y, string? Label)[]? movedPath = item.PathPoints is { Length: > 0 } pts
            ? pts.Select(p => (p.X + dx, p.Y + dy, p.Label)).ToArray()
            : item.PathPoints;
        return item with
        {
            Bounds = movedBounds,
            FromX = item.FromX.HasValue ? item.FromX.Value + dx : null,
            FromY = item.FromY.HasValue ? item.FromY.Value + dy : null,
            ToX = item.ToX.HasValue ? item.ToX.Value + dx : null,
            ToY = item.ToY.HasValue ? item.ToY.Value + dy : null,
            PathPoints = movedPath,
        };
    }

    private void AttachLocationHook(nint targetHwnd)
    {
        if (_locationHook != 0 || targetHwnd == 0) return;
        uint pid = 0;
        GetWindowThreadProcessId(targetHwnd, out pid);
        if (pid == 0) return;
        _locationHookProc ??= OnWinEventLocationChange;
        _locationHook = SetWinEventHook(
            EVENT_OBJECT_LOCATIONCHANGE,
            EVENT_OBJECT_LOCATIONCHANGE,
            0,
            _locationHookProc,
            pid,
            0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    private void DetachLocationHook()
    {
        if (_locationHook != 0)
        {
            try { UnhookWinEvent(_locationHook); } catch { }
            _locationHook = 0;
        }
    }

    private void OnWinEventLocationChange(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (_trackedHwnd == 0 || idObject != OBJID_WINDOW || idChild != 0) return;
        if (hwnd != _trackedHwnd && UiaGroundingEngine.GetRootHwnd(hwnd) != _trackedHwnd) return;
        long now = Environment.TickCount64;
        if (now - _lastLocationTick < 16) return;
        _lastLocationTick = now;

        ScreenRect cur = UiaGroundingEngine.GetWindowBounds(_trackedHwnd);
        if (cur.IsEmpty)
        {
            DetachLocationHook();
            _trackedHwnd = 0;
            return;
        }
        if (_trackedWinBounds.IsEmpty)
        {
            _trackedWinBounds = cur;
            return;
        }
        int dx = cur.X - _trackedWinBounds.X;
        int dy = cur.Y - _trackedWinBounds.Y;
        if (dx == 0 && dy == 0) return;
        _trackedWinBounds = cur;

        for (int i = 0; i < _items.Count; i++)
            _items[i] = ApplyWindowDelta(_items[i], dx, dy);
        TrackedWindowMoved?.Invoke(dx, dy);
        RedrawFrame();
    }

    public void AddOrReplace(AnnotationItem item)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        string? normColor = LabelLayoutEngine.TryParseColor(item.AccentColor) is { } pc
            ? $"#{pc.R:X2}{pc.G:X2}{pc.B:X2}" : item.AccentColor;
        AnnotationItem stamped = item with
        {
            CreatedTicks = item.CreatedTicks == 0 ? Stopwatch.GetTimestamp() : item.CreatedTicks,
            AccentColor = normColor,
        };
        lock (_mirrorLock)
        {
            _itemsMirror.RemoveAll(e => e.Id == stamped.Id);
            _itemsMirror.Add(stamped);
        }
        Dispatcher.BeginInvoke(() =>
        {
            _items.RemoveAll(e => e.Id == stamped.Id);
            _items.Add(stamped);
            if (stamped.AnchorHwnd != 0) _trackedHwnd = stamped.AnchorHwnd;
            if (_trackedHwnd != 0)
            {
                if (_trackedWinBounds.IsEmpty) _trackedWinBounds = UiaGroundingEngine.GetWindowBounds(_trackedHwnd);
                AttachLocationHook(_trackedHwnd);
            }
            EnsureRenderLoop();
            RedrawFrame();
        });
    }

    public void SetItems(IEnumerable<AnnotationItem> items)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        long now = Stopwatch.GetTimestamp();
        var stamped = items.Select(i => i.CreatedTicks == 0 ? i with { CreatedTicks = now } : i).ToList();
        lock (_mirrorLock)
        {
            _itemsMirror.Clear();
            _itemsMirror.AddRange(stamped);
        }
        Dispatcher.BeginInvoke(() =>
        {
            _items.Clear();
            _items.AddRange(stamped);
            nint anchor = _items.FirstOrDefault(i => i.AnchorHwnd != 0)?.AnchorHwnd ?? 0;
            if (anchor != 0) _trackedHwnd = anchor;
            if (_items.Count == 0 && _liveLabels.Count == 0)
                DetachLocationHook();
            else if (_trackedHwnd != 0)
            {
                if (_trackedWinBounds.IsEmpty) _trackedWinBounds = UiaGroundingEngine.GetWindowBounds(_trackedHwnd);
                AttachLocationHook(_trackedHwnd);
            }
            if (_items.Count > 0) EnsureRenderLoop();
            RedrawFrame();
        });
    }

    public void RemoveItem(string id)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        lock (_mirrorLock) _itemsMirror.RemoveAll(i => i.Id == id);
        Dispatcher.BeginInvoke(() =>
        {
            _items.RemoveAll(i => i.Id == id);
            RedrawFrame();
        });
    }

    public void ClearItemsOnly()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        lock (_mirrorLock) _itemsMirror.Clear();
        Dispatcher.BeginInvoke(() =>
        {
            _items.Clear();
            CloseNoteButtons();
            if (_liveLabels.Count == 0) DetachLocationHook();
            RedrawFrame();
        });
    }

    public int RemoveMatching(string? colorHexFilter, AnnotationKind? kindFilter, string? textFilter, bool removeAll)
    {
        var idsToRemove = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_mirrorLock)
        {
            foreach (AnnotationItem item in _itemsMirror)
            {
                if (removeAll || MatchesAnnotation(item, colorHexFilter, kindFilter, textFilter))
                    idsToRemove.Add(item.Id);
            }
            if (idsToRemove.Count == 0) return 0;
            _itemsMirror.RemoveAll(i => idsToRemove.Contains(i.Id));
        }
        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
        {
            Dispatcher.BeginInvoke(() =>
            {
                _items.RemoveAll(i => idsToRemove.Contains(i.Id));
                if (_items.Count == 0 && _liveLabels.Count == 0) DetachLocationHook();
                RedrawFrame();
            });
        }
        return idsToRemove.Count;
    }

    public int UndoLastAnnotation()
    {
        string? lastId = null;
        lock (_mirrorLock)
        {
            if (_itemsMirror.Count == 0) return 0;
            lastId = _itemsMirror[^1].Id;
            _itemsMirror.RemoveAt(_itemsMirror.Count - 1);
        }
        RemoveItem(lastId);
        return 1;
    }

    public int RecolorMatching(string newColorHex, string? colorHexFilter, AnnotationKind? kindFilter, string? textFilter)
    {
        string normNewColor = LabelLayoutEngine.TryParseColor(newColorHex) is { } pc
            ? $"#{pc.R:X2}{pc.G:X2}{pc.B:X2}" : newColorHex;
        var changed = new Dictionary<string, AnnotationItem>(StringComparer.OrdinalIgnoreCase);
        lock (_mirrorLock)
        {
            for (int idx = 0; idx < _itemsMirror.Count; idx++)
            {
                AnnotationItem item = _itemsMirror[idx];
                if (MatchesAnnotation(item, colorHexFilter, kindFilter, textFilter))
                {
                    var next = item with { AccentColor = normNewColor };
                    _itemsMirror[idx] = next;
                    changed[item.Id] = next;
                }
            }
        }
        if (changed.Count == 0) return 0;
        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
        {
            Dispatcher.BeginInvoke(() =>
            {
                for (int idx = 0; idx < _items.Count; idx++)
                {
                    if (changed.TryGetValue(_items[idx].Id, out AnnotationItem? repl))
                        _items[idx] = repl;
                }
                RedrawFrame();
            });
        }
        return changed.Count;
    }

    public string FormatActiveAnnotationsSummary()
    {
        lock (_mirrorLock)
        {
            if (_itemsMirror.Count == 0) return "";
            var persistent = _itemsMirror.Where(i => i.AutoFadeMs <= 0).Take(12).ToArray();
            if (persistent.Length == 0) return "";
            var parts = persistent.Select(i =>
                $"[{i.Id}] {i.AccentColor ?? "#F0F0F5"} {i.Kind}" + (string.IsNullOrWhiteSpace(i.Text) ? "" : $" \"{i.Text}\""));
            return "ACTIVE ANNOTATIONS (persistent until removed): " + string.Join("; ", parts);
        }
    }

    public AnnotationItem[] SnapshotAnnotations()
    {
        lock (_mirrorLock) return _itemsMirror.ToArray();
    }

    private static bool MatchesAnnotation(AnnotationItem item, string? colorHexFilter, AnnotationKind? kindFilter, string? textFilter)
    {
        if (kindFilter.HasValue && item.Kind != kindFilter.Value)
        {
            // Treat HighlightRect/RectOutline as interchangeable "box"/"rectangle"
            bool bothBox = kindFilter.Value is AnnotationKind.HighlightRect or AnnotationKind.RectOutline &&
                           item.Kind is AnnotationKind.HighlightRect or AnnotationKind.RectOutline;
            bool bothArrow = kindFilter.Value is AnnotationKind.Arrow or AnnotationKind.CurvedArrow &&
                             item.Kind is AnnotationKind.Arrow or AnnotationKind.CurvedArrow;
            if (!bothBox && !bothArrow) return false;
        }
        if (!string.IsNullOrWhiteSpace(colorHexFilter))
        {
            Color target = ParseColor(colorHexFilter, Colors.Transparent);
            Color actual = ParseColor(item.AccentColor, Color.FromRgb(0xF0, 0xF0, 0xF5));
            if (target.A > 0)
            {
                int dr = target.R - actual.R, dg = target.G - actual.G, db = target.B - actual.B;
                if (dr * dr + dg * dg + db * db > 140 * 140) return false;
            }
        }
        if (!string.IsNullOrWhiteSpace(textFilter))
        {
            string tf = textFilter.Trim();
            bool hitId = item.Id.Equals(tf, StringComparison.OrdinalIgnoreCase);
            bool hitText = item.Text?.Contains(tf, StringComparison.OrdinalIgnoreCase) == true;
            if (!hitId && !hitText) return false;
        }
        return true;
    }

    public void SetLiveLabels(IReadOnlyList<LiveLabelState> labels)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        // Fullscreen AnnotationOverlay hosts ONLY vector leader-line callouts; all labels/widgets
        // run in tight-bounded per-label FloatingLabelWindows so idle CPU/GPU is strictly 0%!
        var calloutsOnly = labels.Where(l => l.Kind == "callout").ToArray();
        Dispatcher.BeginInvoke(() =>
        {
            _liveLabels.Clear();
            _liveLabels.AddRange(calloutsOnly);
            bool needsAnim = calloutsOnly.Any(l => l.FadeStartTicks > 0);
            if (needsAnim) EnsureRenderLoop();
            if (calloutsOnly.Length > 0 && _trackedHwnd != 0)
            {
                if (_trackedWinBounds.IsEmpty) _trackedWinBounds = UiaGroundingEngine.GetWindowBounds(_trackedHwnd);
                AttachLocationHook(_trackedHwnd);
            }
            else if (calloutsOnly.Length == 0 && _items.Count == 0)
            {
                DetachLocationHook();
            }
            RedrawFrame();
        });
    }

    public void ClearAll()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        lock (_mirrorLock) _itemsMirror.Clear();
        Dispatcher.BeginInvoke(() =>
        {
            _items.Clear();
            _liveLabels.Clear();
            _ripples.Clear();
            _flashes.Clear();
            CloseNoteButtons();
            DetachLocationHook();
            StopRenderLoop();
            _host.Clear();
            _host.Visibility = Visibility.Collapsed;
            Hide();
            _cursorWin?.HideCursor();
        });
    }

    /// <summary>
    /// Explicit opt-in screenshot compositing (`capture_with_overlays=true`).
    /// Keeps WDA_EXCLUDEFROMCAPTURE on at all times for OCR/grounding isolation.
    /// </summary>
    public byte[]? CaptureWithLabelsCompositePng(ScreenCaptureEngine capture, IReadOnlyList<LiveLabelState> labels, ScreenRect? cropBounds, nint hintHwnd)
    {
        ScreenRect region = cropBounds is { IsEmpty: false } c ? c
            : (hintHwnd != 0 && ElementRefTable.IsWindowAlive(hintHwnd)
                ? ScreenCaptureEngine.GetClientScreenBounds(hintHwnd)
                : new ScreenRect(Forms.SystemInformation.VirtualScreen.Left, Forms.SystemInformation.VirtualScreen.Top,
                    Forms.SystemInformation.VirtualScreen.Width, Forms.SystemInformation.VirtualScreen.Height));
        CapturedFrame? frame = capture.CaptureScreenRect(region, hintHwnd);
        if (frame is null || frame.Width < 1 || frame.Height < 1) return null;

        byte[]? result = null;
        var done = new ManualResetEventSlim(false);
        Action draw = () =>
        {
            try
            {
                var dv = new DrawingVisual();
                using (DrawingContext dc = dv.RenderOpen())
                {
                    var bg = System.Windows.Media.Imaging.BitmapSource.Create(
                        frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null, frame.BgraPixels, frame.Width * 4);
                    dc.DrawImage(bg, new Rect(0, 0, frame.Width, frame.Height));
                    double dpi = hintHwnd != 0 ? UiaGroundingEngine.GetDpiScale(hintHwnd) : 1.0;
                    var shift = new Matrix(1, 0, 0, 1, 0, 0);
                    long now = Stopwatch.GetTimestamp();
                    foreach (LiveLabelState label in labels)
                        DrawLiveLabel(dc, label, region, shift, dpi, now, spawnCloseBtn: false);
                }
                var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(dv);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                using var ms = new MemoryStream();
                enc.Save(ms);
                result = ms.ToArray();
            }
            catch { }
            finally { done.Set(); }
        };
        if (Dispatcher.CheckAccess()) draw();
        else { Dispatcher.BeginInvoke(draw); done.Wait(2000); }
        return result;
    }

    /// <summary>
    /// No-op fullscreen aura removed by design (eliminates 44.6% CPU continuous WS_EX_LAYERED repaints).
    /// State feedback lives in the crisp shader-free capsule HUD and tiny AI cursor.
    /// </summary>
    public void SetLiveAura(HudState state, Forms.Screen? screen = null)
    {
        if (state is HudState.Hidden or HudState.Ready or HudState.Done or HudState.Error or HudState.Interrupted)
            HideAiCursor();
    }

    public void ShowAiCursor(int physX, int physY, string? caption = null, string? accentHex = null)
    {
        // True Codex-style OS cursor replacement: transform the main Windows cursor itself
        // instead of floating a second overlay arrow above the user's cursor!
        bool nativeSwapped = SystemCursorManager.Activate();
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        if (nativeSwapped)
        {
            Dispatcher.BeginInvoke(() => _cursorWin?.HideCursor());
            return;
        }
        Dispatcher.BeginInvoke(() =>
        {
            _cursorWin ??= new AiCursorWindow();
            _cursorWin.MoveTo(physX, physY, caption);
        });
    }

    public void SetAiCursorPressed(bool pressed)
    {
        if (SystemCursorManager.IsActive)
        {
            SystemCursorManager.SetPressed(pressed);
            return;
        }
        if (pressed && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            Dispatcher.BeginInvoke(() => _cursorWin?.PulseClick());
    }

    public void HideAiCursor()
    {
        // Keep the Codex OS cursor locked throughout active Live Call / task / routine pins!
        SystemCursorManager.ReleaseTransient();
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() => _cursorWin?.HideCursor());
    }

    public void EmitClickRipple(int physX, int physY, string? accentHex = null)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            long now = Stopwatch.GetTimestamp();
            _ripples.Add(new TransientRipple(physX, physY, now, 340));
            if (!SystemCursorManager.IsActive)
                _cursorWin?.PulseClick();
            EnsureRenderLoop();
            RedrawFrame();
        });
    }

    public void PulseTargetFrame(ScreenRect physBounds, string? caption = null, string? accentHex = null)
    {
        if (physBounds.IsEmpty || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            long now = Stopwatch.GetTimestamp();
            _flashes.Add(new TransientFlash(physBounds, caption, now, 420));
            EnsureRenderLoop();
            RedrawFrame();
        });
    }

    private void EnsureRenderLoop()
    {
        if (_renderLoopActive) return;
        _renderLoopActive = true;
        CompositionTarget.Rendering += OnRenderTick;
    }

    private void StopRenderLoop()
    {
        if (!_renderLoopActive) return;
        _renderLoopActive = false;
        CompositionTarget.Rendering -= OnRenderTick;
    }

    private void OnRenderTick(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        // Throttle fullscreen layered-window repaints cleanly to ~60 fps (16 ms) instead of 145+ Hz DWM churn,
        // except during ultra-short <= 250 ms animated flashes (e.g., 100 ms chess board arrows) for silkier frames.
        bool hasFastFade = _items.Any(it => it.AutoFadeMs is > 0 and <= 250);
        if (!hasFastFade && _lastRenderFrameTicks != 0 && ElapsedMs(_lastRenderFrameTicks, now) < 15.5)
            return;
        _lastRenderFrameTicks = now;

        _ripples.RemoveAll(r => ElapsedMs(r.StartTicks, now) >= r.DurationMs);
        _flashes.RemoveAll(f => ElapsedMs(f.StartTicks, now) >= f.DurationMs);
        int removedExpired = _items.RemoveAll(it => it.AutoFadeMs > 0 && it.CreatedTicks > 0 && ElapsedMs(it.CreatedTicks, now) >= it.AutoFadeMs);
        if (removedExpired > 0)
        {
            lock (_mirrorLock)
                _itemsMirror.RemoveAll(it => it.AutoFadeMs > 0 && it.CreatedTicks > 0 && ElapsedMs(it.CreatedTicks, now) >= it.AutoFadeMs);
            if (_items.Count == 0 && _liveLabels.Count == 0)
                DetachLocationHook();
        }
        bool keepAnimating = _ripples.Count > 0 || _flashes.Count > 0 ||
            _items.Any(it => (it.AutoFadeMs > 0 && it.CreatedTicks > 0) || (it.CreatedTicks > 0 && ElapsedMs(it.CreatedTicks, now) < 340)) ||
            _liveLabels.Any(l =>
            l.IsStreaming || l.WaitForReply || l.FadeStartTicks > 0 ||
            (l.ScaleFlashStartTicks > 0 && ElapsedMs(l.ScaleFlashStartTicks, now) < 680) ||
            (l.LastCheckAnimTicks > 0 && ElapsedMs(l.LastCheckAnimTicks, now) < 420));
        RedrawFrame();
        if (!keepAnimating)
        {
            _lastRenderFrameTicks = 0;
            StopRenderLoop();
        }
    }

    private void RedrawFrame()
    {
        if (_items.Count == 0 && _liveLabels.Count == 0 && _ripples.Count == 0 && _flashes.Count == 0)
        {
            CloseNoteButtons();
            DetachLocationHook();
            _host.Clear();
            StopRenderLoop();
            _host.Visibility = Visibility.Collapsed;
            if (IsVisible) Hide();
            return;
        }

        EnsureOverlayVisible();
        (ScreenRect virtualRect, Matrix fromDevice, Matrix toDevice, double dpiScale) = CurrentTransforms();
        long now = Stopwatch.GetTimestamp();
        _usedButtonIds.Clear();

        using DrawingContext dc = _host.BeginDraw();
        // 1. Render Skydive-style live labels, checklists, callouts, and confirm badges
        foreach (LiveLabelState label in _liveLabels)
            DrawLiveLabel(dc, label, virtualRect, fromDevice, dpiScale, now, spawnCloseBtn: true, toDevice: toDevice);

        // 2. Render Guide-mode & persistent multi-color live illustrations / annotations with animated ink reveal
        int stepBadge = 1;
        foreach (AnnotationItem item in _items)
        {
            double ageMs = item.CreatedTicks > 0 ? ElapsedMs(item.CreatedTicks, now) : 0;
            if (item.AutoFadeMs > 0 && item.CreatedTicks > 0 && ageMs >= item.AutoFadeMs)
                continue;

            Rect dip = PhysicalToOverlayDip(item.Bounds, virtualRect, fromDevice);
            Color accent = LabelLayoutEngine.TryParseColor(item.AccentColor) ?? ParseColor(item.AccentColor, Color.FromRgb(0x34, 0xC7, 0x59));
            double strokeW = Math.Clamp(item.StrokeWidth, 1.5, 10.0);
            var (accentBrush, softFill, cachedPen) = GetCachedAccent(accent);
            Pen pen = Math.Abs(strokeW - 2.6) < 0.35 ? cachedPen : FreezePen(accentBrush, strokeW);
            Pen haloPen = FreezePen(FreezeBrush(Color.FromArgb(0x6E, 0x05, 0x07, 0x0B)), strokeW + 3.4);
            double drawDurMs = item.AutoFadeMs > 0 ? Math.Clamp(item.AutoFadeMs * 0.45, 25.0, 310.0) : 310.0;
            double rawT = item.CreatedTicks > 0 ? Math.Clamp(ageMs / drawDurMs, 0.0, 1.0) : 1.0;
            double drawP = 1.0 - Math.Pow(1.0 - rawT, 3.0);
            bool pushedOpacity = false;
            if (item.AutoFadeMs > 0 && item.CreatedTicks > 0 && ageMs > drawDurMs)
            {
                double fadeFrac = Math.Clamp((ageMs - drawDurMs) / Math.Max(1.0, item.AutoFadeMs - drawDurMs), 0.0, 1.0);
                double fadeAlpha = Math.Clamp(1.0 - fadeFrac * fadeFrac, 0.0, 1.0);
                dc.PushOpacity(fadeAlpha);
                pushedOpacity = true;
            }
            int? badge = item.Id.StartsWith("guide_", StringComparison.Ordinal) ? stepBadge++ : null;

            switch (item.Kind)
            {
                case AnnotationKind.HighlightRect:
                    {
                        var r = new Rect(dip.Left - 4, dip.Top - 4, Math.Max(14, dip.Width + 8), Math.Max(14, dip.Height + 8));
                        if (drawP > 0.2) dc.DrawRoundedRectangle(softFill, null, r, 8, 8);
                        DrawAnimatedRectOutline(dc, r, haloPen, pen, drawP);
                        if (!string.IsNullOrWhiteSpace(item.Text) && drawP > 0.45)
                            DrawLabelPill(dc, item.Text, dip.Left, dip.Top - 34, dip.Bottom + 10, accent, badge, dpiScale, virtualRect, fromDevice);
                        break;
                    }
                case AnnotationKind.HighlightCircle:
                    {
                        double rx = Math.Max(20, dip.Width / 2 + 8);
                        double ry = Math.Max(20, dip.Height / 2 + 8);
                        Point center = new(dip.Left + dip.Width / 2, dip.Top + dip.Height / 2);
                        if (item.Filled && drawP > 0.35) dc.DrawEllipse(softFill, null, center, rx, ry);
                        DrawAnimatedEllipseArc(dc, center, rx, ry, haloPen, pen, drawP);
                        if (!string.IsNullOrWhiteSpace(item.Text) && drawP > 0.45)
                            DrawLabelPill(dc, item.Text, dip.Left, center.Y - ry - 32, center.Y + ry + 10, accent, badge, dpiScale, virtualRect, fromDevice);
                        break;
                    }
                case AnnotationKind.PointAt:
                    {
                        Point pt = new(dip.Left + dip.Width / 2, dip.Top + dip.Height / 2);
                        double pr = 13 * drawP;
                        dc.DrawEllipse(null, haloPen, pt, pr, pr);
                        dc.DrawEllipse(null, pen, pt, pr, pr);
                        dc.DrawEllipse(accentBrush, null, pt, 3.8 * drawP, 3.8 * drawP);
                        if (!string.IsNullOrWhiteSpace(item.Text) && drawP > 0.35)
                            DrawLabelPill(dc, item.Text, pt.X + 18, pt.Y - 12, pt.Y + 22, accent, badge, dpiScale, virtualRect, fromDevice);
                        break;
                    }
                case AnnotationKind.Arrow:
                    {
                        Point from = PhysicalPointToDip(item.FromX ?? item.Bounds.X, item.FromY ?? item.Bounds.Y, virtualRect, fromDevice);
                        Point to = PhysicalPointToDip(item.ToX ?? item.Bounds.Right, item.ToY ?? item.Bounds.Bottom, virtualRect, fromDevice);
                        Point curTo = new(from.X + (to.X - from.X) * drawP, from.Y + (to.Y - from.Y) * drawP);
                        dc.DrawLine(haloPen, from, curTo);
                        dc.DrawLine(pen, from, curTo);
                        if (drawP >= 0.72)
                            DrawArrowHead(dc, from, curTo, accentBrush);
                        if (!string.IsNullOrWhiteSpace(item.Text) && drawP > 0.45)
                            DrawLabelPill(dc, item.Text, (from.X + to.X) / 2 - 40, (from.Y + to.Y) / 2 - 28, Math.Max(from.Y, to.Y) + 12, accent, badge, dpiScale, virtualRect, fromDevice);
                        break;
                    }
                case AnnotationKind.CurvedArrow:
                    {
                        Point from = PhysicalPointToDip(item.FromX ?? item.Bounds.X, item.FromY ?? item.Bounds.Y, virtualRect, fromDevice);
                        Point to = PhysicalPointToDip(item.ToX ?? item.Bounds.Right, item.ToY ?? item.Bounds.Bottom, virtualRect, fromDevice);
                        Vector chord = to - from;
                        double len = Math.Max(1.0, chord.Length);
                        Vector perp = new(-chord.Y / len, chord.X / len);
                        Point mid = new((from.X + to.X) / 2, (from.Y + to.Y) / 2);
                        Point ctrl = mid + perp * Math.Clamp(len * 0.24, 20, 95);
                        var geo = BuildPartialQuadratic(from, ctrl, to, drawP, out Point headFrom, out Point headTo);
                        dc.DrawGeometry(null, haloPen, geo);
                        dc.DrawGeometry(null, pen, geo);
                        if (drawP >= 0.72)
                            DrawArrowHead(dc, headFrom, headTo, accentBrush);
                        if (!string.IsNullOrWhiteSpace(item.Text) && drawP > 0.45)
                            DrawLabelPill(dc, item.Text, ctrl.X - 36, ctrl.Y - 24, ctrl.Y + 14, accent, badge, dpiScale, virtualRect, fromDevice);
                        break;
                    }
                case AnnotationKind.Line:
                    {
                        Point from = PhysicalPointToDip(item.FromX ?? item.Bounds.X, item.FromY ?? item.Bounds.CenterY, virtualRect, fromDevice);
                        Point to = PhysicalPointToDip(item.ToX ?? item.Bounds.Right, item.ToY ?? item.Bounds.CenterY, virtualRect, fromDevice);
                        Point curTo = new(from.X + (to.X - from.X) * drawP, from.Y + (to.Y - from.Y) * drawP);
                        dc.DrawLine(haloPen, from, curTo);
                        dc.DrawLine(pen, from, curTo);
                        if (!string.IsNullOrWhiteSpace(item.Text) && drawP > 0.45)
                            DrawLabelPill(dc, item.Text, (from.X + to.X) / 2 - 36, (from.Y + to.Y) / 2 - 28, Math.Max(from.Y, to.Y) + 12, accent, badge, dpiScale, virtualRect, fromDevice);
                        break;
                    }
                case AnnotationKind.Underline:
                    {
                        double y = dip.Bottom + 4;
                        double x0 = dip.Left;
                        double x1 = x0 + Math.Max(24, dip.Width) * drawP;
                        dc.DrawLine(haloPen, new Point(x0, y), new Point(x1, y));
                        dc.DrawLine(pen, new Point(x0, y), new Point(x1, y));
                        if (!string.IsNullOrWhiteSpace(item.Text) && drawP > 0.45)
                            DrawLabelPill(dc, item.Text, x0, y + 8, y + 8, accent, badge, dpiScale, virtualRect, fromDevice);
                        break;
                    }
                case AnnotationKind.Bracket:
                    {
                        double bx = dip.Left;
                        double topY = dip.Top;
                        double botY = dip.Top + Math.Max(32, dip.Height) * drawP;
                        double midY = (topY + botY) / 2;
                        double bw = Math.Clamp((botY - topY) * 0.14, 10, 22);
                        var bg = new StreamGeometry();
                        using (StreamGeometryContext g = bg.Open())
                        {
                            g.BeginFigure(new Point(bx + bw, topY), false, false);
                            g.QuadraticBezierTo(new Point(bx, topY), new Point(bx, topY + (midY - topY) * 0.35), true, false);
                            g.LineTo(new Point(bx, midY - bw * 0.3), true, false);
                            g.QuadraticBezierTo(new Point(bx, midY), new Point(bx - bw * 0.65, midY), true, false);
                            g.QuadraticBezierTo(new Point(bx, midY), new Point(bx, midY + bw * 0.3), true, false);
                            g.LineTo(new Point(bx, botY - (botY - midY) * 0.35), true, false);
                            g.QuadraticBezierTo(new Point(bx, botY), new Point(bx + bw, botY), true, false);
                        }
                        bg.Freeze();
                        dc.DrawGeometry(null, haloPen, bg);
                        dc.DrawGeometry(null, pen, bg);
                        if (!string.IsNullOrWhiteSpace(item.Text) && drawP > 0.45)
                            DrawLabelPill(dc, item.Text, bx - 140, midY - 12, midY - 12, accent, badge, dpiScale, virtualRect, fromDevice);
                        break;
                    }
                case AnnotationKind.Star:
                    {
                        Point sc = new(dip.Left + dip.Width / 2, dip.Top + dip.Height / 2);
                        double outerR = Math.Max(18, Math.Min(dip.Width, dip.Height) * 0.48) * (0.45 + 0.55 * drawP);
                        double innerR = outerR * 0.44;
                        var sg = new StreamGeometry();
                        using (StreamGeometryContext g = sg.Open())
                        {
                            for (int si = 0; si < 10; si++)
                            {
                                double ang = -Math.PI / 2 + si * Math.PI / 5.0;
                                double rad = si % 2 == 0 ? outerR : innerR;
                                Point p = new(sc.X + Math.Cos(ang) * rad, sc.Y + Math.Sin(ang) * rad);
                                if (si == 0) g.BeginFigure(p, true, true);
                                else g.LineTo(p, true, true);
                            }
                        }
                        sg.Freeze();
                        dc.DrawGeometry(item.Filled ? softFill : FreezeBrush(Color.FromArgb(0x42, accent.R, accent.G, accent.B)), haloPen, sg);
                        dc.DrawGeometry(null, pen, sg);
                        if (!string.IsNullOrWhiteSpace(item.Text) && drawP > 0.45)
                            DrawLabelPill(dc, item.Text, sc.X - 36, sc.Y + outerR + 8, sc.Y + outerR + 8, accent, badge, dpiScale, virtualRect, fromDevice);
                        break;
                    }
                case AnnotationKind.Text:
                    {
                        if (!string.IsNullOrWhiteSpace(item.Text))
                        {
                            double tAlpha = drawP;
                            dc.PushOpacity(tAlpha);
                            DrawLabelPill(dc, item.Text, dip.Left, dip.Top, dip.Top, accent, null, dpiScale, virtualRect, fromDevice);
                            dc.Pop();
                        }
                        break;
                    }
                case AnnotationKind.Note:
                    DrawNoteWithCloseButton(dc, item, dip, virtualRect, toDevice, accent, dpiScale);
                    break;
                case AnnotationKind.NumberedPath:
                    DrawNumberedPath(dc, item, virtualRect, fromDevice, accent, dpiScale);
                    break;
                case AnnotationKind.RectOutline:
                    {
                        var rr = new Rect(dip.Left, dip.Top, Math.Max(12, dip.Width), Math.Max(12, dip.Height));
                        if (item.Filled && drawP > 0.35) dc.DrawRoundedRectangle(softFill, null, rr, 6, 6);
                        DrawAnimatedRectOutline(dc, rr, haloPen, pen, drawP);
                        if (!string.IsNullOrWhiteSpace(item.Text) && drawP > 0.45)
                            DrawLabelPill(dc, item.Text, rr.Left, rr.Top - 32, rr.Bottom + 10, accent, badge, dpiScale, virtualRect, fromDevice);
                        break;
                    }
                case AnnotationKind.Freehand:
                    if (item.PathPoints is { Length: > 1 } fpts)
                    {
                        int count = Math.Max(2, (int)Math.Ceiling(fpts.Length * drawP));
                        var fGeo = new StreamGeometry();
                        using (StreamGeometryContext g = fGeo.Open())
                        {
                            Point p0 = PhysicalPointToDip(fpts[0].X, fpts[0].Y, virtualRect, fromDevice);
                            g.BeginFigure(p0, false, false);
                            for (int fi = 1; fi < count; fi++)
                            {
                                Point pCur = PhysicalPointToDip(fpts[fi].X, fpts[fi].Y, virtualRect, fromDevice);
                                if (fi + 1 < count)
                                {
                                    Point pNext = PhysicalPointToDip(fpts[fi + 1].X, fpts[fi + 1].Y, virtualRect, fromDevice);
                                    g.QuadraticBezierTo(pCur, new Point((pCur.X + pNext.X) / 2, (pCur.Y + pNext.Y) / 2), true, true);
                                }
                                else
                                {
                                    g.LineTo(pCur, true, true);
                                }
                            }
                        }
                        fGeo.Freeze();
                        dc.DrawGeometry(null, haloPen, fGeo);
                        dc.DrawGeometry(null, pen, fGeo);
                    }
                    break;
                case AnnotationKind.Checkmark:
                    {
                        Point cc = new(dip.Left + dip.Width / 2, dip.Top + dip.Height / 2);
                        double s = Math.Max(14, Math.Min(dip.Width, dip.Height) * 0.44) * (0.6 + 0.4 * drawP);
                        var ck = new StreamGeometry();
                        using (StreamGeometryContext g = ck.Open())
                        {
                            g.BeginFigure(new Point(cc.X - s * 0.8, cc.Y), false, false);
                            g.LineTo(new Point(cc.X - s * 0.15, cc.Y + s * 0.65), true, false);
                            g.LineTo(new Point(cc.X + s * 0.9, cc.Y - s * 0.65), true, false);
                        }
                        ck.Freeze();
                        dc.DrawGeometry(null, haloPen, ck);
                        dc.DrawGeometry(null, pen, ck);
                        if (!string.IsNullOrWhiteSpace(item.Text) && drawP > 0.45)
                            DrawLabelPill(dc, item.Text, cc.X + s + 10, cc.Y - 12, cc.Y + 12, accent, badge, dpiScale, virtualRect, fromDevice);
                        break;
                    }
                case AnnotationKind.Cross:
                    {
                        Point xc = new(dip.Left + dip.Width / 2, dip.Top + dip.Height / 2);
                        double s = Math.Max(14, Math.Min(dip.Width, dip.Height) * 0.38) * (0.6 + 0.4 * drawP);
                        dc.DrawLine(haloPen, new Point(xc.X - s, xc.Y - s), new Point(xc.X + s, xc.Y + s));
                        dc.DrawLine(haloPen, new Point(xc.X + s, xc.Y - s), new Point(xc.X - s, xc.Y + s));
                        dc.DrawLine(pen, new Point(xc.X - s, xc.Y - s), new Point(xc.X + s, xc.Y + s));
                        dc.DrawLine(pen, new Point(xc.X + s, xc.Y - s), new Point(xc.X - s, xc.Y + s));
                        if (!string.IsNullOrWhiteSpace(item.Text) && drawP > 0.45)
                            DrawLabelPill(dc, item.Text, xc.X + s + 10, xc.Y - 12, xc.Y + 12, accent, badge, dpiScale, virtualRect, fromDevice);
                        break;
                    }
            }
            if (pushedOpacity) dc.Pop();
        }

        // Transient target highlight flashes
        foreach (TransientFlash f in _flashes)
        {
            double t = Math.Clamp(ElapsedMs(f.StartTicks, now) / f.DurationMs, 0, 1);
            double alpha = 1.0 - t * t;
            Rect dip = PhysicalToOverlayDip(f.Bounds, virtualRect, fromDevice);
            var r = new Rect(dip.Left - 3, dip.Top - 3, Math.Max(12, dip.Width + 6), Math.Max(12, dip.Height + 6));
            Brush stroke = FreezeBrush(Color.FromArgb((byte)(220 * alpha), 0xE8, 0xEA, 0xED));
            Brush fill = FreezeBrush(Color.FromArgb((byte)(28 * alpha), 0xE8, 0xEA, 0xED));
            dc.DrawRoundedRectangle(fill, FreezePen(stroke, 2.0), r, 6, 6);
        }

        // Transient click ripples
        foreach (TransientRipple rp in _ripples)
        {
            double t = Math.Clamp(ElapsedMs(rp.StartTicks, now) / rp.DurationMs, 0, 1);
            double ease = 1 - Math.Pow(1 - t, 3);
            double rad = 6 + ease * 26;
            double alpha = 1.0 - ease;
            Point p = PhysicalPointToDip(rp.PhysX, rp.PhysY, virtualRect, fromDevice);
            Pen rPen = FreezePen(FreezeBrush(Color.FromArgb((byte)(230 * alpha), 0xFF, 0xFF, 0xFF)), 2.2);
            Brush rFill = FreezeBrush(Color.FromArgb((byte)(44 * alpha), 0xFF, 0xFF, 0xFF));
            dc.DrawEllipse(rFill, rPen, p, rad, rad);
        }

        // Remove only dismiss X chips whose owning card/checklist disappeared (deferred out of OnRenderTick!).
        foreach (string staleId in _closeButtons.Keys.Where(k => !_usedButtonIds.Contains(k)).ToArray())
        {
            var stale = _closeButtons[staleId];
            _closeButtons.Remove(staleId);
            _pendingButtonIds.Remove(staleId);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => { try { stale.Win.Close(); } catch { } });
        }
    }

    private void DrawLiveLabel(
        DrawingContext dc,
        LiveLabelState label,
        ScreenRect virtualRect,
        Matrix fromDevice,
        double dpiScale,
        long now,
        bool spawnCloseBtn,
        Matrix toDevice = default)
    {
        double opacity = label.Opacity;
        if (label.FadeStartTicks > 0)
            opacity *= Math.Clamp(1.0 - ElapsedMs(label.FadeStartTicks, now) / 220.0, 0.0, 1.0);
        if (opacity <= 0.02) return;

        bool pushedOpacity = opacity < 0.99;
        if (pushedOpacity) dc.PushOpacity(opacity);

        try
        {
            if (label.Kind == "callout" && label.Callouts is { Length: > 0 } callouts)
            {
                DrawCallouts(dc, callouts, virtualRect, fromDevice, dpiScale);
                return;
            }

            Rect dip = PhysicalToOverlayDip(label.Bounds, virtualRect, fromDevice);
            if (dip.Width < 20 || dip.Height < 14) return;

            Color? customColor = LabelLayoutEngine.TryParseColor(label.ColorHex);
            bool darkBg = label.ResolvedDarkBackdrop;
            Color defaultInk = darkBg ? Color.FromRgb(0xF5, 0xF5, 0xF7) : Color.FromRgb(0x11, 0x11, 0x14);
            Brush inkBrush = FreezeBrush(customColor ?? defaultInk);

            if (label.Kind == "checklist" && label.Items is { Length: > 0 } items)
            {
                DrawChecklistCard(dc, label, dip, items, darkBg, dpiScale, now, spawnCloseBtn, virtualRect, toDevice);
                return;
            }

            // Streaming / Waiting circular typing dot (pulsing subtly like Skydive ●)
            bool showDot = label.IsStreaming || label.WaitForReply;
            double dotPulse = showDot ? 0.50 + 0.50 * Math.Abs(Math.Sin(ElapsedMs(0, now % (Stopwatch.Frequency * 100)) / 260.0)) : 1.0;

            double clampedScale = Math.Clamp(label.Scale, 0.7, 4.5);
            if (label.Style == LabelStyle.ConfirmBadge)
            {
                Brush bg = FreezeBrush(Color.FromArgb(245, 0x14, 0x14, 0x18));
                Pen pen = FreezePen(FreezeBrush(Color.FromArgb(220, 0x34, 0xC7, 0x59)), 1.3);
                dc.DrawRoundedRectangle(bg, pen, dip, 10, 10);
                var ft = new FormattedText(label.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    UiTypeface, 11.5, AccentWhiteBrush, dpiScale) { MaxTextWidth = Math.Max(60, dip.Width - 18) };
                dc.DrawText(ft, new Point(dip.Left + 10, dip.Top + (dip.Height - ft.Height) / 2));
                return;
            }

            if (label.Style == LabelStyle.Pill)
            {
                Brush bg = darkBg ? FreezeBrush(Color.FromArgb(242, 0x0C, 0x0C, 0x10)) : FreezeBrush(Color.FromArgb(242, 0xF6, 0xF6, 0xFA));
                Pen border = FreezePen(FreezeBrush(customColor.HasValue
                    ? Color.FromArgb(210, customColor.Value.R, customColor.Value.G, customColor.Value.B)
                    : (darkBg ? Color.FromArgb(140, 0xFF, 0xFF, 0xFF) : Color.FromArgb(75, 0x00, 0x00, 0x00))), 1.1);
                dc.DrawRoundedRectangle(bg, border, dip, Math.Min(dip.Height / 2, 22), Math.Min(dip.Height / 2, 22));
                var ft = new FormattedText(label.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    UiTypeface, 13.5 * clampedScale, inkBrush, dpiScale) { MaxTextWidth = Math.Max(40, dip.Width - (showDot ? 36 : 24)) };
                double tx = dip.Left + 14 * Math.Min(1.5, clampedScale);
                double ty = dip.Top + (dip.Height - ft.Height) / 2;
                dc.DrawText(ft, new Point(tx, ty));
                if (showDot)
                {
                    Brush dotB = FreezeBrush(Color.FromArgb((byte)(255 * dotPulse), (customColor ?? defaultInk).R, (customColor ?? defaultInk).G, (customColor ?? defaultInk).B));
                    dc.DrawEllipse(dotB, null, new Point(Math.Min(dip.Right - 11, tx + ft.Width + 10), dip.Top + dip.Height / 2), 3.6, 3.6);
                }
            }
            else if (label.Style == LabelStyle.Plain)
            {
                // Surface-blended borderless typography directly over clean app whitespace (subtle micro-halo for edge clarity).
                var ft = new FormattedText(label.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    UiTypeface, 14.0 * clampedScale, inkBrush, dpiScale) { MaxTextWidth = Math.Max(40, dip.Width - 12) };
                dc.DrawText(ft, new Point(dip.Left + 4, dip.Top + (dip.Height - ft.Height) / 2));
                if (showDot)
                {
                    Color dcColor = customColor ?? defaultInk;
                    Brush dotB = FreezeBrush(Color.FromArgb((byte)(255 * dotPulse), dcColor.R, dcColor.G, dcColor.B));
                    dc.DrawEllipse(dotB, null, new Point(dip.Left + 4 + ft.Width + 10, dip.Top + dip.Height / 2), 4.0, 4.0);
                }
            }
            else // LabelStyle.Card (frosted translucent rounded card with dismiss X)
            {
                Brush bg = darkBg ? FreezeBrush(Color.FromArgb(228, 0x11, 0x11, 0x15)) : FreezeBrush(Color.FromArgb(232, 0xF7, 0xF7, 0xFA));
                Pen border = FreezePen(FreezeBrush(customColor.HasValue
                    ? Color.FromArgb(200, customColor.Value.R, customColor.Value.G, customColor.Value.B)
                    : (darkBg ? Color.FromArgb(115, 0xFF, 0xFF, 0xFF) : Color.FromArgb(60, 0x00, 0x00, 0x00))), 1.0);
                dc.DrawRoundedRectangle(bg, border, dip, 12, 12);
                var ft = new FormattedText(label.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    UiTypeface, 12.8 * clampedScale, inkBrush, dpiScale) { MaxTextWidth = Math.Max(50, dip.Width - 36) };
                dc.DrawText(ft, new Point(dip.Left + 12, dip.Top + 10));
                if (showDot)
                {
                    Color dcColor = customColor ?? defaultInk;
                    dc.DrawEllipse(FreezeBrush(Color.FromArgb((byte)(255 * dotPulse), dcColor.R, dcColor.G, dcColor.B)),
                        null, new Point(Math.Min(dip.Right - 24, dip.Left + 16 + ft.Width + 8), dip.Top + 10 + ft.Height / 2), 3.6, 3.6);
                }
                if (spawnCloseBtn)
                    SpawnDismissButton(label.Id, dip, virtualRect, toDevice, () => LabelDismissedByUser?.Invoke(label.Id));
            }

            // Brief crisp dashed bounding-box flash when scaling or moving an existing label (Skydive style!)
            if (label.ScaleFlashStartTicks > 0)
            {
                double elapsed = ElapsedMs(label.ScaleFlashStartTicks, now);
                if (elapsed < 650)
                {
                    double a = 1.0 - elapsed / 650.0;
                    var dashPen = new Pen(FreezeBrush(Color.FromArgb((byte)(210 * a), 0xF5, 0xF5, 0xF7)), 1.3)
                    {
                        DashStyle = new DashStyle([4, 3], 0),
                    };
                    dashPen.Freeze();
                    var flashRect = new Rect(dip.Left - 4, dip.Top - 4, dip.Width + 8, dip.Height + 8);
                    dc.DrawRoundedRectangle(null, dashPen, flashRect, 10, 10);
                }
            }
        }
        finally
        {
            if (pushedOpacity) dc.Pop();
        }
    }

    private void DrawChecklistCard(
        DrawingContext dc,
        LiveLabelState label,
        Rect dip,
        string[] items,
        bool darkBg,
        double dpiScale,
        long now,
        bool spawnCloseBtn,
        ScreenRect virtualRect,
        Matrix toDevice)
    {
        Brush bg = darkBg ? FreezeBrush(Color.FromArgb(234, 0x10, 0x10, 0x14)) : FreezeBrush(Color.FromArgb(236, 0xF7, 0xF7, 0xFA));
        Pen border = FreezePen(FreezeBrush(darkBg ? Color.FromArgb(120, 0xFF, 0xFF, 0xFF) : Color.FromArgb(60, 0x00, 0x00, 0x00)), 1.0);
        Brush ink = darkBg ? AccentWhiteBrush : AccentDarkBrush;
        Brush muted = FreezeBrush(darkBg ? Color.FromArgb(170, 0xD0, 0xD0, 0xDA) : Color.FromArgb(170, 0x44, 0x44, 0x50));
        Brush green = FreezeBrush(Color.FromRgb(0x34, 0xC7, 0x59));

        dc.DrawRoundedRectangle(bg, border, dip, 12, 12);
        double y = dip.Top + 10;
        if (!string.IsNullOrWhiteSpace(label.Text))
        {
            var titleFt = new FormattedText(label.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                UiTypeface, 12.8, ink, dpiScale) { MaxTextWidth = Math.Max(60, dip.Width - 38) };
            dc.DrawText(titleFt, new Point(dip.Left + 12, y));
            y += titleFt.Height + 8;
        }

        var checkedSet = new HashSet<int>(label.CheckedIndices ?? []);
        for (int i = 0; i < items.Length; i++)
        {
            bool isDone = checkedSet.Contains(i);
            Point boxCenter = new(dip.Left + 20, y + 8.5);
            if (isDone)
            {
                double pop = (label.LastCheckedItem == i && label.LastCheckAnimTicks > 0)
                    ? 1.0 + 0.25 * Math.Max(0, 1.0 - ElapsedMs(label.LastCheckAnimTicks, now) / 360.0) : 1.0;
                dc.DrawEllipse(green, null, boxCenter, 7.0 * pop, 7.0 * pop);
                var ck = new StreamGeometry();
                using (StreamGeometryContext g = ck.Open())
                {
                    g.BeginFigure(new Point(boxCenter.X - 3.2, boxCenter.Y + 0.2), false, false);
                    g.LineTo(new Point(boxCenter.X - 0.8, boxCenter.Y + 2.8), true, false);
                    g.LineTo(new Point(boxCenter.X + 3.4, boxCenter.Y - 2.4), true, false);
                }
                ck.Freeze();
                dc.DrawGeometry(null, FreezePen(AccentDarkBrush, 1.8), ck);
            }
            else
            {
                dc.DrawEllipse(null, FreezePen(muted, 1.3), boxCenter, 6.5, 6.5);
            }

            var itemFt = new FormattedText(items[i], CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                UiTypeface, 11.8, isDone ? muted : ink, dpiScale) { MaxTextWidth = Math.Max(50, dip.Width - 42) };
            dc.DrawText(itemFt, new Point(dip.Left + 34, y));
            if (isDone)
                dc.DrawLine(FreezePen(muted, 1.0), new Point(dip.Left + 34, y + itemFt.Height * 0.55), new Point(dip.Left + 34 + itemFt.Width, y + itemFt.Height * 0.55));
            y += Math.Max(22, itemFt.Height + 7);
        }

        if (spawnCloseBtn)
            SpawnDismissButton(label.Id, dip, virtualRect, toDevice, () => LabelDismissedByUser?.Invoke(label.Id));
    }

    private void DrawCallouts(DrawingContext dc, CalloutEntry[] callouts, ScreenRect virtualRect, Matrix fromDevice, double dpiScale)
    {
        Pen linePen = FreezePen(FreezeBrush(Color.FromArgb(205, 0xE8, 0xEA, 0xED)), 1.5);
        Brush dotBrush = AccentWhiteBrush;
        Brush bg = FreezeBrush(Color.FromArgb(234, 0x10, 0x10, 0x14));
        Pen border = FreezePen(FreezeBrush(Color.FromArgb(130, 0xFF, 0xFF, 0xFF)), 1.0);

        foreach (CalloutEntry c in callouts)
        {
            Rect lRect = PhysicalToOverlayDip(c.LabelBounds, virtualRect, fromDevice);
            dc.DrawRoundedRectangle(bg, border, lRect, 10, 10);
            var ft = new FormattedText(c.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                UiTypeface, 11.5, AccentWhiteBrush, dpiScale) { MaxTextWidth = Math.Max(40, lRect.Width - 18) };
            dc.DrawText(ft, new Point(lRect.Left + 10, lRect.Top + (lRect.Height - ft.Height) / 2));

            if (!c.TargetBounds.IsEmpty)
            {
                Rect tRect = PhysicalToOverlayDip(c.TargetBounds, virtualRect, fromDevice);
                bool labelOnRight = lRect.Left > tRect.Right;
                Point start = new(labelOnRight ? lRect.Left : lRect.Right, lRect.Top + lRect.Height / 2);
                Point end = new(labelOnRight ? tRect.Right + 2 : tRect.Left - 2, tRect.Top + tRect.Height / 2);
                double dx = Math.Abs(end.X - start.X) * 0.45;
                Point c1 = new(start.X + (labelOnRight ? -dx : dx), start.Y);
                Point c2 = new(end.X + (labelOnRight ? dx : -dx), end.Y);

                var geo = new StreamGeometry();
                using (StreamGeometryContext g = geo.Open())
                {
                    g.BeginFigure(start, false, false);
                    g.BezierTo(c1, c2, end, true, false);
                }
                geo.Freeze();
                dc.DrawGeometry(null, linePen, geo);
                dc.DrawEllipse(dotBrush, null, end, 4.0, 4.0);
                dc.DrawEllipse(AccentDarkBrush, null, end, 1.5, 1.5);
            }
        }
    }

    private void SpawnDismissButton(string id, Rect dipRect, ScreenRect virtualRect, Matrix toDevice, Action onClose)
    {
        _usedButtonIds.Add(id);
        Point btnPhys = toDevice.Transform(new Point(dipRect.Right - 22, dipRect.Top + 5));
        int px = virtualRect.X + (int)Math.Round(btnPhys.X);
        int py = virtualRect.Y + (int)Math.Round(btnPhys.Y);

        if (_closeButtons.TryGetValue(id, out var existing))
        {
            if (existing.LastX != px || existing.LastY != py)
            {
                SetWindowPos(existing.Hwnd, new nint(-1), px, py, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                _closeButtons[id] = existing with { LastX = px, LastY = py, OnClose = onClose };
            }
            return;
        }

        // Defer Window creation out of OnRenderTick/MediaContext.Resize so WPF never throws re-entrant Win32Exception!
        if (!_pendingButtonIds.Add(id)) return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
        {
            try
            {
                if (!_pendingButtonIds.Remove(id) || _closeButtons.ContainsKey(id) || !_usedButtonIds.Contains(id)) return;
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

                var closeBtn = new Button
                {
                    Content = "×",
                    Width = 18,
                    Height = 18,
                    FontSize = 11.5,
                    Padding = new Thickness(0, -1, 0, 0),
                    Foreground = AccentWhiteBrush,
                    Background = FreezeBrush(Color.FromArgb(225, 0x26, 0x26, 0x2C)),
                    BorderThickness = new Thickness(0),
                    Cursor = System.Windows.Input.Cursors.Hand,
                };
                closeBtn.Click += (_, _) =>
                {
                    if (_closeButtons.TryGetValue(id, out var cur)) cur.OnClose();
                };

                var mini = new Window
                {
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    AllowsTransparency = true,
                    Background = Brushes.Transparent,
                    Topmost = true,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Width = 18,
                    Height = 18,
                    Content = closeBtn,
                };
                nint mh = 0;
                mini.SourceInitialized += (_, _) =>
                {
                    mh = new WindowInteropHelper(mini).Handle;
                    int ex = GetWindowLong(mh, GWL_EXSTYLE);
                    SetWindowLong(mh, GWL_EXSTYLE, (ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST) & ~WS_EX_TRANSPARENT);
                    ScreenCaptureEngine.ExcludeWindowFromCapture(mh);
                };
                mini.Show();
                if (mh == 0) mh = new WindowInteropHelper(mini).Handle;
                SetWindowPos(mh, new nint(-1), px, py, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                _closeButtons[id] = (mini, mh, px, py, onClose);
            }
            catch { _pendingButtonIds.Remove(id); }
        });
    }

    private static void DrawArrow(DrawingContext dc, Point from, Point to, Pen pen, Brush headBrush)
    {
        dc.DrawLine(pen, from, to);
        double angle = Math.Atan2(to.Y - from.Y, to.X - from.X);
        const double len = 12;
        Point p1 = new(to.X - len * Math.Cos(angle - 0.44), to.Y - len * Math.Sin(angle - 0.44));
        Point p2 = new(to.X - len * Math.Cos(angle + 0.44), to.Y - len * Math.Sin(angle + 0.44));
        var geo = new StreamGeometry();
        using (StreamGeometryContext g = geo.Open())
        {
            g.BeginFigure(to, true, true);
            g.LineTo(p1, true, false);
            g.LineTo(p2, true, false);
        }
        geo.Freeze();
        dc.DrawGeometry(headBrush, null, geo);
    }

    private void DrawLabelPill(DrawingContext dc, string text, double left, double preferredTop, double fallbackBelowTop,
        Color accent, int? badge, double dpiScale, ScreenRect virtualRect, Matrix fromDevice)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            UiTypeface, 11.5, AccentWhiteBrush, dpiScale) { MaxTextWidth = 340 };
        double padL = badge.HasValue ? 28 : 10;
        double w = ft.Width + padL + 12;
        double h = Math.Max(24, ft.Height + 8);
        Rect viewDip = PhysicalToOverlayDip(virtualRect, virtualRect, fromDevice);
        double clampedLeft = Math.Clamp(left, 6, Math.Max(6, viewDip.Width - w - 6));
        double top = preferredTop >= 6 ? preferredTop : fallbackBelowTop;
        top = Math.Clamp(top, 6, Math.Max(6, viewDip.Height - h - 6));
        var rect = new Rect(clampedLeft, top, w, h);

        // Never draw Guide step pills underneath or overlapping the floating Computer Use capsule / Steer strip!
        if (GetHudAvoidRect?.Invoke() is { IsEmpty: false } hudPhys)
        {
            Rect hudDip = PhysicalToOverlayDip(hudPhys, virtualRect, fromDevice);
            hudDip.Inflate(8, 8);
            if (rect.IntersectsWith(hudDip))
            {
                double belowHud = hudDip.Bottom + 10;
                double belowTarget = Math.Max(belowHud, fallbackBelowTop);
                rect = new Rect(clampedLeft, Math.Clamp(belowTarget, 6, Math.Max(6, viewDip.Height - h - 6)), w, h);
                if (rect.IntersectsWith(hudDip))
                {
                    double rightSide = hudDip.Right + 10;
                    double altLeft = rightSide + w <= viewDip.Width - 6 ? rightSide : Math.Max(6, hudDip.Left - w - 10);
                    rect = new Rect(altLeft, rect.Top, w, h);
                }
            }
        }

        dc.DrawRoundedRectangle(CardBgBrush, FreezePen(FreezeBrush(Color.FromArgb(195, accent.R, accent.G, accent.B)), 1.0), rect, 12, 12);

        if (badge.HasValue)
        {
            Point bc = new(rect.Left + 13, rect.Top + h / 2);
            dc.DrawEllipse(FreezeBrush(accent), null, bc, 8.5, 8.5);
            var bt = new FormattedText(badge.Value.ToString(), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                UiTypeface, 10, AccentDarkBrush, dpiScale);
            dc.DrawText(bt, new Point(bc.X - bt.Width / 2, bc.Y - bt.Height / 2));
        }
        dc.DrawText(ft, new Point(rect.Left + padL, rect.Top + (h - ft.Height) / 2));
    }

    private void DrawNoteWithCloseButton(DrawingContext dc, AnnotationItem item, Rect dipRect,
        ScreenRect virtualRect, Matrix toDevice, Color accent, double dpiScale)
    {
        string text = item.Text ?? "";
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            UiTypeface, 12, AccentWhiteBrush, dpiScale) { MaxTextWidth = 260 };
        double w = Math.Max(100, ft.Width + 40);
        double h = Math.Max(30, ft.Height + 14);
        var rect = new Rect(Math.Max(6, dipRect.Left), Math.Max(6, dipRect.Top), w, h);
        dc.DrawRoundedRectangle(CardBgBrush, FreezePen(FreezeBrush(Color.FromArgb(200, accent.R, accent.G, accent.B)), 1.1), rect, 12, 12);
        dc.DrawText(ft, new Point(rect.Left + 12, rect.Top + 7));

        // Tiny clickable X chip mapped in exact monitor physical coordinates so desktop clicks never trap!
        SpawnDismissButton(item.Id, rect, virtualRect, toDevice, () => RemoveItem(item.Id));
    }

    private (Brush Solid, Brush SoftFill, Pen StrokePen) GetCachedAccent(Color accent)
    {
        uint key = ((uint)accent.A << 24) | ((uint)accent.R << 16) | ((uint)accent.G << 8) | accent.B;
        if (_accentCache.TryGetValue(key, out var cached)) return cached;
        Brush solid = FreezeBrush(accent);
        Brush soft = FreezeBrush(Color.FromArgb(24, accent.R, accent.G, accent.B));
        Pen pen = FreezePen(solid, 2.2);
        var entry = (solid, soft, pen);
        if (_accentCache.Count > 32) _accentCache.Clear();
        _accentCache[key] = entry;
        return entry;
    }

    private void EnsureOverlayVisible()
    {
        Drawing.Rectangle v = Forms.SystemInformation.VirtualScreen;
        if (_host.Visibility != Visibility.Visible)
            _host.Visibility = Visibility.Visible;
        if (!IsVisible)
        {
            Show();
            _boundsInitialized = false;
        }
        if (_hwnd == 0) _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd != 0 && (!_boundsInitialized || _lastVirtX != v.Left || _lastVirtY != v.Top ||
                           _lastVirtW != v.Width || _lastVirtH != v.Height))
        {
            SetWindowPos(_hwnd, new nint(-1), v.Left, v.Top, v.Width, v.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            _boundsInitialized = true;
            _lastVirtX = v.Left;
            _lastVirtY = v.Top;
            _lastVirtW = v.Width;
            _lastVirtH = v.Height;
        }
    }

    private (ScreenRect VirtualRect, Matrix FromDevice, Matrix ToDevice, double DpiScale) CurrentTransforms()
    {
        Drawing.Rectangle v = Forms.SystemInformation.VirtualScreen;
        PresentationSource? src = PresentationSource.FromVisual(this);
        Matrix fromDevice = src?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        Matrix toDevice = src?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        return (new ScreenRect(v.Left, v.Top, v.Width, v.Height), fromDevice, toDevice, dpi);
    }

    private void CloseNoteButtons()
    {
        _pendingButtonIds.Clear();
        foreach (var entry in _closeButtons.Values)
        {
            try { entry.Win.Close(); } catch { }
        }
        _closeButtons.Clear();
    }

    private void ApplyOverlayStyles(bool clickThrough)
    {
        if (_hwnd == 0) return;
        int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
        int next = ex | WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        next = clickThrough ? (next | WS_EX_TRANSPARENT) : (next & ~WS_EX_TRANSPARENT);
        SetWindowLong(_hwnd, GWL_EXSTYLE, next);
    }

    public static Rect PhysicalToOverlayDip(ScreenRect physicalRect, ScreenRect virtualScreen, Matrix fromDevice)
    {
        Point tl = PhysicalPointToDip(physicalRect.X, physicalRect.Y, virtualScreen, fromDevice);
        Point br = PhysicalPointToDip(physicalRect.Right, physicalRect.Bottom, virtualScreen, fromDevice);
        return new Rect(tl, br);
    }

    public static Point PhysicalPointToDip(int physX, int physY, ScreenRect virtualScreen, Matrix fromDevice) =>
        fromDevice.Transform(new Point(physX - virtualScreen.X, physY - virtualScreen.Y));

    private static double ElapsedMs(long startTicks, long endTicks) =>
        (endTicks - startTicks) * 1000.0 / Stopwatch.Frequency;

    private static Color ParseColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return fallback; }
    }

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static void DrawAnimatedRectOutline(DrawingContext dc, Rect r, Pen haloPen, Pen pen, double progress)
    {
        if (progress >= 0.99)
        {
            dc.DrawRoundedRectangle(null, haloPen, r, 6, 6);
            dc.DrawRoundedRectangle(null, pen, r, 6, 6);
            return;
        }
        double perim = 2 * (r.Width + r.Height);
        double rem = perim * Math.Clamp(progress, 0.0, 1.0);
        var geo = new StreamGeometry();
        using (StreamGeometryContext g = geo.Open())
        {
            g.BeginFigure(r.TopLeft, false, false);
            double top = Math.Min(rem, r.Width); rem -= top;
            g.LineTo(new Point(r.Left + top, r.Top), true, false);
            if (rem > 0)
            {
                double right = Math.Min(rem, r.Height); rem -= right;
                g.LineTo(new Point(r.Right, r.Top + right), true, false);
                if (rem > 0)
                {
                    double bot = Math.Min(rem, r.Width); rem -= bot;
                    g.LineTo(new Point(r.Right - bot, r.Bottom), true, false);
                    if (rem > 0)
                    {
                        double left = Math.Min(rem, r.Height);
                        g.LineTo(new Point(r.Left, r.Bottom - left), true, false);
                    }
                }
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, haloPen, geo);
        dc.DrawGeometry(null, pen, geo);
    }

    private static void DrawAnimatedEllipseArc(DrawingContext dc, Point center, double rx, double ry, Pen haloPen, Pen pen, double progress)
    {
        if (progress >= 0.99)
        {
            dc.DrawEllipse(null, haloPen, center, rx, ry);
            dc.DrawEllipse(null, pen, center, rx, ry);
            return;
        }
        int segs = Math.Max(4, (int)Math.Round(36 * Math.Clamp(progress, 0.02, 1.0)));
        double maxAng = Math.PI * 2.0 * progress;
        var geo = new StreamGeometry();
        using (StreamGeometryContext g = geo.Open())
        {
            for (int i = 0; i <= segs; i++)
            {
                double a = -Math.PI / 2.0 + maxAng * i / segs;
                Point pt = new(center.X + Math.Cos(a) * rx, center.Y + Math.Sin(a) * ry);
                if (i == 0) g.BeginFigure(pt, false, false);
                else g.LineTo(pt, true, true);
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, haloPen, geo);
        dc.DrawGeometry(null, pen, geo);
    }

    private static StreamGeometry BuildPartialQuadratic(Point p0, Point p1, Point p2, double progress, out Point prevPt, out Point endPt)
    {
        const int segs = 24;
        int take = Math.Max(2, (int)Math.Round(segs * Math.Clamp(progress, 0.05, 1.0)));
        prevPt = p0;
        endPt = p0;
        var geo = new StreamGeometry();
        using (StreamGeometryContext g = geo.Open())
        {
            for (int i = 0; i <= take; i++)
            {
                double t = (double)i / segs;
                double u = 1.0 - t;
                Point pt = new(u * u * p0.X + 2 * u * t * p1.X + t * t * p2.X,
                               u * u * p0.Y + 2 * u * t * p1.Y + t * t * p2.Y);
                if (i == 0) g.BeginFigure(pt, false, false);
                else g.LineTo(pt, true, true);
                prevPt = endPt;
                endPt = pt;
            }
        }
        geo.Freeze();
        return geo;
    }

    private static Pen FreezePen(Brush b, double thickness)
    {
        var p = new Pen(b, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        p.Freeze();
        return p;
    }

    private static Color ComputeContrastingInk(Color bg)
    {
        double luma = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B;
        return luma >= 145.0 ? Color.FromRgb(0x11, 0x11, 0x14) : Color.FromRgb(0xF5, 0xF5, 0xF7);
    }

    /// <summary>
    /// Renders a multi-step numbered path primitive (1 -> 2 -> 3) with non-overlapping
    /// curved Bezier connectors, arrowheads, and automatic light/dark badge contrast.
    /// </summary>
    private void DrawNumberedPath(DrawingContext dc, AnnotationItem item, ScreenRect virtualRect, Matrix fromDevice, Color accent, double dpiScale)
    {
        var pts = item.PathPoints;
        if (pts is null || pts.Length == 0)
        {
            Rect dip = PhysicalToOverlayDip(item.Bounds, virtualRect, fromDevice);
            Point c = new(dip.Left + dip.Width / 2, dip.Top + dip.Height / 2);
            DrawStepBadge(dc, c, item.StepNumber ?? 1, accent, dpiScale);
            if (!string.IsNullOrWhiteSpace(item.Text))
                DrawLabelPill(dc, item.Text, dip.Left, dip.Top - 32, dip.Bottom + 10, accent, item.StepNumber ?? 1, dpiScale, virtualRect, fromDevice);
            return;
        }

        Pen connPen = FreezePen(FreezeBrush(Color.FromArgb(215, accent.R, accent.G, accent.B)), 2.2);
        Brush headBrush = FreezeBrush(accent);
        Point[] dipPts = pts.Select(p => PhysicalPointToDip(p.X, p.Y, virtualRect, fromDevice)).ToArray();

        // Draw curved Bezier connectors that bow perpendicular to each chord so consecutive segments don't overlap.
        for (int i = 0; i < dipPts.Length - 1; i++)
        {
            Point s = dipPts[i];
            Point e = dipPts[i + 1];
            Vector chord = e - s;
            double len = chord.Length;
            if (len < 24) continue;
            Vector dir = chord / len;
            Vector perp = new(-dir.Y, dir.X);
            double bow = Math.Clamp(len * 0.20, 14, 52) * (i % 2 == 0 ? 1 : -1);
            Point startTrim = s + dir * 13;
            Point endTrim = e - dir * 14;
            Point c1 = startTrim + chord * 0.25 + perp * bow;
            Point c2 = endTrim - chord * 0.25 + perp * bow;

            var geo = new StreamGeometry();
            using (StreamGeometryContext g = geo.Open())
            {
                g.BeginFigure(startTrim, false, false);
                g.BezierTo(c1, c2, endTrim, true, false);
            }
            geo.Freeze();
            dc.DrawGeometry(null, connPen, geo);
            DrawArrowHead(dc, c2, endTrim, headBrush);
        }

        for (int i = 0; i < dipPts.Length; i++)
        {
            DrawStepBadge(dc, dipPts[i], i + 1, accent, dpiScale);
            string? lbl = pts[i].Label;
            if (!string.IsNullOrWhiteSpace(lbl))
                DrawLabelPill(dc, lbl, dipPts[i].X + 18, dipPts[i].Y - 12, dipPts[i].Y + 20, accent, null, dpiScale, virtualRect, fromDevice);
        }
    }

    private static void DrawStepBadge(DrawingContext dc, Point center, int number, Color accent, double dpiScale)
    {
        Color ink = ComputeContrastingInk(accent);
        dc.DrawEllipse(FreezeBrush(accent), FreezePen(FreezeBrush(Color.FromArgb(190, 0x0B, 0x0B, 0x0D)), 1.5), center, 11.5, 11.5);
        var bt = new FormattedText(number.ToString(CultureInfo.InvariantCulture), CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, UiTypeface, 11.0, FreezeBrush(ink), dpiScale);
        dc.DrawText(bt, new Point(center.X - bt.Width / 2, center.Y - bt.Height / 2));
    }

    private static void DrawArrowHead(DrawingContext dc, Point tangentFrom, Point tip, Brush headBrush)
    {
        double angle = Math.Atan2(tip.Y - tangentFrom.Y, tip.X - tangentFrom.X);
        const double len = 10;
        Point p1 = new(tip.X - len * Math.Cos(angle - 0.44), tip.Y - len * Math.Sin(angle - 0.44));
        Point p2 = new(tip.X - len * Math.Cos(angle + 0.44), tip.Y - len * Math.Sin(angle + 0.44));
        var geo = new StreamGeometry();
        using (StreamGeometryContext g = geo.Open())
        {
            g.BeginFigure(tip, true, true);
            g.LineTo(p1, true, false);
            g.LineTo(p2, true, false);
        }
        geo.Freeze();
        dc.DrawGeometry(headBrush, null, geo);
    }

    protected override void OnClosed(EventArgs e)
    {
        SystemCursorManager.Restore();
        DetachLocationHook();
        StopRenderLoop();
        CloseNoteButtons();
        try { _cursorWin?.Close(); } catch { }
        _cursorWin = null;
        base.OnClosed(e);
    }

    private readonly record struct TransientRipple(int PhysX, int PhysY, long StartTicks, double DurationMs);
    private readonly record struct TransientFlash(ScreenRect Bounds, string? Caption, long StartTicks, double DurationMs);

    private sealed class DrawingVisualHost : FrameworkElement
    {
        private readonly DrawingVisual _visual = new();

        public DrawingVisualHost()
        {
            IsHitTestVisible = false;
            AddVisualChild(_visual);
        }

        public DrawingContext BeginDraw() => _visual.RenderOpen();

        public void Clear()
        {
            using DrawingContext dc = _visual.RenderOpen();
        }

        protected override int VisualChildrenCount => 1;
        protected override Visual GetVisualChild(int index) => _visual;
    }

    /// <summary>
    /// Sculpted Skydive / Codex-grade agent cursor window (<= 252x56 DIPs), excluded from capture
    /// and moved strictly via SetWindowPos so cursor glides composite minimal pixels at 0 shader cost.
    /// Tip hotspot sits at (4,4) DIP and is offset by DPI so the pointer lands on the exact target pixel.
    /// </summary>
    private sealed class AiCursorWindow : Window
    {
        private const double HotspotDipX = 9.0;
        private const double HotspotDipY = 9.0;
        private readonly TextBlock _caption;
        private readonly Border _pill;
        private readonly ScaleTransform _clickScale = new(1, 1);
        private nint _hwnd;

        public AiCursorWindow()
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            Focusable = false;
            IsHitTestVisible = false;
            Width = 260;
            Height = 64;

            // Sculpted rounded multiplayer-agent pointer geometry (Figma / Codex / Skydive aesthetic)
            // Shifted +5,+5 DIP so the 18x18 tipHalo has zero edge clipping at top-left!
            Geometry pointerGeo = Geometry.Parse(
                "M 9.4,8.4 C 8.4,7.8 7.3,8.6 7.5,9.7 L 10.8,26.5 C 11.1,27.9 12.8,28.3 13.7,27.2 " +
                "L 17.1,22.8 C 17.6,22.1 18.4,21.7 19.3,21.6 L 24.8,21.1 C 26.2,21.0 26.7,19.2 25.5,18.4 Z");
            pointerGeo.Freeze();

            // Subtle specular inner edge along the leading flank
            Geometry sheenGeo = Geometry.Parse("M 9.9,10.3 L 12.4,23.2");
            sheenGeo.Freeze();

            // Soft zero-shader luminous halo centered on tip (9,9) — zero clipping on all 4 sides!
            var tipHalo = new System.Windows.Shapes.Ellipse
            {
                Width = 18,
                Height = 18,
                Margin = new Thickness(0, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Fill = new RadialGradientBrush(
                    [
                        new GradientStop(Color.FromArgb(0x52, 0xD8, 0xE6, 0xFF), 0.0),
                        new GradientStop(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF), 0.55),
                        new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0),
                    ]),
            };

            // Outer dark contact rim ensures crisp silhouette on both light white pages and dark apps
            var contactRim = new System.Windows.Shapes.Path
            {
                Data = pointerGeo,
                Stroke = FreezeBrush(Color.FromArgb(0x70, 0x00, 0x00, 0x00)),
                StrokeThickness = 3.2,
                StrokeLineJoin = PenLineJoin.Round,
                Fill = Brushes.Transparent,
            };

            var bodyFill = new LinearGradientBrush(
                Color.FromRgb(0x2D, 0x32, 0x40),
                Color.FromRgb(0x09, 0x0A, 0x0E),
                new Point(0.15, 0.0),
                new Point(0.9, 1.0));
            bodyFill.Freeze();

            var ptr = new System.Windows.Shapes.Path
            {
                Data = pointerGeo,
                Fill = bodyFill,
                Stroke = AccentWhiteBrush,
                StrokeThickness = 1.45,
                StrokeLineJoin = PenLineJoin.Round,
            };

            var sheen = new System.Windows.Shapes.Path
            {
                Data = sheenGeo,
                Stroke = FreezeBrush(Color.FromArgb(0x46, 0xFF, 0xFF, 0xFF)),
                StrokeThickness = 0.85,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            };

            var liveDot = new System.Windows.Shapes.Ellipse
            {
                Width = 5.5,
                Height = 5.5,
                Fill = FreezeBrush(Color.FromRgb(0x5C, 0xE0, 0x8C)),
                Margin = new Thickness(0, 0, 5.5, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };

            _caption = new TextBlock
            {
                FontSize = 10.6,
                FontWeight = FontWeights.SemiBold,
                Foreground = AccentWhiteBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var pillRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { liveDot, _caption },
            };

            _pill = new Border
            {
                Background = FreezeBrush(Color.FromArgb(242, 0x0D, 0x0D, 0x11)),
                BorderBrush = FreezeBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(8, 3, 9, 3),
                Margin = new Thickness(25, 26, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Visibility = Visibility.Collapsed,
                Child = pillRow,
            };

            Content = new Grid
            {
                IsHitTestVisible = false,
                RenderTransformOrigin = new Point(0.18, 0.25),
                RenderTransform = _clickScale,
                Children = { tipHalo, contactRim, ptr, sheen, _pill },
            };
            SourceInitialized += (_, _) =>
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
                SetWindowLong(_hwnd, GWL_EXSTYLE, ex | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
                ScreenCaptureEngine.ExcludeWindowFromCapture(_hwnd);
            };
        }

        public void MoveTo(int physX, int physY, string? caption)
        {
            if (!string.IsNullOrWhiteSpace(caption))
            {
                _caption.Text = caption.Length > 26 ? caption[..25] + "…" : caption;
                _pill.Visibility = Visibility.Visible;
            }
            else
            {
                _pill.Visibility = Visibility.Collapsed;
            }
            if (!IsVisible) Show();
            if (_hwnd == 0) _hwnd = new WindowInteropHelper(this).Handle;
            if (_hwnd != 0)
            {
                double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
                int offX = (int)Math.Round(HotspotDipX * dpi);
                int offY = (int)Math.Round(HotspotDipY * dpi);
                SetWindowPos(_hwnd, new nint(-1), physX - offX, physY - offY, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            }
        }

        public void PulseClick()
        {
            var dip = new System.Windows.Media.Animation.DoubleAnimation(0.86, 1.0, TimeSpan.FromMilliseconds(110))
            {
                EasingFunction = new System.Windows.Media.Animation.BackEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut, Amplitude = 0.25 },
            };
            _clickScale.BeginAnimation(ScaleTransform.ScaleXProperty, dip);
            _clickScale.BeginAnimation(ScaleTransform.ScaleYProperty, dip);
        }

        public void HideCursor()
        {
            if (IsVisible) Hide();
        }
    }

    private delegate void WinEventProc(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint hmodWinEventProc, WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnhookWinEvent(nint hWinEventHook);
}
