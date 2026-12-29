using System.Windows.Controls;
using System.Windows.Media;
using CloudLitePlayer.Models;

namespace CloudLitePlayer;

// 只修改当前行的 TextEffects，保留原 Text 绑定、换行和字体。
internal sealed class DesktopWordHighlight
{
    private static readonly Brush[] Levels = Enumerable.Range(0, 17).Select(i =>
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)(127 + i * 8), 255, 255, 255));
        brush.Freeze();
        return (Brush)brush;
    }).ToArray();

    private TextBlock? _target;
    private readonly List<(LyricWord Word, TextEffect Effect)> _spans = [];
    public bool IsAttached => _target != null;

    public static bool Enabled(string mode, bool follow, bool game, LyricLine line)
        => !game && line.Words.Count is > 0 and <= 512 && mode switch
        {
            "Follow" => follow,
            "Smart" => true,
            "Timed" => line.HasTimedWords,
            _ => false
        };

    public void Attach(TextBlock target, LyricLine line)
    {
        Clear();
        _target = target;
        // 仅在词与原文能完整对齐时着色。保留单词间的空格，避免截断代理对。
        int cursor = 0;
        foreach (var word in line.Words)
        {
            string token = word.Text.Trim();
            if (token.Length == 0) continue;
            while (cursor < target.Text.Length && char.IsWhiteSpace(target.Text[cursor])) cursor++;
            if (char.IsLowSurrogate(token[0]) || char.IsHighSurrogate(token[^1])
                || !target.Text.AsSpan(cursor).StartsWith(token, StringComparison.Ordinal))
            {
                _spans.Clear();
                return;
            }
            _spans.Add((word, new TextEffect(null, Levels[0], null, cursor, token.Length)));
            cursor += token.Length;
        }
        if (!target.Text.AsSpan(cursor).Trim().IsEmpty)
        {
            _spans.Clear();
            return;
        }
        target.TextEffects = new TextEffectCollection(_spans.Select(s => s.Effect));
    }

    public void Paint(TimeSpan position)
    {
        foreach (var (word, effect) in _spans)
        {
            double fraction = word.Duration > TimeSpan.Zero
                ? (position.TotalMilliseconds - word.Start.TotalMilliseconds) / word.Duration.TotalMilliseconds
                : position >= word.Start ? 1 : 0;
            var brush = Levels[(int)(Math.Clamp(fraction, 0, 1) * (Levels.Length - 1))];
            if (effect.Foreground != brush) effect.Foreground = brush;
        }
    }

    public void Clear()
    {
        _target?.ClearValue(TextBlock.TextEffectsProperty);
        _target = null;
        _spans.Clear();
    }
}
