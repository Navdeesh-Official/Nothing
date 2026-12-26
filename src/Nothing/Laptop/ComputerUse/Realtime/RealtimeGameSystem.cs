using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Nothing.ComputerUse;

internal enum RpsMove { None, Rock, Paper, Scissors }

internal enum RpsOutcome { Unknown, PlayerAWin, PlayerBWin, Tie }

internal enum RealtimeMode { RpsVsAi, RpsReferee, WatchCamera, WatchScreen }

internal sealed record RealtimeGameSpec(
    RealtimeMode Mode,
    string Title,
    string PlayerAName,
    string PlayerBName,
    int? TargetWins = null,
    string? WatchPrompt = null,
    bool PreferCameraAppWindow = true);

internal sealed record RpsVisionReading(
    RpsMove PlayerA,
    RpsMove PlayerB,
    double Confidence,
    string Note,
    string Source);

internal sealed record RealtimeWatchReading(
    bool Changed,
    int CountDelta,
    string Label,
    bool ShouldReset);

/// <summary>
/// Pure, deterministic game logic and natural-language intent parsing for Skydive-style
/// real-time interactive camera/screen games (Rock-Paper-Scissors vs AI, 2-player Referee,
/// and live camera/screen counters &amp; watchers).
/// </summary>
internal static partial class RpsEngine
{
    public static readonly JsonElement RpsClassificationSchema = Artifacts.ReadSchema("""
    {
      "type": "object",
      "properties": {
        "p1": { "type": "string", "enum": ["rock", "paper", "scissors", "none"] },
        "p2": { "type": "string", "enum": ["rock", "paper", "scissors", "none"] },
        "confidence": { "type": "number" },
        "note": { "type": "string" }
      },
      "required": ["p1", "p2"],
      "additionalProperties": false
    }
    """);

    public static readonly JsonElement WatchSchema = Artifacts.ReadSchema("""
    {
      "type": "object",
      "properties": {
        "changed": { "type": "boolean" },
        "count_delta": { "type": "integer" },
        "label": { "type": "string" },
        "reset": { "type": "boolean" }
      },
      "required": ["changed", "count_delta", "label"],
      "additionalProperties": false
    }
    """);

    public static RpsMove ParseMove(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return RpsMove.None;
        string s = raw.Trim().ToLowerInvariant().Trim('.', '!', '?', ',', '"', '\'');
        if (s is "rock" or "stone" or "fist" or "closed fist" or "r") return RpsMove.Rock;
        if (s is "paper" or "palm" or "open hand" or "open palm" or "flat hand" or "p") return RpsMove.Paper;
        if (s is "scissors" or "scissor" or "peace" or "peace sign" or "victory" or "v" or "s") return RpsMove.Scissors;
        if (Regex.IsMatch(s, @"\b(?:rock|stone|fist)\b")) return RpsMove.Rock;
        if (Regex.IsMatch(s, @"\b(?:paper|open\s+palm|open\s+hand)\b")) return RpsMove.Paper;
        if (Regex.IsMatch(s, @"\b(?:scissors?|peace\s+sign)\b")) return RpsMove.Scissors;
        return RpsMove.None;
    }

    public static RpsOutcome Evaluate(RpsMove playerA, RpsMove playerB)
    {
        if (playerA == RpsMove.None || playerB == RpsMove.None) return RpsOutcome.Unknown;
        if (playerA == playerB) return RpsOutcome.Tie;
        return (playerA, playerB) switch
        {
            (RpsMove.Rock, RpsMove.Scissors) => RpsOutcome.PlayerAWin,
            (RpsMove.Paper, RpsMove.Rock) => RpsOutcome.PlayerAWin,
            (RpsMove.Scissors, RpsMove.Paper) => RpsOutcome.PlayerAWin,
            _ => RpsOutcome.PlayerBWin,
        };
    }

    public static RpsMove PickAiMove(Random? rng = null) =>
        (rng ?? Random.Shared).Next(3) switch
        {
            0 => RpsMove.Rock,
            1 => RpsMove.Paper,
            _ => RpsMove.Scissors,
        };

    public static string FormatMove(RpsMove m) => m switch
    {
        RpsMove.Rock => "✊ Rock",
        RpsMove.Paper => "✋ Paper",
        RpsMove.Scissors => "✌ Scissors",
        _ => "—",
    };

    public static string FormatShortMove(RpsMove m) => m switch
    {
        RpsMove.Rock => "Rock",
        RpsMove.Paper => "Paper",
        RpsMove.Scissors => "Scissors",
        _ => "?",
    };

    public static bool TryParseStartCommand(string prompt, out RealtimeGameSpec? spec)
    {
        spec = null;
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        string trimmed = prompt.Trim();
        string low = trimmed.ToLowerInvariant().TrimEnd('.', '!', '?');

        // Reject questions about rules, web searches, or opening browser game websites.
        if (Regex.IsMatch(low, @"^(?:what|how|why|who|explain|tell\s+me\s+(?:about|the\s+rules)|rules\s+of|search|google|look\s+up)\b"))
            return false;
        if (low.Contains("website") || low.Contains("youtube") || low.Contains("online game") || low.Contains("video of"))
            return false;

        // 1. Rock-Paper-Scissors (vs AI or 2-player Referee)
        bool mentionsRps = low.Contains("rock paper scissors") ||
                           low.Contains("rock, paper, scissors") ||
                           low.Contains("rock-paper-scissors") ||
                           Regex.IsMatch(low, @"\brps\b");
        if (mentionsRps)
        {
            bool wantsStart = Regex.IsMatch(low, @"\b(?:play|start|let'?s\s+play|referee|ref|judge|host|track|score|scorecard|scoreboard|keep\s+score|watch)\b") ||
                              low is "rock paper scissors" or "rock, paper, scissors" or "rock-paper-scissors" or "rps";
            if (!wantsStart) return false;

            int? targetWins = ParseTargetWins(low);
            bool referee = Regex.IsMatch(low, @"\b(?:referee|ref|judge|two\s+player|2\s+player|between|versus|vs\.?|us\s+play|friends)\b") &&
                           !Regex.IsMatch(low, @"\b(?:with\s+me|against\s+me|vs\s+ai|against\s+ai|against\s+you|me\s+vs\s+you|you\s+and\s+me)\b");

            string pA = "You";
            string pB = "Nothing";
            Match namesMatch = BetweenNamesRegex().Match(trimmed);
            if (namesMatch.Success)
            {
                string n1 = CleanPlayerName(namesMatch.Groups["a"].Value);
                string n2 = CleanPlayerName(namesMatch.Groups["b"].Value);
                if (n1.Length >= 2 && n2.Length >= 2 &&
                    !n1.Equals("ai", StringComparison.OrdinalIgnoreCase) &&
                    !n2.Equals("ai", StringComparison.OrdinalIgnoreCase) &&
                    !n1.Equals("you", StringComparison.OrdinalIgnoreCase) &&
                    !n2.Equals("me", StringComparison.OrdinalIgnoreCase))
                {
                    referee = true;
                    pA = n1;
                    pB = n2;
                }
            }
            else if (referee)
            {
                pA = "Player 1";
                pB = "Player 2";
            }

            spec = new RealtimeGameSpec(
                Mode: referee ? RealtimeMode.RpsReferee : RealtimeMode.RpsVsAi,
                Title: "Rock · Paper · Scissors",
                PlayerAName: pA,
                PlayerBName: pB,
                TargetWins: targetWins,
                PreferCameraAppWindow: !low.Contains("direct webcam"));
            return true;
        }

        // 2. Real-time camera / screen watch & live counter ("watch my camera and count pushups")
        Match watchCam = WatchCameraRegex().Match(trimmed);
        if (watchCam.Success)
        {
            string task = watchCam.Groups["task"].Value.Trim().Trim('.', '!', '?');
            if (task.Length >= 3)
            {
                string label = ExtractCounterTitle(task, "Live Camera Watch");
                spec = new RealtimeGameSpec(
                    Mode: RealtimeMode.WatchCamera,
                    Title: label,
                    PlayerAName: "Count",
                    PlayerBName: "",
                    WatchPrompt: task,
                    PreferCameraAppWindow: true);
                return true;
            }
        }

        Match watchScreen = WatchScreenRegex().Match(trimmed);
        if (watchScreen.Success)
        {
            string task = watchScreen.Groups["task"].Value.Trim().Trim('.', '!', '?');
            if (task.Length >= 3)
            {
                string label = ExtractCounterTitle(task, "Live Watch");
                spec = new RealtimeGameSpec(
                    Mode: RealtimeMode.WatchScreen,
                    Title: label,
                    PlayerAName: "Count",
                    PlayerBName: "",
                    WatchPrompt: task,
                    PreferCameraAppWindow: false);
                return true;
            }
        }

        return false;
    }

    public static bool TryParseInGameCommand(string prompt, bool isRpsActive, out string kind, out RpsMove move)
    {
        kind = "";
        move = RpsMove.None;
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        string low = prompt.Trim().ToLowerInvariant().TrimEnd('.', '!', '?', ',');

        if (low is "stop game" or "stop playing" or "end game" or "quit game" or "exit game" or "stop rps" or
            "end rps" or "stop referee" or "stop watching" or "stop camera watch" or "done playing" or "stop the game" or "end the game")
        {
            kind = "stop";
            return true;
        }
        if (low is "reset score" or "reset scoreboard" or "reset game" or "start over" or "new game" or "zero out")
        {
            kind = "reset";
            return true;
        }
        if (low is "pause game" or "pause round" or "pause" or "hold on")
        {
            kind = "pause";
            return true;
        }
        if (low is "resume game" or "resume" or "unpause" or "continue game")
        {
            kind = "resume";
            return true;
        }
        if (low is "next round" or "next" or "play again" or "again" or "another round" or "rematch" or "go again" or "shoot" or "go")
        {
            kind = "next";
            return true;
        }
        if (!isRpsActive) return false;

        if (low is "i won" or "point for me" or "plus one for me" or "+1 for me" or "my point" or "score me")
        {
            kind = "inc_a";
            return true;
        }
        if (low is "you won" or "point for you" or "plus one for you" or "+1 for you" or "your point")
        {
            kind = "inc_b";
            return true;
        }

        Match threw = Regex.Match(low, @"^(?:i\s+(?:threw|played|picked|chose|have|got)\s+|my\s+move\s+is\s+)?(rock|paper|scissors|scissor|stone|fist|palm)$");
        if (threw.Success)
        {
            RpsMove parsed = ParseMove(threw.Groups[1].Value);
            if (parsed != RpsMove.None)
            {
                kind = "manual_move";
                move = parsed;
                return true;
            }
        }
        return false;
    }

    private static int? ParseTargetWins(string low)
    {
        Match firstTo = Regex.Match(low, @"\bfirst\s+to\s+(\d{1,2})\b");
        if (firstTo.Success && int.TryParse(firstTo.Groups[1].Value, out int n) && n is >= 1 and <= 21)
            return n;
        Match bestOf = Regex.Match(low, @"\bbest\s+of\s+(\d{1,2})\b");
        if (bestOf.Success && int.TryParse(bestOf.Groups[1].Value, out int bo) && bo is >= 1 and <= 21)
            return (bo / 2) + 1;
        return null;
    }

    private static string ExtractCounterTitle(string task, string fallback)
    {
        Match m = Regex.Match(task, @"\b(?:count|track|tally)\s+(?:my\s+|the\s+)?([a-z0-9\s-]{2,26})", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            string t = m.Groups[1].Value.Trim();
            t = Regex.Replace(t, @"\s+(?:in|on|with|and|for)\b.*$", "", RegexOptions.IgnoreCase).Trim();
            if (t.Length >= 2)
                return char.ToUpperInvariant(t[0]) + t[1..];
        }
        return fallback;
    }

    private static string CleanPlayerName(string raw)
    {
        string s = raw.Trim().Trim('.', ',', '!', '?', '"', '\'');
        if (s.Length == 0) return "";
        return char.ToUpperInvariant(s[0]) + s[1..];
    }

    public static RpsVisionReading ParseVisionResponse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new(RpsMove.None, RpsMove.None, 0, "", "vision");
        string json = ComputerUseSchema.ExtractFirstJsonObject(raw) ?? raw;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            RpsMove p1 = ParseMove(ComputerUseJson.GetString(root, "p1"));
            RpsMove p2 = ParseMove(ComputerUseJson.GetString(root, "p2"));
            double conf = root.TryGetProperty("confidence", out var cEl) && cEl.ValueKind == JsonValueKind.Number && cEl.TryGetDouble(out double cv)
                ? Math.Clamp(cv, 0, 1) : (p1 != RpsMove.None ? 0.85 : 0.0);
            string note = ComputerUseJson.GetString(root, "note") ?? "";
            return new(p1, p2, conf, note, "vision");
        }
        catch
        {
            return new(ParseMove(raw), RpsMove.None, 0.5, "", "vision-text");
        }
    }

    public static RealtimeWatchReading ParseWatchResponse(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new(false, 0, "", false);
        string json = ComputerUseSchema.ExtractFirstJsonObject(raw) ?? raw;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            bool changed = ComputerUseJson.GetBool(root, "changed");
            int delta = ComputerUseJson.GetInt(root, "count_delta") ?? 0;
            string label = (ComputerUseJson.GetString(root, "label") ?? "").Trim();
            bool reset = ComputerUseJson.GetBool(root, "reset");
            return new(changed, Math.Clamp(delta, -50, 50), label, reset);
        }
        catch
        {
            return new(true, 0, raw.Trim().ReplaceLineEndings(" "), false);
        }
    }

    [GeneratedRegex(@"\b(?:between|for)\s+(?<a>[a-z]{2,16})\s+(?:and|vs\.?|versus)\s+(?<b>[a-z]{2,16})\b", RegexOptions.IgnoreCase)]
    private static partial Regex BetweenNamesRegex();

    [GeneratedRegex(@"^(?:please\s+|can you\s+|could you\s+)?(?:watch|monitor|use)\s+(?:my\s+|the\s+)?(?:web)?cam(?:era)?\s+(?:and|to)\s+(?<task>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex WatchCameraRegex();

    [GeneratedRegex(@"^(?:please\s+|can you\s+|could you\s+)?(?:watch|monitor)\s+(?:my\s+|the\s+|this\s+)?(?:screen|window|video|feed)\s+(?:and|to)\s+(?<task>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex WatchScreenRegex();
}

/// <summary>
/// RAM-only persistent OpenCV webcam worker managed by a Windows Job Object so python.exe
/// never leaks or leaves the camera locked. Captures live frames in ~25–55 ms with zero disk writes
/// and includes a lightweight local skin/convexity-defect hand-shape fallback for offline RPS.
/// </summary>
internal sealed class PersistentWebcamWorker : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _proc;
    private SafeFileHandle? _job;
    private bool _started;
    private bool _disposed;
    private string? _lastError;

    public bool IsRunning => _started && (_native is not null || _proc is { HasExited: false });
    public string? LastError => _lastError;

    private NativeCamera? _native;

    private const string WorkerScript = """
        import sys, os, json, struct, math
        import numpy as np
        import cv2

        out = sys.stdout.buffer

        def send(meta, payload=b""):
            m = json.dumps(meta).encode("utf-8")
            out.write(struct.pack("<ii", len(m), len(payload)))
            out.write(m)
            if payload:
                out.write(payload)
            out.flush()

        def classify_hand_roi(bgr):
            if bgr is None or bgr.size == 0:
                return "none"
            h, w = bgr.shape[:2]
            if w < 40 or h < 40:
                return "none"
            ycrcb = cv2.cvtColor(bgr, cv2.COLOR_BGR2YCrCb)
            mask = cv2.inRange(ycrcb, np.array([0, 133, 77]), np.array([255, 173, 127]))
            kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (5, 5))
            mask = cv2.morphologyEx(mask, cv2.MORPH_OPEN, kernel, iterations=1)
            mask = cv2.morphologyEx(mask, cv2.MORPH_CLOSE, kernel, iterations=2)
            contours, _ = cv2.findContours(mask, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
            if not contours:
                return "none"
            c = max(contours, key=cv2.contourArea)
            area = cv2.contourArea(c)
            if area < (w * h) * 0.04:
                return "none"
            hull = cv2.convexHull(c)
            hull_area = cv2.contourArea(hull)
            if hull_area <= 1.0:
                return "none"
            solidity = float(area) / float(hull_area)
            hull_idx = cv2.convexHull(c, returnPoints=False)
            defects_count = 0
            if hull_idx is not None and len(hull_idx) > 3:
                try:
                    defects = cv2.convexityDefects(c, hull_idx)
                    if defects is not None:
                        for i in range(defects.shape[0]):
                            s, e, f, d = defects[i, 0]
                            start = tuple(c[s][0])
                            end = tuple(c[e][0])
                            far = tuple(c[f][0])
                            a = math.dist(end, start)
                            b = math.dist(far, start)
                            cc = math.dist(end, far)
                            if b * cc == 0:
                                continue
                            angle = math.degrees(math.acos(max(-1.0, min(1.0, (b*b + cc*cc - a*a) / (2*b*cc)))))
                            if angle <= 88 and d > 1600:
                                defects_count += 1
                except Exception:
                    pass
            if defects_count >= 3:
                return "paper"
            if defects_count == 1:
                return "scissors"
            if defects_count == 0 and solidity > 0.78:
                return "rock"
            if solidity > 0.84:
                return "rock"
            return "paper" if solidity < 0.72 else "scissors"

        cap = cv2.VideoCapture(0, cv2.CAP_DSHOW)
        if not cap or not cap.isOpened():
            if cap:
                cap.release()
            cap = cv2.VideoCapture(0)
        if not cap or not cap.isOpened():
            send({"ready": False, "error": "No webcam detected or camera is already in use by another app."})
            sys.exit(0)

        try:
            cap.set(cv2.CAP_PROP_BUFFERSIZE, 1)
            w0, h0 = 0, 0
            for _ in range(4):
                ok, fr = cap.read()
                if ok and fr is not None and fr.size > 0:
                    h0, w0 = fr.shape[:2]
            send({"ready": True, "width": w0, "height": h0})

            for line in sys.stdin:
                line = line.strip()
                if not line:
                    continue
                try:
                    req = json.loads(line)
                except Exception:
                    continue
                cmd = req.get("cmd", "grab")
                if cmd == "quit":
                    send({"ok": True})
                    break
                max_dim = max(240, int(req.get("max_dim", 512)))
                quality = max(50, min(95, int(req.get("quality", 75))))
                two_player = bool(req.get("two_player", False))
                # Drain buffered stale frame and keep fresh live frame
                frame = None
                for _ in range(2):
                    ok, f = cap.read()
                    if ok and f is not None and f.size > 0:
                        frame = f
                if frame is None:
                    send({"ok": False, "error": "Empty camera frame."})
                    continue
                h, w = frame.shape[:2]
                if max(h, w) > max_dim:
                    scale = max_dim / float(max(h, w))
                    frame = cv2.resize(frame, (max(1, int(round(w * scale))), max(1, int(round(h * scale)))), interpolation=cv2.INTER_AREA)
                meta = {"ok": True}
                if cmd == "detect_rps":
                    fh, fw = frame.shape[:2]
                    if two_player:
                        meta["p1"] = classify_hand_roi(frame[:, :fw // 2])
                        meta["p2"] = classify_hand_roi(frame[:, fw // 2:])
                    else:
                        meta["p1"] = classify_hand_roi(frame)
                        meta["p2"] = "none"
                ok_enc, buf = cv2.imencode(".jpg", frame, [int(cv2.IMWRITE_JPEG_QUALITY), quality])
                if not ok_enc:
                    send({"ok": False, "error": "JPEG encode failed."})
                    continue
                send(meta, buf.tobytes())
        finally:
            cap.release()
        """;

    public async Task<bool> StartAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return false;
            if (IsRunning) return true;
            StopInternal();

            string? py = FindPythonWithCv2();
            if (py is null)
            {
                var camera = new NativeCamera();
                using var cameraTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cameraTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                try { await camera.StartAsync(cameraTimeout.Token).ConfigureAwait(false); }
                catch (Exception error)
                {
                    await camera.DisposeAsync().ConfigureAwait(false);
                    _lastError = NativeCamera.Explain(error);
                    return false;
                }
                _native = camera;
                _started = true;
                _lastError = null;
                return true;
            }

            var psi = new ProcessStartInfo(py)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(WorkerScript);

            var proc = new Process { StartInfo = psi };
            proc.Start();
            _job = EngineProcess.SetLifetime(proc);
            proc.BeginErrorReadLine();
            _proc = proc;

            using var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            initCts.CancelAfter(TimeSpan.FromSeconds(7));
            var (meta, _) = await ReadPacketAsync(proc.StandardOutput.BaseStream, initCts.Token).ConfigureAwait(false);
            if (meta is null || !meta.Value.TryGetProperty("ready", out var rEl) || !rEl.GetBoolean())
            {
                _lastError = meta.HasValue && meta.Value.TryGetProperty("error", out var eEl) ? eEl.GetString() : "Webcam unavailable.";
                StopInternal();
                return false;
            }
            _started = true;
            _lastError = null;
            return true;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            StopInternal();
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(byte[]? Jpeg, RpsMove FallbackA, RpsMove FallbackB, string? Error)> GrabFrameAsync(
        bool detectRps, bool twoPlayer, int maxDim = 512, int quality = 76, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_native is { } camera)
            {
                using var frameTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                frameTimeout.CancelAfter(TimeSpan.FromSeconds(4));
                return (await camera.GrabAsync(maxDim, jpeg: true, frameTimeout.Token).ConfigureAwait(false), RpsMove.None, RpsMove.None, null);
            }
            if (_proc is not { HasExited: false } proc || !_started)
                return (null, RpsMove.None, RpsMove.None, _lastError ?? "Webcam worker not running.");

            string cmdJson = JsonSerializer.Serialize(new
            {
                cmd = detectRps ? "detect_rps" : "grab",
                two_player = twoPlayer,
                max_dim = maxDim,
                quality,
            }) + "\n";
            await proc.StandardInput.WriteAsync(cmdJson.AsMemory(), ct).ConfigureAwait(false);
            await proc.StandardInput.FlushAsync(ct).ConfigureAwait(false);

            using var grabCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            grabCts.CancelAfter(TimeSpan.FromSeconds(4));
            var (meta, payload) = await ReadPacketAsync(proc.StandardOutput.BaseStream, grabCts.Token).ConfigureAwait(false);
            if (meta is null || !meta.Value.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
            {
                string err = meta.HasValue && meta.Value.TryGetProperty("error", out var eEl) ? (eEl.GetString() ?? "Frame capture failed.") : "Camera stream ended.";
                return (null, RpsMove.None, RpsMove.None, err);
            }
            RpsMove p1 = meta.Value.TryGetProperty("p1", out var p1El) ? RpsEngine.ParseMove(p1El.GetString()) : RpsMove.None;
            RpsMove p2 = meta.Value.TryGetProperty("p2", out var p2El) ? RpsEngine.ParseMove(p2El.GetString()) : RpsMove.None;
            return (payload, p1, p2, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, RpsMove.None, RpsMove.None, "Camera frame timed out.");
        }
        catch (Exception ex)
        {
            StopInternal();
            return (null, RpsMove.None, RpsMove.None, ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Stop()
    {
        if (!_gate.Wait(300)) { StopInternal(); return; }
        try { StopInternal(); }
        finally { _gate.Release(); }
    }

    private void StopInternal()
    {
        _started = false;
        if (Interlocked.Exchange(ref _native, null) is { } camera) _ = Task.Run(() => camera.DisposeAsync().AsTask());
        Process? p = Interlocked.Exchange(ref _proc, null);
        if (p is not null)
        {
            try
            {
                if (!p.HasExited)
                {
                    p.StandardInput.WriteLine("{\"cmd\":\"quit\"}");
                    p.StandardInput.Flush();
                    if (!p.WaitForExit(350)) p.Kill(true);
                }
            }
            catch { try { p.Kill(true); } catch { } }
            finally { p.Dispose(); }
        }
        _job?.Dispose();
        _job = null;
    }

    private static async Task<(JsonElement? Meta, byte[]? Payload)> ReadPacketAsync(Stream s, CancellationToken ct)
    {
        byte[] hdr = new byte[8];
        if (!await ReadExactAsync(s, hdr, 8, ct).ConfigureAwait(false)) return (null, null);
        int metaLen = BitConverter.ToInt32(hdr, 0);
        int payLen = BitConverter.ToInt32(hdr, 4);
        if (metaLen <= 0 || metaLen > 128 * 1024 || payLen < 0 || payLen > 8 * 1024 * 1024)
            return (null, null);
        byte[] metaBytes = new byte[metaLen];
        if (!await ReadExactAsync(s, metaBytes, metaLen, ct).ConfigureAwait(false)) return (null, null);
        byte[]? payload = null;
        if (payLen > 0)
        {
            payload = new byte[payLen];
            if (!await ReadExactAsync(s, payload, payLen, ct).ConfigureAwait(false)) return (null, null);
        }
        using var doc = JsonDocument.Parse(metaBytes);
        return (doc.RootElement.Clone(), payload);
    }

    private static async Task<bool> ReadExactAsync(Stream s, byte[] buf, int count, CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(read, count - read), ct).ConfigureAwait(false);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private static string? FindPythonWithCv2()
    {
        string[] candidates =
        [
            "python",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python314", "python.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python313", "python.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python312", "python.exe"),
        ];
        foreach (string exe in candidates)
        {
            if (exe != "python" && !File.Exists(exe)) continue;
            try
            {
                using var p = Process.Start(new ProcessStartInfo(exe, "-c \"import cv2, numpy\"")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
                if (p is not null && p.WaitForExit(2500) && p.ExitCode == 0)
                    return exe;
            }
            catch { }
        }
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _gate.Dispose();
    }
}

/// <summary>
/// Orchestrates Skydive-grade real-time interactive vision sessions (Rock-Paper-Scissors vs AI,
/// 2-player live camera referee, and real-time diff-gated camera/screen counters &amp; watchers).
/// Displays a permanent, manually-removable Scoreboard + live countdown &amp; floating player move badges.
/// </summary>
internal sealed class RealtimeSessionController : IDisposable
{
    private const string ScoreboardId = "LIVE_SCORE";
    private const string StageId = "LIVE_STAGE";
    private const string TagAId = "LIVE_TAG_A";
    private const string TagBId = "LIVE_TAG_B";

    private static readonly ImageCodecInfo? JpegCodec =
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.MimeType == "image/jpeg");

    private readonly LabelOverlayManager _labels;
    private readonly ScreenCaptureEngine _capture;
    private readonly InferenceEngine _engine;
    private readonly Func<string, (ModelSlot? Primary, ModelSlot? Vocaela)> _resolveModels;
    private readonly Func<ModelSlot?> _getVisionModel;
    private readonly Func<bool> _getCpuOnly;
    private readonly Func<ComputerUseSettings> _getSettings;
    private readonly LocalVoiceEngine? _voice;
    private readonly Action<HudStatusUpdate> _onStatus;
    private readonly Action<string, string>? _logHistory;
    private readonly PersistentWebcamWorker _webcam = new();

    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private RealtimeGameSpec? _activeSpec;
    private nint _sourceHwnd;
    private bool _usingCameraWindow;
    private volatile bool _isPaused;
    private volatile RpsMove _pendingManualMove = RpsMove.None;
    private ManualResetEventSlim _nextRoundSignal = new(false);
    private int _scoreA;
    private int _scoreB;
    private int _round = 1;
    private string _statusText = "";
    private bool _disposed;

    // Testable seams for end-to-end deterministic unit tests (null in production).
    internal Func<RealtimeGameSpec, byte[], RpsMove, RpsMove, CancellationToken, Task<RpsVisionReading>>? VisionClassifierOverride { get; set; }
    internal Func<CancellationToken, Task<(byte[]? Jpeg, RpsMove FallbackA, RpsMove FallbackB, string? Error)>>? FrameGrabberOverride { get; set; }
    internal int CountdownStepMs { get; set; } = 600;
    internal int PostRoundHoldMs { get; set; } = 2200;

    public bool IsActive { get { lock (_lock) return _cts is { IsCancellationRequested: false }; } }
    public RealtimeMode? ActiveMode { get { lock (_lock) return _activeSpec?.Mode; } }
    public (int ScoreA, int ScoreB, int Round) CurrentScore { get { lock (_lock) return (_scoreA, _scoreB, _round); } }
    public bool OwnsScoreboard(string id) => string.Equals(id, ScoreboardId, StringComparison.OrdinalIgnoreCase);

    public RealtimeSessionController(
        LabelOverlayManager labels,
        ScreenCaptureEngine capture,
        InferenceEngine engine,
        Func<string, (ModelSlot? Primary, ModelSlot? Vocaela)> resolveModels,
        Func<ModelSlot?> getVisionModel,
        Func<bool> getCpuOnly,
        Func<ComputerUseSettings> getSettings,
        LocalVoiceEngine? voice,
        Action<HudStatusUpdate> onStatus,
        Action<string, string>? logHistory = null)
    {
        _labels = labels;
        _capture = capture;
        _engine = engine;
        _resolveModels = resolveModels;
        _getVisionModel = getVisionModel;
        _getCpuOnly = getCpuOnly;
        _getSettings = getSettings;
        _voice = voice;
        _onStatus = onStatus;
        _logHistory = logHistory;
    }

    public async Task StartAsync(RealtimeGameSpec spec, nint targetHwnd = 0)
    {
        if (_disposed) return;
        Stop(dismissScoreboard: false);

        CancellationTokenSource cts;
        lock (_lock)
        {
            _activeSpec = spec;
            _scoreA = 0;
            _scoreB = 0;
            _round = 1;
            _statusText = spec.Mode is RealtimeMode.RpsVsAi or RealtimeMode.RpsReferee
                ? "Starting camera…"
                : "Watching live…";
            _isPaused = false;
            _pendingManualMove = RpsMove.None;
            _nextRoundSignal.Reset();
            _cts = cts = new CancellationTokenSource();
        }

        // Prefer an open Camera app window (Windows Camera / Photo Booth / etc.) so we never fight the app for the webcam lock!
        nint camWin = spec.PreferCameraAppWindow ? FindOpenCameraWindow(targetHwnd) : 0;
        if (spec.Mode == RealtimeMode.WatchScreen)
        {
            _sourceHwnd = targetHwnd != 0 && ElementRefTable.IsWindowAlive(targetHwnd) ? targetHwnd : OsFastPath.FindTopExternalWindow();
            _usingCameraWindow = false;
        }
        else if (FrameGrabberOverride is not null)
        {
            _sourceHwnd = camWin != 0 ? camWin : targetHwnd;
            _usingCameraWindow = camWin != 0;
        }
        else if (camWin != 0)
        {
            _sourceHwnd = camWin;
            _usingCameraWindow = true;
        }
        else
        {
            _sourceHwnd = 0;
            _usingCameraWindow = false;
            _onStatus(new(HudState.Acting, spec.Title, "Opening webcam…", GroundingBadge: "LIVE"));
            bool started = await _webcam.StartAsync(cts.Token).ConfigureAwait(false);
            if (!started)
            {
                // Auto-fallback: check if a camera app grabbed the webcam right before us
                nint fallbackCam = FindOpenCameraWindow(targetHwnd);
                if (fallbackCam != 0)
                {
                    _sourceHwnd = fallbackCam;
                    _usingCameraWindow = true;
                }
                else if (spec.Mode is RealtimeMode.RpsVsAi or RealtimeMode.RpsReferee)
                {
                    // Still allow smooth manual voice/text RPS play with live scorecard even when no camera exists!
                    _statusText = "No webcam — say rock, paper, or scissors!";
                }
                else
                {
                    string err = _webcam.LastError ?? "Could not open webcam.";
                    _labels.Say(err, labelId: StageId, style: "card", ttlSec: 6.0, targetHwnd: targetHwnd);
                    _onStatus(new(HudState.Error, "Camera unavailable", err, GroundingBadge: "CAM"));
                    Stop(dismissScoreboard: false);
                    return;
                }
            }
        }

        // Permanent Skydive-style scoreboard widget (stays on screen until user closes with X or says stop!)
        RenderScoreboard(spec, isSingleCounter: spec.Mode is RealtimeMode.WatchCamera or RealtimeMode.WatchScreen, allowRounds: spec.Mode is RealtimeMode.RpsVsAi or RealtimeMode.RpsReferee);

        _onStatus(new(HudState.Acting, spec.Title, _usingCameraWindow ? "Watching camera window" : "Live real-time mode", GroundingBadge: "LIVE"));

        _ = Task.Run(() => spec.Mode is RealtimeMode.RpsVsAi or RealtimeMode.RpsReferee
            ? RunRpsLoopAsync(spec, cts)
            : RunWatchLoopAsync(spec, cts), CancellationToken.None);
    }

    public bool TryHandleCommand(string prompt)
    {
        RealtimeGameSpec? spec;
        lock (_lock) spec = _activeSpec;
        if (!IsActive || spec is null) return false;

        bool isRps = spec.Mode is RealtimeMode.RpsVsAi or RealtimeMode.RpsReferee;
        if (!RpsEngine.TryParseInGameCommand(prompt, isRps, out string kind, out RpsMove move))
            return false;

        switch (kind)
        {
            case "stop":
                Stop(dismissScoreboard: false);
                _labels.Say("Game stopped — scorecard kept on screen.", labelId: StageId, style: "pill", ttlSec: 4.0);
                _onStatus(new(HudState.Ready, "Ready", "Game stopped"));
                return true;
            case "reset":
                ResetScore();
                return true;
            case "pause":
                TogglePause(forceState: true);
                return true;
            case "resume":
                TogglePause(forceState: false);
                return true;
            case "next":
                TriggerNextRound();
                return true;
            case "inc_a":
                BumpScore("a", +1);
                return true;
            case "inc_b":
                BumpScore("b", +1);
                return true;
            case "manual_move":
                _pendingManualMove = move;
                _nextRoundSignal.Set();
                return true;
            default:
                return false;
        }
    }

    public void TriggerNextRound()
    {
        lock (_lock) _isPaused = false;
        _nextRoundSignal.Set();
        if (_activeSpec is { } spec)
            RenderScoreboard(spec, spec.Mode is RealtimeMode.WatchCamera or RealtimeMode.WatchScreen, spec.Mode is RealtimeMode.RpsVsAi or RealtimeMode.RpsReferee);
    }

    public void TogglePause(bool? forceState = null)
    {
        bool next;
        lock (_lock)
        {
            next = forceState ?? !_isPaused;
            _isPaused = next;
            _statusText = next ? "Paused" : "Resuming…";
        }
        if (!next) _nextRoundSignal.Set();
        if (_activeSpec is { } spec)
            RenderScoreboard(spec, spec.Mode is RealtimeMode.WatchCamera or RealtimeMode.WatchScreen, spec.Mode is RealtimeMode.RpsVsAi or RealtimeMode.RpsReferee);
    }

    public void ResetScore()
    {
        RealtimeGameSpec? spec;
        lock (_lock)
        {
            spec = _activeSpec;
            _scoreA = 0;
            _scoreB = 0;
            _round = 1;
            _statusText = "Score reset — ready!";
            _isPaused = false;
        }
        _nextRoundSignal.Set();
        if (spec is not null)
            RenderScoreboard(spec, spec.Mode is RealtimeMode.WatchCamera or RealtimeMode.WatchScreen, spec.Mode is RealtimeMode.RpsVsAi or RealtimeMode.RpsReferee);
    }

    public void SyncScoreFromWidget(LiveLabelState updated)
    {
        lock (_lock)
        {
            _scoreA = updated.ScoreA;
            _scoreB = updated.ScoreB;
            _round = Math.Max(1, updated.Round);
        }
    }

    public void Stop(bool dismissScoreboard = false)
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            cts = _cts;
            _cts = null;
            _activeSpec = null;
            _isPaused = false;
        }
        try { cts?.Cancel(); } catch { }
        try { _nextRoundSignal.Set(); } catch { }
        _webcam.Stop();
        _labels.Dismiss(StageId, emitTranscript: false);
        _labels.Dismiss(TagAId, emitTranscript: false);
        _labels.Dismiss(TagBId, emitTranscript: false);
        if (dismissScoreboard)
            _labels.Dismiss(ScoreboardId, emitTranscript: false);
        try { cts?.Dispose(); } catch { }
    }

    private async Task RunRpsLoopAsync(RealtimeGameSpec spec, CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        bool twoPlayer = spec.Mode == RealtimeMode.RpsReferee;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_isPaused)
                {
                    await Task.Delay(120, ct).ConfigureAwait(false);
                    continue;
                }

                // 1. Fair pre-round reset & smooth Skydive countdown
                _pendingManualMove = RpsMove.None;
                _nextRoundSignal.Reset();
                _labels.Dismiss(TagAId, emitTranscript: false);
                _labels.Dismiss(TagBId, emitTranscript: false);

                string stageAnchor = ComputeStageAnchor();
                string[] steps = ["3", "2", "1", "SHOOT!"];
                for (int si = 0; si < steps.Length; si++)
                {
                    if (ct.IsCancellationRequested || _isPaused) break;
                    string sText = steps[si];
                    bool isShoot = si == steps.Length - 1;
                    _labels.Say(
                        sText,
                        labelId: StageId,
                        anchor: stageAnchor,
                        style: "banner",
                        colorHex: isShoot ? "#34C759" : "#F5F5F7",
                        scale: isShoot ? 1.85 : 2.1,
                        ttlSec: 4.0,
                        targetHwnd: _sourceHwnd,
                        emitTranscript: false);
                    if (_getSettings().EnableVoiceReply && _voice is not null && !isShoot)
                        _ = _voice.SpeakAsync(sText, ct);
                    int waitMs = isShoot ? Math.Max(80, CountdownStepMs / 3) : CountdownStepMs;
                    if (_pendingManualMove == RpsMove.None && waitMs > 0)
                        await Task.Delay(waitMs, ct).ConfigureAwait(false);
                }
                if (ct.IsCancellationRequested || _isPaused) continue;

                // 2. AI commits fairly BEFORE reading the player's hand!
                RpsMove aiMove = twoPlayer ? RpsMove.None : RpsEngine.PickAiMove();

                // 3. Classify live frame (camera app window OR persistent webcam OR manual voice override)
                RpsMove moveA = _pendingManualMove;
                RpsMove moveB = twoPlayer ? RpsMove.None : aiMove;
                string readingNote = "";

                if (moveA == RpsMove.None || twoPlayer)
                {
                    var (jpeg, fbA, fbB, grabErr) = await GrabCurrentFrameAsync(detectRps: true, twoPlayer: twoPlayer, maxDim: 480, ct).ConfigureAwait(false);
                    if (jpeg is { Length: > 0 })
                    {
                        RpsVisionReading reading = await ClassifyRpsFrameAsync(spec, jpeg, fbA, fbB, ct).ConfigureAwait(false);
                        if (moveA == RpsMove.None) moveA = reading.PlayerA;
                        if (twoPlayer) moveB = reading.PlayerB;
                        readingNote = reading.Note;
                    }
                    else if (!string.IsNullOrWhiteSpace(grabErr) && moveA == RpsMove.None)
                    {
                        _statusText = "Show hand or say rock/paper/scissors";
                        RenderScoreboard(spec, isSingleCounter: false, allowRounds: true);
                        await WaitForManualOrTimeoutAsync(2800, ct).ConfigureAwait(false);
                        if (_pendingManualMove != RpsMove.None)
                            moveA = _pendingManualMove;
                    }
                }
                if (ct.IsCancellationRequested) break;

                // 4. Handle unreadable round honestly (never guess a fake winner!)
                if (moveA == RpsMove.None || (twoPlayer && moveB == RpsMove.None))
                {
                    _statusText = twoPlayer ? "Didn't catch both hands — retrying!" : "Didn't catch your hand — hold steady!";
                    _labels.Say(_statusText, labelId: StageId, anchor: stageAnchor, style: "card", colorHex: "#FFC857", scale: 1.15, ttlSec: 3.5, targetHwnd: _sourceHwnd, emitTranscript: false);
                    RenderScoreboard(spec, isSingleCounter: false, allowRounds: true);
                    await WaitForManualOrTimeoutAsync(Math.Max(300, PostRoundHoldMs * 3 / 4), ct).ConfigureAwait(false);
                    continue;
                }

                // 5. Evaluate outcome & update permanent scoreboard + floating Skydive move tags!
                RpsOutcome outcome = RpsEngine.Evaluate(moveA, moveB);
                int curA, curB, curRound;
                lock (_lock)
                {
                    if (outcome == RpsOutcome.PlayerAWin) _scoreA++;
                    else if (outcome == RpsOutcome.PlayerBWin) _scoreB++;
                    curA = _scoreA;
                    curB = _scoreB;
                    curRound = _round;
                    _round++;
                    string winLine = outcome switch
                    {
                        RpsOutcome.PlayerAWin => $"{spec.PlayerAName} wins!",
                        RpsOutcome.PlayerBWin => $"{spec.PlayerBName} wins!",
                        _ => "Tie!",
                    };
                    _statusText = $"{RpsEngine.FormatMove(moveA)} vs {RpsEngine.FormatMove(moveB)} · {winLine}";
                }

                // Floating move badges over left/right of camera window (just like Skydive!)
                string leftAnchor = ComputePlayerTagAnchor(isLeft: true);
                string rightAnchor = ComputePlayerTagAnchor(isLeft: false);
                _labels.Say($"{spec.PlayerAName}: {RpsEngine.FormatMove(moveA)}", labelId: TagAId, anchor: leftAnchor, style: "pill",
                    colorHex: outcome == RpsOutcome.PlayerAWin ? "#34C759" : "#F5F5F7", scale: 1.15, ttlSec: 4.5, targetHwnd: _sourceHwnd, emitTranscript: false);
                _labels.Say($"{spec.PlayerBName}: {RpsEngine.FormatMove(moveB)}", labelId: TagBId, anchor: rightAnchor, style: "pill",
                    colorHex: outcome == RpsOutcome.PlayerBWin ? "#34C759" : "#F5F5F7", scale: 1.15, ttlSec: 4.5, targetHwnd: _sourceHwnd, emitTranscript: false);

                string bannerColor = outcome == RpsOutcome.Tie ? "#FFC857" : "#34C759";
                string resultBanner = outcome switch
                {
                    RpsOutcome.PlayerAWin => $"{RpsEngine.FormatShortMove(moveA)} beats {RpsEngine.FormatShortMove(moveB)} — {spec.PlayerAName} wins!",
                    RpsOutcome.PlayerBWin => $"{RpsEngine.FormatShortMove(moveB)} beats {RpsEngine.FormatShortMove(moveA)} — {spec.PlayerBName} wins!",
                    _ => $"Both threw {RpsEngine.FormatShortMove(moveA)} — Tie!",
                };
                _labels.Say(resultBanner, labelId: StageId, anchor: stageAnchor, style: "card", colorHex: bannerColor, scale: 1.25, ttlSec: 4.5, targetHwnd: _sourceHwnd, emitTranscript: false);
                RenderScoreboard(spec, isSingleCounter: false, allowRounds: true);

                if (_getSettings().EnableVoiceReply && _voice is not null)
                    _ = _voice.SpeakAsync(resultBanner, ct);

                // Check best-of / first-to champion finish!
                if (spec.TargetWins is { } goal && (curA >= goal || curB >= goal))
                {
                    string champ = curA >= goal ? spec.PlayerAName : spec.PlayerBName;
                    string finalMsg = $"🏆 {champ} wins {curA}–{curB}!";
                    _statusText = finalMsg;
                    RenderScoreboard(spec, isSingleCounter: false, allowRounds: true);
                    _labels.Say(finalMsg, labelId: StageId, anchor: stageAnchor, style: "banner", colorHex: "#FFD60A", scale: 1.4, pinned: false, ttlSec: 8.0, targetHwnd: _sourceHwnd, emitTranscript: false);
                    _logHistory?.Invoke($"[Live Game] {spec.Title}", finalMsg);
                    _onStatus(new(HudState.Done, finalMsg, "Scorecard stays on screen until closed.", GroundingBadge: "LIVE"));
                    // Stop camera worker while keeping the final permanent scorecard visible!
                    _webcam.Stop();
                    lock (_lock) { _cts = null; _activeSpec = null; }
                    return;
                }

                // Pause nicely before next round (or wake immediately on "next" / manual move / click Next!)
                await WaitForManualOrTimeoutAsync(PostRoundHoldMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _onStatus(new(HudState.Error, "Live game stopped", ex.Message, GroundingBadge: "LIVE"));
        }
        finally
        {
            _webcam.Stop();
            lock (_lock)
            {
                if (ReferenceEquals(_cts, cts))
                {
                    _cts = null;
                    _activeSpec = null;
                }
            }
        }
    }

    private async Task RunWatchLoopAsync(RealtimeGameSpec spec, CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        byte[]? prevSig = null;
        long lastHeartbeatTick = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_isPaused)
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    continue;
                }

                var (jpeg, _, _, _) = await GrabCurrentFrameAsync(detectRps: false, twoPlayer: false, maxDim: 512, ct).ConfigureAwait(false);
                if (jpeg is { Length: > 0 })
                {
                    byte[]? sig = ComputeJpegLumaSig(jpeg);
                    double diff = prevSig is not null && sig is not null
                        ? ScreenCaptureEngine.ComputeVisualDiffFraction(prevSig, sig, lumaThreshold: 12)
                        : 1.0;
                    long nowTick = Environment.TickCount64;
                    if (diff >= 0.025 || nowTick - lastHeartbeatTick >= 5500)
                    {
                        prevSig = sig;
                        lastHeartbeatTick = nowTick;
                        RealtimeWatchReading? wr = await ClassifyWatchFrameAsync(spec, jpeg, ct).ConfigureAwait(false);
                        if (wr is not null && (wr.Changed || wr.CountDelta != 0 || wr.ShouldReset))
                        {
                            lock (_lock)
                            {
                                if (wr.ShouldReset) _scoreA = 0;
                                else _scoreA = Math.Max(0, _scoreA + wr.CountDelta);
                                if (!string.IsNullOrWhiteSpace(wr.Label)) _statusText = wr.Label;
                            }
                            RenderScoreboard(spec, isSingleCounter: true, allowRounds: false);
                        }
                    }
                }
                await Task.Delay(1100, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _webcam.Stop();
            lock (_lock)
            {
                if (ReferenceEquals(_cts, cts))
                {
                    _cts = null;
                    _activeSpec = null;
                }
            }
        }
    }

    private async Task WaitForManualOrTimeoutAsync(int ms, CancellationToken ct)
    {
        if (ms <= 0) return;
        int elapsed = 0;
        while (elapsed < ms && !ct.IsCancellationRequested && !_nextRoundSignal.IsSet)
        {
            int slice = Math.Min(80, ms - elapsed);
            await Task.Delay(slice, ct).ConfigureAwait(false);
            elapsed += slice;
        }
    }

    private async Task<(byte[]? Jpeg, RpsMove FallbackA, RpsMove FallbackB, string? Error)> GrabCurrentFrameAsync(
        bool detectRps, bool twoPlayer, int maxDim, CancellationToken ct)
    {
        if (FrameGrabberOverride is not null)
            return await FrameGrabberOverride(ct).ConfigureAwait(false);

        if ((_usingCameraWindow || _sourceHwnd != 0) && ElementRefTable.IsWindowAlive(_sourceHwnd))
        {
            CapturedFrame? cf = _capture.CaptureWindow(_sourceHwnd, clientAreaOnly: true);
            if (cf is not null)
            {
                byte[]? jpg = EncodeJpeg(cf, maxDim, 76);
                if (jpg is { Length: > 0 })
                    return (jpg, RpsMove.None, RpsMove.None, null);
            }
        }
        if (_webcam.IsRunning)
            return await _webcam.GrabFrameAsync(detectRps, twoPlayer, maxDim, 76, ct).ConfigureAwait(false);

        return (null, RpsMove.None, RpsMove.None, "No active camera source.");
    }

    private async Task<RpsVisionReading> ClassifyRpsFrameAsync(
        RealtimeGameSpec spec, byte[] jpeg, RpsMove fallbackA, RpsMove fallbackB, CancellationToken ct)
    {
        if (VisionClassifierOverride is not null)
            return await VisionClassifierOverride(spec, jpeg, fallbackA, fallbackB, ct).ConfigureAwait(false);

        ModelSlot? vis = ResolveVisionSlot();
        if (vis is null)
            return new(fallbackA, fallbackB, fallbackA != RpsMove.None ? 0.55 : 0.0, "offline-cv", "cv2");

        bool twoPlayer = spec.Mode == RealtimeMode.RpsReferee;
        string sys = twoPlayer
            ? "You are a real-time Rock-Paper-Scissors referee watching a camera image with TWO players side-by-side. " +
              "Identify the LEFT player's hand gesture as p1 and the RIGHT player's hand gesture as p2. " +
              "Closed fist=rock, open flat palm/5 fingers=paper, two fingers V/peace=scissors, no clear hand=none. Reply JSON only."
            : "You are playing Rock-Paper-Scissors live via camera. Identify the player's raised hand gesture as p1 (closed fist=rock, open flat palm/5 fingers=paper, two fingers V/peace=scissors, unclear/no hand=none). Set p2=\"none\". Reply JSON only.";

        try
        {
            string raw = await _engine.CompleteStructuredAsync(
                vis, sys, "Read the hand gesture(s) now.",
                RpsEngine.RpsClassificationSchema, _getCpuOnly(), 96, 0.0,
                _ => { }, ct, optionalImagePng: jpeg, allowThinking: false).ConfigureAwait(false);
            RpsVisionReading parsed = RpsEngine.ParseVisionResponse(raw);
            if (parsed.PlayerA != RpsMove.None || (twoPlayer && parsed.PlayerB != RpsMove.None))
                return parsed;
        }
        catch { }
        return new(fallbackA, fallbackB, fallbackA != RpsMove.None ? 0.5 : 0.0, "cv-fallback", "cv2");
    }

    private async Task<RealtimeWatchReading?> ClassifyWatchFrameAsync(RealtimeGameSpec spec, byte[] jpeg, CancellationToken ct)
    {
        ModelSlot? vis = ResolveVisionSlot();
        if (vis is null) return null;
        string prompt = $"TASK: {spec.WatchPrompt}\nCurrent count: {_scoreA}. Compare this live frame to the task. Emit count_delta (0 if unchanged, +1 if a new rep/event completed) and a short <=8 word label.";
        try
        {
            string raw = await _engine.CompleteStructuredAsync(
                vis,
                "You monitor a live camera/screen feed in real time. Return compact JSON only: changed, count_delta, label.",
                prompt, RpsEngine.WatchSchema, _getCpuOnly(), 96, 0.1,
                _ => { }, ct, optionalImagePng: jpeg, allowThinking: false).ConfigureAwait(false);
            return RpsEngine.ParseWatchResponse(raw);
        }
        catch { return null; }
    }

    private void RenderScoreboard(RealtimeGameSpec spec, bool isSingleCounter, bool allowRounds)
    {
        int a, b, r;
        string st;
        bool paused;
        lock (_lock) { a = _scoreA; b = _scoreB; r = _round; st = _statusText; paused = _isPaused; }
        _labels.UpsertScoreboard(
            ScoreboardId,
            spec.Title,
            spec.PlayerAName,
            a,
            spec.PlayerBName,
            b,
            isSingleCounter ? 0 : r,
            anchor: null, // preserve user drag/preferred position after initial placement!
            targetHwnd: _sourceHwnd,
            statusText: st,
            isSingleCounter: isSingleCounter,
            allowRoundControls: allowRounds,
            isPaused: paused);
    }

    private void BumpScore(string who, int delta)
    {
        RealtimeGameSpec? spec;
        lock (_lock)
        {
            spec = _activeSpec;
            if (who == "a") _scoreA = Math.Max(0, _scoreA + delta);
            else _scoreB = Math.Max(0, _scoreB + delta);
            _round++;
        }
        if (spec is not null)
            RenderScoreboard(spec, spec.Mode is RealtimeMode.WatchCamera or RealtimeMode.WatchScreen, spec.Mode is RealtimeMode.RpsVsAi or RealtimeMode.RpsReferee);
    }

    private string ComputeStageAnchor()
    {
        if (_sourceHwnd != 0 && ElementRefTable.IsWindowAlive(_sourceHwnd))
        {
            ScreenRect b = ScreenCaptureEngine.GetClientScreenBounds(_sourceHwnd);
            if (!b.IsEmpty)
                return $"px:{b.CenterX - 130},{Math.Max(b.Y + 40, b.CenterY - 40)}";
        }
        return _labels.DefaultAnchor;
    }

    private string ComputePlayerTagAnchor(bool isLeft)
    {
        if (_sourceHwnd != 0 && ElementRefTable.IsWindowAlive(_sourceHwnd))
        {
            ScreenRect b = ScreenCaptureEngine.GetClientScreenBounds(_sourceHwnd);
            if (!b.IsEmpty)
            {
                int x = isLeft ? b.X + Math.Max(20, b.Width / 6 - 60) : b.X + (int)(b.Width * 0.68);
                int y = b.Y + Math.Max(56, b.Height / 4);
                return $"px:{x},{y}";
            }
        }
        return isLeft ? "side_left" : "side_right";
    }

    private ModelSlot? ResolveVisionSlot()
    {
        var (primary, _) = _resolveModels("camera game");
        if (primary is { Vision: true }) return primary;
        ModelSlot? fallback = _getVisionModel();
        return fallback is { Vision: true } ? fallback : null;
    }

    internal static nint FindOpenCameraWindow(nint hintHwnd = 0)
    {
        bool IsCameraWindow(nint h)
        {
            if (h == 0 || !ElementRefTable.IsWindowAlive(h)) return false;
            string proc = UiaGroundingEngine.GetProcessName(h);
            string title = UiaGroundingEngine.GetWindowTitle(h);
            if (proc.Equals("Nothing", StringComparison.OrdinalIgnoreCase)) return false;
            return proc.Contains("WindowsCamera", StringComparison.OrdinalIgnoreCase) ||
                   proc.Contains("PhotoBooth", StringComparison.OrdinalIgnoreCase) ||
                   proc.Contains("obs64", StringComparison.OrdinalIgnoreCase) ||
                   proc.Contains("Camo", StringComparison.OrdinalIgnoreCase) ||
                   title.Equals("Camera", StringComparison.OrdinalIgnoreCase) ||
                   title.Contains("Photo Booth", StringComparison.OrdinalIgnoreCase) ||
                   title.Contains("Webcam Toy", StringComparison.OrdinalIgnoreCase);
        }

        if (IsCameraWindow(hintHwnd)) return hintHwnd;
        nint found = 0;
        EnumWindows((h, _) =>
        {
            if (IsWindowVisible(h) && IsCameraWindow(h))
            {
                found = h;
                return false;
            }
            return true;
        }, 0);
        return found;
    }

    private static byte[]? EncodeJpeg(CapturedFrame frame, int maxDim, long quality)
    {
        if (JpegCodec is null) return null;
        try
        {
            using Bitmap full = frame.ToBitmap();
            double scale = Math.Min(1.0, maxDim / (double)Math.Max(full.Width, full.Height));
            int ow = Math.Max(1, (int)Math.Round(full.Width * scale));
            int oh = Math.Max(1, (int)Math.Round(full.Height * scale));
            using var ms = new MemoryStream();
            using var ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, Math.Clamp(quality, 50L, 92L));
            if (scale < 1.0)
            {
                using var scaled = new Bitmap(ow, oh, PixelFormat.Format24bppRgb);
                using (Graphics g = Graphics.FromImage(scaled))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                    g.DrawImage(full, new Rectangle(0, 0, ow, oh));
                }
                scaled.Save(ms, JpegCodec, ep);
            }
            else
            {
                full.Save(ms, JpegCodec, ep);
            }
            return ms.ToArray();
        }
        catch { return null; }
    }

    private static byte[]? ComputeJpegLumaSig(byte[] jpeg)
    {
        try
        {
            using var ms = new MemoryStream(jpeg);
            using var bmp = new Bitmap(ms);
            var sig = new byte[24 * 16];
            for (int gy = 0; gy < 16; gy++)
            {
                int y = Math.Clamp((int)((gy + 0.5) * bmp.Height / 16.0), 0, bmp.Height - 1);
                for (int gx = 0; gx < 24; gx++)
                {
                    int x = Math.Clamp((int)((gx + 0.5) * bmp.Width / 24.0), 0, bmp.Width - 1);
                    Color c = bmp.GetPixel(x, y);
                    sig[gy * 24 + gx] = (byte)((c.R * 3 + c.G * 6 + c.B) / 10);
                }
            }
            return sig;
        }
        catch { return null; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop(dismissScoreboard: false);
        _webcam.Dispose();
        _nextRoundSignal.Dispose();
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint hWnd);
}
