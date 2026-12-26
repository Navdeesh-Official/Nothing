using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace Nothing;

public partial class MainWindow
{
    private WorkspaceTools _workspaceTools = null!;
    private ToggleButton _firstTool = null!;
    private Button? _cuButton;
    private Nothing.ComputerUse.ComputerUseController? _computerUse;

    internal void ToggleComputerUseHud() => _computerUse?.ToggleHud();
    internal void ToggleLiveCall() => _computerUse?.ToggleLiveCall();

    private void InitializeComputerUse()
    {
        var initial = _state.ComputerUse ?? Nothing.ComputerUse.ComputerUseSettings.Default;
        _computerUse = new Nothing.ComputerUse.ComputerUseController(
            _paths,
            _workspaceTools.DirectoryPath,
            _engine,
            initial,
            () => SelectedModel,
            () => _state.CpuOnly,
            () => QwenReasoning,
            updated =>
            {
                _state = _state with { ComputerUse = updated };
                _store.Save(_state);
            },
            () => _catalog.Slots
                .Where(s => s.IsAvailable && !s.IsRemote && s.Vision && !Nothing.ComputerUse.VocaelaAdapter.IsVocaelaModel(s) && !s.UsesInferSsd)
                .OrderBy(Nothing.ComputerUse.ComputerUseController.EstimateFootprintBytes)
                .FirstOrDefault() ?? _catalog.FindVision(),
            () => _catalog.Slots.Select(s => s.RemoteProvider is { } rp
                ? s with { RemoteProvider = rp with { DefaultThinking = CurrentProviderThinking(rp) } }
                : s).ToArray(),
            ShowComputerUseSettings,
            recordToHistory: null,
            appMemory: _memory);
    }

    private void ShowComputerUseSettings()
    {
        if (_alertOpen || _quitting) return;
        var current = _state.ComputerUse ?? Nothing.ComputerUse.ComputerUseSettings.Default;
        ModelSlot[] liveSlots = _catalog.Slots.Select(s => s.RemoteProvider is { } rp
            ? s with { RemoteProvider = rp with { DefaultThinking = CurrentProviderThinking(rp) } }
            : s).ToArray();
        string hkSummary = $"HUD: {_shortcuts[ShortcutAction.ComputerUse].Label}   ·   Live Call: {_shortcuts[ShortcutAction.LiveCall].Label}";
        Action? deferred = null;
        Nothing.ComputerUse.ComputerUseSettingsWindow? dialog = null;
        dialog = new Nothing.ComputerUse.ComputerUseSettingsWindow(
            this, current, liveSlots, _shortcuts[ShortcutAction.Dismiss],
            _computerUse?.Routines,
            r => { if (_computerUse is not null) _ = _computerUse.RunRoutineAsync(r); },
            hkSummary,
            () => { deferred = ShowShortcutSettings; dialog!.DialogResult = false; },
            _computerUse?.McpClient,
            editModelsModal: owner => EditProvidersModal(owner),
            openProvidersFallback: () => { deferred = ShowProviderSettings; dialog!.DialogResult = false; },
            skills: _computerUse?.Skills,
            openMemory: () => { deferred = ShowMemorySettings; dialog!.DialogResult = false; },
            chatGptAuth: _engine.ChatGptAuth,
            getLocalAccess: () => CurrentLocalAccess,
            saveCuMcp: SaveComputerUseMcpSettingsAsync);
        if (ShowSettingsDialog(dialog, refocusComposer: deferred is null) == true)
        {
            _state = _state with { ComputerUse = dialog.Settings };
            _store.Save(_state);
            _engine.ChatGptAuth.UpdateSelection(dialog.Settings.CloudModel, dialog.Settings.CloudThinkingLevel);
            ReloadCatalog(warm: false);
            _computerUse?.UpdateSettings(dialog.Settings);
        }
        deferred?.Invoke();
    }

    private void UseSpeechModel(string name)
    {
        var settings = (_state.ComputerUse ?? Nothing.ComputerUse.ComputerUseSettings.Default) with { WhisperModel = name };
        _state = _state with { ComputerUse = settings };
        _store.Save(_state);
        _computerUse?.UpdateSettings(settings);
    }

    private void DisposeComputerUse()
    {
        _computerUse?.Dispose();
        _computerUse = null;
    }

    private readonly Dictionary<ToolAccess, ToggleButton> _tools = [];

    private static void ToggleTool(ToggleButton button)
    {
        if (button.IsEnabled && button.IsVisible) button.IsChecked = button.IsChecked != true;
    }

    private async Task DictateAsync()
    {
        if (_computerUse is null) return;
        var voice = _computerUse.SharedVoice;
        if (voice.IsRecording) { voice.StopRecording(); return; }
        string model = (_state.ComputerUse ?? Nothing.ComputerUse.ComputerUseSettings.Default).WhisperModel;
        SetNotice("Listening…");
        try
        {
            string spoken = await Task.Run(() => voice.RecordAndTranscribeAsync(model, true, msg => Dispatcher.BeginInvoke(() => SetNotice(msg)), CancellationToken.None));
            if (!string.IsNullOrWhiteSpace(spoken))
            {
                _composer.InputText = string.IsNullOrWhiteSpace(_composer.InputText)
                    ? spoken : _composer.InputText.TrimEnd() + " " + spoken;
                _composer.FocusInput();
            }
            SetNotice(null);
        }
        catch (Exception ex) { SetNotice($"Voice error: {ex.Message}"); }
    }

    private void InitializeLaptopTools()
    {
        _workspaceTools = new();
        InitializeComputerUse();
        var toggles = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        toggles.Children.Add(new Border
        {
            Width = 1, Height = 16, Background = Brush("Line"), Margin = new Thickness(3, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        _firstTool = ToolButton(ToolAccess.PowerShell, "\uE756", "NothingPowerShellAccess", "PowerShell access");
        toggles.Children.Add(_firstTool);
        toggles.Children.Add(ToolButton(ToolAccess.WebSearch, "\uE774", "NothingWebSearchAccess", "Web search access"));
        toggles.Children.Add(ToolButton(ToolAccess.Artifacts, "\uE8A5", "NothingArtifactAccess", "Artifact creation access"));
        var micChatBtn = new Button
        {
            Style = StyleFor("IconButton"), Content = "\uE720", Margin = new Thickness(2, 0, 0, 0),
            ToolTip = "Voice input (shared local Whisper)",
        };
        AutomationProperties.SetName(micChatBtn, "Voice input for chat");
        AutomationProperties.SetAutomationId(micChatBtn, "NothingChatMic");
        micChatBtn.Click += async (_, _) => await DictateAsync();
        toggles.Children.Add(micChatBtn);
        _composer.ToolButtons.Content = toggles;

        var label = new StackPanel { Orientation = Orientation.Horizontal };
        label.Children.Add(new TextBlock
        {
            Text = "\uE8B7", Style = StyleFor("Glyph"), FontSize = 12, Margin = new Thickness(0, 0, 7, 0),
        });
        label.Children.Add(new TextBlock { Text = "Workspace", FontWeight = FontWeights.SemiBold });
        var workspace = new Button
        {
            Style = StyleFor("ActionButton"), Background = Brush("QuickField"), BorderBrush = Brush("QuickLine"),
            Content = label, Margin = new Thickness(0, 0, 5, 0), ToolTip = "Open Nothing Workspace",
        };
        AutomationProperties.SetName(workspace, "Open Nothing Workspace");
        workspace.Click += (_, _) => TryOpenWorkspace();

        var cuBtn = new Button
        {
            Style = StyleFor("IconButton"), Content = "\uE770", Margin = new Thickness(0, 0, 4, 0),
            ToolTip = $"Computer Use HUD ({_shortcuts[ShortcutAction.ComputerUse].Label})",
        };
        AutomationProperties.SetName(cuBtn, "Toggle Computer Use HUD");
        AutomationProperties.SetAutomationId(cuBtn, "NothingComputerUseToggle");
        cuBtn.Click += (_, _) => ToggleComputerUseHud();
        _cuButton = cuBtn;

        var settingsBtn = new Button
        {
            Style = StyleFor("IconButton"), Content = "\uE713", Margin = new Thickness(0, 0, 4, 0),
            ToolTip = "Settings",
        };
        AutomationProperties.SetName(settingsBtn, "Open settings");
        AutomationProperties.SetAutomationId(settingsBtn, "NothingOpenSettings");
        settingsBtn.Click += (_, _) => ShowAppSettings();

        var topButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        topButtons.Children.Add(settingsBtn);
        topButtons.Children.Add(cuBtn);
        topButtons.Children.Add(workspace);
        WorkspaceButtonSlot.Content = topButtons;
        RefreshLaptopShortcutHints();
    }

    private void RefreshLaptopShortcutHints()
    {
        _computerUse?.RefreshShortcutHints();
        if (_cuButton is not null)
            _cuButton.ToolTip = $"Computer Use HUD ({_shortcuts[ShortcutAction.ComputerUse].Label})";
    }

    private ToggleButton ToolButton(ToolAccess tool, string glyph, string automationId, string name)
    {
        var button = new ToggleButton
        {
            Style = StyleFor("ToolToggle"), Content = glyph, IsChecked = _state.EnabledTools.HasFlag(tool),
        };
        AutomationProperties.SetName(button, name);
        AutomationProperties.SetAutomationId(button, automationId);
        UpdateHint();
        _tools[tool] = button;
        button.Checked += Change;
        button.Unchecked += Change;
        return button;

        void UpdateHint()
        {
            string label = name.EndsWith(" access", StringComparison.Ordinal) ? name[..^7] : name;
            string hint = button.IsChecked == true ? $"{label} on. Click to turn off." : $"{label} off. Click to turn on.";
            button.ToolTip = hint;
            AutomationProperties.SetHelpText(button, hint);
        }

        void Change(object sender, RoutedEventArgs e)
        {
            bool enabled = button.IsChecked == true;
            ToolAccess access = enabled ? _state.EnabledTools | tool : _state.EnabledTools & ~tool;
            _state = _state with { EnabledTools = access };
            _store.Save(_state);
            UpdateHint();
            SetNotice(null);
            if (!enabled && _generation is { } run && run.EnabledTools.HasFlag(tool))
                Stop();
        }
    }

    private void FocusTools() => _firstTool.Focus();

    private void ShowShortcutSettings()
    {
        if (_alertOpen || _quitting) return;
        var dialog = new ShortcutSettingsWindow(this, _shortcuts, _hotkeys, UpdateShortcuts);
        _hotkeys.Recorder = keys => { if (dialog.IsActive) dialog.Record(keys); };
        try { ShowSettingsDialog(dialog); }
        finally { _hotkeys.Recorder = null; }
    }

    private string? UpdateShortcuts(Dictionary<ShortcutAction, Shortcut> bindings)
    {
        if (_hotkeys.Update(bindings) is { } error) return error;
        _shortcuts = bindings;
        var custom = Shortcuts.Options.Where(option => bindings[option.Action] != option.Default)
            .ToDictionary(option => option.Action, option => bindings[option.Action]);
        _state = _state with { Shortcuts = custom.Count == 0 ? null : custom };
        _store.Save(_state);
        RefreshShortcutHints();
        RefreshControls();
        return null;
    }

    private Task<bool> ApprovePowerShell(string command, CancellationToken cancellation) =>
        Dispatcher.InvokeAsync(() => ShowAlert("Review PowerShell command",
            "Nothing will run the command below under your Windows account. Review it before running it.",
            "Run command", "Cancel", $"Working folder\n{_workspaceTools.DirectoryPath}\n\n{command}",
            cancellation), DispatcherPriority.Normal, cancellation).Task;

    private void TryOpenWorkspace()
    {
        try { _workspaceTools.OpenWorkspace(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            ShowAlert("Couldn't open the workspace", "Check that Nothing Workspace is accessible from this account.", "Done");
        }
    }

    private FrameworkElement WorkspaceCard(WorkspaceActivity activity)
    {
        if (activity.File is { } name)
        {
            Button file = ArtifactButton(name);
            file.Margin = new Thickness(0, 0, 0, 8);
            if (activity.Detail is not { Length: > 0 } detail) return file;
            file.Margin = new Thickness(0, 0, 0, 3);
            return new StackPanel
            {
                Margin = new Thickness(0, 0, 0, 8),
                Children = { file, new TextBlock { Text = detail, Foreground = Brush("Muted"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap } },
            };
        }
        if (activity.IsOffice)
        {
            var label = new TextBlock
            {
                Text = activity.Detail is { Length: > 0 } detail ? $"{activity.Label} {detail}" : activity.Label,
                Foreground = Brush("Secondary"), FontSize = 12, TextWrapping = TextWrapping.Wrap,
            };
            AutomationProperties.SetAutomationId(label, "NothingOfficeProgress");
            AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Polite);
            var progress = new StackPanel { Margin = new Thickness(0, 1, 0, 8), Children = { label } };
            if (activity.Pending) progress.Children.Add(new ProgressBar { Height = 2, IsIndeterminate = true,
                Foreground = Brush("Ink"), Background = Brush("Line"), Margin = new Thickness(0, 4, 0, 0) });
            return progress;
        }
        var card = new Expander
        {
            Header = activity.Label, Foreground = Brush("Secondary"), FontSize = 12,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 8),
            Content = new TextBox
            {
                Text = activity.Detail ?? "", IsReadOnly = true, FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont"),
                Foreground = Brush("Ink"), Background = Brush("Panel"), BorderBrush = Brush("Line"),
                TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = 160, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 4, 0, 0),
            },
        };
        AutomationProperties.SetAutomationId(card, "NothingShellActivity");
        return card;
    }

    private Button ArtifactButton(string name)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new TextBlock { Text = "\uE8A5", Style = StyleFor("Glyph"), Margin = new Thickness(0, 0, 8, 0) });
        content.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 255 });
        var button = new Button
        {
            Content = content, Style = StyleFor("ActionButton"), Background = Brush("Raised"), BorderBrush = Brush("Line"),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0),
            ToolTip = "Open " + name,
        };
        AutomationProperties.SetName(button, "Open " + name);
        button.Click += (_, _) =>
        {
            try
            {
                if (_workspaceTools.OpenArtifact(name)) return;
                ShowAlert("File unavailable", $"Couldn't find {name} in Nothing Workspace.", "Done");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
            {
                if (ShowAlert("Couldn't open the file", $"Open {name} from Nothing Workspace with an app that supports this format.",
                    "Open workspace", "Done")) TryOpenWorkspace();
            }
        };
        return button;
    }
}
