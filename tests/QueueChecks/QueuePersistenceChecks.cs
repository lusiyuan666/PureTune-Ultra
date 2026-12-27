using System.IO;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class QueuePersistenceChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static AppSettings Reload(AppSettings settings) =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;

    internal static void Run()
    {
        using var player = new AudioPlayerService();
        using var owner = new CancellationTokenSource();
        var first = new TrackItem { Id = 7, Name = "First" };
        var middle = new TrackItem { Id = 8, Name = "Middle" };
        var second = new TrackItem { Id = 7, Name = "Second" };
        var last = new TrackItem { Id = 9, Name = "Last" };
        player.SetQueueAndSelect([first, middle, second, last], second);
        Require(player.CurrentQueueIndex == 2 && player.CurrentTrack == second && player.PeekNextTrack() == last,
            "Selected duplicate must keep its own neighbours");
        player.PreparePlayback(first, owner.Token);
        Require(player.CurrentTrack == first && player.PlayWhenReady && !player.IsPlaying, "Preparing another occurrence");
        player.TogglePreparingPlayback(owner.Token);
        Require(!player.PlayWhenReady, "Pause intent while preparing");
        player.PreparePlayback(second, owner.Token);
        Require(player.CurrentTrack == second && player.GetNextTrack() == last, "Do not loop back to the first occurrence");
        player.SetQueueAndSelect([first, second, last], first);
        Require(player.AutomaticCandidates()[0] == second, "Sequential advance must keep adjacent duplicates");
        player.SetQueueAndSelect([first, second], first);
        player.Mode = PlayMode.Shuffle;
        Require(player.AutomaticCandidates().Single() == second && player.GetNextTrack() == second &&
            player.GetPreviousTrack() == first && player.GetNextTrack(manual: true) == second,
            "Shuffle must advance and return to the right row even when every song is the same");
        player.Mode = PlayMode.Sequential;
        first.IsBatchChecked = true;
        int notifications = 0;
        first.PropertyChanged += (_, _) => notifications++;
        player.SetQueueAndSelect([first, middle, first, last], middle);
        var repeated = player.GetNextTrack();
        Require(repeated != null && repeated != first && repeated.Id == first.Id &&
            !repeated.IsBatchChecked && player.CurrentQueueIndex == 2 && player.PeekNextTrack() == last,
            "Repeated references must advance in queue order");
        repeated!.IsBatchChecked = true;
        Require(notifications == 0, "A copied queue row must not publish through the original row");

        var rows = Enumerable.Range(1, 720).Select(i => new TrackItem { Id = i, Name = $"T{i}" }).ToList();
        rows[610] = second;
        rows[609] = new TrackItem { Id = 7, Source = MusicSource.QQ, Name = "QQ" };
        rows[608] = new TrackItem { Id = 7, CloudSongId = 5, CloudOwnerId = 8, Name = "Cloud" };
        var settings = new AppSettings();
        settings.RememberTrack(second, 68.5, false, true, 610);
        settings = Reload(settings);
        var folder = Directory.CreateTempSubdirectory("PureTuneQueue-");
        string path = Path.Combine(folder.FullName, "queue.json");
        try
        {
            AppSettingsService.SaveLastQueue("Test", rows, path);
            var (source, loaded) = AppSettingsService.LoadLastQueue(path);
            Require(source == "Test" && loaded.Count == rows.Count, "Full queue round trip");
            var chosen = settings.RestoreQueueRow(loaded, settings.LastTrack!.ToPlaybackTrack());
            player.SetQueueAndSelect(loaded, chosen);
            Require(player.CurrentQueueIndex == 610 && settings.LastPositionSeconds == 68.5 &&
                player.PeekNextTrack() == loaded[611], "Resume the correct occurrence past row 500");

            foreach (int stale in new[] { 608, 609, 830 })
            {
                settings.LastQueueIndex = stale;
                Require(settings.RestoreQueueRow(loaded, settings.LastTrack.ToPlaybackTrack()) == loaded[6],
                    "Stale row must not select a different platform or cloud copy");
            }
            settings.LastQueueIndex = null;
            Require(settings.RestoreQueueRow(loaded, rows[609]) == loaded[609], "Legacy same-ID cross-source restore");
            settings.ClearLastPlayback();
            settings = Reload(settings);
            Require(settings.QueueWasCleared && settings.LastTrack == null && settings.LastPositionSeconds == 0,
                "An explicit clear must suppress stale startup cache recovery");
            AppSettingsService.SaveLastQueue("", [], path);
            Require(!File.Exists(path) && AppSettingsService.LoadLastQueue(path).Tracks.Count == 0, "Clear disk queue");
            settings.RememberTrack(first, 0, false, false, 0);
            Require(!Reload(settings).QueueWasCleared && settings.LastQueueIndex == 0, "New selection after clearing");
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".tmp");
            folder.Delete();
        }
        Console.WriteLine("PASS duplicate queue selection, full resume, stale index and explicit clear");
    }
}
