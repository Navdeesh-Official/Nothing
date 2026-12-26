using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Nothing.ComputerUse;

namespace Nothing;

internal sealed record WorkspaceState(int? PreferredSlot, Guid? ActiveChat, bool CpuOnly, Chat[] Chats, ToolAccess EnabledTools = ToolAccess.None, bool Thinking = false, Dictionary<ShortcutAction, Shortcut>? Shortcuts = null, bool SidebarOpen = true, bool ImageMode = false, ImageSettings? ImageOptions = null, bool InteractiveReplies = true)
{
    public static WorkspaceState Empty { get; } = new WorkspaceState(null, null, CpuOnly: false, Array.Empty<Chat>());

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public InferSsdReasoning QwenReasoning { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProviderConfig[]? Providers { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, ThinkingLevel>? ProviderThinking { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MemoryDisabled { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ComputerUseSettings? ComputerUse { get; init; }

    public Appearance? Appearance { get; init; }

    public bool AutoCheckUpdates { get; init; } = true;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TrayHintShown { get; init; }

    public IEnumerable<Photo> StoredPhotos()
    {
        return Chats.SelectMany((Chat chat) => chat.Messages).SelectMany((ChatMessage message) => message.StoredPhotos());
    }
}
