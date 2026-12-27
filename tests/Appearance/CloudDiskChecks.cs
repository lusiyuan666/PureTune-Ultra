using System.Windows.Controls;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private void CheckCloudPaging(Action<int> pump)
    {
        async IAsyncEnumerable<NeteaseApiClient.CloudPage> Pages()
        {
            await Task.CompletedTask;
            for (int page = 0; page < 3; page++)
            {
                var songs = Enumerable.Range(page * 200 + 1, 200).Select(id => new TrackItem
                {
                    Id = id, Name = $"Cloud {id}", Artists = page == 1 ? "other" : "match",
                    CloudSongId = id, CloudOwnerId = _api.CurrentUser.UserId
                }).ToList();
                yield return new(songs, 600, 0, 0, 0, page < 2);
            }
        }

        _activeViewKey = "cloud_disk";
        ShowTrackView("Test cloud", "");
        ClearPendingTrackView();
        AssertLook(_currentTracks.Count == 0 && QueueSourceFor([]).Count == 0,
            "previous playlist can still be started during cloud lookup");
        var view = _cloudView = new(_api.SessionRevision, new CancellationTokenSource(), Pages().GetAsyncEnumerator());
        void ReadPage()
        {
            var read = ReadCloudPageAsync(view);
            for (int i = 0; !read.IsCompleted && i < 50; i++) pump(20);
            AssertLook(read.IsCompletedSuccessfully, "fixture page did not load");
        }

        try
        {
            ReadPage();
            PlaylistFilterBox.Text = "match";
            pump(360);
            var source = TracksListBox.ItemsSource;
            var viewer = FindDescendant<ScrollViewer>(TracksListBox)!;
            viewer.ScrollToVerticalOffset(500);
            pump(180);
            double offset = viewer.VerticalOffset;
            AssertLook(offset > 0 && TracksListBox.Items.Count == 200, "cloud list did not scroll");
            foreach (int total in new[] { 400, 600 })
            {
                ReadPage();
                pump(120);
                AssertLook(ReferenceEquals(source, TracksListBox.ItemsSource) && Math.Abs(viewer.VerticalOffset - offset) < 1,
                    "cloud paging rebound or scrolled the filtered list");
                AssertLook(_currentTracks.Count == total - 200 && QueueSourceFor([]).Count == total,
                    "new cloud page lost rows or truncated the queue");
            }
            PlaylistFilterBox.Clear();
            pump(200);
            AssertLook(TracksListBox.Items.Count == 600, "clearing the filter lost cloud rows");
            AssertLook(!IsSameSong(new() { Id = 1, CloudSongId = 2, CloudOwnerId = 3 },
                new() { Id = 1, CloudSongId = 2, CloudOwnerId = 4 }), "locator matched a different owner's cloud file");
            CheckCloudFavoriteAndNextCover(view.Tracks[0]);
            Console.WriteLine($"PASS cloud paging with and without matches, 600 songs, offset={offset:F2}");
        }
        finally { _activeViewKey = "daily_recommend"; }
    }

    private void CheckCloudFavoriteAndNextCover(TrackItem cloud)
    {
        var savedRows = _player.QueueSnapshot;
        var savedTrack = _player.CurrentTrack;
        var savedMode = _player.Mode;
        bool liked = _likedSongIds.Contains(cloud.Id);
        var first = new TrackItem { Id = cloud.Id };
        var otherSource = new TrackItem { Id = cloud.Id, Source = MusicSource.QQ };
        var current = new TrackItem { Id = cloud.Id };
        var next = new TrackItem { Id = 9999 };
        try
        {
            _player.Mode = PlayMode.Sequential;
            _player.SetQueueAndSelect([first, otherSource, current, next], current);
            bool enumerated = false;
            IEnumerable<TrackItem> OnePassRows()
            {
                AssertLook(!enumerated, "playing flags enumerated the view twice");
                enumerated = true;
                yield return first;
                yield return otherSource;
                yield return cloud;
                yield return current;
                yield return next;
            }
            first.IsPlaying = true;
            SyncPlayingFlags(OnePassRows());
            AssertLook(current.IsPlaying && !first.IsPlaying && !otherSource.IsPlaying && !cloud.IsPlaying &&
                !next.IsPlaying, "playing flags must prefer the exact duplicate row");
            var detached = new TrackItem { Id = current.Id };
            var duplicate = new TrackItem { Id = current.Id, IsPlaying = true };
            SyncPlayingFlags([otherSource, cloud, detached, duplicate]);
            AssertLook(!otherSource.IsPlaying && !cloud.IsPlaying && detached.IsPlaying && !duplicate.IsPlaying,
                "a reopened list must highlight only the first matching recording");
            next.CoverUrl = "fixture-next";
            AssertLook(NextTrackCoverUrl() == next.CoverUrl, "cover prefetch followed the first duplicate");
            _player.Mode = PlayMode.SingleLoop;
            AssertLook(NextTrackCoverUrl() == null, "single repeat should not fetch another cover");
            AssertLook(!IsSameSong(current, cloud), "locator must distinguish a private cloud copy");
            SetSongLiked(cloud, true);
            AssertLook(cloud.IsLiked && first.IsLiked && current.IsLiked && !otherSource.IsLiked &&
                MiniLikeLabel.Text == "取消喜欢", "cloud favorite did not reach the catalog queue");
            SetSongLiked(current, false);
            AssertLook(!cloud.IsLiked && !first.IsLiked && !current.IsLiked && MiniLikeLabel.Text == "添加到我喜欢",
                "catalog unlike left a stale cloud favorite");
        }
        finally
        {
            SetSongLiked(cloud, liked);
            _player.Mode = savedMode;
            if (savedTrack != null) _player.SetQueueAndSelect(savedRows, savedTrack);
            else _player.ClearQueue();
        }
    }
}
