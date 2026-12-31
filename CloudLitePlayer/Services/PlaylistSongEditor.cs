using System.IO;
using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// Moving is a verified copy followed by a separate removal. Never issue a
// compensating delete on a timeout: the user may already have edited the list.
internal sealed class PlaylistSongEditor(
    Func<PlaylistItem, Task<PlaylistSongEditor.Snapshot>> read,
    Func<PlaylistItem, TrackItem, bool, Task<bool>> write,
    Action<PlaylistItem, List<TrackItem>> refresh,
    Action<PlaylistItem, long[]> incomplete)
{
    internal sealed record Snapshot(List<TrackItem> Rows, long[]? Ids = null);
    internal sealed class SessionChanged : Exception;
    internal sealed class Rejected(int code) : Exception { internal int Code => code; }

    internal PlaylistSongEditor(Func<PlaylistItem, Task<List<TrackItem>>> readRows,
        Func<PlaylistItem, TrackItem, bool, Task<bool>> change, Action<PlaylistItem, List<TrackItem>> publish)
        : this(async p => new Snapshot(await readRows(p)), change, publish, (_, _) => { }) { }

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
        if (song.CloudSongId > 0) return "请从平台曲库选择歌曲，暂不支持同步云盘文件";
        if (song.IsLocal || song.Id == 0 || (from == null && to == null) || (from != null && !Valid(from)) || (to != null && !Valid(to)) ||
            from != null && to != null && from.Id == to.Id)
            return "请选择同一音源下不同的自建歌单";

        bool Matches(TrackItem t) => t.Source == song.Source &&
            (t.Id == song.Id || !string.IsNullOrEmpty(song.ExternalId) && t.ExternalId == song.ExternalId);

        TrackItem? Find(Snapshot state) => state.Ids == null ? state.Rows.FirstOrDefault(Matches)
            : state.Ids.Contains(song.Id) ? song : null;
        void Publish(PlaylistItem list, Snapshot state)
        {
            if (state.Ids != null) incomplete(list, state.Ids);
            else refresh(list, state.Rows);
        }

        static bool Transient(Exception e) => e is TaskCanceledException or JsonException or
            HttpRequestException { StatusCode: null or System.Net.HttpStatusCode.RequestTimeout or
                System.Net.HttpStatusCode.BadGateway or System.Net.HttpStatusCode.ServiceUnavailable or
                System.Net.HttpStatusCode.GatewayTimeout } && !NeteaseApiClient.LoginFailure(e);

        bool writing = false;
        async Task<bool> Change(PlaylistItem list, TrackItem item, bool add)
        {
            // Some QQ responses omit retCode. Read the server state even when
            // the response was incomplete. Retry reads only, never writes.
            writing = true;
            try { await write(list, item, add); }
            catch (Exception e) when (Transient(e)) { /* Lost acknowledgement. Verify before reporting. */ }
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (attempt > 0) await Task.Delay(250 * attempt);
                Snapshot tracks;
                try { tracks = await read(list); }
                catch (Exception e) when (Transient(e) && attempt < 3) { continue; }
                if ((Find(tracks) != null) == add)
                {
                    Publish(list, tracks);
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
                original = Find(source);
                if (original == null)
                {
                    Publish(from, source);
                    Skipped = true;
                    return "歌曲已不在原歌单中";
                }
            }
            if (to != null)
            {
                var destination = await read(to);
                if (Find(destination) != null)
                {
                    Publish(to, destination);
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
        catch (Exception error)
        {
            if (copied) return "已加入目标歌单，原歌单移除未确认";
            if (error is Rejected denied) return $"平台拒绝了本次修改（代码 {denied.Code}），请刷新歌单核对";
            if (error is SessionChanged or HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized } ||
                NeteaseApiClient.LoginFailure(error))
                return writing ? "账号状态已变化，修改结果未确认，请切回原账号核对" : "账号状态已变化，请重新登录或选择歌单";
            if (writing) return "修改请求已发起，未能确认结果，请先刷新歌单核对";
            if (error is InvalidDataException) return "歌单归属或曲目清单不完整，未修改，请刷新后重试";
            return "读取歌单失败，未修改，请检查网络并刷新";
        }
    }
}
