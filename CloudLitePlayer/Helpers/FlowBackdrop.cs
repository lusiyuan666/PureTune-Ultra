using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Helpers;

/// <summary>One opaque colour field. The kernel is separable, so each light needs
/// width + height exponential evaluations, independent of the monitor's resolution.</summary>
public sealed class FlowBackdrop : FrameworkElement
{
    // Keep the same 1160 x 740 design coordinates as the motion paths. Even the
    // narrowest light has over 30 samples per sigma. Text and final grain stay native.
    internal const int Columns = 290, Rows = 185;
    internal sealed class Light(double x, double y, double sigma)
    {
        internal readonly TranslateTransform Offset = new();
        internal readonly GradientStop Tint = new();
        internal double Scale { get; private set; } = 1;

        internal void EaseTo(double target, double factor) => Scale += (target - Scale) * factor;
        private readonly float[] _horizontal = new float[Columns], _vertical = new float[Rows];

        internal void Prepare()
        {
            double spread = sigma * Scale;
            Gaussian(_horizontal, x + Offset.X, spread);
            Gaussian(_vertical, y + Offset.Y, spread);
        }

        private static void Gaussian(float[] axis, double center, double sigma)
        {
            for (int i = 0; i < axis.Length; i++)
            {
                double d = (i * 4 + 2 - center) / sigma;
                axis[i] = (float)Math.Exp(-0.5 * d * d);
            }
        }

        internal float Row(int y) => _vertical[y];
        internal float Column(int x) => _horizontal[x];
    }

    internal readonly Light[] Lights =
    [
        new(270, 230, 186), new(820, 480, 174),
        new(480, 560, 153), new(630, 170, 140)
    ];
    internal readonly SolidColorBrush BaseTone = new(Colors.Black);
    private readonly int[] _pixels = new int[Columns * Rows];
    private WriteableBitmap? _surface;

    public FlowBackdrop()
    {
        foreach (var light in Lights)
        {
            light.Tint.Changed += InvalidateField;
            light.Offset.Changed += InvalidateField;
        }
        BaseTone.Changed += InvalidateField;
        IsVisibleChanged += (_, _) => { if (IsVisible) InvalidateVisual(); };
    }

    private void InvalidateField(object? sender, EventArgs args)
    {
        if (IsVisible) InvalidateVisual();
    }

    internal void FollowBeat(double a, double b, double c, double d, double dt)
    {
        // Resume from the held frame, including after pause, focus and rapid reversals.
        double amount = 1 - Math.Exp(-dt * 8);
        Lights[0].EaseTo(a, amount);
        Lights[1].EaseTo(b, amount);
        Lights[2].EaseTo(c, amount);
        Lights[3].EaseTo(d, amount);
        if (IsVisible) InvalidateVisual();
    }

    private static Vector3 Rgb(Color color) => new(color.R, color.G, color.B);

    internal ReadOnlySpan<int> PaintField()
    {
        foreach (var light in Lights) light.Prepare();
        var first = Lights[0]; var second = Lights[1];
        var third = Lights[2]; var fourth = Lights[3];
        var baseColor = Rgb(BaseTone.Color);
        // Bake the light veil and the dark scrim before the only 8-bit conversion.
        float lightMix = Math.Clamp((baseColor.X + baseColor.Y + baseColor.Z - 384) / 381, 0, 1);
        float opacity = 0.51f * (1 - lightMix * .64f);
        Vector3 Delta(Light spot) => (Rgb(spot.Tint.Color) - baseColor) * (spot.Tint.Color.A / 255f * opacity);
        var a = Delta(first); var b = Delta(second); var c = Delta(third); var d = Delta(fourth);
        for (int y = 0, i = 0; y < Rows; y++)
        {
            var ra = a * first.Row(y); var rb = b * second.Row(y);
            var rc = c * third.Row(y); var rd = d * fourth.Row(y);
            float v = (y + .5f) / Rows - .46f;
            float shade = (1 - lightMix) * (.16f + .17f * v * v);
            var bg = Vector3.Lerp(baseColor, new Vector3(7, 9, 15), shade);
            for (int x = 0; x < Columns; x++)
            {
                var glow = ra * first.Column(x) + rb * second.Column(x)
                         + rc * third.Column(x) + rd * fourth.Column(x);
                var color = bg + glow * (1 - shade) + new Vector3(BackdropDither.Threshold(x, y));
                color = Vector3.Clamp(color, Vector3.Zero, new Vector3(255));
                _pixels[i++] = ((int)color.X << 16) | ((int)color.Y << 8) | (int)color.Z;
            }
        }
        return _pixels;
    }

    protected override void OnRender(DrawingContext context)
    {
        if (!IsVisible || RenderSize.Width <= 0 || RenderSize.Height <= 0) return;
        _surface ??= new WriteableBitmap(Columns, Rows, 96, 96, PixelFormats.Bgr32, null);
        // Coalesce changes from all eight axes. Never wait for a previous GPU upload.
        if (_surface.TryLock(new Duration(TimeSpan.Zero)))
        {
            try
            {
                PaintField();
                _surface.WritePixels(new Int32Rect(0, 0, Columns, Rows), _pixels, Columns * 4, 0);
            }
            finally { _surface.Unlock(); }
        }
        double s = Math.Max(RenderSize.Width / Columns, RenderSize.Height / Rows);
        context.DrawImage(_surface, new Rect((RenderSize.Width - Columns * s) / 2,
            (RenderSize.Height - Rows * s) / 2, Columns * s, Rows * s));
    }
}
