using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nothing.ComputerUse;

/// <summary>
/// Replaces the actual Windows OS cursor (OCR_NORMAL, OCR_HAND, OCR_APPSTARTING, OCR_IBEAM)
/// with a high-DPI Codex-style sculpted vector cursor while Computer Use is acting.
/// Zero overlay window, zero double cursor, hardware-native 144Hz/240Hz smoothness,
/// and guaranteed restore via backup CopyIcon handles + SPI_SETCURSORS on exit/crash.
/// </summary>
internal static class SystemCursorManager
{
    private const uint IMAGE_CURSOR = 2;
    private const uint LR_SHARED = 0x00008000;
    private const uint SPI_SETCURSORS = 0x0057;
    private const uint SPI_GETCURSORBASESIZE = 0x2028;
    private const uint BI_BITFIELDS = 3;
    private const uint LCS_sRGB = 0x73524742;

    private const uint OCR_NORMAL = 32512;
    private const uint OCR_IBEAM = 32513;
    private const uint OCR_APPSTARTING = 32650;
    private const uint OCR_HAND = 32649;

    private static readonly uint[] ArrowSlots = [OCR_NORMAL, OCR_HAND, OCR_APPSTARTING];
    private static readonly uint[] AllSlots = [OCR_NORMAL, OCR_HAND, OCR_APPSTARTING, OCR_IBEAM];

    private static readonly object Sync = new();
    private static readonly HashSet<string> PinnedOwners = new(StringComparer.Ordinal);
    private static string? _sentinelPath;
    private static nint _normalCursor;
    private static nint _pressedCursor;
    private static nint _iBeamCursor;
    private static int _cachedSize;
    private static volatile bool _isActive;
    private static volatile bool _isPressed;
    private static bool _swapFailed;

    public static bool IsActive => _isActive;
    public static bool IsPressed => _isPressed;
    public static bool IsPinned { get { lock (Sync) return PinnedOwners.Count > 0; } }

    /// <summary>
    /// Pins the Codex cursor for the full lifetime of an active Live Call, task, or routine
    /// so intermediate pauses, thinking turns, approvals, or instant actions never flicker back.
    /// </summary>
    public static bool Pin(string owner)
    {
        if (string.IsNullOrWhiteSpace(owner)) return _isActive;
        lock (Sync)
        {
            PinnedOwners.Add(owner);
        }
        return Activate();
    }

    public static void Unpin(string owner)
    {
        if (string.IsNullOrWhiteSpace(owner)) return;
        lock (Sync)
        {
            PinnedOwners.Remove(owner);
            if (PinnedOwners.Count == 0)
                RestoreLocked();
        }
    }

    /// <summary>
    /// Called by transient UI hide hooks (e.g., between steps or after a single instant command).
    /// No-op while any Live Call, task, or routine pin is still held!
    /// </summary>
    public static void ReleaseTransient()
    {
        lock (Sync)
        {
            if (PinnedOwners.Count > 0) return;
            RestoreLocked();
        }
    }

    /// <summary>
    /// Computes crisp cursor canvas size matching the user's Windows cursor base size and system DPI.
    /// </summary>
    internal static int ComputeCursorSize()
    {
        int baseSize = 32;
        try
        {
            if (SystemParametersInfoInt(SPI_GETCURSORBASESIZE, 0, out int reported, 0) && reported >= 24 && reported <= 128)
                baseSize = reported;
        }
        catch { }
        uint dpi = 96;
        try
        {
            uint d = GetDpiForSystem();
            if (d >= 72 && d <= 384) dpi = d;
        }
        catch { }
        return Math.Clamp((int)Math.Round(baseSize * (dpi / 96.0) * 1.12), 36, 96);
    }

    public static void ConfigureAndRecover(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) return;
        lock (Sync)
        {
            try
            {
                Directory.CreateDirectory(dataDirectory);
                _sentinelPath = Path.Combine(dataDirectory, ".codex-cursor-lock");
                if (File.Exists(_sentinelPath))
                {
                    // Previous process ended abruptly (crash/kill/power loss) while the OS cursor was swapped.
                    SystemParametersInfo(SPI_SETCURSORS, 0, 0, 0);
                    File.Delete(_sentinelPath);
                }
            }
            catch { }
        }
    }

    public static bool Activate()
    {
        if (_isActive) return true;
        lock (Sync)
        {
            if (_isActive) return true;
            if (_swapFailed) return false;
            try
            {
                EnsureCursorsBuiltLocked();
                if (_normalCursor == 0 || _pressedCursor == 0 || _iBeamCursor == 0)
                {
                    _swapFailed = true;
                    return false;
                }

                // Mark sentinel BEFORE swapping so a crash/forced kill self-heals on next startup!
                WriteSentinelLocked();

                bool anyOk = false;
                foreach (uint id in ArrowSlots)
                    anyOk |= ApplyCopy(_normalCursor, id);
                ApplyCopy(_iBeamCursor, OCR_IBEAM);

                if (!anyOk)
                {
                    RestoreLocked();
                    _swapFailed = true;
                    return false;
                }
                _isPressed = false;
                _isActive = true;
                return true;
            }
            catch
            {
                try { RestoreLocked(); } catch { }
                return false;
            }
        }
    }

    public static void SetPressed(bool pressed)
    {
        if (!_isActive || _isPressed == pressed) return;
        lock (Sync)
        {
            if (!_isActive || _isPressed == pressed) return;
            nint src = pressed ? _pressedCursor : _normalCursor;
            if (src == 0) return;
            foreach (uint id in ArrowSlots)
                ApplyCopy(src, id);
            _isPressed = pressed;
        }
    }

    public static void Restore()
    {
        if (!_isActive && (_sentinelPath is null || !File.Exists(_sentinelPath))) return;
        lock (Sync)
        {
            RestoreLocked();
        }
    }

    /// <summary>
    /// Unconditional static emergency restore for App exit, session ending, and fatal crash handlers.
    /// Always reloads Windows' true Registry cursor scheme via SPI_SETCURSORS (never a stale snapshot).
    /// </summary>
    public static void EmergencyRestore()
    {
        try
        {
            bool hadState;
            lock (Sync)
            {
                hadState = _isActive || PinnedOwners.Count > 0 || (_sentinelPath is not null && File.Exists(_sentinelPath));
                PinnedOwners.Clear();
                _isActive = false;
                _isPressed = false;
                DeleteSentinelLocked();
            }
            if (hadState)
                SystemParametersInfo(SPI_SETCURSORS, 0, 0, 0);
        }
        catch { }
    }

    private static void RestoreLocked()
    {
        bool hadAny = _isActive || (_sentinelPath is not null && File.Exists(_sentinelPath));
        _isActive = false;
        _isPressed = false;
        DeleteSentinelLocked();
        if (!hadAny) return;
        // Reload the true user cursor scheme from the Registry so a stuck AI cursor can NEVER be re-saved as "original"!
        try { SystemParametersInfo(SPI_SETCURSORS, 0, 0, 0); } catch { }
    }

    private static void WriteSentinelLocked()
    {
        try
        {
            if (!string.IsNullOrEmpty(_sentinelPath))
                File.WriteAllText(_sentinelPath, Environment.ProcessId.ToString());
        }
        catch { }
    }

    private static void DeleteSentinelLocked()
    {
        try
        {
            if (!string.IsNullOrEmpty(_sentinelPath) && File.Exists(_sentinelPath))
                File.Delete(_sentinelPath);
        }
        catch { }
    }

    private static bool ApplyCopy(nint sourceHandle, uint ocrId)
    {
        nint copy = CopyIcon(sourceHandle);
        if (copy == 0) return false;
        if (SetSystemCursor(copy, ocrId)) return true;
        DestroyIcon(copy);
        return false;
    }

    private static void EnsureCursorsBuiltLocked()
    {
        int size = ComputeCursorSize();
        if (_cachedSize == size && _normalCursor != 0 && _pressedCursor != 0 && _iBeamCursor != 0)
            return;

        if (_normalCursor != 0) { DestroyIcon(_normalCursor); _normalCursor = 0; }
        if (_pressedCursor != 0) { DestroyIcon(_pressedCursor); _pressedCursor = 0; }
        if (_iBeamCursor != 0) { DestroyIcon(_iBeamCursor); _iBeamCursor = 0; }

        (byte[] normalBgra, int hotX, int hotY) = RenderOnSta(() => RenderArrowPixels(size, pressed: false));
        (byte[] pressedBgra, int pHotX, int pHotY) = RenderOnSta(() => RenderArrowPixels(size, pressed: true));
        (byte[] beamBgra, int bHotX, int bHotY) = RenderOnSta(() => RenderIBeamPixels(size));

        _normalCursor = CreateCursorFromBgra(normalBgra, size, size, hotX, hotY);
        _pressedCursor = CreateCursorFromBgra(pressedBgra, size, size, pHotX, pHotY);
        _iBeamCursor = CreateCursorFromBgra(beamBgra, size, size, bHotX, bHotY);
        _cachedSize = size;
    }

    internal static (byte[] Bgra, int HotX, int HotY) RenderArrowPixels(int size, bool pressed)
    {
        double s = size / 32.0;
        // Exact arrow tip sits at (5, 5) in 32x32 virtual space -> plenty of margin for soft glow + shadow!
        double tipX = 5.0 * s;
        double tipY = 5.0 * s;
        double bodyScale = pressed ? 0.88 : 1.0;

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            // Soft luminous tip glow directly beneath the hotspot
            var haloCenter = new Point(tipX, tipY);
            double haloR = (pressed ? 6.4 : 5.2) * s;
            var halo = new RadialGradientBrush
            {
                Center = haloCenter,
                GradientOrigin = haloCenter,
                RadiusX = haloR,
                RadiusY = haloR,
                MappingMode = BrushMappingMode.Absolute,
                GradientStops = pressed
                    ? [
                        new GradientStop(Color.FromArgb(0xC8, 0x6E, 0xF2, 0xA0), 0.0),
                        new GradientStop(Color.FromArgb(0x48, 0x9B, 0xFF, 0xC2), 0.55),
                        new GradientStop(Color.FromArgb(0x00, 0x6E, 0xF2, 0xA0), 1.0),
                    ]
                    : [
                        new GradientStop(Color.FromArgb(0x6E, 0xD8, 0xE8, 0xFF), 0.0),
                        new GradientStop(Color.FromArgb(0x28, 0x9C, 0xF0, 0xBA), 0.55),
                        new GradientStop(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1.0),
                    ],
            };
            dc.DrawEllipse(halo, null, haloCenter, haloR, haloR);

            // Scale pointer around exact hotspot so pressed dip never shifts the click pixel!
            dc.PushTransform(new ScaleTransform(bodyScale, bodyScale, tipX, tipY));

            Geometry pointer = Geometry.Parse(
                "M 5.4,4.7 C 4.5,4.1 3.5,4.9 3.7,6.0 L 7.4,24.8 C 7.7,26.3 9.5,26.7 10.5,25.5 " +
                "L 14.3,20.7 C 14.9,20.0 15.8,19.5 16.8,19.4 L 22.9,18.9 C 24.4,18.7 25.0,16.8 23.7,16.0 Z");
            var scaleGeo = new ScaleTransform(s, s);

            // Subtle ambient drop shadow offset down-right for crisp readability on light backgrounds
            var shadowTransform = new TransformGroup();
            shadowTransform.Children.Add(scaleGeo);
            shadowTransform.Children.Add(new TranslateTransform(0.75 * s, 1.35 * s));
            dc.PushTransform(shadowTransform);
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(0x46, 0x00, 0x00, 0x00)), null, pointer);
            dc.Pop();

            dc.PushTransform(scaleGeo);

            // Outer dark contact rim ensures razor visibility on pure white pages and dark editors
            var contactPen = new Pen(new SolidColorBrush(Color.FromArgb(0x8A, 0x05, 0x07, 0x0B)), 2.8)
            {
                LineJoin = PenLineJoin.Round,
            };
            dc.DrawGeometry(null, contactPen, pointer);

            // Obsidian-graphite sculpted gradient body
            var bodyBrush = new LinearGradientBrush(
                pressed ? Color.FromRgb(0x3D, 0x46, 0x5E) : Color.FromRgb(0x30, 0x36, 0x46),
                Color.FromRgb(0x09, 0x0B, 0x10),
                new Point(0.12, 0.0),
                new Point(0.92, 1.0));
            var rimPen = new Pen(new SolidColorBrush(pressed ? Color.FromRgb(0xD8, 0xFF, 0xE6) : Color.FromRgb(0xF8, 0xFA, 0xFF)), 1.5)
            {
                LineJoin = PenLineJoin.Round,
            };
            dc.DrawGeometry(bodyBrush, rimPen, pointer);

            // Inner specular flank highlight
            Geometry sheen = Geometry.Parse("M 5.9,6.8 L 8.7,21.2");
            var sheenPen = new Pen(new SolidColorBrush(Color.FromArgb(0x5A, 0xFF, 0xFF, 0xFF)), 0.85)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
            };
            dc.DrawGeometry(null, sheenPen, sheen);

            // Tiny luminous status jewel embedded near the tail so it unmistakably reads as Codex / Nothing AI
            var jewelBrush = new SolidColorBrush(pressed ? Color.FromRgb(0x6E, 0xF2, 0xA0) : Color.FromRgb(0x7B, 0xEC, 0xA8));
            dc.DrawEllipse(jewelBrush, new Pen(new SolidColorBrush(Color.FromArgb(0xA0, 0x09, 0x0B, 0x10)), 0.55),
                new Point(11.3, 15.2), 1.65, 1.65);

            dc.Pop(); // scaleGeo
            dc.Pop(); // bodyScale
        }

        return (RasterizeVisual(visual, size), (int)Math.Round(tipX), (int)Math.Round(tipY));
    }

    internal static (byte[] Bgra, int HotX, int HotY) RenderIBeamPixels(int size)
    {
        double s = size / 32.0;
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(s, s));
            Geometry beam = Geometry.Parse(
                "M 11.5,5.5 C 14.0,5.5 15.5,6.8 16.0,8.2 C 16.5,6.8 18.0,5.5 20.5,5.5 " +
                "M 16.0,8.2 L 16.0,23.8 " +
                "M 11.5,26.5 C 14.0,26.5 15.5,25.2 16.0,23.8 C 16.5,25.2 18.0,26.5 20.5,26.5");

            var darkRim = new Pen(new SolidColorBrush(Color.FromArgb(0xDC, 0x09, 0x0B, 0x10)), 3.6)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
            var lightCore = new Pen(new SolidColorBrush(Color.FromRgb(0xF6, 0xF9, 0xFF)), 1.55)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
            dc.DrawGeometry(null, darkRim, beam);
            dc.DrawGeometry(null, lightCore, beam);

            // Subtle emerald midpoint pip
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0x7B, 0xEC, 0xA8)), null, new Point(16.0, 16.0), 1.4, 1.4);
            dc.Pop();
        }
        return (RasterizeVisual(visual, size), size / 2, size / 2);
    }

    private static byte[] RasterizeVisual(DrawingVisual visual, int size)
    {
        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        int stride = size * 4;
        byte[] bgra = new byte[stride * size];
        rtb.CopyPixels(bgra, stride, 0);
        return bgra;
    }

    private static T RenderOnSta<T>(Func<T> factory)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return factory();
        T? result = default;
        Exception? err = null;
        var sta = new Thread(() =>
        {
            try { result = factory(); }
            catch (Exception ex) { err = ex; }
        })
        {
            IsBackground = true,
        };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();
        if (err is not null) throw new InvalidOperationException("Failed to render Codex cursor.", err);
        return result!;
    }

    private static nint CreateCursorFromBgra(byte[] bgra, int width, int height, int hotX, int hotY)
    {
        var bih = new BITMAPV5HEADER
        {
            bV5Size = (uint)Marshal.SizeOf<BITMAPV5HEADER>(),
            bV5Width = width,
            bV5Height = -height, // top-down DIB matches WPF CopyPixels row order
            bV5Planes = 1,
            bV5BitCount = 32,
            bV5Compression = BI_BITFIELDS,
            bV5RedMask = 0x00FF0000,
            bV5GreenMask = 0x0000FF00,
            bV5BlueMask = 0x000000FF,
            bV5AlphaMask = 0xFF000000,
            bV5CSType = LCS_sRGB,
        };

        nint hColor = CreateDIBSection(0, ref bih, 0, out nint ppvBits, 0, 0);
        if (hColor == 0 || ppvBits == 0) return 0;
        Marshal.Copy(bgra, 0, ppvBits, bgra.Length);

        int maskStride = ((width + 15) / 16) * 2;
        byte[] zeroMask = new byte[maskStride * height];
        nint hMask = CreateBitmap(width, height, 1, 1, zeroMask);
        if (hMask == 0)
        {
            DeleteObject(hColor);
            return 0;
        }

        var ii = new ICONINFO
        {
            fIcon = false,
            xHotspot = (uint)Math.Clamp(hotX, 0, width - 1),
            yHotspot = (uint)Math.Clamp(hotY, 0, height - 1),
            hbmMask = hMask,
            hbmColor = hColor,
        };
        nint hCursor = CreateIconIndirect(ref ii);
        DeleteObject(hColor);
        DeleteObject(hMask);
        return hCursor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPV5HEADER
    {
        public uint bV5Size;
        public int bV5Width;
        public int bV5Height;
        public ushort bV5Planes;
        public ushort bV5BitCount;
        public uint bV5Compression;
        public uint bV5SizeImage;
        public int bV5XPelsPerMeter;
        public int bV5YPelsPerMeter;
        public uint bV5ClrUsed;
        public uint bV5ClrImportant;
        public uint bV5RedMask;
        public uint bV5GreenMask;
        public uint bV5BlueMask;
        public uint bV5AlphaMask;
        public uint bV5CSType;
        public int bV5EndpointsRedX, bV5EndpointsRedY, bV5EndpointsRedZ;
        public int bV5EndpointsGreenX, bV5EndpointsGreenY, bV5EndpointsGreenZ;
        public int bV5EndpointsBlueX, bV5EndpointsBlueY, bV5EndpointsBlueZ;
        public uint bV5GammaRed;
        public uint bV5GammaGreen;
        public uint bV5GammaBlue;
        public uint bV5Intent;
        public uint bV5ProfileData;
        public uint bV5ProfileSize;
        public uint bV5Reserved;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern nint LoadImage(nint hInst, nint name, uint type, int cx, int cy, uint fuLoad);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint CopyIcon(nint hIcon);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool DestroyIcon(nint hIcon);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetSystemCursor(nint hcur, uint id);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint CreateIconIndirect(ref ICONINFO piconinfo);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, nint pvParam, uint fWinIni);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)] private static extern bool SystemParametersInfoInt(uint uiAction, uint uiParam, out int pvParam, uint fWinIni);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateDIBSection(nint hdc, ref BITMAPV5HEADER pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, byte[] lpBits);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint hObject);
}
