using System.IO;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public class StartupCacheData
{
    public string? LibraryOwner { get; set; }
    public UserProfile? User { get; set; }
    public List<PlaylistItem> UserPlaylists { get; set; } = [];
    public List<PlaylistItem> DiscoverPlaylists { get; set; } = [];
    public List<PlaylistItem> TopLists { get; set; } = [];
    public List<TrackItem> NewSongs { get; set; } = [];
    public List<long> LikedSongIds { get; set; } = [];
    public TrackItem? LastPlayedTrack { get; set; }
    public List<TrackItem> LastQueue { get; set; } = [];
    public string LastQueueSourceName { get; set; } = string.Empty;
}

/// <summary>
/// Tiny local JSON cache so app startup renders user playlists and discover page instantaneously (0ms wait),
/// while fresh data refreshes silently in the background.
/// </summary>
public static class LocalCacheService
{
    private static readonly string CachePath = Path.Combine(AppPaths.DataDirectory, "startup_cache.json");
    private static readonly string PlaylistsDir = Path.Combine(AppPaths.DataDirectory, "playlists");
    private static readonly object IoLock = new();

    // Local page IDs are not account IDs (e.g. QQ uses -1 for everyone's favourites).
    internal static string? LibraryScope(MusicSource source, string account)
    {
        if (source is not (MusicSource.Netease or MusicSource.QQ) || string.IsNullOrWhiteSpace(account)) return null;
        var identity = System.Text.Encoding.UTF8.GetBytes($"{source}:{account}");
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(identity).AsSpan(0, 16));
    }

    private static void WriteSnapshot(string path, string json)
    {
        lock (IoLock)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(System.Text.Encoding.UTF8.GetBytes(json));
                    stream.Flush(true);
                }
                File.Move(temp, path, overwrite: true);
            }
            finally { try { File.Delete(temp); } catch (IOException) { } }
        }
    }

    public static StartupCacheData? Load()
    {
        try
        {
            if (!File.Exists(CachePath))
                return null;
            string json;
            lock (IoLock)
                json = File.ReadAllText(CachePath);
            var data = JsonSerializer.Deserialize<StartupCacheData>(json);
            if (data == null) return null;
            data.UserPlaylists = data.UserPlaylists?.Where(p => p != null).ToList() ?? [];
            data.DiscoverPlaylists = data.DiscoverPlaylists?.Where(p => p != null).ToList() ?? [];
            data.TopLists = data.TopLists?.Where(p => p != null).ToList() ?? [];
            data.NewSongs = data.NewSongs?.Where(t => t != null).ToList() ?? [];
            data.LikedSongIds ??= [];
            data.LastQueue = data.LastQueue?.Where(t => t != null).ToList() ?? [];
            return data;
        }
        catch
        {
            return null;
        }
    }

    public static void Save(StartupCacheData data)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            var json = JsonSerializer.Serialize(data);
            WriteSnapshot(CachePath, json);
        }
        catch { }
    }

    internal static void RestoreOfflineArtwork(List<TrackItem> songs, OfflineOwners scopes, CancellationToken ct)
    {
        OfflineArtwork.Restore(songs, PlaylistsDir, MusicSource.Netease, scopes.Netease, ct);
        OfflineArtwork.Restore(songs, PlaylistsDir, MusicSource.QQ, scopes.Qq, ct);
    }

    internal static string PlaylistPath(string key)
    {
        if (key is not { Length: >= 1 and <= 128 } || !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new InvalidDataException("无效的歌单缓存标识");
        var root = Path.GetFullPath(PlaylistsDir);
        var path = Path.GetFullPath(Path.Combine(root, key + ".json"));
        if (Path.GetDirectoryName(path) != root || LocalMusicLibraryService.HasLinkedAncestor(path) ||
            (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
            throw new IOException("无效的歌单缓存路径");
        return path;
    }

    public static List<TrackItem>? LoadPlaylistTracks(string cacheKey)
    {
        try
        {
            var path = PlaylistPath(cacheKey);
            if (!File.Exists(path))
                return null;
            string json;
            lock (IoLock) json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<List<TrackItem>>(json);
        }
        catch
        {
            return null;
        }
    }

    public static void SavePlaylistTracks(string cacheKey, List<TrackItem> tracks)
    {
        try
        {
            var path = PlaylistPath(cacheKey);
            Directory.CreateDirectory(PlaylistsDir);
            if (tracks.Any(t => t.IsImported)) throw new InvalidDataException("只允许缓存原平台歌单");
            WriteSnapshot(path, JsonSerializer.Serialize(tracks));
        }
        catch { }
    }
}
