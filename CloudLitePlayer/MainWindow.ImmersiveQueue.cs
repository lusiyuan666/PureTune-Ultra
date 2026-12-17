using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private bool _coverQueueOpen;
    private int _coverQueueGeneration;
    private CacheMode? _leftColumnCache;

    private void CoverQueue_Click(object sender, RoutedEventArgs e) =>
        SetCoverQueue(!_coverQueueOpen || CoverComments != null, animate: true);

    private void SetCoverQueue(bool open, bool animate, bool comments = false)
    {
        if (_coverQueueOpen == open)
        {
            if (open && comments != (CoverComments != null))
            {
                EndBatchForNavigation();
                SetCoverPanelMode(comments);
                RefreshCoverQueue(queueChanged: true);
            }
            return;
        }
        EndBatchForNavigation();
        _coverQueueOpen = open;
        int generation = ++_coverQueueGeneration;
        if (open)
        {
            if (_isCoverFocusMode) SetCoverFocusMode(false, animate);
            SetImmersiveIdleState(false);
            _idleHideTimer.Stop();
            if (ImmersiveLeftColumn.CacheMode != null)
                _leftColumnCache = ImmersiveLeftColumn.CacheMode;
            ImmersiveLeftColumn.CacheMode = null;
            SetCoverPanelMode(comments);
            CoverQueuePanel.Visibility = Visibility.Visible;
            RefreshCoverQueue(queueChanged: true);
        }
        ImmersiveTrackInfoPanel.IsHitTestVisible = !open;
        Tween(ImmersiveTrackInfoPanel, OpacityProperty, open ? 0 : 1);
        CoverQueuePanel.IsHitTestVisible = open;
        if (!open)
        {
            CoverComments?.Cancel();
            CoverQueueButton.Background = CoverCommentsButton.Background = Brushes.Transparent;
        }
        SyncCoverQueueSize();
        Tween(CoverQueueScale, ScaleTransform.ScaleXProperty, open ? 0.19 : 1);
        Tween(CoverQueueScale, ScaleTransform.ScaleYProperty, open ? 0.19 : 1);
        Tween(CoverQueueOffset, TranslateTransform.XProperty, open ? 13 : 0);
        Tween(CoverQueueOffset, TranslateTransform.YProperty, open ? 12 : 0);
        Tween(CoverQueueSlide, TranslateTransform.YProperty, open ? 0 : 15);
        Tween(CoverQueuePanel, OpacityProperty, open ? 1 : 0, () =>
        {
            if (generation != _coverQueueGeneration || _coverQueueOpen) return;
            CoverQueuePanel.Visibility = Visibility.Collapsed;
            SetCoverPanelMode(false);
            CoverQueueList.ItemsSource = null;
            ImmersiveLeftColumn.CacheMode = _leftColumnCache;
            _leftColumnCache = null;
        });
        if (!open && _isLyricsViewOpen) SyncImmersiveAutoHideTimer();

        void Tween(DependencyObject target, DependencyProperty property, double value, Action? completed = null)
        {
            double from = (double)target.GetValue(property);
            target.SetValue(property, value);
            DoubleAnimation? move = null;
            if (animate)
            {
                move = new DoubleAnimation(from, value, TimeSpan.FromMilliseconds(open ? 360 : 290))
                { EasingFunction = SharedEaseOutCubic, FillBehavior = FillBehavior.Stop };
                Timeline.SetDesiredFrameRate(move, EffectiveAnimationFps);
                if (completed != null) move.Completed += (_, _) => completed();
            }
            if (target is Animatable transform) transform.BeginAnimation(property, move);
            else ((UIElement)target).BeginAnimation(property, move);
            if (!animate) completed?.Invoke();
        }
    }

    private void SyncCoverQueueSize()
    {
        double size = BigCoverContainer.Width;
        // The queue borrows the space normally occupied by the track credits.
        double extension = Math.Max(0, ImmersiveControlsPanel.Margin.Top + ImmersiveTrackInfoPanel.ActualHeight - 2);
        CoverQueuePanel.Margin = new Thickness(0, 0, 0, -extension);
        CoverQueueClip.Rect = new Rect(0, 0, size, size + extension);
        CoverQueueHeaderRow.Height = new GridLength(size * 0.19);
        CoverQueueCoverColumn.Width = new GridLength(size * 0.19);
    }

    private void RefreshCoverQueue(bool queueChanged = false)
    {
        if (!_coverQueueOpen || CoverComments != null) return;
        var current = _player.CurrentTrack;
        bool scrollToCurrent = !ReferenceEquals(CoverQueueList.SelectedItem, current)
            || !ReferenceEquals(CoverQueueList.ItemsSource, _player.Queue);
        if (!ReferenceEquals(CoverQueueList.ItemsSource, _player.Queue))
            CoverQueueList.ItemsSource = _player.Queue;
        else if (queueChanged) CoverQueueList.Items.Refresh();
        CoverClearButton.IsEnabled = _player.Queue.Count > 0;
        CoverQueueCount.Text = $"{_player.Queue.Count} 首";
        CoverQueueEmpty.Visibility = _player.Queue.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CoverQueueArtist.Text = current?.Artists ?? "";
        CoverQueueList.SelectedItem = current;
        if (current == null || !scrollToCurrent || _batchHost == CoverQueueList) return;
        if (FindDescendant<ScrollViewer>(CoverQueueList) is { } scroll) CancelWheelScroll(scroll);
        CoverQueueList.ScrollIntoView(current);
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (!_coverQueueOpen || _batchHost == CoverQueueList || !ReferenceEquals(current, _player.CurrentTrack)) return;
            var viewer = FindDescendant<ScrollViewer>(CoverQueueList);
            if (viewer != null && CoverQueueList.ItemContainerGenerator.ContainerFromItem(current) is FrameworkElement row)
                viewer.ScrollToVerticalOffset(viewer.VerticalOffset + row.TranslatePoint(new Point(), viewer).Y);
        });
    }

    private async void CoverQueueTrack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TrackItem track }) return;
        if (!ReferenceEquals(_player.CurrentTrack, track)) await PlayTrackAsync(track);
        else if (!_player.IsPlaying) PlayPauseBtn_Click(sender, e);
    }

    private void SyncExclusiveButtons()
    {
        bool exclusive = _player.ExclusiveRequested;
        if (_isSettingsOpen && !_switchingDevice) OutputStatus.Text = _player.OutputDescription;
        bool active = exclusive && _player.IsPlaying && _player.ExclusiveActive;
        SetExclusiveGlyph(MiniExclusiveButtonGlyph, false, exclusive, active);
        SetExclusiveGlyph(MenuExclusiveButtonGlyph, false, exclusive, active);
        SetExclusiveGlyph(LyricsExclusiveButtonGlyph, true, exclusive, active);
        foreach (var button in new ButtonBase[] { MiniExclusiveButton, MenuExclusiveButton, LyricsExclusiveButton })
        {
            button.ToolTipOpening -= ShowOutputFormat;
            button.ToolTipOpening += ShowOutputFormat;
            button.ToolTip = _player.OutputDescription;
            System.Windows.Automation.AutomationProperties.SetName(button, exclusive ? "关闭声音独占" : "开启声音独占");
        }
    }

    private void ShowOutputFormat(object sender, ToolTipEventArgs e)
    {
        if (sender is ButtonBase button)
            button.ToolTip = _player.OutputDescription + "\n" + (_player.ExclusiveRequested
                ? "暂停时释放设备，继续播放时重新申请独占。点击切换到系统共享" : "点击开启 WASAPI 独占，其他应用正在播放时会保留共享模式");
    }

    private async void ExclusiveOutput_Click(object sender, RoutedEventArgs e)
    {
        if (!MenuExclusiveButton.IsEnabled || _switchingDevice) { SyncExclusiveButtons(); return; }
        bool enable = !_player.ExclusiveRequested;
        MiniExclusiveButton.IsEnabled = MenuExclusiveButton.IsEnabled = LyricsExclusiveButton.IsEnabled = false;
        try
        {
            string error = await Task.Run(() => _player.SetExclusive(enable, out var reason) ? "" : reason);
            _settings.ExclusiveOutput = _player.ExclusiveRequested;
            AppSettingsService.SaveAsync(_settings);
            if (sender is FrameworkElement anchor)
                ShowAudioHint(anchor, error.Length > 0 ? $"独占切换失败 · {error}"
                    : !_player.ExclusiveRequested ? "已关闭独占 · 共享输出"
                    : _player.IsPlaying && _player.ExclusiveActive ? "已开启声音独占"
                    : _player.IsPlaying ? "独占待用 · 当前为共享输出" : "独占待机 · 播放时启用");
        }
        finally
        {
            SyncExclusiveButtons();
            MiniExclusiveButton.IsEnabled = MenuExclusiveButton.IsEnabled = LyricsExclusiveButton.IsEnabled = true;
        }
    }
}
