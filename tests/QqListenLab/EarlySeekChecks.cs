using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Reflection;
using System.Text;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

// WPF playback integration. Use the same handlers as the main and lyrics progress
// bars and read the decoder's real position, not just the projected UI position.
public partial class MainWindow
{
    internal async Task VerifyEarlySeeksAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = deadline.Token;
        var engine = (BassGaplessEngine)typeof(AudioPlayerService)
            .GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_player)!;
        _player.Volume = 0;
        _player.IsMuted = true;
        _player.PauseFadeMs = 0;
        _player.RestoreOutputPreference(false, null);
        byte[] audio = new byte[4600 * 417];
        for (int i = 0; i < audio.Length; i += 417)
        {
            audio[i] = 0xff;
            audio[i + 1] = 0xfb;
            audio[i + 2] = 0x90;
        }
        static void Require(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException("Early seek: " + message);
        }

        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        string url = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/test.mp3";
        var old = new TrackItem { Source = MusicSource.Netease, Id = 3, Name = "Old", DurationMs = 21500 };
        var song = new TrackItem { Source = MusicSource.Netease, Id = 4, Name = "Next", DurationMs = 119890 };
        var later = new TrackItem { Source = MusicSource.Netease, Id = 5, Name = "Later", DurationMs = 119890 };
        async Task Serve(Task allowHeader, Task allowTail)
        {
            using var client = await server.AcceptTcpClientAsync(ct);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
            while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
            await allowHeader.WaitAsync(ct);
            string headers = $"HTTP/1.1 200 OK\r\nContent-Type: audio/mpeg\r\nContent-Length: {audio.Length}\r\n" +
                "Accept-Ranges: none\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), ct);
            await stream.WriteAsync(audio.AsMemory(0, 196608), ct);
            await allowTail.WaitAsync(ct);
            await stream.WriteAsync(audio.AsMemory(196608), ct);
        }

        foreach (string scenario in new[] { "resolving", "opening", "playing", "retarget", "pause", "switch" })
        {
            _player.StopImmediatelyForSwitch();
            _player.SetQueueAndSelect([old, song, later], old);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _playTrackCts = _startingTrackCts = request;
            _pendingResumeTrack = null;
            _player.PreparePlayback(song, request.Token);
            Require(_player.CurrentTrack == song && _player.Duration.TotalSeconds > 118, "selection during resolution");
            var header = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var producer = Serve(header.Task, tail.Task);
            if (scenario == "resolving") ApplyProgressRatio(0.74, true);
            var opening = _player.PlayUrlAsync(song, url, cancellationToken: request.Token);
            if (scenario is "playing" or "pause" or "switch")
            {
                header.SetResult();
                Require(await opening.WaitAsync(ct), "first frames");
                FinishTrackStart(request);
            }
            if (scenario != "resolving") ApplyProgressRatio(0.74, true);
            header.TrySetResult();
            double before = engine.Position.TotalSeconds;
            if (scenario == "pause") _player.TogglePlayPause();
            for (int i = 0; i < 12; i++)
            {
                await Task.Delay(30, ct);
                Require(engine.Position.TotalSeconds <= before + 0.05, "decoder advanced during " + scenario);
                Require(Math.Abs(_player.ReadProgressPosition().TotalSeconds - 88.72) < 0.3, "UI lost requested time");
            }
            if (scenario == "retarget")
            {
                ApplyProgressRatio(0.053, true);
                // The 6 s point is already buffered. Do not wait for the abandoned 89 s target.
                Require(await opening.WaitAsync(TimeSpan.FromSeconds(3), ct), "retarget before tail");
                Require(Math.Abs(engine.Position.TotalSeconds - 6.35) < 0.6, "most recent request wins");
            }
            if (scenario == "switch")
            {
                _player.StopImmediatelyForSwitch();
                _player.SetQueueAndSelect([song, later], later);
                _player.PreparePlayback(later, request.Token);
            }
            tail.SetResult();
            try { await producer.WaitAsync(ct); }
            catch (IOException) when (scenario == "switch") { }
            Require(await opening.WaitAsync(ct), "open after tail");
            if (scenario == "switch")
            {
                await Task.Delay(210, ct);
                Require(_player.CurrentTrack == later && _player.Position == TimeSpan.Zero && !engine.IsPlaying,
                    "superseded seek never starts the next song");
            }
            else
            {
                for (int i = 0; i < 120 && _player.IsWaitingForSeek; i++) await Task.Delay(25, ct);
                double expected = scenario == "retarget" ? 6.35 : 88.72;
                Require(Math.Abs(engine.Position.TotalSeconds - expected) < 0.9, "decoded target " + scenario);
                if (scenario == "pause")
                {
                    Require(!engine.IsPlaying && !_player.PlayWhenReady, "paused during network wait");
                    _player.TogglePlayPause();
                }
                await Task.Delay(370, ct);
                Require(engine.IsPlaying && engine.Position.TotalSeconds > expected + 0.1,
                    "decoder advances from requested position " + scenario);
            }
            FinishTrackStart(request);
            _playTrackCts = null;
        }
        _player.StopImmediatelyForSwitch();
        Console.WriteLine("PASS muted loopback audio: resolving, opening, playing, retarget, pause/resume, switch");

        // Exercise an actual local decoder and the serialized queue, not just the catalogue.
        song.Fee = 0;
        var asset = new PublicSongFile(new Uri("https://example.invalid/silence.mp3"), ".mp3",
            audio.Length, song.DurationMs);
        var owners = SongOwners();
        _settings.SongCacheLimitMb = 256;
        await _songFiles.SaveAsync(song, asset, true, null, 256, (_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(audio) }),
            () => true, null, ct, owners.Netease);
        var listing = _songFiles.ListOffline(owners);
        Require(listing.Count == 1, "cache listing");
        AppSettingsService.SaveLastQueue("离线缓存", listing);
        var restored = AppSettingsService.LoadLastQueue();
        Require(restored.Tracks is [{ OfflineOnly: true }], "queue lost offline selection");
        var offline = restored.Tracks[0];
        _player.SetQueueAndSelect(restored.Tracks, offline);
        _settings.Quality = AudioQuality.Master;
        _hasSongCache = false; // Startup scan has not returned yet.
        await PlayTrackAsync(offline, 12).WaitAsync(ct);
        await Task.Delay(250, ct);
        Require(_player.IsPlaying && engine.CurrentIsLocalFile && _player.IsMuted &&
            engine.Position.TotalSeconds is > 11.8 and < 15 && Equals(MiniQualityMark.Content, "标准") &&
            !CanOfferFreeListen(offline), "offline resume");
        MiniQualityBadge.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, MiniQualityBadge));
        Require(_qualityAnchor == null, "offered an online stream on the offline list");
        _qualityPopupSource = MusicSource.Netease;
        QualOptLossless.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, QualOptLossless));
        Require(_settings.Quality == AudioQuality.Lossless && _qualityChangeCts == null && engine.CurrentIsLocalFile &&
            _player.IsPlaying && CurrentPlaybackQuality(offline) == AudioQuality.Standard,
            "changing the future online preference restarted offline playback");
        _player.StopImmediatelyForSwitch();
        var key = CapturePlaybackKey(offline);
        await UpdateSongCacheAsync(clear: true);
        Require((await ResolveWithOfflineAsync(offline, key, ct)).Url == null &&
            (await ResolvePlayUrlAsync(offline, key, ct, forceRefresh: true)).Url == null,
            "cleared offline entry obtained a stream");
        Console.WriteLine("PASS offline queue restore, local seek, quality changes and cache removal");
    }
}
