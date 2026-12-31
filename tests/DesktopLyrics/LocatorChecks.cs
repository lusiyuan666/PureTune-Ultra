using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly PlaylistEditChecks.Response? _mockPlaylist;

    internal MainWindow(PlaylistEditChecks.Response mock) : this()
    {
        _api.Dispose();
        _api = new NeteaseApiClient(mock);
        _mockPlaylist = mock;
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
        Console.WriteLine("PASS WPF locate, mixed filters, duplicates, playlist fallback and identity");
    }
}
