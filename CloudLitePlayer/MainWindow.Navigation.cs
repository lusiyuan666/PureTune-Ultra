using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // A bookmark belongs to a visit, not a URL. Two visits to the same artist can
    // have different expansion states. Never keep visual trees or images in history.
    private sealed record NavigationEntry(Func<Task> Open, ArtistPosition? Artist = null,
        TrackPosition? Tracks = null, HomePosition? Home = null);
    private sealed record TrackPosition(string Key, double Offset, string Filter, bool OnlyImports,
        SearchPosition? Search, Guid? DeviceList);
    private sealed record SearchPosition(Dictionary<MusicSource, double> Offsets,
        Dictionary<MusicSource, (List<TrackItem> Tracks, List<ArtistSuggestion> Artists)> Results);
    private sealed record HomePosition(MusicSource Source, double Top, double Playlists, double More, double Charts);
    private sealed record ArtistPosition(string Key, long Session, double Offset, double GridWidth, int AlbumIndex,
        double AlbumTop, bool Expanded, ArtistDetails? Details, List<AlbumItem> Albums);
    private sealed record ArtistDetails(long Id, string Mid, string Name, string Avatar, string Brief,
        bool Followed, List<TrackItem> Songs);

    private bool _artistAlbumsReady;
    private long _artistSession;
    private long ArtistSession(bool qq) => qq ? _qq.LoginGeneration : _api.SessionRevision;

    private NavigationEntry CaptureNavigation(Func<Task> open, AlbumItem? selectedAlbum)
    {
        if (_activeViewKey == "local_music") return new(open); // LocalPage already owns its grid and list offsets.
        if (ArtistProfileView.Visibility == Visibility.Visible)
        {
            CancelWheelScroll(ArtistProfileView);
            int index = selectedAlbum == null ? -1 : _artistAlbums.IndexOf(selectedAlbum);
            double top = 0;
            if (index >= 0 && ArtistAlbumsGrid.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement card)
            {
                top = card.TranslatePoint(default, ArtistProfileView).Y -
                    ((ArtistAlbumsGrid.RenderTransform as TranslateTransform)?.Y ?? 0);
                // Clicking "latest" must not jump to its duplicate in the grid.
                if (top >= ArtistProfileView.ViewportHeight || top + card.ActualHeight <= 0) index = -1;
            }
            else index = -1;

            // Keep the viewport even if we have to refetch incomplete data or a
            // follow operation was still pending when the user left.
            var details = _artistAlbumsReady && ArtistFollowBtn.IsEnabled
                ? new ArtistDetails(_currentArtistId, _currentArtistMid, _currentArtistName,
                    _currentArtistAvatar, _currentArtistBrief, _currentArtistFollowed, _currentArtistAllHotSongs)
                : null;
            return new(open, Artist: new(_activeViewKey, _artistSession, ArtistProfileView.VerticalOffset,
                ArtistAlbumsGrid.ActualWidth, index, top,
                _artistAlbumsReady && ArtistShowMoreAlbumsBtn.Visibility != Visibility.Visible,
                details, details == null ? [] : _currentArtistAllAlbums));
        }
        if (DiscoverView.Visibility == Visibility.Visible)
        {
            CancelWheelScroll(DiscoverView);
            CancelWheelScroll(DiscoverPlaylistsScroll);
            CancelWheelScroll(DiscoverPlaylistsRow2Scroll);
            CancelWheelScroll(TopListsScroll);
            double y = (DiscoverView.Content as PanningScrollPresenter)?.VerticalOffset ?? DiscoverView.VerticalOffset;
            return new(open, Home: new(_activeSource, y, DiscoverPlaylistsScroll.HorizontalOffset,
                DiscoverPlaylistsRow2Scroll.HorizontalOffset, TopListsScroll.HorizontalOffset));
        }
        if (_pendingTrackPosition is { } pending && pending.Key == _activeViewKey)
            return new(open, Tracks: pending);
        if (TrackListView.Visibility != Visibility.Visible || _skeletonActive) return new(open);
        var panel = FindDescendant<TrackScrollPanel>(TracksListBox);
        double offset = panel?.DisplayedOffset ?? 0;
        if (panel?.ScrollOwner is { } viewer) CancelWheelScroll(viewer);
        SearchPosition? search = null;
        if (_activeViewKey.StartsWith("search_", StringComparison.Ordinal))
        {
            // A quick second tab click can precede the new viewport's first layout.
            if (!_searchPositionReady) offset = _searchOffsets.GetValueOrDefault(_searchPlatform);
            search = new(new(_searchOffsets), new(_lastResults));
        }
        return new(open, Tracks: new(_activeViewKey, Math.Max(0, offset), PlaylistFilterBox.Text,
            _onlyImports, search, OnMix ? _mixKey : null));
    }

    private bool SameArtistVisit(ArtistPosition visit) =>
        visit.Key == _activeViewKey && visit.Session == _artistSession;

    private void RestoreArtistAlbums(ArtistPosition visit, List<AlbumItem> albums)
    {
        PresentArtistAlbums(albums, animate: false, expanded: visit.Expanded);
        ArtistProfileView.ScrollToVerticalOffset(visit.Offset);

        // A resize or sidebar change can move a card to a different row. Correct
        // its viewport position once, after WPF measures the restored album grid.
        if (visit.AlbumIndex >= 0)
        {
            int revision = _artistPageRevision;
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (revision != _artistPageRevision || _activeViewKey != visit.Key ||
                    Math.Abs(ArtistAlbumsGrid.ActualWidth - visit.GridWidth) < 0.5 ||
                    ArtistAlbumsGrid.ItemContainerGenerator.ContainerFromIndex(visit.AlbumIndex) is not FrameworkElement card)
                    return;
                double delta = card.TranslatePoint(default, ArtistProfileView).Y - visit.AlbumTop;
                if (Math.Abs(delta) > 0.5)
                    ArtistProfileView.ScrollToVerticalOffset(ArtistProfileView.VerticalOffset + delta);
            }, DispatcherPriority.Loaded);
        }
    }

    private void PresentArtistDetails(ArtistDetails artist, bool animate)
    {
        _currentArtistId = artist.Id;
        _currentArtistMid = artist.Mid;
        _currentArtistFollowed = artist.Followed;
        _currentArtistName = artist.Name;
        _currentArtistAvatar = artist.Avatar;
        _currentArtistBrief = artist.Brief;
        _currentArtistAllHotSongs = artist.Songs;
        ArtistHeroNameText.Text = artist.Name;
        ArtistFollowBtn.IsEnabled = true;
        UpdateArtistFollowVisual();
        SyncLikedFlags(artist.Songs);
        _artistTopSongs9.Clear();
        foreach (var song in artist.Songs.Take(9)) _artistTopSongs9.Add(song);
        ShowArtistSection(ArtistTopSongsGrid, animate, 0);
        _ = ShowArtistImageAsync(artist.Avatar, avatar: true, animate);
    }

    private void PresentArtistAlbums(List<AlbumItem> albums, bool animate, bool expanded = false)
    {
        _artistAlbumsReady = true;
        if (albums.Count == 0) return;
        var latest = _currentArtistLatestAlbum = albums[0];
        ArtistLatestPanel.Visibility = Visibility.Visible;
        ArtistLatestDate.Text = latest.DateText;
        ArtistLatestName.Text = latest.Name;
        ArtistLatestMeta.Text = latest.Size > 0 ? $"{latest.Size} 首歌曲" : "最新发布";
        ShowArtistSection(ArtistLatestPanel, animate, 30);
        _ = ShowArtistImageAsync(latest.CoverUrl, avatar: false, animate);
        PopulateArtistAlbumsPaged(albums, expanded);
        ShowArtistSection(ArtistAlbumsGrid, animate, 80);
    }

    private void ShowArtistSection(UIElement element, bool animate, int delay)
    {
        if (animate) { AnimateArtistSectionIn(element, delay); return; }
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = 1;
        if (element.RenderTransform is TranslateTransform move)
        {
            move.BeginAnimation(TranslateTransform.YProperty, null);
            move.Y = 0;
        }
    }

    private async Task ShowArtistImageAsync(string url, bool avatar, bool animate)
    {
        if (string.IsNullOrEmpty(url)) return;
        int revision = _artistPageRevision;
        var image = await _imageCache.GetImageAsync(url, avatar ? 220 : 200);
        if (image == null || revision != _artistPageRevision || ArtistProfileView.Visibility != Visibility.Visible) return;
        if (avatar) ArtistHeroAvatarBrush.ImageSource = image;
        else ArtistLatestCover.Source = image;
        UIElement target = avatar ? ArtistHeroAvatarEllipse : ArtistLatestCover;
        target.Opacity = 1;
        if (animate) target.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1,
            TimeSpan.FromMilliseconds(avatar ? 300 : 260)) { EasingFunction = SharedEaseOutCubic });
    }
}
