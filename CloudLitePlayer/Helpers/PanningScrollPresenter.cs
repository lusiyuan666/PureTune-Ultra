using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace CloudLitePlayer.Helpers;

// Arrange a non-virtualized page at full height and pan it inside a fixed viewport.
public sealed class PanningScrollPresenter : Decorator, IScrollInfo
{
    private readonly TranslateTransform _pan = new();
    internal WheelInputCadence WheelCadence { get; } = new();
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public ScrollViewer? ScrollOwner { get; set; }
    public double VerticalOffset => -_pan.Y;
    public double HorizontalOffset => 0;
    public double ViewportHeight { get; private set; }
    public double ViewportWidth { get; private set; }
    public double ExtentHeight { get; private set; }
    public double ExtentWidth => ViewportWidth;

    protected override Size MeasureOverride(Size constraint)
    {
        Child?.Measure(new Size(constraint.Width, double.PositiveInfinity));
        var desired = Child?.DesiredSize ?? default;
        return new Size(Math.Min(desired.Width, constraint.Width), Math.Min(desired.Height, constraint.Height));
    }

    protected override Size ArrangeOverride(Size viewport)
    {
        double extent = Math.Max(viewport.Height, Child?.DesiredSize.Height ?? 0);
        if (Child is { } body)
        {
            if (body.RenderTransform != _pan) body.RenderTransform = _pan;
            body.Arrange(new Rect(0, 0, viewport.Width, extent));
        }
        if (viewport.Height != ViewportHeight || viewport.Width != ViewportWidth || extent != ExtentHeight)
        {
            ViewportWidth = viewport.Width;
            ViewportHeight = viewport.Height;
            ExtentHeight = extent;
            _pan.Y = -Math.Clamp(VerticalOffset, 0, ExtentHeight - ViewportHeight);
            ScrollOwner?.InvalidateScrollInfo();
        }
        return viewport;
    }

    private ScrollBar? _deferredBar;

    // A hidden settings thumb has no per-frame work. Pan the content directly,
    // then publish the last offset before the user sees or grabs the thumb.
    internal void PanWheel(double offset, bool finished)
    {
        if (!finished && _deferredBar == null && ScrollOwner is { } owner &&
            owner.Template?.FindName("PART_VerticalScrollBar", owner) is ScrollBar bar &&
            !bar.IsMouseOver && !bar.IsMouseCaptureWithin)
        {
            _deferredBar = bar;
            bar.MouseEnter += OnBarEnter;
        }
        if (finished || _deferredBar == null)
            SetVerticalOffset(offset);
        else
            _pan.Y = -Math.Clamp(offset, 0, ExtentHeight - ViewportHeight);
    }

    private void OnBarEnter(object sender, System.Windows.Input.MouseEventArgs e) => CommitWheel();

    internal void CommitWheel()
    {
        if (_deferredBar == null) return;
        _deferredBar.MouseEnter -= OnBarEnter;
        _deferredBar = null;
        ScrollOwner?.InvalidateScrollInfo();
    }

    public void SetVerticalOffset(double offset)
    {
        CommitWheel();
        if (double.IsNaN(offset)) throw new ArgumentOutOfRangeException(nameof(offset));
        double next = Math.Clamp(offset, 0, ExtentHeight - ViewportHeight);
        if (next == VerticalOffset) return;
        _pan.Y = -next;
        ScrollOwner?.InvalidateScrollInfo();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (rectangle.IsEmpty || !IsAncestorOf(visual)) return Rect.Empty;
        var bounds = visual.TransformToAncestor(this).TransformBounds(rectangle);
        double old = VerticalOffset;
        bool above = bounds.Top < 0, below = bounds.Bottom > ViewportHeight;
        if (above != below)
        {
            bool alignTop = above == (bounds.Height <= ViewportHeight);
            SetVerticalOffset(old + (alignTop ? bounds.Top : bounds.Bottom - ViewportHeight));
        }
        bounds.Offset(0, old - VerticalOffset);
        bounds.Intersect(new Rect(0, 0, ViewportWidth, ViewportHeight));
        return bounds;
    }

    private double WheelDistance => SystemParameters.WheelScrollLines < 0
        ? ViewportHeight : 16 * SystemParameters.WheelScrollLines;
    public void LineUp() => SetVerticalOffset(VerticalOffset - 16);
    public void LineDown() => SetVerticalOffset(VerticalOffset + 16);
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - WheelDistance);
    public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + WheelDistance);

    // Nested controls handle horizontal scrolling.
    public void SetHorizontalOffset(double offset) { }
    public void LineLeft() { }
    public void LineRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
}
