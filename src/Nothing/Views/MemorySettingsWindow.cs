using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nothing;

/// <summary>
/// Simple, monochrome manager for Nothing's app-wide persistent memory
/// (shared across Chat and Computer Use). Replaces the old manual Profile tab.
/// </summary>
internal sealed class MemorySettingsWindow : Window
{
    private readonly AppMemoryStore _memory;
    private readonly TextBox _addBox;
    private readonly StackPanel _entriesPanel;
    private readonly StackPanel _recentPanel;
    private readonly TextBlock _recentHeader;
    private readonly TextBlock _status;
    private string? _editingId;

    public bool MemoryEnabled { get; private set; }

    public MemorySettingsWindow(
        Window owner,
        AppMemoryStore memory,
        bool memoryEnabled,
        Shortcut dismiss,
        Action<bool>? onToggleEnabled = null)
    {
        _memory = memory;
        MemoryEnabled = memoryEnabled;

        Owner = owner;
        Title = "Memory";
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
        Height = Math.Min(600, SystemParameters.WorkArea.Height - 28);
        UseLayoutRounding = true;

        var layout = new DockPanel { LastChildFill = true };

        // Header
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        var titleRow = new DockPanel { LastChildFill = true, Background = Brushes.Transparent };
        var close = MakeButton("\uE8BB", "Close memory settings", "IconButton");
        close.Click += (_, _) => DialogResult = true;
        DockPanel.SetDock(close, Dock.Right);
        titleRow.Children.Add(close);
        var minBtn = MakeButton("\uE921", "Minimize memory settings", "IconButton");
        minBtn.Margin = new Thickness(0, 0, 2, 0);
        minBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        DockPanel.SetDock(minBtn, Dock.Right);
        titleRow.Children.Add(minBtn);
        titleRow.Children.Add(new TextBlock { Text = "Memory", FontWeight = FontWeights.SemiBold, FontSize = 22 });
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
            Text = "Context remembered across Chat and Computer Use. Stored only on this PC.",
            Style = Theme("MutedText"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0),
        });
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);

        // Footer
        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        _status = new TextBlock
        {
            Style = Theme("MutedText"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 6),
        };
        footer.Children.Add(_status);

        var actions = new DockPanel { LastChildFill = false };
        var clearAllBtn = MakeButton("Clear all", "Clear all persistent memory", "DangerButton");
        clearAllBtn.Click += (_, _) =>
        {
            if (AlertWindow.Present(this, "Clear all memory?",
                "Remove all saved facts, app preferences, and recent cross-app context from this PC?",
                "Clear all", "Cancel", details: null, dismiss: dismiss, cancellation: CancellationToken.None))
            {
                _memory.ClearAll();
                _editingId = null;
                Refresh();
                SetStatus("All memory cleared.");
            }
        };
        actions.Children.Add(clearAllBtn);

        var doneBtn = MakeButton("Done", "Close memory settings", "PrimaryButton");
        doneBtn.Click += (_, _) => DialogResult = true;
        DockPanel.SetDock(doneBtn, Dock.Right);
        actions.Children.Add(doneBtn);
        footer.Children.Add(actions);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);

        // Body
        var body = new StackPanel { Margin = new Thickness(0, 0, 4, 0) };

        var enabledCheck = new CheckBox
        {
            Content = new TextBlock
            {
                Text = "Use persistent memory across Chat & Computer Use",
                TextWrapping = TextWrapping.Wrap,
            },
            IsChecked = memoryEnabled,
            Margin = new Thickness(0, 0, 0, 2),
        };
        AutomationProperties.SetAutomationId(enabledCheck, "NothingMemoryEnabled");
        enabledCheck.Checked += (_, _) => { MemoryEnabled = true; onToggleEnabled?.Invoke(true); };
        enabledCheck.Unchecked += (_, _) => { MemoryEnabled = false; onToggleEnabled?.Invoke(false); };
        body.Children.Add(Card(enabledCheck));

        // Add row
        var addRow = new DockPanel { LastChildFill = true };
        var addBtn = MakeButton("Add", "Add memory", "PrimaryButton");
        addBtn.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(addBtn, Dock.Right);
        addRow.Children.Add(addBtn);

        _addBox = new TextBox
        {
            Style = Theme("FieldTextBox"),
            ToolTip = "Type a fact, detail, or preference (e.g. \"Prefer short answers\" or \"Full name: Alex\")",
        };
        AutomationProperties.SetName(_addBox, "New memory");
        AutomationProperties.SetAutomationId(_addBox, "NothingMemoryAddInput");
        addRow.Children.Add(_addBox);

        void CommitAdd()
        {
            string raw = _addBox.Text.Trim();
            if (raw.Length == 0) return;
            if (AppMemoryStore.ContainsSensitiveSecret(raw))
            {
                SetStatus("Passwords, API keys, and sensitive numbers are never stored in memory.");
                return;
            }
            if (!_memory.TryLearnFromMessage(raw, source: "user"))
                _memory.AddOrUpdateEntry(raw, "fact", "user");
            _addBox.Clear();
            SetStatus("Saved to memory.");
            Refresh();
        }
        addBtn.Click += (_, _) => CommitAdd();
        _addBox.KeyDown += (_, e) =>
        {
            if (Shortcuts.Pressed(ShortcutAction.SaveMemory, e))
            {
                e.Handled = true;
                CommitAdd();
            }
        };

        var addCardStack = new StackPanel();
        addCardStack.Children.Add(new TextBlock
        {
            Text = "Add a note or preference",
            FontWeight = FontWeights.SemiBold,
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 0, 6),
        });
        addCardStack.Children.Add(addRow);
        addCardStack.Children.Add(new TextBlock
        {
            Text = "Tip: Nothing also learns automatically when you say \"remember that…\", share your name/email, or prefer a desktop app.",
            Style = Theme("MutedText"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        });
        body.Children.Add(Card(addCardStack));

        // Saved memories
        _entriesPanel = new StackPanel();
        var entriesCard = new StackPanel();
        entriesCard.Children.Add(new TextBlock
        {
            Text = "Saved facts & preferences",
            FontWeight = FontWeights.SemiBold,
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 0, 6),
        });
        entriesCard.Children.Add(_entriesPanel);
        body.Children.Add(Card(entriesCard));

        // Recent cross-app context (collapsed by default so UI stays calm)
        _recentHeader = new TextBlock { Text = "Recent context", FontWeight = FontWeights.SemiBold, FontSize = 12.2 };
        _recentPanel = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        body.Children.Add(Card(new Expander
        {
            Header = _recentHeader,
            Content = _recentPanel,
            IsExpanded = false,
        }));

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
            if (_editingId is not null) return;
            if (dismiss.Matches(Shortcut.Pressed(args)))
            {
                args.Handled = true;
                DialogResult = true;
            }
        };

        Refresh();
    }

    private void Refresh()
    {
        _entriesPanel.Children.Clear();
        AppRoutingPreference[] appPrefs = _memory.ListAppPreferences();
        MemoryEntry[] entries = _memory.ListEntries();

        if (appPrefs.Length == 0 && entries.Length == 0)
        {
            _entriesPanel.Children.Add(new TextBlock
            {
                Text = "Nothing saved yet. Add a note above or just chat naturally.",
                Style = Theme("MutedText"),
                FontSize = 11.5,
                Margin = new Thickness(0, 2, 0, 2),
            });
        }

        foreach (AppRoutingPreference p in appPrefs)
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var del = MakeButton("Remove", $"Remove preference for {p.AppKey}", "ActionButton");
            del.MinHeight = 26;
            del.Padding = new Thickness(9, 2, 9, 2);
            del.Click += (_, _) => { _memory.ForgetAppPreference(p.AppKey); Refresh(); };
            DockPanel.SetDock(del, Dock.Right);
            row.Children.Add(del);

            var txt = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            txt.Children.Add(new TextBlock
            {
                Text = p.Mode.Equals("desktop", StringComparison.OrdinalIgnoreCase)
                    ? $"Always use {p.AppKey} desktop app"
                    : $"Prefer {p.AppKey} web",
                FontSize = 12,
                Foreground = Brush("Ink"),
                TextWrapping = TextWrapping.Wrap,
            });
            txt.Children.Add(new TextBlock
            {
                Text = "App preference",
                FontSize = 10.5,
                Foreground = Brush("Muted"),
            });
            row.Children.Add(txt);
            _entriesPanel.Children.Add(ItemBox(row));
        }

        foreach (MemoryEntry e in entries)
        {
            if (_editingId == e.Id)
            {
                var editRow = new DockPanel { LastChildFill = true };
                var save = MakeButton("Save", "Save edited memory", "PrimaryButton");
                save.MinHeight = 26;
                save.Padding = new Thickness(10, 2, 10, 2);
                save.Margin = new Thickness(6, 0, 0, 0);
                var cancel = MakeButton("Cancel", "Cancel edit", "ActionButton");
                cancel.MinHeight = 26;
                cancel.Padding = new Thickness(8, 2, 8, 2);
                cancel.Margin = new Thickness(4, 0, 0, 0);
                var editBox = new TextBox { Style = Theme("FieldTextBox"), Text = e.Text, MinHeight = 28 };
                DockPanel.SetDock(cancel, Dock.Right);
                DockPanel.SetDock(save, Dock.Right);
                editRow.Children.Add(cancel);
                editRow.Children.Add(save);
                editRow.Children.Add(editBox);

                void CommitEdit()
                {
                    if (!_memory.UpdateEntry(e.Id, editBox.Text))
                    {
                        SetStatus("Couldn't save (must be non-empty and free of secrets).");
                        return;
                    }
                    _editingId = null;
                    SetStatus("Memory updated.");
                    Refresh();
                }
                save.Click += (_, _) => CommitEdit();
                cancel.Click += (_, _) => { _editingId = null; Refresh(); };
                editBox.KeyDown += (_, args) =>
                {
                    if (Shortcuts.Pressed(ShortcutAction.SaveMemory, args)) { args.Handled = true; CommitEdit(); }
                    else if (Shortcuts.Pressed(ShortcutAction.Dismiss, args)) { args.Handled = true; _editingId = null; Refresh(); }
                };
                _entriesPanel.Children.Add(ItemBox(editRow));
                editBox.Loaded += (_, _) => { editBox.Focus(); editBox.CaretIndex = editBox.Text.Length; };
                continue;
            }

            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var btns = new StackPanel { Orientation = Orientation.Horizontal };
            var editBtn = MakeButton("Edit", $"Edit memory {e.Text}", "ActionButton");
            editBtn.MinHeight = 26;
            editBtn.Padding = new Thickness(9, 2, 9, 2);
            editBtn.Click += (_, _) => { _editingId = e.Id; Refresh(); };
            var delBtn = MakeButton("Delete", $"Delete memory {e.Text}", "ActionButton");
            delBtn.MinHeight = 26;
            delBtn.Padding = new Thickness(9, 2, 9, 2);
            delBtn.Margin = new Thickness(4, 0, 0, 0);
            delBtn.Click += (_, _) => { _memory.DeleteEntry(e.Id); Refresh(); };
            btns.Children.Add(editBtn);
            btns.Children.Add(delBtn);
            DockPanel.SetDock(btns, Dock.Right);
            row.Children.Add(btns);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            info.Children.Add(new TextBlock
            {
                Text = e.Text,
                FontSize = 12,
                Foreground = Brush("Ink"),
                TextWrapping = TextWrapping.Wrap,
            });
            string meta = e.Source switch
            {
                "migrated-profile" => "Migrated from old Profile",
                "chat" => "Learned from Chat",
                "computer-use" => "Learned from Computer Use",
                _ => "Saved by you",
            };
            info.Children.Add(new TextBlock { Text = meta, FontSize = 10.5, Foreground = Brush("Muted") });
            row.Children.Add(info);
            _entriesPanel.Children.Add(ItemBox(row));
        }

        // Recent cross-app turns
        _recentPanel.Children.Clear();
        RecentMemoryTurn[] recent = _memory.ListRecentTurns(48);
        _recentHeader.Text = recent.Length > 0 ? $"Recent context ({recent.Length})" : "Recent context";
        if (recent.Length == 0)
        {
            _recentPanel.Children.Add(new TextBlock
            {
                Text = "No recent Chat or Computer Use activity in the last 48 hours.",
                Style = Theme("MutedText"),
                FontSize = 11.2,
            });
            return;
        }
        var clearRecent = MakeButton("Clear recent", "Clear recent activity context", "ActionButton");
        clearRecent.HorizontalAlignment = HorizontalAlignment.Left;
        clearRecent.MinHeight = 26;
        clearRecent.Margin = new Thickness(0, 0, 0, 6);
        clearRecent.Click += (_, _) => { _memory.ClearRecentTurns(); Refresh(); SetStatus("Recent context cleared."); };
        _recentPanel.Children.Add(clearRecent);

        foreach (RecentMemoryTurn t in recent.Take(12))
        {
            string sourceTag = t.Source == "chat" ? "Chat" : $"Computer Use · {t.App}";
            _recentPanel.Children.Add(ItemBox(new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = t.Goal, FontSize = 11.6, Foreground = Brush("Ink"), TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = $"{sourceTag} · {t.Outcome}", FontSize = 10.5, Foreground = Brush("Muted"), TextTrimming = TextTrimming.CharacterEllipsis },
                },
            }));
        }
    }

    private Border ItemBox(UIElement child) => new()
    {
        Background = Brush("Raised"),
        BorderBrush = new SolidColorBrush(Color.FromRgb(0x30, 0x30, 0x36)),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(7),
        Padding = new Thickness(10, 7, 10, 7),
        Margin = new Thickness(0, 0, 0, 5),
        Child = child,
    };

    private Border Card(UIElement child) => new()
    {
        Background = Brush("Panel"),
        BorderBrush = Brush("Line"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(13, 11, 13, 11),
        Margin = new Thickness(0, 0, 0, 9),
        Child = child,
    };

    private void SetStatus(string msg)
    {
        _status.Text = msg;
        _status.Visibility = Visibility.Visible;
    }

    private Button MakeButton(string content, string label, string style)
    {
        var button = new Button { Content = content, Style = Theme(style) };
        if (style == "ActionButton") button.BorderBrush = Brush("Line");
        AutomationProperties.SetName(button, label);
        return button;
    }

    private Style Theme(string name) => (Style)FindResource(name);
    private Brush Brush(string name) => (Brush)FindResource(name);
}
