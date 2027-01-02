using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>
/// 最小可用的 QQ 音乐源：搜索 + 取播放直链。
/// 说明：QQ 音乐现在要求带登录态（Cookie 里的 uin / qqmusic_key），匿名搜索只会返回空列表，
/// 免费曲可以拿到 128k 直链，VIP/付费曲服务端会返回 result=104003（purl 为空），此时给出明确提示。
/// </summary>
public sealed partial class QQMusicApiClient : IDisposable
{
    private const string MusicuUrl = "https://u.y.qq.com/cgi-bin/musicu.fcg";

    private string CookiePath => Path.Combine(_sessionDirectory!, "qq_cookie.txt");

    /// <summary>昵称/头像的小缓存：重启后不用等网络就能显示账号。</summary>
    private string ProfilePath => Path.Combine(_sessionDirectory!, "qq_profile.json");

    private CookieContainer _cookies = new();
    private readonly HttpClient _http;
    private static readonly HttpClient MediaClient = new(QqMediaCheck.PublicHandler()) { Timeout = TimeSpan.FromSeconds(20) };
    private HttpClient MediaTransport => _injectedHandler == null ? MediaClient : _http;
    private readonly HttpMessageHandler? _injectedHandler;
    private QQMusicApiClient? _qrCandidate;
    private bool _qrIsWeChat, _qrReady, _qrPolling;
    private string _uin = "0";
    private string _encryptedUin = string.Empty;
    private string _nickname = string.Empty;
    private string _avatarUrl = string.Empty;
    private int _loginType = 2; // 2 = QQ, 1 = 微信
    private bool _isVip;
    private string _vipLabel = string.Empty;
    private bool _profileSyncedThisSession;
    private long _profileRequest;
    private readonly Dictionary<string, List<LyricLine>> _lyricCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SongFileMeta> _songFileMetaCache = new(StringComparer.Ordinal);
    private readonly object _fileMetaLock = new();

    private sealed record SongFileMeta(
        string MediaMid,
        long SizeMaster,
        long SizePremium,
        long SizeSurround,
        long SizeFlac,
        long Size320,
        long Size192Ogg,
        long Size128);

    /// <summary>本会话是否已从服务端拉取过一次最新账号资料（昵称/头像/VIP/EncUin）。</summary>
    public bool ProfileSyncedThisSession => _profileSyncedThisSession;
    // Completing a sync attempt does not mean the service actually returned a membership profile.
    internal bool HasHomeProfile { get; private set; }
    internal bool MembershipKnown { get; private set; }

    /// <summary>是否已登录：只看音乐站票据，qrsig 之类的过程 Cookie 不算。</summary>
    public bool HasCookie =>
        !string.IsNullOrEmpty(ReadCookie("qm_keyst", "https://u.y.qq.com")
                              ?? ReadCookie("qqmusic_key", "https://u.y.qq.com"));

    /// <summary>QQ 音乐昵称（登录后才有）。</summary>
    public string Nickname => _nickname;

    /// <summary>QQ 音乐头像地址（登录后才有）。</summary>
    public string AvatarUrl => _avatarUrl;

    /// <summary>当前 QQ 音乐账号是否为绿钻 / 超级会员 VIP。</summary>
    public bool IsVip => _isVip && !NeedsLogin;
    internal bool IsSuperVip => IsVip && (VipLabel.Contains("超级", StringComparison.OrdinalIgnoreCase) ||
        VipLabel.Contains("黑钻", StringComparison.OrdinalIgnoreCase));
    internal string AccountId { get { lock (_renewLock) return HasCookie && _uin != "0" ? _uin : ""; } }
    internal bool NeedsLogin { get; private set; }
    private long _loginGeneration;
    internal long LoginGeneration => Interlocked.Read(ref _loginGeneration);
    private long _verifiedAt;
    private readonly SemaphoreSlim _loginCheck = new(1, 1);

    private void SessionChanged()
    {
        Interlocked.Increment(ref _loginGeneration);
        DiscardQrCandidate();
        _renewal = null;
        _loginChanged.Cancel();
        _loginChanged.Dispose();
        _loginChanged = new();
        _nextRefresh = _lastRenewed = 0;
        _nickname = _avatarUrl = _encryptedUin = _vipLabel = string.Empty;
        _isVip = _profileSyncedThisSession = false;
        HasHomeProfile = MembershipKnown = false;
        NeedsLogin = false;
        _verifiedAt = 0;
    }

    // A public profile (including VIP icons) can outlive the playback session.
    // Check only on denial, never sign out or clear a cookie on a network failure.
    private async Task CheckPlaybackLoginAsync(CancellationToken ct)
    {
        await _loginCheck.WaitAsync(ct);
        try
        {
            var generation = LoginGeneration;
            var ticketVersion = Interlocked.Read(ref _lastRenewed);
            if (_verifiedAt != 0 && Environment.TickCount64 - _verifiedAt < 60000) return;
            _verifiedAt = Environment.TickCount64;
            using var doc = await PostPublicAsync("music.UserInfo.userInfoServer", "GetLoginUserInfo", new { }, ct);
            var root = doc.RootElement;
            if (generation != Interlocked.Read(ref _loginGeneration) ||
                !root.TryGetProperty("code", out var code) || !code.TryGetInt32(out int rc) || rc != 0 ||
                !root.TryGetProperty("req_1", out var req) || !req.TryGetProperty("code", out var sub) ||
                !sub.TryGetInt32(out int status) || status is not (0 or 1000)) return;
            lock (_renewLock)
                if (generation == LoginGeneration && ticketVersion == _lastRenewed)
                    NeedsLogin = status == 1000;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException) { }
        finally { _loginCheck.Release(); }
    }

    /// <summary>VIP 身份文案（如「绿钻 VIP」「超级会员」）。</summary>
    public string VipLabel => string.IsNullOrEmpty(_vipLabel) ? (_isVip ? "绿钻 VIP" : string.Empty) : _vipLabel;

    public QQMusicApiClient() : this(null, loadSavedState: true) { }

    /// <summary>Use an injected transport without reading the user's saved cookies or profile.</summary>
    internal QQMusicApiClient(HttpMessageHandler handler) : this(handler, loadSavedState: false) { }

    internal QQMusicApiClient(HttpMessageHandler? handler, bool loadSavedState, string? sessionDirectory = null)
        : this(handler, loadSavedState, sessionDirectory, disposeHandler: true) { }

    private QQMusicApiClient(HttpMessageHandler? handler, bool loadSavedState, string? sessionDirectory, bool disposeHandler)
    {
        _sessionDirectory = sessionDirectory ?? (loadSavedState ? AppPaths.DataDirectory : null);
        _injectedHandler = handler;
        bool injected = handler != null;
        _http = CreateSessionClient(handler, disposeHandler);
        _reportTransport = injected ? _http : ReportClient;
        // A late refresh must not auto-apply Set-Cookie to the active account.
        _renewHttp = injected ? _http : new HttpClient(new HttpClientHandler
        {
            UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All
        }) { Timeout = TimeSpan.FromSeconds(12) };
        if (loadSavedState)
        {
            LoadCookie();
            if (HasCookie) LoadCachedProfile();
            RestoreRenewal();
        }
    }

    private static HttpClient CreateSessionClient(HttpMessageHandler? handler = null,
        bool disposeHandler = true)
    {
        var client = new HttpClient(handler ?? new ReadFallback(new HttpClientHandler
        {
            UseCookies = false, AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All
        }), handler == null || disposeHandler) { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Referrer = new Uri("https://y.qq.com/");
        return client;
    }

    // Swaps and request snapshots share _renewLock. No live handler owns a session.
    private void ReplaceCookies(CookieContainer cookies) => _cookies = cookies;

    private sealed record RequestSession(string Uin, int LoginType, string EncryptedUin, string Key,
        string? OpenId, string Header);

    private RequestSession Snapshot()
    {
        lock (_renewLock)
            return new(_uin, _loginType, EncUin, MusicKey, ReadCookie("wxopenid", MusicuUrl),
                _cookies.GetCookieHeader(new Uri(MusicuUrl)));
    }

    private async Task<HttpResponseMessage> SendSessionAsync(HttpRequestMessage request, CancellationToken ct,
        bool login = false, RequestSession? session = null)
    {
        var uri = request.RequestUri!;
        CookieContainer jar;
        string header;
        lock (_renewLock)
        {
            jar = _cookies;
            header = session?.Header ?? jar.GetCookieHeader(uri);
        }
        if (header.Length > 0) request.Headers.Add("Cookie", header);
        var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        // Only a private scan candidate may accept response cookies.
        if (login && response.Headers.TryGetValues("Set-Cookie", out var values))
            lock (_renewLock)
                foreach (var value in values)
                    try { jar.SetCookies(uri, value); } catch (CookieException) { }
        return response;
    }

    // ---------- 账号资料 ----------

    private void LoadCachedProfile()
    {
        try
        {
            if (!File.Exists(ProfilePath))
                return;
            using var doc = JsonDocument.Parse(File.ReadAllText(ProfilePath));
            var root = doc.RootElement;
            // Cookie 与资料文件可能分别写入失败。旧格式无法判定归属，等联网刷新。
            if (AccountId.Length == 0 || GetString(root, "accountId") != AccountId ||
                GetInt(root, "loginType") != _loginType) return;
            _nickname = GetString(root, "nick");
            _avatarUrl = NormalizeImageUrl(GetString(root, "avatar"));
            _encryptedUin = GetString(root, "encUin");
            _isVip = root.TryGetProperty("isVip", out var v) && v.ValueKind == JsonValueKind.True;
            _vipLabel = GetString(root, "vipLabel");
            // 清理旧版本误把微信 19 位 wxuin 拼进 QQ 头像链接的无效缓存
            if (_loginType == 1 && _avatarUrl.Contains("q1.qlogo.cn", StringComparison.OrdinalIgnoreCase))
                _avatarUrl = string.Empty;
        }
        catch
        {
            // 缓存坏了就当没有，不影响登录
        }
    }

    private void SaveCachedProfile()
    {
        if (_sessionDirectory == null || AccountId.Length == 0) return;
        try
        {
            var dir = Path.GetDirectoryName(ProfilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(ProfilePath, JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["accountId"] = AccountId,
                ["nick"] = _nickname,
                ["avatar"] = _avatarUrl,
                ["encUin"] = _encryptedUin,
                ["isVip"] = _isVip,
                ["vipLabel"] = _vipLabel,
                ["loginType"] = _loginType
            }));
        }
        catch
        {
        }
    }

    /// <summary>拉一次 QQ 音乐账号的昵称、头像、VIP 身份与加密 UIN（同时兼容微信与 QQ 登录）。</summary>
    private static bool LoginRejected(long code) => code is 1000 or 2001 or 100000;

    internal enum ProfileCheck { Skipped, Updated, TransientFailure }

    // 主接口和补充接口都返回后，只有最新一次请求可以提交这份资料。
    private sealed class ProfileDraft(QQMusicApiClient client)
    {
        internal string Nickname = client._nickname, Avatar = client._avatarUrl, EncryptedUin = client._encryptedUin;
        internal bool IsVip = client._isVip;
        internal string VipLabel = client._vipLabel;
        internal bool HasHome, HasIcons;
        internal bool NeedsDetails => Nickname.Length == 0 || Avatar.Length == 0;
    }

    public async Task<bool> LoadProfileAsync(CancellationToken ct = default) =>
        await CheckProfileAsync(ct) == ProfileCheck.Updated;

    internal Task<ProfileCheck> CheckProfileAsync(CancellationToken ct)
    {
        long generation, request;
        lock (_renewLock)
        {
            if (ct.IsCancellationRequested || !HasCookie) return Task.FromResult(ProfileCheck.Skipped);
            generation = LoginGeneration;
            request = Interlocked.Increment(ref _profileRequest);
        }
        return LoadProfileCoreAsync(ct, true, generation, request);
    }

    private async Task<ProfileCheck> LoadProfileCoreAsync(CancellationToken ct, bool allowRenew, long generation, long request)
    {
        bool Current() => generation == LoginGeneration && request == Interlocked.Read(ref _profileRequest)
            && !ct.IsCancellationRequested && HasCookie;
        bool transient = false, rejected = false, received = false;
        async Task<bool> Renew(bool force)
        {
            Task<bool> renewal;
            lock (_renewLock)
            {
                if (!Current()) return false;
                renewal = TryRefreshSessionAsync(force, ct);
            }
            return await renewal;
        }

        async Task<JsonElement> Fetch(string module, string method, object args)
        {
            try
            {
                Task<JsonDocument> pending;
                lock (_renewLock)
                {
                    if (!Current()) return default;
                    pending = PostPublicAsync(module, method, args, ct);
                }
                using var doc = await pending;
                if (!Current()) return default;
                var code = GetLong(doc.RootElement, "code");
                if (code == 0 && TryPath(doc.RootElement, out var result, "req_1"))
                    code = GetLong(result, "code");
                if (code == 0 && TryPath(doc.RootElement, out var data, "req_1", "data"))
                    return data.Clone();
                rejected |= code == 401 || LoginRejected(code);
                transient |= code is 408 or 429 or >= 500 and < 600;
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException
                or JsonException or InvalidOperationException)
            {
                rejected |= e is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized };
                transient |= e is not HttpRequestException http ||
                    http.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                        or >= HttpStatusCode.InternalServerError;
            }
            return default;
        }

        if (allowRenew && await Renew(NeedsLogin)) allowRenew = false;
        ProfileDraft draft;
        string cardId;
        lock (_renewLock)
        {
            if (!Current()) return ProfileCheck.Skipped;
            draft = new(this);
            cardId = EncUin;
        }

        var home = await Fetch("music.UnifiedHomepage.UnifiedHomepageSrv", "GetHomepageHeader", new { });
        if (!Current()) return ProfileCheck.Skipped;
        if (TryPath(home, out var info, "Info") && info.ValueKind == JsonValueKind.Object)
        {
            if (TryPath(info, out var profile, "BaseInfo") && profile.ValueKind == JsonValueKind.Object)
            {
                var name = GetString(profile, "Name");
                var avatar = GetString(profile, "Avatar");
                if (avatar.Length == 0) avatar = GetString(profile, "BigAvatar");
                var encUin = GetString(profile, "EncryptedUin");
                if (name.Length > 0) draft.Nickname = name;
                if (avatar.Length > 0) draft.Avatar = NormalizeImageUrl(avatar);
                if (encUin.Length > 0) draft.EncryptedUin = encUin;
                received = draft.HasHome = name.Length > 0 || avatar.Length > 0 || encUin.Length > 0;
            }
            bool modern = TryPath(info, out var icons, "NewIconInfo", "iconlist") && icons.ValueKind == JsonValueKind.Array;
            draft.HasIcons = modern || (TryPath(info, out var legacy, "Icons") && legacy.ValueKind == JsonValueKind.Array);
            if (draft.HasIcons)
            {
                received = true;
                ParseVipFromHomepageInfo(info, draft, modern);
            }
        }
        if (draft.NeedsDetails && !rejected)
        {
            var details = await Fetch("music.UserInfo.userInfoServer", "GetLoginUserInfo", new { });
            if (!Current()) return ProfileCheck.Skipped;
            if (TryPath(details, out var user, "info"))
            {
                var nick = GetString(user, "nick");
                var logo = GetString(user, "logo");
                if (draft.Nickname.Length == 0 && nick.Length > 0) draft.Nickname = nick;
                if (draft.Avatar.Length == 0 && logo.Length > 0) draft.Avatar = NormalizeImageUrl(logo);
                received |= nick.Length > 0 || logo.Length > 0;
            }
        }
        if (draft.NeedsDetails && !rejected)
        {
            var card = await Fetch("music.homepage.HomepageShareSvr", "GetMusicBusinessCard",
                new { EncUin = draft.EncryptedUin.Length == 0 ? cardId : draft.EncryptedUin });
            if (!Current()) return ProfileCheck.Skipped;
            var before = (draft.Nickname, draft.Avatar);
            FindProfileFields(card, draft);
            received |= before != (draft.Nickname, draft.Avatar);
        }
        if (allowRenew && rejected && await Renew(true) && Current())
            return await LoadProfileCoreAsync(ct, false, generation, request);

        lock (_renewLock)
        {
            if (!Current()) return ProfileCheck.Skipped;
            if (rejected || !received)
            {
                // 离线保留上次显示的资料，不能作为本次已核实的账号权益。
                HasHomeProfile = MembershipKnown = false;
                return transient && !rejected ? ProfileCheck.TransientFailure : ProfileCheck.Skipped;
            }
            if (draft.Avatar.Length == 0 && _loginType == 2 && _uin.Length is >= 5 and <= 12)
                draft.Avatar = $"https://q1.qlogo.cn/g?b=qq&nk={_uin}&s=140";
            _nickname = draft.Nickname;
            _avatarUrl = draft.Avatar;
            _encryptedUin = draft.EncryptedUin;
            _isVip = draft.IsVip;
            _vipLabel = draft.VipLabel;
            HasHomeProfile = draft.HasHome;
            MembershipKnown = draft.HasHome && draft.HasIcons;
            _profileSyncedThisSession = true;
            SaveCachedProfile();
            return transient && !draft.HasHome ? ProfileCheck.TransientFailure : ProfileCheck.Updated;
        }
    }

    private static void ParseVipFromHomepageInfo(JsonElement info, ProfileDraft draft, bool modern)
    {
        bool foundVip = false;
        string foundLabel = string.Empty;

        // 优先读 NewIconInfo.iconlist（包含清晰的 Helptxt，例如「年费超级会员」「豪华绿钻」）
        foreach (var icon in Children(info, "NewIconInfo", "iconlist"))
        {
            var srcUrl = GetString(icon, "srcUrl");
            var greyUrl = GetString(icon, "GreyURL");
            var helpTxt = GetString(icon, "Helptxt");
            var tips = GetString(icon, "Tips");

            // 有 GreyURL 或图标本身带灰态标记则跳过
            if (!string.IsNullOrEmpty(greyUrl) ||
                srcUrl.Contains("grey", StringComparison.OrdinalIgnoreCase) ||
                srcUrl.Contains("_g.", StringComparison.OrdinalIgnoreCase))
                continue;

            // 听书/有声会员不算音乐 VIP
            if (srcUrl.Contains("bookvip", StringComparison.OrdinalIgnoreCase) ||
                srcUrl.Contains("/audio/", StringComparison.OrdinalIgnoreCase))
                continue;

            if (helpTxt.Contains("超级会员", StringComparison.OrdinalIgnoreCase) ||
                helpTxt.Contains("黑钻", StringComparison.OrdinalIgnoreCase) ||
                tips.Contains("超级会员", StringComparison.OrdinalIgnoreCase) ||
                srcUrl.Contains("svip", StringComparison.OrdinalIgnoreCase))
            {
                foundVip = true;
                foundLabel = !string.IsNullOrWhiteSpace(helpTxt) ? helpTxt : "超级会员";
                break;
            }

            if (helpTxt.Contains("绿钻", StringComparison.OrdinalIgnoreCase) ||
                helpTxt.Contains("付费音乐包", StringComparison.OrdinalIgnoreCase) ||
                tips.Contains("绿钻", StringComparison.OrdinalIgnoreCase) ||
                srcUrl.Contains("/vip/", StringComparison.OrdinalIgnoreCase) ||
                srcUrl.Contains("greenvip", StringComparison.OrdinalIgnoreCase))
            {
                foundVip = true;
                if (string.IsNullOrEmpty(foundLabel))
                    foundLabel = !string.IsNullOrWhiteSpace(helpTxt) ? helpTxt : "绿钻 VIP";
            }
        }

        // 新版明确返回空列表或灰色图标表示已失效，只有缺失时才读旧版 Icons。
        if (!modern)
        {
            foreach (var icon in Children(info, "Icons"))
            {
                var url = GetString(icon, "IconURL");
                if (string.IsNullOrEmpty(url) ||
                    url.Contains("grey", StringComparison.OrdinalIgnoreCase) ||
                    url.Contains("_g.", StringComparison.OrdinalIgnoreCase) ||
                    url.Contains("/audio/", StringComparison.OrdinalIgnoreCase) ||
                    url.Contains("bookvip", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (url.Contains("svip", StringComparison.OrdinalIgnoreCase))
                {
                    foundVip = true;
                    foundLabel = "超级会员";
                    break;
                }
                if (url.Contains("/vip/", StringComparison.OrdinalIgnoreCase) ||
                    url.Contains("greenvip", StringComparison.OrdinalIgnoreCase))
                {
                    foundVip = true;
                    if (string.IsNullOrEmpty(foundLabel))
                        foundLabel = "绿钻 VIP";
                }
            }
        }

        // 完整的空列表也有含义，会员过期后应撤销旧徽标。
        draft.IsVip = foundVip;
        draft.VipLabel = foundLabel;
    }

    /// <summary>在 JSON 里找出 Nick / Headurl 字段（业务卡结构偶尔会变，别写死路径）。</summary>
    private static void FindProfileFields(JsonElement element, ProfileDraft draft)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    var name = prop.Name;
                    // 业务卡只补足缺项，不能覆盖主页已确认的会员状态。
                    if (draft.HasIcons && (name.Contains("vip", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("GreenDiamond", StringComparison.OrdinalIgnoreCase))) continue;
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var value = prop.Value.GetString();
                        if (string.IsNullOrEmpty(value))
                            continue;

                        if (string.IsNullOrEmpty(draft.Nickname) &&
                            (name.Equals("Nick", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("Nickname", StringComparison.OrdinalIgnoreCase)))
                        {
                            draft.Nickname = value;
                        }
                        else if (string.IsNullOrEmpty(draft.Avatar) &&
                                 (name.Equals("Headurl", StringComparison.OrdinalIgnoreCase) ||
                                  name.Equals("Avatar", StringComparison.OrdinalIgnoreCase) ||
                                  name.Equals("HeadUrl", StringComparison.OrdinalIgnoreCase)))
                        {
                            draft.Avatar = NormalizeImageUrl(value);
                        }
                        else if (name.Contains("vip", StringComparison.OrdinalIgnoreCase) &&
                                 (value.Contains("svip", StringComparison.OrdinalIgnoreCase) ||
                                  value.Contains("super", StringComparison.OrdinalIgnoreCase)))
                        {
                            draft.IsVip = true;
                            draft.VipLabel = "超级会员";
                        }
                        else if (name.Contains("vip", StringComparison.OrdinalIgnoreCase) &&
                                 (value.Contains("green", StringComparison.OrdinalIgnoreCase) ||
                                  value.Contains("icon", StringComparison.OrdinalIgnoreCase)))
                        {
                            draft.IsVip = true;
                            if (string.IsNullOrEmpty(draft.VipLabel)) draft.VipLabel = "绿钻 VIP";
                        }
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var num) && num > 0)
                    {
                        if (name.Equals("SuperVip", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("SVip", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("IsSuperVip", StringComparison.OrdinalIgnoreCase))
                        {
                            draft.IsVip = true;
                            draft.VipLabel = "超级会员";
                        }
                        else if (name.Equals("Vip", StringComparison.OrdinalIgnoreCase) ||
                                 name.Equals("IsVip", StringComparison.OrdinalIgnoreCase) ||
                                 name.Equals("GreenVip", StringComparison.OrdinalIgnoreCase) ||
                                 name.Equals("VipFlag", StringComparison.OrdinalIgnoreCase) ||
                                 name.Equals("VipLevel", StringComparison.OrdinalIgnoreCase) ||
                                 name.Equals("GreenDiamond", StringComparison.OrdinalIgnoreCase))
                        {
                            draft.IsVip = true;
                            if (string.IsNullOrEmpty(draft.VipLabel)) draft.VipLabel = "绿钻 VIP";
                        }
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.True &&
                             name.Contains("vip", StringComparison.OrdinalIgnoreCase))
                    {
                        draft.IsVip = true;
                        if (string.IsNullOrEmpty(draft.VipLabel)) draft.VipLabel = "绿钻 VIP";
                    }
                    else
                    {
                        FindProfileFields(prop.Value, draft);
                    }
                }
                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    FindProfileFields(item, draft);
                break;
        }
    }

    // ---------- Cookie ----------

    private void LoadCookie()
    {
        try
        {
            if (!File.Exists(CookiePath))
                return;
            var raw = LoginFile.Read(CookiePath, out var legacy).Trim();
            if (raw.Length == 0) return;
            if (ApplyCookieString(raw))
            {
                if (legacy)
                {
                    RestoreRenewal();
                    if (_renewal != null) SaveRenewal();
                    PersistCookies(saveRenewal: false);
                }
            }
            else
            {
                ReplaceCookies(new CookieContainer());
                _uin = "0";
                _loginType = 2;
            }
        }
        catch { }
    }

    /// <summary>把浏览器里复制的 Cookie 整串存下来（形如 "uin=123; qqmusic_key=...; qm_keyst=..."）。</summary>
    public bool SaveCookieString(string raw)
    {
        lock (_renewLock)
        {
            // Validate in isolation before replacing the current login.
            using var candidate = new QQMusicApiClient(new HttpClientHandler());
            if (!candidate.ApplyCookieString(raw)) return false;
            AdoptLogin(candidate);
            return true;
        }
    }

    /// <summary>退出 QQ 音乐登录：清掉内存与磁盘上的 Cookie。</summary>
    public void ClearCookie()
    {
        lock (_renewLock) ClearLogin();
    }

    private void ClearLogin()
    {
        ReplaceCookies(new CookieContainer());

        try
        {
            if (_sessionDirectory != null) LoginFile.Clear(CookiePath);
        }
        catch { }

        ForgetRenewal();
        SessionChanged();
        _uin = "0";
        _loginType = 2;

        try
        {
            if (_sessionDirectory != null && File.Exists(ProfilePath))
                File.Delete(ProfilePath);
        }
        catch { }
    }

    private bool ApplyCookieString(string raw)
    {
        lock (_renewLock) return LoadLogin(raw);
    }

    private bool LoadLogin(string raw)
    {
        foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var idx = part.IndexOf('=');
            if (idx <= 0)
                continue;
            var name = part[..idx].Trim();
            var value = part[(idx + 1)..].Trim();
            if (name.Length == 0 || value.Length == 0)
                continue;

            try
            {
                if (name.Equals("p_skey", StringComparison.OrdinalIgnoreCase) || name.Equals("skey", StringComparison.OrdinalIgnoreCase)) continue;
                _cookies.Add(new Cookie(name, value, "/", ".qq.com") { Secure = true });
            }
            catch
            {
                // 非法 cookie 字符（换行、逗号等）直接跳过，别让整串失效
                continue;
            }
        }

        // 微信登录也可能携带 uin，身份归属不能依赖 Cookie 的排列顺序。
        var wx = ReadCookie("wxuin", MusicuUrl);
        _loginType = string.IsNullOrEmpty(wx) ? 2 : 1;
        _uin = _loginType == 1 ? wx! : ReadCookie("uin", MusicuUrl) ?? "0";
        if (!HasAccountIdentity()) return false;
        SessionChanged();
        _renewal = ReadRenewal(default);
        return true;
    }

    private bool HasAccountIdentity()
    {
        string id = NormalizeUin(_uin);
        return HasCookie && id.All(char.IsAsciiDigit) && long.TryParse(id, out var value) && value > 0;
    }

    private void AdoptLogin(QQMusicApiClient candidate)
    {
        // 只复制已验证的候选会话，不复用旧账号或扫码过程使用的网络容器。
        var next = new CookieContainer();
        next.Add(candidate._cookies.GetAllCookies());
        ReplaceCookies(next);
        SessionChanged();
        _uin = candidate._uin;
        _loginType = candidate._loginType;
        _renewal = candidate._renewal;
        _nickname = candidate._nickname;
        _avatarUrl = candidate._avatarUrl;
        PersistCookies();
        SaveCachedProfile();
    }

    // ---------- 扫码登录 ----------

    private const string PtqrshowUrl =
        "https://ssl.ptlogin2.qq.com/ptqrshow?appid=716027609&e=2&l=M&s=3&d=72&v=4&t={0}&daid=383&pt_3rd_aid=100497308";

    private string? _qrsig;

    private void DiscardQrCandidate()
    {
        var previous = _qrCandidate;
        _qrCandidate = null;
        _qrPolling = _qrReady = false;
        previous?.Dispose();
    }

    // 同一时刻只允许最后创建的二维码提交。扫码全程使用独立且不落盘的客户端，
    // 包括登录前几步返回的 Cookie，取消、手动登录及退出都使旧回调失效。
    private async Task<byte[]?> StartQrAsync(bool weChat, CancellationToken ct)
    {
        QQMusicApiClient candidate;
        lock (_renewLock)
        {
            ct.ThrowIfCancellationRequested();
            DiscardQrCandidate();
            _qrIsWeChat = weChat;
            candidate = _qrCandidate = new QQMusicApiClient(_injectedHandler, false, null, disposeHandler: false);
        }
        try
        {
            var png = weChat ? await candidate.CreateWeChatQrCoreAsync(ct) : await candidate.CreateQqQrCoreAsync(ct);
            lock (_renewLock)
            {
                if (!ReferenceEquals(candidate, _qrCandidate)) return null;
                _qrReady = png != null && !ct.IsCancellationRequested;
                return _qrReady ? png : null;
            }
        }
        catch (Exception e) when (e is ObjectDisposedException or OperationCanceledException &&
            !ct.IsCancellationRequested && !ReferenceEquals(candidate, _qrCandidate)) { return null; }
        finally
        {
            lock (_renewLock)
                if (!_qrReady && ReferenceEquals(candidate, _qrCandidate)) DiscardQrCandidate();
        }
    }

    private async Task<QqQrState> PollLoginAsync(bool weChat, CancellationToken ct)
    {
        var expired = new QqQrState(QqQrStatus.Expired, "二维码已失效，请刷新");
        QQMusicApiClient candidate;
        lock (_renewLock)
        {
            ct.ThrowIfCancellationRequested();
            if (_qrCandidate == null || weChat != _qrIsWeChat) return expired;
            if (!_qrReady || _qrPolling) return new QqQrState(QqQrStatus.Waiting, "正在确认登录");
            candidate = _qrCandidate;
            _qrPolling = true;
        }
        try
        {
            var state = weChat ? await candidate.PollWeChatQrCoreAsync(ct) : await candidate.PollQqQrCoreAsync(ct);
            lock (_renewLock)
            {
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(candidate, _qrCandidate)) return expired;
                if (state.Status == QqQrStatus.Success) AdoptLogin(candidate);
                else if (state.Status is QqQrStatus.Failed or QqQrStatus.Expired) DiscardQrCandidate();
                return state;
            }
        }
        catch (Exception e) when (e is ObjectDisposedException or OperationCanceledException &&
            !ct.IsCancellationRequested && !ReferenceEquals(candidate, _qrCandidate)) { return expired; }
        finally
        {
            lock (_renewLock)
                if (ReferenceEquals(candidate, _qrCandidate))
                {
                    _qrPolling = false;
                    if (ct.IsCancellationRequested) DiscardQrCandidate();
                }
        }
    }

    /// <summary>取一张 QQ 登录二维码（服务端直接返回 PNG）。取完用 <see cref="PollQrLoginAsync"/> 轮询。</summary>
    public Task<byte[]?> CreateLoginQrAsync(CancellationToken ct = default) => StartQrAsync(false, ct);

    private async Task<byte[]?> CreateQqQrCoreAsync(CancellationToken ct)
    {
        _qrsig = null;
        var url = string.Format(PtqrshowUrl, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + Random.Shared.Next(1000));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Referrer = new Uri("https://xui.ptlogin2.qq.com/");
        using var resp = await SendSessionAsync(req, ct, login: true);
        if (!resp.IsSuccessStatusCode)
            return null;

        var png = await resp.Content.ReadAsByteArrayAsync(ct);
        ct.ThrowIfCancellationRequested();
        _qrsig = ReadCookie("qrsig", "https://ssl.ptlogin2.qq.com");
        return png.Length > 0 ? png : null;
    }

    /// <summary>轮询扫码状态；扫码确认后会自己走完 check_sig → authorize → QQLogin，把音乐站 Cookie 落盘。</summary>
    public Task<QqQrState> PollQrLoginAsync(CancellationToken ct = default) => PollLoginAsync(false, ct);

    private async Task<QqQrState> PollQqQrCoreAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_qrsig))
            return new QqQrState(QqQrStatus.Failed, "二维码未初始化，请点击刷新");

        var token = Hash33(_qrsig);
        var url =
            "https://ssl.ptlogin2.qq.com/ptqrlogin?u1=" + Uri.EscapeDataString("https://graph.qq.com/oauth2.0/login_jump") +
            $"&ptqrtoken={token}&ptredirect=0&h=1&t=1&g=1&from_ui=1&ptlang=2052" +
            $"&action=0-0-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}&js_ver=20102616&js_type=1" +
            "&login_sig=&pt_uistyle=40&aid=716027609&daid=383&pt_3rd_aid=100497308&has_onekey=1";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Referrer = new Uri("https://xui.ptlogin2.qq.com/");
        using var resp = await SendSessionAsync(req, ct, login: true);
        var text = await resp.Content.ReadAsStringAsync(ct);

        var code = Extract(text, @"ptuiCB\('(\d+)'");
        switch (code)
        {
            case "66":
                return new QqQrState(QqQrStatus.Waiting, "请使用手机 QQ 扫码");
            case "67":
                return new QqQrState(QqQrStatus.Scanned, "已扫码，请在手机上确认登录");
            case "65":
                return new QqQrState(QqQrStatus.Expired, "二维码已过期");
            case "0":
            {
                var checkUrl = Extract(text, @"ptuiCB\('0','0','([^']+)'");
                if (string.IsNullOrEmpty(checkUrl))
                    return new QqQrState(QqQrStatus.Failed, "登录回调地址解析失败");

                return await CompleteLoginAsync(checkUrl, ct)
                    ? new QqQrState(QqQrStatus.Success, "登录成功")
                    : new QqQrState(QqQrStatus.Failed, "换取 QQ 音乐登录态失败，可改用「粘贴 Cookie」方式");
            }
            default:
                return new QqQrState(QqQrStatus.Failed,
                    string.IsNullOrEmpty(code) ? "无法识别的登录状态" : $"登录状态异常（{code}）");
        }
    }

    /// <summary>扫码确认后的三步：check_sig 拿 p_skey → oauth2 authorize 拿 code → QQLogin 换音乐站票据。</summary>
    internal static bool ValidLoginUri(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == "https" &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.IdnHost is
        "ssl.ptlogin2.qq.com" or "ptlogin2.graph.qq.com" or "graph.qq.com" or "ssl.ptlogin2.graph.qq.com" or "ptlogin2.qq.com";

    private async Task<bool> CompleteLoginAsync(string checkSigUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(checkSigUrl, UriKind.Absolute, out var next)) return false;
        for (int hops = 0; ; hops++)
        {
            if (hops > 5 || !ValidLoginUri(next)) return false;
            using var request = new HttpRequestMessage(HttpMethod.Get, next);
            using var response = await SendSessionAsync(request, ct, login: true);
            if (response.IsSuccessStatusCode) break;
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) ||
                response.Headers.Location is not { } redirect || !Uri.TryCreate(next, redirect, out next)) return false;
        }

        var pSkey = ReadCookie("p_skey", "https://graph.qq.com")
                    ?? ReadCookie("p_skey", "https://u.y.qq.com")
                    ?? ReadCookie("p_skey", "https://y.qq.com");
        if (string.IsNullOrEmpty(pSkey))
            return false;

        var gtk = Hash33(pSkey, 5381);
        var uin = NormalizeUin(ReadCookie("p_uin", "https://graph.qq.com")
                               ?? ReadCookie("uin", "https://u.y.qq.com")
                               ?? _uin);

        // 2) authorize：必须拿到 302 里的 code（关掉自动跳转才读得到 Location）
        var form = new List<KeyValuePair<string, string>>
        {
            new("response_type", "code"),
            new("client_id", "100497308"),
            new("redirect_uri", "https://y.qq.com/portal/wx_redirect.html?login_type=1&surl=https%3A%2F%2Fy.qq.com%2F"),
            new("scope", "get_user_info,get_app_friends"),
            new("state", "state"),
            new("switch", string.Empty),
            new("from_ptlogin", "1"),
            new("src", "1"),
            new("update_auth", "1"),
            new("openapi", "1010"),
            new("g_tk", gtk),
            new("auth_time", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString()),
            new("ui", Guid.NewGuid().ToString("N").ToUpperInvariant())
        };

        using var authReq = new HttpRequestMessage(HttpMethod.Post, "https://graph.qq.com/oauth2.0/authorize")
        {
            Content = new FormUrlEncodedContent(form)
        };
        authReq.Headers.Referrer = new Uri("https://graph.qq.com/");
        using var authResp = await SendSessionAsync(authReq, ct, login: true);

        var location = authResp.Headers.Location?.ToString() ?? string.Empty;
        var code = Extract(location, @"code=([0-9A-Za-z]+)");
        if (string.IsNullOrEmpty(code))
            return false;

        // 3) 用 code 换音乐站票据：响应的 Set-Cookie 就是 qm_keyst / qqmusic_playback_key
        var body = new
        {
            comm = new { g_tk = gtk, uin, format = "json", ct = 24, cv = 0 },
            req_1 = new
            {
                module = "QQConnectLogin.LoginServer",
                method = "QQLogin",
                param = new { code }
            }
        };

        long beforeLogin = LoginGeneration;
        using (var doc = await PostJsonAsync(body, ct, login: true))
        {
            if (!doc.RootElement.TryGetProperty("req_1", out var req1) ||
                !req1.TryGetProperty("code", out var codeEl) ||
                codeEl.GetInt32() != 0)
            {
                return false;
            }
            lock (_renewLock)
            {
                if (beforeLogin != LoginGeneration || ct.IsCancellationRequested) return false;
                req1.TryGetProperty("data", out var data);
                long id = GetLong(data, "musicid");
                _uin = id > 0 ? id.ToString() : uin;
                _loginType = 2;
                SetMusicKey(GetString(data, "musickey"));
                if (HasCookie) _cookies.Add(new Cookie("uin", _uin, "/", ".qq.com"));
                SessionChanged();
                _renewal = ReadRenewal(data);
            }
        }
        return HasAccountIdentity();
    }

    // ---------- 微信扫码登录 QQ 音乐 ----------

    private const string WxAppId = "wx48db31d50e334801";
    private string? _wxUuid;

    /// <summary>获取 QQ 音乐官方微信扫码登录二维码 PNG。</summary>
    public Task<byte[]?> CreateWeChatLoginQrAsync(CancellationToken ct = default) => StartQrAsync(true, ct);

    private async Task<byte[]?> CreateWeChatQrCoreAsync(CancellationToken ct)
    {
        _wxUuid = null;
        var pageUrl =
            $"https://open.weixin.qq.com/connect/qrconnect?appid={WxAppId}" +
            "&redirect_uri=https%3A%2F%2Fy.qq.com%2Fportal%2Fwx_redirect.html%3Flogin_type%3D2%26surl%3Dhttps%253A%252F%252Fy.qq.com%252F" +
            "&response_type=code&scope=snsapi_login&state=STATE";

        var html = await _http.GetStringAsync(pageUrl, ct);
        var uuid = Extract(html, @"/connect/qrcode/([0-9A-Za-z_-]+)");
        if (string.IsNullOrEmpty(uuid))
            return null;

        ct.ThrowIfCancellationRequested();
        _wxUuid = uuid;
        var qrUrl = $"https://open.weixin.qq.com/connect/qrcode/{uuid}";
        using var resp = await _http.GetAsync(qrUrl, ct);
        if (!resp.IsSuccessStatusCode)
            return null;

        var png = await resp.Content.ReadAsByteArrayAsync(ct);
        return png.Length > 0 ? png : null;
    }

    /// <summary>长轮询微信扫码状态；手机微信确认后自动换取 QQ 音乐登录态并落盘。</summary>
    public Task<QqQrState> PollWeChatQrLoginAsync(CancellationToken ct = default) => PollLoginAsync(true, ct);

    private async Task<QqQrState> PollWeChatQrCoreAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_wxUuid))
            return new QqQrState(QqQrStatus.Failed, "微信二维码未初始化，请点击刷新");

        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var url = $"https://lp.open.weixin.qq.com/connect/l/qrconnect?uuid={Uri.EscapeDataString(_wxUuid)}&_={ts}";

        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pollCts.CancelAfter(TimeSpan.FromSeconds(15));

        string text;
        try
        {
            text = await _http.GetStringAsync(url, pollCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new QqQrState(QqQrStatus.Waiting, "请使用手机微信扫码");
        }

        var errCode = Extract(text, @"wx_errcode=(\d+)");
        var wxCode = Extract(text, @"wx_code='([^']*)'");

        return errCode switch
        {
            "408" => new QqQrState(QqQrStatus.Waiting, "请使用手机微信扫码"),
            "404" => new QqQrState(QqQrStatus.Scanned, "已扫码，请在手机微信上确认登录"),
            "402" or "403" => new QqQrState(QqQrStatus.Expired, "微信二维码已过期"),
            "405" when !string.IsNullOrEmpty(wxCode) => await CompleteWeChatLoginAsync(wxCode, ct)
                ? new QqQrState(QqQrStatus.Success, "微信登录成功")
                : new QqQrState(QqQrStatus.Failed, "微信换取 QQ 音乐票据失败，请重试"),
            _ => new QqQrState(QqQrStatus.Waiting, "请使用手机微信扫码")
        };
    }

    private async Task<bool> CompleteWeChatLoginAsync(string wxCode, CancellationToken ct)
    {
        var body = new
        {
            comm = new
            {
                tmeAppID = "qqmusic",
                tmeLoginType = 1,
                ct = 11,
                cv = 14090008,
                v = 14090008,
                format = "json"
            },
            req_1 = new
            {
                module = "music.login.LoginServer",
                method = "Login",
                param = new
                {
                    code = wxCode,
                    strAppid = WxAppId,
                    musicid = 0,
                    musickey = string.Empty,
                    refresh_key = string.Empty,
                    loginMode = 1
                }
            }
        };

        long beforeLogin = LoginGeneration;
        using var doc = await PostJsonAsync(body, ct, login: true);
        if (!TryPath(doc.RootElement, out var req1, "req_1") || req1.ValueKind != JsonValueKind.Object ||
            !req1.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.Number ||
            !code.TryGetInt32(out var status) || status != 0) return false;

        lock (_renewLock)
        {
            if (beforeLogin != LoginGeneration || ct.IsCancellationRequested) return false;
            SessionChanged();
            if (req1.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                var musicKey = GetString(data, "musickey");
                var musicId = GetLong(data, "musicid");
                var openId = GetString(data, "openid");
                var unionId = GetString(data, "unionid");
                var nick = GetString(data, "nick");
                var head = GetString(data, "headimgurl");

                if (!string.IsNullOrEmpty(musicKey))
                {
                    try
                    {
                        _cookies.Add(new Cookie("qm_keyst", musicKey, "/", ".qq.com"));
                        _cookies.Add(new Cookie("qqmusic_key", musicKey, "/", ".qq.com"));
                    }
                    catch { }
                }
                if (musicId > 0)
                {
                    _uin = musicId.ToString();
                    try
                    {
                        _cookies.Add(new Cookie("wxuin", _uin, "/", ".qq.com"));
                        _cookies.Add(new Cookie("uin", _uin, "/", ".qq.com"));
                    }
                    catch { }
                }
                if (!string.IsNullOrEmpty(openId))
                {
                    try { _cookies.Add(new Cookie("wxopenid", openId, "/", ".qq.com")); } catch { }
                }
                if (!string.IsNullOrEmpty(unionId))
                {
                    try { _cookies.Add(new Cookie("wxunionid", unionId, "/", ".qq.com")); } catch { }
                }
                if (!string.IsNullOrEmpty(nick)) _nickname = nick;
                if (!string.IsNullOrEmpty(head)) _avatarUrl = NormalizeImageUrl(head);
            }

            _loginType = 1;
            _renewal = ReadRenewal(data);
        }
        return HasAccountIdentity();
    }

    /// <summary>把内存里的音乐站 Cookie 序列化落盘，下次启动直接复用。</summary>
    private void PersistCookies(bool saveRenewal = true)
    {
        if (_sessionDirectory == null) return;
        var parts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in new[] { "https://u.y.qq.com", "https://y.qq.com" })
        {
            CookieCollection jar;
            try { jar = _cookies.GetCookies(new Uri(host)); }
            catch { continue; }

            foreach (Cookie c in jar)
            {
                if (c.Name.Equals("p_skey", StringComparison.OrdinalIgnoreCase) || c.Name.Equals("skey", StringComparison.OrdinalIgnoreCase)) continue;
                if (c.Name is "refresh_key" or "refresh_token" or "psrf_qqrefresh_token") continue;
                if (string.IsNullOrEmpty(c.Value) || !seen.Add(c.Name))
                    continue;
                parts.Add($"{c.Name}={c.Value}");
            }
        }

        if (parts.Count == 0)
            return;

        try
        {
            LoginFile.Save(CookiePath, string.Join("; ", parts));
            if (saveRenewal) SaveRenewal();
        }
        catch { }
    }

    private string? ReadCookie(string name, string uri)
    {
        try
        {
            var jar = _cookies.GetCookies(new Uri(uri));
            return jar[name]?.Value;
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeUin(string? uin)
    {
        var s = (uin ?? string.Empty).Trim();
        if (s.StartsWith("o", StringComparison.OrdinalIgnoreCase))
            s = s[1..];
        return s.Length == 0 ? "0" : s.TrimStart('0') is { Length: > 0 } t ? t : "0";
    }

    /// <summary>QQ 的 hash33：ptqrtoken 用 seed 0，g_tk 用 seed 5381。</summary>
    private static string Hash33(string s, int seed = 0)
    {
        int e = seed;
        foreach (var ch in s)
            e += (e << 5) + ch;
        return (e & 0x7fffffff).ToString();
    }

    private static string Extract(string text, string pattern)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text, pattern);
        return m.Success ? m.Groups[1].Value : string.Empty;
    }

    // ---------- 搜索 ----------

    public async Task<List<TrackItem>> SearchSongsAsync(string keyword, int limit = 40, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(keyword))
            return [];

        var result = new List<TrackItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // 1. 使用 QQ 音乐稳定可用的 smartbox_new 接口检索精准匹配的歌曲与歌手
        var sbUrl = $"https://c.y.qq.com/splcloud/fcgi-bin/smartbox_new.fcg?key={Uri.EscapeDataString(keyword.Trim())}&format=json";
        using var sbReq = new HttpRequestMessage(HttpMethod.Get, sbUrl);
        sbReq.Headers.Referrer = new Uri("https://y.qq.com/");
        using var sbResp = await SendSessionAsync(sbReq, ct);
        sbResp.EnsureSuccessStatusCode();
        var sbJson = await sbResp.Content.ReadAsStringAsync(ct);

        var songMids = new List<string>();
        var fallbackSongs = new List<(string Mid, string Name, string Singer)>();
        string? topSingerMid = null;

        using (var doc = JsonDocument.Parse(sbJson))
        {
            var root = doc.RootElement;
            foreach (var s in Children(root, "data", "song", "itemlist"))
            {
                var mid = GetString(s, "mid");
                if (string.IsNullOrEmpty(mid)) continue;
                songMids.Add(mid);
                fallbackSongs.Add((mid, GetString(s, "name"), GetString(s, "singer")));
            }

            foreach (var sg in Children(root, "data", "singer", "itemlist"))
            {
                var mid = GetString(sg, "mid");
                if (!string.IsNullOrEmpty(mid))
                {
                    topSingerMid = mid;
                    break;
                }
            }
        }

        // 2. 单次批量 musicu 请求补全命中歌曲的完整封面、专辑、时长与 VIP 标识
        if (songMids.Count > 0)
        {
            try
            {
                var batch = new Dictionary<string, object?>
                {
                    ["comm"] = new Dictionary<string, object?> { ["ct"] = 11, ["cv"] = 14090008, ["format"] = "json" }
                };
                for (int i = 0; i < songMids.Count; i++)
                {
                    batch[$"req_{i}"] = new Dictionary<string, object?>
                    {
                        ["module"] = "music.pf_song_detail_svr",
                        ["method"] = "get_song_detail_yqq",
                        ["param"] = new Dictionary<string, object?> { ["song_mid"] = songMids[i], ["song_id"] = 0 }
                    };
                }

                using var detailDoc = await PostJsonAsync(batch, ct);
                for (int i = 0; i < songMids.Count; i++)
                {
                    if (TryPath(detailDoc.RootElement, out var ti, $"req_{i}", "data", "track_info"))
                    {
                        var mapped = MapSong(ti);
                        if (mapped != null && seen.Add(mapped.ExternalId))
                            result.Add(mapped);
                    }
                }
            }
            catch { }

            // 兜底：若批量补全失败，保留 smartbox 原始条目
            foreach (var fb in fallbackSongs)
            {
                if (!seen.Add(fb.Mid)) continue;
                result.Add(new TrackItem
                {
                    Id = -Math.Abs(StableHash(fb.Mid)),
                    Source = MusicSource.QQ,
                    ExternalId = fb.Mid,
                    Name = fb.Name,
                    Artists = fb.Singer,
                    PrimaryArtistName = fb.Singer
                });
            }
        }

        // 3. 若命中歌手（如搜"周杰伦"），顺带拉取该歌手热门曲补充列表
        if (!string.IsNullOrEmpty(topSingerMid) && result.Count < limit)
        {
            var artistInfo = await GetArtistInfoAsync(topSingerMid, Math.Min(35, limit), ct);
            if (artistInfo != null)
            {
                foreach (var t in artistInfo.HotSongs)
                {
                    if (seen.Add(t.ExternalId))
                    {
                        result.Add(t);
                        if (result.Count >= limit) break;
                    }
                }
            }
        }

        return result;
    }

    /// <summary>搜索页配套的相关艺人列表（用于展示类似 Apple Music 的「艺人」直达卡片）。</summary>
    public async Task<List<ArtistSuggestion>> SearchArtistsAsync(string keyword, IReadOnlyList<TrackItem>? fallbackTracks = null, int limit = 6, CancellationToken ct = default)
    {
        var list = new List<ArtistSuggestion>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(keyword))
            return list;

        try
        {
            var sbUrl = $"https://c.y.qq.com/splcloud/fcgi-bin/smartbox_new.fcg?key={Uri.EscapeDataString(keyword.Trim())}&format=json";
            using var req = new HttpRequestMessage(HttpMethod.Get, sbUrl);
            req.Headers.Referrer = new Uri("https://y.qq.com/");
            using var resp = await SendSessionAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                foreach (var sg in Children(doc.RootElement, "data", "singer", "itemlist"))
                {
                    var mid = GetString(sg, "mid");
                    var name = GetString(sg, "name");
                    if (string.IsNullOrEmpty(mid) || string.IsNullOrEmpty(name) || !seen.Add(mid))
                        continue;
                    var pic = NormalizeImageUrl(GetString(sg, "pic"));
                    if (string.IsNullOrEmpty(pic))
                        pic = $"https://y.gtimg.cn/music/photo_new/T001R300x300M000{mid}.jpg";
                    list.Add(new ArtistSuggestion
                    {
                        Source = MusicSource.QQ,
                        ExternalId = mid,
                        Name = name,
                        AvatarUrl = pic
                    });
                    if (list.Count >= limit)
                        return list;
                }
            }
        }
        catch { }

        // 若搜索的是歌名（smartbox 未返回歌手条目），从命中歌曲里提取主唱艺人补齐
        if (fallbackTracks != null)
        {
            foreach (var t in fallbackTracks)
            {
                var mid = t.ExternalArtistId;
                var name = t.PrimaryArtistName;
                if (string.IsNullOrEmpty(mid) || string.IsNullOrEmpty(name) || !seen.Add(mid))
                    continue;
                list.Add(new ArtistSuggestion
                {
                    Source = MusicSource.QQ,
                    ExternalId = mid,
                    Name = name,
                    AvatarUrl = $"https://y.gtimg.cn/music/photo_new/T001R300x300M000{mid}.jpg"
                });
                if (list.Count >= limit)
                    break;
            }
        }

        return list;
    }

    internal async Task<long> ResolveSongNumberAsync(string songMid, long songId, CancellationToken ct)
    {
        if (songId is > 0 and <= uint.MaxValue && (string.IsNullOrEmpty(songMid) ||
            (StableHash(songMid) != songId && StableHash(songMid) != -songId)))
            return songId;
        if (string.IsNullOrWhiteSpace(songMid)) return 0;
        using var details = await PostPublicAsync("music.pf_song_detail_svr", "get_song_detail_yqq",
            new Dictionary<string, object?> { ["song_mid"] = songMid, ["song_id"] = 0 }, ct).ConfigureAwait(false);
        return TryPath(details.RootElement, out var info, "req_1", "data", "track_info") ? GetLong(info, "id") : 0;
    }

    // ---------- 歌词 ----------

    /// <summary>
    /// 优先使用带逐字时间的 QRC，同时解析翻译和音译。缺失或损坏时再请求逐行 LRC。
    /// </summary>
    public async Task<List<LyricLine>> GetLyricsAsync(string songMid, long songId = 0, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(songMid))
            return [];

        lock (_lyricCache)
            if (_lyricCache.TryGetValue(songMid, out var cached))
                return cached;

        try
        {
            // PlayLyricInfo needs the positive numeric song ID, including for translations.
            // Search suggestions and older queues may contain a synthetic hash instead of a QQ ID.
            long resolvedSongId = 0;
            try { resolvedSongId = await ResolveSongNumberAsync(songMid, songId, ct); }
            catch when (!ct.IsCancellationRequested) { }

            List<LyricLine> parsed = [];
            if (resolvedSongId > 0)
            {
                for (int timed = 1; timed >= 0 && parsed.Count == 0; timed--)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        using var doc = await PostWebPublicAsync("music.musichallSong.PlayLyricInfo", "GetPlayLyricInfo",
                            new { songMID = songMid, songID = resolvedSongId, trans = 1, roma = 1, roma_t = 0,
                                qrc = timed, lrc_t = 0, trans_t = 0, type = 0 }, ct);
                        if (GetInt(doc.RootElement, "req_1", "code") != 0 ||
                            !TryPath(doc.RootElement, out var data, "req_1", "data")) continue;

                        string main = GetString(data, "lyric");
                        if (string.IsNullOrWhiteSpace(main)) main = GetString(data, "qrc");
                        if (main.Length == 0) continue;
                        string trans = GetString(data, "trans");
                        string roma = GetString(data, "roma");
                        parsed = await Task.Run(() => LrcParser.Parse(DecodeLyrics(main),
                            DecodeLyrics(trans), DecodeLyrics(roma)), ct);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        DiagnosticLogger.Warn("Lyrics", $"QQ qrc={timed} unavailable ({ex.GetType().Name})");
                    }
                }
            }

            if (parsed.Count == 0)
            {
                var url = $"https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid={Uri.EscapeDataString(songMid)}&format=json&nobase64=0";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Referrer = new Uri("https://y.qq.com/");
                using var resp = await SendSessionAsync(req, ct);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                    parsed = LrcParser.Parse(DecodeBase64Lrc(GetString(doc.RootElement, "lyric")),
                        DecodeBase64Lrc(GetString(doc.RootElement, "trans")));
                }
            }

            if (parsed.Any(line => line.Words.Count > 0))
            {
                // Do not pin a transient fallback to line-only lyrics for the entire session.
                ct.ThrowIfCancellationRequested();
                lock (_lyricCache)
                {
                    TrimLyrics(11);
                    _lyricCache[songMid] = parsed;
                }
            }
            return parsed;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            DiagnosticLogger.Warn("Lyrics", $"QQ lyrics unavailable ({ex.GetType().Name})");
            return [];
        }
    }

    private static string DecodeLyrics(string value)
    {
        value = value.Trim().TrimStart('\uFEFF');
        if (value.Length == 0) return string.Empty;
        if (value[0] is '[' or '<') return value;
        if (!value.All(Uri.IsHexDigit)) return DecodeBase64Lrc(value);
        try { return QrcDecoder.Decode(value); }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or IOException)
        {
            // A bad auxiliary stream must not discard a good main lyric.
            return string.Empty;
        }
    }

    private static string DecodeBase64Lrc(string b64)
    {
        if (string.IsNullOrWhiteSpace(b64))
            return string.Empty;
        try
        {
            var bytes = Convert.FromBase64String(b64);
            var raw = Encoding.UTF8.GetString(bytes);
            return WebUtility.HtmlDecode(raw);
        }
        catch
        {
            return string.Empty;
        }
    }

    // ---------- 播放直链 ----------

    /// <summary>
    /// 取 QQ 音乐播放直链。返回 (url, actualQuality, error)：url 为空时 error 是给用户看的原因。
    /// 关键：QQ 音乐 CDN 文件名必须使用真实的 file.media_mid（常与 songmid 不同），
    /// 并结合曲目各音质字节数过滤；无对应会员时自动向下无感降级到最高可播音质。
    /// </summary>
    public async Task<(string? Url, AudioQuality? ActualQuality, string? Error)> GetSongUrlAsync(string songMid, AudioQuality quality, string? mediaMidHint = null, CancellationToken ct = default)
    {
        var stream = await ResolveAudioAsync(songMid, quality, mediaMidHint, ct);
        return (stream.Url, stream.ActualQuality, stream.Error);
    }

    internal sealed record AudioStream(string? Url, AudioQuality? ActualQuality, string? Error, string? QualityNote = null);

    internal Task<AudioStream> ResolveAudioAsync(string songMid, AudioQuality quality, string? mediaMidHint,
        CancellationToken ct, bool recheck = false) =>
        ResolveWithLoginAsync(songMid, quality, mediaMidHint, ct, recheck, true);

    private async Task<AudioStream> ResolveWithLoginAsync(string songMid, AudioQuality quality, string? mediaMidHint,
        CancellationToken ct, bool recheck, bool allowRenew)
    {
        long login = LoginGeneration;
        if (string.IsNullOrEmpty(songMid))
            return new(null, null, "缺少 QQ 音乐歌曲标识");

        quality = quality.ForQqPreference();
        if (recheck) RefreshFileInfo(songMid);
        bool superVip = HasCookie && !NeedsLogin && IsSuperVip;
        var meta = await ResolveSongFileMetaAsync(songMid, mediaMidHint, ct, superVip ? quality : null);
        ct.ThrowIfCancellationRequested();
        string mm = !string.IsNullOrEmpty(meta?.MediaMid)
            ? meta.MediaMid
            : (!string.IsNullOrEmpty(mediaMidHint) ? mediaMidHint : songMid);

        // Some list responses omit size_new. Unknown availability still requires an authorized
        // provider response and a validated stream. An explicit zero means the file is absent.
        bool canMaster = superVip && meta?.SizeMaster != 0;
        bool canPremium = superVip && meta?.SizePremium != 0;
        bool canSurround = superVip && meta?.SizeSurround != 0;
        bool canFlac = meta?.SizeFlac != 0;
        bool can320 = meta == null || meta.Size320 > 0;
        bool can192Ogg = meta != null && meta.Size192Ogg > 0;
        bool can128 = meta == null || meta.Size128 > 0;

        var candidates = new List<string?>();
        void AddIf(bool cond, string? fn)
        {
            if (cond && !candidates.Contains(fn))
                candidates.Add(fn);
        }

        // The two-channel enhanced mix and the multichannel mix are separate
        // recordings. Spatial audio is opt-in, never an automatic stereo fallback.
        switch (quality)
        {
            case AudioQuality.Master:
                AddIf(canMaster, $"AI00{mm}.flac");
                goto case AudioQuality.QqPremium;
            case AudioQuality.QqPremium:
                AddIf(canPremium, $"Q000{mm}.flac");
                goto case AudioQuality.Lossless;
            case AudioQuality.Spatial:
                AddIf(canSurround, $"Q001{mm}.flac");
                goto case AudioQuality.Lossless;
            case AudioQuality.Lossless:
                AddIf(canFlac, $"F000{mm}.flac");
                goto case AudioQuality.ExHigh;
            case AudioQuality.ExHigh:
            case AudioQuality.Higher:
                AddIf(can320, $"M800{mm}.mp3");
                AddIf(can192Ogg, $"O600{mm}.ogg");
                goto default;
            default:
                AddIf(can128, $"M500{mm}.mp3");
                AddIf(true, $"C400{mm}.m4a");
                AddIf(true, null);
                break;
        }

        string? note = quality switch
        {
            AudioQuality.Master or AudioQuality.QqPremium or AudioQuality.Spatial when !HasCookie || NeedsLogin => "请先登录 QQ 音乐",
            AudioQuality.Master or AudioQuality.QqPremium or AudioQuality.Spatial when !superVip => "当前未确认超级会员权益",
            AudioQuality.Master when !canMaster && !canPremium => "本曲未提供臻品母带或臻品音质",
            AudioQuality.Master when !canMaster => "本曲未提供臻品母带",
            AudioQuality.QqPremium when !canPremium => "本曲未提供臻品音质",
            AudioQuality.Spatial when !canSurround => "本曲未提供臻品全景声",
            _ => null
        };
        async Task<AudioStream?> CheckAsync(string? fileName, string? url, int code)
        {
            ct.ThrowIfCancellationRequested();
            var requested = fileName == null ? (AudioQuality?)null : InferQualityFromUrl(fileName);
            bool target = requested is AudioQuality.Master or AudioQuality.QqPremium or AudioQuality.Spatial;
            if (string.IsNullOrEmpty(url))
            {
                if (target) note = code switch
                {
                    NetworkUnavailable => "连接 QQ 音乐超时或失败",
                    104003 => "QQ 未授权本次音质请求（104003）",
                    _ => "QQ 未返回首选音质的播放地址"
                };
                return null;
            }

            var actual = InferQualityFromUrl(url);
            if (target && actual != requested)
            {
                note = "QQ 返回的音质与请求不同";
                return null;
            }
            if (actual is AudioQuality.Master or AudioQuality.HiRes or AudioQuality.QqPremium or AudioQuality.Spatial)
            {
                // Generic replies must not silently select a different premium mix.
                if (actual == AudioQuality.Spatial && quality != AudioQuality.Spatial ||
                    actual == AudioQuality.Master && quality != AudioQuality.Master ||
                    actual == AudioQuality.QqPremium && quality is not (AudioQuality.Master or AudioQuality.QqPremium))
                    return null;
                if (await CheckFlacStreamAsync(url, actual, ct) is { } reason)
                {
                    if (target) note = reason;
                    return null;
                }
            }
            return new(url, actual, null, actual == quality ? null : note);
        }

        int lastResult = 0;
        SongAccessIssue? issue = null;
        void Observe(SongAccessIssue next) => issue = SongAccessIssue.Prefer(issue, next);
        bool rejected = false;
        if (HasCookie)
        {
            foreach (var fileName in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var (url, result) = await RequestVkeyAsync(songMid, fileName, useWebFallback: false, ct, onIssue: Observe);
                if (await CheckAsync(fileName, url, result) is { } stream) return stream;
                lastResult = result;
                if (LoginRejected(result)) { rejected = true; break; }
                if (result == -1314) break;
            }
        }

        foreach (var webFile in new string?[] { null, $"M800{mm}.mp3", $"M500{mm}.mp3", $"C400{mm}.m4a" })
        {
            ct.ThrowIfCancellationRequested();
            if (rejected) break;
            var (webUrl, webResult) = await RequestVkeyAsync(songMid, webFile, useWebFallback: true, ct, onIssue: Observe);
            if (await CheckAsync(webFile, webUrl, webResult) is { } stream) return stream;
            if (LoginRejected(webResult)) { rejected = true; break; }
            if (lastResult == 0) lastResult = webResult;
        }

        if (!HasCookie)
            return new(null, null, "QQ 音乐该曲需要登录 QQ 音乐账号（或绿钻 VIP）才能播放");

        if (login != LoginGeneration) return new(null, null, "QQ 音乐账号已切换，请重新播放");
        if (lastResult == 104003 || rejected)
        {
            await CheckPlaybackLoginAsync(ct);
            if (allowRenew && login == LoginGeneration && (NeedsLogin || rejected) &&
                await TryRefreshSessionAsync(true, ct) && login == LoginGeneration)
                return await ResolveWithLoginAsync(songMid, quality, mediaMidHint, ct, recheck, false);
            if (NeedsLogin) return new(null, null, "QQ 音乐登录已失效，请在设置中点击「重新扫码」");
        }

        if (issue is { Priority: >= 4 }) return new(null, null, issue.Detail);
        return new(null, null, lastResult switch
        {
            NetworkUnavailable => "连接 QQ 音乐超时或失败，请检查网络或代理后重试",
            104003 when HasCookie && !IsVip => "QQ 未授权完整播放（104003），请检查歌曲权限和账号状态",
            104003 => "QQ 音乐未提供这首歌的完整音源（104003），请检查曲目权限",
            -1314 => "QQ 音乐提示版权受限，无法播放",
            _ => issue?.Detail ?? "QQ 音乐未返回可播放地址，平台未说明原因"
        });
    }

    private static AudioQuality InferQualityFromUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)) url = Path.GetFileName(uri.AbsolutePath);
        if (url.StartsWith("AI00", StringComparison.OrdinalIgnoreCase)) return AudioQuality.Master;
        if (url.StartsWith("Q000", StringComparison.OrdinalIgnoreCase)) return AudioQuality.QqPremium;
        if (url.StartsWith("Q001", StringComparison.OrdinalIgnoreCase)) return AudioQuality.Spatial;
        if (url.StartsWith("RS01", StringComparison.OrdinalIgnoreCase)) return AudioQuality.HiRes;
        if (url.StartsWith("F000", StringComparison.OrdinalIgnoreCase) || url.Contains(".flac", StringComparison.OrdinalIgnoreCase)) return AudioQuality.Lossless;
        if (url.StartsWith("M800", StringComparison.OrdinalIgnoreCase) || url.StartsWith("O600", StringComparison.OrdinalIgnoreCase)) return AudioQuality.ExHigh;
        return AudioQuality.Standard;
    }

    internal void TrimLyrics(int keep)
    {
        lock (_lyricCache)
        {
            if (keep <= 0) _lyricCache.Clear();
            else while (_lyricCache.Count > keep) _lyricCache.Remove(_lyricCache.Keys.First());
        }
    }

    internal bool? HasFileTier(string mid, AudioQuality quality)
    {
        lock (_fileMetaLock)
        {
            if (string.IsNullOrEmpty(mid) || !_songFileMetaCache.TryGetValue(mid, out var meta)) return null;
            return quality switch
            {
                AudioQuality.Master when meta.SizeMaster >= 0 => meta.SizeMaster > 0,
                AudioQuality.QqPremium when meta.SizePremium >= 0 => meta.SizePremium > 0,
                AudioQuality.Spatial when meta.SizeSurround >= 0 => meta.SizeSurround > 0,
                AudioQuality.Lossless when meta.SizeFlac >= 0 => meta.SizeFlac > 0,
                AudioQuality.ExHigh => meta.Size320 > 0 || meta.Size192Ogg > 0,
                AudioQuality.Standard when meta.Size128 > 0 => true,
                _ => null
            };
        }
    }

    private void RefreshFileInfo(string songMid)
    {
        lock (_fileMetaLock) _songFileMetaCache.Remove(songMid);
    }

    private SongFileMeta CacheSongFileMeta(string songMid, SongFileMeta meta)
    {
        if (string.IsNullOrEmpty(songMid) || string.IsNullOrEmpty(meta.MediaMid))
            return meta;
        lock (_fileMetaLock)
        {
            if (_songFileMetaCache.Count > 500)
                _songFileMetaCache.Clear();
            if (_songFileMetaCache.TryGetValue(songMid, out var known) && meta.MediaMid == known.MediaMid)
                meta = meta with
                {
                    SizeMaster = meta.SizeMaster < 0 ? known.SizeMaster : meta.SizeMaster,
                    SizePremium = meta.SizePremium < 0 ? known.SizePremium : meta.SizePremium,
                    SizeSurround = meta.SizeSurround < 0 ? known.SizeSurround : meta.SizeSurround,
                    SizeFlac = meta.SizeFlac < 0 ? known.SizeFlac : meta.SizeFlac
                };
            _songFileMetaCache[songMid] = meta;
            return meta;
        }
    }

    private async Task<SongFileMeta?> ResolveSongFileMetaAsync(string songMid, string? mediaMidHint, CancellationToken ct, AudioQuality? requested = null)
    {
        SongFileMeta? cached;
        lock (_fileMetaLock)
        {
            if (_songFileMetaCache.TryGetValue(songMid, out cached))
            {
                bool incomplete = requested switch
                {
                    AudioQuality.Master => cached.SizeMaster < 0 || (cached.SizeMaster == 0 && cached.SizePremium < 0),
                    AudioQuality.QqPremium => cached.SizePremium < 0,
                    AudioQuality.Spatial => cached.SizeSurround < 0,
                    _ => false
                };
                if (!incomplete) return cached;
                mediaMidHint = cached.MediaMid;
            }
        }

        try
        {
            using var doc = await PostPublicAsync("music.pf_song_detail_svr", "get_song_detail_yqq",
                new Dictionary<string, object?> { ["song_mid"] = songMid, ["song_id"] = 0 }, ct);

            if (TryPath(doc.RootElement, out var ti, "req_1", "data", "track_info") &&
                ti.TryGetProperty("file", out var fileEl) && fileEl.ValueKind == JsonValueKind.Object)
            {
                var mm = GetString(fileEl, "media_mid");
                if (string.IsNullOrEmpty(mm))
                    mm = GetString(fileEl, "strMediaMid");
                if (string.IsNullOrEmpty(mm))
                    mm = !string.IsNullOrEmpty(mediaMidHint) ? mediaMidHint : songMid;

                ct.ThrowIfCancellationRequested();
                return CacheSongFileMeta(songMid, ParseSongFileMeta(fileEl, mm));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            // The list may already have valid partial metadata even if detail lookup fails.
        }
        if (cached != null) return cached;
        return !string.IsNullOrEmpty(mediaMidHint)
            ? new SongFileMeta(mediaMidHint, -1, -1, -1, 1, 1, 0, 1)
            : null;
    }

    private static SongFileMeta ParseSongFileMeta(JsonElement fileEl, string mediaMid)
    {
        static long ReadSize(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out long size) => size,
            JsonValueKind.String when long.TryParse(value.GetString(), out long size) => size,
            _ => -1
        };

        fileEl.TryGetProperty("size_new", out var sizes);
        long Size(int slot) => sizes.ValueKind == JsonValueKind.Array && sizes.GetArrayLength() > slot
            ? ReadSize(sizes[slot]) : -1;
        return new SongFileMeta(
            mediaMid,
            Size(0), // AI00, master
            Size(1), // Q000, enhanced stereo
            Size(2), // Q001, surround
            fileEl.TryGetProperty("size_flac", out var flac) ? ReadSize(flac) : -1,
            GetLong(fileEl, "size_320mp3"),
            GetLong(fileEl, "size_192ogg"),
            GetLong(fileEl, "size_128mp3"));
    }

    // A playback URL can still return 404, and some QQ nodes use audio/x-ogg for real FLAC.
    private async Task<string?> CheckFlacStreamAsync(string url, AudioQuality tier, CancellationToken ct)
    {
        string invalid = tier switch
        {
            AudioQuality.QqPremium => "臻品音质未通过双声道音源校验",
            AudioQuality.Spatial => "臻品全景声未通过多声道音源校验",
            _ => "音频文件未通过高解析度校验"
        };
        if (!QqMediaCheck.TryMediaUri(url, out var address)) return "无法确认音源地址";
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Referrer = new Uri("https://y.qq.com/");
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 41);
            using var response = await MediaTransport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, probe.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return "QQ 当前音源文件不可用（404）";
            if (!response.IsSuccessStatusCode) return $"QQ 音源请求失败（{(int)response.StatusCode}）";
            await using var stream = await response.Content.ReadAsStreamAsync(probe.Token);
            var header = new byte[42];
            await stream.ReadExactlyAsync(header, probe.Token);
            // 首个元数据块必须是 34 字节的 STREAMINFO。
            if (!header.AsSpan(0, 4).SequenceEqual("fLaC"u8) || (header[4] & 127) != 0 ||
                header[5] != 0 || header[6] != 0 || header[7] != 34) return invalid;
            int sampleRate = (header[18] << 12) | (header[19] << 4) | (header[20] >> 4);
            int bitDepth = (((header[20] & 1) << 4) | (header[21] >> 4)) + 1;
            int channels = ((header[20] >> 1) & 7) + 1;
            if (sampleRate is <= 0 or > 655350 || bitDepth is < 4 or > 32) return invalid;
            bool valid = tier switch
            {
                AudioQuality.QqPremium => channels == 2,
                AudioQuality.Spatial => channels is 6 or 8,
                _ => bitDepth >= 24 || sampleRate > 48000
            };
            return valid ? null : invalid;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "音源校验超时"; }
        catch (EndOfStreamException) { return "音频文件头不完整"; }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return "连接 QQ 音源失败";
        }
    }

    private const int NetworkUnavailable = int.MinValue;
    private async Task<(string? Url, int Result)> RequestVkeyAsync(string songMid, string? fileName, bool useWebFallback, CancellationToken ct, bool strict = false,
        Action<JsonElement>? observeValidated = null, Action<SongAccessIssue>? onIssue = null)
    {
        try
        {
            var session = Snapshot();
            var param = new Dictionary<string, object?>
            {
                ["guid"] = "10000",
                ["songmid"] = new[] { songMid },
                ["songtype"] = new[] { 0 },
                ["uin"] = session.Key.Length > 0 ? session.Uin : "0",
                ["loginflag"] = 1,
                ["platform"] = "20"
            };
            if (!string.IsNullOrEmpty(fileName))
                param["filename"] = new[] { fileName };

            JsonDocument doc;
            if (useWebFallback)
            {
                var webPayload = new Dictionary<string, object?>
                {
                    ["comm"] = new Dictionary<string, object?>
                    {
                        ["uin"] = session.Key.Length > 0 ? session.Uin : "0",
                        ["format"] = "json",
                        ["ct"] = 24,
                        ["cv"] = 0
                    },
                    ["req_1"] = new Dictionary<string, object?>
                    {
                        ["module"] = "vkey.GetVkeyServer",
                        ["method"] = "CgiGetVkey",
                        ["param"] = param
                    }
                };
                doc = await PostJsonAsync(webPayload, ct, session);
            }
            else
            {
                // 使用安卓登录信封（带 authst / tmeAppID / tmeLoginType），确保服务端正确识别已购数字专辑与会员权益
                doc = await PostAndroidAsync("vkey.GetVkeyServer", "CgiGetVkey", param, ct, session);
            }

            using (doc)
            {
                var root = doc.RootElement;

                int loginCode = GetInt(root, "code");
            if (LoginRejected(loginCode)) return (null, loginCode);
            loginCode = GetInt(root, "req_1", "code");
            if (LoginRejected(loginCode)) return (null, loginCode);
            if (!root.TryGetProperty("req_1", out var req) ||
                    !req.TryGetProperty("data", out var data))
                    return (null, root.TryGetProperty("code", out var rc) ? rc.GetInt32() : 0);

                // Accept only an explicit success for this exact song during the access check.
                static bool Success(JsonElement value) => value.TryGetProperty("code", out var code) &&
                    code.TryGetInt32(out var n) && n == 0;
                if (strict && (!Success(root) || !Success(req)))
                    return (null, 0);
                int result = 0;
                if (data.TryGetProperty("midurlinfo", out var infos) && infos.ValueKind == JsonValueKind.Array)
                {
                    if (strict && infos.GetArrayLength() != 1) return (null, 0);
                    foreach (var info in infos.EnumerateArray())
                    {
                        if (strict && (!info.TryGetProperty("result", out var status) || !status.TryGetInt32(out _) ||
                            GetString(info, "songmid") != songMid))
                            return (null, 0);
                        if (info.TryGetProperty("result", out var r) && r.TryGetInt32(out var rv))
                            result = rv;

                        if (onIssue != null && (result != 0 || string.IsNullOrEmpty(GetString(info, "purl"))) &&
                        SongAccessIssue.Qq(info, songMid) is { } issue) onIssue(issue);
                    if (strict && result != 0) return (null, result);
                    if (strict) observeValidated?.Invoke(info);
                        var purl = GetString(info, "purl");
                        if (string.IsNullOrEmpty(purl))
                            continue;

                        if (purl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            purl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            return (QqMediaCheck.TryMediaUri(purl, out var address) ? address.AbsoluteUri : null, result);
                        }

                        var sip = string.Empty;
                        if (data.TryGetProperty("sip", out var sips) && sips.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var s in sips.EnumerateArray())
                            {
                                var v = s.GetString();
                                if (string.IsNullOrEmpty(v))
                                    continue;
                                if (string.IsNullOrEmpty(sip))
                                    sip = v;
                                if (v.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                                {
                                    sip = v;
                                    break;
                                }
                            }
                        }
                        if (string.IsNullOrEmpty(sip))
                            sip = "https://dl.stream.qqmusic.qq.com/";

                        return (QqMediaCheck.TryMediaUri(sip + purl, out var combined) ? combined.AbsoluteUri : null, result);
                    }
                }

                return (null, result);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return (null, NetworkUnavailable);
        }
        catch
        {
            return (null, 0);
        }
    }

    /// <summary>
    /// 使用 QQ 音乐专用 HttpClient（仅带 y.qq.com Referer，不发送 Cookie）下载音频到临时文件，
    /// 避免走网易云 HttpClient（带 music.163.com Referer）被 QQ 音乐 CDN 403 拦截。
    /// </summary>
    public async Task<string?> DownloadAudioToTempFileAsync(string url, long songId, CancellationToken ct = default)
    {
        try
        {
            string ext = ".mp3";
            if (url.Contains(".flac", StringComparison.OrdinalIgnoreCase)) ext = ".flac";
            else if (url.Contains(".ogg", StringComparison.OrdinalIgnoreCase)) ext = ".ogg";
            else if (url.Contains(".m4a", StringComparison.OrdinalIgnoreCase)) ext = ".m4a";

            // 构造候选地址：HTTPS 原地址 + 备用 QQ CDN 节点，避免单节点 TLS/403 导致免费曲缓冲失败
            if (!QqMediaCheck.TryMediaUri(url, out var parsed)) return null;
            var urls = new List<string> { parsed.AbsoluteUri };
            if (!string.IsNullOrEmpty(parsed.PathAndQuery))
            {
                var mirror = "https://ws.stream.qqmusic.qq.com" + parsed.PathAndQuery;
                if (!urls.Contains(mirror, StringComparer.OrdinalIgnoreCase))
                    urls.Add(mirror);
            }

            foreach (var candidateUrl in urls)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, candidateUrl);
                    req.Headers.Referrer = new Uri("https://y.qq.com/");
                    using var resp = await MediaTransport.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (!resp.IsSuccessStatusCode)
                    {
                        DiagnosticLogger.Info("QQDownload", $"HTTP {(int)resp.StatusCode} for {candidateUrl.Split('?')[0]}");
                        continue;
                    }
                    var filePath = await PlaybackTempFiles.Shared.WriteAsync(resp.Content, ext, ct);
                    if (filePath != null) return filePath;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    DiagnosticLogger.Info("QQDownload", $"Attempt failed ({ex.Message}) for {candidateUrl.Split('?')[0]}");
                }
            }
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            DiagnosticLogger.Error("QQDownload", "DownloadAudioToTempFileAsync failed", ex);
            return null;
        }
    }

    // ---------- HTTP ----------

    // ---------- 我的歌单 / 收藏 ----------

    /// <summary>当前账号的加密 uin（部分接口要 enc_host_uin）；优先用接口返回的 EncryptedUin，再退回 Cookie/明文 uin。</summary>
    private string EncUin =>
        !string.IsNullOrEmpty(_encryptedUin) ? _encryptedUin :
        ReadCookie("qqmusic_uin", "https://u.y.qq.com")
        ?? ReadCookie("encrypt_uin", "https://u.y.qq.com")
        ?? ReadCookie("euin", "https://u.y.qq.com")
        ?? _uin;

    /// <summary>安卓身份信封：歌单/收藏/取直链类接口用这套 comm（微信登录时自动附带 openid）。</summary>
    private Dictionary<string, object?> AndroidEnvelope(string module, string method, object param, RequestSession session)
    {
        var comm = new Dictionary<string, object?>
        {
            ["ct"] = 11,
            ["cv"] = 14090008,
            ["v"] = 14090008,
            ["chid"] = "10003505",
            ["tmeAppID"] = "qqmusic",
            ["qq"] = session.Uin,
            ["uin"] = session.Uin,
            ["authst"] = session.Key,
            ["tmeLoginType"] = session.LoginType,
            ["format"] = "json"
        };
        var openId = session.OpenId;
        if (!string.IsNullOrEmpty(openId))
            comm["openid"] = openId;

        return new()
        {
            ["comm"] = comm,
            ["req_1"] = new Dictionary<string, object?>
            {
                ["module"] = module,
                ["method"] = method,
                ["param"] = param
            }
        };
    }

    private async Task<JsonDocument> PostAndroidAsync(string module, string method, object param, CancellationToken ct, RequestSession? session = null)
    {
        session ??= Snapshot();
        if (session.Key.Length == 0)
            throw new InvalidOperationException("QQ 音乐需要先扫码登录");

        return await PostJsonAsync(AndroidEnvelope(module, method, param, session), ct, session);
    }

    /// <summary>拉"我喜欢" + 自建歌单 + 收藏的他人歌单（只要列表，不含歌曲）。</summary>
    public async Task<List<PlaylistItem>> GetUserPlaylistsAsync(CancellationToken ct = default, bool requireComplete = false)
    {
        var generation = LoginGeneration;
        bool Current()
        {
            if (generation == LoginGeneration && !ct.IsCancellationRequested && HasCookie) return true;
            if (requireComplete) throw new OperationCanceledException();
            return false;
        }
        static bool Succeeded(JsonElement root) =>
            TryField(root, out var code, "req_1", "code") && code.TryGetInt32(out var value) && value == 0;
        if (!Current()) return [];
        var result = new List<PlaylistItem>();

        try
        {
            var session = Snapshot();
            using var doc = await PostAndroidAsync("music.musicasset.PlaylistBaseRead", "GetPlaylistByUin",
                new { uin = session.Uin }, ct, session);
            if (!Current()) return [];

            if (requireComplete && (!Succeeded(doc.RootElement) ||
                !TryField(doc.RootElement, out var owned, "req_1", "data", "v_playlist") || owned.ValueKind != JsonValueKind.Array))
                throw new InvalidDataException("无法核对 QQ 音乐自建歌单");
            foreach (var p in Children(doc.RootElement, "req_1", "data", "v_playlist"))
            {
                // 歌单条目里带账号昵称，业务卡拿不到时可以用它兜底
                if (string.IsNullOrEmpty(_nickname))
                {
                    var nick = GetString(p, "nick");
                    if (!string.IsNullOrEmpty(nick))
                    {
                        // 等待歌单期间可能已经换号，旧昵称不能写入新账号的资料文件。
                        lock (_renewLock)
                        {
                            if (!Current()) return [];
                            if (string.IsNullOrEmpty(_nickname))
                            {
                                _nickname = nick;
                                SaveCachedProfile();
                            }
                        }
                    }
                }

                int dirId = GetInt(p, "dirId");
                long tid = GetLong(p, "tid");
                var name = GetString(p, "dirName");
                if (dirId != 201 && string.IsNullOrEmpty(name))
                    continue;

                var cover = GetString(p, "bigpicUrl");
                if (string.IsNullOrEmpty(cover))
                    cover = GetString(p, "picUrl");

                result.Add(new PlaylistItem
                {
                    Source = MusicSource.QQ,
                    Id = dirId == 201 ? -1 : -Math.Abs(tid == 0 ? StableHash(name) : tid),
                    ExternalId = dirId == 201 ? "liked" : tid.ToString(),
                    ExternalKind = dirId,
                    Name = dirId == 201 ? "我喜欢的音乐" : name,
                    CoverUrl = NormalizeImageUrl(cover),
                    TrackCount = GetInt(p, "songNum"),
                    IsMine = true
                });
            }
        }
        catch when (!requireComplete)
        {
            // 自建歌单失败不影响收藏列表
        }

        if (!Current()) return [];
        try
        {
            var favSession = Snapshot();
            var seen = new HashSet<long>();
            for (int offset = 0; ; offset += 100)
            {
                using var doc = await PostAndroidAsync("music.musicasset.PlaylistFavRead", "CgiGetPlaylistFavInfo",
                    new { uin = favSession.EncryptedUin, offset, size = 100 }, ct, favSession);

                if (requireComplete && (!Succeeded(doc.RootElement) ||
                    !TryField(doc.RootElement, out var favorites, "req_1", "data", "v_list") || favorites.ValueKind != JsonValueKind.Array))
                    throw new InvalidDataException("无法核对 QQ 音乐收藏歌单");
                int received = 0;
                foreach (var p in Children(doc.RootElement, "req_1", "data", "v_list"))
                {
                    received++;
                    long tid = GetLong(p, "tid");
                    if (requireComplete && (tid == 0 || string.IsNullOrEmpty(GetString(p, "name")) || !seen.Add(tid)))
                        throw new InvalidDataException("收藏歌单分页异常");
                    var name = GetString(p, "name");
                    if (tid == 0 || string.IsNullOrEmpty(name))
                        continue;

                    var cover = GetString(p, "logo");
                    if (string.IsNullOrEmpty(cover))
                        cover = GetString(p, "albumPicUrl");

                    result.Add(new PlaylistItem
                    {
                        Source = MusicSource.QQ,
                        Id = -Math.Abs(tid),
                        ExternalId = tid.ToString(),
                        ExternalKind = GetInt(p, "dirType"),
                        Name = name,
                        CoverUrl = NormalizeImageUrl(cover),
                        TrackCount = GetInt(p, "songnum"),
                        CreatorName = GetString(p, "nickname"),
                        IsMine = false
                    });
                }
                if (!requireComplete || received < 100) break;
                if (!Current()) return [];
            }
        }
        catch when (!requireComplete)
        {
        }

        if (!Current()) return [];
        return result
            .GroupBy(p => p.Id)
            .Select(g => g.First())
            .OrderByDescending(p => string.Equals(p.ExternalId, "liked", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>取一个 QQ 歌单的歌曲；"我喜欢" 走 dirid=201 + disstid=0。</summary>
    public async Task<List<TrackItem>> GetPlaylistSongsAsync(string externalId, int dirId = 0, CancellationToken ct = default,
        bool requireComplete = false, long verifySongId = 0)
    {
        bool liked = string.Equals(externalId, "liked", StringComparison.OrdinalIgnoreCase);
        long disstid = liked ? 0 : long.TryParse(externalId, out var d) ? d : 0;
        var session = Snapshot();

        var param = new Dictionary<string, object?>
        {
            ["disstid"] = disstid,
            ["dirid"] = liked ? 201 : dirId,
            ["tag"] = true,
            ["song_begin"] = 0,
            ["song_num"] = PageSize,
            ["userinfo"] = true,
            ["orderlist"] = true,
            ["enc_host_uin"] = session.EncryptedUin
        };

        // 歌单是分页的：一页最多 100 首，一直翻到 total_song_num 为止，
        // 否则"我喜欢"永远只显示 100 首。
        var songs = new List<TrackItem>();
        int total = -1;
        int begin = 0;
        const int maxSongs = 4000;

        while (true)
        {
            param["song_begin"] = begin;

            using var doc = await PostAndroidAsync("music.srfDissInfo.DissInfo", "CgiGetDiss", param, ct, session);

            int code = GetInt(doc.RootElement, "req_1", "code");
            if (code != 0)
            {
                if (songs.Count > 0 && !requireComplete) break;
                throw new InvalidOperationException($"QQ 音乐歌单读取失败（code {code}）");
            }

            if (TryField(doc.RootElement, out var count, "req_1", "data", "total_song_num")
                && count.ValueKind == JsonValueKind.Number && count.TryGetInt32(out int reported))
            {
                if (requireComplete && total >= 0 && reported != total)
                    throw new InvalidOperationException("歌单读取期间发生了变化");
                total = reported;
            }
            bool hasPage = TryField(doc.RootElement, out var page, "req_1", "data", "songlist");
            if (requireComplete)
            {
                if (!TryField(doc.RootElement, out var status, "req_1", "code") || status.ValueKind != JsonValueKind.Number)
                    throw new InvalidOperationException("无法核对 QQ 音乐歌单状态");
                // Empty playlists can omit the array altogether.
                if (begin == 0 && total == 0 && (!hasPage || page.ValueKind == JsonValueKind.Null))
                    return songs;
                if (page.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("无法核对 QQ 音乐歌单内容");
            }
            if (page.ValueKind != JsonValueKind.Array || page.GetArrayLength() == 0) break;

            // QQ includes unavailable entries with just a numeric ID. They
            // occupy a page slot, even though the player cannot display them.
            foreach (var s in page.EnumerateArray())
            {
                var track = MapSong(s);
                if (track != null) songs.Add(track);
                else if (requireComplete && (GetLong(s, "id") <= 0 || -GetLong(s, "id") == verifySongId))
                    throw new InvalidOperationException("无法核对这首歌曲的状态");
            }

            int received = page.GetArrayLength();
            begin += received;
            if ((total >= 0 && begin >= total) || begin >= maxSongs) break;
            if (received < PageSize && total < 0) break;
        }

        if (requireComplete && verifySongId == 0 && (total < 0 || songs.Count != total))
            throw new InvalidOperationException("无法核对 QQ 音乐的完整顺序");
        if (requireComplete && (total >= 0 ? begin != total : begin >= maxSongs))
            throw new InvalidOperationException("歌单未读取完整，已暂停操作");
        return songs;
    }

    /// <summary>轻量取 QQ 歌单第一首歌曲封面（只拉 1 首，用于侧边栏自建歌单快速对齐首曲封面）。</summary>
    public async Task<string?> GetPlaylistFirstSongCoverAsync(string externalId, int dirId = 0, CancellationToken ct = default)
    {
        try
        {
            bool liked = string.Equals(externalId, "liked", StringComparison.OrdinalIgnoreCase);
            long disstid = liked ? 0 : long.TryParse(externalId, out var d) ? d : 0;
            var session = Snapshot();
            var param = new Dictionary<string, object?>
            {
                ["disstid"] = disstid,
                ["dirid"] = liked ? 201 : dirId,
                ["tag"] = false,
                ["song_begin"] = 0,
                ["song_num"] = 3,
                ["userinfo"] = false,
                ["orderlist"] = true,
                ["enc_host_uin"] = session.EncryptedUin
            };
            using var doc = await PostAndroidAsync("music.srfDissInfo.DissInfo", "CgiGetDiss", param, ct, session);
            if (GetInt(doc.RootElement, "req_1", "code") != 0)
                return null;

            foreach (var s in Children(doc.RootElement, "req_1", "data", "songlist"))
            {
                var track = MapSong(s);
                if (track != null && !string.IsNullOrEmpty(track.CoverUrl))
                    return track.CoverUrl;
            }
        }
        catch { }
        return null;
    }

    private const int PageSize = 100;

    private TrackItem? MapSong(JsonElement song)
    {
        var mid = GetString(song, "songmid");
        if (string.IsNullOrEmpty(mid))
            mid = GetString(song, "mid");
        if (string.IsNullOrEmpty(mid))
            return null;

        string mediaMid = string.Empty;
        if (song.TryGetProperty("file", out var fileEl) && fileEl.ValueKind == JsonValueKind.Object)
        {
            mediaMid = GetString(fileEl, "media_mid");
            if (string.IsNullOrEmpty(mediaMid))
                mediaMid = GetString(fileEl, "strMediaMid");

            if (!string.IsNullOrEmpty(mediaMid))
            {
                CacheSongFileMeta(mid, ParseSongFileMeta(fileEl, mediaMid));
            }
        }

        long songId = GetLong(song, "id");
        if (songId <= 0) songId = GetLong(song, "songid");
        var artists = new List<string>();
        var artistMids = new List<string>();
        if (song.TryGetProperty("singer", out var singers) && singers.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in singers.EnumerateArray())
            {
                var n = GetString(s, "name");
                if (string.IsNullOrEmpty(n))
                    continue;
                artists.Add(n);
                artistMids.Add(GetString(s, "mid"));
            }
        }

        var albumMid = string.Empty;
        var albumName = string.Empty;
        if (song.TryGetProperty("album", out var album) && album.ValueKind == JsonValueKind.Object)
        {
            albumMid = GetString(album, "mid");
            albumName = GetString(album, "name");
        }

        return new TrackItem
        {
            Id = songId > 0 ? -songId : -Math.Abs(StableHash(mid)),
            Source = MusicSource.QQ,
            ExternalId = mid,
            MediaMid = mediaMid,
            Name = GetString(song, "name"),
            Artists = string.Join(" / ", artists),
            PrimaryArtistName = artists.Count > 0 ? artists[0] : string.Empty,
            PrimaryArtistId = 0,
            ExternalArtistId = artistMids.Count > 0 ? artistMids[0] : string.Empty,
            ExternalAlbumId = albumMid,
            ArtistList = artists.Select((n, i) => new ArtistRef
            {
                Name = n,
                Id = 0,
                ExternalId = i < artistMids.Count ? artistMids[i] : string.Empty
            }).ToList(),
            Album = albumName,
            AlbumId = 0,
            CoverUrl = string.IsNullOrEmpty(albumMid)
                ? string.Empty
                : $"https://y.gtimg.cn/music/photo_new/T002R300x300M000{albumMid}.jpg",
            DurationMs = GetInt(song, "interval") * 1000L,
            Fee = IsVipSong(song) ? 1 : 0
        };
    }

    /// <summary>
    /// 判断 QQ 音乐曲目是否为 VIP / 付费播放曲目。
    /// musicu 多数接口返回 pay.pay_play，部分旧接口返回 pay.payplay；值为 1 表示需 VIP 才能播放。
    /// </summary>
    private static bool IsVipSong(JsonElement song)
    {
        if (!song.TryGetProperty("pay", out var pay) || pay.ValueKind != JsonValueKind.Object)
            return false;

        if (pay.TryGetProperty("pay_play", out var pp) && pp.TryGetInt32(out var payPlay))
            return payPlay == 1;

        if (pay.TryGetProperty("payplay", out var pp2) && pp2.TryGetInt32(out var payPlay2))
            return payPlay2 == 1;

        return false;
    }

    internal async Task<int> CreatePlaylistAsync(string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name) || !HasCookie) return 0;
        using var doc = await PostAndroidAsync("music.musicasset.PlaylistBaseWrite", "AddPlaylist",
            new { dirName = name.Trim() }, ct);
        if (!TryField(doc.RootElement, out var data, "req_1", "data") ||
            GetInt(data, "retCode") != 0 || !data.TryGetProperty("result", out var result) ||
            result.ValueKind != JsonValueKind.Object) return 0;
        int dir = GetInt(result, "dirId");
        return dir == 201 ? 0 : dir;
    }

    internal Task<bool> ChangePlaylistSongAsync(PlaylistItem playlist, TrackItem song, bool add, CancellationToken ct = default)
    {
        if (!playlist.IsMine || playlist.Source != MusicSource.QQ || song.Source != MusicSource.QQ ||
            playlist.ExternalKind <= 0 || playlist.ExternalKind == 201 ||
            !long.TryParse(playlist.ExternalId, out long tid) || tid <= 0 || song.Id >= 0)
            return Task.FromResult(false);

        return WriteSongAsync(playlist.ExternalKind, tid, -song.Id, 0, add, ct);
    }

    public Task<bool> SetSongLikedAsync(long songId, int songType, bool liked, CancellationToken ct = default) =>
        WriteSongAsync(201, 0, songId, songType, liked, ct);

    // This is the logged-in music client service. A successful HTTP status alone
    // says nothing about permission to edit a particular playlist.
    private async Task<bool> WriteSongAsync(int directory, long tid, long songId, int songType, bool add, CancellationToken ct)
    {
        if (songId <= 0 || !HasCookie) return false;
        var param = new
        {
            dirId = directory, tid, bFmtUtf8 = true,
            v_songInfo = new[] { new { songId, songType } }
        };
        try
        {
            using var doc = await PostAndroidAsync("music.musicasset.PlaylistDetailWrite",
                add ? "AddSonglist" : "DelSonglist", param, ct);
            return TryField(doc.RootElement, out var code, "req_1", "code") && code.TryGetInt32(out int status) &&
                status == 0 && (!TryField(doc.RootElement, out var result, "req_1", "data", "retCode") ||
                (result.TryGetInt32(out int ret) && ret == 0));
        }
        catch
        {
            return false;
        }
    }

    // ---------- 首页推荐 / 新歌 / 漫游 / 榜单（匿名即可用） ----------

    /// <summary>公开位信封：匿名也能调；已登录时自动带上票据，拿到的是个性化内容。</summary>
    private Dictionary<string, object?> PublicEnvelope(string module, string method, object param, RequestSession session)
    {
        var comm = new Dictionary<string, object?>
        {
            ["format"] = "json"
        };

        if (session.Key.Length > 0)
        {
            comm["ct"] = 11;
            comm["cv"] = 14090008;
            comm["v"] = 14090008;
            comm["chid"] = "10003505";
            comm["tmeAppID"] = "qqmusic";
            comm["qq"] = session.Uin;
            comm["uin"] = session.Uin;
            comm["authst"] = session.Key;
            comm["tmeLoginType"] = session.LoginType;
            var openId = session.OpenId;
            if (!string.IsNullOrEmpty(openId))
                comm["openid"] = openId;
        }
        else
        {
            comm["ct"] = 11;
            comm["cv"] = 0;
        }

        return new Dictionary<string, object?>
        {
            ["comm"] = comm,
            ["req_1"] = new Dictionary<string, object?>
            {
                ["module"] = module,
                ["method"] = method,
                ["param"] = param
            }
        };
    }

    private Task<JsonDocument> PostPublicAsync(string module, string method, object param, CancellationToken ct)
    {
        var session = Snapshot();
        return PostJsonAsync(PublicEnvelope(module, method, param, session), ct, session);
    }

    /// <summary>Web 公开信封（ct=24, cv=0）：部分 musichall 接口（如歌手专辑、专辑歌曲）在带安卓登录信封时会返回 104403，必须走 Web 公开信封。</summary>
    private Task<JsonDocument> PostWebPublicAsync(string module, string method, object param, CancellationToken ct)
    {
        var payload = new Dictionary<string, object?>
        {
            ["comm"] = new Dictionary<string, object?>
            {
                ["ct"] = 24,
                ["cv"] = 0,
                ["format"] = "json"
            },
            ["req_1"] = new Dictionary<string, object?>
            {
                ["module"] = module,
                ["method"] = method,
                ["param"] = param
            }
        };
        return PostJsonAsync(payload, ct);
    }

    /// <summary>首页"为你推荐"的歌单位（公开推荐，匿名可用，按天稳定、可翻页到 400 张）。</summary>
    public async Task<List<PlaylistItem>> GetRecommendPlaylistsAsync(int size = 14, int from = 0, CancellationToken ct = default)
    {
        var result = new List<PlaylistItem>();
        try
        {
            using var doc = await PostPublicAsync("music.playlist.PlaylistSquare", "GetRecommendFeed",
                new Dictionary<string, object?> { ["From"] = from, ["Size"] = size }, ct);

            if (GetInt(doc.RootElement, "req_1", "code") != 0)
                return result;

            foreach (var wrap in Children(doc.RootElement, "req_1", "data", "List"))
            {
                if (!wrap.TryGetProperty("Playlist", out var playlist) ||
                    !playlist.TryGetProperty("basic", out var basic))
                    continue;

                long tid = GetLong(basic, "tid");
                var title = GetString(basic, "title");
                if (tid == 0 || string.IsNullOrEmpty(title))
                    continue;

                var cover = GetString(basic, "cover", "big_url");
                if (string.IsNullOrEmpty(cover))
                    cover = GetString(basic, "cover", "default_url");

                result.Add(new PlaylistItem
                {
                    Source = MusicSource.QQ,
                    Id = -Math.Abs(tid),
                    ExternalId = tid.ToString(),
                    ExternalKind = 0,
                    Name = title,
                    CoverUrl = NormalizeImageUrl(cover),
                    TrackCount = GetInt(basic, "song_cnt"),
                    PlayCount = GetLong(basic, "play_cnt"),
                    CreatorName = GetString(basic, "creator", "nick")
                });
            }
        }
        catch
        {
            // 首页推荐失败就交给上层兜底，不弹错
        }

        return result;
    }

    /// <summary>新歌速递（type：5=最新 1=内地 2=欧美 3=日本 4=韩国 6=港台）。</summary>
    public async Task<List<TrackItem>> GetNewSongsAsync(int type = 5, CancellationToken ct = default)
    {
        var result = new List<TrackItem>();
        try
        {
            using var doc = await PostPublicAsync("newsong.NewSongServer", "get_new_song_info",
                new Dictionary<string, object?> { ["type"] = type }, ct);

            foreach (var song in Children(doc.RootElement, "req_1", "data", "songlist"))
            {
                var track = MapSong(song);
                if (track != null)
                    result.Add(track);
            }
        }
        catch
        {
        }

        return result;
    }

    /// <summary>私人雷达：匿名也能拿到一批歌曲（每页 10 首，可按 mid 去重后无限翻页）。</summary>
    public async Task<List<TrackItem>> GetRadarSongsAsync(int page = 1, IReadOnlyList<long>? seeds = null, CancellationToken ct = default)
    {
        var result = new List<TrackItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            var param = new Dictionary<string, object?>
            {
                ["Page"] = page,
                ["ReqType"] = 0,
                ["FavSongs"] = Array.Empty<long>(),
                ["EntranceSongs"] = seeds?.ToArray() ?? Array.Empty<long>()
            };

            using var doc = await PostPublicAsync("music.recommend.TrackRelationServer", "GetRadarSong", param, ct);

            if (GetInt(doc.RootElement, "req_1", "code") != 0)
                return result;

            foreach (var wrap in Children(doc.RootElement, "req_1", "data", "VecSongs"))
            {
                if (!wrap.TryGetProperty("Track", out var t))
                    continue;

                var track = MapSong(t);
                if (track == null || string.IsNullOrEmpty(track.ExternalId))
                    continue;

                if (seen.Add(track.ExternalId))
                    result.Add(track);
            }
        }
        catch
        {
        }

        return result;
    }

    /// <summary>QQ 每日 30 首（需要登录态；未登录返回空列表，由上层降级）。</summary>
    public async Task<List<TrackItem>> GetDailyRecommendAsync(CancellationToken ct = default)
    {
        var result = new List<TrackItem>();
        if (!HasCookie)
            return result;

        try
        {
            using var doc = await PostPublicAsync("music.srfDissInfo.aiDissInfo", "uniform_get_Dissinfo",
                new Dictionary<string, object?>
                {
                    ["dirid"] = 202,
                    ["optype"] = 3,
                    ["tag"] = 1,
                    ["userinfo"] = 0,
                    ["pic_dpi"] = 300
                }, ct);

            if (GetInt(doc.RootElement, "req_1", "code") != 0)
                return result;

            foreach (var song in Children(doc.RootElement, "req_1", "data", "songlist"))
            {
                var track = MapSong(song);
                if (track != null)
                    result.Add(track);
            }
        }
        catch
        {
        }

        return result;
    }

    /// <summary>排行榜歌曲。song[] 里没有 mid，必须用同下标的 songInfoList 来映射。</summary>
    public async Task<List<TrackItem>> GetChartSongsAsync(int topId, int offset = 0, int num = 50, CancellationToken ct = default)
    {
        var result = new List<TrackItem>();
        try
        {
            using var doc = await PostPublicAsync("musicToplist.ToplistInfoServer", "GetDetail",
                new Dictionary<string, object?> { ["topId"] = topId, ["offset"] = offset, ["num"] = num }, ct);

            if (GetInt(doc.RootElement, "req_1", "code") != 0)
                return result;

            foreach (var song in Children(doc.RootElement, "req_1", "data", "songInfoList"))
            {
                var track = MapSong(song);
                if (track != null)
                    result.Add(track);
            }
        }
        catch
        {
        }

        return result;
    }

    /// <summary>QQ 图床有时给 http，桌面端统一走 https，避免被混合内容拦截。</summary>
    private static string NormalizeImageUrl(string url)
        => string.IsNullOrEmpty(url)
            ? string.Empty
            : url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                ? "https://" + url[7..]
                : url;

    // ---------- 歌手 / 关注 / 听歌统计 ----------

    /// <summary>歌手主页主数据：名字、简介、粉丝数、热门 50 首（匿名可用）。</summary>
    public async Task<QqArtistInfo?> GetArtistInfoAsync(string singerMid, int hotSongCount = 50, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(singerMid))
            return null;

        try
        {
            var param = new Dictionary<string, object?>
            {
                ["sort"] = 5,
                ["singermid"] = singerMid,
                ["sin"] = 0,
                ["num"] = Math.Clamp(hotSongCount, 1, 60)
            };

            using var doc = await PostPublicAsync("music.web_singer_info_svr", "get_singer_detail_info", param, ct);
            if (!TryPath(doc.RootElement, out var data, "req_1", "data"))
                return null;

            var name = string.Empty;
            long fans = 0;
            long singerId = 0;
            var resolvedMid = singerMid;

            if (data.TryGetProperty("singer_info", out var info) && info.ValueKind == JsonValueKind.Object)
            {
                name = GetString(info, "name");
                fans = GetLong(info, "fans");
                singerId = GetLong(info, "id");
                var mid = GetString(info, "mid");
                if (!string.IsNullOrEmpty(mid))
                    resolvedMid = mid;
            }

            var brief = GetString(data, "singer_brief");
            var hotSongs = new List<TrackItem>();
            foreach (var song in Children(data, "songlist"))
            {
                var track = MapSong(song);
                if (track != null)
                    hotSongs.Add(track);
            }

            // 头像与"是否已关注"只在首页头接口里
            var avatar = string.Empty;
            bool followed = false;
            try
            {
                var headerParam = new Dictionary<string, object?> { ["SingerMid"] = resolvedMid };
                using var header = await PostPublicAsync("music.UnifiedHomepage.UnifiedHomepageSrv",
                    "GetHomepageHeader", headerParam, ct);

                if (TryPath(header.RootElement, out var info2, "req_1", "data", "Info"))
                {
                    avatar = GetString(info2, "BaseInfo", "Avatar");
                    followed = GetInt(info2, "IsFollowed") == 1;
                    if (fans == 0)
                        fans = GetLong(info2, "FansNum", "Num");
                }
            }
            catch
            {
                // 头像失败不影响主数据
            }

            if (string.IsNullOrEmpty(avatar) && !string.IsNullOrEmpty(resolvedMid))
                avatar = $"https://y.gtimg.cn/music/photo_new/T001R300x300M000{resolvedMid}.jpg";

            return new QqArtistInfo(
                resolvedMid,
                singerId,
                string.IsNullOrEmpty(name) ? resolvedMid : name,
                NormalizeImageUrl(avatar),
                brief,
                fans,
                GetInt(data, "total_song"),
                GetInt(data, "total_album"),
                followed,
                hotSongs);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>歌手专辑列表（匿名可用）。</summary>
    public async Task<List<AlbumItem>> GetArtistAlbumsAsync(string singerMid, int count = 12, CancellationToken ct = default)
    {
        var result = new List<AlbumItem>();
        if (string.IsNullOrEmpty(singerMid))
            return result;

        try
        {
            var param = new Dictionary<string, object?>
            {
                ["singerMid"] = singerMid,
                ["order"] = 0,
                ["begin"] = 0,
                ["num"] = Math.Clamp(count, 1, 100),
                ["songNumTag"] = 1,
                ["singerID"] = 0
            };

            using var doc = await PostWebPublicAsync("music.musichallAlbum.AlbumListServer", "GetAlbumList", param, ct);

            foreach (var al in Children(doc.RootElement, "req_1", "data", "albumList"))
            {
                var albumMid = GetString(al, "albumMid");
                var albumName = GetString(al, "albumName");
                if (string.IsNullOrEmpty(albumMid) || string.IsNullOrEmpty(albumName))
                    continue;

                long publishMs = 0;
                var publishDate = GetString(al, "publishDate");
                if (DateTimeOffset.TryParse(publishDate, out var parsed))
                    publishMs = parsed.ToUnixTimeMilliseconds();

                result.Add(new AlbumItem
                {
                    Id = GetLong(al, "albumID"),
                    Source = MusicSource.QQ,
                    ExternalId = albumMid,
                    Name = albumName,
                    CoverUrl = $"https://y.gtimg.cn/music/photo_new/T002R300x300M000{albumMid}.jpg",
                    Size = GetInt(al, "totalNum"),
                    PublishTimeMs = publishMs
                });
            }
        }
        catch
        {
        }

        return result;
    }

    /// <summary>获取当前登录 QQ 音乐账号收藏的专辑列表。</summary>
    public async Task<List<AlbumItem>> GetCollectedAlbumsAsync(int limit = 50, CancellationToken ct = default)
    {
        var result = new List<AlbumItem>();
        if (!HasCookie) return result;
        try
        {
            var session = Snapshot();
            using var doc = await PostAndroidAsync("music.musicasset.AlbumFavRead", "GetAlbumFavInfo",
                new { uin = session.EncryptedUin, offset = 0, size = limit }, ct, session);

            foreach (var al in Children(doc.RootElement, "req_1", "data", "v_list"))
            {
                var mid = GetString(al, "albumMid");
                if (string.IsNullOrEmpty(mid)) mid = GetString(al, "mid");
                var name = GetString(al, "albumName");
                if (string.IsNullOrEmpty(name)) name = GetString(al, "name");
                if (string.IsNullOrEmpty(mid) || string.IsNullOrEmpty(name)) continue;

                var singer = GetString(al, "singerName");
                if (string.IsNullOrEmpty(singer)) singer = GetString(al, "singer");

                result.Add(new AlbumItem
                {
                    Id = -Math.Abs(StableHash(mid)),
                    Source = MusicSource.QQ,
                    ExternalId = mid,
                    Name = name,
                    ArtistName = singer,
                    CoverUrl = $"https://y.gtimg.cn/music/photo_new/T002R300x300M000{mid}.jpg",
                    Size = GetInt(al, "songNum")
                });
            }
        }
        catch { }
        return result;
    }

    /// <summary>拉取 QQ 音乐指定专辑的曲目列表。</summary>
    public async Task<List<TrackItem>> GetAlbumSongsAsync(string albumMid, CancellationToken ct = default)
    {
        var result = new List<TrackItem>();
        if (string.IsNullOrEmpty(albumMid)) return result;
        try
        {
            using var doc = await PostWebPublicAsync("music.musichallAlbum.AlbumSongList", "GetAlbumSongList",
                new Dictionary<string, object?> { ["albumMid"] = albumMid, ["begin"] = 0, ["num"] = 100, ["order"] = 2 }, ct);

            foreach (var item in Children(doc.RootElement, "req_1", "data", "songList"))
            {
                var songEl = item.TryGetProperty("songInfo", out var si) ? si : item;
                var track = MapSong(songEl);
                if (track != null)
                    result.Add(track);
            }
        }
        catch { }
        return result;
    }

    /// <summary>关注 / 取消关注歌手（QQ 私有写接口，需要登录）。</summary>
    public async Task<bool> SetArtistFollowedAsync(string singerMid, bool follow, CancellationToken ct = default)
    {
        if (!HasCookie)
            throw new InvalidOperationException("QQ 音乐需要先扫码登录");
        if (string.IsNullOrEmpty(singerMid))
            return false;

        var param = new Dictionary<string, object?>
        {
            ["opertype"] = follow ? 0 : 1,
            ["source"] = 0,
            ["userinfo"] = new Dictionary<string, object?>
            {
                ["usertype"] = 1,
                ["userid"] = singerMid
            },
            ["encrypt_singerid"] = 1
        };

        try
        {
            using var doc = await PostPublicAsync("Concern.ConcernSystemServer", "cgi_concern_user_v2", param, ct);
            return GetInt(doc.RootElement, "req_1", "code") == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>听歌统计：今日听歌时长 + 音响力等级（需要登录，未登录返回 null）。</summary>
    public async Task<QqListenStat?> GetListeningStatAsync(CancellationToken ct = default)
    {
        if (!HasCookie)
            return null;

        try
        {
            using var doc = await PostPublicAsync("music.soundPower.SoundPowerSvr", "QueryLevelDetailPage",
                new Dictionary<string, object?>(), ct);

            if (GetInt(doc.RootElement, "req_1", "code") != 0 ||
                !TryPath(doc.RootElement, out var data, "req_1", "data"))
                return null;

            return new QqListenStat(
                GetInt(data, "todayLT"),
                GetInt(data, "powerInfo", "level"),
                GetString(data, "powerInfo", "name"),
                GetLong(data, "powerInfo", "value"),
                GetLong(data, "powerInfo", "nextValue"));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>好友听歌日榜（按时长，需要登录）。</summary>
    public async Task<List<QqFriendRank>> GetFriendRankAsync(int limit = 10, CancellationToken ct = default)
    {
        var result = new List<QqFriendRank>();
        if (!HasCookie)
            return result;

        try
        {
            var param = new Dictionary<string, object?>
            {
                ["rank_type"] = 1,
                ["offset"] = 0,
                ["limit"] = Math.Clamp(limit, 1, 50),
                ["last_uin"] = string.Empty,
                ["rankno"] = 0
            };

            using var doc = await PostPublicAsync("music.activeCenter.FriendRankSvr", "GetRank", param, ct);
            if (GetInt(doc.RootElement, "req_1", "code") != 0)
                return result;

            foreach (var r in Children(doc.RootElement, "req_1", "data", "ranks"))
            {
                result.Add(new QqFriendRank(
                    GetInt(r, "no"),
                    GetString(r, "nick"),
                    NormalizeImageUrl(GetString(r, "pic")),
                    GetInt(r, "play_time")));
            }
        }
        catch
        {
        }

        return result;
    }

    internal ListenTarget? CaptureListenTarget(long id, string mid)
    {
        var owner = AccountId;
        return NeedsLogin || string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(mid) ? null :
            new ListenTarget(MusicSource.QQ, id, mid, owner, LoginGeneration);
    }

    // Use an isolated transport so changing the live cookie jar cannot silently change
    // the account on a queued write. Only the music API receives the captured cookies.
    private static readonly HttpClient ReportClient = new(new HttpClientHandler
        { UseCookies = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };
    private readonly HttpClient _reportTransport;
    private readonly string _reportGuid = Random.Shared.NextInt64(1000000000, 10000000000).ToString();

    // An HTTP 200 (or a successful stat6 ping) says nothing about the history write.
    // Check the gateway, module and method results, including missing/malformed fields.
    internal static bool AcceptedRecentPlay(JsonElement root)
    {
        static bool Zero(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) &&
            (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n == 0 ||
             value.ValueKind == JsonValueKind.String && value.GetString() == "0");
        return Zero(root, "code") && root.TryGetProperty("req_1", out var result) && Zero(result, "code") &&
            result.TryGetProperty("data", out var data) && Zero(data, "ret");
    }

    private async Task<bool> WriteRecentPlayAsync(ListeningReport report, long id, CancellationToken ct)
    {
        var target = report.Target;
        if (report.StartedAt <= 0) return false;
        var item = new { id = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            type = 2, lastTime = report.StartedAt, listenCnt = 1, auxillaryID = target.Mid };
        var session = Snapshot();
        var body = AndroidEnvelope("music.musicasset.PlayRecentlyWrite", "ReportPlayRecentlyInfo",
            new { data = new[] { item } }, session);
        using var request = new HttpRequestMessage(HttpMethod.Post, MusicuUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        request.Headers.Referrer = new Uri("https://y.qq.com/");
        request.Headers.UserAgent.ParseAdd(_http.DefaultRequestHeaders.UserAgent.ToString());
        var cookies = session.Header;
        if (string.IsNullOrEmpty(cookies) || target != CaptureListenTarget(target.Id, target.Mid)) return false;
        request.Headers.Add("Cookie", cookies);
        ct.ThrowIfCancellationRequested();
        // Non-idempotent. Never repost after a timeout or an ambiguous acknowledgement.
        using var response = await _reportTransport.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return false;
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return AcceptedRecentPlay(doc.RootElement) && target == CaptureListenTarget(target.Id, target.Mid);
    }

    internal async Task<bool> ReportListeningAsync(ListeningReport report, CancellationToken ct)
    {
        var target = report.Target;
        bool Current() => target == CaptureListenTarget(target.Id, target.Mid);
        if (target.Source != MusicSource.QQ || report.Seconds < 15 || !Current()) return false;
        var id = target.Id < 0 && target.Id >= -(long)uint.MaxValue ? -target.Id : 0;
        if (id == 0 || id == Math.Abs(StableHash(target.Mid)))
        {
            using var doc = await PostPublicAsync("music.pf_song_detail_svr", "get_song_detail_yqq",
                new { song_mid = target.Mid, song_id = 0 }, ct).ConfigureAwait(false);
            if (!TryPath(doc.RootElement, out var song, "req_1", "data", "track_info") ||
                GetString(song, "mid") != target.Mid) return false;
            id = GetLong(song, "id");
        }
        if (id is <= 0 or > uint.MaxValue || !Current()) return false;
        if (report.IsStart) return await WriteRecentPlayAsync(report, id, ct).ConfigureAwait(false);

        // The end event reports duration only. A second history write would double-count the song.
        var owner = target.Account.TrimStart('o', '0');
        if (owner.Length == 0 || !owner.All(char.IsAsciiDigit)) return false;
        const string endpoint = "https://stat6.y.qq.com/pc/fcgi-bin/cgi_music_webreport.fcg";
        var url = $"{endpoint}?Count=1&Fqq={owner}&Fguid={_reportGuid}&Ffromtag1=10050&Ffromtag2={id}" +
            $"&Fsong_id={id}&Fplay_time={report.Seconds}&Fstart_time={report.StartedAt}&Ftype=3&Fversion=1&Fid1=0";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Referrer = new Uri("https://y.qq.com/");
        request.Headers.UserAgent.ParseAdd(_http.DefaultRequestHeaders.UserAgent.ToString());
        using var response = await _reportTransport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        // Acknowledges transport only. The history UI always reads the server separately.
        return response.IsSuccessStatusCode && Current();
    }

    // Retain server order for the history page. Only the ranking view sorts by count.
    internal async Task<List<TrackItem>> GetRecentSongsAsync(CancellationToken ct)
    {
        var rows = await ReadRecentRowsAsync(2500, ct).ConfigureAwait(false);
        return rows.Select(r => r.Track).DistinctBy(t => t.ExternalId).ToList();
    }

    private async Task<List<(TrackItem Track, int Count)>> ReadRecentRowsAsync(int count, CancellationToken ct)
    {
        if (!HasCookie) throw new UnauthorizedAccessException();
        var param = new { requestCnt = count, type = 2, updateTime = 0, lastTime = 0 };
        using var doc = await PostPublicAsync("music.musicasset.PlayRecentlyRead", "GetPlayRecentlyInfo", param, ct)
            .ConfigureAwait(false);
        return ParseRecentRows(doc.RootElement, ct);
    }

    internal List<(TrackItem Track, int Count)> ParseRecentRows(JsonElement root, CancellationToken ct)
    {
        if (!TryPath(root, out var response, "req_1"))
            throw new JsonException("未收到最近播放结果");
        var status = GetInt(response, "code");
        if (status is 1000 or 1001 || GetInt(root, "code") == 1000)
            throw new UnauthorizedAccessException();
        if (status != 0 || GetInt(root, "code") != 0 ||
            !TryPath(response, out var list, "data", "data", "songList") || list.ValueKind != JsonValueKind.Array)
            throw new JsonException("最近播放响应异常");
        var result = new List<(TrackItem, int)>();
        foreach (var row in list.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (row.ValueKind == JsonValueKind.Object && row.TryGetProperty("track", out var t) &&
                t.ValueKind == JsonValueKind.Object && MapSong(t) is { } track)
                result.Add((track, GetInt(row, "listenCnt")));
        }
        return result;
    }

    public async Task<List<(TrackItem Track, int ListenCount)>> GetListenRankAsync(int take = 20, CancellationToken ct = default)
    {
        try
        {
            var rows = await ReadRecentRowsAsync(200, ct);
            return rows.OrderByDescending(r => r.Count).Take(Math.Max(1, take)).ToList();
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return []; }
    }

    private static IEnumerable<JsonElement> Children(JsonElement root, params string[] path)
    {
        var cur = root;
        foreach (var key in path)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(key, out cur))
                yield break;
        }

        if (cur.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var item in cur.EnumerateArray())
            yield return item;
    }

    private static int GetInt(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;

    private static long GetLong(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v))
            return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l))
            return l;
        return long.TryParse(GetString(el, name), out var parsed) ? parsed : 0;
    }

    private async Task<JsonDocument> PostJsonAsync(object body, CancellationToken ct, RequestSession? session = null, bool login = false)
    {
        var json = JsonSerializer.Serialize(body);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, MusicuUrl) { Content = content };
        using var resp = await SendSessionAsync(request, ct, login, session);
        resp.EnsureSuccessStatusCode();
        var text = await resp.Content.ReadAsStringAsync(ct);
        return JsonDocument.Parse(text);
    }

    private static string GetString(JsonElement el, string name)
        => el.ValueKind == JsonValueKind.Object &&
           el.TryGetProperty(name, out var v) &&
           v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;

    private static long StableHash(string s)
    {
        unchecked
        {
            long hash = 17;
            foreach (var ch in s)
                hash = hash * 31 + ch;
            return hash;
        }
    }

    /// <summary>按路径取嵌套对象，取不到返回 false。</summary>
    private static bool TryPath(JsonElement root, out JsonElement value, params string[] path) =>
        TryField(root, out value, path) && value.ValueKind is JsonValueKind.Object or JsonValueKind.Array;

    // Scalar status codes and counts are valid leaves too. Keep object-only
    // callers of TryPath protected against unexpected primitive values.
    private static bool TryField(JsonElement root, out JsonElement value, params string[] path)
    {
        value = root;
        foreach (var key in path)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out value))
                return false;
        }

        return true;
    }

    /// <summary>取嵌套对象里的字符串（外层对象 → 内层字段）。</summary>
    private static string GetString(JsonElement el, string outer, string inner)
        => el.ValueKind == JsonValueKind.Object &&
           el.TryGetProperty(outer, out var o) &&
           o.ValueKind == JsonValueKind.Object
            ? GetString(o, inner)
            : string.Empty;

    private static long GetLong(JsonElement el, string outer, string inner)
        => el.ValueKind == JsonValueKind.Object &&
           el.TryGetProperty(outer, out var o) &&
           o.ValueKind == JsonValueKind.Object
            ? GetLong(o, inner)
            : 0;

    private static int GetInt(JsonElement el, string outer, string inner)
        => el.ValueKind == JsonValueKind.Object &&
           el.TryGetProperty(outer, out var o) &&
           o.ValueKind == JsonValueKind.Object
            ? GetInt(o, inner)
            : 0;

    public void Dispose()
    {
        lock (_renewLock)
        {
            DiscardQrCandidate();
            _loginChanged.Cancel();
            if (!ReferenceEquals(_renewHttp, _http)) _renewHttp.Dispose();
            _http.Dispose();
        }
    }
}

public enum QqQrStatus
{
    Waiting,
    Scanned,
    Success,
    Expired,
    Failed
}

public readonly record struct QqQrState(QqQrStatus Status, string Message);

/// <summary>QQ 音乐歌手主页数据。</summary>
public sealed record QqArtistInfo(
    string Mid,
    long Id,
    string Name,
    string AvatarUrl,
    string Brief,
    long Fans,
    int SongCount,
    int AlbumCount,
    bool IsFollowed,
    List<TrackItem> HotSongs);

/// <summary>QQ 音乐今日听歌时长 / 音响力等级。</summary>
public readonly record struct QqListenStat(int TodaySeconds, int Level, string LevelName, long Value, long NextValue);

/// <summary>QQ 音乐好友听歌日榜条目（play_time 是秒）。</summary>
public readonly record struct QqFriendRank(int Rank, string Nickname, string AvatarUrl, int Seconds);
