using System.IO;
using System.Net.Http;

namespace CloudLitePlayer.Services;

/// <summary>仅管理本进程创建的临时播放文件。不要扫描用户的缓冲目录或权益快照。</summary>
internal sealed class PlaybackTempFiles(string tempRoot) : IDisposable
{
    internal static PlaybackTempFiles Shared { get; } = new(AppPaths.AudioTempDirectory);

    private readonly string _directory = Path.Combine(tempRoot, "Playback");
    private readonly HashSet<string> _owned = new(StringComparer.Ordinal);
    private bool _disposed;
    private int _swept;

    private static bool Supports(string extension) => extension is ".mp3" or ".m4a" or ".ogg" or ".flac";

    internal async Task<string?> WriteAsync(HttpContent content, string extension, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Supports(extension)) throw new ArgumentException("不支持的临时文件类型", nameof(extension));
        lock (_owned) ObjectDisposedException.ThrowIf(_disposed, this);
        Directory.CreateDirectory(_directory);
        if (IsLink(tempRoot) || IsLink(_directory)) throw new IOException("临时播放目录不能是链接");
        if (Interlocked.Exchange(ref _swept, 1) == 0) SweepOrphans();

        var path = Path.Combine(_directory, $"stream_{Guid.NewGuid():N}{extension}");
        var created = false;
        var ready = false;
        try
        {
            await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 65536, FileOptions.Asynchronous))
            {
                created = true;
                await content.CopyToAsync(stream, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (stream.Length <= 1024 || (content.Headers.ContentLength is long expected && stream.Length != expected))
                    return null;
            }
            lock (_owned)
            {
                ct.ThrowIfCancellationRequested();
                if (_disposed) return null;
                _owned.Add(path);
                ready = true;
                return path;
            }
        }
        finally
        {
            if (created && !ready) TryDelete(path);
        }
    }

    internal void Release(string? path)
    {
        if (path == null) return;
        lock (_owned)
        {
            if (!_owned.Contains(path)) return;
            if (TryDelete(path)) _owned.Remove(path);
        }
    }

    public void Dispose()
    {
        string[] paths;
        lock (_owned)
        {
            _disposed = true;
            paths = _owned.ToArray();
            _owned.Clear();
        }
        foreach (var path in paths) TryDelete(path);
    }

    // 上次异常退出的文件只在首次缓冲时检查一次。旧版 stream_* 没有专用目录，不据此推断归属。
    private void SweepOrphans()
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-30);
        try
        {
            foreach (var file in new DirectoryInfo(_directory).EnumerateFiles("stream_*"))
            {
                if (!Supports(file.Extension) || file.LastWriteTimeUtc >= cutoff) continue;
                var stem = Path.GetFileNameWithoutExtension(file.Name);
                if (stem.StartsWith("stream_", StringComparison.Ordinal) &&
                    Guid.TryParseExact(stem.AsSpan("stream_".Length), "N", out _))
                    TryDelete(file.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private bool TryDelete(string path)
    {
        try
        {
            if (IsLink(tempRoot) || IsLink(_directory) || IsLink(path)) return false;
            // 独占打开失败时保留文件，避免影响正在读写的播放句柄。
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None,
                FileOptions.DeleteOnClose);
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
