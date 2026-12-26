using System.Windows;
using System.Windows.Controls;

namespace CloudLitePlayer.Helpers;

/// <summary>
/// Single-line, left-aligned cells change width on every frame of a sidebar
/// transition. Keep fitting content at its natural width. During motion
/// only, update ellipses in steps of 12 DIPs. The
/// window invalidates these cells for a precise final measure on settle.
/// </summary>
public sealed class TrackTextSlot : Decorator
{
    private double _naturalWidth;
    private double _lastHeight;
    private double _lastTrimWidth;
    private const double TrimStep = 12;
    private const double RoundingRoom = 1;

    protected override Size MeasureOverride(Size available)
    {
        if (Child is not { } child) return default;
        // An ellipsized TextBlock can report *less* than the available
        // width by a full glyph. Only reuse a measurement known to fit.
        if (!child.IsMeasureValid || available.Height != _lastHeight || available.Width >= _naturalWidth)
        {
            child.Measure(new Size(double.PositiveInfinity, available.Height));
            _naturalWidth = child.DesiredSize.Width + RoundingRoom;
            _lastHeight = available.Height;
            _lastTrimWidth = 0;
        }
        if (available.Width < _naturalWidth)
        {
            if (available.Width > TrimStep && Window.GetWindow(this) is MainWindow owner && owner.DeferTrackTrim(this))
            {
                // Do not truncate an extra letter on the first expanding frame.
                double step = Math.Floor(available.Width / TrimStep) * TrimStep;
                available.Width = _lastTrimWidth > step && _lastTrimWidth <= available.Width ? _lastTrimWidth : step;
            }
            child.Measure(available);
            _lastTrimWidth = available.Width;
        }
        return child.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is { } child)
        {
            // Fractional-DPI layout rounding can otherwise change the
            // TextBlock's render width when only its left edge moved.
            double dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;
            double width = Math.Min(finalSize.Width, Math.Ceiling((child.DesiredSize.Width + RoundingRoom) * dpi) / dpi);
            child.Arrange(new Rect(0, 0, width, finalSize.Height));
        }
        return finalSize;
    }
}
