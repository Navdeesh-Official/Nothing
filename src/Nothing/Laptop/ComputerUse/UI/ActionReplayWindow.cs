using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace Nothing.ComputerUse;

/// <summary>
/// Skydive-style interactive Action Replay & Step Review viewer.
/// Lets the user step backward/forward through the latest executed actions with Left/Right arrow keys,
/// pause/play with Space, and inspect exact timings, actions, and outcomes. Strictly RAM-only.
/// </summary>
internal sealed class ActionReplayWindow : Window
{
    private readonly AgentStepRecord[] _steps;
    private readonly TextBlock _counterText;
    private readonly TextBlock _actionTitle;
    private readonly TextBlock _obsText;
    private readonly TextBlock _metaText;
    private readonly ProgressBar _progress;
    private readonly Button _playBtn;
    private readonly DispatcherTimer _playTimer;
    private int _index;
    private bool _playing;

    public ActionReplayWindow(Window? owner, string goal, AgentStepRecord[] steps)
    {
        _steps = steps;
        Owner = owner;
        Title = "Nothing — Action Replay";
        Width = 520;
        Height = 290;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = new SolidColorBrush(Color.FromRgb(0x0D, 0x0D, 0x11));
        Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF7));
        FontFamily = new FontFamily("Segoe UI");

        var root = new DockPanel { Margin = new Thickness(18) };

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        _counterText = new TextBlock
        {
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0xA6)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(_counterText, Dock.Right);
        header.Children.Add(_counterText);
        header.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(goal) ? "Last Computer Use Run" : goal,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        _progress = new ProgressBar
        {
            Minimum = 0,
            Maximum = Math.Max(1, _steps.Length),
            Height = 4,
            Margin = new Thickness(0, 0, 0, 14),
            Background = new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x2A)),
            Foreground = new SolidColorBrush(Color.FromRgb(0x5C, 0xE0, 0x8C)),
            BorderThickness = new Thickness(0),
        };
        DockPanel.SetDock(_progress, Dock.Top);
        root.Children.Add(_progress);

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 14, 0, 0),
        };
        var prevBtn = MakeBtn("← Prev");
        prevBtn.Click += (_, _) => StepBy(-1);
        _playBtn = MakeBtn("▶ Play");
        _playBtn.Margin = new Thickness(10, 0, 10, 0);
        _playBtn.Click += (_, _) => TogglePlay();
        var nextBtn = MakeBtn("Next →");
        nextBtn.Click += (_, _) => StepBy(+1);
        controls.Children.Add(prevBtn);
        controls.Children.Add(_playBtn);
        controls.Children.Add(nextBtn);
        DockPanel.SetDock(controls, Dock.Bottom);
        root.Children.Add(controls);

        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x16, 0x16, 0x1D)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14),
        };
        var body = new StackPanel();
        _actionTitle = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
        _obsText = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xC8, 0xD2)), TextWrapping = TextWrapping.Wrap, MaxHeight = 76 };
        _metaText = new TextBlock { FontSize = 10.5, FontFamily = new FontFamily("Cascadia Mono, Consolas"), Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x96)), Margin = new Thickness(0, 10, 0, 0) };
        body.Children.Add(_actionTitle);
        body.Children.Add(_obsText);
        body.Children.Add(_metaText);
        card.Child = body;
        root.Children.Add(card);

        Content = root;
        PreviewKeyDown += OnReplayKeyDown;

        _playTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(950) };
        _playTimer.Tick += (_, _) =>
        {
            if (_index + 1 < _steps.Length) StepBy(+1);
            else TogglePlay();
        };

        RenderStep();
    }

    private void OnReplayKeyDown(object sender, KeyEventArgs e)
    {
        if (Shortcuts.Pressed(ShortcutAction.Previous, e)) { StepBy(-1); e.Handled = true; }
        else if (Shortcuts.Pressed(ShortcutAction.Next, e)) { StepBy(+1); e.Handled = true; }
        else if (Shortcuts.Pressed(ShortcutAction.Play, e)) { TogglePlay(); e.Handled = true; }
        else if (Shortcuts.Pressed(ShortcutAction.Dismiss, e)) { Close(); e.Handled = true; }
    }

    private void StepBy(int delta)
    {
        if (_steps.Length == 0) return;
        _index = Math.Clamp(_index + delta, 0, _steps.Length - 1);
        RenderStep();
    }

    private void TogglePlay()
    {
        _playing = !_playing;
        _playBtn.Content = _playing ? "⏸ Pause" : "▶ Play";
        if (_playing)
        {
            if (_index + 1 >= _steps.Length) _index = 0;
            RenderStep();
            _playTimer.Start();
        }
        else _playTimer.Stop();
    }

    private void RenderStep()
    {
        if (_steps.Length == 0)
        {
            _counterText.Text = "0 / 0";
            _actionTitle.Text = "No recent actions yet.";
            _obsText.Text = "Run any Computer Use task to review its steps here (stored in RAM only).";
            _metaText.Text = "←/→ step · Space play/pause · Esc close";
            return;
        }
        var s = _steps[_index];
        _counterText.Text = $"{_index + 1} / {_steps.Length}";
        _progress.Value = _index + 1;
        string status = s.Succeeded ? "✓" : "✕";
        _actionTitle.Text = $"{status}  Step {s.StepNumber}: {s.Action.CompactSummary()}";
        _actionTitle.Foreground = new SolidColorBrush(s.Succeeded ? Color.FromRgb(0xF5, 0xF5, 0xF7) : Color.FromRgb(0xFF, 0x6B, 0x6B));
        _obsText.Text = s.Observation;
        _metaText.Text = $"{s.LatencyMs:0} ms · {s.TimestampUtc.ToLocalTime():h:mm:ss tt} · ←/→ step · Space play/pause";
    }

    private static Button MakeBtn(string label) => new()
    {
        Content = label,
        Padding = new Thickness(14, 6, 14, 6),
        Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x28)),
        Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0xF5, 0xF7)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
        BorderThickness = new Thickness(1),
        Cursor = System.Windows.Input.Cursors.Hand,
    };

    protected override void OnClosed(EventArgs e)
    {
        _playTimer.Stop();
        base.OnClosed(e);
    }
}
