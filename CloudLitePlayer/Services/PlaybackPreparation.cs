using CloudLitePlayer.Models;
using System.IO;

namespace CloudLitePlayer.Services;

/// <summary>播放产物的身份；跨源兜底同时依赖网易云偏好与会话。</summary>
internal readonly record struct PlaybackCacheKey(
    MusicSource Source, long Id, AudioQuality Quality, int SourceRevision,
    long NeteaseSessionRevision = -1, int NeteaseFallbackRevision = -1, int QqFallbackRevision = -1, long CloudSongId = 0, long CloudOwnerId = 0)
{
    internal ListenTarget? Listener { get; init; }
    internal int? OfflineGeneration { get; init; }
    internal int? SnapshotGeneration { get; init; }
    public MusicSource AudioSource => QqFallbackRevision >= 0 ? MusicSource.QQ :
        NeteaseFallbackRevision >= 0 ? MusicSource.Netease : Source;
    public bool IsTrack(TrackItem track) => Source == track.Source && Id == track.Id && CloudSongId == track.CloudSongId && CloudOwnerId == track.CloudOwnerId;
}

internal sealed class PlaybackRevisions
{
    private int _netease;
    private int _qq;
    private int _local;

    public int Get(MusicSource source) => source switch
    {
        MusicSource.QQ => Volatile.Read(ref _qq),
        MusicSource.Local => Volatile.Read(ref _local),
        _ => Volatile.Read(ref _netease)
    };

    public void Advance(MusicSource source)
    {
        if (source == MusicSource.QQ) Interlocked.Increment(ref _qq);
        else if (source == MusicSource.Local) Interlocked.Increment(ref _local);
        else Interlocked.Increment(ref _netease);
    }

    public bool IsCurrent(PlaybackCacheKey key, long neteaseSessionRevision) =>
        key.SourceRevision == Get(key.Source) &&
        (key.NeteaseSessionRevision < 0 || key.NeteaseSessionRevision == neteaseSessionRevision) &&
        (key.QqFallbackRevision < 0 || key.QqFallbackRevision == Get(MusicSource.QQ)) &&
        (key.NeteaseFallbackRevision < 0 || key.NeteaseFallbackRevision == Get(MusicSource.Netease));
}

internal sealed record PlaybackResolution(PlaybackCacheKey Key, string? Url,
    AudioQuality? ActualQuality = null, string? Error = null, string? QualityNote = null);

internal sealed record PrefetchedPlayback(PlaybackResolution Resolution, DateTime At);
internal sealed record BufferedPlayback(string Path, AudioQuality? ActualQuality, string? QualityNote = null)
{
    internal PlaybackResolution Resolve(PlaybackCacheKey key) => new(key, Path, ActualQuality, QualityNote: QualityNote);
}

// Accessed on the playback dispatcher. Only the writer can remove a file it owns.
internal sealed class PlaybackBufferCache(PlaybackTempFiles files)
{
    private readonly Dictionary<PlaybackCacheKey, BufferedPlayback> _entries = [];
    internal IReadOnlyDictionary<PlaybackCacheKey, BufferedPlayback> Entries => _entries;

    private void ReleaseUnused(string path)
    {
        if (!_entries.Values.Any(entry => entry.Path == path)) files.Release(path);
    }

    internal void Remove(PlaybackCacheKey key)
    {
        if (_entries.Remove(key, out var old)) ReleaseUnused(old.Path);
    }

    internal void Remember(PlaybackResolution value)
    {
        if (string.IsNullOrEmpty(value.Url)) return;
        _entries.TryGetValue(value.Key, out var previous);
        _entries[value.Key] = new(value.Url, value.ActualQuality, value.QualityNote);
        if (previous != null && previous.Path != value.Url) ReleaseUnused(previous.Path);
    }

    // Adopt a completed download only after the decoder and the request both accept it.
    internal async Task<bool> OpenAsync(PlaybackResolution value, Func<bool> valid,
        Func<string, Task<bool>> open, CancellationToken ct)
    {
        var path = value.Url;
        if (string.IsNullOrEmpty(path)) return false;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!valid() || !File.Exists(path)) return false;
            bool started = await open(path);
            ct.ThrowIfCancellationRequested();
            if (!started || !valid()) return false;
            Remember(value);
            return true;
        }
        finally { ReleaseUnused(path); }
    }
}

internal static class PlaybackPreparation
{
    /// <summary>取链与下载都属于同一次准备；任何阶段失效都重新准备，提交者只接收当前产物。</summary>
    public static async Task<PlaybackResolution> PrepareAsync(
        Func<PlaybackCacheKey> capture,
        Func<PlaybackCacheKey, CancellationToken, Task<PlaybackResolution>> resolve,
        Func<PlaybackResolution, CancellationToken, Task<PlaybackResolution>> prepare,
        Func<PlaybackCacheKey, bool> isCurrent, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var resolved = await resolve(capture(), ct);
            ct.ThrowIfCancellationRequested();
            if (!isCurrent(resolved.Key)) continue;
            if (string.IsNullOrEmpty(resolved.Url)) return resolved;
            var prepared = await prepare(resolved, ct);
            ct.ThrowIfCancellationRequested();
            if (isCurrent(prepared.Key)) return prepared;
        }
    }

    public static bool IsQqCdnUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        (uri.Host.Equals("qq.com", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".qq.com", StringComparison.OrdinalIgnoreCase));
}
