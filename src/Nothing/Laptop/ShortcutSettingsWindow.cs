using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nothing;

internal sealed class ShortcutSettingsWindow : Window
{
    private readonly Dictionary<ShortcutAction, Shortcut> _draft;
    private readonly Dictionary<ShortcutAction, Button> _buttons = [];
    private readonly Func<Dictionary<ShortcutAction, Shortcut>, string?> _save;
    private readonly TextBlock _error;
    private readonly Shortcut _dismiss;
    private ShortcutAction? _recording;

    public ShortcutSettingsWindow(Window owner, Dictionary<ShortcutAction, Shortcut> current, DesktopHotkeys hotkeys,
        Func<Dictionary<ShortcutAction, Shortcut>, string?> save)
    {
        _draft = new(current);
        _save = save;
        _dismiss = current[ShortcutAction.Dismiss];
        Owner = owner;
        Title = "Shortcut settings";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanMinimize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Foreground = Brush("Ink");
        FontFamily = (FontFamily)FindResource("UiFont");
        ShowInTaskbar = true;
        Topmost = false;
        Width = Math.Min(590, SystemParameters.WorkArea.Width - 24);
        Height = Math.Min(740, SystemParameters.WorkArea.Height - 28);
        UseLayoutRounding = true;

        var layout = new DockPanel { LastChildFill = true };
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 13) };
        var title = new DockPanel { LastChildFill = true, Background = Brushes.Transparent };
        var close = Button("\uE8BB", "Close shortcut settings", "IconButton");
        close.Click += (_, _) => DialogResult = false;
        DockPanel.SetDock(close, Dock.Right);
        title.Children.Add(close);
        var minBtn = Button("\uE921", "Minimize shortcut settings", "IconButton");
        minBtn.Margin = new Thickness(0, 0, 2, 0);
        minBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        DockPanel.SetDock(minBtn, Dock.Right);
        title.Children.Add(minBtn);
        title.Children.Add(new TextBlock { Text = Title, FontWeight = FontWeights.SemiBold, FontSize = 23 });
        title.MouseLeftButtonDown += (_, args) => { if (args.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } } };
        header.Children.Add(title);
        header.Children.Add(new TextBlock
        {
            Text = "Click to record. Right-click to reset one shortcut.", Style = Style("MutedText"), Margin = new Thickness(0, 5, 0, 0),
        });
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);

        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        _error = new TextBlock
        {
            Foreground = Brush("Warning"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 9),
        };
        AutomationProperties.SetAutomationId(_error, "NothingShortcutError");
        AutomationProperties.SetLiveSetting(_error, AutomationLiveSetting.Polite);
        footer.Children.Add(_error);
        var controls = new DockPanel { LastChildFill = false };
        var restore = Button("Restore defaults", "Restore default shortcuts", "ActionButton");
        restore.Click += (_, _) =>
        {
            _recording = null;
            foreach (ShortcutOption option in Shortcuts.Options) _draft[option.Action] = option.Default;
            DrawBindings();
        };
        controls.Children.Add(restore);
        var saveButton = Button("Save shortcuts", "Save shortcuts", "PrimaryButton");
        saveButton.Click += (_, _) =>
        {
            _recording = null;
            DrawBindings();
            if ((Shortcuts.Conflict(_draft) ?? _save(new(_draft))) is { } error)
            {
                _error.Text = error;
                _error.Visibility = Visibility.Visible;
            }
            else DialogResult = true;
        };
        DockPanel.SetDock(saveButton, Dock.Right);
        controls.Children.Add(saveButton);
        var cancel = Button("Cancel", "Cancel shortcut changes", "ActionButton");
        cancel.Margin = new Thickness(0, 0, 5, 0);
        cancel.Click += (_, _) => DialogResult = false;
        DockPanel.SetDock(cancel, Dock.Right);
        controls.Children.Add(cancel);
        footer.Children.Add(controls);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);

        var rows = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        foreach (ShortcutOption option in Shortcuts.Options)
        {
            string? heading = option.Action switch
            {
                ShortcutAction.Overlay => "System-wide", ShortcutAction.View => "Chat and composer",
                ShortcutAction.Settings => "Tools and settings", ShortcutAction.HudMic => "Computer Use",
                ShortcutAction.Previous => "Action replay", ShortcutAction.SaveMemory => "Settings dialogs",
                ShortcutAction.Model0 => "Models", _ => null,
            };
            if (heading is not null)
                rows.Children.Add(new TextBlock
                {
                    Text = heading, Foreground = Brush("Muted"), FontWeight = FontWeights.SemiBold, FontSize = 12,
                    Margin = new Thickness(1, 9, 0, 5),
                });
            var row = new DockPanel { Margin = new Thickness(0, 1, 0, 1), LastChildFill = true };
            var input = Button("", $"Change {option.Name.ToLowerInvariant()} shortcut", "ActionButton");
            input.MinWidth = 120;
            input.Background = Brush("Raised");
            input.BorderBrush = Brush("Line");
            input.FontFamily = (FontFamily)FindResource("MonoFont");
            input.FontSize = 11;
            AutomationProperties.SetAutomationId(input, "NothingShortcut" + option.Action);
            input.Click += (_, _) =>
            {
                _recording = option.Action;
                input.Focus();
                DrawBindings();
            };
            input.MouseRightButtonUp += (_, args) =>
            {
                args.Handled = true;
                _recording = null;
                _draft[option.Action] = option.Default;
                DrawBindings();
            };
            _buttons.Add(option.Action, input);
            DockPanel.SetDock(input, Dock.Right);
            row.Children.Add(input);
            var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(1, 0, 10, 0) };
            label.Children.Add(new TextBlock { Text = option.Name });
            if (option.Global && hotkeys.Label(option.Action) != current[option.Action].Label)
            {
                label.Children.Add(new TextBlock
                {
                    Text = hotkeys.Label(option.Action) is { } active ? $"Currently active at {active}" : "Currently unavailable system-wide",
                    Style = Style("MutedText"), FontSize = 11,
                });
            }
            row.Children.Add(label);
            rows.Children.Add(row);
        }
        layout.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = new Border
        {
            Child = layout, Background = Brush("Frame"), BorderBrush = Brush("Line"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13), Padding = new Thickness(17, 15, 17, 15),
        };
        PreviewKeyDown += (_, args) =>
        {
            Shortcut keys = Shortcut.Pressed(args);
            if (_recording.HasValue)
            {
                args.Handled = true;
                if (!args.IsRepeat) Record(keys);
            }
            else if (_dismiss.Matches(keys))
            {
                args.Handled = true;
                DialogResult = false;
            }
        };
        DrawBindings();
    }

    public void Record(Shortcut keys)
    {
        if (_recording is not { } action || !keys.IsBindable) return;
        _draft[action] = keys;
        _recording = null;
        DrawBindings();
    }

    private void DrawBindings()
    {
        foreach (var pair in _buttons)
        {
            string binding = _draft[pair.Key].Label;
            pair.Value.Content = _recording == pair.Key ? "Press keys…" : binding;
            AutomationProperties.SetHelpText(pair.Value, binding);
        }
        _error.Visibility = Visibility.Collapsed;
    }

    private Button Button(string content, string name, string style)
    {
        var button = new Button { Content = content, Style = Style(style) };
        AutomationProperties.SetName(button, name);
        return button;
    }

    private new Style Style(string name) => (Style)FindResource(name);
    private Brush Brush(string name) => (Brush)FindResource(name);
}
