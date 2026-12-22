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
        string? previewReason = null;
        Require(await api.GetFreeSnapshotAssetAsync(neteaseSong, default,
                    reason => previewReason = reason) == null && previewReason == "平台只返回试听",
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
            await blocked.PruneAsync(1);
            blocked.Clear();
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

    internal static async Task Run()
    {
        await ResolverChecks();
        string root = Path.Combine(Path.GetTempPath(), "PureTune-snapshots-" + Guid.NewGuid().ToString("N"));
        string temp = Path.Combine(root, "temp");
        try
        {
            using var store = new FreeSnapshotStore(root, temp);
            var song = Song(77);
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
            var qqSong = QqListenChecks.Song();
            var qqOwner = FreeSnapshotStore.ScopeOwner(MusicSource.QQ, "account-A");
            Require(!ListenProbe.CanCheck(qqSong) && await store.FindAsync(qqSong, qqOwner, default) == null &&
                store.Materialize(qqSong, qqOwner, default) == null, "QQ is outside the snapshot catalog");
            bool refused = false;
            try { await store.SaveAsync(qqSong, qqOwner, asset, Fetch, () => true, null, default, 2); }
            catch (InvalidDataException) { refused = true; }
            Require(refused && calls == 0, "QQ snapshot rejected before transfer");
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
                    offline[0].Album == song.Album, "offline catalog preserves restricted-track metadata");

            using (var reopened = new FreeSnapshotStore(root, temp))
            {
                Require(await reopened.FindAsync(song, owner, default) != null, "survive restart");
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
            Require((await store.SaveAsync(third, owner, asset, Fetch, () => true, null, default, 1)).Status ==
                    FreeSnapshotSaveStatus.Added && store.Usage.Count == 2,
                "evict only the oldest snapshot to admit a third");
            Require(await store.FindAsync(first, owner, default) == null &&
                    await store.FindAsync(second, owner, default) != null &&
                    await store.FindAsync(third, owner, default) != null && File.ReadAllText(keep) == "keep",
                "LRU isolation from unrelated files");

            string? secondPath = await store.FindAsync(second, owner, default);
            File.SetLastWriteTimeUtc(secondPath!, DateTime.UtcNow.AddDays(-3));
            using (var oldStore = new FreeSnapshotStore(root, temp))
            {
                Require(oldStore.Usage.Count == 2 && oldStore.Materialize(second, owner, default) is { } oldPlayable &&
                        File.Exists(oldPlayable), "no 24-hour expiry or timestamp-based denial");
                if (oldStore.Materialize(second, owner, default) is { } cleanup) File.Delete(cleanup);
            }
            store.Clear();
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
            store.Clear();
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
