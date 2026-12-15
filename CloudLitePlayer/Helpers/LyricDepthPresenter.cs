using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace CloudLitePlayer.Helpers;

public sealed class LyricDepthPresenter : Decorator
{
    internal const int FadeMilliseconds = 200;
    internal const double BrowseOpacity = 0.76;

    public static readonly DependencyProperty TargetOpacityProperty = DependencyProperty.Register(
        nameof(TargetOpacity), typeof(double), typeof(LyricDepthPresenter),
        new FrameworkPropertyMetadata(1d, (d, e) => ((LyricDepthPresenter)d).FadeTo((double)e.NewValue)));

    public double TargetOpacity
    {
        get => (double)GetValue(TargetOpacityProperty);
        set => SetValue(TargetOpacityProperty, value);
    }

    private void FadeTo(double target)
    {
        UpdateGlyphCache();
        double current = Opacity;
        Opacity = target;
        var fade = IsLoaded && IsVisible && target is > 0.20 and < 1 && target != BrowseOpacity && Math.Abs(target - current) > 0.005
            ? new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(FadeMilliseconds)) { FillBehavior = FillBehavior.Stop }
            : null;
        BeginAnimation(OpacityProperty, fade);
    }

    public static readonly DependencyProperty RadiusProperty = DependencyProperty.Register(
        nameof(Radius), typeof(double), typeof(LyricDepthPresenter),
        new FrameworkPropertyMetadata(0d, (d, _) => ((LyricDepthPresenter)d).UpdateDepth()));

    public double Radius
    {
        get => (double)GetValue(RadiusProperty);
        set => SetValue(RadiusProperty, value);
    }

    private static readonly BitmapCache BlurredRowCache = CreateCache(0.75);
    private static readonly BitmapCache SoftRowCache = CreateCache(0.50);
    private static readonly BitmapCache DeepRowCache = CreateCache(0.25);

    private static BitmapCache CreateCache(double scale)
    {
        var cache = new BitmapCache { RenderAtScale = scale };
        cache.Freeze();
        return cache;
    }

    protected override void OnVisualChildrenChanged(DependencyObject visualAdded, DependencyObject visualRemoved)
    {
        base.OnVisualChildrenChanged(visualAdded, visualRemoved);
        UpdateDepth();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateGlyphCache();
    }

    private void UpdateGlyphCache()
    {
        // Cache only neighboring blurred lines. An active word changes on
        // every frame, and browsing must not pin a surface for every line.
        // A blurred block can span the original, phonetics and translation.
        // Keep the active line native. Strong blur has no fine strokes to
        // preserve, so avoid rasterizing a full-size surface on each cue.
        // A weak blur must not resample already scaled outlines at 75% on a 96/120 dpi monitor.
        bool native = Radius < 8 && VisualTreeHelper.GetDpi(this).DpiScaleY < 1.5;
        var cache = TargetOpacity <= 0.20 || Radius <= 0 || native ? null
            : Radius >= 18 ? DeepRowCache
            : Radius >= 9 ? SoftRowCache
            : BlurredRowCache;
        if (CacheMode != cache) CacheMode = cache;
    }

    private void UpdateDepth()
    {
        if (Child is not UIElement text) return;
        UpdateGlyphCache();
        double to = Radius;
        if (to == 0)
        {
            // Rows inside the reading area draw at native resolution, even just after a seek.
            text.Effect = null;
            return;
        }
        var blur = text.Effect as BlurEffect;
        double from = blur?.Radius ?? 0;
        blur ??= new BlurEffect { Radius = 0, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Performance };
        text.Effect = blur;
        blur.BeginAnimation(BlurEffect.RadiusProperty, null);
        blur.Radius = to;

        // Ease the first softening as a line leaves the clear reading area.
        if (IsLoaded && IsVisible && TargetOpacity > 0.20 && TargetOpacity != BrowseOpacity && from == 0)
        {
            var focus = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(180)) { FillBehavior = FillBehavior.Stop };
            blur.BeginAnimation(BlurEffect.RadiusProperty, focus);
        }
    }
}
