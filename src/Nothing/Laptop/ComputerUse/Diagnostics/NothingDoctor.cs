#if NOTHING_LAPTOP
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Windows.Media.Ocr;
using Windows.Media.SpeechSynthesis;

namespace Nothing.ComputerUse;

internal enum DoctorStatus { Ok, Warn, Fail }

internal sealed record DoctorCheck(string Name, DoctorStatus Status, string Detail, string? FixHint = null);

internal sealed record DoctorReport(DoctorCheck[] Checks, DateTimeOffset TimestampUtc)
{
    public int OkCount => Checks.Count(c => c.Status == DoctorStatus.Ok);
    public int WarnCount => Checks.Count(c => c.Status == DoctorStatus.Warn);
    public int FailCount => Checks.Count(c => c.Status == DoctorStatus.Fail);

    public string FormatPlainText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Nothing Doctor Report — {TimestampUtc:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine(new string('-', 62));
        foreach (DoctorCheck c in Checks)
        {
            string tag = c.Status switch
            {
                DoctorStatus.Ok => "[OK]  ",
                DoctorStatus.Warn => "[WARN]",
                _ => "[FAIL]",
            };
            sb.AppendLine($"{tag} {c.Name}: {c.Detail}");
            if (!string.IsNullOrWhiteSpace(c.FixHint) && c.Status != DoctorStatus.Ok)
                sb.AppendLine($"       Fix: {c.FixHint}");
        }
        sb.AppendLine(new string('-', 62));
        sb.AppendLine($"Summary: {OkCount} OK, {WarnCount} warning(s), {FailCount} failure(s).");
        return sb.ToString();
    }
}

/// <summary>
/// Built-in non-destructive system health check (`Nothing.exe --doctor` and Settings -> Run Health Check).
/// Gracefully handles missing optional tools (Python, Parakeet, Whisper, OCR packs, llama-server) without throwing.
/// Never reads or prints secrets, tokens, API keys, or sensitive window titles.
/// </summary>
internal static class NothingDoctor
{
    public static DoctorReport RunAll(
        string? appBaseDir = null,
        string? dataDir = null,
        bool blackoutEnabled = true,
        bool? chatGptSignedIn = null,
        bool includeLiveCaptureProbe = true)
    {
        string baseDir = appBaseDir ?? AppPaths.Discover().Root;
        string resolvedData = dataDir ?? Path.Combine(baseDir, "Data");
        var checks = new List<DoctorCheck>(12);

        // 1. Windows version & DPI
        checks.Add(CheckWindowsAndDpi());

        // 2. Capture health & latency (DXGI vs BitBlt)
        if (includeLiveCaptureProbe)
            checks.Add(CheckScreenCapture(blackoutEnabled));
        else
            checks.Add(new("Screen Capture", DoctorStatus.Ok, "Probe skipped (offline/test mode)."));

        // 3. Sensitive-window blackout status
        checks.Add(CheckSensitiveBlackout(blackoutEnabled));

        // 4. UIA3 responsiveness
        checks.Add(CheckUia3());

        // 5. Chrome/Edge CDP availability (loopback only)
        checks.Add(CheckCdpLoopback());

        // 6. OCR language packs
        checks.Add(CheckOcrPacks());

        // 7. Microphone & STT backend
        checks.Add(CheckMicAndStt(baseDir));

        // 8. TTS (Edge Neural / Windows OneCore voices)
        checks.Add(CheckTts());

        // 9. llama-server binary & Vulkan runtime presence
        checks.Add(CheckLlamaServerAndVulkan(baseDir));

        // 10. ChatGPT OAuth token status (never prints token contents)
        checks.Add(CheckChatGptAuth(resolvedData, chatGptSignedIn));

        // 11. Loopback port 17870 status (actually verifies Nothing /health when occupied)
        checks.Add(CheckLocalServerPort(LocalServer.Port));

        // 12. Local API & MCP settings file metadata (never prints or decrypts keys)
        checks.Add(CheckLocalAccessMetadata(resolvedData));

        // 13. External MCP client configuration schema check
        checks.Add(CheckExternalMcpConfig(resolvedData));

        // 14. Optional local image generation engine check
        checks.Add(CheckImageEngine(baseDir));

        return new DoctorReport(checks.ToArray(), DateTimeOffset.Now);
    }

    private static DoctorCheck CheckWindowsAndDpi()
    {
        try
        {
            var os = Environment.OSVersion.Version;
            bool win11 = os.Build >= 22000;
            bool win10 = os.Major >= 10 && os.Build >= 19041;
            int dpi = 96;
            try { dpi = (int)GetDpiForSystem(); } catch { }
            int scalePct = (int)Math.Round(dpi * 100.0 / 96.0);
            string arch = RuntimeInformation.ProcessArchitecture.ToString();
            return win10
                ? new("Windows & DPI", DoctorStatus.Ok, $"{(win11 ? "Windows 11" : "Windows 10")} build {os.Build} ({arch}), system DPI {dpi} ({scalePct}%).")
                : new("Windows & DPI", DoctorStatus.Warn, $"OS build {os.Build} is older than recommended 19041 ({arch}).",
                    "Upgrade to Windows 10 2004+ or Windows 11 for full UIA3/OCR/WDA_EXCLUDEFROMCAPTURE support.");
        }
        catch (Exception ex)
        {
            return new("Windows & DPI", DoctorStatus.Warn, $"Could not read OS/DPI info: {ex.Message}");
        }
    }

    private static DoctorCheck CheckScreenCapture(bool blackoutEnabled)
    {
        try
        {
            using var engine = new ScreenCaptureEngine { BlackoutSensitiveWindows = blackoutEnabled };
            var coldSw = Stopwatch.StartNew();
            CapturedFrame? first = engine.CaptureScreenRect(new ScreenRect(0, 0, 256, 256));
            coldSw.Stop();
            if (first is null)
                return new("Screen Capture", DoctorStatus.Fail, "Both DXGI and BitBlt returned null for 256x256 probe.",
                    "Run inside an interactive desktop session (not locked or headless Session 0).");
            var warmSw = Stopwatch.StartNew();
            CapturedFrame? second = engine.CaptureScreenRect(new ScreenRect(0, 0, 256, 256));
            warmSw.Stop();
            double warmMs = warmSw.Elapsed.TotalMilliseconds;
            string backend = second?.Backend ?? first.Backend;
            var status = warmMs <= 35 ? DoctorStatus.Ok : DoctorStatus.Warn;
            return new("Screen Capture", status, $"{backend} capture ready (warm {warmMs:F1} ms, cold {coldSw.Elapsed.TotalMilliseconds:F0} ms for 256x256).",
                status == DoctorStatus.Warn ? "Check GPU driver or RDP session; DXGI falls back to BitBlt automatically." : null);
        }
        catch (Exception ex)
        {
            return new("Screen Capture", DoctorStatus.Fail, $"Capture failed: {ex.Message}",
                "Verify display drivers and interactive desktop permissions.");
        }
    }

    private static DoctorCheck CheckSensitiveBlackout(bool blackoutEnabled)
    {
        try
        {
            int count = ScreenCaptureEngine.EnumerateVisibleSensitiveWindowRects().Length;
            return blackoutEnabled
                ? new("Sensitive-Window Blackout", DoctorStatus.Ok, $"Enabled (ON); {count} sensitive window(s) currently masked in captures.")
                : new("Sensitive-Window Blackout", DoctorStatus.Warn, "Disabled (OFF) — password managers may appear in screenshots.",
                    "Enable Sensitive-Window Blackout in Settings -> Computer Use -> General.");
        }
        catch (Exception ex)
        {
            return new("Sensitive-Window Blackout", DoctorStatus.Warn, $"Enumeration skipped: {ex.Message}");
        }
    }

    private static DoctorCheck CheckUia3()
    {
        try
        {
            var refs = new ElementRefTable();
            using var uia = new UiaGroundingEngine(refs);
            nint fg = UiaGroundingEngine.ForegroundWindowHandle();
            if (fg == 0)
                return new("UIA3 Grounding", DoctorStatus.Warn, "No active foreground window detected.");
            var sw = Stopwatch.StartNew();
            SemanticSnapshot snap = uia.CaptureSnapshot(fg, resetRefs: true, maxNodes: 32);
            sw.Stop();
            return new("UIA3 Grounding", sw.Elapsed.TotalMilliseconds < 600 ? DoctorStatus.Ok : DoctorStatus.Warn,
                $"Responsive in {sw.Elapsed.TotalMilliseconds:F1} ms ({snap.Elements.Length} elements; CoalescedEvents={uia.IsCoalescedEventsEnabled}).",
                sw.Elapsed.TotalMilliseconds >= 600 ? "Foreground app exposes a heavy accessibility tree; enable CDP for browsers." : null);
        }
        catch (Exception ex)
        {
            return new("UIA3 Grounding", DoctorStatus.Fail, $"UIA3 error: {ex.Message}", "Restart Windows UI Automation / check session permissions.");
        }
    }

    private static DoctorCheck CheckCdpLoopback()
    {
        int[] ports = [9222, 9223, 9224];
        foreach (int port in ports)
        {
            try
            {
                using var tcp = new TcpClient();
                var ar = tcp.BeginConnect(IPAddress.Loopback, port, null, null);
                if (ar.AsyncWaitHandle.WaitOne(180) && tcp.Connected)
                    return new("Browser CDP", DoctorStatus.Ok, $"DevTools endpoint reachable on 127.0.0.1:{port}.");
            }
            catch { }
        }
        return new("Browser CDP", DoctorStatus.Warn, "No Chromium remote debugging port open on 127.0.0.1:9222-9224.",
            "Optional: enable 'Launch Chrome with fast DOM control' in Settings -> Advanced or start Chrome with --remote-debugging-port=9222.");
    }

    private static DoctorCheck CheckOcrPacks()
    {
        try
        {
            var langs = OcrEngine.AvailableRecognizerLanguages;
            if (langs.Count == 0)
                return new("OCR Language Packs", DoctorStatus.Warn, "No Windows OCR language packs installed.",
                    "Install an English/local language pack under Windows Settings -> Time & language -> Language & region.");
            string tags = string.Join(", ", langs.Select(l => l.LanguageTag).Take(6));
            return new("OCR Language Packs", DoctorStatus.Ok, $"{langs.Count} pack(s) ready: {tags}.");
        }
        catch (Exception ex)
        {
            return new("OCR Language Packs", DoctorStatus.Warn, $"WinRT OCR probe failed: {ex.Message}",
                "Install Windows OCR optional feature for your language.");
        }
    }

    private static DoctorCheck CheckMicAndStt(string baseDir)
    {
        try
        {
            string[] mics = LocalVoiceEngine.ListAudioInputDevices();
            var (backend, _, modelPath) = LocalVoiceEngine.DetectPreferredBackend(appBaseDir: baseDir);
            string sttDesc = modelPath is not null ? $"{backend} ({Path.GetFileName(modelPath)})" : backend.ToString();
            if (mics.Length == 0)
                return new("Microphone & STT", DoctorStatus.Warn, $"No microphone detected; STT backend={sttDesc}.",
                    "Connect a microphone or check Windows Privacy -> Microphone permissions.");
            return new("Microphone & STT", DoctorStatus.Ok, $"{mics.Length} mic(s) found; STT={sttDesc}.");
        }
        catch (Exception ex)
        {
            return new("Microphone & STT", DoctorStatus.Warn, $"Audio/STT probe failed: {ex.Message}");
        }
    }

    private static DoctorCheck CheckTts()
    {
        try
        {
            int oneCoreCount = SpeechSynthesizer.AllVoices.Count;
            return oneCoreCount > 0
                ? new("TTS Voices", DoctorStatus.Ok, $"{oneCoreCount} local Windows OneCore voice(s) ready (Edge Neural TTS also available online).")
                : new("TTS Voices", DoctorStatus.Warn, "No local Windows OneCore voices found (Edge Neural online fallback still supported).",
                    "Install a Windows Speech voice pack for offline TTS.");
        }
        catch (Exception ex)
        {
            return new("TTS Voices", DoctorStatus.Warn, $"TTS probe failed: {ex.Message}");
        }
    }

    private static DoctorCheck CheckLlamaServerAndVulkan(string baseDir)
    {
        try
        {
            string cpuExe = Path.Combine(baseDir, "engine", "win-x64", "cpu", "llama-server.exe");
            string vkExe = Path.Combine(baseDir, "engine", "win-x64", "vulkan", "llama-server.exe");
            bool hasCpu = File.Exists(cpuExe);
            bool hasVk = File.Exists(vkExe);
            bool hasVulkanDll = File.Exists(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll"));
            if (!hasCpu && !hasVk)
                return new("Local Engine (llama.cpp)", DoctorStatus.Warn, "Bundled llama-server.exe not found under engine\\win-x64\\.",
                    "Run tools\\package.py to install bundled CPU/Vulkan llama-server engines.");
            string parts = $"{(hasVk ? "Vulkan binary OK" : "no Vulkan binary")}, {(hasCpu ? "CPU binary OK" : "no CPU binary")}, {(hasVulkanDll ? "vulkan-1.dll present" : "vulkan-1.dll missing")}";
            return new("Local Engine (llama.cpp)", hasVk && hasVulkanDll ? DoctorStatus.Ok : DoctorStatus.Warn, parts,
                !hasVulkanDll ? "Install GPU drivers with Vulkan runtime support for GPU acceleration." : null);
        }
        catch (Exception ex)
        {
            return new("Local Engine (llama.cpp)", DoctorStatus.Warn, $"Engine probe failed: {ex.Message}");
        }
    }

    private static DoctorCheck CheckChatGptAuth(string dataDir, bool? overrideSignedIn)
    {
        try
        {
            if (overrideSignedIn.HasValue)
                return overrideSignedIn.Value
                    ? new("ChatGPT OAuth", DoctorStatus.Ok, "Signed in (DPAPI-encrypted local token).")
                    : new("ChatGPT OAuth", DoctorStatus.Warn, "Not signed in (local mode remains available).",
                        "Optional: sign in under Settings -> Computer Use -> General.");

            string authFile = Path.Combine(dataDir, "chatgpt-auth.json");
            if (!File.Exists(authFile))
                return new("ChatGPT OAuth", DoctorStatus.Warn, "No chatgpt-auth.json present (not signed in; local mode works offline).",
                    "Optional: connect ChatGPT in Settings -> Computer Use -> General.");
            long len = new FileInfo(authFile).Length;
            return len > 16
                ? new("ChatGPT OAuth", DoctorStatus.Ok, $"DPAPI token file present ({len} bytes; contents not read/logged).")
                : new("ChatGPT OAuth", DoctorStatus.Warn, "Token file looks empty.", "Reconnect ChatGPT in Settings -> Computer Use.");
        }
        catch (Exception ex)
        {
            return new("ChatGPT OAuth", DoctorStatus.Warn, $"Auth check skipped: {ex.Message}");
        }
    }

    private static DoctorCheck CheckLocalServerPort(int port)
    {
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return new($"Loopback Port {port}", DoctorStatus.Ok, $"127.0.0.1:{port} is free and ready for Local API / MCP.");
        }
        catch (SocketException)
        {
            try
            {
                using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
                {
                    Timeout = TimeSpan.FromMilliseconds(900),
                };
                string body = http.GetStringAsync($"http://127.0.0.1:{port}/health").GetAwaiter().GetResult();
                using JsonDocument doc = JsonDocument.Parse(body);
                string? service = doc.RootElement.TryGetProperty("service", out var svc) ? svc.GetString() : null;
                string? version = doc.RootElement.TryGetProperty("version", out var ver) ? ver.GetString() : null;
                if (string.Equals(service, "nothing", StringComparison.OrdinalIgnoreCase))
                    return new($"Loopback Port {port}", DoctorStatus.Ok,
                        $"Nothing Local API/MCP server is live on 127.0.0.1:{port}{(version is not null ? $" (v{version})" : "")}.");
            }
            catch { }
            return new($"Loopback Port {port}", DoctorStatus.Warn,
                $"127.0.0.1:{port} is occupied by another process (or an older Nothing build without /health).",
                "Close the process using port 17870 or update Nothing to restore Local API & MCP.");
        }
        catch (Exception ex)
        {
            return new($"Loopback Port {port}", DoctorStatus.Warn, $"Port check error: {ex.Message}");
        }
    }

    private static DoctorCheck CheckLocalAccessMetadata(string dataDir)
    {
        try
        {
            string file = Path.Combine(dataDir, "local-access.json");
            if (!File.Exists(file))
                return new("Local API & MCP Keys", DoctorStatus.Ok, "Will auto-generate separate DPAPI-encrypted keys on first launch.");
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(file));
            JsonElement root = doc.RootElement;
            static bool TryProp(JsonElement obj, string name, out JsonElement val)
            {
                foreach (JsonProperty p in obj.EnumerateObject())
                    if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) { val = p.Value; return true; }
                val = default;
                return false;
            }
            bool apiOn = TryProp(root, "ApiEnabled", out var a) && a.ValueKind == JsonValueKind.True;
            bool imgOn = TryProp(root, "McpEnabled", out var m) && m.ValueKind == JsonValueKind.True;
            bool cuOn = TryProp(root, "CuMcpEnabled", out var c) && c.ValueKind == JsonValueKind.True;
            bool hasApiKey = TryProp(root, "ProtectedApiKey", out var ak) && ak.ValueKind == JsonValueKind.String && ak.GetString()!.Length > 0;
            bool hasMcpKey = TryProp(root, "ProtectedMcpKey", out var mk) && mk.ValueKind == JsonValueKind.String && mk.GetString()!.Length > 0;
            bool hasCuKey = TryProp(root, "ProtectedCuMcpKey", out var ck) && ck.ValueKind == JsonValueKind.String && ck.GetString()!.Length > 0;
            if (!hasApiKey || !hasMcpKey)
                return new("Local API & MCP Keys", DoctorStatus.Warn, "local-access.json is missing expected protected key fields.",
                    "Open Settings -> Local API & MCP and click Save to regenerate keys.");
            return new("Local API & MCP Keys", DoctorStatus.Ok,
                $"API {(apiOn ? "ON" : "OFF")}, Image MCP {(imgOn ? "ON" : "OFF")}, CU MCP {(cuOn ? "ON" : "OFF")} (DPAPI keys {(hasCuKey ? "3/3" : "2/3 — auto-migrates on launch")}; values never read/logged).");
        }
        catch (Exception ex)
        {
            return new("Local API & MCP Keys", DoctorStatus.Warn, $"Could not parse local-access.json: {PrivacyRedactor.RedactForLog(ex.Message)}",
                "Open Settings -> Local API & MCP and save to recreate valid DPAPI keys.");
        }
    }

    private static DoctorCheck CheckExternalMcpConfig(string dataDir)
    {
        try
        {
            string file = Path.Combine(dataDir, "mcp-clients.json");
            if (!File.Exists(file))
                return new("External MCP Clients", DoctorStatus.Ok, "No external MCP servers configured (optional).");
            string raw = File.ReadAllText(file);
            var (ok, err, servers) = McpConnectorClient.ValidateConfigJson(raw);
            if (!ok)
                return new("External MCP Clients", DoctorStatus.Warn, $"Invalid mcp-clients.json: {err}",
                    "Fix the JSON in Settings -> Computer Use -> Advanced -> External MCP servers.");
            int total = servers?.Length ?? 0;
            int enabled = servers?.Count(s => s.Enabled) ?? 0;
            return new("External MCP Clients", DoctorStatus.Ok, $"{enabled}/{total} configured server(s) enabled and schema-valid.");
        }
        catch (Exception ex)
        {
            return new("External MCP Clients", DoctorStatus.Warn, $"Config check error: {PrivacyRedactor.RedactForLog(ex.Message)}");
        }
    }

    private static DoctorCheck CheckImageEngine(string baseDir)
    {
        try
        {
            var lib = new DiffusionLibrary(new AppPaths(baseDir));
            bool hasServer = File.Exists(lib.Server);
            int checkpoints = lib.Files(style: false).Length;
            int styles = lib.Files(style: true).Length;
            if (!hasServer)
                return new("Image Engine & MCP", DoctorStatus.Warn, "Optional sd-server.exe not installed yet.",
                    "Install under Settings -> Model library -> Images to enable local images and Image MCP.");
            return new("Image Engine & MCP", checkpoints > 0 ? DoctorStatus.Ok : DoctorStatus.Warn,
                $"sd-server.exe ready; {checkpoints} checkpoint(s), {styles} LoRA(s).",
                checkpoints == 0 ? "Download or import a .safetensors/.gguf checkpoint in Settings -> Model library -> Images." : null);
        }
        catch (Exception ex)
        {
            return new("Image Engine & MCP", DoctorStatus.Warn, $"Image engine probe skipped: {ex.Message}");
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
}
#endif
