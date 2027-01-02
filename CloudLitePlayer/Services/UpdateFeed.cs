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
    string InstallerUrl, string Sha256, long Size, string MinVersion, bool Force,
    DateTimeOffset? ExpiresAt = null, string? ForceMaxVersion = null);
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
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _steps = new();
    internal string Steps => string.Join(" · ", _steps);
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
        OperationCanceledException or TimeoutException => "连接 GitHub 超时，请检查网络或代理后重试。",
        HttpRequestException when !NetworkInterface.GetIsNetworkAvailable() => "当前处于离线状态，请连接网络后重试。",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "DNS 解析失败，请检查网络或 DNS 设置。",
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "无法建立安全的 HTTPS 连接，请检查系统时间和网络。",
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => "GitHub 拒绝访问（HTTP 403），请检查网络或稍后重试。",
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "GitHub API 暂时限流，请稍后重试。",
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

    internal static bool Available(UpdateItem item, string current)
    {
        var installed = Number(current);
        var offered = Number(item.Version);
        if (offered >= installed) return offered > installed;
        if (!item.Force || item.ExpiresAt is not { } expires || expires <= DateTimeOffset.UtcNow ||
            expires <= item.PublishedAt || expires - item.PublishedAt > TimeSpan.FromDays(30) ||
            string.IsNullOrEmpty(item.ForceMaxVersion)) return false;
        return installed <= Number(item.ForceMaxVersion);
    }

    // Call only after signature verification. Do not update the watermark for an invalid rollback.
    internal static void AcceptPublished(UpdateItem item, string current, string directory)
    {
        CheckFields(item, item.Channel);
        bool rollback = item.Force && Number(item.Version) < Number(current);
        if (rollback && !Available(item, current)) throw new UpdateError("此回退授权缺失、已过期或不适用于当前版本。");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "published-" + item.Channel);
        using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        long last = 0;
        try
        {
            if (!long.TryParse(File.ReadAllText(path), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out last) || last <= 0)
                throw new UpdateError("无法确认更新清单的发布时间记录。");
        }
        catch (FileNotFoundException) { }
        long ticks = item.PublishedAt.UtcTicks;
        if (rollback && ticks < last) throw new UpdateError("此回退清单早于已验证的清单。");
        if (ticks <= last) return;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    private async Task<byte[]?> Read(string address, int limit, CancellationToken token, bool rawApi = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        bool api = request.RequestUri!.Host == "api.github.com";
        if (api) CheckApiBudget();
        if (rawApi) request.Headers.Accept.ParseAdd("application/vnd.github.raw+json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (api) ObserveApiLimits(response);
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

    // GitHub's public latest redirect is scoped to stable releases and does
    // not consume the shared anonymous REST quota. Never follow it to HTML.
    private async Task<string?> StableTag(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        using var response = await http.GetAsync(UpdateConfig.Releases + "/latest",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode is not (HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)) return null;
        var location = response.Headers.Location;
        if (location == null) return null;
        var url = location.IsAbsoluteUri ? location : new Uri(new Uri(UpdateConfig.Homepage), location);
        string prefix = UpdateConfig.Releases + "/tag/";
        return url.AbsoluteUri.StartsWith(prefix, StringComparison.Ordinal)
            ? Tag(url.AbsoluteUri[prefix.Length..]) : null;
    }

    private long _apiRetryTicks;
    private void CheckApiBudget()
    {
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _apiRetryTicks))
            throw new HttpRequestException("GitHub REST cooldown", null, HttpStatusCode.TooManyRequests);
    }

    private void ObserveApiLimits(HttpResponseMessage response)
    {
        var headers = response.Headers;
        bool depleted = headers.TryGetValues("X-RateLimit-Remaining", out var values) && values.FirstOrDefault() == "0";
        if (!depleted && response.StatusCode != HttpStatusCode.TooManyRequests &&
            !(response.StatusCode == HttpStatusCode.Forbidden && headers.RetryAfter != null)) return;
        var now = DateTimeOffset.UtcNow;
        var server = headers.Date ?? now;
        var wait = headers.RetryAfter?.Delta ?? headers.RetryAfter?.Date - server;
        if (depleted && headers.TryGetValues("X-RateLimit-Reset", out var times) &&
            long.TryParse(times.FirstOrDefault(), out long reset) && reset is > 0 and < 253402300800)
        {
            var remaining = DateTimeOffset.FromUnixTimeSeconds(reset) - server;
            if (wait == null || remaining > wait) wait = remaining;
        }
        double seconds = Math.Clamp(Math.Ceiling(wait?.TotalSeconds ?? 60) + 1, 2, 7200);
        long until = now.AddSeconds(seconds).UtcTicks;
        long previous;
        do
        {
            previous = Interlocked.Read(ref _apiRetryTicks);
            if (previous >= until) return;
        } while (Interlocked.CompareExchange(ref _apiRetryTicks, until, previous) != previous);
        UpdateConfig.Log($"GitHub API {(int)response.StatusCode} · {(depleted ? "匿名额度已用完" : "限流")}，暂停 API 请求 {seconds:F0} 秒，仍可检查签名清单");
    }

    private async Task<string?> Latest(string channel, CancellationToken token)
    {
        try
        {
            bool beta = channel == UpdateConfig.Beta;
            if (!beta)
            {
                try
                {
                    if (await StableTag(token) is { } tag) return tag;
                }
                catch (Exception ex) when (!token.IsCancellationRequested && NetworkFailure(ex))
                {
                    UpdateConfig.Log("正式版跳转不可用 · " + Explain(ex));
                }
            }
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            var bytes = await Read(UpdateConfig.Api + (beta ? "?per_page=20" : "/latest"), 1024 * 1024, limit.Token);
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

    private static bool NetworkFailure(Exception ex) =>
        ex is OperationCanceledException or TimeoutException or HttpRequestException;

    private async Task<SignedFeed?> ReadPair(string channel, bool api, CancellationToken token)
    {
        // The two files must come from one endpoint. Bound each attempt so the
        // second route fits inside the 20-second manual check deadline.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(7));
        string Url(bool signature) => UpdateConfig.ManifestUrl(channel, signature, api);
        _steps.Enqueue(channel + (api ? " API 清单" : " 原始清单"));
        var json = await Read(Url(false), 65536, limit.Token, api);
        if (json == null) return null;
        var proof = await Read(Url(true), 4096, limit.Token, api)
            ?? throw new UpdateError("缺少清单签名，无法安全更新。");
        return new SignedFeed(json, proof);
    }

    private sealed record FeedRead(SignedFeed? Feed, Exception? Failure = null);

    private async Task<FeedRead> ReadFeed(string channel, CancellationToken token)
    {
        try { return new(await ReadPair(channel, false, token)); }
        catch (Exception ex) when (!token.IsCancellationRequested && NetworkFailure(ex))
        {
            UpdateConfig.Log($"{channel} 清单连接失败，尝试同仓库 API · {Explain(ex)}");
            try { return new(await ReadPair(channel, true, token)); }
            catch (Exception fallback) when (!token.IsCancellationRequested && NetworkFailure(fallback))
            {
                UpdateConfig.Log($"{channel} 备用连接失败 · {Explain(fallback)}");
                return new(null, ex);
            }
        }
    }

    internal async Task<UpdateResult> CheckAsync(string channel, CancellationToken token)
    {
        if (!UpdateConfig.Channels.Contains(channel)) throw new UpdateError("未知的更新通道。");
        token.ThrowIfCancellationRequested();
        _steps.Clear();
        _steps.Enqueue("Releases");
        var releases = Latest(channel, token);
        var request = ReadFeed(UpdateConfig.Stable, token);
        var preview = channel == UpdateConfig.Beta ? ReadFeed(UpdateConfig.Beta, token)
            : Task.FromResult(new FeedRead(null));
        await Task.WhenAll(releases, request, preview);
        token.ThrowIfCancellationRequested();
        var latest = await releases;
        var primary = await request;
        var secondary = await preview;
        // Only transport errors are isolated. Invalid signatures, mismatched
        // channels and malformed manifests must still fail the entire check.
        _steps.Enqueue(latest == null ? "发行信息不可用" : "发行版本 " + latest);
        if (primary.Feed != null || secondary.Feed != null) _steps.Enqueue("签名校验");
        var stable = primary.Feed is { } raw ? Verify(raw, UpdateConfig.Stable) : null;
        var beta = secondary.Feed is { } pre ? Verify(pre, UpdateConfig.Beta) : null;
        var selected = beta != null && (stable == null || Number(beta.Item.Version) > Number(stable.Item.Version)) ? beta : stable;
        if (selected != null) _steps.Enqueue("已验证 " + selected.Item.Channel + " " + selected.Item.Version);
        var failure = primary.Failure ?? secondary.Failure;
        if (failure != null)
        {
            var installed = Number(BuildInfo.Version);
            if (latest != null && Number(latest) > installed &&
                (selected == null || Number(latest) > Number(selected.Item.Version)))
                throw new UpdateError($"已发布 v{BuildInfo.ShortVersion(latest)}，但无法获取对应的签名清单。{Explain(failure)}");
            // Do not infer "up to date" or force a downgrade on partial data.
            if (selected == null || Number(selected.Item.Version) <= installed)
            {
                if (latest != null && Number(latest) <= installed) return new UpdateResult(latest, null);
                throw failure;
            }
        }
        token.ThrowIfCancellationRequested();
        if (latest != null && Number(latest) > Number(BuildInfo.Version) &&
            (selected == null || Number(latest) > Number(selected.Item.Version)))
            throw new UpdateError($"已发布 v{BuildInfo.ShortVersion(latest)}，暂缺对应的签名清单，请稍后重试。");
        if (selected == null)
        {
            if (latest == null) throw new UpdateError("暂时无法获取版本信息，GitHub 可能已限流。");
            return new UpdateResult(latest, null);
        }
        AcceptPublished(selected.Item, BuildInfo.Version, UpdateConfig.DirectoryPath);
        if (latest != null && Number(latest) > Number(selected.Item.Version) && !selected.Item.Force)
            return new UpdateResult(latest, null);
        if (selected.Signer == VersionOnly && Available(selected.Item, BuildInfo.Version))
            throw new UpdateError($"已发布 v{BuildInfo.ShortVersion(selected.Item.Version)}，此版本仅提供手动安装，请前往发布页下载。");
        return new UpdateResult(selected.Item.Version, Available(selected.Item, BuildInfo.Version) ? selected : null);
    }
}
