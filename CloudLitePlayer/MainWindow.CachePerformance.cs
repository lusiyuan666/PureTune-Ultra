using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private static readonly string[] CacheModes = ["Eco", "Standard", "Adaptive", "Fast", "Custom"];
    private bool _cacheEditing, _cacheReady, _cacheHidden = true;
    private readonly Dictionary<MusicSource, CacheReport> _cacheReports = [], _publicReports = [];
    private SongCacheBatch? _publicBatch;
    private CacheRun? _publicRun;
    private DispatcherTimer? _cacheMonitor;
    private bool _cacheBadgesDeferred;

    private void InitializeCacheSettings()
    {
        _cacheTransfers.Gaming = () => _gameDetected || _gameHeld || _deepIdle;
        _cacheTransfers.Buffering = () => !_isReallyExiting && (IsPreparingTrack || _seekingTrack || _player.CacheShouldYield);
        foreach (var selector in new[] { CacheTotalPicker, CacheProviderPicker, CacheAutoPicker })
            selector.ItemsSource = CacheLimits.Choices;
        if (!CacheModes.Contains(_settings.CacheMode)) _settings.CacheMode = "Adaptive";
        ReflectCacheOptions();
        ApplyCacheOptions(false);
        _cacheReady = true;
        SettingsOverlay.IsVisibleChanged += (_, _) =>
        {
            if (!SettingsOverlay.IsVisible && CacheCaution.Visibility == Visibility.Visible) ReflectCacheOptions();
            if (!SettingsOverlay.IsVisible && _cacheBadgesDeferred)
            {
                _cacheBadgesDeferred = false;
                QueueBadgeRefresh();
            }
            RenderCacheStrip();
        };
    }

    private void ReflectCacheOptions()
    {
        _cacheEditing = true;
        CacheModePicker.SelectedIndex = Array.IndexOf(CacheModes, _settings.CacheMode);
        CacheAdvanced.Visibility = _settings.CacheMode == "Custom" ? Visibility.Visible : Visibility.Collapsed;
        CacheCaution.Visibility = Visibility.Collapsed;
        CacheTotalPicker.SelectedItem = CacheLimits.Safe(_settings.CacheTotal, 8);
        CacheProviderPicker.SelectedItem = CacheLimits.Safe(_settings.CacheProvider, 4);
        CacheAutoPicker.SelectedItem = CacheLimits.Safe(_settings.CacheBackground, 4);
        if (_cacheReady) DescribeCacheOptions(_settings.CacheMode);
        _cacheEditing = false;
    }
    private void CacheMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_cacheReady || _cacheEditing || CacheModePicker.SelectedIndex < 0) return;
        CacheAdvanced.Visibility = CacheModePicker.SelectedIndex == 4 ? Visibility.Visible : Visibility.Collapsed;
        ConsiderCacheOptions();
    }
    private void CacheLimit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_cacheReady || _cacheEditing || CacheModePicker.SelectedIndex != 4) return;
        _cacheEditing = true;
        if (CacheTotalPicker.SelectedItem is int cap && CacheProviderPicker.SelectedItem is int per &&
            CacheAutoPicker.SelectedItem is int auto)
        {
            if (sender == CacheTotalPicker)
            {
                CacheProviderPicker.SelectedItem = cap > 12 ? cap : Math.Min(cap, per);
                CacheAutoPicker.SelectedItem = Math.Min(cap, auto);
            }
            else CacheTotalPicker.SelectedItem = Math.Max(cap, Math.Max(per, auto));
        }
        _cacheEditing = false;
        ConsiderCacheOptions();
    }
    private void ConsiderCacheOptions()
    {
        bool high = CacheModePicker.SelectedIndex == 4 && CacheTotalPicker.SelectedItem is int count && count > 12;
        CacheCaution.Visibility = high ? Visibility.Visible : Visibility.Collapsed;
        if (high)
        {
            CacheCautionTitle.Text = $"确认启用 {CacheTotalPicker.SelectedItem} 并发？";
            CachePolicyText.Text = $"当前仍按 {_cacheTransfers.Limits.Total} 并发上限运行，确认后应用。";
            return;
        }
        ApplyCacheOptions(true);
    }
    private void CacheAccept_Click(object sender, RoutedEventArgs e) => ApplyCacheOptions(true);
    private void CacheReject_Click(object sender, RoutedEventArgs e) => ReflectCacheOptions();

    private void ApplyCacheOptions(bool save)
    {
        CacheCaution.Visibility = Visibility.Collapsed;
        var mode = CacheModes[CacheModePicker.SelectedIndex];
        var custom = CacheLimits.For("Custom", (int)CacheProviderPicker.SelectedItem,
            (int)CacheTotalPicker.SelectedItem, (int)CacheAutoPicker.SelectedItem);
        _settings.CacheMode = mode;
        _settings.CacheTotal = custom.Total;
        _settings.CacheProvider = custom.Provider;
        _settings.CacheBackground = custom.Background;
        _cacheTransfers.Configure(mode, custom.Provider, custom.Total, custom.Background);
        if (save) AppSettingsService.SaveAsync(_settings);
        DescribeCacheOptions(mode);
    }

    private void DescribeCacheOptions(string mode)
    {
        var limits = _cacheTransfers.Limits;
        CachePolicyText.Text = mode == "Adaptive"
            ? "默认同时处理 8 首，按速度在 4～12 首间调整。游戏时后台最多 2 首。"
            : $"合计最多 {limits.Total} 首 · 单平台 {limits.Provider} 首 · 后台 {limits.Background} 首。播放优先，游戏时后台最多 2 首。";
    }

    private sealed record CacheReport(MusicSource Source, int Count, int Done, int Existing, int Failed,
        int Unavailable, bool Stopped, IReadOnlyList<TrackItem> Retry, string Reasons)
    {
        internal static CacheReport From(FreeSnapshotRun r) => new(r.Source, r.Total, r.Completed,
            r.Existing, r.Full + r.Failed, r.Unavailable, r.WasCancelled, r.Progress.Snapshot().FailedSongs,
            (r.Full > 0 ? " · 空间不足" : "") + (r.Unavailable > 0 ? FreeSnapshotUnavailableDetail(r) : ""));
        internal static CacheReport Public(MusicSource source, int count, CacheRun run, bool stopped)
        {
            var state = run.Snapshot();
            return new(source, count, state.Done.GetValueOrDefault(source), state.Hits.GetValueOrDefault(source),
                state.Failures.GetValueOrDefault(source), state.NotAvailable.GetValueOrDefault(source), stopped,
                state.FailedSongs.Where(t => t.Source == source).ToList(), "");
        }
    }
    private IEnumerable<CacheRun> ActiveCacheControls()
    {
        foreach (var r in _freeSnapshotRuns.Values) if (r.Visible) yield return r.Progress;
        if (_publicRun != null) yield return _publicRun;
    }
    private void StartCacheMonitor()
    {
        if (_cacheMonitor == null)
        {
            _cacheMonitor = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(420) };
            _cacheMonitor.Tick += (_, _) =>
            {
                bool busy = _publicRun != null || _freeSnapshotRuns.Count != 0;
                if (_isReallyExiting || !busy) _cacheMonitor.Stop();
                if (_isReallyExiting || (busy && _player.CacheShouldYield)) return;
                if (SettingsOverlay.IsVisible) UpdateFreeSnapshotUi();
                if (!busy || IsVisible && WindowState != WindowState.Minimized) RenderCacheStrip();
            };
        }
        _cacheMonitor.Start();
    }
    private void ShowCacheStrip()
    {
        _cacheHidden = false;
        RenderCacheStrip();
    }
    private void RenderCacheStrip()
    {
        if (!_cacheReady || _isReallyExiting) return;
        var live = _freeSnapshotRuns.Values.Where(r => r.Visible).ToList();
        bool busy = live.Count > 0 || _publicRun != null;
        bool available = busy || _cacheReports.Count + _publicReports.Count > 0;
        CacheOpenProgress.Visibility = available || _freeSnapshotRuns.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!available || _cacheHidden || SettingsOverlay.IsVisible)
        {
            CacheActivity.Visibility = Visibility.Collapsed;
            return;
        }
        CacheActivity.Margin = new Thickness(0, 0, 18, SongTransferStrip.IsVisible ? 168 : 92);
        CacheActivity.Visibility = Visibility.Visible;
        var reports = _cacheReports.Values.Concat(_publicReports.Values).Concat(live.Select(CacheReport.From)).ToList();
        if (_publicBatch != null && _publicRun != null)
            foreach (var item in _publicRun.Snapshot().Totals)
                reports.Add(CacheReport.Public(item.Key, item.Value, _publicRun, false));
        int total = reports.Sum(x => x.Count), done = reports.Sum(x => x.Done);
        int failed = reports.Sum(x => x.Failed), unavailable = reports.Sum(x => x.Unavailable);
        bool paused = busy && ActiveCacheControls().All(x => x.Paused);
        CacheHeadline.Text = total == 0 && busy ? "正在核对已有缓存…" :
            $"{(paused ? "已暂停" : busy ? "正在缓存" : reports.Any(r => r.Stopped) ? "已停止" : "已处理")}  {done}/{total} 首";
        CacheFillScale.ScaleX = total > 0 ? Math.Clamp((double)done / total, 0, 1) : 0;
        CachePause.Visibility = CacheCancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CachePause.Content = paused ? "继续" : "暂停";
        CacheRetry.Visibility = !busy && failed != 0 ? Visibility.Visible : Visibility.Collapsed;
        int jobs = live.Count + (_publicRun != null ? 1 : 0);
        var rates = new List<string>();
        foreach (var run in live)
        {
            string speed = run.Progress.Speed(run.Total - run.Completed, !run.Collecting && run.ExplicitTargets != null);
            if (speed.Length > 0) rates.Add((jobs > 1 ? SnapshotBrand(run.Source) + " " : "") + speed);
        }
        if (_publicRun != null && _publicBatch != null)
        {
            string speed = _publicRun.Speed(_publicBatch.Total - _publicBatch.Completed, true);
            if (speed.Length > 0) rates.Add((jobs > 1 ? "普通 " : "") + speed);
        }
        string combined = string.Join("\n", rates);
        CacheSpeed.Text = busy ? paused ? "等待继续" : combined.Length > 0 ? combined : "正在准备…" :
            $"可用 {done - failed - unavailable} · 不可用 {unavailable} · 失败 {failed}";
        if (CacheDetails.Visibility == Visibility.Visible)
            CacheDetails.Text = string.Join("\n", reports.GroupBy(x => x.Source).Select(group =>
            {
                int d = group.Sum(x => x.Done), h = group.Sum(x => x.Existing), f = group.Sum(x => x.Failed),
                    u = group.Sum(x => x.Unavailable);
                return $"{SnapshotBrand(group.Key)}   已有 {h} · 新增 {d - h - f - u} · 等待 {group.Sum(x => x.Count) - d}\n" +
                       $"不可用 {u} · 失败 {f}" + string.Concat(group.Select(x => x.Reasons));
            }));
    }
    private void CachePause_Click(object sender, RoutedEventArgs e)
    {
        bool pause = ActiveCacheControls().Any(x => !x.Paused);
        foreach (var control in ActiveCacheControls()) control.SetPaused(pause);
        _cacheTransfers.Wake();
        RenderCacheStrip();
    }
    private void CacheCancel_Click(object sender, RoutedEventArgs e)
    {
        foreach (var run in _freeSnapshotRuns.Values.Where(x => x.Visible).ToArray()) CancelFreeSnapshot(run.Source);
        if (_savingSongCache) _songTransfer?.Cancel();
    }
    private void CacheDismiss_Click(object sender, RoutedEventArgs e)
    {
        _cacheHidden = true;
        RenderCacheStrip();
    }
    private void CacheMore_Click(object sender, RoutedEventArgs e)
    {
        bool expand = CacheDetails.Visibility != Visibility.Visible;
        CacheDetails.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        CacheMore.Content = expand ? "收起" : "详情";
        RenderCacheStrip();
    }
    private void CacheOpenProgress_Click(object sender, RoutedEventArgs e)
    {
        foreach (var active in _freeSnapshotRuns.Values) active.Requested = true;
        CloseSettingsPanel();
        ShowCacheStrip();
    }
    private async void CacheRetry_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveCacheControls().Any()) return;
        var failed = _cacheReports.Values.Concat(_publicReports.Values).SelectMany(x => x.Retry).ToList();
        if (failed.Count > 0) await CacheSongsAsync(failed);
    }
}
