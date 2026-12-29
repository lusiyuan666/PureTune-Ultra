using System.IO;
using System.Text.Json.Nodes;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Bridge;

public sealed partial class PureTuneBridge
{
    private readonly DevicePlaylistStore _deviceLists = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CloudLitePlayer", "playlists-local"));
    private bool _playlistEditing;
    private sealed record EditTarget(PlaylistItem Item, string? Owner, string? LocalKey);
    private sealed record EditSelection(string Token, TrackItem? Track, List<EditTarget> Targets, string? Qq, string? Netease);
    private EditSelection? _selection;

    private string? PlaylistOwner(MusicSource source) => source switch
    {
        MusicSource.QQ when _qq.HasCookie && _qq.AccountCacheKey != "anon" => _qq.AccountCacheKey,
        MusicSource.Netease when _netease.CurrentUser.IsLoggedIn => _netease.CurrentUser.UserId.ToString(),
        _ => null
    };

    private Task<List<PlaylistItem>> OwnedAsync(MusicSource source) => source == MusicSource.QQ
        ? _qq.GetUserPlaylistsAsync() : _netease.GetUserPlaylistsAsync(_netease.CurrentUser.UserId);

    private static PlaylistItem DeviceList(DevicePlaylistStore.Entry e) => new()
    {
        Source = MusicSource.Local, ExternalId = e.Key, Name = e.Name, TrackCount = e.Tracks.Count,
        IsMine = true, CreatorName = "本机混合歌单", CoverUrl = e.Tracks.FirstOrDefault()?.CoverUrl ?? ""
    };

    private object LoadDeviceList(string key)
    {
        if (!key.StartsWith("device_", StringComparison.Ordinal)) throw new InvalidOperationException();
        var item = _deviceLists.Read(key);
        IndexTracks(item.Tracks);
        return new { source = "Local", name = item.Name, isMine = true, creatorName = "本机混合歌单",
            tracks = item.Tracks.Select(SerializeTrack).ToList(), coverUrl = item.Tracks.FirstOrDefault()?.CoverUrl };
    }

    private object PlaylistTargets(JsonObject p)
    {
        var track = DeserializeTrack(p["track"]?.AsObject());
        var targets = _deviceLists.Lists().Select(e => new EditTarget(DeviceList(e), null, e.Key)).ToList();
        if (track != null && track.Source != MusicSource.Local)
        {
            foreach (var list in _neteasePlaylists.Concat(_qqPlaylists).Where(PlaylistSongEditor.CanEdit))
            {
                if (PlaylistOwner(list.Source) is not { } account) continue;
                bool native = list.Source == track.Source;
                if (native && !PlaylistSongEditor.CanWrite(track)) continue;
                targets.Add(new(list, account, native ? null : DevicePlaylistStore.Overlay(list, account)));
            }
        }
        _selection = new(Guid.NewGuid().ToString("N"), track, targets,
            PlaylistOwner(MusicSource.QQ), PlaylistOwner(MusicSource.Netease));
        return new { token = _selection.Token, targets = targets.Select(t => new
        {
            playlist = SerializePlaylist(t.Item),
            kind = t.Item.Source == MusicSource.Local ? "本机歌单" : t.LocalKey == null ? "写入平台" : "仅本机附加"
        }).ToList() };
    }

    private void RefreshEditedPlaylist(PlaylistItem list, List<TrackItem> tracks)
    {
        var cache = MakePlaylistCacheKey(list.Source, list.Id, list.ExternalId, list.ExternalKind);
        _playlistTrackCache[cache] = (tracks, DateTime.UtcNow);
        list.TrackCount = tracks.Count;
        _ = Task.Run(() => LocalCacheService.SavePlaylistTracks(cache, tracks));
        PostEvent("playlist.refreshed", BuildPlaylistPayload(list.Source, list.Id, list.ExternalId,
            list.ExternalKind, list.Name, list.CreatorName, tracks));
    }

    private async Task<object> EditPlaylistAsync(JsonObject p)
    {
        if (_playlistEditing || _selection is not { } selection || selection.Token != GetStr(p, "token"))
            throw new InvalidOperationException("操作已过期，请重新选择歌单");
        _playlistEditing = true;
        _selection = null;
        try
        {
            var targets = selection.Targets;
            int fromIndex = GetInt(p, "from", -1), toIndex = GetInt(p, "to", -1);
            EditTarget? Get(int index) => index == -1 ? null : targets[index];
            var from = Get(fromIndex);
            var to = Get(toIndex);
            string action = GetStr(p, "action");
            if (action == "create")
            {
                string name = GetStr(p, "name").Trim();
                if (name.Length is 0 or > 64) throw new InvalidOperationException("请输入 1 到 64 字的歌单名称");
                if (GetStr(p, "source") == "Local")
                {
                    _deviceLists.Create(name);
                    return "已创建本机歌单";
                }
                var source = _activeSource;
                var owner = source == MusicSource.QQ ? selection.Qq : selection.Netease;
                if (owner == null || owner != PlaylistOwner(source) || source.ToString() != GetStr(p, "source"))
                    throw new InvalidOperationException("请先登录并核对目标平台");
                long id = source == MusicSource.QQ ? await _qq.CreatePlaylistAsync(name) : await _netease.CreatePlaylistAsync(name);
                if (id <= 0 || owner != PlaylistOwner(source)) return "未能确认创建结果，请刷新后查看";
                var lists = await OwnedAsync(source);
                if (owner != PlaylistOwner(source)) return "账号已变更，请重新加载";
                if (source == MusicSource.QQ) _qqPlaylists = lists;
                else _neteasePlaylists = lists;
                PushLibraryUpdated();
                return "平台已收到新建请求，请核对歌单列表";
            }
            if (action == "delete" && from?.Item.Source == MusicSource.Local)
            {
                _deviceLists.Delete(from.LocalKey!);
                return "已删除本机歌单，音频文件不受影响";
            }
            if (action != "edit" || fromIndex == toIndex || selection.Track is not { } song)
                throw new InvalidOperationException("无效的歌曲操作");
            var involved = new[] { from, to }.OfType<EditTarget>().ToList();
            bool SameAccount() => !_disposed && involved.All(t => t.Owner == PlaylistOwner(t.Item.Source));
            if (!SameAccount()) return "账号已变化，请重新选择歌单";
            if (involved.All(t => t.LocalKey == null))
            {
                var editor = new PlaylistSongEditor(SameAccount, () => OwnedAsync(song.Source),
                    list => list.Source == MusicSource.QQ
                        ? _qq.GetPlaylistSongsAsync(list.ExternalId, list.ExternalKind, requireComplete: true)
                        : _netease.GetPlaylistTracksAsync(list.Id, requireComplete: true),
                    async (list, t, add) => list.Source == MusicSource.QQ
                        ? await _qq.ChangePlaylistSongAsync(list, t, add)
                        : (await _netease.ChangePlaylistSongAsync(list.Id, t.Id, add)).Ok,
                    RefreshEditedPlaylist);
                return await editor.EditAsync(song, from?.Item, to?.Item);
            }
            if (involved.Any(t => t.LocalKey == null)) return "跨存储位置请使用复制，原歌单已保留";
            foreach (var target in involved.Where(t => t.Owner != null))
            {
                var list = target.Item;
                var current = await OwnedAsync(list.Source);
                if (!SameAccount() || !current.Any(x => PlaylistSongEditor.CanEdit(x) && x.Id == list.Id &&
                    x.ExternalId == list.ExternalId && x.ExternalKind == list.ExternalKind))
                    return "歌单归属发生变化，已停止操作";
            }
            bool Contains(EditTarget t) => _deviceLists.Read(t.LocalKey!).Tracks.Any(x => SameTrack(x, song));
            if (from != null && !Contains(from)) return "原歌单已变更";
            if (to != null && (!_deviceLists.Change(to.LocalKey!, song, true) || !Contains(to)))
                return "目标已有这首歌或未能确认保存，原歌单已保留";
            if (from != null && !_deviceLists.Change(from.LocalKey!, song, false))
                return "请重新打开歌单核对结果";
            return "已更新本机歌单内容";
        }
        finally { _playlistEditing = false; }
    }
}
