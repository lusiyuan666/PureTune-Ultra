using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // Both panels reuse the existing glass surfaces and open/close clocks. Only create
    // the comment view on demand, and keep its text during the closing transition.
    private SongCommentsView? MainComments => MainCommentsHost.Content as SongCommentsView;
    private SongCommentsView? CoverComments => CoverCommentsHost.Content as SongCommentsView;
    private SongCommentsView? VisibleComments => _coverQueueOpen ? CoverComments : _isQueueOpen ? MainComments : null;
    private TrackItem? CommentTrack => _pendingResumeTrack ?? _player.CurrentTrack;

    private void MiniComments_Click(object sender, RoutedEventArgs e)
    {
        ClosePlayerFlyouts();
        SetQueueOpen(!_isQueueOpen || MainComments == null, comments: true);
    }

    private void CoverComments_Click(object sender, RoutedEventArgs e) =>
        SetCoverQueue(!_coverQueueOpen || CoverComments == null, animate: true, comments: true);

    private void CloseCoverPanel_Click(object sender, RoutedEventArgs e) =>
        SetCoverQueue(false, animate: true);

    private void SetMainPanelMode(bool comments)
    {
        MainComments?.Cancel();
        QueueContent.Visibility = comments ? Visibility.Collapsed : Visibility.Visible;
        MainCommentsPanel.Visibility = comments ? Visibility.Visible : Visibility.Collapsed;
        MainCommentsHost.Content = comments ? new SongCommentsView(new SongComments(_qq).ReadAsync, false, CancelWheelScroll) : null;
        if (comments) SyncComments(CommentTrack);
    }

    private void SetCoverPanelMode(bool comments)
    {
        CoverComments?.Cancel();
        CoverQueueContent.Visibility = comments ? Visibility.Collapsed : Visibility.Visible;
        CoverCommentsHost.Visibility = comments ? Visibility.Visible : Visibility.Collapsed;
        CoverCommentsHost.Content = comments ? new SongCommentsView(new SongComments(_qq).ReadAsync, true, CancelWheelScroll) : null;
        CoverCommentsButton.SetResourceReference(ForegroundProperty, comments ? "LyricAccent" : "LyricInk");
        CoverCommentsButton.ToolTip = comments ? "收起歌曲评论" : "展开歌曲评论";
        CoverQueueButton.Background = _coverQueueOpen && !comments ? BrushGlassPillOnBg : Brushes.Transparent;
        CoverQueueButton.ToolTip = _coverQueueOpen && !comments ? "收起播放列表" : "展开播放列表";
        string close = comments ? "收起歌曲评论" : "收起播放列表";
        CoverPanelClose.ToolTip = close;
        System.Windows.Automation.AutomationProperties.SetName(CoverPanelClose, close);
        BigCoverContainer.ToolTip = _coverQueueOpen ? close : "点击放大居中封面 / 切换歌词显示";
        if (!comments) return;
        CoverQueueList.ItemsSource = null;
        SyncComments(CommentTrack);
    }

    private void SyncComments(TrackItem? song)
    {
        if (VisibleComments is not { } view) return;
        if (_coverQueueOpen) CoverQueueArtist.Text = song?.Artists ?? "";
        else
        {
            CommentSongName.Text = song?.Name ?? "歌曲评论";
            CommentSongArtist.Text = song?.Artists ?? "";
        }
        view.ChangeSong(song, PlaybackVisualsSuspended);
    }
}
