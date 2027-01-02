using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly PlaylistEditChecks.Response? _mockPlaylist;

    private sealed class LocatorQqWire : HttpMessageHandler
    {
        public int Pages;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
        {
            var body = await message.Content!.ReadAsStringAsync(token);
            HttpResponseMessage Reply(object data) => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { code = 0, req_1 = new { code = 0, data } }))
            };
            if (body.Contains("GetPlaylistByUin"))
                return Reply(new { v_playlist = new[] { new { tid = 42, dirId = 8, dirName = "爱听" } } });
            if (body.Contains("CgiGetPlaylistFavInfo"))
            {
                int start = body.Contains("\"offset\":0") ? 0 : 100;
                return Reply(new { v_list = Enumerable.Range(1000 + start, start == 0 ? 100 : 1)
                    .Select(i => new { tid = i, name = "Favorite " + i }) });
            }
            if (!body.Contains("CgiGetDiss")) throw new InvalidOperationException("unexpected QQ request");
            Pages++;
            int offset = body.Contains("\"song_begin\":0") ? 0 : 100;
            var songlist = Enumerable.Range(offset + 1, offset == 0 ? 100 : 55)
                .Select(i => new { id = i, mid = "qq" + i, name = "Test " + i }).ToList();
            return Reply(new { total_song_num = 155, songlist });
        }
    }

    private readonly LocatorQqWire _locatorWire = new();

    internal MainWindow(PlaylistEditChecks.Response mock) : this()
    {
        _api.Dispose();
        _api = new NeteaseApiClient(mock);
        _mockPlaylist = mock;
        _qq.Dispose();
        _qq = new QQMusicApiClient(_locatorWire);
    }

    internal void CheckLocator(Action<int> pump)
    {
        static void Expect(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException("Locator: " + message);
        }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Centered(ListBox list, int i, string reason)
        {
            pump(350);
            var viewer = FindDescendant<ScrollViewer>(list)!;
            var row = list.ItemContainerGenerator.ContainerFromIndex(i) as FrameworkElement;
            Expect(row != null && row.IsVisible, reason + " not realized " + viewer.VerticalOffset);
            double center = row!.TranslatePoint(new Point(0, row.ActualHeight / 2), list).Y;
            double bottom = Math.Min(VisibleBottom(list), viewer.ViewportHeight);
            Console.WriteLine($"QA locator {reason} y={center:F1} visible={bottom:F1} offset={viewer.VerticalOffset:F1}");
            Expect(Math.Abs(center - bottom / 2) < 3, reason + " not centered");
        }
        _api.CurrentUser.UserId = 45;
        _settings.ActiveSource = MusicSource.Netease;
        TrackListView.Visibility = Visibility.Visible;
        _activeViewKey = "search_Netease_Test";
        _createdPlaylists.Add(new PlaylistItem { Id = 17, Name = "Mock", IsMine = true, TrackCount = 373 });
        _allTracksInView = [new TrackItem { Id = 888, Name = "Search result" }];
        ApplyPlaylistFilter(null);
        pump(300);
        static IEnumerable<Button> Buttons(DependencyObject root)
        {
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); ++i)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
                if (child is Button b) yield return b;
                foreach (var next in Buttons(child)) yield return next;
            }
        }
        void Add()
        {
            var row = (ListBoxItem)TracksListBox.ItemContainerGenerator.ContainerFromIndex(0)!;
            Click(Buttons(row).Single(b => b.Name == "RowEditPlaylistBtn"));
            pump(200);
            Expect(AddToPlaylistPopup.IsOpen, "no playlist menu");
            Click(Buttons(AddToPlaylistList).Single(b => b.Tag is PlaylistItem));
            pump(250);
            Expect(RoamPrompt.IsVisible && Equals(RoamAccept.Content, "确认添加"), "confirmation not shown");
            Click(RoamAccept);
            pump(500);
        }
        Add();
        Expect(_mockPlaylist?.Writes == 1 && _createdPlaylists[0].TrackCount == 374 &&
            ToastText.Text.Contains("已添加到"), "search add " + ToastText.Text);
        Add();
        Expect(_mockPlaylist!.Writes == 1 && ToastText.Text.Contains("已在"), "duplicate " + ToastText.Text);
        Console.WriteLine("PASS search row button -> destination -> confirm -> 373 to 374 -> duplicate skipped");
        var opening = OpenPlaylistAsync(_createdPlaylists[0]);
        for (var n = 0; n < 100 && !opening.IsCompleted; n++) pump(30);
        Expect(opening.IsCompletedSuccessfully && _createdPlaylists[0].TrackCount == 374 &&
            _allTracksInView.Count == 373 && _allTracksInView[0].Id == 888 &&
            ViewSubtitleText.Text.Contains("资料暂缺") && _mockPlaylist.Writes == 1,
            $"reopen count={_createdPlaylists[0].TrackCount} shown={_allTracksInView.Count} {ViewSubtitleText.Text} {opening.Exception}");
        Console.WriteLine("PASS reopen 374 IDs, 373 details in reversed order, added song first");
        _activeViewKey = "pl_17";
        _openOwner = new PlaylistOwner(MusicSource.Netease, "45", 17);
        TrackListView.Visibility = Visibility.Visible;
        var rows = Enumerable.Range(1, 1800).Select(i => new TrackItem { Id = i, Name = $"Track {i}" }).ToList();
        int at = 1620;
        rows[5] = rows[at].CopyQueueRow();
        rows[6].IsImported = true;
        rows[6].Source = MusicSource.QQ;
        _player.SetQueueAndSelect(rows, rows[at]);
        var current = _player.CurrentTrack!;
        Expect(ReferenceEquals(rows[at], current), "player selection");
        _allTracksInView = rows.Select(t => t.CopyQueueRow()).ToList();
        SyncPlayingFlags(_allTracksInView);
        ApplyPlaylistFilter(null);
        pump(220);
        Expect(_allTracksInView[at].IsPlaying && !_allTracksInView[5].IsPlaying, "duplicate indicator");
        Expect(LocateTrackButton.IsVisible, "button not visible");
        Click(LocateTrackButton);
        var wheel = new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, 120)
            { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseWheelEvent };
        TracksListBox.RaiseEvent(wheel);
        pump(200);
        Expect(FindDescendant<ScrollViewer>(TracksListBox)!.VerticalOffset < 100,
            "delayed locate overrode a wheel gesture");
        Click(LocateTrackButton);
        Centered(TracksListBox, at, "duplicate");
        Expect(!LocateTrackButton.IsVisible, "visible row still reported missing");

        _onlyImports = true;
        PlaylistFilterBox.Text = "Track 7";
        ApplyPlaylistFilter(PlaylistFilterBox.Text);
        pump(220);
        Expect(TracksListBox.Items.Count == 1 && LocateTrackButton.IsVisible, "hidden by filters");
        Click(LocateTrackButton);
        Centered(TracksListBox, at, "filters");
        Expect(!_onlyImports && PlaylistFilterBox.Text.Length == 0, "active filters");
        _allTracksInView = [new TrackItem { Id = 8888, Name = current.Name }];
        ApplyPlaylistFilter(null);
        pump(160);
        // A name is only a hint. Both lists actually contain the playing song.
        var origin = new PlaylistItem { Id = 23, Name = "爱听", TrackCount = rows.Count };
        var other = new PlaylistItem { Id = 24, Name = "会听", IsMine = true, TrackCount = rows.Count };
        _userPlaylists.Add(other);
        _userPlaylists.Add(origin);
        SyncSidebarPlaylistGroups();
        var native = rows.Select(t => new TrackItem { Id = t.Id, Name = t.Name }).ToList();
        SaveNativeTracks("pl_23", MusicSource.Netease, native);
        SaveNativeTracks("pl_24", MusicSource.Netease, native.Select(t => t.CopyQueueRow()).ToList());
        _queueSourceName = origin.Name;
        _mockPlaylist!.FailReadBack = true;
        Click(LocateTrackButton);
        pump(450);
        Expect(!_isQueueOpen && _activeViewKey == "pl_23" && ReferenceEquals(FavPlaylistsList.SelectedItem, origin),
            "expected cross-list jump instead of queue: " + _activeViewKey);
        Centered(TracksListBox, at, "cross-list duplicate");
        Expect(_player.Queue.Count == rows.Count && ReferenceEquals(current, _player.CurrentTrack), "queue changed");
        Console.WriteLine("PASS cross-list source priority, real row and playback preserved");
        _userPlaylists.Clear();
        SyncSidebarPlaylistGroups();
        _allTracksInView = [new TrackItem { Id = 8888, Name = current.Name }];
        ApplyPlaylistFilter(null);
        pump(180);
        Click(LocateTrackButton);
        pump(450);
        Expect(!_isQueueOpen && ToastText.Text.Contains("核对"), "read error counted as a miss " + ToastText.Text);
        _mockPlaylist.FailReadBack = false;
        _mockPlaylist.DuringRead = () => _api.CurrentUser.UserId = 46;
        Click(LocateTrackButton);
        pump(400);
        Expect(_api.CurrentUser.UserId == 46 && !_isQueueOpen && _activeViewKey == "pl_23", "stale account jumped");
        _api.CurrentUser.UserId = 45;
        _mockPlaylist.DuringRead = null;
        _mockPlaylist.DuringRead = () => _player.SetQueueAndSelect(rows, rows[401]);
        Click(LocateTrackButton);
        pump(400);
        Expect(!_isQueueOpen && _activeViewKey == "pl_23" && _player.CurrentQueueIndex == 401, "stale song jumped");
        _mockPlaylist.DuringRead = null;
        _player.SetQueueAndSelect(rows, current);
        pump(160);
        _mockPlaylist.Missing = true;
        Click(LocateTrackButton);
        pump(450);
        Expect(!_isQueueOpen && ToastText.Text.Contains("核对"), "truncated song IDs treated as complete");
        _mockPlaylist.Missing = false;
        Console.WriteLine("PASS stale song and partial song IDs never open queue");
        Console.WriteLine("PASS incomplete library and account change never open queue");
        _allTracksInView = [new TrackItem { Id = 8888, Name = current.Name }];
        ApplyPlaylistFilter(null);
        pump(160);
        Click(LocateTrackButton);
        Centered(QueueListBox, at, "other playlist");
        Expect(_isQueueOpen && ReferenceEquals(current, _player.CurrentTrack) && _player.Queue.Count == 1800 &&
            _allTracksInView.Count == 1, "locate changed playback or context");
        SetQueueOpen(false);
        pump(450);
        ImmersiveLyricsLayer.Visibility = Visibility.Visible;
        ImmersiveLyricsLayer.Opacity = 1;
        SetCoverQueue(true, false);
        pump(280);
        var coverScroll = FindDescendant<ScrollViewer>(CoverQueueList)!;
        coverScroll.ScrollToTop();
        pump(180);
        Expect(LocateCoverQueueButton.IsVisible, "cover queue button missing");
        Click(LocateCoverQueueButton);
        Centered(CoverQueueList, at, "immersive queue");
        SetCoverQueue(false, false);
        ImmersiveLyricsLayer.Visibility = Visibility.Collapsed;
        _allTracksInView = rows.Select(t => t.CopyQueueRow()).ToList();
        ApplyPlaylistFilter(null);
        foreach (int edge in new[] { rows.Count - 1, 0 })
        {
            _player.SetQueueAndSelect(rows, rows[edge]);
            pump(200);
            Click(LocateTrackButton);
            pump(350);
            var container = TracksListBox.ItemContainerGenerator.ContainerFromIndex(edge) as FrameworkElement;
            Expect(container != null, "edge unrealized " + edge);
            double y = container!.TranslatePoint(new Point(0, 0), TracksListBox).Y;
            double bottom = VisibleBottom(TracksListBox);
            Console.WriteLine($"QA locator edge {edge} y={y:F1} h={container.ActualHeight:F1} bottom={bottom:F1}");
            Expect(y >= -1 && y + container.ActualHeight <= bottom + 1, "edge clipped " + edge);
        }
        var a = new TrackItem { Source = MusicSource.QQ, Id = 1, ExternalId = "A" };
        var b = new TrackItem { Source = MusicSource.QQ, Id = 1, ExternalId = "B" };
        Expect(!IsSameSong(a,b), "QQ mid mismatch");
        b.Id = 3; b.ExternalId = "A";
        Expect(IsSameSong(a,b), "QQ same mid");
        Expect(!IsSameSong(new() { Id = 1 }, a), "different providers");
        Expect(!IsSameSong(new() { Id = 1, CloudSongId = 5, CloudOwnerId = 11 },
            new() { Id = 1, CloudSongId = 5, CloudOwnerId = 22 }), "different owners");
        Expect(IsSameSong(new() { Source = MusicSource.Local, LocalFilePath = @"C:\TEST\track" },
            new() { Source = MusicSource.Local, LocalFilePath = @"c:\test\track" }), "local path");
        Expect(!IsSameSong(new(), new()), "empty id");
        // A non-playlist queue origin, with a song found only via the account catalog.
        _queueSourceName = "搜索结果";
        _mockPlaylist.Full = true;
        _player.SetQueueAndSelect(rows, rows[199]);
        _allTracksInView = [new TrackItem { Id = 8888, Name = rows[199].Name }];
        ApplyPlaylistFilter(null);
        pump(180);
        Click(LocateTrackButton);
        pump(450);
        Expect(_activeViewKey == "pl_17" && !_isQueueOpen && _allTracksInView[200].Id == 200, "catalog hit");
        Centered(TracksListBox, 200, "uncached catalog");
        typeof(QQMusicApiClient).GetMethod("ApplyCookieString", System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.Invoke(_qq, ["uin=123; qqmusic_key=fixture"]);
        _settings.ActiveSource = MusicSource.QQ;
        _userPlaylists.Clear();
        var qq = new PlaylistItem { Id = -42, Source = MusicSource.QQ, ExternalId = "42", Name = "爱听",
            IsMine = true, TrackCount = 155, ExternalKind = 8 };
        _userPlaylists.Add(qq);
        SyncSidebarPlaylistGroups();
        _activeViewKey = "pl_-43";
        _queueSourceName = "爱听";
        var target = new TrackItem { Source = MusicSource.QQ, Id = -120, ExternalId = "qq120", Name = "咸鱼" };
        _player.SetQueueAndSelect([target], target);
        _allTracksInView = [new TrackItem { Source = MusicSource.QQ, Id = -120, ExternalId = "different", Name = target.Name }];
        ApplyPlaylistFilter(null);
        pump(200);
        Click(LocateTrackButton);
        pump(500);
        Expect(_activeViewKey == "pl_-42" && ReferenceEquals(UserPlaylistsList.SelectedItem, qq) &&
            !_isQueueOpen && _locatorWire.Pages == 2 && ReferenceEquals(target, _player.CurrentTrack),
            $"QQ source jump failed {_activeViewKey} pages={_locatorWire.Pages} {ToastText.Text}");
        Centered(TracksListBox, 119, "QQ page 2");
        var catalog = _qq.GetUserPlaylistsAsync(requireComplete: true);
        for (int i = 0; !catalog.IsCompleted && i < 100; i++) pump(20);
        Expect(catalog.IsCompletedSuccessfully && catalog.Result.Count == 102 && catalog.Result[^1].Id == -1100,
            "QQ favorite pages " + catalog.Exception);
        Console.WriteLine("PASS QQ 1 owned + 101 favorite playlists across pages");
        Console.WriteLine("PASS QQ source jump across playlists, page 2, MID, unchanged playback");
        Console.WriteLine("PASS WPF locate, mixed filters, duplicates, playlist fallback and identity");
    }
}
