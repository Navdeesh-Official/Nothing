using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Nothing;

public partial class App : Application
{
    private Mutex? _instance;
    private bool _ownsInstance;
    private EventWaitHandle? _openSignal;
    private RegisteredWaitHandle? _wait;
    private MainWindow? _window;
    private AppPaths? _paths;
    private int _crashHandled;
#if NOTHING_LAPTOP
    private LaptopTray? _tray;
#endif

    protected override void OnStartup(StartupEventArgs e)
    {
        WireCrashHandlers();
#if NOTHING_LAPTOP
        if (e.Args is [PdfImportProcess.Argument])
        {
            PdfImportProcess.RunWorker();
            Shutdown();
            return;
        }
        if (e.Args.Any(a => string.Equals(a, "--doctor", StringComparison.OrdinalIgnoreCase)))
        {
            AttachDoctorConsole();
            AppPaths doctorPaths = AppPaths.Discover();
            var report = Nothing.ComputerUse.NothingDoctor.RunAll(
                appBaseDir: doctorPaths.Root,
                dataDir: doctorPaths.Data,
                blackoutEnabled: true);
            Console.WriteLine(report.FormatPlainText());
            Shutdown(report.FailCount == 0 ? 0 : 1);
            return;
        }
#endif
        base.OnStartup(e);
        AppPaths paths = AppPaths.Discover();
        _paths = paths;
#if NOTHING_LAPTOP
        // Recover immediately if a previous session crashed or was force-killed while the Codex cursor was active.
        Nothing.ComputerUse.SystemCursorManager.ConfigureAndRecover(paths.Data);
#endif
        string location = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(paths.Root.TrimEnd('\\').ToUpperInvariant())))[..24];
        string key = @"Local\Nothing-" + location;
        _instance = new Mutex(true, key, out _ownsInstance);
        _openSignal = new EventWaitHandle(false, EventResetMode.AutoReset, key + "-show");
        if (!_ownsInstance)
        {
            _openSignal.Set();
            Shutdown();
            return;
        }
        _window = new MainWindow(paths);
        MainWindow = _window;
        _wait = ThreadPool.RegisterWaitForSingleObject(_openSignal,
            (_, _) => Dispatcher.BeginInvoke(() => _window.Reveal()), null, Timeout.Infinite, false);
        _window.Start(e.Args.Contains("--background", StringComparer.OrdinalIgnoreCase));
#if NOTHING_LAPTOP
        _tray = new(_window);
#endif
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
#if NOTHING_LAPTOP
        Nothing.ComputerUse.SystemCursorManager.EmergencyRestore();
#endif
        _window?.PrepareForSessionEnd();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        UnwireCrashHandlers();
#if NOTHING_LAPTOP
        Nothing.ComputerUse.SystemCursorManager.EmergencyRestore();
        Nothing.ComputerUse.InputInterruptHooks.EmergencyUnhookAll();
        _tray?.Dispose();
#endif
        _wait?.Unregister(null);
        _openSignal?.Dispose();
        if (_ownsInstance) _instance?.ReleaseMutex();
        _instance?.Dispose();
        base.OnExit(e);
    }

    private void WireCrashHandlers()
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void UnwireCrashHandlers()
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        HandleFatalCrash("DispatcherUnhandledException", e.Exception, isTerminating: true);
        e.Handled = true;
        try { Shutdown(1); } catch { Environment.Exit(1); }
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "Unknown fatal error");
        HandleFatalCrash("AppDomain.UnhandledException", ex, isTerminating: e.IsTerminating);
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        WriteCrashRecord("TaskScheduler.UnobservedTaskException", e.Exception, isTerminating: false);
        e.SetObserved();
    }

    private void HandleFatalCrash(string source, Exception ex, bool isTerminating)
    {
        if (Interlocked.Exchange(ref _crashHandled, 1) == 0)
        {
#if NOTHING_LAPTOP
            try { Nothing.ComputerUse.SystemCursorManager.EmergencyRestore(); } catch { }
            try { Nothing.ComputerUse.InputInterruptHooks.EmergencyUnhookAll(); } catch { }
            try { Nothing.ComputerUse.ActionActuator.ReleaseAllModifiers(); } catch { }
#endif
            try { _window?.EmergencyShutdown(); } catch { }
        }
        WriteCrashRecord(source, ex, isTerminating);
    }

    private void WriteCrashRecord(string source, Exception ex, bool isTerminating)
    {
        try
        {
            string dataDir = _paths?.Data ?? Path.Combine(AppContext.BaseDirectory, "Data");
            string logsDir = Path.Combine(dataDir, "logs");
            Directory.CreateDirectory(logsDir);
            string logPath = Path.Combine(logsDir, "crash.log");
            string raw = $"{DateTimeOffset.Now:O} [{source}] terminating={isTerminating} {ex.GetType().FullName}: {ex.Message} | {ex.StackTrace}";
#if NOTHING_LAPTOP
            string line = Nothing.ComputerUse.PrivacyRedactor.RedactForLog(raw);
#else
            string line = raw.ReplaceLineEndings(" ");
#endif
            File.AppendAllText(logPath, line + Environment.NewLine, Encoding.UTF8);
        }
        catch { }
    }

#if NOTHING_LAPTOP
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);
    private static void AttachDoctorConsole()
    {
        try { _ = AttachConsole(-1 /* ATTACH_PARENT_PROCESS */); } catch { }
    }
#endif
}
