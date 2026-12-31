using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Interop;
using System.Windows.Media;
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

    // Only the main HWND can park. Keep HwndSource, the window tree, taskbar
    // integration and every playback/lyric clock alive for immediate recovery.
    private HwndTarget? _parkedTarget;
    private long _parkedAt;
    private bool _parkSampled;

    internal static bool CanParkGraphics(bool hidden, bool covered, bool deep,
        long quietMs, bool audioSafe, bool desktopLyrics, bool interacting) =>
        deep && (hidden || covered && !desktopLyrics) && quietMs >= 8000 && audioSafe && !interacting;

    private static void RebindTarget(HwndTarget target, RenderMode mode)
    {
        // Changing the mode alone leaves compositor textures attached. Rebind
        // synchronously, without pumping messages or detaching HwndSource.RootVisual
        // (the latter would unload/reload controls and repeat startup handlers).
        var root = target.RootVisual;
        target.RenderMode = mode;
        try { target.RootVisual = null; }
        finally { target.RootVisual = root; }
    }

    private void ParkGameGraphics()
    {
        if (_parkedTarget != null || !PlaybackVisualsSuspended || _isReallyExiting ||
            RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly || RenderCapability.Tier == 0 ||
            PresentationSource.FromVisual(this) is not HwndSource source ||
            source.IsDisposed || source.CompositionTarget is not { RenderMode: RenderMode.Default } target ||
            !ReferenceEquals(target.RootVisual, this)) return;
        try
        {
            _parkedTarget = target;
            _parkedAt = Environment.TickCount64;
            _parkSampled = false;
            RebindTarget(target, RenderMode.SoftwareOnly);
            LogGameCommit("park");
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or ArgumentException)
        {
            DiagnosticLogger.Warn("Idle", $"Graphics park skipped ({ex.GetType().Name})");
            ResumeGameGraphics();
        }
    }

    private void ResumeGameGraphics()
    {
        if (_parkedTarget is not { } target) return;
        _parkedTarget = null;
        if (PresentationSource.FromVisual(this) is not HwndSource { IsDisposed: false } source ||
            !ReferenceEquals(source.CompositionTarget, target)) return;
        try
        {
            RebindTarget(target, RenderMode.Default);
            InvalidateVisual();
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or ArgumentException)
        {
            DiagnosticLogger.Warn("Idle", $"Graphics restore ({ex.GetType().Name})");
            if (!source.IsDisposed && target.RenderMode != RenderMode.Default)
                InvalidateVisual();
        }
    }

    private static void LogGameCommit(string stage)
    {
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            DiagnosticLogger.Info("Idle", $"Graphics {stage} privateMiB={self.PrivateMemorySize64 / IdleMiB} managedMiB={GC.GetTotalMemory(false) / IdleMiB}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private bool _gameDetected;
    private bool _matchedProgram;
    private bool DetectingGames => _settings.Profile == PowerProfile.Adaptive &&
        (_settings.DetectFullscreenGames || _settings.GamePrograms.Length != 0);

    // Desktop lyrics can be visible even with a manual power profile or a second monitor.
    // Monitor the foreground only while this feature is enabled, independently of game budgets.
    private DispatcherTimer? _deskProbe;
    private bool _deskSuppressed, _desktopWaitingForLyrics;
    private long? _desktopPausedAt;
    private long _desktopRevealUntil;
    private bool DesktopLyricsActive => IsDesktopLyricsEnabled && !_isSilentStartup && !_deskSuppressed;
    // An animated overlay shares the compositor. Static game text can use
    // the normal full-cover budget, as long as the main HWND stays covered.
    private bool ProtectDesktopAnimations => DesktopLyricsActive && _settings.DesktopLyrics.Layout != "Game";

    private void DesktopPreference_Click(object sender, RoutedEventArgs e)
    {
        _settings.PinDesktopLyrics = PinLyricsBox.IsChecked == true;
        _settings.HideLyricsInGames = ShowGameLyricsBox.IsChecked != true;
        _settings.HideLyricsInFullscreen = ShowFullLyricsBox.IsChecked != true;
        _settings.DesktopLyrics.HideOnGame = _settings.HideLyricsInGames;
        _settings.DesktopLyrics.HideOnFullscreen = _settings.HideLyricsInFullscreen;
        _desktopLyricsWindow?.ApplyPin(_settings.PinDesktopLyrics);
        CheckDesktopVisibility();
        AppSettingsService.SaveAsync(_settings);
    }

    private void CheckDesktopVisibility()
    {
        if (_isReallyExiting) return;
        var options = _settings.DesktopLyrics;
        bool enabled = IsDesktopLyricsEnabled && !_isSilentStartup;
        long now = Environment.TickCount64;
        if (!enabled || options.PauseHideSeconds <= 0 || TransportWantsPlay)
            _desktopPausedAt = null;
        else
            _desktopPausedAt ??= now;
        bool pauseTimeout = _desktopPausedAt is long since && now - since >= 1000L * options.PauseHideSeconds;
        bool gameLayout = enabled && options.Layout == "Game";
        bool editing = enabled && _desktopLyricsWindow is { IsVisible: true, IsEditing: true };
        bool reveal = enabled && now < _desktopRevealUntil;
        // Detect first, then decide whether to hide or overlay. An allowed game
        // can promote its existing HWND long after the foreground changed.
        bool game = false;
        var foreground = enabled ? FindFullscreenTarget(forDesktop: true, out game) : IntPtr.Zero;
        bool hideExternal = !gameLayout && (game ? _settings.HideLyricsInGames : _settings.HideLyricsInFullscreen);
        bool overlay = foreground != IntPtr.Zero && (reveal || !hideExternal);
        bool hide = enabled && !editing && !reveal &&
            (pauseTimeout || !overlay && (foreground != IntPtr.Zero ||
             options.HideOnLyricsPage && _isLyricsViewOpen && !PlaybackVisualsSuspended));

        // Missing text is different from an inactive window. Allow the lookup
        // to finish even in the tray, otherwise this setting hides every next song.
        _desktopWaitingForLyrics = enabled && !hide && options.HideWithoutLyrics && _lyrics.Count == 0;
        ApplyDesktopSuppression(hide || _desktopWaitingForLyrics && !editing && !reveal);
        if (_desktopLyricsWindow is { } desk)
        {
            bool force = overlay && DesktopLyricsActive && desk.IsVisible && !desk.IsConfiguring;
            desk.SetGameOverlay(force ? foreground : IntPtr.Zero,
                _settings.PinDesktopLyrics, _settings.DesktopLyricsClickThrough);
        }
        if (_desktopWaitingForLyrics && _lyricsReleased) ReloadLyricsIfReleased();

        if (enabled)
        {
            if (_deskProbe == null)
            {
                _deskProbe = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
                _deskProbe.Tick += (_, _) => CheckDesktopVisibility();
            }
            // Keep the short interval across Alt+Tab, including a foreground
            // app that isn't fullscreen. Never poll when lyrics are disabled.
            var interval = TimeSpan.FromMilliseconds(IsActive ? 1000 : 250);
            if (_deskProbe.Interval != interval) _deskProbe.Interval = interval;
            _deskProbe.Start();
        }
        else _deskProbe?.Stop();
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

    private IntPtr GameForeground() => FindFullscreenTarget(forDesktop: false, out _);

    // Exclusive and borderless Unity windows can both report "busy" instead
    // of D3D fullscreen. Identify the game itself, never its launcher. The
    // desktop classification is separate from the user's power profile.
    internal static bool IsDesktopGame(string? processName, ReadOnlySpan<char> windowClass) =>
        string.Equals(processName, "NarakaBladepoint", StringComparison.OrdinalIgnoreCase) ||
        windowClass is "UnityWndClass" or "UnrealWindow";

    private (IntPtr Window, uint Pid, string Name) _desktopProcess;

    private IntPtr FindFullscreenTarget(bool forDesktop, out bool game)
    {
        game = false;
        if (!forDesktop && (!DetectingGames || IsActive)) return IntPtr.Zero;
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || GetWindowThreadProcessId(hwnd, out uint pid) == 0 ||
            pid == (uint)Environment.ProcessId || (!forDesktop && !_isInLowPowerBackground && hwnd != _lastCoveringWindow))
            return IntPtr.Zero;
        var length = GetClassName(hwnd, _fgClassBuf, _fgClassBuf.Length);
        var name = _fgClassBuf.AsSpan(0, length);
        // Layered games can be opaque and interactive. Ignore click-through
        // windows and keep the stricter filter for the power-saving policy.
        const int transparent = 0x20, layered = 0x80000;
        int excluded = forDesktop ? transparent : transparent | layered;
        if (name is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" ||
            (GetExtendedStyle(hwnd, -20) & excluded) != 0) return IntPtr.Zero;
        if (!forDesktop) _matchedProgram = false;
        string? processName = null;
        if (forDesktop || _settings.GamePrograms.Length != 0)
        {
            try
            {
                if (forDesktop && _desktopProcess.Window == hwnd && _desktopProcess.Pid == pid)
                    processName = _desktopProcess.Name;
                else
                {
                    using var process = System.Diagnostics.Process.GetProcessById((int)pid);
                    processName = process.ProcessName;
                    if (forDesktop) _desktopProcess = (hwnd, pid, processName);
                }
                if (_settings.GamePrograms.Contains(processName + ".exe", StringComparer.OrdinalIgnoreCase))
                {
                    game = true;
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
        {
            game = true;
            return hwnd;
        }
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, 0), ref info) ||
            !TryGetVisibleBounds(hwnd, out var rect) || !FullyCovers(info.rcMonitor, rect))
            return IntPtr.Zero;
        game = forDesktop && IsDesktopGame(processName, name);
        return hwnd;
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
        ResumeGameGraphics();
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
        (hidden || coveredByFullscreen && !desktopLyrics) && audioSafe &&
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
        // Parking the hidden main HWND leaves the standalone desktop window alive.
        // Preserve animated overlays when the main player is only occluded.
        bool protectDesktop = ProtectDesktopAnimations && !_isInLowPowerBackground;
        if (!deep || protectDesktop) ResumeGameGraphics();
        if (protectDesktop || _inSizeMove || _isSilentStartup || _desktopLyricsWindow?.IsEditing == true) return;
        bool covered = _coverAnimationsSuspended && deep &&
            _lastCoveringWindow != IntPtr.Zero && GetCoveringWindow() == _lastCoveringWindow;
        var elapsed = now - _quietSince;
        if (fullscreen && deep && !_settings.DeepSaver)
            elapsed = Math.Min(elapsed, now - _fullscreenSince);
        if (!_isInLowPowerBackground && !covered) return;
        bool safe = CanCompactBackground() && !_player.ExclusiveActive &&
                    (!_player.IsPlaying || (_player.Position.TotalSeconds >= 6 &&
                        (_player.Duration - _player.Position).TotalSeconds >= 8));
        // Private commit and working-set eviction have independent lifetimes.
        // A recent trim must not block parking again after an Alt+Tab cycle.
        if (CanParkGraphics(_isInLowPowerBackground, covered && !IsActive, deep,
                elapsed, safe, ProtectDesktopAnimations, _inSizeMove))
            ParkGameGraphics();
        if (_parkedTarget != null)
        {
            // Let the render thread retire the old textures before trimming.
            if (now - _parkedAt < 4500) return;
            if (!_parkSampled)
            {
                _parkSampled = true;
                LogGameCommit("asleep");
            }
        }
        if (_residentAttempted || !AllowResidentRelease(_isInLowPowerBackground, covered, elapsed,
                _lastResidentTrim == 0 ? long.MaxValue : now - _lastResidentTrim,
                Environment.WorkingSet, deep, safe, ProtectDesktopAnimations)) return;

        // One advisory trim of this process only. No persistent working-set
        // ceiling, CPU affinity, priority, timer resolution or audio changes.
        // Report residency separately from private commit and owned caches.
        _residentAttempted = true;
        _lastResidentTrim = now;
        long before = Environment.WorkingSet;
        bool ok = ReleaseIdlePages(new IntPtr(-1));
        DiagnosticLogger.Info("Idle", $"One-shot resident trim ok={ok} fullscreen={fullscreen} hidden={_isInLowPowerBackground} beforeMiB={before / IdleMiB}");
        if (!ok) _residentAttempted = false;
        if (ok && !DetectingGames && (!deep || _parkSampled)) _idleProbe.Stop();
    }
}
