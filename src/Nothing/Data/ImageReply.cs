namespace Nothing;

internal sealed record ImageReply(ImageSettings Settings, long Seed, Photo[]? Images = null, double? Seconds = null, string? Device = null);
