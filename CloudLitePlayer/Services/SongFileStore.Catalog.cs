using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal readonly record struct OfflineOwners(string Netease, string Qq)
{
    internal string For(MusicSource source) => source == MusicSource.QQ ? Qq : Netease;

    internal static OfflineOwners Only(MusicSource source, string owner) => source switch
    {
        MusicSource.QQ => new("guest", owner),
        MusicSource.Netease => new(owner, "guest"),
        _ => new("guest", "guest")
    };

    internal static string Scope(MusicSource source, string id) => string.IsNullOrEmpty(id) ? "guest" :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"PureTune/AudioCache/{source}/{id}")));
}

public partial class NeteaseApiClient
{
    // Offline restarts do not have a fresh profile yet. Bind only to the local session.
    internal string OfflineOwner
    {
        get
        {
            lock (_sessionLock)
            {
                string user = CookieValue(_cookies, "MUSIC_U");
                if (user.Length == 0 && CurrentUser.IsLoggedIn) user = $"uid:{CurrentUser.UserId}";
                return OfflineOwners.Scope(MusicSource.Netease, user);
            }
        }
    }
}

internal sealed partial class SongFileStore
{
    private const string MetadataExtension = ".ptmeta";

    // No stream URLs, signed playback responses, login details, filesystem paths or full TrackItem snapshots.
    private sealed record CacheDescription(MusicSource Source, long Id, string ExternalId, string MediaMid,
        long DurationMs, string Name, string Artists, string Album, string? ArtworkKey = null)
    {
        internal TrackItem? ToTrack()
        {
            if (Source is not (MusicSource.QQ or MusicSource.Netease) || Name is not { Length: > 0 and <= 256 } ||
                Artists is not { Length: <= 256 } || Album is not { Length: <= 256 } ||
                ExternalId is not { Length: <= 128 } || MediaMid is not { Length: <= 128 }) return null;
            var track = new TrackItem
            {
                Source = Source, Id = Id, ExternalId = ExternalId, MediaMid = MediaMid, DurationMs = DurationMs,
                Name = Name, Artists = Artists, Album = Album, Fee = 0, OfflineOnly = true,
                CoverUrl = string.IsNullOrEmpty(ArtworkKey) ? "" : OfflineArtwork.PublicCover(Source, "https://" + ArtworkKey)
            };
            return PublicSongFile.Supported(track) ? track : null;
        }
    }

    private static string Clip(string? value)
    {
        string text = (value ?? "").Trim();
        if (text.Length <= 256) return text;
        return text[..(char.IsHighSurrogate(text[255]) ? 255 : 256)];
    }

    private static void EnsureMetadata(string path, TrackItem track)
    {
        string metadata = Path.ChangeExtension(path, MetadataExtension);
        CheckFolder(Path.GetDirectoryName(path)!);
        // Keep only the validated public CDN identifier. Never persist a request URL or query.
        var artwork = OfflineArtwork.ForTrack(track);
        var description = new CacheDescription(track.Source, track.Id, track.ExternalId ?? "", track.MediaMid ?? "",
            track.DurationMs, string.IsNullOrWhiteSpace(track.Name) ? $"歌曲 {track.Id}" : Clip(track.Name),
            Clip(track.Artists), Clip(track.Album), artwork.Length == 0 ? null : artwork["https://".Length..]);
        if (description.ToTrack() == null) throw new InvalidDataException("歌曲信息不完整");
        string tmp = Path.Combine(Path.GetDirectoryName(path)!, Prefix + Guid.NewGuid().ToString("N") + PartExtension);
        try
        {
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(output, description);
            if (File.Exists(metadata) && File.GetAttributes(metadata).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("缓存信息路径不可用");
            File.Move(tmp, metadata, overwrite: true);
        }
        finally { TryDelete(tmp); }
    }

    private static void RemoveCachedFile(FileInfo entry)
    {
        TryDelete(entry.FullName);
        if (!File.Exists(entry.FullName))
        {
            var meta = new FileInfo(Path.ChangeExtension(entry.FullName, MetadataExtension));
            if (meta.Exists && Owned(meta, MetadataExtension)) TryDelete(meta.FullName);
        }
    }

    private void CleanOrphanMetadata()
    {
        foreach (var meta in new DirectoryInfo(_cache).EnumerateFiles(Prefix + "*" + MetadataExtension))
            if (Owned(meta, MetadataExtension) && !File.Exists(Path.ChangeExtension(meta.FullName, CacheExtension)))
                TryDelete(meta.FullName);
    }

    // Opening the catalogue must not read gigabytes of audio. Verify the actual digest just before decoding.
    internal List<TrackItem> ListOffline(OfflineOwners owners, CancellationToken ct = default)
    {
        var tracks = new List<TrackItem>();
        if (!Directory.Exists(_cache)) return tracks;
        CheckFolder(_cache);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var now = DateTime.UtcNow;
        foreach (var entry in new DirectoryInfo(_cache).EnumerateFiles(Prefix + "*" + CacheExtension)
            .Where(Owned).OrderByDescending(f => f.LastWriteTimeUtc))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (entry.Length is <= 1024 or > PublicSongFile.MaxBytes ||
                    now - entry.LastWriteTimeUtc >= Lifetime || entry.LastWriteTimeUtc > now.AddMinutes(1)) continue;
                var meta = new FileInfo(Path.ChangeExtension(entry.FullName, MetadataExtension));
                if (!meta.Exists || !Owned(meta, MetadataExtension) || meta.Length is <= 0 or > 16384) continue;
                using var input = meta.OpenRead();
                var track = JsonSerializer.Deserialize<CacheDescription>(input)?.ToTrack();
                if (track == null) continue;
                string key = CacheKey(track, owners.For(track.Source));
                if (entry.Name.StartsWith(Prefix + key + "-", StringComparison.Ordinal) && seen.Add(key))
                    tracks.Add(track);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        }
        return tracks;
    }
}
