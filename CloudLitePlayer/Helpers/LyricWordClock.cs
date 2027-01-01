using System.Diagnostics;
using System.Windows.Media;

namespace CloudLitePlayer.Helpers;

// Interpolate between the player's 50 ms position reports. The render loop never
// takes the mixer lock, and only the current, visible QRC line gets frame callbacks.
public sealed class LyricWordClock
{
    // One mutable colour source for every resting row and every unsung gradient stop.
    public SolidColorBrush RestingBrush { get; } = new(Color.FromRgb(155,155,155));
    internal GradientStop RestingStop { get; } = new(Color.FromRgb(155,155,155), 1);
    internal void SetRestingInk(Color color)
    {
        if (RestingBrush.Color == color) return;
        RestingStop.Color = RestingBrush.Color = color;
    }

    internal static double ResolveSpeed(double? percent, int oldIndex) =>
        percent is >= 20 and <= 170 ? percent.Value : oldIndex switch { 0 => 80, 2 => 124, 3 => 168, _ => 100 };

    internal double SweepPace { get; private set; } = 100;
    internal void SetPace(double value)
    {
        SweepPace = value;
        _target?.ShowPosition(Position);
    }

    internal KaraokeText.Prepared? Next { get; set; }
    private KaraokeText? _target;
    private bool _running, _subscribed;
    internal bool IsRendering => _subscribed;
    private double _position, _lastSample;
    private long _anchor;

    internal double Position => _running
        ? _position + Math.Min(85, Stopwatch.GetElapsedTime(_anchor).TotalMilliseconds)
        : _position;

    internal void Sync(double milliseconds, bool playing)
    {
        double predicted = Position;
        double error = milliseconds - predicted;
        bool stalled = playing && _anchor != 0 && milliseconds == _lastSample;
        // The cue check and progress timer can see the same mixer buffer a
        // few ms apart. An early duplicate is not evidence of buffering.
        if (stalled && Stopwatch.GetElapsedTime(_anchor).TotalMilliseconds < 40) return;
        // Ease out small mixer quantization errors. Seeks, pauses and offset
        // edits take effect immediately, even inside a single long word.
        _position = playing && _running && !stalled && Math.Abs(error) < 35
            ? predicted + error * 0.25 : milliseconds;
        _lastSample = milliseconds;
        _anchor = playing ? Stopwatch.GetTimestamp() : 0;
        _running = playing && !stalled;
        if (!_running || Math.Abs(error) >= 35 || !_subscribed) _target?.ShowPosition(_position);
        UpdateSubscription();
    }

    internal void Stop()
    {
        Next = null;
        _anchor = 0;
        _running = false;
        UpdateSubscription();
    }

    internal void Attach(KaraokeText text)
    {
        _target = text;
        text.ShowPosition(Position);
        UpdateSubscription();
    }

    internal void Detach(KaraokeText text)
    {
        if (_target != text) return;
        _target = null;
        UpdateSubscription();
    }

    private void UpdateSubscription()
    {
        bool needed = _target is { NeedsFrames: true } && _running;
        if (_subscribed == needed) return;
        _subscribed = needed;
        if (needed) CompositionTarget.Rendering += Render;
        else CompositionTarget.Rendering -= Render;
    }

    // Opt-in local diagnostics. Piggyback on real QRC ticks rather than
    // forcing a permanent Rendering subscriber (which would bias idle tests).
    private readonly bool _measure = Environment.GetEnvironmentVariable("PURETUNE_MEASURE_LYRICS") == "1";
    private long _firstStamp, _previousStamp, _maxGap;
    private int _frames, _over12;
    private void MeasureTick()
    {
        long now = Stopwatch.GetTimestamp();
        if (_previousStamp == 0 || Stopwatch.GetElapsedTime(_previousStamp, now).TotalMilliseconds > 350)
        {
            _firstStamp = _previousStamp = now;
            _frames = _over12 = 0;
            _maxGap = 0;
            return;
        }
        long gap = now - _previousStamp;
        _maxGap = Math.Max(_maxGap, gap);
        if (gap > Stopwatch.Frequency / 80) ++_over12;
        ++_frames;
        _previousStamp = now;
        var seconds = Stopwatch.GetElapsedTime(_firstStamp, now).TotalSeconds;
        if (seconds < 3) return;
        string sample = FormattableString.Invariant($"ticks={_frames} elapsed={seconds:F3} hz={_frames / seconds:F1} over12.5ms={_over12} maxMs={_maxGap * 1000d / Stopwatch.Frequency:F2}");
        _ = System.Threading.Tasks.Task.Run(() => Services.DiagnosticLogger.Info("LyricClock", sample));
        _firstStamp = now;
        _frames = _over12 = 0;
        _maxGap = 0;
    }

    private TimeSpan? _rendered;
    private void Render(object? sender, EventArgs e) =>
        EnsureRendered(((RenderingEventArgs)e).RenderingTime);

    // Both the WPF and embedded HDR paths must sample the same word position
    // even after pause or seek changes the order of Rendering subscriptions.
    internal void EnsureRendered(TimeSpan stamp)
    {
        // Layout and window position changes can trigger several callbacks for one presentation.
        if (!_subscribed || _rendered == stamp) return;
        _rendered = stamp;
        if (_measure) MeasureTick();
        _target?.ShowPosition(Position);
        if (_target is { NeedsFrames: false }) UpdateSubscription();
    }
}
