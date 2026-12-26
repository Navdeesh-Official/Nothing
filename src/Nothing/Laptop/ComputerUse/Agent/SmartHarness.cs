using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Nothing.ComputerUse;

/// <summary>
/// 95%-app / 5%-model empowerment layer:
/// auto-repairs sloppy element IDs/zones/ops from small models, resolves common web/Workspace
/// destinations in 1 hop, parses natural waits and safe math expressions, emits ultra-compact
/// quick hints (FOCUS / INPUTS / PRIMARY) into the user message, and decides when to attach
/// a Set-of-Mark screenshot for vision-capable cloud and local models.
/// </summary>
internal static partial class SmartHarness
{
    private static readonly Dictionary<string, string> SmartWebAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["google slides"] = "https://slides.google.com/create",
        ["slides"] = "https://slides.google.com/create",
        ["new presentation"] = "https://slides.google.com/create",
        ["blank presentation"] = "https://slides.google.com/create",
        ["google docs"] = "https://docs.google.com/create",
        ["docs"] = "https://docs.google.com/create",
        ["new doc"] = "https://docs.google.com/create",
        ["new document"] = "https://docs.google.com/create",
        ["google sheets"] = "https://sheets.google.com/create",
        ["sheets"] = "https://sheets.google.com/create",
        ["new spreadsheet"] = "https://sheets.google.com/create",
        ["google forms"] = "https://docs.google.com/forms",
        ["google drive"] = "https://drive.google.com",
        ["drive"] = "https://drive.google.com",
        ["gmail"] = "https://mail.google.com",
        ["google mail"] = "https://mail.google.com",
        ["youtube"] = "https://www.youtube.com",
        ["google calendar"] = "https://calendar.google.com",
        ["calendar"] = "https://calendar.google.com",
        ["github"] = "https://github.com",
        ["chatgpt"] = "https://chatgpt.com",
        ["wikipedia"] = "https://en.wikipedia.org",
        ["excalidraw"] = "https://excalidraw.com",
        ["excali draw"] = "https://excalidraw.com",
        ["xcali draw"] = "https://excalidraw.com",
        ["xcalidraw"] = "https://excalidraw.com",
        ["drawio"] = "https://app.diagrams.net",
        ["draw.io"] = "https://app.diagrams.net",
        ["diagrams.net"] = "https://app.diagrams.net",
        ["figma"] = "https://www.figma.com",
        ["canva"] = "https://www.canva.com",
        ["notion"] = "https://www.notion.so",
        ["miro"] = "https://miro.com",
        ["2048"] = "https://play2048.co",
        ["linkedin"] = "https://www.linkedin.com",
        ["reddit"] = "https://www.reddit.com",
        ["instagram"] = "https://www.instagram.com",
        ["netflix"] = "https://www.netflix.com",
        ["amazon"] = "https://www.amazon.com",
        ["twitter"] = "https://x.com",
        ["x"] = "https://x.com",
        ["discord"] = "https://discord.com/app",
        ["slack"] = "https://app.slack.com",
        ["spotify"] = "https://open.spotify.com",
        ["stackoverflow"] = "https://stackoverflow.com",
        ["chess.com"] = "https://www.chess.com",
        ["lichess"] = "https://lichess.org",
    };

    private static readonly HashSet<string> WindowChromeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "minimize", "minimise", "maximize", "maximise", "restore", "restore down", "close",
        "system", "caption", "scroll bar", "thumb", "line up", "line down", "page up", "page down",
    };

    public static bool IsWindowChromeControl(SemanticElement el)
    {
        if (el.Role is not ("button" or "menuitem" or "thumb" or "scrollbar")) return false;
        string name = (el.Name ?? "").Trim();
        if (name.Length == 0) return true;
        return WindowChromeNames.Contains(name);
    }

    public static bool IsEditableRole(string role) =>
        role.ToLowerInvariant() is "edit" or "textbox" or "searchbox" or "combobox" or "document";

    /// <summary>
    /// Auto-repairs common small-model op/role mismatches (e.g. "fill" on a combobox -> "select",
    /// "click" with text on an input box -> "fill", "select" on a checkbox/switch -> "toggle").
    /// </summary>
    public static string NormalizeInteractOpForRole(string op, string? role, string? text)
    {
        if (string.IsNullOrWhiteSpace(role)) return op;
        string r = role.Trim().ToLowerInvariant();
        string o = op.Trim().ToLowerInvariant();
        bool hasText = !string.IsNullOrWhiteSpace(text);
        if (r is "combobox" or "listbox" or "dropdown" && o is "fill" or "type" && hasText)
            return "select";
        if (r is "edit" or "textbox" or "searchbox" or "document" && o == "click" && hasText)
            return "fill";
        if (r is "checkbox" or "switch" or "toggle" && o == "select")
            return "toggle";
        return o;
    }

    /// <summary>
    /// Cleans small-model ref typos ("[54]", "e12", "id:3") and falls back cleanly to fuzzy
    /// matching when a model puts a label name like "Save" or "Bluetooth" into the id field.
    /// </summary>
    public static SemanticElement? ResolveElementSmart(
        ElementRefTable refs,
        UiaGroundingEngine uia,
        string? rawRef,
        string? query,
        string? zone,
        string? op = null)
    {
        bool preferEditable = op is "fill" or "type" or "select";
        if (!string.IsNullOrWhiteSpace(rawRef))
        {
            string cleaned = CleanRefToken(rawRef);
            if (refs.Get(cleaned) is { } direct)
                return direct;
            if (cleaned.Length > 1 && (cleaned[0] is 'e' or 'E') && int.TryParse(cleaned[1..], out _) &&
                refs.Get(cleaned[1..]) is { } stripped)
                return stripped;

            // Model put a control name inside "id" (e.g. id="Bluetooth") — auto-repair via fuzzy match!
            SemanticElement? byName = FindBestTyped(uia, refs, cleaned, zone, preferEditable)
                ?? FindBestTyped(uia, refs, cleaned, null, preferEditable);
            if (byName is not null) return byName;
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            return FindBestTyped(uia, refs, query, zone, preferEditable)
                ?? FindBestTyped(uia, refs, query, null, preferEditable);
        }
        return null;
    }

    public static SemanticElement? FindBestTyped(
        UiaGroundingEngine uia,
        ElementRefTable refs,
        string query,
        string? zone,
        bool preferEditable,
        IEnumerable<SemanticElement>? extras = null)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        string q = query.Trim();
        string? z = UiaGroundingEngine.NormalizeZone(zone);
        IEnumerable<SemanticElement> pool = extras is null ? refs.All() : refs.All().Concat(extras);

        SemanticElement? best = null;
        double bestScore = 0;
        foreach (SemanticElement el in pool)
        {
            if (el.Bounds.IsEmpty) continue;
            if (z is not null && !string.Equals(el.Zone, z, StringComparison.OrdinalIgnoreCase)) continue;
            double s = UiaGroundingEngine.FuzzyScore(q, el.Name, el.AutomationId, el.Value, el.Role);
            if (s <= 0) continue;
            if (el.IsInteractive) s += 0.10;
            if (el.Source == ElementSource.Uia) s += 0.04;
            if (el.Source == ElementSource.Cdp) s += 0.05;
            if (preferEditable)
                s += IsEditableRole(el.Role) ? 0.28 : -0.25;
            else if (el.Role is "button" or "link" or "hyperlink" or "tabitem" or "tab" or "menuitem" or "switch" or "checkbox")
                s += 0.06;
            if (IsWindowChromeControl(el)) s -= 0.20;
            if (s > bestScore)
            {
                bestScore = s;
                best = el;
            }
        }
        if (bestScore >= 0.48) return best;
        return uia.FindBestElement(q, zone, extras);
    }

    public static string CleanRefToken(string raw)
    {
        string s = raw.Trim();
        if (s.StartsWith('[') && s.EndsWith(']') && s.Length > 2)
            s = s[1..^1].Trim();
        if (s.StartsWith("id:", StringComparison.OrdinalIgnoreCase) || s.StartsWith("ref:", StringComparison.OrdinalIgnoreCase))
            s = s[(s.IndexOf(':') + 1)..].Trim();
        return s.Trim('"', '\'');
    }

    /// <summary>
    /// Converts shorthand names ("google slides", "youtube", "example.com") or search terms into valid URLs.
    /// </summary>
    public static string ResolveSmartUrl(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.Length == 0) return "";
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return trimmed;

        if (SmartWebAliases.TryGetValue(trimmed, out string? alias))
            return alias;

        string low = trimmed.ToLowerInvariant();
        if (low.Contains("google slide") || low.Contains("blank presentation") || low.Contains("new slide"))
            return "https://slides.google.com/create";
        if (low.Contains("google doc") || low.Contains("new doc"))
            return "https://docs.google.com/create";
        if (low.Contains("google sheet") || low.Contains("new sheet"))
            return "https://sheets.google.com/create";
        if (low.Contains("excalidraw") || low.Contains("excali draw") || low.Contains("xcali draw") || low.Contains("xcalidraw"))
            return "https://excalidraw.com";

        if (!trimmed.Contains(' ') && trimmed.Contains('.') && trimmed.Length >= 4)
            return "https://" + trimmed;

        return "https://www.google.com/search?q=" + Uri.EscapeDataString(trimmed);
    }

    /// <summary>
    /// Parses wait durations like "2s", "1.5s", "500ms", "1200" cleanly (clamped 100..5000 ms).
    /// </summary>
    public static int ParseWaitMs(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 800;
        string s = raw.Trim().ToLowerInvariant();
        if (s.EndsWith("ms", StringComparison.Ordinal) &&
            double.TryParse(s[..^2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double msVal))
            return Math.Clamp((int)Math.Round(msVal), 100, 5000);
        if (s.EndsWith('s') &&
            double.TryParse(s[..^1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double secVal))
            return Math.Clamp((int)Math.Round(secVal * 1000), 100, 5000);
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double plain))
            return Math.Clamp((int)Math.Round(plain <= 10 ? plain * 1000 : plain), 100, 5000);
        return 800;
    }

    /// <summary>
    /// Safe deterministic math evaluator (zero code execution, &lt;0.5 ms).
    /// Handles "17 * 23", "17 multiplied by 23", "(4 + 5) * 12", "15% of 240".
    /// </summary>
    public static bool TryEvaluateMath(string? raw, out string formattedResult)
    {
        formattedResult = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string expr = raw.Trim().ToLowerInvariant();
        expr = Regex.Replace(expr, @"^(?:what\s+is|calculate|compute|eval|solve)\s+", "");
        expr = expr.TrimEnd('?', '.', ' ');

        var pct = PercentOfRegex().Match(expr);
        if (pct.Success &&
            double.TryParse(pct.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double p) &&
            double.TryParse(pct.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double baseVal))
        {
            double val = (p / 100.0) * baseVal;
            formattedResult = val.ToString("0.######", CultureInfo.InvariantCulture);
            return true;
        }

        expr = expr
            .Replace("multiplied by", "*")
            .Replace("times", "*")
            .Replace("divided by", "/")
            .Replace("over", "/")
            .Replace("plus", "+")
            .Replace("minus", "-")
            .Replace("×", "*")
            .Replace("÷", "/")
            .Replace("x", "*");

        if (!SafeMathRegex().IsMatch(expr) || !expr.Any(c => c is '+' or '-' or '*' or '/' or '%'))
            return false;

        try
        {
            object? computed = new DataTable().Compute(expr, "");
            if (computed is null or DBNull) return false;
            double d = Convert.ToDouble(computed, CultureInfo.InvariantCulture);
            if (double.IsNaN(d) || double.IsInfinity(d)) return false;
            formattedResult = d.ToString("0.######", CultureInfo.InvariantCulture);
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Builds a tiny single-line cheat-sheet (focused element + top editable inputs + primary actions)
    /// appended to the user-turn context so small models hit the exact right [id] on Turn 1.
    /// </summary>
    public static string BuildQuickHints(SemanticElement[] elements)
    {
        var parts = new List<string>(3);
        SemanticElement? focused = elements.FirstOrDefault(e => e.IsFocused && !e.IsRedacted);
        if (focused is not null)
        {
            string val = !string.IsNullOrWhiteSpace(focused.Value) ? $"=\"{Trim(focused.Value, 24)}\"" : "";
            parts.Add($"focused=[{focused.RefId}] {focused.ShortRoleLabel()} \"{Trim(focused.Name, 24)}\"{val}");
        }

        string[] inputs = elements
            .Where(e => IsEditableRole(e.Role) && !e.IsRedacted && !e.Bounds.IsEmpty && e.IsEnabled)
            .Take(3)
            .Select(e => $"[{e.RefId}] \"{(string.IsNullOrWhiteSpace(e.Name) ? e.ShortRoleLabel() : Trim(e.Name, 22))}\"")
            .ToArray();
        if (inputs.Length > 0)
            parts.Add("inputs: " + string.Join(", ", inputs));

        string[] buttons = elements
            .Where(e => e.Role is "button" or "splitbutton" or "switch" or "checkbox" &&
                        !IsWindowChromeControl(e) && !string.IsNullOrWhiteSpace(e.Name) && e.IsEnabled)
            .Take(4)
            .Select(e => $"[{e.RefId}] \"{Trim(e.Name, 20)}\"")
            .ToArray();
        if (buttons.Length > 0)
            parts.Add("actions: " + string.Join(", ", buttons));

        return parts.Count == 0 ? "" : "QUICK: " + string.Join(" | ", parts);
    }

    public static bool IsChessGoal(string? goal, string? windowTitle = null, string? cdpUrl = null)
    {
        string blob = $"{goal} {windowTitle} {cdpUrl}".ToLowerInvariant();
        string[] cues = ["chess", "lichess", "checkmate", "chess.com", "chessboard", "en passant", "castling", "play as white", "play as black"];
        return cues.Any(c => blob.Contains(c, StringComparison.Ordinal));
    }

    public static bool IsBoardGameGoal(string? goal, string? windowTitle = null, string? cdpUrl = null)
    {
        if (IsChessGoal(goal, windowTitle, cdpUrl)) return true;
        string blob = $"{goal} {windowTitle} {cdpUrl}".ToLowerInvariant();
        string[] cues = ["checkers", "othello", "reversi", "connect 4", "connect four", "tic tac toe", "tic-tac-toe", "sudoku", "minesweeper", "ludo", "backgammon", "go game"];
        return cues.Any(c => blob.Contains(c, StringComparison.Ordinal));
    }

    public static bool IsDirectionalKeyboardGame(string? goal, string? windowTitle = null, string? cdpUrl = null)
    {
        if (IsBoardGameGoal(goal, windowTitle, cdpUrl)) return false;
        string blob = $"{goal} {windowTitle} {cdpUrl}".ToLowerInvariant();
        string[] cues = ["2048", "tetris", "snake", "flappy", "pac-man", "pacman", "dino", "subway", "runner", "arcade"];
        return cues.Any(c => blob.Contains(c, StringComparison.Ordinal));
    }

    public static bool IsVisualTaskGoal(string? goal, string? windowTitle = null, string? cdpUrl = null)
    {
        if (IsBoardGameGoal(goal, windowTitle, cdpUrl)) return true;
        string g = $"{goal} {windowTitle}".ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(g)) return false;
        string[] cues =
        [
            "2048", "tetris", "snake", "chess", "sudoku", "minesweeper", "wordle",
            "puzzle", "game", "play ", "high score", "best score", "score",
            "excalidraw", "xcali draw", "draw", "sketch", "canvas", "whiteboard",
            "diagram", "flowchart", "figma", "canva", "miro", "paint", "draw.io", "diagrams",
            "photoshop", "illustrator", "premiere", "resolve", "capcut", "video", "timeline",
            "photo booth", "camera", "blender", "maps", "excel", "chart",
        ];
        return cues.Any(c => g.Contains(c, StringComparison.Ordinal));
    }

    /// <summary>
    /// Decides when to attach a labeled Set-of-Mark screenshot to a planning turn.
    /// Vision-capable remote models receive it on turn 1, window switches, sparse screens,
    /// visual/game tasks (every turn so boards like chess, 2048, or Excalidraw are always visible!), and retries;
    /// local vision models (e.g. Mage-VL-Cowork) receive it automatically on sparse/visual screens or after any miss.
    /// </summary>
    public static bool ShouldAttachVisionImage(
        ModelSlot model,
        SemanticSnapshot snap,
        int turn,
        bool windowChanged,
        int consecutiveNoChange,
        bool lastStepFailed,
        string? goal = null)
    {
        if (!model.Vision) return false;
        if (IsVisualTaskGoal(goal, snap.WindowTitle, snap.CdpUrl)) return true;
        int interactiveCount = snap.Elements.Count(e => e.IsInteractive && !e.Bounds.IsEmpty && !IsWindowChromeControl(e));
        if (model.IsRemote)
            return turn == 1 || windowChanged || snap.IsSparseTree || snap.OcrTriggered || interactiveCount < 10 || consecutiveNoChange >= 1 || lastStepFailed;
        return snap.IsSparseTree || snap.OcrTriggered || consecutiveNoChange >= 1 || lastStepFailed;
    }

    /// <summary>
    /// Extracts readable active-window title + focused element snippet after an action so small models
    /// immediately know whether focus moved to the expected control.
    /// </summary>
    public static string BuildFocusedElementNote(ElementRefTable refs, nint activeHwnd)
    {
        SemanticElement? focused = refs.All().FirstOrDefault(e => e.Hwnd == activeHwnd && e.IsFocused && !e.IsRedacted);
        if (focused is null) return "";
        string label = string.IsNullOrWhiteSpace(focused.Name) ? focused.ShortRoleLabel() : $"\"{Trim(focused.Name, 28)}\"";
        string val = !string.IsNullOrWhiteSpace(focused.Value) ? $" = \"{Trim(focused.Value, 26)}\"" : "";
        return $"Focus now: [{focused.RefId}] {focused.ShortRoleLabel()} {label}{val}";
    }

    /// <summary>
    /// Extracts a presentation/document topic from goals like
    /// "Open google slides and create a blank presentation on data science."
    /// </summary>
    public static bool TryExtractWorkspaceCreateGoal(string goal, out string url, out string serviceName, out string? title)
    {
        url = "";
        serviceName = "";
        title = null;
        if (string.IsNullOrWhiteSpace(goal)) return false;
        string g = goal.Trim();
        var match = WorkspaceCreateRegex().Match(g);
        if (!match.Success) return false;

        string svc = match.Groups["svc"].Value.ToLowerInvariant();
        if (svc.Contains("slide") || svc.Contains("presentation"))
        {
            url = "https://slides.google.com/create";
            serviceName = "Google Slides";
        }
        else if (svc.Contains("sheet") || svc.Contains("spreadsheet"))
        {
            url = "https://sheets.google.com/create";
            serviceName = "Google Sheets";
        }
        else if (svc.Contains("doc"))
        {
            url = "https://docs.google.com/create";
            serviceName = "Google Docs";
        }
        else return false;

        string rawTopic = match.Groups["topic"].Value.Trim().Trim('.', '!', '"', '\'');
        if (rawTopic.Length >= 2 && rawTopic.Length <= 80)
            title = CultureInfo.CurrentCulture.TextInfo.ToTitleCase(rawTopic);
        return true;
    }

    public static bool IsOverlayOnlyGoal(string? goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return false;
        string g = goal.ToLowerInvariant();
        bool mentionsOverlay = g.Contains("timer") || g.Contains("countdown") || g.Contains("stopwatch") ||
                               g.Contains("scoreboard") || g.Contains("checklist") || g.Contains("sticky note") ||
                               g.Contains("floating clock") || g.Contains("live clock") || g.Contains("focus clock") ||
                               g.Contains("overlay widget") || g.Contains("widget");
        if (!mentionsOverlay) return false;
        string[] externalAppMarkers =
        [
            "notepad", "word", "excel", "powerpoint", "chrome", "edge", "firefox", "browser",
            "form", "webpage", "website", "submit", "table", "file", "folder", "explorer",
            "settings", "click ", "open ", "type in", "write in", "download", "upload", "email",
        ];
        return !externalAppMarkers.Any(m => g.Contains(m, StringComparison.Ordinal));
    }

    public static int? ParseDurationSeconds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        Match m = DurationTextRegex().Match(text);
        if (!m.Success || !double.TryParse(m.Groups["num"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) || val <= 0)
            return null;
        string unit = m.Groups["unit"].Value.ToLowerInvariant();
        double seconds = unit.StartsWith("h", StringComparison.Ordinal) ? val * 3600
            : unit.StartsWith("m", StringComparison.Ordinal) ? val * 60
            : val;
        return Math.Clamp((int)Math.Round(seconds), 1, 86400);
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    [GeneratedRegex(@"(?<num>\d+(?:\.\d+)?)\s*(?<unit>h(?:our|r)?s?|m(?:in(?:ute)?s?)?|s(?:ec(?:ond)?s?)?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DurationTextRegex();

    [GeneratedRegex(@"^(\d+(?:\.\d+)?)\s*%\s*of\s*(\d+(?:\.\d+)?)$", RegexOptions.IgnoreCase)]
    private static partial Regex PercentOfRegex();

    [GeneratedRegex(@"^[0-9\+\-\*/\(\)\.\s%]+$")]
    private static partial Regex SafeMathRegex();

    [GeneratedRegex(@"(?:google\s+)?(?<svc>slides?|presentations?|docs?|documents?|sheets?|spreadsheets?).*?(?:blank\s+(?:presentation|document|doc|sheet|spreadsheet)\s+)?(?:on|about|titled|called|named)\s+(?<topic>[^.,;\r\n]{2,80})", RegexOptions.IgnoreCase)]
    private static partial Regex WorkspaceCreateRegex();
}
