using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal sealed record FreeSnapshotAsset(Uri Address, string Extension, long Bytes, long DurationMs);

internal enum FreeSnapshotSaveStatus { Added, Existing, Full }

internal sealed record FreeSnapshotSaveResult(FreeSnapshotSaveStatus Status, long Bytes);

internal readonly record struct FreeSnapshotUsage(int Count, long Bytes);

/// <summary>
/// App-owned, account-scoped snapshots of original audio that the platform returned as a full
/// standard-quality stream during a verified free-listening window. Audio is never written in
/// plaintext to this directory: a DPAPI-protected master key wraps per-file HKDF keys and
/// fixed-size AES-256-GCM chunks. This store is intentionally separate from public downloads
/// and from the expiring AudioCache store.
/// </summary>
internal sealed partial class FreeSnapshotStore : IDisposable
{
    private const string Prefix = "ptfree-";
    private const string SnapshotExtension = ".ptsnap";
    private const string PartExtension = ".ptpart";
    private const int ChunkSize = 1024 * 1024;
    private const int TagSize = 16;
    private const int NoncePrefixSize = 8;
    private const int KeySize = 32;
    private const long MaximumBytes = PublicSongFile.MaxBytes;
    internal const int DefaultLimitMb = 10 * 1024;
    internal const int MaximumLimitMb = 100 * 1024;
    internal const long Reserve = 1024L * 1024 * 1024;
    private static readonly byte[] Magic = "PTSNAP01"u8.ToArray();
    private static readonly byte[] KeySecret = "PureTune.FreeSnapshot.Key.v1"u8.ToArray();
    private static readonly byte[] KeyInfo = "PureTune.FreeSnapshot.File.v1"u8.ToArray();
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".m4a", ".flac", ".ogg" };

    private readonly string _root;
    private readonly string _tempDirectory;
    private readonly string _keyPath;
    private readonly byte[] _key = [];
    internal bool IsAvailable => !_disposed && _key.Length == KeySize;
    internal const string UnavailableMessage = "快照缓存暂不可用，原文件已保留。请检查数据目录权限和原有 snapshot.key，使用原 Windows 账号重新启动。";
    private readonly SemaphoreSlim _io = new(1, 1);
    private readonly object _indexLock = new();
    private readonly Dictionary<string, SnapshotEntry> _index = new(StringComparer.Ordinal);
    private bool _disposed;

    internal FreeSnapshotStore(string dataDirectory, string tempDirectory, bool backgroundIndex = false)
    {
        _root = Path.GetFullPath(dataDirectory);
        _tempDirectory = Path.GetFullPath(tempDirectory);
        _keyPath = Path.Combine(_root, "snapshot.key");
        try
        {
            Directory.CreateDirectory(_root);
            Directory.CreateDirectory(_tempDirectory);
            _key = LoadOrCreateKey();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            InvalidDataException or CryptographicException or System.Security.SecurityException)
        {
            // This optional cache must not prevent startup or replace an inaccessible key.
            return;
        }
        CleanupPlaybackTemps();
        if (backgroundIndex) Ready = Task.Run(ReloadIndex);
        else ReloadIndex();
    }

    internal static int Limit(int value) =>
        value is >= 1 and <= MaximumLimitMb ? value : DefaultLimitMb;

    internal static string ScopeOwner(MusicSource source, string accountId) =>
        string.IsNullOrWhiteSpace(accountId) ? "guest" : Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"PureTune/FreeSnapshot/{source}/{accountId}")));

    internal bool HasEntries { get { lock (_indexLock) return _index.Count > 0; } }

    internal FreeSnapshotUsage Usage
    {
        get
        {
            lock (_indexLock)
                return new(_index.Count, _indexedBytes);
        }
    }

    private byte[] LoadOrCreateKey()
    {
        if (File.Exists(_keyPath))
        {
            var info = new FileInfo(_keyPath);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length is <= 0 or > 65536)
                throw new InvalidDataException("Invalid snapshot key file.");
            byte[] key = ProtectedData.Unprotect(File.ReadAllBytes(_keyPath), KeySecret, DataProtectionScope.CurrentUser);
            if (key.Length == KeySize) return key;
            CryptographicOperations.ZeroMemory(key);
            throw new InvalidDataException("Invalid snapshot key length.");
        }

        // Older installations may have been copied or only partially restored.
        if (Directory.EnumerateFiles(_root, Prefix + "*" + SnapshotExtension).Any())
            throw new InvalidDataException("Existing snapshots require their original key.");

        string temp = _keyPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] fresh = RandomNumberGenerator.GetBytes(KeySize);
        try
        {
            byte[] wrapped = ProtectedData.Protect(fresh, KeySecret, DataProtectionScope.CurrentUser);
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(wrapped);
                output.Flush(flushToDisk: true);
            }
            File.Move(temp, _keyPath, overwrite: false);
            return fresh;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(fresh);
            TryDelete(temp);
            throw;
        }
    }

    private void CleanupPlaybackTemps()
    {
        try
        {
            foreach (string path in Directory.EnumerateFiles(_tempDirectory, "pts-play-*"))
            {
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            foreach (string path in Directory.EnumerateFiles(_tempDirectory, "ptsnap-dl-*"))
            {
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            foreach (string path in Directory.EnumerateFiles(_root, Prefix + "*" + PartExtension))
            {
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal void CleanupTemporaryFiles() => CleanupPlaybackTemps();

    private static bool TryParseName(string name, out string key, out string digest)
    {
        key = digest = "";
        if (!name.StartsWith(Prefix, StringComparison.Ordinal) ||
            !name.EndsWith(SnapshotExtension, StringComparison.Ordinal)) return false;
        string body = name[Prefix.Length..^SnapshotExtension.Length];
        if (body.Length != 129 || body[64] != '-') return false;
        if (body.AsSpan(0, 64).IndexOfAnyExcept("0123456789ABCDEF") >= 0 ||
            body.AsSpan(65, 64).IndexOfAnyExcept("0123456789ABCDEF") >= 0) return false;
        key = body[..64];
        digest = body[65..];
        return true;
    }

    private static SnapshotEntry? TryReadEntry(string path, string expectedKey, string expectedDigest)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                info.Length is <= 12 or > MaximumBytes + 65536) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                16384, FileOptions.SequentialScan);
            if (!TryReadHeader(stream, out var header, out int headerLength)) return null;
            if (!string.Equals(header.Digest, expectedDigest, StringComparison.Ordinal) ||
                !string.Equals(CacheKey(header), expectedKey, StringComparison.Ordinal) ||
                stream.Length != ExpectedFileLength(headerLength, header)) return null;
            return new SnapshotEntry(path, expectedKey, expectedDigest, header, headerLength);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                       FormatException or InvalidDataException)
        {
            return null;
        }
    }

    private static byte[] HeaderBytes(SnapshotHeader header) => JsonSerializer.SerializeToUtf8Bytes(header);

    private static bool TryReadHeader(Stream stream, out SnapshotHeader header, out int headerLength)
    {
        header = null!;
        headerLength = 0;
        byte[] prefix = new byte[12];
        stream.ReadExactly(prefix);
        if (!prefix.AsSpan(0, 8).SequenceEqual(Magic)) return false;
        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(8));
        if (length is < 64 or > 1024 * 1024 || length > stream.Length - 12) return false;
        byte[] json = new byte[length];
        stream.ReadExactly(json);
        header = JsonSerializer.Deserialize<SnapshotHeader>(json) ?? throw new InvalidDataException();
        ValidateHeader(header);
        headerLength = length;
        return true;
    }

    private static void ValidateHeader(SnapshotHeader header)
    {
        if (header.Version != 1 || header.ChunkSize != ChunkSize ||
            header.PlainBytes is <= 0 or > MaximumBytes ||
            !Extensions.Contains(header.Extension) ||
            header.DurationMs is < 1000 or > 86400000 ||
            header.ActualDurationMs is < 1000 or > 86400000 ||
            header.Fee < 0 ||
            string.IsNullOrWhiteSpace(header.Owner) ||
            header.Name is not { Length: > 0 and <= 256 } ||
            header.Artists is not { Length: <= 256 } ||
            header.Album is not { Length: <= 256 } ||
            header.ExternalId is not { Length: <= 128 } ||
            header.MediaMid is not { Length: <= 128 } ||
            header.Salt is null || header.NoncePrefix is null ||
            header.Digest is not { Length: 64 } ||
            header.Digest.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") >= 0)
            throw new InvalidDataException("Invalid snapshot header.");
        byte[] salt = Convert.FromBase64String(header.Salt);
        byte[] nonce = Convert.FromBase64String(header.NoncePrefix);
        if (salt.Length != 16 || nonce.Length != NoncePrefixSize)
            throw new InvalidDataException("Invalid snapshot crypto parameters.");
    }

    private static long ExpectedFileLength(int headerLength, SnapshotHeader header)
    {
        long length = 12L + headerLength;
        long remaining = header.PlainBytes;
        while (remaining > 0)
        {
            int chunk = (int)Math.Min(ChunkSize, remaining);
            length += 4L + chunk + TagSize;
            remaining -= chunk;
        }
        return length;
    }

    private static string CacheKey(TrackItem song, string owner) => CacheKeyFields(owner, song.Source,
        song.Id, song.ExternalId, song.MediaMid, song.DurationMs, song.Fee);

    private static string CacheKey(SnapshotHeader header) => CacheKeyFields(header.Owner, header.Source,
        header.Id, header.ExternalId, header.MediaMid, header.DurationMs, header.Fee);

    private static string CacheKeyFields(string owner, MusicSource source, long id, string externalId,
        string mediaMid, long durationMs, int fee) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"free-snapshot/v1|{owner}|{(int)source}|{id}|{externalId ?? ""}|{mediaMid ?? ""}|{durationMs}|{fee}"))));

    private static string Clip(string? value)
    {
        string text = (value ?? "").Trim();
        if (text.Length <= 256) return text;
        return text[..(char.IsHighSurrogate(text[255]) ? 255 : 256)];
    }

    internal async Task<string?> FindAsync(TrackItem song, string owner, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsAvailable || song.Source is not (MusicSource.Netease or MusicSource.QQ)) return null;
        await Ready.WaitAsync(ct).ConfigureAwait(false);
        string key = CacheKey(song, owner);
        SnapshotEntry? entry;
        lock (_indexLock) _index.TryGetValue(key, out entry);
        if (entry == null) return null;
        if (File.Exists(entry.Path)) return entry.Path;
        RemoveIndexEntry(entry);
        return null;
    }

    internal async Task<FreeSnapshotSaveResult> SaveAsync(TrackItem song, string owner, FreeSnapshotAsset asset,
        Func<Uri, CancellationToken, Task<HttpResponseMessage>> fetch, Func<bool> current, IProgress<int>? progress,
        CancellationToken ct, int limitMb, bool pruneAfterSave = true, CacheTransfers? transfers = null)
    {
        void CheckCurrent()
        {
            ct.ThrowIfCancellationRequested();
            if (!current()) throw new OperationCanceledException("权益期或账号已变化");
        }

        CheckCurrent();
        if (!IsAvailable) throw new IOException(UnavailableMessage);
        if (song.Source is not (MusicSource.Netease or MusicSource.QQ) ||
            song.IsLocal || song.CloudSongId != 0 || !ListenProbe.CanCheck(song) ||
            asset.Address.Scheme != Uri.UriSchemeHttps || !Extensions.Contains(asset.Extension) ||
            asset.Bytes is < 0 or > MaximumBytes || asset.Bytes is > 0 and <= 1024 ||
            asset.DurationMs is < 1000 or > 86400000)
            throw new InvalidDataException("没有取得可保存的完整原曲");

        string key = CacheKey(song, owner);
        if (await FindAsync(song, owner, ct).ConfigureAwait(false) != null)
            return new(FreeSnapshotSaveStatus.Existing, asset.Bytes);

        var scope = OfflineOwners.Only(song.Source, owner);
        long limitBytes = (long)Limit(limitMb) * 1024 * 1024;
        if (limitBytes < 1024 * 1024) limitBytes = 1024L * 1024;
        string plainTemp = Path.Combine(_tempDirectory, $"ptsnap-dl-{Guid.NewGuid():N}{PartExtension}");
        string cipherTemp = Path.Combine(_root, Prefix + Guid.NewGuid().ToString("N") + PartExtension);
        bool plainCreated = false, cipherCreated = false;
        long reserved = 0;
        try
        {
            string digest;
            long length;
            string actualExtension;
            using (var response = await fetch(asset.Address, ct).ConfigureAwait(false))
            {
                var headers = response.Content.Headers;
                if (response.StatusCode != HttpStatusCode.OK || headers.ContentRange != null ||
                    headers.ContentEncoding.Count != 0 ||
                    headers.ContentType?.MediaType is string mime &&
                    !mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) &&
                    mime != "application/octet-stream" ||
                    headers.ContentLength is not long declared || declared is <= 1024 or > MaximumBytes ||
                    asset.Bytes > 0 && declared != asset.Bytes)
                    throw new InvalidDataException("音频长度或类型与完整原曲不符");
                length = declared;
                if (transfers != null)
                {
                    reserved = 2L * length;
                    if (!EnoughSpace(transfers.ReserveDisk(reserved)))
                        return new(FreeSnapshotSaveStatus.Full, length);
                }
                CheckCurrent();
                await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(plainTemp, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                plainCreated = true;
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    long written = 0;
                    int lastPercent = -1;
                    while (written < length)
                    {
                        int read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - written)), ct)
                            .ConfigureAwait(false);
                        if (read == 0) throw new InvalidDataException("连接提前结束");
                        await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        hasher.AppendData(buffer, 0, read);
                        written += read;
                        int percent = (int)(written * 99 / length);
                        if (percent != lastPercent) progress?.Report(lastPercent = percent);
                    }
                    if (await input.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false) != 0)
                        throw new InvalidDataException("音频数据超过声明长度");
                    digest = Convert.ToHexString(hasher.GetHashAndReset());
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
            CheckCurrent();
            actualExtension = DetectExtension(plainTemp, asset.Extension);
            bool Validate() => SongFileStore.ValidateAudio(plainTemp, actualExtension, asset.DurationMs);
            if (!await (transfers == null ? Task.Run(Validate, ct) : transfers.ValidateAsync(Validate, ct)).ConfigureAwait(false))
                throw new InvalidDataException("音频无法完整解码或不是原曲时长");
            CheckCurrent();

            var header = new SnapshotHeader
            {
                Version = 1, Source = song.Source, Id = song.Id, ExternalId = song.ExternalId ?? "",
                MediaMid = song.MediaMid ?? "", DurationMs = song.DurationMs, ActualDurationMs = asset.DurationMs,
                Extension = actualExtension, PlainBytes = length, Digest = digest, Owner = owner, Fee = song.Fee,
                Name = Clip(song.Name) is { Length: > 0 } name ? name : $"歌曲 {song.Id}",
                Artists = Clip(song.Artists), Album = Clip(song.Album), CapturedAtUtc = DateTime.UtcNow,
                ChunkSize = ChunkSize, Salt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)),
                NoncePrefix = Convert.ToBase64String(RandomNumberGenerator.GetBytes(NoncePrefixSize))
            };
            ValidateHeader(header);

            await _io.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                CheckCurrent();
                if (await FindAsync(song, owner, ct).ConfigureAwait(false) != null)
                    return new(FreeSnapshotSaveStatus.Existing, length);
                await WriteSnapshotAsync(plainTemp, cipherTemp, header, ct).ConfigureAwait(false);
                cipherCreated = true;
                CheckCurrent();
                if (!EnsureCapacity(length, limitBytes, key, RoomForCache(length), scope))
                    return new(FreeSnapshotSaveStatus.Full, length);
                string final = Path.Combine(_root, Prefix + key + "-" + digest + SnapshotExtension);
                File.Move(cipherTemp, final, overwrite: true);
                cipherCreated = false;
                long stamp = 0;
                try
                {
                    File.SetLastWriteTimeUtc(final, DateTime.UtcNow);
                    stamp = File.GetLastWriteTimeUtc(final).Ticks;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                var entry = new SnapshotEntry(final, key, digest, header, HeaderBytes(header).Length, stamp)
                { CoverUrl = OfflineArtwork.ForTrack(song) };
                bool checkpoint;
                lock (_indexLock)
                {
                    if (_index.TryGetValue(key, out var previous)) CountEntry(previous, -1);
                    _index[key] = entry;
                    CountEntry(entry, 1);
                    _dirty = true;
                    checkpoint = ++_sinceCheckpoint == 32;
                }
                if (checkpoint) _ = Task.Run(FlushIndex);
                IndexChanged?.Invoke();
                if (pruneAfterSave) PruneCore(limitBytes, ct, scope);
                progress?.Report(100);
                return new(FreeSnapshotSaveStatus.Added, length);
            }
            finally { _io.Release(); }
        }
        finally
        {
            if (plainCreated) TryDelete(plainTemp);
            if (cipherCreated) TryDelete(cipherTemp);
            if (reserved != 0) transfers!.ReleaseDisk(reserved);
        }
    }

    private async Task WriteSnapshotAsync(string plainPath, string cipherPath, SnapshotHeader header,
        CancellationToken ct)
    {
        byte[] headerBytes = HeaderBytes(header);
        byte[] headerHash = SHA256.HashData(headerBytes);
        byte[] salt = Convert.FromBase64String(header.Salt);
        byte[] prefix = Convert.FromBase64String(header.NoncePrefix);
        byte[] fileKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, _key, KeySize, salt, KeyInfo);
        using var aes = new AesGcm(fileKey, TagSize);
        await using var input = new FileStream(plainPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var output = new FileStream(cipherPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await output.WriteAsync(Magic, ct).ConfigureAwait(false);
        byte[] lengthBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lengthBytes, headerBytes.Length);
        await output.WriteAsync(lengthBytes, ct).ConfigureAwait(false);
        await output.WriteAsync(headerBytes, ct).ConfigureAwait(false);

        byte[] plain = ArrayPool<byte>.Shared.Rent(ChunkSize);
        byte[] cipher = ArrayPool<byte>.Shared.Rent(ChunkSize);
        byte[] nonce = new byte[12];
        byte[] tag = new byte[TagSize];
        byte[] aad = new byte[37];
        headerHash.CopyTo(aad, 0);
        try
        {
            long remaining = header.PlainBytes;
            int index = 0;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                int chunk = (int)Math.Min(ChunkSize, remaining);
                await input.ReadExactlyAsync(plain.AsMemory(0, chunk), ct).ConfigureAwait(false);
                prefix.CopyTo(nonce, 0);
                BinaryPrimitives.WriteInt32LittleEndian(nonce.AsSpan(8), index);
                BinaryPrimitives.WriteInt32LittleEndian(aad.AsSpan(32), index);
                aad[36] = remaining <= chunk ? (byte)1 : (byte)0;
                aes.Encrypt(nonce, plain.AsSpan(0, chunk), cipher.AsSpan(0, chunk), tag, aad);
                BinaryPrimitives.WriteInt32LittleEndian(lengthBytes, chunk);
                await output.WriteAsync(lengthBytes, ct).ConfigureAwait(false);
                await output.WriteAsync(cipher.AsMemory(0, chunk), ct).ConfigureAwait(false);
                await output.WriteAsync(tag, ct).ConfigureAwait(false);
                remaining -= chunk;
                index++;
            }
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(plain);
            ArrayPool<byte>.Shared.Return(cipher);
            CryptographicOperations.ZeroMemory(fileKey);
        }
    }

    private static string DetectExtension(string path, string fallback)
    {
        using var stream = File.OpenRead(path);
        Span<byte> head = stackalloc byte[12];
        if (stream.Read(head) < 4) throw new InvalidDataException("音频文件头不完整");
        if (head[..4].SequenceEqual("fLaC"u8)) return ".flac";
        if (head[..4].SequenceEqual("OggS"u8)) return ".ogg";
        if (head.Length >= 8 && head[4..8].SequenceEqual("ftyp"u8)) return ".m4a";
        if (head[..3].SequenceEqual("ID3"u8) || head[0] == 0xff && (head[1] & 0xe0) == 0xe0) return ".mp3";
        throw new InvalidDataException("音频格式无法识别：" + fallback);
    }

    private bool EnoughSpace(long bytes) =>
        bytes > 0 && DriveAvailable() is long free && free >= Reserve && free - Reserve >= bytes;

    private long? DriveAvailable()
    {
        try
        {
            string root = Path.GetPathRoot(_root) ?? throw new IOException();
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private bool RoomForCache(long bytes) => EnoughSpace(bytes);

    // Called under _io after the replacement ciphertext has been produced. Old snapshots are
    // evicted least-recently-captured first, never a user download or the ordinary audio cache.
    private bool EnsureCapacity(long incomingBytes, long limitBytes, string keepKey, bool diskRoom, OfflineOwners scope)
    {
        if (incomingBytes <= 0 || incomingBytes > limitBytes || !diskRoom) return false;
        SnapshotEntry[] entries;
        long total;
        lock (_indexLock)
        {
            total = UsageFor(scope).Bytes;
            if (total + incomingBytes <= limitBytes) return true;
            entries = _index.Values.Where(e => MatchesOwner(e, scope)).ToArray();
        }
        foreach (var entry in entries.OrderBy(LastUse).ThenBy(entry => entry.Header.Id))
        {
            if (total + incomingBytes <= limitBytes) break;
            if (entry.Key == keepKey) continue;
            if (DeleteEntry(entry)) total -= entry.Header.PlainBytes;
        }
        return total + incomingBytes <= limitBytes;
    }

    private static DateTime LastUse(SnapshotEntry entry)
    {
        try { return File.GetLastWriteTimeUtc(entry.Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { return DateTime.MinValue; }
    }

    private bool DeleteEntry(SnapshotEntry entry)
    {
        try { File.Delete(entry.Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        RemoveIndexEntry(entry);
        return true;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal async Task<FreeSnapshotUsage> PruneAsync(int limitMb, OfflineOwners scope, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsAvailable) return default;
        await Ready.WaitAsync(ct).ConfigureAwait(false);
        await _io.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            PruneCore((long)Limit(limitMb) * 1024 * 1024, ct, scope);
            return UsageFor(scope);
        }
        finally { _io.Release(); }
    }

    private void PruneCore(long limitBytes, CancellationToken ct, OfflineOwners scope)
    {
        var entries = new List<SnapshotEntry>();
        lock (_indexLock) entries.AddRange(_index.Values.Where(e => MatchesOwner(e, scope)));
        long total = 0;
        foreach (var entry in entries.OrderByDescending(LastUse))
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(entry.Path);
            if (!info.Exists || info.Length != ExpectedFileLength(entry.HeaderLength, entry.Header) ||
                total + entry.Header.PlainBytes > limitBytes)
            {
                DeleteEntry(entry);
                continue;
            }
            total += entry.Header.PlainBytes;
        }
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-1);
            foreach (string part in Directory.EnumerateFiles(_root, Prefix + "*" + PartExtension))
                if (File.GetLastWriteTimeUtc(part) < cutoff) TryDelete(part);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal string? Materialize(TrackItem song, string owner, CancellationToken ct = default) =>
        OpenPlaybackFile(song, owner, ct);

    private string? OpenPlaybackFile(TrackItem song, string owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!IsAvailable || song.Source is not (MusicSource.Netease or MusicSource.QQ)) return null;
        Ready.Wait(ct);
        string key = CacheKey(song, owner);
        SnapshotEntry? entry;
        lock (_indexLock) _index.TryGetValue(key, out entry);
        if (entry == null) return null;
        _io.Wait(ct);
        string temp = Path.Combine(_tempDirectory, $"pts-play-{Guid.NewGuid():N}{entry.Header.Extension}");
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(entry.Path)) { RemoveIndexEntry(entry); return null; }
            using (var input = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                       65536, FileOptions.SequentialScan))
            {
                if (!TryReadHeader(input, out var header, out int storedHeaderLength) ||
                    storedHeaderLength != entry.HeaderLength || CacheKey(header) != key ||
                    header.Digest != entry.Digest) { DeleteEntry(entry); return null; }
                byte[] salt = Convert.FromBase64String(header.Salt);
                byte[] prefix = Convert.FromBase64String(header.NoncePrefix);
                byte[] fileKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, _key, KeySize, salt, KeyInfo);
                byte[] headerHash = SHA256.HashData(HeaderBytes(header));
                using var aes = new AesGcm(fileKey, TagSize);
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                try
                {
                    using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        65536, FileOptions.SequentialScan);
                    byte[] lengthBytes = new byte[4];
                    byte[] nonce = new byte[12];
                    byte[] tag = new byte[TagSize];
                    byte[] aad = new byte[37];
                    headerHash.CopyTo(aad, 0);
                    byte[] cipher = ArrayPool<byte>.Shared.Rent(ChunkSize);
                    byte[] plain = ArrayPool<byte>.Shared.Rent(ChunkSize);
                    try
                    {
                        long remaining = header.PlainBytes;
                        int index = 0, totalChunks = (int)((header.PlainBytes + ChunkSize - 1) / ChunkSize);
                        while (remaining > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            input.ReadExactly(lengthBytes);
                            int chunk = BinaryPrimitives.ReadInt32LittleEndian(lengthBytes);
                            int expected = (int)Math.Min(ChunkSize, remaining);
                            if (chunk != expected || chunk <= 0) throw new InvalidDataException("音频分块长度无效");
                            input.ReadExactly(cipher.AsSpan(0, chunk));
                            input.ReadExactly(tag);
                            prefix.CopyTo(nonce, 0);
                            BinaryPrimitives.WriteInt32LittleEndian(nonce.AsSpan(8), index);
                            BinaryPrimitives.WriteInt32LittleEndian(aad.AsSpan(32), index);
                            aad[36] = index == totalChunks - 1 ? (byte)1 : (byte)0;
                            try
                            {
                                aes.Decrypt(nonce, cipher.AsSpan(0, chunk), tag, plain.AsSpan(0, chunk), aad);
                            }
                            catch (CryptographicException ex)
                            {
                                throw new InvalidDataException("音频分块认证失败", ex);
                            }
                            output.Write(plain, 0, chunk);
                            hasher.AppendData(plain, 0, chunk);
                            remaining -= chunk;
                            index++;
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(cipher);
                        ArrayPool<byte>.Shared.Return(plain);
                    }
                    output.Flush(flushToDisk: false);
                }
                finally { CryptographicOperations.ZeroMemory(fileKey); }
                if (input.Position != input.Length ||
                    !string.Equals(Convert.ToHexString(hasher.GetHashAndReset()), entry.Digest,
                        StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("音频摘要与快照清单不一致");
            }
            try { File.SetLastWriteTimeUtc(entry.Path, DateTime.UtcNow); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return temp;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or CryptographicException or
                                       JsonException or FormatException)
        {
            TryDelete(temp);
            DeleteEntry(entry);
            return null;
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
        finally { _io.Release(); }
    }

    private void RemoveIndexEntry(SnapshotEntry entry)
    {
        lock (_indexLock)
        {
            if (!_index.TryGetValue(entry.Key, out var current) || !ReferenceEquals(current, entry)) return;
            _index.Remove(entry.Key);
            CountEntry(entry, -1);
            _dirty = true;
        }
        IndexChanged?.Invoke();
    }

    internal List<TrackItem> ListOffline(OfflineOwners owners, CancellationToken ct = default)
    {
        Ready.Wait(ct);
        var tracks = new List<TrackItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        SnapshotEntry[] entries;
        lock (_indexLock) entries = _index.Values.ToArray();
        foreach (var entry in entries.OrderByDescending(e => e.Header.CapturedAtUtc))
        {
            ct.ThrowIfCancellationRequested();
            var h = entry.Header;
            string owner = h.Source == MusicSource.QQ ? owners.Qq : owners.Netease;
            if (h.Source is not (MusicSource.Netease or MusicSource.QQ) || !Extensions.Contains(h.Extension) ||
                owner != h.Owner ||
                !File.Exists(entry.Path) || !seen.Add(entry.Key)) continue;
            var track = new TrackItem
            {
                OfflineOnly = true, Source = h.Source, Id = h.Id, ExternalId = h.ExternalId ?? "",
                MediaMid = h.MediaMid ?? "", DurationMs = h.DurationMs, Name = h.Name ?? "",
                Artists = h.Artists ?? "", Album = h.Album ?? "", Fee = h.Fee,
                CoverUrl = entry.CoverUrl
            };
            if (ListenProbe.CanCheck(track)) tracks.Add(track);
        }
        return tracks;
    }

    private static bool MatchesOwner(SnapshotEntry entry, OfflineOwners owners)
    {
        var h = entry.Header;
        if (h.Source is not (MusicSource.QQ or MusicSource.Netease)) return false;
        string owner = owners.For(h.Source);
        return !string.IsNullOrEmpty(owner) && owner != "guest" && owner == h.Owner;
    }

    internal FreeSnapshotUsage UsageFor(OfflineOwners owners)
    {
        FreeSnapshotUsage Lookup(MusicSource source, string owner) =>
            string.IsNullOrEmpty(owner) || owner == "guest" ? default : _usage.GetValueOrDefault((source, owner));
        lock (_indexLock)
        {
            var ne = Lookup(MusicSource.Netease, owners.Netease);
            var qq = Lookup(MusicSource.QQ, owners.Qq);
            return new(ne.Count + qq.Count, ne.Bytes + qq.Bytes);
        }
    }

    // The shared directory can contain other accounts and unrecognised files.
    // Only remove indexed entries for the owners selected at click time.
    // Storage management needs only aggregate usage, never other accounts' song lists.
    internal (string Owner, FreeSnapshotUsage Usage)[] OtherAccountUsage(MusicSource source, string current)
    {
        if (source is not (MusicSource.QQ or MusicSource.Netease) || current is not { Length: 64 }) return [];
        lock (_indexLock)
        {
            if (_usage.Count == 0) return [];
            return _usage.Where(pair => pair.Key.Item1 == source && pair.Key.Item2 != current &&
                    pair.Key.Item2.Length == 64 && pair.Key.Item2.All(char.IsAsciiHexDigit) && pair.Value.Count > 0)
                .OrderBy(pair => pair.Key.Item2, StringComparer.Ordinal)
                .Select(pair => (pair.Key.Item2, pair.Value)).ToArray();
        }
    }

    internal int ClearFor(OfflineOwners owners)
    {
        if (!IsAvailable) return 0;
        Ready.GetAwaiter().GetResult();
        _io.Wait();
        try
        {
            SnapshotEntry[] entries;
            lock (_indexLock) entries = _index.Values.Where(e => MatchesOwner(e, owners)).ToArray();
            int failed = 0;
            foreach (var entry in entries)
                if (!DeleteEntry(entry)) failed++;
            FlushIndex();
            return failed;
        }
        finally { _io.Release(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWatching();
        _io.Dispose();
        CryptographicOperations.ZeroMemory(_key);
    }

    private sealed class SnapshotHeader
    {
        public int Version { get; set; }
        public MusicSource Source { get; set; }
        public long Id { get; set; }
        public string ExternalId { get; set; } = "";
        public string MediaMid { get; set; } = "";
        public long DurationMs { get; set; }
        public long ActualDurationMs { get; set; }
        public string Extension { get; set; } = "";
        public long PlainBytes { get; set; }
        public string Digest { get; set; } = "";
        public string Owner { get; set; } = "";
        public int Fee { get; set; }
        public string Name { get; set; } = "";
        public string Artists { get; set; } = "";
        public string Album { get; set; } = "";
        public DateTime CapturedAtUtc { get; set; }
        public int ChunkSize { get; set; }
        public string Salt { get; set; } = "";
        public string NoncePrefix { get; set; } = "";
    }

    private sealed record SnapshotEntry(string Path, string Key, string Digest, SnapshotHeader Header, int HeaderLength, long Stamp = 0)
    {
        // Mutable index metadata only. The audio file and its authenticated header stay unchanged.
        public string CoverUrl { get; set; } = "";
    }
}
