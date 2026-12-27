using System.Collections.ObjectModel;
using System.Windows;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private async void NavCloudDisk_Click(object sender, RoutedEventArgs e)
    {
        if (_activeSource != MusicSource.Netease)
        {
            ShowToast("音乐云盘仅支持网易云音乐账号");
            return;
        }
        if (!_api.CurrentUser.IsLoggedIn)
        {
            ShowToast("请先扫码登录网易云后再查看音乐云盘");
            if (!await ShowLoginOverlayAsync(MusicSource.Netease))
                return;
        }
        await OpenCloudDiskAsync();
    }

    private sealed class CloudView(long revision, CancellationTokenSource lifetime, IAsyncEnumerator<NeteaseApiClient.CloudPage> pages)
    {
        internal readonly long Session = revision;
        internal readonly CancellationTokenSource Lifetime = lifetime;
        internal readonly IAsyncEnumerator<NeteaseApiClient.CloudPage> Pages = pages;
        internal readonly List<TrackItem> Tracks = [];
        internal int InitialLoading;
        internal bool Busy;
        internal bool End;
        internal async Task Stop()
        {
            if (End) return;
            Lifetime.Cancel();
            if (!Busy) await Close();
        }
        internal async Task Close()
        {
            if (End) return;
            End = true;
            try { await Pages.DisposeAsync(); }
            finally { Lifetime.Dispose(); }
        }
    }

    // The text box can be one debounce interval ahead of the visible rows.
    // Append using the filter that produced this view. A pending search will
    // run against the complete source, including any newly arrived songs.
    internal sealed class CloudTrackRows : ObservableCollection<TrackItem>
    {
        private readonly List<TrackItem> _all;
        private readonly List<TrackItem> _visible;
        private readonly string? _keyword;

        internal CloudTrackRows(List<TrackItem> all, List<TrackItem> visible, string? keyword) : base(visible)
        {
            _all = all;
            _visible = visible;
            _keyword = keyword;
        }

        internal bool Appending { get; private set; }

        internal void AppendPage(List<TrackItem> page)
        {
            Appending = true;
            try
            {
                foreach (var track in page)
                {
                    track.Index = _all.Count + 1;
                    _all.Add(track);
                    if (!ReferenceEquals(_visible, _all))
                    {
                        if (!MatchesPlaylistFilter(track, _keyword)) continue;
                        _visible.Add(track);
                    }
                    Add(track);
                }
            }
            finally { Appending = false; }
        }
    }

    private CloudView? _cloudView;
    private CloudTrackRows? _cloudRows;
    private string _viewName = string.Empty;
    private string _activeViewKey
    {
        get => _viewName;
        set
        {
            if (IsPlaylistView && value != _viewName) StopPlaylistSwitch();
            if (_cloudView is { } old)
            {
                _cloudView = null;
                _cloudRows = null;
                _filterCts?.Cancel();
                if (old.InitialLoading != 0)
                {
                    EndLoading(old.InitialLoading);
                    if (_skeletonActive) EndTrackListSkeleton();
                }
                CloudNext.Visibility = Visibility.Collapsed;
                _ = old.Stop();
            }
            if (_viewName == "device_lists") { DeviceBar.Visibility = Visibility.Collapsed; SetPendingDeviceSongs(); }
            _viewName = value;
        }
    }

    private async Task OpenCloudDiskAsync()
    {
        if (!_api.CurrentUser.IsLoggedIn) return;
        if (_activeViewKey != "cloud_disk") PushNavAction(OpenCloudDiskAsync);
        _activeViewKey = "cloud_disk";
        _currentSourcePlaylistId = 0;
        UpdateNavIndicators();
        ShowTrackView("音乐云盘", "正在同步你的网易云音乐云盘…");
        ClearPendingTrackView();
        BeginTrackListSkeleton();
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        var view = _cloudView = new(_api.SessionRevision, lifetime, _api.CloudPagesAsync(lifetime.Token).GetAsyncEnumerator());
        view.InitialLoading = BeginLoading();
        try { await ReadCloudPageAsync(view); }
        finally
        {
            if (view == _cloudView) EndLoading(view.InitialLoading);
            view.InitialLoading = 0;
        }
    }

    private async void LoadNextCloud_Click(object sender, RoutedEventArgs e)
    {
        if (_cloudView is not { } view || view.Busy) return;
        if (view.End) await OpenCloudDiskAsync();
        else await ReadCloudPageAsync(view);
    }

    private async Task ReadCloudPageAsync(CloudView view)
    {
        if (view.Busy || view.End || view != _cloudView) return;
        view.Busy = true;
        CloudNext.IsEnabled = false;
        try
        {
            if (!await view.Pages.MoveNextAsync()) throw new OperationCanceledException();
            if (view != _cloudView || view.Lifetime.IsCancellationRequested) return;
            var page = view.Pages.Current;
            if (page.Tracks.Any(t => t.CloudOwnerId != _api.CurrentUser.UserId)) throw new OperationCanceledException();
            string size = page.Max > 0 ? $" · 已用 {page.Used / 1073741824.0:F2} / {page.Max / 1073741824.0:F0} GB" : "";
            string skipped = page.Skipped > 0 ? $" · 未识别 {page.Skipped} 首" : "";
            int count = view.Tracks.Count + page.Tracks.Count;
            ViewSubtitleText.Text = $"网易云私人音乐云盘 · 已载入 {count} / {page.Total} 首{size}{skipped}";
            SyncLikedFlags(page.Tracks);
            SyncPlayingFlags(page.Tracks);
            if (_cloudRows == null)
            {
                view.Tracks.AddRange(page.Tracks);
                _filterCts?.Cancel(); // ReplaceCurrentTracks applies the latest text immediately.
                ReplaceCurrentTracks(view.Tracks, animateReveal: true);
            }
            else
            {
                // Never rebind or reset the viewport on a subsequent page.
                _cloudRows.AppendPage(page.Tracks);
                ResolveTrackLocator(TracksListBox);
            }
            CloudNext.Content = "下一页";
            CloudNext.Visibility = page.More ? Visibility.Visible : Visibility.Collapsed;
            if (!page.More) await view.Close();
        }
        catch (Exception error)
        {
            if (view == _cloudView && !_isReallyExiting)
            {
                if (_cloudRows == null) ReplaceCurrentTracks(view.Tracks);
                ViewSubtitleText.Text = view.Session != _api.SessionRevision || NeteaseApiClient.LoginFailure(error)
                    ? "请检查网易云登录后刷新云盘" : error is OperationCanceledException
                        ? "读取超时，请重新加载" : "读取失败，已保留本次加载的曲目";
                CloudNext.Visibility = Visibility.Visible;
                CloudNext.Content = "重新加载";
            }
            await view.Close();
        }
        finally
        {
            view.Busy = false;
            if (view != _cloudView) await view.Close();
            else CloudNext.IsEnabled = true;
        }
    }
}
