using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal static class LyricCues
{
    // 主窗口和桌面歌词共用预计算的换行时刻，不改动原始歌词或点击跳转的目标。
    internal static TimeSpan[] Build(IReadOnlyList<LyricLine> lines)
    {
        var lead = TimeSpan.FromMilliseconds(120);
        var cues = new TimeSpan[lines.Count];
        for (int i = 0; i < lines.Count; i++)
        {
            var start = lines[i].Time;
            cues[i] = start - lead;
            if (i == 0) continue;

            var previous = lines[i - 1];
            if (start == previous.Time)
            {
                cues[i] = cues[i - 1];
                continue;
            }

            // 前一句不足 120 毫秒时不再预滚，避免点击一行直接跳到下一行。
            if (cues[i] <= previous.Time)
            {
                cues[i] = start;
                continue;
            }
            if (previous.HasTimedWords && previous.Words.Count > 0)
            {
                var last = previous.Words[^1];
                var end = last.Start + last.Duration;
                if (end > cues[i]) cues[i] = end < start ? end : start;
            }
        }
        return cues;
    }

    internal static int Find(TimeSpan[] cues, TimeSpan position, int current)
    {
        if (current >= 0 && current < cues.Length && cues[current] <= position &&
            (current + 1 == cues.Length || cues[current + 1] > position))
            return current;

        int lo = 0, hi = cues.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (cues[mid] <= position) lo = mid + 1;
            else hi = mid;
        }
        return lo - 1;
    }
}
