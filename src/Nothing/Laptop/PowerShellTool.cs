using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Nothing;

internal sealed record ShellResult(int? ExitCode, string Output, string Errors, bool TimedOut)
{
    public string ResultText
    {
        get
        {
            var lines = new List<string>();
            lines.Add(TimedOut ? "PowerShell reached its time limit." : $"PowerShell exit code {ExitCode}.");
            if (!string.IsNullOrWhiteSpace(Output)) lines.Add(Output.TrimEnd());
            if (!string.IsNullOrWhiteSpace(Errors)) lines.Add("PowerShell reported:\n" + Errors.TrimEnd());
            return string.Join("\n\n", lines);
        }
    }
}

internal static class PowerShellTool
{
    private const int OutputLimit = 8000;

    public static async Task<ShellResult> RunAsync(string command, string workspace, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workspace,
            RedirectStandardError = true, RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add("-NoLogo");
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add("[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)\n" +
                               "$ProgressPreference = 'SilentlyContinue'\n" + command);

        using var shell = new Process { StartInfo = start };
        try { shell.Start(); }
        catch (Win32Exception error) { throw new InferenceException("Couldn't launch Windows PowerShell.", diagnostic: error.Message); }
        using var lifetime = EngineProcess.SetLifetime(shell);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        Task<string> stdout = CaptureAsync(shell.StandardOutput, deadline.Token);
        Task<string> stderr = CaptureAsync(shell.StandardError, deadline.Token);
        bool timedOut = false;
        try
        {
            await shell.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { timedOut = true; }
        finally
        {
            if (deadline.IsCancellationRequested)
            {
                try { if (!shell.HasExited) shell.Kill(entireProcessTree: true); }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException) { }
            }
        }
        return new(timedOut ? null : shell.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false), timedOut);
    }

    private static async Task<string> CaptureAsync(StreamReader reader, CancellationToken cancellation)
    {
        var output = new StringBuilder();
        var buffer = new char[2048];
        bool clipped = false;
        try
        {
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false)) != 0)
            {
                int keep = Math.Min(count, OutputLimit - output.Length);
                output.Append(buffer, 0, keep);
                clipped |= keep < count;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        if (clipped) output.Append("\n[Output shortened]");
        return output.ToString();
    }
}
