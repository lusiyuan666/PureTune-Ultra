using System.IO;
using System.Net;
using System.Net.Http;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class PlaybackTempFileChecks
{
    private sealed class Interrupted(CancellationTokenSource cancel) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 4096; return true; }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(new byte[1200]);
            cancel.Cancel();
            cancel.Token.ThrowIfCancellationRequested();
        }
    }

    private static void Require(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException("Playback temp files: " + scenario);
    }

    internal static async Task Run()
    {
        var root = Directory.CreateTempSubdirectory("puretune-playback-");
        try
        {
            var misleading = Path.Combine(root.FullName, "stream_notes.txt");
            File.WriteAllText(misleading, "not a buffer");
            var folder = root.CreateSubdirectory("Playback");
            string OldFile(string name)
            {
                var path = Path.Combine(folder.FullName, name);
                File.WriteAllText(path, "test");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
                return path;
            }
            File.SetLastWriteTimeUtc(misleading, DateTime.UtcNow.AddHours(-1));
            var unrelated = OldFile("stream_notes.mp3");
            var orphan = OldFile($"stream_{Guid.NewGuid():N}.mp3");
            var locked = OldFile($"stream_{Guid.NewGuid():N}.ogg");
            using var store = new PlaybackTempFiles(root.FullName);
            using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            using (var cts = new CancellationTokenSource())
            using (var interrupted = new Interrupted(cts))
            {
                try
                {
                    await store.WriteAsync(interrupted, ".mp3", cts.Token);
                    throw new InvalidOperationException("Playback cancellation swallowed");
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
            }
            Require(File.Exists(misleading) && File.Exists(unrelated) && File.Exists(locked) && !File.Exists(orphan),
                "only stale, unlocked buffers in the dedicated folder should be removed");

            using var sink = new MemoryStream();
            using var bounded = new PlaybackTempFiles.LimitedOutput(sink, 8);
            bounded.Write(new byte[3], 0, 3);
            await bounded.WriteAsync(new byte[5]);
            try
            {
                await bounded.WriteAsync(new byte[1]);
                throw new InvalidOperationException("missing actual payload limit");
            }
            catch (InvalidDataException) { Require(sink.Length == 8, "over-limit chunk was written"); }
            using var tiny = new ByteArrayContent(new byte[100]);
            using var truncated = new ByteArrayContent(new byte[2048]);
            truncated.Headers.ContentLength = 8192;
            Require(await store.WriteAsync(tiny, ".ogg", default) == null, "tiny response");
            Require(await store.WriteAsync(truncated, ".flac", default) == null, "short read");
            Require(folder.EnumerateFiles().Count() == 2, "failed writes left partial files");

            var writes = await Task.WhenAll(Enumerable.Range(0, 16).Select(async i =>
            {
                using var body = new ByteArrayContent(new byte[2048 + i]);
                return await store.WriteAsync(body, ".m4a", default);
            }));
            Require(writes.Distinct().Count() == writes.Length &&
                writes.Select((path, i) => path != null && new FileInfo(path).Length == 2048 + i).All(x => x),
                "concurrent writes must be complete and unique");
            store.Release(unrelated);
            store.Release(misleading);
            store.Release(writes[0]);
            Require(!File.Exists(writes[0]) && writes.Skip(1).All(File.Exists), "release affects only one file");
            var cache = new PlaybackBufferCache(store);
            var key = new PlaybackCacheKey(MusicSource.QQ, 101, default, 1);
            PlaybackResolution Buffer(int i) => new(key, writes[i]);
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                try
                {
                    await cache.OpenAsync(Buffer(1), () => true, _ => throw new InvalidOperationException(), cancelled.Token);
                    throw new InvalidOperationException("Cancelled buffer opened");
                }
                catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
                Require(!File.Exists(writes[1]), "post-download cancellation");
            }
            Require(!await cache.OpenAsync(Buffer(2), () => true, _ => Task.FromResult(false), default)
                && !File.Exists(writes[2]), "decoder failure");
            bool valid = true;
            Require(!await cache.OpenAsync(Buffer(3), () => valid, _ => { valid = false; return Task.FromResult(true); }, default)
                && !File.Exists(writes[3]) && cache.Entries.Count == 0, "stale request during open");
            Require(await cache.OpenAsync(Buffer(4), () => true, _ => Task.FromResult(true), default),
                "adopt a completed buffer");
            var alias = key with { Id = 102 };
            cache.Remember(Buffer(4) with { Key = alias });
            cache.Remember(Buffer(5));
            Require(File.Exists(writes[4]), "a second cache entry still uses this path");
            cache.Remove(alias);
            Require(!File.Exists(writes[4]) && File.Exists(writes[5]), "release the last reference only");
            Require(!await cache.OpenAsync(Buffer(5), () => false, _ => throw new InvalidOperationException(), default)
                && File.Exists(writes[5]), "a stale open must not remove the prefetch entry");
            cache.Remove(key);
            Require(!File.Exists(writes[5]), "session invalidation");
            Console.WriteLine("PASS buffer adoption, stale requests, post-download cancellation, decoder failure and shared prefetch");
            store.Dispose();
            Require(!writes.Any(File.Exists) && File.Exists(unrelated) && File.Exists(misleading) && File.Exists(locked),
                "dispose touches only buffers owned by the current instance");
        }
        finally { root.Delete(recursive: true); }
        Console.WriteLine("PASS playback cancellation, truncation, 16 parallel writes, ownership and orphan cleanup");
    }
}
