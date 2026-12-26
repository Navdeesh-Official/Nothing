using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nothing.ComputerUse;

internal interface IWorkflowMemory
{
    RoutineDefinition? FindByNameOrAlias(string query);
    RoutineDefinition[] ListAll();
    void Save(RoutineDefinition routine);
    bool Delete(string name);
}

internal sealed partial class RoutineStore : IWorkflowMemory
{
    private readonly string _directory;

    public string DirectoryPath => _directory;

    public RoutineStore(string dataDirectory)
    {
        _directory = Path.Combine(dataDirectory, "routines");
    }

    public RoutineDefinition[] ListAll()
    {
        if (!Directory.Exists(_directory)) return [];
        var list = new List<RoutineDefinition>();
        foreach (string file in Directory.EnumerateFiles(_directory, "*.json"))
        {
            try
            {
                string json = File.ReadAllText(file, Encoding.UTF8);
                if (JsonSerializer.Deserialize<RoutineDefinition>(json, ComputerUseJson.Options) is { } r)
                    list.Add(r);
            }
            catch { }
        }
        return list.OrderByDescending(r => r.LastRunUtc ?? r.CreatedUtc).ToArray();
    }

    public RoutineDefinition? FindByNameOrAlias(string query)
    {
        string phrase = query.Trim();
        if (phrase.Length == 0) return null;
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { phrase };
        string spoken = phrase.TrimEnd('.', '!').TrimEnd();
        candidates.Add(spoken);
        Match command = RoutineCommand().Match(spoken);
        if (command.Success) candidates.Add(command.Groups[1].Value);

        // A shared alias or overlapping command must never select a routine by recency.
        bool Matches(string? value) => !string.IsNullOrWhiteSpace(value) && candidates.Contains(value.Trim());
        var matches = ListAll().Where(r => Matches(r.Name) || r.VoiceAliases?.Any(Matches) == true)
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    [GeneratedRegex(@"\A(?:please\s+)?(?:run|start|execute|play)\s+(.+)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RoutineCommand();

    internal static bool CanReplay(ComputerUseAction action, SemanticElement? element)
    {
        if (element is { IsPassword: true } or { IsRedacted: true }) return false;
        string?[] fields = [action.Text, action.Arg, action.Arg2, action.Url, action.Target, action.Query, action.Selector];
        return fields.Concat(action.Items ?? []).All(value => value is null ||
            (!value.Contains(PrivacyRedactor.Mask) && PrivacyRedactor.RedactSecrets(value) == value));
    }

    public RoutineDefinition BuildFromTrace(string name, string description, string? targetProcess,
        IReadOnlyList<AgentStepRecord> trace, ElementRefTable refs, string[]? voiceAliases = null)
    {
        var steps = new List<RoutineStep>();
        foreach (AgentStepRecord rec in trace.Where(r => r.Succeeded))
        {
            ComputerUseAction a = rec.Action;
            if (a.Action is "drill_down" or "done" or "ask" or "ask_user" or "say" or "callout" or "clear_label" or "guide" or "annotate") continue;
            if (a.Action == "see" && a.Op is not ("copy_region" or "lens")) continue;
            if (a.Action == "web" && a.Op is "forms" or "extract" or "extract_text") continue;
            SemanticElement? el = !string.IsNullOrWhiteSpace(a.Ref) ? refs.Get(a.Ref) : null;
            if (!CanReplay(a, el))
                throw new InvalidOperationException("Sensitive steps cannot be saved as a routine.");
            ScreenRect? relBounds = null;
            if (el is { Bounds.IsEmpty: false } && el.Hwnd != 0 && ElementRefTable.IsWindowAlive(el.Hwnd))
            {
                ScreenRect win = ScreenCaptureEngine.GetClientScreenBounds(el.Hwnd);
                if (!win.IsEmpty)
                    relBounds = new ScreenRect(el.Bounds.X - win.X, el.Bounds.Y - win.Y, el.Bounds.Width, el.Bounds.Height);
            }
            steps.Add(new RoutineStep(
                Action: a.Action,
                TargetRole: el?.Role,
                TargetName: el is { IsPassword: false, IsRedacted: false } ? el.Name : (a.Query ?? a.Target),
                TargetAutomationId: el?.AutomationId,
                TargetRefHint: a.Ref,
                Text: el is { IsPassword: true } ? null : a.Text,
                Keys: a.Keys,
                Direction: a.Direction,
                Amount: a.Amount,
                BrowserOp: a.BrowserOp ?? a.Op,
                Url: a.Url ?? a.Target,
                Selector: a.Selector,
                OsTool: a.OsTool ?? a.Op,
                Arg: a.Arg ?? a.Target,
                Arg2: a.Arg2 ?? a.Text,
                RelativeBounds: relBounds,
                CdpSelector: a.Selector,
                Items: a.Items, DurationSec: a.DurationSec, Anchor: a.Anchor, CheckIndices: a.CheckIndices));
        }

        return new RoutineDefinition(
            Name: PrivacyRedactor.RedactSecrets(name.Trim()),
            Description: PrivacyRedactor.RedactSecrets(description.Trim()),
            TargetProcess: targetProcess,
            CreatedUtc: DateTimeOffset.UtcNow,
            LastRunUtc: null,
            Steps: steps.ToArray(),
            VoiceAliases: voiceAliases ?? [name.Trim().ToLowerInvariant()]);
    }

    public RoutineDefinition PromoteFromTrace(string name, string description, string? targetProcess,
        IReadOnlyList<AgentStepRecord> trace, ElementRefTable refs, string[]? voiceAliases = null)
    {
        RoutineDefinition routine = BuildFromTrace(name, description, targetProcess, trace, refs, voiceAliases);
        Save(routine);
        return routine;
    }

    public void Save(RoutineDefinition routine)
    {
        Directory.CreateDirectory(_directory);
        string slug = SafeSlug(routine.Name);
        string path = Path.Combine(_directory, slug + ".json");
        WriteAtomic(Path.ChangeExtension(path, ".yaml"), ExportYaml(routine));
        WriteAtomic(path, JsonSerializer.Serialize(routine, ComputerUseJson.Options));
    }

    private static void WriteAtomic(string path, string content)
    {
        string stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(stage, content, new UTF8Encoding(false));
            File.Move(stage, path, overwrite: true);
        }
        finally { File.Delete(stage); }
    }

    public bool Delete(string name)
    {
        if (!Directory.Exists(_directory)) return false;
        string slug = SafeSlug(name);
        bool removed = false;
        foreach (string ext in new[] { ".json", ".yaml" })
        {
            string p = Path.Combine(_directory, slug + ext);
            if (File.Exists(p)) { try { File.Delete(p); removed = true; } catch { } }
        }
        return removed;
    }

    public static string[] ExtractVariables(RoutineDefinition routine)
    {
        var vars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (RoutineStep s in routine.Steps)
        {
            foreach (string item in s.Items ?? []) CollectVars(item, vars);
            CollectVars(s.Text, vars);
            CollectVars(s.Url, vars);
            CollectVars(s.Arg, vars);
            CollectVars(s.Arg2, vars);
            CollectVars(s.TargetName, vars);
        }
        return vars.OrderBy(v => v, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static RoutineDefinition ApplyVariables(RoutineDefinition routine, IReadOnlyDictionary<string, string> values)
    {
        if (values.Count == 0) return routine;
        string? Sub(string? input)
        {
            if (string.IsNullOrEmpty(input)) return input;
            return PlaceholderPattern().Replace(input, m =>
            {
                string key = m.Groups[1].Value.Trim();
                return values.TryGetValue(key, out string? val) ? val : m.Value;
            });
        }
        var updated = routine.Steps.Select(s => s with
        {
            Items = s.Items?.Select(item => Sub(item) ?? "").ToArray(),
            Text = Sub(s.Text),
            Url = Sub(s.Url),
            Arg = Sub(s.Arg),
            Arg2 = Sub(s.Arg2),
            TargetName = Sub(s.TargetName),
        }).ToArray();
        return routine with { Steps = updated };
    }

    private static void CollectVars(string? value, HashSet<string> target)
    {
        if (string.IsNullOrEmpty(value)) return;
        foreach (Match m in PlaceholderPattern().Matches(value))
            if (m.Groups[1].Success && !string.IsNullOrWhiteSpace(m.Groups[1].Value))
                target.Add(m.Groups[1].Value.Trim());
    }

    /// <summary>
    /// Self-healing multi-key selector cascade: AutomationId -> Name + ControlType -> OCR match -> RelativeBounds.
    /// </summary>
    public static (SemanticElement? Match, ScreenRect? FallbackPoint, string Strategy) ResolveSelfHealingSelector(
        RoutineStep step,
        IReadOnlyList<SemanticElement> uiaElements,
        IReadOnlyList<SemanticElement>? ocrElements,
        ScreenRect clientBounds)
    {
        // 1. Exact AutomationId match
        if (!string.IsNullOrWhiteSpace(step.TargetAutomationId))
        {
            var byId = uiaElements.FirstOrDefault(e =>
                string.Equals(e.AutomationId, step.TargetAutomationId, StringComparison.OrdinalIgnoreCase));
            if (byId is not null) return (byId, null, "AutomationId");
        }

        // 2. Name + ControlType (Role) match
        if (!string.IsNullOrWhiteSpace(step.TargetName))
        {
            var byNameRole = uiaElements.FirstOrDefault(e =>
                (string.IsNullOrWhiteSpace(step.TargetRole) || string.Equals(e.Role, step.TargetRole, StringComparison.OrdinalIgnoreCase)) &&
                (string.Equals(e.Name, step.TargetName, StringComparison.OrdinalIgnoreCase) ||
                 e.Name.Contains(step.TargetName, StringComparison.OrdinalIgnoreCase)));
            if (byNameRole is not null) return (byNameRole, null, "Name+ControlType");

            // 3. OCR fallback match
            if (ocrElements is { Count: > 0 })
            {
                var byOcr = ocrElements.FirstOrDefault(e =>
                    e.Name.Contains(step.TargetName, StringComparison.OrdinalIgnoreCase) ||
                    UiaGroundingEngine.FuzzyScore(step.TargetName, e.Name, null, null, e.Role) >= 0.65);
                if (byOcr is not null) return (byOcr, null, "OCR");
            }
        }

        // 4. RelativeBounds fallback translated against live window client origin
        if (step.RelativeBounds is { IsEmpty: false } rb && !clientBounds.IsEmpty)
        {
            var abs = new ScreenRect(clientBounds.X + rb.X, clientBounds.Y + rb.Y, rb.Width, rb.Height);
            return (null, abs, "RelativeBounds");
        }

        return (null, null, "None");
    }

    public async Task<AgentRunResult> ReplayAsync(
        RoutineDefinition routine,
        nint targetHwnd,
        IPerceptionProvider uia,
        ComputerUseAgent agent,
        SafetyGuard safety,
        Func<ApprovalRequest, CancellationToken, Task<bool>> requestApproval,
        Action<HudStatusUpdate> onStatus,
        CancellationToken cancellation,
        bool fullAccess = false,
        OcrFallback? ocr = null)
    {
        var trace = new List<AgentStepRecord>();
        nint hwnd = targetHwnd;
        if (!string.IsNullOrWhiteSpace(routine.TargetProcess))
        {
            nint found = OsFastPath.FindWindow(routine.TargetProcess);
            if (found != 0) hwnd = found;
        }

        for (int i = 0; i < routine.Steps.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            RoutineStep s = routine.Steps[i];
            onStatus(new(HudState.Acting, $"Routine: {routine.Name}", $"Step {i + 1}/{routine.Steps.Length}: {s.Action}", Step: i + 1, MaxSteps: routine.Steps.Length));

            SemanticSnapshot? snap = hwnd != 0 && ElementRefTable.IsWindowAlive(hwnd)
                ? uia.CaptureSnapshot(hwnd, resetRefs: false, maxNodes: 96) : null;
            string? resolvedRef = null;
            SemanticElement? targetEl = null;
            int? fallbackX = null, fallbackY = null;
            if (!string.IsNullOrWhiteSpace(s.TargetName) || !string.IsNullOrWhiteSpace(s.TargetAutomationId) || s.RelativeBounds is not null)
            {
                if (snap is null) return new(false, "Routine target window disappeared.", trace.ToArray());
                ScreenRect client = hwnd != 0 && ElementRefTable.IsWindowAlive(hwnd) ? ScreenCaptureEngine.GetClientScreenBounds(hwnd) : ScreenRect.Empty;
                var (match, fbRect, strategy) = ResolveSelfHealingSelector(s, snap.Elements, null, client);
                if (match is null && ocr is { IsAvailable: true } && hwnd != 0)
                {
                    SemanticElement[] ocrNodes = await ocr.ExtractTextElementsAsync(hwnd, 64, cancellation: cancellation).ConfigureAwait(false);
                    (match, fbRect, strategy) = ResolveSelfHealingSelector(s, snap.Elements, ocrNodes, client);
                }
                if (match is not null)
                {
                    resolvedRef = match.RefId;
                    targetEl = match;
                }
                else if (fbRect is { IsEmpty: false } r)
                {
                    fallbackX = r.CenterX;
                    fallbackY = r.CenterY;
                    resolvedRef = null;
                }
            }

            var action = new ComputerUseAction(
                Action: s.Action,
                Items: s.Items, DurationSec: s.DurationSec, Anchor: s.Anchor, CheckIndices: s.CheckIndices,
                Ref: resolvedRef,
                X: fallbackX,
                Y: fallbackY,
                Text: s.Text,
                Keys: s.Keys,
                Direction: s.Direction,
                Amount: s.Amount,
                BrowserOp: s.BrowserOp,
                Url: s.Url,
                Selector: s.CdpSelector ?? s.Selector,
                OsTool: s.OsTool,
                Arg: s.Arg,
                Arg2: s.Arg2,
                Query: s.TargetName,
                Target: s.Arg ?? s.Url,
                Op: s.BrowserOp ?? s.OsTool ?? (s.Action == "interact" ? (s.Text is not null ? "fill" : "click") : null));

            RiskAssessment risk = safety.EvaluateTier1(action, snap, targetEl, routine.Name);
            if (risk.Tier == RiskTier.Blocked)
                return new(false, $"Routine blocked at step {i + 1}: {risk.Reason}", trace.ToArray());
            if (risk.NeedsApproval(fullAccess))
            {
                onStatus(new(HudState.PausedApproval, "Routine approval needed", risk.Reason));
                bool ok = await requestApproval(new($"Approve routine step {i + 1}?", risk.Category, risk.Reason, risk.Preview, false,
                    CanScopeApprove: !SafetyGuard.IsScopeApprovalForbidden(risk.Category), AppProcess: routine.TargetProcess), cancellation).ConfigureAwait(false);
                if (!ok) return new(false, "Routine canceled by user.", trace.ToArray());
            }

            ToolExecutionResult exec = await agent.ExecuteActionAsync(action, snap, false, null, cancellation).ConfigureAwait(false);
            trace.Add(new(i + 1, action, exec.Succeeded, exec.Message, exec.StateMayHaveChanged, DateTimeOffset.UtcNow));
            if (!exec.Succeeded)
                return new(false, $"Routine stopped at step {i + 1}: {exec.Message}", trace.ToArray());

            if (exec.StateMayHaveChanged)
                await uia.WaitForSettleAsync(120, 80, 500, cancellation).ConfigureAwait(false);
        }

        Save(routine with { LastRunUtc = DateTimeOffset.UtcNow });
        onStatus(new(HudState.Done, $"Routine '{routine.Name}' complete", $"{routine.Steps.Length} steps ran."));
        return new(true, $"Completed routine '{routine.Name}' ({routine.Steps.Length} steps).", trace.ToArray());
    }

    public static string ExportYaml(RoutineDefinition r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"name: {Quote(r.Name)}");
        sb.AppendLine($"description: {Quote(r.Description)}");
        if (!string.IsNullOrWhiteSpace(r.TargetProcess)) sb.AppendLine($"target_process: {Quote(r.TargetProcess)}");
        sb.AppendLine("steps:");
        foreach (RoutineStep s in r.Steps)
        {
            sb.AppendLine($"  - action: {s.Action}");
            if (s.TargetRole is not null) sb.AppendLine($"    role: {Quote(s.TargetRole)}");
            if (s.TargetName is not null) sb.AppendLine($"    name: {Quote(s.TargetName)}");
            if (s.TargetAutomationId is not null) sb.AppendLine($"    automation_id: {Quote(s.TargetAutomationId)}");
            if (s.Text is not null) sb.AppendLine($"    text: {Quote(s.Text)}");
            if (s.Items is not null) sb.AppendLine($"    items: {JsonSerializer.Serialize(s.Items)}");
            if (s.DurationSec is not null) sb.AppendLine($"    duration_sec: {s.DurationSec}");
            if (s.Anchor is not null) sb.AppendLine($"    anchor: {Quote(s.Anchor)}");
            if (s.CheckIndices is not null) sb.AppendLine($"    check_indices: {JsonSerializer.Serialize(s.CheckIndices)}");
            if (s.Keys is not null) sb.AppendLine($"    keys: {Quote(s.Keys)}");
            if (s.OsTool is not null) sb.AppendLine($"    os_tool: {Quote(s.OsTool)}");
            if (s.Arg is not null) sb.AppendLine($"    arg: {Quote(s.Arg)}");
            if (s.BrowserOp is not null) sb.AppendLine($"    browser_op: {Quote(s.BrowserOp)}");
            if (s.Url is not null) sb.AppendLine($"    url: {Quote(s.Url)}");
        }
        return sb.ToString();
    }

    private static string Quote(string v) => "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"").ReplaceLineEndings(" ") + "\"";

    private static string SafeSlug(string name)
    {
        string s = NonSlug().Replace(name.ToLowerInvariant(), "-").Trim('-');
        return s.Length == 0 ? "routine" : s.Length > 48 ? s[..48] : s;
    }

    [GeneratedRegex(@"[^a-z0-9_-]+")]
    private static partial Regex NonSlug();

    [GeneratedRegex(@"\{\{([a-zA-Z0-9_.\- ]+)\}\}")]
    private static partial Regex PlaceholderPattern();
}
