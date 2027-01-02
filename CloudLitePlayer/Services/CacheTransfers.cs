using CloudLitePlayer.Models;
using System.Diagnostics;
using System.Net;
using System.Net.Http;

namespace CloudLitePlayer.Services;

internal readonly record struct CacheLimits(int Provider, int Total, int Background)
{
    internal static readonly int[] Choices = [1, 2, 3, 4, 6, 8, 12, 16, 32];
    internal static int Safe(int value, int fallback) => Choices.Contains(value) ? value : fallback;
    internal static CacheLimits For(string mode, int provider, int total, int automatic, int adaptive = 8)
    {
        int cap = Math.Clamp(adaptive, 4, 12);
        int all = Safe(total, 8);
        return mode switch
        {
            "Eco" => new(2, 3, 1),
            "Standard" => new(4, 6, 2),
            "Fast" => new(6, 12, 6),
            "Custom" => new(Math.Min(Safe(provider, 4), all), all, Math.Min(Safe(automatic, 4), all)),
            _ => new((cap + 1) / 2, cap, Math.Min(cap, cap >= 10 ? 6 : 4))
        };
    }
}

// All counters refer to completed writes, including time spent waiting for the server.
// UI reads are coalesced. No per-buffer Dispatcher posts.
internal sealed class CacheRun
{
    private readonly object _sync = new();
    internal sealed record State(Dictionary<MusicSource, int> Totals, Dictionary<MusicSource, int> Done,
        Dictionary<MusicSource, int> Failures, Dictionary<MusicSource, int> Hits,
        Dictionary<MusicSource, int> NotAvailable, TrackItem[] FailedSongs, long Bytes, int Saved);
    internal State Snapshot()
    {
        lock (_sync) return new(new(Totals), new(Done), new(Failures), new(Hits),
            new(NotAvailable), FailedSongs.ToArray(), Bytes, Saved);
    }

    internal void SetTotal(MusicSource source, int count) { lock (_sync) Totals[source] = count; }
    internal void RecordFailure(TrackItem song) { lock (_sync) FailedSongs.Add(song); }
    internal void AddSaved(long bytes) { lock (_sync) { Bytes += bytes; Saved++; } }

    internal readonly Dictionary<MusicSource, int> Totals = [];
    internal volatile bool Paused;
    internal readonly List<TrackItem> FailedSongs = [];
    internal readonly Dictionary<MusicSource, int> Done = [];
    internal readonly Dictionary<MusicSource, int> Failures = [];
    internal readonly Dictionary<MusicSource, int> Hits = [];
    internal readonly Dictionary<MusicSource, int> NotAvailable = [];
    internal void Finish(TrackItem song, SongCacheResult result)
    {
        lock (_sync) FinishCore(song, result);
    }

    private void FinishCore(TrackItem song, SongCacheResult result)
    {
        Done[song.Source] = Done.GetValueOrDefault(song.Source) + 1;
        if (result == SongCacheResult.Existing) Hits[song.Source] = Hits.GetValueOrDefault(song.Source) + 1;
        if (result is SongCacheResult.Failed or SongCacheResult.Full)
        {
            FailedSongs.Add(song);
            Failures[song.Source] = Failures.GetValueOrDefault(song.Source) + 1;
        }
        if (result == SongCacheResult.Unavailable) NotAvailable[song.Source] = NotAvailable.GetValueOrDefault(song.Source) + 1;
    }
    internal long Bytes;
    internal int Saved;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _stamp, _last;
    private double _speed;
    internal void SetPaused(bool paused)
    {
        lock (_sync) SetPausedCore(paused);
    }

    private void SetPausedCore(bool paused)
    {
        Paused = paused;
        if (paused) _clock.Stop();
        else { _clock.Start(); _stamp = _clock.ElapsedMilliseconds; _last = Bytes; _speed = 0; }
    }
    internal string Speed(int remaining, bool settled)
    {
        lock (_sync) return SpeedCore(remaining, settled);
    }

    private string SpeedCore(int remaining, bool settled)
    {
        if (Paused) return "已暂停";
        long elapsed = _clock.ElapsedMilliseconds;
        long interval = elapsed - _stamp;
        if (interval >= 850)
        {
            double sample = (Bytes - _last) / (interval * 1000d);
            _speed = _speed > 0 ? _speed * .55 + sample * .45 : sample;
            _stamp = elapsed;
            _last = Bytes;
        }
        if (_speed < .05 || Saved == 0) return "";
        var result = $"{_speed:0.0} MB/s";
        if (settled && Saved >= 3 && elapsed >= 2000 && remaining > 0)
        {
            int seconds = (int)Math.Clamp(Math.Ceiling(remaining * (Bytes / 1000000d / Saved) / _speed), 1, 86400);
            result += seconds >= 60 ? $" · 约 {seconds / 60} 分 {seconds % 60} 秒" : $" · 约 {seconds} 秒";
        }
        return result;
    }
}

// A probe needs two measurement windows. Back off when the extra slot adds no value.
internal sealed class CacheTuner
{
    internal int Target { get; private set; } = 8;
    private double _baseline = -1;
    private int _stable, _cooldown;
    internal void Sample(double bytesPerSecond, bool pressure, bool saturated)
    {
        if (pressure)
        {
            Target = Math.Max(4, Target - 2);
            _stable = 0; _baseline = -1; _cooldown = 2;
            return;
        }
        if (!saturated || bytesPerSecond <= 0) { _stable = 0; _baseline = -1; return; }
        if (_cooldown > 0) { _cooldown--; return; }
        if (++_stable < 2) return;
        _stable = 0;
        if (_baseline >= 0 && bytesPerSecond < _baseline * 1.05)
        {
            Target = Math.Max(4, Target - 1);
            _cooldown = 3;
            _baseline = -1;
            return;
        }
        _baseline = bytesPerSecond;
        if (Target < 12) Target++;
        else _baseline = -1;
    }
}

// Only batch work uses these slots. Playback, seeking and the next track never wait on them.
internal sealed class CacheTransfers(int intervalMs = 120)
{
    private readonly object _sync = new();
    private readonly Lane _qq = new(), _netease = new();
    private TaskCompletionSource _changed = Signal();
    private int _total, _background;
    private long _diskPending;
    private long _sampleAt, _volume;
    private bool _saturated;
    // Keep 1.2.57's cold-start limits until the first transfer settles. An idle or
    // unavailable source cannot hold up another one. Custom limits remain explicit.
    private bool _coldStart = true;
    private CacheTuner _tuner = new();
    private string _mode = "Adaptive";
    private int _per = 4, _cap = 8, _auto = 4;
    internal Func<bool>? Gaming, Buffering;
    private readonly SemaphoreSlim _validation = new(3, 3);
    internal async Task<bool> ValidateAsync(Func<bool> check, CancellationToken ct)
    {
        await _validation.WaitAsync(ct).ConfigureAwait(false);
        try { return await Task.Run(check, ct).ConfigureAwait(false); }
        finally { _validation.Release(); }
    }
    internal long ReserveDisk(long bytes) => Interlocked.Add(ref _diskPending, bytes);
    internal void ReleaseDisk(long bytes) => Interlocked.Add(ref _diskPending, -bytes);
    internal CacheLimits Limits => CacheLimits.For(_mode, _per, _cap, _auto, _tuner.Target);
    internal void Configure(string mode, int provider, int total, int automatic)
    {
        lock (_sync)
        {
            (_mode, _per, _cap, _auto) = (mode, provider, total, automatic);
            _tuner = new(); _sampleAt = _volume = 0; _saturated = false;
            Wake();
        }
    }
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal void Wake()
    {
        lock (_sync)
        {
            var previous = _changed;
            _changed = Signal();
            previous.TrySetResult();
        }
    }
    internal void Saved(CacheRun? run, long bytes)
    {
        lock (_sync)
        {
            _volume += bytes;
            run?.AddSaved(bytes);
        }
    }
    private sealed class Lane
    {
        internal int InUse, Foreground, Errors;
        internal long Next, LimitedUntil;
    }
    private Lane For(MusicSource source) => source == MusicSource.QQ ? _qq : _netease;
    internal void SlowDown(MusicSource source, TimeSpan? retry = null)
    {
        lock (_sync)
        {
            var lane = For(source);
            lane.Errors = Math.Min(lane.Errors + 1, 5);
            var now = Environment.TickCount64;
            var wait = Math.Max(500 << lane.Errors, Math.Clamp(retry?.TotalMilliseconds ?? 0, 0, 60_000));
            lane.Next = Math.Max(lane.Next, now + (long)wait);
            lane.LimitedUntil = lane.Next + 10000;
            Wake();
        }
    }
    internal async Task<T> ResolveAsync<T>(MusicSource source, Func<Task<T>> resolve, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return await resolve(); }
            catch (HttpRequestException e) when (Transient(e))
            {
                SlowDown(source);
                if (attempt >= 2) throw;
                await WaitTurnAsync(source, token);
            }
        }
    }
    private static bool Transient(HttpRequestException e) =>
        e.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or
            HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
    internal async Task<HttpResponseMessage> FetchAsync(MusicSource source, Func<Task<HttpResponseMessage>> fetch, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            HttpResponseMessage response;
            try { response = await fetch().ConfigureAwait(false); }
            catch (HttpRequestException e) when (Transient(e))
            {
                SlowDown(source);
                if (attempt >= 2) throw;
                await WaitTurnAsync(source, token).ConfigureAwait(false);
                continue;
            }
            if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout or HttpStatusCode.InternalServerError))
                return response;
            var retry = response.Headers.RetryAfter;
            SlowDown(source, retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow));
            var status = response.StatusCode;
            response.Dispose();
            if (attempt >= 2) throw new HttpRequestException("缓存请求暂不可用", null, status);
            await WaitTurnAsync(source, token).ConfigureAwait(false);
        }
    }
    private async Task WaitTurnAsync(MusicSource source, CancellationToken ct)
    {
        while (true)
        {
            long wait;
            lock (_sync)
            {
                var lane = For(source);
                long now = Environment.TickCount64;
                wait = lane.Next - now;
                if (wait <= 0) { lane.Next = now + intervalMs; return; }
            }
            await Task.Delay((int)Math.Min(wait, 30000), ct).ConfigureAwait(false);
        }
    }
    // A single dispatcher per source and batch waits for eligibility. There is no task per queued song.
    private async Task<bool> EnterAsync(MusicSource source, Func<bool> isBackground, CacheRun? run,
        CancellationToken ct)
    {
        Lane lane = For(source);
        bool priority = false;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                bool background = isBackground();
                bool pressure = Buffering?.Invoke() == true;
                bool game = background && Gaming?.Invoke() == true;
                Task changed;
                long wait;
                lock (_sync)
                {
                    // Pair the pause observation with the wake signal under the same lock.
                    // A resume racing with the pressure check must not be lost before we wait.
                    bool paused = run?.Paused == true;
                    long now = Environment.TickCount64;
                    if (_mode == "Adaptive" && (_sampleAt == 0 || now - _sampleAt >= 5000))
                    {
                        if (_sampleAt != 0 && now - _sampleAt < 15000)
                            _tuner.Sample(_volume * 1000d / (now - _sampleAt), pressure, _saturated);
                        _sampleAt = now; _volume = 0; _saturated = false;
                    }
                    if (priority != (!background && !paused))
                    {
                        priority = !priority; lane.Foreground += priority ? 1 : -1;
                        if (!priority) Wake();
                    }
                    var limits = _coldStart && _mode == "Adaptive" ? new CacheLimits(3, 4, 2) : Limits;
                    int auto = game ? Math.Min(2, limits.Background) : limits.Background;
                    if (lane.LimitedUntil <= now) lane.Errors = 0;
                    int per = lane.Errors > 0 ? Math.Max(1, limits.Provider / 2) : limits.Provider;
                    wait = lane.Next - now;
                    if (!paused && !pressure && wait <= 0 && lane.InUse < per && _total < limits.Total &&
                        (!background || (_background < auto && lane.Foreground == 0)))
                    {
                        lane.Next = now + intervalMs;
                        lane.InUse++; _total++;
                        if (background) _background++;
                        if (!game && (lane.InUse == per || _total == limits.Total || (background && _background == auto)))
                            _saturated = true;
                        return background;
                    }
                    changed = _changed.Task;
                    if (paused) wait = -1;
                    else if (pressure) wait = 250;
                    else if (wait <= 0) wait = -1;
                }
                if (wait < 0) await changed.WaitAsync(ct);
                else await Task.Delay((int)Math.Min(wait, 500), ct);
            }
        }
        finally { if (priority) lock (_sync) { lane.Foreground--; Wake(); } }
    }

    internal async Task RunAsync(IReadOnlyList<TrackItem> songs, bool automatic,
        Func<TrackItem, CancellationToken, Task> process, CancellationToken ct, CacheRun? run = null,
        Func<bool>? promoted = null, Func<TrackItem, bool>? prioritize = null,
        Func<TrackItem, CancellationToken, Task<bool>>? skip = null)
    {
        ct.ThrowIfCancellationRequested();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? error = null;
        async Task Dispatch(IGrouping<MusicSource, TrackItem> group)
        {
            var queue = group.ToList();
            var tasks = new List<Task>(32);
            bool Background() => automatic && promoted?.Invoke() != true;
            async Task Execute(TrackItem song, bool background)
            {
                try
                {
                    stop.Token.ThrowIfCancellationRequested();
                    await process(song, stop.Token);
                }
                catch (Exception ex)
                {
                    if (Interlocked.CompareExchange(ref error, ex, null) == null) stop.Cancel();
                }
                finally
                {
                    lock (_sync)
                    {
                        _coldStart = false;
                        For(group.Key).InUse--; _total--;
                        if (background) _background--;
                        Wake();
                    }
                }
            }
            try
            {
                for (int i = 0; i < queue.Count; i++)
                {
                    if (skip != null && await skip(queue[i], stop.Token)) continue;
                    bool background = await EnterAsync(group.Key, Background, run, stop.Token);
                    if (prioritize != null && promoted?.Invoke() == true)
                    {
                        int next = queue.FindIndex(i, t => prioritize(t));
                        if (next > i) (queue[i], queue[next]) = (queue[next], queue[i]);
                    }
                    tasks.RemoveAll(t => t.IsCompleted);
                    tasks.Add(Execute(queue[i], background));
                    if ((i & 31) == 31) await Task.Yield();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { await Task.WhenAll(tasks); }
        }
        await Task.WhenAll(songs.GroupBy(t => t.Source).Select(Dispatch));
        if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        ct.ThrowIfCancellationRequested();
    }
}

internal sealed class CacheBudget(long available)
{
    private readonly object _sync = new();
    private long _remaining = available, _pending;
    private TaskCompletionSource? _changed;

    internal async Task<bool> ReserveAsync(long bytes, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Task changed;
            lock (_sync)
            {
                if (bytes <= 0 || bytes > _remaining) return false;
                if (bytes <= _remaining - _pending)
                {
                    _pending += bytes;
                    return true;
                }
                _changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                changed = _changed.Task;
            }
            await changed.WaitAsync(ct);
        }
    }

    internal void Finish(long bytes, bool added)
    {
        lock (_sync)
        {
            _pending -= bytes;
            if (added) _remaining -= bytes;
            _changed?.TrySetResult();
            _changed = null;
        }
    }
}
