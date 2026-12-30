using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly DispatcherTimer _inkTimer = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(125) };
    private WeakReference<BitmapSource>? _inkSource;
    private Color _sampledTone, _settledInk;
    private bool? _inkLight;
    private int _toneTicks;

    internal static double InkLuminance(Color c) => .2126 * c.ScR + .7152 * c.ScG + .0722 * c.ScB;

    internal static Color RestingInk(Color field, bool light)
    {
        // Carry a fifth of the backdrop hue, with limited chroma even for saturated
        // covers. Hold perceptual L* across hues by solving for linear luminance.
        double y = InkLuminance(field);
        double l = light ? Math.Clamp(37 + (y - .8) * 20, 27, 37)
                         : Math.Clamp(63 + (y - .04) * 62, 63, 80);
        double target = Math.Pow((l + 16) / 116, 3);
        double avg = (field.R + field.G + field.B) / 3d;
        double weight = Math.Min(.24, 35d / Math.Max(1, Math.Max(field.R, Math.Max(field.G, field.B)) -
            Math.Min(field.R, Math.Min(field.G, field.B))));
        byte Tone(byte channel, double grey) =>
            (byte)Math.Clamp(Math.Round(grey + (channel - avg) * weight), 0, 255);
        Color At(double grey) => Color.FromRgb(Tone(field.R, grey), Tone(field.G, grey), Tone(field.B, grey));
        double lo = 0, hi = 255;
        for (int i = 0; i < 10; i++)
        {
            double mid = (lo + hi) / 2;
            if (InkLuminance(At(mid)) < target) lo = mid;
            else hi = mid;
        }
        return At((lo + hi) / 2);
    }

    private Color BackdropTone()
    {
        if (Look.LyricsBackdrop == "Solid") return LyricsAreLight ? Colors.White : Colors.Black;
        if (Look.LyricsBackdrop == "DominantBlur" && AmbientBlobsLayer.IsVisible)
            return AmbientBlobsLayer.ReadingTone();
        if (SelectedBackdrop is not { } source)
            return LyricsAreLight ? Colors.White : _lastCoverPalette.DeepBase;
        if (_inkSource?.TryGetTarget(out var previous) == true && previous == source) return _sampledTone;
        _inkSource = new(source);
        // Already filtered, frozen album bitmap. Read only nine pixels per image change.
        var bitmap = source.Format == PixelFormats.Pbgra32 || source.Format == PixelFormats.Bgra32 ||
            source.Format == PixelFormats.Bgr32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        int r = 0, g = 0, b = 0;
        for (int i = 4; i <= 6; i++)
            for (int j = 2; j <= 4; j++)
            {
                bitmap.CopyPixels(new Int32Rect(bitmap.PixelWidth * i / 7, bitmap.PixelHeight * j / 6, 1, 1), pixel, 4, 0);
                r += pixel[2]; g += pixel[1]; b += pixel[0];
            }
        return _sampledTone = Color.FromRgb((byte)(r / 9), (byte)(g / 9), (byte)(b / 9));
    }

    private void RefreshRestingInk(bool trackChange)
    {
        if (_wordClock == null || LyricsItemsControl == null) return;
        bool visible = LyricsItemsControl.IsVisible && !PlaybackVisualsSuspended;
        bool gradual = visible && _inkLight == LyricsAreLight && SystemParameters.ClientAreaAnimation &&
            !_settings.UltraLowMemoryMode && (trackChange || _inkTimer.IsEnabled);
        _inkLight = LyricsAreLight;
        if (!gradual) _wordClock.SetRestingInk(_settledInk = RestingInk(BackdropTone(), LyricsAreLight));
        _toneTicks = 0;
        if (visible && (gradual || Look.LyricsBackdrop == "DominantBlur")) _inkTimer.Start();
        else _inkTimer.Stop();
    }

    private void AdvanceRestingInk(object? sender, EventArgs e)
    {
        if (!LyricsItemsControl.IsVisible || PlaybackVisualsSuspended)
        {
            _inkTimer.Stop();
            return;
        }
        Color next = RestingInk(BackdropTone(), LyricsAreLight);
        static int Difference(Color a, Color b) =>
            Math.Max(Math.Abs(a.R-b.R), Math.Max(Math.Abs(a.G-b.G), Math.Abs(a.B-b.B)));
        if (Difference(next, _settledInk) >= 3) _settledInk = next;
        Color old = _wordClock.RestingBrush.Color;
        byte Step(byte a, byte b) => (byte)(a + Math.Sign(b-a) * Math.Ceiling(Math.Abs(b-a) * .30));
        if (old != _settledInk)
            _wordClock.SetRestingInk(Color.FromRgb(Step(old.R,_settledInk.R), Step(old.G,_settledInk.G), Step(old.B,_settledInk.B)));
        bool moving = Look.LyricsBackdrop == "DominantBlur" && _settings.EnableAmbientMotion &&
            !_settings.UltraLowMemoryMode && SystemParameters.ClientAreaAnimation;
        if (++_toneTicks >= 12 && old == _settledInk && !moving) _inkTimer.Stop();
    }
}
