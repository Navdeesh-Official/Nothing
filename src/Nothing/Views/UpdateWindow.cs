using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nothing;

/// <summary>
/// Monochrome obsidian dialog for checking, downloading, verifying (SHA-256), and applying
/// live in-app updates from GitHub Releases while preserving user Data and Models.
/// </summary>
internal sealed class UpdateWindow : Window
{
    private readonly string _installRoot;
    private readonly TextBlock _statusText;
    private readonly ScrollViewer _notes;
    private readonly ProgressBar _progress;
    private readonly TextBlock _progressLabel;
    private readonly Button _checkBtn;
    private readonly Button _installBtn;
    private readonly Button _openReleaseBtn;
    private UpdateInfo? _latest;
    private CancellationTokenSource? _cts;
    private bool _installing;

    public UpdateWindow(
        Window owner,
        string installRoot,
        Shortcut dismiss,
        bool autoCheckEnabled,
        Action<bool> setAutoCheck)
    {
        _installRoot = installRoot;
        Owner = owner;
        Title = "Software updates";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanMinimize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Foreground = Brush("Ink");
        FontFamily = (FontFamily)FindResource("UiFont");
        ShowInTaskbar = true;
        Width = Math.Min(540, SystemParameters.WorkArea.Width - 24);
        Height = Math.Min(490, SystemParameters.WorkArea.Height - 28);
        UseLayoutRounding = true;

        var layout = new DockPanel { LastChildFill = true };

        // Header
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        var titleRow = new DockPanel { LastChildFill = true, Background = Brushes.Transparent };
        var close = MakeButton("\uE8BB", "Close updates", "IconButton");
        close.Click += (_, _) => CloseSafely();
        DockPanel.SetDock(close, Dock.Right);
        titleRow.Children.Add(close);
        titleRow.Children.Add(new TextBlock { Text = "Software updates", FontWeight = FontWeights.SemiBold, FontSize = 20 });
        titleRow.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ButtonState == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch (InvalidOperationException) { }
            }
        };
        header.Children.Add(titleRow);
        string editionLabel = AppUpdater.DetectInstalledEdition(_installRoot) == NothingEditionKind.Full
            ? "Full (local llama.cpp + cloud)" : "Slim (cloud)";
        header.Children.Add(new TextBlock
        {
            Text = $"Installed: Nothing v{AppUpdater.GetCurrentVersion()} · {editionLabel}",
            Style = Theme("MutedText"),
            Margin = new Thickness(0, 3, 0, 0),
        });
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);

        // Footer
        var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 12, 0, 0) };
        _checkBtn = MakeButton("Check now", "Check for updates", "ActionButton");
        _checkBtn.Click += async (_, _) => await RunCheckAsync();
        footer.Children.Add(_checkBtn);

        _openReleaseBtn = MakeButton("Release notes", "Open release notes on GitHub", "ActionButton");
        _openReleaseBtn.Margin = new Thickness(6, 0, 0, 0);
        _openReleaseBtn.Click += (_, _) =>
        {
            string url = _latest?.ReleasePageUrl ?? AppUpdater.ReleasesPageUrl;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        };
        footer.Children.Add(_openReleaseBtn);

        _installBtn = MakeButton("Install & restart", "Download and install update", "PrimaryButton");
        _installBtn.IsEnabled = false;
        _installBtn.Click += async (_, _) => await RunInstallAsync();
        DockPanel.SetDock(_installBtn, Dock.Right);
        footer.Children.Add(_installBtn);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);

        // Body
        var body = new StackPanel();
        _statusText = new TextBlock
        {
            Text = "Ready to check GitHub Releases for verified updates.",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        var statusCard = Card(_statusText);
        body.Children.Add(statusCard);

        _progressLabel = new TextBlock
        {
            Text = "",
            Style = Theme("MutedText"),
            FontSize = 11.4,
            Margin = new Thickness(0, 0, 0, 4),
            Visibility = Visibility.Collapsed,
        };
        _progress = new ProgressBar
        {
            Height = 6,
            Minimum = 0,
            Maximum = 1,
            Value = 0,
            Foreground = Brush("Ink"),
            Background = Brush("Panel"),
            BorderThickness = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 10),
            Visibility = Visibility.Collapsed,
        };
        body.Children.Add(_progressLabel);
        body.Children.Add(_progress);

        var notesText = new TextBlock
        {
            Text = "Updates verify SHA-256 checksums against SHA256SUMS.txt before swapping binaries. Your chats, API keys, and downloaded models are preserved.",
            Style = Theme("MutedText"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.8,
            LineHeight = 18,
        };
        _notes = new ScrollViewer
        {
            Content = notesText,
            MaxHeight = 200,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        body.Children.Add(Card(_notes));

        var autoCheck = new CheckBox
        {
            Content = "Check automatically in the background on startup",
            Foreground = Brush("Ink"),
            IsChecked = autoCheckEnabled,
            Margin = new Thickness(2, 4, 0, 0),
        };
        AutomationProperties.SetAutomationId(autoCheck, "NothingAutoCheckUpdates");
        autoCheck.Checked += (_, _) => setAutoCheck(true);
        autoCheck.Unchecked += (_, _) => setAutoCheck(false);
        body.Children.Add(autoCheck);

        layout.Children.Add(body);

        Content = new Border
        {
            Child = layout,
            Background = Brush("Frame"),
            BorderBrush = Brush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13),
            Padding = new Thickness(18, 16, 18, 16),
        };

        PreviewKeyDown += (_, args) =>
        {
            if (dismiss.Matches(Shortcut.Pressed(args)))
            {
                args.Handled = true;
                CloseSafely();
            }
        };
        Loaded += async (_, _) => await RunCheckAsync();
        Closing += (_, _) => { if (!_installing) _cts?.Cancel(); };
    }

    private void CloseSafely()
    {
        if (!_installing) _cts?.Cancel();
        Close();
    }

    private async Task RunCheckAsync()
    {
        if (_installing) return;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        _checkBtn.IsEnabled = false;
        _installBtn.IsEnabled = false;
        _statusText.Text = "Checking GitHub Releases…";
        try
        {
            UpdateCheckResult res = await AppUpdater.CheckForUpdateAsync(_installRoot, _cts.Token);
            if (res.Error is not null)
            {
                _statusText.Text = $"Could not check for updates: {res.Error}";
                return;
            }
            _latest = res.Latest;
            if (res.UpdateAvailable && res.Latest is { } info)
            {
                double mb = info.AssetSizeBytes / (1024.0 * 1024.0);
                _statusText.Text = $"Nothing v{info.VersionText} is available ({(info.AssetSizeBytes > 0 ? $"{mb:0.0} MiB · " : "")}{info.Edition})";
                if (!string.IsNullOrWhiteSpace(info.ReleaseNotes))
                    _notes.Content = MarkdownView.Create(info.ReleaseNotes, user: false, text => { try { Clipboard.SetText(text); } catch (System.Runtime.InteropServices.ExternalException) { } });
                _installBtn.IsEnabled = true;
            }
            else
            {
                _statusText.Text = $"You're up to date (v{res.CurrentVersion}).";
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _checkBtn.IsEnabled = true;
        }
    }

    private async Task RunInstallAsync()
    {
        if (_latest is not { } info || _installing) return;
        _installing = true;
        _cts = new CancellationTokenSource();
        _checkBtn.IsEnabled = false;
        _installBtn.IsEnabled = false;
        _progress.Visibility = Visibility.Visible;
        _progressLabel.Visibility = Visibility.Visible;

        var progress = new Progress<UpdateProgress>(p =>
        {
            _progress.Value = p.Fraction;
            double recMb = p.BytesReceived / (1024.0 * 1024.0);
            double totMb = Math.Max(0.1, p.TotalBytes / (1024.0 * 1024.0));
            _progressLabel.Text = p.TotalBytes > 0
                ? $"{p.Stage}  {recMb:0.0} / {totMb:0.0} MiB ({p.Fraction * 100:0}%)"
                : p.Stage;
            _statusText.Text = p.Stage;
        });

        try
        {
            string stagingDir = await AppUpdater.DownloadVerifyAndExtractAsync(info, progress, _cts.Token);
            _statusText.Text = "Verified! Restarting to apply update…";
            _progressLabel.Text = "Preserving Data/, Models/, and settings.";
            AppUpdater.LaunchUpdaterAndRestart(stagingDir, _installRoot, Environment.ProcessId);
            await Task.Delay(350);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            _installing = false;
            _statusText.Text = $"Update failed: {ex.Message}";
            _checkBtn.IsEnabled = true;
            _installBtn.IsEnabled = true;
        }
    }

    private Border Card(UIElement child) => new()
    {
        Background = Brush("Panel"),
        BorderBrush = Brush("Line"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(13, 10, 13, 10),
        Margin = new Thickness(0, 0, 0, 8),
        Child = child,
    };

    private Button MakeButton(string content, string label, string style)
    {
        var button = new Button { Content = content, Style = Theme(style), BorderBrush = Brush("Line") };
        AutomationProperties.SetName(button, label);
        return button;
    }

    private Style Theme(string name) => (Style)FindResource(name);
    private Brush Brush(string name) => (Brush)FindResource(name);
}
