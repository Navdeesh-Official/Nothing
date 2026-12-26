using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Windows.Media.SpeechRecognition;

namespace Nothing.ComputerUse;

internal enum SttBackend { NativeWhisperServer, ParakeetOnnx, FasterWhisperCpu, CachedPythonWhisper, WinRtSpeech }

internal sealed class LocalVoiceEngine : IDisposable
{
    private static readonly System.Net.Http.HttpClient SttHttp = new(new System.Net.Http.SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(2),
    }) { Timeout = TimeSpan.FromSeconds(25) };

    private const int SampleRate = 16000;
    private const int Channels = 1;
    private const int BitsPerSample = 16;
    private const int BufferBytes = 3200; // 100 ms chunks at 16 kHz mono 16-bit
    private const int BufferCount = 4;

    private readonly object _lock = new();
    private readonly List<byte> _pcm = new(SampleRate * 2 * 15);
    private nint _waveIn;
    private GCHandle[] _dataHandles = [];
    private GCHandle[] _hdrHandles = [];
    private byte[][] _buffers = [];
    private WAVEHDR[] _headers = [];
    private WaveInProc? _callback;
    private volatile bool _recording;
    private volatile bool _disposed;
    private volatile bool _sawSpeech;
    private long _lastSpeechTick;
    private TaskCompletionSource<byte[]>? _captureTcs;
    private CancellationTokenRegistration _cancelReg;

    private Process? _whisperWorker;
    private SafeFileHandle? _whisperJob;
    private readonly SemaphoreSlim _workerLock = new(1);
    private string? _activeWhisperModel;
    private bool _whisperUnavailable;
    private string? _lastWhisperError;
    private bool _pythonProbed;
    private string? _cachedPythonExe;
    private string? _cachedWhisperModel;
    private bool _parakeetProbed;
    private string? _parakeetPythonExe;
    private bool _parakeetUnavailable;
    private Process? _parakeetWorker;
    private SafeFileHandle? _parakeetJob;
    private string? _activeParakeetDir;
    private bool _fasterWhisperProbed;
    private string? _fasterWhisperPythonExe;
    private string? _fasterWhisperModel;
    private bool _fasterWhisperUnavailable;
    private Process? _fasterWorker;
    private SafeFileHandle? _fasterJob;
    private string? _activeFasterModel;
    private Process? _nativeSttProcess;
    private SafeFileHandle? _nativeSttJob;
    private int _nativeSttPort;
    private string? _nativeSttModelPath;
    private CancellationTokenSource? _ttsCts;
    private nint _playingSoundPtr;
    private GCHandle _playingSoundHandle;
    private bool _soundPlaying;

    public bool IsRecording => _recording;
    public string? PreferredDeviceName { get; set; }
    public event Action<double>? AudioLevelChanged;

    public static (SttBackend Backend, string? ExePath, string? ModelPath) DetectPreferredBackend(string? preferredModel = null, string? appBaseDir = null)
    {
        string baseDir = appBaseDir ?? AppPaths.Discover().Root;
        string[] nativeCandidates =
        [
            Path.Combine(baseDir, "engine", "stt", "whisper-server.exe"),
            Path.Combine(baseDir, "engine", "win-x64", "cpu", "whisper-server.exe"),
            Path.Combine(baseDir, "tools", "whisper-server.exe"),
            Path.Combine(baseDir, "whisper-server.exe"),
        ];
        string? nativeExe = nativeCandidates.FirstOrDefault(File.Exists);
        if (nativeExe is not null)
        {
            string? ggml = FindGgmlWhisperModel(baseDir, preferredModel);
            if (ggml is not null)
                return (SttBackend.NativeWhisperServer, nativeExe, ggml);
        }

        if (ShouldPreferParakeet(preferredModel) && FindCachedParakeetModelDir(baseDir) is { } parakeetDir)
            return (SttBackend.ParakeetOnnx, null, parakeetDir);

        if (HasCachedFasterWhisperModel(preferredModel) is { } fwModel)
            return (SttBackend.FasterWhisperCpu, null, fwModel);

        if (FindCachedParakeetModelDir(baseDir) is { } fallbackParakeetDir)
            return (SttBackend.ParakeetOnnx, null, fallbackParakeetDir);

        if (HasCachedWhisperModelFile(out string? cachedModel))
            return (SttBackend.CachedPythonWhisper, null, cachedModel);

        return (SttBackend.WinRtSpeech, null, null);
    }

    internal static bool ShouldPreferParakeet(string? preferredModel)
    {
        if (string.IsNullOrWhiteSpace(preferredModel)) return true;
        return preferredModel.Trim().ToLowerInvariant() is
            "auto" or "parakeet" or "parakeet-tdt-0.6b-v2" or "tiny.en" or "base.en";
    }

    internal static string? FindCachedParakeetModelDir(string? appBaseDir = null)
    {
        static bool HasAllFiles(string dir) =>
            File.Exists(Path.Combine(dir, "encoder.int8.onnx")) &&
            File.Exists(Path.Combine(dir, "decoder.int8.onnx")) &&
            File.Exists(Path.Combine(dir, "joiner.int8.onnx")) &&
            File.Exists(Path.Combine(dir, "tokens.txt"));

        string baseDir = appBaseDir ?? AppPaths.Discover().Root;
        string[] localDirs =
        [
            Path.Combine(baseDir, "Models", "stt", "parakeet-tdt-0.6b-v2-int8"),
            Path.Combine(baseDir, "engine", "stt", "parakeet-tdt-0.6b-v2-int8"),
        ];
        foreach (string dir in localDirs)
        {
            if (Directory.Exists(dir) && HasAllFiles(dir))
                return dir;
        }

        string snapshotsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cache", "huggingface", "hub",
            "models--csukuangfj--sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8",
            "snapshots");
        if (!Directory.Exists(snapshotsDir)) return null;
        try
        {
            return Directory.GetDirectories(snapshotsDir)
                .OrderByDescending(Directory.GetLastWriteTimeUtc)
                .FirstOrDefault(HasAllFiles);
        }
        catch { return null; }
    }

    internal static string? HasCachedFasterWhisperModel(string? preferredModel = null)
    {
        string hubDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "huggingface", "hub");
        if (!Directory.Exists(hubDir)) return null;
        string[] order = preferredModel?.Trim().ToLowerInvariant() switch
        {
            "small" or "base" => ["small", "small.en", "tiny"],
            "small.en" => ["small.en", "small", "tiny"],
            "tiny" => ["tiny", "small.en", "small"],
            _ => ["small.en", "small", "tiny"],
        };
        foreach (string name in order)
        {
            string dir = Path.Combine(hubDir, $"models--Systran--faster-whisper-{name}");
            if (Directory.Exists(dir) && Directory.Exists(Path.Combine(dir, "snapshots")))
                return name;
        }
        return null;
    }

    private static string? FindGgmlWhisperModel(string baseDir, string? preferredModel)
    {
        string[] dirs =
        [
            Path.Combine(baseDir, "Models", "stt"),
            Path.Combine(baseDir, "engine", "stt"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "whisper"),
        ];
        string[] names = !string.IsNullOrWhiteSpace(preferredModel)
            ? [$"ggml-{preferredModel.Trim()}.bin", "ggml-base.en.bin", "ggml-tiny.en.bin", "ggml-base.bin", "ggml-small.bin"]
            : ["ggml-base.en.bin", "ggml-tiny.en.bin", "ggml-base.bin", "ggml-small.bin"];
        foreach (string name in names)
        {
            string stem = Path.GetFileNameWithoutExtension(name);
            foreach (string dir in dirs)
            {
                if (!Directory.Exists(dir)) continue;
                string full = Path.Combine(dir, name);
                if (File.Exists(full)) return full;
                if (Directory.EnumerateFiles(dir, stem + "-q*.bin").Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault() is { } quantized)
                    return quantized;
            }
        }
        return dirs.Where(Directory.Exists).SelectMany(dir => Directory.EnumerateFiles(dir, "ggml-*.bin"))
            .Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault();
    }

    public static string[] ListAudioInputDevices()
    {
        var names = new List<string>();
        uint count = waveInGetNumDevs();
        int capsSize = Marshal.SizeOf<WAVEINCAPSW>();
        for (uint i = 0; i < count; i++)
        {
            if (waveInGetDevCaps(i, out WAVEINCAPSW caps, (uint)capsSize) == 0 && !string.IsNullOrWhiteSpace(caps.szPname))
                names.Add(caps.szPname.Trim());
        }
        return names.ToArray();
    }

    private uint ResolveWaveInDeviceId()
    {
        if (string.IsNullOrWhiteSpace(PreferredDeviceName)) return uint.MaxValue; // WAVE_MAPPER
        string[] devs = ListAudioInputDevices();
        for (uint i = 0; i < devs.Length; i++)
        {
            if (devs[i].Equals(PreferredDeviceName, StringComparison.OrdinalIgnoreCase) ||
                devs[i].Contains(PreferredDeviceName, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return uint.MaxValue;
    }

    public string ProviderLabel
    {
        get
        {
            if (_nativeSttProcess is { HasExited: false }) return "Native Whisper (CPU)";
            if (_parakeetWorker is { HasExited: false }) return "Parakeet TDT 0.6B (CPU)";
            if (_fasterWorker is { HasExited: false }) return $"Faster-Whisper ({_activeFasterModel ?? "small"})";
            if (DetectPreferredBackend().Backend == SttBackend.NativeWhisperServer) return "Native Whisper (CPU)";
            if (FindCachedParakeetModelDir() is not null && !_parakeetUnavailable) return "Parakeet TDT 0.6B (CPU)";
            if (HasCachedFasterWhisperModel() is not null && !_fasterWhisperUnavailable) return "Faster-Whisper (CPU)";
            if (_cachedPythonExe is not null) return "Local Whisper (CPU)";
            if (_whisperUnavailable) return "Windows Speech";
            return HasCachedWhisperModelFile(out _) ? "Local Whisper (CPU)" : "Windows Speech";
        }
    }

    public bool IsSttWarm => _nativeSttProcess is { HasExited: false } || _parakeetWorker is { HasExited: false } || _fasterWorker is { HasExited: false } || _whisperWorker is { HasExited: false };

    public async Task PrewarmSttAsync(string preferredWhisperModel, CancellationToken cancellation)
    {
        try
        {
            if (DetectPreferredBackend(preferredWhisperModel) is { Backend: SttBackend.NativeWhisperServer, ExePath: { } exe, ModelPath: { } model })
            {
                await _workerLock.WaitAsync(cancellation).ConfigureAwait(false);
                try { EnsureNativeSttServer(exe, model); }
                finally { _workerLock.Release(); }
                return;
            }
            if (ShouldPreferParakeet(preferredWhisperModel) && !_parakeetUnavailable &&
                FindParakeetPython(out string? pDir) is { } pPy && pDir is not null)
            {
                await _workerLock.WaitAsync(cancellation).ConfigureAwait(false);
                try { EnsureParakeetWorker(pPy, pDir); }
                finally { _workerLock.Release(); }
                return;
            }
            if (FindFasterWhisperPython(preferredWhisperModel, out string? fwModel) is { } fwPy && fwModel is not null)
            {
                await _workerLock.WaitAsync(cancellation).ConfigureAwait(false);
                try { EnsureFasterWhisperWorker(fwPy, fwModel); }
                finally { _workerLock.Release(); }
                return;
            }
            if (FindCachedWhisperPython(out string? cachedModel) is { } py && cachedModel is not null)
            {
                string chosen = string.IsNullOrWhiteSpace(preferredWhisperModel) ? cachedModel : preferredWhisperModel.Trim();
                await _workerLock.WaitAsync(cancellation).ConfigureAwait(false);
                try { EnsureWhisperWorker(py, chosen); }
                finally { _workerLock.Release(); }
            }
        }
        catch { }
    }

    /// <summary>
    /// Ultra-fast, high-accuracy in-memory PCM transcription for Live Call mode.
    /// Prefers warm sherpa-onnx Parakeet TDT 0.6B v2 INT8 CPU (~120-330 ms, ~6% WER, 0 GPU VRAM),
    /// with seamless fallback to native whisper-server, faster-whisper, or cached PyTorch Whisper.
    /// </summary>
    public async Task<string> TranscribePcmFastAsync(byte[] pcm, string preferredWhisperModel, CancellationToken cancellation)
    {
        if (pcm.Length < SampleRate / 3) return ""; // < 0.16s audio

        var backend = DetectPreferredBackend(preferredWhisperModel);
        if (backend.Backend == SttBackend.NativeWhisperServer && backend.ExePath is not null && backend.ModelPath is not null)
        {
            string? text = await TryTranscribeNativeServerAsync(backend.ExePath, backend.ModelPath, pcm, cancellation).ConfigureAwait(false);
            if (text is not null) return CleanTranscript(text);
        }

        if (ShouldPreferParakeet(preferredWhisperModel) && !_parakeetUnavailable &&
            FindParakeetPython(out string? pDir) is { } pPy && pDir is not null)
        {
            string? text = await TranscribeWithParakeetAsync(pPy, pDir, pcm, cancellation).ConfigureAwait(false);
            if (text is not null) return CleanTranscript(text);
        }

        if (!_fasterWhisperUnavailable && FindFasterWhisperPython(preferredWhisperModel, out string? fwModel) is { } fwPy && fwModel is not null)
        {
            string? text = await TranscribeWithFasterWhisperAsync(fwPy, fwModel, pcm, cancellation).ConfigureAwait(false);
            if (text is not null) return CleanTranscript(text);
        }

        if (!_parakeetUnavailable && FindParakeetPython(out string? fallbackPDir) is { } fallbackPPy && fallbackPDir is not null)
        {
            string? text = await TranscribeWithParakeetAsync(fallbackPPy, fallbackPDir, pcm, cancellation).ConfigureAwait(false);
            if (text is not null) return CleanTranscript(text);
        }

        if (FindCachedWhisperPython(out string? cachedModel) is { } py && cachedModel is not null)
        {
            string cacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "whisper");
            string requested = string.IsNullOrWhiteSpace(preferredWhisperModel) ? cachedModel : preferredWhisperModel.Trim();
            string chosen = File.Exists(Path.Combine(cacheDir, requested + ".pt")) ? requested : cachedModel;
            string? text = await TranscribeWithWhisperWorkerAsync(py, chosen, pcm, cancellation).ConfigureAwait(false);
            if (text is not null) return CleanTranscript(text);
        }

        return "";
    }

    /// <summary>
    /// Non-blocking interim transcription while the user is still speaking (Hex-style Live Text).
    /// Returns null immediately if STT is not yet warm or busy so the final pass is never delayed.
    /// </summary>
    public async Task<string?> TryTranscribeInterimFastAsync(byte[] pcm, string preferredWhisperModel, CancellationToken cancellation)
    {
        if (pcm.Length < SampleRate * 4 / 5) return null; // need >= 0.4s audio
        if (_nativeSttProcess is { HasExited: false } && _nativeSttModelPath is { } nativeModel)
        {
            if (_workerLock.CurrentCount == 0) return null;
            string exe = _nativeSttProcess.StartInfo.FileName;
            string? partial = await TryTranscribeNativeServerAsync(exe, nativeModel, pcm, cancellation).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(partial) ? null : CleanTranscript(partial);
        }
        bool wantParakeet = ShouldPreferParakeet(preferredWhisperModel) && !_parakeetUnavailable && _parakeetWorker is { HasExited: false };
        bool wantFaster = !wantParakeet && !_fasterWhisperUnavailable && _fasterWorker is { HasExited: false };
        if (!wantParakeet && !wantFaster) return null;

        if (!await _workerLock.WaitAsync(0, cancellation).ConfigureAwait(false)) return null;
        using var interimTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        interimTimeout.CancelAfter(TimeSpan.FromSeconds(5));
        CancellationToken ict = interimTimeout.Token;
        try
        {
            Process? proc = wantParakeet ? _parakeetWorker : _fasterWorker;
            if (proc is not { HasExited: false }) return null;
            Stream stdin = proc.StandardInput.BaseStream;
            byte[] lenBytes = BitConverter.GetBytes(pcm.Length);
            await stdin.WriteAsync(lenBytes, ict).ConfigureAwait(false);
            await stdin.WriteAsync(pcm, ict).ConfigureAwait(false);
            await stdin.FlushAsync(ict).ConfigureAwait(false);

            string? line = await proc.StandardOutput.ReadLineAsync(ict).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
            {
                if (wantParakeet) StopParakeetWorker();
                else StopFasterWhisperWorker();
                return null;
            }
            using JsonDocument doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("error", out _)) return null;
            string? raw = ComputerUseJson.GetString(doc.RootElement, "text");
            return string.IsNullOrWhiteSpace(raw) ? null : CleanTranscript(raw);
        }
        catch
        {
            if (interimTimeout.IsCancellationRequested && !cancellation.IsCancellationRequested)
            {
                if (wantParakeet) StopParakeetWorker();
                else StopFasterWhisperWorker();
            }
            return null;
        }
        finally
        {
            _workerLock.Release();
        }
    }

    internal static string CleanTranscript(string raw)
    {
        string s = raw.Trim();
        if (s.Length == 0) return "";
        if (s.Equals("[BLANK_AUDIO]", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("(silence)", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("...", StringComparison.Ordinal))
            return "";
        return s;
    }

    internal static bool IsLikelyHallucination(string text, double peakRms)
    {
        if (SpeechTextFormatter.ShouldIgnoreNonEnglishOrGibberish(text))
            return true;
        string clean = text.Trim().TrimEnd('.', '!', '?', ',').ToLowerInvariant();
        if (clean.Length == 0) return true;
        if (peakRms < 0.025 && clean is "thank you" or "thanks" or "you" or "okay" or "bye")
            return true;
        return false;
    }

    private static bool HasCachedWhisperModelFile(out string? preferredCachedModel)
    {
        preferredCachedModel = null;
        string cacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "whisper");
        if (!Directory.Exists(cacheDir)) return false;
        string[] priority = ["base.en", "tiny.en", "base", "tiny", "small"];
        foreach (string name in priority)
        {
            if (File.Exists(Path.Combine(cacheDir, name + ".pt")))
            {
                preferredCachedModel = name;
                return true;
            }
        }
        return false;
    }

    public Task<string> RecordAndTranscribeAsync(string preferredWhisperModel, bool autoStopOnSilence,
        Action<string>? statusCallback, CancellationToken cancellation) =>
        RecordAndTranscribeAsync(preferredWhisperModel, autoStopOnSilence, statusCallback, onInterimTranscript: null, cancellation, initialPrompt: null);

    public async Task<string> RecordAndTranscribeAsync(string preferredWhisperModel, bool autoStopOnSilence,
        Action<string>? statusCallback, Action<string>? onInterimTranscript, CancellationToken cancellation,
        string? initialPrompt = null)
    {
        // 1. Native bundled whisper-server.exe (whisper.cpp CPU loopback HTTP, zero Python, zero VRAM, streaming interim chunks)
        var backend = DetectPreferredBackend(preferredWhisperModel);
        if (backend.Backend == SttBackend.NativeWhisperServer && backend.ExePath is not null && backend.ModelPath is not null)
        {
            statusCallback?.Invoke("Listening (Native Whisper CPU)…");
            byte[] pcm = await CaptureInMemoryPcmAsync(autoStopOnSilence, cancellation, onInterimChunk: async chunk =>
            {
                if (onInterimTranscript is null || chunk.Length < SampleRate) return;
                string? partial = await TryTranscribeNativeServerAsync(backend.ExePath, backend.ModelPath, chunk, cancellation, initialPrompt).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(partial))
                    onInterimTranscript(partial.Trim());
            }).ConfigureAwait(false);
            if (pcm.Length < SampleRate / 2) return "";
            statusCallback?.Invoke("Transcribing locally…");
            string? text = await TryTranscribeNativeServerAsync(backend.ExePath, backend.ModelPath, pcm, cancellation, initialPrompt).ConfigureAwait(false);
            Array.Clear(pcm, 0, pcm.Length);
            if (text is not null) return text.Trim();
            // Seamless fallback to cached Python Whisper or WinRT Speech if native server fails transiently.
        }

        // 2. Warm sherpa-onnx Parakeet TDT 0.6B v2 INT8 CPU worker (~120-330 ms, ~6% WER, live interim preview, 0 VRAM)
        if (ShouldPreferParakeet(preferredWhisperModel) && !_parakeetUnavailable &&
            FindParakeetPython(out string? parakeetDir) is { } parakeetPy && parakeetDir is not null)
        {
            statusCallback?.Invoke("Listening (Parakeet TDT 0.6B)…");
            int interimBusy = 0;
            byte[] pcm = await CaptureInMemoryPcmAsync(autoStopOnSilence, cancellation,
                onInterimChunk: onInterimTranscript is not null
                    ? chunk =>
                    {
                        if (Interlocked.CompareExchange(ref interimBusy, 1, 0) != 0) return Task.CompletedTask;
                        return Task.Run(async () =>
                        {
                            try
                            {
                                if (_parakeetWorker is { HasExited: false })
                                {
                                    string? partial = await TryTranscribeInterimFastAsync(chunk, preferredWhisperModel, cancellation).ConfigureAwait(false);
                                    if (!string.IsNullOrWhiteSpace(partial)) onInterimTranscript(partial.Trim());
                                }
                            }
                            catch { }
                            finally { Interlocked.Exchange(ref interimBusy, 0); }
                        }, cancellation);
                    }
                    : null).ConfigureAwait(false);
            if (pcm.Length < SampleRate / 2) return "";
            statusCallback?.Invoke("Transcribing locally…");
            string? text = await TranscribeWithParakeetAsync(parakeetPy, parakeetDir, pcm, cancellation).ConfigureAwait(false);
            Array.Clear(pcm, 0, pcm.Length);
            if (text is not null) return CleanTranscript(text);
        }

        // 3. Warm CTranslate2 faster-whisper CPU worker (multilingual EN/HI/KN or fallback, zero disk writes, zero VRAM)
        if (!_fasterWhisperUnavailable && FindFasterWhisperPython(preferredWhisperModel, out string? fwModel) is { } fwPy && fwModel is not null)
        {
            statusCallback?.Invoke($"Listening (Whisper {fwModel} CPU)…");
            byte[] pcm = await CaptureInMemoryPcmAsync(autoStopOnSilence, cancellation).ConfigureAwait(false);
            if (pcm.Length < SampleRate / 2) return "";
            statusCallback?.Invoke("Transcribing locally…");
            string? text = await TranscribeWithFasterWhisperAsync(fwPy, fwModel, pcm, cancellation).ConfigureAwait(false);
            Array.Clear(pcm, 0, pcm.Length);
            if (text is not null) return CleanTranscript(text);
        }

        // 4. Existing cached Python Whisper CPU worker (zero disk writes, zero VRAM)
        if (FindCachedWhisperPython(out string? cachedModel) is { } pythonExe)
        {
            string cacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "whisper");
            string requested = string.IsNullOrWhiteSpace(preferredWhisperModel) ? (cachedModel ?? "base.en") : preferredWhisperModel.Trim();
            string chosen = File.Exists(Path.Combine(cacheDir, requested + ".pt")) ? requested : (cachedModel ?? requested);

            if (_activeWhisperModel != chosen) _whisperUnavailable = false;

            statusCallback?.Invoke($"Listening ({chosen} CPU)…");
            int interimBusy = 0;
            byte[] pcm = await CaptureInMemoryPcmAsync(autoStopOnSilence, cancellation,
                onInterimChunk: (onInterimTranscript is not null && _whisperWorker is { HasExited: false } && _activeWhisperModel == chosen)
                    ? chunk =>
                    {
                        if (Interlocked.CompareExchange(ref interimBusy, 1, 0) != 0) return Task.CompletedTask;
                        return Task.Run(async () =>
                        {
                            try
                            {
                                string? partial = await TranscribeWithWhisperWorkerAsync(pythonExe, chosen, chunk, cancellation).ConfigureAwait(false);
                                if (!string.IsNullOrWhiteSpace(partial)) onInterimTranscript(partial.Trim());
                            }
                            catch { }
                            finally { Interlocked.Exchange(ref interimBusy, 0); }
                        }, cancellation);
                    }
                    : null).ConfigureAwait(false);
            if (pcm.Length < SampleRate / 2) return "";
            statusCallback?.Invoke("Transcribing locally…");
            string? text = await TranscribeWithWhisperWorkerAsync(pythonExe, chosen, pcm, cancellation).ConfigureAwait(false);
            Array.Clear(pcm, 0, pcm.Length);
            if (text is not null) return text.Trim();

            throw new InvalidOperationException(_lastWhisperError ?? $"Local Whisper ({chosen}) failed to transcribe audio.");
        }

        // 3. WinRT Speech fallback (with live HypothesisGenerated interim transcript streaming)
        statusCallback?.Invoke("Listening (Windows Speech)…");
        return await RecognizeWithWinRtAsync(onInterimTranscript, cancellation).ConfigureAwait(false);
    }

    public async Task SpeakAsync(string text, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(text) || _disposed) return;
        StopSpeaking();
        var ownCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        _ttsCts = ownCts;
        try
        {
            using var synth = new Windows.Media.SpeechSynthesis.SpeechSynthesizer();
            using var stream = await synth.SynthesizeTextToStreamAsync(text.Trim()).AsTask(ownCts.Token).ConfigureAwait(false);
            uint len = (uint)Math.Min(stream.Size, 8 * 1024 * 1024);
            if (len < 44) return;
            byte[] wav = new byte[len];
            using (var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0)))
            {
                await reader.LoadAsync(len).AsTask(ownCts.Token).ConfigureAwait(false);
                reader.ReadBytes(wav);
            }
            if (ownCts.IsCancellationRequested || _disposed) return;
            PlayWavMemory(wav);
            // Approximate duration wait so caller knows when speech finishes without busy-spinning.
            int estMs = Math.Clamp((int)(wav.Length / 32.0), 300, 30_000);
            await Task.Delay(estMs, ownCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            if (ReferenceEquals(_ttsCts, ownCts)) _ttsCts = null;
            ownCts.Dispose();
        }
    }

    public void StopSpeaking()
    {
        try { _ttsCts?.Cancel(); } catch { }
        try
        {
            if (_soundPlaying)
            {
                PlaySound(0, 0, 0);
                _soundPlaying = false;
            }
            if (_playingSoundHandle.IsAllocated)
            {
                _playingSoundHandle.Free();
                _playingSoundPtr = 0;
            }
        }
        catch { }
    }

    private void PlayWavMemory(byte[] wav)
    {
        if (_playingSoundHandle.IsAllocated) _playingSoundHandle.Free();
        _playingSoundHandle = GCHandle.Alloc(wav, GCHandleType.Pinned);
        _playingSoundPtr = _playingSoundHandle.AddrOfPinnedObject();
        _soundPlaying = PlaySound(_playingSoundPtr, 0, 0x0004 /* SND_MEMORY */ | 0x0001 /* SND_ASYNC */ | 0x0002 /* SND_NODEFAULT */);
    }

    private async Task<string?> TryTranscribeNativeServerAsync(string exePath, string modelPath, byte[] pcm, CancellationToken cancellation, string? initialPrompt = null)
    {
        await _workerLock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (!EnsureNativeSttServer(exePath, modelPath)) return null;
            byte[] wav = EncodePcmToWav(pcm, SampleRate, Channels, BitsPerSample);
            using var form = new System.Net.Http.MultipartFormDataContent();
            var audioContent = new System.Net.Http.ByteArrayContent(wav);
            audioContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");
            form.Add(audioContent, "file", "audio.wav");
            form.Add(new System.Net.Http.StringContent("json"), "response_format");
            if (!string.IsNullOrWhiteSpace(initialPrompt))
                form.Add(new System.Net.Http.StringContent(initialPrompt), "prompt");
            using var resp = await SttHttp.PostAsync($"http://127.0.0.1:{_nativeSttPort}/inference", form, cancellation).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            string body = await resp.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(body);
            return ComputerUseJson.GetString(doc.RootElement, "text");
        }
        catch (OperationCanceledException) { throw; }
        catch { StopNativeSttServer(); return null; }
        finally { _workerLock.Release(); }
    }

    internal static string MicrophoneError(int code) => code switch
    {
        2 => "No microphone found. Connect one and try again.",
        6 => "Windows has no working microphone driver. Check your microphone in Device Manager.",
        4 => "The microphone is in use by another app. Close that app and try again.",
        _ => $"The microphone could not be opened (Windows error {code}). Check Settings → Privacy → Microphone in Windows.",
    };

    public async Task UnloadAsync()
    {
        await _workerLock.WaitAsync().ConfigureAwait(false);
        try { StopNativeSttServer(); }
        finally { _workerLock.Release(); }
    }

    private bool EnsureNativeSttServer(string exePath, string modelPath)
    {
        if (_nativeSttProcess is { HasExited: false } && _nativeSttModelPath == modelPath) return true;
        StopNativeSttServer();
        try
        {
            using var probeSock = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probeSock.Start();
            int port = ((System.Net.IPEndPoint)probeSock.LocalEndpoint).Port;
            probeSock.Stop();

            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-m");
            psi.ArgumentList.Add(modelPath);
            psi.ArgumentList.Add("--host");
            psi.ArgumentList.Add("127.0.0.1");
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
            if (!Path.GetFileName(modelPath).Contains(".en", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add("--language");
                psi.ArgumentList.Add("auto");
            }
            psi.ArgumentList.Add("--no-gpu"); // strictly 0 extra VRAM
            psi.Environment["CUDA_VISIBLE_DEVICES"] = "-1";

            var proc = new Process { StartInfo = psi };
            proc.OutputDataReceived += (_, _) => { };
            proc.ErrorDataReceived += (_, _) => { };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _nativeSttJob = EngineProcess.SetLifetime(proc);
            _nativeSttProcess = proc;
            _nativeSttPort = port;
            _nativeSttModelPath = modelPath;

            var deadline = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < deadline && !proc.HasExited)
            {
                try
                {
                    using var r = SttHttp.GetAsync($"http://127.0.0.1:{port}/").GetAwaiter().GetResult();
                    if ((int)r.StatusCode < 500) return true;
                }
                catch { }
                Thread.Sleep(120);
            }
            StopNativeSttServer();
            return false;
        }
        catch { StopNativeSttServer(); return false; }
    }

    private void StopNativeSttServer()
    {
        _nativeSttJob?.Dispose();
        _nativeSttJob = null;
        if (_nativeSttProcess is { } p)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            p.Dispose();
            _nativeSttProcess = null;
            _nativeSttPort = 0;
            _nativeSttModelPath = null;
        }
    }

    internal static byte[] EncodePcmToWav(byte[] pcm, int sampleRate, int channels, int bitsPerSample)
    {
        int byteRate = sampleRate * channels * bitsPerSample / 8;
        int blockAlign = channels * bitsPerSample / 8;
        var wav = new byte[44 + pcm.Length];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wav, 0);
        BitConverter.GetBytes(36 + pcm.Length).CopyTo(wav, 4);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(wav, 8);
        BitConverter.GetBytes(16).CopyTo(wav, 16);
        BitConverter.GetBytes((short)1).CopyTo(wav, 20);
        BitConverter.GetBytes((short)channels).CopyTo(wav, 22);
        BitConverter.GetBytes(sampleRate).CopyTo(wav, 24);
        BitConverter.GetBytes(byteRate).CopyTo(wav, 28);
        BitConverter.GetBytes((short)blockAlign).CopyTo(wav, 32);
        BitConverter.GetBytes((short)bitsPerSample).CopyTo(wav, 34);
        Encoding.ASCII.GetBytes("data").CopyTo(wav, 36);
        BitConverter.GetBytes(pcm.Length).CopyTo(wav, 40);
        Buffer.BlockCopy(pcm, 0, wav, 44, pcm.Length);
        return wav;
    }

    public void StopRecording()
    {
        FinishCapture();
    }

    private Func<byte[], Task>? _onInterimChunk;
    private long _lastInterimTick;

    private Task<byte[]> CaptureInMemoryPcmAsync(bool autoStopOnSilence, CancellationToken cancellation, Func<byte[], Task>? onInterimChunk = null)
    {
        lock (_lock)
        {
            if (_recording) throw new InvalidOperationException("Already recording audio.");
            _pcm.Clear();
            _sawSpeech = false;
            _lastSpeechTick = Environment.TickCount64;
            _lastInterimTick = Environment.TickCount64;
            _onInterimChunk = onInterimChunk;
            _captureTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _callback = OnWaveIn;

            var format = new WAVEFORMATEX
            {
                wFormatTag = 1, // WAVE_FORMAT_PCM
                nChannels = Channels,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = BitsPerSample,
                nBlockAlign = Channels * BitsPerSample / 8,
                nAvgBytesPerSec = SampleRate * Channels * BitsPerSample / 8,
                cbSize = 0,
            };

            uint devId = ResolveWaveInDeviceId();
            int mm = waveInOpen(out _waveIn, devId, ref format, _callback, 0, 0x00030000 /* CALLBACK_FUNCTION */);
            if (mm != 0 && devId != uint.MaxValue)
                mm = waveInOpen(out _waveIn, uint.MaxValue, ref format, _callback, 0, 0x00030000);
            if (mm != 0 || _waveIn == 0)
            {
                _captureTcs = null;
                throw new InvalidOperationException(MicrophoneError(mm));
            }

            _buffers = new byte[BufferCount][];
            _headers = new WAVEHDR[BufferCount];
            _dataHandles = new GCHandle[BufferCount];
            _hdrHandles = new GCHandle[BufferCount];

            for (int i = 0; i < BufferCount; i++)
            {
                _buffers[i] = new byte[BufferBytes];
                _dataHandles[i] = GCHandle.Alloc(_buffers[i], GCHandleType.Pinned);
                _headers[i] = new WAVEHDR
                {
                    lpData = _dataHandles[i].AddrOfPinnedObject(),
                    dwBufferLength = (uint)BufferBytes,
                    dwUser = (nuint)i,
                };
                _hdrHandles[i] = GCHandle.Alloc(_headers[i], GCHandleType.Pinned);
                waveInPrepareHeader(_waveIn, _hdrHandles[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WAVEHDR>());
                waveInAddBuffer(_waveIn, _hdrHandles[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WAVEHDR>());
            }

            _recording = true;
            _autoStopOnSilence = autoStopOnSilence;
            waveInStart(_waveIn);
            _cancelReg = cancellation.Register(FinishCapture);
            return _captureTcs.Task;
        }
    }

    private volatile bool _autoStopOnSilence;

    private void OnWaveIn(nint hwi, uint msg, nuint dwInstance, nint dwParam1, nint dwParam2)
    {
        if (msg != 0x03C0 /* WIM_DATA */ || !_recording || dwParam1 == 0) return;
        WAVEHDR hdr = Marshal.PtrToStructure<WAVEHDR>(dwParam1);
        int recorded = (int)hdr.dwBytesRecorded;
        int idx = (int)hdr.dwUser;

        if (recorded > 0 && idx >= 0 && idx < _buffers.Length)
        {
            byte[] chunk = _buffers[idx];
            double rms = ComputeRms(chunk, recorded);
            AudioLevelChanged?.Invoke(Math.Clamp(rms * 6.0, 0, 1));

            lock (_lock)
            {
                if (_pcm.Count < SampleRate * 2 * 90) // Hard cap 90s in RAM
                {
                    for (int i = 0; i < recorded; i++) _pcm.Add(chunk[i]);
                }
            }

            long now = Environment.TickCount64;
            if (rms > 0.018)
            {
                _sawSpeech = true;
                _lastSpeechTick = now;
            }
            else if (_autoStopOnSilence && _sawSpeech && now - _lastSpeechTick > 950)
            {
                ThreadPool.QueueUserWorkItem(_ => FinishCapture());
                return;
            }
            else if (_autoStopOnSilence && !_sawSpeech && now - _lastSpeechTick > 8000)
            {
                ThreadPool.QueueUserWorkItem(_ => FinishCapture());
                return;
            }
            if (_sawSpeech && _onInterimChunk is { } interimCb && now - _lastInterimTick >= 950)
            {
                byte[] snapshot;
                lock (_lock) snapshot = _pcm.ToArray();
                _lastInterimTick = now;
                ThreadPool.QueueUserWorkItem(_ => { _ = interimCb(snapshot); });
            }
        }

        if (_recording && _waveIn != 0)
        {
            hdr.dwBytesRecorded = 0;
            hdr.dwFlags &= ~1u; // clear WHDR_DONE
            Marshal.StructureToPtr(hdr, dwParam1, false);
            waveInAddBuffer(_waveIn, dwParam1, (uint)Marshal.SizeOf<WAVEHDR>());
        }
    }

    private void FinishCapture()
    {
        byte[] result;
        TaskCompletionSource<byte[]>? tcs;
        lock (_lock)
        {
            if (!_recording) return;
            _recording = false;
            _cancelReg.Dispose();
            tcs = _captureTcs;
            _captureTcs = null;

            try
            {
                if (_waveIn != 0)
                {
                    waveInStop(_waveIn);
                    waveInReset(_waveIn);
                    for (int i = 0; i < _hdrHandles.Length; i++)
                    {
                        if (_hdrHandles[i].IsAllocated)
                        {
                            waveInUnprepareHeader(_waveIn, _hdrHandles[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WAVEHDR>());
                            _hdrHandles[i].Free();
                        }
                        if (_dataHandles[i].IsAllocated) _dataHandles[i].Free();
                    }
                    waveInClose(_waveIn);
                    _waveIn = 0;
                }
            }
            catch { _waveIn = 0; }

            result = _pcm.ToArray();
            _pcm.Clear();
            _pcm.TrimExcess();
            _onInterimChunk = null;
        }
        tcs?.TrySetResult(result);
    }

    private async Task<string?> TranscribeWithWhisperWorkerAsync(string pythonExe, string modelName, byte[] pcm, CancellationToken cancellation)
    {
        await _workerLock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (!EnsureWhisperWorker(pythonExe, modelName)) return null;
            if (_whisperWorker is not { HasExited: false } proc) return null;

            Stream stdin = proc.StandardInput.BaseStream;
            byte[] lenBytes = BitConverter.GetBytes(pcm.Length);
            await stdin.WriteAsync(lenBytes, cancellation).ConfigureAwait(false);
            await stdin.WriteAsync(pcm, cancellation).ConfigureAwait(false);
            await stdin.FlushAsync(cancellation).ConfigureAwait(false);

            string? line = await proc.StandardOutput.ReadLineAsync(cancellation).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
            {
                _lastWhisperError = $"Local Whisper ({modelName}) worker exited unexpectedly.";
                return null;
            }
            using JsonDocument doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("error", out JsonElement errEl))
            {
                _lastWhisperError = $"Local Whisper error: {errEl.GetString()}";
                return null;
            }
            return ComputerUseJson.GetString(doc.RootElement, "text");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _lastWhisperError = $"Local Whisper error: {ex.Message}";
            StopWhisperWorker();
            return null;
        }
        finally
        {
            _workerLock.Release();
        }
    }

    private bool EnsureWhisperWorker(string pythonExe, string modelName)
    {
        if (_whisperWorker is { HasExited: false } && _activeWhisperModel == modelName) return true;
        StopWhisperWorker();

        // Persistent CPU-only in-memory Whisper worker: reads int32 length + int16 PCM from stdin (ZERO disk writes, ZERO VRAM).
        const string workerScript = """
            import sys, struct, json, numpy as np, whisper
            model_name = sys.argv[1]
            model = whisper.load_model(model_name, device="cpu")
            sys.stdout.write(json.dumps({"ready": True}) + "\n")
            sys.stdout.flush()
            inp = sys.stdin.buffer
            while True:
                hdr = inp.read(4)
                if not hdr or len(hdr) < 4:
                    break
                n = struct.unpack("<i", hdr)[0]
                if n <= 0:
                    sys.stdout.write(json.dumps({"text": ""}) + "\n")
                    sys.stdout.flush()
                    continue
                buf = bytearray()
                while len(buf) < n:
                    chunk = inp.read(n - len(buf))
                    if not chunk:
                        break
                    buf.extend(chunk)
                audio = np.frombuffer(buf, dtype=np.int16).astype(np.float32) / 32768.0
                buf.clear()
                try:
                    res = model.transcribe(audio, fp16=False, language="en", verbose=False)
                    sys.stdout.write(json.dumps({"text": res.get("text", "").strip()}) + "\n")
                except Exception as e:
                    sys.stdout.write(json.dumps({"error": str(e)}) + "\n")
                sys.stdout.flush()
            """;

        try
        {
            var psi = new ProcessStartInfo(pythonExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(workerScript);
            psi.ArgumentList.Add(modelName);
            psi.Environment["CUDA_VISIBLE_DEVICES"] = "-1"; // Strictly zero GPU VRAM

            var stderrTail = new StringBuilder();
            var proc = new Process { StartInfo = psi };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                lock (stderrTail)
                {
                    if (stderrTail.Length > 1200) stderrTail.Remove(0, 600);
                    stderrTail.AppendLine(e.Data);
                }
            };
            proc.Start();
            proc.BeginErrorReadLine();
            _whisperJob = EngineProcess.SetLifetime(proc);

            // Cold PyTorch + Whisper model load takes ~6-12s on Windows; wait cleanly up to 30s without blocking pipes.
            Task<string?> readReady = proc.StandardOutput.ReadLineAsync();
            Task completed = Task.WhenAny(readReady, Task.Delay(30000)).GetAwaiter().GetResult();
            string? readyLine = ReferenceEquals(completed, readReady) ? readReady.GetAwaiter().GetResult() : null;
            if (string.IsNullOrWhiteSpace(readyLine) || !readyLine.Contains("\"ready\""))
            {
                string errDetail;
                lock (stderrTail) errDetail = stderrTail.ToString().Trim();
                if (errDetail.Length > 200) errDetail = errDetail[^200..];
                _lastWhisperError = ReferenceEquals(completed, readReady)
                    ? $"Local Whisper ({modelName}) failed to start{(string.IsNullOrEmpty(errDetail) ? "." : $": {errDetail}")}"
                    : $"Local Whisper ({modelName}) timed out while loading.";
                try { if (!proc.HasExited) proc.Kill(true); } catch { }
                proc.Dispose();
                _whisperUnavailable = true;
                return false;
            }
            _whisperUnavailable = false;
            _lastWhisperError = null;
            _whisperWorker = proc;
            _activeWhisperModel = modelName;
            return true;
        }
        catch (Exception ex)
        {
            _lastWhisperError = $"Local Whisper ({modelName}) failed to start: {ex.Message}";
            _whisperUnavailable = true;
            return false;
        }
    }

    private async Task<string?> TranscribeWithParakeetAsync(string pythonExe, string modelDir, byte[] pcm, CancellationToken cancellation)
    {
        using var sttTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        sttTimeout.CancelAfter(TimeSpan.FromSeconds(15));
        CancellationToken sct = sttTimeout.Token;
        await _workerLock.WaitAsync(sct).ConfigureAwait(false);
        try
        {
            if (!EnsureParakeetWorker(pythonExe, modelDir)) return null;
            if (_parakeetWorker is not { HasExited: false } proc) return null;

            Stream stdin = proc.StandardInput.BaseStream;
            byte[] lenBytes = BitConverter.GetBytes(pcm.Length);
            await stdin.WriteAsync(lenBytes, sct).ConfigureAwait(false);
            await stdin.WriteAsync(pcm, sct).ConfigureAwait(false);
            await stdin.FlushAsync(sct).ConfigureAwait(false);

            string? line = await proc.StandardOutput.ReadLineAsync(sct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
            {
                StopParakeetWorker();
                return null;
            }
            using JsonDocument doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("error", out _)) return null;
            return ComputerUseJson.GetString(doc.RootElement, "text");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch
        {
            StopParakeetWorker();
            return null;
        }
        finally
        {
            _workerLock.Release();
        }
    }

    private bool EnsureParakeetWorker(string pythonExe, string modelDir)
    {
        if (_parakeetWorker is { HasExited: false } && _activeParakeetDir == modelDir) return true;
        StopParakeetWorker();

        // Persistent CPU-only in-memory Parakeet TDT 0.6B v2 INT8 worker via sherpa-onnx.
        // Reads int32 byte length + int16 16kHz mono PCM on stdin; ZERO disk writes, ZERO GPU VRAM.
        const string workerScript = """
            import sys, struct, json, os, numpy as np
            os.environ["CUDA_VISIBLE_DEVICES"] = "-1"
            os.environ["HF_HUB_OFFLINE"] = "1"
            import sherpa_onnx
            model_dir = sys.argv[1]
            threads = max(2, min(4, (os.cpu_count() or 4) // 2))
            rec = sherpa_onnx.OfflineRecognizer.from_transducer(
                encoder=os.path.join(model_dir, "encoder.int8.onnx"),
                decoder=os.path.join(model_dir, "decoder.int8.onnx"),
                joiner=os.path.join(model_dir, "joiner.int8.onnx"),
                tokens=os.path.join(model_dir, "tokens.txt"),
                model_type="nemo_transducer",
                provider="cpu",
                num_threads=threads,
            )
            # Warm ONNX graph on 0.5s silence so first real spoken turn is instant.
            try:
                ws = rec.create_stream()
                ws.accept_waveform(16000, np.zeros(8000, dtype=np.float32))
                rec.decode_stream(ws)
            except Exception:
                pass
            sys.stdout.write(json.dumps({"ready": True}) + "\n")
            sys.stdout.flush()
            inp = sys.stdin.buffer
            while True:
                hdr = inp.read(4)
                if not hdr or len(hdr) < 4:
                    break
                n = struct.unpack("<i", hdr)[0]
                if n <= 0:
                    sys.stdout.write(json.dumps({"text": ""}) + "\n")
                    sys.stdout.flush()
                    continue
                buf = bytearray()
                while len(buf) < n:
                    chunk = inp.read(n - len(buf))
                    if not chunk:
                        break
                    buf.extend(chunk)
                even = (len(buf) // 2) * 2
                audio = np.frombuffer(buf[:even], dtype=np.int16).astype(np.float32) / 32768.0
                buf.clear()
                # Pad 250 ms trailing silence so NeMo transducer captures soft final consonants cleanly on slow speech.
                audio = np.concatenate([audio, np.zeros(4000, dtype=np.float32)])
                try:
                    st = rec.create_stream()
                    st.accept_waveform(16000, audio)
                    rec.decode_stream(st)
                    sys.stdout.write(json.dumps({"text": (st.result.text or "").strip()}) + "\n")
                except Exception as e:
                    sys.stdout.write(json.dumps({"error": str(e)}) + "\n")
                sys.stdout.flush()
            """;

        try
        {
            var psi = new ProcessStartInfo(pythonExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(workerScript);
            psi.ArgumentList.Add(modelDir);
            psi.Environment["CUDA_VISIBLE_DEVICES"] = "-1";
            psi.Environment["HF_HUB_OFFLINE"] = "1";

            var proc = new Process { StartInfo = psi };
            proc.Start();
            _parakeetJob = EngineProcess.SetLifetime(proc);
            proc.BeginErrorReadLine();

            Task<string?> readReady = proc.StandardOutput.ReadLineAsync();
            Task done = Task.WhenAny(readReady, Task.Delay(30000)).GetAwaiter().GetResult();
            string? readyLine = ReferenceEquals(done, readReady) ? readReady.GetAwaiter().GetResult() : null;
            if (string.IsNullOrWhiteSpace(readyLine) || !readyLine.Contains("\"ready\""))
            {
                try { if (!proc.HasExited) proc.Kill(true); } catch { }
                proc.Dispose();
                _parakeetUnavailable = true;
                return false;
            }
            _parakeetUnavailable = false;
            _parakeetWorker = proc;
            _activeParakeetDir = modelDir;
            return true;
        }
        catch
        {
            _parakeetUnavailable = true;
            return false;
        }
    }

    private void StopParakeetWorker()
    {
        _parakeetJob?.Dispose();
        _parakeetJob = null;
        if (_parakeetWorker is { } proc)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            proc.Dispose();
            _parakeetWorker = null;
            _activeParakeetDir = null;
        }
    }

    private string? FindParakeetPython(out string? modelDir)
    {
        modelDir = FindCachedParakeetModelDir();
        if (modelDir is null) return null;
        if (_parakeetProbed)
            return _parakeetPythonExe;

        _parakeetProbed = true;
        string[] candidates =
        [
            "python",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python314", "python.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python313", "python.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python312", "python.exe"),
        ];
        const string probeArgs = "-c \"import importlib.util, sys; sys.exit(0 if importlib.util.find_spec('sherpa_onnx') and importlib.util.find_spec('numpy') else 1)\"";
        foreach (string exe in candidates)
        {
            if (exe != "python" && !File.Exists(exe)) continue;
            try
            {
                using var probe = Process.Start(new ProcessStartInfo(exe, probeArgs)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                });
                if (probe is not null && probe.WaitForExit(5000) && probe.ExitCode == 0)
                {
                    _parakeetPythonExe = exe;
                    return exe;
                }
            }
            catch { }
        }
        return null;
    }

    private async Task<string?> TranscribeWithFasterWhisperAsync(string pythonExe, string modelName, byte[] pcm, CancellationToken cancellation)
    {
        await _workerLock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (!EnsureFasterWhisperWorker(pythonExe, modelName)) return null;
            if (_fasterWorker is not { HasExited: false } proc) return null;

            Stream stdin = proc.StandardInput.BaseStream;
            byte[] lenBytes = BitConverter.GetBytes(pcm.Length);
            await stdin.WriteAsync(lenBytes, cancellation).ConfigureAwait(false);
            await stdin.WriteAsync(pcm, cancellation).ConfigureAwait(false);
            await stdin.FlushAsync(cancellation).ConfigureAwait(false);

            string? line = await proc.StandardOutput.ReadLineAsync(cancellation).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line))
            {
                StopFasterWhisperWorker();
                return null;
            }
            using JsonDocument doc = JsonDocument.Parse(line);
            if (doc.RootElement.TryGetProperty("error", out _)) return null;
            return ComputerUseJson.GetString(doc.RootElement, "text");
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            StopFasterWhisperWorker();
            return null;
        }
        finally
        {
            _workerLock.Release();
        }
    }

    private bool EnsureFasterWhisperWorker(string pythonExe, string modelName)
    {
        if (_fasterWorker is { HasExited: false } && _activeFasterModel == modelName) return true;
        StopFasterWhisperWorker();

        const string workerScript = """
            import sys, struct, json, os, numpy as np
            os.environ["CUDA_VISIBLE_DEVICES"] = "-1"
            os.environ["HF_HUB_OFFLINE"] = "1"
            from faster_whisper import WhisperModel
            model_name = sys.argv[1]
            threads = max(2, min(8, (os.cpu_count() or 4) // 2))
            model = WhisperModel(model_name, device="cpu", compute_type="int8", cpu_threads=threads, local_files_only=True)
            # Warm JIT graph on tiny zero clip so the first real spoken turn is instant.
            try:
                _w, _ = model.transcribe(np.zeros(8000, dtype=np.float32), beam_size=1, language="en", vad_filter=False, condition_on_previous_text=False, without_timestamps=True)
                list(_w)
            except Exception:
                pass
            sys.stdout.write(json.dumps({"ready": True}) + "\n")
            sys.stdout.flush()
            inp = sys.stdin.buffer
            lang = "en"
            while True:
                hdr = inp.read(4)
                if not hdr or len(hdr) < 4:
                    break
                n = struct.unpack("<i", hdr)[0]
                if n <= 0:
                    sys.stdout.write(json.dumps({"text": ""}) + "\n")
                    sys.stdout.flush()
                    continue
                buf = bytearray()
                while len(buf) < n:
                    chunk = inp.read(n - len(buf))
                    if not chunk:
                        break
                    buf.extend(chunk)
                audio = np.frombuffer(buf, dtype=np.int16).astype(np.float32) / 32768.0
                buf.clear()
                try:
                    segs, _ = model.transcribe(audio, beam_size=1, language=lang, vad_filter=False, condition_on_previous_text=False, without_timestamps=True)
                    txt = " ".join(s.text.strip() for s in segs if s.text).strip()
                    sys.stdout.write(json.dumps({"text": txt}) + "\n")
                except Exception as e:
                    sys.stdout.write(json.dumps({"error": str(e)}) + "\n")
                sys.stdout.flush()
            """;

        try
        {
            var psi = new ProcessStartInfo(pythonExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(workerScript);
            psi.ArgumentList.Add(modelName);
            psi.Environment["CUDA_VISIBLE_DEVICES"] = "-1";
            psi.Environment["HF_HUB_OFFLINE"] = "1";

            var proc = new Process { StartInfo = psi };
            proc.Start();
            _fasterJob = EngineProcess.SetLifetime(proc);
            proc.BeginErrorReadLine();

            Task<string?> readReady = proc.StandardOutput.ReadLineAsync();
            Task done = Task.WhenAny(readReady, Task.Delay(30000)).GetAwaiter().GetResult();
            string? readyLine = ReferenceEquals(done, readReady) ? readReady.GetAwaiter().GetResult() : null;
            if (string.IsNullOrWhiteSpace(readyLine) || !readyLine.Contains("\"ready\""))
            {
                try { if (!proc.HasExited) proc.Kill(true); } catch { }
                proc.Dispose();
                _fasterWhisperUnavailable = true;
                return false;
            }
            _fasterWhisperUnavailable = false;
            _fasterWorker = proc;
            _activeFasterModel = modelName;
            return true;
        }
        catch
        {
            _fasterWhisperUnavailable = true;
            return false;
        }
    }

    private void StopFasterWhisperWorker()
    {
        _fasterJob?.Dispose();
        _fasterJob = null;
        if (_fasterWorker is { } proc)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            proc.Dispose();
            _fasterWorker = null;
            _activeFasterModel = null;
        }
    }

    private string? FindFasterWhisperPython(string? preferredModel, out string? resolvedModel)
    {
        resolvedModel = HasCachedFasterWhisperModel(preferredModel);
        if (resolvedModel is null) return null;
        if (_fasterWhisperProbed)
            return _fasterWhisperPythonExe;

        _fasterWhisperProbed = true;
        string[] candidates =
        [
            "python",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python314", "python.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python313", "python.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python312", "python.exe"),
        ];
        const string probeArgs = "-c \"import importlib.util, sys; sys.exit(0 if importlib.util.find_spec('faster_whisper') and importlib.util.find_spec('numpy') else 1)\"";
        foreach (string exe in candidates)
        {
            if (exe != "python" && !File.Exists(exe)) continue;
            try
            {
                using var probe = Process.Start(new ProcessStartInfo(exe, probeArgs)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                });
                if (probe is not null && probe.WaitForExit(5000) && probe.ExitCode == 0)
                {
                    _fasterWhisperPythonExe = exe;
                    _fasterWhisperModel = resolvedModel;
                    return exe;
                }
            }
            catch { }
        }
        return null;
    }

    private void StopWhisperWorker()
    {
        _whisperJob?.Dispose();
        _whisperJob = null;
        if (_whisperWorker is { } proc)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            proc.Dispose();
            _whisperWorker = null;
            _activeWhisperModel = null;
        }
    }

    private static async Task<string> RecognizeWithWinRtAsync(Action<string>? onInterimTranscript, CancellationToken cancellation)
    {
        try
        {
            using var recognizer = new SpeechRecognizer();
            await recognizer.CompileConstraintsAsync().AsTask(cancellation).ConfigureAwait(false);
            if (onInterimTranscript is not null)
            {
                recognizer.HypothesisGenerated += (_, args) =>
                {
                    string h = args.Hypothesis?.Text ?? "";
                    if (!string.IsNullOrWhiteSpace(h)) onInterimTranscript(h);
                };
            }
            var result = await recognizer.RecognizeAsync().AsTask(cancellation).ConfigureAwait(false);
            return result?.Text?.Trim() ?? "";
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80045509) ||
                                      ex.Message.Contains("privacy policy", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Windows Online Speech Recognition is turned off (Settings → Privacy & security → Speech), and no local Whisper runtime was found.");
        }
        catch (Exception ex) when (ex.Message.Contains("privacy policy", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Windows Online Speech Recognition is turned off (Settings → Privacy & security → Speech), and no local Whisper runtime was found.");
        }
    }

    private string? FindCachedWhisperPython(out string? preferredCachedModel)
    {
        if (_pythonProbed && _cachedPythonExe is not null)
        {
            preferredCachedModel = _cachedWhisperModel;
            return _cachedPythonExe;
        }
        preferredCachedModel = null;
        if (!HasCachedWhisperModelFile(out preferredCachedModel) || preferredCachedModel is null)
            return null;

        _pythonProbed = true;
        string[] candidates =
        [
            "python",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python314", "python.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python313", "python.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python312", "python.exe"),
        ];
        // Fast metadata-only check (~76 ms) instead of importing PyTorch (~6.1s cold!), which previously timed out at 4s!
        const string probeArgs = "-c \"import importlib.util, sys; sys.exit(0 if importlib.util.find_spec('whisper') and importlib.util.find_spec('numpy') else 1)\"";
        foreach (string exe in candidates)
        {
            if (exe != "python" && !File.Exists(exe)) continue;
            try
            {
                using var probe = Process.Start(new ProcessStartInfo(exe, probeArgs)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                });
                if (probe is not null && probe.WaitForExit(5000) && probe.ExitCode == 0)
                {
                    _cachedWhisperModel = preferredCachedModel;
                    _cachedPythonExe = exe;
                    return exe;
                }
            }
            catch { }
        }
        return null;
    }

    private static double ComputeRms(byte[] buffer, int length)
    {
        int samples = length / 2;
        if (samples == 0) return 0;
        double sumSq = 0;
        for (int i = 0; i + 1 < length; i += 2)
        {
            short sample = BitConverter.ToInt16(buffer, i);
            double norm = sample / 32768.0;
            sumSq += norm * norm;
        }
        return Math.Sqrt(sumSq / samples);
    }

    public static async Task<string> CleanDictationAsync(
        InferenceEngine engine,
        ModelSlot model,
        bool cpuOnly,
        string rawText,
        string appContext,
        CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return "";
        string sys = "Clean up dictation punctuation, capitalization, and obvious filler words (um, uh). Preserve the speaker's exact meaning and technical terms. Match formatting for the active app. Return ONLY the cleaned text with no quotes or preamble.";
        string prompt = $"Active app: {appContext}\nDictated speech:\n{rawText}";
        try
        {
            string cleaned = await engine.CompleteQuickTextAsync(model, sys, prompt, cpuOnly, 400, 0.1, _ => { }, cancellation)
                .ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(cleaned) ? rawText.Trim() : cleaned.Trim();
        }
        catch
        {
            return rawText.Trim();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopSpeaking();
        FinishCapture();
        StopNativeSttServer();
        StopParakeetWorker();
        StopFasterWhisperWorker();
        StopWhisperWorker();
        _workerLock.Dispose();
    }

    private delegate void WaveInProc(nint hwi, uint msg, nuint dwInstance, nint dwParam1, nint dwParam2);

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag, nChannels;
        public uint nSamplesPerSec, nAvgBytesPerSec;
        public ushort nBlockAlign, wBitsPerSample, cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public nint lpData;
        public uint dwBufferLength, dwBytesRecorded;
        public nuint dwUser;
        public uint dwFlags, dwLoops;
        public nint lpNext, reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WAVEINCAPSW
    {
        public ushort wMid, wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels, wReserved1;
    }

    [DllImport("winmm.dll")] private static extern uint waveInGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] private static extern int waveInGetDevCaps(uint uDeviceID, out WAVEINCAPSW pwic, uint cbwic);
    [DllImport("winmm.dll")] private static extern int waveInOpen(out nint phwi, uint uDeviceID, ref WAVEFORMATEX pwfx, WaveInProc dwCallback, nuint dwInstance, uint fdwOpen);
    [DllImport("winmm.dll")] private static extern int waveInPrepareHeader(nint hwi, nint pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern int waveInUnprepareHeader(nint hwi, nint pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern int waveInAddBuffer(nint hwi, nint pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern int waveInStart(nint hwi);
    [DllImport("winmm.dll")] private static extern int waveInStop(nint hwi);
    [DllImport("winmm.dll")] private static extern int waveInReset(nint hwi);
    [DllImport("winmm.dll")] private static extern int waveInClose(nint hwi);
    [DllImport("winmm.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PlaySound(nint pszSound, nint hmod, uint fdwSound);
}
