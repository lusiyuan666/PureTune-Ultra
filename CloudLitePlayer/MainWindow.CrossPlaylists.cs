using System.IO;
using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly CrossPlaylistStore _crossStore = new(Path.Combine(AppPaths.DataDirectory, "CrossPlatform"));
    private PlaylistOwner? _openOwner;
    private PlaylistItem? _openPlaylist;
    private ImportedTrack[] _imports = [];
    private bool _onlyImports;
    private long[] _nativeOrder = [];
    private TaskCompletionSource<bool>? _orderDecision;

    private Task<bool> ConfirmOrderAsync(string title, string text, string action)
    {
        if (_orderDecision != null || RoamPrompt.IsVisible || _isReallyExiting) return Task.FromResult(false);
        DialogHeading.Text = title;
        OrderPromptText.Text = text;
        RoamAccept.Content = action;
        var decision = _orderDecision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ShowRoamPrompt();
        return decision.Task;
    }

    private void RefreshOrderHint()
    {
        bool enabled = _openPlaylist is { } p && _openOwner is { } owner && Viewing(owner) &&
            (PlaylistSongEditor.CanEdit(p) || IsLikes(p));
        OrderSyncButton.IsEnabled = enabled && !_editingPlaylist && !BatchActive;
        OrderSyncButton.Opacity = OrderSyncButton.IsEnabled ? 1 : .55;
        OrderSyncHint.Text = !enabled ? "请先打开你的歌单或「我喜欢的音乐」，再到这里同步。" :
            !OrderSyncButton.IsEnabled ? "请先完成歌单操作或退出多选。" :
            $"从{PlatformName(_openPlaylist!.Source)}读取「{_openPlaylist.Name}」的顺序，保留跨平台歌曲。";
    }

    private async void OrderSync_Click(object sender, RoutedEventArgs e)
    {
        if (_editingPlaylist || BatchActive || _openPlaylist is not { } list || _openOwner is not { } owner ||
            !Viewing(owner) || OwnerOf(list) != owner || !(PlaylistSongEditor.CanEdit(list) || IsLikes(list))) return;
        _editingPlaylist = true;
        OrderSyncButton.IsEnabled = false;
        try
        {
            if (_nativeOrder.Length > 0 && !await ConfirmOrderAsync("同步平台顺序",
                $"用{PlatformName(list.Source)}的顺序替换「{list.Name}」的本机排序？跨平台歌曲会保留。此操作不会写入云端。", "同步顺序"))
                return;
            if (!Viewing(owner) || _isReallyExiting) return;
            ++_playlistOpenGen;
            OrderSyncHint.Text = "正在读取平台歌单…";
            var token = _updateLifetime.Token;
            var fresh = list.Source == MusicSource.QQ
                ? await _qq.GetPlaylistSongsAsync(list.ExternalId, list.ExternalKind, token, requireComplete: true)
                : await _api.ReadOwnedOrderAsync(list.Id, IsLikes(list), token);
            if (!Viewing(owner) || token.IsCancellationRequested) return;
            if (fresh.Any(t => t.Source != owner.Platform || t.IsImported) ||
                fresh.DistinctBy(t => t.Id).Count() != fresh.Count) throw new InvalidDataException();
            if (_nativeOrder.Length > 0)
            {
                var saved = await _crossStore.OrderAsync(owner, _imports, [], list.Name);
                if (!Viewing(owner) || token.IsCancellationRequested) return;
                _imports = saved;
                _nativeOrder = [];
            }
            ApplyPlaylistEdit(list, fresh);
            OrderSyncHint.Text = $"已同步「{list.Name}」的 {fresh.Count} 首平台曲目，保留 {_imports.Length} 首跨平台歌曲。";
        }
        catch (Exception)
        {
            OrderSyncHint.Text = "同步失败，未能核对完整歌单。请检查登录状态和网络后重试。";
        }
        finally
        {
            _editingPlaylist = false;
            OrderSyncButton.IsEnabled = true;
        }
    }
    private int _destinationRevision;
    private CancellationTokenSource? _destinationLoad;
    private (MusicSource Platform, string Account, List<PlaylistItem> Lists)? _destinationCache;

    private void CancelDestinationLoad()
    {
        ++_destinationRevision;
        _destinationLoad?.Cancel();
        _destinationLoad?.Dispose();
        _destinationLoad = null;
    }

    private void BatchDest_Closed(object sender, EventArgs e)
    {
        CancelDestinationLoad();
        _destinationCache = null;
    }
    private bool _crossDestinations;
    private readonly Dictionary<PlaylistItem, PlaylistOwner> _boundTargets = [];
    private readonly Dictionary<string, (string Name, long Id)> _backupNames = new(StringComparer.OrdinalIgnoreCase);

    private void RememberList(PlaylistItem playlist, PlaylistOwner owner)
    {
        _backupNames[owner.Filename] = (playlist.Name, playlist.Id);
    }

    private async void ExportCross_Click(object sender, RoutedEventArgs e)
    {
        if (!ExportCrossButton.IsEnabled) return;
        ExportCrossButton.IsEnabled = false;
        BackupStatus.Text = "";
        BackupStatus.Visibility = Visibility.Collapsed;
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出跨平台歌单备份", FileName = $"PureTune-跨平台歌单-{DateTime.Now:yyyyMMdd-HHmmss}.json",
                DefaultExt = ".json", Filter = "歌单备份 (*.json)|*.json", OverwritePrompt = true,
                AddExtension = true
            };
            if (dialog.ShowDialog(this) != true) return;
            BackupStatus.Visibility = Visibility.Visible;
            BackupStatus.Text = "正在导出…";
            var result = await _crossStore.ExportAsync(dialog.FileName, new Dictionary<string, (string, long)>(_backupNames));
            BackupStatus.Text = result.Songs == 0 ? "暂无跨平台曲目，没有生成文件" :
                $"已导出 {result.Lists} 个歌单，共 {result.Songs} 首跨平台歌曲";
        }
        catch (InvalidDataException) { BackupStatus.Text = "跨平台记录损坏，导出已停止，原备份未改动"; }
        catch (System.Text.Json.JsonException) { BackupStatus.Text = "无法读取跨平台记录，原备份未改动"; }
        catch (InvalidOperationException ex) { BackupStatus.Text = ex.Message; }
        catch (Exception) { BackupStatus.Text = "导出失败，请检查保存位置、写入权限和磁盘空间"; }
        finally
        {
            ExportCrossButton.IsEnabled = true;
            if (BackupStatus.Text != "正在导出…" && BackupStatus.Text.Length > 0)
                BackupStatus.Visibility = Visibility.Visible;
        }
    }

    private static string PlatformName(MusicSource source) => source == MusicSource.QQ ? "QQ 音乐" : "网易云音乐";
    private static MusicSource Other(MusicSource source) => source == MusicSource.QQ ? MusicSource.Netease : MusicSource.QQ;
    private string Account(MusicSource source) => source switch
    {
        MusicSource.QQ => _qq.AccountId,
        MusicSource.Netease when _api.CurrentUser.UserId > 0 => _api.CurrentUser.UserId.ToString(),
        _ => ""
    };

    private PlaylistOwner? OwnerOf(PlaylistItem p) =>
        p.IsMine && p.Id != 0 && Account(p.Source) is { Length: > 0 } user ? new(p.Source, user, p.Id) : null;

    private bool Viewing(PlaylistOwner owner) => owner == _openOwner && _activeSource == owner.Platform &&
        _activeViewKey == $"pl_{owner.Playlist}" && owner.User == Account(owner.Platform);

    private readonly HashSet<(MusicSource, string)> _secondaryLikes = [];
    private async Task EnsureSecondaryLikesAsync(MusicSource source)
    {
        if (source == _activeSource || source == MusicSource.Local) return;
        try
        {
            if (source == MusicSource.Netease && !_api.CurrentUser.IsLoggedIn)
                await _api.RefreshUserProfileAsync();
            string account = Account(source);
            if (account.Length == 0 || !_secondaryLikes.Add((source, account))) return;
            if (source == MusicSource.QQ)
            {
                var liked = await _qq.GetPlaylistSongsAsync("liked", 0);
                if (Account(source) != account || source == _activeSource) return;
                _qqLikedExternalIds.Clear();
                foreach (var item in liked) _qqLikedExternalIds.Add(item.ExternalId);
            }
            else
            {
                var ids = await _api.GetLikedSongIdsAsync(_api.CurrentUser.UserId);
                if (Account(source) != account || source == _activeSource) return;
                _likedSongIds = ids;
            }
            SyncLikedFlags(_allTracksInView);
            if (_player.CurrentTrack is { } current && current.Source == source)
            {
                SyncLikedFlags([current]);
                UpdateBigLikeVisual(current);
            }
        }
        catch (Exception) { _secondaryLikes.Remove((source, Account(source))); }
    }

    private void ForgetAccount(MusicSource source)
    {
        CancelDestinationLoad();
        _destinationCache = null;
        _boundTargets.Clear();
        _secondaryLikes.RemoveWhere(x => x.Item1 == source);
        if (source == MusicSource.QQ) _qqLikedExternalIds.Clear();
        else _likedSongIds.Clear();
        _lastResults.Clear();
        if (_openOwner is { } owner && owner.Platform == source)
        {
            ++_playlistOpenGen;
            ResetImports();
            if (_activeViewKey == $"pl_{owner.Playlist}")
            {
                ReplaceCurrentTracks([]);
                ViewSubtitleText.Text = "已退出登录";
            }
        }
    }

    private void ResetImports()
    {
        _nativeOrder = [];
        _openOwner = null;
        _openPlaylist = null;
        _imports = [];
        _onlyImports = false;
        ImportsFilter.Visibility = Visibility.Collapsed;
    }

    private void RenderImportFilter()
    {
        if (_imports.Length == 0) _onlyImports = false;
        ImportsFilter.Visibility = _imports.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ImportsFilter.Content = _onlyImports ? "显示全部" : $"仅看跨平台 · {_imports.Length}";
        ImportsFilter.SetResourceReference(Control.BackgroundProperty, _onlyImports ? "ThemeAccentBrush" : "ThemeSurfaceBrush");
        if (_onlyImports) ImportsFilter.Foreground = System.Windows.Media.Brushes.White;
        else ImportsFilter.SetResourceReference(Control.ForegroundProperty, "ThemeTextPrimary");
    }

    private void ImportsFilter_Click(object sender, RoutedEventArgs e)
    {
        if (_batchBusy || _editingPlaylist || _imports.Length == 0) return;
        if (BatchActive) CloseBatch();
        _onlyImports = !_onlyImports;
        RenderImportFilter();
        ApplyPlaylistFilter(PlaylistFilterBox.Text);
        ResetTracksScrollToTop();
    }

    private List<TrackItem> ComposePlaylist(PlaylistItem p, List<TrackItem> native)
    {
        if (_openOwner is not { } owner || OwnerOf(p) != owner || !Viewing(owner)) return native;
        p.ImportedCount = _imports.Length;
        RenderImportFilter();
        ViewCategoryBadgeText.Text = _nativeOrder.Length == 0 ? $"歌单 · {PlatformName(p.Source)}" :
            $"{PlatformName(p.Source)} · 排序仅本机";
        return ImportedTrack.Merge(CrossPlaylistStore.ApplyNativeOrder(native, _nativeOrder), _imports);
    }

    private async Task LoadImportCountsAsync(PlaylistItem[] lists)
    {
        foreach (var list in lists)
        {
            if (OwnerOf(list) is not { } owner) continue;
            RememberList(list, owner);
            try
            {
                var rows = await _crossStore.LoadAsync(owner);
                if (owner == OwnerOf(list)) list.ImportedCount = rows.Length;
            }
            catch (Exception) { /* Report read errors when opening the affected list. */ }
        }
    }

    private void ShowImports(PlaylistItem p, PlaylistOwner owner, ImportedTrack[] rows)
    {
        if (OwnerOf(p) != owner) return;
        RememberList(p, owner);
        p.ImportedCount = rows.Length;
        foreach (var current in _userPlaylists.Where(t => OwnerOf(t) == owner))
            current.ImportedCount = rows.Length;
        if (!Viewing(owner)) return;
        _imports = rows;
        if (_imports.Any(row => row.Song.Source != MusicSource.Local)) _ = EnsureSecondaryLikesAsync(Other(p.Source));
        var native = _allTracksInView.Where(t => t.Source == p.Source).ToList();
        var combined = ComposePlaylist(p, native);
        SyncLikedFlags(combined);
        SyncPlayingFlags(combined);
        var viewer = FindDescendant<ScrollViewer>(TracksListBox);
        double offset = viewer?.VerticalOffset ?? 0;
        _allTracksInView = combined;
        ApplyPlaylistFilter(PlaylistFilterBox.Text);
        viewer?.ScrollToVerticalOffset(offset);
        ViewSubtitleText.Text = $"共 {combined.Count} 首歌曲";
        AppendTotalDurationToSubtitle(combined);
    }

    private async Task<int> ChangeImportsAsync(PlaylistItem list, List<TrackItem> songs, bool remove)
    {
        if (OwnerOf(list) is not { } owner ||
            (remove ? !Viewing(owner) || songs.Any(t => !t.IsImported) :
                !_boundTargets.TryGetValue(list, out var expected) || expected != owner))
            throw new InvalidOperationException("账号或歌单已变化，请重新选择");
        var before = await _crossStore.LoadAsync(owner);
        if (OwnerOf(list) != owner) throw new InvalidOperationException("账号已变化，请重试");
        var rows = await _crossStore.ChangeAsync(owner, songs, remove, list.Name);
        ShowImports(list, owner, rows);
        return Math.Abs(rows.Length - before.Length);
    }

    private void SetupDestinations(bool batch, List<TrackItem> songs, bool cross)
    {
        CancelDestinationLoad();
        _boundTargets.Clear();
        var from = batch ? _batchFrom : _editSource;
        var switcher = batch ? BatchCross : SongCross;
        var host = batch ? BatchLists : AddToPlaylistList;
        var message = batch ? BatchHint : AddToPlaylistEmptyText;
        bool filesOnly = songs.All(t => t.IsLocal);
        var original = filesOnly ? _activeSource : songs[0].Source;
        bool mixed = !filesOnly && songs.Any(t => t.Source != original);
        bool foreign = !mixed && original != _activeSource;
        bool allow = !mixed && (batch || !_movingSong);
        _crossDestinations = allow && (foreign || cross);
        switcher.Visibility = allow && !foreign ? Visibility.Visible : Visibility.Collapsed;
        var target = _crossDestinations ? Other(original) : original;
        switcher.Content = filesOnly ? $"切换到{PlatformName(Other(target))} ›" :
            _crossDestinations ? $"‹ 返回{PlatformName(original)}" : $"添加到{PlatformName(Other(original))} · 仅本机 ›";
        string heading = filesOnly ? $"{PlatformName(target)} · 只保存本机文件引用" :
            _crossDestinations ? $"{PlatformName(target)} · 仅本机" :
            mixed ? "本平台同步，跨平台仅存本机" : !batch && _movingSong ? "移动到歌单" : "添加到我的歌单";
        if (batch) BatchHeading.Text = heading;
        else PlaylistActionHeading.Text = heading;
        // Keep the popup HWND at one size during a platform swap, including slow or empty responses.
        if (!batch && (!AddToPlaylistPopup.IsOpen || double.IsNaN(SongDestinationSlot.Height)))
            SongDestinationSlot.Height = !allow ? double.NaN :
                Math.Clamp((_createdPlaylists.Count - (from == null ? 0 : 1)) * 40, 120, 240);
        (batch ? BatchDestinations : PlaylistDestinations).ScrollToTop();
        host.Visibility = Visibility.Visible;
        host.IsEnabled = true;
        if (!_crossDestinations)
        {
            host.ItemsSource = (filesOnly ? _userPlaylists.AsEnumerable() : _createdPlaylists).Where(p =>
                p.Source == _activeSource && (filesOnly ? OwnerOf(p) != null : PlaylistSongEditor.CanEdit(p)) &&
                p.Id != from?.Id).DistinctBy(p => p.Id).ToList();
            foreach (var item in host.Items.OfType<PlaylistItem>())
                if (OwnerOf(item) is { } owner) _boundTargets[item] = owner;
            message.Text = "暂无其他可用的自建歌单";
            message.Visibility = host.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        _destinationLoad = new CancellationTokenSource();
        if (!(batch ? BatchDest.IsOpen : AddToPlaylistPopup.IsOpen)) host.Visibility = Visibility.Hidden;
        host.IsEnabled = false;
        message.Visibility = Visibility.Collapsed;
        _ = LoadOtherDestinationsAsync(Other(original), host, message, from, _destinationRevision, _destinationLoad.Token);
    }

    private async Task LoadOtherDestinationsAsync(MusicSource target, ItemsControl host, TextBlock message,
        PlaylistItem? from, int revision, CancellationToken ct)
    {
        void Status(string text)
        {
            host.Visibility = Visibility.Hidden;
            message.Text = text;
            message.Visibility = Visibility.Visible;
        }

        // Keep the old rows inert until a slow request actually needs a loading state.
        async Task LoadingHint()
        {
            try { await Task.Delay(160, ct); }
            catch (OperationCanceledException) { return; }
            if (revision == _destinationRevision && !host.IsEnabled && message.Visibility != Visibility.Visible)
                Status("正在读取歌单…");
        }
        _ = LoadingHint();
        try
        {
            if (target == MusicSource.Netease && !_api.CurrentUser.IsLoggedIn)
                await _api.RefreshUserProfileAsync(ct);
            if (revision != _destinationRevision) return;
            var account = Account(target);
            if (account.Length == 0 || (target == MusicSource.QQ && _qq.NeedsLogin))
            {
                Status($"请先在设置中登录{PlatformName(target)}");
                return;
            }
            var lists = target == _activeSource ? _userPlaylists.ToList() :
                _destinationCache is { } saved && saved.Platform == target && saved.Account == account ? saved.Lists :
                target == MusicSource.QQ ? await _qq.GetUserPlaylistsAsync(ct) :
                await _api.GetUserPlaylistsAsync(_api.CurrentUser.UserId, ct);
            if (revision != _destinationRevision) return;
            if (Account(target) != account) { Status("账号已切换，请重新打开"); return; }
            if (lists.Count > 0) _destinationCache = (target, account, lists);
            var targets = lists.Where(p => p.Source == target && p.IsMine &&
                    (from?.Source != target || p.Id != from.Id) && OwnerOf(p) != null)
                .DistinctBy(p => p.Id).ToList();
            if (targets.Count == 0) { Status($"未读取到{PlatformName(target)}的自建歌单，请检查登录状态"); return; }
            foreach (var p in targets)
                if (OwnerOf(p) is { } owner) { RememberList(p, owner); _boundTargets[p] = owner; }
            host.ItemsSource = targets;
            host.IsEnabled = true;
            host.Visibility = Visibility.Visible;
            message.Visibility = Visibility.Collapsed;
        }
        catch (Exception)
        {
            if (revision == _destinationRevision) Status("读取歌单失败，请检查登录或网络后重试");
        }
    }

    private void CrossDestination_Click(object sender, RoutedEventArgs e)
    {
        bool batch = sender == BatchCross;
        List<TrackItem> songs = batch ? SelectedBatch() : _editSong == null ? [] : [_editSong];
        if (songs.Count == 0) return;
        SetupDestinations(batch, songs, !_crossDestinations);
    }
}
