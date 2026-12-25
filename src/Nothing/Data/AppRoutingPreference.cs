using System;

namespace Nothing;

internal sealed record AppRoutingPreference(string AppKey, string Mode, string Target, string? Note = null, DateTimeOffset UpdatedUtc = default(DateTimeOffset));
