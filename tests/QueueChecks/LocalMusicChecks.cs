using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class LocalMusicChecks
{
    private static void Check(bool ok, string what)
    {
        if (!ok) throw new InvalidOperationException(what);
    }

    private static async Task CheckMappedThumbnails(string dir)
    {
        static byte[] Box(string tag, params byte[][] content)
        {
            var output = new byte[8 + content.Sum(x => x.Length)];
            BinaryPrimitives.WriteInt32BigEndian(output, output.Length);
            Encoding.ASCII.GetBytes(tag).CopyTo(output, 4);
            int pos = 8;
            foreach (var part in content) { part.CopyTo(output, pos); pos += part.Length; }
            return output;
        }

        // A minimal audio track with an iTunes covr atom. No external media or network required.
        var header = new byte[20];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(12), 1000);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(16), 2000);
        var track = Box("trak", Box("mdia", Box("hdlr", new byte[8], "soun"u8.ToArray()),
            Box("mdhd", header), Box("minf", Box("stbl", Box("stsd", new byte[8], Box("alac"))))));
        string Create(string name, byte value)
        {
            var image = BitmapSource.Create(128, 128, 96, 96, PixelFormats.Gray8, null,
                Enumerable.Repeat(value, 128 * 128).ToArray(), 128);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var data = new MemoryStream();
            png.Save(data);
            var art = Box("covr", Box("data", new byte[8], data.ToArray()));
            var file = Path.Combine(dir, name + ".m4a");
            File.WriteAllBytes(file, [.. Box("mdat", new byte[4]),
                .. Box("moov", track, Box("udta", Box("meta", new byte[4], Box("ilst", art))))]);
            return LocalArtwork.Register(file, 0);
        }

        string first = Create("track one", 42);
        string second = Create("同专辑", 42);
        string third = Create("另一张图", 87);
        using var cache = new ImageCacheService();
        var thumb = await cache.GetImageAsync(first, 72);
        Check(thumb is { IsFrozen: true, PixelWidth: 72, StreamSource: BufferedStream }, "Mapped WPF thumbnail");
        Check(ReferenceEquals(thumb, await cache.GetImageAsync(second, 72)), "Share identical local artwork");
        var other = await cache.GetImageAsync(third, 72);
        Check(other != null && !ReferenceEquals(thumb, other), "Distinct artwork stays distinct");
        Check((await cache.GetLyricsCoverAsync(first))?.PixelWidth == 128, "Keep separate high resolution artwork");
        var pixels = new byte[72 * 72 * 4];
        thumb!.CopyPixels(pixels, 72 * 4, 0);
        Check(pixels[0] == 42, "Decoded image survives disposal of the mapped view");
        var cover = await cache.GetImageAsync(first, 320);
        Check(cover != null && cache.SetBackgroundBudget(true) > 0 &&
              cache.TryGetCached(first, 320) == null && cache.TryGetCached(first, 72) == thumb,
              "Trim large images and retain recent thumbnails");
        Check(await cache.GetImageAsync(third, 320) != null && cache.TryGetCached(third, 320) == null,
              "Background decode must not refill the foreground pool");
        cache.SetBackgroundBudget(false);
        var restored = await cache.GetImageAsync(first, 320);
        Check(restored != null && cache.TryGetCached(first, 320) == restored, "Restore cache budget");
        Console.WriteLine("PASS background artwork eviction, skip and restore");
    }

    public static async Task Run()
    {
        var dir = Directory.CreateTempSubdirectory("PureTune-test-本地 ").FullName;
        try
        {
            string file = Path.Combine(dir, "01. 歌手 - 曲名.wav");
            using (var writer = new BinaryWriter(File.Create(file)))
            {
                writer.Write("RIFF"u8); writer.Write(8036); writer.Write("WAVEfmt "u8); writer.Write(16);
                writer.Write((short)1); writer.Write((short)1); writer.Write(8000); writer.Write(8000);
                writer.Write((short)1); writer.Write((short)8); writer.Write("data"u8);
                writer.Write(8000); writer.Write(new byte[8000]);
            }
            var art = new byte[] { 1, 2, 3 };
            File.WriteAllBytes(Path.Combine(dir, "cover.jpg"), art);
            var sidecar = Path.ChangeExtension(file, ".lrc");
            File.WriteAllText(sidecar, "[00:00.50]local");
            var index = Path.Combine(dir, "index.json");
            var library = new LocalMusicLibraryService(index);
            var batch = await library.ImportAsync([dir], true);
            Check(batch.AddedCount == 1 && batch.SkippedCount == 0, "Ignore artwork and LRC during import");
            var song = batch.Tracks.Single();
            Check(LocalLyricsMatcher.Query(song) == "曲名 歌手", "Extract artist and title from file name");
            Check(LocalArtwork.ReadPictures(song.CoverUrl).Single().SequenceEqual(art), "Adjacent artwork");
            var artFile = Path.Combine(dir, "cover.jpg");
            File.Delete(artFile);
            Check(!LocalArtwork.ReadPictures(song.CoverUrl).Any(), "Missing cover");
            using (var huge = File.Create(artFile)) huge.SetLength(16 * 1024 * 1024 + 1);
            Check(!LocalArtwork.ReadPictures(song.CoverUrl).Any(), "Oversized cover");
            File.WriteAllBytes(artFile, art);
            Check(!LocalArtwork.ReadPictures("local-art:" + file).Any(), "No arbitrary file URI");
            Check((await library.ImportAsync([file], false)).DuplicateCount == 1, "Duplicate import");
            await CheckMappedThumbnails(dir);
            var broken = Path.Combine(dir, "broken.m4a");
            File.WriteAllBytes(broken, new byte[20]);
            Check(LocalMusicMetadataReader.TryRead(broken) == null, "Reject unsupported or truncated MP4");

            TrackItem Candidate(string name, string artist = "歌手", long length = 1000) =>
                new() { Name = name, Artists = artist, DurationMs = length };
            Check(LocalLyricsMatcher.Score(song, Candidate("曲名")) >= 0, "Accept same recording");
            Check(LocalLyricsMatcher.Score(song, Candidate("曲名 (Live)")) < 0, "Reject live version");
            Check(LocalLyricsMatcher.Score(song, Candidate("曲名", "另一位")) < 0, "Reject wrong artist");
            Check(LocalLyricsMatcher.Score(song, Candidate("曲名", length: 180000)) < 0, "Reject wrong duration");
            var matcher = new LocalLyricsMatcher(null!, null!, Path.Combine(dir, "lyrics"));
            async Task<LocalLyrics> Offline() => await matcher.ResolveAsync(song, MusicSource.QQ, false, default);
            Check((await Offline()).Lines.Single().Text == "local", "Local LRC");
            var lines = new List<LyricLine> { new() { Time = TimeSpan.FromMilliseconds(10),
                Text = "test", Translation = "译", Romanization = "音", Words = [new(0, 4, 10, 200)] } };
            Check(matcher.Save(song, new(lines, "source"), default), "Cache automatic version");
            Check((await Offline()).Lines.Single().Text == "local", "Sidecar wins over automatic");
            Check(matcher.Save(song, new(lines, "choice", true), default), "Save manual override");
            var saved = (await Offline()).Lines.Single();
            Check(saved.Words.Single().DurationMs == 200 && saved.Translation == "译" && saved.Romanization == "音",
                "Manual override with native word timings and additional languages");
            var cloud = new TrackItem { Id = song.Id, Source = MusicSource.Netease, Name = "曲名" };
        var qq = new TrackItem { Id = -747, Source = MusicSource.QQ, ExternalId = "safe-id" };
        Check(matcher.Save(cloud, new(lines, "QQ 歌词", true), default), "Alternate for Netease");
        Check(matcher.Save(qq, new(lines, "网易歌词", true), default), "Alternate for QQ");
        var reloaded = new LocalLyricsMatcher(null!, null!, Path.Combine(dir, "lyrics"));
        Check((await reloaded.ResolveAsync(cloud, MusicSource.QQ, false, default)).Source == "QQ 歌词" &&
              (await reloaded.ResolveAsync(qq, MusicSource.Netease, false, default)).Source == "网易歌词" &&
              (await Offline()).Source == "choice", "Remember each audio source without collisions");
        reloaded.Reset(qq);
        Check((await reloaded.ResolveAsync(cloud, MusicSource.Netease, false, default)).Timed, "Reset isolated to song");
        reloaded.Reset(cloud);
        matcher.Reset(song);
            Check((await Offline()).Lines.Single().Text == "local", "Restore sidecar");
            Check((await library.RemoveAsync(file)).Count == 0 &&
                (await new LocalMusicLibraryService(index).LoadAsync()).Count == 0, "Persist removal");
            Check((await library.ImportAsync([file], false)).AddedCount == 1, "Reimport after removal");
            Check((await library.ClearAsync()).Count == 0 && File.Exists(file) && File.Exists(sidecar), "Keep originals");
            TrackItem Song(string artist, string album, string owner, int disc, int number) => new()
            {
                Source = MusicSource.Local, Artists = artist, Album = album, LocalFilePath = file,
                LocalTags = new LocalTrackTags(owner, "2016-01-01", disc, number)
            };
            var duet = Song("甲 / 乙", "自傳", "甲", 1, 2);
            var first = Song("甲", "自传", "甲", 1, 1);
            var secondDisc = Song("甲", "自传", "甲", 2, 1);
            var unrelated = Song("丙", "自传", "丙", 1, 1);
            TrackItem[] catalog = [duet, secondDisc, unrelated, first];
            var albums = LocalMusicCatalog.Build(catalog, LocalSection.Albums, default);
            var artists = LocalMusicCatalog.Build(catalog, LocalSection.Artists, default);
            Check(albums.Count == 2 && albums.Single(a => a.Songs.Count == 3).Songs.SequenceEqual([first, duet, secondDisc]),
                "Group spelling variants, keep unrelated albums separate, order by disc and track");
            Check(artists.Count == 3 && artists[0].Name == "甲" && artists[0].Songs.Count == 3 &&
                artists.Single(g => g.Name == "乙").Songs.Single() == duet, "One entry per performer including duets");
            var sparse = Song("乙", "自传", "", 1, 3);
            var noCredit = Song("甲", "自传", "", 2, 2);
            noCredit.LocalFilePath = Path.Combine(dir, "another", "copy.wav");
            Check(LocalMusicCatalog.Build([first, sparse, noCredit], LocalSection.Albums, default).Count == 1,
                "Use album artist from sibling and solo credit across folders when album artist missing");
            var second = Path.Combine(dir, "02. 歌手 - 第二首.wav");
            File.Copy(file, second);
            await library.ImportAsync([second], false);
            Check((await library.RemoveManyAsync([file, second])).Count == 0 && File.Exists(file) && File.Exists(second)
                && (await new LocalMusicLibraryService(index).LoadAsync()).Count == 0, "Bulk removal only changes the index");
            Console.WriteLine("PASS local albums, artists, ordering and non-destructive bulk removal");
            Console.WriteLine("PASS local library, cover fallback, version matching, offline/manual lyrics, non-destructive removal");
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
