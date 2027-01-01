using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

internal sealed class SnapshotBadgeState(FreeSnapshotStore store, OfflineOwners owners,
    Func<TrackItem, SongAccessIssue?>? lookup = null)
{
    internal FreeSnapshotStore Store { get; } = store;
    internal OfflineOwners Owners { get; } = owners;
    internal SongAccessIssue? Issue(TrackItem song) => lookup?.Invoke(song);
}

public sealed class SnapshotBadgeConverter : IMultiValueConverter
{
    public object? Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (parameter is "issue")
            return values is [TrackItem item, SnapshotBadgeState view] ? view.Issue(item) : null;
        return values is [TrackItem song, SnapshotBadgeState state] && state.Store.HasOfflineBadge(song, state.Owners)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public partial class MainWindow
{
    public static readonly DependencyProperty OfflineBadgesProperty =
        DependencyProperty.Register(nameof(OfflineBadges), typeof(object), typeof(MainWindow));
    public object? OfflineBadges => GetValue(OfflineBadgesProperty);
    private int _pendingBadgeRefresh;

    private async Task InitializeOfflineBadgesAsync()
    {
        _freeSnapshots.IndexChanged += QueueBadgeRefresh;
        await _freeSnapshots.Ready;
        if (_isReallyExiting) return;
        _freeSnapshots.WatchFiles();
        SyncFreeSnapshotAccounts();
    }

    private void QueueBadgeRefresh()
    {
        if (Dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _pendingBadgeRefresh, 1) != 0) return;
        // A standalone save, failure reason or account switch must be visible immediately.
        // Read the active runs only on the UI thread. Only a running batch is throttled.
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_isReallyExiting) return;
            if (_freeSnapshotRuns.Count == 0)
            {
                Interlocked.Exchange(ref _pendingBadgeRefresh, 0);
                RefreshOfflineBadges();
                if (SettingsOverlay.IsVisible) UpdateFreeSnapshotUi();
            }
            else _ = DispatchBatchBadgesAsync();
        }, DispatcherPriority.Background);
    }

    private async Task DispatchBatchBadgesAsync()
    {
        await Task.Delay(320).ConfigureAwait(false);
        if (Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref _pendingBadgeRefresh, 0);
            if (_isReallyExiting) return;
            if (SettingsOverlay.IsVisible) _cacheBadgesDeferred = true;
            else if (_player.CacheShouldYield && _freeSnapshotRuns.Count != 0) QueueBadgeRefresh();
            else RefreshOfflineBadges();
        }, DispatcherPriority.Background);
    }

    private void RefreshOfflineBadges() =>
        SetValue(OfflineBadgesProperty, new SnapshotBadgeState(_freeSnapshots, SnapshotOwners(), GetCacheIssue));

    // Observations stay in this window only. No request or disk lookup on a row binding.
    private readonly Dictionary<(MusicSource, long, string, string), SongAccessIssue> _snapshotIssues = [];

    private static (MusicSource, long, string, string) IssueKey(TrackItem song) =>
        (song.Source, song.Id, song.ExternalId, song.MediaMid ?? "");

    private SongAccessIssue? GetCacheIssue(TrackItem song)
    {
        if (!_snapshotIssues.TryGetValue(IssueKey(song), out var issue) || !FreeListenEnabled(song.Source) ||
            song.IsLocal || song.CloudSongId != 0 || song.OfflineOnly ||
            _freeSnapshots.HasOfflineBadge(song, _lastFreeSnapshotOwners)) return null;
        return issue;
    }

    private void NoteCacheIssue(TrackItem song, SongAccessIssue? issue)
    {
        var key = IssueKey(song);
        if (issue == null)
        {
            if (!_snapshotIssues.Remove(key)) return;
        }
        else
        {
            if (_snapshotIssues.GetValueOrDefault(key) == issue) return;
            if (_snapshotIssues.Count >= 4096) _snapshotIssues.Remove(_snapshotIssues.Keys.First());
            _snapshotIssues[key] = issue;
        }
        QueueBadgeRefresh();
    }

    private int _cacheReasonRequest;

    private async void CacheReason_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!CacheReasonAction.IsEnabled || _isReallyExiting || SongMenuTrack.DataContext is not TrackItem song ||
            GetCacheIssue(song) is not { } before) return;
        var source = song.Source;
        string owner = SnapshotOwners().For(source);
        long Session() => source == MusicSource.QQ ? _qq.LoginGeneration : _api.SessionRevision;
        long session = Session();
        int request = ++_cacheReasonRequest;
        bool Current() => !_isReallyExiting && request == _cacheReasonRequest && session == Session() && owner == SnapshotOwners().For(source)
            && GetCacheIssue(song) == before && ReferenceEquals(SongMenuTrack.DataContext, song);
        CacheReasonAction.IsEnabled = false;
        CacheReasonAction.Content = "正在核对歌曲详情…";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        stop.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var detail = source == MusicSource.QQ
                ? await _qq.ReadCatalogueIssueAsync(song.ExternalId, stop.Token)
                : await _api.ReadCatalogueIssueAsync(song.Id, stop.Token);
            if (!Current()) return;
            var best = SongAccessIssue.Prefer(before, detail) ?? before;
            NoteCacheIssue(song, best);
            ShowToast(detail is { Priority: 3 } && best != detail && before.Priority <= 5
                ? before.Title + " · " + detail.Detail : best.Detail);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Current()) ShowToast($"详情查询失败，上次结果为「{before.Title}」。请稍后重试。");
        }
        finally
        {
            if (!_isReallyExiting && request == _cacheReasonRequest && ReferenceEquals(SongMenuTrack.DataContext, song))
            {
                CacheReasonAction.IsEnabled = true;
                UpdateCacheReasonAction(song, false);
            }
        }
    }

    private readonly FreeSnapshotStore _freeSnapshots = new(AppPaths.DataDirectory, AppPaths.AudioTempDirectory, backgroundIndex: true);
    private readonly Dictionary<MusicSource, FreeSnapshotRun> _freeSnapshotRuns = [];
    private readonly HashSet<string> _freeSnapshotAutoDone = [];
    private readonly object _freeSnapshotAutoLock = new();
    private OfflineOwners _lastFreeSnapshotOwners = new("", "");
    private bool _freeSnapshotOwnersInitialized;
    private int _qqSnapshotRevision, _neSnapshotRevision;
    private readonly HashSet<MusicSource> _clearingFreeSnapshots = [];
    private readonly Dictionary<MusicSource, (string Viewer, string Owner, FreeSnapshotUsage Usage, long Deadline)> _clearConfirmation = [];

    private int SnapshotRevision(MusicSource source) => source == MusicSource.QQ
        ? Volatile.Read(ref _qqSnapshotRevision) : Volatile.Read(ref _neSnapshotRevision);

    private void InvalidateSnapshots(MusicSource source)
    {
        if (source == MusicSource.QQ) Interlocked.Increment(ref _qqSnapshotRevision);
        else Interlocked.Increment(ref _neSnapshotRevision);
        _clearConfirmation.Remove(source);
        _cacheReports.Remove(source);
        RenderCacheStrip();
        foreach (var key in _snapshotIssues.Keys.Where(k => k.Item1 == source).ToArray())
            _snapshotIssues.Remove(key);
        if (_catalogVisible && (_catalogSnapshotSource == null || _catalogSnapshotSource == source))
            HideOfflineList();
    }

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
        internal int Active;
        internal bool CompletedNormally;
        internal readonly CacheRun Progress = new();
        internal readonly HashSet<string> Seen = new();
        internal readonly HashSet<string> Priority = new();
        internal readonly HashSet<string> Finished = new();
        internal readonly List<Task> Extras = [];
        internal bool Visible => !Automatic || ExplicitTargets != null || Requested;
        internal bool Requested;
        internal bool Collecting = true;
        internal bool WasCancelled;
    }

    private static string SnapshotBrand(MusicSource source) =>
        source == MusicSource.QQ ? "QQ 音乐" : "网易云音乐";

    private static bool IsOfflinePlayback(PlaybackCacheKey key) =>
        key.OfflineGeneration != null || key.SnapshotGeneration >= 0;

    private static bool CanCaptureFreeSnapshot(TrackItem song) =>
        song.Source is MusicSource.Netease or MusicSource.QQ &&
        !song.IsLocal && !song.OfflineOnly && song.CloudSongId == 0 &&
        song.DurationMs is >= 45000 and <= 86400000 && ListenProbe.CanCheck(song);

    private static string SnapshotAutoKey(MusicSource source, string owner) => $"{(int)source}|{owner}";

    private OfflineOwners SnapshotOwners()
    {
        string netease = _api.CurrentUser.UserId > 0
            ? FreeSnapshotStore.ScopeOwner(MusicSource.Netease,
                _api.CurrentUser.UserId.ToString(CultureInfo.InvariantCulture))
            : "guest";
        string qq = _qq.AccountId.Length > 0
            ? FreeSnapshotStore.ScopeOwner(MusicSource.QQ, _qq.AccountId)
            : "guest";
        return new(netease, qq);
    }

    private void SyncFreeSnapshotAccounts()
    {
        if (_isReallyExiting) return;
        var owners = SnapshotOwners();
        if (_freeSnapshotOwnersInitialized && owners != _lastFreeSnapshotOwners)
        {
            foreach (var source in new[] { MusicSource.Netease, MusicSource.QQ })
            {
                if (owners.For(source) == _lastFreeSnapshotOwners.For(source)) continue;
                CancelFreeSnapshot(source);
                InvalidateSnapshots(source);
                lock (_freeSnapshotAutoLock)
                    _freeSnapshotAutoDone.Remove(SnapshotAutoKey(source, _lastFreeSnapshotOwners.For(source)));
            }
        }
        _lastFreeSnapshotOwners = owners;
        RefreshOfflineBadges();
        _freeSnapshotOwnersInitialized = true;
        foreach (var source in new[] { MusicSource.Netease, MusicSource.QQ })
            if (_freeSnapshotRuns.ContainsKey(source) && !FreeListenEnabled(source))
                CancelFreeSnapshot(source);
        UpdateFreeSnapshotUi();
    }

    private OfflineOwners SnapshotSettingsOwners()
    {
        var owners = SnapshotOwners();
        return new(HasListenProfile(MusicSource.Netease) ? owners.Netease : "guest",
            HasListenProfile(MusicSource.QQ) ? owners.Qq : "guest");
    }

    private static MusicSource SnapshotSource(object sender) => sender is FrameworkElement { Tag: "Qq" }
        ? MusicSource.QQ : MusicSource.Netease;

    private static string UsageLabel(FreeSnapshotUsage usage)
    {
        string size = usage.Bytes >= 1073741824L
            ? $"{usage.Bytes / 1073741824d:0.00} GB" : $"{usage.Bytes / 1048576d:0.0} MB";
        return $"{usage.Count} 首 · {size}";
    }

    private sealed record SnapshotHistoryRow(MusicSource Source, string Viewer, string Owner,
        FreeSnapshotUsage Usage, string Label, bool Confirm)
    {
        public string Summary => $"{Label} · {UsageLabel(Usage)}" + (Confirm ? " · 清理后无法恢复" : "");
        public string Action => Confirm ? "确认清理" : "清理历史缓存";
        public string ActionName => $"{SnapshotBrand(Source)}{Label}，{Action}";
        public override string ToString() => Summary;
    }

    private bool ClearPending(MusicSource source, string viewer, string owner, FreeSnapshotUsage usage) =>
        _clearConfirmation.TryGetValue(source, out var pending) && pending.Viewer == viewer &&
        pending.Owner == owner && (viewer == owner || pending.Usage == usage) &&
        Environment.TickCount64 < pending.Deadline;

    private void UpdateSnapshotHistory(ItemsControl panel, MusicSource source, string viewer, bool enabled)
    {
        var other = _freeSnapshots.OtherAccountUsage(source, viewer);
        if (other.Length == 0)
        {
            panel.ItemsSource = null;
            panel.Visibility = Visibility.Collapsed;
            return;
        }
        var rows = other.Select((entry, i) => new SnapshotHistoryRow(source, viewer, entry.Owner, entry.Usage,
            other.Length == 1 ? "历史账号" : $"历史账号 {i + 1}",
            ClearPending(source, viewer, entry.Owner, entry.Usage))).ToArray();
        if (panel.ItemsSource is not SnapshotHistoryRow[] previous || !previous.SequenceEqual(rows))
            panel.ItemsSource = rows;
        panel.IsEnabled = enabled;
        panel.Visibility = Visibility.Visible;
    }

    private void UpdateFreeSnapshotUi()
    {
        if (_isReallyExiting || QqSnapshotStatus == null) return;
        var owners = SnapshotSettingsOwners();
        bool needsNet = owners.Netease == "guest", needsQq = owners.Qq == "guest";
        SnapshotLoginHint.Visibility = needsNet || needsQq ? Visibility.Visible : Visibility.Collapsed;
        SnapshotLoginText.Text = (needsNet, needsQq) switch
        {
            (true, true) => "登录网易云音乐或 QQ 音乐，即可设置免费听提醒和缓存快照。",
            (true, false) => "登录网易云音乐后即可设置该账号的免费听提醒和缓存快照。",
            (false, true) => "登录 QQ 音乐后即可设置该账号的免费听提醒和缓存快照。",
            _ => ""
        };
        Render(MusicSource.Netease, NeteaseSnapshotCard, NeteaseSnapshotAutoBox, NeteaseSnapshotStatus,
            NeteaseSnapshotStart, NeteaseSnapshotView, NeteaseSnapshotClear, NeteaseSnapshotLimit, NeteaseSnapshotApply);
        Render(MusicSource.QQ, QqSnapshotCard, QqSnapshotAutoBox, QqSnapshotStatus,
            QqSnapshotStart, QqSnapshotView, QqSnapshotClear, QqSnapshotLimit, QqSnapshotApply);

        void Render(MusicSource source, Border card, CheckBox auto, TextBlock status, Button start, Button view,
            Button clear, TextBox limit, Button apply)
        {
            var history = source == MusicSource.QQ ? QqSnapshotHistory : NeteaseSnapshotHistory;
            string owner = owners.For(source);
            card.Visibility = owner != "guest" ? Visibility.Visible : Visibility.Collapsed;
            if (owner == "guest")
            {
                _clearConfirmation.Remove(source);
                history.ItemsSource = null;
                history.Visibility = Visibility.Collapsed;
                return;
            }
            bool clearing = _clearingFreeSnapshots.Contains(source);
            bool available = _freeSnapshots.IsAvailable && _freeSnapshots.Ready.IsCompletedSuccessfully && !clearing;
            UpdateSnapshotHistory(history, source, owner, available);
            bool enabled = available && FreeListenEnabled(source);
            _freeSnapshotRuns.TryGetValue(source, out var active);
            bool running = enabled && active != null && active.Owner == owner;
            var usage = _freeSnapshots.UsageFor(OfflineOwners.Only(source, owner));
            auto.IsEnabled = enabled;
            auto.IsChecked = enabled && SnapshotAutoEnabled(source);
            int mb = _settings.SnapshotLimit(source);
            if (!Equals(limit.Tag, mb))
            {
                limit.Tag = mb;
                limit.Text = (mb / 1024m).ToString("0.###", CultureInfo.InvariantCulture);
            }
            limit.IsEnabled = apply.IsEnabled = available && active == null;
            start.Content = running ? "停止缓存" : "立即缓存";
            start.IsEnabled = enabled && (active == null || running && !active.Stop.IsCancellationRequested);
            view.IsEnabled = clear.IsEnabled = available && usage.Count > 0;
            clear.Content = ClearPending(source, owner, owner, usage) ? "确认清理" : "清理";
            string summary = $"当前账号 · {UsageLabel(usage)}";
            if (usage.Bytes >= mb * 1048576L) summary += " · 已达上限，暂停新增";
            if (!_freeSnapshots.IsAvailable) status.Text = FreeSnapshotStore.UnavailableMessage;
            else if (clearing) status.Text = "正在清理所选账号的快照…";
            else if (!_freeSnapshots.Ready.IsCompleted) status.Text = "正在读取本地索引…";
            else if (active == null || !running)
                status.Text = enabled || !IsFreeAccount(source) ? summary : $"{summary} · 免费听歌已关闭";
            else
            {
                var parts = new List<string> { summary, active.Total == 0 ? "正在收集曲目…" : $"已处理 {active.Completed}/{active.Total}" };
                if (active.Active > 1) parts.Add($"并行 {active.Active} 首");
                if (active.Added > 0) parts.Add($"新增 {active.Added}");
                if (active.Unavailable > 0) parts.Add($"未获原曲 {active.Unavailable}{FreeSnapshotUnavailableDetail(active)}");
                if (active.Full > 0) parts.Add($"空间不足 {active.Full}");
                if (active.Failed > 0) parts.Add($"失败 {active.Failed}");
                status.Text = string.Join(" · ", parts);
            }
        }
    }

    private void FreeSnapshotAuto_Click(object sender, RoutedEventArgs e)
    {
        var source = SnapshotSource(sender);
        if (sender is not CheckBox { IsEnabled: true } box || !FreeListenEnabled(source)) return;
        var previous = CacheChoiceFor(source) ?? new AutoCacheChoice();
        SaveCacheChoice(source, previous with { Snapshots = box.IsChecked == true, Deferred = false });
    }

    private void SnapshotLimit_Click(object sender, RoutedEventArgs e)
    {
        var source = SnapshotSource(sender);
        var box = source == MusicSource.QQ ? QqSnapshotLimit : NeteaseSnapshotLimit;
        if (!HasListenProfile(source) || _freeSnapshotRuns.ContainsKey(source) || _clearingFreeSnapshots.Contains(source)) return;
        if (!decimal.TryParse(box.Text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var gb) ||
            gb < 0.25m || gb > FreeSnapshotStore.MaximumLimitMb / 1024m)
        {
            ShowToast("请输入 0.25 到 100 之间的容量，单位 GB");
            return;
        }
        int mb = (int)Math.Round(gb * 1024m);
        if (source == MusicSource.QQ) _settings.QqSnapshotMb = mb;
        else _settings.NeteaseSnapshotMb = mb;
        box.Tag = null;
        AppSettingsService.SaveAsync(_settings);
        UpdateFreeSnapshotUi();
        ShowToast($"{SnapshotBrand(source)}快照上限已设为 {box.Text} GB");
    }

    private void FreeSnapshotStart_Click(object sender, RoutedEventArgs e)
    {
        var source = SnapshotSource(sender);
        if (!FreeListenEnabled(source)) return;
        if (_freeSnapshotRuns.ContainsKey(source))
        {
            CancelFreeSnapshot(source);
            UpdateFreeSnapshotUi();
            return;
        }
        var trigger = _player.CurrentTrack?.Source == source ? _player.CurrentTrack : null;
        if (!ActiveCacheControls().Any()) { _cacheReports.Clear(); _publicReports.Clear(); }
        if (!StartFreeSnapshot(source, trigger, automatic: false))
            ShowToast($"请先登录{SnapshotBrand(source)}非会员账号并开启免费听歌");
    }

    private async void FreeSnapshotClear_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || !_isSettingsOpen || _isReallyExiting || !_freeSnapshots.IsAvailable) return;
        var history = button.DataContext as SnapshotHistoryRow;
        if (history == null && button != QqSnapshotClear && button != NeteaseSnapshotClear) return;
        var source = history?.Source ?? SnapshotSource(sender);
        if (_clearingFreeSnapshots.Contains(source)) return;
        string viewer = SnapshotSettingsOwners().For(source);
        if (viewer == "guest") return;
        string target = history?.Owner ?? viewer;
        var scope = OfflineOwners.Only(source, target);
        var usage = _freeSnapshots.UsageFor(scope);
        if (usage.Count == 0 || history != null &&
            (viewer != history.Viewer || target == viewer || history.Usage != usage)) return;

        // One pending confirmation per platform, bound to both the session and the target.
        string label = history?.Label ?? "当前账号";
        if (!ClearPending(source, viewer, target, usage) || history is { Confirm: false })
        {
            _clearConfirmation[source] = (viewer, target, usage, Environment.TickCount64 + 6000);
            UpdateFreeSnapshotUi();
            ShowToast($"再次点击将清理{SnapshotBrand(source)}{label}的 {usage.Count} 首本机快照");
            await Task.Delay(6100);
            UpdateFreeSnapshotUi();
            return;
        }
        _clearConfirmation.Remove(source);
        _clearingFreeSnapshots.Add(source);
        try
        {
            if (history == null) CancelFreeSnapshot(source);
            UpdateFreeSnapshotUi();
            int failed = await Task.Run(() => _freeSnapshots.ClearFor(scope));
            if (_isReallyExiting || viewer != SnapshotSettingsOwners().For(source)) return;
            if (history == null) InvalidateSnapshots(source);
            ShowToast(failed == 0 ? $"已清空{SnapshotBrand(source)}{label}的本机快照" : $"有 {failed} 首未能清理，请稍后重试");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            if (!_isReallyExiting) ShowToast("清理快照失败，请稍后重试");
        }
        finally
        {
            _clearingFreeSnapshots.Remove(source);
            if (!_isReallyExiting) RefreshOfflineBadges();
            UpdateFreeSnapshotUi();
        }
    }

    private void EnsureAutoFreeSnapshot(MusicSource source, TrackItem? trigger)
    {
        if (!SnapshotAutoEnabled(source) || _isReallyExiting) return;
        StartFreeSnapshot(source, trigger, automatic: true);
    }

    private bool StartFreeSnapshot(MusicSource source, TrackItem? trigger, bool automatic)
        => StartFreeSnapshot(source, trigger, automatic, explicitTargets: null);

    private bool StartFreeSnapshot(MusicSource source, TrackItem? trigger, bool automatic,
        IReadOnlyList<TrackItem>? explicitTargets)
    {
        if (source is not (MusicSource.Netease or MusicSource.QQ) || _isReallyExiting ||
            _clearingFreeSnapshots.Contains(source) || !_freeSnapshots.IsAvailable || !FreeListenEnabled(source)) return false;
        if (_freeSnapshotRuns.ContainsKey(source))
        {
            if (!automatic) ShowToast($"{SnapshotBrand(source)}权益期快照正在缓存");
            return false;
        }
        string owner = SnapshotOwners().For(source);
        if (owner == "guest" || (automatic && !SnapshotAutoEnabled(source))) return false;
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
        _cacheReports.Remove(source);
        if (!automatic) _cacheHidden = false;
        _ = RunFreeSnapshotAsync(run, trigger);
        if (explicitTargets == null) RefreshCacheActivity();
        return true;
    }

    private void RefreshCacheActivity()
    {
        StartCacheMonitor();
        RenderCacheStrip();
        if (SettingsOverlay.IsVisible) UpdateFreeSnapshotUi();
    }

    private bool StartExplicitFreeSnapshots(IReadOnlyList<TrackItem> songs)
    {
        if (!_freeSnapshots.IsAvailable)
        {
            if (songs.Any(CanCaptureFreeSnapshot)) ShowToast(FreeSnapshotStore.UnavailableMessage);
            return false;
        }
        if (!ActiveCacheControls().Any()) { _cacheReports.Clear(); _publicReports.Clear(); }
        bool started = false, alreadyRunning = false;
        foreach (var group in songs.Where(CanCaptureFreeSnapshot).GroupBy(song => song.Source))
        {
            if (_freeSnapshotRuns.TryGetValue(group.Key, out var existing))
            {
                if (!existing.Stop.IsCancellationRequested && FreeListenEnabled(group.Key) &&
                    existing.Owner == SnapshotOwners().For(group.Key))
                {
                    existing.Requested = true;
                    var requested = group.ToList();
                    foreach (var track in requested)
                    {
                        string id = SnapshotIdentity(track);
                        if (!existing.Finished.Contains(id)) existing.Priority.Add(id);
                    }
                    existing.Progress.SetPaused(false);
                    _cacheTransfers.Wake();
                    // Reuse in-flight tracks. New explicit targets can skip ahead of playlist enumeration.
                    existing.Extras.RemoveAll(t => t.IsCompletedSuccessfully);
                    existing.Extras.Add(ProcessRequestedAsync(existing, requested));
                    _cacheHidden = false;
                    started = true;
                }
                alreadyRunning = true;
                continue;
            }
            if (!FreeListenEnabled(group.Key)) continue;
            var targets = group.ToList();
            started |= StartFreeSnapshot(group.Key, targets[0], automatic: false, explicitTargets: targets);
        }
        // Both platform requests can now run before we build the first progress panel.
        if (started) RefreshCacheActivity();
        if (alreadyRunning) ShowToast(started ? "已优先处理选中的歌曲" : "正在停止上一批缓存");
        else if (started) ShowToast("开始保存到权益期快照…");
        return started;
    }

    private async Task ProcessRequestedAsync(FreeSnapshotRun run, List<TrackItem> songs)
    {
        await _freeSnapshots.Ready.WaitAsync(run.Stop.Token);
        await ProcessFreeSnapshotBatchAsync(run, songs, run.Seen, _settings.SnapshotLimit(run.Source), run.Stop.Token);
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
            ShowToast($"{SnapshotBrand(source)}免费时段可能已结束，已暂停快照缓存，保留 {run.Added + run.Existing} 首");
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
        MusicSource source, [EnumeratorCancellation] CancellationToken ct)
    {
        if (source == MusicSource.QQ)
        {
            List<PlaylistItem> qqLists;
            try { qqLists = await _qq.GetUserPlaylistsAsync(ct); }
            catch (OperationCanceledException) { throw; }
            catch { yield break; }
            foreach (var list in qqLists)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(list.ExternalId)) continue;
                List<TrackItem> songs;
                try { songs = await _qq.GetPlaylistSongsAsync(list.ExternalId, list.ExternalKind, ct); }
                catch (OperationCanceledException) { throw; }
                catch { continue; }
                if (songs.Count > 0) yield return songs;
            }
            yield break;
        }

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
            int limit = _settings.SnapshotLimit(source);
            var scope = OfflineOwners.Only(source, owner);
            await _freeSnapshots.Ready.WaitAsync(ct);
            if (_freeSnapshots.UsageFor(scope).Bytes >= limit * 1048576L)
            {
                run.Collecting = false;
                run.CompletedNormally = true;
                run.Full++;
                return;
            }
            var seen = run.Seen;
            var seed = run.ExplicitTargets ?? CollectFreeSnapshotSeed(source, trigger);
            await ProcessFreeSnapshotBatchAsync(run, seed, seen, limit, ct);
            if (run.ExplicitTargets == null && !ct.IsCancellationRequested && !_isReallyExiting && FreeListenEnabled(source))
            {
                await foreach (var list in EnumerateFreeSnapshotPlaylistsAsync(source, ct))
                {
                    if (ct.IsCancellationRequested || _isReallyExiting || !FreeListenEnabled(source)) break;
                    await ProcessFreeSnapshotBatchAsync(run, list, seen, limit, ct);
                }
            }
            run.Collecting = false;
            while (run.Extras.Count != 0)
            {
                var more = run.Extras.ToArray();
                run.Extras.Clear();
                await Task.WhenAll(more);
            }
            run.CompletedNormally = !ct.IsCancellationRequested && !_isReallyExiting;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("FreeSnapshot", $"Batch stopped: {ex.GetType().Name}");
        }
        finally
        {
            if (!run.CompletedNormally)
            {
                run.Stop.Cancel();
                try { await Task.WhenAll(run.Extras); } catch (Exception) { /* Already stopped. */ }
            }
            run.WasCancelled = ct.IsCancellationRequested;
            if (run.Visible && !_isReallyExiting && FreeListenEnabled(source) && run.Owner == SnapshotOwners().For(source))
                _cacheReports[source] = CacheReport.From(run);
            if (_freeSnapshotRuns.TryGetValue(source, out var current) && ReferenceEquals(current, run))
                _freeSnapshotRuns.Remove(source);
            run.Stop.Dispose();
            RenderCacheStrip();
            _ = Task.Run(_freeSnapshots.FlushIndex);
            if (run.Automatic && run.CompletedNormally)
                lock (_freeSnapshotAutoLock) _freeSnapshotAutoDone.Add(SnapshotAutoKey(source, owner));
            if (!_isReallyExiting)
            {
                UpdateFreeSnapshotUi();
                if (_catalogVisible) _ = RefreshOfflineListAsync();
                if (!_clearingFreeSnapshots.Contains(source) && !ct.IsCancellationRequested &&
                    FreeListenEnabled(source) && owner == SnapshotOwners().For(source))
                {
                    if (run.ExplicitTargets != null)
                    {
                        LastSongSave.Visibility = Visibility.Visible;
                        LastSongSave.Text = FreeSnapshotSummary(run);
                    }
                    if (!run.Automatic || run.Added > 0) ShowToast(FreeSnapshotSummary(run));
                }
            }
        }
    }

    private static string SnapshotIdentity(TrackItem song) =>
        FormattableString.Invariant($"{(int)song.Source}|{song.Id}|{song.ExternalId}|{song.MediaMid}|{song.DurationMs}");

    private async Task ProcessFreeSnapshotBatchAsync(FreeSnapshotRun run, IReadOnlyList<TrackItem> batch,
        HashSet<string> seen, int limit, CancellationToken ct)
    {
        var targets = new List<TrackItem>();
        foreach (var song in batch)
        {
            if (song.Source != run.Source || !CanCaptureFreeSnapshot(song)) continue;
            string identity = SnapshotIdentity(song);
            if (seen.Add(identity)) targets.Add(song);
        }
        if (targets.Count == 0) return;
        run.Total += targets.Count;
        if (run.ExplicitTargets != null) run.Collecting = false;
        // Dispatch the first miss before the rest of the scan or any presentation work.
        var initial = targets.GetRange(0, Math.Min(targets.Count, 8));
        List<TrackItem> Missing(List<TrackItem> songs) => _freeSnapshots.Missing(songs, run.Owner, ct);
        void Existing(List<TrackItem> input, List<TrackItem> missing)
        {
            if (input.Count == missing.Count) return;
            var remaining = missing.ToHashSet();
            foreach (var song in input)
            {
                if (remaining.Contains(song)) continue;
                string id = SnapshotIdentity(song);
                run.Finished.Add(id);
                run.Priority.Remove(id);
            }
            run.Existing += input.Count - missing.Count;
            run.Completed += input.Count - missing.Count;
        }
        Task Launch(IReadOnlyList<TrackItem> input) =>
            _cacheTransfers.RunAsync(input, run.Automatic, Capture, ct, run.Progress,
                () => run.Priority.Count > 0, t => run.Priority.Contains(SnapshotIdentity(t)));
        var pending = Missing(initial); // Index is ready. This only checks eight in-memory entries.
        Existing(initial, pending);
        Task early = pending.Count == 0 ? Task.CompletedTask : Launch([pending[0]]);
        if (pending.Count > 0) pending.RemoveAt(0);
        try
        {
            if (targets.Count > initial.Count)
            {
                var rest = targets.GetRange(initial.Count, targets.Count - initial.Count);
                var missing = await Task.Run(() => Missing(rest), ct);
                Existing(rest, missing);
                pending.AddRange(missing);
            }
            if (pending.Count != 0) await Launch(pending);
        }
        finally { await early; }

        async Task Capture(TrackItem song, CancellationToken token)
        {
            bool qq = run.Source == MusicSource.QQ;
            long session = qq ? _qq.LoginGeneration : _api.SessionRevision;
            string account = qq ? _qq.AccountId : _api.CurrentUser.UserId.ToString(CultureInfo.InvariantCulture);
            bool Current() => !token.IsCancellationRequested && !_isReallyExiting && FreeListenEnabled(run.Source) &&
                run.Owner == SnapshotOwners().For(run.Source) &&
                session == (qq ? _qq.LoginGeneration : _api.SessionRevision) &&
                account == (qq ? _qq.AccountId : _api.CurrentUser.UserId.ToString(CultureInfo.InvariantCulture));

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(75));
            var item = timeout.Token;
            run.Active++;
            try
            {
                if (!Current()) { run.Stop.Cancel(); return; }
                SongAccessIssue? unavailableReason = null;
                // Keep request preparation and file validation off the WPF dispatcher. Only
                // admitted songs queue work here. The counters below stay on the UI thread.
                var saved = await Task.Run(async () =>
                {
                    if (!Current()) return null;
                    var asset = await _cacheTransfers.ResolveAsync(run.Source, () => qq
                        ? _qq.GetFreeSnapshotAssetAsync(song, Current, item,
                            unavailable: reason => unavailableReason = reason)
                        : _api.GetFreeSnapshotAssetAsync(song, item, reason => unavailableReason = reason),
                        item).ConfigureAwait(false);
                    if (asset == null || !Current()) return null;
                    Task<HttpResponseMessage> Fetch(Uri uri, CancellationToken token) =>
                        _cacheTransfers.FetchAsync(run.Source, () => qq ? BackgroundAudioBuffer.OpenQqAsync(uri, token)
                            : _api.OpenAudioResponseAsync(uri, token), token);
                    return await _freeSnapshots.SaveAsync(song, run.Owner, asset, Fetch, Current, null,
                        item, limit, pruneAfterSave: false, transfers: _cacheTransfers).ConfigureAwait(false);
                }, item);
                if (!Current()) { run.Stop.Cancel(); return; }
                if (saved == null)
                {
                    run.Unavailable++;
                    unavailableReason ??= SongAccessIssue.Unknown;
                    NoteCacheIssue(song, unavailableReason);
                    string label = unavailableReason.Title;
                    run.UnavailableReasons[label] = run.UnavailableReasons.GetValueOrDefault(label) + 1;
                    DiagnosticLogger.Info("FreeSnapshot",
                        $"Unavailable | source={run.Source} fee={song.Fee} durationMs={song.DurationMs} reason={label}");
                }
                else
                {
                    NoteCacheIssue(song, saved.Status == FreeSnapshotSaveStatus.Full ? SongAccessIssue.Full : null);
                    switch (saved.Status)
                    {
                        case FreeSnapshotSaveStatus.Added: run.Added++; _cacheTransfers.Saved(run.Progress, saved.Bytes); break;
                        case FreeSnapshotSaveStatus.Existing: run.Existing++; break;
                        default: run.Full++; run.Progress.FailedSongs.Add(song); break;
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) when (!Current()) { run.Stop.Cancel(); return; }
            catch (OperationCanceledException) { run.Failed++; run.Progress.FailedSongs.Add(song); NoteCacheIssue(song, SongAccessIssue.Network); }
            catch (InvalidDataException)
            {
                run.Failed++; run.Progress.FailedSongs.Add(song);
                if (Current()) NoteCacheIssue(song, SongAccessIssue.Invalid);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or
                System.Text.Json.JsonException)
            {
                token.ThrowIfCancellationRequested();
                if (Current()) NoteCacheIssue(song, ex switch
                {
                    HttpRequestException => SongAccessIssue.Network,
                    UnauthorizedAccessException => SongAccessIssue.Disk,
                    IOException => new("读写失败", "音频传输中断或文件读写失败，请检查网络和磁盘后重试。"),
                    _ => SongAccessIssue.Unknown
                });
                DiagnosticLogger.Warn("FreeSnapshot", $"Capture failed for {song.Source}: {ex.GetType().Name}");
                run.Failed++; run.Progress.FailedSongs.Add(song);
            }
            finally
            {
                run.Active--;
                string id = SnapshotIdentity(song);
                run.Finished.Add(id);
                run.Priority.Remove(id);
            }
            run.Completed++;
        }
    }

    private static string FreeSnapshotSummary(FreeSnapshotRun run)
    {
        var parts = new List<string> { $"新增 {run.Added}", $"已有 {run.Existing}" };
        if (run.Unavailable > 0)
            parts.Add($"未获完整原曲 {run.Unavailable}{FreeSnapshotUnavailableDetail(run)}");
        if (run.Full > 0) parts.Add($"空间不足 {run.Full}，已有快照已保留");
        if (run.Failed > 0) parts.Add($"失败 {run.Failed}");
        if (run.Completed < run.Total) parts.Add($"未完成 {run.Total - run.Completed}");
        return $"{(run.Automatic ? "自动" : "")}{SnapshotBrand(run.Source)}权益期快照：{string.Join(" · ", parts)}";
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
        if (song.Source is not (MusicSource.Netease or MusicSource.QQ) || !_freeSnapshots.IsAvailable ||
            song.IsLocal || song.CloudSongId != 0 || !ListenProbe.CanCheck(song) ||
            song.DurationMs is < 45000 or > 86400000) return null;
        int generation = SnapshotRevision(song.Source);
        string owner = SnapshotOwners().For(song.Source);
        try
        {
            var path = await Task.Run(() => _freeSnapshots.Materialize(song, owner, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (path == null || generation != SnapshotRevision(song.Source) ||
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
