using System;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace NothingSetup;

internal sealed class InstallerWindow : Window
{
    private readonly RadioButton _fullRadio;
    private readonly RadioButton _slimRadio;
    private readonly TextBox _dirBox;
    private readonly CheckBox _startMenuCheck;
    private readonly CheckBox _desktopCheck;
    private readonly CheckBox _startupCheck;
    private readonly CheckBox _launchCheck;
    private readonly ProgressBar _progress;
    private readonly TextBlock _statusText;
    private readonly TextBlock _detailText;
    private readonly Button _installBtn;
    private readonly Button _cancelBtn;
    private CancellationTokenSource? _cts;
    private bool _running;

    public InstallerWindow(string defaultDir)
    {
        Title = "Nothing Setup";
        Width = 520;
        Height = 470;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        FontFamily = new FontFamily("Segoe UI");

        var ink = Freeze(0xFF, 0xFF, 0xFF);
        var muted = Freeze(0x9A, 0x9A, 0xA2);
        var secondary = Freeze(0xD5, 0xD5, 0xD8);
        var frame = Freeze(0x10, 0x10, 0x10);
        var panel = Freeze(0x16, 0x16, 0x18);
        var line = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
        line.Freeze();
        var good = Freeze(0x6C, 0xE5, 0x96);

        var root = new DockPanel { LastChildFill = true };

        // Draggable header
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14), Background = Brushes.Transparent };
        header.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) try { DragMove(); } catch { } };
        var closeBtn = new Button
        {
            Content = "✕",
            Width = 32,
            Height = 32,
            Background = Brushes.Transparent,
            Foreground = muted,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            FontSize = 14,
        };
        closeBtn.Click += (_, _) => { if (!_running) Close(); };
        DockPanel.SetDock(closeBtn, Dock.Right);
        header.Children.Add(closeBtn);

        var titleStack = new StackPanel();
        titleStack.Children.Add(new TextBlock { Text = "Nothing Setup", FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = ink });
        titleStack.Children.Add(new TextBlock
        {
            Text = "Single-click Windows installer · No admin prompt · SHA-256 verified",
            FontSize = 12,
            Foreground = muted,
            Margin = new Thickness(0, 2, 0, 0),
        });
        header.Children.Add(titleStack);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        // Footer buttons
        var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 14, 0, 0) };
        _cancelBtn = MakeSecondary("Cancel", panel, line, secondary);
        _cancelBtn.Click += (_, _) => { _cts?.Cancel(); if (!_running) Close(); };
        footer.Children.Add(_cancelBtn);

        _installBtn = new Button
        {
            Content = Directory.Exists(Path.Combine(defaultDir, "app", "x64")) ? "Update / Reinstall" : "Install Nothing",
            Padding = new Thickness(22, 9, 22, 9),
            Background = ink,
            Foreground = Freeze(0x0A, 0x0A, 0x0B),
            BorderThickness = new Thickness(0),
            FontWeight = FontWeights.SemiBold,
            FontSize = 13.5,
            Cursor = Cursors.Hand,
        };
        _installBtn.Click += async (_, _) => await StartInstallAsync();
        DockPanel.SetDock(_installBtn, Dock.Right);
        footer.Children.Add(_installBtn);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        // Body
        var body = new StackPanel();

        // Edition card
        var edCard = Card(panel, line);
        var edStack = new StackPanel();
        edStack.Children.Add(new TextBlock { Text = "Choose edition", FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = ink, Margin = new Thickness(0, 0, 0, 6) });
        _fullRadio = new RadioButton
        {
            Content = "Full (~144 MiB) — Offline local llama.cpp (Vulkan/CPU) + Cloud ChatGPT",
            IsChecked = true,
            Foreground = secondary,
            Margin = new Thickness(0, 2, 0, 5),
        };
        _slimRadio = new RadioButton
        {
            Content = "Slim (~94 MiB) — Cloud ChatGPT & remote APIs only",
            Foreground = secondary,
            Margin = new Thickness(0, 2, 0, 2),
        };
        edStack.Children.Add(_fullRadio);
        edStack.Children.Add(_slimRadio);
        edCard.Child = edStack;
        body.Children.Add(edCard);

        // Install location card
        var locCard = Card(panel, line);
        var locStack = new StackPanel();
        locStack.Children.Add(new TextBlock { Text = "Install folder (per-user · preserves Data & Models)", FontSize = 12, Foreground = muted, Margin = new Thickness(0, 0, 0, 5) });
        _dirBox = new TextBox
        {
            Text = defaultDir,
            Background = Freeze(0x0C, 0x0C, 0x0E),
            Foreground = ink,
            BorderBrush = line,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 6, 9, 6),
            FontSize = 12.5,
        };
        locStack.Children.Add(_dirBox);
        locCard.Child = locStack;
        body.Children.Add(locCard);

        // Options card
        var optCard = Card(panel, line);
        var optStack = new StackPanel();
        _startMenuCheck = MakeCheck("Create Start Menu shortcut", true, secondary);
        _desktopCheck = MakeCheck("Create Desktop shortcut", true, secondary);
        _startupCheck = MakeCheck("Start Nothing quietly in background on sign-in", false, secondary);
        _launchCheck = MakeCheck("Launch Nothing when installation finishes", true, secondary);
        optStack.Children.Add(_startMenuCheck);
        optStack.Children.Add(_desktopCheck);
        optStack.Children.Add(_startupCheck);
        optStack.Children.Add(_launchCheck);
        optCard.Child = optStack;
        body.Children.Add(optCard);

        // Progress block
        _statusText = new TextBlock { Text = "Ready to install.", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = ink, Margin = new Thickness(2, 6, 0, 2) };
        _detailText = new TextBlock { Text = "Live updates stay built in via Settings → Software updates.", FontSize = 11.5, Foreground = muted, Margin = new Thickness(2, 0, 0, 6) };
        _progress = new ProgressBar { Height = 6, Minimum = 0, Maximum = 1, Value = 0, Background = panel, Foreground = good, BorderThickness = new Thickness(0) };
        body.Children.Add(_statusText);
        body.Children.Add(_detailText);
        body.Children.Add(_progress);

        root.Children.Add(body);

        Content = new Border
        {
            Background = frame,
            BorderBrush = line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(22, 18, 22, 18),
            Child = root,
        };
    }

    private async Task StartInstallAsync()
    {
        if (_running) return;
        _running = true;
        _cts = new CancellationTokenSource();
        _installBtn.IsEnabled = false;
        _fullRadio.IsEnabled = false;
        _slimRadio.IsEnabled = false;
        _dirBox.IsEnabled = false;
        _cancelBtn.Content = "Abort";

        var opts = new SetupOptions(
            Edition: _slimRadio.IsChecked == true ? "slim" : "full",
            InstallDir: _dirBox.Text.Trim(),
            CreateStartMenu: _startMenuCheck.IsChecked == true,
            CreateDesktop: _desktopCheck.IsChecked == true,
            LaunchOnStartup: _startupCheck.IsChecked == true,
            LaunchAfter: _launchCheck.IsChecked == true);

        var prog = new Progress<SetupProgress>(p =>
        {
            _statusText.Text = p.Stage;
            _detailText.Text = p.Detail;
            _progress.Value = p.Fraction;
        });

        try
        {
            await InstallerEngine.InstallAsync(opts, prog, _cts.Token);
            if (opts.LaunchAfter) Close();
            else
            {
                _cancelBtn.Content = "Close";
                _installBtn.Content = "Done";
                _running = false;
            }
        }
        catch (Exception ex)
        {
            _running = false;
            _statusText.Text = "Installation failed";
            _detailText.Text = ex.Message;
            _installBtn.IsEnabled = true;
            _fullRadio.IsEnabled = true;
            _slimRadio.IsEnabled = true;
            _dirBox.IsEnabled = true;
            _cancelBtn.Content = "Close";
        }
    }

    private static SolidColorBrush Freeze(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private static Border Card(Brush bg, Brush border) => new()
    {
        Background = bg,
        BorderBrush = border,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(13, 10, 13, 10),
        Margin = new Thickness(0, 0, 0, 9),
    };

    private static CheckBox MakeCheck(string text, bool isChecked, Brush fg) => new()
    {
        Content = text,
        IsChecked = isChecked,
        Foreground = fg,
        FontSize = 12.5,
        Margin = new Thickness(0, 2, 0, 3),
    };

    private static Button MakeSecondary(string text, Brush bg, Brush border, Brush fg) => new()
    {
        Content = text,
        Padding = new Thickness(16, 8, 16, 8),
        Background = bg,
        Foreground = fg,
        BorderBrush = border,
        BorderThickness = new Thickness(1),
        FontSize = 13,
        Cursor = Cursors.Hand,
    };
}
