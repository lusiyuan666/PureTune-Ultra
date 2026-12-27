using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using CloudLitePlayer.Services;

internal static class SessionProfileChecks
{
    private sealed class Reply : HttpMessageHandler
    {
        public Func<Task<HttpResponseMessage>> Respond = () => throw new Exception("Unexpected request");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            // Intentionally ignore cancellation so stale completions still reach the caller.
            return request.RequestUri!.AbsolutePath switch
            {
                "/connect/qrconnect" => Task.FromResult(Text("/connect/qrcode/sample")),
                "/connect/qrcode/sample" => Task.FromResult(Text("png")),
                _ => Respond()
            };
        }
    }

    private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    private static Task<HttpResponseMessage> Json(object body) => Task.FromResult(Text(JsonSerializer.Serialize(body)));
    private static Task<HttpResponseMessage> Home(string name, object? icons) =>
        Json(new { code = 0, req_1 = new { code = 0, data = new { Info = new {
            BaseInfo = new { Name = name, Avatar = "https://example.invalid/icon", EncryptedUin = name },
            NewIconInfo = new { iconlist = icons }
        } } } });

    public static async Task Run(string root)
    {
        int checks = 0;
        void Check(bool ok, string reason)
        {
            if (!ok) throw new Exception(reason);
            checks++;
        }

        var dir = Directory.CreateDirectory(Path.Combine(root, "identity")).FullName;
        const string first = "uin=12345; qqmusic_key=first";
        const string second = "uin=67890; qqmusic_key=second";
        var paid = new[] { new { Helptxt = "超级会员" } };
        var free = Array.Empty<object>();
        var reply = new Reply { Respond = () => Home("A", paid) };
        using var qq = new QQMusicApiClient(reply, false, dir);
        Check(qq.SaveCookieString(first) && await qq.LoadProfileAsync() && qq.IsSuperVip &&
            qq.MembershipKnown && qq.Nickname == "A", "initial paid identity");
        var generation = qq.LoginGeneration;
        foreach (string invalid in new[] { "qqmusic_key=alone", "uin=0; qm_keyst=x", "uin=bad; qm_keyst=x", "uin=22" })
            Check(!qq.SaveCookieString(invalid) && qq.LoginGeneration == generation && qq.AccountId == "12345" &&
                qq.Nickname == "A" && qq.IsVip, "incomplete login changed existing profile");

        reply.Respond = () => Home("A", null);
        Check(await qq.LoadProfileAsync() && !qq.MembershipKnown && qq.IsVip, "missing icons revoked paid label");
        reply.Respond = () => Home("A", free);
        Check(await qq.LoadProfileAsync() && qq.MembershipKnown && !qq.IsVip && qq.VipLabel == "", "expired membership");

        var old = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        reply.Respond = () => old.Task;
        var delayed = qq.LoadProfileAsync();
        reply.Respond = () => Home("new", free);
        Check(await qq.LoadProfileAsync(), "newer profile failed");
        old.SetResult(await Home("old", paid));
        Check(!await delayed && qq.Nickname == "new" && !qq.IsVip, "older profile won");

        var profilePath = Path.Combine(dir, "qq_profile.json");
        var oldProfile = File.ReadAllText(profilePath);
        using (var restored = new QQMusicApiClient(new Reply(), true, dir))
            Check(restored.AccountId == "12345" && restored.Nickname == "new", "same account lost cached profile");
        var field = typeof(QQMusicApiClient).GetField("_cookies", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var jar = (CookieContainer)field.GetValue(qq)!;
        var oldLists = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        int listRequests = 0;
        reply.Respond = () => { listRequests++; return oldLists.Task; };
        var pendingLists = qq.GetUserPlaylistsAsync();
        Check(qq.SaveCookieString(second) && qq.AccountId == "67890" && qq.Nickname == "", "switch failed");
        oldLists.SetResult(await Json(new { req_1 = new { data = new {
            v_playlist = new[] { new { nick = "old-list-owner", dirId = 201, tid = 123 } }
        } } }));
        Check((await pendingLists).Count == 0 && listRequests == 1 && qq.Nickname == "",
            "stale QQ playlist response refreshed the new account or continued fetching favorites");
        using (var restored = new QQMusicApiClient(new Reply(), true, dir))
            Check(restored.AccountId == "67890" && restored.Nickname == "", "old list owner persisted across switch");
        var endpoint = new Uri("https://u.y.qq.com/");
        jar.SetCookies(endpoint, "qqmusic_key=late; Domain=.qq.com; Path=/");
        Check(((CookieContainer)field.GetValue(qq)!).GetCookies(endpoint)["qqmusic_key"]?.Value == "second",
            "late Set-Cookie overrode new account");
        File.WriteAllText(profilePath, oldProfile);
        using (var restored = new QQMusicApiClient(new Reply(), true, dir))
            Check(restored.AccountId == "67890" && restored.Nickname == "", "cross-account profile restored");

        var poll = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        reply.Respond = () => poll.Task;
        Check(await qq.CreateWeChatLoginQrAsync() != null, "QR fixture");
        var pending = qq.PollWeChatQrLoginAsync();
        Check(qq.SaveCookieString(first), "manual switch");
        poll.SetResult(Text("wx_errcode=405; wx_code='late'"));
        Check((await pending).Status != QqQrStatus.Success && qq.AccountId == "12345", "late QR replaced manual switch");

        var exchange = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        int exchanges = 0;
        reply.Respond = () => ++exchanges == 1 ? Task.FromResult(Text("wx_errcode=405; wx_code='old'")) : exchange.Task;
        Check(await qq.CreateWeChatLoginQrAsync() != null, "prepare delayed exchange");
        var exchanging = qq.PollWeChatQrLoginAsync();
        Check(exchanges == 2 && await qq.CreateWeChatLoginQrAsync() != null, "superseding QR");
        exchange.SetResult(await Json(new { req_1 = new { code = 0, data = new { musicid = 991, musickey = "late" } } }));
        Check((await exchanging).Status == QqQrStatus.Expired && qq.AccountId == "12345", "late token from superseded QR");
        int partial = 0;
        reply.Respond = () => ++partial == 1 ? Task.FromResult(Text("wx_errcode=405; wx_code='partial'")) :
            Json(new { req_1 = new { code = 0, data = new { musicid = 992 } } });
        Check((await qq.PollWeChatQrLoginAsync()).Status == QqQrStatus.Failed && qq.AccountId == "12345",
            "incomplete QR used previous account's key");

        reply.Respond = () => Home("paid", paid);
        Check(await qq.LoadProfileAsync() && qq.IsVip, "prepare QR switch");
        Check(await qq.CreateWeChatLoginQrAsync() != null, "new QR fixture");
        int step = 0;
        reply.Respond = () => ++step == 1 ? Task.FromResult(Text("wx_errcode=405; wx_code='current'")) :
            Json(new { req_1 = new { code = 0, data = new { musicid = 54321, musickey = "new", nick = "wechat" } } });
        Check((await qq.PollWeChatQrLoginAsync()).Status == QqQrStatus.Success && qq.AccountId == "54321" &&
            qq.Nickname == "wechat" && !qq.IsVip && !qq.MembershipKnown && !qq.ProfileSyncedThisSession &&
            qq.AvatarUrl == "", "QR inherited previous membership, avatar or sync flag");
        Check((await qq.PollWeChatQrLoginAsync()).Status == QqQrStatus.Expired && step == 2, "QR reused");
        var active = (CookieContainer)field.GetValue(qq)!;
        qq.ClearCookie();
        active.SetCookies(endpoint, "qqmusic_key=late; Domain=.qq.com; Path=/");
        Check(!qq.HasCookie && !qq.IsVip && qq.Nickname == "", "late Set-Cookie restored logged-out account");

        string path = Path.Combine(dir, "ne.json");
        File.WriteAllText(path, """{"MUSIC_U":"fixture"}""");
        var neReply = new Reply { Respond = () => Json(new { code = 200, profile = new { userId = 42, vipType = 11 } }) };
        using var ne = new NeteaseApiClient(neReply, path) { KeepSignedIn = false };
        Check((await ne.RefreshUserProfileAsync()).VipType == 11, "NE profile fixture");
        neReply.Respond = () => Json(new { code = 200, profile = new { nickname = "partial" } });
        Check((await ne.RefreshUserProfileAsync()).UserId == 42 && ne.CurrentUser.VipType == 11 &&
            ne.LastProfileRefreshTransientError, "NE incomplete response signed user out");
        neReply.Respond = () => Json(new { code = 200, data = new { profile = Array.Empty<object>() } });
        Check((await ne.RefreshUserProfileAsync()).UserId == 42 && ne.LastProfileRefreshTransientError,
            "NE wrongly typed profile signed user out");
        neReply.Respond = () => Json(new { code = 200, profile = new { userId = 42, vipType = 0 } });
        Check((await ne.RefreshUserProfileAsync()).VipType == 0 && ne.CurrentUser.MembershipKnown &&
            !ne.LastProfileRefreshTransientError, "NE authoritative membership change");
        string guestPath = Path.Combine(dir, "guest.json");
        File.Copy(path, guestPath);
        using (var guest = new NeteaseApiClient(neReply, guestPath) { KeepSignedIn = false })
        {
            Check((await guest.RefreshUserProfileAsync()).IsLoggedIn, "NE guest test login");
            neReply.Respond = () => Json(new { code = 200, data = new { profile = (object?)null, account = (object?)null } });
            Check(!(await guest.RefreshUserProfileAsync()).IsLoggedIn && !guest.LastProfileRefreshTransientError,
                "NE explicit guest response kept authenticated state");
        }
        var lateNe = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        neReply.Respond = () => lateNe.Task;
        var refreshing = ne.RefreshUserProfileAsync();
        ne.Logout();
        var response = await Json(new { code = 200, profile = new { userId = 42, vipType = 11 } });
        response.Headers.TryAddWithoutValidation("Set-Cookie", "MUSIC_U=stale; Path=/");
        lateNe.SetResult(response);
        Check(!(await refreshing).IsLoggedIn && !ne.HasAccountSession && !File.Exists(path), "NE late profile restored logout");
        Console.WriteLine($"PASS {checks} identity, profile ordering, membership, QR and cookie isolation checks");
    }
}
