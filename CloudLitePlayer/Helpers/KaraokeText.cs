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

    // A single owner for the singing glyphs. Keep the SDR drawing available
    // for comparison, occlusion and device loss, but detach its commands while
    // the HWND's scRGB surface contains the complete ink. Untimed punctuation,
    // annotations and the outgoing row remain ordinary WPF content.
    private DrawingGroup? _inkSlot, _sdrInk;
    internal bool CanEmbedInk => Singing && _paintedLayout != null && _sdrInk != null;
    internal bool HasEmbeddedInk => _inkSlot is { Children.Count: 0 };

    internal void SetEmbeddedInk(bool embedded)
    {
        if (_inkSlot == null || _sdrInk == null || embedded == HasEmbeddedInk) return;
        if (embedded) _inkSlot.Children.Clear();
        else _inkSlot.Children.Add(_sdrInk);
    }

    private DrawingContext OpenSingingInk(DrawingContext target, bool embedded)
    {
        _inkSlot = new DrawingGroup();
        _sdrInk = new DrawingGroup();
        if (!embedded) _inkSlot.Children.Add(_sdrInk);
        target.DrawDrawing(_inkSlot);
        return _sdrInk.Open();
    }

    // Keep the final sung colour until the row has dimmed. Both LRC and
    // time-aligned lines use the same handoff. Only outgoing rows animate.
    private Color? _paintedHighlight;
    private double _lastPosition;
    private Brush? _exitTarget;
    private SolidColorBrush? _exitInk, _exitUnsung;

    private static SolidColorBrush FadeToNeutral(Color from, Color to)
    {
        var ink = new SolidColorBrush(from);
        var fade = new ColorAnimation(to, TimeSpan.FromMilliseconds(145))
        {
            BeginTime = TimeSpan.FromMilliseconds(LyricDepthPresenter.FadeMilliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        fade.Completed += (_, _) =>
        {
            ink.Color = to;
            ink.BeginAnimation(SolidColorBrush.ColorProperty, null);
        };
        ink.BeginAnimation(SolidColorBrush.ColorProperty, fade);
        return ink;
    }

    private void ResetExitInk()
    {
        _paintedHighlight = null;
        _exitInk = _exitUnsung = null;
        _exitTarget = null;
    }

    private void SetRestingInk(FormattedText layout)
    {
        if (_paintedHighlight is Color from && Foreground is SolidColorBrush neutral &&
            from != neutral.Color && IsVisible && IsLoaded)
        {
            _exitTarget = Foreground;
            _exitInk = FadeToNeutral(from, neutral.Color);
        }
        _paintedHighlight = null;
        if (_exitInk?.HasAnimatedProperties != true || _exitTarget != Foreground)
        {
            ResetExitInk();
            layout.SetForegroundBrush(Foreground);
            return;
        }

        layout.SetForegroundBrush(_exitInk);
        // Overlapping cues can switch lines before all the words were sung.
        // Keep the unsung tail dim throughout the handoff.
        if (DataContext is not LyricLine { Words.Count: > 0 } line ||
            Foreground is not SolidColorBrush normal) return;
        foreach (var word in line.Words)
        {
            if (word.StartMs < _lastPosition) continue;
            var c = normal.Color;
            _exitUnsung ??= FadeToNeutral(Color.FromArgb(119, c.R, c.G, c.B), normal.Color);
            layout.SetForegroundBrush(_exitUnsung, word.Offset, word.Length);
        }
    }

    public KaraokeText()
    {
        Focusable = false;
        DataContextChanged += (_, _) =>
        {
            SetEmbeddedInk(false);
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
        bool embedded = HasEmbeddedInk;
        _inkSlot = _sdrInk = null;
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
                            Brush brush = _exitInk ?? Foreground;
                            if (slice.IsUnsung(_lastPosition) && Foreground is SolidColorBrush neutral)
                            {
                                // Even identical accent and base colours need an
                                // opacity transition on the unsung syllables.
                                var c = neutral.Color;
                                brush = _exitUnsung ??= FadeToNeutral(Color.FromArgb(119, c.R, c.G, c.B), c);
                            }
                            dc.DrawGlyphRun(brush, run);
                            dc.Pop();
                        }
                        return;
                    }
                }
                if (Singing)
                {
                    using var ink = OpenSingingInk(dc, embedded);
                    ink.DrawText(_layout, new Point());
                }
                else dc.DrawText(_layout, new Point());
            }
            return;
        }

        var ready = Clock.Next;
        if (ready?.Layout != _layout) ready = Shape(_layout, line);
        else Clock.Next = null;
        _singingRuns = ready;
        foreach (var item in ready.StaticParts) dc.DrawDrawing(item);
        using var paint = OpenSingingInk(dc, embedded);
        foreach (var (run, slice) in ready.Parts)
        {
            var lit = (Highlight as SolidColorBrush)?.Color ?? (Foreground as SolidColorBrush)?.Color ?? Colors.White;
            var dim = (Foreground as SolidColorBrush)?.Color ?? Colors.White;
            slice.Ink.GradientStops[0].Color = lit;
            slice.Ink.GradientStops[1].Color = Color.FromArgb(119, dim.R, dim.G, dim.B);
            paint.PushTransform(slice.Motion);
            paint.DrawGlyphRun(slice.Ink, run);
            paint.Pop();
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
            var slice = new Slice(run, word, width, offset, widths[word], FontSize);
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

    internal sealed class Slice(GlyphRun run, LyricWord word, double width, double offset, double total, double em)
    {
        internal readonly TranslateTransform Motion = new();
        private static readonly KeySpline Rise = MakeRise();
        private static KeySpline MakeRise()
        {
            var curve = new KeySpline(0.174, 0, 0.243, 1);
            curve.Freeze();
            return curve;
        }
        internal readonly LinearGradientBrush Ink = new(Colors.White, Color.FromArgb(119, 255, 255, 255), 0)
        {
            MappingMode = BrushMappingMode.Absolute
        };
        private readonly double _duration = Math.Max(1, word.DurationMs);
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
                double edge = run.BaselineOrigin.X - offset + inkTime / _duration * (total + feather);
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
