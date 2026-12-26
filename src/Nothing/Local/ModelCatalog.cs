using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nothing;

internal sealed record ModelSlot(int Slot, string Name, string File, bool Vision, string? Projector,
    string? Quantization, int Context, int MaxContext, double? Temperature, string? MissingFile, long ModificationStamp)
{
    public string DisplayName
    {
        get
        {
            string shortName = Name[(Name.LastIndexOf('/') + 1)..];
            return shortName.EndsWith("-GGUF", StringComparison.OrdinalIgnoreCase) ? shortName[..^5] : shortName;
        }
    }

    public bool UsesInferSsd { get; init; }
    public ProviderConfig? RemoteProvider { get; init; }
    public bool IsRemote => RemoteProvider is not null;
    public bool IsComputerUseOnly =>
        !IsRemote &&
        (Name.Contains("vocaela", StringComparison.OrdinalIgnoreCase) ||
         DisplayName.Contains("vocaela", StringComparison.OrdinalIgnoreCase) ||
         Name.Contains("mage-vl", StringComparison.OrdinalIgnoreCase) ||
         Name.Contains("mage_vl", StringComparison.OrdinalIgnoreCase) ||
         Name.Contains("magevl", StringComparison.OrdinalIgnoreCase) ||
         DisplayName.Contains("mage-vl", StringComparison.OrdinalIgnoreCase) ||
         DisplayName.Contains("magevl", StringComparison.OrdinalIgnoreCase));
    public string Alias => RemoteProvider?.Model ?? (UsesInferSsd ? Path.GetFileName(File) : $"nothing-{Slot}");
    public bool IsAvailable => RemoteProvider is { } rp ? rp.IsConfigured : MissingFile is null;
    public int InitialContext => Math.Clamp(Context == 0 ? 8192 : Context, 1024, 65536);
    public int ContextLimit => Math.Clamp(MaxContext == 0 ? (Vision ? 65536 : 32768) : MaxContext, InitialContext, 131072);
}

internal sealed class ModelCatalog
{
    public ModelSlot[] Slots { get; }
    public int? DefaultSlot { get; }
    public int? LastVisionSlot { get; }

    private ModelCatalog(ModelSlot[] slots, int? defaultSlot, int? lastVisionSlot)
    {
        Slots = slots;
        DefaultSlot = defaultSlot;
        LastVisionSlot = lastVisionSlot;
    }

    public static ModelCatalog Empty { get; } = new([], null, null);

    public ModelSlot? Select(int? preferred) =>
        Find(preferred) ?? Find(DefaultSlot) ?? Slots.FirstOrDefault(slot => slot.IsAvailable);

    public ModelSlot? SelectForChat(int? preferred)
    {
        if (Find(preferred) is { IsComputerUseOnly: false } pref) return pref;
        if (Find(DefaultSlot) is { IsComputerUseOnly: false } def) return def;
        return Slots.FirstOrDefault(slot => slot.IsAvailable && !slot.IsComputerUseOnly);
    }

    public ModelSlot? Find(int? number) => Slots.FirstOrDefault(slot => slot.Slot == number && slot.IsAvailable);

    public ModelSlot? FindVision() => Find(LastVisionSlot) is { Vision: true } preferred
        ? preferred : Slots.FirstOrDefault(slot => slot.Vision && slot.IsAvailable);

    public ModelSlot? FindVisionForChat() =>
        Find(LastVisionSlot) is { Vision: true, IsComputerUseOnly: false } preferred
            ? preferred
            : Slots.FirstOrDefault(slot => slot.Vision && slot.IsAvailable && !slot.IsComputerUseOnly);

    public ModelCatalog WithRemoteProviders(ProviderConfig[]? providers)
    {
        var keep = Slots.Where(s => !s.IsRemote || ProviderPresets.IsChatGptSubscription(s.RemoteProvider)).ToList();
        if (providers is { Length: > 0 })
        {
            int nextSlot = 100;
            foreach (ProviderConfig p in providers)
            {
                if (ProviderPresets.IsChatGptSubscription(p)) continue;
                string? missing = p.IsConfigured ? null : p.MissingReason;
                keep.Add(new ModelSlot(
                    Slot: nextSlot++,
                    Name: string.IsNullOrWhiteSpace(p.Model) ? p.Name : p.Model,
                    File: "",
                    Vision: p.SupportsVision,
                    Projector: null,
                    Quantization: p.Name,
                    Context: Math.Clamp(p.ContextLimit, 4096, 65536),
                    MaxContext: Math.Clamp(p.ContextLimit, 4096, 131072),
                    Temperature: null,
                    MissingFile: missing,
                    ModificationStamp: 0)
                {
                    RemoteProvider = p,
                });
            }
        }
        return new(keep.ToArray(), DefaultSlot, LastVisionSlot);
    }

    public ModelCatalog WithChatGptSubscription(ChatGptAccountState? account, ThinkingLevel? thinkingOverride = null)
    {
        var keep = Slots.Where(s => !ProviderPresets.IsChatGptSubscription(s.RemoteProvider)).ToList();
        if (account is { IsSignedIn: true })
        {
            string model = string.IsNullOrWhiteSpace(account.SelectedModel) ? ChatGptSubscriptionAuth.DefaultModel : account.SelectedModel.Trim();
            ThinkingLevel effThinking = thinkingOverride ?? account.DefaultThinking;
            var rp = new ProviderConfig(
                Id: ChatGptSubscriptionAuth.ProviderId,
                Name: "ChatGPT",
                EndpointType: ProviderEndpointType.ChatGptSubscription,
                EndpointUrl: ChatGptSubscriptionAuth.ResponsesEndpoint,
                Model: model,
                Enabled: true,
                SupportsVision: true,
                SupportsTools: true,
                ContextLimit: 256000,
                DefaultThinking: effThinking,
                SendReasoningSummary: effThinking is not (ThinkingLevel.Off or ThinkingLevel.Instant),
                ProtectedApiKey: account.ProtectedAccessToken);
            keep.Add(new ModelSlot(
                Slot: 99,
                Name: model,
                File: "",
                Vision: true,
                Projector: null,
                Quantization: "ChatGPT",
                Context: 65536,
                MaxContext: 131072,
                Temperature: null,
                MissingFile: null,
                ModificationStamp: 0)
            {
                RemoteProvider = rp,
            });
        }
        return new(keep.ToArray(), DefaultSlot, LastVisionSlot);
    }

    public static ModelCatalog Load(AppPaths paths)
    {
        string catalogFile = Path.Combine(paths.Models, "models.json");
        if (!System.IO.File.Exists(catalogFile))
            return Empty;

        using var source = System.IO.File.OpenRead(catalogFile);
        var document = JsonSerializer.Deserialize<CatalogFile>(source)
            ?? throw new InvalidDataException("Models/models.json is empty.");
        if (document.Slots is null)
            throw new InvalidDataException("Models/models.json needs a slots object.");

        var slots = new List<ModelSlot>(document.Slots.Count);
        foreach ((string key, CatalogSlot? entry) in document.Slots)
        {
            if (!int.TryParse(key, out int number) || number is < 0 or > ModelLibrary.LastSlot || entry is not { Enabled: true } ||
                string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.File))
                continue;

            string file = paths.ModelFile(entry.File);
            string? projector = string.IsNullOrWhiteSpace(entry.Mmproj) ? null : paths.ModelFile(entry.Mmproj);
            var weights = new FileInfo(file);
            var projection = projector is null ? null : new FileInfo(projector);
            string? missing = !weights.Exists ? weights.Name
                : entry.Vision && projection?.Exists != true ? projection?.Name ?? "Vision projector" : null;
            slots.Add(new(number, entry.Name, file, entry.Vision, projector,
                entry.Quantization, entry.Context, entry.MaxContext, entry.Temperature, missing,
                weights.LastWriteTimeUtc.Ticks ^ (projection?.LastWriteTimeUtc.Ticks ?? 0)));
        }

#if NOTHING_LAPTOP
        int inferSsdSlot = Enumerable.Range(0, 10).FirstOrDefault(number => slots.All(slot => slot.Slot != number), -1);
        if (inferSsdSlot >= 0 && InferSsdQwen.CreateSlot(inferSsdSlot) is { MissingFile: null } inferSsd) slots.Add(inferSsd);
#endif
        return new(slots.OrderBy(slot => slot.Slot).ToArray(),
            int.TryParse(document.DefaultSlot, out int defaultSlot) ? defaultSlot : null,
            int.TryParse(document.LastVisionSlot, out int lastVisionSlot) ? lastVisionSlot : null);
    }

    private sealed class CatalogFile
    {
        [JsonPropertyName("slots")] public Dictionary<string, CatalogSlot?>? Slots { get; init; }
        [JsonPropertyName("default_slot")] public string? DefaultSlot { get; init; }
        [JsonPropertyName("last_vision_slot")] public string? LastVisionSlot { get; init; }
    }

    private sealed class CatalogSlot
    {
        [JsonPropertyName("name")] public string? Name { get; init; }
        [JsonPropertyName("file")] public string? File { get; init; }
        [JsonPropertyName("vision")] public bool Vision { get; init; }
        [JsonPropertyName("mmproj")] public string? Mmproj { get; init; }
        [JsonPropertyName("enabled")] public bool Enabled { get; init; }
        [JsonPropertyName("quantization")] public string? Quantization { get; init; }
        [JsonPropertyName("context")] public int Context { get; init; }
        [JsonPropertyName("max_context")] public int MaxContext { get; init; }
        [JsonPropertyName("temperature")] public double? Temperature { get; init; }
    }
}

internal sealed record AppPaths(string Root)
{
    public string Models => Path.Combine(Root, "Models");
    public string Data => Path.Combine(Root, "Data");

    public static AppPaths Discover()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "Models")) &&
                (File.Exists(Path.Combine(directory.FullName, "Nothing.exe")) ||
                 Directory.Exists(Path.Combine(directory.FullName, "assets"))))
                return new(directory.FullName);
            directory = directory.Parent;
        }
        return new(AppContext.BaseDirectory);
    }

    public string ModelFile(string configured)
    {
        string relative = configured.Trim().Replace('/', Path.DirectorySeparatorChar);
        if (relative.StartsWith("Models" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            relative = relative[7..];
        if (Path.IsPathRooted(relative))
            throw new InvalidDataException("Model paths must point into the Models folder.");

        string fullPath = Path.GetFullPath(relative, Models);
        string withinModels = Path.GetRelativePath(Models, fullPath);
        if (withinModels == ".." || withinModels.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(withinModels) || !Path.GetExtension(withinModels).Equals(".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Model paths must point to a GGUF file in the Models folder.");
        return fullPath;
    }

    public string Server(bool vulkan)
    {
        string rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
        return Path.Combine(Root, "engine", rid, vulkan ? "vulkan" : "cpu", "llama-server.exe");
    }
}
