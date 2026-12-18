using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace CloudLitePlayer.Helpers;

internal sealed class LyricFollowMotion
{
    internal const double FocusHeight = 0.43;
    private const double PositionTolerance = 0.9;
    private static readonly KeySpline Settle = CreateSpline();
    private readonly Dictionary<FrameworkElement, TranslateTransform> _moving = [];
    private FrameworkElement? _anchor;
    private int _anchorIndex = -1;
    private int _corrections;

    // The pixel extent is an estimate until wrapped translations near a seek have been measured.
    // Correct the layout offset without re-starting the per-line animation or fighting a user scroll.
    internal void CorrectEstimate(ItemsControl items, ScrollViewer viewer)
    {
        if (_corrections <= 0 || _anchor == null || !_anchor.IsVisible ||
            items.ItemContainerGenerator.ContainerFromIndex(_anchorIndex) != _anchor) return;
        _corrections--;
        double y = _anchor.TranslatePoint(new Point(), viewer).Y;
        if (_moving.TryGetValue(_anchor, out var shift)) y -= shift.Y;
        double error = y + _anchor.ActualHeight / 2 - viewer.ViewportHeight * FocusHeight;
        if (Math.Abs(error) > PositionTolerance)
            viewer.ScrollToVerticalOffset(Math.Clamp(viewer.VerticalOffset + error, 0, viewer.ScrollableHeight));
    }

    private static KeySpline CreateSpline()
    {
        var spline = new KeySpline(0.24, 0.04, 0.19, 1);
        spline.Freeze();
        return spline;
    }

    // Resolve variable row heights before starting an optional entrance at the final scroll offset.
    internal bool PlaceInitial(ItemsControl items, ScrollViewer viewer, VirtualizingStackPanel panel, int index,
        int entranceMs = 0, int fps = 60)
    {
        Clear();
        viewer.UpdateLayout();
        if (panel.ViewportHeight <= 1) return false;
        if (items.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement { ActualHeight: > 0 })
        {
            panel.BringIndexIntoViewPublic(index);
            viewer.UpdateLayout();
        }

        // The panel's pixel offset is current after layout. ScrollViewer can still report
        // the previous offset while wrapped/translated rows replace estimated heights.
        const int maxAdjustments = 3;
        for (int pass = 0; ; pass++)
        {
            if (items.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement { ActualHeight: > 0 } row)
                return false;
            double delta = row.TranslatePoint(new Point(), viewer).Y + row.ActualHeight / 2 -
                panel.ViewportHeight * FocusHeight;
            if (Math.Abs(delta) < PositionTolerance || pass == maxAdjustments)
            {
                _anchor = row;
                _anchorIndex = index;
                _corrections = 6;
                // The scroll position is final before the first visible frame. Only the
                // rows move, using the same short stagger as a non-adjacent lyric cue.
                if (entranceMs > 0 && index > 0 && Math.Abs(delta) < PositionTolerance)
                    AnimateRows(items, viewer, index, panel.VerticalOffset, entranceMs, fps);
                return true;
            }
            panel.SetVerticalOffset(Math.Max(0, panel.VerticalOffset + delta));
            viewer.UpdateLayout();
        }
    }

    internal void Follow(ItemsControl items, ScrollViewer viewer, int index, int maxDurationMs, int fps)
    {
        if (viewer.ViewportHeight <= 1 || !viewer.IsVisible ||
            items.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement anchor)
            return;

        double oldOffset = viewer.VerticalOffset;
        double top = anchor.TranslatePoint(new Point(), viewer).Y;
        if (_moving.TryGetValue(anchor, out var previous))
            top -= previous.Y;
        double target = Math.Clamp(oldOffset + top + anchor.ActualHeight / 2 -
            viewer.ViewportHeight * FocusHeight, 0, viewer.ScrollableHeight);
        double delta = target - oldOffset;
        if (Math.Abs(delta) < PositionTolerance && anchor == _anchor) return;

        // Adjacent rows can be taller than the seek cap when phonetics and
        // translations wrap. Preserve their full displacement, including any
        // motion still in progress, so the new first frame matches the last.
        bool adjacent = _anchor != null && Math.Abs(index - _anchorIndex) == 1;
        var offsets = new Dictionary<FrameworkElement, double>(_moving.Count);
        double carry = 0;
        foreach (var (row, transform) in _moving)
        {
            offsets[row] = transform.Y;
            carry = Math.Max(carry, Math.Abs(transform.Y));
        }
        Clear();
        _anchor = anchor;
        _anchorIndex = index;
        _corrections = 6;

        AnimateRows(items, viewer, index, delta, maxDurationMs, fps, adjacent, offsets, carry, pendingScroll: delta);
        viewer.ScrollToVerticalOffset(target);
    }

    private void AnimateRows(ItemsControl items, ScrollViewer viewer, int index, double delta, int maxDurationMs,
        int fps, bool adjacent = false, Dictionary<FrameworkElement, double>? offsets = null,
        double carry = 0, double pendingScroll = 0)
    {
        // A distant seek still lands near the new cue instead of traversing the song.
        double limit = Math.Min(220, viewer.ViewportHeight * 0.35);
        double shift = adjacent ? delta : Math.Clamp(delta, -limit, limit);
        double margin = Math.Max(limit, Math.Abs(shift) + carry) + 32;
        int direction = delta < 0 ? -1 : 1;

        // Spread tall steps over a few more frames. Base the distance on
        // viewport height so the same verse has the same pace in fullscreen.
        double distance = adjacent ? Math.Abs(delta) / viewer.ViewportHeight : 0;
        double extra = Math.Clamp((distance - 0.12) * 1100, 0, 150);
        int durationMs = Math.Min(maxDurationMs, 470 + (int)Math.Round(extra));

        bool AnimateRow(int i)
        {
            if (items.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement row)
                return false;
            double finalTop = row.TranslatePoint(new Point(), viewer).Y - pendingScroll;
            if (finalTop > viewer.ViewportHeight + margin || finalTop + row.ActualHeight < -margin)
                return false;
            double start = shift + (offsets?.GetValueOrDefault(row) ?? 0);
            if (!adjacent) start = Math.Clamp(start, -limit, limit);
            if (Math.Abs(start) < 0.25) return true;

            // The focus line leads; upcoming rows follow in reading order.
            int lag = Math.Clamp((i - index) * direction, 0, 5);
            int delay = lag * Math.Min(22, durationMs / 22);
            var move = row.RenderTransform as TranslateTransform;
            if (move == null || move.IsFrozen)
                row.RenderTransform = move = new TranslateTransform();
            var animation = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(start, TimeSpan.Zero));
            if (delay > 0)
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(start, TimeSpan.FromMilliseconds(delay)));
            animation.KeyFrames.Add(new SplineDoubleKeyFrame(0, TimeSpan.FromMilliseconds(durationMs + delay), Settle));
            Timeline.SetDesiredFrameRate(animation, fps);
            move.BeginAnimation(TranslateTransform.YProperty, animation);
            _moving.Add(row, move);
            return true;
        }

        for (int i = index; i < items.Items.Count; i++)
        {
            if (!AnimateRow(i)) break;
        }
        for (int i = index - 1; i >= 0; i--)
        {
            if (!AnimateRow(i)) break;
        }
    }

    internal double Interrupt(ScrollViewer viewer)
    {
        double offset = viewer.VerticalOffset;
        if (_anchor != null && _moving.TryGetValue(_anchor, out var anchorMove))
            offset = Math.Clamp(offset - anchorMove.Y, 0, viewer.ScrollableHeight);
        Clear();
        if (Math.Abs(offset - viewer.VerticalOffset) > 0.01)
            viewer.ScrollToVerticalOffset(offset);
        return offset;
    }

    internal void Clear()
    {
        foreach (var move in _moving.Values)
            move.BeginAnimation(TranslateTransform.YProperty, null);
        _moving.Clear();
        _anchor = null;
        _anchorIndex = -1;
    }
}
