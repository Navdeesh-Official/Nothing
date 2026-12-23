using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Nothing.ComputerUse;

internal sealed record SpeculativeStepIntent(
    string Kind,          // "app" | "url"
    string Target,        // e.g. "chrome" | "https://www.youtube.com"
    string NormalizedKey, // e.g. "app:chrome" | "url:youtube"
    string Label,         // e.g. "Opening Chrome" | "Opening YouTube"
    string DisplayTarget, // e.g. "Chrome" | "YouTube"
    bool HasClauseBoundary);

internal sealed record SpeculativeExecutionResult(
    SpeculativeStepIntent Intent,
    bool Succeeded,
    string Message,
    nint Hwnd,
    SemanticSnapshot? PrewarmedSnapshot,
    double ElapsedMs)
{
    public string ToAgentContext() =>
        $"SPECULATIVE STEP ALREADY EXECUTED (while user was still speaking, {ElapsedMs:0} ms): " +
        $"{Intent.Label} -> {Message}. " +
        "Do NOT repeat opening/launching this app or site — continue directly with the remaining part of GOAL.";
}

/// <summary>
/// Pure, strictly safety-gated detector for idempotent first steps that can safely execute
/// while the user is still speaking (Skydive-style real-time speculative execution).
/// </summary>
internal static partial class SpeculativeStepPlanner
{
    private static readonly (string Phrase, string Canonical, string Display)[] SafeApps =
    [
        ("visual studio code", "vscode", "VS Code"),
        ("vs code", "vscode", "VS Code"),
        ("file explorer", "explorer", "File Explorer"),
        ("windows terminal", "windowsterminal", "Terminal"),
        ("microsoft edge", "msedge", "Edge"),
        ("google chrome", "chrome", "Chrome"),
        ("task manager", "taskmgr", "Task Manager"),
        ("snipping tool", "snippingtool", "Snipping Tool"),
        ("whatsapp", "whatsapp", "WhatsApp"),
        ("telegram", "telegram", "Telegram"),
        ("powerpoint", "powerpnt", "PowerPoint"),
        ("calculator", "calc", "Calculator"),
        ("notepad", "notepad", "Notepad"),
        ("chrome", "chrome", "Chrome"),
        ("msedge", "msedge", "Edge"),
        ("edge", "msedge", "Edge"),
        ("firefox", "firefox", "Firefox"),
        ("brave", "brave", "Brave"),
        ("vscode", "vscode", "VS Code"),
        ("explorer", "explorer", "File Explorer"),
        ("terminal", "windowsterminal", "Terminal"),
        ("spotify", "spotify", "Spotify"),
        ("discord", "discord", "Discord"),
        ("slack", "slack", "Slack"),
        ("obsidian", "obsidian", "Obsidian"),
        ("notion", "notion", "Notion"),
        ("outlook", "outlook", "Outlook"),
        ("teams", "teams", "Teams"),
        ("excel", "excel", "Excel"),
        ("word", "winword", "Word"),
        ("microsoft paint", "mspaint", "Paint"),
        ("ms paint", "mspaint", "Paint"),
        ("m s paint", "mspaint", "Paint"),
        ("mspaint", "mspaint", "Paint"),
        ("paint", "mspaint", "Paint"),
        ("settings", "ms-settings:", "Settings"),
        ("steam", "steam", "Steam"),
        ("vlc", "vlc", "VLC"),
        ("photos", "photos", "Photos"),
        ("camera", "camera", "Camera"),
        ("clock", "clock", "Clock"),
    ];

    private static readonly (string Phrase, string Key, string Url, string Display)[] SafeSites =
    [
        ("google slides", "google-slides", "https://slides.google.com/create", "Google Slides"),
        ("google docs", "google-docs", "https://docs.google.com/create", "Google Docs"),
        ("google sheets", "google-sheets", "https://sheets.google.com/create", "Google Sheets"),
        ("google drive", "google-drive", "https://drive.google.com", "Google Drive"),
        ("google calendar", "google-calendar", "https://calendar.google.com", "Google Calendar"),
        ("youtube", "youtube", "https://www.youtube.com", "YouTube"),
        ("gmail", "gmail", "https://mail.google.com", "Gmail"),
        ("github", "github", "https://github.com", "GitHub"),
        ("chatgpt", "chatgpt", "https://chatgpt.com", "ChatGPT"),
        ("reddit", "reddit", "https://www.reddit.com", "Reddit"),
        ("wikipedia", "wikipedia", "https://www.wikipedia.org", "Wikipedia"),
        ("instagram", "instagram", "https://www.instagram.com", "Instagram"),
        ("linkedin", "linkedin", "https://www.linkedin.com", "LinkedIn"),
        ("netflix", "netflix", "https://www.netflix.com", "Netflix"),
        ("amazon", "amazon", "https://www.amazon.com", "Amazon"),
        ("figma", "figma", "https://www.figma.com", "Figma"),
        ("canva", "canva", "https://www.canva.com", "Canva"),
        ("excalidraw", "excalidraw", "https://excalidraw.com", "Excalidraw"),
        ("excali draw", "excalidraw", "https://excalidraw.com", "Excalidraw"),
        ("xcali draw", "excalidraw", "https://excalidraw.com", "Excalidraw"),
        ("xcalidraw", "excalidraw", "https://excalidraw.com", "Excalidraw"),
        ("draw.io", "drawio", "https://app.diagrams.net", "draw.io"),
        ("drawio", "drawio", "https://app.diagrams.net", "draw.io"),
        ("notion", "notion", "https://www.notion.so", "Notion"),
        ("miro", "miro", "https://miro.com", "Miro"),
        ("2048", "2048", "https://play2048.co", "2048"),
        ("google", "google", "https://www.google.com", "Google"),
    ];

    public static SpeculativeStepIntent? TryExtractSafeFirstStep(string partialTranscript)
    {
        if (string.IsNullOrWhiteSpace(partialTranscript)) return null;
        string cleaned = partialTranscript.Trim();
        if (cleaned.Length < 6) return null;
        string low = cleaned.ToLowerInvariant();

        // Allow preempt-and-switch clauses ("stop this game and open excalidraw", "never mind, open chrome")
        // while keeping negated commands ("don't open chrome", "do not stop and delete") strictly blocked!
        string scan = low;
        Match preempt = PreemptLeadRegex().Match(low);
        if (preempt.Success && !NegatedPreemptRegex().IsMatch(low[..preempt.Length]))
            scan = low[preempt.Length..].TrimStart();

        // Strip conversational filler ("never mind") before checking negations so "don't open chrome" stays strictly blocked.
        Match prefix = SafeOpenPrefixRegex().Match(scan);
        if (!prefix.Success) return null;
        string prefixText = scan[..prefix.Length].Replace("never mind", "", StringComparison.Ordinal).Replace("nevermind", "", StringComparison.Ordinal);
        if (RiskyOrNegativeRegex().IsMatch(prefixText) || RiskyOrNegativeRegex().IsMatch(scan[prefix.Length..])) return null;
        bool isGoTo = prefix.Groups["verb"].Value.Contains("go to", StringComparison.Ordinal) ||
                      prefix.Groups["verb"].Value.Contains("visit", StringComparison.Ordinal) ||
                      prefix.Groups["verb"].Value.Contains("navigate", StringComparison.Ordinal);

        string rest = scan[prefix.Length..].TrimStart();
        if (rest.StartsWith("the ", StringComparison.Ordinal)) rest = rest[4..].TrimStart();
        if (rest.StartsWith("my ", StringComparison.Ordinal)) rest = rest[3..].TrimStart();
        if (rest.Length < 3) return null;

        // If user says "open chrome and go to youtube", prefer Chrome on first pass;
        // match sites BEFORE apps when phrasing names a site directly (e.g. "open google slides", "open gmail").
        foreach (var site in SafeSites)
        {
            if (TryMatchExactTarget(rest, site.Phrase, out bool hasBoundary))
            {
                return new SpeculativeStepIntent(
                    Kind: "url",
                    Target: site.Url,
                    NormalizedKey: $"url:{site.Key}",
                    Label: $"Opening {site.Display}",
                    DisplayTarget: site.Display,
                    HasClauseBoundary: hasBoundary);
            }
        }

        if (!isGoTo)
        {
            foreach (var app in SafeApps)
            {
                if (TryMatchExactTarget(rest, app.Phrase, out bool hasBoundary))
                {
                    string verb = prefix.Groups["verb"].Value.Contains("switch", StringComparison.Ordinal) ||
                                  prefix.Groups["verb"].Value.Contains("focus", StringComparison.Ordinal)
                        ? "Switching to" : "Opening";
                    return new SpeculativeStepIntent(
                        Kind: "app",
                        Target: app.Canonical,
                        NormalizedKey: $"app:{app.Canonical}",
                        Label: $"{verb} {app.Display}",
                        DisplayTarget: app.Display,
                        HasClauseBoundary: hasBoundary);
                }
            }
        }

        return null;
    }

    public static bool ShouldDispatch(SpeculativeStepIntent intent, string? previousKey, int sameKeyCount) =>
        intent.HasClauseBoundary || (string.Equals(intent.NormalizedKey, previousKey, StringComparison.OrdinalIgnoreCase) && sameKeyCount >= 2);

    public static bool MatchesFinalGoal(SpeculativeStepIntent started, string finalTranscript)
    {
        if (string.IsNullOrWhiteSpace(finalTranscript)) return false;
        string low = finalTranscript.ToLowerInvariant();
        Match preempt = PreemptLeadRegex().Match(low);
        string effective = preempt.Success && !NegatedPreemptRegex().IsMatch(low[..preempt.Length])
            ? low[preempt.Length..].TrimStart()
            : low;
        // Leading conversational fillers like "okay, never mind, now open Excalidraw" are NOT contradictions;
        // only reject contradictions that appear after the opening verb/target clause (e.g. "open chrome wait no open firefox instead").
        Match lead = SafeOpenPrefixRegex().Match(effective);
        string bodyToCheck = lead.Success ? effective[lead.Length..] : effective;
        if (ContradictionRegex().IsMatch(bodyToCheck)) return false;
        if (RiskyOrNegativeRegex().IsMatch(effective) && effective.StartsWith("don't", StringComparison.Ordinal)) return false;

        if (started.Kind == "url")
        {
            string displayLow = started.DisplayTarget.ToLowerInvariant();
            string keyWords = started.NormalizedKey["url:".Length..].Replace('-', ' ');
            if (keyWords == "excalidraw")
                return low.Contains("excalidraw", StringComparison.Ordinal) || low.Contains("excali draw", StringComparison.Ordinal) ||
                       low.Contains("xcali draw", StringComparison.Ordinal) || low.Contains("xcalidraw", StringComparison.Ordinal);
            return low.Contains(displayLow, StringComparison.Ordinal) || low.Contains(keyWords, StringComparison.Ordinal);
        }

        string appDisp = started.DisplayTarget.ToLowerInvariant();
        string appKey = started.NormalizedKey["app:".Length..];
        if (appKey == "vscode") return low.Contains("vs code", StringComparison.Ordinal) || low.Contains("vscode", StringComparison.Ordinal) || low.Contains("visual studio code", StringComparison.Ordinal);
        if (appKey == "msedge") return low.Contains("edge", StringComparison.Ordinal);
        if (appKey == "calc") return low.Contains("calc", StringComparison.Ordinal);
        if (appKey == "winword") return low.Contains("word", StringComparison.Ordinal);
        if (appKey == "powerpnt") return low.Contains("powerpoint", StringComparison.Ordinal);
        if (appKey == "mspaint") return low.Contains("paint", StringComparison.Ordinal);
        if (appKey == "windowsterminal") return low.Contains("terminal", StringComparison.Ordinal);
        if (appKey == "taskmgr") return low.Contains("task manager", StringComparison.Ordinal);
        if (appKey == "snippingtool") return low.Contains("snipping", StringComparison.Ordinal);
        return low.Contains(appDisp, StringComparison.Ordinal) || low.Contains(appKey, StringComparison.Ordinal);
    }

    private static bool TryMatchExactTarget(string rest, string phrase, out bool hasBoundary)
    {
        hasBoundary = false;
        if (!rest.StartsWith(phrase, StringComparison.Ordinal)) return false;
        if (rest.Length == phrase.Length) return true; // Exact end so far -> wait for stability or next word!

        char next = rest[phrase.Length];
        if (char.IsLetterOrDigit(next)) return false; // Partial prefix of a longer word (e.g. "google" vs "googling", "word" vs "wordle")

        string after = rest[phrase.Length..].TrimStart();
        if (after.Length == 0 || after[0] is ',' or '.' or '!' or '?' or ';')
        {
            hasBoundary = true;
            return true;
        }
        hasBoundary = ClauseContinuationRegex().IsMatch(after);
        return hasBoundary;
    }

    [GeneratedRegex(@"^(?:(?:so|well|hey|hi|okay|ok|bro|man|dude|never\s*mind|nevermind|forget\s+that|actually|instead|wait|now|first|just|please|can\s+you|could\s+you|would\s+you|you\s+need\s+to|i\s+need\s+you\s+to|i\s+want\s+you\s+to|go\s+ahead\s+and|hey\s+nothing|nothing)[,.\s]+)*(?<verb>open|launch|start|bring up|switch to|focus|go to|visit|navigate to)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex SafeOpenPrefixRegex();

    [GeneratedRegex(@"^(?:(?:so|well|hey|okay|ok|alright|bro|man|dude|actually|wait|hold\s+on|please)[,.\s]+)*(?:stop|quit|exit|cancel|abort|pause|end|forget|scratch|never\s*mind|nevermind)(?:\s+(?:this|the|that|it|playing|doing|running|game|app|task|everything|here|now|please)){0,4}[,.;!\s]*(?:\band\b|\bthen\b|\binstead\b|,|\s)+(?=(?:open|launch|start|bring\s+up|switch\s+to|focus|go\s+to|visit|navigate\s+to)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex PreemptLeadRegex();

    [GeneratedRegex(@"\b(?:don'?t|do\s+not|never)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NegatedPreemptRegex();

    [GeneratedRegex(@"^(?:and|then|to|for|search|look|find|play|type|write|click|tap|send|check|show|highlight|scroll|open|go|navigate|fill|create|draft|compose|message|text|email|mail|read|summarize|new|in|on)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ClauseContinuationRegex();

    [GeneratedRegex(@"\b(?:don'?t|do not|never|not|stop|cancel|close|quit|exit|kill|delete|remove|uninstall|wipe|format|pay|buy|purchase|checkout|transfer|submit|send now|erase)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RiskyOrNegativeRegex();

    [GeneratedRegex(@"\b(?:wait no|actually|instead|never mind|nevermind|no wait|scratch that|forget that)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ContradictionRegex();
}

/// <summary>
/// Manages at most one safe speculative first-step task per spoken utterance,
/// launching/focusing the app or site and pre-warming its UIA snapshot while the user keeps talking.
/// </summary>
internal sealed class SpeculativeStepRunner
{
    private readonly OsFastPath _os;
    private readonly UiaGroundingEngine _uia;
    private readonly object _lock = new();

    private string? _lastCandidateKey;
    private int _sameCandidateCount;
    private SpeculativeStepIntent? _activeIntent;
    private Task<SpeculativeExecutionResult>? _activeTask;
    private CancellationTokenSource? _activeCts;

    public event Action<SpeculativeStepIntent>? StepStarted;
    public event Action<SpeculativeExecutionResult>? StepCompleted;

    public SpeculativeStepRunner(OsFastPath os, UiaGroundingEngine uia)
    {
        _os = os;
        _uia = uia;
    }

    public void ResetUtterance()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            _lastCandidateKey = null;
            _sameCandidateCount = 0;
            _activeIntent = null;
            _activeTask = null;
            cts = _activeCts;
            _activeCts = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    public bool ObserveInterim(string partialTranscript)
    {
        SpeculativeStepIntent? intent = SpeculativeStepPlanner.TryExtractSafeFirstStep(partialTranscript);
        if (intent is null) return false;

        CancellationTokenSource? runCts = null;
        lock (_lock)
        {
            if (_activeIntent is not null) return false; // At most 1 speculative step per utterance!
            if (string.Equals(_lastCandidateKey, intent.NormalizedKey, StringComparison.OrdinalIgnoreCase))
                _sameCandidateCount++;
            else
            {
                _lastCandidateKey = intent.NormalizedKey;
                _sameCandidateCount = 1;
            }

            if (!SpeculativeStepPlanner.ShouldDispatch(intent, _lastCandidateKey, _sameCandidateCount))
                return false;

            _activeIntent = intent;
            _activeCts = runCts = new CancellationTokenSource();
            _activeTask = Task.Run(() => ExecuteSafeAsync(intent, runCts.Token));
        }

        StepStarted?.Invoke(intent);
        return true;
    }

    public async Task<SpeculativeExecutionResult?> ConsumeForFinalAsync(string finalTranscript, CancellationToken ct)
    {
        SpeculativeStepIntent? intent;
        Task<SpeculativeExecutionResult>? task;
        lock (_lock)
        {
            intent = _activeIntent;
            task = _activeTask;
            _lastCandidateKey = null;
            _sameCandidateCount = 0;
            _activeIntent = null;
            _activeTask = null;
        }

        if (intent is null || task is null) return null;
        if (!SpeculativeStepPlanner.MatchesFinalGoal(intent, finalTranscript))
        {
            CancelActiveCts();
            return null;
        }

        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(4));
            Task done = await Task.WhenAny(task, Task.Delay(Timeout.Infinite, waitCts.Token)).ConfigureAwait(false);
            if (!ReferenceEquals(done, task)) return null;
            return await task.ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
        finally
        {
            CancelActiveCts();
        }
    }

    private void CancelActiveCts()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = _activeCts;
            _activeCts = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    private async Task<SpeculativeExecutionResult> ExecuteSafeAsync(SpeculativeStepIntent intent, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            nint hwnd = 0;
            bool ok;
            string msg;

            if (intent.Kind == "app")
            {
                ToolExecutionResult res = await _os.LaunchAppAsync(intent.Target, ct).ConfigureAwait(false);
                ok = res.Succeeded;
                msg = res.Message;
                hwnd = OsFastPath.FindWindow(intent.Target);
            }
            else
            {
                try
                {
                    Process.Start(new ProcessStartInfo(intent.Target) { UseShellExecute = true });
                    ok = true;
                    msg = $"Opened {intent.DisplayTarget} ({intent.Target}).";
                    await Task.Delay(450, ct).ConfigureAwait(false);
                    hwnd = OsFastPath.FindBrowserWindow();
                }
                catch (Exception ex)
                {
                    ok = false;
                    msg = ex.Message;
                }
            }

            SemanticSnapshot? warmSnap = null;
            if (ok && hwnd != 0 && ElementRefTable.IsWindowAlive(hwnd) && !ct.IsCancellationRequested)
            {
                try { warmSnap = _uia.CaptureSnapshot(hwnd, resetRefs: true, maxNodes: 96); }
                catch { }
            }

            sw.Stop();
            var result = new SpeculativeExecutionResult(intent, ok, msg, hwnd, warmSnap, sw.Elapsed.TotalMilliseconds);
            StepCompleted?.Invoke(result);
            return result;
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new SpeculativeExecutionResult(intent, false, "Canceled.", 0, null, sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new SpeculativeExecutionResult(intent, false, ex.Message, 0, null, sw.Elapsed.TotalMilliseconds);
        }
    }
}
