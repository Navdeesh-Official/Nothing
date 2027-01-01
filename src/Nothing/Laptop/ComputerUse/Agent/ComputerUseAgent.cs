using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Nothing.ComputerUse;

internal sealed record AgentRunResult(
    bool Succeeded,
    string Summary,
    AgentStepRecord[] Trace,
    bool Interrupted = false,
    string? TargetProcess = null,
    InferenceTimings[]? Timings = null,
    string Goal = "",
    bool StopContinuousVoice = false,
    bool WalkthroughActive = false,
    bool LabelPlaced = false,
    bool KeepWaitingForReply = false);

/// <summary>
/// Clean coordinator for Nothing Computer Use, delegating deterministic reflexes to <see cref="ReflexRouter"/>,
/// planning &amp; model routing to <see cref="TieredPlanner"/>, micro-plan batch execution to <see cref="MicroPlanExecutor"/>,
/// and loop/escalation/verification guards to <see cref="LoopRecovery"/>.
/// </summary>
internal sealed class ComputerUseAgent
{
    private readonly ElementRefTable _refs;
    private readonly UiaGroundingEngine _uia;
    private readonly CdpBridge _cdp;
    private readonly OsFastPath _os;
    private readonly OcrFallback _ocr;
    private readonly ActionActuator _actuator;
    private readonly SafetyGuard _safety;
    private readonly InferenceEngine _engine;
    private readonly Func<ModelSlot?>? _getVisionModel;
    private readonly FormProfileStore? _profileStore;
    private readonly LabelOverlayManager? _labels;
    private readonly LiveCallWorkingMemory? _liveMemory;
    private readonly Func<string, ScreenRect?, CancellationToken, Task<string?>>? _waitForReply;
    private readonly SessionMemory? _sessionMemory;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Action<AnnotationItem[], nint>? _onStartWalkthrough;
    private readonly Action<string>? _onWalkthroughControl;
    private readonly Func<string>? _getWalkthroughStatus;
    private readonly McpConnectorClient? _mcp;
    private readonly BackgroundCdpJobRunner? _bgCdp;
    private readonly ActionUndoStack? _undoStack;
    private readonly SkillCompiler? _skills;
    private readonly Action<int>? _onBgJobsChanged;
    private readonly Action<string, string>? _onBgJobDelivered;

    private readonly ReflexRouter _reflex;
    private readonly TieredPlanner _planner;
    private readonly IActionExecutor _executor;

    private readonly List<AgentStepRecord> _lastTrace = [];
    private readonly ConcurrentQueue<string> _steeringQueue = new();
    private readonly Dictionary<string, DateTimeOffset> _inFlightAppLaunches = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _abortBatch;
    internal Func<bool>? AwaitingVoiceInput { get; set; }
    private CancellationTokenSource? _activeTurnCts;
    private readonly object _turnCtsLock = new();
    private volatile bool _enableWebcamVision = true;
    private string _activeGoalLower = "";
    private DetectedChessBoard? _activeChessBoard;
    private byte[]? _lastChessSig;
    private int[]? _lastChessPolarity;
    private bool _chessUseLocalPixelTracking;
    private readonly List<string> _chessMoveHistory = [];
    private string[]? _lastChessChangedSquares;
    private bool? _chessExplicitWhiteHint;
    private bool _chessModeActive;
    private ChessPosition? _chessPos;
    private bool _chessWeAreWhite = true;
    private bool _chessNeedsFenSync = true;
    private bool _chessScreenVerifiedForTurn;
    private double _activeChessArrowDurationMs = 1000.0;
    private int _chessFenSyncFailures;
    private int _chessConsecutiveMoveFails;
    private string? _lastOppMoveSan;
    private readonly HashSet<string> _chessRecentPositions = new(StringComparer.Ordinal);
    private ChessCandidateEval[] _lastChessCandidates = [];
    private Action<AnnotationItem>? _activeOnAnnotate;
    private Action<HudStatusUpdate>? _activeOnStatus;
    private readonly InTaskMacroMemory _inTaskMacros = new();
    private string? _lastMacroProcess;
    private bool _inMacroReplay;
    private int _currentMacroStepNo;
    private bool _activeFullAccess;

    public IReadOnlyList<AgentStepRecord> LastTrace => _lastTrace;
    public Func<InterruptEvent?>? GetLastInterrupt { get; set; }
    public event Action<string, string>? TranscriptEvent;

    public ComputerUseAgent(
        ElementRefTable refs,
        UiaGroundingEngine uia,
        CdpBridge cdp,
        OsFastPath os,
        OcrFallback ocr,
        ActionActuator actuator,
        SafetyGuard safety,
        InferenceEngine engine,
        Func<ModelSlot?>? getVisionModel = null,
        FormProfileStore? profileStore = null,
        LabelOverlayManager? labels = null,
        Func<string, ScreenRect?, CancellationToken, Task<string?>>? waitForReply = null,
        SessionMemory? sessionMemory = null,
        Func<DateTimeOffset>? clock = null,
        Action<AnnotationItem[], nint>? onStartWalkthrough = null,
        Action<string>? onWalkthroughControl = null,
        Func<string>? getWalkthroughStatus = null,
        McpConnectorClient? mcp = null,
        BackgroundCdpJobRunner? bgCdp = null,
        ActionUndoStack? undoStack = null,
        Action<int>? onBgJobsChanged = null,
        Action<string, string>? onBgJobDelivered = null,
        SkillCompiler? skills = null,
        LiveCallWorkingMemory? liveMemory = null)
    {
        _refs = refs;
        _uia = uia;
        _cdp = cdp;
        _os = os;
        _ocr = ocr;
        _actuator = actuator;
        _safety = safety;
        _engine = engine;
        _getVisionModel = getVisionModel;
        _profileStore = profileStore;
        _labels = labels;
        _liveMemory = liveMemory;
        _waitForReply = waitForReply;
        _sessionMemory = sessionMemory;
        _clock = clock ?? (() => DateTimeOffset.Now);
        _onStartWalkthrough = onStartWalkthrough;
        _onWalkthroughControl = onWalkthroughControl;
        _getWalkthroughStatus = getWalkthroughStatus;
        _mcp = mcp;
        _bgCdp = bgCdp;
        _undoStack = undoStack;
        _onBgJobsChanged = onBgJobsChanged;
        _onBgJobDelivered = onBgJobDelivered;
        _skills = skills;

        _reflex = new ReflexRouter(_os, _actuator, _sessionMemory);
        _planner = new TieredPlanner(_engine);
        _executor = new MicroPlanExecutor(
            _refs, _uia, _os, _safety, _labels, _waitForReply,
            ExecuteActionAsync, ResolveActionTarget, () => _abortBatch, _steeringQueue, _ocr.Capture,
            awaitingVoiceInput: () => AwaitingVoiceInput?.Invoke() == true,
            onStepTransition: (act, targetEl, beforeTitle, beforeUrl, ok, afterTitle, afterUrl) =>
            {
                if (_liveMemory is not { IsActive: true }) return;
                if (act.Action is "say" or "label_edit" or "widget" or "draw" or "clear_label" or "done" or "ask") return;
                string proc = !string.IsNullOrWhiteSpace(targetEl?.Hwnd is > 0 ? UiaGroundingEngine.GetProcessName(targetEl.Hwnd) : null)
                    ? UiaGroundingEngine.GetProcessName(targetEl!.Hwnd)
                    : (_refs.CurrentHwnd != 0 ? UiaGroundingEngine.GetProcessName(_refs.CurrentHwnd) : "");
                string? clicked = act.Action is "interact" or "find_act" or "click" or "right_click" or "double_click"
                    ? (targetEl?.Name ?? act.Query ?? act.Target)
                    : act.Action == "web" ? (act.Target ?? act.Query)
                    : act.Action == "app" ? act.Target
                    : null;
                _liveMemory.RecordTransition(
                    proc, beforeTitle, beforeUrl, act.CompactSummary(), clicked, ok,
                    afterTitle, afterUrl, _refs.All());
            });
    }

    /// <summary>
    /// Injects a live mid-task user correction without resetting the active session.
    /// Immediately cancels any remaining steps in the current micro-plan batch.
    /// </summary>
    public void InjectSteering(string correction)
    {
        if (string.IsNullOrWhiteSpace(correction)) return;
        _steeringQueue.Enqueue(correction.Trim());
        _abortBatch = true;
        // Abort any in-flight planner LLM request immediately so steering applies in <10 ms instead of waiting!
        CancellationTokenSource? turnCts;
        lock (_turnCtsLock) turnCts = _activeTurnCts;
        try { turnCts?.Cancel(); } catch { }
    }

    public async Task<SemanticSnapshot> GroundAsync(nint targetHwnd, ComputerUseSettings settings,
        bool forceOcr = false, bool resetRefs = false, bool includeCursorTarget = false, CancellationToken cancellation = default, int maxBudgetChars = 0)
    {
        SemanticSnapshot snap = _uia.CaptureSnapshot(targetHwnd, resetRefs);
        CursorTargetContext? cursor = includeCursorTarget
            ? _uia.CaptureCursorTarget(snap.Hwnd, _ocr.Capture, allowCrop: true)
            : null;
        return await EnrichSnapshotAsync(snap, settings, forceOcr, cursor, cancellation, maxBudgetChars).ConfigureAwait(false);
    }

    internal static string InjectCursorTargetIntoMap(string formattedMap, CursorTargetContext? cursorTarget)
    {
        if (cursorTarget is null) return formattedMap;
        string line = cursorTarget.FormatPromptLine();
        if (string.IsNullOrWhiteSpace(formattedMap)) return line;
        return line + "\n" + formattedMap;
    }

    private async Task<SemanticSnapshot> EnrichSnapshotAsync(SemanticSnapshot snap, ComputerUseSettings settings,
        bool forceOcr = false, CursorTargetContext? cursorTarget = null, CancellationToken cancellation = default, int maxBudgetChars = 0)
    {
        var elements = new List<SemanticElement>(snap.Elements);
        var warnings = new List<string>(snap.Warnings);
        bool cdpAttached = false;
        string? cdpUrl = null;
        bool ocrRan = false;

        if (settings.PreferCdp && CdpBridge.IsBrowserProcess(snap.ProcessName))
        {
            if (await _cdp.TryAttachAsync(snap.WindowTitle, cancellation: cancellation).ConfigureAwait(false))
            {
                SemanticElement[] webElements = await _cdp.CaptureWebElementsAsync(snap.Hwnd, 56, cancellation).ConfigureAwait(false);
                if (webElements.Length > 0)
                {
                    cdpAttached = true;
                    cdpUrl = await _cdp.ActivePageUrlAsync(cancellation).ConfigureAwait(false);
                    elements.AddRange(webElements);
                }
            }
        }

        if ((forceOcr || (settings.AutoOcrFallback && snap.IsSparseTree && !cdpAttached)) && _ocr.IsAvailable)
        {
            SemanticElement[] ocrNodes = await _ocr.ExtractTextElementsAsync(snap.Hwnd, 64, cancellation: cancellation).ConfigureAwait(false);
            if (ocrNodes.Length > 0)
            {
                ocrRan = true;
                elements.AddRange(ocrNodes);
            }
        }

        int budget = maxBudgetChars > 0 ? maxBudgetChars : 2200;
        string formatted = UiaGroundingEngine.FormatAffordanceMap(
            snap.WindowTitle, snap.ProcessName, snap.WindowBounds, elements.ToArray(),
            snap.IsSparseTree && !cdpAttached && !ocrRan, warnings, budget);
        formatted = InjectCursorTargetIntoMap(formatted, cursorTarget);

        return snap with
        {
            Elements = elements.ToArray(),
            CdpAttached = cdpAttached,
            CdpUrl = cdpUrl,
            OcrTriggered = ocrRan,
            FormattedSkeleton = formatted,
            TokenEstimate = (formatted.Length + 3) / 4,
            Warnings = warnings.ToArray(),
        };
    }

    public async Task<string> AnswerScreenQuestionAsync(
        ModelSlot model,
        bool cpuOnly,
        InferSsdReasoning qwenReasoning,
        nint targetHwnd,
        string question,
        ComputerUseSettings settings,
        Action<HudStatusUpdate> onStatus,
        CancellationToken cancellation)
    {
        _enableWebcamVision = settings.EnableWebcamVision;
        _ocr.Capture.BlackoutSensitiveWindows = settings.BlackoutSensitiveWindows;
        _actuator.Posture = settings.Posture;
        _actuator.BackgroundMode = settings.BackgroundMode;
        if (ReflexRouter.IsWebcamGoal(question.ToLowerInvariant()))
        {
            var camRes = await RunWebcamQuestionAsync(model, cpuOnly, targetHwnd, question, settings, onStatus, cancellation).ConfigureAwait(false);
            TranscriptEvent?.Invoke("assistant", camRes.Text);
            return camRes.Text;
        }

        var sw = Stopwatch.StartNew();
        onStatus(new(HudState.Thinking, "Reading active screen…", GroundingBadge: "UIA3"));
        SemanticSnapshot snap = await GroundAsync(targetHwnd, settings, resetRefs: true, includeCursorTarget: true, cancellation: cancellation).ConfigureAwait(false);

        string extraContent = "";
        if (snap.CdpAttached)
        {
            ToolExecutionResult textRes = await _cdp.ExtractTextAsync(6000, cancellation).ConfigureAwait(false);
            if (textRes.Succeeded && !string.IsNullOrWhiteSpace(textRes.ExtractedData))
                extraContent = "\n\nACTIVE PAGE TEXT:\n" + PrivacyRedactor.WrapUntrustedData("cdp_dom", textRes.ExtractedData);
        }
        else
        {
            string? docText = _uia.ReadActiveDocumentText(snap.Hwnd, 3500);
            if (!string.IsNullOrWhiteSpace(docText))
                extraContent = "\n\nACTIVE DOCUMENT TEXT:\n" + PrivacyRedactor.WrapUntrustedData("document", docText);
        }

        string badge = snap.CdpAttached ? "CDP" : snap.OcrTriggered ? "OCR" : "UIA3";
        onStatus(new(HudState.Thinking, "Answering question…", TargetWindow: snap.WindowTitle, GroundingBadge: badge));

        string prompt = $"{PrivacyRedactor.WrapUntrustedData("screen_map", snap.FormattedSkeleton)}{extraContent}\n\nQuestion: {question}";
        LiveLabelState? streamLbl = _labels?.Say("", anchor: null, style: "card", isStreaming: true, ttlSec: 18, targetHwnd: snap.Hwnd, emitTranscript: false);
        var streamBuf = new StringBuilder();
        string answer = await _planner.AnswerQuickQuestionAsync(model, prompt, cpuOnly, cancellation).ConfigureAwait(false);
        string safe = PrivacyRedactor.RedactSecrets(answer.Trim());
        if (streamLbl is not null && _labels is not null)
        {
            string[] words = safe.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (string w in words)
            {
                if (cancellation.IsCancellationRequested) break;
                if (streamBuf.Length > 0) streamBuf.Append(' ');
                streamBuf.Append(w);
                _labels.UpdateStreamingText(streamLbl.Id, streamBuf.ToString(), done: false, snap.Hwnd);
                if (words.Length <= 40) await Task.Delay(18, cancellation).ConfigureAwait(false);
            }
            _labels.UpdateStreamingText(streamLbl.Id, safe, done: true, snap.Hwnd);
        }
        sw.Stop();
        onStatus(new(HudState.Done, "Answered", TargetWindow: snap.WindowTitle, GroundingBadge: badge, LastStepMs: sw.Elapsed.TotalMilliseconds));
        TranscriptEvent?.Invoke("assistant", safe);
        return safe;
    }

    public async Task<AgentRunResult> RunActLoopAsync(
        ModelSlot model,
        bool cpuOnly,
        InferSsdReasoning qwenReasoning,
        nint initialTargetHwnd,
        string goal,
        ComputerUseSettings settings,
        Action<HudStatusUpdate> onStatus,
        Func<ApprovalRequest, CancellationToken, Task<bool>> requestApproval,
        Action<AnnotationItem>? onAnnotate,
        CancellationToken cancellation,
        ModelSlot? vocaelaGrounder = null,
        ModelSlot? escalationModel = null,
        SemanticSnapshot? prewarmedSnapshot = null,
        CursorTargetContext? prewarmedCursorTarget = null,
        Func<ApprovalRequest, CancellationToken, Task<ApprovalDecision>>? requestScopedApproval = null,
        string? preExecutedContext = null)
    {
        _lastTrace.Clear();
        _inFlightAppLaunches.Clear();
        while (_steeringQueue.TryDequeue(out _)) { }
        _abortBatch = false;
        _activeChessBoard = null;
        _lastChessSig = null;
        _lastChessPolarity = null;
        _chessUseLocalPixelTracking = false;
        _chessMoveHistory.Clear();
        _lastChessChangedSquares = null;
        _chessExplicitWhiteHint = ChessBoardVision.InferSideFromGoal(goal);
        _chessModeActive = false;
        _chessPos = null;
        _chessWeAreWhite = _chessExplicitWhiteHint ?? true;
        _chessNeedsFenSync = true;
        _chessScreenVerifiedForTurn = false;
        _activeChessArrowDurationMs = 1000.0;
        _chessFenSyncFailures = 0;
        _chessConsecutiveMoveFails = 0;
        _lastOppMoveSan = null;
        _chessRecentPositions.Clear();
        _lastChessCandidates = [];
        _activeOnAnnotate = onAnnotate;
        _activeOnStatus = onStatus;
        _inMacroReplay = false;
        _currentMacroStepNo = 0;
        _activeFullAccess = settings.EffectiveSecurityLevel == SecurityLevel.Turbo;
        _undoStack?.BeginRun(goal);
        var runSw = Stopwatch.StartNew();
        var scopedApprovedApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var timingLog = new List<InferenceTimings>();
        _actuator.Speed = settings.MouseSpeed;
        _actuator.Posture = settings.Posture;
        _actuator.BackgroundMode = settings.BackgroundMode;
        _ocr.Capture.BlackoutSensitiveWindows = settings.BlackoutSensitiveWindows;
        _enableWebcamVision = settings.EnableWebcamVision;

        if (!settings.EnableVocaelaSidecar)
            vocaelaGrounder = null;
        else if (vocaelaGrounder is null && VocaelaAdapter.IsVocaelaModel(model))
            vocaelaGrounder = model;

        nint activeHwnd = 0;
        nint liveFg = UiaGroundingEngine.ForegroundWindowHandle();
        string liveFgProc = liveFg != 0 && ElementRefTable.IsWindowAlive(liveFg) ? UiaGroundingEngine.GetProcessName(liveFg) : "";
        bool usableLiveFg = !string.IsNullOrEmpty(liveFgProc) &&
            !liveFgProc.Equals("Nothing", StringComparison.OrdinalIgnoreCase) &&
            !liveFgProc.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) &&
            !liveFgProc.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) &&
            !liveFgProc.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) &&
            !liveFgProc.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase);
        if (prewarmedSnapshot is not null && initialTargetHwnd != 0 && ElementRefTable.IsWindowAlive(initialTargetHwnd) &&
            !UiaGroundingEngine.GetProcessName(initialTargetHwnd).Equals("Nothing", StringComparison.OrdinalIgnoreCase))
        {
            activeHwnd = initialTargetHwnd;
        }
        else if (usableLiveFg)
        {
            activeHwnd = liveFg;
        }
        else if (initialTargetHwnd != 0 && ElementRefTable.IsWindowAlive(initialTargetHwnd) &&
                 !UiaGroundingEngine.GetProcessName(initialTargetHwnd).Equals("Nothing", StringComparison.OrdinalIgnoreCase))
        {
            activeHwnd = initialTargetHwnd;
        }
        else
        {
            activeHwnd = OsFastPath.FindTopExternalWindow();
        }
        string goalLower = goal.ToLowerInvariant();
        _labels?.ClearStaleTaskLabels(goal, activeHwnd, activeHwnd != 0 && ElementRefTable.IsWindowAlive(activeHwnd) ? UiaGroundingEngine.GetProcessName(activeHwnd) : null);
        if ((goalLower.Contains("paint") || goalLower.Contains("mspaint")) &&
            !UiaGroundingEngine.GetProcessName(activeHwnd).Equals("mspaint", StringComparison.OrdinalIgnoreCase))
        {
            nint paintHwnd = OsFastPath.FindWindow("mspaint");
            if (paintHwnd != 0) activeHwnd = paintHwnd;
        }
        if (settings.GuidedOnly || ReflexRouter.IsGuideOnlyNoClickGoal(goalLower))
        {
            if (_onStartWalkthrough is null || activeHwnd == 0)
                return new(false, "Open a window to start guidance.", [], Goal: goal);
            var steps = await BuildGuidePlanAsync(model, cpuOnly, qwenReasoning, activeHwnd,
                goal, settings, onStatus, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (steps.Length == 0)
                return new(false, "No visible guide target found. Show the relevant controls.", [], Goal: goal);
            _onStartWalkthrough(steps, activeHwnd);
            return new(true, steps[0].Text ?? "Follow the highlighted steps.", [], Goal: goal, WalkthroughActive: true);
        }
        _activeGoalLower = goalLower;
        string initialMacroProc = activeHwnd != 0 && ElementRefTable.IsWindowAlive(activeHwnd)
            ? UiaGroundingEngine.GetProcessName(activeHwnd) : "";
        bool keepInTaskMacros = _inTaskMacros.HasSteps &&
                                InTaskMacroMemory.IsRepeatFollowUpGoal(goal) &&
                                !string.IsNullOrEmpty(_lastMacroProcess) &&
                                string.Equals(_lastMacroProcess, initialMacroProc, StringComparison.OrdinalIgnoreCase);
        if (!keepInTaskMacros)
            _inTaskMacros.Clear();
        _lastMacroProcess = initialMacroProc;
        _sessionMemory?.TryLearnPreferenceFromGoal(goal);
        if (vocaelaGrounder is not null && !NeedsUnifiedPlanner(goalLower) &&
            (VocaelaAdapter.IsDirectLowLevelCommand(goal) || VocaelaAdapter.IsVocaelaModel(model)))
        {
            AgentRunResult? vocResult = await RunVocaelaDirectAsync(vocaelaGrounder, cpuOnly, activeHwnd, goal, settings, onStatus, requestApproval, cancellation)
                .ConfigureAwait(false);
            if (vocResult is not null)
                return vocResult;
            // Seamlessly fall back to the main unified planner when Vocaela declines, misses, or errors.
        }

        ActionActuator.WaitForModifiersReleased(180);

        int stepCounter = 0;
        var extraContext = new List<string>(4);
        if (cancellation.IsCancellationRequested)
            return BuildHonestCancelResult(goal, null, null, timingLog, onStatus);

        if (!CdpBridge.IsBrowserProcess(UiaGroundingEngine.GetProcessName(activeHwnd)) &&
            (goalLower.Contains("google form") || goalLower.Contains("this webpage") ||
             goalLower.Contains("this page") || goalLower.Contains("this tab") ||
             goalLower.Contains("in the browser") || goalLower.Contains("in browser") ||
             goalLower.Contains("in chrome") || goalLower.Contains("in edge")))
        {
            nint bw = OsFastPath.FindBrowserWindow();
            if (bw != 0) activeHwnd = bw;
        }

        // Instant Skydive-style conversational talk, live label mutation/creation, position prefs & inline checklist fast paths
        if (_labels is not null)
        {
            if (ReflexRouter.IsQuickMicCheckGoal(goalLower))
            {
                await StreamLabelReplyAsync("Yes, I can hear you", null, "pill", activeHwnd, cancellation).ConfigureAwait(false);
                onStatus(new(HudState.Done, "Ready", "Yes, I can hear you", GroundingBadge: "TALK"));
                return new(true, "Yes, I can hear you.",
                    [new(1, new("say", Text: "Yes, I can hear you", Style: "pill"), true, "Streamed center/remembered label.", false, DateTimeOffset.UtcNow)],
                    TargetProcess: UiaGroundingEngine.GetProcessName(activeHwnd), Goal: goal, LabelPlaced: true);
            }
            if ((!LooksCompoundMultitask(goalLower) || _labels.ActiveCount > 0 && !goalLower.Contains(" and ") && !goalLower.Contains(" then ")) &&
                _labels.TryMutateNaturalCommand(goal, activeHwnd))
            {
                string msg = $"Updated overlay: {goal.Trim()}.";
                onStatus(new(HudState.Done, "Label updated", msg, GroundingBadge: "LABEL"));
                return new(true, msg,
                    [new(1, new("say", Text: goal.Trim()), true, msg, false, DateTimeOffset.UtcNow)],
                    TargetProcess: UiaGroundingEngine.GetProcessName(activeHwnd), Goal: goal, LabelPlaced: true);
            }
            if (SmartHarness.IsOverlayOnlyGoal(goal) && ReflexRouter.TryParseExplicitChecklist(goal, out string ckTitle, out string[] ckItems))
            {
                LiveLabelState ck = _labels.UpsertChecklist(null, ckTitle, ckItems, [], "side_right", activeHwnd);
                string msg = $"Created checklist [{ck.Id}] \"{ckTitle}\" ({ckItems.Length} items).";
                stepCounter++;
                _lastTrace.Add(new(stepCounter, new("checklist", LabelId: ck.Id, Text: ckTitle, Items: ckItems), true, msg, false, DateTimeOffset.UtcNow));
                if (!LooksCompoundMultitask(goalLower))
                {
                    _sessionMemory?.RecordTurn(goal, msg, UiaGroundingEngine.GetProcessName(activeHwnd), activeHwnd);
                    onStatus(new(HudState.Done, "Checklist ready", msg, GroundingBadge: "LABEL"));
                    return new(true, msg, _lastTrace.ToArray(), TargetProcess: UiaGroundingEngine.GetProcessName(activeHwnd), Goal: goal, LabelPlaced: true);
                }
                extraContext.Add($"Already placed checklist [{ck.Id}] \"{ckTitle}\" with {ckItems.Length} items on the right. Complete the remaining parts of GOAL.");
            }
            if (TryExtractOnScreenLabelRequest(goal, out string? explicitLabelText))
            {
                string labelText = !string.IsNullOrWhiteSpace(explicitLabelText)
                    ? explicitLabelText!
                    : await _engine.CompleteQuickTextAsync(
                        model,
                        "Reply naturally in one short friendly sentence to display in an on-screen conversation label.",
                        goal, cpuOnly, 120, 0.4, s => onStatus(new(HudState.Thinking, s.Text, $"Model: {model.DisplayName}")), cancellation).ConfigureAwait(false);
                bool multitask = LooksCompoundMultitask(goalLower);
                bool pinRequested = goalLower.Contains("permanent") || goalLower.Contains("pin") || goalLower.Contains("sticky") || goalLower.Contains("stay on screen");
                LiveLabelState lbl = _labels.Say(labelText, anchor: null, style: "card", waitForReply: !multitask && !pinRequested, pinned: pinRequested ? true : null, targetHwnd: activeHwnd);
                string msg = $"Displayed on-screen label [{lbl.Id}]: \"{labelText}\"";
                stepCounter++;
                _lastTrace.Add(new(stepCounter, new("say", LabelId: lbl.Id, Text: labelText, Style: "card", WaitForReply: !multitask && !pinRequested, Pinned: pinRequested ? true : null), true, msg, false, DateTimeOffset.UtcNow));
                if (!multitask)
                {
                    _sessionMemory?.RecordTurn(goal, msg, UiaGroundingEngine.GetProcessName(activeHwnd), activeHwnd);
                    onStatus(new(pinRequested ? HudState.Done : HudState.WaitingForReply,
                        pinRequested ? "Permanent label pinned" : "On-screen label shown",
                        pinRequested ? "Click × on the label or right-click to remove." : "Reply below to continue talking, label, guide, or act.",
                        UiaGroundingEngine.GetWindowTitle(activeHwnd), "LABEL"));
                    return new(true, labelText, _lastTrace.ToArray(), TargetProcess: UiaGroundingEngine.GetProcessName(activeHwnd), Goal: goal, LabelPlaced: true, KeepWaitingForReply: !pinRequested);
                }
                extraContext.Add($"Already placed on-screen label [{lbl.Id}] \"{labelText}\" for the user. Complete the remaining parts of GOAL.");
            }
        }

        // On-demand webcam vision fast path
        if (IsWebcamGoal(goalLower))
        {
            var camRes = await RunWebcamQuestionAsync(model, cpuOnly, activeHwnd, goal, settings, onStatus, cancellation).ConfigureAwait(false);
            _sessionMemory?.RecordTurn(goal, camRes.Text, UiaGroundingEngine.GetProcessName(activeHwnd), activeHwnd);
            return new(camRes.Succeeded, camRes.Text,
                [new(1, new("see", Op: "webcam", Text: goal), camRes.Succeeded, camRes.Text, false, DateTimeOffset.UtcNow)],
                TargetProcess: UiaGroundingEngine.GetProcessName(activeHwnd), Goal: goal);
        }

        // Tier 0: Instant < 20–80 ms local reflexes (skipped in Asking mode so every mutating action confirms first)
        if (settings.EffectiveSecurityLevel != SecurityLevel.Asking)
        {
            if (_reflex.TryRunInstantReflex(goal, goalLower, activeHwnd, out AgentRunResult? reflexResult, out string? reflexBadge) && reflexResult is not null)
            {
                _sessionMemory?.RecordTurn(goal, reflexResult.Summary, reflexResult.TargetProcess, activeHwnd);
                onStatus(new(HudState.Done, reflexResult.Summary, reflexResult.Summary, GroundingBadge: reflexBadge ?? "FAST"));
                return reflexResult;
            }
            if (settings.Posture == ExecutionPosture.Drive)
            {
                var (instantOk, instantRes, instantBadge) = await InstantCommandEngine.TryExecuteAsync(goal, activeHwnd, _uia, _actuator, cancellation).ConfigureAwait(false);
                if (instantOk && instantRes is not null)
                {
                    _sessionMemory?.RecordTurn(goal, instantRes.Summary, instantRes.TargetProcess, activeHwnd);
                    onStatus(new(HudState.Done, instantRes.Summary, instantRes.Summary, GroundingBadge: instantBadge ?? "FAST"));
                    return instantRes;
                }
            }
        }

        if (!model.IsRemote && !model.IsComputerUseOnly && ReflexRouter.IsPlainQuestion(goal, model.Vision))
        {
            string answer = await AnswerScreenQuestionAsync(model, cpuOnly, qwenReasoning, activeHwnd, goal, settings, onStatus, cancellation).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(answer))
            {
                string process = UiaGroundingEngine.GetProcessName(activeHwnd);
                _sessionMemory?.RecordTurn(goal, answer, process, activeHwnd);
                return new(true, answer, [new(1, new("say", Text: answer), true, answer, false, DateTimeOffset.UtcNow)],
                    TargetProcess: process, Goal: goal, LabelPlaced: true);
            }
        }

        // Tier 0.5: Cross-task persistent compiled shortcuts disabled per user preference.
        // Repetitive steps are grouped strictly in-RAM inside the active task context window via InTaskMacroMemory.
        if (keepInTaskMacros)
        {
            string macroBlock = _inTaskMacros.FormatForPrompt();
            if (!string.IsNullOrEmpty(macroBlock))
                extraContext.Add(macroBlock);
        }

        int budgetChars = model.IsRemote ? UiaGroundingEngine.RemoteMaxBudgetChars : 1800;
        // Step-0 QR / Barcode / Google Lens / Workspace-Create Auto-Shortcut
        bool wantsLens = goalLower.Contains("google lens") || goalLower.Contains(" lens");
        if (goalLower.Contains("qr") || goalLower.Contains("barcode") || goalLower.Contains("scan code") || wantsLens)
        {
            (activeHwnd, stepCounter) = await HandleQrOrLensPrepassAsync(goalLower, wantsLens, activeHwnd, stepCounter, extraContext, onStatus, cancellation).ConfigureAwait(false);
        }
        else if (SmartHarness.TryExtractWorkspaceCreateGoal(goal, out string wsUrl, out string wsName, out string? wsTitle))
        {
            onStatus(new(HudState.Acting, $"Opening new {wsName}…", wsUrl, GroundingBadge: "WEB→FAST"));
            var wsNav = await OpenUrlAndFollowBrowserAsync(wsUrl, activeHwnd, cancellation).ConfigureAwait(false);
            if (wsNav.BrowserHwnd != 0) activeHwnd = wsNav.BrowserHwnd;
            stepCounter++;
            _lastTrace.Add(new(stepCounter, new("web", Op: "go", Target: wsUrl), wsNav.Result.Succeeded, wsNav.Result.Message, true, DateTimeOffset.UtcNow));
            extraContext.Add($"ALREADY OPENED {wsName} ({wsUrl})." +
                (!string.IsNullOrWhiteSpace(wsTitle)
                    ? $" Next step: click the title box (usually \"Untitled presentation\" / \"Untitled document\" / \"Rename\"), fill \"{wsTitle}\", and press Enter."
                    : ""));
        }
        else if (!string.IsNullOrWhiteSpace(preExecutedContext))
        {
            // Step 1 (e.g. launching/focusing app or opening site) already ran speculatively
            // while the user was still speaking — skip redundant relaunch and jump straight to step 2!
            extraContext.Add(preExecutedContext);
        }
        else
        {
            var (preLaunched, preLaunchRes) = await TryPreLaunchNamedAppAsync(goal, activeHwnd, onStatus, cancellation).ConfigureAwait(false);
            if (preLaunched != 0)
            {
                activeHwnd = preLaunched;
                stepCounter = Math.Max(stepCounter, _lastTrace.Count);
            }

            if (IsPureAppOpenGoal(goal, out string? pureApp) && pureApp is not null && preLaunchRes is not null)
            {
                return await CompletePureAppOpenAsync(goal, pureApp, activeHwnd, preLaunchRes, timingLog, onStatus, cancellation).ConfigureAwait(false);
            }
        }

        _uia.StartWatching(activeHwnd);
        var gSw = Stopwatch.StartNew();
        string preProc = activeHwnd != 0 ? UiaGroundingEngine.GetProcessName(activeHwnd) : "";
        bool forceAppOcr = _skills?.GetAppProfile(preProc)?.IsConsistentlySparse == true;
        double warmAgeSec = prewarmedSnapshot is null ? double.MaxValue : (DateTimeOffset.UtcNow - prewarmedSnapshot.TimestampUtc).TotalSeconds;
        SemanticSnapshot currentSnap = prewarmedSnapshot is not null &&
                                       prewarmedSnapshot.Hwnd == activeHwnd &&
                                       warmAgeSec <= 8.0 &&
                                       (warmAgeSec <= 4.0 || string.Equals(UiaGroundingEngine.GetWindowTitle(activeHwnd), prewarmedSnapshot.WindowTitle, StringComparison.Ordinal)) &&
                                       _lastTrace.Count == 0
            ? prewarmedSnapshot
            : await GroundAsync(activeHwnd, settings, forceOcr: forceAppOcr, resetRefs: true, includeCursorTarget: true, cancellation: cancellation, maxBudgetChars: budgetChars).ConfigureAwait(false);
        gSw.Stop();
        _skills?.RecordGrounding(currentSnap.ProcessName, currentSnap.IsSparseTree, gSw.Elapsed.TotalMilliseconds);
        if (prewarmedCursorTarget is not null && !currentSnap.FormattedSkeleton.StartsWith("[CURSOR TARGET:", StringComparison.Ordinal))
        {
            string enriched = InjectCursorTargetIntoMap(currentSnap.FormattedSkeleton, prewarmedCursorTarget);
            currentSnap = currentSnap with { FormattedSkeleton = enriched, TokenEstimate = (enriched.Length + 3) / 4 };
        }
        if (SmartHarness.IsOverlayOnlyGoal(goal))
            extraContext.Add("OVERLAY GOAL: Use widget/checklist/say tools directly. Do NOT click inside background app windows.");

        string? lastTargetProcess = currentSnap.ProcessName;

        // Human-check / CAPTCHA handoff: never attempt to click, solve, or bypass
        if (ContainsHumanCheck($"{currentSnap.WindowTitle}\n{currentSnap.FormattedSkeleton}"))
        {
            string? hcOutcome = await HandOffHumanCheckAsync(activeHwnd, currentSnap.WindowTitle, onStatus, cancellation).ConfigureAwait(false);
            if (hcOutcome is null)
            {
                string msg = "Paused for human check. Complete it and try again.";
                _sessionMemory?.RecordTurn(goal, msg, lastTargetProcess, activeHwnd);
                return new(false, msg, _lastTrace.ToArray(), TargetProcess: lastTargetProcess, Timings: timingLog.ToArray(), Goal: goal);
            }
            extraContext.Add($"User completed human check and replied: \"{hcOutcome}\". Re-inspect the screen and continue.");
            currentSnap = await GroundAsync(activeHwnd, settings, resetRefs: true, cancellation: cancellation).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(settings.CustomInstructions))
            extraContext.Add($"USER CUSTOM INSTRUCTIONS:\n{settings.CustomInstructions.Trim()}");
        string sessionMemBlock = _sessionMemory?.FormatForPrompt() ?? "";
        if (!string.IsNullOrEmpty(sessionMemBlock))
            extraContext.Add(sessionMemBlock);
        _liveMemory?.ObserveSnapshot(currentSnap);
        _liveMemory?.RecordUtterance("user", goal);
        string liveMemBlock = _liveMemory?.FormatForAgentPrompt(goal, currentSnap.ProcessName, currentSnap.CdpUrl) ?? "";
        if (!string.IsNullOrEmpty(liveMemBlock))
            extraContext.Add(liveMemBlock);

        // Fast 1-hop recall inside an active Live Call: if the user asks to re-open a URL already visited
        // earlier in this SAME call, jump straight there instead of searching again!
        if (_liveMemory is { IsActive: true } &&
            currentSnap.CdpAttached &&
            _liveMemory.TryResolveKnownTarget(goal, currentSnap.ProcessName, currentSnap.CdpUrl, out KnownNavigationHint? recallHit) &&
            recallHit is { Kind: "known_url", DirectUrl.Length: > 0 } &&
            Regex.IsMatch(goalLower.Trim(), @"^(?:please\s+|can\s+you\s+|now\s+)?(?:open|go\s+back\s+to|return\s+to|take\s+me\s+back\s+to|go\s+to)\s+[a-z0-9\s._'-]{2,36}$"))
        {
            var recalledNav = await OpenUrlAndFollowBrowserAsync(recallHit.DirectUrl!, activeHwnd, cancellation).ConfigureAwait(false);
            if (recalledNav.Result.Succeeded)
            {
                if (recalledNav.BrowserHwnd != 0) activeHwnd = recalledNav.BrowserHwnd;
                string rMsg = $"Re-opened {recallHit.TargetQuery} directly from call memory ({recallHit.DirectUrl}).";
                stepCounter++;
                _lastTrace.Add(new(stepCounter, new("web", Op: "go", Target: recallHit.DirectUrl), true, rMsg, true, DateTimeOffset.UtcNow));
                _liveMemory.RecordUtterance("assistant", rMsg);
                onStatus(new(HudState.Done, rMsg, rMsg, GroundingBadge: "RECALL"));
                return new(true, rMsg, _lastTrace.ToArray(), TargetProcess: lastTargetProcess, Timings: timingLog.ToArray(), Goal: goal);
            }
        }

        // Form details pulled automatically from app-wide Memory (replaces manual Profile tab)
        FormProfile? activeProfile = null;
        var missingRequiredFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (ReflexRouter.IsFormGoal(goal, currentSnap.WindowTitle))
        {
            if (_sessionMemory?.SharedStore is { } memStore)
            {
                ExtractedFormDetails d = memStore.BuildFormDetails();
                activeProfile = new FormProfile(d.FullName, d.Email, d.Phone, d.Organization, d.City, d.ExtraNotes);
            }
            else
            {
                activeProfile = _profileStore?.Load();
            }
            string profileBlock = activeProfile?.FormatForPrompt() ?? "";
            if (!string.IsNullOrEmpty(profileBlock))
                extraContext.Add(profileBlock);
            if (currentSnap.WindowTitle.Contains("form", StringComparison.OrdinalIgnoreCase) || goalLower.Contains("form"))
            {
                ToolExecutionResult formRes = await ExtractFormsAutoAsync(activeHwnd, cancellation).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(formRes.ExtractedData))
                {
                    extraContext.Add(PrivacyRedactor.WrapUntrustedData("form_dom", formRes.ExtractedData));
                    string[] missing = FindMissingRequiredFormFields(formRes.ExtractedData, goal, activeProfile);
                    if (missing.Length > 0)
                    {
                        foreach (string m in missing) missingRequiredFields.Add(m);
                        bool noInlineValues = !goal.Contains('@') && !goal.Any(char.IsDigit) && activeProfile?.HasAnyValue != true;
                        if (noInlineValues && _labels is not null && _waitForReply is not null)
                        {
                            string list = string.Join("\n", missing.Take(8).Select((m, idx) => $"{idx + 1}. {m}"));
                            string extraMore = missing.Length > 8 ? $"\n(+{missing.Length - 8} more below)" : "";
                            string qText = $"I need these required details to fill \"{TrimCaption(currentSnap.WindowTitle, 32)}\":\n{list}{extraMore}\n\n(Tell me once and I'll remember it in Nothing Memory.)";
                            LiveLabelState qLbl = _labels.Say(qText, anchor: "side_right", style: "card", waitForReply: true, targetHwnd: activeHwnd);
                            onStatus(new(HudState.WaitingForReply, "Waiting for form details", $"{missing.Length} required field(s) needed", currentSnap.WindowTitle, "FORM"));
                            string? reply = await _waitForReply(qText, null, cancellation).ConfigureAwait(false);
                            _labels.Dismiss(qLbl.Id, emitTranscript: false);
                            if (!string.IsNullOrWhiteSpace(reply))
                            {
                                _sessionMemory?.SharedStore?.TryLearnFromMessage(reply, source: "computer-use");
                                goal = $"{goal}\nUSER PROVIDED DETAILS: {reply}";
                                missingRequiredFields.Clear();
                                foreach (string rm in FindMissingRequiredFormFields(formRes.ExtractedData, goal, activeProfile))
                                    missingRequiredFields.Add(rm);
                                extraContext.Add($"USER PROVIDED FORM DETAILS:\n{reply}");
                            }
                            else
                            {
                                return new(false, qText, _lastTrace.ToArray(), TargetProcess: lastTargetProcess, Timings: timingLog.ToArray(), Goal: goal);
                            }
                        }
                        if (missingRequiredFields.Count > 0)
                            extraContext.Add($"MISSING REQUIRED FORM FIELDS (NOT in profile/goal — call ask for these, NEVER invent fake data!): {string.Join(", ", missingRequiredFields)}");
                    }
                }
            }
        }

        // Current date, active app shortcuts & discovered MCP tools strictly in user message (never in ActSystemPrompt)
        DateTimeOffset now = _clock();
        extraContext.Insert(0, $"CURRENT DATE: {now:yyyy-MM-dd} ({now:MMMM yyyy})");
        bool isChessGoal = SmartHarness.IsChessGoal(goal, currentSnap.WindowTitle, currentSnap.CdpUrl);
        bool isBoardGoal = isChessGoal || SmartHarness.IsBoardGameGoal(goal, currentSnap.WindowTitle, currentSnap.CdpUrl);
        _chessModeActive = isChessGoal;
        string shortcutLine = isChessGoal
            ? "CHESS TIP: Never press arrow keys. Read the labeled board crop + VERIFIED BOARD STATE briefing, think carefully about opponent's move & threats, and reply with {\"thought\":\"...\",\"steps\":[{\"tool\":\"board\",\"op\":\"move\",\"target\":\"<uci>\"}]}. C# enforces legality, own-color lock, blunder guard, smooth drag, and live turn watching. Call done only on checkmate/draw/resign."
            : isBoardGoal
                ? "BOARD TIP: Never press arrow keys on board games. Click exact targets with click_at/drag_at (0-1000 matching the image ruler) or element [id]."
                : SmartHarness.IsDirectionalKeyboardGame(goal, currentSnap.WindowTitle, currentSnap.CdpUrl)
                    ? "KEYS TIP: For game/canvas moves, use keys(target=\"down|right|left|up\"). If clicking Restart/New Game completes the goal, call done right away."
                    : AppShortcutRegistry.FormatShortcutsForPrompt(currentSnap.ProcessName, maxTokens: 40);
        if (!string.IsNullOrEmpty(shortcutLine))
            extraContext.Add(shortcutLine);
        if (_mcp is not null)
        {
            _ = _mcp.DiscoverToolsAsync(cancellation); // non-blocking warmup for subsequent turns
            string mcpLine = _mcp.FormatToolsForPrompt(maxTokens: 120);
            if (!string.IsNullOrEmpty(mcpLine))
                extraContext.Add(mcpLine);
        }

        bool sawUntrustedInjection = false;
        if (IsScreenQuestionOnly(goal))
        {
            if (currentSnap.CdpAttached)
            {
                ToolExecutionResult textRes = await _cdp.ExtractTextAsync(4000, cancellation).ConfigureAwait(false);
                if (textRes.Succeeded && !string.IsNullOrWhiteSpace(textRes.ExtractedData))
                {
                    sawUntrustedInjection |= PrivacyRedactor.LooksLikePromptInjection(textRes.ExtractedData);
                    extraContext.Add("ACTIVE PAGE TEXT:\n" + PrivacyRedactor.WrapUntrustedData("cdp_dom", textRes.ExtractedData));
                }
            }
            else
            {
                string? docText = _uia.ReadActiveDocumentText(currentSnap.Hwnd, 3000);
                if (!string.IsNullOrWhiteSpace(docText))
                {
                    sawUntrustedInjection |= PrivacyRedactor.LooksLikePromptInjection(docText);
                    extraContext.Add("ACTIVE DOCUMENT TEXT:\n" + PrivacyRedactor.WrapUntrustedData("document", docText));
                }
            }
        }
        sawUntrustedInjection |= PrivacyRedactor.LooksLikePromptInjection(currentSnap.FormattedSkeleton);

        string activeLabelsLine = _labels?.FormatActiveLabelsSummary() ?? "";
        if (!string.IsNullOrEmpty(activeLabelsLine))
            extraContext.Add(activeLabelsLine);
        string activeAnnLine = _labels?.FormatActiveAnnotationsSummary() ?? "";
        if (!string.IsNullOrEmpty(activeAnnLine))
            extraContext.Add(activeAnnLine);
        string openWinsLine = OsFastPath.FormatOpenWindowsContext(activeHwnd);
        if (!string.IsNullOrEmpty(openWinsLine))
            extraContext.Add(openWinsLine);
        string activeWtLine = _getWalkthroughStatus?.Invoke() ?? "";
        if (!string.IsNullOrEmpty(activeWtLine))
            extraContext.Add(activeWtLine);

        string initialUser = FormatInitialUserMessage(goal, extraContext, currentSnap.FormattedSkeleton);
        string sysPrompt = model.IsRemote ? ComputerUseSchema.ActSystemPrompt : ComputerUseSchema.LocalCompactSystemPrompt;
        var messages = new List<(string Role, object Content)>(20)
        {
            ("system", sysPrompt),
            ("user", initialUser),
        };

        bool unlimited = settings.MaxSteps <= 0;
        int maxTurns = unlimited ? (isChessGoal ? 200 : 60) : Math.Clamp(settings.MaxSteps, 1, 200);
        var recovery = new LoopRecovery();
        if (settings.AutoEscalation && escalationModel is not null && TieredPlanner.IsMultiAppOrchestrationGoal(goal))
            recovery.RequestEscalation("multi-app orchestration");
        bool walkthroughStarted = false;
        bool labelPlaced = _lastTrace.Any(t => t.Action.Action is "say" or "checklist" or "callout");

        bool windowChangedForVision = true;
        bool lastStepFailedForVision = false;
        int consecutiveInvalidJson = 0;

        try
        {
            for (int turn = 1; turn <= maxTurns; turn++)
            {
                cancellation.ThrowIfCancellationRequested();
                string badge = currentSnap.CdpAttached ? "CDP" : currentSnap.OcrTriggered ? "OCR" : "UIA3";
                if (vocaelaGrounder is not null) badge = "VOC+" + badge;

                var (wantEscalate, escReason) = recovery.ConsumeEscalation();
                var (turnModel, escalated, _) = TieredPlanner.SelectModelForTurn(
                    model, escalationModel, settings.AutoEscalation && escalationModel is not null, wantEscalate, escReason);
                _chessUseLocalPixelTracking = !turnModel.IsRemote;

                if (!isChessGoal && SmartHarness.IsChessGoal(goal, currentSnap.WindowTitle, currentSnap.CdpUrl))
                {
                    isChessGoal = true;
                    isBoardGoal = true;
                    _chessModeActive = true;
                    if (unlimited && maxTurns < 200) maxTurns = 200;
                }
                else if (!isChessGoal && activeHwnd != 0 && (turn == 1 || windowChangedForVision) &&
                         (SmartHarness.IsVisualTaskGoal(goal, currentSnap.WindowTitle, currentSnap.CdpUrl) ||
                          (turn == 1 && CdpBridge.IsBrowserProcess(currentSnap.ProcessName))))
                {
                    CapturedFrame? probeFrame = _ocr.Capture.CaptureWindow(activeHwnd, clientAreaOnly: false);
                    if (probeFrame is not null && ChessBoardVision.DetectBoard(probeFrame, null, _chessExplicitWhiteHint) is { Confidence: >= 0.72 } autoDet)
                    {
                        isChessGoal = true;
                        isBoardGoal = true;
                        _chessModeActive = true;
                        _activeChessBoard = autoDet;
                        if (unlimited && maxTurns < 200) maxTurns = 200;
                    }
                }

                byte[]? somPng = null;
                string? chessTurnContext = null;
                ThinkingLevel? turnThinking = null;
                int? turnMaxTokens = null;
                bool wantVision = (isChessGoal && activeHwnd != 0 && turnModel.Vision) ||
                    (activeHwnd != 0 && SmartHarness.ShouldAttachVisionImage(
                        turnModel, currentSnap, turn, windowChangedForVision, recovery.ConsecutiveNoChange, lastStepFailedForVision, goal));
                if (isChessGoal && activeHwnd != 0)
                {
                    CapturedFrame? winFrame = _ocr.Capture.CaptureWindow(activeHwnd, clientAreaOnly: false);
                    if (winFrame is null && activeHwnd != 0 && ElementRefTable.IsWindowAlive(activeHwnd))
                    {
                        var bounds = ScreenCaptureEngine.GetCaptureFrameBounds(activeHwnd);
                        if (!bounds.IsEmpty) winFrame = _ocr.Capture.CaptureBitBltBlackoutFiltered(bounds);
                    }
                    string? cdpChessHint = _cdp.IsConnected ? await _cdp.TryReadChessDomHintAsync(cancellation).ConfigureAwait(false) : null;
                    bool? cdpWhiteBottom = cdpChessHint is not null && cdpChessHint.Contains("flipped=true", StringComparison.OrdinalIgnoreCase)
                        ? false
                        : cdpChessHint is not null && cdpChessHint.Contains("flipped=false", StringComparison.OrdinalIgnoreCase)
                            ? true
                            : null;
                    DetectedChessBoard? det = winFrame is not null
                        ? ChessBoardVision.DetectBoard(winFrame, _activeChessBoard?.WhiteAtBottom, cdpWhiteBottom ?? _chessExplicitWhiteHint)
                        : null;
                    if (det is not null && cdpWhiteBottom.HasValue && det.WhiteAtBottom != cdpWhiteBottom.Value)
                        det = det with { WhiteAtBottom = cdpWhiteBottom.Value };

                    if (det is not null && winFrame is not null)
                    {
                        _activeChessBoard = det;
                        _chessWeAreWhite = cdpWhiteBottom ?? _chessExplicitWhiteHint ?? det.WhiteAtBottom;
                        byte[]? freshSig = ChessBoardVision.CaptureBoardSignatures(winFrame, det);
                        _lastChessSig = freshSig;

                        ChessSyncOutcome syncOutcome = ChessSyncOutcome.Synced;
                        if (_chessPos is null || _chessNeedsFenSync || !_chessScreenVerifiedForTurn)
                        {
                            if (_chessUseLocalPixelTracking)
                            {
                                syncOutcome = SyncOrVerifyChessLocalByPixels(
                                    activeHwnd, winFrame, det, turnModel.Vision, onAnnotate, onStatus);
                                if (syncOutcome == ChessSyncOutcome.RetryLater && _chessPos is null && turnModel.Vision && _chessFenSyncFailures < 3)
                                {
                                    syncOutcome = await SyncOrVerifyChessFromScreenAsync(
                                        turnModel, activeHwnd, winFrame, det, cdpChessHint, cpuOnly, onAnnotate, onStatus, cancellation).ConfigureAwait(false);
                                }
                            }
                            else if (turnModel.Vision)
                            {
                                syncOutcome = await SyncOrVerifyChessFromScreenAsync(
                                    turnModel, activeHwnd, winFrame, det, cdpChessHint, cpuOnly, onAnnotate, onStatus, cancellation).ConfigureAwait(false);
                            }
                            else
                            {
                                _chessFenSyncFailures = 3;
                                syncOutcome = ChessSyncOutcome.RetryLater;
                            }
                        }

                        if (syncOutcome == ChessSyncOutcome.RetryLater)
                        {
                            if (_chessFenSyncFailures >= 3 && _chessPos is null)
                            {
                                string failMsg = turnModel.Vision
                                    ? "Could not read this mid-game chess position reliably with the local model. Start a new game (or enable Browser CDP / switch to Cloud mode) and try again."
                                    : "Could not identify the chess board state with a text-only local model. Switch to a vision model (Qwen3.5-4B) or start from the opening position.";
                                onStatus(new(HudState.Error, "Chess board unreadable", failMsg, currentSnap.WindowTitle, "CHESS", stepCounter));
                                return new(false, failMsg, _lastTrace.ToArray(), TargetProcess: lastTargetProcess, Timings: timingLog.ToArray(), Goal: goal);
                            }
                            if (_chessFenSyncFailures >= 4)
                            {
                                const string failMsg = "Lost track of the chessboard after repeated sync failures. Re-center the board or restart the task.";
                                onStatus(new(HudState.Error, "Chess sync failed", failMsg, currentSnap.WindowTitle, "CHESS", stepCounter));
                                return new(false, failMsg, _lastTrace.ToArray(), TargetProcess: lastTargetProcess, Timings: timingLog.ToArray(), Goal: goal);
                            }
                            await Task.Delay(320, cancellation).ConfigureAwait(false);
                            windowChangedForVision = true;
                            continue;
                        }

                        // Re-render labeled crop AFTER verification so cyan highlights mark ONLY the true verified opponent move!
                        if (turnModel.Vision)
                            somPng = ChessBoardVision.RenderLabeledBoardPng(winFrame, det, _lastChessChangedSquares, targetBoardPx: 720);

                        if (_chessPos is not null)
                        {
                            ChessThreatSummary threats = _chessPos.AnalyzeThreats(_chessWeAreWhite);
                            if (threats.GameState is "checkmate" or "stalemate" or "draw")
                            {
                                bool weWon = threats.GameState == "checkmate" && _chessPos.WhiteToMove != _chessWeAreWhite;
                                string endText = threats.GameState == "checkmate"
                                    ? (weWon ? "Checkmate! I won the chess game." : "Checkmate — opponent won this game.")
                                    : $"Game over: {threats.GameState}.";
                                _labels?.Say(endText, anchor: "top_right", style: "pill", labelId: "CHESS_PLAN", ttlSec: 12, targetHwnd: activeHwnd, emitTranscript: false);
                                onStatus(new(HudState.Done, endText, endText, currentSnap.WindowTitle, "CHESS", stepCounter));
                                _sessionMemory?.RecordTurn(goal, endText, lastTargetProcess, activeHwnd);
                                TranscriptEvent?.Invoke("assistant", endText);
                                return new(true, endText, _lastTrace.ToArray(), TargetProcess: lastTargetProcess, Timings: timingLog.ToArray(), Goal: goal);
                            }

                            // Verified directly from screen that it is still the opponent's turn — watch cleanly without guessing!
                            if (_chessPos.WhiteToMove != _chessWeAreWhite || syncOutcome == ChessSyncOutcome.OpponentHasNotMoved)
                            {
                                onStatus(new(HudState.Acting, "Watching opponent…", "Verified on screen — waiting for their move", currentSnap.WindowTitle, "CHESS", Math.Max(1, stepCounter + 1), unlimited ? null : maxTurns));
                                _labels?.Say("Watching opponent's move…", anchor: "top_right", style: "pill", labelId: "CHESS_PLAN", ttlSec: 10, targetHwnd: activeHwnd, emitTranscript: false);
                                await WaitForOpponentTurnAsync(activeHwnd, freshSig, 14_000, cancellation).ConfigureAwait(false);
                                // Always re-read the real screen image on the next turn (whether pixels changed or timeout hit)!
                                _chessNeedsFenSync = true;
                                _chessScreenVerifiedForTurn = false;
                                windowChangedForVision = true;
                                continue;
                            }

                            // Verified our turn! Compute strong tactical candidates + threats for the TRUE screen board.
                            onStatus(new(HudState.Thinking, "Analyzing position…",
                                _lastOppMoveSan is not null ? $"Verified {_lastOppMoveSan} on screen — calculating reply" : "Evaluating best legal moves",
                                currentSnap.WindowTitle, "CHESS", Math.Max(1, stepCounter + 1), unlimited ? null : maxTurns));
                            _lastChessCandidates = _chessPos.SearchTopMoves(maxDepth: 5, budgetMs: 750, topN: 3, recentPosKeys: _chessRecentPositions);
                            string sideLabel = _chessWeAreWhite ? "White" : "Black";
                            chessTurnContext = det.FormatPromptContext(sideLabel, _lastChessChangedSquares, _chessMoveHistory, cdpChessHint) +
                                               "\n\n" + _chessPos.FormatTacticalBriefing(_chessWeAreWhite, _lastOppMoveSan, _lastChessCandidates, threats);
                        }
                        else
                        {
                            string sideLabel = _chessWeAreWhite ? "White" : "Black";
                            chessTurnContext = det.FormatPromptContext(sideLabel, _lastChessChangedSquares, _chessMoveHistory, cdpChessHint);
                        }

                        if (turnModel.IsRemote)
                        {
                            turnThinking = ThinkingLevel.Low;
                            turnMaxTokens = 900;
                        }
                    }
                    else
                    {
                        // Lobby, popup, or game-over screen — attach clean full-window capture without UIA boxes over prior board area
                        if (turnModel.Vision)
                        {
                            somPng = _ocr.Capture.CaptureSetOfMarkPng(
                                activeHwnd, currentSnap.Elements,
                                maxDimension: turnModel.IsRemote ? 1280 : 896,
                                maxBoxes: 80,
                                suppressBoxesInRect: _activeChessBoard?.BoardRect,
                                usePng: true);
                        }
                        if (!string.IsNullOrWhiteSpace(cdpChessHint))
                            chessTurnContext = cdpChessHint;
                    }
                }
                else if (wantVision)
                {
                    bool isVis = SmartHarness.IsVisualTaskGoal(goal, currentSnap.WindowTitle, currentSnap.CdpUrl);
                    int maxDim = turnModel.IsRemote ? (isVis ? 1280 : 1024) : 896;
                    somPng = _ocr.Capture.CaptureSetOfMarkPng(
                        activeHwnd, currentSnap.Elements,
                        maxDimension: maxDim,
                        maxBoxes: 80,
                        jpegQuality: isVis ? 88L : 78L);
                }

                if (!string.IsNullOrWhiteSpace(chessTurnContext) && messages.Count > 0 && messages[^1].Role == "user" &&
                    messages[^1].Content is string curLastUser &&
                    !curLastUser.Contains("CHESS BOARD DETECTED:", StringComparison.Ordinal) &&
                    !curLastUser.Contains("VERIFIED BOARD STATE (FEN):", StringComparison.Ordinal))
                {
                    messages[^1] = ("user", curLastUser + "\n\n" + chessTurnContext);
                }

                var turnSw = Stopwatch.StartNew();
                string rawJson;
                InferenceTimings? timings;
                using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                lock (_turnCtsLock) _activeTurnCts = turnCts;
                try
                {
                    (rawJson, timings, _) = await _planner.PlanNextBatchAsync(
                        turnModel, messages, cpuOnly, qwenReasoning, turn,
                        Math.Max(1, stepCounter + 1), unlimited ? null : maxTurns,
                        currentSnap.WindowTitle, badge,
                        timingLog.Count > 0 ? timingLog[^1].TotalMs : null,
                        escalated, onStatus, turnCts.Token, optionalImagePng: somPng,
                        thinkingOverride: turnThinking, maxTokensOverride: turnMaxTokens).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && _abortBatch)
                {
                    // Live mid-turn user redirect! Drain corrections and immediately re-plan without wasting a turn.
                    var steeredNotes = new List<string>();
                    while (_steeringQueue.TryDequeue(out string? sc))
                        steeredNotes.Add(sc);
                    _abortBatch = false;
                    if (steeredNotes.Count > 0)
                        messages.Add(("user", "LIVE USER REDIRECT (apply immediately): " + string.Join(" | ", steeredNotes)));
                    turn--;
                    continue;
                }
                finally
                {
                    lock (_turnCtsLock)
                    {
                        if (ReferenceEquals(_activeTurnCts, turnCts))
                            _activeTurnCts = null;
                    }
                }
                windowChangedForVision = false;
                lastStepFailedForVision = false;

                if (timings is not null)
                    timingLog.Add(timings);

                string? turnThought = ComputerUseSchema.ParseThought(rawJson);
                if (!string.IsNullOrWhiteSpace(turnThought))
                {
                    string shortThought = TrimCaption(turnThought, 120);
                    onStatus(new(HudState.Acting, isChessGoal ? "Thinking ahead…" : "Planning next steps…", shortThought,
                        currentSnap.WindowTitle, badge, Math.Max(1, stepCounter + 1), unlimited ? null : maxTurns));
                    if (isChessGoal)
                        _labels?.Say(TrimCaption(turnThought, 108), anchor: "top_right", style: "pill", labelId: "CHESS_PLAN", ttlSec: 8, targetHwnd: activeHwnd, emitTranscript: false);
                }

                ComputerUseAction[] batch = SkillCompiler.CoalesceBatch(
                    ComputerUseSchema.ParseActionBatch(rawJson), _refs, currentSnap.ProcessName);
                if (batch.Length == 0)
                {
                    consecutiveInvalidJson++;
                    try
                    {
                        string diagDir = Path.Combine(AppPaths.Discover().Data, "logs");
                        Directory.CreateDirectory(diagDir);
                        string snippet = PrivacyRedactor.RedactSecrets(TrimCaption(rawJson.ReplaceLineEndings(" "), 380));
                        File.AppendAllText(Path.Combine(diagDir, "cu-errors.log"),
                            $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] [{turnModel.DisplayName}] InvalidActionJson ({consecutiveInvalidJson}) | {snippet}{Environment.NewLine}");
                    }
                    catch { }
                    if (consecutiveInvalidJson >= 4)
                    {
                        string invMsg = $"Stopped because {turnModel.DisplayName} returned invalid action JSON {consecutiveInvalidJson} times in a row.";
                        onStatus(new(HudState.Error, "Invalid model output", invMsg, currentSnap.WindowTitle, badge, stepCounter));
                        return new(false, invMsg, _lastTrace.ToArray(), TargetProcess: lastTargetProcess, Timings: timingLog.ToArray(), Goal: goal);
                    }
                    messages.Add(("assistant", TrimCaption(rawJson, 240)));
                    messages.Add(("user", "Invalid JSON. Reply ONLY {\"steps\":[{\"tool\":\"interact\",\"id\":\"1\",\"op\":\"click\"}]}."));
                    continue;
                }
                consecutiveInvalidJson = 0;

                messages.Add(("assistant", rawJson));
                _abortBatch = false;
                nint hwndBeforeBatch = activeHwnd;
                bool isVisualGoal = SmartHarness.IsVisualTaskGoal(goal, currentSnap.WindowTitle, currentSnap.CdpUrl);
                bool batchHasGameKey = batch.Any(a => a.Action is "keys" or "hotkey" && IsDirectionalOrGameKey(a.Keys));
                bool batchHasBoardAction = batch.Any(a => a.Action == "board" || (isChessGoal && a.Action is "click_at" or "drag_at"));
                bool trackVisualDiff = activeHwnd != 0 && !batchHasBoardAction && (isVisualGoal || batchHasGameKey ||
                    (CdpBridge.IsBrowserProcess(currentSnap.ProcessName) && batch.Any(a => a.Action is "keys" or "hotkey" or "interact")));
                byte[]? visBefore = trackVisualDiff ? _ocr.Capture.CaptureVisualSignature(activeHwnd) : null;

                bool turnInjectionDetected = sawUntrustedInjection || PrivacyRedactor.LooksLikePromptInjection(currentSnap.FormattedSkeleton);
                var batchCtx = new BatchExecutionContext(
                    goal, goal.ToLowerInvariant(), settings, unlimited, maxTurns, badge,
                    activeHwnd, currentSnap, lastTargetProcess, walkthroughStarted, labelPlaced,
                    stepCounter, activeProfile, missingRequiredFields, now, cpuOnly, model,
                    vocaelaGrounder, timingLog, _lastTrace, onStatus, requestApproval, onAnnotate,
                    requestScopedApproval, scopedApprovedApps, turnInjectionDetected);

                BatchExecutionResult batchRes = await _executor.ExecuteBatchAsync(batch, batchCtx, recovery, turnSw, cancellation).ConfigureAwait(false);
                activeHwnd = batchRes.ActiveHwnd;
                lastTargetProcess = batchRes.LastTargetProcess;
                walkthroughStarted = batchRes.WalkthroughStarted;
                labelPlaced = batchRes.LabelPlaced;
                stepCounter = batchRes.StepCounter;
                goal = batchRes.Goal;

                if (batchRes.Terminal && batchRes.TerminalResult is { } term)
                {
                    if (term.Succeeded)
                    {
                        runSw.Stop();
                        _liveMemory?.RecordUtterance("assistant", term.Summary);
                        _sessionMemory?.RecordTurn(goal, term.Summary, lastTargetProcess, activeHwnd);
                        TranscriptEvent?.Invoke("assistant", term.Summary);
                        return term;
                    }
                    else if (batch.Any(a => a.Action == "ask") && !term.Interrupted)
                    {
                        TranscriptEvent?.Invoke("assistant", term.Summary);
                    }
                    return term;
                }

                // Single-close safety guard: never cascade-close newly exposed background windows after closing the target!
                bool batchClosedWindow = batch.Any(a =>
                    (a.Action == "app" && string.Equals(a.Op, "close", StringComparison.OrdinalIgnoreCase)) ||
                    (a.Action is "keys" or "hotkey" && string.Equals(a.Keys?.Trim(), "alt+f4", StringComparison.OrdinalIgnoreCase)));
                if (batchClosedWindow)
                {
                    string gl = goal.ToLowerInvariant();
                    bool wantsMultiple = gl.Contains(" all ") || gl.StartsWith("close all", StringComparison.Ordinal) ||
                                         gl.Contains("everything") || gl.Contains(" and ") || gl.Contains(',');
                    bool closeOk = _lastTrace.TakeLast(batch.Length).Any(t => t.Succeeded &&
                        ((t.Action.Action == "app" && string.Equals(t.Action.Op, "close", StringComparison.OrdinalIgnoreCase)) ||
                         (t.Action.Action is "keys" or "hotkey" && string.Equals(t.Action.Keys?.Trim(), "alt+f4", StringComparison.OrdinalIgnoreCase))));
                    if (!wantsMultiple && closeOk)
                    {
                        string closedObs = _lastTrace.Last(t => t.Succeeded).Observation;
                        string doneMsg = string.IsNullOrWhiteSpace(closedObs) ? "Closed window." : closedObs;
                        onStatus(new(HudState.Done, doneMsg, doneMsg, GroundingBadge: "WIN"));
                        return new(true, doneMsg, _lastTrace.ToArray(), TargetProcess: lastTargetProcess, Timings: timingLog.ToArray(), Goal: goal);
                    }
                }

                string? extraHint = batchRes.ExtraHint;
                string deltaText = "";
                bool uiChanged = false;
                bool batchWaitingOpponent = batchHasBoardAction && _lastTrace.Count > 0 &&
                    _lastTrace[^1].Action.Action == "board" &&
                    (_lastTrace[^1].Observation.Contains("Opponent moved", StringComparison.OrdinalIgnoreCase) ||
                     _lastTrace[^1].Observation.Contains("Board updated", StringComparison.OrdinalIgnoreCase) ||
                     _lastTrace[^1].Observation.Contains("reading screen", StringComparison.OrdinalIgnoreCase) ||
                     _lastTrace[^1].Observation.Contains("Waiting", StringComparison.OrdinalIgnoreCase) ||
                     _lastTrace[^1].Observation.Contains("not moved yet", StringComparison.OrdinalIgnoreCase));
                bool boardUiChanged = false;
                if (batchWaitingOpponent)
                {
                    boardUiChanged = true;
                    uiChanged = true;
                    windowChangedForVision = true;
                }
                else if (batchHasBoardAction && _lastTrace.Count > 0 && _lastTrace[^1].Succeeded)
                {
                    boardUiChanged = true;
                    uiChanged = true;
                    windowChangedForVision = true;
                }
                if (batchRes.AnyStateChange || activeHwnd != hwndBeforeBatch)
                {
                    if (batchHasGameKey && activeHwnd != 0)
                        await Task.Delay(65, cancellation).ConfigureAwait(false);

                    StateDelta delta = _uia.ComputeDelta(activeHwnd);
                    uiChanged = boardUiChanged || delta.HasChanges;
                    windowChangedForVision = boardUiChanged || delta.WindowChanged || activeHwnd != hwndBeforeBatch;

                    if (visBefore is not null && activeHwnd == hwndBeforeBatch)
                    {
                        byte[]? visAfter = _ocr.Capture.CaptureVisualSignature(activeHwnd);
                        double visDiff = ScreenCaptureEngine.ComputeVisualDiffFraction(visBefore, visAfter, lumaThreshold: 10);
                        if (visDiff >= 0.008)
                        {
                            uiChanged = true;
                            windowChangedForVision = true;
                            string visToken = ScreenCaptureEngine.ComputeVisualBucketToken(visAfter);
                            if (visToken.Length > 0)
                                recovery.UpdateLastVisualMarker(visToken);
                            if (!delta.HasChanges || isVisualGoal)
                                deltaText = $"[VISUAL CHANGE: {visDiff * 100:0.0}% of window updated{(turnModel.Vision ? " — inspect the attached screenshot for the new state" : "")}]";
                        }
                        else if (batchHasGameKey && !delta.HasChanges)
                        {
                            extraHint ??= "NO VISUAL CHANGE after key press — the game board/canvas may not have keyboard focus yet (or that direction is blocked). Click inside the game board once, or try a different arrow direction.";
                        }
                    }

                    if (delta.WindowChanged && delta.Snapshot is { } freshSnap)
                    {
                        currentSnap = await EnrichSnapshotAsync(freshSnap, settings, forceOcr: false, cancellation: cancellation, maxBudgetChars: budgetChars).ConfigureAwait(false);
                        _liveMemory?.ObserveSnapshot(currentSnap);
                        lastTargetProcess = currentSnap.ProcessName;
                        deltaText = currentSnap.FormattedSkeleton;
                        recovery.TriedHardwareFallback = false;
                        if (ContainsHumanCheck($"{currentSnap.WindowTitle}\n{currentSnap.FormattedSkeleton}"))
                        {
                            string? hcReply = await HandOffHumanCheckAsync(activeHwnd, currentSnap.WindowTitle, onStatus, cancellation).ConfigureAwait(false);
                            if (hcReply is null)
                                return new(false, "Paused for human check.", _lastTrace.ToArray(), TargetProcess: lastTargetProcess, Timings: timingLog.ToArray(), Goal: goal);
                            currentSnap = await GroundAsync(activeHwnd, settings, resetRefs: true, cancellation: cancellation, maxBudgetChars: budgetChars).ConfigureAwait(false);
                            deltaText = currentSnap.FormattedSkeleton;
                            extraHint = $"User completed human check (\"{hcReply}\"). Continue.";
                        }
                    }
                    else if ((currentSnap.IsSparseTree || currentSnap.OcrTriggered) && settings.AutoOcrFallback && _ocr.IsAvailable && string.IsNullOrEmpty(deltaText))
                    {
                        string prev = currentSnap.FormattedSkeleton;
                        currentSnap = await EnrichSnapshotAsync(delta.Snapshot ?? currentSnap, settings, forceOcr: true, cancellation: cancellation, maxBudgetChars: budgetChars).ConfigureAwait(false);
                        uiChanged = !string.Equals(prev, currentSnap.FormattedSkeleton, StringComparison.Ordinal);
                        deltaText = uiChanged ? currentSnap.FormattedSkeleton : "NO CHANGE.";
                    }
                    else if (string.IsNullOrEmpty(deltaText))
                    {
                        if (delta.Snapshot is not null) currentSnap = delta.Snapshot;
                        deltaText = delta.FormattedDelta;
                    }
                    else if (delta.Snapshot is not null)
                    {
                        currentSnap = delta.Snapshot;
                    }
                }
                lastStepFailedForVision = _lastTrace.Count > 0 && !_lastTrace[^1].Succeeded;

                if (uiChanged || !batchRes.AnyStateChange)
                {
                    recovery.ConsecutiveNoChange = 0;
                    recovery.TriedHardwareFallback = false;
                }
                else if (batchRes.LastActionWasLoading)
                {
                    await Task.Delay(1200, cancellation).ConfigureAwait(false);
                    extraHint ??= "The app is still loading. Call os(op=\"wait\", target=\"1500\") — do NOT call app(op=\"open\") again.";
                }
                else if (batchRes.AnyExecuted)
                {
                    recovery.ConsecutiveNoChange++;
                    if (recovery.ConsecutiveNoChange >= 8)
                        return new(false, "Paused after 8 consecutive steps with no visible UI progress.", _lastTrace.ToArray(), TargetProcess: lastTargetProcess, Timings: timingLog.ToArray(), Goal: goal);
                    if (recovery.ConsecutiveNoChange == 2)
                    {
                        recovery.TriedHardwareFallback = true;
                        recovery.RequestEscalation("2 consecutive steps with no UI progress");
                        currentSnap = await GroundAsync(activeHwnd, settings, forceOcr: true, resetRefs: false, cancellation: cancellation).ConfigureAwait(false);
                        deltaText = currentSnap.FormattedSkeleton;
                        extraHint = "Switched to hardware clicks + OCR refresh. Retry with a fresh [id] or find_act.";
                    }
                }

                var nextUser = new StringBuilder();
                nextUser.AppendLine(string.Join("\n", batchRes.Observations));
                while (_steeringQueue.TryDequeue(out string? steer))
                    nextUser.AppendLine($"USER CORRECTION: {steer}");
                string labelsNow = _labels?.FormatActiveLabelsSummary() ?? "";
                if (!string.IsNullOrEmpty(labelsNow))
                    nextUser.AppendLine($"ACTIVE OVERLAYS (already visible — do not recreate): {labelsNow}");
                string wtNow = _getWalkthroughStatus?.Invoke() ?? "";
                if (!string.IsNullOrEmpty(wtNow))
                    nextUser.AppendLine(wtNow);
                string focusNote = SmartHarness.BuildFocusedElementNote(_refs, activeHwnd);
                if (!string.IsNullOrEmpty(focusNote))
                    nextUser.AppendLine(focusNote);
                if (!isBoardGoal && SkillCompiler.DetectRepeatedIntraTaskPattern(_lastTrace, out string repSig, out int repLen, out int repCount))
                    nextUser.AppendLine($"GROUP TIP: You repeated [{repSig}] ({repLen} steps × {repCount}). Call macro(op=\"save\", target=\"loop\", amount={repLen}) then macro(op=\"run\", target=\"loop\", amount=<remaining>) to repeat with 0 AI turns!");
                if (!isBoardGoal && _inTaskMacros.HasSteps &&
                    (goalLower.Contains("repeat") || goalLower.Contains("each") || goalLower.Contains("all ") || goalLower.Contains("more ") || _inTaskMacros.MacroCount > 0))
                {
                    string macroBlock = _inTaskMacros.FormatForPrompt();
                    if (!string.IsNullOrEmpty(macroBlock))
                        nextUser.AppendLine(macroBlock);
                }
                if (!string.IsNullOrWhiteSpace(extraHint))
                    nextUser.AppendLine($"HINT: {extraHint}");
                if (!string.IsNullOrWhiteSpace(deltaText))
                {
                    sawUntrustedInjection |= PrivacyRedactor.LooksLikePromptInjection(deltaText);
                    nextUser.AppendLine(PrivacyRedactor.WrapUntrustedData("screen_delta", deltaText));
                }

                messages.Add(("user", nextUser.ToString().TrimEnd()));
                CompactConversationMessages(messages, isChessGoal, _lastTrace, _chessMoveHistory);
            }

            string limitSummary = BuildTurnLimitSummary(maxTurns, unlimited, _lastTrace);
            return new(false, limitSummary, _lastTrace.ToArray(), TargetProcess: lastTargetProcess, Timings: timingLog.ToArray(), Goal: goal);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return BuildHonestCancelResult(goal, lastTargetProcess, currentSnap.WindowTitle, timingLog, onStatus);
        }
        catch (OperationCanceledException)
        {
            ActionActuator.ReleaseAllModifiers();
            const string msg = "A step timed out internally — the task was not stopped by you. Please retry.";
            onStatus(new(HudState.Error, "Step timed out", msg, currentSnap.WindowTitle));
            return new(false, msg, _lastTrace.ToArray(), Interrupted: false, TargetProcess: lastTargetProcess, Timings: timingLog.ToArray(), Goal: goal);
        }
        finally
        {
            _activeOnAnnotate = null;
            _activeOnStatus = null;
            _inMacroReplay = false;
            _undoStack?.CommitRun();
            _uia.StopWatching();
        }
    }

    private AgentRunResult BuildHonestCancelResult(
        string goal, string? targetProcess, string? windowTitle, List<InferenceTimings> timingLog, Action<HudStatusUpdate> onStatus)
    {
        ActionActuator.ReleaseAllModifiers();
        InterruptEvent? irq = GetLastInterrupt?.Invoke();
        string reason = irq is not null && !string.IsNullOrWhiteSpace(irq.Detail)
            ? $"Stopped ({irq.Reason}: {irq.Detail})"
            : "Stopped by user.";
        onStatus(new(HudState.Interrupted, "Stopped", irq?.Detail ?? "User interrupted execution.", windowTitle));
        return new(false, reason, _lastTrace.ToArray(), Interrupted: true, TargetProcess: targetProcess, Timings: timingLog.ToArray(), Goal: goal);
    }

    private async Task<(nint ActiveHwnd, int StepCounter)> HandleQrOrLensPrepassAsync(
        string goalLower, bool wantsLens, nint activeHwnd, int stepCounter,
        List<string> extraContext, Action<HudStatusUpdate> onStatus, CancellationToken cancellation)
    {
        onStatus(new(HudState.Thinking, wantsLens ? "Capturing for Google Lens…" : "Scanning QR code…", GroundingBadge: "QR"));
        QrDecodeResult[] qrs = await ScreenVisionAndQr.ScanQrCodesAsync(_ocr.Capture, activeHwnd, null, cancellation).ConfigureAwait(false);
        if (qrs.Length > 0)
        {
            QrDecodeResult qr = qrs[0];
            string summary = string.Join("\n", qrs.Select((q, idx) => $"  {idx + 1}. [{q.Format}] {q.Text} at {q.ScreenBounds.ToCompactString()}"));
            extraContext.Add($"AUTO-SCANNED QR CODE(S) ON SCREEN:\n{summary}");
            stepCounter++;
            _lastTrace.Add(new(stepCounter, new("see", Op: "qr"), true, $"Decoded QR: {qr.Text}", false, DateTimeOffset.UtcNow));

            bool wantsVisitOrFill = qr.IsUrl && (goalLower.Contains("open") || goalLower.Contains("visit") || goalLower.Contains("fill") || goalLower.Contains("form") || goalLower.Contains("go to"));
            if (wantsLens && !wantsVisitOrFill)
            {
                onStatus(new(HudState.Acting, "Opening Google Lens…", null, GroundingBadge: "LENS"));
                var lensRes = await ScreenVisionAndQr.OpenGoogleLensAsync(_ocr.Capture, _os, _actuator, activeHwnd, qr.ScreenBounds, cancellation).ConfigureAwait(false);
                stepCounter++;
                _lastTrace.Add(new(stepCounter, new("see", Op: "lens"), lensRes.Succeeded, lensRes.Message, true, DateTimeOffset.UtcNow));
                nint bw = OsFastPath.FindBrowserWindow();
                if (bw != 0) activeHwnd = bw;
                extraContext.Add(lensRes.Message);
            }
            else if (wantsLens)
            {
                await ScreenVisionAndQr.CopyRegionToClipboardAsync(_ocr.Capture, activeHwnd, qr.ScreenBounds, padding: 28, cancellation: cancellation).ConfigureAwait(false);
                extraContext.Add("Cropped QR image has also been copied to the Windows clipboard.");
            }

            if (wantsVisitOrFill)
            {
                onStatus(new(HudState.Acting, "Opening QR link…", qr.Text, GroundingBadge: "QR→WEB"));
                var navRes = await OpenUrlAndFollowBrowserAsync(qr.Text, activeHwnd, cancellation).ConfigureAwait(false);
                if (navRes.BrowserHwnd != 0) activeHwnd = navRes.BrowserHwnd;
                stepCounter++;
                _lastTrace.Add(new(stepCounter, new("web", Op: "go", Target: qr.Text), navRes.Result.Succeeded, navRes.Result.Message, true, DateTimeOffset.UtcNow));
                if (goalLower.Contains("form") || qr.Text.Contains("forms", StringComparison.OrdinalIgnoreCase))
                {
                    await Task.Delay(1200, cancellation).ConfigureAwait(false);
                    extraContext.Add("Opened QR URL in browser. Inspect form fields below (call web(op=\"forms\") if still loading).");
                }
            }
        }
        else if (wantsLens)
        {
            onStatus(new(HudState.Acting, "Opening Google Lens…", null, GroundingBadge: "LENS"));
            var lensRes = await ScreenVisionAndQr.OpenGoogleLensAsync(_ocr.Capture, _os, _actuator, activeHwnd, null, cancellation).ConfigureAwait(false);
            stepCounter++;
            _lastTrace.Add(new(stepCounter, new("see", Op: "lens"), lensRes.Succeeded, lensRes.Message, true, DateTimeOffset.UtcNow));
            nint bw = OsFastPath.FindBrowserWindow();
            if (bw != 0) activeHwnd = bw;
            extraContext.Add(lensRes.Message);
        }
        else
        {
            extraContext.Add("AUTO-QR SCAN: No QR code decoded on initial screen. Try see(op=\"lens\"), scrolling to reveal the QR code, or see(op=\"vision\").");
        }
        return (activeHwnd, stepCounter);
    }

    private async Task<AgentRunResult> CompletePureAppOpenAsync(
        string goal, string pureApp, nint activeHwnd, ToolExecutionResult preLaunchRes,
        List<InferenceTimings> timingLog, Action<HudStatusUpdate> onStatus, CancellationToken cancellation)
    {
        string prettyApp = DisplayAppName(pureApp);
        if (preLaunchRes.ExtractedData == "STATE:LOADING")
        {
            onStatus(new(HudState.Acting, $"Waiting for {prettyApp} to finish loading…", null, null, "FAST"));
            var waitEnd = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < waitEnd)
            {
                cancellation.ThrowIfCancellationRequested();
                nint found = OsFastPath.FindWindow(pureApp);
                if (found != 0 && OsFastPath.IsWindowFullyLoaded(found))
                {
                    ActionActuator.FocusOwnerWindow(found);
                    _inFlightAppLaunches.Remove(NormalizeAppKey(pureApp));
                    preLaunchRes = new(true, $"Opened {prettyApp}.", true, ExtractedData: "STATE:READY");
                    activeHwnd = found;
                    break;
                }
                await Task.Delay(250, cancellation).ConfigureAwait(false);
            }
        }

        string procName = activeHwnd != 0 ? UiaGroundingEngine.GetProcessName(activeHwnd) : "";
        if (preLaunchRes.Succeeded && preLaunchRes.ExtractedData is "STATE:READY" or "STATE:ALREADY_OPEN")
        {
            string doneMsg = preLaunchRes.ExtractedData == "STATE:ALREADY_OPEN"
                ? $"{prettyApp} is already open."
                : $"Opened {prettyApp}.";
            onStatus(new(HudState.Done, "Done", doneMsg, prettyApp, "FAST"));
            _sessionMemory?.RecordTurn(goal, doneMsg, procName, activeHwnd);
            TranscriptEvent?.Invoke("assistant", doneMsg);
            return new(true, doneMsg, _lastTrace.ToArray(), TargetProcess: procName, Timings: timingLog.ToArray(), Goal: goal);
        }

        if (preLaunchRes.ExtractedData == "STATE:LOADING")
        {
            string pendingMsg = $"{prettyApp} launch was initiated, but the window has not finished loading yet.";
            onStatus(new(HudState.Ready, $"{prettyApp} starting…", pendingMsg, prettyApp, "FAST"));
            return new(false, pendingMsg, _lastTrace.ToArray(), TargetProcess: procName, Timings: timingLog.ToArray(), Goal: goal);
        }

        onStatus(new(HudState.Error, $"Couldn't open {prettyApp}", preLaunchRes.Message, null, "FAST"));
        return new(false, preLaunchRes.Message, _lastTrace.ToArray(), TargetProcess: procName, Timings: timingLog.ToArray(), Goal: goal);
    }

    public async Task<AnnotationItem[]> BuildGuidePlanAsync(
        ModelSlot model,
        bool cpuOnly,
        InferSsdReasoning qwenReasoning,
        nint targetHwnd,
        string goal,
        ComputerUseSettings settings,
        Action<HudStatusUpdate> onStatus,
        CancellationToken cancellation)
    {
        onStatus(new(HudState.Thinking, "Reading screen for walkthrough…", GroundingBadge: "UIA3"));
        SemanticSnapshot snap = await GroundAsync(targetHwnd, settings, resetRefs: true, includeCursorTarget: true, cancellation: cancellation).ConfigureAwait(false);
        return await _planner.BuildGuidePlanAsync(model, cpuOnly, qwenReasoning, snap, _refs, goal, onStatus, cancellation).ConfigureAwait(false);
    }

    public async Task<ToolExecutionResult> ExecuteActionAsync(
        ComputerUseAction action,
        SemanticSnapshot? snap,
        bool forceHardware,
        Action<AnnotationItem>? onAnnotate,
        CancellationToken cancellation,
        ModelSlot? vocaelaGrounder = null,
        bool cpuOnly = false,
        ModelSlot? activeModel = null,
        Action<HudStatusUpdate>? onStatus = null)
    {
        nint hwnd = snap?.Hwnd ?? UiaGroundingEngine.ForegroundWindowHandle();
        // Unreferenced typing targets the focused control. Never clear or paste into a
        // different application if focus changed between grounding and execution.
        if (action.Action == "type" && string.IsNullOrWhiteSpace(action.Ref) && _actuator.Posture == ExecutionPosture.Drive)
        {
            if (hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd) ||
                UiaGroundingEngine.GetProcessName(hwnd).Equals("Nothing", StringComparison.OrdinalIgnoreCase))
                return new(false, "Focus an external text field first.", StateMayHaveChanged: false);
            if (UiaGroundingEngine.ForegroundWindowHandle() != hwnd && !_actuator.BackgroundMode)
            {
                ActionActuator.FocusOwnerWindow(hwnd);
                await Task.Delay(60, cancellation).ConfigureAwait(false);
            }
            if (UiaGroundingEngine.ForegroundWindowHandle() != hwnd)
                return new(false, "The target lost focus before typing.", StateMayHaveChanged: false);
        }
        ToolExecutionResult res = action.Action switch
        {
            "inspect_context" => new(true, "Refreshed screen map.", false,
                ExtractedData: _uia.CaptureSnapshot(hwnd, resetRefs: false).FormattedSkeleton),
            "scroll_until" => await ScrollUntilAsync(action, hwnd, cancellation).ConfigureAwait(false),
            "interact" => await ExecuteInteractAsync(action, forceHardware, cancellation).ConfigureAwait(false),
            "find_act" => await ExecuteFindActAsync(action, hwnd, forceHardware, vocaelaGrounder, cpuOnly, cancellation).ConfigureAwait(false),
            "keys" => await ExecuteKeysAsync(action, hwnd, cancellation).ConfigureAwait(false),
            "scroll" => await _actuator.ScrollAsync(action.Ref, action.Direction ?? "down", action.Amount ?? 5, cancellation).ConfigureAwait(false),
            "app" => await ExecuteAppAsync(action, hwnd, onStatus, cancellation).ConfigureAwait(false),
            "web" => await ExecuteWebAsync(action, hwnd, cancellation).ConfigureAwait(false),
            "see" => await ExecuteSeeAsync(action, hwnd, activeModel, cpuOnly, cancellation).ConfigureAwait(false),
            "say" => ExecuteSay(action, hwnd),
            "label_edit" => ExecuteLabelEdit(action, hwnd),
            "widget" => ExecuteWidget(action, hwnd),
            "draw" => ExecuteDraw(action, hwnd, onAnnotate),
            "click_at" => await ExecuteClickAtAsync(action, hwnd, cancellation).ConfigureAwait(false),
            "drag_at" => await ExecuteDragAtAsync(action, hwnd, cancellation).ConfigureAwait(false),
            "board" => await ExecuteBoardAsync(action, hwnd, cancellation).ConfigureAwait(false),
            "macro" => await ExecuteMacroAsync(action, hwnd, onStatus, cancellation).ConfigureAwait(false),
            "draw_canvas" => await _actuator.DrawCanvasClockAsync(hwnd, action.NormX ?? 500, action.NormY ?? 500,
                180, DateTime.Now, cancellation).ConfigureAwait(false),
            "checklist" => ExecuteChecklist(action, hwnd),
            "callout" => ExecuteCallout(action, hwnd),
            "clear_label" => ExecuteClearLabel(action),
            "os" => await ExecuteOsAsync(action, cancellation).ConfigureAwait(false),
            "mcp" => await ExecuteMcpAsync(action, cancellation).ConfigureAwait(false),
            "click" => await _actuator.ClickAsync(action.Ref, action.X, action.Y, "left", false, forceHardware, cancellation).ConfigureAwait(false),
            "right_click" => await _actuator.ClickAsync(action.Ref, action.X, action.Y, "right", false, true, cancellation).ConfigureAwait(false),
            "double_click" => await _actuator.ClickAsync(action.Ref, action.X, action.Y, "left", true, true, cancellation).ConfigureAwait(false),
            "type" => await _actuator.TypeAsync(action.Ref, action.Text ?? "", action.ClearFirst, action.PressEnter, forceHardware, cancellation).ConfigureAwait(false),
            "hotkey" => await ExecuteKeysAsync(action with { Keys = action.Keys }, hwnd, cancellation).ConfigureAwait(false),
            "run_os_tool" => await _os.ExecuteAsync(action.OsTool ?? action.Op ?? "", action.Arg ?? action.Target, action.Arg2 ?? action.Text,
                c => _actuator.SendHotkey(c), cancellation).ConfigureAwait(false),
            "browser_act" => await ExecuteWebAsync(action, hwnd, cancellation).ConfigureAwait(false),
            "annotate" or "guide" => ExecuteAnnotate(action, onAnnotate),
            _ => new(false, $"Unsupported tool '{action.Action}'.", StateMayHaveChanged: false),
        };
        if (!_inMacroReplay && res.Succeeded && action.Action != "macro")
        {
            SemanticElement? macroEl = !string.IsNullOrWhiteSpace(action.Ref) ? _refs.Get(action.Ref) : null;
            _inTaskMacros.RecordStep(++_currentMacroStepNo, action, macroEl, succeeded: true);
        }
        return res;
    }

    private async Task<ToolExecutionResult> ScrollUntilAsync(ComputerUseAction action, nint hwnd, CancellationToken cancellation)
    {
        string? previous = null;
        int limit = Math.Clamp(action.Amount ?? 5, 1, 10);
        for (int i = 0; i <= limit; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (hwnd == 0 || UiaGroundingEngine.ForegroundWindowHandle() != hwnd)
                return new(false, "Scroll target lost focus.");
            var snapshot = _uia.CaptureSnapshot(hwnd, resetRefs: false);
            var match = snapshot.Elements.FirstOrDefault(e => !e.IsRedacted && !e.Bounds.IsEmpty &&
                e.Name.Contains(action.Query!, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return new(true, $"Found [{match.RefId}] after {i} scrolls.", i > 0);
            if (i == limit || previous == snapshot.FormattedSkeleton) break;
            previous = snapshot.FormattedSkeleton;
            var scroll = await _actuator.ScrollAsync(action.Ref, action.Direction ?? "down", 3, cancellation).ConfigureAwait(false);
            if (!scroll.Succeeded) return scroll;
            await _uia.WaitForSettleAsync(80, 40, 300, cancellation).ConfigureAwait(false);
        }
        return new(false, "Target not found before scrolling stopped.");
    }

    private async Task<ToolExecutionResult> ExecuteInteractAsync(ComputerUseAction action, bool forceHardware, CancellationToken cancellation)
    {
        if (!string.IsNullOrWhiteSpace(action.Ref) && action.Ref.StartsWith("L", StringComparison.OrdinalIgnoreCase) &&
            action.Ref.Length <= 4 && int.TryParse(action.Ref[1..], out _) && _labels is not null)
        {
            if (!string.IsNullOrWhiteSpace(action.Text) && _labels.TryMutateNaturalCommand($"in {action.Text}"))
                return new(true, $"Updated label [{action.Ref}].", StateMayHaveChanged: false);
            return new(false, $"[{action.Ref}] is an on-screen label, not a UI element. Use say(id=\"{action.Ref}\", ...) or clear_label(id=\"{action.Ref}\").", StateMayHaveChanged: false);
        }

        string op = (action.Op ?? "click").ToLowerInvariant();
        if (op == "drag" && _activeChessBoard is not null &&
            ChessBoardVision.TryParseChessMove(action.Target ?? action.ToRef, _activeChessBoard.WhiteAtBottom) is { } algebraicMove)
        {
            nint boardHwnd = _refs.CurrentHwnd != 0 ? _refs.CurrentHwnd : UiaGroundingEngine.ForegroundWindowHandle();
            return await ExecuteBoardMoveAsync(boardHwnd, algebraicMove, cancellation).ConfigureAwait(false);
        }
        if (string.IsNullOrWhiteSpace(action.Ref) && action.X.HasValue && action.Y.HasValue)
            return await _actuator.ClickAsync(null, action.X, action.Y, op == "right" ? "right" : "left", op == "double", true, cancellation).ConfigureAwait(false);

        // Auto-repair small-model ref typos ("[54]", "e12", or label name passed in id)
        string? resolvedRef = action.Ref;
        if (!string.IsNullOrWhiteSpace(action.Ref) && _refs.Get(action.Ref) is null)
        {
            SemanticElement? repaired = SmartHarness.ResolveElementSmart(_refs, _uia, action.Ref, action.Query, action.Zone, op);
            if (repaired is not null) resolvedRef = repaired.RefId;
        }
        SemanticElement? resolvedEl = resolvedRef is not null ? _refs.Get(resolvedRef) : null;
        if (resolvedEl is not null)
            op = SmartHarness.NormalizeInteractOpForRole(op, resolvedEl.Role, action.Text ?? action.Target);
        if (resolvedEl is { Source: ElementSource.Cdp, CdpBackendNodeId: > 0 })
        {
            if (op == "click") return await _cdp.ClickRefAsync(resolvedEl.RefId, cancellation).ConfigureAwait(false);
            if (op is "fill" or "type")
                return await _cdp.FillRefAsync(resolvedEl.RefId, action.Text ?? "", action.ClearFirst, action.PressEnter, cancellation).ConfigureAwait(false);
        }
        string elProc = resolvedEl is { Hwnd: not 0 } ? UiaGroundingEngine.GetProcessName(resolvedEl.Hwnd) : "";
        bool adaptiveHw = forceHardware || (_skills?.GetAppProfile(elProc)?.ShouldPreferHardwareClick == true);

        ToolExecutionResult res = op switch
        {
            "fill" or "type" => await _actuator.TypeAsync(resolvedRef, action.Text ?? "", action.ClearFirst, action.PressEnter, adaptiveHw, cancellation).ConfigureAwait(false),
            "select" => await _actuator.SelectOptionAsync(resolvedRef, action.Text ?? action.Target ?? "", cancellation).ConfigureAwait(false),
            "hover" => await _actuator.HoverAsync(resolvedRef, action.X, action.Y, cancellation).ConfigureAwait(false),
            "drag" => await _actuator.DragAsync(resolvedRef, action.X, action.Y, action.ToRef ?? action.Target, action.EndX, action.EndY, cancellation).ConfigureAwait(false),
            "toggle" => await _actuator.ToggleAsync(resolvedRef, adaptiveHw, cancellation).ConfigureAwait(false),
            "double" => await _actuator.ClickAsync(resolvedRef, null, null, "left", true, true, cancellation).ConfigureAwait(false),
            "right" => await _actuator.ClickAsync(resolvedRef, null, null, "right", false, true, cancellation).ConfigureAwait(false),
            _ => await _actuator.ClickAsync(resolvedRef, null, null, "left", false, adaptiveHw, cancellation).ConfigureAwait(false),
        };
        if (!string.IsNullOrEmpty(elProc))
            _skills?.RecordInvokeOutcome(elProc, res.UsedHardwareFallback, res.Succeeded);
        return res;
    }

    private async Task<ToolExecutionResult> ExecuteFindActAsync(ComputerUseAction action, nint hwnd, bool forceHardware,
        ModelSlot? vocaelaGrounder, bool cpuOnly, CancellationToken cancellation)
    {
        string query = (action.Query ?? action.Target ?? "").Trim();
        if (string.IsNullOrWhiteSpace(query))
            return new(false, "find_act requires a query.", StateMayHaveChanged: false);

        bool preferEditable = action.Op is "fill" or "type" or "select";
        SemanticElement? match = SmartHarness.FindBestTyped(_uia, _refs, query, action.Zone, preferEditable)
            ?? SmartHarness.FindBestTyped(_uia, _refs, query, null, preferEditable);
        if (match is null && hwnd != 0)
        {
            // Fast re-snapshot once (newly loaded SPA/menu) before paying slow full-screen OCR latency!
            await Task.Delay(250, cancellation).ConfigureAwait(false);
            _uia.CaptureSnapshot(hwnd, resetRefs: false);
            match = SmartHarness.FindBestTyped(_uia, _refs, query, action.Zone, preferEditable)
                ?? SmartHarness.FindBestTyped(_uia, _refs, query, null, preferEditable);
        }
        if (match is null && _ocr.IsAvailable && hwnd != 0)
        {
            ScreenRect zoneRect = !string.IsNullOrWhiteSpace(action.Zone) ? _ocr.ComputeZoneBounds(hwnd, action.Zone) : ScreenRect.Empty;
            SemanticElement[] ocrNodes = await _ocr.ExtractTextElementsAsync(hwnd, 64,
                zoneRect.IsEmpty ? null : zoneRect, cancellation).ConfigureAwait(false);
            match = SmartHarness.FindBestTyped(_uia, _refs, query, action.Zone, preferEditable, ocrNodes)
                ?? SmartHarness.FindBestTyped(_uia, _refs, query, null, preferEditable, ocrNodes);
        }

        if (match is not null)
        {
            var resolved = new ComputerUseAction("interact", Ref: match.RefId, Op: action.Op ?? "click",
                Text: action.Text, ClearFirst: action.ClearFirst, PressEnter: action.PressEnter);
            return await ExecuteInteractAsync(resolved, forceHardware, cancellation).ConfigureAwait(false);
        }

        if (vocaelaGrounder is not null && hwnd != 0)
        {
            ScreenRect cropHint = !string.IsNullOrWhiteSpace(action.Zone) ? _ocr.ComputeZoneBounds(hwnd, action.Zone) : ScreenRect.Empty;
            byte[]? png = _ocr.CaptureVocaelaCropPngBytes(hwnd, cropHint.IsEmpty ? null : cropHint, out ScreenRect actualCrop, maxDimension: 960);
            if (png is { Length: > 0 } && !actualCrop.IsEmpty)
            {
                string raw = await _engine.CompleteVocaelaActionAsync(
                    vocaelaGrounder, VocaelaAdapter.SystemPrompt, $"Click {query}", png, cpuOnly, cancellation).ConfigureAwait(false);
                ComputerUseAction[] parsed = VocaelaAdapter.ParseActions(raw, actualCrop);
                ComputerUseAction? click = parsed.FirstOrDefault(a => a.X.HasValue && a.Y.HasValue);
                if (click is { X: not null, Y: not null })
                {
                    await _actuator.HardwareClickAsync(click.X.Value, click.Y.Value,
                        action.Op == "right" ? "right" : "left", action.Op == "double", cancellation,
                        $"Click {TrimCaption(query, 20)}").ConfigureAwait(false);
                    if (action.Op is "fill" or "type" && !string.IsNullOrEmpty(action.Text))
                    {
                        await Task.Delay(30, cancellation).ConfigureAwait(false);
                        await _actuator.TypeAsync(null, action.Text, action.ClearFirst, action.PressEnter, true, cancellation).ConfigureAwait(false);
                    }
                    return new(true, $"Vocaela crop-located \"{query}\" at ({click.X.Value},{click.Y.Value}).", UsedHardwareFallback: true);
                }
            }
        }

        return new(false, $"Could not find \"{query}\"{(action.Zone is not null ? $" in [{action.Zone}]" : "")}.", StateMayHaveChanged: false);
    }

    private static bool IsDirectionalOrGameKey(string? keys)
    {
        if (string.IsNullOrWhiteSpace(keys)) return false;
        if (!ActionActuator.TryMapKey(keys, out ushort vk, out _)) return false;
        return vk is 0x25 or 0x26 or 0x27 or 0x28 or 0x20 or 0x57 or 0x41 or 0x53 or 0x44 or 0x52 or 0x4E;
    }

    private async Task<ToolExecutionResult> ExecuteKeysAsync(ComputerUseAction action, nint targetHwnd, CancellationToken cancellation)
    {
        if (targetHwnd != 0 && ElementRefTable.IsWindowAlive(targetHwnd))
        {
            string proc = UiaGroundingEngine.GetProcessName(targetHwnd);
            if (!proc.Equals("Nothing", StringComparison.OrdinalIgnoreCase))
            {
                bool raised = ActionActuator.FocusOwnerWindow(targetHwnd);
                if (raised) await Task.Delay(45, cancellation).ConfigureAwait(false);
            }
        }
        ActionActuator.WaitForModifiersReleased(80);
        if (!string.IsNullOrWhiteSpace(action.Keys))
        {
            bool pressed = await _actuator.SendHotkeyAsync(action.Keys, cancellation).ConfigureAwait(false);
            if (!pressed)
                return new(false, $"Unrecognized key '{action.Keys}'. Use standard names like left, right, up, down, enter, space, ctrl+s.", StateMayHaveChanged: false);
            if (!string.IsNullOrEmpty(action.Text))
            {
                await Task.Delay(30, cancellation).ConfigureAwait(false);
                if (action.Text.Length >= 24) await _actuator.PasteWithClipboardRestoreAsync(action.Text, cancellation).ConfigureAwait(false);
                else _actuator.SendUnicodeText(action.Text, cancellation);
                if (action.PressEnter)
                {
                    await Task.Delay(20, cancellation).ConfigureAwait(false);
                    await _actuator.SendHotkeyAsync("enter", cancellation).ConfigureAwait(false);
                }
            }
            return new(true, $"Pressed {action.Keys}{(string.IsNullOrEmpty(action.Text) ? "" : " + text")}.");
        }
        if (!string.IsNullOrEmpty(action.Text))
        {
            bool editingField = targetHwnd != 0 && _refs.All().Any(e => e.Hwnd == targetHwnd && e.IsFocused && SmartHarness.IsEditableRole(e.Role));
            if (ActionActuator.IsLikelyHotkeyOrSpecialKey(action.Text) && (!editingField || !ActionActuator.IsAmbiguousWordKey(action.Text)))
            {
                bool pressed = await _actuator.SendHotkeyAsync(action.Text, cancellation).ConfigureAwait(false);
                if (pressed)
                    return new(true, $"Pressed {action.Text}.");
            }
            if (action.Text.Length >= 24) await _actuator.PasteWithClipboardRestoreAsync(action.Text, cancellation).ConfigureAwait(false);
            else _actuator.SendUnicodeText(action.Text, cancellation);
            if (action.PressEnter)
            {
                await Task.Delay(20, cancellation).ConfigureAwait(false);
                await _actuator.SendHotkeyAsync("enter", cancellation).ConfigureAwait(false);
            }
            return new(true, $"Typed {action.Text.Length} chars{(action.PressEnter ? " + Enter" : "")}.");
        }
        return new(false, "keys requires target (hotkey) or text.", StateMayHaveChanged: false);
    }

    private async Task<ToolExecutionResult> ExecuteAppAsync(ComputerUseAction action, nint currentHwnd, Action<HudStatusUpdate>? onStatus, CancellationToken cancellation)
    {
        string op = (action.Op ?? "open").ToLowerInvariant();
        string target = (action.Target ?? action.Arg ?? "").Trim();
        switch (op)
        {
            case "open" or "launch":
            {
                if (string.IsNullOrWhiteSpace(target))
                    return new(false, "Provide an app name to open.", StateMayHaveChanged: false, ExtractedData: "STATE:FAILED");
                string key = NormalizeAppKey(target);
                nint already = OsFastPath.FindWindow(target);
                if (already != 0)
                {
                    ActionActuator.FocusOwnerWindow(already);
                    bool loaded = OsFastPath.IsWindowFullyLoaded(already);
                    if (loaded) _inFlightAppLaunches.Remove(key);
                    return new(true,
                        loaded
                            ? $"Focused already-open '{target}' -> \"{UiaGroundingEngine.GetWindowTitle(already)}\" (0x{already:X}). Do not open again."
                            : $"'{target}' is already open and finishing load -> \"{UiaGroundingEngine.GetWindowTitle(already)}\".",
                        StateMayHaveChanged: true,
                        ExtractedData: loaded ? "STATE:ALREADY_OPEN" : "STATE:LOADING");
                }
                if (_inFlightAppLaunches.TryGetValue(key, out DateTimeOffset started) &&
                    (_clock() - started).TotalSeconds < 35)
                {
                    onStatus?.Invoke(new(HudState.Acting, $"Waiting for {target} to load…", null, null, "APP"));
                    var waitEnd = DateTime.UtcNow.AddSeconds(10);
                    while (DateTime.UtcNow < waitEnd)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        nint found = OsFastPath.FindWindow(target);
                        if (found != 0 && OsFastPath.IsWindowFullyLoaded(found))
                        {
                            ActionActuator.FocusOwnerWindow(found);
                            _inFlightAppLaunches.Remove(key);
                            return new(true, $"Opened '{target}' -> \"{UiaGroundingEngine.GetWindowTitle(found)}\" (0x{found:X}).",
                                StateMayHaveChanged: true, ExtractedData: "STATE:READY");
                        }
                        await Task.Delay(250, cancellation).ConfigureAwait(false);
                    }
                    return new(true, $"'{target}' launch was already initiated and is still loading — wait instead of calling app(open) again.",
                        StateMayHaveChanged: false, ExtractedData: "STATE:LOADING");
                }
                _inFlightAppLaunches[key] = _clock();
                ToolExecutionResult launched = await _os.LaunchAppAsync(target, cancellation,
                    msg => onStatus?.Invoke(new(HudState.Acting, msg, null, null, "APP"))).ConfigureAwait(false);
                if (launched.ExtractedData is "STATE:READY" or "STATE:ALREADY_OPEN" or "STATE:FAILED")
                    _inFlightAppLaunches.Remove(key);
                return launched;
            }
            case "focus" or "switch":
                return _os.FocusWindow(target);
            case "close":
            {
                string closeQuery = string.IsNullOrEmpty(target) ? $"0x{currentHwnd:X}" : target;
                nint prev = OsFastPath.FindWindow(closeQuery);
                ToolExecutionResult closed = _os.CloseWindow(closeQuery);
                if (closed.Succeeded && prev != 0)
                {
                    var end = DateTime.UtcNow.AddMilliseconds(450);
                    while (DateTime.UtcNow < end && ElementRefTable.IsWindowAlive(prev))
                        await Task.Delay(80, cancellation).ConfigureAwait(false);
                    bool gone = !ElementRefTable.IsWindowAlive(prev);
                    return closed with { ExtractedData = gone ? "STATE:CLOSED" : "STATE:CLOSE_PENDING" };
                }
                return closed;
            }
            case "snap":
                _undoStack?.SnapshotWindowBeforeMove(currentHwnd);
                return _os.SnapWindow(string.IsNullOrEmpty(target) ? "maximize" : target, null);
            case "list":
                return _os.ListWindows();
            default:
                return new(false, $"Unknown app op '{op}'. Use open|focus|close|snap|list.", StateMayHaveChanged: false);
        }
    }

    private async Task<ToolExecutionResult> ExecuteSeeAsync(ComputerUseAction action, nint hwnd, ModelSlot? activeModel,
        bool cpuOnly, CancellationToken cancellation)
    {
        string op = (action.Op ?? "ocr").ToLowerInvariant();
        SemanticElement? el = !string.IsNullOrWhiteSpace(action.Ref) ? _refs.Get(action.Ref) : null;
        ScreenRect crop = el is { Bounds.IsEmpty: false } ? el.Bounds
            : !string.IsNullOrWhiteSpace(action.Zone) ? _ocr.ComputeZoneBounds(hwnd, action.Zone)
            : ScreenRect.Empty;

        switch (op)
        {
            case "qr":
            {
                QrDecodeResult[] qrs = await ScreenVisionAndQr.ScanQrCodesAsync(_ocr.Capture, hwnd,
                    crop.IsEmpty ? null : crop, cancellation).ConfigureAwait(false);
                if (qrs.Length == 0)
                    return new(false, "No QR code or barcode detected on screen. Scroll/zoom to reveal it or try see(op=\"lens\").", StateMayHaveChanged: false);
                string data = string.Join("\n", qrs.Select((q, i) => $"{i + 1}. [{q.Format}] {q.Text} at {q.ScreenBounds.ToCompactString()}"));
                return new(true, $"Decoded {qrs.Length} QR/barcode(s).", StateMayHaveChanged: false, ExtractedData: data);
            }
            case "ocr":
            {
                var nodes = await _ocr.ExtractTextElementsAsync(hwnd, 80, crop.IsEmpty ? null : crop, cancellation).ConfigureAwait(false);
                string text = string.Join("\n", nodes.Select(n => n.FormatCompactLine()));
                return new(nodes.Length > 0, $"OCR extracted {nodes.Length} text items.", StateMayHaveChanged: false, ExtractedData: text);
            }
            case "copy_region":
            {
                if (action.CaptureWithOverlays && _labels is not null)
                {
                    byte[]? compPng = _labels.CaptureCompositePng(crop.IsEmpty ? null : crop, hwnd);
                    if (compPng is { Length: > 0 })
                    {
                        string outPath = Path.Combine(Path.GetTempPath(), $"nothing-overlay-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.png");
                        await File.WriteAllBytesAsync(outPath, compPng, cancellation).ConfigureAwait(false);
                        if (_sessionMemory is not null) _sessionMemory.LastCapturePath = outPath;
                        return new(true, $"Captured screenshot with active overlays ({compPng.Length / 1024} KB).", StateMayHaveChanged: false, ExtractedData: $"Saved copy: {outPath}");
                    }
                }
                var (ok, rect, path) = await ScreenVisionAndQr.CopyRegionToClipboardAsync(_ocr.Capture, hwnd,
                    crop.IsEmpty ? null : crop, saveTempFile: true, padding: 16, cancellation: cancellation).ConfigureAwait(false);
                if (ok && !string.IsNullOrWhiteSpace(path) && _sessionMemory is not null)
                    _sessionMemory.LastCapturePath = path;
                return ok
                    ? new(true, $"Copied screenshot region {rect.ToCompactString()} to clipboard.", StateMayHaveChanged: false, ExtractedData: path is not null ? $"Saved copy: {path}" : null)
                    : new(false, "Failed to capture region to clipboard.", StateMayHaveChanged: false);
            }
            case "lens":
                return await ScreenVisionAndQr.OpenGoogleLensAsync(_ocr.Capture, _os, _actuator, hwnd,
                    crop.IsEmpty ? null : crop, cancellation).ConfigureAwait(false);
            case "full_screen":
                return _os.ListWindows();
            case "vision":
            {
                ModelSlot? vis = activeModel is { Vision: true } ? activeModel : _getVisionModel?.Invoke();
                if (vis is null)
                    return new(false, "No vision model configured. Use see(op=\"ocr\") or see(op=\"qr\"), or pick a Vision QA model in Settings.", StateMayHaveChanged: false);
                byte[]? png = _ocr.CaptureTargetPngBytes(hwnd, crop.IsEmpty ? null : crop, maxDimension: 1024);
                if (png is null || png.Length == 0)
                    return new(false, "Could not capture screen for vision inspection.", StateMayHaveChanged: false);
                string question = string.IsNullOrWhiteSpace(action.Text) ? "Describe what is visible on screen, focusing on interactive controls and any important text or images." : action.Text;
                string answer = await _engine.CompleteStructuredAsync(vis,
                    "Describe concisely and accurately what is shown in the image. Answer the question directly. Redact any passwords or private codes.",
                    question, null, cpuOnly, 360, 0.15, _ => { }, cancellation, optionalImagePng: png, allowThinking: false).ConfigureAwait(false);
                return new(true, $"Inspected screen visually ({vis.DisplayName}).", StateMayHaveChanged: false, ExtractedData: PrivacyRedactor.RedactSecrets(answer.Trim()));
            }
            case "webcam":
            {
                if (!_enableWebcamVision)
                    return new(false, "Webcam vision is disabled in Computer Use settings.", StateMayHaveChanged: false);
                ModelSlot? vis = activeModel is { Vision: true } && !VocaelaAdapter.IsVocaelaModel(activeModel) ? activeModel : _getVisionModel?.Invoke();
                if (vis is null)
                    return new(false, "No vision model configured. Pick a Vision QA model (e.g. Qwen3.5-2B) in Settings.", StateMayHaveChanged: false);
                (byte[]? png, string? capErr) = await ScreenVisionAndQr.CaptureWebcamFramePngAsync(768, cancellation).ConfigureAwait(false);
                if (png is null || png.Length == 0)
                    return new(false, capErr ?? "Could not capture webcam frame.", StateMayHaveChanged: false);
                try
                {
                    string question = string.IsNullOrWhiteSpace(action.Text) ? "Describe briefly what you see through the webcam." : action.Text;
                    string answer = await _engine.CompleteStructuredAsync(vis,
                        "You are looking through the user's laptop webcam at one fresh frame. Answer naturally and concisely in 1-2 short sentences. If dark or covered, say so honestly.",
                        question, null, cpuOnly, 180, 0.2, _ => { }, cancellation, optionalImagePng: png, allowThinking: false).ConfigureAwait(false);
                    return new(true, $"Inspected webcam frame ({vis.DisplayName}).", StateMayHaveChanged: false, ExtractedData: PrivacyRedactor.RedactSecrets(answer.Trim()));
                }
                finally { Array.Clear(png, 0, png.Length); }
            }
            default:
                return new(false, $"Unknown see op '{op}'. Use qr|ocr|vision|webcam|copy_region|lens|full_screen.", StateMayHaveChanged: false);
        }
    }

    private async Task<(ToolExecutionResult Result, nint BrowserHwnd)> OpenUrlAndFollowBrowserAsync(string url, nint currentHwnd, CancellationToken cancellation)
    {
        url = SmartHarness.ResolveSmartUrl(url);
        if (string.IsNullOrWhiteSpace(url))
            return (new(false, "Provide a URL or site name."), currentHwnd);

        // Enforce persistent user preference (e.g. "always use WhatsApp Desktop, not WhatsApp Web")!
        string? desktopAppOverride = MatchWebToDesktopPreference(url, _sessionMemory, _activeGoalLower);
        if (desktopAppOverride is not null)
        {
            ToolExecutionResult deskRes = await _os.LaunchAppAsync(desktopAppOverride, cancellation).ConfigureAwait(false);
            if (deskRes.Succeeded)
            {
                nint deskHwnd = OsFastPath.FindWindow(desktopAppOverride);
                if (deskHwnd != 0) ActionActuator.FocusOwnerWindow(deskHwnd);
                return (new(true, $"Redirected to {desktopAppOverride} per your saved preference (instead of web version)."), deskHwnd != 0 ? deskHwnd : currentHwnd);
            }
        }

        if (_cdp.IsConnected)
            return (await _cdp.NavigateAsync(url, cancellation).ConfigureAwait(false), currentHwnd);

        string currentProc = currentHwnd != 0 ? UiaGroundingEngine.GetProcessName(currentHwnd) : "";
        if (!CdpBridge.IsBrowserProcess(currentProc))
        {
            var before = OsFastPath.SnapshotVisibleWindows();
            nint existingBrowser = OsFastPath.FindBrowserWindow();
            string prevBrowserTitle = existingBrowser != 0 ? UiaGroundingEngine.GetWindowTitle(existingBrowser) : "";

            if (!ScreenVisionAndQr.OpenUrlInDefaultBrowser(url))
                return (new(false, $"Could not open URL in default browser: {url}"), 0);

            nint found = 0;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                cancellation.ThrowIfCancellationRequested();
                await Task.Delay(120, cancellation).ConfigureAwait(false);
                nint bw = OsFastPath.FindBrowserWindow();
                if (bw != 0)
                {
                    found = bw;
                    string nowTitle = UiaGroundingEngine.GetWindowTitle(bw);
                    if (!before.Contains(bw) || !string.Equals(nowTitle, prevBrowserTitle, StringComparison.Ordinal))
                    {
                        await Task.Delay(250, cancellation).ConfigureAwait(false);
                        break;
                    }
                }
            }
            if (found != 0) ActionActuator.FocusOwnerWindow(found);
            return (new(true, $"Opened {url} in browser."), found);
        }

        ActionActuator.FocusOwnerWindow(currentHwnd);
        string oldTitle = UiaGroundingEngine.GetWindowTitle(currentHwnd);
        _actuator.SendHotkey("ctrl+l");
        await Task.Delay(50, cancellation).ConfigureAwait(false);
        await _actuator.PasteWithClipboardRestoreAsync(url, cancellation).ConfigureAwait(false);
        _actuator.SendHotkey("enter");

        var waitEnd = DateTime.UtcNow.AddSeconds(3.5);
        while (DateTime.UtcNow < waitEnd)
        {
            cancellation.ThrowIfCancellationRequested();
            await Task.Delay(120, cancellation).ConfigureAwait(false);
            if (!string.Equals(UiaGroundingEngine.GetWindowTitle(currentHwnd), oldTitle, StringComparison.Ordinal))
            {
                await Task.Delay(250, cancellation).ConfigureAwait(false);
                break;
            }
        }
        return (new(true, $"Navigated browser to {url}."), currentHwnd);
    }

    internal static string? MatchWebToDesktopPreference(string url, SessionMemory? memory, string? goalLower)
    {
        if (memory is null || string.IsNullOrWhiteSpace(url)) return null;
        string u = url.ToLowerInvariant();
        string? appKey = u.Contains("web.whatsapp.com") || u.Contains("api.whatsapp.com") || u.Contains("whatsapp.com") ? "whatsapp"
            : u.Contains("web.telegram.org") || u.Contains("t.me/") ? "telegram"
            : u.Contains("discord.com/app") || u.Contains("discord.com/channels") ? "discord"
            : u.Contains("app.slack.com") ? "slack"
            : u.Contains("open.spotify.com") ? "spotify"
            : null;
        if (appKey is not null && memory.ShouldPreferDesktop(appKey, goalLower))
            return $"{appKey} desktop";
        return null;
    }

    private async Task<ToolExecutionResult> ExtractFormsAutoAsync(nint hwnd, CancellationToken cancellation)
    {
        if (_cdp.IsConnected)
            return await _cdp.ExtractFormFieldsAsync(cancellation).ConfigureAwait(false);
        return new(true, "Extracted form fields via UIA3.", StateMayHaveChanged: false, ExtractedData: _uia.ExtractFormFieldsSummary(hwnd));
    }

    private async Task<ToolExecutionResult> ExecuteWebAsync(ComputerUseAction action, nint hwnd, CancellationToken cancellation)
    {
        string op = (action.Op ?? action.BrowserOp ?? "go").ToLowerInvariant();
        string target = (action.Target ?? action.Url ?? action.Query ?? "").Trim();

        if (op is "go" or "navigate")
        {
            if (string.IsNullOrWhiteSpace(target)) return new(false, "Provide a URL.", StateMayHaveChanged: false);
            string trimmedTarget = target.TrimEnd('/').ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(action.Text) &&
                trimmedTarget is "https://www.google.com" or "https://google.com" or "http://www.google.com" or
                    "https://www.bing.com" or "https://bing.com" or "https://duckduckgo.com")
            {
                string q = LoopRecovery.SanitizeSearchQuery(action.Text, null, "");
                if (!string.IsNullOrWhiteSpace(q))
                    target = SmartHarness.ResolveSmartUrl(q);
            }
            return (await OpenUrlAndFollowBrowserAsync(target, hwnd, cancellation).ConfigureAwait(false)).Result;
        }
        if (op is "forms")
            return await ExtractFormsAutoAsync(hwnd, cancellation).ConfigureAwait(false);
        if (op is "back" or "forward" or "new_tab" or "close_tab" or "reload" or "switch_tab")
        {
            nint bw = CdpBridge.IsBrowserProcess(UiaGroundingEngine.GetProcessName(hwnd)) ? hwnd : OsFastPath.FindBrowserWindow();
            if (bw != 0) ActionActuator.FocusOwnerWindow(bw);
            string combo = op switch
            {
                "back" => "alt+left",
                "forward" => "alt+right",
                "new_tab" => "ctrl+t",
                "close_tab" => "ctrl+w",
                "reload" => "f5",
                "switch_tab" => "ctrl+tab",
                _ => "f5",
            };
            if (!await _actuator.SendHotkeyAsync(combo, cancellation).ConfigureAwait(false))
                return new(false, "Browser shortcut failed.");
            await _uia.WaitForSettleAsync(30, 55, 350, cancellation).ConfigureAwait(false);
            return new(true, $"Browser action: {op} ({combo}).");
        }

        if (_cdp.IsConnected)
        {
            return op switch
            {
                "extract" or "extract_text" => await _cdp.ExtractTextAsync(6000, cancellation).ConfigureAwait(false),
                "click_text" or "click_ref" => !string.IsNullOrWhiteSpace(action.Ref)
                    ? await _cdp.ClickRefAsync(action.Ref, cancellation).ConfigureAwait(false)
                    : await _cdp.ClickTextAsync(target, cancellation).ConfigureAwait(false),
                "fill" or "fill_ref" => !string.IsNullOrWhiteSpace(action.Ref)
                    ? await _cdp.FillRefAsync(action.Ref, action.Text ?? "", action.ClearFirst, action.PressEnter, cancellation).ConfigureAwait(false)
                    : await _cdp.FillByTextAsync(target, action.Text ?? "", action.ClearFirst, action.PressEnter, cancellation).ConfigureAwait(false),
                "scroll" => await _cdp.ScrollAsync(action.Direction ?? "down", action.Amount ?? 4, cancellation).ConfigureAwait(false),
                _ => new(false, $"Unknown web op '{op}'.", StateMayHaveChanged: false),
            };
        }

        switch (op)
        {
            case "extract" or "extract_text":
                Task<string?> uiaReadTask = Task.Run(() => _uia.ReadActiveDocumentText(hwnd, 6000), cancellation);
                Task completedRead = await Task.WhenAny(uiaReadTask, Task.Delay(900, cancellation)).ConfigureAwait(false);
                string? docText = completedRead == uiaReadTask ? await uiaReadTask.ConfigureAwait(false) : null;
                if (!string.IsNullOrWhiteSpace(docText))
                    return new(true, $"Extracted {docText.Length} chars from browser.", StateMayHaveChanged: false, ExtractedData: docText);

                // Ultra-fast clipboard-preserving fallback (~180 ms vs 5.6 s OCR/UIA hang on Chrome/Electron!)
                bool editingField = _refs.All().Any(e => e.Hwnd == hwnd && e.IsFocused && SmartHarness.IsEditableRole(e.Role));
                if (hwnd != 0 && !editingField)
                {
                    var priorClip = await OsFastPath.GetClipboardAsync(cancellation).ConfigureAwait(false);
                    ActionActuator.FocusOwnerWindow(hwnd);
                    _actuator.SendHotkey("ctrl+a");
                    await Task.Delay(40, cancellation).ConfigureAwait(false);
                    _actuator.SendHotkey("ctrl+c");
                    await Task.Delay(90, cancellation).ConfigureAwait(false);
                    var copied = await OsFastPath.GetClipboardAsync(cancellation).ConfigureAwait(false);
                    if (priorClip.Succeeded && priorClip.ExtractedData is { } oldTxt)
                        await OsFastPath.SetClipboardAsync(oldTxt, cancellation).ConfigureAwait(false);
                    if (copied.Succeeded && !string.IsNullOrWhiteSpace(copied.ExtractedData))
                    {
                        string text = copied.ExtractedData.Length > 6000 ? copied.ExtractedData[..6000] : copied.ExtractedData;
                        return new(true, $"Extracted {text.Length} chars (fast copy).", StateMayHaveChanged: false, ExtractedData: text);
                    }
                }
                var ocrNodes = await _ocr.ExtractTextElementsAsync(hwnd, 64, cancellation: cancellation).ConfigureAwait(false);
                string joined = string.Join("\n", ocrNodes.Select(n => n.Name));
                return new(joined.Length > 0, $"Extracted {joined.Length} chars via OCR.", StateMayHaveChanged: false, ExtractedData: joined);
            case "click_text":
                return await ExecuteFindActAsync(new("find_act", Query: target, Op: "click"), hwnd, false, null, false, cancellation).ConfigureAwait(false);
            case "fill":
                return await ExecuteFindActAsync(new("find_act", Query: target, Op: "fill", Text: action.Text, ClearFirst: action.ClearFirst, PressEnter: action.PressEnter), hwnd, false, null, false, cancellation).ConfigureAwait(false);
            default:
                return new(false, $"Unknown web op '{op}'.", StateMayHaveChanged: false);
        }
    }

    private async Task<ToolExecutionResult> ExecuteOsAsync(ComputerUseAction action, CancellationToken cancellation)
    {
        string op = (action.Op ?? action.OsTool ?? "shell").ToLowerInvariant();
        string target = action.Target ?? action.Arg ?? "";
        string text = action.Text ?? action.Arg2 ?? "";
        switch (op)
        {
            case "find_files":
                return new(true, $"Searched files for \"{target}\".", StateMayHaveChanged: false, ExtractedData: ScreenVisionAndQr.SearchFilesFast(target, string.IsNullOrWhiteSpace(text) ? null : text));
            case "open_file":
                if (_actuator.Posture == ExecutionPosture.Tutor)
                    return new(false, "Blocked by Tutor (Read-Only) mode: open_file.", StateMayHaveChanged: false);
                if (_actuator.Posture == ExecutionPosture.DryRun)
                    return new(true, $"[DRY RUN] Would open file: {PrivacyRedactor.RedactSecrets(target)}", StateMayHaveChanged: false);
                try
                {
                    string resolved = _os.ResolvePath(target);
                    Process.Start(new ProcessStartInfo(resolved) { UseShellExecute = true });
                    return new(true, $"Opened {Path.GetFileName(resolved)}.");
                }
                catch (Exception ex) { return new(false, $"Could not open file: {ex.Message}", StateMayHaveChanged: false); }
            case "calc" or "math":
                if (SmartHarness.TryEvaluateMath(string.IsNullOrWhiteSpace(target) ? text : target, out string calcResult))
                    return new(true, $"Calculated: {calcResult}", StateMayHaveChanged: false, ExtractedData: calcResult);
                return new(false, $"Could not evaluate math expression \"{target}\".", StateMayHaveChanged: false);
            case "wait":
                int ms = SmartHarness.ParseWaitMs(target);
                nint wHwnd = OsFastPath.FindTopExternalWindow();
                string wTitle = wHwnd != 0 ? UiaGroundingEngine.GetWindowTitle(wHwnd) : "";
                long wSeq = _uia.EventSequence;
                var wEnd = DateTime.UtcNow.AddMilliseconds(ms);
                int waited = 0;
                while (DateTime.UtcNow < wEnd)
                {
                    await Task.Delay(120, cancellation).ConfigureAwait(false);
                    waited += 120;
                    if (waited >= 360 && wHwnd != 0 &&
                        (!string.Equals(UiaGroundingEngine.GetWindowTitle(wHwnd), wTitle, StringComparison.Ordinal) || _uia.EventSequence != wSeq))
                        break;
                }
                return new(true, $"Settled in {waited} ms.", StateMayHaveChanged: true);
            case "shell" or "powershell" or "run_powershell":
                if (_actuator.Posture == ExecutionPosture.Tutor)
                    return new(false, "Blocked by Tutor (Read-Only) mode: shell execution.", StateMayHaveChanged: false);
                if (_actuator.Posture == ExecutionPosture.DryRun)
                    return new(true, $"[DRY RUN] Would run PowerShell: {PrivacyRedactor.RedactSecrets(target)}", StateMayHaveChanged: false);
                return await _os.ExecuteAsync("run_powershell", target, null, c => _actuator.SendHotkey(c), cancellation).ConfigureAwait(false);
            case "read" or "read_file":
                return _os.ReadFile(target);
            case "write" or "write_file":
                if (_actuator.Posture == ExecutionPosture.Tutor)
                    return new(false, "Blocked by Tutor (Read-Only) mode: write_file.", StateMayHaveChanged: false);
                if (_actuator.Posture == ExecutionPosture.DryRun)
                    return new(true, $"[DRY RUN] Would write {text.Length} chars to: {PrivacyRedactor.RedactSecrets(target)}", StateMayHaveChanged: false);
                if (string.IsNullOrEmpty(text))
                    return new(false, $"os(write) requires non-empty \"text\". Retry with: {{\"tool\":\"os\",\"op\":\"write\",\"target\":\"{target}\",\"text\":\"full file contents\"}}", StateMayHaveChanged: false);
                try { _undoStack?.SnapshotFileBeforeWrite(_os.ResolvePath(target)); } catch { }
                return _os.WriteFile(target, text);
            case "list_dir" or "ls":
                return _os.ListDir(target);
            case "windows" or "list_windows":
                return _os.ListWindows();
            case "clipboard" or "get_clipboard":
                if (string.IsNullOrEmpty(text))
                    return await OsFastPath.GetClipboardAsync(cancellation).ConfigureAwait(false);
                var prevClip1 = await OsFastPath.GetClipboardAsync(cancellation).ConfigureAwait(false);
                _undoStack?.SnapshotClipboardBeforeWrite(prevClip1.Succeeded ? prevClip1.ExtractedData : null);
                return await OsFastPath.SetClipboardAsync(text, cancellation).ConfigureAwait(false);
            case "set_clipboard":
                var prevClip2 = await OsFastPath.GetClipboardAsync(cancellation).ConfigureAwait(false);
                _undoStack?.SnapshotClipboardBeforeWrite(prevClip2.Succeeded ? prevClip2.ExtractedData : null);
                return await OsFastPath.SetClipboardAsync(string.IsNullOrEmpty(text) ? target : text, cancellation).ConfigureAwait(false);
            case "bg_web":
                if (_bgCdp is null)
                    return new(false, "Background headless CDP runner unavailable.", StateMayHaveChanged: false);
                if (string.IsNullOrWhiteSpace(target))
                    return new(false, "bg_web requires a target URL.", StateMayHaveChanged: false);
                _ = _bgCdp.RunBackgroundExtractAsync(target, _onBgJobsChanged, _onBgJobDelivered, CancellationToken.None);
                return new(true, $"Started background tab job for {target}. Results will appear in chat history.", StateMayHaveChanged: false);
            default:
                return await _os.ExecuteAsync(op, target, text, c => _actuator.SendHotkey(c), cancellation).ConfigureAwait(false);
        }
    }

    private async Task<ToolExecutionResult> ExecuteClickAtAsync(ComputerUseAction action, nint hwnd, CancellationToken cancellation)
    {
        if (!action.NormX.HasValue || !action.NormY.HasValue ||
            action.NormX.Value is < 0 or > 1000 || action.NormY.Value is < 0 or > 1000)
        {
            return new(false, "click_at requires explicit norm_x and norm_y between 0 and 1000.", StateMayHaveChanged: false);
        }
        return await _actuator.ClickNormalizedAsync(
            hwnd, action.NormX.Value, action.NormY.Value,
            action.Op is "right" ? "right" : "left", action.Op == "double", cancellation).ConfigureAwait(false);
    }

    private async Task<ToolExecutionResult> ExecuteDragAtAsync(ComputerUseAction action, nint hwnd, CancellationToken cancellation)
    {
        if (!action.NormX.HasValue || !action.NormY.HasValue || !action.ToNormX.HasValue || !action.ToNormY.HasValue ||
            action.NormX.Value is < 0 or > 1000 || action.NormY.Value is < 0 or > 1000 ||
            action.ToNormX.Value is < 0 or > 1000 || action.ToNormY.Value is < 0 or > 1000)
        {
            return new(false, "drag_at requires explicit norm_x, norm_y, to_norm_x, and to_norm_y between 0 and 1000.", StateMayHaveChanged: false);
        }
        double ddx = action.ToNormX.Value - action.NormX.Value;
        double ddy = action.ToNormY.Value - action.NormY.Value;
        double dist = Math.Sqrt(ddx * ddx + ddy * ddy);
        if (dist < 4.0)
            return new(false, "drag_at start and end coordinates are identical — pick distinct coordinates.", StateMayHaveChanged: false);
        return await _actuator.DragNormalizedAsync(
            hwnd, action.NormX.Value, action.NormY.Value, action.ToNormX.Value, action.ToNormY.Value, cancellation).ConfigureAwait(false);
    }

    private async Task<ToolExecutionResult> ExecuteMacroAsync(ComputerUseAction action, nint hwnd, Action<HudStatusUpdate>? onStatus, CancellationToken cancellation)
    {
        string op = (action.Op ?? "run").ToLowerInvariant();
        if (op == "list")
        {
            TaskMacro[] all = _inTaskMacros.ListMacros();
            return new(true, all.Length == 0 ? "No in-task groups saved yet." : string.Join("; ", all.Select(m => $"{m.Name} ({m.Steps.Length} steps)")), StateMayHaveChanged: false);
        }
        if (op == "save")
        {
            TaskMacro? saved = _inTaskMacros.SaveMacro(action.Target, action.Amount, action.Items);
            if (saved is null)
                return new(false, "No repeatable steps recorded in this task yet to group.", StateMayHaveChanged: false);
            return new(true, $"Grouped {saved.Steps.Length} step(s) as \"{saved.Name}\" (this task only, not saved as a routine). Call macro(op=\"run\", target=\"{saved.Name}\", amount=<N>) to repeat.", StateMayHaveChanged: false);
        }

        TaskMacro? macro = _inTaskMacros.GetMacro(action.Target);
        if (macro is null)
            return new(false, $"No in-task group \"{action.Target}\" found. Call macro(op=\"save\", target=\"{action.Target ?? "group_1"}\", amount=<last_N_steps>) first.", StateMayHaveChanged: false);

        int count = Math.Clamp(action.Amount is > 0 ? action.Amount.Value : 1, 1, 100);
        _inMacroReplay = true;
        try
        {
            return await _inTaskMacros.ExecuteMacroAsync(
                macro, count, hwnd, _refs, _uia, _safety, _activeFullAccess,
                ExecuteActionAsync, () => _abortBatch || !_steeringQueue.IsEmpty,
                onStatus ?? _activeOnStatus, cancellation).ConfigureAwait(false);
        }
        finally
        {
            _inMacroReplay = false;
        }
    }

    private enum ChessSyncOutcome { Synced, OpponentMoved, OpponentHasNotMoved, RetryLater }

    private ChessSyncOutcome SyncOrVerifyChessLocalByPixels(
        nint hwnd,
        CapturedFrame winFrame,
        DetectedChessBoard det,
        bool hasVisionModel,
        Action<AnnotationItem>? onAnnotate,
        Action<HudStatusUpdate> onStatus)
    {
        int[]? livePol = ChessBoardVision.DetectPiecePolarity(winFrame, det);
        if (livePol is null)
        {
            _chessFenSyncFailures++;
            return ChessSyncOutcome.RetryLater;
        }

        // First sync: match opening position deterministically from pixels (zero VLM hallucinations!).
        if (_chessPos is null)
        {
            ChessPosition? openPos = ChessPosition.TryDetectOpeningPosition(livePol, out ChessMove? openingMove, out _);
            if (openPos is not null)
            {
                _chessPos = openPos;
                _lastChessPolarity = livePol;
                _chessNeedsFenSync = false;
                _chessScreenVerifiedForTurn = true;
                _chessFenSyncFailures = 0;
                _lastChessChangedSquares = openingMove.HasValue
                    ? [new ChessSquare(openingMove.Value.From >> 3, openingMove.Value.From & 7).ToAlgebraic(),
                       new ChessSquare(openingMove.Value.To >> 3, openingMove.Value.To & 7).ToAlgebraic()]
                    : null;
                _lastOppMoveSan = openingMove.HasValue
                    ? ChessPosition.StartPosition().FormatSan(openingMove.Value)
                    : null;
                _chessRecentPositions.Clear();
                _chessRecentPositions.Add(openPos.PositionKey());
                onStatus(new(HudState.Thinking, "Board synced",
                    _chessPos.WhiteToMove ? "Opening position ready (White to move)" : $"Opening move {_lastOppMoveSan} detected",
                    GroundingBadge: "CHESS"));
                return ChessSyncOutcome.Synced;
            }
            if (!hasVisionModel)
                _chessFenSyncFailures++;
            return ChessSyncOutcome.RetryLater;
        }

        // Subsequent turn: compare live 64-square pixel polarity against current board & all legal moves.
        var (matchedMove, matchesCurrent) = _chessPos.MatchPositionByPolarity(livePol);
        if (matchedMove is { } mv && _chessPos.WhiteToMove != _chessWeAreWhite)
        {
            _lastChessPolarity = livePol;
            ApplyVerifiedOpponentMove(mv, det, hwnd, onAnnotate, onStatus);
            return ChessSyncOutcome.OpponentMoved;
        }
        if (matchesCurrent)
        {
            _lastChessPolarity = livePol;
            _chessNeedsFenSync = false;
            _chessScreenVerifiedForTurn = true;
            _chessFenSyncFailures = 0;
            return _chessPos.WhiteToMove != _chessWeAreWhite
                ? ChessSyncOutcome.OpponentHasNotMoved
                : ChessSyncOutcome.Synced;
        }

        // Handle new game / rematch reset immediately without invoking VLM FEN transcription.
        ChessPosition? resetPos = ChessPosition.TryDetectOpeningPosition(livePol, out ChessMove? resetMove, out _);
        if (resetPos is not null)
        {
            _chessPos = resetPos;
            _lastChessPolarity = livePol;
            _chessNeedsFenSync = false;
            _chessScreenVerifiedForTurn = true;
            _chessFenSyncFailures = 0;
            _lastChessCandidates = [];
            _lastChessChangedSquares = resetMove.HasValue
                ? [new ChessSquare(resetMove.Value.From >> 3, resetMove.Value.From & 7).ToAlgebraic(),
                   new ChessSquare(resetMove.Value.To >> 3, resetMove.Value.To & 7).ToAlgebraic()]
                : null;
            _lastOppMoveSan = null;
            _chessRecentPositions.Clear();
            _chessRecentPositions.Add(resetPos.PositionKey());
            return ChessSyncOutcome.Synced;
        }

        _chessFenSyncFailures++;
        return ChessSyncOutcome.RetryLater;
    }

    private async Task<string?> ReadFreshBoardPlacementAsync(
        ModelSlot turnModel,
        CapturedFrame frame,
        DetectedChessBoard det,
        bool cpuOnly,
        CancellationToken cancellation)
    {
        // Render CLEAN labeled crop (NO cyan highlight boxes!) so piece silhouettes are 100% unobstructed.
        byte[]? cleanCrop = ChessBoardVision.RenderLabeledBoardPng(frame, det, highlightSquares: null, targetBoardPx: 720);
        if (cleanCrop is not { Length: > 0 }) return null;
        string rawFen = await _planner.TranscribeChessFenAsync(turnModel, cleanCrop, _chessWeAreWhite, cpuOnly, cancellation).ConfigureAwait(false);
        string cleaned = rawFen.Trim().Trim('`', '"', '\'');
        string[] tok = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string placement = tok.FirstOrDefault(t => t.Contains('/')) ?? cleaned;
        return ChessPosition.TryParseFen($"{placement} w", out _) || ChessPosition.TryParseFen($"{placement} b", out _)
            ? placement
            : null;
    }

    private async Task<ChessSyncOutcome> SyncOrVerifyChessFromScreenAsync(
        ModelSlot turnModel,
        nint hwnd,
        CapturedFrame winFrame,
        DetectedChessBoard det,
        string? cdpChessHint,
        bool cpuOnly,
        Action<AnnotationItem>? onAnnotate,
        Action<HudStatusUpdate> onStatus,
        CancellationToken cancellation)
    {
        try
        {
            onStatus(new(HudState.Thinking, "Reading board from screen…", "Checking every piece & opponent's move", GroundingBadge: "CHESS"));
            string? p1 = await ReadFreshBoardPlacementAsync(turnModel, winFrame, det, cpuOnly, cancellation).ConfigureAwait(false);
            if (p1 is null)
            {
                _chessFenSyncFailures++;
                return ChessSyncOutcome.RetryLater;
            }

            // First sync of the game: infer opening side cleanly (start pos -> w, after 1 White move -> b).
            if (_chessPos is null)
            {
                string side = ChessPosition.InferOpeningSideToMove(p1, cdpChessHint, _chessWeAreWhite);
                if (!ChessPosition.TryParseFen($"{p1} {side}", out ChessPosition? initial))
                {
                    string alt = side == "w" ? "b" : "w";
                    ChessPosition.TryParseFen($"{p1} {alt}", out initial);
                }
                if (initial is null)
                {
                    _chessFenSyncFailures++;
                    return ChessSyncOutcome.RetryLater;
                }
                _chessPos = initial;
                _chessNeedsFenSync = false;
                _chessScreenVerifiedForTurn = true;
                _chessFenSyncFailures = 0;
                _lastChessChangedSquares = null;
                _lastOppMoveSan = null;
                _chessRecentPositions.Clear();
                _chessRecentPositions.Add(initial.PositionKey());
                return ChessSyncOutcome.Synced;
            }

            string expectedBoardOnly = _chessPos.ToFen(boardOnly: true);
            // Case 1: Actual screen pieces match our exact position (zero phantom moves from fading highlights!).
            if (string.Equals(p1, expectedBoardOnly, StringComparison.Ordinal))
            {
                _chessNeedsFenSync = false;
                _chessScreenVerifiedForTurn = true;
                _chessFenSyncFailures = 0;
                return _chessPos.WhiteToMove != _chessWeAreWhite
                    ? ChessSyncOutcome.OpponentHasNotMoved
                    : ChessSyncOutcome.Synced;
            }

            // Case 2: Screen pieces changed while waiting for opponent — match EXACT unique legal move!
            if (_chessPos.WhiteToMove != _chessWeAreWhite &&
                _chessPos.FindLegalMoveToPlacement(p1) is { } exactOppMove)
            {
                ApplyVerifiedOpponentMove(exactOppMove, det, hwnd, onAnnotate, onStatus);
                return ChessSyncOutcome.OpponentMoved;
            }

            // Case 3: Unexpected diff (possible mid-slide animation, 1-piece read slip, capture reset, or >1 move).
            // Re-capture a fresh frame from the screen and do ONE independent confirmation read — NEVER guess!
            await Task.Delay(280, cancellation).ConfigureAwait(false);
            CapturedFrame? confirmFrame = _ocr.Capture.CaptureWindow(hwnd, clientAreaOnly: false) ?? winFrame;
            string? p2 = await ReadFreshBoardPlacementAsync(turnModel, confirmFrame, det, cpuOnly, cancellation).ConfigureAwait(false);
            if (p2 is null)
            {
                _chessFenSyncFailures++;
                return ChessSyncOutcome.RetryLater;
            }
            if (string.Equals(p2, expectedBoardOnly, StringComparison.Ordinal))
            {
                _chessNeedsFenSync = false;
                _chessScreenVerifiedForTurn = true;
                _chessFenSyncFailures = 0;
                return _chessPos.WhiteToMove != _chessWeAreWhite
                    ? ChessSyncOutcome.OpponentHasNotMoved
                    : ChessSyncOutcome.Synced;
            }
            if (_chessPos.WhiteToMove != _chessWeAreWhite &&
                _chessPos.FindLegalMoveToPlacement(p2) is { } confirmedOppMove)
            {
                ApplyVerifiedOpponentMove(confirmedOppMove, det, hwnd, onAnnotate, onStatus);
                return ChessSyncOutcome.OpponentMoved;
            }
            if (!string.Equals(p1, p2, StringComparison.Ordinal))
            {
                // Transient animation or inconsistent frame — re-read cleanly on next tick instead of guessing!
                _chessFenSyncFailures++;
                return ChessSyncOutcome.RetryLater;
            }

            // Both independent reads agree on the NEW live board (e.g., manual move, rematch, or new game):
            // trust the actual screen 100%!
            string liveSide = ChessPosition.InferOpeningSideToMove(p2, cdpChessHint, _chessWeAreWhite);
            if (!ChessPosition.TryParseFen($"{p2} {liveSide}", out ChessPosition? confirmedPos))
            {
                string alt = liveSide == "w" ? "b" : "w";
                ChessPosition.TryParseFen($"{p2} {alt}", out confirmedPos);
            }
            if (confirmedPos is null)
            {
                _chessFenSyncFailures++;
                return ChessSyncOutcome.RetryLater;
            }
            _chessPos = confirmedPos;
            _chessNeedsFenSync = false;
            _chessScreenVerifiedForTurn = true;
            _chessFenSyncFailures = 0;
            _lastChessChangedSquares = null;
            _lastOppMoveSan = null;
            _lastChessCandidates = [];
            _chessRecentPositions.Clear();
            _chessRecentPositions.Add(confirmedPos.PositionKey());
            return ChessSyncOutcome.Synced;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            _chessFenSyncFailures++;
            return ChessSyncOutcome.RetryLater;
        }
    }

    private void ApplyVerifiedOpponentMove(
        ChessMove oppMove,
        DetectedChessBoard board,
        nint hwnd,
        Action<AnnotationItem>? onAnnotate,
        Action<HudStatusUpdate>? onStatus)
    {
        if (_chessPos is null) return;
        ChessPosition prev = _chessPos;
        string oppSan = prev.FormatSan(oppMove);
        _chessPos = prev.ApplyMove(oppMove);
        _chessRecentPositions.Add(_chessPos.PositionKey());
        _lastOppMoveSan = oppSan;
        _chessNeedsFenSync = false;
        _chessScreenVerifiedForTurn = true;
        _chessFenSyncFailures = 0;
        _lastChessCandidates = [];

        string fromAlg = new ChessSquare(oppMove.From >> 3, oppMove.From & 7).ToAlgebraic();
        string toAlg = new ChessSquare(oppMove.To >> 3, oppMove.To & 7).ToAlgebraic();
        _lastChessChangedSquares = [fromAlg, toAlg];
        DrawChessArrow("chess_opp_last", board, hwnd, fromAlg, toAlg, "#38BDF8", onAnnotate, _activeChessArrowDurationMs);

        ChessThreatSummary threats = _chessPos.AnalyzeThreats(_chessWeAreWhite);
        string alert = threats.InCheck
            ? " — CHECK!"
            : threats.HangingOwnPieces.Length > 0
                ? $" — WATCH: {threats.HangingOwnPieces[0]}"
                : "";
        string msg = $"Opponent played {oppSan}{alert}";
        onStatus?.Invoke(new(HudState.Thinking, msg, "Verified on screen — analyzing reply…", GroundingBadge: "CHESS"));
        _labels?.Say(msg, anchor: "top_right", style: "pill", labelId: "CHESS_PLAN", ttlSec: 8, targetHwnd: hwnd, emitTranscript: false);
    }

    private static void DrawChessArrow(string id, DetectedChessBoard board, nint hwnd, string fromSq, string toSq, string accentHex, Action<AnnotationItem>? onAnnotate, double autoFadeMs)
    {
        if (onAnnotate is null || autoFadeMs <= 0) return;
        var (fx, fy) = board.GetSquareCenter(fromSq);
        var (tx, ty) = board.GetSquareCenter(toSq);
        if (fx == 0 && fy == 0 || tx == 0 && ty == 0) return;
        var fromRect = board.GetSquareBounds(fromSq);
        onAnnotate(new AnnotationItem(
            Id: id,
            Kind: AnnotationKind.Arrow,
            Bounds: fromRect,
            Text: null,
            FromX: fx,
            FromY: fy,
            ToX: tx,
            ToY: ty,
            AccentColor: accentHex,
            AnchorHwnd: hwnd,
            StrokeWidth: 4.0,
            AutoFadeMs: autoFadeMs));
    }

    private async Task<ToolExecutionResult> ExecuteBoardAsync(ComputerUseAction action, nint hwnd, CancellationToken cancellation)
    {
        string op = (action.Op ?? "move").ToLowerInvariant();
        if (op == "wait_turn")
            return await WaitForOpponentTurnAsync(hwnd, _lastChessSig, 15_000, cancellation).ConfigureAwait(false);

        string rawMove = (action.Target ?? action.Text ?? action.Query ?? action.Arg ?? "").Trim();
        string? guardNote = null;
        ChessMoveAction? move = null;

        if (_chessPos is null || !_chessScreenVerifiedForTurn)
        {
            if (_activeChessBoard is null)
                return new(false, "No 8x8 chessboard detected on screen right now. Open a visible chess board first.", StateMayHaveChanged: false);
            _chessNeedsFenSync = true;
            _chessScreenVerifiedForTurn = false;
            bool validShape = ChessBoardVision.TryParseChessMove(rawMove, _activeChessBoard.WhiteAtBottom) is not null;
            string detail = validShape
                ? $"Board state is not verified yet for '{rawMove}'."
                : $"'{rawMove}' is not a valid chess move (expected e.g. e2e4), and the live board state is not verified yet.";
            return new(false, $"{detail} Re-checking the live chessboard on screen before moving.", StateMayHaveChanged: true);
        }

        if (_chessPos is not null)
        {
            if (_chessPos.WhiteToMove != _chessWeAreWhite)
            {
                _activeOnStatus?.Invoke(new(HudState.Acting, "Watching opponent…", "Waiting for their turn to finish", GroundingBadge: "CHESS"));
                ToolExecutionResult w = await WaitForOpponentTurnAsync(hwnd, _lastChessSig, 14_000, cancellation).ConfigureAwait(false);
                _chessNeedsFenSync = true;
                _chessScreenVerifiedForTurn = false;
                return w;
            }

            if (_lastChessCandidates.Length == 0)
                _lastChessCandidates = _chessPos.SearchTopMoves(maxDepth: 5, budgetMs: 700, topN: 3, recentPosKeys: _chessRecentPositions);

            ChessMove? parsed = _chessPos.TryParseLegalMove(rawMove);
            ChessMove? chosen = parsed;
            if (_lastChessCandidates.Length > 0)
            {
                ChessCandidateEval best = _lastChessCandidates[0];
                if (chosen is null)
                {
                    chosen = best.Move;
                    guardNote = $"Blocked invalid/wrong-color '{rawMove}' -> played {best.Move.ToUci()} ({best.San})";
                }
                else if (chosen.Value.ToUci() != best.Move.ToUci())
                {
                    ChessCandidateEval? inTop = _lastChessCandidates.FirstOrDefault(c => c.Move.ToUci() == chosen.Value.ToUci());
                    int chosenScore = inTop is not null
                        ? inTop.Centipawns
                        : _chessPos.EvaluateMoveScore(chosen.Value, depth: 3, budgetMs: 220);
                    bool missesMate = best.IsMate && chosenScore < 28000;
                    bool isBlunder = best.Centipawns - chosenScore >= 150;
                    if (missesMate || isBlunder)
                    {
                        string chosenSan = _chessPos.FormatSan(chosen.Value);
                        string why = missesMate ? "forced mate" : $"{(best.Centipawns - chosenScore) / 100.0:+0.0} stronger";
                        guardNote = $"Guarded '{chosenSan}' -> played {best.San} ({why})";
                        chosen = best.Move;
                    }
                }
            }
            if (chosen is not null)
            {
                string fromAlg = new ChessSquare(chosen.Value.From >> 3, chosen.Value.From & 7).ToAlgebraic();
                string toAlg = new ChessSquare(chosen.Value.To >> 3, chosen.Value.To & 7).ToAlgebraic();
                char? promo = chosen.Value.Promotion != '\0' ? char.ToLowerInvariant(chosen.Value.Promotion) : null;
                move = new ChessMoveAction(fromAlg, toAlg, promo);
            }
        }

        if (move is null)
        {
            bool assumeWhiteBottom = _activeChessBoard?.WhiteAtBottom ?? _chessExplicitWhiteHint ?? true;
            move = ChessBoardVision.TryParseChessMove(rawMove, assumeWhiteBottom);
        }
        if (move is null)
            return new(false, $"Invalid board move \"{rawMove}\". Use algebraic UCI like e2e4, g1f3, e1g1, e7e8q, or SAN like Nxd4.", StateMayHaveChanged: false);

        ToolExecutionResult res = await ExecuteBoardMoveAsync(hwnd, move, cancellation).ConfigureAwait(false);
        return guardNote is not null ? res with { Message = $"{guardNote}. {res.Message}" } : res;
    }

    private async Task<ToolExecutionResult> ExecuteBoardMoveAsync(nint hwnd, ChessMoveAction move, CancellationToken cancellation)
    {
        if (hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd))
            return new(false, "No active board window.", StateMayHaveChanged: false);

        // Hard physical own-color lock: NEVER grab or drag an opponent's piece!
        if (_chessPos is not null && !_chessPos.IsOwnPieceAt(move.FromSquare, _chessWeAreWhite))
        {
            _chessNeedsFenSync = true;
            return new(false, $"Refused to grab {move.FromSquare}: that square does NOT contain our {(_chessWeAreWhite ? "White" : "Black")} piece. Re-syncing board state.", StateMayHaveChanged: false);
        }

        CapturedFrame? beforeFrame = _ocr.Capture.CaptureWindow(hwnd, clientAreaOnly: false);
        if (beforeFrame is null)
            return new(false, "Could not capture the game window.", StateMayHaveChanged: false);

        string? cdpHint = _cdp.IsConnected ? await _cdp.TryReadChessDomHintAsync(cancellation).ConfigureAwait(false) : null;
        bool? cdpWhiteBottom = cdpHint is not null && cdpHint.Contains("flipped=true", StringComparison.OrdinalIgnoreCase)
            ? false
            : cdpHint is not null && cdpHint.Contains("flipped=false", StringComparison.OrdinalIgnoreCase)
                ? true
                : null;

        DetectedChessBoard? board = ChessBoardVision.DetectBoard(beforeFrame, _activeChessBoard?.WhiteAtBottom, cdpWhiteBottom ?? _chessExplicitWhiteHint);
        if (board is not null && cdpWhiteBottom.HasValue && board.WhiteAtBottom != cdpWhiteBottom.Value)
            board = board with { WhiteAtBottom = cdpWhiteBottom.Value };
        board ??= _activeChessBoard;
        if (board is null)
            return new(false, "No 8x8 chessboard detected on screen right now. Check whether the board is visible or click Play/New Game first.", StateMayHaveChanged: false);

        _activeChessBoard = board;
        _chessModeActive = true;
        byte[]? beforeSig = ChessBoardVision.CaptureBoardSignatures(beforeFrame, board);
        var (sx, sy) = board.GetSquareCenter(move.FromSquare);
        var (ex, ey) = board.GetSquareCenter(move.ToSquare);
        if (sx == 0 && sy == 0 || ex == 0 && ey == 0)
            return new(false, $"Could not map squares {move.FromSquare}->{move.ToSquare}.", StateMayHaveChanged: false);

        bool raised = ActionActuator.FocusOwnerWindow(hwnd);
        if (raised) await Task.Delay(45, cancellation).ConfigureAwait(false);

        int fromIdx = (7 - (move.FromSquare[1] - '1')) * 8 + (move.FromSquare[0] - 'a');
        int toIdx = (7 - (move.ToSquare[1] - '1')) * 8 + (move.ToSquare[0] - 'a');
        bool isCastle = move.ToUci() is "e1g1" or "e1c1" or "e8g8" or "e8c8";

        DrawChessArrow("chess_our_move", board, hwnd, move.FromSquare, move.ToSquare, "#34C759", _activeOnAnnotate, _activeChessArrowDurationMs);

        // Attempt 1: Smooth multi-packet interpolated drag (works on chess.com, lichess, canvas, SVG, react-chessboard).
        await _actuator.SmoothPointerDragAsync(sx, sy, ex, ey, cancellation, $"{move.FromSquare}→{move.ToSquare}").ConfigureAwait(false);
        await Task.Delay(260, cancellation).ConfigureAwait(false);

        CapturedFrame? afterFrame = _ocr.Capture.CaptureWindow(hwnd, clientAreaOnly: false);
        byte[]? afterSig = afterFrame is not null ? ChessBoardVision.CaptureBoardSignatures(afterFrame, board) : null;
        ChessBoardSquareDiff diff = ChessBoardVision.CompareBoardSignatures(beforeSig, afterSig, cellChangeThreshold: 12.0);
        bool moved = IsMoveRegistered(diff, fromIdx, toIdx);

        // Attempt 2: Click-to-move fallback (for click-only boards, or if drag left piece selected!).
        if (!moved)
        {
            if (diff.CellDeltas[fromIdx] >= 6.0 && diff.CellDeltas[toIdx] < 8.0)
            {
                await _actuator.HardwareClickAsync(ex, ey, "left", false, cancellation, move.ToSquare).ConfigureAwait(false);
                await Task.Delay(260, cancellation).ConfigureAwait(false);
                afterFrame = _ocr.Capture.CaptureWindow(hwnd, clientAreaOnly: false);
                afterSig = afterFrame is not null ? ChessBoardVision.CaptureBoardSignatures(afterFrame, board) : null;
                diff = ChessBoardVision.CompareBoardSignatures(beforeSig, afterSig, cellChangeThreshold: 12.0);
                moved = IsMoveRegistered(diff, fromIdx, toIdx);
            }
            if (!moved)
            {
                await _actuator.ClickAndClickMoveAsync(sx, sy, ex, ey, cancellation, $"{move.FromSquare}→{move.ToSquare}").ConfigureAwait(false);
                await Task.Delay(280, cancellation).ConfigureAwait(false);
                afterFrame = _ocr.Capture.CaptureWindow(hwnd, clientAreaOnly: false);
                afterSig = afterFrame is not null ? ChessBoardVision.CaptureBoardSignatures(afterFrame, board) : null;
                diff = ChessBoardVision.CompareBoardSignatures(beforeSig, afterSig, cellChangeThreshold: 12.0);
                moved = IsMoveRegistered(diff, fromIdx, toIdx);
            }
        }

        if (!moved)
        {
            _chessConsecutiveMoveFails++;
            if (_chessConsecutiveMoveFails >= 2)
                _chessNeedsFenSync = true;
            _lastChessSig = afterSig ?? beforeSig;
            return new(false,
                $"Move {move.ToUci()} did NOT change squares {move.FromSquare} or {move.ToSquare} (tried smooth drag + click-to-move). Likely illegal move, wrong color, or still opponent's turn — re-syncing board state.",
                StateMayHaveChanged: true);
        }

        _chessConsecutiveMoveFails = 0;

        // Optional pawn promotion click when reaching back rank and CDP sees a promotion picker open
        if (move.ToSquare[1] is '1' or '8' && _cdp.IsConnected)
        {
            string? postPromo = await _cdp.TryReadChessDomHintAsync(cancellation).ConfigureAwait(false);
            if (postPromo is not null && postPromo.Contains("PROMOTION_DIALOG_OPEN=true", StringComparison.OrdinalIgnoreCase))
            {
                int dir = move.ToSquare[1] == '8' ? (board.WhiteAtBottom ? 1 : -1) : (board.WhiteAtBottom ? -1 : 1);
                int slotIdx = char.ToLowerInvariant(move.Promotion ?? 'q') switch { 'q' => 0, 'n' => 1, 'r' => 2, 'b' => 3, _ => 0 };
                int py = ey + (int)Math.Round(dir * slotIdx * board.SquareHeight);
                await _actuator.HardwareClickAsync(ex, py, "left", false, cancellation, $"Promote {move.Promotion ?? 'q'}").ConfigureAwait(false);
                await Task.Delay(220, cancellation).ConfigureAwait(false);
                afterFrame = _ocr.Capture.CaptureWindow(hwnd, clientAreaOnly: false);
                afterSig = afterFrame is not null ? ChessBoardVision.CaptureBoardSignatures(afterFrame, board) : null;
            }
        }

        string playedLabel = move.ToUci();
        if (_chessPos is not null && _chessPos.TryParseLegalMove(move.ToUci()) is { } legalPlayed)
        {
            playedLabel = $"{move.ToUci()} ({_chessPos.FormatSan(legalPlayed)})";
            _chessPos = _chessPos.ApplyMove(legalPlayed);
            _chessRecentPositions.Add(_chessPos.PositionKey());
            _lastChessCandidates = [];
        }

        _chessMoveHistory.Add(move.ToUci());
        _lastChessSig = afterSig;
        if (afterFrame is not null)
            _lastChessPolarity = ChessBoardVision.DetectPiecePolarity(afterFrame, board);
        // CRITICAL: Never keep our own move squares as _lastChessChangedSquares, and ALWAYS verify
        // the opponent's actual reply directly from the screen (pixels on local, VLM FEN on cloud)!
        _lastChessChangedSquares = null;
        _chessNeedsFenSync = true;
        _chessScreenVerifiedForTurn = false;

        // If extra squares changed right after our move (fast AI reply OR fading highlight),
        // do NOT guess from pixel diffs — immediately hand back to the loop to READ the real screen!
        int expectedOwnSquares = isCastle ? 4 : 2;
        if (diff.ChangedSquares.Length > expectedOwnSquares)
        {
            return new(true,
                $"Played {playedLabel} (verified). Board updated — reading screen to verify opponent's move.",
                StateMayHaveChanged: true,
                ExtractedData: "STATE:BOARD_CHANGED");
        }

        // Pure pixel-change watcher (never guesses opponent move!) — returns as soon as board changes & settles.
        _activeOnStatus?.Invoke(new(HudState.Acting, "Watching opponent…", $"Played {playedLabel}", GroundingBadge: "CHESS"));
        ToolExecutionResult waitRes = await WaitForOpponentTurnAsync(hwnd, afterSig, 14_000, cancellation).ConfigureAwait(false);
        return new(true,
            $"Played {playedLabel} (verified). {waitRes.Message}",
            StateMayHaveChanged: true,
            ExtractedData: waitRes.ExtractedData ?? "STATE:WAIT_OPPONENT");
    }

    private static bool IsMoveRegistered(ChessBoardSquareDiff diff, int fromIdx, int toIdx) =>
        diff.CellDeltas.Length == 64 &&
        (diff.CellDeltas[fromIdx] >= 12.0 && diff.CellDeltas[toIdx] >= 12.0 ||
         (diff.CellDeltas[fromIdx] >= 16.0 || diff.CellDeltas[toIdx] >= 16.0) && diff.ChangedSquares.Length >= 2);

    private async Task<ToolExecutionResult> WaitForOpponentTurnAsync(nint hwnd, byte[]? baselineSig, int timeoutMs, CancellationToken cancellation)
    {
        if (hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd))
            return new(true, "Waiting for opponent (window unavailable).", StateMayHaveChanged: false, ExtractedData: "STATE:WAIT_OPPONENT");

        DetectedChessBoard? board = _activeChessBoard;
        if (board is null || baselineSig is null)
        {
            await Task.Delay(500, cancellation).ConfigureAwait(false);
            return new(true, "Waiting for opponent's move.", StateMayHaveChanged: true, ExtractedData: "STATE:WAIT_OPPONENT");
        }

        long deadline = Environment.TickCount64 + Math.Clamp(timeoutMs, 1000, 30_000);
        byte[]? candidateSig = null;
        string[]? candidateSquares = null;

        while (Environment.TickCount64 < deadline)
        {
            cancellation.ThrowIfCancellationRequested();
            if (_abortBatch || !_steeringQueue.IsEmpty) break;
            if (UiaGroundingEngine.ForegroundWindowHandle() != 0 &&
                UiaGroundingEngine.ForegroundWindowHandle() != hwnd &&
                !UiaGroundingEngine.GetProcessName(UiaGroundingEngine.ForegroundWindowHandle()).Equals("Nothing", StringComparison.OrdinalIgnoreCase))
                break;

            await Task.Delay(200, cancellation).ConfigureAwait(false);
            CapturedFrame? frame = _ocr.Capture.CaptureWindow(hwnd, clientAreaOnly: false);
            if (frame is null) continue;
            byte[]? curSig = ChessBoardVision.CaptureBoardSignatures(frame, board);
            if (curSig is null) continue;

            ChessBoardSquareDiff diffFromBase = ChessBoardVision.CompareBoardSignatures(baselineSig, curSig, cellChangeThreshold: 12.0);
            if (diffFromBase.ChangedSquares.Length >= 2 || diffFromBase.MaxDelta >= 22.0)
            {
                if (candidateSig is null)
                {
                    candidateSig = curSig;
                    candidateSquares = diffFromBase.ChangedSquares;
                    continue; // Wait one more tick so piece slide animation settles completely!
                }
                ChessBoardSquareDiff settleDiff = ChessBoardVision.CompareBoardSignatures(candidateSig, curSig, cellChangeThreshold: 8.0);
                if (settleDiff.ChangedSquares.Length == 0 && settleDiff.MaxDelta < 8.0)
                {
                    _lastChessSig = curSig;
                    _lastChessChangedSquares = null;
                    _chessNeedsFenSync = true;
                    _chessScreenVerifiedForTurn = false;
                    return new(true,
                        "Board updated — reading screen to verify opponent's move.",
                        StateMayHaveChanged: true,
                        ExtractedData: "STATE:BOARD_CHANGED");
                }
                candidateSig = curSig;
                candidateSquares = diffFromBase.ChangedSquares;
            }
        }

        if (candidateSig is not null && candidateSquares is { Length: > 0 })
        {
            _lastChessSig = candidateSig;
            _lastChessChangedSquares = null;
            _chessNeedsFenSync = true;
            _chessScreenVerifiedForTurn = false;
            return new(true,
                "Board updated — reading screen to verify opponent's move.",
                StateMayHaveChanged: true,
                ExtractedData: "STATE:BOARD_CHANGED");
        }

        _chessNeedsFenSync = true;
        _chessScreenVerifiedForTurn = false;
        return new(true,
            $"No change seen yet after {timeoutMs / 1000}s — reading screen to double-check opponent's move.",
            StateMayHaveChanged: true,
            ExtractedData: "STATE:WAIT_OPPONENT");
    }

    private async Task<ToolExecutionResult> ExecuteMcpAsync(ComputerUseAction action, CancellationToken cancellation)
    {
        if (_actuator.Posture == ExecutionPosture.Tutor)
            return new(false, "Blocked by Tutor (Read-Only) mode: external MCP tool call.", StateMayHaveChanged: false);
        if (_actuator.Posture == ExecutionPosture.DryRun)
            return new(true, $"[DRY RUN] Would call MCP tool: {PrivacyRedactor.RedactSecrets(action.Target ?? action.Query ?? "")}", StateMayHaveChanged: false);
        if (_mcp is null)
            return new(false, "External MCP client is not configured.", StateMayHaveChanged: false);
        var (server, tool) = McpConnectorClient.SplitServerAndTool(action.Target, action.Query);
        ToolExecutionResult res = await _mcp.CallToolAsync(server, tool, action.Text, cancellation).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(res.ExtractedData))
            return res with { ExtractedData = PrivacyRedactor.WrapUntrustedData($"mcp:{server}:{tool}", res.ExtractedData) };
        return res;
    }

    private ToolExecutionResult ExecuteAnnotate(ComputerUseAction action, Action<AnnotationItem>? onAnnotate)
    {
        string op = (action.Op ?? action.AnnotationKind ?? "highlight").ToLowerInvariant();
        if (op is "next" or "back" or "stop" or "clear")
        {
            if (_onWalkthroughControl is null)
                return new(false, "Walkthrough control unavailable.", StateMayHaveChanged: false);
            _onWalkthroughControl(op);
            return new(true, $"Walkthrough command: {op}.", StateMayHaveChanged: false);
        }

        if (op == "walkthrough")
        {
            var rawSteps = action.CalloutItems ?? [];
            if (rawSteps.Length == 0 && !string.IsNullOrWhiteSpace(action.Ref))
                rawSteps = [(action.Text ?? "", action.Ref!)];
            var built = new List<AnnotationItem>(Math.Min(6, rawSteps.Length));
            int idx = 1;
            foreach (var (stepText, stepRef) in rawSteps)
            {
                if (built.Count >= 6) break;
                SemanticElement? stepEl = !string.IsNullOrWhiteSpace(stepRef) ? _refs.Get(stepRef) : null;
                if (stepEl is null || stepEl.Bounds.IsEmpty) continue;
                built.Add(new AnnotationItem(
                    Id: $"guide_{idx++}",
                    Kind: AnnotationKind.HighlightRect,
                    Bounds: stepEl.Bounds,
                    Text: EnsureActionableGuideText(stepText, stepEl),
                    TargetRef: stepEl.RefId,
                    FromRef: stepEl.RefId,
                    FromX: stepEl.Bounds.CenterX,
                    FromY: stepEl.Bounds.CenterY,
                    AccentColor: action.Color ?? "#E8EAED",
                    AdvanceOnClick: true,
                    StepNumber: idx - 1,
                    AnchorHwnd: _refs.CurrentHwnd));
            }
            if (built.Count == 0)
                return new(false, "Could not resolve any UI element ids for walkthrough steps.", StateMayHaveChanged: false);
            if (_onStartWalkthrough is not null)
            {
                _onStartWalkthrough(built.ToArray(), _refs.CurrentHwnd);
                return new(true, $"Started interactive walkthrough ({built.Count} step(s)).", StateMayHaveChanged: false);
            }
            if (onAnnotate is not null)
            {
                foreach (var it in built) onAnnotate(it);
                return new(true, $"Placed {built.Count} guide highlight(s).", StateMayHaveChanged: false);
            }
            return new(false, "Guide overlay unavailable.", StateMayHaveChanged: false);
        }

        if (onAnnotate is null) return new(false, "Overlay unavailable.", StateMayHaveChanged: false);

        if (op is "numbered_path" or "path")
        {
            var rawPts = action.CalloutItems ?? [];
            var pathPts = new List<(int X, int Y, string? Label)>(rawPts.Length);
            foreach (var (lbl, refId) in rawPts)
            {
                SemanticElement? targetEl = !string.IsNullOrWhiteSpace(refId) ? _refs.Get(refId) : null;
                if (targetEl is null || targetEl.Bounds.IsEmpty) continue;
                pathPts.Add((targetEl.Bounds.CenterX, targetEl.Bounds.CenterY, string.IsNullOrWhiteSpace(lbl) ? null : EnsureActionableGuideText(lbl, targetEl)));
            }
            if (pathPts.Count == 0)
                return new(false, "numbered_path requires valid callout_items referencing visible [id] controls.", StateMayHaveChanged: false);
            onAnnotate(new AnnotationItem(
                $"path_{Guid.NewGuid():N}"[..12],
                AnnotationKind.NumberedPath,
                new ScreenRect(pathPts[0].X - 12, pathPts[0].Y - 12, 24, 24),
                action.Text,
                AccentColor: action.Color ?? "#E8EAED",
                PathPoints: pathPts.ToArray(),
                AnchorHwnd: _refs.CurrentHwnd));
            return new(true, $"Placed numbered path ({pathPts.Count} steps).", StateMayHaveChanged: false);
        }
        SemanticElement? el = !string.IsNullOrWhiteSpace(action.Ref) ? _refs.Get(action.Ref) : null;
        ScreenRect bounds = el?.Bounds ?? (action.X.HasValue && action.Y.HasValue
            ? new ScreenRect(action.X.Value - 24, action.Y.Value - 16, 48, 32) : ScreenRect.Empty);
        if (bounds.IsEmpty) return new(false, "Invalid guide target id — reference an existing [id] from the screen map.", StateMayHaveChanged: false);
        AnnotationKind kind = op switch
        {
            "point" or "point_at" => AnnotationKind.PointAt,
            "circle" or "highlight_circle" => AnnotationKind.HighlightCircle,
            "arrow" => AnnotationKind.Arrow,
            "note" => AnnotationKind.Note,
            _ => AnnotationKind.HighlightRect,
        };
        SemanticElement? toEl = !string.IsNullOrWhiteSpace(action.ToRef) ? _refs.Get(action.ToRef) : null;
        string guideText = el is not null ? EnsureActionableGuideText(action.Text, el) : (action.Text ?? "Look here.");
        onAnnotate(new AnnotationItem($"ann_{Guid.NewGuid():N}"[..12], kind, bounds, guideText, el?.RefId,
            el?.RefId, bounds.CenterX, bounds.CenterY, toEl?.Bounds.CenterX, toEl?.Bounds.CenterY,
            AccentColor: action.Color ?? "#E8EAED", AnchorHwnd: el?.Hwnd ?? _refs.CurrentHwnd));
        return new(true, $"Placed {kind} guide on [{el?.RefId}]: {TrimCaption(guideText, 48)}", StateMayHaveChanged: false);
    }

    private SemanticElement? ResolveActionTarget(ComputerUseAction action) =>
        SmartHarness.ResolveElementSmart(_refs, _uia, action.Ref, action.Query, action.Zone, action.Op);

    internal static void CompactConversationMessages(
        List<(string Role, object Content)> messages,
        bool isChessMode,
        IReadOnlyList<AgentStepRecord> trace,
        IReadOnlyList<string> chessMoveHistory)
    {
        if (messages.Count <= 2) return;

        // In chess mode, strip stale board briefings from older turns so prompt tokens stay tiny (~1,800-2,500)
        // and fast across 100+ moves instead of bloating VRAM and latency.
        if (isChessMode)
        {
            for (int i = 1; i < messages.Count - 1; i++)
            {
                if (messages[i].Role != "user" || messages[i].Content is not string u) continue;
                int cut = u.IndexOf("\n\nCHESS BOARD DETECTED:", StringComparison.Ordinal);
                if (cut < 0) cut = u.IndexOf("\n\nVERIFIED BOARD STATE (FEN):", StringComparison.Ordinal);
                if (cut > 0)
                    messages[i] = ("user", u[..cut]);
            }

            // Keep [system, initial user, latest turn] (plus at most 1 previous assistant/user exchange = max 5 msgs)
            if (messages.Count > 6)
            {
                var tail = new List<(string Role, object Content)>();
                int startTail = Math.Max(2, messages.Count - 4);
                // Ensure tail starts on an assistant turn so [system, user, assistant, user...] strictly alternates!
                while (startTail < messages.Count && messages[startTail].Role != "assistant")
                    startTail++;
                for (int i = startTail; i < messages.Count; i++)
                    tail.Add(messages[i]);

                string moveSummary = chessMoveHistory.Count > 0
                    ? $"CHESS MOVES ({chessMoveHistory.Count}): {string.Join(" ", chessMoveHistory.TakeLast(32))}"
                    : "";
                var head = messages[0];
                string initGoal = messages[1].Content is string ig ? ig : "";
                int oldSummaryIdx = initGoal.IndexOf("\n\n[PROGRESS:", StringComparison.Ordinal);
                if (oldSummaryIdx >= 0) initGoal = initGoal[..oldSummaryIdx];
                if (!string.IsNullOrEmpty(moveSummary))
                    initGoal = $"{initGoal}\n\n[PROGRESS: {moveSummary}]";

                messages.Clear();
                messages.Add(head);
                messages.Add(("user", initGoal));
                messages.AddRange(tail);
            }
            return;
        }

        if (messages.Count > 18)
        {
            string summary = string.Join("; ", trace.TakeLast(6).Select(t => $"{t.StepNumber}:{t.Action.CompactSummary()}={(t.Succeeded ? "OK" : "FAIL")}"));
            int startTail = Math.Max(2, messages.Count - 6);
            // Strictly preserve [system, user, assistant, user...] alternation.
            while (startTail < messages.Count && messages[startTail].Role != "assistant")
                startTail++;
            var tail = messages.Skip(startTail).ToList();
            var head = messages[0];
            string initUser = messages[1].Content is string iu ? iu : "";
            int oldIdx = initUser.IndexOf("\n\nEARLIER STEPS:", StringComparison.Ordinal);
            if (oldIdx >= 0) initUser = initUser[..oldIdx];
            initUser = $"{initUser}\n\nEARLIER STEPS: {summary}";

            messages.Clear();
            messages.Add(head);
            messages.Add(("user", initUser));
            messages.AddRange(tail);
        }
    }

    private async Task<AgentRunResult?> RunVocaelaDirectAsync(ModelSlot vocaelaModel, bool cpuOnly, nint hwnd,
        string goal, ComputerUseSettings settings, Action<HudStatusUpdate> onStatus,
        Func<ApprovalRequest, CancellationToken, Task<bool>> requestApproval, CancellationToken cancellation)
    {
        SecurityLevel secLevel = settings.EffectiveSecurityLevel;
        var snapshot = _uia.CaptureSnapshot(hwnd);
        // Only treat the window as sensitive when the window itself is a password manager / credential vault.
        // Never block regular websites (e.g. LinkedIn profile pages) just because an unrelated hidden or nav element is redacted.
        if (secLevel != SecurityLevel.Turbo &&
            PrivacyRedactor.IsSensitiveWindow(snapshot.WindowTitle, snapshot.ProcessName, snapshot.CdpUrl))
        {
            return null; // Fall back to the main unified planner which handles approvals cleanly.
        }
        string title = hwnd != 0 ? UiaGroundingEngine.GetWindowTitle(hwnd) : "";
        string proc = hwnd != 0 ? UiaGroundingEngine.GetProcessName(hwnd) : "";
        onStatus(new(HudState.Thinking, "Grounding with Vocaela-500M…", title, title, "VOC"));

        byte[]? png = _ocr.CaptureVocaelaCropPngBytes(hwnd, null, out ScreenRect cropRect, maxDimension: 960);
        if (png is null || png.Length == 0 || cropRect.IsEmpty)
            return null;

        string raw;
        try
        {
            raw = await _engine.CompleteVocaelaActionAsync(
                vocaelaModel, VocaelaAdapter.SystemPrompt, PrivacyRedactor.RedactSecrets(goal), png, cpuOnly, cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _engine.LogDiagnosticError("VocaelaDirect", "Falling back to main planner", ex.Message);
            return null;
        }

        ComputerUseAction[] actions = VocaelaAdapter.ParseActions(raw, cropRect);
        if (actions.Length == 0)
            return null;

        int step = 1;
        string lastMsg = "Done.";
        foreach (ComputerUseAction act in actions)
        {
            if (act.Action == "done") { lastMsg = act.Summary ?? lastMsg; break; }
            if (act.Action == "ask") return new(false, act.Reason ?? "Need clarification.", _lastTrace.ToArray(), TargetProcess: proc, Goal: goal);
            var target = snapshot.Elements.FirstOrDefault(e => act.X is int x && act.Y is int y &&
                e.IsInteractive && e.Bounds.Contains(x, y));
            if (secLevel != SecurityLevel.Turbo)
            {
                bool isMutating = ReflexRouter.IsMutatingControlAction(act);
                var risk = _safety.EvaluateTier1(act, snapshot, target, goal);
                if (risk.Tier == RiskTier.Blocked)
                    return new(false, risk.Reason, _lastTrace.ToArray(), Goal: goal);
                if (risk.NeedsApproval(secLevel, isMutating) &&
                    !await requestApproval(new(
                        secLevel == SecurityLevel.Asking && risk.Tier != RiskTier.ConfirmRequired ? "Approve action?" : "Approve visual action?",
                        secLevel == SecurityLevel.Asking && risk.Tier != RiskTier.ConfirmRequired ? "asking_mode" : risk.Category,
                        secLevel == SecurityLevel.Asking && risk.Tier != RiskTier.ConfirmRequired ? $"Asking mode is enabled. Confirm before executing {act.CompactSummary()}." : risk.Reason,
                        risk.Preview, false, CanScopeApprove: false), cancellation).ConfigureAwait(false))
                    return new(false, "Visual action denied.", _lastTrace.ToArray(), Goal: goal);
            }
            cancellation.ThrowIfCancellationRequested();
            onStatus(new(HudState.Acting, MicroPlanExecutor.FriendlyCaption(act, target), null, title, "VOC"));
            ToolExecutionResult exec = await ExecuteActionAsync(act, snapshot, true, null, cancellation).ConfigureAwait(false);
            lastMsg = exec.Message;
            _lastTrace.Add(new(step++, act, exec.Succeeded, exec.Message, exec.StateMayHaveChanged, DateTimeOffset.UtcNow));
            if (!exec.Succeeded) return new(false, exec.Message, _lastTrace.ToArray(), TargetProcess: proc, Goal: goal);
        }
        onStatus(new(HudState.Done, "Done", lastMsg, title, "VOC"));
        TranscriptEvent?.Invoke("assistant", lastMsg);
        return new(true, lastMsg, _lastTrace.ToArray(), TargetProcess: proc, Goal: goal);
    }

    private async Task<(nint Hwnd, ToolExecutionResult? LaunchResult)> TryPreLaunchNamedAppAsync(string goal, nint currentHwnd, Action<HudStatusUpdate> onStatus, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(goal)) return (0, null);
        string? appName = ExtractOpeningAppAlias(goal);
        if (appName is null) return (0, null);
        if (currentHwnd != 0 && OsFastPath.WindowMatchesApp(currentHwnd, appName) && OsFastPath.IsWindowFullyLoaded(currentHwnd))
        {
            var alreadyRes = new ToolExecutionResult(true, $"Focused already-open '{appName}' -> \"{UiaGroundingEngine.GetWindowTitle(currentHwnd)}\" (0x{currentHwnd:X}).", true, ExtractedData: "STATE:ALREADY_OPEN");
            _lastTrace.Add(new(1, new("app", Op: "open", Target: appName), true, alreadyRes.Message, false, DateTimeOffset.UtcNow));
            return (currentHwnd, alreadyRes);
        }

        string currentTitle = currentHwnd != 0 ? UiaGroundingEngine.GetWindowTitle(currentHwnd) : "";
        string key = NormalizeAppKey(appName);
        _inFlightAppLaunches[key] = _clock();
        onStatus(new(HudState.Acting, $"Opening {appName}…", null, currentTitle, "FAST"));
        ToolExecutionResult res = await _os.LaunchAppAsync(appName, cancellation,
            msg => onStatus(new(HudState.Acting, msg, null, currentTitle, "FAST"))).ConfigureAwait(false);
        if (res.ExtractedData is "STATE:READY" or "STATE:ALREADY_OPEN" or "STATE:FAILED")
            _inFlightAppLaunches.Remove(key);
        _lastTrace.Add(new(1, new("app", Op: "open", Target: appName), res.Succeeded, res.Message, res.Succeeded, DateTimeOffset.UtcNow));
        if (!res.Succeeded) return (0, res);

        nint found = OsFastPath.FindWindow(appName);
        if (found == 0 && res.ExtractedData != "STATE:LOADING")
            found = UiaGroundingEngine.ForegroundWindowHandle();
        if (found != 0 && !UiaGroundingEngine.GetProcessName(found).Equals("Nothing", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsPureAppOpenGoal(goal, out _))
            {
                string prettyApp = DisplayAppName(appName);
                var hydrateEnd = DateTime.UtcNow.AddMilliseconds(6000);
                bool notifiedHydrate = false;
                while (DateTime.UtcNow < hydrateEnd)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (OsFastPath.IsWindowFullyLoaded(found))
                    {
                        SemanticSnapshot probe = _uia.CaptureSnapshot(found, resetRefs: false, maxNodes: 20);
                        if (!probe.IsSparseTree && probe.Elements.Length >= 3) break;
                    }
                    if (!notifiedHydrate)
                    {
                        notifiedHydrate = true;
                        onStatus(new(HudState.Acting, $"Waiting for {prettyApp} UI to load…", null, prettyApp, "FAST"));
                    }
                    await Task.Delay(300, cancellation).ConfigureAwait(false);
                }
            }
            return (found, res);
        }
        return (0, res);
    }

    private ToolExecutionResult ExecuteSay(ComputerUseAction action, nint hwnd)
    {
        if (_labels is null) return new(false, "Label overlay unavailable.", StateMayHaveChanged: false);
        string text = (action.Text ?? action.Summary ?? action.Reason ?? "").Trim();
        if (string.IsNullOrEmpty(text) && string.IsNullOrWhiteSpace(action.ColorHex) && string.IsNullOrWhiteSpace(action.BackgroundHex) && !action.Scale.HasValue && !action.FontPt.HasValue && string.IsNullOrWhiteSpace(action.Anchor))
            return new(false, "say requires text or a style change.", StateMayHaveChanged: false);
        LiveLabelState lbl = _labels.Say(text, action.LabelId, action.Anchor, action.Style, action.ColorHex, null, action.Scale,
            isStreaming: false, waitForReply: action.WaitForReply, ttlSec: action.TtlSec, pinned: action.Pinned,
            targetHwnd: hwnd, backgroundHex: action.BackgroundHex, fontPt: action.FontPt,
            rememberAnchor: !string.IsNullOrWhiteSpace(action.Anchor) && LabelLayoutEngine.IsGlobalPreferenceAnchor(action.Anchor) &&
                            (_activeGoalLower.Contains("remember") || _activeGoalLower.Contains("always") || _activeGoalLower.Contains("from now on")),
            allowDetailed: LabelLayoutEngine.IsDetailedRequest(_activeGoalLower),
            taskTopic: string.Join(" ", LabelOverlayManager.ExtractTopicKeywords(_activeGoalLower)));
        return new(true, $"Displayed label [{lbl.Id}] ({lbl.Style.ToString().ToLowerInvariant()}, {(lbl.Pinned ? "pinned" : "auto-fade")}).", StateMayHaveChanged: false);
    }

    private ToolExecutionResult ExecuteLabelEdit(ComputerUseAction action, nint hwnd)
    {
        if (_labels is null) return new(false, "Label overlay unavailable.", StateMayHaveChanged: false);
        LiveLabelState? updated = _labels.EditLabel(
            action.LabelId ?? action.Target, action.Text, action.Anchor, action.Style,
            action.ColorHex, action.BackgroundHex, null, action.Scale, action.FontPt,
            action.Pinned, action.TtlSec, targetHwnd: hwnd);
        return updated is not null
            ? new(true, $"Updated label [{updated.Id}] ({updated.Anchor}, {updated.Scale:0.0}x).", StateMayHaveChanged: false)
            : new(false, $"No active label matching '{action.LabelId ?? action.Target ?? "last"}'.", StateMayHaveChanged: false);
    }

    private ToolExecutionResult ExecuteWidget(ComputerUseAction action, nint hwnd)
    {
        if (_labels is null) return new(false, "Label overlay unavailable.", StateMayHaveChanged: false);
        string op = (action.Op ?? "scoreboard").ToLowerInvariant();
        if (op == "checklist" || (op != "timer" && op != "clock" && op != "countdown" && op != "stopwatch" && action.Items is { Length: > 0 }))
            return ExecuteChecklist(action, hwnd);
        if (op is "timer" or "countdown" or "stopwatch")
        {
            int secs = action.DurationSec ?? SmartHarness.ParseDurationSeconds(action.Text) ?? SmartHarness.ParseDurationSeconds(_activeGoalLower) ?? 60;
            var t = _labels.UpsertTimer(action.LabelId, action.Text ?? "Timer", secs, true, action.Anchor ?? "top_right", hwnd);
            return new(true, $"Started timer [{t.Id}] ({t.TimerRemainingSec}s) — already visible on screen.", StateMayHaveChanged: false);
        }
        if (op == "clock")
        {
            var c = _labels.UpsertClock(action.LabelId, action.Text, action.Anchor ?? "top_right", hwnd);
            return new(true, $"Displayed live clock [{c.Id}].", StateMayHaveChanged: false);
        }
        if (op is "inc_a" or "inc_b" or "reset")
        {
            int delta = action.Delta ?? 1;
            var cur = _labels.Snapshot().FirstOrDefault(l => l.Kind == "scoreboard" && l.FadeStartTicks == 0);
            int a = op == "reset" ? 0 : (cur?.ScoreA ?? 0) + (op == "inc_a" ? delta : 0);
            int b = op == "reset" ? 0 : (cur?.ScoreB ?? 0) + (op == "inc_b" ? delta : 0);
            int r = op == "reset" ? 1 : (cur?.Round ?? 0) + 1;
            var sb = _labels.UpsertScoreboard(action.LabelId ?? cur?.Id, action.Text ?? cur?.Text ?? "Scoreboard", cur?.ScoreAName ?? "You", a, cur?.ScoreBName ?? "Nothing", b, r, action.Anchor, hwnd);
            return new(true, $"Scoreboard [{sb.Id}]: {sb.ScoreAName} {sb.ScoreA}–{sb.ScoreB} {sb.ScoreBName}.", StateMayHaveChanged: false);
        }
        var created = _labels.UpsertScoreboard(action.LabelId, action.Text ?? "Scoreboard", "You", 0, "Nothing", 0, 1, action.Anchor ?? "top_right", hwnd);
        return new(true, $"Displayed scoreboard [{created.Id}].", StateMayHaveChanged: false);
    }

    private ToolExecutionResult ExecuteDraw(ComputerUseAction action, nint hwnd, Action<AnnotationItem>? onAnnotate)
    {
        if (onAnnotate is null) return new(false, "Overlay drawer unavailable.", StateMayHaveChanged: false);
        string op = (action.Op ?? "rect").ToLowerInvariant();
        if (op is "clear" or "remove")
        {
            if (_labels is not null)
            {
                string q = op == "clear"
                    ? "clear all annotations"
                    : $"remove {action.Color ?? ""} {action.Target ?? action.Text ?? "annotation"}".Trim();
                bool ok = _labels.TryHandleAnnotationCommand(q, q.ToLowerInvariant(), hwnd);
                if (ok) return new(true, $"Removed annotation(s) ({q}).", StateMayHaveChanged: false);
            }
            if (op == "clear") { _onWalkthroughControl?.Invoke("clear"); return new(true, "Cleared annotations.", StateMayHaveChanged: false); }
            return new(false, "No matching annotation found to remove.", StateMayHaveChanged: false);
        }

        SemanticElement? el = !string.IsNullOrWhiteSpace(action.Ref) ? _refs.Get(action.Ref) : null;
        ScreenRect client = ScreenCaptureEngine.GetCaptureFrameBounds(hwnd);
        if (client.IsEmpty)
            client = new ScreenRect(
                System.Windows.Forms.SystemInformation.VirtualScreen.Left,
                System.Windows.Forms.SystemInformation.VirtualScreen.Top,
                System.Windows.Forms.SystemInformation.VirtualScreen.Width,
                System.Windows.Forms.SystemInformation.VirtualScreen.Height);

        int? fx = null, fy = null, tx = null, ty = null;
        ScreenRect bounds;
        if (action.NormX.HasValue && action.NormY.HasValue)
        {
            var (p0x, p0y) = ActionActuator.MapNormalizedToClient(client, action.NormX.Value, action.NormY.Value);
            if (action.ToNormX.HasValue && action.ToNormY.HasValue)
            {
                var (p1x, p1y) = ActionActuator.MapNormalizedToClient(client, action.ToNormX.Value, action.ToNormY.Value);
                fx = p0x; fy = p0y; tx = p1x; ty = p1y;
                bounds = new ScreenRect(Math.Min(p0x, p1x), Math.Min(p0y, p1y), Math.Max(24, Math.Abs(p1x - p0x)), Math.Max(20, Math.Abs(p1y - p0y)));
            }
            else
            {
                int half = op is "underline" or "line" ? 130 : 72;
                int halfH = op is "underline" or "line" ? 14 : 72;
                bounds = new ScreenRect(p0x - half, p0y - halfH, half * 2, halfH * 2);
            }
        }
        else if (el is not null && !el.Bounds.IsEmpty)
        {
            bounds = el.Bounds;
            if (op is "arrow" or "curved_arrow" or "line")
            {
                fx = bounds.X - 80; fy = bounds.Y - 55;
                tx = bounds.CenterX; ty = bounds.CenterY;
            }
        }
        else
        {
            bounds = client;
        }
        if (bounds.IsEmpty) return new(false, "No target region to draw on.", StateMayHaveChanged: false);

        AnnotationKind kind = op switch
        {
            "circle" => AnnotationKind.HighlightCircle,
            "curved_arrow" => AnnotationKind.CurvedArrow,
            "arrow" => AnnotationKind.Arrow,
            "underline" => AnnotationKind.Underline,
            "line" => AnnotationKind.Line,
            "bracket" => AnnotationKind.Bracket,
            "star" => AnnotationKind.Star,
            "text" => AnnotationKind.Text,
            "checkmark" => AnnotationKind.Checkmark,
            "cross" => AnnotationKind.Cross,
            _ => AnnotationKind.RectOutline,
        };
        string resolvedColor = LabelLayoutEngine.TryParseColor(action.Color) is { } parsed
            ? $"#{parsed.R:X2}{parsed.G:X2}{parsed.B:X2}"
            : (action.Color ?? "#34C759");
        onAnnotate(new AnnotationItem(
            $"draw_{Guid.NewGuid():N}"[..12],
            kind,
            bounds,
            action.Text,
            FromX: fx, FromY: fy, ToX: tx, ToY: ty,
            AccentColor: resolvedColor,
            AnchorHwnd: hwnd,
            StrokeWidth: 3.4));
        return new(true, $"Drew persistent {resolvedColor} {kind} annotation.", StateMayHaveChanged: false);
    }

    private ToolExecutionResult ExecuteChecklist(ComputerUseAction action, nint hwnd)
    {
        if (_labels is null) return new(false, "Label overlay unavailable.", StateMayHaveChanged: false);
        LiveLabelState lbl = _labels.UpsertChecklist(action.LabelId, action.Text, action.Items, action.CheckIndices, action.Anchor ?? "side_right", hwnd);
        return new(true, $"Updated checklist [{lbl.Id}] ({lbl.CheckedIndices?.Length ?? 0}/{lbl.Items?.Length ?? 0} done).", StateMayHaveChanged: false);
    }

    private ToolExecutionResult ExecuteCallout(ComputerUseAction action, nint hwnd)
    {
        if (_labels is null) return new(false, "Label overlay unavailable.", StateMayHaveChanged: false);
        var items = action.CalloutItems ?? [];
        if (items.Length == 0) return new(false, "callout requires callout_items.", StateMayHaveChanged: false);
        LiveLabelState lbl = _labels.ShowCallouts(items, action.Anchor ?? "auto", hwnd);
        return new(true, $"Drew {lbl.Callouts?.Length ?? 0} leader-line callout(s) [{lbl.Id}].", StateMayHaveChanged: false);
    }

    private ToolExecutionResult ExecuteClearLabel(ComputerUseAction action)
    {
        if (_labels is null) return new(false, "Label overlay unavailable.", StateMayHaveChanged: false);
        string rawTarget = (action.LabelId ?? action.Target ?? "all").Trim();
        string target = string.IsNullOrEmpty(rawTarget) ||
                        rawTarget.Equals("labels", StringComparison.OrdinalIgnoreCase) ||
                        rawTarget.Equals("all labels", StringComparison.OrdinalIgnoreCase) ||
                        rawTarget.Equals("everything", StringComparison.OrdinalIgnoreCase)
            ? "all"
            : rawTarget;
        if (target.Equals("guide", StringComparison.OrdinalIgnoreCase))
        {
            _onWalkthroughControl?.Invoke("clear");
            return new(true, "Cleared guide highlights and walkthrough.", StateMayHaveChanged: false);
        }
        if (target.Contains("annotation", StringComparison.OrdinalIgnoreCase) || target.Contains("drawing", StringComparison.OrdinalIgnoreCase))
        {
            _labels.TryHandleAnnotationCommand("clear annotations", "clear annotations", 0);
            return new(true, "Cleared all persistent annotations.", StateMayHaveChanged: false);
        }
        if (_labels.TryHandleAnnotationCommand($"remove {target}", $"remove {target}".ToLowerInvariant(), 0))
            return new(true, $"Removed annotation matching '{target}'.", StateMayHaveChanged: false);
        int count = _labels.Dismiss(target, emitTranscript: true);
        if (target.Equals("all", StringComparison.OrdinalIgnoreCase))
            _onWalkthroughControl?.Invoke("clear");
        return new(true, count > 0 || target.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? $"Cleared {(count > 0 ? $"{count} label(s)" : "marks")}."
            : $"No active label matching '{target}'.", StateMayHaveChanged: false);
    }

    private async Task StreamLabelReplyAsync(string fullText, string? anchor, string style, nint hwnd, CancellationToken ct)
    {
        if (_labels is null) return;
        bool allowDetail = LabelLayoutEngine.IsDetailedRequest(_activeGoalLower);
        string compactText = allowDetail ? fullText : LabelLayoutEngine.CompactLabelText(fullText, allowDetailed: false, LabelLayoutEngine.ParseStyle(style, "label"));
        LiveLabelState lbl = _labels.Say("", anchor: anchor, style: style, isStreaming: true, ttlSec: 12, targetHwnd: hwnd, emitTranscript: false,
            allowDetailed: allowDetail, taskTopic: string.Join(" ", LabelOverlayManager.ExtractTopicKeywords(_activeGoalLower)));
        var sb = new StringBuilder();
        string[] words = compactText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (string w in words)
        {
            if (ct.IsCancellationRequested) break;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(w);
            _labels.UpdateStreamingText(lbl.Id, sb.ToString(), done: false, hwnd);
            await Task.Delay(38, ct).ConfigureAwait(false);
        }
        _labels.UpdateStreamingText(lbl.Id, compactText, done: true, hwnd);
    }

    private async Task<string?> HandOffHumanCheckAsync(nint activeHwnd, string windowTitle, Action<HudStatusUpdate> onStatus, CancellationToken cancellation)
    {
        const string promptText = "Please complete the human check, then say \"done\".";
        if (_labels is not null && _waitForReply is not null)
        {
            LiveLabelState lbl = _labels.Say(promptText, anchor: null, style: "card", waitForReply: true, targetHwnd: activeHwnd);
            onStatus(new(HudState.WaitingForReply, "Human check required", promptText, windowTitle, "CHECK"));
            try { return await _waitForReply(promptText, null, cancellation).ConfigureAwait(false); }
            finally { _labels.Dismiss(lbl.Id, emitTranscript: false); }
        }
        return null;
    }

    private async Task<(bool Succeeded, string Text)> RunWebcamQuestionAsync(
        ModelSlot activeModel, bool cpuOnly, nint activeHwnd, string question,
        ComputerUseSettings settings, Action<HudStatusUpdate> onStatus, CancellationToken cancellation)
    {
        if (!settings.EnableWebcamVision)
        {
            const string disabledMsg = "Webcam vision is disabled in Computer Use settings.";
            await StreamLabelReplyAsync(disabledMsg, null, "pill", activeHwnd, cancellation).ConfigureAwait(false);
            onStatus(new(HudState.Ready, "Webcam disabled", disabledMsg, GroundingBadge: "CAM"));
            return (false, disabledMsg);
        }

        ModelSlot? vis = activeModel.Vision && !VocaelaAdapter.IsVocaelaModel(activeModel) ? activeModel : _getVisionModel?.Invoke();
        if (vis is null)
        {
            const string noVis = "No vision model configured. Select Qwen3.5-2B in Settings → Optional Vision QA model.";
            await StreamLabelReplyAsync(noVis, null, "card", activeHwnd, cancellation).ConfigureAwait(false);
            onStatus(new(HudState.Error, "No vision model", noVis, GroundingBadge: "CAM"));
            return (false, noVis);
        }

        var sw = Stopwatch.StartNew();
        onStatus(new(HudState.Thinking, "Looking via webcam…", GroundingBadge: "CAM"));
        (byte[]? png, string? capErr) = await ScreenVisionAndQr.CaptureWebcamFramePngAsync(768, cancellation).ConfigureAwait(false);
        if (png is null || png.Length == 0)
        {
            string err = capErr ?? "Could not capture a frame from the webcam.";
            await StreamLabelReplyAsync(err, null, "card", activeHwnd, cancellation).ConfigureAwait(false);
            onStatus(new(HudState.Error, "Webcam unavailable", err, GroundingBadge: "CAM"));
            return (false, err);
        }

        string safe;
        try
        {
            onStatus(new(HudState.Thinking, "Analyzing camera frame…", GroundingBadge: "CAM"));
            string answer = await _engine.CompleteStructuredAsync(
                vis,
                "You are looking through the user's laptop webcam at one fresh on-demand frame. Reply naturally and concisely in 1-2 short sentences. If the image is dark, blocked, or empty, say so honestly.",
                question, null, cpuOnly, 180, 0.2, _ => { }, cancellation,
                optionalImagePng: png, allowThinking: false).ConfigureAwait(false);
            safe = PrivacyRedactor.RedactSecrets(answer.Trim());
        }
        finally { Array.Clear(png, 0, png.Length); }

        if (string.IsNullOrWhiteSpace(safe)) safe = "I captured a webcam frame, but got an empty response.";
        sw.Stop();
        await StreamLabelReplyAsync(safe, null, safe.Length <= 80 ? "pill" : "card", activeHwnd, cancellation).ConfigureAwait(false);
        onStatus(new(HudState.Done, "Webcam checked", safe, GroundingBadge: "CAM", LastStepMs: sw.Elapsed.TotalMilliseconds));
        return (true, safe);
    }

    // Forwarding internal static entrypoints to preserve full compatibility with ComputerUseController & tests.
    internal static AnnotationItem[] ParseAndNormalizeGuidePlan(string raw, ElementRefTable refs, int maxSteps = 6) =>
        TieredPlanner.ParseAndNormalizeGuidePlan(raw, refs, maxSteps);
    internal static string EnsureActionableGuideText(string? raw, SemanticElement el) =>
        TieredPlanner.EnsureActionableGuideText(raw, el);
    internal static string DisplayAppName(string alias) => ReflexRouter.DisplayAppName(alias);
    internal static string NormalizeAppKey(string raw) => ReflexRouter.NormalizeAppKey(raw);
    internal static bool IsPureAppOpenGoal(string goal, out string? appName) => ReflexRouter.IsPureAppOpenGoal(goal, out appName);
    internal static string? ExtractOpeningAppAlias(string goal) => ReflexRouter.ExtractOpeningAppAlias(goal);
    internal static string FormatInitialUserMessage(string goal, IEnumerable<string> extraContext, string formattedSkeleton) =>
        TieredPlanner.FormatInitialUserMessage(goal, extraContext, formattedSkeleton);
    internal static bool IsBrowserAddressBar(SemanticElement? el, SemanticSnapshot snap) => LoopRecovery.IsBrowserAddressBar(el, snap);
    internal static bool IsBrowserAddressOrSearchBar(SemanticElement? el, SemanticSnapshot snap) => LoopRecovery.IsBrowserAddressOrSearchBar(el, snap);
    internal static string SanitizeSearchQuery(string raw, SemanticElement? targetEl, string goal) => LoopRecovery.SanitizeSearchQuery(raw, targetEl, goal);
    internal static bool DetectActionCycle(IReadOnlyList<(string Sig, string WindowTitle, string? ResultMarker)> history, out string? description) =>
        LoopRecovery.DetectActionCycle(history, out description);
    internal static string BuildLoopStopSummary(int totalSteps, string cycleDesc, IReadOnlyList<AgentStepRecord> trace) =>
        LoopRecovery.BuildLoopStopSummary(totalSteps, cycleDesc, trace);
    internal static string BuildTurnLimitSummary(int maxTurns, bool unlimited, IReadOnlyList<AgentStepRecord> trace) =>
        LoopRecovery.BuildTurnLimitSummary(maxTurns, unlimited, trace);
    internal static string[] FindMissingRequiredFormFields(string formSummary, string goal, FormProfile? profile) =>
        LoopRecovery.FindMissingRequiredFormFields(formSummary, goal, profile);
    internal static bool IsPrematureDoneSummary(string? summary) => LoopRecovery.IsPrematureDoneSummary(summary);
    internal static bool VerifyGoalBeforeDone(string goal, nint activeHwnd, SemanticSnapshot? currentSnap, IReadOnlyList<AgentStepRecord> trace, out string? rejectReason, Func<string, bool>? isAppWindowOpen = null) =>
        LoopRecovery.VerifyGoalBeforeDone(goal, activeHwnd, currentSnap, trace, out rejectReason, isAppWindowOpen);
    internal static bool TryExtractOnScreenLabelRequest(string prompt, out string? labelText) =>
        ReflexRouter.TryExtractOnScreenLabelRequest(prompt, out labelText);
    internal static bool NeedsUnifiedPlanner(string goal) => ReflexRouter.NeedsUnifiedPlanner(goal);
    internal static bool LooksCompoundMultitask(string goal) => ReflexRouter.LooksCompoundMultitask(goal);
    internal static bool IsGuideOnlyNoClickGoal(string goal) => ReflexRouter.IsGuideOnlyNoClickGoal(goal);
    internal static bool IsMutatingControlAction(ComputerUseAction action) => ReflexRouter.IsMutatingControlAction(action);
    internal static bool IsScreenQuestionOnly(string goal) => ReflexRouter.IsScreenQuestionOnly(goal);
    internal static bool ContainsHumanCheck(string? text) => LoopRecovery.ContainsHumanCheck(text);
    internal static bool IsWebcamGoal(string goalLower) => ReflexRouter.IsWebcamGoal(goalLower);

    private static string TrimCaption(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
