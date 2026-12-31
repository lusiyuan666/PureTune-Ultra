using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private sealed class LocalPage(LocalSection section, string? key = null, long? albumTrackId = null)
    {
        internal LocalSection Section { get; } = section;
        internal string? Key { get; } = key;
        internal long? AlbumTrackId { get; } = albumTrackId;
        internal string Filter = "";
        internal double Offset;
        internal bool IsGrid => Section != LocalSection.Songs && Key == null && AlbumTrackId == null;
    }

    private readonly Dictionary<LocalSection, double> _localTabOffsets = [];
    private LocalPage _localPage = new(LocalSection.Songs);
    private CancellationTokenSource? _catalogCts;
    private readonly HashSet<LocalGroup> _avatarRequests = [];
    private LocalArtistPictures? _localPictures;
    private List<LocalGroup> _groups = [];
    private LocalGroup? _detail;
    private int _cardColumns;
    private double _cardSlot;
    private bool BrowsingLocalCards => _activeViewKey == "local_music" && _localPage.IsGrid;

    private void RememberLocalPage()
    {
        if (_activeViewKey != "local_music") return;
        _localPage.Filter = PlaylistFilterBox.Text;
        var scroll = FindDescendant<ScrollViewer>(BrowsingLocalCards ? LocalCards : TracksListBox);
        if (scroll != null) CancelWheelScroll(scroll);
        _localPage.Offset = scroll?.VerticalOffset ?? 0;
        if ((_localPage.IsGrid || _localPage.Section == LocalSection.Songs) && _localPage.Filter.Length == 0)
            _localTabOffsets[_localPage.Section] = _localPage.Offset;
    }

    private void StopCatalog()
    {
        ResetCatalogReveal();
        _catalogCts?.Cancel();
        _catalogCts?.Dispose();
        _catalogCts = null;
        _avatarRequests.Clear();
        _groups = [];
        _detail = null;
        LocalHeroInitial.Text = string.Empty;
        LocalCards.ItemsSource = null;
        LocalNoMatches.Visibility = Visibility.Collapsed;
    }

    private async Task OpenLocalPageAsync(LocalPage page, bool navigate = true)
    {
        if (navigate)
        {
            SetSidebarDrawerOpen(false);
            PushNavAction(() => OpenLocalPageAsync(page));
        }
        StopCatalog();
        _filterCts?.Cancel();
        _localPage = page;
        if (_settings.LocalMusicSection != page.Section.ToString())
        {
            _settings.LocalMusicSection = page.Section.ToString();
            AppSettingsService.SaveAsync(_settings);
        }
        _activeViewKey = "local_music";
        _currentSourcePlaylistId = 0;
        var ct = (_catalogCts = new()).Token;
        UpdateNavIndicators();
        bool reveal = navigate && SystemParameters.ClientAreaAnimation;
        if (reveal)
        {
            TrackListView.Opacity = 0;
            HeroTitles.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 0, TimeSpan.Zero));
            HeroActionRow.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 0, TimeSpan.Zero));
        }
        if (navigate)
        {
            ShowTrackView("本地音乐", "正在读取本地曲库…");
            ReplaceCurrentTracks([]);
        }
        _suppressFilterRebuild = true;
        PlaylistFilterBox.Text = page.Filter;
        _suppressFilterRebuild = false;
        if (page.IsGrid) LocalCount.Text = "正在整理曲库…";
        try
        {
            var tracks = page.Section == LocalSection.Songs
                ? await _localMusicLibrary.LoadAsync(ct)
                : await _localMusicLibrary.LoadTaggedAsync(ct);
            var groups = page.Section == LocalSection.Songs ? new List<LocalGroup>() :
                await Task.Run(() => LocalMusicCatalog.Build(tracks, page.Section, ct), ct);
            if (ct.IsCancellationRequested || _activeViewKey != "local_music") return;
            _localMusicTracks = tracks.ToList();
            _groups = groups;
            _detail = page.AlbumTrackId is long songId
                ? groups.FirstOrDefault(g => g.Songs.Any(t => t.Id == songId))
                : groups.FirstOrDefault(g => g.Key == page.Key);
            if (!page.IsGrid && page.Section != LocalSection.Songs && _detail == null)
            {
                await OpenLocalPageAsync(new(page.Section), false);
                return;
            }

            var visible = _detail?.Songs ?? _localMusicTracks;
            if (page.Section == LocalSection.Songs && _libraryRule.Length != 0)
            {
                string rule = _libraryRule;
                visible = await Task.Run(() => LocalLocations.Filter(visible, rule).ToList(), ct);
                if (ct.IsCancellationRequested || _activeViewKey != "local_music") return;
            }
            ViewTitleText.Text = _detail?.Name ?? (page.Section == LocalSection.Songs && _libraryRule.Length > 0 ? $"本地音乐 · {_libraryRule}" : "本地音乐");
            var prefix = _detail is { IsArtist: false } ? _detail.Subtitle + " · " : "";
            ViewSubtitleText.Text = $"{prefix}共 {visible.Count} 首" + (_detail == null ? " · 文件保留在原位置" : "");
            if (_detail != null)
            {
                LocalHeroInitial.Text = _detail.Initial;
                HeroCoverBorder.Visibility = Visibility.Visible;
                if (_detail.Art is { } cover) _ = LoadHeroCoverAsync(cover);
                else
                {
                    ClearHeroCover();
                    LoadLocalAvatar(_detail);
                }
            }
            else HideHeroCover();
            ReplaceCurrentTracks(visible);
            UpdateLocalMusicVisibility();
            if (reveal && page.Offset <= 0 && !PlaybackVisualsSuspended)
                (page.IsGrid ? LocalCards : TracksListBox).StageViewport(36);
            if (page.Offset > 0 || reveal)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested || _activeViewKey != "local_music") return;
                    if (page.Offset > 0)
                        FindDescendant<ScrollViewer>(page.IsGrid ? LocalCards : TracksListBox)?.ScrollToVerticalOffset(page.Offset);
                    if (reveal) RevealLocalPage();
                }, DispatcherPriority.Loaded);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            ResetCatalogReveal();
            LocalCount.Text = ViewSubtitleText.Text = "读取曲库失败，可重新打开重试";
            ShowToast($"读取本地音乐失败：{ex.Message}");
        }
    }

    private void UpdateLocalMusicVisibility()
    {
        if (LocalTabs == null || LocalCards == null) return;
        bool local = _activeViewKey == "local_music";
        if (!local && _catalogCts != null) StopCatalog();
        bool grid = BrowsingLocalCards;
        if (local) MoveLocalTabLens();
        bool detail = local && !_localPage.IsGrid && _localPage.Section != LocalSection.Songs;
        LocalSongsTab.IsChecked = _localPage.Section == LocalSection.Songs;
        LocalAlbumsTab.IsChecked = _localPage.Section == LocalSection.Albums;
        LocalArtistsTab.IsChecked = _localPage.Section == LocalSection.Artists;
        LocalReturn.Visibility = detail ? Visibility.Visible : Visibility.Collapsed;
        LocalTabs.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        ViewCategoryBadge.Visibility = local || _activeViewKey.StartsWith("search_", StringComparison.Ordinal)
            ? Visibility.Collapsed : Visibility.Visible;
        LocalMusicToolbar.Visibility = local && !detail ? Visibility.Visible : Visibility.Collapsed;
        ClearLocalMusicBtn.IsEnabled = !_importingLocalMusic && _localMusicTracks.Count > 0;
        ClearLocalMusicBtn.Visibility = local && _libraryRule.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        LocalCount.Visibility = LocalCards.Visibility = grid ? Visibility.Visible : Visibility.Collapsed;
        HeroTitles.Visibility = TrackActions.Visibility = TrackColumns.Visibility = TracksListBox.Visibility =
            grid ? Visibility.Collapsed : Visibility.Visible;
        HeroInfo.MinHeight = grid ? 92 : 188;
        PlaylistFilterPlaceholder.Text = grid
            ? _localPage.Section == LocalSection.Albums ? "搜索专辑或歌手" : "搜索歌手"
            : local ? "搜索歌曲、歌手或专辑" : "在歌单内搜索...";
        LocalMusicEmptyState.Visibility = local && _localMusicTracks.Count == 0 && !_importingLocalMusic
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MoveLocalTabLens()
    {
        double to = _localPage.Section switch
        {
            LocalSection.Albums => 66,
            LocalSection.Artists => 132,
            _ => 0
        };
        if (LocalTabLens.GetAnimationBaseValue(TranslateTransform.XProperty) is double target && target == to)
            return;
        double from = LocalTabLens.X;
        LocalTabLens.BeginAnimation(TranslateTransform.XProperty, null);
        LocalTabLens.X = to;
        if (LocalTabs.IsVisible && SystemParameters.ClientAreaAnimation)
            LocalTabLens.BeginAnimation(TranslateTransform.XProperty, CatalogMotion(from, to, 370, 0));
    }

    private DoubleAnimationUsingKeyFrames CatalogMotion(double from, double to, int ms, int delay)
    {
        var motion = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(ms),
            FillBehavior = FillBehavior.Stop
        };
        motion.KeyFrames.Add(new LinearDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        if (delay > 0) motion.KeyFrames.Add(new LinearDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay))));
        motion.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromPercent(1), new KeySpline(.28, .06, .22, 1)));
        if (_settings.TargetFps > 0) Timeline.SetDesiredFrameRate(motion, EffectiveAnimationFps);
        return motion;
    }

    private void ResetCatalogReveal()
    {
        TrackListView.BeginAnimation(OpacityProperty, null);
        TrackListView.Opacity = 1;
        LocalListTravel.BeginAnimation(TranslateTransform.YProperty, null);
        HeroTitles.BeginAnimation(OpacityProperty, null);
        HeroActionRow.BeginAnimation(OpacityProperty, null);
    }

    private void RevealLocalPage()
    {
        TrackListView.Opacity = 1;
        TrackListView.BeginAnimation(OpacityProperty, CatalogMotion(0, 1, 465, 36));
        LocalListTravel.BeginAnimation(TranslateTransform.YProperty, CatalogMotion(13, 0, 515, 36));
        HeroTitles.BeginAnimation(OpacityProperty, CatalogMotion(0, 1, 390, 0));
        HeroActionRow.BeginAnimation(OpacityProperty, CatalogMotion(0, 1, 410, 0));
    }

    private async void LocalTab_Click(object sender, RoutedEventArgs e)
    {
        var section = sender == LocalAlbumsTab ? LocalSection.Albums :
            sender == LocalArtistsTab ? LocalSection.Artists : LocalSection.Songs;
        if (_detail != null && section == _localPage.Section) { LocalReturn_Click(sender, e); return; }
        if (section != _localPage.Section) await OpenLocalPageAsync(new(section) { Offset = _localTabOffsets.GetValueOrDefault(section) });
    }

    private async void LocalReturn_Click(object sender, RoutedEventArgs e)
    {
        if (_navHistory.Count > 0 && _navHistory.Peek().Open == _returnToCards)
            BackNavBtn_Click(sender, e);
        else await OpenLocalPageAsync(new(_localPage.Section));
    }

    private Func<Task>? _returnToCards;
    private async void LocalCard_Click(object sender, RoutedEventArgs e)
    {
        if (!BrowsingLocalCards || sender is not FrameworkElement { DataContext: LocalGroup group }) return;
        _returnToCards = _currentNavAction;
        await OpenLocalPageAsync(new(_localPage.Section, group.Key));
    }

    private void LocalCards_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_isSidebarAnimating && BrowsingLocalCards && e.WidthChanged && LocalCards.ActualWidth > 0)
            LayOutLocalCards(PlaylistFilterBox.Text, resizing: true);
    }

    private void LayOutLocalCards(string? keyword, bool resizing = false)
    {
        double space = Math.Max(140, (LocalCards.ActualWidth > 0 ? LocalCards.ActualWidth : TrackListView.ActualWidth) - 18);
        int columns = Math.Clamp((int)(space / 156), 1, 8);
        double slot = Math.Floor(space / columns);
        // Within one column count only the slot width changes. Keep the
        // realized buttons, their focus, image requests and scroll anchor.
        if (resizing && columns == _cardColumns && LocalCards.ItemsSource is LocalGroup[][] rows)
        {
            if (slot != _cardSlot)
            {
                _cardSlot = slot;
                foreach (var row in rows)
                    foreach (var card in row) card.SlotWidth = slot;
            }
            return;
        }
        _cardColumns = columns;
        _cardSlot = slot;
        string search = LocalMusicCatalog.Key(keyword ?? "");
        var cards = _groups.Where(g => search.Length == 0 || g.Key.Contains(search, StringComparison.Ordinal)
            || LocalMusicCatalog.Key(g.Subtitle).Contains(search, StringComparison.Ordinal)).ToArray();
        foreach (var card in cards) card.SlotWidth = slot;
        // Bound the cache in cards. A small library can reverse direction or
        // scrub to the end without tearing down and rebinding each button.
        // Keep small album collections resident. Limit offscreen network requests for artists,
        // and stay below the bitmap cache's working set in large, heavily virtualized collections.
        int nearbyCards = _localPage.Section == LocalSection.Albums && cards.Length <= 60 ? 60 : 18;
        int nearbyRows = Math.Clamp(nearbyCards / columns, 2, 12);
        var cacheLength = new VirtualizationCacheLength(nearbyRows, nearbyRows);
        if (VirtualizingPanel.GetCacheLength(LocalCards) != cacheLength)
            VirtualizingPanel.SetCacheLength(LocalCards, cacheLength);
        LocalCards.ItemsSource = cards.Chunk(columns).ToArray();
        LocalCount.Text = _localPage.Section == LocalSection.Albums ? $"{cards.Length} 张专辑" : $"{cards.Length} 位歌手";
        LocalNoMatches.Visibility = _groups.Count > 0 && cards.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!resizing && FindDescendant<ScrollViewer>(LocalCards) is { } viewer)
        {
            CancelWheelScroll(viewer);
            viewer.ScrollToTop();
        }
    }

    private void LocalArt_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LocalGroup group }) LoadLocalAvatar(group);
    }

    private void LocalArt_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement { IsLoaded: true } && e.NewValue is LocalGroup group) LoadLocalAvatar(group);
    }

    private async void LoadLocalAvatar(LocalGroup group)
    {
        if (!group.IsArtist || group.Art != null || _catalogCts == null || !_avatarRequests.Add(group)) return;
        var token = _catalogCts.Token;
        try
        {
            _localPictures ??= new(_qq, _api, _imageCache);
            var url = await _localPictures.LookupAsync(group.Name, _activeSource, token);
            if (token.IsCancellationRequested || url == null) return;
            group.SetAvatar(url);
            if (ReferenceEquals(_detail, group)) _ = LoadHeroCoverAsync(url);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { DiagnosticLogger.Error("LocalMusic", "Artist picture unavailable", ex); }
    }
}
