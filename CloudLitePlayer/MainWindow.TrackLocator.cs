using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CloudLitePlayer.Models;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly Dictionary<ListBox, (Button Button, int Index)> _trackLocators = [];

    private void RegisterTrackLocator(ListBox list, Button button)
    {
        button.Tag = list;
        _trackLocators[list] = (button, -1);
        void Resolve() => ResolveTrackLocator(list);
        _player.TrackChanged += _ => Resolve();
        _player.QueueChanged += Resolve;
        ((INotifyCollectionChanged)list.Items).CollectionChanged += (_, _) =>
        {
            // Keep incremental WPF notifications but scan the song list just
            // once per cloud page, including pages with no visible matches.
            if (list.ItemsSource is not CloudTrackRows { Appending: true }) Resolve();
        };
        list.IsVisibleChanged += (_, _) => Resolve();
        list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => UpdateTrackLocator(list)));
        list.SizeChanged += (_, _) => UpdateTrackLocator(list);
        list.IsHitTestVisibleChanged += (_, _) => UpdateTrackLocator(list);
    }

    private void ResolveTrackLocator(ListBox list)
    {
        var button = _trackLocators[list].Button;
        var current = _player.CurrentTrack;
        int index = list.IsVisible && current != null ? PlayingIndex(list, current) : -1;
        _trackLocators[list] = (button, index);
        if (list == TracksListBox)
            button.ToolTip = index >= 0 ? "定位当前播放歌曲" :
                current != null && _allTracksInView.Any(t => IsSameSong(t, current))
                    ? "清除筛选并定位当前播放歌曲" : "在当前账号的歌单中定位，找不到时打开待播清单";
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => UpdateTrackLocator(list));
    }

    private static bool IsSameSong(TrackItem item, TrackItem track)
    {
        if (ReferenceEquals(item, track)) return true;
        if (item.Source != track.Source || item.CloudSongId != track.CloudSongId ||
            item.CloudOwnerId != track.CloudOwnerId) return false;
        if (item.Source == MusicSource.QQ && !string.IsNullOrEmpty(item.ExternalId) &&
            !string.IsNullOrEmpty(track.ExternalId)) return item.ExternalId == track.ExternalId;
        if (item.IsLocal && item.LocalReference.Length != 0 && track.LocalReference.Length != 0)
            return string.Equals(item.LocalReference, track.LocalReference, StringComparison.OrdinalIgnoreCase);
        if (item.CloudSongId > 0) return item.CloudOwnerId > 0;
        return item.Id != 0 && item.Id == track.Id;
    }

    // The exact queue row wins. For a reopened list, prefer the same occurrence
    // when an ID repeats. Never use titles or the displayed row number as keys.
    private int PlayingIndex(ListBox list, TrackItem current)
    {
        int position = _player.CurrentQueueIndex;
        if (position >= 0 && position < list.Items.Count && ReferenceEquals(list.Items[position], current))
            return position;
        int exact = list.Items.IndexOf(current);
        if (exact >= 0) return exact;
        if (list != TracksListBox) return -1;
        var match = PlayingCopy(_allTracksInView, current);
        int found = match == null ? -1 : list.Items.IndexOf(match);
        if (found >= 0) return found;
        for (int i = 0; i < list.Items.Count; i++)
            if (list.Items[i] is TrackItem item && IsSameSong(item, current)) return i;
        return -1;
    }

    private TrackItem? PlayingCopy(IEnumerable<TrackItem> rows, TrackItem? current, bool syncFlags = false)
    {
        TrackItem? first = null, match = null, exact = null;
        int remaining = 0, index = -1;
        foreach (var item in rows)
        {
            index++;
            if (ReferenceEquals(item, current))
            {
                if (!syncFlags) return item;
                exact = item;
            }
            else if (current != null && exact == null && match == null && IsSameSong(item, current))
            {
                if (first == null)
                {
                    first = item;
                    // A different list may also contain this song twice. Only use
                    // the queue occurrence when the first copies line up.
                    for (int i = 0; i < _player.CurrentQueueIndex && i < _player.Queue.Count; i++)
                    {
                        if (!IsSameSong(_player.Queue[i], current)) continue;
                        if (remaining == 0 && i != index) break;
                        remaining++;
                    }
                }
                if (remaining-- == 0) match = item;
            }
            // A paged view may only be enumerable once. Defer the candidates
            // until we know whether a later row is the exact queue instance.
            if (syncFlags && item.IsPlaying && item != first && item != match && item != exact)
                item.IsPlaying = false;
        }
        var chosen = exact ?? match ?? first;
        if (syncFlags)
        {
            if (first != null && first != chosen) first.IsPlaying = false;
            if (match != null && match != chosen) match.IsPlaying = false;
            if (chosen != null) chosen.IsPlaying = true;
        }
        return chosen;
    }

    private double VisibleBottom(ListBox list)
    {
        double bottom = list.ActualHeight;
        if (list == TracksListBox && PlayerPillGlassClipHost.IsVisible)
            bottom = Math.Min(bottom, PlayerPillGlassClipHost.TranslatePoint(new Point(), list).Y);
        return Math.Max(0, bottom);
    }

    private void UpdateTrackLocator(ListBox list)
    {
        // The wheel driver also serves catalog grids and other lists without a locator.
        if (!_trackLocators.TryGetValue(list, out var locator)) return;
        var (button, index) = locator;
        bool hasRow = index >= 0 && index < list.Items.Count;
        bool show = list.IsVisible && list.IsHitTestVisible && (hasRow ||
            list == TracksListBox && (_allTracksInView.Count > 0 || IsPlaylistView) && _player.CurrentTrack != null && _player.Queue.Count > 0);
        if (show && hasRow && list.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement row && row.IsVisible)
        {
            double top = row.TranslatePoint(new Point(), list).Y;
            show = top < -1 || top + row.ActualHeight > VisibleBottom(list) + 1;
        }
        var visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (button.Visibility != visibility) button.Visibility = visibility;
    }

    private int _locateGeneration;

    private CancellationTokenSource? _locateSearch;

    private void CancelTrackLocator()
    {
        _locateGeneration++;
        _locateSearch?.Cancel();
    }

    // All probes are read-only. Navigate only after a song identity match.
    private async Task LocateInLibraryAsync(TrackItem current, int generation)
    {
        using var search = new CancellationTokenSource();
        _locateSearch = search;
        var ct = search.Token;
        var platform = _activeSource;
        var account = Account(platform);
        long Session() => platform == MusicSource.QQ ? _qq.LoginGeneration : _api.SessionRevision;
        long session = Session();
        var view = _activeViewKey;
        var nav = _currentNavAction;
        int opened = _playlistOpenGen, sidebar = _sidebarLoadingGen;
        var library = _userPlaylists.ToArray();
        bool Active() => !ct.IsCancellationRequested && !_isReallyExiting && !_batchBusy &&
            generation == _locateGeneration && ReferenceEquals(current, _player.CurrentTrack) &&
            platform == _activeSource && account == Account(platform) && session == Session();
        bool Searching() => Active() && view == _activeViewKey && opened == _playlistOpenGen &&
            ReferenceEquals(nav, _currentNavAction) && sidebar == _sidebarLoadingGen &&
            _userPlaylists.SequenceEqual(library);

        async Task Jump(PlaylistItem pl, List<TrackItem>? fresh = null)
        {
            if (!Searching()) return;
            // A later catalog page may contain a list the sidebar has never loaded.
            if (!_userPlaylists.Any(p => p.Source == platform && p.Id == pl.Id))
            {
                _userPlaylists.Add(pl);
                SyncSidebarPlaylistGroups();
            }
            if (_isQueueOpen) SetQueueOpen(false);
            int expected = _playlistOpenGen + 1;
            bool OnTarget() => Active() && _playlistOpenGen == expected && _activeViewKey == $"pl_{pl.Id}";
            object? centered = null;
            void Ready()
            {
                if (!OnTarget() || PlayingIndex(TracksListBox, current) < 0) return;
                centered = TracksListBox.ItemsSource;
                _ = CenterPlayingAsync(TracksListBox, current, generation);
            }
            await OpenPlaylistAsync(pl, fresh, Ready);
            if (!OnTarget()) return;
            if (PlayingIndex(TracksListBox, current) < 0)
                ShowToast("歌单已变化或未加载完整，请重新定位");
            else if (!ReferenceEquals(centered, TracksListBox.ItemsSource)) Ready();
        }

        try
        {
            if (account.Length != 0)
            {
                bool complete = true;
                bool Origin(PlaylistItem p) => !string.IsNullOrWhiteSpace(_queueSourceName) &&
                    (p.Name == _queueSourceName || p.Name + " · 已选" == _queueSourceName);
                var candidates = library.Where(p => p.Source == platform).OrderByDescending(Origin).ToArray();
                var checkedIds = new HashSet<long>();
                async Task<bool> ProbeOnline(PlaylistItem pl)
                {
                    if (!Searching()) return true;
                    if (!checkedIds.Add(pl.Id) || current.Source != platform || current.CloudSongId != 0) return false;
                    try
                    {
                        List<TrackItem> rows;
                        bool partial = false;
                        if (platform == MusicSource.QQ)
                            rows = await _qq.GetPlaylistSongsAsync(pl.ExternalId, pl.ExternalKind, ct,
                                requireComplete: true, verifySongId: current.Id);
                        else
                        {
                            var result = await _api.ReadPlaylistForDisplayAsync(pl.Id, ct, current.Id);
                            if (result.Total != result.Tracks.Count) { complete = false; partial = true; }
                            rows = result.Tracks;
                        }
                        if (!Searching()) return true;
                        if (!rows.Any(t => IsSameSong(t, current))) return false;
                        await Jump(pl, partial ? null : rows);
                        return true;
                    }
                    catch (Exception) when (!ct.IsCancellationRequested && Searching()) { complete = false; }
                    return false;
                }

                // Prefer the queue origin, then local matches, before scanning uncached lists.
                async Task<bool> ProbeLocal(PlaylistItem pl)
                {
                    if (!Searching()) return true;
                    if (OwnerOf(pl) is { } owner)
                    {
                        try
                        {
                            var imports = await _crossStore.LoadAsync(owner);
                            if (!Searching()) return true;
                            if (imports.Any(row => IsSameSong(row.Song.ToTrackItem(), current)))
                            {
                                await Jump(pl);
                                return true;
                            }
                        }
                        catch (Exception) when (Searching()) { complete = false; }
                    }
                    if (current.Source != platform) return false;
                    var cached = await GetCachedTracksAsync($"pl_{pl.Id}", platform);
                    if (!Searching()) return true;
                    if (cached == null || !cached.Any(t => IsSameSong(t, current))) return false;
                    await Jump(pl);
                    return true;
                }

                foreach (var pl in candidates)
                    if (await ProbeLocal(pl) || (Origin(pl) && await ProbeOnline(pl))) return;
                if (!Searching()) return;
                ShowToast("正在查找当前账号的歌单…");
                foreach (var pl in candidates)
                    if (await ProbeOnline(pl)) return;

                // A failed/partial sidebar sync must never count as a verified miss.
                if (!Searching()) return;
                var catalog = platform == MusicSource.QQ
                    ? await _qq.GetUserPlaylistsAsync(ct, requireComplete: true)
                    : await _api.GetUserPlaylistsAsync(_api.CurrentUser.UserId, ct, requireComplete: true);
                if (!Searching()) return;
                foreach (var pl in catalog.Where(p => !checkedIds.Contains(p.Id)))
                    if (await ProbeLocal(pl) || await ProbeOnline(pl)) return;
                if (!Searching()) return;
                if (!complete)
                {
                    ShowToast("部分歌单未能核对，请稍后再试");
                    return;
                }
            }
            if (!Searching()) return;
            if (_isSidebarLoading)
            {
                ShowToast("歌单正在同步，请稍后再试");
                return;
            }
            SetQueueOpen(true);
            ShowToast(account.Length == 0 ? "已定位到待播清单" : "当前账号的歌单中没有这首歌，已打开待播清单");
            await CenterPlayingAsync(QueueListBox, current, generation);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception) { if (Active()) ShowToast("未能核对所有歌单，请稍后再试"); }
        finally { if (ReferenceEquals(_locateSearch, search)) _locateSearch = null; }
    }

    private async void LocatePlaying_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ListBox list } || !_trackLocators.ContainsKey(list) ||
            _player.CurrentTrack is not TrackItem current || _batchBusy) return;
        CancelTrackLocator();
        int generation = _locateGeneration;
        if (list == TracksListBox && PlayingIndex(list, current) < 0)
        {
            if (_allTracksInView.Any(t => IsSameSong(t, current)))
            {
                if (BatchActive) CloseBatch();
                _filterCts?.Cancel();
                _suppressFilterRebuild = true;
                try { PlaylistFilterBox.Clear(); }
                finally { _suppressFilterRebuild = false; }
                if (_onlyImports)
                {
                    _onlyImports = false;
                    RenderImportFilter();
                }
                ApplyPlaylistFilter(null);
            }
            else
            {
                await LocateInLibraryAsync(current, generation);
                return;
            }
        }
        await CenterPlayingAsync(list, current, generation);
    }

    private async Task CenterPlayingAsync(ListBox list, TrackItem current, int generation)
    {
        // Realization, recycled containers and pixel offsets can each settle in
        // different layout passes. Stop immediately on user scroll, navigation or track change.
        var source = list.ItemsSource;
        var page = _activeViewKey;
        int index = PlayingIndex(list, current);
        if (index < 0) return;
        var target = list.Items[index];
        var viewer = FindDescendant<ScrollViewer>(list);
        if (viewer != null) CancelWheelScroll(viewer);
        if (list is Helpers.SongListBox songs) songs.TakeRevealDeadline();
        FindDescendant<Helpers.TrackScrollPanel>(list)?.FinishReveal();
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        for (int pass = 0; pass < 7; pass++)
        {
            if (pass > 0) await Task.Delay(20);
            if (generation != _locateGeneration || !list.IsVisible || page != _activeViewKey ||
                !ReferenceEquals(current, _player.CurrentTrack) || !ReferenceEquals(source, list.ItemsSource) ||
                index >= list.Items.Count || !ReferenceEquals(target, list.Items[index])) return;
            viewer ??= FindDescendant<ScrollViewer>(list);
            if (viewer == null || viewer.ViewportHeight <= 0) continue;
            if (list.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement row ||
                !row.IsArrangeValid || row.ActualHeight <= 0)
            {
                list.ScrollIntoView(target);
                continue;
            }
            double center = row.TranslatePoint(new Point(0, row.ActualHeight / 2), list).Y;
            double height = Math.Min(VisibleBottom(list), viewer.ViewportHeight);
            double offset = Math.Clamp(viewer.VerticalOffset + center - height / 2, 0, viewer.ScrollableHeight);
            if (Math.Abs(offset - viewer.VerticalOffset) <= 1 && pass > 0) break;
            viewer.ScrollToVerticalOffset(offset);
        }
        ResolveTrackLocator(list);
    }
}
