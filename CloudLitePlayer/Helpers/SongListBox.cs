using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace CloudLitePlayer.Helpers;

public sealed class SongListBox : ListBox
{
    // A source reset discards WPF's normal scrolling recycle queue. During the
    // old playlist's synchronous detach, retain only a bounded set of generated
    // containers for the next layout. The items themselves are still removed.
    private Stack<ListBoxItem>? _playlistRows;
    private bool _detachingPlaylist;
    private DispatcherTimer? _playlistWarmup;
    private VirtualizationCacheLength _usualCache;

    internal void PreparePlaylistSwitch()
    {
        FinishPlaylistSwitch();
        _playlistRows = new();
        _detachingPlaylist = true;
        try { ItemsSource = null; }
        finally { _detachingPlaylist = false; }

        // Keep the viewport and the rows under the floating player ready.
        // Grow the remaining offscreen cache in small idle slices, outside
        // the title/row handoff. Never wait for disk/network to release rows.
        _usualCache = VirtualizingPanel.GetCacheLength(this);
        VirtualizingPanel.SetCacheLength(this, new VirtualizationCacheLength(
            Math.Min(.5, _usualCache.CacheBeforeViewport), Math.Min(1, _usualCache.CacheAfterViewport)));
        _playlistWarmup = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(80)
        };
        _playlistWarmup.Tick += WarmPlaylistRows;
        _playlistWarmup.Start();
    }

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        base.ClearContainerForItemOverride(element, item);
        if (_detachingPlaylist && _playlistRows is { Count: < 48 } rows &&
            element is ListBoxItem { IsSelected: false, IsKeyboardFocusWithin: false, IsMouseCaptureWithin: false } row &&
            !ReferenceEquals(element, item))
            rows.Push(row);
    }

    protected override DependencyObject GetContainerForItemOverride()
    {
        if (!_detachingPlaylist && _playlistRows is { } rows)
        {
            while (rows.TryPop(out var row))
            {
                if (VisualTreeHelper.GetParent(row) == null && row.Parent == null &&
                    !row.IsSelected && !row.IsKeyboardFocusWithin && !row.IsMouseCaptureWithin)
                    return row;
            }
        }
        return base.GetContainerForItemOverride();
    }

    // Let wheel/drag finish before growing the cache. Updating a deadline
    // avoids restarting a dispatcher timer every frame.
    private long _deferWarmupUntil;

    internal void DeferPlaylistWarmup()
    {
        if (_playlistWarmup != null) _deferWarmupUntil = Environment.TickCount64 + 70;
    }

    private void WarmPlaylistRows(object? sender, EventArgs e)
    {
        if (sender != _playlistWarmup || _playlistWarmup == null) return;
        if (IsVisible && Items.Count > 0 && Environment.TickCount64 < _deferWarmupUntil)
            return;
        var current = VirtualizingPanel.GetCacheLength(this);
        double before = Math.Min(current.CacheBeforeViewport + .25, _usualCache.CacheBeforeViewport);
        double after = Math.Min(current.CacheAfterViewport + .25, _usualCache.CacheAfterViewport);
        var next = new VirtualizationCacheLength(before, after);
        if (!IsVisible || Items.Count == 0 || next == _usualCache)
        {
            FinishPlaylistSwitch();
            return;
        }
        _playlistWarmup.Interval = TimeSpan.FromMilliseconds(22);
        VirtualizingPanel.SetCacheLength(this, next);
    }

    internal void FinishPlaylistSwitch()
    {
        _deferWarmupUntil = 0;
        _playlistRows = null;
        if (_playlistWarmup == null) return;
        _playlistWarmup.Stop();
        _playlistWarmup.Tick -= WarmPlaylistRows;
        _playlistWarmup = null;
        VirtualizingPanel.SetCacheLength(this, _usualCache);
    }

    public static readonly DependencyProperty BatchActiveProperty = DependencyProperty.RegisterAttached(
        "BatchActive", typeof(bool), typeof(SongListBox),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetBatchActive(DependencyObject element) => (bool)element.GetValue(BatchActiveProperty);
    public static void SetBatchActive(DependencyObject element, bool value) => element.SetValue(BatchActiveProperty, value);

    public static readonly DependencyProperty IsLikedSongsViewProperty =
        DependencyProperty.Register(nameof(IsLikedSongsView), typeof(bool), typeof(SongListBox));

    public bool IsLikedSongsView
    {
        get => (bool)GetValue(IsLikedSongsViewProperty);
        set => SetValue(IsLikedSongsViewProperty, value);
    }
}
