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
        if (!value) throw new InvalidOperationException("QQ public files: " + message);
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
        internal bool PublicFile, Timed;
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
                case "get_song_detail_yqq" when PublicFile:
                    return Reply(new { track_info = new
                    {
                        id = 321, mid = "demo1", status = 0, type = 0, interval = 200,
                        pay = new { pay_down = 0, pay_play = 0, pay_month = 0, time_free = Timed ? 1 : 0,
                            price_track = 0, price_album = 0, pay_status = 0 },
                        action = new { msgdown = 0, msgid = 0, msgpay = 0 },
                        file = new { media_mid = Media, size_128mp3 = 3200000, size_96aac = 600000 }
                    } });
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
        Task<PublicSongFile?> FileAsync() => client.GetPublicSongFileAsync(song, default, cdn);
        Require(!ListenProbe.CanCheck(song) && PublicSongFile.Supported(song),
            "QQ has ordinary file support but no reward probe");
        Require(await FileAsync() == null && api.Requests == 0, "member track never enters public downloads");
        song.Fee = 0;
        Require(!ListenProbe.CanCheck(song) && await FileAsync() == null && data.Reads == 0,
            "a zero fee is not proof of download permission");
        api.PublicFile = true;
        api.Code = 0;
        api.Timed = true;
        Require(await FileAsync() == null && data.Reads == 0, "timed access is not a public file");
        api.Timed = false;
        api.Media = "other";
        Require(await FileAsync() == null && data.Reads == 0, "mismatched media id");
        api.Media = "media1";
        Require(await FileAsync() is { Extension: ".m4a", Bytes: 600000, DurationMs: 200000 } result &&
            result.Address.Scheme == "https" && data.Reads == 1, "permitted QQ public downloads still work");

        data.Content = Movie(30);
        Require(await FileAsync() == null, "reject short preview");
        data.Content = Movie(200)[..32768];
        Require(await FileAsync() == null, "reject truncated file");
        data.Content = Movie(200, tail: true, v1: true);
        int reads = data.Reads;
        Require(await FileAsync() != null && data.Reads == reads + 2, "bounded tail");
        data.Content = Movie(200);
        foreach (var mutate in new Action<bool>[] { v => data.WrongRange = v, v => data.WrongType = v,
            v => data.Unbounded = v, v => data.Redirect = v })
        {
            mutate(true);
            Require(await FileAsync() == null, "bad content, range, size or redirect");
            mutate(false);
        }
        reads = data.Reads;
        api.Code = 104003;
        api.DeniedWithLink = true;
        Require(await FileAsync() == null && data.Reads == reads, "nonzero result rejected");
        api.Code = -1314;
        Require(await FileAsync() == null && data.Reads == reads, "rights restriction");
        api.Code = 0;
        foreach (var mutate in new Action<bool>[] { v => api.WrongSong = v, v => api.MissingResult = v,
            v => api.InvalidEnvelope = v })
        {
            mutate(true);
            Require(await FileAsync() == null && data.Reads == reads, "mismatched response");
            mutate(false);
        }
        api.NetworkFailure = true;
        Require(await FileAsync() == null && data.Reads == reads, "offline");
        api.NetworkFailure = false;
        Require(api.Unexpected == 0 && data.Unexpected == 0, "only ordinary QQ reads, no credentials sent to CDN");

        using (var expired = Client(new Api { PublicFile = true, Expired = true }))
        {
            Require(await expired.GetPublicSongFileAsync(song, default, cdn) == null &&
                expired.NeedsLogin && data.Reads == reads, "ordinary login expiry check remains active");
        }

        var delayedProfile = new Api();
        using var otherSession = Client(delayedProfile, synced: false);
        delayedProfile.SwitchDuringProfile = () => Login(otherSession, "987", synced: false);
        Require(!await otherSession.LoadProfileAsync() && otherSession.AccountId=="987" &&
            otherSession.Nickname=="" && !otherSession.HasHomeProfile && !otherSession.ProfileSyncedThisSession &&
            delayedProfile.Requests==1, "discard stale account profile before mutation or fallback");

        var other = Song(); other.Source = MusicSource.Netease;
        Require(!QqMediaCheck.Supports(other), "no cross-provider source");
        other.Source = MusicSource.Local;
        Require(!QqMediaCheck.Supports(other), "no local source");
        other.Source = MusicSource.QQ; other.ExternalId = "../../xx";
        Require(!PublicSongFile.Supported(other), "invalid id");

        var blocked = new Api { PublicFile = true, Block = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using (var waiting = Client(blocked))
        using (var cancel = new CancellationTokenSource())
        {
            var pending = waiting.GetPublicSongFileAsync(song, cancel.Token, cdn);
            cancel.Cancel();
            bool cancelled = false;
            try { await pending; } catch (OperationCanceledException) { cancelled = true; }
            Require(cancelled, "cancel ordinary file request");
        }
        api.BeforeResponse = () => song.ExternalId = "different";
        Require(await FileAsync() == null && data.Reads == reads, "track change before read");
        song.ExternalId = "demo1";
        api.BeforeResponse = () => Login(client, "456");
        Require(await FileAsync() == null && data.Reads == reads, "account change before read");
        api.BeforeResponse = null;
        data.DuringCheck = () => Login(client, "456");
        Require(await FileAsync() == null && data.Reads > reads, "new session during read");
        Console.WriteLine($"PASS QQ public downloads and free-mode exclusion ({_assertions} assertions)");
    }
}
