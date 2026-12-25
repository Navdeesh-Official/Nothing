namespace Nothing;

internal sealed record ImageSettings(string Checkpoint = "DreamShaper8_LCM.safetensors", ImageGenerationType Type = ImageGenerationType.TextToImage, string NegativePrompt = "", int Width = 512, int Height = 512, int Steps = 4, double Guidance = 1.0, string Sampler = "lcm", string Scheduler = "sgm_uniform", long? Seed = null, int Count = 1, string? Style = null, double StyleWeight = 0.8, double Strength = 0.65, int ClipSkip = -1, double? Eta = null, ImageEncoding Encoding = ImageEncoding.Png, int JpegQuality = 95, bool EmbedMetadata = false, bool TiledDecode = false, bool HighResolution = false, double Upscale = 1.5, int UpscaleSteps = 4, double UpscaleStrength = 0.35, string Backend = "auto", string WeightType = "q8_0", string Rng = "cuda")
{
    public const string DefaultCheckpoint = "DreamShaper8_LCM.safetensors";
}
