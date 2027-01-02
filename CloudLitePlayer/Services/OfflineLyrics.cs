using CloudLitePlayer.Models;
using System.IO;
using System.Text.RegularExpressions;
using Tags = CloudLitePlayer.Services.LyricTags.LocalMusicMetadataReader;

namespace CloudLitePlayer.Services;

internal static partial class OfflineLyrics
{
    [GeneratedRegex(@"<(\d{1,3}):([0-5]\d)(?:[.:](\d{1,3}))?>")]
    private static partial Regex WordMark();
    [GeneratedRegex(@"(?im)^\s*\[offset:\s*([+-]?\d{1,7})\s*\]")]
    private static partial Regex Offset();

    internal static LocalLyrics Read(string path, CancellationToken ct, long duration = 0)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path)) return LocalLyrics.Empty;
        const int limit = 2 * 1024 * 1024;
        string? plain = null;
        string folder = Path.GetDirectoryName(path) ?? "";
        string name = Path.GetFileNameWithoutExtension(path) + ".lrc";
        foreach (var sub in new[] { "", "Lyrics", "lrc" })
        {
            ct.ThrowIfCancellationRequested();
            string file = Path.Combine(folder, sub, name);
            if (!File.Exists(file)) continue;
            try
            {
                using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var length = input.Length;
                if (length is <= 0 or > limit) continue;
                var bytes = new byte[(int)length];
                input.ReadExactly(bytes);
                var raw = Tags.DecodeTextFileBytes(bytes);
                var rows = Parse(raw, duration);
                if (rows.Count > 0) return new(rows, sub.Length == 0 ? "同名 LRC" : sub + " · LRC");
                if (!string.IsNullOrWhiteSpace(raw) && !raw.Contains('\0')) plain ??= raw;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or OverflowException) { }
        }
        ct.ThrowIfCancellationRequested();
        var meta = Tags.TryRead(path, includePicture: false, includeLyrics: true);
        ct.ThrowIfCancellationRequested();
        if (meta?.Lyrics is { Length: > 0 and <= limit } body)
        {
            var rows = Parse(body, duration);
            if (rows.Count > 0) return new(rows, "音频内嵌歌词");
            plain ??= body;
        }
        if (plain == null) return LocalLyrics.Empty;
        var lines = plain.Split(['\r','\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !l.StartsWith('[') && !l.Contains('\0')).Take(4000).ToArray();
        if (lines.Length == 0) return LocalLyrics.Empty;
        double step = duration is > 0 and <= int.MaxValue ? (double)duration / lines.Length : 3500;
        return new(lines.Select((v,i) => new LyricLine { Text = v, Time = TimeSpan.FromMilliseconds(i * step) }).ToList(), "纯文本 · 估算时间");
    }

    internal static List<LyricLine> Parse(string raw, long duration)
    {
        var rows = LrcParser.Parse(raw);
        if (rows.Count == 0) return rows;
        int.TryParse(Offset().Match(raw).Groups[1].Value, out int shift);
        var result = new List<LyricLine>();
        var groups = rows.GroupBy(r => r.Time).ToArray();
        for (int g = 0; g < groups.Length; g++)
        {
            var group = groups[g];
            var first = group.First();
            if (first.Words.Count != 0 || first.IsCredit) { result.AddRange(group); continue; }
            var mark = WordMark();
            var parts = group.Select(r => mark.Replace(r.Text,"").Trim()).Where(s => s.Length > 0).Distinct().ToArray();
            if (parts.Length == 0) continue;
            var time = TimeSpan.FromMilliseconds(Math.Max(0, first.Time.TotalMilliseconds + shift));
            var matches = mark.Matches(first.Text);
            var plain = mark.Replace(first.Text, "");
            int leading = plain.Length - plain.TrimStart().Length;
            List<LyricWord> words = [];
            int offset = 0;
            for (int i = 0; i < matches.Count; i++)
            {
                var m = matches[i];
                if (i == 0) offset = m.Index;
                int from = m.Index + m.Length;
                int to = i+1 < matches.Count ? matches[i+1].Index : first.Text.Length;
                int start = Stamp(m) + shift;
                long end = i+1 < matches.Count ? Stamp(matches[i+1]) + shift :
                    g+1 < groups.Length ? (long)groups[g+1].Key.TotalMilliseconds + shift : duration;
                if (to <= from) continue;
                if (end <= start) end = start + 350;
                int left = Math.Clamp(offset - leading, 0, parts[0].Length);
                int right = Math.Clamp(offset + to - from - leading, 0, parts[0].Length);
                if (right > left && end > 0)
                    words.Add(new(left, right-left, Math.Max(0,start), (int)Math.Min(int.MaxValue,end-Math.Max(0,start))));
                offset += to-from;
            }
            result.Add(new LyricLine { Text = parts[0], Time = time, Translation = string.Join(" / ", parts.Skip(1)), Words = words });
        }
        return result;
    }
    private static int Stamp(Match m) => 60000 * int.Parse(m.Groups[1].Value) +
        1000 * int.Parse(m.Groups[2].Value) + int.Parse(m.Groups[3].Value.PadRight(3,'0'));
}
