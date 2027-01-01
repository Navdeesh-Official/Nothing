using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using Forms = System.Windows.Forms;

namespace Nothing.ComputerUse;

internal sealed class ComputerUseController : IDisposable
{
    private readonly InferenceEngine _engine;
    private readonly Func<ModelSlot?> _getModel;
    private readonly Func<ModelSlot?>? _getVisionModel;
    private readonly Func<ModelSlot[]>? _getAllModels;
    private readonly Action? _openSettings;
    private readonly Func<bool> _getCpuOnly;
    private readonly Func<InferSsdReasoning> _getQwenReasoning;
    private readonly Action<ComputerUseSettings> _saveSettings;
    private readonly Action<string, string, AgentStepRecord[], RoutineDefinition?>? _recordToHistory;

    private readonly ElementRefTable _refs = new();
    private readonly ScreenCaptureEngine _capture = new();
    private readonly LiveScreenStream _liveStream;
    private readonly UiaGroundingEngine _uia;
    private readonly CdpBridge _cdp;
    private readonly OcrFallback _ocr;
    private readonly OsFastPath _os;
    private readonly InputInterruptHooks _hooks = new();
    private readonly ActionActuator _actuator;
    private readonly SafetyGuard _safety;
    private readonly ComputerUseAgent _agent;
    private readonly WalkthroughController _walkthrough;
    private readonly RoutineStore _routines;
    private readonly FormProfileStore _profileStore;
    private readonly AppMemoryStore? _appMemory;
    private readonly McpConnectorClient _mcp;
    private readonly BackgroundCdpJobRunner _bgCdp = new();
    private readonly ActionUndoStack _undoStack = new();
    private readonly LabelOverlayManager _labels;
    private readonly LiveCallWorkingMemory _liveMemory = new();
    private readonly RealtimeSessionController _realtime;
    private readonly SessionMemory _sessionMemory;
    private readonly SkillCompiler _skills;
    private readonly LocalVoiceEngine _voice;
    private readonly LiveCallSession _liveCall;
    private readonly AnnotationOverlay _overlay = new();
    private readonly ComputerUseHud _hud;
    private long _lastUserClickObserveTick;

    private ComputerUseSettings _settings;
    private nint _ephemeralFocusBeforeInput;
    private readonly object _ctsLock = new();
    private CancellationTokenSource? _activeCts;
    private TaskCompletionSource<string?>? _waitingReplyTcs;
    private TaskCompletionSource<bool>? _inlineConfirmTcs;
    private long _activeRunSeq;
    private string? _resumePrompt;
    private long _cuTaskRunId;
    private volatile bool _isTaskRunning;
    private AgentRunResult? _lastRun;
    private readonly string _interruptLogPath;
    private volatile string? _lastManualStopDetail;
    private bool _disposed;

    public LocalVoiceEngine SharedVoice => _voice;
    public void RefreshShortcutHints() => _hud.RefreshShortcutHints();

    public RoutineStore Routines => _routines;
    public FormProfileStore ProfileStore => _profileStore;
    public AppMemoryStore? AppMemory => _appMemory;
    public McpConnectorClient McpClient => _mcp;
    public SkillCompiler Skills => _skills;
    public ActionUndoStack UndoStack => _undoStack;
    public LabelOverlayManager Labels => _labels;
    public LiveCallWorkingMemory LiveMemory => _liveMemory;
    public RealtimeSessionController Realtime => _realtime;
    public bool IsExcludedFromCapture => _hud.IsExcludedFromCapture && _overlay.IsExcludedFromCapture;

    public ComputerUseController(
        AppPaths paths,
        string workspacePath,
        InferenceEngine engine,
        ComputerUseSettings initialSettings,
        Func<ModelSlot?> getModel,
        Func<bool> getCpuOnly,
        Func<InferSsdReasoning> getQwenReasoning,
        Action<ComputerUseSettings> saveSettings,
        Func<ModelSlot?>? getVisionModel = null,
        Func<ModelSlot[]>? getAllModels = null,
        Action? openSettings = null,
        Action<string, string, AgentStepRecord[], RoutineDefinition?>? recordToHistory = null,
        LocalVoiceEngine? sharedVoice = null,
        AppMemoryStore? appMemory = null)
    {
        _engine = engine;
        _settings = initialSettings;
        _getModel = getModel;
        _getVisionModel = getVisionModel;
        _getAllModels = getAllModels;
        _openSettings = openSettings;
        _getCpuOnly = getCpuOnly;
        _getQwenReasoning = getQwenReasoning;
        _saveSettings = saveSettings;
        _recordToHistory = recordToHistory;
        _voice = sharedVoice ?? new LocalVoiceEngine();
        _voice.PreferredDeviceName = _settings.AudioDeviceName;

        _uia = new(_refs);
        _liveStream = new(_capture);
        _cdp = new(_refs);
        _ocr = new(_refs, _capture);
        _os = new(workspacePath);
        _capture.BlackoutSensitiveWindows = _settings.BlackoutSensitiveWindows;
        _actuator = new(_refs, _uia, _hooks)
        {
            Speed = _settings.MouseSpeed,
            Posture = _settings.Posture,
            BackgroundMode = _settings.BackgroundMode,
            OnDryRunPreview = msg => PublishStatus(new(HudState.Acting, "Dry Run", msg, GroundingBadge: "DRY")),
            OnCursorMove = (x, y, caption) => _overlay.ShowAiCursor(x, y, caption),
            OnCursorPressed = pressed => _overlay.SetAiCursorPressed(pressed),
            OnClickRipple = (x, y) => _overlay.EmitClickRipple(x, y),
            OnTargetHighlight = (bounds, caption) => _overlay.PulseTargetFrame(bounds, caption),
        };
        _voice.AudioLevelChanged += level => _hud?.SetAudioLevel(level);
        _safety = new(workspacePath);
        _appMemory = appMemory;
        _profileStore = new(paths.Data);
        _sessionMemory = new(paths.Data, appMemory);
        _skills = new(paths.Data);
        _interruptLogPath = Path.Combine(paths.Data, "logs", "cu-interrupt.log");
        _mcp = new(paths.Data);
        AppShortcutRegistry.LoadUserOverrides(paths.Data);
        _labels = new(_overlay, _refs, _capture, () => _hud is null ? ScreenRect.Empty : _hud.GetScreenRect())
        {
            DefaultAnchor = _settings.EffectivePreferredLabelAnchor,
        };
        _labels.ApplyCaptureExclusion(_settings.HideCapsuleFromCapture);
        _labels.PreferredAnchorChanged += anchor =>
        {
            _settings = _settings with { PreferredLabelAnchor = anchor };
            _saveSettings(_settings);
        };
        _labels.ActiveCountChanged += count => _hud?.SetMarksVisible(count > 0 || (_walkthrough?.IsActive ?? false));
        _labels.TranscriptEvent += (_, text) =>
        {
            if (!_isTaskRunning) _recordToHistory?.Invoke("Computer Use", text, [], null);
        };
        _realtime = new RealtimeSessionController(
            _labels, _capture, _engine,
            ResolveComputerUseModels, ResolveVisionQaModel,
            _getCpuOnly, () => _settings, _voice, PublishStatus,
            (title, body) => _recordToHistory?.Invoke(title, body, [], null));
        _labels.WidgetDismissedByUser += id =>
        {
            if (_realtime.OwnsScoreboard(id)) _realtime.Stop(dismissScoreboard: false);
        };
        _labels.ScoreboardNextRequested += id =>
        {
            if (_realtime.OwnsScoreboard(id)) _realtime.TriggerNextRound();
        };
        _labels.ScoreboardPauseToggleRequested += id =>
        {
            if (_realtime.OwnsScoreboard(id)) _realtime.TogglePause();
        };
        _labels.ScoreboardResetRequested += id =>
        {
            if (_realtime.OwnsScoreboard(id)) _realtime.ResetScore();
        };
        _labels.ScoreboardChanged += sb =>
        {
            if (_realtime.OwnsScoreboard(sb.Id)) _realtime.SyncScoreFromWidget(sb);
        };
        _uia.UserInteractionDetectedEx += OnUserInteractionDuringLiveCall;
        _walkthrough = new(_uia, items =>
        {
            _overlay.SetItems(items);
            _hud?.SetMarksVisible(items.Length > 0);
            _hooks.WatchClicksForGuide = items.Length > 0;
        }, PublishStatus, _hooks, setTrackedWindow: hwnd => _overlay.SetTrackedWindow(hwnd), refs: _refs);
        _agent = new(
            _refs, _uia, _cdp, _os, _ocr, _actuator, _safety, _engine,
            ResolveVisionQaModel, _profileStore, _labels, WaitForUserReplyAsync, _sessionMemory,
            onStartWalkthrough: (steps, hwnd) =>
            {
                _walkthrough.Start(steps, hwnd);
                _hud?.SetMarksVisible(steps.Length > 0);
            },
            onWalkthroughControl: op =>
            {
                switch (op)
                {
                    case "next": _walkthrough.NextStep(); break;
                    case "back": _walkthrough.PreviousStep(); break;
                    case "stop": StopWalkthroughInternal(); break;
                    case "clear":
                        StopWalkthroughInternal();
                        _overlay.SetItems([]);
                        break;
                }
            },
            getWalkthroughStatus: FormatActiveWalkthroughSummary,
            mcp: _mcp,
            bgCdp: _bgCdp,
            undoStack: _undoStack,
            onBgJobsChanged: count => _hud?.SetBackgroundJobCount(count),
            onBgJobDelivered: (title, body) => _recordToHistory?.Invoke(title, body, [], null),
            skills: _skills,
            liveMemory: _liveMemory);
        _agent.GetLastInterrupt = () => _hooks.LastInterrupt;
        _routines = new(paths.Data);

        _hud = new ComputerUseHud(_settings);
        _liveCall = new LiveCallSession(
            _voice,
            _engine,
            _uia,
            _os,
            _appMemory,
            ResolveComputerUseModels,
            _getCpuOnly,
            () => _settings,
            () => ResolveLiveExternalHwnd(),
            ExecuteActionTurnForCallAsync,
            update => _hud.UpdateLiveCallState(update),
            (title, body) => _recordToHistory?.Invoke(title, body, [], null))
        {
            TrySteerActiveTask = text =>
            {
                if (!_isTaskRunning) return false;
                _agent.InjectSteering(text);
                return true;
            },
            OnCancelActiveTask = AbortActiveTaskOnly,
            OnCallStarted = () =>
            {
                _liveMemory.BeginSession();
                nint h = ResolveLiveExternalHwnd(consumeEphemeral: false);
                if (h != 0) _uia.StartWatching(h);
            },
            OnCallStopped = () =>
            {
                _liveStream.Stop();
                _realtime.Stop(dismissScoreboard: false);
                _liveMemory.EndSession();
                if (!_isTaskRunning && !_walkthrough.IsActive) _uia.StopWatching();
            },
            TryHandleRealtimeCommand = text => _realtime.TryHandleCommand(text),
            GetLiveMemoryContext = () => _liveMemory.FormatForVoicePrompt(),
            GetScreenVocabulary = CaptureQuickScreenVocabulary,
            RecordLiveUtterance = (role, text) => _liveMemory.RecordUtterance(role, text),
            TryHandleVoiceApproval = text =>
            {
                if (_inlineConfirmTcs is not { } tcs) return false;
                string low = text.Trim().ToLowerInvariant().TrimEnd('.', '!', '?');
                if (low is "yes" or "yeah" or "yep" or "go ahead" or "send it" or "confirm" or "proceed" or "allow" or "ok" or "okay")
                {
                    tcs.TrySetResult(true);
                    return true;
                }
                if (low is "no" or "nope" or "deny" or "cancel" or "stop" or "don't" or "skip")
                {
                    tcs.TrySetResult(false);
                    return true;
                }
                return false;
            },
            TryMutateLabel = text => _labels.TryMutateNaturalCommand(text, ResolveLiveExternalHwnd()),
            TryRunInstantCommand = async (text, ct) =>
            {
                if (LabelOverlayManager.IsClearAllLabelsCommand(text))
                {
                    ClearAllMarks();
                    return (true, "Cleared all labels.");
                }
                if (GuideOnly(text)) return (false, null);
                nint hwnd = ResolveLiveExternalHwnd(consumeEphemeral: false);
                string proc = hwnd != 0 && ElementRefTable.IsWindowAlive(hwnd) ? UiaGroundingEngine.GetProcessName(hwnd) : "";
                _labels.ClearStaleTaskLabels(text, hwnd, proc);
                try
                {
                    var (handled, res, _) = await InstantCommandEngine.TryExecuteAsync(text, hwnd, _uia, _actuator, ct, ClearAllMarks).ConfigureAwait(false);
                    if (handled && res is not null)
                    {
                        _lastRun = res;
                        return (true, res.Summary);
                    }
                }
                finally
                {
                    if (!_isTaskRunning) _overlay.HideAiCursor();
                }
                return (false, null);
            },
            UpsertLiveLabel = (text, existingId, isStreaming) =>
            {
                nint hwnd = ResolveLiveExternalHwnd(consumeEphemeral: false);
                if (!string.IsNullOrWhiteSpace(existingId))
                {
                    _labels.UpdateStreamingText(existingId, text, done: !isStreaming, targetHwnd: hwnd);
                    return existingId;
                }
                LiveLabelState created = _labels.Say(
                    text, anchor: null, style: "card", isStreaming: isStreaming,
                    targetHwnd: hwnd, emitTranscript: false);
                return created.Id;
            },
            OnSpeedChangeRequested = speed =>
            {
                _settings = _settings with { MouseSpeed = speed };
                _actuator.Speed = speed;
                _saveSettings(_settings);
                _hud.ApplySettings(_settings);
            },
            OnUndoRequested = () =>
            {
                bool ok = _undoStack.UndoLastRun(out string summary);
                return (ok, summary);
            },
        };
        _overlay.GetHudAvoidRect = () => _hud.GetScreenRect();
        _hud.SubmitRequested += text => _ = HandleSubmitAsync(text);
        _hud.SteerRequested += text =>
        {
            if (_inlineConfirmTcs is { } confirmTcs)
            {
                string low = text.Trim().ToLowerInvariant();
                if (low is "go ahead" or "yes" or "y" or "ok" or "confirm" or "allow" or "proceed")
                {
                    confirmTcs.TrySetResult(true);
                    return;
                }
                if (low is "no" or "deny" or "cancel" or "stop" or "skip")
                {
                    confirmTcs.TrySetResult(false);
                    return;
                }
            }
            if (_waitingReplyTcs is { } replyTcs)
            {
                replyTcs.TrySetResult(text);
                return;
            }
            if (_isTaskRunning)
            {
                _agent.InjectSteering(text);
                PublishStatus(new(HudState.Thinking, "Redirecting…", text));
                return;
            }
            if (_walkthrough.IsActive && TryHandleInstantWalkthroughCommand(text))
                return;
            // Unified conversation: any follow-up from the steer strip (during a walkthrough or on-screen label)
            // routes right into the unified loop so the model can answer, label, guide, or act seamlessly!
            _ = HandleSubmitAsync(text);
        };
        _hud.PauseRequested += () => _hooks.TriggerManualInterrupt(InterruptReason.ManualClick, "Paused from HUD.");
        _hud.ResumeRequested += () =>
        {
            string? resume = Interlocked.Exchange(ref _resumePrompt, null);
            if (resume is not null) _ = HandleSubmitAsync(resume);
        };
        _hud.StopRequested += () => StopActive(InterruptReason.StopButton, "Stopped from HUD.");
        _hud.MicToggleRequested += () => _ = ToggleVoiceInSessionAsync();
        _hud.LiveCallToggleRequested += ToggleLiveCall;
        _agent.AwaitingVoiceInput = () => _liveCall.AwaitingVoiceInput;
        _hud.LiveCallMuteRequested += () => _liveCall.ToggleMute();
        _hud.ClearMarksRequested += ClearAllMarks;
        _hud.SaveRoutineRequested += SaveLastTraceAsRoutine;
        _hud.UndoLastRunRequested += UndoLastRun;
        _hud.ReplayLastRunRequested += OpenReplayWindow;
        _hud.RunRoutineRequested += r => _ = RunRoutineAsync(r);
        _hud.ListRoutinesRequested += () => _routines.ListAll();
        _hud.ListModelSwitchesRequested += BuildHudModelChoices;
        _hud.SwitchModelRequested += (_, modeKey) =>
        {
            string key = (modeKey ?? "").Trim().ToLowerInvariant();
            if (key is "local:fast")
            {
                _settings = _settings with
                {
                    ExecutionMode = ComputerUseSettings.LocalMode,
                    LocalProfile = ComputerUseSettings.LocalFastProfile,
                    ActiveComboId = null,
                    PreferredModelSlot = null,
                    VisionQaModelSlot = null,
                    EnableVocaelaSidecar = true,
                };
            }
            else if (key is "local:smart" or ComputerUseSettings.LocalMode)
            {
                _settings = _settings with
                {
                    ExecutionMode = ComputerUseSettings.LocalMode,
                    LocalProfile = ComputerUseSettings.LocalSmartProfile,
                    ActiveComboId = null,
                    PreferredModelSlot = null,
                    VisionQaModelSlot = null,
                    EnableVocaelaSidecar = false,
                };
            }
            else
            {
                _settings = _settings with
                {
                    ExecutionMode = ComputerUseSettings.CloudMode,
                    ActiveComboId = null,
                    PreferredModelSlot = null,
                };
            }
            _saveSettings(_settings);
            _hud.ApplySettings(_settings);
            PreWarmComputerUseModel();
        };
        _hud.BeforeActivateRequested += CaptureEphemeralFocusBeforeInput;
        _hud.RestoreEphemeralFocusRequested += RestoreEphemeralFocus;
        _hud.InputDeactivated += () => _ephemeralFocusBeforeInput = 0;
        _hud.SpeedChangedRequested += speed =>
        {
            _settings = _settings with { MouseSpeed = speed };
            _actuator.Speed = speed;
            _saveSettings(_settings);
        };
        _hud.ContinuousVoiceChangedRequested += enabled =>
        {
            _settings = _settings with { ContinuousVoice = enabled };
            _saveSettings(_settings);
        };
        _hud.VoiceReplyChangedRequested += enabled =>
        {
            _settings = _settings with { EnableVoiceReply = enabled };
            if (!enabled) _voice.StopSpeaking();
            _saveSettings(_settings);
        };
        _hud.SecurityLevelChangedRequested += level =>
        {
            _settings = _settings with { SecurityLevel = level, FullAccess = level == SecurityLevel.Turbo };
            _saveSettings(_settings);
        };
        _hud.PostureChangedRequested += posture =>
        {
            _settings = _settings with { Posture = posture };
            _actuator.Posture = posture;
            _saveSettings(_settings);
            PublishStatus(new(HudState.Ready, posture == ExecutionPosture.Drive ? "Ready" : posture.ToString(),
                GroundingBadge: posture == ExecutionPosture.Tutor ? "TUTOR" : posture == ExecutionPosture.DryRun ? "DRY" : "UIA3"));
        };
        _hud.SettingsRequested += () => _openSettings?.Invoke();
        _hud.ClosedByUser += () => StopActive(InterruptReason.GlobalHotkey, "HUD dismissed.");

        _hooks.TabConfirmPressed += () =>
        {
            _inlineConfirmTcs?.TrySetResult(true);
        };
        _hooks.Interrupted += evt =>
        {
            // Drop stale delayed ThreadPool interrupt events from an already superseded run!
            if (evt.GuardSeq != 0 && evt.GuardSeq < _hooks.CurrentGuardSeq) return;
            Interlocked.Increment(ref _activeRunSeq);
            _isTaskRunning = false;
            StopWalkthroughInternal();
            if (_voice.IsRecording) _voice.StopRecording();
            _voice.StopSpeaking();
            _waitingReplyTcs?.TrySetCanceled();
            _inlineConfirmTcs?.TrySetResult(false);
            _labels.ClearTransient();
            ActionActuator.ReleaseAllModifiers();
            LogInterrupt($"HOOK:{evt.Reason}", evt.Detail, evt.LatencyMs);
            if (_hud.IsVisible && Volatile.Read(ref _resumePrompt) is null)
                PublishStatus(new(HudState.Interrupted, $"Stopped ({evt.LatencyMs} ms)", evt.Detail));
        };
    }

    private Action<HudStatusUpdate> MakeRunStatusPublisher(long runSeq, CancellationToken ct) =>
        update =>
        {
            if (_disposed || ct.IsCancellationRequested || Volatile.Read(ref _activeRunSeq) != runSeq)
                return;
            PublishStatus(update);
        };

    private bool IsRunActive(long runSeq, CancellationToken ct) =>
        !_disposed && !ct.IsCancellationRequested && Volatile.Read(ref _activeRunSeq) == runSeq;

    private void StopWalkthroughInternal()
    {
        _walkthrough.Stop();
        _hooks.WatchClicksForGuide = false;
        _hud?.SetMarksVisible(false);
    }

    private string FormatActiveWalkthroughSummary()
    {
        if (!_walkthrough.IsActive || _walkthrough.CurrentStep is not { } step) return "";
        int num = Math.Max(1, _walkthrough.CurrentIndex + 1);
        int total = Math.Max(1, _walkthrough.TotalSteps);
        return $"ACTIVE WALKTHROUGH: Step {num}/{total} — \"{step.Text ?? "Click the highlighted control."}\" (target [{step.TargetRef ?? "?"}])";
    }

    private bool TryHandleInstantWalkthroughCommand(string raw)
    {
        string low = raw.Trim().ToLowerInvariant().TrimEnd('.', '!', '?');
        if (low is "stop" or "stop guiding" or "cancel" or "exit" or "quit" or "done")
        {
            StopActive(InterruptReason.StopButton, "Walkthrough stopped by user.");
            return true;
        }
        if (low is "next" or "skip" or "advance" or "next step" or "continue")
        {
            _walkthrough.NextStep();
            return true;
        }
        if (low is "back" or "prev" or "previous" or "go back")
        {
            _walkthrough.PreviousStep();
            return true;
        }
        return false;
    }

    internal static bool TryExtractOnScreenLabelRequest(string prompt, out string? labelText) =>
        ComputerUseAgent.TryExtractOnScreenLabelRequest(prompt, out labelText);

    private void PublishStatus(HudStatusUpdate update)
    {
        _hud.UpdateStatus(update);
        if (update.State != HudState.Acting)
            _overlay.HideAiCursor();
    }

    private void CaptureEphemeralFocusBeforeInput(nint prevFg)
    {
        // Clicking into the command box to type must immediately yield an active mic session.
        if (_voice.IsRecording)
            _voice.StopRecording();
        if (prevFg != 0 && ElementRefTable.IsWindowAlive(prevFg))
        {
            string proc = UiaGroundingEngine.GetProcessName(prevFg);
            if (!string.IsNullOrEmpty(proc) && !proc.Equals("Nothing", StringComparison.OrdinalIgnoreCase))
            {
                _ephemeralFocusBeforeInput = prevFg;
                return;
            }
        }
        _ephemeralFocusBeforeInput = 0;
    }

    private void RestoreEphemeralFocus()
    {
        nint prev = Interlocked.Exchange(ref _ephemeralFocusBeforeInput, 0);
        if (prev == 0 || !ElementRefTable.IsWindowAlive(prev)) return;
        nint curFg = UiaGroundingEngine.ForegroundWindowHandle();
        string curProc = curFg != 0 ? UiaGroundingEngine.GetProcessName(curFg) : "";
        // Only hand focus back if the capsule/Nothing itself currently holds focus — never steal focus from another app.
        if (curFg == 0 || curProc.Equals("Nothing", StringComparison.OrdinalIgnoreCase))
            ActionActuator.FocusOwnerWindow(prev);
    }

    internal static nint ResolveLiveExternalHwnd(
        nint ephemeralBeforeInput,
        Func<nint> getForeground,
        Func<nint, bool> isAlive,
        Func<nint, string> getProcessName,
        Func<nint> findTopExternal)
    {
        static bool IsUsableExternal(nint hwnd, Func<nint, bool> alive, Func<nint, string> procName)
        {
            if (hwnd == 0 || !alive(hwnd)) return false;
            string p = procName(hwnd);
            return !string.IsNullOrEmpty(p) && !p.Equals("Nothing", StringComparison.OrdinalIgnoreCase);
        }

        nint fg = getForeground();
        if (IsUsableExternal(fg, isAlive, getProcessName))
            return fg;
        if (IsUsableExternal(ephemeralBeforeInput, isAlive, getProcessName))
            return ephemeralBeforeInput;
        return findTopExternal();
    }

    private nint ResolveLiveExternalHwnd(bool consumeEphemeral = false)
    {
        nint ephemeral = consumeEphemeral
            ? Interlocked.Exchange(ref _ephemeralFocusBeforeInput, 0)
            : Volatile.Read(ref _ephemeralFocusBeforeInput);
        return ResolveLiveExternalHwnd(
            ephemeral,
            UiaGroundingEngine.ForegroundWindowHandle,
            ElementRefTable.IsWindowAlive,
            UiaGroundingEngine.GetProcessName,
            OsFastPath.FindTopExternalWindow);
    }

    private CursorTargetContext? _lastCursorTarget;
    private Task<SemanticSnapshot>? _speculativeGroundTask;
    private nint _speculativeGroundHwnd;

    private void StartSpeculativeGrounding(nint hwnd)
    {
        if (hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd)) return;
        string proc = UiaGroundingEngine.GetProcessName(hwnd);
        if (proc.Equals("Nothing", StringComparison.OrdinalIgnoreCase)) return;
        _speculativeGroundHwnd = hwnd;
        _speculativeGroundTask = Task.Run(async () =>
        {
            try
            {
                _lastCursorTarget = _uia.CaptureCursorTarget(hwnd, _ocr.Capture, allowCrop: true);
                bool sparseApp = _skills.GetAppProfile(proc)?.IsConsistentlySparse == true;
                return await _agent.GroundAsync(hwnd, _settings, forceOcr: sparseApp, resetRefs: true, includeCursorTarget: false, cancellation: CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                return _uia.CaptureSnapshot(hwnd, resetRefs: true);
            }
        });
    }

    public void ToggleHud()
    {
        if (_disposed) return;
        if (_hud.IsVisible)
        {
            StopActive(InterruptReason.GlobalHotkey, "HUD toggled off.");
            RestoreEphemeralFocus();
            _hud.Hide();
            return;
        }
        _ephemeralFocusBeforeInput = 0;
        nint liveHwnd = ResolveLiveExternalHwnd();
        if (liveHwnd != 0) StartSpeculativeGrounding(liveHwnd);
        Forms.Screen screen = liveHwnd != 0 && ElementRefTable.IsWindowAlive(liveHwnd)
            ? Forms.Screen.FromHandle(liveHwnd) : Desktop.ActiveScreen();
        _hud.ShowPassiveNearTop(screen);
        PreWarmComputerUseModel();
        PublishStatus(new(HudState.Ready, "Ready", GroundingBadge: _ocr.IsAvailable ? "UIA3+OCR" : "UIA3"));
    }

    private void PreWarmComputerUseModel()
    {
        if (_disposed || _isTaskRunning || !_settings.IsLocalMode) return;
        try
        {
            var (cuModel, _) = ResolveComputerUseModels("");
            if (cuModel is { IsRemote: false, IsAvailable: true })
                _ = Task.Run(() => _engine.WarmAsync(cuModel, _getCpuOnly(), _ => { }, CancellationToken.None));
        }
        catch { }
    }

    public void ToggleLiveCall()
    {
        if (_disposed) return;
        if (_liveCall.IsActive)
        {
            _liveStream.Stop();
            _liveCall.Stop(playChime: true);
            return;
        }
        StopActive(InterruptReason.GlobalHotkey, "Starting Live Call.");
        nint liveHwnd = ResolveLiveExternalHwnd();
        if (liveHwnd != 0)
        {
            StartSpeculativeGrounding(liveHwnd);
            _liveStream.Start(liveHwnd, fps: 3);
        }
        Forms.Screen screen = liveHwnd != 0 && ElementRefTable.IsWindowAlive(liveHwnd)
            ? Forms.Screen.FromHandle(liveHwnd) : Desktop.ActiveScreen();
        _hud.ShowPassiveNearTop(screen);
        _liveCall.Start();
        if (!_liveCall.IsActive)
        {
            _liveStream.Stop();
            return;
        }
        // Zero-token TCP/TLS keep-alive warm-up so Turn 1 to cloud models skips cold handshake latency.
        (ModelSlot? callModel, _) = ResolveComputerUseModels("");
        if (callModel is { IsRemote: true })
            _ = _engine.WarmRemoteConnectionAsync(callModel);
    }

    public void OpenReplayWindow()
    {
        var last = _lastRun;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var win = new ActionReplayWindow(Application.Current?.MainWindow, last?.Goal ?? "", last?.Trace ?? []);
            win.Show();
        });
    }

    private void LaunchSiteRespectingCdp(string url)
    {
        if (_settings.AutoChromeCdp)
        {
            string[] candidates =
            [
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe"),
            ];
            string? chrome = candidates.FirstOrDefault(File.Exists);
            if (chrome is not null)
            {
                string prof = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nothing", "chrome-cdp-profile");
                Directory.CreateDirectory(prof);
                Process.Start(new ProcessStartInfo(chrome)
                {
                    Arguments = $"--remote-debugging-port=9222 --user-data-dir=\"{prof}\" --no-first-run --no-default-browser-check \"{url}\"",
                    UseShellExecute = false,
                });
                return;
            }
        }
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private void OnUserInteractionDuringLiveCall(UserInteractionEvent evt)
    {
        if (!_liveCall.IsActive || _isTaskRunning || evt.RootHwnd == 0) return;
        string proc = UiaGroundingEngine.GetProcessName(evt.RootHwnd);
        if (string.IsNullOrEmpty(proc) || proc.Equals("Nothing", StringComparison.OrdinalIgnoreCase)) return;
        if (string.IsNullOrWhiteSpace(evt.Name)) return;
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastUserClickObserveTick) < 180) return;
        Interlocked.Exchange(ref _lastUserClickObserveTick, now);

        nint root = evt.RootHwnd;
        string beforeTitle = UiaGroundingEngine.GetWindowTitle(root);
        string clickedName = evt.Name.Trim();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(260).ConfigureAwait(false);
                if (!_liveCall.IsActive) return;
                nint afterHwnd = UiaGroundingEngine.ForegroundWindowHandle();
                if (afterHwnd == 0 || !ElementRefTable.IsWindowAlive(afterHwnd)) afterHwnd = root;
                string afterProc = UiaGroundingEngine.GetProcessName(afterHwnd);
                if (afterProc.Equals("Nothing", StringComparison.OrdinalIgnoreCase)) afterHwnd = root;
                string afterTitle = UiaGroundingEngine.GetWindowTitle(afterHwnd);
                SemanticSnapshot? afterSnap = null;
                try { afterSnap = _uia.CaptureSnapshot(afterHwnd, resetRefs: false, maxNodes: 32); } catch { }
                _liveMemory.RecordTransition(
                    proc, beforeTitle, null, $"click \"{clickedName}\"", clickedName,
                    succeeded: true, afterTitle, null, afterSnap?.Elements, byUser: true);
            }
            catch { }
        });
    }

    private bool GuideOnly(string prompt) =>
        _settings.GuidedOnly || ReflexRouter.IsGuideOnlyNoClickGoal(prompt);

    private async Task<string> ExecuteActionTurnForCallAsync(string prompt, SpeculativeExecutionResult? specResult, CancellationToken ct)
    {
        if (GuideOnly(prompt))
        {
            var (guideModel, _) = ResolveComputerUseModels(prompt);
            if (guideModel is null) return "Load a model to start guidance.";
            nint target = ResolveLiveExternalHwnd(consumeEphemeral: false);
            if (target == 0) return "Show the window to guide.";
            var steps = await _agent.BuildGuidePlanAsync(guideModel, _getCpuOnly(), _getQwenReasoning(),
                target, prompt, _settings, PublishStatus, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (steps.Length == 0) return "No visible guide target found.";
            _walkthrough.Start(steps, target);
            return steps[0].Text ?? "Follow the highlighted steps.";
        }
        // 0. Real-time Skydive camera/game modes (Rock-Paper-Scissors vs AI, 2-player Referee, Watch Camera/Screen)
        if (_realtime.TryHandleCommand(prompt))
            return "Updated live game.";
        if (RpsEngine.TryParseStartCommand(prompt, out RealtimeGameSpec? liveGameSpec) && liveGameSpec is not null)
        {
            nint gameHwnd = ResolveLiveExternalHwnd(consumeEphemeral: false);
            await _realtime.StartAsync(liveGameSpec, gameHwnd).ConfigureAwait(false);
            return liveGameSpec.Mode switch
            {
                RealtimeMode.RpsReferee => $"Refereeing Rock-Paper-Scissors for {liveGameSpec.PlayerAName} and {liveGameSpec.PlayerBName}.",
                RealtimeMode.RpsVsAi => "Starting live Rock-Paper-Scissors — show your hand on camera!",
                _ => $"Started live watch: {liveGameSpec.Title}.",
            };
        }

        // 1. Instant 0-token side-by-side window tiling ("tile Chrome and Notepad side by side")
        if (SpeechTextFormatter.TryParseWindowTilePair(prompt, out string leftApp, out string rightApp))
        {
            ToolExecutionResult r1 = _os.SnapWindow("left", leftApp);
            ToolExecutionResult r2 = _os.SnapWindow("right", rightApp);
            if (r1.Succeeded || r2.Succeeded)
            {
                string ack = r1.Succeeded && r2.Succeeded
                    ? $"Tiled {leftApp} on the left and {rightApp} on the right."
                    : r1.Succeeded ? r1.Message : r2.Message;
                _recordToHistory?.Invoke($"[Live Call] {prompt}", ack, [], null);
                return ack;
            }
        }

        // 2. Instant 0-token single window snap/minimize/maximize (< 40 ms!)
        if (SpeechTextFormatter.TryParseWindowCommand(prompt, out string snapPos, out string? snapApp, out string snapAck))
        {
            ToolExecutionResult sr = _os.SnapWindow(snapPos, snapApp);
            if (sr.Succeeded)
            {
                _recordToHistory?.Invoke($"[Live Call] {prompt}", snapAck, [], null);
                return snapAck;
            }
        }

        // 0. Zero-LLM instant removal of all on-screen labels/marks
        if (LabelOverlayManager.IsClearAllLabelsCommand(prompt))
        {
            ClearAllMarks();
            return "Cleared all labels.";
        }

        // 2b. Zero-LLM local instant commands (tabs, windows, sites, zoom, scroll, keys, type, cursor move/click)
        nint fastHwnd = specResult is { Succeeded: true, Hwnd: not 0 } ? specResult.Hwnd : ResolveLiveExternalHwnd(consumeEphemeral: false);
        string fastProc = fastHwnd != 0 && ElementRefTable.IsWindowAlive(fastHwnd) ? UiaGroundingEngine.GetProcessName(fastHwnd) : "";
        _labels.ClearStaleTaskLabels(prompt, fastHwnd, fastProc);
        if (_settings.Posture == ExecutionPosture.Drive && _settings.EffectiveSecurityLevel != SecurityLevel.Asking)
        {
            try
            {
                var (iOk, iRes, _) = await InstantCommandEngine.TryExecuteAsync(prompt, fastHwnd, _uia, _actuator, ct, ClearAllMarks).ConfigureAwait(false);
                if (iOk && iRes is not null)
                {
                    _lastRun = iRes;
                    return iRes.Summary;
                }
            }
            finally
            {
                if (!_isTaskRunning) _overlay.HideAiCursor();
            }
        }

        // 3. Pure open/switch goal already completed while user was speaking -> instant 0-token response!
        if (specResult is { Succeeded: true } &&
            (ComputerUseAgent.IsPureAppOpenGoal(prompt, out _) || IsPureSiteOpenPrompt(prompt)))
        {
            string instantMsg = $"{specResult.Intent.DisplayTarget} is open.";
            _recordToHistory?.Invoke($"[Live Call] {prompt}", instantMsg,
                [new(1, new(specResult.Intent.Kind == "app" ? "app" : "web", Op: "open", Target: specResult.Intent.Target), true, specResult.Message, true, DateTimeOffset.UtcNow, specResult.ElapsedMs)],
                null);
            return instantMsg;
        }

        // 3b. Pure site open (e.g. "stop this game and open excalidraw") -> instant 0-token launch (<100 ms)!
        if (IsPureSiteOpenPrompt(prompt) && SpeculativeStepPlanner.TryExtractSafeFirstStep(prompt) is { Kind: "url" } directSite)
        {
            try
            {
                LaunchSiteRespectingCdp(directSite.Target);
                string instantMsg = $"Opened {directSite.DisplayTarget}.";
                _recordToHistory?.Invoke($"[Live Call] {prompt}", instantMsg,
                    [new(1, new("web", Op: "go", Target: directSite.Target), true, instantMsg, true, DateTimeOffset.UtcNow)],
                    null);
                return instantMsg;
            }
            catch { }
        }

        (ModelSlot? model, ModelSlot? vocaelaGrounder) = ResolveComputerUseModels(prompt);
        if (model is null) return "No model is ready yet. Check your models in settings.";
        ModelSlot? escalationModel = ResolveEscalationModel(model);
        nint liveHwnd = specResult is { Succeeded: true, Hwnd: not 0 } ? specResult.Hwnd : ResolveLiveExternalHwnd(consumeEphemeral: false);
        if (liveHwnd != 0) _liveStream.UpdateTarget(liveHwnd);
        string pillTitle = SpeechTextFormatter.CompactTaskLabel(prompt, "Working");
        AgentRunResult result;
        long myRunId = Interlocked.Increment(ref _cuTaskRunId);
        _isTaskRunning = true;
        SystemCursorManager.Pin("task");
        try
        {
            result = await _agent.RunActLoopAsync(
                model, _getCpuOnly(), _getQwenReasoning(),
                liveHwnd, prompt, _settings,
                status =>
                {
                    if (!ct.IsCancellationRequested && _liveCall.IsActive && Volatile.Read(ref _cuTaskRunId) == myRunId)
                        _liveCall.ReportTaskProgress(pillTitle, status.Detail ?? status.Headline);
                },
                (req, actCt) => WaitForApprovalForLiveCallAsync(req, actCt),
                item =>
                {
                    if (!ct.IsCancellationRequested && Volatile.Read(ref _cuTaskRunId) == myRunId)
                    {
                        _overlay.AddOrReplace(item);
                        _hud.SetMarksVisible(true);
                    }
                },
                ct,
                vocaelaGrounder,
                escalationModel: escalationModel,
                prewarmedSnapshot: specResult?.PrewarmedSnapshot,
                preExecutedContext: specResult is { Succeeded: true } ? specResult.ToAgentContext() : null).ConfigureAwait(false);
        }
        finally
        {
            if (Volatile.Read(ref _cuTaskRunId) == myRunId)
                _isTaskRunning = false;
            SystemCursorManager.Unpin("task");
        }
        _lastRun = result;
        _recordToHistory?.Invoke($"[Live Call] {prompt}", result.Summary, result.Trace, null);
        return result.Summary;
    }

    private async Task<bool> WaitForApprovalForLiveCallAsync(ApprovalRequest req, CancellationToken ct)
    {
        var voiceTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _inlineConfirmTcs = voiceTcs;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Task.Run(async () =>
        {
            try { await _liveCall.SpeakBriefAsync($"Should I {req.Title.ToLowerInvariant()}? Say yes or no.", linked.Token).ConfigureAwait(false); }
            catch { }
        }, linked.Token);
        Task<bool> clickTask = _hud.RequestApprovalAsync(req, linked.Token);
        try
        {
            Task<bool> first = await Task.WhenAny(clickTask, voiceTcs.Task).ConfigureAwait(false);
            linked.Cancel();
            return await first.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (ReferenceEquals(_inlineConfirmTcs, voiceTcs))
                _inlineConfirmTcs = null;
        }
    }

    private static bool IsPureSiteOpenPrompt(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        string p = prompt.Trim().ToLowerInvariant().TrimEnd('.', '!', '?');
        foreach (string lead in new[] { "so ", "bro ", "okay ", "ok ", "never mind ", "nevermind ", "actually ", "now ", "just ", "please ", "can you ", "could you ", "you need to ", "hey nothing ", "nothing " })
            while (p.StartsWith(lead, StringComparison.Ordinal)) p = p[lead.Length..].TrimStart(',', ' ');
        string? rest = null;
        foreach (string verb in new[] { "go to ", "open ", "visit ", "launch ", "navigate to " })
            if (p.StartsWith(verb, StringComparison.Ordinal)) { rest = p[verb.Length..].Trim(); break; }
        if (string.IsNullOrEmpty(rest)) return false;
        if (rest.StartsWith("the ", StringComparison.Ordinal)) rest = rest[4..].Trim();
        // Pure site open ONLY if nothing follows the site name itself (exact 1-2 word known target!)
        return rest is "youtube" or "gmail" or "github" or "google" or "google slides" or "google docs" or
               "google sheets" or "google drive" or "google calendar" or "chatgpt" or "reddit" or
               "wikipedia" or "instagram" or "linkedin" or "netflix" or "amazon" or "figma" or "canva" or
               "excalidraw" or "excali draw" or "xcali draw" or "xcalidraw" or "draw.io" or "drawio" or
               "notion" or "miro" or "2048";
    }

    public ExecutionPosture CurrentPosture => _settings.Posture;
    public ComputerUseSettings CurrentSettings => _settings;

    /// <summary>
    /// Unbypassable local human-only confirmation gate for external Computer Use MCP clients.
    /// Ignores FullAccess, forbids scoped approvals ("Allow for this app"), and disables voice/Tab auto-approve.
    /// Only a real human click on the HUD Allow Once button approves the action.
    /// </summary>
    public async Task<bool> RequestHumanOnlyApprovalAsync(ApprovalRequest req, CancellationToken cancellation)
    {
        var enforced = req with { CanScopeApprove = false, Tier2Flagged = true };
        if (!_hud.IsVisible)
            _hud.Dispatcher.Invoke(() => _hud.ShowPassiveNearTop(Desktop.ActiveScreen()));
        ApprovalDecision decision = await _hud.RequestScopedApprovalAsync(enforced, cancellation).ConfigureAwait(false);
        return decision == ApprovalDecision.AllowOnce;
    }

    public ComputerUseMcpServer CreateMcpServer() => new(
        listApps: _ => Task.FromResult(_os.ListWindows().ExtractedData ?? "No visible windows."),
        getAppState: async (appQuery, maxChars, ct) =>
        {
            nint hwnd = !string.IsNullOrWhiteSpace(appQuery)
                ? OsFastPath.FindWindow(appQuery)
                : ResolveLiveExternalHwnd(consumeEphemeral: false);
            if (hwnd == 0) return "No matching window found.";
            SemanticSnapshot snap = await _agent.GroundAsync(hwnd, _settings, resetRefs: true, cancellation: ct, maxBudgetChars: maxChars).ConfigureAwait(false);
            return snap.FormattedSkeleton;
        },
        captureScreen: (appQuery, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            nint hwnd = !string.IsNullOrWhiteSpace(appQuery)
                ? OsFastPath.FindWindow(appQuery)
                : ResolveLiveExternalHwnd(consumeEphemeral: false);
            if (hwnd == 0) return Task.FromResult<(byte[]?, string?, bool)>((null, "No matching window found.", false));
            CapturedFrame? frame = _capture.CaptureWindow(hwnd, clientAreaOnly: false);
            if (_capture.LastCaptureTargetCoveredBySensitiveWindow)
                return Task.FromResult<(byte[]?, string?, bool)>((null, "Capture paused: sensitive window covers the target window.", true));
            if (frame is null)
                return Task.FromResult<(byte[]?, string?, bool)>((null, "Capture failed.", false));
            byte[] png = frame.CropToPng(null, 1280, out _, padding: 0);
            string note = _capture.LastBlackoutRectCount > 0
                ? $"Captured ({_capture.LastBlackoutRectCount} sensitive window region(s) blacked out)."
                : $"Captured via {frame.Backend} (blackout filter {(_capture.BlackoutSensitiveWindows ? "ON" : "OFF")}).";
            return Task.FromResult<(byte[]?, string?, bool)>((png, note, false));
        },
        annotate: (kind, refId, text, color, _) =>
        {
            if (string.Equals(kind, "clear", StringComparison.OrdinalIgnoreCase))
            {
                _overlay.ClearAll();
                return Task.FromResult(new ToolExecutionResult(true, "Cleared annotations.", StateMayHaveChanged: false));
            }
            SemanticElement? el = !string.IsNullOrWhiteSpace(refId) ? _refs.Get(refId) : null;
            if (el is null && !string.IsNullOrWhiteSpace(text))
            {
                _labels.Say(text, anchor: "top_right", style: "card", ttlSec: 8, targetHwnd: ResolveLiveExternalHwnd(consumeEphemeral: false));
                return Task.FromResult(new ToolExecutionResult(true, "Displayed annotation label.", StateMayHaveChanged: false));
            }
            if (el is null || el.Bounds.IsEmpty)
                return Task.FromResult(new ToolExecutionResult(false, $"Unknown or empty element ref '{refId}'.", StateMayHaveChanged: false));
            AnnotationKind ak = kind.ToLowerInvariant() switch
            {
                "highlight_circle" or "circle" => AnnotationKind.HighlightCircle,
                "point_at" or "point" => AnnotationKind.PointAt,
                "note" => AnnotationKind.Note,
                _ => AnnotationKind.HighlightRect,
            };
            _overlay.AddOrReplace(new AnnotationItem($"mcp_{Guid.NewGuid():N}"[..10], ak, el.Bounds, text ?? el.Name, el.RefId,
                AccentColor: color ?? "#3B9EFF", AnchorHwnd: el.Hwnd, AutoFadeMs: 8000));
            _hud.SetMarksVisible(true);
            return Task.FromResult(new ToolExecutionResult(true, $"Annotated [{el.RefId}] ({ak}).", StateMayHaveChanged: false));
        },
        clickRef: (refId, button, dbl, ct) => _actuator.ClickAsync(refId, null, null, button, dbl, forceHardware: false, ct),
        typeText: (refId, text, clearFirst, pressEnter, ct) => _actuator.TypeAsync(refId, text, clearFirst, pressEnter, forceHardware: false, ct),
        pressKey: async (keys, ct) =>
        {
            bool ok = await _actuator.SendHotkeyAsync(keys, ct).ConfigureAwait(false);
            return new ToolExecutionResult(ok, ok ? $"Sent key: {keys}" : $"Invalid or blocked key: {keys}", StateMayHaveChanged: ok);
        },
        scroll: (refId, dir, amount, ct) => _actuator.ScrollAsync(refId, dir, amount, ct),
        undoLast: _ =>
        {
            bool ok = _undoStack.UndoLastRun(out string summary);
            return Task.FromResult(new ToolExecutionResult(ok, summary, StateMayHaveChanged: ok));
        },
        requestHumanConfirm: RequestHumanOnlyApprovalAsync,
        getPosture: () => _settings.Posture,
        classifyToolRisk: (toolName, args, summary) =>
        {
            if (toolName == "undo_last")
                return new RiskAssessment(RiskTier.ConfirmRequired, "mcp_undo", "Undoing the last Computer Use run.", summary);
            if (toolName == "type_text")
                return new RiskAssessment(RiskTier.ConfirmRequired, "mcp_type", "External MCP client requested typing text.", summary);

            nint activeHwnd = ResolveLiveExternalHwnd(consumeEphemeral: false);
            SemanticElement? el = null;
            if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("ref", out JsonElement refEl) &&
                refEl.ValueKind == JsonValueKind.String && refEl.GetString() is { Length: > 0 } rid)
            {
                el = _refs.Get(rid);
                if (el is not null && el.Hwnd != 0) activeHwnd = el.Hwnd;
            }
            string title = activeHwnd != 0 ? UiaGroundingEngine.GetWindowTitle(activeHwnd) : "";
            string proc = activeHwnd != 0 ? UiaGroundingEngine.GetProcessName(activeHwnd) : "";
            SemanticSnapshot snap = new(title, proc, activeHwnd, ScreenRect.Empty, 1, DateTimeOffset.UtcNow,
                el is not null ? [el] : [], false, false, false, null, "", el is not null ? 1 : 0, 0, 0, []);

            if (toolName == "press_key")
            {
                string keys = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("keys", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String
                    ? kEl.GetString() ?? "" : "";
                return _safety.EvaluateTier1(new ComputerUseAction("keys", Keys: keys), snap, el, "MCP external request");
            }
            if (toolName == "click_ref")
            {
                if (el is null)
                    return new RiskAssessment(RiskTier.ConfirmRequired, "mcp_unknown_ref", "Element ref not in current snapshot.", summary);
                return _safety.EvaluateTier1(new ComputerUseAction("interact", Ref: el.RefId, Op: "click"), snap, el, "MCP external request");
            }
            if (toolName == "scroll")
                return _safety.EvaluateTier1(new ComputerUseAction("interact", Ref: el?.RefId, Op: "scroll"), snap, el, "MCP external request");
            return RiskAssessment.Safe(summary);
        });

    public void UpdateSettings(ComputerUseSettings updated)
    {
        _settings = updated;
        _capture.BlackoutSensitiveWindows = updated.BlackoutSensitiveWindows;
        _actuator.Speed = updated.MouseSpeed;
        _actuator.Posture = updated.Posture;
        _actuator.BackgroundMode = updated.BackgroundMode;
        _voice.PreferredDeviceName = updated.AudioDeviceName;
        _labels.DefaultAnchor = updated.EffectivePreferredLabelAnchor;
        _labels.ApplyCaptureExclusion(updated.HideCapsuleFromCapture);
        _hud.ApplySettings(updated);
    }

    private ModelSlot? ResolveVisionQaModel()
    {
        if (_settings.VisionQaModelSlot is >= 0 and int slot && _getAllModels is not null)
        {
            ModelSlot? pinned = _getAllModels().FirstOrDefault(m => m.Slot == slot && m.IsAvailable);
            if (pinned is not null) return pinned;
        }
        return _getVisionModel?.Invoke();
    }

    private (string Label, string? ComboId, string? ModelKey, bool IsActive)[] BuildHudModelChoices()
    {
        ModelSlot[] all = _getAllModels?.Invoke() ?? [];
        ModelSlot? smart = SelectBestLocalModel(all, _getModel(), ComputeDefaultLocalBudgetBytes(_engine.DetectHardwareProfile()), preferFast: false);
        ModelSlot? fast = SelectBestLocalModel(all, _getModel(), ComputeDefaultLocalBudgetBytes(_engine.DetectHardwareProfile()), preferFast: true);
        bool hasVocaela = all.Any(m => m.IsAvailable && !m.IsRemote && VocaelaAdapter.IsVocaelaModel(m));
        string cloudLabel = _engine.ChatGptAuth.Current is { IsSignedIn: true } acct
            ? $"Cloud ({(string.IsNullOrWhiteSpace(_settings.CloudModel) ? acct.SelectedModel : _settings.CloudModel)})"
            : "Cloud (ChatGPT)";
        string smartLabel = $"Local · Smart ({smart?.DisplayName ?? "On-device"})";
        string fastLabel = $"Local · Fast ({fast?.DisplayName ?? "On-device"}{(hasVocaela ? " + Vocaela" : "")})";
        return
        [
            (cloudLabel, null, ComputerUseSettings.CloudMode, !_settings.IsLocalMode),
            (smartLabel, null, "local:smart", _settings.IsLocalMode && !_settings.IsLocalFastProfile),
            (fastLabel, null, "local:fast", _settings.IsLocalMode && _settings.IsLocalFastProfile),
        ];
    }

    private ModelSlot? ResolveEscalationModel(ModelSlot? tier1) => null;

    internal static ModelSlot? SelectBestLocalModel(ModelSlot[] all, ModelSlot? chatFallback = null, long? maxBudgetBytes = null, bool preferFast = false)
    {
        ModelSlot[] local = all.Where(m => m.IsAvailable && !m.IsRemote && !m.UsesInferSsd && !VocaelaAdapter.IsVocaelaModel(m)).ToArray();
        if (local.Length == 0)
            return chatFallback is { IsRemote: false, IsAvailable: true } ? chatFallback : null;

        long budget = maxBudgetBytes ?? ComputeDefaultLocalBudgetBytes();
        ModelSlot[] fits = local.Where(m =>
        {
            long bytes = EstimateFootprintBytes(m);
            return bytes == 0 || bytes <= budget;
        }).ToArray();
        ModelSlot[] pool = fits.Length > 0 ? fits : local;

        if (preferFast)
        {
            // Empirically ranked for speed + accuracy on GTX 1650 (4 GB VRAM):
            // Qwen3.8-4B (4/8, 2.86s warm, 26.7 t/s, fits 100% on GTX 1650) -> MiniCPM5-2B (3/8, 1.34s, 53.9 t/s) -> Qwen3.8-2B (3/8, 3.01s).
            return pool.FirstOrDefault(m => m.Name.Contains("Qwen3.8-4B", StringComparison.OrdinalIgnoreCase) || m.File.Contains("Qwen3.8-4B", StringComparison.OrdinalIgnoreCase))
                ?? pool.FirstOrDefault(m => m.Name.Contains("MiniCPM5-2B", StringComparison.OrdinalIgnoreCase) || m.File.Contains("MiniCPM5-2B", StringComparison.OrdinalIgnoreCase))
                ?? pool.FirstOrDefault(m => m.Name.Contains("Qwen3.8-2B", StringComparison.OrdinalIgnoreCase) || m.File.Contains("Qwen3.8-2B", StringComparison.OrdinalIgnoreCase))
                ?? pool.FirstOrDefault(m => m.Vision && (m.Name.Contains("Qwen3.5-4B", StringComparison.OrdinalIgnoreCase) || m.File.Contains("Qwen3.5-4B", StringComparison.OrdinalIgnoreCase)))
                ?? pool.OrderBy(EstimateFootprintBytes).FirstOrDefault()
                ?? local.FirstOrDefault()
                ?? (chatFallback is { IsRemote: false, IsAvailable: true } ? chatFallback : null);
        }

        // Smart mode empirically ranked for Computer Use accuracy + vision + warm latency on Windows laptops:
        // Qwen3.5-4B (vision, 6/8 CU benchmark) -> Qwen3.8-4B (4/8 fallback) -> Qwen3.8-2B (3/8) -> other vision -> Mage-VL.
        return pool.FirstOrDefault(m => m.Vision && (m.Name.Contains("Qwen3.5-4B", StringComparison.OrdinalIgnoreCase) || m.File.Contains("Qwen3.5-4B", StringComparison.OrdinalIgnoreCase)))
            ?? pool.FirstOrDefault(m => m.Name.Contains("Qwen3.8-4B", StringComparison.OrdinalIgnoreCase) || m.File.Contains("Qwen3.8-4B", StringComparison.OrdinalIgnoreCase))
            ?? pool.FirstOrDefault(m => m.Name.Contains("Qwen3.8-2B", StringComparison.OrdinalIgnoreCase) || m.File.Contains("Qwen3.8-2B", StringComparison.OrdinalIgnoreCase))
            ?? pool.Where(m => m.Vision && !MageVlAdapter.IsMageVlModel(m)).OrderByDescending(EstimateFootprintBytes).FirstOrDefault()
            ?? pool.FirstOrDefault(MageVlAdapter.IsMageVlModel)
            ?? pool.OrderByDescending(EstimateFootprintBytes).FirstOrDefault()
            ?? local.FirstOrDefault()
            ?? (chatFallback is { IsRemote: false, IsAvailable: true } ? chatFallback : null);
    }

    internal static long ComputeDefaultLocalBudgetBytes(SystemHardwareInfo.HardwareProfile? hwOverride = null)
    {
        var hw = hwOverride ?? SystemHardwareInfo.Detect();
        long budget = hw.RecommendedLocalModelBudgetBytes;
        // On 12 GB+ RAM laptops, transient browser/app RAM dips should not silently downgrade Qwen3.5-4B (~3.42 GB)
        // to a blind 2B text-only model; llama.cpp Vulkan can spill safely across iGPU/shared RAM.
        if (hw.TotalRamBytes >= 12L * 1024 * 1024 * 1024)
            budget = Math.Max(budget, 4_200L * 1024 * 1024);
        return budget;
    }

    private (ModelSlot? Primary, ModelSlot? VocaelaGrounder) ResolveComputerUseModels(string prompt)
    {
        ModelSlot[] all = _getAllModels?.Invoke() ?? [];
        ModelSlot? chat = _getModel();
        long budget = ComputeDefaultLocalBudgetBytes(_engine.DetectHardwareProfile());
        return SelectComputerUseModels(_settings, all, chat, prompt, ResolveVisionQaModel(), budget);
    }

    internal static (ModelSlot? Primary, ModelSlot? VocaelaGrounder) SelectComputerUseModels(
        ComputerUseSettings settings,
        ModelSlot[] all,
        ModelSlot? chat,
        string prompt,
        ModelSlot? visionQaFallback = null,
        long? maxLocalBudgetBytes = null)
    {
        // Two clean user-facing modes:
        // - Cloud: Direct ChatGPT subscription model (with selected thinking level), or any vision-capable configured remote provider; falls back to best local model if offline/signed out.
        // - Local: Best on-device model sized dynamically for this PC's available memory/GPU (zero cloud calls).
        if (settings.IsLocalMode)
        {
            bool preferFast = settings.IsLocalFastProfile;
            ModelSlot? vocaelaSidecar = preferFast && settings.EnableVocaelaSidecar
                ? all.FirstOrDefault(m => m.IsAvailable && !m.IsRemote && VocaelaAdapter.IsVocaelaModel(m))
                : null;
            if (settings.PreferredModelSlot is >= 0 and int pinnedSlot)
            {
                ModelSlot? pinned = all.FirstOrDefault(m => m.Slot == pinnedSlot && m.IsAvailable && !m.IsRemote && !m.UsesInferSsd && !VocaelaAdapter.IsVocaelaModel(m));
                if (pinned is not null)
                    return (pinned, vocaelaSidecar);
            }
            ModelSlot? bestLocal = SelectBestLocalModel(all, chat, maxLocalBudgetBytes, preferFast);
            return (bestLocal, vocaelaSidecar);
        }

        ModelSlot? chatGptSlot = all.FirstOrDefault(m => m.IsAvailable && ProviderPresets.IsCloudSubscriptionSlot(m));
        if (chatGptSlot is not null && chatGptSlot.RemoteProvider is { } rp)
        {
            string chosenModel = !string.IsNullOrWhiteSpace(settings.CloudModel) ? settings.CloudModel.Trim() : rp.Model;
            ThinkingLevel chosenThink = settings.CloudThinkingLevel;
            ModelSlot tuned = chatGptSlot with
            {
                Name = chosenModel,
                RemoteProvider = rp with
                {
                    Model = chosenModel,
                    DefaultThinking = chosenThink,
                    SendReasoningSummary = chosenThink is not (ThinkingLevel.Off or ThinkingLevel.Instant),
                },
            };
            return (tuned, null);
        }

        ModelSlot? otherRemote = all.FirstOrDefault(m => m.IsAvailable && m.IsRemote && m.Vision)
            ?? all.FirstOrDefault(m => m.IsAvailable && m.IsRemote);
        if (otherRemote is not null)
            return (otherRemote, null);

        ModelSlot? localFallback = SelectBestLocalModel(all, chat);
        return (localFallback ?? chat, null);
    }

    internal static long EstimateFootprintBytes(ModelSlot m)
    {
        if (m.IsRemote) return long.MaxValue;
        long total = 0;
        try { if (File.Exists(m.File)) total += new FileInfo(m.File).Length; } catch { }
        try { if (m.Vision && !string.IsNullOrEmpty(m.Projector) && File.Exists(m.Projector)) total += new FileInfo(m.Projector).Length; } catch { }
        return total;
    }

    public Task HandleSubmitAsync(string prompt) => HandleSubmitInternalAsync(prompt, fromVoice: false);

    private async Task HandleSubmitInternalAsync(string prompt, bool fromVoice)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;
        if (!fromVoice && _voice.IsRecording)
            _voice.StopRecording();
        Interlocked.Exchange(ref _resumePrompt, null);
        // Allow explicit zero-LLM instant commands (including bilingual/Hinglish aliases) even before English-only gate.
        nint earlyHwnd = ResolveLiveExternalHwnd(consumeEphemeral: false);
        string earlyProc = earlyHwnd != 0 ? UiaGroundingEngine.GetProcessName(earlyHwnd) : "";
        bool isKnownInstant = InstantCommandEngine.TryParse(prompt, earlyProc, out _);
        if (_waitingReplyTcs is null && !isKnownInstant && SpeechTextFormatter.ShouldIgnoreNonEnglishOrGibberish(prompt))
            return;
        if (_waitingReplyTcs is { } replyTcs)
        {
            replyTcs.TrySetResult(prompt.Trim());
            return;
        }
        if (_walkthrough.IsActive && TryHandleInstantWalkthroughCommand(prompt))
            return;

        if (!GuideOnly(prompt) && _routines.FindByNameOrAlias(prompt) is { } matchedRoutine)
        {
            await RunRoutineAsync(matchedRoutine).ConfigureAwait(false);
            return;
        }

        // Real-time Skydive camera/game modes (active command OR start command)
        if (_realtime.TryHandleCommand(prompt))
            return;
        nint peekHwnd = ResolveLiveExternalHwnd(consumeEphemeral: false);
        if (!GuideOnly(prompt) && RpsEngine.TryParseStartCommand(prompt, out RealtimeGameSpec? gameSpec) && gameSpec is not null)
        {
            await _realtime.StartAsync(gameSpec, peekHwnd).ConfigureAwait(false);
            return;
        }

        // Zero-LLM instant removal of ALL on-screen labels, callouts, annotations & guide highlights!
        if (LabelOverlayManager.IsClearAllLabelsCommand(prompt))
        {
            ClearAllMarks();
            PublishStatus(new(HudState.Done, "Cleared all labels", "All on-screen labels and marks removed.", GroundingBadge: "LABEL"));
            return;
        }

        // Auto-remove stale labels from an earlier unrelated task before starting a new one!
        string peekProc = peekHwnd != 0 ? UiaGroundingEngine.GetProcessName(peekHwnd) : "";
        _labels.ClearStaleTaskLabels(prompt, peekHwnd, peekProc);

        // Tier 0 zero-LLM instant commands run immediately (<20 ms) BEFORE model resolution or grounding waits!
        // Respect Tutor (Read-Only) and Dry Run postures so instant commands never bypass the safety gate.
        if (!GuideOnly(prompt) &&
            _settings.Posture == ExecutionPosture.Drive &&
            _settings.EffectiveSecurityLevel != SecurityLevel.Asking &&
            InstantCommandEngine.TryParse(prompt, peekProc, out _))
        {
            SystemCursorManager.Pin("instant");
            try
            {
                var (fastOk, fastRes, fastBadge) = await InstantCommandEngine.TryExecuteAsync(prompt, peekHwnd, _uia, _actuator, CancellationToken.None, ClearAllMarks).ConfigureAwait(false);
                if (fastOk && fastRes is not null)
                {
                    _lastRun = fastRes;
                    PublishStatus(new(HudState.Done, fastRes.Summary, fastRes.Summary, GroundingBadge: fastBadge ?? "FAST"));
                    return;
                }
            }
            catch { }
            finally
            {
                SystemCursorManager.Unpin("instant");
            }
        }

        (ModelSlot? model, ModelSlot? vocaelaGrounder) = ResolveComputerUseModels(prompt);
        ModelSlot? escalationModel = model is not null ? ResolveEscalationModel(model) : null;
        if (model is null)
        {
            PublishStatus(new(HudState.Error, "No local model ready", "Load a model in Nothing first."));
            return;
        }

        nint liveHwnd = ResolveLiveExternalHwnd(consumeEphemeral: true);
        SemanticSnapshot? prewarmedSnap = null;
        CursorTargetContext? prewarmedCursor = _lastCursorTarget;
        _lastCursorTarget = null;
        Task<SemanticSnapshot>? warmTask = Interlocked.Exchange(ref _speculativeGroundTask, null);
        if (warmTask is not null && _speculativeGroundHwnd == liveHwnd)
        {
            try
            {
                if (warmTask.IsCompletedSuccessfully)
                    prewarmedSnap = warmTask.Result;
                else
                {
                    Task done = await Task.WhenAny(warmTask, Task.Delay(250)).ConfigureAwait(false);
                    if (ReferenceEquals(done, warmTask) && warmTask.IsCompletedSuccessfully)
                        prewarmedSnap = warmTask.Result;
                }
            }
            catch { }
        }
        CancellationTokenSource cts = BeginActiveRun(guardMouse: !GuideOnly(prompt), out long runSeq, preserveWalkthrough: true);
        Action<HudStatusUpdate> runStatus = MakeRunStatusPublisher(runSeq, cts.Token);
        _isTaskRunning = true;
        SystemCursorManager.Pin("task");
        bool shouldRearmVoice = false;
        try
        {
            AgentRunResult result = await Task.Run(() =>
                _agent.RunActLoopAsync(model, _getCpuOnly(), _getQwenReasoning(),
                    liveHwnd, prompt, _settings, runStatus,
                    (req, ct) =>
                    {
                        return WaitForApprovalAndRearmAsync(req, cts, true, ct);
                    },
                    item =>
                    {
                        if (!IsRunActive(runSeq, cts.Token)) return;
                        _overlay.AddOrReplace(item);
                        _hud.SetMarksVisible(true);
                    },
                    cts.Token,
                    vocaelaGrounder,
                    escalationModel: escalationModel,
                    prewarmedSnapshot: prewarmedSnap,
                    prewarmedCursorTarget: prewarmedCursor,
                    requestScopedApproval: (req, ct) =>
                    {
                        return WaitForScopedApprovalAndRearmAsync(req, cts, true, ct);
                    }), cts.Token);
            if (!IsRunActive(runSeq, cts.Token))
            {
                if (result.Interrupted)
                    _recordToHistory?.Invoke($"[Computer Use] {prompt}", result.Summary, result.Trace, null);
                return;
            }
            _lastRun = result;
            if (result.LabelPlaced) _hud.SetMarksVisible(true);

            bool hasAutonomousSteps = result.Trace.Any(t => t.Succeeded &&
                t.Action.Action is not ("say" or "checklist" or "callout" or "clear_label" or "guide" or "annotate" or "done" or "ask"));
            bool canSave = result.Succeeded && hasAutonomousSteps && CanSaveTrace(result);
            RoutineDefinition? candidate = canSave
                ? _routines.BuildFromTrace($"Routine: {prompt.Trim()}", result.Summary, result.TargetProcess, result.Trace, _refs)
                : null;

            // Preserve active interactive walkthroughs and reply-waiting on-screen labels without overwriting HUD!
            if (!result.WalkthroughActive && !result.KeepWaitingForReply)
            {
                runStatus(new(result.Interrupted ? HudState.Interrupted : result.Succeeded ? HudState.Done : HudState.Error,
                    result.Interrupted ? "Stopped" : result.Succeeded ? "Done" : "Stopped — review details",
                    result.Succeeded ? null : result.Summary));
                if (!result.LabelPlaced || !result.Succeeded)
                    _hud.ShowResult(result.Summary, canSaveRoutine: canSave, canUndo: _undoStack.CanUndo);
            }
            _recordToHistory?.Invoke($"[Computer Use] {prompt}", result.Summary, result.Trace, candidate);
            if (_settings.EnableVoiceReply && !result.Interrupted && !string.IsNullOrWhiteSpace(result.Summary))
                _ = _voice.SpeakAsync(result.Summary, CancellationToken.None);
            if (result.StopContinuousVoice && _settings.ContinuousVoice)
            {
                _settings = _settings with { ContinuousVoice = false };
                _hud.ApplySettings(_settings);
                _saveSettings(_settings);
            }
            shouldRearmVoice = fromVoice && result.Succeeded && !result.Interrupted && !result.StopContinuousVoice && !result.WalkthroughActive;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            ActionActuator.ReleaseAllModifiers();
            InterruptEvent? irq = _hooks.LastInterrupt;
            string detail = irq?.Detail ?? _lastManualStopDetail ?? "Stopped by user.";
            LogInterrupt(irq?.Reason.ToString() ?? "ManualCancel", detail, irq?.LatencyMs ?? 0);
            if (Volatile.Read(ref _activeRunSeq) == runSeq)
                PublishStatus(new(HudState.Interrupted, "Stopped", detail));
        }
        catch (OperationCanceledException)
        {
            ActionActuator.ReleaseAllModifiers();
            LogInterrupt("NonUserTimeout", "Internal request canceled without user interrupt token.", 0);
            if (Volatile.Read(ref _activeRunSeq) == runSeq)
                PublishStatus(new(HudState.Error, "Request timed out", "Not stopped by you — please retry."));
        }
        catch (Exception ex)
        {
            ActionActuator.ReleaseAllModifiers();
            if (Volatile.Read(ref _activeRunSeq) == runSeq)
                PublishStatus(new(HudState.Error, "Task failed", PrivacyRedactor.RedactForLog(ex.Message)));
        }
        finally
        {
            if (Volatile.Read(ref _activeRunSeq) == runSeq)
                _isTaskRunning = false;
            SystemCursorManager.Unpin("task");
            lock (_ctsLock)
            {
                if (ReferenceEquals(_activeCts, cts) && cts.IsCancellationRequested &&
                    _hooks.LastInterrupt?.Reason is InterruptReason.MouseTakeover or InterruptReason.ManualClick or InterruptReason.DoubleEscape)
                {
                    string progress = string.Join(" | ", _agent.LastTrace.TakeLast(5)
                        .Select(step => PrivacyRedactor.RedactForLog(step.Observation)));
                    _resumePrompt = $"Resume from the current desktop. Inspect first. Ask if the last effect is uncertain. " +
                        $"Never repeat a completed action. Goal: {prompt}. Recent observations: {progress}";
                    _isTaskRunning = false;
                    PublishStatus(new(HudState.PausedByUser, "Paused by you"));
                }
            }
            EndActiveRun(cts);
        }

        if (shouldRearmVoice && _settings.ContinuousVoice && _hud.IsVisible && !_disposed && !_voice.IsRecording)
        {
            await Task.Delay(350).ConfigureAwait(false);
            if (_settings.ContinuousVoice && _hud.IsVisible && !_disposed && !_isTaskRunning && !_voice.IsRecording)
                _ = ToggleVoiceInSessionAsync();
        }
    }

    private async Task<string?> WaitForUserReplyAsync(string question, ScreenRect? targetBounds, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waitingReplyTcs = tcs;
        using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetCanceled(ct));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            using var treg = timeout.Token.Register(() => tcs.TrySetResult(null));
            return await tcs.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return null; }
        finally
        {
            if (ReferenceEquals(_waitingReplyTcs, tcs)) _waitingReplyTcs = null;
        }
    }

    private async Task<bool> WaitForApprovalAndRearmAsync(ApprovalRequest req, CancellationTokenSource cts, bool guardMouse, CancellationToken ct) =>
        await WaitForScopedApprovalAndRearmAsync(req, cts, guardMouse, ct).ConfigureAwait(false) != ApprovalDecision.Deny;

    private async Task<ApprovalDecision> WaitForScopedApprovalAndRearmAsync(ApprovalRequest req, CancellationTokenSource cts, bool guardMouse, CancellationToken ct)
    {
        _hooks.SetMouseGuardActive(false);
        ApprovalDecision decision = await _hud.RequestScopedApprovalAsync(req, ct).ConfigureAwait(false);
        if (decision != ApprovalDecision.Deny && !ct.IsCancellationRequested)
            _hooks.BeginGuarding(cts, guardMouse);
        return decision;
    }

    public async Task RunRoutineAsync(RoutineDefinition routine)
    {
        if (_settings.GuidedOnly)
        {
            PublishStatus(new(HudState.Ready, "Routine playback is disabled in Guide only mode."));
            return;
        }
        nint liveHwnd = ResolveLiveExternalHwnd(consumeEphemeral: true);
        CancellationTokenSource cts = BeginActiveRun(guardMouse: true);
        _isTaskRunning = true;
        SystemCursorManager.Pin("routine");
        try
        {
            // Prompt inline via Skydive labels for any {{variable}} placeholders before replay!
            string[] vars = RoutineStore.ExtractVariables(routine);
            RoutineDefinition prepared = routine;
            if (vars.Length > 0)
            {
                var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string v in vars)
                {
                    string qText = $"Value for {{{{{v}}}}} in \"{routine.Name}\":";
                    LiveLabelState lbl = _labels.Say(qText, anchor: null, style: "card", waitForReply: true, targetHwnd: liveHwnd);
                    PublishStatus(new(HudState.WaitingForReply, $"Routine input: {v}", qText));
                    string? answer = await WaitForUserReplyAsync(qText, null, cts.Token).ConfigureAwait(false);
                    _labels.Dismiss(lbl.Id, emitTranscript: false);
                    if (answer is null)
                    {
                        PublishStatus(new(HudState.Interrupted, "Routine canceled"));
                        return;
                    }
                    values[v] = answer.Trim();
                }
                prepared = RoutineStore.ApplyVariables(routine, values);
            }

            AgentRunResult result = await Task.Run(() =>
                _routines.ReplayAsync(prepared, liveHwnd, _uia, _agent, _safety,
                    (req, ct) => WaitForApprovalAndRearmAsync(req, cts, true, ct),
                    PublishStatus, cts.Token, _settings.EffectiveSecurityLevel == SecurityLevel.Turbo, _ocr), cts.Token);
            PublishStatus(new(result.Succeeded ? HudState.Done : HudState.Ready, result.Succeeded ? "Routine done" : "Stopped"));
            _hud.ShowResult(result.Summary, canSaveRoutine: false, canUndo: _undoStack.CanUndo);
            _recordToHistory?.Invoke($"[Routine] {routine.Name}", result.Summary, result.Trace, null);
        }
        catch (OperationCanceledException)
        {
            ActionActuator.ReleaseAllModifiers();
            PublishStatus(new(HudState.Interrupted, "Routine stopped"));
        }
        catch (Exception ex)
        {
            PublishStatus(new(HudState.Error, "Routine failed", PrivacyRedactor.RedactForLog(ex.Message)));
        }
        finally
        {
            _isTaskRunning = false;
            SystemCursorManager.Unpin("routine");
            EndActiveRun(cts);
        }
    }

    public async Task ToggleVoiceInSessionAsync()
    {
        if (_voice.IsRecording)
        {
            _voice.StopRecording();
            return;
        }

        // Live mid-task voice steering while running!
        if (_isTaskRunning)
        {
            try
            {
                using var vCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                PublishStatus(new(HudState.Listening, "Listening (steer)…", _voice.ProviderLabel));
                string spoken = await Task.Run(() =>
                    _voice.RecordAndTranscribeAsync(_settings.WhisperModel, true,
                        msg => PublishStatus(new(HudState.Listening, msg)), vCts.Token), vCts.Token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(spoken))
                {
                    if (_inlineConfirmTcs is { } confirmTcs)
                    {
                        string low = spoken.Trim().ToLowerInvariant();
                        if (low.Contains("go ahead") || low.Contains("yes") || low.Contains("confirm") || low.Contains("proceed"))
                        {
                            confirmTcs.TrySetResult(true);
                            return;
                        }
                        if (low.Contains("cancel") || low.Contains("stop") || low.Contains("deny") || low.Contains("no"))
                        {
                            confirmTcs.TrySetResult(false);
                            return;
                        }
                    }
                    if (_waitingReplyTcs is { } replyTcs)
                    {
                        replyTcs.TrySetResult(spoken);
                        return;
                    }
                    _agent.InjectSteering(spoken);
                    PublishStatus(new(HudState.Thinking, "Steering…", spoken));
                }
            }
            catch { }
            return;
        }

        CancellationTokenSource cts = BeginActiveRun(guardMouse: false);
        try
        {
            nint warmHwnd = ResolveLiveExternalHwnd();
            if (warmHwnd != 0) StartSpeculativeGrounding(warmHwnd);
            string[] screenVocab = CaptureQuickScreenVocabulary(warmHwnd);
            string initialPrompt = ScreenVocabularyCorrector.BuildInitialPrompt(screenVocab);
            string? preTriggeredReflex = null;
            PublishStatus(new(HudState.Listening, "Listening…", _voice.ProviderLabel));
            string spoken = await Task.Run(() =>
                _voice.RecordAndTranscribeAsync(_settings.WhisperModel, true,
                    msg => PublishStatus(new(HudState.Listening, msg)),
                    partial =>
                    {
                        string alignedPartial = ScreenVocabularyCorrector.CorrectTranscript(partial, screenVocab);
                        PublishStatus(new(HudState.Listening, alignedPartial.Length > 42 ? "…" + alignedPartial[^41..] : alignedPartial, "Listening…"));
                        if (preTriggeredReflex is null && ReflexRouter.IsSafeInterimReflex(alignedPartial, out string? norm) && norm is not null)
                        {
                            preTriggeredReflex = alignedPartial;
                            _voice.StopRecording();
                        }
                    },
                    cts.Token,
                    initialPrompt), cts.Token);
            if (string.IsNullOrWhiteSpace(spoken)) spoken = preTriggeredReflex ?? "";
            if (string.IsNullOrWhiteSpace(spoken))
            {
                PublishStatus(new(HudState.Ready, "No speech detected"));
                return;
            }
            spoken = ScreenVocabularyCorrector.CorrectTranscript(spoken, screenVocab);
            _hud.SetInputText(spoken);
            EndActiveRun(cts);
            await HandleSubmitInternalAsync(spoken, fromVoice: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            PublishStatus(new(HudState.Ready, "Voice canceled"));
        }
        catch (Exception ex)
        {
            PublishStatus(new(HudState.Error, "Voice error", ex.Message));
        }
        finally
        {
            EndActiveRun(cts);
        }
    }

    private string[] CaptureQuickScreenVocabulary() => CaptureQuickScreenVocabulary(ResolveLiveExternalHwnd(consumeEphemeral: false));

    private string[] CaptureQuickScreenVocabulary(nint hwnd)
    {
        if (hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd)) return [];
        try
        {
            string title = UiaGroundingEngine.GetWindowTitle(hwnd);
            string proc = UiaGroundingEngine.GetProcessName(hwnd);
            if (proc.Equals("Nothing", StringComparison.OrdinalIgnoreCase)) return [];
            if (PrivacyRedactor.IsSensitiveWindow(title, proc)) return [];
            SemanticSnapshot snap = _uia.CaptureSnapshot(hwnd, resetRefs: false);
            return ScreenVocabularyCorrector.ExtractVocabulary(snap, title, proc);
        }
        catch { return []; }
    }

    private bool CanSaveTrace(AgentRunResult run) =>
        run.Trace.Where(step => step.Succeeded).All(step =>
            RoutineStore.CanReplay(step.Action, step.Action.Ref is { } id ? _refs.Get(id) : null));

    public void SaveLastTraceAsRoutine(string? customName = null)
    {
        if (_lastRun is not { Trace.Length: > 0 } run || !CanSaveTrace(run)) return;
        string name = string.IsNullOrWhiteSpace(customName) ? $"Routine {DateTime.Now:yyyy-MM-dd HH-mm}" : customName.Trim();
        RoutineDefinition saved = _routines.PromoteFromTrace(
            name, run.Summary, run.TargetProcess, run.Trace, _refs);
        _hud.ShowResult($"Saved reusable routine \"{saved.Name}\" ({saved.Steps.Length} steps) to Data\\routines\\.", canSaveRoutine: false);
    }

    public void UndoLastRun()
    {
        bool ok = _undoStack.UndoLastRun(out string summary);
        PublishStatus(new(ok ? HudState.Done : HudState.Ready, ok ? "Undid last run" : "Nothing to undo", summary));
        _hud.ShowResult(summary, canSaveRoutine: false, canUndo: _undoStack.CanUndo);
        _recordToHistory?.Invoke("[Undo]", summary, [], null);
    }

    private void SaveLastTraceAsRoutine() => SaveLastTraceAsRoutine(null);

    public void ClearAllMarks()
    {
        StopWalkthroughInternal();
        _realtime.Stop(dismissScoreboard: true);
        _labels.ClearAllImmediate();
        _overlay.ClearAll();
    }

    public void AbortActiveTaskOnly()
    {
        Interlocked.Increment(ref _cuTaskRunId);
        _isTaskRunning = false;
        _inlineConfirmTcs?.TrySetResult(false);
        _waitingReplyTcs?.TrySetCanceled();
        _hooks.WatchTabForConfirm = false;
        _hooks.EndGuarding();
        ActionActuator.ReleaseAllModifiers();
        _labels.ClearTransient();
        _overlay.HideAiCursor();
    }

    public void CancelPending()
    {
        Interlocked.Exchange(ref _resumePrompt, null);
        Interlocked.Increment(ref _activeRunSeq);
        _isTaskRunning = false;
        _realtime.Stop(dismissScoreboard: false);
        _liveCall.Stop(playChime: false);
        _liveStream.Stop();
        _liveMemory.EndSession();
        StopWalkthroughInternal();
        _hooks.WatchTabForConfirm = false;
        _waitingReplyTcs?.TrySetCanceled();
        _inlineConfirmTcs?.TrySetResult(false);
        if (_voice.IsRecording) _voice.StopRecording();
        _voice.StopSpeaking();
        CancellationTokenSource? current;
        lock (_ctsLock)
        {
            current = _activeCts;
            _activeCts = null;
        }
        SafeCancel(current);
        _hooks.EndGuarding();
        ActionActuator.ReleaseAllModifiers();
    }

    public void StopActive(InterruptReason reason, string detail)
    {
        _lastManualStopDetail = detail;
        LogInterrupt($"MANUAL:{reason}", detail, 0);
        CancelPending();
        _labels.ClearTransient();
        _overlay.HideAiCursor();
        if (_hud.IsVisible)
            PublishStatus(new(HudState.Interrupted, "Stopped", detail));
    }

    private void LogInterrupt(string source, string detail, long latencyMs)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_interruptLogPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(_interruptLogPath) && new FileInfo(_interruptLogPath).Length > 128 * 1024)
                File.WriteAllText(_interruptLogPath, "");
            string safe = PrivacyRedactor.RedactForLog(detail);
            File.AppendAllText(_interruptLogPath, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] {source} ({latencyMs}ms): {safe}{Environment.NewLine}");
        }
        catch { }
    }

    private CancellationTokenSource BeginActiveRun(bool guardMouse) => BeginActiveRun(guardMouse, out _, preserveWalkthrough: false);

    private CancellationTokenSource BeginActiveRun(bool guardMouse, out long runSeq, bool preserveWalkthrough = false)
    {
        if (!preserveWalkthrough) StopWalkthroughInternal();
        runSeq = Interlocked.Increment(ref _activeRunSeq);
        _lastManualStopDetail = null;
        CancellationTokenSource? previous;
        var cts = new CancellationTokenSource();
        lock (_ctsLock)
        {
            previous = _activeCts;
            _activeCts = cts;
        }
        SafeCancel(previous);
        _hooks.BeginGuarding(cts, guardMouse);
        return cts;
    }

    private void EndActiveRun(CancellationTokenSource cts)
    {
        bool owned = false;
        lock (_ctsLock)
        {
            if (ReferenceEquals(_activeCts, cts))
            {
                _activeCts = null;
                owned = true;
            }
        }
        if (owned) _hooks.EndGuarding();
        try { cts.Dispose(); } catch (ObjectDisposedException) { }
    }

    private static void SafeCancel(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private static bool NeedsVisionForGoal(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        string p = prompt.ToLowerInvariant();
        return p.Contains("image") || p.Contains("photo") || p.Contains("picture") ||
               p.Contains("pic ") || p.EndsWith("pic") || p.Contains("screenshot") ||
               p.Contains("look at") || p.Contains("describe what") || p.Contains("diagram");
    }

    public void EmergencyTeardown()
    {
        try
        {
            _disposed = true;
            Interlocked.Increment(ref _activeRunSeq);
            _isTaskRunning = false;
            _hooks.WatchClicksForGuide = false;
            _hooks.WatchTabForConfirm = false;
            CancellationTokenSource? current;
            lock (_ctsLock)
            {
                current = _activeCts;
                _activeCts = null;
            }
            SafeCancel(current);
            InputInterruptHooks.EmergencyUnhookAll();
            ActionActuator.ReleaseAllModifiers();
            SystemCursorManager.EmergencyRestore();
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelPending();
        SystemCursorManager.EmergencyRestore();
        _hooks.WatchClicksForGuide = false;
        _liveCall.Dispose();
        _liveStream.Dispose();
        _realtime.Dispose();
        _uia.UserInteractionDetectedEx -= OnUserInteractionDuringLiveCall;
        _walkthrough.Dispose();
        _hooks.Dispose();
        _voice.Dispose();
        _uia.Dispose();
        _ocr.Dispose();
        _ = _mcp.DisposeAsync();
        _ = _cdp.DisposeAsync();
        try { _overlay.Close(); } catch { }
        try { _hud.Close(); } catch { }
    }
}
