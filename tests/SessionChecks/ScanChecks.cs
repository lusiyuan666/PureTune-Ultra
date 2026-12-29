using System.Net;
using System.Text.Json;
using CloudLitePlayer.Services;

internal static partial class Program
{
    private sealed class ScanServer
    {
        public Func<Task<HttpResponseMessage>> Exchange = () => Login(new { musickey = "new-ticket", musicid = 23456 });
        public Func<Task<HttpResponseMessage>>? WeChatPage;
        public string? RenewalBody;
        public string? RenewalCookies;
        public bool ReceivedPreviousTicket;

        public static Task<HttpResponseMessage> Login(object data) => Json(new { req_1 = new { code = 0, data } });
        private static HttpResponseMessage Text(string value) => new() { Content = new StringContent(value) };

        public async Task<HttpResponseMessage> Send(HttpRequestMessage request)
        {
            var cookies = request.Headers.TryGetValues("Cookie", out var values) ? string.Join(";", values) : "";
            ReceivedPreviousTicket |= cookies.Contains("old-");
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/connect/qrconnect":
                    return WeChatPage != null ? await WeChatPage() : Text("/connect/qrcode/fixture");
                case "/connect/qrcode/fixture": return Text("qr");
                case "/connect/l/qrconnect": return Text("wx_errcode=405;wx_code='ok'");
                case "/ptqrshow": return WithCookie(Text("qr"), "qrsig=dummy");
                case "/ptqrlogin": return Text("ptuiCB('0','0','https://graph.qq.com/check')");
                case "/check": return WithCookie(Text("ok"), "p_skey=fixture");
                case "/oauth2.0/authorize":
                    var redirect = Text("");
                    redirect.StatusCode = HttpStatusCode.Redirect;
                    redirect.Headers.Location = new Uri("https://example.invalid/callback?code=fixture");
                    return redirect;
                case "/cgi-bin/musicu.fcg":
                    var body = await request.Content!.ReadAsStringAsync();
                    using (var doc = JsonDocument.Parse(body))
                    {
                        var param = doc.RootElement.GetProperty("req_1").GetProperty("param");
                        if (param.TryGetProperty("code", out _)) return await Exchange();
                        RenewalBody = body;
                        RenewalCookies = cookies;
                        return await Login(new { musickey = "renewed" });
                    }
                default: throw new InvalidOperationException("未预期的模拟请求");
            }
        }
    }

    private static Task<byte[]?> Create(QQMusicApiClient client, bool wx)
        => wx ? client.CreateWeChatLoginQrAsync() : client.CreateLoginQrAsync();

    private static Task<QqQrState> Poll(QQMusicApiClient client, bool wx, CancellationToken ct = default)
        => wx ? client.PollWeChatQrLoginAsync(ct) : client.PollQrLoginAsync(ct);

    private const string Old = "uin=12345;qm_keyst=old-ticket;refresh_key=old-key;psrf_qqrefresh_token=old-token;" +
        "psrf_qqopenid=old-id;psrf_qqunionid=old-union;wxopenid=old-wx;wxunionid=old-union;refresh_token=old-token";

    private static async Task CheckScanCredentialsAsync(string dir)
    {
        foreach (bool wx in new[] { false, true })
        {
            var server = new ScanServer();
            using var qq = Session(server.Send, dir);
            qq.SaveCookieString(Old);
            var account = qq.AccountCacheKey;
            server.Exchange = () => ScanServer.Login(new { musicid = 23456 });
            await Create(qq, wx);
            Check((await Poll(qq, wx)).Status == QqQrStatus.Failed && qq.HasCookie && qq.AccountCacheKey == account,
                "无新票据时不能拿旧票据冒充扫码成功");

            server.Exchange = () => ScanServer.Login(new { musickey = "new-ticket", musicid = 23456 });
            await Create(qq, wx);
            Check((await Poll(qq, wx)).Status == QqQrStatus.Success && qq.HasCookie && qq.AccountCacheKey != account &&
                !server.ReceivedPreviousTicket, "扫码成功前后隔离旧凭据");
            Check(!await qq.TryRefreshSessionAsync(true) && server.RenewalBody == null,
                "缺少续期字段不使用旧账号 refresh_key 或 token");
            string saved = File.ReadAllText(Path.Combine(dir, "qq_cookie.txt"));
            Check(saved.Contains("new-ticket") && !saved.Contains("old-"), "落盘仅保留新会话");
            using var restart = Session(server.Send, dir);
            Check(restart.AccountCacheKey == qq.AccountCacheKey && !await restart.TryRefreshSessionAsync(true) &&
                server.RenewalBody == null, "重启不恢复旧凭据");

            qq.SaveCookieString(Old);
            server.Exchange = () => ScanServer.Login(new { musickey = "new-ticket", musicid = 23456, refresh_token = "new-token" });
            await Create(qq, wx);
            Check((await Poll(qq, wx)).Status == QqQrStatus.Success && await qq.TryRefreshSessionAsync(true),
                "只下发新 token 允许正常续期");
            using var body = JsonDocument.Parse(server.RenewalBody!);
            var param = body.RootElement.GetProperty("req_1").GetProperty("param");
            Check(param.GetProperty("refresh_key").GetString() == "new-token" &&
                param.GetProperty("refresh_token").GetString() == "new-token" &&
                !param.TryGetProperty("openid", out _) && !param.TryGetProperty("unionid", out _) &&
                !server.RenewalBody!.Contains("old-") && !server.RenewalCookies!.Contains("old-"),
                "续期请求体和 Cookie 均无旧账号字段");
            saved = File.ReadAllText(Path.Combine(dir, "qq_cookie.txt"));
            Check(saved.Contains("new-token") && saved.Contains("renewed"), "同一账号续期只更新票据时保留本账号 token");
        }
    }

    private static async Task CheckScanRacesAsync()
    {
        foreach (bool wx in new[] { false, true })
        foreach (var action in new[] { "paste", "logout", "new", "reissue", "cancel" })
        {
            var late = Pending<HttpResponseMessage>();
            var entered = Pending<bool>();
            var server = new ScanServer { Exchange = () => { entered.SetResult(true); return late.Task; } };
            using var qq = Session(server.Send);
            qq.SaveCookieString(Old);
            using var stop = new CancellationTokenSource();
            await Create(qq, wx);
            var pending = Poll(qq, wx, stop.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            switch (action)
            {
                case "paste": qq.SaveCookieString("uin=34567;qm_keyst=pasted"); break;
                case "logout": qq.ClearCookie(); break;
                case "reissue":
                    await Create(qq, wx);
                    break;
                case "new":
                    server.Exchange = () => ScanServer.Login(new { musickey = "winner", musicid = 45678 });
                    await Create(qq, !wx);
                    Check((await Poll(qq, !wx)).Status == QqQrStatus.Success, "另一种扫码方式接管");
                    break;
                case "cancel": stop.Cancel(); break;
            }
            var identity = qq.AccountCacheKey;
            var generation = qq.LoginGeneration;
            late.SetResult(WithCookie(await ScanServer.Login(new { musickey = "late", musicid = 98765 }), "qm_keyst=late"));
            bool rejected;
            try { rejected = (await pending).Status != QqQrStatus.Success; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { rejected = true; }
            Check(rejected && qq.LoginGeneration == generation && qq.AccountCacheKey == identity && qq.HasCookie == (action != "logout"),
                $"丢弃失效扫码 wx={wx}, action={action}");
            if (action == "reissue")
            {
                server.Exchange = () => ScanServer.Login(new { musickey = "newer", musicid = 77889 });
                Check((await Poll(qq, wx)).Status == QqQrStatus.Success && qq.AccountCacheKey != identity,
                    "旧登录先返回也不影响同渠道新码");
            }
        }

        var slow = Pending<HttpResponseMessage>();
        var page = new ScanServer { WeChatPage = () => slow.Task };
        using var client = Session(page.Send);
        var old = client.CreateWeChatLoginQrAsync();
        await client.CreateLoginQrAsync();
        slow.SetResult(new HttpResponseMessage { Content = new StringContent("/connect/qrcode/fixture") });
        Check(await old == null && (await client.PollQrLoginAsync()).Status == QqQrStatus.Success,
            "迟到的取码响应不能覆盖更新的二维码");
    }
}
