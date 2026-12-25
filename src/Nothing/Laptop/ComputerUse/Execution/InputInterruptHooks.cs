using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nothing.ComputerUse;

internal enum InterruptReason
{
    DoubleEscape,
    MouseTakeover,
    ManualClick,
    GlobalHotkey,
    StopButton,
}

internal sealed record InterruptEvent(InterruptReason Reason, long LatencyMs, string Detail, long GuardSeq = 0);

internal sealed class InputInterruptHooks : IDisposable
{
    /// <summary>Magic marker placed in dwExtraInfo for all synthetic SendInput calls ("NTHG").</summary>
    public static readonly nuint SyntheticMarker = 0x4E544847;
    public const int MouseMoveThresholdPx = 15;
    public const long DoubleEscapeWindowMs = 1000;
    private const long StartGraceMs = 600;

    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_QUIT = 0x0012;
    private const int VK_ESCAPE = 0x1B;
    private const int VK_TAB = 0x09;

    private static readonly List<WeakReference<InputInterruptHooks>> ActiveInstances = [];
    private readonly object _lock = new();
    private Thread? _hookThread;
    private uint _hookThreadId;
    private nint _keyboardHook;
    private nint _mouseHook;
    private HookProc? _keyboardProc;
    private HookProc? _mouseProc;
    private readonly ManualResetEventSlim _ready = new(false);

    private volatile bool _installed;
    private volatile bool _guardMouse;
    private volatile bool _mouseGuardAllowedForRun;
    private volatile bool _guardEscape;
    private volatile bool _escPhysicallyDown;
    private volatile bool _disposed;
    private long _lastEscTick;
    private long _graceUntilTick;
    private long _syntheticSuppressUntilTick;
    private int _anchorX;
    private int _anchorY;
    private int _hasAnchor;
    private int _consecutiveOverMoves;
    private readonly object _guardLock = new();
    private long _lastInterruptTick;
    private long _guardSeq;
    private volatile InterruptEvent? _lastInterrupt;
    private CancellationTokenSource? _activeRunCts;

    public InterruptEvent? LastInterrupt => _lastInterrupt;

    public event Action<InterruptEvent>? Interrupted;
    public event Action<int, int>? UserLeftClicked;
    public event Action? TabConfirmPressed;
    public bool WatchClicksForGuide { get; set; }
    public volatile bool WatchTabForConfirm;

    public bool IsInstalled => _installed;

    public void Start()
    {
        if (_disposed || _installed) return;
        lock (_lock)
        {
            if (_installed) return;
            lock (ActiveInstances)
                ActiveInstances.Add(new WeakReference<InputInterruptHooks>(this));
            _ready.Reset();
            _hookThread = new Thread(HookLoop) { IsBackground = true, Name = "Nothing.InputHooks" };
            _hookThread.Start();
            _ready.Wait(TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>
    /// Best-effort lock-free crash handler teardown across all active hook instances.
    /// Immediately unhooks keyboard/mouse hooks and releases all modifier keys.
    /// </summary>
    public static void EmergencyUnhookAll()
    {
        InputInterruptHooks[] snapshot;
        lock (ActiveInstances)
        {
            snapshot = ActiveInstances.Select(w => w.TryGetTarget(out var inst) ? inst : null).OfType<InputInterruptHooks>().ToArray();
            ActiveInstances.Clear();
        }
        foreach (var inst in snapshot)
        {
            try
            {
                inst.EndGuarding();
                nint kb = Interlocked.Exchange(ref inst._keyboardHook, 0);
                nint ms = Interlocked.Exchange(ref inst._mouseHook, 0);
                if (kb != 0) UnhookWindowsHookEx(kb);
                if (ms != 0) UnhookWindowsHookEx(ms);
                if (inst._hookThreadId != 0) PostThreadMessage(inst._hookThreadId, WM_QUIT, 0, 0);
                inst._installed = false;
            }
            catch { }
        }
        try { ActionActuator.ReleaseAllModifiers(); } catch { }
    }

    public long CurrentGuardSeq => Interlocked.Read(ref _guardSeq);

    public void BeginGuarding(CancellationTokenSource activeRunCts, bool guardMouseMoveAndClicks)
    {
        if (!_installed) Start();
        lock (_guardLock)
        {
            Interlocked.Increment(ref _guardSeq);
            _activeRunCts = activeRunCts;
            _lastInterrupt = null;
            _guardEscape = true;
            _escPhysicallyDown = false;
            _lastEscTick = 0;
            _consecutiveOverMoves = 0;
            _graceUntilTick = Environment.TickCount64 + StartGraceMs;
            _mouseGuardAllowedForRun = guardMouseMoveAndClicks;
            ResetMouseAnchor();
            _guardMouse = guardMouseMoveAndClicks;
        }
    }

    public void SetMouseGuardActive(bool active)
    {
        if (active && !_mouseGuardAllowedForRun) return;
        _consecutiveOverMoves = 0;
        if (active)
        {
            _graceUntilTick = Math.Max(Interlocked.Read(ref _graceUntilTick), Environment.TickCount64 + 160);
            ResetMouseAnchor();
        }
        _guardMouse = active;
    }

    public void ResetMouseAnchor()
    {
        _consecutiveOverMoves = 0;
        if (GetCursorPos(out POINT pt))
        {
            Volatile.Write(ref _anchorX, pt.X);
            Volatile.Write(ref _anchorY, pt.Y);
            Volatile.Write(ref _hasAnchor, 1);
        }
        else
        {
            Volatile.Write(ref _hasAnchor, 0);
        }
    }

    public void NotifySyntheticCursorPosition(int x, int y)
    {
        Volatile.Write(ref _anchorX, x);
        Volatile.Write(ref _anchorY, y);
        Volatile.Write(ref _hasAnchor, 1);
        _consecutiveOverMoves = 0;
        Interlocked.Exchange(ref _syntheticSuppressUntilTick, Environment.TickCount64 + 160);
    }

    public void NotifySyntheticInput(int graceMs = 160)
    {
        long until = Environment.TickCount64 + Math.Clamp(graceMs, 40, 600);
        if (until > Interlocked.Read(ref _syntheticSuppressUntilTick))
            Interlocked.Exchange(ref _syntheticSuppressUntilTick, until);
    }

    public void EndGuarding()
    {
        lock (_guardLock)
        {
            Interlocked.Increment(ref _guardSeq);
            _guardMouse = false;
            _mouseGuardAllowedForRun = false;
            _guardEscape = false;
            _escPhysicallyDown = false;
            _consecutiveOverMoves = 0;
            _activeRunCts = null;
            Volatile.Write(ref _hasAnchor, 0);
        }
    }

    public void TriggerManualInterrupt(InterruptReason reason, string detail)
    {
        long start = Stopwatch.GetTimestamp();
        FireInterrupt(reason, start, detail);
    }

    private void HookLoop()
    {
        _hookThreadId = GetCurrentThreadId();
        _keyboardProc = KeyboardCallback;
        _mouseProc = MouseCallback;
        nint mod = GetModuleHandle(null);
        _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, mod, 0);
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, mod, 0);
        _installed = _keyboardHook != 0 && _mouseHook != 0;
        _ready.Set();
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;

        while (GetMessage(out MSG msg, 0, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        nint kb = Interlocked.Exchange(ref _keyboardHook, 0);
        nint ms = Interlocked.Exchange(ref _mouseHook, 0);
        if (kb != 0) UnhookWindowsHookEx(kb);
        if (ms != 0) UnhookWindowsHookEx(ms);
        _installed = false;
    }

    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume && !_disposed)
        {
            ActionActuator.ReleaseAllModifiers();
            EndGuarding();
        }
        else if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
        {
            TriggerManualInterrupt(InterruptReason.GlobalHotkey, "System suspended.");
        }
    }

    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYUP = 0x0105;

    private nint KeyboardCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && (wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN || wParam == WM_KEYUP || wParam == WM_SYSKEYUP))
        {
            var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            // Ignore both LLKHF_INJECTED (0x10) and LLKHF_LOWER_IL_INJECTED (0x02) as well as our own marker.
            bool isRealKey = data.dwExtraInfo != SyntheticMarker && (data.flags & 0x12) == 0;
            if (wParam == WM_KEYUP || wParam == WM_SYSKEYUP)
            {
                if (isRealKey && data.vkCode == VK_ESCAPE)
                    _escPhysicallyDown = false;
            }
            else
            {
                if (isRealKey && WatchTabForConfirm && data.vkCode == VK_TAB)
                {
                    WatchTabForConfirm = false;
                    ThreadPool.QueueUserWorkItem(_ => TabConfirmPressed?.Invoke());
                    return 1; // swallow Tab so inline confirm doesn't shift focus in user's app!
                }
                if (isRealKey && _guardEscape && data.vkCode == VK_ESCAPE)
                {
                    // Ignore Windows auto-repeat packets while Esc stays physically held down!
                    if (!_escPhysicallyDown && Environment.TickCount64 >= Interlocked.Read(ref _syntheticSuppressUntilTick))
                    {
                        _escPhysicallyDown = true;
                        long nowMs = Environment.TickCount64;
                        long prev = Interlocked.Exchange(ref _lastEscTick, nowMs);
                        // Require >= 60 ms separation to filter mechanical key bounce / duplicate delivery.
                        if (prev > 0 && nowMs - prev >= 60 && IsDoubleEscapeTap(prev, nowMs))
                        {
                            Interlocked.Exchange(ref _lastEscTick, 0);
                            FireInterrupt(InterruptReason.DoubleEscape, Stopwatch.GetTimestamp(), "Double-tap Esc detected.");
                        }
                    }
                }
            }
        }
        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private nint MouseCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && (_guardMouse || WatchClicksForGuide))
        {
            var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            // Ignore LLMHF_INJECTED (0x01), LLMHF_LOWER_IL_INJECTED (0x02), and our own SyntheticMarker.
            bool isSynthetic = data.dwExtraInfo == SyntheticMarker || (data.flags & 0x03) != 0;
            if (!isSynthetic)
            {
                if (WatchClicksForGuide && wParam == WM_LBUTTONDOWN)
                {
                    int cx = data.pt.X, cy = data.pt.Y;
                    ThreadPool.QueueUserWorkItem(_ => UserLeftClicked?.Invoke(cx, cy));
                }
                long nowTick = Environment.TickCount64;
                if (_guardMouse &&
                    nowTick >= Interlocked.Read(ref _graceUntilTick) &&
                    nowTick >= Interlocked.Read(ref _syntheticSuppressUntilTick))
                {
                    if (wParam is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
                    {
                        FireInterrupt(InterruptReason.ManualClick, Stopwatch.GetTimestamp(), "User mouse click detected.");
                    }
                    else if (wParam == WM_MOUSEMOVE)
                    {
                        if (Volatile.Read(ref _hasAnchor) == 0)
                        {
                            Volatile.Write(ref _anchorX, data.pt.X);
                            Volatile.Write(ref _anchorY, data.pt.Y);
                            Volatile.Write(ref _hasAnchor, 1);
                            _consecutiveOverMoves = 0;
                        }
                        else if (ShouldTriggerMouseTakeover(Volatile.Read(ref _anchorX), Volatile.Read(ref _anchorY), data.pt.X, data.pt.Y, ref _consecutiveOverMoves))
                        {
                            FireInterrupt(InterruptReason.MouseTakeover, Stopwatch.GetTimestamp(),
                                $"Physical mouse moved past {MouseMoveThresholdPx}px threshold.");
                        }
                    }
                }
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    internal static bool ShouldTriggerMouseTakeover(int anchorX, int anchorY, int x, int y, ref int consecutiveOverMoves, int thresholdPx = MouseMoveThresholdPx)
    {
        if (!ExceedsMoveThreshold(anchorX, anchorY, x, y, thresholdPx))
        {
            consecutiveOverMoves = 0;
            return false;
        }
        // Instant stop on a deliberate yank (> 4x threshold), otherwise require 2 consecutive packets past threshold
        // to reject single-packet sensor/touchpad jitter or driver pointer echoes.
        if (ExceedsMoveThreshold(anchorX, anchorY, x, y, thresholdPx * 4))
            return true;
        consecutiveOverMoves++;
        return consecutiveOverMoves >= 2;
    }

    private void FireInterrupt(InterruptReason reason, long startTimestamp, string detail)
    {
        CancellationTokenSource? cts;
        long guardSeq;
        lock (_guardLock)
        {
            // A newly guarded run always accepts its first stop, even during debounce.
            long nowMs = Environment.TickCount64;
            if (_lastInterrupt is not null && nowMs - _lastInterruptTick < 180) return;
            _lastInterruptTick = nowMs;
            guardSeq = Interlocked.Increment(ref _guardSeq);
            _guardMouse = false;
            _guardEscape = false;
            cts = _activeRunCts;
            _activeRunCts = null;
            _lastInterrupt = new InterruptEvent(reason, 0, detail, guardSeq);
        }
        try { _ = cts?.CancelAsync(); } catch (ObjectDisposedException) { }
        try { ActionActuator.ReleaseAllModifiers(); } catch { }
        long elapsedMs = (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
        var evt = new InterruptEvent(reason, elapsedMs, detail, guardSeq);
        lock (_guardLock)
        {
            if (_lastInterrupt?.GuardSeq == guardSeq) _lastInterrupt = evt;
        }
        ThreadPool.QueueUserWorkItem(_ => Interrupted?.Invoke(evt));
    }

    public static bool IsDoubleEscapeTap(long previousMs, long currentMs, long windowMs = DoubleEscapeWindowMs) =>
        previousMs > 0 && currentMs >= previousMs && (currentMs - previousMs) <= windowMs;

    public static bool ExceedsMoveThreshold(int anchorX, int anchorY, int x, int y, int thresholdPx = MouseMoveThresholdPx)
    {
        long dx = x - anchorX;
        long dy = y - anchorY;
        return (dx * dx + dy * dy) > (long)thresholdPx * thresholdPx;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (ActiveInstances)
            ActiveInstances.RemoveAll(w => !w.TryGetTarget(out var inst) || ReferenceEquals(inst, this));
        EndGuarding();
        if (_hookThreadId != 0)
        {
            PostThreadMessage(_hookThreadId, WM_QUIT, 0, 0);
            _hookThread?.Join(500);
            _hookThreadId = 0;
        }
        _ready.Dispose();
    }

    private delegate nint HookProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public nint hwnd; public uint message; public nint wParam; public nint lParam; public uint time; public POINT pt; }
    [StructLayout(LayoutKind.Sequential)] private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public nuint dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public nuint dwExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookEx(int idHook, HookProc lpfn, nint hMod, uint dwThreadId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnhookWindowsHookEx(nint hhk);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TranslateMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] private static extern nint DispatchMessage(ref MSG lpMsg);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostThreadMessage(uint idThread, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? lpModuleName);
}
