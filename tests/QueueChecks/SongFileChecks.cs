using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class SongFileChecks
{
    private static int _checks;
    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Song files: " + reason);
        ++_checks;
    }

    private static void ClockChecks()
    {
        long Read(object? remainTime, bool user = true, bool resource = true) =>
            FreeListenClock.Read(JsonSerializer.SerializeToElement(new
            {
                freeTimeTrialPrivilege = new { remainTime, userConsumable = user, resConsumable = resource }
            }));
        foreach (object? invalid in new object?[] { null, "1800", 0, -1, 1200000, 0.1, true })
            Require(Read(invalid) == 0, "reject ambiguous units or invalid remaining");
        Require(Read(62) == 62 && Read(62, false) == 0 && Read(62, true, false) == 0, "only consumable rights");
        Require(FreeListenClock.Read(JsonSerializer.SerializeToElement(new { remainTime = 77, time = 240000 })) == 0,
            "audio duration is not a free time counter");
        var clock = new FreeListenClock();
        Require(!clock.Observe(1800, 100) && !clock.Observe(1800, 5100) && clock.SecondsLeft(6100) == null,
            "no invented expiry from one or frozen readings");
        Require(!clock.Observe(1799, 6100) && clock.Observe(1794, 11100) && clock.SecondsLeft(12100) == 1793,
            "two independent second readings consistent with monotonic elapsed time");
        Require(clock.SecondsLeft(11099) == null && clock.SecondsLeft(161101) == null, "reject stale samples");
        Require(!clock.Observe(0, 13000) && clock.SecondsLeft(13000) == null, "zero clears countdown");
        Require(!clock.Observe(31, 14000) && clock.Observe(26, 19000) && clock.SecondsLeft(44999) == 1 &&
            clock.HasExpired(45000) && clock.SecondsLeft(45000) == null, "expiration is never shown as active 00:00");
        clock.Reset();
        Require(!clock.HasExpired(55000) && clock.SecondsLeft(55000) == null, "session reset");
        Require(FreeListenClock.Format(3661) == "1:01:01" && FreeListenClock.Format(59) == "00:59", "display rounding");
        Require(FreeListenReminder.NextDelaySeconds(0, 0, true, false, false) == 6 &&
            FreeListenReminder.NextDelaySeconds(1, 6000, true, false, false) == 10 &&
            FreeListenReminder.NextDelaySeconds(12, 235000, true, false, false) == 60, "prompt recheck and backoff");
        Require(FreeListenReminder.NextDelaySeconds(20, 600000, true, false, false) == 0, "unclaimed prompt stops");
        Require(FreeListenReminder.NextDelaySeconds(0, 0, false, true, true) == 5 &&
            FreeListenReminder.NextDelaySeconds(4, 60000, false, true, false) == 90 &&
            FreeListenReminder.NextDelaySeconds(21, 1804000, false, true, false) == 120,
            "verified playback can last more than 30 minutes");
        Require(FreeListenReminder.NextDelaySeconds(21, 1804000, false, false, false, 1) == 15 &&
            FreeListenReminder.NextDelaySeconds(24, 1884000, false, false, false, 4) == 0, "bounded transient retries");
        Require(!FreeListenReminder.IsPreview(new(QqAccess.Short, 45000)) &&
            !FreeListenReminder.IsPreview(new(QqAccess.Unknown, 30000)) &&
            FreeListenReminder.IsPreview(new(QqAccess.Short, 30001)), "do not prompt on arbitrary errors");
    }

    private static void PermissionChecks(TrackItem song)
    {
        JsonElement Detail(int fee = 0, int dl = 128000, int st = 0, int id = 7, int rightsId = 7,
            int payed = 0, long time = 26122, string? dlLevel = "standard") => JsonSerializer.SerializeToElement(new
        {
            code = 200, songs = new[] { new { id, dt = time, fee, st } },
            privileges = new[] { new { id = rightsId, st, fee, payed, dl, dlLevel, pl = 128000 } }
        });
        Require(PublicSongFile.NetPermission(Detail(), song), "NetEase explicitly free download");
        foreach (var blocked in new[] { Detail(fee: 1), Detail(dl: 0), Detail(st: -1), Detail(id: 8),
            Detail(rightsId: 8), Detail(payed: 1), Detail(time: 5000), Detail(dlLevel: "none"),
            Detail(dlLevel: null), JsonSerializer.SerializeToElement(new { code = 200 }) })
            Require(!PublicSongFile.NetPermission(blocked, song), "invalid download rights");
        JsonElement Asset(int id = 7, string type = "mp3", int fee = 0, int time = 26122, int size = 417000,
            string url = "http://m7.music.126.net/demo.mp3", object? freeTrialInfo = null) =>
            JsonSerializer.SerializeToElement(new { code = 200, data = new { id, code = 200, fee, payed = 0,
                level = "standard", type, encodeType = type, br = 128001, size, time, url, freeTrialInfo } });
        Require(PublicSongFile.FromNetResponse(Asset(), song)?.Address.Scheme == "https", "HTTPS only");
        foreach (var blocked in new[] { Asset(8), Asset(type: "ncm"), Asset(fee: 1), Asset(time: 8000),
            Asset(size: int.MaxValue), Asset(url: "https://example.org/demo.mp3"),
            Asset(url: "https://m7.music.126.net/demo.ncm"), Asset(freeTrialInfo: new { end = 30 }) })
            Require(PublicSongFile.FromNetResponse(blocked, song) == null, "invalid file rejected");
        var qq = QqListenChecks.Song();
        qq.Fee = 0;
        bool QQ(int down = 0, int play = 0, int price = 0, int monthly = 0, int timed = 0,
            int msg = 0, string mid = "demo1", string media = "media1", int seconds = 200, int size = 3200000)
        {
            var track_info = new
            {
                id = 321, mid, status = 0, type = 0, interval = seconds,
                pay = new { pay_down = down, pay_play = play, pay_month = monthly, time_free = timed, price_track = price,
                    price_album = 0, pay_status = 0 },
                action = new { msgdown = msg, msgpay = 0, msgid = 0 },
                file = new { media_mid = media, size_128mp3 = size, size_96aac = 0 }
            };
            return PublicSongFile.QqPermission(JsonSerializer.SerializeToElement(
                new { code = 0, req_1 = new { code = 0, data = new { track_info } } }), qq, out _, out _, out _);
        }
        Require(QQ(), "QQ public standard download");
        Require(!QQ(down: 1) && !QQ(price: 200) && !QQ(play: 1) && !QQ(monthly: 1) && !QQ(timed: 1) &&
            !QQ(msg: 2), "free streaming does not imply permission to download");
        Require(!QQ(mid: "other") && !QQ(media: "other") && !QQ(seconds: 30) && !QQ(size: 0),
            "metadata mismatches and missing files");
        qq.Fee = 1;
        Require(!QQ(), "subscriber track cannot be saved by a free transfer");
        var result = new PlaybackResolution(new PlaybackCacheKey(song.Source, song.Id, AudioQuality.Standard, 0),
            "https://m7.music.126.net/demo.mp3", AudioQuality.Standard);
        Require(SongFileStore.CanUseCache(song, result) && !SongFileStore.CanUseCache(song, result with { Url = null }) &&
            !SongFileStore.CanUseCache(song, result with { ActualQuality = AudioQuality.Lossless }) &&
            !SongFileStore.CanUseCache(song, result with { Key = result.Key with { QqFallbackRevision = 0 } }),
            "cache respects ordinary playback, source and selected quality");
        song.CloudSongId = 8;
        Require(!PublicSongFile.Supported(song), "no cloud uploads");
        song.CloudSongId = 0;
        song.Name = "CON.txt";
        song.Artists = @"../../a\file<>";
        var safe = SongFileStore.FileTitle(song);
        Require(safe.StartsWith("_CON.") && safe.IndexOfAny(Path.GetInvalidFileNameChars()) < 0,
            "Windows device name and path injection");
        song.Name = new string('x', 107) + "🌐";
        Require(SongFileStore.FileTitle(song).Length == 107, "do not split a surrogate pair");
        song.Name = "演示";
        song.Artists = "测试";
    }

    private static async Task BatchChecks()
    {
        TrackItem Song(long id, int fee = 0, MusicSource source = MusicSource.Netease) =>
            new() { Id = id, Source = source, DurationMs = 180000, Fee = fee, Name = "Demo" };
        var paid = Song(5, 1);
        var local = Song(6, source: MusicSource.Local);
        var queue = new[] { Song(1), Song(2), paid, Song(1), local, Song(3), Song(4), Song(7) };
        var plan = new SongCacheBatch(queue);
        var requests = new List<long>();
        await plan.ProcessAsync((song, ct) =>
        {
            requests.Add(song.Id);
            return Task.FromResult(song.Id switch
            {
                1 => SongCacheResult.Added, 2 => SongCacheResult.Existing,
                3 => throw new IOException(), 4 => SongCacheResult.Full, _ => SongCacheResult.Unavailable
            });
        }, null, default);
        Require(requests.SequenceEqual(new long[] { 1, 2, 3, 4, 7 }) && plan.Total == 7 &&
            plan.Completed == 7 && plan.PlayableMs == 360000, "skip paid and local tracks, snapshot, dedupe, duration");
        Require(plan is { Added: 1, Existing: 1, Local: 1, Full: 1, Unavailable: 2, Failed: 1 } &&
            plan.Summary(false).Contains("6 分钟"), "accurate partial result and space accounting");
        using var stop = new CancellationTokenSource();
        var interrupted = new SongCacheBatch(queue);
        try
        {
            await interrupted.ProcessAsync((s, token) =>
            {
                stop.Cancel();
                return Task.FromResult(SongCacheResult.Existing);
            }, null, stop.Token);
            Require(false, "interrupt batch");
        }
        catch (OperationCanceledException)
        {
            Require(interrupted.Completed == 1 && interrupted.Summary(true).Contains("1/7"), "cancel keeps completed songs");
        }
        foreach (int mb in new[] { 0, 256, 512, 1024, 2048, 5120, 10240, 20480, 26555, 102400 })
            Require(SongFileStore.Limit(mb) == mb, "cache capacity round trip");
        Require(SongFileStore.Limit(1) == 512 && SongFileStore.Limit(102401) == 512 &&
            SongFileStore.Limit(int.MaxValue) == 512, "malformed capacity");
        Require(!SongFileStore.EnoughSpace(SongFileStore.Reserve, 5) &&
            !SongFileStore.EnoughSpace(SongFileStore.Reserve + 63, 64) &&
            SongFileStore.EnoughSpace(SongFileStore.Reserve + 64, 64) &&
            !SongFileStore.EnoughSpace(long.MinValue, 10), "preserve disk reserve");
    }

    internal static async Task Run()
    {
        ClockChecks();
        await BatchChecks();
        var song = new TrackItem { Source = MusicSource.Netease, Id = 7, DurationMs = 26122, Fee = 0 };
        PermissionChecks(song);
        string dir = Path.Combine(Path.GetTempPath(), "PureTune-files-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var files = new SongFileStore(dir);
            // Synthetic silent MPEG-1 Layer III frames, no copyrighted fixtures or network requests.
            var bytes = new byte[417000];
            for (int i = 0; i < bytes.Length; i += 417)
            { bytes[i] = 0xff; bytes[i + 1] = 0xfb; bytes[i + 2] = 0x90; }
            var asset = new PublicSongFile(new Uri("https://m7.music.126.net/test.mp3"), ".mp3", bytes.Length, song.DurationMs);
            var parallelStore = new SongFileStore(Path.Combine(dir, "concurrent"));
            var transfers = new CacheTransfers();
            using (var gate = new SemaphoreSlim(1, 1))
            {
                int inFlight = 0, overlap = 0;
                async Task<HttpResponseMessage> Delayed(Uri uri, CancellationToken ct)
                {
                    if (Interlocked.Increment(ref inFlight) > 1) Interlocked.Exchange(ref overlap, 1);
                    try
                    {
                        await Task.Delay(350, ct);
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                    }
                    finally { Interlocked.Decrement(ref inFlight); }
                }
                var tracks = Enumerable.Range(1, 6).Select(id =>
                    new TrackItem { Source = MusicSource.Netease, Id = id, DurationMs = 26122, Fee = 0 }).ToList();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                await transfers.RunAsync(tracks, false, async (track, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    await parallelStore.SaveAsync(track, asset, true, null, 256, Delayed, () => true,
                        null, token, commitGate: gate);
                }, default);
                Require(overlap == 1 && gate.CurrentCount == 1 && parallelStore.MeasureCache().Count == tracks.Count,
                    "real store overlaps responses and serializes final metadata");
                foreach (var track in tracks)
                    Require(await parallelStore.FindAsync(track, default) != null, "concurrent public cache integrity");
                Console.WriteLine($"PASS six 350ms simulated responses with request spacing, validation and disk writes: {clock.ElapsedMilliseconds}ms");
            }
            byte[] content = bytes;
            long? declared = bytes.Length;
            var status = HttpStatusCode.OK;
            int calls = 0;
            Task<HttpResponseMessage> Get(Uri uri, CancellationToken ct)
            {
                ++calls;
                var data = new ByteArrayContent(content);
                data.Headers.ContentLength = declared;
                return Task.FromResult(new HttpResponseMessage(status) { Content = data });
            }
            Task<SongSaveResult> Save(bool cache = false, CancellationToken token = default, Func<bool>? current = null)
                => files.SaveAsync(song, asset, cache, null, 256, Get, current ?? (() => true), null, token);
            async Task Refused(string reason, bool cache = false, CancellationToken token = default, Func<bool>? current = null)
            {
                try { await Save(cache, token, current); Require(false, reason); }
                catch (Exception ex) when (ex is OperationCanceledException or InvalidDataException)
                {
                    Require(!Directory.EnumerateFiles(dir, "*.ptpart", SearchOption.AllDirectories).Any(), reason);
                }
            }
            var bad = new CancellationToken(true);
            await Refused("cancelled before request", token: bad);
            await Refused("wrong session", current: () => false);
            Require(calls == 0, "no requests when cancelled");
            status = HttpStatusCode.PartialContent;
            await Refused("partial response");
            status = HttpStatusCode.OK;
            content = bytes[..10000];
            await Refused("truncated response");
            content = new byte[bytes.Length + 1];
            await Refused("oversized response");
            content = new byte[bytes.Length];
            await Refused("unrecognised audio");
            content = bytes;
            declared = 10;
            await Refused("mismatched lengths");
            declared = bytes.Length;
            int checks = 0;
            await Refused("logout after beginning transfer", current: () => ++checks < 3);
            Require(!Directory.EnumerateFiles(files.DefaultFolder).Any(), "failed saves never commit a file");
            string occupied = Path.Combine(files.DefaultFolder, SongFileStore.FileTitle(song) + ".mp3");
            File.WriteAllText(occupied, "preserve");
            var saved = await Save();
            var again = await Save();
            Require(!saved.Existed && again.Existed && saved.Path == again.Path && saved.Path != occupied &&
                File.ReadAllText(occupied) == "preserve" && File.ReadAllBytes(saved.Path).SequenceEqual(bytes),
                "never overwrite an existing file or duplicate identical downloads");
            song.CoverUrl = "https://p3.music.126.net/A-b_cd==/7.jpg";
            var cached = await Save(true);
            int before = calls;
            Require((await Save(true)).Existed && calls == before &&
                await files.FindAsync(song, default) == cached.Path, "valid cache hit");
            var other = QqListenChecks.Song();
            other.Id = song.Id;
            other.DurationMs = song.DurationMs;
            other.Fee = 0;
            Require(await files.FindAsync(other, default) == null, "no matching across sources");
            var cacheDir = Path.GetDirectoryName(cached.Path)!;
            var guest = new OfflineOwners("guest", "guest");
            var privateOwner = new OfflineOwners(OfflineOwners.Scope(MusicSource.Netease, "private-A"), "guest");
            var catalog = files.ListOffline(guest);
            Require(catalog is [{ OfflineOnly: true, Source: MusicSource.Netease, Id: 7 }] &&
                catalog[0].Name == song.Name && catalog[0].Artists == song.Artists &&
                catalog[0].CoverUrl == song.CoverUrl, "safe offline listing including cover");
            string scope = LocalCacheService.LibraryScope(MusicSource.Netease, "sample-A")!;
            string otherScope = LocalCacheService.LibraryScope(MusicSource.Netease, "sample-B")!;
            var legacy = new TrackItem { Id = 7, OfflineOnly = true, Source = MusicSource.Netease };
            File.WriteAllText(Path.Combine(dir, otherScope + "_pl.json"), JsonSerializer.Serialize(new[] { song }));
            OfflineArtwork.Restore([legacy], dir, MusicSource.Netease, scope, default);
            Require(string.IsNullOrEmpty(legacy.CoverUrl), "never borrow another account's playlist");
            File.WriteAllText(Path.Combine(dir, scope + "_pl.json"), JsonSerializer.Serialize(new[] { song }));
            OfflineArtwork.Restore([legacy], dir, MusicSource.Netease, scope, default);
            Require(legacy.CoverUrl == song.CoverUrl, "legacy offline list resolves exact scoped song");
            string qqScope = LocalCacheService.LibraryScope(MusicSource.QQ, "sample-A")!;
            var qqLegacy = new TrackItem { Id = -88, Source = MusicSource.QQ, OfflineOnly = true, ExternalId = "q88" };
            File.WriteAllText(Path.Combine(dir, qqScope + "_pl.json"), JsonSerializer.Serialize(new[]
            {
                new { Source = MusicSource.QQ, ExternalId = "q89", ExternalAlbumId = "wrong" },
                new { Source = MusicSource.QQ, ExternalId = "q88", ExternalAlbumId = "demo123" }
            }));
            OfflineArtwork.Restore([qqLegacy], dir, MusicSource.QQ, qqScope, default);
            Require(qqLegacy.CoverUrl == OfflineArtwork.QqAlbum("demo123"), "recover QQ cover from exact song's album id");
            Require(OfflineArtwork.PublicCover(MusicSource.Netease, song.CoverUrl + "?param=400y400") == song.CoverUrl &&
                OfflineArtwork.PublicCover(MusicSource.Netease, "https://p4.music.126.net/a=b/7.jpg") == "" &&
                OfflineArtwork.PublicCover(MusicSource.Netease, "https://p4.music.126.net.foo.com/demo==/7.jpg") == "",
                "keep padded NetEase artwork paths, reject embedded parameters and unrelated hosts");
            Require(OfflineArtwork.PublicCover(MusicSource.Netease, song.CoverUrl + "?token=private") == "" &&
                OfflineArtwork.PublicCover(MusicSource.QQ, song.CoverUrl) == "" &&
                OfflineArtwork.PublicCover(MusicSource.Netease, "file:///c:/example.jpg") == "" &&
                OfflineArtwork.PublicCover(MusicSource.QQ, OfflineArtwork.QqAlbum("demo123")).Length > 0,
                "only public artwork from the correct platform is retained");
            var snapshot = SavedTrackSnapshot.FromPlayback(catalog[0]);
        var restored = JsonSerializer.Deserialize<SavedTrackSnapshot>(JsonSerializer.Serialize(snapshot))!;
        Require(restored.ToPlaybackTrack().OfflineOnly && !restored.ToTrackItem().OfflineOnly &&
            !SavedTrackSnapshot.FromTrack(catalog[0]).OfflineOnly &&
            !SavedTrackSnapshot.FromPlayback(song).ToPlaybackTrack().OfflineOnly,
            "offline playback survives restart, never leaks to playlists or normal selections");
        Require(files.ListOffline(privateOwner).Count == 0 &&
                await files.FindAsync(song, default, privateOwner.Netease) == null, "cache isolated by account");
            var special = await files.SaveAsync(song, asset, true, null, 256, Get, () => true, null, default, privateOwner.Netease);
            Require(cached.Path != special.Path && files.ListOffline(privateOwner).Count == 1 &&
                files.ListOffline(guest).Count == 1 && !special.Path.Contains("private-A"), "private caches do not collide");
            var qqOwner = new OfflineOwners("guest", OfflineOwners.Scope(MusicSource.QQ, "cache-A"));
            other.Id = -321;
            var qqAsset = asset with { Address = new Uri("https://isure.stream.qqmusic.qq.com/M500media1.mp3") };
            var qqSaved = await files.SaveAsync(other, qqAsset, true, null, 256, Get, () => true, null, default, qqOwner.Qq);
            var reopened = new SongFileStore(dir);
            Require(reopened.ListOffline(qqOwner).Any(t => t is { Id: -321, Source: MusicSource.QQ, OfflineOnly: true }) &&
                await reopened.FindAsync(other, default, qqOwner.Qq) == qqSaved.Path &&
                await reopened.FindAsync(other, default, "guest") == null, "signed QQ ids survive restart with account isolation");
            File.Delete(qqSaved.Path);
            files.MeasureCache();
            var meta = Path.ChangeExtension(special.Path, ".ptmeta");
            var detail = File.ReadAllText(meta);
            Require(!detail.Contains("http") && !detail.Contains("private-A") && !detail.Contains(privateOwner.Netease) &&
                !detail.Contains("LocalFilePath"), "never serialize secrets or paths");
            File.WriteAllText(meta, detail.Replace("\"Id\":7", "\"Id\":8"));
            Require(files.ListOffline(privateOwner).Count == 0, "ignore changed identity");
            File.WriteAllText(meta, "{");
            Require(files.ListOffline(privateOwner).Count == 0, "malformed sidecar does not break library");
            File.Delete(special.Path);
            Require(files.MeasureCache().Count == 1 && !File.Exists(meta), "remove orphaned owned metadata");
            song.Fee = 1;
            Require(await files.FindAsync(song, default) == null, "no reuse after changed permission");
            song.Fee = 0;
            string keep = Path.Combine(cacheDir, "my-audio.ptcache");
            File.WriteAllText(keep, "untouched");
            File.SetLastWriteTimeUtc(cached.Path, DateTime.UtcNow.AddDays(-2));
            Require(files.MeasureCache().Count == 1 && await reopened.FindAsync(song, default) == cached.Path &&
                reopened.ListOffline(guest).Count == 1, "old audio remains readable and listed across restart");
            var original = File.ReadAllBytes(cached.Path);
            var stamp = File.GetLastWriteTimeUtc(cached.Path);
            var filler = Path.Combine(cacheDir, "pt1-" + new string('A', 64) + "-" + new string('B', 64) + ".ptcache");
            using (var file = File.Create(filler)) file.SetLength(256L * 1048576 - original.Length);
            foreach (int cap in new[] { 0, 256 })
            {
                try
                {
                    await files.SaveAsync(song, asset, true, null, cap,
                        (_, _) => throw new Exception("full cache fetched audio"), () => true, null, default, privateOwner.Netease);
                    Require(false, "unexpected write beyond limit");
                }
                catch (SongCacheFullException) { }
                Require(files.MeasureCache().Count == 2 && File.ReadAllBytes(cached.Path).SequenceEqual(original) &&
                    File.GetLastWriteTimeUtc(cached.Path) == stamp && File.Exists(filler), "full or disabled preserves originals");
            }
            File.Delete(filler);
            Console.WriteLine("PASS 48h-old public cache, offline listing, full and disabled preserve bytes and write time");
            _ = await Save(true);
            File.WriteAllBytes(cached.Path, new byte[bytes.Length]);
            Require(await files.FindAsync(song, default) == null && !File.Exists(cached.Path), "corruption detection");
            _ = await Save(true);
            Require(files.MeasureCache().Count == 1 && files.ClearCache().Count == 0 && File.Exists(saved.Path) &&
                File.ReadAllText(keep) == "untouched" && File.Exists(occupied), "cache clear preserves user data");
            Require(!Directory.EnumerateFiles(cacheDir, "*.ptmeta").Any(), "no stale metadata after clear");
            Require(SongFileStore.Limit(-1) == 512 && SongFileStore.Limit(1024) == 1024, "limit validation");
            try { files.DownloadFolder(cacheDir); Require(false, "download inside cache"); }
            catch (IOException) { Require(true, "prevent directory overlap"); }
            Console.WriteLine($"PASS {_checks} scopes, time validation, download rights, decoded lengths, file collisions, cache and cancellation");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
