using System.Globalization;
using System.Windows;
using System.Windows.Media;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Helpers;

/// <summary>
/// The window owns the media clock. Only placement and ink change on a tick;
/// text shaping, outlines and shadow pens are retained until the layout changes.
/// </summary>
public sealed class DesktopLyricText : FrameworkElement
{
    private readonly record struct LyricStyle(FontFamily Font, double Size, int Weight, double Tracking,
        Color Sung, Color Unlit, double Outline, double Shadow, string Effect, string Overflow,
        TextAlignment Alignment, bool Singing, bool Wrap, bool Reduce);

    private LyricStyle _style = new(SystemFonts.MessageFontFamily, 32, 600, 0, Colors.White,
        Color.FromArgb(146, 255, 255, 255), 0, .7, "Lift", "Smart", TextAlignment.Center, false, false, false);
    private IReadOnlyList<LyricWord> _words = [];
    private double _start, _end, _time, _layoutWidth = -1, _padding, _rise, _width, _height;
    private readonly TranslateTransform _pan = new();
    private double _overflow;
    private Pen? _border, _shadow;
    private Brush? _shadowInk;
    private TranslateTransform? _drop;
    private List<Part> _parts = [];

    public DesktopLyricText()
    {
        ClipToBounds = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
        // Native Grayscale GlyphRuns have different grid fitting from TextBlock.
        // Low DPI benefits from the hinted stems of the bundled typeface.
        TextOptions.SetTextHintingMode(this, TextHintingMode.Fixed);
    }

    public string Text { get; private set; } = "";
    public FontFamily FontFamily => _style.Font;
    public double FontSize => _style.Size;
    internal bool NeedsAnimation => Text.Length > 0 &&
        ((_style.Singing && _words.Count > 0) || (_overflow > .01 && _end > _start));
    internal IReadOnlyList<Part> Parts => _parts;
    internal double LineScale { get; private set; } = 1;
    internal Vector Origin => new(_pan.X, _pan.Y);
    internal Color Accent => _style.Sung;
    internal bool Singing => _style.Singing;

    internal void Configure(DesktopLyricsOptions options, FontFamily family, double fontSize, Color sung,
        TextAlignment alignment, bool active, bool wrap = false, bool translation = false)
    {
        var style = new LyricStyle(family, Math.Clamp(fontSize, 1, 512), Math.Clamp(options.Weight, 1, 999),
            Math.Clamp(options.Spacing, 0, 20), sung, ParseColor(options.UnsungColor),
            Math.Clamp(options.Outline, 0, 12), Math.Clamp(options.Shadow, 0, 1),
            options.Effect, options.Layout == "Game" ? "Shrink" : options.LongLine, alignment,
            active && !translation && options.Layout != "Game", wrap,
            options.ReducedMotion || !SystemParameters.ClientAreaAnimation);
        if (_style == style) return;
        _style = style;
        ResetLayout();
    }

    private static Color ParseColor(string value)
    {
        if (value is { Length: 7 or 9 } && value[0] == '#' &&
            uint.TryParse(value.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            return Color.FromArgb(value.Length == 7 ? (byte)255 : (byte)(rgb >> 24),
                (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        return Color.FromArgb(146, 255, 255, 255);
    }

    internal void SetLine(string text, IReadOnlyList<LyricWord>? words, double startMs, double endMs)
    {
        // Preserve UTF-16 offsets even for embedded CRLFs from third-party lyrics.
        text = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace('\u2028', ' ').Replace('\u2029', ' ');
        _start = startMs;
        _end = endMs;
        words ??= Array.Empty<LyricWord>();
        if (Text == text && (ReferenceEquals(_words, words) || _words.SequenceEqual(words)))
        {
            ShowPosition(_time);
            return;
        }
        Text = text;
        _words = words;
        ResetLayout();
    }

    private void ResetLayout()
    {
        _layoutWidth = -1;
        _parts = [];
        _width = _height = _overflow = 0;
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ResetLayout();
    }

    // Shaping is performed once per paragraph. A mark links fallback runs
    // and wrapped fragments of a word to a shared sweep in advance units.
    private sealed class Mark(LyricWord? word)
    {
        internal LyricWord? Word => word;
        internal double Advance;
    }

    private void Shape(double viewport)
    {
        double wrapWidth = _style.Wrap ? viewport : double.PositiveInfinity;
        if (_layoutWidth == wrapWidth) return;
        TextOptions.SetTextHintingMode(this, PlayerFonts.IsLowDpi(VisualTreeHelper.GetDpi(this))
            ? TextHintingMode.Fixed : TextHintingMode.Animated);
        _layoutWidth = wrapWidth;
        _parts = [];
        _width = _height = _overflow = 0;
        if (Text.Length == 0) return;

        double em = _style.Size;
        _rise = _style.Singing && !_style.Reduce && _words.Count != 0
            ? _style.Effect switch { "Lift" => em * (6.0 / 88), "Immersive" => em * .115, _ => 0 }
            : 0;
        double shadow = _style.Shadow;
        double drop = shadow > 0 ? Math.Max(1, em * .052) : 0;
        _padding = Math.Ceiling(_style.Outline + drop * 1.6 + 1);
        var typeface = new Typeface(_style.Font, FontStyles.Normal,
            FontWeight.FromOpenTypeWeight(_style.Weight), FontStretches.Normal);
        var text = new FormattedText(Text, CultureInfo.CurrentUICulture, FlowDirection, typeface,
            em, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            Trimming = TextTrimming.None,
            MaxTextWidth = Math.Clamp((wrapWidth - 2 * _padding) /
                (1 + Math.Max(0, _style.Tracking) / (em * .7)), 1, 100000)
        };

        var tags = new Dictionary<Brush, Mark>();
        var marks = new Dictionary<LyricWord, Mark>();
        bool animate = _style.Singing && _words.Count != 0;
        if (animate || _style.Tracking != 0)
        {
            // Do not cut a surrogate pair, variation selector, accent or joined emoji.
            var starts = StringInfo.ParseCombiningCharacters(Text);
            int next = 0;
            for (int i = 0; i < starts.Length;)
            {
                int begin = starts[i++];
                while (next < _words.Count && (_words[next].Length <= 0 ||
                    _words[next].Offset < 0 || (long)_words[next].Offset + _words[next].Length <= begin))
                    next++;
                Mark mark = new(null);
                int end = Text.Length;
                if (animate && next < _words.Count)
                {
                    var word = _words[next];
                    if (word.Offset > begin) end = word.Offset;
                    else
                    {
                        if (!marks.TryGetValue(word, out var tagged)) marks[word] = tagged = new(word);
                        mark = tagged;
                        end = (int)Math.Min(Text.Length, (long)word.Offset + word.Length);
                    }
                }
                bool split = _style.Tracking != 0 || (_rise > 0 && IsHan(Text[begin]));
                if (!split)
                    while (i < starts.Length && starts[i] < end && (_rise == 0 || !IsHan(Text[starts[i]]))) i++;
                int stop = i == starts.Length ? Text.Length : starts[i];
                var brush = new SolidColorBrush(Colors.White);
                tags.Add(brush, mark);
                text.SetForegroundBrush(brush, begin, stop - begin);
            }
        }

        var drawing = new DrawingGroup();
        using (var dc = drawing.Open()) dc.DrawText(text, new Point());
        var runs = new List<(GlyphRun Run, Mark Mark, double Left, double Width, double Offset)>();
        Collect(drawing);
        _height = text.Height + _padding * 2 + _rise;
        var foreground = new SolidColorBrush(_style.Sung);
        foreground.Freeze();
        _border = _style.Outline > 0 ? Edge(220, _style.Outline * 2) : null;
        _shadow = shadow > 0 ? Edge((byte)(56 * shadow), 2 * _style.Outline + drop * 1.35) : null;
        _shadowInk = shadow > 0 ? new SolidColorBrush(Color.FromArgb((byte)(140 * shadow), 0, 0, 0)) : null;
        _drop = new TranslateTransform(0, drop);

        foreach (var row in runs.GroupBy(x => x.Run.BaselineOrigin.Y))
        {
            int index = 0;
            double left = double.PositiveInfinity, right = double.NegativeInfinity;
            int first = _parts.Count;
            foreach (var (run, mark, x, width, offset) in row.OrderBy(r => r.Left))
            {
                double shift = index++ * _style.Tracking;
                var part = new Part(run, x, width, mark.Word, offset, mark.Advance, foreground,
                    _style.Unlit, _rise, em * (_style.Effect switch { "Sweep" => .055, "Soft" => .65, _ => .32 }));
                if (_shadow != null || _border != null) part.Outline = run.BuildGeometry();
                part.Motion.X = shift;
                part.Motion.Y = _rise;
                left = Math.Min(left, x + shift);
                right = Math.Max(right, x + width + shift);
                if (!part.Bounds.IsEmpty)
                {
                    left = Math.Min(left, part.Bounds.Left + shift);
                    right = Math.Max(right, part.Bounds.Right + shift);
                }
                _parts.Add(part);
            }
            double length = right - left;
            _width = Math.Max(_width, length);
            for (int j = first; j < _parts.Count; j++)
            {
                var part = _parts[j];
                part.Motion.X -= left;
                part.RowWidth = length;
            }
        }
        foreach (var part in _parts) part.Motion.X += Align(_width - part.RowWidth);
        _width += _padding * 2;
        return;

        static bool IsHan(char c) => c is >= '\u3400' and <= '\u9fff';

        static Pen Edge(byte alpha, double thickness)
        {
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(alpha, 0, 0, 0)), thickness)
                { LineJoin = PenLineJoin.Round };
            pen.Freeze();
            return pen;
        }

        void Collect(Drawing item)
        {
            if (item is DrawingGroup group)
            {
                foreach (var child in group.Children) Collect(child);
            }
            else if (item is GlyphRunDrawing glyph && glyph.GlyphRun is { } run)
            {
                var mark = tags.GetValueOrDefault(glyph.ForegroundBrush) ?? new Mark(null);
                double advance = run.AdvanceWidths.Sum();
                double x = run.BaselineOrigin.X - ((run.BidiLevel & 1) == 1 ? advance : 0);
                runs.Add((run, mark, x, advance, mark.Advance));
                mark.Advance += advance;
            }
        }
    }

    private double Align(double spare) => _style.Alignment switch
    {
        TextAlignment.Left => 0,
        TextAlignment.Right => spare,
        _ => spare * .5
    };

    private double Fit(double width)
    {
        if (_width <= width || _width <= 0) return 1;
        double scale = width / _width;
        if (_style.Wrap || _style.Reduce || _style.Overflow == "Shrink") return scale;
        return _style.Overflow == "Smart" ? Math.Max(.78, scale) : 1;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Shape(availableSize.Width);
        double scale = Fit(availableSize.Width);
        // The owning window decides whether to attach the rendering clock
        // immediately after Measure, before WPF arranges the Canvas children.
        _overflow = Math.Max(0, _width * scale - availableSize.Width);
        return new Size(Math.Min(availableSize.Width, _width * scale), _height * scale);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Shape(finalSize.Width);
        LineScale = Math.Min(Fit(finalSize.Width), _height > 0 ? finalSize.Height / _height : 1);
        _overflow = Math.Max(0, _width * LineScale - finalSize.Width);
        _pan.Y = (finalSize.Height - _height * LineScale) / 2 + _padding * LineScale;
        _pan.X = Align(Math.Max(0, finalSize.Width - _width * LineScale)) + _padding * LineScale;
        Position(_time, finalSize.Width);
        return finalSize;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_parts.Count == 0 || LineScale <= 0) return;
        ShowPosition(_time);
        dc.PushTransform(_pan);
        dc.PushTransform(new ScaleTransform(LineScale, LineScale));
        if (_shadow != null)
        {
            dc.PushTransform(_drop!);
            foreach (var part in _parts)
            {
                dc.PushTransform(part.Motion);
                dc.DrawGeometry(_shadowInk, _shadow, part.Outline);
                dc.Pop();
            }
            dc.Pop();
        }
        foreach (var part in _parts)
        {
            dc.PushTransform(part.Motion);
            if (_border != null) dc.DrawGeometry(null, _border, part.Outline);
            dc.DrawGlyphRun(part.Ink, part.Run);
            dc.Pop();
        }
        dc.Pop();
        dc.Pop();
    }

    private double Fraction() => Math.Clamp((_time - _start) / Math.Max(1, _end - _start), 0, 1);

    internal void ShowPosition(double ms) => Position(ms, RenderSize.Width);

    private void Position(double ms, double viewportWidth)
    {
        if (!double.IsFinite(ms)) return;
        _time = ms;
        double cursor = double.NegativeInfinity;
        bool timed = false;
        foreach (var part in _parts)
        {
            if (part.Word == null) continue;
            part.Update(ms);
            timed = true;
            if (part.Seen) cursor = Math.Max(cursor, part.Cursor);
        }
        if (_overflow <= .01 || _end <= _start) return;
        double offset = _overflow * Fraction();
        if (_style.Overflow != "Scroll")
        {
            // Follow the actual ink, not the fraction of UTF-16 code units.
            double focus = timed ? Math.Max(0, cursor) : (_width - 2 * _padding) * Fraction();
            offset = Math.Clamp((_padding + focus) * LineScale - viewportWidth * .5, 0, _overflow);
        }
        _pan.X = _padding * LineScale - offset;
    }

    internal sealed class Part
    {
        internal readonly GlyphRun Run;
        internal readonly Rect Bounds;
        internal readonly LyricWord? Word;
        internal readonly TranslateTransform Motion = new();
        internal readonly Brush Ink;
        internal Geometry? Outline;
        internal double RowWidth;
        internal bool Seen { get; private set; }
        internal double Cursor { get; private set; }
        internal readonly bool Rtl;
        private readonly double _x, _width, _offset, _total, _rise, _blend;
        private double _progress = double.NaN, _lift = double.NaN;

        internal Part(GlyphRun run, double x, double width, LyricWord? word, double offset, double total,
            Brush sung, Color dim, double rise, double feather)
        {
            Run = run;
            var bounds = run.ComputeInkBoundingBox();
            if (!bounds.IsEmpty) bounds.Offset(run.BaselineOrigin.X, run.BaselineOrigin.Y);
            Bounds = bounds;
            Word = word;
            Rtl = (run.BidiLevel & 1) != 0;
            _x = x;
            _width = width;
            _offset = offset;
            _total = Math.Max(.001, total);
            _rise = rise;
            _blend = Math.Max(.01, Math.Min(feather, _total * .45));
            Seen = word == null;
            Ink = word == null ? sung : new LinearGradientBrush(((SolidColorBrush)sung).Color, dim, 0)
                { MappingMode = BrushMappingMode.Absolute };
        }

        internal void Update(double ms)
        {
            if (Word is not { } word) return;
            double duration = Math.Max(1, word.DurationMs);
            double elapsed = ms - word.StartMs;
            double progress = Math.Clamp(elapsed / duration, 0, 1);
            Seen = progress * _total > _offset;
            Cursor = _x + Motion.X + Math.Clamp(progress * _total - _offset, 0, _width);
            if (_progress != progress)
            {
                _progress = progress;
                var ink = (LinearGradientBrush)Ink;
                double edge = (_total + _blend) * progress - _offset;
                // At both endpoints include overhanging accents and italic side bearings.
                if (!Bounds.IsEmpty && progress == 0)
                    edge = Math.Min(edge, Rtl ? _x + _width - Bounds.Right : Bounds.Left - _x);
                if (!Bounds.IsEmpty && progress == 1)
                    edge = Math.Max(edge, _blend + (Rtl ? _x + _width - Bounds.Left : Bounds.Right - _x));
                double x = Rtl ? _x + _width - edge : _x + edge;
                ink.StartPoint = new Point(x + (Rtl ? _blend : -_blend), 0);
                ink.EndPoint = new Point(x, 0);
            }
            if (_rise <= 0) return;
            double lift = Math.Clamp((elapsed - duration * _offset / _total) / 1200, 0, 1);
            if (lift == _lift) return;
            _lift = lift;
            Motion.Y = _rise * (1 - lift * lift * (3 - 2 * lift));
        }
    }
}
