using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Helpers;

/// <summary>Only the singing line animates. The next one can be shaped while idle.</summary>
public sealed class KaraokeText : Control
{
    public static readonly DependencyProperty LineHeightProperty = DependencyProperty.Register(
        nameof(LineHeight), typeof(double), typeof(KaraokeText),
        new FrameworkPropertyMetadata(41d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty SingingProperty = DependencyProperty.Register(
        nameof(Singing), typeof(bool), typeof(KaraokeText),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public double LineHeight
    {
        get => (double)GetValue(LineHeightProperty);
        set => SetValue(LineHeightProperty, value);
    }

    public bool Singing
    {
        get => (bool)GetValue(SingingProperty);
        set => SetValue(SingingProperty, value);
    }

    public LyricWordClock Clock { get; set; } = null!;

    public static readonly DependencyProperty HighlightProperty = DependencyProperty.Register(
        nameof(Highlight), typeof(Brush), typeof(KaraokeText),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public Brush? Highlight
    {
        get => (Brush?)GetValue(HighlightProperty);
        set => SetValue(HighlightProperty, value);
    }

    private FormattedText? _layout;
    private FormattedText? _paintedLayout;
    private Prepared? _singingRuns;

    // WPF always owns the complete glyph, including its antialiased edges.
    // Keep shaping and ticking the WPF drawing even when native tiles own
    // this row. Affect only the dedicated host, never translation or layout.
    internal Border? FallbackHost => Parent as Border is { Name: "LyricFallback" } host ? host : null;
    internal bool HasSingingLayout => Singing && _paintedLayout != null;

    // The parent stack carries exactly the BlurEffect sampled by DirectComposition.
    internal double FocusProgress => (FallbackHost?.Parent as FrameworkElement)?.Parent is LyricDepthPresenter p
        ? p.FocusProgress : 1;
    internal double FocusRadius => FallbackHost?.Parent is UIElement { Effect: System.Windows.Media.Effects.BlurEffect blur }
        ? blur.Radius : 0;

    private Color? _paintedHighlight;
    private double _lastPosition;
    private SolidColorBrush? _lineInk;
    internal float LineLevel { get; private set; } = 1;
    internal bool NeedsFrames => _singingRuns != null || (_lineInk != null && LineLevel < 1);

    internal static float FadeLevel(double elapsedMs, double durationMs)
    {
        var t = (float)Math.Clamp(elapsedMs / durationMs, 0, 1);
        return t * t * (3 - 2 * t);
    }
    private Brush? _exitTarget;
    private SolidColorBrush? _exitInk;
    private AnimationClock? _releaseClock;

    private static ColorAnimation Release(Color target) => new(target, TimeSpan.FromMilliseconds(390))
    {
        EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseInOut }
    };

    private void ResetExitInk()
    {
        _paintedHighlight = null;
        _exitInk = null;
        _releaseClock = null;
        _exitTarget = null;
    }

    private void SetRestingInk(FormattedText layout)
    {
        if (_paintedHighlight is Color from && Foreground is SolidColorBrush neutral &&
            DataContext is LyricLine { ReleaseHighlight: true } &&
            from != neutral.Color && IsVisible && IsLoaded && SystemParameters.ClientAreaAnimation)
        {
            _exitTarget = Foreground;
            var ink = _exitInk = new SolidColorBrush(from);
            var fade = _releaseClock = Release(neutral.Color).CreateClock();
            fade.Completed += (_, _) =>
            {
                if (_exitInk != ink || Singing) return;
                ResetExitInk();
                // Rejoin the shared, slowly changing colour after the handoff.
                InvalidateVisual();
            };
            ink.ApplyAnimationClock(SolidColorBrush.ColorProperty, fade);
        }
        _paintedHighlight = null;
        if (_exitInk == null || _exitTarget != Foreground)
        {
            ResetExitInk();
            layout.SetForegroundBrush(Foreground);
            return;
        }
        layout.SetForegroundBrush(_exitInk);
        if (DataContext is not LyricLine { Words.Count: > 0 } line) return;
        foreach (var word in line.Words)
            if (word.StartMs >= _lastPosition)
                layout.SetForegroundBrush(Foreground, word.Offset, word.Length);
    }

    public KaraokeText()
    {
        Focusable = false;
        DataContextChanged += (_, _) =>
        {
            if (Clock?.Next is { } next && next.Layout == _layout) Clock.Next = null;
            Clock?.Detach(this);
            _layout = _paintedLayout = null;
            _lineInk = null;
            ResetExitInk();
            _singingRuns = null;
            InvalidateMeasure();
            InvalidateVisual();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && Singing && (_singingRuns != null || _lineInk != null)) Clock.Attach(this);
            else Clock?.Detach(this);
        };
    }

    // FormattedText and the pre-shaped next line carry the original pixels-per-DIP.
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (Clock?.Next is { } next && next.Layout == _layout) Clock.Next = null;
        _layout = _paintedLayout = null;
        InvalidateMeasure();
        InvalidateVisual();
    }

    private FormattedText Format(string text, double width) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection,
            new Typeface(FontFamily, FontStyle, FontWeight, FontStretch),
            FontSize, Foreground, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            LineHeight = LineHeight,
            Trimming = TextTrimming.None,
            MaxTextWidth = Math.Clamp(width, 1, 100000)
        };

    protected override Size MeasureOverride(Size constraint)
    {
        _layout = Format((DataContext as LyricLine)?.Text ?? "", constraint.Width);
        return new Size(_layout.Width, _layout.Height);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var previousLayout = _paintedLayout;
        _paintedLayout = Singing ? _layout : null;
        if (Singing)
        {
            ResetExitInk();
            _paintedHighlight = (Highlight as SolidColorBrush)?.Color;
        }
        _lineInk = null;
        LineLevel = 1;
        var outgoing = _singingRuns;
        _singingRuns = null;
        if (_layout == null || !Singing || DataContext is not LyricLine { Words.Count: > 0 } line)
        {
            Clock.Detach(this);
            if (_layout != null)
            {
                if (Singing)
                {
                    if (DataContext is LyricLine && Highlight is SolidColorBrush && Foreground is SolidColorBrush)
                    {
                        _lineInk = new SolidColorBrush();
                        _layout.SetForegroundBrush(_lineInk);
                        if (IsVisible) Clock.Attach(this);
                        else ShowPosition(Clock.Position);
                    }
                    else _layout.SetForegroundBrush(Highlight ?? Foreground);
                }
                else
                {
                    SetRestingInk(_layout);
                    // Preserve each last baseline through the outgoing fade. Recycled
                    // or reflowed rows must never inherit another line's transforms.
                    if (outgoing != null && outgoing.Layout == previousLayout &&
                        previousLayout.Width == _layout.Width && previousLayout.Height == _layout.Height &&
                        IsVisible && IsLoaded)
                    {
                        foreach (var item in outgoing.StaticParts) dc.DrawDrawing(item);
                        // One return clock per line. Each transform keeps its own
                        // starting lift, including partially raised syllables.
                        AnimationClock? settle = null;
                        foreach (var (run, slice) in outgoing.Parts)
                        {
                            if (Math.Abs(slice.Motion.Y) >= .01)
                                slice.Motion.ApplyAnimationClock(TranslateTransform.YProperty, settle ??= Settle().CreateClock());
                            else slice.Motion.Y = 0;
                            dc.PushTransform(slice.Motion);
                            // Freeze the last wipe edge, including a half-sung word. Fade
                            // only the lit stop, never paint the remaining letters white.
                            if (_exitInk != null && slice.IsLit)
                                dc.DrawGlyphRun(_exitInk, run);
                            else if (_releaseClock != null && !slice.IsUnsung(_lastPosition))
                            {
                                slice.Ink.GradientStops[0].ApplyAnimationClock(GradientStop.ColorProperty, _releaseClock);
                                dc.DrawGlyphRun(slice.Ink, run);
                            }
                            else dc.DrawGlyphRun(Foreground, run);
                            dc.Pop();
                        }
                        return;
                    }
                }
                dc.DrawText(_layout, new Point());
            }
            return;
        }

        var ready = outgoing?.Layout == _layout ? outgoing : Clock.Next;
        if (ready?.Layout != _layout) ready = Shape(_layout, line);
        else if (ready == Clock.Next) Clock.Next = null;
        _singingRuns = ready;
        foreach (var item in ready.StaticParts) dc.DrawDrawing(item);
        foreach (var (run, slice) in ready.Parts)
        {
            var lit = (Highlight as SolidColorBrush)?.Color ?? (Foreground as SolidColorBrush)?.Color ?? Colors.White;
            var dim = (Foreground as SolidColorBrush)?.Color ?? Colors.White;
            slice.Ink.GradientStops[0].Color = lit;
            slice.Ink.GradientStops[1].Color = dim;
            dc.PushTransform(slice.Motion);
            dc.DrawGlyphRun(slice.Ink, run);
            dc.Pop();
        }
        if (IsVisible) Clock.Attach(this);
    }

    // The HDR pass consumes this exact shaped layout, including wrapped and fallback runs.
    internal void UpdateRestingStops(Color color)
    {
        if (_singingRuns == null || Foreground != Clock.RestingBrush) return;
        foreach (var (_, slice) in _singingRuns.Parts) slice.Ink.GradientStops[1].Color = color;
    }

    internal Prepared? HighlightRuns => _singingRuns;
    // A width change may remeasure a short line without changing its desired
    // size. WPF then retains its drawing and never calls OnRender. Consume
    // the layout that actually produced the runs, until a replacement draws.
    internal FormattedText? HighlightLayout => _paintedLayout ?? _layout;
    internal double HighlightPosition => _lastPosition;

    internal sealed class Prepared(FormattedText layout)
    {
        internal FormattedText Layout { get; } = layout;
        internal List<Drawing> StaticParts { get; } = [];
        internal List<(GlyphRun Run, Slice Part)> Parts { get; } = [];
    }

    internal void Prepare()
    {
        if (_layout != null && Clock.Next?.Layout != _layout && !Singing && DataContext is LyricLine { Words.Count: > 0 } line)
            Clock.Next = Shape(_layout, line);
    }

    private Prepared Shape(FormattedText layout, LyricLine line)
    {
        var ready = new Prepared(layout);
        // Let WPF shape and wrap the entire paragraph first. Per-word brushes
        // mark the runs without manually measuring letters or breaking CJK fallback.
        var formatted = Format(line.Text, layout.MaxTextWidth);
        var marks = new Dictionary<Brush, LyricWord>();
        foreach (var word in line.Words)
        {
            // Some providers group several Han characters under one time tag.
            // Keep one continuous ink sweep and let each character rise in turn.
            // Leave joined scripts, combining sequences and surrogate pairs intact.
            var token = line.Text.AsSpan(word.Offset, word.Length);
            bool perCharacter = token.Length > 1 && !token.ContainsAnyExceptInRange('\u4e00', '\u9fff');
            int step = perCharacter ? 1 : token.Length;
            for (int i = 0; i < token.Length; i += step)
            {
                var mark = new SolidColorBrush(Colors.White);
                marks.Add(mark, word);
                formatted.SetForegroundBrush(mark, word.Offset + i, step);
            }
        }
        var paragraph = new DrawingGroup();
        using (var sink = paragraph.Open()) sink.DrawText(formatted, new Point());

        // A word can span multiple glyph runs (font fallback, wrap, mixed scripts).
        // Keep advances for layout/lift. The wipe travels through visible strokes
        // only, even when a CJK token is split into several runs or lines.
        var runs = new List<(GlyphRun Run, LyricWord Word, double Width, double Offset)>();
        var widths = new Dictionary<LyricWord, double>();
        Collect(paragraph);
        foreach (var (run, word, width, offset) in runs)
        {
            var box = StrokeBounds(run);
            // Map each run's share of the token onto its own outline. Two
            // full-width characters keep equal time even with unequal ink.
            double scale = !box.IsEmpty && box.Width > 0 && width > 0 ? box.Width / width : 1;
            double left = (box.IsEmpty ? 0 : box.Left) + offset * (1 - scale);
            var slice = new Slice(run, word, width, offset, widths[word], FontSize,
                left, left + Math.Max(.01, widths[word] * scale), scale);
            ready.Parts.Add((run, slice));
        }
        return ready;

        void Collect(Drawing drawing)
        {
            if (drawing is DrawingGroup group)
            {
                foreach (var child in group.Children) Collect(child);
            }
            else if (drawing is GlyphRunDrawing glyph && marks.TryGetValue(glyph.ForegroundBrush, out var word))
            {
                double width = glyph.GlyphRun.AdvanceWidths.Sum();
                double offset = widths.GetValueOrDefault(word);
                runs.Add((glyph.GlyphRun, word, width, offset));
                widths[word] = offset + width;
            }
            else ready.StaticParts.Add(drawing);
        }
    }

    // ComputeInkBoundingBox includes raster safety margins. Traversing them
    // spends a visible part of a held note on empty pixels. Measure once
    // during shaping, never in a frame callback or on the audio thread.
    internal static Rect StrokeBounds(GlyphRun run)
    {
        var box = run.BuildGeometry().Bounds;
        if (box.IsEmpty || box.Width <= 0) return run.ComputeInkBoundingBox();
        box.Offset(-run.BaselineOrigin.X, -run.BaselineOrigin.Y);
        double inset = Math.Min(box.Width * .04, .35 / Math.Max(1, run.PixelsPerDip));
        box.Inflate(-inset, 0);
        return box;
    }

    internal void ShowPosition(double milliseconds)
    {
        _lastPosition = milliseconds;
        if (_lineInk != null && DataContext is LyricLine line &&
            Highlight is SolidColorBrush accent && Foreground is SolidColorBrush neutral)
        {
            LineLevel = FadeLevel(milliseconds - line.SingingStart.TotalMilliseconds, line.FadeInMs);
            var from = neutral.Color;
            var to = accent.Color;
            var color = LineLevel >= 1 ? to : from + (to - from) * LineLevel;
            if (_lineInk.Color != color) _lineInk.Color = color;
            _paintedHighlight = color;
            return;
        }
        if (_singingRuns == null) return;
        foreach (var (_, slice) in _singingRuns.Parts) slice.Update(milliseconds, Clock.SweepPace);
    }

    private static DoubleAnimation Settle() => new(0, TimeSpan.FromMilliseconds(340))
    {
        EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
    };

    internal sealed class Slice(GlyphRun run, LyricWord word, double width, double offset, double total, double em,
        double inkLeft, double inkRight, double sweepScale = 1)
    {
        internal readonly TranslateTransform Motion = new();
        private static readonly KeySpline Rise = MakeRise();
        private static KeySpline MakeRise()
        {
            var curve = new KeySpline(0.174, 0, 0.243, 1);
            curve.Freeze();
            return curve;
        }
        internal readonly LinearGradientBrush Ink = new(Colors.White, Colors.Gray, 0)
        {
            ColorInterpolationMode = ColorInterpolationMode.SRgbLinearInterpolation,
            MappingMode = BrushMappingMode.Absolute
        };
        // One spatial ramp per timed token, clipped to its actual ink bounds.
        // At 20% every point takes exactly its allotted fraction of the cue.
        // Faster sweeps move the midpoint earlier but never finish and wait.
        internal static (double front, double span) Sweep(double t, double em, double total, double speed)
        {
            double bias = speed <= 100 ? .60 * (speed - 20) / 80 : .60 + .30 * (speed - 100) / 70;
            double p = t + bias * t * t * (1 - t) * (3 - 2 * t);
            double center = p * total;
            // A symmetric feather keeps the 50% crossing on the clock. Taper
            // at the bearings instead of borrowing time from the next glyph.
            double radius = Math.Min(.42 * Math.Min(total, em), Math.Min(center, total - center));
            if (t <= 0) return (0, .001);
            if (t >= 1) return (total + .001, .001);
            return (center + radius, 2 * radius);
        }

        private readonly double _duration = Math.Max(1, word.DurationMs);
        private readonly double _origin = run.BaselineOrigin.X - offset;
        private double _lastPace = -1;

        // Lift follows the local passage of the highlight, independently of its
        // speed. Long vowels and fast syllables share the same settling time.
        private const double RiseMs = 1500;
        private readonly double _delay = word.DurationMs * offset / Math.Max(1, total)
            + Math.Clamp(word.DurationMs * width / Math.Max(1, total) * 0.5 - 120, 0, 180);
        private readonly double _height = SystemParameters.ClientAreaAnimation ? em * (6.0 / 88) : 0;
        // A token may span several glyph runs. Its soft leading edge reaches
        // the next run before the midpoint does. Use the actual brush position
        // so HDR never switches an already half-lit run on in one frame.
        internal bool IsUnsung(double position) =>
            position <= word.StartMs || Ink.EndPoint.X <= run.BaselineOrigin.X + Math.Min(0, inkLeft);

        internal bool IsLit => _lastInk >= _duration ||
            Ink.StartPoint.X >= run.BaselineOrigin.X + width - .001;
        private double _lastInk = double.NaN;
        private double _lastMotion = double.NaN;

        internal void Update(double milliseconds, double pace)
        {
            double elapsed = milliseconds - word.StartMs;
            double inkTime = Math.Clamp(elapsed, 0, _duration);
            if (inkTime != _lastInk || pace != _lastPace)
            {
                _lastInk = inkTime;
                _lastPace = pace;
                double start, end;
                if (inkTime <= 0)
                {
                    end = _origin + Math.Min(inkLeft, 0) - em;
                    start = end - em;
                }
                else if (inkTime >= _duration)
                {
                    start = _origin + Math.Max(total, inkRight) + em;
                    end = start + em;
                }
                else
                {
                    var (front, span) = Sweep(inkTime / _duration, em * sweepScale, inkRight - inkLeft, pace);
                    end = _origin + inkLeft + front;
                    start = end - span;
                }
                Ink.StartPoint = new Point(start, 0);
                Ink.EndPoint = new Point(end, 0);
            }
            double t = Math.Clamp(elapsed - _delay, 0, RiseMs);
            if (t == _lastMotion) return;
            _lastMotion = t;
            Motion.Y = -_height * Rise.GetSplineProgress(t / RiseMs);
        }
    }
}
