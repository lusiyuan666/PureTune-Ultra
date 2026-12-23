using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal readonly record struct FreeListenDecision(string? Text, bool Recheck = false,
    bool Prompt = false, bool Playable = false, bool Recovered = false);

// Keep evidence in memory, scoped to a platform session and recording.
// A settings toggle, public song, subscription or replacement source isn't a grant.
internal sealed class FreeListenReminder
{
    private (MusicSource Source, long Revision)? _session;
    private (long Id, string? Mid, long Duration)? _restricted;
    private long _restrictedAt;
    private long? _promptAt;
    private bool _announced;
    internal FreeListenClock Clock { get; } = new();

    internal void Reset()
    {
        _session = null;
        _restricted = null;
        _promptAt = null;
        _announced = false;
        Clock.Reset();
    }

    internal static bool Eligible(ListenProbe probe) =>
        probe.IsCurrent && probe.SignedIn && probe.ProfileKnown && !probe.Member && !probe.LoginExpired &&
        probe.Track.Fee == 1 && probe.Track.DurationMs is >= 45000 and <= 86400000 &&
        ListenProbe.CanCheck(probe.Track);

    internal static bool IsPreview(ListenSample sample) =>
        sample.Access == QqAccess.Preview ||
        (sample.Access == QqAccess.Short && sample.DurationMs is >= 28000 and <= 32000);

    internal FreeListenDecision Observe(ListenProbe probe, ListenSample sample, bool manual)
    {
        if (!probe.IsCurrent || sample.Access == QqAccess.Changed) return default;
        string label = probe.Brand;
        var ordinary = new FreeListenDecision(manual ? $"{label} · {sample.Summary}" : null);
        if (!Eligible(probe)) return ordinary;
        var session = (probe.Source, probe.Revision);
        if (_session != session)
        {
            Reset();
            _session = session;
        }
        var key = (probe.Track.Id, probe.Track.ExternalId, probe.Track.DurationMs);
        long now = probe.Now;
        if (IsPreview(sample) || sample.Access == QqAccess.Denied)
        {
            bool first = _restricted != key;
            // Regular QQ Music can deny the whole track instead of returning a 30-second clip.
            bool show = (IsPreview(sample) || probe.Source == MusicSource.QQ) &&
                (manual || _promptAt == null || now - _promptAt >= 60000);
            if (show) _promptAt = now;
            _restricted = key;
            _restrictedAt = now;
            _announced = false;
            Clock.Reset();
            return new(first || manual ? $"{label} · {sample.Summary}" : null, true, show);
        }
        if (sample.Access != QqAccess.DurationMatches || !probe.HasFreshPlayback)
            return ordinary;

        bool recovered = _restricted == key && now - _restrictedAt is >= 0 and <= 600000;
        bool notify = !_announced || manual || recovered;
        _restricted = null;
        _announced = true;
        _promptAt = null;
        Clock.Observe(sample.FreeTimeReading, now);
        string? text = !notify ? null : recovered ? $"{label}免费听已生效 · 本曲已恢复完整播放" :
            $"{label}免费听模式 · 已核实本曲可完整播放";
        return new(text, Playable: true, Recovered: recovered);
    }

    // A confirmed entitlement has no assumed end time. Back off after 30 minutes,
    // but only fresh provider responses can change its state. Unclaimed prompts are bounded.
    internal static int NextDelaySeconds(int attempt, long elapsedMs, bool waiting, bool playable,
        bool confirmClock, int failures = 0)
    {
        if (elapsedMs < 0) return 0;
        if (failures > 0) return failures <= 3 ? failures * 15 : 0;
        if (playable)
        {
            if (confirmClock && attempt < 2) return 5;
            return elapsedMs < 1800000 ? 90 : 120;
        }
        if (!waiting || elapsedMs >= 600000) return 0;
        return attempt switch { 0 => 6, 1 => 10, < 7 => 15, < 12 => 30, _ => 60 };
    }
}
