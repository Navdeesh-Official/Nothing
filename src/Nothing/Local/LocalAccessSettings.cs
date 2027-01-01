using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nothing;

internal sealed partial record LocalAccessSettings(
    bool ApiEnabled,
    bool McpEnabled,
    string ApiKey,
    string McpKey,
    bool CuMcpEnabled = false,
    string? CuMcpKey = null)
{
    public static LocalAccessSettings Default() => new(true, true, NewKey(), NewKey(), false, NewKey());

    public static string NewKey() => "nothing-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    public static bool ValidKey(string? key) => key is { Length: > 0 and <= 256 } && BearerToken().IsMatch(key);

    public string EffectiveCuMcpKey => !string.IsNullOrEmpty(CuMcpKey) ? CuMcpKey : "";

    public bool HasDistinctValidKeys() =>
        ValidKey(ApiKey) && ValidKey(McpKey) &&
        !string.Equals(ApiKey, McpKey, StringComparison.Ordinal) &&
        (string.IsNullOrEmpty(CuMcpKey) ||
         (ValidKey(CuMcpKey) &&
          !string.Equals(CuMcpKey, ApiKey, StringComparison.Ordinal) &&
          !string.Equals(CuMcpKey, McpKey, StringComparison.Ordinal)));

    public override string ToString() => $"Local access (API {ApiEnabled}, ImageMCP {McpEnabled}, CuMCP {CuMcpEnabled})";

    [GeneratedRegex(@"\A[A-Za-z0-9._~+/-]+=*\z")]
    private static partial Regex BearerToken();
}

internal sealed class LocalAccessStore(AppPaths paths)
{
    private string SettingsFile => Path.Combine(paths.Data, "local-access.json");
    public string? Notice { get; private set; }

    public LocalAccessSettings Load()
    {
        bool recovered = false;
        try
        {
            using FileStream input = File.OpenRead(SettingsFile);
            SavedAccess saved = JsonSerializer.Deserialize<SavedAccess>(input) ??
                throw new InvalidDataException("Missing local access settings.");
            string apiKey = Unprotect(saved.ProtectedApiKey);
            string mcpKey = Unprotect(saved.ProtectedMcpKey);
            if (!LocalAccessSettings.ValidKey(apiKey) || !LocalAccessSettings.ValidKey(mcpKey) || apiKey == mcpKey)
                throw new InvalidDataException("Invalid local access keys.");
            string cuMcpKey;
            bool migratedCuKey = false;
            if (saved.ProtectedCuMcpKey is { Length: > 0 })
            {
                cuMcpKey = Unprotect(saved.ProtectedCuMcpKey);
                if (!LocalAccessSettings.ValidKey(cuMcpKey) || cuMcpKey == apiKey || cuMcpKey == mcpKey)
                    throw new InvalidDataException("Invalid Computer Use MCP key.");
            }
            else
            {
                do { cuMcpKey = LocalAccessSettings.NewKey(); }
                while (cuMcpKey == apiKey || cuMcpKey == mcpKey);
                migratedCuKey = true;
            }
            var loaded = new LocalAccessSettings(saved.ApiEnabled, saved.McpEnabled, apiKey, mcpKey, saved.CuMcpEnabled, cuMcpKey);
            if (migratedCuKey)
            {
                try { Save(loaded); } catch { }
            }
            Notice = null;
            return loaded;
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is CryptographicException or InvalidDataException or JsonException)
        {
            recovered = true;
            Notice = "Local API/MCP keys couldn't be decrypted and were regenerated. Update connected clients with the new keys in Settings.";
        }

        LocalAccessSettings settings = LocalAccessSettings.Default();
        try { Save(settings); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            if (!recovered) Notice = "Couldn't save new local API/MCP keys. Check that the Data folder is writable.";
        }
        return settings;
    }

    public void Save(LocalAccessSettings settings)
    {
        if (!LocalAccessSettings.ValidKey(settings.ApiKey) || !LocalAccessSettings.ValidKey(settings.McpKey))
            throw new InvalidDataException("API and Image MCP keys must be valid bearer tokens.");
        if (settings.ApiKey == settings.McpKey)
            throw new InvalidDataException("API and Image MCP keys must be different.");
        string cuKey = !string.IsNullOrEmpty(settings.CuMcpKey) ? settings.CuMcpKey : LocalAccessSettings.NewKey();
        if (!LocalAccessSettings.ValidKey(cuKey) || cuKey == settings.ApiKey || cuKey == settings.McpKey)
            throw new InvalidDataException("Computer Use MCP key must be valid and distinct from the other keys.");

        Directory.CreateDirectory(paths.Data);
        string staged = Path.Combine(paths.Data, $".local-access-{Guid.NewGuid():N}.tmp");
        try
        {
            var saved = new SavedAccess(settings.ApiEnabled, settings.McpEnabled,
                Protect(settings.ApiKey), Protect(settings.McpKey),
                settings.CuMcpEnabled, Protect(cuKey));
            using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(stream, saved);
            File.Move(staged, SettingsFile, overwrite: true);
        }
        finally
        {
            try { File.Delete(staged); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static byte[] Protect(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        try { return ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string Unprotect(byte[]? protectedValue)
    {
        if (protectedValue is null) throw new InvalidDataException("Missing local access key.");
        byte[] bytes = ProtectedData.Unprotect(protectedValue, null, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private sealed record SavedAccess(
        bool ApiEnabled,
        bool McpEnabled,
        byte[] ProtectedApiKey,
        byte[] ProtectedMcpKey,
        bool CuMcpEnabled = false,
        byte[]? ProtectedCuMcpKey = null);
}
