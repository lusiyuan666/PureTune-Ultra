using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace CloudLitePlayer.Helpers;

// Keep the native pixel viewport for virtualization, but move the cached rows
// together between layout passes, inside the stationary viewport clip.
public sealed class TrackScrollPanel : VirtualizingStackPanel, IScrollInfo
{
    private readonly TranslateTransform _rows = new();
    private readonly TranslateTransform _thumb = new();
    private Track? _scrollTrack;
    private double? _displayedOffset;
    private double _arrangedOffset;
    internal WheelInputCadence WheelCadence { get; } = new();

    internal double DisplayedOffset => _arrangedOffset - _rows.Y;
    internal void Stop() => Display(DisplayedOffset, settle: true);

    // Thumb tracking uses the same cached row transforms as the wheel.
    // ScrollViewer still owns pointer capture, range, keyboard and accessibility.
    // Publish the pending position to the thumb without moving it a second time.
    private bool _dragging;
    internal void SetThumbTracking(bool active)
    {
        if (_dragging == active) return;
        _dragging = active;
        _thumb.Y = 0;
        if (!active && _displayedOffset is double last)
        {
            Display(last, settle: true);
            ScrollOwner?.InvalidateScrollInfo();
        }
    }

    double IScrollInfo.VerticalOffset => _dragging && _displayedOffset is double y ? y : VerticalOffset;

    void IScrollInfo.SetVerticalOffset(double offset)
    {
        if (!_dragging || !double.IsFinite(offset) || ViewportHeight <= 0)
        {
            _displayedOffset = null;
            SetVerticalOffset(offset);
            return;
        }

        double y = Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        Display(y, settle: false);
        ScrollOwner?.InvalidateScrollInfo();
    }

    protected override void OnVisualChildrenChanged(DependencyObject added, DependencyObject removed)
    {
        base.OnVisualChildrenChanged(added, removed);
        if (added is ListBoxItem row)
            row.RenderTransform = _rows;
    }

    internal void Display(double offset, bool settle)
    {
        if (_scrollTrack?.IsLoaded != true && ScrollOwner is { } owner &&
            owner.Template?.FindName("PART_VerticalScrollBar", owner) is ScrollBar bar &&
            bar.Template?.FindName("PART_Track", bar) is Track { Thumb: { } thumb } track)
        {
            _scrollTrack = track;
            thumb.RenderTransform = _thumb;
        }
        if (!settle && ScrollOwner?.TemplatedParent is SongListBox list)
            list.DeferPlaylistWarmup();
        _displayedOffset = settle ? null : offset;
        double translation = _arrangedOffset - offset;
        // Rebase before the motion can outrun the prefetched rows. Apply the
        // new translation and the new row layout together in ArrangeOverride.
        // Long sweeps otherwise recycle several artwork/text templates in
        // one frame. Rebase about one song at a time on the main list.
        double threshold = PlayerInset > 0 ? Math.Min(60, ViewportHeight * .25) : ViewportHeight * .25;
        if (settle || Math.Abs(translation) >= threshold)
        {
            SetVerticalOffset(offset);
            InvalidateArrange();
        }
        else
            TranslateRows(translation);
    }

    // Keep every row the same height. A special margin on the recycled last
    // row changes the estimated extent and WPF reanchors the list mid-scroll.
    // Reserve space in the logical viewport only. Cached rows can still draw
    // beneath the floating player, within the full ScrollContentPresenter clip.
    public double PlayerInset { get; set; }

    private Size ViewportForLayout(Size size)
    {
        if (PlayerInset > 0 && double.IsFinite(size.Height))
            size.Height -= Math.Min(PlayerInset, size.Height * 0.4);
        return size;
    }

    protected override Size MeasureOverride(Size availableSize) =>
        base.MeasureOverride(ViewportForLayout(availableSize));

    protected override Size ArrangeOverride(Size size)
    {
        var arranged = base.ArrangeOverride(ViewportForLayout(size));
        _arrangedOffset = VerticalOffset;
        TranslateRows(_displayedOffset is double offset ? _arrangedOffset - offset : 0);
        return PlayerInset > 0 ? size : arranged;
    }

    private void TranslateRows(double translation)
    {
        _rows.Y = translation;
        if (!_dragging && _scrollTrack is { Thumb: { } thumb } track && track.Maximum > track.Minimum)
        {
            double travel = track.ActualHeight - thumb.ActualHeight;
            _thumb.Y = -translation * travel / (track.Maximum - track.Minimum);
        }
        else
            _thumb.Y = 0;
    }
}
