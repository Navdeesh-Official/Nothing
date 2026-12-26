using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Nothing.ComputerUse;

internal sealed record UserInteractionEvent(
    nint ElementHwnd,
    nint RootHwnd,
    string Name,
    ScreenRect Bounds,
    int ControlTypeId);

internal interface IPerceptionProvider
{
    SemanticSnapshot CaptureSnapshot(nint preferredHwnd = 0, bool resetRefs = false, int maxNodes = 128);
    Task<bool> WaitForSettleAsync(int initialWaitMs, int settleQuietMs, int maxWaitMs, CancellationToken cancellation);
}

internal sealed class UiaGroundingEngine : IDisposable, IPerceptionProvider
{
    public const int DefaultMaxBudgetTokens = 550;
    private const int MaxBudgetChars = 2200; // ~550 tokens: keeps real inputs/buttons visible even on Chrome/Office
    public const int RemoteMaxBudgetChars = 4800; // ~1200 tokens for large-context cloud models
    private const int DefaultMaxElements = 128;
    private const int MaxRawFetch = 900;

    private readonly ElementRefTable _refs;
    private readonly BlockingCollection<Action> _mtaQueue = new();
    private readonly Thread _mtaThread;
    private readonly ManualResetEventSlim _mtaReady = new(false);

    // Owned strictly by _mtaThread:
    private IUIAutomation? _automation;
    private IUIAutomationCacheRequest? _snapshotCache;
    private IUIAutomationCacheRequest? _eventCache;
    private IUIAutomationCacheRequest? _nameOnlyCache;
    private IUIAutomationCondition? _snapshotCondition;
    private IUIAutomationCondition? _textOnlyCondition;
    private IUIAutomationElement? _rootElement;
    private IUIAutomationElement? _watchedElement;
    private FocusHandlerImpl? _focusHandler;
    private StructureHandlerImpl? _structureHandler;
    private WindowEventHandlerImpl? _windowHandler;
    private bool _eventsAttached;
    private nint _watchedHwnd;

    private readonly HashSet<nint> _chromiumUnlockedHwnds = [];
    private readonly SemaphoreSlim _eventSignal = new(0, 1);
    private readonly Dictionary<string, ElementSignature> _lastState = new(StringComparer.OrdinalIgnoreCase);
    private nint _lastWindowHwnd;
    private string _lastWindowTitle = "";
    private nint _lastTextsHwnd;
    private string[] _lastVisibleTexts = [];
    private long _eventSequence;
    private volatile bool _disposed;

    public bool IsCoalescedEventsEnabled { get; private set; }
    public string LastTimingBreakdown { get; private set; } = "";
    public event Action<nint, string, ScreenRect>? UserInteractionDetected;
    public event Action<UserInteractionEvent>? UserInteractionDetectedEx;
    public event Action? TreeSettledEvent;
    public event Action<nint, int>? WindowOpenedOrChangedEvent; // (hwnd, eventId) for Phase 3 mid-batch verification

    public UiaGroundingEngine(ElementRefTable refs)
    {
        _refs = refs;
        _mtaThread = new Thread(MtaThreadLoop)
        {
            IsBackground = true,
            Name = "Nothing.Uia3Mta",
        };
        _mtaThread.SetApartmentState(ApartmentState.MTA);
        _mtaThread.Start();
        _mtaReady.Wait(TimeSpan.FromSeconds(3));

        _refs.MtaRunner = func => RunOnMta(func, defaultValue: (false, ScreenRect.Empty, false, false, false, null));
    }

    public long EventSequence => Interlocked.Read(ref _eventSequence);

    private void MtaThreadLoop()
    {
        int hr = Uia3.CoInitializeEx(0, Uia3.COINIT_MULTITHREADED);
        bool didInit = hr >= 0;
        try
        {
            _automation = Uia3.CreateAutomation(out bool coalesced);
            IsCoalescedEventsEnabled = coalesced;
            if (_automation is not null)
            {
                _automation.GetRootElement(out _rootElement);
                BuildCachedRequests(_automation);
            }
            _mtaReady.Set();

            try
            {
                foreach (Action work in _mtaQueue.GetConsumingEnumerable())
                {
                    try { work(); }
                    catch { }
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }

            DetachEventsOnMta();
        }
        finally
        {
            _mtaReady.Set();
            _snapshotCache = null;
            _eventCache = null;
            _nameOnlyCache = null;
            _snapshotCondition = null;
            _textOnlyCondition = null;
            _rootElement = null;
            _automation = null;
            if (didInit) Uia3.CoUninitialize();
        }
    }

    private void BuildCachedRequests(IUIAutomation auto)
    {
        if (auto.CreateCacheRequest(out IUIAutomationCacheRequest? cr) < 0 || cr is null) return;
        if (auto.get_ControlViewCondition(out IUIAutomationCondition? controlView) >= 0 && controlView is not null)
            cr.put_TreeFilter(controlView);

        // Minimal ultra-fast bulk CacheRequest (avoids cross-process ValuePattern/Text BSTR allocations across 150+ nodes).
        // Value / ToggleState / SelectionItemIsSelected / LandmarkType stay included only where fast; Value is fetched
        // lazily on the handful of visible edit/combobox elements after filtering (~0.5 ms total).
        cr.put_TreeScope(Uia3TreeScope.Element);
        cr.put_AutomationElementMode(Uia3AutomationElementMode.Full);

        int[] props =
        [
            Uia3.UIA_NamePropertyId,
            Uia3.UIA_ControlTypePropertyId,
            Uia3.UIA_AutomationIdPropertyId,
            Uia3.UIA_ClassNamePropertyId,
            Uia3.UIA_BoundingRectanglePropertyId,
            Uia3.UIA_IsEnabledPropertyId,
            Uia3.UIA_IsOffscreenPropertyId,
            Uia3.UIA_IsPasswordPropertyId,
            Uia3.UIA_HasKeyboardFocusPropertyId,
            Uia3.UIA_NativeWindowHandlePropertyId,
            Uia3.UIA_RuntimeIdPropertyId,
            Uia3.UIA_ToggleToggleStatePropertyId,
            Uia3.UIA_SelectionItemIsSelectedPropertyId,
            Uia3.UIA_LandmarkTypePropertyId,
        ];
        foreach (int p in props) cr.AddProperty(p);
        _snapshotCache = cr;

        if (auto.CreateCacheRequest(out IUIAutomationCacheRequest? evCr) >= 0 && evCr is not null)
        {
            evCr.put_TreeScope(Uia3TreeScope.Element);
            evCr.put_AutomationElementMode(Uia3AutomationElementMode.None);
            evCr.AddProperty(Uia3.UIA_NamePropertyId);
            evCr.AddProperty(Uia3.UIA_NativeWindowHandlePropertyId);
            evCr.AddProperty(Uia3.UIA_BoundingRectanglePropertyId);
            evCr.AddProperty(Uia3.UIA_IsPasswordPropertyId);
            evCr.AddProperty(Uia3.UIA_ControlTypePropertyId);
            _eventCache = evCr;
        }

        // Pure fast ControlType + IsOffscreen filter (skips slow DataItem/List/Text traversal overhead where unlabelled).
        // Keeping Edit/Button/ComboBox/CheckBox/Radio/Hyperlink/MenuItem/SplitButton/TabItem/ListItem/TreeItem/Slider/Spinner/Document/StatusBar.
        var interesting = new List<IUIAutomationCondition>(16);
        int[] types =
        [
            Uia3.UIA_ButtonControlTypeId,
            Uia3.UIA_EditControlTypeId,
            Uia3.UIA_ComboBoxControlTypeId,
            Uia3.UIA_CheckBoxControlTypeId,
            Uia3.UIA_RadioButtonControlTypeId,
            Uia3.UIA_HyperlinkControlTypeId,
            Uia3.UIA_MenuItemControlTypeId,
            Uia3.UIA_SplitButtonControlTypeId,
            Uia3.UIA_TabItemControlTypeId,
            Uia3.UIA_ListItemControlTypeId,
            Uia3.UIA_TreeItemControlTypeId,
            Uia3.UIA_SliderControlTypeId,
            Uia3.UIA_SpinnerControlTypeId,
            Uia3.UIA_DocumentControlTypeId,
            Uia3.UIA_StatusBarControlTypeId,
        ];
        foreach (int t in types)
        {
            if (auto.CreatePropertyCondition(Uia3.UIA_ControlTypePropertyId, Uia3.IntVariant(t), out var tc) >= 0 && tc is not null)
                interesting.Add(tc);
        }

        IUIAutomationCondition? orCond = null;
        if (interesting.Count > 0)
            auto.CreateOrConditionFromNativeArray(interesting.ToArray(), interesting.Count, out orCond);

        auto.CreatePropertyCondition(Uia3.UIA_IsOffscreenPropertyId, Uia3.BoolVariant(false), out var onScreen);

        if (orCond is not null && onScreen is not null)
            auto.CreateAndCondition(onScreen, orCond, out _snapshotCondition);
        else
            _snapshotCondition = controlView ?? onScreen;

        // Lightweight text/status cache for duplicate-button row disambiguation and post-action NEW ON SCREEN diffs.
        if (auto.CreateCacheRequest(out IUIAutomationCacheRequest? nameCr) >= 0 && nameCr is not null)
        {
            nameCr.put_TreeScope(Uia3TreeScope.Element);
            nameCr.put_AutomationElementMode(Uia3AutomationElementMode.None);
            nameCr.AddProperty(Uia3.UIA_NamePropertyId);
            nameCr.AddProperty(Uia3.UIA_BoundingRectanglePropertyId);
            nameCr.AddProperty(Uia3.UIA_IsPasswordPropertyId);
            nameCr.AddProperty(Uia3.UIA_IsOffscreenPropertyId);
            _nameOnlyCache = nameCr;
        }
        IUIAutomationCondition? textCond = null, statusCond = null, textOrStatus = null;
        auto.CreatePropertyCondition(Uia3.UIA_ControlTypePropertyId, Uia3.IntVariant(Uia3.UIA_TextControlTypeId), out textCond);
        auto.CreatePropertyCondition(Uia3.UIA_ControlTypePropertyId, Uia3.IntVariant(Uia3.UIA_StatusBarControlTypeId), out statusCond);
        if (textCond is not null && statusCond is not null)
            auto.CreateOrCondition(textCond, statusCond, out textOrStatus);
        else
            textOrStatus = textCond ?? statusCond;
        if (textOrStatus is not null && onScreen is not null)
            auto.CreateAndCondition(onScreen, textOrStatus, out _textOnlyCondition);
        else
            _textOnlyCondition = textOrStatus;
    }

    private T RunOnMta<T>(Func<T> func, T defaultValue, int timeoutMs = 1500)
    {
        if (_disposed) return defaultValue;
        if (Thread.CurrentThread == _mtaThread)
        {
            try { return func(); } catch { return defaultValue; }
        }
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            _mtaQueue.Add(() =>
            {
                if (Environment.TickCount64 >= deadline)
                {
                    tcs.TrySetResult(defaultValue);
                    return;
                }
                try { tcs.TrySetResult(func()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            if (tcs.Task.Wait(timeoutMs))
                return tcs.Task.GetAwaiter().GetResult();
            return defaultValue;
        }
        catch { return defaultValue; }
    }

    private void PostToMta(Action action)
    {
        if (_disposed) return;
        try { _mtaQueue.Add(action); } catch { }
    }

    public void StartWatching(nint targetHwnd)
    {
        if (_disposed) return;
        PostToMta(() =>
        {
            if (_automation is null) return;
            if (_eventsAttached && _watchedHwnd == targetHwnd) return;
            DetachEventsOnMta();
            _watchedHwnd = targetHwnd;
            try
            {
                _focusHandler = new FocusHandlerImpl(this);
                _automation.AddFocusChangedEventHandler(_eventCache, _focusHandler);

                if (_rootElement is not null)
                {
                    _windowHandler = new WindowEventHandlerImpl(this);
                    _automation.AddAutomationEventHandler(Uia3.UIA_Window_WindowOpenedEventId, _rootElement,
                        Uia3TreeScope.Children, null, _windowHandler);
                    _automation.AddAutomationEventHandler(Uia3.UIA_Window_WindowClosedEventId, _rootElement,
                        Uia3TreeScope.Children, null, _windowHandler);
                }

                if (targetHwnd != 0 && ElementRefTable.IsWindowAlive(targetHwnd) &&
                    _automation.ElementFromHandle(targetHwnd, out _watchedElement) >= 0 && _watchedElement is not null)
                {
                    _structureHandler = new StructureHandlerImpl(this);
                    _automation.AddStructureChangedEventHandler(_watchedElement, Uia3TreeScope.Subtree, null, _structureHandler);
                }
                _eventsAttached = true;
            }
            catch
            {
                _eventsAttached = false;
            }
        });
    }

    public void StopWatching() => PostToMta(DetachEventsOnMta);

    private void DetachEventsOnMta()
    {
        _eventsAttached = false;
        if (_automation is not null)
        {
            try { if (_focusHandler is not null) _automation.RemoveFocusChangedEventHandler(_focusHandler); } catch { }
            try { if (_windowHandler is not null && _rootElement is not null) _automation.RemoveAutomationEventHandler(Uia3.UIA_Window_WindowOpenedEventId, _rootElement, _windowHandler); } catch { }
            try { if (_windowHandler is not null && _rootElement is not null) _automation.RemoveAutomationEventHandler(Uia3.UIA_Window_WindowClosedEventId, _rootElement, _windowHandler); } catch { }
            try { if (_structureHandler is not null && _watchedElement is not null) _automation.RemoveStructureChangedEventHandler(_watchedElement, _structureHandler); } catch { }
        }
        _focusHandler = null;
        _windowHandler = null;
        _structureHandler = null;
        _watchedElement = null;
        _watchedHwnd = 0;
    }

    private void SignalEvent()
    {
        Interlocked.Increment(ref _eventSequence);
        if (_eventSignal.CurrentCount == 0)
        {
            try { _eventSignal.Release(); } catch (SemaphoreFullException) { }
        }
        TreeSettledEvent?.Invoke();
    }

    public async Task<bool> WaitForSettleAsync(int initialWaitMs, int settleQuietMs, int maxWaitMs, CancellationToken cancellation)
    {
        long baseline = Interlocked.Read(ref _eventSequence);
        var sw = Stopwatch.StartNew();
        bool sawEvent = false;
        while (sw.ElapsedMilliseconds < maxWaitMs)
        {
            cancellation.ThrowIfCancellationRequested();
            int remaining = maxWaitMs - (int)sw.ElapsedMilliseconds;
            int waitSlice = sawEvent ? Math.Min(settleQuietMs, remaining) : Math.Min(initialWaitMs, remaining);
            if (waitSlice <= 0) break;

            bool signaled = await _eventSignal.WaitAsync(waitSlice, cancellation).ConfigureAwait(false);
            if (signaled || Interlocked.Read(ref _eventSequence) != baseline)
            {
                sawEvent = true;
                baseline = Interlocked.Read(ref _eventSequence);
                continue;
            }
            break;
        }
        return sawEvent;
    }

    /// <summary>
    /// Captures the exact UIA3 element under the cursor (via IUIAutomation.ElementFromPointBuildCache),
    /// its immediate control-view parent container, and a 320x240 DXGI crop when the hovered target is
    /// sparse or owner-drawn (e.g., canvas, icon, chart, video editor control).
    /// Returns null when the cursor is over Nothing's own window.
    /// </summary>
    public CursorTargetContext? CaptureCursorTarget(nint fallbackHwnd = 0, ScreenCaptureEngine? capture = null, bool allowCrop = true)
    {
        if (!GetCursorPos(out POINT pt)) return null;
        return CaptureElementAtPoint(pt.X, pt.Y, fallbackHwnd, capture, allowCrop);
    }

    public CursorTargetContext? CaptureElementAtPoint(int physX, int physY, nint fallbackHwnd = 0, ScreenCaptureEngine? capture = null, bool allowCrop = true)
    {
        nint hitHwnd = WindowFromPoint(new POINT { X = physX, Y = physY });
        nint rootHwnd = hitHwnd != 0 ? GetRootHwnd(hitHwnd) : fallbackHwnd;
        if (rootHwnd != 0 && GetProcessName(rootHwnd).Equals("Nothing", StringComparison.OrdinalIgnoreCase))
            return null;

        string winTitle = rootHwnd != 0 ? GetWindowTitle(rootHwnd) : "";
        string procName = rootHwnd != 0 ? GetProcessName(rootHwnd) : "";
        bool sensitiveWindow = PrivacyRedactor.IsSensitiveWindow(winTitle, procName);
        ScreenRect winBounds = rootHwnd != 0 ? GetWindowBounds(rootHwnd) : ScreenRect.Empty;

        var (el, parentRole, parentName, parentBounds) = RunOnMta(() =>
        {
            if (_automation is null || _snapshotCache is null)
                return ((SemanticElement?)null, (string?)null, (string?)null, ScreenRect.Empty);

            int hr = _automation.ElementFromPointBuildCache(
                new TAGPOINT { x = physX, y = physY }, _snapshotCache, out IUIAutomationElement? rawEl);
            if (hr < 0 || rawEl is null)
                return ((SemanticElement?)null, (string?)null, (string?)null, ScreenRect.Empty);

            SemanticElement? built = BuildFromCached(rawEl, rootHwnd, isDialog: false, winBounds, sensitiveWindow);
            // If BuildFromCached filtered out a container/pane/image/custom node, preserve minimal metadata for sparse detection.
            if (built is null)
            {
                rawEl.get_CachedControlType(out int ctId);
                string role = Uia3.ControlTypeToRole(ctId);
                rawEl.get_CachedName(out string rn);
                rn ??= "";
                rawEl.get_CachedAutomationId(out string aid);
                aid ??= "";
                rawEl.get_CachedIsPassword(out int pwdV);
                bool pwd = pwdV != 0;
                rawEl.get_CachedBoundingRectangle(out TAGRECT tr);
                var b = new ScreenRect(tr.left, tr.top, Math.Max(0, tr.right - tr.left), Math.Max(0, tr.bottom - tr.top));
                bool redact = sensitiveWindow || PrivacyRedactor.IsSensitiveField(rn, aid, role, null, pwd);
                string safeName = redact ? PrivacyRedactor.Mask : PrivacyRedactor.RedactSecrets(rn.Trim());
                built = new SemanticElement(
                    RefId: _refs.AssignRef(ElementSource.Uia, $"pt:{rootHwnd}:{physX / 8}:{physY / 8}:{role}"),
                    Source: ElementSource.Uia,
                    Role: role,
                    Name: safeName,
                    Value: pwd ? PrivacyRedactor.Mask : null,
                    Bounds: b,
                    Hwnd: rootHwnd,
                    RuntimeKey: null,
                    Depth: 1,
                    HasChildren: false,
                    IsExpanded: true,
                    IsEnabled: true,
                    IsFocused: false,
                    IsChecked: null,
                    IsPassword: pwd,
                    IsRedacted: redact,
                    IsInteractive: IsInteractiveRole(role),
                    Patterns: [],
                    AutomationId: string.IsNullOrEmpty(aid) ? null : aid)
                {
                    Uia3Handle = rawEl,
                };
            }

            string? pRole = null, pName = null;
            ScreenRect pBounds = ScreenRect.Empty;
            if (_automation.get_ControlViewWalker(out nint walkerPtr) >= 0 && walkerPtr != 0)
            {
                try
                {
                    nint parentPtr = CallTreeWalkerGetParentBuildCache(walkerPtr, rawEl, _snapshotCache);
                    if (parentPtr != 0)
                    {
                        try
                        {
                            if (Marshal.GetObjectForIUnknown(parentPtr) is IUIAutomationElement parentEl)
                            {
                                parentEl.get_CachedControlType(out int pct);
                                pRole = Uia3.ControlTypeToRole(pct);
                                parentEl.get_CachedName(out string pn);
                                parentEl.get_CachedIsPassword(out int parentPassword);
                                pName = sensitiveWindow || parentPassword != 0
                                    ? PrivacyRedactor.Mask : PrivacyRedactor.RedactSecrets((pn ?? "").Trim());
                                parentEl.get_CachedBoundingRectangle(out TAGRECT pr);
                                pBounds = new ScreenRect(pr.left, pr.top, Math.Max(0, pr.right - pr.left), Math.Max(0, pr.bottom - pr.top));
                            }
                        }
                        finally { Marshal.Release(parentPtr); }
                    }
                }
                catch { }
                finally { Marshal.Release(walkerPtr); }
            }

            return (built, pRole, pName, pBounds);
        }, defaultValue: ((SemanticElement?)null, (string?)null, (string?)null, ScreenRect.Empty), timeoutMs: 350);

        bool sparse = IsSparseOrOwnerDrawnTarget(el, winBounds);
        ScreenRect cropBounds = ScreenRect.Empty;
        byte[]? cropPng = null;
        if (sparse && allowCrop && capture is not null && !sensitiveWindow && el?.IsRedacted != true)
        {
            CapturedFrame? crop = capture.CaptureCursorCrop(physX, physY, 320, 240, rootHwnd);
            if (crop is not null)
            {
                cropBounds = crop.ScreenBounds;
                cropPng = crop.CropToPng(null, 320, out _, padding: 0);
            }
        }

        return new CursorTargetContext(physX, physY, rootHwnd, el, parentRole, parentName, parentBounds, sparse, cropBounds, cropPng);
    }

    internal static bool IsSparseOrOwnerDrawnTarget(SemanticElement? el, ScreenRect winBounds)
    {
        if (el is null) return true;
        if (el.Role is "pane" or "window" or "custom" or "image" or "group" or "unknown") return true;
        if (el.Role is "document" && !winBounds.IsEmpty && el.Bounds.Area > winBounds.Area * 0.45) return true;
        if (string.IsNullOrWhiteSpace(el.Name) && el.Bounds.Width >= 20 && el.Bounds.Height >= 20) return true;
        return false;
    }

    public bool TryGetElementBounds(IUIAutomationElement handle, out ScreenRect bounds)
    {
        bounds = ScreenRect.Empty;
        var res = RunOnMta(() =>
        {
            if (handle.get_CurrentBoundingRectangle(out TAGRECT tr) < 0) return (false, ScreenRect.Empty);
            int w = tr.right - tr.left, h = tr.bottom - tr.top;
            return (w > 0 && h > 0, new ScreenRect(tr.left, tr.top, w, h));
        }, (false, ScreenRect.Empty), timeoutMs: 200);
        bounds = res.Item2;
        return res.Item1;
    }

    private static nint CallTreeWalkerGetParentBuildCache(nint walkerPtr, IUIAutomationElement el, IUIAutomationCacheRequest cache)
    {
        nint elUnk = Marshal.GetIUnknownForObject(el);
        nint cacheUnk = Marshal.GetIUnknownForObject(cache);
        try
        {
            // IUIAutomationTreeWalker slot 9 = GetParentElementBuildCache(el, cache, out parent)
            nint fnPtr = Marshal.ReadIntPtr(Marshal.ReadIntPtr(walkerPtr), 9 * nint.Size);
            var fn = Marshal.GetDelegateForFunctionPointer<GetParentBuildCacheFn>(fnPtr);
            return fn(walkerPtr, elUnk, cacheUnk, out nint parentPtr) >= 0 ? parentPtr : 0;
        }
        finally
        {
            Marshal.Release(cacheUnk);
            Marshal.Release(elUnk);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetParentBuildCacheFn(nint pThis, nint element, nint cacheRequest, out nint parent);

    public SemanticSnapshot CaptureSnapshot(nint preferredHwnd = 0, bool resetRefs = false, int maxNodes = DefaultMaxElements)
    {
        long started = Stopwatch.GetTimestamp();
        nint rawHwnd = preferredHwnd != 0 && ElementRefTable.IsWindowAlive(preferredHwnd)
            ? preferredHwnd : GetForegroundWindow();
        nint rootHwnd = rawHwnd != 0 ? GetAncestor(rawHwnd, 2 /* GA_ROOT */) : 0;
        nint hwnd = rootHwnd != 0 ? rootHwnd : rawHwnd;
        // Hard safety invariant: NEVER ground Nothing's own window or HUD!
        if (hwnd == 0 || GetProcessName(hwnd).Equals("Nothing", StringComparison.OrdinalIgnoreCase))
        {
            nint ext = OsFastPath.FindTopExternalWindow();
            if (ext != 0) hwnd = ext;
        }

        if (resetRefs || hwnd != _refs.CurrentHwnd)
            _refs.Reset(hwnd);

        string title = GetWindowTitle(hwnd);
        string processName = GetProcessName(hwnd);
        ScreenRect winBounds = GetWindowBounds(hwnd);
        double dpiScale = GetDpiScale(hwnd);
        bool sensitiveWindow = PrivacyRedactor.IsSensitiveWindow(title, processName);

        var (rawElements, scannedCount, warnings) = RunOnMta(
            () => CaptureSubtreeOnMta(hwnd, processName, title, winBounds, sensitiveWindow, maxNodes),
            defaultValue: (Array.Empty<SemanticElement>(), 0, new List<string> { "UIA3 MTA worker unavailable." }),
            timeoutMs: 1200);

        // Auto-unlock Chromium / Electron / WebView2 / WhatsApp trees if initial scan was sparse.
        bool isChromiumLike = IsChromiumOrWebViewProcess(processName, hwnd);
        int interactiveCount = rawElements.Count(e => e.IsInteractive && !IsWindowChromeButton(e, winBounds));
        if (isChromiumLike && interactiveCount <= 4 && winBounds.Area >= 90_000 && _chromiumUnlockedHwnds.Add(hwnd))
        {
            if (Uia3.TriggerChromiumAccessibility(hwnd))
            {
                Thread.Sleep(110); // Brief one-time settle for Chromium ax tree materialization
                var retry = RunOnMta(
                    () => CaptureSubtreeOnMta(hwnd, processName, title, winBounds, sensitiveWindow, maxNodes),
                    defaultValue: (rawElements, scannedCount, warnings),
                    timeoutMs: 1200);
                if (retry.Item1.Length > rawElements.Length)
                {
                    rawElements = retry.Item1;
                    scannedCount = retry.Item2;
                    warnings = retry.Item3;
                    warnings.Add("Auto-unlocked Chromium/WebView2 UIA3 tree.");
                }
            }
        }

        if (sensitiveWindow)
            warnings.Insert(0, "Sensitive window detected (values redacted).");

        // Deduplicate & assign spatial zones, then read live Value lazily on top edit/combobox elements (<1ms).
        List<SemanticElement> pruned = DeduplicateAndRank(rawElements, winBounds, maxNodes);
        PopulateEditValuesLazily(pruned);
        AssignSpatialZones(pruned, winBounds);

        // Single bounded Text/StatusBar pass powers both duplicate-row disambiguation and post-action NEW ON SCREEN diffs.
        (string Text, ScreenRect Bounds)[] visibleTextNodes = sensitiveWindow
            ? []
            : RunOnMta(() => ReadVisibleTextNodesOnMta(hwnd, winBounds), defaultValue: [], timeoutMs: 220);
        DisambiguateDuplicateControlsByRow(pruned, visibleTextNodes);

        SemanticElement[] stored = _refs.ReplaceSource(ElementSource.Uia, pruned);

        int interactiveClient = stored.Count(e => e.IsInteractive && !IsWindowChromeButton(e, winBounds));
        bool isSparse = winBounds.Area >= 90_000 && interactiveClient <= 4;

        bool looksLikeForm = title.Contains("form", StringComparison.OrdinalIgnoreCase) ||
                             stored.Count(e => e.Role is "edit" or "radiobutton" or "checkbox" or "combobox") >= 4;
        int budget = looksLikeForm ? 2600 : MaxBudgetChars;
        string formatted = FormatAffordanceMap(title, processName, winBounds, stored, isSparse, warnings, budget);
        int tokenEst = (formatted.Length + 3) / 4;

        UpdateLastState(hwnd, title, stored);
        _lastTextsHwnd = hwnd;
        _lastVisibleTexts = visibleTextNodes.Length == 0
            ? []
            : visibleTextNodes.Select(t => t.Text).Where(IsUsefulVisibleText).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        return new SemanticSnapshot(
            WindowTitle: PrivacyRedactor.RedactSecrets(title),
            ProcessName: processName,
            Hwnd: hwnd,
            WindowBounds: winBounds,
            DpiScale: dpiScale,
            TimestampUtc: DateTimeOffset.UtcNow,
            Elements: stored,
            IsSparseTree: isSparse,
            OcrTriggered: false,
            CdpAttached: false,
            CdpUrl: null,
            FormattedSkeleton: formatted,
            TotalScannedNodes: Math.Max(scannedCount, stored.Length),
            SkeletonNodeCount: stored.Length,
            TokenEstimate: tokenEst,
            Warnings: warnings.ToArray(),
            SnapshotMs: Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    private (SemanticElement[] Elements, int Scanned, List<string> Warnings) CaptureSubtreeOnMta(
        nint hwnd, string processName, string windowTitle, ScreenRect winBounds, bool sensitiveWindow, int maxNodes)
    {
        var warnings = new List<string>();
        if (_automation is null || _snapshotCache is null || _snapshotCondition is null ||
            hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd))
            return ([], 0, warnings);

        var collected = new List<SemanticElement>(maxNodes + 16);
        int scanned = 0;

        ScanHwndInto(hwnd, isDialog: false, winBounds, sensitiveWindow, collected, ref scanned, MaxRawFetch, warnings);

        // Targeted display read for Windows Calculator (avoids adding UIA_TextControlTypeId globally).
        if ((processName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) ||
             processName.Equals("CalculatorApp", StringComparison.OrdinalIgnoreCase)) &&
            windowTitle.Contains("Calculator", StringComparison.OrdinalIgnoreCase))
        {
            ReadCalculatorDisplayOnMta(hwnd, winBounds, collected);
        }

        // Include owned visible modal dialogs (Open/Save dialogs, prompts, permission popups).
        foreach (var (candidate, sensitive) in OwnedDialogs(hwnd))
        {
            bool sensitiveDialog = sensitiveWindow || sensitive;
            if (sensitiveDialog && !sensitiveWindow)
            {
                // UIA can also return the dialog's children through the owner's subtree.
                // Discard covered owner controls before lazy reads, even if the dialog scan fails.
                var dialogBounds = GetWindowBounds(candidate);
                collected.RemoveAll(item => item.Depth != 0 &&
                    (dialogBounds.IsEmpty || item.Bounds.Intersects(dialogBounds)));
            }
            if (collected.Count >= MaxRawFetch) continue;
            ScanHwndInto(candidate, isDialog: true, winBounds, sensitiveDialog, collected, ref scanned, 120, warnings);
        }

        return (collected.ToArray(), scanned, warnings);
    }

    private static List<(nint Handle, bool Sensitive)> OwnedDialogs(nint hwnd)
    {
        var dialogs = new List<(nint, bool)>();
        EnumWindows((candidate, _) =>
        {
            if (candidate != hwnd && IsWindowVisible(candidate) && GetWindow(candidate, 4 /* GW_OWNER */) == hwnd)
                dialogs.Add((candidate, PrivacyRedactor.IsSensitiveWindow(GetWindowTitle(candidate), GetProcessName(candidate))));
            return true;
        }, 0);
        return dialogs;
    }

    private void ReadCalculatorDisplayOnMta(nint hwnd, ScreenRect winBounds, List<SemanticElement> output)
    {
        if (_automation is null || _snapshotCache is null) return;
        if (_automation.ElementFromHandle(hwnd, out IUIAutomationElement? root) < 0 || root is null) return;
        foreach (string aid in new[] { "CalculatorExpression", "CalculatorResults" })
        {
            try
            {
                Uia3Variant v = Uia3.StringVariant(aid);
                try
                {
                    if (_automation.CreatePropertyCondition(Uia3.UIA_AutomationIdPropertyId, v, out var cond) < 0 || cond is null)
                        continue;
                    if (root.FindFirstBuildCache(Uia3TreeScope.Descendants, cond, _snapshotCache, out var el) < 0 || el is null)
                        continue;
                    SemanticElement? item = BuildFromCached(el, hwnd, isDialog: false, winBounds, sensitiveWindow: false);
                    if (item is not null && !string.IsNullOrWhiteSpace(item.Name))
                        output.Insert(0, item);
                }
                finally { Uia3.VariantClear(ref v); }
            }
            catch { }
        }
    }

    private void ScanHwndInto(nint targetHwnd, bool isDialog, ScreenRect winBounds, bool sensitiveWindow,
        List<SemanticElement> output, ref int scanned, int cap, List<string> warnings)
    {
        if (_automation is null || _snapshotCache is null || _snapshotCondition is null) return;
        var t0 = Stopwatch.StartNew();
        int hr = _automation.ElementFromHandle(targetHwnd, out IUIAutomationElement? root);
        double efhMs = t0.Elapsed.TotalMilliseconds;
        if (hr < 0 || root is null)
        {
            warnings.Add($"UIA3 ElementFromHandle failed (0x{hr:X8}).");
            return;
        }

        // Single batched cross-process RPC fetching ALL matching nodes + ALL cached properties!
        t0.Restart();
        int hrFind = root.FindAllBuildCache(Uia3TreeScope.Subtree, _snapshotCondition, _snapshotCache, out IUIAutomationElementArray? arr);
        double findMs = t0.Elapsed.TotalMilliseconds;
        if (hrFind < 0 || arr is null)
        {
            warnings.Add($"UIA3 FindAllBuildCache returned 0x{hrFind:X8}.");
            return;
        }

        if (arr.get_Length(out int count) < 0 || count <= 0) return;
        scanned += count;
        int limit = Math.Min(count, cap);

        t0.Restart();
        for (int i = 0; i < limit; i++)
        {
            if (arr.GetElement(i, out IUIAutomationElement? el) < 0 || el is null) continue;
            SemanticElement? item = BuildFromCached(el, targetHwnd, isDialog, winBounds, sensitiveWindow);
            if (item is not null) output.Add(item);
        }
        double readMs = t0.Elapsed.TotalMilliseconds;
        if (!isDialog)
            LastTimingBreakdown = $"efh={efhMs:0.0}ms find={findMs:0.0}ms read={readMs:0.0}ms n={count}";
    }

    private SemanticElement? BuildFromCached(IUIAutomationElement el, nint ownerHwnd, bool isDialog,
        ScreenRect winBounds, bool sensitiveWindow)
    {
        // Typed cached getters avoid VARIANT boxing/unboxing & VariantClear on hot fields.
        if (el.get_CachedBoundingRectangle(out TAGRECT tr) < 0) return null;
        int bw = tr.right - tr.left, bh = tr.bottom - tr.top;
        if (bw < 4 || bh < 4) return null;
        var bounds = new ScreenRect(tr.left, tr.top, bw, bh);
        if (!isDialog && !winBounds.IsEmpty && !bounds.Intersects(new ScreenRect(winBounds.X - 40, winBounds.Y - 40, winBounds.Width + 80, winBounds.Height + 80)))
            return null;

        el.get_CachedIsOffscreen(out int offV);
        if (offV != 0) return null;
        el.get_CachedControlType(out int ctId);
        string role = Uia3.ControlTypeToRole(ctId);

        el.get_CachedName(out string rawName);
        rawName ??= "";
        el.get_CachedAutomationId(out string autoId);
        autoId ??= "";
        el.get_CachedClassName(out string className);
        className ??= "";
        el.get_CachedIsPassword(out int pwdV);
        bool isPassword = pwdV != 0;
        el.get_CachedIsEnabled(out int enV);
        bool isEnabled = enV != 0;
        el.get_CachedHasKeyboardFocus(out int focV);
        bool isFocused = focV != 0;
        el.get_CachedNativeWindowHandle(out nint nativeHwnd);
        int landmarkId = Uia3.ReadCachedInt(el, Uia3.UIA_LandmarkTypePropertyId);
        string? landmark = Uia3.LandmarkToLabel(landmarkId);

        bool isInteractive = IsInteractiveRole(role) || role == "document";
        if (!isInteractive && role == "text" && (string.IsNullOrWhiteSpace(rawName) || rawName.Length < 2)) return null;
        if (role is "window" or "pane" or "group" or "custom" && !isFocused) return null;

        // Skip Explorer noisy read-only metadata columns that flood the 450-token affordance budget.
        if (role == "edit" && rawName is "Date modified" or "Date created" or "Type" or "Size" or "Date")
            return null;

        if (string.IsNullOrWhiteSpace(rawName) && string.IsNullOrWhiteSpace(autoId) && role is not ("edit" or "document" or "combobox" or "slider"))
            return null;

        bool fieldSensitive = sensitiveWindow || PrivacyRedactor.IsSensitiveField(rawName, autoId, role, className, isPassword);
        var patterns = new List<string>(3);
        string? value = fieldSensitive && (isPassword || role is "edit" or "combobox") ? PrivacyRedactor.Mask : null;
        bool? isChecked = null;
        bool? isSelected = null;
        bool isReadOnly = false;
        bool isExpanded = true;

        if (role is "checkbox" or "radiobutton" or "button" or "switch")
        {
            int ts = Uia3.ReadCachedInt(el, Uia3.UIA_ToggleToggleStatePropertyId, -1);
            if (ts == (int)Uia3ToggleState.On) { isChecked = true; patterns.Add("toggle"); }
            else if (ts == (int)Uia3ToggleState.Off) { isChecked = false; patterns.Add("toggle"); }
        }
        if (role is "tabitem" or "listitem" or "treeitem" or "dataitem" or "radiobutton")
        {
            int sel = Uia3.ReadCachedInt(el, Uia3.UIA_SelectionItemIsSelectedPropertyId, -1);
            if (sel >= 0) { isSelected = sel != 0; patterns.Add("select"); }
        }

        string safeName = fieldSensitive ? PrivacyRedactor.Mask : PrivacyRedactor.RedactSecrets(rawName.Trim());
        int[]? rid = Uia3.ReadCachedIntArray(el, Uia3.UIA_RuntimeIdPropertyId);
        string runtimeKey = rid is { Length: > 0 }
            ? $"u3:{string.Join('.', rid)}"
            : $"u3:{ownerHwnd}:{role}:{autoId}:{bounds.X / 8}:{bounds.Y / 8}:{safeName}";
        string refId = _refs.AssignRef(ElementSource.Uia, runtimeKey);

        return new SemanticElement(
            RefId: refId,
            Source: ElementSource.Uia,
            Role: role,
            Name: safeName,
            Value: value,
            Bounds: bounds,
            Hwnd: nativeHwnd != 0 ? nativeHwnd : ownerHwnd,
            RuntimeKey: runtimeKey,
            Depth: isDialog ? 0 : 1,
            HasChildren: patterns.Contains("expand"),
            IsExpanded: isExpanded,
            IsEnabled: isEnabled,
            IsFocused: isFocused,
            IsChecked: isChecked,
            IsPassword: isPassword,
            IsRedacted: fieldSensitive,
            IsInteractive: isInteractive,
            Patterns: patterns.ToArray(),
            AutomationId: string.IsNullOrEmpty(autoId) ? null : autoId,
            ClassName: string.IsNullOrEmpty(className) ? null : className,
            IsSelected: isSelected,
            IsReadOnly: isReadOnly,
            Landmark: landmark,
            Zone: isDialog ? "DIALOG" : "MAIN PANE")
        {
            Uia3Handle = el,
        };
    }

    private static List<SemanticElement> DeduplicateAndRank(SemanticElement[] raw, ScreenRect winBounds, int maxNodes)
    {
        // Deduplicate nested controls with identical role+name or exact same center/label (Explorer/Notepad wrappers).
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNamePos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deduped = new List<SemanticElement>(raw.Length);
        int listItemCount = 0;

        foreach (SemanticElement el in raw.OrderByDescending(ScoreElement))
        {
            if (IsWindowChromeButton(el, winBounds)) continue;
            // Skip browser bookmark bar spam (y ~ 108..148 inside Chrome) when building compact affordance maps.
            if (el.Role == "button" && el.AutomationId == "view_1028") continue;
            // Prevent collapsed Google Forms / HTML <select> dropdowns (100+ options) from drowning out real controls.
            if (el.Role == "listitem" && ++listItemCount > 12) continue;
            string normName = el.Name.Trim().ToLowerInvariant();
            string bucket = $"{el.Role}|{normName}|{el.Bounds.X / 12}|{el.Bounds.Y / 12}";
            if (!seen.Add(bucket)) continue;
            if (normName.Length > 0 && !seenNamePos.Add($"{normName}|{el.Bounds.CenterX / 24}|{el.Bounds.CenterY / 24}")) continue;
            deduped.Add(el);
            if (deduped.Count >= maxNodes) break;
        }

        // Restore natural top-to-bottom, left-to-right reading order within the pruned set.
        deduped.Sort((a, b) =>
        {
            int rowA = a.Bounds.Y / 18;
            int rowB = b.Bounds.Y / 18;
            int cmp = rowA.CompareTo(rowB);
            return cmp != 0 ? cmp : a.Bounds.X.CompareTo(b.Bounds.X);
        });
        return deduped;
    }

    private static int ScoreElement(SemanticElement el)
    {
        int score = 0;
        if (el.AutomationId is "CalculatorResults" or "CalculatorExpression") score += 120;
        if (el.IsFocused) score += 100;
        if (el.Zone == "DIALOG") score += 60;
        if (el.Role is "edit" or "combobox" or "searchbox" or "textbox") score += 50;
        else if (el.Role is "button" or "splitbutton" or "checkbox" or "radiobutton" or "toggle" or "switch" or "slider") score += 42;
        else if (el.Role is "tabitem" or "hyperlink" or "menuitem" or "document") score += 36;
        else if (el.Role is "listitem" or "treeitem" or "dataitem") score += 32;
        else if (el.IsInteractive) score += 25;
        else if (el.Role == "text") score += 8;
        if (!string.IsNullOrWhiteSpace(el.Name)) score += 12;
        if (!string.IsNullOrWhiteSpace(el.Value)) score += 8;
        if (el.IsSelected == true || el.IsChecked == true) score += 10;
        if (!el.IsEnabled) score -= 20;
        return score;
    }

    public static void AssignSpatialZones(List<SemanticElement> elements, ScreenRect winBounds)
    {
        if (elements.Count == 0 || winBounds.IsEmpty) return;
        double w = Math.Max(1.0, winBounds.Width);
        double h = Math.Max(1.0, winBounds.Height);

        int leftMidCount = 0, rightMidCount = 0, mainMidCount = 0;
        foreach (SemanticElement el in elements)
        {
            if (el.Zone == "DIALOG") continue;
            double ry = (el.Bounds.CenterY - winBounds.Y) / h;
            double rx = (el.Bounds.CenterX - winBounds.X) / w;
            if (ry > 0.145 && ry < 0.885)
            {
                if (rx < 0.34) leftMidCount++;
                else if (rx > 0.78) rightMidCount++;
                else mainMidCount++;
            }
        }
        bool hasSidebar = leftMidCount >= 2 && (mainMidCount + rightMidCount) >= 1;
        bool hasRightPane = rightMidCount >= 3 && mainMidCount >= 1;

        for (int i = 0; i < elements.Count; i++)
        {
            SemanticElement el = elements[i];
            if (el.Zone == "DIALOG") continue;
            double ry = (el.Bounds.CenterY - winBounds.Y) / h;
            double rx = (el.Bounds.CenterX - winBounds.X) / w;
            string zone;
            if (ry <= 0.145 || (el.Landmark == "search" && ry <= 0.20))
                zone = "TOP BAR";
            else if (ry >= 0.885 && el.Role is not ("edit" or "textbox" or "document"))
                zone = "BOTTOM BAR";
            else if (hasSidebar && rx < 0.34)
                zone = "LEFT LIST";
            else if (hasRightPane && rx > 0.78)
                zone = "RIGHT PANE";
            else
                zone = "MAIN PANE";
            elements[i] = el with { Zone = zone };
        }
    }

    public static string FormatAffordanceMap(
        string title,
        string processName,
        ScreenRect winBounds,
        SemanticElement[] elements,
        bool isSparse,
        IEnumerable<string> warnings,
        int maxChars = MaxBudgetChars)
    {
        var sb = new StringBuilder(Math.Min(maxChars + 256, 5200));
        string safeTitle = PrivacyRedactor.RedactSecrets(title);
        if (safeTitle.Length > 60) safeTitle = safeTitle[..59] + "…";
        sb.AppendLine($"WINDOW: \"{safeTitle}\" ({processName}, {winBounds.Width}x{winBounds.Height})");
        foreach (string w in warnings.Take(2)) sb.AppendLine($"NOTE: {w}");
        if (isSparse) sb.AppendLine("TREE: SPARSE (use see(op=\"ocr\"), find_act, or visual inspection)");

        string quickLine = SmartHarness.BuildQuickHints(elements);
        if (!string.IsNullOrEmpty(quickLine) && sb.Length + quickLine.Length + 2 <= maxChars)
            sb.AppendLine(quickLine);

        // Allocate budget by actionability priority so window chrome (Min/Max/Close) NEVER evicts real page inputs/buttons!
        static int Priority(SemanticElement e)
        {
            if (SmartHarness.IsWindowChromeControl(e)) return 90;
            if (e.IsFocused) return 0;
            if (e.Zone == "DIALOG") return 1;
            if (SmartHarness.IsEditableRole(e.Role)) return 2;
            if (e.Role is "switch" or "checkbox" or "radiobutton") return 3;
            if (e.Role is "button" or "splitbutton" or "hyperlink" or "link") return 4;
            if (e.Role is "tabitem" or "tab" or "listitem" or "treeitem" or "dataitem" or "option") return 5;
            if (e.Role is "menuitem") return 6;
            return 10;
        }

        int reservedChars = sb.Length + 48;
        int remaining = Math.Max(200, maxChars - reservedChars);
        var kept = new HashSet<SemanticElement>();
        int omitted = 0;

        foreach (SemanticElement el in elements
            .OrderBy(Priority)
            .ThenBy(e => e.Zone == "MAIN PANE" ? 0 : e.Zone == "DIALOG" ? 0 : e.Zone == "LEFT LIST" ? 1 : e.Zone == "TOP BAR" ? 2 : 3))
        {
            int estCost = el.FormatCompactLine().Length + 3;
            if (estCost <= remaining)
            {
                kept.Add(el);
                remaining -= estCost;
            }
            else
            {
                omitted++;
            }
        }

        string[] zoneOrder = ["DIALOG", "TOP BAR", "LEFT LIST", "MAIN PANE", "RIGHT PANE", "BOTTOM BAR"];
        var grouped = kept
            .GroupBy(e => string.IsNullOrWhiteSpace(e.Zone) ? "MAIN PANE" : e.Zone)
            .ToDictionary(g => g.Key, g => g.OrderBy(Priority).ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (string zone in zoneOrder)
        {
            if (!grouped.TryGetValue(zone, out var items) || items.Count == 0) continue;
            string header = $"[{zone}]";
            sb.AppendLine(header);

            // Pack short Tab/Button sequences compactly on one line inside TOP BAR to save tokens!
            var lineBuf = new StringBuilder();
            foreach (SemanticElement el in items)
            {
                string entry = el.FormatCompactLine();
                bool packable = zone == "TOP BAR" && el.Role is "tabitem" or "button" or "menuitem" && entry.Length <= 34;
                if (packable && lineBuf.Length > 0 && lineBuf.Length + entry.Length + 3 <= 96)
                {
                    lineBuf.Append(" | ").Append(entry);
                    continue;
                }
                if (lineBuf.Length > 0)
                {
                    sb.AppendLine(lineBuf.ToString());
                    lineBuf.Clear();
                }
                if (packable) lineBuf.Append(entry);
                else sb.AppendLine(entry);
            }
            if (lineBuf.Length > 0) sb.AppendLine(lineBuf.ToString());
        }

        if (omitted > 0)
            sb.AppendLine($"(+{omitted} more controls omitted; scroll or use find_act)");

        return sb.ToString().TrimEnd();
    }

    public static string FormatSkeleton(string title, string processName, nint hwnd, ScreenRect bounds, double dpiScale,
        SemanticElement[] elements, int totalScanned, bool isSparse, IEnumerable<string> warnings) =>
        FormatAffordanceMap(title, processName, bounds, elements, isSparse, warnings, MaxBudgetChars);

    private (string Text, ScreenRect Bounds)[] ReadVisibleTextNodesOnMta(nint hwnd, ScreenRect winBounds)
    {
        if (_automation is null || _textOnlyCondition is null || _nameOnlyCache is null || hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd))
            return [];
        var sw = Stopwatch.StartNew();
        if (_automation.ElementFromHandle(hwnd, out IUIAutomationElement? root) < 0 || root is null) return [];
        if (root.FindAllBuildCache(Uia3TreeScope.Descendants, _textOnlyCondition, _nameOnlyCache, out IUIAutomationElementArray? arr) < 0 || arr is null)
            return [];
        if (arr.get_Length(out int count) < 0 || count <= 0) return [];
        int cap = Math.Min(count, 96);
        var list = new List<(string Text, ScreenRect Bounds)>(Math.Min(cap, 48));
        for (int i = 0; i < cap && sw.ElapsedMilliseconds < 45; i++)
        {
            if (arr.GetElement(i, out IUIAutomationElement? el) < 0 || el is null) continue;
            if (el.get_CachedIsOffscreen(out int offV) >= 0 && offV != 0) continue;
            if (el.get_CachedIsPassword(out int pwdV) >= 0 && pwdV != 0) continue;
            if (el.get_CachedName(out string raw) < 0 || string.IsNullOrWhiteSpace(raw)) continue;
            if (el.get_CachedBoundingRectangle(out TAGRECT tr) < 0) continue;
            int w = tr.right - tr.left, h = tr.bottom - tr.top;
            if (w < 4 || h < 4) continue;
            var bounds = new ScreenRect(tr.left, tr.top, w, h);
            if (!winBounds.IsEmpty && !bounds.Intersects(winBounds)) continue;
            string flat = PrivacyRedactor.RedactSecrets(raw.ReplaceLineEndings(" ").Trim());
            if (flat.Length < 2 || flat.Length > 160) continue;
            list.Add((flat, bounds));
        }
        return list.ToArray();
    }

    internal static bool IsUsefulVisibleText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.Trim();
        if (s.Length < 4 || s.Length > 160) return false;
        if (!s.Any(char.IsLetter)) return false;
        // Skip ticking clock readouts (e.g. "11:24", "11:24:09 PM") so they never generate fake UI progress.
        if (System.Text.RegularExpressions.Regex.IsMatch(s, @"^\d{1,2}:\d{2}(:\d{2})?(\s?[AP]M)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return false;
        return true;
    }

    internal static string[] ComputeNewVisibleTexts(IReadOnlyCollection<string> before, IReadOnlyCollection<string> after, int maxItems = 4)
    {
        if (after.Count == 0) return [];
        var seenBefore = before is HashSet<string> hs && hs.Comparer == StringComparer.OrdinalIgnoreCase
            ? hs : new HashSet<string>(before, StringComparer.OrdinalIgnoreCase);
        var added = new List<string>(maxItems);
        foreach (string raw in after)
        {
            if (!IsUsefulVisibleText(raw)) continue;
            string norm = raw.Trim();
            if (seenBefore.Contains(norm)) continue;
            if (added.Contains(norm, StringComparer.OrdinalIgnoreCase)) continue;
            added.Add(norm);
            if (added.Count >= maxItems) break;
        }
        return added.ToArray();
    }

    /// <summary>
    /// Attaches concise same-row label context to interactive controls that share an identical Name
    /// (e.g. multiple "Mark done", "Edit", "Delete", or "Open" buttons in tables/lists/forms).
    /// </summary>
    internal static void DisambiguateDuplicateControlsByRow(List<SemanticElement> elements, IReadOnlyList<(string Text, ScreenRect Bounds)> textNodes)
    {
        if (elements.Count < 2 || textNodes.Count == 0) return;
        var groups = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < elements.Count; i++)
        {
            SemanticElement el = elements[i];
            if (!el.IsInteractive || string.IsNullOrWhiteSpace(el.Name) || el.Bounds.IsEmpty) continue;
            if (el.Role is not ("button" or "splitbutton" or "hyperlink" or "link" or "checkbox" or "radiobutton" or "switch" or "toggle" or "menuitem" or "edit" or "combobox"))
                continue;
            string key = el.Name.Trim();
            if (!groups.TryGetValue(key, out var list))
            {
                list = new List<int>(4);
                groups[key] = list;
            }
            list.Add(i);
        }

        int labeled = 0;
        foreach (var (sharedName, indices) in groups)
        {
            if (indices.Count < 2) continue;
            foreach (int idx in indices)
            {
                if (labeled >= 18) return;
                SemanticElement el = elements[idx];
                if (!string.IsNullOrWhiteSpace(el.ContextLabel)) continue;
                int yTol = Math.Max(14, (int)(el.Bounds.Height * 0.65));
                bool preferRight = el.Role is "checkbox" or "radiobutton" or "switch" or "toggle";

                string? bestLeft = null;
                int bestLeftX = int.MaxValue;
                string? bestRight = null;
                int bestRightDist = int.MaxValue;

                foreach (var (rawText, tBounds) in textNodes)
                {
                    if (tBounds.IsEmpty) continue;
                    if (Math.Abs(tBounds.CenterY - el.Bounds.CenterY) > yTol) continue;
                    string t = rawText.Trim();
                    if (t.Length < 2 || string.Equals(t, sharedName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (tBounds.CenterX < el.Bounds.CenterX)
                    {
                        // Leftmost meaningful cell in a row (skips short single-word badges when a longer title precedes it).
                        int scoreX = t.Length >= 4 ? tBounds.X : tBounds.X + 2000;
                        if (scoreX < bestLeftX)
                        {
                            bestLeftX = scoreX;
                            bestLeft = t;
                        }
                    }
                    else
                    {
                        int dist = tBounds.X - el.Bounds.Right;
                        if (dist >= -8 && dist < bestRightDist)
                        {
                            bestRightDist = dist;
                            bestRight = t;
                        }
                    }
                }

                string? chosen = preferRight ? (bestRight ?? bestLeft) : (bestLeft ?? bestRight);
                if (!string.IsNullOrWhiteSpace(chosen))
                {
                    elements[idx] = el with { ContextLabel = chosen.Length <= 48 ? chosen : chosen[..47] + "…" };
                    labeled++;
                }
            }
        }
    }

    public StateDelta ComputeDelta(nint preferredHwnd = 0)
    {
        nint previousWindow = _lastWindowHwnd;
        string previousTitle = _lastWindowTitle;
        nint previousTextsHwnd = _lastTextsHwnd;
        string[] previousTexts = _lastVisibleTexts;
        var previousSnapshot = new Dictionary<string, ElementSignature>(_lastState, StringComparer.OrdinalIgnoreCase);

        SemanticSnapshot current = CaptureSnapshot(preferredHwnd, resetRefs: false);
        bool windowChanged = current.Hwnd != previousWindow ||
                             !string.Equals(current.WindowTitle, previousTitle, StringComparison.Ordinal);

        string[] newTexts = (!windowChanged && current.Hwnd == previousTextsHwnd)
            ? ComputeNewVisibleTexts(previousTexts, _lastVisibleTexts, maxItems: 4)
            : [];

        var added = new List<SemanticElement>();
        var changed = new List<SemanticElement>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? focusedRef = null;

        foreach (SemanticElement el in current.Elements)
        {
            seen.Add(el.RefId);
            if (el.IsFocused) focusedRef = el.RefId;
            var sig = ElementSignature.From(el);
            if (!previousSnapshot.TryGetValue(el.RefId, out ElementSignature prev))
                added.Add(el);
            else if (prev != sig)
                changed.Add(el);
        }

        string[] removed = previousSnapshot.Keys.Where(id => !seen.Contains(id)).Take(16).ToArray();
        bool hasChanges = windowChanged || added.Count > 0 || changed.Count > 0 || removed.Length > 0 || newTexts.Length > 0;

        string formatted = windowChanged || added.Count + changed.Count > 8 || !hasChanges
            ? current.FormattedSkeleton
            : BuildCompactDelta(focusedRef, added, changed, removed, current);

        if (newTexts.Length > 0)
        {
            var tb = new StringBuilder(formatted);
            tb.AppendLine().AppendLine("NEW ON SCREEN:");
            foreach (string nt in newTexts)
                tb.AppendLine($"+ \"{nt}\"");
            formatted = tb.ToString().TrimEnd();
        }

        return new StateDelta(
            WindowChanged: windowChanged,
            NewWindowTitle: windowChanged ? current.WindowTitle : null,
            FocusedRef: focusedRef,
            Added: added.ToArray(),
            RemovedRefs: removed,
            Changed: changed.ToArray(),
            HasChanges: hasChanges,
            FormattedDelta: formatted,
            Snapshot: current);
    }

    private static string BuildCompactDelta(string? focusedRef, List<SemanticElement> added,
        List<SemanticElement> changed, string[] removed, SemanticSnapshot current)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"WINDOW: \"{PrivacyRedactor.RedactSecrets(current.WindowTitle)}\" ({current.ProcessName})");
        if (focusedRef is not null) sb.AppendLine($"FOCUSED: [{focusedRef}]");
        if (added.Count > 0)
            foreach (SemanticElement e in added.Take(10)) sb.AppendLine("+ " + e.FormatCompactLine());
        if (changed.Count > 0)
            foreach (SemanticElement e in changed.Take(10)) sb.AppendLine("~ " + e.FormatCompactLine());
        if (removed.Length > 0)
            sb.AppendLine("- Removed: " + string.Join(", ", removed.Select(id => $"[{id}]")));
        return sb.ToString().TrimEnd();
    }

    public SemanticElement? FindBestElement(string query, string? zoneFilter = null, IEnumerable<SemanticElement>? extras = null)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        string q = query.Trim();
        string? z = NormalizeZone(zoneFilter);
        IEnumerable<SemanticElement> pool = extras is null ? _refs.All() : _refs.All().Concat(extras);

        SemanticElement? best = null;
        double bestScore = 0;
        foreach (SemanticElement el in pool)
        {
            if (el.Bounds.IsEmpty) continue;
            if (z is not null && !string.Equals(el.Zone, z, StringComparison.OrdinalIgnoreCase)) continue;
            double s = FuzzyScore(q, el.Name, el.AutomationId, el.Value, el.Role);
            if (el.IsInteractive) s += 0.08;
            if (el.Source == ElementSource.Uia) s += 0.04;
            if (s > bestScore)
            {
                bestScore = s;
                best = el;
            }
        }
        return bestScore >= 0.48 ? best : null;
    }

    public static string? NormalizeZone(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string z = raw.Trim().ToLowerInvariant().Replace('_', ' ');
        return z switch
        {
            "top" or "top bar" or "toolbar" or "header" or "tabs" => "TOP BAR",
            "left" or "left list" or "sidebar" or "nav" or "chats" or "list" => "LEFT LIST",
            "main" or "main pane" or "center" or "content" or "editor" or "chat" => "MAIN PANE",
            "right" or "right pane" or "inspector" => "RIGHT PANE",
            "bottom" or "bottom bar" or "footer" or "status" => "BOTTOM BAR",
            "dialog" or "modal" or "popup" => "DIALOG",
            _ => null,
        };
    }

    public static double FuzzyScore(string query, string name, string? autoId, string? value, string role)
    {
        string q = query.Trim().ToLowerInvariant();
        string n = (name ?? "").Trim().ToLowerInvariant();
        string a = (autoId ?? "").Trim().ToLowerInvariant();
        string v = (value ?? "").Trim().ToLowerInvariant();
        if (n.Length == 0 && a.Length == 0 && v.Length == 0) return 0;

        if (n == q || a == q) return 1.0;
        if (n.StartsWith(q, StringComparison.Ordinal)) return 0.92;
        if (n.Contains(q, StringComparison.Ordinal)) return 0.84;
        if (a.Contains(q, StringComparison.Ordinal)) return 0.78;
        if (v.Contains(q, StringComparison.Ordinal)) return 0.68;

        string[] qTokens = q.Split([' ', '-', '_', ',', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (qTokens.Length == 0) return 0;
        string hay = $"{n} {a} {role}";
        int hits = qTokens.Count(t => hay.Contains(t, StringComparison.Ordinal));
        return hits > 0 ? 0.45 + 0.40 * hits / qTokens.Length : 0;
    }

    public bool TryFindElementBySelector(nint hwnd, string? role, string? name, string? automationId, out SemanticElement? match)
    {
        match = null;
        if (hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd)) return false;
        SemanticSnapshot snap = CaptureSnapshot(hwnd, resetRefs: false, maxNodes: 96);
        match = snap.Elements.FirstOrDefault(el => Matches(el, role, name, automationId));
        if (match is not null) return true;
        if (!string.IsNullOrWhiteSpace(name))
        {
            match = FindBestElement(name);
            if (match is not null) return true;
        }
        return false;
    }

    private static bool Matches(SemanticElement el, string? role, string? name, string? automationId)
    {
        if (!string.IsNullOrWhiteSpace(automationId) &&
            !string.Equals(el.AutomationId, automationId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(role) &&
            !string.Equals(el.Role, role, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.IsNullOrWhiteSpace(name) &&
            !el.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
            return false;
        return !string.IsNullOrWhiteSpace(automationId) || !string.IsNullOrWhiteSpace(name);
    }

    // --- MTA-Marshaled Pattern Operations (Zero UIA2, Zero UI-Thread Blocking) ---
    public bool TryInvokePattern(IUIAutomationElement handle, out string? desc)
    {
        var res = RunOnMta(() =>
        {
            if (handle.GetCurrentPattern(Uia3.UIA_InvokePatternId, out object? invObj) >= 0 && invObj is IUIAutomationInvokePattern inv)
            {
                if (inv.Invoke() >= 0) return (true, (string?)"InvokePattern");
            }
            if (handle.GetCurrentPattern(Uia3.UIA_TogglePatternId, out object? togObj) >= 0 && togObj is IUIAutomationTogglePattern tog)
            {
                if (tog.Toggle() >= 0) return (true, (string?)"TogglePattern");
            }
            if (handle.GetCurrentPattern(Uia3.UIA_SelectionItemPatternId, out object? selObj) >= 0 && selObj is IUIAutomationSelectionItemPattern sel)
            {
                if (sel.Select() >= 0) return (true, (string?)"SelectionItemPattern");
            }
            if (handle.GetCurrentPattern(Uia3.UIA_ExpandCollapsePatternId, out object? expObj) >= 0 && expObj is IUIAutomationExpandCollapsePattern exp)
            {
                if (exp.get_CurrentExpandCollapseState(out var st) >= 0)
                {
                    int hr = st == Uia3ExpandCollapseState.Collapsed ? exp.Expand() : exp.Collapse();
                    if (hr >= 0) return (true, (string?)"ExpandCollapsePattern");
                }
            }
            return (false, (string?)null);
        }, (false, (string?)null), timeoutMs: 800);
        desc = res.Item2;
        return res.Item1;
    }

    public bool TryTogglePattern(IUIAutomationElement handle) =>
        RunOnMta(() =>
        {
            if (handle.GetCurrentPattern(Uia3.UIA_TogglePatternId, out object? obj) >= 0 && obj is IUIAutomationTogglePattern tog)
                return tog.Toggle() >= 0;
            if (handle.GetCurrentPattern(Uia3.UIA_SelectionItemPatternId, out object? selObj) >= 0 && selObj is IUIAutomationSelectionItemPattern sel)
                return sel.Select() >= 0;
            return false;
        }, false, timeoutMs: 800);

    internal static bool ValuesMatchNormalized(string actual, string expected)
    {
        if (string.Equals(actual, expected, StringComparison.Ordinal)) return true;
        string normActual = actual.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n');
        string normExpected = expected.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n');
        return string.Equals(normActual, normExpected, StringComparison.Ordinal);
    }

    public bool? VerifyValue(IUIAutomationElement handle, string expected) =>
        RunOnMta<bool?>(() =>
        {
            if (handle.get_CurrentIsPassword(out int password) < 0 || password != 0 ||
                handle.GetCurrentPattern(Uia3.UIA_ValuePatternId, out object? pattern) < 0 ||
                pattern is not IUIAutomationValuePattern value || value.get_CurrentValue(out string actual) < 0)
                return null;
            return ValuesMatchNormalized(actual, expected);
        }, null, timeoutMs: 250);

    public bool TrySetValue(IUIAutomationElement handle, string text, bool clearFirst) =>
        RunOnMta(() =>
        {
            if (handle.GetCurrentPattern(Uia3.UIA_ValuePatternId, out object? obj) < 0 || obj is not IUIAutomationValuePattern vp)
                return false;
            if (vp.get_CurrentIsReadOnly(out int ro) >= 0 && ro != 0)
                return false;
            string next = text;
            if (!clearFirst && vp.get_CurrentValue(out string cur) >= 0 && !string.IsNullOrEmpty(cur))
                next = cur + text;
            return vp.SetValue(next) >= 0;
        }, false, timeoutMs: 800);

    public bool TryFocus(IUIAutomationElement handle) =>
        RunOnMta(() => handle.SetFocus() >= 0, false, timeoutMs: 600);

    public bool TryScrollPattern(IUIAutomationElement handle, string direction, int amount) =>
        RunOnMta(() =>
        {
            if (handle.GetCurrentPattern(Uia3.UIA_ScrollPatternId, out object? obj) < 0 || obj is not IUIAutomationScrollPattern sp)
                return false;
            var inc = amount >= 6 ? Uia3ScrollAmount.LargeIncrement : Uia3ScrollAmount.SmallIncrement;
            var dec = amount >= 6 ? Uia3ScrollAmount.LargeDecrement : Uia3ScrollAmount.SmallDecrement;
            sp.get_CurrentVerticallyScrollable(out int vs);
            sp.get_CurrentHorizontallyScrollable(out int hs);
            return direction.ToLowerInvariant() switch
            {
                "up" when vs != 0 => sp.Scroll(Uia3ScrollAmount.NoAmount, dec) >= 0,
                "down" when vs != 0 => sp.Scroll(Uia3ScrollAmount.NoAmount, inc) >= 0,
                "left" when hs != 0 => sp.Scroll(dec, Uia3ScrollAmount.NoAmount) >= 0,
                "right" when hs != 0 => sp.Scroll(inc, Uia3ScrollAmount.NoAmount) >= 0,
                _ => false,
            };
        }, false, timeoutMs: 800);

    private static bool IsSensitiveTextControl(IUIAutomationElement element, string role)
    {
        if (element.get_CurrentIsPassword(out int password) < 0 || password != 0) return true;
        element.get_CurrentName(out string name);
        element.get_CurrentAutomationId(out string id);
        element.get_CurrentClassName(out string className);
        return PrivacyRedactor.IsSensitiveField(name, id, role, className, false);
    }

    public string? ReadActiveDocumentText(nint hwnd, int maxChars = 4000) =>
        RunOnMta(() =>
        {
            if (_automation is null || hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd)) return null;
            if (PrivacyRedactor.IsSensitiveWindow(GetWindowTitle(hwnd), GetProcessName(hwnd)) ||
                OwnedDialogs(hwnd).Any(dialog => dialog.Sensitive)) return null;
            if (_automation.ElementFromHandle(hwnd, out IUIAutomationElement? root) < 0 || root is null) return null;
            if (_automation.CreatePropertyCondition(Uia3.UIA_ControlTypePropertyId, Uia3.IntVariant(Uia3.UIA_DocumentControlTypeId), out var docCond) >= 0 && docCond is not null)
            {
                if (root.FindFirst(Uia3TreeScope.Descendants, docCond, out var docEl) >= 0 && docEl is not null)
                {
                    if (IsSensitiveTextControl(docEl, "document")) return null;
                    if (docEl.GetCurrentPattern(Uia3.UIA_TextPatternId, out object? tpObj) >= 0 && tpObj is IUIAutomationTextPattern tp &&
                        tp.get_DocumentRange(out var range) >= 0 && range is not null &&
                        range.GetText(maxChars, out string txt) >= 0 && !string.IsNullOrWhiteSpace(txt))
                        return PrivacyRedactor.RedactSecrets(txt.Trim());
                }
            }
            if (_automation.CreatePropertyCondition(Uia3.UIA_ControlTypePropertyId, Uia3.IntVariant(Uia3.UIA_EditControlTypeId), out var editCond) >= 0 && editCond is not null)
            {
                if (root.FindFirst(Uia3TreeScope.Descendants, editCond, out var editEl) >= 0 && editEl is not null)
                {
                    if (IsSensitiveTextControl(editEl, "edit")) return null;
                    if (editEl.GetCurrentPattern(Uia3.UIA_TextPatternId, out object? tpObj) >= 0 && tpObj is IUIAutomationTextPattern tp &&
                        tp.get_DocumentRange(out var range) >= 0 && range is not null &&
                        range.GetText(maxChars, out string txt) >= 0 && !string.IsNullOrWhiteSpace(txt))
                        return PrivacyRedactor.RedactSecrets(txt.Trim());
                }
            }
            return null;
        }, null, timeoutMs: 800);

    private void PopulateEditValuesLazily(List<SemanticElement> elements)
    {
        var editIndices = new List<int>(10);
        for (int i = 0; i < elements.Count && editIndices.Count < 10; i++)
        {
            if (elements[i].Role is "edit" or "combobox" && !elements[i].IsRedacted && elements[i].Uia3Handle is not null)
                editIndices.Add(i);
        }
        if (editIndices.Count == 0) return;

        var values = RunOnMta(() =>
        {
            var res = new List<(int Idx, string? Val)>(editIndices.Count);
            foreach (int i in editIndices)
            {
                var h = elements[i].Uia3Handle!;
                if (h.GetCurrentPattern(Uia3.UIA_ValuePatternId, out object? obj) >= 0 && obj is IUIAutomationValuePattern vp &&
                    vp.get_CurrentValue(out string val) >= 0 && !string.IsNullOrEmpty(val))
                {
                    res.Add((i, PrivacyRedactor.RedactElementValue(val, false, elements[i].IsRedacted)));
                }
            }
            return res;
        }, [], timeoutMs: 250);

        foreach (var (idx, val) in values)
        {
            if (!string.IsNullOrEmpty(val))
                elements[idx] = elements[idx] with { Value = val };
        }
    }

    public bool TryScrollIntoView(IUIAutomationElement handle) =>
        RunOnMta(() =>
        {
            if (handle.GetCurrentPattern(Uia3.UIA_ScrollItemPatternId, out object? obj) >= 0 &&
                obj is IUIAutomationScrollItemPattern sip)
                return sip.ScrollIntoView() >= 0;
            return false;
        }, false, timeoutMs: 600);

    public string ExtractFormFieldsSummary(nint hwnd)
    {
        if (hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd) || GetProcessName(hwnd).Equals("Nothing", StringComparison.OrdinalIgnoreCase))
            hwnd = OsFastPath.FindTopExternalWindow();
        if (hwnd == 0) return "No target window found.";

        string title = GetWindowTitle(hwnd);
        string proc = GetProcessName(hwnd);
        ScreenRect winBounds = GetWindowBounds(hwnd);
        bool isBrowser = CdpBridge.IsBrowserProcess(proc);
        if (PrivacyRedactor.IsSensitiveWindow(title, proc) || OwnedDialogs(hwnd).Any(dialog => dialog.Sensitive))
            return PrivacyRedactor.Mask;

        // Dedicated full-form UIA3 query INCLUDING offscreen controls below the fold (Google Forms, surveys, long web forms!)
        // and skipping Chrome toolbar/address bar/bookmarks bar and collapsed <select> option spam.
        var rows = RunOnMta(() =>
        {
            var found = new List<string>(32);
            if (_automation is null || _snapshotCache is null) return found;
            if (_automation.ElementFromHandle(hwnd, out IUIAutomationElement? root) < 0 || root is null) return found;

            var typeConds = new List<IUIAutomationCondition>(4);
            foreach (int t in new[] { Uia3.UIA_EditControlTypeId, Uia3.UIA_CheckBoxControlTypeId, Uia3.UIA_RadioButtonControlTypeId, Uia3.UIA_ComboBoxControlTypeId })
            {
                if (_automation.CreatePropertyCondition(Uia3.UIA_ControlTypePropertyId, Uia3.IntVariant(t), out var tc) >= 0 && tc is not null)
                    typeConds.Add(tc);
            }
            if (typeConds.Count == 0) return found;
            _automation.CreateOrConditionFromNativeArray(typeConds.ToArray(), typeConds.Count, out var formCond);
            if (formCond is null) return found;

            if (root.FindAllBuildCache(Uia3TreeScope.Subtree, formCond, _snapshotCache, out var arr) < 0 || arr is null)
                return found;
            if (arr.get_Length(out int count) < 0 || count <= 0) return found;

            int minTop = isBrowser ? winBounds.Y + 145 : winBounds.Y + 32;
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Math.Min(count, 160); i++)
            {
                if (arr.GetElement(i, out var el) < 0 || el is null) continue;
                el.get_CachedControlType(out int ctId);
                string role = Uia3.ControlTypeToRole(ctId);
                el.get_CachedName(out string rawName);
                rawName = (rawName ?? "").Trim();
                if (rawName is "Address and search bar" or "Find" or "Search" or "Search Google or type a URL") continue;
                el.get_CachedBoundingRectangle(out TAGRECT tr);
                el.get_CachedIsOffscreen(out int offV);
                bool offscreen = offV != 0;
                if (!offscreen && tr.top < minTop && tr.bottom <= minTop + 40) continue; // skip browser top chrome

                bool required = rawName.Contains("Required question", StringComparison.OrdinalIgnoreCase) || rawName.Contains('*');
                string cleanName = rawName.Replace("Required question", "", StringComparison.OrdinalIgnoreCase).Replace("*", "").Trim();
                if (string.IsNullOrWhiteSpace(cleanName)) continue;
                if (!seenNames.Add($"{role}|{cleanName}")) continue;

                el.get_CachedAutomationId(out string id);
                el.get_CachedClassName(out string className);
                if (el.get_CachedIsPassword(out int password) < 0 ||
                    PrivacyRedactor.IsSensitiveField(rawName, id, role, className, password != 0))
                {
                    found.Add($"{found.Count + 1}. [{role}] {PrivacyRedactor.Mask}");
                    if (found.Count >= 35) break;
                    continue;
                }
                cleanName = PrivacyRedactor.RedactSecrets(cleanName);
                string valText = "";
                if (role is "edit" or "combobox" &&
                    el.GetCurrentPattern(Uia3.UIA_ValuePatternId, out object? vpObj) >= 0 && vpObj is IUIAutomationValuePattern vp &&
                    vp.get_CurrentValue(out string val) >= 0 && !string.IsNullOrWhiteSpace(val))
                {
                    valText = $" = \"{PrivacyRedactor.RedactSecrets(val.Trim())}\"";
                }
                else if (role is "checkbox" or "radiobutton")
                {
                    int ts = Uia3.ReadCachedInt(el, Uia3.UIA_ToggleToggleStatePropertyId, -1);
                    if (ts == (int)Uia3ToggleState.On) valText = " = \"checked\"";
                }

                bool leaveBlank = cleanName.Contains("leave it blank", StringComparison.OrdinalIgnoreCase) ||
                                  cleanName.Contains("leave blank", StringComparison.OrdinalIgnoreCase);
                string flags = string.Join(", ", new[] { role, required ? "required" : null, leaveBlank ? "LEAVE BLANK - SKIP" : null, offscreen ? "offscreen" : null }.Where(s => s is not null));
                found.Add($"{found.Count + 1}. [{flags}] \"{cleanName}\"{(string.IsNullOrEmpty(valText) ? " (empty)" : valText)}");
                if (found.Count >= 35) break;
            }
            return found;
        }, [], timeoutMs: 1400);

        if (rows.Count == 0)
            return "No interactive form fields detected in page tree. Try scrolling or web(op=\"extract\").";

        var sb = new StringBuilder();
        sb.AppendLine($"FORM FIELDS in \"{PrivacyRedactor.RedactSecrets(title)}\" ({rows.Count} total):");
        foreach (string r in rows) sb.AppendLine("  " + r);
        return sb.ToString().TrimEnd();
    }

    public bool TrySelectDropdownOption(IUIAutomationElement comboHandle, string optionText) =>
        RunOnMta(() =>
        {
            if (comboHandle.GetCurrentPattern(Uia3.UIA_ExpandCollapsePatternId, out object? ecObj) >= 0 &&
                ecObj is IUIAutomationExpandCollapsePattern ec)
            {
                ec.Expand();
                Thread.Sleep(90);
            }
            if (_automation is null) return false;
            if (_automation.GetRootElement(out var root) < 0 || root is null) return false;
            if (_automation.CreatePropertyCondition(Uia3.UIA_ControlTypePropertyId, Uia3.IntVariant(Uia3.UIA_ListItemControlTypeId), out var cond) < 0 || cond is null)
                return false;
            if (root.FindAll(Uia3TreeScope.Descendants, cond, out var items) < 0 || items is null) return false;
            items.get_Length(out int n);
            for (int i = 0; i < Math.Min(n, 60); i++)
            {
                if (items.GetElement(i, out var item) < 0 || item is null) continue;
                item.get_CurrentName(out string nm);
                if (!string.IsNullOrWhiteSpace(nm) && nm.Contains(optionText, StringComparison.OrdinalIgnoreCase))
                {
                    if (item.GetCurrentPattern(Uia3.UIA_SelectionItemPatternId, out object? sObj) >= 0 && sObj is IUIAutomationSelectionItemPattern sp)
                        return sp.Select() >= 0;
                    if (item.GetCurrentPattern(Uia3.UIA_InvokePatternId, out object? iObj) >= 0 && iObj is IUIAutomationInvokePattern ip)
                        return ip.Invoke() >= 0;
                }
            }
            return false;
        }, false, timeoutMs: 1200);

    public string SearchUi(nint hwnd, string query, int maxMatches = 16)
    {
        if (string.IsNullOrWhiteSpace(query)) return "Provide a search query.";
        SemanticSnapshot snap = CaptureSnapshot(hwnd, resetRefs: false, maxNodes: 140);
        var matches = snap.Elements
            .Select(el => (El: el, Score: FuzzyScore(query, el.Name, el.AutomationId, el.Value, el.Role)))
            .Where(x => x.Score >= 0.45)
            .OrderByDescending(x => x.Score)
            .Take(maxMatches)
            .Select(x => x.El)
            .ToArray();
        if (matches.Length == 0)
            return $"No UIA3 controls matching \"{query}\" found.";
        var sb = new StringBuilder();
        sb.AppendLine($"MATCHES FOR \"{query}\":");
        foreach (SemanticElement m in matches) sb.AppendLine("  " + m.FormatCompactLine() + $" [{m.Zone}]");
        return sb.ToString().TrimEnd();
    }

    private static bool IsChromiumOrWebViewProcess(string proc, nint hwnd)
    {
        string p = proc.ToLowerInvariant();
        if (p is "chrome" or "msedge" or "brave" or "arc" or "chromium" or "vivaldi" or "opera"
            or "code" or "obsidian" or "discord" or "slack" or "spotify" or "electron" or "whatsapp.root" or "msedgewebview2")
            return true;
        return false;
    }

    private static bool IsInteractiveRole(string role) => role is
        "button" or "edit" or "combobox" or "checkbox" or "radiobutton" or "hyperlink" or
        "menuitem" or "splitbutton" or "tabitem" or "listitem" or "treeitem" or "slider" or
        "spinner" or "scrollbar" or "document" or "datagrid" or "dataitem";

    private static bool IsWindowChromeButton(SemanticElement el, ScreenRect winBounds)
    {
        if (winBounds.IsEmpty || el.Bounds.Y > winBounds.Y + 56) return false;
        if (el.Role == "menuitem" && el.Name is "System") return true;
        if (el.Role != "button") return false;
        string n = el.Name;
        return n is "Minimize" or "Minimise" or "Maximize" or "Maximise" or "Restore" or "Close" or "System"
               || n.StartsWith("Minimize ", StringComparison.Ordinal)
               || n.StartsWith("Minimise ", StringComparison.Ordinal)
               || n.StartsWith("Maximize ", StringComparison.Ordinal)
               || n.StartsWith("Maximise ", StringComparison.Ordinal)
               || n.StartsWith("Restore ", StringComparison.Ordinal)
               || n.StartsWith("Close ", StringComparison.Ordinal);
    }

    private void UpdateLastState(nint hwnd, string title, SemanticElement[] elements)
    {
        _lastWindowHwnd = hwnd;
        _lastWindowTitle = title;
        _lastState.Clear();
        foreach (SemanticElement el in elements)
            _lastState[el.RefId] = ElementSignature.From(el);
    }

    public static nint ForegroundWindowHandle() => GetForegroundWindow();
    public static nint GetRootHwnd(nint hwnd) => hwnd == 0 ? 0 : (GetAncestor(hwnd, 2 /* GA_ROOT */) is var r && r != 0 ? r : hwnd);

    public static string GetWindowTitle(nint hwnd)
    {
        if (hwnd == 0) return "";
        int len = GetWindowTextLength(hwnd);
        if (len <= 0) return "";
        var sb = new StringBuilder(len + 2);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static readonly ConcurrentDictionary<uint, string> ProcNameCache = new();

    public static string GetProcessName(nint hwnd)
    {
        if (hwnd == 0) return "";
        try
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return "";
            if (ProcNameCache.TryGetValue(pid, out string? cached)) return cached;
            nint hProc = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (hProc != 0)
            {
                try
                {
                    var sb = new StringBuilder(260);
                    int cap = sb.Capacity;
                    if (QueryFullProcessImageName(hProc, 0, sb, ref cap) && cap > 0)
                    {
                        string name = Path.GetFileNameWithoutExtension(sb.ToString(0, cap));
                        if (ProcNameCache.Count > 128) ProcNameCache.Clear();
                        ProcNameCache[pid] = name;
                        return name;
                    }
                }
                finally { CloseHandle(hProc); }
            }
            using Process proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch { return ""; }
    }

    public static ScreenRect GetWindowBounds(nint hwnd)
    {
        if (hwnd == 0) return ScreenRect.Empty;
        if (DwmGetWindowAttribute(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out RECT dwmRect, Marshal.SizeOf<RECT>()) == 0)
            return new(dwmRect.Left, dwmRect.Top, dwmRect.Right - dwmRect.Left, dwmRect.Bottom - dwmRect.Top);
        if (GetWindowRect(hwnd, out RECT rect))
            return new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        return ScreenRect.Empty;
    }

    public static double GetDpiScale(nint hwnd)
    {
        if (hwnd == 0) return 1.0;
        try
        {
            uint dpi = GetDpiForWindow(hwnd);
            if (dpi > 0) return dpi / 96.0;
        }
        catch { }
        return 1.0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _mtaQueue.CompleteAdding();
        bool joined = false;
        try { joined = _mtaThread.Join(1500); } catch { }
        if (joined)
        {
            _mtaQueue.Dispose();
            _mtaReady.Dispose();
            _eventSignal.Dispose();
        }
    }

    // COM event handler implementations (never invoke live cross-process RPCs inside callbacks!)
    private sealed class FocusHandlerImpl(UiaGroundingEngine owner) : IUIAutomationFocusChangedEventHandler
    {
        public int HandleFocusChangedEvent(IUIAutomationElement? sender)
        {
            owner.SignalEvent();
            if (sender is not null)
            {
                try
                {
                    nint hwnd = Uia3.ReadCachedInt(sender, Uia3.UIA_NativeWindowHandlePropertyId);
                    bool pwd = Uia3.ReadCachedBool(sender, Uia3.UIA_IsPasswordPropertyId);
                    string name = pwd ? PrivacyRedactor.Mask : Uia3.ReadCachedString(sender, Uia3.UIA_NamePropertyId);
                    ScreenRect bounds = Uia3.ReadCachedRect(sender);
                    int controlTypeId = Uia3.ReadCachedInt(sender, Uia3.UIA_ControlTypePropertyId);
                    string safeName = PrivacyRedactor.RedactSecrets(name);
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        nint rootHwnd = hwnd != 0 ? GetRootHwnd(hwnd) : GetRootHwnd(GetForegroundWindow());
                        owner.UserInteractionDetected?.Invoke(hwnd, safeName, bounds);
                        owner.UserInteractionDetectedEx?.Invoke(new UserInteractionEvent(hwnd, rootHwnd, safeName, bounds, controlTypeId));
                    });
                }
                catch { }
            }
            return 0;
        }
    }

    private sealed class StructureHandlerImpl(UiaGroundingEngine owner) : IUIAutomationStructureChangedEventHandler
    {
        public int HandleStructureChangedEvent(IUIAutomationElement? sender, Uia3StructureChangeType changeType, int[]? runtimeId)
        {
            owner.SignalEvent();
            return 0;
        }
    }

    private sealed class WindowEventHandlerImpl(UiaGroundingEngine owner) : IUIAutomationEventHandler
    {
        public int HandleAutomationEvent(IUIAutomationElement? sender, int eventId)
        {
            owner.SignalEvent();
            nint hwnd = 0;
            try
            {
                if (sender is not null)
                    hwnd = Uia3.ReadCachedInt(sender, Uia3.UIA_NativeWindowHandlePropertyId);
            }
            catch { }
            owner.WindowOpenedOrChangedEvent?.Invoke(hwnd, eventId);
            return 0;
        }
    }

    private readonly record struct ElementSignature(string Role, string Name, string? ContextLabel, string? Value, ScreenRect Bounds, bool Enabled, bool Focused, bool? Checked, bool? Selected)
    {
        public static ElementSignature From(SemanticElement el) =>
            new(el.Role, el.Name, el.ContextLabel, el.Value, el.Bounds, el.IsEnabled, el.IsFocused, el.IsChecked, el.IsSelected);
    }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(POINT pt);

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint gaFlags);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(nint hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint hWnd);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hWnd, uint uCmd);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hWnd);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryFullProcessImageName(nint hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(nint hObject);
}
