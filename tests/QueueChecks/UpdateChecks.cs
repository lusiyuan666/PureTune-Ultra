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
        var bytes = Encoding.UTF8.GetBytes("PureTune Ultra");
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var item = new UpdateItem("1.2.10", "stable", now, "版本测试",
            UpdateConfig.Releases + "/download/v1.2.10/setup.exe", hash, bytes.Length, "1.0.0", false);
        Require(UpdateFeed.Available(item, "1.2.9") && !UpdateFeed.Available(item, "1.2.10.0"));
        Require(!UpdateFeed.Available(item, "1.2.11") && UpdateFeed.Available(item with { Force = true }, "1.2.11"));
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
