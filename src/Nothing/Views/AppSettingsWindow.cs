using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nothing;

internal enum AppSettingsSection
{
    None,
    Providers,
    ComputerUse,
    Memory,
    Images,
    LocalApi,
    Shortcuts,
    Updates,
    ReloadModels,
    OpenModelsFolder,
    ModelLibrary,
}

/// <summary>
/// Unified Settings Hub giving one-click access to every Nothing setting
/// without hunting across nested menus or scattered windows.
/// </summary>
internal sealed class AppSettingsWindow : Window
{
    public AppSettingsSection SelectedSection { get; private set; } = AppSettingsSection.None;

    public AppSettingsWindow(
        Window owner,
        Shortcut dismiss,
        string providersSummary,
        string localApiSummary,
        bool cpuOnly,
        Action<bool> setCpuOnly,
        string? computerUseSummary = null,
        string? imagesSummary = null,
        string? shortcutsSummary = null,
        bool? interactiveReplies = null,
        Action<bool>? setInteractiveReplies = null,
        string? memorySummary = null,
        string? updatesSummary = null,
        Appearance? appearance = null,
        Action<Appearance>? setAppearance = null)
    {
        Owner = owner;
        Title = "Settings";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanMinimize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Foreground = Brush("Ink");
        FontFamily = (FontFamily)FindResource("UiFont");
        ShowInTaskbar = true;
        Topmost = false;
        Width = Math.Min(560, SystemParameters.WorkArea.Width - 24);
        Height = Math.Min(780, SystemParameters.WorkArea.Height - 28);
        UseLayoutRounding = true;

        var layout = new DockPanel { LastChildFill = true };

        // Header
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        var titleRow = new DockPanel { LastChildFill = true, Background = Brushes.Transparent };
        var close = MakeButton("\uE8BB", "Close settings", "IconButton");
        close.Click += (_, _) => DialogResult = false;
        DockPanel.SetDock(close, Dock.Right);
        titleRow.Children.Add(close);
        var minBtn = MakeButton("\uE921", "Minimize settings", "IconButton");
        minBtn.Margin = new Thickness(0, 0, 2, 0);
        minBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        DockPanel.SetDock(minBtn, Dock.Right);
        titleRow.Children.Add(minBtn);
        titleRow.Children.Add(new TextBlock { Text = "Settings", FontWeight = FontWeights.SemiBold, FontSize = 27 });
        titleRow.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ButtonState == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch (InvalidOperationException) { }
            }
        };
        header.Children.Add(titleRow);
        header.Children.Add(new TextBlock
        {
            Text = "Models, tools and desktop preferences",
            Style = Theme("MutedText"),
            Margin = new Thickness(0, 3, 0, 0),
        });
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);

        // Footer
        var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 10, 0, 0) };
        var reloadBtn = MakeButton("Reload models", "Reload models", "ActionButton");
        reloadBtn.Click += (_, _) => Pick(AppSettingsSection.ReloadModels);
        footer.Children.Add(reloadBtn);

        var openModelsBtn = MakeButton("Models folder", "Open Models folder", "ActionButton");
        openModelsBtn.Margin = new Thickness(6, 0, 0, 0);
        openModelsBtn.Click += (_, _) => Pick(AppSettingsSection.OpenModelsFolder);
        footer.Children.Add(openModelsBtn);

        var doneBtn = MakeButton("Done", "Close settings", "PrimaryButton");
        doneBtn.Click += (_, _) => DialogResult = true;
        DockPanel.SetDock(doneBtn, Dock.Right);
        footer.Children.Add(doneBtn);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);

        // Body
        var body = new StackPanel { Margin = new Thickness(0, 0, 4, 0) };

        if (appearance is not null && setAppearance is not null)
        {
            var row = new DockPanel();
            var mode = new ComboBox { Style = Theme("FieldCombo"), ItemsSource = new[] { "Dark", "Light" }, SelectedIndex = appearance.Light ? 1 : 0, Width = 100 };
            var accent = new ComboBox
            {
                Style = Theme("FieldCombo"), ItemsSource = Appearance.Accents.Keys, SelectedItem = appearance.Accent,
                Width = 104, Margin = new Thickness(8, 0, 0, 0),
            };
            AutomationProperties.SetName(mode, "Color mode");
            AutomationProperties.SetName(accent, "Accent color");
            DockPanel.SetDock(accent, Dock.Right);
            DockPanel.SetDock(mode, Dock.Right);
            row.Children.Add(accent);
            row.Children.Add(mode);
            row.Children.Add(new TextBlock { Text = "Appearance", FontWeight = FontWeights.SemiBold, FontSize = 14 });
            void Change(object sender, SelectionChangedEventArgs args) =>
                setAppearance(new Appearance(mode.SelectedIndex == 1, accent.SelectedItem as string ?? "White"));
            mode.SelectionChanged += Change;
            accent.SelectionChanged += Change;
            body.Children.Add(Card(row));
        }

        body.Children.Add(SectionRow(
            "\uE896", "Model library", "Download models for chat, speech and images", "Open…",
            () => Pick(AppSettingsSection.ModelLibrary), "NothingHubModelLibrary"));

        body.Children.Add(SectionRow(
            "\uE753", "AI Models & Providers", providersSummary, "Manage…",
            () => Pick(AppSettingsSection.Providers), "NothingHubProviders"));

        if (computerUseSummary is not null)
            body.Children.Add(SectionRow(
                "\uE770", "Computer Use", computerUseSummary, "Configure…",
                () => Pick(AppSettingsSection.ComputerUse), "NothingHubComputerUse"));

        if (memorySummary is not null)
            body.Children.Add(SectionRow(
                "\uE9D9", "Memory", memorySummary, "Manage…",
                () => Pick(AppSettingsSection.Memory), "NothingHubMemory"));

        if (imagesSummary is not null)
            body.Children.Add(SectionRow(
                "\uEB9F", "Image generation", imagesSummary, "Configure…",
                () => Pick(AppSettingsSection.Images), "NothingHubImages"));

        body.Children.Add(SectionRow(
            "\uE968", "Local API & MCP", localApiSummary, "Configure…",
            () => Pick(AppSettingsSection.LocalApi), "NothingHubLocalApi"));

        if (shortcutsSummary is not null)
            body.Children.Add(SectionRow(
                "\uE765", "Keyboard shortcuts", shortcutsSummary, "Edit…",
                () => Pick(AppSettingsSection.Shortcuts), "NothingHubShortcuts"));

        if (updatesSummary is not null)
            body.Children.Add(SectionRow(
                "\uE895", "Software updates", updatesSummary, "Check…",
                () => Pick(AppSettingsSection.Updates), "NothingHubUpdates"));

        // Quick toggles card
        var quick = new StackPanel();
        quick.Children.Add(new TextBlock
        {
            Text = "Quick preferences",
            FontWeight = FontWeights.SemiBold,
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 0, 6),
        });
        var cpuCheck = new CheckBox
        {
            Content = "Use CPU only for local models (turn off for GPU speed)",
            Foreground = Brush("Ink"),
            IsChecked = cpuOnly,
            Margin = new Thickness(0, 2, 0, 4),
        };
        AutomationProperties.SetAutomationId(cpuCheck, "NothingHubCpuOnly");
        cpuCheck.Checked += (_, _) => setCpuOnly(true);
        cpuCheck.Unchecked += (_, _) => setCpuOnly(false);
        quick.Children.Add(cpuCheck);

        if (interactiveReplies.HasValue && setInteractiveReplies is not null)
        {
            var irCheck = new CheckBox
            {
                Content = "Show interactive reply widgets in chat",
                Foreground = Brush("Ink"),
                IsChecked = interactiveReplies.Value,
                Margin = new Thickness(0, 2, 0, 2),
            };
            AutomationProperties.SetAutomationId(irCheck, "NothingHubInteractiveReplies");
            irCheck.Checked += (_, _) => setInteractiveReplies(true);
            irCheck.Unchecked += (_, _) => setInteractiveReplies(false);
            quick.Children.Add(irCheck);
        }
        body.Children.Add(Card(quick));

        layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });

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
                DialogResult = false;
            }
        };
    }

    private void Pick(AppSettingsSection section)
    {
        SelectedSection = section;
        DialogResult = true;
    }

    private Border SectionRow(string glyph, string title, string subtitle, string cta, Action click, string autoId)
    {
        var dock = new DockPanel { LastChildFill = true };
        var icon = new TextBlock
        {
            Text = glyph,
            Style = Theme("Glyph"),
            FontSize = 18,
            Foreground = Brush("Secondary"),
            Width = 28,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };
        DockPanel.SetDock(icon, Dock.Left);
        dock.Children.Add(icon);

        var btn = MakeButton(cta, $"Open {title}", "ActionButton");
        btn.VerticalAlignment = VerticalAlignment.Center;
        btn.Margin = new Thickness(10, 0, 0, 0);
        AutomationProperties.SetAutomationId(btn, autoId);
        btn.Click += (_, _) => click();
        DockPanel.SetDock(btn, Dock.Right);
        dock.Children.Add(btn);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 13.5 });
        text.Children.Add(new TextBlock
        {
            Text = subtitle,
            Style = Theme("MutedText"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
        });
        dock.Children.Add(text);
        Border card = Card(dock);
        card.Cursor = Cursors.Hand;
        card.MouseEnter += (_, _) => card.Background = Brush("Raised");
        card.MouseLeave += (_, _) => card.Background = Brush("Panel");
        card.MouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && IsInsideButton(d)) return;
            click();
        };
        return card;
    }

    private static bool IsInsideButton(DependencyObject source)
    {
        DependencyObject? cur = source;
        while (cur is not null)
        {
            if (cur is Button) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private Border Card(UIElement child) => new()
    {
        Background = Brush("Panel"),
        BorderBrush = Brush("Line"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(14),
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
