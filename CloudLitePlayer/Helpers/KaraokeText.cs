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
    internal double FocusRadius => FallbackHost?.Parent is UIElement { Effect: System.Windows.Media.Effects.BlurEffect blur }
        ? blur.Radius : 0;

    private Color? _paintedHighlight;
    private double _lastPosition;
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
            _paintedLayout = null;
            ResetExitInk();
            _singingRuns = null;
            InvalidateMeasure();
            InvalidateVisual();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && Singing && _singingRuns != null) Clock.Attach(this);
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
        var outgoing = _singingRuns;
        _singingRuns = null;
        if (_layout == null || !Singing || DataContext is not LyricLine { Words.Count: > 0 } line)
        {
            Clock.Detach(this);
            if (_layout != null)
            {
                if (Singing) _layout.SetForegroundBrush(Highlight ?? Foreground);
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
                        foreach (var (run, slice) in outgoing.Parts)
                        {
                            slice.Settle();
                            dc.PushTransform(slice.Motion);
                            // Freeze the last wipe edge, including a half-sung word. Fade
                            // only the lit stop, never paint the remaining letters white.
                            if (_releaseClock != null && !slice.IsUnsung(_lastPosition))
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
            if (Foreground == Clock.RestingBrush) slice.Ink.GradientStops[1] = Clock.RestingStop;
            else slice.Ink.GradientStops[1].Color = dim;
            dc.PushTransform(slice.Motion);
            dc.DrawGlyphRun(slice.Ink, run);
            dc.Pop();
        }
        if (IsVisible) Clock.Attach(this);
    }

    // The HDR pass consumes this exact shaped layout, including wrapped and fallback runs.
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
        // Sweep those fragments in order across their combined advance width.
        var runs = new List<(GlyphRun Run, LyricWord Word, double Width, double Offset)>();
        var widths = new Dictionary<LyricWord, double>();
        Collect(paragraph);
        foreach (var (run, word, width, offset) in runs)
        {
            var slice = new Slice(run, word, width, offset, widths[word], FontSize, word == line.Words[0]);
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

    internal void ShowPosition(double milliseconds)
    {
        _lastPosition = milliseconds;
        if (_singingRuns == null) return;
        foreach (var (_, slice) in _singingRuns.Parts) slice.Update(milliseconds);
    }

    internal sealed class Slice(GlyphRun run, LyricWord word, double width, double offset, double total, double em,
        bool opening)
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
            ColorInterpolationMode = ColorInterpolationMode.ScRgbLinearInterpolation,
            MappingMode = BrushMappingMode.Absolute
        };
        private readonly double _duration = Math.Max(1, word.DurationMs);
        // At the first timestamp a sweep starting at the layout origin can
        // spend hundreds of milliseconds traversing a narrow letter's bearing.
        // Move the soft edge onto the opening stroke over the first 28 ms.
        // Keep the rest of a split word and every later timestamp intact.
        private readonly double _entry = opening && offset == 0 && width > 0
            ? OpeningStroke(run, width, Math.Min(em * .32, total * .45)) : 0;

        private static double OpeningStroke(GlyphRun glyph, double advance, double feather)
        {
            var ink = glyph.ComputeInkBoundingBox();
            return ink.IsEmpty ? 0 : Math.Clamp(ink.Left + feather * .85, 0, advance);
        }
        // Lift follows the local passage of the highlight, independently of its
        // speed. Long vowels and fast syllables share the same settling time.
        private const double RiseMs = 1500;
        private readonly double _delay = word.DurationMs * offset / Math.Max(1, total)
            + Math.Clamp(word.DurationMs * width / Math.Max(1, total) * 0.5 - 120, 0, 180);
        private readonly double _height = SystemParameters.ClientAreaAnimation ? em * (6.0 / 88) : 0;
        internal bool IsUnsung(double position) =>
            position <= word.StartMs + _duration * offset / Math.Max(1, total);
        private double _lastInk = double.NaN;
        private double _lastMotion = double.NaN;

        internal void Update(double milliseconds)
        {
            double elapsed = milliseconds - word.StartMs;
            // Ink always follows the original QRC interval, including very short syllables.
            double inkTime = Math.Clamp(elapsed, 0, _duration);
            if (inkTime != _lastInk)
            {
                _lastInk = inkTime;
                double feather = Math.Min(em * 0.32, total * 0.45);
                double sweep = inkTime / _duration * (total + feather);
                if (_entry > 0 && sweep < width)
                    sweep += _entry * Math.Min(1, inkTime / 28) * (1 - sweep / width);
                double edge = run.BaselineOrigin.X - offset + sweep;
                Ink.StartPoint = new Point(edge - feather, 0);
                Ink.EndPoint = new Point(edge, 0);
            }

            double t = Math.Clamp(elapsed - _delay, 0, RiseMs);
            if (t == _lastMotion) return;
            _lastMotion = t;
            Motion.Y = -_height * Rise.GetSplineProgress(t / RiseMs);
        }

        internal void Settle()
        {
            double y = Motion.Y;
            Motion.Y = 0;
            if (Math.Abs(y) < 0.01) return;
            Motion.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(y, 0, TimeSpan.FromMilliseconds(340))
                {
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                    FillBehavior = FillBehavior.Stop
                });
        }
    }
}
