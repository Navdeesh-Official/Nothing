using System.Text.Json.Serialization;
using System.Windows.Input;

namespace Nothing;

internal enum ShortcutAction
{
    Overlay, Capture, View, Sidebar, NewChat, DeleteChat, Stop, Quit, FocusTools, Send, NewLine, Dismiss, SaveName,
    Model0, Model1, Model2, Model3, Model4, Model5, Model6, Model7, Model8, Model9,
#if NOTHING_LAPTOP
    ComputerUse, LiveCall,
    Settings, Shortcuts, Workspace, Attach, Rename, Models, Reload, Folder, Providers, Memory,
    LocalApi, Updates, Automation, ImageSettings, ImageMode, Reasoning, ChatDictation, Search, Artifacts, Shell,
    HudMic, HudSelect, HudOptions, HudPause, HudStop, HudSave, HudUndo, HudCopy, HudMute, Previous, Next, Play, SaveMemory, DeleteProvider,
#endif
}

internal readonly record struct Shortcut(Key Key, ModifierKeys Modifiers = ModifierKeys.None)
{
    public static Shortcut Pressed(KeyEventArgs args) => new(args.Key == Key.System ? args.SystemKey : args.Key, Keyboard.Modifiers);

    [JsonIgnore]
    public bool IsBindable => Enum.IsDefined(Key) && Key is not (Key.None or Key.System or Key.ImeProcessed or Key.DeadCharProcessed
        or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        && KeyInterop.VirtualKeyFromKey(Key) != 0
        && (Modifiers & ~(ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift | ModifierKeys.Windows)) == 0;

    public bool Matches(Shortcut other) => Key != Key.None && Modifiers == other.Modifiers && (Key == other.Key ||
        (Key is >= Key.D0 and <= Key.D9 && other.Key == Key.NumPad0 + (Key - Key.D0)));

    [JsonIgnore]
    public string Label
    {
        get
        {
            string key = Key switch
            {
                Key.None => "Assign", Key.Space => "Space", Key.Return => "Enter", Key.Escape => "Esc", Key.OemPeriod => ".",
                Key.OemComma => ",", Key.OemMinus => "-", Key.OemPlus => "+", Key.OemQuestion => "/",
                Key.OemSemicolon => ";", Key.OemQuotes => "'", Key.OemOpenBrackets => "[", Key.OemCloseBrackets => "]",
                Key.OemPipe => "\\", Key.OemTilde => "`", Key.Back => "Backspace",
                >= Key.D0 and <= Key.D9 => (Key - Key.D0).ToString(),
                >= Key.NumPad0 and <= Key.NumPad9 => "Num " + (Key - Key.NumPad0),
                _ => Key.ToString(),
            };
            return (Modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") +
                (Modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") +
                (Modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") +
                (Modifiers.HasFlag(ModifierKeys.Windows) ? "Win+" : "") + key;
        }
    }
}

internal enum ShortcutScope { Main, Hud, Replay, Memory, Providers }

internal sealed record ShortcutOption(ShortcutAction Action, string Name, Shortcut Default, ShortcutScope Scope = ShortcutScope.Main)
{
    public bool Global => Action is ShortcutAction.Overlay or ShortcutAction.Capture
#if NOTHING_LAPTOP
        or ShortcutAction.ComputerUse or ShortcutAction.LiveCall
#endif
        ;
    public bool Composer => Action is ShortcutAction.Send or ShortcutAction.NewLine;
}

internal static class Shortcuts
{
    private const ModifierKeys Ctrl = ModifierKeys.Control;
    private const ModifierKeys Shift = ModifierKeys.Shift;

    public static readonly ShortcutOption[] Options =
    [
        new(ShortcutAction.Overlay, "Open or hide overlay", new(Key.Space, Ctrl)),
        new(ShortcutAction.Capture, "Capture screen", new(Key.S, Ctrl | Shift)),
#if NOTHING_LAPTOP
        new(ShortcutAction.ComputerUse, "Toggle Computer Use HUD", new(Key.Space, ModifierKeys.Alt)),
        new(ShortcutAction.LiveCall, "Start or end Live Call", new(Key.V, Ctrl | ModifierKeys.Alt)),
#endif
        new(ShortcutAction.View, "Switch overlay or chat view", new(Key.I, Ctrl)),
        new(ShortcutAction.Sidebar, "Show or hide chat sidebar", new(Key.B, Ctrl)),
        new(ShortcutAction.NewChat, "New chat", new(Key.N, Ctrl)),
        new(ShortcutAction.DeleteChat, "Delete chat", new(Key.Delete, Ctrl | Shift)),
        new(ShortcutAction.Stop, "Stop generation", new(Key.OemPeriod, Ctrl)),
        new(ShortcutAction.Quit, "Quit Nothing", new(Key.Q, Ctrl)),
        new(ShortcutAction.FocusTools, "Focus tool controls", new(Key.T, Ctrl)),
        new(ShortcutAction.Send, "Send prompt", new(Key.Return)),
        new(ShortcutAction.NewLine, "Insert a new line", new(Key.Return, Shift)),
        new(ShortcutAction.Dismiss, "Hide overlay or cancel", new(Key.Escape)),
        new(ShortcutAction.SaveName, "Save renamed chat", new(Key.Return)),
        new(ShortcutAction.Settings, "Open settings", new(Key.OemComma, Ctrl)),
        new(ShortcutAction.Shortcuts, "Edit shortcuts", new(Key.K, Ctrl | Shift)),
        new(ShortcutAction.Workspace, "Open workspace", default),
        new(ShortcutAction.Attach, "Attach files", new(Key.O, Ctrl)),
        new(ShortcutAction.Rename, "Rename chat", new(Key.F2)),
        new(ShortcutAction.Models, "Choose model", default),
        new(ShortcutAction.Reload, "Reload models", default),
        new(ShortcutAction.Folder, "Open models folder", default),
        new(ShortcutAction.Providers, "Model providers", default),
        new(ShortcutAction.Memory, "Memory", default),
        new(ShortcutAction.LocalApi, "Local API and MCP", default),
        new(ShortcutAction.Updates, "Updates", default),
        new(ShortcutAction.Automation, "Computer Use settings", default),
        new(ShortcutAction.ImageSettings, "Image settings", default),
        new(ShortcutAction.ImageMode, "Toggle image generation", default),
        new(ShortcutAction.Reasoning, "Thinking mode", default),
        new(ShortcutAction.ChatDictation, "Dictate in chat", default),
        new(ShortcutAction.Search, "Toggle web search", default),
        new(ShortcutAction.Artifacts, "Toggle artifact creation", default),
        new(ShortcutAction.Shell, "Toggle PowerShell access", default),
        new(ShortcutAction.HudMic, "Voice input or steer", new(Key.D, Ctrl), ShortcutScope.Hud),
        new(ShortcutAction.HudSelect, "Select all command text", new(Key.A, Ctrl), ShortcutScope.Hud),
        new(ShortcutAction.HudOptions, "Open options and routines", default, ShortcutScope.Hud),
        new(ShortcutAction.HudPause, "Pause or resume", default, ShortcutScope.Hud),
        new(ShortcutAction.HudStop, "Stop task", default, ShortcutScope.Hud),
        new(ShortcutAction.HudSave, "Save routine", default, ShortcutScope.Hud),
        new(ShortcutAction.HudUndo, "Undo last run", default, ShortcutScope.Hud),
        new(ShortcutAction.HudCopy, "Copy result", default, ShortcutScope.Hud),
        new(ShortcutAction.HudMute, "Mute or unmute call", default, ShortcutScope.Hud),
        new(ShortcutAction.Previous, "Previous step", new(Key.Left), ShortcutScope.Replay),
        new(ShortcutAction.Next, "Next step", new(Key.Right), ShortcutScope.Replay),
        new(ShortcutAction.Play, "Play or pause replay", new(Key.Space), ShortcutScope.Replay),
        new(ShortcutAction.SaveMemory, "Add or save memory", new(Key.Return), ShortcutScope.Memory),
        new(ShortcutAction.DeleteProvider, "Remove selected provider", new(Key.Delete), ShortcutScope.Providers),
        .. Enumerable.Range(0, 10).Select(slot => new ShortcutOption(Model(slot), $"Select model {slot}", new(Key.D0 + slot, Ctrl))),
    ];

    // The desktop has one shortcut profile, shared by modeless and modal windows.
    public static IReadOnlyDictionary<ShortcutAction, Shortcut> Current { get; set; } = Load();

    public static bool Pressed(ShortcutAction action, KeyEventArgs args) =>
        Current[action].Matches(Shortcut.Pressed(args));

    public static ShortcutAction Model(int slot) => ShortcutAction.Model0 + slot;

    public static Dictionary<ShortcutAction, Shortcut> Load(Dictionary<ShortcutAction, Shortcut>? custom = null) => Options.ToDictionary(
        option => option.Action, option => custom is not null && custom.TryGetValue(option.Action, out Shortcut keys) &&
            keys.IsBindable && (!option.Global || keys.Modifiers != ModifierKeys.None) ? keys : option.Default);

    private static bool Overlaps(ShortcutOption a, ShortcutOption b)
    {
        if (a.Scope == b.Scope || a.Global || b.Global) return true;
        if (a.Action == ShortcutAction.Dismiss || b.Action == ShortcutAction.Dismiss) return true;
        return (a.Action == ShortcutAction.Send && b.Scope == ShortcutScope.Hud) ||
               (b.Action == ShortcutAction.Send && a.Scope == ShortcutScope.Hud);
    }

    public static string? Conflict(IReadOnlyDictionary<ShortcutAction, Shortcut> bindings)
    {
        for (int index = 0; index < Options.Length; index++)
        {
            ShortcutOption option = Options[index];
            Shortcut keys = bindings[option.Action];
            if (keys == default && option.Default == default) continue;
            if (!keys.IsBindable) return $"Choose a key for {option.Name.ToLowerInvariant()}.";
            if (option.Global && keys.Modifiers == ModifierKeys.None)
                return $"Use Ctrl, Alt, Shift, or Win with {option.Name.ToLowerInvariant()}.";
            for (int next = index + 1; next < Options.Length; next++)
            {
                ShortcutOption other = Options[next];
                if (!Overlaps(option, other)) continue;
                if ((option.Composer && other.Action == ShortcutAction.SaveName) ||
                    (other.Composer && option.Action == ShortcutAction.SaveName)) continue;
                Shortcut otherKeys = bindings[other.Action];
                if (keys.Matches(otherKeys) || otherKeys.Matches(keys))
                    return $"{keys.Label} is assigned to both “{option.Name}” and “{other.Name}”.";
            }
        }
        return null;
    }
}
