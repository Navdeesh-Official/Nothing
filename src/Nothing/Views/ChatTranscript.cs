using System.Windows;
using System.Windows.Controls;

namespace Nothing;

internal sealed class TranscriptItem(Guid chat, ChatMessage message)
{
    public Guid Chat { get; } = chat;
    public ChatMessage Message { get; } = message;
    public FrameworkElement? Card { get; set; }
}

public sealed class ChatTranscript : ItemsControl
{
    internal Func<Guid, ChatMessage, FrameworkElement>? CreateCard { get; set; }

    protected override DependencyObject GetContainerForItemOverride() => new Border();
    protected override bool IsItemItsOwnContainerOverride(object item) => false;

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        var entry = (TranscriptItem)item;
        // Keep selections and controls such as expanded sections and sorted tables when a card scrolls out of view.
        ((Border)element).Child = entry.Card ??= CreateCard!(entry.Chat, entry.Message);
    }

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        ((Border)element).Child = null;
        base.ClearContainerForItemOverride(element, item);
    }
}
