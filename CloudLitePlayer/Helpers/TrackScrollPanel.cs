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
        if (offset > 0) FinishReveal();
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
        if (offset > 0) FinishReveal();
        if (!settle && ScrollOwner?.TemplatedParent is SongListBox list)
            list.DeferPlaylistWarmup();
        _displayedOffset = settle ? null : offset;
        double translation = _arrangedOffset - offset;
        // Group up to two 53-DIP songs per layout. Apply the new translation
        // and the new row layout together in ArrangeOverride.
        double threshold = PlayerInset > 0 ? Math.Min(106, ViewportHeight * .25) : ViewportHeight * .25;
        if (settle || Math.Abs(translation) >= threshold || !CoversEnteringEdge(translation))
        {
            SetVerticalOffset(offset);
            InvalidateArrange();
        }
        else
            TranslateRows(translation);
    }

    // CacheLength is a request. WPF populates the extra rows at idle, so
    // a quick reversal or a second wheel tick can expose an empty strip
    // even for a small offset. Check the actual layout before translating.
    private bool CoversEnteringEdge(double shift)
    {
        if (shift == 0) return true;
        double edge = (shift > 0 ? 0 : ViewportHeight) - shift;
        var rows = InternalChildren;
        int step = shift > 0 ? 1 : -1;
        for (int i = shift > 0 ? 0 : rows.Count - 1; (uint)i < (uint)rows.Count; i += step)
        {
            if (rows[i] is not ListBoxItem { IsArrangeValid: true, IsVisible: true } row) continue;
            var slot = LayoutInformation.GetLayoutSlot(row);
            if (slot.Top <= edge && edge <= slot.Bottom &&
                ScrollOwner?.TemplatedParent is ListBox list &&
                list.ItemContainerGenerator.ItemFromContainer(row) != DependencyProperty.UnsetValue)
                return true;
        }
        return false;
    }

    // Keep every row the same height. A special margin on the recycled last
    // row changes the estimated extent and WPF reanchors the list mid-scroll.
    // Reserve space in the logical viewport only. Cached rows can still draw
    // beneath the floating player, within the full ScrollContentPresenter clip.
    public double PlayerInset { get; set; }

    // During the transparent lead-in, realize about four rows first, then
    // five per frame. On a tall display, building all the row templates at
    // once otherwise stalls even the title and glass animations. Keep the
    // complete ItemsSource and give scrolling the full viewport immediately.
    private double _revealHeight;
    private long _revealDeadline;
    private TimeSpan _revealTick;

    private void BeginReveal(SongListBox list, double height, long deadline)
    {
        FinishReveal();
        _revealDeadline = deadline;
        if (!IsVisible || _dragging || !double.IsFinite(height) || height < 340 ||
            list.Items.Count < 5 || Environment.TickCount64 >= _revealDeadline) return;

        _revealHeight = Math.Min(176, (height - PlayerInset) * .36);
        _revealTick = TimeSpan.MinValue;
        CompositionTarget.Rendering += RevealMore;
        IsVisibleChanged += RevealVisibilityChanged;
    }

    private void RevealVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => FinishReveal();

    private void RevealMore(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs frame || _revealTick == frame.RenderingTime) return;
        _revealTick = frame.RenderingTime;
        _revealHeight += 260;
        if (_revealHeight + PlayerInset + 174 >= ActualHeight || Environment.TickCount64 >= _revealDeadline)
            FinishReveal();
        else
            InvalidateMeasure();
    }

    internal void FinishReveal()
    {
        if (_revealHeight == 0) return;
        _revealHeight = 0;
        CompositionTarget.Rendering -= RevealMore;
        IsVisibleChanged -= RevealVisibilityChanged;
        InvalidateMeasure();
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        FinishReveal();
        base.OnItemsChanged(sender, args);
    }

    private Size ViewportForLayout(Size size)
    {
        if (PlayerInset > 0 && double.IsFinite(size.Height))
            size.Height -= Math.Min(PlayerInset, size.Height * 0.4);
        if (_revealHeight > 0) size.Height = Math.Min(size.Height, _revealHeight);
        return size;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (PlayerInset > 0 && ScrollOwner?.TemplatedParent is SongListBox list)
        {
            long deadline = list.TakeRevealDeadline();
            if (deadline != 0) BeginReveal(list, availableSize.Height, deadline);
        }
        return base.MeasureOverride(ViewportForLayout(availableSize));
    }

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
