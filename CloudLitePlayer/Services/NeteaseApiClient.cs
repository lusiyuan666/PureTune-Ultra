using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public partial class NeteaseApiClient : IDisposable
{
    private const string BaseUrl = "https://music.163.com";
    private const string EapiBaseUrl = "https://interfacepc.music.163.com";
    private const string PcAppVersion = "3.1.17.204416";
    private const string PcOsVersion = "Microsoft-Windows-10-Professional-build-19045-64bit";
    private const string PcChannel = "netease";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; WOW64) AppleWebKit/537.36 (KHTML, like Gecko) Safari/537.36 Chrome/91.0.4472.164 NeteaseMusicDesktop/3.1.29.205117";
    private const string WeApiUserAgent =
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36 Edg/124.0.0.0";

    // Cookies are managed explicitly so QR candidates never rotate the active session.
    private CookieContainer _cookies = new();
    private readonly object _sessionLock = new();
    private readonly SemaphoreSlim _qrGate = new(1, 1);
    private readonly HttpClient _http;
    private readonly HttpClient _audioHttp;
    private readonly NeteaseAudioUrlPolicy _audioPolicy;
    internal Action<string, JsonElement>? RequestPayloadObserver { get; set; }
    private readonly string? _sessionFilePath;
    private long _sessionRevision;
    // QR identity changes are independent of active MUSIC_A/MUSIC_U ticket rotations.
    // Read and update this generation only under _sessionLock.
    private long _identityGeneration;
    private QrCandidate? _qrCandidate;
    private readonly Dictionary<(long SongId, AudioQuality Quality), (string Url, string? Level, long Size, SongLevel? Gain, DateTime ExpiresAt)> _urlCache = new();
    private readonly Dictionary<long, long> _urlCacheVersions = new();
    private readonly object _urlCacheLock = new();

    private sealed class QrCandidate
    {
        public CookieContainer Cookies { get; } = new();
        public string? Key { get; set; }
        public bool Confirmed { get; set; }
        public bool Completed { get; set; }
        public long IdentityGeneration { get; set; }
    }

    internal static bool LoginFailure(Exception error) => error is ServiceException { Code: 301 or 401 };

    private sealed class ServiceException(int code) : HttpRequestException($"NetEase service code {code}.", null,
        code is >= 400 and <= 599 ? (HttpStatusCode)code : null)
    {
        public int Code { get; } = code;
    }

    public UserProfile CurrentUser { get; private set; } = new();
    internal bool KeepSignedIn { get; set; } = true;
    internal bool LastProfileRefreshTransientError { get; private set; }
    private long _profileRequest;
    public long SessionRevision => Interlocked.Read(ref _sessionRevision);
    /// <summary>Queued after a revision changes; callbacks may arrive out of order. Read SessionRevision before using cached state.</summary>
    public event Action<long>? SessionChanged;
    internal bool HasAccountSession
    {
        get { lock (_sessionLock) return CookieValue(_cookies, "MUSIC_U").Length > 0; }
    }

    public NeteaseApiClient() : this(new ReadFallback(CreateHandler()), DefaultSessionPath()) { }

    /// <summary>Inject a transport for offline verification. A null path disables session-file I/O.</summary>
    public NeteaseApiClient(HttpMessageHandler handler, string? sessionFilePath = null,
        NeteaseAudioUrlPolicy? audioPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (handler is HttpClientHandler native)
        {
            native.UseCookies = false;
            native.AllowAutoRedirect = false;
        }
        _sessionFilePath = sessionFilePath;
        _audioPolicy = audioPolicy ?? new NeteaseAudioUrlPolicy();
        _audioHttp = _audioPolicy.CreateHttpClient();
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", BaseUrl + "/");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Origin", BaseUrl);
        LoadSession();
        ApplyPcIdentity(_cookies);
    }

    private static HttpClientHandler CreateHandler() => new()
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    };

    private static string DefaultSessionPath() => Path.Combine(
        AppPaths.DataDirectory, "session.json");

    private static void AddCookie(CookieContainer cookies, string name, string value) =>
        cookies.Add(new Cookie(name, value, "/", ".music.163.com"));

    private static void ApplyPcIdentity(CookieContainer cookies)
    {
        AddCookie(cookies, "os", "pc");
        AddCookie(cookies, "appver", PcAppVersion);
        AddCookie(cookies, "osver", PcOsVersion);
        AddCookie(cookies, "channel", PcChannel);
    }

    private static string CookieValue(CookieContainer cookies, string name) =>
        cookies.GetCookies(new Uri(BaseUrl))[name]?.Value ?? string.Empty;

    private static string GetCsrfToken(CookieContainer cookies) =>
        CookieValue(cookies, "__csrf") is { Length: > 0 } csrf ? csrf : CookieValue(cookies, "__csrf_token");

    private CookieContainer SessionCookies()
    {
        lock (_sessionLock) return _cookies;
    }

    private void ClearUrlCache()
    {
        var revision = Interlocked.Increment(ref _sessionRevision);
        lock (_urlCacheLock)
        {
            _urlCache.Clear();
            _urlCacheVersions.Clear();
        }
        var subscribers = SessionChanged?.GetInvocationList();
        if (subscribers == null) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            // Never execute external callbacks synchronously under _sessionLock. One subscriber's
            // failure must not prevent the others from invalidating their state.
            foreach (var subscriber in subscribers)
            {
                try { ((Action<long>)subscriber)(revision); }
                catch (Exception) { }
            }
        });
    }

    private void LoadSession()
    {
        if (_sessionFilePath == null) return;
        try
        {
            if (!File.Exists(_sessionFilePath)) return;
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(LoginFile.Read(_sessionFilePath, out var legacy));
            if (values == null) return;
            var parsed = new CookieContainer();
            foreach (var entry in values)
                if (!string.IsNullOrEmpty(entry.Value)) AddCookie(parsed, entry.Key, entry.Value);
            _cookies = parsed;
            if (legacy) SaveSession();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or CookieException)
        {
            // A damaged local snapshot does not prevent starting a fresh session.
        }
    }

    public void SaveSession()
    {
        if (_sessionFilePath == null) return;
        lock (_sessionLock)
        {
            try
            {
                var values = new Dictionary<string, string>();
                foreach (Cookie cookie in _cookies.GetCookies(new Uri(BaseUrl))) values[cookie.Name] = cookie.Value;
                LoginFile.Save(_sessionFilePath, JsonSerializer.Serialize(values));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Logout()
    {
        lock (_sessionLock)
        {
            _identityGeneration++;
            _qrCandidate = null;
            _cookies = new CookieContainer();
            LastProfileRefreshTransientError = false;
            ApplyPcIdentity(_cookies);
            CurrentUser = new UserProfile();
            ClearUrlCache();
            try
            {
                if (_sessionFilePath != null) LoginFile.Clear(_sessionFilePath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static Dictionary<string, object?> Payload(object payload) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(payload)) ?? new();

    private Task<JsonDocument> PostWeApiAsync(string path, object payload, CancellationToken ct = default) =>
        PostWeApiWithCookiesAsync(path, payload, SessionCookies(), ct);

    private async Task<JsonDocument> PostWeApiWithCookiesAsync(string path, object payload, CookieContainer cookies,
        CancellationToken ct, params int[] allowedCodes)
    {
        ct.ThrowIfCancellationRequested();
        var outgoing = Payload(payload);
        var csrf = GetCsrfToken(cookies);
        outgoing["e_r"] = false;
        outgoing["csrf_token"] = csrf;
        RequestPayloadObserver?.Invoke(path, JsonSerializer.SerializeToElement(outgoing));
        var encrypted = NeteaseCrypto.EncryptWeApi(JsonSerializer.Serialize(outgoing));
        var url = BaseUrl + path;
        if (!string.IsNullOrEmpty(csrf))
            url += (url.Contains('?') ? "&" : "?") + "csrf_token=" + Uri.EscapeDataString(csrf);
        return await SendFormAsync(url, encrypted, WeApiUserAgent, cookies, ct, allowedCodes);
    }

    private async Task<JsonDocument> PostEApiAsync(string apiPath, object payload, CancellationToken ct = default,
        CookieContainer? listeningSession = null)
    {
        ct.ThrowIfCancellationRequested();
        var cookies = listeningSession ?? SessionCookies();
        var header = new Dictionary<string, object?>
        {
            ["os"] = "pc", ["appver"] = PcAppVersion, ["osver"] = PcOsVersion, ["channel"] = PcChannel,
            ["__csrf"] = GetCsrfToken(cookies),
            ["requestId"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "_" +
                Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()
        };
        foreach (var name in new[] { "MUSIC_U", "MUSIC_A", "NMTID", "deviceId" })
        {
            var value = CookieValue(cookies, name);
            if (value.Length > 0) header[name] = value;
        }
        if (listeningSession != null)
            foreach (var name in new[] { "os", "appver", "osver", "channel" })
                header[name] = CookieValue(cookies, name);
        var outgoing = Payload(payload);
        outgoing["e_r"] = false;
        outgoing["header"] = header;
        RequestPayloadObserver?.Invoke(apiPath, JsonSerializer.SerializeToElement(outgoing));
        var encrypted = NeteaseCrypto.EncryptEApi(apiPath, JsonSerializer.Serialize(outgoing));
        var endpoint = listeningSession == null ? EapiBaseUrl : "https://clientlog.music.163.com";
        return await SendFormAsync(endpoint + apiPath.Replace("/api/", "/eapi/"), encrypted,
            UserAgent, cookies, ct);
    }

    private async Task<JsonDocument> SendFormAsync(string url, IEnumerable<KeyValuePair<string, string>> form,
        string userAgent, CookieContainer cookies, CancellationToken ct, params int[] allowedCodes)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new FormUrlEncodedContent(form);
        request.Content.Headers.ContentType!.CharSet = "utf-8";
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
        var cookieHeader = cookies.GetCookieHeader(new Uri(url));
        if (cookieHeader.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
        using var response = await _http.SendAsync(request, ct);
        ct.ThrowIfCancellationRequested();
        response.EnsureSuccessStatusCode();
        AbsorbResponseCookies(cookies, new Uri(url), response);
        var text = await response.Content.ReadAsStringAsync(ct);
        var document = JsonDocument.Parse(text);
        try
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Expected an object response.");
            if (root.TryGetProperty("cookie", out var cookie) && cookie.ValueKind == JsonValueKind.String)
                AbsorbCompactCookies(cookies, cookie.GetString() ?? string.Empty);
            var code = ReadInt(root, "code");
            if (code != 0 && code != 200 && code != 201 && !allowedCodes.Contains(code)) throw new ServiceException(code);
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private void AbsorbResponseCookies(CookieContainer cookies, Uri uri, HttpResponseMessage response)
    {
        lock (_sessionLock)
        {
            var previous = CookieValue(cookies, "MUSIC_U") + "|" + CookieValue(cookies, "MUSIC_A");
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var value in values)
                {
                    // Plugin sessions are a compact service-wide Cookie header. Normalize host-only
                    // rotations too, so a music.163.com QR session also reaches interfacepc.
                    try
                    {
                        var parsed = new CookieContainer();
                        parsed.SetCookies(uri, value);
                        foreach (Cookie cookie in parsed.GetCookies(uri))
                            cookies.Add(new Cookie(cookie.Name, cookie.Value, "/", ".music.163.com")
                            {
                                Secure = cookie.Secure, HttpOnly = cookie.HttpOnly, Expires = cookie.Expires
                            });
                        // Expired rotations are omitted by GetCookies; explicitly remove their field.
                        if (parsed.GetCookies(uri).Count == 0)
                        {
                            var field = value.Split(';', 2)[0];
                            var separator = field.IndexOf('=');
                            if (separator > 0) AddCookie(cookies, field[..separator].Trim(), "");
                        }
                    }
                    catch (CookieException) { }
                }
            }
            InvalidateRotatedSession(cookies, previous);
        }
    }

    private void AbsorbCompactCookies(CookieContainer cookies, string text)
    {
        lock (_sessionLock)
        {
            var previous = CookieValue(cookies, "MUSIC_U") + "|" + CookieValue(cookies, "MUSIC_A");
            foreach (var part in text.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var segment = part.Trim();
                if (segment.StartsWith("set-cookie:", StringComparison.OrdinalIgnoreCase)) segment = segment[11..].Trim();
                if (segment.StartsWith("cookie:", StringComparison.OrdinalIgnoreCase)) segment = segment[7..].Trim();
                var equals = segment.IndexOf('=');
                if (equals <= 0) continue;
                var name = segment[..equals].Trim();
                if (name.ToLowerInvariant() is "domain" or "path" or "expires" or "max-age" or "samesite" or "priority") continue;
                try { AddCookie(cookies, name, segment[(equals + 1)..].Trim()); } catch (CookieException) { }
            }
            InvalidateRotatedSession(cookies, previous);
        }
    }

    private void InvalidateRotatedSession(CookieContainer cookies, string previous)
    {
        if (ReferenceEquals(cookies, _cookies) && previous != CookieValue(cookies, "MUSIC_U") + "|" + CookieValue(cookies, "MUSIC_A"))
        {
            // An adopted candidate shares active cookies and no longer proves a login after its
            // last ticket is removed. Pending candidates own isolated cookies and remain usable.
            if (_qrCandidate is { Completed: true } candidate && ReferenceEquals(candidate.Cookies, cookies) &&
                CookieValue(cookies, "MUSIC_U").Length == 0 && CookieValue(cookies, "MUSIC_A").Length == 0)
            {
                _identityGeneration++;
                _qrCandidate = null;
            }
            ClearUrlCache();
        }
    }

    private static long ReadLong(JsonElement value, string property)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(property, out var number)) return 0;
        if (number.ValueKind == JsonValueKind.Number && number.TryGetInt64(out var result)) return result;
        return number.ValueKind == JsonValueKind.String && long.TryParse(number.GetString(),
            System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out result) ? result : 0;
    }

    private static int ReadInt(JsonElement value, string property)
    {
        var number = ReadLong(value, property);
        return number is >= int.MinValue and <= int.MaxValue ? (int)number : 0;
    }

    // Cancellation, throttling and risk challenges must reach callers, not trigger endpoint ladders.
    private static bool CanIgnoreEndpointError(Exception error, CancellationToken ct) =>
        !ct.IsCancellationRequested &&
        error is not ServiceException { Code: 405 or 429 or 460 or 461 or 462 or 480 or 481 or 8821 } &&
        error is not HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized };

    #region QR Login & User Account

    public async Task<string?> CreateQrKeyAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        QrCandidate candidate;
        lock (_sessionLock)
        {
            // Invalidate the old key immediately, including a profile fetch currently holding the gate.
            candidate = new QrCandidate { IdentityGeneration = ++_identityGeneration };
            ApplyPcIdentity(candidate.Cookies);
            _qrCandidate = candidate;
        }
        var enteredGate = false;
        try
        {
            await _qrGate.WaitAsync(ct);
            enteredGate = true;
            lock (_sessionLock)
                if (!ReferenceEquals(candidate, _qrCandidate) || candidate.IdentityGeneration != _identityGeneration) return null;
            using var document = await SendFormAsync(BaseUrl + "/api/login/qrcode/unikey",
                new Dictionary<string, string> { ["type"] = "3" }, UserAgent, candidate.Cookies, ct);
            var root = document.RootElement;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object) root = data;
            var key = root.TryGetProperty("unikey", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            lock (_sessionLock)
            {
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(candidate, _qrCandidate) || candidate.IdentityGeneration != _identityGeneration) return null;
                candidate.Key = key;
            }
            return key;
        }
        catch
        {
            lock (_sessionLock)
                if (ReferenceEquals(candidate, _qrCandidate)) _qrCandidate = null;
            throw;
        }
        finally { if (enteredGate) _qrGate.Release(); }
    }

    public static string GetQrLoginUrl(string unikey) => BaseUrl + "/login?codekey=" + Uri.EscapeDataString(unikey);

    /// <summary>
    /// 800=expired/stale, 801=waiting, 802=confirming/profile pending, 8821=phone challenge.
    /// 803 is returned only after verifying and adopting the candidate account. After confirmation,
    /// subsequent calls query the candidate profile only; a consumed key is never polled again.
    /// </summary>
    public async Task<(int Code, string Message)> CheckQrStatusAsync(string unikey, CancellationToken ct = default)
    {
        await _qrGate.WaitAsync(ct);
        QrCandidate? candidate = null;
        try
        {
            lock (_sessionLock)
            {
                if (_qrCandidate is not { } active || active.Key != unikey || active.IdentityGeneration != _identityGeneration)
                    return (800, "二维码已失效，请刷新。");
                candidate = active;
                if (candidate.Completed) return (803, "登录成功。");
            }
            if (!candidate.Confirmed)
            {
                using var document = await SendFormAsync(BaseUrl + "/api/login/qrcode/client/login",
                    new Dictionary<string, string> { ["key"] = unikey, ["type"] = "3", ["secureCaptcha"] = "" },
                    UserAgent, candidate.Cookies, ct, 800, 801, 802, 803, 8821);
                var root = document.RootElement;
                var code = ReadInt(root, "code");
                var message = root.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() ?? "" : "";
                lock (_sessionLock)
                {
                    if (!ReferenceEquals(candidate, _qrCandidate) || candidate.IdentityGeneration != _identityGeneration)
                        return (800, "二维码已失效，请刷新。");
                    if (code == 800) _qrCandidate = null;
                    if (code != 803) return (code, message);
                    candidate.Confirmed = true;
                }
            }
            var user = await FetchProfileAsync(candidate.Cookies, ct);
            lock (_sessionLock)
            {
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(candidate, _qrCandidate) || candidate.IdentityGeneration != _identityGeneration)
                    return (800, "二维码已失效，请刷新。");
                if (!user.IsLoggedIn || (CookieValue(candidate.Cookies, "MUSIC_U").Length == 0 &&
                    CookieValue(candidate.Cookies, "MUSIC_A").Length == 0))
                    return (802, "已确认，正在等待账号会话生效。");
                ApplyPcIdentity(candidate.Cookies);
                _cookies = candidate.Cookies;
                LastProfileRefreshTransientError = false;
                CurrentUser = user;
                ClearUrlCache();
                candidate.IdentityGeneration = ++_identityGeneration;
                candidate.Completed = true;
                SaveSession();
            }
            return (803, "登录成功。");
        }
        catch (Exception ex) when (candidate?.Confirmed == true && !ct.IsCancellationRequested &&
            ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException)
        {
            lock (_sessionLock)
                return ReferenceEquals(candidate, _qrCandidate) && candidate.IdentityGeneration == _identityGeneration
                    ? (802, "已确认，正在重试获取账号资料。") : (800, "二维码已失效，请刷新。");
        }
        catch
        {
            lock (_sessionLock)
                if (ReferenceEquals(candidate, _qrCandidate)) _qrCandidate = null;
            throw;
        }
        finally { _qrGate.Release(); }
    }

    private async Task<UserProfile> FetchProfileAsync(CookieContainer cookies, CancellationToken ct)
    {
        using var document = await PostWeApiWithCookiesAsync("/weapi/w/nuser/account/get", new { }, cookies, ct, 301, 302);
        var root = document.RootElement;
        if (ReadInt(root, "code") is 301 or 302) return new UserProfile();
        var envelope = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object ? data : root;
        var hasProfile = envelope.TryGetProperty("profile", out var profile) && profile.ValueKind == JsonValueKind.Object;
        if (!hasProfile) hasProfile = root.TryGetProperty("profile", out profile) && profile.ValueKind == JsonValueKind.Object;
        var hasAccount = envelope.TryGetProperty("account", out var account) && account.ValueKind == JsonValueKind.Object;
        if (!hasAccount) hasAccount = root.TryGetProperty("account", out account) && account.ValueKind == JsonValueKind.Object;
        var id = hasProfile ? ReadLong(profile, "userId") : 0;
        if (id <= 0 && hasProfile) id = ReadLong(profile, "id");
        if (id <= 0 && hasAccount) id = ReadLong(account, "id");
        // A partial profile object is not an explicit sign-out. Preserve the current
        // identity on malformed replies, while still accepting null guest profiles.
        if (id <= 0)
        {
            bool explicitGuest = false;
            foreach (var obj in new[] { envelope, root })
            {
                foreach (var key in new[] { "profile", "account" })
                {
                    if (!obj.TryGetProperty(key, out var field)) continue;
                    if (field.ValueKind != JsonValueKind.Null) throw new JsonException("Incomplete account response.");
                    explicitGuest = true;
                }
            }
            if (!explicitGuest) throw new JsonException("Missing account response.");
            return new UserProfile();
        }
        var name = hasProfile && profile.TryGetProperty("nickname", out var nickname) && nickname.ValueKind == JsonValueKind.String
            ? nickname.GetString() ?? "" : "";
        if (name.Length == 0 && hasAccount && account.TryGetProperty("userName", out var userName) && userName.ValueKind == JsonValueKind.String)
            name = userName.GetString() ?? "";
        return new UserProfile
        {
            UserId = id, Nickname = name.Length > 0 ? name : "网易云用户",
            AvatarUrl = hasProfile && profile.TryGetProperty("avatarUrl", out var avatar) && avatar.ValueKind == JsonValueKind.String
                ? EnsureHttps(avatar.GetString() ?? "") : "",
            VipType = hasProfile ? ReadInt(profile, "vipType") : 0,
            MembershipKnown = hasProfile && profile.TryGetProperty("vipType", out var vip) &&
                vip.ValueKind == JsonValueKind.Number && vip.TryGetInt32(out var tier) && tier >= 0
        };
    }

    public async Task<UserProfile> RefreshUserProfileAsync(CancellationToken ct = default)
    {
        CookieContainer cookies;
        long request;
        lock (_sessionLock) { request = ++_profileRequest; cookies = _cookies; }
        bool Current() => ReferenceEquals(cookies, _cookies) && request == _profileRequest;
        // One bounded re-read permits a response's own ticket rotation without publishing a stale profile.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            long revision;
            lock (_sessionLock)
            {
                if (!Current()) return CurrentUser;
                revision = _sessionRevision;
            }
            UserProfile user;
            for (int retry = 0; ; retry++)
            {
                try
                {
                    user = await FetchProfileAsync(cookies, ct);
                    break;
                }
                catch (Exception error) when (LoginFailure(error) ||
                    error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized })
                {
                    user = new UserProfile();
                    break;
                }
                catch (Exception error) when (!ct.IsCancellationRequested &&
                    error is HttpRequestException or OperationCanceledException or JsonException or IOException)
                {
                    lock (_sessionLock)
                    {
                        if (!Current()) return CurrentUser;
                        if (!KeepSignedIn || retry >= 2 || !HasAccountSession)
                        {
                            LastProfileRefreshTransientError = HasAccountSession;
                            return CurrentUser;
                        }
                    }
                    await Task.Delay(retry == 0 ? 800 : 1800, ct);
                    lock (_sessionLock)
                    {
                        if (!Current() || !KeepSignedIn || !HasAccountSession) return CurrentUser;
                    }
                }
            }
            lock (_sessionLock)
            {
                ct.ThrowIfCancellationRequested();
                if (!Current()) return CurrentUser;
                if (revision != _sessionRevision)
                {
                    if (attempt == 0) continue;
                    return CurrentUser;
                }
                if (CookieValue(cookies, "MUSIC_U").Length == 0 && CookieValue(cookies, "MUSIC_A").Length == 0)
                    user = new UserProfile();
                LastProfileRefreshTransientError = false;
                if (user.IsLoggedIn && HasAccountSession && attempt > 0) SaveSession();
                var accountChanged = CurrentUser.UserId != user.UserId;
                CurrentUser = user;
                if (accountChanged)
                {
                    _identityGeneration++;
                    _qrCandidate = null;
                    ClearUrlCache();
                }
            }
            if (!user.IsLoggedIn)
            {
                try { await EnsureGuestCookieAsync(ct); }
                catch (Exception error) when (!ct.IsCancellationRequested &&
                    error is HttpRequestException or OperationCanceledException or JsonException) { }
            }
            ct.ThrowIfCancellationRequested();
            return CurrentUser;
        }
        return CurrentUser;
    }

    private async Task EnsureGuestCookieAsync(CancellationToken ct = default)
    {
        var cookies = SessionCookies();
        if (CookieValue(cookies, "MUSIC_A").Length > 0 || CookieValue(cookies, "MUSIC_U").Length > 0) return;
        var deviceId = CookieValue(cookies, "deviceId");
        if (deviceId.Length == 0)
        {
            deviceId = Guid.NewGuid().ToString("N").ToUpperInvariant();
            AddCookie(cookies, "deviceId", deviceId);
        }
        using var document = await PostWeApiWithCookiesAsync("/weapi/register/anonimous", new
        {
            username = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{deviceId} 1"))
        }, cookies, ct);
    }

    #endregion

    #region Playlists, Daily Recommend & Search

    public async Task<List<PlaylistItem>> GetUserPlaylistsAsync(long userId, CancellationToken ct = default, bool requireComplete = false)
    {
        var list = new List<PlaylistItem>();
        var seen = new HashSet<long>();
        while (true)
        {
            int before = list.Count;
            using var doc = await PostWeApiAsync("/weapi/user/playlist", new
            {
                uid = userId,
                limit = 100,
                offset = list.Count,
                includeVideo = true
            }, ct);

            if ((requireComplete && ReadInt(doc.RootElement, "code") != 200) ||
                !doc.RootElement.TryGetProperty("playlist", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                if (requireComplete) throw new InvalidDataException("无法核对网易云歌单目录");
                break;
            }
            foreach (var item in arr.EnumerateArray())
            {
                long creatorId = 0;
                string creatorName = "";
                if (item.TryGetProperty("creator", out var creator) && creator.ValueKind == JsonValueKind.Object)
                {
                    creatorId = creator.TryGetProperty("userId", out var cid) ? cid.GetInt64() : 0;
                    creatorName = creator.TryGetProperty("nickname", out var cn) ? cn.GetString() ?? "" : "";
                }

                list.Add(new PlaylistItem
                {
                    Id = item.TryGetProperty("id", out var id) ? id.GetInt64() : 0,
                    Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                    CoverUrl = EnsureHttps(item.TryGetProperty("coverImgUrl", out var cov) ? cov.GetString() ?? "" : ""),
                    TrackCount = item.TryGetProperty("trackCount", out var tc) ? tc.GetInt32() : 0,
                    CreatorName = creatorName,
                    Description = item.TryGetProperty("description", out var desc) ? desc.GetString() ?? "" : "",
                    ExternalKind = item.TryGetProperty("specialType", out var type) && type.TryGetInt32(out int kind) ? kind : -1,
                    IsMine = creatorId == userId
                });
            }
            if (!requireComplete) break;
            if (list.Skip(before).Any(p => p.Id <= 0 || !seen.Add(p.Id)))
                throw new InvalidDataException("歌单目录分页异常");
            if (doc.RootElement.TryGetProperty("more", out var more) ? more.ValueKind == JsonValueKind.False : arr.GetArrayLength() < 100)
                break;
            if (list.Count == before) throw new InvalidDataException("歌单目录未读取完整");
        }
        return list;
    }

    public async Task<List<PlaylistItem>> GetPersonalizedPlaylistsAsync(int limit = 14, CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        using var doc = await PostWeApiAsync("/weapi/personalized/playlist", new { limit, total = true, n = 1000 }, ct);
        if (doc.RootElement.TryGetProperty("result", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                long playCount = 0;
                if (item.TryGetProperty("playCount", out var pc) && pc.ValueKind == JsonValueKind.Number)
                    playCount = (long)pc.GetDouble();

                list.Add(new PlaylistItem
                {
                    Id = item.TryGetProperty("id", out var id) ? id.GetInt64() : 0,
                    Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                    CoverUrl = EnsureHttps(item.TryGetProperty("picUrl", out var cov) ? cov.GetString() ?? "" : ""),
                    TrackCount = item.TryGetProperty("trackCount", out var tc) ? tc.GetInt32() : 0,
                    PlayCount = playCount
                });
            }
        }
        return list;
    }

    /// <summary>分页拉取网易云热门精选歌单，支持按偏移量「换一批」刷新。</summary>
    public async Task<List<PlaylistItem>> GetTopPlaylistsAsync(int limit = 12, int offset = 0, string cat = "全部", CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        try
        {
            using var doc = await PostWeApiAsync("/weapi/playlist/list", new
            {
                cat,
                order = "hot",
                limit,
                offset,
                total = true
            }, ct);
            if (doc.RootElement.TryGetProperty("playlists", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    long playCount = 0;
                    if (item.TryGetProperty("playCount", out var pc) && pc.ValueKind == JsonValueKind.Number)
                        playCount = (long)pc.GetDouble();

                    list.Add(new PlaylistItem
                    {
                        Id = item.TryGetProperty("id", out var id) ? id.GetInt64() : 0,
                        Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                        CoverUrl = EnsureHttps(item.TryGetProperty("coverImgUrl", out var cov) ? cov.GetString() ?? "" : ""),
                        TrackCount = item.TryGetProperty("trackCount", out var tc) ? tc.GetInt32() : 0,
                        PlayCount = playCount
                    });
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return list;
    }

    public async Task<List<PlaylistItem>> GetTopListsAsync(int limit = 8, CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        try
        {
            using var doc = await PostWeApiAsync("/weapi/toplist", new { }, ct);
            if (doc.RootElement.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray().Take(limit))
                {
                    long playCount = 0;
                    if (item.TryGetProperty("playCount", out var pc) && pc.ValueKind == JsonValueKind.Number)
                        playCount = (long)pc.GetDouble();

                    list.Add(new PlaylistItem
                    {
                        Id = item.TryGetProperty("id", out var id) ? id.GetInt64() : 0,
                        Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                        CoverUrl = EnsureHttps(item.TryGetProperty("coverImgUrl", out var cov) ? cov.GetString() ?? "" : ""),
                        TrackCount = item.TryGetProperty("trackCount", out var tc) ? tc.GetInt32() : 0,
                        PlayCount = playCount,
                        UpdateFrequency = item.TryGetProperty("updateFrequency", out var uf) ? uf.GetString() ?? "" : ""
                    });
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return list;
    }

    /// <summary>快速拉取歌单/排行榜第 1 首歌曲的高清专辑封面（仅取 n=1，极轻量）。</summary>
    public async Task<string?> GetPlaylistFirstTrackCoverAsync(long playlistId, CancellationToken ct = default)
    {
        if (playlistId <= 0) return null;
        try
        {
            using var doc = await PostWeApiAsync("/weapi/v6/playlist/detail", new { id = playlistId, n = 1, s = 0 }, ct);
            if (doc.RootElement.TryGetProperty("playlist", out var pl) &&
                pl.TryGetProperty("tracks", out var tracks) &&
                tracks.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tracks.EnumerateArray())
                {
                    if (t.TryGetProperty("al", out var al) &&
                        al.TryGetProperty("picUrl", out var pic) &&
                        pic.ValueKind == JsonValueKind.String)
                    {
                        var url = EnsureHttps(pic.GetString() ?? string.Empty);
                        if (!string.IsNullOrEmpty(url))
                            return url;
                    }
                    break;
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return null;
    }

    /// <summary>获取当前登录网易云账号收藏的专辑列表。</summary>
    public async Task<List<AlbumItem>> GetCollectedAlbumsAsync(int limit = 50, CancellationToken ct = default)
    {
        var list = new List<AlbumItem>();
        if (!CurrentUser.IsLoggedIn) return list;
        try
        {
            using var doc = await PostWeApiAsync("/weapi/album/sublist", new { limit, offset = 0, total = true }, ct);
            if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    long id = item.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var aid) ? aid : 0;
                    string name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    if (id <= 0 || string.IsNullOrEmpty(name)) continue;

                    string artist = string.Empty;
                    if (item.TryGetProperty("artists", out var ars) && ars.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in ars.EnumerateArray())
                        {
                            if (a.TryGetProperty("name", out var an))
                            {
                                artist = an.GetString() ?? string.Empty;
                                break;
                            }
                        }
                    }

                    list.Add(new AlbumItem
                    {
                        Id = id,
                        Source = MusicSource.Netease,
                        Name = name,
                        ArtistName = artist,
                        CoverUrl = EnsureHttps(item.TryGetProperty("picUrl", out var pEl) ? pEl.GetString() ?? "" : ""),
                        Size = item.TryGetProperty("size", out var sEl) && sEl.TryGetInt32(out var sz) ? sz : 0,
                        PublishTimeMs = item.TryGetProperty("subTime", out var st) && st.TryGetInt64(out var ms) ? ms : 0
                    });
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return list;
    }

    public async Task<List<TrackItem>> GetPersonalizedNewSongsAsync(int limit = 10, CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        try
        {
            using var doc = await PostWeApiAsync("/weapi/personalized/newsong", new { type = "recommend", limit, areaId = 0 }, ct);
            if (doc.RootElement.TryGetProperty("result", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.TryGetProperty("song", out var song) && song.ValueKind == JsonValueKind.Object)
                    {
                        var track = ParseTrack(song, idx++);
                        if (string.IsNullOrEmpty(track.CoverUrl) && item.TryGetProperty("picUrl", out var pic))
                            track.CoverUrl = EnsureHttps(pic.GetString() ?? "");
                        list.Add(track);
                    }
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return list;
    }

    // null means the snapshot is unavailable. A confirmed empty list clears the last cached heart.
    public async Task<HashSet<long>?> GetLikedSongIdsAsync(long userId, CancellationToken ct = default)
    {
        if (userId <= 0) return null;
        try
        {
            using var doc = await PostWeApiAsync("/weapi/song/like/get", new { uid = userId }, ct);
            if (ReadInt(doc.RootElement, "code") != 200 ||
                !doc.RootElement.TryGetProperty("ids", out var ids) || ids.ValueKind != JsonValueKind.Array)
                return null;

            var result = new HashSet<long>();
            foreach (var value in ids.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long id) || id <= 0)
                    return null;
                result.Add(id);
            }
            return result;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { return null; }
    }

    /// <summary>听歌统计：账号等级 + 累计听歌首数（需登录）。</summary>
    public async Task<(int Level, int ListenSongs)> GetListenStatsAsync(CancellationToken ct = default)
    {
        int level = 0;
        int listenSongs = 0;

        // user/detail 单次请求同时返回 listenSongs 与 level，省掉一次串行网络往返
        if (CurrentUser.UserId > 0)
        {
            try
            {
                using var doc = await PostWeApiAsync($"/weapi/v1/user/detail/{CurrentUser.UserId}", new { }, ct);
                if (doc.RootElement.TryGetProperty("listenSongs", out var ls) && ls.ValueKind == JsonValueKind.Number)
                    listenSongs = ls.GetInt32();

                if (doc.RootElement.TryGetProperty("level", out var lv2) && lv2.ValueKind == JsonValueKind.Number)
                    level = lv2.GetInt32();
            }
            catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        }

        if (level == 0)
        {
            try
            {
                using var doc = await PostWeApiAsync("/weapi/user/level", new { }, ct);
                if (doc.RootElement.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("level", out var lv) && lv.ValueKind == JsonValueKind.Number)
                {
                    level = lv.GetInt32();
                }
            }
            catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        }

        return (level, listenSongs);
    }

    // /v1/play/record is a frequency chart, not chronological listening history.
    internal async Task<List<TrackItem>> GetRecentSongsAsync(CancellationToken ct)
    {
        if (!CurrentUser.IsLoggedIn) throw new UnauthorizedAccessException();
        try
        {
            using var doc = await PostWeApiAsync("/weapi/play-record/song/list", new { limit = 1000 }, ct)
                .ConfigureAwait(false);
            return ParseRecentSongs(doc.RootElement, ct);
        }
        catch (ServiceException ex) when (ex.Code is 301 or 401)
        {
            throw new UnauthorizedAccessException("请重新登录网易云音乐", ex);
        }
    }

    internal static List<TrackItem> ParseRecentSongs(JsonElement root, CancellationToken ct)
    {
        if (root.TryGetProperty("code", out var code) && code.GetInt32() is 301 or 401)
            throw new UnauthorizedAccessException();
        if (code.ValueKind != JsonValueKind.Number || code.GetInt32() != 200 ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new JsonException("最近播放响应异常");
        var result = new List<TrackItem>();
        var seen = new HashSet<long>();
        foreach (var row in list.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("data", out var item) ||
                item.ValueKind != JsonValueKind.Object) continue;
            var song = ParseTrack(item, result.Count);
            if (song.Id > 0 && seen.Add(song.Id)) result.Add(song);
        }
        return result;
    }

    /// <summary>听歌排行：week=false 全部时间 / true 最近一周，按播放次数降序（需登录）。</summary>
    public async Task<List<(TrackItem Track, int PlayCount)>> GetListenRankAsync(int take = 30, bool week = false, CancellationToken ct = default)
    {
        var result = new List<(TrackItem Track, int PlayCount)>();
        if (CurrentUser.UserId <= 0)
            return result;

        try
        {
            using var doc = await PostWeApiAsync("/weapi/v1/play/record", new
            {
                uid = CurrentUser.UserId,
                type = week ? 1 : 0,
                limit = take,
                offset = 0,
                total = true
            }, ct);

            if (doc.RootElement.TryGetProperty(week ? "weekData" : "allData", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (var el in arr.EnumerateArray())
                {
                    if (!el.TryGetProperty("song", out var song) || song.ValueKind != JsonValueKind.Object)
                        continue;
                    if (!el.TryGetProperty("playCount", out var pc) || pc.ValueKind != JsonValueKind.Number)
                        continue;

                    var track = ParseTrack(song, index++);
                    if (track.Id <= 0)
                        continue;

                    result.Add((track, pc.GetInt32()));
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
        }

        return result.OrderByDescending(r => r.PlayCount).ToList();
    }

    public async Task<bool> ToggleLikeSongAsync(long songId, bool like, CancellationToken ct = default)
    {
        try
        {
            using var doc = await PostWeApiAsync("/weapi/radio/like", new
            {
                alg = "itembased",
                trackId = songId,
                like,
                time = "3"
            }, ct);
            return doc.RootElement.TryGetProperty("code", out var c) && c.GetInt32() == 200;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            return false;
        }
    }

    /// <summary>
    /// 获取网易云音乐官方「心动模式」智能推荐列表（/weapi/playmode/intelligence/list）：
    /// 根据指定种子歌曲与“我喜欢的音乐”歌单 ID，返回官方红心与相似推荐穿插的心动队列。
    /// </summary>
    public async Task<List<TrackItem>> GetHeartbeatListAsync(long songId, long playlistId, long startSongId = 0, CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        if (songId <= 0 || playlistId <= 0)
            return list;

        try
        {
            using var doc = await PostWeApiAsync("/weapi/playmode/intelligence/list", new
            {
                songId,
                type = "fromPlayOne",
                playlistId,
                startMusicId = startSongId > 0 ? startSongId : songId,
                count = 1
            }, ct);

            if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
            {
                var seen = new HashSet<long>();
                int idx = 1;
                foreach (var item in dataArr.EnumerateArray())
                {
                    if (item.TryGetProperty("songInfo", out var songEl) && songEl.ValueKind == JsonValueKind.Object)
                    {
                        var track = ParseTrack(songEl, idx++);
                        if (track.Id > 0 && seen.Add(track.Id))
                            list.Add(track);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("NeteaseAPI", $"GetHeartbeatListAsync failed: {ex.Message}");
        }
        return list;
    }

    public async Task<List<TrackItem>> GetPersonalFmAsync(CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        try
        {
            using var doc = await PostWeApiAsync("/weapi/v1/radio/get", new { }, ct);
            if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var s in arr.EnumerateArray())
                {
                    if (s.ValueKind == JsonValueKind.Object)
                        list.Add(ParseTrack(s, idx++));
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        // Fallback to personalized new songs if guest/unlogged FM returns empty
        if (list.Count == 0)
            return await GetPersonalizedNewSongsAsync(10, ct);

        return list;
    }

    public async Task<List<TrackItem>> GetDailyRecommendSongsAsync(CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        using var doc = await PostWeApiAsync("/weapi/v3/discovery/recommend/songs", new { }, ct);
        if (doc.RootElement.TryGetProperty("data", out var data) &&
            data.TryGetProperty("dailySongs", out var songs) &&
            songs.ValueKind == JsonValueKind.Array)
        {
            int idx = 1;
            foreach (var s in songs.EnumerateArray())
            {
                list.Add(ParseTrack(s, idx++));
            }
        }
        return list;
    }

    public Task<List<TrackItem>> GetPlaylistTracksAsync(long playlistId, CancellationToken ct = default, bool requireComplete = false)
        => ReadPlaylistTracksAsync(playlistId, ct, requireComplete, 0);

    internal Task<List<TrackItem>> ReadOwnedOrderAsync(long playlistId, bool liked, CancellationToken ct)
        => ReadPlaylistTracksAsync(playlistId, ct, true, liked ? 5 : 0);

    internal async Task<(List<TrackItem> Tracks, int Total)> ReadPlaylistForDisplayAsync(long playlistId,
        CancellationToken ct = default, long? locateId = null)
    {
        int total = 0;
        var rows = await ReadPlaylistTracksAsync(playlistId, ct, false, 0, count => total = count, locateId);
        return (rows, Math.Max(total, rows.Count));
    }

    private async Task<List<TrackItem>> ReadPlaylistTracksAsync(long playlistId, CancellationToken ct,
        bool requireComplete, int expectedKind, Action<int>? reportTotal = null, long? locateId = null)
    {
        using var doc = await PostWeApiAsync("/weapi/v6/playlist/detail", new { id = playlistId, n = 1000, s = 8 }, ct);
        if (!doc.RootElement.TryGetProperty("playlist", out var pl))
        {
            if (requireComplete || reportTotal != null) throw new InvalidDataException("无法核对歌单内容");
            return [];
        }
        if (requireComplete)
        {
            if (!CurrentUser.IsLoggedIn || !pl.TryGetProperty("id", out var id) || id.GetInt64() != playlistId ||
                !pl.TryGetProperty("userId", out var owner) || owner.GetInt64() != CurrentUser.UserId ||
                !pl.TryGetProperty("specialType", out var kind) || kind.GetInt32() != expectedKind)
                throw new InvalidDataException("无法确认歌单所属账号或类型");
            if (!pl.TryGetProperty("trackIds", out var entries) || entries.ValueKind != JsonValueKind.Array ||
                !pl.TryGetProperty("trackCount", out var count) || count.GetInt32() != entries.GetArrayLength())
                throw new InvalidDataException("无法核对歌单曲目");
        }

        if (reportTotal != null && (pl.ValueKind != JsonValueKind.Object || ReadLong(pl, "id") != playlistId))
            throw new InvalidDataException("未取得目标歌单");
        var trackIds = new List<long>();
        if (pl.TryGetProperty("trackIds", out var idsArr) && idsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in idsArr.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.Object && ReadLong(el, "id") is > 0 and var songId)
                    trackIds.Add(songId);
            }
        }

        if (requireComplete && (trackIds.Count != pl.GetProperty("trackCount").GetInt32() ||
            trackIds.Any(id => id <= 0) || trackIds.Distinct().Count() != trackIds.Count ||
            (trackIds.Count == 0 && pl.TryGetProperty("tracks", out var raw) &&
             raw.ValueKind == JsonValueKind.Array && raw.GetArrayLength() != 0)))
            throw new InvalidDataException("平台返回的曲目清单不完整");
        if (reportTotal != null)
        {
            if (idsArr.ValueKind == JsonValueKind.Array)
            {
                if (idsArr.GetArrayLength() != trackIds.Count || trackIds.Distinct().Count() != trackIds.Count)
                    throw new InvalidDataException("歌单曲目编号异常");
            }
            else if (!pl.TryGetProperty("tracks", out var directRows) || directRows.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("缺少曲目清单");
            // Only a complete ID list can prove a miss without fetching song details.
            if (locateId.HasValue)
            {
                if (idsArr.ValueKind != JsonValueKind.Array || !pl.TryGetProperty("trackCount", out _) ||
                    ReadInt(pl, "trackCount") != trackIds.Count)
                    throw new InvalidDataException("无法核对完整歌单");
                if (!trackIds.Contains(locateId.Value)) return [];
            }
            reportTotal(Math.Max(trackIds.Count, ReadInt(pl, "trackCount")));
        }
        if (trackIds.Count == 0 && pl.TryGetProperty("tracks", out var directTracks) && directTracks.ValueKind == JsonValueKind.Array)
        {
            var direct = new List<TrackItem>();
            int idx = 1;
            foreach (var t in directTracks.EnumerateArray())
                direct.Add(ParseTrack(t, idx++));
            return direct;
        }

        // Fetch all tracks in parallel batches of 500 for fast loading even on 1000+ song playlists
        const int batchSize = 500;
        var batches = new List<List<long>>();
        for (int i = 0; i < trackIds.Count; i += batchSize)
            batches.Add(trackIds.Skip(i).Take(batchSize).ToList());

        var batchTasks = batches.Select(async batch =>
        {
            var list = new List<TrackItem>(batch.Count);
            var cParam = "[" + string.Join(",", batch.Select(id => $"{{\"id\":{id}}}")) + "]";
            using var detailDoc = await PostWeApiAsync("/weapi/v3/song/detail", new { c = cParam }, ct);
            if (detailDoc.RootElement.TryGetProperty("songs", out var songsArr) && songsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in songsArr.EnumerateArray())
                {
                    if (reportTotal == null) list.Add(ParseTrack(s, 0));
                    else if (OptionalPlaylistTrack(s) is { } row) list.Add(row);
                }
            }
            return list;
        }).ToList();

        var batchResults = await Task.WhenAll(batchTasks);
        if (requireComplete)
        {
            // 详情接口的返回顺序可能和歌单不同。以 trackIds 为准，缺项时保留本机顺序。
            var tracksById = new Dictionary<long, TrackItem>(trackIds.Count);
            foreach (var song in batchResults.SelectMany(batch => batch))
                if (!tracksById.TryAdd(song.Id, song)) throw new InvalidDataException("平台返回了重复歌曲");
            if (!CurrentUser.IsLoggedIn || CurrentUser.UserId != pl.GetProperty("userId").GetInt64() ||
                tracksById.Count != trackIds.Count || !trackIds.All(tracksById.ContainsKey))
                throw new InvalidDataException("无法核对歌单顺序");
            return trackIds.Select((id, i) =>
            {
                var song = tracksById[id];
                song.Index = i + 1;
                return song;
            }).ToList();
        }
        if (reportTotal != null)
        {
            // The detail endpoint may omit songs and reorder the ones it does return.
            var details = batchResults.SelectMany(batch => batch).DistinctBy(t => t.Id).ToDictionary(t => t.Id);
            var ordered = trackIds.Where(details.ContainsKey).Select(id => details[id]).ToList();
            for (int i = 0; i < ordered.Count; i++) ordered[i].Index = i + 1;
            return ordered;
        }
        var result = new List<TrackItem>(trackIds.Count);
        int index = 1;
        foreach (var part in batchResults)
        {
            foreach (var t in part)
            {
                t.Index = index++;
                result.Add(t);
            }
        }

        return result;
    }

    public async Task<string> GetArtistFullDescAsync(long artistId, string fallbackBrief, CancellationToken ct = default)
    {
        if (artistId <= 0) return fallbackBrief;
        try
        {
            using var doc = await PostWeApiAsync("/weapi/artist/desc", new { id = artistId }, ct);
            var sb = new System.Text.StringBuilder();

            if (doc.RootElement.TryGetProperty("briefDesc", out var briefEl) && briefEl.ValueKind == JsonValueKind.String)
            {
                var b = briefEl.GetString()?.Trim();
                if (!string.IsNullOrEmpty(b))
                    sb.AppendLine(b);
            }

            if (doc.RootElement.TryGetProperty("introduction", out var introArr) && introArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in introArr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var ti = item.TryGetProperty("ti", out var tiEl) ? tiEl.GetString()?.Trim() : null;
                    var txt = item.TryGetProperty("txt", out var txtEl) ? txtEl.GetString()?.Trim() : null;
                    if (!string.IsNullOrEmpty(ti) && !string.IsNullOrEmpty(txt))
                    {
                        sb.AppendLine();
                        sb.AppendLine($"【{ti}】");
                        sb.AppendLine(txt);
                    }
                }
            }

            var full = sb.ToString().Trim();
            return string.IsNullOrEmpty(full) ? fallbackBrief : full;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            return fallbackBrief;
        }
    }

    public async Task<List<AlbumItem>> GetArtistAlbumsAsync(long artistId, int limit = 15, CancellationToken ct = default)
    {
        var list = new List<AlbumItem>();
        if (artistId <= 0) return list;
        try
        {
            using var doc = await PostWeApiAsync($"/weapi/artist/albums/{artistId}", new
            {
                limit,
                offset = 0,
                total = true
            }, ct);

            if (doc.RootElement.TryGetProperty("hotAlbums", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    list.Add(new AlbumItem
                    {
                        Id = a.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0,
                        Name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "",
                        CoverUrl = EnsureHttps(a.TryGetProperty("picUrl", out var pEl) ? pEl.GetString() ?? "" : ""),
                        Size = a.TryGetProperty("size", out var sEl) && sEl.ValueKind == JsonValueKind.Number ? sEl.GetInt32() : 0,
                        PublishTimeMs = a.TryGetProperty("publishTime", out var ptEl) && ptEl.ValueKind == JsonValueKind.Number ? ptEl.GetInt64() : 0
                    });
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return list;
    }

    public async Task<long> SearchAlbumIdByNameAsync(string albumName, string? artistHint = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(albumName)) return 0;
        try
        {
            var query = string.IsNullOrWhiteSpace(artistHint) ? albumName.Trim() : $"{albumName.Trim()} {artistHint.Trim()}";
            using var doc = await PostEApiAsync("/api/cloudsearch/pc", new
            {
                s = query,
                type = 10,
                limit = 3,
                offset = 0
            }, ct);

            if (doc.RootElement.TryGetProperty("result", out var res) &&
                res.ValueKind == JsonValueKind.Object &&
                res.TryGetProperty("albums", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.TryGetProperty("id", out var aidEl) && aidEl.ValueKind == JsonValueKind.Number)
                        return aidEl.GetInt64();
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return 0;
    }

    public async Task<(string AlbumName, string CoverUrl, string ArtistName, List<TrackItem> Tracks)> GetAlbumTracksAsync(long albumId, CancellationToken ct = default)
    {
        try
        {
            using var doc = await PostWeApiAsync($"/weapi/v1/album/{albumId}", new { }, ct);
            string albumName = string.Empty;
            string cover = string.Empty;
            string artist = string.Empty;

            if (doc.RootElement.TryGetProperty("album", out var al) && al.ValueKind == JsonValueKind.Object)
            {
                albumName = al.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                cover = EnsureHttps(al.TryGetProperty("picUrl", out var pEl) ? pEl.GetString() ?? "" : "");
                if (al.TryGetProperty("artist", out var art) && art.ValueKind == JsonValueKind.Object &&
                    art.TryGetProperty("name", out var an))
                    artist = an.GetString() ?? "";
            }

            var tracks = new List<TrackItem>();
            if (doc.RootElement.TryGetProperty("songs", out var songs) && songs.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var s in songs.EnumerateArray())
                {
                    if (s.ValueKind == JsonValueKind.Object)
                    {
                        var t = ParseTrack(s, idx++);
                        if (string.IsNullOrEmpty(t.CoverUrl)) t.CoverUrl = cover;
                        tracks.Add(t);
                    }
                }
            }
            return (albumName, cover, artist, tracks);
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            return (string.Empty, string.Empty, string.Empty, []);
        }
    }

    public async Task<SearchSuggestResult> GetSearchSuggestAsync(string keyword, CancellationToken ct = default)
    {
        var result = new SearchSuggestResult();
        if (string.IsNullOrWhiteSpace(keyword)) return result;

        try
        {
            using var doc = await PostWeApiAsync("/weapi/search/suggest/web", new
            {
                s = keyword.Trim()
            }, ct);

            if (!doc.RootElement.TryGetProperty("result", out var res) || res.ValueKind != JsonValueKind.Object)
                return result;

            if (res.TryGetProperty("artists", out var arts) && arts.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arts.EnumerateArray().Take(4))
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    var name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var avatar = EnsureHttps(
                        a.TryGetProperty("img1v1Url", out var p1) ? p1.GetString() ?? "" :
                        a.TryGetProperty("picUrl", out var p2) ? p2.GetString() ?? "" : "");
                    var id = a.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0;
                    if (!string.IsNullOrEmpty(name))
                    {
                        result.Artists.Add(new ArtistSuggestion { Id = id, Name = name, AvatarUrl = avatar });
                        if (result.Keywords.Count < 4) result.Keywords.Add(name);
                    }
                }
            }

            if (res.TryGetProperty("songs", out var songs) && songs.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var s in songs.EnumerateArray().Take(4))
                {
                    if (s.ValueKind != JsonValueKind.Object) continue;
                    var t = ParseTrack(s, idx++);
                    result.Songs.Add(t);
                    if (result.Keywords.Count < 4 && !result.Keywords.Contains(t.Name))
                        result.Keywords.Add(t.Name);
                }
            }

            // 网易云 /weapi/search/suggest/web 的 songs 节点不返回封面 picUrl，顺手用单次批量详情补齐这 ≤4 首的真实封面
            var missingCoverIds = result.Songs.Where(s => s.Id > 0 && string.IsNullOrEmpty(s.CoverUrl)).Select(s => s.Id).ToList();
            if (missingCoverIds.Count > 0 && !ct.IsCancellationRequested)
            {
                try
                {
                    var cParam = "[" + string.Join(",", missingCoverIds.Select(id => $"{{\"id\":{id}}}")) + "]";
                    using var detailDoc = await PostWeApiAsync("/weapi/v3/song/detail", new { c = cParam }, ct);
                    if (detailDoc.RootElement.TryGetProperty("songs", out var detailArr) && detailArr.ValueKind == JsonValueKind.Array)
                    {
                        var byId = new Dictionary<long, TrackItem>();
                        foreach (var ds in detailArr.EnumerateArray())
                        {
                            var parsed = ParseTrack(ds, 0);
                            if (parsed.Id > 0) byId[parsed.Id] = parsed;
                        }
                        foreach (var song in result.Songs)
                        {
                            if (byId.TryGetValue(song.Id, out var full))
                            {
                                song.ReportedTiers |= full.ReportedTiers;
                            if (full.HiResSampleRate > 0) song.HiResSampleRate = full.HiResSampleRate;
                            if (!string.IsNullOrEmpty(full.CoverUrl)) song.CoverUrl = full.CoverUrl;
                                if (song.DurationMs <= 0 && full.DurationMs > 0) song.DurationMs = full.DurationMs;
                                if (string.IsNullOrEmpty(song.Album) && !string.IsNullOrEmpty(full.Album)) song.Album = full.Album;
                            }
                        }
                    }
                }
                catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        return result;
    }

    public async Task<bool> ToggleFollowArtistAsync(long artistId, bool follow, CancellationToken ct = default)
    {
        if (!CurrentUser.IsLoggedIn || artistId <= 0)
            return false;
        try
        {
            var path = follow ? "/weapi/artist/sub" : "/weapi/artist/unsub";
            using var doc = await PostWeApiAsync(path, new
            {
                artistId,
                artistIds = $"[{artistId}]"
            }, ct);
            return doc.RootElement.TryGetProperty("code", out var c) && c.GetInt32() == 200;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            return false;
        }
    }

    internal async Task<long> CreatePlaylistAsync(string name, bool privateList = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name) || !CurrentUser.IsLoggedIn) return 0;
        using var doc = await PostWeApiAsync("/weapi/playlist/create",
            new { name = name.Trim(), privacy = privateList ? 10 : 0, type = "NORMAL" }, ct);
        var root = doc.RootElement;
        if (ReadInt(root, "code") != 200) return 0;
        return root.TryGetProperty("playlist", out var pl) && pl.ValueKind == JsonValueKind.Object
            ? ReadLong(pl, "id") : ReadLong(root, "id");
    }

    // Check ownership, complete membership and the exact starting order before replacing it.
    // Never post mixed IDs, partial lists, or a change based on another account's stale view.
    internal async Task<bool> ReorderPlaylistAsync(long id, long[] before, long[] after,
        CancellationToken ct = default)
    {
        var owner = CurrentUser.UserId;
        long revision = SessionRevision;
        if (owner <= 0 || id <= 0 || before.Length < 2 ||
            before.Any(i => i <= 0) || before.Distinct().Count() != before.Length ||
            !before.Order().SequenceEqual(after.Order())) return false;

        async Task<bool> Matches(long[] ids)
        {
            // Only the ordered IDs are needed, not a second download of every track's metadata.
            using var detail = await PostWeApiAsync("/weapi/v6/playlist/detail", new { id, n = 1000, s = 8 }, ct)
                .ConfigureAwait(false);
            if (revision != SessionRevision || owner != CurrentUser.UserId ||
                !detail.RootElement.TryGetProperty("playlist", out var p) ||
                ReadLong(p, "id") != id || ReadLong(p, "userId") != owner ||
                !p.TryGetProperty("specialType", out var kind) || kind.GetInt32() != 0 ||
                ReadInt(p, "trackCount") != ids.Length ||
                !p.TryGetProperty("trackIds", out var tracks) || tracks.GetArrayLength() != ids.Length) return false;
            return tracks.EnumerateArray().Select(t => ReadLong(t, "id")).SequenceEqual(ids);
        }

        if (!await Matches(before) || revision != SessionRevision || owner != CurrentUser.UserId) return false;
        using var doc = await PostWeApiAsync("/weapi/playlist/manipulate/tracks",
            new { op = "update", pid = id, trackIds = JsonSerializer.Serialize(after), imme = "true" }, ct);
        if (ReadInt(doc.RootElement, "code") != 200) return false;
        for (int i = 0; i < 3; ++i)
        {
            if (i > 0) await Task.Delay(350 * i, ct);
            if (revision != SessionRevision || owner != CurrentUser.UserId) return false;
            if (await Matches(after)) return true;
        }
        return false;
    }

    /// <summary>获取当前登录网易云账号的「音乐云盘」曲目列表（自动分页拉取，最多 1000 首）。</summary>
    internal sealed record CloudPage(List<TrackItem> Tracks, int Total, long Used, long Max, int Skipped, bool More);
    internal async IAsyncEnumerable<CloudPage> CloudPagesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        const int pageSize = 200;
        long account = CurrentUser.UserId, revision = SessionRevision;
        if (account <= 0) yield break;
        var seen = new HashSet<long>();
        int offset = 0, total = 0, skipped = 0;
        long used = 0, max = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (account != CurrentUser.UserId || revision != SessionRevision) throw new OperationCanceledException();
            using var doc = await PostWeApiAsync("/weapi/v1/cloud/get", new { limit = pageSize, offset }, ct).ConfigureAwait(false);
            if (account != CurrentUser.UserId || revision != SessionRevision) throw new OperationCanceledException();
            var root = doc.RootElement;
            if (ReadLongFlexible(root, "code") != 200 || !root.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("云盘返回异常，请检查登录状态后重试");
            if (offset == 0)
            {
                total = (int)Math.Clamp(ReadLongFlexible(root, "count"), 0L, int.MaxValue);
                used = ReadLongFlexible(root, "size");
                max = ReadLongFlexible(root, "maxSize");
            }
            var page = new List<TrackItem>();
            int duplicates = 0;
            foreach (var row in rows.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var t = ParseCloudDiskItem(row, seen.Count + 1);
                if (t == null) { skipped++; continue; }
                if (!seen.Add(t.CloudSongId)) { duplicates++; continue; }
                t.CloudOwnerId = account;
                page.Add(t);
            }
            int length = rows.GetArrayLength();
            offset = checked(offset + length);
            bool more = length > 0 && duplicates < length &&
                (root.TryGetProperty("hasMore", out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? flag.GetBoolean() : total > 0 ? offset < total : length == pageSize);
            if (page.Count == 0 && more && (total == 0 || offset >= total)) more = false;
            doc.Dispose();
            yield return new(page, Math.Max(total, seen.Count), used, max, skipped, more);
            if (!more) yield break;
        }
    }

    public async Task<(List<TrackItem> Tracks, int TotalCount, long UsedSize, long MaxSize)> GetCloudDiskTracksAsync(CancellationToken ct = default)
    {
        var all = new List<TrackItem>();
        CloudPage? last = null;
        await foreach (var page in CloudPagesAsync(ct).ConfigureAwait(false)) { all.AddRange(page.Tracks); last = page; }
        return (all, last?.Total ?? 0, last?.Used ?? 0, last?.Max ?? 0);
    }

    private static TrackItem? ParseCloudDiskItem(JsonElement item, int index)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;

        TrackItem? t = null;
        if (item.TryGetProperty("simpleSong", out var simple) && simple.ValueKind == JsonValueKind.Object)
            { try { t = ParseTrack(simple, index); } catch (Exception ex) when (ex is FormatException or InvalidOperationException or JsonException or OverflowException) { } }

        JsonElement nested = default;
        bool hasNested = item.TryGetProperty("privateCloud", out nested) && nested.ValueKind == JsonValueKind.Object;

        long cloudSongId = ReadLongFlexible(item, "songId");
        if (cloudSongId <= 0 && hasNested) cloudSongId = ReadLongFlexible(nested, "songId");
        if (cloudSongId <= 0) cloudSongId = ReadLongFlexible(item, "id");
        if (cloudSongId <= 0 && t != null) cloudSongId = t.Id;

        string cloudName = ReadStringFlexible(item, "songName");
        if (cloudName.Length == 0 && hasNested) cloudName = ReadStringFlexible(nested, "song");
        string cloudArtist = ReadStringFlexible(item, "artist");
        if (cloudArtist.Length == 0 && hasNested) cloudArtist = ReadStringFlexible(nested, "artist");
        string cloudAlbum = ReadStringFlexible(item, "album");
        if (cloudAlbum.Length == 0 && hasNested) cloudAlbum = ReadStringFlexible(nested, "album");
        string cloudFile = ReadStringFlexible(item, "fileName");
        if (cloudFile.Length == 0 && hasNested) cloudFile = ReadStringFlexible(nested, "fileName");
        if (string.IsNullOrWhiteSpace(cloudName)) cloudName = Path.GetFileNameWithoutExtension(cloudFile);

        if (t == null)
        {
            t = new TrackItem
            {
                Id = cloudSongId,
                Name = string.IsNullOrWhiteSpace(cloudName) ? "云盘曲目" : cloudName,
                Artists = string.IsNullOrWhiteSpace(cloudArtist) ? "未知歌手" : cloudArtist,
                Album = cloudAlbum,
                Index = index
            };
        }
        else
        {
            if (t.Id <= 0 && cloudSongId > 0) t.Id = cloudSongId;
            if (string.IsNullOrWhiteSpace(t.Name) && !string.IsNullOrWhiteSpace(cloudName)) t.Name = cloudName;
            if (string.IsNullOrWhiteSpace(t.Artists) && !string.IsNullOrWhiteSpace(cloudArtist))
            {
                t.Artists = cloudArtist;
                t.ArtistList = [new ArtistRef { Id = 0, Name = cloudArtist, HasTrailingSeparator = false }];
            }
            if (string.IsNullOrWhiteSpace(t.Album) && !string.IsNullOrWhiteSpace(cloudAlbum)) t.Album = cloudAlbum;
        }

        t.CloudSongId = cloudSongId;
        if (t.Id <= 0 && t.CloudSongId > 0) t.Id = t.CloudSongId;
        return t.Id > 0 ? t : null;
    }

    private static long ReadLongFlexible(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n)) return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out long s)) return s;
        return 0;
    }

    private static string ReadStringFlexible(JsonElement el, string prop)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(prop, out var v)) return string.Empty;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? string.Empty,
            JsonValueKind.Number => v.GetRawText(),
            _ => string.Empty
        };
    }

    public async Task<bool> ToggleCollectAlbumAsync(long albumId, bool collect, CancellationToken ct = default)
    {
        if (!CurrentUser.IsLoggedIn || albumId <= 0)
            return false;
        try
        {
            var path = collect ? "/weapi/album/sub" : "/weapi/album/unsub";
            using var doc = await PostWeApiAsync(path, new { id = albumId }, ct);
            return doc.RootElement.TryGetProperty("code", out var c) && c.GetInt32() == 200;
        }
        catch
        {
            return false;
        }
    }

    public async Task<(long ArtistId, string Name, string AvatarUrl, string BriefDesc, bool IsFollowed, List<TrackItem> HotSongs)> GetArtistDetailAsync(long artistId, string fallbackName, CancellationToken ct = default)
    {
        long targetId = artistId;
        if (targetId <= 0 && !string.IsNullOrWhiteSpace(fallbackName))
        {
            targetId = await SearchArtistIdByNameAsync(fallbackName, ct);
        }
        if (targetId <= 0)
            return (0, fallbackName, string.Empty, string.Empty, false, []);

        try
        {
            using var doc = await PostWeApiAsync($"/weapi/v1/artist/{targetId}", new { }, ct);
            string name = fallbackName;
            string avatar = string.Empty;
            string brief = string.Empty;
            bool followed = false;

            if (doc.RootElement.TryGetProperty("artist", out var art) && art.ValueKind == JsonValueKind.Object)
            {
                if (art.TryGetProperty("name", out var nEl) && nEl.GetString() is string n && !string.IsNullOrEmpty(n))
                    name = n;
                if (art.TryGetProperty("picUrl", out var pEl) && pEl.GetString() is string p)
                    avatar = EnsureHttps(p);
                else if (art.TryGetProperty("img1v1Url", out var p2El) && p2El.GetString() is string p2)
                    avatar = EnsureHttps(p2);
                if (art.TryGetProperty("briefDesc", out var bEl) && bEl.GetString() is string b)
                    brief = b.Replace("\r", " ").Replace("\n", " ").Trim();
                if (art.TryGetProperty("followed", out var fEl) && (fEl.ValueKind == JsonValueKind.True || fEl.ValueKind == JsonValueKind.False))
                    followed = fEl.GetBoolean();
            }

            var songs = new List<TrackItem>();
            if (doc.RootElement.TryGetProperty("hotSongs", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var s in arr.EnumerateArray())
                {
                    if (s.ValueKind == JsonValueKind.Object)
                        songs.Add(ParseTrack(s, idx++));
                }
            }

            return (targetId, name, avatar, brief, followed, songs);
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            return (targetId, fallbackName, string.Empty, string.Empty, false, []);
        }
    }

    private async Task<long> SearchArtistIdByNameAsync(string artistName, CancellationToken ct)
    {
        try
        {
            using var doc = await PostEApiAsync("/api/cloudsearch/pc", new
            {
                s = artistName.Trim(),
                type = 100,
                limit = 3,
                offset = 0
            }, ct);

            if (doc.RootElement.TryGetProperty("result", out var res) &&
                res.ValueKind == JsonValueKind.Object &&
                res.TryGetProperty("artists", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number)
                        return idEl.GetInt64();
                }
            }
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }
        return 0;
    }

    public async Task<List<TrackItem>> SearchSongsAsync(string keyword, int limit = 40, CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        if (string.IsNullOrWhiteSpace(keyword))
            return list;

        var kw = keyword.Trim();

        // Try eapi cloudsearch first (most reliable on PC client protocol)
        try
        {
            using var doc = await PostEApiAsync("/api/cloudsearch/pc", new
            {
                s = kw,
                type = 1,
                limit,
                offset = 0,
                total = true
            }, ct);

            if (TryExtractSearchSongs(doc.RootElement, list) && list.Count > 0)
                return list;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        // Fallback 1: weapi cloudsearch/get/web
        try
        {
            using var doc = await PostWeApiAsync("/weapi/cloudsearch/get/web", new
            {
                s = kw,
                type = "1",
                limit = limit.ToString(),
                offset = "0",
                total = "true"
            }, ct);

            if (TryExtractSearchSongs(doc.RootElement, list) && list.Count > 0)
                return list;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        // Fallback 2: classic weapi search/get
        try
        {
            using var doc = await PostWeApiAsync("/weapi/search/get", new
            {
                s = kw,
                type = "1",
                limit = limit.ToString(),
                offset = "0"
            }, ct);

            TryExtractSearchSongs(doc.RootElement, list);
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { }

        return list;
    }

    private static bool TryExtractSearchSongs(JsonElement root, List<TrackItem> output)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        if (root.TryGetProperty("result", out var res) &&
            res.ValueKind == JsonValueKind.Object &&
            res.TryGetProperty("songs", out var songs) &&
            songs.ValueKind == JsonValueKind.Array)
        {
            int idx = 1;
            foreach (var s in songs.EnumerateArray())
            {
                if (s.ValueKind == JsonValueKind.Object)
                    output.Add(ParseTrack(s, idx++));
            }
            return true;
        }
        return false;
    }

    #endregion

    #region Song URL & Lyrics

    public Task<(string? Url, string? Level, long Size)> GetSongUrlAsync(long songId, AudioQuality quality, CancellationToken ct = default) =>
        GetSongUrlCoreAsync(songId, quality, forceRefresh: false, ct);

    /// <summary>Resolve a new signed URL after a stream fails. Invalidates every quality for this song,
    /// including resolutions already in flight, without changing the account/session revision.</summary>
    public Task<(string? Url, string? Level, long Size)> RefreshSongUrlAsync(long songId, AudioQuality quality, CancellationToken ct = default) =>
        GetSongUrlCoreAsync(songId, quality, forceRefresh: true, ct);

    /// <summary>Invalidate this song's cached URLs and prevent older in-flight requests from repopulating them.</summary>
    public void InvalidateSongUrl(long songId)
    {
        if (songId <= 0) return;
        lock (_urlCacheLock) InvalidateSongUrlUnderLock(songId);
    }

    private void InvalidateSongUrlUnderLock(long songId)
    {
        _urlCacheVersions[songId] = _urlCacheVersions.GetValueOrDefault(songId) + 1;
        foreach (var key in _urlCache.Keys.Where(key => key.SongId == songId).ToArray()) _urlCache.Remove(key);
    }

    internal async Task<(string? Url, string? Level, SongAccessIssue? Issue)> ResolveTrackUrlAsync(
        TrackItem song, AudioQuality quality, bool forceRefresh, CancellationToken ct)
    {
        SongAccessIssue? issue = song.Fee == 4 ? SongAccessIssue.Album : null;
        var result = await GetSongUrlCoreAsync(song.Id, quality, forceRefresh, ct,
            root => issue = SongAccessIssue.Prefer(issue, SongAccessIssue.Netease(root, song.Id)));
        if (result.Url != null)
        {
            lock (_urlCacheLock)
                song.PlaybackLevel = _urlCache.TryGetValue((song.Id, quality), out var row) && row.Url == result.Url
                    ? row.Gain : null;
        }
        return (result.Url, result.Level, result.Url == null ? issue : null);
    }

    private async Task<(string? Url, string? Level, long Size)> GetSongUrlCoreAsync(long songId, AudioQuality quality,
        bool forceRefresh, CancellationToken ct, Action<JsonElement>? observe = null)
    {
        ct.ThrowIfCancellationRequested();
        if (songId <= 0) return (null, null, 0);
        var cacheKey = (SongId: songId, Quality: quality);
        long revision, cacheVersion;
        lock (_sessionLock)
        {
            revision = _sessionRevision;
            lock (_urlCacheLock)
            {
                if (forceRefresh) InvalidateSongUrlUnderLock(songId);
                cacheVersion = _urlCacheVersions.GetValueOrDefault(songId);
                if (_urlCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
                    return (cached.Url, cached.Level, cached.Size);
            }
        }
        SongLevel? gain = null;
        var result = await FetchSongUrlCoreAsync(songId, quality, ct, observe, item => gain = ReadLevel(item));
        if (result.Url != null)
        {
            try
            {
                var route = await _audioPolicy.PlaybackRouteAsync(new Uri(result.Url), ct);
                result.Url = route.Uri.AbsoluteUri;
            }
            catch (Exception error) when (!ct.IsCancellationRequested &&
                error is HttpRequestException or System.Net.Sockets.SocketException or OperationCanceledException)
            {
                return (null, null, 0);
            }
        }
        ct.ThrowIfCancellationRequested();
        lock (_sessionLock)
        {
            // A login/logout while resolving invalidates even an otherwise valid signed URL.
            if (revision != _sessionRevision) return (null, null, 0);
            lock (_urlCacheLock)
            {
                // A reconnect can supersede a request without changing the session. Do not return
                // or cache its old signed URL, even when it finishes after the fresh request.
                if (cacheVersion != _urlCacheVersions.GetValueOrDefault(songId)) return (null, null, 0);
                if (!string.IsNullOrEmpty(result.Url))
                {
                    if (_urlCache.Count > 30) _urlCache.Clear();
                    _urlCache[cacheKey] = (result.Url, result.Level, result.Size, gain, DateTime.UtcNow.AddMinutes(12));
                }
            }
        }
        return result;
    }

    // A manual/opt-in check must never reuse a previous URL or alter the playback cache.
    internal Task<(string? Url, string? Level, long Size)> InspectStandardAsync(
        long songId, Action<JsonElement> observe, CancellationToken ct) =>
        FetchSongUrlCoreAsync(songId, AudioQuality.Standard, ct, observe);

    // Fresh, uncached inspection for any quality. Snapshot capture first asks for
    // standard and may move up a tier when a free track has no 128 kbps encode.
    internal Task<(string? Url, string? Level, long Size)> InspectAsync(
        long songId, AudioQuality quality, Action<JsonElement> observe, CancellationToken ct) =>
        FetchSongUrlCoreAsync(songId, quality, ct, observe);

    private async Task<(string? Url, string? Level, long Size)> FetchSongUrlCoreAsync(long songId, AudioQuality quality,
        CancellationToken ct = default, Action<JsonElement>? observe = null, Action<JsonElement>? selected = null)
    {
        var level = quality.ToApiLevel();
        var requestedBitrate = quality switch
        {
            AudioQuality.Standard => 128000,
            AudioQuality.Higher => 192000,
            AudioQuality.ExHigh => 320000,
            _ => 999000
        };
        var encodeType = requestedBitrate >= 999000 ? "flac" : "mp3";

        // Keep all nine v1 levels intact; only the classic endpoint uses bitrate classes.
        foreach (var useEapi in new[] { true, false })
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var payload = new { ids = $"[{songId}]", level, encodeType };
                using var document = useEapi
                    ? await PostEApiAsync("/api/song/enhance/player/url/v1", payload, ct)
                    : await PostWeApiAsync("/weapi/song/enhance/player/url/v1", payload, ct);
                observe?.Invoke(document.RootElement);
                var result = ExtractSongUrl(document.RootElement, songId, requestedBitrate, out var locked, selected);
                // A preview means this song is locked; changing tiers cannot unlock it.
                if (locked) return (null, null, 0);
                if (!string.IsNullOrEmpty(result.Url)) return result;
            }
            catch (Exception error) when (CanTryAnotherSongEndpoint(error, ct)) { }
        }

        foreach (var bitrate in new[] { 999000, 320000, 192000, 128000 }.Where(value => value <= requestedBitrate))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var document = await PostWeApiAsync("/weapi/song/enhance/player/url", new
                {
                    ids = $"[{songId}]", br = bitrate
                }, ct);
                observe?.Invoke(document.RootElement);
                var result = ExtractSongUrl(document.RootElement, songId, requestedBitrate, out var locked, selected);
                if (locked) return (null, null, 0);
                if (!string.IsNullOrEmpty(result.Url)) return result;
            }
            catch (Exception error) when (CanTryAnotherSongEndpoint(error, ct)) { }
        }
        return (null, null, 0);
    }

    private static bool CanTryAnotherSongEndpoint(Exception error, CancellationToken ct) => !ct.IsCancellationRequested && error switch
    {
        ServiceException service => service.Code is 70 or 400 or 404 or 500 or 501 or 502 or 503 or 504,
        HttpRequestException http => http.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented or
            HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout,
        _ => false
    };

    internal Task<HttpResponseMessage> OpenAudioResponseAsync(Uri uri, CancellationToken ct) =>
        _audioPolicy.GetAsync(_audioHttp, uri, ct);

    public async Task<string?> DownloadAudioToTempFileAsync(string url, long songId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!NeteaseAudioUrlPolicy.TryGetTrustedUri(url, out var uri)) return null;
        try
        {
            var extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            if (extension is not (".flac" or ".m4a")) extension = ".mp3";
            using var response = await _audioPolicy.GetAsync(_audioHttp, uri, ct);
            return await PlaybackTempFiles.Shared.WriteAsync(response.Content, extension, ct);
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct)) { return null; }
    }

    internal static SongLevel? ReadLevel(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("gain", out var gain) || gain.ValueKind != JsonValueKind.Number ||
            !gain.TryGetDouble(out double db) || !double.IsFinite(db) || db is < -24 or > 18) return null;
        double? peak = item.TryGetProperty("peak", out var p) && p.ValueKind == JsonValueKind.Number &&
            p.TryGetDouble(out var value) && value is > 0.01 and <= 4 ? value : null;
        return Math.Abs(db) < 1e-6 && peak == null ? null : new(db, peak, "平台");
    }

    private static (string? Url, string? Level, long Size) ExtractSongUrl(JsonElement root, long songId, int maximumBitrate, out bool locked, Action<JsonElement>? selected = null)
    {
        locked = false;
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var returnedId) && returnedId != songId)
                    continue;
                if (item.TryGetProperty("freeTrialInfo", out var trial) && trial.ValueKind != JsonValueKind.Null)
                {
                    locked = true;
                    return (null, null, 0);
                }
                var itemCode = ReadInt(item, "code");
                if (itemCode != 0 && itemCode != 200)
                {
                    if (itemCode is 405 or 429 or 460 or 461 or 462 or 480 or 481 or 8821) throw new ServiceException(itemCode);
                    continue;
                }
                var bitrate = ReadInt(item, "br");
                var url = item.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                var level = item.TryGetProperty("level", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
                // 网易云标准 MP3 的实测平均码率可能是 128001 或 128002 bps。
                // 只对明确标为 standard 的 MP3 按最接近的 kbps 比较，试听限制已在上方处理。
                if (maximumBitrate < 999000 && bitrate > maximumBitrate &&
                    !(maximumBitrate == 128000 && bitrate < 128500 && level == "standard" &&
                      item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                      type.GetString() == "mp3")) continue;
                var size = item.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
                // Bitrate alone is not a reliable quality label (e.g. variable-rate FLAC).
                if (NeteaseAudioUrlPolicy.TryGetTrustedUri(url, out var uri))
                {
                    selected?.Invoke(item);
                    return (uri.AbsoluteUri, level, size);
                }
            }
        }
        return (null, null, 0);
    }

    internal ListenTarget? CaptureListenTarget(long id)
    {
        lock (_sessionLock)
            return CurrentUser.IsLoggedIn && id > 0
                ? new ListenTarget(MusicSource.Netease, id, "", CurrentUser.UserId.ToString(), _identityGeneration) : null;
    }

    public Task<bool> ScrobbleTrackAsync(long songId, long sourceId, int playedSeconds, CancellationToken ct = default) =>
        CaptureListenTarget(songId) is { } target
            ? ReportListeningAsync(new(target, playedSeconds, 0, sourceId), ct) : Task.FromResult(false);

    internal async Task<bool> ReportListeningAsync(ListeningReport report, CancellationToken ct)
    {
        var (target, playedSeconds, _, sourceId, _) = report;
        var songId = target.Id;
        CookieContainer session;
        lock (_sessionLock)
        {
            if (target.Source != MusicSource.Netease || target != CaptureListenTarget(songId) || playedSeconds < 10)
                return false;
            // The desktop log service uses its own protocol profile. Its response
            // cookies must never rotate the active playback or sign-in session.
            session = new CookieContainer();
            foreach (var name in new[] { "MUSIC_U", "MUSIC_A", "__csrf", "__csrf_token", "NMTID", "deviceId" })
            {
                var value = CookieValue(_cookies, name);
                if (value.Length > 0) AddCookie(session, name, value);
            }
            if (CookieValue(session, "MUSIC_U").Length == 0) return false;
            AddCookie(session, "os", "osx");
            AddCookie(session, "appver", "3.1.10.5100");
            AddCookie(session, "osver", "15.5");
            AddCookie(session, "channel", "netease");
        }

        try
        {
            var source = sourceId > 0 ? sourceId.ToString() : "";
            var content = source.Length > 0 ? "id=" + source : "";
            object entry = report.IsStart
                ? new { action = "startplay", json = new { id = songId, type = "song", mainsite = "1", mainsiteWeb = "1", content } }
                : new { action = "play", json = new {
                    download = 0, end = "playend", id = songId, sourceId = source, time = playedSeconds,
                    type = "song", wifi = 0, source = "list", mainsite = "1", mainsiteWeb = "1", content } };
            var logs = JsonSerializer.Serialize(new[] { entry });
            using var doc = await PostEApiAsync("/api/feedback/weblog", new { logs }, ct, session);
            return doc.RootElement.TryGetProperty("code", out var c) && c.GetInt32() == 200;
        }
        catch (Exception error) when (CanIgnoreEndpointError(error, ct))
        {
            return false;
        }
    }

    public async Task<List<LyricLine>> GetLyricsAsync(long songId, CancellationToken ct = default)
    {
        // Newer responses may carry both an ordinary LRC and a word-timed YRC.
        // Keep legal line-only releases usable even if YRC is missing or malformed.
        var credits = new LrcParser.NeteaseCredits();
        foreach (bool timed in new[] { true, false })
        {
            try
            {
                using var doc = timed
                    ? await PostWeApiAsync("/weapi/song/lyric/v1", new
                    {
                        id = songId, lv = -1, kv = -1, tv = -1, rv = -1, yv = -1, ytv = -1, yrv = -1
                    }, ct)
                    : await PostWeApiAsync("/weapi/song/lyric", new
                    {
                        id = songId, lv = -1, kv = -1, tv = -1, rv = -1
                    }, ct);
                string? Stream(string key)
                {
                    if (!doc.RootElement.TryGetProperty(key, out var part) || part.ValueKind != JsonValueKind.Object ||
                        !part.TryGetProperty("lyric", out var value) || value.ValueKind != JsonValueKind.String)
                        return null;
                    string? text = value.GetString();
                    return string.IsNullOrWhiteSpace(text) ? null : text;
                }
                var trans = Stream("tlyric");
                var roma = Stream("romalrc");
                var lrc = Stream("lrc");
                // YRC sometimes collapses every credit to 0 or a negative time.
                // LRC has their individual timestamps. Only the vocals use YRC timing.
                credits.Read(lrc);
                if (Stream("yrc") is { } yrc)
                {
                    credits.Read(yrc);
                    var words = LrcParser.ParseBody(yrc, Stream("ytlrc") ?? trans, Stream("yromalrc") ?? roma);
                    if (words.Any(l => l.Words.Count > 0))
                    {
                        credits.ReadLrcCredits(lrc);
                        return credits.Merge(words);
                    }
                }
                var lines = LrcParser.ParseBody(lrc, trans, roma);
                if (lines.Count > 0) return credits.Merge(lines);
            }
            catch (Exception error) when (CanIgnoreEndpointError(error, ct))
            {
                DiagnosticLogger.Warn("Lyrics", $"NetEase {(timed ? "YRC" : "LRC")} unavailable ({error.GetType().Name})");
            }
        }
        // Credits alone must not suppress the legacy lyric request.
        return credits.Merge([]);
    }

    #endregion

    internal static int ReadTiers(JsonElement song) => ReadTiers(song, out _);

    internal static int ReadTiers(JsonElement song, out int hiResSampleRate)
    {
        hiResSampleRate = 0;
        if (song.ValueKind != JsonValueKind.Object) return 0;
        JsonElement FileInfo(string key) => song.TryGetProperty(key, out var value) ? value : default;
        var sq = FileInfo("sq");
        var hr = FileInfo("hr");
        long sqSize = ReadLong(sq, "size"), hrSize = ReadLong(hr, "size");
        int mask = 0;
        if (sqSize > 0) mask |= 1 << (int)AudioQuality.Lossless;
        // Some responses carry a null/empty HR placeholder or repeat the SQ file.
        // The account's highest allowed level alone is not evidence of a separate recording.
        long hrId = ReadLong(hr, "fid");
        if (hrSize > 0 && hrSize != sqSize && (hrId <= 0 || hrId != ReadLong(sq, "fid")))
        {
            mask |= 1 << (int)AudioQuality.HiRes;
            int rate = ReadInt(hr, "sr");
            if (rate is >= 8000 and <= 768000) hiResSampleRate = rate;
        }
        if (ReadLong(FileInfo("h"), "size") > 0) mask |= 1 << (int)AudioQuality.ExHigh;
        if (ReadLong(FileInfo("m"), "size") > 0) mask |= 1 << (int)AudioQuality.Higher;
        if (ReadLong(FileInfo("l"), "size") > 0) mask |= 1 << (int)AudioQuality.Standard;
        return mask;
    }

    // Restored queue entries and cross-platform copies may have no catalogue fields.
    internal async Task<(int Tiers, int SampleRate)> GetSongTiersAsync(long id, CancellationToken ct)
    {
        if (id <= 0) return default;
        using var doc = await PostWeApiAsync("/weapi/v3/song/detail",
            new { c = JsonSerializer.Serialize(new[] { new { id } }) }, ct);
        if (doc.RootElement.TryGetProperty("songs", out var songs) && songs.ValueKind == JsonValueKind.Array)
            foreach (var item in songs.EnumerateArray())
                if (ReadLong(item, "id") == id)
                    return (ReadTiers(item, out int rate), rate);
        return default;
    }

    private static TrackItem ParseTrack(JsonElement el, int index)
    {
        var artists = new List<string>();
        var artistRefs = new List<ArtistRef>();
        long primaryArtistId = 0;
        string primaryArtistName = string.Empty;

        JsonElement arSource = default;
        bool hasAr = (el.TryGetProperty("ar", out arSource) && arSource.ValueKind == JsonValueKind.Array)
                     || (el.TryGetProperty("artists", out arSource) && arSource.ValueKind == JsonValueKind.Array);

        if (hasAr)
        {
            foreach (var a in arSource.EnumerateArray())
            {
                if (a.TryGetProperty("name", out var an) && an.GetString() is string s && !string.IsNullOrEmpty(s))
                {
                    long aid = a.TryGetProperty("id", out var artistIdEl) && artistIdEl.ValueKind == JsonValueKind.Number ? artistIdEl.GetInt64() : 0;
                    artists.Add(s);
                    artistRefs.Add(new ArtistRef { Id = aid, Name = s });
                    if (primaryArtistId == 0 && aid > 0)
                    {
                        primaryArtistId = aid;
                        primaryArtistName = s;
                    }
                }
            }
            for (int i = 0; i < artistRefs.Count - 1; i++)
                artistRefs[i].HasTrailingSeparator = true;
        }

        long albumId = 0;
        string albumName = "";
        string coverUrl = "";
        if (el.TryGetProperty("al", out var al) && al.ValueKind == JsonValueKind.Object)
        {
            albumId = al.TryGetProperty("id", out var aidEl) && aidEl.ValueKind == JsonValueKind.Number ? aidEl.GetInt64() : 0;
            albumName = al.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
            coverUrl = EnsureHttps(al.TryGetProperty("picUrl", out var p) ? p.GetString() ?? "" : "");
        }
        else if (el.TryGetProperty("album", out var al2) && al2.ValueKind == JsonValueKind.Object)
        {
            albumId = al2.TryGetProperty("id", out var aidEl2) && aidEl2.ValueKind == JsonValueKind.Number ? aidEl2.GetInt64() : 0;
            albumName = al2.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
            coverUrl = EnsureHttps(al2.TryGetProperty("picUrl", out var p) ? p.GetString() ?? "" : "");
        }

        long dt = 0;
        if (el.TryGetProperty("dt", out var dtEl) && dtEl.ValueKind == JsonValueKind.Number)
            dt = dtEl.GetInt64();
        else if (el.TryGetProperty("duration", out var durEl) && durEl.ValueKind == JsonValueKind.Number)
            dt = durEl.GetInt64();

        return new TrackItem
        {
            ReportedTiers = ReadTiers(el, out int hiResRate),
            HiResSampleRate = hiResRate,
            Id = el.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0,
            Name = el.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "",
            Artists = string.Join(" / ", artists),
            PrimaryArtistId = primaryArtistId,
            PrimaryArtistName = string.IsNullOrEmpty(primaryArtistName) ? artists.FirstOrDefault() ?? "" : primaryArtistName,
            ArtistList = artistRefs,
            AlbumId = albumId,
            Album = albumName,
            CoverUrl = coverUrl,
            DurationMs = dt,
            Fee = el.TryGetProperty("fee", out var feeEl) && feeEl.ValueKind == JsonValueKind.Number ? feeEl.GetInt32() : 0,
            Index = index
        };
    }

    private readonly Dictionary<long, (long StartMs, long EndMs)?> _chorusCache = new();

    /// <summary>获取网易云官方歌曲副歌（高潮）起止时间戳（毫秒）。</summary>
    public async Task<(long StartMs, long EndMs)?> GetSongChorusAsync(long songId, CancellationToken ct = default)
    {
        if (songId <= 0) return null;
        lock (_chorusCache)
        {
            if (_chorusCache.TryGetValue(songId, out var cached))
                return cached;
        }

        try
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["ids"] = $"[{songId}]"
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://music.163.com/api/song/chorus")
            {
                Content = content
            };
            req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com/");
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement arr = default;
            if (root.TryGetProperty("chorus", out var c1) && c1.ValueKind == JsonValueKind.Array && c1.GetArrayLength() > 0)
                arr = c1;
            else if (root.TryGetProperty("data", out var c2) && c2.ValueKind == JsonValueKind.Array && c2.GetArrayLength() > 0)
                arr = c2;

            (long StartMs, long EndMs)? result = null;
            if (arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
            {
                var first = arr[0];
                long start = first.TryGetProperty("startTime", out var st) && st.ValueKind == JsonValueKind.Number ? st.GetInt64() : 0;
                long end = first.TryGetProperty("endTime", out var et) && et.ValueKind == JsonValueKind.Number ? et.GetInt64() : 0;
                if (start > 0)
                    result = (start, end);
            }

            lock (_chorusCache)
            {
                if (_chorusCache.Count >= 64)
                    _chorusCache.Clear();
                _chorusCache[songId] = result;
            }
            return result;
        }
        catch
        {
            return null;
        }
    }

    public static string EnsureHttps(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return string.Empty;
        return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            ? "https://" + url[7..]
            : url;
    }

    public void Dispose()
    {
        _http.Dispose();
        _audioHttp.Dispose();
        _audioPolicy.Dispose();
    }
}
