using System.Diagnostics;
using System.Windows.Media;

namespace CloudLitePlayer.Helpers;

// Interpolate between the player's 50 ms position reports. The render loop never
// takes the mixer lock, and only the current, visible QRC line gets frame callbacks.
public sealed class LyricWordClock
{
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
        UpdateSubscription();
        if (!_running || Math.Abs(error) >= 35) _target?.ShowPosition(_position);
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
        bool needed = _target != null && _running;
        if (_subscribed == needed) return;
        _subscribed = needed;
        if (needed) CompositionTarget.Rendering += Render;
        else CompositionTarget.Rendering -= Render;
    }

    private TimeSpan? _rendered;
    private void Render(object? sender, EventArgs e)
    {
        // Layout and window position changes can trigger several callbacks for one presentation.
        var stamp = ((RenderingEventArgs)e).RenderingTime;
        if (_rendered == stamp) return;
        _rendered = stamp;
        _target?.ShowPosition(Position);
    }
}
