using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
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
    private readonly CheckBox _cuMcpEnabled;
    private string _cuMcpKey;
#endif
    private bool _saving;

    public LocalAccessSettingsWindow(Window owner, LocalAccessSettings current, ApiModel[] models, bool running,
        string? startupError, Shortcut dismiss, Func<LocalAccessSettings, Task<string?>> save)
    {
        Owner = owner;
#if NOTHING_LAPTOP
        Title = "Local API and image MCP";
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
        Height = Math.Min(620, SystemParameters.WorkArea.Height - 28);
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
        _apiEnabled = AddService(form, "Enable model API", "NothingModelApiEnabled", current.ApiEnabled, running,
            LocalServer.ApiAddress, "Copy API address");
        var keyRow = new DockPanel { Margin = new Thickness(0, 5, 0, 0) };
        var newKey = Button("Generate", "Generate API key");
        newKey.Click += (_, _) => _apiKey!.Password = LocalAccessSettings.NewKey();
        DockPanel.SetDock(newKey, Dock.Right);
        keyRow.Children.Add(newKey);
        Button copyKey = Copy("Copy", "Copy API key", () => _apiKey!.Password, "API key copied.");
        copyKey.Margin = new Thickness(4, 0, 4, 0);
        DockPanel.SetDock(copyKey, Dock.Right);
        keyRow.Children.Add(copyKey);
        _apiKey = new PasswordBox
        {
            Style = Style("FieldPassword"), Password = current.ApiKey, MaxLength = 256,
        };
        AutomationProperties.SetName(_apiKey, "API key");
        AutomationProperties.SetAutomationId(_apiKey, "NothingModelApiKey");
        keyRow.Children.Add(_apiKey);
        form.Children.Add(new TextBlock { Text = "API key", Style = Style("MutedText"), Margin = new Thickness(0, 9, 0, 0) });
        form.Children.Add(keyRow);

#if NOTHING_LAPTOP
        Separator(form);
        _mcpEnabled = AddService(form, "Enable image MCP", "NothingImageMcpEnabled", current.McpEnabled, running,
            LocalServer.McpAddress, "Copy MCP address");
        var mcpKey = Copy("Copy MCP key", "Copy MCP key", () => current.McpKey, "MCP key copied.");
        mcpKey.HorizontalAlignment = HorizontalAlignment.Left;
        mcpKey.Margin = new Thickness(0, 7, 0, 0);
        form.Children.Add(mcpKey);

        Separator(form);
        _cuMcpKey = string.IsNullOrEmpty(current.CuMcpKey) ? LocalAccessSettings.NewKey() : current.CuMcpKey;
        _cuMcpEnabled = AddService(form, "Enable Computer Use MCP (opt-in, human Confirm gate)", "NothingCuMcpEnabled", current.CuMcpEnabled, running,
            Nothing.ComputerUse.ComputerUseMcpServer.EndpointAddress, "Copy Computer Use MCP address");
        var cuBtns = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
        Button copyCuKey = Copy("Copy CU key", "Copy Computer Use MCP key", () => _cuMcpKey, "Computer Use MCP key copied.");
        copyCuKey.Margin = new Thickness(0, 0, 6, 4);
        cuBtns.Children.Add(copyCuKey);
        Button regenCuKey = Button("Rotate key", "Generate new Computer Use MCP key");
        regenCuKey.Margin = new Thickness(0, 0, 6, 4);
        regenCuKey.Click += (_, _) => { _cuMcpKey = LocalAccessSettings.NewKey(); Notice("New Computer Use MCP key generated. Click Save to apply."); };
        cuBtns.Children.Add(regenCuKey);
        Button copySnippet = Copy("Copy Claude snippet", "Copy Claude Code MCP config snippet",
            () => Nothing.ComputerUse.ComputerUseMcpServer.BuildClientConfigSnippet("claude", _cuMcpKey),
            "Claude Code MCP command copied.");
        copySnippet.Margin = new Thickness(0, 0, 6, 4);
        cuBtns.Children.Add(copySnippet);
        Button copyCursor = Copy("Copy Cursor/Gemini JSON", "Copy Cursor or Gemini CLI MCP config JSON",
            () => Nothing.ComputerUse.ComputerUseMcpServer.BuildClientConfigSnippet("cursor", _cuMcpKey),
            "MCP JSON config copied.");
        copyCursor.Margin = new Thickness(0, 0, 0, 4);
        cuBtns.Children.Add(copyCursor);
        form.Children.Add(cuBtns);
#endif

        Separator(form);
        form.Children.Add(new TextBlock { Text = "Available model IDs", FontSize = 15, FontWeight = FontWeights.SemiBold });
        if (models.Length == 0) form.Children.Add(new TextBlock { Text = "No local models are available.", Style = Style("MutedText") });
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
            labels.Children.Add(new TextBlock { Text = $"{model.Name} · {kind} · {model.Backend}", TextWrapping = TextWrapping.Wrap });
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
                    ApiEnabled = _apiEnabled.IsChecked == true, ApiKey = _apiKey.Password,
#if NOTHING_LAPTOP
                    McpEnabled = _mcpEnabled.IsChecked == true,
                    CuMcpEnabled = _cuMcpEnabled.IsChecked == true,
                    CuMcpKey = _cuMcpKey,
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

    private CheckBox AddService(StackPanel form, string title, string id, bool enabled, bool running, string address, string copyName)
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
