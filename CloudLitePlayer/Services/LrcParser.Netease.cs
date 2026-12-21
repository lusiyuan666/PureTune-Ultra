using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public static partial class LrcParser
{
    // NetEase supplies credits as individual JSON records interleaved with LRC/YRC.
    // Keep them out of word timing and translation matching, then merge by time.
    internal sealed class NeteaseCredits
    {
        private readonly List<(int Ms, string Text, bool Intro)> _rows = [];

        public void Read(string? source)
        {
            if (string.IsNullOrWhiteSpace(source) || !source.Contains('{')) return;
            bool intro = true;
            foreach (var raw in source.AsSpan().EnumerateLines())
            {
                var line = TrimRecord(raw);
                if (line.Length > 1 && line[0] == '[' && char.IsAsciiDigit(line[1])) intro = false;
                if (line.IsEmpty || line[0] != '{' || line.Length > 65536) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line.ToString(), new JsonDocumentOptions { MaxDepth = 16 });
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("t", out var time) ||
                        !root.TryGetProperty("c", out var chunks) || chunks.ValueKind != JsonValueKind.Array ||
                        !int.TryParse(time.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms)) continue;

                    var text = new StringBuilder();
                    foreach (var chunk in chunks.EnumerateArray())
                        if (chunk.ValueKind == JsonValueKind.Object && chunk.TryGetProperty("tx", out var token) &&
                            token.ValueKind == JsonValueKind.String)
                            text.Append(token.GetString());

                    var value = text.ToString().Trim();
                    if (value.Length > 0) _rows.Add((Math.Max(0, ms), value, intro));
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    // Invalid JSON or an unpaired Unicode escape only affects this record.
                }
            }
        }

        // Some word-timed tracks only carry credits as ordinary timestamped lines in the LRC.
        public void ReadLrcCredits(string? lrc)
        {
            if (string.IsNullOrEmpty(lrc) || !CreditLabel().IsMatch(lrc)) return;
            bool intro = true;
            foreach (var (time, text) in ParseSingle(lrc, isTranslation: false))
            {
                if (CreditLabel().Match(text) is { Success: true, Index: 0 })
                    _rows.Add(((int)time.TotalMilliseconds, text, intro));
                else intro = false;
            }
        }

        private static string Key(string text) =>
            new string(text.Where(c => !char.IsWhiteSpace(c)).ToArray()).Replace('：', ':');

        public List<LyricLine> Merge(List<LyricLine> body)
        {
            if (_rows.Count == 0) return body;
            var seen = new HashSet<string>(body.Select(l => Key(l.Text)), StringComparer.OrdinalIgnoreCase);
            var credits = new List<LyricLine>();
            foreach (var row in _rows)
            {
                if (!seen.Add(Key(row.Text))) continue;
                var time = TimeSpan.FromMilliseconds(row.Ms);
                // An immediate vocal may start earlier in YRC. Keep all pre-roll rows
                // scrollable, but let the sung line win ties in FindActiveLyric.
                if (row.Intro && body.Count > 0 && time > body[0].Time) time = body[0].Time;
                credits.Add(new LyricLine { Time = time, Text = row.Text, IsCredit = true });
            }
            return credits.Count == 0 ? body : credits.Concat(body).OrderBy(l => l.Time).ToList();
        }
    }

    [GeneratedRegex(@"(?:^|\])[ \t]*(?:作[词詞曲]|词曲|詞曲|[词詞曲]|[编編]曲|制作人|製作人|作词作曲|作詞作曲|" +
        @"[录錄]音|混音|[录錄]音室|混音室|录音工程师|混音工程师|母带|监制|和声|和声编写|吉他|贝斯|鼓|钢琴|弦乐|OP|SP|" +
        @"Lyrics? by|Composed by|Arranged by|Lyricist|Composer)[ \t]*[:：]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreditLabel();

    private static ReadOnlySpan<char> TrimRecord(ReadOnlySpan<char> line) => line.TrimStart().TrimStart('\uFEFF').TrimStart();
}
