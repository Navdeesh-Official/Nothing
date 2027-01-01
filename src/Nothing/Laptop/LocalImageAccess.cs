using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media.Imaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;

namespace Nothing;

internal sealed class LocalImageAccess(DiffusionLibrary library, DiffusionEngine engine, string workspace, SemaphoreSlim work)
{
    private const string ListTool = "list_image_options";
    private const string GenerateTool = "generate_image";
    private static readonly JsonSerializerOptions ImageJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters =
        {
            new JsonStringEnumConverter<ImageGenerationType>(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false),
            new JsonStringEnumConverter<ImageEncoding>(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false),
        },
    };

    public ApiModel[] Models() => !File.Exists(library.Server) ? [] :
        [.. library.Files(style: false).Select(file => new ApiModel(file, DiffusionLibrary.DisplayName(file), "image", "Stable Diffusion", false, null))];

    public void AddMcp(IServiceCollection services)
    {
        services.AddMcpServer(options =>
            {
                options.ServerInfo = new()
                {
                    Name = "nothing-images", Title = "Nothing Local Images",
                    Version = typeof(LocalImageAccess).Assembly.GetName().Version?.ToString(3) ?? "2.7.0",
                };
                options.ServerInstructions = "Generate and save images locally with Nothing. Use list_image_options for installed checkpoints, style adapters, and settings.";
            })
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = Tools() }))
            .WithCallToolHandler((context, cancellation) => CallToolAsync(context.Params, cancellation));
    }

    private Tool[] Tools() =>
    [
        new()
        {
            Name = ListTool,
            Title = "List Image Options",
            Description = "List installed image checkpoints, style adapters, sampler and scheduler choices, presets, and generation defaults.",
            InputSchema = Schema(new()),
            OutputSchema = Schema(new()
            {
                ["ready"] = Flag("Whether the local image engine and at least one checkpoint are ready."),
                ["checkpoints"] = new { type = "array", items = new { type = "string" } },
                ["styles"] = new { type = "array", items = new { type = "string" } },
                ["defaults"] = new { type = "object" },
                ["presets"] = new { type = "object" },
                ["settings"] = new { type = "object" },
            }, "ready", "checkpoints", "styles", "defaults", "presets"),
            Annotations = new() { ReadOnlyHint = true, IdempotentHint = true, DestructiveHint = false, OpenWorldHint = false },
        },
        new()
        {
            Name = GenerateTool,
            Title = "Generate Local Image",
            Description = "Generate images locally with Nothing. Saves image files and returns their paths and previews. Also supports image-to-image and inpainting with PNG or JPEG data URLs.",
            InputSchema = Schema(new()
            {
                ["prompt"] = Text("Describe the image to generate."),
                ["settings"] = Schema(SettingsProperties()),
                ["image"] = Text("Source PNG or JPEG data URL. Required for image_to_image and inpaint."),
                ["mask"] = Text("Mask PNG or JPEG data URL, the same size as the source. White pixels are regenerated. Required for inpaint."),
            }, "prompt"),
            OutputSchema = Schema(new()
            {
                ["files"] = new { type = "array", items = new { type = "string" } },
                ["count"] = Integer("Number of saved images.", 1, 4),
                ["seed"] = new { type = "integer" },
                ["checkpoint"] = Text("Checkpoint filename used."),
                ["device"] = Text("Compute device used."),
                ["mime_type"] = Text("Output MIME type."),
                ["width"] = Integer("Image width in pixels.", 128, 2048, 8),
                ["height"] = Integer("Image height in pixels.", 128, 2048, 8),
            }, "files", "count", "seed", "checkpoint", "device", "mime_type"),
            Annotations = new() { ReadOnlyHint = false, DestructiveHint = false, OpenWorldHint = false },
        },
    ];

    private Dictionary<string, object> SettingsProperties() => new()
    {
        ["checkpoint"] = Text("Local checkpoint ID from list_image_options."),
        ["type"] = Choice("Generation mode.", ["text_to_image", "image_to_image", "inpaint"]),
        ["negative_prompt"] = Text("Details to avoid. Use guidance above 1 to give this prompt influence."),
        ["width"] = Integer("Width in pixels, a multiple of 8.", 128, 2048, 8),
        ["height"] = Integer("Height in pixels, a multiple of 8.", 128, 2048, 8),
        ["steps"] = Integer("Sampling steps.", 1, 150),
        ["guidance"] = Number("Prompt guidance (CFG).", 0, 30),
        ["sampler"] = Choice("Sampling method.", DiffusionLibrary.Samplers),
        ["scheduler"] = Choice("Noise schedule.", DiffusionLibrary.Schedulers),
        ["seed"] = new { type = new[] { "integer", "null" }, minimum = 0, description = "Omit or use null for a random seed." },
        ["count"] = Integer("Number of images.", 1, 4),
        ["style"] = new { type = new[] { "string", "null" }, description = "Local LoRA ID from list_image_options, or null." },
        ["style_weight"] = Number("LoRA strength.", -2, 2),
        ["strength"] = Number("Denoising strength for a source image.", 0.01, 1),
        ["clip_skip"] = Integer("CLIP skip. Use -1 for automatic.", -1, 12),
        ["eta"] = new { type = new[] { "number", "null" }, minimum = 0, maximum = 2, description = "Sampler eta. Use null for automatic." },
        ["encoding"] = Choice("Output image format.", ["png", "jpeg"]),
        ["jpeg_quality"] = Integer("JPEG quality.", 1, 100),
        ["embed_metadata"] = Flag("Embed prompt and generation settings in the image."),
        ["tiled_decode"] = Flag("Use tiled VAE decoding."),
        ["high_resolution"] = Flag("Run a high-resolution second pass."),
        ["upscale"] = Number("High-resolution scale. Final width and height must stay within 2048 pixels.", 1.05, 3),
        ["upscale_steps"] = Integer("High-resolution sampling steps.", 1, 100),
        ["upscale_strength"] = Number("High-resolution denoising strength.", 0.01, 1),
        ["backend"] = Choice("Compute device.", DiffusionLibrary.Backends),
        ["weight_type"] = Choice("Model weight precision.", DiffusionLibrary.WeightTypes),
        ["rng"] = Choice("Random generator.", DiffusionLibrary.RandomGenerators),
    };

    private static JsonElement Schema(Dictionary<string, object> properties, params string[] required) =>
        JsonSerializer.SerializeToElement(new { type = "object", properties, required, additionalProperties = false });

    private static object Text(string description) => new { type = "string", description };
    private static object Flag(string description) => new { type = "boolean", description };
    private static object Choice(string description, string[] values) => new { type = "string", description, @enum = values };
    private static object Integer(string description, int minimum, int maximum, int multipleOf = 1) =>
        new { type = "integer", description, minimum, maximum, multipleOf };
    private static object Number(string description, double minimum, double maximum) =>
        new { type = "number", description, minimum, maximum };

    private ImageSettings Defaults()
    {
        var defaults = new ImageSettings();
        if (library.Resolve(defaults.Checkpoint) is null && library.Files(style: false).FirstOrDefault() is { } checkpoint)
            return defaults with { Checkpoint = checkpoint };
        return defaults;
    }

    private object Options()
    {
        ImageSettings defaults = Defaults();
        return new
        {
            ready = Models().Length > 0,
            checkpoints = library.Files(style: false),
            styles = library.Files(style: true),
            defaults,
            presets = new
            {
                fast = new { width = 512, height = 512, steps = 4 },
                detail = new { width = 640, height = 640, steps = 8 },
            },
            settings = Schema(SettingsProperties()),
        };
    }

    private async ValueTask<CallToolResult> CallToolAsync(CallToolRequestParams? call, CancellationToken cancellation)
    {
        IDictionary<string, JsonElement> arguments = call?.Arguments ?? new Dictionary<string, JsonElement>();
        JsonElement Argument(string name) => arguments.TryGetValue(name, out JsonElement value) ? value : default;
        if (call?.Name == ListTool)
        {
            if (arguments.Count != 0) return Result("This tool takes no arguments.", error: true);
            object options = Options();
            string json = JsonSerializer.Serialize(options, ImageJson);
            return new()
            {
                Content = [new TextContentBlock { Text = json }],
                StructuredContent = JsonSerializer.SerializeToElement(options, ImageJson),
            };
        }
        if (call?.Name != GenerateTool) return Result("Unknown image tool.", error: true);
        if (!work.Wait(0)) return Result("The local model is busy. Retry after a request finishes.", error: true);

        try
        {
            if (arguments.Keys.Any(key => key is not ("prompt" or "settings" or "image" or "mask")))
                return Result("Use prompt, settings, image, and mask as the top-level arguments.", error: true);
            ImageSettings settings = ReadSettings(Argument("settings"));
            GeneratedImages batch = await GenerateAsync(Argument("prompt"), settings, Argument("image"), Argument("mask"), cancellation).ConfigureAwait(false);
            string[] files = await SaveImagesAsync(batch, cancellation).ConfigureAwait(false);
            var contents = new List<ContentBlock>
            {
                new TextContentBlock
                {
                    Text = $"Saved {files.Length} image(s) with {DiffusionLibrary.DisplayName(settings.Checkpoint)} on {batch.Result.Device}. Seed {batch.Seed}.\n" +
                        string.Join("\n", files),
                },
            };
            contents.AddRange(batch.Result.Images.Select(image => ImageContentBlock.FromBytes(image, batch.MimeType)));
            JsonElement structured = JsonSerializer.SerializeToElement(new
            {
                files,
                count = files.Length,
                seed = batch.Seed,
                checkpoint = settings.Checkpoint,
                device = batch.Result.Device,
                mime_type = batch.MimeType,
                width = settings.Width,
                height = settings.Height,
            }, ImageJson);
            return new() { Content = contents, StructuredContent = structured };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return Result("Image generation canceled.", error: true); }
        catch (LocalApiException error) { return Result(error.Message, error: true); }
        catch (JsonException error) { return Result($"Check the image settings{(error.Path is { Length: > 0 } path ? $" at {path}" : "")}.", error: true); }
        catch (InferenceException error) { return Result(error.Message, error: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Result("Couldn't save the generated images to Nothing Workspace.", error: true);
        }
        finally { work.Release(); }
    }

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/images/options", () => Results.Json(Options(), ImageJson));
        app.MapPost("/v1/images/generations", GenerateRestAsync);
    }

    private async Task GenerateRestAsync(HttpContext context)
    {
        if (!work.Wait(0))
            throw new LocalApiException("The local model is busy. Retry after a request finishes.", "server_busy", 429);
        try
        {
            using JsonDocument request = await LocalModelApi.ReadJsonAsync(context).ConfigureAwait(false);
            JsonElement body = request.RootElement;
            ImageSettings settings = ReadSettings(Property(body, "settings"));
            if (ApiChatRequest.String(body, "model") is { } checkpoint) settings = settings with { Checkpoint = checkpoint };
            if (body.TryGetProperty("n", out JsonElement count) && count.ValueKind != JsonValueKind.Null)
            {
                if (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out int value))
                    throw new LocalApiException("n must be a whole number from 1 to 4.");
                settings = settings with { Count = value };
            }
            if (ApiChatRequest.String(body, "size") is { } size && !size.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                string[] dimensions = size.Split(['x', 'X'], 2);
                if (dimensions.Length != 2 || !int.TryParse(dimensions[0], NumberStyles.None, CultureInfo.InvariantCulture, out int width) ||
                    !int.TryParse(dimensions[1], NumberStyles.None, CultureInfo.InvariantCulture, out int height))
                    throw new LocalApiException("Use a size such as 512x512.");
                settings = settings with { Width = width, Height = height };
            }
            if (ApiChatRequest.String(body, "response_format") is { } format && format != "b64_json")
                throw new LocalApiException("The local image API returns the b64_json response format.");
            GeneratedImages batch = await GenerateAsync(Property(body, "prompt"), settings, Property(body, "image"),
                Property(body, "mask"), context.RequestAborted).ConfigureAwait(false);
            await context.Response.WriteAsJsonAsync(new
            {
                created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                seed = batch.Seed,
                model = settings.Checkpoint,
                device = batch.Result.Device,
                width = settings.Width,
                height = settings.Height,
                mime_type = batch.MimeType,
                data = batch.Result.Images.Select(image => new { b64_json = Convert.ToBase64String(image) }),
            }, context.RequestAborted).ConfigureAwait(false);
        }
        finally { work.Release(); }
    }

    private ImageSettings ReadSettings(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return Defaults();
        ImageSettings settings = value.Deserialize<ImageSettings>(ImageJson) ?? throw new LocalApiException("Send settings as a JSON object.");
        if (!value.TryGetProperty("checkpoint", out _)) settings = settings with { Checkpoint = Defaults().Checkpoint };
        return settings;
    }

    private async Task<GeneratedImages> GenerateAsync(JsonElement prompt, ImageSettings settings, JsonElement image,
        JsonElement mask, CancellationToken cancellation)
    {
        if (prompt.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(prompt.GetString()))
            throw new LocalApiException("Provide a nonempty image prompt.");
        if (prompt.GetString()!.Length > 8000 || settings.NegativePrompt.Length > 8000)
            throw new LocalApiException("Keep each image prompt within 8,000 characters.");
        var inputs = new List<PendingPhoto>(2);
        if (ReadImage(image, "source image") is { } source) inputs.Add(source);
        if (ReadImage(mask, "mask image") is { } maskImage)
        {
            if (inputs.Count != 1 || inputs[0].Photo.Width != maskImage.Photo.Width || inputs[0].Photo.Height != maskImage.Photo.Height)
                throw new LocalApiException("The mask needs a source image of the same dimensions.");
            inputs.Add(maskImage);
        }
        if (library.Validate(settings, inputs.Count) is { } invalid) throw new LocalApiException(invalid);
        long seed = settings.Seed ?? Random.Shared.NextInt64(0, int.MaxValue);
        DiffusionResult result = await engine.GenerateAsync(prompt.GetString()!, settings, seed, [.. inputs], _ => { }, cancellation)
            .ConfigureAwait(false);
        if (result.Images.Length != settings.Count) throw new InferenceException("The image engine returned an incomplete batch.");
        return new(result, seed, settings.Encoding);
    }

    private static PendingPhoto? ReadImage(JsonElement value, string name)
    {
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (value.ValueKind != JsonValueKind.String) throw new LocalApiException($"Provide the {name} as a data URL.");
        ReadOnlySpan<char> data = ApiChatRequest.ReadImageDataUrl(value.GetString()!, out ImageEncoding encoding);
        byte[] bytes = Convert.FromBase64String(data.ToString());
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (encoding == ImageEncoding.Png && decoder is not PngBitmapDecoder ||
                encoding == ImageEncoding.Jpeg && decoder is not JpegBitmapDecoder)
                throw new LocalApiException($"The {name} format must match its data URL.");
            BitmapFrame frame = decoder.Frames[0];
            if (frame.PixelWidth is < 1 or > 4096 || frame.PixelHeight is < 1 or > 4096)
                throw new LocalApiException($"Keep the {name} within 4096 pixels per side.");
            return new(new(Guid.NewGuid(), name, frame.PixelWidth, frame.PixelHeight, encoding), bytes);
        }
        catch (Exception error) when (error is FileFormatException or NotSupportedException or ArgumentException or IOException or COMException or OverflowException)
        {
            throw new LocalApiException($"The {name} couldn't be decoded.");
        }
    }

    private async Task<string[]> SaveImagesAsync(GeneratedImages batch, CancellationToken cancellation)
    {
        string folder = Path.Combine(workspace, "MCP Images");
        Directory.CreateDirectory(folder);
        var files = new List<string>(batch.Result.Images.Length);
        try
        {
            foreach (byte[] image in batch.Result.Images)
            {
                cancellation.ThrowIfCancellationRequested();
                string extension = batch.Encoding == ImageEncoding.Png ? "png" : "jpg";
                string path = Path.Combine(folder, $"Nothing-{Guid.NewGuid():N}.{extension}");
                await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16 * 1024, FileOptions.Asynchronous);
                files.Add(path);
                await output.WriteAsync(image, cancellation).ConfigureAwait(false);
            }
            return [.. files];
        }
        catch
        {
            foreach (string file in files)
            {
                try { File.Delete(file); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    private static JsonElement Property(JsonElement value, string name) => value.TryGetProperty(name, out JsonElement property) ? property : default;
    private static CallToolResult Result(string text, bool error = false) =>
        new() { Content = [new TextContentBlock { Text = text }], IsError = error };

    public static string BuildClientConfigSnippet(string client, string bearerKey, string? endpoint = null)
    {
        string url = string.IsNullOrWhiteSpace(endpoint) ? LocalServer.McpAddress : endpoint.TrimEnd('/');
        string safeKey = string.IsNullOrWhiteSpace(bearerKey) ? "<YOUR_IMAGE_MCP_KEY>" : bearerKey;
        return client.Trim().ToLowerInvariant() switch
        {
            "hermes" => $"""
                mcp_servers:
                  nothing_images:
                    url: {url}
                    headers:
                      Authorization: "Bearer {safeKey}"
                    tool_timeout: 600
                """,
            "codex" => $$"""
                [mcp_servers.nothing_images]
                url = "{{url}}"
                http_headers = { Authorization = "Bearer {{safeKey}}" }
                """,
            "opencode" => $$"""
                {
                  "mcp": {
                    "nothing-images": {
                      "type": "remote",
                      "url": "{{url}}",
                      "headers": { "Authorization": "Bearer {{safeKey}}" }
                    }
                  }
                }
                """,
            "gemini" or "gemini-cli" => $$"""
                {
                  "mcpServers": {
                    "nothing-images": {
                      "httpUrl": "{{url}}",
                      "headers": { "Authorization": "Bearer {{safeKey}}" }
                    }
                  }
                }
                """,
            "cursor" => $$"""
                {
                  "mcpServers": {
                    "nothing-images": {
                      "url": "{{url}}",
                      "headers": { "Authorization": "Bearer {{safeKey}}" }
                    }
                  }
                }
                """,
            _ => $"claude mcp add --transport http nothing-images {url} --header \"Authorization: Bearer {safeKey}\"",
        };
    }

    private sealed record GeneratedImages(DiffusionResult Result, long Seed, ImageEncoding Encoding)
    {
        public string MimeType => Encoding == ImageEncoding.Png ? "image/png" : "image/jpeg";
    }
}
