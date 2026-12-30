using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Services;
using static CloudLitePlayer.Helpers.HighlightScene;

namespace CloudLitePlayer.Helpers;

// WPF supplies layout, shaping and the standby drawing. While singing in HDR,
// coverage and light travel together in one DirectComposition transaction.
internal sealed partial class HdrHighlights : IDisposable
{
    private readonly HighlightScene _scene;
    private readonly Window _window;
    private readonly double _dpi;
    private float _lyricLight, _coverLight, _broadLight;
    private KaraokeText? _litText;
    private System.Windows.Controls.Border? _fallback, _incoming;
    private float _white;
    private Color _neutral;
    private float _lyricFrom, _coverFrom;
    private long _gainChanged;
    private object? _nextLine;
    private Ink? _nextInk;
    private readonly float[] _coverage = new float[256];
    private Tile? _art;
    private ImageSource? _image;
    private int _artSize;
    private Task<(Half[] Pixels, float Area)>? _artPixels;
    private float _brightArea;
    // Reserve room for the whole slider on this output without baking in an
    // extreme luminance. Slider changes only update composition opacity.
    private float _coverScale = 1;
    private object? _line;
    private Color _accent;
    private readonly List<Ink> _ink = [];
    internal bool HasCover => _scene.IsVisible && _art != null;
    // Reports routing, not measured brightness. A correctly targeted row can
    // emit zero extra light during lead-in, rewind, or rapid scrolling.
    internal bool HasLyric => _scene.IsVisible && _litText is { HasSingingLayout: true };
    internal bool Lights(KaraokeText text) => HasLyric && _litText == text;

    // Relative to the current Windows SDR white, in linear scRGB (80 nits/unit).
    // Keep the old 101–150% cover range for saved profiles, bounded by the panel.
    internal static float Extra(HdrDisplay screen, int boost)
    {
        if (!screen.HasRoom) return 0;
        double range = screen.Peak - screen.PaperWhite;
        int value = Math.Clamp(boost, 0, 150);
        double fraction = value <= 100 ? .85 * value / 100 : .85 + .13 * (value - 100) / 50;
        return (float)(range * fraction / 80);
    }

    internal static float LyricExtra(HdrDisplay screen, int strength, int peakNits = 0)
    {
        if (!screen.HasRoom) return 0;
        double peak = AppSettings.IsManualLyricPeak(peakNits) ? peakNits : screen.Peak;
        double room = peak - screen.PaperWhite;
        return room >= 20 ? (float)(room * Math.Clamp(strength, 0, 100) / 8000) : 0;
    }

    // Reuse the scene, glyph masks and cover texture on a same-monitor white
    // adjustment. Limit decreases immediately and ramp back up over 180 ms.
    internal void SetLevels(HdrDisplay screen, int lyric, int cover, int peakNits, bool initial = false)
    {
        float nextLyric = LyricExtra(screen, lyric, peakNits);
        float white = (float)(screen.PaperWhite / 80);
        if (white != _white)
        {
            _white = white;
            foreach (var ink in _ink) ink.InvalidateGain();
        }
        float nextCover = Extra(screen, cover);
        float required = Math.Max(1, Extra(screen, 150));
        if (_image == null || required > _coverScale)
        {
            if (_image != null) ClearCover();
            _coverScale = required;
        }
        float nextBroad = screen.FullFrame > screen.PaperWhite
            ? (float)((screen.FullFrame - screen.PaperWhite) / 80) : nextCover * .45f;
        nextBroad = Math.Min(nextBroad, nextCover * .65f);
        if (!initial && (_lyricLight, _coverLight, _broadLight) ==
            (nextLyric, nextCover, nextBroad)) return;
        _lyricFrom = initial || nextLyric <= _lyricLight ? 1 : _lyricLight / nextLyric;
        _coverFrom = initial || nextCover <= _coverLight ? 1 : _coverLight / nextCover;
        _gainChanged = Environment.TickCount64;
        HdrInk.Fill(_coverage, nextLyric);
        foreach (var ink in _ink) ink.InvalidateGain();
        _lyricLight = nextLyric;
        if (nextLyric == 0) PrepareNext(null);
        _coverLight = nextCover;
        _broadLight = nextBroad;
    }

    internal HdrHighlights(Window window, IntPtr hwnd, HdrDisplay screen, int lyric, int cover, int peakNits = 0)
    {
        _window = window;
        _dpi = VisualTreeHelper.GetDpi(window).DpiScaleX;
        SetLevels(screen, lyric, cover, peakNits, initial: true);
        _scene = new HighlightScene(hwnd);
    }

    private Matrix3x2 ToWindow(FrameworkElement view)
    {
        var transform = view.TransformToAncestor(_window);
        Point p = transform.Transform(new Point());
        var x = transform.Transform(new Point(1, 0)) - p;
        var y = transform.Transform(new Point(0, 1)) - p;
        return new((float)x.X, (float)x.Y, (float)y.X, (float)y.Y,
            (float)(p.X * _dpi), (float)(p.Y * _dpi));
    }

    // Fill only the original rounded artwork area. The cached visual follows
    // rotation and beat scale via its composition transform, without re-upload.
    private void UpdateCover(FrameworkElement cover, ImageSource? source, double radius)
    {
        int side = (int)Math.Round(cover.ActualWidth * _dpi);
        if (source == null || side < 4 || side > 4096 || _coverLight == 0)
        {
            ClearCover();
            return;
        }
        int size = Math.Min(side, 1024);
        if (_image != source || _artSize != size)
        {
            ClearCover();
            _artSize = size;
            _image = source;
            double corner = Math.Max(0, radius * size / cover.ActualWidth);
            // Keep WPF rasterization on the owning dispatcher. Compute the
            // nonlinear map off-thread; only the current image can be uploaded.
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
                dc.DrawRoundedRectangle(new ImageBrush(source) { Stretch = Stretch.UniformToFill },
                    null, new Rect(0, 0, size, size), corner, corner);
            var pixels = Raster(visual, size, size, 1);
            float scale = _coverScale;
            _artPixels = Task.Run(() =>
            {
                var light = new Half[pixels.Length];
                float area = MapCover(pixels, light, scale);
                return (light, area);
            });
        }
        if (_art == null)
        {
            if (_artPixels is not { IsCompleted: true } pending) return;
            _artPixels = null;
            _art = new(_scene, size, size);
            var mapped = pending.GetAwaiter().GetResult();
            _brightArea = mapped.Area;
            _art.Paint(mapped.Pixels, artwork: true);
        }
        _art.Move(Matrix3x2.CreateScale((float)(cover.ActualWidth * _dpi / size)) * ToWindow(cover));
    }

    private static readonly float[] Linear = Enumerable.Range(0, 256).Select(i =>
        i <= 10 ? i / (255f * 12.92f) : MathF.Pow((i / 255f + .055f) / 1.055f, 2.4f)).ToArray();

    internal static float MapCover(byte[] bgra, Half[] output, float light)
    {
        // Inverse tone mapping, not recovery of detail absent from an SDR file.
        // Apply the same gain to the three linear channels to preserve hue.
        double weight = 0;
        int opaque = 0;
        for (int i = 0; i < bgra.Length; i += 4)
        {
            if (bgra[i+3] != 255) continue;
            float r = Linear[bgra[i+2]], g = Linear[bgra[i+1]], b = Linear[bgra[i]];
            float y = .2126f * r + .7152f * g + .0722f * b;
            float highlight = Smooth((y - .42f) / .53f);
            weight += highlight;
            opaque++;
            float gain = highlight * Smooth((y - .36f) / .59f) * light;
            output[i] = (Half)(r * gain);
            output[i+1] = (Half)(g * gain);
            output[i+2] = (Half)(b * gain);
        }
        return opaque == 0 ? 0 : Smooth(((float)(weight / opaque) - .08f) / .52f);
    }

    // The timed glyph mask already starts dark and follows the first word.
    // Gating its gain by the scroll distance hid the opening syllable.
    internal static float TimedLight(double msLeft) => Smooth((float)(msLeft / 100));

    // LRC lights every glyph at once. Start ramping with the incoming row
    // and reach full light halfway through its motion, independent of DPI,
    // wrapped height and the length of the next cue. Only fade the extra
    // light, never the base drawing.
    internal static float LineLight(double msLeft, double progress) =>
        Smooth((float)(msLeft / 160)) * Smooth((float)(progress * 2));

    private static float Smooth(float t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static byte[] Raster(DrawingVisual visual, int width, int height, double scale)
    {
        var target = new RenderTargetBitmap(width, height, scale * 96, scale * 96, PixelFormats.Pbgra32);
        target.Render(visual);
        var data = new byte[width * height * 4];
        target.CopyPixels(data, width * 4, 0);
        return data;
    }

    // Pre-raster only the leading run of the next timed row at dispatcher idle.
    // No composition visual is allocated until that exact layout becomes active.
    internal void PrepareNext(KaraokeText.Prepared? next)
    {
        if (_lyricLight <= 0) next = null;
        if (next == _nextLine) return;
        _nextInk = null;
        _nextLine = next;
        if (next == null) return;
        foreach (var (run, slice) in next.Parts)
        {
            var bounds = run.ComputeInkBoundingBox();
            if (bounds.IsEmpty) continue;
            bounds.Offset(run.BaselineOrigin.X, run.BaselineOrigin.Y);
            if (bounds.Width * bounds.Height * _dpi * _dpi > 128_000) break;
            var ink = new Ink(bounds, run, slice);
            if (ink.Rasterize(next.Layout, _dpi, 0, 0)) _nextInk = ink;
            break;
        }
    }

    private KaraokeText? UpdateLyric(KaraokeText? text, float opacity, float gain, float baseOpacity)
    {
        if (_lyricLight == 0 || text is not { HasSingingLayout: true, IsVisible: true,
            HighlightLayout: { } layout, Highlight: SolidColorBrush accent,
            Foreground: SolidColorBrush neutral, FallbackHost: not null } ||
            !text.IsArrangeValid || !text.IsMeasureValid)
        {
            ClearLine();
            return null;
        }

        var transform = ToWindow(text);
        // The transform already tracks the active line's 0.92 -> 1 focus
        // animation. Scaling its light again would delay the first syllable.
        if (accent.Color.ScA < .95f || accent.Opacity < 1)
        {
            ClearLine();
            return null;
        }
        var parts = text.HighlightRuns;
        // OnRender may still be shaping the new syllables. Never substitute
        // an all-white line for a timed line during its first frame.
        if (text.DataContext is Models.LyricLine { Words.Count: > 0 } &&
            (parts == null || parts.Layout != layout || parts.Parts.Count == 0))
        {
            ClearLine();
            return null;
        }
        // Each run owns a base surface and possibly a light surface. Bound
        // allocations for malformed timing data and keep the complete WPF row.
        if (parts != null && parts.Parts.Count + parts.StaticParts.Count > 256)
        {
            ClearLine();
            return null;
        }
        object key = (object?)parts ?? layout;
        if (_line != key || _accent != accent.Color || _neutral != neutral.Color)
        {
            ClearLine();
            _line = key;
            _accent = accent.Color;
            _neutral = neutral.Color;
            if (parts is { Parts.Count: > 0 })
            {
                // Punctuation and other untimed runs remain visible without added light.
                foreach (var item in parts.StaticParts)
                    if (!item.Bounds.IsEmpty) _ink.Add(new Ink(item.Bounds, null, null, item));
                foreach (var (run, slice) in parts.Parts)
                {
                    var bounds = run.ComputeInkBoundingBox();
                    if (bounds.IsEmpty) continue;
                    bounds.Offset(run.BaselineOrigin.X, run.BaselineOrigin.Y);
                    if (key == _nextLine && _nextInk != null)
                    {
                        _ink.Add(_nextInk);
                        _nextInk = null;
                        _nextLine = null;
                    }
                    else _ink.Add(new Ink(bounds, run, slice));
                }
            }
            else
                _ink.Add(new Ink(new Rect(0, 0, layout.Width, layout.Height), null, null));
        }
        foreach (var ink in _ink)
        {
            if (ink.Update(this, layout, transform, text.HighlightPosition, opacity, gain, baseOpacity)) continue;
            // Keep the entire row at SDR if any run could not be prepared.
            ClearLine();
            return null;
        }
        return _ink.Count == 0 ? null : text;
    }

    private sealed partial class Ink(Rect bounds, GlyphRun? run, KaraokeText.Slice? slice, Drawing? untimed = null)
    {
        private Tile? _base;
        private Half[] _basePixels = [];
        private Tile? _tile;
        private int _w, _h, _x, _y;
        private float _phaseX, _phaseY;
        private byte[] _mask = [];
        private Half[] _rgba = [];
        private float _edge = float.NaN, _gain;
        internal void InvalidateGain() => _edge = float.NaN;

        internal void Clear()
        {
            _base?.Dispose();
            _base = null;
            _tile?.Dispose();
            _tile = null;
            _edge = float.NaN;
        }

        internal bool Rasterize(FormattedText layout, double scale, float phaseX, float phaseY)
        {
            _phaseX = phaseX;
            _phaseY = phaseY;
            _x = (int)Math.Floor(bounds.X * scale) - 2;
            _y = (int)Math.Floor(bounds.Y * scale) - 2;
            _w = (int)Math.Ceiling(bounds.Right * scale) - _x + 2;
            _h = (int)Math.Ceiling(bounds.Bottom * scale) - _y + 2;
            if (_w <= 0 || _h <= 0 || (long)_w * _h > 3_000_000) return false;
            var glyph = new DrawingVisual();
            TextOptions.SetTextRenderingMode(glyph, TextRenderingMode.Grayscale);
            TextOptions.SetTextHintingMode(glyph, TextHintingMode.Animated);
            using (var dc = glyph.RenderOpen())
            {
                dc.PushTransform(new TranslateTransform((_phaseX - _x) / scale, (_phaseY - _y) / scale));
                if (untimed != null) dc.DrawDrawing(untimed);
                else if (run == null) dc.DrawText(layout, new Point());
                else dc.DrawGlyphRun(Brushes.White, run);
                dc.Pop();
            }
            _mask = Raster(glyph, _w, _h, scale);
            _basePixels = new Half[_mask.Length];
            if (untimed == null) _rgba = new Half[_mask.Length];
            HdrInk.ProtectEdges(_mask, _w, scale);
            return true;
        }

        internal bool Update(HdrHighlights owner, FormattedText layout, Matrix3x2 matrix,
            double ms, float opacity, float gain, float baseOpacity)
        {
            double scale = owner._dpi;
            float lift = (float)((slice?.Motion.Y ?? 0) * scale);
            if (_base == null)
            {
                if (_mask.Length == 0 && !Rasterize(layout, scale,
                    matrix.M31 - MathF.Round(matrix.M31),
                    matrix.M32 + lift - MathF.Round(matrix.M32 + lift))) return false;
                _base = new Tile(owner._scene, _w, _h, glyphBase: true);
            }

            var pose = GlyphTransform(matrix, _x - _phaseX, _y - _phaseY, lift);
            _base.Move(pose);
            _base.SetOpacity(baseOpacity);
            // Only allocate light for a run that has started. On rewind, explicitly
            // paint the previous light black even though its base is still visible.
            if (_tile == null && untimed == null && slice?.IsUnsung(ms) != true)
            {
                _tile = new Tile(owner._scene, _w, _h);
                InvalidateGain();
            }
            _tile?.Move(pose);
            _tile?.SetOpacity(opacity);
            float feather = slice == null ? 1 : Math.Max(1, (float)((slice.Ink.EndPoint.X - slice.Ink.StartPoint.X) * scale));
            // Clamp both ends so the rest of a long line can stay GPU-resident.
            float edge = slice == null ? _w + feather : slice.IsUnsung(ms) ? 0 :
                Math.Clamp((float)(slice.Ink.EndPoint.X * scale - _x + _phaseX), 0, _w + feather);
            if (edge == _edge && _gain == gain) return true;
            _edge = edge;
            _gain = gain;
            var c = owner._accent;
            var accent = new Vector3(c.ScR, c.ScG, c.ScB) * c.ScA;
            var n = owner._neutral;
            var neutral = new Vector3(n.ScR, n.ScG, n.ScB);
            // Alpha is the unmodified grayscale WPF mask. Only the light uses
            // the thin-stroke protection in B. No light outside the glyph.
            for (int x = 0; x < _w; x++)
            {
                float sung = untimed == null ? Math.Clamp((edge - x - .5f) / feather, 0, 1) : 0;
                float dim = untimed == null ? 119f / 255f : 1;
                float alpha = dim + (1 - dim) * sung;
                var ink = Vector3.Lerp(neutral * dim, accent, sung) * owner._white;
                float level = gain * Smooth(sung);
                for (int i = x * 4; i < _mask.Length; i += _w * 4)
                {
                    if (_mask[i+3] == 0) continue;
                    float a = _mask[i+3] / 255f;
                    _basePixels[i] = (Half)(a * ink.X);
                    _basePixels[i+1] = (Half)(a * ink.Y);
                    _basePixels[i+2] = (Half)(a * ink.Z);
                    _basePixels[i+3] = (Half)(a * alpha);
                    if (_tile == null || _mask[i] == 0) continue;
                    var color = accent * (level * owner._coverage[_mask[i]]);
                    _rgba[i] = (Half)color.X;
                    _rgba[i+1] = (Half)color.Y;
                    _rgba[i+2] = (Half)color.Z;
                }
            }
            _base.Paint(_basePixels);
            _tile?.Paint(_rgba);
            return true;
        }
    }

    internal static Matrix3x2 GlyphTransform(Matrix3x2 row, float x, float y, float lift) =>
        Matrix3x2.CreateTranslation(x, y + lift) * row;

    // Change owner only after committing every run. If preparation fails,
    // the entire WPF row, including unsung text, stays available.
    // UpdateActiveLyric may run after our Rendering callback. Transfer the
    // WPF host at the binding change, not a tick after it has drawn a second
    // sharp, moving copy. Never stage an unmeasured or off-screen row.
    internal void StageIncoming(KaraokeText? next)
    {
        // Restore the old host in the very same WPF transaction as the
        // IsActive change, before the next composition callback can run.
        if (_fallback != null) _fallback.Opacity = 1;
        if (_incoming != null) _incoming.Opacity = 1;
        _incoming = null;
        if (_litText == null || !_scene.IsVisible || next == null || next == _litText ||
            !next.IsVisible || !next.IsArrangeValid || next.ActualHeight <= 0) return;
        if (next.FallbackHost is { } host)
        {
            // Until the transaction succeeds keep the same low-contrast
            // standby as an unfocused row, even during a stalled presentation.
            _incoming = host;
            host.Opacity = .25;
        }
    }

    private void SetOwner(KaraokeText? ready, bool returning = false)
    {
        var host = ready?.FallbackHost;
        if (_incoming != null && _incoming != host) _incoming.Opacity = 1;
        _incoming = null;
        if (_fallback != null && _fallback != host) _fallback.Opacity = 1;
        _fallback = host;
        if (host != null)
        {
            double value = returning ? 1 : 0;
            if (host.Opacity != value) host.Opacity = value;
        }
        _litText = ready;
    }

    // Implemented only by the isolated HDR checks.
    partial void ObserveLyricLight(KaraokeText? ready, float opacity);

    internal void Render(FrameworkElement cover, ImageSource? source, double radius, KaraokeText? text,
        float lyricOpacity = 1, float coverOpacity = 1, float baseOpacity = 1, bool returning = false)
    {
        if (text == null && source == null) PrepareNext(null);
        UpdateCover(cover, source, radius);
        float progress = Smooth((Environment.TickCount64 - _gainChanged) / 180f);
        float coverGain = _coverLight + (_broadLight - _coverLight) * _brightArea;
        _art?.SetOpacity(coverOpacity * (coverGain / _coverScale) * (_coverFrom + (1 - _coverFrom) * progress));
        var ready = UpdateLyric(text, lyricOpacity, _lyricLight * (_lyricFrom + (1 - _lyricFrom) * progress), baseOpacity);
        _scene.SetVisible(true);
        _scene.Commit();
        SetOwner(ready, returning);
        ObserveLyricLight(ready, lyricOpacity);
    }

    internal void Hide()
    {
        // Keep the device and surfaces warm under a transient flyout. Commit
        // new positions and any new song before making them visible again.
        _scene.SetVisible(false);
        _scene.Commit();
        SetOwner(null);
    }

    private void ClearCover()
    {
        _art?.Dispose();
        _art = null;
        _image = null;
        _artPixels = null;
    }

    private void ClearLine()
    {
        foreach (var ink in _ink) ink.Clear();
        _ink.Clear();
        _line = null;
    }

    public void Dispose()
    {
        SetOwner(null);
        ClearCover();
        ClearLine();
        _scene.Dispose();
    }
}
