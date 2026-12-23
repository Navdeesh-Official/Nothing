using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Nothing;

internal sealed class EngineProcess : IDisposable
{
    // Engine requests go straight to an authenticated loopback service and are never embedded in HTML.
    // Keep Unicode text and base64 images compact on that connection.
    internal static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly ConcurrentQueue<string> _log = new();
    private readonly SafeFileHandle? _job;
    private readonly Process _process;

    public string Token { get; }
    public Uri Address { get; }
    public string LastLog => string.Join(Environment.NewLine, _log.TakeLast(5));
    public bool HasExited => _process.HasExited;

    public EngineProcess(string executable, IReadOnlyList<string> args, string hostOption = "--host", string portOption = "--port")
        : this(Startup(executable, args), FindPort(), hostOption, portOption, null) { }

    public EngineProcess(ProcessStartInfo info, int port, string apiKeyEnvironment)
        : this(info, port, "--host", "--port", apiKeyEnvironment) { }

    private EngineProcess(ProcessStartInfo info, int port, string hostOption, string portOption, string? apiKeyEnvironment)
    {
        Address = new($"http://127.0.0.1:{port}/");
        info.ArgumentList.Add(hostOption);
        info.ArgumentList.Add("127.0.0.1");
        info.ArgumentList.Add(portOption);
        info.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        if (apiKeyEnvironment is null)
        {
            info.ArgumentList.Add("--api-key");
            info.ArgumentList.Add(Token);
        }
        else info.Environment[apiKeyEnvironment] = Token;

        _process = new Process { StartInfo = info };
        _process.OutputDataReceived += Receive;
        _process.ErrorDataReceived += Receive;
        try
        {
            _process.Start();
            _job = SetLifetime(_process);
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static ProcessStartInfo Startup(string executable, IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        foreach (string key in info.Environment.Keys.Where(name => name.StartsWith("LLAMA_ARG_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment.Remove("LLAMA_API_KEY");
        return info;
    }

    private static int FindPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    private void Receive(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Data)) return;
        _log.Enqueue(e.Data.Replace(Token, "[local key]", StringComparison.Ordinal));
        while (_log.Count > 20) _log.TryDequeue(out _);
    }

    public void Dispose()
    {
        _job?.Dispose();
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            _process.WaitForExit(1500);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        _process.Dispose();
    }

    internal static SafeFileHandle? SetLifetime(Process process)
    {
        SafeFileHandle job = CreateJobObject(IntPtr.Zero, null);
        var limits = new JobLimits { Basic = new JobBasicLimits { Flags = 0x2000 } };
        if (!job.IsInvalid && SetInformationJobObject(job, 9, in limits, (uint)Marshal.SizeOf<JobLimits>()) &&
            AssignProcessToJobObject(job, process.SafeHandle))
            return job;
        job.Dispose();
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicLimits
    {
        public long ProcessTime;
        public long JobTime;
        public uint Flags;
        public nuint MinWorkingSet;
        public nuint MaxWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint Priority;
        public uint Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public JobBasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, in JobLimits information, uint length);
    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
