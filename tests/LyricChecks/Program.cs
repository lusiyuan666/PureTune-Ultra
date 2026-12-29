using System.Net.Http.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class Program
{
    private sealed class Fake(object body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(body) });
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }

    private static async Task Main()
    {
        static async Task<List<LyricLine>> Read(object response)
        {
            using var client = new NeteaseApiClient(new Fake(response));
            return await client.GetLyricsAsync(123);
        }

        var lines = await Read(new
        {
            lrc = new { lyric = """
                {"t":0,"c":[{"tx":"作词："},{"tx":"甲"}]}
                [00:01.000]作曲：乙
                [00:01.400]编曲：丙
                [00:01.500]甲
                [00:02.500]乙
                [00:05.000]混音：丁
                """ },
            yrc = new { lyric = """
                {"t":0,"c":[{"tx":"作词: 甲"}]}
                [1000,500](1000,500,0)甲
                [2000,500](2000,500,0)乙
                """ },
            tlyric = new { lyric = "[00:01.000]old" },
            romalrc = new { lyric = "[00:01.000]old" },
            ytlrc = new { lyric = "[00:01.000]A\n[00:02.000]B" },
            yromalrc = new { lyric = "[00:01.000]jia\n[00:02.000]yi" }
        });
        Check(lines.Select(l => l.Text).SequenceEqual(new[] { "作词：甲", "作曲：乙", "编曲：丙", "甲", "乙", "混音：丁" }),
            "merge structured and timed credits without duplicates");
        Check(lines.Last(l => l.Time <= TimeSpan.FromSeconds(1)).Text == "甲" &&
            lines.Last().Time == TimeSpan.FromSeconds(5), "first vocal wins ties, outro retains its time");
        Check(lines[3].Translation == "A" && lines[3].Romaji == "jia" &&
            lines[4].Translation == "B" && lines[4].Romaji == "yi", "prefer YRC timelines");
        Check(lines.Where(l => !l.HasTimedWords).All(l => !l.HasTranslation && !l.HasRomaji && l.Words.Count == 0),
            "credits must not receive vocal translation, reading or word timing");

        var plain = await Read(new
        {
            lrc = new { lyric = "[00:00.000]作词: 甲\n[00:00.000]甲\n[00:01.000]甲" },
            yrc = new { lyric = "{bad json}\n[0,10]bad" },
            ytlrc = new { lyric = "[00:00.000]wrong" },
            tlyric = new { lyric = "[00:00.000]A" },
            romalrc = new { lyric = "[00:00.000]jia" }
        });
        Check(plain.Count == 3 && !plain[0].HasTranslation && !plain[0].HasRomaji &&
            plain[1].Translation == "A" && plain[1].Romaji == "jia" && !plain[1].HasTimedWords,
            "invalid YRC falls back to LRC, retaining repeated vocals");

        var structured = await Read(new
        {
            lrc = new { lyric = """
                {"t":"500","c":[{"tx":"制作人: 甲"}]}
                [00:01.000]甲
                """ },
            yrc = new { lyric = """
                {"t":-1,"c":[{"tx":"制作人：甲"}]}
                """ },
            tlyric = (object?)null
        });
        Check(structured.Count == 2 && structured[0].Time == TimeSpan.FromMilliseconds(500) &&
            structured[0].Words.Count == 0, "prefer LRC credit times when YRC only contains metadata");

        var fallback = await Read(new
        {
            yrc = new { lyric = "[1000,500](1000,500,0)甲" },
            tlyric = new { lyric = "[00:01.000]A" },
            ytlrc = new { lyric = "[00:01.000]//" },
            yromalrc = new { lyric = "[00:01.000]jia" }
        });
        Check(fallback.Single().Translation == "A" && fallback[0].Romaji == "jia", "independent timeline fallback");
    }
}
