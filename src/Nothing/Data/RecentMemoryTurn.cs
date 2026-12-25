using System;

namespace Nothing;

internal sealed record RecentMemoryTurn(string Source, string Goal, string Outcome, string App, DateTimeOffset TimestampUtc);
