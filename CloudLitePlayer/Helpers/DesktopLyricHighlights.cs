using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Helpers;

/// <summary>
/// One optional scRGB scene per desktop HWND. It receives the exact glyph runs
/// used by WPF, never the window background, unsung words, outline or shadow.
/// </summary>
internal sealed class DesktopLyricHighlights : IDisposable
{
    private readonly Window _window;
    private readonly DispatcherTimer _monitorCheck;
    private DesktopLyricText? _active;
    private double _strength;
    private IntPtr _monitor;
    private HdrDisplay _display;
    private bool _disposed, _reading;
    private int _generation;
    private HighlightScene? _scene;
    private IReadOnlyList<DesktopLyricText.Part>? _source;
    private readonly List<Light> _lights = [];
    private readonly float[] _coverage = new float[256];
    private float _coverageLight;
    internal bool HasLyric { get; private set; }

    internal DesktopLyricHighlights(Window window)
    {
        _window = window;
        _monitorCheck = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
            { Interval = TimeSpan.FromSeconds(4) };
        _monitorCheck.Tick += Recheck;
        window.IsVisibleChanged += OnVisibleChanged;
        window.StateChanged += OnWindowChanged;
        window.LocationChanged += OnWindowChanged;
        window.DpiChanged += OnDpiChanged;
        window.Closed += OnClosed;
    }

    internal void Update(DesktopLyricText? active, double strength)
    {
        if (_disposed) return;
        if (strength <= 0 || !double.IsFinite(strength)) active = null;
        if (_active != active)
        {
            if (_active != null)
            {
                _active.IsVisibleChanged -= OnVisibleChanged;
                _active.LayoutUpdated -= OnLayout;
            }
            _active = active;
            if (active != null)
            {
                active.IsVisibleChanged += OnVisibleChanged;
                active.LayoutUpdated += OnLayout;
            }
        }
        _strength = active == null ? 0 : Math.Min(1, strength);
        Refresh();
    }

    private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => Refresh();
    private void OnWindowChanged(object? sender, EventArgs e) => Refresh(true);
    private void OnLayout(object? sender, EventArgs e) => Refresh();
    private void OnDpiChanged(object sender, DpiChangedEventArgs e)
    {
        Stop();
        Refresh(true);
    }
    private void OnClosed(object? sender, EventArgs e) => Dispose();
    private void Recheck(object? sender, EventArgs e)
    {
        Refresh(true);
        if (_monitor != IntPtr.Zero) Probe();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    private void Refresh(bool moved = false)
    {
        if (_disposed) return;
        if (_active is not { IsVisible: true, Singing: true } text || !_window.IsVisible ||
            _window.WindowState == WindowState.Minimized || _strength <= 0)
        {
            if (_monitorCheck.IsEnabled) Stop();
            return;
        }
        if (!_monitorCheck.IsEnabled || moved)
        {
            var monitor = MonitorFromWindow(new WindowInteropHelper(_window).Handle, 0);
            if (monitor != _monitor)
            {
                Stop();
                _monitor = monitor;
                if (_monitor != IntPtr.Zero) Probe();
            }
            _monitorCheck.Start();
        }
        if (!_display.Enabled) return;
        try
        {
            float gain = HdrHighlights.LyricExtra(_display, (int)Math.Round(100 * _strength));
            if (gain <= 0 || text.Parts.Count == 0 || text.LineScale <= 0 || !text.IsArrangeValid ||
                !text.IsDescendantOf(_window) || !TryPlace(text, out var origin, out var clip,
                    out var scale, out var opacity))
            {
                Hide();
                return;
            }
            _scene ??= new HighlightScene(new WindowInteropHelper(_window).Handle);
            if (_source != text.Parts)
            {
                Clear();
                _source = text.Parts;
                // A long line can be scaled down without changing WPF's hinting.
                var hinting = TextOptions.GetTextHintingMode(text);
                bool timed = text.Parts.Any(part => part.Word != null);
                foreach (var part in text.Parts)
                    if (!part.Bounds.IsEmpty && (!timed || part.Word != null))
                        _lights.Add(new Light(part, hinting));
            }
            bool visible = false;
            float light = gain * (float)opacity * text.Accent.ScA;
            // The raster mask is 8-bit. Share one lookup across all glyphs
            // and sweep frames at the same effective light level.
            if (_coverageLight != light)
            {
                HdrInk.Fill(_coverage, light);
                _coverageLight = light;
            }
            foreach (var ink in _lights)
                visible |= ink.Place(_scene, origin, clip, scale, light, text.Accent, _coverage);
            _scene.SetVisible(visible);
            _scene.Commit();
            HasLyric = visible;
        }
        catch (Exception)
        {
            // Device loss or unsupported composition must not interrupt SDR playback.
            // Retry after the next screen check instead of recreating a device per frame.
            Release();
            _display = default;
        }
    }

    private async void Probe()
    {
        if (_reading || _disposed || _monitor == IntPtr.Zero) return;
        var hwnd = new WindowInteropHelper(_window).Handle;
        int generation = _generation;
        _reading = true;
        HdrDisplay display;
        try { display = await Task.Run(() => HdrDisplay.Read(hwnd)); }
        catch (Exception) { display = default; }
        finally { _reading = false; }
        if (_disposed || _monitor == IntPtr.Zero) return;
        if (generation != _generation)
        {
            Probe();
            return;
        }
        if (!display.Enabled) Release();
        _display = display;
        Refresh(true);
    }

    // Desktop layouts translate rows, pan long lines and clip their container.
    // Use all three transforms in physical client pixels, including inherited
    // opacity while a row fades in or the player is paused.
    private bool TryPlace(DesktopLyricText text, out Point origin, out Rect clip, out double scale, out double opacity)
    {
        double dpi = VisualTreeHelper.GetDpi(_window).DpiScaleX;
        var transform = text.TransformToAncestor(_window);
        var p = transform.Transform(default);
        var x = transform.Transform(new Point(1, 0)) - p;
        var y = transform.Transform(new Point(0, 1)) - p;
        scale = x.X * dpi * text.LineScale;
        origin = transform.Transform(new Point(text.Origin.X, text.Origin.Y));
        origin = new Point(origin.X * dpi, origin.Y * dpi);
        clip = new Rect(_window.RenderSize);
        opacity = 1;
        if (scale <= 0 || Math.Abs(x.Y) > .001 || Math.Abs(y.X) > .001 || Math.Abs(x.X - y.Y) > .001)
            return false;
        for (Visual? node = text; node != null; node = VisualTreeHelper.GetParent(node) as Visual)
        {
            opacity *= VisualTreeHelper.GetOpacity(node);
            if (node == _window) break;
            if (VisualTreeHelper.GetClip(node) is { } shape)
                clip.Intersect(node.TransformToAncestor(_window).TransformBounds(shape.Bounds));
            if (node is FrameworkElement { ClipToBounds: true } view)
                clip.Intersect(view.TransformToAncestor(_window).TransformBounds(new Rect(view.RenderSize)));
        }
        if (clip.IsEmpty || opacity <= .001) return false;
        clip.Scale(dpi, dpi);
        return true;
    }

    private sealed class Light(DesktopLyricText.Part part, TextHintingMode hinting)
    {
        private HighlightScene.Tile? _tile;
        private byte[] _mask = [];
        private Half[] _rgba = [];
        private int _x, _y, _w, _h;
        private double _scale, _phaseX, _phaseY;
        private (float Light, double Edge, Rect Clip)? _last;

        internal bool Place(HighlightScene scene, Point origin, Rect clip, double scale, float light,
            Color accent, float[] coverage)
        {
            if (!part.Seen || light <= 0)
            {
                Clear();
                return false;
            }
            // TransformToAncestor differences can carry tiny translation errors
            // into the derived scale even when the row only moved.
            if (_tile != null && Math.Abs(_scale - scale) <= 1e-7) scale = _scale;
            double tx = origin.X + part.Motion.X * scale, ty = origin.Y + part.Motion.Y * scale;
            clip.Offset(-tx, -ty);
            var rect = part.Bounds;
            rect.Scale(scale, scale);
            rect.Inflate(2, 2);
            var visible = Rect.Intersect(rect, clip);
            if (visible.IsEmpty)
            {
                Clear();
                return false;
            }
            // Bound very long one-run lyrics to the viewport plus a small
            // pre-roll. Don't allocate a surface for the entire paragraph.
            if (_tile == null || _scale != scale || !new Rect(_x, _y, _w, _h).Contains(visible))
            {
                Clear();
                visible.Inflate(256, 8);
                rect.Intersect(visible);
                _x = (int)Math.Floor(rect.X);
                _y = (int)Math.Floor(rect.Y);
                _w = (int)Math.Ceiling(rect.Right) - _x;
                _h = (int)Math.Ceiling(rect.Bottom) - _y;
                if (_w <= 0 || _h <= 0 || (long)_w * _h > 3_000_000) return false;
                _scale = scale;
                // Rasterize at the SDR run's subpixel origin once. The tile
                // starts on whole pixels, then tracks lift/pan without rerasterizing.
                _phaseX = tx - Math.Round(tx);
                _phaseY = ty - Math.Round(ty);
                var glyph = new DrawingVisual();
                TextOptions.SetTextRenderingMode(glyph, TextRenderingMode.Grayscale);
                TextOptions.SetTextHintingMode(glyph, hinting);
                using (var dc = glyph.RenderOpen())
                {
                    dc.PushTransform(new TranslateTransform((_phaseX - _x) / scale, (_phaseY - _y) / scale));
                    dc.DrawGlyphRun(Brushes.White, part.Run);
                    dc.Pop();
                }
                var bitmap = new RenderTargetBitmap(_w, _h, scale * 96, scale * 96, PixelFormats.Pbgra32);
                bitmap.Render(glyph);
                _mask = new byte[_w * _h * 4];
                bitmap.CopyPixels(_mask, _w * 4, 0);
                HdrInk.ProtectEdges(_mask, _w, scale);
                _rgba = new Half[_mask.Length];
                _tile = new HighlightScene.Tile(scene, _w, _h);
            }

            double dx = _phaseX - _x, dy = _phaseY - _y;
            _tile.Move(Matrix3x2.CreateTranslation((float)(tx - dx), (float)(ty - dy)));
            clip.Offset(dx, dy);
            clip.Intersect(new Rect(0, 0, _w, _h));
            var sweep = part.Ink as LinearGradientBrush;
            double edge = sweep == null ? _w + 1 : sweep.EndPoint.X * scale + dx;
            if (_last == (light, edge, clip)) return true;
            double feather = sweep == null ? 1 : Math.Max(.01, Math.Abs(sweep.EndPoint.X - sweep.StartPoint.X) * scale);
            for (int x = 0; x < _w; x++)
            {
                double d = edge - x - .5;
                double fraction = sweep == null ? 1 : Math.Clamp((part.Rtl ? -d : d) / feather, 0, 1);
                float amount = (float)(light * fraction * fraction * (3 - 2 * fraction));
                if (x + .5 < clip.Left || x + .5 >= clip.Right) amount = 0;
                for (int y = 0, i = 4 * x; y < _h; y++, i += 4 * _w)
                {
                    float value = y + .5 < clip.Top || y + .5 >= clip.Bottom ? 0 : amount * coverage[_mask[i]];
                    _rgba[i] = (Half)(value * accent.ScR);
                    _rgba[i+1] = (Half)(value * accent.ScG);
                    _rgba[i+2] = (Half)(value * accent.ScB);
                    // Zero alpha adds only linear light to the SDR glyph.
                }
            }
            _tile.Paint(_rgba);
            _last = (light, edge, clip);
            return true;
        }

        internal void Clear()
        {
            if (_tile == null) return;
            _tile.Dispose();
            _tile = null;
            _mask = [];
            _rgba = [];
            _last = null;
        }
    }

    private void Hide()
    {
        if (_scene == null || !HasLyric) return;
        _scene.SetVisible(false);
        _scene.Commit();
        HasLyric = false;
    }

    private void Clear()
    {
        foreach (var ink in _lights) ink.Clear();
        _lights.Clear();
        _source = null;
        HasLyric = false;
    }

    private void Release()
    {
        Clear();
        _scene?.Dispose();
        _scene = null;
    }

    private void Stop()
    {
        ++_generation;
        _monitorCheck.Stop();
        _monitor = IntPtr.Zero;
        _display = default;
        Release();
    }

    public void Dispose()
    {
        if (_disposed) return;
        Update(null, 0);
        _disposed = true;
        _monitorCheck.Tick -= Recheck;
        _window.IsVisibleChanged -= OnVisibleChanged;
        _window.StateChanged -= OnWindowChanged;
        _window.LocationChanged -= OnWindowChanged;
        _window.DpiChanged -= OnDpiChanged;
        _window.Closed -= OnClosed;
    }
}
