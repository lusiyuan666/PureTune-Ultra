using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class ListeningChecks
{
    private static void Must(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException("Listening: " + label);
    }

    public static async Task Run()
    {
        const MusicSource ne = MusicSource.Netease, qq = MusicSource.QQ;
        var user = new ListenTarget(ne, 7, "", "one", 1);
        var fallback = new ListenTarget(qq, -9, "mid", "two", 5);
        var s = new ListeningSession();
        void Sample(int wall, int audio, MusicSource platform = ne) =>
            s.Observe(platform, 7, TimeSpan.FromSeconds(audio), TimeSpan.FromSeconds(wall).Ticks);
        s.Start(ne, 7, user, 20, 101);
        Sample(0, 100);
        Sample(1, 101);
        Sample(2, 220); // seek
        Sample(3, 220); // stall
        Sample(4, 130); // rewind
        Sample(5, 131);
        s.Interrupt();
        Sample(30, 132); // pause
        Sample(50, 152); // sleep
        Sample(51, 153, qq);
        Must(s.HeardSeconds == 2 && s.TakeStart() == null && s.Finish() == null, "seek, pause, buffer, suspend and skip");
        s.Start(ne, 7, user, 20, 102);
        for (int i = 0; i <= 9; i++) Sample(i, i);
        Must(s.Start(ne, 7, user, 99, 103) == null, "quality change");
        for (int i = 0; i <= 6; i++) Sample(20+i, 9+i);
        Must(s.TakeStart() is { IsStart: true, StartedAt: 102, PlaylistId: 20 } && s.TakeStart() == null,
            "only one start after 15 seconds, original playlist retained");
        var ended = s.Start(ne, 7, fallback, 20, 130);
        Must(ended is { Seconds: 15, IsStart: false } && ended.Value.Target == user, "finish original source once");
        for (int i = 0; i <= 16; i++) Sample(i, i);
        Must(s.TakeStart()?.Target == fallback && s.Finish() is { PlaylistId: 0, Target.Id: -9 } &&
            s.Finish() == null, "actual source, no foreign playlist id, no duplicate end");
        s.Start(MusicSource.Local, 7, user, 1, 110);
        Must(!s.IsProvider(ne), "never report local tracks");
        s.Start(ne, 7, null, 0, 110);
        Must(!s.IsProvider(ne), "disabled or signed out");
        s.Start(ne, 7, user, 0, 115);
        for (int i = 0; i <= 20; i++) Sample(i, i);
        Must(s.Finish(discard:true) == null && s.Finish() == null, "opt out discards pending duration");

        await VerifyRequests();
        await VerifyHistoryWrites();
        Console.WriteLine("PASS QQ recent history write, song ID, timing, failures, account isolation and single delivery");
        Console.WriteLine("PASS listening clock, fallback, account changes, reporting endpoints and opt-out");
    }

    private sealed class Transport : HttpMessageHandler
    {
        internal readonly List<Uri> Sent = [];
        internal string Reply = """{"code":0,"req_1":{"code":0,"data":{"ret":0}}}""";
        internal Action? OnHistoryWrite;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Must(uri.Scheme == "https", "HTTPS");
            var body = """{"code":200}""";
            if (uri.Host == "u.y.qq.com")
            {
                Must(request.Method == HttpMethod.Post && uri.AbsolutePath == "/cgi-bin/musicu.fcg" &&
                    uri.Query == "" && request.Headers.Contains("Cookie"), "history uses the authenticated music endpoint");
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var call = doc.RootElement.GetProperty("req_1");
                Must(call.GetProperty("module").GetString() == "music.musicasset.PlayRecentlyWrite" &&
                    call.GetProperty("method").GetString() == "ReportPlayRecentlyInfo", "dedicated QQ history write");
                var rows = call.GetProperty("param").GetProperty("data");
                var row = rows[0];
                Must(rows.GetArrayLength() == 1 && row.GetProperty("type").GetInt32() == 2 &&
                    row.GetProperty("id").GetString() == "99" && row.GetProperty("auxillaryID").GetString() == "mid" &&
                    row.GetProperty("listenCnt").GetInt32() == 1 && row.GetProperty("lastTime").GetInt64() == 10,
                    "one song, real numeric id and UTC start time in seconds");
                OnHistoryWrite?.Invoke();
                body = Reply;
            }
            else if (uri.Host == "stat6.y.qq.com")
                Must(request.Method == HttpMethod.Get && !request.Headers.Contains("Cookie"), "QQ duration only, no cookie");
            else Must(uri.Host == "clientlog.music.163.com" && uri.AbsolutePath == "/eapi/feedback/weblog",
                "only listening service allowed");
            Sent.Add(uri);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }

    private static void Login(QQMusicApiClient qq, string owner) =>
        typeof(QQMusicApiClient).GetMethod("ApplyCookieString", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(qq, [$"uin={owner}; qqmusic_key=test"]);

    private static async Task VerifyHistoryWrites()
    {
        var transport = new Transport();
        using var qq = new QQMusicApiClient(transport);
        Login(qq, "123");
        var start = new ListeningReport(qq.CaptureListenTarget(-99, "mid")!.Value, 15, 10, 0, true);
        Must(!await qq.ReportListeningAsync(start with { Seconds = 14 }, default) &&
            !await qq.ReportListeningAsync(start with { StartedAt = 0 }, default) &&
            transport.Sent.Count == 0, "no short listens or invalid timestamps");
        string[] rejected = [
            """{"code":0}""",
            """{"code":0,"req_1":{"code":0,"data":{}}}""",
            """{"code":0,"req_1":{"code":0,"data":{"ret":1}}}""",
            """{"code":0,"req_1":{"code":1000,"data":{"ret":0}}}""",
            """{"code":403,"req_1":{"code":0,"data":{"ret":0}}}""",
            """{"code":0,"req_1":{"code":0,"data":{"ret":null}}}""",
            """{"code":0,"req_1":{"code":0,"data":{"ret":false}}}"""
        ];
        foreach (var reply in rejected)
        {
            transport.Reply = reply;
            Must(!await qq.ReportListeningAsync(start, default), "HTTP OK must not mask a rejected history write");
        }
        Must(transport.Sent.Count == rejected.Length, "one attempt per event");
        transport.Reply = """{"code":0,"req_1":{"code":0,"data":{"ret":"0"}}}""";
        Must(await qq.ReportListeningAsync(start, default), "string result accepted");
        transport.OnHistoryWrite = () => Login(qq, "456");
        Must(!await qq.ReportListeningAsync(start, default), "reject stale account acknowledgement");
        Must(!await qq.ReportListeningAsync(start, default) && transport.Sent.Count == rejected.Length+2,
            "no cross-account retries");
    }

    private static async Task VerifyRequests()
    {
        var transport = new Transport();
        using (var qq = new QQMusicApiClient(transport))
        {
            Login(qq, "123");
            var target = qq.CaptureListenTarget(-99, "mid")!.Value;
            var report = new ListeningReport(target, 39, 10, 0);
            Must(await qq.ReportListeningAsync(report with {IsStart=true}, default) &&
                 await qq.ReportListeningAsync(report, default) && transport.Sent.Count == 2 &&
                 transport.Sent[1].Query.Contains("Fsong_id=99&Fplay_time=39&"), "QQ song and actual seconds");
            Login(qq, "567");
            Must(!await qq.ReportListeningAsync(report, default), "QQ stale account");
            Login(qq, "123");
            Must(!await qq.ReportListeningAsync(report, default) && transport.Sent.Count == 2, "QQ previous login");
        }
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, """{"MUSIC_U":"test"}""");
            using var net = new NeteaseApiClient(transport, path);
            net.CurrentUser.UserId = 12;
            var report = new ListeningReport(net.CaptureListenTarget(7)!.Value, 36, 101, 27);
            List<JsonElement> events = [];
            net.RequestPayloadObserver = (_, data) =>
            {
                using var json = JsonDocument.Parse(data.GetProperty("logs").GetString()!);
                events.Add(json.RootElement[0].Clone());
            };
            Must(await net.ReportListeningAsync(report with {IsStart=true}, default) &&
                await net.ReportListeningAsync(report, default) && events.Count == 2 &&
                events[0].GetProperty("action").GetString() == "startplay" &&
                events[1].GetProperty("json").GetProperty("time").GetInt32() == 36, "NetEase start and finish");
            net.CurrentUser.UserId = 13;
            Must(!await net.ReportListeningAsync(report, default), "NetEase stale user");
            net.Logout();
            net.CurrentUser.UserId = 12;
            Must(!await net.ReportListeningAsync(report, default) && transport.Sent.Count == 4, "NetEase stale session");
        }
        finally { File.Delete(path); }
    }
}
