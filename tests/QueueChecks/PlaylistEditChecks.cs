using System.Net;
using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class PlaylistEditChecks
{
    // Real client and editor, with the network replaced at HttpMessageHandler.
    internal sealed class Response : HttpMessageHandler
    {
        internal int Writes, Reads, Details;
        internal int Owner = 45, Kind, Count = 373, StaleReads, WriteCode = 200;
        internal bool Missing, Duplicate, Already, OmitIds, Strings, FailReadBack;
        internal Action? DuringRead;
        internal bool Full, LostAck, Remove, Malformed;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            object result;
            if (path == "/weapi/user/playlist")
                result = new { code = 200, more = false, playlist = new[] { new { id = 17, name = "Mock", creator = new { userId = Owner } } } };
            else if (path == "/weapi/playlist/manipulate/tracks")
            {
                Writes++;
                if (LostAck) throw new HttpRequestException("lost ack");
                result = new { code = WriteCode };
            }
            else
            {
                bool acknowledged = Writes > 0 && WriteCode == 200 && StaleReads-- <= 0;
                bool added = Remove ? !acknowledged : Already || acknowledged;
                int[] ids = Enumerable.Range(1, 373).ToArray();
                if (added) ids = [888, ..ids];
                var songs = ids.Where(id => Full || Malformed || id != 88).Reverse()
                    .Select(id => new { id, name = Malformed && id == 88 ? (object)42 : "Track " + id }).ToArray();
                if (path == "/weapi/v3/song/detail")
                {
                    Details++;
                    result = new { code = 200, songs };
                }
                else if (path == "/weapi/v6/playlist/detail")
                {
                    Reads++;
                    DuringRead?.Invoke();
                    if (Writes > 0 && FailReadBack) throw new HttpRequestException("simulated disconnect");
                    if (Duplicate) ids[3] = ids[0];
                    object Number(int n) => Strings ? n.ToString() : n;
                    result = new { code = 200, playlist = new
                    {
                        id = Number(17), userId = Number(Owner), specialType = Number(Kind),
                        trackCount = Number(Count + (added ? 1 : 0)),
                        trackIds = OmitIds ? null : ids.Skip(Missing ? 1 : 0).Select(id => new { id = Number(id) }),
                        tracks = songs
                    }};
                }
                else throw new InvalidOperationException("unexpected request");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(JsonSerializer.Serialize(result)) });
        }
    }

    internal static async Task Run()
    {
        var song = new TrackItem { Id = 888, Name = "Search result" };
        var target = new PlaylistItem { Id = 17, IsMine = true, TrackCount = 373, Name = "Mock" };
        static void Check(bool ok, string description)
        {
            if (!ok) throw new InvalidOperationException(description);
        }
        async Task Test(Response handler, int writes, bool success = false, bool switched = false, string hint = "")
        {
            using var api = new NeteaseApiClient(handler);
            api.CurrentUser.UserId = 45;
            if (switched) handler.DuringRead = () => api.CurrentUser.UserId = 46;
            bool payloadOk = false;
            api.RequestPayloadObserver = (path, obj) =>
            {
                if (path.EndsWith("/tracks"))
                    payloadOk = obj.GetProperty("op").GetString() == "add" &&
                        obj.GetProperty("pid").GetInt64() == 17 && obj.GetProperty("trackIds").GetString() == "[888]";
            };
            long[]? ids = null;
            bool complete = false;
            var editor = api.CreatePlaylistEditor(p => p == target,
                (_,rows) => { complete = true; ids = rows.Select(t => t.Id).ToArray(); },
                (_,order) => ids = order);
            var message = await editor.EditAsync(song, null, target);
            Check(handler.Writes == writes && (writes == 0 || payloadOk) && handler.Details == 0, "wrong write or detail read " + message);
            Check(editor.Confirmed == success && message.Contains(hint), "wrong result " + message);
            if (success || handler.Already)
                Check(ids?.Length == 374 && ids[0] == 888 && ids[88] == 88 && complete == handler.Full, "wrong cache/order");
            else Check(ids == null, "published unverified state");
        }
        await Test(new(), 1, true);
        await Test(new() { Full = true, Strings = true }, 1, true);
        await Test(new() { StaleReads = 2 }, 1, true);
        await Test(new() { LostAck = true }, 1, true);
        await Test(new() { Already = true }, 0, hint: "已在");
        await Test(new() { Missing = true }, 0);
        await Test(new() { Duplicate = true }, 0);
        await Test(new() { Count = 372 }, 0);
        await Test(new() { Owner = 44 }, 0);
        await Test(new() { Kind = 5 }, 0);
        await Test(new() { OmitIds = true }, 0);
        await Test(new(), 0, switched: true, hint: "账号");
        await Test(new() { WriteCode = 401 }, 1, hint: "账号");
        await Test(new() { WriteCode = 403 }, 1, hint: "403");
        await Test(new() { FailReadBack = true }, 1, hint: "未能确认结果");
        using (var api = new NeteaseApiClient(new Response { Remove = true }))
        {
            api.CurrentUser.UserId = 45;
            int deletes = 0;
            api.RequestPayloadObserver = (path, obj) =>
            {
                if (path.EndsWith("/tracks") && obj.GetProperty("op").GetString() == "del" &&
                    obj.GetProperty("trackIds").GetString() == "[888]") deletes++;
            };
            long[]? after = null;
            var editor = api.CreatePlaylistEditor(p => p == target, (_, _) => throw new Exception("unexpected full refresh"),
                (_, ids) => after = ids);
            await editor.EditAsync(song, target, null);
            Check(editor.Confirmed && deletes == 1 && after?.Length == 373 && !after.Contains(888), "unverified removal");
        }
        var swapped = new Response();
        using (var api = new NeteaseApiClient(swapped))
        {
            api.CurrentUser.UserId = 45;
            swapped.DuringRead = () => { if (swapped.Writes == 1) api.CurrentUser.UserId = 46; };
            bool published = false;
            var editor = api.CreatePlaylistEditor(p => p == target, (_, _) => published = true, (_, _) => published = true);
            var reason = await editor.EditAsync(song, null, target);
            Check(swapped.Writes == 1 && !published && !editor.Confirmed && reason.Contains("账号"), "late account switch");
        }
        var original = new PlaylistItem { Id = 18, IsMine = true };
        foreach (bool confirm in new[] { false, true })
        {
            var writes = new List<(long List, bool Add)>();
            bool onSource = true, onTarget = false;
            var editor = new PlaylistSongEditor(
                p => Task.FromResult(new PlaylistSongEditor.Snapshot([], (p == original ? onSource : onTarget) ? [888] : [])),
                (p, t, add) =>
                {
                    writes.Add((p.Id, add));
                    if (p == target && add) onTarget = confirm;
                    if (p == original && !add) onSource = false;
                    return Task.FromResult(true);
                }, (_, _) => { }, (_, _) => { });
            await editor.EditAsync(song, original, target);
            Check(editor.Confirmed == confirm && onSource != confirm && writes.Count == (confirm ? 2 : 1) &&
                writes[0] == (17L, true) && (!confirm || writes[1] == (18L, false)), "move removed original before verification");
        }
        await Test(new() { Malformed = true }, 1, true);
        using (var api = new NeteaseApiClient(new Response { Malformed = true, Already = true }))
        {
            var display = await api.ReadPlaylistForDisplayAsync(17);
            Check(display.Total == 374 && display.Tracks.Count == 373 && display.Tracks[0].Id == 888,
                "malformed detail poisoned the entire displayed list");
        }
        Console.WriteLine("QA NetEase membership: 21 scenarios passed");
    }
}
