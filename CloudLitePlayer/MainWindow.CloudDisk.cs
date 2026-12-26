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

    private CloudView? _cloudView;
    private ObservableCollection<TrackItem>? _cloudRows;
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
        BeginTrackListSkeleton();
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        var view = _cloudView = new(_api.SessionRevision, lifetime, _api.CloudPagesAsync(lifetime.Token).GetAsyncEnumerator());
        int loadingGen = BeginLoading();
        try { await ReadCloudPageAsync(view); }
        finally { EndLoading(loadingGen); }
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
            if (_cloudRows == null || !string.IsNullOrWhiteSpace(PlaylistFilterBox.Text))
            {
                view.Tracks.AddRange(page.Tracks);
                ReplaceCurrentTracks(view.Tracks, animateReveal: _cloudRows == null);
            }
            else
            {
                // Keep the existing viewport, row containers and scroll thumb when appending.
                foreach (var t in page.Tracks) { view.Tracks.Add(t); _cloudRows.Add(t); }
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
