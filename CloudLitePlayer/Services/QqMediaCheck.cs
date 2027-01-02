using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal static class QqMediaCheck
{
    private const int Block = 32 * 1024;
    private const int MaxBytes = 256 * 1024 * 1024;
    private static readonly HttpClient Transport = new(PublicHandler()) { Timeout = TimeSpan.FromSeconds(12) };

    internal static SocketsHttpHandler PublicHandler() => new()
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = async (context, ct) =>
        {
            var endpoint = context.DnsEndPoint;
            var ips = await System.Net.Dns.GetHostAddressesAsync(endpoint.Host, ct).ConfigureAwait(false);
            if (ips.Length == 0 || !ips.All(NeteaseAudioUrlPolicy.IsPublicAddress))
                throw new HttpRequestException("媒体地址不可用");
            foreach (var ip in ips)
            {
                try { return await NeteaseAudioUrlPolicy.ConnectSocketAsync(ip, endpoint.Port, ct).ConfigureAwait(false); }
                catch (System.Net.Sockets.SocketException) { ct.ThrowIfCancellationRequested(); }
            }
            throw new HttpRequestException("媒体连接失败");
        }
    };

    internal static bool Supports(TrackItem song) =>
        song.Source == MusicSource.QQ && ValidId(song.ExternalId) &&
        (string.IsNullOrEmpty(song.MediaMid) || ValidId(song.MediaMid));
    internal static bool ValidId(string? mid) =>
        mid is { Length: > 0 and <= 64 } && mid.All(char.IsAsciiLetterOrDigit);

    internal static bool TryAddress(string url, string fileId, [NotNullWhen(true)] out Uri? media)
    {
        media = null;
        if (!ValidId(fileId) || !TryMediaUri(url, out var u)) return false;
        if (u.AbsolutePath != $"/C400{fileId}.m4a" && u.AbsolutePath != $"/M500{fileId}.mp3") return false;
        media = u;
        return true;
    }

    internal static bool TryMediaUri(string url, [NotNullWhen(true)] out Uri? media)
    {
        media = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) ||
            u.Scheme is not ("http" or "https") || !u.IsDefaultPort || u.UserInfo.Length != 0 ||
            u.Fragment.Length != 0 || u.HostNameType != UriHostNameType.Dns || url.Contains('\\')) return false;
        var host = u.IdnHost;
        if (host != "aqqmusic.tc.qq.com" &&
            host != "isure.stream.qqmusic.qq.com" && host != "ws.stream.qqmusic.qq.com" &&
            host != "dl.stream.qqmusic.qq.com" && host != "ws6.stream.qqmusic.qq.com" &&
            host != "isure6.stream.qqmusic.qq.com") return false;
        media = u.Scheme == "https" ? u : new UriBuilder(u) { Scheme = "https", Port = -1 }.Uri;
        return true;
    }

    private static async Task<(byte[] Data, int Length)?> ReadAsync(HttpClient client, Uri uri, int offset,
        int? expected, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Referrer = new Uri("https://y.qq.com/");
        request.Headers.Range = new RangeHeaderValue(offset, offset + Block - 1);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        var h = response.Content.Headers;
        if ((int)response.StatusCode is 408 or 429 or >= 500) throw new HttpRequestException();
        if (response.StatusCode != HttpStatusCode.PartialContent ||
            h.ContentRange is not { Unit: "bytes", From: long first, To: long last, Length: long size } ||
            first != offset || size is < 1024 or > MaxBytes || (expected.HasValue && size != expected) ||
            last != Math.Min(size - 1, offset + Block - 1) || last < first ||
            h.ContentLength != last - first + 1 || h.ContentEncoding.Count != 0 ||
            h.ContentType?.MediaType?.ToLowerInvariant() is not
                ("audio/mp4" or "audio/m4a" or "audio/x-m4a" or "audio/mpeg" or "audio/mp3" or "application/octet-stream"))
            return null;
        var data = new byte[(int)(last - first + 1)];
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return (data, (int)size);
    }

    internal static async Task<ListenSample> MeasureAsync(Uri uri, long expectedMs, long size128, HttpClient? transport,
        CancellationToken ct)
    {
        var client = transport ?? Transport;
        if (await ReadAsync(client, uri, 0, null, ct).ConfigureAwait(false) is not { } head)
            return new(QqAccess.Unverified);
        long measured;
        if (uri.AbsolutePath.EndsWith(".m4a", StringComparison.Ordinal))
        {
            measured = M4aDuration(head.Data, head.Length, true, out var next);
            // If the audio payload precedes the movie header, follow the declared box length once.
            if (measured == 0 && next > 0 && next >= head.Data.Length - 7 &&
                await ReadAsync(client, uri, next, head.Length, ct).ConfigureAwait(false) is { } more)
                measured = M4aDuration(more.Data, head.Length - next, false, out _);
        }
        else
        {
            measured = Mp3Duration(head.Data, head.Length, size128);
            // The catalogue may describe the full MP3 while the server returned a preview.
            // An unmatched size can only prove a short clip, never full playback.
            if (measured == 0 && expectedMs >= 45000 && head.Length != size128 &&
                Mp3Duration(head.Data, head.Length, head.Length) is >= 28000 and <= 32000 and var preview)
                return new(QqAccess.Short, preview);
        }
        // A header declaring a long movie can survive truncation to a short preview.
        // Less than 16 kbit/s is implausible for either of the two supported files.
        if (measured > 0 && head.Length < measured * 2) return new(QqAccess.Unverified);
        return Classify(expectedMs, measured);
    }

    internal static ListenSample Classify(long expectedMs, long measuredMs)
    {
        if (measuredMs <= 0 || expectedMs < 45000 || expectedMs > 24 * 3600_000)
            return new(QqAccess.Unverified);
        if (measuredMs < expectedMs - 2000) return new(QqAccess.Short, measuredMs);
        if (measuredMs > expectedMs + 2000) return new(QqAccess.Unverified);
        return new(QqAccess.DurationMatches, measuredMs);
    }

    // Only parse sized top-level boxes and the movie header directly inside moov.
    // Do not mistake a sequence of bytes in mdat for an mvhd header.
    internal static long M4aDuration(ReadOnlySpan<byte> input, int length, bool first, out int next)
    {
        next = -1;
        if (first && (input.Length < 16 || !input.Slice(4, 4).SequenceEqual("ftyp"u8))) return 0;
        for (int offset = 0, boxes = 0; boxes < 64 && offset <= length - 8; boxes++)
        {
            if (offset > input.Length - 8)
            {
                if (first) next = offset;
                return 0;
            }
            var box = input[offset..];
            uint size = BinaryPrimitives.ReadUInt32BigEndian(box);
            if (size < 8 || size > length - offset) return 0;
            if (box.Slice(4, 4).SequenceEqual("moov"u8))
            {
                var inner = box[8..Math.Min(box.Length, (int)size)];
                int remaining = (int)size - 8;
                while (inner.Length >= 8)
                {
                    uint innerSize = BinaryPrimitives.ReadUInt32BigEndian(inner);
                    if (innerSize < 8 || innerSize > remaining || innerSize > inner.Length) return 0;
                    if (inner.Slice(4, 4).SequenceEqual("mvhd"u8))
                    {
                        var header = inner[8..(int)innerSize];
                        if (header.Length < 20 || header[0] > 1) return 0;
                        bool v1 = header[0] == 1;
                        if (v1 && header.Length < 32) return 0;
                        uint scale = BinaryPrimitives.ReadUInt32BigEndian(header[(v1 ? 20 : 12)..]);
                        ulong duration = v1 ? BinaryPrimitives.ReadUInt64BigEndian(header[24..]) :
                            BinaryPrimitives.ReadUInt32BigEndian(header[16..]);
                        if (scale == 0 || duration == 0 || !v1 && duration == uint.MaxValue || duration > 86400UL * scale) return 0;
                        return (long)(duration * 1000 / scale);
                    }
                    remaining -= (int)innerSize;
                    inner = inner[(int)innerSize..];
                }
                return 0;
            }
            offset += (int)size;
        }
        return 0;
    }

    // QQ M500 is a standard 128 kbps stream. Require the catalogue's file length
    // and two consecutive MPEG-1 Layer III frames before estimating its duration.
    internal static long Mp3Duration(ReadOnlySpan<byte> input, int length, long size128)
    {
        if (size128 != length || length < 1024 || input.Length < 10) return 0;
        int start = 0;
        if (input.StartsWith("ID3"u8))
        {
            for (int i = 6; i < 10; i++)
            {
                if (input[i] >= 128) return 0;
                start = start * 128 + input[i];
            }
            start += 10;
        }
        int offset = start;
        for (int i = 0; i < 2; i++)
        {
            if (offset > input.Length - 4 || input[offset] != 0xff || (input[offset + 1] & 0xfe) != 0xfa ||
                (input[offset + 2] >> 4) != 9) return 0;
            int freq = ((input[offset + 2] >> 2) & 3) switch { 0 => 44100, 1 => 48000, 2 => 32000, _ => 0 };
            if (freq == 0) return 0;
            offset += 144 * 128000 / freq + ((input[offset + 2] >> 1) & 1);
        }
        return offset <= length ? (length - start) / 16 : 0;
    }
}
