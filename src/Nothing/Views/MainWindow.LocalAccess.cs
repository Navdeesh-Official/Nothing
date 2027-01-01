using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Nothing;

public partial class MainWindow
{
    private LocalAccessStore _localAccessStore = null!;
    private LocalServer _localServer = null!;
    private LocalAccessSettings _localAccess = null!;
    private bool _localAccessNeedsSave;
    private Task _localStartup = Task.CompletedTask;
    private string? _localAccessError;

    private void InitializeLocalAccess()
    {
        _localAccessStore = new(_paths);
        _localServer = new(_engine, SnapshotModels
#if NOTHING_LAPTOP
            , _imageLibrary, _imageEngine, _workspaceTools.DirectoryPath
#endif
            );
#if NOTHING_LAPTOP
        if (_computerUse is not null)
            _localServer.SetComputerUseMcp(_computerUse.CreateMcpServer());
#endif
#if !NOTHING_LAPTOP
        var settings = new Button
        {
            Content = "\uE713", Style = StyleFor("IconButton"), ToolTip = "Settings",
            Margin = new Thickness(0, 0, 5, 0),
        };
        AutomationProperties.SetName(settings, "Settings");
        AutomationProperties.SetAutomationId(settings, "NothingSettings");
        settings.Click += (_, _) => ShowLocalAccessSettings();
        SettingsButtonSlot.Content = settings;
#else
        SettingsButtonSlot.Content = null;
#endif
    }

    private LocalModelSnapshot SnapshotModels()
    {
        WorkspaceState state = _state;
#if NOTHING_LAPTOP
        InferSsdReasoning reasoning = Enum.IsDefined(state.QwenReasoning) ? state.QwenReasoning : InferSsdReasoning.XHigh;
#else
        const InferSsdReasoning reasoning = InferSsdReasoning.XHigh;
#endif
        return new(_catalog, state.CpuOnly, state.Thinking, reasoning);
    }

    private void StartLocalAccess()
    {
        try
        {
            _localAccess = _localAccessStore.Load();
            if (_localAccessStore.Notice is { Length: > 0 } loadNotice)
            {
                _localAccessError = loadNotice;
                SetNotice(loadNotice);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
        {
            _localAccess = LocalAccessSettings.Default() with { ApiEnabled = false, McpEnabled = false, CuMcpEnabled = false };
            _localAccessNeedsSave = true;
            _localAccessError = "Couldn't read or create the local keys. Save these settings to use new keys.";
            return;
        }
        _localStartup = ApplyLocalAccessAsync();
    }

    private async Task ApplyLocalAccessAsync()
    {
        try
        {
            await Task.Run(() => _localServer.ApplyAsync(_localAccess));
            _localAccessError = _localServer.Error;
        }
        catch (OperationCanceledException) when (_quitting) { }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Trace.WriteLine(error.GetType().Name);
            _localAccessError = "Couldn't start the local service. Close and reopen Nothing or save again.";
        }
    }

    private async Task<string?> SaveLocalAccessAsync(LocalAccessSettings settings)
    {
        if (_quitting) return "Nothing is closing.";
        if (!LocalAccessSettings.ValidKey(settings.ApiKey))
            return "Enter an API bearer key with 1–256 ASCII letters, digits, or token characters such as - and _.";
        if (!LocalAccessSettings.ValidKey(settings.McpKey))
            return "Enter an Image MCP bearer key with 1–256 ASCII letters, digits, or token characters such as - and _.";
        if (settings.ApiKey == settings.McpKey)
            return "Choose a different key for the model API and Image MCP.";
        if (!string.IsNullOrEmpty(settings.CuMcpKey))
        {
            if (!LocalAccessSettings.ValidKey(settings.CuMcpKey))
                return "Enter a Computer Use MCP bearer key with 1–256 ASCII letters, digits, or token characters such as - and _.";
            if (settings.CuMcpKey == settings.ApiKey || settings.CuMcpKey == settings.McpKey)
                return "Choose a separate key for Computer Use MCP.";
        }
        try
        {
            if (_localAccessNeedsSave || settings != _localAccess) _localAccessStore.Save(settings);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return "Couldn't save the local settings. Check that the Data folder is writable.";
        }
        _localAccess = settings;
        _localAccessNeedsSave = false;
        await ApplyLocalAccessAsync();
        return _localAccessError;
    }

    internal LocalAccessSettings CurrentLocalAccess => _localAccess ?? LocalAccessSettings.Default();

    internal Task<string?> SaveComputerUseMcpSettingsAsync(bool enabled, string? rotateKey = null)
    {
        LocalAccessSettings cur = _localAccess ?? _localAccessStore.Load();
        string key = !string.IsNullOrWhiteSpace(rotateKey) ? rotateKey : (string.IsNullOrEmpty(cur.CuMcpKey) ? LocalAccessSettings.NewKey() : cur.CuMcpKey);
        return SaveLocalAccessAsync(cur with { CuMcpEnabled = enabled, CuMcpKey = key });
    }

    private async void ShowLocalAccessSettings()
    {
        if (_alertOpen || _quitting) return;
        _alertOpen = true;
        bool prevTopmost = Topmost;
        Topmost = false;
        try
        {
            await _localStartup;
            if (_quitting || !IsVisible) return;
            var dialog = new LocalAccessSettingsWindow(this, _localAccess, _localServer.Models(), _localServer.Running,
                _localAccessError, _shortcuts[ShortcutAction.Dismiss], SaveLocalAccessAsync);
            dialog.Topmost = false;
            dialog.ShowInTaskbar = true;
            dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            if (!_quitting) SetNotice($"Couldn't open Local API settings: {ex.Message}");
        }
        finally
        {
            _alertOpen = false;
            if (!_quitting) Topmost = _compact ? _library is null : prevTopmost;
            if (IsVisible && !_quitting) _composer.FocusInput();
        }
    }
}
