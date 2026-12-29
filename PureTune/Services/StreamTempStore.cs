using System.Globalization;
using System.IO;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// Never enumerate or delete files in the user-selected folder itself, including legacy stream_* names.
internal static class StreamTempStore
{
    internal readonly record struct Info(int Files, long Bytes, int Removed, int Skipped);

    private static string Subdirectory(string root, MusicSource source) =>
        Path.Combine(Path.GetFullPath(root), source switch
        {
            MusicSource.Netease => "PureTune.Netease.Streams.v1",
            MusicSource.QQ => "PureTune.QQ.Streams.v1",
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        });

    internal static string Prepare(string root, MusicSource source)
    {
        var dir = Directory.CreateDirectory(Subdirectory(root, source));
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("临时文件子目录不能是链接");
        Inspect(root, source, DateTime.UtcNow.AddMinutes(-30));
        return dir.FullName;
    }

    internal static bool Owns(string name)
    {
        if (!name.StartsWith("stream_", StringComparison.Ordinal) ||
            Path.GetExtension(name) is not (".flac" or ".mp3" or ".m4a" or ".ogg")) return false;
        var stem = Path.GetFileNameWithoutExtension(name).AsSpan(7);
        int split = stem.IndexOf('_');
        return split > 0 && long.TryParse(stem[..split], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)
            && stem.Length == split + 33 && Guid.TryParseExact(stem[(split + 1)..], "N", out _);
    }

    // A null cutoff only reports usage. Open files are left for the next cleanup.
    internal static Info Inspect(string root, MusicSource source, DateTime? before = null,
        IReadOnlySet<string>? protectedPaths = null)
    {
        int files = 0, removed = 0, skipped = 0;
        long bytes = 0;
        try
        {
            var dir = new DirectoryInfo(Subdirectory(root, source));
            if (!dir.Exists) return default;
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return new(0, 0, 0, 1);
            foreach (var file in dir.EnumerateFiles("stream_*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (!Owns(file.Name) || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (before is { } limit && file.LastWriteTimeUtc < limit && protectedPaths?.Contains(file.FullName) != true)
                    {
                        using var handle = new FileStream(file.FullName, FileMode.Open, FileAccess.ReadWrite,
                            FileShare.None, 1, FileOptions.DeleteOnClose);
                        removed++;
                    }
                    else
                    {
                        bytes += file.Length;
                        files++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            skipped++;
        }
        return new(files, bytes, removed, skipped);
    }
}
