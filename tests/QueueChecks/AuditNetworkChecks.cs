using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using Tags = CloudLitePlayer.Services.LyricTags.LocalMusicMetadataReader;

internal static class AuditNetworkChecks
{
    private static void Check(bool ok, string scenario)
    {
        if (!ok) throw new InvalidOperationException("Network audit: " + scenario);
    }

    internal static void Run()
    {
        string root = Directory.CreateTempSubdirectory("PT-network-").FullName;
        try
        {
            const string expected = @"G:\Music 测试\Data\Runtime\Standard\PureTune.exe";
            Check(AppPaths.SameHostPath(expected, expected.ToLowerInvariant()) &&
                AppPaths.SameHostPath(expected, @"\\?\" + expected) &&
                !AppPaths.SameHostPath(expected, @"\\?\" + expected.Replace("Standard", "Compatible")) &&
                !AppPaths.SameHostPath(expected, @"\\.\" + expected) &&
                !AppPaths.SameHostPath(expected, @"\\?\UNC\" + expected) &&
                !AppPaths.SameHostPath(expected, null), "launcher exact host path");
            CheckArtwork(root);
            var box = Convert.FromHexString("000000016D6F6F76FFFFFFFFFFFFFFF0");
            byte[] asf = new byte[54];
            Convert.FromHexString("3026B2758E66CF11A6D900AA0062CE6C").CopyTo(asf, 0);
            asf[16] = 54;
            BinaryPrimitives.WriteUInt64LittleEndian(asf.AsSpan(46), ulong.MaxValue - 15);
            foreach (var (name, bytes) in new[] { ("box.m4a", box), ("object.wma", asf) })
            {
                string path = Path.Combine(root, name);
                File.WriteAllBytes(path, bytes);
                var watch = Stopwatch.StartNew();
                _ = Tags.TryRead(path);
                Check(watch.ElapsedMilliseconds < 200, name);
            }
            _ = LocalMusicCatalog.Artists("A feat. B");
            var sw = Stopwatch.StartNew();
            Check(LocalMusicCatalog.Artists(new string(' ', 20000) + "A").SequenceEqual(new[] { "A" })
                && sw.ElapsedMilliseconds < 100, "linear credits");
            string flac = Path.Combine(root, "metadata.flac");
            using (var output = new BinaryWriter(File.Create(flac)))
            {
                output.Write("fLaC"u8);
                output.Write(new byte[] { 0, 0, 0, 34 });
                var info = new byte[34];
                BinaryPrimitives.WriteUInt64BigEndian(info.AsSpan(10), (44100UL << 44) | 44100UL);
                output.Write(info);
                const int length = 8 + 2000 * 12;
                output.Write(new byte[] { 0x84, 0, length >> 8, length & 255 });
                output.Write(0);
                output.Write(2000);
                for (int i = 0; i < 2000; i++) { output.Write(8); output.Write("ARTIST=A"u8); }
                output.Write(new byte[] { 255, 248, 0, 0 });
            }
            Check(LocalMusicMetadataReader.TryRead(flac)?.Artist.Length is > 4000 and <= 4096, "artist cap");
            try { new SongFileStore(root).DownloadFolder("//example.invalid/share"); Check(false, "UNC"); }
            catch (IOException) { }
            Check(LocalCacheService.LoadPlaylistTracks("../startup_cache") == null, "cache traversal");
            try { LocalCacheService.PlaylistPath("../startup_cache"); Check(false, "key"); }
            catch (InvalidDataException) { }
            Check(ImageCacheService.ArtworkUri("http://p2.music.126.net/image")?.Scheme == "https" &&
                ImageCacheService.ArtworkUri("https://example.invalid/y.qq.com") == null &&
                ImageCacheService.ArtworkUri("https://a@y.gtimg.cn/image") == null &&
                !QQMusicApiClient.ValidLoginUri(new Uri("https://graph.qq.com.example.invalid/")) &&
                QQMusicApiClient.ValidLoginUri(new Uri("https://ssl.ptlogin2.graph.qq.com/")) &&
                !QqMediaCheck.TryMediaUri("https://graph.qq.com/song", out _) &&
                QqMediaCheck.TryMediaUri("http://ws.stream.qqmusic.qq.com/song", out var address) &&
                address.Scheme == "https", "hosts and upgrade");
            var transfers = new CacheTransfers();
            transfers.SlowDown(MusicSource.QQ, TimeSpan.FromDays(1));
            var lane = typeof(CacheTransfers).GetField("_qq", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(transfers)!;
            long next = (long)lane.GetType().GetField("Next", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(lane)!;
            Check(next - Environment.TickCount64 is > 58000 and <= 60000, "retry-after");
            string net = Path.Combine(root, "session.json"), qq = Path.Combine(root, "qq_cookie.txt");
            File.WriteAllText(net, "{\"MUSIC_U\":\"FixtureSecret\"}");
            File.WriteAllText(qq, "uin=12345; qm_keyst=FixtureSecret; p_skey=removed");
            using (var a = new NeteaseApiClient(new HttpClientHandler(), net))
            using (var b = new QQMusicApiClient(new HttpClientHandler(), true, root))
                Check(a.HasAccountSession && b.AccountId == "12345", "legacy identity");
            foreach (var file in new[] { net, qq })
            {
                var value = LoginFile.Read(file, out bool legacy);
                Check(!legacy && value.Contains("FixtureSecret") && !value.Contains("p_skey") &&
                    !File.ReadAllText(file).Contains("FixtureSecret"), "encrypted migration");
                File.WriteAllText(file + ".tmp", "stale");
            }
            using (var a = new NeteaseApiClient(new HttpClientHandler(), net))
            using (var b = new QQMusicApiClient(new HttpClientHandler(), true, root))
            {
                Check(a.HasAccountSession && b.AccountId == "12345", "encrypted reload");
                a.Logout();
                b.ClearCookie();
            }
            foreach (var file in new[] { net, qq })
                Check(!File.Exists(file) && !File.Exists(file + ".tmp"), "logout");
            File.WriteAllText(net, "{\"MUSIC_U\":\"retain\"}");
            using (File.Open(net, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var a = new NeteaseApiClient(new HttpClientHandler(), net))
                Check(a.HasAccountSession && File.ReadAllText(net).Contains("retain"), "failed migration preserved");
            Console.WriteLine("PASS session migration, URL and path policy, retry cap, bounded metadata");
        }
        finally { Directory.Delete(root, true); }
    }
    private sealed class Offline : HttpMessageHandler
    {
        internal int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    private static void CheckArtwork(string root)
    {
        const string url = "https://y.gtimg.cn/music/photo/cover.jpg";
        var proxy = new Uri("http://127.0.0.1:7897");
        IPAddress[] fake = [IPAddress.Parse("198.18.0.5"), IPAddress.Parse("198.19.2.3")];
        Check(ImageCacheService.CanRelayArtwork(new Uri(url), proxy, fake) &&
            ImageCacheService.CanRelayArtwork(new Uri("https://p4.music.126.net/avatar"), new Uri("http://[::1]:7897"), fake) &&
            !ImageCacheService.CanRelayArtwork(new Uri(url), null, fake) &&
            !ImageCacheService.CanRelayArtwork(new Uri(url), new Uri("http://192.168.1.1"), fake) &&
            !ImageCacheService.CanRelayArtwork(new Uri(url), new Uri("http://test@127.0.0.1"), fake) &&
            !ImageCacheService.CanRelayArtwork(new Uri("https://y.gtimg.cn.invalid/"), proxy, fake) &&
            !ImageCacheService.CanRelayArtwork(new Uri("http://y.gtimg.cn/"), proxy, fake) &&
            !ImageCacheService.CanRelayArtwork(new Uri(url), proxy, []) &&
            !ImageCacheService.CanRelayArtwork(new Uri(url), proxy, [fake[0], IPAddress.Loopback]) &&
            !ImageCacheService.CanRelayArtwork(new Uri(url), proxy, [fake[1], IPAddress.Parse("8.8.8.8")]) &&
            !ImageCacheService.CanRelayArtwork(new Uri(url), proxy, [IPAddress.Parse("10.0.0.1")]) &&
            !NeteaseAudioUrlPolicy.IsPublicAddress(fake[0]), "artwork synthetic DNS isolation");
        var transport = new Offline();
        var folder = Path.Combine(root, "artwork");
        using var cache = new ImageCacheService(folder, transport);
        var key = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url + "#72"));
        var path = Path.Combine(folder, Convert.ToHexString(key.AsSpan(0, 10)).ToLowerInvariant() + ".jpg");
        var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(
            System.Windows.Media.Imaging.BitmapSource.Create(160, 120, 96, 96,
                System.Windows.Media.PixelFormats.Bgr24, null, new byte[160 * 120 * 3], 160 * 3)));
        using (var output = File.Create(path)) encoder.Save(output);
        var thumb = cache.GetImageAsync(url, 64).GetAwaiter().GetResult();
        Check(thumb is { PixelWidth: 64, PixelHeight: 48 } && transport.Requests == 0,
            "72px track cache supplies 64px sidebar offline");
        Check(cache.GetImageAsync(url + "?other", 64).GetAwaiter().GetResult() == null && transport.Requests > 0,
            "different artwork cannot borrow cached bytes");
    }
}
