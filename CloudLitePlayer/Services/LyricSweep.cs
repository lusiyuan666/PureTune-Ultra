using System.Globalization;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// Only used when a whole track has no provider word timings. Never store
// inferred values in a provider cache, or split an emoji / combining mark.
internal static class LyricSweep
{
    internal static List<LyricLine> Create(List<LyricLine> original, long songLength, bool enabled)
    {
        if (!enabled || original.Count == 0 || original.Any(l => l.Words.Count > 0)) return original;
        var result = new List<LyricLine>(original.Count);
        for (int i = 0; i < original.Count; i++)
        {
            var line = original[i];
            if (line.IsCredit)
            {
                result.Add(line);
                continue;
            }
            int start = (int)line.Time.TotalMilliseconds;
            long end = i + 1 < original.Count ? (long)original[i + 1].Time.TotalMilliseconds : songLength;
            var indices = StringInfo.ParseCombiningCharacters(line.Text);
            var tokens = new List<(int Start, int Length)>(indices.Length);
            int latin = -1;
            for (int j = 0; j < indices.Length; j++)
            {
                int offset = indices[j];
                int limit = j + 1 < indices.Length ? indices[j + 1] : line.Text.Length;
                char ch = line.Text[offset];
                bool group = char.IsAsciiLetterOrDigit(ch) || ch == '\'';
                if (group && latin >= 0) tokens[^1] = (latin, limit - latin);
                else if (!char.IsWhiteSpace(ch)) tokens.Add((offset, limit - offset));
                latin = group ? (latin >= 0 ? latin : offset) : -1;
            }
            int span = Math.Clamp(tokens.Count * 520, 1800, 8500);
            if (end > 0) span = (int)Math.Min(end - start, span);
            var words = new List<LyricWord>(tokens.Count);
            if (span >= Math.Max(180, tokens.Count))
            {
                for (int j = 0; j < tokens.Count; j++)
                {
                    int from = span * j / tokens.Count;
                    int until = span * (j + 1) / tokens.Count;
                    words.Add(new LyricWord(tokens[j].Start, tokens[j].Length, start + from, until - from));
                }
            }
            result.Add(new LyricLine { Time = line.Time, Text = line.Text, Words = words,
                Translation = line.Translation, Romanization = line.Romanization });
        }
        return result;
    }
}
