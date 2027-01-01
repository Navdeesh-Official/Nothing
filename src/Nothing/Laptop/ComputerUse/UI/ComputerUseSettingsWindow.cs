using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Nothing.ComputerUse;

internal sealed class ComputerUseSettingsWindow : Window
{
    private readonly Button _cloudModeBtn;
    private readonly Button _localModeBtn;
    private readonly Button _localSmartBtn;
    private readonly Button _localFastBtn;
    private readonly StackPanel _localControlsPanel;
    private readonly ComboBox _speedCombo;
    private readonly ComboBox _whisperCombo;
    private readonly ComboBox _callVoiceCombo;
    private readonly ComboBox _micCombo;
    private readonly CheckBox _guidedOnlyCheck;
    private readonly Button _secSmartBtn;
    private readonly Button _secAskingBtn;
    private readonly Button _secTurboBtn;
    private readonly TextBlock _securityHint;
    private readonly ComboBox _postureCombo;
    private readonly CheckBox _blackoutCheck;
    private readonly CheckBox _backgroundModeCheck;
    private readonly CheckBox _bargeInCheck;
    private readonly CheckBox _showLiveTextCheck;
    private readonly CheckBox _continuousVoiceCheck;
    private readonly CheckBox _voiceReplyCheck;
    private readonly CheckBox _hideCapsuleCheck;
    private readonly CheckBox _ocrCheck;
    private readonly CheckBox _cdpCheck;
    private readonly CheckBox _autoCdpCheck;
    private readonly CheckBox _webcamCheck;
    private readonly CheckBox _realtimeVoiceCheck;
    private readonly ComboBox _realtimeProviderCombo;
    private readonly CheckBox _cuMcpCheck;
    private readonly TextBox _doctorOutputBox;
    private readonly Button _runDoctorBtn;
    private readonly ComboBox _labelAnchorCombo;
    private readonly TextBox _customInstructionsBox;
    private readonly TextBox _maxStepsBox;
    private readonly TextBox _mcpConfigBox;
    private readonly StackPanel _routinesPanel;
    private readonly StackPanel _skillsPanel;
    private readonly TextBlock _hint;
    private readonly TextBlock _endpointStatus;
    private readonly Button _testEndpointBtn;
    private readonly StackPanel _cloudControlsPanel;
    private readonly StackPanel _signedOutRow;
    private readonly StackPanel _signedInControls;
    private readonly Button _connectChatGptBtn;
    private readonly Button _importCodexBtn;
    private readonly Button _signOutChatGptBtn;
    private readonly ComboBox _cloudModelCombo;
    private readonly Button _refreshModelsBtn;
    private readonly ComboBox _cloudThinkingCombo;
    private readonly TextBlock _error;

    private readonly ModelSlot[] _allAvailableModels;
    private readonly ChatGptSubscriptionAuth? _chatGptAuth;
    private string _executionMode;
    private string _localProfile;
    private SecurityLevel _securityLevel;
    private bool _loadingCloudControls;
    private bool _isSigningIn;
    private bool _isClosed;
    private ChatGptModelInfo[] _loadedModelInfos = [];
    private CancellationTokenSource? _signInCts;
    private CancellationTokenSource? _testCts;

    private readonly RoutineStore? _routines;
    private readonly McpConnectorClient? _mcpClient;
    private readonly SkillCompiler? _skills;
    private readonly Action<RoutineDefinition>? _runRoutine;
    private readonly Action? _openMemory;
    private readonly Func<LocalAccessSettings>? _getLocalAccess;
    private readonly Func<bool, string?, Task<string?>>? _saveCuMcp;
    private readonly RemoteProviderClient _tester = new();

    public ComputerUseSettings Settings { get; private set; }

    public ComputerUseSettingsWindow(
        Window owner,
        ComputerUseSettings current,
        ModelSlot[] availableModels,
        Shortcut dismiss,
        RoutineStore? routines = null,
        Action<RoutineDefinition>? runRoutine = null,
        string? hotkeySummary = null,
        Action? openShortcutSettings = null,
        McpConnectorClient? mcpClient = null,
        Func<Window, ModelSlot[]?>? editModelsModal = null,
        Action? openProvidersFallback = null,
        SkillCompiler? skills = null,
        Action? openMemory = null,
        ChatGptSubscriptionAuth? chatGptAuth = null,
        Func<LocalAccessSettings>? getLocalAccess = null,
        Func<bool, string?, Task<string?>>? saveCuMcp = null)
    {
        Settings = current;
        _chatGptAuth = chatGptAuth;
        _getLocalAccess = getLocalAccess;
        _saveCuMcp = saveCuMcp;
        _allAvailableModels = availableModels.Where(m => m.IsAvailable).OrderBy(m => m.Slot).ToArray();
        _executionMode = current.IsLocalMode ? ComputerUseSettings.LocalMode : ComputerUseSettings.CloudMode;
        _localProfile = current.IsLocalFastProfile ? ComputerUseSettings.LocalFastProfile : ComputerUseSettings.LocalSmartProfile;
        _securityLevel = current.EffectiveSecurityLevel;

        _routines = routines;
        _mcpClient = mcpClient;
        _skills = skills;
        _runRoutine = runRoutine;
        _openMemory = openMemory;

        Owner = owner;
        Title = "Computer Use";
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanMinimize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Foreground = Brush("Ink");
        FontFamily = (FontFamily)FindResource("UiFont");
        ShowInTaskbar = true;
        Topmost = false;
        Width = Math.Min(610, SystemParameters.WorkArea.Width - 24);
        Height = Math.Min(720, SystemParameters.WorkArea.Height - 24);
        UseLayoutRounding = true;

        var layout = new DockPanel { LastChildFill = true };

        // Header
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        var titleRow = new DockPanel { LastChildFill = true, Background = Brushes.Transparent };
        var close = MakeButton("\uE8BB", "Close Computer Use settings", "IconButton");
        close.Click += (_, _) => DialogResult = false;
        DockPanel.SetDock(close, Dock.Right);
        titleRow.Children.Add(close);
        var minBtn = MakeButton("\uE921", "Minimize Computer Use settings", "IconButton");
        minBtn.Margin = new Thickness(0, 0, 2, 0);
        minBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        DockPanel.SetDock(minBtn, Dock.Right);
        titleRow.Children.Add(minBtn);
        titleRow.Children.Add(new TextBlock { Text = Title, FontWeight = FontWeights.SemiBold, FontSize = 26 });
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
            Text = "Choose where tasks run and when Nothing asks for approval.",
            Style = Theme("MutedText"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0),
        });
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);

        // Footer
        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        _error = new TextBlock
        {
            Foreground = Brush("Warning"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 6),
        };
        footer.Children.Add(_error);

        var actions = new DockPanel { LastChildFill = false };
        var reset = MakeButton("Reset defaults", "Reset Computer Use settings", "ActionButton");
        reset.Click += (_, _) =>
        {
            _executionMode = ComputerUseSettings.CloudMode;
            ApplyToControls(ComputerUseSettings.Default);
        };
        actions.Children.Add(reset);

        var save = MakeButton("Save", "Save Computer Use settings", "PrimaryButton");
        save.Click += async (_, _) => await SaveAndCloseAsync(save);
        DockPanel.SetDock(save, Dock.Right);
        actions.Children.Add(save);

        var cancel = MakeButton("Cancel", "Cancel Computer Use changes", "ActionButton");
        cancel.Margin = new Thickness(0, 0, 6, 0);
        cancel.Click += (_, _) => DialogResult = false;
        DockPanel.SetDock(cancel, Dock.Right);
        actions.Children.Add(cancel);
        footer.Children.Add(actions);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);

        // Tabs: clean 3-tab layout (General / Routines / Advanced) — NO Profile tab!
        var tabs = new TabControl
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0, 4, 0, 0),
        };
        AutomationProperties.SetAutomationId(tabs, "NothingCuSettingsTabs");

        // === TAB 1: GENERAL ===
        var general = new StackPanel { Margin = new Thickness(0, 2, 6, 0) };

        _cloudModeBtn = MakeSegmentButton("Cloud · ChatGPT", "Use Cloud mode with your ChatGPT subscription", "NothingCuModeCloud");
        _localModeBtn = MakeSegmentButton("Local · On-device", "Use Local on-device mode (auto-tuned for your PC)", "NothingCuModeLocal");
        _cloudModeBtn.Click += (_, _) => { _executionMode = ComputerUseSettings.CloudMode; UpdateModelStatus(); };
        _localModeBtn.Click += (_, _) => { _executionMode = ComputerUseSettings.LocalMode; UpdateModelStatus(); };

        var modeGrid = new Grid();
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_cloudModeBtn, 0);
        Grid.SetColumn(_localModeBtn, 1);
        modeGrid.Children.Add(_cloudModeBtn);
        modeGrid.Children.Add(_localModeBtn);

        var modeTrack = new Border
        {
            Background = Brush("Panel"),
            BorderBrush = Brush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(3),
            Child = modeGrid,
        };

        _hint = new TextBlock
        {
            Style = Theme("MutedText"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.4,
            Margin = new Thickness(1, 8, 1, 0),
        };

        _endpointStatus = new TextBlock
        {
            Style = Theme("MutedText"),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(_endpointStatus, "NothingCuEngineStatus");
        _testEndpointBtn = MakeButton("Test", "Test ChatGPT subscription connection", "ActionButton");
        _testEndpointBtn.MinHeight = 26;
        _testEndpointBtn.Padding = new Thickness(10, 2, 10, 2);
        _testEndpointBtn.Click += async (_, _) => await TestActiveEndpointAsync();

        _signOutChatGptBtn = MakeButton("Sign out", "Sign out of ChatGPT account", "ActionButton");
        _signOutChatGptBtn.MinHeight = 26;
        _signOutChatGptBtn.Margin = new Thickness(6, 0, 0, 0);
        _signOutChatGptBtn.Padding = new Thickness(10, 2, 10, 2);
        AutomationProperties.SetAutomationId(_signOutChatGptBtn, "NothingCuChatGptSignOut");
        _signOutChatGptBtn.Click += (_, _) =>
        {
            _signInCts?.Cancel();
            _testCts?.Cancel();
            _chatGptAuth?.SignOut();
            ResetConnectButton();
            UpdateModelStatus();
        };

        var statusBtns = new StackPanel { Orientation = Orientation.Horizontal };
        statusBtns.Children.Add(_testEndpointBtn);
        statusBtns.Children.Add(_signOutChatGptBtn);

        var statusRow = new DockPanel { Margin = new Thickness(1, 6, 0, 0) };
        DockPanel.SetDock(statusBtns, Dock.Right);
        statusRow.Children.Add(statusBtns);
        statusRow.Children.Add(_endpointStatus);

        _connectChatGptBtn = MakeButton("Connect ChatGPT", "Sign in directly with your ChatGPT account", "PrimaryButton");
        _connectChatGptBtn.MinHeight = 30;
        _connectChatGptBtn.Padding = new Thickness(12, 4, 12, 4);
        AutomationProperties.SetAutomationId(_connectChatGptBtn, "NothingCuChatGptConnect");
        _connectChatGptBtn.Click += async (_, _) => await ConnectChatGptAsync();

        _importCodexBtn = MakeButton("Import Codex CLI login", "Import existing ~/.codex/auth.json session", "ActionButton");
        _importCodexBtn.MinHeight = 30;
        _importCodexBtn.Margin = new Thickness(8, 0, 0, 0);
        _importCodexBtn.Padding = new Thickness(10, 4, 10, 4);
        AutomationProperties.SetAutomationId(_importCodexBtn, "NothingCuChatGptImport");
        _importCodexBtn.Click += (_, _) => ImportCodexLogin();

        _signedOutRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        _signedOutRow.Children.Add(_connectChatGptBtn);
        _signedOutRow.Children.Add(_importCodexBtn);

        _cloudModelCombo = new ComboBox
        {
            Style = Theme("FieldCombo"),
            IsEditable = true,
            IsTextSearchEnabled = true,
        };
        AutomationProperties.SetName(_cloudModelCombo, "ChatGPT cloud model");
        AutomationProperties.SetAutomationId(_cloudModelCombo, "NothingCuCloudModel");
        _cloudModelCombo.SelectionChanged += (_, e) =>
        {
            if (_loadingCloudControls) return;
            string? picked = e.AddedItems.Count > 0 ? e.AddedItems[0] as string : null;
            SyncThinkingLevelsForSelectedModel(picked);
        };
        _cloudModelCombo.DropDownClosed += (_, _) =>
        {
            if (!_loadingCloudControls) SyncThinkingLevelsForSelectedModel();
        };
        _cloudModelCombo.LostFocus += (_, _) =>
        {
            if (!_loadingCloudControls) SyncThinkingLevelsForSelectedModel();
        };

        _refreshModelsBtn = MakeButton("Refresh", "Load models from your ChatGPT account", "ActionButton");
        _refreshModelsBtn.Margin = new Thickness(6, 0, 0, 0);
        _refreshModelsBtn.MinHeight = 30;
        _refreshModelsBtn.Padding = new Thickness(10, 2, 10, 2);
        AutomationProperties.SetAutomationId(_refreshModelsBtn, "NothingCuCloudRefresh");
        _refreshModelsBtn.Click += async (_, _) => await RefreshChatGptModelsAsync();

        var modelPickRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_refreshModelsBtn, Dock.Right);
        modelPickRow.Children.Add(_refreshModelsBtn);
        modelPickRow.Children.Add(_cloudModelCombo);

        _cloudThinkingCombo = new ComboBox
        {
            Style = Theme("FieldCombo"),
            ItemsSource = new[]
            {
                new Option<ThinkingLevel>(ThinkingLevel.Off, "Off (fastest)"),
                new Option<ThinkingLevel>(ThinkingLevel.Low, "Low"),
                new Option<ThinkingLevel>(ThinkingLevel.Medium, "Medium (balanced)"),
                new Option<ThinkingLevel>(ThinkingLevel.High, "High (deep)"),
                new Option<ThinkingLevel>(ThinkingLevel.XHigh, "XHigh (maximum)"),
            },
        };
        AutomationProperties.SetName(_cloudThinkingCombo, "Default cloud thinking level");
        AutomationProperties.SetAutomationId(_cloudThinkingCombo, "NothingCuCloudThinking");

        _signedInControls = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        _signedInControls.Children.Add(Row(
            Labeled("Cloud model", modelPickRow),
            Labeled("Default thinking", _cloudThinkingCombo)));

        _cloudControlsPanel = new StackPanel();
        _cloudControlsPanel.Children.Add(_signedOutRow);
        _cloudControlsPanel.Children.Add(_signedInControls);

        PopulateCloudModelOptions(current.CloudModel ?? _chatGptAuth?.Current.SelectedModel ?? ChatGptSubscriptionAuth.DefaultModel,
            _chatGptAuth?.Current.CachedModels);
        SelectOption(_cloudThinkingCombo, current.CloudThinkingLevel);

        _localSmartBtn = MakeSegmentButton("Smart · Best accuracy", "Use Smart local mode", "NothingCuLocalSmart");
        _localFastBtn = MakeSegmentButton("Fast · Speed + Vocaela", "Use Fast local mode (Qwen3.8-4B on GPU with Vocaela-500M helper)", "NothingCuLocalFast");
        _localSmartBtn.Click += (_, _) => { _localProfile = ComputerUseSettings.LocalSmartProfile; UpdateModelStatus(); };
        _localFastBtn.Click += (_, _) => { _localProfile = ComputerUseSettings.LocalFastProfile; UpdateModelStatus(); };

        var localProfileGrid = new Grid();
        localProfileGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        localProfileGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_localSmartBtn, 0);
        Grid.SetColumn(_localFastBtn, 1);
        localProfileGrid.Children.Add(_localSmartBtn);
        localProfileGrid.Children.Add(_localFastBtn);

        _localControlsPanel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        _localControlsPanel.Children.Add(new Border
        {
            Background = Brush("Panel"),
            BorderBrush = Brush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(3),
            Child = localProfileGrid,
        });

        general.Children.Add(SectionCard("AI engine",
            modeTrack,
            _hint,
            statusRow,
            _localControlsPanel,
            _cloudControlsPanel));

        _speedCombo = new ComboBox
        {
            Style = Theme("FieldCombo"),
            ItemsSource = new[]
            {
                new Option<MouseSpeed>(MouseSpeed.Instant, "Fastest (~250/min)"),
                new Option<MouseSpeed>(MouseSpeed.Fast, "Balanced (recommended)"),
                new Option<MouseSpeed>(MouseSpeed.Smooth, "Smooth"),
                new Option<MouseSpeed>(MouseSpeed.Slow, "Deliberate (audit)"),
            },
        };
        _whisperCombo = new ComboBox
        {
            Style = Theme("FieldCombo"),
            ItemsSource = new[] { new Option<string>("parakeet", "Automatic (Recommended)") }
                .Concat(new ModelLibrary(AppPaths.Discover()).SpeechModels().Select(ModelLibrary.SpeechName)
                    .Append(current.WhisperModel).Where(name => name is not ("parakeet" or "auto" or "")).Distinct()
                    .Select(name => new Option<string>(name, name.EndsWith(".en") ? $"English · Whisper {name[..^3]}" : $"Many languages · Whisper {name}")))
                .ToArray(),
        };
        var micOptions = new List<Option<string?>> { new(null, "System default microphone") };
        foreach (string dev in LocalVoiceEngine.ListAudioInputDevices())
            micOptions.Add(new(dev, dev));
        _micCombo = new ComboBox { Style = Theme("FieldCombo"), ItemsSource = micOptions.ToArray() };

        _callVoiceCombo = new ComboBox
        {
            Style = Theme("FieldCombo"),
            ItemsSource = StreamingNeuralTts.AvailableVoices().Select(v => new Option<string>(v.Id, v.Label)).ToArray(),
        };
        AutomationProperties.SetAutomationId(_callVoiceCombo, "NothingCuLiveCallVoice");
        _showLiveTextCheck = MakeCheck("Show live text while speaking", "NothingCuShowLiveText");
        _bargeInCheck = MakeCheck("Allow interrupting while Nothing is speaking (barge-in)", "NothingCuBargeIn");

        general.Children.Add(SectionCard("Speed & voice",
            Row(Labeled("Cursor speed", _speedCombo), Labeled("Speech language", _whisperCombo)),
            Row(Labeled("Live Call voice", _callVoiceCombo), Labeled("Microphone", _micCombo)),
            _showLiveTextCheck,
            _bargeInCheck));

        _postureCombo = new ComboBox
        {
            Style = Theme("FieldCombo"),
            ItemsSource = new[]
            {
                new Option<ExecutionPosture>(ExecutionPosture.Drive, "Drive (Act) — full guarded execution"),
                new Option<ExecutionPosture>(ExecutionPosture.DryRun, "Dry Run — preview actions, zero clicks/keys"),
                new Option<ExecutionPosture>(ExecutionPosture.Tutor, "Tutor (Read-Only) — guide overlays only"),
            },
        };
        AutomationProperties.SetAutomationId(_postureCombo, "NothingCuPosture");
        _guidedOnlyCheck = MakeCheck("Guide only — show steps without controlling the mouse or keyboard", "NothingCuGuideOnly");
        _secSmartBtn = MakeSegmentButton("Smart", "AI safety guard asks only on risky or sensitive actions", "NothingCuSecuritySmart");
        _secAskingBtn = MakeSegmentButton("Asking", "Ask confirmation before every action", "NothingCuSecurityAsking");
        _secTurboBtn = MakeSegmentButton("Turbo", "Full access without guardrails or confirmations", "NothingCuSecurityTurbo");
        _secSmartBtn.Click += (_, _) => { _securityLevel = SecurityLevel.Smart; UpdateSecurityLevelUi(); };
        _secAskingBtn.Click += (_, _) => { _securityLevel = SecurityLevel.Asking; UpdateSecurityLevelUi(); };
        _secTurboBtn.Click += (_, _) => { _securityLevel = SecurityLevel.Turbo; UpdateSecurityLevelUi(); };
        var secGrid = new Grid();
        secGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        secGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        secGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_secSmartBtn, 0);
        Grid.SetColumn(_secAskingBtn, 1);
        Grid.SetColumn(_secTurboBtn, 2);
        secGrid.Children.Add(_secSmartBtn);
        secGrid.Children.Add(_secAskingBtn);
        secGrid.Children.Add(_secTurboBtn);
        var secTrack = new Border
        {
            Background = Brush("Panel"),
            BorderBrush = Brush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(3),
            Child = secGrid,
        };
        _securityHint = new TextBlock
        {
            Style = Theme("MutedText"),
            FontSize = 11.2,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(1, 5, 1, 8),
        };
        _blackoutCheck = MakeCheck("Blackout sensitive windows (password managers, auth prompts) in captures", "NothingCuBlackoutSensitive");
        _backgroundModeCheck = MakeCheck("Background mode (avoid moving cursor or stealing focus when possible)", "NothingCuBackgroundMode");
        _continuousVoiceCheck = MakeCheck("Hands-free voice (keep listening after each turn)", "NothingCuContinuousVoice");
        _voiceReplyCheck = MakeCheck("Speak replies aloud (off = Skydive on-screen labels only)", "NothingCuVoiceReply");
        _hideCapsuleCheck = MakeCheck("Hide capsule from screenshots and screen shares", "NothingCuHideCapsule");
        _labelAnchorCombo = new ComboBox
        {
            Style = Theme("FieldCombo"),
            ItemsSource = new[]
            {
                new Option<string>("center", "Center (default)"),
                new Option<string>("top_left", "Top left"),
                new Option<string>("top_center", "Top center"),
                new Option<string>("top_right", "Top right"),
                new Option<string>("side_left", "Left side"),
                new Option<string>("side_right", "Right side"),
                new Option<string>("bottom_left", "Bottom left"),
                new Option<string>("bottom_center", "Bottom center"),
                new Option<string>("bottom_right", "Bottom right"),
            },
        };
        AutomationProperties.SetAutomationId(_labelAnchorCombo, "NothingCuLabelPosition");

        general.Children.Add(SectionCard("Safety & behavior",
            Labeled("Execution posture", _postureCombo),
            Labeled("Security level", secTrack),
            _securityHint,
            _guidedOnlyCheck,
            _blackoutCheck,
            _backgroundModeCheck,
            _continuousVoiceCheck,
            _voiceReplyCheck,
            _hideCapsuleCheck,
            Labeled("Default label position", _labelAnchorCombo)));

        if (!string.IsNullOrWhiteSpace(hotkeySummary) || openShortcutSettings is not null)
        {
            var hkRow = new DockPanel();
            if (openShortcutSettings is not null)
            {
                var btn = MakeButton("Edit hotkeys…", "Open shortcut settings", "ActionButton");
                btn.Click += (_, _) => openShortcutSettings();
                DockPanel.SetDock(btn, Dock.Right);
                hkRow.Children.Add(btn);
            }
            hkRow.Children.Add(new TextBlock
            {
                Text = hotkeySummary ?? "Hotkeys configurable in Shortcut settings.",
                Style = Theme("MutedText"),
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            });
            general.Children.Add(SectionCard("Shortcuts", hkRow));
        }

        tabs.Items.Add(MakeTab("General", WrapScroll(general)));

        // === TAB 2: ROUTINES ===
        var routinesStack = new StackPanel { Margin = new Thickness(0, 2, 6, 0) };
        routinesStack.Children.Add(new TextBlock
        {
            Text = "Saved workflows you can re-run with one click or a voice phrase. Variables like {{name}} ask you before running.",
            Style = Theme("MutedText"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11.5,
            Margin = new Thickness(2, 0, 2, 10),
        });
        _routinesPanel = new StackPanel();
        RebuildRoutinesList();
        routinesStack.Children.Add(_routinesPanel);
        _skillsPanel = new StackPanel { Visibility = Visibility.Collapsed };
        // Cross-task "Learned shortcuts" UI removed: repetitive step grouping is strictly in-task now.
        tabs.Items.Add(MakeTab("Routines", WrapScroll(routinesStack)));

        // === TAB 3: ADVANCED ===
        var adv = new StackPanel { Margin = new Thickness(0, 2, 6, 0) };

        _customInstructionsBox = MakeTextBox(current.CustomInstructions, "NothingCuCustomInstructions", multiLine: true);
        _customInstructionsBox.MinHeight = 64;
        _maxStepsBox = MakeTextBox(current.MaxSteps.ToString(CultureInfo.InvariantCulture), "NothingCuMaxSteps");
        _maxStepsBox.Width = 110;
        _maxStepsBox.HorizontalAlignment = HorizontalAlignment.Left;

        var memoryRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var memButtons = new StackPanel { Orientation = Orientation.Horizontal };
        if (_openMemory is not null)
        {
            var memBtn = MakeButton("Manage memory…", "Open app-wide memory", "ActionButton");
            memBtn.Margin = new Thickness(0, 0, 6, 0);
            memBtn.Click += (_, _) => _openMemory();
            memButtons.Children.Add(memBtn);
        }
        var resetMemBtn = MakeButton("Reset CU memory", "Clear Computer Use session memory", "ActionButton");
        AutomationProperties.SetAutomationId(resetMemBtn, "NothingCuResetMemory");
        resetMemBtn.Click += (_, _) =>
        {
            if (MessageBox.Show(this, "Clear saved Computer Use session context?", "Reset Memory",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                string dataDir = AppPaths.Discover().Data;
                try
                {
                    string legacyMem = Path.Combine(dataDir, "cu-memory.json");
                    if (File.Exists(legacyMem)) File.Delete(legacyMem);
                }
                catch { }
                resetMemBtn.Content = "Cleared";
                resetMemBtn.IsEnabled = false;
            }
        };
        memButtons.Children.Add(resetMemBtn);
        DockPanel.SetDock(memButtons, Dock.Right);
        memoryRow.Children.Add(memButtons);
        memoryRow.Children.Add(new TextBlock
        {
            Text = "Facts, details, and app preferences are now stored in app-wide Memory (shared with Chat).",
            Style = Theme("MutedText"),
            FontSize = 11.2,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 8, 0),
        });

        adv.Children.Add(SectionCard("Instructions & memory",
            Labeled("Extra instructions for Computer Use", _customInstructionsBox),
            memoryRow));

        _ocrCheck = MakeCheck("Read text from images/apps without accessibility trees (OCR)", "NothingCuAutoOcr");
        _cdpCheck = MakeCheck("Connect directly to Chromium browsers when DevTools is open", "NothingCuPreferCdp");
        _autoCdpCheck = MakeCheck("Launch Chrome with fast DOM control (isolated profile, CDP)", "NothingCuAutoChromeCdp");
        _webcamCheck = MakeCheck("Allow live webcam games & snapshots (RAM only, released immediately)", "NothingCuWebcamVision");

        var privacyNote = new TextBlock
        {
            Text = "Privacy: live screen frames and microphone audio stay strictly in RAM — zero video/audio saved to disk.",
            Style = Theme("MutedText"),
            FontSize = 10.8,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
        };

        _realtimeVoiceCheck = MakeCheck("Enable optional Realtime WebSocket voice/vision (requires provider API key)", "NothingCuRealtimeVoice");
        _realtimeProviderCombo = new ComboBox
        {
            Style = Theme("FieldCombo"),
            ItemsSource = new[]
            {
                new Option<string>(RealtimeVoiceClient.ProviderGemini, "Gemini Live (WebSocket)"),
                new Option<string>(RealtimeVoiceClient.ProviderOpenAi, "OpenAI Realtime (WebSocket)"),
            },
        };
        AutomationProperties.SetAutomationId(_realtimeProviderCombo, "NothingCuRealtimeProvider");

        adv.Children.Add(SectionCard("Perception & limits",
            Labeled("Max turns per task (0 = unlimited)", _maxStepsBox),
            _ocrCheck,
            _cdpCheck,
            _autoCdpCheck,
            _webcamCheck,
            _realtimeVoiceCheck,
            Labeled("Realtime provider (fallback: local Parakeet/Whisper)", _realtimeProviderCombo),
            privacyNote));

        // Computer Use MCP Server (opt-in, separate DPAPI bearer key, human-only Confirm gate)
        var la = _getLocalAccess?.Invoke();
        _cuMcpCheck = MakeCheck($"Enable Computer Use MCP server on {ComputerUseMcpServer.EndpointAddress}", "NothingCuMcpServerEnabled");
        _cuMcpCheck.IsChecked = la?.CuMcpEnabled == true;
        var cuMcpBtns = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var copyClaudeBtn = MakeButton("Copy Claude", "Copy Claude Code MCP snippet", "ActionButton");
        copyClaudeBtn.MinHeight = 26;
        copyClaudeBtn.Margin = new Thickness(0, 0, 6, 4);
        copyClaudeBtn.Click += (_, _) =>
        {
            string k = _getLocalAccess?.Invoke().CuMcpKey ?? "";
            try { Clipboard.SetText(ComputerUseMcpServer.BuildClientConfigSnippet("claude", k)); _endpointStatus.Text = "Claude MCP snippet copied."; } catch { }
        };
        var copyConfigBtn = MakeButton("Copy config ▾", "Copy MCP config for Codex, Cursor, Gemini, or opencode", "ActionButton");
        copyConfigBtn.MinHeight = 26;
        copyConfigBtn.Margin = new Thickness(0, 0, 6, 4);
        copyConfigBtn.Click += (_, _) =>
        {
            string k = _getLocalAccess?.Invoke().CuMcpKey ?? "";
            var menu = new ContextMenu { PlacementTarget = copyConfigBtn, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            foreach (var (label, key) in new[] { ("Codex TOML", "codex"), ("Cursor JSON", "cursor"), ("Gemini CLI JSON", "gemini"), ("opencode JSON", "opencode") })
            {
                string choice = key;
                var item = new MenuItem { Header = label };
                item.Click += (_, _) =>
                {
                    try { Clipboard.SetText(ComputerUseMcpServer.BuildClientConfigSnippet(choice, k)); _endpointStatus.Text = $"{label} copied."; } catch { }
                };
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        };
        var rotateCuKeyBtn = MakeButton("Rotate key", "Rotate Computer Use MCP bearer key", "ActionButton");
        rotateCuKeyBtn.MinHeight = 26;
        rotateCuKeyBtn.Margin = new Thickness(0, 0, 0, 4);
        rotateCuKeyBtn.Click += async (_, _) =>
        {
            if (_saveCuMcp is null) return;
            string? err = await _saveCuMcp(_cuMcpCheck.IsChecked == true, LocalAccessSettings.NewKey());
            if (!string.IsNullOrEmpty(err)) { _error.Text = err; _error.Visibility = Visibility.Visible; }
            else _endpointStatus.Text = "Rotated Computer Use MCP key.";
        };
        cuMcpBtns.Children.Add(copyClaudeBtn);
        cuMcpBtns.Children.Add(copyConfigBtn);
        cuMcpBtns.Children.Add(rotateCuKeyBtn);
        adv.Children.Add(SectionCard("Computer Use MCP server (opt-in)",
            _cuMcpCheck,
            new TextBlock
            {
                Text = "Off by default. Uses a separate DPAPI-encrypted bearer key on loopback 127.0.0.1:17870. High-risk calls pause behind a local human-only Confirm button.",
                Style = Theme("MutedText"),
                FontSize = 10.8,
                TextWrapping = TextWrapping.Wrap,
            },
            cuMcpBtns));

        // Built-in Doctor Diagnostics
        _doctorOutputBox = MakeTextBox("Click Run Health Check to inspect capture, UIA3, CDP, OCR, mic/STT, TTS, llama-server, OAuth, blackout, and port 17870.", "NothingCuDoctorOutput", multiLine: true);
        _doctorOutputBox.IsReadOnly = true;
        _doctorOutputBox.FontFamily = (FontFamily)FindResource("MonoFont");
        _doctorOutputBox.FontSize = 10.5;
        _doctorOutputBox.MinHeight = 110;
        _runDoctorBtn = MakeButton("Run Health Check", "Run Nothing Doctor diagnostics", "ActionButton");
        _runDoctorBtn.HorizontalAlignment = HorizontalAlignment.Left;
        _runDoctorBtn.Margin = new Thickness(0, 0, 0, 6);
        AutomationProperties.SetAutomationId(_runDoctorBtn, "NothingCuRunDoctor");
        _runDoctorBtn.Click += async (_, _) =>
        {
            _runDoctorBtn.IsEnabled = false;
            _doctorOutputBox.Text = "Running health checks…";
            bool bo = _blackoutCheck.IsChecked == true;
            bool? signed = _chatGptAuth?.Current.IsSignedIn;
            try
            {
                var doctorPaths = AppPaths.Discover();
                var report = await Task.Run(() => NothingDoctor.RunAll(
                    appBaseDir: doctorPaths.Root,
                    dataDir: doctorPaths.Data,
                    blackoutEnabled: bo,
                    chatGptSignedIn: signed));
                if (!_isClosed) _doctorOutputBox.Text = report.FormatPlainText();
            }
            catch (Exception ex)
            {
                if (!_isClosed) _doctorOutputBox.Text = $"Doctor failed: {ex.Message}";
            }
            finally
            {
                if (!_isClosed) _runDoctorBtn.IsEnabled = true;
            }
        };
        adv.Children.Add(SectionCard("Diagnostics (Doctor)", _runDoctorBtn, _doctorOutputBox));

        string initialMcp = _mcpClient is not null && File.Exists(_mcpClient.ConfigPath)
            ? File.ReadAllText(_mcpClient.ConfigPath) : "[]";
        _mcpConfigBox = MakeTextBox(initialMcp, "NothingCuMcpConfig", multiLine: true);
        _mcpConfigBox.FontFamily = (FontFamily)FindResource("MonoFont");
        _mcpConfigBox.MinHeight = 84;
        var mcpStatusText = new TextBlock
        {
            Style = Theme("MutedText"),
            FontSize = 10.8,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        };
        var mcpTestBtn = MakeButton("Test & list tools", "Validate, save, and discover tools from configured external MCP servers", "ActionButton");
        mcpTestBtn.MinHeight = 26;
        mcpTestBtn.HorizontalAlignment = HorizontalAlignment.Left;
        mcpTestBtn.Margin = new Thickness(0, 6, 0, 0);
        mcpTestBtn.Click += async (_, _) =>
        {
            if (_mcpClient is null) { mcpStatusText.Text = "External MCP client unavailable."; return; }
            var (ok, err, servers) = McpConnectorClient.ValidateConfigJson(_mcpConfigBox.Text);
            if (!ok) { mcpStatusText.Text = $"Invalid config: {err}"; return; }
            mcpTestBtn.IsEnabled = false;
            mcpStatusText.Text = "Saving config and discovering tools…";
            try
            {
                _mcpClient.SaveConfig(servers ?? []);
                var (statuses, tools) = await _mcpClient.TestAllAsync();
                if (_isClosed) return;
                if (statuses.Length == 0) { mcpStatusText.Text = "No external MCP servers configured."; return; }
                var lines = statuses.Select(s => s.Enabled
                    ? $"{s.Name} ({s.Transport}): {(s.Connected ? $"OK · {s.ToolCount} tool(s)" : $"ERROR · {s.LastError ?? "unreachable"}")}"
                    : $"{s.Name}: disabled");
                string summary = string.Join("\n", lines);
                if (tools.Length > 0)
                    summary += "\nTools: " + string.Join(", ", tools.Take(20).Select(t => $"{t.ServerName}:{t.ToolName}"));
                mcpStatusText.Text = summary;
            }
            catch (Exception ex)
            {
                if (!_isClosed) mcpStatusText.Text = $"Test failed: {PrivacyRedactor.RedactForLog(ex.Message)}";
            }
            finally
            {
                if (!_isClosed) mcpTestBtn.IsEnabled = true;
            }
        };
        var mcpPanel = new StackPanel
        {
            Children =
            {
                new TextBlock
                {
                    Text = "Array of { \"name\", \"transport\": \"stdio\"|\"http\", \"command\", \"args\", \"env\", \"endpoint\", \"headers\", \"enabled\" }.",
                    Style = Theme("MutedText"),
                    FontSize = 10.6,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 5),
                },
                _mcpConfigBox,
                mcpTestBtn,
                mcpStatusText,
            },
        };
        adv.Children.Add(new Border
        {
            Background = Brush("Panel"),
            BorderBrush = Brush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 10),
            Child = new Expander
            {
                Header = new TextBlock { Text = "External MCP servers (Data\\mcp-clients.json)", FontWeight = FontWeights.SemiBold, FontSize = 12 },
                Content = mcpPanel,
                IsExpanded = false,
            },
        });

        tabs.Items.Add(MakeTab("Advanced", WrapScroll(adv)));

        layout.Children.Add(tabs);

        Content = new Border
        {
            Child = layout,
            Background = Brush("Frame"),
            BorderBrush = Brush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13),
            Padding = new Thickness(18, 15, 18, 15),
        };

        PreviewKeyDown += (_, args) =>
        {
            if (_speedCombo.IsDropDownOpen || _whisperCombo.IsDropDownOpen || _callVoiceCombo.IsDropDownOpen ||
                _micCombo.IsDropDownOpen || _labelAnchorCombo.IsDropDownOpen || _cloudModelCombo.IsDropDownOpen ||
                _cloudThinkingCombo.IsDropDownOpen || _postureCombo.IsDropDownOpen || _realtimeProviderCombo.IsDropDownOpen) return;
            if (dismiss.Matches(Shortcut.Pressed(args))) { args.Handled = true; DialogResult = false; }
        };
        Closed += (_, _) =>
        {
            _isClosed = true;
            _signInCts?.Cancel();
            _signInCts?.Dispose();
            _signInCts = null;
            _testCts?.Cancel();
            _testCts?.Dispose();
            _testCts = null;
            _tester.Dispose();
        };

        ApplyToControls(current);
        Loaded += (_, _) =>
        {
            if (!_isClosed &&
                !string.Equals(_executionMode, ComputerUseSettings.LocalMode, StringComparison.OrdinalIgnoreCase) &&
                _chatGptAuth is { Current.IsSignedIn: true })
                _ = RefreshChatGptModelsAsync();
        };
    }

    private Button MakeSegmentButton(string label, string ariaName, string autoId)
    {
        var btn = new Button
        {
            Content = label,
            Height = 32,
            BorderThickness = new Thickness(0),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Cursor = Cursors.Hand,
            Template = BuildSegmentTemplate(),
        };
        AutomationProperties.SetName(btn, ariaName);
        AutomationProperties.SetAutomationId(btn, autoId);
        return btn;
    }

    private static ControlTemplate BuildSegmentTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        return new ControlTemplate(typeof(Button)) { VisualTree = border };
    }

    private void PopulateCloudModelOptions(string selectedSlug, string[]? extraSlugs, ChatGptModelInfo[]? liveInfos = null)
    {
        _loadingCloudControls = true;
        try
        {
            if (liveInfos is { Length: > 0 })
                _loadedModelInfos = liveInfos;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();
            // Prefer ONLY verified models returned by the user's own ChatGPT account; never mix in dead fallback slugs!
            if (extraSlugs is { Length: > 0 })
            {
                foreach (string s in extraSlugs)
                    if (!string.IsNullOrWhiteSpace(s) && seen.Add(s.Trim()))
                        list.Add(s.Trim());
            }
            else
            {
                foreach (ChatGptModelInfo info in ChatGptSubscriptionAuth.FallbackModels)
                    if (seen.Add(info.Slug))
                        list.Add(info.Slug);
            }

            _cloudModelCombo.ItemsSource = list;
            string? matched = !string.IsNullOrWhiteSpace(selectedSlug)
                ? list.FirstOrDefault(s => string.Equals(s, selectedSlug.Trim(), StringComparison.OrdinalIgnoreCase))
                : null;
            string pick = matched ?? list.FirstOrDefault() ?? ChatGptSubscriptionAuth.DefaultModel;
            _cloudModelCombo.SelectedItem = list.FirstOrDefault(s => string.Equals(s, pick, StringComparison.OrdinalIgnoreCase));
            _cloudModelCombo.Text = pick;
        }
        finally { _loadingCloudControls = false; }
        SyncThinkingLevelsForSelectedModel();
    }

    private void SyncThinkingLevelsForSelectedModel(string? slugOverride = null)
    {
        string slug = !string.IsNullOrWhiteSpace(slugOverride) ? slugOverride.Trim() : CurrentSelectedCloudModel();
        ChatGptModelInfo? info = _loadedModelInfos.FirstOrDefault(m => string.Equals(m.Slug, slug, StringComparison.OrdinalIgnoreCase))
            ?? ChatGptSubscriptionAuth.FallbackModels.FirstOrDefault(m => string.Equals(m.Slug, slug, StringComparison.OrdinalIgnoreCase));
        ThinkingLevel[] supported = info?.SupportedThinking is { Length: > 0 } s
            ? s
            : [ThinkingLevel.Off, ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High, ThinkingLevel.XHigh];
        ThinkingLevel currentPick = (_cloudThinkingCombo.SelectedItem as Option<ThinkingLevel>)?.Value ?? Settings.CloudThinkingLevel;
        _cloudThinkingCombo.ItemsSource = supported.Select(l => new Option<ThinkingLevel>(l, l switch
        {
            ThinkingLevel.Off => "Off (fastest)",
            ThinkingLevel.Low => "Low",
            ThinkingLevel.Medium => "Medium (balanced)",
            ThinkingLevel.High => "High (deep)",
            ThinkingLevel.XHigh => "XHigh (maximum)",
            _ => l.ToString(),
        })).ToArray();
        ThinkingLevel chosen = supported.Contains(currentPick) ? currentPick : supported[0];
        SelectOption(_cloudThinkingCombo, chosen);
    }

    private string CurrentSelectedCloudModel()
    {
        string raw = (_cloudModelCombo.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(raw) && _cloudModelCombo.SelectedItem is string sel)
            raw = sel.Trim();
        return string.IsNullOrWhiteSpace(raw) ? (_chatGptAuth?.Current.SelectedModel ?? ChatGptSubscriptionAuth.DefaultModel) : raw;
    }

    private void ResetConnectButton()
    {
        _isSigningIn = false;
        _connectChatGptBtn.Content = "Connect ChatGPT";
        _connectChatGptBtn.IsEnabled = true;
        AutomationProperties.SetName(_connectChatGptBtn, "Sign in directly with your ChatGPT account");
        _importCodexBtn.IsEnabled = true;
    }

    private async Task ConnectChatGptAsync()
    {
        if (_chatGptAuth is null)
        {
            _endpointStatus.Text = "ChatGPT authentication service unavailable in this preview.";
            return;
        }
        // Clicking while sign-in is pending cancels cleanly and resets the UI immediately!
        if (_isSigningIn)
        {
            _endpointStatus.Text = "Canceling sign-in…";
            _signInCts?.Cancel();
            ResetConnectButton();
            _endpointStatus.Text = "Sign-in canceled. Click Connect ChatGPT to try again.";
            return;
        }

        _signInCts?.Cancel();
        _signInCts?.Dispose();
        var cts = new CancellationTokenSource();
        _signInCts = cts;
        _isSigningIn = true;
        _connectChatGptBtn.Content = "Cancel sign-in";
        _connectChatGptBtn.IsEnabled = true;
        AutomationProperties.SetName(_connectChatGptBtn, "Cancel pending ChatGPT sign-in");
        _importCodexBtn.IsEnabled = false;
        try
        {
            var (ok, msg) = await _chatGptAuth.SignInWithBrowserAsync(
                s =>
                {
                    if (!_isClosed)
                        Dispatcher.BeginInvoke(() => { if (!_isClosed && _isSigningIn) _endpointStatus.Text = s; });
                },
                cts.Token);
            if (_isClosed) return;
            _endpointStatus.Text = msg;
            if (ok)
            {
                ResetConnectButton();
                UpdateModelStatus();
                await RefreshChatGptModelsAsync();
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed) _endpointStatus.Text = $"Sign-in error: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_signInCts, cts))
            {
                _signInCts = null;
                cts.Dispose();
                if (!_isClosed) ResetConnectButton();
            }
        }
    }

    private void ImportCodexLogin()
    {
        if (_chatGptAuth is null) return;
        var (ok, msg) = _chatGptAuth.ImportFromCodexCli();
        _endpointStatus.Text = msg;
        if (ok)
        {
            UpdateModelStatus();
            _ = RefreshChatGptModelsAsync();
        }
    }

    private async Task RefreshChatGptModelsAsync()
    {
        if (_isClosed || _chatGptAuth is null || !_chatGptAuth.Current.IsSignedIn) return;
        bool IsCloudActive() => !string.Equals(_executionMode, ComputerUseSettings.LocalMode, StringComparison.OrdinalIgnoreCase);
        if (!IsCloudActive()) return;
        string keep = CurrentSelectedCloudModel();
        _refreshModelsBtn.IsEnabled = false;
        _endpointStatus.Text = "Loading models from your ChatGPT account…";
        try
        {
            var (ok, models, note) = await _chatGptAuth.FetchAvailableModelsAsync();
            if (_isClosed) return;
            PopulateCloudModelOptions(keep, models.Select(m => m.Slug).ToArray(), liveInfos: models);
            if (IsCloudActive())
                _endpointStatus.Text = note ?? (ok ? "Models updated." : "Using recommended models.");
        }
        catch (Exception ex)
        {
            if (!_isClosed && IsCloudActive()) _endpointStatus.Text = $"Could not refresh models: {ex.Message}";
        }
        finally
        {
            if (!_isClosed) _refreshModelsBtn.IsEnabled = true;
        }
    }

    private async Task TestActiveEndpointAsync()
    {
        if (_isClosed || _chatGptAuth is null || !_chatGptAuth.Current.IsSignedIn)
        {
            if (!_isClosed) _endpointStatus.Text = "Connect your ChatGPT account first.";
            return;
        }
        string chosenModel = CurrentSelectedCloudModel();
        ThinkingLevel chosenThink = (_cloudThinkingCombo.SelectedItem as Option<ThinkingLevel>)?.Value ?? ThinkingLevel.Off;
        ProviderConfig? target = _chatGptAuth.BuildProviderConfig(chosenThink);
        if (target is null)
        {
            _endpointStatus.Text = "Connect your ChatGPT account first.";
            return;
        }
        _testCts?.Cancel();
        _testCts?.Dispose();
        var cts = new CancellationTokenSource();
        _testCts = cts;
        target = target with { Model = chosenModel };
        _tester.SubscriptionAuth = _chatGptAuth;
        _testEndpointBtn.IsEnabled = false;
        _endpointStatus.Text = $"Testing {chosenModel}…";
        try
        {
            var (ok, msg, _) = await _tester.TestConnectionAsync(target, "", chosenThink, cts.Token);
            if (!_isClosed) _endpointStatus.Text = ok ? $"Connected · {msg}" : msg;
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed) _endpointStatus.Text = "Connection test canceled.";
        }
        catch (Exception ex)
        {
            if (!_isClosed) _endpointStatus.Text = $"Test failed: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_testCts, cts))
            {
                _testCts = null;
                cts.Dispose();
                if (!_isClosed) _testEndpointBtn.IsEnabled = true;
            }
        }
    }

    private void UpdateModelStatus()
    {
        bool isLocal = string.Equals(_executionMode, ComputerUseSettings.LocalMode, StringComparison.OrdinalIgnoreCase);
        var activeBg = Brush("Accent");
        var activeFg = Brush("AccentInk");
        var idleFg = Brush("Muted");

        _cloudModeBtn.Background = !isLocal ? activeBg : Brushes.Transparent;
        _cloudModeBtn.Foreground = !isLocal ? activeFg : idleFg;
        _localModeBtn.Background = isLocal ? activeBg : Brushes.Transparent;
        _localModeBtn.Foreground = isLocal ? activeFg : idleFg;

        if (isLocal)
        {
            bool isFast = string.Equals(_localProfile, ComputerUseSettings.LocalFastProfile, StringComparison.OrdinalIgnoreCase);
            _localSmartBtn.Background = !isFast ? activeBg : Brushes.Transparent;
            _localSmartBtn.Foreground = !isFast ? activeFg : idleFg;
            _localFastBtn.Background = isFast ? activeBg : Brushes.Transparent;
            _localFastBtn.Foreground = isFast ? activeFg : idleFg;

            ModelSlot? smartPick = ComputerUseController.SelectBestLocalModel(_allAvailableModels, preferFast: false);
            ModelSlot? fastPick = ComputerUseController.SelectBestLocalModel(_allAvailableModels, preferFast: true);
            bool hasVocaela = _allAvailableModels.Any(m => m.IsAvailable && !m.IsRemote && VocaelaAdapter.IsVocaelaModel(m));
            _localSmartBtn.Content = $"Smart · {smartPick?.DisplayName ?? "Auto"}";
            _localFastBtn.Content = $"Fast · {fastPick?.DisplayName ?? "Auto"}{(hasVocaela ? " + Vocaela" : "")}";

            ModelSlot? activeLocal = isFast ? fastPick : smartPick;
            string hw = SystemHardwareInfo.Detect().FormatShortSummary();
            string capability = activeLocal?.Vision == true ? "Vision" : "Text and accessibility controls";
            if (isFast && hasVocaela) capability += " + Vocaela";
            _hint.Text = activeLocal is null
                ? $"Add a local model to the Models folder. ({hw})"
                : $"{activeLocal.DisplayName} · {capability} · {hw}";
            _endpointStatus.Text = "Local inference";
            _testEndpointBtn.Visibility = Visibility.Collapsed;
            _signOutChatGptBtn.Visibility = Visibility.Collapsed;
            _localControlsPanel.Visibility = Visibility.Visible;
            _cloudControlsPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            ChatGptAccountState? acct = _chatGptAuth?.Current;
            bool signedIn = acct is { IsSignedIn: true };
            _localControlsPanel.Visibility = Visibility.Collapsed;
            _cloudControlsPanel.Visibility = Visibility.Visible;
            _signedOutRow.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
            _signedInControls.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
            _testEndpointBtn.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
            _signOutChatGptBtn.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;

            _hint.Text = "Connect directly with your own ChatGPT subscription (OAuth PKCE, tokens encrypted locally via Windows DPAPI). Pick any available cloud model and thinking level.";
            _endpointStatus.Text = signedIn
                ? $"Connected as {acct!.DisplaySummary}"
                : "Not connected — click Connect ChatGPT or fall back to Local mode.";
            if (signedIn && !_loadingCloudControls && string.IsNullOrWhiteSpace(_cloudModelCombo.Text))
                PopulateCloudModelOptions(acct!.SelectedModel, acct.CachedModels);
        }
    }

    private void RebuildRoutinesList()
    {
        _routinesPanel.Children.Clear();
        RoutineDefinition[] list = _routines?.ListAll() ?? [];
        if (list.Length == 0)
        {
            _routinesPanel.Children.Add(new TextBlock
            {
                Text = "No saved routines yet. Finish a task in Computer Use and click Save as Routine.",
                Style = Theme("MutedText"),
                FontSize = 11.5,
                Margin = new Thickness(2, 0, 0, 6),
            });
            return;
        }
        foreach (RoutineDefinition r in list)
        {
            string[] vars = RoutineStore.ExtractVariables(r);
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
            var del = MakeButton("Delete", $"Delete routine {r.Name}", "ActionButton");
            del.MinHeight = 26;
            del.Margin = new Thickness(4, 0, 0, 0);
            del.Click += (_, _) => { _routines?.Delete(r.Name); RebuildRoutinesList(); };
            DockPanel.SetDock(del, Dock.Right);
            row.Children.Add(del);

            if (_runRoutine is not null)
            {
                var run = MakeButton("Run", $"Run routine {r.Name}", "ActionButton");
                run.MinHeight = 26;
                run.Click += (_, _) => { DialogResult = false; _runRoutine(r); };
                DockPanel.SetDock(run, Dock.Right);
                row.Children.Add(run);
            }

            string varBadge = vars.Length > 0 ? $" · vars: {string.Join(", ", vars.Select(v => "{{" + v + "}}"))}" : "";
            row.Children.Add(new TextBlock
            {
                Text = $"{r.Name} ({r.Steps.Length} steps){varBadge}",
                Foreground = Brush("Ink"),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var detailStack = new StackPanel { Margin = new Thickness(4, 6, 4, 2) };
            for (int si = 0; si < r.Steps.Length; si++)
            {
                var st = r.Steps[si];
                string sel = !string.IsNullOrWhiteSpace(st.TargetAutomationId) ? $"id={st.TargetAutomationId}"
                    : !string.IsNullOrWhiteSpace(st.TargetName) ? $"name=\"{st.TargetName}\""
                    : st.RelativeBounds is { IsEmpty: false } rb ? $"rel={rb.ToCompactString()}" : st.Keys ?? st.Arg ?? "";
                detailStack.Children.Add(new TextBlock
                {
                    Text = $"{si + 1}. {st.Action} {sel} {(st.Text is not null ? $"\"{st.Text}\"" : "")}".Trim(),
                    Foreground = Brush("Muted"),
                    FontFamily = (FontFamily)FindResource("MonoFont"),
                    FontSize = 10.5,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            var aliasBox = MakeTextBox(string.Join(", ", r.VoiceAliases), $"RoutineAliases_{Hash(r.Name)}");
            aliasBox.Margin = new Thickness(0, 5, 0, 4);
            var saveMeta = MakeButton("Save aliases", $"Save aliases for {r.Name}", "ActionButton");
            saveMeta.MinHeight = 26;
            saveMeta.HorizontalAlignment = HorizontalAlignment.Left;
            saveMeta.Click += (_, _) =>
            {
                var updatedAliases = aliasBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                _routines?.Save(r with { VoiceAliases = updatedAliases });
                RebuildRoutinesList();
            };
            detailStack.Children.Add(new TextBlock { Text = "Voice phrases (comma-separated):", Foreground = Brush("Secondary"), FontSize = 10.5, Margin = new Thickness(0, 4, 0, 2) });
            detailStack.Children.Add(aliasBox);
            detailStack.Children.Add(saveMeta);

            _routinesPanel.Children.Add(new Border
            {
                Background = Brush("Panel"),
                BorderBrush = Brush("Line"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 0, 6),
                Child = new Expander { Header = row, Content = detailStack },
            });
        }
    }

    private static string Hash(string s) => Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(s)).ToString(CultureInfo.InvariantCulture);

    private void RebuildSkillsList()
    {
        _skillsPanel.Children.Clear();
    }

    private void UpdateSecurityLevelUi()
    {
        var activeBg = Brush("Accent");
        var activeFg = Brush("AccentInk");
        var idleFg = Brush("Muted");

        _secSmartBtn.Background = _securityLevel == SecurityLevel.Smart ? activeBg : Brushes.Transparent;
        _secSmartBtn.Foreground = _securityLevel == SecurityLevel.Smart ? activeFg : idleFg;
        _secAskingBtn.Background = _securityLevel == SecurityLevel.Asking ? activeBg : Brushes.Transparent;
        _secAskingBtn.Foreground = _securityLevel == SecurityLevel.Asking ? activeFg : idleFg;
        _secTurboBtn.Background = _securityLevel == SecurityLevel.Turbo ? activeBg : Brushes.Transparent;
        _secTurboBtn.Foreground = _securityLevel == SecurityLevel.Turbo ? activeFg : idleFg;

        _securityHint.Text = _securityLevel switch
        {
            SecurityLevel.Asking => "Asking — requests your approval before every click, key press, or action.",
            SecurityLevel.Turbo => "Turbo — full access with no confirmations or guardrails for local Computer Use (external MCP remains human-approved).",
            _ => "Smart — AI decides when to check in, asking only before risky or sensitive actions.",
        };
    }

    private void ApplyToControls(ComputerUseSettings s)
    {
        _executionMode = s.IsLocalMode ? ComputerUseSettings.LocalMode : ComputerUseSettings.CloudMode;
        _localProfile = s.IsLocalFastProfile ? ComputerUseSettings.LocalFastProfile : ComputerUseSettings.LocalSmartProfile;
        _securityLevel = s.EffectiveSecurityLevel;
        UpdateModelStatus();
        UpdateSecurityLevelUi();
        SelectOption(_speedCombo, s.MouseSpeed);
        SelectOption(_whisperCombo, s.WhisperModel);
        string callVoice = string.IsNullOrWhiteSpace(s.LiveCallVoice) ? "en-US-AriaNeural" : s.LiveCallVoice;
        SelectOption(_callVoiceCombo, _callVoiceCombo.Items.OfType<Option<string>>().Any(option => option.Value == callVoice) ? callVoice : "offline");
        SelectOption(_micCombo, s.AudioDeviceName);
        _showLiveTextCheck.IsChecked = s.ShowLiveText;
        _bargeInCheck.IsChecked = s.LiveCallBargeIn;
        _guidedOnlyCheck.IsChecked = s.GuidedOnly;
        SelectOption(_postureCombo, s.Posture);
        _blackoutCheck.IsChecked = s.BlackoutSensitiveWindows;
        _backgroundModeCheck.IsChecked = s.BackgroundMode;
        _continuousVoiceCheck.IsChecked = s.ContinuousVoice;
        _voiceReplyCheck.IsChecked = s.EnableVoiceReply;
        _hideCapsuleCheck.IsChecked = s.HideCapsuleFromCapture;
        SelectOption(_labelAnchorCombo, LabelLayoutEngine.NormalizeAnchorName(s.EffectivePreferredLabelAnchor));
        PopulateCloudModelOptions(s.CloudModel ?? _chatGptAuth?.Current.SelectedModel ?? ChatGptSubscriptionAuth.DefaultModel,
            _chatGptAuth?.Current.CachedModels);
        SelectOption(_cloudThinkingCombo, s.CloudThinkingLevel);
        _maxStepsBox.Text = s.MaxSteps.ToString(CultureInfo.InvariantCulture);
        _ocrCheck.IsChecked = s.AutoOcrFallback;
        _cdpCheck.IsChecked = s.PreferCdp;
        _autoCdpCheck.IsChecked = s.AutoChromeCdp;
        _webcamCheck.IsChecked = s.EnableWebcamVision;
        _realtimeVoiceCheck.IsChecked = s.RealtimeVoiceEnabled;
        SelectOption(_realtimeProviderCombo, string.IsNullOrWhiteSpace(s.RealtimeProvider) ? RealtimeVoiceClient.ProviderGemini : s.RealtimeProvider);
        _customInstructionsBox.Text = s.CustomInstructions ?? "";
        _error.Visibility = Visibility.Collapsed;
    }

    private async Task SaveAndCloseAsync(Button saveButton)
    {
        if (!int.TryParse(_maxStepsBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxSteps) || maxSteps < 0 || maxSteps > 500)
        {
            _error.Text = "Max turns (in Advanced) must be between 0 and 500.";
            _error.Visibility = Visibility.Visible;
            return;
        }

        // Validate external MCP config BEFORE persisting Computer Use or Local Access settings.
        McpServerConfig[]? validatedMcp = null;
        if (_mcpClient is not null)
        {
            var (ok, err, servers) = McpConnectorClient.ValidateConfigJson(_mcpConfigBox.Text);
            if (!ok)
            {
                _error.Text = $"MCP servers config (in Advanced): {err}";
                _error.Visibility = Visibility.Visible;
                return;
            }
            validatedMcp = servers;
        }

        string chosenCloudModel = CurrentSelectedCloudModel();
        ThinkingLevel chosenCloudThinking = (_cloudThinkingCombo.SelectedItem as Option<ThinkingLevel>)?.Value ?? ThinkingLevel.Off;

        bool isLocalFast = string.Equals(_localProfile, ComputerUseSettings.LocalFastProfile, StringComparison.OrdinalIgnoreCase);
        Settings = Settings with
        {
            ExecutionMode = _executionMode,
            LocalProfile = isLocalFast ? ComputerUseSettings.LocalFastProfile : ComputerUseSettings.LocalSmartProfile,
            CloudModel = string.IsNullOrWhiteSpace(chosenCloudModel) ? null : chosenCloudModel,
            CloudThinkingLevel = chosenCloudThinking,
            ActiveComboId = null,
            PreferredModelSlot = null,
            VisionQaModelSlot = null,
            EnableVocaelaSidecar = isLocalFast,
            MouseSpeed = (_speedCombo.SelectedItem as Option<MouseSpeed>)?.Value ?? MouseSpeed.Fast,
            WhisperModel = (_whisperCombo.SelectedItem as Option<string>)?.Value ?? "parakeet",
            LiveCallVoice = (_callVoiceCombo.SelectedItem as Option<string>)?.Value ?? "en-US-AriaNeural",
            LiveCallBargeIn = _bargeInCheck.IsChecked == true,
            ShowLiveText = _showLiveTextCheck.IsChecked == true,
            AudioDeviceName = (_micCombo.SelectedItem as Option<string?>)?.Value,
            MaxSteps = maxSteps,
            GuidedOnly = _guidedOnlyCheck.IsChecked == true,
            SecurityLevel = _securityLevel,
            FullAccess = _securityLevel == SecurityLevel.Turbo,
            Posture = (_postureCombo.SelectedItem as Option<ExecutionPosture>)?.Value ?? ExecutionPosture.Drive,
            BlackoutSensitiveWindows = _blackoutCheck.IsChecked == true,
            BackgroundMode = _backgroundModeCheck.IsChecked == true,
            AutoOcrFallback = _ocrCheck.IsChecked == true,
            PreferCdp = _cdpCheck.IsChecked == true,
            AutoChromeCdp = _autoCdpCheck.IsChecked == true,
            ContinuousVoice = _continuousVoiceCheck.IsChecked == true,
            EnableVoiceReply = _voiceReplyCheck.IsChecked == true,
            EnableWebcamVision = _webcamCheck.IsChecked == true,
            RealtimeVoiceEnabled = _realtimeVoiceCheck.IsChecked == true,
            RealtimeProvider = (_realtimeProviderCombo.SelectedItem as Option<string>)?.Value ?? RealtimeVoiceClient.ProviderGemini,
            HideCapsuleFromCapture = _hideCapsuleCheck.IsChecked == true,
            PreferredLabelAnchor = (_labelAnchorCombo.SelectedItem as Option<string>)?.Value ?? "center",
            CustomInstructions = _customInstructionsBox.Text.Trim(),
        };

        if (_mcpClient is not null && validatedMcp is not null)
        {
            try { _mcpClient.SaveConfig(validatedMcp); }
            catch (Exception ex)
            {
                _error.Text = $"Could not save mcp-clients.json: {ex.Message}";
                _error.Visibility = Visibility.Visible;
                return;
            }
        }

        if (_saveCuMcp is not null)
        {
            saveButton.IsEnabled = false;
            try
            {
                string? cuMcpErr = await _saveCuMcp(_cuMcpCheck.IsChecked == true, null);
                if (!string.IsNullOrEmpty(cuMcpErr))
                {
                    _error.Text = $"Computer Use MCP: {cuMcpErr}";
                    _error.Visibility = Visibility.Visible;
                    return;
                }
            }
            catch (Exception ex)
            {
                _error.Text = $"Computer Use MCP: {PrivacyRedactor.RedactForLog(ex.Message)}";
                _error.Visibility = Visibility.Visible;
                return;
            }
            finally
            {
                if (!_isClosed) saveButton.IsEnabled = true;
            }
        }
        if (!_isClosed) DialogResult = true;
    }

    // Notice: NO local Foreground set on TabItem or header TextBlock so Theme.xaml triggers
    // cleanly switch selected tab text to crisp black (#000000) on the solid white (#FFFFFF) pill!
    private static TabItem MakeTab(string title, UIElement content) => new()
    {
        Header = title,
        Content = content,
        Background = Brushes.Transparent,
    };

    private static ScrollViewer WrapScroll(UIElement child) => new()
    {
        Content = child,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Margin = new Thickness(0, 4, 0, 0),
    };

    private Border SectionCard(string title, params UIElement[] items)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = title,
            Foreground = Brush("Ink"),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
        });
        foreach (UIElement item in items) stack.Children.Add(item);
        return new Border
        {
            Background = Brush("Panel"),
            BorderBrush = Brush("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(13, 11, 13, 11),
            Margin = new Thickness(0, 0, 0, 9),
            Child = stack,
        };
    }

    private TextBox MakeTextBox(string initial, string autoId, bool multiLine = false)
    {
        var box = new TextBox
        {
            Style = Theme("FieldTextBox"),
            Text = initial,
            MinHeight = multiLine ? 52 : 31,
            AcceptsReturn = multiLine,
            TextWrapping = multiLine ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalContentAlignment = multiLine ? VerticalAlignment.Top : VerticalAlignment.Center,
            VerticalScrollBarVisibility = multiLine ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden,
        };
        AutomationProperties.SetAutomationId(box, autoId);
        return box;
    }

    private static void SelectOption<T>(ComboBox box, T value)
    {
        var match = box.Items.OfType<Option<T>>().FirstOrDefault(o => EqualityComparer<T>.Default.Equals(o.Value, value));
        box.SelectedItem = match ?? (box.Items.Count > 0 ? box.Items[0] : null);
    }

    private CheckBox MakeCheck(string label, string autoId)
    {
        var check = new CheckBox
        {
            Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
            Margin = new Thickness(0, 2, 0, 6),
        };
        AutomationProperties.SetAutomationId(check, autoId);
        return check;
    }

    private FrameworkElement Labeled(string label, FrameworkElement control) => new StackPanel
    {
        Margin = new Thickness(0, 0, 0, 7),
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
        left.Margin = new Thickness(0, 0, 6, 4);
        right.Margin = new Thickness(6, 0, 0, 4);
        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        g.Children.Add(left);
        g.Children.Add(right);
        return g;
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

    private sealed record Option<T>(T Value, string Label) { public override string ToString() => Label; }
}
