using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// A device playlist has no platform destination or cloud operation. Only song references are persisted.
internal sealed record DeviceList(Guid Key, string Name, List<SavedTrackSnapshot> Songs);
internal sealed record DeviceBook(int Format, List<DeviceList> Lists);
internal sealed class DevicePlaylistStore(string path)
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 10
    };
    private readonly SemaphoreSlim gate = new(1);
    private DeviceBook? current;
    private byte[]? revision;

    internal static string Key(TrackItem song) => song.IsLocal
        ? $"L/{song.Id}" : song.Source == MusicSource.QQ && !string.IsNullOrEmpty(song.ExternalId)
        ? "Q/" + song.ExternalId : $"{song.Source}/{song.Id}/{song.CloudOwnerId}/{song.CloudSongId}";

    internal static DeviceList Append(DeviceList original, IEnumerable<TrackItem> input)
    {
        var seen = original.Songs.Select(t => Key(t.ToTrackItem())).ToHashSet(StringComparer.Ordinal);
        var songs = new List<SavedTrackSnapshot>(original.Songs);
        foreach (var t in input)
        {
            if (!seen.Add(Key(t))) continue;
            var add = SavedTrackSnapshot.FromTrack(t);
            add.IsImported = false;
            if (t.IsLocal) add.CoverUrl = "";
            songs.Add(add);
        }
        return original with { Songs = songs };
    }

    internal static DeviceBook Merge(DeviceBook existing, DeviceBook incoming)
    {
        var result = existing.Lists.ToList();
        var used = existing.Lists.Select(p => p.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string ImportedName(string name)
        {
            name = name.Trim();
            if (used.Add(name)) return name;
            for (int n = 2; ; n++)
            {
                string suffix = $" ({n})";
                var candidate = TextLimits.Prefix(name, 40 - suffix.Length).TrimEnd() + suffix;
                if (used.Add(candidate)) return candidate;
            }
        }
        foreach (var list in incoming.Lists)
        {
            int i = result.FindIndex(p => p.Key == list.Key);
            if (i < 0) result.Add(list with { Name = ImportedName(list.Name) });
            else result[i] = Append(result[i], list.Songs.Select(s => s.ToTrackItem()));
        }
        return new(1, result);
    }

    private static bool InvalidField(string value, int limit) => value.Length > limit || value.Any(char.IsControl);

    private static DeviceBook Validate(DeviceBook? doc)
    {
        if (doc is not { Format: 1, Lists.Count: <= 500 }) throw new InvalidDataException();
        var keys = new HashSet<Guid>();
        foreach (var list in doc.Lists)
        {
            if (list == null || list.Key == Guid.Empty || !keys.Add(list.Key) || string.IsNullOrWhiteSpace(list.Name)
                || list.Name.Length > 40 || list.Name.Any(char.IsControl) || list.Songs is not { Count: <= 20000 })
                throw new InvalidDataException();
            var seen = new HashSet<string>();
            foreach (var t in list.Songs)
            {
                if (t == null || !Enum.IsDefined(t.Source) || t.Id == 0 || t.DurationMs < 0 || t.DurationMs > 604800000 ||
                    string.IsNullOrWhiteSpace(t.Name) || t.Name.Length > 1024 || t.Artists == null || t.Album == null ||
                    t.ExternalId == null || t.MediaMid == null || t.LocalFilePath == null || t.CoverUrl == null ||
                    t.ExternalArtistId == null || t.PrimaryArtistName == null || t.ExternalAlbumId == null ||
                    InvalidField(t.Artists, 4096) || InvalidField(t.Album, 2048) || InvalidField(t.MediaMid, 256) ||
                    InvalidField(t.ExternalArtistId, 256) || InvalidField(t.PrimaryArtistName, 1024) ||
                    InvalidField(t.ExternalAlbumId, 256) || InvalidField(t.CoverUrl, 4096) ||
                    t.CloudOwnerId < 0 || t.CloudSongId < 0 || (t.CloudSongId == 0) != (t.CloudOwnerId == 0) ||
                    (t.Source != MusicSource.Netease && t.CloudSongId != 0) || !seen.Add(Key(t.ToTrackItem())))
                    throw new InvalidDataException();
            }
        }
        return doc;
    }

    private static async Task<byte[]?> ReadContent(string file, bool allowMissing)
    {
        try
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 32768, true);
            if (stream.Length is <= 0 or > MaxBytes) throw new InvalidDataException();
            var bytes = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(bytes).ConfigureAwait(false);
            return bytes;
        }
        catch (IOException ex) when (allowMissing && ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static DeviceBook Decode(byte[] bytes) =>
        Validate(JsonSerializer.Deserialize<DeviceBook>(bytes, Options));

    private static byte[]? Revision(byte[]? contents) => contents == null ? null : SHA256.HashData(contents);

    internal async Task<DeviceBook> Load()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var bytes = await ReadContent(path, allowMissing: true).ConfigureAwait(false);
            var stamp = Revision(bytes);
            if (current != null && revision.AsSpan().SequenceEqual(stamp)) return current;
            current = bytes == null ? new(1, []) : Decode(bytes);
            revision = stamp;
            return current;
        }
        finally { gate.Release(); }
    }

    internal async Task Save(DeviceBook previous, DeviceBook book)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(previous, current)) throw new IOException("歌单已变化");
            // Serialize commits across instances. A different copy, deletion or damaged
            // file must be reopened explicitly, even if length and timestamp match.
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var lockPath = path + ".lock";
            var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            try
            {
                revision = await Write(path, book, revision).ConfigureAwait(false);
                current = book;
            }
            finally
            {
                lease.Dispose();
                // On Windows another instance's open lease denies deletion.
                try { File.Delete(lockPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        finally { gate.Release(); }
    }

    private static async Task<byte[]> Write(string file, DeviceBook doc, byte[]? expected)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Validate(doc), Options);
        if (bytes.Length > MaxBytes) throw new InvalidDataException();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await output.WriteAsync(bytes).ConfigureAwait(false);
                output.Flush(true);
            }
            var stamp = SHA256.HashData(bytes);
            if (expected == null) File.Move(tmp, file, overwrite: false);
            else
            {
                var actual = Revision(await ReadContent(file, allowMissing: true).ConfigureAwait(false));
                if (!expected.AsSpan().SequenceEqual(actual)) throw new IOException("本机歌单文件已变化");
                File.Replace(tmp, file, null);
            }
            return stamp;
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    // No absolute paths, artwork URLs for local files, account credentials or audio in portable backups.
    internal static Task Export(string file, DeviceBook book) => Write(file, new(1, book.Lists.Select(p =>
        p with { Songs = p.Songs.Select(t =>
        {
            var row = SavedTrackSnapshot.FromTrack(t.ToTrackItem());
            row.LocalFilePath = "";
            if (row.Source == MusicSource.Local) row.CoverUrl = "";
            return row;
        }).ToList() }).ToList()), expected: null);

    internal static async Task<(DeviceBook Book, int Skipped)> Preview(string file, IEnumerable<TrackItem> library, long account)
    {
        var local = library.DistinctBy(t => t.Id).ToDictionary(t => t.Id);
        var doc = Decode((await ReadContent(file, allowMissing: false).ConfigureAwait(false))!);
        int skipped = 0;
        foreach (var p in doc.Lists)
        {
            List<SavedTrackSnapshot> rows = [];
            foreach (var t in p.Songs)
            {
                if (t.LocalFilePath.Length != 0) throw new InvalidDataException();
                if (t.Source == MusicSource.Local)
                {
                    if (local.TryGetValue(t.Id, out var known)) rows.Add(SavedTrackSnapshot.FromTrack(known));
                    else skipped++;
                    continue;
                }
                if (t.CloudOwnerId != 0 && t.CloudOwnerId != account) { skipped++; continue; }
                if (t.Source == MusicSource.QQ && (t.ExternalId.Length is 0 or > 128 ||
                    !t.ExternalId.All(char.IsAsciiLetterOrDigit) || !t.MediaMid.All(char.IsAsciiLetterOrDigit)))
                    throw new InvalidDataException();
                if (t.Source == MusicSource.Netease && t.Id <= 0) throw new InvalidDataException();
                t.CoverUrl = OfflineArtwork.PublicCover(t.Source, t.CoverUrl);
                t.IsImported = false;
                rows.Add(t);
            }
            p.Songs.Clear();
            p.Songs.AddRange(rows);
        }
        return (doc, skipped);
    }
}
