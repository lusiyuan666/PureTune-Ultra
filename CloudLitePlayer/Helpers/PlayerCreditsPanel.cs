using System.Windows;
using System.Windows.Controls;

namespace CloudLitePlayer.Helpers;

/// <summary>Share the space between the clocks, giving short names' unused width to the other credit.</summary>
public sealed class PlayerCreditsPanel : Panel
{
    private double _titleWidth;
    internal bool Stacked { get; private set; }

    internal void SetStacked(bool value)
    {
        if (Stacked == value) return;
        Stacked = value;
        InvalidateMeasure();
    }

    // WPF can round text widths down at fractional DPI and trim the last character even when space is available.
    private static double NaturalWidth(UIElement element) =>
        element.DesiredSize.Width > 0 ? element.DesiredSize.Width + 2 : 0;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (InternalChildren.Count != 2) return default;
        var title = InternalChildren[0];
        var artist = InternalChildren[1];
        if (Stacked)
        {
            title.Measure(availableSize);
            artist.Measure(availableSize);
            return new Size(Math.Min(availableSize.Width, Math.Max(NaturalWidth(title), NaturalWidth(artist))),
                            title.DesiredSize.Height + artist.DesiredSize.Height);
        }

        var natural = new Size(double.PositiveInfinity, availableSize.Height);
        title.Measure(natural);
        artist.Measure(natural);
        double width = Math.Min(availableSize.Width, NaturalWidth(title) + NaturalWidth(artist));
        _titleWidth = Math.Min(NaturalWidth(title), Math.Max(width - NaturalWidth(artist), Math.Round(width * .55)));
        title.Measure(new Size(_titleWidth, availableSize.Height));
        artist.Measure(new Size(Math.Max(0, width - _titleWidth), availableSize.Height));
        return new Size(width, Math.Max(title.DesiredSize.Height, artist.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (InternalChildren.Count != 2) return finalSize;
        if (Stacked)
        {
            double top = 0;
            foreach (UIElement line in InternalChildren)
            {
                double width = Math.Min(finalSize.Width, NaturalWidth(line));
                line.Arrange(new Rect((finalSize.Width - width) / 2, top, width, line.DesiredSize.Height));
                top += line.DesiredSize.Height;
            }
            return finalSize;
        }
        var split = Math.Min(_titleWidth, finalSize.Width);
        InternalChildren[0].Arrange(new Rect(0, 0, split, finalSize.Height));
        InternalChildren[1].Arrange(new Rect(split, 0, finalSize.Width - split, finalSize.Height));
        return finalSize;
    }
}
