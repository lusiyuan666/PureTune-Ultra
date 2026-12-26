using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CloudLitePlayer.Helpers;

/// <summary>Use as many columns as fit near the preferred cover size, keeping the final row left aligned.</summary>
public sealed class ArtistAlbumsPanel : Panel
{
    private const double PreferredSide = 148, Gap = 16;
    private double _rowHeight;

    private readonly struct Columns(double width, double scale)
    {
        public int Count { get; } = Math.Max(1, (int)Math.Round((width + Gap) / (PreferredSide + Gap), MidpointRounding.AwayFromZero));

        // Snap both edges, not the width. Rounding errors must not accumulate at the right edge.
        public (double Left, double Side) Slot(int index)
        {
            double step = (width + Gap) / Count;
            int column = index % Count;
            double left = Math.Round(column * step * scale);
            double right = Math.Round(((column + 1) * step - Gap) * scale);
            return (left / scale, (right - left) / scale);
        }
    }

    protected override Size MeasureOverride(Size available)
    {
        if (InternalChildren.Count == 0) return default;
        double width = double.IsFinite(available.Width) ? available.Width : PreferredSide;
        var columns = new Columns(width, VisualTreeHelper.GetDpi(this).DpiScaleX);
        _rowHeight = 0;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            UIElement child = InternalChildren[i];
            child.Measure(new Size(columns.Slot(i).Side, double.PositiveInfinity));
            _rowHeight = Math.Max(_rowHeight, child.DesiredSize.Height);
        }
        int rows = (InternalChildren.Count + columns.Count - 1) / columns.Count;
        return new Size(width, rows * _rowHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var columns = new Columns(finalSize.Width, VisualTreeHelper.GetDpi(this).DpiScaleX);
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            var (left, side) = columns.Slot(i);
            InternalChildren[i].Arrange(new Rect(left, (i / columns.Count) * _rowHeight, side, _rowHeight));
        }
        return finalSize;
    }
}

/// <summary>Keep the hover target and its rounded artwork square before the image has loaded.</summary>
public sealed class ArtistAlbumCover : Grid
{
    protected override Size MeasureOverride(Size available)
    {
        double side = available.Width;
        if (!double.IsFinite(side)) return base.MeasureOverride(available);
        var square = new Size(side, side);
        base.MeasureOverride(square);
        return square;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Clip = new RectangleGeometry(new Rect(sizeInfo.NewSize), 20, 20);
    }
}
