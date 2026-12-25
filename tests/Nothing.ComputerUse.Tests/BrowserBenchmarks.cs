using System.Diagnostics;
using System.IO;
using Nothing.ComputerUse;

internal static class BrowserBenchmarks
{
    public static async Task RunAsync(Func<string, Func<Task>, Task> run)
    {
        string edge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Microsoft", "Edge", "Application", "msedge.exe");
        var directory = Directory.CreateTempSubdirectory("nothing-browser-");
        string page = Path.Combine(directory.FullName, "form.html");
        await File.WriteAllTextAsync(page, """
            <!doctype html><meta charset="utf-8"><title>Nothing benchmark</title>
            <input aria-label="City" id="city" autofocus>
            <input aria-label="Password" type="password" value="FixtureOnly42">
            <input aria-label="Integration" id="accountAccessToken" value="PrivateFixture84">
            <input aria-label="Notes" onfocus="this.name='api_key'">
            <button onclick="document.querySelector('output').textContent=city.value; this.remove()">Apply</button>
            <input aria-label="Region" onfocus="document.title='Password Manager'">
            <button aria-label="Pin message">Pin</button>
            <output></output><p style="height:2000px">Local article</p><footer>End</footer>
            """);
        var start = new ProcessStartInfo(edge) { UseShellExecute = false };
        foreach (string arg in new[] { "--headless=new", "--disable-background-networking", "--no-first-run",
            "--disable-sync", "--remote-debugging-port=0", "--user-data-dir=" + directory.FullName, new Uri(page).AbsoluteUri })
            start.ArgumentList.Add(arg);
        using var browser = Process.Start(start) ?? throw new InvalidOperationException("Edge failed to start");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            var refs = new ElementRefTable();
            await using var cdp = new CdpBridge(refs);
            string portFile = Path.Combine(directory.FullName, "DevToolsActivePort");
            int port = await ReadPortAsync(portFile, token);
            CdpTarget? target = null;
            while (target is null)
            {
                await Task.Delay(150, token);
                target = (await CdpBridge.ProbePortAsync(port, token)).FirstOrDefault(t =>
                    t.Port == port && t.Title == "Nothing benchmark" && t.Url == new Uri(page).AbsoluteUri);
            }
            static void Check(bool passed)
            {
                if (!passed) throw new InvalidOperationException("Browser assertion failed");
            }
            await run("Browser.Connect", async () => Check(await cdp.ConnectTargetAsync(target, token)));
            await run("Browser.Article", async () =>
                Check((await cdp.ExtractTextAsync(cancellation: token)).ExtractedData?.Contains("Local article") == true));
            var fields = await cdp.CaptureWebElementsAsync(0, cancellation: token);
            await run("Browser.Password", () =>
            {
                Check(fields.Any(f => f.IsPassword && f.IsRedacted) && fields.All(f => f.Value != "FixtureOnly42"));
                return Task.CompletedTask;
            });
            await run("Browser.SensitiveSnapshot", () =>
            {
                Check(fields.Count(f => f.Role == "textbox" && f.IsRedacted) >= 2 &&
                    fields.All(f => f.Name != "PrivateFixture84" && f.Value != "PrivateFixture84"));
                return Task.CompletedTask;
            });
            await run("Browser.SensitiveSummary", async () =>
            {
                var summary = (await cdp.ExtractFormFieldsAsync(token)).ExtractedData;
                Check(summary != null && summary.Contains("City") && summary.Contains(PrivacyRedactor.Mask) &&
                    !summary.Contains("PrivateFixture84") && !summary.Contains("FixtureOnly42"));
            });
            await run("Browser.SensitiveFill", async () =>
                Check(!(await cdp.FillByTextAsync("Integration", "wrong", cancellation: token)).Succeeded));
            await run("Browser.SensitiveFocus", async () =>
                Check(!(await cdp.FillRefAsync(fields.Single(f => f.Name == "Notes").RefId, "wrong", cancellation: token)).Succeeded));
            await run("Browser.MissingInput", async () =>
                Check(!(await cdp.FillByTextAsync("Absent", "wrong", cancellation: token)).Succeeded));
            await run("Browser.PasswordRefusal", async () =>
                Check(!(await cdp.FillByTextAsync("Password", "wrong", cancellation: token)).Succeeded));
            await run("Browser.NamedInput", async () =>
                Check((await cdp.FillByTextAsync("City", "Toronto", cancellation: token)).Succeeded));
            await run("Browser.Fill", async () => Check((await cdp.FillRefAsync(
                fields.Single(f => f.Name == "City").RefId, "Montréal", cancellation: token)).Succeeded));
            await run("Browser.Click", async () =>
            {
                Check((await cdp.ClickRefAsync(fields.Single(f => f.Name == "Apply" && f.Role == "button").RefId, token)).Succeeded);
                Check((await cdp.ExtractTextAsync(cancellation: token)).ExtractedData?.Contains("Montréal") == true);
            });
            await run("Browser.DetachedNode", async () =>
                Check(!(await cdp.ClickRefAsync(fields.Single(f => f.Name == "Apply" && f.Role == "button").RefId, token)).Succeeded));
            await run("Browser.PinButton", async () =>
                Check((await cdp.ClickRefAsync(fields.Single(f => f.Name == "Pin message").RefId, token)).Succeeded));
            await run("Browser.SensitiveTab", async () =>
            {
                Check(!(await cdp.FillByTextAsync("Region", "wrong", cancellation: token)).Succeeded);
                var masked = await cdp.CaptureWebElementsAsync(0, cancellation: token);
                Check(masked.Length > 0 && masked.All(f => f.IsRedacted && f.Name == PrivacyRedactor.Mask));
                Check((await cdp.ExtractFormFieldsAsync(token)).ExtractedData == PrivacyRedactor.Mask);
                Check((await cdp.ExtractTextAsync(cancellation: token)).ExtractedData == PrivacyRedactor.Mask);
                Check(!(await cdp.FillByTextAsync("City", "wrong", cancellation: token)).Succeeded);
            });
            await run("Browser.Scroll", async () => Check((await cdp.ScrollAsync("down", 4, token)).Succeeded));
            await run("Browser.Disconnect", async () =>
            {
                await cdp.DisconnectAsync();
                Check(refs.All().Length == 0);
            });
        }
        finally
        {
            if (!browser.HasExited) browser.Kill(entireProcessTree: true);
            await browser.WaitForExitAsync();
            // Edge subprocesses can briefly hold profile databases after the parent exits.
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Delete(directory.FullName, recursive: true);
                    break;
                }
                catch (Exception error) when (attempt < 10 && error is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(150);
                }
            }
        }
    }

    private static async Task<int> ReadPortAsync(string path, CancellationToken token)
    {
        while (true)
        {
            try
            {
                string[] lines = await File.ReadAllLinesAsync(path, token);
                if (lines.Length >= 2 && int.TryParse(lines[0], out int port) && port is > 0 and <= 65535)
                    return port;
            }
            catch (IOException)
            {
                // Edge may still be creating the file or holding it exclusively.
            }
            await Task.Delay(100, token);
        }
    }
}
