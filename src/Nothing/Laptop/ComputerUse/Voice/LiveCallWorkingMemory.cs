using System.Text;
using System.Text.RegularExpressions;

namespace Nothing.ComputerUse;

internal sealed record LiveUtterance(
    string Role, // "user" | "assistant" | "system"
    string Text,
    DateTimeOffset TimestampUtc);

internal sealed record LiveStepTransition(
    int Index,
    string Process,
    string BeforeTitle,
    string? BeforeUrl,
    string ActionSummary,
    string? ClickedLabel,
    bool Succeeded,
    string AfterTitle,
    string? AfterUrl,
    string[] RevealedControls,
    DateTimeOffset TimestampUtc,
    bool ByUser = false);

internal sealed record LearnedUiTransition(
    string Process,
    string FromPageKey,
    string FromTitle,
    string? FromUrl,
    string ActionLabel,
    string ToPageKey,
    string ToTitle,
    string? ToUrl,
    string[] KeyControls,
    int HitCount,
    DateTimeOffset LastSeenUtc);

internal sealed record DiscoveredPage(
    string PageKey,
    string Process,
    string Title,
    string? Url,
    string[] KeyControls,
    string? ReachedVia,
    int VisitCount,
    DateTimeOffset LastSeenUtc);

internal sealed record KnownNavigationHint(
    string Kind, // "known_url" | "known_transition" | "known_page_path" | "known_control"
    string TargetQuery,
    string? DirectUrl,
    string? ControlOnCurrentPage,
    string? BreadcrumbPath,
    string Explanation);

/// <summary>
/// Real-time RAM-only episodic working memory &amp; UI Navigation Graph for the active Live Call
/// (and live multi-turn task session). Tracks:
/// - Full chronological start-to-end conversation &amp; user instructions (with milestone compression)
/// - Every agent step AND user click as Before → Action → After transitions
/// - Every visited page/dialog/URL with its key buttons/tabs/menu items ("what opens when I click what")
/// - Instant recall hints &amp; direct URL / path lookup so repeated navigation NEVER searches again!
/// Strictly session-scoped in RAM (never pollutes cross-restart AppMemoryStore).
/// </summary>
internal sealed partial class LiveCallWorkingMemory
{
    private const int MaxUtterances = 40;
    private const int MaxSteps = 48;
    private const int MaxPages = 16;
    private const int MaxTransitions = 40;
    private const int MaxControlsPerPage = 16;

    private readonly object _lock = new();
    private readonly List<LiveUtterance> _utterances = [];
    private readonly List<string> _compressedMilestones = [];
    private readonly List<LiveStepTransition> _steps = [];
    private readonly Dictionary<string, DiscoveredPage> _pages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LearnedUiTransition> _transitions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _pageOrder = new();
    private readonly Queue<string> _transitionOrder = new();
    private int _nextStepIdx = 1;
    private string? _lastPageKey;
    private DateTimeOffset _sessionStartUtc;
    private bool _isActive;

    public bool IsActive { get { lock (_lock) return _isActive; } }
    public int UtteranceCount { get { lock (_lock) return _utterances.Count; } }
    public int StepCount { get { lock (_lock) return _steps.Count; } }
    public int PageCount { get { lock (_lock) return _pages.Count; } }
    public int TransitionCount { get { lock (_lock) return _transitions.Count; } }

    public void BeginSession()
    {
        lock (_lock)
        {
            ClearLocked();
            _isActive = true;
            _sessionStartUtc = DateTimeOffset.UtcNow;
        }
    }

    public void EndSession()
    {
        lock (_lock)
        {
            ClearLocked();
            _isActive = false;
        }
    }

    public void EnsureActive()
    {
        lock (_lock)
        {
            if (!_isActive)
            {
                _isActive = true;
                _sessionStartUtc = DateTimeOffset.UtcNow;
            }
        }
    }

    public void RecordUtterance(string role, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        string clean = Flatten(PrivacyRedactor.RedactSecrets(text), 240);
        if (clean.Length == 0) return;
        lock (_lock)
        {
            if (!_isActive) return;
            // Avoid duplicating identical consecutive user lines (e.g., partial/final echo)
            if (_utterances.Count > 0 &&
                string.Equals(_utterances[^1].Role, role, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_utterances[^1].Text, clean, StringComparison.OrdinalIgnoreCase))
                return;

            _utterances.Add(new LiveUtterance(role, clean, DateTimeOffset.UtcNow));
            if (_utterances.Count > MaxUtterances)
            {
                LiveUtterance oldest = _utterances[0];
                _utterances.RemoveAt(0);
                if (oldest.Role.Equals("user", StringComparison.OrdinalIgnoreCase))
                {
                    _compressedMilestones.Add(Flatten(oldest.Text, 85));
                    if (_compressedMilestones.Count > 12)
                        _compressedMilestones.RemoveAt(0);
                }
            }
        }
    }

    /// <summary>
    /// Captures a discovered page/dialog and its interactive buttons/tabs/inputs so the agent
    /// remembers every feature it saw inside that view for the rest of the live call.
    /// </summary>
    public void ObserveSnapshot(SemanticSnapshot? snap, string? reachedVia = null)
    {
        if (snap is null || string.IsNullOrWhiteSpace(snap.ProcessName)) return;
        if (snap.ProcessName.Equals("Nothing", StringComparison.OrdinalIgnoreCase)) return;

        string pageKey = BuildPageKey(snap.ProcessName, snap.WindowTitle, snap.CdpUrl);
        string[] controls = ExtractKeyControls(snap.Elements);

        lock (_lock)
        {
            if (!_isActive) return;
            string? effectiveVia = reachedVia;
            if (_pages.TryGetValue(pageKey, out DiscoveredPage? prev))
            {
                string[] merged = MergeUnique(prev.KeyControls, controls, MaxControlsPerPage);
                _pages[pageKey] = prev with
                {
                    Title = string.IsNullOrWhiteSpace(snap.WindowTitle) ? prev.Title : snap.WindowTitle,
                    Url = !string.IsNullOrWhiteSpace(snap.CdpUrl) ? snap.CdpUrl : prev.Url,
                    KeyControls = merged,
                    ReachedVia = !string.IsNullOrWhiteSpace(effectiveVia) ? effectiveVia : prev.ReachedVia,
                    VisitCount = prev.VisitCount + 1,
                    LastSeenUtc = DateTimeOffset.UtcNow,
                };
            }
            else
            {
                if (_pages.Count >= MaxPages && _pageOrder.Count > 0)
                {
                    string oldestKey = _pageOrder.Dequeue();
                    _pages.Remove(oldestKey);
                }
                _pageOrder.Enqueue(pageKey);
                _pages[pageKey] = new DiscoveredPage(
                    pageKey, snap.ProcessName, snap.WindowTitle, snap.CdpUrl,
                    controls, effectiveVia, 1, DateTimeOffset.UtcNow);
            }
            _lastPageKey = pageKey;
        }
    }

    /// <summary>
    /// Records a concrete action transition (either by the AI agent OR observed from the user's own click!)
    /// and updates the UI Navigation Graph linking Before(Page, Control) → After(Page, RevealedControls).
    /// </summary>
    public void RecordTransition(
        string process,
        string beforeTitle,
        string? beforeUrl,
        string actionSummary,
        string? clickedLabel,
        bool succeeded,
        string afterTitle,
        string? afterUrl,
        SemanticElement[]? afterElements = null,
        bool byUser = false)
    {
        if (string.IsNullOrWhiteSpace(process) || process.Equals("Nothing", StringComparison.OrdinalIgnoreCase))
            return;

        string fromKey = BuildPageKey(process, beforeTitle, beforeUrl);
        string toKey = BuildPageKey(process, afterTitle, afterUrl);
        string[] afterControls = afterElements is { Length: > 0 } ? ExtractKeyControls(afterElements) : [];
        string? cleanClick = string.IsNullOrWhiteSpace(clickedLabel) ? null : Flatten(clickedLabel, 48);

        lock (_lock)
        {
            if (!_isActive) return;

            string[] prevControls = _pages.TryGetValue(fromKey, out DiscoveredPage? prevPage) ? prevPage.KeyControls : [];
            var prevSet = new HashSet<string>(prevControls, StringComparer.OrdinalIgnoreCase);
            string[] revealed = afterControls.Where(c => !prevSet.Contains(c)).Take(10).ToArray();
            if (revealed.Length == 0 && !string.Equals(fromKey, toKey, StringComparison.OrdinalIgnoreCase))
                revealed = afterControls.Take(10).ToArray();

            var tr = new LiveStepTransition(
                _nextStepIdx++,
                process,
                Flatten(beforeTitle, 64),
                beforeUrl,
                Flatten(actionSummary, 90),
                cleanClick,
                succeeded,
                Flatten(afterTitle, 64),
                afterUrl,
                revealed,
                DateTimeOffset.UtcNow,
                byUser);
            _steps.Add(tr);
            if (_steps.Count > MaxSteps)
                _steps.RemoveAt(0);

            // Build concise breadcrumb path to the newly opened page
            string? viaPath = null;
            if (succeeded && !string.IsNullOrWhiteSpace(cleanClick))
            {
                string? parentVia = prevPage?.ReachedVia;
                string stepDesc = $"click \"{cleanClick}\"";
                viaPath = !string.IsNullOrWhiteSpace(parentVia) && !string.Equals(fromKey, toKey, StringComparison.OrdinalIgnoreCase)
                    ? TrimBreadcrumb($"{parentVia} → {stepDesc}")
                    : $"on \"{ShortTitle(beforeTitle)}\" → {stepDesc}";
            }

            // Upsert destination page
            if (succeeded && (!string.IsNullOrWhiteSpace(afterTitle) || !string.IsNullOrWhiteSpace(afterUrl)))
            {
                if (_pages.TryGetValue(toKey, out DiscoveredPage? dest))
                {
                    _pages[toKey] = dest with
                    {
                        Title = string.IsNullOrWhiteSpace(afterTitle) ? dest.Title : afterTitle,
                        Url = !string.IsNullOrWhiteSpace(afterUrl) ? afterUrl : dest.Url,
                        KeyControls = MergeUnique(dest.KeyControls, afterControls, MaxControlsPerPage),
                        ReachedVia = !string.IsNullOrWhiteSpace(viaPath) && !string.Equals(fromKey, toKey, StringComparison.OrdinalIgnoreCase)
                            ? viaPath : dest.ReachedVia,
                        VisitCount = dest.VisitCount + 1,
                        LastSeenUtc = DateTimeOffset.UtcNow,
                    };
                }
                else
                {
                    if (_pages.Count >= MaxPages && _pageOrder.Count > 0)
                        _pages.Remove(_pageOrder.Dequeue());
                    _pageOrder.Enqueue(toKey);
                    _pages[toKey] = new DiscoveredPage(
                        toKey, process, afterTitle, afterUrl,
                        afterControls, viaPath, 1, DateTimeOffset.UtcNow);
                }
                _lastPageKey = toKey;
            }

            // Record learned click/navigation transition edge whenever a button revealed a new page, URL, or controls!
            if (succeeded && !string.IsNullOrWhiteSpace(cleanClick) &&
                (!string.Equals(fromKey, toKey, StringComparison.OrdinalIgnoreCase) || revealed.Length > 0))
            {
                string edgeKey = $"{fromKey}|{cleanClick.ToLowerInvariant()}";
                if (_transitions.TryGetValue(edgeKey, out LearnedUiTransition? existing))
                {
                    _transitions[edgeKey] = existing with
                    {
                        ToPageKey = toKey,
                        ToTitle = string.IsNullOrWhiteSpace(afterTitle) ? existing.ToTitle : Flatten(afterTitle, 58),
                        ToUrl = !string.IsNullOrWhiteSpace(afterUrl) ? afterUrl : existing.ToUrl,
                        KeyControls = MergeUnique(existing.KeyControls, revealed.Length > 0 ? revealed : afterControls, 10),
                        HitCount = existing.HitCount + 1,
                        LastSeenUtc = DateTimeOffset.UtcNow,
                    };
                }
                else
                {
                    if (_transitions.Count >= MaxTransitions && _transitionOrder.Count > 0)
                        _transitions.Remove(_transitionOrder.Dequeue());
                    _transitionOrder.Enqueue(edgeKey);
                    _transitions[edgeKey] = new LearnedUiTransition(
                        process, fromKey, Flatten(beforeTitle, 52), beforeUrl,
                        cleanClick, toKey, Flatten(afterTitle, 58), afterUrl,
                        revealed.Length > 0 ? revealed : afterControls.Take(8).ToArray(),
                        1, DateTimeOffset.UtcNow);
                }
            }
        }
    }

    /// <summary>
    /// Fast deterministic recall: given a new voice command ("open Billing", "go back to Settings",
    /// "click Export"), looks up exact URLs, previously-used buttons on the current page, and
    /// discovered breadcrumb paths so the agent jumps straight there instead of searching again!
    /// </summary>
    public bool TryResolveKnownTarget(string prompt, string currentProcess, string? currentUrl, out KnownNavigationHint? hint)
    {
        hint = null;
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        string? target = ExtractNavigationTarget(prompt);
        if (string.IsNullOrWhiteSpace(target) || target.Length < 2) return false;

        string targetLow = target.ToLowerInvariant();
        string curHost = ExtractHost(currentUrl);

        lock (_lock)
        {
            if (!_isActive) return false;

            // 1. Check learned transitions FROM the current page/host first (exact button click to open it!)
            LearnedUiTransition? bestEdge = _transitions.Values
                .Where(t => MatchTarget(targetLow, t.ActionLabel) || MatchTarget(targetLow, t.ToTitle) || MatchTarget(targetLow, t.ToUrl))
                .OrderByDescending(t => SameAppOrHost(t.Process, t.FromUrl, currentProcess, curHost) ? 10 : 0)
                .ThenByDescending(t => MatchScore(targetLow, t.ActionLabel) + MatchScore(targetLow, t.ToTitle))
                .ThenByDescending(t => t.LastSeenUtc)
                .FirstOrDefault();

            if (bestEdge is not null && !string.IsNullOrWhiteSpace(bestEdge.ToUrl) &&
                (MatchTarget(targetLow, bestEdge.ToTitle) || MatchTarget(targetLow, bestEdge.ToUrl) || MatchTarget(targetLow, bestEdge.ActionLabel)) &&
                !SameUrl(bestEdge.ToUrl, currentUrl))
            {
                hint = new KnownNavigationHint(
                    "known_url",
                    target,
                    bestEdge.ToUrl,
                    SameAppOrHost(bestEdge.Process, bestEdge.FromUrl, currentProcess, curHost) ? bestEdge.ActionLabel : null,
                    $"on \"{ShortTitle(bestEdge.FromTitle)}\" → click \"{bestEdge.ActionLabel}\"",
                    $"ALREADY OPENED in this call via clicking \"{bestEdge.ActionLabel}\" on \"{ShortTitle(bestEdge.FromTitle)}\" → {bestEdge.ToUrl}!");
                return true;
            }

            // 2. Check visited pages index for exact URL or saved breadcrumb path
            DiscoveredPage? bestPage = _pages.Values
                .Where(p => MatchTarget(targetLow, p.Title) || MatchTarget(targetLow, p.Url) ||
                            (!string.IsNullOrWhiteSpace(p.ReachedVia) && MatchTarget(targetLow, p.ReachedVia)))
                .OrderByDescending(p => SameAppOrHost(p.Process, p.Url, currentProcess, curHost) ? 5 : 0)
                .ThenByDescending(p => MatchScore(targetLow, p.Title) + MatchScore(targetLow, p.Url))
                .ThenByDescending(p => p.LastSeenUtc)
                .FirstOrDefault();

            if (bestPage is not null)
            {
                if (!string.IsNullOrWhiteSpace(bestPage.Url) && !SameUrl(bestPage.Url, currentUrl))
                {
                    hint = new KnownNavigationHint(
                        "known_url",
                        target,
                        bestPage.Url,
                        null,
                        bestPage.ReachedVia,
                        $"ALREADY VISITED in this call: \"{ShortTitle(bestPage.Title)}\" ({bestPage.Url})" +
                        (!string.IsNullOrWhiteSpace(bestPage.ReachedVia) ? $" via {bestPage.ReachedVia}" : "") +
                        ". Navigate directly instead of searching!");
                    return true;
                }
                if (!string.IsNullOrWhiteSpace(bestPage.ReachedVia))
                {
                    hint = new KnownNavigationHint(
                        "known_page_path",
                        target,
                        null,
                        bestEdge?.ActionLabel,
                        bestPage.ReachedVia,
                        $"ALREADY OPENED in this call: \"{ShortTitle(bestPage.Title)}\" via {bestPage.ReachedVia}. Follow that exact path instead of searching!");
                    return true;
                }
            }

            // 3. Check if a button inside a previously discovered menu/page matches the target!
            if (bestEdge is not null)
            {
                bool onFromPage = SameAppOrHost(bestEdge.Process, bestEdge.FromUrl, currentProcess, curHost);
                string ctrls = bestEdge.KeyControls.Length > 0 ? $" (reveals: {string.Join(", ", bestEdge.KeyControls.Take(5))})" : "";
                hint = new KnownNavigationHint(
                    "known_transition",
                    target,
                    null,
                    onFromPage ? bestEdge.ActionLabel : null,
                    $"on \"{ShortTitle(bestEdge.FromTitle)}\" → click \"{bestEdge.ActionLabel}\"",
                    $"KNOWN FROM EARLIER IN THIS CALL: clicking \"{bestEdge.ActionLabel}\" on \"{ShortTitle(bestEdge.FromTitle)}\" opens \"{ShortTitle(bestEdge.ToTitle)}\"{ctrls}. Reuse directly!");
                return true;
            }

            // 4. Check controls seen inside any visited page (e.g., "click Export PDF" inside a Share menu seen 2 turns ago)
            DiscoveredPage? hostPage = _pages.Values
                .Where(p => p.KeyControls.Any(c => MatchTarget(targetLow, c)))
                .OrderByDescending(p => p.LastSeenUtc)
                .FirstOrDefault();
            if (hostPage is not null)
            {
                string hitCtrl = hostPage.KeyControls.First(c => MatchTarget(targetLow, c));
                hint = new KnownNavigationHint(
                    "known_control",
                    target,
                    hostPage.Url,
                    null,
                    hostPage.ReachedVia,
                    $"KNOWN BUTTON FROM EARLIER: \"{hitCtrl}\" was seen on \"{ShortTitle(hostPage.Title)}\"" +
                    (!string.IsNullOrWhiteSpace(hostPage.ReachedVia) ? $" ({hostPage.ReachedVia})" : "") +
                    (!string.IsNullOrWhiteSpace(hostPage.Url) ? $" [{hostPage.Url}]" : "") + ".");
                return true;
            }

            return false;
        }
    }

    public string FormatForAgentPrompt(string goal, string currentProcess, string? currentUrl, int maxChars = 1750)
    {
        var sb = new StringBuilder();
        lock (_lock)
        {
            if (!_isActive || (_utterances.Count == 0 && _steps.Count == 0 && _transitions.Count == 0 && _pages.Count == 0))
                return "";

            // 1. Direct recall hint first (highest signal for skipping searches!)
            if (TryResolveKnownTargetUnlocked(goal, currentProcess, currentUrl, out KnownNavigationHint? recall) && recall is not null)
            {
                sb.AppendLine($"RECALL HIT (DO NOT SEARCH AGAIN): {recall.Explanation}");
            }

            // 2. Compressed earlier goals + chronological conversation highlights
            if (_compressedMilestones.Count > 0)
                sb.AppendLine("EARLIER REQUESTS IN THIS CALL: " + string.Join(" | ", _compressedMilestones.TakeLast(5)));

            if (_utterances.Count > 0)
            {
                sb.AppendLine("LIVE CALL CONTEXT (start → now):");
                foreach (LiveUtterance u in _utterances.TakeLast(10))
                {
                    string who = u.Role == "user" ? "User" : u.Role == "assistant" ? "You" : "Event";
                    sb.AppendLine($"  - {who}: {Flatten(u.Text, 120)}");
                }
            }

            // 3. Learned UI Navigation Graph (what opens when clicking what!)
            if (_transitions.Count > 0)
            {
                sb.AppendLine("UI MAP LEARNED IN THIS CALL (reuse directly):");
                foreach (LearnedUiTransition t in _transitions.Values.OrderByDescending(x => x.LastSeenUtc).Take(8))
                {
                    string urlPart = !string.IsNullOrWhiteSpace(t.ToUrl) ? $" [{ShortUrl(t.ToUrl)}]" : "";
                    string ctrlPart = t.KeyControls.Length > 0 ? $" → saw: {string.Join(", ", t.KeyControls.Take(5))}" : "";
                    sb.AppendLine($"  - \"{ShortTitle(t.FromTitle)}\" + click \"{t.ActionLabel}\" ⇒ \"{ShortTitle(t.ToTitle)}\"{urlPart}{ctrlPart}");
                }
            }
            else if (_pages.Count > 0)
            {
                sb.AppendLine("PAGES SEEN IN THIS CALL:");
                foreach (DiscoveredPage p in _pages.Values.OrderByDescending(x => x.LastSeenUtc).Take(5))
                {
                    string urlPart = !string.IsNullOrWhiteSpace(p.Url) ? $" [{ShortUrl(p.Url)}]" : "";
                    string ctrlPart = p.KeyControls.Length > 0 ? $" (buttons: {string.Join(", ", p.KeyControls.Take(5))})" : "";
                    sb.AppendLine($"  - \"{ShortTitle(p.Title)}\"{urlPart}{ctrlPart}");
                }
            }

            // 4. Recent concrete steps (Before → Action → After)
            if (_steps.Count > 0)
            {
                sb.AppendLine("STEPS ALREADY TAKEN IN THIS CALL:");
                foreach (LiveStepTransition s in _steps.TakeLast(8))
                {
                    string actor = s.ByUser ? "[USER]" : "[YOU]";
                    string ok = s.Succeeded ? "OK" : "FAIL";
                    string dest = !string.Equals(s.BeforeTitle, s.AfterTitle, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(s.AfterTitle)
                        ? $" ⇒ \"{ShortTitle(s.AfterTitle)}\"" : "";
                    string rev = s.RevealedControls.Length > 0 ? $" (revealed: {string.Join(", ", s.RevealedControls.Take(4))})" : "";
                    sb.AppendLine($"  {s.Index}. {actor} {s.ActionSummary} [{ok}]{dest}{rev}");
                }
            }
        }

        string text = sb.ToString().TrimEnd();
        return text.Length <= maxChars ? text : text[..maxChars].TrimEnd() + "\n…";
    }

    public string FormatForVoicePrompt(int maxChars = 1100)
    {
        var sb = new StringBuilder();
        lock (_lock)
        {
            if (!_isActive || (_steps.Count == 0 && _transitions.Count == 0 && _pages.Count == 0))
                return "";

            if (_compressedMilestones.Count > 0)
                sb.AppendLine("Earlier user requests: " + string.Join("; ", _compressedMilestones.TakeLast(4)));

            if (_transitions.Count > 0)
            {
                sb.AppendLine("UI navigation discovered in this call:");
                foreach (LearnedUiTransition t in _transitions.Values.OrderByDescending(x => x.LastSeenUtc).Take(6))
                {
                    string rev = t.KeyControls.Length > 0 ? $" (saw: {string.Join(", ", t.KeyControls.Take(4))})" : "";
                    sb.AppendLine($"- Clicking \"{t.ActionLabel}\" on \"{ShortTitle(t.FromTitle)}\" opened \"{ShortTitle(t.ToTitle)}\"{rev}");
                }
            }

            if (_steps.Count > 0)
            {
                sb.AppendLine("Recent actions taken:");
                foreach (LiveStepTransition s in _steps.TakeLast(6))
                {
                    string actor = s.ByUser ? "User" : "You";
                    string dest = !string.Equals(s.BeforeTitle, s.AfterTitle, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(s.AfterTitle)
                        ? $" → opened \"{ShortTitle(s.AfterTitle)}\"" : "";
                    sb.AppendLine($"- {actor}: {s.ActionSummary}{dest}");
                }
            }
        }

        string text = sb.ToString().TrimEnd();
        return text.Length <= maxChars ? text : text[..maxChars].TrimEnd() + "…";
    }

    private bool TryResolveKnownTargetUnlocked(string prompt, string currentProcess, string? currentUrl, out KnownNavigationHint? hint)
    {
        hint = null;
        string? target = ExtractNavigationTarget(prompt);
        if (string.IsNullOrWhiteSpace(target) || target.Length < 2) return false;
        string targetLow = target.ToLowerInvariant();
        string curHost = ExtractHost(currentUrl);

        LearnedUiTransition? bestEdge = _transitions.Values
            .Where(t => MatchTarget(targetLow, t.ActionLabel) || MatchTarget(targetLow, t.ToTitle) || MatchTarget(targetLow, t.ToUrl))
            .OrderByDescending(t => SameAppOrHost(t.Process, t.FromUrl, currentProcess, curHost) ? 10 : 0)
            .ThenByDescending(t => MatchScore(targetLow, t.ActionLabel) + MatchScore(targetLow, t.ToTitle))
            .ThenByDescending(t => t.LastSeenUtc)
            .FirstOrDefault();

        if (bestEdge is not null && !string.IsNullOrWhiteSpace(bestEdge.ToUrl) && !SameUrl(bestEdge.ToUrl, currentUrl))
        {
            hint = new KnownNavigationHint(
                "known_url", target, bestEdge.ToUrl,
                SameAppOrHost(bestEdge.Process, bestEdge.FromUrl, currentProcess, curHost) ? bestEdge.ActionLabel : null,
                $"on \"{ShortTitle(bestEdge.FromTitle)}\" → click \"{bestEdge.ActionLabel}\"",
                $"ALREADY OPENED in this call via clicking \"{bestEdge.ActionLabel}\" on \"{ShortTitle(bestEdge.FromTitle)}\" → {bestEdge.ToUrl}!");
            return true;
        }

        DiscoveredPage? bestPage = _pages.Values
            .Where(p => MatchTarget(targetLow, p.Title) || MatchTarget(targetLow, p.Url))
            .OrderByDescending(p => SameAppOrHost(p.Process, p.Url, currentProcess, curHost) ? 5 : 0)
            .ThenByDescending(p => p.LastSeenUtc)
            .FirstOrDefault();

        if (bestPage is not null)
        {
            hint = new KnownNavigationHint(
                !string.IsNullOrWhiteSpace(bestPage.Url) ? "known_url" : "known_page_path",
                target,
                !SameUrl(bestPage.Url, currentUrl) ? bestPage.Url : null,
                bestEdge?.ActionLabel,
                bestPage.ReachedVia,
                $"ALREADY VISITED in this call: \"{ShortTitle(bestPage.Title)}\"" +
                (!string.IsNullOrWhiteSpace(bestPage.Url) ? $" ({bestPage.Url})" : "") +
                (!string.IsNullOrWhiteSpace(bestPage.ReachedVia) ? $" via {bestPage.ReachedVia}" : "") +
                ". Jump directly without searching!");
            return true;
        }

        if (bestEdge is not null)
        {
            hint = new KnownNavigationHint(
                "known_transition", target, null,
                SameAppOrHost(bestEdge.Process, bestEdge.FromUrl, currentProcess, curHost) ? bestEdge.ActionLabel : null,
                $"on \"{ShortTitle(bestEdge.FromTitle)}\" → click \"{bestEdge.ActionLabel}\"",
                $"Clicking \"{bestEdge.ActionLabel}\" on \"{ShortTitle(bestEdge.FromTitle)}\" opens \"{ShortTitle(bestEdge.ToTitle)}\". Reuse directly!");
            return true;
        }

        DiscoveredPage? hostPage = _pages.Values
            .Where(p => p.KeyControls.Any(c => MatchTarget(targetLow, c)))
            .OrderByDescending(p => p.LastSeenUtc)
            .FirstOrDefault();
        if (hostPage is not null)
        {
            string hitCtrl = hostPage.KeyControls.First(c => MatchTarget(targetLow, c));
            hint = new KnownNavigationHint(
                "known_control",
                target,
                !SameUrl(hostPage.Url, currentUrl) ? hostPage.Url : null,
                null,
                hostPage.ReachedVia,
                $"KNOWN BUTTON FROM EARLIER: \"{hitCtrl}\" was seen on \"{ShortTitle(hostPage.Title)}\"" +
                (!string.IsNullOrWhiteSpace(hostPage.ReachedVia) ? $" ({hostPage.ReachedVia})" : "") +
                (!string.IsNullOrWhiteSpace(hostPage.Url) ? $" [{hostPage.Url}]" : "") + ".");
            return true;
        }

        return false;
    }

    private void ClearLocked()
    {
        _utterances.Clear();
        _compressedMilestones.Clear();
        _steps.Clear();
        _pages.Clear();
        _transitions.Clear();
        _pageOrder.Clear();
        _transitionOrder.Clear();
        _nextStepIdx = 1;
        _lastPageKey = null;
    }

    internal static string? ExtractNavigationTarget(string prompt)
    {
        string low = prompt.Trim().ToLowerInvariant().TrimEnd('.', '!', '?');
        Match m = NavTargetRegex().Match(low);
        if (!m.Success) return null;
        string t = m.Groups["t"].Value.Trim();
        t = Regex.Replace(t, @"^(?:the|my|that|this|back\s+to\s+(?:the\s+)?|again\s+to\s+(?:the\s+)?)", "", RegexOptions.IgnoreCase).Trim();
        t = Regex.Replace(t, @"\s+(?:again|please|now|tab|page|menu|section|panel|window|dialog|button|option|feature)$", "", RegexOptions.IgnoreCase).Trim();
        if (t is "it" or "that" or "this" or "there" or "here") return null;
        return t.Length >= 2 ? t : null;
    }

    private static string[] ExtractKeyControls(SemanticElement[] elements)
    {
        if (elements.Length == 0) return [];
        return elements
            .Where(e => e.IsInteractive && !e.IsRedacted && !SmartHarness.IsWindowChromeControl(e) && !string.IsNullOrWhiteSpace(e.Name))
            .Select(e => e.Name.ReplaceLineEndings(" ").Trim())
            .Where(n => n.Length is >= 2 and <= 36)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxControlsPerPage)
            .ToArray();
    }

    private static string BuildPageKey(string process, string title, string? url)
    {
        string p = (process ?? "").Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out Uri? u))
            return $"{p}|{u.Host}{u.AbsolutePath}".ToLowerInvariant();
        string t = Regex.Replace((title ?? "").Trim().ToLowerInvariant(), @"\s+", " ");
        if (t.Length > 48) t = t[..48];
        return $"{p}|{t}";
    }

    private static string ExtractHost(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out Uri? u))
            return u.Host.ToLowerInvariant();
        return "";
    }

    private static bool SameAppOrHost(string procA, string? urlA, string procB, string hostB)
    {
        if (!string.IsNullOrWhiteSpace(hostB) && !string.IsNullOrWhiteSpace(urlA))
            return string.Equals(ExtractHost(urlA), hostB, StringComparison.OrdinalIgnoreCase);
        return string.Equals(procA, procB, StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameUrl(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        return string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchTarget(string targetLow, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        string c = candidate.ToLowerInvariant();
        return c.Contains(targetLow, StringComparison.Ordinal) ||
               (c.Length >= 4 && targetLow.Contains(c, StringComparison.Ordinal));
    }

    private static int MatchScore(string targetLow, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return 0;
        string c = candidate.ToLowerInvariant();
        if (c == targetLow) return 100;
        if (c.StartsWith(targetLow, StringComparison.Ordinal)) return 60;
        if (c.Contains(targetLow, StringComparison.Ordinal)) return 35;
        return 0;
    }

    private static string[] MergeUnique(string[] existing, string[] incoming, int cap)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>(Math.Min(cap, existing.Length + incoming.Length));
        foreach (string s in existing.Concat(incoming))
        {
            if (list.Count >= cap) break;
            if (!string.IsNullOrWhiteSpace(s) && seen.Add(s))
                list.Add(s);
        }
        return list.ToArray();
    }

    private static string Flatten(string s, int max)
    {
        string f = s.ReplaceLineEndings(" ").Trim();
        return f.Length <= max ? f : f[..(max - 1)] + "…";
    }

    private static string ShortTitle(string s) => string.IsNullOrWhiteSpace(s) ? "Screen" : Flatten(s, 36);
    private static string ShortUrl(string url) => url.Length <= 58 ? url : url[..57] + "…";
    private static string TrimBreadcrumb(string s) => s.Length <= 96 ? s : "…" + s[^95..];

    [GeneratedRegex(@"\b(?:open|go\s+back\s+to|go\s+to|return\s+to|switch\s+(?:back\s+)?to|navigate\s+to|click(?:\s+on)?|show(?:\s+me)?|bring\s+up|take\s+me\s+to)\s+(?<t>[a-z0-9\s._/'-]{2,40})", RegexOptions.IgnoreCase)]
    private static partial Regex NavTargetRegex();
}
