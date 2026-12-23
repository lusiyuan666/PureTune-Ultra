using System.Text.Json;

namespace CloudLitePlayer.Services;

// Display only fixed descriptions. Never retain server text, signed URLs or account data.
// A missing address, a VIP flag or an HTTP 404 alone cannot establish a takedown.
internal sealed record SongAccessIssue(string Title, string Detail, int Priority = 1)
{
    internal static readonly SongAccessIssue Unknown = new("原因未明", "平台没有返回完整音源，也没有说明原因。稍后可重试。");
    internal static readonly SongAccessIssue Trial = new("仅试听", "平台只返回了试听片段，未取得整首音频。", 5);
    internal static readonly SongAccessIssue Album = new("付费专辑", "曲目标为付费专辑。请在官方客户端核对是否已购买、免费时长是否适用。", 6);
    internal static readonly SongAccessIssue Network = new("连接失败", "请求超时或网络异常，请检查连接后重试。", 3);
    internal static readonly SongAccessIssue Session = new("登录失效", "登录已失效，请重新登录后再试。", 9);
    internal static readonly SongAccessIssue Rights = new("版权受限", "平台提示版权限制，免费时长不一定适用。", 8);
    internal static readonly SongAccessIssue Full = new("空间不足", "缓存上限或磁盘剩余空间不足。", 7);
    internal static readonly SongAccessIssue Invalid = new("校验失败", "文件格式、大小或时长校验未通过，未保存为离线缓存。", 4);
    internal static readonly SongAccessIssue Disk = new("写入失败", "请检查缓存目录的可用空间和写入权限。", 4);

    internal static SongAccessIssue? Prefer(SongAccessIssue? before, SongAccessIssue? next) =>
        next != null && (before == null || next.Priority > before.Priority) ? next : before;

    // An explanation must refer to this song, not an outer error, advertisement or another track.
    internal static SongAccessIssue? Explicit(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object) return null;
        foreach (string field in new[] { "reason", "msg", "message", "errorMsg", "toast", "alert", "errorMsgText" })
        {
            if (!row.TryGetProperty(field, out var raw) || raw.ValueKind != JsonValueKind.String ||
                raw.GetString() is not { Length: > 0 and <= 256 } msg) continue;
            if (msg.Contains("可能") || msg.Contains("不确定") || msg.Contains("并非") || msg.Contains("无需") || msg.Contains("并未") ||
                msg.Contains("是不是") || msg.Contains("或") || msg.Contains("是否")) continue;
            if (msg.Contains("已下架") || msg.Contains("已被下架") || msg.Contains("已从曲库下架"))
                return new("已下架", "平台明确提示该版本已下架，可尝试其他版本。", 10);
            if (msg.Contains("暂未上架") || msg.Contains("尚未上架"))
                return new("未上架", "平台提示该版本尚未上架。", 10);
            if (msg.Contains("所在地区暂") || msg.Contains("所在的地区暂") || msg.Contains("地区限制"))
                return new("地区受限", "平台提示当前地区暂不提供该版本。", 10);
            if (msg.Contains("需单独购买") || msg.Contains("请购买专辑") || msg.Contains("购买后播放") ||
                msg.Contains("购买后可播放") || msg.Contains("需购买后") || msg.Contains("需另行付费"))
                return new("需另购", "平台明确提示需单独购买，请在官方客户端确认购买状态。", 10);
            if (msg.Contains("无版权") || msg.Contains("暂无版权") || msg.Contains("版权限制") ||
                msg.Contains("版权原因") || msg.Contains("版权已到期")) return Rights;
        }
        return null;
    }

    internal static SongAccessIssue? Netease(JsonElement root, long songId)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array) return null;
        foreach (var row in data.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var id) ||
                id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out long value) || value != songId) continue;
            if (Explicit(row) is { } exact) return exact;
            if (row.TryGetProperty("fee", out var fee) && fee.ValueKind == JsonValueKind.Number &&
                fee.TryGetInt32(out int kind) && kind == 4) return Album;
            if (row.TryGetProperty("freeTrialInfo", out var trial) && trial.ValueKind == JsonValueKind.Object) return Trial;
            if (row.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number &&
                code.TryGetInt32(out int n) && n is not (0 or 200))
                return new("未获音源", $"网易云未提供完整音源（返回码 {n}），未说明具体原因。", 2);
            return null;
        }
        return null;
    }

    internal static SongAccessIssue? Qq(JsonElement row, string mid)
    {
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("songmid", out var id) ||
            id.ValueKind != JsonValueKind.String || id.GetString() != mid ||
            !row.TryGetProperty("result", out var status) || status.ValueKind != JsonValueKind.Number ||
            !status.TryGetInt32(out int code)) return null;
        if (Explicit(row) is { } exact) return exact;
        return code switch
        {
            -1314 => Rights with { Detail = "QQ 音乐返回版权限制（-1314），未说明是否永久下架。" },
            104003 => new("未授权", "QQ 音乐未授权本次完整播放（104003）。请核对登录和曲目权限。", 4),
            0 => null,
            _ => new("未获音源", $"QQ 音乐未提供完整音源（返回码 {code}），未说明具体原因。", 2)
        };
    }

    internal static SongAccessIssue? FromProbe(ListenSample sample) => Prefer(sample.Issue, sample.Access switch
    {
        QqAccess.Preview or QqAccess.Short => Trial,
        QqAccess.Denied => new("未授权", "平台未授权本次完整播放，请检查账号和曲目权限。", 4),
        QqAccess.RightsRestricted => Rights,
        QqAccess.Expired => Session,
        QqAccess.Network => Network,
        QqAccess.Unverified => new("未核实", "未能确认音频完整性，未保存为离线缓存。", 2),
        QqAccess.Unknown => Unknown,
        _ => null
    });
}

// Extra catalogue requests are made only on demand from the failed song's menu.
public partial class NeteaseApiClient
{
    internal async Task<SongAccessIssue?> ReadCatalogueIssueAsync(long id, CancellationToken ct)
    {
        if (id <= 0) return null;
        using var doc = await PostWeApiAsync("/weapi/v3/song/detail",
            new { c = JsonSerializer.Serialize(new[] { new { id } }) }, ct);
        return CatalogueIssue(doc.RootElement, id);
    }

    internal static SongAccessIssue? CatalogueIssue(JsonElement root, long id)
    {
        if (root.ValueKind != JsonValueKind.Object || id <= 0) return null;
        SongAccessIssue? issue = null;
        foreach (string group in new[] { "songs", "privileges" })
        {
            if (!root.TryGetProperty(group, out var rows) || rows.ValueKind != JsonValueKind.Array) continue;
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object || ReadLong(row, "id") != id) continue;
                issue = SongAccessIssue.Prefer(issue, SongAccessIssue.Explicit(row));
                if (ReadInt(row, "fee") == 4)
                    issue = SongAccessIssue.Prefer(issue, SongAccessIssue.Album);
                if (group == "privileges" && ReadInt(row, "st") < 0)
                    issue = SongAccessIssue.Prefer(issue, new("暂不可播", "网易云将此版本标为不可播，未说明是版权还是上架状态。", 3));
            }
        }
        return issue;
    }
}

public sealed partial class QQMusicApiClient
{
    internal async Task<SongAccessIssue?> ReadCatalogueIssueAsync(string mid, CancellationToken ct)
    {
        if (!QqMediaCheck.ValidId(mid)) return null;
        using var doc = await PostPublicAsync("music.pf_song_detail_svr", "get_song_detail_yqq",
            new Dictionary<string, object?> { ["song_mid"] = mid, ["song_id"] = 0 }, ct);
        return TryPath(doc.RootElement, out var track, "req_1", "data", "track_info")
            ? CatalogueIssue(track, mid) : null;
    }

    internal static SongAccessIssue? CatalogueIssue(JsonElement track, string mid)
    {
        if (track.ValueKind != JsonValueKind.Object || !QqMediaCheck.ValidId(mid) ||
            GetString(track, "mid") != mid) return null;
        if (SongAccessIssue.Explicit(track) is { } exact) return exact;
        if (track.TryGetProperty("action", out var action) && SongAccessIssue.Explicit(action) is { } hint)
            return hint;
        if (track.TryGetProperty("pay", out var pay) && pay.ValueKind == JsonValueKind.Object &&
            GetInt(pay, "pay_play") == 1 && (GetInt(pay, "price_track") > 0 || GetInt(pay, "price_album") > 0))
            return new("有付费选项", "QQ 音乐列出了付费选项，但无法确认是否必须另购。请核对官方购买记录。", 3);
        return null;
    }
}
