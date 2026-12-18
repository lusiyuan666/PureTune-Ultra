using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // A balanced session can enter fullscreen *after* the player minimized.
    // Probe only while playback visuals are stopped. No process enumeration.
    private DispatcherTimer? _idleProbe;
    private long _quietSince, _fullscreenSince, _lastResidentTrim;
    private bool _deepIdle, _residentAttempted;
    private IntPtr _fullscreenCandidate;
    private const long IdleMiB = 1024L * 1024;

    [DllImport("kernel32.dll", EntryPoint = "K32EmptyWorkingSet")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseIdlePages(IntPtr process);

    private IntPtr FullscreenForeground()
    {
        if (IsActive) return IntPtr.Zero;
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || GetWindowThreadProcessId(hwnd, out uint pid) == 0 ||
            pid == (uint)Environment.ProcessId || (!_isInLowPowerBackground && hwnd != _lastCoveringWindow))
            return IntPtr.Zero;
        var length = GetClassName(hwnd, _fgClassBuf, _fgClassBuf.Length);
        var name = _fgClassBuf.AsSpan(0, length);
        if (name is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" ||
            (GetExtendedStyle(hwnd, -20) & (0x20 | 0x80000)) != 0) return IntPtr.Zero;
        // Covers both exclusive D3D and borderless fullscreen. A maximized
        // application with a visible taskbar does not span the monitor.
        if (SHQueryUserNotificationState(out int state) == 0 && state == 3) return hwnd;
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
        _deepIdle = _settings.DeepSaver;
        _fullscreenCandidate = FullscreenForeground();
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
        _deepIdle = _residentAttempted = false;
    }

    internal static bool AllowResidentRelease(bool hidden, bool coveredByFullscreen,
        long quietMs, long cooldownMs, long workingSet, bool deep, bool audioSafe, bool desktopLyrics) =>
        (hidden || coveredByFullscreen) && !desktopLyrics && audioSafe &&
        quietMs >= (deep ? 15000 : 35000) && cooldownMs >= 180000 &&
        workingSet >= (deep ? 128 : 210) * IdleMiB;

    private void ProbeSustainedIdle(object? sender, EventArgs e)
    {
        if (_isReallyExiting || !PlaybackVisualsSuspended || !_settings.AutoBackgroundSaver)
        {
            StopIdleProbe();
            return;
        }

        var now = Environment.TickCount64;
        var window = FullscreenForeground();
        if (window != _fullscreenCandidate)
        {
            _fullscreenCandidate = window;
            _fullscreenSince = window == IntPtr.Zero ? 0 : now;
        }
        bool fullscreen = window != IntPtr.Zero && now - _fullscreenSince >= 2500;
        bool deep = _settings.DeepSaver || fullscreen;
        _idleProbe!.Interval = TimeSpan.FromSeconds(window != IntPtr.Zero && !fullscreen ? 3 : _residentAttempted ? 12 : 6);
        if (deep && !_deepIdle)
        {
            _deepIdle = true;
            DiagnosticLogger.Info("Idle", "Sustained foreground fullscreen, deeper cache budget");
            ScheduleBackgroundTrim(200);
            if (_residentAttempted) _idleProbe.Stop();
            return;
        }
        // Stay at the smaller budget until the next actual foreground frame.
        // Don't reload album art when a game yields focus to another window.
        if (_residentAttempted || IsDesktopLyricsEnabled || _inSizeMove || _isSilentStartup) return;
        bool covered = fullscreen && _coverAnimationsSuspended && GetCoveringWindow() == window;
        var elapsed = now - _quietSince;
        if (fullscreen && !_settings.DeepSaver)
            elapsed = Math.Min(elapsed, now - _fullscreenSince);
        if (!_isInLowPowerBackground && !covered) return;
        bool safe = CanCompactBackground() && !_player.ExclusiveActive &&
                    (!_player.IsPlaying || (_player.Position.TotalSeconds >= 6 &&
                        (_player.Duration - _player.Position).TotalSeconds >= 8));
        if (!AllowResidentRelease(_isInLowPowerBackground, covered, elapsed,
                _lastResidentTrim == 0 ? long.MaxValue : now - _lastResidentTrim,
                Environment.WorkingSet, deep, safe, IsDesktopLyricsEnabled)) return;

        // One advisory trim of this process only. No persistent working-set
        // ceiling, CPU affinity, priority, timer resolution or audio changes.
        // Report residency separately from private commit and owned caches.
        _residentAttempted = true;
        _lastResidentTrim = now;
        long before = Environment.WorkingSet;
        bool ok = ReleaseIdlePages(new IntPtr(-1));
        DiagnosticLogger.Info("Idle", $"One-shot resident trim ok={ok} fullscreen={fullscreen} hidden={_isInLowPowerBackground} beforeMiB={before / IdleMiB}");
        if (_deepIdle) _idleProbe.Stop();
    }
}
