using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Nothing;

public partial class MainWindow : Window
{
    private readonly AppPaths _paths;
    private readonly ChatStore _store;
    private readonly AppMemoryStore _memory;
    private readonly SemaphoreSlim _computeGate = new(1);
    private readonly InferenceEngine _engine;
    private readonly Composer _composer;
    private readonly ScrollViewer FeedScroll;
    private readonly DispatcherTimer _streamTimer;
    private readonly DesktopHotkeys _hotkeys;
    private Dictionary<ShortcutAction, Shortcut> _shortcuts;
    private volatile WorkspaceState _state;
    private volatile ModelCatalog _catalog = ModelCatalog.Empty;
    private bool _compact = true;
    private bool _quitting;
    private bool _allowClose;
    private bool _capturing;
    private bool _activatedOnce;
    private bool _alertOpen;
    private double _chatWidth = 1024;
    private double _chatHeight = 692;
    private Window? _notification;
    private Window? _imagePreview;
    private int _imagePreviewRequest;
    private string? _notice;
    private string? _catalogNotice;
    private string? _attachmentProgress;
    private Task? _attachmentTask;
    private CancellationTokenSource? _fileImport;
    private EngineStatus _engineStatus = new("Starting…");

    internal MainWindow(AppPaths paths)
    {
        _paths = paths;
        _store = new(paths);
        _memory = new(paths.Data);
        _state = _store.Load();
        (_state.Appearance ?? new Appearance()).Apply();
        _shortcuts = Shortcuts.Load(_state.Shortcuts);
        if (Shortcuts.Conflict(_shortcuts) is not null) _shortcuts = Shortcuts.Load();
        _engine = new(paths, _store, _computeGate);
        _engine.ChatGptAuth.StateChanged += _ => Dispatcher.BeginInvoke(() => { if (!_quitting) ReloadCatalog(warm: false); });
        _store.SaveFailed += message => Dispatcher.BeginInvoke(() => SetNotice(message));

        InitializeComponent();
        Feed.CreateCard = MessageCard;
        Feed.ApplyTemplate();
        FeedScroll = (ScrollViewer)Feed.Template.FindName("FeedScroll", Feed);
        _composer = new Composer();
        InitializeThinking();
        QuickComposer.Content = _composer;
        _composer.Changed += OnDraftChanged;
        _composer.Submitted += Submit;
        _composer.Stopped += Stop;
        _composer.CaptureRequested += () => _ = CaptureAsync();
        _composer.FileRequested += RequestFiles;
        _composer.ModelRequested += ShowModels;
        _composer.EditCanceled += CancelEdit;
        _composer.PhotoOpened += photo => PreviewPhoto(photo.Photo, Desktop.Preview(photo.Bytes));
        _composer.PhotoRemoved += photo =>
        {
            CurrentDraft.Photos.Remove(photo);
            RefreshDraft();
            _composer.FocusInput();
        };
        _composer.DocumentRemoved += document =>
        {
            CurrentDraft.Documents.Remove(document);
            RefreshDraft();
            _composer.FocusInput();
        };
        _streamTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(64), DispatcherPriority.Background,
            (_, _) => _ = UpdateStreamAsync(), Dispatcher);
        _streamTimer.Stop();
        IsVisibleChanged += (_, _) => RefreshStreamTimer();
        InitializeWindowFrame();

        _hotkeys = new DesktopHotkeys(ToggleOverlay, () => _ = CaptureAsync(), _shortcuts
#if NOTHING_LAPTOP
            , ToggleComputerUseHud, ToggleLiveCall
#endif
            );
        RefreshShortcutHints();
#if NOTHING_LAPTOP
        InitializeLaptopTools();
        InitializeImageMode();
#endif
        InitializeLocalAccess();
    }

    internal void Start(bool background)
    {
        _state = _state with { ActiveChat = null };
        ReloadCatalog(warm: false);
        StartLocalAccess();
        RefreshChats(scroll: true);
        RefreshDraft();
        ApplyMode(true, Desktop.ActiveScreen());
        if (!background) Reveal(true);
        ScheduleWarmup();
        if (_state.AutoCheckUpdates)
            _ = CheckUpdatesSilentlyAsync();
    }

    private async Task CheckUpdatesSilentlyAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(9));
            if (_quitting) return;
            UpdateCheckResult res = await AppUpdater.CheckForUpdateAsync(_paths.Root);
            if (!_quitting && res.UpdateAvailable && res.Latest is { } info)
                _ = Dispatcher.BeginInvoke(() => SetNotice($"Nothing v{info.VersionText} is available — open Settings → Software updates."));
        }
        catch { }
    }

    internal void Reveal(bool? compact = null)
    {
        if (_quitting || _capturing || _alertOpen) return;
        var screen = Desktop.ActiveScreen();
        bool modeChange = compact.HasValue && _compact != compact.Value;
        bool hidden = !IsVisible;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        // Full chat reopens where it was left. The overlay always opens on the active screen.
        bool place = modeChange || !_activatedOnce || hidden && (_compact || !Desktop.IsOnScreen(this));
        if (place) ApplyMode(compact ?? _compact, screen);
        if (hidden)
        {
            Opacity = 0;
            Show();
        }
        if (place)
        {
            UpdateLayout();
            Desktop.Place(this, screen);
            if (_compact) FitQuickFeed(Desktop.WorkspaceSize(screen));
            UpdateLayout();
            Desktop.Place(this, screen);
        }
        Opacity = 1;
        _activatedOnce = true;
        Desktop.Focus(this);
        _composer.FocusInput();
        if (modeChange) ScrollToEnd();
        if ((modeChange || hidden) && SystemParameters.ClientAreaAnimation)
        {
            UIElement body = _compact ? QuickView : FullView;
            body.BeginAnimation(OpacityProperty, new DoubleAnimation(0.78, 1, TimeSpan.FromMilliseconds(100))
            { FillBehavior = FillBehavior.Stop });
        }
    }

    private void ApplyMode(bool compact, Forms.Screen screen)
    {
        _compact = compact;
        var work = Desktop.WorkspaceSize(screen);
        SizeToContent = SizeToContent.Manual;
        ApplyFrame(compact, work);
        Width = Math.Min(compact ? 680 : _chatWidth, Math.Max(280, work.Width - 26));
        Height = Math.Min(compact ? 145 : _chatHeight, Math.Max(280, work.Height - 26));
        QuickView.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        FullView.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        RefreshSidebar();
        Sidebar.Width = Width < 720 ? 166 : 218;
        Topmost = compact && _library is null;
        Shell.Background = Brush(compact ? "QuickGlass" : "Frame");
        Shell.BorderBrush = Brush(compact ? "QuickLine" : "Line");
        ModeButton.Background = Brush(compact ? "QuickField" : "Panel");
        ModeButton.BorderBrush = Brush(compact ? "QuickLine" : "Line");
        ModeGlyph.Text = compact ? "\uE740" : "\uE73F";
        ModeText.Text = compact ? "Chat" : "Overlay";
        AutomationProperties.SetName(ModeButton, compact ? "Switch to full chat" : "Switch to compact overlay");
        RefreshWordmark();
        if (compact && QuickComposer.Content is null)
        {
            FullComposer.Content = null;
            QuickComposer.Content = _composer;
        }
        if (!compact && FullComposer.Content is null)
        {
            QuickComposer.Content = null;
            FullComposer.Content = _composer;
        }
        _composer.ApplyMode(compact);
        RefreshHideHint();
        if (compact) SizeToContent = SizeToContent.Height;
        RefreshStreamTimer();
        RefreshControls();
    }

    private void ToggleOverlay()
    {
        if (_quitting || _capturing || _alertOpen) return;
        if (IsVisible && IsActive) HideNothing();
        else Reveal(true);
    }

    private void AttachClick(object sender, RoutedEventArgs e) => RequestFiles();
    private void ComputerClick(object sender, RoutedEventArgs e) => ToggleComputerUseHud();

    private void RequestFiles()
    {
        if (_attachmentTask is not { IsCompleted: false }) _attachmentTask = AddFilesAsync();
    }

    private void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (_quitting) return;
        Shortcut keys = Shortcut.Pressed(e);
        ShortcutOption? match = Shortcuts.Options.FirstOrDefault(option => option.Action switch
        {
            _ when option.Scope != ShortcutScope.Main => false,
            ShortcutAction.Overlay => false,
#if NOTHING_LAPTOP
            ShortcutAction.ComputerUse or ShortcutAction.LiveCall => false,
#endif
            ShortcutAction.Sidebar when _compact => false,
            ShortcutAction.SaveName when !RenameField.IsVisible => false,
            _ when option.Composer && !_composer.Prompt.IsKeyboardFocusWithin => false,
#if !NOTHING_LAPTOP
            ShortcutAction.FocusTools => false,
#endif
            _ => _shortcuts[option.Action].Matches(keys),
        });
        if (match is null) return;
        e.Handled = true;
        if (e.IsRepeat && match.Action != ShortcutAction.NewLine) return;
        switch (match.Action)
        {
            case ShortcutAction.Capture: _ = CaptureAsync(); break;
            case ShortcutAction.View: Reveal(!_compact); break;
            case ShortcutAction.Sidebar: ToggleSidebar(); break;
            case ShortcutAction.NewChat: NewChat(); break;
            case ShortcutAction.DeleteChat: DeleteChat(); break;
            case ShortcutAction.Stop: Stop(); break;
            case ShortcutAction.Quit: _ = QuitAsync(); break;
#if NOTHING_LAPTOP
            case ShortcutAction.Settings: ShowAppSettings(); break;
            case ShortcutAction.Shortcuts: ShowShortcutSettings(); break;
            case ShortcutAction.Workspace: TryOpenWorkspace(); break;
            case ShortcutAction.Attach: RequestFiles(); break;
            case ShortcutAction.Rename: StartRename(); break;
            case ShortcutAction.Models: ShowModels(); break;
            case ShortcutAction.Reload: ReloadCatalog(warm: true); break;
            case ShortcutAction.Folder: OpenModelsFolder(); break;
            case ShortcutAction.Providers: ShowProviderSettings(); break;
            case ShortcutAction.Memory: ShowMemorySettings(); break;
            case ShortcutAction.LocalApi: ShowLocalAccessSettings(); break;
            case ShortcutAction.Updates: ShowUpdateSettings(); break;
            case ShortcutAction.Automation: ShowComputerUseSettings(); break;
            case ShortcutAction.ImageSettings: ShowImageSettings(); break;
            case ShortcutAction.ImageMode: ToggleTool(_imageModeButton); break;
            case ShortcutAction.Reasoning: ToggleTool(_composer.ThinkingButton); break;
            case ShortcutAction.ChatDictation: _ = DictateAsync(); break;
            case ShortcutAction.Search: ToggleTool(_tools[ToolAccess.WebSearch]); break;
            case ShortcutAction.Artifacts: ToggleTool(_tools[ToolAccess.Artifacts]); break;
            case ShortcutAction.Shell: ToggleTool(_tools[ToolAccess.PowerShell]); break;
            case ShortcutAction.FocusTools: FocusTools(); break;
#endif
            case ShortcutAction.Send: Submit(); break;
            case ShortcutAction.NewLine: _composer.InsertNewLine(); break;
            case ShortcutAction.Dismiss:
                if (RenameField.IsVisible) EndRename(save: false);
                else if (CurrentDraft.EditedMessage.HasValue) CancelEdit();
                else if (_compact) HideNothing();
                break;
            case ShortcutAction.SaveName: EndRename(save: true); break;
            case >= ShortcutAction.Model0 and <= ShortcutAction.Model9: SelectSlot(match.Action - ShortcutAction.Model0); break;
        }
    }

    private string ShortcutText(ShortcutAction action) => _shortcuts[action].Label;

    private void RefreshShortcutHints()
    {
        Shortcuts.Current = _shortcuts;
        ModeKey.Text = ShortcutText(ShortcutAction.View);
        ModeButton.ToolTip = $"Switch view ({ModeKey.Text})";
        NewChatButton.ToolTip = $"New chat ({ShortcutText(ShortcutAction.NewChat)})";
        QuickNewChat.ToolTip = NewChatButton.ToolTip;
        RefreshHideHint();
#if NOTHING_LAPTOP
        RefreshLaptopShortcutHints();
#endif
        RenameField.ToolTip = $"Save the name with {ShortcutText(ShortcutAction.SaveName)}";
        CaptureKey.Text = _hotkeys.CaptureGesture ?? ShortcutText(ShortcutAction.Capture);
        EmptyCapture.ToolTip = $"Capture screen ({CaptureKey.Text})";
        _composer.SetShortcuts(ShortcutText(ShortcutAction.Send), ShortcutText(ShortcutAction.NewLine), ShortcutText(ShortcutAction.Stop));
        RefreshSidebar();
    }

    private void RefreshWordmark() => Wordmark.Effect = _compact && _state.Appearance is not { Light: true }
        ? new System.Windows.Media.Effects.DropShadowEffect { Color = Colors.Black, ShadowDepth = 1, BlurRadius = 4, Opacity = 0.85 }
        : null;

    private void RefreshHideHint() =>
        HideButton.ToolTip = _compact ? $"Hide overlay ({ShortcutText(ShortcutAction.Dismiss)})" : "Close to tray";

    private void RefreshSidebar()
    {
        Sidebar.Visibility = !_compact && _state.SidebarOpen ? Visibility.Visible : Visibility.Collapsed;
        SidebarButton.Visibility = _compact ? Visibility.Collapsed : Visibility.Visible;
        string action = _state.SidebarOpen ? "Hide sidebar" : "Show sidebar";
        SidebarButton.ToolTip = $"{action} ({ShortcutText(ShortcutAction.Sidebar)})";
        AutomationProperties.SetName(SidebarButton, action);
    }

    private void ToggleSidebar()
    {
        _state = _state with { SidebarOpen = !_state.SidebarOpen };
        _store.Save(_state);
        RefreshSidebar();
    }

    private void RefreshControls()
    {
        ModelSlot? model = SelectedModel;
        bool busy = _generation is not null;
        var draft = CurrentDraft;
        _composer.SetModel(model, model is { Slot: >= 0 and <= 9 } ? ShortcutText(Shortcuts.Model(model.Slot)) : "");
        RefreshThinkingMode(model);
#if NOTHING_LAPTOP
        RefreshImageTools();
#endif
        _composer.SetState(CanSend(model, draft), busy,
            _capturing, draft.EditedMessage.HasValue, $"Capture screen ({_hotkeys?.CaptureGesture ?? ShortcutText(ShortcutAction.Capture)})");
        EmptyCapture.IsEnabled = !_capturing;
        EngineLabel.Text = _engineStatus.Text;
        StatusDot.Fill = Brush(_engineStatus.Ready ? "Good" : "Accent");
        string? notice = _notice ?? _catalogNotice ?? _store.Notice;
        Banner.Visibility = notice is null && _attachmentProgress is null ? Visibility.Collapsed : Visibility.Visible;
        BannerText.Text = notice ?? _attachmentProgress;
        BannerText.Foreground = Brush(notice is null ? "Secondary" : "Warning");
        QuickStatusPanel.Visibility = notice is not null || _attachmentProgress is not null || !(busy || _engineStatus.Ready || model is null)
            ? Visibility.Visible : Visibility.Collapsed;
        QuickStatus.Text = notice ?? _attachmentProgress ?? _engineStatus.Text;
        QuickStatus.Foreground = Brush(notice is null ? "Secondary" : "Warning");
    }

    private bool CanSend(ModelSlot? model, Draft draft)
    {
        if (_capturing || _generation is not null) return false;
        bool hasPrompt = !string.IsNullOrWhiteSpace(draft.Text);
#if NOTHING_LAPTOP
        if (_state.ImageMode && draft.Documents.Count == 0) return hasPrompt;
#endif
        return model is not null && (hasPrompt || draft.Photos.Count > 0 || draft.Documents.Count > 0);
    }

    private void SetNotice(string? message)
    {
        _notice = message;
        RefreshControls();
    }

    private void ReloadCatalog(bool warm)
    {
        ModelSlot? previous = SelectedModel;
        try
        {
            _catalog = ModelCatalog.Load(_paths)
                .WithRemoteProviders(_state.Providers)
                .WithChatGptSubscription(_engine.ChatGptAuth.Current, _state.ComputerUse?.CloudThinkingLevel);
            _catalogNotice = SelectedModel is null
                ? "No model yet. Open Settings → Model library to download one, or connect ChatGPT or an API provider."
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidDataException)
        {
            _catalog = ModelCatalog.Empty
                .WithRemoteProviders(_state.Providers)
                .WithChatGptSubscription(_engine.ChatGptAuth.Current, _state.ComputerUse?.CloudThinkingLevel);
            _catalogNotice = "Couldn't read Models/models.json. Check the model list and try Reload models.";
            Trace.WriteLine(error.Message);
        }
        RefreshControls();
        if (warm || (_activatedOnce && previous != SelectedModel))
        {
            if (warm) SetNotice(null);
            if (_generation is null) ScheduleWarmup();
        }
    }

    private void SelectSlot(int slot)
    {
        if (_catalog.Find(slot) is { } model)
        {
            if (model.IsComputerUseOnly)
            {
                SetNotice($"{model.DisplayName} is reserved for Computer Use.");
                return;
            }
            SelectModel(model);
        }
        else
        {
            var unavailable = _catalog.Slots.FirstOrDefault(model => model.Slot == slot);
            SetNotice(unavailable?.MissingFile is { } missing
                ? $"Missing {missing} in {(unavailable.UsesInferSsd ? "the local InferSSD installation" : "Models")}."
                : $"No model is assigned to {ShortcutText(Shortcuts.Model(slot))}.");
        }
    }

    private void SelectModel(ModelSlot model)
    {
        ModelSlot? previous = SelectedModel;
        _state = _state with { PreferredSlot = model.Slot };
        _store.Save(_state);
        _engine.ClearGpuFailures(model.File);
        SetNotice(null);
        if (_generation is null && (previous != model || !_engineStatus.Ready)) ScheduleWarmup();
    }

    private void SwitchBackend()
    {
        _state = _state with { CpuOnly = !_state.CpuOnly };
        _store.Save(_state);
        _engine.ClearGpuFailures();
        SetNotice(null);
        if (_generation is null) ScheduleWarmup();
    }

    private void ShowModels()
    {
#if NOTHING_LAPTOP
        if (_state.ImageMode) { ShowImageSettings(); return; }
#endif
        var menu = new ContextMenu { PlacementTarget = _composer.ModelButton, Placement = PlacementMode.Top, MinWidth = 285 };
        ModelSlot[] localSlots = _catalog.Slots.Where(m => !m.IsRemote && !m.IsComputerUseOnly).ToArray();
        ModelSlot[] remoteSlots = _catalog.Slots.Where(m => m.IsRemote).ToArray();
        foreach (ModelSlot model in localSlots)
        {
            var details = new StackPanel();
            var label = new TextBlock
            {
                Text = model.DisplayName + (model == SelectedModel ? "  ✓" : ""),
                FontWeight = model == SelectedModel ? FontWeights.SemiBold : FontWeights.Normal,
                FontSize = 13,
            };
            details.Children.Add(label);
            string description = model.MissingFile is { } missing ? $"Needs {missing}"
                : $"{(model.Vision ? "Text + vision" : "Text")}{(model.Quantization is { Length: > 0 } q ? $" · {q}" : "")}";
            details.Children.Add(new TextBlock { Text = description, Foreground = Brush("Muted"), FontSize = 11 });
            string gesture = model.Slot is >= 0 and <= 9 ? ShortcutText(Shortcuts.Model(model.Slot)) : "";
            var item = new MenuItem { Header = details, InputGestureText = gesture, IsEnabled = model.IsAvailable };
            AutomationProperties.SetName(item, $"{model.DisplayName}, {description}");
            item.Click += (_, _) => SelectModel(model);
            menu.Items.Add(item);
        }
        if (remoteSlots.Length > 0)
        {
            if (localSlots.Length > 0) menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "3rd-party providers", IsEnabled = false, FontSize = 11 });
            foreach (ModelSlot model in remoteSlots)
            {
                ProviderConfig rp = model.RemoteProvider!;
                var details = new StackPanel();
                details.Children.Add(new TextBlock
                {
                    Text = model.DisplayName + (model == SelectedModel ? "  ✓" : ""),
                    FontWeight = model == SelectedModel ? FontWeights.SemiBold : FontWeights.Normal,
                    FontSize = 13,
                });
                string thinkLbl = ProviderPresets.ThinkingLabel(CurrentProviderThinking(rp));
                string cap = rp.SupportsVision ? "Text + vision" : "Text";
                string description = model.MissingFile is { } missing
                    ? $"{rp.Name} · Needs {missing}"
                    : $"{rp.Name} · {cap} · Thinking: {thinkLbl}";
                details.Children.Add(new TextBlock { Text = description, Foreground = Brush("Muted"), FontSize = 11 });
                var item = new MenuItem { Header = details, IsEnabled = model.IsAvailable };
                AutomationProperties.SetName(item, $"{model.DisplayName}, {description}");
                item.Click += (_, _) => SelectModel(model);
                menu.Items.Add(item);

                // For local multi-model gateways (e.g. Ollama, LM Studio), expose all served models right in the switcher.
                if (ProviderUrls.IsLoopback(rp.EndpointUrl) && model.IsAvailable)
                {
                    var sub = new MenuItem { Header = $"   Switch {rp.Name} model…" };
                    var loading = new MenuItem { Header = "Loading models…", IsEnabled = false };
                    sub.Items.Add(loading);
                    bool loaded = false;
                    sub.SubmenuOpened += async (_, _) =>
                    {
                        if (loaded) return;
                        loaded = true;
                        var (ok, models, err) = await _engine.ListProviderModelsAsync(rp, CancellationToken.None);
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            if (_quitting) return;
                            sub.Items.Clear();
                            if (!ok || models.Length == 0)
                            {
                                sub.Items.Add(new MenuItem { Header = err ?? "No models returned", IsEnabled = false });
                                return;
                            }
                            foreach (string mid in models.Take(100))
                            {
                                string chosen = mid;
                                bool current = string.Equals(rp.Model, chosen, StringComparison.OrdinalIgnoreCase);
                                var mi = new MenuItem { Header = chosen, IsCheckable = true, IsChecked = current };
                                mi.Click += (_, _) => SwitchRemoteProviderModel(rp.Id, chosen, model.Slot);
                                sub.Items.Add(mi);
                            }
                            if (models.Length > 100)
                                sub.Items.Add(new MenuItem { Header = $"…+{models.Length - 100} more (use AI providers → Fetch)", IsEnabled = false });
                        });
                    };
                    menu.Items.Add(sub);
                }
            }
        }
        if (_catalog.Slots.Length > 0) menu.Items.Add(new Separator());
        Menu(menu, "Model library…", "", () => ShowModelLibrary());
        Menu(menu, "Settings…", "", ShowAppSettings);
        Menu(menu, "AI providers…", "", ShowProviderSettings);
        Menu(menu, "Reload models", "", () => ReloadCatalog(warm: true));
        menu.Items.Add(new Separator());
#if !NOTHING_LAPTOP
        Menu(menu, "Keyboard shortcuts", "", ShowShortcuts);
#endif
        Menu(menu, "Quit Nothing", ShortcutText(ShortcutAction.Quit), () => _ = QuitAsync());
        menu.IsOpen = true;
    }

#if !NOTHING_LAPTOP
    private void ShowShortcuts()
    {
        string summary = $"Open overlay    {_hotkeys.OpenGesture ?? "Run Nothing again"}\n" +
                         $"Capture screen  {_hotkeys.CaptureGesture ?? "Use the camera button"}\n" +
                         "Switch view     Ctrl+I\n" +
                         "Switch model    Ctrl+0–9\n" +
                         "Toggle sidebar  Ctrl+B\n" +
                         "New chat        Ctrl+N\n" +
                         "Delete chat     Ctrl+Shift+Delete\n" +
                         "Stop reply      Ctrl+.\n" +
                         "Quit            Ctrl+Q";
        ShowAlert("Keyboard shortcuts", "Use Enter to send and Shift+Enter for a new line.", "Done", details: summary);
    }
#endif

    private bool ShowAlert(string title, string message, string action, string? cancel = null, string? details = null,
        CancellationToken cancellation = default)
    {
        if (_quitting || cancellation.IsCancellationRequested) return false;
        bool restoreFocus = IsVisible;
        bool parentWasModal = _alertOpen;
        _alertOpen = true;
        try { return AlertWindow.Present(this, title, message, action, cancel, details, _shortcuts[ShortcutAction.Dismiss], cancellation); }
        finally
        {
            _alertOpen = parentWasModal;
            if (restoreFocus && IsVisible && !_quitting)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (!IsVisible || _quitting || _alertOpen) return;
                    Desktop.Focus(this);
                    _composer.FocusInput();
                }, DispatcherPriority.Input);
            }
        }
    }

    private void SwitchRemoteProviderModel(string providerId, string modelId, int slotNumber)
    {
        if (_state.Providers is not { Length: > 0 } existing) return;
        ProviderConfig[] updated = existing
            .Select(p => string.Equals(p.Id, providerId, StringComparison.OrdinalIgnoreCase) ? p with { Model = modelId } : p)
            .ToArray();
        _state = _state with { Providers = updated, PreferredSlot = slotNumber };
        _store.Save(_state);
        ReloadCatalog(warm: false);
        RefreshThinkingMode(SelectedModel);
        RefreshControls();
        SetNotice($"Switched to {modelId}");
    }

    private bool? ShowSettingsDialog(Window dialog, bool refocusComposer = true)
    {
        bool prevTopmost = Topmost;
        _alertOpen = true;
        // Drop MainWindow out of the topmost band so Settings never traps focus on Alt+Tab or click-outside!
        Topmost = false;
        dialog.Topmost = false;
        dialog.ShowInTaskbar = true;
        try { return dialog.ShowDialog(); }
        finally
        {
            _alertOpen = false;
            if (!_quitting)
                Topmost = _compact ? _library is null : prevTopmost;
            if (refocusComposer && IsVisible && !_quitting)
                _composer.FocusInput();
        }
    }

    private void ShowAppSettings()
    {
        if (_alertOpen || _quitting) return;
        ProviderConfig[] providers = _state.Providers ?? [];
        ChatGptAccountState chatGpt = _engine.ChatGptAuth.Current;
        string providersSummary = chatGpt.IsSignedIn
            ? $"ChatGPT ({chatGpt.SelectedModel}) · {providers.Length} API provider(s)"
            : providers.Length > 0
                ? $"{providers.Length} configured · connect ChatGPT in Computer Use"
                : "No providers configured · connect ChatGPT or add API keys";
        string localApiSummary = _localAccessError is { Length: > 0 } err
            ? $"Needs attention · {err}"
            : $"API {(_localAccess.ApiEnabled ? "On" : "Off")} · Image MCP {(_localAccess.McpEnabled ? "On" : "Off")} · CU MCP {(_localAccess.CuMcpEnabled ? "On" : "Off")} · 127.0.0.1:{LocalServer.Port}";
        string? cuSummary = null;
        string? imgSummary = null;
        string? hkSummary = null;
        bool? ir = null;
        Action<bool>? setIr = null;
#if NOTHING_LAPTOP
        var cu = _state.ComputerUse ?? Nothing.ComputerUse.ComputerUseSettings.Default;
        string cuCloudName = chatGpt.IsSignedIn
            ? $"Cloud ({(string.IsNullOrWhiteSpace(cu.CloudModel) ? chatGpt.SelectedModel : cu.CloudModel)})"
            : "Cloud (ChatGPT not connected)";
        string cuModelLabel = cu.IsLocalMode
            ? cu.IsLocalFastProfile
                ? $"Local · Fast ({Nothing.ComputerUse.ComputerUseController.SelectBestLocalModel(_catalog.Slots, SelectedModel, preferFast: true)?.DisplayName ?? "On-device"})"
                : $"Local · Smart ({Nothing.ComputerUse.ComputerUseController.SelectBestLocalModel(_catalog.Slots, SelectedModel, preferFast: false)?.DisplayName ?? "On-device"})"
            : cuCloudName;
        string safetyLabel = $"Security: {cu.EffectiveSecurityLevel}";
        cuSummary = $"{cuModelLabel} · {cu.MouseSpeed} cursor · {safetyLabel}";
        var img = _state.ImageOptions ?? new ImageSettings();
        imgSummary = $"{img.Width}×{img.Height} · {img.Steps} steps · {img.Encoding}";
        hkSummary = $"HUD: {_shortcuts[ShortcutAction.ComputerUse].Label} · Live Call: {_shortcuts[ShortcutAction.LiveCall].Label}";
        ir = _state.InteractiveReplies;
        setIr = value =>
        {
            _state = _state with { InteractiveReplies = value };
            _store.Save(_state);
        };
#endif
        string memorySummary = _state.MemoryDisabled
            ? "Paused · click to enable or manage"
            : _memory.SummaryText();
        string updatesSummary = $"Nothing v{AppUpdater.GetCurrentVersion()} · {AppUpdater.DetectInstalledEdition(_paths.Root)} · SHA-256 verified live updates";
        var dialog = new AppSettingsWindow(
            this,
            _shortcuts[ShortcutAction.Dismiss],
            providersSummary,
            localApiSummary,
            _state.CpuOnly,
            cpuOnly =>
            {
                if (_state.CpuOnly == cpuOnly) return;
                _state = _state with { CpuOnly = cpuOnly };
                _store.Save(_state);
                _engine.ClearGpuFailures();
                RefreshControls();
            },
            cuSummary,
            imgSummary,
            hkSummary,
            ir,
            setIr,
            memorySummary,
            updatesSummary, _state.Appearance ?? new Appearance(), appearance =>
            {
                appearance.Apply();
                _state = _state with { Appearance = appearance };
                _store.Save(_state);
                RefreshWordmark();
            });

        AppSettingsSection picked = AppSettingsSection.None;
        if (ShowSettingsDialog(dialog, refocusComposer: false) == true)
            picked = dialog.SelectedSection;
        if (picked == AppSettingsSection.None && IsVisible && !_quitting)
            _composer.FocusInput();

        switch (picked)
        {
            case AppSettingsSection.ModelLibrary: ShowModelLibrary(); break;
            case AppSettingsSection.Providers: ShowProviderSettings(); break;
            case AppSettingsSection.Memory: ShowMemorySettings(); break;
            case AppSettingsSection.LocalApi: ShowLocalAccessSettings(); break;
            case AppSettingsSection.Updates: ShowUpdateSettings(); break;
            case AppSettingsSection.ReloadModels: ReloadCatalog(warm: true); break;
            case AppSettingsSection.OpenModelsFolder: OpenModelsFolder(); break;
#if NOTHING_LAPTOP
            case AppSettingsSection.ComputerUse: ShowComputerUseSettings(); break;
            case AppSettingsSection.Images: ShowImageSettings(); break;
            case AppSettingsSection.Shortcuts: ShowShortcutSettings(); break;
#endif
        }
    }

    private ModelDownloads? _downloads;
    private ModelLibraryWindow? _library;

    private void ShowModelLibrary(string tab = "Discover")
    {
        if (_quitting) return;
        if (_library is null)
        {
            var library = new ModelLibrary(_paths);
            _library = new(library, _downloads ??= new(Dispatcher), new(
                () => _catalog, () => SelectedModel, SelectModel, () => ReloadCatalog(warm: false),
                async () =>
                {
                    await _engine.UnloadAsync();
#if NOTHING_LAPTOP
                    if (_computerUse is { } computerUse) await computerUse.SharedVoice.UnloadAsync();
#endif
                },
#if NOTHING_LAPTOP
                () => (_state.ComputerUse ?? Nothing.ComputerUse.ComputerUseSettings.Default).WhisperModel, UseSpeechModel, RefreshControls
#else
                () => "auto", _ => { }, RefreshControls
#endif
                ), _engine.DetectHardwareProfile(), HuggingFace.EngineSupport(_paths.Server(vulkan: false)), _shortcuts[ShortcutAction.Dismiss]);
            Topmost = false;
            _library.Closed += (_, _) =>
            {
                _library = null;
                if (!_quitting) Topmost = _compact;
            };
            _library.Show();
        }
        _library.Show(tab);
        if (_library.WindowState == WindowState.Minimized) _library.WindowState = WindowState.Normal;
        _library.Activate();
    }

    private void ShowUpdateSettings()
    {
        if (_alertOpen || _quitting) return;
        var dialog = new UpdateWindow(
            this,
            _paths.Root,
            _shortcuts[ShortcutAction.Dismiss],
            _state.AutoCheckUpdates,
            enabled =>
            {
                if (_state.AutoCheckUpdates == enabled) return;
                _state = _state with { AutoCheckUpdates = enabled };
                _store.Save(_state);
            });
        ShowSettingsDialog(dialog, refocusComposer: true);
    }

    private void ShowMemorySettings()
    {
        if (_alertOpen || _quitting) return;
        var dialog = new MemorySettingsWindow(
            this,
            _memory,
            !_state.MemoryDisabled,
            _shortcuts[ShortcutAction.Dismiss],
            enabled =>
            {
                _state = _state with { MemoryDisabled = !enabled };
                _store.Save(_state);
            });
        ShowSettingsDialog(dialog);
    }

    private ModelSlot[]? EditProvidersModal(Window owner)
    {
        var dialog = new ProviderSettingsWindow(owner, _state.Providers, _shortcuts[ShortcutAction.Dismiss]);
        if (dialog.ShowDialog() != true) return null;
        _state = _state with { Providers = dialog.Providers };
        _store.Save(_state);
        ReloadCatalog(warm: false);
        RefreshThinkingMode(SelectedModel);
        return _catalog.Slots.Select(s => s.RemoteProvider is { } rp
            ? s with { RemoteProvider = rp with { DefaultThinking = CurrentProviderThinking(rp) } }
            : s).ToArray();
    }

    private void ShowProviderSettings()
    {
        if (_alertOpen || _quitting) return;
        bool prevTopmost = Topmost;
        _alertOpen = true;
        Topmost = false;
        try { EditProvidersModal(this); }
        finally
        {
            _alertOpen = false;
            if (!_quitting) Topmost = _compact ? _library is null : prevTopmost;
            if (IsVisible && !_quitting) _composer.FocusInput();
        }
    }

    private void OpenModelsFolder()
    {
        try { Process.Start(new ProcessStartInfo(_paths.Models) { UseShellExecute = true }); }
        catch (Win32Exception) { SetNotice("Couldn't open the Models folder."); }
    }

    private async Task CaptureAsync()
    {
        if (_quitting || _capturing || _alertOpen) return;
        _capturing = true;
        bool compact = _compact || !IsVisible;
        Draft draft = CurrentDraft;
        _imagePreview?.Close();
        _notification?.Close();
        if (IsVisible) Hide();
        RefreshControls();
        try
        {
            await Task.Delay(100);
            var image = await Task.Run(() => { Desktop.DwmFlush(); return Desktop.Screenshot(); });
            draft.Photos.Add(image);
            PrepareVision();
        }
        catch (Exception error) when (error is Win32Exception or ExternalException or ArgumentException)
        {
            SetNotice("Couldn't capture the desktop. Try again from an unlocked Windows session.");
        }
        finally
        {
            _capturing = false;
            if (!_quitting)
            {
                RefreshDraft();
                Reveal(compact);
            }
        }
    }

    private async Task AddFilesAsync()
    {
        if (_quitting || _capturing) return;
        var dialog = new OpenFileDialog
        {
#if NOTHING_LAPTOP
            Title = "Attach files",
            Filter = DocumentImporter.Filter,
#else
            Title = "Attach images",
            Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tiff;*.tif;*.webp|All files|*.*",
#endif
            Multiselect = true,
        };
        if (dialog.ShowDialog(this) != true || _quitting) return;
        using var importing = new CancellationTokenSource();
        _fileImport = importing;
        _capturing = true;
        Draft draft = CurrentDraft;
        SetNotice(null);
        var errors = new List<string>();
        bool needVision = false;
#if NOTHING_LAPTOP
        IProgress<string> progress = new Progress<string>(message =>
        {
            if (_fileImport != importing || _quitting) return;
            _attachmentProgress = message;
            RefreshControls();
        });
#endif
        try
        {
            foreach (string path in dialog.FileNames)
            {
                importing.Token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path);
                _attachmentProgress = $"Reading {name}…";
                RefreshControls();
                try
                {
#if NOTHING_LAPTOP
                    if (!DocumentImporter.IsImage(path))
                    {
                        PendingDocument document = await Task.Run(() => DocumentImporter.ImportAsync(path,
                            progress.Report, importing.Token), importing.Token);
                        draft.Documents.Add(document);
                        needVision |= document.Document.HasVisuals;
                        if (_state.ImageMode && _generation is null) SetImageMode(false);
                        continue;
                    }
#endif
                    draft.Photos.Add(await Task.Run(() => Desktop.ImportPhoto(path)));
                    needVision = true;
                }
#if NOTHING_LAPTOP
                catch (DocumentImportException error) { errors.Add($"{name} · {error.Message}"); }
#endif
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or COMException or ArgumentException)
                {
                    Trace.WriteLine(error.Message);
                    errors.Add($"Couldn't open {name}. Check that the file opens in its usual app.");
                }
            }
            if (needVision && !_quitting && ReferenceEquals(draft, CurrentDraft)) PrepareVision();
            if (errors.Count > 0)
                SetNotice(string.Join(" ", errors.Take(2)) + (errors.Count > 2 ? $" {errors.Count - 2} other files couldn't be opened." : ""));
        }
        catch (OperationCanceledException) when (importing.IsCancellationRequested) { }
        finally
        {
            _fileImport = null;
            _attachmentProgress = null;
            _capturing = false;
            if (!_quitting) { RefreshDraft(); _composer.FocusInput(); }
        }
    }

    private void PrepareVision()
    {
#if NOTHING_LAPTOP
        if (_state.ImageMode) return;
#endif
        if (SelectedModel is { Vision: true }) SetNotice(null);
        else if (_catalog.FindVisionForChat() is { } vision) SelectModel(vision);
        else SetNotice("Add a vision model and its projector to send images or rendered documents.");
    }

    private void PreviewPhoto(Photo photo, BitmapSource bitmap)
    {
        _imagePreviewRequest++;
        _imagePreview?.Close();
        var bounds = Desktop.WorkspaceSize(Desktop.ActiveScreen());
        var window = new Window
        {
            Title = photo.Name, Owner = this, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = Math.Min(bounds.Width - 35, Math.Max(320, photo.Width + 20)),
            Height = Math.Min(bounds.Height - 35, Math.Max(220, photo.Height + 55)),
            Background = Brush("Frame"), Foreground = Brush("Ink"),
            Content = new Image { Source = bitmap, Stretch = Stretch.Uniform, Margin = new Thickness(8) },
        };
        window.KeyDown += (_, e) => { if (_shortcuts[ShortcutAction.Dismiss].Matches(Shortcut.Pressed(e))) window.Close(); };
        window.Closed += (_, _) => _imagePreview = null;
        _imagePreview = window;
        window.Show();
    }

    private async Task CopyAsync(string text)
    {
        if (_quitting || string.IsNullOrEmpty(text)) return;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                Notify("Copied", 680);
                return;
            }
            catch (ExternalException) { await Task.Delay(35); }
        }
        SetNotice("The clipboard is busy. Try copying again.");
        Notify("Clipboard busy", 1700, warning: true);
    }

    private async void Notify(string text, int ms, bool warning = false)
    {
        if (_quitting) return;
        _notification?.Close();
        var layout = new StackPanel { Orientation = Orientation.Horizontal };
        layout.Children.Add(new TextBlock
        {
            Text = warning ? "\uE7BA" : "\uE73E", FontFamily = (FontFamily)FindResource("IconFont"),
            Foreground = Brush(warning ? "Warning" : "Accent"), FontSize = 12, Margin = new Thickness(0, 0, 7, 0),
        });
        layout.Children.Add(new TextBlock { Text = text, FontSize = 12 });
        var window = new Window
        {
            Title = "Nothing notification", WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true, Background = Brushes.Transparent, Topmost = true, ShowInTaskbar = false,
            ShowActivated = false, Focusable = false, IsHitTestVisible = false, SizeToContent = SizeToContent.WidthAndHeight,
            Foreground = Brush("Ink"), FontFamily = (FontFamily)FindResource("UiFont"),
            Opacity = 0, Content = new Border
            {
                Child = layout, Background = Brush("QuickField"), BorderBrush = Brush("QuickLine"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(11, 6, 11, 7),
            },
        };
        window.SourceInitialized += (_, _) => Desktop.MakeToast(window);
        window.Closed += (_, _) => { if (_notification == window) _notification = null; };
        _notification = window;
        window.Show();
        window.UpdateLayout();
        Desktop.Place(window, Desktop.ActiveScreen(), toast: true);
        window.Opacity = 1;
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        await Task.Delay(ms);
        if (_notification == window) window.Close();
    }

    internal void EmergencyShutdown()
    {
        try { _warmup?.Cancel(); } catch { }
        try { _generation?.Cancel.Cancel(); } catch { }
#if NOTHING_LAPTOP
        try { _computerUse?.EmergencyTeardown(); } catch { }
#endif
        try { _engine?.EmergencyStop(); } catch { }
    }

    internal void PrepareForSessionEnd()
    {
        _allowClose = true;
        _quitting = true;
        _warmup?.Cancel();
        _fileImport?.Cancel();
        _transcriptLifetime.Cancel();
        _generation?.Cancel.Cancel();
        _localServer.Cancel();
#if NOTHING_LAPTOP
        _computerUse?.CancelPending();
        Nothing.ComputerUse.SystemCursorManager.EmergencyRestore();
#endif
    }

    internal async Task QuitAsync()
    {
        if (_quitting) return;
        PrepareForSessionEnd();
        _imagePreview?.Close();
        _notification?.Close();
        _downloads?.StopAll();
        _library?.Close();
        Hide();
#if NOTHING_LAPTOP
        DisposeComputerUse();
#endif
        if (_generation is { } run) await run.Task;
        if (_attachmentTask is { } attaching) await attaching;
        if (_warmTask is { } warm) await warm;
        await _localServer.DisposeAsync();
        await Task.Run(async () => await _engine.DisposeAsync());
        await _store.DisposeAsync();
        _transcriptLifetime.Dispose();
#if NOTHING_LAPTOP
        await _imageEngine.DisposeAsync();
        _workspaceTools.Dispose();
#endif
        _hotkeys.Dispose();
        Close();
        Application.Current.Shutdown();
    }

    private void HideNothing()
    {
        _imagePreviewRequest++;
        _imagePreview?.Close();
        EndRename(save: false, refocus: false);
        Hide();
    }

    private void ToggleModeClick(object sender, RoutedEventArgs e) => Reveal(!_compact);
    private void ToggleSidebarClick(object sender, RoutedEventArgs e) => ToggleSidebar();
    private void HideClick(object sender, RoutedEventArgs e) => CloseToTray();
    private void NewChatClick(object sender, RoutedEventArgs e) => NewChat();
    private void CaptureClick(object sender, RoutedEventArgs e) => _ = CaptureAsync();
    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        CloseToTray();
    }

    private void TitleDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2) ToggleMaximized();
        else if (e.ButtonState == MouseButtonState.Pressed && _restoreBounds is null) DragMove();
    }

    private void ResizeByDrag(object sender, DragDeltaEventArgs e)
    {
        var work = Desktop.WorkspaceSize(Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle));
        Width = _chatWidth = Math.Clamp(Width + e.HorizontalChange, Math.Min(580, work.Width), work.Width);
        Height = _chatHeight = Math.Clamp(Height + e.VerticalChange, Math.Min(400, work.Height), work.Height);
        Sidebar.Width = Width < 720 ? 166 : 218;
    }

    private static void Menu(ContextMenu menu, string label, string gesture, Action action)
    {
        var item = new MenuItem { Header = label, InputGestureText = gesture };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
    private static Style StyleFor(string key) => (Style)Application.Current.FindResource(key);
}
