using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Windows;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly FreeSnapshotStore _freeSnapshots = new(AppPaths.DataDirectory, AppPaths.AudioTempDirectory);
    private readonly Dictionary<MusicSource, FreeSnapshotRun> _freeSnapshotRuns = [];
    private readonly HashSet<string> _freeSnapshotAutoDone = [];
    private readonly object _freeSnapshotAutoLock = new();
    private OfflineOwners _lastFreeSnapshotOwners = new("", "");
    private bool _freeSnapshotOwnersInitialized;
    private int _freeSnapshotGeneration;

    private sealed class FreeSnapshotRun(MusicSource source, bool automatic, string owner,
        IReadOnlyList<TrackItem>? explicitTargets)
    {
        internal readonly MusicSource Source = source;
        internal readonly bool Automatic = automatic;
        internal readonly string Owner = owner;
        internal readonly IReadOnlyList<TrackItem>? ExplicitTargets = explicitTargets;
        internal readonly CancellationTokenSource Stop = new();
        internal int Total, Completed, Added, Existing, Unavailable, Failed, Full;
        internal readonly Dictionary<string, int> UnavailableReasons = new(StringComparer.Ordinal);
        internal TrackItem? Current;
        internal bool CompletedNormally;
    }

    private const string SnapshotBrand = "网易云音乐";

    private static bool IsOfflinePlayback(PlaybackCacheKey key) =>
        key.OfflineGeneration != null || key.SnapshotGeneration >= 0;

    private static bool CanCaptureFreeSnapshot(TrackItem song) =>
        !song.IsLocal && !song.OfflineOnly && song.CloudSongId == 0 &&
        song.DurationMs is >= 45000 and <= 86400000 && ListenProbe.CanCheck(song);

    private static string SnapshotAutoKey(MusicSource source, string owner) => $"{(int)source}|{owner}";

    private OfflineOwners SnapshotOwners()
    {
        string netease = _api.CurrentUser.UserId > 0
            ? FreeSnapshotStore.ScopeOwner(MusicSource.Netease,
                _api.CurrentUser.UserId.ToString(CultureInfo.InvariantCulture))
            : "guest";
        return new(netease, "");
    }

    private void SyncFreeSnapshotAccounts()
    {
        if (_isReallyExiting) return;
        var owners = SnapshotOwners();
        if (_freeSnapshotOwnersInitialized && owners != _lastFreeSnapshotOwners)
        {
            CancelAllFreeSnapshots();
            Interlocked.Increment(ref _freeSnapshotGeneration);
            lock (_freeSnapshotAutoLock) _freeSnapshotAutoDone.Clear();
            HideOfflineList();
        }
        _lastFreeSnapshotOwners = owners;
        _freeSnapshotOwnersInitialized = true;
        if (_freeSnapshotRuns.ContainsKey(MusicSource.Netease) && !FreeListenEnabled(MusicSource.Netease))
            CancelFreeSnapshot(MusicSource.Netease);
        UpdateFreeSnapshotUi();
    }

    private void UpdateFreeSnapshotUi()
    {
        if (_isReallyExiting || FreeSnapshotStatus == null) return;
        if (!_freeSnapshots.IsAvailable)
        {
            FreeSnapshotAutoBox.IsEnabled = FreeSnapshotStart.IsEnabled = FreeSnapshotClear.IsEnabled = false;
            FreeSnapshotAutoBox.IsChecked = false;
            FreeSnapshotStatus.Text = FreeSnapshotStore.UnavailableMessage;
            return;
        }
        bool any = FreeListenEnabled(MusicSource.Netease);
        FreeSnapshotAutoBox.IsEnabled = any;
        FreeSnapshotAutoBox.IsChecked = any && _settings.FreeSnapshotAuto;
        var usage = _freeSnapshots.Usage;
        FreeSnapshotStart.IsEnabled = any && _freeSnapshotRuns.Count == 0;
        FreeSnapshotClear.IsEnabled = usage.Count > 0 || _freeSnapshotRuns.Count > 0;
        var active = _freeSnapshotRuns.Values.FirstOrDefault();
        if (active != null)
        {
            var parts = new List<string>
            {
                $"{SnapshotBrand} {(active.Total == 0 ? "正在收集曲目…" : $"{active.Completed}/{active.Total}")}",
                $"新增 {active.Added}", $"已有 {active.Existing}"
            };
            if (active.Unavailable > 0)
                parts.Add($"未获完整原曲 {active.Unavailable}{FreeSnapshotUnavailableDetail(active)}");
            if (active.Full > 0) parts.Add($"空间不足 {active.Full}");
            if (active.Failed > 0) parts.Add($"失败 {active.Failed}");
            FreeSnapshotStatus.Text = "正在缓存 · " + string.Join(" · ", parts);
        }
        else if (usage.Count > 0)
        {
            FreeSnapshotStatus.Text = $"已有权益期快照 {usage.Count} 首 · {usage.Bytes / 1048576d:0.0} MB · 平台收回权益后仍可离线播放";
        }
        else
        {
            FreeSnapshotStatus.Text = "暂无权益期快照。平台确认完整原曲后会按设置开始抓取。";
        }
    }

    private void FreeSnapshotAuto_Click(object sender, RoutedEventArgs e)
    {
        _settings.FreeSnapshotAuto = FreeSnapshotAutoBox.IsChecked == true;
        AppSettingsService.SaveAsync(_settings);
        if (!_settings.FreeSnapshotAuto)
        {
            foreach (var run in _freeSnapshotRuns.Values.Where(run => run.Automatic).ToArray())
                CancelFreeSnapshot(run.Source);
        }
        else
        {
            foreach (var run in _freeListenRuns.Values.ToArray())
                if (run.Confirmed && run.Probe.Track.OfflineOnly == false)
                    EnsureAutoFreeSnapshot(run.Probe.Source, run.Probe.Track);
        }
        UpdateFreeSnapshotUi();
    }

    private void FreeSnapshotStart_Click(object sender, RoutedEventArgs e)
    {
        const MusicSource source = MusicSource.Netease;
        var trigger = _player.CurrentTrack?.Source == source ? _player.CurrentTrack : null;
        if (!StartFreeSnapshot(source, trigger, automatic: false))
            ShowToast(_freeSnapshotRuns.Count > 0 ? "权益期快照正在缓存，请稍候" :
                "请先登录网易云非会员账号并开启免费听歌");
    }

    private async void FreeSnapshotClear_Click(object sender, RoutedEventArgs e)
    {
        CancelAllFreeSnapshots();
        lock (_freeSnapshotAutoLock) _freeSnapshotAutoDone.Clear();
        await Task.Run(() => _freeSnapshots.Clear());
        Interlocked.Increment(ref _freeSnapshotGeneration);
        HideOfflineList();
        UpdateFreeSnapshotUi();
        ShowToast("已清空权益期快照");
    }

    private void EnsureAutoFreeSnapshot(MusicSource source, TrackItem? trigger)
    {
        if (!_settings.FreeSnapshotAuto || !FreeListenEnabled(source) || _isReallyExiting) return;
        StartFreeSnapshot(source, trigger, automatic: true);
    }

    private bool StartFreeSnapshot(MusicSource source, TrackItem? trigger, bool automatic)
        => StartFreeSnapshot(source, trigger, automatic, explicitTargets: null);

    private bool StartFreeSnapshot(MusicSource source, TrackItem? trigger, bool automatic,
        IReadOnlyList<TrackItem>? explicitTargets)
    {
        if (_isReallyExiting || !_freeSnapshots.IsAvailable || !FreeListenEnabled(source)) return false;
        if (_freeSnapshotRuns.ContainsKey(source))
        {
            if (!automatic) ShowToast($"{SnapshotBrand}权益期快照正在缓存");
            return false;
        }
        string owner = SnapshotOwners().For(source);
        if (owner == "guest") return false;
        string autoKey = SnapshotAutoKey(source, owner);
        lock (_freeSnapshotAutoLock)
        {
            if (automatic && _freeSnapshotAutoDone.Contains(autoKey)) return false;
            if (!automatic) _freeSnapshotAutoDone.Remove(autoKey);
        }
        var targets = explicitTargets?.Where(song => song.Source == source && CanCaptureFreeSnapshot(song))
            .ToList();
        if (explicitTargets != null && (targets == null || targets.Count == 0)) return false;
        var run = new FreeSnapshotRun(source, automatic, owner, targets);
        _freeSnapshotRuns[source] = run;
        _ = RunFreeSnapshotAsync(run, trigger);
        UpdateFreeSnapshotUi();
        return true;
    }

    private bool StartExplicitFreeSnapshots(IReadOnlyList<TrackItem> songs)
    {
        if (!_freeSnapshots.IsAvailable)
        {
            if (songs.Any(CanCaptureFreeSnapshot)) ShowToast(FreeSnapshotStore.UnavailableMessage);
            return false;
        }
        bool started = false, alreadyRunning = false;
        foreach (var group in songs.Where(CanCaptureFreeSnapshot).GroupBy(song => song.Source))
        {
            if (_freeSnapshotRuns.ContainsKey(group.Key))
            {
                alreadyRunning = true;
                continue;
            }
            if (!FreeListenEnabled(group.Key)) continue;
            var targets = group.ToList();
            started |= StartFreeSnapshot(group.Key, targets[0], automatic: false, explicitTargets: targets);
        }
        if (alreadyRunning) ShowToast("权益期快照正在缓存，请稍候查看进度");
        else if (started) ShowToast("开始保存到权益期快照…");
        return started;
    }

    private void CancelFreeSnapshot(MusicSource source)
    {
        string owner = _freeSnapshotRuns.TryGetValue(source, out var run) ? run.Owner : SnapshotOwners().For(source);
        lock (_freeSnapshotAutoLock) _freeSnapshotAutoDone.Remove(SnapshotAutoKey(source, owner));
        if (run != null) run.Stop.Cancel();
    }

    private void CancelAllFreeSnapshots()
    {
        foreach (var run in _freeSnapshotRuns.Values.ToArray()) run.Stop.Cancel();
        lock (_freeSnapshotAutoLock) _freeSnapshotAutoDone.Clear();
    }

    private void OnFreeSnapshotAccessConfirmed(MusicSource source, TrackItem track)
    {
        if (track.Fee == 1) EnsureAutoFreeSnapshot(source, track);
    }

    private void OnFreeSnapshotAccessLost(MusicSource source)
    {
        lock (_freeSnapshotAutoLock)
            _freeSnapshotAutoDone.Remove(SnapshotAutoKey(source, SnapshotOwners().For(source)));
        if (!_freeSnapshotRuns.TryGetValue(source, out var run)) return;
        CancelFreeSnapshot(source);
        if (!_isReallyExiting && run.Added + run.Existing > 0)
            ShowToast($"{SnapshotBrand}免费时段可能已结束，已暂停快照缓存，保留 {run.Added + run.Existing} 首");
    }

    private List<TrackItem> CollectFreeSnapshotSeed(MusicSource source, TrackItem? trigger)
    {
        var result = new List<TrackItem>();
        if (trigger != null) result.Add(trigger);
        if (_player.CurrentTrack is { } current) result.Add(current);
        result.AddRange(_player.Queue);
        result.AddRange(_allTracksInView);
        return result;
    }

    private async IAsyncEnumerable<IReadOnlyList<TrackItem>> EnumerateFreeSnapshotPlaylistsAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        long account = _api.CurrentUser.UserId;
        if (account <= 0) yield break;
        List<PlaylistItem> neteaseLists;
        try { neteaseLists = await _api.GetUserPlaylistsAsync(account, ct); }
        catch (OperationCanceledException) { throw; }
        catch { yield break; }
        foreach (var list in neteaseLists)
        {
            ct.ThrowIfCancellationRequested();
            if (list.Id <= 0) continue;
            List<TrackItem> songs;
            try { songs = await _api.GetPlaylistTracksAsync(list.Id, ct); }
            catch (OperationCanceledException) { throw; }
            catch { continue; }
            if (songs.Count > 0) yield return songs;
        }
    }

    private async Task RunFreeSnapshotAsync(FreeSnapshotRun run, TrackItem? trigger)
    {
        var ct = run.Stop.Token;
        var source = run.Source;
        string owner = run.Owner;
        try
        {
            int limit = FreeSnapshotStore.Limit(_settings.FreeSnapshotLimitMb);
            await Task.Run(() => _freeSnapshots.PruneAsync(limit, ct), ct);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var seed = run.ExplicitTargets ?? CollectFreeSnapshotSeed(source, trigger);
            await ProcessFreeSnapshotBatchAsync(run, seed, seen, limit, ct);
            if (run.ExplicitTargets == null && !ct.IsCancellationRequested && !_isReallyExiting && FreeListenEnabled(source))
            {
                await foreach (var list in EnumerateFreeSnapshotPlaylistsAsync(ct))
                {
                    if (ct.IsCancellationRequested || _isReallyExiting || !FreeListenEnabled(source)) break;
                    await ProcessFreeSnapshotBatchAsync(run, list, seen, limit, ct);
                }
            }
            run.CompletedNormally = !ct.IsCancellationRequested && !_isReallyExiting;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("FreeSnapshot", $"Batch stopped: {ex.Message}");
        }
        finally
        {
            if (_freeSnapshotRuns.TryGetValue(source, out var current) && ReferenceEquals(current, run))
                _freeSnapshotRuns.Remove(source);
            run.Stop.Dispose();
            if (run.Automatic && run.CompletedNormally)
                lock (_freeSnapshotAutoLock) _freeSnapshotAutoDone.Add(SnapshotAutoKey(source, owner));
            if (!_isReallyExiting)
            {
                UpdateFreeSnapshotUi();
                if (_catalogVisible) _ = RefreshOfflineListAsync();
                if (run.ExplicitTargets != null)
                {
                    LastSongSave.Visibility = Visibility.Visible;
                    LastSongSave.Text = FreeSnapshotSummary(run);
                }
                if (!run.Automatic || run.Added > 0) ShowToast(FreeSnapshotSummary(run));
            }
        }
    }

    private async Task ProcessFreeSnapshotBatchAsync(FreeSnapshotRun run, IReadOnlyList<TrackItem> batch,
        HashSet<string> seen, int limit, CancellationToken ct)
    {
        var targets = new List<TrackItem>();
        foreach (var song in batch)
        {
            if (song.Source != run.Source || song.IsLocal || song.OfflineOnly || song.CloudSongId != 0 ||
                song.DurationMs is < 45000 or > 86400000 || !ListenProbe.CanCheck(song)) continue;
            string identity = FormattableString.Invariant(
                $"{(int)song.Source}|{song.Id}|{song.ExternalId}|{song.MediaMid}|{song.DurationMs}");
            if (seen.Add(identity)) targets.Add(song);
        }
        if (targets.Count == 0) return;
        run.Total += targets.Count;
        UpdateFreeSnapshotUi();

        foreach (var song in targets)
        {
            ct.ThrowIfCancellationRequested();
            if (_isReallyExiting || !FreeListenEnabled(run.Source) ||
                run.Owner != SnapshotOwners().For(run.Source))
            {
                run.Stop.Cancel();
                break;
            }
            run.Current = song;
            UpdateFreeSnapshotUi();
            long session = _api.SessionRevision;
            string account = _api.CurrentUser.UserId.ToString(CultureInfo.InvariantCulture);
            bool Current() => !ct.IsCancellationRequested && !_isReallyExiting && FreeListenEnabled(run.Source) &&
                run.Owner == SnapshotOwners().For(run.Source) &&
                session == _api.SessionRevision &&
                account == _api.CurrentUser.UserId.ToString(CultureInfo.InvariantCulture);
            try
            {
                if (await _freeSnapshots.FindAsync(song, run.Owner, ct) != null)
                {
                    run.Existing++;
                }
                else
                {
                    string? unavailableReason = null;
                    var asset = await _api.GetFreeSnapshotAssetAsync(song, ct, reason => unavailableReason = reason);
                    if (asset == null)
                    {
                        run.Unavailable++;
                        string label = unavailableReason ?? "平台未返回完整原曲";
                        run.UnavailableReasons[label] = run.UnavailableReasons.GetValueOrDefault(label) + 1;
                        DiagnosticLogger.Info("FreeSnapshot",
                            $"Unavailable | source={run.Source} fee={song.Fee} durationMs={song.DurationMs} reason={label}");
                    }
                    else
                    {
                    Task<HttpResponseMessage> Fetch(Uri uri, CancellationToken token) =>
                        _api.OpenAudioResponseAsync(uri, token);
                        var saved = await _freeSnapshots.SaveAsync(song, run.Owner, asset, Fetch, Current, null,
                            ct, limit);
                        switch (saved.Status)
                        {
                            case FreeSnapshotSaveStatus.Added: run.Added++; break;
                            case FreeSnapshotSaveStatus.Existing: run.Existing++; break;
                            default: run.Full++; break;
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { run.Stop.Cancel(); break; }
            catch (InvalidDataException) { run.Failed++; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or
                                           System.Text.Json.JsonException or TaskCanceledException)
            {
                if (ct.IsCancellationRequested) throw;
                DiagnosticLogger.Warn("FreeSnapshot", $"Capture failed for {song.Source}:{song.Id}: {ex.Message}");
                run.Failed++;
            }
            run.Completed++;
            UpdateFreeSnapshotUi();
            if (!ct.IsCancellationRequested) await Task.Delay(120, ct);
        }
    }

    private static string FreeSnapshotSummary(FreeSnapshotRun run)
    {
        var parts = new List<string> { $"新增 {run.Added}", $"已有 {run.Existing}" };
        if (run.Unavailable > 0)
            parts.Add($"未获完整原曲 {run.Unavailable}{FreeSnapshotUnavailableDetail(run)}");
        if (run.Full > 0) parts.Add($"空间不足 {run.Full}");
        if (run.Failed > 0) parts.Add($"失败 {run.Failed}");
        if (run.Completed < run.Total) parts.Add($"未完成 {run.Total - run.Completed}");
        return $"{(run.Automatic ? "自动" : "")}{SnapshotBrand}权益期快照：{string.Join(" · ", parts)}";
    }

    private static string FreeSnapshotUnavailableDetail(FreeSnapshotRun run)
    {
        if (run.UnavailableReasons.Count == 0) return "";
        var top = run.UnavailableReasons.OrderByDescending(pair => pair.Value).Take(2)
            .Select(pair => $"{pair.Key} {pair.Value}");
        return "（" + string.Join(" / ", top) + "）";
    }

    private async Task<PlaybackResolution?> ReadFreeSnapshotSongAsync(TrackItem song, PlaybackCacheKey key,
        CancellationToken ct)
    {
        if (!_freeSnapshots.IsAvailable || song.IsLocal || song.CloudSongId != 0 || !ListenProbe.CanCheck(song) ||
            song.DurationMs is < 45000 or > 86400000) return null;
        int generation = Volatile.Read(ref _freeSnapshotGeneration);
        string owner = SnapshotOwners().For(song.Source);
        try
        {
            var path = await Task.Run(() => _freeSnapshots.Materialize(song, owner, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (path == null || generation != Volatile.Read(ref _freeSnapshotGeneration) ||
                !IsPlaybackCurrent(key)) return null;
            return new(key with { SnapshotGeneration = generation }, path, AudioQuality.Standard,
                QualityNote: "权益期快照 · 标准音质");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }
}
