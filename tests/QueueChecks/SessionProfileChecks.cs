using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using ProfileCheck = CloudLitePlayer.Services.QQMusicApiClient.ProfileCheck;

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
        await CheckProfileRaces(Directory.CreateDirectory(Path.Combine(root, "profile-races")).FullName, Check);
        await CheckScanIsolation(Directory.CreateDirectory(Path.Combine(root, "scan-isolation")).FullName, Check);
        await CheckAvatarAndRetry(Directory.CreateDirectory(Path.Combine(root, "retry")).FullName, Check);
        Console.WriteLine($"PASS {checks} identity, profile ordering, membership, QR, avatar and retry checks");
    }

    private static TaskCompletionSource<T> Pending<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task CheckProfileRaces(string dir, Action<bool, string> check)
    {
        var reply = new Reply();
        using var qq = new QQMusicApiClient(reply, false, dir);
        foreach (var pair in new[] { "wxuin=11223;uin=45678", "uin=45678;wxuin=11223" })
        {
            check(qq.SaveCookieString(pair + ";qm_keyst=fixture") && qq.AccountId == "11223", "identity depended on cookie order");
            using var reopened = new QQMusicApiClient(new Reply(), true, dir);
            check(reopened.AccountId == "11223", "identity changed after restart");
        }
        qq.SaveCookieString("uin=12345;qm_keyst=first");
        var fallback = Pending<HttpResponseMessage>();
        int calls = 0;
        reply.Respond = () => ++calls == 1
            ? Json(new { req_1 = new { code = 0, data = new { Info = new { BaseInfo = new { Name = "partial" } } } } })
            : fallback.Task;
        var old = qq.LoadProfileAsync();
        check(calls == 2 && qq.Nickname == "" && !qq.ProfileSyncedThisSession, "published partial profile");
        reply.Respond = () => Home("current", new[] { new { Helptxt = "超级会员" } });
        check(await qq.LoadProfileAsync(), "missing newer profile");
        fallback.SetResult(await Json(new { req_1 = new { code = 0, data = new { info = new { logo = "stale" } } } }));
        check(!await old && qq.Nickname == "current" && qq.IsVip && qq.AvatarUrl.EndsWith("/icon"), "old fallback won");

        Task<HttpResponseMessage> Mixed(object? icons) => Json(new { req_1 = new { code = 0, data = new { Info = new
        {
            BaseInfo = new { Name = "current" }, NewIconInfo = new { iconlist = icons },
            Icons = new[] { new { IconURL = "/vip/legacy" } }
        } } } });
        reply.Respond = () => Mixed(Array.Empty<object>());
        check(await qq.LoadProfileAsync() && qq.MembershipKnown && !qq.IsVip && qq.VipLabel.Length == 0, "empty modern icons lost");
        reply.Respond = () => Mixed(null);
        check(await qq.LoadProfileAsync() && qq.IsVip, "legacy only no longer supported");
        reply.Respond = () => Mixed(new[] { new { GreyURL = "grey", Helptxt = "绿钻" } });
        check(await qq.LoadProfileAsync() && qq.MembershipKnown && !qq.IsVip, "grey modern icon ignored");
        reply.Respond = () => throw new HttpRequestException("fixture");
        check(await qq.CheckProfileAsync(default) == ProfileCheck.TransientFailure && qq.Nickname == "current" &&
            !qq.IsVip && qq.HasCookie && !qq.HasHomeProfile && !qq.MembershipKnown,
            "offline cached data was treated as a successful refresh");
        reply.Respond = () => Json(new { req_1 = new { code = 1000 } });
        check(await qq.CheckProfileAsync(default) == ProfileCheck.Skipped, "auth failure retried as network failure");
        reply.Respond = () => Json(new { req_1 = new { code = "1000" } });
        check(await qq.CheckProfileAsync(default) == ProfileCheck.Skipped, "string auth failure triggered a retry");
        reply.Respond = () => Home("restored", new[] { new { Helptxt = "绿钻" } });
        check(await qq.LoadProfileAsync() && qq.MembershipKnown && qq.IsVip && qq.Nickname == "restored",
            "recovery did not recheck membership");
        using var cancel = new CancellationTokenSource();
        var late = Pending<HttpResponseMessage>();
        reply.Respond = () => late.Task;
        var loading = qq.CheckProfileAsync(cancel.Token);
        cancel.Cancel();
        late.SetResult(await Home("cancelled", Array.Empty<object>()));
        check(await loading == ProfileCheck.Skipped && qq.Nickname == "restored" && qq.MembershipKnown && qq.IsVip,
            "cancelled request altered a verified profile");
    }

    private static async Task CheckScanIsolation(string dir, Action<bool, string> check)
    {
        var reply = new Reply();
        using var qq = new QQMusicApiClient(reply, false, dir);
        qq.SaveCookieString("uin=12345;qm_keyst=old;refresh_key=old-key;refresh_token=old-token;wxopenid=old-id");
        check(File.Exists(Path.Combine(dir, "qq_renewal.bin")), "missing renewal fixture");
        await qq.CreateWeChatLoginQrAsync();
        var response = Pending<HttpResponseMessage>();
        int calls = 0;
        reply.Respond = () => ++calls == 1 ? response.Task : Task.FromResult(Text("wx_errcode=408"));
        check((await qq.PollQrLoginAsync()).Status == QqQrStatus.Expired, "wrong channel accepted");
        var pending = qq.PollWeChatQrLoginAsync();
        check((await qq.PollWeChatQrLoginAsync()).Status == QqQrStatus.Waiting && calls == 1, "overlapping poll sent twice");
        response.SetResult(Text("wx_errcode=408"));
        check((await pending).Status == QqQrStatus.Waiting, "wrong channel discarded valid QR");
        calls = 0;
        reply.Respond = () => ++calls == 1 ? Task.FromResult(Text("wx_errcode=405; wx_code='fixture'")) :
            Json(new { req_1 = new { code = 0, data = new { musicid = 77889, musickey = "new" } } });
        check((await qq.PollWeChatQrLoginAsync()).Status == QqQrStatus.Success && qq.AccountId == "77889", "scan failed");
        check(!await qq.TryRefreshSessionAsync(true) && calls == 2 &&
            !File.Exists(Path.Combine(dir, "qq_renewal.bin")) &&
            !LoginFile.Read(Path.Combine(dir, "qq_cookie.txt"), out _).Contains("old"), "old credentials survived scan");
        using (var restored = new QQMusicApiClient(reply, true, dir))
            check(restored.AccountId == "77889" && !await restored.TryRefreshSessionAsync(true) && calls == 2,
                "old renewal restored on restart");
    }

    private static async Task CheckAvatarAndRetry(string dir, Action<bool, string> check)
    {
        var slot = new AccountAvatarLoader();
        var slow = Pending<string?>();
        string? shown = null;
        long login = 1;
        int fetches = 0;
        Task Set(long owner, string path) => slot.LoadAsync<string>(MusicSource.QQ, owner, path,
            url => { fetches++; return url == "slow" ? slow.Task : Task.FromResult<string?>(url); },
            () => owner == login, image => shown = image);
        await Set(login, "initial");
        var pending = Set(login, "slow");
        await Set(login, "updated");
        slow.SetResult("old");
        await pending;
        await Set(login, "updated");
        check(shown == "updated" && fetches == 3, "stale or redundant avatar");
        slow = Pending<string?>();
        pending = Set(login, "slow");
        login++;
        slow.SetResult("previous");
        await pending;
        check(shown == "updated", "image arrived after account switch");
        await Set(login, "");
        check(shown == null, "old account avatar not cleared");

        int attempts = 0;
        var reply = new Reply { Respond = () => attempts == 1 ? throw new HttpRequestException("fixture") :
            Home("online", Array.Empty<object>()) };
        using var qq = new QQMusicApiClient(reply, false, dir);
        qq.SaveCookieString("uin=12345;qm_keyst=fixture");
        await SessionRetry.RunAsync(async () =>
        {
            attempts++;
            return await qq.CheckProfileAsync(default) == ProfileCheck.TransientFailure;
        }, default, TimeSpan.FromMilliseconds(1), TimeSpan.Zero);
        check(attempts == 2 && qq.Nickname == "online", "did not stop after recovery");
        attempts = 0;
        await SessionRetry.RunAsync(() => Task.FromResult(++attempts > 0), default, TimeSpan.Zero, TimeSpan.Zero);
        check(attempts == 3, "retry limit");
        using var stop = new CancellationTokenSource();
        attempts = 0;
        var wait = SessionRetry.RunAsync(() => Task.FromResult(++attempts > 0), stop.Token, TimeSpan.FromHours(1));
        stop.Cancel();
        try { await wait.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (OperationCanceledException) { }
        check(wait.IsCanceled && attempts == 1, "disabled keep-alive continued retrying");
    }
}
