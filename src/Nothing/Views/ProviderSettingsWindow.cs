using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Nothing;

internal sealed class ProviderSettingsWindow : Window
{
    private readonly List<ProviderConfig> _items;
    private readonly Dictionary<string, string?> _pendingKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ListBox _list;
    private readonly ComboBox _presetCombo;
    private readonly TextBox _nameBox;
    private readonly ComboBox _endpointTypeCombo;
    private readonly TextBox _urlBox;
    private readonly TextBox _modelBox;
    private readonly Button _fetchModelsBtn;
    private readonly PasswordBox _keyBox;
    private readonly TextBlock _keyStatus;
    private readonly Button _clearKeyBtn;
    private readonly TextBox _keyPoolBox;
    private readonly TextBox _fallbackModelBox;
    private readonly ComboBox _thinkingCombo;
    private readonly TextBox _contextBox;
    private readonly CheckBox _visionCheck;
    private readonly CheckBox _toolsCheck;
    private readonly CheckBox _summaryCheck;
    private readonly CheckBox _enabledCheck;
    private readonly TextBlock _emptyHint;
    private readonly TextBlock _status;
    private readonly Button _addBtn;
    private readonly Button _duplicateBtn;
    private readonly Button _testBtn;
    private readonly Button _deleteBtn;
    private readonly StackPanel _editorPanel;
    private readonly ScrollViewer _rightScroll;
    private readonly RemoteProviderClient _tester = new();
    private readonly CancellationTokenSource _closed = new();
    private int _selectedIndex = -1;
    private bool _loadingFields;

    public ProviderConfig[] Providers { get; private set; }

    public ProviderSettingsWindow(Window owner, ProviderConfig[]? current, Shortcut dismiss)
    {
        _items = current is { Length: > 0 } ? current.ToList() : [];
        Providers = _items.ToArray();

        Owner = owner;
        Title = "AI Models & Providers";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanMinimize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Foreground = Brush("Ink");
        FontFamily = (FontFamily)FindResource("UiFont");
        ShowInTaskbar = true;
        Topmost = false;
        Width = Math.Min(780, SystemParameters.WorkArea.Width - 28);
        Height = Math.Min(650, SystemParameters.WorkArea.Height - 28);
        UseLayoutRounding = true;

        var layout = new DockPanel { LastChildFill = true };

        // Header
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        var titleRow = new DockPanel { LastChildFill = true, Background = Brushes.Transparent };
        var close = MakeButton("\uE8BB", "Close AI providers", "IconButton");
        close.Click += (_, _) => DialogResult = false;
        DockPanel.SetDock(close, Dock.Right);
        titleRow.Children.Add(close);
        var minBtn = MakeButton("\uE921", "Minimize AI providers", "IconButton");
        minBtn.Margin = new Thickness(0, 0, 2, 0);
        minBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        DockPanel.SetDock(minBtn, Dock.Right);
        titleRow.Children.Add(minBtn);
        titleRow.Children.Add(new TextBlock { Text = Title, FontWeight = FontWeights.SemiBold, FontSize = 22 });
        titleRow.MouseLeftButtonDown += (_, args) => { if (args.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch (InvalidOperationException) { } } };
        header.Children.Add(titleRow);
        header.Children.Add(new TextBlock
        {
            Text = "Add, edit, duplicate, or remove cloud and local AI providers (OpenAI, Claude, Gemini, OpenRouter, Groq, DeepSeek, Mistral, xAI, Ollama, LM Studio, or custom). Keys are encrypted locally. To sign in with your ChatGPT subscription directly, open Settings → Computer Use.",
            Style = Theme("MutedText"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
        });
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);

        // Footer
        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        _status = new TextBlock
        {
            Foreground = Brush("Secondary"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 8),
        };
        AutomationProperties.SetAutomationId(_status, "NothingProviderStatus");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        footer.Children.Add(_status);

        var actions = new DockPanel { LastChildFill = false };
        _testBtn = MakeButton("Test", "Test provider connection", "ActionButton");
        _testBtn.Click += async (_, _) => await TestSelectedAsync();
        actions.Children.Add(_testBtn);

        _duplicateBtn = MakeButton("Duplicate", "Duplicate provider to add another model or combo", "ActionButton");
        _duplicateBtn.Margin = new Thickness(6, 0, 0, 0);
        _duplicateBtn.ToolTip = "Clone this endpoint so you can configure another model in one click";
        _duplicateBtn.Click += (_, _) => DuplicateSelected();
        actions.Children.Add(_duplicateBtn);

        _deleteBtn = MakeButton("Delete", "Delete provider", "DangerButton");
        _deleteBtn.Margin = new Thickness(6, 0, 0, 0);
        _deleteBtn.Click += (_, _) => DeleteSelected();
        actions.Children.Add(_deleteBtn);

        var saveBtn = MakeButton("Save", "Save AI providers", "PrimaryButton");
        saveBtn.Click += (_, _) => SaveAndClose();
        DockPanel.SetDock(saveBtn, Dock.Right);
        actions.Children.Add(saveBtn);

        var cancelBtn = MakeButton("Cancel", "Cancel provider changes", "ActionButton");
        cancelBtn.Margin = new Thickness(0, 0, 5, 0);
        cancelBtn.Click += (_, _) => DialogResult = false;
        DockPanel.SetDock(cancelBtn, Dock.Right);
        actions.Children.Add(cancelBtn);

        footer.Children.Add(actions);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);

        // Main Split Grid
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left Sidebar
        var left = new DockPanel { LastChildFill = true };
        var addRow = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        _addBtn = MakeButton("+ Add model / provider ▾", "Add AI provider", "PrimaryButton");
        _addBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
        _addBtn.Click += (_, _) => OpenAddProviderMenu();
        addRow.Children.Add(_addBtn);
        DockPanel.SetDock(addRow, Dock.Bottom);
        left.Children.Add(addRow);

        _list = new ListBox { Style = Theme("FieldListBox") };
        AutomationProperties.SetName(_list, "Configured AI providers");
        _list.KeyDown += (_, e) =>
        {
            if (Shortcuts.Pressed(ShortcutAction.DeleteProvider, e) && _selectedIndex >= 0)
            {
                e.Handled = true;
                DeleteSelected();
            }
        };
        _list.SelectionChanged += (_, _) =>
        {
            if (_loadingFields) return;
            CommitCurrentFields();
            LoadSelected(_list.SelectedIndex);
        };
        left.Children.Add(_list);
        Grid.SetColumn(left, 0);
        body.Children.Add(left);

        // Right Pane: empty state + editor
        var rightHost = new Grid();
        _emptyHint = new TextBlock
        {
            Text = "No AI providers configured yet.\n\nClick \"+ Add provider ▾\" on the left to choose OpenAI, Anthropic Claude, Google Gemini, OpenRouter, Groq, DeepSeek, Mistral, xAI, Ollama, LM Studio, or any custom endpoint.",
            Style = Theme("MutedText"),
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(24),
            Visibility = Visibility.Collapsed,
        };
        rightHost.Children.Add(_emptyHint);

        _editorPanel = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };

        _nameBox = MakeTextBox("Display name", "NothingProviderName");
        _modelBox = MakeTextBox("Model ID (e.g. gpt-4.1-mini, claude-sonnet-4-5, gemini-2.5-flash)", "NothingProviderModel");
        _fetchModelsBtn = MakeButton("Fetch", "Fetch available models from endpoint", "ActionButton");
        _fetchModelsBtn.Margin = new Thickness(6, 0, 0, 0);
        _fetchModelsBtn.ToolTip = "Fetch available model IDs from this provider endpoint";
        _fetchModelsBtn.Click += async (_, _) => await FetchModelsForSelectedAsync();
        var modelRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_fetchModelsBtn, Dock.Right);
        modelRow.Children.Add(_fetchModelsBtn);
        modelRow.Children.Add(_modelBox);
        _editorPanel.Children.Add(Row(Labeled("Display name", _nameBox), Labeled("Model ID", modelRow)));

        _urlBox = MakeTextBox("Endpoint URL", "NothingProviderUrl");
        _urlBox.TextChanged += (_, _) =>
        {
            if (_loadingFields || _selectedIndex < 0 || _selectedIndex >= _items.Count) return;
            UpdateKeyStatus(CurrentDraftProvider());
        };
        _editorPanel.Children.Add(Labeled("Endpoint URL", _urlBox));

        // API Key row
        _keyBox = new PasswordBox { Style = Theme("FieldPassword") };
        AutomationProperties.SetName(_keyBox, "API key");
        AutomationProperties.SetAutomationId(_keyBox, "NothingProviderApiKey");
        _clearKeyBtn = MakeButton("Clear key", "Clear saved API key", "ActionButton");
        _clearKeyBtn.Margin = new Thickness(6, 0, 0, 0);
        _clearKeyBtn.Click += (_, _) =>
        {
            if (_selectedIndex < 0 || _selectedIndex >= _items.Count) return;
            ProviderConfig cur = _items[_selectedIndex];
            _items[_selectedIndex] = cur with { ProtectedApiKey = null };
            _pendingKeys[cur.Id] = "";
            _keyBox.Clear();
            UpdateKeyStatus(_items[_selectedIndex]);
            RefreshList();
        };
        var keyRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_clearKeyBtn, Dock.Right);
        keyRow.Children.Add(_clearKeyBtn);
        keyRow.Children.Add(_keyBox);
        _keyStatus = new TextBlock { Style = Theme("MutedText"), FontSize = 11, Margin = new Thickness(0, 3, 0, 0) };
        var keyWrap = new StackPanel { Children = { keyRow, _keyStatus } };
        _editorPanel.Children.Add(Labeled("API key (optional for localhost; encrypted when saved)", keyWrap));

        _enabledCheck = MakeCheck("Enabled (show in model switcher)", "NothingProviderEnabled");
        _editorPanel.Children.Add(_enabledCheck);

        // Advanced options neatly collapsed so setup stays effortless
        var advanced = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        _presetCombo = new ComboBox
        {
            Style = Theme("FieldCombo"),
            ItemsSource = ProviderPresets.All
                .Where(p => p.EndpointType != ProviderEndpointType.ChatGptSubscription)
                .Select(p => new Option<ProviderPreset>(p, p.Label)).ToArray(),
        };
        AutomationProperties.SetName(_presetCombo, "Provider preset");
        var applyPresetBtn = MakeButton("Apply template", "Apply selected preset", "ActionButton");
        applyPresetBtn.Margin = new Thickness(6, 0, 0, 0);
        applyPresetBtn.Click += (_, _) => ApplySelectedPreset();
        var presetRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(applyPresetBtn, Dock.Right);
        presetRow.Children.Add(applyPresetBtn);
        presetRow.Children.Add(_presetCombo);
        advanced.Children.Add(Labeled("Switch template", presetRow));

        _endpointTypeCombo = new ComboBox
        {
            Style = Theme("FieldCombo"),
            ItemsSource = Enum.GetValues<ProviderEndpointType>()
                .Select(t => new Option<ProviderEndpointType>(t, ProviderPresets.EndpointLabel(t))).ToArray(),
        };
        AutomationProperties.SetName(_endpointTypeCombo, "Endpoint type");
        _endpointTypeCombo.SelectionChanged += (_, _) =>
        {
            if (_loadingFields) return;
            RefreshThinkingDropdown(CurrentDraftProvider(), null);
        };
        _thinkingCombo = new ComboBox { Style = Theme("FieldCombo") };
        AutomationProperties.SetName(_thinkingCombo, "Default thinking level");
        AutomationProperties.SetAutomationId(_thinkingCombo, "NothingProviderThinking");
        advanced.Children.Add(Row(Labeled("Endpoint type", _endpointTypeCombo), Labeled("Default thinking level", _thinkingCombo)));

        _contextBox = MakeTextBox("Context limit", "NothingProviderContext");
        _fallbackModelBox = MakeTextBox("Optional fallback model ID on 429/quota", "NothingProviderFallbackModel");
        advanced.Children.Add(Row(Labeled("Context limit (tokens)", _contextBox), Labeled("Fallback model (optional)", _fallbackModelBox)));

        _keyPoolBox = MakeTextBox("Extra API keys (one per line, DPAPI-encrypted on Save)", "NothingProviderKeyPool");
        _keyPoolBox.AcceptsReturn = true;
        _keyPoolBox.MinHeight = 52;
        _keyPoolBox.TextWrapping = TextWrapping.NoWrap;
        _keyPoolBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        advanced.Children.Add(Labeled("Extra key pool (round-robin + 429 cooldown; leave blank to keep existing)", _keyPoolBox));

        _visionCheck = MakeCheck("Supports vision / image attachments", "NothingProviderVision");
        _toolsCheck = MakeCheck("Supports tool calling", "NothingProviderTools");
        _summaryCheck = MakeCheck("Request reasoning summary (if supported)", "NothingProviderSummary");
        advanced.Children.Add(Row(_visionCheck, _toolsCheck));
        advanced.Children.Add(_summaryCheck);

        _editorPanel.Children.Add(new Expander
        {
            Header = "Advanced options",
            Foreground = Brush("Secondary"),
            Content = advanced,
            Margin = new Thickness(0, 6, 0, 0),
        });

        _rightScroll = new ScrollViewer { Content = _editorPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        rightHost.Children.Add(_rightScroll);
        Grid.SetColumn(rightHost, 2);
        body.Children.Add(rightHost);
        layout.Children.Add(body);

        Content = new Border
        {
            Child = layout,
            Background = Brush("Frame"),
            BorderBrush = Brush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13),
            Padding = new Thickness(17, 15, 17, 15),
        };

        PreviewKeyDown += (_, args) =>
        {
            if (_presetCombo.IsDropDownOpen || _endpointTypeCombo.IsDropDownOpen || _thinkingCombo.IsDropDownOpen) return;
            if (dismiss.Matches(Shortcut.Pressed(args)))
            {
                args.Handled = true;
                DialogResult = false;
            }
        };
        Closed += (_, _) =>
        {
            _closed.Cancel();
            _closed.Dispose();
            _tester.Dispose();
        };

        _presetCombo.SelectedIndex = 0;
        RefreshList();
        if (_items.Count > 0)
        {
            _list.SelectedIndex = 0;
            LoadSelected(0);
        }
        else
        {
            LoadSelected(-1);
        }
    }

    private void OpenAddProviderMenu()
    {
        var menu = new ContextMenu { PlacementTarget = _addBtn, Placement = PlacementMode.Top, MinWidth = 240 };
        foreach (ProviderPreset preset in ProviderPresets.All.Where(p => p.EndpointType != ProviderEndpointType.ChatGptSubscription))
        {
            ProviderPreset chosen = preset;
            var item = new MenuItem { Header = preset.Label };
            item.Click += (_, _) => AddProviderFromPreset(chosen);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void RefreshList()
    {
        int prev = _selectedIndex;
        _loadingFields = true;
        _list.Items.Clear();
        foreach (ProviderConfig p in _items)
        {
            string badge = p.IsConfigured ? "●" : "○";
            string statusNote = p.IsConfigured ? ProviderPresets.ThinkingLabel(p.DefaultThinking)
                : p.MissingReason == "Disabled" ? "Disabled" : $"Needs {p.MissingReason}";
            string modelPart = string.IsNullOrWhiteSpace(p.Model) ? "(pick model)" : p.Model;
            var sp = new StackPanel { Margin = new Thickness(4, 3, 4, 3) };
            sp.Children.Add(new TextBlock
            {
                Text = $"{badge} {p.Name}",
                FontWeight = FontWeights.SemiBold,
                FontSize = 12.5,
                Foreground = p.IsConfigured ? Brush("Ink") : Brush("Secondary"),
            });
            sp.Children.Add(new TextBlock { Text = $"{modelPart} · {statusNote}", FontSize = 10.5, Foreground = Brush("Muted") });
            _list.Items.Add(sp);
        }
        _loadingFields = false;
        if (prev >= 0 && prev < _items.Count) _list.SelectedIndex = prev;
    }

    private void LoadSelected(int index)
    {
        _selectedIndex = index;
        bool has = index >= 0 && index < _items.Count;
        _editorPanel.IsEnabled = has;
        _rightScroll.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        _emptyHint.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        _testBtn.IsEnabled = has;
        _duplicateBtn.IsEnabled = has;
        _deleteBtn.IsEnabled = has;
        if (!has) return;

        ProviderConfig p = _items[index];
        _loadingFields = true;
        _nameBox.Text = p.Name;
        _modelBox.Text = p.Model;
        _urlBox.Text = p.EndpointUrl;
        _contextBox.Text = p.ContextLimit.ToString(CultureInfo.InvariantCulture);
        _fallbackModelBox.Text = p.FallbackModel ?? "";
        _keyPoolBox.Clear();
        _enabledCheck.IsChecked = p.Enabled;
        _visionCheck.IsChecked = p.SupportsVision;
        _toolsCheck.IsChecked = p.SupportsTools;
        _summaryCheck.IsChecked = p.SendReasoningSummary;
        _keyBox.Clear();
        _endpointTypeCombo.SelectedItem = _endpointTypeCombo.Items.OfType<Option<ProviderEndpointType>>()
            .FirstOrDefault(o => o.Value == p.EndpointType);
        RefreshThinkingDropdown(p, p.DefaultThinking);
        UpdateKeyStatus(p);
        _loadingFields = false;
        SetStatus(null, false);
    }

    private void RefreshThinkingDropdown(ProviderConfig draft, ThinkingLevel? preferred)
    {
        ThinkingLevel[] levels = ProviderPresets.SupportedThinkingLevels(draft);
        _thinkingCombo.ItemsSource = levels.Select(l => new Option<ThinkingLevel>(l, l switch
        {
            ThinkingLevel.Instant => "Instant (fastest)",
            ThinkingLevel.Low => "Low",
            ThinkingLevel.Medium => "Medium (balanced)",
            ThinkingLevel.High => "High (deep reasoning)",
            ThinkingLevel.XHigh => "XHigh (maximum)",
            _ => "Off",
        })).ToArray();
        ThinkingLevel target = preferred.HasValue && levels.Contains(preferred.Value)
            ? preferred.Value
            : levels.Contains(draft.DefaultThinking) ? draft.DefaultThinking : levels[0];
        _thinkingCombo.SelectedItem = _thinkingCombo.Items.OfType<Option<ThinkingLevel>>()
            .FirstOrDefault(o => o.Value == target) ?? _thinkingCombo.Items[0];
    }

    private void CommitCurrentFields()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _items.Count) return;
        ProviderConfig cur = _items[_selectedIndex];
        string? typedKey = _keyBox.Password;
        if (!string.IsNullOrEmpty(typedKey))
            _pendingKeys[cur.Id] = typedKey;

        string? nextProtected = cur.ProtectedApiKey;
        if (_pendingKeys.TryGetValue(cur.Id, out string? pending))
            nextProtected = string.IsNullOrWhiteSpace(pending) ? null : ProviderSecrets.Protect(pending);

        string[]? nextPool = cur.ProtectedApiKeys;
        string poolRaw = _keyPoolBox.Text.Trim();
        if (!string.IsNullOrEmpty(poolRaw))
        {
            nextPool = poolRaw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(k => k.Length > 0)
                .Select(ProviderSecrets.Protect)
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Cast<string>()
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
        string? fallbackModel = string.IsNullOrWhiteSpace(_fallbackModelBox.Text) ? null : _fallbackModelBox.Text.Trim();

        int ctx = int.TryParse(_contextBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int c)
            ? Math.Clamp(c, 4096, 2_000_000) : cur.ContextLimit;
        ProviderEndpointType ep = (_endpointTypeCombo.SelectedItem as Option<ProviderEndpointType>)?.Value ?? cur.EndpointType;
        ThinkingLevel th = (_thinkingCombo.SelectedItem as Option<ThinkingLevel>)?.Value ?? cur.DefaultThinking;

        _items[_selectedIndex] = cur with
        {
            Name = string.IsNullOrWhiteSpace(_nameBox.Text) ? "Provider" : _nameBox.Text.Trim(),
            Model = _modelBox.Text.Trim(),
            EndpointType = ep,
            EndpointUrl = _urlBox.Text.Trim(),
            ContextLimit = ctx,
            DefaultThinking = th,
            Enabled = _enabledCheck.IsChecked == true,
            SupportsVision = _visionCheck.IsChecked == true,
            SupportsTools = _toolsCheck.IsChecked == true,
            SendReasoningSummary = _summaryCheck.IsChecked == true,
            ProtectedApiKey = nextProtected,
            ProtectedApiKeys = nextPool,
            FallbackModel = fallbackModel,
        };
    }

    private ProviderConfig CurrentDraftProvider()
    {
        ProviderConfig baseCfg = _selectedIndex >= 0 && _selectedIndex < _items.Count
            ? _items[_selectedIndex]
            : ProviderPresets.CreateFromPreset(ProviderPresets.All[0]);
        ProviderEndpointType ep = (_endpointTypeCombo.SelectedItem as Option<ProviderEndpointType>)?.Value ?? baseCfg.EndpointType;
        return baseCfg with { Name = _nameBox.Text.Trim(), Model = _modelBox.Text.Trim(), EndpointType = ep, EndpointUrl = _urlBox.Text.Trim() };
    }

    private void ApplySelectedPreset()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _items.Count) return;
        if (_presetCombo.SelectedItem is not Option<ProviderPreset> opt) return;
        ProviderConfig cur = _items[_selectedIndex];
        ProviderPreset p = opt.Value;
        _items[_selectedIndex] = cur with
        {
            Name = p.Label.Split('(')[0].Trim(),
            EndpointType = p.EndpointType,
            EndpointUrl = p.EndpointUrl,
            Model = p.DefaultModel,
            SupportsVision = p.SupportsVision,
            SupportsTools = p.SupportsTools,
            ContextLimit = p.ContextLimit,
            DefaultThinking = p.DefaultThinking,
            SendReasoningSummary = p.SendReasoningSummary,
        };
        LoadSelected(_selectedIndex);
        RefreshList();
    }

    private void AddProviderFromPreset(ProviderPreset preset)
    {
        CommitCurrentFields();
        ProviderConfig next = ProviderPresets.CreateFromPreset(preset);
        _items.Add(next);
        _selectedIndex = _items.Count - 1;
        RefreshList();
        _list.SelectedIndex = _selectedIndex;
        LoadSelected(_selectedIndex);
        if (next.RequiresApiKey) _keyBox.Focus();
        else _modelBox.Focus();
        SetStatus(next.RequiresApiKey
            ? $"Added {next.Name}. Paste your API key, then click Fetch (optional) or Test connection."
            : $"Added {next.Name}. Click Fetch to pick a running local model, or enter the model ID.", isError: false);
    }

    private void DuplicateSelected()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _items.Count) return;
        CommitCurrentFields();
        ProviderConfig src = _items[_selectedIndex];
        string newId = $"{src.Id.Split('-')[0]}-{Guid.NewGuid().ToString("N")[..6]}";
        ProviderConfig clone = src with
        {
            Id = newId,
            Name = $"{src.Name} (copy)",
        };
        if (_pendingKeys.TryGetValue(src.Id, out string? pending))
            _pendingKeys[newId] = pending;
        _items.Insert(_selectedIndex + 1, clone);
        _selectedIndex++;
        RefreshList();
        _list.SelectedIndex = _selectedIndex;
        LoadSelected(_selectedIndex);
        _modelBox.Focus();
        _modelBox.SelectAll();
        SetStatus($"Duplicated {src.Name}. Change the Model ID or combo name, then Save.", isError: false);
    }

    private void DeleteSelected()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _items.Count) return;
        string removedId = _items[_selectedIndex].Id;
        _pendingKeys.Remove(removedId);
        _items.RemoveAt(_selectedIndex);
        _selectedIndex = Math.Min(_selectedIndex, _items.Count - 1);
        RefreshList();
        if (_selectedIndex >= 0) { _list.SelectedIndex = _selectedIndex; LoadSelected(_selectedIndex); }
        else LoadSelected(-1);
    }

    private async Task FetchModelsForSelectedAsync()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _items.Count) return;
        CommitCurrentFields();
        ProviderConfig p = _items[_selectedIndex];
        string key = _pendingKeys.TryGetValue(p.Id, out string? pending) && pending is not null
            ? pending
            : ProviderSecrets.Unprotect(p.ProtectedApiKey);

        _fetchModelsBtn.IsEnabled = false;
        SetStatus($"Fetching models from {p.Name}…", isError: false);
        try
        {
            var (ok, models, err) = await _tester.ListModelsAsync(p, key, _closed.Token);
            if (!ok || models.Length == 0)
            {
                SetStatus(err ?? "No models returned.", isError: true);
                return;
            }
            SetStatus($"Found {models.Length} model(s). Choose one from the list.", isError: false);
            var menu = new ContextMenu { PlacementTarget = _fetchModelsBtn, Placement = PlacementMode.Bottom, MaxHeight = 360 };
            foreach (string m in models.Take(80))
            {
                string choice = m;
                var item = new MenuItem { Header = choice };
                item.Click += (_, _) =>
                {
                    _modelBox.Text = choice;
                    CommitCurrentFields();
                    RefreshList();
                };
                menu.Items.Add(item);
            }
            if (models.Length > 80)
                menu.Items.Add(new MenuItem { Header = $"…and {models.Length - 80} more (type to filter manually)", IsEnabled = false });
            menu.IsOpen = true;
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (!_closed.IsCancellationRequested) _fetchModelsBtn.IsEnabled = true;
        }
    }

    private async Task TestSelectedAsync()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _items.Count) return;
        CommitCurrentFields();
        ProviderConfig p = _items[_selectedIndex];
        if (ProviderUrls.Validate(p.EndpointUrl) is { } urlErr)
        {
            SetStatus(urlErr, isError: true);
            return;
        }
        string key = _pendingKeys.TryGetValue(p.Id, out string? pending) && pending is not null
            ? pending
            : ProviderSecrets.Unprotect(p.ProtectedApiKey);

        _testBtn.IsEnabled = false;
        SetStatus($"Testing {p.Name} ({p.Model}, thinking={ProviderPresets.ThinkingLabel(p.DefaultThinking)})…", isError: false);
        try
        {
            var (ok, msg, _) = await _tester.TestConnectionAsync(p, key, p.DefaultThinking, _closed.Token);
            SetStatus(msg, isError: !ok);
            RefreshList();
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (!_closed.IsCancellationRequested) _testBtn.IsEnabled = true;
        }
    }

    private void SaveAndClose()
    {
        CommitCurrentFields();
        foreach (ProviderConfig p in _items)
        {
            if (!p.Enabled) continue;
            if (ProviderUrls.Validate(p.EndpointUrl) is { } urlErr)
            {
                SetStatus($"{p.Name}: {urlErr}", isError: true);
                return;
            }
            if (string.IsNullOrWhiteSpace(p.Model))
            {
                SetStatus($"{p.Name}: Enter a model ID (for example: gpt-4.1-mini or click Fetch).", isError: true);
                return;
            }
        }
        Providers = _items.ToArray();
        DialogResult = true;
    }

    private void UpdateKeyStatus(ProviderConfig p)
    {
        string mask = ProviderSecrets.MaskKey(p.ProtectedApiKey);
        int poolCount = p.ProtectedApiKeys?.Count(k => !string.IsNullOrWhiteSpace(k)) ?? 0;
        string poolSuffix = poolCount > 0 ? $" + {poolCount} pool key(s)" : "";
        if (mask.Length > 0)
        {
            _keyStatus.Text = $"Saved key: {mask}{poolSuffix} (encrypted)";
            _clearKeyBtn.IsEnabled = true;
        }
        else if (poolCount > 0)
        {
            _keyStatus.Text = $"{poolCount} pool key(s) saved (encrypted)";
            _clearKeyBtn.IsEnabled = true;
        }
        else if (!p.RequiresApiKey)
        {
            _keyStatus.Text = "Optional for localhost endpoints.";
            _clearKeyBtn.IsEnabled = false;
        }
        else
        {
            _keyStatus.Text = "No API key saved yet.";
            _clearKeyBtn.IsEnabled = false;
        }
    }

    private void SetStatus(string? msg, bool isError)
    {
        _status.Text = msg ?? "";
        _status.Foreground = Brush(isError ? "Warning" : "Secondary");
        _status.Visibility = string.IsNullOrEmpty(msg) ? Visibility.Collapsed : Visibility.Visible;
    }

    private TextBox MakeTextBox(string label, string autoId)
    {
        var box = new TextBox { Style = Theme("FieldTextBox") };
        AutomationProperties.SetName(box, label);
        AutomationProperties.SetAutomationId(box, autoId);
        return box;
    }

    private CheckBox MakeCheck(string label, string autoId)
    {
        var check = new CheckBox
        {
            Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
            Foreground = Brush("Ink"),
            Margin = new Thickness(0, 2, 0, 6),
        };
        AutomationProperties.SetAutomationId(check, autoId);
        return check;
    }

    private FrameworkElement Labeled(string label, FrameworkElement control) => new StackPanel
    {
        Margin = new Thickness(0, 0, 0, 9),
        Children =
        {
            new TextBlock { Text = label, Foreground = Brush("Secondary"), FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4) },
            control,
        },
    };

    private static Grid Row(FrameworkElement left, FrameworkElement right)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        left.Margin = new Thickness(0, 0, 6, 9);
        right.Margin = new Thickness(6, 0, 0, 9);
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        g.Children.Add(left);
        g.Children.Add(right);
        return g;
    }

    private Button MakeButton(string content, string label, string style)
    {
        var button = new Button { Content = content, Style = Theme(style), BorderBrush = Brush("Line") };
        AutomationProperties.SetName(button, label);
        return button;
    }

    private Style Theme(string name) => (Style)FindResource(name);
    private Brush Brush(string name) => (Brush)FindResource(name);
    private sealed record Option<T>(T Value, string Label) { public override string ToString() => Label; }
}
