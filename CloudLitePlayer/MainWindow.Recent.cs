using System.IO;
using System.Net.Http;
using CloudLitePlayer.Services;
using System.Text.Json;
using System.Windows;
using CloudLitePlayer.Models;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private const int HistoryLimit = 100;
    private const string RecentPage = "listening_stats";
    private static string RecentTracksPath => Path.Combine(AppPaths.DataDirectory, "recent_tracks.json");
    private readonly Task<List<TrackItem>> _deviceHistory = Task.Run(ReadDeviceHistory);
    private Task _historyWrite = Task.CompletedTask;
    private int _historyGeneration;
    private CancellationTokenSource? _historyRequest;
    private MusicSource? _historySource;

    // A row can be shared by the queue, a playlist and its virtualized containers.
    // Do not retain selection, imported flags, mutable row indices or account state.
    private static TrackItem HistoryCopy(TrackItem t) => new()
    {
        Source = t.Source, Id = t.Id, CloudSongId = t.CloudSongId, CloudOwnerId = t.CloudOwnerId, ExternalId = t.ExternalId, MediaMid = t.MediaMid,
        Name = t.Name, Artists = t.Artists, PrimaryArtistName = t.PrimaryArtistName,
        PrimaryArtistId = t.PrimaryArtistId, ExternalArtistId = t.ExternalArtistId,
        ArtistList = t.ArtistList.ToList(), AlbumId = t.AlbumId, ExternalAlbumId = t.ExternalAlbumId,
        Album = t.Album, CoverUrl = t.IsLocal ? "" : t.CoverUrl, DurationMs = t.DurationMs,
        Fee = t.Fee, LocalFilePath = t.IsLocal ? t.LocalFilePath : ""
    };

    private static (MusicSource, string) HistoryKey(TrackItem t) =>
        (t.Source, t.IsLocal ? t.LocalFilePath.ToUpperInvariant() :
            t.CloudSongId > 0 ? DevicePlaylistStore.Key(t) : t.Source == MusicSource.QQ && !string.IsNullOrEmpty(t.ExternalId) ? t.ExternalId : t.Id.ToString());

    private static List<TrackItem> ReadDeviceHistory()
    {
        try
        {
            var file = new FileInfo(RecentTracksPath);
            if (!file.Exists || file.Length > 4 * 1024 * 1024) return [];
            var tracks = JsonSerializer.Deserialize<List<TrackItem>>(File.ReadAllBytes(file.FullName)) ?? [];
            return tracks.Where(t => t != null && Enum.IsDefined(t.Source) && !string.IsNullOrWhiteSpace(t.Name)
                    && t.Artists != null && t.Album != null && t.DurationMs >= 0 && t.DurationMs <= TimeSpan.MaxValue.TotalMilliseconds
                    && (t.IsLocal ? !string.IsNullOrWhiteSpace(t.LocalFilePath) :
                        t.Source == MusicSource.QQ ? !string.IsNullOrWhiteSpace(t.ExternalId) : t.Id > 0))
                .DistinctBy(HistoryKey).Take(HistoryLimit).Select(HistoryCopy).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private static void WriteDeviceHistory(TrackItem[] rows)
    {
        var tmp = RecentTracksPath + ".tmp";
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(rows));
            File.Move(tmp, RecentTracksPath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Trace.WriteLine("保存最近播放失败 " + e.GetType().Name);
        }
    }

    private async Task RecordRecentTrackAsync(TrackItem song)
    {
        var tracks = await _deviceHistory;
        var key = HistoryKey(song);
        if (tracks.Count > 0 && HistoryKey(tracks[0]) == key) return; // resume or quality switch
        tracks.RemoveAll(t => HistoryKey(t) == key);
        tracks.Insert(0, HistoryCopy(song));
        if (tracks.Count > HistoryLimit) tracks.RemoveRange(HistoryLimit, tracks.Count - HistoryLimit);
        var snapshot = tracks.ToArray();
        var generation = Interlocked.Increment(ref _historyGeneration);
        _historyWrite = _historyWrite.ContinueWith(_ =>
        {
            // On rapid skips only the newest pending snapshot needs a disk write.
            if (generation == Volatile.Read(ref _historyGeneration)) WriteDeviceHistory(snapshot);
        }, TaskScheduler.Default);
        // Keep the currently browsed list stable. Reopening the tab shows the latest order.
        if (_activeViewKey != RecentPage || _historySource != null || BatchActive) return;
        if (_allTracksInView.Count == 0) DisplayHistory(tracks.Select(HistoryCopy).ToList(), null);
        else ViewSubtitleText.Text = "最近记录已更新 · 点击「本机最近记录」刷新";
    }

    private async void NavStats_Click(object sender, RoutedEventArgs e) => await OpenHistoryAsync(null);

    private async void HistoryTab_Click(object sender, RoutedEventArgs e)
    {
        MusicSource? source = sender == DeviceTab ? null : sender == HistoryQQ ? MusicSource.QQ :
            sender == HistoryNE ? MusicSource.Netease : _historySource ?? _activeSource;
        await OpenHistoryAsync(source);
    }

    private void UpdateHistoryVisibility()
    {
        bool active = _activeViewKey == RecentPage;
        RecentTabs.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (active)
        {
            ViewCategoryBadge.Visibility = Visibility.Collapsed;
            PlaylistFilterPlaceholder.Text = "在最近播放中搜索";
        }
        else _historyRequest?.Cancel();
    }

    private void DisplayHistory(List<TrackItem> rows, MusicSource? source)
    {
        ViewSubtitleText.Text = source.HasValue
            ? $"{PlatformName(source.Value)} · 平台返回 {rows.Count} 首，按最近播放排序"
            : rows.Count == 0 ? "播放歌曲后自动记录，最多保留 100 首" : $"本机最近 {rows.Count} 首 · 含本地音乐";
        ReplaceCurrentTracks(rows);
    }

    private string HistoryOwner(MusicSource source) => source == MusicSource.QQ ? $"q{_qq.AccountId}" : $"n{_api.CurrentUser.UserId}";

    private async Task OpenHistoryAsync(MusicSource? source)
    {
        if (source == MusicSource.Local) source = MusicSource.Netease;
        bool switching = _activeViewKey == RecentPage;
        if (switching)
        {
            EndBatchForNavigation();
            _pendingTrackPosition = null;
            _currentNavAction = () => OpenHistoryAsync(source);
        }
        else PushNavAction(() => OpenHistoryAsync(source));
        _historyRequest?.Cancel();
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        _historyRequest = request;
        var ct = request.Token;
        bool Current() => _activeViewKey == RecentPage && ReferenceEquals(request, _historyRequest);
        try
        {
            SetSidebarDrawerOpen(false);
            _searchCts?.Cancel();
            _activeViewKey = RecentPage;
            _currentSourcePlaylistId = 0;
            _historySource = source;
            DeviceTab.IsChecked = source == null;
            CloudTab.IsChecked = source.HasValue;
            HistoryProviders.Visibility = source.HasValue ? Visibility.Visible : Visibility.Collapsed;
            HistoryQQ.IsChecked = source == MusicSource.QQ;
            HistoryNE.IsChecked = source == MusicSource.Netease;
            if (!switching) ShowTrackView("最近播放", "");
            else if (PlaylistFilterBox.Text.Length != 0)
            {
                _suppressFilterRebuild = true;
                try { PlaylistFilterBox.Text = ""; }
                finally { _suppressFilterRebuild = false; }
            }
            _filterCts?.Cancel();
            UpdateNavIndicators();
            if (source == null)
            {
                var tracks = await _deviceHistory;
                if (Current()) DisplayHistory(tracks.Select(HistoryCopy).ToList(), null);
                return;
            }

            var name = PlatformName(source.Value);
            ClearPendingTrackView();
            ViewSubtitleText.Text = $"正在读取{name}最近播放…";
            bool qq = source == MusicSource.QQ;
            if (!qq && !_api.CurrentUser.IsLoggedIn) await _api.RefreshUserProfileAsync(ct);
            if (!Current()) return;
            if (qq ? !_qq.HasCookie : !_api.CurrentUser.IsLoggedIn) throw new UnauthorizedAccessException();
            var owner = _qq.AccountId;
            var login = _qq.LoginGeneration;
            var revision = _api.SessionRevision;
            var rows = qq ? await _qq.GetRecentSongsAsync(ct) : await _api.GetRecentSongsAsync(ct);
            if (!Current()) return;
            ct.ThrowIfCancellationRequested();
            if (qq ? !_qq.HasCookie || owner != _qq.AccountId || login != _qq.LoginGeneration : revision != _api.SessionRevision)
            {
                ViewSubtitleText.Text = "账号已变化，请重新点击「云端全部」";
                return;
            }
            _settings.RecentSync[HistoryOwner(source.Value)] = DateTime.Now;
            AppSettingsService.SaveAsync(_settings);
            DisplayHistory(rows, source);
        }
        catch (Exception ex)
        {
            if (!Current()) return;
            var name = source.HasValue ? PlatformName(source.Value) : "本机";
            string error = ex switch
            {
                UnauthorizedAccessException => $"请先登录{name}，再点击「云端全部」",
                OperationCanceledException => $"{name}读取超时，点击当前选项重试",
                HttpRequestException => $"{name}连接失败，请检查网络或登录状态后重试",
                _ => $"{name}暂时无法读取，点击当前选项重试"
            };
            var fallback = await _deviceHistory;
            if (!Current()) return;
            string last = source.HasValue && _settings.RecentSync.TryGetValue(HistoryOwner(source.Value), out var when)
                ? $" · 上次成功 {when:MM-dd HH:mm}" : "";
            _historySource = null;
            CloudTab.IsChecked = false;
            DeviceTab.IsChecked = true;
            HistoryProviders.Visibility = Visibility.Collapsed;
            DisplayHistory(fallback.Select(HistoryCopy).ToList(), null);
            ViewSubtitleText.Text = "已显示本机记录 · " + error.Replace("当前选项", "云端全部") + last;
        }
        finally
        {
            if (ReferenceEquals(_historyRequest, request)) _historyRequest = null;
        }
    }
}
