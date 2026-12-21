using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class LyricCreditChecks
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private sealed class LyricsWire(params object[] responses) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(responses[Paths.Count - 1]))
            });
        }
    }

    private const string Writer = """{"t":0,"c":[{"tx":"作词: "},{"tx":"甲","li":"hidden","or":"hidden"},{"tx":" / "},{"tx":"乙"}]}""";
    private const string Composer = """{"t":"930","c":[{"tx":"作曲："},{"tx":"丙"}]}""";
    private const string Tail = """{"t":12000,"c":[{"tx":"混音: "},{"tx":"丁"}]}""";

    public static async Task Run()
    {
        var line = LrcParser.Parse($"\uFEFF{Writer}\r\n{Composer}\r\n[00:01.10]开始\n{Tail}",
            $"{Writer}\n[00:01.10]Start", "[00:01.10]kai shi");
        Check(line.Select(l => l.Text).SequenceEqual(["作词: 甲 / 乙", "作曲：丙", "开始", "混音: 丁"]) &&
            line[1].Time.TotalMilliseconds == 930 && line[^1].Time.TotalMilliseconds == 12000,
            "Keep ordered NetEase text fragments and end credits, never the link metadata");
        Check(line[2].Translation == "Start" && line[2].Romanization == "kai shi" &&
            line.Where(l => l.IsCredit).All(l => !l.HasTranslation && !l.HasRomanization),
            "Credits do not consume a nearby translation or romanization");
        var sweep = LyricSweep.Create(line, 14000, true);
        Check(sweep[2].Words.Count == 2 && sweep.Where(l => l.IsCredit).All(l => l.Words.Count == 0),
            "Only estimate vocal words");

        var bad = LrcParser.Parse("""
            {"t":0,"c":[{"tx":"[00:08.88]broken"}
            {"t":12,"c":{}}
            {"t":"oops","c":[{"tx":"bad"}]}
            {"t":99999999999999,"c":[{"tx":"bad"}]}
            {"t":2,"c":[{"tx":"\uDEAD"}]}
            {"t":4,"c":[null,3,{},{"tx":""},{"tx":false}]}
            {"t":0,"c":[{"tx":"作曲：🦊"}]}
            [００:０１.０００]无效时间
            [00:00.000]第一句
            [00:02.000][00:03.000]重复
            """);
        Check(bad.Select(x => x.Text).SequenceEqual(["作曲：🦊", "第一句", "重复", "重复"]),
            "Malformed records and embedded timestamps cannot leak into real lyrics or discard later lines");

        var wire = new LyricsWire(new
        {
            code = 200,
            yrc = new { lyric = Writer + "\n" + """{"t":0,"c":[{"tx":"作曲: 丙"}]}""" +
                "\n[3100,1000](3100,450,0)音(3550,550,0)乐\n[4100,600](4100,600,0)声" },
            lrc = new { lyric = $"{Writer}\n{Composer}\n[00:02.00]编曲 : 戊\n[00:03.00]音乐\n[00:04.00]声\n[00:08.00]录音室：风\n{Tail}" },
            ytlrc = new { lyric = "[00:03.100]Music" }, tlyric = new { lyric = "[00:03.000]wrong" },
            romalrc = new { lyric = "[00:03.100]yin yue" }
        });
        using var api = new NeteaseApiClient(wire);
        var mixed = await api.GetLyricsAsync(42);
        Check(wire.Paths.Count == 1 && mixed.Select(l => l.Text).SequenceEqual(
            ["作词: 甲 / 乙", "作曲：丙", "编曲 : 戊", "音乐", "声", "录音室：风", "混音: 丁"]) &&
            mixed[1].Time.TotalMilliseconds == 930 && mixed[3].Time.TotalMilliseconds == 3100 &&
            mixed[3].Words[1] == new LyricWord(1, 1, 3550, 550) && mixed[3].Translation == "Music" &&
            mixed[3].Romanization == "yin yue", "Combine both streams once and preserve native YRC timing");

        var zero = new LyricsWire(new
        {
            code = 200, lrc = new { lyric = $"{Writer}\n{Composer}\n[00:04.00]第一句" },
            yrc = new { lyric = """{"t":-500,"c":[{"tx":"制作人: 人"}]}""" + "\n[0,900](0,900,0)第一句" }
        });
        using var instant = new NeteaseApiClient(zero);
        var first = await instant.GetLyricsAsync(43);
        Check(first.Count == 4 && first.All(l => l.Time == TimeSpan.Zero) && first[^1].Words.Count > 0 &&
            first[^1].Text == "第一句", "Preserve negative pre-roll and let immediate vocals win equal timestamps");

        var fallback = new LyricsWire(new { code = 200, yrc = new { lyric = Writer } },
            new { code = 200, lrc = new { lyric = "[00:00.00]作词：甲 / 乙\n[00:02.45]从这里开始" } });
        using var legacy = new NeteaseApiClient(fallback);
        var plain = await legacy.GetLyricsAsync(44);
        Check(fallback.Paths.SequenceEqual(["/weapi/song/lyric/v1", "/weapi/song/lyric"]) &&
            plain.Count == 2 && plain[1].Text == "从这里开始", "Credit-only v1 still tries legacy LRC without duplicates");

        var only = new LyricsWire(new { code = 200, lrc = new { lyric = Composer } },
            new { code = 200, lrc = new { lyric = Writer } });
        using var creditsApi = new NeteaseApiClient(only);
        var partial = await creditsApi.GetLyricsAsync(45);
        Check(partial.Count == 2 && partial.All(l => l.IsCredit), "Retain available credits if both bodies are empty");
        var cloud = await CloudLyrics.ResolveAsync(new TrackItem { Id = 45, CloudSongId = 46 },
            (id, _) => Task.FromResult(id == 45 ? partial : mixed), (_, _, _) => throw new InvalidOperationException(), default);
        Check(ReferenceEquals(cloud, mixed), "A cloud match can still recover vocals after credit-only data");

        var cache = Directory.CreateTempSubdirectory("PureTune-CreditChecks-");
        try
        {
            using var qq = new QQMusicApiClient(new LyricsWire());
            var matcher = new LocalLyricsMatcher(qq, api, cache.FullName);
            var track = new TrackItem { Id = 42, Source = MusicSource.Netease };
            Check(matcher.Save(track, new LocalLyrics(mixed, "fixture", true), default), "Save manual match");
            var restored = await matcher.ResolveAsync(track, MusicSource.Netease, false, default);
            Check(restored.Manual && restored.Lines.Count(l => l.IsCredit) == 5 && restored.Lines[3].Words.Count == 2 &&
                wire.Paths.Count == 1, "Cached manual match keeps both credits and word timing without requests");
        }
        finally { cache.Delete(true); }
        Console.WriteLine("PASS NetEase structured credits, alternate timelines, translations, fallback and manual cache");
    }
}
