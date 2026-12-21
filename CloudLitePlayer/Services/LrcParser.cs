using System.Text;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public static partial class LrcParser
{
    [GeneratedRegex(@"\[([0-9]{1,2}):([0-9]{2})(?:[\.:]([0-9]{1,3}))?\]")]
    private static partial Regex TimestampRegex();

    [GeneratedRegex(@"(?m)^\[(\d+),\d+\]([^\r\n]*)")]
    private static partial Regex QrcRow();

    [GeneratedRegex(@"\((\d+),(\d+)\)")]
    private static partial Regex QrcWordTime();

    public static List<LyricLine> Parse(string? lrc, string? tlyric = null, string? romanization = null)
    {
        var body = ParseBody(lrc, tlyric, romanization);
        if (lrc?.Contains('{') != true) return body;
        var credits = new NeteaseCredits();
        credits.Read(lrc);
        return credits.Merge(body);
    }

    internal static List<LyricLine> ParseBody(string? lrc, string? tlyric = null, string? romanization = null)
    {
        var result = ParseTimedLines(lrc);
        if (result.Count == 0)
        {
            result = ParseSingle(lrc, isTranslation: false)
                .Select(entry => new LyricLine { Time = entry.Time, Text = entry.Text }).ToList();
        }
        if (result.Count == 0) return [];

        var transEntries = ParseAuxiliary(tlyric);
        var phonetics = ParseAuxiliary(romanization);
        int transCursor = 0, phoneticCursor = 0;
        foreach (var line in result)
        {
            line.Translation = MatchedLine(transEntries, line.Time, ref transCursor);
            line.Romanization = MatchedLine(phonetics, line.Time, ref phoneticCursor);
        }
        return result;
    }

    // QRC puts time after each token. YRC puts (start,duration,flags)
    // before it. Both use absolute milliseconds and UTF-16 text offsets.
    [GeneratedRegex(@"\((\d+),(\d+),-?\d+\)")]
    private static partial Regex YrcWordTime();

    private static List<LyricLine> ParseTimedLines(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !raw.Contains(',')) return [];
        int attribute = raw.IndexOf("LyricContent=\"", StringComparison.Ordinal);
        if (attribute >= 0)
        {
            int start = attribute + "LyricContent=\"".Length;
            int end = raw.IndexOf('"', start);
            if (end >= start) raw = raw[start..end];
        }
        raw = raw.TrimStart('\uFEFF').Replace("&#10;", "\n").Replace("&#13;", "\r").Replace('\r', '\n');
        var lines = new List<LyricLine>();
        foreach (Match row in QrcRow().Matches(raw))
        {
            if (!int.TryParse(row.Groups[1].ValueSpan, out int ms)) continue;
            string content = row.Groups[2].Value;
            var text = new StringBuilder();
            var words = new List<LyricWord>();
            void Append(string part, Match? tag)
            {
                string token = System.Net.WebUtility.HtmlDecode(part);
                if (text.Length == 0) token = token.TrimStart();
                int offset = text.Length + token.Length - token.TrimStart().Length;
                text.Append(token);
                int length = token.Trim().Length;
                if (tag != null && length > 0 && int.TryParse(tag.Groups[1].ValueSpan, out int start) &&
                    int.TryParse(tag.Groups[2].ValueSpan, out int duration) && duration > 0)
                    words.Add(new LyricWord(offset, length, start, duration));
            }
            bool prefix = YrcWordTime().IsMatch(content);
            Match? last = null;
            int cursor = 0;
            foreach (Match time in (prefix ? YrcWordTime() : QrcWordTime()).Matches(content))
            {
                Append(content[cursor..time.Index], prefix ? last : time);
                cursor = time.Index + time.Length;
                last = time;
            }
            Append(content[cursor..], prefix ? last : null);
            string value = text.ToString().TrimEnd();
            if (string.IsNullOrWhiteSpace(value) || value is "/" or "//") continue;
            lines.Add(new LyricLine { Time = TimeSpan.FromMilliseconds(ms), Text = value, Words = words });
        }
        return lines.OrderBy(line => line.Time).ToList();
    }

    private static string MatchedLine(List<(TimeSpan Time, string Text)> lines, TimeSpan time, ref int cursor)
    {
        while (cursor < lines.Count && (time - lines[cursor].Time).TotalMilliseconds > 400)
            cursor++;

        double closest = 401;
        string match = "";
        for (int j = cursor; j < lines.Count; j++)
        {
            double diff = Math.Abs((lines[j].Time - time).TotalMilliseconds);
            if (diff > 400) break;
            if (diff >= closest) continue;
            closest = diff;
            match = lines[j].Text;
        }
        return match;
    }

    private static List<(TimeSpan Time, string Text)> ParseAuxiliary(string? raw)
    {
        var timed = ParseTimedLines(raw);
        return timed.Count > 0 ? timed.Select(line => (line.Time, line.Text)).ToList() : ParseSingle(raw, isTranslation: true);
    }

    private static List<(TimeSpan Time, string Text)> ParseSingle(string? raw, bool isTranslation)
    {
        var list = new List<(TimeSpan, string)>();
        if (string.IsNullOrWhiteSpace(raw))
            return list;

        var lines = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            if (TrimRecord(line).StartsWith("{")) continue;
            var matches = TimestampRegex().Matches(line);
            if (matches.Count == 0)
                continue;

            var text = TimestampRegex().Replace(line, string.Empty).Trim();
            if (string.IsNullOrEmpty(text))
                continue;

            // QQ 音乐译文里常用 "//" 占空行（如词曲信息行），过滤掉避免显示无意义的 "//"
            if (isTranslation && (text == "//" || text == "/"))
                continue;

            foreach (Match m in matches)
            {
                int min = int.Parse(m.Groups[1].ValueSpan);
                int sec = int.Parse(m.Groups[2].ValueSpan);
                int ms = 0;
                if (m.Groups[3].Success)
                {
                    var frac = m.Groups[3].ValueSpan;
                    ms = frac.Length switch
                    {
                        1 => int.Parse(frac) * 100,
                        2 => int.Parse(frac) * 10,
                        _ => int.Parse(frac[..3])
                    };
                }
                list.Add((new TimeSpan(0, 0, min, sec, ms), text));
            }
        }

        return list.OrderBy(entry => entry.Item1).ToList();
    }
}
