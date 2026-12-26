using System.Diagnostics;
using System.Windows.Threading;

namespace Nothing;

internal sealed class ModelDownload(string key, string title)
{
    public string Key => key;
    public string Title => title;
    public CancellationTokenSource Stop { get; } = new();
    public long Received { get; set; }
    public long Total { get; set; }
    public double BytesPerSecond { get; set; }
    public double Fraction => Total > 0 ? Math.Clamp((double)Received / Total, 0, 1) : 0;
    public string Status => Total <= 0 ? "Starting…"
        : Received >= Total ? "Checking and installing…"
        : $"{Received / 1e9:0.00} of {Total / 1e9:0.00} GB" + (BytesPerSecond > 0
            ? $" · {BytesPerSecond / 1e6:0.0} MB/s · {TimeLeft((Total - Received) / BytesPerSecond)} left" : "");

    private static string TimeLeft(double seconds) => seconds < 60 ? "under a minute" : seconds < 3600 ? $"{seconds / 60:0} min" : $"{seconds / 3600:0.0} h";
}

/// <summary>Runs model downloads in the background so they continue after the library window closes.</summary>
internal sealed class ModelDownloads(Dispatcher dispatcher)
{
    private readonly Dictionary<string, ModelDownload> _active = [];

    public event Action? Progressed;
    public event Action? Finished;
    public string? LastError { get; private set; }
    public bool Any => _active.Count > 0;
    public ModelDownload? Find(string key) => _active.GetValueOrDefault(key);

    public async void Start(string key, string title, Func<Action<TransferProgress>, CancellationToken, Task> work, Action completed)
    {
        if (_active.ContainsKey(key)) return;
        LastError = null;
        var job = _active[key] = new(key, title);
        var clock = Stopwatch.StartNew();
        long shown = 0, first = -1;
        void Report(TransferProgress progress)
        {
            first = first < 0 ? progress.Received : first;
            if (clock.ElapsedMilliseconds - Interlocked.Read(ref shown) < 200 && progress.Received < progress.Total) return;
            Interlocked.Exchange(ref shown, clock.ElapsedMilliseconds);
            double speed = (progress.Received - first) / Math.Max(1, clock.Elapsed.TotalSeconds);
            dispatcher.BeginInvoke(() =>
            {
                (job.Received, job.Total, job.BytesPerSecond) = (progress.Received, progress.Total, speed);
                Progressed?.Invoke();
            });
        }
        Progressed?.Invoke();
        try
        {
            await Task.Run(() => work(Report, job.Stop.Token));
            _active.Remove(key);
            completed();
        }
        catch (OperationCanceledException) when (job.Stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.WriteLine(error);
            LastError = $"{title}: {error.Message}";
        }
        finally
        {
            _active.Remove(key);
            job.Stop.Dispose();
            Finished?.Invoke();
        }
    }

    public void StopAll()
    {
        foreach (ModelDownload job in _active.Values) job.Stop.Cancel();
    }
}
