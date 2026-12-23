using System.Diagnostics;

namespace Nothing.ComputerUse;

/// <summary>
/// Lightweight, RAM-only, diff-gated rolling DXGI frame buffer (2–4 FPS while active,
/// 0 FPS / 0% CPU when idle or screen static). Strictly zero disk writes and wiped immediately
/// on Stop() so private desktop frames never persist.
/// </summary>
internal sealed class LiveScreenStream : IDisposable
{
    private const int RingCapacity = 6;
    private readonly ScreenCaptureEngine _capture;
    private readonly object _lock = new();
    private readonly Queue<(DateTimeOffset TimestampUtc, ulong Hash, byte[] LumaSig, ScreenRect Bounds)> _ring = new(RingCapacity + 1);
    private CancellationTokenSource? _cts;
    private volatile nint _targetHwnd;
    private volatile bool _running;
    private ulong _lastHash;
    private byte[]? _lastLuma;
    private DateTimeOffset _lastChangeUtc;

    public bool IsRunning => _running;
    public ulong LastHash { get { lock (_lock) return _lastHash; } }
    public byte[]? LastLumaSignature { get { lock (_lock) return _lastLuma; } }
    public DateTimeOffset LastChangeUtc { get { lock (_lock) return _lastChangeUtc; } }
    public int FrameCount { get { lock (_lock) return _ring.Count; } }

    public LiveScreenStream(ScreenCaptureEngine capture)
    {
        _capture = capture;
    }

    public void Start(nint hwnd = 0, int fps = 3)
    {
        _targetHwnd = hwnd;
        if (_running) return;
        _running = true;
        int intervalMs = Math.Clamp(1000 / Math.Max(1, fps), 250, 1000);
        var ownCts = new CancellationTokenSource();
        _cts = ownCts;
        CancellationToken ct = ownCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // Always follow the user's live foreground window instead of sticking on the window open at call start!
                    nint fg = UiaGroundingEngine.ForegroundWindowHandle();
                    if (fg != 0 && ElementRefTable.IsWindowAlive(fg))
                    {
                        string fgProc = UiaGroundingEngine.GetProcessName(fg);
                        if (!string.IsNullOrEmpty(fgProc) && !fgProc.Equals("Nothing", StringComparison.OrdinalIgnoreCase))
                            _targetHwnd = fg;
                    }
                    nint h = _targetHwnd;
                    if (h != 0 && ElementRefTable.IsWindowAlive(h))
                    {
                        byte[]? sig = _capture.CaptureVisualSignature(h);
                        if (sig is { Length: > 0 })
                        {
                            ulong hash = HashSignature(sig);
                            double diff;
                            lock (_lock)
                            {
                                diff = _lastLuma is not null
                                    ? ScreenCaptureEngine.ComputeVisualDiffFraction(_lastLuma, sig)
                                    : 1.0;
                                if (diff >= 0.008 || _ring.Count == 0)
                                {
                                    _lastHash = hash;
                                    _lastLuma = sig;
                                    _lastChangeUtc = DateTimeOffset.UtcNow;
                                    _ring.Enqueue((_lastChangeUtc, hash, sig, ScreenCaptureEngine.GetClientScreenBounds(h)));
                                    while (_ring.Count > RingCapacity) _ring.Dequeue();
                                }
                            }
                        }
                    }
                    await Task.Delay(intervalMs, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                _running = false;
            }
        }, ct);
    }

    public void UpdateTarget(nint hwnd) => _targetHwnd = hwnd;

    public double DiffSinceLast(byte[]? baseline)
    {
        if (baseline is null) return 1.0;
        lock (_lock)
            return _lastLuma is null ? 0.0 : ScreenCaptureEngine.ComputeVisualDiffFraction(baseline, _lastLuma);
    }

    public void Stop()
    {
        _running = false;
        var prev = _cts;
        _cts = null;
        try { prev?.Cancel(); } catch { }
        try { prev?.Dispose(); } catch { }
        lock (_lock)
        {
            _ring.Clear();
            _lastLuma = null;
            _lastHash = 0;
        }
    }

    private static ulong HashSignature(byte[] sig)
    {
        // Fast FNV-1a 64-bit over quantized 24x16 luma grid
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < sig.Length; i++)
        {
            h ^= (byte)(sig[i] >> 3);
            h *= 1099511628211UL;
        }
        return h;
    }

    public void Dispose() => Stop();
}
