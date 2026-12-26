namespace Nothing.ComputerUse;

/// <summary>
/// Cycle detection (A-B-A-B, A-B-C-A-B-C), 2-strike escalation tracking, premature-done verification,
/// missing-required-field extraction, chat read-only protection, and human-check/CAPTCHA guards.
/// </summary>
internal sealed class LoopRecovery
{
    public int ConsecutiveNoChange { get; set; }
    public int ConsecutiveSameAction { get; set; }
    public int ConsecutiveFailures { get; set; }
    public int PrematureDoneRejections { get; set; }
    public int LoopWarnings { get; set; }
    public bool TriedHardwareFallback { get; set; }
    public bool PendingEscalation { get; set; }
    public string? PendingEscalationReason { get; set; }
    public string? LastActionSig { get; set; }
    public List<(string Sig, string WindowTitle, string? ResultMarker)> RecentSteps { get; } = new(16);

    public void Reset()
    {
        ConsecutiveNoChange = 0;
        ConsecutiveSameAction = 0;
        ConsecutiveFailures = 0;
        PrematureDoneRejections = 0;
        LoopWarnings = 0;
        TriedHardwareFallback = false;
        PendingEscalation = false;
        PendingEscalationReason = null;
        LastActionSig = null;
        RecentSteps.Clear();
    }

    public void RequestEscalation(string reason)
    {
        PendingEscalation = true;
        PendingEscalationReason = reason;
    }

    public (bool Escalate, string? Reason) ConsumeEscalation()
    {
        bool esc = PendingEscalation;
        string? reason = PendingEscalationReason;
        PendingEscalation = false;
        PendingEscalationReason = null;
        return (esc, reason);
    }

    public void RecordStepOutcome(ComputerUseAction action, ToolExecutionResult exec, string windowTitle)
    {
        string curSig = action.CompactSummary();
        if (action.Action is not ("scroll" or "keys") &&
            !(action.Action == "board" && string.Equals(action.Op, "wait_turn", StringComparison.OrdinalIgnoreCase)) &&
            string.Equals(curSig, LastActionSig, StringComparison.OrdinalIgnoreCase))
            ConsecutiveSameAction++;
        else
            ConsecutiveSameAction = 0;
        LastActionSig = curSig;
        ConsecutiveFailures = exec.Succeeded ? 0 : ConsecutiveFailures + 1;

        string resultMarker = !string.IsNullOrEmpty(exec.ExtractedData)
            ? $"data:{exec.ExtractedData.Length}:{StringComparer.Ordinal.GetHashCode(exec.ExtractedData)}"
            : exec.Succeeded ? "ok" : "fail";
        RecentSteps.Add((curSig, windowTitle, resultMarker));
        if (RecentSteps.Count > 12) RecentSteps.RemoveAt(0);
    }

    public void UpdateLastVisualMarker(string visualToken)
    {
        if (string.IsNullOrWhiteSpace(visualToken) || RecentSteps.Count == 0) return;
        var last = RecentSteps[^1];
        if (last.ResultMarker == "ok")
            RecentSteps[^1] = last with { ResultMarker = visualToken };
    }

    public static bool DetectActionCycle(
        IReadOnlyList<(string Sig, string WindowTitle, string? ResultMarker)> history,
        out string? description)
    {
        description = null;
        int n = history.Count;
        // Check period 2 (A-B-A-B) and period 3 (A-B-C-A-B-C) with zero window/title change or new extracted data.
        foreach (int period in new[] { 2, 3 })
        {
            int need = period * 2;
            if (n < need) continue;
            bool match = true;
            string win = history[n - 1].WindowTitle;
            for (int i = 0; i < period; i++)
            {
                var a = history[n - need + i];
                var b = history[n - period + i];
                if (!string.Equals(a.Sig, b.Sig, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(a.WindowTitle, win, StringComparison.Ordinal) ||
                    !string.Equals(b.WindowTitle, win, StringComparison.Ordinal) ||
                    !string.Equals(a.ResultMarker, b.ResultMarker, StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }
            if (match)
            {
                bool allSame = Enumerable.Range(n - period, period).Select(idx => history[idx].Sig)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;
                if (allSame) continue; // handled by single-action repeat guard
                description = string.Join(" -> ", Enumerable.Range(n - period, period).Select(idx => history[idx].Sig));
                return true;
            }
        }
        return false;
    }

    public static string BuildLoopStopSummary(int totalSteps, string cycleDesc, IReadOnlyList<AgentStepRecord> trace)
    {
        bool wroteFile = trace.Any(t => t.Succeeded && t.Action.Action == "os" && t.Action.Op is "write" or "write_file");
        string progress = wroteFile ? " A file write step succeeded earlier." : "";
        return $"Stopped after {totalSteps} steps because the agent kept repeating the same loop ({cycleDesc}) without making visible progress.{progress} Try rephrasing the task or switching planner model.";
    }

    public static string BuildTurnLimitSummary(int maxTurns, bool unlimited, IReadOnlyList<AgentStepRecord> trace)
    {
        string capLabel = unlimited ? $"the default safety cap of {maxTurns} turns (Max turns = 0)" : $"{maxTurns} turns";
        string lastSteps = trace.Count > 0
            ? " Last steps: " + string.Join("; ", trace.TakeLast(3).Select(t => $"{t.Action.CompactSummary()} ({(t.Succeeded ? "ok" : "failed")})")) + "."
            : "";
        bool wroteFile = trace.Any(t => t.Succeeded && t.Action.Action == "os" && t.Action.Op is "write" or "write_file");
        string progress = wroteFile ? " A file write step succeeded." : "";
        return $"Stopped after reaching {capLabel}.{progress}{lastSteps} Try narrowing the task, checking the planner model, or raising Max turns in Settings.";
    }

    public static string[] FindMissingRequiredFormFields(string formSummary, string goal, FormProfile? profile)
    {
        if (string.IsNullOrWhiteSpace(formSummary)) return [];
        string g = goal.ToLowerInvariant();
        var missing = new List<string>();
        foreach (string rawLine in formSummary.Split('\n'))
        {
            string line = rawLine.Trim();
            bool isRequired = line.Contains("required", StringComparison.OrdinalIgnoreCase) || line.Contains('*');
            if (!isRequired) continue;
            int q1 = line.IndexOf('"');
            int q2 = q1 >= 0 ? line.IndexOf('"', q1 + 1) : -1;
            if (q1 < 0 || q2 <= q1 + 1) continue;
            string label = line[(q1 + 1)..q2].Replace("*", "").Trim();
            if (label.Length < 2) continue;
            if (line.Contains(" = \"", StringComparison.Ordinal)) continue; // already filled!
            string l = label.ToLowerInvariant();
            if (l.Contains("agree") || l.Contains("terms") || l.Contains("consent") ||
                l.Contains("leave it blank") || l.Contains("optional") || l.StartsWith("record ", StringComparison.Ordinal))
                continue;

            bool covered = false;
            if (l.Contains("father") || l.Contains("mother") || l.Contains("enrollment") || l.Contains("roll") || l.Contains("admission") || l.Contains("id"))
                covered = !string.IsNullOrWhiteSpace(profile?.ExtraNotes) && profile!.ExtraNotes.Contains(l.Split(' ')[0], StringComparison.OrdinalIgnoreCase);
            else if (l.Contains("name") && !l.Contains("user") && !l.Contains("company") && !l.Contains("school"))
                covered = !string.IsNullOrWhiteSpace(profile?.FullName) || g.Contains("name is") || g.Contains("name:");
            else if (l.Contains("email") || l.Contains("e-mail"))
                covered = !string.IsNullOrWhiteSpace(profile?.Email) || g.Contains("@");
            else if (l.Contains("phone") || l.Contains("mobile") || l.Contains("contact"))
                covered = !string.IsNullOrWhiteSpace(profile?.Phone);
            else if (l.Contains("school") || l.Contains("college") || l.Contains("org") || l.Contains("company") || l.Contains("institute"))
                covered = !string.IsNullOrWhiteSpace(profile?.Organization);
            else if (l.Contains("city") || l.Contains("address") || l.Contains("location"))
                covered = !string.IsNullOrWhiteSpace(profile?.City);
            else if (!string.IsNullOrWhiteSpace(profile?.ExtraNotes))
            {
                string[] tokens = l.Split([' ', '-', '_', '/'], StringSplitOptions.RemoveEmptyEntries).Where(t => t.Length >= 3).ToArray();
                covered = tokens.Length > 0 && tokens.Any(t => profile!.ExtraNotes.Contains(t, StringComparison.OrdinalIgnoreCase));
            }
            if (!covered)
                missing.Add(label);
        }
        return missing.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static bool IsChatMessageInput(SemanticElement? el, SemanticSnapshot snap)
    {
        if (el is null) return false;
        string name = (el.Name ?? "").ToLowerInvariant();
        string aid = (el.AutomationId ?? "").ToLowerInvariant();
        if (name.Contains("search") || aid.Contains("search")) return false;
        bool isChatApp = snap.ProcessName.Contains("whatsapp", StringComparison.OrdinalIgnoreCase) ||
                         snap.ProcessName.Contains("telegram", StringComparison.OrdinalIgnoreCase) ||
                         snap.ProcessName.Contains("discord", StringComparison.OrdinalIgnoreCase) ||
                         snap.WindowTitle.Contains("whatsapp", StringComparison.OrdinalIgnoreCase);
        if (name.Contains("message input") || name.Contains("type a message") || name.Contains("send a message") ||
            aid.Contains("messageinput") || aid.Contains("chatinput"))
            return true;
        return isChatApp && el.Role is "edit" or "combobox" && name.Contains("message");
    }

    public static bool IsPrematureDoneSummary(string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary)) return false;
        string s = summary.ToLowerInvariant();
        foreach (string offer in new[] { "let me know if ", "if you need ", "feel free to ", "just ask if ", "tell me if you need " })
        {
            int idx = s.IndexOf(offer, StringComparison.Ordinal);
            if (idx >= 0) s = s[..idx].Trim();
        }
        if (s.Length == 0) return false;
        string[] incompleteSignals =
        [
            "not yet complete", "not complete", "incomplete", "not finished", "not yet finished",
            "has not been confirmed", "not yet installed", "not yet opened", "not yet clicked",
            "need to open", "need to click", "need to install", "need to continue",
            "i need to ", "still need to", "next step is", "will now ", "haven't finished",
            "haven't completed", "couldn't finish", "unable to complete", "still in progress",
        ];
        return incompleteSignals.Any(sig => s.Contains(sig, StringComparison.Ordinal));
    }

    public static bool VerifyGoalBeforeDone(
        string goal,
        nint activeHwnd,
        SemanticSnapshot? currentSnap,
        IReadOnlyList<AgentStepRecord> trace,
        out string? rejectReason,
        Func<string, bool>? isAppWindowOpen = null)
    {
        rejectReason = null;
        string g = (goal ?? "").ToLowerInvariant();
        if (ReflexRouter.IsGuideOnlyNoClickGoal(g) || ReflexRouter.IsScreenQuestionOnly(goal ?? ""))
            return true;

        string? alias = ReflexRouter.ExtractOpeningAppAlias(goal ?? "");
        if (alias is not null && !g.Contains("close ") && !g.Contains("quit ") && !g.Contains("exit "))
        {
            bool matchedCurrent = (activeHwnd != 0 && OsFastPath.WindowMatchesApp(activeHwnd, alias)) ||
                                  (currentSnap is not null && OsFastPath.WindowMatchesApp(currentSnap.WindowTitle, currentSnap.ProcessName, alias));
            bool appOpen = matchedCurrent || (isAppWindowOpen?.Invoke(alias) ?? OsFastPath.FindWindow(alias) != 0);
            bool verifiedTrace = trace.Any(t => t.Succeeded && t.Action.Action == "app" && (t.Action.Op is "open" or "launch") &&
                                                !t.Observation.Contains("still loading", StringComparison.OrdinalIgnoreCase) &&
                                                !t.Observation.Contains("not relaunch", StringComparison.OrdinalIgnoreCase));
            if (!appOpen && !verifiedTrace)
            {
                rejectReason = $"'{alias}' is not verified open yet. Wait for it to load or open it before calling done.";
                return false;
            }
        }

        bool wantsFileSave = g.Contains("new text file") || g.Contains("save to ") || g.Contains("save it to ") ||
                             g.Contains("save in ") || g.Contains("write to a file") || g.Contains("create a file") ||
                             g.Contains(".txt file") || g.Contains("text file");
        if (wantsFileSave)
        {
            bool wrote = trace.Any(t => t.Succeeded && (
                (t.Action.Action == "os" && t.Action.Op is "write" or "write_file" or "shell" or "powershell" or "run_powershell") ||
                (t.Action.Action == "keys" && string.Equals(t.Action.Keys, "ctrl+s", StringComparison.OrdinalIgnoreCase))));
            if (!wrote)
            {
                rejectReason = "You have not created or saved the requested file yet. Save it via os(op=\"write\") before calling done.";
                return false;
            }
        }

        return true;
    }

    public static bool ContainsHumanCheck(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string s = text.ToLowerInvariant();
        string[] markers =
        [
            "verify you are human",
            "confirm you are human",
            "i'm not a robot",
            "i am not a robot",
            "are you a robot",
            "complete the captcha",
            "complete the security check",
            "please verify you are not a bot",
            "checking your browser before accessing",
            "cf-turnstile",
            "recaptcha challenge",
            "hcaptcha challenge",
        ];
        if (markers.Any(m => s.Contains(m, StringComparison.Ordinal))) return true;
        return s.Contains("just a moment", StringComparison.Ordinal) && s.Contains("cloudflare", StringComparison.Ordinal);
    }

    public static bool IsBrowserAddressBar(SemanticElement? el, SemanticSnapshot snap) =>
        el is not null && CdpBridge.IsBrowserProcess(snap.ProcessName) &&
        (el.Name.Contains("Address and search bar", StringComparison.OrdinalIgnoreCase) ||
         el.Name.Equals("Address bar", StringComparison.OrdinalIgnoreCase));

    public static bool IsBrowserAddressOrSearchBar(SemanticElement? el, SemanticSnapshot snap) =>
        el is not null && (IsBrowserAddressBar(el, snap) ||
            el.Role is "searchbox" ||
            (CdpBridge.IsBrowserProcess(snap.ProcessName) &&
             el.Role is "edit" or "textbox" &&
             (el.Name.Contains("Search Google", StringComparison.OrdinalIgnoreCase) ||
              el.Name.Equals("Search", StringComparison.OrdinalIgnoreCase) ||
              el.Name.Contains("Search the web", StringComparison.OrdinalIgnoreCase))));

    public static bool IsLikelyNonRepeatableControl(ComputerUseAction action, SemanticElement? el)
    {
        if (action.Action != "interact") return false;
        string op = (action.Op ?? "click").ToLowerInvariant();
        if (op is not ("click" or "toggle" or "select" or "fill" or "type")) return false;
        string name = (el?.Name ?? "").Trim();
        if (name.Length is > 0 and <= 2) return false; // keypad digits, +, -, ×, ÷, <, >
        string lower = name.ToLowerInvariant();
        string[] repeatableTokens = ["next", "prev", "previous", "back", "forward", "undo", "redo", "zoom", "line up", "line down", "page up", "page down", "backspace", "step "];
        return !repeatableTokens.Any(tok => lower.Contains(tok, StringComparison.Ordinal));
    }

    public static bool IsGenericSearchButtonClick(ComputerUseAction next, ElementRefTable refs)
    {
        if (next.Action is not ("interact" or "find_act") || next.Op is not ("click" or null)) return false;
        string label = (next.Query ?? next.Target ?? "").Trim();
        if (label.Length == 0 && !string.IsNullOrWhiteSpace(next.Ref))
            label = (refs.Get(next.Ref)?.Name ?? "").Trim();
        return label.Equals("Google Search", StringComparison.OrdinalIgnoreCase) ||
               label.Equals("Search", StringComparison.OrdinalIgnoreCase);
    }

    public static string SanitizeSearchQuery(string raw, SemanticElement? targetEl, string goal)
    {
        string s = raw.Trim();
        if (s.Length == 0) return s;
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            (!s.Contains(' ') && s.Contains('.')))
            return s;

        string[] prefixes =
        [
            "search google for ",
            "search the web for ",
            "search online for ",
            "search for ",
            "look up ",
            "google ",
            "find info on ",
        ];
        foreach (string p in prefixes)
        {
            if (s.StartsWith(p, StringComparison.OrdinalIgnoreCase) && s.Length > p.Length)
            {
                string inner = s[p.Length..].Trim();
                if (inner.Length >= 2 && ((inner[0] == '"' && inner[^1] == '"') || (inner[0] == '\'' && inner[^1] == '\'')))
                    inner = inner[1..^1].Trim();
                if (inner.Length > 0) return inner;
            }
        }
        return s;
    }
}
