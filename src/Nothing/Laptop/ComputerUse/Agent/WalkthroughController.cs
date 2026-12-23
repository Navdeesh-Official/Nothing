namespace Nothing.ComputerUse;

internal sealed class WalkthroughController : IDisposable
{
    private readonly UiaGroundingEngine _uia;
    private readonly InputInterruptHooks? _hooks;
    private readonly Action<AnnotationItem[]> _renderSteps;
    private readonly Action<HudStatusUpdate> _onStatus;
    private readonly Func<int, int, nint>? _windowFromPoint;
    private readonly Func<nint, string>? _getProcessName;
    private readonly Func<nint, bool>? _isWindowAlive;
    private readonly Func<nint, ScreenRect>? _getWindowBounds;
    private readonly object _lock = new();
    private AnnotationItem[] _steps = [];
    private int _index = -1;
    private bool _active;
    private nint _targetHwnd;
    private long _sessionId;
    private long _lastAdvanceTick;

    public bool IsActive => _active;
    public int CurrentIndex => _index;
    public int TotalSteps => _steps.Length;
    public nint TargetHwnd => _targetHwnd;

    public AnnotationItem? CurrentStep
    {
        get
        {
            lock (_lock)
                return _active && _index >= 0 && _index < _steps.Length ? _steps[_index] : null;
        }
    }

    private readonly Action<nint>? _setTrackedWindow;
    private readonly ElementRefTable? _refs;
    private long _lastReanchorTick;

    public WalkthroughController(
        UiaGroundingEngine uia,
        Action<AnnotationItem[]> renderSteps,
        Action<HudStatusUpdate> onStatus,
        InputInterruptHooks? hooks = null,
        Func<int, int, nint>? windowFromPoint = null,
        Func<nint, string>? getProcessName = null,
        Func<nint, bool>? isWindowAlive = null,
        Func<nint, ScreenRect>? getWindowBounds = null,
        Action<nint>? setTrackedWindow = null,
        ElementRefTable? refs = null)
    {
        _uia = uia;
        _hooks = hooks;
        _renderSteps = renderSteps;
        _onStatus = onStatus;
        _windowFromPoint = windowFromPoint;
        _getProcessName = getProcessName;
        _isWindowAlive = isWindowAlive;
        _getWindowBounds = getWindowBounds;
        _setTrackedWindow = setTrackedWindow;
        _refs = refs;
        _uia.UserInteractionDetectedEx += OnUiaInteractionEx;
        _uia.TreeSettledEvent += OnTreeSettledForReanchor;
        if (_hooks is not null) _hooks.UserLeftClicked += OnPhysicalClick;
    }

    private void OnTreeSettledForReanchor()
    {
        if (!_active || _refs is null) return;
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastReanchorTick) < 120) return;
        Interlocked.Exchange(ref _lastReanchorTick, now);

        AnnotationItem cur;
        long sid;
        int idx;
        lock (_lock)
        {
            if (!_active || _index < 0 || _index >= _steps.Length) return;
            cur = _steps[_index];
            sid = _sessionId;
            idx = _index;
        }
        if (string.IsNullOrWhiteSpace(cur.TargetRef)) return;
        SemanticElement? el = _refs.Get(cur.TargetRef);
        if (el?.Uia3Handle is not { } handle) return;
        if (!_uia.TryGetElementBounds(handle, out ScreenRect fresh) || fresh.IsEmpty) return;
        if (Math.Abs(fresh.X - cur.Bounds.X) < 2 && Math.Abs(fresh.Y - cur.Bounds.Y) < 2 &&
            Math.Abs(fresh.Width - cur.Bounds.Width) < 2 && Math.Abs(fresh.Height - cur.Bounds.Height) < 2)
            return;

        AnnotationItem updated = cur with { Bounds = fresh, FromX = fresh.CenterX, FromY = fresh.CenterY };
        lock (_lock)
        {
            if (!_active || _sessionId != sid || _index != idx) return;
            _steps[idx] = updated;
        }
        _renderSteps([updated]);
    }

    public void Start(AnnotationItem[] steps, nint targetHwnd)
    {
        bool active;
        long sid;
        lock (_lock)
        {
            sid = ++_sessionId;
            _steps = steps;
            _targetHwnd = targetHwnd;
            _index = 0;
            _active = steps.Length > 0;
            active = _active;
            _lastAdvanceTick = Environment.TickCount64;
        }
        if (!active)
        {
            _uia.StopWatching();
            _renderSteps([]);
            return;
        }
        _setTrackedWindow?.Invoke(targetHwnd);
        _uia.StartWatching(targetHwnd);
        ShowCurrent(sid);
    }

    public void NextStep()
    {
        bool finished = false;
        int total;
        long sid;
        lock (_lock)
        {
            if (!_active) return;
            sid = _sessionId;
            _index++;
            total = _steps.Length;
            if (_index >= total)
            {
                _active = false;
                _sessionId++;
                _targetHwnd = 0;
                finished = true;
            }
        }
        if (finished)
        {
            _renderSteps([]);
            _uia.StopWatching();
            _onStatus(new(HudState.Done, "Walkthrough complete", $"Finished all {total} steps."));
        }
        else
        {
            ShowCurrent(sid);
        }
    }

    public void PreviousStep()
    {
        long sid;
        lock (_lock)
        {
            if (!_active || _index <= 0) return;
            sid = _sessionId;
            _index--;
        }
        ShowCurrent(sid);
    }

    public void Stop()
    {
        lock (_lock)
        {
            _sessionId++;
            _active = false;
            _steps = [];
            _index = -1;
            _targetHwnd = 0;
        }
        _setTrackedWindow?.Invoke(0);
        _renderSteps([]);
        _uia.StopWatching();
    }

    private void ShowCurrent(long expectedSessionId)
    {
        AnnotationItem item;
        int stepNum, total;
        lock (_lock)
        {
            if (!_active || _sessionId != expectedSessionId || _index < 0 || _index >= _steps.Length) return;
            item = _steps[_index];
            stepNum = _index + 1;
            total = _steps.Length;
        }
        string instruction = string.IsNullOrWhiteSpace(item.Text)
            ? "Click the highlighted control to continue."
            : item.Text.Trim();
        _renderSteps([item]);
        _onStatus(new(HudState.Guiding, $"Step {stepNum}/{total}", instruction, Step: stepNum, MaxSteps: total));
    }

    private void OnPhysicalClick(int x, int y)
    {
        if (!_active) return;
        TryAdvanceForPoint(x, y);
    }

    internal void OnUiaInteractionEx(UserInteractionEvent evt)
    {
        if (!_active) return;
        nint target;
        lock (_lock)
        {
            if (!_active) return;
            target = _targetHwnd;
        }
        // If the guided target window was closed, exit cleanly instead of advancing on unrelated windows!
        bool alive = target == 0 || (_isWindowAlive?.Invoke(target) ?? ElementRefTable.IsWindowAlive(target));
        if (!alive)
        {
            Stop();
            _onStatus(new(HudState.Interrupted, "Walkthrough stopped", "Target window was closed."));
            return;
        }
        // Ignore focus events from OTHER apps/windows (Alt+Tab, switching apps, clicking HUD/Skydive, etc.).
        if (target != 0 && evt.RootHwnd != 0 && evt.RootHwnd != target)
            return;
        if (!evt.Bounds.IsEmpty)
        {
            ScreenRect winBounds = target != 0 ? (_getWindowBounds?.Invoke(target) ?? UiaGroundingEngine.GetWindowBounds(target)) : ScreenRect.Empty;
            if (IsOversizedContainerFocus(evt.Bounds, winBounds, evt.ControlTypeId))
                return;
            TryAdvanceForRect(evt.Bounds, evt.Name, evt.ControlTypeId);
        }
    }

    private void TryAdvanceForPoint(int x, int y)
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastAdvanceTick) < 350) return;

        AnnotationItem current;
        nint target;
        lock (_lock)
        {
            if (!_active || _index < 0 || _index >= _steps.Length) return;
            current = _steps[_index];
            target = _targetHwnd;
        }

        if (target != 0)
        {
            bool alive = _isWindowAlive?.Invoke(target) ?? ElementRefTable.IsWindowAlive(target);
            if (!alive)
            {
                Stop();
                _onStatus(new(HudState.Interrupted, "Walkthrough stopped", "Target window was closed."));
                return;
            }
            nint hit = _windowFromPoint?.Invoke(x, y) ?? WindowFromPointRoot(x, y);
            if (hit != 0)
            {
                string hitProc = _getProcessName?.Invoke(hit) ?? UiaGroundingEngine.GetProcessName(hit);
                if (hitProc.Equals("Nothing", StringComparison.OrdinalIgnoreCase)) return;
                if (hit != target) return;
            }
        }

        if (Inflate(current.Bounds, 12).Contains(x, y))
        {
            Interlocked.Exchange(ref _lastAdvanceTick, now);
            NextStep();
        }
    }

    private void TryAdvanceForRect(ScreenRect elBounds, string elementName, int controlTypeId)
    {
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastAdvanceTick) < 350) return;

        AnnotationItem current;
        lock (_lock)
        {
            if (!_active || _index < 0 || _index >= _steps.Length) return;
            current = _steps[_index];
        }
        if (IsMeaningfulRectMatch(current.Bounds, elBounds, controlTypeId))
        {
            Interlocked.Exchange(ref _lastAdvanceTick, now);
            NextStep();
        }
    }

    internal static bool IsOversizedContainerFocus(ScreenRect elBounds, ScreenRect windowBounds, int controlTypeId)
    {
        // Document (50030), Pane (50033), Window (50032), Group (50026) focus events commonly fire on blank clicks.
        if (controlTypeId is 50030 or 50032 or 50033 or 50026)
            return true;
        if (!windowBounds.IsEmpty && windowBounds.Area > 0 && elBounds.Area > windowBounds.Area * 0.35)
            return true;
        return false;
    }

    internal static bool IsMeaningfulRectMatch(ScreenRect stepBounds, ScreenRect elBounds, int controlTypeId)
    {
        if (stepBounds.IsEmpty || elBounds.IsEmpty) return false;
        if (controlTypeId is 50030 or 50032 or 50033 or 50026) return false;
        // Reject elements far larger than the guided target control (blank-page/container clicks).
        if (stepBounds.Area > 0 && elBounds.Area > stepBounds.Area * 4) return false;
        ScreenRect expanded = Inflate(stepBounds, 12);
        if (expanded.Contains(elBounds.CenterX, elBounds.CenterY)) return true;
        int ox = Math.Max(0, Math.Min(expanded.Right, elBounds.Right) - Math.Max(expanded.X, elBounds.X));
        int oy = Math.Max(0, Math.Min(expanded.Bottom, elBounds.Bottom) - Math.Max(expanded.Y, elBounds.Y));
        long overlap = (long)ox * oy;
        long minArea = Math.Max(1, Math.Min(stepBounds.Area, elBounds.Area));
        return overlap >= minArea * 0.45;
    }

    private static nint WindowFromPointRoot(int x, int y)
    {
        nint h = WindowFromPoint(new POINT { X = x, Y = y });
        return h != 0 ? UiaGroundingEngine.GetRootHwnd(h) : 0;
    }

    private static ScreenRect Inflate(ScreenRect r, int pad) =>
        new(r.X - pad, r.Y - pad, r.Width + pad * 2, r.Height + pad * 2);

    public void Dispose()
    {
        _uia.UserInteractionDetectedEx -= OnUiaInteractionEx;
        _uia.TreeSettledEvent -= OnTreeSettledForReanchor;
        if (_hooks is not null) _hooks.UserLeftClicked -= OnPhysicalClick;
        Stop();
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint WindowFromPoint(POINT pt);
}
