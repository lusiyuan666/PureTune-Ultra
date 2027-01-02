using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
            var local = Song(81000);
            _player.SetQueueAndSelect([local], local);
            pump(70);
            Click(MiniAddBtn);
            pump(100);
            Expect(MiniAddCard.IsVisible && MiniLikeBtn.IsVisible && MiniCollectBtn.IsVisible &&
                MiniDownloadButton.IsVisible && !MiniDownloadButton.IsEnabled && MiniCommentsButton.IsVisible, "action menu");
            CloseMiniAdd();
            Expect(!MiniCommentsButton.IsVisible, "comment still on rail");
            _player.ClearQueue();
            var online = new TrackItem { Source = MusicSource.Netease, Id = 1234, DurationMs = 6000 };
            var sample = new Button { DataContext = online };
            DownloadLoaded(sample, new RoutedEventArgs());
            Expect(sample.IsEnabled && sample.IsVisible == false && sample.Visibility == Visibility.Visible, "download eligibility");
            UpdateDownload(online, 36);
            Expect(!sample.IsEnabled && AutomationProperties.GetName(sample).Contains("36%"), "download progress");
            UpdateDownload(online, -2);
            Expect(sample.IsEnabled && AutomationProperties.GetName(sample) == "重新下载", "download retry");
            UpdateDownload(online, 100);
            Expect(AutomationProperties.GetName(sample) == "已下载", "downloaded");
            RenderDownload(sample, local);
            Expect(sample.Visibility == Visibility.Collapsed, "local download hidden");
            DownloadUnloaded(sample, new RoutedEventArgs());
            Console.WriteLine("PASS plus menu, local file, progress, retry and completion");
            var monitor = new RECT { Left = -3840, Top = -120, Right = 0, Bottom = 2040 };
            var near = new RECT { Left = -3838, Top = -119, Right = -1, Bottom = 2038 };
            Expect(DesktopCovers(monitor, near) && !FullyCovers(monitor, near), "desktop-only pixel tolerance");
            near.Bottom -= 40;
            Expect(!DesktopCovers(monitor, near), "visible taskbar treated as fullscreen");
            Console.WriteLine("PASS taskbar exclusion, high-DPI edges");
            var initial = new AppSettings();
            Expect(!initial.HideLyricsInGames && !initial.HideLyricsInFullscreen &&
                !initial.DesktopLyrics.HideOnGame && !initial.DesktopLyrics.HideOnFullscreen,
                "new installs must show desktop lyrics even if the game is not recognized");
            DesktopLyricsOptionsChanged();
            Expect(!options.HideOnGame && !options.HideOnFullscreen && !_settings.HideLyricsInGames &&
                !_settings.HideLyricsInFullscreen, "main preferences did not sync to desktop lyrics");
            _settings.DesktopLyricsClickThrough = true; // Mouse hover must not count as editing.
            _settings.LineLyrics = true;
            var first = _pendingResumeTrack = Song(81001);
            _pendingResumeSeconds = 2.2;
            OnTrackChanged(first);
            _lyricOffset = TimeSpan.FromMilliseconds(250);
            var originalWords = Lines(true);
            ApplyTrackLyrics(first, originalWords);
            static void Click(ButtonBase control) => control.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Click(MiniDesktopLyricsButton);
            Expect(_desktopFocusWatch != 0, "foreground watch missing");
            Expect(DesktopScreenActive.Visibility == Visibility.Visible && DesktopEnabled.IsChecked == true &&
                LyricsDesktopScreenActive.Visibility == Visibility.Visible && LyricsDesktopScreenOutline.Visibility == Visibility.Collapsed &&
                LyricsDesktopScreenActive.Data == DesktopScreenActive.Data && LyricsDesktopScreenOutline.Data == DesktopScreenOutline.Data, "play bar toggle failed to sync");
            foreach (double width in new[] { 920, 940, 1008, 1160 })
            {
                Width = width;
                UpdateTopBarCompactLayout();
                pump(90);
                UpdateLayout();
                Console.WriteLine($"Rail at {ActualWidth} DIP: {MiniProgressTrack.ActualWidth:F1} DIP");
                Expect(MiniDesktopLyricsButton.ActualWidth >= 27 && MiniQualityBadge.ActualWidth >= 35 &&
                    MiniProgressTrack.ActualWidth >= 160 && MiniTransport.ActualWidth + MiniActions.ActualWidth +
                    LyricsEntry.ActualWidth <= NormalPlayerControls.ActualWidth + 1, $"clipped controls at {width}");
                foreach (var button in new[] { MiniQualityBadge, MiniDesktopLyricsButton, MiniAddBtn, QueueBtn })
                {
                    var point = button.TranslatePoint(new Point(button.ActualWidth / 2, button.ActualHeight / 2), NormalPlayerControls);
                    Expect(!IsLyricsEntry(point), $"button opens lyrics at {width}");
                }
            }
            if (Environment.GetCommandLineArgs().Contains("--game-window"))
                CheckGameWindow(pump);
            Click(DesktopLyricsToggleBtn);
            Expect(_desktopFocusWatch == 0, "foreground watch survived desktop close");
            Expect(!IsDesktopLyricsEnabled && DesktopScreenOutline.Visibility == Visibility.Visible &&
                DesktopEnabled.IsChecked == false, "lyrics page switch failed to sync");
            Click(DesktopEnabled);
            pump(100);
            var window = _desktopLyricsWindow ?? throw new InvalidOperationException("No desktop window");
            Expect(window.IsVisible && !window.IsHitTestVisible && !window.IsRendering, "paused passthrough");
            Expect(_lyrics[0].Words.Count == 0 && ReferenceEquals(_desktopLines, originalWords),
                "real timing lost in main line mode");
            // Forced line mode retains the original ending even though word painting is disabled.
            Expect(FindActiveLyric(LyricPlaybackPosition) == 0 && _desktopLyricIndex == 0 &&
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
            SetDesktopLocked(true);
            Expect(options.Locked && DesktopLocked.IsChecked == true, "paused lock");
            HandleGlobalHotkeyAction(HotkeyAction.DesktopLyrics);
            Expect(!options.Locked && DesktopLocked.IsChecked == false, "hotkey did not release lock");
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
            // Open preferences with lyrics disabled, then apply the saved layout live.
            Click(MiniDesktopLyricsButton);
            Click(SettingsBtn);
            pump(300);
            GoToPreference("Games"); pump(90);
            Click(DesktopSettingsEntry);
            pump(120);
            var editor = (DesktopLyricsEditor)DesktopEditorHost.Content;
            Expect(_preferenceId == "Visibility" && !editor.Sections.IsVisible && PinLyricsBox.IsVisible &&
                DesktopEnabled.IsVisible && editor.IsVisible && editor.Sections.Children.Count == 5 && !SettingsScroll.IsVisible &&
                !IsDesktopLyricsEnabled && !_desktopLyricsWindow!.IsVisible, "embedded editor started disabled lyrics");
            static IEnumerable<T> Children<T>(DependencyObject root) where T : DependencyObject
            {
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                {
                    var child = VisualTreeHelper.GetChild(root, i);
                    if (child is T match) yield return match;
                    foreach (var descendant in Children<T>(child)) yield return descendant;
                }
            }
            GoToPreference("Visibility"); pump(60);
            void CheckVisibilityPanel()
            {
                var labels = Children<CheckBox>(editor.VisibilityPage).Select(b => b.Content as string).ToList();
                Expect(!labels.Contains("在已识别的游戏中显示") && !labels.Contains("在其他全屏窗口中显示") &&
                    labels.Contains("全屏时临时将歌词移到另一块屏幕") && labels.Contains("打开主歌词页时隐藏") &&
                    labels.Contains("没有歌词时隐藏"), "one fullscreen policy with independent visibility controls");
            }
            CheckVisibilityPanel();
            var alternate = Children<CheckBox>(editor.VisibilityPage).Single(b => Equals(b.Content, "全屏时临时将歌词移到另一块屏幕"));
            bool oldAlternate = options.AlternateScreenOnFullscreen;
            bool pinned = _settings.PinDesktopLyrics;
            foreach (bool move in new[] { !oldAlternate, oldAlternate })
            {
                alternate.IsChecked = move;
                Click(alternate);
                foreach (bool value in new[] { !pinned, pinned })
                {
                    PinLyricsBox.IsChecked = value;
                    Click(PinLyricsBox);
                    Expect(_settings.PinDesktopLyrics == value && options.AlternateScreenOnFullscreen == move &&
                        alternate.IsChecked == move, "pinning changed display placement");
                }
            }
            GoToPreference("Layout"); pump(60);
            Children<RadioButton>(editor.LayoutPage).Single(b => AutomationProperties.GetName(b) == "游戏静态").IsChecked = true;
            GoToPreference("Visibility"); pump(60);
            CheckVisibilityPanel();
            GoToPreference("Layout"); pump(60);
            Expect(options.Layout == "Game" && !IsDesktopLyricsEnabled, "offline layout edit");
            Click(DesktopEnabled);
            var active = _desktopLyricsWindow!;
            Expect(active.IsVisible && DesktopScreenActive.Visibility == Visibility.Visible, "enable in editor");
            DesktopLocked.IsChecked = true;
            Click(DesktopLocked);
            Expect(!active.IsHitTestVisible && options.Locked && FindName("DesktopPassThrough") == null &&
                DesktopEditorHost.Content == editor && !_settings.DesktopLyricsClickThrough, "embedded lock");
            DesktopLocked.IsChecked = false;
            Click(DesktopLocked);
            Expect(active.IsHitTestVisible && !options.Locked && !_settings.DesktopLyricsClickThrough, "embedded unlock");
            Click(DesktopLyricsLockBtn);
            Expect(options.Locked && !active.IsHitTestVisible, "lyric toolbar lock");
            Click(DesktopLyricsLockBtn);
            Expect(!options.Locked && active.IsHitTestVisible, "one-click unlock");
            active.SelectLayout("Single");
            Expect(DesktopSettingsSummary.Text.Contains("极简单行") && DesktopEditorHost.Content != editor,
                "toolbar did not refresh embedded editor");
            Click(DesktopSettingsBack);
            Expect(_preferenceId == "Games" && SettingsScroll.IsVisible && DesktopEditorHost.Content == null &&
                active.FocusEmbeddedPreferences == null, "settings navigation left editor attached");
            Click(DesktopSettingsEntry);
            CloseSettingsPanel();
            pump(340);
            Expect(!SettingsOverlay.IsVisible && DesktopEditorHost.Content == null, "stale editor after close");
            Console.WriteLine("PASS play bar 920–1160 DIP, settings navigation, live editing, unlock and recovery");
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
