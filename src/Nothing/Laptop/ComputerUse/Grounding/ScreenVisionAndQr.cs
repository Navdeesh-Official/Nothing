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
/// Offline QR and barcode scanner,
/// exact region screenshot-to-clipboard, Google Lens handoff, and fast file search.
/// Images stay in memory.
/// </summary>
internal static class ScreenVisionAndQr
{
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

        foreach (ScreenRect region in regions)
        {
            cancellation.ThrowIfCancellationRequested();
            CapturedFrame? frame = capture.CaptureScreenRect(region, preferredHwnd);
            if (frame is null) continue;
            byte[] png = frame.CropToPng(null, maxDimension: 2200, out ScreenRect actualBounds, padding: 0);
            if (png.Length == 0) continue;

            double scaleX = actualBounds.Width / (double)Math.Max(1, GetPngWidth(png));
            double scaleY = actualBounds.Height / (double)Math.Max(1, GetPngHeight(png));

            QrDecodeResult[] found = await Task.Run(() => Decode(png, actualBounds, scaleX, scaleY), cancellation).ConfigureAwait(false);
            if (found.Length > 0) return found;
        }
        return [];
    }

    internal static QrDecodeResult[] Decode(byte[] png, ScreenRect actualBounds, double scaleX, double scaleY)
    {
        using var stream = new MemoryStream(png);
        using var original = new Bitmap(stream);
        ZXing.Result[] codes = Read(original);
        double zoom = 1;
        if (codes.Length == 0 && Math.Max(original.Width, original.Height) <= 2400)
        {
            // Small codes in chats and thumbnails often need more pixels per module.
            zoom = 2;
            using var larger = new Bitmap(original, original.Width * 2, original.Height * 2);
            codes = Read(larger);
        }

        var found = new List<QrDecodeResult>();
        foreach (ZXing.Result code in codes.DistinctBy(code => code.Text))
        {
            if (string.IsNullOrWhiteSpace(code.Text)) continue;
            ZXing.ResultPoint[] points = [.. (code.ResultPoints ?? []).Where(point => point is not null)];
            double left = points.Length == 0 ? 0 : points.Min(point => point.X), top = points.Length == 0 ? 0 : points.Min(point => point.Y);
            double right = points.Length == 0 ? original.Width * zoom : points.Max(point => point.X), bottom = points.Length == 0 ? original.Height * zoom : points.Max(point => point.Y);
            double pad = code.BarcodeFormat == ZXing.BarcodeFormat.QR_CODE ? (right - left) * 0.2 : 0;
            left = Math.Max(0, left - pad) / zoom;
            top = Math.Max(0, top - pad) / zoom;
            right = Math.Min(original.Width, (right + pad) / zoom);
            bottom = Math.Min(original.Height, (bottom + pad) / zoom);
            string text = code.Text.Trim();
            found.Add(new QrDecodeResult(text, code.BarcodeFormat.ToString(), new ScreenRect(
                actualBounds.X + (int)Math.Round(left * scaleX), actualBounds.Y + (int)Math.Round(top * scaleY),
                Math.Max(16, (int)Math.Round((right - left) * scaleX)), Math.Max(16, (int)Math.Round((bottom - top) * scaleY))),
                Uri.TryCreate(text, UriKind.Absolute, out Uri? link) && link.Scheme is ("http" or "https")));
        }
        return found.ToArray();
    }

    private static ZXing.Result[] Read(Bitmap image)
    {
        BitmapData data = image.LockBits(new Rectangle(0, 0, image.Width, image.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        byte[] pixels = new byte[data.Stride * data.Height];
        try { Marshal.Copy(data.Scan0, pixels, 0, pixels.Length); }
        finally { image.UnlockBits(data); }
        var reader = new ZXing.BarcodeReaderGeneric { AutoRotate = true };
        reader.Options.TryHarder = true;
        reader.Options.TryInverted = true;
        var source = new ZXing.RGBLuminanceSource(pixels, image.Width, image.Height, ZXing.RGBLuminanceSource.BitmapFormat.BGRA32);
        return reader.DecodeMultiple(source) ?? (reader.Decode(source) is { } single ? [single] : []);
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
        await using var camera = new NativeCamera();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await camera.StartAsync(timeout.Token).ConfigureAwait(false);
            return (await camera.GrabAsync(maxDimension, jpeg: false, timeout.Token).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return (null, "Webcam capture timed out (camera may be busy or slow to wake).");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return (null, NativeCamera.Explain(error));
        }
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
