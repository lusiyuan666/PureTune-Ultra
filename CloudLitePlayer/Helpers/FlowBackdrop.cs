using System.Windows.Interop;
using CloudLitePlayer.Effects;
using System.Numerics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Helpers;

/// <summary>One high-precision lighting field with a separable software fallback.</summary>
public sealed class FlowBackdrop : FrameworkElement
{
    // The CPU path and tests use a bounded grid in the original 1160 x 740 space.
    internal const int Columns = 580, Rows = 370;
    private FlowLightingEffect? _lighting;
    private bool _shaderFailed;
    private ImageBrush? _grain;
    private DpiScale _grainDpi;

    internal sealed class Light(double x, double y, double sigma)
    {
        internal readonly TranslateTransform Offset = new();
        internal readonly GradientStop Tint = new();
        internal double Scale { get; private set; } = 1;

        internal void EaseTo(double target, double factor) => Scale += (target - Scale) * factor;
        private readonly float[] _horizontal = new float[Columns], _vertical = new float[Rows];

        internal void Apply(FlowLightingEffect shader, int index) =>
            shader.SetSpot(index, x + Offset.X, y + Offset.Y, sigma * Scale);

        internal float WeightAt(double u, double v)
        {
            double dx = u - x - Offset.X, dy = v - y - Offset.Y, spread = sigma * Scale;
            return (float)Math.Exp(-.5 * (dx * dx + dy * dy) / (spread * spread));
        }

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
                double d = (i * 2 + 1 - center) / sigma;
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
    private float _baseGain = 1;
    internal void SetBaseGain(float gain)
    {
        if (_baseGain == gain) return;
        _baseGain = gain;
        if (IsVisible) InvalidateVisual();
    }
    private int[]? _pixels;
    private WriteableBitmap? _surface;

    public FlowBackdrop()
    {
        foreach (var light in Lights)
        {
            light.Tint.Changed += InvalidateField;
            light.Offset.Changed += MoveSpot;
        }
        BaseTone.Changed += InvalidateField;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) InvalidateVisual();
            else StopDriftUpdates();
        };
    }

    private void InvalidateField(object? sender, EventArgs args)
    {
        if (IsVisible) InvalidateVisual();
    }

    private bool _driftDirty, _driftListening;

    private void MoveSpot(object? sender, EventArgs args)
    {
        if (!IsVisible) return;
        if (sender is not TranslateTransform { HasAnimatedProperties: true } || _lighting == null || Effect != _lighting)
        {
            UpdateSpots(sender as TranslateTransform);
            return;
        }

        // WPF raises Changed for X and Y independently. Wait until both
        // axes have advanced on all four lights before uploading constants.
        _driftDirty = true;
        if (_driftListening) return;
        _driftListening = true;
        CompositionTarget.Rendering += FlushDrift;
    }

    private void FlushDrift(object? sender, EventArgs args)
    {
        if (_driftDirty && IsVisible)
        {
            _driftDirty = false;
            UpdateSpots();
            return;
        }
        StopDriftUpdates();
    }

    private void StopDriftUpdates()
    {
        if (!_driftListening) return;
        CompositionTarget.Rendering -= FlushDrift;
        _driftListening = _driftDirty = false;
    }

    private void UpdateSpots(TranslateTransform? moved = null)
    {
        if (!IsVisible) return;

        // Only the shader constants change as the lights drift or pulse.
        // InvalidateVisual would schedule another arrange of the element,
        // including a layout/automation pass, for every frame. Keep the
        // same drawing. The software path still coalesces a bitmap repaint.
        if (_lighting == null || Effect != _lighting || !CanUseShader())
        {
            InvalidateVisual();
            return;
        }
        for (int i = 0; i < Lights.Length; i++)
            if (moved == null || ReferenceEquals(moved, Lights[i].Offset))
                Lights[i].Apply(_lighting, i);
    }

    internal void FollowBeat(double a, double b, double c, double d, double dt)
    {
        // Resume from the held frame, including after pause, focus and rapid reversals.
        double amount = 1 - Math.Exp(-dt * 8);
        Lights[0].EaseTo(a, amount);
        Lights[1].EaseTo(b, amount);
        Lights[2].EaseTo(c, amount);
        Lights[3].EaseTo(d, amount);
        UpdateSpots();
    }

    private static Vector3 Rgb(Color color) => new(color.R, color.G, color.B);

    private static Vector3 Delta(Light spot, Vector3 baseColor, float lightMix) =>
        (Rgb(spot.Tint.Color) - baseColor) * (spot.Tint.Color.A / 255f * .51f * (1 - lightMix * .64f));

    private static float LightMix(Vector3 tone) => Math.Clamp((tone.X + tone.Y + tone.Z - 384) / 381, 0, 1);

    // Nine probes in the lyric column, using the renderer's own animated inputs.
    // No render target, texture readback or FFT work on the foreground thread.
    internal Color ReadingTone()
    {
        Vector3 basis = Rgb(BaseTone.Color), sum = basis;
        float mix = LightMix(basis);
        foreach (var lamp in Lights)
        {
            float weight = 0;
            for (int i = 0; i < 3; ++i)
                for (int j = 0; j < 3; ++j)
                    weight += lamp.WeightAt(640 + 142 * i, 200 + 156 * j);
            sum += Delta(lamp, basis, mix) * (weight / 9);
        }
        var tone = Vector3.Clamp(Vector3.Lerp(sum, new(7, 9, 15), (1 - mix) * .17f) * _baseGain,
            Vector3.Zero, new Vector3(255));
        return Color.FromRgb((byte)tone.X, (byte)tone.Y, (byte)tone.Z);
    }

    internal ReadOnlySpan<int> PaintField()
    {
        _pixels ??= new int[Columns * Rows];
        foreach (var light in Lights) light.Prepare();
        var first = Lights[0]; var second = Lights[1];
        var third = Lights[2]; var fourth = Lights[3];
        var baseColor = Rgb(BaseTone.Color);
        // Bake the light veil and the dark scrim before the only 8-bit conversion.
        float lightMix = LightMix(baseColor);
        var a = Delta(first, baseColor, lightMix); var b = Delta(second, baseColor, lightMix);
        var c = Delta(third, baseColor, lightMix); var d = Delta(fourth, baseColor, lightMix);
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
                var color = (bg + glow * (1 - shade)) * _baseGain + new Vector3(.5f);
                color = Vector3.Clamp(color, Vector3.Zero, new Vector3(255));
                _pixels[i++] = ((int)color.X << 16) | ((int)color.Y << 8) | (int)color.Z;
            }
        }
        return _pixels;
    }

    internal bool UsesHardwareLighting => Effect is FlowLightingEffect;

    private bool CanUseShader() =>
        !_shaderFailed && !SystemParameters.IsRemoteSession && RenderCapability.Tier >= 0x20000 &&
        RenderOptions.ProcessRenderMode != RenderMode.SoftwareOnly &&
        RenderCapability.IsPixelShaderVersionSupported(3, 0) &&
        PresentationSource.FromVisual(this)?.CompositionTarget is HwndTarget { RenderMode: RenderMode.Default };

    private bool TryLightOnGpu(DpiScale dpi)
    {
        if (!CanUseShader()) return false;

        if (_lighting == null)
        {
            try { _lighting = new FlowLightingEffect(); }
            catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or
                                       NotSupportedException or System.Runtime.InteropServices.COMException)
            {
                _shaderFailed = true;
                DiagnosticLogger.Info("Flow", "Software lighting: " + ex.GetType().Name);
                return false;
            }
        }

        Vector3 tone = Rgb(BaseTone.Color);
        var mix = LightMix(tone);
        _lighting.SetSize(RenderSize, dpi);
        _lighting.SetColor(0, tone * _baseGain);
        for (int i = 0; i < Lights.Length; i++)
        {
            Lights[i].Apply(_lighting, i);
            _lighting.SetColor(i + 1, Delta(Lights[i], tone, mix) * _baseGain);
        }
        if (Effect != _lighting) Effect = _lighting;
        return true;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        if (!IsVisible || RenderSize.Width <= 0 || RenderSize.Height <= 0) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        if (TryLightOnGpu(dpi))
        {
            context.DrawRectangle(BaseTone, null, new Rect(RenderSize));
            return;
        }
        if (Effect != null) Effect = null;
        _surface ??= new WriteableBitmap(Columns, Rows, 96, 96, PixelFormats.Bgr32, null);
        // Coalesce changes from all eight axes. Never wait for a previous GPU upload.
        if (_surface.TryLock(new Duration(TimeSpan.Zero)))
        {
            try
            {
                PaintField();
                _surface.WritePixels(new Int32Rect(0, 0, Columns, Rows), _pixels!, Columns * 4, 0);
            }
            finally { _surface.Unlock(); }
        }
        double s = Math.Max(RenderSize.Width / Columns, RenderSize.Height / Rows);
        context.DrawImage(_surface, new Rect((RenderSize.Width - Columns * s) / 2,
            (RenderSize.Height - Rows * s) / 2, Columns * s, Rows * s));
        // Dither once after scaling. Never magnify the noise pattern with the field.
        if (_grain == null || _grainDpi.DpiScaleX != dpi.DpiScaleX || _grainDpi.DpiScaleY != dpi.DpiScaleY)
        {
            _grain = BackdropDither.ScreenBrush(dpi);
            _grainDpi = dpi;
        }
        context.PushOpacity(.006);
        context.DrawRectangle(_grain, null, new Rect(RenderSize));
        context.Pop();
    }
}
