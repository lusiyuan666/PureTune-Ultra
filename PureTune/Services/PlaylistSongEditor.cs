using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// Only native edits reach this class. Re-resolve the directory before each
// edit, as QQ dirId alone can be reused after a playlist is deleted.
internal sealed class PlaylistSongEditor(
    Func<bool> sameAccount,
    Func<Task<List<PlaylistItem>>> library,
    Func<PlaylistItem, Task<List<TrackItem>>> read,
    Func<PlaylistItem, TrackItem, bool, Task<bool>> write,
    Action<PlaylistItem, List<TrackItem>> refresh)
{
    internal static bool CanEdit(PlaylistItem p) => p.IsMine && p.IsLikedPlaylist != true && p.Source switch
    {
        MusicSource.Netease => p.Id > 0 && p.ExternalKind == 0 && p.IsLikedPlaylist == false,
        MusicSource.QQ => p.ExternalKind is > 0 and not 201 &&
            long.TryParse(p.ExternalId, out long tid) && tid > 0 && p.Id == -tid,
        _ => false
    };

    internal static bool CanWrite(TrackItem t) => t.Source switch
    {
        MusicSource.QQ => t.Id is < 0 and > long.MinValue && !t.IsSyntheticQqId,
        MusicSource.Netease => t.Id > 0 && (t.CloudSongId == 0 || t.HasCloudCatalogMatch),
        _ => false
    };

    internal async Task<string> EditAsync(TrackItem song, PlaylistItem? from, PlaylistItem? to)
    {
        bool Valid(PlaylistItem? p) => p == null || (p.Source == song.Source && CanEdit(p));
        if (!CanWrite(song) || !Valid(from) || !Valid(to) || from?.Id == to?.Id)
            return "仅支持同平台的不同自建歌单";

        bool Matches(TrackItem t) => t.Source == song.Source && t.Id == song.Id && CanWrite(t);
        void CheckAccount()
        {
            if (!sameAccount()) throw new InvalidOperationException();
        }

        async Task<List<TrackItem>> Read(PlaylistItem p)
        {
            CheckAccount();
            var songs = await read(p);
            CheckAccount();
            return songs;
        }

        async Task<bool> Change(PlaylistItem list, TrackItem item, bool add)
        {
            CheckAccount();
            // A timeout can follow a successful write. Never replay a write
            // or issue a compensating deletion. Only retry the verification.
            bool accepted = await write(list, item, add);
            for (int i = 0; i < 3; i++)
            {
                if (i > 0) await Task.Delay(250 * i);
                var songs = await Read(list);
                if (songs.Any(Matches) != add) continue;
                refresh(list, songs);
                return accepted;
            }
            return false;
        }

        bool copied = false;
        try
        {
            CheckAccount();
            var lists = await library();
            CheckAccount();
            bool Owns(PlaylistItem? p) => p == null || lists.Any(x => CanEdit(x) && x.Source == p.Source &&
                x.Id == p.Id && x.ExternalKind == p.ExternalKind && x.ExternalId == p.ExternalId);
            if (!Owns(from) || !Owns(to)) return "歌单归属已变化，请刷新后再试";

            if (from != null && !(await Read(from)).Any(Matches)) return "原歌单中未找到这首歌";
            if (to != null)
            {
                if ((await Read(to)).Any(Matches)) return "目标歌单已包含这首歌，保留原歌单";
                if (!await Change(to, song, true)) return "无法确认添加结果，请刷新查看，未移除原曲";
                if (from == null) return $"已添加到「{to.Name}」";
                copied = true;
                if (!(await Read(from)).Any(Matches) || !(await Read(to)).Any(Matches))
                    return "歌单已变化，已停止移动，请刷新查看";
            }
            if (!await Change(from!, song, false)) return "无法确认移除结果，请刷新查看";
            return copied ? $"已移动到「{to!.Name}」" : $"已从「{from!.Name}」移除";
        }
        catch
        {
            return copied ? "已添加到目标歌单，原歌单状态请刷新确认" : "无法核对歌单或账号，请刷新后再试";
        }
    }
}
