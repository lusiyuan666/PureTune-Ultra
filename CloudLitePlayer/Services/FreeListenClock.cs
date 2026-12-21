using System.Text.Json;

namespace CloudLitePlayer.Services;

// A preview length, an audio URL lifetime and the duration of the song are not
// remaining free time. Even a positive remainTime has no guaranteed time unit.
// Require two independent readings counting down at one unit per real second.
internal sealed class FreeListenClock
{
    private (long Seconds, long At)? _previous;
    private long? _expires;

    internal static long Read(JsonElement song)
    {
        if (song.ValueKind != JsonValueKind.Object ||
            !song.TryGetProperty("freeTimeTrialPrivilege", out var entry) || entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("userConsumable", out var user) || user.ValueKind != JsonValueKind.True ||
            !entry.TryGetProperty("resConsumable", out var resource) || resource.ValueKind != JsonValueKind.True ||
            !entry.TryGetProperty("remainTime", out var remaining) || remaining.ValueKind != JsonValueKind.Number ||
            !remaining.TryGetInt64(out long seconds) || seconds is <= 0 or > 86400)
            return 0;
        return seconds;
    }

    internal void Reset()
    {
        _previous = null;
        _expires = null;
    }

    internal bool Observe(long seconds, long now)
    {
        if (seconds is <= 0 or > 86400)
        {
            Reset();
            return false;
        }
        var last = _previous;
        _previous = (seconds, now);
        long elapsed = now - (last?.At ?? now);
        if (last is { } prior && elapsed is >= 4000 and <= 150000 &&
            Math.Abs((prior.Seconds - seconds) * 1000 - elapsed) <= 1300)
        {
            _expires = now + seconds * 1000;
            return true;
        }
        _expires = null;
        return false;
    }

    internal bool HasExpired(long now) => _expires is long end && now >= end;

    internal int? SecondsLeft(long now)
    {
        if (_expires is not long end || _previous is not { } sample || now < sample.At ||
            now >= end || now - sample.At > 150000) return null;
        return (int)((end - now + 999) / 1000);
    }

    internal static string Format(int seconds) => seconds >= 3600
        ? $"{seconds / 3600}:{seconds % 3600 / 60:00}:{seconds % 60:00}"
        : $"{seconds / 60:00}:{seconds % 60:00}";
}
