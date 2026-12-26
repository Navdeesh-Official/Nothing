using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace Nothing;

public partial class MainWindow
{
    private static readonly DependencyProperty ImageLimitProperty = DependencyProperty.Register(
        "ImageLimit", typeof(double), typeof(MainWindow), new PropertyMetadata(440d));
    private Rect? _restoreBounds;

    private void InitializeWindowFrame()
    {
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(ResizeFrame);
        SizeChanged += (_, _) =>
        {
            if (_compact)
            {
                if (!IsVisible) return;
                FitQuickFeed(Desktop.WorkspaceSize(Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle)));
                Desktop.KeepOnScreen(this);
            }
            else Sidebar.Width = ActualWidth < 720 ? 166 : 218;
        };
        StateChanged += (_, _) =>
        {
            // A borderless window maximized by Windows would cover the taskbar.
            if (WindowState != WindowState.Maximized) return;
            WindowState = WindowState.Normal;
            if (_restoreBounds is null) ToggleMaximized();
        };
        FeedScroll.SizeChanged += (_, _) => RefreshImageLimit();
    }

    private void ApplyFrame(bool compact, Size work)
    {
        SetMaximized(null);
        MinWidth = compact ? 0 : Math.Min(580, work.Width - 26);
        MinHeight = compact ? 0 : Math.Min(400, work.Height - 26);
        ShowInTaskbar = !compact;
        ResizeMode = compact ? ResizeMode.NoResize : ResizeMode.CanResize;
        MinimizeButton.Visibility = MaximizeButton.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        QuickFeed.MaxHeight = QuickFeedLimit(work.Height, 0);
        FullFeed.Content = null;
        QuickFeed.Content = null;
        (compact ? QuickFeed : FullFeed).Content = Feed;
        RefreshQuickFeed();
        RefreshImageLimit();
    }

    internal static double QuickFeedLimit(double workHeight, double otherHeight) =>
        Math.Max(60, Math.Min(Math.Clamp(workHeight * 0.56, 160, 480), workHeight - 26 - otherHeight));

    // The composer and its attachments keep their full height; the transcript scrolls in what is left.
    private void FitQuickFeed(Size work)
    {
        QuickFeed.MaxHeight = QuickFeedLimit(work.Height, ActualHeight - QuickFeed.ActualHeight);
        RefreshImageLimit();
    }

    private void RefreshImageLimit() =>
        SetValue(ImageLimitProperty, _compact ? QuickFeed.MaxHeight : FeedScroll.ActualHeight);

    private void RefreshQuickFeed() => QuickFeed.Visibility = QuickNewChat.Visibility =
        _compact && CurrentChat is { Messages.Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;

    private void SetMaximized(Rect? restore)
    {
        _restoreBounds = restore;
        bool maximized = restore is not null;
        Shell.CornerRadius = new CornerRadius(maximized ? 0 : 15);
        Sidebar.CornerRadius = new CornerRadius(0, 0, 0, maximized ? 0 : 14);
        ResizeHandle.Visibility = _compact || maximized ? Visibility.Collapsed : Visibility.Visible;
        MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
        MaximizeButton.ToolTip = maximized ? "Restore" : "Maximize";
        AutomationProperties.SetName(MaximizeButton, maximized ? "Restore" : "Maximize");
    }

    private void ToggleMaximized()
    {
        if (_compact) return;
        if (_restoreBounds is { } bounds)
        {
            (Left, Top, Width, Height) = (bounds.Left, bounds.Top, bounds.Width, bounds.Height);
            SetMaximized(null);
        }
        else
        {
            SetMaximized(new Rect(Left, Top, ActualWidth, ActualHeight));
            Desktop.FillWorkArea(this);
        }
    }

    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeClick(object sender, RoutedEventArgs e) => ToggleMaximized();

    private string OpenHint => _hotkeys.OpenGesture is { } keys ? $"Press {keys} or use the tray icon" : "Use the tray icon";

    private void CloseToTray()
    {
        HideNothing();
        if (_quitting || _state.TrayHintShown || _generation is not null) return;
        _state = _state with { TrayHintShown = true };
        _store.Save(_state);
        Notify($"Nothing is still running. {OpenHint} to open it.", 5200);
    }

    // The window has no system frame, so the edges are reported to Windows here.
    private IntPtr ResizeFrame(IntPtr window, int message, IntPtr wide, IntPtr point, ref bool handled)
    {
        const int hitTest = 0x0084, sizeMoveEnded = 0x0232;
        if (message == sizeMoveEnded && !_compact && _restoreBounds is null)
            (_chatWidth, _chatHeight) = (ActualWidth, ActualHeight);
        if (message != hitTest || _compact || _restoreBounds is not null) return IntPtr.Zero;
        int edge = Desktop.ResizeEdge(window, unchecked((short)(long)point), unchecked((short)((long)point >> 16)));
        if (edge == 0) return IntPtr.Zero;
        handled = true;
        return edge;
    }
}
