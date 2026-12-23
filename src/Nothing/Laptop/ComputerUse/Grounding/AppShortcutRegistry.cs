using System.Text;
using System.Text.Json;

namespace Nothing.ComputerUse;

internal sealed record AppShortcutEntry(string Keys, string Label);

internal sealed record AppShortcutProfile(string[] ProcessNames, string DisplayName, AppShortcutEntry[] Shortcuts);

/// <summary>
/// Concise, extensible registry of command-palette &amp; high-signal shortcuts for major Windows apps.
/// Injects ONLY the active app's top 5–8 shortcuts (&lt;= 40 tokens) into the user-turn state
/// so the planner prefers 1-shot keyboard/palette execution over multi-step menu hunting.
/// Optional user overrides load from Data/app-shortcuts.json.
/// </summary>
internal static class AppShortcutRegistry
{
    private static readonly AppShortcutProfile[] BuiltIn =
    [
        new(["code", "vscode"], "VS Code",
        [
            new("ctrl+shift+p", "Cmd"),
            new("ctrl+p", "Open"),
            new("ctrl+shift+f", "Find"),
            new("ctrl+`", "Term"),
            new("ctrl+b", "Side"),
            new("ctrl+g", "Line"),
        ]),
        new(["chrome", "msedge", "brave", "vivaldi", "arc", "chromium"], "Browser",
        [
            new("ctrl+l", "URL"),
            new("ctrl+t", "NewTab"),
            new("ctrl+w", "CloseTab"),
            new("ctrl+shift+t", "Reopen"),
            new("ctrl+f", "Find"),
            new("ctrl+h", "Hist"),
        ]),
        new(["explorer"], "Explorer",
        [
            new("ctrl+l", "Path"),
            new("ctrl+e", "Search"),
            new("ctrl+shift+n", "NewDir"),
            new("alt+up", "Up"),
            new("f2", "Rename"),
        ]),
        new(["winword", "excel", "powerpnt", "word", "powerpoint"], "Office",
        [
            new("alt+q", "Search"),
            new("ctrl+s", "Save"),
            new("ctrl+f", "Find"),
            new("ctrl+h", "Replace"),
            new("ctrl+p", "Print"),
        ]),
        new(["obsidian"], "Obsidian",
        [
            new("ctrl+p", "Cmd"),
            new("ctrl+o", "Switch"),
            new("ctrl+shift+f", "Search"),
            new("ctrl+n", "New"),
            new("ctrl+e", "View"),
        ]),
        new(["windowsterminal", "wt", "pwsh", "powershell", "cmd"], "Terminal",
        [
            new("ctrl+shift+p", "Cmd"),
            new("ctrl+shift+t", "Tab"),
            new("ctrl+shift+f", "Find"),
            new("alt+shift+d", "Split"),
            new("ctrl+shift+w", "Close"),
        ]),
        new(["figma"], "Figma",
        [
            new("ctrl+/", "Quick"),
            new("ctrl+k", "Search"),
            new("ctrl+g", "Group"),
            new("shift+a", "AutoLay"),
            new("ctrl+0", "100%"),
        ]),
        new(["blender"], "Blender",
        [
            new("f3", "Search"),
            new("g", "Move"),
            new("r", "Rotate"),
            new("s", "Scale"),
            new("tab", "Edit"),
            new("shift+a", "Add"),
        ]),
    ];

    private static AppShortcutProfile[]? _customOverrides;

    public static void LoadUserOverrides(string dataDirectory)
    {
        try
        {
            string file = Path.Combine(dataDirectory, "app-shortcuts.json");
            if (!File.Exists(file))
            {
                _customOverrides = null;
                return;
            }
            string json = File.ReadAllText(file, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<AppShortcutProfile[]>(json, ComputerUseJson.Options);
            _customOverrides = parsed is { Length: > 0 } ? parsed : null;
        }
        catch { _customOverrides = null; }
    }

    public static AppShortcutProfile? FindProfile(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return null;
        string p = processName.Trim().ToLowerInvariant();
        if (_customOverrides is not null)
        {
            var custom = _customOverrides.FirstOrDefault(x => x.ProcessNames.Any(n => n.Equals(p, StringComparison.OrdinalIgnoreCase)));
            if (custom is not null) return custom;
        }
        return BuiltIn.FirstOrDefault(x => x.ProcessNames.Any(n => n.Equals(p, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Formats ONLY the active app's top shortcuts within a strict &lt;= 40 token budget
    /// (conservatively estimated as (chars + 3) / 4).
    /// </summary>
    public static string FormatShortcutsForPrompt(string? processName, int maxTokens = 40)
    {
        AppShortcutProfile? profile = FindProfile(processName);
        if (profile is null || profile.Shortcuts.Length == 0) return "";

        int maxChars = Math.Max(32, maxTokens * 4 - 4);
        var sb = new StringBuilder($"KEYS({profile.DisplayName}): ");
        int added = 0;
        foreach (AppShortcutEntry s in profile.Shortcuts.Take(8))
        {
            string token = added == 0 ? $"{s.Keys}={s.Label}" : $" {s.Keys}={s.Label}";
            if (sb.Length + token.Length > maxChars) break;
            sb.Append(token);
            added++;
        }
        return added > 0 ? sb.ToString() : "";
    }

    /// <summary>
    /// Tier 0 direct dispatch matcher for natural app-shortcut commands (e.g., "open command palette",
    /// "quick open", "toggle sidebar", "reopen closed tab", "new folder").
    /// </summary>
    public static bool TryMatchDirectShortcut(string? processName, string goalLower, out string? hotkey, out string? label)
    {
        hotkey = null;
        label = null;
        AppShortcutProfile? profile = FindProfile(processName);
        if (profile is null) return false;
        string g = goalLower.Trim().TrimEnd('.', '!', '?');
        if (g.Length > 40 || g.Contains(" and ") || g.Contains(" then ")) return false;

        string p = processName!.Trim().ToLowerInvariant();
        if (g is "command palette" or "open command palette" or "show command palette")
        {
            if (p is "code" or "vscode" or "obsidian" or "windowsterminal" or "wt" or "pwsh" or "powershell")
            { hotkey = "ctrl+shift+p"; label = "Command Palette"; return true; }
            if (p == "figma") { hotkey = "ctrl+/"; label = "Quick Actions"; return true; }
            if (p == "blender") { hotkey = "f3"; label = "Blender Search"; return true; }
        }
        if (g is "quick open" or "quick switcher" && p is "code" or "vscode" or "obsidian")
        {
            hotkey = p == "obsidian" ? "ctrl+o" : "ctrl+p";
            label = p == "obsidian" ? "Quick Switcher" : "Quick Open";
            return true;
        }
        if (g is "toggle sidebar" or "hide sidebar" or "show sidebar" && p is "code" or "vscode")
        {
            hotkey = "ctrl+b"; label = "Toggle Sidebar"; return true;
        }
        if (g is "reopen tab" or "reopen closed tab" && p is "chrome" or "msedge" or "brave" or "vivaldi" or "arc" or "chromium")
        {
            hotkey = "ctrl+shift+t"; label = "Reopen Tab"; return true;
        }
        if (g is "new folder" or "create folder" && p == "explorer")
        {
            hotkey = "ctrl+shift+n"; label = "New Folder"; return true;
        }
        return false;
    }

    public static int EstimateTokens(string text) => string.IsNullOrEmpty(text) ? 0 : (text.Length + 3) / 4;
}
