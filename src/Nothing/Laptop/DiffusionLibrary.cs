namespace Nothing;

internal sealed class DiffusionLibrary(AppPaths paths)
{
    public static readonly string[] Samplers = ["lcm", "euler", "euler_a", "heun", "dpm2", "dpm++2s_a", "dpm++2m",
        "dpm++2m_sde", "ddim_trailing", "tcd", "res_multistep", "ipndm", "lms"];
    public static readonly string[] Schedulers = ["sgm_uniform", "discrete", "karras", "exponential", "ays", "gits", "simple", "lcm"];
    public static readonly string[] WeightTypes = ["q8_0", "default", "f16", "q5_0", "q4_0"];
    public static readonly string[] Backends = ["auto", "cpu"];
    public static readonly string[] RandomGenerators = ["cuda", "cpu", "std_default"];

    public string Root => Path.Combine(paths.Models, "Images");
    public string Checkpoints => Path.Combine(Root, "Checkpoints");
    public string Styles => Path.Combine(Root, "Styles");
    public string DownloadedEngine => Path.Combine(Root, "Engine");
    public string Server => Path.Combine(paths.Root, "engine", "image", "win-x64", "sd-server.exe") is var bundled && File.Exists(bundled)
        ? bundled : Path.Combine(DownloadedEngine, "sd-server.exe");
    public string Output => Path.Combine(paths.Data, "ImageEngine");

    public string[] Files(bool style)
    {
        string directory = DirectoryFor(style);
        try
        {
            return Directory.Exists(directory) ? Directory.EnumerateFiles(directory).Where(file => Allowed(file, style))
                .Select(Path.GetFileName).OfType<string>().Order(StringComparer.CurrentCultureIgnoreCase).ToArray() : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    public string? Resolve(string? name, bool style = false) => name is not null && Path.GetFileName(name) == name &&
        Allowed(name, style) && File.Exists(Path.Combine(DirectoryFor(style), name)) ? Path.Combine(DirectoryFor(style), name) : null;

    public string? Validate(ImageSettings settings, int? inputs = null)
    {
        if (!File.Exists(Server)) return "Image generation isn't installed yet. Open Settings → Model library → Images to download it.";
        if (Resolve(settings.Checkpoint) is null) return $"Couldn't find {settings.Checkpoint} in the image model folder.";
        if (settings.Style is not null && Resolve(settings.Style, true) is null) return $"Couldn't find the {settings.Style} style adapter.";
        if (!Enum.IsDefined(settings.Type) || !Enum.IsDefined(settings.Encoding)) return "Choose an image type and export format.";
        if (inputs.HasValue && settings.Type == ImageGenerationType.TextToImage && inputs != 0)
            return "Remove the attachments or choose Image to image or Inpaint in Image settings.";
        if (inputs.HasValue && settings.Type == ImageGenerationType.ImageToImage && inputs != 1)
            return "Attach one source image for Image to image.";
        if (inputs.HasValue && settings.Type == ImageGenerationType.Inpaint && inputs != 2)
            return "Attach the source image first and its black-and-white mask second.";
        if (!ValidSize(settings.Width, settings.Height)) return "Enter dimensions between 128 and 2048 in multiples of 8.";
        if (settings.Steps is < 1 or > 150 || settings.Count is < 1 or > 4 || settings.ClipSkip is < -1 or > 12 ||
            settings.JpegQuality is < 1 or > 100 || settings.Seed is < 0)
            return "Check the steps, image count, seed, CLIP skip, and JPEG quality.";
        if (!Samplers.Contains(settings.Sampler) || !Schedulers.Contains(settings.Scheduler) ||
            !Backends.Contains(settings.Backend) || !RandomGenerators.Contains(settings.Rng) || !WeightTypes.Contains(settings.WeightType))
            return "Choose a supported sampler, scheduler, precision, and device.";
        if (!InRange(settings.Guidance, 0, 30) || !InRange(settings.StyleWeight, -2, 2) ||
            !InRange(settings.Strength, 0.01, 1) || settings.Eta is double eta && !InRange(eta, 0, 2))
            return "Check guidance, style strength, denoising strength, and eta.";
        if (settings.HighResolution && (!InRange(settings.Upscale, 1.05, 3) || !InRange(settings.UpscaleStrength, 0.01, 1) ||
            settings.UpscaleSteps is < 1 or > 100 || Math.Max(settings.Width, settings.Height) * settings.Upscale > 2048))
            return "Choose a high-resolution output up to 2048 pixels and valid second-pass settings.";
        return null;
    }

    private static bool ValidSize(int width, int height) => width is >= 128 and <= 2048 && height is >= 128 and <= 2048 &&
        width % 8 == 0 && height % 8 == 0;

    private static bool InRange(double value, double minimum, double maximum) => double.IsFinite(value) && value >= minimum && value <= maximum;

    private string DirectoryFor(bool style) => style ? Styles : Checkpoints;

    private static bool Allowed(string file, bool style) => Path.GetExtension(file).Equals(".safetensors", StringComparison.OrdinalIgnoreCase) ||
        !style && Path.GetExtension(file).Equals(".gguf", StringComparison.OrdinalIgnoreCase);

    public async Task<string> ImportAsync(string source, bool style, CancellationToken cancellation)
    {
        if (!Allowed(source, style)) throw new InferenceException(style ? "Choose a LoRA in .safetensors format." : "Choose a .safetensors or GGUF checkpoint.");
        string directory = DirectoryFor(style);
        Directory.CreateDirectory(directory);
        string name = Path.GetFileName(source);
        string target = Path.Combine(directory, name);
        if (string.Equals(Path.GetFullPath(source), target, StringComparison.OrdinalIgnoreCase)) return name;
        if (File.Exists(target)) throw new InferenceException($"A file named {name} already exists in the image library.");
        string staged = Path.Combine(directory, $".import-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var input = File.OpenRead(source))
            await using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
                await input.CopyToAsync(output, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            File.Move(staged, target);
            return name;
        }
        finally
        {
            try { File.Delete(staged); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public static string DisplayName(string file) => file == ImageSettings.DefaultCheckpoint ? "DreamShaper 8 LCM" : Path.GetFileNameWithoutExtension(file);
}
