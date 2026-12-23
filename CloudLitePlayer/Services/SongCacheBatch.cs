using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal enum SongCacheResult { Added, Existing, Unavailable, Local, Failed, Full }

internal sealed class SongCacheBatch
{
    public int Added { get; private set; }
    public int Existing { get; private set; }
    public int Unavailable { get; private set; }
    public int Local { get; private set; }
    public int Failed { get; private set; }
    public int Full { get; private set; }
    public long PlayableMs { get; private set; }
    public int Completed => Added + Existing + Unavailable + Local + Failed + Full;
    public int Total => Songs.Count;
    public IReadOnlyList<TrackItem> Songs { get; }

    // Snapshot and de-duplicate the queue without touching its order, playback mode or selection.
    internal SongCacheBatch(IEnumerable<TrackItem> songs)
    {
        Songs = songs.DistinctBy(t => (t.Source, t.Id, t.CloudSongId, t.CloudOwnerId, t.ExternalId, t.LocalReference))
            .ToList();
    }

    internal async Task ProcessAsync(Func<TrackItem, CancellationToken, Task<SongCacheResult>> save,
        Action<TrackItem>? started, CancellationToken ct, CacheTransfers? transfers = null, bool automatic = false, CacheRun? run = null,
        Func<TrackItem, CancellationToken, Task<bool>>? exists = null)
    {
        var sync = new object();
        async Task<bool> SkipHit(TrackItem song, CancellationToken token)
        {
            if (exists == null || song.IsLocal || song.Fee != 0 || !PublicSongFile.Supported(song)) return false;
            try
            {
                if (!await exists(song, token)) return false;
                lock (sync)
                {
                    Existing++;
                    PlayableMs += song.DurationMs;
                    run?.Finish(song, SongCacheResult.Existing);
                }
                return true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                lock (sync) { Failed++; run?.Finish(song, SongCacheResult.Failed); }
                return true;
            }
        }
        await (transfers ?? new CacheTransfers()).RunAsync(Songs, automatic, async (song, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            SongCacheResult result;
            if (song.IsLocal) result = SongCacheResult.Local;
            else if (!PublicSongFile.Supported(song) || song.Fee != 0) result = SongCacheResult.Unavailable;
            else
            {
                started?.Invoke(song);
                try { result = await save(song, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception) { result = SongCacheResult.Failed; }
            }

            lock (sync)
            {
                run?.Finish(song, result);
                switch (result)
                {
                    case SongCacheResult.Added: Added++; break;
                    case SongCacheResult.Existing: Existing++; break;
                    case SongCacheResult.Unavailable: Unavailable++; break;
                    case SongCacheResult.Local: Local++; break;
                    case SongCacheResult.Full: Full++; break;
                    default: Failed++; break;
                }
                if (result is SongCacheResult.Added or SongCacheResult.Existing)
                    PlayableMs += song.DurationMs;
            }
        }, ct, run, skip: exists == null ? null : SkipHit);
    }

    internal string Summary(bool cancelled)
    {
        var details = new List<string> { $"新增 {Added}", $"已有 {Existing}" };
        if (Local > 0) details.Add($"本地 {Local}");
        if (Unavailable > 0) details.Add($"无离线权限 {Unavailable}");
        if (Full > 0) details.Add($"空间不足 {Full}");
        if (Failed > 0) details.Add($"失败 {Failed}");
        if (PlayableMs > 0) details.Add($"可离线约 {Math.Max(1, Math.Round(PlayableMs / 60000d))} 分钟");
        return (cancelled ? $"已取消 {Completed}/{Total} · " : "缓存完成 · ") + string.Join(" · ", details);
    }
}
