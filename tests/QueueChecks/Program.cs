using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

// Offline regression checks. No login, files in the installed player, or playback needed.
internal static class QueueChecks
{
    private static void Require(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }

    private static async Task CheckCollectAsync(MusicSource source)
    {
        bool qq = source == MusicSource.QQ;
        var liked = new PlaylistItem { Id = 1, Name = "Liked", IsMine = true, Source = source,
            ExternalKind = qq ? 201 : 5, ExternalId = "11" };
        var target = new PlaylistItem { Id = 2, Name = "Mine", IsMine = true, Source = source,
            ExternalKind = qq ? 2 : 0, ExternalId = "22" };
        var other = new PlaylistItem { Id = 3, IsMine = true, Source = qq ? MusicSource.Netease : MusicSource.QQ,
            ExternalKind = qq ? 0 : 2, ExternalId = "33" };
        var followed = new PlaylistItem { Id = 4, Source = source, ExternalKind = target.ExternalKind, ExternalId = "44" };
        var song = new TrackItem { Id = 42, Name = "Collect", Source = source, ExternalId = "track42", IsLiked = true };
        PlaylistItem[] lists = [liked, target, other, followed];
        Require(PlaylistSongEditor.Destinations(lists, song, null).SequenceEqual([target]), "Only own editable playlists");
        Require(PlaylistSongEditor.Destinations(lists, song, target).Count == 0, "No move to same list");

        var contents = new List<TrackItem>();
        int writes = 0, refreshes = 0;
        var editor = new PlaylistSongEditor(
            p => Task.FromResult(contents.ToList()),
            (p, t, add) =>
            {
                writes++;
                Require(p == target && t == song && add, "Only add the selected track");
                contents.Add(t);
                return Task.FromResult(true);
            },
            (p, tracks) => { if (p == target && tracks.SequenceEqual([song])) refreshes++; });
        await editor.EditAsync(song, null, target);
        Require(editor.Confirmed && !editor.Skipped, "Read-back confirmed");
        await editor.EditAsync(song, null, target);
        Require(editor.Skipped && !editor.Confirmed, "Duplicate is skipped");
        await editor.EditAsync(song, null, other);
        await editor.EditAsync(song, null, liked);
        Require(writes == 1 && refreshes == 2 && song.IsLiked && contents.SequenceEqual([song]),
            "No duplicate write, unlike or cross-source edit");
    }

    [STAThread]
    private static void CheckLyricTiming()
    {
        var qq = LrcParser.Parse("<QrcInfos><Lyric_1 LyricContent=\"[100,600]你(100,200) 好(300,400)\"/></QrcInfos>");
        Require(qq.Count == 1 && qq[0].Text == "你 好" && qq[0].Words[1] == new LyricWord(2, 1, 300, 400), "QRC timestamps");
        var ne = LrcParser.Parse("[2000,1300](2000,400,0)夜 (2400,900,0)空\n[3300,800](3300,800,0)🌙",
            "[00:02.00]night", "[00:02.00]ye kong");
        Require(ne.Count == 2 && ne[0].Text == "夜 空" && ne[0].Translation == "night" &&
            ne[0].Romanization == "ye kong" && ne[1].Words.Single().Length == 2, "YRC, translation and UTF16");
        Require(ReferenceEquals(LyricSweep.Create(ne, 5000, true), ne), "never replace native timing");
        var lrc = LrcParser.Parse("[00:01.00]日 🌅 cafe\u0301\n[00:03.00]文字");
        Require(ReferenceEquals(LyricSweep.Create(lrc, 4000, false), lrc), "line fallback disabled");
        var timed = LyricSweep.Create(lrc, 4000, true);
        Require(lrc[0].Words.Count == 0 && timed.Count == 2 && timed[0].Words.Count == 3 &&
            timed[0].Words[1].Length == 2 && timed[0].Words[2].Length == 5 &&
            timed[0].Words.All(w => w.StartMs + w.DurationMs <= 3000), "estimated timing, no cache pollution");
        Console.WriteLine("PASS QQ QRC, NetEase YRC and optional line sweep");
    }

    private static void CheckWheelMotion()
    {
        foreach (double dpi in new[] { 1d, 1.25, 1.5, 2 })
        {
            var motion = new WheelScrollMotion(false, 0, null, new WheelInputCadence(), dpi);
            double step = WheelScrollMotion.DistancePerDetent;
            double expected = Math.Round(step * dpi) / dpi;
            motion.Add(step, 0, 800, 0);
            double previous = 0;
            for (int frame = 1; frame <= 50; frame++)
            {
                double offset = motion.OffsetAt(frame / 160d);
                Require(offset >= previous - 1e-7 && offset <= expected + 1e-7, "wheel moved backwards or overshot");
                previous = offset;
            }
            Require(motion.Finished && Math.Abs(previous - expected) < 1e-7, "wheel did not stop on a physical pixel");
            for (int i = 1; i <= 20; i++)
            {
                motion.Add(step / 20, previous, 800, i);
                previous = motion.OffsetAt(i + 0.4);
            }
            Require(Math.Abs(previous - Math.Round(2 * step * dpi) / dpi) < 1e-7, "lost fractional wheel steps");
            motion.Add(900, previous, 799.8, 22);
            double atTurn = motion.OffsetAt(22.05);
            motion.Add(-900, atTurn, 799.8, 22.05);
            Require(Math.Abs(motion.OffsetAt(22.05) - atTurn) < 1e-7, "jump on wheel reversal");
            Require(motion.OffsetAt(23) == 0 && motion.Finished, "wheel overshot beginning");
            motion.Add(900, 0, 799.8, 24);
            Require(motion.OffsetAt(25) == 799.8 && motion.Finished, "fractional bottom unreachable");

            // A steady wheel should not alternate fast and slow pulses at the same frame rate.
            var preferences = new WheelScrollMotion(false, 0, null, new WheelInputCadence(), dpi, preferencePanel:true);
            double displayed = 0;
            var speeds = new List<double>();
            for (int frame=0; frame<200; frame++)
            {
                double t = frame / 160d;
                if (frame % 15 == 0) preferences.Add(step, displayed, 2500, t);
                double position = preferences.OffsetAtFrame(TimeSpan.FromSeconds(t), t, 160);
                if (frame >= 40) speeds.Add(position-displayed);
                displayed = position;
            }
            Require(speeds.Min() > 0 && speeds.Max() / speeds.Min() < 1.2, "uneven continuous panel wheel");
            preferences.Add(-step, displayed, 2500, 1.25);
            Require(Math.Abs(preferences.OffsetAt(1.25) - displayed) < 1e-7, "panel jumps on reversal");
            Require(Math.Abs(preferences.OffsetAt(1.5) - Math.Round((displayed-step)*dpi)/dpi) < 1e-7 &&
                    preferences.Finished, "reversed panel scroll did not settle");
            foreach (int hz in new[] { 90, 120, 144, 160, 165, 240 })
            {
                // Drop one refresh at peak velocity. No frame should pay for two.
                var scroll = new WheelScrollMotion(false, 0, null, null, dpi, preferencePanel: true);
                scroll.Add(6 * step, 0, 2500, 0);
                double end = Math.Round(6 * step * dpi) / dpi;
                int missed = (int)Math.Round(.11 * hz);
                double last = 0;
                for (int i = 0; i <= .26 * hz; i++)
                {
                    if (i == missed) continue;
                    double t = (double)i / hz;
                    double position = scroll.OffsetAtFrame(TimeSpan.FromSeconds(t), t, hz);
                    double maxStep = end * 1.5 / (.220 * hz);
                    Require(position >= last && position - last <= maxStep * 1.251, $"panel jump at {hz} Hz");
                    if (i == missed + 4)
                        Require(Math.Abs(position - scroll.OffsetAt(t)) < .002, "late panel did not catch up");
                    last = position;
                }
                Require(scroll.Finished && Math.Abs(last - end) < 1e-6, "delayed scroll missed its endpoint");
            }

            var turn = new WheelScrollMotion(false, 0, null, null, dpi, preferencePanel: true);
            turn.Add(step, 0, 800, 0);
            for (int i = 0; i < 16; i++)
                turn.OffsetAtFrame(TimeSpan.FromSeconds(i / 160d), i / 160d, 160);
            double shown = turn.OffsetAtFrame(TimeSpan.FromSeconds(.1125), .1125, 160);
            turn.Add(-step, shown, 800, .1125);
            Require(turn.OffsetAtFrame(TimeSpan.FromSeconds(.11875), .11875, 160) < shown, "panel reversal after hitch");
            Require(turn.OffsetAtFrame(TimeSpan.FromSeconds(2), 2, 160) == 0 && turn.Finished, "suspended panel tail");

            var timed = new WheelScrollMotion(false, 0, null, new WheelInputCadence(), dpi);
            var reference = new WheelScrollMotion(false, 0, null, new WheelInputCadence(), dpi);
            timed.Add(step, 0, 800, 0);
            reference.Add(step, 0, 800, 0);
            for (int i = 0; i < 50; ++i)
            {
                double t = i / 160d;
                // An early and a late callback can arrive in the same UI tick.
                double actual = timed.OffsetAtFrame(TimeSpan.FromSeconds(t), t + (i % 2) / 160d, 160);
                Require(Math.Abs(actual - reference.OffsetAt(t)) < 0.001, "presentation clock drift");
            }
            timed.Add(step, expected, 800, 0.34);
            Require(timed.OffsetAtFrame(TimeSpan.FromSeconds(.32), .34, 160) >= expected, "new step before its start");
            timed.OffsetAtFrame(TimeSpan.FromSeconds(2), 2, 160);
            Require(timed.Finished, "suspended panel has pending scroll");
            timed.Add(-step, timed.OffsetAt(2), 800, 2);
            timed.OffsetAtFrame(TimeSpan.FromSeconds(2), 2, 160);
            double afterHitch = timed.OffsetAtFrame(TimeSpan.FromSeconds(2.025), 2.025, 160);
            Require(Math.Abs(afterHitch - timed.OffsetAt(2.0125)) < 0.001, "skipped panel frames caused jump");
            timed.Add(step, afterHitch, 800, 2.025);
            Require(timed.OffsetAtFrame(TimeSpan.FromSeconds(2.03125), 2.03125, 160) > afterHitch,
                "wheel reversal stalled after a missed frame");
        }
    }

    private static async Task CheckAdvance()
    {
        var tracks = Enumerable.Range(1, 5).Select(i => new TrackItem { Id = i, Source = MusicSource.Netease }).ToList();
        using var player = new AudioPlayerService { Mode = PlayMode.Heartbeat };
        player.SetQueueAndSelect(tracks, tracks[0]);
        var candidates = player.AutomaticCandidates();
        Require(candidates.SequenceEqual(tracks.Skip(1).Take(3)) && player.CurrentTrack == tracks[0], "Probing changed selection");
        int calls = 0;
        Task<PlaybackResolution> Resolve(TrackItem song, CancellationToken token)
        {
            calls++;
            return Task.FromResult(new PlaybackResolution(new(song.Source, song.Id, AudioQuality.Standard, 0),
                song.Id == 3 ? "test" : null));
        }
        var pick = await CloudLitePlayer.MainWindow.FindPlayableAsync(candidates, Resolve, () => true, default);
        Require(pick.Index == 1 && calls == 2, "Unavailable song didn't advance");
        calls = 0;
        var none = await CloudLitePlayer.MainWindow.FindPlayableAsync(tracks,
            async (song, ct) => (await Resolve(song, ct)) with { Url = null }, () => true, default);
        Require(none.Index == -1 && calls == 3, "Retry bound");
        calls = 0;
        var obsolete = await CloudLitePlayer.MainWindow.FindPlayableAsync(candidates, Resolve, () => calls == 0, default);
        Require(obsolete.Index == -1 && calls == 1, "Old queue/session continued");
        using var cancel = new CancellationTokenSource();
        try
        {
            await CloudLitePlayer.MainWindow.FindPlayableAsync([tracks[2]], (song,ct) =>
                { cancel.Cancel(); return Resolve(song,ct); }, () => true, cancel.Token);
            throw new InvalidOperationException("Transport cancellation ignored");
        }
        catch (OperationCanceledException) { }
        player.Mode = PlayMode.SingleLoop;
        Require(player.AutomaticCandidates().SequenceEqual([tracks[0]]), "Do not skip a single loop");
        player.Mode = PlayMode.Shuffle;
        Require(player.AutomaticCandidates().Distinct().Count() == 3 && player.CurrentTrack == tracks[0], "Shuffle probes");
        player.SetQueueAndSelect(tracks.Take(2),tracks[0]);
        Require(player.AutomaticCandidates().SequenceEqual([tracks[1]]), "Looped back to finished song");
        Console.WriteLine("PASS bounded advance, shuffle, single loop, stale queue, cancellation and no duplicates");
    }

    private static void CheckPresentation()
    {
        static bool UsesLayered(string preference, double scale = 1, int hz = 160, int tier = 2,
            bool remote = false, bool software = false, bool forcedStandard = false, bool saver = false, bool forcedDisplay = false) =>
            CloudLitePlayer.MainWindow.ResolvePresentation(preference, hz, tier, remote, software, forcedStandard, saver, scale, forcedDisplay).Layered;

        foreach (var preference in new[] { "Auto", "Layered" })
        {
            Require(UsesLayered(preference) && UsesLayered(preference, 1.25), $"Eligible {preference} window");
            Require(!UsesLayered(preference, 1.5) && !UsesLayered(preference, 2), $"High DPI {preference}");
            Require(!UsesLayered(preference, remote: true) && !UsesLayered(preference, software: true) &&
                !UsesLayered(preference, tier: 1), $"Limited rendering {preference}");
            Require(!UsesLayered(preference, forcedStandard: true), $"Command line override {preference}");
        }
        Require(!UsesLayered("Standard") && !UsesLayered("Auto", hz: 60) && !UsesLayered("Auto", saver: true) &&
            UsesLayered("Layered", saver: true) && UsesLayered("Layered", hz: 60), "Preference vs auto routing");
        Require(UsesLayered("Auto", 1.25, forcedDisplay: true) && UsesLayered("Layered", 1, forcedDisplay: true) &&
            !UsesLayered("Standard", forcedDisplay: true) && !UsesLayered("Auto", forcedStandard: true, forcedDisplay: true) &&
            !UsesLayered("Auto", software: true, forcedDisplay: true) && !UsesLayered("Auto", remote: true, forcedDisplay: true),
            "Forced display should not supersede renderer overrides");
        foreach (var choice in new[] { "Auto", "Layered" })
        {
            foreach (bool forced in new[] { true, false })
            {
                foreach (double scale in new[] { 1d, 1.25, 1.5, 2 })
                {
                    var uhd = CloudLitePlayer.MainWindow.ResolvePresentation(choice, 160, 2, false, false, false,
                        dpiScale: scale, forcedDisplay: forced, screenPixels: 3840L * 2160);
                    Require(!uhd.Layered && uhd.Reason != null, $"4K {choice} at {scale} forced={forced}");
                }
                Require(!UsesLayered(choice, 1.5, forcedDisplay: forced) && !UsesLayered(choice, 2, forcedDisplay: forced),
                    "High DPI must survive an output being forced at launch");
                Require(CloudLitePlayer.MainWindow.ResolvePresentation(choice, 160, 2, false, false, false,
                    dpiScale: 1.25, forcedDisplay: forced, screenPixels: 2560L * 1440).Layered, "Preserve smaller displays");
            }
        }
        var saved = CloudLitePlayer.MainWindow.ResolvePresentation("Layered", 160, 2, false, false, false, dpiScale: 1.5);
        Require(!saved.Layered && saved.Reason?.Contains("150%") == true, "Explain high-DPI fallback");
        Console.WriteLine("PASS presentation selection, saved preferences, high DPI and standard override");
    }

    private static void Main(string[] args)
    {
        if (args.Contains("--u1")) { U1Checks.Run().GetAwaiter().GetResult(); return; }
        if (args.Contains("--playlist-edit-only"))
        {
            PlaylistEditChecks.Run().GetAwaiter().GetResult();
            return;
        }
        if (args.Contains("--session-only"))
        {
            SessionChecks.Run().GetAwaiter().GetResult();
            return;
        }

        U1Checks.Run().GetAwaiter().GetResult();
        AuditNetworkChecks.Run();
        AuditStorageChecks.Run().GetAwaiter().GetResult();
        QueuePersistenceChecks.Run();
        CheckAdvance().GetAwaiter().GetResult();
        CheckPresentation();
        PlaybackTempFileChecks.Run().GetAwaiter().GetResult();
        SessionChecks.Run().GetAwaiter().GetResult();
QqListenChecks.Run().GetAwaiter().GetResult();
        NeteaseListeningChecks.Run().GetAwaiter().GetResult();
        TransferChecks.Run().GetAwaiter().GetResult();
        SongFileChecks.Run().GetAwaiter().GetResult();
        FreeSnapshotChecks.Run().GetAwaiter().GetResult();
        UltraChecks.Run().GetAwaiter().GetResult();
        CrossChecks.Run().GetAwaiter().GetResult();
        PlaylistEditChecks.Run().GetAwaiter().GetResult();
        ListeningChecks.Run().GetAwaiter().GetResult();
        UpdateChecks.Run().GetAwaiter().GetResult();
        CheckWheelMotion();
        CloudPageChecks.Run();
        LocalMusicChecks.Run().GetAwaiter().GetResult();
        CheckLyricTiming();
        LyricCreditChecks.Run().GetAwaiter().GetResult();
        CheckCollectAsync(MusicSource.QQ).GetAwaiter().GetResult();
        CheckCollectAsync(MusicSource.Netease).GetAwaiter().GetResult();
        Console.WriteLine("PASS offline QQ and Netease add-to-playlist checks");
        using var player = new AudioPlayerService();
        var songs = Enumerable.Range(1, 12).Select(i => new TrackItem
        {
            Id = i, Name = $"Track {i}", Source = MusicSource.Local
        }).ToArray();
        player.Mode = PlayMode.Shuffle;
        Require(player.GetNextTrack() == null && player.PeekNextTrack() == null, "Empty queue");
        player.SetQueueAndSelect(songs.Take(1), songs[0]);
        Require(player.GetNextTrack() == songs[0], "One song");

        for (int round = 0; round < 100; round++)
        {
            var initial = songs[round % songs.Length];
            player.SetQueueAndSelect(songs, initial);
            var visited = new HashSet<TrackItem> { initial };
            for (int i = 1; i < songs.Length; i++)
            {
                var expected = player.PeekNextTrack();
                Require(expected != null && expected == player.PeekNextTrack(), "Prefetch changed the next song");
                Require(player.GetNextTrack(manual: i % 2 == 0) == expected, "Manual and automatic picks diverged");
                Require(visited.Add(expected!), "Repeated song before the end of the shuffle cycle");
            }
            Require(player.PeekNextTrack() != player.CurrentTrack, "Repeated song at cycle boundary");
        }

        player.SetQueueAndSelect(songs, songs[5]);
        _ = player.PeekNextTrack();
        Require(player.InsertNext(songs[1]) && player.CurrentTrack == songs[5], "Moving an older song interrupted playback");
        Require(player.Queue.Count == songs.Length && player.PeekNextTrack() == songs[1], "Play next was ignored or duplicated");
        Require(player.GetNextTrack() == songs[1] && player.GetPreviousTrack() == songs[5], "Lost shuffle history");
        Require(player.GetNextTrack() == songs[1], "Cannot return to the last song");

        player.Mode = PlayMode.Sequential;
        player.SetQueueAndSelect(songs, songs[^1]);
        var other = new TrackItem { Id = songs[0].Id, Source = MusicSource.QQ, Name = "Other source" };
        player.AppendToQueue([songs[0], other, other]);
        Require(player.Queue.Count == songs.Length + 1 && player.GetNextTrack() == other, "Cross-source identity");
        Require(player.GetNextTrack() == songs[0], "Sequential wrap");
        player.Mode = PlayMode.SingleLoop;
        Require(player.GetNextTrack() == songs[0] && player.GetNextTrack(manual: true) == songs[1], "Single loop manual skip");
        player.ClearQueue();
        player.ClearQueue();
        Require(player.Queue.Count == 0 && player.CurrentTrack == null && !player.IsPlaying &&
            player.PeekNextTrack() == null && player.GetNextTrack() == null, "Clear including repeat and preload");
        player.Mode = PlayMode.Sequential;
        int changes = 0;
        player.QueueChanged += () => changes++;
        Require(player.InsertMany([songs[0], songs[3], songs[0], other]) == 3 && player.CurrentTrack == songs[0],
            "Bulk deduplication and first selection");
        Require(player.InsertMany([songs[1], songs[2]], songs[0]) == 2 && player.Queue.SequenceEqual([..songs.Take(4), other]),
            "Insert in source order");
        Require(player.InsertMany([songs[4]], songs[6]) == 0 && changes == 2, "Reject stale anchor, one event per edit");
        Require(player.RemoveQueuedTracks([songs[0], songs[1], other]) && player.CurrentTrack == songs[2]
            && player.Queue.SequenceEqual([songs[2], songs[3]]) && changes == 3, "Advance past selected tracks once");
        Require(player.RemoveQueuedTracks(player.Queue) && player.CurrentTrack == null && changes == 4, "Remove everything");
        player.SetQueueAndSelect(songs, songs[4]);
        player.RemoveQueuedTracks([songs[1], songs[2], songs[7]]);
        Require(player.CurrentTrack == songs[4] && player.PeekNextTrack() == songs[5], "Keep playing across a batch edit");
        Console.WriteLine("PASS bulk queue insertion, deduplication, stale anchor, removal, single notification");
        Console.WriteLine("PASS 100 shuffle cycles, prefetch, play next, history, source identity, sequential and single loop");
    }
}
