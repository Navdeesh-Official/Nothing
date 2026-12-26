using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Nothing.ComputerUse;

public partial class ComputerUseHud : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TOPMOST = 0x00000008;

    private SolidColorBrush BrushIdle => (SolidColorBrush)FindResource("Line");
    private SolidColorBrush BrushWhite => (SolidColorBrush)FindResource("Ink");
    private SolidColorBrush BrushActive => (SolidColorBrush)FindResource("Accent");
    private SolidColorBrush BrushGreen => (SolidColorBrush)FindResource("Good");
    private SolidColorBrush BrushRed => (SolidColorBrush)FindResource("Danger");
    private SolidColorBrush BrushAmber => (SolidColorBrush)FindResource("Warning");
    private static readonly SolidColorBrush BrushPillBorderIdle = Freeze(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush BrushPillBorderGreen = Freeze(Color.FromArgb(0x70, 0x81, 0xE5, 0xC1));
    private static readonly SolidColorBrush BrushPillBorderActive = Freeze(Color.FromArgb(0x78, 0xC6, 0xBC, 0xFF));
    private static readonly SolidColorBrush BrushPillBorderAmber = Freeze(Color.FromArgb(0x78, 0xFF, 0xD2, 0x80));
    private static readonly SolidColorBrush BrushPillBorderRed = Freeze(Color.FromArgb(0x88, 0xFF, 0x88, 0x98));
    private SolidColorBrush BrushMicIdle => (SolidColorBrush)FindResource("Secondary");
    private static readonly SolidColorBrush BrushMicBgOn = Freeze(Color.FromArgb(46, 0xFF, 0x88, 0x98));
    private static readonly SolidColorBrush BrushLightRedBg = Freeze(Color.FromArgb(36, 0x64, 0x64, 0x64));
    private static readonly SolidColorBrush BrushRimGreen = Freeze(Color.FromArgb(0xD8, 0xDA, 0xDA, 0xDA));
    private static readonly SolidColorBrush BrushRimActive = Freeze(Color.FromArgb(0xDC, 0xEE, 0xEE, 0xEE));
    private static readonly SolidColorBrush BrushRimAmber = Freeze(Color.FromArgb(0xD4, 0xDC, 0xDC, 0xDC));
    private static readonly SolidColorBrush BrushRimRed = Freeze(Color.FromArgb(0xD8, 0x97, 0x97, 0x97));
    private static readonly SolidColorBrush BrushRimIdle = Freeze(Color.FromArgb(0xCC, 0xF5, 0xF5, 0xF5));
    private double _orbAngle;
    private double _lastOrbScale = 1.0;
    private LiveCallPhase? _lastOrbPhase;
    private bool _lastOrbMuted;
    private string? _lastCallHeadline;
    private string? _lastCallTimer;
    private string? _lastCallCaption;
    private SolidColorBrush? _lastCallBarBrush;
    private SolidColorBrush? _lastCallBorderBrush;
    private bool _lastCallMutedIcon;
    private bool _lastCallControlsApplied;
    private long _lastHudAudioTick;
    private HudState? _lastHudState;
    private string? _lastHudHeadline;
    private string? _lastHudDetail;
    private string? _lastHudTip;

    private TaskCompletionSource<ApprovalDecision>? _pendingApproval;
    private MouseSpeed _speed;
    private ExecutionPosture _posture;
    private SecurityLevel _securityLevel;
    private bool _fullAccess;
    private bool _continuousVoice;
    private bool _voiceReply;
    private bool _hideFromCapture;
    private bool _hasMarks;
    private bool _isCompactLive;
    private bool _isLiveCall;
    private bool _isExcluded;
    private bool _userDragged;
    private HudState _lastState = HudState.Ready;
    private long _statusSeq;
    private long _appliedStatusSeq;
    private long _liveCallSeq;
    private long _appliedLiveCallSeq;
    private nint _hwnd;

    internal event Action<string>? SubmitRequested;
    internal event Action<string>? SteerRequested;
    internal event Action? StopRequested;
    internal event Action? PauseRequested;
    internal event Action? ResumeRequested;
    internal event Action? MicToggleRequested;
    internal event Action? LiveCallToggleRequested;
    internal event Action? LiveCallMuteRequested;
    internal event Action? ClearMarksRequested;
    internal event Action? SaveRoutineRequested;
    internal event Action? UndoLastRunRequested;
    internal event Action? ReplayLastRunRequested;
    internal event Action<RoutineDefinition>? RunRoutineRequested;
    internal event Action<MouseSpeed>? SpeedChangedRequested;
    internal event Action<ExecutionPosture>? PostureChangedRequested;
    internal event Action<SecurityLevel>? SecurityLevelChangedRequested;
    internal event Action<bool>? ContinuousVoiceChangedRequested;
    internal event Action<bool>? VoiceReplyChangedRequested;
    internal event Action? SettingsRequested;
    internal event Func<RoutineDefinition[]>? ListRoutinesRequested;
    internal event Func<(string Label, string? ComboId, string? ModelKey, bool IsActive)[]>? ListModelSwitchesRequested;
    internal event Action<string?, string?>? SwitchModelRequested;
    internal event Action<nint>? BeforeActivateRequested;
    internal event Action? RestoreEphemeralFocusRequested;
    internal event Action? InputDeactivated;
    internal event Action? ClosedByUser;

    internal bool IsExcludedFromCapture => _isExcluded;

    internal ScreenRect GetScreenRect()
    {
        if (!IsVisible) return ScreenRect.Empty;
        nint h = _hwnd != 0 ? _hwnd : new WindowInteropHelper(this).Handle;
        if (h == 0 || !GetWindowRect(h, out RECT r)) return ScreenRect.Empty;
        return new ScreenRect(r.Left, r.Top, Math.Max(0, r.Right - r.Left), Math.Max(0, r.Bottom - r.Top));
    }

    internal ComputerUseHud(ComputerUseSettings settings)
    {
        InitializeComponent();
        RefreshShortcutHints();
        _speed = settings.MouseSpeed;
        _posture = settings.Posture;
        _securityLevel = settings.EffectiveSecurityLevel;
        _fullAccess = settings.FullAccess;
        _continuousVoice = settings.ContinuousVoice;
        _voiceReply = settings.EnableVoiceReply;
        _hideFromCapture = settings.HideCapsuleFromCapture;
        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            ApplyNonActivatingStyle();
            ApplyCaptureAffinity();
        };
        Deactivated += (_, _) => InputDeactivated?.Invoke();
    }

    internal void RefreshShortcutHints()
    {
        MicButton.ToolTip = $"Voice / Steer ({Shortcuts.Current[ShortcutAction.HudMic].Label})";
        CallButton.ToolTip = $"Start Live Call ({Shortcuts.Current[ShortcutAction.LiveCall].Label})";
        EndCallButton.ToolTip = $"End Live Call ({Shortcuts.Current[ShortcutAction.LiveCall].Label})";
        RunButton.ToolTip = $"Run ({Shortcuts.Current[ShortcutAction.Send].Label})";
    }

    internal void ApplySettings(ComputerUseSettings settings)
    {
        _speed = settings.MouseSpeed;
        _posture = settings.Posture;
        _securityLevel = settings.EffectiveSecurityLevel;
        _fullAccess = settings.FullAccess;
        _continuousVoice = settings.ContinuousVoice;
        _voiceReply = settings.EnableVoiceReply;
        _hideFromCapture = settings.HideCapsuleFromCapture;
        ApplyCaptureAffinity();
    }

    private void ApplyCaptureAffinity()
    {
        if (_hwnd == 0) _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd == 0) return;
        bool ok = ScreenCaptureEngine.SetCaptureExcluded(_hwnd, _hideFromCapture);
        if (!ok && IsVisible && ScreenCaptureEngine.GetWindowDisplayAffinitySafe(_hwnd, out uint affinity) &&
            affinity != (_hideFromCapture ? ScreenCaptureEngine.WDA_EXCLUDEFROMCAPTURE : ScreenCaptureEngine.WDA_NONE))
        {
            // The layered-window fallback requires a hidden HWND. ShowActivated is false.
            Hide();
            try { ok = ScreenCaptureEngine.SetCaptureExcluded(_hwnd, _hideFromCapture); }
            finally { Show(); }
        }
        _isExcluded = _hideFromCapture && ok;
    }

    internal void ShowPassiveNearTop(Forms.Screen screen)
    {
        if (!IsVisible)
        {
            Show();
            UpdateLayout();
        }
        if (!_userDragged)
            PositionOnScreen(screen);
        ApplyNonActivatingStyle();
    }

    private void PositionOnScreen(Forms.Screen screen)
    {
        if (_hwnd == 0) _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd == 0) return;
        Drawing.Rectangle area = screen.WorkingArea;
        if (!GetWindowRect(_hwnd, out RECT r)) return;
        int w = r.Right - r.Left;
        int h = r.Bottom - r.Top;
        int left = Math.Clamp(area.Left + (area.Width - w) / 2, area.Left, Math.Max(area.Left, area.Right - w));
        int top = Math.Clamp(area.Top + 10, area.Top, Math.Max(area.Top, area.Bottom - h));
        SetWindowPos(_hwnd, new nint(-1), left, top, 0, 0, 0x0015 /* SWP_NOSIZE|SWP_NOZORDER|SWP_NOACTIVATE */);
    }

    internal void UpdateLiveCallState(LiveCallStateUpdate update)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        long seq = Interlocked.Increment(ref _liveCallSeq);
        Dispatcher.BeginInvoke(() =>
        {
            if (seq < Volatile.Read(ref _appliedLiveCallSeq)) return;
            Volatile.Write(ref _appliedLiveCallSeq, seq);
            if (update.Phase is LiveCallPhase.Idle or LiveCallPhase.Ended or LiveCallPhase.Failed)
            {
                _isLiveCall = false;
                _liveCallTypeOpen = false;
                _lastCallControlsApplied = false;
                _lastCallHeadline = null;
                _lastCallTimer = null;
                _lastCallCaption = null;
                _lastCallBarBrush = null;
                _lastCallBorderBrush = null;
                _lastOrbPhase = null;
                CallTimerText.Visibility = Visibility.Collapsed;
                TypeInCallButton.Visibility = Visibility.Collapsed;
                MuteCallButton.Visibility = Visibility.Collapsed;
                EndCallButton.Visibility = Visibility.Collapsed;
                CallButton.Visibility = Visibility.Visible;
                MicButton.Visibility = Visibility.Visible;
                SetWaveBarsColor(BrushWhite);
                SkydivePill.BorderBrush = BrushPillBorderIdle;
                OrbScale.ScaleX = 1.0;
                OrbScale.ScaleY = 1.0;
                UpdateStatus(update.Phase == LiveCallPhase.Failed
                    ? new(HudState.Error, update.Headline, update.Caption)
                    : new(HudState.Ready, "Ready", Detail: update.Caption));
                return;
            }

            _isLiveCall = true;
            _lastState = update.Phase switch
            {
                LiveCallPhase.Speaking => HudState.Speaking,
                LiveCallPhase.Acting => HudState.Acting,
                LiveCallPhase.Thinking => HudState.Thinking,
                _ => HudState.Listening,
            };

            ShowSkydiveOrb(active: true);
            if (!string.Equals(_lastCallHeadline, update.Headline, StringComparison.Ordinal))
            {
                _lastCallHeadline = update.Headline;
                StatusLabel.Text = update.Headline;
            }
            string timerText = update.Elapsed.TotalHours >= 1
                ? $"{(int)update.Elapsed.TotalHours}:{update.Elapsed.Minutes:00}:{update.Elapsed.Seconds:00}"
                : $"{(int)update.Elapsed.TotalMinutes}:{update.Elapsed.Seconds:00}";
            if (!string.Equals(_lastCallTimer, timerText, StringComparison.Ordinal))
            {
                _lastCallTimer = timerText;
                CallTimerText.Text = timerText;
            }

            if (!_lastCallControlsApplied)
            {
                _lastCallControlsApplied = true;
                CallTimerText.Visibility = Visibility.Visible;
                WaveformPanel.Visibility = Visibility.Visible;
                GroundingPill.Visibility = Visibility.Collapsed;
                LatencyPill.Visibility = Visibility.Collapsed;
                ResultCard.Visibility = Visibility.Collapsed;
                RunButton.Visibility = Visibility.Collapsed;
                OptionsButton.Visibility = Visibility.Collapsed;
                PauseResumeButton.Visibility = Visibility.Collapsed;
                StopButton.Visibility = Visibility.Collapsed;
                MicButton.Visibility = Visibility.Collapsed;
                CallButton.Visibility = Visibility.Collapsed;
                TypeInCallButton.Visibility = Visibility.Visible;
                MuteCallButton.Visibility = Visibility.Visible;
                EndCallButton.Visibility = Visibility.Visible;
                string tip = $"Nothing Live Call · Drag orb to move · Double-click to mute · {Shortcuts.Current[ShortcutAction.LiveCall].Label} to end";
                SkydiveOrbDock.ToolTip = tip;
                CapsuleBorder.ToolTip = tip;
            }
            if (!_liveCallTypeOpen && SteerStrip.Visibility != Visibility.Collapsed)
                SteerStrip.Visibility = Visibility.Collapsed;

            if (_lastCallMutedIcon != update.IsMuted)
            {
                _lastCallMutedIcon = update.IsMuted;
                MuteCallButton.Content = update.IsMuted ? "\uF781" : "\uE720";
                MuteCallButton.Foreground = update.IsMuted ? BrushRed : BrushMicIdle;
                MuteCallButton.Background = update.IsMuted ? BrushMicBgOn : Brushes.Transparent;
                MuteCallButton.ToolTip = update.IsMuted ? "Unmute microphone" : "Mute microphone";
            }

            SolidColorBrush barColor = update.IsMuted ? BrushRed : update.Phase switch
            {
                LiveCallPhase.Listening => BrushGreen,
                LiveCallPhase.Speaking or LiveCallPhase.Acting => BrushActive,
                LiveCallPhase.Connecting => BrushAmber,
                _ => BrushWhite,
            };
            SolidColorBrush borderColor = update.IsMuted ? BrushPillBorderRed : update.Phase switch
            {
                LiveCallPhase.Listening => BrushPillBorderGreen,
                LiveCallPhase.Speaking or LiveCallPhase.Acting => BrushPillBorderActive,
                LiveCallPhase.Connecting => BrushPillBorderAmber,
                _ => BrushPillBorderIdle,
            };
            if (!ReferenceEquals(_lastCallBarBrush, barColor))
            {
                _lastCallBarBrush = barColor;
                SetWaveBarsColor(barColor);
            }
            if (!ReferenceEquals(_lastCallBorderBrush, borderColor))
            {
                _lastCallBorderBrush = borderColor;
                SkydivePill.BorderBrush = borderColor;
            }
            ApplyOrbTheme(update.Phase, update.IsMuted, update.Level);

            double c = update.IsMuted ? 0.05 : Math.Clamp(update.Level, update.Phase == LiveCallPhase.Thinking ? 0.16 : 0.08, 1.0);
            Wave1.Height = 3.5 + c * 6.5;
            Wave2.Height = 3.5 + c * 10.0;
            Wave3.Height = 3.5 + c * 12.0;
            Wave4.Height = 3.5 + c * 9.5;
            Wave5.Height = 3.5 + c * 5.5;

            string cap = string.IsNullOrWhiteSpace(update.Caption) ? "" : update.Caption;
            if (!string.Equals(_lastCallCaption, cap, StringComparison.Ordinal))
            {
                _lastCallCaption = cap;
                if (cap.Length > 0)
                {
                    DetailLine.Text = cap;
                    if (SubtleHintPill.Visibility != Visibility.Visible)
                        SubtleHintPill.Visibility = Visibility.Visible;
                }
                else if (SubtleHintPill.Visibility != Visibility.Collapsed)
                {
                    SubtleHintPill.Visibility = Visibility.Collapsed;
                }
            }
        });
    }

    private void ApplyOrbTheme(LiveCallPhase phase, bool muted, double level)
    {
        double lvl = muted ? 0 : Math.Clamp(level, 0, 1);
        double targetScale = phase is LiveCallPhase.Speaking or LiveCallPhase.Listening
            ? 1.0 + lvl * 0.09
            : phase is LiveCallPhase.Acting or LiveCallPhase.Thinking ? 1.02 : 1.0;
        if (Math.Abs(_lastOrbScale - targetScale) >= 0.005)
        {
            _lastOrbScale = targetScale;
            OrbScale.ScaleX = targetScale;
            OrbScale.ScaleY = targetScale;
        }
        if (!muted)
        {
            _orbAngle = (_orbAngle + (phase is LiveCallPhase.Acting or LiveCallPhase.Thinking ? 10 : 4)) % 360.0;
            OrbPetalRotA.Angle = _orbAngle;
            OrbPetalRotB.Angle = 45 - _orbAngle * 0.7;
        }

        // Only reallocate/assign brushes when (phase, muted) actually changes — prevents layered-window flicker!
        if (_lastOrbPhase == phase && _lastOrbMuted == muted) return;
        _lastOrbPhase = phase;
        _lastOrbMuted = muted;

        OrbCoreSphere.Stroke = muted ? BrushRimRed : phase switch
        {
            LiveCallPhase.Listening => BrushRimGreen,
            LiveCallPhase.Acting or LiveCallPhase.Speaking => BrushRimActive,
            LiveCallPhase.Connecting => BrushRimAmber,
            _ => BrushRimIdle
        };
        OrbOuterHalo.Opacity = muted ? 0.12 : 0.38;
    }

    private void SetWaveBarsColor(SolidColorBrush brush)
    {
        Wave1.Background = brush;
        Wave2.Background = brush;
        Wave3.Background = brush;
        Wave4.Background = brush;
        Wave5.Background = brush;
    }

    internal void UpdateStatus(HudStatusUpdate update)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        if (_isLiveCall && update.State != HudState.PausedApproval) return;
        long seq = Interlocked.Increment(ref _statusSeq);
        Dispatcher.BeginInvoke(() =>
        {
            if (seq < Volatile.Read(ref _appliedStatusSeq)) return;
            Volatile.Write(ref _appliedStatusSeq, seq);
            _lastState = update.State;
            bool stateChanged = _lastHudState != update.State;
            _lastHudState = update.State;
            if (!string.Equals(_lastHudHeadline, update.Headline, StringComparison.Ordinal))
            {
                _lastHudHeadline = update.Headline;
                StatusLabel.Text = update.Headline;
            }
            if (!string.IsNullOrWhiteSpace(update.GroundingBadge))
                GroundingText.Text = update.GroundingBadge;

            if (update.LastStepMs is { } ms && ms > 0)
                LatencyText.Text = ms >= 1000 ? $"{ms / 1000.0:0.0}s" : $"{ms:0}ms";
            else if (update.State == HudState.Ready)
                LatencyText.Text = "";

            // Keep dev telemetry neatly in tooltip so the floating orb/capsule stays calm & uncluttered.
            string tipMeta = string.IsNullOrWhiteSpace(update.GroundingBadge) ? "" : update.GroundingBadge;
            if (_posture != ExecutionPosture.Drive)
                tipMeta = string.IsNullOrEmpty(tipMeta) ? _posture.ToString().ToUpperInvariant() : $"{_posture.ToString().ToUpperInvariant()} · {tipMeta}";
            if (!string.IsNullOrEmpty(LatencyText.Text))
                tipMeta = string.IsNullOrEmpty(tipMeta) ? LatencyText.Text : $"{tipMeta} · {LatencyText.Text}";
            string tip = string.IsNullOrEmpty(tipMeta)
                ? "Nothing Computer Use · Esc×2 to stop"
                : $"Nothing Computer Use ({tipMeta}) · Esc×2 to stop";
            if (!string.Equals(_lastHudTip, tip, StringComparison.Ordinal))
            {
                _lastHudTip = tip;
                CapsuleBorder.ToolTip = tip;
                SkydiveOrbDock.ToolTip = tip;
            }

            bool paused = update.State == HudState.PausedByUser;
            bool planning = update.State is HudState.Thinking or HudState.Acting;
            GroundingPill.Visibility = planning && !string.IsNullOrWhiteSpace(update.GroundingBadge)
                ? Visibility.Visible : Visibility.Collapsed;
            LatencyPill.Visibility = planning && update.LastStepMs is > 0 ? Visibility.Visible : Visibility.Collapsed;
            PauseResumeButton.Visibility = paused || planning ? Visibility.Visible : Visibility.Collapsed;
            PauseResumeButton.Content = paused ? "" : "";
            PauseResumeButton.ToolTip = paused ? "Resume from the current screen" : "Pause";
            System.Windows.Automation.AutomationProperties.SetName(PauseResumeButton, paused ? "Resume" : "Pause");
            bool running = update.State is HudState.PausedByUser or HudState.Listening or HudState.Thinking or HudState.Acting or HudState.Guiding or HudState.WaitingForReply or HudState.PausedApproval;
            bool listening = update.State == HudState.Listening;
            bool waitingReply = update.State == HudState.WaitingForReply;
            bool guiding = update.State == HudState.Guiding;

            if (stateChanged)
            {
                ShowSkydiveOrb(active: running);
                WaveformPanel.Visibility = listening ? Visibility.Visible : Visibility.Collapsed;
                SteerStrip.Visibility = update.State is HudState.Guiding or HudState.WaitingForReply or HudState.Thinking
                    ? Visibility.Visible : Visibility.Collapsed;
                SteerPlaceholder.Text = waitingReply
                    ? "Reply to continue…"
                    : guiding
                        ? "Ask, redirect, or type next / back / stop…"
                        : "Redirect mid-task…";
                MicButton.Foreground = listening ? BrushRed : BrushMicIdle;
                MicButton.Background = listening ? BrushMicBgOn : Brushes.Transparent;
                MicButton.Visibility = Visibility.Visible;
                CallButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
                MuteCallButton.Visibility = Visibility.Collapsed;
                EndCallButton.Visibility = Visibility.Collapsed;
                CallTimerText.Visibility = Visibility.Collapsed;
                RunButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
                OptionsButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
                StopButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;

                SolidColorBrush accent = update.State switch
                {
                    HudState.Listening => BrushRed,
                    HudState.Thinking => BrushWhite,
                    HudState.Acting => BrushActive,
                    HudState.Guiding => BrushGreen,
                    HudState.WaitingForReply => BrushAmber,
                    HudState.PausedApproval => BrushAmber,
                    HudState.Interrupted or HudState.Error => BrushRed,
                    HudState.Done => BrushGreen,
                    _ => BrushIdle,
                };
                CapsuleBorder.BorderBrush = running || update.State is HudState.Done or HudState.Error ? accent : BrushIdle;
                OrbDot.Fill = update.State == HudState.Ready ? BrushWhite : accent;
                if (running)
                {
                    SetWaveBarsColor(listening ? BrushRed : BrushWhite);
                    SkydivePill.BorderBrush = update.State switch
                    {
                        HudState.Listening => BrushPillBorderRed,
                        HudState.Acting or HudState.Guiding => BrushPillBorderActive,
                        HudState.PausedApproval or HudState.WaitingForReply => BrushPillBorderAmber,
                        _ => BrushPillBorderIdle,
                    };
                }
            }
            if (running)
            {
                LiveCallPhase orbPhase = update.State switch
                {
                    HudState.Listening => LiveCallPhase.Listening,
                    HudState.Acting or HudState.Guiding => LiveCallPhase.Acting,
                    HudState.PausedApproval or HudState.WaitingForReply => LiveCallPhase.Connecting,
                    _ => LiveCallPhase.Thinking,
                };
                ApplyOrbTheme(orbPhase, muted: false, level: listening ? 0.25 : 0.15);
            }

            string detailText = !string.IsNullOrWhiteSpace(update.Detail) &&
                update.State is HudState.Thinking or HudState.Error or HudState.Interrupted or HudState.Guiding or HudState.WaitingForReply or HudState.PausedApproval
                ? update.Detail : "";
            if (!string.Equals(_lastHudDetail, detailText, StringComparison.Ordinal))
            {
                _lastHudDetail = detailText;
                if (detailText.Length > 0)
                {
                    DetailLine.Text = detailText;
                    if (SubtleHintPill.Visibility != Visibility.Visible)
                        SubtleHintPill.Visibility = Visibility.Visible;
                }
                else if (SubtleHintPill.Visibility != Visibility.Collapsed)
                {
                    SubtleHintPill.Visibility = Visibility.Collapsed;
                }
            }

            if (update.State == HudState.Interrupted && InputBox.Text.Length > 0)
            {
                InputBox.SelectAll();
            }
        });
    }

    internal void SetAudioLevel(double level)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastHudAudioTick) < 48) return;
        Interlocked.Exchange(ref _lastHudAudioTick, now);
        Dispatcher.BeginInvoke(() =>
        {
            if (_lastState != HudState.Listening || _isLiveCall) return;
            double c = Math.Clamp(level, 0.08, 1.0);
            Wave1.Height = 3.5 + c * 6.5;
            Wave2.Height = 3.5 + c * 10.0;
            Wave3.Height = 3.5 + c * 12.0;
            Wave4.Height = 3.5 + c * 9.5;
            Wave5.Height = 3.5 + c * 5.5;
            double s = 1.0 + c * 0.09;
            if (Math.Abs(_lastOrbScale - s) >= 0.005)
            {
                _lastOrbScale = s;
                OrbScale.ScaleX = s;
                OrbScale.ScaleY = s;
            }
        });
    }

    internal void SetMarksVisible(bool hasMarks) => _hasMarks = hasMarks;

    internal void SetBackgroundJobCount(int count)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (count > 0)
            {
                BgJobText.Text = $"BG {count}";
                BgJobPill.Visibility = Visibility.Visible;
            }
            else
            {
                BgJobPill.Visibility = Visibility.Collapsed;
            }
        });
    }

    internal void ShowResult(string text, bool canSaveRoutine = false, bool canUndo = false)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            ResultText.Text = text;
            SaveRoutineBtn.Visibility = canSaveRoutine ? Visibility.Visible : Visibility.Collapsed;
            UndoBtn.Visibility = canUndo ? Visibility.Visible : Visibility.Collapsed;
            ResultCard.BorderBrush = canSaveRoutine ? BrushGreen : BrushIdle;
            InputBox.ScrollToHome();
            ResultCard.Visibility = Visibility.Visible;
        });
    }

    internal void SetInputText(string text)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            InputBox.Text = text;
            InputBox.CaretIndex = text.Length;
        });
    }

    internal async Task<bool> RequestApprovalAsync(ApprovalRequest req, CancellationToken cancellation) =>
        await RequestScopedApprovalAsync(req, cancellation).ConfigureAwait(false) != ApprovalDecision.Deny;

    internal Task<ApprovalDecision> RequestScopedApprovalAsync(ApprovalRequest req, CancellationToken cancellation)
    {
        var tcs = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.Invoke(() =>
        {
            _pendingApproval?.TrySetResult(ApprovalDecision.Deny);
            _pendingApproval = tcs;
            ApprovalTitle.Text = req.Title;
            ApprovalReason.Text = req.Reason;
            ApprovalPreview.Text = req.ActionPreview;
            AllowAppBtn.Visibility = req.CanScopeApprove && !SafetyGuard.IsScopeApprovalForbidden(req.Category)
                ? Visibility.Visible : Visibility.Collapsed;
            AllowAppBtn.Content = string.IsNullOrWhiteSpace(req.AppProcess)
                ? "Allow for this app" : $"Allow for {req.AppProcess}";
            if (!string.IsNullOrWhiteSpace(req.Tier2Detail))
            {
                Tier2Text.Text = req.Tier2Detail;
                Tier2Text.Visibility = Visibility.Visible;
            }
            else Tier2Text.Visibility = Visibility.Collapsed;
            ApprovalCard.Visibility = Visibility.Visible;
            if (!IsVisible) Show();
        });
        CancellationTokenRegistration reg = default;
        reg = cancellation.Register(() =>
        {
            tcs.TrySetCanceled();
            Dispatcher.BeginInvoke(() => ApprovalCard.Visibility = Visibility.Collapsed);
            reg.Dispose();
        });
        tcs.Task.ContinueWith(_ => reg.Dispose(), TaskScheduler.Default);
        return tcs.Task;
    }

    private bool IsAnyModeActive() =>
        _isLiveCall || _lastState is HudState.Listening or HudState.Thinking or HudState.Acting or
            HudState.Speaking or HudState.Guiding or HudState.WaitingForReply or HudState.PausedApproval or HudState.PausedByUser;

    private void ShowSkydiveOrb(bool active)
    {
        bool showPill = IsAnyModeActive();
        if (_isCompactLive == active)
        {
            if (active)
                SkydivePill.Visibility = showPill ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        _isCompactLive = active;
        SkydiveOrbDock.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        SkydivePill.Visibility = active && showPill ? Visibility.Visible : Visibility.Collapsed;
        CapsuleBorder.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        CommandCenter.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        if (active && !showPill)
        {
            ApplyOrbTheme(LiveCallPhase.Idle, muted: false, level: 0);
            SkydiveOrbDock.ToolTip = "Drag to move · Double-click to open capsule · Right-click for options";
        }
    }

    private void MorphCapsule(bool compactLive, double targetWidth) => ShowSkydiveOrb(compactLive);

    private void DragOrb(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            if (_isLiveCall) LiveCallMuteRequested?.Invoke();
            else ShowSkydiveOrb(!_isCompactLive);
            return;
        }
        if (e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed)
        {
            _userDragged = true;
            try { DragMove(); } catch (InvalidOperationException) { }
        }
    }

    private void OpenOptionsMenu(UIElement target)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom, MinWidth = 220 };
        var callItem = new MenuItem { Header = _isLiveCall ? "End Live Call" : "Start Live Call", InputGestureText = Shortcuts.Current[ShortcutAction.LiveCall].Label };
        callItem.Click += (_, _) => LiveCallToggleRequested?.Invoke();
        menu.Items.Add(callItem);
        menu.Items.Add(new Separator());

        var speedRoot = new MenuItem { Header = $"Cursor speed  ({_speed})" };
        foreach (MouseSpeed s in Enum.GetValues<MouseSpeed>())
        {
            MouseSpeed choice = s;
            string sLbl = s switch
            {
                MouseSpeed.Instant => "Fastest (~250/min)",
                MouseSpeed.Fast => "Balanced",
                MouseSpeed.Smooth => "Smooth",
                _ => "Deliberate",
            };
            var item = new MenuItem { Header = sLbl, IsCheckable = true, IsChecked = _speed == s };
            item.Click += (_, _) =>
            {
                _speed = choice;
                SpeedChangedRequested?.Invoke(choice);
            };
            speedRoot.Items.Add(item);
        }
        menu.Items.Add(speedRoot);

        var voiceLoopItem = new MenuItem
        {
            Header = "Hands-free voice",
            IsCheckable = true,
            IsChecked = _continuousVoice,
        };
        voiceLoopItem.Click += (_, _) =>
        {
            _continuousVoice = !_continuousVoice;
            ContinuousVoiceChangedRequested?.Invoke(_continuousVoice);
        };
        menu.Items.Add(voiceLoopItem);

        var voiceReplyItem = new MenuItem
        {
            Header = "Speak replies aloud",
            IsCheckable = true,
            IsChecked = _voiceReply,
        };
        voiceReplyItem.Click += (_, _) =>
        {
            _voiceReply = !_voiceReply;
            VoiceReplyChangedRequested?.Invoke(_voiceReply);
        };
        menu.Items.Add(voiceReplyItem);

        var secRoot = new MenuItem { Header = $"Security  ({_securityLevel})" };
        foreach ((SecurityLevel lvl, string lbl) in new[]
        {
            (SecurityLevel.Smart, "Smart (ask on risky)"),
            (SecurityLevel.Asking, "Asking (ask every action)"),
            (SecurityLevel.Turbo, "Turbo (full access)"),
        })
        {
            SecurityLevel chosen = lvl;
            var mi = new MenuItem { Header = lbl, IsCheckable = true, IsChecked = _securityLevel == lvl };
            mi.Click += (_, _) =>
            {
                _securityLevel = chosen;
                _fullAccess = chosen == SecurityLevel.Turbo;
                SecurityLevelChangedRequested?.Invoke(chosen);
            };
            secRoot.Items.Add(mi);
        }
        menu.Items.Add(secRoot);

        var modeRoot = new MenuItem { Header = $"Mode  ({_posture})" };
        foreach ((ExecutionPosture val, string lbl) in new[]
        {
            (ExecutionPosture.Drive, "Drive (Act)"),
            (ExecutionPosture.DryRun, "Dry Run (Preview)"),
            (ExecutionPosture.Tutor, "Tutor (Read-Only)"),
        })
        {
            ExecutionPosture chosen = val;
            var mi = new MenuItem { Header = lbl, IsCheckable = true, IsChecked = _posture == val };
            mi.Click += (_, _) =>
            {
                _posture = chosen;
                PostureChangedRequested?.Invoke(chosen);
            };
            modeRoot.Items.Add(mi);
        }
        menu.Items.Add(modeRoot);

        var modelChoices = ListModelSwitchesRequested?.Invoke() ?? [];
        if (modelChoices.Length > 0)
        {
            var modelRoot = new MenuItem { Header = "Engine" };
            foreach (var choice in modelChoices)
            {
                var c = choice;
                var mi = new MenuItem { Header = c.Label, IsCheckable = true, IsChecked = c.IsActive };
                mi.Click += (_, _) => SwitchModelRequested?.Invoke(c.ComboId, c.ModelKey);
                modelRoot.Items.Add(mi);
            }
            menu.Items.Add(modelRoot);
        }

        var routinesRoot = new MenuItem { Header = "Routines" };
        RoutineDefinition[] routines = ListRoutinesRequested?.Invoke() ?? [];
        if (routines.Length == 0)
            routinesRoot.Items.Add(new MenuItem { Header = "No saved routines yet", IsEnabled = false });
        else
        {
            foreach (RoutineDefinition r in routines)
            {
                var item = new MenuItem { Header = $"{r.Name} ({r.Steps.Length})", ToolTip = r.Description };
                item.Click += (_, _) => RunRoutineRequested?.Invoke(r);
                routinesRoot.Items.Add(item);
            }
        }
        menu.Items.Add(routinesRoot);

        if (_hasMarks)
        {
            var clear = new MenuItem { Header = "Clear labels & screen marks" };
            clear.Click += (_, _) => ClearMarksRequested?.Invoke();
            menu.Items.Add(clear);
        }

        var replayItem = new MenuItem { Header = "Replay last run…" };
        replayItem.Click += (_, _) => ReplayLastRunRequested?.Invoke();
        menu.Items.Add(replayItem);
        menu.Items.Add(new Separator());
        var settingsItem = new MenuItem { Header = "Settings…" };
        settingsItem.Click += (_, _) => SettingsRequested?.Invoke();
        menu.Items.Add(settingsItem);
        var hide = new MenuItem { Header = "Hide", InputGestureText = "Esc" };
        hide.Click += (_, _) => DismissCapsule();
        menu.Items.Add(hide);
        menu.IsOpen = true;
    }

    private void ApplyNonActivatingStyle()
    {
        if (_hwnd == 0) _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd == 0) return;
        int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
        SetWindowLong(_hwnd, GWL_EXSTYLE, ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST);
    }

    private void EnableActivationTemporarily()
    {
        if (_hwnd == 0) _hwnd = new WindowInteropHelper(this).Handle;
        if (_hwnd == 0) return;
        nint prevFg = GetForegroundWindow();
        if (prevFg != 0 && prevFg != _hwnd)
            BeforeActivateRequested?.Invoke(prevFg);
        int ex = GetWindowLong(_hwnd, GWL_EXSTYLE);
        SetWindowLong(_hwnd, GWL_EXSTYLE, (ex & ~WS_EX_NOACTIVATE) | WS_EX_TOOLWINDOW | WS_EX_TOPMOST);
        // AttachThreadInput bypasses Windows foreground-lock so clicking InputBox / SteerBox always accepts Ctrl+A & typing.
        uint fgThread = GetWindowThreadProcessId(prevFg, out _);
        uint curThread = GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != curThread && AttachThreadInput(curThread, fgThread, true);
        try
        {
            BringWindowToTop(_hwnd);
            SetForegroundWindow(_hwnd);
            Activate();
        }
        finally
        {
            if (attached) AttachThreadInput(curThread, fgThread, false);
        }
    }

    private void InputMouseDown(object sender, MouseButtonEventArgs e)
    {
        EnableActivationTemporarily();
        Keyboard.Focus(InputBox);
    }

    private void SteerMouseDown(object sender, MouseButtonEventArgs e)
    {
        EnableActivationTemporarily();
        Keyboard.Focus(SteerBox);
    }

    private void ClearInputClick(object sender, RoutedEventArgs e)
    {
        InputBox.Clear();
        EnableActivationTemporarily();
        Keyboard.Focus(InputBox);
    }

    private void InputTextChanged(object sender, TextChangedEventArgs e)
    {
        bool empty = InputBox.Text.Length == 0;
        InputPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearInputButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SteerTextChanged(object sender, TextChangedEventArgs e) =>
        SteerPlaceholder.Visibility = SteerBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void SteerKeyDown(object sender, KeyEventArgs e)
    {
        if (Shortcuts.Pressed(ShortcutAction.Send, e))
        {
            e.Handled = true;
            SendSteering();
        }
    }

    private void SteerClick(object sender, RoutedEventArgs e) => SendSteering();

    private void SendSteering()
    {
        string text = SteerBox.Text.Trim();
        if (text.Length == 0) return;
        SteerBox.Text = "";
        ApplyNonActivatingStyle();
        RestoreEphemeralFocusRequested?.Invoke();
        SteerRequested?.Invoke(text);
    }

    private bool TryHudAction(KeyEventArgs e)
    {
        var option = Shortcuts.Options.FirstOrDefault(o =>
            o.Scope == ShortcutScope.Hud && Shortcuts.Pressed(o.Action, e));
        Button? button = option?.Action switch
        {
            ShortcutAction.HudOptions => OptionsButton,
            ShortcutAction.HudPause => PauseResumeButton,
            ShortcutAction.HudStop => StopButton,
            ShortcutAction.HudSave => SaveRoutineBtn,
            ShortcutAction.HudUndo => UndoBtn,
            ShortcutAction.HudCopy => CopyResultButton,
            ShortcutAction.HudMute => MuteCallButton,
            _ => null,
        };
        if (button is not { IsVisible: true, IsEnabled: true }) return false;
        e.Handled = true;
        if (!e.IsRepeat) button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return true;
    }

    private void HudKeyDown(object sender, KeyEventArgs e)
    {
        if (TryHudAction(e)) return;
        if (SteerBox.IsFocused && !Shortcuts.Pressed(ShortcutAction.Dismiss, e))
        {
            if (Shortcuts.Pressed(ShortcutAction.HudSelect, e))
            {
                SteerBox.SelectAll();
                e.Handled = true;
            }
            return;
        }
        if (Shortcuts.Pressed(ShortcutAction.HudSelect, e) && InputBox.IsKeyboardFocusWithin)
        {
            InputBox.SelectAll();
            e.Handled = true;
        }
        else if (Shortcuts.Pressed(ShortcutAction.Send, e))
        {
            e.Handled = true;
            SubmitCurrent();
        }
        else if (Shortcuts.Pressed(ShortcutAction.HudMic, e))
        {
            e.Handled = true;
            MicToggleRequested?.Invoke();
        }
        else if (Shortcuts.Pressed(ShortcutAction.Dismiss, e))
        {
            e.Handled = true;
            // During an active task, a single Esc must NOT kill the run — only Escx2 or the Stop button stops it.
            bool taskActive = _lastState is HudState.Listening or HudState.Thinking or HudState.Acting or HudState.Guiding or HudState.WaitingForReply or HudState.PausedApproval;
            if (taskActive || _isCompactLive)
            {
                ApplyNonActivatingStyle();
                RestoreEphemeralFocusRequested?.Invoke();
            }
            else
            {
                DismissCapsule();
            }
        }
    }

    private void SubmitCurrent()
    {
        string text = InputBox.Text.Trim();
        if (text.Length == 0) return;
        ResultCard.Visibility = Visibility.Collapsed;
        InputBox.ScrollToHome();
        ApplyNonActivatingStyle();
        RestoreEphemeralFocusRequested?.Invoke();
        SubmitRequested?.Invoke(text);
    }

    private void DismissCapsule()
    {
        InputBox.Clear();
        SteerBox.Clear();
        ResultCard.Visibility = Visibility.Collapsed;
        ApplyNonActivatingStyle();
        RestoreEphemeralFocusRequested?.Invoke();
        Hide();
        ClosedByUser?.Invoke();
    }

    private void DragCapsule(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            if (!InputBox.IsMouseOver)
                MorphCapsule(!_isCompactLive, 420);
            return;
        }
        if (e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed &&
            !InputBox.IsMouseOver)
        {
            _userDragged = true;
            try { DragMove(); } catch (InvalidOperationException) { }
        }
    }

    private void CapsuleContextMenu(object sender, MouseButtonEventArgs e) => OpenOptionsMenu(CapsuleBorder);
    private void OptionsMenuClick(object sender, RoutedEventArgs e) => OpenOptionsMenu(OptionsButton);
    private void RunClick(object sender, RoutedEventArgs e) => SubmitCurrent();
    private void PauseResumeClick(object sender, RoutedEventArgs e)
    {
        if (_lastState == HudState.PausedByUser) ResumeRequested?.Invoke();
        else PauseRequested?.Invoke();
    }

    private void StopClick(object sender, RoutedEventArgs e) => StopRequested?.Invoke();
    private void MicClick(object sender, RoutedEventArgs e) => MicToggleRequested?.Invoke();
    private void CallClick(object sender, RoutedEventArgs e) => LiveCallToggleRequested?.Invoke();
    private bool _liveCallTypeOpen;

    private void TypeInCallClick(object sender, RoutedEventArgs e)
    {
        _liveCallTypeOpen = !_liveCallTypeOpen;
        SteerStrip.Visibility = _liveCallTypeOpen ? Visibility.Visible : Visibility.Collapsed;
        if (_liveCallTypeOpen)
        {
            SteerBox.Focus();
            SteerBox.SelectAll();
        }
    }

    private void MuteCallClick(object sender, RoutedEventArgs e) => LiveCallMuteRequested?.Invoke();
    private void EndCallClick(object sender, RoutedEventArgs e) => LiveCallToggleRequested?.Invoke();
    private void SaveRoutineClick(object sender, RoutedEventArgs e) => SaveRoutineRequested?.Invoke();
    private void UndoClick(object sender, RoutedEventArgs e) => UndoLastRunRequested?.Invoke();
    private void CopyResultClick(object sender, RoutedEventArgs e) { try { Clipboard.SetText(ResultText.Text); } catch { } }
    private void DismissResultClick(object sender, RoutedEventArgs e) => ResultCard.Visibility = Visibility.Collapsed;

    private void AllowClick(object sender, RoutedEventArgs e)
    {
        ApprovalCard.Visibility = Visibility.Collapsed;
        _pendingApproval?.TrySetResult(ApprovalDecision.AllowOnce);
        _pendingApproval = null;
    }

    private void AllowAppClick(object sender, RoutedEventArgs e)
    {
        ApprovalCard.Visibility = Visibility.Collapsed;
        _pendingApproval?.TrySetResult(ApprovalDecision.AllowForAppThisTask);
        _pendingApproval = null;
    }

    private void DenyClick(object sender, RoutedEventArgs e)
    {
        ApprovalCard.Visibility = Visibility.Collapsed;
        _pendingApproval?.TrySetResult(ApprovalDecision.Deny);
        _pendingApproval = null;
    }

    private static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool BringWindowToTop(nint hWnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
