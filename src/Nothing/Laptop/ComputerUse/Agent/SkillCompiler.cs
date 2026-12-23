using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nothing.ComputerUse;

internal sealed record CompiledSkillStep(
    string Action,
    string? Op = null,
    string? Target = null,
    string? Text = null,
    string? Keys = null,
    bool PressEnter = false,
    string? TargetName = null,
    string? TargetRole = null,
    string? TargetAutomationId = null,
    ScreenRect? RelativeBounds = null);

internal sealed record CompiledSkill(
    string Id,
    string Name,
    string GoalPattern,
    string AppProcess,
    CompiledSkillStep[] Steps,
    int Observations = 1,
    int ReplayHits = 0,
    int ReplaySuccesses = 0,
    int ConsecutiveFailures = 0,
    int EstimatedTurnsSaved = 0,
    double AvgReplayMs = 0,
    bool Enabled = true,
    DateTimeOffset LastUsedUtc = default);

internal sealed record AppPerfProfile(
    string ProcessName,
    int TotalGrounds = 0,
    int SparseCount = 0,
    double AvgGroundMs = 0,
    int InvokeAttempts = 0,
    int InvokeFailures = 0,
    int ActionSuccesses = 0,
    int ActionFailures = 0,
    DateTimeOffset UpdatedUtc = default)
{
    public bool IsConsistentlySparse => TotalGrounds >= 2 && (double)SparseCount / TotalGrounds >= 0.75;
    public bool ShouldPreferHardwareClick => InvokeAttempts >= 2 && (double)InvokeFailures / InvokeAttempts >= 0.6;
}

/// <summary>
/// Self-optimizing workflow compiler &amp; adaptive per-app profiler (Data\cu-skills.json).
/// 1) Coalesces redundant LLM micro-plan steps into single atomic actions (click+type -> fill, fill+enter -> submit, wait+wait -> 1 wait).
/// 2) Detects repeated 2-5 step subsequences within a single task OR across tasks and promotes them to Tier-0 Compiled Skills (0 LLM tokens).
/// 3) Tracks per-app grounding sparsity and UIA-invoke reliability so future tasks skip wasted retries/OCR automatically.
/// 4) Auto-demotes any skill after 2 consecutive replay failures (self-protecting) and always enforces SafetyGuard per step.
/// </summary>
internal sealed partial class SkillCompiler
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly object _lock = new();
    private readonly string? _path;
    private readonly Dictionary<string, CompiledSkill> _skills = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AppPerfProfile> _appProfiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _appTransitions = new(StringComparer.OrdinalIgnoreCase);

    public SkillCompiler(string? dataDir = null)
    {
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            _path = Path.Combine(dataDir, "cu-skills.json");
            Load();
        }
    }

    public CompiledSkill[] ListSkills(bool activeOnly = false)
    {
        lock (_lock)
        {
            IEnumerable<CompiledSkill> seq = _skills.Values;
            if (activeOnly) seq = seq.Where(s => s.Enabled && (s.Observations >= 2 || s.ReplayHits > 0));
            return seq.OrderByDescending(s => s.ReplaySuccesses).ThenByDescending(s => s.Observations).ToArray();
        }
    }

    public AppPerfProfile? GetAppProfile(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return null;
        lock (_lock)
            return _appProfiles.TryGetValue(processName.Trim(), out var p) ? p : null;
    }

    public bool ForgetSkill(string skillId)
    {
        lock (_lock)
        {
            bool removed = _skills.Remove(skillId);
            if (removed) SaveLocked();
            return removed;
        }
    }

    public void ClearAll()
    {
        lock (_lock)
        {
            _skills.Clear();
            _appProfiles.Clear();
            _appTransitions.Clear();
            SaveLocked();
        }
    }

    public (int ActiveSkills, int TotalReplays, int TotalTurnsSaved) GetStatsSummary()
    {
        lock (_lock)
        {
            int active = _skills.Values.Count(s => s.Enabled && s.Observations >= 2);
            int replays = _skills.Values.Sum(s => s.ReplaySuccesses);
            int saved = _skills.Values.Sum(s => s.EstimatedTurnsSaved);
            return (active, replays, saved);
        }
    }

    /// <summary>
    /// Predicts the most likely next app process after switching from <paramref name="currentProcess"/>
    /// based on learned transition counts (for speculative pre-warming).
    /// </summary>
    public string? PredictNextApp(string? currentProcess)
    {
        if (string.IsNullOrWhiteSpace(currentProcess)) return null;
        string prefix = currentProcess.Trim().ToLowerInvariant() + "->";
        lock (_lock)
        {
            KeyValuePair<string, int> best = _appTransitions
                .Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                .OrderByDescending(kv => kv.Value)
                .FirstOrDefault();
            return best.Value >= 2 ? best.Key[prefix.Length..] : null;
        }
    }

    public void RecordGrounding(string? processName, bool isSparse, double elapsedMs)
    {
        if (string.IsNullOrWhiteSpace(processName)) return;
        string key = processName.Trim();
        lock (_lock)
        {
            _appProfiles.TryGetValue(key, out AppPerfProfile? cur);
            int n = (cur?.TotalGrounds ?? 0) + 1;
            int sparse = (cur?.SparseCount ?? 0) + (isSparse ? 1 : 0);
            double avg = cur is null ? elapsedMs : ((cur.AvgGroundMs * (n - 1)) + elapsedMs) / n;
            _appProfiles[key] = (cur ?? new AppPerfProfile(key)) with
            {
                TotalGrounds = n,
                SparseCount = sparse,
                AvgGroundMs = Math.Round(avg, 1),
                UpdatedUtc = DateTimeOffset.UtcNow,
            };
            if (n % 5 == 0 || (n == 2 && sparse == 2)) SaveLocked();
        }
    }

    public void RecordInvokeOutcome(string? processName, bool usedHardwareFallback, bool succeeded)
    {
        if (string.IsNullOrWhiteSpace(processName)) return;
        string key = processName.Trim();
        lock (_lock)
        {
            _appProfiles.TryGetValue(key, out AppPerfProfile? cur);
            var p = cur ?? new AppPerfProfile(key);
            int attempts = p.InvokeAttempts + 1;
            int fails = p.InvokeFailures + (usedHardwareFallback ? 1 : 0);
            _appProfiles[key] = p with
            {
                InvokeAttempts = attempts,
                InvokeFailures = fails,
                ActionSuccesses = p.ActionSuccesses + (succeeded ? 1 : 0),
                ActionFailures = p.ActionFailures + (succeeded ? 0 : 1),
                UpdatedUtc = DateTimeOffset.UtcNow,
            };
            if (attempts % 5 == 0 || (attempts == 2 && fails == 2)) SaveLocked();
        }
    }

    /// <summary>
    /// Compresses a raw 1–5 step LLM micro-plan into fewer, faster, atomic actions before execution:
    /// - click(input) + keys(text)  => interact(input, fill, text)
    /// - interact(fill, submit=false) + keys("enter") => interact(fill, submit=true)
    /// - wait + wait => single smart wait
    /// - duplicate adjacent clicks on the same [id] => 1 click
    /// - redundant app(open) when that app is already active => skipped
    /// </summary>
    public static ComputerUseAction[] CoalesceBatch(
        ComputerUseAction[] batch,
        ElementRefTable? refs = null,
        string? activeProcess = null)
    {
        if (batch.Length <= 1) return batch;
        var output = new List<ComputerUseAction>(batch.Length);
        for (int i = 0; i < batch.Length; i++)
        {
            ComputerUseAction cur = batch[i];

            // Drop redundant app(open) if already focused on that app
            if (cur.Action == "app" && (cur.Op is null or "open" or "focus") &&
                !string.IsNullOrWhiteSpace(cur.Target) && !string.IsNullOrWhiteSpace(activeProcess) &&
                OsFastPath.WindowMatchesApp(activeProcess, activeProcess, cur.Target))
            {
                continue;
            }

            if (i + 1 < batch.Length)
            {
                ComputerUseAction next = batch[i + 1];

                // Coalesce click(editable) + keys(text) => single atomic fill!
                if (cur.Action == "interact" && cur.Op is null or "click" && !string.IsNullOrWhiteSpace(cur.Ref) &&
                    next.Action == "keys" && !string.IsNullOrEmpty(next.Text) && string.IsNullOrEmpty(next.Keys))
                {
                    SemanticElement? el = refs?.Get(cur.Ref);
                    if (el is null || SmartHarness.IsEditableRole(el.Role))
                    {
                        output.Add(cur with { Op = "fill", Text = next.Text, PressEnter = next.PressEnter });
                        i++;
                        continue;
                    }
                }

                // Coalesce fill(submit=false) + keys("enter") => fill(submit=true)!
                if (cur.Action == "interact" && cur.Op is "fill" or "type" && !cur.PressEnter &&
                    next.Action == "keys" && string.IsNullOrEmpty(next.Text) &&
                    string.Equals(next.Keys?.Trim(), "enter", StringComparison.OrdinalIgnoreCase))
                {
                    output.Add(cur with { PressEnter = true });
                    i++;
                    continue;
                }

                // Coalesce wait + wait => single bounded wait
                if (cur.Action == "os" && cur.Op == "wait" && next.Action == "os" && next.Op == "wait")
                {
                    int total = Math.Clamp(SmartHarness.ParseWaitMs(cur.Target) + SmartHarness.ParseWaitMs(next.Target), 100, 4000);
                    output.Add(cur with { Target = $"{total}ms" });
                    i++;
                    continue;
                }

                // Coalesce duplicate adjacent left clicks on same ref
                if (cur.Action == "interact" && cur.Op is null or "click" &&
                    next.Action == "interact" && next.Op is null or "click" &&
                    !string.IsNullOrWhiteSpace(cur.Ref) &&
                    string.Equals(cur.Ref, next.Ref, StringComparison.OrdinalIgnoreCase))
                {
                    output.Add(cur);
                    i++;
                    continue;
                }

                // Coalesce consecutive scrolls in the same direction on the same element
                if (cur.Action == "scroll" && next.Action == "scroll" &&
                    string.Equals(cur.Direction ?? "down", next.Direction ?? "down", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(cur.Ref ?? "", next.Ref ?? "", StringComparison.OrdinalIgnoreCase))
                {
                    int merged = Math.Clamp((cur.Amount is > 0 ? cur.Amount.Value : 3) + (next.Amount is > 0 ? next.Amount.Value : 3), 1, 15);
                    output.Add(cur with { Amount = merged });
                    i++;
                    continue;
                }
            }

            output.Add(cur);
        }
        return output.Count == 0 ? [batch[^1]] : output.ToArray();
    }

    /// <summary>
    /// Detects consecutive repeated 2–4 step structural patterns inside a single task trace
    /// (e.g., [click "Next", fill "Name", keys enter] repeated twice in a row).
    /// </summary>
    public static bool DetectRepeatedIntraTaskPattern(
        IReadOnlyList<AgentStepRecord> trace,
        out string signature,
        out int patternLength,
        out int repeatCount)
    {
        signature = "";
        patternLength = 0;
        repeatCount = 0;
        var okSteps = trace
            .Where(t => t.Succeeded && t.Action.Action is not ("done" or "ask" or "say" or "checklist" or "clear_label" or "guide" or "click_at" or "drag_at" or "board" or "draw_canvas"))
            .ToArray();
        if (okSteps.Length < 4) return false;

        string[] sigs = okSteps.Select(s => $"{s.Action.Action}:{s.Action.Op ?? ""}").ToArray();
        for (int len = 4; len >= 2; len--)
        {
            if (sigs.Length < len * 2) continue;
            for (int start = 0; start + len * 2 <= sigs.Length; start++)
            {
                bool matches = true;
                for (int k = 0; k < len; k++)
                {
                    if (!string.Equals(sigs[start + k], sigs[start + len + k], StringComparison.Ordinal))
                    {
                        matches = false;
                        break;
                    }
                }
                if (!matches) continue;
                int count = 2;
                while (start + len * (count + 1) <= sigs.Length)
                {
                    bool nextOk = true;
                    for (int k = 0; k < len; k++)
                        if (!string.Equals(sigs[start + k], sigs[start + len * count + k], StringComparison.Ordinal))
                        { nextOk = false; break; }
                    if (!nextOk) break;
                    count++;
                }
                signature = string.Join(" → ", sigs.Skip(start).Take(len));
                patternLength = len;
                repeatCount = count;
                return true;
            }
        }
        return false;
    }

    public static string NormalizeGoalKey(string goal)
    {
        string g = NonWordRegex().Replace((goal ?? "").Trim().ToLowerInvariant(), " ").Trim();
        g = MultiSpaceRegex().Replace(g, " ");
        return g;
    }

    /// <summary>
    /// Cross-task routine auto-saving is disabled per user design: similar repetitive steps are grouped
    /// strictly inside the current task via <see cref="InTaskMacroMemory"/> (never persisted as routines).
    /// Only invisible per-app UIA performance profiles remain in Data\cu-skills.json.
    /// </summary>
    public CompiledSkill? ObserveCompletedTask(
        string goal,
        string? processName,
        IReadOnlyList<AgentStepRecord> trace,
        double elapsedMs,
        ElementRefTable? refs = null) => null;

    public bool TryMatchCompiledSkill(string goal, out CompiledSkill? skill)
    {
        skill = null;
        return false;
    }

    public void RecordReplayOutcome(string skillId, bool succeeded, double elapsedMs, int stepsSaved)
    {
        lock (_lock)
        {
            if (!_skills.TryGetValue(skillId, out CompiledSkill? s)) return;
            int hits = s.ReplayHits + 1;
            int ok = s.ReplaySuccesses + (succeeded ? 1 : 0);
            int fails = succeeded ? 0 : s.ConsecutiveFailures + 1;
            double avg = s.ReplayHits == 0 ? elapsedMs : ((s.AvgReplayMs * s.ReplayHits) + elapsedMs) / hits;
            _skills[skillId] = s with
            {
                ReplayHits = hits,
                ReplaySuccesses = ok,
                ConsecutiveFailures = fails,
                EstimatedTurnsSaved = s.EstimatedTurnsSaved + (succeeded ? Math.Max(1, stepsSaved) : 0),
                AvgReplayMs = Math.Round(avg, 1),
                Enabled = fails < 2, // Auto-demote flaky skill after 2 consecutive failures
                LastUsedUtc = DateTimeOffset.UtcNow,
            };
            SaveLocked();
        }
    }

    public async Task<(bool Completed, AgentStepRecord[] Trace, string Summary)> TryReplaySkillAsync(
        CompiledSkill skill,
        nint targetHwnd,
        ElementRefTable refs,
        UiaGroundingEngine uia,
        SafetyGuard safety,
        bool fullAccess,
        Func<ComputerUseAction, SemanticSnapshot?, bool, Action<AnnotationItem>?, CancellationToken, ModelSlot?, bool, ModelSlot?, Action<HudStatusUpdate>?, Task<ToolExecutionResult>> executeAction,
        CancellationToken cancellation)
    {
        var sw = Stopwatch.StartNew();
        var trace = new List<AgentStepRecord>(skill.Steps.Length);
        nint activeHwnd = targetHwnd != 0 && ElementRefTable.IsWindowAlive(targetHwnd) ? targetHwnd : OsFastPath.FindWindow(skill.AppProcess);
        if (activeHwnd == 0) activeHwnd = OsFastPath.FindTopExternalWindow();

        SemanticSnapshot snap = uia.CaptureSnapshot(activeHwnd, resetRefs: true);
        int idx = 0;
        foreach (CompiledSkillStep step in skill.Steps)
        {
            cancellation.ThrowIfCancellationRequested();
            idx++;
            string? resolvedRef = null;
            if (step.Action == "interact" && (!string.IsNullOrWhiteSpace(step.TargetAutomationId) || !string.IsNullOrWhiteSpace(step.TargetName)))
            {
                SemanticElement? match = FindSelfHealing(refs, uia, step);
                if (match is null)
                {
                    sw.Stop();
                    RecordReplayOutcome(skill.Id, succeeded: false, sw.Elapsed.TotalMilliseconds, 0);
                    return (false, trace.ToArray(), $"Compiled step {idx} missed selector \"{step.TargetName ?? step.TargetAutomationId}\"; handing back to planner.");
                }
                resolvedRef = match.RefId;
            }

            var action = new ComputerUseAction(
                step.Action,
                Ref: resolvedRef,
                Op: step.Op,
                Target: step.Target,
                Text: step.Text,
                Keys: step.Keys,
                PressEnter: step.PressEnter);

            RiskAssessment risk = safety.EvaluateTier1(action, snap, resolvedRef is not null ? refs.Get(resolvedRef) : null, skill.Name);
            if (risk.Tier == RiskTier.Blocked || (!fullAccess && risk.Tier == RiskTier.ConfirmRequired))
            {
                sw.Stop();
                RecordReplayOutcome(skill.Id, succeeded: false, sw.Elapsed.TotalMilliseconds, 0);
                return (false, trace.ToArray(), $"Compiled step {idx} requires confirmation ({risk.Category}); handing to planner.");
            }

            ToolExecutionResult res = await executeAction(action, snap, false, null, cancellation, null, false, null, null).ConfigureAwait(false);
            trace.Add(new AgentStepRecord(idx, action, res.Succeeded, res.Message, res.StateMayHaveChanged, DateTimeOffset.UtcNow));
            if (!res.Succeeded)
            {
                sw.Stop();
                RecordReplayOutcome(skill.Id, succeeded: false, sw.Elapsed.TotalMilliseconds, 0);
                return (false, trace.ToArray(), $"Compiled step {idx} failed ({res.Message}); handing back to planner.");
            }
            if (res.StateMayHaveChanged)
            {
                await Task.Delay(120, cancellation).ConfigureAwait(false);
                nint fg = UiaGroundingEngine.ForegroundWindowHandle();
                if (fg != 0 && ElementRefTable.IsWindowAlive(fg))
                {
                    string fgProc = UiaGroundingEngine.GetProcessName(fg);
                    if (!string.IsNullOrEmpty(fgProc) && !fgProc.Equals("Nothing", StringComparison.OrdinalIgnoreCase))
                        activeHwnd = fg;
                }
                if (activeHwnd != 0 && ElementRefTable.IsWindowAlive(activeHwnd))
                    snap = uia.CaptureSnapshot(activeHwnd, resetRefs: false);
            }
        }

        sw.Stop();
        RecordReplayOutcome(skill.Id, succeeded: true, sw.Elapsed.TotalMilliseconds, skill.Steps.Length);
        return (true, trace.ToArray(), $"Done in {sw.Elapsed.TotalMilliseconds:0} ms (compiled shortcut · {skill.Steps.Length} steps, 0 LLM tokens).");
    }

    private static SemanticElement? FindSelfHealing(ElementRefTable refs, UiaGroundingEngine uia, CompiledSkillStep step)
    {
        SemanticElement[] all = refs.All().ToArray();
        if (!string.IsNullOrWhiteSpace(step.TargetAutomationId))
        {
            SemanticElement? byId = all.FirstOrDefault(e =>
                string.Equals(e.AutomationId, step.TargetAutomationId, StringComparison.OrdinalIgnoreCase));
            if (byId is not null) return byId;
        }
        if (!string.IsNullOrWhiteSpace(step.TargetName))
        {
            SemanticElement? byExact = all.FirstOrDefault(e =>
                (string.IsNullOrWhiteSpace(step.TargetRole) || string.Equals(e.Role, step.TargetRole, StringComparison.OrdinalIgnoreCase)) &&
                string.Equals(e.Name.Trim(), step.TargetName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byExact is not null) return byExact;
            SemanticElement? fuzzy = uia.FindBestElement(step.TargetName);
            if (fuzzy is not null) return fuzzy;
        }
        return null;
    }

    private void Load()
    {
        if (_path is null || !File.Exists(_path)) return;
        try
        {
            PersistedSkillStore? doc = JsonSerializer.Deserialize<PersistedSkillStore>(File.ReadAllText(_path));
            if (doc is null) return;
            lock (_lock)
            {
                bool hadLegacySkills = doc.Skills is { Length: > 0 };
                // Scrub any legacy auto-saved cross-task skills from disk; keep only AppPerfProfile data.
                _skills.Clear();
                _appProfiles.Clear();
                if (doc.AppProfiles is { Length: > 0 })
                    foreach (AppPerfProfile p in doc.AppProfiles)
                        if (!string.IsNullOrWhiteSpace(p.ProcessName))
                            _appProfiles[p.ProcessName] = p;
                _appTransitions.Clear();
                if (hadLegacySkills)
                    SaveLocked();
            }
        }
        catch { }
    }

    private void SaveLocked()
    {
        if (_path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var payload = new PersistedSkillStore([], _appProfiles.Values.ToArray(), new Dictionary<string, int>());
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload, JsonOpts));
            File.Move(tmp, _path, overwrite: true);
        }
        catch { }
    }

    private static string TrimName(string s)
    {
        string flat = s.ReplaceLineEndings(" ").Trim();
        return flat.Length <= 56 ? flat : flat[..55] + "…";
    }

    private sealed record PersistedSkillStore(
        CompiledSkill[]? Skills,
        AppPerfProfile[]? AppProfiles,
        Dictionary<string, int>? Transitions);

    [GeneratedRegex(@"[^a-z0-9\s]")]
    private static partial Regex NonWordRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();
}

internal sealed record TaskMacroStep(
    int SourceStep,
    string Action,
    string? Op = null,
    string? Target = null,
    string? Query = null,
    string? Zone = null,
    string? Text = null,
    string? Keys = null,
    string? Direction = null,
    int? Amount = null,
    bool ClearFirst = true,
    bool PressEnter = false,
    string? TargetName = null,
    string? TargetRole = null,
    string? TargetAutomationId = null,
    double? NormX = null,
    double? NormY = null,
    double? ToNormX = null,
    double? ToNormY = null)
{
    public string CompactLabel() => Action switch
    {
        "interact" => $"interact({Op ?? "click"},\"{Short(TargetName ?? TargetAutomationId ?? "?", 18)}\"{(Text is not null ? $",\"{Short(Text, 14)}\"" : "")})",
        "find_act" => $"find_act({Op ?? "click"},\"{Short(Query ?? Target ?? "", 18)}\")",
        "keys" => Keys is not null ? $"keys({Keys})" : $"type(\"{Short(Text ?? "", 16)}\")",
        "scroll" => $"scroll({Direction ?? "down"},{Amount ?? 5})",
        "web" => $"web({Op ?? "click_text"},\"{Short(Target ?? Text ?? "", 18)}\")",
        "click_at" => $"click_at({NormX:0},{NormY:0})",
        "drag_at" => $"drag_at({NormX:0},{NormY:0}->{ToNormX:0},{ToNormY:0})",
        "os" => $"os({Op},\"{Short(Target ?? "", 14)}\")",
        _ => $"{Action}({Op ?? ""})",
    };

    private static string Short(string s, int n) => s.Length <= n ? s : s[..(n - 1)] + "…";
}

internal sealed record TaskMacro(
    string Id,
    string Name,
    TaskMacroStep[] Steps,
    int RepeatRuns = 0);

/// <summary>
/// Strictly in-RAM, per-task macro grouping memory (never persisted to disk or shown in Routines!).
/// Lets the agent perform a multi-step action once (e.g., create &amp; format 1 Google Slide),
/// group those exact steps inside the active task context window, and replay them N times
/// deterministically (0 AI turns per repeat) with self-healing selectors and per-step SafetyGuard.
/// </summary>
internal sealed partial class InTaskMacroMemory
{
    private readonly List<TaskMacroStep> _steps = new(64);
    private readonly Dictionary<string, TaskMacro> _macros = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastMacroId;

    public bool HasSteps => _steps.Count > 0;
    public int StepCount => _steps.Count;
    public int MacroCount => _macros.Count;

    public void Clear()
    {
        _steps.Clear();
        _macros.Clear();
        _lastMacroId = null;
    }

    public TaskMacro[] ListMacros() => _macros.Values.ToArray();

    public void RecordStep(int stepNumber, ComputerUseAction action, SemanticElement? resolvedEl, bool succeeded)
    {
        if (!succeeded) return;
        // Skip meta, overlay, game, shell, and credential steps.
        if (action.Action is "done" or "ask" or "say" or "label_edit" or "widget" or "draw" or "checklist" or "callout" or "clear_label" or "guide" or "board" or "macro" or "draw_canvas")
            return;
        if (action.Action == "os" && action.Op is not ("wait" or "clipboard" or "set_clipboard"))
            return;
        if (resolvedEl is { IsPassword: true } or { IsRedacted: true })
            return;
        if (action.Action == "interact" &&
            string.IsNullOrWhiteSpace(resolvedEl?.AutomationId) &&
            string.IsNullOrWhiteSpace(resolvedEl?.Name) &&
            string.IsNullOrWhiteSpace(action.Target))
            return;

        // Bound RAM history cleanly to the active task window.
        if (_steps.Count >= 120) _steps.RemoveAt(0);
        _steps.Add(new TaskMacroStep(
            SourceStep: stepNumber,
            Action: action.Action,
            Op: action.Op,
            Target: action.Target,
            Query: action.Query,
            Zone: action.Zone,
            Text: action.Text,
            Keys: action.Keys,
            Direction: action.Direction,
            Amount: action.Amount,
            ClearFirst: action.ClearFirst,
            PressEnter: action.PressEnter,
            TargetName: resolvedEl?.Name,
            TargetRole: resolvedEl?.Role,
            TargetAutomationId: resolvedEl?.AutomationId,
            NormX: action.NormX,
            NormY: action.NormY,
            ToNormX: action.ToNormX,
            ToNormY: action.ToNormY));
    }

    /// <summary>
    /// Groups the last <paramref name="lastN"/> clean steps (or an explicit range like "2-6" / ["2","3","4"])
    /// into a named in-task macro in RAM.
    /// </summary>
    public TaskMacro? SaveMacro(string? name, int? lastN = null, string[]? items = null)
    {
        if (_steps.Count == 0) return null;
        TaskMacroStep[] slice;
        if (items is { Length: > 0 } && TryParseStepSlice(items, out int startIdx, out int endIdx))
        {
            slice = _steps.Where(s => s.SourceStep >= startIdx && s.SourceStep <= endIdx).ToArray();
            if (slice.Length == 0)
            {
                int a = Math.Clamp(startIdx - 1, 0, _steps.Count - 1);
                int b = Math.Clamp(endIdx - 1, a, _steps.Count - 1);
                slice = _steps.Skip(a).Take(b - a + 1).ToArray();
            }
        }
        else
        {
            int take = Math.Clamp(lastN is > 0 ? lastN.Value : Math.Min(_steps.Count, 8), 1, Math.Min(_steps.Count, 20));
            slice = _steps.TakeLast(take).ToArray();
        }
        if (slice.Length == 0) return null;

        string id = NormalizeMacroKey(string.IsNullOrWhiteSpace(name) ? $"group_{_macros.Count + 1}" : name!);
        string display = string.IsNullOrWhiteSpace(name) ? id : name.Trim();
        var macro = new TaskMacro(id, display, slice);
        _macros[id] = macro;
        _lastMacroId = id;
        return macro;
    }

    public TaskMacro? GetMacro(string? name)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            string key = NormalizeMacroKey(name);
            if (_macros.TryGetValue(key, out TaskMacro? found)) return found;
            // Friendly partial match
            TaskMacro? partial = _macros.Values.FirstOrDefault(m =>
                m.Id.Contains(key, StringComparison.OrdinalIgnoreCase) ||
                m.Name.Contains(name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (partial is not null) return partial;
        }
        if (_lastMacroId is not null && _macros.TryGetValue(_lastMacroId, out TaskMacro? last))
            return last;
        return TryAutoDetectLatestMacro(out TaskMacro? detected) ? detected : null;
    }

    public bool TryAutoDetectLatestMacro(out TaskMacro? macro)
    {
        macro = null;
        if (_steps.Count < 4) return false;
        string[] sigs = _steps.Select(s => $"{s.Action}:{s.Op ?? ""}:{s.TargetAutomationId ?? s.TargetName ?? s.Keys ?? ""}").ToArray();
        for (int len = Math.Min(8, sigs.Length / 2); len >= 2; len--)
        {
            int s2 = sigs.Length - len;
            int s1 = s2 - len;
            if (s1 < 0) continue;
            bool match = true;
            for (int k = 0; k < len; k++)
            {
                if (!string.Equals(sigs[s1 + k], sigs[s2 + k], StringComparison.OrdinalIgnoreCase))
                {
                    match = false;
                    break;
                }
            }
            if (match)
            {
                TaskMacroStep[] slice = _steps.Skip(s2).Take(len).ToArray();
                macro = new TaskMacro("auto_group", "auto_group", slice);
                return true;
            }
        }
        return false;
    }

    public static bool IsRepeatFollowUpGoal(string goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return false;
        return RepeatFollowUpRegex().IsMatch(goal);
    }

    public string FormatForPrompt()
    {
        if (_steps.Count == 0 && _macros.Count == 0) return "";
        var lines = new List<string>(3);
        if (_macros.Count > 0)
        {
            string list = string.Join(" | ", _macros.Values.Select(m => $"\"{m.Name}\" ({m.Steps.Length} steps, ran {m.RepeatRuns}x)"));
            lines.Add($"IN-TASK GROUPS (RAM only, this task): {list}. Replay with macro(op=\"run\", target=\"<name>\", amount=<count>).");
        }
        if (_steps.Count >= 1)
        {
            int start = Math.Max(0, _steps.Count - 10);
            string rec = string.Join(", ", _steps.Skip(start).Select(s => $"#{s.SourceStep}:{s.CompactLabel()}"));
            lines.Add($"RECENT GROUPABLE STEPS ({_steps.Count}): {rec}. To repeat the last N steps K times with 0 AI turns, call macro(op=\"save\", target=\"<name>\", amount=N) then macro(op=\"run\", target=\"<name>\", amount=K).");
        }
        return string.Join("\n", lines);
    }

    public async Task<ToolExecutionResult> ExecuteMacroAsync(
        TaskMacro macro,
        int repeatCount,
        nint targetHwnd,
        ElementRefTable refs,
        UiaGroundingEngine uia,
        SafetyGuard safety,
        bool fullAccess,
        Func<ComputerUseAction, SemanticSnapshot?, bool, Action<AnnotationItem>?, CancellationToken, ModelSlot?, bool, ModelSlot?, Action<HudStatusUpdate>?, Task<ToolExecutionResult>> executeAction,
        Func<bool> shouldAbort,
        Action<HudStatusUpdate>? onStatus,
        CancellationToken cancellation)
    {
        int totalReps = Math.Clamp(repeatCount, 1, 100);
        if (macro.Steps.Length == 0)
            return new(false, "Macro has no executable steps.", StateMayHaveChanged: false);

        string expectedProc = targetHwnd != 0 && ElementRefTable.IsWindowAlive(targetHwnd)
            ? UiaGroundingEngine.GetProcessName(targetHwnd)
            : "";
        nint activeHwnd = targetHwnd;
        int completedReps = 0;
        int consecutiveStepFails = 0;
        var sw = Stopwatch.StartNew();

        for (int rep = 1; rep <= totalReps; rep++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (shouldAbort())
                return new(true, $"Stopped repeating \"{macro.Name}\" after {completedReps}/{totalReps} run(s) due to user steering.", StateMayHaveChanged: true);

            if (activeHwnd != 0 && ElementRefTable.IsWindowAlive(activeHwnd))
            {
                string curProc = UiaGroundingEngine.GetProcessName(activeHwnd);
                if (!string.IsNullOrEmpty(expectedProc) && !string.Equals(curProc, expectedProc, StringComparison.OrdinalIgnoreCase))
                    return new(false, $"Stopped repeating \"{macro.Name}\" at {completedReps}/{totalReps}: window switched to {curProc}.", StateMayHaveChanged: true);
            }

            SemanticSnapshot snap = activeHwnd != 0 && ElementRefTable.IsWindowAlive(activeHwnd)
                ? uia.CaptureSnapshot(activeHwnd, resetRefs: true)
                : new SemanticSnapshot("", "", 0, ScreenRect.Empty, 1.0, DateTimeOffset.UtcNow, [], false, false, false, null, "", 0, 0, 0, []);

            for (int si = 0; si < macro.Steps.Length; si++)
            {
                cancellation.ThrowIfCancellationRequested();
                if (shouldAbort())
                    return new(true, $"Stopped repeating \"{macro.Name}\" after {completedReps}/{totalReps} run(s) (step {si + 1}/{macro.Steps.Length}) due to user steering.", StateMayHaveChanged: true);

                TaskMacroStep st = macro.Steps[si];
                onStatus?.Invoke(new(HudState.Acting,
                    $"Repeating \"{macro.Name}\" ({rep}/{totalReps})…",
                    $"Step {si + 1}/{macro.Steps.Length}: {st.CompactLabel()}",
                    snap.WindowTitle, "GROUP", rep, totalReps));

                string? resolvedRef = null;
                if (st.Action == "interact")
                {
                    SemanticElement? match = FindBestSelector(refs, uia, st);
                    if (match is null)
                    {
                        consecutiveStepFails++;
                        if (consecutiveStepFails >= 2)
                            return new(false, $"Completed {completedReps}/{totalReps} runs of \"{macro.Name}\"; step {si + 1} could not find \"{st.TargetName ?? st.TargetAutomationId}\". Handing back to planner.", StateMayHaveChanged: true);
                        await Task.Delay(180, cancellation).ConfigureAwait(false);
                        if (activeHwnd != 0) snap = uia.CaptureSnapshot(activeHwnd, resetRefs: true);
                        match = FindBestSelector(refs, uia, st);
                        if (match is null)
                            return new(false, $"Completed {completedReps}/{totalReps} runs of \"{macro.Name}\"; step {si + 1} missing \"{st.TargetName ?? st.TargetAutomationId}\". Handing back to planner.", StateMayHaveChanged: true);
                    }
                    resolvedRef = match.RefId;
                }

                var action = new ComputerUseAction(
                    Action: st.Action,
                    Ref: resolvedRef,
                    Op: st.Op,
                    Target: st.Target,
                    Query: st.Query,
                    Zone: st.Zone,
                    Text: st.Text,
                    Keys: st.Keys,
                    Direction: st.Direction,
                    Amount: st.Amount,
                    ClearFirst: st.ClearFirst,
                    PressEnter: st.PressEnter,
                    NormX: st.NormX,
                    NormY: st.NormY,
                    ToNormX: st.ToNormX,
                    ToNormY: st.ToNormY);

                RiskAssessment risk = safety.EvaluateTier1(action, snap, resolvedRef is not null ? refs.Get(resolvedRef) : null, macro.Name);
                if (risk.Tier == RiskTier.Blocked || (!fullAccess && risk.Tier == RiskTier.ConfirmRequired))
                    return new(false, $"Completed {completedReps}/{totalReps} runs of \"{macro.Name}\"; step {si + 1} paused for safety ({risk.Category}).", StateMayHaveChanged: true);

                ToolExecutionResult res = await executeAction(action, snap, false, null, cancellation, null, false, null, onStatus).ConfigureAwait(false);
                if (!res.Succeeded)
                {
                    consecutiveStepFails++;
                    return new(false, $"Completed {completedReps}/{totalReps} runs of \"{macro.Name}\"; step {si + 1} failed ({res.Message}). Handing back to planner.", StateMayHaveChanged: true);
                }
                consecutiveStepFails = 0;

                if (res.StateMayHaveChanged)
                {
                    await Task.Delay(65, cancellation).ConfigureAwait(false);
                    nint fg = UiaGroundingEngine.ForegroundWindowHandle();
                    if (fg != 0 && ElementRefTable.IsWindowAlive(fg) &&
                        !UiaGroundingEngine.GetProcessName(fg).Equals("Nothing", StringComparison.OrdinalIgnoreCase))
                    {
                        activeHwnd = fg;
                    }
                    if (si + 1 < macro.Steps.Length && activeHwnd != 0 && ElementRefTable.IsWindowAlive(activeHwnd))
                        snap = uia.CaptureSnapshot(activeHwnd, resetRefs: false);
                }
            }

            completedReps = rep;
            if (rep < totalReps)
                await Task.Delay(75, cancellation).ConfigureAwait(false);
        }

        sw.Stop();
        if (_macros.TryGetValue(macro.Id, out TaskMacro? existing))
            _macros[macro.Id] = existing with { RepeatRuns = existing.RepeatRuns + completedReps };

        return new(true,
            $"Repeated \"{macro.Name}\" ({macro.Steps.Length} grouped steps) {completedReps}× in {sw.Elapsed.TotalSeconds:0.1}s (0 AI turns used for repeats).",
            StateMayHaveChanged: true);
    }

    private static SemanticElement? FindBestSelector(ElementRefTable refs, UiaGroundingEngine uia, TaskMacroStep step)
    {
        SemanticElement[] all = refs.All().ToArray();
        if (!string.IsNullOrWhiteSpace(step.TargetAutomationId))
        {
            SemanticElement? byId = all.FirstOrDefault(e =>
                string.Equals(e.AutomationId, step.TargetAutomationId, StringComparison.OrdinalIgnoreCase));
            if (byId is not null) return byId;
        }
        if (!string.IsNullOrWhiteSpace(step.TargetName))
        {
            SemanticElement? byExact = all.FirstOrDefault(e =>
                (string.IsNullOrWhiteSpace(step.TargetRole) || string.Equals(e.Role, step.TargetRole, StringComparison.OrdinalIgnoreCase)) &&
                string.Equals(e.Name.Trim(), step.TargetName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byExact is not null) return byExact;
            SemanticElement? fuzzy = uia.FindBestElement(step.TargetName);
            if (fuzzy is not null) return fuzzy;
        }
        return null;
    }

    private static bool TryParseStepSlice(string[] items, out int startIdx, out int endIdx)
    {
        startIdx = 0;
        endIdx = 0;
        if (items.Length == 1 && items[0].Contains('-'))
        {
            string[] parts = items[0].Split('-', StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && int.TryParse(parts[0], out startIdx) && int.TryParse(parts[1], out endIdx) && startIdx > 0 && endIdx >= startIdx)
                return true;
        }
        var nums = new List<int>();
        foreach (string it in items)
            if (int.TryParse(it.Trim().TrimStart('#'), out int n) && n > 0)
                nums.Add(n);
        if (nums.Count > 0)
        {
            startIdx = nums.Min();
            endIdx = nums.Max();
            return true;
        }
        return false;
    }

    private static string NormalizeMacroKey(string raw) =>
        Regex.Replace(raw.Trim().ToLowerInvariant(), @"[^a-z0-9_]+", "_").Trim('_') is { Length: > 0 } k ? k : "group_1";

    [GeneratedRegex(@"\b(repeat|do that again|same thing|same steps|more times|more slides|more rows|more items|more pages|another \d+|next \d+|for \d+ more)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RepeatFollowUpRegex();
}
