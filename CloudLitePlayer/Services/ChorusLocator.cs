using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal static class ChorusLocator
{
    internal static bool InRange(long startMs, long durationMs) =>
        startMs > 1000 && startMs < durationMs - 2000;

    // A repeated stanza is a hint, never a provider timestamp. Bound work on malformed LRC files.
    internal static long? Estimate(IReadOnlyList<LyricLine> lines, long durationMs)
    {
        if (durationMs < 45000 || lines.Count is < 6 or > 1600) return null;
        var rows = lines.Where(l => l.Time.TotalMilliseconds > 0 && l.Time.TotalMilliseconds < durationMs &&
                l.Text.Length is > 0 and <= 512)
            .Select(l => (Ms: (long)l.Time.TotalMilliseconds,
                Text: new string(l.Text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray())))
            .Where(l => l.Text.Length >= 2).ToArray();

        var index = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        int best = 0;
        long? start = null;
        for (int j = 0; j < rows.Length; j++)
        {
            if (!index.TryGetValue(rows[j].Text, out var previous))
                index.Add(rows[j].Text, previous = []);
            foreach (int i in previous)
            {
                long first = rows[i].Ms;
                if (first < 10000 || first > durationMs * .65 || rows[j].Ms - first < 24000 || j - i < 3) continue;
                if (i > 0 && rows[i-1].Text == rows[j-1].Text && first - rows[i-1].Ms < 10000) continue;
                int count = 0, letters = 0;
                HashSet<string> distinct = [];
                while (count < 12 && i + count < j && j + count < rows.Length)
                {
                    var a = rows[i + count];
                    var b = rows[j + count];
                    if (a.Text != b.Text || Math.Abs((a.Ms - first) - (b.Ms - rows[j].Ms)) > 3800 ||
                        (count > 0 && (a.Ms - rows[i + count - 1].Ms is <= 0 or > 11500 ||
                                       b.Ms - rows[j + count - 1].Ms is <= 0 or > 11500))) break;
                    if (distinct.Add(a.Text)) letters += a.Text.Length;
                    count++;
                }
                if (distinct.Count < 3 || letters < 12 || rows[i + count - 1].Ms - first < 4000) continue;
                int score = count * 8 + distinct.Count * 4 - (int)(Math.Abs((double)first / durationMs - .33) * 20);
                if (score > best) { best = score; start = first; }
            }
            if (previous.Count < 10) previous.Add(j);
        }
        if (start != null) return start;

        // Some songs switch language between choruses. Require the same four-line metre
        // three times with near-identical timing, never a single pair of similar verses.
        var patterns = new Dictionary<(int, int, int, int), (int First, int Last, int Count)>();
        for (int i = 0; i + 3 < rows.Length; i++)
        {
            long time = rows[i].Ms;
            var meter = (rows[i].Text.Length, rows[i+1].Text.Length, rows[i+2].Text.Length, rows[i+3].Text.Length);
            if (time < 15000 || rows[i+3].Ms - time is < 7000 or > 30000 ||
                meter.Item1 + meter.Item2 + meter.Item3 + meter.Item4 < 20 ||
                (meter.Item1 == meter.Item2 && meter.Item3 == meter.Item4)) continue;
            if (!patterns.TryGetValue(meter, out var seen))
            {
                if (time < durationMs * .55) patterns.Add(meter, (i, i, 1));
                continue;
            }
            if (i - seen.Last < 4 || time - rows[seen.Last].Ms < 26000) continue;
            int k = 1;
            for (; k < 4; k++)
            {
                long gap = rows[i+k].Ms - rows[i+k-1].Ms;
                long earlier = rows[seen.First+k].Ms - rows[seen.First+k-1].Ms;
                if (gap is < 800 or > 12000 || Math.Abs(gap - earlier) > 900) break;
            }
            if (k != 4) continue;
            if (seen.Count == 2) return rows[seen.First].Ms;
            patterns[meter] = (seen.First, i, seen.Count + 1);
        }
        return null;
    }
}
