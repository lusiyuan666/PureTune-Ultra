using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // Run on a fresh test window with its own data directory. Fake paused
    // positions keep this deterministic without decoding audio or requesting lyrics.
    internal void CheckDesktopSync(Action<int> pump)
    {
        static void Expect(bool value, string reason)
        {
            if (!value) throw new InvalidOperationException("Desktop lyrics: " + reason);
        }
        static TrackItem Song(long id) => new()
        {
            Source = MusicSource.Local, Id = id, Name = $"桌面测试 {id}", Artists = "本地", DurationMs = 6000
        };
        static List<LyricLine> Lines(bool timed) =>
        [
            new() { Text = "左岸", Translation = "First", Words = timed ?
                [new LyricWord(0, 1, 0, 840), new LyricWord(1, 1, 840, 1160)] : [] },
            new() { Time = TimeSpan.FromSeconds(2), Text = "右岸" }
        ];
        Expect(_desktopLyricsWindow == null && _player.CurrentTrack == null && !_isLyricsViewOpen,
            "requires a new, idle MainWindow");
        var original = _settings.DesktopLyrics;
        var enabled = _settings.DesktopLyricsOnMinimize;
        bool through = _settings.DesktopLyricsClickThrough;
        bool hidden = _settings.HideLyricsInFullscreen, games = _settings.HideLyricsInGames;
        bool line = _settings.LineLyrics, estimate = _settings.EstimateLyricSweep;
        try
        {
            var options = _settings.DesktopLyrics = new DesktopLyricsOptions { Layout = "Single", Sweep = "Real" };
            _settings.HideLyricsInGames = _settings.HideLyricsInFullscreen = false;
            _settings.DesktopLyricsClickThrough = true; // Mouse hover must not count as editing.
            _settings.LineLyrics = true;
            var first = _pendingResumeTrack = Song(81001);
            _pendingResumeSeconds = 2.2;
            OnTrackChanged(first);
            _lyricOffset = TimeSpan.FromMilliseconds(250);
            var originalWords = Lines(true);
            ApplyTrackLyrics(first, originalWords);
            SetDesktopLyricsEnabled(true, false);
            pump(100);
            var window = _desktopLyricsWindow ?? throw new InvalidOperationException("No desktop window");
            Expect(window.IsVisible && !window.IsHitTestVisible && !window.IsRendering, "paused passthrough");
            Expect(_lyrics[0].Words.Count == 0 && ReferenceEquals(_desktopLines, originalWords),
                "real timing lost in main line mode");
            Expect(FindActiveLyric(LyricPlaybackPosition) == 1 && _desktopLyricIndex == 0 &&
                window.ActiveText?.Text == "左岸", "offset or final word cut short");
            UpdateDesktopLyricPosition(TimeSpan.FromSeconds(2.3), discontinuity: true);
            Expect(_desktopLyricIndex == 1 && window.ActiveText?.Text == "右岸", "paused forward seek");
            UpdateDesktopLyricPosition(LyricPlaybackPosition, discontinuity: true);
            Expect(_desktopLyricIndex == 0 && !window.IsRendering, "paused reverse seek");

            window.SelectLayout("Game");
        Expect(ReferenceEquals(_desktopLines, originalWords) && options.Sweep == "Real",
            "static layout rebuilt word cues or changed timing preference");
        UpdateDesktopLyricPosition(TimeSpan.FromSeconds(2.3), discontinuity: true);
        Expect(_desktopLyricIndex == 1 && window.ActiveText?.Text == "右岸" && !window.IsRendering,
            "static seek failed or restarted the word clock");
        window.SelectLayout("Single");
        Expect(_desktopLyricIndex == 0 && options.Sweep == "Real", "static exit lost mode or playback position");

        options.Sweep = "Follow";
            DesktopLyricsOptionsChanged();
            Expect(ReferenceEquals(_desktopLines, _lyrics) && _desktopLyricIndex == 1, "follow line mode");
            _settings.LineLyrics = false;
            _settings.EstimateLyricSweep = false;
            RebuildSweep();
            Expect(ReferenceEquals(_desktopLines, originalWords) && _desktopLyricIndex == 0, "follow real mode");
            options.Sweep = "Line";
            DesktopLyricsOptionsChanged();
            Expect(_desktopLines[0].Words.Count == 0 && _lyrics[0].Words.Count == 2, "desktop-only line mode");

            SetDesktopAlbumColor(Colors.Blue);
            var second = _pendingResumeTrack = Song(81002);
            _pendingResumeSeconds = .4;
            OnTrackChanged(second);
            Expect(_desktopLyricIndex == -1 && _desktopLines.Count == 0 && window.ActiveText == null &&
                _desktopAlbumColor == null, "stale text or artwork on paused switch");
            options.HideWithoutLyrics = true;
            DesktopLyricsOptionsChanged();
            Expect(!window.IsVisible && _desktopWaitingForLyrics, "wait for lyrics while hidden");
            var untimed = Lines(false);
            ApplyTrackLyrics(second, untimed);
            Expect(window.IsVisible && _desktopLyricIndex == 0 && !_desktopWaitingForLyrics, "restore on arrival");
            options.Sweep = "Smart";
            DesktopLyricsOptionsChanged();
            var smart = _desktopLines;
            Expect(smart[0].Words.Count == 2 && _lyrics[0].Words.Count == 0, "estimate without mutating main");
            options.SungColor = "#FFD0AA";
            DesktopLyricsOptionsChanged();
            Expect(ReferenceEquals(_desktopLines, smart), "style change rebuilt timings");
            options.Sweep = "Real";
            DesktopLyricsOptionsChanged();
            Expect(ReferenceEquals(_desktopLines, untimed) && _desktopLines[0].Words.Count == 0 &&
                _lyricsLookup == null, "real fallback should not fetch or infer");

            options.HideOnLyricsPage = _isLyricsViewOpen = true;
            DesktopLyricsOptionsChanged();
            Expect(!window.IsVisible && IsDesktopLyricsEnabled, "temporary hide on lyrics page");
            _isLyricsViewOpen = false;
            CheckDesktopVisibility();
            Expect(window.IsVisible && !window.IsHitTestVisible, "restore when leaving lyrics page");
            options.PauseHideSeconds = 1;
            DesktopLyricsOptionsChanged();
            _desktopPausedAt = Environment.TickCount64 - 1100;
            CheckDesktopVisibility();
            Expect(!window.IsVisible && IsDesktopLyricsEnabled, "pause timeout");
            HandleGlobalHotkeyAction(HotkeyAction.DesktopLyrics);
            Expect(window.IsVisible && window.IsHitTestVisible && !_settings.DesktopLyricsClickThrough &&
                _desktopRevealUntil > Environment.TickCount64 && options.PauseHideSeconds == 1,
                "shortcut should recover without changing auto-hide policy");
            Expect(_desktopSettingsSave?.IsEnabled == true, "pending settings save");
            pump(400);
            Expect(_desktopSettingsSave?.IsEnabled == false, "settings debounce");
            // Exercise the system close path, which does not raise HideRequested.
            window.Close();
            Expect(_desktopLyricsWindow == null && !IsDesktopLyricsEnabled && _desktopLyricIndex == -1 &&
                _desktopSource == null && _desktopLines.Count == 0, "system close left a stale window or cue");
            RestoreDesktopLyrics();
            pump(90);
            Expect(_desktopLyricsWindow is { IsVisible: true, IsHitTestVisible: true } restored &&
                !ReferenceEquals(restored, window) && restored.ActiveText?.Text == untimed[0].Text &&
                _desktopLyricIndex == 0 && ReferenceEquals(_desktopLines, untimed) && _lyricsLookup == null,
                "recovery after system close should restore current song without fetching");
            // The app-level Offline listener rejects any network request, including a cache miss.
            void WaitFor(Func<bool> done)
            {
                var timeout = Stopwatch.StartNew();
                while (!done() && timeout.ElapsedMilliseconds < 5000) pump(25);
                Expect(done(), "offline cover lookup timed out");
            }
            const string url = "https://desktop.invalid/local-test.png";
            var art = Song(81003);
            art.CoverUrl = url;
            _lyricsTarget = art;
            _artworkDeferred = true;
            options.Theme = "Album";
            var miss = RefreshDesktopAlbumColorAsync();
            WaitFor(() => miss.IsCompleted);
            Expect(miss.IsCompletedSuccessfully && _desktopAlbumColor == null, "uncached cover");

            // Reproduce the background cache, where the only copy may be the full disk image.
            var key = SHA256.HashData(Encoding.UTF8.GetBytes(url + "#400"));
            var file = Path.Combine(AppPaths.DataDirectory, "covers", Convert.ToHexString(key.AsSpan(0, 10)).ToLowerInvariant() + ".jpg");
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(BitmapSource.Create(400, 4, 96, 96, PixelFormats.Bgra32,
                null, Enumerable.Repeat(0xffff0000u, 1600).ToArray(), 1600)));
            using (var stream = File.Create(file)) png.Save(stream);
            var stale = RefreshDesktopAlbumColorAsync();
            ++_artworkGeneration;
            SetDesktopAlbumColor(null);
            WaitFor(() => stale.IsCompleted);
            Expect(stale.IsCompletedSuccessfully && _desktopAlbumColor == null, "stale background artwork");
            options.Theme = "Clear";
            DesktopLyricsOptionsChanged();
            options.Theme = "Album";
            DesktopLyricsOptionsChanged();
            WaitFor(() => _desktopAlbumColor.HasValue);
            Expect(_desktopAlbumColor == Colors.Red && _imageCache.TryGetCached(url, 400) == null,
                "switch to album colors did not sample the disk-only artwork or retained the full image");
            Console.WriteLine("PASS desktop sync: independent modes, offsets, paused seeks, switch, hide, recover, debounce, system close, offline album colors");
        }
        finally
        {
            _isLyricsViewOpen = false;
            _artworkDeferred = false;
            _desktopSettingsSave?.Stop();
            SetDesktopLyricsEnabled(false, false);
            _desktopLyricsWindow?.Close();
            _desktopLyricsWindow = null;
            _pendingResumeTrack = null;
            _pendingResumeSeconds = 0;
            _settings.DesktopLyrics = original;
            _settings.DesktopLyricsOnMinimize = enabled;
            _settings.DesktopLyricsClickThrough = through;
            _settings.HideLyricsInFullscreen = hidden;
            _settings.HideLyricsInGames = games;
            _settings.LineLyrics = line;
            _settings.EstimateLyricSweep = estimate;
            ResetEmptyQueue();
            UpdateDesktopLyricsToggleVisual();
        }
    }
}
