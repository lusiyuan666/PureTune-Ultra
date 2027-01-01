using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace CloudLitePlayer.Helpers;

internal sealed class LyricFollowMotion
{
    internal const double FocusHeight = 0.43;
    private const double PositionTolerance = 0.9;
    private static readonly KeySpline Settle = CreateSpline(0.24, 0.04, 0.19);
    internal static readonly KeySpline LineTravel = CreateSpline(0.263, 0.079, 0.188);

    // The departing row starts the wave. Keep the entire visible tail inside
    // the next cue on fast tracks instead of letting several waves pile up.
    internal static (int Duration, int Delay) LineTiming(int relativeRow, double cueMs, double extraMs = 0)
    {
        const int waveMs = 600 + 11 * 50;
        double available = Math.Max(0, cueMs - 20);
        double scale = Math.Min(available / waveMs, 1);
        int duration = Math.Max(1, (int)Math.Round(600 * scale));
        // A wrapped or bilingual cue may travel several times as far. Stretch
        // only the movement into spare time, never the start or the song clock.
        duration += (int)Math.Min(Math.Clamp(extraMs, 0, 300), Math.Max(0, available - waveMs));
        int delay = (int)Math.Round(50 * scale * Math.Clamp(relativeRow + 1, 0, 11));
        return (duration, delay);
    }
    private readonly Dictionary<FrameworkElement, TranslateTransform> _moving = [];
    private FrameworkElement? _anchor;
    private int _anchorIndex = -1;
    private int _corrections;

    // Only a change of focus moves the light between lines. Page entrance
    // and native window motion keep their own, uninterrupted lighting.
    private TranslateTransform? _cueTravel;
    internal double RemainingCueTravel => Math.Abs((_seekMotion ?? _cueTravel)?.Y ?? 0);

    // HDR follows the active row's clock, including its initial
    // stagger. A pending clock has not started yet, a missing one is at rest.
    private AnimationClock? _cueClock;
    internal double CueProgress => _cueClock == null ? 1 : _cueClock.CurrentProgress ?? 0;
    private int _cueHoldMs;
    // The opening keyframe holds the row still. Finish handing off the ink
    // inside that interval, leaving one compositor frame before translation.
    internal float IncomingStandby => _cueClock == null || _cueHoldMs < 20 ? 0 :
        (float)Math.Clamp(1 - (_cueClock.CurrentTime?.TotalMilliseconds ?? 0) / (_cueHoldMs - 10), 0, 1);

    private void AnimateCue(TranslateTransform move, DoubleAnimationBase animation, int holdMs = 0)
    {
        var clock = animation.CreateClock();
        _cueHoldMs = holdMs;
        _cueClock = clock;
        clock.Completed += CueCompleted;
        move.ApplyAnimationClock(TranslateTransform.YProperty, clock);
    }

    private void CueCompleted(object? sender, EventArgs args)
    {
        if (ReferenceEquals(sender, _cueClock)) _cueClock = null;
    }

    // Only a live row can carry its in-flight translation across a close reversal.
    // A seek or a recycled row needs placement before the page becomes visible again.
    internal bool CanContinueAt(ItemsControl items, int index) =>
        (index == _anchorIndex || index == _anchorIndex + 1) && _anchor is { IsVisible: true } &&
        items.ItemContainerGenerator.ContainerFromIndex(_anchorIndex) == _anchor;

    // The pixel extent is an estimate until wrapped translations near a seek have been measured.
    // Correct the layout offset without re-starting the per-line animation or fighting a user scroll.
    internal void CorrectEstimate(ItemsControl items, ScrollViewer viewer)
    {
        if (_corrections <= 0 || _anchor == null || !_anchor.IsVisible ||
            items.ItemContainerGenerator.ContainerFromIndex(_anchorIndex) != _anchor) return;
        _corrections--;
        double y = _anchor.TranslatePoint(new Point(), viewer).Y;
        if (_moving.TryGetValue(_anchor, out var shift) && _anchor.RenderTransform == shift) y -= shift.Y;
        double error = y + _anchor.ActualHeight / 2 - viewer.ViewportHeight * FocusHeight;
        if (Math.Abs(error) > PositionTolerance)
            viewer.ScrollToVerticalOffset(Math.Clamp(viewer.VerticalOffset + error, 0, viewer.ScrollableHeight));
    }

    private static KeySpline CreateSpline(double x1, double y1, double x2)
    {
        var spline = new KeySpline(x1, y1, x2, 1);
        spline.Freeze();
        return spline;
    }

    // Resolve variable row heights before starting an optional entrance at the final scroll offset.
    internal bool PlaceInitial(ItemsControl items, ScrollViewer viewer, VirtualizingStackPanel panel, int index,
        bool entering = false, int fps = 60)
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
                // Let the page start lifting before the lyrics follow it. In the original
                // view this interval varied with layout time. Keep it independent of both
                // preloading and the current cue length. A new cue takes over in Follow.
                if (entering && index > 0 && Math.Abs(delta) < PositionTolerance)
                    AnimateRows(items, viewer, index, panel.VerticalOffset, 470, fps, leadInMs: 42);
                return true;
            }
            panel.SetVerticalOffset(Math.Max(0, panel.VerticalOffset + delta));
            viewer.UpdateLayout();
        }
    }

    internal void Follow(ItemsControl items, ScrollViewer viewer, int index, int maxDurationMs, int fps, double nextCueMs)
    {
        if (viewer.ViewportHeight <= 1 || !viewer.IsVisible ||
            items.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement anchor)
            return;

        double oldOffset = viewer.VerticalOffset;
        double top = anchor.TranslatePoint(new Point(), viewer).Y;
        if (_moving.TryGetValue(anchor, out var previous) && anchor.RenderTransform == previous)
            top -= previous.Y;
        double target = Math.Clamp(oldOffset + top + anchor.ActualHeight / 2 -
            viewer.ViewportHeight * FocusHeight, 0, viewer.ScrollableHeight);
        double delta = target - oldOffset;
        if (Math.Abs(delta) < PositionTolerance && anchor == _anchor) return;

        // Adjacent rows can be taller than the seek cap when phonetics and
        // translations wrap. Preserve their full displacement, including any
        // motion still in progress, so the new first frame matches the last.
        bool adjacent = _anchor != null && Math.Abs(index - _anchorIndex) == 1;
        bool forward = adjacent && index > _anchorIndex && delta > 0 && SystemParameters.ClientAreaAnimation;
        // With layout rounding, WPF scrolls the panel by whole device pixels.
        // Cancel exactly that displacement on the first frame. The spline and
        // glyph positions remain fractional throughout the move.
        if (forward && viewer.UseLayoutRounding)
        {
            double scale = VisualTreeHelper.GetDpi(viewer).DpiScaleY;
            delta = Math.Round(delta * scale) / scale;
        }
        var offsets = new Dictionary<FrameworkElement, double>(_moving.Count);
        double carry = 0;
        foreach (var (row, transform) in _moving)
        {
            // Cleared/recycled containers can reappear at a different index.
            if (row.RenderTransform != transform) continue;
            offsets[row] = transform.Y;
            carry = Math.Max(carry, Math.Abs(transform.Y));
        }
        // A cue can arrive in CompositionTarget.Rendering, between two ticks.
        // Leave the outgoing clocks in place until BeginAnimation replaces them:
        // clearing them first exposes a single frame with every translation at 0.
        if (_seekMotion != null) ClearMotion();
        _cueClock = null;
        _moving.Clear();
        _anchor = anchor;
        _anchorIndex = index;
        _corrections = 6;

        AnimateRows(items, viewer, index, delta, maxDurationMs, fps, adjacent, offsets, carry, pendingScroll: delta,
            waveMs: forward ? nextCueMs : 0);
        _cueTravel = _moving.GetValueOrDefault(anchor);
        foreach (var row in offsets.Keys)
            if (!_moving.ContainsKey(row) && row.RenderTransform is TranslateTransform old)
                old.BeginAnimation(TranslateTransform.YProperty, null);
        viewer.ScrollToVerticalOffset(target);
    }

    private void AnimateRows(ItemsControl items, ScrollViewer viewer, int index, double delta, int maxDurationMs,
        int fps, bool adjacent = false, Dictionary<FrameworkElement, double>? offsets = null,
        double carry = 0, double pendingScroll = 0, int leadInMs = 0, double waveMs = 0)
    {
        // A distant seek still lands near the new cue instead of traversing the song.
        double limit = Math.Min(220, viewer.ViewportHeight * 0.35);
        double shift = adjacent ? delta : Math.Clamp(delta, -limit, limit);
        double margin = Math.Max(limit, Math.Abs(shift) + carry) + 32;
        int direction = delta < 0 ? -1 : 1;

        // Spread tall steps over a few more frames. Base the distance on
        // viewport height so the same verse has the same pace in fullscreen.
        double distance = adjacent ? Math.Abs(delta) / viewer.ViewportHeight : 0;
        // A wrapped original plus its translation can span over a third of
        // the viewport. Keep the same easing and cascade, limiting peak speed
        // only when the gap until the next cue allows it.
        double extra = Math.Clamp((distance - 0.12) * 1100, 0, 300);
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

            // Page entrance and manual navigation have their own timing.
            int lag = Math.Clamp((i - index) * direction, 0, 5);
            var (travel, delay) = waveMs > 0
                ? LineTiming(i - index, waveMs, extra)
                : (durationMs, leadInMs + lag * Math.Min(22, durationMs / 22));
            var move = row.RenderTransform as TranslateTransform;
            if (move == null || move.IsFrozen)
                row.RenderTransform = move = new TranslateTransform();
            var animation = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(start, TimeSpan.Zero));
            if (delay > 0)
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(start, TimeSpan.FromMilliseconds(delay)));
            animation.KeyFrames.Add(new SplineDoubleKeyFrame(0, TimeSpan.FromMilliseconds(travel + delay), waveMs > 0 ? LineTravel : Settle));
            Timeline.SetDesiredFrameRate(animation, fps);
            if (i == index && leadInMs == 0)
            {
                AnimateCue(move, animation, waveMs > 0 ? delay : 0);
            }
            else move.BeginAnimation(TranslateTransform.YProperty, animation);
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
        if (_seekMotion != null)
            offset = Math.Clamp(offset - _seekMotion.Y, 0, viewer.ScrollableHeight);
        else if (_anchor != null && _moving.TryGetValue(_anchor, out var anchorMove) && _anchor.RenderTransform == anchorMove)
            offset = Math.Clamp(offset - anchorMove.Y, 0, viewer.ScrollableHeight);
        Clear();
        if (Math.Abs(offset - viewer.VerticalOffset) > 0.01)
            viewer.ScrollToVerticalOffset(offset);
        return offset;
    }

    private Canvas? _trail;
    private ScrollViewer? _seekViewer;
    private TranslateTransform? _seekMotion;
    private readonly record struct VisibleRow(int Index, double Top, double Height)
    {
        public double Bottom => Top + Height;
    }

    internal bool IsSeekingAnotherRow(int index) => _seekMotion != null && _anchorIndex != index;

    // Measure the two ends only. Long seeks splice the visible rows together
    // instead of realizing every intervening lyric or moving individual rows at different rates.
    internal bool Seek(ItemsControl items, ScrollViewer viewer, VirtualizingStackPanel panel, Canvas trail,
        int index, int maxDurationMs, int fps)
    {
        if (!viewer.IsLoaded || viewer.ViewportHeight <= 1) return false;
        var before = VisibleRows(items, viewer, panel, trail);
        if (!PlaceInitial(items, viewer, panel, index)) return false;
        var after = VisibleRows(items, viewer, panel, trail);
        if (before.Count == 0 || after.Count == 0) return true;

        // Short moves keep the shared line at its current screen position. For
        // long moves, join the visible pages and skip only the offscreen lines.
        double h = viewer.ActualHeight;
        var common = before.FirstOrDefault(row => row.Index == index);
        if (common.Height == 0)
            common = before.FirstOrDefault(row => after.Exists(next => next.Index == row.Index));
        double shift = common.Height > 0
            ? common.Top - after.Find(next => next.Index == common.Index).Top
            : index > before[^1].Index
                ? before[^1].Bottom - after[0].Top
                : before[0].Top - after[^1].Bottom;
        if (Math.Abs(shift) < PositionTolerance) return true;

        // Move the viewport itself. Moving the rows during a long seek feeds
        // their animated positions back into VirtualizingStackPanel anchoring.
        var move = new TranslateTransform();
        _trail = trail;
        _seekViewer = viewer;
        _seekMotion = move;
        viewer.RenderTransform = move;
        trail.Clip = new RectangleGeometry(new Rect(0, shift > 0 ? -shift : h, viewer.ActualWidth, Math.Abs(shift)));
        void AddRow(VisibleRow row, double top)
        {
            var outgoing = new ContentPresenter
            {
                Content = items.Items[row.Index], ContentTemplate = items.ItemTemplate,
                Width = viewer.ActualWidth, Height = row.Height, Tag = row.Index
            };
            Canvas.SetTop(outgoing, top);
            trail.Children.Add(outgoing);
        }
        foreach (var row in before)
        {
            if (shift > 0 ? row.Top >= shift : row.Bottom <= h + shift) continue;
            AddRow(row, row.Top - shift);
        }
        // The viewport clips partial lines. Complete the entering line on the
        // other side of the join so the seam runs between two whole lyrics.
        if (common.Height == 0)
        {
            var edge = shift > 0 ? after[0] : after[^1];
            if (shift > 0 ? edge.Top < 0 : edge.Bottom > h) AddRow(edge, edge.Top);
        }
        trail.RenderTransform = move;
        int duration = Math.Min(maxDurationMs, 190 + (int)(100 * Math.Min(1, Math.Abs(shift) / viewer.ViewportHeight)));
        var scroll = new DoubleAnimation(shift, 0, TimeSpan.FromMilliseconds(duration))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        Timeline.SetDesiredFrameRate(scroll, fps);
        scroll.Completed += (_, _) =>
        {
            if (ReferenceEquals(move, _seekMotion)) ClearMotion();
        };
        AnimateCue(move, scroll);
        return true;
    }

    private static List<VisibleRow> VisibleRows(ItemsControl items, ScrollViewer viewer,
        VirtualizingStackPanel panel, Canvas trail)
    {
        var rows = new List<VisibleRow>();
        double y = viewer.TranslatePoint(new Point(), items).Y;
        void Add(FrameworkElement element, int index, double clipTop, double clipBottom)
        {
            if ((uint)index >= (uint)items.Items.Count || element.ActualHeight <= 0) return;
            double top = element.TranslatePoint(new Point(), items).Y;
            if (top + element.ActualHeight <= Math.Max(0, clipTop) ||
                top >= Math.Min(viewer.ActualHeight, clipBottom)) return;
            if (!rows.Exists(row => row.Index == index))
                rows.Add(new VisibleRow(index, top, element.ActualHeight));
        }
        foreach (FrameworkElement element in panel.Children)
            Add(element, items.ItemContainerGenerator.IndexFromContainer(element), y, y + viewer.ActualHeight);
        if (trail.Clip is RectangleGeometry clip)
            foreach (ContentPresenter copy in trail.Children)
                Add(copy, (int)copy.Tag, y + clip.Rect.Top, y + clip.Rect.Bottom);
        rows.Sort((a, b) => a.Top.CompareTo(b.Top));
        return rows;
    }

    private void ClearMotion()
    {
        _cueClock = null;
        _cueTravel = null;
        if (_seekMotion != null)
        {
            _seekMotion.BeginAnimation(TranslateTransform.YProperty, null);
            _seekViewer!.RenderTransform = Transform.Identity;
            _trail!.Children.Clear();
            _trail.Clip = null;
            _trail.RenderTransform = Transform.Identity;
            _seekMotion = null;
            _seekViewer = null;
            _trail = null;
        }
        foreach (var move in _moving.Values)
            move.BeginAnimation(TranslateTransform.YProperty, null);
        _moving.Clear();
    }

    internal void Clear()
    {
        ClearMotion();
        _anchor = null;
        _anchorIndex = -1;
        _corrections = 0;
    }
}
