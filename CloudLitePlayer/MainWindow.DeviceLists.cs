using System.IO;
using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly DevicePlaylistStore _devices = new(Path.Combine(AppPaths.DataDirectory, "device-playlists.json"));
    private DeviceBook? _deviceBook;
    private Guid _mixKey;
    private DeviceList? ActiveMix => _deviceBook?.Lists.FirstOrDefault(p => p.Key == _mixKey);
    private bool OnMix => _activeViewKey == "device_lists";
    private readonly PlaylistItem _deviceDrag = new();
    private readonly Dictionary<PlaylistItem, Guid> _deviceTargets = [];
    private List<TrackItem> _addToNew = [];
    private bool _savingDevice;

    private void SetPendingDeviceSongs(List<TrackItem>? songs = null)
    {
        _addToNew = songs?.DistinctBy(DevicePlaylistStore.Key).ToList() ?? [];
        DeviceNewButton.Content = _addToNew.Count == 0 ? "新建" : $"新建并加入 {_addToNew.Count} 首";
        DeviceCancelButton.Visibility = _addToNew.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        DeviceManageButtons.Visibility = _addToNew.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DeviceName.Tag = _addToNew.Count == 0 ? "歌单名称" : "新歌单名称";
    }

    private async void NavDevice_Click(object sender, RoutedEventArgs e) => await OpenDeviceLists();

    private async Task OpenDeviceLists()
    {
        if (!OnMix && PushNavAction(OpenDeviceLists)?.Tracks?.DeviceList is Guid previous)
            _mixKey = previous;
        _activeViewKey = "device_lists";
        _currentSourcePlaylistId = 0;
        UpdateNavIndicators();
        try
        {
            var book = await Task.Run(_devices.Load);
            if (!OnMix) return;
            _deviceBook = book;
            RenderDevice();
        }
        catch (Exception)
        {
            if (!OnMix) return;
            _deviceBook = null;
            ShowTrackView("本机歌单", "无法读取本机歌单，原文件已保留");
            ReplaceCurrentTracks([]);
        }
    }

    private void RenderDevice(bool onlyRows = false)
    {
        if (!OnMix || _deviceBook == null) return;
        var list = ActiveMix ?? _deviceBook.Lists.FirstOrDefault();
        _mixKey = list?.Key ?? Guid.Empty;
        var songs = list?.Songs.Select(s => s.ToTrackItem()).ToList() ?? [];
        var counts = songs.GroupBy(t => t.Source).Select(g => $"{(g.Key == MusicSource.Local ? "本地" : PlatformName(g.Key))} {g.Count()}");
        string summary = list == null ? "输入名称新建歌单，或导入已有备份" :
            songs.Count == 0 ? "在歌曲的添加菜单中选择「本机歌单」，无需绑定平台" :
            string.Join(" · ", counts) + "　仅保存在这台电脑";
        if (!onlyRows)
        {
            ShowTrackView(list?.Name ?? "本机歌单", summary);
            ViewCategoryBadge.Visibility = Visibility.Collapsed;
            DeviceBar.Visibility = Visibility.Visible;
            DeviceSelector.ItemsSource = _deviceBook.Lists;
            DeviceSelector.SelectedItem = list;
            DeviceSelector.Visibility = list == null ? Visibility.Collapsed : Visibility.Visible;
            DeviceName.Text = "";
            SetPendingDeviceSongs();
        }
        else ViewSubtitleText.Text = summary;
        if (list != null) _ = ShowMixArtwork(list);
        HeroActionRow.Visibility = TrackColumns.Visibility = songs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ReplaceCurrentTracks(songs);
    }

    private void DeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!OnMix || DeviceSelector.SelectedItem is not DeviceList target || target.Key == _mixKey) return;
        EndBatchForNavigation();
        _mixKey = target.Key;
        RenderDevice();
    }

    private async Task<bool> SaveDevice(DeviceBook previous, DeviceBook next)
    {
        if (_savingDevice) { ShowToast("正在保存，请稍候"); return false; }
        _savingDevice = true;
        try
        {
            await Task.Run(() => _devices.Save(previous, next));
            _lastMix = null;
            _deviceBook = next;
            return true;
        }
        catch (Exception) { ShowToast("保存失败或歌单已变化，请重新打开。原文件已保留"); return false; }
        finally { _savingDevice = false; }
    }

    private async Task ChangeDeviceList(DeviceBook original, DeviceList next, string message, bool keepScroll = false)
    {
        var updated = new DeviceBook(1, original.Lists.Select(p => p.Key == next.Key ? next : p).ToList());
        if (!await SaveDevice(original, updated)) return;
        if (OnMix && _mixKey == next.Key)
        {
            if (keepScroll)
            {
                ApplyDeviceOrder(next);
            }
            else RenderDevice();
        }
        if (message.Length > 0) ShowToast(message);
    }

    private void ApplyDeviceOrder(DeviceList list)
    {
        var sv = FindDescendant<ScrollViewer>(TracksListBox);
        double offset = sv?.VerticalOffset ?? 0;
        var existing = _allTracksInView.ToDictionary(DevicePlaylistStore.Key);
        _allTracksInView = list.Songs.Select(s => s.ToTrackItem()).Select(t => existing.GetValueOrDefault(DevicePlaylistStore.Key(t), t)).ToList();
        ApplyPlaylistFilter(PlaylistFilterBox.Text);
        sv?.ScrollToVerticalOffset(offset);
    }

    private async void DeviceAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string action } || _deviceBook is not { } book || !OnMix || _savingDevice) return;
        if (action == "cancel")
        {
            SetPendingDeviceSongs();
            DeviceName.Clear();
            return;
        }
        var list = ActiveMix;
        string name = DeviceName.Text.Trim();
        try
        {
            if (action == "export")
            {
                if (book.Lists.Any(p => p.Songs.Any(t => t.CloudOwnerId != 0)) &&
                    !await ConfirmOrderAsync("导出本机歌单？", "含私人云盘曲目和对应账号 ID，仅用于同账号恢复。请妥善保管备份，不要公开分享。", "继续")) return;
                var dialog = new Microsoft.Win32.SaveFileDialog { FileName = $"Ultra-本机歌单-{DateTime.Now:yyyyMMdd-HHmmss}.json", Filter = "JSON|*.json" };
                if (dialog.ShowDialog(this) != true) return;
                if (File.Exists(dialog.FileName)) { ShowToast("请选择新文件名，已保留原有备份"); return; }
                await Task.Run(() => DevicePlaylistStore.Export(dialog.FileName, book));
                ShowToast("已导出本机歌单，不包含音频和本地路径");
                return;
            }
            if (action == "import")
            {
                var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "JSON|*.json" };
                if (dialog.ShowDialog(this) != true) return;
                long user = _api.CurrentUser.UserId;
                var library = await _localMusicLibrary.LoadAsync();
                var preview = await Task.Run(() => DevicePlaylistStore.Preview(dialog.FileName, library, user));
                var merged = await Task.Run(() => DevicePlaylistStore.Merge(book, preview.Book));
                int add = merged.Lists.Sum(p => p.Songs.Count) - book.Lists.Sum(p => p.Songs.Count);
                if (!OnMix || user != _api.CurrentUser.UserId || _deviceBook != book) return;
                if (add == 0 && merged.Lists.Count == book.Lists.Count)
                {
                    ShowToast($"没有需要新增的歌单或歌曲，跳过 {preview.Skipped} 首不可用歌曲");
                    return;
                }
                if (!await ConfirmOrderAsync("导入本机歌单？", $"新增 {merged.Lists.Count - book.Lists.Count} 个歌单、{add} 首。跳过未入库文件或其他账号云盘歌曲 {preview.Skipped} 首。只补缺失，不改已有顺序。不同歌单重名时会自动加序号。", "导入") ||
                    !OnMix || user != _api.CurrentUser.UserId) return;
                if (await SaveDevice(book, merged)) RenderDevice();
                return;
            }
            if (action == "delete")
            {
                if (list == null || !await ConfirmOrderAsync("删除本机歌单？", $"删除「{list.Name}」的本机列表及其中 {list.Songs.Count} 条引用，保留文件和云端歌单。", "删除")) return;
                if (await SaveDevice(book, new(1, book.Lists.Where(p => p.Key != list.Key).ToList()))) RenderDevice();
                return;
            }
            if (string.IsNullOrWhiteSpace(name) || book.Lists.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            { ShowToast("请填写未使用的歌单名称"); DeviceName.Focus(); return; }
            if (action == "rename" && list != null) { await ChangeDeviceList(book, list with { Name = name }, "已重命名"); return; }
            if (action != "new") return;
            var created = DevicePlaylistStore.Append(new(Guid.NewGuid(), name, []), _addToNew);
            if (await SaveDevice(book, new(1, [.. book.Lists, created])))
            {
                _mixKey = created.Key;
                RenderDevice();
                ShowToast($"已创建本机歌单 · {created.Songs.Count} 首");
            }
        }
        catch (Exception) { ShowToast("本机歌单文件无效或不可访问，未覆盖已有数据"); }
    }

    private async void DeviceDest_Click(object sender, RoutedEventArgs e)
    {
        bool batch = sender == BatchDevice;
        var button = batch ? BatchDevice : SongDevice;
        var host = batch ? BatchLists : AddToPlaylistList;
        if (button.Tag is true)
        {
            if (batch) SetupDestinations(true, SelectedBatch(), false);
            else ShowSongDestinations();
            return;
        }
        CancelDestinationLoad();
        int revision = _destinationRevision;
        try
        {
            var book = await Task.Run(_devices.Load);
            if (revision != _destinationRevision) return;
            if (OnMix && !ReferenceEquals(_deviceBook, book))
            {
                _deviceBook = book;
                RenderDevice();
                ShowToast("本机歌单已更新，请重新选择歌曲");
                return;
            }
            _deviceBook = book;
            _boundTargets.Clear();
            _deviceTargets.Clear();
            button.Content = "‹ 返回平台歌单";
            button.Tag = true;
            (batch ? BatchCross : SongCross).Visibility = Visibility.Collapsed;
            (batch ? BatchHint : AddToPlaylistEmptyText).Visibility = Visibility.Collapsed;
            (batch ? BatchHeading : PlaylistActionHeading).Text = "本机歌单 · 不写入云端";
            _deviceTargets.Add(new() { Name = "＋ 新建本机歌单" }, Guid.Empty);
            foreach (var p in book.Lists) _deviceTargets.Add(new() { Name = p.Name, TrackCount = p.Songs.Count, CoverUrl = p.Songs.FirstOrDefault()?.CoverUrl ?? "" }, p.Key);
            host.ItemsSource = _deviceTargets.Keys.ToList();
            host.IsEnabled = true;
            host.Visibility = Visibility.Visible;
        }
        catch (Exception) { ShowToast("无法读取本机歌单，请检查数据目录"); }
    }

    private async Task AddDeviceSongs(Guid key, List<TrackItem> songs, bool batch)
    {
        if (songs.Count == 0 || _deviceBook is not { } book) return;
        if (batch) { BatchDest.IsOpen = false; CloseBatch(); }
        else AddToPlaylistPopup.IsOpen = false;
        if (key == Guid.Empty)
        {
            await OpenDeviceLists();
            if (!OnMix || _deviceBook == null) return;
            SetPendingDeviceSongs(songs);
            DeviceName.Focus();
            return;
        }
        if (book.Lists.Find(p => p.Key == key) is not { } list) return; // Target was resolved against the same snapshot.
        var updated = DevicePlaylistStore.Append(list, songs);
        int added = updated.Songs.Count - list.Songs.Count;
        if (added == 0) { ShowToast("所选歌曲已在本机歌单中"); return; }
        await ChangeDeviceList(book, updated, $"已添加 {added} 首到「{list.Name}」· 仅本机");
    }

    private async void RemoveDevice_Click(object sender, RoutedEventArgs e)
    {
        if (_editSong is not { } t) return;
        AddToPlaylistPopup.IsOpen = false;
        await RemoveDeviceSongs([t]);
    }

    private async Task RemoveDeviceSongs(List<TrackItem> songs)
    {
        if (_deviceBook is not { } book || ActiveMix is not { } list || !OnMix) return;
        var keys = songs.Select(DevicePlaylistStore.Key).ToHashSet();
        if (!await ConfirmOrderAsync("移出本机歌单？", $"从「{list.Name}」移出 {songs.Count} 首，不删除文件或改动平台。", "移出")) return;
        await ChangeDeviceList(book, list with { Songs = list.Songs.Where(s => !keys.Contains(DevicePlaylistStore.Key(s.ToTrackItem()))).ToList() }, "已移出本机歌单");
    }

    private async Task ReorderDevice(int from, int to)
    {
        if (!OnMix || _deviceBook is not { } book || ActiveMix is not { } list ||
            from < 0 || to < 0 || Math.Max(from, to) >= list.Songs.Count) return;
        var songs = list.Songs.ToList();
        songs.RemoveAt(from);
        songs.Insert(to, list.Songs[from]);
        await ChangeDeviceList(book, list with { Songs = songs }, "", true);
    }
}
