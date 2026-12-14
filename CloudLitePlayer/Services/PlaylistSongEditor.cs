using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// Moving is a verified copy followed by a separate removal. Never issue a
// compensating delete on a timeout: the user may already have edited the list.
internal sealed class PlaylistSongEditor(
    Func<PlaylistItem, Task<List<TrackItem>>> read,
    Func<PlaylistItem, TrackItem, bool, Task<bool>> write,
    Action<PlaylistItem, List<TrackItem>> refresh)
{
    internal static bool CanEdit(PlaylistItem list) => list.IsMine && (list.Source == MusicSource.QQ
        ? list.ExternalKind is > 0 and not 201 && long.TryParse(list.ExternalId, out long tid) && tid > 0
        : list.Id > 0 && list.ExternalKind == 0);

    internal static List<PlaylistItem> Destinations(IEnumerable<PlaylistItem> playlists, TrackItem song,
        PlaylistItem? from) => playlists.Where(p => p.Source == song.Source && CanEdit(p) && p.Id != from?.Id).ToList();

    internal bool Confirmed { get; private set; }
    internal bool Skipped { get; private set; }

    internal async Task<string> EditAsync(TrackItem song, PlaylistItem? from, PlaylistItem? to)
    {
        Confirmed = Skipped = false;
        bool Valid(PlaylistItem p) => p.Source == song.Source && CanEdit(p);
        if (song.IsLocal || song.Id == 0 || (from == null && to == null) || (from != null && !Valid(from)) || (to != null && !Valid(to)) ||
            from != null && to != null && from.Id == to.Id)
            return "请选择同一音源下不同的自建歌单";

        bool Matches(TrackItem t) => t.Source == song.Source &&
            (t.Id == song.Id || !string.IsNullOrEmpty(song.ExternalId) && t.ExternalId == song.ExternalId);

        async Task<bool> Change(PlaylistItem list, TrackItem item, bool add)
        {
            // Some QQ responses omit retCode. Read the server state even when
            // the response was incomplete. Retry reads only, never writes.
            await write(list, item, add);
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (attempt > 0) await Task.Delay(250 * attempt);
                var tracks = await read(list);
                if (tracks.Any(Matches) == add)
                {
                    refresh(list, tracks);
                    return true;
                }
            }
            return false;
        }

        bool copied = false;
        try
        {
            TrackItem? original = null;
            if (from != null)
            {
                var source = await read(from);
                original = source.FirstOrDefault(Matches);
                if (original == null)
                {
                    refresh(from, source);
                    Skipped = true;
                    return "歌曲已不在原歌单中";
                }
            }
            if (to != null)
            {
                var destination = await read(to);
                if (destination.Any(Matches))
                {
                    refresh(to, destination);
                    Skipped = true;
                    return from == null ? $"歌曲已在「{to.Name}」中" : "目标歌单已有这首歌，原歌单未作改动";
                }
                if (!await Change(to, original ?? song, true))
                    return "未确认添加成功，请刷新歌单核对";
                if (from == null) { Confirmed = true; return $"已添加到「{to.Name}」"; }
                copied = true;
            }
            if (!await Change(from!, original!, false))
                return copied ? "已加入目标歌单，原歌单移除未确认" : "未确认移除成功，请刷新歌单核对";
            Confirmed = true;
            return copied ? $"已移动到「{to!.Name}」" : $"已从「{from!.Name}」移除";
        }
        catch (Exception)
        {
            return copied ? "已加入目标歌单，原歌单移除未确认" : "未能核对歌单，请检查登录状态并刷新";
        }
    }
}
