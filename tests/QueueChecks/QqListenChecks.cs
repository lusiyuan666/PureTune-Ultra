using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class QqListenChecks
{
    private static int _assertions;
    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException("QQ listen test: " + message);
        _assertions++;
    }

    internal static TrackItem Song() => new()
    {
        Id = 321, Source = MusicSource.QQ, ExternalId = "demo1", MediaMid = "media1",
        Name = "测试曲目", Artists = "演示歌手", DurationMs = 200000, Fee = 1
    };

    internal static QQMusicApiClient Client(Api api, bool member = false, bool synced = true)
    {
        var client = new QQMusicApiClient(api);
        Login(client, "123", member, synced);
        return client;
    }

    internal static void Login(QQMusicApiClient client, string id, bool member = false, bool synced = true)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(QQMusicApiClient);
        type.GetMethod("ApplyCookieString", flags)!.Invoke(client, [$"uin={id}; qqmusic_key=fixture"]);
        type.GetField("_isVip", flags)!.SetValue(client, member);
        type.GetField("_profileSyncedThisSession", flags)!.SetValue(client, synced);
        type.GetProperty("HasHomeProfile", flags)!.SetValue(client, synced);
        type.GetProperty("MembershipKnown", flags)!.SetValue(client, synced);
    }

    internal sealed class Api : HttpMessageHandler
    {
        internal int Code = 104003;
        internal bool WrongSong, Expired, NetworkFailure, InvalidEnvelope, MissingResult, DeniedWithLink;
        internal int Requests, Unexpected;
        internal string Media = "media1";
        internal string Url = "http://aqqmusic.tc.qq.com/C400media1.m4a?token=fixture";
        internal Action? BeforeResponse, SwitchDuringProfile;
        internal TaskCompletionSource? Block;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            if (request.Method != HttpMethod.Post || request.RequestUri?.Scheme != "https") Unexpected++;
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var req = doc.RootElement.GetProperty("req_1");
            HttpResponseMessage Reply(object data, int status = 0) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { code = 0, req_1 = new { code = status, data } }))
            };
            switch (req.GetProperty("method").GetString())
            {
                case "GetHomepageHeader" when SwitchDuringProfile != null:
                    SwitchDuringProfile();
                    return Reply(new { Info = new { BaseInfo = new { Name = "previous", Avatar = "https://example.invalid/image" } } });
                case "get_song_detail_yqq":
                    return Reply(new { track_info = new { file = new { media_mid = Media, size_128mp3 = 3200000 } } });
                case "GetLoginUserInfo": return Reply(new { }, Expired ? 1000 : 0);
                case "CgiGetVkey": break;
                default: Unexpected++; return Reply(new { });
            }
            var param = req.GetProperty("param");
            if (param.GetProperty("songmid")[0].GetString() != "demo1" ||
                param.TryGetProperty("filename", out var file) &&
                file[0].GetString() is not ("M500media1.mp3" or "C400media1.m4a")) Unexpected++;
            if (NetworkFailure) throw new HttpRequestException("offline");
            if (Block != null) await Block.Task.WaitAsync(ct);
            BeforeResponse?.Invoke();
            var info = new Dictionary<string, object>
            {
                ["songmid"] = WrongSong ? "other" : "demo1",
                ["purl"] = Code == 0 || DeniedWithLink ? Url : ""
            };
            if (!MissingResult) info["result"] = Code;
            return Reply(new { midurlinfo = new[] { info } }, InvalidEnvelope ? 10 : 0);
        }
    }

    internal sealed class Cdn : HttpMessageHandler
    {
        internal int Reads, Unexpected;
        internal byte[] Content = Movie(200);
        internal bool WrongRange, WrongType, Unbounded, Redirect;
        internal Action? DuringCheck;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Reads++;
            var range = req.Headers.Range?.Ranges.SingleOrDefault();
            if (req.Method != HttpMethod.Get || req.RequestUri?.Scheme != "https" ||
                req.Headers.Contains("Cookie") || req.Headers.Authorization != null || range?.From == null ||
                range.To - range.From != 32767 || req.Headers.CacheControl?.NoCache != true) Unexpected++;
            int offset = (int)range!.From!.Value;
            int count = Math.Min(32768, Content.Length - offset);
            var part = new ByteArrayContent(Content, offset, count);
            part.Headers.ContentType = new(WrongType ? "text/html" : "audio/mp4");
            part.Headers.ContentRange = new(offset + (WrongRange ? 1 : 0), offset + count - 1, Content.Length);
            DuringCheck?.Invoke();
            return Task.FromResult(new HttpResponseMessage(Redirect ? HttpStatusCode.Redirect :
                Unbounded ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = part });
        }
    }

    private static void Set(byte[] bytes, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(offset), value);

    internal static byte[] Movie(int seconds, bool tail = false, bool v1 = false)
    {
        var b = new byte[600000];
        Set(b, 0, 24); "ftypM4A "u8.CopyTo(b.AsSpan(4));
        int moov = tail ? b.Length - 120 : 24;
        int audio = tail ? 24 : 144;
        Set(b, audio, tail ? (uint)(moov - audio) : (uint)(b.Length - audio));
        "mdat"u8.CopyTo(b.AsSpan(audio + 4));
        Set(b, moov, 120); "moov"u8.CopyTo(b.AsSpan(moov + 4));
        Set(b, moov + 8, 112); "mvhd"u8.CopyTo(b.AsSpan(moov + 12));
        b[moov + 16] = (byte)(v1 ? 1 : 0);
        Set(b, moov + (v1 ? 36 : 28), 48000);
        Set(b, moov + (v1 ? 44 : 32), (uint)(seconds * 48000));
        return b;
    }

    private static void Headers()
    {
        foreach (bool v1 in new[] { false, true })
        {
            var data = Movie(200, v1: v1);
            Require(QqMediaCheck.M4aDuration(data, data.Length, true, out _) == 200000, "movie version");
            for (int i = 0; i < 143; i++)
                Require(QqMediaCheck.M4aDuration(data.AsSpan(0, i), data.Length, true, out _) == 0, "truncated movie");
        }
        foreach (var offset in new[] { 0, 24, 32, 52, 56 })
        {
            var data = Movie(200);
            Set(data, offset, 0);
            Require(QqMediaCheck.M4aDuration(data, data.Length, true, out _) == 0, "malformed movie");
        }
        var frames = new byte[1024];
        foreach (int start in new[] { 0, 417 })
        {
            frames[start] = 255; frames[start + 1] = 251; frames[start + 2] = 144;
        }
        Require(QqMediaCheck.Mp3Duration(frames, 3200000, 3200000) == 200000, "128k mp3");
        Require(QqMediaCheck.Mp3Duration(frames, 3200000, 3210000) == 0, "mp3 size mismatch");
        frames[417] = 0;
        Require(QqMediaCheck.Mp3Duration(frames, 3200000, 3200000) == 0, "missing second MPEG frame");
        Require(QqMediaCheck.Classify(200000, 30000).Access == QqAccess.Short, "preview");
        Require(QqMediaCheck.Classify(200000, 300000).Access == QqAccess.Unverified, "longer different recording");
        Require(QqMediaCheck.Classify(30000, 30000).Access == QqAccess.Unverified, "short source inconclusive");
        Require(QqMediaCheck.Classify(0, 0).Access == QqAccess.Unverified, "missing time");
        Require(QqMediaCheck.Classify(200000, 198000).Access == QqAccess.DurationMatches, "rounding tolerance");
        Require(QqMediaCheck.Classify(200000, 197999).Access == QqAccess.Short, "outside tolerance");

        const string path = "aqqmusic.tc.qq.com/C400media1.m4a";
        Require(QqMediaCheck.TryAddress("http://" + path, "media1", out var uri) && uri.Scheme == "https", "HTTPS upgrade");
        foreach (var url in new[] { "ftp://" + path, "https://account@" + path, "https://evil." + path,
            "https://aqqmusic.tc.qq.com:88/C400media1.m4a", "https://aqqmusic.tc.qq.com/preview/C400media1.m4a",
            "https://127.0.0.1/C400media1.m4a", "https://aqqmusic.tc.qq.com.example.org/C400media1.m4a",
            "https://aqqmusic.tc.qq.com/C400wrong.m4a", "https://" + path + "#fragment", "invalid" })
            Require(!QqMediaCheck.TryAddress(url, "media1", out _), "reject untrusted file");
    }

    private static void Activation()
    {
        var once = new ReturnCheck();
        once.Leave(); Require(!once.Take(1), "no automatic check by default");
        once.Arm(100); Require(!once.Take(101), "opening is not returning");
        once.Leave(); Require(once.Take(102) && !once.Armed, "one departure");
        once.Leave(); Require(!once.Take(103), "no polling");
        once.Arm(100); once.Leave(); once.Clear(); Require(!once.Take(200), "manual cancellation");
        once.Arm(100); once.Leave(); Require(!once.Take(600101) && !once.Armed, "expired intent");
        once.Arm(50, true);
        Require(once.SecondsLeft(50) == 60 && once.SecondsLeft(59_051) == 1, "timer rounding");
        once.Leave();
        Require(!once.Take(51) && !once.Take(60_049, false) && once.Armed, "timer not taken on early activation");
        Require(once.Take(60_050, false) && !once.Take(60_051) && !once.Armed, "fires exactly once");
        once.Arm(0, true); once.Arm(1000); once.Leave();
        Require(!once.Take(65000, false) && once.Take(65001), "changing intent cancels timer");
        once.Arm(0, true); Require(!once.Take(90_001, false) && !once.Armed, "discard timer after sleep");
        once.Arm(0, true); once.Clear(); Require(!once.Take(60_000, false), "cancel timer");
    }

    internal static async Task Run()
    {
        Headers(); Activation();
        var song = Song();
        var api = new Api();
        var data = new Cdn();
        using var client = Client(api);
        using var cdn = new HttpClient(data);
        var probe = new QqListenProbe(client, song, cdn);
        Require(probe.SignedIn && !probe.Member && probe.ProfileKnown, "synthetic non-member");
        var before = await probe.CheckAsync(default);
        Require(before.Access == QqAccess.Denied && !probe.HasFreshPlayback && data.Reads == 0, "locked baseline");
        var reminder = new FreeListenReminder();
        Require(FreeListenReminder.Eligible(probe), "candidate is signed-in and nonmember");
        Require(reminder.Observe(probe, before, false).Recheck, "denied baseline, wait for recheck");
        Require(!reminder.Observe(probe, new(QqAccess.Network), false).Recheck, "network is not proof");
        api.Code = 0;
        var after = await probe.CheckAsync(default);
        Require(after.Access == QqAccess.DurationMatches && after.DurationMs == 200000, "same track changed");
        Require(probe.Explain(before, after).Contains("无法确定授权来源"), "not proof of grant");
        Require(!after.ToString().Contains("fixture") && !probe.ToString()!.Contains("fixture"), "private URL");
        Require(probe.SongPage == "https://y.qq.com/n/ryqq/songDetail/demo1", "official song QR, no account or media URL");
        var restored = reminder.Observe(probe, after, false);
        Require(!restored.Recheck && restored.Text!.Contains("QQ免费听已生效"), "QQ original independently restored");
        Require(reminder.Observe(probe, after, false).Text == null, "no per-song repeated alerts");
        var differentSong = Song();
        differentSong.Id++;
        var otherProbe = new QqListenProbe(client, differentSong, cdn);
        Require(reminder.Observe(otherProbe, before, false).Recheck, "other track baseline");
        Require(reminder.Observe(probe, after, false).Text?.Contains("已生效") == false,
            "another song is not evidence of this song's changed access");
        var report = probe.Report(before, after);
        Require(report.Contains("未授权") && report.Contains("时长相符") &&
            !new[] { song.Name, song.Artists, song.ExternalId, song.MediaMid, "fixture", "123", "03:20", "http" }.Any(report.Contains),
            "redacted result summary");
        Require(probe.TakePlayback(song)?.Scheme == "https" && probe.TakePlayback(song) == null, "single use");
        data.Content = Movie(30);
        Require((await probe.CheckAsync(default)).Access == QqAccess.Short && !probe.HasFreshPlayback, "preview not playable");
        data.Content = Movie(200)[..32768];
        Require((await probe.CheckAsync(default)).Access == QqAccess.Unverified && !probe.HasFreshPlayback, "truncated payload with intact movie header");
        data.Content = Movie(200, tail: true, v1: true);
        int reads = data.Reads;
        Require((await probe.CheckAsync(default)).Access == QqAccess.DurationMatches && data.Reads == reads + 2, "bounded tail");
        data.Content = Movie(200);
        foreach (var mutate in new Action<bool>[] { v => data.WrongRange = v, v => data.WrongType = v,
                     v => data.Unbounded = v, v => data.Redirect = v })
        {
            mutate(true);
            Require((await probe.CheckAsync(default)).Access == QqAccess.Unverified && !probe.HasFreshPlayback,
                "bad content, range, size or redirect");
            mutate(false);
        }
        reads = data.Reads;
        api.Code = 104003;
        api.DeniedWithLink = true;
        Require((await probe.CheckAsync(default)).Access == QqAccess.Denied && data.Reads == reads, "nonzero result rejected");
        api.Code = -1314;
        Require((await probe.CheckAsync(default)).Access == QqAccess.RightsRestricted, "rights restriction");
        api.Code = 0;
        foreach (var mutate in new Action<bool>[] { v => api.WrongSong = v, v => api.MissingResult = v, v => api.InvalidEnvelope = v })
        {
            mutate(true);
            Require((await probe.CheckAsync(default)).Access == QqAccess.Unknown && data.Reads == reads, "mismatched response");
            mutate(false);
        }
        api.NetworkFailure = true;
        Require((await probe.CheckAsync(default)).Access == QqAccess.Network, "offline is not a denial");
        api.NetworkFailure = false;
        Require(api.Unexpected == 0 && data.Unexpected == 0, "only ordinary standard QQ reads, no credentials sent to CDN");

        using (var guest = new QQMusicApiClient(new Api()))
        {
            var g = new QqListenProbe(guest, song, cdn);
            Require(!FreeListenReminder.Eligible(g), "no guest automation");
            Require(!g.SignedIn && g.Explain(before, after).Contains("游客"), "guest cannot prove entitlement");
        }
        using (var member = Client(new Api(), true))
            Require(new QqListenProbe(member, song).Explain(before, after).Contains("会员账号") ||
                    new QqListenProbe(member, song).Explain(before, after).Contains("有会员"), "subscriber excluded");
        using (var unknown = Client(new Api(), false, false))
            Require(new QqListenProbe(unknown, song).Explain(before, after).Contains("未能核实"), "unknown membership excluded");
        using (var expired = Client(new Api { Expired = true }))
            Require((await new QqListenProbe(expired, song, cdn).CheckAsync(default)).Access == QqAccess.Expired, "session expired");
        using (var different = Client(new Api { Media = "another" }))
            Require((await new QqListenProbe(different, song, cdn).CheckAsync(default)).Access == QqAccess.Unverified,
                "different media id");
        var free = Song(); free.Fee = 0;
        Require(new QqListenProbe(client, free).Explain(before, after).Contains("未标记 VIP"), "free control");
        Require(probe.Explain(after, after).Contains("首次检查已能"), "already readable control");
        Require(probe.Explain(after, new(QqAccess.Network)).Contains("网络"), "network failure takes precedence");
        Require(probe.Explain(before, new(QqAccess.RightsRestricted)).Contains("版权"), "rights before explanation");
        var tiny = Song(); tiny.DurationMs = 29000;
        int count = api.Requests;
        Require((await new QqListenProbe(client, tiny, cdn).CheckAsync(default)).Access == QqAccess.Unverified &&
            api.Requests == count, "no probes for unreliable duration");
        using (var paid = Client(new Api(), true))
        using (var missing = Client(new Api(), false, false))
        {
            foreach (var p in new[] { new QqListenProbe(paid, song), new QqListenProbe(missing, song),
                         new QqListenProbe(client, free), new QqListenProbe(client, tiny) })
                Require(!FreeListenReminder.Eligible(p) && reminder.Observe(p, after, false).Text == null,
                    "member, unknown membership, public or short song never establishes access");
        }
        var timeApi = new Api {Code = 0};
        using var timeClient = Client(timeApi);
        using var timeCdn = new HttpClient(new Cdn());
        long now = 8000;
        var timed = new QqListenProbe(timeClient, song, timeCdn, () => now);
        await timed.CheckAsync(default);
        now += 59999;
        Require(timed.HasFreshPlayback, "fresh until 60 seconds");
        now++;
        Require(!timed.HasFreshPlayback && timed.TakePlayback(song) == null, "expired playback rejected");
        await timed.CheckAsync(default);
        var accountReminder = new FreeListenReminder();
        accountReminder.Observe(timed, before, false);
        Login(timeClient, "999");
        var switched = new QqListenProbe(timeClient, song, timeCdn);
        Require(accountReminder.Observe(switched, await switched.CheckAsync(default), false).Text?.Contains("已生效") == false,
            "account switch clears prior restriction evidence");
        Require(!timed.IsCurrent && timed.TakePlayback(song) == null && timed.SongPage == null, "account change after result");
        var delayedProfile = new Api();
        using var otherSession = Client(delayedProfile, synced: false);
        delayedProfile.SwitchDuringProfile = () => Login(otherSession, "987", synced: false);
        Require(!await otherSession.LoadProfileAsync() && otherSession.AccountId=="987" &&
            otherSession.Nickname=="" && !otherSession.HasHomeProfile && !otherSession.ProfileSyncedThisSession &&
            delayedProfile.Requests==1, "discard stale account profile before mutation or fallback");
        Require(probe.Explain(after,before).Contains("本次授权已发生变化"), "losing access after earlier success");
        var other = Song(); other.Source = MusicSource.Netease;
        Require(!QqListenProbe.Supports(other), "no cross-provider source");
        other.Source = MusicSource.Local;
        Require(!QqListenProbe.Supports(other), "no local source");
        other.Source = MusicSource.QQ; other.ExternalId = "../../xx";
        Require(!QqListenProbe.Supports(other), "invalid id");

        var blocked = new Api { Block = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using (var waiting = Client(blocked))
        using (var cancel = new CancellationTokenSource())
        {
            var request = new QqListenProbe(waiting, song, cdn);
            var pending = request.CheckAsync(cancel.Token);
            bool busy = false;
            try { await request.CheckAsync(default); } catch (InvalidOperationException) { busy = true; }
            Require(busy, "no parallel checks");
            cancel.Cancel();
            bool cancelled = false;
            try { await pending; } catch (OperationCanceledException) { cancelled = true; }
            Require(cancelled && !request.HasFreshPlayback, "cancel on close");
        }

        data.DuringCheck = () => Login(client, "456");
        Require((await probe.CheckAsync(default)).Access == QqAccess.Changed && !probe.HasFreshPlayback, "account change during read");
        data.DuringCheck = null;
        var renewed = new QqListenProbe(client, song, cdn);
        await renewed.CheckAsync(default);
        Login(client, "456");
        Require(!renewed.IsCurrent && renewed.TakePlayback(song) == null, "same user new login");
        var changed = new QqListenProbe(client, song, cdn);
        api.BeforeResponse = () => song.ExternalId = "changed";
        Require((await changed.CheckAsync(default)).Access == QqAccess.Changed, "track changed during check");
        Console.WriteLine($"PASS QQ listening lab ({_assertions} assertions)");
    }
}
