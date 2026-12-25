using System;

namespace Nothing;

internal sealed record MemoryEntry(string Id, string Text, string Category, DateTimeOffset UpdatedUtc, string Source = "user");
