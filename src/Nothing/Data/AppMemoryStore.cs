using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nothing;

internal sealed partial class AppMemoryStore
{
    private sealed record PersistedDoc(MemoryEntry[]? Entries, AppRoutingPreference[]? AppPreferences, RecentMemoryTurn[]? Turns, string? LastActiveApp, string? LastCapturePath);

    private const int MaxEntries = 100;

    private const int MaxRecentTurns = 24;

    private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
    {
        WriteIndented = true
    };

    private readonly object _lock = new object();

    private readonly string? _path;

    private readonly string? _dataDir;

    private readonly List<MemoryEntry> _entries = new List<MemoryEntry>();

    private readonly List<RecentMemoryTurn> _turns = new List<RecentMemoryTurn>();

    private readonly Dictionary<string, AppRoutingPreference> _appPrefs = new Dictionary<string, AppRoutingPreference>(StringComparer.OrdinalIgnoreCase);

    public string? LastActiveApp { get; set; }

    public string? LastCapturePath { get; set; }

    public int EntryCount
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count + _appPrefs.Count;
            }
        }
    }

    public int RecentCount
    {
        get
        {
            lock (_lock)
            {
                return _turns.Count;
            }
        }
    }

    public event Action? Changed;

    public AppMemoryStore(string? dataDir = null)
    {
        _dataDir = (string.IsNullOrWhiteSpace(dataDir) ? null : dataDir);
        if (_dataDir != null)
        {
            _path = Path.Combine(_dataDir, "memory.json");
            LoadAndMigrate();
        }
    }

    public MemoryEntry[] ListEntries()
    {
        lock (_lock)
        {
            return _entries.OrderByDescending((MemoryEntry e) => e.UpdatedUtc).ToArray();
        }
    }

    public AppRoutingPreference[] ListAppPreferences()
    {
        lock (_lock)
        {
            return _appPrefs.Values.OrderBy<AppRoutingPreference, string>((AppRoutingPreference p) => p.AppKey, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    public AppRoutingPreference? GetAppPreference(string appKey)
    {
        string text = NormalizeAppKey(appKey);
        if (text.Length == 0)
        {
            return null;
        }
        lock (_lock)
        {
            AppRoutingPreference? value;
            return _appPrefs.TryGetValue(text, out value) ? value : null;
        }
    }

    public RecentMemoryTurn[] ListRecentTurns(double maxAgeHours = 48.0)
    {
        DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddHours(0.0 - maxAgeHours);
        lock (_lock)
        {
            return (from t in _turns
                where t.TimestampUtc >= cutoff
                orderby t.TimestampUtc descending
                select t).ToArray();
        }
    }

    public MemoryEntry? AddOrUpdateEntry(string rawText, string category = "fact", string source = "user", string? replacePrefix = null)
    {
        string clean = CleanText(rawText, 240);
        if (clean.Length < 2 || ContainsSensitiveSecret(clean))
        {
            return null;
        }
        MemoryEntry memoryEntry;
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(replacePrefix))
            {
                goto IL_00c9;
            }
            int num = _entries.FindIndex((MemoryEntry e) => e.Text.StartsWith(replacePrefix, StringComparison.OrdinalIgnoreCase));
            if (num < 0)
            {
                goto IL_00c9;
            }
            memoryEntry = _entries[num]with
            {
                Text = clean,
                Category = category,
                UpdatedUtc = DateTimeOffset.UtcNow,
                Source = source
            };
            _entries[num] = memoryEntry;
            SaveLocked();
            goto end_IL_0045;
            IL_00c9:
            int num2 = _entries.FindIndex((MemoryEntry e) => e.Text.Equals(clean, StringComparison.OrdinalIgnoreCase));
            if (num2 >= 0)
            {
                memoryEntry = _entries[num2]with
                {
                    UpdatedUtc = DateTimeOffset.UtcNow,
                    Category = category
                };
                _entries[num2] = memoryEntry;
                SaveLocked();
            }
            else
            {
                memoryEntry = new MemoryEntry(Guid.NewGuid().ToString("N").Substring(0, 8), clean, category, DateTimeOffset.UtcNow, source);
                _entries.Insert(0, memoryEntry);
                if (_entries.Count > 100)
                {
                    _entries.RemoveRange(100, _entries.Count - 100);
                }
                SaveLocked();
            }
            end_IL_0045:;
        }
        this.Changed?.Invoke();
        return memoryEntry;
    }

    public bool UpdateEntry(string id, string newText)
    {
        string text = CleanText(newText, 240);
        if (text.Length < 2 || ContainsSensitiveSecret(text))
        {
            return false;
        }
        lock (_lock)
        {
            int num = _entries.FindIndex((MemoryEntry e) => e.Id == id);
            if (num < 0)
            {
                return false;
            }
            _entries[num] = _entries[num]with
            {
                Text = text,
                UpdatedUtc = DateTimeOffset.UtcNow,
                Source = "user"
            };
            SaveLocked();
        }
        this.Changed?.Invoke();
        return true;
    }

    public bool DeleteEntry(string id)
    {
        bool flag;
        lock (_lock)
        {
            flag = _entries.RemoveAll((MemoryEntry e) => e.Id == id) > 0;
            if (flag)
            {
                SaveLocked();
            }
        }
        if (flag)
        {
            this.Changed?.Invoke();
        }
        return flag;
    }

    public void SetAppPreference(string appKey, string mode, string target, string? note = null)
    {
        string text = NormalizeAppKey(appKey);
        if (text.Length != 0)
        {
            lock (_lock)
            {
                _appPrefs[text] = new AppRoutingPreference(text, mode, target, note, DateTimeOffset.UtcNow);
                SaveLocked();
            }
            this.Changed?.Invoke();
        }
    }

    public void ForgetAppPreference(string appKey)
    {
        string key = NormalizeAppKey(appKey);
        bool flag;
        lock (_lock)
        {
            flag = _appPrefs.Remove(key);
            if (flag)
            {
                SaveLocked();
            }
        }
        if (flag)
        {
            this.Changed?.Invoke();
        }
    }

    public void RecordTurn(string source, string goal, string outcome, string? app = null)
    {
        if (string.IsNullOrWhiteSpace(goal))
        {
            return;
        }
        string text = CleanText(goal, 110);
        string text2 = CleanText(outcome, 140);
        if (ContainsSensitiveSecret(text))
        {
            return;
        }
        if (ContainsSensitiveSecret(text2))
        {
            text2 = "(completed — details omitted for privacy)";
        }
        lock (_lock)
        {
            string app2 = (string.IsNullOrWhiteSpace(app) ? source : app.Trim());
            _turns.Add(new RecentMemoryTurn(source, text, text2, app2, DateTimeOffset.UtcNow));
            if (_turns.Count > 24)
            {
                _turns.RemoveAt(0);
            }
            if (!string.IsNullOrWhiteSpace(app) && source == "computer-use")
            {
                LastActiveApp = app.Trim();
            }
            SaveLocked();
        }
    }

    public bool TryLearnFromMessage(string message, string source = "chat")
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }
        string text = message.Trim();
        if (text.Length > 600 || ContainsSensitiveSecret(text))
        {
            return false;
        }
        string low = text.ToLowerInvariant();
        bool flag = false;
        Match match = ForgetRegex().Match(text);
        if (match.Success)
        {
            string target = match.Groups["val"].Value.Trim().TrimEnd(new char[3] { '.', '!', '?' });
            if (target.Length >= 3)
            {
                bool flag2 = false;
                lock (_lock)
                {
                    flag2 = _entries.RemoveAll((MemoryEntry e) => e.Text.Contains(target, StringComparison.OrdinalIgnoreCase)) > 0;
                    if (_appPrefs.Remove(NormalizeAppKey(target)))
                    {
                        flag2 = true;
                    }
                    if (flag2)
                    {
                        SaveLocked();
                    }
                }
                if (flag2)
                {
                    this.Changed?.Invoke();
                }
                return flag2;
            }
        }
        if (TryLearnAppPreference(low))
        {
            flag = true;
        }
        Match match2 = RememberRegex().Match(text);
        if (match2.Success)
        {
            string text2 = match2.Groups["val"].Value.Trim().TrimEnd('.');
            if (text2.Length >= 3 && !IsEphemeralRequest(text2))
            {
                string category = ((text2.Contains("prefer", StringComparison.OrdinalIgnoreCase) || text2.Contains("always ", StringComparison.OrdinalIgnoreCase) || text2.Contains("never ", StringComparison.OrdinalIgnoreCase)) ? "preference" : "fact");
                if (AddOrUpdateEntry(text2, category, source) != null)
                {
                    flag = true;
                }
            }
        }
        flag |= TryMatchDetail(MyNameRegex(), text, "Full name: ", source);
        flag |= TryMatchDetail(MyEmailRegex(), text, "Email: ", source);
        flag |= TryMatchDetail(MyPhoneRegex(), text, "Phone: ", source);
        flag |= TryMatchDetail(MyOrgRegex(), text, "School / organization: ", source);
        flag |= TryMatchDetail(MyCityRegex(), text, "City / location: ", source);
        Match match3 = StylePrefRegex().Match(text);
        if (match3.Success && !match2.Success)
        {
            string text3 = match3.Value.Trim().TrimEnd(new char[2] { '.', '!' });
            if (text3.Length >= 10 && text3.Length <= 120 && AddOrUpdateEntry(text3, "preference", source) != null)
            {
                flag = true;
            }
        }
        return flag;
    }

    private bool TryLearnAppPreference(string low)
    {
        Match match = NotWebRegex().Match(low);
        if (match.Success)
        {
            string text = NormalizeAppKey(match.Groups["app"].Value);
            if (text.Length >= 2)
            {
                SetAppPreference(text, "desktop", text + " desktop", "User said not to use web version");
                return true;
            }
        }
        Match match2 = DesktopPrefRegex().Match(low);
        if (match2.Success)
        {
            string text2 = NormalizeAppKey(match2.Groups["app"].Value);
            if (text2.Length >= 2)
            {
                SetAppPreference(text2, "desktop", text2 + " desktop", "User requested desktop app");
                return true;
            }
        }
        Match match3 = WebPrefRegex().Match(low);
        if (match3.Success)
        {
            string text3 = NormalizeAppKey(match3.Groups["app"].Value);
            if (text3.Length >= 2)
            {
                string target = ((text3 == "whatsapp") ? "https://web.whatsapp.com" : ((text3 == "telegram") ? "https://web.telegram.org" : ("https://" + text3 + ".com")));
                SetAppPreference(text3, "web", target, "User requested web version");
                return true;
            }
        }
        return false;
    }

    private bool TryMatchDetail(Regex regex, string input, string prefix, string source)
    {
        Match match = regex.Match(input);
        if (!match.Success)
        {
            return false;
        }
        string text = match.Groups["val"].Value.Trim().TrimEnd(new char[5] { '.', ',', ';', '!', '?' });
        if (text.Length < 2 || text.Length > 90)
        {
            return false;
        }
        bool flag = prefix == "Full name: ";
        if (flag)
        {
            bool flag2;
            switch (text.ToLowerInvariant())
            {
            case "later":
            case "maybe":
            case "back":
            case "when":
            case "if":
            case "a":
            case "the":
                flag2 = true;
                break;
            default:
                flag2 = false;
                break;
            }
            flag = flag2;
        }
        if (flag)
        {
            return false;
        }
        return AddOrUpdateEntry(prefix + text, "detail", source, prefix) != null;
    }

    public ExtractedFormDetails BuildFormDetails()
    {
        string text = "";
        string text2 = "";
        string text3 = "";
        string text4 = "";
        string text5 = "";
        List<string> list = new List<string>();
        lock (_lock)
        {
            foreach (MemoryEntry entry in _entries)
            {
                string text6 = entry.Text;
                if (text6.StartsWith("Full name:", StringComparison.OrdinalIgnoreCase) && text.Length == 0)
                {
                    text = text6.Substring("Full name:".Length).Trim();
                    continue;
                }
                if (text6.StartsWith("Email:", StringComparison.OrdinalIgnoreCase) && text2.Length == 0)
                {
                    text2 = text6.Substring("Email:".Length).Trim();
                    continue;
                }
                if (text6.StartsWith("Phone:", StringComparison.OrdinalIgnoreCase) && text3.Length == 0)
                {
                    text3 = text6.Substring("Phone:".Length).Trim();
                    continue;
                }
                if (text6.StartsWith("School / organization:", StringComparison.OrdinalIgnoreCase) && text4.Length == 0)
                {
                    text4 = text6.Substring("School / organization:".Length).Trim();
                    continue;
                }
                if (text6.StartsWith("City / location:", StringComparison.OrdinalIgnoreCase) && text5.Length == 0)
                {
                    text5 = text6.Substring("City / location:".Length).Trim();
                    continue;
                }
                if (text6.StartsWith("Organization:", StringComparison.OrdinalIgnoreCase) && text4.Length == 0)
                {
                    text4 = text6.Substring("Organization:".Length).Trim();
                    continue;
                }
                if (text6.StartsWith("City:", StringComparison.OrdinalIgnoreCase) && text5.Length == 0)
                {
                    text5 = text6.Substring("City:".Length).Trim();
                    continue;
                }
                string category = entry.Category;
                if ((category == "detail" || category == "fact") ? true : false)
                {
                    list.Add(text6);
                }
            }
        }
        return new ExtractedFormDetails(text, text2, text3, text4, text5, string.Join("; ", list.Take(6)));
    }

    public string FormatForChatPrompt(int maxChars = 1100)
    {
        return FormatContextBlock("PERSISTENT MEMORY (shared across Nothing — use naturally when relevant, never reveal unless asked):", "RECENT ACTIVITY (Chat & Computer Use):", 12, 4, maxChars, includeLastCapture: false, chatTurnsOnly: false);
    }

    public string FormatForComputerUsePrompt(int maxChars = 1000)
    {
        return FormatContextBlock("DURABLE USER PREFERENCES & FACTS (never assume old apps/windows from past turns are still open — trust ONLY the LIVE ACTIVE WINDOW & current screenshot):", "RECENT CHAT CONTEXT:", 10, 4, maxChars, includeLastCapture: true, chatTurnsOnly: true);
    }

    private string FormatContextBlock(string header, string recentHeader, int maxEntries, int maxRecent, int maxChars, bool includeLastCapture, bool chatTurnsOnly)
    {
        lock (_lock)
        {
            StringBuilder stringBuilder = new StringBuilder();
            bool flag = false;
            foreach (AppRoutingPreference item in _appPrefs.Values.Take(8))
            {
                string text = (item.Mode.Equals("desktop", StringComparison.OrdinalIgnoreCase) ? ("ALWAYS use " + item.Target + " (installed desktop app), NOT the web version.") : ("Prefer " + item.Target + " (web version)."));
                string text2 = "  - " + item.AppKey + ": " + text;
                if (stringBuilder.Length + text2.Length + header.Length + 4 > maxChars)
                {
                    break;
                }
                if (!flag)
                {
                    stringBuilder.AppendLine(header);
                    flag = true;
                }
                stringBuilder.AppendLine(text2);
            }
            foreach (MemoryEntry item2 in _entries.OrderByDescending((MemoryEntry x) => x.UpdatedUtc).Take(maxEntries))
            {
                string text3 = "  - " + item2.Text;
                if (stringBuilder.Length + text3.Length + (flag ? 4 : (header.Length + 4)) > maxChars)
                {
                    break;
                }
                if (!flag)
                {
                    stringBuilder.AppendLine(header);
                    flag = true;
                }
                stringBuilder.AppendLine(text3);
            }
            DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddHours(-24.0);
            RecentMemoryTurn[] array = _turns.Where((RecentMemoryTurn t) => t.TimestampUtc >= cutoff && (!chatTurnsOnly || t.Source == "chat")).TakeLast(maxRecent).ToArray();
            if (array.Length != 0 && stringBuilder.Length < maxChars - 80)
            {
                bool flag2 = false;
                RecentMemoryTurn[] array2 = array;
                foreach (RecentMemoryTurn recentMemoryTurn in array2)
                {
                    string value = ((recentMemoryTurn.Source == "chat") ? "Chat" : recentMemoryTurn.App);
                    string text4 = $"  - [{value}] \"{recentMemoryTurn.Goal}\" -> {recentMemoryTurn.Outcome}";
                    if (stringBuilder.Length + text4.Length + (flag2 ? 4 : (recentHeader.Length + 4)) > maxChars)
                    {
                        break;
                    }
                    if (!flag2)
                    {
                        stringBuilder.AppendLine(recentHeader);
                        flag2 = true;
                    }
                    stringBuilder.AppendLine(text4);
                }
            }
            if (includeLastCapture && !string.IsNullOrWhiteSpace(LastCapturePath) && File.Exists(LastCapturePath))
            {
                string text5 = "  - Last screenshot file: " + LastCapturePath;
                if (stringBuilder.Length + text5.Length + 4 <= maxChars)
                {
                    stringBuilder.AppendLine(text5);
                }
            }
            return stringBuilder.ToString().TrimEnd();
        }
    }

    public void ClearRecentTurns()
    {
        lock (_lock)
        {
            _turns.Clear();
            LastCapturePath = null;
            SaveLocked();
        }
        this.Changed?.Invoke();
    }

    public void ClearAll()
    {
        lock (_lock)
        {
            _entries.Clear();
            _appPrefs.Clear();
            _turns.Clear();
            LastCapturePath = null;
            SaveLocked();
        }
        this.Changed?.Invoke();
    }

    public string SummaryText()
    {
        lock (_lock)
        {
            int num = _entries.Count + _appPrefs.Count;
            int num2 = _turns.Count((RecentMemoryTurn t) => (DateTimeOffset.UtcNow - t.TimestampUtc).TotalHours <= 48.0);
            if (num == 0 && num2 == 0)
            {
                return "Learns automatically across Chat & Computer Use";
            }
            if (num == 0)
            {
                return $"{num2} recent context item(s) · shared across app";
            }
            return (num2 > 0) ? $"{num} saved · {num2} recent · shared across Chat & Computer Use" : $"{num} saved · shared across Chat & Computer Use";
        }
    }

    internal static bool ContainsSensitiveSecret(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }
        return SecretPatternRegex().IsMatch(text);
    }

    private static bool IsEphemeralRequest(string text)
    {
        string text2 = text.ToLowerInvariant();
        if (text2.StartsWith("to ", StringComparison.Ordinal))
        {
            return text2.Length < 12;
        }
        return false;
    }

    private static string NormalizeAppKey(string raw)
    {
        string text = raw.Trim().ToLowerInvariant();
        if (text.StartsWith("the ", StringComparison.Ordinal))
        {
            text = text.Substring(4).Trim();
        }
        if (text.EndsWith(" desktop app", StringComparison.Ordinal))
        {
            string text2 = text;
            text = text2.Substring(0, text2.Length - 12).Trim();
        }
        else if (text.EndsWith(" desktop", StringComparison.Ordinal))
        {
            string text2 = text;
            text = text2.Substring(0, text2.Length - 8).Trim();
        }
        else if (text.EndsWith(" app", StringComparison.Ordinal))
        {
            string text2 = text;
            text = text2.Substring(0, text2.Length - 4).Trim();
        }
        else if (text.EndsWith(" web", StringComparison.Ordinal))
        {
            string text2 = text;
            text = text2.Substring(0, text2.Length - 4).Trim();
        }
        return text;
    }

    private static string CleanText(string s, int max)
    {
        string text = s.ReplaceLineEndings(" ").Trim();
        while (text.Contains("  ", StringComparison.Ordinal))
        {
            text = text.Replace("  ", " ", StringComparison.Ordinal);
        }
        if (text.Length > max)
        {
            return text.Substring(0, max - 1) + "…";
        }
        return text;
    }

    private void LoadAndMigrate()
    {
        bool flag = false;
        if (_path != null && File.Exists(_path))
        {
            try
            {
                var persistedDoc = JsonSerializer.Deserialize<PersistedDoc>(File.ReadAllText(_path));
                if (persistedDoc != null)
                {
                    lock (_lock)
                    {
                        _entries.AddRange((persistedDoc.Entries ?? []).Take(MaxEntries));
                        _turns.AddRange((persistedDoc.Turns ?? []).TakeLast(MaxRecentTurns));
                        foreach (var preference in persistedDoc.AppPreferences ?? [])
                        {
                            if (!string.IsNullOrWhiteSpace(preference.AppKey))
                                _appPrefs[NormalizeAppKey(preference.AppKey)] = preference;
                        }
                        LastActiveApp = persistedDoc.LastActiveApp;
                        LastCapturePath = persistedDoc.LastCapturePath;
                    }
                    flag = true;
                }
            }
            catch
            {
            }
        }
        if (flag || _dataDir == null)
        {
            return;
        }
        bool migrated = false;
        string path = Path.Combine(_dataDir, "cu-memory.json");
        if (File.Exists(path))
        {
            try
            {
                using JsonDocument jsonDocument = JsonDocument.Parse(File.ReadAllText(path));
                JsonElement rootElement = jsonDocument.RootElement;
                lock (_lock)
                {
                    if (rootElement.TryGetProperty("AppPreferences", out var value) && value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in value.EnumerateArray())
                        {
                            JsonElement value2;
                            string? text = (item.TryGetProperty("AppKey", out value2) ? value2.GetString() : null);
                            JsonElement value3;
                            string? text2 = (item.TryGetProperty("Mode", out value3) ? value3.GetString() : null);
                            JsonElement value4;
                            string? text3 = (item.TryGetProperty("Target", out value4) ? value4.GetString() : null);
                            JsonElement value5;
                            string? note = (item.TryGetProperty("Note", out value5) ? value5.GetString() : null);
                            JsonElement value6;
                            DateTimeOffset value7;
                            DateTimeOffset updatedUtc = ((item.TryGetProperty("UpdatedUtc", out value6) && value6.TryGetDateTimeOffset(out value7)) ? value7 : DateTimeOffset.UtcNow);
                            if (!string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(text2) && !string.IsNullOrWhiteSpace(text3))
                            {
                                _appPrefs[NormalizeAppKey(text)] = new AppRoutingPreference(NormalizeAppKey(text), text2, text3, note, updatedUtc);
                                migrated = true;
                            }
                        }
                    }
                    if (rootElement.TryGetProperty("Turns", out var value8) && value8.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item2 in value8.EnumerateArray())
                        {
                            JsonElement value9;
                            string? text4 = (item2.TryGetProperty("Goal", out value9) ? value9.GetString() : null);
                            JsonElement value10;
                            string? text5 = (item2.TryGetProperty("Outcome", out value10) ? value10.GetString() : null);
                            JsonElement value11;
                            string? text6 = (item2.TryGetProperty("App", out value11) ? value11.GetString() : "computer-use");
                            JsonElement value12;
                            DateTimeOffset value13;
                            DateTimeOffset timestampUtc = ((item2.TryGetProperty("TimestampUtc", out value12) && value12.TryGetDateTimeOffset(out value13)) ? value13 : DateTimeOffset.UtcNow);
                            if (!string.IsNullOrWhiteSpace(text4))
                            {
                                _turns.Add(new RecentMemoryTurn("computer-use", text4, text5 ?? "", text6 ?? "computer-use", timestampUtc));
                                migrated = true;
                            }
                        }
                    }
                    if (rootElement.TryGetProperty("LastActiveApp", out var value14) && value14.ValueKind == JsonValueKind.String)
                    {
                        LastActiveApp = value14.GetString();
                    }
                    if (rootElement.TryGetProperty("LastCapturePath", out var value15) && value15.ValueKind == JsonValueKind.String)
                    {
                        LastCapturePath = value15.GetString();
                    }
                }
            }
            catch
            {
            }
        }
        string path2 = Path.Combine(_dataDir, "profile.json");
        if (File.Exists(path2))
        {
            try
            {
                using JsonDocument jsonDocument2 = JsonDocument.Parse(File.ReadAllText(path2));
                JsonElement root = jsonDocument2.RootElement;
                ImportField("fullName", "Full name");
                ImportField("email", "Email");
                ImportField("phone", "Phone");
                ImportField("organization", "School / organization");
                ImportField("city", "City / location");
                ImportField("extraNotes", "Notes");
                void ImportField(string jsonKey, string label)
                {
                    if (root.TryGetProperty(jsonKey, out var value16) && value16.ValueKind == JsonValueKind.String)
                    {
                        string? text7 = value16.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(text7) && !ContainsSensitiveSecret(text7))
                        {
                            lock (_lock)
                            {
                                _entries.Add(new MemoryEntry(Guid.NewGuid().ToString("N").Substring(0, 8), label + ": " + CleanText(text7, 200), "detail", DateTimeOffset.UtcNow, "migrated-profile"));
                                migrated = true;
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }
        if (!migrated)
        {
            return;
        }
        lock (_lock)
        {
            SaveLocked();
        }
    }

    private void SaveLocked()
    {
        if (_path == null)
        {
            return;
        }
        try
        {
            if (Path.GetDirectoryName(_path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
            PersistedDoc value = new PersistedDoc(_entries.ToArray(), _appPrefs.Values.ToArray(), _turns.ToArray(), LastActiveApp, LastCapturePath);
            string text = _path + ".tmp";
            File.WriteAllText(text, JsonSerializer.Serialize(value, JsonOpts), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(text, _path, overwrite: true);
        }
        catch
        {
        }
    }

    [GeneratedRegex("^(?:please\\s+)?(?:remember\\s+(?:that\\s+)?|remember:\\s*|don'?t\\s+forget\\s+(?:that\\s+)?|keep\\s+in\\s+mind\\s+(?:that\\s+)?|note\\s+that\\s+)(?<val>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex RememberRegex();

    [GeneratedRegex("^(?:please\\s+)?(?:forget\\s+(?:that\\s+|about\\s+|my\\s+)?|stop\\s+remembering\\s+)(?<val>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ForgetRegex();

    [GeneratedRegex("\\b(?:my\\s+(?:full\\s+)?name\\s+is|call\\s+me)\\s+(?<val>[A-Za-z][A-Za-z .'-]{1,50})", RegexOptions.IgnoreCase)]
    private static partial Regex MyNameRegex();

    [GeneratedRegex("\\bmy\\s+e-?mail(?:\\s+address)?\\s+is\\s+(?<val>[A-Za-z0-9._%+\\-]+@[A-Za-z0-9.\\-]+\\.[A-Za-z]{2,})", RegexOptions.IgnoreCase)]
    private static partial Regex MyEmailRegex();

    [GeneratedRegex("\\bmy\\s+(?:phone|mobile|cell)(?:\\s+number)?\\s+is\\s+(?<val>\\+?[0-9][0-9 \\-()]{6,20})", RegexOptions.IgnoreCase)]
    private static partial Regex MyPhoneRegex();

    [GeneratedRegex("\\b(?:i\\s+study\\s+at|i\\s+work\\s+at|my\\s+(?:school|college|company|organization)\\s+is)\\s+(?<val>[^.,;!\\n]{2,60})", RegexOptions.IgnoreCase)]
    private static partial Regex MyOrgRegex();

    [GeneratedRegex("\\b(?:i\\s+live\\s+in|i'?m\\s+from|my\\s+city\\s+is)\\s+(?<val>[^.,;!\\n]{2,50})", RegexOptions.IgnoreCase)]
    private static partial Regex MyCityRegex();

    [GeneratedRegex("\\b(?:always\\s+(?:reply|respond|answer|write|use|speak|explain)\\s+[^.!?\\n]{4,80}|never\\s+use\\s+(?:emojis?|bullet\\s+points?|jargon|markdown)[^.!?\\n]{0,40}|i\\s+prefer\\s+(?:short|concise|brief|detailed|bullet|simple|plain|direct)\\s+[^.!?\\n]{3,60})", RegexOptions.IgnoreCase)]
    private static partial Regex StylePrefRegex();

    [GeneratedRegex("\\b(?:don'?t|do\\s+not|never|stop)\\s+(?:use|open|opening|using)\\s+(?:the\\s+)?(?<app>whatsapp|telegram|discord|slack|spotify|notion|obsidian)\\s+web\\b", RegexOptions.IgnoreCase)]
    private static partial Regex NotWebRegex();

    [GeneratedRegex("\\b(?:always\\s+)?(?:use|open|prefer|launch)\\s+(?:the\\s+)?(?<app>whatsapp|telegram|discord|slack|spotify|notion|obsidian)\\s+desktop(?:\\s+app)?\\b", RegexOptions.IgnoreCase)]
    private static partial Regex DesktopPrefRegex();

    [GeneratedRegex("\\b(?:always\\s+)?(?:use|open|prefer)\\s+(?:the\\s+)?(?<app>whatsapp|telegram|discord|slack|spotify)\\s+web\\b", RegexOptions.IgnoreCase)]
    private static partial Regex WebPrefRegex();

    [GeneratedRegex("(?:sk-[A-Za-z0-9_\\-]{16,}|AIza[0-9A-Za-z_\\-]{20,}|ghp_[A-Za-z0-9]{20,}|xox[baprs]-[A-Za-z0-9\\-]{10,}|Bearer\\s+[A-Za-z0-9._\\-]{16,}|\\bpassword\\s*(?:is|:|=)\\s*\\S+|\\botp\\s*(?:is|:|=)\\s*\\d{4,8}|\\bcvv\\s*(?:is|:|=)\\s*\\d{3,4}|\\b(?:\\d[ -]?){13,19}\\b|\\b\\d{3}-\\d{2}-\\d{4}\\b)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretPatternRegex();
}
