using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nothing.ComputerUse;

internal sealed record AppPreference(
    string AppKey,
    string Mode, // "desktop" | "web"
    string Target,
    string? Note = null,
    DateTimeOffset UpdatedUtc = default);

internal sealed record RememberedTurn(
    string Goal,
    string Outcome,
    string App,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Persistent cross-task &amp; cross-restart memory (Data\cu-memory.json).
/// Remembers user app preferences forever (e.g., "always use WhatsApp Desktop, not WhatsApp Web"),
/// keeps rolling recent task context for 24 hours across restarts, and injects a compact block
/// strictly into the user message (zero impact on static ActSystemPrompt / KV-cache).
/// </summary>
internal sealed partial class SessionMemory
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly object _lock = new();
    private readonly string? _path;
    private readonly AppMemoryStore? _shared;
    private readonly List<RememberedTurn> _turns = new(16);
    private readonly Dictionary<string, AppPreference> _appPrefs = new(StringComparer.OrdinalIgnoreCase);

    private nint _lastTargetHwnd;
    private string? _lastActiveApp;
    private string? _lastCapturePath;

    public nint LastTargetHwnd { get => _lastTargetHwnd; set => _lastTargetHwnd = value; }
    public string? LastActiveApp { get => _shared is not null ? _shared.LastActiveApp : _lastActiveApp; set { if (_shared is not null) _shared.LastActiveApp = value; else _lastActiveApp = value; } }
    public string? LastCapturePath { get => _shared is not null ? _shared.LastCapturePath : _lastCapturePath; set { if (_shared is not null) _shared.LastCapturePath = value; else _lastCapturePath = value; } }
    public DateTimeOffset LastTurnUtc { get; private set; } = DateTimeOffset.MinValue;
    public AppMemoryStore? SharedStore => _shared;

    public SessionMemory(string? dataDir = null, AppMemoryStore? sharedStore = null)
    {
        _shared = sharedStore;
        if (_shared is null && !string.IsNullOrWhiteSpace(dataDir))
        {
            _path = Path.Combine(dataDir, "cu-memory.json");
            Load();
        }
    }

    public AppPreference? GetAppPreference(string appKey)
    {
        if (string.IsNullOrWhiteSpace(appKey)) return null;
        if (_shared is not null)
        {
            return _shared.GetAppPreference(appKey) is { } p
                ? new AppPreference(p.AppKey, p.Mode, p.Target, p.Note, p.UpdatedUtc) : null;
        }
        string key = NormalizeKey(appKey);
        lock (_lock)
        {
            return _appPrefs.TryGetValue(key, out AppPreference? pref) ? pref : null;
        }
    }

    public AppPreference[] ListPreferences()
    {
        if (_shared is not null)
        {
            return _shared.ListAppPreferences()
                .Select(p => new AppPreference(p.AppKey, p.Mode, p.Target, p.Note, p.UpdatedUtc)).ToArray();
        }
        lock (_lock) return _appPrefs.Values.OrderBy(p => p.AppKey, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public void SetAppPreference(string appKey, string mode, string target, string? note = null)
    {
        if (_shared is not null)
        {
            _shared.SetAppPreference(appKey, mode, target, note);
            return;
        }
        string key = NormalizeKey(appKey);
        if (key.Length == 0) return;
        lock (_lock)
        {
            _appPrefs[key] = new AppPreference(key, mode, target, note, DateTimeOffset.UtcNow);
            SaveLocked();
        }
    }

    public void ForgetPreference(string appKey)
    {
        if (_shared is not null)
        {
            _shared.ForgetAppPreference(appKey);
            return;
        }
        string key = NormalizeKey(appKey);
        lock (_lock)
        {
            if (_appPrefs.Remove(key))
                SaveLocked();
        }
    }

    /// <summary>
    /// Detects explicit natural-language preferences/facts from the user's message and saves them permanently.
    /// </summary>
    public bool TryLearnPreferenceFromGoal(string goal)
    {
        if (_shared is not null)
            return _shared.TryLearnFromMessage(goal, source: "computer-use");
        if (string.IsNullOrWhiteSpace(goal)) return false;
        string g = goal.Trim().ToLowerInvariant();

        // Explicit negative web rule: "don't use whatsapp web" / "not whatsapp web" / "never use whatsapp web"
        var negWeb = NotWebRegex().Match(g);
        if (negWeb.Success)
        {
            string app = NormalizeKey(negWeb.Groups["app"].Value);
            if (app.Length >= 2)
            {
                SetAppPreference(app, "desktop", $"{app} desktop", "User said not to use web version");
                return true;
            }
        }

        // Explicit desktop preference: "use whatsapp desktop app", "open telegram desktop", "prefer discord desktop"
        var desktopMatch = DesktopPrefRegex().Match(g);
        if (desktopMatch.Success)
        {
            string app = NormalizeKey(desktopMatch.Groups["app"].Value);
            if (app.Length >= 2)
            {
                SetAppPreference(app, "desktop", $"{app} desktop", "User requested desktop app");
                return true;
            }
        }

        // Explicit web preference ONLY when user explicitly asks for "always use X web" or "use X web"
        var webMatch = WebPrefRegex().Match(g);
        if (webMatch.Success)
        {
            string app = NormalizeKey(webMatch.Groups["app"].Value);
            if (app.Length >= 2)
            {
                string url = app == "whatsapp" ? "https://web.whatsapp.com"
                    : app == "telegram" ? "https://web.telegram.org"
                    : SmartHarness.ResolveSmartUrl(app);
                SetAppPreference(app, "web", url, "User requested web version");
                return true;
            }
        }

        return false;
    }

    public bool ShouldPreferDesktop(string appKey, string? currentGoalLower = null)
    {
        string low = currentGoalLower ?? "";
        string key = NormalizeKey(appKey);
        if (low.Contains($"{key} web") || low.Contains($"web.{key}") || low.Contains($"{key} in browser") || low.Contains($"{key} in chrome"))
            return false;
        AppPreference? pref = GetAppPreference(key);
        if (pref is not null)
            return pref.Mode.Equals("desktop", StringComparison.OrdinalIgnoreCase);
        // Safe sensible default: messaging apps prefer their installed native desktop app unless user asked for web.
        return key is "whatsapp" or "telegram" or "discord" or "slack" or "spotify";
    }

    public void RecordTurn(string goal, string outcome, string? appName, nint hwnd)
    {
        if (string.IsNullOrWhiteSpace(goal)) return;
        if (_shared is not null)
        {
            _shared.RecordTurn("computer-use", goal, outcome, appName);
            if (hwnd != 0) LastTargetHwnd = hwnd;
            LastTurnUtc = DateTimeOffset.UtcNow;
            return;
        }
        lock (_lock)
        {
            string app = string.IsNullOrWhiteSpace(appName) ? "unknown" : appName.Trim();
            _turns.Add(new RememberedTurn(Trim(goal, 90), Trim(outcome, 110), app, DateTimeOffset.UtcNow));
            if (_turns.Count > 12) _turns.RemoveAt(0);
            if (hwnd != 0) LastTargetHwnd = hwnd;
            if (!string.IsNullOrWhiteSpace(appName)) LastActiveApp = appName;
            LastTurnUtc = DateTimeOffset.UtcNow;
            SaveLocked();
        }
    }

    public string FormatForPrompt()
    {
        if (_shared is not null)
            return _shared.FormatForComputerUsePrompt();
        lock (_lock)
        {
            var sb = new StringBuilder();
            if (_appPrefs.Count > 0)
            {
                sb.AppendLine("PERSISTENT USER PREFERENCES (always follow unless overridden):");
                foreach (AppPreference p in _appPrefs.Values.Take(8))
                {
                    string rule = p.Mode == "desktop"
                        ? $"ALWAYS use the installed Desktop app ({p.Target}), NOT the web version."
                        : $"Prefer the web version ({p.Target}).";
                    sb.AppendLine($"  - {p.AppKey}: {rule}");
                }
            }

            // Keep recent task history for 24 hours across app restarts (no more 10-min amnesia!).
            RememberedTurn[] recent = _turns
                .Where(t => (DateTimeOffset.UtcNow - t.TimestampUtc).TotalHours <= 24)
                .TakeLast(4)
                .ToArray();
            if (recent.Length > 0)
            {
                sb.AppendLine("RECENT TASK MEMORY:");
                foreach (RememberedTurn t in recent)
                    sb.AppendLine($"  - [{t.App}] \"{t.Goal}\" -> {t.Outcome}");
            }

            if (!string.IsNullOrWhiteSpace(LastCapturePath) && File.Exists(LastCapturePath))
                sb.AppendLine($"  - Last screenshot file: {LastCapturePath}");

            return sb.ToString().TrimEnd();
        }
    }

    public void Clear()
    {
        if (_shared is not null)
        {
            _shared.ClearRecentTurns();
            LastTurnUtc = DateTimeOffset.MinValue;
            return;
        }
        lock (_lock)
        {
            _turns.Clear();
            LastCapturePath = null;
            LastTurnUtc = DateTimeOffset.MinValue;
            SaveLocked();
        }
    }

    public void ClearAllIncludingPreferences()
    {
        if (_shared is not null)
        {
            _shared.ClearAll();
            LastTurnUtc = DateTimeOffset.MinValue;
            return;
        }
        lock (_lock)
        {
            _turns.Clear();
            _appPrefs.Clear();
            LastCapturePath = null;
            LastTurnUtc = DateTimeOffset.MinValue;
            SaveLocked();
        }
    }

    private void Load()
    {
        if (_path is null || !File.Exists(_path)) return;
        try
        {
            PersistedMemory? doc = JsonSerializer.Deserialize<PersistedMemory>(File.ReadAllText(_path));
            if (doc is null) return;
            lock (_lock)
            {
                _turns.Clear();
                if (doc.Turns is { Length: > 0 })
                {
                    _turns.AddRange(doc.Turns.TakeLast(12));
                    LastTurnUtc = _turns[^1].TimestampUtc;
                }
                _appPrefs.Clear();
                if (doc.AppPreferences is { Length: > 0 })
                {
                    foreach (AppPreference p in doc.AppPreferences)
                        if (!string.IsNullOrWhiteSpace(p.AppKey))
                            _appPrefs[NormalizeKey(p.AppKey)] = p;
                }
                if (!string.IsNullOrWhiteSpace(doc.LastActiveApp))
                    LastActiveApp = doc.LastActiveApp;
                if (!string.IsNullOrWhiteSpace(doc.LastCapturePath))
                    LastCapturePath = doc.LastCapturePath;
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
            var payload = new PersistedMemory(_turns.ToArray(), _appPrefs.Values.ToArray(), LastActiveApp, LastCapturePath);
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload, JsonOpts));
            File.Move(tmp, _path, overwrite: true);
        }
        catch { }
    }

    private static string NormalizeKey(string raw)
    {
        string s = raw.Trim().ToLowerInvariant();
        if (s.StartsWith("the ", StringComparison.Ordinal)) s = s[4..].Trim();
        if (s.EndsWith(" desktop app", StringComparison.Ordinal)) s = s[..^12].Trim();
        else if (s.EndsWith(" desktop", StringComparison.Ordinal)) s = s[..^8].Trim();
        else if (s.EndsWith(" app", StringComparison.Ordinal)) s = s[..^4].Trim();
        else if (s.EndsWith(" web", StringComparison.Ordinal)) s = s[..^4].Trim();
        return s;
    }

    private static string Trim(string s, int max)
    {
        string flat = s.ReplaceLineEndings(" ").Trim();
        return flat.Length <= max ? flat : flat[..(max - 1)] + "…";
    }

    private sealed record PersistedMemory(
        RememberedTurn[]? Turns,
        AppPreference[]? AppPreferences,
        string? LastActiveApp,
        string? LastCapturePath);

    [GeneratedRegex(@"\b(?:don'?t|do\s+not|never|stop)\s+(?:use|open|opening|using)\s+(?:the\s+)?(?<app>whatsapp|telegram|discord|slack|spotify|notion|obsidian)\s+web\b", RegexOptions.IgnoreCase)]
    private static partial Regex NotWebRegex();

    [GeneratedRegex(@"\b(?:always\s+)?(?:use|open|prefer|launch)\s+(?:the\s+)?(?<app>whatsapp|telegram|discord|slack|spotify|notion|obsidian)\s+desktop(?:\s+app)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex DesktopPrefRegex();

    [GeneratedRegex(@"\b(?:always\s+)?(?:use|open|prefer)\s+(?:the\s+)?(?<app>whatsapp|telegram|discord|slack|spotify)\s+web\b", RegexOptions.IgnoreCase)]
    private static partial Regex WebPrefRegex();
}
