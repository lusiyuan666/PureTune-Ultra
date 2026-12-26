using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Views;

public partial class SongCommentsView : UserControl
{
    private readonly Func<TrackItem, int, CancellationToken, Task<SongCommentPage>> _load;
    private static readonly Brush Selected = new SolidColorBrush(Color.FromArgb(83, 145, 145, 145));
    private readonly Action<ScrollViewer>? _cancelScroll;
    private TrackItem? _song;
    private CancellationTokenSource? _request;
    private SongCommentPage? _first;
    private bool _hot = true;
    private bool _deferred;
    private int _page;

    internal SongCommentsView(Func<TrackItem, int, CancellationToken, Task<SongCommentPage>> load, bool lyrics,
        Action<ScrollViewer>? cancelScroll = null)
    {
        _load = load;
        _cancelScroll = cancelScroll;
        InitializeComponent();
        if (lyrics) SetResourceReference(ForegroundProperty, "LyricInk");
    }

    internal void ChangeSong(TrackItem? song, bool defer)
    {
        if (_song != null && song != null && _song.Source == song.Source && _song.Id == song.Id &&
            _song.ExternalId == song.ExternalId && !_song.IsLocal) return;
        Cancel();
        _song = song;
        _first = null;
        _page = 0;
        _deferred = false;
        HotButton.IsEnabled = LatestButton.IsEnabled = song is { IsLocal: false };
        Heading.Text = "歌曲评论";
        Origin.Text = song?.Source switch
        {
            MusicSource.QQ => "QQ 音乐", MusicSource.Netease => "网易云音乐",
            MusicSource.Local => "本地音乐", _ => ""
        };
        ClearRows();
        if (song == null || song.IsLocal)
        {
            Status(song == null ? "请先选择一首歌曲" : "本地歌曲暂无平台评论");
            return;
        }
        if (defer) { _deferred = true; Status("正在加载评论…"); }
        else ShowPage(0);
    }

    internal void Cancel()
    {
        var pending = _request;
        _request = null;
        pending?.Cancel();
    }

    internal void Suspend()
    {
        if (_request == null) return;
        Cancel();
        _deferred = true;
    }

    internal void Resume()
    {
        if (!_deferred) return;
        _deferred = false;
        ShowPage(_page);
    }

    private ScrollViewer? CommentScroll => Rows.Template?.FindName("CommentScroll", Rows) as ScrollViewer;

    private void ClearRows()
    {
        // Inertia from the previous page must not move a freshly bound one.
        if (CommentScroll is { } scroll)
        {
            _cancelScroll?.Invoke(scroll);
            scroll.ScrollToTop();
        }
        Rows.ItemsSource = null;
        Pager.Visibility = Feedback.Visibility = Retry.Visibility = Visibility.Collapsed;
        HotButton.Background = _hot ? Selected : Brushes.Transparent;
        LatestButton.Background = _hot ? Brushes.Transparent : Selected;
    }

    private void Status(string text, bool retry = false)
    {
        Feedback.Visibility = Visibility.Visible;
        Message.Text = text;
        Retry.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        if (retry && _page > 0) ShowPager(false);
    }

    private void ShowPager(bool more)
    {
        Pager.Visibility = !_hot && (more || _page > 0) ? Visibility.Visible : Visibility.Collapsed;
        PageLabel.Text = $"第 {_page + 1} 页";
        Prev.IsEnabled = _page > 0;
        Next.IsEnabled = more;
    }

    private async void ShowPage(int page)
    {
        if (_song is not { IsLocal: false } song) return;
        Cancel();
        _page = page;
        ClearRows();
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        _request = request;
        try
        {
            var result = page == 0 ? _first : null;
            if (result == null)
            {
                Status("正在加载评论…");
                // Let the glass panel begin its transition before realizing text rows.
                await Task.Delay(140, request.Token);
                result = await _load(song, page, request.Token);
                if (_request != request) return;
                request.Token.ThrowIfCancellationRequested();
                if (page == 0) _first = result;
            }
            if (result.Total > 0) Heading.Text = $"评论 {result.Total:N0}";
            if (_hot && result.Hot.Count == 0 && result.Latest.Count > 0)
            {
                _hot = false;
                ClearRows();
            }
            var rows = _hot ? result.Hot : result.Latest;
            Feedback.Visibility = Visibility.Collapsed;
            if (rows.Count == 0) Status(_hot ? "暂无热门评论" : "暂无最新评论");
            Rows.ItemsSource = rows;
            ShowPager(result.More);
            if (CommentScroll is { } scroll && scroll.VerticalOffset > 0)
            {
                // The pixel panel can re-anchor to an estimated height when a
                // cached tab replaces variable-height replies in the same tick.
                _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
                {
                    if (ReferenceEquals(Rows.ItemsSource, rows) && scroll.VerticalOffset > 0)
                        scroll.ScrollToTop();
                });
            }
        }
        catch (Exception ex)
        {
            if (_request != request) return;
            Status(ex switch
            {
                OperationCanceledException => "加载超时，请稍后重试",
                InvalidDataException => "平台暂未提供这首歌的评论",
                HttpRequestException => "连接评论服务失败，请检查网络",
                _ => "评论暂时无法加载"
            }, true);
        }
        finally { if (_request == request) _request = null; }
    }

    private void Hot_Click(object sender, RoutedEventArgs e)
    {
        if (_hot) return;
        if (_first?.Hot.Count == 0) { _hot = true; Cancel(); ClearRows(); Status("暂无热门评论"); return; }
        _hot = true;
        ShowPage(0);
    }
    private void Latest_Click(object sender, RoutedEventArgs e) { if (_hot) { _hot = false; ShowPage(0); } }
    private void Prev_Click(object sender, RoutedEventArgs e) => ShowPage(_page - 1);
    private void Next_Click(object sender, RoutedEventArgs e) => ShowPage(_page + 1);
    private void Retry_Click(object sender, RoutedEventArgs e) => ShowPage(_page);
}
