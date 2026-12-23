using System.Net.Http;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal sealed class QqListenProbe : ListenProbe
{
    private readonly QQMusicApiClient _client;
    private readonly HttpClient? _transport;
    private readonly string _mid;
    private readonly string _media;
    private readonly long _generation;
    private readonly string _account;
    private readonly bool _hasCookie;
    private readonly int _fee;
    private readonly bool _member;
    private readonly bool _synced;
    internal override bool SignedIn => _account.Length != 0 && _hasCookie;
    internal override bool Member => _member || _client.IsVip;
    internal override bool ProfileKnown => _synced && _client.HasHomeProfile && _client.MembershipKnown;
    internal override bool IsCurrent => _generation == _client.LoginGeneration && _account == _client.AccountId &&
        _hasCookie == _client.HasCookie && _song.Source == MusicSource.QQ && _song.Id == _id && _song.ExternalId == _mid &&
        (_song.MediaMid ?? "") == _media && _song.DurationMs == _duration && _song.Fee == _fee;
    internal override bool LoginExpired => _client.NeedsLogin || (_hasCookie && !SignedIn);
    internal override MusicSource Source => MusicSource.QQ;
    internal override long Revision => _generation;
    internal string CacheOwner => FreeSnapshotStore.ScopeOwner(MusicSource.QQ, _account);

    internal QqListenProbe(QQMusicApiClient client, TrackItem song, HttpClient? transport = null, Func<long>? clock = null) : base(song, clock)
    {
        _client = client;
        _transport = transport;
        _mid = song.ExternalId;
        _media = song.MediaMid ?? "";
        _generation = client.LoginGeneration;
        _account = client.AccountId;
        _hasCookie = client.HasCookie;
        _fee = song.Fee;
        _member = client.IsVip;
        _synced = client.HasHomeProfile;
    }

    internal static bool Supports(TrackItem song) => QqMediaCheck.Supports(song);

    internal override string? SongPage => IsCurrent && QqMediaCheck.ValidId(_mid)
        ? $"https://y.qq.com/n/ryqq/songDetail/{_mid}" : null;

    internal static bool CanBuffer(TrackItem song) => song.Source == MusicSource.QQ &&
        !song.IsLocal && !song.OfflineOnly && song.CloudSongId == 0 &&
        song.DurationMs is >= 45000 and <= 86400000 && Supports(song);

    internal async Task<FreeSnapshotSaveResult?> BufferAsync(FreeSnapshotStore store, int limitMb,
        Func<bool> current, CancellationToken ct, Func<Uri, CancellationToken, Task<HttpResponseMessage>>? fetch = null)
    {
        bool Allowed() => current() && CanBuffer(Track);
        if (!Allowed()) return null;
        var owner = CacheOwner;
        if (await store.FindAsync(Track, owner, ct).ConfigureAwait(false) != null)
            return new FreeSnapshotSaveResult(FreeSnapshotSaveStatus.Existing, 0);
        var asset = await _client.GetFreeSnapshotAssetAsync(Track, Allowed, ct, _transport).ConfigureAwait(false);
        if (!Allowed() || asset == null) return null;
        return await store.SaveAsync(Track, owner, asset, fetch ?? BackgroundAudioBuffer.OpenQqAsync,
            Allowed, null, ct, limitMb,
            pruneAfterSave: false).ConfigureAwait(false);
    }

    protected override Task<(ListenSample Sample, Uri? Url)> FetchAsync(CancellationToken ct) =>
        _client.CheckQqStandardAsync(_mid, _media, _duration, () => IsCurrent && !LoginExpired, _transport, ct);
}

public sealed partial class QQMusicApiClient
{
    internal async Task<FreeSnapshotAsset?> GetFreeSnapshotAssetAsync(TrackItem song, Func<bool> current,
        CancellationToken ct, HttpClient? cdn = null, Action<SongAccessIssue>? unavailable = null)
    {
        if (!QqListenProbe.CanBuffer(song))
        {
            unavailable?.Invoke(new("不适用", "曲目标识或时长不符合整首缓存条件。"));
            return null;
        }
        if (!current())
        {
            unavailable?.Invoke(new("账号变化", "账号状态已变化，请重新尝试。"));
            return null;
        }
        var (sample, uri) = await CheckQqStandardAsync(song.ExternalId, song.MediaMid ?? "", song.DurationMs,
            current, cdn, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!current())
        {
            unavailable?.Invoke(new("账号变化", "账号状态已变化，请重新尝试。"));
            return null;
        }
        if (sample.Access != QqAccess.DurationMatches || uri == null)
        {
            unavailable?.Invoke(NeedsLogin ? SongAccessIssue.Session :
                SongAccessIssue.FromProbe(sample) ?? SongAccessIssue.Unknown);
            return null;
        }
        bool mp3 = uri.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);
        return new FreeSnapshotAsset(uri, mp3 ? ".mp3" : ".m4a", 0, sample.DurationMs);
    }

    // Same standard files and transports as the player. No enhanced formats, other providers,
    // stored playback URLs, progress reports, claims or ad endpoints.
    internal async Task<(ListenSample Sample, Uri? Url)> CheckQqStandardAsync(
        string mid, string hint, long duration, Func<bool> current, HttpClient? cdn, CancellationToken ct)
    {
        if (duration is < 45_000 or > 86_400_000) return (new(QqAccess.Unverified), null);
        var meta = await ResolveSongFileMetaAsync(mid, hint, ct).ConfigureAwait(false);
        var fileId = !string.IsNullOrEmpty(meta?.MediaMid) ? meta.MediaMid : hint.Length > 0 ? hint : mid;
        if (!QqMediaCheck.ValidId(fileId) || (hint.Length > 0 && hint != fileId))
            return (new(QqAccess.Unverified), null);
        bool denied = false, failed = false, ambiguous = false;
        SongAccessIssue? issue = null;
        var m4a = $"C400{fileId}.m4a";
        var mp3 = $"M500{fileId}.mp3";
        var candidates = new List<(string?, bool)>();
        var triedFiles = new HashSet<string>(StringComparer.Ordinal);
        if (HasCookie)
        {
            if (meta?.Size128 > 1) candidates.Add((mp3, false));
            candidates.Add((m4a, false));
        }
        candidates.Add((null, true));
        candidates.Add((m4a, true));
        if (meta?.Size128 > 1) candidates.Add((mp3, true));

        foreach (var (file, web) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!current()) return (new(QqAccess.Changed), null);
            long freeTime = 0;
            var (url, code) = await RequestVkeyAsync(mid, file, web, ct, strict: true,
                observeValidated: item => freeTime = FreeListenClock.Read(item),
                onIssue: next => issue = SongAccessIssue.Prefer(issue, next)).ConfigureAwait(false);
            if (!current()) return (new(QqAccess.Changed), null);
            if (code == -1314) return (new(QqAccess.RightsRestricted) { Issue = issue }, null);
            if (code == NetworkUnavailable) { failed = true; continue; }
            if (code == 104003) { denied = true; continue; }
            if (code != 0 || string.IsNullOrEmpty(url)) continue;
            if (!QqMediaCheck.TryAddress(url, fileId, out var uri))
            {
                ambiguous = true;
                continue;
            }
            if (!triedFiles.Add(uri.AbsolutePath)) continue;
            var sample = await QqMediaCheck.MeasureAsync(uri, duration, meta?.Size128 ?? 0, cdn, ct)
                .ConfigureAwait(false);
            if (sample.Access == QqAccess.Unverified && uri.AbsolutePath.EndsWith(".mp3", StringComparison.Ordinal))
            {
                ambiguous = true;
                continue;
            }
            return sample.Access == QqAccess.DurationMatches
                ? (sample with { FreeTimeReading = freeTime }, uri) : (sample, null);
        }
        if (denied && HasCookie && current()) await CheckPlaybackLoginAsync(ct).ConfigureAwait(false);
        return (new(failed ? QqAccess.Network : ambiguous ? QqAccess.Unverified :
            denied ? QqAccess.Denied : QqAccess.Unknown) { Issue = issue }, null);
    }
}
