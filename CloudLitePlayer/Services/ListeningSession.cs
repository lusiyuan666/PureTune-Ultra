using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// Captured when resolving the actual recording, before a different queue item can be selected.
internal readonly record struct ListenTarget(MusicSource Source, long Id, string Mid, string Account, long Generation)
{
    public override string ToString() => Source.ToString();
}
internal readonly record struct ListeningReport(ListenTarget Target, int Seconds, long StartedAt, long PlaylistId, bool IsStart = false);

internal sealed class ListeningSession
{
    private (MusicSource Source, long Id) _selected;
    private ListenTarget? _target;
    private long _startedAt, _playlist;
    private long _previousTime, _previousPosition, _heard;
    private bool _primed, _announced;
    private long _audio, _wall;

    public bool IsSelected(MusicSource source, long id) => _target != null && _selected == (source, id);
    public bool IsProvider(MusicSource source) => _target?.Source == source;
    public int HeardSeconds => (int)(_heard / TimeSpan.TicksPerSecond);
    public void Interrupt()
    {
        _primed = false;
        _audio = _wall = 0;
    }

    public ListeningReport? TakeStart()
    {
        if (_announced || HeardSeconds < 15 || !_target.HasValue) return null;
        _announced = true;
        return new ListeningReport(_target.Value, HeardSeconds, _startedAt, _playlist, IsStart: true);
    }

    public ListeningReport? Start(MusicSource source, long id, ListenTarget? target, long playlist, long unixTime)
    {
        // Reopening the same recording (quality, output switch or reconnect) keeps its clock.
        Interrupt();
        if (IsSelected(source, id) && target == _target) return null;
        var prior = Finish();
        if (source == MusicSource.Local || target is not { } actual || actual.Source == MusicSource.Local ||
            string.IsNullOrWhiteSpace(actual.Account)) return prior;
        _selected = (source, id);
        _target = actual;
        _playlist = source == actual.Source && playlist > 0 ? playlist : 0;
        _startedAt = unixTime;
        return prior;
    }

    // Only count advancing audio. A seek invalidates the baseline. Bound positive
    // corrections by monotonic time and ignore an unobserved gap (e.g. suspend).
    public void Observe(MusicSource source, long id, TimeSpan position, long elapsedTicks)
    {
        if (!IsSelected(source, id)) { Interrupt(); return; }
        long elapsed = elapsedTicks - _previousTime;
        long advance = position.Ticks - _previousPosition;
        if (_primed && elapsed is > 0 and <= 2 * TimeSpan.TicksPerSecond &&
            advance >= 0 && advance <= elapsed + TimeSpan.TicksPerSecond / 4)
        {
            // Account for the audio cursor's buffer-sized steps without counting pauses.
            var previous = Math.Min(_audio, _wall);
            _audio += advance;
            _wall += elapsed;
            _heard += Math.Min(_audio, _wall) - previous;
            if (Math.Abs(_wall - _audio) > TimeSpan.TicksPerSecond / 4) Interrupt();
        }
        else Interrupt();
        _previousTime = elapsedTicks;
        _previousPosition = position.Ticks;
        _primed = true;
    }

    public ListeningReport? Finish(bool discard = false)
    {
        var target = _target;
        int seconds = HeardSeconds;
        _target = null;
        _announced = false;
        _heard = 0;
        Interrupt();
        return !discard && seconds >= 15 && target.HasValue
            ? new ListeningReport(target.Value, seconds, _startedAt, _playlist) : null;
    }
}
