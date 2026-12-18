using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // An adaptive session can enter fullscreen *after* the player minimized.
    // Probe only while playback visuals are stopped. No process enumeration.
    private DispatcherTimer? _idleProbe;
    private long _quietSince, _fullscreenSince, _lastResidentTrim;
    private bool _deepIdle, _residentAttempted;
    private IntPtr _fullscreenCandidate;
    private const long IdleMiB = 1024L * 1024;

    [DllImport("kernel32.dll", EntryPoint = "K32EmptyWorkingSet")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseIdlePages(IntPtr process);

    private bool _gameDetected;
    private bool _matchedProgram;
    private bool DetectingGames => _settings.Profile == PowerProfile.Adaptive &&
        (_settings.DetectFullscreenGames || _settings.GamePrograms.Length != 0);

    // Desktop lyrics can be visible even with a manual power profile or a second monitor.
    // Monitor the foreground only while this feature is enabled, independently of game budgets.
    private DispatcherTimer? _deskProbe;
    private bool _deskSuppressed;
    private bool DesktopLyricsActive => IsDesktopLyricsEnabled && !_isSilentStartup && !_deskSuppressed;

    private void DesktopPreference_Click(object sender, RoutedEventArgs e)
    {
        _settings.PinDesktopLyrics = PinLyricsBox.IsChecked == true;
        _settings.HideLyricsInGames = HideGameLyricsBox.IsChecked == true;
        _settings.HideLyricsInFullscreen = HideFullLyricsBox.IsChecked == true;
        _desktopLyricsWindow?.ApplyPin(_settings.PinDesktopLyrics);
        RefreshDesktopMonitor();
        AppSettingsService.SaveAsync(_settings);
    }

    private void RefreshDesktopMonitor()
    {
        bool watch = IsDesktopLyricsEnabled && !_isReallyExiting &&
            (_settings.HideLyricsInGames || _settings.HideLyricsInFullscreen);
        if (watch)
        {
            if (_deskProbe == null)
            {
                _deskProbe = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
                _deskProbe.Tick += (_, _) => CheckDesktopVisibility();
            }
            _deskProbe.Start();
        }
        else _deskProbe?.Stop();
        CheckDesktopVisibility();
    }

    private void CheckDesktopVisibility()
    {
        if (_isReallyExiting) return;
        bool hide = IsDesktopLyricsEnabled && (_settings.HideLyricsInGames || _settings.HideLyricsInFullscreen)
            && GameForeground(forDesktop: true) != IntPtr.Zero;
        ApplyDesktopSuppression(hide);
    }

    private void ApplyDesktopSuppression(bool hide)
    {
        if (_deskSuppressed == hide) return;
        _deskSuppressed = hide;
        if (DesktopLyricsActive) ShowDesktopLyricsWindow();
        else HideDesktopLyricsWindow();
        if (!PlaybackVisualsSuspended) return;
        _player.SetBackgroundMode(true, keepLyricTicks: DesktopLyricsActive);
    }

    private IntPtr GameForeground(bool forDesktop = false)
    {
        if ((!forDesktop && !DetectingGames) || IsActive) return IntPtr.Zero;
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || GetWindowThreadProcessId(hwnd, out uint pid) == 0 ||
            pid == (uint)Environment.ProcessId || (!forDesktop && !_isInLowPowerBackground && hwnd != _lastCoveringWindow))
            return IntPtr.Zero;
        var length = GetClassName(hwnd, _fgClassBuf, _fgClassBuf.Length);
        var name = _fgClassBuf.AsSpan(0, length);
        if (name is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" ||
            (GetExtendedStyle(hwnd, -20) & (0x20 | 0x80000)) != 0) return IntPtr.Zero;
        if (!forDesktop) _matchedProgram = false;
        if ((!forDesktop || _settings.HideLyricsInGames) && _settings.GamePrograms.Length != 0)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById((int)pid);
                if (_settings.GamePrograms.Contains(process.ProcessName + ".exe", StringComparer.OrdinalIgnoreCase))
                {
                    if (!forDesktop) _matchedProgram = true;
                    return hwnd;
                }
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or
                System.ComponentModel.Win32Exception or NotSupportedException) { }
        }
        if (!forDesktop && !_settings.DetectFullscreenGames) return IntPtr.Zero;
        // Covers both exclusive D3D and borderless fullscreen. A maximized
        // application with a visible taskbar does not span the monitor.
        if (SHQueryUserNotificationState(out int state) == 0 && state == 3)
            return !forDesktop || _settings.HideLyricsInGames ? hwnd : IntPtr.Zero;
        if (forDesktop && !_settings.HideLyricsInFullscreen) return IntPtr.Zero;
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        return GetMonitorInfo(MonitorFromWindow(hwnd, 0), ref info) &&
            TryGetVisibleBounds(hwnd, out var rect) && FullyCovers(info.rcMonitor, rect)
            ? hwnd : IntPtr.Zero;
    }

    private void StartIdleProbe()
    {
        StopIdleProbe();
        if (!_settings.AutoBackgroundSaver || _isReallyExiting) return;
        _quietSince = Environment.TickCount64;
        _deepIdle = PerformancePolicy.GameBudget(_settings, false, _gameHeld);
        _fullscreenCandidate = GameForeground();
        if (_fullscreenCandidate != IntPtr.Zero) _fullscreenSince = _quietSince;
        if (_idleProbe == null)
        {
            _idleProbe = new DispatcherTimer(DispatcherPriority.Background);
            _idleProbe.Tick += ProbeSustainedIdle;
        }
        _idleProbe.Interval = TimeSpan.FromSeconds(3);
        _idleProbe.Start();
    }

    private void StopIdleProbe()
    {
        _idleProbe?.Stop();
        _fullscreenCandidate = IntPtr.Zero;
        _quietSince = _fullscreenSince = 0;
        if (_gameDetected && !_gameHeld)
        {
            _lastGameSummary = "已退出游戏场景";
            DiagnosticLogger.Info("Idle", "Game monitoring ended on foreground restore");
        }
        _gameDetected = _deepIdle = _residentAttempted = false;
    }

    internal static bool AllowResidentRelease(bool hidden, bool coveredByFullscreen,
        long quietMs, long cooldownMs, long workingSet, bool deep, bool audioSafe, bool desktopLyrics) =>
        (hidden || coveredByFullscreen) && !desktopLyrics && audioSafe &&
        quietMs >= (deep ? 8000 : 18000) && cooldownMs >= 180000 &&
        workingSet >= (deep ? 104 : 120) * IdleMiB;

    private void ProbeSustainedIdle(object? sender, EventArgs e)
    {
        if (_isReallyExiting || !PlaybackVisualsSuspended || !_settings.AutoBackgroundSaver)
        {
            StopIdleProbe();
            return;
        }

        var now = Environment.TickCount64;
        var window = GameForeground();
        if (window != _fullscreenCandidate)
        {
            _fullscreenCandidate = window;
            _fullscreenSince = window == IntPtr.Zero ? 0 : now;
        }
        bool fullscreen = window != IntPtr.Zero && now - _fullscreenSince >= 2500;
        // Detection must survive a successful trim, so ending a game can
        // restore the original budget even if the player is still hidden.
        _idleProbe!.Interval = TimeSpan.FromSeconds(window != IntPtr.Zero && !fullscreen ? 3 : 5);
        if (fullscreen != _gameDetected)
        {
            _gameDetected = fullscreen;
            _lastGameSummary = fullscreen ? (_matchedProgram ? "已识别指定游戏" : "已识别全屏") : "已退出游戏场景";
            DiagnosticLogger.Info("Idle", $"Game detected={fullscreen} named={fullscreen && _matchedProgram}");
        }
        bool deep = PerformancePolicy.GameBudget(_settings, fullscreen, _gameHeld);
        if (deep != _deepIdle)
        {
            _deepIdle = deep;
            _gameHeld = deep && !_settings.RestoreAfterGame;
            _residentAttempted = false;
            RefreshTrayState();
            DiagnosticLogger.Info("Idle", $"Adaptive game budget={deep}");
            ScheduleBackgroundTrim(200);
            return;
        }
        if (_residentAttempted || DesktopLyricsActive || _inSizeMove || _isSilentStartup) return;
        bool covered = _coverAnimationsSuspended && deep &&
            _lastCoveringWindow != IntPtr.Zero && GetCoveringWindow() == _lastCoveringWindow;
        var elapsed = now - _quietSince;
        if (fullscreen && deep && !_settings.DeepSaver)
            elapsed = Math.Min(elapsed, now - _fullscreenSince);
        if (!_isInLowPowerBackground && !covered) return;
        bool safe = CanCompactBackground() && !_player.ExclusiveActive &&
                    (!_player.IsPlaying || (_player.Position.TotalSeconds >= 6 &&
                        (_player.Duration - _player.Position).TotalSeconds >= 8));
        if (!AllowResidentRelease(_isInLowPowerBackground, covered, elapsed,
                _lastResidentTrim == 0 ? long.MaxValue : now - _lastResidentTrim,
                Environment.WorkingSet, deep, safe, DesktopLyricsActive)) return;

        // One advisory trim of this process only. No persistent working-set
        // ceiling, CPU affinity, priority, timer resolution or audio changes.
        // Report residency separately from private commit and owned caches.
        _residentAttempted = true;
        _lastResidentTrim = now;
        long before = Environment.WorkingSet;
        bool ok = ReleaseIdlePages(new IntPtr(-1));
        DiagnosticLogger.Info("Idle", $"One-shot resident trim ok={ok} fullscreen={fullscreen} hidden={_isInLowPowerBackground} beforeMiB={before / IdleMiB}");
        if (!ok) _residentAttempted = false;
        if (ok && !DetectingGames) _idleProbe.Stop();
    }
}
