using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);
static LyricLine Line(int start, int duration = 0, bool real = true) => new()
{
    Time = Ms(start), HasTimedWords = duration > 0 && real,
    Words = duration > 0 ? [new LyricWord { Start = Ms(start), Duration = Ms(duration) }] : []
};

static void Check(LyricLine[] lines, int ms, int expected)
{
    var cues = LyricCues.Build(lines);
    // 模拟主歌词和桌面歌词从不同位置前进、后退或重新绑定。
    for (int current = -1; current <= lines.Length; current++)
        if (LyricCues.Find(cues, Ms(ms), current) != expected)
            throw new Exception($"at {ms}ms from {current}, expected {expected}");
}

Check([], 0, -1);
Check([Line(1000)], 879, -1);
Check([Line(1000)], 880, 0);
LyricLine[] tail = [Line(9000, 980), Line(10000)];
Check(tail, 9880, 0);
Check(tail, 9979, 0);
Check(tail, 9980, 1);
Check([Line(9000, 500), Line(10000)], 9880, 1);
Check([Line(9000, 1000, false), Line(10000)], 9880, 1);
Check([Line(9000, 1100), Line(10000)], 9999, 0);
Check([Line(9000, 1100), Line(10000)], 10000, 1);
Check([Line(9000, 1100), Line(10000), Line(10010)], 10000, 1);
Check([Line(9000, 1100), Line(10000), Line(10000)], 10000, 2);
Check([Line(9000, 1100), Line(10000), Line(10010)], 10009, 1);
Console.WriteLine("PASS 13 cue cases, including stale indices and backward seeks");
