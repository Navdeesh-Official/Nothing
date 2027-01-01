using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Nothing;

internal sealed class LocalAccessSettingsWindow : Window
{
    private readonly TextBlock _notice;
    private readonly CheckBox _apiEnabled;
    private readonly PasswordBox _apiKey;
#if NOTHING_LAPTOP
    private readonly CheckBox _mcpEnabled;
    private readonly PasswordBox _mcpKey;
    private readonly CheckBox _cuMcpEnabled;
    private readonly PasswordBox _cuMcpKey;
#endif
    private bool _saving;

    public LocalAccessSettingsWindow(Window owner, LocalAccessSettings current, ApiModel[] models, bool running,
        string? startupError, Shortcut dismiss, Func<LocalAccessSettings, Task<string?>> save)
    {
        Owner = owner;
#if NOTHING_LAPTOP
        Title = "Local API & MCP";
#else
        Title = "Local API";
#endif
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanMinimize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Foreground = Brush("Ink");
        FontFamily = (FontFamily)FindResource("UiFont");
        ShowInTaskbar = true;
        Topmost = false;
        Width = Math.Min(660, SystemParameters.WorkArea.Width - 24);
        Height = Math.Min(690, SystemParameters.WorkArea.Height - 28);
        UseLayoutRounding = true;

        var layout = new DockPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent };
        var close = Button("\uE8BB", "Close local settings", "IconButton");
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        var minBtn = Button("\uE921", "Minimize local settings", "IconButton");
        minBtn.Margin = new Thickness(0, 0, 2, 0);
        minBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        DockPanel.SetDock(minBtn, Dock.Right);
        header.Children.Add(minBtn);
        header.Children.Add(new TextBlock { Text = Title, FontSize = 23, FontWeight = FontWeights.SemiBold });
        header.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } } };
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);

        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        _notice = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetAutomationId(_notice, "NothingLocalAccessNotice");
        AutomationProperties.SetLiveSetting(_notice, AutomationLiveSetting.Polite);
        Notice(startupError, startupError is not null);
        footer.Children.Add(_notice);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Button cancel = Button("Cancel", "Cancel local settings");
        cancel.Click += (_, _) => Close();
        actions.Children.Add(cancel);
        Button commit = Button("Save", "Save local settings", "PrimaryButton");
        commit.Margin = new Thickness(8, 0, 0, 0);
        AutomationProperties.SetAutomationId(commit, "NothingSaveLocalAccess");
        actions.Children.Add(commit);
        footer.Children.Add(actions);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);

        var form = new StackPanel();
        _apiEnabled = AddService(form, "Enable model API (OpenAI-compatible)", "NothingModelApiEnabled", current.ApiEnabled, running,
            LocalServer.ApiAddress, "Copy API address",
            [
                ("cURL example", () => LocalModelApi.BuildApiSnippet("curl", _apiKey!.Password), "cURL example copied."),
                ("OpenAI Python SDK", () => LocalModelApi.BuildApiSnippet("python", _apiKey!.Password), "Python snippet copied."),
                ("OpenAI JS SDK", () => LocalModelApi.BuildApiSnippet("js", _apiKey!.Password), "JavaScript snippet copied."),
                ("Environment variables", () => LocalModelApi.BuildApiSnippet("env", _apiKey!.Password), "Environment variables copied."),
            ]);
        _apiKey = AddKeyRow(form, "API key", "NothingModelApiKey", current.ApiKey, "API key");

#if NOTHING_LAPTOP
        Separator(form);
        _mcpEnabled = AddService(form, "Enable image MCP", "NothingImageMcpEnabled", current.McpEnabled, running,
            LocalServer.McpAddress, "Copy MCP address",
            [
                ("Claude Code CLI", () => LocalImageAccess.BuildClientConfigSnippet("claude", _mcpKey!.Password), "Claude Code Image MCP command copied."),
                ("Codex TOML", () => LocalImageAccess.BuildClientConfigSnippet("codex", _mcpKey!.Password), "Codex TOML snippet copied."),
                ("Cursor JSON", () => LocalImageAccess.BuildClientConfigSnippet("cursor", _mcpKey!.Password), "Cursor JSON snippet copied."),
                ("Gemini CLI JSON", () => LocalImageAccess.BuildClientConfigSnippet("gemini", _mcpKey!.Password), "Gemini CLI JSON snippet copied."),
                ("Hermes YAML", () => LocalImageAccess.BuildClientConfigSnippet("hermes", _mcpKey!.Password), "Hermes YAML snippet copied."),
                ("opencode JSON", () => LocalImageAccess.BuildClientConfigSnippet("opencode", _mcpKey!.Password), "opencode JSON snippet copied."),
            ]);
        _mcpKey = AddKeyRow(form, "Image MCP key", "NothingImageMcpKey", current.McpKey, "Image MCP key");

        Separator(form);
        string initialCuKey = string.IsNullOrEmpty(current.CuMcpKey) ? LocalAccessSettings.NewKey() : current.CuMcpKey;
        _cuMcpEnabled = AddService(form, "Enable Computer Use MCP (opt-in, human Confirm gate)", "NothingCuMcpEnabled", current.CuMcpEnabled, running,
            Nothing.ComputerUse.ComputerUseMcpServer.EndpointAddress, "Copy Computer Use MCP address",
            [
                ("Claude Code CLI", () => Nothing.ComputerUse.ComputerUseMcpServer.BuildClientConfigSnippet("claude", _cuMcpKey!.Password), "Claude Code MCP command copied."),
                ("Codex TOML", () => Nothing.ComputerUse.ComputerUseMcpServer.BuildClientConfigSnippet("codex", _cuMcpKey!.Password), "Codex TOML snippet copied."),
                ("Cursor JSON", () => Nothing.ComputerUse.ComputerUseMcpServer.BuildClientConfigSnippet("cursor", _cuMcpKey!.Password), "Cursor JSON snippet copied."),
                ("Gemini CLI JSON", () => Nothing.ComputerUse.ComputerUseMcpServer.BuildClientConfigSnippet("gemini", _cuMcpKey!.Password), "Gemini CLI JSON snippet copied."),
                ("opencode JSON", () => Nothing.ComputerUse.ComputerUseMcpServer.BuildClientConfigSnippet("opencode", _cuMcpKey!.Password), "opencode JSON snippet copied."),
            ]);
        _cuMcpKey = AddKeyRow(form, "Computer Use MCP key", "NothingCuMcpKey", initialCuKey, "Computer Use MCP key");
#endif

        Separator(form);
        form.Children.Add(new TextBlock { Text = "Available model IDs", FontSize = 15, FontWeight = FontWeights.SemiBold });
        if (models.Length == 0) form.Children.Add(new TextBlock { Text = "No local or remote models are available.", Style = Style("MutedText") });
        foreach (ApiModel model in models)
        {
            var row = new DockPanel { Margin = new Thickness(0, 9, 0, 0) };
            Button copyId = Copy("Copy ID", $"Copy {model.Name} model ID", () => model.Id, "Model ID copied.");
            copyId.Margin = new Thickness(8, 0, 0, 0);
            copyId.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(copyId, Dock.Right);
            row.Children.Add(copyId);
            var labels = new StackPanel();
            string kind = model.Kind == "image" ? "Image" : model.Vision ? "Vision" : "Text";
            string scope = model.IsRemote ? " · Remote" : "";
            labels.Children.Add(new TextBlock { Text = $"{model.Name} · {kind} · {model.Backend}{scope}", TextWrapping = TextWrapping.Wrap });
            labels.Children.Add(new TextBlock { Text = model.Id, Style = Style("MutedText"), TextWrapping = TextWrapping.Wrap });
            row.Children.Add(labels);
            form.Children.Add(row);
        }
        layout.Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = new Border
        {
            Child = layout, Padding = new Thickness(19), CornerRadius = new CornerRadius(17),
            Background = Brush("Panel"), BorderBrush = Brush("QuickLine"), BorderThickness = new Thickness(1),
        };

        commit.Click += async (_, _) =>
        {
            _saving = true;
            close.IsEnabled = cancel.IsEnabled = commit.IsEnabled = false;
            bool saved = false;
            try
            {
                var settings = current with
                {
                    ApiEnabled = _apiEnabled.IsChecked == true,
                    ApiKey = _apiKey.Password,
#if NOTHING_LAPTOP
                    McpEnabled = _mcpEnabled.IsChecked == true,
                    McpKey = _mcpKey.Password,
                    CuMcpEnabled = _cuMcpEnabled.IsChecked == true,
                    CuMcpKey = _cuMcpKey.Password,
#endif
                };
                string? error = await save(settings);
                if (error is null) saved = true;
                else Notice(error, error: true);
            }
            finally
            {
                _saving = false;
                close.IsEnabled = cancel.IsEnabled = commit.IsEnabled = true;
            }
            if (saved) DialogResult = true;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (!dismiss.Matches(Shortcut.Pressed(e)) || _saving) return;
            e.Handled = true;
            Close();
        };
        Closing += (_, e) => e.Cancel = _saving;
    }

    private PasswordBox AddKeyRow(StackPanel form, string label, string autoId, string initialValue, string copyLabel)
    {
        var box = new PasswordBox
        {
            Style = Style("FieldPassword"),
            Password = initialValue,
            MaxLength = 256,
        };
        AutomationProperties.SetName(box, label);
        AutomationProperties.SetAutomationId(box, autoId);

        var row = new DockPanel { Margin = new Thickness(0, 5, 0, 0) };
        Button rotate = Button("Rotate", $"Rotate {copyLabel}");
        rotate.Click += (_, _) =>
        {
            box.Password = LocalAccessSettings.NewKey();
            Notice($"New {copyLabel} generated. Click Save to apply.");
        };
        DockPanel.SetDock(rotate, Dock.Right);
        row.Children.Add(rotate);

        Button copy = Copy("Copy", $"Copy {copyLabel}", () => box.Password, $"{copyLabel} copied.");
        copy.Margin = new Thickness(4, 0, 4, 0);
        DockPanel.SetDock(copy, Dock.Right);
        row.Children.Add(copy);

        row.Children.Add(box);
        form.Children.Add(new TextBlock { Text = label, Style = Style("MutedText"), Margin = new Thickness(0, 8, 0, 0) });
        form.Children.Add(row);
        return box;
    }

    private CheckBox AddService(
        StackPanel form,
        string title,
        string id,
        bool enabled,
        bool running,
        string address,
        string copyName,
        (string Label, Func<string> Build, string Notice)[] snippets)
    {
        var status = new TextBlock
        {
            Text = !enabled ? "Off" : running ? "Running" : "Unavailable",
            Style = Style("MutedText"), VerticalAlignment = VerticalAlignment.Center,
        };
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
        DockPanel.SetDock(status, Dock.Right);
        header.Children.Add(status);
        var toggle = new CheckBox { Content = title, Foreground = Brush("Ink"), IsChecked = enabled, FontWeight = FontWeights.SemiBold };
        AutomationProperties.SetAutomationId(toggle, id);
        toggle.Checked += (_, _) => status.Text = enabled ? (running ? "Running" : "Unavailable") : "Save to enable";
        toggle.Unchecked += (_, _) => status.Text = enabled ? "Save to disable" : "Off";
        header.Children.Add(toggle);
        form.Children.Add(header);

        var row = new DockPanel();
        if (snippets.Length > 0)
        {
            var menuBtn = Button("Copy config ▾", $"Copy client config for {title}");
            menuBtn.Margin = new Thickness(4, 0, 0, 0);
            menuBtn.Click += (_, _) =>
            {
                var menu = new ContextMenu { PlacementTarget = menuBtn, Placement = PlacementMode.Bottom };
                foreach (var (label, build, okMsg) in snippets)
                {
                    var item = new MenuItem { Header = label };
                    item.Click += (_, _) =>
                    {
                        try { Clipboard.SetText(build()); Notice(okMsg); }
                        catch (ExternalException) { Notice("Couldn't write to the clipboard. Try again.", error: true); }
                    };
                    menu.Items.Add(item);
                }
                menu.IsOpen = true;
            };
            DockPanel.SetDock(menuBtn, Dock.Right);
            row.Children.Add(menuBtn);
        }
        var copy = Copy("Copy URL", copyName, () => address, "Address copied.");
        DockPanel.SetDock(copy, Dock.Right);
        row.Children.Add(copy);
        row.Children.Add(new TextBlock
        {
            Text = address, Style = Style("MutedText"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
        });
        form.Children.Add(row);
        return toggle;
    }

    private void Separator(StackPanel form) => form.Children.Add(new Border
    {
        Height = 1, Background = Brush("QuickLine"), Margin = new Thickness(0, 13, 0, 13),
    });

    private Button Copy(string label, string name, Func<string> value, string success)
    {
        Button button = Button(label, name);
        button.Click += (_, _) =>
        {
            try { Clipboard.SetText(value()); Notice(success); }
            catch (ExternalException) { Notice("Couldn't write to the clipboard. Try again.", error: true); }
        };
        return button;
    }

    private Button Button(string label, string name, string style = "ActionButton")
    {
        var button = new Button { Content = label, Style = Style(style), ToolTip = name };
        AutomationProperties.SetName(button, name);
        return button;
    }

    private void Notice(string? message, bool error = false)
    {
        _notice.Text = message;
        _notice.Foreground = Brush(error ? "Warning" : "Secondary");
        _notice.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private Brush Brush(string key) => (Brush)FindResource(key);
    private new Style Style(string key) => (Style)FindResource(key);
}
