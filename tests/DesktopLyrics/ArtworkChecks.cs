using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

internal sealed class CoverResponse : HttpMessageHandler
{
    internal int Requests;
    internal byte[]? High;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Interlocked.Increment(ref Requests);
        var high = High;
        if (high != null && request.RequestUri!.AbsolutePath.Contains("R800x800"))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(high) });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}

public partial class MainWindow
{
    private readonly CoverResponse? _coverResponse;
    internal MainWindow(CoverResponse handler) : this()
    {
        _imageCache.Dispose();
        _coverResponse = handler;
        AsyncImage.CacheService = _imageCache = new ImageCacheService(Path.Combine(AppPaths.DataDirectory, "covers"), handler);
    }

    internal void CheckArtwork(Action<int> pump)
    {
        const string url = "https://y.gtimg.cn/music/photo_new/T002R300x300M000fixture.jpg";
        static byte[] Encode(int width)
        {
            var frame = BitmapSource.Create(width, width, 96, 96, PixelFormats.Bgr32, null,
                new byte[width * width * 4], width * 4);
            var encoder = new JpegBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        static string Key(string source, int size)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{source}#{size}"));
            return Path.Combine(AppPaths.DataDirectory, "covers", Convert.ToHexString(hash.AsSpan(0, 10)).ToLowerInvariant() + ".jpg");
        }
        static int Width(object? source) => (source as BitmapSource)?.PixelWidth ?? 0;
        void Wait(Task task)
        {
            for (int i = 0; i < 200 && !task.IsCompleted; i++) pump(20);
            if (!task.IsCompleted) throw new TimeoutException();
            task.GetAwaiter().GetResult();
        }
        static void Expect(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException("Artwork: " + message);
        }

        var fixture = Environment.GetEnvironmentVariable("PURETUNE_TEST_JPEG");
        var bytes = string.IsNullOrEmpty(fixture) ? Encode(300) : File.ReadAllBytes(fixture);
        // A zero-payload EXIF segment reproduces a WIC metadata read error on
        // affected Windows versions. No album artwork is stored in the tests.
        if (string.IsNullOrEmpty(fixture))
            bytes = [0xff, 0xd8, 0xff, 0xe1, 0, 8, 69, 120, 105, 102, 0, 0, .. bytes[2..]];
        var wire = _coverResponse!;
        var direct = url.Replace("fixture", "direct");
        File.WriteAllBytes(Key(direct, 400), bytes);
        var directImage = _imageCache.GetImageAsync(direct, 400);
        Wait(directImage);
        Expect(Width(directImage.Result) == 300 && wire.Requests == 0, "400px metadata probe rejected a valid JPEG");
        Console.WriteLine("PASS 400px decoder kept original dimensions without HTTP");
        var song = new TrackItem { Id = -1, Name = "A", Source = MusicSource.QQ, CoverUrl = url };
        File.WriteAllBytes(Key(url, 80), bytes);
        if (string.IsNullOrEmpty(fixture)) File.WriteAllBytes(Key(url, 400), [1, 2]);
        _isLyricsViewOpen = false;
        Wait(LoadArtworkAndAmbientAsync(song, default));
        Console.WriteLine($"Cold 80px disk key, 400px missing or corrupt, HTTP 503: bar={Width(MiniCoverImage.Source)} lyrics={Width(BigCoverImage.Source)} requests={wire.Requests}");
        Expect(Width(MiniCoverImage.Source) == 300 && Width(BigCoverImage.Source) == 300 && wire.Requests == 0,
            "valid original not recovered from thumbnail");
        _isLyricsViewOpen = true;
        Wait(UpgradeLyricsCoverAsync());
        Expect(Width(MiniCoverImage.Source) == 300 && Width(BigCoverImage.Source) == 300, "HD miss cleared preview");
        wire.High = Encode(800);
        Wait(UpgradeLyricsCoverAsync());
        Expect(Width(MiniCoverImage.Source) == 300 && Width(BigCoverImage.Source) == 800, "800px upgrade");
        wire.High = null;
        var other = new TrackItem { Id = -2, Source = MusicSource.QQ, CoverUrl = url.Replace("fixture", "other") };
        Wait(LoadArtworkAndAmbientAsync(other, default));
        pump(100);
        Expect(MiniCoverImage.Source == null && BigCoverImage.Source == null, "old picture reused on different song");
        wire.High = Encode(800);
        Wait(UpgradeLyricsCoverAsync());
        Expect(Width(MiniCoverImage.Source) > 0 && Width(BigCoverImage.Source) == 800, "HD-only recovery");
        Console.WriteLine("PASS HD-only response restored both covers");
        wire.High = null;
        _isLyricsViewOpen = false;
        var warm = url.Replace("fixture", "warm");
        File.WriteAllBytes(Key(warm, 96), bytes);
        Wait(_imageCache.GetImageAsync(warm, 96));
        File.Delete(Key(warm, 96));
        song.CoverUrl = warm;
        Wait(LoadArtworkAndAmbientAsync(song, default));
        Expect(Width(MiniCoverImage.Source) == 96 && Width(BigCoverImage.Source) == 96, "lost RAM fallback");
        var stale = LoadArtworkAndAmbientAsync(other, default);
        Wait(LoadArtworkAndAmbientAsync(song, default));
        Wait(stale);
        Expect(Width(MiniCoverImage.Source) == 96 && Width(BigCoverImage.Source) == 96, "stale callback");
        Console.WriteLine("PASS playback bar and lyrics, disk original, HD failure, 800 upgrade, distinct tracks, RAM only and rapid switch");
    }
}
