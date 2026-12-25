using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Nothing.ComputerUse;

internal sealed record CapturedFrame(
    byte[] BgraPixels,
    int Width,
    int Height,
    int Stride,
    ScreenRect ScreenBounds,
    ulong PerceptualHash,
    string Backend)
{
    public Bitmap ToBitmap()
    {
        var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int copyBytes = Math.Min(Stride, Math.Abs(data.Stride));
            for (int y = 0; y < Height; y++)
                Marshal.Copy(BgraPixels, y * Stride, data.Scan0 + y * data.Stride, copyBytes);
        }
        finally { bmp.UnlockBits(data); }
        return bmp;
    }

    public byte[] CropToPng(ScreenRect? cropScreenBounds, int maxDimension, out ScreenRect actualScreenCrop, int padding = 16)
    {
        int x0 = 0, y0 = 0, cw = Width, ch = Height;
        if (cropScreenBounds is { IsEmpty: false } c)
        {
            x0 = Math.Clamp(c.X - ScreenBounds.X - padding, 0, Math.Max(0, Width - 16));
            y0 = Math.Clamp(c.Y - ScreenBounds.Y - padding, 0, Math.Max(0, Height - 16));
            int x1 = Math.Clamp(c.Right - ScreenBounds.X + padding, x0 + 16, Width);
            int y1 = Math.Clamp(c.Bottom - ScreenBounds.Y + padding, y0 + 16, Height);
            if (x1 - x0 >= 32 && y1 - y0 >= 32)
            {
                cw = x1 - x0;
                ch = y1 - y0;
            }
            else
            {
                x0 = 0; y0 = 0; cw = Width; ch = Height;
            }
        }
        actualScreenCrop = new ScreenRect(ScreenBounds.X + x0, ScreenBounds.Y + y0, cw, ch);

        using Bitmap full = ToBitmap();
        Bitmap? cropped = null;
        try
        {
            Bitmap src = full;
            if (x0 != 0 || y0 != 0 || cw != Width || ch != Height)
            {
                cropped = full.Clone(new Rectangle(x0, y0, cw, ch), PixelFormat.Format32bppArgb);
                src = cropped;
            }
            double scale = Math.Min(1.0, (double)maxDimension / Math.Max(src.Width, src.Height));
            int outW = Math.Max(1, (int)Math.Round(src.Width * scale));
            int outH = Math.Max(1, (int)Math.Round(src.Height * scale));
            using var ms = new MemoryStream();
            if (scale < 1.0)
            {
                using var scaled = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(src, new Rectangle(0, 0, outW, outH));
                }
                scaled.Save(ms, ImageFormat.Png);
            }
            else
            {
                src.Save(ms, ImageFormat.Png);
            }
            return ms.ToArray();
        }
        finally { cropped?.Dispose(); }
    }
}

/// <summary>
/// GPU-accelerated DXGI Desktop Duplication capture engine with automatic BitBlt fallback,
/// WDA_EXCLUDEFROMCAPTURE helper, client-area cropping, and 64-bit perceptual dHash calculation.
/// Runs with zero yellow borders and honors WDA_EXCLUDEFROMCAPTURE on HUD/overlay windows.
/// </summary>
internal sealed class ScreenCaptureEngine : IDisposable
{
    public const uint WDA_NONE = 0x00000000;
    public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
    private const int DXGI_ERROR_ACCESS_LOST = unchecked((int)0x887A0026);
    private const int D3D11_SDK_VERSION = 7;
    private const int D3D_DRIVER_TYPE_UNKNOWN = 0;
    private const int D3D11_USAGE_STAGING = 3;
    private const int D3D11_CPU_ACCESS_READ = 0x20000;
    private const int D3D11_MAP_READ = 1;
    private const int DXGI_FORMAT_B8G8R8A8_UNORM = 87;

    private static readonly Guid IidIDXGIFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
    private static readonly Guid IidIDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
    private static readonly Guid IidID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    private readonly object _lock = new();
    private nint _d3dDevice;
    private nint _d3dContext;
    private nint _duplication;
    private nint _stagingTex;
    private int _stagingW;
    private int _stagingH;
    private ScreenRect _outputBounds;
    private nint _duplMonitor;
    private byte[]? _lastMonitorBgra;
    private int _lastMonitorW;
    private int _lastMonitorH;
    private bool _dxgiDisabled;
    private bool _disposed;
    private long _lastCaptureTick;
    private System.Threading.Timer? _idleReleaseTimer;

    // SRCCOPY without CAPTUREBLT omits layered windows on compatible GDI desktops.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<nint, byte> UnprotectedOverlays = new();

    /// <summary>
    /// Masks visible sensitive top-level windows (password managers, CredentialUIBroker, consent, lock/auth screens)
    /// solid black before any frame leaves CaptureScreenRect (OCR, SoM, vision LLM, live stream, MCP).
    /// </summary>
    public bool BlackoutSensitiveWindows { get; set; } = true;
    public int LastBlackoutRectCount { get; private set; }
    public bool LastCaptureTargetCoveredBySensitiveWindow { get; private set; }

    public static bool ExcludeWindowFromCapture(nint hwnd) => SetCaptureExcluded(hwnd, excluded: true);

    public static bool SetCaptureExcluded(nint hwnd, bool excluded)
    {
        if (hwnd == 0) return false;
        try
        {
            uint requested = excluded ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE;
            bool applied = ApplyDisplayAffinity(hwnd, requested) &&
                GetWindowDisplayAffinity(hwnd, out uint actual) && actual == requested;
            if (excluded && !applied) UnprotectedOverlays[hwnd] = 0;
            else UnprotectedOverlays.TryRemove(hwnd, out _);
            return applied;
        }
        catch { return false; }
    }

    private static bool ApplyDisplayAffinity(nint hwnd, uint requested)
    {
        if (SetWindowDisplayAffinity(hwnd, requested)) return true;

        // Server 2022 can reject per-pixel layered windows with ERROR_NOT_ENOUGH_MEMORY.
        // Only restyle hidden windows, including the HUD during a privacy setting change.
        const int errorNotEnoughMemory = 8;
        const int extendedStyle = -20;
        const int layered = 0x00080000;
        if (Marshal.GetLastPInvokeError() != errorNotEnoughMemory || IsWindowVisible(hwnd)) return false;

        var source = HwndSource.FromHwnd(hwnd);
        int style = GetWindowLongW(hwnd, extendedStyle);
        if ((style & layered) == 0 || source is null || !source.CheckAccess()) return false;

        // WPF normally forces WS_EX_LAYERED back on during WM_STYLECHANGING.
        static nint AllowStyleChange(nint window, int message, nint index, nint data, ref bool handled)
        {
            const int wmStyleChanging = 0x007C;
            if (message == wmStyleChanging && index == extendedStyle) handled = true;
            return 0;
        }

        bool applied;
        source.AddHook(AllowStyleChange);
        try
        {
            if (SetWindowLongW(hwnd, extendedStyle, style & ~layered) == 0) return false;
            applied = SetWindowDisplayAffinity(hwnd, requested);
        }
        finally
        {
            source.RemoveHook(AllowStyleChange);
            SetWindowLongW(hwnd, extendedStyle, style);
        }
        return applied && GetWindowLongW(hwnd, extendedStyle) == style;
    }

    public static bool GetWindowDisplayAffinitySafe(nint hwnd, out uint affinity)
    {
        affinity = 0;
        if (hwnd == 0) return false;
        try { return GetWindowDisplayAffinity(hwnd, out affinity); }
        catch { return false; }
    }

    public static ScreenRect GetClientScreenBounds(nint hwnd)
    {
        if (hwnd == 0) return ScreenRect.Empty;
        if (GetClientRect(hwnd, out RECT cr))
        {
            var tl = new POINT { X = cr.Left, Y = cr.Top };
            var br = new POINT { X = cr.Right, Y = cr.Bottom };
            if (ClientToScreen(hwnd, ref tl) && ClientToScreen(hwnd, ref br))
            {
                int w = br.X - tl.X;
                int h = br.Y - tl.Y;
                if (w >= 16 && h >= 16)
                    return new ScreenRect(tl.X, tl.Y, w, h);
            }
        }
        return UiaGroundingEngine.GetWindowBounds(hwnd);
    }

    public CapturedFrame? CaptureWindow(nint hwnd, bool clientAreaOnly = true)
    {
        if (_disposed || hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd)) return null;
        ScreenRect target = clientAreaOnly ? GetClientScreenBounds(hwnd) : UiaGroundingEngine.GetWindowBounds(hwnd);
        if (target.IsEmpty || target.Width < 16 || target.Height < 16) return null;
        return CaptureScreenRect(target, hwnd);
    }

    /// <summary>
    /// Captures a tight physical-pixel crop centered on the cursor (default 320x240)
    /// for sparse/owner-drawn targets such as canvases, icons, charts, or video editors.
    /// </summary>
    public CapturedFrame? CaptureCursorCrop(int cursorX, int cursorY, int width = 320, int height = 240, nint hintHwnd = 0)
    {
        if (_disposed || width < 16 || height < 16) return null;
        var vs = System.Windows.Forms.SystemInformation.VirtualScreen;
        int cw = Math.Min(width, Math.Max(16, vs.Width));
        int ch = Math.Min(height, Math.Max(16, vs.Height));
        int x = Math.Clamp(cursorX - cw / 2, vs.Left, Math.Max(vs.Left, vs.Right - cw));
        int y = Math.Clamp(cursorY - ch / 2, vs.Top, Math.Max(vs.Top, vs.Bottom - ch));
        return CaptureScreenRect(new ScreenRect(x, y, cw, ch), hintHwnd);
    }

    public static ScreenRect ComputeCursorCropRect(int cursorX, int cursorY, int width = 320, int height = 240)
    {
        var vs = System.Windows.Forms.SystemInformation.VirtualScreen;
        int cw = Math.Min(width, Math.Max(16, vs.Width));
        int ch = Math.Min(height, Math.Max(16, vs.Height));
        int x = Math.Clamp(cursorX - cw / 2, vs.Left, Math.Max(vs.Left, vs.Right - cw));
        int y = Math.Clamp(cursorY - ch / 2, vs.Top, Math.Max(vs.Top, vs.Bottom - ch));
        return new ScreenRect(x, y, cw, ch);
    }

    /// <summary>
    /// Captures the target window (WDA_EXCLUDEFROMCAPTURE hides Nothing overlays automatically)
    /// and draws crisp numbered [id] Set-of-Mark boxes directly onto the in-memory image so vision
    /// models (cloud vision or local VLMs) can read exact visual layout AND pick exact element IDs in 1 turn.
    /// </summary>
    private static readonly ImageCodecInfo? CachedJpegCodec =
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.MimeType == "image/jpeg");

    /// <summary>
    /// Canonical full-window capture frame (DWMWA_EXTENDED_FRAME_BOUNDS) shared by both
    /// CaptureSetOfMarkPng AND normalized click_at / drag_at / draw coordinate mapping so
    /// the screenshot pixels the vision model sees ALWAYS align 1:1 with where the cursor clicks!
    /// </summary>
    public static ScreenRect GetCaptureFrameBounds(nint hwnd)
    {
        ScreenRect win = UiaGroundingEngine.GetWindowBounds(hwnd);
        if (!win.IsEmpty && win.Width >= 16 && win.Height >= 16) return win;
        return GetClientScreenBounds(hwnd);
    }

    public byte[]? CaptureSetOfMarkPng(
        nint hwnd,
        SemanticElement[] elements,
        int maxDimension = 1024,
        int maxBoxes = 80,
        ScreenRect? suppressBoxesInRect = null,
        bool usePng = false,
        long jpegQuality = 78L)
    {
        CapturedFrame? frame = CaptureWindow(hwnd, clientAreaOnly: false);
        if (frame is null || frame.Width < 16 || frame.Height < 16) return null;
        try
        {
            using Bitmap full = frame.ToBitmap();
            using (Graphics mask = Graphics.FromImage(full))
            {
                foreach (var element in elements.Where(e => e.IsPassword || e.IsRedacted))
                {
                    var bounds = element.Bounds;
                    if (bounds.IsEmpty) return null;
                    mask.FillRectangle(Brushes.Black, bounds.X - frame.ScreenBounds.X - 2,
                        bounds.Y - frame.ScreenBounds.Y - 2, bounds.Width + 4, bounds.Height + 4);
                }
            }
            double scale = Math.Min(1.0, (double)maxDimension / Math.Max(full.Width, full.Height));
            int outW = Math.Max(1, (int)Math.Round(full.Width * scale));
            int outH = Math.Max(1, (int)Math.Round(full.Height * scale));
            using var canvas = new Bitmap(outW, outH, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(canvas))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.DrawImage(full, new Rectangle(0, 0, outW, outH));

                using var btnPen = new Pen(Color.FromArgb(215, 0xFF, 0x45, 0x3A), 1.4f);
                using var inputPen = new Pen(Color.FromArgb(225, 0x3B, 0x9E, 0xFF), 1.6f);
                using var focusPen = new Pen(Color.FromArgb(235, 0x34, 0xC7, 0x59), 1.8f);
                using var badgeBg = new SolidBrush(Color.FromArgb(236, 0x0E, 0x0E, 0x12));
                using var textBrush = new SolidBrush(Color.White);
                using var font = new Font("Segoe UI", 8.0f, FontStyle.Bold, GraphicsUnit.Point);
                using var rulerFont = new Font("Segoe UI", 6.5f, FontStyle.Regular, GraphicsUnit.Point);
                using var rulerPen = new Pen(Color.FromArgb(145, 0xFF, 0xFF, 0xFF), 1.0f);
                using var rulerBg = new SolidBrush(Color.FromArgb(150, 0x0A, 0x0A, 0x0E));

                // Filter out giant full-window container panes (and optionally game board interiors!) so pieces/canvases stay crystal clear.
                var ranked = elements
                    .Where(el => el.IsInteractive && !el.Bounds.IsEmpty && !el.IsRedacted && !SmartHarness.IsWindowChromeControl(el))
                    .Where(el => !(el.Bounds.Width > frame.ScreenBounds.Width * 0.85 && el.Bounds.Height > frame.ScreenBounds.Height * 0.85))
                    .Where(el => suppressBoxesInRect is not { IsEmpty: false } sr || !el.Bounds.Intersects(sr))
                    .OrderByDescending(el =>
                        (el.IsFocused ? 100 : 0) +
                        (SmartHarness.IsEditableRole(el.Role) ? 40 : 0) +
                        (el.Role is "button" or "hyperlink" or "tabitem" or "menuitem" or "checkbox" or "switch" ? 25 : 0) +
                        (!string.IsNullOrWhiteSpace(el.Name) ? 15 : 0))
                    .ToArray();

                var placedBadges = new List<RectangleF>(Math.Min(maxBoxes, ranked.Length));
                int drawn = 0;
                foreach (SemanticElement el in ranked)
                {
                    if (drawn >= maxBoxes) break;
                    float x = (float)((el.Bounds.X - frame.ScreenBounds.X) * scale);
                    float y = (float)((el.Bounds.Y - frame.ScreenBounds.Y) * scale);
                    float w = (float)(el.Bounds.Width * scale);
                    float h = (float)(el.Bounds.Height * scale);
                    if (w < 8 || h < 8 || x + w < 0 || y + h < 0 || x >= outW || y >= outH) continue;
                    float cx = Math.Max(0, x);
                    float cy = Math.Max(0, y);
                    float cw = Math.Min(outW - cx - 1, w);
                    float ch = Math.Min(outH - cy - 1, h);
                    if (cw < 4 || ch < 4) continue;

                    Pen pen = el.IsFocused ? focusPen : SmartHarness.IsEditableRole(el.Role) ? inputPen : btnPen;
                    g.DrawRectangle(pen, cx, cy, cw, ch);
                    string tag = el.RefId;
                    SizeF sz = g.MeasureString(tag, font);
                    RectangleF badgeRect = ChooseNonOverlappingBadgeRect(cx, cy, cw, ch, sz.Width + 2, sz.Height, outW, outH, placedBadges);
                    placedBadges.Add(badgeRect);
                    g.FillRectangle(badgeBg, badgeRect);
                    g.DrawRectangle(pen, badgeRect.X, badgeRect.Y, badgeRect.Width, badgeRect.Height);
                    g.DrawString(tag, font, textBrush, badgeRect.X + 1, badgeRect.Y);
                    drawn++;
                }

                // Crisp 0-1000 coordinate ruler (ticks every 50, numbers every 100) along top & left edges for exact click_at/drag_at targeting!
                for (int n = 50; n <= 950; n += 50)
                {
                    float rx = outW * (n / 1000f);
                    float ry = outH * (n / 1000f);
                    bool major = n % 100 == 0;
                    g.DrawLine(rulerPen, rx, 0, rx, major ? 7 : 4);
                    g.DrawLine(rulerPen, 0, ry, major ? 7 : 4, ry);
                    if (!major) continue;
                    string lbl = n.ToString();
                    SizeF ls = g.MeasureString(lbl, rulerFont);
                    if (rx + ls.Width / 2 < outW - 2)
                    {
                        g.FillRectangle(rulerBg, rx - ls.Width / 2, 7, ls.Width, ls.Height);
                        g.DrawString(lbl, rulerFont, textBrush, rx - ls.Width / 2, 7);
                    }
                    if (ry + ls.Height / 2 < outH - 2)
                    {
                        g.FillRectangle(rulerBg, 7, ry - ls.Height / 2, ls.Width, ls.Height);
                        g.DrawString(lbl, rulerFont, textBrush, 7, ry - ls.Height / 2);
                    }
                }
            }
            using var ms = new MemoryStream();
            if (!usePng && CachedJpegCodec is not null)
            {
                using var encParams = new EncoderParameters(1);
                encParams.Param[0] = new EncoderParameter(Encoder.Quality, Math.Clamp(jpegQuality, 60L, 95L));
                canvas.Save(ms, CachedJpegCodec, encParams);
            }
            else
            {
                canvas.Save(ms, ImageFormat.Png);
            }
            return ms.ToArray();
        }
        catch { return null; }
    }

    internal static RectangleF ChooseNonOverlappingBadgeRect(
        float cx, float cy, float cw, float ch, float bw, float bh,
        int outW, int outH, IReadOnlyList<RectangleF> placed)
    {
        float maxX = Math.Max(1f, outW - bw - 1f);
        float maxY = Math.Max(1f, outH - bh - 1f);
        RectangleF[] candidates =
        [
            new(Math.Clamp(cx, 1f, maxX), Math.Clamp(cy - bh - 1f, 1f, maxY), bw, bh), // above top-left
            new(Math.Clamp(cx + 1f, 1f, maxX), Math.Clamp(cy + 1f, 1f, maxY), bw, bh), // inside top-left
            new(Math.Clamp(cx + cw - bw - 1f, 1f, maxX), Math.Clamp(cy + 1f, 1f, maxY), bw, bh), // inside top-right
            new(Math.Clamp(cx, 1f, maxX), Math.Clamp(cy + ch + 1f, 1f, maxY), bw, bh), // below bottom-left
            new(Math.Clamp(cx + cw - bw - 1f, 1f, maxX), Math.Clamp(cy + ch - bh - 1f, 1f, maxY), bw, bh), // inside bottom-right
        ];
        foreach (RectangleF cand in candidates)
        {
            if (!placed.Any(p => p.IntersectsWith(cand)))
                return cand;
        }
        return candidates[1];
    }

    public CapturedFrame? CaptureScreenRect(ScreenRect target, nint hintHwnd = 0)
    {
        if (_disposed || target.IsEmpty || target.Width < 4 || target.Height < 4) return null;
        CapturedFrame? raw = TryReadDxgi(target, hintHwnd, SliceMonitorFrame) ?? CaptureBitBlt(target);
        if (raw is null) return null;

        if (!BlackoutSensitiveWindows)
        {
            LastBlackoutRectCount = 0;
            LastCaptureTargetCoveredBySensitiveWindow = false;
            return raw;
        }

        ScreenRect[] sensitive = EnumerateVisibleSensitiveWindowRects();
        if (sensitive.Length == 0)
        {
            LastBlackoutRectCount = 0;
            LastCaptureTargetCoveredBySensitiveWindow = false;
            return raw;
        }

        var (masked, count, covered) = ApplySensitiveWindowBlackout(raw, sensitive);
        LastBlackoutRectCount = count;
        LastCaptureTargetCoveredBySensitiveWindow = covered;
        return masked;
    }

    public CapturedFrame? CaptureBitBltBlackoutFiltered(ScreenRect target)
    {
        CapturedFrame? raw = CaptureBitBlt(target);
        if (raw is null || !BlackoutSensitiveWindows) return raw;
        ScreenRect[] sensitive = EnumerateVisibleSensitiveWindowRects();
        if (sensitive.Length == 0) return raw;
        var (masked, count, covered) = ApplySensitiveWindowBlackout(raw, sensitive);
        LastBlackoutRectCount = count;
        LastCaptureTargetCoveredBySensitiveWindow = covered;
        return masked;
    }

    /// <summary>
    /// Paints exact DPI-aware sensitive-window bounding rectangles solid black (opaque BGRA 0,0,0,255)
    /// against virtual-screen multi-monitor coordinates. Pure helper testable on synthetic frames.
    /// </summary>
    internal static (CapturedFrame Frame, int MaskedCount, bool TargetCovered) ApplySensitiveWindowBlackout(
        CapturedFrame frame, IReadOnlyList<ScreenRect> sensitiveRects)
    {
        if (frame.Width <= 0 || frame.Height <= 0 || frame.BgraPixels.Length == 0 || sensitiveRects.Count == 0)
            return (frame, 0, false);

        int masked = 0;
        bool targetCovered = false;
        long frameArea = Math.Max(1L, (long)frame.Width * frame.Height);
        byte[] buf = frame.BgraPixels;
        int stride = frame.Stride;

        foreach (ScreenRect s in sensitiveRects)
        {
            if (s.IsEmpty) continue;
            int x0 = Math.Clamp(s.X - frame.ScreenBounds.X, 0, frame.Width);
            int y0 = Math.Clamp(s.Y - frame.ScreenBounds.Y, 0, frame.Height);
            int x1 = Math.Clamp(s.Right - frame.ScreenBounds.X, 0, frame.Width);
            int y1 = Math.Clamp(s.Bottom - frame.ScreenBounds.Y, 0, frame.Height);
            int rw = x1 - x0;
            int rh = y1 - y0;
            if (rw <= 0 || rh <= 0) continue;

            for (int y = y0; y < y1; y++)
            {
                int rowStart = y * stride + x0 * 4;
                int rowEnd = Math.Min(buf.Length, rowStart + rw * 4);
                for (int i = rowStart; i + 3 < rowEnd; i += 4)
                {
                    buf[i] = 0;       // B
                    buf[i + 1] = 0;   // G
                    buf[i + 2] = 0;   // R
                    buf[i + 3] = 255; // A (opaque solid black)
                }
            }
            masked++;
            if ((long)rw * rh >= frameArea * 85 / 100)
                targetCovered = true;
        }

        if (masked == 0)
            return (frame, 0, false);

        ulong newHash = ComputeDHash(buf, frame.Width, frame.Height, stride);
        return (frame with { PerceptualHash = newHash }, masked, targetCovered);
    }

    /// <summary>
    /// Enumerates visible, non-minimized, non-cloaked top-level windows matching
    /// PrivacyRedactor.IsSensitiveWindow in DPI-aware physical virtual-screen coordinates.
    /// Honors WDA_EXCLUDEFROMCAPTURE (skips Nothing's own excluded overlay windows).
    /// </summary>
    public static ScreenRect[] EnumerateVisibleSensitiveWindowRects()
    {
        var rects = new List<ScreenRect>();
        try
        {
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
                if (DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;
                if (GetWindowDisplayAffinitySafe(hwnd, out uint aff) && aff == WDA_EXCLUDEFROMCAPTURE)
                    return true;

                string proc = UiaGroundingEngine.GetProcessName(hwnd);
                if (string.Equals(proc, "Nothing", StringComparison.OrdinalIgnoreCase))
                    return true;
                string title = UiaGroundingEngine.GetWindowTitle(hwnd);
                if (!PrivacyRedactor.IsSensitiveWindow(title, proc))
                    return true;

                ScreenRect bounds = ScreenRect.Empty;
                if (DwmGetWindowAttributeRect(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out RECT dwmRect, Marshal.SizeOf<RECT>()) == 0)
                {
                    int w = dwmRect.Right - dwmRect.Left;
                    int h = dwmRect.Bottom - dwmRect.Top;
                    if (w >= 16 && h >= 16)
                        bounds = new ScreenRect(dwmRect.Left, dwmRect.Top, w, h);
                }
                if (bounds.IsEmpty && GetWindowRect(hwnd, out RECT wr))
                {
                    int w = wr.Right - wr.Left;
                    int h = wr.Bottom - wr.Top;
                    if (w >= 16 && h >= 16)
                        bounds = new ScreenRect(wr.Left, wr.Top, w, h);
                }
                if (!bounds.IsEmpty)
                    rects.Add(bounds);
                return true;
            }, 0);
        }
        catch { }
        return rects.ToArray();
    }

    // A crop borrows the monitor buffer only while the capture lock is held.
    private readonly record struct MonitorCrop(byte[] Pixels, int Stride, int Offset, ScreenRect Bounds, string Backend);

    private T? TryReadDxgi<T>(ScreenRect target, nint hintHwnd, Func<MonitorCrop, T> read) where T : class
    {
        foreach (var overlay in UnprotectedOverlays)
        {
            if (!IsWindow(overlay.Key)) UnprotectedOverlays.TryRemove(overlay.Key, out _);
            else if (IsWindowVisible(overlay.Key)) return null;
        }

        lock (_lock)
        {
            if (_disposed) return null;
            _lastCaptureTick = Environment.TickCount64;
            EnsureIdleTimerLocked();
            if (!_dxgiDisabled)
            {
                nint mon = hintHwnd != 0
                    ? MonitorFromWindow(hintHwnd, 2 /* MONITOR_DEFAULTTONEAREST */)
                    : MonitorFromRect(new RECT { Left = target.X, Top = target.Y, Right = target.Right, Bottom = target.Bottom }, 2);
                var crop = TryCaptureDxgi(mon, target);
                if (crop.HasValue) return read(crop.Value);
            }
        }
        return null;
    }

    private void EnsureIdleTimerLocked()
    {
        if (_disposed || _idleReleaseTimer is not null) return;
        _idleReleaseTimer = new System.Threading.Timer(_ =>
        {
            lock (_lock)
            {
                if (_disposed || _duplication == 0) return;
                if (Environment.TickCount64 - _lastCaptureTick >= 2500)
                {
                    ReleaseDxgi();
                    _lastMonitorBgra = null;
                }
            }
        }, null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2));
    }

    private MonitorCrop? TryCaptureDxgi(nint monitor, ScreenRect target)
    {
        if (_duplication == 0 || _duplMonitor != monitor)
        {
            ReleaseDxgi();
            if (!InitDxgiForMonitor(monitor))
                return null;
        }

        // BitBlt can capture the full virtual desktop when a crop crosses outputs.
        if (!_outputBounds.Contains(target.X, target.Y) ||
            !_outputBounds.Contains(target.Right - 1, target.Bottom - 1)) return null;
        int stride = _outputBounds.Width * 4;
        int offset = (target.Y - _outputBounds.Y) * stride + (target.X - _outputBounds.X) * 4;

        var info = new DXGI_OUTDUPL_FRAME_INFO();
        nint resPtr = 0;
        // Non-blocking DXGI poll when a cached monitor frame already exists (0 ms on static screens instead of 20 ms wait!).
        uint waitMs = _lastMonitorBgra is null ? 50u : 0u;
        int hr = AcquireNextFrame(_duplication, waitMs, out info, out resPtr);

        if (hr == DXGI_ERROR_WAIT_TIMEOUT && _lastMonitorBgra is not null &&
            _lastMonitorW == _outputBounds.Width && _lastMonitorH == _outputBounds.Height)
        {
            // Screen did not change since last DXGI frame — reuse cached monitor buffer in ~0.2 ms!
            return new MonitorCrop(_lastMonitorBgra, stride, offset, target, "DXGI-cached");
        }

        if (hr == DXGI_ERROR_ACCESS_LOST)
        {
            ReleaseDxgi();
            return null;
        }

        if (hr < 0 || resPtr == 0)
            return null;

        // Per DXGI Desktop Duplication docs, LastPresentTime == 0 means no desktop image was presented yet;
        // do NOT overwrite _lastMonitorBgra with uninitialized/black memory — reuse cached frame or fall back to BitBlt!
        if (info.LastPresentTime == 0)
        {
            Marshal.Release(resPtr);
            ReleaseFrame(_duplication);
            if (_lastMonitorBgra is not null && _lastMonitorW == _outputBounds.Width && _lastMonitorH == _outputBounds.Height)
            {
                return new MonitorCrop(_lastMonitorBgra, stride, offset, target, "DXGI-cached");
            }
            return null;
        }

        nint texPtr = 0;
        bool frameAcquired = true;
        try
        {
            Guid texIid = IidID3D11Texture2D;
            if (Marshal.QueryInterface(resPtr, in texIid, out texPtr) < 0 || texPtr == 0)
                return null;

            EnsureStagingTexture(_outputBounds.Width, _outputBounds.Height);
            if (_stagingTex == 0) return null;

            CopyResource(_d3dContext, _stagingTex, texPtr);

            if (Map(_d3dContext, _stagingTex, 0, D3D11_MAP_READ, 0, out D3D11_MAPPED_SUBRESOURCE mapped) < 0)
                return null;
            try
            {
                int w = _outputBounds.Width;
                int h = _outputBounds.Height;
                int monStride = w * 4;
                if (_lastMonitorBgra is null || _lastMonitorBgra.Length != monStride * h)
                    _lastMonitorBgra = new byte[monStride * h];
                _lastMonitorW = w;
                _lastMonitorH = h;

                if (mapped.RowPitch == monStride)
                {
                    Marshal.Copy(mapped.pData, _lastMonitorBgra, 0, monStride * h);
                }
                else
                {
                    for (int y = 0; y < h; y++)
                        Marshal.Copy(mapped.pData + y * (int)mapped.RowPitch, _lastMonitorBgra, y * monStride, monStride);
                }
            }
            finally
            {
                Unmap(_d3dContext, _stagingTex, 0);
            }

            return new MonitorCrop(_lastMonitorBgra, stride, offset, target, "DXGI");
        }
        finally
        {
            if (texPtr != 0) Marshal.Release(texPtr);
            Marshal.Release(resPtr);
            if (frameAcquired && _duplication != 0) ReleaseFrame(_duplication);
        }
    }

    private static CapturedFrame SliceMonitorFrame(MonitorCrop crop)
    {
        var bounds = crop.Bounds;
        int dstStride = bounds.Width * 4;
        var dst = new byte[dstStride * bounds.Height];
        for (int y = 0; y < bounds.Height; y++)
            Buffer.BlockCopy(crop.Pixels, crop.Offset + y * crop.Stride, dst, y * dstStride, dstStride);
        ulong hash = ComputeDHash(dst, bounds.Width, bounds.Height, dstStride);
        return new CapturedFrame(dst, bounds.Width, bounds.Height, dstStride, bounds, hash, crop.Backend);
    }

    private bool InitDxgiForMonitor(nint targetMonitor)
    {
        Guid factoryIid = IidIDXGIFactory1;
        if (CreateDXGIFactory1(ref factoryIid, out nint factory) < 0 || factory == 0)
        {
            _dxgiDisabled = true;
            return false;
        }
        try
        {
            for (uint ai = 0; EnumAdapters1(factory, ai, out nint adapter) >= 0 && adapter != 0; ai++)
            {
                try
                {
                    for (uint oi = 0; EnumOutputs(adapter, oi, out nint output) >= 0 && output != 0; oi++)
                    {
                        try
                        {
                            if (GetOutputDesc(output, out DXGI_OUTPUT_DESC desc) < 0) continue;
                            if (desc.AttachedToDesktop == 0) continue;
                            if (targetMonitor != 0 && desc.Monitor != targetMonitor) continue;

                            int hrDev = D3D11CreateDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN, 0, 0, 0, 0,
                                D3D11_SDK_VERSION, out nint dev, out _, out nint ctx);
                            if (hrDev < 0 || dev == 0 || ctx == 0) continue;

                            Guid out1Iid = IidIDXGIOutput1;
                            if (Marshal.QueryInterface(output, in out1Iid, out nint output1) < 0 || output1 == 0)
                            {
                                Marshal.Release(ctx);
                                Marshal.Release(dev);
                                continue;
                            }
                            try
                            {
                                int hrDupl = DuplicateOutput(output1, dev, out nint dupl);
                                if (hrDupl < 0 || dupl == 0)
                                {
                                    Marshal.Release(ctx);
                                    Marshal.Release(dev);
                                    continue;
                                }
                                _d3dDevice = dev;
                                _d3dContext = ctx;
                                _duplication = dupl;
                                _duplMonitor = desc.Monitor;
                                _outputBounds = new ScreenRect(
                                    desc.DesktopCoordinates.Left,
                                    desc.DesktopCoordinates.Top,
                                    desc.DesktopCoordinates.Right - desc.DesktopCoordinates.Left,
                                    desc.DesktopCoordinates.Bottom - desc.DesktopCoordinates.Top);
                                return true;
                            }
                            finally { Marshal.Release(output1); }
                        }
                        finally { Marshal.Release(output); }
                    }
                }
                finally { Marshal.Release(adapter); }
            }
        }
        finally { Marshal.Release(factory); }
        return false;
    }

    private void EnsureStagingTexture(int w, int h)
    {
        if (_stagingTex != 0 && _stagingW == w && _stagingH == h) return;
        if (_stagingTex != 0) { Marshal.Release(_stagingTex); _stagingTex = 0; }
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = D3D11_CPU_ACCESS_READ,
            MiscFlags = 0,
        };
        if (CreateTexture2D(_d3dDevice, in desc, 0, out nint tex) >= 0)
        {
            _stagingTex = tex;
            _stagingW = w;
            _stagingH = h;
        }
    }

    private void ReleaseDxgi()
    {
        if (_stagingTex != 0) { Marshal.Release(_stagingTex); _stagingTex = 0; }
        if (_duplication != 0) { Marshal.Release(_duplication); _duplication = 0; }
        if (_d3dContext != 0) { Marshal.Release(_d3dContext); _d3dContext = 0; }
        if (_d3dDevice != 0) { Marshal.Release(_d3dDevice); _d3dDevice = 0; }
        _stagingW = 0;
        _stagingH = 0;
        _duplMonitor = 0;
        _lastMonitorBgra = null;
    }

    public static CapturedFrame? CaptureBitBlt(ScreenRect target)
    {
        int w = target.Width, h = target.Height;
        if (w < 4 || h < 4) return null;
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            nint screenDc = GetDC(0);
            if (screenDc == 0) return null;
            try
            {
                nint targetDc = g.GetHdc();
                try
                {
                    if (!BitBlt(targetDc, 0, 0, w, h, screenDc, target.X, target.Y, 0x00CC0020 /* SRCCOPY */))
                        return null;
                }
                finally { g.ReleaseHdc(targetDc); }
            }
            finally { ReleaseDC(0, screenDc); }
        }

        BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = w * 4;
            var pixels = new byte[stride * h];
            if (data.Stride == stride)
                Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            else
                for (int y = 0; y < h; y++)
                    Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * stride, stride);
            ulong hash = ComputeDHash(pixels, w, h, stride);
            return new CapturedFrame(pixels, w, h, stride, target, hash, "BitBlt");
        }
        finally { bmp.UnlockBits(data); }
    }

    /// <summary>Fast 64-bit difference hash (dHash) over 9×8 luma grid in sub-millisecond time.</summary>
    public static ulong ComputeDHash(byte[] bgra, int width, int height, int stride) =>
        ComputeRegionHash(bgra, width, height, stride, 0, 0, width, height);

    public static ulong ComputeRegionHash(byte[] bgra, int width, int height, int stride, int rx, int ry, int rw, int rh)
    {
        if (rw < 9 || rh < 8 || bgra.Length == 0) return 0;
        ulong hash = 0;
        int bit = 0;
        for (int gy = 0; gy < 8; gy++)
        {
            int py = Math.Clamp(ry + (int)((gy + 0.5) * rh / 8.0), 0, height - 1);
            int rowOff = py * stride;
            int prev = 0;
            for (int gx = 0; gx < 9; gx++)
            {
                int px = Math.Clamp(rx + (int)((gx + 0.5) * rw / 9.0), 0, width - 1);
                int idx = rowOff + px * 4;
                int luma = idx + 2 < bgra.Length ? (bgra[idx + 2] * 3 + bgra[idx + 1] * 6 + bgra[idx]) / 10 : 0;
                if (gx > 0)
                {
                    if (luma > prev) hash |= 1UL << bit;
                    bit++;
                }
                prev = luma;
            }
        }
        return hash;
    }

    public static int HammingDistance(ulong a, ulong b) => System.Numerics.BitOperations.PopCount(a ^ b);

    /// <summary>
    /// Fast downsampled grayscale grid (default 24x16 = 384 bytes) for detecting visual board/canvas
    /// progress (e.g. 2048 tiles sliding, Excalidraw shapes) where UIA3 trees stay completely unchanged.
    /// </summary>
    public byte[]? CaptureVisualSignature(nint hwnd, int gridW = 24, int gridH = 16)
    {
        if (_disposed || hwnd == 0 || !ElementRefTable.IsWindowAlive(hwnd) || gridW <= 0 || gridH <= 0) return null;
        var bounds = GetClientScreenBounds(hwnd);
        if (bounds.Width < Math.Max(16, gridW) || bounds.Height < Math.Max(16, gridH)) return null;
        var signature = TryReadDxgi(bounds, hwnd, crop => BuildVisualSignature(
            crop.Pixels.AsSpan(crop.Offset), bounds.Width, bounds.Height, crop.Stride, gridW, gridH));
        if (signature is not null) return signature;

        CapturedFrame? frame = CaptureBitBlt(bounds);
        if (frame is null || frame.Width < gridW || frame.Height < gridH || frame.BgraPixels.Length == 0)
            return null;
        return BuildVisualSignature(frame.BgraPixels, frame.Width, frame.Height, frame.Stride, gridW, gridH);
    }

    public static byte[] BuildVisualSignature(ReadOnlySpan<byte> bgra, int width, int height, int stride, int gridW = 24, int gridH = 16)
    {
        var sig = new byte[gridW * gridH];
        for (int gy = 0; gy < gridH; gy++)
        {
            int py = Math.Clamp((int)((gy + 0.5) * height / gridH), 0, height - 1);
            int rowOff = py * stride;
            for (int gx = 0; gx < gridW; gx++)
            {
                int px = Math.Clamp((int)((gx + 0.5) * width / gridW), 0, width - 1);
                int idx = rowOff + px * 4;
                sig[gy * gridW + gx] = idx + 2 < bgra.Length
                    ? (byte)((bgra[idx + 2] * 3 + bgra[idx + 1] * 6 + bgra[idx]) / 10)
                    : (byte)0;
            }
        }
        return sig;
    }

    public static double ComputeVisualDiffFraction(byte[]? before, byte[]? after, int lumaThreshold = 10)
    {
        if (before is null || after is null || before.Length == 0 || before.Length != after.Length)
            return 0;
        int changed = 0;
        for (int i = 0; i < before.Length; i++)
        {
            if (Math.Abs(before[i] - after[i]) >= lumaThreshold)
                changed++;
        }
        return (double)changed / before.Length;
    }

    public static string ComputeVisualBucketToken(byte[]? sig)
    {
        if (sig is null || sig.Length == 0) return "";
        uint h = 2166136261u;
        for (int i = 0; i < sig.Length; i++)
        {
            h ^= (uint)(sig[i] >> 4);
            h *= 16777619u;
        }
        return $"vis:{h:X8}";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            _idleReleaseTimer?.Dispose();
            _idleReleaseTimer = null;
            ReleaseDxgi();
            _lastMonitorBgra = null;
        }
    }

    // --- VTable Helpers (pure managed, zero unsafe blocks) ---
    private static nint VtblSlot(nint comObj, int index) => Marshal.ReadIntPtr(Marshal.ReadIntPtr(comObj), index * nint.Size);

    private static int EnumAdapters1(nint factory, uint index, out nint adapter) =>
        Marshal.GetDelegateForFunctionPointer<EnumByIndexFn>(VtblSlot(factory, 12))(factory, index, out adapter);

    private static int EnumOutputs(nint adapter, uint index, out nint output) =>
        Marshal.GetDelegateForFunctionPointer<EnumByIndexFn>(VtblSlot(adapter, 7))(adapter, index, out output);

    private static int GetOutputDesc(nint output, out DXGI_OUTPUT_DESC desc) =>
        Marshal.GetDelegateForFunctionPointer<GetOutputDescFn>(VtblSlot(output, 7))(output, out desc);

    private static int DuplicateOutput(nint output1, nint device, out nint dupl) =>
        Marshal.GetDelegateForFunctionPointer<DuplicateOutputFn>(VtblSlot(output1, 22))(output1, device, out dupl);

    private static int AcquireNextFrame(nint dupl, uint timeoutMs, out DXGI_OUTDUPL_FRAME_INFO info, out nint desktopRes) =>
        Marshal.GetDelegateForFunctionPointer<AcquireNextFrameFn>(VtblSlot(dupl, 8))(dupl, timeoutMs, out info, out desktopRes);

    private static int ReleaseFrame(nint dupl) =>
        Marshal.GetDelegateForFunctionPointer<ReleaseFrameFn>(VtblSlot(dupl, 14))(dupl);

    private static int CreateTexture2D(nint device, in D3D11_TEXTURE2D_DESC desc, nint initialData, out nint texture) =>
        Marshal.GetDelegateForFunctionPointer<CreateTexture2DFn>(VtblSlot(device, 5))(device, in desc, initialData, out texture);

    private static void CopyResource(nint context, nint dst, nint src) =>
        Marshal.GetDelegateForFunctionPointer<CopyResourceFn>(VtblSlot(context, 47))(context, dst, src);

    private static int Map(nint context, nint res, uint subRes, int mapType, uint flags, out D3D11_MAPPED_SUBRESOURCE mapped) =>
        Marshal.GetDelegateForFunctionPointer<MapFn>(VtblSlot(context, 14))(context, res, subRes, mapType, flags, out mapped);

    private static void Unmap(nint context, nint res, uint subRes) =>
        Marshal.GetDelegateForFunctionPointer<UnmapFn>(VtblSlot(context, 15))(context, res, subRes);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumByIndexFn(nint pThis, uint index, out nint pOut);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetOutputDescFn(nint pThis, out DXGI_OUTPUT_DESC pDesc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DuplicateOutputFn(nint pThis, nint pDevice, out nint ppOutputDupl);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AcquireNextFrameFn(nint pThis, uint timeoutMs, out DXGI_OUTDUPL_FRAME_INFO pInfo, out nint ppDesktopResource);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReleaseFrameFn(nint pThis);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateTexture2DFn(nint pThis, in D3D11_TEXTURE2D_DESC pDesc, nint pInitialData, out nint ppTexture2D);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyResourceFn(nint pThis, nint pDst, nint pSrc);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MapFn(nint pThis, nint pRes, uint subRes, int mapType, uint flags, out D3D11_MAPPED_SUBRESOURCE pMapped);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UnmapFn(nint pThis, nint pRes, uint subRes);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_OUTPUT_DESC
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        public RECT DesktopCoordinates;
        public int AttachedToDesktop;
        public int Rotation;
        public nint Monitor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTDUPL_POINTER_POSITION
    {
        public POINT Position;
        public int Visible;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_OUTDUPL_FRAME_INFO
    {
        public long LastPresentTime;
        public long LastMouseUpdateTime;
        public uint AccumulatedFrames;
        public int RectsCoalesced;
        public int ProtectedContentMaskedOut;
        public DXGI_OUTDUPL_POINTER_POSITION PointerPosition;
        public uint TotalMetadataBufferSize;
        public uint PointerShapeBufferSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DXGI_SAMPLE_DESC { public uint Count, Quality; }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize;
        public int Format;
        public DXGI_SAMPLE_DESC SampleDesc;
        public int Usage;
        public uint BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3D11_MAPPED_SUBRESOURCE
    {
        public nint pData;
        public uint RowPitch, DepthPitch;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("dxgi.dll")] private static extern int CreateDXGIFactory1(ref Guid riid, out nint ppFactory);
    [DllImport("d3d11.dll")] private static extern int D3D11CreateDevice(nint pAdapter, int driverType, nint software, uint flags, nint featureLevels, uint numFeatureLevels, uint sdkVersion, out nint ppDevice, out int pFeatureLevel, out nint ppImmediateContext);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLongW(nint hwnd, int index, int value);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, uint dwAttribute, out int pvAttribute, int cbAttribute);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetWindowAttributeRect(nint hwnd, uint dwAttribute, out RECT pvAttribute, int cbAttribute);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowDisplayAffinity(nint hWnd, out uint pdwAffinity);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(nint hWnd, out RECT lpRect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ClientToScreen(nint hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);
    [DllImport("user32.dll")] private static extern nint MonitorFromRect(in RECT lprc, uint dwFlags);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool BitBlt(nint hdcDest, int xDest, int yDest, int w, int h, nint hdcSrc, int xSrc, int ySrc, uint rop);
}
