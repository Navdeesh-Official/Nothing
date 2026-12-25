using System;

namespace Nothing;

internal sealed record WorkspaceActivity(Guid Id, string Label, string? Detail = null, string? File = null, bool Pending = false, bool IsOffice = false);
