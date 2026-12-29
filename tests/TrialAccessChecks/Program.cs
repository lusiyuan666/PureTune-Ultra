using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

AppContext.SetSwitch("CloudLitePlayer.DisableDiagnosticLog", true);
int count = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    count++;
}

var defaults = new AppSettings();
Check(defaults.NeteaseTrialReminder == 0 && defaults.QqTrialReminder == 0 && !defaults.RecheckTrialAccess, "默认关闭");
foreach (var source in new[] { MusicSource.QQ, MusicSource.Netease })
{
    var other = source == MusicSource.QQ ? MusicSource.Netease : MusicSource.QQ;
    bool Allowed(int mode, MusicSource active, bool paid = false, bool verified = true) =>
        TrialSnapshot.MayNotify(mode, source, active, paid, verified);
    Check(!Allowed(0, source), "关闭");
    Check(Allowed(1, source) && !Allowed(1, other), "本平台");
    Check(Allowed(2, other), "全局");
    Check(!Allowed(2, source, paid: true), "会员静默");
    Check(!Allowed(2, source, verified: false), "未知静默");
    Check(!Allowed(99, source), "未知设置");
    Check(!TrialSnapshot.InScope(0, source, source) && !TrialSnapshot.InScope(1, source, other),
        "关闭提醒和非当前平台时不触发资料补查");
    Check(TrialSnapshot.InScope(1, source, source) && TrialSnapshot.InScope(2, source, other),
        "本平台与全局模式允许补查");
    var now = DateTimeOffset.UtcNow;
    var key = new PlaybackCacheKey(source, 42, AudioQuality.Standard, 1);
    var snap = new TrialSnapshot(key, "user1", new TrackItem { Id = 42, Source = source }, now);
    Check(snap.IsValid("user1", true, now), "当前账号");
    Check(!snap.IsValid("user2", true, now), "切号");
    Check(!snap.IsValid(null, true, now), "退出");
    Check(!snap.IsValid("user1", false, now), "旧请求");
    Check(!snap.IsValid("user1", true, now.AddMinutes(5)), "过期");
    Check(!snap.IsValid("user1", true, now.AddSeconds(-1)), "时间倒退");
    Check(!key.IsTrack(new TrackItem { Id = 42, Source = other }), "同 ID 跨平台");
}
Check(!TrialSnapshot.MayNotify(2, MusicSource.Local, MusicSource.Local, false, true), "本地文件");
Check(TrialSnapshot.IsPreview(240000, 30), "试听");
Check(!TrialSnapshot.IsPreview(30000, 30), "短曲");
Check(!TrialSnapshot.IsPreview(180000, 0), "未知长度");
Check(!TrialSnapshot.IsFull(180000, 30), "不得误报试听");
Check(TrialSnapshot.IsFull(180000, 179.5), "完整时长");

// 仅模拟资料响应。注入的客户端不会加载或保存真实账号，也不连接网络。
static HttpResponseMessage Json(object value) =>
    new() { Content = JsonContent.Create(value, options: System.Text.Json.JsonSerializerOptions.Default) };

var info = new Dictionary<string, object>
{
    ["BaseInfo"] = new { Name = "mock", Avatar = "https://example.invalid/a" }
};
var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
bool pause = false;
using (var qq = new QQMusicApiClient(new Fake(async () =>
{
    if (pause)
    {
        started.TrySetResult();
        await pending.Task;
    }
    return Json(new { req_1 = new { code = 0, data = new { Info = info } } });
})))
{
    Check(qq.SaveCookieString("qm_keyst=mock;uin=111111"), "模拟首次登录");
    Check(await qq.LoadProfileAsync() && !qq.HasCheckedMembership, "仅有资料不推断非会员");
    info["Icons"] = Array.Empty<object>();
    Check(await qq.LoadProfileAsync() && qq.HasCheckedMembership && !qq.IsVip, "空图标列表确认非会员");
    info.Remove("Icons");
    Check(await qq.LoadProfileAsync() && !qq.HasCheckedMembership, "资料不完整时取消上次的确认");
    info["NewIconInfo"] = new { iconlist = Array.Empty<object>() };
    pause = true;
    var old = qq.LoadProfileAsync();
    await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
    Check(qq.SaveCookieString("qm_keyst=mock2;uin=222222") && !qq.HasCheckedMembership, "切号重置");
    pending.SetResult();
    Check(!await old && !qq.HasCheckedMembership, "上一个账号的非会员响应不得覆盖新登录");
    info["NewIconInfo"] = new { iconlist = new[] { new { Helptxt = "绿钻" } } };
    Check(await qq.LoadProfileAsync() && qq.HasCheckedMembership && qq.IsVip, "新资料确认会员");
    qq.ClearCookie();
    Check(!qq.HasCheckedMembership, "退出清空");
}
var session = Path.Combine(AppContext.BaseDirectory, $"mock-{Guid.NewGuid():N}.json");
try
{
    File.WriteAllText(session, """{"MUSIC_U":"mock"}""");
    object data = new { };
    int userId = 11;
    using var ne = new NeteaseApiClient(new Fake(() => Task.FromResult(
        Json(new { code = 200, profile = new { userId, nickname = "sample" }, data }))), session);
    long login = ne.LoginStamp;
    long revision = ne.SessionRevision;
    var user = await ne.RefreshUserProfileAsync();
    Check(user.IsLoggedIn && ne.LoginStamp == login && ne.SessionRevision != revision,
        "网易云首次加载已保存资料不取消待确认提醒");
    Check(!user.TrialMembershipKnown, "没有会员字段不得推断非会员");
    data = new { associator = new { rights = false } };
    user = await ne.RefreshUserProfileAsync();
    Check(ne.LoginStamp == login && user.TrialMembershipKnown, "同一账号补齐资料");
    userId = 22;
    await ne.RefreshUserProfileAsync();
    Check(ne.LoginStamp != login, "已登录账号发生变化");
    login = ne.LoginStamp;
    ne.Logout();
    Check(ne.LoginStamp != login, "网易云退出后取消待确认提醒");
    login = ne.LoginStamp;
    Check((await ne.LoginWithCookieAsync("MUSIC_U=fake")).Ok && ne.LoginStamp != login, "网易云登录切换");
}
finally { File.Delete(session); }
Console.WriteLine($"通过 {count} 项权限提醒和快照检查");

sealed class Fake(Func<Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send();
}
