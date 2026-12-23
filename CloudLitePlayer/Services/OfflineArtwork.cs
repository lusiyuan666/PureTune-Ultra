using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// Offline catalogues store only public album art. Never copy playback URLs,
// arbitrary hosts, local paths, credentials or signed query strings into them.
internal static class OfflineArtwork
{
    internal static string ForTrack(TrackItem track)
    {
        var url = PublicCover(track.Source, track.CoverUrl);
        return url.Length == 0 && track.Source == MusicSource.QQ ? QqAlbum(track.ExternalAlbumId) : url;
    }

    internal static string QqAlbum(string? mid) =>
        mid is { Length: > 0 and <= 64 } && mid.All(char.IsAsciiLetterOrDigit)
            ? $"https://y.gtimg.cn/music/photo_new/T002R300x300M000{mid}.jpg" : "";

    internal static string PublicCover(MusicSource source, string? value)
    {
        if (value is not { Length: > 0 and <= 1024 } || !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 || !uri.IsDefaultPort ||
            uri.Fragment.Length > 0 || (uri.Query.Length > 0 && !Regex.IsMatch(uri.Query, @"^\?param=\d{1,4}y\d{1,4}$")))
            return "";
        bool allowed = source switch
        {
            MusicSource.QQ => uri.Host == "y.gtimg.cn" &&
                Regex.IsMatch(uri.AbsolutePath, @"^/music/photo_new/T002(?:R\d+x\d+)?M000[A-Za-z0-9]+\.jpg$"),
            MusicSource.Netease => Regex.IsMatch(uri.Host, @"^p\d+\.music\.126\.net$") &&
                Regex.IsMatch(uri.AbsolutePath, @"^(?:/[\w.~-]+={0,2})*/[\w.~-]+\.(?:jpg|jpeg|png|webp)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            _ => false
        };
        return allowed ? $"https://{uri.Host}{uri.AbsolutePath}" : "";
    }

    // Old catalogues contain no pictures. Look up native IDs only within this account.
    // This runs on the catalogue worker, never per row or per scroll.
    private sealed record ArtRow(MusicSource Source, long Id, string? ExternalId, string? CoverUrl, string? ExternalAlbumId);

    private static string Identity(MusicSource source, long id, string? mid) =>
        source == MusicSource.QQ ? mid ?? "" : id > 0 ? id.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";

    internal static void Restore(IReadOnlyList<TrackItem> songs, string directory,
        MusicSource source, string? scope, CancellationToken ct)
    {
        if (scope is not { Length: 32 } || !scope.All(char.IsAsciiHexDigit)) return;
        var needed = songs.Where(t => t.Source == source && t.OfflineOnly && string.IsNullOrEmpty(t.CoverUrl))
            .ToLookup(t => Identity(source, t.Id, t.ExternalId), StringComparer.Ordinal);
        int left = needed.Count;
        if (left == 0 || !Directory.Exists(directory)) return;
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles(scope + "_*.json")
                         .OrderByDescending(f => f.LastWriteTimeUtc))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (file.Length is <= 0 or > 32 * 1024 * 1024 || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    var rows = JsonSerializer.Deserialize<List<ArtRow?>>(stream);
                    if (rows == null) continue;
                    foreach (var row in rows)
                    {
                        if (row == null || row.Source != source) continue;
                        string key = Identity(source, row.Id, row.ExternalId);
                        if (key.Length == 0 || !needed.Contains(key)) continue;
                        var url = PublicCover(source, row.CoverUrl);
                        if (url.Length == 0 && source == MusicSource.QQ) url = QqAlbum(row.ExternalAlbumId);
                        if (url.Length == 0) continue;
                        bool filled = false;
                        foreach (var track in needed[key])
                        {
                            if (!string.IsNullOrEmpty(track.CoverUrl)) continue;
                            track.CoverUrl = url;
                            filled = true;
                        }
                        if (filled && --left == 0) return;
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

public partial class NeteaseApiClient
{
    internal async Task<string> GetOfflineArtworkAsync(long id, CancellationToken ct)
    {
        if (id <= 0) return "";
        using var doc = await PostWeApiAsync("/weapi/v3/song/detail",
            new { c = JsonSerializer.Serialize(new[] { new { id } }) }, ct).ConfigureAwait(false);
        if (doc.RootElement.TryGetProperty("songs", out var songs) && songs.ValueKind == JsonValueKind.Array)
            foreach (var item in songs.EnumerateArray())
                if (ReadLong(item, "id") == id)
                    return OfflineArtwork.ForTrack(ParseTrack(item, 0));
        return "";
    }
}

public sealed partial class QQMusicApiClient
{
    internal async Task<string> GetOfflineArtworkAsync(string mid, CancellationToken ct)
    {
        if (mid is not { Length: > 0 and <= 64 } || !mid.All(char.IsAsciiLetterOrDigit)) return "";
        using var doc = await PostPublicAsync("music.pf_song_detail_svr", "get_song_detail_yqq",
            new Dictionary<string, object?> { ["song_mid"] = mid, ["song_id"] = 0 }, ct).ConfigureAwait(false);
        return TryPath(doc.RootElement, out var info, "req_1", "data", "track_info") &&
               GetString(info, "mid") == mid && info.TryGetProperty("album", out var album) &&
               album.ValueKind == JsonValueKind.Object ? OfflineArtwork.QqAlbum(GetString(album, "mid")) : "";
    }
}
