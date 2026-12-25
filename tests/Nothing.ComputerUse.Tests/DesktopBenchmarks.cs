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
    public static void Run(Action<string, Action> run, bool endurance)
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
                Add(new Controls.TextBox { Text = "PrivateFixture84" }, "txtApiKeyInput");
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
            Check("SensitiveEdit", () =>
            {
                var snapshot = Snapshot();
                var field = snapshot.Elements.Single(e => e.AutomationId == "txtApiKeyInput");
                return field.IsRedacted && field.Value == PrivacyRedactor.Mask &&
                    !snapshot.FormattedSkeleton.Contains("PrivateFixture84");
            });
            Check("SensitiveSummary", () =>
            {
                var summary = uia.ExtractFormFieldsSummary(hwnd);
                return summary.Contains(PrivacyRedactor.Mask) && !summary.Contains("PrivateFixture84");
            });
            Check("SensitiveRetarget", () =>
            {
                var editor = window.Dispatcher.Invoke(() => (Controls.TextBox)((Controls.StackPanel)window.Content).Children[0]);
                try
                {
                    window.Dispatcher.Invoke(() => editor.Text = "RetargetFixture");
                    var before = Find("Editor");
                    window.Dispatcher.Invoke(() => AutomationProperties.SetName(editor, "Access token"));
                    return before.Value == "RetargetFixture" &&
                        refs.TryResolveFresh(before.RefId, out var fresh, out _) &&
                        fresh!.IsRedacted && fresh.Value == PrivacyRedactor.Mask &&
                        uia.ReadActiveDocumentText(hwnd) is null;
                }
                finally
                {
                    window.Dispatcher.Invoke(() =>
                    {
                        editor.Clear();
                        AutomationProperties.SetName(editor, "Editor");
                    });
                }
            });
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
            Check("OwnedDialogPrivacy", () =>
            {
                var dialog = window.Dispatcher.Invoke(() =>
                {
                    var input = new Controls.TextBox { Text = "DialogFixture42" };
                    AutomationProperties.SetAutomationId(input, "DialogEditor");
                    var child = new Window
                    {
                        Owner = window, Width = 300, Height = 120, Content = input, Title = "Details",
                        WindowStartupLocation = WindowStartupLocation.CenterOwner
                    };
                    child.Show();
                    return child;
                });
                try
                {
                    if (Find("DialogEditor").Value != "DialogFixture42") throw new InvalidOperationException("Initial dialog value missing");
                    window.Dispatcher.Invoke(() => dialog.Title = "Password Manager");
                    var snapshot = Snapshot();
                    var fields = snapshot.Elements.Where(e => e.AutomationId == "DialogEditor").ToArray();
                    return fields.Length > 0 && fields.All(e => e.IsRedacted && e.Value == PrivacyRedactor.Mask) &&
                        !snapshot.FormattedSkeleton.Contains("DialogFixture42") &&
                        uia.ExtractFormFieldsSummary(hwnd) == PrivacyRedactor.Mask &&
                        uia.ReadActiveDocumentText(hwnd) is null &&
                        snapshot.Elements.Any(e => e.AutomationId == "Editor" && !e.IsRedacted);
                }
                finally { window.Dispatcher.Invoke(dialog.Close); }
            });
            if (endurance)
                run("Desktop.ChangingValues500", () => CheckChangingValues(window, Snapshot));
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

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetGuiResources(nint process, int flag);

    private static void CheckChangingValues(Window window, Func<SemanticSnapshot> capture)
    {
        var editor = window.Dispatcher.Invoke(() => (Controls.TextBox)((Controls.StackPanel)window.Content).Children[0]);
        using var process = Process.GetCurrentProcess();
        var samples = new double[500];
        string? reference = null;
        for (int i = -30; i < samples.Length; i++)
        {
            string expected = $"Fixture {i}";
            window.Dispatcher.Invoke(() => editor.Text = expected);
            var snapshot = capture();
            var field = snapshot.Elements.Single(e => e.AutomationId == "Editor");
            reference ??= field.RefId;
            if (field.Value != expected || field.RefId != reference)
                throw new InvalidOperationException($"Stale value or unstable reference at step {i}");
            if (i < 0) continue;
            samples[i] = snapshot.SnapshotMs;
            if (i % 100 == 0 || i == samples.Length - 1)
            {
                process.Refresh();
                Console.WriteLine($"UIA step={i} handles={process.HandleCount} GDI={GetGuiResources(process.Handle, 0)} workingMiB={process.WorkingSet64 / 1048576} privateMiB={process.PrivateMemorySize64 / 1048576}");
            }
        }
        Array.Sort(samples);
        Console.WriteLine(FormattableString.Invariant($"UIA snapshot p50={samples[249]:F2} ms p95={samples[474]:F2} ms"));
    }

    public static void CheckOcrCache()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var label = new Controls.TextBlock
            {
                FontSize = 36, Margin = new Thickness(40, 50, 0, 0), Text = "WINDOWS",
                Foreground = System.Windows.Media.Brushes.Black
            };
            var window = new Window
            {
                Title = "OCR benchmark", Content = label, Width = 780, Height = 530,
                WindowStartupLocation = WindowStartupLocation.CenterScreen, WindowStyle = WindowStyle.None,
                Background = System.Windows.Media.Brushes.White, Topmost = true
            };
            window.Loaded += async (_, _) =>
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    using var ocr = new OcrFallback(new ElementRefTable());
                    if (!ocr.IsAvailable) throw new InvalidOperationException("Install the Windows OCR language pack.");
                    var hwnd = new WindowInteropHelper(window).Handle;
                    Task<SemanticElement[]> Read() => ocr.ExtractTextElementsAsync(hwnd, cancellation: timeout.Token);
                    foreach (string expected in new[] { "WINDOWS", "CAPSULE" })
                    {
                        label.Text = expected;
                        SemanticElement? match;
                        do
                        {
                            await window.Dispatcher.InvokeAsync(label.UpdateLayout, DispatcherPriority.ContextIdle);
                            match = (await Read()).FirstOrDefault(e => e.Name.Equals(expected, StringComparison.OrdinalIgnoreCase));
                        } while (match is null);
                        if (!(await Read()).Any(e => e.RefId == match.RefId && e.Name == match.Name))
                            throw new InvalidOperationException("Unchanged OCR text lost its reference.");
                    }
                    window.Title = "Password Manager";
                    var masked = await Read();
                    if (masked.Length == 0 || masked.Any(e => !e.IsRedacted || e.Name != PrivacyRedactor.Mask))
                        throw new InvalidOperationException("A sensitive title must invalidate cached text.");
                    completion.TrySetResult();
                }
                catch (Exception error) { completion.TrySetException(error); }
                finally
                {
                    window.Close();
                    Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                }
            };
            window.Show();
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(12000)) throw new TimeoutException("OCR fixture timed out.");
        completion.Task.GetAwaiter().GetResult();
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
        foreach (var group in results.GroupBy(r => r.Name.StartsWith("Desktop.") ? "Live WPF" :
            r.Name.StartsWith("Browser.") ? "Live Edge" :
            r.Name.StartsWith("Upgrade.") ? "New regressions" : "Original registrations"))
            file.WriteLine($"| {group.Key} | {group.Count(r => r.Success)} | {group.Count(r => !r.Success)} |");
        int passed = results.Count(r => r.Success);
        file.WriteLine($"| **Current total** | **{passed}** | **{results.Count - passed}** |");
        file.WriteLine();
        file.WriteLine("Historical baseline for the recovered v2.0.2 contracts on Server 2022 was 86 passed and 1 failed.");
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
