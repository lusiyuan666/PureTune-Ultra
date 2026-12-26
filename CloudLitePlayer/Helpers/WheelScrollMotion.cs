namespace CloudLitePlayer.Helpers;

// Each input contributes a finite impulse; overlapping inputs add without
// restarting older impulses or competing to set the viewer's offset.
internal sealed class WheelScrollMotion(bool horizontal, double initialOffset, TrackScrollPanel? trackPanel, WheelInputCadence? cadence, double pixelScale = 0, bool preferencePanel = false)
{
    internal const double DistancePerDetent = 110.4;
    private readonly List<(double Start, double Distance, double Duration)> _steps = [];
    private double _target = initialOffset;
    private double _unroundedTarget = initialOffset;

    internal bool Horizontal { get; } = horizontal;
    internal TrackScrollPanel? TrackPanel { get; } = trackPanel;
    internal bool Finished => _steps.Count == 0;

    internal void Add(double delta, double offset, double limit, double now)
    {
        if (_steps.Count > 0 && Math.Sign(delta) != Math.Sign(_steps[^1].Distance))
        {
            // Reverse from the displayed position without waiting for the old tail.
            _steps.Clear();
            _unroundedTarget = _target = offset;
        }
        // WPF rounds the arranged offset at rest. Match that endpoint during
        // interpolation, retaining fractional wheel input for subsequent steps.
        _unroundedTarget = Math.Clamp(_unroundedTarget + delta, 0, limit);
        double next = pixelScale > 0 && _unroundedTarget < limit
            ? Math.Min(limit, Math.Round(_unroundedTarget * pixelScale) / pixelScale)
            : _unroundedTarget;
        if (next != _target)
        {
            double duration = preferencePanel ? 0.220 :
                cadence?.Duration(now, delta) ?? (Horizontal ? 0.23 : 0.175);
            // Keep new detents (especially reversals) on the same clock as the
            // in-flight movement after a delayed frame.
            double start = _previousFrame.HasValue ? _frameSeconds + (now - _lastTickSeconds) : now;
            _steps.Add((start, next - _target, duration));
        }
        _target = next;
    }

    // WPF can deliver two rendering callbacks back-to-back after a busy UI tick.
    // Use their intended display times so the panel does not race ahead and then stall.
    private TimeSpan? _previousFrame;
    private double _frameSeconds;
    private double _requestedSeconds;
    private double _lastTickSeconds;

    internal double OffsetAtFrame(TimeSpan frame, double now, int refreshHz)
    {
        double elapsed = _previousFrame is { } previous ? (frame - previous).TotalSeconds : 0;
        _previousFrame = frame;
        _lastTickSeconds = now;
        if (elapsed <= 0 || elapsed >= 0.1)
            _frameSeconds = _requestedSeconds = now;
        else if ((preferencePanel || TrackPanel != null) && refreshHz >= 90)
        {
            // A missed refresh in the steep part of the curve used to double the
            // next displacement. Recover one lost interval over four frames. Keep
            // the same time bound when the renderer stays behind or the rate changes.
            _requestedSeconds = Math.Clamp(_requestedSeconds + elapsed, now - 0.025, now + 0.025);
            _frameSeconds = Math.Max(now - 0.025, Math.Min(_requestedSeconds, _frameSeconds + 1.25 / refreshHz));
        }
        else
        {
            // Bound a single hitch to two refresh periods, without accumulating
            // a long tail when the renderer is consistently slower than the screen.
            double step = Math.Min(elapsed, 2d / Math.Max(1, refreshHz));
            _frameSeconds = _requestedSeconds = Math.Clamp(_frameSeconds + step, now - 0.025, now + 0.025);
        }
        return OffsetAt(_frameSeconds);
    }

    internal double OffsetAt(double now)
    {
        double remaining = 0;
        for (int i = _steps.Count - 1; i >= 0; i--)
        {
            var (start, distance, duration) = _steps[i];
            double progress = Math.Max(0, (now - start) / duration);
            if (progress >= 1)
                _steps.RemoveAt(i);
            else
            {
                double tail = 1 - progress;
                double squared = tail * tail;
                // Symmetric cubic easing keeps successive wheel pulses overlapping
                // through the midpoint instead of alternating sharp peaks and lulls.
                remaining += distance * (preferencePanel
                    ? squared * (1 + 2 * progress)
                    : squared * squared * (1 + 4 * progress));
            }
        }
        return _target - remaining;
    }
}

internal sealed class WheelInputCadence
{
    private double _lastInput = double.NegativeInfinity;

    internal double Duration(double now, double distance)
    {
        // Spread isolated notches over more refreshes. Closely spaced packets
        // and small deltas from precision wheels retain the faster response.
        double isolated = Math.Clamp((now - _lastInput - 0.10) / 0.20, 0, 1);
        _lastInput = now;
        double detents = Math.Min(1, Math.Abs(distance) / WheelScrollMotion.DistancePerDetent);
        return 0.175 + 0.10 * isolated * detents;
    }
}
