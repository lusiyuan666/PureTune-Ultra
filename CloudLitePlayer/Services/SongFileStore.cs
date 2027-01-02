using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using CloudLitePlayer.Models;
using ManagedBass;

namespace CloudLitePlayer.Services;

internal sealed class SongCacheFullException() : IOException("播放缓存空间不足，已保留现有歌曲");
internal sealed record SongSaveResult(string Path, bool Existed);
internal readonly record struct SongCacheUsage(int Count, long Bytes);

/// <summary>Explicit standard-quality saves. The cache holds only permitted public files.
/// It is separate from the local library, image cache and transient decoder buffers.</summary>
internal sealed partial class SongFileStore(string dataDirectory)
{
    private const string Prefix = "pt1-";
    private const string CacheExtension = ".ptcache";
    private const string PartExtension = ".ptpart";
    private readonly SemaphoreSlim _singleCommit = new(1, 1);
    private static readonly HashSet<char> BadCharacters = new(Path.GetInvalidFileNameChars());
    private readonly string _cache = Path.Combine(dataDirectory, "AudioCache");
    internal string DefaultFolder { get; } = Path.Combine(dataDirectory, "Downloads");
    internal const int MaximumMb = 100 * 1024;
    internal const long Reserve = 1024L * 1024 * 1024;
    internal static int Limit(int value) => value is 0 or >= 256 and <= MaximumMb ? value : 512;

    internal static bool EnoughSpace(long available, long bytes) =>
        bytes > 0 && available >= Reserve && available - Reserve >= bytes;

    internal bool RoomForCache(long bytes)
    {
        string root = Path.GetPathRoot(Path.GetFullPath(_cache)) ?? throw new IOException();
        return EnoughSpace(new DriveInfo(root).AvailableFreeSpace, bytes);
    }

    internal static string LocalFolder(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith('\\') || folder.StartsWith('/'))
            throw new IOException("请选择本机目录");
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (folder.Length < 3 || !char.IsAsciiLetter(folder[0]) || folder[1] != ':' || folder[2] != '\\')
            throw new IOException("请选择本机目录");
        return folder;
    }

    internal string DownloadFolder(string? selected)
    {
        string folder = LocalFolder(string.IsNullOrWhiteSpace(selected) ? DefaultFolder : selected);
        if (folder.Equals(_cache, StringComparison.OrdinalIgnoreCase) ||
            folder.StartsWith(_cache + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("下载目录不能放在播放缓存内");
        return folder;
    }

    internal static string FileTitle(TrackItem track)
    {
        var title = $"{track.Name} - {track.Artists}".Normalize(NormalizationForm.FormC);
        var safe = new StringBuilder();
        foreach (Rune rune in title.EnumerateRunes())
        {
            if (safe.Length + rune.Utf16SequenceLength > 108) break;
            if (rune.IsBmp && (BadCharacters.Contains((char)rune.Value) || char.IsControl((char)rune.Value)))
                safe.Append('_');
            else if (Rune.GetUnicodeCategory(rune) != System.Globalization.UnicodeCategory.Format)
                safe.Append(rune.ToString());
        }
        var stem = safe.ToString().Trim(' ', '.', '-');
        if (stem.Length == 0) stem = $"歌曲 {track.Id}";
        string device = stem.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (device is "CON" or "PRN" or "AUX" or "NUL" or "CLOCK$" or "CONIN$" or "CONOUT$" ||
            device.Length == 4 && device[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(device[3]))
            stem = "_" + stem;
        return stem;
    }

    internal static string CacheKey(TrackItem track, string owner = "guest") =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"standard|{owner}|{(int)track.Source}|{track.Id}|{track.ExternalId}|{track.MediaMid}|{track.DurationMs}"))));

    private static bool Owned(FileInfo file) => Owned(file, CacheExtension);

    private static bool Owned(FileInfo file, string extension)
    {
        string s = file.Name;
        return s.Length == Prefix.Length + 64 + 1 + 64 + extension.Length &&
            s.StartsWith(Prefix, StringComparison.Ordinal) && s[Prefix.Length + 64] == '-' &&
            s.EndsWith(extension, StringComparison.Ordinal) &&
            s.AsSpan(Prefix.Length, 64).IndexOfAnyExcept("0123456789ABCDEF") < 0 &&
            s.AsSpan(Prefix.Length + 65, 64).IndexOfAnyExcept("0123456789ABCDEF") < 0 &&
            !file.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void CheckFolder(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("目录是链接，请更换保存位置");
    }

    private static void RemoveInterruptedTransfers(string path)
    {
        foreach (var part in new DirectoryInfo(path).EnumerateFiles(Prefix + "*" + PartExtension))
        {
            var leaf = Path.GetFileNameWithoutExtension(part.Name);
            if (leaf.StartsWith(Prefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(leaf[Prefix.Length..], "N", out _) &&
                !part.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                DateTime.UtcNow - part.LastWriteTimeUtc > TimeSpan.FromDays(1))
                TryDelete(part.FullName);
        }
    }

    // Only files with our generated names in the private cache can be evicted.
    // Turning caching off or lowering its limit must never behave like an explicit clear.
    internal SongCacheUsage MeasureCache() => ScanCache(clear: false);
    internal SongCacheUsage ClearCache()
    {
        _singleCommit.Wait();
        try { return ScanCache(clear: true); }
        finally { _singleCommit.Release(); }
    }

    private SongCacheUsage ScanCache(bool clear)
    {
        if (!Directory.Exists(_cache)) return default;
        CheckFolder(_cache);
        RemoveInterruptedTransfers(_cache);
        CleanOrphanMetadata();
        long total = 0;
        int count = 0;
        foreach (var entry in new DirectoryInfo(_cache).EnumerateFiles(Prefix + "*" + CacheExtension).Where(Owned))
        {
            if (clear)
            {
                RemoveCachedFile(entry);
                entry.Refresh();
                if (!entry.Exists) continue;
            }
            count++;
            total += entry.Length;
        }
        return new(count, total);
    }

    private void CheckCapacity(long incoming, int limitMb)
    {
        long remaining = Limit(limitMb) * 1048576L - incoming;
        if (remaining < 0) throw new SongCacheFullException();
        foreach (var file in new DirectoryInfo(_cache).EnumerateFiles(Prefix + "*" + CacheExtension).Where(Owned))
            if ((remaining -= file.Length) < 0) throw new SongCacheFullException();
    }

    private static async Task<string> DigestAsync(string file, CancellationToken ct)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.SequentialScan | FileOptions.Asynchronous);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }

    internal async Task<string?> FindAsync(TrackItem song, CancellationToken ct, string owner = "guest")
    {
        ct.ThrowIfCancellationRequested();
        if (!PublicSongFile.Supported(song) || song.Fee != 0 || !Directory.Exists(_cache)) return null;
        CheckFolder(_cache);
        var prefix = Prefix + CacheKey(song, owner) + "-";
        foreach (var entry in new DirectoryInfo(_cache).EnumerateFiles(prefix + "*" + CacheExtension).Where(Owned))
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Length is <= 1024 or > PublicSongFile.MaxBytes ||
                entry.Name.Substring(prefix.Length, 64) != await DigestAsync(entry.FullName, ct).ConfigureAwait(false))
            {
                RemoveCachedFile(entry);
                continue;
            }
            return entry.FullName;
        }
        return null;
    }

    internal static bool CanUseCache(TrackItem song, PlaybackResolution playback) =>
        PublicSongFile.Supported(song) && song.Fee == 0 && playback.Key.IsTrack(song) &&
        playback.Key.Source == playback.Key.AudioSource && playback.ActualQuality == AudioQuality.Standard &&
        !string.IsNullOrEmpty(playback.Url);

    internal static bool ValidateAudio(string path, string extension, long expected)
    {
        using (var input = File.OpenRead(path))
        {
            Span<byte> head = stackalloc byte[12];
            input.ReadExactly(head);
            if (!MatchesHeader(head, extension)) return false;
        }
        return DecodeAudio(path, extension, expected);
    }

    internal static bool MatchesHeader(ReadOnlySpan<byte> head, string extension) => head.Length >= 12 && !(extension switch
            {
                ".m4a" => !head[4..8].SequenceEqual("ftyp"u8),
                ".mp3" => !head[..3].SequenceEqual("ID3"u8) && !(head[0] == 0xff && (head[1] & 0xe0) == 0xe0),
                ".flac" => !head[..4].SequenceEqual("fLaC"u8),
                ".ogg" => !head[..4].SequenceEqual("OggS"u8),
                _ => true
            });

    private static readonly object ValidationPluginLock = new();
    private static bool DecodeAudio(string path, string extension, long expected)
    {
        if (!Bass.Init(0, 44100, DeviceInitFlags.Default) && Bass.LastError != Errors.Already) return false;
        Bass.CurrentDevice = 0;
        if (extension is not (".flac" or ".ogg")) return CheckDuration(path, expected);
        lock (ValidationPluginLock)
        {
            // BASS reports Already when the playback engine owns the plugin.
            int plugin = extension switch
            {
                ".flac" => BassGaplessEngine.LoadDecoder("bassflac.dll"),
                ".ogg" => BassGaplessEngine.LoadDecoder("bassopus.dll"),
                _ => 0
            };
            try { return CheckDuration(path, expected); }
            finally { if (plugin != 0) Bass.PluginFree(plugin); }
        }
    }

    private static bool CheckDuration(string path, long expected)
    {
        int handle = Bass.CreateStream(path, 0, 0, BassFlags.Decode | BassFlags.Prescan);
        if (handle == 0) return false;
        try
        {
            long bytes = Bass.ChannelGetLength(handle, PositionFlags.Bytes);
            double ms = Bass.ChannelBytes2Seconds(handle, bytes) * 1000;
            return double.IsFinite(ms) && PublicSongFile.Matches(expected, (long)Math.Round(ms));
        }
        finally { Bass.StreamFree(handle); }
    }

    internal async Task<SongSaveResult> SaveAsync(TrackItem song, PublicSongFile asset, bool cache,
        string? directory, int limitMb, Func<Uri, CancellationToken, Task<HttpResponseMessage>> fetch,
        Func<bool> current, IProgress<int>? progress, CancellationToken ct,
        string owner = "guest", SemaphoreSlim? commitGate = null, CacheTransfers? transfers = null)
    {
        void CheckCurrent()
        {
            ct.ThrowIfCancellationRequested();
            if (!current()) throw new OperationCanceledException("播放账号已切换");
        }
        CheckCurrent();
        if (!PublicSongFile.Supported(song) || song.Fee != 0 || asset.Address.Scheme != Uri.UriSchemeHttps ||
            asset.Extension is not (".mp3" or ".m4a") || asset.Bytes is <= 1024 or > PublicSongFile.MaxBytes ||
            !PublicSongFile.Matches(song.DurationMs, asset.DurationMs))
            throw new InvalidDataException("没有取得可保存的完整音频");
        string folder = cache ? _cache : DownloadFolder(directory);
        Directory.CreateDirectory(folder);
        CheckFolder(folder);
        if (commitGate == null) RemoveInterruptedTransfers(folder); // Batch setup already cleaned these.
        if (cache && await FindAsync(song, ct, owner).ConfigureAwait(false) is { } hit)
        {
            CheckCurrent();
            EnsureMetadata(hit, song);
            return new(hit, true);
        }
        // A batch has already reserved its budget before fetching. Recheck at commit below.
        if (cache && commitGate == null) CheckCapacity(asset.Bytes, limitMb);
        if (cache && !RoomForCache(asset.Bytes)) throw new IOException("缓存盘需要保留 1 GB 可用空间");
        string tmp = Path.Combine(folder, Prefix + Guid.NewGuid().ToString("N") + PartExtension);
        bool created = false, commitHeld = false, singleHeld = false;
        try
        {
            string digest;
            using (var response = await fetch(asset.Address, ct).ConfigureAwait(false))
            {
                var headers = response.Content.Headers;
                if (response.StatusCode != HttpStatusCode.OK || headers.ContentLength != asset.Bytes ||
                    headers.ContentRange != null || headers.ContentEncoding.Count != 0 ||
                    headers.ContentType?.MediaType is string mime &&
                    !mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) &&
                    mime != "application/octet-stream")
                    throw new InvalidDataException("音频长度或类型与平台声明不符");
                CheckCurrent();
                await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                created = true;
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] bytes = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    long written = 0;
                    int lastPercent = -1;
                    while (written < asset.Bytes)
                    {
                        int read = await input.ReadAsync(bytes.AsMemory(0, (int)Math.Min(bytes.Length, asset.Bytes - written)), ct)
                            .ConfigureAwait(false);
                        if (read == 0) throw new InvalidDataException("连接提前结束");
                        await output.WriteAsync(bytes.AsMemory(0, read), ct).ConfigureAwait(false);
                        hasher.AppendData(bytes, 0, read);
                        written += read;
                        int percent = (int)(written * 99 / asset.Bytes);
                        if (percent != lastPercent) progress?.Report(lastPercent = percent);
                    }
                    if (await input.ReadAsync(bytes.AsMemory(0, 1), ct).ConfigureAwait(false) != 0)
                        throw new InvalidDataException("音频数据超过声明长度");
                    digest = Convert.ToHexString(hasher.GetHashAndReset());
                }
                finally { ArrayPool<byte>.Shared.Return(bytes); }
            }
            CheckCurrent();
            if (!(transfers == null ? ValidateAudio(tmp, asset.Extension, asset.DurationMs) :
                await transfers.ValidateAsync(() => ValidateAudio(tmp, asset.Extension, asset.DurationMs), ct).ConfigureAwait(false)))
                throw new InvalidDataException("音频无法读取或时长不完整");
            // Transfer and validation can overlap. Publish the final pair only while
            // pruning/clearing is excluded, then release before the next download.
            if (commitGate != null && commitGate != _singleCommit)
            {
                await commitGate.WaitAsync(ct).ConfigureAwait(false);
                commitHeld = true;
                CheckCurrent();
            }
            await _singleCommit.WaitAsync(ct).ConfigureAwait(false);
            singleHeld = true;
            string title = cache ? Prefix + CacheKey(song, owner) + "-" + digest : FileTitle(song);
            for (int i = 1; i <= 100; i++)
            {
                string name = cache ? title + CacheExtension : title + (i == 1 ? "" : $" ({i})") + asset.Extension;
                string output = Path.Combine(folder, name);
                CheckCurrent();
                if (File.Exists(output))
                {
                    var info = new FileInfo(output);
                    if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.Length == asset.Bytes &&
                        await DigestAsync(output, ct).ConfigureAwait(false) == digest)
                    {
                        CheckCurrent();
                        if (cache) EnsureMetadata(output, song);
                    return new(output, true);
                    }
                    if (cache) throw new IOException("同名缓存正在使用");
                    continue;
                }
                CheckCurrent();
                if (cache) CheckCapacity(asset.Bytes, limitMb);
                CheckCurrent();
                File.Move(tmp, output, overwrite: false);
                created = false;
                if (cache)
                {
                    try
                    {
                        CheckCurrent();
                        EnsureMetadata(output, song);
                        CheckCurrent();
                    }
                    catch
                    {
                        RemoveCachedFile(new FileInfo(output));
                        throw;
                    }
                }
                progress?.Report(100);
                return new(output, false);
            }
            throw new IOException("同名文件过多，请更换下载目录");
        }
        finally
        {
            if (singleHeld) _singleCommit.Release();
            if (commitHeld) commitGate!.Release();
            if (created) TryDelete(tmp);
        }
    }
}
