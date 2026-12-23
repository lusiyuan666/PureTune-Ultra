using System.IO;
using System.Net.Http;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal enum QqAccess
{
    Unknown, Preview, Denied, RightsRestricted, Network, Expired, Changed, Short, Unverified, DurationMatches
}

// The values in this record may be displayed. Never put an account, a cookie or a media URL in it.
internal readonly record struct ListenSample(QqAccess Access, long DurationMs = 0, long FreeTimeReading = 0)
{
    internal SongAccessIssue? Issue { get; init; }
    internal string Summary => Access switch
    {
        QqAccess.Denied => "本次未授权",
        QqAccess.RightsRestricted => "本曲版权受限",
        QqAccess.Network => "连接失败或超时，请重试",
        QqAccess.Expired => "登录已失效，请重新扫码",
        QqAccess.Changed => "账号或曲目已变，请重新打开",
        QqAccess.Preview => DurationMs > 0 ? $"仅可试听 · {Clock(DurationMs)}" : "仅可试听",
        QqAccess.Short => $"仅检测到短音频 · {Clock(DurationMs)}",
        QqAccess.Unverified => "未能核实音频时长",
        QqAccess.DurationMatches => $"原曲可读 · {Clock(DurationMs)}",
        _ => "没有可核实的播放地址"
    };

    internal static string Clock(long ms) => $"{ms / 60000:00}:{ms / 1000 % 60:00}";
    internal bool CanCompare => Access is QqAccess.Denied or QqAccess.Short or QqAccess.Preview or QqAccess.DurationMatches;
}

// A single explicit user action permits at most one recheck, never playback or ad activity.
internal sealed class ReturnCheck
{
    private long? _armedAt;
    private bool _left;
    public bool Armed => _armedAt.HasValue;
    public bool Timed { get; private set; }
    public void Arm(long now, bool timed = false) { _armedAt = now; Timed = timed; _left = false; }
    public void Leave() => _left = Armed && !Timed;
    public void Clear() { _armedAt = null; _left = false; Timed = false; }
    public int SecondsLeft(long now) => Timed && _armedAt is long start
        ? Math.Clamp((int)((start + 60_000 - now + 999) / 1000), 0, 60) : 0;
    public bool Take(long now, bool activation = true)
    {
        if (_armedAt is not long start) return false;
        long elapsed = now - start;
        // Do not run a forgotten request after sleep or a clock discontinuity.
        if (elapsed < 0 || elapsed > (Timed ? 90_000 : 600_000)) { Clear(); return false; }
        if (Timed ? elapsed < 60_000 : !_left || !activation) return false;
        Clear();
        return true;
    }
}

internal abstract class ListenProbe
{
    private readonly Func<long> _clock;
    protected readonly TrackItem _song;
    protected readonly long _id;
    protected readonly long _duration;
    private readonly bool _vipSong;
    private Uri? _play;
    private long _checkedAt;
    private int _busy;

    protected ListenProbe(TrackItem song, Func<long>? clock)
    {
        _clock = clock ?? (() => Environment.TickCount64);
        _song = song;
        _id = song.Id;
        _duration = song.DurationMs;
        _vipSong = song.Fee == 1;
    }

    internal static bool CanCheck(TrackItem song) => QqListenProbe.Supports(song) || NeteaseListenProbe.Supports(song);
    internal TrackItem Track => _song;
    internal long Now => _clock();
    internal abstract MusicSource Source { get; }
    internal string Brand => Source == MusicSource.QQ ? "QQ" : "网易云";
    internal string Platform => Source == MusicSource.QQ ? "QQ 音乐" : "网易云音乐";
    internal abstract long Revision { get; }
    internal abstract bool SignedIn { get; }
    internal abstract bool Member { get; }
    internal abstract bool ProfileKnown { get; }
    internal abstract bool IsCurrent { get; }
    internal abstract bool LoginExpired { get; }
    internal abstract string? SongPage { get; }
    protected abstract Task<(ListenSample Sample, Uri? Url)> FetchAsync(CancellationToken ct);

    internal bool ForTrack(TrackItem track) => IsCurrent && !LoginExpired && ReferenceEquals(track, _song);
    private bool Fresh() => Now - _checkedAt is >= 0 and < 60000;
    internal bool HasFreshPlayback => _play != null && IsCurrent && !LoginExpired && Fresh();
    internal void DiscardPlayback() => _play = null;
    internal Uri? TakePlayback(TrackItem track)
    {
        var link = Interlocked.Exchange(ref _play, null);
        return ForTrack(track) && Fresh() ? link : null;
    }

    internal async Task<ListenSample> CheckAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _busy, 1) != 0)
            throw new InvalidOperationException("请等待本次检查结束。");
        _play = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        var token = timeout.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!IsCurrent || !CanCheck(_song)) return new(QqAccess.Changed);
            if (LoginExpired) return new(QqAccess.Expired);
            var (sample, url) = await FetchAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!IsCurrent) return new(QqAccess.Changed);
            if (LoginExpired) return new(QqAccess.Expired);
            if (sample.Access == QqAccess.DurationMatches && url != null)
            {
                _checkedAt = Now;
                _play = url;
            }
            return sample;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
        {
            return new(QqAccess.Network);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException or OverflowException)
        {
            return new(QqAccess.Unverified);
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    internal string Report(ListenSample? before, ListenSample? after)
    {
        // Allowlisted fields only. Even the exact track duration and time of day are omitted.
        static string Status(ListenSample? value) => value?.Access switch
        {
            QqAccess.DurationMatches => "时长相符",
            QqAccess.Short => "短音频",
            QqAccess.Denied => "未授权",
            QqAccess.Preview => "仅可试听",
            null => "未检查",
            _ => value.Value.Summary
        };
        string profile = !IsCurrent || LoginExpired ? "会话变化" : !SignedIn ? "游客" :
            Member ? "会员" : ProfileKnown ? "未检测到会员" : "会员状态未核实";
        return $"PureTune v{AppSettings.CurrentAppVersion} · {Brand} 免费听歌验证 · 标准音质\n" +
            $"账号类别 {profile} / 曲目 VIP 标记 {(_vipSong ? "有" : "无")}\n" +
            $"首次 {Status(before)} / 复查 {Status(after)}\n" +
            "只对比原曲的可读性，未核验广告领取或剩余时长。";
    }

    internal string Explain(ListenSample before, ListenSample? after)
    {
        if (!IsCurrent || before.Access == QqAccess.Changed || after?.Access == QqAccess.Changed)
            return "账号或曲目变了，请关闭后重做检查。";
        if (LoginExpired || before.Access == QqAccess.Expired || after?.Access == QqAccess.Expired)
            return $"请关闭窗口，在左下角重新登录 {Platform}。";
        var current = after ?? before;
        if (current.Access != QqAccess.DurationMatches && current.Issue is { Priority: >= 6 } issue)
            return issue.Detail;
        if (current.Access == QqAccess.Network) return "连接失败，请检查网络后重试。暂时无法判断这首歌能否播放。";
        if (current.Access == QqAccess.RightsRestricted) return $"{Platform}提示本曲有版权限制，领取时长不一定能解除限制。";
        if (current.Access == QqAccess.Unverified)
            return _duration is < 45_000 or > 86_400_000
                ? "曲目时长未知、短于 45 秒或超过 24 小时，无法可靠区分原曲和试听。"
                : "暂时无法核实原曲时长，请稍后重试或在官方 App 核对。";
        if (current.Access == QqAccess.Unknown) return $"{Platform}未返回可核实的播放地址。请稍后重试。";
        if (!SignedIn) return current.Access == QqAccess.DurationMatches
            ? "游客也可以播放这首原曲。若要核对免费听歌权益，请先登录手机上的同一账号。"
            : $"当前是游客。请在左下角登录与手机相同的 {Platform}账号，再核对免费听歌权益。";
        if (before.Access == QqAccess.DurationMatches && current.Access is QqAccess.Denied or QqAccess.Short or QqAccess.Preview)
            return "首次检查能获取原曲，本次授权已发生变化。请核对官方 App 的计时和歌曲状态。";
        if (Member) return "当前账号显示有会员。即使原曲可播，也不能证明免费时长生效。";
        if (!ProfileKnown) return "未能核实会员状态。可对比本曲两次结果，无法判断授权来源。";
        if (!_vipSong) return "曲目未标记 VIP。当前结果只说明这首歌的播放情况，无法判断是否使用了免费时长。";
        if (before.Access == QqAccess.DurationMatches) return "首次检查已能读取原曲，无法判断免费时长是否带来变化。";
        if (!before.CanCompare) return "首次结果不足以比较。请先重试，或换一首受限歌曲。";
        if (after == null) return "当前只能试听或暂时无法播放。领取时长后，可手动复查或选择自动复查一次。";
        return after.Value.Access switch
        {
            QqAccess.DurationMatches => before.Access is QqAccess.Short or QqAccess.Preview
                ? "短音频已变为与原曲等长的音频。无法确定授权来源，请实际播放核实。"
                : $"时长已吻合，无法确定授权来源。请点「播放{Brand}原曲」。",
            QqAccess.Denied or QqAccess.Short or QqAccess.Preview => "本次仍未取得原曲。请确认两端账号相同。免费时长可能仅在官方 App 生效。",
            _ => "本次复查结果不确定。请检查网络或登录状态后重试。"
        };
    }
}
