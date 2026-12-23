using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly CacheTransfers _cacheTransfers = new();
    private CancellationTokenSource? _autoCacheTransfer;
    private TrackItem? _autoCacheTrack;
    private OfflineOwners? _lastCacheOwners;
    private readonly Dictionary<string, DateTime> _autoCacheSkipped = new();

    private bool AutoCacheEnabled(MusicSource source) =>
        _settings.SongCacheLimitMb != 0 && FreeListenEnabled(source) &&
        (source == MusicSource.QQ ? _settings.QqAutoOfflineCache : _settings.NeteaseAutoOfflineCache);

    private void InvalidateSongCache()
    {
        _autoCacheTransfer?.Cancel();
        if (_savingSongCache) _songTransfer?.Cancel();
        Interlocked.Increment(ref _songCacheGeneration);
        _player.InvalidateStalePreload();
        if (_catalogVisible) HideOfflineList();
    }

    private void SyncCacheAccounts()
    {
        var owners = SongOwners();
        if (_lastCacheOwners is { } before && before != owners)
        {
            InvalidateSongCache();
            _songTransfer?.Cancel();
            LastSongSave.Text = "";
            LastSongSave.Visibility = Visibility.Collapsed;
            _autoCacheSkipped.Clear();
            _publicReports.Clear();
            RenderCacheStrip();
        }
        _lastCacheOwners = owners;
        SyncFreeSnapshotAccounts();
        if (_autoCacheTrack is { } track && !AutoCacheEnabled(track.Source)) _autoCacheTransfer?.Cancel();
    }

    private void AutoCache_Click(object sender, RoutedEventArgs e)
    {
        var source = ReferenceEquals(sender, QqAutoCache) ? MusicSource.QQ : MusicSource.Netease;
        if (sender is not CheckBox toggle || !IsFreeAccount(source)) return;
        if (source == MusicSource.QQ) _settings.QqAutoOfflineCache = toggle.IsChecked == true;
        else _settings.NeteaseAutoOfflineCache = toggle.IsChecked == true;
        AppSettingsService.SaveAsync(_settings);
        _autoCacheTransfer?.Cancel();
        if (AutoCacheEnabled(source) && _player.IsPlaying && _player.CurrentTrack is { } song)
            StartAutoCache(song);
    }

    private void StartAutoCache(TrackItem track)
    {
        _autoCacheTransfer?.Cancel();
        if (_isReallyExiting || track.OfflineOnly || _songTransfer != null || !AutoCacheEnabled(track.Source)) return;
        _ = AutoCacheAsync(track);
    }

    private async Task AutoCacheAsync(TrackItem track)
    {
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        _autoCacheTransfer = work;
        _autoCacheTrack = track;
        try
        {
            // Let the player, artwork and lyrics start first. Do not download on a rapid skip.
            await Task.Delay(2200, work.Token);
            if (_songTransfer != null || !_player.IsPlaying || !AudioPlayerService.SameSong(_player.CurrentTrack, track) ||
                !AutoCacheEnabled(track.Source) || !System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable()) return;
            List<TrackItem> upcoming = [track];
            for (int i = 1; i <= Math.Min(24, _player.Queue.Count); i++)
            {
                var next = _player.PeekNextTrack(i);
                if (next == null || AudioPlayerService.SameSong(track, next)) break;
                if (next.Fee == 0 && PublicSongFile.Supported(next) && AutoCacheEnabled(next.Source))
                    upcoming.Add(next);
                if (upcoming.Count >= 7) break;
            }
            var batch = new SongCacheBatch(upcoming);
            await FillSongCacheAsync(batch, automatic: true, work.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* An optional transfer must not interrupt playback. */ }
        finally
        {
            if (_autoCacheTransfer == work)
            {
                _autoCacheTransfer = null;
                _autoCacheTrack = null;
            }
        }
    }

    private async void CacheAll_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        bool page = ReferenceEquals(sender, CacheViewButton);
        var songs = page ? QueueSourceFor([]) : _player.Queue;
        await CacheSongsAsync(songs);
    }

    private async Task CacheSongsAsync(IReadOnlyList<TrackItem> songs)
    {
        if (_isReallyExiting) return;
        if (_songTransfer != null) { ShowToast("请先完成或取消当前保存任务"); return; }
        if (songs.Count == 0) { ShowToast("当前列表为空"); return; }

        // Both platforms use the same encrypted, non-expiring entitlement snapshot path.
        var snapshotSongs = songs.Where(song => CanCaptureFreeSnapshot(song) && FreeListenEnabled(song.Source)).ToList();
        // Each song goes through just one cache path for this action.
        var snapshots = _freeSnapshots.IsAvailable ? snapshotSongs.ToHashSet() : [];
        var publicSongs = songs.Where(song => !snapshots.Contains(song) && !song.IsLocal &&
            song.Fee == 0 && PublicSongFile.Supported(song)).ToList();
        if (snapshotSongs.Count > 0)
        {
            _autoCacheTransfer?.Cancel();
            StartExplicitFreeSnapshots(snapshotSongs);
            if (publicSongs.Count == 0) return;
        }
        if (publicSongs.Count == 0)
        {
            ShowToast(songs.Any(CanCaptureFreeSnapshot)
                ? "请先开启对应平台的免费听歌并等待原曲核验，再缓存权益期快照"
                : "当前列表没有可缓存到离线的歌曲");
            return;
        }
        await CachePublicSongsAsync(publicSongs);
    }

    private async Task CachePublicSongsAsync(IReadOnlyList<TrackItem> songs)
    {
        if (_isReallyExiting) return;
        if (_songTransfer != null) { ShowToast("请先完成或取消当前保存任务"); return; }
        if (_settings.SongCacheLimitMb == 0) { ShowToast("请先在设置的「下载与缓存」中选择缓存上限"); return; }
        if (songs.Count == 0) { ShowToast("当前列表为空"); return; }
        _autoCacheTransfer?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        _songTransfer = request;
        _savingSongCache = true;
        var batch = new SongCacheBatch(songs);
        _publicBatch = batch;
        _publicRun = new CacheRun();
        _publicReports.Clear();
        if (!_freeSnapshotRuns.Values.Any(r => r.Visible)) _cacheReports.Clear();
        foreach (var group in batch.Songs.GroupBy(x => x.Source)) _publicRun.Totals[group.Key] = group.Count();
        ShowCacheStrip();
        StartCacheMonitor();
        var owners = SongOwners();
        CancelSongTransfer.IsEnabled = true;
        SongTransferStrip.Visibility = Visibility.Collapsed;
        SongTransferFill.Width = 0;
        SongTransferLabel.Text = $"正在检查 {batch.Total} 首歌曲…";
        bool failed = false;
        try { await FillSongCacheAsync(batch, automatic: false, request.Token); }
        catch (OperationCanceledException) { }
        catch (Exception) { failed = true; }
        finally
        {
            _songTransfer = null;
            _savingSongCache = false;
            if (!_isReallyExiting && owners == SongOwners() && _publicRun != null)
                foreach (var group in batch.Songs.GroupBy(song => song.Source))
                    _publicReports[group.Key] = CacheReport.Public(group.Key, group.Count(), _publicRun, request.IsCancellationRequested);
            _publicBatch = null;
            _publicRun = null;
            RenderCacheStrip();
            SongTransferStrip.Visibility = Visibility.Collapsed;
            if (!_isReallyExiting && owners == SongOwners())
            {
                LastSongSave.Visibility = Visibility.Visible;
                LastSongSave.Text = failed ? "缓存中断，请检查磁盘空间和目录权限" : batch.Summary(request.IsCancellationRequested);
                ShowToast(LastSongSave.Text);
            }
        }
    }

    private async Task FillSongCacheAsync(SongCacheBatch batch, bool automatic, CancellationToken token)
    {
        int limit = SongFileStore.Limit(_settings.SongCacheLimitMb);
        if (limit == 0) return;
        int generation = _songCacheGeneration;
        var owners = SongOwners();
        long qqSession = _qq.LoginGeneration, neteaseSession = _api.SessionRevision;
        await _cacheMaintenance.WaitAsync(token);
        long remaining;
        try
        {
            var usage = await Task.Run(() => _songFiles.Prune(limit), token);
            remaining = limit * 1048576L - usage.Bytes;
        }
        finally { _cacheMaintenance.Release(); }

        var budget = new CacheBudget(remaining);
        var progress = automatic ? null : _publicRun;
        async Task<bool> Exists(TrackItem track, CancellationToken ct) =>
            await Task.Run(() => _songFiles.FindAsync(track, ct, owners.For(track.Source)), ct) != null;

        async Task<SongCacheResult> Save(TrackItem track, CancellationToken ct)
        {
            var owner = owners.For(track.Source);
            bool qq = track.Source == MusicSource.QQ;
            bool Current() => generation == Volatile.Read(ref _songCacheGeneration) &&
                (qq ? qqSession == _qq.LoginGeneration : neteaseSession == _api.SessionRevision) &&
                !ct.IsCancellationRequested;
            bool Allowed() => Current() && owner == SongOwners().For(track.Source) &&
                (!automatic || AutoCacheEnabled(track.Source) && _player.IsPlaying && _songTransfer == null);
            if (!Allowed()) return SongCacheResult.Unavailable;
            string key = SongFileStore.CacheKey(track, owner);
            if (automatic && _autoCacheSkipped.TryGetValue(key, out var expiry) && DateTime.UtcNow < expiry)
                return SongCacheResult.Unavailable;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(75));
            var item = deadline.Token;
            if (remaining <= 1024) return SongCacheResult.Full;
            if (!Allowed()) return SongCacheResult.Unavailable;
            var asset = await _cacheTransfers.ResolveAsync(track.Source, () => qq ? _qq.GetPublicSongFileAsync(track, item)
                : _api.GetPublicSongFileAsync(track, item), item);
            if (asset == null || !Allowed())
            {
                if (automatic && Current())
                {
                    if (_autoCacheSkipped.Count >= 128) _autoCacheSkipped.Clear();
                    _autoCacheSkipped[key] = DateTime.UtcNow.AddMinutes(10);
                }
                return SongCacheResult.Unavailable;
            }
            // Never fill a long queue by evicting songs saved earlier in this same operation.
            if (!await budget.ReserveAsync(asset.Bytes, item)) return SongCacheResult.Full;
            bool added = false;
            long pending = _cacheTransfers.ReserveDisk(asset.Bytes);
            try
            {
                if (!await Task.Run(() => _songFiles.RoomForCache(pending), item)) return SongCacheResult.Full;
                if (!Allowed()) return SongCacheResult.Unavailable;
                Task<HttpResponseMessage> Fetch(Uri address, CancellationToken stop) =>
                    _cacheTransfers.FetchAsync(track.Source, () => qq
                    ? BackgroundAudioBuffer.OpenQqAsync(address, stop) : _api.OpenAudioResponseAsync(address, stop), stop);
                var saved = await Task.Run(() => _songFiles.SaveAsync(track, asset, true, null, limit,
                    Fetch, Current, null, item, owner, pruneAfterSave: false, commitGate: _cacheMaintenance, transfers: _cacheTransfers), item);
                if (saved.Existed) return SongCacheResult.Existing;
                added = true;
                _hasSongCache = true;
                _cacheTransfers.Saved(progress, asset.Bytes);
                return SongCacheResult.Added;
            }
            finally
            {
                _cacheTransfers.ReleaseDisk(asset.Bytes);
                budget.Finish(asset.Bytes, added);
            }
        }

        try { await batch.ProcessAsync(Save, null, token, _cacheTransfers, automatic, progress, Exists); }
        finally
        {
            if (!_isReallyExiting && generation == _songCacheGeneration && (!automatic || batch.Added > 0))
                await UpdateSongCacheAsync();
        }
    }
}
