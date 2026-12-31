using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private TrackItem? _editSong;
    private PlaylistItem? _editSource, _editTarget;
    private PlaylistOwner? _editOwner;
    private bool _movingSong, _editingPlaylist;

    private void TrackPlaylistMenu_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Right || !IsSurfaceClick(sender, e)) return;
        if (_batchHost == TracksListBox) return;
        if (e.OriginalSource is not DependencyObject node ||
            ItemsControl.ContainerFromElement(TracksListBox, node) is not ListBoxItem { DataContext: TrackItem track } row)
            return;
        e.Handled = true;
        OpenSongActions(row, track, PlacementMode.MousePoint);
    }

    private void RowAddToPlaylistBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: TrackItem track } button)
            OpenSongActions(button, track, PlacementMode.Bottom);
    }

    private void CollectToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement anchor) return;
        // Keep the original song selected even if playback advances while the menu is open.
        var song = anchor == BigCollectBtn ? _player.CurrentTrack : anchor.Tag as TrackItem;
        if (song == null) return;
        OpenSongActions(anchor, song, PlacementMode.Bottom, collectOnly: true);
    }

    private void OpenSongActions(FrameworkElement anchor, TrackItem track, PlacementMode placement,
        bool fromQueue = false, bool collectOnly = false)
    {
        if (_editingPlaylist) { ShowToast("正在同步歌单，请稍候"); return; }
        bool canEdit = !track.IsLocal || !string.IsNullOrWhiteSpace(track.LocalFilePath);
        _menuFromQueue = fromQueue;
        _editSong = track;
        QueuePicker.Visibility = Visibility.Collapsed;
        QueueMenuActions.Visibility = collectOnly ? Visibility.Collapsed : Visibility.Visible;
        SongMenuTrack.Visibility = Visibility.Visible;
        DeviceRemove.Visibility = OnMix && !fromQueue && !collectOnly && _allTracksInView.Contains(track) ? Visibility.Visible : Visibility.Collapsed;
        LocalRemoveAction.Visibility = !fromQueue && !collectOnly && !track.IsImported && track.IsLocal && _activeViewKey == "local_music"
            ? Visibility.Visible : Visibility.Collapsed;
        ReplaceLocal.Visibility = ManualCover.Visibility = LocalRemoveAction.Visibility;
        QueueRemoveAction.Visibility = fromQueue ? Visibility.Visible : Visibility.Collapsed;
        QueueAppendAction.Content = fromQueue ? "在此后插入" : "加入待播清单";
        QueueNextAction.IsEnabled = _player.CurrentTrack is not { } cur || !AudioPlayerService.SameSong(cur, track);
        QueueNextAction.Opacity = QueueNextAction.IsEnabled ? 1 : .5;
        SongMenuBody.Visibility = canEdit ? Visibility.Visible : Visibility.Collapsed;
        _editSource = collectOnly || fromQueue || !canEdit ? null : _createdPlaylists.FirstOrDefault(p => p.Source == track.Source &&
            _activeViewKey == $"pl_{p.Id}" && PlaylistSongEditor.CanEdit(p));
        bool localImport = !fromQueue && !collectOnly && track.IsImported && _openOwner is { } owner &&
            Viewing(owner) && track.Source != owner.Platform;
        if (localImport) _editSource = _openPlaylist;
        _editOwner = _editSource == null ? null : OwnerOf(_editSource);
        PlaylistMove.IsEnabled = !localImport;
        PlaylistMove.Opacity = localImport ? .4 : 1;
        PlaylistRemove.ToolTip = localImport ? "仅移除本机的跨平台记录" : "从云端歌单移除";
        _editTarget = null;
        _movingSong = false;
        SetSongMenuTrack(track, collectOnly);
        PlaylistActions.Visibility = _editSource == null ? Visibility.Collapsed : Visibility.Visible;
        AddToPlaylistEmptyText.Text = collectOnly ? "暂无可用歌单，请先在侧边栏新建歌单" : "暂无其他可用的自建歌单";
        ShowSongDestinations();
        // Keep the frosted surface over the window, including right/bottom edge clicks.
        PlaceSongMenu(anchor, placement);
    }

    private void UpdateCacheReasonAction(TrackItem track, bool collectOnly)
    {
        CacheSongAction.ToolTip = GetCacheIssue(track) is { } issue
            ? $"上次未缓存 · {issue.Title}。{issue.Detail} 点击重新尝试。"
            : "缓存标准音质，已保存的免费离线缓存会在歌名旁显示圆勾";
        if (!collectOnly && GetCacheIssue(track) is { } failure)
        {
            CacheReasonAction.Content = $"{failure.Title} · 查看原因";
            CacheReasonAction.ToolTip = failure.Detail;
            CacheReasonAction.Visibility = Visibility.Visible;
        }
        else CacheReasonAction.Visibility = Visibility.Collapsed;
    }

    private void SetSongMenuTrack(TrackItem track, bool collectOnly)
    {
        _cacheReasonRequest++;
        CacheReasonAction.IsEnabled = true;
        SongMenuTrack.DataContext = track;
        UpdateCacheReasonAction(track, collectOnly);
        QqAccessAction.Content = track.Source == MusicSource.QQ ? "QQ 免费听" : "网易云免费听";
        QqAccessAction.ToolTip = FreeListenHelp(track.Source);
        QqAccessAction.Visibility = !collectOnly && CanOfferFreeListen(track)
            ? Visibility.Visible : Visibility.Collapsed;
        bool save = !collectOnly && PublicSongFile.Supported(track);
        SaveSongAction.Visibility = CacheSongAction.Visibility = save ? Visibility.Visible : Visibility.Collapsed;
        SongFileActions.Visibility = save || QqAccessAction.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PlaceSongMenu(FrameworkElement anchor, PlacementMode placement)
    {
        SongMenuHost.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = SongMenuHost.DesiredSize;
        var margin = SongMenuHost.Margin;
        bool byMouse = placement == PlacementMode.MousePoint;
        var point = byMouse ? Mouse.GetPosition(RootGrid)
            : anchor.TranslatePoint(new Point(anchor.ActualWidth / 2, anchor.ActualHeight), RootGrid);
        double left = byMouse ? point.X - margin.Left + 4 : point.X - size.Width / 2;
        double top = point.Y + 6 - margin.Top;
        if (top + size.Height > RootGrid.ActualHeight)
            top = point.Y - (byMouse ? 0 : anchor.ActualHeight) - size.Height + margin.Bottom - 6;

        AddToPlaylistPopup.PlacementTarget = RootGrid;
        AddToPlaylistPopup.Placement = PlacementMode.Relative;
        AddToPlaylistPopup.HorizontalOffset = Math.Clamp(left, 0, Math.Max(0, RootGrid.ActualWidth - size.Width));
        AddToPlaylistPopup.VerticalOffset = Math.Clamp(top, 0, Math.Max(0, RootGrid.ActualHeight - size.Height));
        AddToPlaylistPopup.IsOpen = true;
    }

    private DrawingGroup? LyricsSongMenuBackdrop(bool glass)
    {
        // Reuse the already softened album artwork. A live copy of the lyrics
        // layer would rasterize scrolling text and the cover into a second HWND.
        var palette = SongMenuHost.Resources;
        palette["ThemeTextPrimary"] = FindResource("LyricInk");
        palette["GlassDetailText"] = FindResource("LyricSecondary");
        palette["ThemeHoverBrush"] = FindResource("LyricShade");
        palette["GlassLensEdge"] = FindResource("GlassLensEdge");
        palette["GlassPopupTint"] = AudioSurface(true, glass);
        if (!glass) return null;

        var bounds = new RectangleGeometry(new Rect(RootGrid.RenderSize));
        var backdrop = new DrawingGroup();
        backdrop.Children.Add(new GeometryDrawing(new SolidColorBrush(AmbientBaseBrush.Color), null, bounds));
        if (Look.LyricsBackdrop == "CinematicCover" && LyricsMeshImage1.Source is { } image)
            backdrop.Children.Add(new GeometryDrawing(new ImageBrush(image) { Stretch = Stretch.UniformToFill }, null, bounds));
        return backdrop;
    }

    private void SongMenu_Opened(object sender, EventArgs e)
    {
        bool glass = NormalizedGlassIntensity != "Off";
        bool live = !_isLyricsViewOpen && NormalizedGlassIntensity == "High";
        PlaylistRemove.Foreground = FreezeBrush((_isLyricsViewOpen ? LyricsAreLight : IsCurrentThemeLight)
            ? Color.FromRgb(197, 25, 54) : Color.FromRgb(255, 149, 149));
        SongMenuAmbient.Drawing = _isLyricsViewOpen ? LyricsSongMenuBackdrop(glass)
            : glass ? CreatePopupBackdrop() : null;
        SongMenuBackdrop.Visual = live ? MainViewportLayer : null;
        SongMenuFrost.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        if (glass) SongMenuTravel.Changed += SongMenuTravelChanged;
        UpdateSongMenuGlass();
        MoveSongActionLens(PlaylistAdd, animate: false);
        RevealSongMenu(SongMenuHost, SongMenuTravel, opening: true);
    }

    private void SongMenu_Closed(object sender, EventArgs e)
    {
        CancelDestinationLoad();
        _destinationCache = null;
        if (SongMenuHost.Resources.Contains("GlassPopupTint"))
        {
            foreach (string key in new[] { "ThemeTextPrimary", "GlassDetailText", "ThemeHoverBrush", "GlassLensEdge", "GlassPopupTint" })
                SongMenuHost.Resources.Remove(key);
            SyncImmersiveAutoHideTimer();
        }
        // Don't keep a live copy of the scrolling song list once the popup is gone.
        SongMenuTravel.Changed -= SongMenuTravelChanged;
        SongMenuBackdrop.Visual = null;
        SongMenuAmbient.Drawing = null;
        SongMenuHost.BeginAnimation(OpacityProperty, null);
        SongMenuHost.Opacity = 0;
        SongMenuTravel.BeginAnimation(TranslateTransform.YProperty, null);
        SongMenuBody.BeginAnimation(OpacityProperty, null);
        SongMenuBody.Opacity = 1;
        SongBodyTravel.BeginAnimation(TranslateTransform.YProperty, null);
        SongMenuTrack.DataContext = null;
        QueueCandidates.ItemsSource = null;
        _insertAfter = null;
    }

    private void SongMenu_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        SongMenuClip.Rect = new Rect(e.NewSize);
        // Switching to the confirmation page may flip the popup above the anchor.
        if (AddToPlaylistPopup.IsOpen)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, UpdateSongMenuGlass);
    }

    private void SongMenuTravelChanged(object? sender, EventArgs e) => UpdateSongMenuGlass();

    private void UpdateSongMenuGlass()
    {
        if (!AddToPlaylistPopup.IsOpen || !SongMenuHost.IsVisible ||
            !IsVisible || RootGrid.ActualWidth < 1 || RootGrid.ActualHeight < 1) return;

        // Translate through screen coordinates since Popup has a separate visual tree.
        var origin = SongMenuHost.PointToScreen(new Point());
        var corner = SongMenuHost.PointToScreen(new Point(SongMenuHost.ActualWidth, SongMenuHost.ActualHeight));
        SetAmbientRegion(SongMenuAmbient, new Rect(RootGrid.PointFromScreen(origin), RootGrid.PointFromScreen(corner)));
        if (SongMenuBackdrop.Visual != null)
        {
            var content = new Rect(MainViewportLayer.PointFromScreen(origin), MainViewportLayer.PointFromScreen(corner));
            content.Inflate(-SongMenuFrost.Margin.Left, -SongMenuFrost.Margin.Top);
            SongMenuBackdrop.Viewbox = content;
        }
    }

    private static void RevealSongMenu(FrameworkElement surface, TranslateTransform travel, bool opening)
    {
        surface.BeginAnimation(OpacityProperty, null);
        travel.BeginAnimation(TranslateTransform.YProperty, null);
        if (!SystemParameters.ClientAreaAnimation)
        {
            surface.Opacity = 1;
            return;
        }

        var delay = TimeSpan.FromMilliseconds(opening ? 32 : 12);
        surface.Opacity = 0;
        surface.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1,
            TimeSpan.FromMilliseconds(opening ? 175 : 128)) { BeginTime = delay, EasingFunction = SharedEaseInOutCubic });
        travel.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(opening ? 7 : 3, 0,
            TimeSpan.FromMilliseconds(opening ? 230 : 165)) { BeginTime = delay, EasingFunction = SharedEaseOutCubic });
    }

    private void MoveSongActionLens(Button selected, bool animate)
    {
        if (PlaylistActions.Visibility != Visibility.Visible || selected.ActualWidth < 1) return;
        SongActionLens.Width = selected.ActualWidth;
        double from = SongActionTravel.X;
        double to = selected.TranslatePoint(new Point(), PlaylistAdd).X;
        SongActionTravel.BeginAnimation(TranslateTransform.XProperty, null);
        SongActionTravel.X = to;
        if (animate && SystemParameters.ClientAreaAnimation && Math.Abs(from - to) > 0.1)
            SongActionTravel.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(205))
                { EasingFunction = SharedEaseOutQuart, FillBehavior = FillBehavior.Stop });
    }

    private void ShowSongDestinations()
    {
        bool returning = PlaylistConfirmation.Visibility == Visibility.Visible;
        PlaylistConfirmation.Visibility = Visibility.Collapsed;
        SongDestinationSlot.Visibility = Visibility.Visible;
        AddToPlaylistEmptyText.Visibility = AddToPlaylistList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_editSong is { } song) SetupDestinations(false, [song], false);
        if (AddToPlaylistPopup.IsOpen)
        {
            MoveSongActionLens(_movingSong ? PlaylistMove : PlaylistAdd, animate: true);
            if (returning) RevealSongMenu(SongMenuBody, SongBodyTravel, opening: false);
        }
    }

    private void ChooseSongAction(object sender, RoutedEventArgs e)
    {
        _movingSong = sender == PlaylistMove;
        _editTarget = null;
        if (sender == PlaylistRemove) ShowSongConfirmation();
        else ShowSongDestinations();
    }

    private void ShowSongConfirmation()
    {
        if (_editSource == null || _editSong == null) return;
        PlaylistActionHeading.Text = _movingSong ? "移动歌曲" : "移除歌曲";
        CancelDestinationLoad();
        SongDestinationSlot.Visibility = Visibility.Collapsed;
        SongCross.Visibility = Visibility.Collapsed;
        AddToPlaylistEmptyText.Visibility = Visibility.Collapsed;
        PlaylistConfirmation.Visibility = Visibility.Visible;
        PlaylistConfirmationText.Text = _movingSong
            ? $"确认将《{_editSong.Name}》从{TargetName(_editSource)}移动到「{_editTarget?.Name}」？"
            : $"确认从{TargetName(_editSource)}移除《{_editSong.Name}》？这不会删除音频文件。";
        if (_editSource.Source != _editSong.Source)
            PlaylistConfirmationText.Text = $"仅从本机的「{_editSource.Name}」移除《{_editSong.Name}》？不会修改任何云端歌单。";
        PlaylistConfirmButton.Content = _movingSong ? "确认移动" : "确认移除";
        if (_movingSong) PlaylistConfirmButton.SetResourceReference(BackgroundProperty, "ThemeAccentBrush");
        else PlaylistConfirmButton.Background = FreezeBrush(Color.FromRgb(210, 35, 55));
        MoveSongActionLens(_movingSong ? PlaylistMove : PlaylistRemove, animate: true);
        RevealSongMenu(SongMenuBody, SongBodyTravel, opening: false);
    }

    private void CancelSongAction(object sender, RoutedEventArgs e) => ShowSongDestinations();

    private async void AddToPlaylistTarget_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PlaylistItem mix } && _deviceTargets.TryGetValue(mix, out var key) && _editSong is { } song)
        { await AddDeviceSongs(key, [song], false); return; }
        if (sender is not FrameworkElement { Tag: PlaylistItem target } || _editSong == null ||
            !_boundTargets.TryGetValue(target, out var owner) || owner != OwnerOf(target)) return;
        _editTarget = target;
        if (_movingSong) ShowSongConfirmation();
        else
        {
            var selected = _editSong;
            if (selected.Source == target.Source)
            {
                AddToPlaylistPopup.IsOpen = false;
                if (!await ConfirmOrderAsync("添加到云端歌单", $"将《{selected.Name}》添加到{TargetName(target)}？", "确认添加")
                    || owner != OwnerOf(target) || _isReallyExiting) return;
            }
            await EditPlaylistSongAsync(selected, null, target);
        }
    }

    private async void ConfirmSongAction(object sender, RoutedEventArgs e)
    {
        if (_editSong == null || _editSource == null || (_movingSong && _editTarget == null)) return;
        if (_editOwner is not { } expected || expected != OwnerOf(_editSource) ||
            (_movingSong && (_editTarget == null || !_boundTargets.TryGetValue(_editTarget, out var target) ||
                target != OwnerOf(_editTarget) || target.User != expected.User || target.Platform != expected.Platform)))
        {
            AddToPlaylistPopup.IsOpen = false;
            ShowToast("账号或歌单已变更，请重新选择");
            return;
        }
        await EditPlaylistSongAsync(_editSong, _editSource, _movingSong ? _editTarget : null);
    }

    private async Task EditPlaylistSongAsync(TrackItem song, PlaylistItem? from, PlaylistItem? to)
    {
        AddToPlaylistPopup.IsOpen = false;
        if (_editingPlaylist) return;
        _editingPlaylist = true;
        try
        {
            if ((from ?? to) is { } list && song.Source != list.Source)
            {
                if (from != null && to != null) return;
                try
                {
                    int n = await ChangeImportsAsync(list, [song], from != null);
                    ShowToast(n == 0 ? "歌单中已存在此记录或已移除" :
                        from != null ? "已从本机歌单移除" : $"已添加到「{list.Name}」· 仅保存在本机");
                }
                catch (Exception) { ShowToast("未能保存跨平台记录，请检查账号和数据目录"); }
                return;
            }
            if (song.IsLocal) return;
            var editor = CreateSongEditor(song, ApplyPlaylistEdit);
            ShowToast("正在同步歌单…");
            ShowToast(await editor.EditAsync(song, from, to));
        }
        finally { _editingPlaylist = false; }
    }

    private PlaylistSongEditor CreateSongEditor(TrackItem song, Action<PlaylistItem, List<TrackItem>> refresh,
        Action<long[]>? deferPartial = null)
    {
        bool qq = song.Source == MusicSource.QQ;
        var account = Account(song.Source);
        bool SameAccount() => account.Length != 0 && account == Account(song.Source) && _activeSource == song.Source;
        bool StillOwned(PlaylistItem list) => SameAccount() &&
            _createdPlaylists.Any(p => p.Id == list.Id && p.Source == song.Source &&
                p.ExternalKind == list.ExternalKind && p.ExternalId == list.ExternalId && p.IsMine);

        if (!qq) return _api.CreatePlaylistEditor(StillOwned, refresh, (list, ids) =>
        {
            if (!StillOwned(list)) return;
            if (deferPartial != null) deferPartial(ids);
            else ApplyVerifiedMembership(list, ids, [song]);
        });

        return new PlaylistSongEditor(
            p => StillOwned(p) ? _qq.GetPlaylistSongsAsync(p.ExternalId, p.ExternalKind,
                requireComplete: true, verifySongId: song.Id) : throw new PlaylistSongEditor.SessionChanged(),
            (p, track, add) => StillOwned(p) ? _qq.ChangePlaylistSongAsync(p, track, add)
                : throw new PlaylistSongEditor.SessionChanged(),
            (list, songs) => { if (SameAccount()) refresh(list, songs); });
    }

    private readonly HashSet<string> _incompletePlaylists = [];

    private void InvalidatePartialPage(string page, MusicSource source)
    {
        if (PlaylistCacheKey(page, source) is not { } key) return;
        _incompletePlaylists.Add(key);
        _playlistMemoryCache.Remove(key);
    }

    private void ApplyVerifiedMembership(PlaylistItem list, long[] ids, IEnumerable<TrackItem> edits)
    {
        // Preserve the verified count even when details for unavailable songs are missing.
        var page = $"pl_{list.Id}";
        var current = _createdPlaylists.FirstOrDefault(p => p.Id == list.Id && p.Source == list.Source) ?? list;
        if (_activeViewKey != page)
        {
            current.TrackCount = ids.Length;
            InvalidatePartialPage(page, list.Source);
            SaveStartupCache();
            return;
        }
        var known = _allTracksInView.Concat(edits).Where(t => !t.IsImported && t.Source == list.Source)
            .DistinctBy(t => t.Id).ToDictionary(t => t.Id);
        var rows = ids.Where(known.ContainsKey).Select(id => known[id].CopyQueueRow()).ToList();
        for (int i = 0; i < rows.Count; i++) rows[i].Index = i + 1;
        if (rows.Count != ids.Length) InvalidatePartialPage(page, list.Source);
        ApplyPlaylistEdit(current, rows, null, rows.Count == ids.Length ? null : ids.Length);
    }

    private void ApplyPlaylistEdit(PlaylistItem playlist, List<TrackItem> tracks) =>
        ApplyPlaylistEdit(playlist, tracks, null);

    private void ApplyPlaylistEdit(PlaylistItem playlist, List<TrackItem> tracks, List<TrackItem>? alreadyDisplayed, int? partialTotal = null)
    {
        var key = $"pl_{playlist.Id}";
        if (partialTotal == null) SaveNativeTracks(key, playlist.Source, tracks);
        if (playlist.Source != _activeSource) return;
        var current = _createdPlaylists.FirstOrDefault(p => p.Id == playlist.Id) ?? playlist;
        current.TrackCount = partialTotal ?? tracks.Count;
        SyncQqPlaylistCoverFromTracks(current, tracks, key);
        if (_activeViewKey == key && !ReferenceEquals(alreadyDisplayed, _allTracksInView))
        {
            // Retain search and scroll position. The running queue is independent.
            _playlistOpenGen++;
            var viewer = FindDescendant<ScrollViewer>(TracksListBox);
            double offset = viewer?.VerticalOffset ?? 0;
            if (viewer != null) CancelWheelScroll(viewer);
            tracks = ComposePlaylist(current, tracks);
            SyncLikedFlags(tracks);
            SyncPlayingFlags(tracks);
            _allTracksInView = tracks;
            ApplyPlaylistFilter(PlaylistFilterBox.Text);
            viewer?.ScrollToVerticalOffset(offset);
            ViewSubtitleText.Text = partialTotal == null ? $"共 {tracks.Count} 首歌曲"
                : $"共 {current.TotalTrackCount} 首歌曲 · 部分歌曲资料暂缺";
            AppendTotalDurationToSubtitle(tracks);
        }
        SaveStartupCache();
    }
}
