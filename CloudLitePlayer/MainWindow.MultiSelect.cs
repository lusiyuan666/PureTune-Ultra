using System.Collections.Specialized;
using CloudLitePlayer.Helpers;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // Keep one snapshot for the whole operation, even if the queue advances or a filter changes.
    private List<TrackItem> _batchItems = [];
    private string _batchKind = "", _batchTitle = "";
    private PlaylistItem? _batchFrom;
    private TrackItem? _batchAfter;
    private bool _batchBusy, _batchStop;

    private void HeroActionRow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        bool compact = e.NewSize.Width < 586;
        Grid.SetRow(FilterSpace, compact ? 1 : 0);
        Grid.SetColumn(FilterSpace, compact ? 0 : 1);
        Grid.SetColumnSpan(FilterSpace, compact ? 2 : 1);
        FilterSpace.Margin = compact ? new Thickness(0, 6, 0, 0) : new Thickness(8, 0, 0, 0);
        PlaylistFilterBorder.MaxWidth = compact ? double.PositiveInfinity : 250;
    }

    private ItemsControl? _batchHost;
    private Button? _batchToggle;
    private bool _batchLocal;
    private bool BatchActive => _batchHost != null;
    private string _batchView = "";
    private PlaylistOwner? _batchOriginalOwner;

    private void MultiSelect_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { Tag: string kind } toggle || _batchBusy) return;
        if (BatchActive)
        {
            bool same = toggle == _batchToggle;
            CloseBatch();
            if (same) return;
        }
        if (kind == "Tracks" && _skeletonActive) { ShowToast("列表正在加载，请稍候"); return; }
        if (kind == "Daily") DailyBatchTracks.ItemsSource = _dailyPreviewTracks.Take(3).ToList();
        ItemsControl? host = kind switch
        {
            "Tracks" => TracksListBox,
            "Queue" => toggle == MultiCoverQueue ? CoverQueueList : QueueListBox,
            "New" => NewSongsGrid,
            "Artist" => ArtistTopSongsGrid,
            "Daily" => DailyBatchTracks,
            "Picker" => QueueCandidates,
            "Suggestions" => SuggestSongsList,
            _ => null
        };
        if (host == null || !host.HasItems) { ShowToast("当前列表没有可选歌曲"); return; }

        _batchHost = host;
        _batchStop = false;
        _batchToggle = toggle;
        toggle.Content = "取消";
        _batchKind = kind;
        _batchView = _activeViewKey;
        _batchTitle = kind switch
        {
            "Queue" => "待播清单",
            "New" => "新歌速递",
            "Artist" => "歌曲排行",
            "Daily" => "每日推荐",
            "Suggestions" => "搜索建议",
            _ => ViewTitleText.Text
        };
        _batchAfter = kind == "Picker" ? _insertAfter : null;
        _batchLocal = kind == "Tracks" && _activeViewKey == "local_music";
        _batchFrom = kind == "Tracks" ? _createdPlaylists.FirstOrDefault(p =>
            p.Source == _activeSource && _activeViewKey == $"pl_{p.Id}" && PlaylistSongEditor.CanEdit(p)) : null;

        if (kind == "Tracks" && _imports.Length > 0 && _openOwner is { } owner && Viewing(owner))
            _batchFrom = _openPlaylist;
        _batchOriginalOwner = _batchFrom == null ? null : OwnerOf(_batchFrom);
        if (kind == "Daily")
        {
            DailyPreviewTracksPanel.Visibility = Visibility.Collapsed;
            DailyBatchTracks.Visibility = Visibility.Visible;
        }
        if (host == QueueListBox) MainClearButton.Visibility = QueueAddButton.Visibility = CacheQueueButton.Visibility = Visibility.Hidden;
        if (host == CoverQueueList) CoverClearButton.Visibility = CacheCoverButton.Visibility = Visibility.Hidden;
        if (kind == "Tracks")
        {
            NumberHeading.Visibility = Visibility.Hidden;
            BatchHeader.Visibility = Visibility.Visible;
        }
        ClearDrag();
        SongListBox.SetBatchActive(host, true);
        host.PreviewMouseDown += BatchRow_Down;
        host.PreviewMouseUp += BatchRow_Up;
        host.IsVisibleChanged += BatchVisibilityChanged;
        ((INotifyCollectionChanged)host.Items).CollectionChanged += BatchItemsChanged;
        if (kind is "Suggestions" or "Picker") host.PreviewKeyDown += BatchKeyDown;

        BatchRemove.Content = _batchLocal ? "移出曲库" : kind == "Queue" ? "移出待播清单" : "从歌单移除";
        BatchRemove.ToolTip = _batchLocal ? "只移出本地曲库，保留原文件" : kind == "Queue" ? "不影响原歌单" : "跨平台歌曲仅从本机移除，本平台歌曲同步到云端";
        if (kind == "Tracks" && OnMix) BatchRemove.ToolTip = "仅移出当前本机歌单";
        BatchRemove.Visibility = (kind == "Tracks" && OnMix) || _batchLocal || kind == "Queue" || _batchFrom != null ? Visibility.Visible : Visibility.Collapsed;
        BatchPlay.Visibility = kind == "Picker" ? Visibility.Collapsed : Visibility.Visible;
        BatchAppend.Content = _batchAfter == null ? "加入待播清单" : "插入所选";
        BatchAppend.Visibility = kind == "Queue" ? Visibility.Collapsed : Visibility.Visible;
        RefreshBatchRows();
        ShowBatchBar(kind);
    }

    private void ShowBatchBar(string kind)
    {
        var slot = kind switch
        {
            "Queue" => BatchFloatSlot,
            "Suggestions" => BatchSuggestionsSlot,
            "Picker" => BatchPickerSlot,
            _ => BatchPlayerSlot
        };
        if (BatchBar.Parent is Panel old) old.Children.Remove(BatchBar);
        bool compact = kind is "Suggestions" or "Picker";
        BatchBar.Margin = compact ? new Thickness(0, 5, 0, 0) : new Thickness(0);
        BatchTools.Orientation = compact ? Orientation.Vertical : Orientation.Horizontal;
        BatchClose.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        BatchBar.Visibility = Visibility.Visible;
        slot.Children.Add(BatchBar);
        if (slot == BatchPlayerSlot) NormalPlayerControls.Visibility = Visibility.Hidden;
        if (slot == BatchFloatSlot)
        {
            bool main = _batchHost == QueueListBox;
            if (main) TopPlayerBarHost.Visibility = Visibility.Hidden;
            BatchFloat.HorizontalAlignment = main ? HorizontalAlignment.Right : HorizontalAlignment.Center;
            BatchFloat.Margin = new Thickness(10, 0, main ? 14 : 10, 16);
            BatchFloat.Visibility = Visibility.Visible;
            BatchRemove.Foreground = System.Windows.Media.Brushes.LightPink;
        }
        else BatchRemove.SetResourceReference(ForegroundProperty, "ThemeAccentBrush");
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BatchLift.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty,
            new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(310)) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        BatchBar.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(235))
            { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
    }

    private void BatchVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false) EndBatchForNavigation();
    }

    private void EndBatchForNavigation()
    {
        if (_batchBusy) _batchStop = true;
        else if (BatchActive) CloseBatch();
    }

    private void BatchItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_batchBusy && BatchActive)
        {
            BatchDest.IsOpen = false;
            RefreshBatchRows();
        }
    }

    private void RefreshBatchRows()
    {
        // Selection follows the actual items after a filter change, not recycled row containers.
        var items = _batchHost!.Items.OfType<TrackItem>().ToList();
        var keep = items.ToHashSet();
        foreach (var track in _batchItems)
            if (!keep.Contains(track)) track.IsBatchChecked = false;
        _batchItems = items;
        BatchAdd.Visibility = _batchKind != "Picker" && items.Any(CanBatchSync) ? Visibility.Visible : Visibility.Collapsed;
        UpdateBatchSelection();
    }

    private bool CanBatchSync(TrackItem t) => !t.IsLocal || !string.IsNullOrWhiteSpace(t.LocalFilePath);

    private TrackItem? BatchRow(MouseButtonEventArgs e)
    {
        if (_batchHost == null || e.OriginalSource is not DependencyObject node) return null;
        return (ItemsControl.ContainerFromElement(_batchHost, node) as FrameworkElement)?.DataContext as TrackItem;
    }

    private void BatchRow_Down(object sender, MouseButtonEventArgs e)
    {
        if (BatchRow(e) is not { } song) return;
        e.Handled = true;
        if (!_batchBusy && e.ChangedButton == MouseButton.Left && e.ClickCount == 1)
            ToggleBatchSong(song);
    }

    private void BatchRow_Up(object sender, MouseButtonEventArgs e)
    {
        if (BatchRow(e) != null) e.Handled = true;
    }

    private void BatchCheck_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!_batchBusy && sender is CheckBox { DataContext: TrackItem song }) ToggleBatchSong(song);
    }

    private void ToggleBatchSong(TrackItem song)
    {
        if (!_batchItems.Contains(song)) return;
        song.IsBatchChecked = !song.IsBatchChecked;
        UpdateBatchSelection();
    }

    private void UpdateBatchSelection()
    {
        int count = 0;
        bool sync = true;
        foreach (var track in _batchItems)
        {
            if (!track.IsBatchChecked) continue;
            count++;
            if (!CanBatchSync(track)) sync = false;
        }
        bool all = count > 0 && count == _batchItems.Count;
        BatchHeader.IsChecked = count == 0 ? false : all ? true : null;
        BatchCount.Text = $"已选 {count} / {_batchItems.Count}";
        BatchAll.Content = all ? "取消全选" : "全选";
        BatchAll.IsEnabled = BatchHeader.IsEnabled = _batchItems.Count > 0;
        BatchPlay.IsEnabled = BatchAppend.IsEnabled = count > 0;
        BatchAdd.IsEnabled = _batchItems.Any(t => t.IsBatchChecked && CanBatchSync(t));
        BatchAdd.ToolTip = sync ? "添加到自建歌单" : "请选择有效的歌曲";
        BatchRemove.IsEnabled = count > 0 && (_batchFrom == null || sync &&
            (PlaylistSongEditor.CanEdit(_batchFrom) || _batchItems.All(t => !t.IsBatchChecked || t.IsImported)));
    }

    private void BatchAll_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!_batchBusy) SetBatchChecks(!_batchItems.All(t => t.IsBatchChecked));
    }

    private void SetBatchChecks(bool value)
    {
        foreach (var song in _batchItems) song.IsBatchChecked = value;
        UpdateBatchSelection();
    }

    private List<TrackItem> SelectedBatch() => _batchItems.Where(t => t.IsBatchChecked).ToList();

    private void BatchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { BatchClose_Click(this, e); e.Handled = true; }
        else if (!_batchBusy && e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control
                 && Keyboard.FocusedElement is not TextBox)
        {
            SetBatchChecks(true);
            e.Handled = true;
        }
    }

    private void BatchClose_Click(object sender, RoutedEventArgs e)
    {
        if (_batchBusy) { _batchStop = true; BatchClose.Content = "正在停止"; return; }
        if (BatchDest.IsOpen) { BatchDest.IsOpen = false; return; }
        CloseBatch();
    }

    private void CloseBatch()
    {
        if (_batchHost is not { } host) return;
        _batchHost = null;
        host.PreviewMouseDown -= BatchRow_Down;
        host.PreviewMouseUp -= BatchRow_Up;
        host.IsVisibleChanged -= BatchVisibilityChanged;
        host.PreviewKeyDown -= BatchKeyDown;
        ((INotifyCollectionChanged)host.Items).CollectionChanged -= BatchItemsChanged;
        SongListBox.SetBatchActive(host, false);
        foreach (var t in _batchItems) t.IsBatchChecked = false;
        _batchItems = [];
        _batchFrom = null;
        _batchAfter = null;
        if (_batchToggle != null) _batchToggle.Content = "多选";
        _batchToggle = null;
        BatchDest.IsOpen = false;
        BatchLists.ItemsSource = null;
        BatchBar.Visibility = BatchFloat.Visibility = Visibility.Collapsed;
        BatchHeader.Visibility = Visibility.Hidden;
        if (host == QueueListBox) MainClearButton.Visibility = QueueAddButton.Visibility = CacheQueueButton.Visibility = Visibility.Visible;
        if (host == CoverQueueList) CoverClearButton.Visibility = CacheCoverButton.Visibility = Visibility.Visible;
        BatchTools.IsEnabled = BatchAll.IsEnabled = BatchHeader.IsEnabled = true;
        NumberHeading.Visibility = NormalPlayerControls.Visibility = Visibility.Visible;
        if (host == QueueListBox) TopPlayerBarHost.Visibility = Visibility.Visible;
        if (host == DailyBatchTracks)
        {
            DailyBatchTracks.Visibility = Visibility.Collapsed;
            DailyBatchTracks.ItemsSource = null;
            DailyPreviewTracksPanel.Visibility = Visibility.Visible;
        }
        if (_libraryRefreshPending)
        {
            // Closing can be part of navigation. Let that finish before deciding
            // which view, if any, is still eligible to be refreshed.
            _libraryRefreshPending = false;
            Dispatcher.InvokeAsync(() => _ = RefreshLocalMusicViewAsync());
        }
        MarkUserActivity();
    }

    private async void BatchPlay_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedBatch();
        if (selected.Count == 0) return;
        CloseBatch();
        DismissSearchSuggestions();
        ReplacePlaybackQueue(selected, selected[0], _batchTitle + " · 已选");
        await PlayTrackAsync(selected[0]);
    }

    private void BatchAppend_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedBatch();
        bool empty = _player.Queue.Count == 0;
        int added = _player.InsertMany(selected, _batchAfter);
        if (added == 0)
        {
            ShowToast(_batchAfter != null && !_player.Queue.Contains(_batchAfter)
                ? "插入位置已变化，请重新选择。" : "所选歌曲均已在待播清单中。");
            return;
        }
        if (empty)
        {
            ++_queueResetGeneration;
            _isRoamingMode = _isHeartbeatQueueActive = false;
            _queueSourceName = _batchTitle;
            SelectPausedSong(_player.CurrentTrack!);
        }
        CloseBatch();
        AddToPlaylistPopup.IsOpen = false;
        DismissSearchSuggestions();
        QueueMutationCompleted();
        ShowToast($"已加入待播清单 {added} 首" + (added == selected.Count ? "" : $"，跳过重复 {selected.Count - added} 首"));
    }

    private bool ConfirmBatch(string question) => MessageBox.Show(this, question, "批量处理",
        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;

    private async void BatchRemove_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedBatch();
        if (selected.Count == 0) return;
        if (_batchKind == "Tracks" && OnMix) { CloseBatch(); await RemoveDeviceSongs(selected); return; }
        if (_batchKind == "Queue")
        {
            if (!ConfirmBatch($"从待播清单移除所选 {selected.Count} 首？\n原歌单和磁盘文件都会保留。")) return;
            CloseBatch();
            await RemoveQueuedSongsAsync(selected);
        }
        else if (_batchLocal)
        {
            if (_importingLocalMusic) { ShowToast("正在更新本地曲库，请稍候。"); return; }
            if (!ConfirmBatch($"从本地曲库移除所选 {selected.Count} 首？\n磁盘文件和待播清单都会保留。")) return;
            CloseBatch();
            await RemoveLocalSelectionAsync(selected);
        }
        else if (_batchFrom != null) await BatchSyncAsync(selected, _batchFrom, null);
    }

    private void BatchAdd_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedBatch();
        if (!selected.Any(CanBatchSync)) return;
        SetupDestinations(true, selected, false);
        BatchDest.IsOpen = true;
    }

    private async void BatchTarget_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PlaylistItem mix } && _deviceTargets.TryGetValue(mix, out var key))
        { await AddDeviceSongs(key, SelectedBatch(), true); return; }
        if (sender is not Button { DataContext: PlaylistItem target } ||
            !_boundTargets.TryGetValue(target, out var owner) || owner != OwnerOf(target)) return;
        var songs = SelectedBatch();
        BatchDest.IsOpen = false;
        await BatchSyncAsync(songs, null, target);
    }

    private async Task BatchSyncAsync(List<TrackItem> songs, PlaylistItem? from, PlaylistItem? to)
    {
        if (_editingPlaylist) { ShowToast("正在同步歌单，请稍候。"); return; }
        var list = (from ?? to)!;
        var unique = songs.Where(t => t.CloudSongId == 0 && CanBatchSync(t)).DistinctBy(DevicePlaylistStore.Key).ToList();
        var local = unique.Where(t => t.Source != list.Source).ToList();
        var native = unique.Where(t => t.Source == list.Source).ToList();
        if (unique.Count == 0 || !unique.All(CanBatchSync) ||
            native.Count > 0 && (list.Source != _activeSource || !PlaylistSongEditor.CanEdit(list))) return;
        string action = from != null ? "移除" : "添加";
        string question = $"{TargetName(list)}{action} {unique.Count} 首歌？\n不可处理或重复 {songs.Count-unique.Count} 首。";
        if (local.Count > 0) question += $"\n来自其他平台或本地的 {local.Count} 首仅更改本机记录。";
        if (native.Count > 0) question += $"\n本平台 {native.Count} 首会逐首同步到云端。";
        var expected = from != null ? _batchOriginalOwner : OwnerOf(list);
        bool IsValidTarget() => expected != null && expected == OwnerOf(list) &&
            _batchView == _activeViewKey && !_isReallyExiting;
        if (!IsValidTarget() || !ConfirmBatch(question) || !IsValidTarget()) return;
        _editingPlaylist = _batchBusy = true;
        _batchStop = false;
        BatchClose.Content = "停止";
        BatchHeader.IsEnabled = BatchAll.IsEnabled = BatchTools.IsEnabled = false;
        BatchClose.Focus();
        int changed = 0, skipped = 0;
        string failure = "";
        List<TrackItem>? refreshed = null;
        long[]? membership = null;
        try
        {
            if (local.Count > 0)
            {
                changed = await ChangeImportsAsync(list, local, from != null);
                skipped = local.Count - changed;
            }
            foreach (var song in native)
            {
                if (_batchStop || Dispatcher.HasShutdownStarted || _batchView != _activeViewKey) break;
                if (!IsValidTarget() || !CanBatchSync(song)) { failure = "登录状态已变化"; break; }
                BatchCount.Text = $"同步中 {changed + skipped + 1} / {unique.Count}";
                var editor = CreateSongEditor(song, (_, tracks) => (refreshed, membership) = (tracks, null),
                    ids => (refreshed, membership) = (null, ids));
                var result = await editor.EditAsync(song, from, to);
                if (editor.Confirmed) changed++;
                else if (editor.Skipped) skipped++;
                else { failure = result; break; }
            }
            if (IsValidTarget())
            {
                if (membership != null) ApplyVerifiedMembership(list, membership, native);
                else if (refreshed != null) ApplyPlaylistEdit(list, refreshed);
            }
        }
        catch (Exception) { failure = "同步中断，请刷新歌单核对"; }
        finally
        {
            _editingPlaylist = _batchBusy = false;
            BatchClose.Content = "取消";
            CloseBatch();
        }
        var summary = $"已处理 {changed} 首，跳过 {skipped} 首";
        if (_batchStop || failure.Length > 0)
            MessageBox.Show(this, summary + "\n" + (failure.Length > 0 ? failure : "已停止后续同步"), "批量处理");
        else ShowToast(summary);
    }
}
