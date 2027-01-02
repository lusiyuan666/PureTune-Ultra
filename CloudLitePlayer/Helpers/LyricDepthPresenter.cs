using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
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

    public LyricDepthPresenter()
    {
        // Recycling can rebind the same target radius, so the DP callback
        // alone cannot retire the preceding line's focus clock.
        DataContextChanged += (_, _) =>
        {
            if (_focus != null || _pending != null) UpdateDepth(allowAnimation: false);
        };
    }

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
    private DispatcherTimer? _pending;

    private void UpdateDepth(bool allowAnimation = true, int elapsedMs = 0)
    {
        _pending?.Stop();
        _pending = null;
        if (Child is not UIElement text) return;
        bool interrupting = _focus != null;
        _focus = null;
        var blur = text.Effect as BlurEffect;
        double from = blur?.Radius ?? 0, to = Radius;
        var line = DataContext as LyricLine;
        bool animate = allowAnimation && IsLoaded && IsVisible && SystemParameters.ClientAreaAnimation &&
            line is { FocusDurationMs: > 8 } && Math.Abs(from - to) > .01;
        // Attaching a clock invalidates a cached blur even while its first
        // keyframe is holding still. Keep already blurred rows untouched
        // until their part of the wave. Neither focus row is deferred.
        if (animate && !interrupting && elapsedMs == 0 && from > 0 && to > 0 && line!.FocusDurationMs >= 100)
        {
            int wait = Math.Max(45, line.FocusDelayMs);
            var timer = _pending = new DispatcherTimer(DispatcherPriority.Background)
                { Interval = TimeSpan.FromMilliseconds(wait) };
            long started = Stopwatch.GetTimestamp();
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (_pending != timer) return;
                UpdateDepth(elapsedMs: Math.Max(1, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds));
            };
            timer.Start();
            return;
        }
        int remaining = (line?.FocusDurationMs ?? 0) + (line?.FocusDelayMs ?? 0) - elapsedMs;
        animate &= remaining > 8;
        if (to <= 0 && !animate)
        {
            text.Effect = null;
            UpdateGlyphCache();
            return;
        }
        blur ??= new BlurEffect { KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Quality };
        // Changing the sampling kernel when a delayed clock attaches can
        // visibly change small glyphs even at an identical starting radius.
        blur.RenderingBias = RenderingBias.Quality;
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
        var duration = TimeSpan.FromMilliseconds(remaining);
        var focus = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.HoldEnd };
        focus.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, TimeSpan.Zero));
        if (line!.FocusDelayMs > elapsedMs)
            focus.KeyFrames.Add(new LinearDoubleKeyFrame(from, TimeSpan.FromMilliseconds(line.FocusDelayMs - elapsedMs)));
        focus.KeyFrames.Add(new SplineDoubleKeyFrame(to, duration, new KeySpline(.32, .02, .53, 1)));
        // The next two lines include small translations. Keep their focus
        // ramp smooth without re-filtering the entire viewport at 160 Hz.
        // Keep the singing row, its motion and the word clock uncapped.
        if (from > 0 && to > 0)
        {
            int peripheral = Math.Max(from, to) > 10 && Math.Abs(from - to) < 2 ? 12 : 22;
            Timeline.SetDesiredFrameRate(focus, line.ApproachFps > 0 ? line.ApproachFps : peripheral);
        }
        var clock = focus.CreateClock();
        _startRadius = from;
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

    // The base ink transfers only as the already visible line comes into focus.
    // A delayed clock holds the original WPF surface at full weight.
    private double _startRadius;
    internal double FocusProgress => _focus != null && Radius == 0 && _startRadius > 0 &&
        Child is UIElement { Effect: BlurEffect blur }
        ? Math.Clamp(1 - blur.Radius / _startRadius, 0, 1) : 1;
    private AnimationClock? _focus;
}
