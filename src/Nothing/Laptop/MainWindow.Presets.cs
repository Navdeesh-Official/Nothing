using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Nothing;

public partial class MainWindow
{
    private void AddInteractiveReplySetting(ContextMenu menu)
    {
        var item = new MenuItem
        {
            Header = "Interactive replies", IsCheckable = true, IsChecked = _state.InteractiveReplies,
            InputGestureText = _state.InteractiveReplies ? "On" : "Off",
            ToolTip = "Allow the model to add charts and interactive controls. Turning this off shortens its prompt.",
        };
        AutomationProperties.SetAutomationId(item, "NothingInteractiveReplies");
        item.Checked += Apply;
        item.Unchecked += Apply;
        menu.Items.Add(item);

        void Apply(object sender, RoutedEventArgs args)
        {
            _state = _state with { InteractiveReplies = item.IsChecked };
            item.InputGestureText = item.IsChecked ? "On" : "Off";
            _store.Save(_state);
        }
    }

    private void SaveWidgetChecks(Guid chatId, Guid replyId, int index, int[] checks)
    {
        Chat? chat = _state.Chats.FirstOrDefault(candidate => candidate.Id == chatId);
        ChatMessage? reply = chat?.Messages.FirstOrDefault(candidate => candidate.Id == replyId);
        if (chat is null || reply?.Widgets is not { } widgets || index >= widgets.Length) return;
        ChatWidget[] changed = [.. widgets];
        changed[index] = changed[index] with { Checked = checks };
        PutChat(chat with { Messages = chat.Messages.Select(message =>
            message.Id == replyId ? message with { Widgets = changed } : message).ToArray() });
        _store.Save(_state);
    }
}
