using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class NeteaseListeningChecks
{
    // Synthetic fixtures, no live accounts, media URLs, or network traffic.
    private const string Address = "https://m7.music.126.net/sample.mp3";
    private const long TrackId = 71;

    internal sealed class Reply : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public object Item { get; set; } = Audio(128000);
        public object? Detail { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Detail != null && request.RequestUri?.AbsolutePath.EndsWith("/v3/song/detail", StringComparison.Ordinal) == true)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(Detail), Encoding.UTF8, "application/json")
                });
            if (request.RequestUri?.AbsolutePath.Contains("/song/enhance/player/url", StringComparison.Ordinal) != true)
                throw new InvalidOperationException("Unexpected request during NetEase playback test");
            Calls++;
            var response = JsonSerializer.Serialize(new { code = 200, data = new[] { Item } });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            });
        }
    }

    internal static object Audio(int br, string? level = "standard", string? type = "mp3", object? trial = null,
        long id = TrackId, string? url = Address, int code = 200) => new
        {
            id, url, code, level, br, type, freeTrialInfo = trial,
            freeTimeTrialPrivilege = new { remainTime = 0, userConsumable = false },
            size = 3200411, time = 200000
        };

    internal static async Task Run()
    {
        var reply = new Reply();
        var policy = new NeteaseAudioUrlPolicy(
            (_, _) => ValueTask.FromResult<IPAddress[]>([IPAddress.Parse("8.8.8.8")]),
            (_, _, _) => throw new InvalidOperationException("Offline test must not open a socket"));
        using var api = new NeteaseApiClient(reply, audioPolicy: policy);
        int assertions = 0;
        void Require(bool value, string reason)
        {
            if (!value) throw new InvalidOperationException("NetEase listening: " + reason);
            assertions++;
        }

        async Task<bool> Allowed(object item, AudioQuality quality = AudioQuality.Standard)
        {
            reply.Item = item;
            var result = await api.RefreshSongUrlAsync(TrackId, quality);
            return result.Url == Address && result.Size == 3200411;
        }

        var preview = new { start = 0, end = 30 };
        Require(!await Allowed(Audio(128001, trial: preview)) && reply.Calls == 1, "do not retry a preview");
        Require(await Allowed(Audio(128001)), "same track can become playable after entitlement change");
        Require(await Allowed(Audio(128002)), "slightly above nominal standard MP3");
        Require(await Allowed(Audio(128000)), "exact 128 kbps");
        Require(await Allowed(Audio(127999)), "below cap");
        Require(await Allowed(Audio(128499)) && !await Allowed(Audio(128500)), "nearest kbps boundary");
        foreach (int br in new[] { 129000, 192000, 320000, int.MaxValue })
            Require(!await Allowed(Audio(br)), "reject higher rate " + br);
        foreach (var tier in new string?[] { null, "", "higher", "exhigh", "lossless" })
            Require(!await Allowed(Audio(128001, level: tier)), "never relax a different or unknown quality");
        foreach (var type in new string?[] { null, "flac", "m4a" })
            Require(!await Allowed(Audio(128002, type: type)), "no tolerance for other formats");
        Require(!await Allowed(Audio(128002, id: TrackId + 1)), "mismatched song");
        Require(!await Allowed(Audio(128002, url: "https://example.org/x.mp3")), "untrusted URL");
        Require(!await Allowed(Audio(128002, url: null)), "no URL");
        Require(!await Allowed(Audio(128002, code: 404)), "failed service response");
        Require(!await Allowed(Audio(192001, "higher"), AudioQuality.Higher), "other caps unchanged");
        Require(await Allowed(Audio(128001), AudioQuality.Master), "officially downgraded standard MP3");
        Require(!await Allowed(Audio(128000, trial: preview), AudioQuality.Master), "no previews at higher preference");
        Require(await Allowed(Audio(128002)), "playable before expiry");
        int before = reply.Calls;
        Require(!await Allowed(Audio(128002, trial: preview)) && reply.Calls == before + 1, "expiry invalidates cached URL");
        var stale = await api.GetSongUrlAsync(TrackId, AudioQuality.Standard);
        Require(stale.Url == null && reply.Calls == before + 2, "no stale playback after refresh");

        // The inline check must ask for fresh rights, even while a previous
        // full-length stream remains in the regular player cache.
        var song = new TrackItem { Source = MusicSource.Netease, Id = TrackId, Fee = 1, DurationMs = 200000 };
        api.CurrentUser.UserId = 333;
        api.CurrentUser.MembershipKnown = true;
        int mediaReads = 0;
        bool badAudio = false, truncated = false, partial = false;
        Action? onRead = null;
        async Task<HttpResponseMessage> Read(Uri uri, CancellationToken ct)
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            mediaReads++;
            Require(uri.AbsoluteUri == Address && uri.Scheme == "https", "HTTPS and exact track URI only");
            var bytes = new byte[32768];
            if (!badAudio)
            {
                bytes[0] = bytes[417] = 0xff;
                bytes[1] = bytes[418] = 0xfb;
                bytes[2] = bytes[419] = 0x90;
            }
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentLength = truncated ? 450001 : 3200411;
            onRead?.Invoke();
            return new HttpResponseMessage(partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = content };
        }
        long ticks = 3000;
        var probe = new NeteaseListenProbe(api, song, Read, () => ticks);
        var state = new FreeListenReminder();
        Require(new AppSettings() is { NeteaseFreeListenScope: FreeListenScope.Platform,
            QqFreeListenScope: FreeListenScope.Platform }, "by default only the selected platform can show reminders");
        Require(probe.SongPage == "https://music.163.com/song?id=71" && probe.SignedIn &&
            !probe.Member && FreeListenReminder.Eligible(probe), "eligible account, no personal data in QR");
        Require(await Allowed(Audio(128002)), "populate player cache");
        reply.Item = Audio(128002, trial: preview);
        var locked = await probe.CheckAsync(default);
        Require(locked.Access == QqAccess.Preview && locked.DurationMs == 30000 && mediaReads == 0 &&
            probe.TakePlayback(song) == null, "fresh preview despite old full URL");
        var first = state.Observe(probe, locked, false);
        Require(first.Recheck && first.Text!.Contains("试听"), "notify about preview");
        Require(state.Observe(probe, locked, false).Text == null, "deduplicate");
        foreach (var reason in new[] { QqAccess.Network, QqAccess.Unknown, QqAccess.RightsRestricted,
            QqAccess.Unverified, QqAccess.Expired, QqAccess.Changed, QqAccess.DurationMatches })
            Require(state.Observe(probe, new(reason), false) == default, "no false activation " + reason);
        reply.Item = Audio(128002);
        var full = await probe.CheckAsync(default);
        Require(full.Access == QqAccess.DurationMatches && mediaReads == 1 && probe.HasFreshPlayback,
            "standard audio and valid header after preview");
        var restored = state.Observe(probe, full, false);
        Require(restored.Text!.Contains("网易云免费听已生效") && !restored.Recheck &&
            !restored.Text.Contains("分钟"), "same-song change without guessing time");
        Require(FreeListenReminder.Eligible(probe) &&
            state.Observe(probe, full, false).Text == null, "no repeat on normal playback, retry failures");
        Require(state.Observe(probe, full, true).Text!.Contains("本曲"), "manual check remains available");
        Require(probe.TakePlayback(song)?.AbsoluteUri == Address && probe.TakePlayback(song) == null, "single use");
        reply.Item = Audio(128002, trial: preview);
        Require(state.Observe(probe, await probe.CheckAsync(default), false).Recheck, "re-arm after expiry");
        state.Reset();
        reply.Item = Audio(128002);
        var noBaseline = state.Observe(probe, await probe.CheckAsync(default), false);
        Require(noBaseline.Text!.Contains("本曲") && !noBaseline.Text.Contains("已生效"), "reset discards baseline");
        ticks += 60000;
        Require(!probe.HasFreshPlayback && probe.TakePlayback(song) == null, "stale address");
        badAudio = true;
        Require((await probe.CheckAsync(default)).Access == QqAccess.Unverified && !probe.HasFreshPlayback,
            "invalid audio cannot trigger banner");
        badAudio = false;
        truncated = true;
        Require((await probe.CheckAsync(default)).Access == QqAccess.Unverified, "declared and real size must match");
        truncated = false;
        partial = true;
        Require((await probe.CheckAsync(default)).Access == QqAccess.Unverified, "partial response");
        partial = false;
        int reads = mediaReads;
        foreach (var invalid in new[] { Audio(128002, id: 700), Audio(128002, url: "https://invalid.invalid"),
            Audio(128500), Audio(128002, code: 403) })
        {
            reply.Item = invalid;
            Require((await probe.CheckAsync(default)).Access != QqAccess.DurationMatches &&
                !probe.HasFreshPlayback && mediaReads == reads, "untrusted or unavailable original");
        }
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            try { await probe.CheckAsync(cancelled.Token); Require(false, "cancellation"); }
            catch (OperationCanceledException) { Require(!probe.HasFreshPlayback, "cancelled check"); }
        }
        reply.Item = Audio(128001);
        onRead = () => api.CurrentUser.UserId++;
        Require((await probe.CheckAsync(default)).Access == QqAccess.Changed &&
            !probe.HasFreshPlayback && !FreeListenReminder.Eligible(probe), "account change mid-request");
        api.CurrentUser.VipType = 10;
        Require(!FreeListenReminder.Eligible(new NeteaseListenProbe(api, song, Read)), "existing membership");
        api.CurrentUser.VipType = 0;
        song.Fee = 0;
        Require(!FreeListenReminder.Eligible(new NeteaseListenProbe(api, song, Read)), "free song");
        song.Fee = 1;
        song.CloudSongId = 456;
        Require(!ListenProbe.CanCheck(song), "cloud upload");
        song.CloudSongId = 0;
        api.CurrentUser.UserId = 0;
        Require(!FreeListenReminder.Eligible(new NeteaseListenProbe(api, song, Read)), "guest");
        Console.WriteLine($"PASS {assertions} NetEase standard MP3, preview, refresh and expiry checks");
    }
}
