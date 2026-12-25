using System;

namespace Nothing;

[Flags]
internal enum ToolAccess
{
    None = 0,
    PowerShell = 1,
    WebSearch = 2,
    Artifacts = 4
}
