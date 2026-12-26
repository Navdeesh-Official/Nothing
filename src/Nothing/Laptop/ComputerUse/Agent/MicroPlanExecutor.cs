using System.Collections.Concurrent;
using System.Diagnostics;

namespace Nothing.ComputerUse;

internal sealed record BatchExecutionContext(
    string Goal,
    string GoalLower,
    ComputerUseSettings Settings,
    bool Unlimited,
    int MaxTurns,
    string Badge,
    nint ActiveHwnd,
    SemanticSnapshot CurrentSnap,
    string? LastTargetProcess,
    bool WalkthroughStarted,
    bool LabelPlaced,
    int StepCounter,
    FormProfile? ActiveProfile,
    HashSet<string> MissingRequiredFields,
    DateTimeOffset Now,
    bool CpuOnly,
    ModelSlot ActiveModel,
    ModelSlot? VocaelaGrounder,
    List<InferenceTimings> TimingLog,
    List<AgentStepRecord> Trace,
    Action<HudStatusUpdate> OnStatus,
    Func<ApprovalRequest, CancellationToken, Task<bool>> RequestApproval,
    Action<AnnotationItem>? OnAnnotate,
    Func<ApprovalRequest, CancellationToken, Task<ApprovalDecision>>? RequestScopedApproval = null,
    HashSet<string>? ScopedApprovedApps = null,
    bool UntrustedInjectionDetected = false);

internal sealed record BatchExecutionResult(
    bool Terminal,
    AgentRunResult? TerminalResult,
    List<string> Observations,
    string? ExtraHint,
    bool AnyStateChange,
    bool AnyExecuted,
    bool LastActionWasLoading,
    nint ActiveHwnd,
    string? LastTargetProcess,
    bool WalkthroughStarted,
    bool LabelPlaced,
    int StepCounter,
    string Goal,
    bool InterruptedMidBatch = false,
    string? InterruptReason = null);

/// <summary>
/// Listens during a 2–3 step micro-plan batch for unexpected UIA3 WindowOpened, FocusChanged,
/// or StructureChanged events plus fast DXGI dirty-rect hash changes so remaining steps abort
/// in &lt; 10 ms when a modal dialog, UAC prompt, error toast, or focus steal pops up.
/// </summary>
internal sealed class BatchEventWatcher : IDisposable
{
    private readonly UiaGroundingEngine _uia;
    private readonly ScreenCaptureEngine? _capture;
    private readonly nint _expectedHwnd;
    private readonly Func<nint, string> _getProcessName;
    private readonly bool _allowWindowSwitch;
    private readonly ulong _baselineHash;
    private readonly ScreenRect _watchRect;
    private volatile bool _aborted;
    private string? _abortReason;
    private volatile bool _structureChanged;
    private long _abortTimestampTicks;
    private bool _disposed;

    public bool IsAborted => _aborted;
    public string? AbortReason => _abortReason;
    public bool StructureChanged => _structureChanged;
    public long AbortTimestampTicks => Interlocked.Read(ref _abortTimestampTicks);

    public BatchEventWatcher(
        UiaGroundingEngine uia,
        ScreenCaptureEngine? capture,
        nint expectedHwnd,
        ScreenRect watchRect,
        bool allowWindowSwitch,
        Func<nint, string>? getProcessName = null)
    {
        _uia = uia;
        _capture = capture;
        _expectedHwnd = expectedHwnd;
        _watchRect = watchRect;
        _allowWindowSwitch = allowWindowSwitch;
        _getProcessName = getProcessName ?? UiaGroundingEngine.GetProcessName;
        if (_capture is not null && !watchRect.IsEmpty)
        {
            var frame = _capture.CaptureScreenRect(watchRect, expectedHwnd);
            _baselineHash = frame?.PerceptualHash ?? 0;
        }
        _uia.WindowOpenedOrChangedEvent += OnWindowEvent;
        _uia.UserInteractionDetectedEx += OnFocusEvent;
        _uia.TreeSettledEvent += OnStructureChanged;
    }

    private void OnWindowEvent(nint hwnd, int eventId)
    {
        if (_allowWindowSwitch || _aborted) return;
        if (eventId != Uia3.UIA_Window_WindowOpenedEventId) return;
        if (hwnd != 0 && hwnd == _expectedHwnd) return;
        if (hwnd != 0 && _getProcessName(hwnd).Equals("Nothing", StringComparison.OrdinalIgnoreCase)) return;
        TripAbort("Unexpected modal or dialog opened mid-batch");
    }

    private void OnFocusEvent(UserInteractionEvent evt)
    {
        if (_allowWindowSwitch || _aborted) return;
        if (evt.RootHwnd == 0 || evt.RootHwnd == _expectedHwnd) return;
        if (_getProcessName(evt.RootHwnd).Equals("Nothing", StringComparison.OrdinalIgnoreCase)) return;
        TripAbort("Focus changed unexpectedly mid-batch");
    }

    private void OnStructureChanged() => _structureChanged = true;

    public void TripAbort(string reason)
    {
        if (_aborted) return;
        _abortReason = reason;
        Interlocked.Exchange(ref _abortTimestampTicks, Stopwatch.GetTimestamp());
        _aborted = true;
    }

    internal void SimulateWindowOpened(nint newHwnd) => OnWindowEvent(newHwnd, Uia3.UIA_Window_WindowOpenedEventId);
    internal void SimulateFocusChanged(nint newRootHwnd) => OnFocusEvent(new UserInteractionEvent(newRootHwnd, newRootHwnd, "", ScreenRect.Empty, 0));

    public bool CheckFastDirtyRectAbort(bool stepMayChangeWindow)
    {
        if (_aborted) return true;
        if (stepMayChangeWindow || _allowWindowSwitch || _capture is null || _baselineHash == 0 || _watchRect.IsEmpty)
            return false;
        CapturedFrame? frame = _capture.CaptureScreenRect(_watchRect, _expectedHwnd);
        if (frame is null) return false;
        if (ScreenCaptureEngine.HammingDistance(_baselineHash, frame.PerceptualHash) >= 20)
        {
            TripAbort("Target window pixels shifted dramatically mid-batch");
            return true;
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _uia.WindowOpenedOrChangedEvent -= OnWindowEvent;
        _uia.UserInteractionDetectedEx -= OnFocusEvent;
        _uia.TreeSettledEvent -= OnStructureChanged;
    }
}

/// <summary>
/// Executes 1–3 step micro-plan batches with live steering checks, safety gates,
/// continuous UIA3 WindowOpened/FocusChanged/StructureChanged + DXGI dirty-rect mid-batch verification,
/// anti-hallucination guards, and verification notes.
/// </summary>
internal interface IActionExecutor
{
    Task<BatchExecutionResult> ExecuteBatchAsync(ComputerUseAction[] batch, BatchExecutionContext ctx,
        LoopRecovery recovery, Stopwatch turnSw, CancellationToken cancellation);
}

internal sealed class MicroPlanExecutor : IActionExecutor
{
    private readonly ElementRefTable _refs;
    private readonly UiaGroundingEngine _uia;
    private readonly OsFastPath _os;
    private readonly ISafetyPolicy _safety;
    private readonly LabelOverlayManager? _labels;
    private readonly ScreenCaptureEngine? _capture;
    private readonly Func<string, ScreenRect?, CancellationToken, Task<string?>>? _waitForReply;
    private readonly Func<ComputerUseAction, SemanticSnapshot?, bool, Action<AnnotationItem>?, CancellationToken, ModelSlot?, bool, ModelSlot?, Action<HudStatusUpdate>?, Task<ToolExecutionResult>> _executeAction;
    private readonly Func<ComputerUseAction, SemanticElement?> _resolveTarget;
    private readonly Func<bool> _shouldAbortBatch;
    private readonly Func<bool> _awaitingVoiceInput;
    private readonly ConcurrentQueue<string> _steeringQueue;

    private readonly Action<ComputerUseAction, SemanticElement?, string, string?, bool, string, string?>? _onStepTransition;

    public MicroPlanExecutor(
        ElementRefTable refs,
        UiaGroundingEngine uia,
        OsFastPath os,
        ISafetyPolicy safety,
        LabelOverlayManager? labels,
        Func<string, ScreenRect?, CancellationToken, Task<string?>>? waitForReply,
        Func<ComputerUseAction, SemanticSnapshot?, bool, Action<AnnotationItem>?, CancellationToken, ModelSlot?, bool, ModelSlot?, Action<HudStatusUpdate>?, Task<ToolExecutionResult>> executeAction,
        Func<ComputerUseAction, SemanticElement?> resolveTarget,
        Func<bool> shouldAbortBatch,
        ConcurrentQueue<string> steeringQueue,
        ScreenCaptureEngine? capture = null,
        Func<bool>? awaitingVoiceInput = null,
        Action<ComputerUseAction, SemanticElement?, string, string?, bool, string, string?>? onStepTransition = null)
    {
        _refs = refs;
        _uia = uia;
        _os = os;
        _safety = safety;
        _labels = labels;
        _capture = capture;
        _waitForReply = waitForReply;
        _executeAction = executeAction;
        _resolveTarget = resolveTarget;
        _shouldAbortBatch = shouldAbortBatch;
        _awaitingVoiceInput = awaitingVoiceInput ?? (() => false);
        _steeringQueue = steeringQueue;
        _onStepTransition = onStepTransition;
    }

    public async Task<BatchExecutionResult> ExecuteBatchAsync(
        ComputerUseAction[] batch,
        BatchExecutionContext ctx,
        LoopRecovery recovery,
        Stopwatch turnSw,
        CancellationToken cancellation)
    {
        var batchObs = new List<string>(batch.Length);
        bool anyStateChange = false;
        bool anyExecuted = false;
        bool lastActionWasLoading = false;
        bool walkthroughStarted = ctx.WalkthroughStarted;
        bool labelPlaced = ctx.LabelPlaced;
        nint activeHwnd = ctx.ActiveHwnd;
        string? lastTargetProcess = ctx.LastTargetProcess;
        int stepCounter = ctx.StepCounter;
        string goal = ctx.Goal;
        string goalLower = ctx.GoalLower;
        string? extraHint = null;
        bool interruptedMidBatch = false;
        string? interruptReason = null;
        SemanticSnapshot currentSnap = ctx.CurrentSnap;

        bool allowWinSwitch = batch.Any(a => a.Action == "app" || (a.Action is "web" or "see" && a.Op is "go" or "navigate" or "lens"));
        using var watcher = batch.Length > 1
            ? new BatchEventWatcher(_uia, _capture, activeHwnd, currentSnap.WindowBounds, allowWinSwitch)
            : null;

        for (int bi = 0; bi < batch.Length; bi++)
        {
            cancellation.ThrowIfCancellationRequested();

            if (_shouldAbortBatch() || !_steeringQueue.IsEmpty)
            {
                batchObs.Add("Stopped remaining batched steps due to user steering.");
                break;
            }
            if (bi > 0 && watcher is { IsAborted: true })
            {
                interruptedMidBatch = true;
                interruptReason = watcher.AbortReason ?? "Unexpected window change";
                batchObs.Add($"Aborted remaining batch steps: {interruptReason}; re-grounding immediately.");
                break;
            }

            ComputerUseAction action = batch[bi];
            stepCounter++;

            // Prevent intra-batch duplicate clicks/toggles/fills on non-repeatable controls (e.g. accidental double Submit in one batch).
            if (bi > 0 &&
                string.Equals(action.CompactSummary(), batch[bi - 1].CompactSummary(), StringComparison.OrdinalIgnoreCase) &&
                LoopRecovery.IsLikelyNonRepeatableControl(action, !string.IsNullOrWhiteSpace(action.Ref) ? _refs.Get(action.Ref) : null))
            {
                anyStateChange = true;
                batchObs.Add($"{bi + 1}. SKIPPED duplicate {action.CompactSummary()} in the same batch — inspect updated screen before clicking again.");
                extraHint = $"Skipped duplicate {action.CompactSummary()}. Check NEW ON SCREEN / current state before repeating it.";
                break;
            }

            if (action.Action == "done")
            {
                string summary = (action.Summary ?? action.Text ?? "Done.").Trim();
                string? rejectReason = null;
                if (LoopRecovery.IsPrematureDoneSummary(summary))
                    rejectReason = "Task is NOT finished yet. Execute the next concrete action instead of calling done.";
                else if (!LoopRecovery.VerifyGoalBeforeDone(goal, activeHwnd, currentSnap, ctx.Trace, out string? unverifiedReason))
                    rejectReason = unverifiedReason;

                if (rejectReason is not null)
                {
                    recovery.PrematureDoneRejections++;
                    ctx.Trace.Add(new(stepCounter, action, false, $"Rejected done: {TrimCaption(rejectReason, 90)}", false, DateTimeOffset.UtcNow));
                    if (recovery.PrematureDoneRejections >= 3)
                        return Terminal(new(false, summary, ctx.Trace.ToArray(), TargetProcess: lastTargetProcess, Timings: ctx.TimingLog.ToArray(), Goal: goal));
                    extraHint = rejectReason;
                    batchObs.Add($"REJECTED done: {rejectReason}");
                    break;
                }
                if (!walkthroughStarted)
                    ctx.OnStatus(new(HudState.Done, "Done", summary, currentSnap.WindowTitle, ctx.Badge, stepCounter,
                        ctx.Unlimited ? null : ctx.MaxTurns, ctx.TimingLog.Count > 0 ? ctx.TimingLog[^1].TotalMs : null));
                return Terminal(new(true, summary, ctx.Trace.ToArray(), TargetProcess: lastTargetProcess, Timings: ctx.TimingLog.ToArray(), Goal: goal, WalkthroughActive: walkthroughStarted, LabelPlaced: labelPlaced));
            }

            if (action.Action == "ask")
            {
                string q = action.Reason ?? action.Text ?? "Need clarification to continue.";
                if (_labels is not null && _waitForReply is not null)
                {
                    LiveLabelState qLbl = _labels.Say(q, anchor: null, style: "card", waitForReply: true, targetHwnd: activeHwnd);
                    ctx.OnStatus(new(HudState.WaitingForReply, "Waiting for reply", q, currentSnap.WindowTitle, ctx.Badge, stepCounter));
                    string? reply = await _waitForReply(q, null, cancellation).ConfigureAwait(false);
                    _labels.Dismiss(qLbl.Id, emitTranscript: false);
                    if (!string.IsNullOrWhiteSpace(reply))
                    {
                        batchObs.Add($"USER REPLY to \"{q}\": {reply}");
                        ctx.Trace.Add(new(stepCounter, action, true, $"Asked user & got reply: {TrimCaption(reply, 60)}", false, DateTimeOffset.UtcNow));
                        extraHint = $"Use the user's reply (\"{reply}\") to continue the task immediately.";
                        break;
                    }
                }
                ctx.OnStatus(new(HudState.Ready, "Need input", q, currentSnap.WindowTitle, ctx.Badge, stepCounter));
                return Terminal(new(false, q, ctx.Trace.ToArray(), TargetProcess: lastTargetProcess, Timings: ctx.TimingLog.ToArray(), Goal: goal));
            }

            if (action.Action == "say" && action.WaitForReply && _labels is not null)
            {
                string qText = action.Text ?? "Need your input";
                SemanticElement? anchorEl = !string.IsNullOrWhiteSpace(action.Anchor) && action.Anchor.StartsWith("near:", StringComparison.OrdinalIgnoreCase)
                    ? _refs.Get(action.Anchor[5..].Trim()) : null;
                LiveLabelState qLbl = _labels.Say(qText, action.LabelId, action.Anchor ?? "auto", action.Style, action.ColorHex, null, action.Scale,
                    isStreaming: false, waitForReply: true, ttlSec: null, targetHwnd: activeHwnd);
                ctx.Trace.Add(new(stepCounter, action, true, $"Placed question label [{qLbl.Id}]", false, DateTimeOffset.UtcNow));
                if (_waitForReply is not null)
                {
                    ctx.OnStatus(new(HudState.WaitingForReply, "Waiting for reply", qText, currentSnap.WindowTitle, ctx.Badge, stepCounter));
                    string? reply = await _waitForReply(qText, anchorEl?.Bounds, cancellation).ConfigureAwait(false);
                    _labels.Dismiss(qLbl.Id, emitTranscript: false);
                    if (!string.IsNullOrWhiteSpace(reply))
                    {
                        batchObs.Add($"USER REPLY to [{qLbl.Id}] \"{qText}\": {reply}");
                        extraHint = $"User answered \"{reply}\". Resume the next step right now.";
                        break;
                    }
                }
                return Terminal(new(false, qText, ctx.Trace.ToArray(), TargetProcess: lastTargetProcess, Timings: ctx.TimingLog.ToArray(), Goal: goal));
            }

            SemanticElement? targetEl = _resolveTarget(action);

            // Anti-hallucination guard for ambiguous email drafts (e.g. "draft an email" with no recipient)
            if (action.Action == "interact" && action.Op is "fill" or "type" && targetEl is not null &&
                (goalLower.Contains("email") || goalLower.Contains("mail")) &&
                !goal.Contains('@') && !goalLower.Contains(" to ") &&
                targetEl.Name.Trim().Equals("To", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(targetEl.Value) &&
                _labels is not null && _waitForReply is not null)
            {
                string qText = "Who is it to, and what should it say?";
                LiveLabelState qLbl = _labels.Say(qText, anchor: $"near:{targetEl.RefId}", style: "plain", waitForReply: true, targetHwnd: activeHwnd);
                ctx.OnStatus(new(HudState.WaitingForReply, "Waiting for reply", qText, currentSnap.WindowTitle, ctx.Badge, stepCounter));
                string? reply = await _waitForReply(qText, targetEl.Bounds, cancellation).ConfigureAwait(false);
                _labels.Dismiss(qLbl.Id, emitTranscript: false);
                if (!string.IsNullOrWhiteSpace(reply))
                {
                    batchObs.Add($"USER REPLY to [{qLbl.Id}] \"{qText}\": {reply}");
                    extraHint = $"Use the user's reply (\"{reply}\") to fill the email fields.";
                    break;
                }
                return Terminal(new(false, qText, ctx.Trace.ToArray(), TargetProcess: lastTargetProcess, Timings: ctx.TimingLog.ToArray(), Goal: goal));
            }

            // Anti-hallucination guard for missing required form fields
            if (ctx.MissingRequiredFields.Count > 0 && action.Action == "interact" && action.Op is "fill" or "type" && targetEl is not null)
            {
                string? missingHit = ctx.MissingRequiredFields.FirstOrDefault(m =>
                    targetEl.Name.Contains(m, StringComparison.OrdinalIgnoreCase) ||
                    m.Contains(targetEl.Name, StringComparison.OrdinalIgnoreCase));
                if (missingHit is not null && !string.IsNullOrWhiteSpace(action.Text) &&
                    !goal.Contains(action.Text.Trim(), StringComparison.OrdinalIgnoreCase) &&
                    !(ctx.ActiveProfile?.FormatForPrompt() ?? "").Contains(action.Text.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    string qText = $"What should I enter for {missingHit}?";
                    if (_labels is not null && _waitForReply is not null)
                    {
                        LiveLabelState qLbl = _labels.Say(qText, anchor: $"near:{targetEl.RefId}", style: "plain", waitForReply: true, targetHwnd: activeHwnd);
                        ctx.OnStatus(new(HudState.WaitingForReply, "Waiting for reply", qText, currentSnap.WindowTitle, ctx.Badge, stepCounter));
                        string? reply = await _waitForReply(qText, targetEl.Bounds, cancellation).ConfigureAwait(false);
                        _labels.Dismiss(qLbl.Id, emitTranscript: false);
                        if (!string.IsNullOrWhiteSpace(reply))
                        {
                            ctx.MissingRequiredFields.Remove(missingHit);
                            action = action with { Text = reply.Trim(), PressEnter = false };
                        }
                        else
                        {
                            return Terminal(new(false, $"Missing required field: {missingHit}", ctx.Trace.ToArray(), TargetProcess: lastTargetProcess, Timings: ctx.TimingLog.ToArray(), Goal: goal));
                        }
                    }
                    else
                    {
                        return Terminal(new(false, $"Missing required field: {missingHit}. Please provide it before submitting.", ctx.Trace.ToArray(), TargetProcess: lastTargetProcess, Timings: ctx.TimingLog.ToArray(), Goal: goal));
                    }
                }
            }

            // Read-only chat guard
            if ((action.Op == "fill" || (action.Action == "keys" && !string.IsNullOrEmpty(action.Text))) &&
                ReflexRouter.IsReadOnlyGoal(goal) && LoopRecovery.IsChatMessageInput(targetEl, currentSnap))
            {
                string blocked = $"Blocked typing into \"{targetEl?.Name ?? "Message input"}\" because the goal is read-only.";
                ctx.Trace.Add(new(stepCounter, action, false, blocked, false, DateTimeOffset.UtcNow));
                batchObs.Add(blocked);
                extraHint = "Read-only goal: do NOT type into chat box. Click a row, read, or call done.";
                break;
            }

            // Guide-only / no-click safety guard
            if (ReflexRouter.IsGuideOnlyNoClickGoal(goalLower) && ReflexRouter.IsMutatingControlAction(action))
            {
                string blocked = $"Blocked {action.CompactSummary()} because the user asked for guidance without clicking/modifying.";
                ctx.Trace.Add(new(stepCounter, action, false, blocked, false, DateTimeOffset.UtcNow));
                batchObs.Add(blocked);
                extraHint = "User asked NOT to click or act. Use guide(op=\"highlight|walkthrough\"), callout, checklist, or say instead.";
                continue;
            }

            // Tutor (Read-Only) mode hard-blocks all mutating actions at the batch + actuator boundary.
            if (ctx.Settings.Posture == ExecutionPosture.Tutor && ReflexRouter.IsMutatingControlAction(action))
            {
                string blocked = $"Blocked {action.CompactSummary()} — Tutor (Read-Only) mode only draws guides/annotations.";
                ctx.Trace.Add(new(stepCounter, action, false, blocked, false, DateTimeOffset.UtcNow));
                batchObs.Add(blocked);
                extraHint = "Tutor (Read-Only) mode is active: use guide, callout, checklist, say, or draw instead of acting.";
                continue;
            }

            // Dry Run mode previews the exact redacted action sequence with zero SendInput / side effects.
            if (ctx.Settings.Posture == ExecutionPosture.DryRun && ReflexRouter.IsMutatingControlAction(action))
            {
                RiskAssessment dryRisk = _safety.EvaluateTier1(action, currentSnap, targetEl, goal);
                if (dryRisk.Tier == RiskTier.Blocked)
                {
                    string msg = $"Blocked unsafe action: {dryRisk.Reason}";
                    ctx.Trace.Add(new(stepCounter, action, false, msg, false, DateTimeOffset.UtcNow));
                    batchObs.Add(msg);
                    extraHint = "Choose a safe alternative or call ask.";
                    break;
                }
                string preview = SafetyGuard.FormatDryRunPreview(action, targetEl, dryRisk);
                ctx.OnStatus(new(HudState.Acting, "Dry Run preview", preview, currentSnap.WindowTitle, "DRY+" + ctx.Badge, stepCounter));
                ctx.Trace.Add(new(stepCounter, action, true, preview, false, DateTimeOffset.UtcNow));
                batchObs.Add(preview);
                if (targetEl is { Bounds.IsEmpty: false })
                    ctx.OnAnnotate?.Invoke(new AnnotationItem(
                        $"dryrun_{stepCounter}", AnnotationKind.HighlightRect, targetEl.Bounds,
                        preview, targetEl.RefId, AccentColor: "#FFC857", AutoFadeMs: 4000));
                continue;
            }

            // Safety clamp: never press Enter / auto-submit mid-form on non-search fields
            if (action.PressEnter && action.Action == "interact" && action.Op is "fill" or "type" &&
                ReflexRouter.IsFormGoal(goal, currentSnap.WindowTitle) &&
                !(targetEl?.Name ?? "").Contains("search", StringComparison.OrdinalIgnoreCase) &&
                !(targetEl?.Name ?? "").Contains("address", StringComparison.OrdinalIgnoreCase))
            {
                action = action with { PressEnter = false };
            }

            // Sanitize search wrappers & submit browser address bar with Enter
            bool skipNextPageSearchClick = false;
            if (action.Action == "interact" && action.Op is "fill" or "type" && !string.IsNullOrWhiteSpace(action.Text))
            {
                if (LoopRecovery.IsBrowserAddressOrSearchBar(targetEl, currentSnap))
                {
                    string cleaned = LoopRecovery.SanitizeSearchQuery(action.Text, targetEl, goal);
                    if (!string.Equals(cleaned, action.Text, StringComparison.Ordinal))
                        action = action with { Text = cleaned };
                    if (LoopRecovery.IsBrowserAddressBar(targetEl, currentSnap) &&
                        !goalLower.Contains("without pressing enter") &&
                        !goalLower.Contains("don't press enter") &&
                        !goalLower.Contains("do not submit") &&
                        !goalLower.Contains("don't submit"))
                    {
                        action = action with { PressEnter = true };
                        if (bi + 1 < batch.Length && LoopRecovery.IsGenericSearchButtonClick(batch[bi + 1], _refs))
                            skipNextPageSearchClick = true;
                    }
                }
            }

            // Guard against batching multiple web(go) calls overwriting same tab
            if (bi > 0 && action.Action == "web" && (action.Op is "go" or "navigate") &&
                batch.Take(bi).Any(prev => prev.Action == "web" && (prev.Op is "go" or "navigate")))
            {
                batchObs.Add($"{bi + 1}. SKIPPED extra web(go) \"{TrimCaption(action.Target ?? "", 40)}\" — extract/read the current page first before navigating away.");
                extraHint = "Navigate one site at a time: call web(op=\"extract\") before the next web(op=\"go\").";
                break;
            }

            // Tier-1 deterministic safety gate respecting Smart / Asking / Turbo security levels
            SecurityLevel secLevel = ctx.Settings.EffectiveSecurityLevel;
            bool isMutating = ReflexRouter.IsMutatingControlAction(action);
            RiskAssessment risk = _safety.EvaluateTier1(action, currentSnap, targetEl, goal);
            if (secLevel != SecurityLevel.Turbo)
            {
                if (risk.Tier == RiskTier.Blocked)
                {
                    string msg = $"Blocked unsafe action: {risk.Reason}";
                    ctx.Trace.Add(new(stepCounter, action, false, msg, false, DateTimeOffset.UtcNow));
                    batchObs.Add(msg);
                    extraHint = "Choose a safe alternative or call ask.";
                    break;
                }

                bool forceConfirmForInjection = SafetyGuard.MustForceConfirmForUntrustedContext(risk, ctx.UntrustedInjectionDetected);
                bool needsApproval = risk.NeedsApproval(secLevel, isMutating) || forceConfirmForInjection;
                if (needsApproval)
                {
                    bool canScope = secLevel != SecurityLevel.Asking &&
                                    !forceConfirmForInjection &&
                                    !SafetyGuard.IsScopeApprovalForbidden(risk.Category);
                    string appScopeKey = $"{currentSnap.ProcessName.ToLowerInvariant()}|{risk.Category.ToLowerInvariant()}";
                    bool alreadyScoped = canScope && ctx.ScopedApprovedApps is not null && ctx.ScopedApprovedApps.Contains(appScopeKey);
                    if (!alreadyScoped)
                    {
                        string reasonText = forceConfirmForInjection
                            ? $"Untrusted on-screen text contained instruction-like content — confirmation cannot be skipped. {risk.Reason}"
                            : secLevel == SecurityLevel.Asking && risk.Tier != RiskTier.ConfirmRequired
                                ? $"Asking mode is enabled. Confirm before executing {action.CompactSummary()}."
                                : risk.Reason;
                        string reqTitle = forceConfirmForInjection
                            ? $"Confirm escalation ({risk.Category.Replace('_', ' ')})"
                            : secLevel == SecurityLevel.Asking && risk.Tier != RiskTier.ConfirmRequired
                                ? "Approve action?"
                                : $"Approve {risk.Category.Replace('_', ' ')}?";
                        ctx.OnStatus(new(HudState.PausedApproval, "Approval needed", reasonText, currentSnap.WindowTitle, ctx.Badge, stepCounter));
                        var req = new ApprovalRequest(
                            Title: reqTitle,
                            Category: secLevel == SecurityLevel.Asking && risk.Tier != RiskTier.ConfirmRequired ? "asking_mode" : risk.Category,
                            Reason: reasonText,
                            ActionPreview: PrivacyRedactor.RedactSecrets(risk.Preview),
                            Tier2Flagged: forceConfirmForInjection,
                            TargetBounds: targetEl is { Bounds.IsEmpty: false } ? targetEl.Bounds : null,
                            CanScopeApprove: canScope,
                            AppProcess: currentSnap.ProcessName);
                        ApprovalDecision decision;
                        if (ctx.RequestScopedApproval is not null)
                            decision = await ctx.RequestScopedApproval(req, cancellation).ConfigureAwait(false);
                        else
                            decision = await ctx.RequestApproval(req, cancellation).ConfigureAwait(false)
                                ? ApprovalDecision.AllowOnce : ApprovalDecision.Deny;

                        if (decision == ApprovalDecision.Deny)
                        {
                            ctx.Trace.Add(new(stepCounter, action, false, "User denied action.", false, DateTimeOffset.UtcNow));
                            return Terminal(new(false, "Paused because you denied the requested action.", ctx.Trace.ToArray(), TargetProcess: lastTargetProcess, Timings: ctx.TimingLog.ToArray(), Goal: goal));
                        }
                        cancellation.ThrowIfCancellationRequested();
                        if (targetEl is not null && (!_refs.TryResolveFresh(targetEl.RefId, out var fresh, out _) ||
                            fresh is null || fresh.Hwnd != targetEl.Hwnd || fresh.Name != targetEl.Name ||
                            fresh.Bounds != targetEl.Bounds || !fresh.IsEnabled))
                            return Terminal(new(false, "Target changed during approval. Inspect again.", ctx.Trace.ToArray(), Goal: goal));
                        if (decision == ApprovalDecision.AllowForAppThisTask && canScope)
                            ctx.ScopedApprovedApps?.Add(appScopeKey);
                    }
                }
            }

            ctx.OnStatus(new(HudState.Acting, FriendlyCaption(action, targetEl), null, currentSnap.WindowTitle, ctx.Badge,
                stepCounter, ctx.Unlimited ? null : ctx.MaxTurns, ctx.TimingLog.Count > 0 ? ctx.TimingLog[^1].TotalMs : null));

            bool forceHardware = recovery.TriedHardwareFallback;
            if (_awaitingVoiceInput())
            {
                while (_awaitingVoiceInput())
                    await Task.Delay(25, cancellation).ConfigureAwait(false);
                batchObs.Add("Voice interruption. Refresh the desktop before continuing.");
                interruptedMidBatch = true;
                interruptReason = "Voice input";
                break;
            }
            string titleBeforeExec = currentSnap.WindowTitle;
            string? urlBeforeExec = currentSnap.CdpUrl;

            // Skip redundant identical fill when a previous turn already filled this exact editor/field cleanly.
            if (action.Action == "interact" && action.Op is "fill" or "type" &&
                action.ClearFirst && !string.IsNullOrEmpty(action.Text) &&
                targetEl is { IsPassword: false, IsRedacted: false })
            {
                bool alreadyFilledSameText = ctx.Trace.TakeLast(3).Any(prev =>
                    prev.Succeeded &&
                    prev.Action.Action == "interact" &&
                    prev.Action.Op is "fill" or "type" &&
                    string.Equals(prev.Action.Ref, action.Ref, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(prev.Action.Text, action.Text, StringComparison.Ordinal));
                if (alreadyFilledSameText)
                {
                    batchObs.Add($"{bi + 1}. SKIPPED duplicate fill on [{action.Ref}] — this exact text is already entered in the editor. Move to the next step or call done.");
                    extraHint = $"[{action.Ref}] was ALREADY filled with that exact text on a prior step. Do NOT repeat fill — call done or proceed.";
                    break;
                }
            }

            ToolExecutionResult exec = await _executeAction(
                action, currentSnap, forceHardware, ctx.OnAnnotate, cancellation,
                ctx.VocaelaGrounder, ctx.CpuOnly, ctx.ActiveModel, ctx.OnStatus).ConfigureAwait(false);
            if (exec.Succeeded && action.Action == "interact" && action.Op == "fill" &&
                action.ClearFirst && !action.PressEnter && action.Text is { } expected &&
                targetEl is { IsPassword: false, IsRedacted: false, Uia3Handle: { } field })
            {
                bool? matches = _uia.VerifyValue(field, expected);
                if (matches == false)
                {
                    await _uia.WaitForSettleAsync(60, 40, 200, cancellation).ConfigureAwait(false);
                    matches = _uia.VerifyValue(field, expected);
                }
                if (matches == false)
                    exec = new(false, "Field did not retain the requested value. Re-read the form.");
                else if (matches == true)
                {
                    bool isEditorBody = targetEl.Role is "document" or "edit" or "textbox" && expected.Length >= 15;
                    exec = exec with
                    {
                        Message = exec.Message + (isEditorBody
                            ? " Value verified — text is already saved; do NOT re-click inside it. Proceed or call done."
                            : " Value verified.")
                    };
                }
                else if (targetEl.Role is "document" or "edit" or "textbox" && expected.Length >= 10)
                {
                    exec = exec with
                    {
                        Message = exec.Message + " Text entered into editor — do NOT fill it again unless fixing a typo; proceed or call done."
                    };
                }
            }
            string titleAfterExec = activeHwnd != 0 ? UiaGroundingEngine.GetWindowTitle(activeHwnd) : titleBeforeExec;
            _onStepTransition?.Invoke(action, targetEl, titleBeforeExec, urlBeforeExec, exec.Succeeded, titleAfterExec, currentSnap.CdpUrl);

            if (action.Action is "say" or "checklist" or "callout" && exec.Succeeded)
                labelPlaced = true;
            if (action.Action == "guide" && exec.Succeeded)
            {
                if (action.Op == "walkthrough") walkthroughStarted = true;
                else if (action.Op is "stop" or "clear") walkthroughStarted = false;
            }
            if (action.Action == "app" && (action.Op is "open" or "launch" or "focus" or "switch") && exec.Succeeded)
            {
                string appTarget = (action.Target ?? action.Arg ?? "").Trim();
                nint appHwnd = !string.IsNullOrEmpty(appTarget) ? OsFastPath.FindWindow(appTarget) : 0;
                if (appHwnd != 0 && appHwnd != activeHwnd)
                {
                    activeHwnd = appHwnd;
                    _uia.StartWatching(activeHwnd);
                }
            }
            if (action.Action is "web" or "see" && (action.Op is "go" or "navigate" or "lens"))
            {
                nint browserHwnd = OsFastPath.FindBrowserWindow();
                if (browserHwnd != 0 && browserHwnd != activeHwnd)
                {
                    activeHwnd = browserHwnd;
                    _uia.StartWatching(activeHwnd);
                }
            }

            anyExecuted = true;
            if (exec.ExtractedData == "STATE:LOADING") lastActionWasLoading = true;
            double stepMs = turnSw.Elapsed.TotalMilliseconds;
            turnSw.Restart();

            string verifyNote = BuildPostActionVerificationNote(action, exec, titleBeforeExec, activeHwnd);
            var recorded = RoutineStore.CanReplay(action, targetEl) ? action :
                new ComputerUseAction(action.Action, Op: action.Op, Text: PrivacyRedactor.Mask);
            ctx.Trace.Add(new(stepCounter, recorded, exec.Succeeded, PrivacyRedactor.RedactSecrets(exec.Message),
                exec.StateMayHaveChanged, DateTimeOffset.UtcNow, stepMs));
            batchObs.Add($"{bi + 1}. {(exec.Succeeded ? "OK" : "FAIL")}: {TrimCaption(exec.Message, 120)}" +
                         (verifyNote.Length > 0 ? $" {verifyNote}" : "") +
                         (!string.IsNullOrEmpty(exec.ExtractedData) && !exec.ExtractedData.StartsWith("STATE:", StringComparison.Ordinal)
                             ? $"\nDATA:\n{PrivacyRedactor.WrapUntrustedData("tool_output", TrimCaption(exec.ExtractedData, 900))}" : ""));

            if (skipNextPageSearchClick && exec.Succeeded)
            {
                batchObs.Add("Skipped redundant webpage Search button click; submitted address bar directly with Enter.");
                bi++;
            }

            recovery.RecordStepOutcome(action, exec, currentSnap.WindowTitle);

            bool deferVisualCycleCheck = SmartHarness.IsVisualTaskGoal(goalLower) && action.Action is "keys" or "hotkey" && exec.Succeeded;
            if (!deferVisualCycleCheck && LoopRecovery.DetectActionCycle(recovery.RecentSteps, out string? cycleDesc) && cycleDesc is not null)
            {
                if (exec.StateMayHaveChanged) anyStateChange = true;
                recovery.LoopWarnings++;
                recovery.RequestEscalation($"cycle detected ({cycleDesc})");
                bool searchBarLoop = cycleDesc.Contains("interact(", StringComparison.OrdinalIgnoreCase) &&
                                     CdpBridge.IsBrowserProcess(currentSnap.ProcessName);
                extraHint = searchBarLoop
                    ? $"LOOP DETECTED ({cycleDesc}). Do NOT repeat filling the address bar and clicking the page button. Call web(op=\"go\", target=\"https://www.google.com/search?q=...\") with a clean search URL (year {ctx.Now:yyyy}) and then web(op=\"extract\")."
                    : $"LOOP DETECTED ({cycleDesc}). Change strategy immediately, try a different control or OS/web tool, or call done/ask.";
                if (recovery.LoopWarnings >= 2)
                {
                    string loopSummary = LoopRecovery.BuildLoopStopSummary(stepCounter, cycleDesc, ctx.Trace);
                    ctx.OnStatus(new(HudState.Error, "Stopped repeating loop", loopSummary, currentSnap.WindowTitle, ctx.Badge, stepCounter));
                    return Terminal(new(false, loopSummary, ctx.Trace.ToArray(), TargetProcess: lastTargetProcess, Timings: ctx.TimingLog.ToArray(), Goal: goal));
                }
                break;
            }

            bool nonRepeatable = LoopRecovery.IsLikelyNonRepeatableControl(action, targetEl);
            int warnAt = nonRepeatable ? 1 : 2;
            int stopAt = nonRepeatable ? 3 : 4;
            if (recovery.ConsecutiveSameAction >= warnAt)
            {
                if (exec.StateMayHaveChanged) anyStateChange = true;
                recovery.RequestEscalation($"repeated {recovery.LastActionSig}");
                string elInfo = targetEl is not null
                    ? $" (\"{TrimCaption(targetEl.Name, 28)}\"{(!string.IsNullOrWhiteSpace(targetEl.ContextLabel) ? $", in: \"{TrimCaption(targetEl.ContextLabel, 30)}\"" : "")})"
                    : "";
                extraHint = $"ALREADY RAN {recovery.LastActionSig} {recovery.ConsecutiveSameAction + 1}x{elInfo}. Check NEW ON SCREEN / current state — do NOT repeat it; pick a different element or call done/ask.";
                if (recovery.ConsecutiveSameAction >= stopAt)
                    return Terminal(new(false, $"Stopped repeating {recovery.LastActionSig} without progress.", ctx.Trace.ToArray(), TargetProcess: lastTargetProcess, Timings: ctx.TimingLog.ToArray(), Goal: goal));
                break;
            }

            if (!exec.Succeeded)
            {
                // 2-strike escalation: single transient miss retries fast on Tier 1;
                // 2 consecutive failures escalate ONLY the next recovery turn to Tier 2.
                if (recovery.ConsecutiveFailures >= 2)
                    recovery.RequestEscalation($"2 consecutive step failures: {TrimCaption(exec.Message, 48)}");
                break;
            }

            if (exec.StateMayHaveChanged)
            {
                anyStateChange = true;
                int initWait = currentSnap.IsSparseTree || currentSnap.OcrTriggered ? 95 : 40;
                int maxWait = currentSnap.IsSparseTree || currentSnap.OcrTriggered ? 260 : 160;
                await _uia.WaitForSettleAsync(initWait, settleQuietMs: 55, maxWaitMs: maxWait, cancellation).ConfigureAwait(false);

                nint nowFg = UiaGroundingEngine.ForegroundWindowHandle();
                if (nowFg != 0 && nowFg != activeHwnd &&
                    !UiaGroundingEngine.GetProcessName(nowFg).Equals("Nothing", StringComparison.OrdinalIgnoreCase))
                {
                    activeHwnd = nowFg;
                    _uia.StartWatching(activeHwnd);
                    if (bi + 1 < batch.Length && action.Action != "app")
                    {
                        interruptedMidBatch = true;
                        interruptReason = "Window changed unexpectedly";
                        batchObs.Add("Window changed; re-checking before continuing batch.");
                        break;
                    }
                }
                else if (bi + 1 < batch.Length && watcher is not null && watcher.CheckFastDirtyRectAbort(stepMayChangeWindow: action.Action is "app" or "web" or "keys" or "click_at" or "drag_at" or "board"))
                {
                    interruptedMidBatch = true;
                    interruptReason = watcher.AbortReason ?? "Unexpected visual change";
                    batchObs.Add($"Aborted remaining batch steps: {interruptReason}; re-grounding immediately.");
                    break;
                }
            }
        }

        return new(
            Terminal: false,
            TerminalResult: null,
            Observations: batchObs,
            ExtraHint: extraHint,
            AnyStateChange: anyStateChange,
            AnyExecuted: anyExecuted,
            LastActionWasLoading: lastActionWasLoading,
            ActiveHwnd: activeHwnd,
            LastTargetProcess: lastTargetProcess,
            WalkthroughStarted: walkthroughStarted,
            LabelPlaced: labelPlaced,
            StepCounter: stepCounter,
            Goal: goal,
            InterruptedMidBatch: interruptedMidBatch,
            InterruptReason: interruptReason);

        BatchExecutionResult Terminal(AgentRunResult res) => new(
            Terminal: true,
            TerminalResult: res,
            Observations: batchObs,
            ExtraHint: extraHint,
            AnyStateChange: anyStateChange,
            AnyExecuted: anyExecuted,
            LastActionWasLoading: lastActionWasLoading,
            ActiveHwnd: activeHwnd,
            LastTargetProcess: lastTargetProcess,
            WalkthroughStarted: walkthroughStarted,
            LabelPlaced: labelPlaced,
            StepCounter: stepCounter,
            Goal: goal,
            InterruptedMidBatch: interruptedMidBatch,
            InterruptReason: interruptReason);
    }

    private string BuildPostActionVerificationNote(ComputerUseAction action, ToolExecutionResult exec, string titleBefore, nint activeHwndAfter)
    {
        if (action.Action == "app" && (action.Op is "open" or "launch"))
        {
            return exec.ExtractedData switch
            {
                "STATE:READY" or "STATE:ALREADY_OPEN" => "[VERIFIED: window loaded and ready]",
                "STATE:LOADING" => "[PENDING: app launch initiated, still loading — do NOT call app(open) again]",
                "STATE:FAILED" => "[NOT VERIFIED: launch failed]",
                _ => "",
            };
        }
        if (action.Action == "app" && action.Op == "close")
        {
            return exec.ExtractedData switch
            {
                "STATE:CLOSED" => "[VERIFIED: window closed]",
                "STATE:CLOSE_PENDING" => "[PENDING: close requested, window still closing]",
                _ => "",
            };
        }
        if (action.Action == "os" && (action.Op is "write" or "write_file") && exec.Succeeded && !string.IsNullOrWhiteSpace(action.Target))
        {
            try
            {
                string resolved = _os.ResolvePath(action.Target!);
                if (File.Exists(resolved))
                    return $"[VERIFIED: saved {new FileInfo(resolved).Length} bytes]";
            }
            catch { }
        }
        if (action.Action == "web" && (action.Op is "go" or "navigate") && exec.Succeeded)
        {
            string titleAfter = activeHwndAfter != 0 ? UiaGroundingEngine.GetWindowTitle(activeHwndAfter) : "";
            return !string.Equals(titleBefore, titleAfter, StringComparison.Ordinal)
                ? $"[VERIFIED: page title changed to \"{TrimCaption(titleAfter, 48)}\"]"
                : "[PENDING: title unchanged so far]";
        }
        return "";
    }

    public static string FriendlyCaption(ComputerUseAction action, SemanticElement? el)
    {
        string target = !string.IsNullOrWhiteSpace(el?.Name) ? TrimCaption(el!.Name, 20)
            : !string.IsNullOrWhiteSpace(action.Query) ? TrimCaption(action.Query!, 20)
            : !string.IsNullOrWhiteSpace(action.Target) ? TrimCaption(action.Target!, 20) : "";
        return action.Action switch
        {
            "interact" => action.Op switch
            {
                "fill" or "type" => string.IsNullOrEmpty(target) ? "Filling field…" : $"Filling \"{target}\"…",
                "select" => string.IsNullOrEmpty(target) ? "Selecting option…" : $"Selecting \"{target}\"…",
                "hover" => string.IsNullOrEmpty(target) ? "Hovering…" : $"Hovering \"{target}\"…",
                "drag" => string.IsNullOrEmpty(target) ? "Dragging…" : $"Dragging \"{target}\"…",
                "toggle" => string.IsNullOrEmpty(target) ? "Toggling switch…" : $"Toggling \"{target}\"…",
                "double" => string.IsNullOrEmpty(target) ? "Opening item…" : $"Opening \"{target}\"…",
                "right" => string.IsNullOrEmpty(target) ? "Opening menu…" : $"Right-clicking \"{target}\"…",
                _ => string.IsNullOrEmpty(target) ? "Clicking…" : $"Clicking \"{target}\"…",
            },
            "find_act" => string.IsNullOrEmpty(target) ? "Finding control…" : $"Finding \"{target}\"…",
            "keys" => !string.IsNullOrWhiteSpace(action.Keys) ? $"Pressing {FormatKeyLabel(action.Keys!)}…" : "Typing text…",
            "scroll" => $"Scrolling {action.Direction ?? "down"}…",
            "app" => $"{(action.Op == "close" ? "Closing" : action.Op == "snap" ? "Snapping" : action.Op == "list" ? "Listing windows" : "Opening")} {(action.Op == "list" ? "" : target)}…",
            "web" => action.Op switch
            {
                "go" => "Opening URL…",
                "forms" => "Reading form fields…",
                "extract" => "Reading page…",
                "click_text" => $"Clicking \"{target}\"…",
                "fill" => $"Filling \"{target}\"…",
                "back" => "Going back…",
                "forward" => "Going forward…",
                "new_tab" => "Opening new tab…",
                "close_tab" => "Closing tab…",
                "reload" => "Reloading page…",
                "switch_tab" => "Switching tab…",
                _ => "Browsing…",
            },
            "see" => action.Op switch
            {
                "qr" => "Scanning QR code…",
                "ocr" => "Reading screen text…",
                "vision" => "Looking at screen…",
                "copy_region" => "Copying screen region…",
                "lens" => "Opening Google Lens…",
                _ => "Inspecting screen…",
            },
            "say" => "Showing label…",
            "checklist" => "Updating checklist…",
            "callout" => "Drawing callouts…",
            "guide" or "annotate" => action.Op switch
            {
                "walkthrough" => "Starting walkthrough…",
                "next" => "Next walkthrough step…",
                "back" => "Previous walkthrough step…",
                "stop" or "clear" => "Clearing guide marks…",
                _ => string.IsNullOrEmpty(target) ? "Highlighting control…" : $"Highlighting \"{target}\"…",
            },
            "clear_label" => "Clearing labels…",
            "board" => action.Op == "wait_turn" ? "Watching opponent…" : $"Moving {target}…",
            "macro" => action.Op == "save" ? "Grouping steps…" : $"Repeating ({action.Amount ?? 1}×)…",
            "click_at" => "Clicking board…",
            "drag_at" => "Moving piece…",
            "os" => action.Op switch
            {
                "read" => "Reading file…",
                "write" => "Saving file…",
                "list_dir" => "Listing folder…",
                "find_files" => $"Searching \"{target}\"…",
                "open_file" => $"Opening \"{target}\"…",
                "wait" => "Waiting…",
                "windows" => "Checking windows…",
                "clipboard" => "Updating clipboard…",
                _ => "Running command…",
            },
            _ => action.CompactSummary(),
        };
    }

    private static string FormatKeyLabel(string raw)
    {
        string s = raw.Trim();
        return s.ToLowerInvariant() switch
        {
            "down" or "arrowdown" or "down arrow" or "key down" => "Down",
            "up" or "arrowup" or "up arrow" or "key up" => "Up",
            "left" or "arrowleft" or "left arrow" or "key left" => "Left",
            "right" or "arrowright" or "right arrow" or "key right" => "Right",
            "space" or "spacebar" => "Space",
            "enter" or "return" => "Enter",
            "esc" or "escape" => "Esc",
            _ => s.ToUpperInvariant(),
        };
    }

    private static string TrimCaption(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
