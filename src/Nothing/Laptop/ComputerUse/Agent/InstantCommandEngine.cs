using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Nothing.ComputerUse;

internal sealed record InstantCommandSpec(
    string Kind,
    string DisplaySummary,
    string Badge,
    string? Keys = null,
    int Count = 1,
    string? Direction = null,
    string? Text = null,
    bool PressEnter = false,
    bool DoubleClick = false,
    string? Button = null);

/// <summary>
/// Zero-LLM (&lt;15–80 ms) local instant command parser and executor deeply integrated across
/// Live Call voice, the HUD composer, and the Computer Use agent loop.
/// Handles tabs, zoom, scrolling, fast keys/combos, media/system keys, typing literal text/paragraphs,
/// smooth Codex cursor gliding to named buttons/elements, and high-confidence direct clicks.
/// </summary>
internal static partial class InstantCommandEngine
{
    [GeneratedRegex(@"^(?:please\s+|can\s+you\s+|could\s+you\s+|would\s+you\s+|just\s+|now\s+|go\s+ahead\s+and\s+)+", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingPoliteRegex();

    [GeneratedRegex(@"\s+(?:please|for\s+me|right\s+now|now)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingPoliteRegex();

    [GeneratedRegex(@"^(?:go\s+to|switch\s+to|open)?\s*tab\s+(?:number\s+)?([1-9])$", RegexOptions.IgnoreCase)]
    private static partial Regex TabNumberRegex();

    [GeneratedRegex(@"^(?:switch\s+to|go\s+to|open|show|find|focus)\s+(?:the\s+|my\s+)?(.+?)\s+tab$|^(?:switch\s+to|go\s+to|find)\s+tab\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex TabTitleSwitchRegex();

    [GeneratedRegex(@"^close\s+(?:the\s+|my\s+)?(.+?)\s+tab$", RegexOptions.IgnoreCase)]
    private static partial Regex TabTitleCloseRegex();

    [GeneratedRegex(@"^(?:switch\s+to|focus|bring\s+up|go\s+to|back\s+to|jump\s+to)\s+(?:the\s+|my\s+)?([a-z0-9][a-z0-9\s._'-]{1,40}?)(?:\s+window|\s+app)?$", RegexOptions.IgnoreCase)]
    private static partial Regex FocusWindowRegex();

    [GeneratedRegex(@"^(?:search\s+(google|youtube|bing|duckduckgo|reddit|github|wikipedia)\s+for|google|youtube)\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex WebSearchDirectRegex();

    [GeneratedRegex(@"^(?:open|go\s+to|visit|navigate\s+to|launch)\s+(?:the\s+)?(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex OpenTargetRegex();

    [GeneratedRegex(@"^zoom\s+(in|out)(?:\s+(once|twice|thrice|a\s+lot|a\s+little|a\s+bit|(\d{1,2})(?:\s+times?)?))?$", RegexOptions.IgnoreCase)]
    private static partial Regex ZoomRegex();

    [GeneratedRegex(@"^scroll\s+(up|down|left|right)(?:\s+(once|twice|thrice|a\s+lot|a\s+little|a\s+bit|slowly|fast|(\d{1,2})(?:\s+(?:times?|ticks?|steps?))?))?$", RegexOptions.IgnoreCase)]
    private static partial Regex ScrollRegex();

    [GeneratedRegex(@"^(?:close|quit|exit)\s+(?:the\s+|background\s+)?([a-z0-9.\s]+?)(?:\s+app|\s+window|\s+program)?$", RegexOptions.IgnoreCase)]
    private static partial Regex CloseAppRegex();

    [GeneratedRegex(@"^(?:find|search)(?:\s+(?:in\s+page|on\s+page|on\s+this\s+page))?\s+for\s+(.+)$|^find\s+(?:in\s+page|on\s+page)\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex FindInPageRegex();

    [GeneratedRegex(@"^(?:type\s+out|type\s+this:?|type\s+the\s+paragraph:?|type\s+paragraph:?|insert\s+text:?|type)\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TypeCommandRegex();

    [GeneratedRegex(@"^write\s+([""'])(.+)\1(?:\s+and\s+(?:press|hit)\s+enter)?$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex QuotedWriteRegex();

    [GeneratedRegex(@"^(?:move\s+(?:the\s+)?(?:cursor|mouse|pointer)\s+(?:to|onto|over)|hover(?:\s+over)?|point\s+(?:at|to))\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex MoveToRegex();

    [GeneratedRegex(@"^(double[\s-]click|right[\s-]click|click(?:\s+on)?|tap)\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ClickElementRegex();

    [GeneratedRegex(@"^(?:press|hit|send|use)?\s*(?:the\s+)?(?:key\s+)?([a-z0-9+\-_\s\.]+?)(?:\s+key)?(?:\s+(once|twice|thrice|(\d{1,2})\s+times?))?$", RegexOptions.IgnoreCase)]
    private static partial Regex KeyCommandRegex();

    [GeneratedRegex(@"^volume\s+(up|down)(?:\s+(once|twice|thrice|a\s+lot|a\s+little|a\s+bit|(\d{1,2})(?:\s+(?:times?|steps?))?))?$", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeRegex();

    [GeneratedRegex(@"^(?:increase|raise|turn\s+up)\s+(?:the\s+)?volume(?:\s+(a\s+lot|a\s+little|(\d{1,2})))?$", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeUpAltRegex();

    [GeneratedRegex(@"^(?:decrease|lower|turn\s+down)\s+(?:the\s+)?volume(?:\s+(a\s+lot|a\s+little|(\d{1,2})))?$", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeDownAltRegex();

    [GeneratedRegex(@"\s+and\s+(?:press\s+enter|hit\s+enter|enter|submit)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingEnterRegex();

    private static readonly Dictionary<string, InstantCommandSpec> CustomAliases = new(StringComparer.OrdinalIgnoreCase);

    public static void RegisterAlias(string phrase, InstantCommandSpec command)
    {
        if (string.IsNullOrWhiteSpace(phrase)) return;
        lock (CustomAliases) CustomAliases[phrase.Trim().ToLowerInvariant()] = command;
    }

    public static void ClearCustomAliases()
    {
        lock (CustomAliases) CustomAliases.Clear();
    }

    public static bool TryParse(string prompt, string? activeProcess, out InstantCommandSpec? spec)
    {
        spec = null;
        if (string.IsNullOrWhiteSpace(prompt)) return false;

        string trimmed = prompt.Trim();
        string normFast = trimmed.ToLowerInvariant().TrimEnd('.', '!', '?', ',').Trim();
        lock (CustomAliases)
        {
            if (CustomAliases.TryGetValue(normFast, out InstantCommandSpec? aliasSpec))
            {
                spec = aliasSpec;
                return true;
            }
        }
        // Keep exact inner casing/punctuation for typing literal paragraphs!
        string cleanedRaw = LeadingPoliteRegex().Replace(trimmed, "").Trim();
        cleanedRaw = cleanedRaw.TrimEnd();

        // 1. Literal typing / paragraph insertion (checked BEFORE conjunction rejection so natural paragraphs containing "and"/"then"/"," work!)
        if (TryParseTypeCommand(cleanedRaw, out spec))
            return true;

        // 1a. Remove / clear all on-screen labels & overlays (0 LLM tokens!)
        if (LabelOverlayManager.IsClearAllLabelsCommand(cleanedRaw))
        {
            spec = new("clear_labels", "Cleared all labels", "LABEL");
            return true;
        }

        // Strip trailing punctuation/politeness for structured desktop commands
        string norm = cleanedRaw.TrimEnd('.', '!', '?', ',').Trim();
        norm = TrailingPoliteRegex().Replace(norm, "").Trim().TrimEnd('.', '!', '?', ',').Trim();
        if (norm.Length == 0 || norm.Length > 120) return false;
        string g = norm.ToLowerInvariant();

        // Compound multi-step prompts must always go to the planner!
        if (g.Contains(" then ") || g.Contains(", then ") ||
            (g.Contains(" and ") && !g.EndsWith("and press enter", StringComparison.Ordinal) &&
             !g.EndsWith("and hit enter", StringComparison.Ordinal) &&
             !g.EndsWith("and enter", StringComparison.Ordinal)))
            return false;

        string proc = (activeProcess ?? "").Trim().ToLowerInvariant();
        bool isBrowser = CdpBridge.IsBrowserProcess(proc);

        // 1b. Bilingual / Hinglish zero-LLM desktop commands (volume, brightness, open app, snap, tabs, media)
        if (TryParseBilingualAlias(norm, g, out spec))
            return true;

        // 2. Tabs & browser navigation
        if (TryParseTabOrNav(g, isBrowser, out spec))
            return true;

        // 3. Zoom & View
        if (TryParseZoomOrView(norm, g, out spec))
            return true;

        // 4. Smooth scrolling & page navigation
        if (TryParseScroll(g, out spec))
            return true;

        // 5. Media & System controls
        if (TryParseMediaOrSystem(g, out spec))
            return true;

        // 6. Editing & clipboard shortcuts
        if (TryParseEditing(g, out spec))
            return true;

        // 7. Instant Codex cursor glide to a named UI element ("move cursor to Sign in", "hover Settings")
        Match moveMatch = MoveToRegex().Match(norm);
        if (moveMatch.Success)
        {
            string target = CleanElementPhrase(moveMatch.Groups[1].Value);
            if (target.Length is >= 1 and <= 60 && !IsSpatialOnlyTarget(target))
            {
                spec = new("move_to", $"Moved cursor to {target}", "CURSOR", Text: target);
                return true;
            }
        }

        // 8. High-confidence direct UIA element click ("click the Submit button", "double click Documents")
        Match clickMatch = ClickElementRegex().Match(norm);
        if (clickMatch.Success)
        {
            string verb = clickMatch.Groups[1].Value.ToLowerInvariant();
            string target = CleanElementPhrase(clickMatch.Groups[2].Value);
            if (target.Length is >= 1 and <= 50 && !IsAmbiguousClickTarget(target))
            {
                bool dbl = verb.StartsWith("double", StringComparison.Ordinal);
                string btn = verb.StartsWith("right", StringComparison.Ordinal) ? "right" : "left";
                string verbLabel = dbl ? "Double-clicked" : btn == "right" ? "Right-clicked" : "Clicked";
                spec = new("click_element", $"{verbLabel} {target}", "CLICK", Text: target, DoubleClick: dbl, Button: btn);
                return true;
            }
        }

        // 9. Switch to / open known website, direct URL, or web search (zero-LLM!)
        if (TryParseOpenOrFocus(norm, g, out spec))
            return true;

        // 10. Fast single keys, arrow repeats, function keys & literal hotkey combos ("press ctrl+shift+p", "down 4 times")
        if (TryParseFastKey(g, out spec))
            return true;

        return false;
    }

    private static bool TryParseBilingualAlias(string norm, string g, out InstantCommandSpec? spec)
    {
        spec = null;
        switch (g)
        {
            // Volume / Mute (English + Hinglish)
            case "awaaz badhao" or "awaz badhao" or "volume badhao" or "sound badhao" or "awaaz tej karo" or "awaz tej karo" or "louder":
                spec = new("hotkey_repeat", "Volume up ×3", "MEDIA", Keys: "volume_up", Count: 3); return true;
            case "awaaz kam karo" or "awaz kam karo" or "volume kam karo" or "sound kam karo" or "awaaz dheemi karo" or "quieter":
                spec = new("hotkey_repeat", "Volume down ×3", "MEDIA", Keys: "volume_down", Count: 3); return true;
            case "awaaz band karo" or "awaz band karo" or "mute karo" or "awaaz chalu karo" or "awaz chalu karo" or "unmute karo":
                spec = new("hotkey", "Toggled system mute", "MEDIA", Keys: "volume_mute"); return true;

            // Brightness (English + Hinglish via WMI on laptops)
            case "brightness up" or "increase brightness" or "brightness badhao" or "roshni badhao" or "light badhao" or "screen bright karo":
                spec = new("brightness", "Brightness +10%", "SYS", Direction: "up", Count: 10); return true;
            case "brightness down" or "decrease brightness" or "brightness kam karo" or "roshni kam karo" or "light kam karo" or "screen dim karo":
                spec = new("brightness", "Brightness -10%", "SYS", Direction: "down", Count: 10); return true;

            // Window snap / system (English + Hinglish)
            case "desktop dikhao" or "desktop pe jao" or "sab minimize karo":
                spec = new("hotkey", "Toggled desktop", "SYS", Keys: "win+d"); return true;
            case "screenshot lo" or "screen shot lo" or "snip karo":
                spec = new("hotkey", "Opened screen snip", "SYS", Keys: "win+shift+s"); return true;
            case "lock karo" or "screen lock karo" or "pc lock karo":
                spec = new("hotkey", "Locked screen", "SYS", Keys: "win+l"); return true;
            case "task manager kholo":
                spec = new("hotkey", "Opened Task Manager", "SYS", Keys: "ctrl+shift+esc"); return true;
            case "snap left" or "window left" or "left side karo" or "baye taraf" or "left half karo":
                spec = new("hotkey", "Snapped window left", "WIN", Keys: "win+left"); return true;
            case "snap right" or "window right" or "right side karo" or "daye taraf" or "right half karo":
                spec = new("hotkey", "Snapped window right", "WIN", Keys: "win+right"); return true;
            case "maximize karo" or "bada karo" or "full window karo":
                spec = new("hotkey", "Maximized window", "WIN", Keys: "win+up"); return true;
            case "minimize karo" or "chhota karo":
                spec = new("hotkey", "Minimized window", "WIN", Keys: "win+down"); return true;

            // Browser tabs & navigation (Hinglish)
            case "nayi tab" or "naya tab" or "new tab kholo" or "nayi tab kholo":
                spec = new("hotkey", "New tab", "TAB", Keys: "ctrl+t"); return true;
            case "tab band karo" or "ye tab band karo":
                spec = new("hotkey", "Closed tab", "TAB", Keys: "ctrl+w"); return true;
            case "agli tab" or "next tab kholo":
                spec = new("hotkey", "Next tab", "TAB", Keys: "ctrl+tab"); return true;
            case "pichli tab" or "piche wali tab":
                spec = new("hotkey", "Previous tab", "TAB", Keys: "ctrl+shift+tab"); return true;
            case "refresh karo" or "reload karo":
                spec = new("hotkey", "Refreshed page", "NAV", Keys: "f5"); return true;
            case "wapas jao" or "peeche jao" or "piche jao":
                spec = new("hotkey", "Went back", "NAV", Keys: "alt+left"); return true;
            case "neeche scroll karo" or "niche scroll karo" or "neeche karo" or "niche karo":
                spec = new("scroll", "Scrolled down (6)", "SCROLL", Direction: "down", Count: 6); return true;
            case "upar scroll karo" or "upar karo":
                spec = new("scroll", "Scrolled up (6)", "SCROLL", Direction: "up", Count: 6); return true;
            case "save karo":
                spec = new("hotkey", "Saved", "KEY", Keys: "ctrl+s"); return true;
            case "copy karo":
                spec = new("hotkey", "Copied", "KEY", Keys: "ctrl+c"); return true;
            case "paste karo":
                spec = new("hotkey", "Pasted", "KEY", Keys: "ctrl+v"); return true;
            case "undo karo":
                spec = new("hotkey", "Undid", "KEY", Keys: "ctrl+z"); return true;
            case "redo karo":
                spec = new("hotkey", "Redid", "KEY", Keys: "ctrl+y"); return true;
        }

        // Hinglish app launch: "<app> kholo" / "<app> open karo"
        if (g.EndsWith(" kholo", StringComparison.Ordinal) || g.EndsWith(" open karo", StringComparison.Ordinal))
        {
            string app = g.EndsWith(" open karo", StringComparison.Ordinal) ? g[..^10].Trim() : g[..^6].Trim();
            if (OsFastPath.IsKnownLaunchableAlias(app))
            {
                spec = new("open_app", $"Opening {app}", "APP", Text: app);
                return true;
            }
        }
        return false;
    }

    private static bool TryParseTypeCommand(string cleanedRaw, out InstantCommandSpec? spec)
    {
        spec = null;
        string lower = cleanedRaw.ToLowerInvariant();

        // Guard against targeting a named field or asking the AI to compose/chain actions!
        if (lower.StartsWith("type into ", StringComparison.Ordinal) ||
            lower.StartsWith("type in ", StringComparison.Ordinal) ||
            lower.StartsWith("type a ", StringComparison.Ordinal) ||
            lower.StartsWith("type an ", StringComparison.Ordinal) ||
            lower.StartsWith("type me ", StringComparison.Ordinal) ||
            lower.StartsWith("type about ", StringComparison.Ordinal) ||
            lower.StartsWith("type code", StringComparison.Ordinal) ||
            lower.StartsWith("write a ", StringComparison.Ordinal) ||
            lower.StartsWith("write an ", StringComparison.Ordinal) ||
            lower.StartsWith("write me ", StringComparison.Ordinal) ||
            lower.StartsWith("write about ", StringComparison.Ordinal) ||
            lower.StartsWith("write code", StringComparison.Ordinal))
            return false;

        string? body = null;
        bool pressEnter = false;

        Match qw = QuotedWriteRegex().Match(cleanedRaw);
        if (qw.Success)
        {
            body = qw.Groups[2].Value;
            pressEnter = TrailingEnterRegex().IsMatch(cleanedRaw);
        }
        else
        {
            Match tm = TypeCommandRegex().Match(cleanedRaw);
            if (!tm.Success) return false;
            body = tm.Groups[1].Value.Trim();
            // Reject "type the letter X in..."? No, literal typing is fine unless it starts with "into " / "in the "
            string bl = body.ToLowerInvariant();
            if (TrailingEnterRegex().IsMatch(body))
            {
                pressEnter = true;
                body = TrailingEnterRegex().Replace(body, "").Trim();
            }
            bl = body.ToLowerInvariant();
            if (bl.StartsWith("into ", StringComparison.Ordinal) ||
                bl.StartsWith("in the ", StringComparison.Ordinal) ||
                bl is "a paragraph" or "some text" or "something" or "this" or "text" ||
                bl.Contains(", then ", StringComparison.Ordinal) ||
                bl.Contains(" and then ", StringComparison.Ordinal) ||
                bl.Contains(" and start ", StringComparison.Ordinal) ||
                bl.Contains(" and click ", StringComparison.Ordinal) ||
                bl.Contains(" and open ", StringComparison.Ordinal) ||
                bl.Contains(" and save ", StringComparison.Ordinal) ||
                bl.Contains(" in notepad", StringComparison.Ordinal) ||
                bl.Contains(" in word", StringComparison.Ordinal))
                return false;
            // Strip matching surrounding quotes while keeping internal text intact
            if (body.Length >= 2 &&
                ((body[0] == '"' && body[^1] == '"') || (body[0] == '\'' && body[^1] == '\'')))
                body = body[1..^1];
            else
                body = TrailingPoliteRegex().Replace(body, "").Trim();
        }

        if (string.IsNullOrEmpty(body) || body.Length > 8000) return false;
        string preview = body.Length <= 40 ? body : body[..39] + "…";
        spec = new("type", $"Typed \"{preview}\"{(pressEnter ? " + Enter" : "")}", "TYPE", Text: body, PressEnter: pressEnter);
        return true;
    }

    private static bool TryParseTabOrNav(string g, bool isBrowser, out InstantCommandSpec? spec)
    {
        spec = null;
        switch (g)
        {
            case "next tab" or "open next tab" or "open the next tab" or "go to next tab" or "go to the next tab" or "switch tab" or "switch to next tab" or "right tab":
                spec = new("hotkey", "Next tab", "TAB", Keys: "ctrl+tab"); return true;
            case "previous tab" or "prev tab" or "last tab" or "left tab" or "open previous tab" or "go to previous tab" or "switch to previous tab" or "previous":
                spec = new("hotkey", "Previous tab", "TAB", Keys: "ctrl+shift+tab"); return true;
            case "new tab" or "open new tab" or "open a new tab" or "create tab" or "create new tab":
                spec = new("hotkey", "New tab", "TAB", Keys: "ctrl+t"); return true;
            case "close tab" or "close this tab" or "close current tab" or "close the tab":
                spec = new("hotkey", "Closed tab", "TAB", Keys: "ctrl+w"); return true;
            case "reopen tab" or "reopen closed tab" or "reopen last tab" or "restore tab" or "undo close tab":
                spec = new("hotkey", "Reopened tab", "TAB", Keys: "ctrl+shift+t"); return true;
            case "address bar" or "focus address bar" or "url bar" or "focus url" or "go to address bar":
                spec = new("hotkey", "Focused address bar", "NAV", Keys: "ctrl+l"); return true;
            case "new incognito" or "incognito" or "incognito tab" or "incognito window" or "new incognito window" or "private window":
                spec = new("hotkey", "New incognito window", "TAB", Keys: "ctrl+shift+n"); return true;
            case "new window" or "open new window":
                spec = new("hotkey", "New window", "WIN", Keys: "ctrl+n"); return true;
            case "close window" or "close this window" or "close current window" or "close this" or "close it" or "close this app" or "close the window":
                spec = new("close_hwnd", "Closed active window", "WIN"); return true;
            case "switch window" or "next window" or "previous window" or "switch app" or "next app" or "alt tab":
                spec = new("hotkey", "Switched window", "WIN", Keys: "alt+tab"); return true;
            case "hard refresh" or "force refresh" or "force reload" or "hard reload":
                spec = new("hotkey", "Hard refreshed", "NAV", Keys: "ctrl+shift+r"); return true;
            case "refresh" or "reload" or "refresh page" or "reload page" or "reload tab" or "refresh tab":
                spec = new("hotkey", "Refreshed page", "NAV", Keys: "f5"); return true;
            case "go back" or "back" or "navigate back" or "previous page":
                spec = new("hotkey", "Went back", "NAV", Keys: "alt+left"); return true;
            case "go forward" or "forward" or "navigate forward" or "next page":
                spec = new("hotkey", "Went forward", "NAV", Keys: "alt+right"); return true;
            case "downloads" or "open downloads" or "show downloads" when isBrowser:
                spec = new("hotkey", "Opened Downloads", "TAB", Keys: "ctrl+j"); return true;
            case "history" or "open history" or "show history" or "browser history" when isBrowser:
                spec = new("hotkey", "Opened History", "TAB", Keys: "ctrl+h"); return true;
            case "bookmarks" or "toggle bookmarks" or "show bookmarks" or "bookmarks bar" when isBrowser:
                spec = new("hotkey", "Toggled Bookmarks bar", "TAB", Keys: "ctrl+shift+b"); return true;
            case "bookmark this" or "bookmark page" or "add bookmark" when isBrowser:
                spec = new("hotkey", "Opened bookmark dialog", "TAB", Keys: "ctrl+d"); return true;
            case "dev tools" or "devtools" or "open dev tools" or "open devtools" or "inspect element" when isBrowser:
                spec = new("hotkey", "Toggled DevTools", "KEY", Keys: "ctrl+shift+i"); return true;
            case "first tab" or "1st tab":
                spec = new("hotkey", "Tab 1", "TAB", Keys: "ctrl+1"); return true;
            case "second tab" or "2nd tab":
                spec = new("hotkey", "Tab 2", "TAB", Keys: "ctrl+2"); return true;
            case "third tab" or "3rd tab":
                spec = new("hotkey", "Tab 3", "TAB", Keys: "ctrl+3"); return true;
            case "fourth tab" or "4th tab":
                spec = new("hotkey", "Tab 4", "TAB", Keys: "ctrl+4"); return true;
            case "fifth tab" or "5th tab":
                spec = new("hotkey", "Tab 5", "TAB", Keys: "ctrl+5"); return true;
            case "sixth tab" or "6th tab":
                spec = new("hotkey", "Tab 6", "TAB", Keys: "ctrl+6"); return true;
            case "seventh tab" or "7th tab":
                spec = new("hotkey", "Tab 7", "TAB", Keys: "ctrl+7"); return true;
            case "eighth tab" or "8th tab":
                spec = new("hotkey", "Tab 8", "TAB", Keys: "ctrl+8"); return true;
            case "ninth tab" or "9th tab" or "end tab" or "rightmost tab" or "final tab":
                spec = new("hotkey", "Last tab", "TAB", Keys: "ctrl+9"); return true;
            case "duplicate tab" or "clone tab":
                spec = new("duplicate_tab", "Duplicated tab", "TAB"); return true;
        }

        Match tClose = TabTitleCloseRegex().Match(g);
        if (tClose.Success)
        {
            string tq = tClose.Groups[1].Value.Trim();
            if (tq.Length is >= 2 and <= 50 && tq is not ("this" or "current" or "the" or "last" or "next" or "previous" or "prev" or "all" or "closed"))
            {
                spec = new("close_tab_title", $"Closed \"{tq}\" tab", "TAB", Text: tq);
                return true;
            }
        }

        Match tTitle = TabTitleSwitchRegex().Match(g);
        if (tTitle.Success)
        {
            string tq = (tTitle.Groups[1].Success ? tTitle.Groups[1].Value : tTitle.Groups[2].Value).Trim();
            if (tq.Length is >= 2 and <= 50 &&
                !int.TryParse(tq, out _) &&
                !tq.StartsWith("number ", StringComparison.Ordinal) &&
                tq is not ("next" or "previous" or "prev" or "new" or "this" or "current" or "last" or "first" or "second" or "third" or "fourth" or "fifth" or "sixth" or "seventh" or "eighth" or "ninth" or "end" or "rightmost" or "final" or "left" or "right" or "incognito" or "closed" or "browser"))
            {
                spec = new("switch_tab_title", $"Switched to \"{tq}\" tab", "TAB", Text: tq);
                return true;
            }
        }

        Match cm = CloseAppRegex().Match(g);
        if (cm.Success)
        {
            string target = cm.Groups[1].Value.Trim();
            if (target.Length is >= 2 and <= 40 &&
                target is not ("tab" or "this tab" or "current tab" or "the tab" or "all" or "everything" or
                    "windows" or "all windows" or "tabs" or "all tabs" or "this" or "it" or "window" or
                    "this window" or "current window" or "this app" or "app" or "call" or "the call" or
                    "this call" or "program" or "menu" or "popup" or "dialog" or "panel" or "sidebar" or
                    "notification" or "notifications" or "file" or "document" or "page" or "modal" or "chat" or
                    "pane" or "folder") &&
                !target.Contains(" and ", StringComparison.OrdinalIgnoreCase) &&
                !target.Contains(',', StringComparison.Ordinal))
            {
                spec = new("close_app", $"Closed {target}", "WIN", Text: target);
                return true;
            }
        }

        Match tm = TabNumberRegex().Match(g);
        if (tm.Success)
        {
            string n = tm.Groups[1].Value;
            spec = new("hotkey", $"Switched to tab {n}", "TAB", Keys: $"ctrl+{n}");
            return true;
        }
        return false;
    }

    private static bool TryParseZoomOrView(string norm, string g, out InstantCommandSpec? spec)
    {
        spec = null;
        Match zm = ZoomRegex().Match(g);
        if (zm.Success)
        {
            bool zoomIn = zm.Groups[1].Value.Equals("in", StringComparison.OrdinalIgnoreCase);
            int count = ParseRepeatCount(zm.Groups[2].Value, zm.Groups[3].Value, defaultCount: 1, lotCount: 3, maxCount: 10);
            spec = new("hotkey_repeat", zoomIn ? $"Zoomed in{(count > 1 ? $" ×{count}" : "")}" : $"Zoomed out{(count > 1 ? $" ×{count}" : "")}",
                "ZOOM", Keys: zoomIn ? "ctrl+plus" : "ctrl+minus", Count: count);
            return true;
        }
        switch (g)
        {
            case "bigger text" or "increase zoom" or "make it bigger":
                spec = new("hotkey", "Zoomed in", "ZOOM", Keys: "ctrl+plus"); return true;
            case "smaller text" or "decrease zoom" or "make it smaller":
                spec = new("hotkey", "Zoomed out", "ZOOM", Keys: "ctrl+minus"); return true;
            case "reset zoom" or "normal zoom" or "default zoom" or "zoom reset" or "zoom 100%" or "zoom 100" or "actual size":
                spec = new("hotkey", "Reset zoom (100%)", "ZOOM", Keys: "ctrl+0"); return true;
            case "fullscreen" or "full screen" or "toggle fullscreen" or "toggle full screen" or "enter fullscreen" or "exit fullscreen" or "leave fullscreen":
                spec = new("hotkey", "Toggled fullscreen", "VIEW", Keys: "f11"); return true;
            case "find" or "find in page" or "search page" or "search in page":
                spec = new("hotkey", "Opened Find", "KEY", Keys: "ctrl+f"); return true;
            case "print" or "print page" or "print this":
                spec = new("hotkey", "Opened Print", "KEY", Keys: "ctrl+p"); return true;
        }

        Match fm = FindInPageRegex().Match(norm);
        if (fm.Success)
        {
            string q = (fm.Groups[1].Success ? fm.Groups[1].Value : fm.Groups[2].Value).Trim().Trim('"');
            if (q.Length is >= 1 and <= 120)
            {
                spec = new("hotkey_then_text", $"Find \"{q}\"", "FIND", Keys: "ctrl+f", Text: q, PressEnter: true);
                return true;
            }
        }
        return false;
    }

    private static bool TryParseScroll(string g, out InstantCommandSpec? spec)
    {
        spec = null;
        switch (g)
        {
            case "scroll to top" or "scroll top" or "go to top" or "jump to top" or "top of page":
                spec = new("hotkey", "Scrolled to top", "SCROLL", Keys: "ctrl+home"); return true;
            case "scroll to bottom" or "scroll bottom" or "go to bottom" or "jump to bottom" or "bottom of page":
                spec = new("hotkey", "Scrolled to bottom", "SCROLL", Keys: "ctrl+end"); return true;
            case "page down" or "next page down":
                spec = new("hotkey", "Page down", "SCROLL", Keys: "pagedown"); return true;
            case "page up" or "previous page up":
                spec = new("hotkey", "Page up", "SCROLL", Keys: "pageup"); return true;
        }

        Match sm = ScrollRegex().Match(g);
        if (sm.Success)
        {
            string dir = sm.Groups[1].Value.ToLowerInvariant();
            int ticks = ParseRepeatCount(sm.Groups[2].Value, sm.Groups[3].Value, defaultCount: 6, lotCount: 12, maxCount: 24,
                littleCount: 3, fastCount: 10);
            spec = new("scroll", $"Scrolled {dir} ({ticks})", "SCROLL", Direction: dir, Count: ticks);
            return true;
        }
        return false;
    }

    private static bool TryParseMediaOrSystem(string g, out InstantCommandSpec? spec)
    {
        spec = null;
        switch (g)
        {
            case "mute" or "unmute" or "mute audio" or "mute sound" or "mute volume" or "mute pc" or "unmute audio" or "unmute sound" or "unmute volume" or "toggle sound":
                spec = new("hotkey", "Toggled system mute", "MEDIA", Keys: "volume_mute"); return true;
            case "next track" or "next song" or "skip song" or "skip track":
                spec = new("hotkey", "Next track", "MEDIA", Keys: "media_next"); return true;
            case "previous track" or "previous song" or "prev track" or "last song":
                spec = new("hotkey", "Previous track", "MEDIA", Keys: "media_prev"); return true;
            case "pause music" or "resume music" or "play music" or "toggle music" or "play pause music":
                spec = new("hotkey", "Play / Pause media", "MEDIA", Keys: "media_play_pause"); return true;
            case "play" or "pause" or "play pause" or "pause video" or "resume video" or "play video":
                spec = new("hotkey", "Play / Pause", "MEDIA", Keys: "space"); return true;
            case "show desktop" or "go to desktop" or "hide all windows" or "minimize all" or "minimize all windows":
                spec = new("hotkey", "Toggled desktop", "SYS", Keys: "win+d"); return true;
            case "restore all" or "restore all windows" or "unminimize all":
                spec = new("hotkey", "Restored all windows", "WIN", Keys: "win+shift+m"); return true;
            case "task view" or "show all windows" or "show open windows" or "show windows":
                spec = new("hotkey", "Opened Task View", "WIN", Keys: "win+tab"); return true;
            case "next desktop" or "right desktop" or "switch desktop right" or "next virtual desktop":
                spec = new("hotkey", "Next virtual desktop", "WIN", Keys: "ctrl+win+right"); return true;
            case "previous desktop" or "prev desktop" or "left desktop" or "switch desktop left" or "previous virtual desktop":
                spec = new("hotkey", "Previous virtual desktop", "WIN", Keys: "ctrl+win+left"); return true;
            case "new desktop" or "new virtual desktop" or "create virtual desktop":
                spec = new("hotkey", "Created virtual desktop", "WIN", Keys: "ctrl+win+d"); return true;
            case "close desktop" or "close virtual desktop":
                spec = new("hotkey", "Closed virtual desktop", "WIN", Keys: "ctrl+win+f4"); return true;
            case "notification center" or "open notifications" or "show notifications":
                spec = new("hotkey", "Opened notifications", "SYS", Keys: "win+n"); return true;
            case "quick settings" or "open quick settings" or "action center":
                spec = new("hotkey", "Opened Quick Settings", "SYS", Keys: "win+a"); return true;
            case "open run" or "run dialog":
                spec = new("hotkey", "Opened Run dialog", "SYS", Keys: "win+r"); return true;
            case "emoji picker" or "open emojis" or "open emoji picker":
                spec = new("hotkey", "Opened emoji picker", "SYS", Keys: "win+."); return true;
            case "clipboard history" or "open clipboard" or "show clipboard":
                spec = new("hotkey", "Opened clipboard history", "SYS", Keys: "win+v"); return true;
            case "take screenshot" or "snip screen" or "screenshot tool" or "snipping tool":
                spec = new("hotkey", "Opened screen snip", "SYS", Keys: "win+shift+s"); return true;
            case "task manager" or "open task manager":
                spec = new("hotkey", "Opened Task Manager", "SYS", Keys: "ctrl+shift+esc"); return true;
            case "lock screen" or "lock pc" or "lock computer":
                spec = new("hotkey", "Locked screen", "SYS", Keys: "win+l"); return true;
        }

        Match vm = VolumeRegex().Match(g);
        if (vm.Success)
        {
            bool up = vm.Groups[1].Value.Equals("up", StringComparison.OrdinalIgnoreCase);
            int count = ParseRepeatCount(vm.Groups[2].Value, vm.Groups[3].Value, defaultCount: 3, lotCount: 8, maxCount: 15, littleCount: 1);
            spec = new("hotkey_repeat", $"Volume {(up ? "up" : "down")} ×{count}", "MEDIA", Keys: up ? "volume_up" : "volume_down", Count: count);
            return true;
        }
        Match vu = VolumeUpAltRegex().Match(g);
        if (vu.Success)
        {
            int count = ParseRepeatCount(vu.Groups[1].Value, vu.Groups[2].Value, defaultCount: 3, lotCount: 8, maxCount: 15, littleCount: 1);
            spec = new("hotkey_repeat", $"Volume up ×{count}", "MEDIA", Keys: "volume_up", Count: count);
            return true;
        }
        Match vd = VolumeDownAltRegex().Match(g);
        if (vd.Success)
        {
            int count = ParseRepeatCount(vd.Groups[1].Value, vd.Groups[2].Value, defaultCount: 3, lotCount: 8, maxCount: 15, littleCount: 1);
            spec = new("hotkey_repeat", $"Volume down ×{count}", "MEDIA", Keys: "volume_down", Count: count);
            return true;
        }
        return false;
    }

    private static bool TryParseEditing(string g, out InstantCommandSpec? spec)
    {
        spec = null;
        switch (g)
        {
            case "copy" or "copy that" or "copy this" or "copy selection":
                spec = new("hotkey", "Copied", "KEY", Keys: "ctrl+c"); return true;
            case "paste" or "paste that" or "paste it" or "paste here":
                spec = new("hotkey", "Pasted", "KEY", Keys: "ctrl+v"); return true;
            case "cut" or "cut that" or "cut this" or "cut selection":
                spec = new("hotkey", "Cut", "KEY", Keys: "ctrl+x"); return true;
            case "select all":
                spec = new("hotkey", "Selected all", "KEY", Keys: "ctrl+a"); return true;
            case "undo" or "undo that" or "undo it":
                spec = new("hotkey", "Undid", "KEY", Keys: "ctrl+z"); return true;
            case "redo" or "redo that" or "redo it":
                spec = new("hotkey", "Redid", "KEY", Keys: "ctrl+y"); return true;
            case "save" or "save this" or "save it" or "save file":
                spec = new("hotkey", "Saved", "KEY", Keys: "ctrl+s"); return true;
            case "new line" or "insert line break":
                spec = new("hotkey", "Inserted new line", "KEY", Keys: "shift+enter"); return true;
            case "next field":
                spec = new("hotkey", "Next field", "KEY", Keys: "tab"); return true;
            case "previous field" or "prev field":
                spec = new("hotkey", "Previous field", "KEY", Keys: "shift+tab"); return true;
            case "delete word" or "remove word":
                spec = new("hotkey", "Deleted word", "KEY", Keys: "ctrl+backspace"); return true;
            case "start of line" or "beginning of line":
                spec = new("hotkey", "Start of line", "KEY", Keys: "home"); return true;
            case "end of line":
                spec = new("hotkey", "End of line", "KEY", Keys: "end"); return true;
        }
        return false;
    }

    private static bool TryParseOpenOrFocus(string norm, string g, out InstantCommandSpec? spec)
    {
        spec = null;

        // Direct web search without LLM: "search google for ...", "search youtube for ..."
        Match sm = WebSearchDirectRegex().Match(norm);
        if (sm.Success)
        {
            string engine = sm.Groups[1].Success ? sm.Groups[1].Value.ToLowerInvariant()
                : norm.StartsWith("youtube", StringComparison.OrdinalIgnoreCase) ? "youtube" : "google";
            string query = sm.Groups[2].Value.Trim().Trim('"');
            if (query.Length is >= 2 and <= 120)
            {
                string enc = Uri.EscapeDataString(query);
                string url = engine switch
                {
                    "youtube" => $"https://www.youtube.com/results?search_query={enc}",
                    "bing" => $"https://www.bing.com/search?q={enc}",
                    "duckduckgo" => $"https://duckduckgo.com/?q={enc}",
                    "reddit" => $"https://www.reddit.com/search/?q={enc}",
                    "github" => $"https://github.com/search?q={enc}",
                    "wikipedia" => $"https://en.wikipedia.org/wiki/Special:Search?search={enc}",
                    _ => $"https://www.google.com/search?q={enc}",
                };
                spec = new("open_url", $"Searched {engine} for \"{query}\"", "WEB", Text: url);
                return true;
            }
        }

        // Pure site/URL open without LLM ("open youtube", "go to linkedin", "visit github.com")
        Match om = OpenTargetRegex().Match(norm);
        if (om.Success)
        {
            string rawTarget = om.Groups[1].Value.Trim().TrimEnd('.', ',', '!', '?');
            string tLow = rawTarget.ToLowerInvariant();
            if (tLow.StartsWith("http://", StringComparison.Ordinal) || tLow.StartsWith("https://", StringComparison.Ordinal))
            {
                spec = new("open_url", $"Opened {rawTarget}", "WEB", Text: rawTarget);
                return true;
            }
            if (IsKnownSiteName(tLow) || LooksLikeBareDomain(tLow))
            {
                string resolved = SmartHarness.ResolveSmartUrl(rawTarget);
                if (!string.IsNullOrWhiteSpace(resolved) && resolved.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    spec = new("open_url", $"Opened {rawTarget}", "WEB", Text: resolved);
                    return true;
                }
            }
            // Note: pure "open <known app>" (e.g. "open chrome") is handled directly as instant open/focus!
            if (norm.StartsWith("open ", StringComparison.OrdinalIgnoreCase) || norm.StartsWith("launch ", StringComparison.OrdinalIgnoreCase))
            {
                if (OsFastPath.IsKnownLaunchableAlias(tLow))
                {
                    spec = new("open_app", $"Opening {rawTarget}", "APP", Text: rawTarget);
                    return true;
                }
            }
        }

        // Switch to already-open window ("switch to chrome", "focus notepad", "bring up vs code", "back to edge")
        Match fm = FocusWindowRegex().Match(norm);
        if (fm.Success)
        {
            string wq = fm.Groups[1].Value.Trim();
            string wl = wq.ToLowerInvariant();
            if (wl.Length is >= 2 and <= 40 &&
                wl is not ("top" or "bottom" or "left" or "right" or "desktop" or "address bar" or "url bar" or "this" or "it" or "window" or "app" or "tab" or "page" or "previous" or "next" or "first" or "last" or "home" or "back" or "forward" or "me"))
            {
                spec = new("focus_window", $"Switched to {wq}", "WIN", Text: wq);
                return true;
            }
        }

        return false;
    }

    private static bool IsKnownSiteName(string s) => s is
        "youtube" or "gmail" or "github" or "google" or "google slides" or "google docs" or
        "google sheets" or "google drive" or "google calendar" or "chatgpt" or "reddit" or
        "wikipedia" or "instagram" or "linkedin" or "netflix" or "amazon" or "figma" or
        "canva" or "excalidraw" or "draw.io" or "drawio" or "notion" or "miro" or "twitter" or
        "x" or "discord" or "slack" or "spotify" or "stackoverflow" or "chess.com" or "lichess";

    private static bool LooksLikeBareDomain(string s) =>
        !s.Contains(' ') &&
        s.Contains('.') &&
        Regex.IsMatch(s, @"^[a-z0-9-]+(?:\.[a-z0-9-]+)*\.(?:com|org|net|io|dev|ai|co|in|edu|gov|app|me|tv|gg)(?:/\S*)?$", RegexOptions.IgnoreCase);

    private static bool TryParseFastKey(string g, out InstantCommandSpec? spec)
    {
        spec = null;
        // Require explicit key verb OR unambiguous special key / combo with '+' so ordinary prose never triggers keys!
        bool hasExplicitVerb = g.StartsWith("press ", StringComparison.Ordinal) ||
                               g.StartsWith("hit ", StringComparison.Ordinal) ||
                               g.StartsWith("send ", StringComparison.Ordinal) ||
                               g.StartsWith("use ", StringComparison.Ordinal);

        Match km = KeyCommandRegex().Match(g);
        if (!km.Success) return false;
        string rawKey = km.Groups[1].Value.Trim();
        int count = ParseRepeatCount(km.Groups[2].Value, km.Groups[3].Value, defaultCount: 1, lotCount: 5, maxCount: 20);

        // Normalize spoken modifiers like "control shift p" -> "ctrl+shift+p"
        string candidate = NormalizeSpokenCombo(rawKey);
        bool isCombo = candidate.Contains('+', StringComparison.Ordinal);
        bool isSafeBareSpecial = candidate is "enter" or "return" or "escape" or "esc" or "tab" or "space" or "backspace" or "delete"
            or "up" or "down" or "left" or "right" or "arrowup" or "arrowdown" or "arrowleft" or "arrowright"
            or "home" or "end" or "pageup" or "pagedown" or "pgup" or "pgdn"
            || (candidate.Length is 2 or 3 && candidate[0] == 'f' && int.TryParse(candidate[1..], out int fn) && fn is >= 1 and <= 12);

        if (!hasExplicitVerb && !isCombo && !isSafeBareSpecial)
            return false;

        // Avoid catching single-letter English words like "press a" only if no explicit verb (already guarded above)
        string[] parts = candidate.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || !parts.All(p => ActionActuator.TryMapKey(p, out _, out _)))
            return false;

        // Map arrow aliases cleanly
        string displayKey = candidate.ToUpperInvariant();
        if (count > 1)
            spec = new("hotkey_repeat", $"Pressed {displayKey} ×{count}", "KEY", Keys: candidate, Count: count);
        else
            spec = new("hotkey", $"Pressed {displayKey}", "KEY", Keys: candidate);
        return true;
    }

    internal static string NormalizeSpokenCombo(string raw)
    {
        string s = raw.Trim().ToLowerInvariant();
        s = s.Replace(" + ", "+", StringComparison.Ordinal).Replace(" plus ", "+", StringComparison.Ordinal);
        if (s.Contains('+', StringComparison.Ordinal))
        {
            string[] segs = s.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(MapSingleSpokenKey)
                .ToArray();
            return string.Join('+', segs);
        }

        string[] words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length >= 2)
        {
            bool startsWithModifier = words[0] is "ctrl" or "control" or "alt" or "shift" or "win" or "windows" or "meta" or "super" or "command";
            if (startsWithModifier)
                return string.Join('+', words.Select(MapSingleSpokenKey));
        }

        string compact = s.Replace(" ", "", StringComparison.Ordinal);
        return MapSingleSpokenKey(compact switch
        {
            "arrowup" or "uparrow" => "up",
            "arrowdown" or "downarrow" => "down",
            "arrowleft" or "leftarrow" => "left",
            "arrowright" or "rightarrow" => "right",
            _ => s,
        });
    }

    private static string MapSingleSpokenKey(string token) => token switch
    {
        "control" or "ctrl" => "ctrl",
        "windows" or "win" or "super" or "meta" or "command" => "win",
        "alt" or "option" => "alt",
        "shift" => "shift",
        "spacebar" or "space" => "space",
        "return" or "enter" => "enter",
        "esc" or "escape" => "escape",
        "del" or "delete" => "delete",
        "bs" or "backspace" => "backspace",
        "pgup" or "page up" or "pageup" => "pageup",
        "pgdn" or "page down" or "pagedown" => "pagedown",
        "equal" or "equals" => "plus",
        "hyphen" or "dash" => "minus",
        _ => token,
    };

    private static int ParseRepeatCount(string word, string digits, int defaultCount, int lotCount, int maxCount, int littleCount = 1, int fastCount = 10)
    {
        if (!string.IsNullOrEmpty(digits) && int.TryParse(digits, out int n))
            return Math.Clamp(n, 1, maxCount);
        return (word ?? "").Trim().ToLowerInvariant() switch
        {
            "once" => 1,
            "twice" => 2,
            "thrice" => 3,
            "a lot" => lotCount,
            "a little" or "a bit" or "slowly" => littleCount,
            "fast" => fastCount,
            _ => defaultCount,
        };
    }

    private static string CleanElementPhrase(string raw)
    {
        string s = raw.Trim().Trim('"', '\'', '.', '!', '?');
        if (s.StartsWith("the ", StringComparison.OrdinalIgnoreCase)) s = s[4..].Trim();
        return s;
    }

    private static bool IsSpatialOnlyTarget(string t)
    {
        string low = t.ToLowerInvariant();
        return low is "left" or "right" or "up" or "down" or "center" or "top" or "bottom"
            or "top left" or "top right" or "bottom left" or "bottom right" or "screen";
    }

    private static bool IsAmbiguousClickTarget(string t)
    {
        string low = t.ToLowerInvariant();
        return low is "it" or "that" or "this" or "there" or "here" or "something" or "anything"
            or "first one" or "second one" or "last one" or "next one" or "best one"
            || low.Contains(" or ", StringComparison.Ordinal)
            || low.StartsWith("where ", StringComparison.Ordinal);
    }

    public static SemanticElement? FindBestElement(SemanticSnapshot snap, string rawQuery, bool requireHighConfidence)
    {
        if (snap.Elements.Length == 0 || string.IsNullOrWhiteSpace(rawQuery)) return null;
        string q = rawQuery.Trim().ToLowerInvariant();
        if (q.StartsWith("the ", StringComparison.Ordinal)) q = q[4..].Trim();

        string? desiredRole = null;
        foreach (string roleSuffix in new[] { " button", " link", " tab", " icon", " menu item", " menu", " input", " field", " box", " checkbox" })
        {
            if (q.EndsWith(roleSuffix, StringComparison.Ordinal) && q.Length > roleSuffix.Length)
            {
                desiredRole = roleSuffix.Trim();
                q = q[..^roleSuffix.Length].Trim();
                break;
            }
        }
        if (q.Length == 0) return null;

        SemanticElement? best = null;
        int bestScore = 0;
        int secondScore = 0;

        foreach (SemanticElement el in snap.Elements)
        {
            if (el.Bounds.IsEmpty || string.IsNullOrWhiteSpace(el.Name)) continue;
            string name = el.Name.Trim().ToLowerInvariant();
            int score = 0;

            if (name == q) score = 100;
            else if (name.Split([' ', '-', '_', '/', ':'], StringSplitOptions.RemoveEmptyEntries).Contains(q)) score = 90;
            else if (name.StartsWith(q, StringComparison.Ordinal)) score = 86;
            else if (name.Contains(q, StringComparison.Ordinal))
                score = 72 + (int)Math.Round(14.0 * Math.Min(1.0, (double)q.Length / Math.Max(1, name.Length)));
            else continue;

            string roleLow = (el.Role ?? "").ToLowerInvariant();
            if (desiredRole is not null && roleLow.Contains(desiredRole.Split(' ')[0], StringComparison.Ordinal))
                score += 10;
            else if (roleLow is "button" or "hyperlink" or "link" or "tabitem" or "tab" or "menuitem" or "checkbox" or "edit")
                score += 4;

            if (score > bestScore)
            {
                secondScore = bestScore;
                bestScore = score;
                best = el;
            }
            else if (score > secondScore)
            {
                secondScore = score;
            }
        }

        if (best is null) return null;
        if (requireHighConfidence)
        {
            if (bestScore < 82) return null;
            // Ambiguous twin controls (e.g. two identical "Delete" buttons) safely fall back to AI planner!
            if (secondScore >= bestScore - 8 && bestScore < 100) return null;
            if (secondScore == bestScore) return null;
        }
        else
        {
            if (bestScore < 72) return null;
        }
        return best;
    }

    public static async Task<(bool Handled, AgentRunResult? Result, string? Badge)> TryExecuteAsync(
        string prompt,
        nint activeHwnd,
        UiaGroundingEngine uia,
        ActionActuator actuator,
        CancellationToken cancellation,
        Action? onClearLabels = null)
    {
        string proc = activeHwnd != 0 ? UiaGroundingEngine.GetProcessName(activeHwnd) : "";
        if (!TryParse(prompt, proc, out InstantCommandSpec? spec) || spec is null)
            return (false, null, null);

        if (spec.Kind == "clear_labels")
        {
            var clearSw = Stopwatch.StartNew();
            onClearLabels?.Invoke();
            return (true, MakeResult(prompt, proc, spec, clearSw.Elapsed.TotalMilliseconds), spec.Badge);
        }

        if (proc.Equals("Nothing", StringComparison.OrdinalIgnoreCase) &&
            spec.Kind is not ("focus_window" or "open_app" or "open_url" or "switch_tab_title" or "close_tab_title"))
            return (false, null, null);

        // Let the planned path resolve the target and present any required approval.
        if (spec.Kind == "click_element" || spec.PressEnter ||
            spec.Keys?.ToLowerInvariant().Split('+').Any(key => key.Trim() is "enter" or "return" or "del" or "delete") == true ||
            (spec.Kind is not ("focus_window" or "open_app" or "open_url") &&
             PrivacyRedactor.IsBankingOrCredentialContext(UiaGroundingEngine.GetWindowTitle(activeHwnd), proc)))
            return (false, null, null);

        var sw = Stopwatch.StartNew();
        if (spec.Kind is not ("close_app" or "focus_window" or "open_app" or "open_url" or "switch_tab_title" or "close_tab_title") &&
            activeHwnd != 0 && ElementRefTable.IsWindowAlive(activeHwnd))
        {
            bool raised = ActionActuator.FocusOwnerWindow(activeHwnd);
            if (raised) await Task.Delay(25, cancellation).ConfigureAwait(false);
        }

        switch (spec.Kind)
        {
            case "close_hwnd" when activeHwnd != 0 && ElementRefTable.IsWindowAlive(activeHwnd):
            {
                string title = UiaGroundingEngine.GetWindowTitle(activeHwnd);
                if (proc is "Explorer" or "explorer" && (title is "" or "Program Manager"))
                    return (false, null, null);
                var closer = new OsFastPath(Path.GetTempPath());
                ToolExecutionResult cr = closer.CloseWindow($"0x{activeHwnd:X}");
                if (!cr.Succeeded) return (false, null, null);
                var closedSpec = spec with { DisplaySummary = string.IsNullOrWhiteSpace(title) ? "Closed active window" : $"Closed \"{title}\"" };
                return (true, MakeResult(prompt, proc, closedSpec, sw.Elapsed.TotalMilliseconds), spec.Badge);
            }

            case "close_app" when !string.IsNullOrWhiteSpace(spec.Text):
            {
                var closer = new OsFastPath(Path.GetTempPath());
                ToolExecutionResult cr = closer.CloseWindow(spec.Text);
                if (!cr.Succeeded) return (false, null, null);
                var closedSpec = spec with { DisplaySummary = cr.Message.TrimEnd('.') };
                return (true, MakeResult(prompt, proc, closedSpec, sw.Elapsed.TotalMilliseconds), spec.Badge);
            }

            case "hotkey" when spec.Keys is not null:
                ActionActuator.WaitForModifiersReleased(60);
                if (!await actuator.SendHotkeyAsync(spec.Keys, cancellation).ConfigureAwait(false))
                    return (false, null, null);
                return (true, MakeResult(prompt, proc, spec, sw.Elapsed.TotalMilliseconds), spec.Badge);

            case "hotkey_repeat" when spec.Keys is not null:
                ActionActuator.WaitForModifiersReleased(60);
                for (int i = 0; i < spec.Count; i++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!await actuator.SendHotkeyAsync(spec.Keys, cancellation).ConfigureAwait(false))
                        return (false, null, null);
                    if (i + 1 < spec.Count) await Task.Delay(22, cancellation).ConfigureAwait(false);
                }
                return (true, MakeResult(prompt, proc, spec, sw.Elapsed.TotalMilliseconds), spec.Badge);

            case "hotkey_then_text" when spec.Keys is not null && spec.Text is not null:
                ActionActuator.WaitForModifiersReleased(60);
                if (!await actuator.SendHotkeyAsync(spec.Keys, cancellation).ConfigureAwait(false))
                    return (false, null, null);
                await Task.Delay(45, cancellation).ConfigureAwait(false);
                await actuator.TypeAsync(null, spec.Text, clearFirst: true, pressEnter: spec.PressEnter, forceHardware: true, cancellation).ConfigureAwait(false);
                return (true, MakeResult(prompt, proc, spec, sw.Elapsed.TotalMilliseconds), spec.Badge);

            case "scroll" when spec.Direction is not null:
                ToolExecutionResult sr = await actuator.ScrollAsync(null, spec.Direction, spec.Count, cancellation).ConfigureAwait(false);
                return sr.Succeeded
                    ? (true, MakeResult(prompt, proc, spec, sw.Elapsed.TotalMilliseconds), spec.Badge)
                    : (false, null, null);

            case "type" when spec.Text is not null:
                ToolExecutionResult tr = await actuator.TypeAsync(null, spec.Text, clearFirst: false, pressEnter: spec.PressEnter, forceHardware: true, cancellation).ConfigureAwait(false);
                return tr.Succeeded
                    ? (true, MakeResult(prompt, proc, spec, sw.Elapsed.TotalMilliseconds), spec.Badge)
                    : (false, null, null);

            case "move_to" when spec.Text is not null && activeHwnd != 0 && ElementRefTable.IsWindowAlive(activeHwnd):
            {
                SemanticSnapshot snap = uia.CaptureSnapshot(activeHwnd, resetRefs: false, maxNodes: 96);
                SemanticElement? el = FindBestElement(snap, spec.Text, requireHighConfidence: false);
                if (el is null) return (false, null, null);
                await actuator.MoveCursorAsync(el.Bounds.CenterX, el.Bounds.CenterY, cancellation, caption: el.Name).ConfigureAwait(false);
                var movedSpec = spec with { DisplaySummary = $"Moved cursor to \"{el.Name}\"" };
                return (true, MakeResult(prompt, proc, movedSpec, sw.Elapsed.TotalMilliseconds), spec.Badge);
            }

            case "click_element" when spec.Text is not null && activeHwnd != 0 && ElementRefTable.IsWindowAlive(activeHwnd):
            {
                SemanticSnapshot snap = uia.CaptureSnapshot(activeHwnd, resetRefs: false, maxNodes: 96);
                SemanticElement? el = FindBestElement(snap, spec.Text, requireHighConfidence: true);
                if (el is null) return (false, null, null);
                ToolExecutionResult cr = await actuator.ClickAsync(el.RefId, null, null, spec.Button ?? "left", spec.DoubleClick, forceHardware: false, cancellation).ConfigureAwait(false);
                if (!cr.Succeeded) return (false, null, null);
                var clickedSpec = spec with { DisplaySummary = $"{(spec.DoubleClick ? "Double-clicked" : spec.Button == "right" ? "Right-clicked" : "Clicked")} \"{el.Name}\"" };
                return (true, MakeResult(prompt, proc, clickedSpec, sw.Elapsed.TotalMilliseconds), spec.Badge);
            }

            case "open_app" when !string.IsNullOrWhiteSpace(spec.Text):
            {
                if (actuator.Posture != ExecutionPosture.Drive)
                    return (true, MakeResult(prompt, proc, spec with { DisplaySummary = $"[{actuator.Posture}] Would open {spec.Text}" }, sw.Elapsed.TotalMilliseconds), spec.Badge);
                var os = new OsFastPath(Path.GetTempPath());
                ToolExecutionResult lr = await os.LaunchAppAsync(spec.Text, cancellation).ConfigureAwait(false);
                return lr.Succeeded
                    ? (true, MakeResult(prompt, proc, spec with { DisplaySummary = lr.Message.TrimEnd('.') }, sw.Elapsed.TotalMilliseconds), spec.Badge)
                    : (false, null, null);
            }

            case "focus_window" when !string.IsNullOrWhiteSpace(spec.Text):
            {
                if (actuator.Posture != ExecutionPosture.Drive)
                    return (true, MakeResult(prompt, proc, spec with { DisplaySummary = $"[{actuator.Posture}] Would switch to {spec.Text}" }, sw.Elapsed.TotalMilliseconds), spec.Badge);
                var os = new OsFastPath(Path.GetTempPath());
                ToolExecutionResult fr = os.FocusWindow(spec.Text);
                return fr.Succeeded
                    ? (true, MakeResult(prompt, proc, spec with { DisplaySummary = fr.Message.TrimEnd('.') }, sw.Elapsed.TotalMilliseconds), spec.Badge)
                    : (false, null, null);
            }

            case "open_url" when !string.IsNullOrWhiteSpace(spec.Text):
            {
                if (actuator.Posture != ExecutionPosture.Drive)
                    return (true, MakeResult(prompt, proc, spec with { DisplaySummary = $"[{actuator.Posture}] Would open {spec.Text}" }, sw.Elapsed.TotalMilliseconds), spec.Badge);
                try
                {
                    Process.Start(new ProcessStartInfo(spec.Text) { UseShellExecute = true });
                    return (true, MakeResult(prompt, proc, spec, sw.Elapsed.TotalMilliseconds), spec.Badge);
                }
                catch { return (false, null, null); }
            }

            case "duplicate_tab":
            {
                ActionActuator.WaitForModifiersReleased(60);
                if (!await actuator.SendHotkeyAsync("ctrl+l", cancellation).ConfigureAwait(false))
                    return (false, null, null);
                await Task.Delay(35, cancellation).ConfigureAwait(false);
                if (!await actuator.SendHotkeyAsync("alt+enter", cancellation).ConfigureAwait(false))
                    return (false, null, null);
                return (true, MakeResult(prompt, proc, spec, sw.Elapsed.TotalMilliseconds), spec.Badge);
            }

            case "switch_tab_title" or "close_tab_title" when !string.IsNullOrWhiteSpace(spec.Text):
            {
                nint browserHwnd = CdpBridge.IsBrowserProcess(proc) && activeHwnd != 0
                    ? activeHwnd
                    : OsFastPath.FindBrowserWindow();
                if (browserHwnd == 0) return (false, null, null);
                ActionActuator.FocusOwnerWindow(browserHwnd);
                await Task.Delay(30, cancellation).ConfigureAwait(false);
                SemanticSnapshot snap = uia.CaptureSnapshot(browserHwnd, resetRefs: false, maxNodes: 160);
                SemanticElement? tab = FindBestBrowserTab(snap, spec.Text);
                if (tab is null) return (false, null, null);
                ToolExecutionResult clickRes = await actuator.ClickAsync(tab.RefId, null, null, "left", false, forceHardware: false, cancellation).ConfigureAwait(false);
                if (!clickRes.Succeeded) return (false, null, null);
                if (spec.Kind == "close_tab_title")
                {
                    await Task.Delay(35, cancellation).ConfigureAwait(false);
                    await actuator.SendHotkeyAsync("ctrl+w", cancellation).ConfigureAwait(false);
                    return (true, MakeResult(prompt, UiaGroundingEngine.GetProcessName(browserHwnd),
                        spec with { DisplaySummary = $"Closed tab \"{tab.Name}\"" }, sw.Elapsed.TotalMilliseconds), spec.Badge);
                }
                return (true, MakeResult(prompt, UiaGroundingEngine.GetProcessName(browserHwnd),
                    spec with { DisplaySummary = $"Switched to tab \"{tab.Name}\"" }, sw.Elapsed.TotalMilliseconds), spec.Badge);
            }

            case "brightness" when spec.Direction is not null:
            {
                if (actuator.Posture != ExecutionPosture.Drive)
                    return (true, MakeResult(prompt, proc, spec with { DisplaySummary = $"[{actuator.Posture}] Would adjust brightness {spec.Direction}" }, sw.Elapsed.TotalMilliseconds), spec.Badge);
                int step = spec.Direction == "up" ? Math.Clamp(spec.Count, 5, 25) : -Math.Clamp(spec.Count, 5, 25);
                string ps = $"$m=Get-CimInstance -Namespace root/WMI -ClassName WmiMonitorBrightnessMethods -ErrorAction Stop;$c=(Get-CimInstance -Namespace root/WMI -ClassName WmiMonitorBrightness -ErrorAction Stop).CurrentBrightness;$n=[Math]::Max(0,[Math]::Min(100,$c+({step})));$m.WmiSetBrightness(1,$n)";
                try
                {
                    var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -WindowStyle Hidden -Command \"{ps}\"")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false,
                    };
                    using var p = Process.Start(psi);
                    if (p is not null) await p.WaitForExitAsync(cancellation).ConfigureAwait(false);
                    return (true, MakeResult(prompt, proc, spec with { DisplaySummary = $"Brightness {(step > 0 ? "increased" : "decreased")}" }, sw.Elapsed.TotalMilliseconds), spec.Badge);
                }
                catch { return (false, null, null); }
            }

            default:
                return (false, null, null);
        }
    }

    internal static SemanticElement? FindBestBrowserTab(SemanticSnapshot snap, string rawQuery)
    {
        if (snap.Elements.Length == 0 || string.IsNullOrWhiteSpace(rawQuery)) return null;
        string q = rawQuery.Trim().ToLowerInvariant();
        if (q.StartsWith("the ", StringComparison.Ordinal)) q = q[4..].Trim();

        SemanticElement? best = null;
        int bestScore = 0;
        foreach (SemanticElement el in snap.Elements)
        {
            if (el.Bounds.IsEmpty || string.IsNullOrWhiteSpace(el.Name)) continue;
            string role = (el.Role ?? "").ToLowerInvariant();
            if (role is not ("tabitem" or "tab")) continue;
            string name = el.Name.Trim().ToLowerInvariant();
            int score = name == q ? 100
                : name.Split([' ', '-', '_', '|', '/', ':'], StringSplitOptions.RemoveEmptyEntries).Contains(q) ? 90
                : name.StartsWith(q, StringComparison.Ordinal) ? 84
                : name.Contains(q, StringComparison.Ordinal) ? 72
                : 0;
            if (score > bestScore)
            {
                bestScore = score;
                best = el;
            }
        }
        return best;
    }

    private static AgentRunResult MakeResult(string goal, string proc, InstantCommandSpec spec, double elapsedMs) =>
        new(
            true,
            $"{spec.DisplaySummary} ({elapsedMs:0} ms)",
            [
                new(1,
                    new(spec.Kind is "move_to" or "click_element" ? "interact" : spec.Kind == "scroll" ? "scroll" : spec.Kind == "type" ? "type" : "keys",
                        Keys: spec.Keys, Text: spec.Text, Direction: spec.Direction),
                    true, spec.DisplaySummary, true, DateTimeOffset.UtcNow, elapsedMs),
            ],
            TargetProcess: proc,
            Goal: goal);
}
