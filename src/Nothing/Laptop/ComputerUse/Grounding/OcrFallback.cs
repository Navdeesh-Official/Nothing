using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Nothing.ComputerUse;

/// <summary>
/// Fast WinRT OCR + crop-and-zoom capture layer powered by ScreenCaptureEngine (DXGI Desktop Duplication
/// + BitBlt fallback). Fingerprints every row of each OCR region to detect small text edits.
/// </summary>
internal sealed class OcrFallback : IDisposable
{
    private readonly ElementRefTable _refs;
    private readonly ScreenCaptureEngine _capture;
    private readonly OcrEngine? _engine;
    private readonly SemaphoreSlim _recognition = new(1, 1);
    private readonly object _cacheLock = new();
    private int _generation;
    private CacheEntry? _cache;

    private sealed record Region(UInt128 Fingerprint, List<SemanticElement> Elements);
    private sealed record CacheEntry(nint Hwnd, ScreenRect Bounds, bool Sensitive, int Limit, Region[] Regions);

    public bool IsAvailable => _engine is not null;
    public string? LanguageTag => _engine?.RecognizerLanguage.LanguageTag;
    public ScreenCaptureEngine Capture => _capture;

    public OcrFallback(ElementRefTable refs, ScreenCaptureEngine? capture = null)
    {
        _refs = refs;
        _capture = capture ?? new ScreenCaptureEngine();
        try
        {
            _engine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (_engine is null && OcrEngine.AvailableRecognizerLanguages.Count > 0)
                _engine = OcrEngine.TryCreateFromLanguage(OcrEngine.AvailableRecognizerLanguages[0]);
        }
        catch { _engine = null; }
    }

    public async Task<SemanticElement[]> ExtractTextElementsAsync(nint hwnd, int maxElements = 64,
        ScreenRect? cropHint = null, CancellationToken cancellation = default)
    {
        if (_engine is null || hwnd == 0 || maxElements <= 0) return [];
        await _recognition.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (!ElementRefTable.IsWindowAlive(hwnd)) return [];
            CacheEntry? previous;
            int generation;
            lock (_cacheLock)
            {
                previous = _cache;
                generation = _generation;
            }

            var bounds = cropHint is { IsEmpty: false } crop ? crop : ScreenCaptureEngine.GetClientScreenBounds(hwnd);
            if (bounds.Width < 20 || bounds.Height < 20) return [];
            var frame = _capture.CaptureScreenRect(bounds, hwnd);
            if (frame is null) return [];

            bool sensitive = PrivacyRedactor.IsSensitiveWindow(
                UiaGroundingEngine.GetWindowTitle(hwnd), UiaGroundingEngine.GetProcessName(hwnd));
            if (previous?.Hwnd != hwnd || previous.Bounds != frame.ScreenBounds ||
                previous.Sensitive != sensitive || previous.Limit < maxElements)
                previous = null;

            int columns = frame.Width >= 32 ? 2 : 1;
            int rows = frame.Height >= 32 ? 2 : 1;
            var regions = new Region[columns * rows];
            var hash = new XxHash128();
            for (int i = 0; i < regions.Length; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                int column = i % columns, row = i / columns;
                int x = column * frame.Width / columns, y = row * frame.Height / rows;
                int width = (column + 1) * frame.Width / columns - x;
                int height = (row + 1) * frame.Height / rows - y;
                for (int line = y; line < y + height; line++)
                    hash.Append(frame.BgraPixels.AsSpan(line * frame.Stride + x * 4, width * 4));
                UInt128 fingerprint = hash.GetCurrentHashAsUInt128();
                hash.Reset();
                if (previous is not null && previous.Regions[i].Fingerprint == fingerprint)
                {
                    regions[i] = previous.Regions[i];
                    continue;
                }

                using var bitmap = CropToSoftwareBitmap(frame, x, y, width, height);
                if (bitmap is null) return [];
                var result = await _engine.RecognizeAsync(bitmap).AsTask(cancellation).ConfigureAwait(false);
                var origin = new ScreenRect(frame.ScreenBounds.X + x, frame.ScreenBounds.Y + y, width, height);
                var elements = new List<SemanticElement>();
                ExtractLines(result, origin, frame.ScreenBounds, hwnd, sensitive, elements, maxElements);
                regions[i] = new Region(fingerprint, elements);
            }

            // Publish a complete snapshot only. Interrupted reads must never mix two windows.
            cancellation.ThrowIfCancellationRequested();
            lock (_cacheLock)
            {
                if (generation != _generation) return [];
                _cache = new CacheEntry(hwnd, frame.ScreenBounds, sensitive, maxElements, regions);
                // Resolve IDs before ReplaceSource retires the previous mappings.
                var current = regions.SelectMany(r => r.Elements).Take(maxElements)
                    .Select(e => e with { RefId = _refs.AssignRef(ElementSource.Ocr, e.RuntimeKey) }).ToArray();
                return _refs.ReplaceSource(ElementSource.Ocr, current);
            }
        }
        finally
        {
            _recognition.Release();
        }
    }

    private void ExtractLines(OcrResult result, ScreenRect quadOrigin, ScreenRect windowRect,
        nint hwnd, bool sensitiveWindow, List<SemanticElement> output, int maxElements)
    {
        foreach (OcrLine line in result.Lines)
        {
            if (output.Count >= maxElements) break;
            if (line.Words.Count == 0) continue;

            var chunk = new List<OcrWord> { line.Words[0] };
            for (int i = 1; i < line.Words.Count; i++)
            {
                var prev = chunk[^1].BoundingRect;
                var cur = line.Words[i].BoundingRect;
                if (cur.X - (prev.X + prev.Width) > 26)
                {
                    AddChunk(chunk, quadOrigin, windowRect, hwnd, sensitiveWindow, output);
                    chunk.Clear();
                    if (output.Count >= maxElements) break;
                }
                chunk.Add(line.Words[i]);
            }
            if (chunk.Count > 0 && output.Count < maxElements)
                AddChunk(chunk, quadOrigin, windowRect, hwnd, sensitiveWindow, output);
        }
    }

    private void AddChunk(List<OcrWord> words, ScreenRect origin, ScreenRect windowRect,
        nint hwnd, bool sensitiveWindow, List<SemanticElement> output)
    {
        string raw = string.Join(" ", words.Select(w => w.Text)).Trim();
        if (raw.Length == 0) return;

        double minX = words.Min(w => w.BoundingRect.X);
        double minY = words.Min(w => w.BoundingRect.Y);
        double maxR = words.Max(w => w.BoundingRect.X + w.BoundingRect.Width);
        double maxB = words.Max(w => w.BoundingRect.Y + w.BoundingRect.Height);

        var bounds = new ScreenRect(
            origin.X + (int)Math.Round(minX),
            origin.Y + (int)Math.Round(minY),
            Math.Max(4, (int)Math.Round(maxR - minX)),
            Math.Max(4, (int)Math.Round(maxB - minY)));

        bool redacted = sensitiveWindow || PrivacyRedactor.IsSensitiveField(raw, null, "text", null, false);
        string safeText = redacted ? PrivacyRedactor.Mask : PrivacyRedactor.RedactSecrets(raw);
        string key = $"ocr:{hwnd}:{bounds.X / 8}:{bounds.Y / 8}:{safeText}";

        string zone = InferZone(bounds, windowRect);
        output.Add(new SemanticElement(
            RefId: "",
            Source: ElementSource.Ocr,
            Role: "ocr_text",
            Name: safeText,
            Value: null,
            Bounds: bounds,
            Hwnd: hwnd,
            RuntimeKey: key,
            Depth: 1,
            HasChildren: false,
            IsExpanded: true,
            IsEnabled: true,
            IsFocused: false,
            IsChecked: null,
            IsPassword: false,
            IsRedacted: redacted || !string.Equals(safeText, raw, StringComparison.Ordinal),
            IsInteractive: true,
            Patterns: ["hardware_click"],
            Zone: zone));
    }

    private static string InferZone(ScreenRect b, ScreenRect win)
    {
        if (win.IsEmpty) return "MAIN PANE";
        double ry = (b.CenterY - win.Y) / Math.Max(1.0, win.Height);
        double rx = (b.CenterX - win.X) / Math.Max(1.0, win.Width);
        if (ry <= 0.145) return "TOP BAR";
        if (ry >= 0.885) return "BOTTOM BAR";
        if (rx < 0.34) return "LEFT LIST";
        return "MAIN PANE";
    }

    /// <summary>
    /// Crop-and-zoom capture for Vocaela-500M: captures via DXGI Desktop Duplication (overlay-excluded),
    /// tightly crops to the active window client area or requested spatial zone container, and returns
    /// the exact physical screen crop rectangle so predicted [0,1) coords map pixel-accurately back.
    /// </summary>
    public byte[]? CaptureVocaelaCropPngBytes(nint hwnd, ScreenRect? cropBounds, out ScreenRect actualScreenCrop, int maxDimension = 960)
    {
        actualScreenCrop = ScreenRect.Empty;
        if (hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd)) return null;
        ScreenRect client = ScreenCaptureEngine.GetClientScreenBounds(hwnd);
        if (client.IsEmpty) return null;
        ScreenRect target = cropBounds is { IsEmpty: false } c ? c : client;
        CapturedFrame? frame = _capture.CaptureScreenRect(client, hwnd);
        if (frame is null) return null;
        return frame.CropToPng(target, maxDimension, out actualScreenCrop, padding: 12);
    }

    public ScreenRect ComputeZoneBounds(nint hwnd, string? zone)
    {
        ScreenRect client = ScreenCaptureEngine.GetClientScreenBounds(hwnd);
        if (client.IsEmpty) return ScreenRect.Empty;
        string? z = UiaGroundingEngine.NormalizeZone(zone);
        return z switch
        {
            "TOP BAR" => new ScreenRect(client.X, client.Y, client.Width, Math.Max(100, (int)(client.Height * 0.22))),
            "LEFT LIST" => new ScreenRect(client.X, client.Y, Math.Max(220, (int)(client.Width * 0.38)), client.Height),
            "MAIN PANE" => new ScreenRect(client.X + (int)(client.Width * 0.28), client.Y, (int)(client.Width * 0.72), client.Height),
            "RIGHT PANE" => new ScreenRect(client.X + (int)(client.Width * 0.65), client.Y, (int)(client.Width * 0.35), client.Height),
            "BOTTOM BAR" => new ScreenRect(client.X, client.Y + (int)(client.Height * 0.80), client.Width, (int)(client.Height * 0.20)),
            _ => client,
        };
    }

    public byte[]? CaptureTargetPngBytes(nint hwnd, ScreenRect? cropBounds = null, int maxDimension = 1024) =>
        CaptureVocaelaCropPngBytes(hwnd, cropBounds, out _, maxDimension);

    public byte[]? BuildHybridVisionPngBytes(nint hwnd, SemanticElement[] elements, int maxDimension = 960)
    {
        if (hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd)) return null;
        CapturedFrame? frame = _capture.CaptureWindow(hwnd, clientAreaOnly: true);
        if (frame is null) return null;

        ScreenRect winRect = frame.ScreenBounds;
        using Bitmap rawBitmap = frame.ToBitmap();
        double scale = Math.Min(1.0, (double)maxDimension / Math.Max(rawBitmap.Width, rawBitmap.Height));
        int outW = Math.Max(1, (int)Math.Round(rawBitmap.Width * scale));
        int outH = Math.Max(1, (int)Math.Round(rawBitmap.Height * scale));
        using var output = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(output))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.DrawImage(rawBitmap, new Rectangle(0, 0, outW, outH));

            double sx = (double)outW / Math.Max(1, winRect.Width);
            double sy = (double)outH / Math.Max(1, winRect.Height);
            using var boxPen = new Pen(Color.FromArgb(160, 0, 215, 255), 1.3f);
            using var tagFill = new SolidBrush(Color.FromArgb(205, 8, 22, 32));
            using var textBrush = new SolidBrush(Color.FromArgb(255, 230, 252, 255));
            using var tagFont = new Font("Segoe UI", 7f, FontStyle.Bold);

            foreach (SemanticElement el in elements.Where(e => !e.Bounds.IsEmpty && e.IsInteractive).Take(32))
            {
                var r = new Rectangle(
                    (int)Math.Round((el.Bounds.X - winRect.X) * sx),
                    (int)Math.Round((el.Bounds.Y - winRect.Y) * sy),
                    Math.Max(6, (int)Math.Round(el.Bounds.Width * sx)),
                    Math.Max(6, (int)Math.Round(el.Bounds.Height * sy)));
                if (r.Right < 0 || r.Bottom < 0 || r.X >= outW || r.Y >= outH) continue;
                g.DrawRectangle(boxPen, r);
                string tag = el.RefId;
                SizeF sz = g.MeasureString(tag, tagFont);
                var tr = new RectangleF(Math.Clamp(r.X, 0, outW - sz.Width), Math.Clamp(r.Y - sz.Height, 0, outH - sz.Height), sz.Width, sz.Height);
                g.FillRectangle(tagFill, tr);
                g.DrawString(tag, tagFont, textBrush, tr.Location);
            }
        }
        using var ms = new MemoryStream();
        output.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    public static ScreenRect NormalizedToPhysicalPointRect(nint hwnd, int nx, int ny)
    {
        ScreenRect raw = ScreenCaptureEngine.GetClientScreenBounds(hwnd);
        if (raw.IsEmpty) raw = UiaGroundingEngine.GetWindowBounds(hwnd);
        int px = raw.X + (int)Math.Round(Math.Clamp(nx, 0, 1000) * raw.Width / 1000.0);
        int py = raw.Y + (int)Math.Round(Math.Clamp(ny, 0, 1000) * raw.Height / 1000.0);
        return new ScreenRect(px, py, 1, 1);
    }

    public void InvalidateCache()
    {
        lock (_cacheLock)
        {
            _generation++;
            _cache = null;
        }
    }

    private static SoftwareBitmap? CropToSoftwareBitmap(CapturedFrame frame, int rx, int ry, int rw, int rh)
    {
        if (rw < 4 || rh < 4) return null;
        int dstStride = rw * 4;
        var cropped = new byte[dstStride * rh];
        for (int y = 0; y < rh; y++)
            Buffer.BlockCopy(frame.BgraPixels, (ry + y) * frame.Stride + rx * 4, cropped, y * dstStride, dstStride);
        var sb = new SoftwareBitmap(BitmapPixelFormat.Bgra8, rw, rh, BitmapAlphaMode.Ignore);
        sb.CopyFromBuffer(cropped.AsBuffer());
        return sb;
    }

    internal static ScreenRect GetRawWindowRect(nint hwnd) => ScreenCaptureEngine.GetClientScreenBounds(hwnd);

    public void Dispose()
    {
        InvalidateCache();
        _capture.Dispose();
    }
}
