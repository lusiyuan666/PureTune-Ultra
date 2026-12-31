using System.IO;
using System.Net;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public partial class NeteaseApiClient
{
    // Skip an isolated malformed detail without dropping the verified membership.
    private static TrackItem? OptionalPlaylistTrack(JsonElement element)
    {
        try
        {
            var item = ParseTrack(element, 0);
            return item.Id > 0 && !string.IsNullOrWhiteSpace(item.Name) ? item : null;
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or JsonException or OverflowException or KeyNotFoundException)
        {
            return null;
        }
    }

    // Membership is authoritative for add/remove. Reordering still uses ReadOwnedOrderAsync
    // and must never replace the server order using incomplete song details.
    internal PlaylistSongEditor CreatePlaylistEditor(Func<PlaylistItem, bool> stillOwned,
        Action<PlaylistItem, List<TrackItem>> refresh, Action<PlaylistItem, long[]> incomplete)
    {
        long owner, generation;
        lock (_sessionLock) (owner, generation) = (CurrentUser.UserId, _identityGeneration);
        CookieContainer Guard(PlaylistItem list)
        {
            if (!stillOwned(list)) throw new PlaylistSongEditor.SessionChanged();
            lock (_sessionLock)
            {
                if (owner <= 0 || owner != CurrentUser.UserId || generation != _identityGeneration)
                    throw new PlaylistSongEditor.SessionChanged();
                return _cookies;
            }
        }

        async Task<PlaylistSongEditor.Snapshot> Read(PlaylistItem list)
        {
            using var doc = await PostWeApiWithCookiesAsync("/weapi/v6/playlist/detail",
                new { id = list.Id, n = 1000, s = 8 }, Guard(list), default);
            Guard(list);
            if (!doc.RootElement.TryGetProperty("playlist", out var p) || p.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("未取得歌单信息");
            static long Required(JsonElement obj, string key)
            {
                if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) &&
                    (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ||
                     value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out n)))
                    return n;
                throw new InvalidDataException("歌单信息不完整");
            }
            if (Required(p, "id") != list.Id || Required(p, "userId") != owner || Required(p, "specialType") != 0)
                throw new InvalidDataException("歌单归属或类型已变更");
            var count = Required(p, "trackCount");
            if (!p.TryGetProperty("trackIds", out var entries) || entries.ValueKind != JsonValueKind.Array ||
                entries.GetArrayLength() != count)
                throw new InvalidDataException("曲目编号不完整，未能核对全部歌曲");
            var ids = entries.EnumerateArray().Select(t => Required(t, "id")).ToArray();
            if (ids.Any(id => id <= 0) || ids.Distinct().Count() != count)
                throw new InvalidDataException("曲目编号无效或重复");

            // The inline tracks may be capped or omit unavailable songs. Never publish a
            // partial list as a complete cache, or make an unrelated missing song block an edit.
            if (p.TryGetProperty("tracks", out var tracks) && tracks.ValueKind == JsonValueKind.Array)
            {
                if (tracks.GetArrayLength() > count) throw new InvalidDataException("曲目数量不一致");
                if (tracks.GetArrayLength() == count)
                {
                    var map = new Dictionary<long, TrackItem>();
                    foreach (var t in tracks.EnumerateArray())
                        if (OptionalPlaylistTrack(t) is { } item) map.TryAdd(item.Id, item);
                    if (map.Count == count && ids.All(map.ContainsKey))
                        return new(ids.Select((id, index) =>
                        {
                            var item = map[id];
                            item.Index = index + 1;
                            return item;
                        }).ToList());
                }
            }
            return new([], ids);
        }

        async Task<bool> Write(PlaylistItem list, TrackItem song, bool add)
        {
            if (song.Id <= 0) throw new InvalidDataException("无法同步此曲目");
            // Capture the checked account's cookie container under the lock, not after an await.
            try
            {
                using var doc = await PostWeApiWithCookiesAsync("/weapi/playlist/manipulate/tracks", new
                {
                    op = add ? "add" : "del", pid = list.Id, trackIds = $"[{song.Id}]", imme = "true"
                }, Guard(list), default);
                return ReadInt(doc.RootElement, "code") == 200;
            }
            catch (ServiceException ex) when (ex.Code == 502 && add) { return false; } // verify duplicate by ID
            catch (ServiceException ex) when (!LoginFailure(ex))
            {
                throw new PlaylistSongEditor.Rejected(ex.Code);
            }
        }

        return new PlaylistSongEditor(Read, Write, refresh, incomplete);
    }
}
