using System;
using System.Collections.Generic;

namespace Nothing;

internal sealed class Draft
{
    public string Text { get; set; } = "";

    public List<PendingPhoto> Photos { get; } = new List<PendingPhoto>();

    public List<PendingDocument> Documents { get; } = new List<PendingDocument>();

    public Guid? EditedMessage { get; set; }
}
