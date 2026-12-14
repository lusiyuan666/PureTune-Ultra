using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CloudLitePlayer.Services;

internal sealed record UpdateItem(string Version, string Channel, DateTimeOffset PublishedAt, string Notes,
    string InstallerUrl, string Sha256, long Size, string MinVersion, bool Force);
internal sealed record UpdateProof(string Sha256, string SignerSha256, string Signature);
internal sealed record SignedFeed(byte[] Payload, byte[] Proof);
internal sealed record UpdateOffer(UpdateItem Item, string Signer, SignedFeed Source)
{
    internal string Details => UpdateConfig.Releases + "/tag/v" + Item.Version;
    internal bool RequiresManual => UpdateFeed.Number(BuildInfo.Version) < UpdateFeed.Number(Item.MinVersion);
}
internal sealed record UpdateResult(string Version, UpdateOffer? Offer);
internal sealed class UpdateError(string message) : Exception(message);

internal sealed class UpdateFeed(HttpClient http)
{
    internal static readonly HttpClient Client = CreateClient();
    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PureTune-Updater/1");
        return client;
    }

    internal static string Explain(Exception ex) => ex switch
    {
        UpdateError or InvalidDataException => ex.Message,
        OperationCanceledException or TimeoutException => "连接超时，请稍后重试。",
        HttpRequestException when !NetworkInterface.GetIsNetworkAvailable() => "当前处于离线状态，请连接网络后重试。",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "DNS 解析失败，请检查网络或 DNS 设置。",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "无法建立安全的 HTTPS 连接，请检查系统时间和网络。",
        HttpRequestException { StatusCode: { } status } => $"GitHub 请求失败（HTTP {(int)status}），请稍后重试。",
        HttpRequestException => "无法连接 GitHub，请检查网络或代理设置。",
        UnauthorizedAccessException => "没有写入更新目录的权限，请检查安装目录。",
        JsonException or FormatException or CryptographicException => "更新清单格式或签名无效，已停止更新。",
        IOException => "读写更新文件失败，请检查磁盘空间和文件占用。",
        _ => "更新失败，请查看更新日志。"
    };

    internal static Version Number(string value)
    {
        if (value.Length > 32 || !Regex.IsMatch(value, @"\A(?:0|[1-9]\d{0,4})(?:\.(?:0|[1-9]\d{0,4})){2,3}\z",
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking) || !Version.TryParse(value, out var v) ||
            v.Major > 65535 || v.Minor > 65535 || v.Build > 65535 || v.Revision > 65535)
            throw new UpdateError("不支持此版本号格式。");
        return new Version(v.Major, v.Minor, v.Build, Math.Max(0, v.Revision));
    }

    // The signed pin selects exactly one verification policy. A zero pin is
    // reserved for old, informational feeds and never authorizes execution.
    internal static readonly string VersionOnly = new('0', 64);
    internal static readonly string ProjectSigner = Convert.ToHexStringLower(
        SHA256.HashData(Convert.FromBase64String(UpdateConfig.PublicKey)));

    // The signed envelope binds the exact JSON bytes and the required signer.
    internal static UpdateOffer Verify(SignedFeed feed, string channel, RSA? verificationKey = null)
    {
        if (feed.Payload.Length is 0 or > 65536 || feed.Proof.Length is 0 or > 4096)
            throw new UpdateError("更新清单大小异常。");
        var proof = JsonSerializer.Deserialize<UpdateProof>(feed.Proof, UpdateConfig.Json) ?? throw new JsonException();
        var digest = Convert.ToHexStringLower(SHA256.HashData(feed.Payload));
        if (digest != proof.Sha256 || !Regex.IsMatch(proof.SignerSha256, @"\A[0-9a-f]{64}\z"))
            throw new UpdateError("更新清单 SHA-256 校验失败。");
        using var production = RSA.Create();
        production.ImportSubjectPublicKeyInfo(Convert.FromBase64String(UpdateConfig.PublicKey), out _);
        var message = Encoding.ASCII.GetBytes($"PureTune/v1\n{digest}\n{proof.SignerSha256}");
        if (!(verificationKey ?? production).VerifyData(message, Convert.FromBase64String(proof.Signature),
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw new UpdateError("更新清单数字签名不匹配。");
        var item = JsonSerializer.Deserialize<UpdateItem>(feed.Payload, UpdateConfig.Json) ?? throw new JsonException();
        CheckFields(item, channel);
        return new UpdateOffer(item, proof.SignerSha256, feed);
    }

    internal static void CheckFields(UpdateItem item, string channel)
    {
        if (!UpdateConfig.Channels.Contains(channel) || channel != item.Channel ||
            item.Size is <= 0 or > 2147483648 || item.Notes.Length > 16000 ||
            item.PublishedAt == default || item.PublishedAt > DateTimeOffset.UtcNow.AddMinutes(15) ||
            !Regex.IsMatch(item.Sha256, @"\A[0-9a-fA-F]{64}\z") || Number(item.MinVersion) > Number(item.Version))
            throw new UpdateError("清单内容或更新通道不匹配。");
        var prefix = $"{UpdateConfig.Releases}/download/v{item.Version}/";
        if (!item.InstallerUrl.StartsWith(prefix, StringComparison.Ordinal) ||
            !Regex.IsMatch(item.InstallerUrl[prefix.Length..], @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,150}\.exe\z"))
            throw new UpdateError("安装包必须来自指定仓库的 HTTPS 发布页。");
    }

    internal static bool Available(UpdateItem item, string current) =>
        Number(item.Version) > Number(current) || (item.Force && Number(item.Version) < Number(current));

    private async Task<byte[]?> Read(string address, int limit, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit) throw new UpdateError("更新响应过大。");
        await response.Content.LoadIntoBufferAsync(limit, timeout.Token);
        return await response.Content.ReadAsByteArrayAsync(timeout.Token);
    }

    private static string? Tag(string? tag)
    {
        var value = tag?.TrimStart('v');
        return value != null && Regex.IsMatch(value, @"\A[0-9]+(?:\.[0-9]+){2,3}\z") ? value : null;
    }

    private async Task<string?> Latest(string channel, CancellationToken token)
    {
        try
        {
            bool beta = channel == UpdateConfig.Beta;
            var bytes = await Read(UpdateConfig.Api + (beta ? "?per_page=20" : "/latest"), 1024 * 1024, token);
            if (bytes == null) return null;
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            var rows = beta ? root.EnumerateArray().ToArray() : new[] { root };
            return rows.Where(v => !v.GetProperty("draft").GetBoolean() &&
                    (beta || !v.GetProperty("prerelease").GetBoolean()))
                .Select(v => Tag(v.GetProperty("tag_name").GetString())).OfType<string>().OrderByDescending(Number).FirstOrDefault();
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            UpdateConfig.Log($"Releases {ex.GetType().Name} · {Explain(ex)}");
            return null;
        }
    }

    private async Task<SignedFeed?> ReadFeed(string channel, CancellationToken token)
    {
        var url = UpdateConfig.Manifest(channel);
        var json = await Read(url + "?v=" + BuildInfo.Version, 65536, token);
        if (json == null) return null;
        var proof = await Read(url + ".sig?v=" + BuildInfo.Version, 4096, token) ?? throw new UpdateError("缺少清单签名，无法安全更新。");
        return new SignedFeed(json, proof);
    }

    internal async Task<UpdateResult> CheckAsync(string channel, CancellationToken token)
    {
        if (!UpdateConfig.Channels.Contains(channel)) throw new UpdateError("未知的更新通道。");
        var releases = Latest(channel, token);
        var request = ReadFeed(UpdateConfig.Stable, token);
        var preview = channel == UpdateConfig.Beta ? ReadFeed(UpdateConfig.Beta, token) : Task.FromResult<SignedFeed?>(null);
        try { await Task.WhenAll(releases, request, preview); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException &&
            !token.IsCancellationRequested && releases.IsCompletedSuccessfully && releases.Result is { } tag &&
            Number(tag) <= Number(BuildInfo.Version))
        {
            // An API-only result can confirm the installed version. It can never authorize an update.
            UpdateConfig.Log("清单暂不可用，已从 Releases 核对版本 · " + Explain(error));
            return new UpdateResult(tag, null);
        }
        var latest = await releases;
        var stable = await request is { } raw ? Verify(raw, UpdateConfig.Stable) : null;
        var beta = await preview is { } pre ? Verify(pre, UpdateConfig.Beta) : null;
        var selected = beta != null && (stable == null || Number(beta.Item.Version) > Number(stable.Item.Version)) ? beta : stable;
        if (selected == null && latest == null && channel == UpdateConfig.Stable)
        {
            // Read only the redirect tag. Never fetch or execute release-page HTML.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using var response = await http.GetAsync(UpdateConfig.Releases + "/latest", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var prefix = UpdateConfig.Releases + "/tag/";
            if (response.Headers.Location is { } loc && loc.ToString().StartsWith(prefix, StringComparison.Ordinal))
                latest = Tag(loc.ToString()[prefix.Length..]);
        }
        token.ThrowIfCancellationRequested();
        if (latest != null && Number(latest) > Number(BuildInfo.Version) &&
            (selected == null || Number(latest) > Number(selected.Item.Version)))
            throw new UpdateError($"已发布 v{latest}，暂缺对应的签名清单，请稍后重试。");
        if (selected == null)
        {
            if (latest == null) throw new UpdateError("暂时无法获取版本信息，GitHub 可能已限流。");
            return new UpdateResult(latest, null);
        }
        if (latest != null && Number(latest) > Number(selected.Item.Version) && !selected.Item.Force)
            return new UpdateResult(latest, null);
        if (selected.Signer == VersionOnly && Available(selected.Item, BuildInfo.Version))
            throw new UpdateError($"已发布 v{selected.Item.Version}，此版本仅提供手动安装，请前往发布页下载。");
        return new UpdateResult(selected.Item.Version, Available(selected.Item, BuildInfo.Version) ? selected : null);
    }
}
