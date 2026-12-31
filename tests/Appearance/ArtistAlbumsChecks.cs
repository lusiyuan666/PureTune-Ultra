using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // Reuse the real templates without issuing network requests or changing the visible artist.
    private void CheckArtistAlbums(Action<int> pump)
    {
        static FrameworkElement Card(ItemsControl list, int i) =>
            (FrameworkElement)VisualTreeHelper.GetChild(list.ItemContainerGenerator.ContainerFromIndex(i), 0);

        foreach (double dpi in new[] { 1.0, 1.25, 1.5, 1.75, 2.0 })
        {
            var root = new StackPanel { UseLayoutRounding = true, SnapsToDevicePixels = true };
            VisualTreeHelper.SetRootDpi(root, new DpiScale(dpi, dpi));
            var ranking = new ItemsControl
            {
                Margin = new Thickness(326, 0, 0, 0),
                ItemsPanel = ArtistTopSongsGrid.ItemsPanel,
                ItemTemplate = ArtistTopSongsGrid.ItemTemplate,
                ItemsSource = Enumerable.Range(1, 9).Select(i => new TrackItem { Name = $"歌曲 {i}" }).ToArray()
            };
            var albums = new ItemsControl
            {
                Margin = ArtistAlbumsGrid.Margin,
                ItemsPanel = ArtistAlbumsGrid.ItemsPanel,
                ItemTemplate = ArtistAlbumsGrid.ItemTemplate,
                ItemsSource = Enumerable.Range(1, 24).Select(i => new AlbumItem
                {
                    Name = i == 1 ? new string('长', 80) : $"专辑 {i}",
                    PublishTimeMs = 1_640_995_200_000
                }).ToArray()
            };
            root.Children.Add(ranking);
            root.Children.Add(albums);
            foreach (var (width, columns) in new[] { (825, 5), (593, 4), (1166, 7), (1320, 8), (825, 5) })
            {
                root.Measure(new Size(width, double.PositiveInfinity));
                root.Arrange(new Rect(0, 0, width, root.DesiredSize.Height));
                root.UpdateLayout();
                var lastSong = Card(ranking, 2);
                double right = lastSong.TranslatePoint(new Point(lastSong.ActualWidth, 0), root).X;
                Point origin = Card(albums, 0).TranslatePoint(default, root);
                double previousRight = 0;
                for (int i = 0; i < albums.Items.Count; i++)
                {
                    var card = (StackPanel)Card(albums, i);
                    var cover = (ArtistAlbumCover)card.Children[0];
                    Point top = cover.TranslatePoint(default, root);
                    string at = $"dpi {dpi}, width {width}, album {i}";
                    AssertLook(cover.ActualWidth > 0 && Math.Abs(cover.ActualWidth - cover.ActualHeight) * dpi < 0.01 &&
                        cover.Clip is RectangleGeometry clip && clip.Rect.Size == cover.RenderSize, "square cover " + at);
                    if (i % columns == 0)
                        AssertLook(Math.Abs(top.X) * dpi < 0.01, "left edge " + at);
                    else
                        AssertLook(Math.Abs(top.X - previousRight - 16) * dpi < 1.01, "gutter " + at);
                    AssertLook(i < columns ? top.Y == origin.Y : top.Y > origin.Y, "wrap " + at);
                    previousRight = top.X + cover.ActualWidth;
                    if ((i + 1) % columns == 0)
                        AssertLook(Math.Abs(previousRight - right) * dpi < 1.01, "ranking edge " + at);
                }
            }
        }
        Console.WriteLine("PASS artist album grids, square clips, resize, ranking alignment, 100–200% DPI");

        var before = ArtistProfileView.Visibility;
        var oldAlbums = _currentArtistAllAlbums;
        try
        {
            ArtistProfileView.Visibility = Visibility.Visible;
            var first = Enumerable.Range(1, 100).Select(i => new AlbumItem { Name = $"A{i}" }).ToList();
            var second = Enumerable.Range(1, 49).Select(i => new AlbumItem { Name = $"B{i}" }).ToList();
            PopulateArtistAlbumsPaged(first);
            ArtistShowMoreAlbums_Click(this, new RoutedEventArgs());
            AssertLook(_artistAlbums.Count is > 24 and < 100, "artist expansion monopolized the first frame");
            PopulateArtistAlbumsPaged(second);
            pump(110);
            AssertLook(_artistAlbums.SequenceEqual(second.Take(24)), "old artist resumed in the new profile");
            ArtistShowMoreAlbums_Click(this, new RoutedEventArgs());
            ArtistShowMoreAlbums_Click(this, new RoutedEventArgs());
            for (int i = 0; i < 40 && _artistAlbums.Count < second.Count; i++) pump(30);
            AssertLook(_artistAlbums.SequenceEqual(second), "incomplete or duplicate album batches");
            PopulateArtistAlbumsPaged(first);
            ArtistShowMoreAlbums_Click(this, new RoutedEventArgs());
            int partial = _artistAlbums.Count;
            ArtistProfileView.Visibility = Visibility.Collapsed;
            pump(110);
            AssertLook(_artistAlbums.Count == partial, "hidden artist continued to build album cards");
        }
        finally
        {
            ArtistProfileView.Visibility = before;
            PopulateArtistAlbumsPaged(oldAlbums);
        }
        Console.WriteLine("PASS partial artist expansion, navigation cancellation and duplicate click");
    }

    private void CheckNavigationHistory(Action<int> pump, Action<Button> click)
    {
        var history = _navHistory.Reverse().ToArray();
        var previous = _currentNavAction;
        double width = Width;
        var albums = Enumerable.Range(1, 75).Select(i => new AlbumItem { Id = i, Name = $"Album {i}" }).ToList();
        var songs = Enumerable.Range(1, 100).Select(i => new TrackItem
            { Id = i, Name = (i % 2 == 0 ? "even" : "odd") + i }).ToList();
        int loads = 0;
        Task Artist()
        {
            var visit = PushNavAction(Artist)?.Artist;
            _activeViewKey = "artist_fixture";
            ++_artistPageRevision;
            UpdateNavIndicators();
            if (!PrepareArtistProfile("Fixture", false, visit))
            {
                loads++;
                PresentArtistDetails(new(1, "", "Fixture", "", "", false, songs), animate: false);
                PresentArtistAlbums(albums, animate: false);
            }
            return Task.CompletedTask;
        }
        Task Album()
        {
            PushNavAction(Album, albums[57]);
            _activeViewKey = "album_fixture";
            UpdateNavIndicators();
            ShowTrackView("Album", "");
            ReplaceCurrentTracks(songs);
            return Task.CompletedTask;
        }
        double Top() => ((FrameworkElement)ArtistAlbumsGrid.ItemContainerGenerator.ContainerFromIndex(57))
            .TranslatePoint(default, ArtistProfileView).Y;
        void Back() { click(BackNavBtn); pump(260); }
        try
        {
            _navHistory.Clear();
            _currentNavAction = null;
            Width = 1160;
            _ = Artist();
            pump(120);
            click(ArtistShowMoreAlbumsBtn);
            for (int i = 0; i < 50 && _artistAlbums.Count < 75; ++i) pump(30);
            pump(100);
            ArtistProfileView.ScrollToVerticalOffset(Top() - 160);
            pump(120);
            double offset = ArtistProfileView.VerticalOffset, top = Top();
            AssertLook(offset > 1000 && Math.Abs(top - 160) < 2, "deep album anchor");
            _ = Album();
            pump(150);
            PlaylistFilterBox.Text = "even";
            pump(280);
            var viewer = FindDescendant<ScrollViewer>(TracksListBox)!;
            viewer.ScrollToVerticalOffset(600);
            pump(160);
            _ = Artist();
            pump(180);
            AssertLook(_artistAlbums.Count == 24 && ArtistProfileView.VerticalOffset < 1, "fresh artist visit");
            Back();
            AssertLook(PlaylistFilterBox.Text == "even" && _currentTracks.Count == 50 &&
                Math.Abs(viewer.VerticalOffset - 600) < 1, "filtered album history");
            Back();
            AssertLook(loads == 2 && _artistAlbums.SequenceEqual(albums) &&
                Math.Abs(ArtistProfileView.VerticalOffset - offset) < 1 && Math.Abs(Top() - top) < 1,
                "back restored the wrong visit to the same artist");
            _ = Album();
            Width = 1470;
            pump(190);
            Back();
            AssertLook(Math.Abs(Top() - top) < 2 && loads == 2, "album position after reflow");
            _ = Artist();
            click(ArtistShowMoreAlbumsBtn);
            AssertLook(_artistAlbums.Count is > 24 and < 75, "expansion fixture");
            _ = ShowArtistAllTopSongsAsync("Fixture", "", songs);
            Back();
            AssertLook(_artistAlbums.SequenceEqual(albums) && loads == 3, "aborted expansion on return");
            Console.WriteLine("PASS artist back, repeated visits, filter and offset, reflow and interrupted expansion");
        }
        finally
        {
            Width = width;
            _navHistory.Clear();
            foreach (var entry in history) _navHistory.Push(entry);
            _currentNavAction = previous;
            _pendingTrackPosition = null;
            UpdateBackButtonState();
        }
    }
}
