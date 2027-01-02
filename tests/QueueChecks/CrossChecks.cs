using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class CrossChecks
{
    private static void Must(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
    }

    private static TrackItem Track(long id, string title = "测试曲目", string artist = "测试歌手", long duration = 210000) =>
        new() { Id = id, Source = id < 0 ? MusicSource.QQ : MusicSource.Netease,
            ExternalId = id < 0 ? $"mid{-id}" : "", Name = title, Artists = artist, PrimaryArtistName = artist,
            Album = "Example", DurationMs = duration };

    private sealed class AuthReply(int status) : HttpMessageHandler
    {
        public int LoginChecks;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            bool login = body.Contains("GetLoginUserInfo");
            if (login) LoginChecks++;
            string json = login ? "{\"code\":0,\"req_1\":{\"code\":" + status + "}}" :
                """{"code":0,"req_1":{"code":0,"data":{"midurlinfo":[{"result":104003,"purl":""}]}}}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class PlaylistReply(int kind = 0, bool retainOld = false, bool missingDetail = false) : HttpMessageHandler
    {
        public int Writes;
        public Action? Read;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/manipulate/tracks")) Writes++;
            else Read?.Invoke();
            var ids = Writes == 0 || retainOld ? new[] { 1, 2, 3 } : [2, 3, 1];
            if (request.RequestUri.AbsolutePath.EndsWith("/song/detail"))
            {
                var detail = JsonSerializer.Serialize(new { code = 200,
                    songs = ids.Reverse().Skip(missingDetail ? 1 : 0).Select(id => new { id, name = $"Song{id}" }) });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(detail) });
            }
            var body = JsonSerializer.Serialize(new { code = 200, playlist = new
            {
                id = 17, userId = 45, specialType = kind, trackCount = ids.Length,
                trackIds = ids.Select(id => new { id })
            }});
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private static async Task CheckSync()
    {
        {
            var replies = new PlaylistReply();
            using var client = new NeteaseApiClient(replies);
            client.CurrentUser.UserId = 45;
            string? body = null;
            client.RequestPayloadObserver = (path, value) =>
            {
                if (path.EndsWith("/manipulate/tracks")) body = value.GetProperty("trackIds").GetString();
            };
            Must(!await client.ReorderPlaylistAsync(17, [1,-2,3],[-2,3,1]), "foreign id blocked");
            Must(!await client.ReorderPlaylistAsync(17, [2,1,3],[2,3,1]), "stale view blocked");
            Must(!await client.ReorderPlaylistAsync(17, [1,2],[2,1]), "partial list blocked");
            Must(replies.Writes == 0, "no stale or mixed requests");
            Must(await client.ReorderPlaylistAsync(17, [1,2,3],[2,3,1]), "server order verified");
            Must(replies.Writes == 1 && body == "[2,3,1]", "only native ids sent");
        }
        using var special = new NeteaseApiClient(new PlaylistReply(5));
        special.CurrentUser.UserId = 45;
        Must(!await special.ReorderPlaylistAsync(17, [1,2,3],[2,3,1]),"special playlist blocked");
        var old = new PlaylistReply(retainOld:true);
        using var blocked = new NeteaseApiClient(old);
        blocked.CurrentUser.UserId = 45;
        Must(!await blocked.ReorderPlaylistAsync(17,[1,2,3],[2,3,1]), "reject unconfirmed order");
        Must(old.Writes == 1,"no second write on readback mismatch");
        var sorted = await blocked.ReadOwnedOrderAsync(17, false, default);
        Must(sorted.Select(x => x.Id).SequenceEqual(new long[] {1,2,3}) &&
            sorted.Select(x => x.Index).SequenceEqual(new[] {1,2,3}), "use playlist order for shuffled song details");
        using var partial = new NeteaseApiClient(new PlaylistReply(missingDetail:true));
        partial.CurrentUser.UserId = 45;
        try { await partial.ReadOwnedOrderAsync(17, false, default); throw new Exception("missing detail accepted"); }
        catch (InvalidDataException) { }

        var stale = new PlaylistReply();
        using var switched = new NeteaseApiClient(stale);
        switched.CurrentUser.UserId = 45;
        stale.Read = () => switched.CurrentUser.UserId = 46;
        Must(!await switched.ReorderPlaylistAsync(17,[1,2,3],[2,3,1]) && stale.Writes == 0, "session switched");
    }

    private static async Task CheckRestore(string root)
    {
        var qq = new PlaylistOwner(MusicSource.QQ, "owner-qq", -17);
        var ne = new PlaylistOwner(MusicSource.Netease, "owner-ne", 17);
        var other = qq with { User = "other" };
        var accounts = new Dictionary<MusicSource, string> { [qq.Platform] = qq.User, [ne.Platform] = ne.User };
        var owners = new Dictionary<PlaylistOwner, string> { [qq] = "同名", [ne] = "同名", [other] = "同名" };
        var scope = new PlaylistBackupScope(accounts, owners);
        string origin = Path.Combine(root, "original"), target = Path.Combine(root, "target");
        var backup = Path.Combine(root, "backup.json");
        var source = new CrossPlaylistStore(origin);
        var dest = new CrossPlaylistStore(target);
        string Original(PlaylistOwner owner) => Path.Combine(origin, owner.Filename);
        string Saved(PlaylistOwner owner) => Path.Combine(target, owner.Filename);
        static bool Active() => true;
        static Task<bool> Yes(CrossPlaylistStore.ImportPreview _) => Task.FromResult(true);
        static Task<bool> Never(CrossPlaylistStore.ImportPreview _) => throw new Exception("unexpected confirmation");
        static async Task Reject<T>(Func<Task> call) where T : Exception
        {
            try { await call(); }
            catch (T) { return; }
            throw new Exception($"expected {typeof(T).Name}");
        }

        // An actual 1.2.15 order-only snapshot has neither Platform nor any foreign rows.
        Directory.CreateDirectory(origin);
        await File.WriteAllTextAsync(Original(qq),
            """{"Rows":[],"NativeOrder":[-9,-7,-8],"PlaylistId":-17,"Name":"旧排序"}""");
        await source.ChangeAsync(other, [Track(10, "private-other")], false);
        await source.OrderAsync(ne, [], []);
        var report = await source.ExportAsync(backup, scope, Active);
        var only = await File.ReadAllTextAsync(backup);
        Must(report is { Lists: 1, Songs: 0, Ordered: 1 } && !only.Contains("private-other") &&
            !only.Contains(qq.User) && !only.Contains(ne.User), "order-only, skip empty and foreign account");
        await Reject<IOException>(() => source.ExportAsync(backup, scope, Active));
        Must(File.ReadAllText(backup) == only, "unconfirmed export overwrite");
        await source.ExportAsync(backup, scope, Active, overwriteConfirmed: true);
        var rejected = await dest.ImportAsync(backup, scope, Active, review =>
        {
            Must(review is { Changes: 1, Orders: 1, Songs: 0 }, "preview order only");
            return Task.FromResult(false);
        });
        Must(!rejected.Applied && !Directory.Exists(target), "cancel made no directory");
        var wrongScope = new PlaylistBackupScope(new Dictionary<MusicSource, string> { [qq.Platform] = other.User }, owners);
        var miss = await dest.ImportAsync(backup, wrongScope, Active, Never);
        Must(miss.Preview.Unmatched == 1 && !Directory.Exists(target), "same playlist ID wrong account");
        var unknown = new PlaylistBackupScope(accounts, new Dictionary<PlaylistOwner, string>());
        Must((await dest.ImportAsync(backup, unknown, Active, Never)).Preview.Unmatched == 1 &&
            !Directory.Exists(target), "not owned or not yet loaded");
        Must((await dest.ImportAsync(backup, scope, Active, Yes)).Applied, "restore order only");
        Must((await new CrossPlaylistStore(target).LoadSnapshotAsync(qq)).NativeOrder.SequenceEqual(new long[] {-9,-7,-8}),
            "order-only restart");
        var bytes = await File.ReadAllBytesAsync(Saved(qq));
        Must(!(await dest.ImportAsync(backup, scope, Active, Never)).Applied &&
            bytes.SequenceEqual(File.ReadAllBytes(Saved(qq))), "same backup no writes");
        Must(!File.Exists(Saved(ne)) && !File.Exists(Saved(other)), "no invented lists");
        Console.WriteLine("PASS order-only export and restore, restart, cancel, empty and other account isolation");

        var song = Track(-22);
        song.CoverUrl = "https://example.invalid/a?secret";
        await source.ChangeAsync(ne, [song, Track(-23)], false);
        await source.OrderAsync(ne, ImportedTrack.Capture([Track(1), song, Track(-23), Track(2)], ne.Platform), [2,1]);
        await source.ChangeAsync(qq, [Track(42)], false);
        var mixed = Path.Combine(root, "mixed.json");
        Must(await source.ExportAsync(mixed, scope, Active) is { Lists: 2, Songs: 3, Ordered: 2 }, "both platforms");
        var text = await File.ReadAllTextAsync(mixed);
        Must(!text.Contains("secret") && !text.Contains("private-other"), "no secret in export");
        await dest.ChangeAsync(ne, [Track(-22, "保留标题"), Track(-30)], false);
        await dest.OrderAsync(ne, await dest.LoadAsync(ne), [1,2]);
        var merged = await dest.ImportAsync(mixed, scope, Active, Yes);
        Must(merged.Applied && merged.Preview is { Songs: 2, Conflicts: 1, Duplicates: 1, Orders: 0 },
            "non-destructive preview");
        var after = await dest.LoadSnapshotAsync(ne);
        Must(after.NativeOrder.SequenceEqual(new long[] {1,2}) && after.Rows[0].Song.Name == "保留标题" &&
            after.Rows[0].Previous == null && after.Rows[2] is { Previous: 1, Next: 2 } &&
            after.Rows.Select(r=>r.Song.Id).SequenceEqual(new long[]{-22,-30,-23}), "old state wins, new anchors preserved");
        Must(!(await dest.ImportAsync(mixed, scope, Active, Never)).Applied, "idempotent merge with conflict");
        var v1 = JsonNode.Parse(text)!;
        foreach (var list in v1["Playlists"]!.AsArray()) list!["PlaylistId"] = null;
        await File.WriteAllTextAsync(backup, v1.ToJsonString());
        var legacy = new CrossPlaylistStore(Path.Combine(root,"v1"));
        Must((await legacy.ImportAsync(backup, scope, Active, Yes)).Preview.Songs == 3 &&
            (await legacy.LoadAsync(ne)).Length == 2, "legacy exact key without playlist id");
        var metadata = v1["Playlists"]![0]!["Tracks"]![0]!;
        metadata["Source"] = "Local";
        await File.WriteAllTextAsync(backup, v1.ToJsonString());
        var portable = new CrossPlaylistStore(Path.Combine(root,"portable"));
        var portableResult = await portable.ImportAsync(backup, scope, Active, Yes);
        Must(portableResult.Preview is { SkippedFiles: 1, Songs: 2 } &&
            !(await portable.LoadAsync(ne)).Concat(await portable.LoadAsync(qq)).Any(x=>x.Song.Source==MusicSource.Local),
            "pathless files not reconstructed");
        Console.WriteLine("PASS two-way merge, anchors, conflict preservation, idempotence, legacy key and local path safety");

        var invalidPath = Path.Combine(root,"invalid");
        var invalid = new CrossPlaylistStore(invalidPath);
        async Task RejectJson(string data)
        {
            await File.WriteAllTextAsync(backup,data);
            try { await invalid.ImportAsync(backup, scope, Active, Never); }
            catch(Exception ex) when(ex is JsonException or InvalidDataException) { return; }
            throw new Exception("accepted malformed input");
        }
        await RejectJson("{");
        await RejectJson(text.Insert(text.IndexOf('{') + 1, "\"Version\":1,"));
        foreach (var mutate in new Action<JsonNode,JsonNode,JsonNode>[] {
            (doc,l,t) => doc["Version"] = 99, (doc,l,t) => doc["Format"] = "Other",
            (doc,l,t) => doc["SongCount"] = 0, (doc,l,t) => doc["Playlists"]!.AsArray().Add(l.DeepClone()),
            (doc,l,t) => l["Key"] = "../escape", (doc,l,t) => l["PlaylistId"] = "99",
            (doc,l,t) => l["Platform"] = "QQ", (doc,l,t) => l["LocalOrder"] = new JsonArray("2","2"),
            (doc,l,t) => l["LocalOrder"] = new JsonArray("-2"), (doc,l,t) => t["Previous"] = "0",
            (doc,l,t) => t["Next"] = "-1", (doc,l,t) => t["Id"] = "9223372036854775808",
            (doc,l,t) => t["Source"] = "Netease", (doc,l,t) => t["ExternalId"] = "",
            (doc,l,t) => t["LocalFilePath"] = "untrusted.mp3", (doc,l,t) => t["CoverUrl"] = "https://example.invalid/",
            (doc,l,t) => t["Order"] = 9, (doc,l,t) => t["Id"] = "-23", (doc,l,t) => t["Name"] = null
        })
        {
            var doc = JsonNode.Parse(text)!;
            var list = doc["Playlists"]!.AsArray().Single(l=>l!["Platform"]!.GetValue<string>()=="Netease")!;
            mutate(doc,list,list["Tracks"]![0]!);
            await RejectJson(doc.ToJsonString());
        }
        using (var file = File.Create(backup)) file.SetLength(16 * 1024 * 1024 + 1);
        await Reject<InvalidDataException>(() => invalid.ImportAsync(backup, scope, Active, Never));
        Must(!Directory.Exists(invalidPath), "malformed backup wrote files");
        Console.WriteLine("PASS malformed, oversized, duplicate, native, unsafe and inconsistent JSON rejected before writes");

        // Changes between preview and commit must not be undone or silently merged.
        bool loggedIn = true;
        await Reject<OperationCanceledException>(() => invalid.ImportAsync(mixed, scope, () => loggedIn, preview =>
        {
            loggedIn = false;
            return Task.FromResult(true);
        }));
        await File.WriteAllTextAsync(backup,text);
        await Reject<InvalidOperationException>(() => invalid.ImportAsync(backup, scope, Active, async preview =>
        {
            await File.WriteAllTextAsync(backup,only);
            return true;
        }));
        Must(!Directory.Exists(invalidPath), "stale preview wrote files");
        await Reject<InvalidOperationException>(() => invalid.ImportAsync(mixed, scope, Active, async preview =>
        {
            await invalid.ChangeAsync(qq,[Track(88)],false);
            return true;
        }));
        Must((await invalid.LoadAsync(qq)).Single().Song.Id==88 && !File.Exists(Path.Combine(invalidPath,ne.Filename)),
            "edit during confirmation retained");
        var corrupt = Path.Combine(invalidPath,ne.Filename);
        await File.WriteAllTextAsync(corrupt,"{");
        await Reject<JsonException>(()=>invalid.ImportAsync(mixed,scope,Active,Never));
        Must(File.ReadAllText(corrupt)=="{", "existing corrupt data protected");

        const string newer = """{"Rows":[],"NativeOrder":[],"Unrecognized":true}""";
        await File.WriteAllTextAsync(corrupt, newer);
        await Reject<JsonException>(() => invalid.ImportAsync(mixed, scope, Active, Never));
        Must(File.ReadAllText(corrupt) == newer, "unknown local fields cannot be dropped");

        // Force the second rename to fail on Windows and verify the first was rolled back.
        string rollback = Path.Combine(root,"rollback");
        var rollbackStore = new CrossPlaylistStore(rollback);
        var first = qq.Filename.CompareTo(ne.Filename)<0 ? qq : ne;
        var second = first==qq ? ne : qq;
        await rollbackStore.ChangeAsync(first,[Track(first==qq?300:-300)],false);
        await rollbackStore.ChangeAsync(second,[Track(second==qq?400:-400)],false);
        string firstFile = Path.Combine(rollback,first.Filename), secondFile = Path.Combine(rollback,second.Filename);
        byte[] original = File.ReadAllBytes(firstFile);
        using(var locked = File.Open(secondFile,FileMode.Open,FileAccess.Read,FileShare.Read))
            await Reject<IOException>(() => rollbackStore.ImportAsync(mixed,scope,Active,Yes));
        Must(original.SequenceEqual(File.ReadAllBytes(firstFile)) && (await rollbackStore.LoadAsync(first)).Length==1 &&
            !Directory.EnumerateDirectories(rollback).Any(), "rollback and cache");
        Must((await rollbackStore.ImportAsync(mixed,scope,Active,Yes)).Applied, "retry after rollback");
        Console.WriteLine("PASS session / input / target changes, corrupted target, locked second file rollback and retry");
    }

    internal static async Task Run()
    {
        await CheckSync();
        var lines = Enumerable.Range(0, 8).Select(i => new LyricLine
        {
            Text = "测试歌词" + (i % 4), Time = TimeSpan.FromSeconds(42 + 4 * (i % 4) + (i / 4) * 68)
        }).ToList();
        Must(ChorusLocator.Estimate(lines, 210000) == 42000, "repeat timestamp");
        foreach (var line in lines) line.Text = "一二三四五";
        Must(ChorusLocator.Estimate(lines,210000) == null, "single repeated line is not a chorus");
        Must(!ChorusLocator.InRange(60000,60000) && !ChorusLocator.InRange(-1,100000), "marker range");
        string folder = Path.Combine(AppPaths.DataDirectory, "test-" + Guid.NewGuid().ToString("N"));
        try
        {
            await CheckRestore(Path.Combine(folder, "restore"));
            var store = new CrossPlaylistStore(folder);
            foreach (int sign in new[] { 1, -1 })
            {
                var key = new PlaylistOwner(sign == 1 ? MusicSource.Netease : MusicSource.QQ, "do-not-export-me", sign * 17);
                List<TrackItem> native = [Track(sign), Track(sign * 2), Track(sign * 3)];
                var a = Track(-sign);
                var b = Track(-sign * 2);
                var added = await store.ChangeAsync(key, [a, b, a], false);
                Must(added.Length == 2 && !a.IsImported, "duplicate and original instance");
                var view = ImportedTrack.Merge(native, added);
                Must(view[0].IsImported && view[1].Id == b.Id && !native[0].IsImported, "top insert");
                Must(SavedTrackSnapshot.FromTrack(view[0]).ToTrackItem().IsImported, "queue source marker");
                var order = ImportedTrack.Capture([native[0], view[1], view[0], native[1], native[2]], key.Platform);
                await store.OrderAsync(key, order);
                var fresh = await new CrossPlaylistStore(folder).LoadAsync(key);
                Must(ImportedTrack.Merge(native, fresh).Select(t => t.Id).SequenceEqual(new long[]{sign,b.Id,a.Id,2*sign,3*sign}), "anchor reorder");
                Must(ImportedTrack.Merge([native[0],native[2]], fresh)[1].Id == b.Id, "lost right");
                Must(ImportedTrack.Merge([native[2]], fresh)[0].Id == b.Id, "lost both");
                Must(ImportedTrack.Merge([native[2],native[1]], fresh)[1].Id == b.Id, "lost left");
                Must((await store.LoadAsync(key with {User = "another"})).Length == 0, "account split");
                Must((await store.LoadAsync(key with {Playlist = 89})).Length == 0, "list split");
                try { await store.ChangeAsync(key, native, false); throw new Exception("native crossed"); }
                catch (InvalidDataException) { }
                var left = await store.ChangeAsync(key, [a], true);
                Must(left.Length == 1 && left[0].Song.Id == b.Id, "local remove");
                Must((await store.ChangeAsync(key, [b], true)).Length == 0, "clear");
                await Task.WhenAll(Enumerable.Range(1, 12).Select(i=> store.ChangeAsync(key, [Track(-sign*i)],false)));
                Must((await store.LoadAsync(key)).Length == 12, "concurrent writes");
            }
            var localKey = new PlaylistOwner(MusicSource.QQ, "do-not-export-me", -989);
            var foreign = Track(888, "中文标题");
            foreign.CoverUrl = "https://example.org/private?secret=excluded";
            await store.ChangeAsync(localKey,[foreign],false);
            var own = new[]{Track(-1),Track(-2),Track(-3)};
            var desired = ImportedTrack.Capture([own[0],foreign,own[1],own[2]], MusicSource.QQ);
            await store.OrderAsync(localKey,desired);
            var reload = await new CrossPlaylistStore(folder).LoadAsync(localKey);
            Must(ImportedTrack.Merge([..own],reload).Select(t=>t.Id).SequenceEqual(new long[]{-1,888,-2,-3}), "QQ restart");
            // v1.2.14 stored an array, without an order or a playlist name.
            var legacy = Path.Combine(folder,localKey.Filename);
            await File.WriteAllTextAsync(legacy,JsonSerializer.Serialize(desired));
            var upgraded = new CrossPlaylistStore(folder);
            var original = await upgraded.LoadSnapshotAsync(localKey);
            Must(original.NativeOrder.Length == 0 && original.Rows.Single().Song.Id == 888, "v14 array migration");
            await upgraded.OrderAsync(localKey,original.Rows,[-3,-1,-2],"测试歌单");
            await upgraded.OrderAsync(localKey,desired);
            var state = await new CrossPlaylistStore(folder).LoadSnapshotAsync(localKey);
            Must(state.NativeOrder.SequenceEqual(new long[]{-3,-1,-2}), "order survives anchor-only edit and restart");
            var changed = CrossPlaylistStore.ApplyNativeOrder([Track(-4),Track(-1),Track(-3)],state.NativeOrder);
            Must(changed.Select(t=>t.Id).SequenceEqual(new long[]{-4,-3,-1}), "new platform song kept, deleted song not restored");
            var file = folder + "-export.json";
            try
            {
                var scope = new PlaylistBackupScope(new Dictionary<MusicSource, string> {
                    [MusicSource.QQ] = localKey.User, [MusicSource.Netease] = localKey.User },
                    new Dictionary<PlaylistOwner, string> { [localKey] = "测试歌单" });
                var stats = await store.ExportAsync(file, scope, () => true);
                string saved = File.ReadAllText(file);
                Must(stats is { Lists: 3, Songs: 25, Ordered: 1 } && saved.Contains("测试歌单") && saved.Contains("中文标题") &&
                    !saved.Contains("do-not-export-me") && !saved.Contains("secret") && !saved.Contains("LocalFilePath"),
                    "backup metadata only");
                using var backup = JsonDocument.Parse(saved);
                Must(backup.RootElement.GetProperty("SongCount").GetInt32()==25,"valid JSON");
                Must(backup.RootElement.GetProperty("Playlists").EnumerateArray()
                    .Single(x => x.GetProperty("PlaylistName").GetString() == "测试歌单")
                    .GetProperty("LocalOrder").GetArrayLength() == 3, "export order");
                await upgraded.OrderAsync(localKey,desired,[]);
                var reset = await new CrossPlaylistStore(folder).LoadSnapshotAsync(localKey);
                Must(reset.NativeOrder.Length == 0 && reset.Rows.Single().Song.Id == 888, "reset keeps imports");
                var broken = Path.Combine(folder,new string('A',64)+".json");
                await File.WriteAllTextAsync(broken,"broken");
                var alternative = file + ".other";
                try { Must((await store.ExportAsync(alternative, scope, () => true)).Lists == 3, "foreign damaged file isolated"); }
                finally { File.Delete(alternative); }
                var ownBytes = File.ReadAllBytes(legacy);
                await File.WriteAllTextAsync(legacy,"broken");
                try { await store.ExportAsync(file, scope, () => true); throw new Exception("damaged source allowed"); }
                catch(JsonException) { }
                finally { File.WriteAllBytes(legacy, ownBytes); }
                Must(saved==File.ReadAllText(file),"backup preserved");
                File.Delete(broken);
            }
            finally { File.Delete(file); }
            Console.WriteLine("PASS chorus, local backup, mixed anchors, stale session, native-only sync and readback");
            var fileStore = new CrossPlaylistStore(Path.Combine(folder, "references"));
            var path = Path.Combine(folder, "private-folder", "private-file.flac");
            var local = new TrackItem { Source = MusicSource.Local, Name = "Local song", LocalFilePath = path,
                Id = LocalMusicLibraryService.GetStableId(path) };
            foreach (var platform in new[] { MusicSource.QQ, MusicSource.Netease })
            {
                var dest = new PlaylistOwner(platform, "no-user-export", platform == MusicSource.QQ ? -75 : 75);
                var host = Track(platform == MusicSource.QQ ? -7 : 7);
                var batch = await fileStore.ChangeAsync(dest, [local, local], false, "Test");
                Must(batch.Length == 1, "local dedup");
                var merged = ImportedTrack.Merge([host], batch);
                Must(merged[0].IsLocal && merged[0].IsImported && merged[0].LocalFilePath == path, "file reference");
                await fileStore.OrderAsync(dest, ImportedTrack.Capture([host, merged[0]], platform));
                var restored = await new CrossPlaylistStore(Path.Combine(folder,"references")).LoadAsync(dest);
                Must(ImportedTrack.Merge([host],restored).Last().IsLocal, "restore local placement after restart");
                Must((await fileStore.LoadAsync(dest with { User = "other" })).Length == 0, "isolate local by account");
                var wrote = false;
                var editor = new PlaylistSongEditor(_ => Task.FromResult(new List<TrackItem>()),
                    (_,_,_) => { wrote = true; return Task.FromResult(true); }, (_,_) => {});
                await editor.EditAsync(local, null, new PlaylistItem { Source = platform, IsMine = true,
                    Id = dest.Playlist, ExternalId = "75", ExternalKind = platform == MusicSource.QQ ? 111 : 0 });
                Must(!wrote, "local file must never go to platform");
            }
            var exported = Path.Combine(folder, "export-local.json");
            var fileScope = new PlaylistBackupScope(new Dictionary<MusicSource, string> {
                [MusicSource.Netease] = "no-user-export", [MusicSource.QQ] = "no-user-export" },
                new Dictionary<PlaylistOwner, string>());
            var statsLocal = await fileStore.ExportAsync(exported, fileScope, () => true);
            string text = await File.ReadAllTextAsync(exported);
            Must(statsLocal is { Lists: 2, Songs: 2 } && text.Contains("Local song") && text.Contains("Netease") && text.Contains("QQ") &&
                !text.Contains("private-") && !text.Contains("LocalFilePath") && !text.Contains("no-user-export"), "private export");
            var qqList = new PlaylistOwner(MusicSource.QQ, "no-user-export", -75);
            var combined = await fileStore.ChangeAsync(qqList,[Track(820)],false);
            Must(combined.Length == 2 && (await fileStore.ChangeAsync(qqList, [local], true)).Single().Song.Id == 820,
                "removing local reference leaves imported songs");
            Console.WriteLine("PASS local file references in both platforms, privacy, restart, isolation and no uploads");
            var account = new PlaylistOwner(MusicSource.Netease, "foo", 98);
            var rows = await store.ChangeAsync(account, Enumerable.Range(1, 500).Select(i=>Track(-i)), false);
            List<TrackItem> normal = Enumerable.Range(1,5000).Select(i=>Track(i)).ToList();
            var large = ImportedTrack.Merge(normal, rows);
            Must(large.Count == 5500 && large.Skip(500).SequenceEqual(normal), "large mix");
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < 50; i++) ImportedTrack.Merge(normal, rows);
            Console.WriteLine($"PASS overlays x2, owner, reorder, dedup, concurrency, merge 5000+500 avg {timer.Elapsed.TotalMilliseconds/50:F2}ms");
            var match = Track(-1);
            Must(RecordingMatcher.Rank(Track(1), [Track(-4,"测试曲目 (live)"),Track(-2,artist:"另一个人"),
                Track(-3,duration:220000), Track(-5,duration:0), Track(2),match]).Single()==match, "strict match");
            Must(RecordingMatcher.Rank(match,[Track(1)]).Count()==1,"reverse match");
            var rev = new PlaybackRevisions();
            var key2 = new PlaybackCacheKey(MusicSource.Netease, 5, AudioQuality.Standard, 0, 4, QqFallbackRevision:0);
            Must(rev.IsCurrent(key2,4) && key2.AudioSource == MusicSource.QQ, "fallback key");
            rev.Advance(MusicSource.QQ);
            Must(!rev.IsCurrent(key2,4),"fallback revision");
            await File.WriteAllTextAsync(Path.Combine(folder, account.Filename), "broken");
            try { await new CrossPlaylistStore(folder).ChangeAsync(account,[match],false); throw new Exception("corruption"); }
            catch (System.Text.Json.JsonException) { }
            Must(File.ReadAllText(Path.Combine(folder,account.Filename))=="broken", "retain damaged record");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder,true); }

        var url = new Uri("http://m801.music.126.net/a.mp3?q=test");
        foreach(var (dns, endpoint, ok) in new (string,string?,bool)[]{
            ("198.18.2.4","http://127.0.0.1:12345",true),("198.18.0.1",null,false),
            ("127.0.0.1","http://127.0.0.1:3128",false),("192.168.1.1","http://127.0.0.1:8080",false),
            ("198.19.4.9","http://192.168.1.1",false),("8.8.8.8",null,true)})
        {
            using var policy = new NeteaseAudioUrlPolicy((_,_)=>ValueTask.FromResult<IPAddress[]>([IPAddress.Parse(dns)]),
                (_,_,_)=>throw new Exception("no network"), _=>endpoint==null ? null : new Uri(endpoint));
            try
            {
                var route = await policy.PlaybackRouteAsync(url, default);
                Must(ok && (endpoint == null ? route.Proxy==null : route.Uri.Scheme=="https" && route.Proxy!.IsLoopback), "proxy");
            }
            catch(HttpRequestException){Must(!ok,"unexpected rejection");}
            try { await policy.ValidateAsync(url, default); Must(dns=="8.8.8.8","direct private rejected"); }
            catch(HttpRequestException){Must(dns!="8.8.8.8","public rejected");}
        }
        foreach(int status in new[]{0,1000,500})
        {
            var transport = new AuthReply(status);
            using var qq = new QQMusicApiClient(transport);
            typeof(QQMusicApiClient).GetMethod("ApplyCookieString",System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance)!.Invoke(qq,["uin=123; qqmusic_key=test"]);
            for(int i=0;i<2;i++)
            {
                var result = await qq.GetSongUrlAsync("song",AudioQuality.Standard);
                Must(result.Url == null && qq.NeedsLogin == (status == 1000) && result.Error!.Contains(status==1000?"重新扫码":"104003"),"login classification");
            }
            Must(transport.LoginChecks == 1, "login throttle");
        }
        await QQQualityChecks.RunAsync();
        Console.WriteLine("PASS strict matching, fallback revisions, corrupted data, proxy routing, QQ login vs rights");
    }
}
