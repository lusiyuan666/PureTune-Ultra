using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private TrackItem? _insertAfter;
    private bool _menuFromQueue;
    private readonly object _queueSaveLock = new();
    private long _queueSaveGeneration;

    private void QueueRow_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        if (sender == _batchHost) return;
        if (e.OriginalSource is not DependencyObject node ||
            ItemsControl.ContainerFromElement((ListBox)sender, node) is not ListBoxItem { DataContext: TrackItem track } row) return;
        e.Handled = true;
        OpenSongActions(row, track, PlacementMode.MousePoint, fromQueue: true);
    }

    private async void MenuNext_Click(object sender, RoutedEventArgs e)
    {
        if (_editSong is not { } song) return;
        AddToPlaylistPopup.IsOpen = false;
        await EnqueueNextAsync(song);
    }

    private void MenuAppend_Click(object sender, RoutedEventArgs e)
    {
        if (_menuFromQueue) OpenQueuePicker(_editSong);
        else if (_editSong is { } track) AppendSong(track, null);
    }

    private void QueueAdd_Click(object sender, RoutedEventArgs e)
    {
        _editSong = null;
        _menuFromQueue = false;
        SongMenuTrack.Visibility = QueueRemoveAction.Visibility = QueueMenuActions.Visibility = Visibility.Collapsed;
        OpenQueuePicker(null);
        PlaceSongMenu((FrameworkElement)sender, PlacementMode.Bottom);
    }

    private void OpenQueuePicker(TrackItem? after)
    {
        _insertAfter = after;
        ManualCover.Visibility = ReplaceLocal.Visibility = DeviceRemove.Visibility = LocalRemoveAction.Visibility = Visibility.Collapsed;
        QueuePicker.Visibility = Visibility.Visible;
        PlaylistActions.Visibility = SongMenuBody.Visibility = QueueRemoveAction.Visibility = QueueMenuActions.Visibility = Visibility.Collapsed;
        QueuePickerHeader.Text = (after == null ? "添加到队尾" : "插到这首歌之后") + " · 筛选当前页面歌曲";
        // Clear raises TextChanged synchronously. Avoid rebuilding the list twice
        // when a previous picker left a search term behind.
        if (QueueFilter.Text.Length == 0) FilterQueueCandidates();
        else QueueFilter.Clear();
        Dispatcher.BeginInvoke(() =>
        {
            if (AddToPlaylistPopup.IsOpen && QueueFilter.IsVisible) QueueFilter.Focus();
        });
    }

    private void QueueFilter_Changed(object sender, TextChangedEventArgs e)
    {
        if (QueueCandidates != null) FilterQueueCandidates();
    }

    private void FilterQueueCandidates()
    {
        string text = QueueFilter.Text.Trim();
        var existing = _player.Queue.Select(t => (t.Source, t.Id)).ToHashSet();
        var choices = _allTracksInView.Where(t => !existing.Contains((t.Source, t.Id)) &&
            (text.Length == 0 || t.Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
             t.Artists.Contains(text, StringComparison.OrdinalIgnoreCase))).ToList();
        QueueCandidates.ItemsSource = choices;
        // The popup keeps its ListBox between invocations. A filter or a new
        // source must start at its first result even after scrolling to the end.
        if (FindDescendant<ScrollViewer>(QueueCandidates) is { } scroll)
        {
            CancelWheelScroll(scroll);
            scroll.ScrollToTop();
        }
        QueuePickerEmpty.Visibility = choices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void QueuePick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TrackItem track }) AppendSong(track, _insertAfter);
    }

    private void AppendSong(TrackItem track, TrackItem? after)
    {
        AddToPlaylistPopup.IsOpen = false;
        bool empty = _player.Queue.Count == 0;
        if (!_player.InsertInQueue(track, after)) { ShowToast("歌曲已在清单中或插入位置已变化"); return; }
        if (empty)
        {
            _queueSourceName = ViewTitleText.Text;
            SelectPausedSong(track);
        }
        QueueMutationCompleted();
        ShowToast(after == null ? "已添加到待播清单末尾" : "已插入待播清单");
    }

    private void SelectPausedSong(TrackItem song)
    {
        _pendingResumeTrack = song;
        _pendingResumeSeconds = 0;
        OnTrackChanged(song);
        OnPositionUpdated(TimeSpan.Zero, TimeSpan.FromMilliseconds(song.DurationMs));
        _ = LoadArtworkAndAmbientAsync(song, CancellationToken.None);
        _ = RestoreLastLyricsAsync(song);
    }

    private async void MenuRemove_Click(object sender, RoutedEventArgs e)
    {
        if (_editSong is not { } track || !_menuFromQueue) return;
        AddToPlaylistPopup.IsOpen = false;
        await RemoveQueuedSongAsync(track);
    }

    private async void QueueRemove_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { DataContext: TrackItem track })
            await RemoveQueuedSongAsync(track);
    }

    private Task RemoveQueuedSongAsync(TrackItem track) => RemoveQueuedSongsAsync([track]);

    private async Task RemoveQueuedSongsAsync(List<TrackItem> tracks)
    {
        bool resume = _player.IsPlaying;
        bool current = _player.CurrentTrack is { } active && tracks.Contains(active);
        if (current)
        {
            CancelTrackWork(null);
            _pendingResumeTrack = null;
            _pendingResumeSeconds = 0;
        }
        if (!_player.RemoveQueuedTracks(tracks)) return;
        if (current && _player.CurrentTrack is { } next)
        {
            if (resume) await PlayTrackAsync(next);
            else SelectPausedSong(next);
        }
        else if (_player.CurrentTrack == null)
        {
            ResetEmptyQueue();
        }
        SyncPlayingFlags(_allTracksInView);
        QueueMutationCompleted();
    }

    private void QueueClear_Click(object sender, RoutedEventArgs e)
    {
        if (_player.Queue.Count == 0) return;
        bool lyric = ImmersiveLyricsLayer.IsAncestorOf((Button)sender);
        bool light = lyric ? LyricsAreLight : IsCurrentThemeLight;
        ClearQueuePrompt.Resources["QueueMenuSurface"] = FindResource(lyric ? "LyricMenuSurface" : "ThemeSettingsBgBrush");
        ClearQueuePrompt.Resources["QueueMenuText"] = FindResource(lyric ? "LyricInk" : "ThemeTextPrimary");
        ClearQueuePrompt.Resources["QueueMenuDanger"] = light ? BrushNeteaseRed : FreezeBrush(System.Windows.Media.Color.FromRgb(255, 143, 157));
        ClearQueuePrompt.PlacementTarget = (Button)sender;
        ClearQueuePrompt.IsOpen = true;
    }

    private void CancelClearQueue_Click(object sender, RoutedEventArgs e) => ClearQueuePrompt.IsOpen = false;

    private void ConfirmClearQueue_Click(object sender, RoutedEventArgs e)
    {
        ClearQueuePrompt.IsOpen = false;
        if (_player.Queue.Count == 0) return;
        CancelTrackWork(null);
        _pendingResumeTrack = null;
        _pendingResumeSeconds = 0;
        _player.ClearQueue();
        ResetEmptyQueue();
        SyncPlayingFlags(_allTracksInView);
        QueueMutationCompleted();
        ShowToast("待播清单已清空");
    }

    private int _queueResetGeneration;

    private void ResetEmptyQueue()
    {
        ++_queueResetGeneration;
        _queueSourceName = "";
        _isRoamingMode = _isHeartbeatQueueActive = false;
        _settings.LastTrack = null;
        _settings.LastPositionSeconds = 0;
        _lastUiTrack = null;
        ClearChorusMarker();
        _lyricTimingTrackKey = null;
        _rawSweep = [];
        _actualTrackQuality = null;
        UpdateQualityBadgeTexts();
        SweepPopup.IsOpen = false;
        RefreshSweepChoice();
        SetLyricsTarget(null);
        _usingEstimatedSweep = false;
        LyricTimingSource.Text = "暂无歌词";
        CancelLyricCue();
        _wordClock.Stop();
        _lyrics = [];
        _lyricsReleased = false;
        _lyricsBound = false;
        ResetDesktopLyricsTrack(null);
        DropHiddenLyrics();
        BigTitleText.Text = "未播放音乐";
        SetMiniCredits(null);
        // A restore operation may still have an uncancellable image request in flight.
        ++_artworkGeneration;
        _lyricsCoverUrl = null;
        MiniCoverImage.Source = BigCoverImage.Source = BigCoverPrevImage.Source = null;
        ClearArtworkPalette();
        SetImmersiveTrackCredits(new TrackItem());
        PublishNowPlaying(null);
        if (_isLyricsViewOpen) CloseLyricsView_Click(this, new RoutedEventArgs());
        SaveStartupCache();
        UpdateBigLikeVisual(null);
        CurrentTimeText.Text = "00:00";
    }

    private void QueueMutationCompleted()
    {
        if (_isQueueOpen) RefreshQueueList(center: false);
        SaveLastPlaybackState(saveToDisk: true);
        SaveLastQueueIfChanged(_player.CurrentTrack?.Id ?? 0, force: true);
    }
}
