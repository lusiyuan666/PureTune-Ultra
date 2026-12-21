using CloudLitePlayer;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using System.Net;
using System.Net.Http;
using System.IO;
using System.Text.Json;

internal static class UltraChecks
{
    private sealed class Wire(Func<int, object> reply) : HttpMessageHandler
    {
        internal int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var body = reply(++Count);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(JsonSerializer.Serialize(body)) });
        }
    }
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
    }
    internal static async Task Run()
    {
        var scope = LocalCacheService.LibraryScope(MusicSource.QQ, "117090220");
        Check(scope is { Length: 32 } && !scope.Contains("117090220") &&
            scope == LocalCacheService.LibraryScope(MusicSource.QQ, "117090220") &&
            scope != LocalCacheService.LibraryScope(MusicSource.QQ, "117090221") &&
            scope != LocalCacheService.LibraryScope(MusicSource.Netease, "117090220") &&
            LocalCacheService.LibraryScope(MusicSource.Netease, "") == null &&
            LocalCacheService.LibraryScope(MusicSource.Local, "117090220") == null, "playlist caches must be scoped");
        var levels = Enum.GetValues<AudioQuality>().Where(x => x != AudioQuality.QqPremium).ToArray();
        Check((int)AudioQuality.QqPremium == 9 && AudioQuality.QqPremium.ForQqPreference() == AudioQuality.QqPremium &&
            !AudioQuality.Master.IncludesStream(MusicSource.QQ, AudioQuality.QqPremium) &&
            AudioQuality.QqPremium.IncludesStream(MusicSource.QQ, AudioQuality.QqPremium) &&
            !AudioQuality.QqPremium.IncludesStream(MusicSource.Netease, AudioQuality.QqPremium) &&
            !AudioQuality.Master.IncludesStream(MusicSource.Netease, AudioQuality.QqPremium), "QQ stereo choice is separate from Master and NetEase");
        Check((int)AudioQuality.Spatial == 5 && (int)AudioQuality.Master == 6 && levels.Length == 9, "legacy IDs");
        Check(levels.All(q => AudioQualityExtensions.FromApiLevel(q.ToApiLevel()) == q) &&
            AudioQuality.Sky.ToApiLevel()=="sky" && AudioQuality.Dolby.ToApiLevel()=="dolby" &&
            AudioQualityExtensions.FromApiLevel("unsupported") == null, "tier roundtrip");
        using (var meta = JsonDocument.Parse("""{"sq":{"size":493821},"hr":{"size":0},"h":{"size":"bad"}}"""))
            Check(NeteaseApiClient.ReadTiers(meta.RootElement) == (1 << (int)AudioQuality.Lossless), "partial file metadata");
        using (var files = JsonDocument.Parse("""{"sq":{"size":40000000,"fid":24},"hr":{"size":"110000000","fid":25,"sr":88200}}"""))
            Check(NeteaseApiClient.ReadTiers(files.RootElement, out int rate) ==
                ((1 << (int)AudioQuality.Lossless) | (1 << (int)AudioQuality.HiRes)) && rate == 88200, "independent HR and SQ");
        foreach (var response in new[] { """{"hr":null}""", """{"hr":{"size":-1,"sr":96000}}""",
            """{"privilege":{"maxBrLevel":"hires"}}""", """{"hr":{"size":40},"sq":{"size":40}}""",
            """{"hr":{"size":90,"fid":42},"sq":{"size":40,"fid":42}}""" })
        {
            using var tierDocument = JsonDocument.Parse(response);
            Check((NeteaseApiClient.ReadTiers(tierDocument.RootElement, out int rate) & (1 << (int)AudioQuality.HiRes)) == 0 &&
                rate == 0, "placeholder/alias HR");
        }
        var tierWire = new Wire(_ => new { code = 200, songs = new object[]
        {
            new { id = 40, sq = new { size = 1024 } },
            new { id = 41, hr = new { size = 4096, sr = 96000 } }
        }});
        var tierApi = new NeteaseApiClient(tierWire);
        Check(await tierApi.GetSongTiersAsync(41, default) == (1 << (int)AudioQuality.HiRes, 96000) &&
            await tierApi.GetSongTiersAsync(40, default) == (1 << (int)AudioQuality.Lossless, 0) &&
            await tierApi.GetSongTiersAsync(42, default) == (0, 0) &&
            await tierApi.GetSongTiersAsync(-1, default) == (0, 0) && tierWire.Count == 3,
            "restored track quality matched by song ID");
        Console.WriteLine("PASS independent HR, aliases, placeholders and fallback metadata by song ID");
        Check(ReadFallback.Explain(new HttpRequestException(HttpRequestError.ProxyTunnelError)).Contains("代理") &&
            ReadFallback.Explain(new HttpRequestException(HttpRequestError.NameResolutionError)).Contains("DNS") &&
            ReadFallback.Explain(new TaskCanceledException()).Contains("超时"), "connection causes");
        foreach (string invalid in new[] { "http://music.163.com/weapi/user/playlist", "https://music.163.com:555/weapi/user/playlist",
                 "https://user@music.163.com/weapi/user/playlist", "https://music.163.com.fake/weapi/user/playlist" })
        {
            using var read = new HttpRequestMessage(HttpMethod.Post, invalid);
            Check(!ReadFallback.Query(read, false), "unsafe fallback");
        }
        Console.WriteLine("PASS nine quality IDs, legacy compatibility, file metadata and network errors");
        var sample = new NeteaseApiClient(new Wire(_ => new {code=200,hasMore=false,data = new object[] {
            new {songId=11,songName="basic"},new {songId="22",songName="string"},
            new {privateCloud=new {songId="33",song="nested",artist="guest"}},
            new {songId=44,simpleSong=new {id=55,name="dual",ar=new[]{new {id=9,name="artist"}},al=new {id=10,name="album"},dt=214000}}
        }}));
        sample.CurrentUser.UserId = 100;
        var four = (await sample.GetCloudDiskTracksAsync()).Tracks;
        Check(four.Select(t=>t.Name).SequenceEqual(["basic","string","nested","dual"]), "cloud probe");
        var lookups = new List<long>();
        var lyrics = await CloudLyrics.ResolveAsync(four.Last(), (id, _) =>
        {
            lookups.Add(id);
            return Task.FromResult<List<LyricLine>>(id == 88 ? [new() {Text="line"}] : []);
        }, (_,_,_) => Task.FromResult<List<TrackItem>>([
            new() {Id=67, Name="dual (Live)", Artists="artist", DurationMs=214000},
            new() {Id=68, Name="dual", Artists="artist", DurationMs=299000},
            new() {Id=88, Name="dual", Artists="artist", DurationMs=214200}
        ]), default);
        Check(lyrics.Count == 1 && lookups.SequenceEqual([55L,44L,88L]), "lyric fallback order");
        Console.WriteLine("PASS original cloud probe 4/4, dual ID lyrics, reject live and duration mismatches");
        var wire = new Wire(i => new { code = 200, count = 1200, hasMore = true,
            data = Enumerable.Range(Math.Min(i-1, 5)*200+1, 200).Select(id => new {songId = id.ToString(), fileName = $"song{id}.flac"}) });
        var api = new NeteaseApiClient(wire);
        api.CurrentUser.UserId = 100;
        var all = await api.GetCloudDiskTracksAsync();
        Check(all.Tracks.Count == 1200 && wire.Count == 7 && all.Tracks[0].Name == "song1", "pagination/repeated page");
        var mixed = new NeteaseApiClient(new Wire(_ => new {code = 200, hasMore = false,
            data = new object?[] { null, 0, new {}, new {privateCloud = new {songId = 88, song="inner"}},
            new {songId=89, simpleSong = new {id=90,name="dual"}} } }));
        mixed.CurrentUser.UserId = 100;
        var page = await mixed.GetCloudDiskTracksAsync();
        Check(page.Tracks.Count == 2 && page.Tracks[1].CloudSongId == 89 && page.Tracks[1].Id == 90, "dual cloud id");
        var snapshot = SavedTrackSnapshot.FromTrack(page.Tracks[1]).ToTrackItem();
        Check(snapshot.CloudOwnerId == 100 && snapshot.CloudSongId == 89, "cloud snapshot");
        await using var it = api.CloudPagesAsync().GetAsyncEnumerator();
        Check(await it.MoveNextAsync(), "first cloud page");
        api.CurrentUser.UserId++;
        try { await it.MoveNextAsync(); throw new Exception("changed account"); } catch (OperationCanceledException) {}
        Check(MainWindow.HeartbeatListId([new() {Id=1, Source=MusicSource.QQ, ExternalKind=201},
            new() {Id=3, Source=MusicSource.Netease, ExternalKind=5, IsMine=true}]) == 3, "heartbeat source");
        Console.WriteLine("PASS cloud 1200, malformed data, duplicate pages, snapshot and heartbeat account");
        var likedList = new {code=200,playlist=new[]{new {id=233,name="heart",specialType=5,creator=new{userId=188}}}};
        var qqSong = new TrackItem {Id=31,Source=MusicSource.QQ};
        using (var likes = new NeteaseApiClient(new Wire(i => i switch
        {
            1 => new {code=200, ids=new long[] {123,123,456}},
            2 => new {code=200, ids=Array.Empty<long>()},
            3 => new {code=200, ids=new object[] {123,"bad"}},
            4 => new {code=200},
            _ => new {code=500}
        })))
        {
            Check((await likes.GetLikedSongIdsAsync(188))?.SetEquals([123,456]) == true, "read liked IDs");
            Check((await likes.GetLikedSongIdsAsync(188)) is { Count: 0 }, "confirmed empty favorites");
            for (int i=0; i<3; i++)
                Check(await likes.GetLikedSongIdsAsync(188) is null, "invalid reply must preserve cached favorites");
        }
        var heartWire = new Wire(i => i switch
        {
            1 => likedList, 2 => new {code=200,ids=new[]{322}},
            _ => new {code=200, data=new[]{new{songInfo=new{id=123,name="result"}}}}
        });
        var heartApi = new NeteaseApiClient(heartWire);
        var empty = await MainWindow.RequestHeartbeatAsync(heartApi,qqSong,()=>true,default);
        Check(empty.Error != null && heartWire.Count==0, "QQ only");
        heartApi.CurrentUser.UserId=188;
        var mixedHeart = await MainWindow.RequestHeartbeatAsync(heartApi,qqSong,()=>true,default);
        Check(mixedHeart.Playlist==233 && mixedHeart.Seed==322 && mixedHeart.Songs.Single().Id==123, "dual login heartbeat");
        foreach (bool switchAccount in new[] {true,false})
        {
            bool active=true;
            NeteaseApiClient? owner=null;
            var interruption = new Wire(i => {
                if (switchAccount) owner!.CurrentUser.UserId=189;
                else active=false;
                return likedList;
            });
            owner = new NeteaseApiClient(interruption);
            owner.CurrentUser.UserId=188;
            try { await MainWindow.RequestHeartbeatAsync(owner,qqSong,()=>active,default); throw new Exception("stale heartbeat"); }
            catch (OperationCanceledException) {}
            Check(interruption.Count==1, "prefetch stopped on changed account/queue");
        }
        Console.WriteLine("PASS heartbeat without login, dual platform, changed account, stale queue");
        var primary = new Wire(_ => throw new HttpRequestException(HttpRequestError.ConnectionError));
        var direct = new Wire(_ => "ok");
        using var client = new HttpClient(new ReadFallback(primary,direct));
        ReadFallback.Enabled = true;
        try
        {
            using var response = await client.PostAsync("https://music.163.com/weapi/user/playlist", new StringContent("data"));
            foreach (var path in new[]{ "playlist/create", "playlist/manipulate/tracks", "v1/play/record", "login" })
                try { await client.PostAsync("https://music.163.com/weapi/" + path, null); throw new Exception("replayed write"); }
                catch (HttpRequestException) {}
        }
        finally { ReadFallback.Enabled = false; }
        try { await client.PostAsync("https://music.163.com/weapi/user/playlist", null); throw new Exception("forced proxy"); }
        catch (HttpRequestException) {}
        Check(direct.Count == 1 && primary.Count == 6, "retry budget");
        Console.WriteLine("PASS opt-in read retry, no mutation or login replay");
        string root = Directory.CreateTempSubdirectory("Ultra-").FullName;
        try
        {
            string newDir = Directory.CreateDirectory(Path.Combine(root, "更换目录 new")).FullName;
            string oldDir = Path.Combine(root, "old");
            string before = Path.Combine(oldDir, "01.wav");
            string after = Path.Combine(newDir, "01.wav");
            using (var writer = new BinaryWriter(File.Create(after)))
            {
                writer.Write("RIFF"u8); writer.Write(8036); writer.Write("WAVEfmt "u8); writer.Write(16);
                writer.Write((short)1); writer.Write((short)1); writer.Write(8000); writer.Write(8000);
                writer.Write((short)1); writer.Write((short)8); writer.Write("data"u8);
                writer.Write(8000); writer.Write(new byte[8000]);
            }
            var missing = new TrackItem {Id=301, Name="relocation", Source=MusicSource.Local, LocalFilePath=before, DurationMs=1000};
            var oldArtwork = missing.CoverUrl;
            File.WriteAllBytes(Path.Combine(newDir, "cover.jpg"), [42]);
            var original = SavedTrackSnapshot.FromTrack(missing);
            var plan = LocalLocations.Plan([missing],oldDir,newDir);
            Check(plan.Count==1, "move plan");
            var aliasFile = Path.Combine(root,"moves.json");
            await LocalLocations.Save(aliasFile,plan);
            LocalLocations.Load(aliasFile);
            Check(LocalArtwork.ReadPictures(oldArtwork).Single().Single()==42, "cover lookup after relocation");
            Check(original.ToTrackItem().LocalFilePath==after && SavedTrackSnapshot.FromTrack(missing).LocalFilePath==before &&
                LocalLocations.Plan([missing],oldDir,newDir).Count==0, "old snapshots moved");
            Console.WriteLine("PASS root relocation preserves original queue and playlist identity");
            var store = new DevicePlaylistStore(Path.Combine(root, "lists.json"));
            var first = await store.Load();
            var song = new TrackItem { Id=99, Name="test", Source=MusicSource.Local, LocalFilePath=Path.Combine(root,"private.mp3") };
            var list = DevicePlaylistStore.Append(new(Guid.NewGuid(), "mine", []), [song,song,snapshot]);
            DeviceBook next = new(1,[list]);
            await store.Save(first, next);
            try { await store.Save(first, first); throw new Exception("stale write"); } catch (IOException) {}
            var backup = Path.Combine(root, "export.json");
            await DevicePlaylistStore.Export(backup,next);
            Check(!File.ReadAllText(backup).Contains("private.mp3"), "private path");
            var imported = await DevicePlaylistStore.Preview(backup, [song], 100);
            Check(DevicePlaylistStore.Merge(next, imported.Book).Lists.Single().Songs.Count == 2, "duplicate");
            Check((await DevicePlaylistStore.Preview(backup, [], 101)).Skipped == 2, "orphan and other account");
            File.WriteAllText(backup, """{"Version":1,"Version":1,"Lists":[]}""");
            try { await DevicePlaylistStore.Preview(backup, [], 100); throw new Exception("duplicate property accepted"); }
            catch (JsonException) {}
            var duplicateName = list with { Key = Guid.NewGuid(), Name = "MINE" };
            var longName = new string('名', 35) + "🎵🎵";
            var collision = new DeviceBook(1, [duplicateName, new(Guid.NewGuid(), longName, []), new(Guid.NewGuid(), longName, [])]);
            var merged = DevicePlaylistStore.Merge(next, collision);
            Check(merged.Lists[1].Name == "MINE (2)" &&
                merged.Lists.All(p => p.Name.Length <= 40 && !p.Name.Contains('�')) &&
                merged.Lists[3].Name == new string('名', 35) + " (2)" &&
                DevicePlaylistStore.Merge(merged, collision).Lists.Count == 4, "ambiguous import or non-idempotent merge");

            string path = Path.Combine(root, "lists.json");
            var other = new DevicePlaylistStore(path);
            var beforeChange = File.GetLastWriteTimeUtc(path);
            await other.Save(await other.Load(), new(1, [list with { Name = "ours" }]));
            File.SetLastWriteTimeUtc(path, beforeChange);
            try { await store.Save(next, first); throw new Exception("overwrote another instance"); } catch (IOException) { }
            var fresh = await store.Load();
            Check(fresh.Lists.Single().Name == "ours" && ReferenceEquals(fresh, await store.Load()), "failed to reload external change");
            File.WriteAllText(path, "{invalid");
            try { await store.Save(fresh, first); throw new Exception("overwrote corrupt file"); } catch (IOException) { }
            Check(File.ReadAllText(path) == "{invalid", "corrupt file not preserved");
            try { await store.Load(); throw new Exception("returned invalid cache"); } catch (JsonException) { }
            File.Delete(path);
            try { await store.Save(fresh, first); throw new Exception("recreated externally removed file"); } catch (IOException) { }
            Check(!File.Exists(path) && !File.Exists(path + ".lock"), "failed save left a stale lock");
            Console.WriteLine("PASS local playlist conflict detection, path sanitization, account isolation and merge");
            for(int i=0;i<270;i++) File.WriteAllBytes(Path.Combine(root,$"{i:x20}.jpg"), [1]);
            var mine = Path.Combine(root,"mine.jpg");
            File.WriteAllBytes(mine,[1]);
            ImageCacheService.TrimArtwork(root);
            Check(Directory.GetFiles(root,"*.jpg").Length == 181 && File.Exists(mine), "cache ownership");
            foreach (double dpi in new[]{1.0,1.25,1.5,2.0})
                Check(AsyncImage.ScaleSize(80,80,dpi) >= 80*dpi && AsyncImage.ScaleSize(400,400,dpi) == 400, "dpi");
            Console.WriteLine("PASS bounded cover cache and DPI targets");
            if (Environment.GetEnvironmentVariable("PURETUNE_FIXTURES") is string dir)
            {
                foreach (var ext in new[]{"aac","opus","wma","mp3","flac"})
                {
                    var file = Path.Combine(dir, "样本 测试." + ext);
                    long duration = LocalMusicMetadataReader.TryRead(file)?.DurationMs ?? 0;
                    Check(Math.Abs(duration - 6000) < 150, ext + " length " + duration);
                    Console.WriteLine($"PASS {ext} metadata {duration} ms");
                }
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
