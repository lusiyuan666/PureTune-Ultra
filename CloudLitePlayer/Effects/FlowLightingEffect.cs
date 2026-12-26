using System.Windows;
using System.Windows.Media.Effects;
using System.Windows.Media.Media3D;
using System.Numerics;

namespace CloudLitePlayer.Effects;

// Only the opaque lighting plane uses this shader. It never rasterizes the
// foreground, album art, controls or the separate liquid glass layers.
internal sealed class FlowLightingEffect : ShaderEffect
{
    private static readonly DependencyProperty[] Constants = CreateConstants();

    private static DependencyProperty[] CreateConstants()
    {
        var result = new DependencyProperty[11];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = DependencyProperty.Register("Parameter" + i,
                i < 9 ? typeof(Point3D) : typeof(Point), typeof(FlowLightingEffect),
                new UIPropertyMetadata(i < 9 ? (object)new Point3D() : new Point(),
                    PixelShaderConstantCallback(i)));
        }
        return result;
    }

    public FlowLightingEffect()
    {
        var shader = new PixelShader
        {
            UriSource = new Uri("pack://application:,,,/PureTune;component/Shaders/FlowBackdrop.ps"),
            ShaderRenderMode = ShaderRenderMode.HardwareOnly
        };
        shader.Freeze();
        PixelShader = shader;
        foreach (var constant in Constants) UpdateShaderValue(constant);
    }

    private void Set(int register, Point3D value)
    {
        var property = Constants[register];
        if ((Point3D)GetValue(property) != value) SetValue(property, value);
    }

    public void SetColor(int register, Vector3 rgb) => Set(register, new(rgb.X, rgb.Y, rgb.Z));

    public void SetSpot(int index, double x, double y, double sigma) =>
        Set(5 + index, new(x, y, 1 / sigma));

    public void SetSize(Size size, DpiScale dpi)
    {
        double fit = Math.Max(size.Width / 1160, size.Height / 740);
        var extent = new Point(size.Width / fit, size.Height / fit);
        var pixels = new Point(Math.Round(size.Width * dpi.DpiScaleX), Math.Round(size.Height * dpi.DpiScaleY));
        if ((Point)GetValue(Constants[9]) != extent) SetValue(Constants[9], extent);
        if ((Point)GetValue(Constants[10]) != pixels) SetValue(Constants[10], pixels);
    }
}
