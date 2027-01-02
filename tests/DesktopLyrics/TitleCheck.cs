using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // Opt-in observation of the title screen only. No game input, injection,
    // screenshots on disk, credential access or changes to the game's settings.
    private void CheckNarakaTitle(Action<int> pump)
    {
        bool observeSwitch = Environment.GetCommandLineArgs().Contains("--observe-switch");
        if (observeSwitch)
        {
            Title = "PureTune QA switch focus";
            Opacity = 1;
        }
        var options = _settings.DesktopLyrics = new DesktopLyricsOptions
        {
            Layout = "Single", DimOnPause = false, Opacity = 1, SungColor = "#00FFFF",
            UnsungColor = "#00FFFF", ReducedMotion = true
        };
        _settings.GamePrograms = [];
        _settings.DesktopLyricsClickThrough = _settings.PinDesktopLyrics = false;
        _settings.LineLyrics = true;
        var track = _pendingResumeTrack = new TrackItem
        {
            Source = MusicSource.Local, Id = 85010, Name = "PureTune 测试", Artists = "本地", DurationMs = 9000
        };
        _pendingResumeSeconds = .5;
        OnTrackChanged(track);
        ApplyTrackLyrics(track, [
            new LyricLine { Text = "PureTune   ·   游戏歌词测试   01" },
            new LyricLine { Time = TimeSpan.FromSeconds(4), Text = "PureTune   ·   切换歌词测试   02" }
        ]);
        // Click from a fresh profile while the game already owns the foreground.
        MiniDesktopLyricsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var window = _desktopLyricsWindow ?? throw new InvalidOperationException("Default toggle failed to create lyrics");
        _desktopRevealUntil = 0;
        Console.WriteLine("Waiting for the foreground Naraka title");
        var clock = Stopwatch.StartNew();
        bool IsGame(nint fg)
        {
            if (fg == 0 || GetWindowThreadProcessId(fg, out uint pid) == 0) return false;
            try { using var p = Process.GetProcessById((int)pid);
                return p.ProcessName.Equals("NarakaBladepoint", StringComparison.OrdinalIgnoreCase); }
            catch (Exception e) when (e is ArgumentException or System.ComponentModel.Win32Exception or InvalidOperationException)
            { return false; }
        }
        try
        {
            int rounds = 0, passed = 0;
            while (clock.Elapsed.TotalSeconds < 150 && rounds < 4)
            {
                pump(500);
                var fg = GetForegroundWindow();
                if (!IsGame(fg)) continue;
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (!GetMonitorInfo(MonitorFromWindow(fg, 0), ref mi) || !TryGetVisibleBounds(fg, out var rect)) continue;
                int len = GetClassName(fg, _fgClassBuf, _fgClassBuf.Length);
                string cls = new(_fgClassBuf, 0, len);
                var target = FindFullscreenTarget(true);
                SHQueryUserNotificationState(out int state);
                Console.WriteLine($"TITLE class={cls} bounds={rect.Left},{rect.Top},{rect.Right},{rect.Bottom} covers={FullyCovers(mi.rcMonitor,rect)} fg={fg} target={target == fg} shell={state} exclusiveOwner={HasExclusiveOwner()}");
                if (target != fg) { pump(2000); continue; }
                CheckDesktopVisibility();
                if (rounds == 0)
                {
                    pump(600);
                    int first = window.ActiveText == null ? 0 : GamePixelChecks.BrightPixels(window.ActiveText, true);
                    Console.WriteLine($"TITLE default single-click visible={window.IsVisible} cyan={first}");
                    if (GetForegroundWindow() != fg) continue;
                    if (!window.IsVisible || first <= 150)
                        throw new InvalidOperationException("Default one-click lyrics not visible over game");
                }
                // All four old visibility combinations. Toggle via the playback
                // bar, including an actual off interval as a negative control.
                SetDesktopLyricsEnabled(false, false);
                pump(200);
                if (window.IsVisible) throw new InvalidOperationException("Lyrics remained visible while off");
                options.HideOnGame = (rounds & 1) != 0;
                options.HideOnFullscreen = (rounds & 2) != 0;
                DesktopLyricsOptionsChanged();
                MiniDesktopLyricsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                pump(350);
                Console.WriteLine($"CHECK legacy(game,full)=({options.HideOnGame},{options.HideOnFullscreen}) visible={window.IsVisible}");
                if (!window.IsVisible) throw new InvalidOperationException("Legacy rule hid lyrics");
                bool success = true;
                foreach (var layout in new[] { "Single", "Game" })
                {
                    window.SelectLayout(layout);
                    pump(450);
                    foreach (bool cyan in new[] { true, false })
                    {
                        var color = cyan ? "#00FFFF" : "#FF00FF";
                        options.SungColor = options.UnsungColor = color;
                        window.OptionsUpdated();
                        UpdateDesktopLyricPosition(TimeSpan.FromSeconds(cyan ? .5 : 4.5), discontinuity: true);
                        pump(550);
                        var label = window.ActiveText;
                        if (GetForegroundWindow() != fg || !IsGame(fg)) { success = false; break; }
                        bool shown = window.IsVisible && label?.IsVisible == true && window.Topmost && !window.IsHitTestVisible;
                        int match = shown ? GamePixelChecks.BrightPixels(label!, cyan) : 0;
                        int other = shown && GetForegroundWindow() == fg ? GamePixelChecks.BrightPixels(label!, !cyan) : 0;
                        string marker = cyan ? "01" : "02";
                        bool good = shown && GetForegroundWindow() == fg && match > other + 150 &&
                            label!.Text.EndsWith(marker, StringComparison.Ordinal);
                        Console.WriteLine($"TITLE round={rounds+1} layout={layout} shown={shown} cyan={cyan} expectedPixels={match} opposite={other} valid={good}");
                        success &= good;
                    }
                    if (GetForegroundWindow() != fg) break;
                }
                window.SelectLayout("Single");
                if (_settings.PinDesktopLyrics || _settings.DesktopLyricsClickThrough)
                    throw new InvalidOperationException("Temporary overlay changed user preferences");
                pump(600);
                if (GetForegroundWindow() != fg) continue;
                if (observeSwitch)
                {
                    // Operator changes foreground normally. Never focus or send input to a game.
                    var layout = rounds % 2 == 0 ? "Single" : "Game";
                    window.SelectLayout(layout);
                    options.SungColor = options.UnsungColor = "#00FFFF";
                    window.OptionsUpdated();
                    UpdateDesktopLyricPosition(TimeSpan.FromSeconds(.5), discontinuity: true);
                    pump(300);
                    void Until(Func<bool> condition, string reason)
                    {
                        var elapsed = Stopwatch.StartNew();
                        while (!condition() && elapsed.Elapsed.TotalSeconds < 40) pump(20);
                        if (!condition()) throw new InvalidOperationException(reason);
                    }
                    Console.WriteLine($"SWITCH-OUT {rounds} {layout}");
                    Until(() => GetForegroundWindow() != fg && !window.Topmost && window.IsHitTestVisible,
                        "Did not restore normal preferences after switching out");
                    Console.WriteLine($"RETURN {rounds} {layout}");
                    Until(() => GetForegroundWindow() == fg && window.Topmost && !window.IsHitTestVisible,
                        "Did not restore lyrics after switching back");
                    pump(500);
                    int ink = window.ActiveText == null ? 0 : GamePixelChecks.BrightPixels(window.ActiveText, true);
                    var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                    bool noFocus = (GetExtendedStyle(hwnd, -20) & 0x08000028) == 0x08000028;
                    bool hit = GetWindowRect(hwnd, out var bounds) &&
                        GetWindowThreadProcessId(WindowFromPoint(new System.Drawing.Point(
                            (bounds.Left + bounds.Right) / 2, (bounds.Top + bounds.Bottom) / 2)), out var actual) != 0 &&
                        GetWindowThreadProcessId(fg, out var expected) != 0 && actual == expected;
                    Console.WriteLine($"RETURNED {rounds} {layout} cyan={ink} passThrough={hit} noActivate={noFocus} sameForeground={GetForegroundWindow() == fg}");
                    success &= ink > 150 && hit && noFocus && GetForegroundWindow() == fg;
                }
                if (success) passed++;
                rounds++;
            }
            Console.WriteLine($"NARAKA completed={rounds} passed={passed}");
            if (passed < 4) throw new InvalidOperationException("Missing title screen samples or lyric pixels");
        }
        finally
        {
            SetDesktopLyricsEnabled(false, false);
            window.Close();
        }
    }
}
