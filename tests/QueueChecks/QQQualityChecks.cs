using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class QQQualityChecks
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;

    private sealed class Replies : HttpMessageHandler
    {
        public object?[]? Sizes { get; set; }
        public object? HiResSize { get; set; } = 0;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.PartialContent;
        public byte[] Body { get; set; } = Flac();
        public int Details, Probes, InvalidRequests;
        public List<string> Names { get; } = [];
        public bool Denied, TimedOut;
        public CancellationTokenSource? CancelOnProbe;

        public static byte[] Flac(int rate = 192000, int depth = 24)
        {
            var header = new byte[42];
            "fLaC"u8.CopyTo(header);
            header[4] = 0x80;
            header[7] = 34;
            header[18] = (byte)(rate >> 12);
            header[19] = (byte)(rate >> 4);
            header[20] = (byte)((rate << 4) | 2 | ((depth - 1) >> 4));
            header[21] = (byte)((depth - 1) << 4);
            return header;
        }

        private static HttpResponseMessage Data(object data) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { code = 0, req_1 = new { code = 0, data } }))
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                ++Probes;
                if (request.Headers.Range?.ToString() != "bytes=0-41" ||
                    request.RequestUri?.Host != "ws.stream.qqmusic.qq.com") ++InvalidRequests;
                CancelOnProbe?.Cancel();
                ct.ThrowIfCancellationRequested();
                if (TimedOut) throw new TaskCanceledException("mock timeout");
                var bytes = new ByteArrayContent(Body);
                bytes.Headers.ContentType = new("audio/x-ogg");
                return new(Status) { Content = bytes };
            }
            if (request.Method != HttpMethod.Post)
            {
                ++InvalidRequests;
                return new(HttpStatusCode.MethodNotAllowed);
            }
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var req = doc.RootElement.GetProperty("req_1");
            if (req.GetProperty("method").GetString() == "get_song_detail_yqq")
            {
                ++Details;
                var file = new Dictionary<string, object> { ["media_mid"] = "media", ["size_flac"] = 500 };
                if (Sizes != null) file["size_new"] = Sizes;
                if (HiResSize != null) file["size_hires"] = HiResSize;
                return Data(new { track_info = new { file } });
            }
            if (req.GetProperty("method").GetString() != "CgiGetVkey") ++InvalidRequests;
            string name = req.GetProperty("param").GetProperty("filename")[0].GetString()!;
            Names.Add(name);
            bool denied = Denied && name == "AI00media.flac";
            string purl = denied ? "" : "https://ws.stream.qqmusic.qq.com/" + name;
            return Data(new { midurlinfo = new[] { new { purl, result = denied ? 104003 : 0 } } });
        }
    }

    private static QQMusicApiClient Client(Replies replies, bool super = true)
    {
        var api = new QQMusicApiClient(replies);
        typeof(QQMusicApiClient).GetMethod("ApplyCookieString", Hidden)!.Invoke(api, ["uin=123; qqmusic_key=test"]);
        typeof(QQMusicApiClient).GetField("_isVip", Hidden)!.SetValue(api, true);
        typeof(QQMusicApiClient).GetField("_vipLabel", Hidden)!.SetValue(api, super ? "超级会员" : "绿钻 VIP");
        return api;
    }

    private static void MapBrief(QQMusicApiClient api, string media = "media")
    {
        var row = JsonSerializer.SerializeToElement(new { mid = "song", id = 1, file = new { media_mid = media, size_flac = 500 } });
        typeof(QQMusicApiClient).GetMethod("MapSong", Hidden)!.Invoke(api, [row]);
    }

    private static void Check(bool ok, string expected)
    {
        if (!ok) throw new InvalidOperationException("QQ quality: " + expected);
    }

    private static async Task CheckSingleGoldTierAsync()
    {
        // Settings from 1.2.44 used 4 for Hi-Res on either service. Only QQ should migrate to 6 (master).
        var settings = JsonSerializer.Deserialize<AppSettings>("""{"Quality":4,"QQQuality":4}""")!;
        Check(settings.Quality == AudioQuality.HiRes && settings.QQQuality == AudioQuality.Master &&
            settings.Quality.ToApiLevel() == "hires", "migrate QQ alone");
        var persisted = JsonSerializer.SerializeToElement(settings);
        Check(persisted.GetProperty("QQQuality").GetInt32() == 6 && persisted.GetProperty("Quality").GetInt32() == 4,
            "migrated preferences must round trip");

        var replies = new Replies { Sizes = [190000000], HiResSize = 0, Body = Replies.Flac(192000) };
        using var api = Client(replies);
        Task<QQMusicApiClient.AudioStream> Select(bool retry = false) =>
            api.ResolveAudioAsync("song", AudioQuality.HiRes, "media", default, recheck: retry);
        var result = await Select();
        Check(result.ActualQuality == AudioQuality.Master && result.QualityNote == null &&
            replies.Names.SequenceEqual(["AI00media.flac"]) && replies.Probes == 1,
            "old QQ selection must request the master even when the old Hi-Res slot is empty");

        replies.HiResSize = 95000000;
        replies.Status = HttpStatusCode.NotFound;
        result = await Select(retry: true);
        Check(result.ActualQuality == AudioQuality.Lossless && result.Error == null && result.QualityNote!.Contains("404") &&
            replies.Names.TakeLast(2).SequenceEqual(["AI00media.flac", "F000media.flac"]) && replies.Probes == 2 &&
            !api.NeedsLogin, "missing file must fall back to SQ without requesting retired tier");
        replies.Status = HttpStatusCode.PartialContent;
        result = await Select(retry: true);
        Check(result.ActualQuality == AudioQuality.Master && result.QualityNote == null && replies.Probes == 3,
            "remove the stale fallback on retry");
        replies.TimedOut = true;
        result = await Select();
        Check(result.QualityNote!.Contains("超时") && result.ActualQuality == AudioQuality.Lossless, "network failure");
        replies.TimedOut = false;
        replies.Denied = true;
        result = await Select();
        Check(result.QualityNote!.Contains("104003") && !api.NeedsLogin && result.ActualQuality == AudioQuality.Lossless,
            "per-tier entitlement and login are separate");
        replies.Denied = false;
        replies.Body = Replies.Flac(48000, 16);
        result = await Select();
        Check(result.QualityNote!.Contains("校验") && result.ActualQuality == AudioQuality.Lossless &&
            replies.Names.All(n => !n.StartsWith("RS01", StringComparison.Ordinal)),
            "ordinary audio must not receive a gold badge or activate the retired QQ tier");
        Console.WriteLine("PASS single QQ gold tier, legacy preference migration, Netease isolation, 404, retry and timeout (simulated)");
    }

    public static async Task RunAsync()
    {
        await CheckSingleGoldTierAsync();
        var replies = new Replies { Sizes = ["190000000", 0, 0] };
        using (var api = Client(replies))
        {
            MapBrief(api);
            Check(api.HasFileTier("song", AudioQuality.Master) == null, "missing is unknown");
            var result = await api.GetSongUrlAsync("song", AudioQuality.Master);
            Check(result.ActualQuality == AudioQuality.Master && replies.Details == 1 && replies.Probes == 1 &&
                replies.Names.SequenceEqual(["AI00media.flac"]) && replies.InvalidRequests == 0, "resolve on sparse metadata and verify bytes");
            MapBrief(api);
            Check(api.HasFileTier("song", AudioQuality.Master) == true, "sparse refresh kept numeric-string size");
            MapBrief(api, "other");
            Check(api.HasFileTier("song", AudioQuality.Master) == null, "new file identity");
            replies.Sizes = [0];
            var fresh = await api.ResolveAudioAsync("song", AudioQuality.Master, null, default, recheck: true);
            Check(fresh.ActualQuality == AudioQuality.Lossless && api.HasFileTier("song", AudioQuality.Master) == false &&
                replies.Probes == 1 && replies.Names.Last() == "F000media.flac", "no master for confirmed zero");
            replies.Sizes = [2000];
            fresh = await api.ResolveAudioAsync("song", AudioQuality.Master, null, default, recheck: true);
            Check(fresh.ActualQuality == AudioQuality.Master && replies.Details == 3 && replies.Probes == 2, "manual retry revalidated");
        }

        var limited = new Replies { Sizes = [2000] };
        using (var api = Client(limited, super: false))
        {
            var result = await api.GetSongUrlAsync("song", AudioQuality.Master);
            Check(result.ActualQuality == AudioQuality.Lossless && limited.Probes == 0 &&
                limited.Names.SequenceEqual(["F000media.flac"]), "no master request without entitlement");
        }
        foreach (object?[]? sizes in new object?[]?[] { null, [], [null], ["unknown"] })
        {
            var unknown = new Replies { Sizes = sizes };
            using var api = Client(unknown);
            var result = await api.GetSongUrlAsync("song", AudioQuality.Master);
            Check(result.ActualQuality == AudioQuality.Master && unknown.Probes == 1 &&
                api.HasFileTier("song", AudioQuality.Master) == null, "missing details can still receive an authorized stream");
        }
        var badBlock = Replies.Flac();
        badBlock[7] = 30;
        foreach (var failing in new Replies[]
        {
            new() { Body = "<html>temporary error</html>"u8.ToArray() },
            new() { Body = new byte[42] },
            new() { Body = Replies.Flac(44100, 16) },
            new() { Body = Replies.Flac(0, 24) },
            new() { Body = badBlock },
            new() { Body = Replies.Flac()[..41] },
            new() { Denied = true },
            new() { TimedOut = true }
        })
        {
            using var api = Client(failing);
            var result = await api.GetSongUrlAsync("song", AudioQuality.Master);
            Check(result.ActualQuality == AudioQuality.Lossless && !api.NeedsLogin &&
                failing.Names.SequenceEqual(["AI00media.flac","F000media.flac"]) &&
                failing.InvalidRequests == 0, "downgrade without misreporting or expiring login");
        }
        using var cancel = new CancellationTokenSource();
        var blocked = new Replies { CancelOnProbe = cancel };
        using (var api = Client(blocked))
        {
            try
            {
                await api.GetSongUrlAsync("song", AudioQuality.Master, ct: cancel.Token);
                throw new InvalidOperationException("Cancelled probe completed");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            Check(blocked.Names.Count == 1, "do not downgrade on cancellation");
        }
        Console.WriteLine("PASS QQ master metadata, tier refresh, permissions, FLAC validation, fallback and cancellation (simulated)");
    }
}
