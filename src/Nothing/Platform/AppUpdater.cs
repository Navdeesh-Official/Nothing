using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nothing;

internal enum NothingEditionKind
{
    Full,
    Slim,
}

internal sealed record UpdateInfo(
    string TagName,
    string VersionText,
    string ReleaseNotes,
    string ReleasePageUrl,
    string AssetName,
    string AssetDownloadUrl,
    long AssetSizeBytes,
    string? ChecksumsDownloadUrl,
    NothingEditionKind Edition);

internal sealed record UpdateProgress(string Stage, long BytesReceived, long TotalBytes)
{
    public double Fraction => TotalBytes > 0 ? Math.Clamp((double)BytesReceived / TotalBytes, 0, 1) : 0;
}

internal sealed record UpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    NothingEditionKind InstalledEdition,
    UpdateInfo? Latest,
    string? Error = null);

/// <summary>
/// Safe, SHA-256 verified in-app updater pulling directly from GitHub Releases.
/// Preserves Data/, Models/, and user settings across atomic app swaps.
/// </summary>
internal static class AppUpdater
{
    public const string RepoOwner = "Navdeesh-Official";
    public const string RepoName = "Nothing";
    public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/latest";

    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Nothing/{GetCurrentVersion()} (+https://github.com/{RepoOwner}/{RepoName})");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static string GetCurrentVersion()
    {
        var asm = typeof(AppUpdater).Assembly;
        string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');
            string clean = (plus >= 0 ? info[..plus] : info).Trim();
            if (clean.StartsWith('v') || clean.StartsWith('V')) clean = clean[1..];
            if (clean.Length > 0) return clean;
        }
        Version? v = asm.GetName().Version;
        return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    public static NothingEditionKind DetectInstalledEdition(string installRoot)
    {
        try
        {
            string vulkan = Path.Combine(installRoot, "engine", "win-x64", "vulkan", "llama-server.exe");
            string cpu = Path.Combine(installRoot, "engine", "win-x64", "cpu", "llama-server.exe");
            if (File.Exists(vulkan) || File.Exists(cpu))
                return NothingEditionKind.Full;
        }
        catch { }
        return NothingEditionKind.Slim;
    }

    public static bool TryParseSemVer(string raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        int dash = s.IndexOf('-');
        if (dash >= 0) return false; // Skip prereleases during automatic stable update checks
        int plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        string[] parts = s.Split('.');
        if (parts.Length < 2 || parts.Length > 4) return false;
        int major = 0, minor = 0, build = 0, rev = 0;
        if (!int.TryParse(parts[0], out major) || major < 0) return false;
        if (!int.TryParse(parts[1], out minor) || minor < 0) return false;
        if (parts.Length >= 3 && (!int.TryParse(parts[2], out build) || build < 0)) return false;
        if (parts.Length >= 4 && (!int.TryParse(parts[3], out rev) || rev < 0)) return false;
        version = parts.Length == 4 ? new Version(major, minor, build, rev) : new Version(major, minor, build);
        return true;
    }

    public static bool IsNewerVersion(string candidate, string current) =>
        TryParseSemVer(candidate, out Version c) &&
        TryParseSemVer(current, out Version cur) &&
        c > cur;

    public static string? ParseExpectedSha256(string sha256SumsText, string assetName)
    {
        if (string.IsNullOrWhiteSpace(sha256SumsText) || string.IsNullOrWhiteSpace(assetName))
            return null;
        foreach (string rawLine in sha256SumsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length < 66) continue;
            string hash = line[..64];
            if (!hash.All(Uri.IsHexDigit)) continue;
            string filePart = line[64..].TrimStart(' ', '\t', '*');
            if (string.Equals(filePart, assetName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(filePart), assetName, StringComparison.OrdinalIgnoreCase))
                return hash.ToUpperInvariant();
        }
        return null;
    }

    public static bool IsSafeUpdateEntryPath(string entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName)) return false;
        if (entryName.IndexOfAny(['\0', '\r', '\n']) >= 0) return false;
        string norm = entryName.Replace('\\', '/');
        if (norm.StartsWith('/') || norm.Contains(':')) return false;
        string[] segments = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;
        if (segments.Any(seg => seg is "." or "..")) return false;
        // Never allow an update archive to overwrite user chats, settings, keys, or downloaded weights.
        string top = segments[0];
        if (string.Equals(top, "Data", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.Equals(top, "Models", StringComparison.OrdinalIgnoreCase) &&
            !(segments.Length == 2 && string.Equals(segments[1], "models.example.json", StringComparison.OrdinalIgnoreCase)))
            return false;
        return true;
    }

    // The release page redirects to /releases/tag/<tag>.
    internal static string? TagFromReleaseUrl(Uri? url)
    {
        string path = url?.AbsolutePath ?? "";
        const string marker = "/releases/tag/";
        int at = path.IndexOf(marker, StringComparison.Ordinal);
        string tag = at < 0 ? "" : path[(at + marker.Length)..].Trim('/');
        return tag.Length > 0 && !tag.Contains('/') ? tag : null;
    }

    private static async Task<UpdateCheckResult> CheckReleasePageAsync(string current, NothingEditionKind edition, CancellationToken cancellation)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, ReleasesPageUrl);
        req.Headers.Accept.ParseAdd("text/html");
        using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode || TagFromReleaseUrl(resp.RequestMessage?.RequestUri) is not { } tag)
            return new(false, current, edition, null, $"GitHub returned HTTP {(int)resp.StatusCode}.");
        string file = $"Nothing-{tag}-win-x64{(edition == NothingEditionKind.Full ? "" : "-slim")}.zip";
        string files = $"https://github.com/{RepoOwner}/{RepoName}/releases/download/{tag}/";
        string version = tag.TrimStart('v', 'V');
        var info = new UpdateInfo(tag, version, "", ReleasesPageUrl, file, files + file, 0, files + "SHA256SUMS.txt", edition);
        return new(IsNewerVersion(version, current), current, edition, info);
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(string installRoot, CancellationToken cancellation = default)
    {
        string current = GetCurrentVersion();
        NothingEditionKind edition = DetectInstalledEdition(installRoot);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            // GitHub limits API requests per network, so shared networks can be refused here.
            if (!resp.IsSuccessStatusCode)
                return await CheckReleasePageAsync(current, edition, cancellation).ConfigureAwait(false);

            using Stream stream = await resp.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            using JsonDocument doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation).ConfigureAwait(false);
            JsonElement root = doc.RootElement;
            string tag = root.TryGetProperty("tag_name", out JsonElement t) ? (t.GetString() ?? "").Trim() : "";
            string pageUrl = root.TryGetProperty("html_url", out JsonElement u) ? (u.GetString() ?? ReleasesPageUrl) : ReleasesPageUrl;
            string body = root.TryGetProperty("body", out JsonElement b) ? (b.GetString() ?? "").Trim() : "";
            bool draft = root.TryGetProperty("draft", out JsonElement d) && d.GetBoolean();
            bool prerelease = root.TryGetProperty("prerelease", out JsonElement p) && p.GetBoolean();

            if (draft || prerelease || string.IsNullOrWhiteSpace(tag))
                return new(false, current, edition, null);

            string wantAsset = edition == NothingEditionKind.Full
                ? $"Nothing-{tag}-win-x64.zip"
                : $"Nothing-{tag}-win-x64-slim.zip";

            string? assetUrl = null;
            string? assetName = null;
            long assetSize = 0;
            string? sumsUrl = null;

            if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement a in assets.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out JsonElement n) ? (n.GetString() ?? "") : "";
                    string dl = a.TryGetProperty("browser_download_url", out JsonElement urlEl) ? (urlEl.GetString() ?? "") : "";
                    long sz = a.TryGetProperty("size", out JsonElement szEl) && szEl.TryGetInt64(out long sVal) ? sVal : 0;
                    if (string.Equals(name, wantAsset, StringComparison.OrdinalIgnoreCase))
                    {
                        assetName = name;
                        assetUrl = dl;
                        assetSize = sz;
                    }
                    else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        sumsUrl = dl;
                    }
                }
            }

            if (assetUrl is null || assetName is null)
                return new(false, current, edition, null, $"Release {tag} does not include {wantAsset}.");

            string verText = tag.StartsWith('v') || tag.StartsWith('V') ? tag[1..] : tag;
            bool newer = IsNewerVersion(verText, current);
            var info = new UpdateInfo(tag, verText, body, pageUrl, assetName, assetUrl, assetSize, sumsUrl, edition);
            return new(newer, current, edition, info);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(false, current, edition, null, ex.Message);
        }
    }

    public static async Task<string> DownloadVerifyAndExtractAsync(
        UpdateInfo info,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellation = default)
    {
        if (string.IsNullOrWhiteSpace(info.ChecksumsDownloadUrl))
            throw new InvalidOperationException("Release is missing SHA256SUMS.txt — refusing unverified update.");

        string workDir = Path.Combine(Path.GetTempPath(), "NothingUpdate", $"{info.VersionText}-{Guid.NewGuid():N}");
        string zipPath = Path.Combine(workDir, info.AssetName);
        string stagingDir = Path.Combine(workDir, "staging");
        Directory.CreateDirectory(stagingDir);

        try
        {
            progress?.Report(new("Fetching SHA256SUMS.txt…", 0, Math.Max(1, info.AssetSizeBytes)));
            string sumsText = await Client.GetStringAsync(info.ChecksumsDownloadUrl, cancellation).ConfigureAwait(false);
            string? expectedHash = ParseExpectedSha256(sumsText, info.AssetName);
            if (expectedHash is null)
                throw new InvalidOperationException($"SHA-256 digest for {info.AssetName} was not found in SHA256SUMS.txt.");

            using (var resp = await Client.GetAsync(info.AssetDownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? info.AssetSizeBytes;
                await using Stream src = await resp.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
                await using FileStream dst = new(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                byte[] buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await src.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                    received += read;
                    progress?.Report(new("Downloading update…", received, total));
                }
            }

            progress?.Report(new("Verifying SHA-256 integrity…", info.AssetSizeBytes, info.AssetSizeBytes));
            string actualHash;
            await using (FileStream fs = File.OpenRead(zipPath))
                actualHash = Convert.ToHexString(await SHA256.HashDataAsync(fs, cancellation).ConfigureAwait(false));

            if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Downloaded archive SHA-256 did not match SHA256SUMS.txt. Update aborted.");

            progress?.Report(new("Extracting verified files…", info.AssetSizeBytes, info.AssetSizeBytes));
            string fullStagingRoot = Path.GetFullPath(stagingDir) + Path.DirectorySeparatorChar;
            using (ZipArchive archive = ZipFile.OpenRead(zipPath))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
                    if (!IsSafeUpdateEntryPath(entry.FullName)) continue;
                    string destPath = Path.GetFullPath(Path.Combine(stagingDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                    if (!destPath.StartsWith(fullStagingRoot, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Unsafe archive path blocked: {entry.FullName}");
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    entry.ExtractToFile(destPath, overwrite: true);
                }
            }

            try { File.Delete(zipPath); } catch { }
            return stagingDir;
        }
        catch
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
            throw;
        }
    }

    public static void LaunchUpdaterAndRestart(string stagingDir, string installRoot, int currentPid)
    {
        string workRoot = Path.GetDirectoryName(stagingDir) ?? Path.GetTempPath();
        string scriptPath = Path.Combine(workRoot, "apply-update.ps1");
        string safeStage = stagingDir.Replace("'", "''");
        string safeTarget = Path.GetFullPath(installRoot).TrimEnd(Path.DirectorySeparatorChar).Replace("'", "''");
        string safeWork = workRoot.Replace("'", "''");

        // Swaps only app binaries / engines / licenses / launcher — NEVER touches Data/ or user Models/.
        string script = $$"""
            $ErrorActionPreference = 'Stop'
            $stage = '{{safeStage}}'
            $target = '{{safeTarget}}'
            $work = '{{safeWork}}'
            $parentPid = {{currentPid}}

            for ($i = 0; $i -lt 40; $i++) {
                if (-not (Get-Process -Id $parentPid -ErrorAction SilentlyContinue)) { break }
                Start-Sleep -Milliseconds 500
            }

            Get-CimInstance Win32_Process | Where-Object {
                ($_.Name -eq 'Nothing.exe' -or $_.Name -eq 'llama-server.exe' -or $_.Name -eq 'sd-server.exe' -or $_.Name -eq 'whisper-server.exe') -and
                ($_.ExecutablePath -and $_.ExecutablePath.StartsWith($target, [System.StringComparison]::OrdinalIgnoreCase))
            } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
            Start-Sleep -Milliseconds 600

            function Swap-Dir($sub) {
                $src = Join-Path $stage $sub
                if (-not (Test-Path $src)) { return }
                $dst = Join-Path $target $sub
                $bak = "$dst.update-prev"
                if (Test-Path $bak) { Remove-Item -Recurse -Force $bak }
                New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
                if (Test-Path $dst) { Move-Item -Path $dst -Destination $bak }
                try {
                    Move-Item -Path $src -Destination $dst
                    if (Test-Path $bak) { Remove-Item -Recurse -Force $bak -ErrorAction SilentlyContinue }
                } catch {
                    if ((Test-Path $bak) -and -not (Test-Path $dst)) { Move-Item -Path $bak -Destination $dst }
                    throw
                }
            }

            Swap-Dir 'app\x64'
            Swap-Dir 'engine'
            Swap-Dir 'licenses'

            foreach ($file in @('Nothing.exe', 'LICENSE', 'README.md')) {
                $sf = Join-Path $stage $file
                if (Test-Path $sf) { Copy-Item -Path $sf -Destination (Join-Path $target $file) -Force }
            }
            $ex = Join-Path $stage 'Models\models.example.json'
            if (Test-Path $ex) {
                $md = Join-Path $target 'Models'
                New-Item -ItemType Directory -Force -Path $md | Out-Null
                Copy-Item -Path $ex -Destination (Join-Path $md 'models.example.json') -Force
            }

            $exe = Join-Path $target 'Nothing.exe'
            if (Test-Path $exe) {
                Start-Process -FilePath $exe -WorkingDirectory $target
            }
            Start-Sleep -Seconds 2
            Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
            """;

        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
    }
}
