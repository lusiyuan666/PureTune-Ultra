using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;

namespace CloudLitePlayer.Services;

/// <summary>
/// Keep one seekable, delete-on-close file instead of retaining an entire network
/// stream in the decoder. Called only by the background prefetch worker.
/// </summary>
internal static class BackgroundAudioBuffer
{
    internal static string DirectoryOverride = "";
    internal static string Location => string.IsNullOrWhiteSpace(DirectoryOverride) ? AppPaths.AudioTempDirectory : DirectoryOverride;
    private const int MaxBytes = 128 * 1024 * 1024;
    private static readonly Lazy<HttpClient> QqAudio = new(() =>
        new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }));

    internal static Func<CancellationToken, Task<FileStream?>>? Prepare(string url, NeteaseApiClient api)
    {
        if (PlaybackPreparation.IsQqCdnUrl(url) && Uri.TryCreate(url, UriKind.Absolute, out var qq) &&
            qq.IsDefaultPort && qq.UserInfo.Length == 0 && qq.Fragment.Length == 0)
            return ct => TryOpenAsync(token => OpenQqAsync(qq, token), ct);
        if (NeteaseAudioUrlPolicy.TryGetTrustedUri(url, out var netease))
            return ct => TryOpenAsync(token => api.OpenAudioResponseAsync(netease, token), ct);
        return null;
    }

    internal static async Task<HttpResponseMessage> OpenQqAsync(Uri uri, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Referrer = new Uri("https://y.qq.com/");
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        return await QqAudio.Value.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    internal static async Task<FileStream?> TryOpenAsync(
        Func<CancellationToken, Task<HttpResponseMessage>> get, CancellationToken cancellation)
    {
        FileStream? file = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            var ct = deadline.Token;
            ct.ThrowIfCancellationRequested();
            using var response = await get(ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentLength is not long length || length is <= 1024 or > MaxBytes)
                return null;
            using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var directory = Location;
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"background-{Guid.NewGuid():N}.tmp");
            // BASS_FILE_HANDLE needs a synchronous, seekable handle. Only the
            // decoder worker writes this file, never the UI or mixer callback.
            file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                4096, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
            var buffer = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                while (length > 0)
                {
                    int n = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(length, buffer.Length)), ct)
                        .ConfigureAwait(false);
                    if (n == 0) return null;
                    file.Write(buffer, 0, n);
                    length -= n;
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            ct.ThrowIfCancellationRequested();
            file.Position = 0;
            var completed = file;
            file = null;
            return completed;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
                                   or InvalidOperationException or NotSupportedException or System.Net.Sockets.SocketException)
        {
            return null; // Fall back to the existing stream path for this song.
        }
        finally { file?.Dispose(); }
    }
}
