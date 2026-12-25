using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Nothing.ComputerUse;

namespace Nothing;

internal sealed record ChatMessage(Guid Id, string Role, string Text, Photo[] Photos, string? Model = null, ReplyState State = ReplyState.Complete, string? Detail = null, string? Artifact = null, SearchActivity? Search = null, string? Thinking = null, SearchActivity[]? Searches = null, WorkspaceActivity[]? Activities = null, ImageReply? Image = null, DocumentAttachment[]? Documents = null)
{
    public ChatWidget[]? Widgets { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoutineDefinition? SaveableRoutine { get; init; }

    public SearchActivity[] GetSearches() => Searches ?? (Search is null ? [] : [Search]);

    public IEnumerable<Photo> StoredPhotos()
    {
        foreach (var photo in Photos) yield return photo;
        foreach (var photo in Image?.Images ?? []) yield return photo;
        foreach (var document in Documents ?? [])
            foreach (var section in document.Sections)
                if (section.Visual is { } visual) yield return visual;
    }

    public static ChatMessage User(string text, Photo[] photos)
    {
        return new ChatMessage(Guid.NewGuid(), "user", text, photos);
    }

    public static ChatMessage Reply(string model)
    {
        return new ChatMessage(Guid.NewGuid(), "assistant", "", Array.Empty<Photo>(), model, ReplyState.Pending);
    }
}
