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
        var options = _settings.DesktopLyrics = new DesktopLyricsOptions
        {
            Layout = "Single", DimOnPause = false, Opacity = 1, SungColor = "#00FFFF",
            UnsungColor = "#00FFFF", ReducedMotion = true
        };
        _settings.GamePrograms = [];
        _settings.DesktopLyricsClickThrough = true;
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
        void Preferences(bool hideGame)
        {
            ShowGameLyricsBox.IsChecked = !hideGame;
            ShowFullLyricsBox.IsChecked = false;
            ShowGameLyricsBox.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        Preferences(true);
        MiniDesktopLyricsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var window = _desktopLyricsWindow!;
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
                var target = FindFullscreenTarget(true, out bool game);
                SHQueryUserNotificationState(out int state);
                Console.WriteLine($"TITLE class={cls} bounds={rect.Left},{rect.Top},{rect.Right},{rect.Bottom} covers={FullyCovers(mi.rcMonitor,rect)} target={target == fg} game={game} shell={state}");
                if (target != fg) { pump(2000); continue; }
                CheckDesktopVisibility();
                Console.WriteLine($"CHECK both hidden, Single visible={window.IsVisible}");
                if (window.IsVisible) throw new InvalidOperationException("ordinary hide setting not honored");
                bool success = true;
                foreach (var layout in new[] { "Single", "Game" })
                {
                    window.SelectLayout(layout);
                    Preferences(layout == "Game");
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
                Preferences(true);
                pump(600);
                if (GetForegroundWindow() != fg) continue;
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
