using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace Nothing;

internal sealed partial record Chat(Guid Id, string Title, DateTimeOffset Updated, ChatMessage[] Messages)
{
    public static Chat Create(ChatMessage message)
    {
        return new Chat(Guid.NewGuid(), MakeTitle(message), DateTimeOffset.UtcNow, Array.Empty<ChatMessage>());
    }

    public static string MakeTitle(ChatMessage message)
    {
        string text = Whitespace().Replace(message.Text, " ").Trim();
        if (text.Length == 0)
        {
            return message.Photos.FirstOrDefault()?.Name ?? "New chat";
        }
        if (text.Length > 56)
        {
            return text.Substring(0, 55).TrimEnd() + "…";
        }
        return text;
    }

    [GeneratedRegex("\\s+")]
    private static partial Regex Whitespace();
}
