using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// Explicit file actions must check download rights separately from playback.
// Only free, unprotected standard files are eligible. Never use a fallback recording.
internal sealed record PublicSongFile(Uri Address, string Extension, long Bytes, long DurationMs)
{
    internal const int MaxBytes = 128 * 1024 * 1024;
    internal static bool Supported(TrackItem song) =>
        !song.IsLocal && song.CloudSongId == 0 && song.Id > 0 && song.DurationMs is >= 1000 and <= 86400000 &&
        (song.Source == MusicSource.Netease ||
            song.Source == MusicSource.QQ && QqMediaCheck.Supports(song));

    internal static bool Matches(long expected, long actual) =>
        expected is >= 1000 and <= 86400000 && actual is >= 1000 and <= 86400000 &&
        Math.Abs(expected - actual) <= Math.Min(2000, expected / 10);

    private static long? Number(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var n) ? n : null;

    private static string? Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    internal static bool NetPermission(JsonElement root, TrackItem song)
    {
        if (song.Source != MusicSource.Netease || !Supported(song) || song.Fee != 0 ||
            Number(root, "code") != 200 ||
            !root.TryGetProperty("songs", out var tracks) || tracks.ValueKind != JsonValueKind.Array || tracks.GetArrayLength() != 1 ||
            !root.TryGetProperty("privileges", out var rights) || rights.ValueKind != JsonValueKind.Array || rights.GetArrayLength() != 1)
            return false;
        var item = tracks[0];
        var permission = rights[0];
        return Number(item, "id") == song.Id && Number(permission, "id") == song.Id &&
            Number(item, "fee") == 0 && Number(item, "st") == 0 &&
            Matches(song.DurationMs, Number(item, "dt") ?? 0) &&
            Number(permission, "fee") == 0 && Number(permission, "payed") == 0 &&
            Number(permission, "st") == 0 && Number(permission, "dl") >= 128000 &&
            Number(permission, "pl") >= 128000 &&
            Text(permission, "dlLevel") is "standard" or "higher" or "exhigh" or "lossless" or "hires" or "jymaster";
    }

    internal static PublicSongFile? FromNetResponse(JsonElement root, TrackItem song)
    {
        if (song.Source != MusicSource.Netease || !Supported(song) || song.Fee != 0 ||
            Number(root, "code") != 200 || !root.TryGetProperty("data", out var item) ||
            Number(item, "id") != song.Id || Number(item, "code") != 200 ||
            Number(item, "fee") != 0 || Number(item, "payed") != 0 ||
            Text(item, "level") != "standard" || Text(item, "type") != "mp3" || Text(item, "encodeType") != "mp3" ||
            Number(item, "br") is not (>= 32000 and < 128500) ||
            item.TryGetProperty("freeTrialInfo", out var trial) && trial.ValueKind != JsonValueKind.Null ||
            Number(item, "size") is not long size || size is <= 1024 or > MaxBytes ||
            Number(item, "time") is not long duration || !Matches(song.DurationMs, duration) ||
            !NeteaseAudioUrlPolicy.TryGetTrustedUri(Text(item, "url"), out var uri) ||
            !uri.AbsolutePath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
            return null;
        return new(new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri, ".mp3", size, duration);
    }

    internal static bool QqPermission(JsonElement root, TrackItem song, out string file, out long mp3, out long aac)
    {
        file = "";
        mp3 = aac = 0;
        if (song.Source != MusicSource.QQ || !Supported(song) || song.Fee != 0 ||
            Number(root, "code") != 0 || !root.TryGetProperty("req_1", out var response) ||
            Number(response, "code") != 0 || !response.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("track_info", out var item) ||
            Number(item, "id") != song.Id || Text(item, "mid") != song.ExternalId ||
            Number(item, "status") != 0 || Number(item, "type") != 0 ||
            Number(item, "interval") is not long seconds || seconds is < 1 or > 86400 ||
            !Matches(song.DurationMs, seconds * 1000) ||
            !item.TryGetProperty("pay", out var pay) || Number(pay, "pay_down") != 0 ||
            Number(pay, "pay_play") != 0 || Number(pay, "pay_month") != 0 || Number(pay, "time_free") != 0 ||
            Number(pay, "price_track") != 0 || Number(pay, "price_album") != 0 || Number(pay, "pay_status") != 0 ||
            !item.TryGetProperty("action", out var action) || Number(action, "msgdown") != 0 ||
            Number(action, "msgid") != 0 || Number(action, "msgpay") != 0 ||
            !item.TryGetProperty("file", out var info) || Text(info, "media_mid") is not string mid ||
            !QqMediaCheck.ValidId(mid) || !string.IsNullOrEmpty(song.MediaMid) && mid != song.MediaMid)
            return false;
        file = mid;
        mp3 = Number(info, "size_128mp3") ?? 0;
        aac = Number(info, "size_96aac") ?? 0;
        return mp3 is > 1024 and <= MaxBytes || aac is > 1024 and <= MaxBytes;
    }
}

public partial class NeteaseApiClient
{
    internal async Task<bool> CanSavePublicSongAsync(TrackItem song, CancellationToken ct)
    {
        if (!PublicSongFile.Supported(song) || song.Source != MusicSource.Netease || song.Fee != 0) return false;
        var revision = SessionRevision;
        using var detail = await PostWeApiAsync("/weapi/v3/song/detail",
            new { c = JsonSerializer.Serialize(new[] { new { id = song.Id } }) }, ct).ConfigureAwait(false);
        return revision == SessionRevision && PublicSongFile.NetPermission(detail.RootElement, song);
    }

    internal async Task<PublicSongFile?> GetPublicSongFileAsync(TrackItem song, CancellationToken ct)
    {
        long session = SessionRevision;
        if (!await CanSavePublicSongAsync(song, ct).ConfigureAwait(false) || session != SessionRevision) return null;
        ct.ThrowIfCancellationRequested();
        using var reply = await PostEApiAsync("/api/song/enhance/download/url/v1",
            new { id = song.Id, level = "standard" }, ct).ConfigureAwait(false);
        return session == SessionRevision ? PublicSongFile.FromNetResponse(reply.RootElement, song) : null;
    }
}

public sealed partial class QQMusicApiClient
{
    internal async Task<(string Mid, long Mp3, long Aac)?> GetPublicSongPermissionAsync(TrackItem song, CancellationToken ct)
    {
        if (!PublicSongFile.Supported(song) || song.Source != MusicSource.QQ || song.Fee != 0) return null;
        long generation = LoginGeneration;
        using var detail = await PostPublicAsync("music.pf_song_detail_svr", "get_song_detail_yqq",
            new Dictionary<string, object?> { ["song_mid"] = song.ExternalId, ["song_id"] = 0 }, ct).ConfigureAwait(false);
        return generation == LoginGeneration &&
            PublicSongFile.QqPermission(detail.RootElement, song, out var mid, out var mp3, out var aac)
            ? (mid, mp3, aac) : null;
    }

    internal async Task<PublicSongFile?> GetPublicSongFileAsync(TrackItem song, CancellationToken ct, HttpClient? media = null)
    {
        long generation = LoginGeneration, id = song.Id, duration = song.DurationMs;
        string mid = song.ExternalId;
        bool Current() => generation == LoginGeneration && song.Source == MusicSource.QQ &&
            song.Id == id && song.ExternalId == mid && song.DurationMs == duration &&
            song.Fee == 0 && !song.IsLocal && song.CloudSongId == 0;
        if (await GetPublicSongPermissionAsync(song, ct).ConfigureAwait(false) is not { } permission ||
            !Current() || duration < 45000) return null;
        var (sample, uri) = await CheckPublicStandardAsync(mid, permission.Mid, duration,
            Current, media, ct).ConfigureAwait(false);
        if (!Current() || sample.Access != QqAccess.DurationMatches || uri == null ||
            !QqMediaCheck.TryAddress(uri.AbsoluteUri, permission.Mid, out var checkedUri)) return null;
        bool mp3 = checkedUri.AbsolutePath.EndsWith(".mp3", StringComparison.Ordinal);
        long size = mp3 ? permission.Mp3 : permission.Aac;
        return size is > 1024 and <= PublicSongFile.MaxBytes
            ? new(checkedUri, mp3 ? ".mp3" : ".m4a", size, sample.DurationMs) : null;
    }

    // Only used after GetPublicSongPermissionAsync verifies a non-paid, non-timed file.
    private async Task<(ListenSample Sample, Uri? Url)> CheckPublicStandardAsync(
        string mid, string hint, long duration, Func<bool> current, HttpClient? cdn, CancellationToken ct)
    {
        if (duration is < 45_000 or > 86_400_000) return (new(QqAccess.Unverified), null);
        var meta = await ResolveSongFileMetaAsync(mid, hint, ct).ConfigureAwait(false);
        var fileId = !string.IsNullOrEmpty(meta?.MediaMid) ? meta.MediaMid : hint.Length > 0 ? hint : mid;
        if (!QqMediaCheck.ValidId(fileId) || (hint.Length > 0 && hint != fileId))
            return (new(QqAccess.Unverified), null);
        bool denied = false, failed = false, ambiguous = false;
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
            var (url, code) = await RequestVkeyAsync(mid, file, web, ct, strict: true).ConfigureAwait(false);
            if (!current()) return (new(QqAccess.Changed), null);
            if (code == -1314) return (new(QqAccess.RightsRestricted), null);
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
                ? (sample, uri) : (sample, null);
        }
        if (denied && HasCookie && current()) await CheckPlaybackLoginAsync(ct).ConfigureAwait(false);
        return (new(failed ? QqAccess.Network : ambiguous ? QqAccess.Unverified :
            denied ? QqAccess.Denied : QqAccess.Unknown), null);
    }
}
