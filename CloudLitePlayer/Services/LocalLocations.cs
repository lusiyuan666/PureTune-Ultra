using System.IO;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// The original path remains the identity used in the queue, imports and lyric overrides.
internal static class LocalLocations
{
    private static Dictionary<string,string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim Gate = new(1);
    internal static string Resolve(string value) => Volatile.Read(ref _paths).GetValueOrDefault(value ?? "") ?? value ?? "";
    internal static void Load(string file)
    {
        var next = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(file))
        {
            if (new FileInfo(file).Length > 16 * 1024 * 1024) throw new InvalidDataException();
            foreach (var (from,to) in JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllBytes(file)) ?? [])
            {
                if (!SafePath(from) || !SafePath(to)) throw new InvalidDataException();
                if (!next.TryAdd(from, to)) throw new InvalidDataException();
            }
        }
        Volatile.Write(ref _paths, next);
    }

    internal sealed record Move(string Reference, string Old, string Target, long Duration);
    private static bool SafePath(string path) => !string.IsNullOrWhiteSpace(path) &&
        Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal) &&
        !path.AsSpan(2).Contains(':') && LocalMusicLibraryService.SupportedExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    private static bool Valid(Move row)
    {
        if (Resolve(row.Reference) != row.Old || File.Exists(row.Old) || !SafePath(row.Target) ||
            !SafePath(row.Reference) || !File.Exists(row.Target) ||
            (File.GetAttributes(row.Target) & FileAttributes.ReparsePoint) != 0 ||
            LocalMusicLibraryService.HasLinkedAncestor(row.Target)) return false;
        var actual = LocalMusicMetadataReader.TryRead(row.Target);
        return actual != null && (row.Duration == 0 || Math.Abs(actual.DurationMs - row.Duration) <= 2000);
    }

    internal static List<Move> Plan(IEnumerable<TrackItem> songs, string oldRoot, string newRoot, TrackItem? single = null)
    {
        var all = songs.Where(t => t.IsLocal).ToList();
        var occupied = all.Select(t => t.LocalFilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<Move> moves = [];
        foreach (var song in all)
        {
            if (single != null && song.Id != single.Id) continue;
            var old = song.LocalFilePath;
            var target = newRoot;
            if (single == null)
            {
                var relative = Path.GetRelativePath(oldRoot, old);
                if (Path.IsPathRooted(relative) || relative.StartsWith(@"..\", StringComparison.Ordinal) || relative == "..") continue;
                target = Path.GetFullPath(relative, newRoot);
            }
            if (!occupied.Add(target)) continue;
            var row = new Move(song.LocalReference,old,target,song.DurationMs);
            if (Valid(row)) moves.Add(row);
        }
        return moves;
    }

    internal static async Task Save(string file, List<Move> moves)
    {
        await Gate.WaitAsync().ConfigureAwait(false);
        var tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Load(file);
            var next = new Dictionary<string,string>(_paths,StringComparer.OrdinalIgnoreCase);
            foreach (var move in moves)
            {
                if (!Valid(move)) throw new IOException("曲目已变动，请重新检查");
                next[move.Reference] = move.Target;
            }
            var data = JsonSerializer.SerializeToUtf8Bytes(next);
            if (data.Length > 16 * 1024 * 1024) throw new InvalidDataException();
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            await using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await output.WriteAsync(data).ConfigureAwait(false);
                output.Flush(true);
            }
            File.Move(tmp,file,true);
            Volatile.Write(ref _paths,next);
        }
        finally
        {
            Gate.Release();
            try { File.Delete(tmp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static IEnumerable<TrackItem> Filter(IEnumerable<TrackItem> songs,string rule)
    {
        if (rule == "疑似重复")
            return songs.GroupBy(s => (LocalMusicCatalog.Key(s.Name),LocalMusicCatalog.Key(s.Artists), (s.DurationMs+500)/1000))
                .Where(g => g.Count()>1).SelectMany(g => g);
        if (rule == "无损格式") return songs.Where(s => Path.GetExtension(s.LocalFilePath).ToLowerInvariant() is ".flac" or ".aiff" or ".aif" or ".wav");
        if (rule == "路径失效") return songs.Where(s => !File.Exists(s.LocalFilePath));
        if (rule.StartsWith('.')) return songs.Where(s => string.Equals(Path.GetExtension(s.LocalFilePath),rule,StringComparison.OrdinalIgnoreCase));
        if (rule.Length == 4) return songs.Where(s => s.LocalTags?.Date?.StartsWith(rule,StringComparison.Ordinal) == true);
        return songs;
    }
}
