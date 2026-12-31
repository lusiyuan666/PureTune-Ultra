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
        OrderPromptScroll.ScrollToTop();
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
        OrderSyncHint.Text = !enabled ? "请先打开你的歌单或「我喜欢的音乐」，再到这里恢复官方顺序。" :
            !OrderSyncButton.IsEnabled ? "请先完成歌单操作或退出多选。" :
            $"从{PlatformName(_openPlaylist!.Source)}读取「{_openPlaylist.Name}」的顺序，只更新本机排序，保留跨平台歌曲。";
    }

    private async void OrderSync_Click(object sender, RoutedEventArgs e)
    {
        if (_editingPlaylist || BatchActive || _openPlaylist is not { } list || _openOwner is not { } owner ||
            !Viewing(owner) || OwnerOf(list) != owner || !(PlaylistSongEditor.CanEdit(list) || IsLikes(list))) return;
        _editingPlaylist = true;
        OrderSyncButton.IsEnabled = false;
        try
        {
            if (_nativeOrder.Length > 0 && !await ConfirmOrderAsync("恢复官方歌单顺序",
                $"用{PlatformName(list.Source)}的顺序替换「{list.Name}」的本机排序？跨平台歌曲会保留。此操作不会写入云端。", "确认恢复"))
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
            OrderSyncHint.Text = $"已按官方顺序排列「{list.Name}」的 {fresh.Count} 首平台曲目，保留 {_imports.Length} 首跨平台歌曲。";
        }
        catch (Exception)
        {
            OrderSyncHint.Text = "恢复失败，未能核对完整歌单。请检查登录状态和网络后重试。";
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
    private readonly Dictionary<PlaylistOwner, string> _backupNames = [];

    private void RememberList(PlaylistItem playlist, PlaylistOwner owner)
    {
        _backupNames[owner] = playlist.Name;
    }

    private void ForgetBackupLists(MusicSource platform)
    {
        foreach (var key in _backupNames.Keys.Where(k => k.Platform == platform).ToArray())
            _backupNames.Remove(key);
    }

    private void ExportCross_Click(object sender, RoutedEventArgs e) => _ = BackupPlaylistsAsync(false);
    private void ImportCross_Click(object sender, RoutedEventArgs e) => _ = BackupPlaylistsAsync(true);

    private void RevealBackupResult()
    {
        // The wrapped message can grow beyond the viewport. Wait for its new layout,
        // and never pull a user back to a section they have already scrolled away from.
        Dispatcher.InvokeAsync(() =>
        {
            if (!_isSettingsOpen || !BackupStatus.IsVisible || _isReallyExiting) return;
            double top = ExportCrossButton.TranslatePoint(new Point(), SettingsScroll).Y;
            double bottom = ImportCrossButton.TranslatePoint(new Point(0, ImportCrossButton.ActualHeight), SettingsScroll).Y;
            if (bottom > 0 && top < SettingsScroll.ActualHeight)
                BackupStatus.BringIntoView();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private async Task BackupPlaylistsAsync(bool importing)
    {
        if (!ExportCrossButton.IsEnabled || _isReallyExiting) return;
        BackupStatus.Visibility = Visibility.Visible;
        if (_editingPlaylist || BatchActive)
        {
            BackupStatus.Text = "请先完成歌单操作或退出多选。";
            RevealBackupResult();
            return;
        }
        _editingPlaylist = true;
        ExportCrossButton.IsEnabled = ImportCrossButton.IsEnabled = OrderSyncButton.IsEnabled = false;
        try
        {
            var accounts = new Dictionary<MusicSource, string>
            {
                [MusicSource.QQ] = _qq.NeedsLogin ? "" : Account(MusicSource.QQ),
                [MusicSource.Netease] = Account(MusicSource.Netease)
            };
            if (accounts.Values.All(string.IsNullOrEmpty))
            {
                BackupStatus.Text = "请先登录歌单所属的音乐账号。";
                return;
            }
            long qq = _qq.LoginGeneration, ne = _api.SessionRevision;
            var token = _updateLifetime.Token;
            bool Current() => !token.IsCancellationRequested && qq == _qq.LoginGeneration && ne == _api.SessionRevision &&
                accounts[MusicSource.QQ] == (_qq.NeedsLogin ? "" : Account(MusicSource.QQ)) &&
                accounts[MusicSource.Netease] == Account(MusicSource.Netease);
            var scope = new PlaylistBackupScope(accounts, _backupNames);
            if (importing && scope.Known.Count == 0)
            {
                BackupStatus.Text = "请先打开对应平台加载自己的歌单，再导入备份。";
                return;
            }

            Microsoft.Win32.FileDialog dialog = importing
                ? new Microsoft.Win32.OpenFileDialog { Title = "选择歌单备份并预览", CheckFileExists = true }
                : new Microsoft.Win32.SaveFileDialog
                {
                    Title = "导出本机歌单备份", FileName = $"PureTune-歌单备份-{DateTime.Now:yyyyMMdd-HHmmss}.json",
                    OverwritePrompt = true, AddExtension = true
                };
            dialog.DefaultExt = ".json";
            dialog.Filter = "歌单备份 (*.json)|*.json";
            BackupStatus.Text = "";
            if (dialog.ShowDialog(this) != true) return;
            if (!importing)
            {
                BackupStatus.Text = "正在导出…";
                var saved = await _crossStore.ExportAsync(dialog.FileName, scope, Current,
                    overwriteConfirmed: File.Exists(dialog.FileName));
                BackupStatus.Text = saved.Lists == 0 ? "当前账号暂无可备份的曲目或本机排序，未生成文件。" :
                    $"已导出 {saved.Lists} 个歌单，含 {saved.Songs} 首歌曲信息、{saved.Ordered} 份本机排序。";
                return;
            }
            await RestoreBackupAsync(dialog.FileName, scope, Current);
        }
        catch (OperationCanceledException) { BackupStatus.Text = "账号状态已变化，请重新操作。"; }
        catch (InvalidDataException) { BackupStatus.Text = "备份或本机记录无效，请检查格式、版本和文件大小。"; }
        catch (System.Text.Json.JsonException) { BackupStatus.Text = "JSON 格式不正确或含有不支持的字段，已停止。"; }
        catch (InvalidOperationException ex) { BackupStatus.Text = ex.Message; }
        catch (CrossPlaylistStore.RecoveryException) { BackupStatus.Text = "回滚未完成，请保留 CrossPlatform 中的 .restore- 目录，暂勿重复导入。"; }
        catch (Exception) { BackupStatus.Text = "操作失败，请检查文件、写入权限和磁盘空间。"; }
        finally
        {
            _editingPlaylist = false;
            ExportCrossButton.IsEnabled = ImportCrossButton.IsEnabled = true;
            if (BackupStatus.Text.Length == 0) BackupStatus.Visibility = Visibility.Collapsed;
            else RevealBackupResult();
            RefreshOrderHint();
        }
    }

    private static string BackupSummary(CrossPlaylistStore.ImportPreview review) =>
        $"新增 {review.Songs} 首，恢复 {review.Orders} 份排序。重复 {review.Duplicates} 首，保留 {review.Conflicts} 份冲突排序。" +
        (review.SkippedFiles == 0 ? "" : $"跳过 {review.SkippedFiles} 首无路径的本地文件。") +
        (review.Unmatched == 0 ? "" : $"未匹配 {review.Unmatched} 个歌单，请切换到对应账号加载歌单后重试。");

    private async Task RestoreBackupAsync(string file, PlaylistBackupScope scope, Func<bool> current)
    {
        BackupStatus.Text = "正在核对账号、歌单和本机排序…";
        var result = await _crossStore.ImportAsync(file, scope, current, async review =>
        {
            if (!current() || !_isSettingsOpen) return false;
            var details = review.Lists.Where(l => l.Changed || l.KeepOrder).Select(l =>
                $"{PlatformName(l.Owner.Platform)} · {l.Name}（{l.Owner.Playlist}）\n新增 {l.Added} 首" +
                (l.RestoreOrder ? "，恢复排序" : l.KeepOrder ? "，保留现有排序" : ""));
            bool yes = await ConfirmOrderAsync("恢复本机歌单备份？",
                "只补充缺失内容，已有曲目和排序优先。不会更改云端歌单。\n\n" + BackupSummary(review) +
                "\n\n" + string.Join("\n", details), "确认恢复");
            if (!yes) return false;
            if (!_isSettingsOpen || !current() || review.Lists.Any(l => !_backupNames.ContainsKey(l.Owner)))
                throw new OperationCanceledException();
            BackupStatus.Text = "正在保存本机记录…";
            return true;
        });
        if (!current())
        {
            BackupStatus.Text = result.Applied ? "已写入原账号，当前账号已切换。" : "账号状态已变化，未写入。";
            return;
        }
        var preview = result.Preview;
        BackupStatus.Text = result.Applied ? "已恢复。" + BackupSummary(preview) :
            preview.Changes == 0 ? "无须写入。" + BackupSummary(preview) : "已取消，未修改歌单。";
        if (!result.Applied)
        {
            if (preview.Changes == 0 && preview.Conflicts > 0)
                BackupStatus.Text += " 已保留排序的歌单包括 " + string.Join("、", preview.Lists.Where(l => l.KeepOrder).Take(3).Select(l => l.Name)) + "。";
            return;
        }
        try
        {
            foreach (var item in preview.Lists.Where(l => l.Changed))
            {
                var owner = item.Owner;
                var state = await _crossStore.LoadSnapshotAsync(owner);
                if (!current()) return;
                foreach (var p in _userPlaylists.Where(p => OwnerOf(p) == owner))
                    p.ImportedCount = state.Rows.Length;
                if (Viewing(owner) && _openPlaylist is { } visible)
                {
                    _nativeOrder = state.NativeOrder;
                    ShowImports(visible, owner, state.Rows, refreshLikes: false);
                }
            }
        }
        catch (Exception) { BackupStatus.Text = "本机记录已保存，请重新打开歌单查看。"; }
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
        string account = "";
        bool pending = false;
        try
        {
            if (source == MusicSource.Netease && !_api.CurrentUser.IsLoggedIn)
                await _api.RefreshUserProfileAsync();
            account = Account(source);
            if (source == _activeSource || account.Length == 0 || !_secondaryLikes.Add((source, account))) return;
            pending = true;
            if (source == MusicSource.QQ)
            {
                long revision = _qqLikeRevision;
                var liked = await _qq.GetPlaylistSongsAsync("liked", 0);
                if (Account(source) != account || source == _activeSource || revision != _qqLikeRevision) return;
                _qqLikedExternalIds.Clear();
                foreach (var item in liked) _qqLikedExternalIds.Add(item.ExternalId);
            }
            else
            {
                long revision = _neteaseLikeRevision;
                var ids = await _api.GetLikedSongIdsAsync(_api.CurrentUser.UserId);
                if (ids == null || Account(source) != account || source == _activeSource || revision != _neteaseLikeRevision) return;
                _likedSongIds = ids;
            }
            pending = false;
            SyncLoadedLikes();
        }
        catch (Exception) { /* A secondary read may fail without blocking the playlist. */ }
        finally
        {
            if (pending) _secondaryLikes.Remove((source, account));
        }
    }

    private void ForgetAccount(MusicSource source)
    {
        CancelListening(source);
        if (_creationSource == source)
        {
            _creationAccount = "";
            CreatePlaylistEditor.Visibility = Visibility.Collapsed;
            NewPlaylistName.Clear();
        }
        if (source == MusicSource.Netease && _currentViewingAlbum != null)
        {
            _viewedAlbumCollected = false;
            UpdateCollectAlbumButtonVisual();
        }
        _playlistMemoryCache.Clear();
        // History contains closures over the old account's playlist objects.
        _navHistory.Clear();
        _currentNavAction = null;
        _pendingTrackPosition = null;
        UpdateBackButtonState();
        if (source == _activeSource)
        {
            ResetDailyPreview();
            ++_dailyPageVersion;
            if (_activeViewKey is "daily_recommend" or "qq_daily_recommend")
            {
                EndBatchForNavigation();
                EndTrackListSkeleton(animateReveal: false);
                ReplaceCurrentTracks([]);
                ViewSubtitleText.Text = "已退出登录";
            }
        }
        if (_activeViewKey == RecentPage && _historySource == source)
        {
            _historyRequest?.Cancel();
            _historyRequest = null;
            EndBatchForNavigation();
            ReplaceCurrentTracks([]);
            ViewSubtitleText.Text = "已退出登录";
        }
        ForgetBackupLists(source);
        CancelDestinationLoad();
        _destinationCache = null;
        _boundTargets.Clear();
        _secondaryLikes.RemoveWhere(x => x.Item1 == source);
        if (source == MusicSource.QQ) { ++_qqLikeRevision; _qqLikedExternalIds.Clear(); }
        else { ++_neteaseLikeRevision; _likedSongIds.Clear(); }
        SyncLoadedLikes();
        _lastResults.Clear();
        if (_openOwner is { } owner && owner.Platform == source)
        {
            ++_playlistOpenGen;
            ResetImports();
            if (_activeViewKey == $"pl_{owner.Playlist}")
            {
                EndBatchForNavigation();
                EndTrackListSkeleton(animateReveal: false);
                HideHeroCover();
                ViewTitleText.Text = "歌单";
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
        QuickRestore.Visibility = Visibility.Collapsed;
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
        ResetTracksScroll();
    }

    private string TargetName(PlaylistItem list)
    {
        string user = Account(list.Source);
        return $"{PlatformName(list.Source)}（账号尾号 {(user.Length > 4 ? user[^4..] : "****")}）「{list.Name}」";
    }

    private int _summaryGeneration;
    private void ShowPlaylistSummary(List<TrackItem> songs)
    {
        int epoch = ++_summaryGeneration;
        var imports = songs.Where(t => t.IsImported).ToArray();
        if (imports.Length == 0) { ViewSubtitleText.Text = $"共 {songs.Count} 首歌曲"; return; }
        string label = $"平台 {songs.Count-imports.Length} 首 · 本机附加 {imports.Length} 首";
        ViewSubtitleText.Text = label;
        var paths = imports.Where(t => t.IsLocal).Select(t => t.LocalFilePath).ToArray();
        if (paths.Length > 0) _ = CountMissing();

        async Task CountMissing()
        {
            int count = await Task.Run(() => paths.Count(p => !File.Exists(p)));
            if (epoch == _summaryGeneration && count > 0 && ReferenceEquals(_allTracksInView, songs)
                && ViewSubtitleText.Text.StartsWith(label, StringComparison.Ordinal))
                ViewSubtitleText.Text += $" · {count} 个文件不可用";
        }
    }

    private List<TrackItem> ComposePlaylist(PlaylistItem p, List<TrackItem> native)
    {
        if (_openOwner is not { } owner || OwnerOf(p) != owner || !Viewing(owner)) return native;
        QuickRestore.Visibility = PlaylistSongEditor.CanEdit(p) || IsLikes(p) ? Visibility.Visible : Visibility.Collapsed;
        p.ImportedCount = _imports.Length;
        RenderImportFilter();
        ViewCategoryBadgeText.Text = _nativeOrder.Length == 0 ? $"歌单 · {PlatformName(p.Source)}" :
            $"{PlatformName(p.Source)} · 排序仅本机";
        return ImportedTrack.Merge(CrossPlaylistStore.ApplyNativeOrder(native, _nativeOrder), _imports);
    }

    private async Task LoadImportCountsAsync(PlaylistItem[] lists)
    {
        ForgetBackupLists(_activeSource);
        var owned = new List<(PlaylistItem, PlaylistOwner)>();
        foreach (var list in lists)
        {
            if (OwnerOf(list) is not { } owner) continue;
            RememberList(list, owner);
            owned.Add((list, owner));
        }
        foreach (var (list, owner) in owned)
        {
            try
            {
                var rows = await _crossStore.LoadAsync(owner);
                if (owner == OwnerOf(list)) list.ImportedCount = rows.Length;
            }
            catch (Exception) { /* Report read errors when opening the affected list. */ }
        }
    }

    private void ShowImports(PlaylistItem p, PlaylistOwner owner, ImportedTrack[] rows, bool refreshLikes = true)
    {
        if (OwnerOf(p) != owner) return;
        RememberList(p, owner);
        p.ImportedCount = rows.Length;
        foreach (var current in _userPlaylists.Where(t => OwnerOf(t) == owner))
            current.ImportedCount = rows.Length;
        if (!Viewing(owner)) return;
        _imports = rows;
        if (refreshLikes && _imports.Any(row => row.Song.Source != MusicSource.Local)) _ = EnsureSecondaryLikesAsync(Other(p.Source));
        var native = _allTracksInView.Where(t => t.Source == p.Source).ToList();
        var combined = ComposePlaylist(p, native);
        SyncLikedFlags(combined);
        SyncPlayingFlags(combined);
        var viewer = FindDescendant<ScrollViewer>(TracksListBox);
        double offset = viewer?.VerticalOffset ?? 0;
        _allTracksInView = combined;
        ApplyPlaylistFilter(PlaylistFilterBox.Text);
        viewer?.ScrollToVerticalOffset(offset);
        ShowPlaylistSummary(combined);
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
        var device = batch ? BatchDevice : SongDevice;
        device.Visibility = batch || !_movingSong ? Visibility.Visible : Visibility.Collapsed;
        device.Tag = false;
        device.Content = "本机歌单 · 不上云 ›";
        _deviceTargets.Clear();
        var switcher = batch ? BatchCross : SongCross;
        var host = batch ? BatchLists : AddToPlaylistList;
        var message = batch ? BatchHint : AddToPlaylistEmptyText;
        if (songs.All(t => t.CloudSongId > 0))
        {
            switcher.Visibility = host.Visibility = Visibility.Collapsed;
            message.Text = "云盘原件仅能加入独立本机歌单，保留上传版本";
            message.Visibility = Visibility.Visible;
            return;
        }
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
        if (host.Template?.FindName("DestinationScroll", host) is ScrollViewer scroll)
        {
            CancelWheelScroll(scroll);
            scroll.ScrollToTop();
        }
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
