using System.IO;
using System.Net.Http;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal enum QqAccess
{
    Unknown, Denied, RightsRestricted, Network, Expired, Changed, Short, Unverified, DurationMatches
}

// The values in this record may be displayed. Never put an account, a cookie or a media URL in it.
internal readonly record struct ListenSample(QqAccess Access, long DurationMs = 0)
{
    internal string Summary => Access switch
    {
        QqAccess.Denied => "QQ 未授权本次播放",
        QqAccess.RightsRestricted => "QQ 提示版权受限",
        QqAccess.Network => "连接失败或超时，请重试",
        QqAccess.Expired => "登录已失效，请重新扫码",
        QqAccess.Changed => "账号或曲目已变，请重新打开",
        QqAccess.Short => $"仅检测到短音频 · {Clock(DurationMs)}",
        QqAccess.Unverified => "未能核实音频时长",
        QqAccess.DurationMatches => $"原曲可读 · {Clock(DurationMs)}",
        _ => "没有可核实的播放地址"
    };

    internal static string Clock(long ms) => $"{ms / 60000:00}:{ms / 1000 % 60:00}";
    internal bool CanCompare => Access is QqAccess.Denied or QqAccess.Short or QqAccess.DurationMatches;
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

internal sealed class QqListenProbe
{
    private readonly QQMusicApiClient _client;
    private readonly HttpClient? _transport;
    private readonly TrackItem _song;
    private readonly Func<long> _clock;
    internal long Now => _clock();
    private readonly long _id;
    private readonly string _mid;
    private readonly string _media;
    private readonly long _duration;
    private readonly long _generation;
    private readonly string _account;
    private readonly bool _hasCookie;
    private readonly bool _member;
    private readonly bool _synced;
    private readonly bool _vipSong;
    private Uri? _play;
    private long _checkedAt;
    private int _busy;
    internal bool SignedIn => _account.Length != 0 && _hasCookie;
    internal bool Member => _member || _client.IsVip;
    internal bool ProfileKnown => _synced && _client.HasHomeProfile;
    internal bool IsCurrent => _generation == _client.LoginGeneration && _account == _client.AccountId &&
        _hasCookie == _client.HasCookie && _song.Source == MusicSource.QQ && _song.Id == _id && _song.ExternalId == _mid &&
        (_song.MediaMid ?? "") == _media && _song.DurationMs == _duration;
    internal bool LoginExpired => _client.NeedsLogin;

    internal QqListenProbe(QQMusicApiClient client, TrackItem song, HttpClient? transport = null, Func<long>? clock = null)
    {
        _client = client;
        _transport = transport;
        _clock = clock ?? (() => Environment.TickCount64);
        _song = song;
        _id = song.Id;
        _mid = song.ExternalId;
        _media = song.MediaMid ?? "";
        _duration = song.DurationMs;
        _vipSong = song.Fee == 1;
        _generation = client.LoginGeneration;
        _account = client.AccountId;
        _hasCookie = client.HasCookie;
        _member = client.IsVip;
        _synced = client.HasHomeProfile;
    }

    internal static bool Supports(TrackItem song) =>
        song.Source == MusicSource.QQ && ValidId(song.ExternalId) &&
        (string.IsNullOrEmpty(song.MediaMid) || ValidId(song.MediaMid));
    internal static bool ValidId(string? mid) =>
        mid is { Length: > 0 and <= 64 } && mid.All(char.IsAsciiLetterOrDigit);

    internal bool ForTrack(TrackItem track) => IsCurrent && !LoginExpired && ReferenceEquals(track, _song);
    private bool Fresh() => Now - _checkedAt is >= 0 and < 60000;
    internal bool HasFreshPlayback => _play != null && IsCurrent && !LoginExpired && Fresh();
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
            if (!IsCurrent || !Supports(_song)) return new(QqAccess.Changed);
            if (LoginExpired || (_hasCookie && !SignedIn)) return new(QqAccess.Expired);
            var (sample, url) = await _client.CheckQqStandardAsync(_mid, _media, _duration,
                () => IsCurrent && !LoginExpired, _transport, token).ConfigureAwait(false);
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
        finally { Volatile.Write(ref _busy, 0); }
    }

    internal string? SongPage => IsCurrent && ValidId(_mid)
        ? $"https://y.qq.com/n/ryqq/songDetail/{_mid}" : null;

    internal string Report(ListenSample? before, ListenSample? after)
    {
        // Allowlisted fields only. Even the exact track duration and time of day are omitted.
        static string Status(ListenSample? value) => value?.Access switch
        {
            QqAccess.DurationMatches => "时长相符",
            QqAccess.Short => "短音频",
            null => "未检查",
            _ => value.Value.Summary
        };
        string profile = !IsCurrent || LoginExpired ? "会话变化" : !SignedIn ? "游客" :
            Member ? "会员" : ProfileKnown ? "未检测到会员" : "会员状态未核实";
        return $"PureTune v{AppSettings.CurrentAppVersion} · QQ 免费听歌验证 · 标准音质\n" +
            $"账号类别 {profile} / 曲目 VIP 标记 {(_vipSong ? "有" : "无")}\n" +
            $"首次 {Status(before)} / 复查 {Status(after)}\n" +
            "只对比原曲的可读性，未核验广告领取或剩余时长。";
    }

    internal string Explain(ListenSample before, ListenSample? after)
    {
        if (!IsCurrent || before.Access == QqAccess.Changed || after?.Access == QqAccess.Changed)
            return "账号或曲目变了，请关闭后重做检查。";
        if (LoginExpired || before.Access == QqAccess.Expired || after?.Access == QqAccess.Expired)
            return "请关闭窗口，在左下角重新登录 QQ 音乐。";
        var current = after ?? before;
        if (current.Access == QqAccess.Network) return "连接失败，请检查网络后重试。暂时无法判断这首歌能否播放。";
        if (current.Access == QqAccess.RightsRestricted) return "QQ 音乐提示本曲有版权限制，领取时长不一定能解除限制。";
        if (current.Access == QqAccess.Unverified)
            return _duration is < 45_000 or > 86_400_000
                ? "曲目时长未知、短于 45 秒或超过 24 小时，无法可靠区分原曲和试听。"
                : "暂时无法核实原曲时长，请稍后重试或在官方 App 核对。";
        if (current.Access == QqAccess.Unknown) return "QQ 音乐未返回可核实的播放地址。请稍后重试。";
        if (!SignedIn) return current.Access == QqAccess.DurationMatches
            ? "游客也可以播放这首原曲。若要核对免费听歌权益，请先登录手机上的同一账号。"
            : "当前是游客。请在左下角登录与手机相同的 QQ 音乐账号，再核对免费听歌权益。";
        if (before.Access == QqAccess.DurationMatches && current.Access is QqAccess.Denied or QqAccess.Short)
            return "首次检查能获取原曲，本次授权已发生变化。请核对官方 App 的计时和歌曲状态。";
        if (Member) return "当前账号显示有会员。即使原曲可播，也不能证明免费时长生效。";
        if (!ProfileKnown) return "未能核实会员状态。可对比本曲两次结果，无法判断授权来源。";
        if (!_vipSong) return "曲目未标记 VIP。当前结果只说明这首歌的播放情况，无法判断是否使用了免费时长。";
        if (before.Access == QqAccess.DurationMatches) return "首次检查已能读取原曲，无法判断免费时长是否带来变化。";
        if (!before.CanCompare) return "首次结果不足以比较。请先重试，或换一首受限歌曲。";
        if (after == null) return "当前只能试听或暂时无法播放。领取时长后，可手动复查或选择自动复查一次。";
        return after.Value.Access switch
        {
            QqAccess.DurationMatches => before.Access == QqAccess.Short
                ? "短音频已变为与原曲等长的音频。无法确定授权来源，请实际播放核实。"
                : "时长已吻合，无法确定授权来源。请点「播放 QQ 原曲」。",
            QqAccess.Denied or QqAccess.Short => "本次仍未取得原曲。请确认两端账号相同。免费时长可能仅在官方 App 生效。",
            _ => "本次复查结果不确定。请检查网络或登录状态后重试。"
        };
    }
}

public sealed partial class QQMusicApiClient
{
    // Same standard files and transports as the player. No enhanced formats, other providers,
    // stored playback URLs, progress reports, claims or ad endpoints.
    internal async Task<(ListenSample Sample, Uri? Url)> CheckQqStandardAsync(
        string mid, string hint, long duration, Func<bool> current, HttpClient? cdn, CancellationToken ct)
    {
        if (duration is < 45_000 or > 86_400_000) return (new(QqAccess.Unverified), null);
        var meta = await ResolveSongFileMetaAsync(mid, hint, ct).ConfigureAwait(false);
        var fileId = !string.IsNullOrEmpty(meta?.MediaMid) ? meta.MediaMid : hint.Length > 0 ? hint : mid;
        if (!QqListenProbe.ValidId(fileId) || (hint.Length > 0 && hint != fileId))
            return (new(QqAccess.Unverified), null);
        bool denied = false, failed = false, ambiguous = false;
        var m4a = $"C400{fileId}.m4a";
        var mp3 = $"M500{fileId}.mp3";
        var candidates = new List<(string?, bool)>();
        var triedFiles = new HashSet<string>(StringComparer.Ordinal);
        if (HasCookie)
        {
            if (meta?.Size128 > 1) candidates.Add((mp3, false));
            candidates.Add((m4a, false));
        }
        candidates.Add((null, true));
        candidates.Add((m4a, true));
        if (meta?.Size128 > 1) candidates.Add((mp3, true));

        foreach (var (file, web) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (!current()) return (new(QqAccess.Changed), null);
            var (url, code) = await RequestVkeyAsync(mid, file, web, ct, strict: true).ConfigureAwait(false);
            if (!current()) return (new(QqAccess.Changed), null);
            if (code == -1314) return (new(QqAccess.RightsRestricted), null);
            if (code == NetworkUnavailable) { failed = true; continue; }
            if (code == 104003) { denied = true; continue; }
            if (code != 0 || string.IsNullOrEmpty(url)) continue;
            if (!QqMediaCheck.TryAddress(url, fileId, out var uri))
            {
                ambiguous = true;
                continue;
            }
            if (!triedFiles.Add(uri.AbsolutePath)) continue;
            var sample = await QqMediaCheck.MeasureAsync(uri, duration, meta?.Size128 ?? 0, cdn, ct)
                .ConfigureAwait(false);
            if (sample.Access == QqAccess.Unverified && uri.AbsolutePath.EndsWith(".mp3", StringComparison.Ordinal))
            {
                ambiguous = true;
                continue;
            }
            return (sample, sample.Access == QqAccess.DurationMatches ? uri : null);
        }
        if (denied && HasCookie && current()) await CheckPlaybackLoginAsync(ct).ConfigureAwait(false);
        return (new(failed ? QqAccess.Network : ambiguous ? QqAccess.Unverified :
            denied ? QqAccess.Denied : QqAccess.Unknown), null);
    }
}
