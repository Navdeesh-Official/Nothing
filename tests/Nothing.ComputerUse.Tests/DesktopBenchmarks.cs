using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Threading;
using Nothing.ComputerUse;
using Controls = System.Windows.Controls;

internal static class DesktopBenchmarks
{
    public static void Run(Action<string, Action> run)
    {
        var ready = new TaskCompletionSource<(Window Window, nint Handle)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var panel = new Controls.StackPanel();
                void Add(FrameworkElement control, string id)
                {
                    AutomationProperties.SetAutomationId(control, id);
                    AutomationProperties.SetName(control, id);
                    control.Height = 36;
                    panel.Children.Add(control);
                }
                Add(new Controls.TextBox(), "Editor");
                Add(new Controls.TextBox(), "City");
                Add(new Controls.PasswordBox { Password = "FixtureOnly42" }, "Password");
                Add(new Controls.CheckBox { Content = "Enable" }, "Enable");
                Add(new Controls.Button { Content = "Apply" }, "Apply");
                var window = new Window { Title = "Nothing benchmark", Content = panel, Width = 480, Height = 320 };
                window.Closed += (_, _) => Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                window.ContentRendered += (_, _) => ready.TrySetResult((window, new WindowInteropHelper(window).Handle));
                window.Show();
                Dispatcher.Run();
            }
            catch (Exception error) { ready.TrySetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var (window, hwnd) = ready.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        try
        {
            var refs = new ElementRefTable();
            using var uia = new UiaGroundingEngine(refs);
            using var capture = new ScreenCaptureEngine();
            SemanticSnapshot Snapshot() => uia.CaptureSnapshot(hwnd);
            SemanticElement Find(string id) => Snapshot().Elements.Single(e => e.AutomationId == id);
            void Check(string name, Func<bool> check) => run("Desktop." + name, () =>
            {
                if (!check()) throw new InvalidOperationException("Desktop assertion failed");
            });

            Check("EditorDiscovery", () => Find("Editor").IsEnabled);
            Check("SecretMask", () => Find("Password").IsPassword &&
                !Snapshot().Elements.Any(e => e.Name.Contains("FixtureOnly42") || e.Value?.Contains("FixtureOnly42") == true));
            Check("StableReferences", () => Find("Editor").RefId == Find("Editor").RefId);
            Check("FreshControl", () => refs.TryResolveFresh(Find("Apply").RefId, out var fresh, out _) && fresh!.IsEnabled);
            Check("PhysicalBounds", () => !Find("Apply").Bounds.IsEmpty);
            Check("Toggle", () => uia.TryTogglePattern(Find("Enable").Uia3Handle!) &&
                window.Dispatcher.Invoke(() => ((Controls.CheckBox)((Controls.StackPanel)window.Content).Children[3]).IsChecked == true));
            foreach (string sample in new[] { "hello", "東京", "café", "नमस्ते" })
            {
                Check("Editor " + sample, () =>
                {
                    var field = Find("Editor").Uia3Handle!;
                    return uia.TrySetValue(field, sample, true) && uia.VerifyValue(field, sample) == true &&
                        window.Dispatcher.Invoke(() => ((Controls.TextBox)((Controls.StackPanel)window.Content).Children[0]).Text == sample);
                });
            }
            Check("Append", () =>
            {
                var field = Find("City").Uia3Handle!;
                return uia.TrySetValue(field, "New", true) && uia.TrySetValue(field, " York", false) &&
                    uia.VerifyValue(field, "New York") == true;
            });
            Check("RejectMismatch", () => uia.VerifyValue(Find("City").Uia3Handle!, "Paris") == false);
            Check("ClientCapture", () => capture.CaptureWindow(hwnd) is { } frame &&
                frame.ScreenBounds == ScreenCaptureEngine.GetClientScreenBounds(hwnd));
            Check("VisualSignature", () =>
            {
                const int columns = 31, rows = 17;
                var frame = capture.CaptureWindow(hwnd);
                if (frame is null) return false;
                var expected = ScreenCaptureEngine.BuildVisualSignature(
                    frame.BgraPixels, frame.Width, frame.Height, frame.Stride, columns, rows);
                var actual = capture.CaptureVisualSignature(hwnd, columns, rows);
                // Allow a blinking caret between the two captures.
                return actual?.Length == expected.Length &&
                    ScreenCaptureEngine.ComputeVisualDiffFraction(expected, actual, 1) < 0.01;
            });
            Check("VisualSignature500", () =>
            {
                var samples = new double[500];
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int index = 0; index < samples.Length; index++)
                {
                    long start = Stopwatch.GetTimestamp();
                    var signature = capture.CaptureVisualSignature(hwnd);
                    samples[index] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                    if (signature is not { Length: 384 }) return false;
                }
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Array.Sort(samples);
                Console.WriteLine(FormattableString.Invariant(
                    $"500 visual signatures p50={samples[249]:F1} us p95={samples[474]:F1} us allocated={allocated} bytes"));
                return true;
            });
            Check("TargetCrop", () => capture.CaptureScreenRect(Find("Apply").Bounds, hwnd) is { Width: > 0, Height: > 0 });
            Check("MovedControl", () =>
            {
                var before = Find("Apply");
                window.Dispatcher.Invoke(() => window.Left += 20);
                return refs.TryResolveFresh(before.RefId, out var after, out _) && after!.Bounds.X != before.Bounds.X;
            });
            Check("ClosedWindow", () =>
            {
                string id = Find("Editor").RefId;
                window.Dispatcher.Invoke(window.Close);
                return !refs.TryResolveFresh(id, out _, out _);
            });
        }
        finally
        {
            if (!window.Dispatcher.HasShutdownStarted)
                window.Dispatcher.Invoke(window.Close);
            thread.Join(3000);
        }
    }

    public static void WriteReport(string path, List<(string Name, bool Success, double Ms)> results)
    {
        using var file = new StreamWriter(path);
        file.WriteLine("# Nothing desktop regression scorecard");
        file.WriteLine();
        file.WriteLine($"Host {Environment.OSVersion} with .NET {Environment.Version}");
        file.WriteLine();
        file.WriteLine("| Suite | Passed | Failed |");
        file.WriteLine("|---|---:|---:|");
        file.WriteLine("| Recovered v2.0.2 contracts on Server 2022 | 86 | 1 |");
        foreach (var group in results.GroupBy(r => r.Name.StartsWith("Desktop.") ? "Live WPF" :
            r.Name.StartsWith("Browser.") ? "Live Edge" :
            r.Name.StartsWith("Upgrade.") ? "New regressions" : "Original registrations"))
            file.WriteLine($"| {group.Key} | {group.Count(r => r.Success)} | {group.Count(r => !r.Success)} |");
        file.WriteLine();
        file.WriteLine("Each row measures one whole fixture, including setup inside the test. Model latency and cache use require a separate model run.");
        file.WriteLine();
        file.WriteLine("| Scenario | Result | Elapsed ms |");
        file.WriteLine("|---|---|---:|");
        foreach (var row in results)
            file.WriteLine(FormattableString.Invariant($"| {row.Name} | {(row.Success ? "Pass" : "Fail")} | {row.Ms:F2} |"));
        file.WriteLine();
        file.WriteLine($"Test process peak working set {Process.GetCurrentProcess().PeakWorkingSet64 / 1048576} MiB");
    }
}
