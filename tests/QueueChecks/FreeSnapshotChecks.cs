using System.IO;
using System.Net;
using System.Net.Http;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class FreeSnapshotChecks
{
    private static int _checks;

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException("Free snapshot: " + reason);
        ++_checks;
    }

    private static TrackItem Song(long id, string name = "Snapshot Song") => new()
    {
        Source = MusicSource.Netease, Id = id, Name = name, Artists = "Demo Artist",
        Album = "Demo Album", DurationMs = 26122, Fee = 1
    };

    private static byte[] SilentMp3()
    {
        // Same synthetic 128 kbps frames used by SongFileChecks; no real audio or copyrighted fixture.
        var bytes = new byte[417000];
        for (int i = 0; i < bytes.Length; i += 417)
        {
            bytes[i] = 0xff;
            bytes[i + 1] = 0xfb;
            bytes[i + 2] = 0x90;
        }
        return bytes;
    }

    private static Task<HttpResponseMessage> Respond(byte[] content, long? declared = null,
        HttpStatusCode status = HttpStatusCode.OK)
    {
        var body = new ByteArrayContent(content);
        body.Headers.ContentLength = declared ?? content.Length;
        return Task.FromResult(new HttpResponseMessage(status) { Content = body });
    }

    private static async Task ResolverChecks()
    {
        var reply = new NeteaseListeningChecks.Reply { Item = NeteaseListeningChecks.Audio(128002) };
        var policy = new NeteaseAudioUrlPolicy(
            (_, _) => ValueTask.FromResult<IPAddress[]>([IPAddress.Parse("8.8.8.8")]),
            (_, _, _) => throw new InvalidOperationException("offline resolver must not open a socket"));
        using var api = new NeteaseApiClient(reply, audioPolicy: policy);
        api.CurrentUser.UserId = 333;
        api.CurrentUser.MembershipKnown = true;
        api.CurrentUser.VipType = 0;
        var neteaseSong = new TrackItem
        {
            Source = MusicSource.Netease, Id = 71, Fee = 1, DurationMs = 200000
        };
        var neteaseAsset = await api.GetFreeSnapshotAssetAsync(neteaseSong, default);
        Require(neteaseAsset is { Bytes: 3200411, DurationMs: 200000, Extension: ".mp3" } &&
                neteaseAsset.Address.Host == "m7.music.126.net" && neteaseAsset.Address.Scheme == "https",
            "Netease fresh full original resolves for capture");
        reply.Item = NeteaseListeningChecks.Audio(320000, "exhigh");
        Require(await api.GetFreeSnapshotAssetAsync(neteaseSong, default) is
                { Bytes: 3200411, DurationMs: 200000, Extension: ".mp3" },
            "Netease fallback finds a full original when only a higher tier exists");
        reply.Item = NeteaseListeningChecks.Audio(128002, trial: new { start = 0, end = 30 });
        SongAccessIssue? previewReason = null;
        Require(await api.GetFreeSnapshotAssetAsync(neteaseSong, default,
                    reason => previewReason = reason) == null && previewReason == SongAccessIssue.Trial,
            "Netease trial is never offered to the snapshot store");
        reply.Item = NeteaseListeningChecks.Audio(128002);
        api.CurrentUser.VipType = 10;
        Require(await api.GetFreeSnapshotAssetAsync(neteaseSong, default) == null,
            "Netease subscriber is not a free-snapshot source");
        api.CurrentUser.VipType = 0;
        neteaseSong.Fee = 0;
        Require(await api.GetFreeSnapshotAssetAsync(neteaseSong, default) is { Bytes: 3200411 },
            "Netease free track can also be captured when the full original is returned");

    }

    private static async Task CheckUnavailableStorage(string root, string path, string owner,
        TrackItem song, FreeSnapshotAsset asset)
    {
        // Use a copy of the synthetic fixture, never the user's data directory.
        string isolated = Path.Combine(root, "storage-test");
        string temp = Path.Combine(isolated, "temp");
        Directory.CreateDirectory(isolated);
        string key = Path.Combine(isolated, "snapshot.key");
        string saved = Path.Combine(isolated, Path.GetFileName(path));
        File.Copy(path, saved);
        File.Copy(Path.Combine(root, "snapshot.key"), key);
        byte[] expected = File.ReadAllBytes(saved);

        async Task Unavailable(string reason)
        {
            using var blocked = new FreeSnapshotStore(isolated, temp);
            Require(!blocked.IsAvailable && blocked.Usage.Count == 0 &&
                await blocked.FindAsync(song, owner) == null && blocked.Materialize(song, owner, default) == null,
                reason + " disables only the optional store");
            bool refused = false;
            try
            {
                await blocked.SaveAsync(song, owner, asset, (_, _) => throw new InvalidOperationException("transfer"),
                    () => true, null, default, 2);
            }
            catch (IOException) { refused = true; }
            await blocked.PruneAsync(new(owner, "guest"));
            blocked.ClearFor(new(owner, "guest"));
            Require(refused && File.ReadAllBytes(saved).SequenceEqual(expected), reason + " preserves existing files");
        }

        using (File.Open(key, FileMode.Open, FileAccess.Read, FileShare.None))
            await Unavailable("locked key");
        using (var reopened = new FreeSnapshotStore(isolated, temp))
        {
            Require(reopened.IsAvailable && reopened.Materialize(song, owner, default) is { } recovered &&
                File.ReadAllBytes(recovered).SequenceEqual(SilentMp3()), "unlock and restart recovers the same file");
        }
        File.Move(key, key + ".test-backup");
        await Unavailable("missing key");
        Require(!File.Exists(key), "never generate a replacement next to existing snapshots");
        var damaged = "invalid-test-file"u8.ToArray();
        File.WriteAllBytes(key, damaged);
        await Unavailable("unreadable key");
        Require(File.ReadAllBytes(key).SequenceEqual(damaged), "never overwrite an unreadable key");
        using var invalid = new FreeSnapshotStore(saved, temp);
        Require(!invalid.IsAvailable, "an invalid cache directory must not block startup");
    }

    private static async Task VerifyQqSnapshot(string root, string temp)
    {
        var api = new QqListenChecks.Api { Code = 0 };
        using var client = QqListenChecks.Client(api);
        var track = QqListenChecks.Song();
        track.DurationMs = 52245;
        var data = new QqListenChecks.Cdn { Content = QqListenChecks.Movie(52) };
        using var cdn = new HttpClient(data);
        QqListenProbe Probe() => new(client, track, cdn);
        var owner = Probe().CacheOwner;
        Require(owner == FreeSnapshotStore.ScopeOwner(MusicSource.QQ, client.AccountId),
            "QQ snapshots share the stable account-scoped snapshot owner");
        var audio = SilentMp3().Concat(SilentMp3()).ToArray();
        int downloads = 0;
        Task<HttpResponseMessage> Fetch(Uri uri, CancellationToken _)
        {
            downloads++;
            Require(uri.Scheme == "https", "QQ buffer only accepts validated HTTPS media");
            return Respond(audio);
        }

        using (var shared = new FreeSnapshotStore(root, temp))
        {
            var result = await Probe().BufferAsync(shared, 16, () => true, default, Fetch);
            Require(result?.Status == FreeSnapshotSaveStatus.Added && shared.Usage.Count == 1,
                "store licensed QQ audio in the shared snapshot store");
            var path = await shared.FindAsync(track, owner, default);
            Require(path != null && !File.ReadAllBytes(path).AsSpan().StartsWith(audio.AsSpan(0, 256)),
                "no raw media in the persistent QQ snapshot");
            Require((await Probe().BufferAsync(shared, 16, () => true, default, Fetch))?.Status ==
                FreeSnapshotSaveStatus.Existing && downloads == 1, "same track and owner use one file");
            Require(shared.ListOffline(new OfflineOwners("guest", owner)).Any(t =>
                    t.Source == MusicSource.QQ && t.OfflineOnly && t.ExternalId == track.ExternalId),
                "QQ snapshots appear in the same offline list as NetEase");

            string? playable = shared.Materialize(track, owner, default);
            try
            {
                Require(playable != null && File.ReadAllBytes(playable).SequenceEqual(audio),
                    "QQ snapshot materializes from local storage");
            }
            finally { if (playable != null) File.Delete(playable); }

            // Once captured, playback is purely local: an expired QQ grant, preview,
            // network failure or account session change must not invalidate the snapshot.
            api.Code = 104003;
            data.Content = QqListenChecks.Movie(30);
            string? expired = shared.Materialize(track, owner, default);
            try
            {
                Require(expired != null && File.ReadAllBytes(expired).SequenceEqual(audio),
                    "expired QQ entitlement still plays the saved snapshot");
            }
            finally { if (expired != null) File.Delete(expired); }
            data.Content = QqListenChecks.Movie(52);
            api.Code = 0;
        }
        using (var reopened = new FreeSnapshotStore(root, temp))
        {
            api.Code = 104003;
            string? offline = reopened.Materialize(track, owner, default);
            try
            {
                Require(offline != null && File.ReadAllBytes(offline).SequenceEqual(audio) &&
                        reopened.ListOffline(new OfflineOwners("guest", owner)).Any(t => t.Source == MusicSource.QQ),
                    "QQ snapshot survives restart and remains playable offline after entitlement expiry");
            }
            finally { if (offline != null) File.Delete(offline); }
            api.Code = 0;
            Require(await reopened.FindAsync(track, FreeSnapshotStore.ScopeOwner(MusicSource.QQ, "other"), default) == null &&
                    reopened.ListOffline(new OfflineOwners("guest", FreeSnapshotStore.ScopeOwner(MusicSource.QQ, "other"))).Count == 0,
                "other QQ account cannot read the snapshot");
            var qqOnly = new OfflineOwners("guest", owner);
            Require(reopened.HasOfflineBadge(track, qqOnly) &&
                !reopened.HasOfflineBadge(track, new(owner, "guest")), "QQ badge owner after restart");
            Require(reopened.UsageFor(qqOnly).Count == 1 &&
                reopened.UsageFor(new(owner, "guest")).Count == 0, "QQ counts are scoped to platform and owner");
            Require(reopened.ClearFor(new(owner, "guest")) == 0 && reopened.Usage.Count == 1,
                "a Netease-only clear leaves QQ intact");
            Require(reopened.ClearFor(qqOnly) == 0, "QQ own clear succeeds");
            Require(reopened.Usage.Count == 0 && downloads == 1, "clear shared snapshot catalog after test");
        }
    }

    private static async Task VerifyReasons()
    {
        var qq = new QqListenChecks.Api();
        using var client = QqListenChecks.Client(qq);
        var song = QqListenChecks.Song();
        song.DurationMs = 52245;
        async Task<SongAccessIssue> QqReason()
        {
            SongAccessIssue? issue = null;
            var result = await client.GetFreeSnapshotAssetAsync(song, () => true, default,
                unavailable: why => issue = why);
            Require(result == null && issue != null, "denial never produces an asset");
            return issue!;
        }
        var denied = await QqReason();
        Require(denied.Title == "未授权" && denied.Detail.Contains("104003"), "generic denial is not a takedown");
        qq.Code = -1314;
        Require((await QqReason()).Title == "版权受限", "rights limitation");
        qq.Code = 104003;
        qq.Reason = "该歌曲已下架，sensitive text";
        var removed = await QqReason();
        Require(removed.Title == "已下架" && !removed.Detail.Contains("sensitive"), "explicit status, no raw text");
        qq.Reason = "可能已下架或会员限制";
        Require((await QqReason()).Title == "未授权", "uncertain response is not proof");
        qq.Reason = "需单独购买";
        Require((await QqReason()).Title == "需另购", "explicit purchase");
        qq.WrongSong = true;
        Require((await QqReason()).Title != "需另购", "ignore other song");
        qq.WrongSong = false;
        qq.Detail = new { mid = song.ExternalId, action = new { msg = "因版权原因暂不可播放" } };
        Require(await client.ReadCatalogueIssueAsync(song.ExternalId, default) == SongAccessIssue.Rights,
            "catalogue action evidence");
        qq.Detail = new { mid = "other", reason = "歌曲已下架" };
        Require(await client.ReadCatalogueIssueAsync(song.ExternalId, default) == null, "unrelated catalogue record");
        qq.Detail = new { mid = song.ExternalId, pay = new { pay_play = 1, price_album = 200 } };
        Require((await client.ReadCatalogueIssueAsync(song.ExternalId, default))?.Title == "有付费选项",
            "a price alone does not prove an extra charge");
        var reply = new NeteaseListeningChecks.Reply();
        using var api = new NeteaseApiClient(reply);
        api.CurrentUser.UserId = 333;
        api.CurrentUser.MembershipKnown = true;
        api.CurrentUser.VipType = 0;
        var ne = Song(71);
        ne.DurationMs = 200000;
        async Task<SongAccessIssue> Why(object value)
        {
            reply.Item = value;
            SongAccessIssue? issue = null;
            var result = await api.GetFreeSnapshotAssetAsync(ne, default, why => issue = why);
            Require(result == null && issue != null, "no Netease URL");
            return issue!;
        }
        Require((await Why(new { id = 71, code = 404 })).Title == "未获音源", "404 is ambiguous");
        Require((await Why(new { id = 71, code = 404, msg = "该歌曲已下架" })).Title == "已下架",
            "matched message survives bitrate fallbacks");
        Require((await Why(new { id = 72, code = 404, msg = "该歌曲已下架" })).Title == "原因未明",
            "ignore wrong song id");
        Require((await Why(new { id = 71, code = 200, fee = 4 })).Title == "付费专辑",
            "paid album, no assumption about purchase state");
        Require((await Why(new { id = 71, code = 200, fee = 1 })).Title == "原因未明",
            "VIP flag alone is not a purchase requirement");
        Require((await Why(new { id = 71, code = 403, message = "您所在的地区暂时无法使用" })).Title == "地区受限",
            "territory");
        var resolution = await api.ResolveTrackUrlAsync(ne, AudioQuality.Standard, true, default);
        Require(resolution.Url == null && resolution.Issue?.Title == "地区受限", "playback preserves the same reason");
        var metadata = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            songs = new[] { new { id = 72, fee = 4 } }, privileges = new[] { new { id = 71, st = -1 } }
        });
        Require(NeteaseApiClient.CatalogueIssue(metadata, 71)?.Title == "暂不可播", "gray does not mean deleted");
        Console.WriteLine("PASS per-song playback, catalogue and cache reasons for both providers");
    }

    private static async Task SeparateProviders(string root, string temp)
    {
        using var store = new FreeSnapshotStore(root, temp);
        var ne = MusicSource.Netease;
        var qq = MusicSource.QQ;
        string first = FreeSnapshotStore.ScopeOwner(ne, "first");
        string second = FreeSnapshotStore.ScopeOwner(ne, "second");
        string qOwner = FreeSnapshotStore.ScopeOwner(qq, "first");
        var neScope = OfflineOwners.Only(ne, first);
        var neOther = OfflineOwners.Only(ne, second);
        var qqScope = OfflineOwners.Only(qq, qOwner);
        var qqSong = QqListenChecks.Song();
        qqSong.DurationMs = 52245;
        var audio = SilentMp3().Concat(SilentMp3()).ToArray();
        var asset = new FreeSnapshotAsset(new Uri("https://example.invalid/test.mp3"), ".mp3", audio.Length, 52245);
        async Task Add(TrackItem item, string owner, int mb, FreeSnapshotSaveStatus expected = FreeSnapshotSaveStatus.Added)
        {
            item.DurationMs = 52245;
            var saved = await store.SaveAsync(item, owner, asset, (_, _) => Respond(audio),
                () => true, null, default, mb);
            Require(saved.Status == expected, "separate provider save / capacity");
        }
        await Add(qqSong, qOwner, 1);
        await Add(Song(121), second, 1);
        await Add(Song(121), first, 1);
        await Add(Song(122), first, 1, FreeSnapshotSaveStatus.Full);
        Require(store.Usage.Count == 3 && store.Usage.Bytes == audio.Length * 3L &&
            store.UsageFor(neScope).Count == 1 && store.UsageFor(qqScope).Count == 1 &&
            store.UsageFor(neOther).Count == 1, "per-provider and per-account quota");
        Require(store.ListOffline(neScope).Single().Id == 121 && store.ListOffline(qqScope).Single().Source == qq,
            "filtered list never mixes accounts");
        await Add(Song(123), first, 4);
        await Add(Song(124), first, 1, FreeSnapshotSaveStatus.Full);
        Require((await store.PruneAsync(neScope)).Count == 2 && store.UsageFor(qqScope).Count == 1 &&
            store.UsageFor(neOther).Count == 1, "lowering a single limit preserves existing snapshots");
        store.FlushIndex();
        using var reopened = new FreeSnapshotStore(root, temp);
        Require(reopened.UsageFor(new(first, qOwner)).Bytes == 3L * audio.Length &&
            reopened.UsageFor(qqScope).Count == 1 && reopened.HeadersRead == 0, "scoped totals after reopening");
        var history = reopened.OtherAccountUsage(ne, first);
        Require(history.Length == 1 && history[0].Owner == second && history[0].Usage == reopened.UsageFor(neOther) &&
            reopened.OtherAccountUsage(qq, qOwner).Length == 0 && reopened.OtherAccountUsage(qq, "guest").Length == 0 &&
            reopened.OtherAccountUsage(ne, "guest").Length == 0, "storage summaries are scoped and exclude current user");
        var third = FreeSnapshotStore.ScopeOwner(ne, "third");
        var past = reopened.OtherAccountUsage(ne, third);
        Require(past.Length == 2 && past.Select(row => row.Owner).ToHashSet().SetEquals([first, second]) &&
            past.All(row => row.Usage.Count == (row.Owner == first ? 2 : 1) && row.Usage.Bytes == audio.Length * row.Usage.Count) &&
            reopened.HeadersRead == 0, "separate historical storage totals without rescanning songs");
        Require(reopened.ClearFor(qqScope) == 0 && reopened.UsageFor(neScope).Count == 2 &&
            reopened.UsageFor(neOther).Count == 1 && reopened.UsageFor(qqScope).Count == 0, "only QQ clear");
        Require(reopened.ClearFor(neScope) == 0 && reopened.UsageFor(neOther).Count == 1,
            "only current Netease clear");
        Require(reopened.OtherAccountUsage(ne, third) is [{ Owner: var remaining }] && remaining == second &&
            reopened.OtherAccountUsage(qq, first).Length == 0, "historical storage reflects only surviving local files");
        var legacy = new AppSettings
        {
            FreeSnapshotAuto = true, FreeSnapshotLimitMb = 5120,
            QqAutoOfflineCache = true, NeteaseAutoOfflineCache = true, QqSnapshotAuto = true
        };
        Require(legacy.CacheChoice(first) == null && legacy.CacheChoice(second) == null &&
            legacy.SnapshotLimit(ne) == 5120 && legacy.SnapshotLimit(qq) == 5120, "old defaults never authorize caching");
        legacy.AutoCacheChoices[first] = new AutoCacheChoice(Playback: true);
        legacy.AutoCacheChoices[second] = new AutoCacheChoice(Deferred: true);
        legacy.NeteaseSnapshotMb = 1024;
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
            System.Text.Json.JsonSerializer.Serialize(legacy))!;
        Require(reloaded.CacheChoice(first) is { Playback: true, Snapshots: false } &&
            reloaded.CacheChoice(second) is { Playback: false, Snapshots: false, Deferred: true } &&
            reloaded.CacheChoice(third) == null && reloaded.CacheChoice(qOwner) == null &&
            reloaded.CacheChoice("guest") == null &&
            reloaded.SnapshotLimit(ne) == 1024 && reloaded.SnapshotLimit(qq) == 5120,
            "cache consent survives restart and never crosses accounts");
        Console.WriteLine("PASS platform-scoped usage, limits, retention, catalogue, clear, legacy settings and restart");
    }

    private static async Task VerifyIndex(string root, string temp)
    {
        var owner = FreeSnapshotStore.ScopeOwner(MusicSource.Netease, "synthetic-A");
        var current = new OfflineOwners(owner, "guest");
        var other = new OfflineOwners(FreeSnapshotStore.ScopeOwner(MusicSource.Netease, "synthetic-B"), "guest");
        var audio = SilentMp3().Concat(SilentMp3()).ToArray();
        var asset = new FreeSnapshotAsset(new Uri("https://example.invalid/test.mp3"), ".mp3", audio.Length, 52245);
        var songs = Enumerable.Range(1, 12).Select(id =>
        {
            var song = Song(id);
            song.DurationMs = 52245;
            return song;
        }).ToList();
        string path;
        var transfers = new CacheTransfers();
        using (var store = new FreeSnapshotStore(root, temp))
        {
            int changes = 0;
            store.IndexChanged += () => Interlocked.Increment(ref changes);
            await transfers.RunAsync(songs, false, async (song, ct) =>
            {
                var result = await store.SaveAsync(song, owner, asset, async (_, token) =>
                {
                    if (store.HasOfflineBadge(song, current)) throw new InvalidOperationException("premature badge");
                    await Task.Delay(40, token);
                    return await Respond(audio);
                }, () => true, null, ct, 16, pruneAfterSave: false, transfers: transfers);
                if (result.Status != FreeSnapshotSaveStatus.Added) throw new InvalidOperationException("parallel save");
            }, default);
            Require(store.Usage.Count == songs.Count && store.Usage.Bytes == (long)audio.Length * songs.Count && changes == songs.Count &&
                transfers.ReserveDisk(0) == 0, "each publish notifies once and releases its reservation");
            Require(songs.All(s => store.HasOfflineBadge(s, current)) &&
                !songs.Any(s => store.HasOfflineBadge(s, other)) &&
                !songs.Any(s => store.HasOfflineBadge(s, new("guest", "guest"))), "badge scope");
            path = (await store.FindAsync(songs[0], owner))!;
            store.FlushIndex();
        }
        var index = Path.Combine(root, FreeSnapshotStore.IndexName);
        Require(File.Exists(index) && !System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(index)).Contains(owner),
            "index protected");
        using (var warm = new FreeSnapshotStore(root, temp, backgroundIndex: true))
        {
            await warm.Ready;
            Require(warm.HeadersRead == 0 && warm.Usage.Count == songs.Count, "warm start uses cached headers");
            var recovered = warm.ListOffline(current).Single(t => t.Id == songs[1].Id);
            recovered.CoverUrl = "https://p3.music.126.net/Demo==/album.jpg";
            warm.RememberArtwork([recovered], other);
            Require(warm.KnownArtwork(recovered, owner) == "", "foreign catalog cannot annotate this entry");
            warm.RememberArtwork([recovered], current);
            using (var again = new FreeSnapshotStore(root, temp))
            {
                Require(again.KnownArtwork(recovered, owner) == recovered.CoverUrl &&
                    again.KnownArtwork(recovered, other.Netease) == "" &&
                    again.ListOffline(current).Single(t => t.Id == recovered.Id).CoverUrl == recovered.CoverUrl,
                    "recovered cover persists without a subsequent save and stays account-scoped");
            }
            var hits = Enumerable.Range(0, 1000).Select(i => songs[i % songs.Count]).ToList();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var missing = warm.Missing(hits, owner, default);
            clock.Stop();
            Require(missing.Count == 0 && warm.Missing(songs, other.Netease, default).Count == songs.Count,
                "account isolated bulk lookup");
            Console.WriteLine($"PASS warm index: {songs.Count} files, {warm.HeadersRead} header reads, 1000 hit lookups {clock.Elapsed.TotalMilliseconds:F2}ms");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
        }
        using (var changed = new FreeSnapshotStore(root, temp))
            Require(changed.HeadersRead == 1 && changed.Usage.Count == songs.Count, "single changed header");
        File.Delete(path);
        using (var deleted = new FreeSnapshotStore(root, temp))
            Require(deleted.HeadersRead == 0 && !deleted.HasOfflineBadge(songs[0], current) &&
                deleted.Missing(songs, owner, default).SequenceEqual(songs.Take(1)), "missing file after restart");
        File.WriteAllBytes(index, [1, 2, 3]);
        using var rebuilt = new FreeSnapshotStore(root, temp);
        Require(rebuilt.HeadersRead == songs.Count - 1 && rebuilt.HasOfflineBadge(songs[1], current),
            "broken index restores from intact files");
        string bad = (await rebuilt.FindAsync(songs[1], owner))!;
        using (var stream = File.OpenWrite(bad)) stream.SetLength(8);
        Require(rebuilt.Materialize(songs[1], owner) == null && !rebuilt.HasOfflineBadge(songs[1], current),
            "bad audio never plays and loses its badge");
        rebuilt.WatchFiles();
        File.Delete((await rebuilt.FindAsync(songs[2], owner))!);
        for (int i = 0; i < 150 && rebuilt.HasOfflineBadge(songs[2], current); i++) await Task.Delay(20);
        Require(!rebuilt.HasOfflineBadge(songs[2], current), "external deletion clears a visible badge");
        Require(rebuilt.ClearFor(current) == 0 && rebuilt.Usage.Bytes == 0 && !songs.Any(s => rebuilt.HasOfflineBadge(s, current)),
            "clear removes badges");
    }

    internal static async Task Run()
    {
        await ResolverChecks();
        await VerifyReasons();
        string root = Path.Combine(Path.GetTempPath(), "PureTune-snapshots-" + Guid.NewGuid().ToString("N"));
        string temp = Path.Combine(root, "temp");
        try
        {
            await VerifyQqSnapshot(root, temp);
            await VerifyIndex(Path.Combine(root, "index-checks"), temp);
            await SeparateProviders(Path.Combine(root, "separate"), temp);
            using var store = new FreeSnapshotStore(root, temp);
            var song = Song(77);
            song.CoverUrl = "https://p4.music.126.net/demo/77.jpg";
            string owner = FreeSnapshotStore.ScopeOwner(MusicSource.Netease, "account-A");
            string otherOwner = FreeSnapshotStore.ScopeOwner(MusicSource.Netease, "account-B");
            byte[] audio = SilentMp3();
            var asset = new FreeSnapshotAsset(new Uri("https://m7.music.126.net/demo.mp3"), ".mp3",
                audio.Length, song.DurationMs);
            int calls = 0;
            Task<HttpResponseMessage> Fetch(Uri _, CancellationToken __)
            {
                ++calls;
                return Respond(audio);
            }
            var progress = new List<int>();
            var saved = await store.SaveAsync(song, owner, asset, Fetch, () => true,
                new SyncProgress(progress), default, 2, pruneAfterSave: false);
            Require(saved.Status == FreeSnapshotSaveStatus.Added && saved.Bytes == audio.Length && calls == 1,
                "save an authenticated complete original");
            Require(progress.Count > 0 && progress[^1] == 100, "report completion progress");
            string? snapshotPath = await store.FindAsync(song, owner, default);
            Require(snapshotPath != null && File.Exists(snapshotPath), "index the snapshot");
            await CheckUnavailableStorage(root, snapshotPath!, owner, song, asset);
            byte[] cipher = File.ReadAllBytes(snapshotPath!);
            Require(cipher.Length > audio.Length && cipher.AsSpan(0, 8).SequenceEqual("PTSNAP01"u8) &&
                    !cipher.AsSpan(0, audio.Length).SequenceEqual(audio), "no plaintext audio in snapshot directory");
            Require((await store.SaveAsync(song, owner, asset, Fetch, () => true, null, default, 2)).Status ==
                    FreeSnapshotSaveStatus.Existing && calls == 1, "reuse an existing snapshot without a request");
            Require(await store.FindAsync(song, otherOwner, default) == null &&
                    store.ListOffline(new(otherOwner, "guest")).Count == 0, "account isolation on lookup");
            var offline = store.ListOffline(new(owner, "guest"));
            Require(offline.Count == 1 && offline[0] is { OfflineOnly: true, Source: MusicSource.Netease, Id: 77, Fee: 1 } &&
                    offline[0].Name == song.Name && offline[0].Artists == song.Artists &&
                    offline[0].Album == song.Album && offline[0].CoverUrl == song.CoverUrl,
                "offline catalog preserves restricted-track metadata");
            store.FlushIndex();

            using (var reopened = new FreeSnapshotStore(root, temp))
            {
                Require(await reopened.FindAsync(song, owner, default) != null, "survive restart");
                Require(reopened.ListOffline(new(owner, "guest")).Single(t => t.Id == 77).CoverUrl == song.CoverUrl,
                    "protected index restores cover after restart");
                string? materialized = reopened.Materialize(song, owner, default);
                try
                {
                    Require(materialized != null && File.Exists(materialized) &&
                            Path.GetDirectoryName(materialized) == Path.GetFullPath(temp) &&
                            materialized.EndsWith(".mp3", StringComparison.Ordinal) &&
                            File.ReadAllBytes(materialized).SequenceEqual(audio),
                        "authenticated materialization into a playable temp file");
                }
                finally { if (materialized != null) File.Delete(materialized); }
            }

            // A changed tag or ciphertext must fail closed and remove the unusable snapshot.
            byte[] tampered = File.ReadAllBytes(snapshotPath!);
            tampered[^20] ^= 0x5a;
            File.WriteAllBytes(snapshotPath!, tampered);
            using (var damaged = new FreeSnapshotStore(root, temp))
            {
                Require(damaged.Materialize(song, owner, default) == null, "reject tampered audio");
                Require(await damaged.FindAsync(song, owner, default) == null && !File.Exists(snapshotPath),
                    "discard a corrupt snapshot instead of playing noise");
            }

            int beforeBad = calls;
            var badSong = Song(78);
            async Task Invalid(string reason, byte[] body, long? declared, CancellationToken token = default,
                Func<bool>? current = null, FreeSnapshotAsset? badAsset = null, HttpStatusCode status = HttpStatusCode.OK)
            {
                try
                {
                    await store.SaveAsync(badSong, owner, badAsset ?? asset, (_, _) => Respond(body, declared, status),
                        current ?? (() => true), null, token, 2);
                    Require(false, reason);
                }
                catch (Exception ex) when (ex is InvalidDataException or OperationCanceledException)
                {
                    Require(!Directory.EnumerateFiles(root, "*.ptpart", SearchOption.AllDirectories).Any(), reason);
                }
            }
            await Invalid("reject mismatched duration before download", audio, audio.Length,
                badAsset: asset with { DurationMs = 30000 });
            Require(calls == beforeBad, "no request for a mismatched duration");
            await Invalid("reject truncated transfer", audio[..16000], audio.Length);
            await Invalid("reject extra bytes", [.. audio, 0], audio.Length);
            await Invalid("reject non-audio bytes", new byte[audio.Length], audio.Length);
            await Invalid("reject partial response", audio, audio.Length, status: HttpStatusCode.PartialContent);
            await Invalid("reject expired session before save", audio, audio.Length, current: () => false);
            await Invalid("reject cancellation", audio, audio.Length, token: new CancellationToken(true));
            Require(await store.FindAsync(badSong, owner, default) == null, "failed transfers never publish");

            var first = Song(81, "First");
            var second = Song(82, "Second");
            var third = Song(83, "Third");
            var keep = Path.Combine(root, "unrelated.txt");
            File.WriteAllText(keep, "keep");
            Require((await store.SaveAsync(first, owner, asset, Fetch, () => true, null, default, 1)).Status ==
                    FreeSnapshotSaveStatus.Added, "first fits one-megabyte budget");
            Require((await store.SaveAsync(second, owner, asset, Fetch, () => true, null, default, 1)).Status ==
                    FreeSnapshotSaveStatus.Added, "second fits one-megabyte budget");
            Require((await store.SaveAsync(third, owner, asset, (_, _) => throw new Exception("full cache fetched audio"),
            () => true, null, default, 1)).Status == FreeSnapshotSaveStatus.Full && store.Usage.Count == 2,
            "quota rejects a third snapshot before download");
        Require(await store.FindAsync(first, owner, default) != null &&
            await store.FindAsync(second, owner, default) != null &&
            await store.FindAsync(third, owner, default) == null && File.ReadAllText(keep) == "keep",
            "both original snapshots survive and unrelated files are untouched");

        string? secondPath = await store.FindAsync(second, owner, default);
            File.SetLastWriteTimeUtc(secondPath!, DateTime.UtcNow.AddDays(-3));
            using (var oldStore = new FreeSnapshotStore(root, temp))
            {
                Require(oldStore.Usage.Count == 2 && oldStore.Materialize(second, owner, default) is { } oldPlayable &&
                        File.Exists(oldPlayable), "no 24-hour expiry or timestamp-based denial");
                if (oldStore.Materialize(second, owner, default) is { } cleanup) File.Delete(cleanup);
            }
            store.ClearFor(new(owner, "guest"));
            Require(store.Usage.Count == 0 && !Directory.EnumerateFiles(root, "ptfree-*").Any() &&
                    File.Exists(keep), "explicit clear removes only owned snapshots");
            var freeSong = Song(79, "Free Song");
            freeSong.Fee = 0;
            var freeSaved = await store.SaveAsync(freeSong, owner, asset, Fetch, () => true, null, default, 2);
            Require(freeSaved.Status == FreeSnapshotSaveStatus.Added &&
                    store.ListOffline(new(owner, "guest")).Any(t => t.Id == 79 && t.Fee == 0),
                "free online tracks can enter the same offline snapshot store");
            var driftSong = Song(80, "Metadata Drift");
            driftSong.DurationMs = 30000;
            var driftSaved = await store.SaveAsync(driftSong, owner, asset, Fetch, () => true, null, default, 2);
            Require(driftSaved.Status == FreeSnapshotSaveStatus.Added &&
                    store.ListOffline(new(owner, "guest")).Any(t => t.Id == 80),
                "media-declared full duration validates a track with stale catalogue duration");
            var current = new OfflineOwners(owner, "guest");
            var other = new OfflineOwners(otherOwner, "guest");
            Require((await store.SaveAsync(freeSong, otherOwner, asset, Fetch, () => true, null, default, 16)).Status ==
                FreeSnapshotSaveStatus.Added, "same song stored separately for second account");
            string unrelated = Path.Combine(root, "ptfree-unrecognised.part");
            File.WriteAllText(unrelated, "keep");
            Require(store.UsageFor(current).Count == 2 && store.UsageFor(other).Count == 1 &&
                store.UsageFor(other).Bytes == audio.Length && store.UsageFor(default).Count == 0,
                "only the selected account contributes to cache usage");
            Require(store.ClearFor(new("guest", "guest")) == 0 && store.Usage.Count == 3,
                "logged-out clear never affects signed-in caches");
            string locked = (await store.FindAsync(freeSong, owner, default))!;
            using (var held = File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
                Require(store.ClearFor(current) == 1 && store.UsageFor(current).Count == 1,
                    "a locked file is reported and remains indexed for retry");
            Require(store.ClearFor(current) == 0 && store.ClearFor(current) == 0 &&
                store.UsageFor(current).Count == 0 && store.Usage.Count == 1 &&
                await store.FindAsync(freeSong, otherOwner, default) != null && File.ReadAllText(unrelated) == "keep",
                "retry and repeated clear spare another account and unrecognised files");
            store.ClearFor(other);
            Console.WriteLine($"PASS {_checks} free snapshots, encryption at rest, tamper rejection, quota and policy checks");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private sealed class SyncProgress(List<int> values) : IProgress<int>
    {
        public void Report(int value) => values.Add(value);
    }
}
