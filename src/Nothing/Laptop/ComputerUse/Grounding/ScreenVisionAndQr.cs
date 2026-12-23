using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

namespace Nothing.ComputerUse;

internal sealed record QrDecodeResult(
    string Text,
    string Format,
    ScreenRect ScreenBounds,
    bool IsUrl);

internal sealed record FormProfile(
    string FullName = "",
    string Email = "",
    string Phone = "",
    string Organization = "",
    string City = "",
    string ExtraNotes = "")
{
    public bool HasAnyValue =>
        !string.IsNullOrWhiteSpace(FullName) ||
        !string.IsNullOrWhiteSpace(Email) ||
        !string.IsNullOrWhiteSpace(Phone) ||
        !string.IsNullOrWhiteSpace(Organization) ||
        !string.IsNullOrWhiteSpace(City) ||
        !string.IsNullOrWhiteSpace(ExtraNotes);

    public string FormatForPrompt()
    {
        var lines = new List<string>(6);
        if (!string.IsNullOrWhiteSpace(FullName)) lines.Add($"- Full Name: {FullName.Trim()}");
        if (!string.IsNullOrWhiteSpace(Email)) lines.Add($"- Email: {Email.Trim()}");
        if (!string.IsNullOrWhiteSpace(Phone)) lines.Add($"- Phone: {Phone.Trim()}");
        if (!string.IsNullOrWhiteSpace(Organization)) lines.Add($"- School/Organization: {Organization.Trim()}");
        if (!string.IsNullOrWhiteSpace(City)) lines.Add($"- City/Address: {City.Trim()}");
        if (!string.IsNullOrWhiteSpace(ExtraNotes)) lines.Add($"- Extra: {ExtraNotes.Trim()}");
        return lines.Count == 0 ? "" : "USER FORM PROFILE (saved by user; use only when filling matching fields, never invent missing values):\n" + string.Join("\n", lines);
    }
}

internal sealed class FormProfileStore
{
    private readonly string _file;

    public FormProfileStore(string dataDir)
    {
        _file = Path.Combine(dataDir, "profile.json");
    }

    public FormProfile Load()
    {
        try
        {
            if (!File.Exists(_file)) return new FormProfile();
            string json = File.ReadAllText(_file, Encoding.UTF8);
            return JsonSerializer.Deserialize<FormProfile>(json, ComputerUseJson.Options) ?? new FormProfile();
        }
        catch { return new FormProfile(); }
    }

    public void Save(FormProfile profile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        File.WriteAllText(_file, JsonSerializer.Serialize(profile, ComputerUseJson.Options), new UTF8Encoding(false));
    }
}

/// <summary>
/// Offline QR / barcode scanner (zxingcpp + pyzbar + OpenCV multi-scale/inverted fallback),
/// exact region screenshot-to-clipboard, Google Lens handoff, and fast file search.
/// Zero disk leaks: image bytes stream over stdin in memory only.
/// </summary>
internal static class ScreenVisionAndQr
{
    private static string? _cachedPython;
    private static bool _pythonChecked;

    private const string DecodeScript = """
        import sys, json, io
        import numpy as np
        from PIL import Image, ImageOps

        data = sys.stdin.buffer.read()
        if not data:
            print("[]")
            sys.exit(0)

        img = Image.open(io.BytesIO(data)).convert("RGB")
        results = []
        seen = set()

        def add(text, fmt, x, y, w, h, scale=1.0):
            t = (text or "").strip()
            if not t or t in seen:
                return
            seen.add(t)
            results.append({
                "text": t,
                "format": str(fmt),
                "x": int(round(x / scale)),
                "y": int(round(y / scale)),
                "w": max(8, int(round(w / scale))),
                "h": max(8, int(round(h / scale))),
            })

        def try_zxing(pil_img, scale=1.0):
            try:
                import zxingcpp
                arr = np.array(pil_img)
                for r in zxingcpp.read_barcodes(arr, try_rotate=True, try_downscale=True, try_invert=True):
                    p = r.position
                    xs = [p.top_left.x, p.top_right.x, p.bottom_left.x, p.bottom_right.x]
                    ys = [p.top_left.y, p.top_right.y, p.bottom_left.y, p.bottom_right.y]
                    x0, y0 = max(0, min(xs)), max(0, min(ys))
                    add(r.text, r.format, x0, y0, max(xs) - x0, max(ys) - y0, scale)
            except Exception:
                pass

        def try_pyzbar(pil_img, scale=1.0):
            try:
                from pyzbar.pyzbar import decode
                for r in decode(pil_img):
                    txt = r.data.decode("utf-8", errors="replace")
                    rc = r.rect
                    add(txt, r.type, rc.left, rc.top, rc.width, rc.height, scale)
            except Exception:
                pass

        def try_cv2(pil_img, scale=1.0):
            try:
                import cv2
                arr = cv2.cvtColor(np.array(pil_img), cv2.COLOR_RGB2BGR)
                det = cv2.QRCodeDetector()
                ok, infos, pts, _ = det.detectAndDecodeMulti(arr)
                if ok and infos is not None and pts is not None:
                    for info, quad in zip(infos, pts):
                        if info:
                            xs = quad[:, 0]
                            ys = quad[:, 1]
                            x0, y0 = float(xs.min()), float(ys.min())
                            add(info, "QRCode", x0, y0, float(xs.max() - x0), float(ys.max() - y0), scale)
            except Exception:
                pass

        # Pass 1: native resolution (zxingcpp handles normal + rotated + inverted)
        try_zxing(img, 1.0)
        if not results:
            try_pyzbar(img, 1.0)
        if not results:
            try_cv2(img, 1.0)

        # Pass 2: 2x upscale for small/dense QR codes inside chats/thumbnails/presentations
        if not results and max(img.size) <= 2400:
            up = img.resize((img.width * 2, img.height * 2), Image.Resampling.BICUBIC)
            try_zxing(up, 2.0)
            if not results:
                try_pyzbar(up, 2.0)
            if not results:
                try_cv2(up, 2.0)

        # Pass 3: high-contrast grayscale + invert for stylized/dark-mode QRs
        if not results:
            gray = ImageOps.autocontrast(img.convert("L"))
            inv = ImageOps.invert(gray)
            try_zxing(gray.convert("RGB"), 1.0)
            if not results:
                try_zxing(inv.convert("RGB"), 1.0)

        print(json.dumps(results))
        """;

    public static async Task<QrDecodeResult[]> ScanQrCodesAsync(
        ScreenCaptureEngine capture,
        nint preferredHwnd = 0,
        ScreenRect? cropBounds = null,
        CancellationToken cancellation = default)
    {
        // Try active target window first (faster & tighter resolution), then full primary/virtual screen if none found.
        var regions = new List<ScreenRect>(2);
        if (cropBounds is { IsEmpty: false } c)
        {
            regions.Add(c);
        }
        else
        {
            if (preferredHwnd != 0 && ElementRefTable.IsWindowAlive(preferredHwnd))
            {
                ScreenRect client = ScreenCaptureEngine.GetClientScreenBounds(preferredHwnd);
                if (!client.IsEmpty && client.Width >= 32 && client.Height >= 32)
                    regions.Add(client);
            }
            var vs = Forms.SystemInformation.VirtualScreen;
            var full = new ScreenRect(vs.Left, vs.Top, vs.Width, vs.Height);
            if (regions.Count == 0 || regions[0].Area < full.Area * 0.80)
                regions.Add(full);
        }

        string? python = FindPython();
        if (python is null) return [];

        foreach (ScreenRect region in regions)
        {
            cancellation.ThrowIfCancellationRequested();
            CapturedFrame? frame = capture.CaptureScreenRect(region, preferredHwnd);
            if (frame is null) continue;
            byte[] png = frame.CropToPng(null, maxDimension: 2200, out ScreenRect actualBounds, padding: 0);
            if (png.Length == 0) continue;

            double scaleX = actualBounds.Width / (double)Math.Max(1, GetPngWidth(png));
            double scaleY = actualBounds.Height / (double)Math.Max(1, GetPngHeight(png));

            QrDecodeResult[] found = await RunDecodeSubprocessAsync(python, png, actualBounds, scaleX, scaleY, cancellation)
                .ConfigureAwait(false);
            if (found.Length > 0) return found;
        }
        return [];
    }

    private static async Task<QrDecodeResult[]> RunDecodeSubprocessAsync(
        string pythonExe, byte[] pngBytes, ScreenRect actualBounds, double scaleX, double scaleY, CancellationToken cancellation)
    {
        try
        {
            var psi = new ProcessStartInfo(pythonExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(DecodeScript);

            using var proc = Process.Start(psi);
            if (proc is null) return [];

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));

            await proc.StandardInput.BaseStream.WriteAsync(pngBytes, timeout.Token).ConfigureAwait(false);
            proc.StandardInput.Close();
            string output = await proc.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);

            string json = output.Trim();
            int arrIdx = json.IndexOf('[');
            if (arrIdx < 0) return [];
            using JsonDocument doc = JsonDocument.Parse(json[arrIdx..]);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];

            var list = new List<QrDecodeResult>();
            foreach (JsonElement el in doc.RootElement.EnumerateArray())
            {
                string? text = ComputerUseJson.GetString(el, "text");
                if (string.IsNullOrWhiteSpace(text)) continue;
                string fmt = ComputerUseJson.GetString(el, "format") ?? "QR";
                int rx = ComputerUseJson.GetInt(el, "x") ?? 0;
                int ry = ComputerUseJson.GetInt(el, "y") ?? 0;
                int rw = ComputerUseJson.GetInt(el, "w") ?? 100;
                int rh = ComputerUseJson.GetInt(el, "h") ?? 100;
                var screenRect = new ScreenRect(
                    actualBounds.X + (int)Math.Round(rx * scaleX),
                    actualBounds.Y + (int)Math.Round(ry * scaleY),
                    Math.Max(16, (int)Math.Round(rw * scaleX)),
                    Math.Max(16, (int)Math.Round(rh * scaleY)));
                bool isUrl = Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri? u) &&
                             u.Scheme is "http" or "https";
                list.Add(new QrDecodeResult(text.Trim(), fmt, screenRect, isUrl));
            }
            return list.ToArray();
        }
        catch { return []; }
    }

    public static async Task<(bool Ok, ScreenRect CapturedRect, string? SavedPath)> CopyRegionToClipboardAsync(
        ScreenCaptureEngine capture,
        nint hintHwnd,
        ScreenRect? cropBounds,
        bool saveTempFile = false,
        int padding = 20,
        CancellationToken cancellation = default)
    {
        ScreenRect target = cropBounds is { IsEmpty: false } c
            ? InflateClamped(c, padding)
            : (hintHwnd != 0 && ElementRefTable.IsWindowAlive(hintHwnd)
                ? ScreenCaptureEngine.GetClientScreenBounds(hintHwnd)
                : VirtualScreenRect());

        CapturedFrame? frame = capture.CaptureScreenRect(target, hintHwnd);
        if (frame is null) return (false, ScreenRect.Empty, null);

        byte[] png = frame.CropToPng(null, maxDimension: 1920, out ScreenRect actual, padding: 0);
        if (png.Length == 0) return (false, ScreenRect.Empty, null);

        string? savedPath = null;
        if (saveTempFile)
        {
            savedPath = Path.Combine(Path.GetTempPath(), $"nothing-capture-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.png");
            await File.WriteAllBytesAsync(savedPath, png, cancellation).ConfigureAwait(false);
        }

        bool copied = await RunOnStaAsync(() =>
        {
            for (int i = 0; i < 6; i++)
            {
                try
                {
                    using var ms = new MemoryStream(png);
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();

                    var dobj = new DataObject();
                    dobj.SetImage(bmp);
                    dobj.SetData("PNG", new MemoryStream(png));
                    Clipboard.SetDataObject(dobj, copy: true);
                    return true;
                }
                catch (ExternalException) { Thread.Sleep(30); }
            }
            return false;
        }).ConfigureAwait(false);

        return (copied, actual, savedPath);
    }

    public static async Task<ToolExecutionResult> OpenGoogleLensAsync(
        ScreenCaptureEngine capture,
        OsFastPath os,
        ActionActuator actuator,
        nint sourceHwnd,
        ScreenRect? cropBounds,
        CancellationToken cancellation)
    {
        // Prefer tight QR crop if one is visible on screen so Lens isolates the exact target immediately.
        QrDecodeResult[] qrs = cropBounds is null
            ? await ScanQrCodesAsync(capture, sourceHwnd, null, cancellation).ConfigureAwait(false)
            : [];
        ScreenRect chosenCrop = cropBounds is { IsEmpty: false } c ? c
            : qrs.Length > 0 ? InflateClamped(qrs[0].ScreenBounds, 28)
            : (sourceHwnd != 0 ? ScreenCaptureEngine.GetClientScreenBounds(sourceHwnd) : VirtualScreenRect());

        var (copied, actual, _) = await CopyRegionToClipboardAsync(capture, sourceHwnd, chosenCrop, saveTempFile: false, padding: 0, cancellation)
            .ConfigureAwait(false);
        if (!copied)
            return new(false, "Could not capture and copy image region to clipboard.");

        var beforeWindows = OsFastPath.SnapshotVisibleWindows();
        nint existingBrowser = OsFastPath.FindBrowserWindow();
        string prevBrowserTitle = existingBrowser != 0 ? UiaGroundingEngine.GetWindowTitle(existingBrowser) : "";

        bool opened = OpenUrlInDefaultBrowser("https://lens.google.com/");
        if (!opened) return new(false, "Copied image to clipboard, but failed to launch Google Lens in browser.");

        // Poll for browser window to open/navigate to Google Lens, then focus and paste directly.
        nint browser = existingBrowser;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            cancellation.ThrowIfCancellationRequested();
            await Task.Delay(250, cancellation).ConfigureAwait(false);
            nint bw = OsFastPath.FindBrowserWindow();
            if (bw != 0)
            {
                browser = bw;
                string nowTitle = UiaGroundingEngine.GetWindowTitle(bw);
                if (!beforeWindows.Contains(bw) ||
                    nowTitle.Contains("Lens", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(nowTitle, prevBrowserTitle, StringComparison.Ordinal))
                {
                    await Task.Delay(900, cancellation).ConfigureAwait(false);
                    break;
                }
            }
        }
        if (browser != 0) ActionActuator.FocusOwnerWindow(browser);
        await Task.Delay(250, cancellation).ConfigureAwait(false);
        actuator.SendHotkey("ctrl+v");
        await Task.Delay(900, cancellation).ConfigureAwait(false);

        string extra = qrs.Length > 0 ? $" Decoded QR locally too: {qrs[0].Text}" : "";
        return new(true, $"Copied region {actual.ToCompactString()} and pasted into Google Lens.{extra}",
            ExtractedData: qrs.Length > 0 ? $"QR: {qrs[0].Text}" : null);
    }

    public static bool OpenUrlInDefaultBrowser(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
            return false;
        try
        {
            Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
            return true;
        }
        catch { return false; }
    }

    public static string SearchFilesFast(string query, string? rootDir = null, int maxResults = 20)
    {
        if (string.IsNullOrWhiteSpace(query)) return "Provide a file name or pattern.";
        string q = query.Trim();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = !string.IsNullOrWhiteSpace(rootDir) && Directory.Exists(rootDir)
            ? new[] { rootDir }
            : new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Path.Combine(home, "Downloads"),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        var skipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "node_modules", ".git", "bin", "obj", ".vs", ".build", "AppData", "$Recycle.Bin"
        };
        var matches = new List<(string Path, long Size, DateTime Mod)>();
        var queue = new Queue<(string Dir, int Depth)>();
        foreach (string r in roots) queue.Enqueue((r, 0));

        var sw = Stopwatch.StartNew();
        while (queue.Count > 0 && matches.Count < maxResults && sw.ElapsedMilliseconds < 1200)
        {
            (string dir, int depth) = queue.Dequeue();
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir))
                {
                    string name = Path.GetFileName(file);
                    if (name.Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        var fi = new FileInfo(file);
                        matches.Add((file, fi.Length, fi.LastWriteTime));
                        if (matches.Count >= maxResults) break;
                    }
                }
                if (depth < 4)
                {
                    foreach (string sub in Directory.EnumerateDirectories(dir))
                    {
                        if (!skipDirs.Contains(Path.GetFileName(sub)))
                            queue.Enqueue((sub, depth + 1));
                    }
                }
            }
            catch { }
        }

        if (matches.Count == 0) return $"No files matching \"{q}\" found.";
        return string.Join("\n", matches.OrderByDescending(m => m.Mod)
            .Select(m => $"{m.Path} ({m.Size / 1024} KB, {m.Mod:yyyy-MM-dd})"));
    }

    private static ScreenRect VirtualScreenRect()
    {
        var v = Forms.SystemInformation.VirtualScreen;
        return new ScreenRect(v.Left, v.Top, v.Width, v.Height);
    }

    private static ScreenRect InflateClamped(ScreenRect r, int pad)
    {
        var v = Forms.SystemInformation.VirtualScreen;
        int x0 = Math.Clamp(r.X - pad, v.Left, v.Right - 1);
        int y0 = Math.Clamp(r.Y - pad, v.Top, v.Bottom - 1);
        int x1 = Math.Clamp(r.Right + pad, x0 + 8, v.Right);
        int y1 = Math.Clamp(r.Bottom + pad, y0 + 8, v.Bottom);
        return new ScreenRect(x0, y0, x1 - x0, y1 - y0);
    }

    private static int GetPngWidth(byte[] png) =>
        png.Length >= 24 ? (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19] : 1;

    private static int GetPngHeight(byte[] png) =>
        png.Length >= 24 ? (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23] : 1;

    /// <summary>
    /// On-demand single-frame webcam capture into RAM as PNG (zero disk writes, releases camera immediately).
    /// </summary>
    public static async Task<(byte[]? Png, string? Error)> CaptureWebcamFramePngAsync(
        int maxDimension = 768,
        CancellationToken cancellation = default)
    {
        string? pythonExe = FindPython();
        if (pythonExe is null)
            return (null, "Python with OpenCV (cv2) is required for webcam capture.");

        const string script = """
            import sys, cv2
            max_dim = max(256, int(sys.argv[1])) if len(sys.argv) > 1 else 768
            cap = cv2.VideoCapture(0, cv2.CAP_DSHOW)
            if not cap or not cap.isOpened():
                if cap:
                    cap.release()
                cap = cv2.VideoCapture(0)
            if not cap or not cap.isOpened():
                sys.stderr.write("No webcam detected or camera is in use.")
                sys.exit(2)
            try:
                frame = None
                for _ in range(4):
                    ok, f = cap.read()
                    if ok and f is not None and f.size > 0:
                        frame = f
                if frame is None:
                    sys.stderr.write("Webcam returned an empty frame.")
                    sys.exit(3)
                h, w = frame.shape[:2]
                if max(h, w) > max_dim:
                    scale = max_dim / float(max(h, w))
                    frame = cv2.resize(frame, (max(1, int(round(w * scale))), max(1, int(round(h * scale)))), interpolation=cv2.INTER_AREA)
                ok, buf = cv2.imencode(".png", frame)
                if not ok:
                    sys.stderr.write("Failed to encode webcam frame.")
                    sys.exit(4)
                sys.stdout.buffer.write(buf.tobytes())
                sys.stdout.buffer.flush()
            finally:
                cap.release()
            """;

        try
        {
            var psi = new ProcessStartInfo(pythonExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(script);
            psi.ArgumentList.Add(maxDimension.ToString());

            using var proc = Process.Start(psi);
            if (proc is null) return (null, "Could not start webcam capture helper.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));

            using var ms = new MemoryStream(256 * 1024);
            Task copyOut = proc.StandardOutput.BaseStream.CopyToAsync(ms, timeout.Token);
            Task<string> readErr = proc.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(copyOut, readErr).ConfigureAwait(false);
            await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);

            byte[] png = ms.ToArray();
            if (proc.ExitCode == 0 && png.Length >= 24 && png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47)
                return (png, null);

            string err = (await readErr.ConfigureAwait(false)).Trim();
            return (null, string.IsNullOrWhiteSpace(err) ? $"Webcam capture failed (exit {proc.ExitCode})." : err);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return (null, "Webcam capture timed out (camera may be busy or slow to wake).");
        }
        catch (Exception ex)
        {
            return (null, $"Webcam capture failed: {ex.Message}");
        }
    }

    private static string? FindPython()
    {
        if (_pythonChecked) return _cachedPython;
        _pythonChecked = true;
        string[] candidates =
        [
            "python",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python314", "python.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python313", "python.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python312", "python.exe"),
        ];
        foreach (string exe in candidates)
        {
            if (exe != "python" && !File.Exists(exe)) continue;
            try
            {
                using var p = Process.Start(new ProcessStartInfo(exe, "--version")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
                if (p is not null && p.WaitForExit(1500) && p.ExitCode == 0)
                {
                    _cachedPython = exe;
                    return exe;
                }
            }
            catch { }
        }
        return null;
    }

    private static Task<T> RunOnStaAsync<T>(Func<T> work)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var th = new Thread(() =>
        {
            try { tcs.SetResult(work()); }
            catch (Exception ex) { tcs.SetException(ex); }
        }) { IsBackground = true };
        th.SetApartmentState(ApartmentState.STA);
        th.Start();
        return tcs.Task;
    }
}
