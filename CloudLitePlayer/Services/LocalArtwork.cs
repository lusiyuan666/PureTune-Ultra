using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;

namespace CloudLitePlayer.Services;

// The UI receives an opaque key, never a file URL. Only keys created for local tracks can read files.
internal static class LocalArtwork
{
    private const string Prefix = "local-art:";
    private static readonly ConditionalWeakTable<string, string> Paths = new();

    private static readonly Dictionary<long,int> Revisions = [];
    private static int _generation;
    internal static int Generation => Volatile.Read(ref _generation);
    internal static void Changed(long id)
    {
        lock (Revisions) Revisions[id] = Revisions.GetValueOrDefault(id) + 1;
        Interlocked.Increment(ref _generation);
    }
    internal static string ManualPath(long id) => Path.Combine(AppPaths.DataDirectory, "UserCovers", $"{id:X16}.png");
    internal static Stream? Manual(string key)
    {
        if (key.Length < Prefix.Length + 16 || !Paths.TryGetValue(key, out _) ||
            !long.TryParse(key.AsSpan(Prefix.Length, 16), System.Globalization.NumberStyles.HexNumber, null, out var id))
            return null;
        var path = ManualPath(id);
        return File.Exists(path) ? File.OpenRead(path) : null;
    }

    public static string Register(string path, long id)
    {
        var resolvedId = id == 0 ? LocalMusicLibraryService.GetStableId(path) : id;
        var key = $"{Prefix}{resolvedId:X16}";
        lock (Revisions) if (Revisions.TryGetValue(resolvedId, out var version)) key += "/" + version;
        Paths.Add(key, path);
        return key;
    }

    public static bool IsLocal(string? key) => key?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    internal static Stream? OpenMappedPicture(string key)
    {
        if (!Paths.TryGetValue(key, out string? path)) return null;
        path = LocalLocations.Resolve(path);
        if (Path.GetExtension(path).ToLowerInvariant() is not (".m4a" or ".m4b" or ".mp4"))
            return null;

        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
        if (LocalMusicMetadataReader.LocateMp4Picture(file) is not { } region) return null;
        using var mapping = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read,
            HandleInheritability.None, leaveOpen: true);
        // WPF probes UnmanagedMemoryStream.PositionPointer, unsupported for a SafeBuffer-backed view.
        // A seekable buffered adapter keeps WIC on its Stream path without copying the entire picture.
        return new BufferedStream(mapping.CreateViewStream(region.Offset, region.Length, MemoryMappedFileAccess.Read), 8192);
    }

    public static IEnumerable<byte[]> ReadPictures(string key)
    {
        if (!Paths.TryGetValue(key, out string? path)) yield break;
        path = LocalLocations.Resolve(path);
        if (LocalMusicMetadataReader.TryRead(path, picture: true)?.Picture is { Length: > 0 } embedded)
            yield return embedded;

        string? dir = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(dir)) yield break;
        foreach (var stem in new[] { Path.GetFileNameWithoutExtension(path), "cover", "folder", "front", "albumart" })
        foreach (var extension in new[] { ".jpg", ".png", ".jpeg" })
        {
            byte[] bytes;
            try
            {
                var file = new FileInfo(Path.Combine(dir, stem + extension));
                if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                using var stream = file.OpenRead();
                if (stream.Length is <= 0 or > 16 * 1024 * 1024) continue;
                bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { continue; }
            yield return bytes;
        }
    }
}
