using System.Windows;
using System.Windows.Controls;

namespace CloudLitePlayer.Helpers;

/// <summary>Pixel scrolling keeps variable-height translations, with space to center the first and last cues.</summary>
public sealed class LyricItems : ItemsControl
{
    private double _viewport = 500;
    private Thickness PaddingFor(object item)
    {
        if (Items.Count == 0) return default;
        return new Thickness(0, ReferenceEquals(Items[0], item) ? _viewport * LyricFollowMotion.FocusHeight : 0,
            0, ReferenceEquals(Items[Items.Count - 1], item) ? _viewport * (1 - LyricFollowMotion.FocusHeight) : 0);
    }

    protected override void PrepareContainerForItemOverride(DependencyObject element, object item)
    {
        base.PrepareContainerForItemOverride(element, item);
        if (element is FrameworkElement row)
            row.Margin = PaddingFor(item);
    }

    protected override void ClearContainerForItemOverride(DependencyObject element, object item)
    {
        // Never transfer a previous row's in-flight wave to a new line.
        if (element is FrameworkElement row)
            row.ClearValue(RenderTransformProperty);
        base.ClearContainerForItemOverride(element, item);
    }

    internal void SetViewport(double height)
    {
        if (height < 1 || Math.Abs(_viewport - height) < 0.1) return;
        _viewport = height;
        if (Items.Count == 0) return;
        if (ItemContainerGenerator.ContainerFromIndex(0) is FrameworkElement first)
            first.Margin = PaddingFor(Items[0]);
        int end = Items.Count - 1;
        if (end != 0 && ItemContainerGenerator.ContainerFromIndex(end) is FrameworkElement last)
            last.Margin = PaddingFor(Items[end]);
    }
}
