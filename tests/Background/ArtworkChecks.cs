using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using Windows.Storage.Streams;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // Read the streams retained by this test process only. Never enumerate or control other sessions.
    internal async Task CheckArtworkAsync()
    {
        Loaded -= MainWindow_Loaded;
        _fullscreenWatchTimer.Stop();
        ShowActivated = false;
        ShowInTaskbar = true;
        WindowState = WindowState.Minimized;
        Show();
        using var service = new SmtcService();
        if (!service.Initialize(new WindowInteropHelper(this).Handle)) throw new Exception("SMTC unavailable");
        _smtc = service;
        static object? Field(object obj, string field) =>
            (obj.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)
             ?? throw new MissingFieldException(field)).GetValue(obj);
        var preview = Field(_taskbarPreview, "_preview")!;
        byte[]? Taskbar() => (byte[]?)Field(preview, "_jpeg");
        InMemoryRandomAccessStream? Media() => (InMemoryRandomAccessStream?)Field(service, "_thumbStream");
        static (int, int) Dimensions(Stream stream)
        {
            var frame = new JpegBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            return (frame.PixelWidth, frame.PixelHeight);
        }
        async Task Verify(string label, (int, int) media, (int, int) bar)
        {
            for (int i = 0; i < 200 && (Taskbar() == null || Media() == null); ++i) await Task.Delay(10);
            using var copy = Media()?.CloneStream() ?? throw new Exception(label + " missing SMTC");
            copy.Seek(0);
            using var input = copy.AsStreamForRead();
            var actual = Dimensions(input);
            using var jpeg = new MemoryStream(Taskbar() ?? throw new Exception(label + " missing taskbar"));
            var small = Dimensions(jpeg);
            Console.WriteLine($"{label} SMTC={actual} taskbar={small}");
            if (actual != media || small != bar) throw new Exception($"{label} expected {media} and {bar}");
        }
        static BitmapSource Make(int w, int h)
        {
            var bytes = new byte[w*h];
            Array.Fill(bytes, (byte)127);
            var bmp = BitmapSource.Create(w,h,96,96,PixelFormats.Gray8,null,bytes,w);
            bmp.Freeze();
            return bmp;
        }
        TrackItem Track(int id, int w, int h)
        {
            var key = LocalArtwork.ManualPath(id);
            Directory.CreateDirectory(Path.GetDirectoryName(key)!);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(Make(w,h)));
            using (var f = File.Create(key)) png.Save(f);
            return new TrackItem { Name = $"Offline cover {id}", Source = MusicSource.Local,
                LocalFilePath = key + ".wav", Id = id, CoverUrl = LocalArtwork.Register(key,id) };
        }
        var wide = Track(71, 1200, 720);
        var tall = Track(72, 300, 600);
        var tiny = Track(73, 83, 61);
        _isInLowPowerBackground = true;
        foreach (var (track, media, bar) in new[] {
            (wide, (400,240), (200,120)), (tall, (200,400), (100,200)), (tiny, (83,61), (83,61)) })
        {
            PublishNowPlaying(track);
            await LoadArtworkAndAmbientAsync(track, default);
            await Verify(track.Name, media, bar);
            if (!_artworkDeferred) throw new Exception("Expected background cover path");
        }
        // Bypass the cache once to exercise the encoder cap, including the old 0.99 threshold.
        await PushSmtcThumbnailAsync(Make(401,401), default);
        await Verify("direct 401px", (400,400), (200,200));
        var current = Media();
        var queued = Enumerable.Range(0, 8).Select(i => {
            PublishNowPlaying(i % 2 == 0 ? wide : tall);
            return PushSmtcThumbnailAsync(Make(800,800), default);
        }).ToArray();
        PublishNowPlaying(tiny);
        await PushSmtcThumbnailAsync(Make(83,61), default);
        await Task.WhenAll(queued);
        await Verify("rapid changes", (83,61), (83,61));
        using var cts = new CancellationTokenSource();
        var aborted = PushSmtcThumbnailAsync(Make(900,300), cts.Token);
        cts.Cancel();
        await aborted;
        await PushSmtcThumbnailAsync(Make(800,800), cts.Token);
        await Verify("cancel", (83,61), (83,61));

        // Invalidate an in-flight WinRT write independently of the encoder's generation check.
        var stale = service.UpdateThumbnailAsync(Taskbar()!, default);
        var missing = new TrackItem { Name = "Missing", Id = 75, Source = MusicSource.QQ };
        PublishNowPlaying(missing);
        await stale;
        await LoadArtworkAndAmbientAsync(missing, default);
        if (Media() != null || Taskbar() != null) throw new Exception("Stale artwork with no cover");
        PublishNowPlaying(wide);
        await LoadArtworkAndAmbientAsync(wide, default);
        _isInLowPowerBackground = _coverAnimationsSuspended = false;
        await LoadArtworkAndAmbientAsync(wide, default);
        await Verify("resume", (400,240), (200,120));
        if (_artworkDeferred || current == Media()) throw new Exception("Did not resume artwork");
        var late = PushSmtcThumbnailAsync(Make(480,480), default);
        ResetEmptyQueue();
        await late;
        if (Media() != null || Taskbar() != null) throw new Exception("Stale artwork after queue clear");
        Console.WriteLine("PASS isolated media artwork, missing track and queue clear");
    }
}
