using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;

namespace Nothing.ComputerUse;

internal sealed class ActionActuator
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x01000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private static readonly ushort[] ModifierVks = [0xA2, 0xA3, 0x11, 0xA4, 0xA5, 0x12, 0xA0, 0xA1, 0x10, 0x5B, 0x5C];

    private readonly ElementRefTable _refs;
    private readonly UiaGroundingEngine _uia;
    private readonly InputInterruptHooks _hooks;

    private int _mouseGuardDepth;

    public MouseSpeed Speed { get; set; } = MouseSpeed.Fast;
    public ExecutionPosture Posture { get; set; } = ExecutionPosture.Drive;
    /// <summary>When true, prefers UIA patterns and avoids hijacking physical cursor/foreground focus.</summary>
    public bool BackgroundMode { get; set; }
    public Action<string>? OnDryRunPreview { get; set; }
    public Action<int, int, string?>? OnCursorMove { get; set; }
    public Action<bool>? OnCursorPressed { get; set; }
    public Action<int, int>? OnClickRipple { get; set; }
    public Action<ScreenRect, string?>? OnTargetHighlight { get; set; }
    public long SyntheticSendCount => Interlocked.Read(ref _syntheticSendCount);
    private long _syntheticSendCount;

    private bool TryBlockForPosture(string preview, out ToolExecutionResult result)
    {
        if (Posture == ExecutionPosture.Tutor)
        {
            result = new(false, $"Blocked by Tutor (Read-Only) mode: {preview}", StateMayHaveChanged: false);
            return true;
        }
        if (Posture == ExecutionPosture.DryRun)
        {
            string msg = $"[DRY RUN] Would execute: {preview}";
            OnDryRunPreview?.Invoke(msg);
            result = new(true, msg, StateMayHaveChanged: false);
            return true;
        }
        result = default!;
        return false;
    }

    private void PushMouseGuard()
    {
        if (Interlocked.Increment(ref _mouseGuardDepth) == 1)
            _hooks.SetMouseGuardActive(true);
    }

    private void PopMouseGuard()
    {
        if (Interlocked.Decrement(ref _mouseGuardDepth) <= 0)
        {
            Interlocked.Exchange(ref _mouseGuardDepth, 0);
            _hooks.SetMouseGuardActive(false);
        }
    }

    public ActionActuator(ElementRefTable refs, UiaGroundingEngine uia, InputInterruptHooks hooks)
    {
        _refs = refs;
        _uia = uia;
        _hooks = hooks;
    }

    /// <summary>
    /// Releases any held modifier keys (Ctrl/Alt/Shift/Win) immediately on interrupt/cancel
    /// so Alt+Space or Escx2 never leaves modifiers stuck down.
    /// </summary>
    public static void ReleaseAllModifiers()
    {
        var list = new List<INPUT>(ModifierVks.Length);
        foreach (ushort vk in ModifierVks)
        {
            if ((GetAsyncKeyState(vk) & 0x8000) != 0 || vk is 0x11 or 0x12 or 0x10)
            {
                bool ext = vk is 0xA3 or 0xA5 or 0x5B or 0x5C;
                list.Add(KeyInput(vk, up: true, extended: ext));
            }
        }
        if (list.Count > 0)
        {
            INPUT[] arr = list.ToArray();
            SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
        }
    }

    public static void WaitForModifiersReleased(int maxWaitMs = 220)
    {
        long deadline = Environment.TickCount64 + maxWaitMs;
        while (Environment.TickCount64 < deadline)
        {
            bool anyDown = false;
            foreach (ushort vk in ModifierVks)
            {
                if ((GetAsyncKeyState(vk) & 0x8000) != 0) { anyDown = true; break; }
            }
            if (!anyDown) return;
            Thread.Sleep(8);
        }
        ReleaseAllModifiers();
    }

    public async Task<ToolExecutionResult> ClickAsync(string? refId, int? x, int? y, string button, bool doubleClick,
        bool forceHardware, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        string btn = (button ?? "left").ToLowerInvariant();
        if (Posture != ExecutionPosture.Drive)
        {
            string targetDesc = !string.IsNullOrWhiteSpace(refId) ? $"[{refId}]" : $"({x},{y})";
            if (TryBlockForPosture($"{(doubleClick ? "double-click" : $"{btn}-click")} {targetDesc}", out var blocked))
                return blocked;
        }
        string btnCheck = btn;
        if (!string.IsNullOrWhiteSpace(refId))
        {
            if (!_refs.TryResolveFresh(refId, out SemanticElement? el, out string? error) || el is null)
                return new(false, error ?? $"Unknown element '{refId}'.", StateMayHaveChanged: false);

            if (BackgroundMode && !forceHardware && !doubleClick && btnCheck == "left" && el.Uia3Handle is { } bgHandle && el.IsEnabled)
            {
                if (!el.Bounds.IsEmpty) OnTargetHighlight?.Invoke(el.Bounds, null);
                if (_uia.TryInvokePattern(bgHandle, out string? bgDesc))
                    return new(true, $"Invoked [{el.RefId}] \"{el.Name}\" in background ({bgDesc}).");
                return new(false, $"Background mode: [{el.RefId}] \"{el.Name}\" has no non-cursor UIA Invoke pattern.", StateMayHaveChanged: false);
            }

            if (!forceHardware && !doubleClick && btn == "left" && el.Uia3Handle is { } handle && el.IsEnabled)
            {
                if (!el.Bounds.IsEmpty)
                {
                    string cap = string.IsNullOrWhiteSpace(el.Name) ? $"Click {el.Role}" : $"Click {el.Name}";
                    await MoveCursorAsync(el.Bounds.CenterX, el.Bounds.CenterY, cancellation, caption: cap).ConfigureAwait(false);
                    OnTargetHighlight?.Invoke(el.Bounds, null);
                    OnClickRipple?.Invoke(el.Bounds.CenterX, el.Bounds.CenterY);
                    OnCursorPressed?.Invoke(true);
                }
                bool invoked = _uia.TryInvokePattern(handle, out string? patternDesc);
                if (invoked)
                {
                    if (!el.Bounds.IsEmpty)
                    {
                        try { await Task.Delay(38, cancellation).ConfigureAwait(false); }
                        finally { OnCursorPressed?.Invoke(false); }
                    }
                    return new(true, $"Invoked [{el.RefId}] \"{el.Name}\" ({patternDesc}).");
                }
                OnCursorPressed?.Invoke(false);
            }

            if (el.Bounds.IsEmpty)
                return new(false, $"Element [{el.RefId}] has no screen bounds and no invoke pattern.", StateMayHaveChanged: false);

            OnTargetHighlight?.Invoke(el.Bounds, null);
            bool raised = FocusOwnerWindow(el.Hwnd);
            if (raised) await Task.Delay(45, cancellation).ConfigureAwait(false);
            await HardwareClickAsync(el.Bounds.CenterX, el.Bounds.CenterY, btn, doubleClick, cancellation,
                string.IsNullOrWhiteSpace(el.Name) ? null : $"Click {el.Name}").ConfigureAwait(false);
            return new(true, $"Clicked [{el.RefId}] \"{el.Name}\".", UsedHardwareFallback: true);
        }

        if (x.HasValue && y.HasValue)
        {
            await HardwareClickAsync(x.Value, y.Value, btn, doubleClick, cancellation).ConfigureAwait(false);
            return new(true, $"Clicked ({x.Value},{y.Value}).", UsedHardwareFallback: true);
        }

        return new(false, "Provide a numeric element id from the screen map, e.g. {\"tool\":\"interact\",\"id\":\"6\",\"op\":\"click\"}.", StateMayHaveChanged: false);
    }

    public async Task<ToolExecutionResult> ToggleAsync(string? refId, bool forceHardware, CancellationToken cancellation)
    {
        if (TryBlockForPosture($"toggle [{refId}]", out var blocked)) return blocked;
        if (string.IsNullOrWhiteSpace(refId))
            return new(false, "Provide an element id to toggle.", StateMayHaveChanged: false);
        if (!_refs.TryResolveFresh(refId, out SemanticElement? el, out string? error) || el is null)
            return new(false, error ?? $"Unknown element '{refId}'.", StateMayHaveChanged: false);

        if (!forceHardware && el.Uia3Handle is { } handle && el.IsEnabled && _uia.TryTogglePattern(handle))
        {
            if (!el.Bounds.IsEmpty) OnTargetHighlight?.Invoke(el.Bounds, null);
            return new(true, $"Toggled [{el.RefId}] \"{el.Name}\".");
        }
        if (BackgroundMode && !forceHardware)
            return new(false, $"Background mode: [{el.RefId}] \"{el.Name}\" has no UIA TogglePattern (cursor move skipped).", StateMayHaveChanged: false);
        return await ClickAsync(refId, null, null, "left", false, true, cancellation).ConfigureAwait(false);
    }

    public async Task<ToolExecutionResult> TypeAsync(string? refId, string text, bool clearFirst, bool pressEnter,
        bool forceHardware, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (Posture != ExecutionPosture.Drive)
        {
            SemanticElement? peek = !string.IsNullOrWhiteSpace(refId) ? _refs.Get(refId) : null;
            string safeTxt = peek is { IsPassword: true } or { IsRedacted: true }
                ? PrivacyRedactor.Mask : PrivacyRedactor.RedactSecrets(text ?? "");
            if (TryBlockForPosture($"type \"{safeTxt}\" into {refId ?? "focused"}{(pressEnter ? " + Enter" : "")}", out var blocked))
                return blocked;
        }
        if (text is null) return new(false, "No text provided.", StateMayHaveChanged: false);

        if (!string.IsNullOrWhiteSpace(refId))
        {
            if (!_refs.TryResolveFresh(refId, out SemanticElement? el, out string? error) || el is null)
                return new(false, error ?? $"Unknown element '{refId}'.", StateMayHaveChanged: false);

            bool isBrowserAddressBar = CdpBridge.IsBrowserProcess(UiaGroundingEngine.GetProcessName(el.Hwnd)) &&
                (el.Name.Contains("Address and search bar", StringComparison.OrdinalIgnoreCase) ||
                 el.Name.Equals("Address bar", StringComparison.OrdinalIgnoreCase));

            if (BackgroundMode && !isBrowserAddressBar && !forceHardware && el.Uia3Handle is { } bgTypeHandle && el.IsEnabled && !el.IsReadOnly)
            {
                if (_uia.TrySetValue(bgTypeHandle, text, clearFirst))
                {
                    if (!el.Bounds.IsEmpty) OnTargetHighlight?.Invoke(el.Bounds, string.IsNullOrWhiteSpace(el.Name) ? "Typing…" : el.Name);
                    return new(true, $"Filled [{el.RefId}] in background ({text.Length} chars{(pressEnter ? ", skipped Enter to avoid focus steal" : "")}).");
                }
                return new(false, $"Background mode: [{el.RefId}] does not support UIA ValuePattern.", StateMayHaveChanged: false);
            }

            if (!isBrowserAddressBar && !forceHardware && el.Uia3Handle is { } handle && el.IsEnabled && !el.IsReadOnly &&
                _uia.TrySetValue(handle, text, clearFirst))
            {
                if (!el.Bounds.IsEmpty)
                {
                    OnCursorMove?.Invoke(el.Bounds.CenterX, el.Bounds.CenterY, "Typing…");
                    OnTargetHighlight?.Invoke(el.Bounds, string.IsNullOrWhiteSpace(el.Name) ? "Typing…" : el.Name);
                }
                if (pressEnter)
                {
                    await Task.Delay(25, cancellation).ConfigureAwait(false);
                    FocusOwnerWindow(el.Hwnd);
                    _uia.TryFocus(handle);
                    SendHotkey("enter");
                }
                return new(true, $"Filled [{el.RefId}] ({text.Length} chars{(pressEnter ? " + Enter" : "")}).");
            }

            FocusOwnerWindow(el.Hwnd);
            if (isBrowserAddressBar)
            {
                await Task.Delay(20, cancellation).ConfigureAwait(false);
                SendHotkey("ctrl+l");
                await Task.Delay(20, cancellation).ConfigureAwait(false);
            }
            else
            {
                if (el.Uia3Handle is { } h2)
                {
                    _uia.TryScrollIntoView(h2);
                    _uia.TryFocus(h2);
                }
                if (!el.Bounds.IsEmpty)
                {
                    await HardwareClickAsync(el.Bounds.CenterX, el.Bounds.CenterY, "left", false, cancellation).ConfigureAwait(false);
                    await Task.Delay(16, cancellation).ConfigureAwait(false);
                }
            }
        }

        WaitForModifiersReleased(100);
        if (clearFirst)
        {
            SendHotkey("ctrl+a");
            await Task.Delay(10, cancellation).ConfigureAwait(false);
            SendHotkey("backspace");
            await Task.Delay(10, cancellation).ConfigureAwait(false);
        }

        if (text.Length >= 24)
            await PasteWithClipboardRestoreAsync(text, cancellation).ConfigureAwait(false);
        else
            SendUnicodeText(text, cancellation);

        if (pressEnter)
        {
            await Task.Delay(12, cancellation).ConfigureAwait(false);
            SendHotkey("enter");
        }
        return new(true, $"Typed {text.Length} chars{(pressEnter ? " + Enter" : "")}.", UsedHardwareFallback: true);
    }

    public async Task<ToolExecutionResult> SelectOptionAsync(string? refId, string optionText, CancellationToken cancellation)
    {
        if (TryBlockForPosture($"select \"{PrivacyRedactor.RedactSecrets(optionText ?? "")}\" in [{refId}]", out var blocked)) return blocked;
        if (string.IsNullOrWhiteSpace(refId) || string.IsNullOrWhiteSpace(optionText))
            return new(false, "Provide a dropdown id and option text.", StateMayHaveChanged: false);
        if (!_refs.TryResolveFresh(refId, out SemanticElement? el, out string? error) || el is null)
            return new(false, error ?? $"Unknown element '{refId}'.", StateMayHaveChanged: false);

        if (el.Uia3Handle is { } handle && _uia.TrySelectDropdownOption(handle, optionText))
            return new(true, $"Selected \"{optionText}\" in [{el.RefId}].");

        if (BackgroundMode)
            return new(false, $"Background mode: could not select \"{optionText}\" in [{el.RefId}] via UIA pattern (focus steal skipped).", StateMayHaveChanged: false);

        // Fallback: click dropdown, type option prefix, press Enter.
        await ClickAsync(refId, null, null, "left", false, true, cancellation).ConfigureAwait(false);
        await Task.Delay(120, cancellation).ConfigureAwait(false);
        SendUnicodeText(optionText, cancellation);
        await Task.Delay(60, cancellation).ConfigureAwait(false);
        SendHotkey("enter");
        return new(true, $"Selected \"{optionText}\" in [{el.RefId}] via keyboard fallback.", UsedHardwareFallback: true);
    }

    public async Task<ToolExecutionResult> HoverAsync(string? refId, int? x, int? y, CancellationToken cancellation)
    {
        (int tx, int ty)? pt = ResolvePoint(refId, x, y);
        if (pt is null) return new(false, "Provide a valid element id or coordinates to hover.", StateMayHaveChanged: false);
        await MoveCursorAsync(pt.Value.tx, pt.Value.ty, cancellation, caption: "Hovering…").ConfigureAwait(false);
        return new(true, $"Hovered at ({pt.Value.tx},{pt.Value.ty}).", StateMayHaveChanged: false);
    }

    public async Task<ToolExecutionResult> DragAsync(string? fromRef, int? fromX, int? fromY, string? toRef, int? toX, int? toY,
        CancellationToken cancellation)
    {
        if (TryBlockForPosture($"drag {fromRef ?? $"({fromX},{fromY})"} -> {toRef ?? $"({toX},{toY})"}", out var blocked)) return blocked;
        (int sx, int sy)? start = ResolvePoint(fromRef, fromX, fromY);
        (int ex, int ey)? end = ResolvePoint(toRef, toX, toY);
        if (start is null || end is null)
            return new(false, "Provide valid start and end targets for drag.", StateMayHaveChanged: false);

        PushMouseGuard();
        try
        {
            await MoveCursorAsync(start.Value.sx, start.Value.sy, cancellation).ConfigureAwait(false);
            OnCursorPressed?.Invoke(true);
            SendMouseButton(MOUSEEVENTF_LEFTDOWN);
            await Task.Delay(32, cancellation).ConfigureAwait(false);
            await MoveCursorAsync(end.Value.ex, end.Value.ey, cancellation, forceSmooth: true).ConfigureAwait(false);
            await Task.Delay(32, cancellation).ConfigureAwait(false);
            SendMouseButton(MOUSEEVENTF_LEFTUP);
            OnCursorPressed?.Invoke(false);
            return new(true, $"Dragged ({start.Value.sx},{start.Value.sy}) -> ({end.Value.ex},{end.Value.ey}).");
        }
        finally
        {
            SendMouseButton(MOUSEEVENTF_LEFTUP);
            OnCursorPressed?.Invoke(false);
            PopMouseGuard();
        }
    }

    public async Task<ToolExecutionResult> ScrollAsync(string? refId, string direction, int amount, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (TryBlockForPosture($"scroll {refId ?? "window"} {direction} ({amount})", out var blocked)) return blocked;
        string dir = (direction ?? "down").ToLowerInvariant();
        int steps = Math.Clamp(amount, 1, 20);

        if (!string.IsNullOrWhiteSpace(refId) && _refs.TryResolveFresh(refId, out SemanticElement? el, out _) && el is not null)
        {
            if (el.Uia3Handle is { } handle && _uia.TryScrollPattern(handle, dir, steps))
                return new(true, $"Scrolled [{el.RefId}] {dir}.");
            if (BackgroundMode)
                return new(false, $"Background mode: [{el.RefId}] has no UIA ScrollPattern (cursor move skipped).", StateMayHaveChanged: false);
            if (!el.Bounds.IsEmpty)
                await MoveCursorAsync(el.Bounds.CenterX, el.Bounds.CenterY, cancellation).ConfigureAwait(false);
        }
        else if (BackgroundMode)
        {
            return new(false, "Background mode: provide an element ref supporting UIA ScrollPattern.", StateMayHaveChanged: false);
        }

        int delta = steps * 120;
        var input = new INPUT { type = INPUT_MOUSE };
        if (dir is "left" or "right")
        {
            input.U.mi.dwFlags = MOUSEEVENTF_HWHEEL;
            input.U.mi.mouseData = unchecked((uint)(dir == "right" ? delta : -delta));
        }
        else
        {
            input.U.mi.dwFlags = MOUSEEVENTF_WHEEL;
            input.U.mi.mouseData = unchecked((uint)(dir == "up" ? delta : -delta));
        }
        input.U.mi.dwExtraInfo = InputInterruptHooks.SyntheticMarker;
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
        return new(true, $"Scrolled {dir} ({steps} ticks).");
    }

    public async Task HardwareClickAsync(int x, int y, string button, bool doubleClick, CancellationToken cancellation, string? caption = null)
    {
        if (TryBlockForPosture($"{(doubleClick ? "double-click" : $"{button}-click")} ({x},{y})", out _)) return;
        PushMouseGuard();
        try
        {
            await MoveCursorAsync(x, y, cancellation, caption: caption).ConfigureAwait(false);
            (uint down, uint up) = button switch
            {
                "right" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
                "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
                _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
            };
            int count = doubleClick ? 2 : 1;
            for (int i = 0; i < count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                OnClickRipple?.Invoke(x, y);
                OnCursorPressed?.Invoke(true);
                SendMouseButton(down);
                await Task.Delay(38, cancellation).ConfigureAwait(false);
                SendMouseButton(up);
                OnCursorPressed?.Invoke(false);
                if (i + 1 < count) await Task.Delay(56, cancellation).ConfigureAwait(false);
            }
        }
        finally
        {
            OnCursorPressed?.Invoke(false);
            PopMouseGuard();
        }
    }

    internal static int ComputeHumanGlideDurationMs(double distPx, MouseSpeed speed, bool isDrag)
    {
        // Fitts's Law logarithmic glide curve so tiny hops stay snappy while cross-screen sweeps feel graceful.
        double fitts = Math.Clamp(115.0 + 72.0 * Math.Log2(1.0 + Math.Max(0.0, distPx) / 42.0), 115.0, 520.0);
        double mult = speed switch
        {
            MouseSpeed.Instant => isDrag ? 0.55 : 0.36,
            MouseSpeed.Fast => isDrag ? 0.95 : 0.86,
            MouseSpeed.Smooth => 1.22,
            MouseSpeed.Slow => 1.68,
            _ => 0.86,
        };
        return (int)Math.Clamp(Math.Round(fitts * mult), speed == MouseSpeed.Instant ? 65 : 105, 860);
    }

    internal static (int X, int Y) SampleHumanPathPoint(
        double x0, double y0, double x1, double y1,
        double c1x, double c1y, double c2x, double c2y, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        // Minimum-jerk trajectory (10t^3 - 15t^4 + 6t^5): zero velocity and acceleration at start & settle.
        double s = t * t * t * (10.0 + t * (-15.0 + 6.0 * t));
        double u = 1.0 - s;
        double u2 = u * u;
        double s2 = s * s;
        double bx = u2 * u * x0 + 3.0 * u2 * s * c1x + 3.0 * u * s2 * c2x + s2 * s * x1;
        double by = u2 * u * y0 + 3.0 * u2 * s * c1y + 3.0 * u * s2 * c2y + s2 * s * y1;
        return ((int)Math.Round(bx), (int)Math.Round(by));
    }

    public async Task MoveCursorAsync(int targetX, int targetY, CancellationToken cancellation, bool forceSmooth = false, string? caption = null)
    {
        OnCursorMove?.Invoke(targetX, targetY, caption);
        if (Posture != ExecutionPosture.Drive || BackgroundMode) return;
        GetCursorPos(out POINT cur);
        double dx = targetX - cur.X;
        double dy = targetY - cur.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < 2.0)
        {
            SendMouseMove(targetX, targetY);
            return;
        }

        int durationMs = ComputeHumanGlideDurationMs(dist, Speed, isDrag: forceSmooth);
        double side = Random.Shared.Next(2) == 0 ? 1.0 : -1.0;
        double arcFactor = forceSmooth ? 0.032 : (0.075 + Random.Shared.NextDouble() * 0.055);
        double arc1 = Math.Clamp(dist * arcFactor, 0.0, forceSmooth ? 22.0 : 68.0) * side;
        double arc2 = arc1 * (0.42 + Random.Shared.NextDouble() * 0.28);
        double nxUnit = -dy / dist;
        double nyUnit = dx / dist;

        double c1x = cur.X + dx * 0.28 + nxUnit * arc1;
        double c1y = cur.Y + dy * 0.28 + nyUnit * arc1;
        double c2x = cur.X + dx * 0.72 + nxUnit * arc2;
        double c2y = cur.Y + dy * 0.72 + nyUnit * arc2;

        PushMouseGuard();
        _ = timeBeginPeriod(1);
        try
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                double elapsed = sw.Elapsed.TotalMilliseconds;
                if (elapsed >= durationMs) break;
                double t = elapsed / durationMs;
                var (px, py) = SampleHumanPathPoint(cur.X, cur.Y, targetX, targetY, c1x, c1y, c2x, c2y, t);
                SendMouseMove(px, py);
                double remain = durationMs - sw.Elapsed.TotalMilliseconds;
                if (remain <= 1.0) break;
                await Task.Delay(remain >= 8.0 ? 6 : 2, cancellation).ConfigureAwait(false);
            }
            SendMouseMove(targetX, targetY);
        }
        finally
        {
            _ = timeEndPeriod(1);
            PopMouseGuard();
        }
    }

    public static (int PhysX, int PhysY) MapNormalizedToClient(ScreenRect clientBounds, double normX, double normY)
    {
        double nx = Math.Clamp(normX, 0.0, 1000.0) / 1000.0;
        double ny = Math.Clamp(normY, 0.0, 1000.0) / 1000.0;
        int px = clientBounds.X + (int)Math.Round(clientBounds.Width * nx);
        int py = clientBounds.Y + (int)Math.Round(clientBounds.Height * ny);
        return (px, py);
    }

    public async Task<ToolExecutionResult> ClickNormalizedAsync(nint hwnd, double normX, double normY, string button, bool doubleClick, CancellationToken cancellation)
    {
        // Use the EXACT same DWMWA_EXTENDED_FRAME_BOUNDS frame as CaptureSetOfMarkPng so vision clicks hit 1:1!
        ScreenRect frame = ScreenCaptureEngine.GetCaptureFrameBounds(hwnd);
        if (frame.IsEmpty) return new(false, "Target window has no visible bounds.", StateMayHaveChanged: false);
        var (px, py) = MapNormalizedToClient(frame, normX, normY);
        bool raised = FocusOwnerWindow(hwnd);
        if (raised) await Task.Delay(35, cancellation).ConfigureAwait(false);
        await HardwareClickAsync(px, py, button, doubleClick, cancellation, $"Click ({normX:0},{normY:0})").ConfigureAwait(false);
        return new(true, $"Clicked vision point ({normX:0},{normY:0}) -> ({px},{py}).", UsedHardwareFallback: true);
    }

    public async Task<ToolExecutionResult> DragNormalizedAsync(nint hwnd, double nx0, double ny0, double nx1, double ny1, CancellationToken cancellation)
    {
        ScreenRect frame = ScreenCaptureEngine.GetCaptureFrameBounds(hwnd);
        if (frame.IsEmpty) return new(false, "Target window has no visible bounds.", StateMayHaveChanged: false);
        var (sx, sy) = MapNormalizedToClient(frame, nx0, ny0);
        var (ex, ey) = MapNormalizedToClient(frame, nx1, ny1);
        bool raised = FocusOwnerWindow(hwnd);
        if (raised) await Task.Delay(35, cancellation).ConfigureAwait(false);
        await SmoothPointerDragAsync(sx, sy, ex, ey, cancellation).ConfigureAwait(false);
        return new(true, $"Dragged ({nx0:0},{ny0:0}) → ({nx1:0},{ny1:0}).", UsedHardwareFallback: true);
    }

    /// <summary>
    /// Smooth multi-packet pointer drag (14–20 interpolated pointermove steps with explicit down/up holds)
    /// required by web chessboards (chess.com, lichess, react-chessboard, canvas boards) so HTML5/Pointer
    /// drag listeners never drop pieces or ignore instant teleport drags.
    /// </summary>
    public async Task SmoothPointerDragAsync(int sx, int sy, int ex, int ey, CancellationToken cancellation, string? caption = null)
    {
        if (TryBlockForPosture($"drag ({sx},{sy}) -> ({ex},{ey})", out _)) return;
        PushMouseGuard();
        _ = timeBeginPeriod(1);
        try
        {
            await MoveCursorAsync(sx, sy, cancellation, forceSmooth: false, caption: caption ?? "Picking up…").ConfigureAwait(false);
            await Task.Delay(30, cancellation).ConfigureAwait(false);
            OnCursorPressed?.Invoke(true);
            SendMouseButton(MOUSEEVENTF_LEFTDOWN);
            await Task.Delay(48, cancellation).ConfigureAwait(false);

            double dx = ex - sx;
            double dy = ey - sy;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            int steps = Math.Clamp((int)Math.Round(dist / 16.0), 10, 22);
            int stepDelayMs = Math.Clamp(190 / steps, 8, 18);
            for (int i = 1; i <= steps; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                double t = i / (double)steps;
                // Smoothstep easing so browser drag-threshold triggers cleanly and lands gently on destination square.
                double s = t * t * (3.0 - 2.0 * t);
                int px = sx + (int)Math.Round(dx * s);
                int py = sy + (int)Math.Round(dy * s);
                SendMouseMove(px, py);
                OnCursorMove?.Invoke(px, py, caption ?? "Moving…");
                await Task.Delay(stepDelayMs, cancellation).ConfigureAwait(false);
            }
            SendMouseMove(ex, ey);
            await Task.Delay(48, cancellation).ConfigureAwait(false);
            SendMouseButton(MOUSEEVENTF_LEFTUP);
            OnCursorPressed?.Invoke(false);
            OnClickRipple?.Invoke(ex, ey);
            await Task.Delay(28, cancellation).ConfigureAwait(false);
        }
        finally
        {
            SendMouseButton(MOUSEEVENTF_LEFTUP);
            OnCursorPressed?.Invoke(false);
            _ = timeEndPeriod(1);
            PopMouseGuard();
        }
    }

    public async Task ClickAndClickMoveAsync(int sx, int sy, int ex, int ey, CancellationToken cancellation, string? caption = null)
    {
        await HardwareClickAsync(sx, sy, "left", false, cancellation, caption ?? "Select").ConfigureAwait(false);
        await Task.Delay(110, cancellation).ConfigureAwait(false);
        await HardwareClickAsync(ex, ey, "left", false, cancellation, caption ?? "Move").ConfigureAwait(false);
    }

    public async Task<ToolExecutionResult> DrawCanvasClockAsync(nint hwnd, double cxNorm, double cyNorm, double radiusNorm, DateTime time, CancellationToken cancellation)
    {
        if (TryBlockForPosture($"draw clock ({cxNorm:0},{cyNorm:0})", out var blocked)) return blocked;
        ScreenRect client = ScreenCaptureEngine.GetCaptureFrameBounds(hwnd);
        if (client.IsEmpty) return new(false, "Target window has no visible client area.", StateMayHaveChanged: false);
        bool raised = FocusOwnerWindow(hwnd);
        if (raised) await Task.Delay(40, cancellation).ConfigureAwait(false);
        int cx = client.X + (int)Math.Round(client.Width * Math.Clamp(cxNorm, 150, 850) / 1000.0);
        int cy = client.Y + (int)Math.Round(client.Height * Math.Clamp(cyNorm, 150, 850) / 1000.0);
        int r = (int)Math.Round(Math.Min(client.Width, client.Height) * Math.Clamp(radiusNorm, 50, 350) / 1000.0);

        // 1. Circle rim
        var rim = new List<(int X, int Y)>(25);
        for (int i = 0; i <= 24; i++)
        {
            double a = i * Math.PI * 2.0 / 24.0;
            rim.Add((cx + (int)Math.Round(Math.Cos(a) * r), cy + (int)Math.Round(Math.Sin(a) * r)));
        }
        await DrawStrokePointsAsync(rim, cancellation).ConfigureAwait(false);

        // 2. Hour hand
        double hourAng = ((time.Hour % 12) + time.Minute / 60.0) * Math.PI * 2.0 / 12.0 - Math.PI / 2.0;
        await DrawStrokePointsAsync([(cx, cy), (cx + (int)Math.Round(Math.Cos(hourAng) * r * 0.52), cy + (int)Math.Round(Math.Sin(hourAng) * r * 0.52))], cancellation).ConfigureAwait(false);

        // 3. Minute hand
        double minAng = time.Minute * Math.PI * 2.0 / 60.0 - Math.PI / 2.0;
        await DrawStrokePointsAsync([(cx, cy), (cx + (int)Math.Round(Math.Cos(minAng) * r * 0.78), cy + (int)Math.Round(Math.Sin(minAng) * r * 0.78))], cancellation).ConfigureAwait(false);

        return new(true, $"Drew live clock showing {time:h:mm tt} on canvas.", UsedHardwareFallback: true);
    }

    public async Task DrawStrokePointsAsync(IReadOnlyList<(int X, int Y)> pts, CancellationToken cancellation)
    {
        if (pts.Count < 2) return;
        if (TryBlockForPosture($"draw stroke ({pts.Count} pts)", out _)) return;
        PushMouseGuard();
        try
        {
            await MoveCursorAsync(pts[0].X, pts[0].Y, cancellation, forceSmooth: false, caption: "Drawing…").ConfigureAwait(false);
            await Task.Delay(25, cancellation).ConfigureAwait(false);
            OnCursorPressed?.Invoke(true);
            SendMouseButton(MOUSEEVENTF_LEFTDOWN);
            await Task.Delay(25, cancellation).ConfigureAwait(false);
            for (int i = 1; i < pts.Count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                SendMouseMove(pts[i].X, pts[i].Y);
                OnCursorMove?.Invoke(pts[i].X, pts[i].Y, "Drawing…");
                await Task.Delay(pts.Count > 10 ? 12 : 24, cancellation).ConfigureAwait(false);
            }
            SendMouseButton(MOUSEEVENTF_LEFTUP);
            OnCursorPressed?.Invoke(false);
            await Task.Delay(30, cancellation).ConfigureAwait(false);
        }
        finally
        {
            SendMouseButton(MOUSEEVENTF_LEFTUP);
            OnCursorPressed?.Invoke(false);
            PopMouseGuard();
        }
    }

    public bool SendHotkey(string combo)
    {
        if (Posture != ExecutionPosture.Drive)
        {
            if (Posture == ExecutionPosture.DryRun)
                OnDryRunPreview?.Invoke($"[DRY RUN] Would press hotkey: {combo}");
            return Posture == ExecutionPosture.DryRun;
        }
        if (string.IsNullOrWhiteSpace(combo)) return false;
        string[] parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var vks = new List<(ushort Vk, bool Extended)>(parts.Length);
        foreach (string part in parts)
        {
            if (!TryMapKey(part, out ushort vk, out bool extended))
                return false;
            vks.Add((vk, extended));
        }
        if (vks.Count == 0) return false;

        int size = Marshal.SizeOf<INPUT>();
        try
        {
            if (vks.Any(v => v.Vk == 0x1B))
                _hooks.NotifySyntheticInput(240);

            if (vks.Count == 1)
            {
                // Games & debounced Chromium/canvas listeners (e.g. 2048) drop 0 ms down+up pairs.
                SendInput(1, [KeyInput(vks[0].Vk, up: false, extended: vks[0].Extended)], size);
                Thread.Sleep(20);
                SendInput(1, [KeyInput(vks[0].Vk, up: true, extended: vks[0].Extended)], size);
                return true;
            }

            var downs = new INPUT[vks.Count];
            for (int i = 0; i < vks.Count; i++)
                downs[i] = KeyInput(vks[i].Vk, up: false, extended: vks[i].Extended);
            SendInput((uint)downs.Length, downs, size);
            Thread.Sleep(10);

            var ups = new INPUT[vks.Count];
            for (int i = 0; i < vks.Count; i++)
                ups[i] = KeyInput(vks[vks.Count - 1 - i].Vk, up: true, extended: vks[vks.Count - 1 - i].Extended);
            SendInput((uint)ups.Length, ups, size);
            return true;
        }
        catch
        {
            ReleaseAllModifiers();
            return false;
        }
    }

    public async Task<bool> SendHotkeyAsync(string combo, CancellationToken cancellation = default)
    {
        if (Posture != ExecutionPosture.Drive)
        {
            if (Posture == ExecutionPosture.DryRun)
                OnDryRunPreview?.Invoke($"[DRY RUN] Would press hotkey: {combo}");
            return Posture == ExecutionPosture.DryRun;
        }
        if (string.IsNullOrWhiteSpace(combo)) return false;
        string[] parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var vks = new List<(ushort Vk, bool Extended)>(parts.Length);
        foreach (string part in parts)
        {
            if (!TryMapKey(part, out ushort vk, out bool extended))
                return false;
            vks.Add((vk, extended));
        }
        if (vks.Count == 0) return false;

        int size = Marshal.SizeOf<INPUT>();
        try
        {
            if (vks.Any(v => v.Vk == 0x1B))
                _hooks.NotifySyntheticInput(240);

            if (vks.Count == 1)
            {
                SendInput(1, [KeyInput(vks[0].Vk, up: false, extended: vks[0].Extended)], size);
                await Task.Delay(24, cancellation).ConfigureAwait(false);
                SendInput(1, [KeyInput(vks[0].Vk, up: true, extended: vks[0].Extended)], size);
                return true;
            }

            // Hold modifiers slightly before main key so Chromium/Electron/DirectInput register combos cleanly.
            var modDowns = new INPUT[vks.Count - 1];
            for (int i = 0; i < vks.Count - 1; i++)
                modDowns[i] = KeyInput(vks[i].Vk, up: false, extended: vks[i].Extended);
            SendInput((uint)modDowns.Length, modDowns, size);
            await Task.Delay(8, cancellation).ConfigureAwait(false);
            SendInput(1, [KeyInput(vks[^1].Vk, up: false, extended: vks[^1].Extended)], size);
            await Task.Delay(18, cancellation).ConfigureAwait(false);

            var ups = new INPUT[vks.Count];
            for (int i = 0; i < vks.Count; i++)
                ups[i] = KeyInput(vks[vks.Count - 1 - i].Vk, up: true, extended: vks[vks.Count - 1 - i].Extended);
            SendInput((uint)ups.Length, ups, size);
            return true;
        }
        catch
        {
            ReleaseAllModifiers();
            return false;
        }
    }

    /// <summary>
    /// High-precision Unicode typing (handles surrogate pairs / emojis / symbols cleanly, zero 15.6ms timer stall).
    /// Uses a Stopwatch spin-yield gap (~1 ms) instead of Thread.Sleep(1), so 40 chars type in ~40 ms instead of 603 ms!
    /// </summary>
    public void SendUnicodeText(string text, CancellationToken cancellation)
    {
        if (Posture != ExecutionPosture.Drive)
        {
            if (Posture == ExecutionPosture.DryRun)
                OnDryRunPreview?.Invoke($"[DRY RUN] Would type: \"{PrivacyRedactor.RedactSecrets(text)}\"");
            return;
        }
        if (string.IsNullOrEmpty(text)) return;
        int size = Marshal.SizeOf<INPUT>();
        long gapTicks = Stopwatch.Frequency / 1000; // 1 ms
        for (int i = 0; i < text.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            char ch = text[i];
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                INPUT[] enter = [KeyInput(0x0D, false, false), KeyInput(0x0D, true, false)];
                SendInput(2, enter, size);
            }
            else if (ch == '\t')
            {
                INPUT[] tab = [KeyInput(0x09, false, false), KeyInput(0x09, true, false)];
                SendInput(2, tab, size);
            }
            else if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                char lo = text[++i];
                INPUT[] pair = [UnicodeInput(ch, false), UnicodeInput(lo, false), UnicodeInput(ch, true), UnicodeInput(lo, true)];
                SendInput(4, pair, size);
            }
            else
            {
                SendInput(1, [UnicodeInput(ch, false)], size);
                SendInput(1, [UnicodeInput(ch, true)], size);
            }
            if (i + 1 < text.Length)
            {
                long target = Stopwatch.GetTimestamp() + gapTicks;
                while (Stopwatch.GetTimestamp() < target)
                    Thread.SpinWait(64);
            }
        }
    }

    /// <summary>
    /// Inserts long text or dictation instantaneously via clipboard paste while saving & restoring
    /// the user's previous clipboard contents reliably (VS Code, Chrome, WhatsApp, Notepad safe).
    /// </summary>
    public async Task PasteWithClipboardRestoreAsync(string text, CancellationToken cancellation)
    {
        if (Posture != ExecutionPosture.Drive)
        {
            if (Posture == ExecutionPosture.DryRun)
                OnDryRunPreview?.Invoke($"[DRY RUN] Would paste: \"{PrivacyRedactor.RedactSecrets(text)}\"");
            return;
        }
        if (string.IsNullOrEmpty(text)) return;
        WaitForModifiersReleased(150);

        (bool HasData, string? SavedText, Dictionary<string, object?>? Formats) backup = await RunOnStaAsync(() =>
        {
            for (int i = 0; i < 6; i++)
            {
                try
                {
                    var formats = new Dictionary<string, object?>(StringComparer.Ordinal);
                    string? savedText = null;
                    bool hasData = false;
                    IDataObject? dobj = Clipboard.GetDataObject();
                    if (dobj is not null)
                    {
                        if (dobj.GetDataPresent(DataFormats.UnicodeText))
                        {
                            savedText = dobj.GetData(DataFormats.UnicodeText) as string;
                            hasData = true;
                        }
                        else
                        {
                            foreach (string fmt in dobj.GetFormats(false))
                            {
                                if (fmt == DataFormats.Bitmap || fmt == DataFormats.FileDrop || fmt == DataFormats.Rtf || fmt == DataFormats.Html)
                                {
                                    formats[fmt] = dobj.GetData(fmt, false);
                                    hasData = true;
                                }
                            }
                        }
                    }
                    Clipboard.SetText(text);
                    return (hasData, savedText, formats);
                }
                catch (ExternalException) { Thread.Sleep(25); }
            }
            return (false, (string?)null, (Dictionary<string, object?>?)null);
        }).ConfigureAwait(false);

        try
        {
            await Task.Delay(25, cancellation).ConfigureAwait(false);
            SendHotkey("ctrl+v");
            // Give Chromium/Electron/VS Code/WhatsApp time to read CF_UNICODETEXT before restoring.
            await Task.Delay(110, cancellation).ConfigureAwait(false);
        }
        finally
        {
            if (backup.HasData)
            {
                _ = await RunOnStaAsync(() =>
                {
                    for (int i = 0; i < 6; i++)
                    {
                        try
                        {
                            if (backup.SavedText is not null)
                            {
                                Clipboard.SetText(backup.SavedText);
                            }
                            else if (backup.Formats is { Count: > 0 })
                            {
                                var restore = new DataObject();
                                foreach (var kv in backup.Formats)
                                    if (kv.Value is not null) restore.SetData(kv.Key, kv.Value);
                                Clipboard.SetDataObject(restore, true);
                            }
                            return true;
                        }
                        catch (ExternalException) { Thread.Sleep(25); }
                    }
                    return false;
                }).ConfigureAwait(false);
            }
            else
            {
                _ = await RunOnStaAsync(() => { try { Clipboard.Clear(); } catch { } return true; }).ConfigureAwait(false);
            }
        }
    }

    private void SendMouseMove(int x, int y)
    {
        _hooks.NotifySyntheticCursorPosition(x, y);
        int vx = GetSystemMetrics(76 /* SM_XVIRTUALSCREEN */);
        int vy = GetSystemMetrics(77 /* SM_YVIRTUALSCREEN */);
        int vw = Math.Max(1, GetSystemMetrics(78 /* SM_CXVIRTUALSCREEN */));
        int vh = Math.Max(1, GetSystemMetrics(79 /* SM_CYVIRTUALSCREEN */));
        int normX = vw <= 1 ? 0 : (int)Math.Round((x - vx) * 65535.0 / (vw - 1));
        int normY = vh <= 1 ? 0 : (int)Math.Round((y - vy) * 65535.0 / (vh - 1));
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = Math.Clamp(normX, 0, 65535),
                    dy = Math.Clamp(normY, 0, 65535),
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
                    dwExtraInfo = InputInterruptHooks.SyntheticMarker,
                },
            },
        };
        Interlocked.Increment(ref _syntheticSendCount);
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private void SendMouseButton(uint flags)
    {
        _hooks.NotifySyntheticInput(160);
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT { dwFlags = flags, dwExtraInfo = InputInterruptHooks.SyntheticMarker },
            },
        };
        Interlocked.Increment(ref _syntheticSendCount);
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private (int sx, int sy)? ResolvePoint(string? refId, int? x, int? y)
    {
        if (!string.IsNullOrWhiteSpace(refId) && _refs.TryResolveFresh(refId, out SemanticElement? el, out _) &&
            el is not null && !el.Bounds.IsEmpty)
            return (el.Bounds.CenterX, el.Bounds.CenterY);
        if (x.HasValue && y.HasValue) return (x.Value, y.Value);
        return null;
    }

    public static bool FocusOwnerWindow(nint hwnd)
    {
        if (hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd)) return false;
        nint root = GetAncestor(hwnd, 2 /* GA_ROOT */);
        if (root == 0) root = hwnd;
        if (GetForegroundWindow() == root && !IsIconic(root)) return false;
        if (IsIconic(root)) ShowWindow(root, 9 /* SW_RESTORE */);

        // AttachThreadInput trick bypasses Windows foreground-lock cleanly when restoring focus after Alt+Space.
        uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        uint targetThread = GetWindowThreadProcessId(root, out _);
        uint curThread = GetCurrentThreadId();
        bool attachedFg = fgThread != 0 && fgThread != curThread && AttachThreadInput(curThread, fgThread, true);
        bool attachedTarget = targetThread != 0 && targetThread != curThread && targetThread != fgThread && AttachThreadInput(curThread, targetThread, true);
        try
        {
            BringWindowToTop(root);
            SetForegroundWindow(root);
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(curThread, targetThread, false);
            if (attachedFg) AttachThreadInput(curThread, fgThread, false);
        }
        return true;
    }

    private static Task<T> RunOnStaAsync<T>(Func<T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.SetResult(work()); }
            catch (Exception ex) { tcs.SetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static INPUT KeyInput(ushort vk, bool up, bool extended) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = (ushort)MapVirtualKeyW(vk, 0 /* MAPVK_VK_TO_VSC */),
                dwFlags = (up ? KEYEVENTF_KEYUP : 0) | (extended ? KEYEVENTF_EXTENDEDKEY : 0),
                dwExtraInfo = InputInterruptHooks.SyntheticMarker,
            },
        },
    };

    private static INPUT UnicodeInput(char ch, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        U = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wScan = ch,
                dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0),
                dwExtraInfo = InputInterruptHooks.SyntheticMarker,
            },
        },
    };

    public static bool TryMapKey(string raw, out ushort vk, out bool extended)
    {
        extended = false;
        string k = raw.Trim().ToLowerInvariant();
        if (k.StartsWith("key ", StringComparison.Ordinal) || k.StartsWith("key_", StringComparison.Ordinal) || k.StartsWith("key-", StringComparison.Ordinal))
            k = k[4..].Trim();
        string compact = k.Replace(" ", "", StringComparison.Ordinal)
                          .Replace("_", "", StringComparison.Ordinal)
                          .Replace("-", "", StringComparison.Ordinal);
        switch (compact)
        {
            case "ctrl" or "control" or "lctrl": vk = 0x11; return true;
            case "rctrl": vk = 0xA3; extended = true; return true;
            case "alt" or "menu" or "lalt": vk = 0x12; return true;
            case "ralt": vk = 0xA5; extended = true; return true;
            case "shift" or "lshift": vk = 0x10; return true;
            case "rshift": vk = 0xA1; return true;
            case "win" or "lwin" or "meta" or "super" or "cmd": vk = 0x5B; extended = true; return true;
            case "enter" or "return" or "cr": vk = 0x0D; return true;
            case "esc" or "escape": vk = 0x1B; return true;
            case "tab": vk = 0x09; return true;
            case "space" or "spacebar": vk = 0x20; return true;
            case "backspace" or "bs": vk = 0x08; return true;
            case "delete" or "del": vk = 0x2E; extended = true; return true;
            case "insert" or "ins": vk = 0x2D; extended = true; return true;
            case "home": vk = 0x24; extended = true; return true;
            case "end": vk = 0x23; extended = true; return true;
            case "pgup" or "pageup": vk = 0x21; extended = true; return true;
            case "pgdn" or "pagedown": vk = 0x22; extended = true; return true;
            case "left" or "arrowleft" or "leftarrow" or "keyleft": vk = 0x25; extended = true; return true;
            case "up" or "arrowup" or "uparrow" or "keyup": vk = 0x26; extended = true; return true;
            case "right" or "arrowright" or "rightarrow" or "keyright": vk = 0x27; extended = true; return true;
            case "down" or "arrowdown" or "downarrow" or "keydown": vk = 0x28; extended = true; return true;
            case "capslock": vk = 0x14; return true;
            case "printscreen" or "prtsc": vk = 0x2C; extended = true; return true;
            case "volumemute" or "mute": vk = 0xAD; extended = true; return true;
            case "volumedown": vk = 0xAE; extended = true; return true;
            case "volumeup": vk = 0xAF; extended = true; return true;
            case "medianext" or "nexttrack": vk = 0xB0; extended = true; return true;
            case "mediaprev" or "prevtrack" or "previoustrack": vk = 0xB1; extended = true; return true;
            case "mediastop": vk = 0xB2; extended = true; return true;
            case "mediaplaypause" or "playpause": vk = 0xB3; extended = true; return true;
            case "-" or "minus" or "hyphen": vk = 0xBD; return true;
            case "=" or "plus" or "equal" or "equals": vk = 0xBB; return true;
            case "," or "comma": vk = 0xBC; return true;
            case "." or "period": vk = 0xBE; return true;
            case "/" or "slash": vk = 0xBF; return true;
            case ";" or "semicolon": vk = 0xBA; return true;
            case "[" or "lbracket": vk = 0xDB; return true;
            case "]" or "rbracket": vk = 0xDD; return true;
            case "\\" or "backslash": vk = 0xDC; return true;
            case "`" or "tilde" or "backtick": vk = 0xC0; return true;
        }
        if (k.Length == 1)
        {
            char c = k[0];
            if (c is >= 'a' and <= 'z') { vk = (ushort)(c - 'a' + 0x41); return true; }
            if (c is >= '0' and <= '9') { vk = (ushort)c; return true; }
        }
        if (compact.StartsWith('f') && int.TryParse(compact[1..], out int fn) && fn is >= 1 and <= 24)
        {
            vk = (ushort)(0x6F + fn);
            return true;
        }
        vk = 0;
        return false;
    }

    public static bool IsLikelyHotkeyOrSpecialKey(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.Length > 36) return false;
        if (s.Contains('+', StringComparison.Ordinal))
        {
            string[] parts = s.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return parts.Length >= 2 && parts.All(p => TryMapKey(p, out _, out _));
        }
        string k = s.ToLowerInvariant();
        if (k.StartsWith("key ", StringComparison.Ordinal) || k.StartsWith("key_", StringComparison.Ordinal) || k.StartsWith("key-", StringComparison.Ordinal))
            return TryMapKey(k, out _, out _);
        string compact = k.Replace(" ", "", StringComparison.Ordinal)
                          .Replace("_", "", StringComparison.Ordinal)
                          .Replace("-", "", StringComparison.Ordinal);
        if (compact is "up" or "down" or "left" or "right"
            or "arrowup" or "arrowdown" or "arrowleft" or "arrowright"
            or "leftarrow" or "rightarrow" or "uparrow" or "downarrow"
            or "enter" or "return" or "esc" or "escape" or "tab"
            or "space" or "spacebar" or "backspace" or "bs"
            or "del" or "delete" or "ins" or "insert"
            or "home" or "end" or "pgup" or "pgdn" or "pageup" or "pagedown")
            return true;
        return compact.StartsWith('f') && int.TryParse(compact[1..], out int fn) && fn is >= 1 and <= 24;
    }

    public static bool IsAmbiguousWordKey(string raw)
    {
        string compact = raw.Trim().ToLowerInvariant();
        return compact is "up" or "down" or "left" or "right"
            or "space" or "enter" or "return" or "tab"
            or "home" or "end" or "delete" or "insert" or "escape";
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion U; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public nuint dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public nuint dwExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint gaFlags);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindow(nint hWnd, int nCmdShow);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool BringWindowToTop(nint hWnd);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint uPeriod);
}
