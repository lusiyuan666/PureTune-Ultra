using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal sealed partial class FreeSnapshotStore
{
    // The directory remains authoritative. Never load absolute paths from the index.
    // An unreadable index costs one background rebuild, not the user's cached audio.
    internal const string IndexName = "snapshot-index-v1.bin";
    private const int MaxIndexBytes = 32 * 1024 * 1024;
    private static readonly byte[] IndexPurpose = "PureTune.Snapshot.Index.v1"u8.ToArray();
    private sealed record CachedHeader(long Stamp, int HeaderLength, SnapshotHeader Header, string? CoverUrl = null);
    private readonly object _writeLock = new();
    private bool _dirty;
    private int _sinceCheckpoint;
    private long _indexedBytes;
    private readonly Dictionary<(MusicSource, string), FreeSnapshotUsage> _usage = [];

    // All updates to the index and its per-owner totals hold _indexLock.
    private void CountEntry(SnapshotEntry entry, int change)
    {
        var header = entry.Header;
        var key = (header.Source, header.Owner);
        var previous = _usage.GetValueOrDefault(key);
        _indexedBytes += change * header.PlainBytes;
        if (previous.Count + change == 0) _usage.Remove(key);
        else _usage[key] = new(previous.Count + change, previous.Bytes + change * header.PlainBytes);
    }
    private readonly object _watchLock = new();
    private FileSystemWatcher? _watcher;
    private System.Threading.Timer? _rescan;
    internal Task Ready { get; } = Task.CompletedTask;
    internal int HeadersRead { get; private set; }
    internal event Action? IndexChanged;

    private static bool Recoverable(Exception ex) => ex is IOException or UnauthorizedAccessException or
        JsonException or InvalidDataException or CryptographicException or FormatException or
        System.Security.SecurityException or ArgumentException or NotSupportedException;

    private Dictionary<string, CachedHeader> ReadIndex()
    {
        try
        {
            var file = new FileInfo(Path.Combine(_root, IndexName));
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                file.Length is <= 0 or > MaxIndexBytes) return [];
            byte[] data = ProtectedData.Unprotect(File.ReadAllBytes(file.FullName), IndexPurpose,
                DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<Dictionary<string, CachedHeader>>(data) ?? [];
        }
        catch (Exception ex) when (Recoverable(ex)) { return []; }
    }

    private static bool Matches(FileInfo file, CachedHeader cached, string key, string digest)
    {
        if (cached is not { Header: { } h, HeaderLength: >= 64 and <= 1048576 } ||
            cached.Stamp != file.LastWriteTimeUtc.Ticks || h.Digest != digest) return false;
        try
        {
            ValidateHeader(h);
            return CacheKey(h) == key && file.Length == ExpectedFileLength(cached.HeaderLength, h);
        }
        catch (Exception ex) when (Recoverable(ex)) { return false; }
    }

    private void ReloadIndex() => ReloadIndex(false);

    private void ReloadIndex(bool rescan)
    {
        var cached = ReadIndex();
        var found = new List<SnapshotEntry>();
        try
        {
            foreach (var file in new DirectoryInfo(_root).EnumerateFiles(Prefix + "*" + SnapshotExtension))
            {
                if (!TryParseName(file.Name, out string key, out string digest) ||
                    (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    file.Length is <= 12 or > MaximumBytes + 65536) continue;
                SnapshotEntry? entry;
                if (cached.TryGetValue(key, out var hit) && Matches(file, hit, key, digest))
                    entry = new(file.FullName, key, digest, hit.Header, hit.HeaderLength, hit.Stamp)
                        { CoverUrl = OfflineArtwork.PublicCover(hit.Header.Source, hit.CoverUrl) };
                else
                {
                    HeadersRead++;
                    entry = TryReadEntry(file.FullName, key, digest);
                    if (entry != null) entry = entry with { Stamp = file.LastWriteTimeUtc.Ticks };
                }
                if (entry?.Header.Source is MusicSource.Netease or MusicSource.QQ) found.Add(entry);
            }
        }
        catch (Exception ex) when (Recoverable(ex)) { if (rescan) return; }
        lock (_indexLock)
        {
            if (rescan)
            {
                _index.Clear();
                _usage.Clear();
                _indexedBytes = 0;
            }
            foreach (var entry in found) _index[entry.Key] = entry;
            foreach (var entry in _index.Values) CountEntry(entry, 1);
            _dirty = rescan || HeadersRead > 0 || _index.Count != cached.Count;
        }
        FlushIndex();
    }

    // Run off the dispatcher. A catalog can recover hundreds of missing covers at once.
    internal void RememberArtwork(IReadOnlyList<TrackItem> songs, OfflineOwners owners)
    {
        bool updated = false;
        foreach (var song in songs)
        {
            if (!song.OfflineOnly || string.IsNullOrEmpty(song.CoverUrl)) continue;
            var owner = owners.For(song.Source);
            if (string.IsNullOrEmpty(owner) || owner == "guest") continue;
            var key = CacheKey(song, owner);
            lock (_indexLock)
            {
                if (!_index.TryGetValue(key, out var entry) || entry.CoverUrl.Length != 0) continue;
                var url = OfflineArtwork.ForTrack(song);
                if (url.Length == 0) continue;
                entry.CoverUrl = url;
                _dirty = updated = true;
            }
        }
        // There may be no later cache job to checkpoint recovered metadata.
        if (updated) FlushIndex();
    }

    internal string KnownArtwork(TrackItem song, string owner)
    {
        if (!song.OfflineOnly || string.IsNullOrEmpty(owner) || owner == "guest") return "";
        string key = CacheKey(song, owner);
        lock (_indexLock) return _index.TryGetValue(key, out var entry) ? entry.CoverUrl : "";
    }

    internal void FlushIndex()
    {
        lock (_writeLock)
        {
            Dictionary<string, CachedHeader> snapshot;
            lock (_indexLock)
            {
                if (!_dirty) return;
                snapshot = _index.ToDictionary(e => e.Key,
                    e => new CachedHeader(e.Value.Stamp, e.Value.HeaderLength, e.Value.Header, e.Value.CoverUrl));
                _dirty = false;
                _sinceCheckpoint = 0;
            }
            string target = Path.Combine(_root, IndexName);
            string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (snapshot.Count == 0) { TryDelete(target); return; }
                byte[] data = JsonSerializer.SerializeToUtf8Bytes(snapshot);
                if (data.Length > MaxIndexBytes) return;
                byte[] protectedData = ProtectedData.Protect(data, IndexPurpose, DataProtectionScope.CurrentUser);
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    stream.Write(protectedData);
                File.Move(temp, target, overwrite: true);
            }
            catch (Exception ex) when (Recoverable(ex))
            {
                lock (_indexLock) _dirty = true;
            }
            finally { TryDelete(temp); }
        }
    }

    // Keep removals and truncations out of visible rows without checking paths on every scroll.
    internal void WatchFiles()
    {
        lock (_watchLock) StartWatching();
    }

    private void StartWatching()
    {
        if (!IsAvailable || _watcher != null) return;
        try
        {
            _watcher = new FileSystemWatcher(_root, Prefix + "*" + SnapshotExtension)
            {
                InternalBufferSize = 65536,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size
            };
            _watcher.Deleted += (_, e) => RecheckEntry(e.Name);
            _watcher.Renamed += (_, e) => RecheckEntry(e.OldName);
            _watcher.Changed += (_, e) => RecheckEntry(e.Name);
            _watcher.Error += (sender, _) =>
            {
                lock (_watchLock)
                {
                    if (_disposed || sender != _watcher) return;
                    _rescan ??= new System.Threading.Timer(_ => Reconcile());
                    _rescan.Change(400, Timeout.Infinite);
                }
            };
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (Recoverable(ex)) { StopWatching(); }
    }

    private void Reconcile()
    {
        try
        {
            Ready.GetAwaiter().GetResult();
            _io.Wait(_disposeCts.Token);
            try
            {
                lock (_watchLock) if (_disposed || _watcher == null) return;
                FlushIndex();
                ReloadIndex(true);
            }
            finally { _io.Release(); }
            IndexChanged?.Invoke();
        }
        catch (Exception ex) when (Recoverable(ex) || ex is OperationCanceledException) { }
    }

    internal void StopWatching()
    {
        FileSystemWatcher? previous;
        lock (_watchLock)
        {
            previous = _watcher;
            _watcher = null;
            _rescan?.Dispose();
            _rescan = null;
        }
        previous?.Dispose();
    }

    private void RecheckEntry(string? name)
    {
        if (name == null || !TryParseName(name, out var key, out var digest)) return;
        SnapshotEntry? entry;
        lock (_indexLock) _index.TryGetValue(key, out entry);
        if (entry == null || entry.Digest != digest) return;
        try
        {
            var info = new FileInfo(entry.Path);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                info.Length != ExpectedFileLength(entry.HeaderLength, entry.Header))
                RemoveIndexEntry(entry);
        }
        catch (Exception ex) when (Recoverable(ex)) { }
    }

    // Only a hint for visible rows. Opening audio still validates the actual file in full.
    internal bool HasOfflineBadge(TrackItem song, OfflineOwners owners)
    {
        if (!Ready.IsCompletedSuccessfully || !IsAvailable ||
            song.Source is not (MusicSource.Netease or MusicSource.QQ) ||
            song.IsLocal || song.CloudSongId != 0 || song.DurationMs is < 45000 or > 86400000 ||
            !ListenProbe.CanCheck(song)) return false;
        string owner = owners.For(song.Source);
        if (string.IsNullOrEmpty(owner) || owner == "guest") return false;
        string key = CacheKey(song, owner);
        lock (_indexLock) return _index.TryGetValue(key, out var entry) && MatchesOwner(entry, owners);
    }

    internal List<TrackItem> Missing(IReadOnlyList<TrackItem> songs, string owner, CancellationToken ct)
    {
        Ready.Wait(ct);
        var result = new List<TrackItem>();
        foreach (var song in songs)
        {
            ct.ThrowIfCancellationRequested();
            string key = CacheKey(song, owner);
            lock (_indexLock)
                if (!_index.ContainsKey(key)) result.Add(song);
        }
        return result;
    }
}
