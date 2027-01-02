using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudLitePlayer.Services;
using CloudLitePlayer.Models;

internal static class UpdateChecks
{
    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(reply(request));
        }
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Update check failed.");
    }

    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    internal static async Task Run()
    {
        var now = DateTimeOffset.UtcNow;
        var settings = new AppSettings { LastUpdateCheck = now.AddHours(-23), LastCheckedChannel = "stable" };
        Require(!UpdateConfig.Automatic(settings, [], now));
        Require(UpdateConfig.Automatic(settings, [], now.AddHours(1)));
        Require(!UpdateConfig.Automatic(settings, ["/NOLAUNCH"], now.AddDays(2)));
        settings.AutoCheckUpdates = false;
        Require(!UpdateConfig.Automatic(settings, [], now.AddDays(2)));
        var song = new TrackItem { Id = 42, Name = "Resume", Source = MusicSource.QQ };
        settings.RememberTrack(song, 205.346, false, true);
        settings.RememberTrack(song, 0, false, true);
        Require(settings.LastPositionSeconds == 205.346);
        settings.RememberTrack(song, 0, false, false);
        Require(settings.LastPositionSeconds == 0); // explicit seek to start
        settings.RememberTrack(song, 43, true, true);
        settings.RememberTrack(new TrackItem { Id = 42, Source = MusicSource.Netease }, 0, false, true);
        Require(settings.LastPositionSeconds == 0);
        var id = Guid.NewGuid().ToString("N");
        settings.UpdateResumeId = id;
        string[] restart = ["--data-dir", "data", "--after-update", id];
        var saved = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
        Require(saved.TakeUpdateResume(restart) && !saved.TakeUpdateResume(restart));
        Require(!settings.TakeUpdateResume([]) && !settings.TakeUpdateResume(restart));
        settings.UpdateResumeId = id;
        Require(!settings.TakeUpdateResume(["--after-update", Guid.NewGuid().ToString("N")]));
        settings.UpdateResumeId = id;
        Require(!settings.TakeUpdateResume(["--after-update"]));
        settings.UpdateResumeId = id;
        settings.LastTrack = null;
        Require(!settings.TakeUpdateResume(restart));
        Console.WriteLine("PASS one-use update resume, normal launches, wrong session and missing track");
        var bytes = Encoding.UTF8.GetBytes("PureTune Ultra");
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var item = new UpdateItem("1.2.10", "stable", now, "版本测试",
            UpdateConfig.Releases + "/download/v1.2.10/setup.exe", hash, bytes.Length, "1.0.0", false);
        var release = item with { Version = "12.7.0" };
        Require(BuildInfo.ShortVersion(release.Version) == "12.7" &&
            BuildInfo.ShortVersion("12.7.1") == "12.7.1" && BuildInfo.ShortVersion("1.2.64") == "1.2.64" &&
            BuildInfo.ShortVersion("12.7.1.0") == "12.7.1.0");
        Require(UpdateFeed.Available(release, "1.2.64") && UpdateFeed.Available(release, "1.2.66") &&
            !UpdateFeed.Available(release, "12.7.0.0") && !UpdateFeed.Available(release, "12.7.1"));
        var patchRelease = release with { Version = "12.7.1" };
        Require(UpdateFeed.Available(patchRelease, "12.7.0") && UpdateFeed.Available(patchRelease, "12.7.0.0") &&
            !UpdateFeed.Available(patchRelease, "12.7.1.0") && !UpdateFeed.Available(patchRelease, "12.7.2"));
        Console.WriteLine("PASS 12.7 label, previous stable upgrade, same build and patch ordering");
        Require(UpdateFeed.Available(item, "1.2.9") && !UpdateFeed.Available(item, "1.2.10.0"));
        var rollback = item with { Force = true, ExpiresAt = now.AddDays(1), ForceMaxVersion = "1.2.11" };
        Require(!UpdateFeed.Available(item, "1.2.11") && UpdateFeed.Available(rollback, "1.2.11"));
        Require(!UpdateFeed.Available(item with { Force = true }, "1.2.11") &&
                !UpdateFeed.Available(rollback with { ExpiresAt = null }, "1.2.11") &&
                !UpdateFeed.Available(rollback with { ForceMaxVersion = null }, "1.2.11") &&
                !UpdateFeed.Available(rollback with { ExpiresAt = now.AddMinutes(-1) }, "1.2.11") &&
                !UpdateFeed.Available(rollback with { ExpiresAt = now.AddDays(31) }, "1.2.11") &&
                !UpdateFeed.Available(rollback, "1.2.12"));
        var history = Directory.CreateTempSubdirectory("pt-update-").FullName;
        try
        {
            UpdateFeed.AcceptPublished(rollback, "1.2.11", history);
            UpdateFeed.AcceptPublished(item with { PublishedAt = now.AddMinutes(1) }, "1.2.11", history);
            await Reject<UpdateError>(() => { UpdateFeed.AcceptPublished(rollback, "1.2.11", history); return Task.CompletedTask; });
        }
        finally { Directory.Delete(history, true); }
        Console.WriteLine("PASS signed rollback policy, expiry, ceiling and persistent replay protection");
        using var key = RSA.Create(2048);
        SignedFeed Sign(byte[] json)
        {
            string digest = Convert.ToHexStringLower(SHA256.HashData(json));
            var msg = Encoding.ASCII.GetBytes($"PureTune/v1\n{digest}\n{hash}");
            var proof = new UpdateProof(digest, hash, Convert.ToBase64String(key.SignData(msg,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)));
            return new(json, JsonSerializer.SerializeToUtf8Bytes(proof, UpdateConfig.Json));
        }
        var signed = Sign(JsonSerializer.SerializeToUtf8Bytes(item, UpdateConfig.Json));
        Require(UpdateFeed.Verify(Sign(JsonSerializer.SerializeToUtf8Bytes(rollback, UpdateConfig.Json)), "stable", key).Item == rollback);
        // A project-signed executable has a separate signature over its SHA-256.
        var detached = key.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        async Task CheckSignature(byte[] sig, HttpStatusCode status = HttpStatusCode.OK)
        {
            using var client = new HttpClient(new Stub(request =>
            {
                Require(request.RequestUri!.AbsoluteUri == item.InstallerUrl + ".sig");
                return new(status) { Content = new ByteArrayContent(sig) };
            }));
            await UpdatePackage.VerifyDetachedAsync(client, item, key, default);
        }
        await CheckSignature(detached);
        await Reject<UpdateError>(() => CheckSignature(detached, HttpStatusCode.NotFound));
        await Reject<UpdateError>(() => CheckSignature(detached[..^1]));
        await Reject<UpdateError>(() => CheckSignature([.. detached, 0]));
        await Reject<UpdateError>(() => CheckSignature(key.SignData("other"u8.ToArray(),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)));
        detached[0] ^= 1;
        await Reject<UpdateError>(() => CheckSignature(detached));
        Require(UpdateFeed.ProjectSigner != UpdateFeed.VersionOnly && UpdateFeed.ProjectSigner.Length == 64);
        Require(UpdateFeed.Verify(signed, "stable", key).Item == item);
        await Reject<UpdateError>(() => Task.FromResult(UpdateFeed.Verify(signed, "beta", key)));
        await Reject<UpdateError>(() => Task.FromResult(UpdateFeed.Verify(signed, "stable")));
        await Reject<UpdateError>(() => Task.FromResult(UpdateFeed.Verify(signed with { Payload = bytes }, "stable", key)));
        var extra = Sign(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(signed.Payload)[..^1] + ",\"command\":\"not allowed\"}"));
        await Reject<JsonException>(() => Task.FromResult(UpdateFeed.Verify(extra, "stable", key)));
        foreach (var url in new[] { "http://github.com/setup.exe", "https://github.com/other/setup.exe",
            item.InstallerUrl + "?command=abc", item.InstallerUrl.Replace("setup.exe", "../setup.exe") })
            await Reject<UpdateError>(() => { UpdateFeed.CheckFields(item with { InstallerUrl = url }, "stable"); return Task.CompletedTask; });
        using var api = new HttpClient(new Stub(req =>
        {
            if (req.RequestUri!.Host != "api.github.com") return new(HttpStatusCode.NotFound);
            const string prod = """{"tag_name":"v1.0.1","draft":false,"prerelease":false}""";
            const string test = """{"tag_name":"v1.0.2","draft":false,"prerelease":true}""";
            return new(HttpStatusCode.OK) { Content = new StringContent(req.RequestUri.Query == "" ? prod : $"[{prod},{test}]") };
        }));
        Require((await new UpdateFeed(api).CheckAsync("stable", default)).Version == "1.0.1");
        Require((await new UpdateFeed(api).CheckAsync("beta", default)).Version == "1.0.2");

        // Checked-in, unmodified bytes of the public v1.2.17 feed and signature.
        // No production keys or live network are needed to test both endpoints.
        using var fixture = typeof(UpdateChecks).Assembly.GetManifestResourceStream("stable-1.2.17.json")!;
        var real = JsonSerializer.Deserialize<SignedFeed>(fixture)!;
        // Use a real signed manifest and simulate responses at the HTTP boundary.
        int requests = 0, tagReads = 0;
        bool useTag = true, wrongHost = false, advanced = false;
        var testNow = DateTimeOffset.UtcNow.AddHours(-5);
        using var limited = new HttpClient(new Stub(req =>
        {
            var uri = req.RequestUri!;
            if (uri.Host == "github.com")
            {
                tagReads++;
                Require(uri.AbsoluteUri == UpdateConfig.Releases + "/latest");
                if (!useTag) throw new HttpRequestException("redirect blocked");
                string tag = advanced ? "65535.0.0" : "1.2.17";
                var url = (wrongHost ? "https://example.org/releases" : UpdateConfig.Releases) + "/tag/v" + tag;
                return new(HttpStatusCode.Found) { Headers = { Location = new Uri(url) } };
            }
            if (uri.Host == "api.github.com")
            {
                requests++;
                var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
                response.Headers.Date = testNow;
                response.Headers.Add("X-RateLimit-Remaining","0");
                response.Headers.Add("X-RateLimit-Reset",testNow.AddMinutes(32).ToUnixTimeSeconds().ToString());
                return response;
            }
            Require(uri.Host == "raw.githubusercontent.com");
            if (uri.AbsolutePath.Contains("beta")) return new(HttpStatusCode.NotFound);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(uri.AbsolutePath.EndsWith(".sig") ? real.Proof : real.Payload) };
        }));
        var throttled = new UpdateFeed(limited);
        Require((await throttled.CheckAsync("stable",default)).Version=="1.2.17" && requests==0 && tagReads==1);
        wrongHost = true;
        Require((await throttled.CheckAsync("stable",default)).Version=="1.2.17" && requests==1);
        useTag = false;
        Require((await throttled.CheckAsync("stable",default)).Version=="1.2.17" && requests==1);
        Require((await throttled.CheckAsync("beta",default)).Version=="1.2.17" && requests==1);
        useTag = true;
        wrongHost = false;
        advanced = true;
        await Reject<UpdateError>(() => throttled.CheckAsync("stable",default));
        Require(requests==1);
        Console.WriteLine("PASS latest redirect without REST, foreign tag rejection, HTTP 403 cooldown and stale manifest protection");
        var rawBlocked = true;
        var betaBlocked = false;
        var corrupt = false;
        var apiBlocked = false;
        int alternate = 0;
        using var backup = new HttpClient(new Stub(req =>
        {
            var uri = req.RequestUri!;
            string file = uri.Segments.Last();
            if (uri.AbsolutePath.Contains("/releases", StringComparison.Ordinal))
            {
                if (apiBlocked) throw new HttpRequestException("offline");
                const string entry = """{"tag_name":"v1.2.17","draft":false,"prerelease":false}""";
                return new(HttpStatusCode.OK) { Content = new StringContent(uri.Query == "" ? entry : $"[{entry}]") };
            }
            if (file.StartsWith("update-beta", StringComparison.Ordinal))
            {
                if (betaBlocked) throw new TaskCanceledException("beta timed out");
                return new(HttpStatusCode.NotFound);
            }
            if (uri.Host == "raw.githubusercontent.com")
            {
                if (rawBlocked) throw new TaskCanceledException("raw timed out");
            }
            else
            {
                Require(uri.Host=="api.github.com" && uri.AbsolutePath.StartsWith($"/repos/{UpdateConfig.Repo}/contents/") &&
                    uri.Query.StartsWith("?ref=") && req.Headers.Accept.Any(h=>h.MediaType=="application/vnd.github.raw+json"));
                if (apiBlocked) throw new HttpRequestException("offline");
                alternate++;
            }
            var data = file.EndsWith(".sig") ? real.Proof : corrupt ? bytes : real.Payload;
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        }));
        var updater = new UpdateFeed(backup);
        var fallback = await updater.CheckAsync("stable", default);
        Require(fallback.Version == "1.2.17" && alternate == 2);
        bool newer = UpdateFeed.Number(BuildInfo.Version) < UpdateFeed.Number("1.2.17");
        Require((fallback.Offer != null) == newer);
        corrupt = true;
        await Reject<UpdateError>(()=>updater.CheckAsync("stable", default));
        corrupt = false;
        rawBlocked = false;
        betaBlocked = true;
        var partial = await updater.CheckAsync("beta", default);
        Require(partial.Version == "1.2.17" && (partial.Offer != null) == newer);
        apiBlocked = true;
        Require((await updater.CheckAsync("stable", default)).Version == "1.2.17");
        rawBlocked = true;
        await Reject<OperationCanceledException>(()=>updater.CheckAsync("beta",default));
        await Reject<OperationCanceledException>(()=>updater.CheckAsync("stable",new CancellationToken(true)));
        Console.WriteLine("PASS signed second route, tampered fallback rejection, beta timeout, API unavailable, cancellation");

        var path = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            foreach (var range in new[] { true, false })
            {
                await File.WriteAllBytesAsync(path, bytes[..3]);
                using var client = new HttpClient(new Stub(req =>
                {
                    Require(req.Headers.Range!.Ranges.Single().From == 3);
                    if (!range) return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                    var content = new ByteArrayContent(bytes[3..]);
                    content.Headers.ContentRange = new ContentRangeHeaderValue(3, bytes.Length - 1, bytes.Length);
                    return new(HttpStatusCode.PartialContent) { Content = content };
                }));
                await UpdatePackage.Download(client, item, path, new Progress<Transfer>(), default);
                await using var file = File.OpenRead(path);
                Require(string.Equals(UpdatePackage.FinalPath(file), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
                await UpdatePackage.CheckHash(file, item, default);
                file.Position = 0;
                await Reject<InvalidDataException>(() => UpdatePackage.CheckHash(file, item with { Sha256 = new string('1', 64) }, default));
            }
            File.Delete(path);
            using var redirect = new HttpClient(new Stub(_ => new(HttpStatusCode.Redirect)
                { Headers = { Location = new Uri("http://example.org/x.exe") } }));
            await Reject<UpdateError>(() => UpdatePackage.Download(redirect, item, path, new Progress<Transfer>(), default));
            Require(!File.Exists(path));
            await Reject<OperationCanceledException>(() => UpdatePackage.Download(redirect, item, path, new Progress<Transfer>(), new CancellationToken(true)));
            Require(!File.Exists(path));
            File.WriteAllBytes(path, bytes);
            await Reject<UpdateError>(() => { UpdatePackage.CheckPublisher(path, hash); return Task.CompletedTask; });
        }
        finally { File.Delete(path); }
        Console.WriteLine("PASS feed/signature, detached package signature, channels, scheduling, redirects, SHA-256, range and cancellation");
    }
}
