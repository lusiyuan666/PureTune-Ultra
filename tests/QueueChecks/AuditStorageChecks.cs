using System.IO;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class AuditStorageChecks
{
    private static void Check(bool pass, string label)
    {
        if (!pass) throw new Exception(label);
    }

    internal static async Task Run()
    {
        Check(SongFileStore.MatchesHeader("fLaC12345678"u8, ".flac") &&
              SongFileStore.MatchesHeader("OggS12345678"u8, ".ogg") &&
              !SongFileStore.MatchesHeader("OggS12345678"u8, ".flac") &&
              !SongFileStore.MatchesHeader("OggS"u8, ".ogg"), "audio signatures");
        var line = OfflineLyrics.Parse("[00:01.00]<00:01.00> Hello <00:02.00>World", 3000).Single();
        Check(line.Text == "Hello World" && line.Words.Count == 2 &&
              line.Words[0].Offset == 0 && line.Words[0].Length == 6 &&
              line.Words[1].Offset == 6 && line.Words[1].Length == 5, "trimmed offsets");
        if (IntPtr.Size == 8)
        {
            using var tray = new TrayIconService(IntPtr.Zero, () => false);
            using var keys = new GlobalHotkeyService(IntPtr.Zero);
            var value = new IntPtr(0x1_0000_0202L);
            Check(tray.ProcessMessage(0x8101, value) && !keys.ProcessMessage(0x312, value), "64-bit message");
        }

        const string cover = "https://y.gtimg.cn/music/photo_new/T002R300x300M000abc.jpg";
        var song = new TrackItem { Id = -88, Source = MusicSource.QQ, ExternalId = "abc", Name = "fixture", CoverUrl = cover };
        var run = new CacheRun();
        Parallel.For(0, 500, i =>
        {
            run.Finish(song, SongCacheResult.Failed);
            run.AddSaved(3);
            var frame = run.Snapshot();
            Check(frame.Done[MusicSource.QQ] == frame.FailedSongs.Count(x => x.Id == -88) &&
                  frame.Bytes == frame.Saved * 3L, "atomic progress");
        });
        Check(run.Snapshot() is { Bytes: 1500, Saved: 500, FailedSongs.Length: 500 }, "concurrent totals");

        string dir = Directory.CreateTempSubdirectory("pt-storage-").FullName;
        try
        {
            string file = Path.Combine(dir, "lists.json");
            string backup = Path.Combine(dir, "export.json");
            File.WriteAllText(file + ".lock", "");
            var store = new DevicePlaylistStore(file);
            var book = new DeviceBook(1, [DevicePlaylistStore.Append(new(Guid.NewGuid(), "fixture", []), [song])]);
            var empty = await store.Load();
            using (var busy = File.Open(file + ".lock", FileMode.Open, FileAccess.Write, FileShare.None))
            {
                try { await store.Save(empty, book); throw new Exception("active lease bypassed"); }
                catch (IOException) { }
                Check(File.Exists(file + ".lock") && !File.Exists(file), "other writer untouched");
            }
            await store.Save(empty, book);
            Check(!File.Exists(file + ".lock"), "lease cleanup on successful save");
            await DevicePlaylistStore.Export(backup, book);
            var result = await DevicePlaylistStore.Preview(backup, [], 0);
            Check(result.Book.Lists.Single().Songs.Single().CoverUrl == cover, "QQ artwork");
            result.Book.Lists.Single().Songs.Single().Artists = new string('a', 5000);
            try { await store.Save(book, result.Book); throw new Exception("oversized metadata accepted"); }
            catch (InvalidDataException) { }
        }
        finally { Directory.Delete(dir, true); }
        Console.WriteLine("PASS storage audit: signatures, LRC, native messages, cache snapshots, playlist lease/cover/bounds");
    }
}
