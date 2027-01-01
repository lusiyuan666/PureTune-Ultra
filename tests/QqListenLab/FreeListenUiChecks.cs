using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

// Compiled only by QqListenLab.targets. Synthetic accounts and in-memory replies only.
public partial class MainWindow
{
    internal MainWindow(QQMusicApiClient qq, NeteaseApiClient cloud) : this()
    {
        _qq = qq;
        _api = cloud;
        Loaded -= MainWindow_Loaded;
        ContentRendered -= AfterInitialLayout;
        _fullscreenWatchTimer.Stop();
        ShowActivated = ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = Top = -15000;
        Width = 1100;
        Height = 740;
        _settings.ReportQqListening = _settings.ReportNeteaseListening = false;
    }

    protected override void OnSourceInitialized(EventArgs e) => ApplyTextDpi(VisualTreeHelper.GetDpi(this));

    private static void Snapshot(FrameworkElement control, string path)
    {
        control.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(1.5 * control.ActualWidth),
            (int)Math.Ceiling(1.5 * control.ActualHeight), 144, 144, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            var bounds = new Rect(new Point(), control.RenderSize);
            drawing.DrawRectangle(Brushes.WhiteSmoke, null, bounds);
            drawing.DrawRectangle(new VisualBrush(control) { Stretch = Stretch.Fill }, null, bounds);
        }
        image.Render(visual);
        var png = new PngBitmapEncoder();
        var bytes = new byte[image.PixelWidth * image.PixelHeight * 4];
        image.CopyPixels(bytes, image.PixelWidth * 4, 0);
        if (!bytes.Any(v => v < 220)) throw new InvalidOperationException("Empty WPF rendering " + Path.GetFileName(path));
        png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(path);
        png.Save(file);
    }

    // Only one second-level page is mounted at a time. Check the requested
    // controls on their own page, including when switching between providers.
    private void VisitLabPage(string page, FrameworkElement target, Action<int> pump)
    {
        if (!_isSettingsOpen) SettingsBtn_Click(SettingsBtn, new RoutedEventArgs());
        if (!GoToPreference(page)) throw new InvalidOperationException("Cannot navigate to " + page);
        pump(85);
        UpdateLayout();
        if (!target.IsVisible || target.ActualWidth <= 0 || _preferenceId != page)
            throw new InvalidOperationException("Missing controls on " + page);
    }

    private void VerifyBadgeRows(string dir, Action<int> pump)
    {
        var song = QqListenChecks.Song();
        song.Name = "晚风来信";
        song.Artists = "演示歌手";
        song.Album = "春日来信";
        song.CoverUrl = OfflineArtwork.QqAlbum("DemoQ1234");
        song.DurationMs = 52245;
        song.Fee = 1;
        var other = new TrackItem { Id = 300, Name = "春日回声", Artists = "演示歌手",
            Source = MusicSource.Netease, DurationMs = 90000, Album = "春日来信", Fee = 1 };
        var owners = SnapshotOwners();
        var ready = InitializeOfflineBadgesAsync();
        for (int i = 0; !ready.IsCompleted && i < 200; i++) pump(15);
        ready.GetAwaiter().GetResult();
        var rows = new StackPanel { Width = 720, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left, Background = FindResource("ThemeSurfaceBrush") as Brush };
        FrameworkElement Add(TrackItem data)
        {
            var content = (FrameworkElement)TracksListBox.ItemTemplate.LoadContent();
            content.DataContext = data;
            content.Margin = new Thickness(0, 7, 10, 7);
            rows.Children.Add(content);
            return content;
        }
        static System.Windows.Shapes.Path? FindBadge(DependencyObject parent)
        {
            if (parent is System.Windows.Shapes.Path { ToolTip: "免费离线缓存 · 可离线播放" } badge) return badge;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (FindBadge(VisualTreeHelper.GetChild(parent, i)) is { } child) return child;
            return null;
        }
        static TextBlock? FindLabel(DependencyObject parent)
        {
            if (parent is TextBlock { Tag: SongAccessIssue } label) return label;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (FindLabel(VisualTreeHelper.GetChild(parent, i)) is { } child) return child;
            return null;
        }
        MainContentContainer.Children.Add(rows);
        try
        {
            var cached = Add(song);
            var missing = Add(other);
            pump(80);
            void Check(bool visible, string step)
            {
                pump(60);
                if (FindBadge(cached)?.Visibility != (visible ? Visibility.Visible : Visibility.Collapsed) ||
                    FindBadge(missing)?.Visibility != Visibility.Collapsed)
                    throw new InvalidOperationException("Badge rows: " + step);
            }
            Check(false, "before save");
            var audio = SilentAudio();
            var asset = new FreeSnapshotAsset(new Uri("https://example.invalid/test.mp3"), ".mp3", audio.Length, 52245);
            var saved = _freeSnapshots.SaveAsync(song, owners.Qq, asset, (_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(audio) }),
                () => true, null, default, 16);
            for (int i = 0; !saved.IsCompleted && i < 300; i++) pump(15);
            if (saved.GetAwaiter().GetResult().Status != FreeSnapshotSaveStatus.Added)
                throw new InvalidOperationException("Fixture save failed");
            Check(true, "after save");
            Snapshot(rows, Path.Combine(dir, "offline-badge.png"));
            NoteCacheIssue(other, SongAccessIssue.Trial);
            NoteCacheIssue(song, SongAccessIssue.Unknown);
            pump(80);
            if (FindLabel(cached) != null || FindLabel(missing) is not { Text: "仅试听", Visibility: Visibility.Visible })
                throw new InvalidOperationException("Badge rows: reason must be scoped to the failed row");
            Snapshot(rows, Path.Combine(dir, "offline-reason.png"));
            SetSongMenuTrack(other, false);
            if (CacheReasonAction.Visibility != Visibility.Visible || CacheReasonAction.Content is not "仅试听 · 查看原因")
                throw new InvalidOperationException("Badge rows: reason action");
            CacheReasonAction.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, CacheReasonAction));
            for (int i = 0; !CacheReasonAction.IsEnabled && i < 200; i++) pump(15);
            pump(60);
            if (FindLabel(missing)?.Text != "付费专辑" || CacheReasonAction.Content is not "付费专辑 · 查看原因")
                throw new InvalidOperationException("Manual on-demand catalogue check");
            Snapshot(SongMenuTrack, Path.Combine(dir, "offline-menu.png"));
            NoteCacheIssue(other, null);
            NoteCacheIssue(song, null);
            SetSongMenuTrack(song, false);
            pump(80);
            if (FindLabel(missing) != null || CacheReasonAction.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Badge rows: stale failure");
            Console.WriteLine("PASS song issue row, menu action, cached priority and retry clearing");
            SetValue(OfflineBadgesProperty, new SnapshotBadgeState(_freeSnapshots, new("guest", "guest")));
            Check(false, "switch account");
            RefreshOfflineBadges();
            Check(true, "restore owner");
            cached.DataContext = other;
            Check(false, "row recycled");
            cached.DataContext = song;
            Check(true, "row reused");
            other.DurationMs = 52245;
            other.CoverUrl = "https://p3.music.126.net/DemoCover==/300.jpg";
            var secondSave = _freeSnapshots.SaveAsync(other, owners.Netease, asset, (_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(audio) }),
                () => true, null, default, 16);
            for (int i = 0; !secondSave.IsCompleted && i < 200; i++) pump(15);
            if (secondSave.GetAwaiter().GetResult().Status != FreeSnapshotSaveStatus.Added)
                throw new InvalidOperationException("Second platform save");
            UpdateFreeSnapshotUi();
            pump(80);
            VisitLabPage("Snapshots", NeteaseSnapshotCard, pump);
            if (!QqSnapshotCard.IsVisible || SnapshotLoginHint.IsVisible || !SnapshotGuide.IsVisible ||
                QqSnapshotCard.TranslatePoint(new Point(), FreeSnapshotPanel).Y <
                NeteaseSnapshotCard.TranslatePoint(new Point(), FreeSnapshotPanel).Y + NeteaseSnapshotCard.ActualHeight)
                throw new InvalidOperationException("Shared snapshot page must show both cards without overlap");
            Snapshot(FreeSnapshotPanel, Path.Combine(dir, "snapshot-both.png"));
            VisitLabPage("Storage", ShowOfflineList, pump);
            ShowOfflineList.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, ShowOfflineList));
            for (int i = 0; OfflineList.Items.Count != 2 && i < 200; i++) pump(15);
            if (OfflineList.Items.Count != 2 || SnapshotListTitle.Text != "全部离线歌曲（2 首）")
                throw new InvalidOperationException("Combined offline catalog count");
            var pair = OfflineList.Items.Cast<TrackItem>().ToList();
            // The settings promise applies to saved snapshots, even without another ad or stream request.
            foreach (var track in pair)
            {
                if (!track.OfflineOnly) throw new InvalidOperationException("Expected a local-only entry");
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var read = ResolveWithOfflineAsync(track, CapturePlaybackKey(track), CancellationToken.None);
                    for (int i = 0; !read.IsCompleted && i < 200; i++) pump(15);
                    if (!read.IsCompleted) throw new TimeoutException("Resolve saved snapshot");
                    var replay = read.GetAwaiter().GetResult();
                    if (replay.Key.SnapshotGeneration == null || replay.Url is not { } path ||
                        !File.Exists(path) || !File.ReadAllBytes(path).SequenceEqual(audio))
                        throw new InvalidOperationException($"Saved snapshot replay {track.Source} #{attempt + 1}");
                }
            }
            Console.WriteLine("PASS two offline resolutions per provider, original synthetic bytes");
            if (pair.Single(t => t.Source == MusicSource.QQ).CoverUrl != song.CoverUrl ||
                pair.Single(t => t.Source == MusicSource.Netease).CoverUrl != other.CoverUrl)
                throw new InvalidOperationException("Offline artwork lost between save and list");
            pair[1].Name = new string('歌', 92);
            OfflineList.ItemsSource = pair;
            pump(130);
            OfflineList.BringIntoView();
            pump(230);
            static Button? RowButton(DependencyObject parent)
            {
                if (parent is Button button) return button;
                for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                    if (RowButton(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
                return null;
            }
            var starts = new List<double>();
            for (int i = 0; i < 2; i++)
            {
                var item = OfflineList.ItemContainerGenerator.ContainerFromIndex(i);
                if (item == null || RowButton(item)?.Content is not Grid grid ||
                    grid.Children[1] is not TextBlock { TextTrimming: TextTrimming.CharacterEllipsis } title ||
                    grid.Children[3] is not TextBlock duration ||
                    duration.TranslatePoint(new Point(duration.ActualWidth, 0), OfflineList).X > OfflineList.ActualWidth + 1)
                    throw new InvalidOperationException("Offline row overflow");
                starts.Add(title.TranslatePoint(new Point(), OfflineList).X);
            }
            if (Math.Abs(starts[0] - starts[1]) > 0.5 || starts[0] is < 15 or > 42)
                throw new InvalidOperationException("Offline row alignment");
            Snapshot(OfflineList, Path.Combine(dir, "offline-list.png"));
            var artworkSample = File.ReadAllBytes(Path.Combine(dir, "offline-badge.png"));
            var verifyFiles = VerifyCoverFilesAsync(dir, artworkSample);
            for (int i = 0; !verifyFiles.IsCompleted && i < 200; ++i) pump(15);
            if (!verifyFiles.IsCompleted) throw new TimeoutException("Verify cover files");
            verifyFiles.GetAwaiter().GetResult();
            foreach (var track in pair)
            {
                var url = track.CoverUrl + (track.Source == MusicSource.Netease ? "?param=400y400" : "");
                var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url + "#400"));
                var file = Convert.ToHexString(hash.AsSpan(0, 10)).ToLowerInvariant() + ".jpg";
                File.Copy(Path.Combine(dir, "offline-badge.png"), Path.Combine(AppPaths.DataDirectory, "covers", file), true);
                MiniCoverImage.Source = BigCoverImage.Source = null;
                var load = LoadArtworkAndAmbientAsync(track, default);
                for (int i = 0; !load.IsCompleted && i < 300; i++) pump(15);
                if (!load.IsCompleted) throw new TimeoutException("Load offline cover");
                load.GetAwaiter().GetResult();
                if (MiniCoverImage.Source == null || BigCoverImage.Source == null)
                    throw new InvalidOperationException("Missing offline cover on " + track.Source);
            }
            var noArt = new TrackItem { Id = 0, Source = MusicSource.QQ, OfflineOnly = true, Name = "No album" };
            var fallback = LoadArtworkAndAmbientAsync(noArt, default);
            for (int i = 0; !fallback.IsCompleted && i < 200; i++) pump(15);
            if (!fallback.IsCompleted) throw new TimeoutException("Missing cover fallback");
            fallback.GetAwaiter().GetResult();
            if (!ReferenceEquals(MiniCoverImage.Source, GetLocalMusicArtwork()) ||
                !ReferenceEquals(BigCoverImage.Source, GetLocalMusicArtwork()))
                throw new InvalidOperationException("Offline track without album must replace previous artwork");
            HideOfflineList();
            Console.WriteLine($"PASS offline covers for QQ and Netease, aligned titles at {starts[0]}");
            // Same-account upgrade and switching from a free account to a different subscriber.
            var initialId = _qq.AccountId;
            var initialScope = ScopeFor(MusicSource.QQ);
            var initialLimit = _settings.SnapshotLimit(MusicSource.QQ);
            void SwitchAccount(string id, bool paid = true)
            {
                QqListenChecks.Login(_qq, id, member: paid);
                RefreshFreeListenAccounts();
                pump(115);
                UpdateLayout();
            }
            static void Press(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, b));
            Button PriorAccountButton()
            {
                UpdateLayout();
                return RowButton(QqSnapshotHistory) ?? throw new InvalidOperationException("Missing history action");
            }
            _api.CurrentUser.VipType = 11;
            SwitchAccount(initialId);
            VisitLabPage("Snapshots", FreeListenSettings, pump);
            if (!FreeListenSettings.IsVisible || !QqFreeListenRow.IsVisible || !NeteaseFreeListenRow.IsVisible ||
                !QqMemberNotice.IsVisible || !NeteaseMemberNotice.IsVisible ||
                QqFreeListenOptions.IsEnabled || NeteaseFreeListenOptions.IsEnabled ||
                QqAutoCache.IsChecked == true || NeteaseAutoCache.IsChecked == true ||
                QqSnapshotAutoBox.IsChecked == true || NeteaseSnapshotAutoBox.IsChecked == true ||
                FreeListenCountdownBox.IsEnabled || FreeListenCountdownBox.IsChecked == true ||
                !QqSnapshotView.IsEnabled || !QqSnapshotClear.IsEnabled || !NeteaseSnapshotView.IsEnabled ||
                !NeteaseSnapshotClear.IsEnabled || !QqSnapshotApply.IsEnabled || !NeteaseSnapshotApply.IsEnabled)
                throw new InvalidOperationException("Paid users must retain controls for their own cache");
            foreach (var group in new[] { QqFreeListenOptions, NeteaseFreeListenOptions })
                foreach (Button option in group.Children)
                    if ((System.Windows.Automation.AutomationProperties.GetItemStatus(option) == "已选中") !=
                        (option.Tag as string == "Off"))
                        throw new InvalidOperationException("Paid option must visibly select Off");
            Press(QqFreeListenOptions.Children.OfType<Button>().Single(b => b.Tag as string == "Global"));
            Snapshot(FreeSnapshotPanel, Path.Combine(dir, "member-free.png"));
            VisitLabPage("Snapshots", QqSnapshotCard, pump);
            Press(QqSnapshotStart);
            if (ScopeFor(MusicSource.QQ) != initialScope || FreeListenEnabled(MusicSource.QQ) ||
                _freeSnapshotRuns.Count != 0 || CacheChoiceFor(MusicSource.QQ)?.Snapshots != true)
                throw new InvalidOperationException("Membership must suppress transfers without changing preferences");
            QqSnapshotLimit.Text = "4";
            Press(QqSnapshotApply);
            if (_settings.SnapshotLimit(MusicSource.QQ) != 4096) throw new InvalidOperationException("Paid limit");
            QqSnapshotLimit.Text = (initialLimit / 1024m).ToString(System.Globalization.CultureInfo.InvariantCulture);
            Press(QqSnapshotApply);
            VisitLabPage("Snapshots", NeteaseSnapshotCard, pump);
            Press(NeteaseSnapshotView);
            if (_preferenceId != "Storage") throw new InvalidOperationException("NetEase list navigation");
            for (int i = 0; OfflineList.Items.Count != 1 && i < 200; i++) pump(15);
            if (OfflineList.Items.Count != 1 || OfflineList.Items[0] is not TrackItem { Source: MusicSource.Netease })
                throw new InvalidOperationException("Paid NetEase account should see its own cached songs");
            VisitLabPage("Snapshots", QqSnapshotCard, pump);
            SwitchAccount("987654");
            var memberOwners = SnapshotOwners();
            if (_catalogVisible || QqSnapshotClear.IsEnabled || QqSnapshotView.IsEnabled ||
                !QqSnapshotHistory.IsVisible || QqSnapshotHistory.Items.Count != 1 ||
                _freeSnapshots.ListOffline(OfflineOwners.Only(MusicSource.QQ, memberOwners.Qq)).Count != 0 ||
                !_freeSnapshots.HasOfflineBadge(song, owners) || _freeSnapshots.HasOfflineBadge(song, memberOwners))
                throw new InvalidOperationException("Switching accounts must hide other users' song lists");
            var label = QqSnapshotHistory.Items[0].ToString() ?? "";
            if (!label.Contains("历史账号") || !label.Contains("1 首") || label.Contains(song.Name) ||
                label.Contains(owners.Qq) || label.Contains(initialId))
                throw new InvalidOperationException("Only anonymous storage usage belongs in history");
            Snapshot(QqSnapshotCard, Path.Combine(dir, "member-storage.png"));
            Press(PriorAccountButton());
            pump(75);
            if (!_freeSnapshots.HasOfflineBadge(song, owners) || (string)PriorAccountButton().Content != "确认清理")
                throw new InvalidOperationException("History needs confirmation");
            SwitchAccount("987655");
            if ((string)PriorAccountButton().Content != "清理历史缓存")
                throw new InvalidOperationException("Confirmation must not follow the new account");
            Press(PriorAccountButton());
            pump(65);
            if (!_freeSnapshots.HasOfflineBadge(song, owners)) throw new InvalidOperationException("Stale confirmation");
            CloseSettingsPanel();
            pump(240);
            SettingsBtn_Click(SettingsBtn, new RoutedEventArgs());
            pump(350);
            if ((string)PriorAccountButton().Content != "清理历史缓存")
                throw new InvalidOperationException("Closing settings must cancel history confirmation");
            Press(PriorAccountButton());
            pump(70);
            var expired = _clearConfirmation[MusicSource.QQ];
            expired.Deadline = Environment.TickCount64 - 1;
            _clearConfirmation[MusicSource.QQ] = expired;
            Press(PriorAccountButton());
            pump(80);
            if (!_freeSnapshots.HasOfflineBadge(song, owners))
                throw new InvalidOperationException("Expired history confirmation must not remove files");
            SwitchAccount("987654", false);
            var seed = _freeSnapshots.SaveAsync(song, memberOwners.Qq, asset, (_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(audio) }),
                () => true, null, default, 16);
            for (int i = 0; !seed.IsCompleted && i < 200; ++i) pump(15);
            if (seed.GetAwaiter().GetResult().Status != FreeSnapshotSaveStatus.Added)
                throw new InvalidOperationException("Seed prior QQ account");
            SwitchAccount(initialId);
            if (!QqSnapshotView.IsEnabled || !QqSnapshotClear.IsEnabled || !QqSnapshotHistory.IsVisible)
                throw new InvalidOperationException("Show own and historical storage separately");
            Press(PriorAccountButton());
            pump(70);
            Press(PriorAccountButton());
            for (int i = 0; _clearingFreeSnapshots.Count > 0 && i < 200; i++) pump(15);
            if (_freeSnapshots.HasOfflineBadge(song, memberOwners) || !_freeSnapshots.HasOfflineBadge(song, owners) ||
                !_freeSnapshots.HasOfflineBadge(other, owners) || QqSnapshotHistory.IsVisible)
                throw new InvalidOperationException("History clear must preserve current account and other provider");
            Console.WriteLine("PASS member controls, anonymous per-account history, retarget prevention and scoped removal");
            QqSnapshotView.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, QqSnapshotView));
            for (int i = 0; OfflineList.Items.Count != 1 && i < 200; i++) pump(15);
            if (OfflineList.Items.Count != 1 || OfflineList.Items[0] is not TrackItem { Source: MusicSource.QQ } ||
                !SnapshotListTitle.Text.Contains("权益期快照（1 首）"))
                throw new InvalidOperationException("Filtered QQ list");
            if (_preferenceId != "Storage") throw new InvalidOperationException("QQ list navigation");
            VisitLabPage("Snapshots", QqSnapshotCard, pump);
            QqSnapshotClear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, QqSnapshotClear));
            pump(60);
            if (!_freeSnapshots.HasOfflineBadge(song, owners) || !_freeSnapshots.HasOfflineBadge(other, owners))
                throw new InvalidOperationException("First clear click must not remove any files");
            CloseSettingsPanel();
            pump(240);
            VisitLabPage("Snapshots", QqSnapshotCard, pump);
            QqSnapshotClear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, QqSnapshotClear));
            pump(80);
            if (!_freeSnapshots.HasOfflineBadge(song, owners) || !_freeSnapshots.HasOfflineBadge(other, owners))
                throw new InvalidOperationException("Closing settings must cancel the previous clear confirmation");
            QqSnapshotClear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, QqSnapshotClear));
            for (int i = 0; _clearingFreeSnapshots.Count > 0 && i < 200; i++) pump(15);
            if (_freeSnapshots.HasOfflineBadge(song, owners) || !_freeSnapshots.HasOfflineBadge(other, owners))
                throw new InvalidOperationException("Clearing QQ must leave Netease intact");
            _api.CurrentUser.VipType = 0;
            SwitchAccount(initialId, false);
            if (!QqFreeListenOptions.IsEnabled || !NeteaseFreeListenOptions.IsEnabled ||
                !FreeListenEnabled(MusicSource.QQ) || !QqSnapshotStart.IsEnabled ||
                QqSnapshotAutoBox.IsChecked != true || QqMemberNotice.IsVisible)
                throw new InvalidOperationException("Free settings not restored");
            _freeSnapshots.ClearFor(OfflineOwners.Only(MusicSource.Netease, owners.Netease));
            Check(false, "clear");
            CloseSettingsPanel();
            pump(220);
            Console.WriteLine("PASS platform controls, filtered count, two-click clear and cancellation on close");
            Console.WriteLine("PASS offline badge: visible rows, clear, account switch and recycled rows");
        }
        finally { MainContentContainer.Children.Remove(rows); }
    }

    private sealed class ArtworkFixture(byte[] image) : HttpMessageHandler
    {
        internal int Requests;
        internal bool ErrorsOnly;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            ++Requests;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(ErrorsOnly || Requests == 1 ? "<html>Not a cover</html>"u8.ToArray() : image)
            });
        }
    }

    private static async Task VerifyCoverFilesAsync(string dir, byte[] image)
    {
        const string url = "https://p3.music.126.net/DemoCover==/300.jpg";
        string folder = Path.Combine(dir, "cover-checks");
        string Key(int size)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes($"{url}?param={size}y{size}#{size}");
            return Path.Combine(folder, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)
                .AsSpan(0, 10)).ToLowerInvariant() + ".jpg");
        }

        var handler = new ArtworkFixture(image);
        using (var cache = new ImageCacheService(folder, handler))
        {
            File.WriteAllBytes(Key(80), image);
            if ((await cache.ReadOfflinePreviewAsync(url, default))?.PixelWidth != 80)
                throw new InvalidOperationException("Missing 80px disk preview");
            File.WriteAllBytes(Key(400), [1, 2]);
            if (await cache.GetImageAsync(url, 400) == null || handler.Requests != 2 ||
                !File.ReadAllBytes(Key(400)).SequenceEqual(image))
                throw new InvalidOperationException("Corrupt artwork should fall back to the next CDN");
            handler.ErrorsOnly = true;
            if (await cache.GetImageAsync(url, 240) != null || File.Exists(Key(240)) ||
                Directory.EnumerateFiles(folder, "*.tmp").Any())
                throw new InvalidOperationException("A failed cover must not persist");
        }

        var offline = new ArtworkFixture(image) { ErrorsOnly = true };
        using var reopened = new ImageCacheService(folder, offline);
        if (await reopened.GetImageAsync(url, 400) == null || offline.Requests != 0)
            throw new InvalidOperationException("Repaired image did not survive restart");
        Console.WriteLine("PASS offline previews, corrupt image repair, invalid HTTP 200 and restart");
    }

    private static byte[] SilentAudio()
    {
        var audio = new byte[834000];
        for (int i = 0; i < audio.Length; i += 417)
        {
            audio[i] = 0xff;
            audio[i + 1] = 0xfb;
            audio[i + 2] = 0x90;
        }
        return audio;
    }

    internal void VerifyFreeListeningUi(string dir, Action<int> pump)
    {
        int checks = 0;
        void Require(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException("Listening UI: " + reason);
            ++checks;
        }
        void Wait(Func<bool> condition, string reason)
        {
            for (int i = 0; i < 200 && !condition(); i++) pump(15);
            Require(condition(), reason);
        }
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        void Switch(MusicSource source)
        {
            _settings.ActiveSource = source;
            UpdateSourceVisuals();
            UpdateLayout();
        }
        var qq = MusicSource.QQ;
        var ne = MusicSource.Netease;
        void Scope(MusicSource source, FreeListenScope value)
        {
            var options = source == qq ? QqFreeListenOptions : NeteaseFreeListenOptions;
            Click(options.Children.OfType<Button>().Single(b => b.Tag as string == value.ToString()));
            Require(ScopeFor(source) == value, "scope selection");
        }
        var track = QqListenChecks.Song();
        var netSong = new TrackItem { Id = 71, Name = "片段练习", Artists = "演示歌手", Fee = 1,
            Source = ne, DurationMs = 200000 };
        _player.SetQueueAndSelect([track], track);
        Show();
        Switch(ne);
        Scope(qq, FreeListenScope.Platform);
        var owners = SnapshotOwners();
        string originalQq = _qq.AccountId;
        Require(_settings.NeteaseAutoOfflineCache && _settings.QqAutoOfflineCache,
            "upgrade fixture has the previous true defaults");
        Require(!AutoCacheEnabled(qq) && !AutoCacheEnabled(ne) && !SnapshotAutoEnabled(qq) &&
            !SnapshotAutoEnabled(ne) && !StartFreeSnapshot(ne, netSong, automatic: true) &&
            !StartFreeSnapshot(qq, track, automatic: true), "both automatic paths fail closed on upgrade");
        Wait(() => CacheInviteBadge.IsVisible && CacheInviteCard.IsVisible &&
            CacheInviteHeading.Text.Contains("网易云"), "first non-member confirmation");
        pump(240);
        Snapshot(CacheInviteCard, Path.Combine(dir, "cache-invite.png"));
        Click(CacheInviteLater);
        RefreshFreeListenAccounts();
        pump(180);
        Require(!CacheInviteCard.IsVisible && CacheInviteBadge.IsVisible &&
            LyricsCacheInviteBadge.Visibility == Visibility.Visible &&
            !AutoCacheEnabled(ne) && !SnapshotAutoEnabled(ne), "defer keeps only the persistent shortcut");
        Wait(() => AppSettingsService.Load().CacheChoice(owners.Netease) is { Deferred: true },
            "defer persists without enabling");
        Snapshot(TopRightControlsBorder, Path.Combine(dir, "cache-badge.png"));
        Click(CacheInviteBadge);
        Require(CacheInviteCard.IsVisible, "reopen deferred invitation");
        Click(CacheInviteDeny);
        RefreshFreeListenAccounts();
        Require(!CacheInviteCard.IsVisible && !CacheInviteBadge.IsVisible && !AutoCacheEnabled(ne) &&
            !SnapshotAutoEnabled(ne), "do not ask after explicit refusal");
        Wait(() => AppSettingsService.Load().CacheChoice(owners.Netease) is
            { Deferred: false, Playback: false, Snapshots: false }, "refusal survives restart");

        // Queue selection may have started a synthetic preview. Exercise its priority separately below.
        ResetFreeListenSession(qq);
        Switch(qq);
        Require(CacheInviteCard.IsVisible && CacheInviteHeading.Text.Contains("QQ") &&
            !FreeListenCard.IsVisible, "QQ invitation independent from NetEase");
        WhatsNewOverlay.Visibility = Visibility.Visible;
        Require(!CacheInviteCard.IsVisible && !CacheInviteBadge.IsVisible, "deferred behind release notes");
        pump(120);
        Snapshot(WhatsNewCard, Path.Combine(dir, "whats-new.png"));
        WhatsNewOverlay.Visibility = Visibility.Collapsed;
        Require(CacheInviteCard.IsVisible, "invitation returns after release notes");
        _isHiddenToTray = true;
        RenderFreeListen();
        Require(!CacheInviteCard.IsVisible && !CacheInviteBadge.IsVisible, "silent in tray");
        _isHiddenToTray = false;
        FreeListenResumed();
        Require(CacheInviteCard.IsVisible && DismissTopPopup() && !CacheInviteCard.IsVisible &&
            CacheInviteBadge.IsVisible, "Escape defers and leaves the shortcut");
        Click(LyricsCacheInviteBadge);
        Require(CacheInviteCard.IsVisible, "lyric-view shortcut opens same invitation");
        QqListenChecks.Login(_qq, "6679");
        Click(CacheInviteAllow);
        Require(!AutoCacheEnabled(qq) && !SnapshotAutoEnabled(qq) && CacheChoiceFor(qq) == null,
            "stale approval after an account change cannot enable the new user");
        RefreshFreeListenAccounts();
        Require(CacheInviteCard.IsVisible, "new user receives a separate invitation");
        QqListenChecks.Login(_qq, "6679", member: true);
        RefreshFreeListenAccounts();
        Require(!CacheInviteBadge.IsVisible && !CacheInviteCard.IsVisible && !AutoCacheEnabled(qq) &&
            !SnapshotAutoEnabled(qq), "members are never prompted");
        QqListenChecks.Login(_qq, originalQq);
        RefreshFreeListenAccounts();
        Require(CacheInviteBadge.IsVisible && !CacheInviteCard.IsVisible, "account remembers deferral");
        Click(CacheInviteBadge);
        Click(CacheInviteAllow);
        Require(!CacheInviteBadge.IsVisible && !CacheInviteCard.IsVisible && AutoCacheEnabled(qq) &&
            SnapshotAutoEnabled(qq) && !AutoCacheEnabled(ne) && !SnapshotAutoEnabled(ne), "allow current account only");
        Wait(() => AppSettingsService.Load().CacheChoice(owners.Qq) is { Playback: true, Snapshots: true },
            "opt-in persisted");
        QqListenChecks.Login(_qq, "6679");
        RefreshFreeListenAccounts();
        Require(!AutoCacheEnabled(qq) && !SnapshotAutoEnabled(qq) && CacheInviteCard.IsVisible,
            "another free user cannot inherit a yes");
        int priorLimit = _settings.SongCacheLimitMb;
        _settings.SongCacheLimitMb = 0;
        RenderFreeListen();
        Require(CacheInviteDetails.Text.Contains("普通播放缓存已关闭"), "explain an existing disabled cache");
        Click(CacheInviteAllow);
        _settings.SongCacheLimitMb = priorLimit;
        Require(!AutoCacheEnabled(qq) && SnapshotAutoEnabled(qq),
            "consent does not undo disabled playback cache after changing the limit");
        QqListenChecks.Login(_qq, originalQq);
        RefreshFreeListenAccounts();
        Require(AutoCacheEnabled(qq) && SnapshotAutoEnabled(qq) && !CacheInviteBadge.IsVisible,
            "specific consent restored on returning to the account");
        Switch(ne);
        Require(!CacheInviteBadge.IsVisible, "no repeat for declined user");
        VisitLabPage("Snapshots", FreeListenSettings, pump);
        FreeListenSettings.BringIntoView();
        pump(100);
        UpdateLayout();
        Require(FreeListenSettings.IsVisible && QqFreeListenRow.IsVisible && NeteaseFreeListenRow.IsVisible,
            "both accounts have their own settings");
        Require(NeteaseFreeListenRow.ActualWidth > 295 && QqFreeListenOptions.ActualWidth >= 200, "settings fit");
        Require(SnapshotGuide.IsVisible && FreeListenCountdownBox.IsVisible &&
            NeteaseSnapshotCard.IsAncestorOf(NeteaseFreeListenRow) && QqSnapshotCard.IsAncestorOf(QqFreeListenRow) &&
            PlaybackAutoOptions.IsAncestorOf(NeteaseAutoCache) && PlaybackAutoOptions.IsAncestorOf(QqAutoCache) &&
            NeteaseSnapshotCard.IsAncestorOf(NeteaseSnapshotAutoBox) && QqSnapshotCard.IsAncestorOf(QqSnapshotAutoBox),
            "platform reminders with snapshots, separate ordinary playback cache switches");
        Wait(() => NeteaseSnapshotCard.IsVisible && QqSnapshotStart.IsEnabled && NeteaseSnapshotStart.IsEnabled,
            "both snapshot panels ready");
        Require(NeteaseSnapshotAutoBox.IsEnabled && QqSnapshotAutoBox.IsEnabled &&
            NeteaseSnapshotAutoBox.IsChecked == false && QqSnapshotAutoBox.IsChecked == true &&
            NeteaseAutoCache.IsChecked == false && QqAutoCache.IsChecked == true, "choices reflected on settings");
        NeteaseSnapshotAutoBox.IsChecked = true;
        NeteaseSnapshotAutoBox.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, NeteaseSnapshotAutoBox));
        Require(SnapshotAutoEnabled(ne) && !AutoCacheEnabled(ne), "manual snapshot switch only");
        VisitLabPage("Storage", PlaybackAutoOptions, pump);
        NeteaseAutoCache.IsChecked = true;
        NeteaseAutoCache.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, NeteaseAutoCache));
        Require(AutoCacheEnabled(ne) && SnapshotAutoEnabled(ne) && _preferenceId == "Storage",
            "playback toggle preserves snapshots in place");
        VisitLabPage("Snapshots", NeteaseSnapshotCard, pump);
        NeteaseSnapshotAutoBox.IsChecked = false;
        NeteaseSnapshotAutoBox.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, NeteaseSnapshotAutoBox));
        Require(!SnapshotAutoEnabled(ne) && AutoCacheEnabled(ne) && SnapshotAutoEnabled(qq), "independent automatic caching");
        VisitLabPage("Snapshots", QqSnapshotCard, pump);
        QqSnapshotLimit.Text = "3.5";
        int oldLimit = _settings.SnapshotLimit(ne);
        Click(QqSnapshotApply);
        Require(_settings.SnapshotLimit(qq) == 3584 && _settings.SnapshotLimit(ne) == oldLimit,
            "QQ limit does not change NetEase");
        Wait(() =>
        {
            var stored = AppSettingsService.Load();
            return stored.CacheChoice(owners.Netease)?.Snapshots == false && stored.CacheChoice(owners.Qq)?.Snapshots == true &&
                stored.SnapshotLimit(qq) == 3584 && stored.SnapshotLimit(ne) == oldLimit;
        }, "snapshot settings persisted");
        VisitLabPage("Snapshots", NeteaseSnapshotCard, pump);
        NeteaseSnapshotAutoBox.IsChecked = true;
        NeteaseSnapshotAutoBox.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, NeteaseSnapshotAutoBox));
        VisitLabPage("Snapshots", QqSnapshotCard, pump);
        var testNe = new FreeSnapshotRun(ne, true, SnapshotOwners().Netease, null);
        var testQq = new FreeSnapshotRun(qq, false, SnapshotOwners().Qq, null);
        try
        {
            _freeSnapshotRuns[ne] = testNe;
            _freeSnapshotRuns[qq] = testQq;
            UpdateFreeSnapshotUi();
            Click(QqSnapshotStart);
            Require(testQq.Stop.IsCancellationRequested && !testNe.Stop.IsCancellationRequested &&
                NeteaseSnapshotStart.IsEnabled, "stopping QQ does not stop NetEase");
        }
        finally
        {
            _freeSnapshotRuns.Clear();
            testNe.Stop.Dispose();
            testQq.Stop.Dispose();
            UpdateFreeSnapshotUi();
        }
        FreeSnapshotPanel.BringIntoView();
        pump(120);
        Snapshot(FreeSnapshotPanel, Path.Combine(dir, "snapshot-panels.png"));
        VisitLabPage("Snapshots", FreeListenSettings, pump);
        Snapshot(FreeListenSettings, Path.Combine(dir, "free-settings.png"));
        VisitLabPage("Storage", PlaybackAutoOptions, pump);
        Require(QqAutoCacheRow.IsVisible && NeteaseAutoCacheRow.IsVisible && AutoCacheEnabled(qq) &&
            AutoCacheEnabled(ne), "independent offline cache controls");
        QqAutoCache.IsChecked = false;
        QqAutoCache.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, QqAutoCache));
        Require(!AutoCacheEnabled(qq) && AutoCacheEnabled(ne), "switch does not affect other provider");
        QqAutoCache.IsChecked = true;
        QqAutoCache.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, QqAutoCache));
        VisitLabPage("Storage", SongStoragePanel, pump);
        UpdateSongStorageOptions();
        void SetLimit(int n) => Click(SongCacheOptions.Children.OfType<Button>().Single(b => b.Tag as string == n.ToString()));
        var oldTrack = new TrackItem { Id = 979, Name = "缓存保留验证", Artists = "演示歌手",
            Source = ne, DurationMs = 52245, Fee = 0 };
        var silence = SilentAudio();
        var publicFile = new PublicSongFile(new Uri("https://example.invalid/old.mp3"), ".mp3", silence.Length, 52245);
        var seedPublic = _songFiles.SaveAsync(oldTrack, publicFile, true, null, 2048,
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(silence) }),
            () => true, null, default, SongOwners().For(ne));
        Wait(() => seedPublic.IsCompleted, "local synthetic cache");
        string oldPath = seedPublic.GetAwaiter().GetResult().Path;
        File.SetLastWriteTimeUtc(oldPath, DateTime.UtcNow.AddDays(-30));
        foreach (int limit in new[] { 256, 0, 512, 0 })
        {
            SetLimit(limit);
            Wait(() => _cacheMaintenance.CurrentCount > 0, "finish capacity change");
            var offlineTrack = _songFiles.ListOffline(SongOwners()).Single(row => row.Id == oldTrack.Id);
            Require(offlineTrack.OfflineOnly, "catalogue retains local-only source");
            var resolution = ResolveWithOfflineAsync(offlineTrack, CapturePlaybackKey(offlineTrack), default);
            Wait(() => resolution.IsCompleted, "read retained offline copy");
            Require(resolution.GetAwaiter().GetResult().Url == oldPath && File.ReadAllBytes(oldPath).SequenceEqual(silence),
                "cached playback with limit " + limit);
        }
        Console.WriteLine("PASS 30-day cached track after repeated disable, re-enable, reduction and offline resolution");
        Click(ClearSongCache);
        Wait(() => !File.Exists(oldPath) && _cacheMaintenance.CurrentCount > 0, "explicitly clear synthetic public cache");
        Require(!AutoCacheEnabled(ne) && !QqAutoCache.IsEnabled, "cache disabled");
        SetLimit(20480);
        Require(AutoCacheEnabled(qq) && SongLimitLabel.Text == "20 GB", "20 GB preset");
        SongCacheCustom.Text = "100.5";
        Click(ApplyCacheLimit);
        Require(_settings.SongCacheLimitMb == 20480, "reject over-limit value");
        SongCacheCustom.Text = "7.5";
        Click(ApplyCacheLimit);
        Require(_settings.SongCacheLimitMb == 7680, "custom capacity");
        SetLimit(2048);
        SongStoragePanel.BringIntoView();
        pump(130);
        Snapshot(SongStoragePanel, Path.Combine(dir, "storage.png"));
        CloseSettingsPanel();
        pump(240);
        SetSongMenuTrack(netSong, false);
        SongMenuHost.Opacity = 1;
        SongMenuTrack.Measure(new Size(252, double.PositiveInfinity));
        SongMenuTrack.Arrange(new Rect(0, 0, 252, SongMenuTrack.DesiredSize.Height));
        Snapshot(SongMenuTrack, Path.Combine(dir, "track-menu.png"));
        SetSongMenuTrack(track, false);
        SongMenuTrack.Measure(new Size(252, double.PositiveInfinity));
        SongMenuTrack.Arrange(new Rect(0, 0, 252, SongMenuTrack.DesiredSize.Height));
        Snapshot(SongMenuTrack, Path.Combine(dir, "qq-track-menu.png"));
        UpdateQualityPopupForSource(qq);
        Require(CanCaptureFreeSnapshot(track) && CanCaptureFreeSnapshot(netSong) &&
                SnapshotOwners().For(qq) == FreeSnapshotStore.ScopeOwner(qq, _qq.AccountId) &&
                _freeSnapshotRuns.Count == 0,
            "both providers share snapshot eligibility and stable owner scope");
        VerifyBadgeRows(dir, pump);
        // Never issue a transfer in the off-screen trial fixtures.
        SaveCacheChoice(qq, new AutoCacheChoice());
        SaveCacheChoice(ne, new AutoCacheChoice());
        ResetFreeListenSession(qq);
        var replies = new QqListenChecks.Api();
        var audio = new QqListenChecks.Cdn { Content = QqListenChecks.Movie(30) };
        using var cdn = new HttpClient(audio);
        using var account = QqListenChecks.Client(replies);
        var qprobe = new QqListenProbe(account, track, cdn);
        BeginFreeListenCheck(qprobe, false);
        Wait(() => _freeListenRuns.TryGetValue(qq, out var deny) && deny.Heading != null, "detect QQ denial");
        Require(_freeListenRuns[qq].Heading!.Contains("整首") && !_freeListenRuns[qq].Heading!.Contains("试听"),
            "denial is not a measured preview");
        ResetFreeListenSession(qq);
        replies.Code = 0;
        BeginFreeListenCheck(qprobe, false);
        Wait(() => _freeListenRuns.TryGetValue(qq, out var run) && run.Heading != null, "detect short QQ media");
        var qrun = _freeListenRuns[qq];
        Require(!FreeListenCard.IsVisible && !FreeListenBadge.IsVisible, "QQ preview hidden on NetEase");
        Scope(qq, FreeListenScope.Global);
        pump(260);
        Require(FreeListenCard.IsVisible && FreeListenHeading.Text.Contains("QQ") &&
            FreeListenHeading.Text.Contains("30 秒") && !FreeListenBadge.IsVisible, "QQ global preview");
        Require(FreeListenInstructions.Text.Contains("QQ 音乐") &&
                !FreeListenInstructions.Text.Contains("普通版") && !FreeListenInstructions.Text.Contains("简洁版"),
            "provider-neutral QQ Music claim guidance");
        _settings.AutoCacheChoices.Remove(owners.Qq);
        RenderFreeListen();
        Require(FreeListenCard.IsVisible && CacheInviteBadge.IsVisible && !CacheInviteCard.IsVisible,
            "no overlap with the trial card");
        Click(CacheInviteBadge);
        Require(!FreeListenCard.IsVisible && CacheInviteCard.IsVisible, "open invitation without overlap");
        Click(CacheInviteDeny);
        Require(FreeListenCard.IsVisible && !CacheInviteCard.IsVisible, "trial card comes back");
        Snapshot(FreeListenCard, Path.Combine(dir, "qq-trial.png"));
        Scope(qq, FreeListenScope.Platform);
        Require(!FreeListenCard.IsVisible, "withdraw immediately on scope change");
        Switch(qq);
        Require(FreeListenCard.IsVisible && CanOfferFreeListen(track) && !CanOfferFreeListen(netSong),
            "platform scope covers menus and prompt");
        Click(FreeListenDismiss);
        Require(!FreeListenCard.IsVisible && qrun.Wake != null, "dismiss does not cancel background");
        audio.Content = QqListenChecks.Movie(200);
        _isHiddenToTray = true;
        Hide();
        qrun.Wake!.TrySetResult();
        Wait(() => qrun.Confirmed, "hidden check recovers");
        Require(qrun.PendingNotice != null && _freeListenClock?.IsEnabled != true, "no countdown without measured time");
        _isHiddenToTray = false;
        Show();
        FreeListenResumed();
        Require(FreeListenBadge.IsVisible && FreeListenStatus.Text == "QQ免费听已生效" &&
            ToastText.Text.Contains("已恢复") && qrun.PendingNotice == null && !FreeListenCard.IsVisible, "inline success");
        Switch(ne);
        Require(!FreeListenBadge.IsVisible && !ToastBanner.IsVisible, "no stale QQ toast after switching");
        Scope(qq, FreeListenScope.Global);
        Require(FreeListenBadge.IsVisible && _badgeOwner == qrun, "show global confirmation");
        var reply = new NeteaseListeningChecks.Reply
        {
            Item = NeteaseListeningChecks.Audio(128001, trial: new { start = 0, end = 30 })
        };
        using var net = new NeteaseApiClient(reply);
        net.CurrentUser.UserId = _api.CurrentUser.UserId;
        net.CurrentUser.MembershipKnown = true;
        Task<HttpResponseMessage> Read(Uri uri, CancellationToken ct)
        {
            var bytes = new byte[32768];
            bytes[0] = bytes[417] = 0xff;
            bytes[1] = bytes[418] = 0xfb;
            bytes[2] = bytes[419] = 0x90;
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentLength = 3200411;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
        var nprobe = new NeteaseListenProbe(net, netSong, Read);
        BeginFreeListenCheck(nprobe, false);
        Wait(() => FreeListenCard.IsVisible, "detect NetEase preview");
        var nrun = _freeListenRuns[ne];
        Require(_freeListenRuns.Count == 2 && _badgeOwner == qrun && _cardOwner == nrun &&
            FreeListenHeading.Text.Contains("网易云"), "independent notifications");
        QqListenChecks.Login(_qq, "125", member: true);
        RefreshFreeListenAccounts();
        UpdateQualityPopupForSource(qq);
        SetSongMenuTrack(track, false);
        Click(QqAccessAction);
        StartFreeListenCheck(track);
        Require(!_freeListenRuns.ContainsKey(qq) && !FreeListenBadge.IsVisible && !CanOfferFreeListen(track) &&
            QqFreeListenRow.Visibility == Visibility.Visible && !QqFreeListenOptions.IsEnabled && QqMemberNotice.Visibility == Visibility.Visible &&
            QqQualityAccess.Visibility == Visibility.Collapsed &&
            !FreeListenEnabled(qq) && FreeListenEnabled(ne) && FreeSnapshotPanel.Visibility == Visibility.Visible &&
            QqAccessAction.Visibility == Visibility.Collapsed && _cardOwner == nrun, "paid QQ silent; shared snapshot kept for NetEase");
        Switch(qq);
        Require(!FreeListenCard.IsVisible, "platform-only NetEase");
        Scope(ne, FreeListenScope.Global);
        Require(_cardOwner == nrun && FreeListenCard.IsVisible && !CanOfferFreeListen(track), "NetEase on QQ");
        reply.Item = NeteaseListeningChecks.Audio(128002);
        Click(FreeListenRecheck);
        Wait(() => nrun.Confirmed && FreeListenBadge.IsVisible, "recheck targets NetEase");
        Require(!FreeListenCard.IsVisible && FreeListenStatus.Text.StartsWith("网易云") &&
            !FreeListenStatus.Text.Contains(':') && Application.Current.Windows.OfType<QqListenWindow>().Count() == 0,
            "recovery without countdown or modal");
        var clock = FreeReminder(ne).Clock;
        clock.Observe(600, nprobe.Now - 6000);
        clock.Observe(594, nprobe.Now);
        RefreshFreeListenBadge();
        Require(FreeListenStatus.Text.Contains("09:") && _freeListenClock?.IsEnabled == true, "confirmed timer");
        FreeListenCountdownBox.IsChecked = false;
        FreeListenCountdownBox.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, FreeListenCountdownBox));
        Require(!FreeListenStatus.Text.Contains(':') && _freeListenClock?.IsEnabled == false &&
            FreeListenBadge.IsVisible, "countdown independently disabled");
        Scope(ne, FreeListenScope.Off);
        Wait(() => nrun.Done, "cancel disabled platform");
        Require(!FreeListenBadge.IsVisible && !FreeListenCard.IsVisible && !CanOfferFreeListen(netSong) &&
            _freeListenRuns.Count == 0 && !ToastBanner.IsVisible, "off removes all related UI");
        AppSettingsService.Save(_settings);
        var saved = AppSettingsService.Load();
        Require(saved.QqFreeListenScope == FreeListenScope.Global && saved.NeteaseFreeListenScope == FreeListenScope.Off &&
            !saved.ShowFreeListenCountdown, "restore independent choices");
        _api.CurrentUser.VipType = 11;
        RefreshFreeListenAccounts();
        Require(FreeListenSettings.Visibility == Visibility.Visible && !AutoCacheEnabled(qq) &&
            !AutoCacheEnabled(ne) && !NeteaseFreeListenOptions.IsEnabled && !QqFreeListenOptions.IsEnabled &&
            !NeteaseSnapshotStart.IsEnabled && !QqSnapshotStart.IsEnabled &&
            !NeteaseSnapshotAutoBox.IsEnabled && !QqSnapshotAutoBox.IsEnabled &&
            QqSnapshotCard.Visibility == Visibility.Visible && NeteaseSnapshotCard.Visibility == Visibility.Visible,
            "paid platforms retain management only");
        _api.CurrentUser.VipType = 0;
        QqListenChecks.Login(_qq, "126", synced: false);
        UpdateFreeSnapshotUi();
        Require(SnapshotLoginHint.Visibility == Visibility.Visible && SnapshotLoginText.Text.Contains("QQ") &&
            !SnapshotLoginText.Text.Contains("网易云音乐") && NeteaseSnapshotCard.Visibility == Visibility.Visible &&
            QqSnapshotCard.Visibility == Visibility.Collapsed, "only Netease storage confirmed");
        QqListenChecks.Login(_qq, "125", member: true);
        _api.CurrentUser.MembershipKnown = false;
        UpdateFreeSnapshotUi();
        Require(SnapshotLoginHint.Visibility == Visibility.Visible && SnapshotLoginText.Text.Contains("网易云音乐") &&
            !SnapshotLoginText.Text.Contains("QQ") && QqSnapshotCard.Visibility == Visibility.Visible &&
            NeteaseSnapshotCard.Visibility == Visibility.Collapsed, "only QQ storage confirmed");
        QqListenChecks.Login(_qq, "126", synced: false);
        RefreshFreeListenAccounts();
        // Keep the preference page discoverable. An unknown account must not
        // allow opt-in, display a prompt, or start automatic caching.
        Require(FreeListenSettings.Visibility == Visibility.Visible &&
            !NeteaseFreeListenRow.IsEnabled && !QqFreeListenRow.IsEnabled &&
            !NeteaseAutoCache.IsEnabled && !QqAutoCache.IsEnabled && !FreeListenCountdownBox.IsEnabled &&
            !AutoCacheEnabled(ne) && !AutoCacheEnabled(qq) &&
            !FreeListenCard.IsVisible && !FreeListenBadge.IsVisible && !CanOfferFreeListen(track) &&
            !CanOfferFreeListen(netSong) && !CacheInviteBadge.IsVisible && !CacheInviteCard.IsVisible, "unknown status is quiet");
        QqListenChecks.Login(_qq, "127");
        RefreshFreeListenAccounts();
        Require(SnapshotLoginHint.Visibility == Visibility.Visible && SnapshotLoginText.Text.Contains("网易云音乐") &&
            QqSnapshotCard.Visibility == Visibility.Visible && NeteaseSnapshotCard.Visibility == Visibility.Collapsed,
            "single platform after profile refresh");
        replies.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Require(FreeSnapshotPanel.Visibility == Visibility.Visible && FreeListenEnabled(qq) && !FreeListenEnabled(ne) &&
            QqFreeListenRow.Visibility == Visibility.Visible && QqFreeListenOptions.IsEnabled &&
            QqMemberNotice.Visibility == Visibility.Collapsed && QqSnapshotStart.IsEnabled &&
            ScopeFor(qq) == FreeListenScope.Global, "restored free profile and last user choice");
        BeginFreeListenCheck(qprobe, true);
        Wait(() => _freeListenRuns[qq].Checking, "test in-flight cancellation");
        var pending = _freeListenRuns[qq];
        QqListenChecks.Login(_qq, "128", member: true);
        RefreshFreeListenAccounts();
        replies.Block.TrySetResult();
        Wait(() => pending.Done, "stop after becoming a member");
        Require(_freeListenRuns.Count == 0 && !FreeListenCard.IsVisible && !FreeListenBadge.IsVisible &&
            !ToastBanner.IsVisible, "late response does not leak across accounts");
        // The settings menu can change another service without restarting the current song.
        Switch(qq);
        _player.SetQueueAndSelect([netSong], netSong);
        var cloudPreference = _settings.Quality;
        VisitLabPage("Output", SettingsQQQualityBtn, pump);
        SettingsQQQualityBtn.BringIntoView();
        pump(320);
        Click(SettingsQQQualityBtn);
        pump(250);
        Require(QualOptPremium.IsVisible && QualOptMaster.IsVisible && QualOptSpatial.IsVisible &&
            Equals(OptMarkPremium.Content, "臻品") && Equals(OptMarkMaster.Content, "Hi-Res"),
            "separate premium and gold choices");
        Click(QualOptPremium);
        pump(240);
        AppSettingsService.Save(_settings);
        Require(AppSettingsService.Load().QQQuality == AudioQuality.QqPremium &&
            _settings.Quality == cloudPreference && SettingsQQQualityLabel.Text == "臻品音质",
            "save independent stereo preference");
        Click(SettingsQQQualityBtn);
        pump(250);
        Require(CheckPremium.IsVisible && !CheckMaster.IsVisible && !CheckSpatial.IsVisible,
            "single stereo choice");
        Click(QualOptMaster);
        pump(240);
        Require(_settings.QQQuality == AudioQuality.Master && Equals(SettingsQQQualityMark.Content, "Hi-Res"),
            "master preference keeps square gold badge");
        CloseSettingsPanel();
        pump(240);
        _player.SetQueueAndSelect([track], track);
        _actualQualityTrackId = track.Id;
        _qualityCloud = (track.CloudSongId, track.CloudOwnerId);
        _actualQualitySource = _playingSource = qq;
        _actualTrackQuality = AudioQuality.QqPremium;
        UpdateQualityBadgeTexts();
        UpdateLayout();
        Click(MiniQualityBadge);
        pump(260);
        Require(CheckMaster.IsVisible && !CheckPremium.IsVisible &&
            QualBadgeTextMaster.Text != "当前播放" && QualBadgeTextPremium.Text == "当前播放" &&
            Equals(MiniQualityMark.Content, "臻品") && Equals(BigQualityMark.Content, "臻品"),
            "stereo fallback belongs to its own row, no false gold badge");
        Snapshot(QualityCard, Path.Combine(dir, "quality-split.png"));
        _actualTrackQuality = AudioQuality.Master;
        UpdateQualityBadgeTexts();
        Require(Equals(BigQualityMark.Content, "Hi-Res") && Equals(MiniQualityMark.Content, "Hi-Res") &&
            QualBadgeTextMaster.Text == "当前播放" && QualBadgeTextPremium.Text != "当前播放",
            "master playback badges");
        CloseQualityMenu();
        pump(250);
        UpdateQualityPopupForSource(ne);
        Require(QualOptPremium.Visibility == Visibility.Collapsed && Equals(OptMarkMaster.Content, "母带"),
            "NetEase vinyl has no QQ stereo row");
        Hide();
        Console.WriteLine($"PASS {checks} per-platform scope, prompt, timers, mixed membership, quality and cancellation checks");
    }
}
