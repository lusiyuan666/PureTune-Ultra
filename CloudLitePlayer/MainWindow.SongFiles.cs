using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly SongFileStore _songFiles = new(AppPaths.DataDirectory);
    private CancellationTokenSource? _songTransfer;
    private bool _savingSongCache, _hasSongCache = true;
    private bool _catalogVisible;
    private int _catalogRequest;
    private OfflineOwners _catalogOwners;
    private MusicSource? _catalogSnapshotSource;
    private int _songCacheGeneration;
    private readonly SemaphoreSlim _cacheMaintenance = new(1, 1);

    private void UpdateSongStorageOptions()
    {
        int limit = SongFileStore.Limit(_settings.SongCacheLimitMb);
        SongCacheCustom.Text = limit == 0 ? "" : (limit / 1024m).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        SongLimitLabel.Text = limit switch
        {
            0 => "已关闭",
            < 1024 => $"{limit} MB",
            _ => $"{limit / 1024d:0.##} GB"
        };
        foreach (Button option in SongCacheOptions.Children)
        {
            bool selected = int.TryParse(option.Tag as string, out int mb) && mb == limit;
            if (selected) option.SetResourceReference(BackgroundProperty, "ThemeAccentBrush");
            else option.Background = Brushes.Transparent;
            option.SetResourceReference(ForegroundProperty, selected ? "ThemeAccentInk" : "ThemeTextSecondary");
            option.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            System.Windows.Automation.AutomationProperties.SetItemStatus(option, selected ? "已选中" : "");
        }
        try { DownloadFolderLabel.Text = _songFiles.DownloadFolder(_settings.MusicDownloadDirectory); }
        catch { DownloadFolderLabel.Text = "目录不可用，请选择本机文件夹"; }
    }

    private async Task UpdateSongCacheAsync(bool clear = false)
    {
        await _cacheMaintenance.WaitAsync();
        try
        {
            if (_isReallyExiting) return;
            int limit = SongFileStore.Limit(_settings.SongCacheLimitMb);
            var usage = await Task.Run(() => clear ? _songFiles.ClearCache() : _songFiles.MeasureCache());
            if (_isReallyExiting) return;
            _hasSongCache = usage.Count > 0;
            SongCacheLabel.Text = usage.Count > 0
                ? $"普通缓存 {usage.Count} 首 · {usage.Bytes / 1048576d:0.0} MB"
                : "暂无普通缓存";
            if (_catalogVisible) await RefreshOfflineListAsync();
            if (limit == 0) SongCacheLabel.Text += " · 已停止新增";
            else if (usage.Bytes >= limit * 1048576L) SongCacheLabel.Text += " · 已达上限，暂停新增";
            if (clear) ShowToast(usage.Count > 0 ? "已保留正在使用的缓存，下次切歌后可清理" : "已清理普通缓存，快照和下载文件已保留");
        }
        catch (Exception) { SongCacheLabel.Text = "缓存目录暂时不可用"; }
        finally { _cacheMaintenance.Release(); }
    }

    private void SongCacheLimit_Click(object sender, RoutedEventArgs e)
    {
        int limit;
        if (ReferenceEquals(sender, ApplyCacheLimit))
        {
            if (!decimal.TryParse(SongCacheCustom.Text.Trim(), System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture, out var gb) ||
                gb < 0.25m || gb > SongFileStore.MaximumMb / 1024m)
            {
                ShowToast("请输入 0.25 到 100 之间的容量，单位 GB");
                return;
            }
            limit = (int)Math.Round(gb * 1024);
        }
        else if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out limit) ||
            limit != SongFileStore.Limit(limit)) return;
        if (limit == _settings.SongCacheLimitMb) { UpdateSongStorageOptions(); return; }
        InvalidateSongCache();
        _settings.SongCacheLimitMb = limit;
        AppSettingsService.SaveAsync(_settings);
        UpdateSongStorageOptions();
        UpdateFreeListenSettings();
        _ = UpdateSongCacheAsync();
    }

    private void ClearSongCache_Click(object sender, RoutedEventArgs e)
    {
        InvalidateSongCache();
        _ = UpdateSongCacheAsync(clear: true);
    }

    private async void SongFolder_Click(object sender, RoutedEventArgs e)
    {
        string folder = "";
        if (sender is not Button { Tag: "reset" })
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择音乐下载位置，已有文件保留在原处" };
            if (dialog.ShowDialog(this) != true) return;
            folder = dialog.FolderName;
        }
        try
        {
            await Task.Run(() =>
            {
                var path = _songFiles.DownloadFolder(folder);
                Directory.CreateDirectory(path);
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
                using var probe = new FileStream(Path.Combine(path, Guid.NewGuid().ToString("N") + ".tmp"),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose);
            });
            if (_isReallyExiting) return;
            _settings.MusicDownloadDirectory = folder;
            AppSettingsService.SaveAsync(_settings);
            UpdateSongStorageOptions();
        }
        catch (Exception) { ShowToast("无法写入该目录，请选择其他本机文件夹"); }
    }

    private void OpenSongFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = _songFiles.DownloadFolder(_settings.MusicDownloadDirectory);
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception) { ShowToast("无法打开下载目录，请检查磁盘和目录权限"); }
    }

    private void CancelSongTransfer_Click(object sender, RoutedEventArgs e)
    {
        CancelSongTransfer.IsEnabled = false;
        _songTransfer?.Cancel();
    }

    private async void SaveSong_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (SongMenuTrack.DataContext is not TrackItem track || !PublicSongFile.Supported(track)) return;
        AddToPlaylistPopup.IsOpen = false;
        await SaveSongAsync(track, ReferenceEquals(sender, CacheSongAction));
    }

    private async Task SaveSongAsync(TrackItem track, bool cache)
    {
        if (_isReallyExiting) return;
        if (cache && CanCaptureFreeSnapshot(track))
        {
            string snapshotOwner = SnapshotOwners().For(track.Source);
            if (await _freeSnapshots.FindAsync(track, snapshotOwner, default) != null)
            {
                ShowToast("已在权益期快照中，可以离线播放");
                return;
            }
            if (!FreeListenEnabled(track.Source))
            {
                ShowToast("请先开启对应平台的免费听歌并等待原曲核验");
                return;
            }
            StartExplicitFreeSnapshots([track]);
            return;
        }
        if (_songTransfer != null) { ShowToast("有一首歌正在保存，请稍后再试"); return; }
        int limit = SongFileStore.Limit(_settings.SongCacheLimitMb);
        if (cache && limit == 0) { ShowToast("请先在设置的「下载与缓存」中选择缓存上限"); return; }
        _autoCacheTransfer?.Cancel();
        var owner = SongOwners().For(track.Source);
        using var request = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        _songTransfer = request;
        _savingSongCache = cache;
        var action = cache ? "缓存" : "下载";
        string directory = _settings.MusicDownloadDirectory;
        int cacheGeneration = _songCacheGeneration;
        bool qq = track.Source == MusicSource.QQ;
        long session = qq ? _qq.LoginGeneration : _api.SessionRevision;
        bool Current() => session == (qq ? _qq.LoginGeneration : _api.SessionRevision) &&
            (!cache || cacheGeneration == Volatile.Read(ref _songCacheGeneration));
        string name = track.Name;
        void Finish(string text)
        {
            if (_isReallyExiting || SongOwners().For(track.Source) != owner) return;
            LastSongSave.Visibility = Visibility.Visible;
            LastSongSave.Text = $"《{name}》 · {text}";
            ShowToast(text);
        }
        string? downloadedPath = null;
        bool cancelled = false;
        if (!cache) UpdateDownload(track, 0);
        CancelSongTransfer.IsEnabled = true;
        SongTransferStrip.Visibility = Visibility.Visible;
        SongTransferFill.Width = 0;
        SongTransferLabel.Text = $"正在核对{action}权限 · {name}";
        var progress = new Progress<int>(percent =>
        {
            if (_songTransfer != request || request.IsCancellationRequested) return;
            if (!cache) UpdateDownload(track, percent);
            SongTransferFill.Width = percent * 1.9;
            SongTransferLabel.Text = percent == 99 ? $"正在核对音频 · {name}" : $"{action} {percent}% · {name}";
        });
        try
        {
            if (cache && await Task.Run(() => _songFiles.FindAsync(track, token, owner), token) != null && Current())
            {
                Finish("已在离线缓存中");
                return;
            }
            var asset = qq ? await _qq.GetPublicSongFileAsync(track, token)
                : await _api.GetPublicSongFileAsync(track, token);
            token.ThrowIfCancellationRequested();
            if (!Current()) throw new OperationCanceledException();
            if (asset == null)
            {
                Finish($"{(qq ? "QQ 音乐" : "网易云音乐")}未提供可保存的免费标准音频，请在官方客户端查看下载权限");
                return;
            }
            if (cache && !await Task.Run(() => _songFiles.RoomForCache(asset.Bytes), token))
            {
                Finish("磁盘空间不足，缓存盘需保留 1 GB 可用空间");
                return;
            }
            Task<HttpResponseMessage> Fetch(Uri address, CancellationToken ct) => qq
                ? BackgroundAudioBuffer.OpenQqAsync(address, ct) : _api.OpenAudioResponseAsync(address, ct);
            // Serialize cache writes with explicit clears and account changes. Downloads use a separate folder.
            if (cache) await _cacheMaintenance.WaitAsync(token);
            SongSaveResult saved;
            try
            {
                saved = await Task.Run(() => _songFiles.SaveAsync(track, asset, cache, directory, limit,
                    Fetch, Current, progress, token, owner), token);
            }
            finally { if (cache) _cacheMaintenance.Release(); }
            if (_isReallyExiting) return;
            if (cache)
            {
                _hasSongCache = true;
                await UpdateSongCacheAsync();
                if (cacheGeneration == _songCacheGeneration)
                    Finish(saved.Existed ? "已在播放缓存中" : "已缓存 · 可以离线播放");
                return;
            }
            downloadedPath = saved.Path;
            if (_importingLocalMusic) { Finish("已下载，曲库正在扫描，可稍后从下载目录添加"); return; }
            CancelSongTransfer.IsEnabled = false;
            SongTransferLabel.Text = "正在添加到本地音乐…";
            try
            {
                var result = await _localMusicLibrary.ImportAsync([saved.Path], false, _updateLifetime.Token);
                if (_isReallyExiting) return;
                _localMusicTracks = result.Tracks.ToList();
                await RefreshLocalMusicViewAsync();
                Finish(result.SkippedCount > 0 ? "已下载，可在下载目录查看" :
                    saved.Existed ? "文件已存在，已在本地音乐中" : "下载完成，已添加到本地音乐");
            }
            catch (Exception) { Finish("已下载，曲库暂未更新，请从下载目录添加"); }
        }
        catch (OperationCanceledException)
        {
            cancelled = request.IsCancellationRequested || !Current();
            Finish(request.IsCancellationRequested ? $"已取消{action}" :
                !Current() ? "账号或缓存设置变化，已取消保存" : $"{action}超时，请稍后重试");
        }
        catch (SongCacheFullException) { Finish("缓存空间不足，已保留原有歌曲。请调高上限或手动清理"); }
        catch (InvalidDataException) { Finish("音频校验失败，未保存不完整文件"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Finish($"{action}失败，请检查磁盘空间、文件夹权限或网络连接"); }
        catch (Exception) { Finish($"{action}失败，请检查网络或稍后重试"); }
        finally
        {
            _songTransfer = null;
            if (!cache) UpdateDownload(track, downloadedPath != null ? 100 : cancelled ? -1 : -2, downloadedPath);
            _savingSongCache = false;
            SongTransferStrip.Visibility = Visibility.Collapsed;
        }
    }

    // Only public, independently downloadable files can enter this store. Never treat
    // a playback URL, a decoder buffer or an ad receipt as an offline licence.
    private OfflineOwners SongOwners() => new(_api.OfflineOwner,
        OfflineOwners.Scope(MusicSource.QQ, _qq.AccountId));

    private async Task<PlaybackResolution?> ReadOfflineSongAsync(TrackItem song, PlaybackCacheKey key,
        CancellationToken ct)
    {
        if ((!_hasSongCache && !song.OfflineOnly) || !PublicSongFile.Supported(song) || song.Fee != 0)
            return null;
        int generation = _songCacheGeneration;
        var owner = SongOwners().For(song.Source);
        try
        {
            var path = await Task.Run(() => _songFiles.FindAsync(song, ct, owner), ct);
            ct.ThrowIfCancellationRequested();
            if (path == null || generation != _songCacheGeneration || !IsPlaybackCurrent(key) ||
                owner != SongOwners().For(song.Source)) return null;
            key = key with { OfflineGeneration = generation };
            return new(key, path, AudioQuality.Standard, QualityNote: "离线缓存 · 标准音质");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // Keep a higher quality preference online. A deliberately opened offline list never
    // requests streams, and an unavailable network may fall back to the local public copy.
    private async Task<PlaybackResolution> ResolveWithOfflineAsync(TrackItem song, PlaybackCacheKey key,
        CancellationToken ct)
    {
        if (await ReadFreeSnapshotSongAsync(song, key, ct) is { } snapshot) return snapshot;
        bool preferLocal = song.OfflineOnly || key.Quality == AudioQuality.Standard ||
            (_hasSongCache && !System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable());
        if (preferLocal && await ReadOfflineSongAsync(song, key, ct) is { } offline) return offline;
        if (song.OfflineOnly) return new(key, null, Error: "这首歌的离线缓存不可用，请重新缓存");
        return await ResolvePlayUrlAsync(song, key, ct, allowOffline: !preferLocal);
    }

    private async Task ResolveOfflineArtworkAsync(TrackItem track, int generation, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(track.CoverUrl)) return;
        var owner = SnapshotOwners().For(track.Source);
        var publicOwner = SongOwners().For(track.Source);
        // An older saved queue may still have an empty cover after the catalog was repaired.
        if (!_freeSnapshots.Ready.IsCompleted)
        {
            await _freeSnapshots.Ready;
            if (ct.IsCancellationRequested || generation != _artworkGeneration || _isReallyExiting ||
                owner != SnapshotOwners().For(track.Source) || publicOwner != SongOwners().For(track.Source)) return;
        }
        var known = _freeSnapshots.KnownArtwork(track, owner);
        if (known.Length > 0) { track.CoverUrl = known; return; }
        if (!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable()) return;
        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookup.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            // Recover legacy artwork only for the current song, never fetch a stream.
            string cover = track.Source switch
            {
                MusicSource.Netease => await _api.GetOfflineArtworkAsync(track.Id, lookup.Token),
                MusicSource.QQ => await _qq.GetOfflineArtworkAsync(track.ExternalId, lookup.Token),
                _ => ""
            };
            if (cover.Length == 0 || lookup.IsCancellationRequested || generation != _artworkGeneration ||
                _isReallyExiting || owner != SnapshotOwners().For(track.Source) ||
                publicOwner != SongOwners().For(track.Source)) return;
            track.CoverUrl = cover;
            var scope = OfflineOwners.Only(track.Source, owner);
            _ = Task.Run(() => _freeSnapshots.RememberArtwork([track], scope));
        }
        catch (Exception) { /* Missing artwork must never interrupt local audio. */ }
    }

    private async Task RefreshOfflineListAsync()
    {
        int request = ++_catalogRequest;
        var owners = SongOwners();
        var snapshotOwners = SnapshotOwners();
        var source = _catalogSnapshotSource;
        var scopes = new OfflineOwners(LocalCacheService.LibraryScope(MusicSource.Netease, Account(MusicSource.Netease)) ?? "",
            LocalCacheService.LibraryScope(MusicSource.QQ, Account(MusicSource.QQ)) ?? "");
        try
        {
            await _freeSnapshots.Ready;
            if (_isReallyExiting || request != _catalogRequest || !_catalogVisible) return;
            var list = await Task.Run(() =>
            {
                var token = _updateLifetime.Token;
                var merged = _freeSnapshots.ListOffline(source is { } selected
                    ? OfflineOwners.Only(selected, snapshotOwners.For(selected)) : snapshotOwners, token);
                if (source == null)
                {
                    var seen = merged.Select(t => (t.Source, t.Id, t.CloudSongId, t.CloudOwnerId)).ToHashSet();
                    foreach (var item in _songFiles.ListOffline(owners, token))
                        if (seen.Add((item.Source, item.Id, item.CloudSongId, item.CloudOwnerId))) merged.Add(item);
                }
                if (merged.Any(t => string.IsNullOrEmpty(t.CoverUrl)))
                {
                    LocalCacheService.RestoreOfflineArtwork(merged, scopes, token);
                    _freeSnapshots.RememberArtwork(merged, snapshotOwners);
                }
                return merged;
            }, _updateLifetime.Token);
            if (_isReallyExiting || request != _catalogRequest || SongOwners() != owners ||
                SnapshotOwners() != snapshotOwners || !_catalogVisible) return;
            SnapshotListTitle.Visibility = source != null || list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            SnapshotListTitle.Text = source is { } platform
                ? $"{SnapshotBrand(platform)} · 权益期快照（{list.Count} 首）"
                : $"全部离线歌曲（{list.Count} 首）";
            OfflineList.ItemsSource = list;
            OfflineList.Visibility = list.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            OfflineEmpty.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            PlayOfflineAll.Visibility = list.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            _catalogOwners = owners;
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!_isReallyExiting) ShowToast("无法读取缓存目录，请检查文件夹权限"); }
    }

    private void HideOfflineList()
    {
        ++_catalogRequest;
        _catalogVisible = false;
        _catalogSnapshotSource = null;
        SnapshotListTitle.Visibility = Visibility.Collapsed;
        OfflineList.ItemsSource = null;
        OfflineList.Visibility = OfflineEmpty.Visibility = PlayOfflineAll.Visibility = Visibility.Collapsed;
        ShowOfflineList.Content = "查看缓存";
    }

    private async void SnapshotView_Click(object sender, RoutedEventArgs e)
    {
        var source = SnapshotSource(sender);
        if (!HasListenProfile(source) || _clearingFreeSnapshots.Contains(source)) return;
        if (!GoToPreference("Storage")) return;
        HideOfflineList();
        _catalogVisible = true;
        _catalogSnapshotSource = source;
        ShowOfflineList.Content = "查看全部缓存";
        await RefreshOfflineListAsync();
        if (_catalogVisible && _catalogSnapshotSource == source && !_isReallyExiting)
        {
            OfflineActions.BringIntoView();
            if (OfflineList.IsVisible) OfflineList.BringIntoView();
        }
    }

    private async void ShowOfflineList_Click(object sender, RoutedEventArgs e)
    {
        if (_catalogVisible && _catalogSnapshotSource == null) { HideOfflineList(); return; }
        if (_catalogSnapshotSource != null) HideOfflineList();
        _catalogVisible = true;
        ShowOfflineList.Content = "收起列表";
        await RefreshOfflineListAsync();
    }

    private async void PlayOffline_Click(object sender, RoutedEventArgs e)
    {
        if (OfflineList.ItemsSource is not List<TrackItem> { Count: > 0 } tracks ||
            !_catalogVisible || _catalogOwners != SongOwners())
        {
            HideOfflineList();
            ShowToast("缓存或账号已变化，请重新打开列表");
            return;
        }
        var selected = (sender as Button)?.DataContext as TrackItem;
        if (selected == null || !tracks.Contains(selected)) selected = tracks[0];
        CloseSettingsPanel();
        _isRoamingMode = false;
        _queueSourceName = "离线缓存";
        _player.SetQueueAndSelect(tracks, selected);
        await PlayTrackAsync(selected);
    }
}
