using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class SessionChecks
{
    private sealed class Reply : HttpMessageHandler
    {
        internal int Requests, Renewals, Playback;
        internal string Account = "123";
        internal string Nickname = "fixture", LastProfileTicket = "";
        internal int ProfileCalls;
        internal int Result;
        internal bool NetworkError, WrongId;
        internal TaskCompletionSource? Hold;
        internal TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage msg, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
                { Content = new StringContent(JsonSerializer.Serialize(value)) };
            if (NetworkError) throw new HttpRequestException("fixture");
            if (msg.RequestUri!.Host == "music.163.com")
            {
                if (msg.RequestUri.AbsolutePath.EndsWith("/account/get")) ProfileCalls++;
                return Result == 0 ? Json(new { code = 200, profile = new { userId = 42, nickname = Nickname, vipType = 0 } })
                                   : Json(new { code = Result });
            }
            using var body = JsonDocument.Parse(await msg.Content!.ReadAsStringAsync(ct));
            var root = body.RootElement;
            string method = root.GetProperty("req_1").GetProperty("method").GetString()!;
            if (method == "GetHomepageHeader")
            {
                LastProfileTicket = root.GetProperty("comm").GetProperty("authst").GetString()!;
                return Json(new { code = 0, req_1 = new { code = 0, data = new { Info = new
                {
                    BaseInfo = new { Name = "fixture", Avatar = "https://example.invalid/avatar" },
                    NewIconInfo = new { iconlist = Array.Empty<object>() }
                } } } });
            }
            if (method == "Login")
            {
                Interlocked.Increment(ref Renewals);
                Started.TrySetResult();
                if (Hold != null) await Hold.Task;
                return Json(new { code = 0, req_1 = new { code = Result, data = new
                    { musicid = WrongId ? "9999" : Account, musickey = "rotated", refresh_key = "nextFixture" } } });
            }
            if (method == "GetLoginUserInfo") return Json(new { code = 0, req_1 = new { code = Renewals == 0 ? 1000 : 0 } });
            Playback++;
            return Json(new { code = 0, req_1 = new { code = 0, data = new { midurlinfo = new[] {
                new { result = 104003, purl = "" } } } } });
        }
    }

    public static async Task Run()
    {
        int checks = 0;
        void Check(bool ok, string message)
        {
            if (!ok) throw new Exception(message);
            checks++;
        }
        string dir = Directory.CreateTempSubdirectory("PureTune-session-").FullName;
        const string first = "uin=123; qqmusic_key=first; refresh_key=renewFixture";
        try
        {
            var transport = new Reply { Hold = new() };
            using (var qq = new QQMusicApiClient(transport, false, dir))
            {
                Check(!await qq.LoadProfileAsync() && transport.Requests == 0, "signed-out QQ issued a request");
                Check(qq.SaveCookieString(first), "could not seed");
                long login = qq.LoginGeneration;
                var work = Enumerable.Range(0, 8).Select(_ => qq.TryRefreshSessionAsync(false)).ToArray();
                await transport.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
                transport.Hold.SetResult();
                Check((await Task.WhenAll(work)).All(v => v) && transport.Renewals == 1, "parallel refresh");
                Check(qq.LoginGeneration == login && qq.AccountId == "123", "no account switch");
                Check(await qq.LoadProfileAsync() && transport.LastProfileTicket == "rotated" &&
                    transport.Renewals == 1, "next QQ request did not use the renewed ticket");
                var cookieFile = Path.Combine(dir, "qq_cookie.txt");
                var raw = LoginFile.Read(cookieFile, out bool wasPlaintext);
                Check(!wasPlaintext && !File.ReadAllText(cookieFile).Contains("rotated"), "encrypted session");
                Check(raw.Contains("rotated") && !raw.Contains("Fixture") &&
                    File.Exists(Path.Combine(dir, "qq_renewal.bin")), "rotate and protect");
            }
            var fresh = new Reply();
            using (var reopened = new QQMusicApiClient(fresh, true, dir))
            {
                Check(reopened.AccountId == "123" && !await reopened.TryRefreshSessionAsync(false) &&
                    fresh.Requests == 0, "fresh session did not trigger early renewal");
                Check(await reopened.TryRefreshSessionAsync(true) && fresh.Renewals == 1, "resume after restart");
                reopened.ClearCookie();
                Check(!reopened.HasCookie && !File.Exists(Path.Combine(dir, "qq_renewal.bin")), "logout cleanup");
            }
            foreach (int mode in new[] { 0, 1, 2 })
            {
                var delayed = new Reply { Hold = new() };
                using var client = new QQMusicApiClient(delayed);
                client.SaveCookieString(first);
                var pending = client.TryRefreshSessionAsync(true);
                await delayed.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
                if (mode == 0) client.ClearCookie();
                if (mode == 1) client.SaveCookieString("uin=456; qqmusic_key=second");
                if (mode == 2) client.KeepSignedIn = false;
                delayed.Hold.SetResult();
                try { Check(!await pending, "stale renewal accepted"); }
                catch (OperationCanceledException) { throw new Exception("stale login should stop quietly"); }
                Check(client.AccountId == (mode == 0 ? "" : mode == 1 ? "456" : "123") &&
                    !await client.TryRefreshSessionAsync(true) && delayed.Renewals == 1, "stale identity");
            }
            foreach (var api in new[] { new Reply { Result = 1000 }, new Reply { WrongId = true }, new Reply { NetworkError = true } })
            {
                using var client = new QQMusicApiClient(api);
                client.SaveCookieString(first);
                Check(!await client.TryRefreshSessionAsync(true) && !await client.TryRefreshSessionAsync(true) &&
                    api.Requests == 1 && client.AccountId == "123", "renewal failure should cool down and retain the session");
            }
            using (var wechat = new QQMusicApiClient(new Reply()))
            {
                wechat.SaveCookieString("wxuin=123; qm_keyst=wx; refresh_token=wxFixture; wxopenid=fixture");
                Check(await wechat.TryRefreshSessionAsync(true) && wechat.AccountId == "123", "WeChat token refresh");
            }
            var legacy = new Reply();
            using (var client = new QQMusicApiClient(legacy))
            {
                client.SaveCookieString("uin=123; qqmusic_key=legacy");
                Check(!await client.TryRefreshSessionAsync(false) && client.HasCookie && legacy.Requests == 0,
                    "old login without a renewal stays available");
            }
            var music = new Reply();
            using (var q = new QQMusicApiClient(music))
            {
                q.SaveCookieString(first);
                var result = await q.GetSongUrlAsync("song", AudioQuality.Standard);
                Check(result.Url == null && music.Renewals == 1 && !q.NeedsLogin && music.Playback > 1,
                    "one renewal on confirmed expiration, no false playback success");
            }
            string path = Path.Combine(dir, "mock.json");
            File.WriteAllText(path, """{"MUSIC_U":"fake"}""");
            var ne = new Reply();
            using var n = new NeteaseApiClient(ne, path);
            Check((await n.RefreshUserProfileAsync()).UserId == 42, "sign in");
            ne.NetworkError = true;
            int count = ne.Requests;
            Check((await n.RefreshUserProfileAsync()).UserId == 42 && n.LastProfileRefreshTransientError &&
                ne.Requests == count + 3 && n.HasAccountSession, "network failure preserves state");
            n.KeepSignedIn = false;
            count = ne.Requests;
            Check((await n.RefreshUserProfileAsync()).UserId == 42 && ne.Requests == count + 1, "no automatic retries when off");
            ne.NetworkError = false;
            n.KeepSignedIn = true;
            ne.Nickname = "restored";
            int before = ne.ProfileCalls;
            var profile = await n.RefreshUserProfileAsync();
            Check(profile.IsLoggedIn && !n.LastProfileRefreshTransientError && profile.Nickname == "restored" &&
                n.CurrentUser.Nickname == "restored" && ne.ProfileCalls > before, "reconnect returned cached profile");
            ne.Result = 301;
            Check(!(await n.RefreshUserProfileAsync()).IsLoggedIn && !n.LastProfileRefreshTransientError, "confirmed expiry");
            ne.NetworkError = true;
            var task = n.RefreshUserProfileAsync();
            n.Logout();
            Check(!(await task).IsLoggedIn && !File.Exists(path), "logout during retry");
            await SessionProfileChecks.Run(dir);
            Console.WriteLine($"PASS {checks} login maintenance, concurrency, cancellation, restart, expiry and reconnect");
        }
        finally { Directory.Delete(dir, true); }
    }
}
