using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Helpers;

public sealed class LyricDepthPresenter : Decorator
{
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.Register(
        nameof(Radius), typeof(double), typeof(LyricDepthPresenter),
        new FrameworkPropertyMetadata(0d, (d, _) => ((LyricDepthPresenter)d).UpdateDepth()));

    public double Radius
    {
        get => (double)GetValue(RadiusProperty);
        set => SetValue(RadiusProperty, value);
    }

    private static readonly BitmapCache BlurredRowCache = CreateCache(.75);
    private static readonly BitmapCache SoftRowCache = CreateCache(.50);
    private static readonly BitmapCache FarRowCache = CreateCache(.375);
    private static readonly BitmapCache DeepRowCache = CreateCache(.25);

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
        bool native = Radius < 8 && VisualTreeHelper.GetDpi(this).DpiScaleY < 1.5;
        var cache = Radius <= 0 || native ? null
            : Radius >= 18 ? DeepRowCache
            : Radius >= 12 && VisualTreeHelper.GetDpi(this).DpiScaleY >= 1.5 ? FarRowCache
            : Radius >= 9 ? SoftRowCache
            : BlurredRowCache;
        if (CacheMode != cache) CacheMode = cache;
    }

    // Every interruption starts from the effective WPF radius. The HDR compositor
    // reads this same animated value, including the follower's stagger and seeks.
    private void UpdateDepth()
    {
        if (Child is not UIElement text) return;
        _focus = null;
        var blur = text.Effect as BlurEffect;
        double from = blur?.Radius ?? 0, to = Radius;
        var line = DataContext as LyricLine;
        bool animate = IsLoaded && IsVisible && SystemParameters.ClientAreaAnimation &&
            line is { FocusDurationMs: > 8 } && Math.Abs(from - to) > .01;
        if (to <= 0 && !animate)
        {
            text.Effect = null;
            UpdateGlyphCache();
            return;
        }
        blur ??= new BlurEffect { KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Quality };
        // A one-pixel change on distant, already blurred rows is subpixel in
        // their cached surface. Save full filtering for the two focus rows.
        blur.RenderingBias = from > 0 && to > 0 && VisualTreeHelper.GetDpi(this).DpiScaleY >= 1.5
            ? RenderingBias.Performance : RenderingBias.Quality;
        text.Effect = blur;
        blur.BeginAnimation(BlurEffect.RadiusProperty, null);
        blur.Radius = animate ? from : to;
        if (!animate)
        {
            UpdateGlyphCache();
            return;
        }

        // Native outlines on approach, cached backing on departure. A delayed
        // clock must hold the starting radius, never expose its final value early.
        if (to == 0) CacheMode = null;
        else if (from == 0) UpdateGlyphCache();
        var duration = TimeSpan.FromMilliseconds(line!.FocusDurationMs + line.FocusDelayMs);
        var focus = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.HoldEnd };
        focus.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, TimeSpan.Zero));
        if (line.FocusDelayMs > 0)
            focus.KeyFrames.Add(new LinearDoubleKeyFrame(from, TimeSpan.FromMilliseconds(line.FocusDelayMs)));
        focus.KeyFrames.Add(new SplineDoubleKeyFrame(to, duration, new KeySpline(.32, .02, .53, 1)));
        // The shallow changes in peripheral blur should not invalidate every
        // cached bitmap on each 160 Hz motion tick. Position remains full rate.
        if (from > 0 && to > 0)
            Timeline.SetDesiredFrameRate(focus, Math.Max(from, to) > 10 && Math.Abs(from-to) < 2 ? 9 : 22);
        var clock = focus.CreateClock();
        _focus = clock;
        clock.Completed += (_, _) =>
        {
            if (_focus != clock || text.Effect != blur || Radius != to) return;
            _focus = null;
            blur.Radius = to;
            blur.BeginAnimation(BlurEffect.RadiusProperty, null);
            if (to == 0) text.Effect = null;
            UpdateGlyphCache();
        };
        blur.ApplyAnimationClock(BlurEffect.RadiusProperty, clock);
    }

    private AnimationClock? _focus;
}
