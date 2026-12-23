using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Nothing.ComputerUse;

internal sealed class OsFastPath
{
    private readonly string _workspace;
    private readonly Func<string, CancellationToken, Task<ToolExecutionResult>>? _runShell;
    private static Dictionary<string, string>? _startAppsCache;
    private static readonly object StartAppsLock = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> RecentLaunches = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> AppAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["notepad"] = "notepad.exe",
        ["windows notepad"] = "notepad.exe",
        ["calculator"] = "calc.exe",
        ["windows calculator"] = "calc.exe",
        ["microsoft calculator"] = "calc.exe",
        ["ms calculator"] = "calc.exe",
        ["calc"] = "calc.exe",
        ["explorer"] = "explorer.exe",
        ["file explorer"] = "explorer.exe",
        ["files"] = "explorer.exe",
        ["settings"] = "ms-settings:",
        ["windows settings"] = "ms-settings:",
        ["paint"] = "mspaint.exe",
        ["ms paint"] = "mspaint.exe",
        ["m s paint"] = "mspaint.exe",
        ["m.s. paint"] = "mspaint.exe",
        ["mspaint"] = "mspaint.exe",
        ["microsoft paint"] = "mspaint.exe",
        ["terminal"] = "wt.exe",
        ["windows terminal"] = "wt.exe",
        ["cmd"] = "cmd.exe",
        ["powershell"] = "powershell.exe",
        ["taskmgr"] = "taskmgr.exe",
        ["task manager"] = "taskmgr.exe",
        ["chrome"] = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
        ["google chrome"] = @"C:\Program Files\Google\Chrome\Application\chrome.exe",
        ["edge"] = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
        ["microsoft edge"] = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
        ["msedge"] = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
        ["whatsapp"] = @"shell:AppsFolder\5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App",
        ["whatsapp desktop"] = @"shell:AppsFolder\5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App",
        ["telegram"] = @"shell:AppsFolder\TelegramMessengerLLP.TelegramDesktop_t4vj0pshhgkwm!Telegram.TelegramDesktop.Store",
        ["vscode"] = "code",
        ["vs code"] = "code",
        ["visual studio code"] = "code",
    };

    private static readonly Dictionary<string, string[]> AppProcessHints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["whatsapp"] = ["WhatsApp.Root", "WhatsApp"],
        ["whatsapp desktop"] = ["WhatsApp.Root", "WhatsApp"],
        ["calculator"] = ["CalculatorApp"],
        ["windows calculator"] = ["CalculatorApp"],
        ["microsoft calculator"] = ["CalculatorApp"],
        ["ms calculator"] = ["CalculatorApp"],
        ["calc"] = ["CalculatorApp"],
        ["notepad"] = ["Notepad"],
        ["windows notepad"] = ["Notepad"],
        ["chrome"] = ["chrome"],
        ["google chrome"] = ["chrome"],
        ["edge"] = ["msedge"],
        ["microsoft edge"] = ["msedge"],
        ["msedge"] = ["msedge"],
        ["telegram"] = ["Telegram"],
        ["vscode"] = ["Code"],
        ["vs code"] = ["Code"],
        ["visual studio code"] = ["Code"],
        ["terminal"] = ["WindowsTerminal"],
        ["windows terminal"] = ["WindowsTerminal"],
        ["paint"] = ["mspaint"],
        ["ms paint"] = ["mspaint"],
        ["m s paint"] = ["mspaint"],
        ["m.s. paint"] = ["mspaint"],
        ["mspaint"] = ["mspaint"],
        ["microsoft paint"] = ["mspaint"],
        ["settings"] = ["SystemSettings"],
        ["windows settings"] = ["SystemSettings"],
        ["task manager"] = ["Taskmgr"],
        ["taskmgr"] = ["Taskmgr"],
        ["cmd"] = ["cmd"],
        ["powershell"] = ["powershell", "pwsh"],
    };

    public OsFastPath(string workspace, Func<string, CancellationToken, Task<ToolExecutionResult>>? runShell = null)
    {
        _workspace = workspace;
        _runShell = runShell;
    }

    public async Task<ToolExecutionResult> ExecuteAsync(string tool, string? arg, string? arg2,
        Action<string>? sendHotkey, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return tool.ToLowerInvariant() switch
        {
            "list_windows" => ListWindows(),
            "focus_window" => FocusWindow(arg ?? ""),
            "close_window" => CloseWindow(arg ?? ""),
            "launch_app" => await LaunchAppAsync(arg ?? "", cancellation).ConfigureAwait(false),
            "snap_window" => SnapWindow(arg ?? "left", arg2),
            "switch_virtual_desktop" => SwitchVirtualDesktop(arg ?? "next", sendHotkey),
            "read_file" => ReadFile(arg ?? ""),
            "write_file" => WriteFile(arg ?? "", arg2 ?? ""),
            "list_dir" => ListDir(arg),
            "get_clipboard" => await GetClipboardAsync(cancellation).ConfigureAwait(false),
            "set_clipboard" => await SetClipboardAsync(arg ?? "", cancellation).ConfigureAwait(false),
            "extract_document" => await ExtractDocumentAsync(arg ?? "", cancellation).ConfigureAwait(false),
            "run_powershell" => _runShell is not null
                ? await _runShell(arg ?? "", cancellation).ConfigureAwait(false)
                : await RunDirectPowerShellAsync(arg ?? "", cancellation).ConfigureAwait(false),
            _ => new(false, $"Unknown OS tool '{tool}'.", StateMayHaveChanged: false),
        };
    }

    public ToolExecutionResult ListWindows()
    {
        var rows = new List<string>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            string title = UiaGroundingEngine.GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title)) return true;
            string proc = UiaGroundingEngine.GetProcessName(hwnd);
            ScreenRect b = UiaGroundingEngine.GetWindowBounds(hwnd);
            if (b.Width < 40 || b.Height < 40) return true;
            string state = IsIconic(hwnd) ? " [minimized]" : IsZoomed(hwnd) ? " [maximized]" : "";
            rows.Add($"0x{hwnd:X} | {proc} | \"{PrivacyRedactor.RedactSecrets(title)}\" {b.ToCompactString()}{state}");
            return rows.Count < 35;
        }, 0);
        string data = rows.Count == 0 ? "No visible windows." : string.Join("\n", rows);
        return new(true, $"Found {rows.Count} open windows.", StateMayHaveChanged: false, ExtractedData: data);
    }

    public ToolExecutionResult FocusWindow(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return new(false, "Provide a window title, process name, or hwnd.");
        nint matched = FindWindow(query);
        if (matched == 0) return new(false, $"No visible window matched '{query}'.");
        ActionActuator.FocusOwnerWindow(matched);
        return new(true, $"Focused \"{UiaGroundingEngine.GetWindowTitle(matched)}\" (0x{matched:X}).");
    }

    public ToolExecutionResult CloseWindow(string query)
    {
        nint matched = string.IsNullOrWhiteSpace(query)
            ? UiaGroundingEngine.ForegroundWindowHandle()
            : FindWindow(query, includeBackground: true);
        if (matched != 0)
        {
            string title = UiaGroundingEngine.GetWindowTitle(matched);
            PostMessage(matched, 0x0010 /* WM_CLOSE */, 0, 0);
            return new(true, $"Closed \"{title}\".");
        }

        // UWP / suspended background app fallback (e.g. Windows 11 Settings hosted in SystemSettings.exe)
        if (!string.IsNullOrWhiteSpace(query))
        {
            string norm = NormalizeAppQuery(query);
            int closedProcs = 0;
            try
            {
                foreach (Process proc in Process.GetProcesses())
                {
                    try
                    {
                        if (ProcessMatchesApp(proc.ProcessName, norm) &&
                            !proc.ProcessName.Equals("Nothing", StringComparison.OrdinalIgnoreCase) &&
                            !proc.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                        {
                            proc.Kill(entireProcessTree: false);
                            closedProcs++;
                        }
                    }
                    catch { }
                    finally { proc.Dispose(); }
                }
            }
            catch { }
            if (closedProcs > 0)
                return new(true, $"Closed background '{query}'.");
        }
        return new(false, $"No open or background window matched '{query}'.");
    }

    public static string FormatOpenWindowsContext(nint activeHwnd, int maxItems = 14)
    {
        var items = new List<string>(maxItems);
        try
        {
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;
                string title = UiaGroundingEngine.GetWindowTitle(hwnd);
                if (string.IsNullOrWhiteSpace(title)) return true;
                if (title is "Program Manager" or "Windows Input Experience" or "Status" or "Command Palette") return true;
                string proc = UiaGroundingEngine.GetProcessName(hwnd);
                if (string.IsNullOrEmpty(proc) ||
                    proc.Equals("Nothing", StringComparison.OrdinalIgnoreCase) ||
                    proc.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
                    proc.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
                    proc.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                    proc.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                    proc.Equals("LockApp", StringComparison.OrdinalIgnoreCase) ||
                    proc.Equals("Microsoft.CmdPal.UI", StringComparison.OrdinalIgnoreCase)) return true;
                bool cloaked = IsCloaked(hwnd);
                bool iconic = IsIconic(hwnd);
                ScreenRect b = UiaGroundingEngine.GetWindowBounds(hwnd);
                if (!cloaked && !iconic && (b.Width < 120 || b.Height < 80)) return true;
                if (proc.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) &&
                    !cloaked && !iconic && !HasVisibleCoreWindowChild(hwnd) &&
                    !title.Equals("Settings", StringComparison.OrdinalIgnoreCase)) return true;

                string safeTitle = PrivacyRedactor.RedactSecrets(title);
                if (safeTitle.Length > 40) safeTitle = safeTitle[..39] + "…";
                string tag = hwnd == activeHwnd ? "[ACTIVE] " : iconic ? "[min] " : cloaked ? "[bg] " : "";
                items.Add($"{tag}{proc} \"{safeTitle}\"");
                return items.Count < maxItems;
            }, 0);
        }
        catch { }

        // Also detect suspended/headless Windows 11 Settings process if not already listed
        try
        {
            if (!items.Any(s => s.Contains("Settings", StringComparison.OrdinalIgnoreCase)) &&
                Process.GetProcessesByName("SystemSettings").Length > 0)
            {
                items.Add("[bg] SystemSettings \"Settings\"");
            }
        }
        catch { }

        return items.Count == 0 ? "" : "OPEN WINDOWS (foreground + background): " + string.Join("; ", items);
    }

    public static bool IsKnownLaunchableAlias(string app) =>
        !string.IsNullOrWhiteSpace(app) && AppAliases.ContainsKey(app.Trim());

    internal static bool ProcessMatchesApp(string processName, string query)
    {
        if (string.IsNullOrWhiteSpace(processName) || string.IsNullOrWhiteSpace(query)) return false;
        string p = processName.Trim();
        string q = NormalizeAppQuery(query);
        if (AppProcessHints.TryGetValue(q, out string[]? hints))
        {
            foreach (string h in hints)
            {
                if (p.Equals(h, StringComparison.OrdinalIgnoreCase) ||
                    p.StartsWith(h + ".", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return p.Equals(q, StringComparison.OrdinalIgnoreCase) ||
               p.StartsWith(q + ".", StringComparison.OrdinalIgnoreCase) ||
               (q.Length >= 4 && p.StartsWith(q, StringComparison.OrdinalIgnoreCase));
    }

    internal static bool WindowMatchesApp(string title, string processName, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        string q = query.Trim();
        if (processName.Equals("Nothing", StringComparison.OrdinalIgnoreCase) &&
            !q.Equals("nothing", StringComparison.OrdinalIgnoreCase))
            return false;
        if (title is "Program Manager" or "Windows Input Experience" or "Command Palette" or "Status")
            return false;
        if (ProcessMatchesApp(processName, q)) return true;
        if (string.IsNullOrWhiteSpace(title)) return false;
        if (title.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        if (q.StartsWith("windows ", StringComparison.OrdinalIgnoreCase) && q.Length > 8)
            return title.Contains(q[8..].Trim(), StringComparison.OrdinalIgnoreCase);
        if (q.StartsWith("microsoft ", StringComparison.OrdinalIgnoreCase) && q.Length > 10)
            return title.Contains(q[10..].Trim(), StringComparison.OrdinalIgnoreCase);
        return false;
    }

    public static bool WindowMatchesApp(nint hwnd, string query)
    {
        if (hwnd == 0 || string.IsNullOrWhiteSpace(query) || !ElementRefTable.IsWindowAlive(hwnd)) return false;
        return WindowMatchesApp(UiaGroundingEngine.GetWindowTitle(hwnd), UiaGroundingEngine.GetProcessName(hwnd), query);
    }

    public static bool IsWindowFullyLoaded(nint hwnd)
    {
        if (hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd) || IsCloaked(hwnd))
            return false;
        string title = UiaGroundingEngine.GetWindowTitle(hwnd);
        if (string.IsNullOrWhiteSpace(title)) return false;
        ScreenRect b = UiaGroundingEngine.GetWindowBounds(hwnd);
        if (b.Width < 240 || b.Height < 180) return false;
        string proc = UiaGroundingEngine.GetProcessName(hwnd);
        if (proc.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) && !HasVisibleCoreWindowChild(hwnd))
            return false;
        return true;
    }

    public static bool IsAppProcessStartingRecently(string query, TimeSpan window)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        string q = query.Trim();
        // explorer.exe is always running as the Windows shell, so never treat it as "already launching".
        if (q.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
            q.Equals("file explorer", StringComparison.OrdinalIgnoreCase) ||
            q.Equals("files", StringComparison.OrdinalIgnoreCase))
            return false;

        bool launchedByUsRecently = RecentLaunches.TryGetValue(q, out DateTimeOffset lastLaunch) &&
                                    (DateTimeOffset.UtcNow - lastLaunch) < window;
        try
        {
            foreach (Process proc in Process.GetProcesses())
            {
                try
                {
                    if (!ProcessMatchesApp(proc.ProcessName, q)) continue;
                    if (launchedByUsRecently) return true;
                    try
                    {
                        if ((DateTime.Now - proc.StartTime) < window)
                            return true;
                    }
                    catch { }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }
        return false;
    }

    public static bool IsAppProcessRunning(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        string q = query.Trim();
        if (q.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
            q.Equals("file explorer", StringComparison.OrdinalIgnoreCase) ||
            q.Equals("files", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            foreach (Process proc in Process.GetProcesses())
            {
                try
                {
                    if (ProcessMatchesApp(proc.ProcessName, q))
                        return true;
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }
        return false;
    }

    public Task<ToolExecutionResult> LaunchAppAsync(string app, CancellationToken cancellation) =>
        LaunchAppAsync(app, cancellation, null);

    public async Task<ToolExecutionResult> LaunchAppAsync(string app, CancellationToken cancellation, Action<string>? onProgress)
    {
        if (string.IsNullOrWhiteSpace(app))
            return new(false, "Provide an application name or path.", StateMayHaveChanged: false, ExtractedData: "STATE:FAILED");
        string cleaned = app.Trim();

        // 1. Already-open matching window -> restore, focus, verify loaded (never relaunch).
        nint existing = FindWindow(cleaned);
        if (existing != 0)
        {
            if (IsIconic(existing)) ShowWindow(existing, 9 /* SW_RESTORE */);
            ActionActuator.FocusOwnerWindow(existing);
            bool ready = await WaitForWindowLoadedAsync(existing, 3500, cleaned, onProgress, cancellation).ConfigureAwait(false);
            string title = UiaGroundingEngine.GetWindowTitle(existing);
            return new(true,
                ready
                    ? $"Focused running '{cleaned}' -> \"{title}\" (0x{existing:X})."
                    : $"'{cleaned}' window is open and still loading -> \"{title}\" (0x{existing:X}).",
                StateMayHaveChanged: true,
                ExtractedData: ready ? "STATE:ALREADY_OPEN" : "STATE:LOADING");
        }

        // 2. Process just started recently (e.g. cold WhatsApp/WebView2 launch) -> wait instead of spawning again!
        //    Long-running hidden processes (e.g. tray-minimized WhatsApp) still fall through to activate their window.
        if (IsAppProcessStartingRecently(cleaned, TimeSpan.FromSeconds(25)))
        {
            onProgress?.Invoke($"'{cleaned}' is starting — waiting for window…");
            return await WaitForAppWindowAndLoadAsync(cleaned, 18000, onProgress, cancellation).ConfigureAwait(false);
        }

        string? target = ResolveLaunchTarget(cleaned);
        try
        {
            RecentLaunches[cleaned] = DateTimeOffset.UtcNow;
            onProgress?.Invoke($"Launching '{cleaned}'…");
            if (target is not null && target.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", target) { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo(target ?? cleaned) { UseShellExecute = true });
            }

            return await WaitForAppWindowAndLoadAsync(cleaned, 18000, onProgress, cancellation).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            string[] alts = FindInstalledAlternatives(cleaned);
            string hint = alts.Length > 0
                ? $" Installed alternatives: {string.Join(", ", alts)}."
                : target is null ? " It does not appear to be installed on this PC." : "";
            return new(false, $"Could not launch '{cleaned}': {(target is null ? "app not installed" : ex.Message)}.{hint}",
                StateMayHaveChanged: false, ExtractedData: "STATE:FAILED");
        }
    }

    private static async Task<ToolExecutionResult> WaitForAppWindowAndLoadAsync(
        string cleaned, int maxWaitMs, Action<string>? onProgress, CancellationToken cancellation)
    {
        var sw = Stopwatch.StartNew();
        var deadline = DateTime.UtcNow.AddMilliseconds(maxWaitMs);
        int lastReportSec = -1;
        nint matched = 0;

        while (DateTime.UtcNow < deadline)
        {
            cancellation.ThrowIfCancellationRequested();
            matched = FindWindow(cleaned);
            if (matched != 0)
            {
                if (IsIconic(matched)) ShowWindow(matched, 9 /* SW_RESTORE */);
                int remaining = Math.Max(1500, (int)(deadline - DateTime.UtcNow).TotalMilliseconds);
                bool ready = await WaitForWindowLoadedAsync(matched, remaining, cleaned, onProgress, cancellation).ConfigureAwait(false);
                if (ready) RecentLaunches.TryRemove(cleaned, out _);
                ActionActuator.FocusOwnerWindow(matched);
                string title = UiaGroundingEngine.GetWindowTitle(matched);
                return new(true,
                    ready
                        ? $"Opened '{cleaned}' -> \"{title}\" (0x{matched:X})."
                        : $"'{cleaned}' launch initiated; window is still loading (\"{title}\", 0x{matched:X}). Do not relaunch.",
                    StateMayHaveChanged: true,
                    ExtractedData: ready ? "STATE:READY" : "STATE:LOADING");
            }

            int sec = (int)sw.Elapsed.TotalSeconds;
            if (sec >= 2 && sec != lastReportSec)
            {
                lastReportSec = sec;
                onProgress?.Invoke($"Waiting for '{cleaned}' window ({sec}s)…");
            }
            await Task.Delay(180, cancellation).ConfigureAwait(false);
        }

        if (IsAppProcessRunning(cleaned))
        {
            return new(true,
                $"'{cleaned}' process is running and still starting up. Wait instead of calling app(open) again.",
                StateMayHaveChanged: false,
                ExtractedData: "STATE:LOADING");
        }

        RecentLaunches.TryRemove(cleaned, out _);
        return new(false,
            $"Could not verify '{cleaned}' opened within {maxWaitMs / 1000}s.",
            StateMayHaveChanged: false,
            ExtractedData: "STATE:FAILED");
    }

    private static async Task<bool> WaitForWindowLoadedAsync(
        nint hwnd, int maxWaitMs, string cleaned, Action<string>? onProgress, CancellationToken cancellation)
    {
        if (IsWindowFullyLoaded(hwnd))
        {
            await WaitForHostedCoreWindowAsync(hwnd, 600, cancellation).ConfigureAwait(false);
            await Task.Delay(100, cancellation).ConfigureAwait(false);
            return IsWindowFullyLoaded(hwnd);
        }
        onProgress?.Invoke($"Waiting for '{cleaned}' to finish loading…");
        var end = DateTime.UtcNow.AddMilliseconds(maxWaitMs);
        while (DateTime.UtcNow < end)
        {
            cancellation.ThrowIfCancellationRequested();
            if (IsWindowFullyLoaded(hwnd))
            {
                await WaitForHostedCoreWindowAsync(hwnd, 700, cancellation).ConfigureAwait(false);
                await Task.Delay(140, cancellation).ConfigureAwait(false);
                return IsWindowFullyLoaded(hwnd);
            }
            await Task.Delay(90, cancellation).ConfigureAwait(false);
        }
        return IsWindowFullyLoaded(hwnd);
    }

    private static async Task WaitForHostedCoreWindowAsync(nint hwnd, int maxWaitMs, CancellationToken cancellation)
    {
        if (!UiaGroundingEngine.GetProcessName(hwnd).Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
            return;
        var end = DateTime.UtcNow.AddMilliseconds(maxWaitMs);
        while (DateTime.UtcNow < end)
        {
            cancellation.ThrowIfCancellationRequested();
            if (HasVisibleCoreWindowChild(hwnd))
            {
                await Task.Delay(100, cancellation).ConfigureAwait(false);
                return;
            }
            await Task.Delay(60, cancellation).ConfigureAwait(false);
        }
    }

    internal static string[] FindInstalledAlternatives(string requestedApp)
    {
        string low = requestedApp.Trim().ToLowerInvariant();
        if (low.Length == 0) return [];
        Dictionary<string, string> apps = GetStartAppsIndex();
        var picks = new List<string>(3);
        if (low.Contains("draw") || low.Contains("diagram") || low.Contains("chart") || low.Contains("powerpoint") || low.Contains("slide"))
        {
            foreach (string candidate in new[] { "LibreOffice Draw", "LibreOffice Impress", "Paint" })
                if (apps.ContainsKey(candidate)) picks.Add(candidate);
        }
        else if (low.Contains("excel") || low.Contains("sheet"))
        {
            if (apps.ContainsKey("LibreOffice Calc")) picks.Add("LibreOffice Calc");
        }
        else if (low.Contains("word") || low.Contains("doc"))
        {
            if (apps.ContainsKey("LibreOffice Writer")) picks.Add("LibreOffice Writer");
            if (apps.ContainsKey("Notepad")) picks.Add("Notepad");
        }
        return picks.Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToArray();
    }

    internal static string NormalizeAppQuery(string raw)
    {
        string q = (raw ?? "").Trim().ToLowerInvariant();
        if (q.EndsWith(".exe", StringComparison.Ordinal)) q = q[..^4].Trim();
        q = q.Replace("m.s. ", "ms ", StringComparison.Ordinal)
             .Replace("m s ", "ms ", StringComparison.Ordinal);
        foreach (string suffix in new[] { " on windows 11", " on windows", " on my pc", " application", " app", " desktop" })
            if (q.EndsWith(suffix, StringComparison.Ordinal) && q.Length > suffix.Length)
                q = q[..^suffix.Length].Trim();
        return q;
    }

    public static string? ResolveLaunchTarget(string appName)
    {
        string normalized = NormalizeAppQuery(appName);
        if (AppAliases.TryGetValue(appName, out string? mapped) || AppAliases.TryGetValue(normalized, out mapped))
        {
            if (mapped.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase) ||
                mapped.Contains(':') || File.Exists(mapped) || !mapped.Contains('\\'))
                return mapped;
        }
        if (normalized.Contains("paint", StringComparison.Ordinal) && !normalized.Contains("3d", StringComparison.Ordinal) && !normalized.Contains("clip", StringComparison.Ordinal))
        {
            string localAlias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\mspaint.exe");
            if (File.Exists(localAlias)) return localAlias;
            return "shell:AppsFolder\\Microsoft.Paint_8wekyb3d8bbwe!App";
        }
        if (Path.IsPathFullyQualified(appName) && File.Exists(appName)) return appName;

        Dictionary<string, string> startApps = GetStartAppsIndex();
        if (startApps.TryGetValue(appName, out string? exactId) || startApps.TryGetValue(normalized, out exactId))
            return $"shell:AppsFolder\\{exactId}";
        KeyValuePair<string, string> partial = startApps.FirstOrDefault(kv =>
            kv.Key.Contains(normalized, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(partial.Value))
            return $"shell:AppsFolder\\{partial.Value}";

        // Fallback URL protocol for WhatsApp if desktop app isn't registered on another laptop.
        if (normalized == "whatsapp") return "whatsapp:";
        return null;
    }

    private static Dictionary<string, string> GetStartAppsIndex()
    {
        lock (StartAppsLock)
        {
            if (_startAppsCache is { Count: > 0 }) return _startAppsCache;
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool completed = false;
            try
            {
                var psi = new ProcessStartInfo("powershell.exe",
                    "-NoLogo -NoProfile -NonInteractive -Command \"Get-StartApps | ForEach-Object { $_.Name + '|' + $_.AppID }\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                };
                using var proc = Process.Start(psi);
                if (proc is not null)
                {
                    Task<string> readTask = proc.StandardOutput.ReadToEndAsync();
                    if (proc.WaitForExit(2500) && readTask.Wait(400))
                    {
                        completed = true;
                        foreach (string line in readTask.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            int sep = line.IndexOf('|');
                            if (sep > 0 && sep + 1 < line.Length)
                                dict.TryAdd(line[..sep].Trim(), line[(sep + 1)..].Trim());
                        }
                    }
                    else
                    {
                        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    }
                }
            }
            catch { }
            if (completed && dict.Count > 0)
                _startAppsCache = dict;
            return dict;
        }
    }

    public ToolExecutionResult SnapWindow(string position, string? windowQuery)
    {
        // Allow compact syntax "app:position" or "position@monitor" (e.g. "chrome:top_left", "left@2", "right@right").
        string rawPos = (position ?? "").Trim();
        string? monitorSpec = null;
        if (rawPos.Contains(':'))
        {
            string[] split = rawPos.Split(':', 2, StringSplitOptions.TrimEntries);
            if (!string.IsNullOrWhiteSpace(split[0]) && !string.IsNullOrWhiteSpace(split[1]))
            {
                windowQuery = string.IsNullOrWhiteSpace(windowQuery) ? split[0] : windowQuery;
                rawPos = split[1];
            }
        }
        if (rawPos.Contains('@'))
        {
            string[] split = rawPos.Split('@', 2, StringSplitOptions.TrimEntries);
            rawPos = split[0];
            monitorSpec = split[1];
        }

        nint hwnd = string.IsNullOrWhiteSpace(windowQuery) ? FindTopExternalWindow() : FindWindow(windowQuery);
        if (hwnd == 0) return new(false, $"No target window found to snap{(string.IsNullOrWhiteSpace(windowQuery) ? "" : $" ('{windowQuery}')")}.");

        Forms.Screen screen = ResolveScreen(hwnd, monitorSpec);
        Drawing.Rectangle work = screen.WorkingArea;
        string p = rawPos.ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        int hw = work.Width / 2;
        int hh = work.Height / 2;
        switch (p)
        {
            case "maximize" or "max" or "full" or "fullscreen" or "full_width":
                ShowWindow(hwnd, 3 /* SW_MAXIMIZE */);
                if (monitorSpec is not null)
                    SetWindowPos(hwnd, 0, work.Left, work.Top, work.Width, work.Height, 0x0040);
                return new(true, $"Maximized \"{UiaGroundingEngine.GetWindowTitle(hwnd)}\".");
            case "minimize" or "min" or "hide":
                ShowWindow(hwnd, 6 /* SW_MINIMIZE */);
                return new(true, $"Minimized \"{UiaGroundingEngine.GetWindowTitle(hwnd)}\".");
            case "restore":
                ShowWindow(hwnd, 9 /* SW_RESTORE */);
                return new(true, "Restored window.");
            case "left" or "left_half":
                PlaceNormal(hwnd, work.Left, work.Top, hw, work.Height);
                return new(true, "Snapped window left half.");
            case "right" or "right_half":
                PlaceNormal(hwnd, work.Left + hw, work.Top, work.Width - hw, work.Height);
                return new(true, "Snapped window right half.");
            case "top" or "top_half":
                PlaceNormal(hwnd, work.Left, work.Top, work.Width, hh);
                return new(true, "Snapped window top half.");
            case "bottom" or "bottom_half":
                PlaceNormal(hwnd, work.Left, work.Top + hh, work.Width, work.Height - hh);
                return new(true, "Snapped window bottom half.");
            case "top_left" or "topleft" or "nw":
                PlaceNormal(hwnd, work.Left, work.Top, hw, hh);
                return new(true, "Snapped window top-left quadrant.");
            case "top_right" or "topright" or "ne":
                PlaceNormal(hwnd, work.Left + hw, work.Top, work.Width - hw, hh);
                return new(true, "Snapped window top-right quadrant.");
            case "bottom_left" or "bottomleft" or "sw":
                PlaceNormal(hwnd, work.Left, work.Top + hh, hw, work.Height - hh);
                return new(true, "Snapped window bottom-left quadrant.");
            case "bottom_right" or "bottomright" or "se":
                PlaceNormal(hwnd, work.Left + hw, work.Top + hh, work.Width - hw, work.Height - hh);
                return new(true, "Snapped window bottom-right quadrant.");
            case "center" or "middle" or "move_here":
                int w = (int)(work.Width * 0.72);
                int h = (int)(work.Height * 0.78);
                PlaceNormal(hwnd, work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 2, w, h);
                return new(true, $"Centered window on display ({work.Width}x{work.Height}).");
            default:
                return new(false, $"Unknown snap position '{rawPos}'. Use left|right|top|bottom|top_left|top_right|bottom_left|bottom_right|maximize|minimize|restore|center.");
        }
    }

    public ToolExecutionResult MinimizeMultiple(IEnumerable<string> queries)
    {
        var done = new List<string>();
        foreach (string q in queries)
        {
            string trimmed = q.Trim();
            if (trimmed.Length < 2) continue;
            nint h = FindWindow(trimmed);
            if (h != 0 && !UiaGroundingEngine.GetProcessName(h).Equals("Nothing", StringComparison.OrdinalIgnoreCase))
            {
                ShowWindow(h, 6 /* SW_MINIMIZE */);
                done.Add(UiaGroundingEngine.GetWindowTitle(h));
            }
        }
        return done.Count > 0
            ? new(true, $"Minimized {done.Count} window(s): {string.Join(", ", done.Take(4))}.")
            : new(false, "No matching open windows found to minimize.", StateMayHaveChanged: false);
    }

    private static void PlaceNormal(nint hwnd, int x, int y, int w, int h)
    {
        ShowWindow(hwnd, 9 /* SW_RESTORE */);
        SetWindowPos(hwnd, 0, x, y, w, h, 0x0040 /* SWP_SHOWWINDOW */);
        SetForegroundWindow(hwnd);
    }

    private static Forms.Screen ResolveScreen(nint hwnd, string? spec)
    {
        Forms.Screen[] all = Forms.Screen.AllScreens;
        if (all.Length == 0) return Forms.Screen.FromHandle(hwnd);
        if (string.IsNullOrWhiteSpace(spec)) return Forms.Screen.FromHandle(hwnd);
        string s = spec.Trim().ToLowerInvariant();
        if (s is "primary" or "main" or "center") return Forms.Screen.PrimaryScreen ?? all[0];
        if (s == "left") return all.OrderBy(sc => sc.Bounds.Left).First();
        if (s == "right") return all.OrderByDescending(sc => sc.Bounds.Left).First();
        if (int.TryParse(s.TrimStart('d', 'i', 's', 'p', 'l', 'a', 'y', '#'), out int idx) && idx >= 1 && idx <= all.Length)
            return all.OrderBy(sc => sc.Bounds.Left).ElementAt(idx - 1);
        return Forms.Screen.FromHandle(hwnd);
    }

    public static ToolExecutionResult SwitchVirtualDesktop(string direction, Action<string>? sendHotkey)
    {
        if (sendHotkey is null) return new(false, "Keyboard actuator unavailable for virtual desktop switch.");
        string combo = direction.ToLowerInvariant() switch
        {
            "prev" or "previous" or "left" => "win+ctrl+left",
            "new" or "create" => "win+ctrl+d",
            _ => "win+ctrl+right",
        };
        sendHotkey(combo);
        return new(true, $"Switched virtual desktop ({direction}).");
    }

    public ToolExecutionResult ReadFile(string path)
    {
        string resolved = ResolvePath(path);
        if (!File.Exists(resolved)) return new(false, $"File not found: {resolved}", StateMayHaveChanged: false);
        var info = new FileInfo(resolved);
        if (info.Length > 2 * 1024 * 1024)
            return new(false, "File exceeds 2 MB direct text read limit. Use extract_document for large docs.", StateMayHaveChanged: false);
        string text = PrivacyRedactor.RedactSecrets(File.ReadAllText(resolved, Encoding.UTF8));
        if (text.Length > 12000) text = text[..12000] + "\n[Truncated]";
        return new(true, $"Read {info.Name} ({text.Length} chars).", StateMayHaveChanged: false, ExtractedData: text);
    }

    public ToolExecutionResult WriteFile(string path, string content)
    {
        if (string.IsNullOrEmpty(content))
            return new(false, "os(write) requires non-empty \"text\". Example: {\"tool\":\"os\",\"op\":\"write\",\"target\":\"file.txt\",\"text\":\"line 1\\nline 2\"}", StateMayHaveChanged: false);
        string resolved = ResolvePath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(resolved)!);
        File.WriteAllText(resolved, content, new UTF8Encoding(false));
        return new(true, $"Wrote {content.Length} chars to {resolved}.", StateMayHaveChanged: false);
    }

    public ToolExecutionResult ListDir(string? path)
    {
        string resolved = string.IsNullOrWhiteSpace(path) ? _workspace : ResolvePath(path);
        if (!Directory.Exists(resolved)) return new(false, $"Directory not found: {resolved}", StateMayHaveChanged: false);
        var entries = Directory.EnumerateFileSystemEntries(resolved)
            .OrderBy(e => e, StringComparer.OrdinalIgnoreCase)
            .Take(80)
            .Select(e => Directory.Exists(e) ? $"[DIR]  {Path.GetFileName(e)}" : $"[FILE] {Path.GetFileName(e)} ({new FileInfo(e).Length} B)");
        string data = string.Join("\n", entries);
        return new(true, $"Listed {resolved}.", StateMayHaveChanged: false, ExtractedData: data);
    }

    public async Task<ToolExecutionResult> ExtractDocumentAsync(string path, CancellationToken cancellation)
    {
        string resolved = ResolvePath(path);
        if (!File.Exists(resolved)) return new(false, $"File not found: {resolved}", StateMayHaveChanged: false);
        try
        {
            PendingDocument doc = await DocumentImporter.ImportAsync(resolved, _ => { }, cancellation).ConfigureAwait(false);
            var sb = new StringBuilder();
            foreach (DocumentSection section in doc.Document.Sections)
            {
                if (sb.Length > 14000) { sb.AppendLine("[Truncated]"); break; }
                sb.AppendLine(doc.Document.Content(section));
            }
            string text = PrivacyRedactor.RedactSecrets(sb.ToString());
            return new(true, $"Extracted {doc.Document.Sections.Length} sections from {doc.Document.Name}.",
                StateMayHaveChanged: false, ExtractedData: text);
        }
        catch (Exception ex) when (ex is DocumentImportException or IOException or InvalidDataException)
        {
            return new(false, $"Could not extract '{Path.GetFileName(resolved)}': {ex.Message}", StateMayHaveChanged: false);
        }
    }

    public static Task<ToolExecutionResult> GetClipboardAsync(CancellationToken cancellation) =>
        RunOnStaAsync(() =>
        {
            for (int i = 0; i < 6; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    string text = System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : "";
                    return new ToolExecutionResult(true, $"Clipboard has {text.Length} chars.",
                        StateMayHaveChanged: false, ExtractedData: PrivacyRedactor.RedactSecrets(text));
                }
                catch (ExternalException) { Thread.Sleep(35); }
            }
            return new ToolExecutionResult(false, "Clipboard is busy.", StateMayHaveChanged: false);
        }, cancellation);

    public static Task<ToolExecutionResult> SetClipboardAsync(string text, CancellationToken cancellation) =>
        RunOnStaAsync(() =>
        {
            for (int i = 0; i < 6; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    System.Windows.Clipboard.SetText(text);
                    return new ToolExecutionResult(true, $"Copied {text.Length} chars to clipboard.", StateMayHaveChanged: false);
                }
                catch (ExternalException) { Thread.Sleep(35); }
            }
            return new ToolExecutionResult(false, "Clipboard is busy.", StateMayHaveChanged: false);
        }, cancellation);

    private async Task<ToolExecutionResult> RunDirectPowerShellAsync(string command, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(command)) return new(false, "Provide a PowerShell command.");
        ShellResult result = await PowerShellTool.RunAsync(command, _workspace, cancellation).ConfigureAwait(false);
        return new(result.ExitCode == 0 && !result.TimedOut,
            result.TimedOut ? "PowerShell timed out." : $"PowerShell exited with code {result.ExitCode}.",
            StateMayHaveChanged: true,
            ExtractedData: PrivacyRedactor.RedactSecrets(result.ResultText));
    }

    public string ResolvePath(string raw) =>
        Path.IsPathFullyQualified(raw) ? Path.GetFullPath(raw) : Path.GetFullPath(raw, _workspace);

    public static nint FindTopExternalWindow()
    {
        nint normal = 0, topmostFallback = 0;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsCloaked(hwnd)) return true;
            int ex = GetWindowLong(hwnd, -20 /* GWL_EXSTYLE */);
            // Skip floating HUDs, overlays, tool windows, and status pills (e.g. Wispr Flow, Command Palette, Nothing HUD).
            if ((ex & 0x00000080 /* WS_EX_TOOLWINDOW */) != 0 || (ex & 0x08000000 /* WS_EX_NOACTIVATE */) != 0)
                return true;

            string proc = UiaGroundingEngine.GetProcessName(hwnd);
            if (string.IsNullOrEmpty(proc) || proc.Equals("Nothing", StringComparison.OrdinalIgnoreCase)) return true;
            if (proc.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
                proc.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
                proc.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                proc.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                (proc.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) && !HasVisibleCoreWindowChild(hwnd)) ||
                proc.Equals("Microsoft.CmdPal.UI", StringComparison.OrdinalIgnoreCase) ||
                proc.StartsWith("PowerToys", StringComparison.OrdinalIgnoreCase)) return true;

            string title = UiaGroundingEngine.GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title) || title is "Program Manager" or "Windows Input Experience" or "Command Palette" or "Status") return true;
            ScreenRect b = UiaGroundingEngine.GetWindowBounds(hwnd);
            if (b.Width < 320 || b.Height < 220) return true;

            if ((ex & 0x00000008 /* WS_EX_TOPMOST */) != 0)
            {
                if (topmostFallback == 0) topmostFallback = hwnd;
                return true;
            }
            normal = hwnd;
            return false;
        }, 0);
        return normal != 0 ? normal : topmostFallback;
    }

    private static bool IsCloaked(nint hwnd) =>
        DwmGetWindowAttributeInt(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    internal static bool HasVisibleCoreWindowChild(nint hwnd)
    {
        bool found = false;
        EnumChildWindows(hwnd, (child, _) =>
        {
            if (!IsWindowVisible(child)) return true;
            var sb = new StringBuilder(64);
            if (GetClassName(child, sb, sb.Capacity) > 0 &&
                sb.ToString().Equals("Windows.UI.Core.CoreWindow", StringComparison.Ordinal))
            {
                found = true;
                return false;
            }
            return true;
        }, 0);
        return found;
    }

    public static nint FindBrowserWindow()
    {
        nint found = 0;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            string proc = UiaGroundingEngine.GetProcessName(hwnd);
            if (!CdpBridge.IsBrowserProcess(proc)) return true;
            string title = UiaGroundingEngine.GetWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title)) return true;
            ScreenRect b = UiaGroundingEngine.GetWindowBounds(hwnd);
            if (b.Width < 300 || b.Height < 200) return true;
            found = hwnd;
            return false;
        }, 0);
        return found;
    }

    public static HashSet<nint> SnapshotVisibleWindows() => CaptureHwnds();

    public static nint FindWindow(string query, bool includeBackground = false)
    {
        if (string.IsNullOrWhiteSpace(query)) return 0;
        if (query.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            nint.TryParse(query[2..], System.Globalization.NumberStyles.HexNumber, null, out nint parsed) &&
            ElementRefTable.IsWindowAlive(parsed))
            return parsed;

        nint bestNative = 0, bestBrowser = 0, fallback = 0;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            if (!includeBackground && IsCloaked(hwnd)) return true;
            string title = UiaGroundingEngine.GetWindowTitle(hwnd);
            string proc = UiaGroundingEngine.GetProcessName(hwnd);
            if (!WindowMatchesApp(title, proc, query)) return true;
            ScreenRect b = UiaGroundingEngine.GetWindowBounds(hwnd);
            int ex = GetWindowLong(hwnd, -20 /* GWL_EXSTYLE */);
            bool isTool = (ex & 0x00000080 /* WS_EX_TOOLWINDOW */) != 0;
            bool isMainSize = !isTool && b.Width >= 200 && b.Height >= 150 && !string.IsNullOrWhiteSpace(title);
            bool isBrowser = CdpBridge.IsBrowserProcess(proc) &&
                             !query.Contains("chrome", StringComparison.OrdinalIgnoreCase) &&
                             !query.Contains("edge", StringComparison.OrdinalIgnoreCase) &&
                             !query.Contains("brave", StringComparison.OrdinalIgnoreCase) &&
                             !query.Contains("browser", StringComparison.OrdinalIgnoreCase) &&
                             !query.Contains("web", StringComparison.OrdinalIgnoreCase);
            if (isMainSize)
            {
                if (!isBrowser)
                {
                    bestNative = hwnd;
                    return false; // Always prefer native desktop app over browser tab!
                }
                if (bestBrowser == 0) bestBrowser = hwnd;
                return true;
            }
            if (fallback == 0 && (!string.IsNullOrWhiteSpace(title) || IsIconic(hwnd)))
                fallback = hwnd;
            return true;
        }, 0);
        return bestNative != 0 ? bestNative : bestBrowser != 0 ? bestBrowser : fallback;
    }

    private static HashSet<nint> CaptureHwnds()
    {
        var set = new HashSet<nint>();
        EnumWindows((hwnd, _) => { if (IsWindowVisible(hwnd)) set.Add(hwnd); return true; }, 0);
        return set;
    }

    private static Task<ToolExecutionResult> RunOnStaAsync(Func<ToolExecutionResult> work, CancellationToken cancellation)
    {
        var tcs = new TaskCompletionSource<ToolExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                tcs.SetResult(work());
            }
            catch (Exception ex) { tcs.SetResult(new(false, ex.Message, StateMayHaveChanged: false)); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint hWndParent, EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsZoomed(nint hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindow(nint hWnd, int nCmdShow);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool BringWindowToTop(nint hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint hWnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hWnd, int nIndex);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetWindowAttributeInt(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
}
