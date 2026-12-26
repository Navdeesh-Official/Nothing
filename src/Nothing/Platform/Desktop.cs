using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Nothing;

internal sealed class DesktopHotkeys : IDisposable
{
    private const uint NoRepeat = 0x4000;
    private static readonly ShortcutAction[] GlobalActions =
    [
        ShortcutAction.Overlay, ShortcutAction.Capture,
#if NOTHING_LAPTOP
        ShortcutAction.ComputerUse, ShortcutAction.LiveCall,
#endif
    ];
    private readonly HwndSource _source;
    private readonly Action _open;
    private readonly Action _capture;
#if NOTHING_LAPTOP
    private readonly Action? _computerUse;
    private readonly Action? _liveCall;
#endif
    private readonly Dictionary<ShortcutAction, Shortcut> _active = [];
    private IReadOnlyDictionary<ShortcutAction, Shortcut> _requested;

    public Action<Shortcut>? Recorder { get; set; }
    public string? OpenGesture => Label(ShortcutAction.Overlay);
    public string? CaptureGesture => Label(ShortcutAction.Capture);

    public DesktopHotkeys(Action open, Action capture, IReadOnlyDictionary<ShortcutAction, Shortcut> requested
#if NOTHING_LAPTOP
        , Action? computerUse = null, Action? liveCall = null
#endif
        )
    {
        _open = open;
        _capture = capture;
#if NOTHING_LAPTOP
        _computerUse = computerUse;
        _liveCall = liveCall;
#endif
        _requested = requested;
        _source = new HwndSource(new HwndSourceParameters("Nothing hotkeys") { ParentWindow = new IntPtr(-3) });
        _source.AddHook(OnMessage);
        foreach (ShortcutAction action in GlobalActions)
        {
            if (Register(action, requested[action])) continue;
            Shortcut primary = Shortcuts.Options.First(option => option.Action == action).Default;
            Shortcut alternate =
#if NOTHING_LAPTOP
                action == ShortcutAction.ComputerUse ? new(Key.Space, ModifierKeys.Control | ModifierKeys.Shift)
                : action == ShortcutAction.LiveCall ? new(Key.V, ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt)
                :
#endif
                new(primary.Key, ModifierKeys.Control | ModifierKeys.Alt);
            if (requested[action] == primary && !requested.Values.Contains(alternate)) Register(action, alternate);
        }
    }

    public string? Label(ShortcutAction action) => _active.TryGetValue(action, out Shortcut shortcut) ? shortcut.Label : null;

    public string? Update(IReadOnlyDictionary<ShortcutAction, Shortcut> requested)
    {
        ShortcutAction[] changed = GlobalActions.Where(action => requested[action] != _requested[action] ||
            (_active.TryGetValue(action, out Shortcut current) && requested.Any(pair => pair.Key != action && pair.Value == current)))
            .ToArray();
        var previous = _active.Where(item => changed.Contains(item.Key)).ToArray();
        foreach (ShortcutAction action in changed) Unregister(action);
        foreach (ShortcutAction action in changed)
        {
            if (Register(action, requested[action])) continue;
            foreach (ShortcutAction undo in changed) Unregister(undo);
            foreach (var binding in previous) Register(binding.Key, binding.Value);
            return $"Windows could not register {requested[action].Label}. Choose a different system-wide shortcut.";
        }
        _requested = requested;
        return null;
    }

    private static int HotkeyId(ShortcutAction action) => (int)action + 1;

    private bool Register(ShortcutAction action, Shortcut gesture)
    {
        if (!Desktop.RegisterHotKey(_source.Handle, HotkeyId(action), (uint)gesture.Modifiers | NoRepeat,
            (uint)KeyInterop.VirtualKeyFromKey(gesture.Key))) return false;
        _active.Add(action, gesture);
        return true;
    }

    private void Unregister(ShortcutAction action)
    {
        if (_active.Remove(action)) Desktop.UnregisterHotKey(_source.Handle, HotkeyId(action));
    }

    private IntPtr OnMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != 0x0312) return IntPtr.Zero;
        var action = (ShortcutAction)(wParam.ToInt32() - 1);
        if (!_active.TryGetValue(action, out Shortcut gesture)) return IntPtr.Zero;
        handled = true;
        if (Recorder is not null) Recorder(gesture);
        else if (action == ShortcutAction.Overlay) _open();
        else if (action == ShortcutAction.Capture) _capture();
#if NOTHING_LAPTOP
        else if (action == ShortcutAction.ComputerUse) _computerUse?.Invoke();
        else if (action == ShortcutAction.LiveCall) _liveCall?.Invoke();
#endif
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        foreach (ShortcutAction action in GlobalActions) Unregister(action);
        _source.Dispose();
    }
}

internal static class Desktop
{
    public static Forms.Screen ActiveScreen()
    {
        IntPtr foreground = GetForegroundWindow();
        return foreground == IntPtr.Zero ? Forms.Screen.FromPoint(Forms.Cursor.Position) : Forms.Screen.FromHandle(foreground);
    }

    public static void Place(Window window, Forms.Screen screen, bool toast = false)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        Drawing.Rectangle bounds = screen.WorkingArea;
        GetWindowRect(handle, out Rect rectangle);
        int width = rectangle.Right - rectangle.Left;
        int height = rectangle.Bottom - rectangle.Top;
        int left = toast ? bounds.Right - width - 22 : bounds.Left + (bounds.Width - width) / 2;
        int top = toast ? bounds.Bottom - height - 22 : bounds.Top + (bounds.Height - height) / 2;
        SetWindowPos(handle, IntPtr.Zero, Math.Max(bounds.Left, left), Math.Max(bounds.Top, top), 0, 0, 0x0015);
    }

    public static void KeepOnScreen(Window window)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out Rect bounds)) return;
        Drawing.Rectangle area = Forms.Screen.FromHandle(handle).WorkingArea;
        int top = Math.Max(area.Top, Math.Min(bounds.Top, area.Bottom - (bounds.Bottom - bounds.Top) - 13));
        if (top != bounds.Top) SetWindowPos(handle, IntPtr.Zero, bounds.Left, top, 0, 0, 0x0015);
    }

    public static bool IsOnScreen(Window window)
    {
        if (!GetWindowRect(new WindowInteropHelper(window).Handle, out Rect bounds)) return false;
        var title = Drawing.Rectangle.FromLTRB(bounds.Left + 60, bounds.Top, bounds.Right - 60, bounds.Top + 40);
        return Forms.Screen.AllScreens.Any(screen => screen.WorkingArea.IntersectsWith(title));
    }

    public static void FillWorkArea(Window window)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        Drawing.Rectangle area = Forms.Screen.FromHandle(handle).WorkingArea;
        SetWindowPos(handle, IntPtr.Zero, area.Left, area.Top, area.Width, area.Height, 0x0014);
    }

    /// <summary>The Windows hit-test code for a window edge at a screen point, or 0 inside the window.</summary>
    public static int ResizeEdge(IntPtr handle, int x, int y)
    {
        if (!GetWindowRect(handle, out Rect bounds)) return 0;
        const int grip = 6;
        bool left = x < bounds.Left + grip, right = x >= bounds.Right - grip;
        bool top = y < bounds.Top + grip, bottom = y >= bounds.Bottom - grip;
        if (top) return left ? 13 : right ? 14 : 12;
        if (bottom) return left ? 16 : right ? 17 : 15;
        return left ? 10 : right ? 11 : 0;
    }

    public static Size WorkspaceSize(Forms.Screen screen)
    {
        var point = new Point { X = screen.Bounds.Left + 1, Y = screen.Bounds.Top + 1 };
        IntPtr monitor = MonitorFromPoint(point, 2);
        double scale = GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 ? dpi / 96d : 1d;
        return new Size(screen.WorkingArea.Width / scale, screen.WorkingArea.Height / scale);
    }

    public static void Focus(Window window)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        SetForegroundWindow(handle);
        window.Activate();
    }

    public static void MakeToast(Window window)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        int style = GetWindowLong(handle, -20);
        SetWindowLong(handle, -20, style | 0x08000000 | 0x00000020 | 0x00000080);
    }

    public static PendingPhoto Screenshot()
    {
        Drawing.Rectangle area = Forms.SystemInformation.VirtualScreen;
        using var source = new Drawing.Bitmap(area.Width, area.Height, Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (Drawing.Graphics graphics = Drawing.Graphics.FromImage(source))
        {
            IntPtr screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            try
            {
                IntPtr target = graphics.GetHdc();
                try
                {
                    const uint copyWithLayeredWindows = 0x40CC0020;
                    if (!BitBlt(target, 0, 0, area.Width, area.Height, screen, area.Left, area.Top, copyWithLayeredWindows))
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                }
                finally { graphics.ReleaseHdc(target); }
            }
            finally { ReleaseDC(IntPtr.Zero, screen); }
        }

        (int width, int height) = Fit(source.Width, source.Height);
        using var resized = new Drawing.Bitmap(width, height, Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (Drawing.Graphics graphics = Drawing.Graphics.FromImage(resized))
        {
            graphics.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(source, new Drawing.Rectangle(0, 0, width, height));
        }

        Drawing.Imaging.ImageCodecInfo codec = Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
            .Single(info => info.FormatID == Drawing.Imaging.ImageFormat.Jpeg.Guid);
        using var parameters = new Drawing.Imaging.EncoderParameters(1);
        parameters.Param[0] = new Drawing.Imaging.EncoderParameter(Drawing.Imaging.Encoder.Quality, 91L);
        using var output = new MemoryStream();
        resized.Save(output, codec, parameters);
        return new(new Photo(Guid.NewGuid(), "Screenshot", width, height), output.ToArray());
    }

    public static PendingPhoto ImportPhoto(string file)
    {
        using FileStream input = File.OpenRead(file);
        BitmapDecoder decoder = BitmapDecoder.Create(input, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
        BitmapSource bitmap = decoder.Frames[0];
        (int width, int height) = Fit(bitmap.PixelWidth, bitmap.PixelHeight);
        if (width != bitmap.PixelWidth || height != bitmap.PixelHeight)
            bitmap = new TransformedBitmap(bitmap, new System.Windows.Media.ScaleTransform(
                width / (double)bitmap.PixelWidth, height / (double)bitmap.PixelHeight));
        var encoder = new JpegBitmapEncoder { QualityLevel = 91 };
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new MemoryStream();
        encoder.Save(output);
        return new(new Photo(Guid.NewGuid(), Path.GetFileName(file), bitmap.PixelWidth, bitmap.PixelHeight), output.ToArray());
    }

    private static (int Width, int Height) Fit(int width, int height)
    {
        double scale = Math.Min(1d, 1920d / Math.Max(width, height));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    public static BitmapImage Preview(byte[] bytes, int decodeWidth = 0)
    {
        using var source = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = source;
        if (decodeWidth > 0) image.DecodePixelWidth = decodeWidth;
        image.EndInit();
        image.Freeze();
        return image;
    }

    [DllImport("user32.dll")] internal static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(IntPtr window, int id);
    [DllImport("dwmapi.dll")] internal static extern int DwmFlush();
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter, int x, int y,
        int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle, out Rect rectangle);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr handle, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(IntPtr handle, int index, int value);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetDC(IntPtr handle);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr handle, IntPtr dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool BitBlt(IntPtr target, int x, int y, int width,
        int height, IntPtr source, int sourceX, int sourceY, uint operation);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
}
