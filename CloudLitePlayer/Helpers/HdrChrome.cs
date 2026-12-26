using System.Diagnostics;
using System.Numerics;
using System.Windows;

namespace CloudLitePlayer.Helpers;

// One cached scRGB tile per visible reflection. Pointer movement, viewbox/DPI
// scaling and fades change only composition transforms and opacity.
internal sealed class HdrChrome(HighlightScene scene, float headroom) : IDisposable
{
    internal enum Part { Window, Search, Player, Return, PlayAll, Play, Timing, Match, Sweep, Desktop, Lock, Hover }

    private const int StripWidth = 128, StripHeight = 12, ArcSize = 88;
    private readonly Reflection?[] _lights = new Reflection?[(int)Part.Hover + 1];
    private Half[]? _strip;
    private Point? _pointer;
    private DpiScale _dpi;
    private double _weight, _ease;
    private long _last;
    internal bool HoverVisible => _lights[(int)Part.Hover] is { Active: true, Intensity: > .01 };
    internal bool Animating { get; private set; }

    private sealed class Reflection(HighlightScene.Tile tile)
    {
        internal readonly HighlightScene.Tile Tile = tile;
        internal double Position, Intensity;
        internal bool Active, Touched;
    }

    internal void BeginFrame(Point? pointer, DpiScale dpi, double weight)
    {
        Animating = false;
        long now = Stopwatch.GetTimestamp();
        double dt = Stopwatch.GetElapsedTime(_last, now).TotalSeconds;
        _last = now;
        _ease = dt >= .25 || !SystemParameters.ClientAreaAnimation ? 1 : 1 - Math.Exp(-dt * 19);
        _dpi = dpi;
        _pointer = pointer;
        _weight = weight;
    }

    internal void Place(Part part, Rect box, double radius, double opacity,
        bool hover, bool pressed, double idle)
    {
        bool play = part == Part.Play, underside = part == Part.Return;
        double straight = box.Width - 2 * radius;
        if (!play && straight < 6) return;
        var light = _lights[(int)part] ??= Create(play);
        light.Touched = true;

        // Follow the pointer in local coordinates, never ease the target's
        // screen position. Moving a window or scaling a button stays exact.
        double rest = underside ? .72 : .32;
        double pos = rest, near = 0;
        if (_pointer is Point p)
        {
            double dx = p.X - Math.Clamp(p.X, box.Left, box.Right);
            double dy = p.Y - Math.Clamp(p.Y, box.Top, box.Bottom);
            near = hover ? 1 : Math.Max(0, 1 - (dx * dx + dy * dy) / (84 * 84));
            near *= near;
            double x = Math.Clamp((p.X - box.Left) / box.Width, 0, 1);
            pos += (x - rest) * near * (underside ? .55 : 1);
        }
        double power = pressed ? 1 : idle + (hover ? .84 - idle : .16) * near;
        if (part == Part.Hover && !hover) power = 0;
        if (!light.Active)
        {
            light.Position = pos;
            light.Intensity = idle;
            light.Active = true;
        }
        light.Intensity = Ease(light.Intensity, power);
        light.Position = Ease(light.Position, pos);
        Animating |= light.Intensity != power || light.Position != pos;

        Matrix3x2 matrix;
        float sx = (float)_dpi.DpiScaleX, sy = (float)_dpi.DpiScaleY;
        if (play)
        {
            // Broken arcs are outside the play/pause symbol and buffer ring.
            float size = (float)Math.Min(box.Width, box.Height);
            matrix = Matrix3x2.CreateTranslation(-ArcSize / 2f, -ArcSize / 2f)
                * Matrix3x2.CreateRotation((float)((light.Position - .5) * 1.28))
                * Matrix3x2.CreateScale(size * sx / ArcSize, size * sy / ArcSize)
                * Matrix3x2.CreateTranslation((float)(box.Left + box.Width / 2) * sx,
                    (float)(box.Top + box.Height / 2) * sy);
        }
        else
        {
            // Stay on the straight part of the rim, away from the corner
            // cutouts. The dim return on the lower edge is mirrored vertically.
            double width = Math.Min(underside ? 144 : 186, straight * .66);
            double x = box.Left + radius + (straight - width) * light.Position;
            double height = Math.Min(4, box.Height * .13);
            matrix = new Matrix3x2((float)(width / StripWidth) * sx, 0, 0,
                (float)(height / StripHeight) * sy * (underside ? -1 : 1),
                (float)x * sx, (float)(underside ? box.Bottom : box.Top) * sy);
        }
        light.Tile.Move(matrix);
        light.Tile.SetOpacity((float)(_weight * opacity * light.Intensity));
    }

    private double Ease(double current, double goal) =>
        Math.Abs(current - goal) < .0002 ? goal : current + (goal - current) * _ease;

    internal void EndFrame()
    {
        foreach (var light in _lights)
        {
            if (light == null) continue;
            if (!light.Touched && light.Active)
            {
                light.Tile.SetOpacity(0);
                light.Active = false;
            }
            light.Touched = false;
        }
    }

    private Reflection Create(bool arc)
    {
        int w = arc ? ArcSize : StripWidth, h = arc ? ArcSize : StripHeight;
        var tile = new HighlightScene.Tile(scene, w, h);
        try
        {
            tile.Paint(arc ? Paint(w, h, true) : (_strip ??= Paint(w, h, false)));
            return new Reflection(tile);
        }
        catch
        {
            tile.Dispose();
            throw;
        }
    }

    private Half[] Paint(int w, int h, bool arc)
    {
        var data = new Half[w * h * 4];
        static double Bell(double t) => Math.Exp(-t * t);
        // Leave an unlit texel at the outside for bilinear filtering.
        for (int y = 1; y < h - 1; ++y)
        for (int x = 1; x < w - 1; ++x)
        {
            double u = (x + .5) / w * 2 - 1, v = (y + .5) / h * 2 - 1;
            double mask;
            if (arc)
            {
                double r = Math.Sqrt(u * u + v * v);
                if (r <= .69 || r >= .98) continue;
                double dot = (.42 * u + .907 * v) / r;
                mask = (.8 * Bell((r - .883) / .034) + .2 * Bell((r - .86) / .082))
                    * (Bell((1 + dot) * 5.5) + .42 * Bell((1 - dot) * 7.5))
                    * Math.Min(1, (.98 - r) / .04);
            }
            else
            {
                double d = v + .52;
                mask = .78 * Bell(u * 3.1) * Bell(d * 5.4)
                    + .22 * Bell(u * 2.25) * Bell((d - .15) * 1.99);
            }
            // Alpha remains zero. Only the added, slightly cool light is
            // composed, preserving the original SDR surface and its contrast.
            int i = (y * w + x) * 4;
            double n = headroom * mask;
            data[i] = (Half)(n * .91);
            data[i + 1] = (Half)(n * .965);
            data[i + 2] = (Half)n;
        }
        return data;
    }

    public void Dispose()
    {
        foreach (var light in _lights) light?.Tile.Dispose();
    }
}
