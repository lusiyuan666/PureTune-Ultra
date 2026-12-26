using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Services;
using static CloudLitePlayer.Helpers.HighlightScene;

namespace CloudLitePlayer.Helpers;

// WPF remains the source of layout, coverage and motion. HDR contributes
// additive light (alpha zero), so it never replaces the glass or the SDR base.
internal sealed class HdrHighlights : IDisposable
{
    private readonly HighlightScene _scene;
    private readonly Window _window;
    private readonly double _dpi;
    private readonly float _lyricLight, _coverLight;
    private readonly float[] _coverage = new float[256];
    private Tile? _art;
    private ImageSource? _image;
    private int _artSize;
    private Task<Half[]>? _artPixels;
    private object? _line;
    private Color _accent;
    private readonly List<Ink> _ink = [];
    internal bool HasCover => _art != null;
    internal bool HasLyric => _ink.Any(i => i.Visible);

    // Windows scRGB uses 80 cd/m² per unit. Keep headroom for compositing.
    internal static float Extra(HdrDisplay screen, int boost) =>
        screen.Enabled ? (float)Math.Max(0, Math.Min(screen.PaperWhite * boost / 100,
            0.90 * screen.Peak - screen.PaperWhite) / 80) : 0;

    // SDR already contributes paper white. Only add available headroom
    // in linear scRGB. This targets signal luminance, not panel output.
    internal static float LyricExtra(HdrDisplay screen, int strength, int peakNits = 0)
    {
        // Manual targets are scRGB content levels. Only the display can
        // decide how much of an over-range highlight to map or clip.
        double automatic = Math.Min(screen.Peak, 1000);
        if (!screen.Enabled || automatic - screen.PaperWhite < 20) return 0;
        double peak = AppSettings.IsManualLyricPeak(peakNits) ? peakNits : automatic;
        double room = peak - screen.PaperWhite;
        return room >= 20
            ? (float)(room * Math.Clamp(strength, 0, 100) / 8000) : 0;
    }

    internal HdrHighlights(Window window, IntPtr hwnd, HdrDisplay screen, int lyric, int cover, int peakNits = 0)
    {
        _window = window;
        _dpi = VisualTreeHelper.GetDpi(window).DpiScaleX;
        _lyricLight = LyricExtra(screen, lyric, peakNits);
        HdrInk.Fill(_coverage, _lyricLight);
        _coverLight = Extra(screen, Math.Clamp(cover, 0, 150));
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
            float boost = _coverLight;
            // Keep WPF rasterization on the owning dispatcher. Compute the
            // nonlinear map off-thread; only the current image can be uploaded.
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
                dc.DrawRoundedRectangle(new ImageBrush(source) { Stretch = Stretch.UniformToFill },
                    null, new Rect(0, 0, size, size), corner, corner);
            var pixels = Raster(visual, size, size, 1);
            _artPixels = Task.Run(() =>
            {
                var light = new Half[pixels.Length];
                MapCover(pixels, light, boost);
                return light;
            });
        }
        if (_art == null)
        {
            if (_artPixels is not { IsCompleted: true } pending) return;
            _artPixels = null;
            _art = new(_scene, size, size);
            _art.Paint(pending.GetAwaiter().GetResult());
        }
        _art.Move(Matrix3x2.CreateScale((float)(cover.ActualWidth * _dpi / size)) * ToWindow(cover));
    }

    private static readonly float[] Linear = Enumerable.Range(0, 256).Select(i =>
        i <= 10 ? i / (255f * 12.92f) : MathF.Pow((i / 255f + .055f) / 1.055f, 2.4f)).ToArray();

    internal static void MapCover(byte[] bgra, Half[] output, float light)
    {
        // Inverse tone mapping, not recovery of detail absent from an SDR file.
        // Apply the same gain to the three linear channels to preserve hue.
        for (int i = 0; i < bgra.Length; i += 4)
        {
            if (bgra[i+3] != 255) continue;
            float r = Linear[bgra[i+2]], g = Linear[bgra[i+1]], b = Linear[bgra[i]];
            float y = .2126f * r + .7152f * g + .0722f * b;
            float gain = Smooth((y - .42f) / .58f) * light;
            output[i] = (Half)(r * gain);
            output[i+1] = (Half)(g * gain);
            output[i+2] = (Half)(b * gain);
        }
    }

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

    private void UpdateLyric(KaraokeText? text, float opacity)
    {
        if (opacity <= 0 || _lyricLight == 0 || text is not { Singing: true, IsVisible: true,
            HighlightLayout: { } layout, Highlight: SolidColorBrush accent } ||
            !text.IsArrangeValid || !text.IsMeasureValid)
        {
            ClearLine();
            return;
        }

        var transform = ToWindow(text);
        // The transform already tracks the active line's 0.92 -> 1 focus
        // animation. Scaling its light again would delay the first syllable.
        if (accent.Color.ScA < .95f)
        {
            ClearLine();
            return;
        }
        var parts = text.HighlightRuns;
        // OnRender may still be shaping the new syllables. Never substitute
        // an all-white line for a timed line during its first frame.
        if (text.DataContext is Models.LyricLine { Words.Count: > 0 } &&
            (parts == null || parts.Layout != layout || parts.Parts.Count == 0))
        {
            ClearLine();
            return;
        }
        object key = (object?)parts ?? layout;
        if (_line != key || _accent != accent.Color)
        {
            ClearLine();
            _line = key;
            _accent = accent.Color;
            if (parts is { Parts.Count: > 0 })
            {
                foreach (var (run, slice) in parts.Parts)
                {
                    var bounds = run.ComputeInkBoundingBox();
                    if (bounds.IsEmpty) continue;
                    bounds.Offset(run.BaselineOrigin.X, run.BaselineOrigin.Y);
                    _ink.Add(new Ink(bounds, run, slice));
                }
            }
            else
                _ink.Add(new Ink(new Rect(0, 0, layout.Width, layout.Height), null, null));
        }
        foreach (var ink in _ink) ink.Update(this, layout, transform, text.HighlightPosition, opacity);
    }

    private sealed class Ink(Rect bounds, GlyphRun? run, KaraokeText.Slice? slice)
    {
        private Tile? _tile;
        private int _w, _h, _x, _y;
        private float _phaseX, _phaseY;
        private byte[] _mask = [];
        private Half[] _rgba = [];
        private float _edge = float.NaN;
        internal bool Visible => _tile != null;

        internal void Clear()
        {
            _tile?.Dispose();
            _tile = null;
            _edge = float.NaN;
        }

        internal void Update(HdrHighlights owner, FormattedText layout, Matrix3x2 matrix, double ms, float opacity)
        {
            if (slice?.IsUnsung(ms) == true)
            {
                if (_tile != null) Clear();
                return;
            }
            double scale = owner._dpi;
            float lift = (float)((slice?.Motion.Y ?? 0) * scale);
            if (_tile == null)
            {
                // Match the subpixel origin of the base run without filtering
                // its mask twice. Animate the cached tile, never snap the word.
                _phaseX = matrix.M31 - MathF.Round(matrix.M31);
                _phaseY = matrix.M32 + lift - MathF.Round(matrix.M32 + lift);
                _x = (int)Math.Floor(bounds.X * scale) - 2;
                _y = (int)Math.Floor(bounds.Y * scale) - 2;
                _w = (int)Math.Ceiling(bounds.Right * scale) - _x + 2;
                _h = (int)Math.Ceiling(bounds.Bottom * scale) - _y + 2;
                if (_w <= 0 || _h <= 0 || (long)_w * _h > 3_000_000) return;
                var glyph = new DrawingVisual();
                TextOptions.SetTextRenderingMode(glyph, TextRenderingMode.Grayscale);
                TextOptions.SetTextHintingMode(glyph, TextHintingMode.Animated);
                using (var dc = glyph.RenderOpen())
                {
                    dc.PushTransform(new TranslateTransform((_phaseX - _x) / scale, (_phaseY - _y) / scale));
                    if (run == null) dc.DrawText(layout, new Point());
                    else dc.DrawGlyphRun(Brushes.White, run);
                    dc.Pop();
                }
                _mask = Raster(glyph, _w, _h, scale);
                _rgba = new Half[_mask.Length];
                _tile = new Tile(owner._scene, _w, _h);
            }

            var offset = Matrix3x2.CreateTranslation(_x - _phaseX, _y + lift - _phaseY);
            _tile.Move(offset * matrix);
            _tile.SetOpacity(opacity);
            float edge = slice == null ? _w + 1 : (float)(slice.Ink.EndPoint.X * scale - _x + _phaseX);
            if (edge == _edge) return;
            _edge = edge;
            float feather = slice == null ? 1 : Math.Max(1, (float)((slice.Ink.EndPoint.X - slice.Ink.StartPoint.X) * scale));
            var c = owner._accent;
            for (int x = 0; x < _w; x++)
            {
                float level = owner._lyricLight * Smooth((edge - x - .5f) / feather);
                for (int i = x * 4; i < _mask.Length; i += _w * 4)
                {
                    float value = level * owner._coverage[_mask[i+3]];
                    _rgba[i] = (Half)(value * c.ScR);
                    _rgba[i+1] = (Half)(value * c.ScG);
                    _rgba[i+2] = (Half)(value * c.ScB);
                }
            }
            _tile.Paint(_rgba);
        }
    }

    internal void Render(FrameworkElement cover, ImageSource? source, double radius, KaraokeText? text,
        float lyricOpacity = 1, float coverOpacity = 1)
    {
        UpdateCover(cover, source, radius);
        _art?.SetOpacity(coverOpacity);
        UpdateLyric(text, lyricOpacity);
        _scene.SetVisible(true);
        _scene.Commit();
    }

    internal void Hide()
    {
        // Keep the device and surfaces warm under a transient flyout. Commit
        // new positions and any new song before making them visible again.
        _scene.SetVisible(false);
        _scene.Commit();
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
        ClearCover();
        ClearLine();
        _scene.Dispose();
    }
}
