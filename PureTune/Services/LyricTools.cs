using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal static class LyricTools
{
    internal static string? Key(TrackItem track)
    {
        if (track.Source == MusicSource.QQ && !string.IsNullOrWhiteSpace(track.ExternalId))
            return $"QQ:mid:{track.ExternalId}";
        if (track.CloudSongId > 0) return $"cloud:{track.CloudSongId}";
        return track.Id == 0 ? null : $"{track.Source}:id:{track.Id}";
    }

    internal static int Clamp(int steps) => Math.Clamp(steps, -600, 600);

    // 正值表示延后。仅偏移显示副本，正文、逐字、间奏提示和点击跳转共用一条时间轴。
    internal static List<LyricLine> Shift(List<LyricLine> original, int global, int song)
    {
        var delta = TimeSpan.FromMilliseconds((Clamp(global) + Clamp(song)) * 100);
        if (delta == TimeSpan.Zero) return original;
        return original.Select(line => new LyricLine
        {
            Time = line.Time + delta, Duration = line.Duration, Text = line.Text,
            Translation = line.Translation, Romaji = line.Romaji, HasTimedWords = line.HasTimedWords,
            Words = line.Words.Select(word => new LyricWord
            {
                Start = word.Start + delta, Duration = word.Duration, Text = word.Text
            }).ToList()
        }).ToList();
    }

    // 本地文件不使用曲库 ID。只按公开的曲名、歌手和时长匹配，绝不发送目录路径或文件。
    internal static Task<List<LyricLine>> LocalAsync(TrackItem track, List<LyricLine> sidecar, bool online,
        Func<long, CancellationToken, Task<List<LyricLine>>> fetch,
        Func<string, int, CancellationToken, Task<List<TrackItem>>> search, CancellationToken ct)
    {
        if (!online || sidecar.Count > 0 || track.Artists == "本地音乐") return Task.FromResult(sidecar);
        return CloudLyrics.ResolveAsync(new TrackItem
        {
            Name = track.Name, Artists = track.Artists, DurationMs = track.DurationMs
        }, fetch, search, ct);
    }
}
