using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal readonly record struct PlaylistOwner(MusicSource Platform, string User, long Playlist)
{
    public string Filename => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{Platform}:{User}:{Playlist}"))) + ".json";
}

// Never pass this type to a cloud writer. Only source metadata and neighbouring cloud
// IDs are saved. Rebuilding an overlay cannot change the order of native rows.
internal sealed record ImportedTrack(SavedTrackSnapshot Song, long? Previous = null, long? Next = null)
{
    internal static List<TrackItem> Merge(List<TrackItem> native, IReadOnlyList<ImportedTrack> rows)
    {
        if (rows.Count == 0) return native;
        var positions = new Dictionary<long, int>(native.Count);
        for (int i = 0; i < native.Count; i++) positions.TryAdd(native[i].Id, i);
        var slots = new Dictionary<int, List<TrackItem>>();
        foreach (var row in rows)
        {
            int slot = 0;
            if (row.Next is long next && positions.TryGetValue(next, out int right)) slot = right;
            else if (row.Previous is long previous && positions.TryGetValue(previous, out int left)) slot = left + 1;
            if (!slots.TryGetValue(slot, out var group)) slots[slot] = group = [];
            var song = row.Song.ToTrackItem();
            song.IsImported = true;
            group.Add(song);
        }
        List<TrackItem> merged = new(native.Count + rows.Count);
        for (int i = 0; i <= native.Count; i++)
        {
            if (slots.TryGetValue(i, out var group)) merged.AddRange(group);
            if (i < native.Count) merged.Add(native[i]);
        }
        return merged;
    }

    internal static ImportedTrack[] Capture(IReadOnlyList<TrackItem> songs, MusicSource native)
    {
        List<ImportedTrack> rows = [];
        long? previous = null;
        int start = 0;
        foreach (var song in songs)
        {
            if (song.Source != native)
                rows.Add(new(SavedTrackSnapshot.FromTrack(song), previous));
            else
            {
                for (; start < rows.Count; start++) rows[start] = rows[start] with { Next = song.Id };
                previous = song.Id;
            }
        }
        return rows.ToArray();
    }
}

internal sealed class CrossPlaylistStore(string directory)
{
    private readonly SemaphoreSlim _gate = new(1);
    internal sealed record Snapshot(ImportedTrack[] Rows, long[] NativeOrder, long PlaylistId = 0, string? Name = null, MusicSource? Platform = null);
    private readonly Dictionary<PlaylistOwner, Snapshot> _loaded = [];

    // Sort only surviving IDs. Newly added server songs keep their slots. Never mutate cached cloud tracks.
    internal static List<TrackItem> ApplyNativeOrder(List<TrackItem> server, long[] order)
    {
        if (order.Length == 0 || server.Count < 2) return server;
        var available = new Dictionary<long, TrackItem>(server.Count);
        foreach (var track in server)
            if (!available.TryAdd(track.Id, track)) return server;
        var arranged = new List<TrackItem>(server.Count);
        foreach (var id in order)
            if (available.Remove(id, out var song)) arranged.Add(song);
        if (arranged.Count < 2) return server;
        int cursor = 0;
        return server.Select(t => available.ContainsKey(t.Id) ? t : arranged[cursor++]).ToList();
    }

    private static Snapshot ReadFile(string file)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(file));
        // v1.2.14 stored just the array of imports.
        var snapshot = json.RootElement.ValueKind == JsonValueKind.Array
            ? new Snapshot(json.RootElement.Deserialize<ImportedTrack[]>() ?? throw new InvalidDataException(), [])
            : json.RootElement.Deserialize<Snapshot>();
        if (snapshot?.Rows == null || snapshot.NativeOrder == null || snapshot.NativeOrder.Contains(0) ||
            snapshot.NativeOrder.Distinct().Count() != snapshot.NativeOrder.Length)
            throw new InvalidDataException();
        return snapshot;
    }


    private static bool Valid(PlaylistOwner key, SavedTrackSnapshot row) =>
        key.Platform is MusicSource.QQ or MusicSource.Netease && key.User.Length > 0 && key.Playlist != 0 &&
        row.Source != key.Platform && row.Id != 0 &&
        (row.Source == MusicSource.Local ? IsFileReference(row) :
            string.IsNullOrEmpty(row.LocalFilePath) && (row.Source == MusicSource.QQ
                ? !string.IsNullOrWhiteSpace(row.ExternalId) : row.Source == MusicSource.Netease && row.Id > 0));

    // Keep missing files removable. Never open the media file while composing the playlist.
    private static bool IsFileReference(SavedTrackSnapshot row)
    {
        var path = row.LocalFilePath;
        return !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
            !path.StartsWith(@"\\.\", StringComparison.Ordinal) &&
            LocalMusicLibraryService.SupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase) &&
            LocalMusicLibraryService.GetStableId(path) == row.Id;
    }

    private Snapshot Read(PlaylistOwner key)
    {
        if (_loaded.TryGetValue(key, out var current)) return current;
        string file = Path.Combine(directory, key.Filename);
        var state = File.Exists(file) ? ReadFile(file) : new Snapshot([], []);
        if (state.Platform != null && state.Platform != key.Platform ||
            state.Rows.Any(x => x?.Song == null || !Valid(key, x.Song)) ||
            (state.PlaylistId != 0 && state.PlaylistId != key.Playlist)) throw new InvalidDataException();
        return _loaded[key] = state;
    }

    public Task<Snapshot> LoadSnapshotAsync(PlaylistOwner key) => RunAsync(key, null, null, null);

    public async Task<ImportedTrack[]> LoadAsync(PlaylistOwner key) =>
        (await LoadSnapshotAsync(key).ConfigureAwait(false)).Rows;

    public Task<ImportedTrack[]> ChangeAsync(PlaylistOwner key, IEnumerable<TrackItem> tracks, bool remove, string? name = null)
    {
        var songs = tracks.Select(SavedTrackSnapshot.FromTrack).ToArray();
        return TransactionAsync(key, before =>
        {
            if (songs.Any(s => !Valid(key, s))) throw new InvalidDataException();
            if (remove)
            {
                var removed = songs.Select(s => (s.Source, s.Id)).ToHashSet();
                return before.Where(r => !removed.Contains((r.Song.Source, r.Song.Id))).ToArray();
            }
            var seen = before.Select(r => (r.Song.Source, r.Song.Id)).ToHashSet();
            var added = songs.Where(t => seen.Add((t.Source, t.Id))).Select(s => new ImportedTrack(s));
            return added.Concat(before).ToArray();
        }, name: name);
    }

    public Task<ImportedTrack[]> OrderAsync(PlaylistOwner key, ImportedTrack[] order, long[]? nativeOrder = null, string? name = null) =>
        TransactionAsync(key, before =>
        {
            var ids = before.Select(r => (r.Song.Source, r.Song.Id)).ToHashSet();
            if (order.Length != before.Length || !ids.SetEquals(order.Select(r => (r.Song.Source, r.Song.Id))))
                throw new InvalidDataException();
            return order;
        }, nativeOrder, name);

    // Export only portable metadata. Never serialize a whole account, signed URL or a local media path.
    internal Task<(int Lists, int Songs)> ExportAsync(string destination,
        IReadOnlyDictionary<string, (string Name, long Id)> names) => Task.Run(async () =>
    {
        var output = Path.GetFullPath(destination);
        if (Path.GetDirectoryName(output)?.Equals(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase) == true)
            throw new InvalidOperationException("请选择跨平台曲库以外的备份位置");
        var lists = new List<object>();
        int count = 0;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(directory)) return (0, 0);
            foreach (var path in Directory.EnumerateFiles(directory, "*.json").Order())
            {
                string key = Path.GetFileNameWithoutExtension(path);
                if (key.Length != 64 || !key.All(Uri.IsHexDigit)) continue;
                var snapshot = ReadFile(path);
                var rows = snapshot.Rows;
                if (rows.Length == 0) continue;
                MusicSource target = snapshot.Platform ??
                    (rows[0]?.Song?.Source == MusicSource.QQ ? MusicSource.Netease : MusicSource.QQ);
                if (rows.Any(r => r?.Song == null || !Valid(new PlaylistOwner(target, key, 1), r.Song)))
                    throw new InvalidDataException();
                names.TryGetValue(Path.GetFileName(path), out var info);
                lists.Add(new
                {
                    Key = key, Platform = target.ToString(), PlaylistName = info.Name ?? snapshot.Name,
                    PlaylistId = info.Id != 0 ? info.Id.ToString() : snapshot.PlaylistId != 0 ? snapshot.PlaylistId.ToString() : null,
                    LocalOrder = snapshot.NativeOrder.Select(id => id.ToString()).ToArray(),
                    Tracks = rows.Select((row, index) => new
                    {
                        Order = index + 1, Source = row.Song.Source.ToString(),
                        Id = row.Song.Id.ToString(), row.Song.ExternalId, row.Song.Name, row.Song.Artists,
                        row.Song.Album, row.Song.DurationMs, row.Song.ExternalAlbumId,
                        Previous = row.Previous?.ToString(), Next = row.Next?.ToString()
                    }).ToArray()
                });
                count += rows.Length;
            }
        }
        finally { _gate.Release(); }
        if (count == 0) return (0, 0);

        string temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new
                {
                    Format = "PureTune.CrossPlatform", Version = 1, ExportedAt = DateTimeOffset.UtcNow,
                    SongCount = count, Playlists = lists
                }, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)
                });
                stream.Flush(true);
            }
            File.Move(temp, output, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
        return (lists.Count, count);
    });

    private async Task<ImportedTrack[]> TransactionAsync(PlaylistOwner key,
        Func<ImportedTrack[], ImportedTrack[]> update, long[]? nativeOrder = null, string? name = null) =>
        (await RunAsync(key, update, nativeOrder, name).ConfigureAwait(false)).Rows;

    private Task<Snapshot> RunAsync(PlaylistOwner key, Func<ImportedTrack[], ImportedTrack[]>? update,
        long[]? nativeOrder, string? name) => Task.Run(async () =>
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var before = Read(key);
            if (update == null) return before;
            var rows = update(before.Rows);
            if (nativeOrder != null && (nativeOrder.Any(id => key.Platform == MusicSource.QQ ? id >= 0 : id <= 0) ||
                nativeOrder.Distinct().Count() != nativeOrder.Length)) throw new InvalidDataException();
            var next = new Snapshot(rows, nativeOrder ?? before.NativeOrder, key.Playlist, name ?? before.Name, key.Platform);
            if (rows.Any(r => !Valid(key, r.Song))) throw new InvalidDataException();
            Directory.CreateDirectory(directory);
            string file = Path.Combine(directory, key.Filename);
            string temp = file + ".tmp";
            try
            {
                using (var stream = File.Create(temp))
                {
                    JsonSerializer.Serialize(stream, next);
                    stream.Flush(true);
                }
                File.Move(temp, file, overwrite: true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return _loaded[key] = next;
        }
        finally { _gate.Release(); }
    });
}
