using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Point = System.Windows.Point;
using Brushes = System.Windows.Media.Brushes;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Cursors = System.Windows.Input.Cursors;

namespace Nothing.ComputerUse;

/// <summary>
/// Tight-bounded, zero-shader, per-label floating window hosting Skydive-style animated
/// labels, permanent sticky notes, checklists, single/dual scoreboards, timers, clocks,
/// and confirmation badges. Uses native WPF RenderTransform/Opacity storyboards,
/// dedicated non-overlapping X close chip, smooth drag-to-move, right-click context menu,
/// and strict WDA_EXCLUDEFROMCAPTURE isolation.
/// </summary>
internal sealed class FloatingLabelWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private static readonly FontFamily UiFont = new("Segoe UI");
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");
    private static readonly SolidColorBrush WhiteInk = Freeze(Color.FromRgb(0xF5, 0xF5, 0xF7));
    private static readonly SolidColorBrush DarkInk = Freeze(Color.FromRgb(0x11, 0x11, 0x14));
    private static readonly SolidColorBrush MutedLight = Freeze(Color.FromArgb(0xB8, 0xD2, 0xD2, 0xDC));
    private static readonly SolidColorBrush MutedDark = Freeze(Color.FromArgb(0xB8, 0x44, 0x44, 0x52));
    private static readonly SolidColorBrush GreenAccent = Freeze(Color.FromRgb(0x34, 0xC7, 0x59));
    private static readonly SolidColorBrush AmberAccent = Freeze(Color.FromRgb(0xFF, 0xC8, 0x57));
    private static readonly SolidColorBrush RedAccent = Freeze(Color.FromRgb(0xFF, 0x5A, 0x5F));
    private static readonly SolidColorBrush SoftDepthOuter = Freeze(Color.FromArgb(0x2A, 0x00, 0x00, 0x00));
    private static readonly SolidColorBrush SoftDepthInner = Freeze(Color.FromArgb(0x46, 0x00, 0x00, 0x00));
    private static readonly SolidColorBrush ChipSurface = Freeze(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush ChipSurfaceDark = Freeze(Color.FromArgb(0x18, 0x00, 0x00, 0x00));

    private readonly Grid _root;
    private readonly Border _depthOuter;
    private readonly Border _depthInner;
    private readonly Border _chrome;
    private readonly Border _flashRim;
    private readonly ContentPresenter _body;
    private readonly Button _inlineCloseBtn;
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly TranslateTransform _shift = new(0, 0);
    private readonly DispatcherTimer _tickTimer;

    private nint _hwnd;
    private string _labelId = "";
    private LiveLabelState? _state;
    private bool _isInteractive;
    private bool _isExiting;
    private volatile bool _isHovered;
    private int _targetPhysX, _targetPhysY;
    private bool _hasPos;
    private bool _dragging;
    private POINT _dragStartCursor;
    private int _dragStartWinX, _dragStartWinY;
    private TextBlock? _liveClockText;
    private Border? _timerProgressBar;
    private EventHandler? _moveAnimHandler;
    private int _prevScoreA = int.MinValue;
    private int _prevScoreB = int.MinValue;

    /// <summary>Synced with ComputerUseSettings.HideCapsuleFromCapture so floating widgets/timers/checklists honor user recording preference.</summary>
    internal static volatile bool ExcludeFromCapture = true;

    public string LabelId => _labelId;
    public bool IsExiting => _isExiting;
    public bool IsHovered => _isHovered;

    public event Action<string>? DismissRequested;
    public event Action<string, int, int>? PositionDragged;
    public event Action<string, int>? ChecklistItemClicked;
    public event Action<string, string, int>? ScoreDeltaClicked; // (id, "a"|"b", +1|-1)
    public event Action<string>? ScoreResetClicked;
    public event Action<string>? ScoreNextClicked;
    public event Action<string>? ScorePauseToggleClicked;
    public event Action<string, bool>? PinToggled;
    public event Action<string>? SetDefaultPositionRequested;
    public event Action? ResetDefaultPositionRequested;
    public event Action<string>? TimerToggleClicked;
    public event Action<string, int>? TimerAddSecondsClicked;

    public FloatingLabelWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        UseLayoutRounding = true;

        _body = new ContentPresenter();
        _inlineCloseBtn = BuildCloseChip(lightBg: false, subtleVisible: false);
        _inlineCloseBtn.Margin = new Thickness(8, 0, 0, 0);
        _inlineCloseBtn.VerticalAlignment = VerticalAlignment.Center;

        _chrome = new Border
        {
            CornerRadius = new CornerRadius(13),
            Padding = new Thickness(12, 8, 12, 8),
            BorderThickness = new Thickness(1),
            Child = _body,
        };

        // Layered zero-shader depth halo so cards pop cleanly off both dark and bright apps.
        _depthInner = new Border
        {
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1.5),
            BorderBrush = SoftDepthInner,
            Margin = new Thickness(-1.5),
            IsHitTestVisible = false,
        };
        _depthOuter = new Border
        {
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(2.0),
            BorderBrush = SoftDepthOuter,
            Margin = new Thickness(-3.5),
            IsHitTestVisible = false,
        };

        _flashRim = new Border
        {
            CornerRadius = new CornerRadius(15),
            BorderThickness = new Thickness(1.5),
            BorderBrush = Freeze(Color.FromArgb(0xD8, 0xF5, 0xF5, 0xF7)),
            IsHitTestVisible = false,
            Opacity = 0,
            Margin = new Thickness(-2),
        };

        var inner = new Grid();
        inner.Children.Add(_depthOuter);
        inner.Children.Add(_depthInner);
        inner.Children.Add(_chrome);
        inner.Children.Add(_flashRim);

        var tg = new TransformGroup();
        tg.Children.Add(_scale);
        tg.Children.Add(_shift);

        _root = new Grid
        {
            Margin = new Thickness(10), // Breathing room for enter/exit spring & layered depth rim
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = tg,
            Opacity = 0,
        };
        _root.Children.Add(inner);

        _root.MouseEnter += (_, _) =>
        {
            _isHovered = true;
            if (_state is { Pinned: true } or { Kind: "scoreboard" or "checklist" or "timer" or "clock" })
                _inlineCloseBtn.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(110)));
        };
        _root.MouseLeave += (_, _) =>
        {
            _isHovered = false;
            if (!_dragging && _state is { Kind: not ("scoreboard" or "checklist" or "timer" or "clock") })
                _inlineCloseBtn.BeginAnimation(OpacityProperty, new DoubleAnimation(_state?.Pinned == true ? 0.55 : 0.0, TimeSpan.FromMilliseconds(160)));
        };
        _root.MouseLeftButtonDown += OnRootMouseDown;
        _root.MouseMove += OnRootMouseMove;
        _root.MouseLeftButtonUp += OnRootMouseUp;
        _root.MouseRightButtonUp += OnRootRightClick;

        Content = _root;

        _tickTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        _tickTimer.Tick += (_, _) => RefreshLiveTicker();

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            ApplyExtendedStyles(clickThrough: !_isInteractive);
            ScreenCaptureEngine.SetCaptureExcluded(_hwnd, ExcludeFromCapture);
            if (_hasPos)
                SetWindowPos(_hwnd, new nint(-1), _targetPhysX, _targetPhysY, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
        };
    }

    internal void ApplyCapturePreference(bool exclude)
    {
        if (_hwnd != 0)
            ScreenCaptureEngine.SetCaptureExcluded(_hwnd, exclude);
    }

    public void BindAndShow(LiveLabelState state, bool animateEnter, bool flashUpdate)
    {
        bool firstBind = _state is null || !string.Equals(_labelId, state.Id, StringComparison.OrdinalIgnoreCase);
        bool scoreBumpedA = !firstBind && state.Kind == "scoreboard" && _prevScoreA != int.MinValue && state.ScoreA != _prevScoreA;
        bool scoreBumpedB = !firstBind && state.Kind == "scoreboard" && _prevScoreB != int.MinValue && state.ScoreB != _prevScoreB;
        _prevScoreA = state.ScoreA;
        _prevScoreB = state.ScoreB;
        _state = state;
        _labelId = state.Id;
        _isExiting = false;

        // Interactive whenever permanent/pinned or widget with manual controls/close button!
        bool interactive = state.Pinned || state.Kind is "checklist" or "scoreboard" or "timer" or "clock" or "confirm";
        if (interactive != _isInteractive)
        {
            _isInteractive = interactive;
            ApplyExtendedStyles(clickThrough: !interactive);
        }

        _root.Cursor = interactive ? Cursors.SizeAll : Cursors.Arrow;
        BuildVisual(state, scoreBumpedA, scoreBumpedB);

        if (state.Kind is "timer" or "clock")
            _tickTimer.Start();
        else
            _tickTimer.Stop();

        // Measure and position BEFORE Show() so there is NEVER a 1-frame flash at (0,0) top-left!
        if (!IsVisible)
        {
            _root.Opacity = 0;
            Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            int pad = (int)Math.Round(10 * dpi);
            _targetPhysX = state.Bounds.X - pad;
            _targetPhysY = state.Bounds.Y - pad;
            _hasPos = true;
            Left = _targetPhysX / dpi;
            Top = _targetPhysY / dpi;
            Show();
            UpdateLayout();
        }
        else
        {
            UpdateLayout();
        }

        PositionAnimated(state.Bounds.X, state.Bounds.Y, smooth: !firstBind && !animateEnter && _hasPos);

        double targetOpacity = Math.Clamp(state.Opacity, 0.2, 1.0);
        if (animateEnter || firstBind)
            PlayEnterAnimation(targetOpacity);
        else
            _root.BeginAnimation(OpacityProperty, new DoubleAnimation(targetOpacity, TimeSpan.FromMilliseconds(120)));

        if (flashUpdate || scoreBumpedA || scoreBumpedB || state.ScaleFlashStartTicks > 0)
            PlayUpdateFlash();
    }

    public void AnimateExitAndHide(Action? onHidden = null)
    {
        if (_isExiting) return;
        _isExiting = true;
        _tickTimer.Stop();
        CancelMoveAnimation();

        var fade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        var sc = new DoubleAnimation(0.94, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        var tr = new DoubleAnimation(-6.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        fade.Completed += (_, _) =>
        {
            if (!_isExiting) return;
            _hasPos = false;
            Hide();
            _state = null;
            _labelId = "";
            _prevScoreA = int.MinValue;
            _prevScoreB = int.MinValue;
            onHidden?.Invoke();
        };
        _root.BeginAnimation(OpacityProperty, fade);
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, sc);
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, sc);
        _shift.BeginAnimation(TranslateTransform.YProperty, tr);
    }

    public void ResetForPool()
    {
        _tickTimer.Stop();
        CancelMoveAnimation();
        _isExiting = false;
        _hasPos = false;
        _state = null;
        _labelId = "";
        _liveClockText = null;
        _timerProgressBar = null;
        _prevScoreA = int.MinValue;
        _prevScoreB = int.MinValue;
        _root.BeginAnimation(OpacityProperty, null);
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _shift.BeginAnimation(TranslateTransform.YProperty, null);
        Hide();
    }

    private void BuildVisual(LiveLabelState state, bool scoreBumpedA, bool scoreBumpedB)
    {
        _liveClockText = null;
        _timerProgressBar = null;
        bool darkBg = state.ResolvedDarkBackdrop;
        Color? customFg = LabelLayoutEngine.TryParseColor(state.ColorHex);
        Color? customBg = LabelLayoutEngine.TryParseColor(state.BackgroundHex);
        bool transparentBg = string.Equals(state.BackdropMode, "none", StringComparison.OrdinalIgnoreCase)
            || (state.Style == LabelStyle.Plain && customBg is null);

        Color resolvedBg = customBg ?? (darkBg ? Color.FromArgb(0xF0, 0x0E, 0x0E, 0x13) : Color.FromArgb(0xF2, 0xF7, 0xF7, 0xFA));
        bool bgIsDark = customBg.HasValue ? (0.299 * resolvedBg.R + 0.587 * resolvedBg.G + 0.114 * resolvedBg.B) < 145 : darkBg;
        Color defaultInk = bgIsDark ? Color.FromRgb(0xF5, 0xF5, 0xF7) : Color.FromRgb(0x11, 0x11, 0x14);
        Brush ink = Freeze(customFg ?? defaultInk);
        Brush muted = bgIsDark ? MutedLight : MutedDark;

        _depthOuter.Visibility = transparentBg ? Visibility.Collapsed : Visibility.Visible;
        _depthInner.Visibility = transparentBg ? Visibility.Collapsed : Visibility.Visible;

        double clampedScale = Math.Clamp(state.Scale, 0.5, 6.0);
        double fontDip = state.FontPt.HasValue
            ? Math.Clamp(state.FontPt.Value, 9.0, 96.0)
            : state.Style switch
            {
                LabelStyle.ConfirmBadge => 11.0,
                LabelStyle.Badge => 10.5 * clampedScale,
                LabelStyle.Banner => 14.5 * clampedScale,
                LabelStyle.Plain => 12.8 * clampedScale,
                LabelStyle.Pill => 11.8 * clampedScale,
                _ => 11.5 * clampedScale,
            };

        if (transparentBg)
        {
            _chrome.Background = Brushes.Transparent;
            _chrome.BorderBrush = Brushes.Transparent;
            _chrome.BorderThickness = new Thickness(0);
            _chrome.Padding = new Thickness(4, 2, 4, 2);
        }
        else if (state.Style == LabelStyle.ConfirmBadge)
        {
            _chrome.Background = Freeze(Color.FromArgb(0xF5, 0x10, 0x16, 0x12));
            _chrome.BorderBrush = GreenAccent;
            _chrome.BorderThickness = new Thickness(1.2);
            _chrome.CornerRadius = new CornerRadius(12);
            _chrome.Padding = new Thickness(12, 7, 12, 7);
        }
        else
        {
            _chrome.Background = Freeze(resolvedBg);
            Color rim = customFg ?? (bgIsDark ? Color.FromArgb(0x4C, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x32, 0x00, 0x00, 0x00));
            _chrome.BorderBrush = Freeze(customFg.HasValue ? Color.FromArgb(0xC8, rim.R, rim.G, rim.B) : rim);
            _chrome.BorderThickness = new Thickness(1);
            CornerRadius cr = state.Style is LabelStyle.Pill or LabelStyle.Badge ? new CornerRadius(20) : new CornerRadius(14);
            _chrome.CornerRadius = cr;
            _depthInner.CornerRadius = new CornerRadius(cr.TopLeft + 1.5);
            _depthOuter.CornerRadius = new CornerRadius(cr.TopLeft + 3.5);
            _flashRim.CornerRadius = new CornerRadius(cr.TopLeft + 2);
            _chrome.Padding = state.Style switch
            {
                LabelStyle.Badge => new Thickness(8, 3, 8, 3),
                LabelStyle.Banner => new Thickness(16, 8, 16, 8),
                LabelStyle.Pill => new Thickness(11, 5, 11, 5),
                _ => new Thickness(11, 7, 11, 7),
            };
        }

        _body.Content = state.Kind switch
        {
            "checklist" => BuildChecklistContent(state, ink, muted, clampedScale, bgIsDark),
            "scoreboard" => BuildScoreboardContent(state, ink, muted, clampedScale, bgIsDark, scoreBumpedA, scoreBumpedB),
            "timer" => BuildTimerContent(state, ink, muted, clampedScale, bgIsDark),
            "clock" => BuildClockContent(state, ink, muted, clampedScale, bgIsDark),
            _ => BuildTextContent(state, ink, muted, fontDip, transparentBg, bgIsDark),
        };
    }

    private UIElement BuildTextContent(LiveLabelState state, Brush ink, Brush muted, double fontDip, bool transparentBg, bool bgIsDark)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        // Subtle pin dot on permanent text labels so user immediately sees it stays on screen
        if (state.Pinned && state.Kind == "label")
        {
            row.Children.Add(new Ellipse
            {
                Width = 6,
                Height = 6,
                Fill = GreenAccent,
                Margin = new Thickness(0, 1, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Pinned permanent label — right-click for options or click × to remove",
            });
        }

        var txt = new TextBlock
        {
            Text = state.Text,
            FontFamily = UiFont,
            FontSize = fontDip,
            FontWeight = state.Bold ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = ink,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = Math.Min(720, Math.Max(180, (state.IsDetailed ? 420 : 252) * Math.Clamp(state.Scale, 0.7, 3.0))),
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (transparentBg)
        {
            var halo = new Grid();
            var under = new TextBlock
            {
                Text = state.Text,
                FontFamily = UiFont,
                FontSize = fontDip,
                FontWeight = txt.FontWeight,
                Foreground = Freeze(bgIsDark ? Color.FromArgb(0xB8, 0x00, 0x00, 0x00) : Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = txt.MaxWidth,
                Margin = new Thickness(1.0, 1.2, 0, 0),
                IsHitTestVisible = false,
            };
            halo.Children.Add(under);
            halo.Children.Add(txt);
            row.Children.Add(halo);
        }
        else
        {
            row.Children.Add(txt);
        }

        if (state.IsStreaming || state.WaitForReply)
        {
            var dot = new Ellipse
            {
                Width = Math.Max(6, fontDip * 0.42),
                Height = Math.Max(6, fontDip * 0.42),
                Fill = state.WaitForReply ? AmberAccent : ink,
                Margin = new Thickness(8, 1, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            dot.BeginAnimation(OpacityProperty, new DoubleAnimation(0.28, 1.0, TimeSpan.FromMilliseconds(520))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
            });
            row.Children.Add(dot);
        }

        // Dedicated non-overlapping close chip for pinned permanent labels!
        if (state.Pinned && state.Kind == "label")
        {
            StyleCloseChip(_inlineCloseBtn, !bgIsDark, subtleVisible: true);
            row.Children.Add(_inlineCloseBtn);
        }

        return row;
    }

    private UIElement BuildChecklistContent(LiveLabelState state, Brush ink, Brush muted, double scale, bool bgIsDark)
    {
        var stack = new StackPanel { MinWidth = 205 * Math.Min(1.6, scale), MaxWidth = 360 * Math.Min(2.0, scale) };
        var checkedSet = new HashSet<int>(state.CheckedIndices ?? []);
        string[] items = state.Items ?? [];

        // Dedicated header row: title + progress badge + close button (zero overlap!)
        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 8) };
        var closeBtn = BuildCloseChip(lightBg: !bgIsDark, subtleVisible: true);
        DockPanel.SetDock(closeBtn, Dock.Right);
        header.Children.Add(closeBtn);

        var countBadge = new Border
        {
            Background = bgIsDark ? ChipSurface : ChipSurfaceDark,
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(6, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = $"{checkedSet.Count}/{items.Length}",
                FontFamily = MonoFont,
                FontSize = 9.5 * Math.Min(1.3, scale),
                Foreground = checkedSet.Count == items.Length && items.Length > 0 ? GreenAccent : muted,
            },
        };
        DockPanel.SetDock(countBadge, Dock.Right);
        header.Children.Add(countBadge);

        header.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(state.Text) ? "Checklist" : state.Text,
            FontFamily = UiFont,
            FontSize = 12.6 * scale,
            FontWeight = FontWeights.SemiBold,
            Foreground = ink,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        stack.Children.Add(header);

        for (int i = 0; i < items.Length; i++)
        {
            int idx = i;
            bool done = checkedSet.Contains(idx);
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 3, 0, 3),
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent,
            };
            var circle = new Border
            {
                Width = 15 * Math.Min(1.4, scale),
                Height = 15 * Math.Min(1.4, scale),
                CornerRadius = new CornerRadius(7.5 * Math.Min(1.4, scale)),
                Background = done ? GreenAccent : Brushes.Transparent,
                BorderBrush = done ? GreenAccent : muted,
                BorderThickness = new Thickness(1.3),
                Margin = new Thickness(0, 1, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = done ? new TextBlock
                {
                    Text = "✓",
                    FontSize = 9.5 * Math.Min(1.3, scale),
                    FontWeight = FontWeights.Bold,
                    Foreground = DarkInk,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, -1, 0, 0),
                } : null,
            };
            var lbl = new TextBlock
            {
                Text = items[idx],
                FontFamily = UiFont,
                FontSize = 11.8 * scale,
                Foreground = done ? muted : ink,
                TextDecorations = done ? TextDecorations.Strikethrough : null,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            row.Children.Add(circle);
            row.Children.Add(lbl);
            row.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                ChecklistItemClicked?.Invoke(state.Id, idx);
            };
            stack.Children.Add(row);
        }
        return stack;
    }

    private UIElement BuildScoreboardContent(LiveLabelState state, Brush ink, Brush muted, double scale, bool bgIsDark, bool bumpA, bool bumpB)
    {
        var stack = new StackPanel { MinWidth = state.IsSingleCounter ? 185 * Math.Min(1.6, scale) : 238 * Math.Min(1.6, scale) };

        // Crisp non-overlapping header row: Title · Round pill · Reset · Close
        var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 8) };
        var closeBtn = BuildCloseChip(lightBg: !bgIsDark, subtleVisible: true);
        closeBtn.ToolTip = "Remove scorecard";
        DockPanel.SetDock(closeBtn, Dock.Right);
        header.Children.Add(closeBtn);

        var resetBtn = BuildMiniIconBtn("↻", "Reset score to 0", !bgIsDark, () => ScoreResetClicked?.Invoke(state.Id));
        resetBtn.Margin = new Thickness(0, 0, 4, 0);
        DockPanel.SetDock(resetBtn, Dock.Right);
        header.Children.Add(resetBtn);

        if (state.Round > 0 && !state.IsSingleCounter)
        {
            var rPill = new Border
            {
                Background = bgIsDark ? ChipSurface : ChipSurfaceDark,
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(6, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = $"R{state.Round}",
                    FontFamily = MonoFont,
                    FontSize = 9.2 * Math.Min(1.3, scale),
                    FontWeight = FontWeights.SemiBold,
                    Foreground = muted,
                },
            };
            DockPanel.SetDock(rPill, Dock.Right);
            header.Children.Add(rPill);
        }

        header.Children.Add(new TextBlock
        {
            Text = (string.IsNullOrWhiteSpace(state.Text) ? "SCOREBOARD" : state.Text).ToUpperInvariant(),
            FontFamily = UiFont,
            FontSize = 9.8 * Math.Min(1.4, scale),
            FontWeight = FontWeights.SemiBold,
            Foreground = muted,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        stack.Children.Add(header);

        if (state.IsSingleCounter)
        {
            stack.Children.Add(BuildScoreCol(state.Id, "a", state.ScoreAName ?? "Count", state.ScoreA, ink, muted, scale, bgIsDark, bumpA));
        }
        else
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var left = BuildScoreCol(state.Id, "a", state.ScoreAName ?? "You", state.ScoreA, ink, muted, scale, bgIsDark, bumpA);
            var sep = new TextBlock
            {
                Text = "–",
                FontFamily = MonoFont,
                FontSize = 20 * scale,
                Foreground = muted,
                Margin = new Thickness(10, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var right = BuildScoreCol(state.Id, "b", state.ScoreBName ?? "Nothing", state.ScoreB, ink, muted, scale, bgIsDark, bumpB);
            Grid.SetColumn(left, 0);
            Grid.SetColumn(sep, 1);
            Grid.SetColumn(right, 2);
            grid.Children.Add(left);
            grid.Children.Add(sep);
            grid.Children.Add(right);
            stack.Children.Add(grid);
        }

        if (!string.IsNullOrWhiteSpace(state.StatusText))
        {
            var statusBorder = new Border
            {
                Background = bgIsDark ? Freeze(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF)) : ChipSurfaceDark,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(0, 8, 0, 0),
                Child = new TextBlock
                {
                    Text = state.StatusText,
                    FontFamily = UiFont,
                    FontSize = 10.6 * Math.Min(1.3, scale),
                    FontWeight = FontWeights.Medium,
                    Foreground = state.StatusText.Contains("win", StringComparison.OrdinalIgnoreCase) ? GreenAccent : ink,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 240 * Math.Min(1.6, scale),
                },
            };
            stack.Children.Add(statusBorder);
        }

        if (state.AllowRoundControls)
        {
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 0),
            };
            actions.Children.Add(BuildTextChip(state.IsPaused ? "▶ Resume" : "⏸ Pause", !bgIsDark, () => ScorePauseToggleClicked?.Invoke(state.Id)));
            var nextChip = BuildTextChip("Next round", !bgIsDark, () => ScoreNextClicked?.Invoke(state.Id));
            nextChip.Margin = new Thickness(6, 0, 0, 0);
            actions.Children.Add(nextChip);
            stack.Children.Add(actions);
        }
        return stack;
    }

    private StackPanel BuildScoreCol(string id, string who, string name, int score, Brush ink, Brush muted, double scale, bool bgIsDark, bool bump)
    {
        var col = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        col.Children.Add(new TextBlock
        {
            Text = name,
            FontFamily = UiFont,
            FontSize = 10.8 * Math.Min(1.4, scale),
            FontWeight = FontWeights.Medium,
            Foreground = muted,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 2),
        });

        var scoreRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        var minus = BuildMiniIconBtn("−", $"Subtract 1 from {name}", !bgIsDark, () => ScoreDeltaClicked?.Invoke(id, who, -1));
        minus.VerticalAlignment = VerticalAlignment.Center;
        minus.Margin = new Thickness(0, 0, 5, 0);

        var numScale = new ScaleTransform(1.0, 1.0);
        var scoreTxt = new TextBlock
        {
            Text = score.ToString(),
            FontFamily = MonoFont,
            FontSize = 24 * Math.Min(1.8, scale),
            FontWeight = FontWeights.Bold,
            Foreground = bump ? GreenAccent : ink,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 28 * Math.Min(1.6, scale),
            TextAlignment = TextAlignment.Center,
            Cursor = Cursors.Hand,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = numScale,
            ToolTip = "Click for +1 · Right-click for −1",
        };
        scoreTxt.MouseLeftButtonDown += (_, e) => { e.Handled = true; ScoreDeltaClicked?.Invoke(id, who, +1); };
        scoreTxt.MouseRightButtonDown += (_, e) => { e.Handled = true; ScoreDeltaClicked?.Invoke(id, who, -1); };
        if (bump)
        {
            var pop = new DoubleAnimation(1.32, 1.0, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 },
            };
            numScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            numScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        }

        var plus = BuildMiniIconBtn("+", $"Add 1 to {name}", !bgIsDark, () => ScoreDeltaClicked?.Invoke(id, who, +1));
        plus.VerticalAlignment = VerticalAlignment.Center;
        plus.Margin = new Thickness(5, 0, 0, 0);

        scoreRow.Children.Add(minus);
        scoreRow.Children.Add(scoreTxt);
        scoreRow.Children.Add(plus);
        col.Children.Add(scoreRow);
        return col;
    }

    private UIElement BuildTimerContent(LiveLabelState state, Brush ink, Brush muted, double scale, bool bgIsDark)
    {
        var outer = new StackPanel { MinWidth = 192 * Math.Min(1.5, scale) };
        var row = new DockPanel { LastChildFill = false };

        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(state.Text) ? "Timer" : state.Text,
            FontFamily = UiFont,
            FontSize = 11.2 * Math.Min(1.4, scale),
            Foreground = muted,
            Margin = new Thickness(0, 0, 9, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        _liveClockText = new TextBlock
        {
            Text = FormatTimer(state),
            FontFamily = MonoFont,
            FontSize = 18.5 * Math.Min(1.6, scale),
            FontWeight = FontWeights.Bold,
            Foreground = IsTimerDone(state) ? RedAccent : ink,
            VerticalAlignment = VerticalAlignment.Center,
        };
        left.Children.Add(_liveClockText);
        row.Children.Add(left);

        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        controls.Children.Add(BuildMiniIconBtn(state.TimerRunning ? "⏸" : "▶", state.TimerRunning ? "Pause timer" : "Resume timer", !bgIsDark, () => TimerToggleClicked?.Invoke(state.Id)));
        var addBtn = BuildMiniIconBtn("+30", "Add 30 seconds", !bgIsDark, () => TimerAddSecondsClicked?.Invoke(state.Id, 30));
        addBtn.Width = 28;
        addBtn.FontSize = 9.0;
        addBtn.Margin = new Thickness(3, 0, 4, 0);
        controls.Children.Add(addBtn);
        controls.Children.Add(BuildCloseChip(lightBg: !bgIsDark, subtleVisible: true));
        DockPanel.SetDock(controls, Dock.Right);
        row.Children.Add(controls);

        outer.Children.Add(row);

        _timerProgressBar = new Border
        {
            Height = 2.5,
            CornerRadius = new CornerRadius(1.25),
            Background = IsTimerDone(state) ? RedAccent : GreenAccent,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 6, 0, 0),
            Width = 180 * Math.Min(1.5, scale),
        };
        outer.Children.Add(_timerProgressBar);
        return outer;
    }

    private UIElement BuildClockContent(LiveLabelState state, Brush ink, Brush muted, double scale, bool bgIsDark)
    {
        var row = new DockPanel { LastChildFill = true };
        var closeBtn = BuildCloseChip(lightBg: !bgIsDark, subtleVisible: true);
        closeBtn.Margin = new Thickness(10, 0, 0, 0);
        DockPanel.SetDock(closeBtn, Dock.Right);
        row.Children.Add(closeBtn);

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _liveClockText = new TextBlock
        {
            Text = DateTime.Now.ToString("h:mm:ss tt"),
            FontFamily = MonoFont,
            FontSize = 18.5 * Math.Min(1.6, scale),
            FontWeight = FontWeights.Bold,
            Foreground = ink,
        };
        stack.Children.Add(_liveClockText);
        if (!string.IsNullOrWhiteSpace(state.Text))
        {
            stack.Children.Add(new TextBlock
            {
                Text = state.Text,
                FontFamily = UiFont,
                FontSize = 10.2 * Math.Min(1.4, scale),
                Foreground = muted,
            });
        }
        row.Children.Add(stack);
        return row;
    }

    private void RefreshLiveTicker()
    {
        if (_state is null || _liveClockText is null) return;
        if (_state.Kind == "clock")
            _liveClockText.Text = DateTime.Now.ToString("h:mm:ss tt");
        else if (_state.Kind == "timer")
        {
            _liveClockText.Text = FormatTimer(_state);
            bool done = IsTimerDone(_state);
            _liveClockText.Foreground = done ? RedAccent : WhiteInk;
            if (_timerProgressBar is not null)
                _timerProgressBar.Background = done ? RedAccent : GreenAccent;
        }
    }

    private static bool IsTimerDone(LiveLabelState s) =>
        s.TimerRunning && s.TimerEndUtc is { } end && DateTimeOffset.UtcNow >= end;

    private static string FormatTimer(LiveLabelState s)
    {
        int rem = s.TimerRunning && s.TimerEndUtc is { } end
            ? Math.Max(0, (int)Math.Ceiling((end - DateTimeOffset.UtcNow).TotalSeconds))
            : Math.Max(0, s.TimerRemainingSec);
        int m = rem / 60;
        int sec = rem % 60;
        return rem >= 3600 ? $"{rem / 3600}:{(rem % 3600) / 60:00}:{sec:00}" : $"{m:00}:{sec:00}";
    }

    private Button BuildCloseChip(bool lightBg, bool subtleVisible)
    {
        var btn = new Button
        {
            Content = "×",
            Width = 18,
            Height = 18,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(0, -1, 0, 0),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = "Remove",
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        StyleCloseChip(btn, lightBg, subtleVisible);
        var tmpl = new ControlTemplate(typeof(Button));
        var disc = new FrameworkElementFactory(typeof(Border));
        disc.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
        disc.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        disc.AppendChild(cp);
        tmpl.VisualTree = disc;
        btn.Template = tmpl;
        btn.Click += (_, e) => { e.Handled = true; DismissRequested?.Invoke(_labelId); };
        btn.MouseEnter += (_, _) => { btn.Background = RedAccent; btn.Foreground = WhiteInk; btn.Opacity = 1.0; };
        btn.MouseLeave += (_, _) => StyleCloseChip(btn, lightBg, subtleVisible);
        return btn;
    }

    private static void StyleCloseChip(Button btn, bool lightBg, bool subtleVisible)
    {
        btn.Foreground = lightBg ? DarkInk : WhiteInk;
        btn.Background = lightBg ? ChipSurfaceDark : ChipSurface;
        btn.Opacity = subtleVisible ? 0.72 : 0.0;
        btn.Visibility = subtleVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Button BuildMiniIconBtn(string content, string tooltip, bool lightBg, Action onClick)
    {
        var btn = new Button
        {
            Content = content,
            Width = 20,
            Height = 20,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(0, -1, 0, 0),
            Foreground = lightBg ? DarkInk : WhiteInk,
            Background = lightBg ? ChipSurfaceDark : ChipSurface,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
        };
        var tmpl = new ControlTemplate(typeof(Button));
        var disc = new FrameworkElementFactory(typeof(Border));
        disc.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
        disc.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        disc.AppendChild(cp);
        tmpl.VisualTree = disc;
        btn.Template = tmpl;
        btn.MouseEnter += (_, _) => btn.Background = lightBg ? Freeze(Color.FromArgb(0x2E, 0x00, 0x00, 0x00)) : Freeze(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
        btn.MouseLeave += (_, _) => btn.Background = lightBg ? ChipSurfaceDark : ChipSurface;
        btn.Click += (_, e) => { e.Handled = true; onClick(); };
        return btn;
    }

    private static Button BuildTextChip(string label, bool lightBg, Action onClick)
    {
        var btn = new Button
        {
            Content = label,
            Height = 22,
            Padding = new Thickness(9, 0, 9, 0),
            FontFamily = UiFont,
            FontSize = 10.2,
            FontWeight = FontWeights.SemiBold,
            Foreground = lightBg ? DarkInk : WhiteInk,
            Background = lightBg ? ChipSurfaceDark : ChipSurface,
            BorderBrush = lightBg ? Freeze(Color.FromArgb(0x26, 0x00, 0x00, 0x00)) : Freeze(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
        };
        var tmpl = new ControlTemplate(typeof(Button));
        var pill = new FrameworkElementFactory(typeof(Border));
        pill.SetValue(Border.CornerRadiusProperty, new CornerRadius(11));
        pill.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
        pill.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Button.BorderBrushProperty));
        pill.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Button.BorderThicknessProperty));
        pill.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        pill.AppendChild(cp);
        tmpl.VisualTree = pill;
        btn.Template = tmpl;
        btn.MouseEnter += (_, _) => btn.Background = lightBg ? Freeze(Color.FromArgb(0x28, 0x00, 0x00, 0x00)) : Freeze(Color.FromArgb(0x3E, 0xFF, 0xFF, 0xFF));
        btn.MouseLeave += (_, _) => btn.Background = lightBg ? ChipSurfaceDark : ChipSurface;
        btn.Click += (_, e) => { e.Handled = true; onClick(); };
        return btn;
    }

    private void PositionAnimated(int physX, int physY, bool smooth)
    {
        if (_hwnd == 0) _hwnd = new WindowInteropHelper(this).Handle;
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int pad = (int)Math.Round(10 * dpi);
        int wx = physX - pad;
        int wy = physY - pad;
        CancelMoveAnimation();
        if (_hasPos && smooth && (Math.Abs(wx - _targetPhysX) > 2 || Math.Abs(wy - _targetPhysY) > 2))
        {
            int sx = _targetPhysX;
            int sy = _targetPhysY;
            _targetPhysX = wx;
            _targetPhysY = wy;
            var sw = Stopwatch.StartNew();
            const double durMs = 200.0;
            _moveAnimHandler = (_, _) =>
            {
                double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / durMs, 0, 1);
                double ease = 1.0 - Math.Pow(1.0 - t, 3);
                int cx = (int)Math.Round(sx + (wx - sx) * ease);
                int cy = (int)Math.Round(sy + (wy - sy) * ease);
                if (_hwnd != 0)
                    SetWindowPos(_hwnd, new nint(-1), cx, cy, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
                if (t >= 1.0) CancelMoveAnimation();
            };
            CompositionTarget.Rendering += _moveAnimHandler;
            return;
        }
        _targetPhysX = wx;
        _targetPhysY = wy;
        _hasPos = true;
        if (_hwnd != 0)
            SetWindowPos(_hwnd, new nint(-1), wx, wy, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    private void CancelMoveAnimation()
    {
        if (_moveAnimHandler is not null)
        {
            CompositionTarget.Rendering -= _moveAnimHandler;
            _moveAnimHandler = null;
        }
    }

    private void PlayEnterAnimation(double targetOpacity)
    {
        _root.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, targetOpacity, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        var sc = new DoubleAnimation(0.91, 1.0, TimeSpan.FromMilliseconds(210))
        {
            EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.20 },
        };
        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, sc);
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, sc);
        _shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8.0, 0.0, TimeSpan.FromMilliseconds(190))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
    }

    private void PlayUpdateFlash()
    {
        var flash = new DoubleAnimation(0.85, 0.0, TimeSpan.FromMilliseconds(420))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        _flashRim.BeginAnimation(OpacityProperty, flash);
    }

    private void OnRootMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isInteractive || e.ChangedButton != MouseButton.Left) return;
        _dragging = true;
        CancelMoveAnimation();
        GetCursorPos(out _dragStartCursor);
        _dragStartWinX = _targetPhysX;
        _dragStartWinY = _targetPhysY;
        _root.CaptureMouse();
    }

    private void OnRootMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_dragging || _hwnd == 0) return;
        GetCursorPos(out POINT cur);
        int nx = _dragStartWinX + (cur.X - _dragStartCursor.X);
        int ny = _dragStartWinY + (cur.Y - _dragStartCursor.Y);
        _targetPhysX = nx;
        _targetPhysY = ny;
        SetWindowPos(_hwnd, new nint(-1), nx, ny, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    private void OnRootMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        _root.ReleaseMouseCapture();
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int pad = (int)Math.Round(10 * dpi);
        PositionDragged?.Invoke(_labelId, _targetPhysX + pad, _targetPhysY + pad);
    }

    private void OnRootRightClick(object sender, MouseButtonEventArgs e)
    {
        if (_state is null || !_isInteractive) return;
        e.Handled = true;
        var menu = new ContextMenu { PlacementTarget = _chrome, Placement = PlacementMode.MousePoint };

        if (_state.Kind == "label")
        {
            var pinItem = new MenuItem { Header = _state.Pinned ? "Unpin (auto-fade)" : "Pin permanently on screen" };
            pinItem.Click += (_, _) => PinToggled?.Invoke(_labelId, !_state.Pinned);
            menu.Items.Add(pinItem);
        }

        if (_state.Kind == "scoreboard")
        {
            var resetItem = new MenuItem { Header = "Reset score" };
            resetItem.Click += (_, _) => ScoreResetClicked?.Invoke(_labelId);
            menu.Items.Add(resetItem);
        }

        var useHere = new MenuItem { Header = "Remember this position for future labels" };
        useHere.Click += (_, _) => SetDefaultPositionRequested?.Invoke(_labelId);
        menu.Items.Add(useHere);

        var resetPos = new MenuItem { Header = "Reset default label position to center" };
        resetPos.Click += (_, _) => ResetDefaultPositionRequested?.Invoke();
        menu.Items.Add(resetPos);

        if (!string.IsNullOrWhiteSpace(_state.Text))
        {
            var copyItem = new MenuItem { Header = "Copy text" };
            copyItem.Click += (_, _) => { try { Clipboard.SetText(_state.Text); } catch { } };
            menu.Items.Add(copyItem);
        }

        menu.Items.Add(new Separator());
        var removeItem = new MenuItem { Header = "Remove" };
        removeItem.Click += (_, _) => DismissRequested?.Invoke(_labelId);
        menu.Items.Add(removeItem);
        menu.IsOpen = true;
    }

    private void ApplyExtendedStyles(bool clickThrough)
    {
        if (_hwnd == 0) return;
        int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
        int next = ex | WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        next = clickThrough ? (next | WS_EX_TRANSPARENT) : (next & ~WS_EX_TRANSPARENT);
        SetWindowLong(_hwnd, GWL_EXSTYLE, next);
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    protected override void OnClosed(EventArgs e)
    {
        _tickTimer.Stop();
        CancelMoveAnimation();
        base.OnClosed(e);
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out POINT lpPoint);
}
