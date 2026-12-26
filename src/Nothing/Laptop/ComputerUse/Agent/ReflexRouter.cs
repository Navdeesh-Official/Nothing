using System.Diagnostics;

namespace Nothing.ComputerUse;

/// <summary>
/// Tier 0 (&lt;20 ms, 0 LLM tokens) deterministic reflexes: voice exit, screenshot handoff,
/// batch minimize, 4-quadrant/multi-monitor window tiling, quick hotkeys, and intent classifiers.
/// </summary>
internal sealed class ReflexRouter
{
    private readonly OsFastPath _os;
    private readonly ActionActuator _actuator;
    private readonly SessionMemory? _sessionMemory;

    public ReflexRouter(OsFastPath os, ActionActuator actuator, SessionMemory? sessionMemory = null)
    {
        _os = os;
        _actuator = actuator;
        _sessionMemory = sessionMemory;
    }

    public bool TryRunInstantReflex(
        string goal,
        string goalLower,
        nint activeHwnd,
        out AgentRunResult? result,
        out string? badge)
    {
        result = null;
        badge = "FAST";
        string g = goalLower.Trim().TrimEnd('.', '!', '?');
        string proc = activeHwnd != 0 ? UiaGroundingEngine.GetProcessName(activeHwnd) : "";

        // 1. Voice session exit
        if (IsStopListeningCommand(g))
        {
            badge = "VOICE";
            result = new(true, "Stopped listening.",
                [new(1, new("done", Text: "Stopped listening."), true, "Continuous voice turned off.", false, DateTimeOffset.UtcNow)],
                TargetProcess: proc, Goal: goal, StopContinuousVoice: true);
            return true;
        }

        // 1b. Pure arithmetic ("calculate 17 * 23", "what is 15% of 240") — instant, zero tokens, exact!
        // Skip if user explicitly asked to open Calculator or another app.
        if (!g.Contains("open ") && !g.Contains("launch ") && !g.Contains("calculator") && !g.Contains("app") &&
            SmartHarness.TryEvaluateMath(goal, out string mathOut))
        {
            badge = "CALC";
            string msg = $"Result: {mathOut}";
            result = new(true, msg,
                [new(1, new("os", Op: "calc", Target: goal), true, msg, false, DateTimeOffset.UtcNow)],
                TargetProcess: proc, Goal: goal);
            return true;
        }

        if (TryAnswerClock(g, DateTime.Now, out string clock))
        {
            badge = "CLOCK";
            result = new(true, clock, [new(1, new("done", Text: clock), true, clock, false, DateTimeOffset.UtcNow)],
                TargetProcess: proc, Goal: goal);
            return true;
        }

        // 2. Last screenshot handoff across turns ("open that screenshot in paint/photos")
        if ((g.Contains("that screenshot") || g.Contains("last screenshot") || g.Contains("the screenshot")) &&
            (g.Contains("open") || g.Contains("show") || g.Contains("bring")) &&
            _sessionMemory?.LastCapturePath is { Length: > 0 } capPath && File.Exists(capPath))
        {
            try
            {
                if (g.Contains("paint"))
                    Process.Start(new ProcessStartInfo("mspaint.exe", $"\"{capPath}\"") { UseShellExecute = true });
                else
                    Process.Start(new ProcessStartInfo(capPath) { UseShellExecute = true });
                string msg = $"Opened last screenshot ({Path.GetFileName(capPath)}).";
                result = new(true, msg,
                    [new(1, new("os", Op: "open_file", Target: capPath), true, msg, true, DateTimeOffset.UtcNow)],
                    TargetProcess: proc, Goal: goal);
                return true;
            }
            catch { }
        }

        // 3. Batch minimize ("minimize weather, pixabay, and notes")
        if (g.StartsWith("minimize ", StringComparison.Ordinal) && (g.Contains(',') || g.Contains(" and ")))
        {
            string rest = g[9..].Replace(" and ", ",");
            string[] names = rest.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => s.StartsWith("the ", StringComparison.Ordinal) ? s[4..].Trim() : s)
                .Where(s => s.Length >= 2 && s.Length <= 40)
                .ToArray();
            if (names.Length >= 2)
            {
                ToolExecutionResult minRes = _os.MinimizeMultiple(names);
                if (minRes.Succeeded)
                {
                    result = new(true, minRes.Message,
                        [new(1, new("app", Op: "snap", Target: "minimize"), true, minRes.Message, true, DateTimeOffset.UtcNow)],
                        TargetProcess: proc, Goal: goal);
                    return true;
                }
            }
        }

        // 4. Single-command window tiling/snap (guard length & conjunctions so multi-step goals stay in planner!)
        if (TryMatchSnapPosition(g) is { } snapPos)
        {
            ToolExecutionResult snapRes = _os.SnapWindow(snapPos, null);
            if (snapRes.Succeeded)
            {
                result = new(true, snapRes.Message,
                    [new(1, new("app", Op: "snap", Target: snapPos), true, snapRes.Message, true, DateTimeOffset.UtcNow)],
                    TargetProcess: proc, Goal: goal);
                return true;
            }
        }

        // 5. App-specific command-palette & shortcut registry (Tier 0, <20 ms, 0 tokens)
        if (AppShortcutRegistry.TryMatchDirectShortcut(proc, g, out string? appHotkey, out string? appLabel) &&
            appHotkey is not null && activeHwnd != 0 && ElementRefTable.IsWindowAlive(activeHwnd) &&
            !proc.Equals("Nothing", StringComparison.OrdinalIgnoreCase))
        {
            ActionActuator.FocusOwnerWindow(activeHwnd);
            ActionActuator.WaitForModifiersReleased(80);
            _actuator.SendHotkey(appHotkey);
            string msg = $"Triggered {appLabel} ({appHotkey.ToUpperInvariant()}).";
            result = new(true, msg,
                [new(1, new("keys", Keys: appHotkey), true, msg, true, DateTimeOffset.UtcNow)],
                TargetProcess: proc, Goal: goal);
            return true;
        }

        // 6. Instant single-key reflexes (< 20 ms)
        if (TryMatchQuickHotkey(g) is { } combo &&
            activeHwnd != 0 && ElementRefTable.IsWindowAlive(activeHwnd) &&
            !proc.Equals("Nothing", StringComparison.OrdinalIgnoreCase))
        {
            ActionActuator.FocusOwnerWindow(activeHwnd);
            ActionActuator.WaitForModifiersReleased(80);
            _actuator.SendHotkey(combo);
            string msg = $"Pressed {combo.ToUpperInvariant()}.";
            result = new(true, msg,
                [new(1, new("keys", Keys: combo), true, msg, true, DateTimeOffset.UtcNow)],
                TargetProcess: proc, Goal: goal);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Fast check used by streaming interim STT to pre-trigger safe reflexes (e.g., "stop listening",
    /// window snap, cancel) with minimal post-speech delay. Returns null if the phrase needs full planning.
    /// </summary>
    public static bool IsSafeInterimReflex(string partialTranscript, out string? normalizedAction)
    {
        normalizedAction = null;
        if (string.IsNullOrWhiteSpace(partialTranscript)) return false;
        string g = partialTranscript.Trim().ToLowerInvariant().TrimEnd('.', '!', '?', ',');
        if (IsStopListeningCommand(g) || g is "stop" or "cancel" or "abort")
        {
            normalizedAction = g;
            return true;
        }
        if (TryMatchSnapPosition(g) is { } snap)
        {
            normalizedAction = $"snap:{snap}";
            return true;
        }
        return false;
    }

    public static bool IsStopListeningCommand(string g) =>
        g is "stop listening" or "stop voice" or "end voice session" or "turn off listening" or "turn off voice";

    public static string? TryMatchSnapPosition(string g)
    {
        if (g.Length > 48 || g.Contains(',') || g.Contains(" and ") || g.Contains(" then "))
            return null;
        return g switch
        {
            "minimize" or "minimize this" or "minimize window" or "minimize it" => "minimize",
            "maximize" or "maximize this" or "maximize window" or "maximize it" or "full width" or "make this full width" or "make it full width" => "maximize",
            "restore" or "restore window" or "unmaximize" => "restore",
            "left half" or "snap left" or "snap this left" or "move left" or "move this left" or "put this on the left" => "left",
            "right half" or "snap right" or "snap this right" or "move right" or "move this right" or "put this on the right" => "right",
            "top half" or "snap top" => "top",
            "bottom half" or "snap bottom" => "bottom",
            "top left" or "top-left" or "snap top left" or "move to top left" => "top_left",
            "top right" or "top-right" or "snap top right" or "move to top right" => "top_right",
            "bottom left" or "bottom-left" or "snap bottom left" or "move to bottom left" => "bottom_left",
            "bottom right" or "bottom-right" or "snap bottom right" or "move to bottom right" => "bottom_right",
            "center" or "center this" or "center window" => "center",
            _ => null,
        };
    }

    public static string? TryMatchQuickHotkey(string g) => g switch
    {
        "undo" or "undo that" or "undo it" => "ctrl+z",
        "redo" or "redo that" or "redo it" => "ctrl+y",
        "save" or "save this" or "save it" => "ctrl+s",
        "refresh" or "reload" or "reload page" or "refresh page" => "f5",
        "play" or "pause" or "play now" or "pause video" or "resume video" or "play pause" => "space",
        "go back" or "back" => "alt+left",
        "go forward" or "forward" => "alt+right",
        _ => null,
    };

    public static string DisplayAppName(string alias) => (alias ?? "").Trim().ToLowerInvariant() switch
    {
        "whatsapp" or "whatsapp desktop" => "WhatsApp",
        "vscode" or "vs code" or "visual studio code" => "VS Code",
        "google chrome" => "Google Chrome",
        "microsoft edge" or "msedge" => "Microsoft Edge",
        "cmd" => "Command Prompt",
        "powershell" => "PowerShell",
        "taskmgr" or "task manager" => "Task Manager",
        "file explorer" or "files" or "explorer" => "File Explorer",
        var other when other.Length > 0 => char.ToUpperInvariant(other[0]) + other[1..],
        _ => "App",
    };

    public static string NormalizeAppKey(string raw)
    {
        string s = (raw ?? "").Trim().ToLowerInvariant();
        foreach (string prefix in new[] { "the ", "windows ", "microsoft ", "ms " })
            if (s.StartsWith(prefix, StringComparison.Ordinal) && s.Length > prefix.Length)
                s = s[prefix.Length..].TrimStart();
        foreach (string suffix in new[] { " desktop", " app" })
            if (s.EndsWith(suffix, StringComparison.Ordinal) && s.Length > suffix.Length)
                s = s[..^suffix.Length].TrimEnd();
        return s;
    }

    public static bool IsPureAppOpenGoal(string goal, out string? appName)
    {
        appName = ExtractOpeningAppAlias(goal);
        if (appName is null) return false;
        string g = goal.Trim().ToLowerInvariant().TrimEnd('.', '!', '?');
        foreach (string p in new[] { "open ", "launch ", "start " })
        {
            if (g.StartsWith(p, StringComparison.Ordinal))
            {
                g = g[p.Length..].TrimStart();
                break;
            }
        }
        bool stripped;
        do
        {
            stripped = false;
            foreach (string q in new[] { "the ", "windows ", "microsoft ", "ms " })
            {
                if (g.StartsWith(q, StringComparison.Ordinal) && g.Length > q.Length)
                {
                    g = g[q.Length..].TrimStart();
                    stripped = true;
                }
            }
        } while (stripped);

        if (!g.StartsWith(appName, StringComparison.Ordinal)) return false;
        string tail = g[appName.Length..].Trim().TrimStart(',', ';', '-').Trim();
        if (tail.Length == 0) return true;
        string[] harmless = ["app", "application", "desktop", "window", "please", "for me", "now", "right now"];
        bool tailChanged;
        do
        {
            tailChanged = false;
            foreach (string h in harmless)
            {
                if (tail.Equals(h, StringComparison.Ordinal)) return true;
                if (tail.StartsWith(h + " ", StringComparison.Ordinal))
                {
                    tail = tail[(h.Length + 1)..].Trim();
                    tailChanged = true;
                }
            }
        } while (tailChanged);
        return tail.Length == 0;
    }

    public static string? ExtractOpeningAppAlias(string goal)
    {
        string g = goal.Trim();
        string[] prefixes = ["open ", "launch ", "start "];
        string? rest = null;
        foreach (string p in prefixes)
        {
            if (g.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            {
                rest = g[p.Length..].TrimStart();
                break;
            }
        }
        if (string.IsNullOrWhiteSpace(rest)) return null;
        string[] qualifiers = ["the ", "windows ", "microsoft ", "ms "];
        bool stripped;
        do
        {
            stripped = false;
            foreach (string q in qualifiers)
            {
                if (rest.StartsWith(q, StringComparison.OrdinalIgnoreCase) && rest.Length > q.Length)
                {
                    rest = rest[q.Length..].TrimStart();
                    stripped = true;
                }
            }
        } while (stripped);
        string[] words = rest.Split([' ', ',', '.', ';', ':'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 2)
        {
            string two = (words[0] + " " + words[1]).ToLowerInvariant();
            if (OsFastPath.IsKnownLaunchableAlias(two)) return two;
        }
        if (words.Length >= 1)
        {
            string one = words[0].ToLowerInvariant();
            if (OsFastPath.IsKnownLaunchableAlias(one)) return one;
        }
        return null;
    }

    public static bool TryExtractOnScreenLabelRequest(string prompt, out string? labelText)
    {
        labelText = null;
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        string p = prompt.ToLowerInvariant();
        bool explicitLabel =
            p.Contains("on-screen label", StringComparison.Ordinal) ||
            p.Contains("on screen label", StringComparison.Ordinal) ||
            p.Contains("label on screen", StringComparison.Ordinal) ||
            p.Contains("label over ", StringComparison.Ordinal) ||
            p.Contains("greeting label", StringComparison.Ordinal) ||
            (p.Contains("label", StringComparison.Ordinal) && p.Contains("says \"", StringComparison.Ordinal));
        if (!explicitLabel) return false;

        int q1 = prompt.IndexOf('"');
        int q2 = q1 >= 0 ? prompt.IndexOf('"', q1 + 1) : -1;
        if (q1 >= 0 && q2 > q1 + 1)
            labelText = prompt[(q1 + 1)..q2].Trim();
        return true;
    }

    public static bool TryParseExplicitChecklist(string goal, out string title, out string[] items)
    {
        title = "Checklist";
        items = [];
        int idx = goal.IndexOf("checklist", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return false;
        int colon = goal.IndexOf(':', idx);
        if (colon < 0 || colon + 1 >= goal.Length) return false;
        string listPart = goal[(colon + 1)..].Trim().TrimEnd('.');
        string[] parts = listPart.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => s.Length >= 2 && s.Length <= 64).ToArray();
        if (parts.Length < 2) return false;
        items = parts;
        title = "Steps";
        return true;
    }

    public static bool IsQuickMicCheckGoal(string goalLower)
    {
        string g = goalLower.Trim().TrimEnd('?', '.', '!');
        return g is "can you hear me" or "do you hear me" or "are you there" or "are you listening" or "hey nothing" or "hello nothing" or "hello";
    }

    public static bool IsWebcamGoal(string goalLower)
    {
        if (string.IsNullOrWhiteSpace(goalLower)) return false;
        string g = goalLower.Trim().TrimEnd('?', '.', '!');
        string[] markers =
        [
            "can you see me", "do you see me", "look at me", "take a look at me",
            "what am i holding", "what's in my hand", "whats in my hand",
            "what am i wearing", "how do i look",
            "check my camera", "check the camera", "check my webcam", "check the webcam",
            "use my webcam", "use the webcam", "use my camera", "use the camera",
            "via webcam", "through my webcam", "on my webcam", "on camera", "from my camera",
        ];
        return g == "see me" || markers.Any(m => g.Contains(m, StringComparison.Ordinal));
    }

    public static bool NeedsUnifiedPlanner(string goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return false;
        string goalLower = goal.ToLowerInvariant();
        string[] keywords =
        [
            "guide", "walk me", "walkthrough", "show me how", "how do i", "teach me",
            "label", "callout", "checklist", "on screen", "on the screen",
            "on-screen", "highlight", "annotate", "point at",
            "circle ", "arrow", "summarize", "explain", "what is on", "what's on",
            " and ", " then ", " also ",
        ];
        return keywords.Any(k => goalLower.Contains(k, StringComparison.Ordinal));
    }

    public static bool LooksCompoundMultitask(string goal)
    {
        string stripped = (goal ?? "").ToLowerInvariant();
        int q1 = stripped.IndexOf('"');
        int q2 = q1 >= 0 ? stripped.IndexOf('"', q1 + 1) : -1;
        if (q1 >= 0 && q2 > q1) stripped = stripped.Remove(q1, q2 - q1 + 1);
        string[] actionVerbs =
        [
            "open ", "launch ", "calculate", "search ", "browse", "navigate", "go to ",
            "click ", "fill ", "type into", "save ", "create a file", "write a file",
            "minimize", "maximize", "close ", "guide me", "walk me", "highlight ", "callout",
        ];
        bool hasExtraAction = actionVerbs.Any(v => stripped.Contains(v, StringComparison.Ordinal));
        return hasExtraAction && (stripped.Contains(" and ") || stripped.Contains(" then ") || stripped.Contains(" also ") || stripped.Contains(","));
    }

    public static bool IsScreenQuestionOnly(string goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return false;
        string g = goal.Trim().ToLowerInvariant();
        string[] actVerbs =
        [
            "open ", "launch ", "start ", "click ", "press ", "type ", "fill ", "enter ",
            "write ", "create ", "save ", "search ", "find ", "navigate", "go to ", "close ",
            "minimize", "maximize", "snap ", "drag ", "scroll ", "toggle ", "turn on", "turn off",
            "guide ", "walk me", "highlight", "circle ", "point at", "annotate", "draw ", "calculate",
        ];
        if (actVerbs.Any(v => g.Contains(v, StringComparison.Ordinal))) return false;
        string[] qSignals = ["?", "what ", "what's", "whats ", "who ", "where ", "when ", "why ", "how ", "summarize", "explain", "describe", "tell me about", "list ", "count "];
        return qSignals.Any(q => g.Contains(q, StringComparison.Ordinal));
    }

    public static bool TryAnswerClock(string question, DateTime now, out string answer)
    {
        answer = question.Trim().TrimEnd('?', '.', '!').ToLowerInvariant().Replace("what's", "what is") switch
        {
            "what time is it" or "what time is it now" or "what is the time" or "what is the time now" or "what is the current time" =>
                $"It's {now:t}.",
            "what day is it" or "what day is it today" or "what day is today" or "what is the date" or "what is today's date" or
                "what is the date today" or "what date is it" => $"It's {now:D}.",
            _ => "",
        };
        return answer.Length > 0;
    }

    /// <summary>A question a small local model should answer in words, since it copies the prompt's examples when asked for actions.</summary>
    public static bool IsPlainQuestion(string goal, bool vision)
    {
        if (!IsScreenQuestionOnly(goal) || LooksCompoundMultitask(goal)) return false;
        string g = goal.Trim().ToLowerInvariant();
        string[] openers = ["what ", "what's ", "whats ", "who ", "who's ", "where ", "when ", "why ", "which ", "how ", "is ", "are ", "summarize ", "explain ", "describe ", "tell me about "];
        string[] actions = ["how do i", "how can i", "show me", "teach me", "label", "callout", "checklist", "timer", "countdown", "webcam", "camera", "qr", "chess", "best move"];
        string[] visual = ["image", "picture", "photo", "color", "colour", "look like", "chart", "graph", "video", "drawing"];
        return openers.Any(o => g.StartsWith(o, StringComparison.Ordinal)) && !actions.Any(a => g.Contains(a, StringComparison.Ordinal)) &&
            !(vision && visual.Any(v => g.Contains(v, StringComparison.Ordinal)));
    }

    public static bool IsGuideOnlyNoClickGoal(string goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return false;
        string g = goal.ToLowerInvariant();
        if (g.Contains("do it for me") || g.Contains("skip guiding") || g.Contains("click it for me") || g.Contains("act for me"))
            return false;
        return g.Contains("without clicking") || g.Contains("don't click") || g.Contains("do not click") ||
               g.Contains("don't act") || g.Contains("do not act") || g.Contains("just guide me") ||
               g.Contains("only guide") || g.Contains("without touching") || g.Contains("don't touch");
    }

    public static bool IsMutatingControlAction(ComputerUseAction action) => action.Action switch
    {
        "interact" or "find_act" or "keys" or "scroll" or "click" or "right_click" or "double_click" or "type" or "hotkey" => true,
        "app" => action.Op is not "list",
        "web" => action.Op is not ("extract" or "extract_text" or "forms"),
        "os" or "run_os_tool" => (action.Op ?? action.OsTool) is "shell" or "powershell" or "run_powershell" or "write" or "write_file" or "open_file",
        _ => false,
    };

    public static bool IsReadOnlyGoal(string goal)
    {
        string g = goal.ToLowerInvariant();
        if (g.Contains("do not type") || g.Contains("don't type") || g.Contains("do not send") ||
            g.Contains("don't send") || g.Contains("without typing") || g.Contains("without sending") ||
            g.Contains("read-only") || g.Contains("read only") || g.Contains("never type") || g.Contains("never send"))
            return true;
        string[] writeIntents = ["send ", "reply", "type ", "write ", "message her", "message him", "text ", "dm ", "post ", "respond", "ask her", "ask him", "tell her", "tell him", "say "];
        return !writeIntents.Any(w => g.Contains(w, StringComparison.Ordinal));
    }

    public static bool IsFormGoal(string goal, string windowTitle)
    {
        string g = goal.ToLowerInvariant();
        return g.Contains("form") || g.Contains("register") || g.Contains("sign up") || g.Contains("apply") ||
               g.Contains("survey") || g.Contains("fill") || windowTitle.Contains("form", StringComparison.OrdinalIgnoreCase);
    }
}
