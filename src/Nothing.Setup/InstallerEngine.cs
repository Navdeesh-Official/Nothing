using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace NothingSetup;

internal sealed record SetupOptions(
    string Edition, // "full" | "slim"
    string InstallDir,
    bool CreateStartMenu,
    bool CreateDesktop,
    bool LaunchOnStartup,
    bool LaunchAfter);

internal sealed record ReleaseAsset(string TagName, string Version, string FileName, string DownloadUrl, long SizeBytes, string? ChecksumsUrl);

internal sealed record SetupProgress(string Stage, double Fraction, string Detail = "");

internal static class InstallerEngine
{
    public const string RepoOwner = "Navdeesh-Official";
    public const string RepoName = "Nothing";
    public const string LatestApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    private const string UninstallRegPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Nothing";
    private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static readonly string Version = typeof(InstallerEngine).Assembly.GetName().Version!.ToString(3);
    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"NothingSetup/{Version} (+https://github.com/{RepoOwner}/{RepoName})");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static string DefaultInstallDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Nothing");

    public static string? FindLocalZip(string edition)
    {
        string baseDir = AppContext.BaseDirectory;
        if (!Directory.Exists(baseDir)) return null;
        string[] files = Directory.GetFiles(baseDir, "Nothing-*-win-x64*.zip");
        return edition == "slim"
            ? files.FirstOrDefault(f => f.EndsWith("-slim.zip", StringComparison.OrdinalIgnoreCase))
            : files.FirstOrDefault(f => !f.EndsWith("-slim.zip", StringComparison.OrdinalIgnoreCase));
    }

    public static async Task<ReleaseAsset> FetchLatestAssetAsync(string edition, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(LatestApiUrl, ct).ConfigureAwait(false);
        // GitHub limits API requests per network, so shared networks can be refused here.
        if (!resp.IsSuccessStatusCode) return await FetchFromReleasePageAsync(edition, ct).ConfigureAwait(false);
        using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        JsonElement root = doc.RootElement;
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        string want = edition == "slim" ? $"Nothing-{tag}-win-x64-slim.zip" : $"Nothing-{tag}-win-x64.zip";

        string? assetUrl = null;
        long size = 0;
        string? sumsUrl = null;
        foreach (JsonElement a in root.GetProperty("assets").EnumerateArray())
        {
            string name = a.GetProperty("name").GetString() ?? "";
            string dl = a.GetProperty("browser_download_url").GetString() ?? "";
            long sz = a.TryGetProperty("size", out var s) && s.TryGetInt64(out long sv) ? sv : 0;
            if (string.Equals(name, want, StringComparison.OrdinalIgnoreCase)) { assetUrl = dl; size = sz; }
            else if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) sumsUrl = dl;
        }
        if (assetUrl is null) throw new InvalidOperationException($"Latest release {tag} is missing {want}.");
        return new(tag, tag.TrimStart('v', 'V'), want, assetUrl, size, sumsUrl);
    }

    private static async Task<ReleaseAsset> FetchFromReleasePageAsync(string edition, CancellationToken ct)
    {
        string releases = $"https://github.com/{RepoOwner}/{RepoName}/releases";
        using var req = new HttpRequestMessage(HttpMethod.Get, releases + "/latest");
        req.Headers.Accept.ParseAdd("text/html");
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        // The page redirects to /releases/tag/<tag>.
        string path = resp.RequestMessage?.RequestUri?.AbsolutePath ?? "";
        string tag = path.Contains("/releases/tag/", StringComparison.Ordinal) ? path[(path.LastIndexOf('/') + 1)..] : "";
        if (tag.Length == 0) throw new InvalidOperationException("Could not find the latest release on GitHub.");
        string file = $"Nothing-{tag}-win-x64{(edition == "slim" ? "-slim" : "")}.zip";
        string files = $"{releases}/download/{tag}/";
        return new(tag, tag.TrimStart('v', 'V'), file, files + file, 0, files + "SHA256SUMS.txt");
    }

    public static string? ParseExpectedSha256(string sumsText, string fileName)
    {
        foreach (string raw in sumsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.Length < 66) continue;
            string hash = line[..64];
            if (!hash.All(Uri.IsHexDigit)) continue;
            string file = line[64..].TrimStart(' ', '\t', '*');
            if (string.Equals(file, fileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(file), fileName, StringComparison.OrdinalIgnoreCase))
                return hash.ToUpperInvariant();
        }
        return null;
    }

    public static async Task InstallAsync(SetupOptions opts, IProgress<SetupProgress> progress, CancellationToken ct)
    {
        string installDir = Path.GetFullPath(opts.InstallDir);
        string tempDir = Path.Combine(Path.GetTempPath(), "NothingSetup", Guid.NewGuid().ToString("N"));
        string stageDir = Path.Combine(tempDir, "stage");
        Directory.CreateDirectory(stageDir);

        try
        {
            string zipPath;
            string version = Version;
            string? expectedHash = null;

            string? localZip = FindLocalZip(opts.Edition);
            if (localZip is not null)
            {
                zipPath = localZip;
                string name = Path.GetFileName(localZip);
                string localSums = Path.Combine(Path.GetDirectoryName(localZip)!, "SHA256SUMS.txt");
                if (File.Exists(localSums))
                    expectedHash = ParseExpectedSha256(await File.ReadAllTextAsync(localSums, ct).ConfigureAwait(false), name);
                progress.Report(new("Using bundled offline archive…", 0.25, name));
            }
            else
            {
                progress.Report(new("Finding latest release…", 0.04, "github.com"));
                ReleaseAsset asset = await FetchLatestAssetAsync(opts.Edition, ct).ConfigureAwait(false);
                version = asset.Version;
                zipPath = Path.Combine(tempDir, asset.FileName);

                if (!string.IsNullOrWhiteSpace(asset.ChecksumsUrl))
                {
                    string sumsText = await Http.GetStringAsync(asset.ChecksumsUrl, ct).ConfigureAwait(false);
                    expectedHash = ParseExpectedSha256(sumsText, asset.FileName);
                }

                if (expectedHash is null)
                    throw new InvalidOperationException($"Missing SHA-256 checksum for {asset.FileName}. Refusing unverified download.");

                using var resp = await Http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? asset.SizeBytes;
                await using (Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (FileStream dst = new(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                {
                    byte[] buf = new byte[81920];
                    long got = 0;
                    int n;
                    while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                        got += n;
                        double frac = total > 0 ? 0.08 + 0.56 * Math.Clamp((double)got / total, 0, 1) : 0.35;
                        progress.Report(new($"Downloading Nothing v{version}…", frac,
                            $"{got / (1024.0 * 1024.0):0.0} / {Math.Max(0.1, total / (1024.0 * 1024.0)):0.0} MiB"));
                    }
                }
            }

            if (expectedHash is not null)
            {
                progress.Report(new("Verifying SHA-256 integrity…", 0.68, Path.GetFileName(zipPath)));
                await using FileStream fs = File.OpenRead(zipPath);
                string actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false));
                if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("SHA-256 checksum mismatch. Installation aborted for safety.");
            }

            progress.Report(new("Extracting files…", 0.78, installDir));
            string fullStage = Path.GetFullPath(stageDir) + Path.DirectorySeparatorChar;
            using (ZipArchive zip = ZipFile.OpenRead(zipPath))
            {
                foreach (ZipArchiveEntry entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    string norm = entry.FullName.Replace('\\', '/');
                    if (norm.StartsWith('/') || norm.Contains(':') || norm.Split('/').Any(p => p is "." or ".."))
                        continue;
                    string dest = Path.GetFullPath(Path.Combine(stageDir, norm.Replace('/', Path.DirectorySeparatorChar)));
                    if (!dest.StartsWith(fullStage, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Unsafe archive path blocked: {entry.FullName}");
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    entry.ExtractToFile(dest, overwrite: true);
                }
            }

            progress.Report(new("Installing Nothing…", 0.90, "Preserving existing Data and Models"));
            StopRunningNothingIn(installDir);
            Directory.CreateDirectory(installDir);

            // Swap binary dirs atomically while strictly preserving Data/ and existing Models/ weights
            SwapDir(Path.Combine(stageDir, "app", "x64"), Path.Combine(installDir, "app", "x64"));
            SwapDir(Path.Combine(stageDir, "engine"), Path.Combine(installDir, "engine"));
            SwapDir(Path.Combine(stageDir, "licenses"), Path.Combine(installDir, "licenses"));

            foreach (string file in new[] { "Nothing.exe", "LICENSE", "README.md" })
            {
                string src = Path.Combine(stageDir, file);
                if (File.Exists(src)) File.Copy(src, Path.Combine(installDir, file), overwrite: true);
            }

            string exampleSrc = Path.Combine(stageDir, "Models", "models.example.json");
            if (File.Exists(exampleSrc))
            {
                string modelsDir = Path.Combine(installDir, "Models");
                Directory.CreateDirectory(modelsDir);
                File.Copy(exampleSrc, Path.Combine(modelsDir, "models.example.json"), overwrite: true);
            }

            // Copy setup executable itself so Windows Installed Apps can uninstall cleanly
            string? selfExe = Environment.ProcessPath;
            string installedSetup = Path.Combine(installDir, "Setup", "NothingSetup.exe");
            if (!string.IsNullOrWhiteSpace(selfExe) && File.Exists(selfExe) &&
                !string.Equals(Path.GetFullPath(selfExe), Path.GetFullPath(installedSetup), StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(installedSetup)!);
                File.Copy(selfExe, installedSetup, overwrite: true);
            }

            progress.Report(new("Creating shortcuts & registering app…", 0.96, ""));
            string targetExe = Path.Combine(installDir, "Nothing.exe");
            if (opts.CreateStartMenu)
                CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Nothing.lnk"), targetExe);
            if (opts.CreateDesktop)
                CreateShortcut(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Nothing.lnk"), targetExe);

            RegisterUninstall(installDir, installedSetup, targetExe, version, opts.Edition);
            SetStartup(opts.LaunchOnStartup, targetExe);

            progress.Report(new("Installed Nothing v" + version, 1.0, installDir));
            if (opts.LaunchAfter && File.Exists(targetExe))
                Process.Start(new ProcessStartInfo(targetExe) { WorkingDirectory = installDir, UseShellExecute = true });
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    public static void Uninstall(string installDir, bool purgeUserData)
    {
        string full = Path.GetFullPath(installDir);
        StopRunningNothingIn(full);

        string startLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Nothing.lnk");
        string deskLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Nothing.lnk");
        try { if (File.Exists(startLink)) File.Delete(startLink); } catch { }
        try { if (File.Exists(deskLink)) File.Delete(deskLink); } catch { }

        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallRegPath, throwOnMissingSubKey: false); } catch { }
        SetStartup(false, "");

        // Remove binaries & optionally Data/Models via delayed cmd helper (so running uninstaller can self-delete cleanly)
        var dirs = purgeUserData
            ? new[] { full }
            : new[] { "app", "engine", "licenses", "Setup" }.Select(d => Path.Combine(full, d)).ToArray();

        if (!purgeUserData)
        {
            foreach (string f in new[] { "Nothing.exe", "LICENSE", "README.md", "Laptop edition.txt" })
            {
                string p = Path.Combine(full, f);
                try { if (File.Exists(p)) File.Delete(p); } catch { }
            }
        }

        string script = Path.Combine(Path.GetTempPath(), $"nothing-uninstall-{Guid.NewGuid():N}.ps1");
        var sb = new StringBuilder();
        sb.AppendLine("Start-Sleep -Seconds 2");
        foreach (string d in dirs)
            sb.AppendLine($"if (Test-Path '{d.Replace("'", "''")}') {{ Remove-Item -Recurse -Force '{d.Replace("'", "''")}' -ErrorAction SilentlyContinue }}");
        sb.AppendLine($"Remove-Item -Force '{script.Replace("'", "''")}' -ErrorAction SilentlyContinue");
        File.WriteAllText(script, sb.ToString(), new UTF8Encoding(false));

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
    }

    private static void SwapDir(string src, string dst)
    {
        if (!Directory.Exists(src)) return;
        string bak = dst + ".setup-prev";
        try { if (Directory.Exists(bak)) Directory.Delete(bak, recursive: true); } catch { }
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        if (Directory.Exists(dst)) Directory.Move(dst, bak);
        try
        {
            CopyDirectoryRecursive(src, dst);
            try { if (Directory.Exists(bak)) Directory.Delete(bak, recursive: true); } catch { }
        }
        catch
        {
            if (Directory.Exists(bak) && !Directory.Exists(dst)) Directory.Move(bak, dst);
            throw;
        }
    }

    private static void CopyDirectoryRecursive(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string dir in Directory.GetDirectories(src))
            CopyDirectoryRecursive(dir, Path.Combine(dst, Path.GetFileName(dir)));
        foreach (string file in Directory.GetFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
    }

    private static void StopRunningNothingIn(string installDir)
    {
        foreach (string procName in new[] { "Nothing", "llama-server", "sd-server" })
        {
            foreach (Process p in Process.GetProcessesByName(procName))
            {
                try
                {
                    string? path = p.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(path) && path.StartsWith(installDir, StringComparison.OrdinalIgnoreCase))
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(4000);
                    }
                }
                catch { }
            }
        }
    }

    private static void CreateShortcut(string linkPath, string targetExe)
    {
        string safeLink = linkPath.Replace("'", "''");
        string safeTarget = targetExe.Replace("'", "''");
        string safeWork = (Path.GetDirectoryName(targetExe) ?? "").Replace("'", "''");
        string cmd = $"$s=(New-Object -ComObject WScript.Shell).CreateShortcut('{safeLink}');$s.TargetPath='{safeTarget}';$s.WorkingDirectory='{safeWork}';$s.IconLocation='{safeTarget},0';$s.Description='Nothing — Open-source desktop AI for Windows';$s.Save()";
        using var p = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoLogo -NoProfile -NonInteractive -Command \"{cmd}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        p?.WaitForExit(6000);
    }

    private static void RegisterUninstall(string installDir, string setupExe, string appExe, string version, string edition)
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallRegPath, writable: true);
        key.SetValue("DisplayName", "Nothing");
        key.SetValue("DisplayVersion", version);
        key.SetValue("Publisher", "Navdeesh-Official");
        key.SetValue("DisplayIcon", $"{appExe},0");
        key.SetValue("InstallLocation", installDir);
        key.SetValue("URLInfoAbout", "https://navdeesh-official.github.io/Nothing/");
        key.SetValue("UninstallString", $"\"{setupExe}\" --uninstall --dir \"{installDir}\"");
        key.SetValue("QuietUninstallString", $"\"{setupExe}\" --uninstall --silent --dir \"{installDir}\"");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", edition == "full" ? 390000 : 240000, RegistryValueKind.DWord);
    }

    private static void SetStartup(bool enabled, string appExe)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegPath, writable: true);
        if (key is null) return;
        if (enabled && !string.IsNullOrEmpty(appExe))
            key.SetValue("Nothing", $"\"{appExe}\" --background");
        else
            key.DeleteValue("Nothing", throwOnMissingValue: false);
    }
}
