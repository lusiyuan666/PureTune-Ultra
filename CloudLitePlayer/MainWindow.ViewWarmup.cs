using System.Windows;
using System.Windows.Threading;
using CloudLitePlayer.Helpers;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private DispatcherTimer? _viewWarmup;
    private bool _lyricsLayoutReady, _preferencesLayoutReady;

    private bool DeferViewWarmup =>
        _inSizeMove || _isSidebarAnimating || _globalSmoothScrolls.Count != 0 ||
        ImmersiveLyricsLayer.Visibility == Visibility.Visible ||
        ContentSwitchTranslate.Y != 0 ||
        (TrackListView.IsVisible && (HeroInfoTravel.Y != 0 || TracksListTranslate.Y != 0 || LocalListTravel.Y != 0));

    // Realize only the viewport. Do not open the panel, start its animations or query devices/accounts.
    private void QueueViewWarmup()
    {
        if (_settings.UltraLowMemoryMode || _isReallyExiting || PlaybackVisualsSuspended) return;
        if (_lyricsLayoutReady && _preferencesLayoutReady && (_lyricsBound || _lyrics.Count == 0)) return;
        if (_viewWarmup == null)
        {
            _viewWarmup = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
                { Interval = TimeSpan.FromMilliseconds(240) };
            _viewWarmup.Tick += WarmNextView;
        }
        if (!_viewWarmup.IsEnabled) _viewWarmup.Start();
    }

    private void WarmNextView(object? sender, EventArgs e)
    {
        _viewWarmup?.Stop();
        // Only the first idle window is shorter. A busy shell, later track
        // changes and preferences keep the original debounce.
        if (_viewWarmup != null) _viewWarmup.Interval = TimeSpan.FromMilliseconds(730);
        if (_settings.UltraLowMemoryMode || _isReallyExiting || !IsVisible || PlaybackVisualsSuspended ||
            _isLyricsViewOpen || _isSettingsOpen || _isQueueOpen) return;
        if (DeferViewWarmup || SettingsOverlay.Visibility == Visibility.Visible)
        {
            QueueViewWarmup();
            return;
        }
        FrameworkElement layer;
        if (!_lyricsLayoutReady || (!_lyricsBound && _lyrics.Count > 0))
        {
            layer = ImmersiveLyricsLayer;
            _lyricsLayoutReady = true;
            PrepareLyricsAmbientPose();
            if (!_lyricsBound && _lyrics.Count > 0) BindLyricsToVisualTree();
        }
        else if (!_preferencesLayoutReady)
        {
            layer = SettingsOverlay;
            _preferencesLayoutReady = true;
        }
        else return;
        layer.Visibility = Visibility.Hidden;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            // An input event can win the race. Never collapse a newly opened view.
            if (layer.Visibility == Visibility.Hidden)
            {
                // Realize just the window around playback while idle. Opening still
                // resolves the actual cue, including any seek since this one-shot pass.
                if (layer == ImmersiveLyricsLayer && !PlaybackVisualsSuspended && !_isLyricsViewOpen &&
                    _lyricsBound && _lyrics.Count > 0 && !_isReallyExiting)
                {
                    int index = Math.Max(0, FindActiveLyric(LyricPlaybackPosition));
                    if (index < LyricsItemsControl.Items.Count &&
                        _lyricFollow.PlaceInitial(LyricsItemsControl, LyricsScrollViewer, _lyricRows, index) &&
                        LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement row)
                        FindDescendant<KaraokeText>(row)?.Prepare();
                }
                if (layer.Visibility == Visibility.Hidden) layer.Visibility = Visibility.Collapsed;
            }
            QueueViewWarmup();
        }));
    }

    private void FinishLyricsExit(bool leavingBrowse)
    {
        // Reuse just the virtualized viewport we would otherwise discard and
        // rebuild at idle. A manually scrolled viewport is no longer centered
        // on playback, so don't retain it. The next entry always resolves time anew.
        if (leavingBrowse || !FastForeground || PlaybackVisualsSuspended || !IsVisible ||
            _settings.UltraLowMemoryMode || _isReallyExiting ||
            !_lyricsBound || !ReferenceEquals(LyricsItemsControl.ItemsSource, _lyrics))
        {
            DropHiddenLyrics();
            return;
        }
        _lyricFollow.Clear();
        _initialLyricPlacement = true;
        _lyricsLayoutReady = true;
    }

    private void DropHiddenLyrics()
    {
        if (_isLyricsViewOpen || ImmersiveLyricsLayer.Visibility == Visibility.Visible) return;
        DetachLyricRows();
    }

    // Drop WPF rows independently of the timeline used by the desktop overlay.
    private void DetachLyricRows()
    {
        _lyricFollow.Clear();
        if (LyricsItemsControl.ItemsSource != null) LyricsItemsControl.ItemsSource = null;
        _lyricsBound = false;
    }
}
