using System;

namespace Nothing;

internal sealed record SearchActivity(string Query, SearchPhase Phase, string? Provider = null, SearchHit[]? Hits = null, string? Note = null, Guid Id = default(Guid), int? Limit = null);
