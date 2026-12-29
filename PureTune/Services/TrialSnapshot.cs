using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// 仅记录单曲结果，禁止把一次成功扩展成整个账号的免费时长。
internal sealed record TrialSnapshot(PlaybackCacheKey Key, string Account, TrackItem Track, DateTimeOffset At,
    bool Playable = false)
{
    internal bool IsValid(string? account, bool current, DateTimeOffset now) =>
        current && account != null && Account == account && now >= At && now - At < TimeSpan.FromMinutes(5);

    internal static bool InScope(int mode, MusicSource source, MusicSource active) =>
        source is MusicSource.Netease or MusicSource.QQ &&
        (mode == 2 || mode == 1 && source == active);

    internal static bool MayNotify(int mode, MusicSource source, MusicSource active, bool paid, bool verified) =>
        verified && !paid && InScope(mode, source, active);

    internal static bool IsPreview(long expectedMs, double actualSeconds) =>
        expectedMs > 60000 && actualSeconds is >= 25 and <= 35;

    internal static bool IsFull(long expectedMs, double actualSeconds) =>
        expectedMs > 60000 && actualSeconds > 35 && Math.Abs(actualSeconds - expectedMs / 1000d) <= 3;
}
