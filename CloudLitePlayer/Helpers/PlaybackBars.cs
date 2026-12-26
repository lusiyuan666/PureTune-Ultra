using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace CloudLitePlayer.Helpers;

/// <summary>Animate the three rounded bars without remeasuring a track every 50 ms.</summary>
public sealed class PlaybackBars : FrameworkElement
{
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(PlaybackBars),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PlayingProperty = DependencyProperty.Register(
        nameof(Playing), typeof(bool), typeof(PlaybackBars),
        new PropertyMetadata(false, (d, _) => ((PlaybackBars)d).Sync()));

    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public bool Playing { get => (bool)GetValue(PlayingProperty); set => SetValue(PlayingProperty, value); }

    private static readonly RectAnimation[] Motions =
    [
        Motion(0, 3.2, 13, 420),
        Motion(1, 12.4, 3.6, 340),
        Motion(2, 4.5, 12.4, 500)
    ];

    private RectangleGeometry[]? _bars;
    private bool _running;

    public PlaybackBars() => IsVisibleChanged += (_, _) => Sync();

    private static Rect Bar(int i, double h) => new(i * 4.8, 13 - h, 2.8, h);

    private static RectAnimation Motion(int i, double from, double to, int ms)
    {
        var motion = new RectAnimation(Bar(i, from), Bar(i, to), TimeSpan.FromMilliseconds(ms))
        {
            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever
        };
        Timeline.SetDesiredFrameRate(motion, 20);
        motion.Freeze();
        return motion;
    }

    private void Sync()
    {
        bool animate = Playing && IsVisible;
        if (_running == animate) return;
        _running = animate;
        _bars ??= [new(Bar(0, 5), 1.4, 1.4), new(Bar(1, 11.5), 1.4, 1.4), new(Bar(2, 7), 1.4, 1.4)];
        for (int i = 0; i < _bars.Length; i++)
            _bars[i].BeginAnimation(RectangleGeometry.RectProperty, animate ? Motions[i] : null);
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size constraint) => new(12.4, 13);

    protected override void OnRender(DrawingContext dc)
    {
        if (_running)
        {
            foreach (var bar in _bars!) dc.DrawGeometry(Fill, null, bar);
            return;
        }
        dc.DrawRoundedRectangle(Fill, null, Bar(0, 5), 1.4, 1.4);
        dc.DrawRoundedRectangle(Fill, null, Bar(1, 11.5), 1.4, 1.4);
        dc.DrawRoundedRectangle(Fill, null, Bar(2, 7), 1.4, 1.4);
    }
}
