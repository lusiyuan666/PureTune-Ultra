using System.Net;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using ProfileCheck = CloudLitePlayer.Services.QQMusicApiClient.ProfileCheck;

internal static partial class Program
{
    private static TaskCompletionSource<T> Pending<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Match the important ordering of HttpClientHandler: headers mutate its own jar before SendAsync returns.
    private static QQMusicApiClient Session(Func<HttpRequestMessage, Task<HttpResponseMessage>> send,
        string? state = null, Action<CookieContainer>? observe = null)
        => new((jar, _) =>
        {
            observe?.Invoke(jar);
            return new RequestFake(async (request, _) =>
            {
                var uri = request.RequestUri!;
                request.Headers.TryAddWithoutValidation("Cookie", jar.GetCookieHeader(uri));
                var response = await send(request);
                if (response.Headers.TryGetValues("Set-Cookie", out var headers))
                    foreach (var header in headers) jar.SetCookies(uri, header);
                return response;
            });
        }, state);

    private static HttpResponseMessage WithCookie(HttpResponseMessage response, string cookie)
    {
        response.Headers.TryAddWithoutValidation("Set-Cookie", cookie + "; Domain=.qq.com; Path=/");
        return response;
    }

    private static async Task CheckLateCookiesAsync()
    {
        var uri = new Uri("https://u.y.qq.com/");
        foreach (bool logout in new[] { false, true })
        foreach (bool renew in new[] { false, true })
        {
            var pending = Pending<HttpResponseMessage>();
            CookieContainer current = null!;
            using var qq = Session(_ => pending.Task, observe: jar => current = jar);
            qq.SaveCookieString("uin=10101;qm_keyst=first" + (renew ? ";refresh_key=refresh" : ""));
            var previous = current;
            var refresh = renew ? qq.TryRefreshSessionAsync(true) : null;
            var profile = renew ? null : qq.CheckSavedProfileStatusAsync(default);
            if (logout) qq.ClearCookie();
            else qq.SaveCookieString("uin=20202;qm_keyst=second");
            var late = renew ? await Json(new { req_1 = new { code = 0, data = new { musickey = "late" } } })
                : await Profile("stale", true);
            pending.SetResult(WithCookie(WithCookie(late, "qm_keyst=stale"), "refresh_key=stale"));
            Check(renew ? !await refresh! : await profile! == ProfileCheck.Skipped, "拒绝迟到响应体");
            Check(previous.GetCookies(uri)["qm_keyst"]?.Value == "stale" && previous != current,
                "模拟传输确实收到了迟到的 Set-Cookie");
            Check(current.GetCookies(uri)["refresh_key"] == null &&
                current.GetCookies(uri)["qm_keyst"]?.Value == (logout ? null : "second") &&
                qq.HasCookie != logout && qq.Nickname == "" && !qq.IsVip, "退出或切换后旧 Cookie 不得回流");
        }
    }

    private static async Task CheckProfileOwnershipAsync(string dir)
    {
        var ticket = Path.Combine(dir, "qq_cookie.txt");
        var cache = Path.Combine(dir, "qq_profile.json");
        File.WriteAllText(ticket, "qm_keyst=fake;uin=o0012345");
        foreach (string owner in new[] { "12345", "22345", "0", "", "o0000" })
        {
            File.WriteAllText(cache, System.Text.Json.JsonSerializer.Serialize(new
            {
                uin = owner, nick = "saved", avatar = "https://example.invalid/saved",
                isVip = true, loginType = 2, refreshKey = "never-load-this"
            }));
            int sent = 0;
            using var qq = Session(_ => { sent++; return Json(new { }); }, dir);
            Check(owner == "12345" ? qq.Nickname == "saved" && qq.IsVip : qq.Nickname == "" && !qq.IsVip,
                "规范化后只信任同账号资料");
            Check(!await qq.TryRefreshSessionAsync(true) && sent == 0, "缓存不能提供续期凭据");
        }

        File.WriteAllText(cache, """{"uin":"12345","loginType":2,"nick":"old","avatar":"old","isVip":true}""");
        foreach (string id in new[] { "", ";uin=0", ";uin=o00000", ";wxuin=12345;uin=12345" })
        {
            File.WriteAllText(ticket, "qm_keyst=fake" + id);
            using var qq = Session(_ => throw new InvalidOperationException(), dir);
            Check(qq.HasCookie && qq.Nickname == "" && qq.AvatarUrl == "" && !qq.IsVip,
                "缺少有效身份或登录类型不符时忽略缓存");
        }

        File.WriteAllText(ticket, "qm_keyst=fake;uin=12345");
        var first = Pending<HttpResponseMessage>();
        int calls = 0;
        using var ordered = Session(_ => ++calls == 1 ? first.Task : Profile("new"), dir);
        var older = ordered.LoadProfileAsync();
        Check(await ordered.CheckSavedProfileAsync(default), "新资料先完成");
        first.SetResult(await Profile("old", true));
        Check(!await older && ordered.Nickname == "new" && !ordered.IsVip &&
            ordered.AvatarUrl.EndsWith("/new"), "同账号旧资料不能覆盖新资料");
        using var restarted = Session(_ => throw new InvalidOperationException(), dir);
        Check(restarted.Nickname == "new" && !restarted.IsVip, "重启读取的也是新资料");

        var fallback = Pending<HttpResponseMessage>();
        calls = 0;
        using var partial = Session(_ => ++calls switch
        {
            1 => Json(new { req_1 = new { code = 0, data = new { Info = new { BaseInfo = new { Name = "half" } } } } }),
            2 => fallback.Task,
            _ => Profile("complete", true)
        });
        partial.SaveCookieString("qm_keyst=fake;uin=12345");
        var slow = partial.LoadProfileAsync();
        Check(calls == 2 && partial.Nickname == "", "兜底请求未完成时不发布半份资料");
        Check(await partial.LoadProfileAsync(), "并发新资料加载完成");
        fallback.SetResult(await Json(new { req_1 = new { code = 0, data = new { info = new { logo = "old" } } } }));
        Check(!await slow && partial.Nickname == "complete" && partial.IsVip &&
            partial.AvatarUrl.EndsWith("/complete"), "旧兜底请求不能覆盖完整资料");
    }

    private static async Task CheckLibraryAndAvatarAsync()
    {
        var playlists = Pending<HttpResponseMessage>();
        int calls = 0;
        using var qq = Session(_ => { calls++; return playlists.Task; });
        qq.SaveCookieString("qm_keyst=first;uin=12345");
        long login = qq.LoginGeneration;
        var load = qq.GetUserPlaylistsAsync();
        qq.SaveCookieString("qm_keyst=second;uin=23456");
        playlists.SetResult(await Json(new { req_1 = new { code = 0, data = new
        {
            v_playlist = new[] { new { tid = 42, dirId = 1, dirName = "old", nick = "old" } }
        } } }));
        Check((await load).Count == 0 && qq.Nickname == "" && calls == 1 &&
            !qq.IsCurrentLogin(login), "旧歌单、昵称和后续请求均被丢弃");

        var avatar = new AccountAvatarLoader();
        string? visible = null;
        var old = Pending<string?>();
        int downloads = 0;
        Task Update(string url)
        {
            long generation = qq.LoginGeneration;
            return avatar.LoadAsync<string>(MusicSource.QQ, generation, url,
                path => { downloads++; return path == "slow" ? old.Task : Task.FromResult<string?>(path); },
                () => qq.IsCurrentLogin(generation), image => visible = image);
        }
        await Update("original");
        var late = Update("slow");
        await Update("new");
        old.SetResult("stale");
        await late;
        await Update("new");
        Check(visible == "new" && downloads == 3, "头像已显示也能更新，过期结果无效，相同 URL 不重复下载");
        old = Pending<string?>();
        late = Update("slow");
        qq.ClearCookie();
        avatar.Reset();
        visible = null;
        old.SetResult("stale");
        await late;
        Check(visible == null, "退出后旧头像不得恢复");

        qq.SaveCookieString("qm_keyst=third;uin=34567");
        old = Pending<string?>();
        late = Update("slow");
        qq.SaveCookieString("qm_keyst=fourth;uin=45678");
        old.SetResult("previous-account");
        await late;
        Check(visible == null, "头像更新晚于换号时，账号校验单独阻止回填");
    }

    private static async Task CheckRetriesAsync()
    {
        int attempts = 0;
        using var qq = Session(_ => attempts == 1 ? throw new HttpRequestException() : Profile("online"));
        qq.SaveCookieString("qm_keyst=fake;uin=12345");
        await SessionCheckQueue.RetryTransientAsync(async () =>
        {
            attempts++;
            return await qq.CheckSavedProfileStatusAsync(default) == ProfileCheck.TransientFailure;
        }, default, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1));
        Check(attempts == 2 && qq.Nickname == "online", "暂时离线后恢复即停止重试");
        attempts = 0;
        await SessionCheckQueue.RetryTransientAsync(() => Task.FromResult(++attempts > 0),
            default, TimeSpan.Zero, TimeSpan.Zero);
        Check(attempts == 3, "持续离线只补两次");
        using var stop = new CancellationTokenSource();
        attempts = 0;
        var waiting = SessionCheckQueue.RetryTransientAsync(() => Task.FromResult(++attempts > 0),
            stop.Token, TimeSpan.FromHours(1));
        stop.Cancel();
        try { await waiting.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (OperationCanceledException) { }
        Check(waiting.IsCanceled && attempts == 1, "关闭复核时取消等待中的重试");
        using var rejected = Session(_ => Json(new { req_1 = new { code = 1000 } }));
        rejected.SaveCookieString("qm_keyst=fake");
        Check(await rejected.CheckSavedProfileStatusAsync(default) == ProfileCheck.Skipped, "鉴权拒绝不当作断网");
    }
}
