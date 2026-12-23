using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal sealed class NeteaseListenProbe : ListenProbe
{
    private readonly NeteaseApiClient _client;
    private readonly long _account;
    private readonly int _vipType;
    private readonly int _fee;
    private readonly Func<Uri, CancellationToken, Task<HttpResponseMessage>> _read;

    internal NeteaseListenProbe(NeteaseApiClient client, TrackItem song,
        Func<Uri, CancellationToken, Task<HttpResponseMessage>>? read = null,
        Func<long>? clock = null) : base(song, clock)
    {
        _client = client;
        Revision = client.SessionRevision;
        _account = client.CurrentUser.UserId;
        _vipType = client.CurrentUser.VipType;
        _fee = song.Fee;
        _read = read ?? client.OpenAudioResponseAsync;
    }

    internal static bool Supports(TrackItem song) =>
        song.Source == MusicSource.Netease && song.CloudSongId == 0 && song.Id > 0;
    internal override MusicSource Source => MusicSource.Netease;
    internal override long Revision { get; }
    internal override bool SignedIn => _account > 0;
    internal override bool Member => _vipType > 0;
    internal override bool ProfileKnown => SignedIn && IsCurrent && _client.CurrentUser.MembershipKnown;
    internal override bool IsCurrent => _client.SessionRevision == Revision && _client.CurrentUser.UserId == _account &&
        _client.CurrentUser.VipType == _vipType && Supports(_song) && _song.Id == _id &&
        _song.Fee == _fee && _song.DurationMs == _duration;
    internal override bool LoginExpired => SignedIn && !_client.CurrentUser.IsLoggedIn;
    internal override string? SongPage => IsCurrent ? $"https://music.163.com/song?id={_id}" : null;

    // The trial flag and the media are authoritative for this song. remainTime can
    // be zero both before and after the listener earns official free listening time.
    protected override async Task<(ListenSample Sample, Uri? Url)> FetchAsync(CancellationToken ct)
    {
        if (_duration is < 45_000 or > 86_400_000) return (new(QqAccess.Unverified), null);
        long time = 0, bytes = 0, freeTime = 0;
        bool preview = false, matched = false;
        SongAccessIssue? issue = _fee == 4 ? SongAccessIssue.Album : null;
        void Observe(JsonElement root)
        {
            issue = SongAccessIssue.Prefer(issue, SongAccessIssue.Netease(root, _id));
            matched = false;
            freeTime = 0;
            if (!root.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array ||
                rows.GetArrayLength() != 1 || rows[0].ValueKind != JsonValueKind.Object) return;
            var item = rows[0];
            if (Number(item, "id") != _id || Number(item, "code") is not (200 or 0)) return;
            matched = true;
            freeTime = FreeListenClock.Read(item);
            time = Number(item, "time");
            bytes = Number(item, "size");
            preview = item.TryGetProperty("freeTrialInfo", out var trial) && trial.ValueKind != JsonValueKind.Null;
            if (!preview) return;
            long start = Number(trial, "start"), end = Number(trial, "end");
            if (start < 0 || end < 0) { start = Number(trial, "st"); end = Number(trial, "et"); }
            time = start >= 0 && end > start && end - start <= 300 ? (end - start) * 1000 :
                time > 0 && time < _duration - 2000 ? time : 0;
        }
        var result = await _client.InspectStandardAsync(_id, Observe, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!IsCurrent) return (new(QqAccess.Changed), null);
        if (!matched) return (new(QqAccess.Unknown) { Issue = issue }, null);
        if (preview) return (new(QqAccess.Preview, time) { Issue = issue }, null);
        if (!NeteaseAudioUrlPolicy.TryGetTrustedUri(result.Url, out var address)) return (new(QqAccess.Unknown) { Issue = issue }, null);
        var declared = QqMediaCheck.Classify(_duration, time);
        if (declared.Access != QqAccess.DurationMatches) return (declared, null);
        if (result.Size != bytes || bytes is < 1024 or > int.MaxValue || result.Level != "standard")
            return (new(QqAccess.Unverified), null);

        var uri = new UriBuilder(address) { Scheme = "https", Port = -1 }.Uri;
        using var response = await _read(uri, ct).ConfigureAwait(false);
        var headers = response.Content.Headers;
        if (response.StatusCode != HttpStatusCode.OK || headers.ContentRange != null ||
            headers.ContentLength != bytes || headers.ContentEncoding.Count != 0)
            return (new(QqAccess.Unverified), null);
        byte[] startBytes = new byte[(int)Math.Min(bytes, 32768)];
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await stream.ReadExactlyAsync(startBytes, ct).ConfigureAwait(false);
        long measured = startBytes.AsSpan(4, 4).SequenceEqual("ftyp"u8)
            ? QqMediaCheck.M4aDuration(startBytes, (int)bytes, true, out _)
            : QqMediaCheck.Mp3Duration(startBytes, (int)bytes, bytes);
        var sample = QqMediaCheck.Classify(_duration, measured);
        return sample.Access == QqAccess.DurationMatches
            ? (sample with { FreeTimeReading = freeTime }, uri) : (sample, null);
    }

    private static long Number(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var prop) &&
        prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out long result) ? result : -1;
}
