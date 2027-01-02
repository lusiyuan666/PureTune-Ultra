using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace CloudLitePlayer.Services;

/// <summary>
/// Dual-pool bounded LRU RAM cache (tiny thumbnails vs. large covers) + disk cache + in-flight deduplication.
/// Keeps recently visible thumbnails available when reversing direction across several pages.
/// </summary>
public sealed class ImageCacheService : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _diskCacheDir;

    // Separate pools so large covers never pile up in RAM
    private readonly Dictionary<string, LinkedListNode<(string Key, BitmapImage Image)>> _smallMap = new();
    private readonly LinkedList<(string Key, BitmapImage Image)> _smallLru = new();
    private const int MaxSmallEntries = 128;
    private const long SmallBudget = 12L * 1024 * 1024;
    private long _smallBytes;
    private readonly Dictionary<(int Size, string Hash), WeakReference<BitmapImage>> _artByContent = new();

    private readonly Dictionary<string, LinkedListNode<(string Key, BitmapImage Image)>> _largeMap = new();
    private readonly LinkedList<(string Key, BitmapImage Image)> _largeLru = new();
    // Keep a gallery-sized working set, bounded even for unusually tall artwork.
    private const int MaxLargeEntries = 72;
    private bool _background, _noRetention;
    private const int BackgroundThumbCount = 32;
    private const long BackgroundThumbBytes = 1024 * 1024;
    private const long LargeBudget = 30L * 1024 * 1024;
    private long _largeBytes;
    private static long BitmapBytes(BitmapImage image) =>
        (long)image.PixelWidth * image.PixelHeight * Math.Max(4, (image.Format.BitsPerPixel + 7) / 8)
        + (image.StreamSource is MemoryStream stream && stream.TryGetBuffer(out var bytes) ? bytes.Count : 0);

    // Lists, prefetch, media controls and ambient colours use the small preview pipeline.
    private const int MaxDecodeSize = 400;
    private const int LyricsCoverSize = 1200;

    private readonly ConcurrentDictionary<string, Lazy<Task<BitmapImage?>>> _inFlight = new();
    private readonly SemaphoreSlim _decodeGate = new(3, 3);
    private readonly object _lock = new();

    public ImageCacheService() : this(Path.Combine(AppPaths.DataDirectory, "covers"),
        new ArtworkTransport()) { }

    private static SocketsHttpHandler ImageHandler(Uri? proxy = null)
    {
        var handler = proxy == null ? QqMediaCheck.PublicHandler() : new SocketsHttpHandler
        {
            UseCookies = false, AllowAutoRedirect = false, UseProxy = true,
            Proxy = new WebProxy(proxy), PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        handler.PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45);
        handler.MaxConnectionsPerServer = 6;
        handler.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        return handler;
    }

    // Fake-IP DNS is meaningful only to the configured local proxy. Never connect
    // to a synthetic address directly or forward a private/mixed answer.
    internal static bool CanRelayArtwork(Uri target, Uri? proxy, IPAddress[] answers) =>
        target.IsAbsoluteUri && target.Scheme == "https" && ArtworkUri(target.AbsoluteUri) == target &&
        NeteaseAudioUrlPolicy.IsLoopbackProxy(proxy) &&
        answers.Length != 0 && answers.All(NeteaseAudioUrlPolicy.IsSynthetic);

    private sealed class ArtworkTransport : DelegatingHandler
    {
        private readonly Dictionary<Uri, HttpMessageInvoker> _relays = new();
        private bool _closed;

        internal ArtworkTransport() : base(ImageHandler()) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var target = request.RequestUri!;
            var proxy = HttpClient.DefaultProxy.GetProxy(target);
            if (proxy != null && NeteaseAudioUrlPolicy.IsLoopbackProxy(proxy) &&
                CanRelayArtwork(target, proxy, await Dns.GetHostAddressesAsync(target.IdnHost, ct).ConfigureAwait(false)))
            {
                HttpMessageInvoker relay;
                lock (_relays)
                {
                    ObjectDisposedException.ThrowIf(_closed, this);
                    if (!_relays.TryGetValue(proxy, out relay!))
                    {
                        if (_relays.Count >= 4) throw new HttpRequestException("图片代理变更过于频繁");
                        _relays.Add(proxy, relay = new HttpMessageInvoker(ImageHandler(proxy)));
                    }
                }
                return await relay.SendAsync(request, ct).ConfigureAwait(false);
            }
            return await base.SendAsync(request, ct).ConfigureAwait(false);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (_relays)
                {
                    _closed = true;
                    foreach (var relay in _relays.Values) relay.Dispose();
                    _relays.Clear();
                }
            }
            base.Dispose(disposing);
        }
    }

    private readonly CancellationTokenSource _shutdown = new();
    private int _disposed;

    internal static Uri? ArtworkUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0 || url.Contains('\\')) return null;
        string host = uri.IdnHost;
        if (host is not ("music.163.com" or "music.126.net") &&
            !host.EndsWith(".music.126.net", StringComparison.Ordinal) &&
            !host.EndsWith(".gtimg.cn", StringComparison.Ordinal) && !host.EndsWith(".qpic.cn", StringComparison.Ordinal) &&
            !host.EndsWith(".qlogo.cn", StringComparison.Ordinal) && !host.EndsWith(".qq.com", StringComparison.Ordinal)) return null;
        return uri.Scheme == "https" ? uri : new UriBuilder(uri) { Scheme = "https", Port = -1 }.Uri;
    }

    internal ImageCacheService(string directory, HttpMessageHandler handler)
    {
        _diskCacheDir = directory;
        Directory.CreateDirectory(_diskCacheDir);
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(6)
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
        _ = Task.Run(PruneDiskCacheIfOversized);
    }

    private int _pruning, _written;
    private long _hits, _misses;
    internal (long Bytes, long Hits, long Misses) Statistics()
    {
        lock (_lock) return (_smallBytes + _largeBytes, _hits, _misses);
    }

    internal static void TrimArtwork(string directory)
    {
        var files = new DirectoryInfo(directory).EnumerateFiles("*.jpg")
            .Where(f => f.Name.Length == 24 && f.Name.Take(20).All(Uri.IsHexDigit))
            .OrderBy(f => f.LastWriteTimeUtc).ToArray();
        long bytes = files.Sum(f => f.Length);
        int count = files.Length;
        if (count <= 260 && bytes <= 128L << 20) return;
        foreach (var f in files)
        {
            if (count <= 180 && bytes <= 96L << 20) break;
            try { long size = f.Length; f.Delete(); bytes -= size; count--; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private void PruneDiskCacheIfOversized()
    {
        if (Interlocked.Exchange(ref _pruning, 1) != 0) return;
        try { TrimArtwork(_diskCacheDir); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        finally { Volatile.Write(ref _pruning, 0); }
    }

    public BitmapImage? TryGetCached(string? url, int decodeSize = 320) =>
        FindCached(url, decodeSize, countMiss: true);

    private BitmapImage? FindCached(string? url, int decodeSize, bool countMiss)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        decodeSize = Math.Min(decodeSize, MaxDecodeSize);
        var cacheKey = $"{AppendResizeParam(url, decodeSize)}#{decodeSize}";
        bool isSmall = decodeSize <= 100;

        lock (_lock)
        {
            var map = isSmall ? _smallMap : _largeMap;
            var lru = isSmall ? _smallLru : _largeLru;
            if (map.TryGetValue(cacheKey, out var node))
            {
                lru.Remove(node);
                lru.AddFirst(node);
                _hits++;
                return node.Value.Image;
            }
            if (countMiss) _misses++;
        }
        return null;
    }

    public Task<BitmapImage?> GetImageAsync(string? url, int decodeSize = 320, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return Task.FromResult<BitmapImage?>(null);

        decodeSize = Math.Min(decodeSize, MaxDecodeSize);

        var ramHit = TryGetCached(url, decodeSize);
        if (ramHit != null)
            return Task.FromResult<BitmapImage?>(ramHit);

        var sizedUrl = AppendResizeParam(url, decodeSize);
        return GetSizedImageAsync(sizedUrl, decodeSize, ct);
    }

    // QQ list rows cache the original encoded JPEG even when the decoded bitmap
    // is tiny. Only reuse bytes whose request URL is identical, never a resized
    // NetEase thumbnail as the final 400px cover.
    private static readonly int[] PreviewSizes =
        [320, 256, 240, 220, 200, 192, 176, 160, 144, 128, 120, 112, 104, 96, 88, 80, 72, 64, 56, 48];
    private static readonly int[] OfflineSizes = [MaxDecodeSize, .. PreviewSizes];
    private static readonly int[] CommonCoverSizes = [72, 64, 80, 320, MaxDecodeSize];

    internal BitmapImage? TryGetPlaybackPreview(string? url)
    {
        foreach (int size in PreviewSizes)
            if (FindCached(url, size, countMiss: false) is { } preview) return preview;
        return null;
    }

    private async Task<BitmapImage?> ReadOriginalFromPreviewAsync(string url, int decodeSize)
    {
        foreach (int size in decodeSize == MaxDecodeSize ? PreviewSizes : CommonCoverSizes)
        {
            if (size == decodeSize) continue; // Only called for unmodified QQ artwork URLs.
            string path = Path.Combine(_diskCacheDir, $"{HashKey($"{url}#{size}")}.jpg");
            if (!File.Exists(path)) continue;
            try
            {
                var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
                if (await TryDecodeAsync(bytes, decodeSize).ConfigureAwait(false) is { } original)
                    return original;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    // A previously visible playlist row may have left only a small bitmap on disk.
    // Cache-only, including when the caller wants the 400px file decoded here.
    internal Task<BitmapImage?> ReadOfflinePreviewAsync(string url, CancellationToken ct,
        bool skipFull = false, bool includeFull = false) => Task.Run(async () =>
    {
        // Include the scaled list and sidebar thumbnails used at common Windows DPIs.
        foreach (int size in OfflineSizes)
        {
            if (skipFull && size == MaxDecodeSize) continue;
            ct.ThrowIfCancellationRequested();
            if (TryGetCached(url, size) is { } hit) return hit;
            string key = $"{AppendResizeParam(url, size)}#{size}";
            var file = Path.Combine(_diskCacheDir, $"{HashKey(key)}.jpg");
            if (!File.Exists(file)) continue;
            if (size == MaxDecodeSize && !includeFull) return null; // Normally left to the standard loader.
            try
            {
                var bytes = await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
                if (await TryDecodeAsync(bytes, size, ct).ConfigureAwait(false) is { } preview) return preview;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                NotSupportedException or FormatException or ArgumentException) { }
        }
        return null;
    }, ct);

    public async Task<BitmapImage?> GetLyricsCoverAsync(string? url, CancellationToken ct = default)
    {
        if (LocalArtwork.IsLocal(url))
            return await GetSizedImageAsync(url!, LyricsCoverSize, ct).ConfigureAwait(false);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;

        string sizedUrl = url!;
        if (uri.Host.Equals("y.gtimg.cn", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("y.qq.com", StringComparison.OrdinalIgnoreCase))
        {
            const string albumPath = @"/T002(?:R\d+x\d+)?M000(?=[a-zA-Z0-9]+\.jpg$)";
            if (Regex.IsMatch(uri.AbsolutePath, albumPath))
            {
                // Some older albums have an 800px rendition but no 1200px rendition.
                foreach (var size in new[] { LyricsCoverSize, 800 })
                {
                    var path = Regex.Replace(uri.AbsolutePath, albumPath, $"/T002R{size}x{size}M000");
                    var candidate = new UriBuilder(uri) { Path = path }.Uri.AbsoluteUri;
                    var image = await GetSizedImageAsync(candidate, size, ct).ConfigureAwait(false);
                    if (image != null && image.PixelWidth > MaxDecodeSize)
                        return image;
                }
                return null;
            }
        }
        else if (uri.Host.EndsWith(".music.126.net", StringComparison.OrdinalIgnoreCase))
        {
            var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(part => !part.StartsWith("param=", StringComparison.OrdinalIgnoreCase));
            sizedUrl = new UriBuilder(uri) {
                Query = string.Join("&", query.Append($"param={LyricsCoverSize}y{LyricsCoverSize}"))
            }.Uri.AbsoluteUri;
        }
        return await GetSizedImageAsync(sizedUrl, LyricsCoverSize, ct).ConfigureAwait(false);
    }

    private Task<BitmapImage?> GetSizedImageAsync(string sizedUrl, int decodeSize, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0) return Task.FromResult<BitmapImage?>(null);
        var cacheKey = $"{sizedUrl}#{decodeSize}";
        var task = _inFlight.GetOrAdd(cacheKey, _ =>
            new Lazy<Task<BitmapImage?>>(() => Task.Run(() => FetchAndDecodeCoreAsync(sizedUrl, cacheKey, decodeSize)))).Value;
        return ct.CanBeCanceled ? task.WaitAsync(ct) : task;
    }

    private async Task<BitmapImage?> FetchAndDecodeCoreAsync(string sizedUrl, string cacheKey, int decodeSize)
    {
        try
        {
            BitmapImage? bmp;
            if (LocalArtwork.IsLocal(sizedUrl))
            {
                await _decodeGate.WaitAsync(_shutdown.Token).ConfigureAwait(false);
                try { bmp = DecodeLocal(sizedUrl, decodeSize); }
                finally { _decodeGate.Release(); }
            }
            else
            {
                var path = Path.Combine(_diskCacheDir, $"{HashKey(cacheKey)}.jpg");
                bmp = await ReadOrFetchAsync(sizedUrl, path, decodeSize).ConfigureAwait(false);
            }
            if (bmp == null || _shutdown.IsCancellationRequested) return null;

            if (decodeSize > MaxDecodeSize)
                return bmp;
            bool isSmall = decodeSize <= 100;

            lock (_lock)
            {
                var map = isSmall ? _smallMap : _largeMap;
                var lru = isSmall ? _smallLru : _largeLru;
                // In-flight decodes can finish after the window was hidden. Return the image
                // to its consumer without repopulating the foreground cover cache.
                if (_noRetention || (_background && !isSmall)) return bmp;

                if (!map.ContainsKey(cacheKey))
                {
                    var node = lru.AddFirst((cacheKey, bmp));
                    map[cacheKey] = node;
                    if (isSmall) _smallBytes += BitmapBytes(bmp);
                    else _largeBytes += BitmapBytes(bmp);
                    TrimPool(isSmall);
                }
            }
            return bmp;
        }
        catch
        {
            return null;
        }
        finally
        {
            _inFlight.TryRemove(cacheKey, out _);
        }
    }

    // Called under _lock. UI elements own their visible bitmaps independently.
    private void TrimPool(bool small)
    {
        var map = small ? _smallMap : _largeMap;
        var list = small ? _smallLru : _largeLru;
        int limit = small ? (_background ? BackgroundThumbCount : MaxSmallEntries) : MaxLargeEntries;
        long budget = small ? (_background ? BackgroundThumbBytes : SmallBudget) : LargeBudget;
        while (list.Last is { } last && (list.Count > limit || (small ? _smallBytes : _largeBytes) > budget))
        {
            if (small) _smallBytes -= BitmapBytes(last.Value.Image);
            else _largeBytes -= BitmapBytes(last.Value.Image);
            map.Remove(last.Value.Key);
            list.RemoveLast();
        }
    }

    internal long SetBackgroundBudget(bool background, bool deep = false)
    {
        lock (_lock)
        {
            _background = background;
            _noRetention = background && deep;
            if (!background) return 0;
            long before = _smallBytes + _largeBytes;
            if (deep) { _smallMap.Clear(); _smallLru.Clear(); _smallBytes = 0; _artByContent.Clear(); }
            else TrimPool(true);
            _largeMap.Clear();
            _largeLru.Clear();
            _largeBytes = 0;
            return before - _smallBytes;
        }
    }

    private async Task<BitmapImage?> TryDecodeAsync(byte[] bytes, int size, CancellationToken ct = default)
    {
        if (bytes.Length == 0 || _shutdown.IsCancellationRequested) return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        await _decodeGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try { return DecodeBitmap(bytes, size); }
        catch (Exception ex) when (ex is IOException or FormatException or NotSupportedException or
            ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
        finally { _decodeGate.Release(); }
    }

    private async Task<BitmapImage?> ReadOrFetchAsync(string sizedUrl, string path, int size)
    {
        if (File.Exists(path))
        {
            try
            {
                var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
                if (await TryDecodeAsync(bytes, size).ConfigureAwait(false) is { } hit) return hit;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        if (size <= MaxDecodeSize && Uri.TryCreate(sizedUrl, UriKind.Absolute, out var uri) &&
            uri.Host is "y.gtimg.cn" or "y.qq.com" &&
            await ReadOriginalFromPreviewAsync(sizedUrl, size).ConfigureAwait(false) is { } original)
            return original;

        // A truncated file or a CDN error page must never become a permanent cache hit.
        foreach (var url in BuildCdnCandidates(sizedUrl))
        {
            try
            {
                if (ArtworkUri(url) is not { } address || _shutdown.IsCancellationRequested) return null;
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                cts.CancelAfter(TimeSpan.FromSeconds(4.5));
                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                const int maxBytes = 16 * 1024 * 1024;
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maxBytes) continue;
                await using var input = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                byte[] chunk = new byte[32768];
                int count;
                while ((count = await input.ReadAsync(chunk, cts.Token).ConfigureAwait(false)) != 0)
                {
                    if (buffer.Length + count > maxBytes) return null;
                    buffer.Write(chunk, 0, count);
                }
                var data = buffer.ToArray();
                if (await TryDecodeAsync(data, size).ConfigureAwait(false) is not { } image) continue;
                await SaveToDiskAsync(path, data).ConfigureAwait(false);
                return image;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException
                or System.Net.Sockets.SocketException) { }
        }
        return null;
    }

    private static List<string> BuildCdnCandidates(string url)
    {
        var list = new List<string>(3) { url };
        if (ArtworkUri(url)?.IdnHost.EndsWith(".music.126.net", StringComparison.Ordinal) == true)
        {
            var alt1 = SwapCdnHost(url, "p1.music.126.net");
            var alt2 = SwapCdnHost(url, "p2.music.126.net");
            if (!string.Equals(alt1, url, StringComparison.OrdinalIgnoreCase)) list.Add(alt1);
            if (!string.Equals(alt2, url, StringComparison.OrdinalIgnoreCase)) list.Add(alt2);
            if (list.Count < 3) list.Add(url);
        }
        else
        {
            list.Add(url);
        }
        return list;
    }

    private static string SwapCdnHost(string url, string targetHost)
    {
        try
        {
            var ub = new UriBuilder(url) { Host = targetHost };
            return ub.Uri.ToString();
        }
        catch
        {
            return url;
        }
    }

    private BitmapImage? DecodeLocal(string key, int size)
    {
        try
        {
            using var view = LocalArtwork.Manual(key) ?? LocalArtwork.OpenMappedPicture(key);
            if (view != null) return DecodeLocalPicture(view, size);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or ArgumentException or FormatException or OverflowException
            or System.Runtime.InteropServices.COMException)
        {
            // Unsupported mapping or image. The normal path also tries external artwork.
        }
        foreach (var bytes in LocalArtwork.ReadPictures(key))
        {
            try
            {
                using var stream = new MemoryStream(bytes, 0, bytes.Length, writable: false, publiclyVisible: true);
                return DecodeLocalPicture(stream, size);
            }
            catch (Exception ex) when (ex is IOException or FormatException or NotSupportedException
                or ArgumentException or System.Runtime.InteropServices.COMException) { }
        }
        return null;
    }

    // Tracks in a local album commonly embed the exact same JPEG. Compare bytes, never album
    // names: different editions and track-specific artwork must not share the wrong cover.
    private BitmapImage DecodeLocalPicture(Stream stream, int size)
    {
        if (size > 100) return DecodeBitmap(stream, size);
        var key = (size, Convert.ToHexString(SHA256.HashData(stream)));
        lock (_lock)
        {
            if (_artByContent.TryGetValue(key, out var weak) && weak.TryGetTarget(out var hit))
                return hit;
        }
        stream.Position = 0;
        var picture = DecodeBitmap(stream, size);
        lock (_lock)
        {
            if (_noRetention) return picture;
            if (_artByContent.Count >= 256) _artByContent.Clear();
            _artByContent[key] = new WeakReference<BitmapImage>(picture);
        }
        return picture;
    }

    private static BitmapImage DecodeBitmap(byte[] bytes, int decodeSize)
    {
        using var ms = new MemoryStream(bytes, 0, bytes.Length, writable: false, publiclyVisible: true);
        return DecodeBitmap(ms, decodeSize);
    }

    private static BitmapImage DecodeBitmap(Stream ms, int decodeSize)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        if (decodeSize >= MaxDecodeSize)
        {
            // The 400px media cover also needs a longest-edge cap. Scaling just the width
            // would enlarge small originals and over-decode portrait artwork.
            // Use the same color-profile policy for probing and decoding. WIC can
            // fail while reading metadata (WINCODEC_ERR_STREAMREAD) even when
            // the JPEG pixels are valid and the list thumbnail decodes normally.
            var frame = BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.OnDemand).Frames[0];
            if (Math.Max(frame.PixelWidth, frame.PixelHeight) > decodeSize)
            {
                if (frame.PixelWidth >= frame.PixelHeight) bmp.DecodePixelWidth = decodeSize;
                else bmp.DecodePixelHeight = decodeSize;
            }
        }
        else
        {
            bmp.DecodePixelWidth = decodeSize;
        }
        ms.Position = 0;
        // BitmapImage keeps StreamSource even with OnLoad. Disposing BufferedStream
        // releases its reference to the encoded byte array. Mapped artwork already
        // has a buffered stream owned by the caller.
        using var source = ms is MemoryStream ? new BufferedStream(ms) : null;
        bmp.StreamSource = source ?? ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private async Task SaveToDiskAsync(string path, byte[] bytes)
    {
        string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(pending, bytes).ConfigureAwait(false);
            File.Move(pending, path, overwrite: true);
            if ((Interlocked.Increment(ref _written) & 15) == 0 || bytes.Length > 2_000_000)
                _ = Task.Run(PruneDiskCacheIfOversized);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(pending); } catch { }
        }
    }

    private static string HashKey(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash.AsSpan(0, 10)).ToLowerInvariant();
    }

    private static string AppendResizeParam(string url, int size)
    {
        if (ArtworkUri(url)?.IdnHost.EndsWith(".music.126.net", StringComparison.Ordinal) == true)
        {
            int idx = url.IndexOf("?param=", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0) url = url[..idx];
            var sep = url.Contains('?') ? "&" : "?";
            return $"{url}{sep}param={size}y{size}";
        }
        return url;
    }

    /// <summary>
    /// 最小化时把大封面池整个丢掉（小缩略图留着，恢复窗口时列表不闪白）。
    /// 大封面是 RAM 里最大的一块，重进歌词页/切歌时从磁盘缓存重建，代价很低。
    /// </summary>
    public void ClearLargePool()
    {
        lock (_lock)
        {
            _largeMap.Clear();
            _largeLru.Clear();
            _largeBytes = 0;
        }
    }

    public (long TotalBytes, int FileCount) GetDiskCacheStats()
    {
        try
        {
            if (!Directory.Exists(_diskCacheDir))
                return (0, 0);
            var files = new DirectoryInfo(_diskCacheDir).GetFiles("*.jpg");
            long total = 0;
            foreach (var f in files) total += f.Length;
            return (total, files.Length);
        }
        catch
        {
            return (0, 0);
        }
    }

    public int ClearDiskCache()
    {
        int removed = 0;
        try
        {
            lock (_lock)
            {
                _artByContent.Clear();
                _smallBytes = 0;
                _smallMap.Clear();
                _smallLru.Clear();
                _largeMap.Clear();
                _largeLru.Clear();
                _largeBytes = 0;
            }

            if (Directory.Exists(_diskCacheDir))
            {
                foreach (var f in new DirectoryInfo(_diskCacheDir).GetFiles("*.jpg"))
                {
                    try { f.Delete(); removed++; } catch { }
                }
            }
        }
        catch { }
        return removed;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        _http.Dispose();
        // Active workers still release the managed semaphore in their finally blocks.
    }
}
