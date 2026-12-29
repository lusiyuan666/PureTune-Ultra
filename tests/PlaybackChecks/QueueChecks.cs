using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class QueueChecks
{
    public static void Run(Action<bool, string> check)
    {
        using var player = new AudioPlayerService();
        var a = new TrackItem { Id = 1, Source = MusicSource.QQ };
        var b = new TrackItem { Id = 1, Source = MusicSource.Netease };
        var c = new TrackItem { Id = 3 };
        var d = new TrackItem { Id = 4 };
        player.SetQueueAndSelect([a, b, c, d], b, 42);
        int changes = 0;
        player.PlaybackOrderChanged += () => changes++;
        check(!player.MoveQueuedTrack(-1, 1) && !player.MoveQueuedTrack(1, 4) &&
              !player.MoveQueuedTrack(2, 2) && changes == 0, "invalid moves are no-ops");
        check(player.MoveQueuedTrack(0, 3) && player.Queue.SequenceEqual([b, c, d, a]) &&
              player.CurrentTrack == b && player.PeekNextTrack(1) == c, "move forward across current track");
        check(player.MoveQueuedTrack(2, 0) && player.Queue.SequenceEqual([d, b, c, a]) &&
              player.CurrentTrack == b && player.PeekNextTrack(1) == c, "move back across current track");
        check(player.MoveQueuedTrack(1, 2) && player.CurrentTrack == b && player.PeekNextTrack(1) == a &&
              player.LikedPlaylistId == 42 && changes == 3, "move currently playing track without changing origin");

        player.Mode = PlayMode.Shuffle;
        check(player.MoveQueuedTrack(0, 3) && player.CurrentTrack == b, "reorder only this shuffle round");
        player.Mode = PlayMode.Sequential;
        check(player.Queue.SequenceEqual([d, c, b, a]) && player.CurrentTrack == b, "restore edited sequential order");
        player.Mode = PlayMode.Shuffle;
        player.SetQueueAndSelect([c, a, b, d], b, 42, preserveOrder: true);
        check(player.Queue.SequenceEqual([c, a, b, d]) && player.PeekNextTrack(1) == d,
            "restore snapshot without re-shuffling");
        var previous = player.Queue;
        b.IsPlaying = true;
        player.ClearQueue();
        check(player.Queue.Count == 0 && player.CurrentTrack == null && !player.IsPlaying &&
              player.LikedPlaylistId == 0 && !b.IsPlaying && !ReferenceEquals(previous, player.Queue),
              "clear queue resets playback, identity and flags");
        player.Mode = PlayMode.Sequential;
        check(player.Queue.Count == 0 && player.PeekNextTrack(1) == null, "cleared tracks do not return after mode change");
    }
}
