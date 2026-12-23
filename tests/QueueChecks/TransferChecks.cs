using System.Diagnostics;
using System.IO;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class TransferChecks
{
    internal static async Task Run()
    {
        static void Require(bool good, string reason)
        {
            if (!good) throw new InvalidOperationException("Concurrent cache: " + reason);
        }
        static TrackItem[] Songs(MusicSource source) => Enumerable.Range(1, 12)
            .Select(i => new TrackItem { Source = source, Id = i, Name = "Demo", DurationMs = 54000 }).ToArray();
        var qq = Songs(MusicSource.QQ);
        var ne = Songs(MusicSource.Netease);
        var cold = new CacheTransfers(0);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int dispatchedCold = 0;
        var firstBatch = cold.RunAsync(ne.Concat(qq).ToArray(), false, (_, ct) =>
        {
            Interlocked.Increment(ref dispatchedCold);
            return gate.Task.WaitAsync(ct);
        }, default);
        Require(dispatchedCold == 4, "protect first transfer with the previous combined limit");
        gate.SetResult();
        await firstBatch.WaitAsync(TimeSpan.FromSeconds(3));
        Require(dispatchedCold == 24, "cold limit does not lose pending songs");
        var transfers = new CacheTransfers(0);
        var sync = new object();
        int active = 0, peak = 0, maxProvider = 0, complete = 0;
        var running = new Dictionary<MusicSource, int>();
        async Task Wait(TrackItem song, CancellationToken ct)
        {
            lock (sync)
            {
                peak = Math.Max(peak, ++active);
                int count = running.GetValueOrDefault(song.Source) + 1;
                running[song.Source] = count;
                maxProvider = Math.Max(maxProvider, count);
            }
            try { await Task.Delay(60, ct); }
            finally
            {
                lock (sync) { active--; running[song.Source]--; complete++; }
            }
        }
        var clock = Stopwatch.StartNew();
        foreach (var track in ne) await Wait(track, default);
        long serial = clock.ElapsedMilliseconds;
        peak = maxProvider = complete = 0;
        clock.Restart();
        await transfers.RunAsync(ne, false, Wait, default);
        long parallel = clock.ElapsedMilliseconds;
        Require(peak == 4 && complete == 12, "manual four per source");
        peak = maxProvider = complete = 0;
        await Task.WhenAll(transfers.RunAsync(qq, false, Wait, default),
            transfers.RunAsync(ne, false, Wait, default), transfers.RunAsync(qq, true, Wait, default));
        Require(peak == 8 && maxProvider == 4 && complete == 36, "combined limit and provider isolation");
        peak = maxProvider = complete = 0;
        await Task.WhenAll(transfers.RunAsync(qq, true, Wait, default), transfers.RunAsync(ne, true, Wait, default));
        Require(peak == 4 && complete == 24, "automatic limit across sources");

        using var cts = new CancellationTokenSource();
        int started = 0;
        var pending = transfers.RunAsync(ne, false, (_, ct) =>
        {
            Interlocked.Increment(ref started);
            return Task.Delay(Timeout.Infinite, ct);
        }, cts.Token);
        Require(started == 4, "only four requests started");
        cts.Cancel();
        try { await pending; Require(false, "cancel expected"); }
        catch (OperationCanceledException) { Require(started == 4, "cancel stops new work"); }

        var batch = new SongCacheBatch(ne.Concat(ne));
        await batch.ProcessAsync(async (song, ct) =>
        {
            await Task.Delay(8, ct);
            if (song.Id == 2) throw new IOException();
            if (song.Id == 3) throw new TaskCanceledException();
            return SongCacheResult.Added;
        }, null, default, transfers).WaitAsync(TimeSpan.FromSeconds(5));
        Require(batch is { Completed: 12, Failed: 2, Added: 10, PlayableMs: 540000 }, "partial failures and duplicate IDs");

        Require(CacheLimits.For("Custom", 32, 16, 32) == new CacheLimits(16, 16, 16), "clamp sublimits");
        Require(CacheLimits.For("Custom", 1024, 0, -1) == new CacheLimits(4, 8, 4), "bad persisted values");
        Require(CacheLimits.For("Adaptive", 1, 1, 1, 12) == new CacheLimits(6, 12, 6), "adaptive ceiling");
        Require(CacheLimits.For("Eco", 32, 32, 32) == new CacheLimits(2, 3, 1), "eco");
        Require(CacheLimits.For("Standard", 32, 32, 32) == new CacheLimits(4, 6, 2), "standard");
        Require(CacheLimits.For("Fast", 1, 1, 1) == new CacheLimits(6, 12, 6), "fast");
        var tuner = new CacheTuner();
        tuner.Sample(50, false, true);
        tuner.Sample(50, false, true);
        Require(tuner.Target == 9, "stable increase");
        tuner.Sample(51, false, true);
        tuner.Sample(51, false, true);
        Require(tuner.Target == 8, "no meaningful gain");
        tuner.Sample(51, true, true);
        Require(tuner.Target == 6, "playback pressure");
        var heavy = ne.Concat(ne).Concat(ne).ToArray();
        foreach (var limit in new[] {16, 32})
        {
            transfers.Configure("Custom", limit, limit, limit);
            peak = maxProvider = complete = 0;
            await transfers.RunAsync(heavy, false, Wait, default).WaitAsync(TimeSpan.FromSeconds(5));
            Require(peak == limit && complete == 36, "high concurrency " + limit);
        }
        transfers.Gaming = () => true;
        peak = maxProvider = complete = 0;
        await transfers.RunAsync(ne, true, Wait, default);
        Require(peak == 2 && complete == 12, "game limit");
        transfers.Gaming = () => false;
        var paused = new CacheRun();
        paused.SetPaused(true);
        var blocked = transfers.RunAsync(ne, true, Wait, default, paused);
        await Task.Delay(30);
        Require(complete == 12 && active == 0, "paused");
        paused.SetPaused(false);
        transfers.Wake();
        await blocked.WaitAsync(TimeSpan.FromSeconds(3));
        Require(complete == 24 && peak == 12, "resume and game restore");
        var race = new CacheTransfers(0);
        var pausedRun = new CacheRun();
        pausedRun.SetPaused(true);
        int resumed = 0;
        race.Buffering = () =>
        {
            if (pausedRun.Paused)
            {
                pausedRun.SetPaused(false);
                race.Wake();
            }
            return false;
        };
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            await race.RunAsync([ne[0]], false, (_, _) => { resumed++; return Task.CompletedTask; },
                timeout.Token, pausedRun);
        Require(resumed == 1, "resume while deciding whether to wait cannot strand a transfer");

        int ticks = 0;
        var paced = new CacheTransfers(120);
        paced.Configure("Custom", 1, 1, 1);
        var probe = paced.RunAsync(ne.Take(2).ToArray(), false,
            (_, _) => { Interlocked.Increment(ref ticks); return Task.CompletedTask; }, default);
        int observed = 0;
        await paced.RunAsync(qq.Take(1).ToArray(), false,
            (_, _) => { observed = ticks; return Task.CompletedTask; }, default);
        await probe;
        Require(observed == 1 && ticks == 2, "spacing reserves no cross-platform slots");
        using var stuck = new CancellationTokenSource();
        paused.SetPaused(true);
        var cancel = transfers.RunAsync(ne, true, Wait, stuck.Token, paused);
        stuck.Cancel();
        try { await cancel; Require(false, "paused cancellation"); }
        catch (OperationCanceledException) { }
        int tries = 0;
        using var response = await transfers.FetchAsync(MusicSource.QQ, () => Task.FromResult(
            new System.Net.Http.HttpResponseMessage(++tries == 1 ? System.Net.HttpStatusCode.TooManyRequests : System.Net.HttpStatusCode.OK)), default);
        Require(tries == 2 && response.IsSuccessStatusCode, "rate-limited retry");
        tries = 0;
        using var denied = await transfers.FetchAsync(MusicSource.QQ, () => {
            tries++; return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)); }, default);
        Require(tries == 1 && !denied.IsSuccessStatusCode, "permanent denial not retried");
        var budget = new CacheBudget(100);
        Require(await budget.ReserveAsync(80, default), "reserve");
        var waiting = budget.ReserveAsync(30, default);
        Require(!waiting.IsCompleted, "no overcommit");
        budget.Finish(80, false);
        Require(await waiting.WaitAsync(TimeSpan.FromSeconds(1)), "reclaim on failure");
        budget.Finish(30, true);
        Require(!await budget.ReserveAsync(71, default), "charge success");
        Require(transfers.ReserveDisk(100) == 100 && transfers.ReserveDisk(30) == 130, "shared disk reservations");
        transfers.ReleaseDisk(130);
        var playback = new CacheTransfers(0);
        bool buffering = true;
        playback.Buffering = () => Volatile.Read(ref buffering);
        int dispatched = 0;
        var quiet = playback.RunAsync(ne.Take(1).ToList(), true, (_, _) =>
        {
            Interlocked.Increment(ref dispatched);
            return Task.CompletedTask;
        }, default);
        await Task.Delay(70);
        Require(dispatched == 0, "defer new work during playback buffering");
        Volatile.Write(ref buffering, false);
        await quiet.WaitAsync(TimeSpan.FromSeconds(2));
        Require(dispatched == 1, "resume once after playback stabilizes");

        int attempts = 0;
        async Task LosingConnection()
        {
            try
            {
                await playback.ResolveAsync<int>(MusicSource.QQ, () =>
                {
                    Interlocked.Increment(ref attempts);
                    throw new System.Net.Http.HttpRequestException("offline");
                }, default);
                Require(false, "offline should be reported");
            }
            catch (System.Net.Http.HttpRequestException) { Require(attempts == 3, "bounded retry"); }
        }
        var offline = LosingConnection();
        await playback.RunAsync(ne.Take(1).ToList(), false, Wait, default).WaitAsync(TimeSpan.FromSeconds(1));
        Require(!offline.IsCompleted, "one platform outage does not block the other");
        await offline.WaitAsync(TimeSpan.FromSeconds(6));
        Console.WriteLine("PASS playback pressure and recovery, offline retry limit, platform isolation");
        Console.WriteLine($"PASS cache scheduling: manual 4, background 4, combined 8; simulated 12 x 60ms serial {serial}ms, parallel {parallel}ms");
    }
}
