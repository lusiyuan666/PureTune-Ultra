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
public sealed class QQMusicApiClient : IDisposable
{
    private const string MusicuUrl = "https://u.y.qq.com/cgi-bin/musicu.fcg";

    private readonly object _sessionLock = new();
    private readonly string? _stateDirectory;
    private string CookiePath => Path.Combine(_stateDirectory!, "qq_cookie.txt");
    private string ProfilePath => Path.Combine(_stateDirectory!, "qq_profile.json");
    private bool PersistState => _stateDirectory != null;
    private readonly Func<CookieContainer, bool, HttpMessageHandler> _transport;
    private readonly HttpMessageHandler? _sharedHandler;
    private CookieContainer _cookies = new();
    private HttpClient _http;
    private long _profileRequest;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private long _loginGeneration;
    internal long LoginGeneration => Interlocked.Read(ref _loginGeneration);
    internal bool IsCurrentLogin(long generation) => generation == LoginGeneration && HasCookie;
    private const long RefreshIntervalSeconds = 12 * 3600;
    private static readonly TimeSpan RefreshFailureCooldown = TimeSpan.FromMinutes(3);
    private string _uin = "0";
    private string _encryptedUin = string.Empty;
    private string _nickname = string.Empty;
    private string _avatarUrl = string.Empty;
    private int _loginType = 2; // 2 = QQ, 1 = 微信
    private string _refreshKey = string.Empty;
    private string _refreshToken = string.Empty;
    private string _openId = string.Empty;
    private string _unionId = string.Empty;
    private long _musickeyCreateTime;
    private DateTime _lastRefreshFailureUtc = DateTime.MinValue;
    private DateTime _lastRefreshSuccessUtc = DateTime.MinValue;
    private bool _isVip;
    private string _vipLabel = string.Empty;
    private bool _profileSyncedThisSession;
    private readonly Dictionary<string, List<LyricLine>> _lyricCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SongFileMeta> _songFileMetaCache = new(StringComparer.Ordinal);
    private readonly object _fileMetaLock = new();

    private sealed record SongFileMeta(
        string MediaMid,
        long SizeMaster,
        long SizeAtmos,
        long SizeHires,
        long SizeFlac,
        long Size320,
        long Size192Ogg,
        long Size128);

    /// <summary>本会话是否已从服务端拉取过一次最新账号资料（昵称/头像/VIP/EncUin）。</summary>
    public bool ProfileSyncedThisSession => _profileSyncedThisSession;

    /// <summary>是否已登录：只看音乐站票据，qrsig 之类的过程 Cookie 不算。</summary>
    public bool HasCookie =>
        !string.IsNullOrEmpty(ReadCookie("qm_keyst", "https://u.y.qq.com")
                              ?? ReadCookie("qqmusic_key", "https://u.y.qq.com"));

    /// <summary>QQ 音乐昵称（登录后才有）。</summary>
    public string Nickname => _nickname;

    /// <summary>QQ 音乐头像地址（登录后才有）。</summary>
    public string AvatarUrl => _avatarUrl;

    /// <summary>当前 QQ 音乐账号是否为绿钻 / 超级会员 VIP。</summary>
    public bool IsVip => _isVip;

    // 本次登录实际取到会员标识列表后，才允许显示非会员提示。
    private string? _checkedProfile;
    private long _membershipGeneration = -1;
    internal bool HasCheckedMembership => _membershipGeneration == LoginGeneration && _checkedProfile != null && _checkedProfile == AccountCacheKey;

    /// <summary>VIP 身份文案（如「绿钻 VIP」「超级会员」）。</summary>
    public string VipLabel => string.IsNullOrEmpty(_vipLabel) ? (_isVip ? "绿钻 VIP" : string.Empty) : _vipLabel;

    /// <summary>脱敏账号缓存键（单向 SHA-256 短哈希），用于隔离不同 QQ 账号的「我喜欢」等本地缓存，不含敏感凭据。</summary>
    public string AccountCacheKey
    {
        get
        {
            var identity = !string.IsNullOrEmpty(_uin) && _uin != "0"
                ? $"{_loginType}:{_uin}:{_encryptedUin}"
                : !string.IsNullOrEmpty(_encryptedUin)
                    ? $"{_loginType}:enc:{_encryptedUin}"
                    : !string.IsNullOrEmpty(_openId)
                        ? $"{_loginType}:oid:{_openId}"
                        : string.Empty;
            if (identity.Length == 0)
                return "anon";
            var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(identity));
            return Convert.ToHexString(bytes, 0, 6).ToLowerInvariant();
        }
    }

    public QQMusicApiClient() : this(
        (jar, redirect) => ProxyFallbackHttpHandler.Create(jar, redirect, DecompressionMethods.All),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CloudLitePlayer")) { }

    // A shared fake has no automatic cookies. Cookie-aware tests inject a per-session factory.
    internal QQMusicApiClient(HttpMessageHandler handler) : this((_, _) => handler, null, handler) { }

    internal QQMusicApiClient(Func<CookieContainer, bool, HttpMessageHandler> transport,
        string? stateDirectory = null, HttpMessageHandler? sharedHandler = null)
    {
        _transport = transport;
        _sharedHandler = sharedHandler;
        _stateDirectory = stateDirectory;
        _http = CreateClient(_cookies);
        if (PersistState)
        {
            LoadCookie();
            LoadCachedProfile();
        }
    }

    private HttpClient CreateClient(CookieContainer jar, bool redirect = true)
    {
        var client = new HttpClient(_transport(jar, redirect), disposeHandler: _sharedHandler == null)
            { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Referrer = new Uri("https://y.qq.com/");
        return client;
    }

    // ---------- 账号资料 ----------

    private void LoadCachedProfile()
    {
        try
        {
            if (!HasCookie || !File.Exists(ProfilePath))
                return;
            using var doc = JsonDocument.Parse(File.ReadAllText(ProfilePath));
            var root = doc.RootElement;
            var identity = NormalizeUin(_uin);
            if (identity == "0" || !identity.All(char.IsAsciiDigit) ||
                identity != NormalizeUin(GetString(root, "uin")) ||
                GetInt(root, "loginType") != _loginType) return;
            _nickname = GetString(root, "nick");
            _avatarUrl = NormalizeImageUrl(GetString(root, "avatar"));
            _encryptedUin = GetString(root, "encUin");
            _isVip = root.TryGetProperty("isVip", out var v) && v.ValueKind == JsonValueKind.True;
            _vipLabel = GetString(root, "vipLabel");
            // 资料缓存只用于展示，不能替代当前 Cookie 中的身份、续期密钥或签发时间。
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
        if (!PersistState || NormalizeUin(_uin) == "0")
            return;
        try
        {
            var dir = Path.GetDirectoryName(ProfilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(ProfilePath, JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["nick"] = _nickname,
                ["avatar"] = _avatarUrl,
                ["encUin"] = _encryptedUin,
                ["isVip"] = _isVip,
                ["vipLabel"] = _vipLabel,
                ["loginType"] = _loginType,
                ["uin"] = _uin
            }));
        }
        catch
        {
        }
    }

    private static bool IsUnauthenticatedCode(int code) => code is 1000 or 2001 or 100000;

    internal enum ProfileCheck { Skipped, Updated, TransientFailure }

    // 资料请求可能交错返回。三个接口先填同一份草稿，最后一次性提交，避免旧请求留下部分字段。
    private sealed class ProfileDraft(QQMusicApiClient source)
    {
        public string Nickname = source._nickname;
        public string AvatarUrl = source._avatarUrl;
        public string EncryptedUin = source._encryptedUin;
        public bool IsVip = source._isVip;
        public string VipLabel = source._vipLabel;
    }

    public async Task<bool> LoadProfileAsync(CancellationToken ct = default)
        => await BeginProfileAsync(ct, background: false) == ProfileCheck.Updated;

    internal async Task<bool> CheckSavedProfileAsync(CancellationToken ct)
        => await CheckSavedProfileStatusAsync(ct) == ProfileCheck.Updated;

    internal Task<ProfileCheck> CheckSavedProfileStatusAsync(CancellationToken ct)
        => BeginProfileAsync(ct, background: true);

    private Task<ProfileCheck> BeginProfileAsync(CancellationToken ct, bool background)
    {
        lock (_sessionLock)
        {
            if (!HasCookie || ct.IsCancellationRequested) return Task.FromResult(ProfileCheck.Skipped);
            return LoadProfileCoreAsync(LoginGeneration, Interlocked.Increment(ref _profileRequest), false, ct, background);
        }
    }

    private async Task<ProfileCheck> LoadProfileCoreAsync(long generation, long request, bool isRetry,
        CancellationToken ct, bool background)
    {
        bool Current() => generation == LoginGeneration && request == Interlocked.Read(ref _profileRequest)
            && !ct.IsCancellationRequested && HasCookie;
        Task<JsonDocument> Fetch(string module, string method, object param)
        {
            lock (_sessionLock)
            {
                if (!Current()) throw new OperationCanceledException();
                return PostPublicAsync(module, method, param, ct);
            }
        }

        if (!isRetry) await TryRefreshSessionAsync(force: false, ct);
        ProfileDraft draft;
        string cardId;
        lock (_sessionLock)
        {
            if (!Current()) return ProfileCheck.Skipped;
            draft = new ProfileDraft(this);
            cardId = EncUin;
        }

        bool transient = false;
        bool sawUnauth = false;
        bool receivedProfile = false;
        bool hasVipIcons = false;

        // 1) 首选 UnifiedHomepageSrv.GetHomepageHeader：微信/QQ 登录都能返回真实昵称、头像、EncryptedUin 与 VIP 图标
        try
        {
            using var hpDoc = await Fetch("music.UnifiedHomepage.UnifiedHomepageSrv", "GetHomepageHeader",
                new Dictionary<string, object?>());

            if (!Current()) return ProfileCheck.Skipped;
            int hpCode = GetInt(hpDoc.RootElement, "req_1", "code");
            if (IsUnauthenticatedCode(hpCode))
                sawUnauth = true;
            else if (hpCode is 408 or 429 or >= 500 and < 600) transient = true;
            if (hpCode == 0 &&
                TryPath(hpDoc.RootElement, out var info, "req_1", "data", "Info"))
            {
                if (TryPath(info, out var baseInfo, "BaseInfo"))
                {
                    var name = GetString(baseInfo, "Name");
                    var avatar = GetString(baseInfo, "Avatar");
                    if (string.IsNullOrEmpty(avatar))
                        avatar = GetString(baseInfo, "BigAvatar");
                    var encUin = GetString(baseInfo, "EncryptedUin");

                    receivedProfile = name.Length > 0 || avatar.Length > 0 || encUin.Length > 0;
                    if (!string.IsNullOrEmpty(name))
                        draft.Nickname = name;
                    if (!string.IsNullOrEmpty(avatar))
                        draft.AvatarUrl = NormalizeImageUrl(avatar);
                    if (!string.IsNullOrEmpty(encUin))
                        draft.EncryptedUin = encUin;
                }

                hasVipIcons = (TryPath(info, out var modernIcons, "NewIconInfo", "iconlist") &&
                               modernIcons.ValueKind == JsonValueKind.Array) ||
                              (TryPath(info, out var legacyIcons, "Icons") &&
                               legacyIcons.ValueKind == JsonValueKind.Array);
                // 空列表可撤销旧会员状态。缺少列表时保留同一账号的资料。
                if (hasVipIcons)
                {
                    receivedProfile = true;
                    draft.IsVip = false;
                    draft.VipLabel = string.Empty;
                }
                ParseVipFromHomepageInfo(info, draft);
            }
        }
        catch (Exception ex) { transient |= IsTransient(ex); }

        // 2) 兜底一：UserInfo.userInfoServer.GetLoginUserInfo（微信/QQ 均支持，补齐昵称与头像）
        if (string.IsNullOrEmpty(draft.Nickname) || string.IsNullOrEmpty(draft.AvatarUrl))
        {
            try
            {
                using var baseDoc = await Fetch("music.UserInfo.userInfoServer", "GetLoginUserInfo",
                    new Dictionary<string, object?>());

                if (!Current()) return ProfileCheck.Skipped;
                int baseCode = GetInt(baseDoc.RootElement, "req_1", "code");
                if (IsUnauthenticatedCode(baseCode))
                    sawUnauth = true;
                else if (baseCode is 408 or 429 or >= 500 and < 600) transient = true;
                if (baseCode == 0 &&
                    TryPath(baseDoc.RootElement, out var uinfo, "req_1", "data", "info"))
                {
                    var nick = GetString(uinfo, "nick");
                    var logo = GetString(uinfo, "logo");
                    receivedProfile |= nick.Length > 0 || logo.Length > 0;
                    if (string.IsNullOrEmpty(draft.Nickname) && !string.IsNullOrEmpty(nick))
                        draft.Nickname = nick;
                    if (string.IsNullOrEmpty(draft.AvatarUrl) && !string.IsNullOrEmpty(logo))
                        draft.AvatarUrl = NormalizeImageUrl(logo);
                }
            }
            catch (Exception ex) { transient |= IsTransient(ex); }
        }

        // 3) 兜底二：HomepageShareSvr.GetMusicBusinessCard（需 EncryptedUin）
        if (string.IsNullOrEmpty(draft.Nickname) || string.IsNullOrEmpty(draft.AvatarUrl))
        {
            try
            {
                using var doc = await Fetch("music.homepage.HomepageShareSvr", "GetMusicBusinessCard",
                    new Dictionary<string, object?> { ["EncUin"] = string.IsNullOrEmpty(draft.EncryptedUin) ? cardId : draft.EncryptedUin });

                if (!Current()) return ProfileCheck.Skipped;
                int cardCode = GetInt(doc.RootElement, "req_1", "code");
                if (IsUnauthenticatedCode(cardCode))
                    sawUnauth = true;
                else if (cardCode is 408 or 429 or >= 500 and < 600) transient = true;
                if (cardCode == 0 && TryPath(doc.RootElement, out var card, "req_1", "data"))
                {
                    var verified = (draft.IsVip, draft.VipLabel);
                    var before = (draft.Nickname, draft.AvatarUrl);
                    FindProfileFields(card, draft);
                    receivedProfile |= before != (draft.Nickname, draft.AvatarUrl);
                    if (hasVipIcons) (draft.IsVip, draft.VipLabel) = verified;
                }
            }
            catch (Exception ex) { transient |= IsTransient(ex); }
        }

        if (!Current()) return ProfileCheck.Skipped;
        if (!receivedProfile && !sawUnauth && background)
            return transient ? ProfileCheck.TransientFailure : ProfileCheck.Skipped;

        bool hasProfileData = draft.Nickname.Length > 0 || draft.AvatarUrl.Length > 0 || draft.EncryptedUin.Length > 0;
        if (!isRetry && (sawUnauth || !hasProfileData))
        {
            Task<bool> refresh;
            lock (_sessionLock)
            {
                if (!Current()) return ProfileCheck.Skipped;
                refresh = TryRefreshSessionAsync(force: true, ct);
            }
            if (await refresh)
                return await LoadProfileCoreAsync(generation, request, true, ct, background);
        }

        lock (_sessionLock)
        {
            if (!Current() || !receivedProfile) return ProfileCheck.Skipped;
            if (draft.AvatarUrl.Length == 0 && _loginType == 2 && _uin.Length is >= 5 and <= 12)
                draft.AvatarUrl = $"https://q1.qlogo.cn/g?b=qq&nk={_uin}&s=140";
            _nickname = draft.Nickname;
            _avatarUrl = draft.AvatarUrl;
            _encryptedUin = draft.EncryptedUin;
            _isVip = draft.IsVip;
            _checkedProfile = hasVipIcons ? AccountCacheKey : null;
            _membershipGeneration = generation;
            _vipLabel = draft.VipLabel;
            _profileSyncedThisSession = true;
            SaveCachedProfile();
            return ProfileCheck.Updated;
        }
    }

    private static bool IsTransient(Exception error) => error is OperationCanceledException or JsonException or IOException
        or HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError };

    private static void ParseVipFromHomepageInfo(JsonElement info, ProfileDraft draft)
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

        // 再兜底旧版 Icons 数组
        if (!foundVip && !(TryPath(info, out var modern, "NewIconInfo", "iconlist") &&
            modern.ValueKind == JsonValueKind.Array))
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

        if (foundVip)
        {
            draft.IsVip = true;
            draft.VipLabel = foundLabel;
        }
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
                        else if (string.IsNullOrEmpty(draft.AvatarUrl) &&
                                 (name.Equals("Headurl", StringComparison.OrdinalIgnoreCase) ||
                                  name.Equals("Avatar", StringComparison.OrdinalIgnoreCase) ||
                                  name.Equals("HeadUrl", StringComparison.OrdinalIgnoreCase)))
                        {
                            draft.AvatarUrl = NormalizeImageUrl(value);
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
            var raw = File.ReadAllText(CookiePath).Trim();
            if (raw.Length > 0)
                ApplyCookieString(raw, fromDisk: true);
        }
        catch { }
    }

    /// <summary>把浏览器里复制的 Cookie 整串存下来（形如 "uin=123; qqmusic_key=...; qm_keyst=..."）。</summary>
    public bool SaveCookieString(string raw)
    {
        lock (_sessionLock)
        {
            if (!ApplyCookieString(raw))
                return false;

            if (PersistState)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(CookiePath)!);
                    File.WriteAllText(CookiePath, raw.Trim());
                }
                catch { }
            }

            return true;
        }
    }

    private void SetCookieValue(string name, string value)
    {
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(value))
            return;
        try { _cookies.Add(new Cookie(name, value, "/", ".qq.com")); }
        catch { }
    }

    private void SyncCredentialsFromCookies()
    {
        var refreshKey = ReadCookie("refresh_key", "https://u.y.qq.com");
        if (!string.IsNullOrEmpty(refreshKey))
            _refreshKey = refreshKey;
        var refreshToken = ReadCookie("psrf_qqrefresh_token", "https://u.y.qq.com")
                           ?? ReadCookie("refresh_token", "https://u.y.qq.com");
        if (!string.IsNullOrEmpty(refreshToken))
            _refreshToken = refreshToken;
        if (string.IsNullOrEmpty(_refreshKey) && !string.IsNullOrEmpty(_refreshToken))
            _refreshKey = _refreshToken;

        var openId = ReadCookie("wxopenid", "https://u.y.qq.com")
                     ?? ReadCookie("psrf_qqopenid", "https://u.y.qq.com")
                     ?? ReadCookie("openid", "https://u.y.qq.com");
        if (!string.IsNullOrEmpty(openId))
            _openId = openId;

        var unionId = ReadCookie("wxunionid", "https://u.y.qq.com")
                      ?? ReadCookie("psrf_qqunionid", "https://u.y.qq.com")
                      ?? ReadCookie("unionid", "https://u.y.qq.com");
        if (!string.IsNullOrEmpty(unionId))
            _unionId = unionId;

        var createRaw = ReadCookie("psrf_musickey_createtime", "https://u.y.qq.com")
                        ?? ReadCookie("musickey_createtime", "https://u.y.qq.com");
        if (long.TryParse(createRaw, out var createTime) && createTime > 0)
            _musickeyCreateTime = createTime;
    }

    private void ApplyAuthCredentials(
        string? musicKey,
        string? refreshKey,
        string? refreshToken,
        string? openId,
        string? unionId,
        long createTimeSeconds,
        int loginType)
    {
        if (!string.IsNullOrEmpty(musicKey))
        {
            SetCookieValue("qm_keyst", musicKey);
            SetCookieValue("qqmusic_key", musicKey);
        }
        if (!string.IsNullOrEmpty(refreshKey))
        {
            _refreshKey = refreshKey;
            SetCookieValue("refresh_key", refreshKey);
        }
        if (!string.IsNullOrEmpty(refreshToken))
        {
            _refreshToken = refreshToken;
            SetCookieValue(loginType == 2 ? "psrf_qqrefresh_token" : "refresh_token", refreshToken);
        }
        if (string.IsNullOrEmpty(_refreshKey) && !string.IsNullOrEmpty(_refreshToken))
            _refreshKey = _refreshToken;

        if (!string.IsNullOrEmpty(openId))
        {
            _openId = openId;
            SetCookieValue(loginType == 1 ? "wxopenid" : "psrf_qqopenid", openId);
        }
        if (!string.IsNullOrEmpty(unionId))
        {
            _unionId = unionId;
            SetCookieValue(loginType == 1 ? "wxunionid" : "psrf_qqunionid", unionId);
        }

        _musickeyCreateTime = createTimeSeconds > 0
            ? createTimeSeconds
            : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        SetCookieValue("psrf_musickey_createtime", _musickeyCreateTime.ToString());
    }

    /// <summary>退出 QQ 音乐登录：清掉内存与磁盘上的 Cookie。</summary>
    public void ClearCookie()
    {
        lock (_sessionLock) ResetLogin(new CookieContainer(), deleteCookieFile: true);
    }

    // HttpClientHandler applies Set-Cookie before the await resumes. Never reuse a jar across logins.
    private void ResetLogin(CookieContainer jar, bool deleteCookieFile)
    {
        var next = CreateClient(jar);
        InvalidateScan();
        var previous = _http;
        _http = next;
        _cookies = jar;
        Interlocked.Increment(ref _loginGeneration);
        previous.Dispose();

        if (deleteCookieFile && PersistState)
        {
            try
            {
                if (File.Exists(CookiePath))
                    File.Delete(CookiePath);
            }
            catch { }
        }

        _uin = "0";
        _encryptedUin = string.Empty;
        _nickname = string.Empty;
        _avatarUrl = string.Empty;
        _loginType = 2;
        _refreshKey = string.Empty;
        _refreshToken = string.Empty;
        _openId = string.Empty;
        _unionId = string.Empty;
        _musickeyCreateTime = 0;
        _lastRefreshFailureUtc = DateTime.MinValue;
        _lastRefreshSuccessUtc = DateTime.MinValue;
        _checkedProfile = null;
        _isVip = false;
        _vipLabel = string.Empty;
        _profileSyncedThisSession = false;

        if (PersistState)
        {
            try
            {
                if (File.Exists(ProfilePath))
                    File.Delete(ProfilePath);
            }
            catch { }
        }
    }

    private bool ApplyCookieString(string raw, bool fromDisk = false)
    {
        // 先在隔离容器校验整串，避免无效粘贴污染原账号，或两个账号的票据混用。
        var candidate = new CookieContainer();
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
                candidate.Add(new Cookie(name, value, "/", ".qq.com"));
            }
            catch
            {
                // 非法 cookie 字符（换行、逗号等）直接跳过，别让整串失效
                continue;
            }
        }

        var cookies = candidate.GetAllCookies();
        if (!cookies.Cast<Cookie>().Any(c => c.Name is "qm_keyst" or "qqmusic_key")) return false;
        if (!fromDisk) ResetLogin(candidate, deleteCookieFile: false);
        else foreach (Cookie cookie in cookies) _cookies.Add(cookie);

        var wxUin = ReadCookie("wxuin", MusicuUrl);
        _loginType = string.IsNullOrEmpty(wxUin) ? 2 : 1;
        _uin = wxUin ?? ReadCookie("uin", MusicuUrl) ?? "0";
        SyncCredentialsFromCookies();
        return true;
    }

    // 每次取码创建独立候选会话。引用相等即本次取码仍有效，切号、退出和刷新二维码都会使它失效。
    private sealed class Scan(bool weChat, CookieContainer cookies, HttpClient client)
    {
        public readonly bool WeChat = weChat;
        public readonly CookieContainer Cookies = cookies;
        public readonly HttpClient Client = client;
        public string? Id;
        public bool Polling;
    }

    private Scan? _scan;

    private void InvalidateScan()
    {
        var old = _scan;
        _scan = null;
        old?.Client.Dispose();
    }

    private bool IsCurrent(Scan scan)
    {
        lock (_sessionLock) return _scan == scan;
    }

    private async Task<byte[]?> CreateScanAsync(bool weChat, CancellationToken ct)
    {
        Scan scan;
        lock (_sessionLock)
        {
            ct.ThrowIfCancellationRequested();
            InvalidateScan();
            var jar = new CookieContainer();
            _scan = scan = new Scan(weChat, jar, CreateClient(jar));
        }
        try
        {
            var (png, id) = weChat ? await FetchWeChatQrAsync(scan, ct) : await FetchQqQrAsync(scan, ct);
            lock (_sessionLock)
            {
                ct.ThrowIfCancellationRequested();
                if (_scan != scan || png is not { Length: > 0 } || string.IsNullOrEmpty(id)) return null;
                scan.Id = id;
                return png;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !IsCurrent(scan)) { return null; }
        catch (ObjectDisposedException) when (!IsCurrent(scan)) { return null; }
        finally
        {
            lock (_sessionLock)
                if (_scan == scan && scan.Id == null) InvalidateScan();
        }
    }

    private async Task<QqQrState> PollScanAsync(bool weChat, CancellationToken ct)
    {
        var expired = new QqQrState(QqQrStatus.Failed, "二维码已失效，请点击刷新");
        Scan scan;
        lock (_sessionLock)
        {
            ct.ThrowIfCancellationRequested();
            if (_scan == null || _scan.WeChat != weChat || _scan.Id == null) return expired;
            scan = _scan;
            if (scan.Polling) return new QqQrState(QqQrStatus.Waiting, "正在确认登录");
            scan.Polling = true;
        }
        try
        {
            var result = weChat ? await PollWeChatAsync(scan, ct) : await PollQqAsync(scan, ct);
            return result.Status == QqQrStatus.Success || IsCurrent(scan) ? result : expired;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !IsCurrent(scan)) { return expired; }
        catch (ObjectDisposedException) when (!IsCurrent(scan)) { return expired; }
        finally
        {
            lock (_sessionLock)
            {
                scan.Polling = false;
                if (_scan == scan && ct.IsCancellationRequested) InvalidateScan();
            }
        }
    }

    private bool CommitScan(Scan scan, JsonElement data, string fallbackUin, CancellationToken ct)
    {
        lock (_sessionLock)
        {
            ct.ThrowIfCancellationRequested();
            if (_scan != scan) return false;
            var key = GetString(data, "musickey");
            if (string.IsNullOrEmpty(key) &&
                string.IsNullOrEmpty(ReadCookie(scan.Cookies, "qm_keyst", MusicuUrl)) &&
                string.IsNullOrEmpty(ReadCookie(scan.Cookies, "qqmusic_key", MusicuUrl))) return false;

            // 只有成功的候选会话可以替换当前账号。先清空所有旧凭据，再从本次扫码的 Cookie 与响应合并。
            ResetLogin(scan.Cookies, deleteCookieFile: true);
            _loginType = scan.WeChat ? 1 : 2;
            var musicId = GetLong(data, "musicid");
            _uin = musicId > 0 ? musicId.ToString() : NormalizeUin(
                ReadCookie(scan.WeChat ? "wxuin" : "uin", MusicuUrl) ?? fallbackUin);
            if (_uin != "0")
            {
                SetCookieValue("uin", _uin);
                if (scan.WeChat) SetCookieValue("wxuin", _uin);
            }
            var expires = GetLong(data, "expired_at");
            if (expires > 0) SetCookieValue("psrf_access_token_expiresAt", expires.ToString());
            SyncCredentialsFromCookies();
            ApplyAuthCredentials(key, GetString(data, "refresh_key"), GetString(data, "refresh_token"),
                GetString(data, "openid"), GetString(data, "unionid"), GetLong(data, "musickeyCreateTime"), _loginType);
            _nickname = GetString(data, "nick");
            _avatarUrl = NormalizeImageUrl(GetString(data, "headimgurl"));
            PersistCookies();
            SaveCachedProfile();
            return true;
        }
    }

    private bool NeedsScheduledRefresh()
    {
        if (_musickeyCreateTime <= 0)
            return true;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return now - _musickeyCreateTime >= RefreshIntervalSeconds;
    }

    /// <summary>
    /// 基于官方 refresh_key / refresh_token 静默续期 QQ / 微信登录态。
    /// 使用 SemaphoreSlim 串行化防止一次性 refresh_key 竞态失效；失败绝不清空本地 Cookie。
    /// </summary>
    public async Task<bool> TryRefreshSessionAsync(bool force = false, CancellationToken ct = default)
    {
        long generation = LoginGeneration;
        if (!IsCurrentLogin(generation)) return false;

        await _refreshGate.WaitAsync(ct);
        try
        {
            object body;
            HttpClient client;
            lock (_sessionLock)
            {
                if (!HasCookie || generation != LoginGeneration)
                    return false;
                // 若刚刚已有并发请求成功续期，直接复用新票据，避免重复消耗一次性 refresh_key
                if (DateTime.UtcNow - _lastRefreshSuccessUtc < TimeSpan.FromMinutes(1))
                    return true;
                if (!force && !NeedsScheduledRefresh())
                    return false;
                if (DateTime.UtcNow - _lastRefreshFailureUtc < RefreshFailureCooldown)
                    return false;

                SyncCredentialsFromCookies();
                var refreshKey = !string.IsNullOrEmpty(_refreshKey) ? _refreshKey : _refreshToken;
                if (string.IsNullOrEmpty(refreshKey))
                    return false;
                body = BuildRefreshRequest(refreshKey);
                client = _http;
            }

            using var doc = await PostJsonAsync(body, ct, client);
            lock (_sessionLock) return CommitRefresh(doc);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            lock (_sessionLock)
            {
                if (generation != LoginGeneration || ct.IsCancellationRequested) return false;
                _lastRefreshFailureUtc = DateTime.UtcNow;
                DiagnosticLogger.Warn("QQAuth", $"Refresh failed ({ex.GetType().Name})");
                return false;
            }
        }
        finally
        {
            _refreshGate.Release();
        }

        object BuildRefreshRequest(string refreshKey)
        {
            var currentMusicKey = ReadCookie("qm_keyst", "https://u.y.qq.com")
                                  ?? ReadCookie("qqmusic_key", "https://u.y.qq.com")
                                  ?? string.Empty;
            var uinStr = NormalizeUin(_uin);
            var musicId = long.TryParse(uinStr, out var parsedUid) ? parsedUid : 0;

            var comm = new Dictionary<string, object?>
            {
                ["tmeAppID"] = "qqmusic",
                ["tmeLoginType"] = _loginType,
                ["ct"] = 11,
                ["cv"] = 14090008,
                ["v"] = 14090008,
                ["format"] = "json",
                ["uin"] = uinStr,
                ["qq"] = uinStr,
                ["authst"] = currentMusicKey
            };
            if (_loginType == 1 && !string.IsNullOrEmpty(_openId))
                comm["openid"] = _openId;

            var param = new Dictionary<string, object?>
            {
                ["musicid"] = musicId,
                ["musickey"] = currentMusicKey,
                ["refresh_key"] = refreshKey,
                ["loginMode"] = _loginType == 1 ? 1 : 2,
                ["strAppid"] = _loginType == 1 ? WxAppId : "716027609"
            };
            if (!string.IsNullOrEmpty(_refreshToken))
                param["refresh_token"] = _refreshToken;
            if (!string.IsNullOrEmpty(_openId))
                param["openid"] = _openId;
            if (!string.IsNullOrEmpty(_unionId))
                param["unionid"] = _unionId;

            return new Dictionary<string, object?>
            {
                ["comm"] = comm,
                ["req_1"] = new Dictionary<string, object?>
                {
                    ["module"] = "music.login.LoginServer",
                    ["method"] = "Login",
                    ["param"] = param
                }
            };
        }

        bool CommitRefresh(JsonDocument doc)
        {
            ct.ThrowIfCancellationRequested();
            if (generation != LoginGeneration || !HasCookie) return false;
            if (!TryPath(doc.RootElement, out var req1, "req_1"))
            {
                _lastRefreshFailureUtc = DateTime.UtcNow;
                DiagnosticLogger.Warn("QQAuth", "Refresh failed (code=missing_req1)");
                return false;
            }

            int code = GetInt(req1, "code");
            if (code != 0 || !req1.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                _lastRefreshFailureUtc = DateTime.UtcNow;
                DiagnosticLogger.Warn("QQAuth", $"Refresh failed (code={code})");
                return false;
            }

            var newMusicKey = GetString(data, "musickey");
            if (string.IsNullOrEmpty(newMusicKey))
            {
                _lastRefreshFailureUtc = DateTime.UtcNow;
                DiagnosticLogger.Warn("QQAuth", "Refresh failed (code=empty_musickey)");
                return false;
            }

            var newRefreshKey = GetString(data, "refresh_key");
            var newRefreshToken = GetString(data, "refresh_token");
            var newOpenId = GetString(data, "openid");
            var newUnionId = GetString(data, "unionid");
            var newCreateTime = GetLong(data, "musickeyCreateTime");

            ApplyAuthCredentials(
                newMusicKey,
                newRefreshKey,
                newRefreshToken,
                newOpenId,
                newUnionId,
                newCreateTime,
                _loginType);

            _lastRefreshFailureUtc = DateTime.MinValue;
            _lastRefreshSuccessUtc = DateTime.UtcNow;
            PersistCookies();
            SaveCachedProfile();
            DiagnosticLogger.Info("QQAuth", "Session refreshed successfully");
            return true;
        }
    }

    // ---------- 扫码登录 ----------

    private const string PtqrshowUrl =
        "https://ssl.ptlogin2.qq.com/ptqrshow?appid=716027609&e=2&l=M&s=3&d=72&v=4&t={0}&daid=383&pt_3rd_aid=100497308";


    /// <summary>取一张 QQ 登录二维码（服务端直接返回 PNG）。取完用 <see cref="PollQrLoginAsync"/> 轮询。</summary>
    public Task<byte[]?> CreateLoginQrAsync(CancellationToken ct = default) => CreateScanAsync(false, ct);

    private static async Task<(byte[]?, string?)> FetchQqQrAsync(Scan scan, CancellationToken ct)
    {
        var url = string.Format(PtqrshowUrl, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + Random.Shared.Next(1000));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Referrer = new Uri("https://xui.ptlogin2.qq.com/");
        using var resp = await scan.Client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            return default;

        var png = await resp.Content.ReadAsByteArrayAsync(ct);
        return (png, ReadCookie(scan.Cookies, "qrsig", "https://ssl.ptlogin2.qq.com"));
    }

    /// <summary>轮询扫码状态；扫码确认后会自己走完 check_sig → authorize → QQLogin，把音乐站 Cookie 落盘。</summary>
    public Task<QqQrState> PollQrLoginAsync(CancellationToken ct = default) => PollScanAsync(false, ct);

    private async Task<QqQrState> PollQqAsync(Scan scan, CancellationToken ct)
    {
        var token = Hash33(scan.Id!);
        var url =
            "https://ssl.ptlogin2.qq.com/ptqrlogin?u1=" + Uri.EscapeDataString("https://graph.qq.com/oauth2.0/login_jump") +
            $"&ptqrtoken={token}&ptredirect=0&h=1&t=1&g=1&from_ui=1&ptlang=2052" +
            $"&action=0-0-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}&js_ver=20102616&js_type=1" +
            "&login_sig=&pt_uistyle=40&aid=716027609&daid=383&pt_3rd_aid=100497308&has_onekey=1";

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Referrer = new Uri("https://xui.ptlogin2.qq.com/");
        using var resp = await scan.Client.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!IsCurrent(scan)) return new QqQrState(QqQrStatus.Failed, "二维码已失效");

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

                return await CompleteLoginAsync(scan, checkUrl, ct)
                    ? new QqQrState(QqQrStatus.Success, "登录成功")
                    : new QqQrState(QqQrStatus.Failed, "换取 QQ 音乐登录态失败，可改用「粘贴 Cookie」方式");
            }
            default:
                return new QqQrState(QqQrStatus.Failed,
                    string.IsNullOrEmpty(code) ? "无法识别的登录状态" : $"登录状态异常（{code}）");
        }
    }

    /// <summary>扫码确认后的三步：check_sig 拿 p_skey → oauth2 authorize 拿 code → QQLogin 换音乐站票据。</summary>
    private async Task<bool> CompleteLoginAsync(Scan scan, string checkSigUrl, CancellationToken ct)
    {
        // 1) check_sig：顺着 302 走完，收集 .qq.com 下的 p_skey / p_uin
        using (var r1 = await scan.Client.GetAsync(checkSigUrl, ct))
        {
            _ = r1.StatusCode;
        }

        if (!IsCurrent(scan)) return false;
        var pSkey = ReadCookie(scan.Cookies, "p_skey", "https://graph.qq.com")
                    ?? ReadCookie(scan.Cookies, "p_skey", "https://u.y.qq.com")
                    ?? ReadCookie(scan.Cookies, "p_skey", "https://y.qq.com");
        if (string.IsNullOrEmpty(pSkey))
            return false;

        var gtk = Hash33(pSkey, 5381);
        var uin = NormalizeUin(ReadCookie(scan.Cookies, "p_uin", "https://graph.qq.com")
                               ?? ReadCookie(scan.Cookies, "uin", "https://u.y.qq.com")
                               ?? "0");

        // 2) authorize：必须拿到 302 里的 code（关掉自动跳转才读得到 Location）
        using var noRedirect = CreateClient(scan.Cookies, redirect: false);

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
        using var authResp = await noRedirect.SendAsync(authReq, ct);

        var location = authResp.Headers.Location?.ToString() ?? string.Empty;
        var code = Extract(location, @"code=([0-9A-Za-z]+)");
        if (string.IsNullOrEmpty(code) || !IsCurrent(scan))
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

        using var doc = await PostJsonAsync(body, ct, scan.Client);
        if (!TryPath(doc.RootElement, out var req1, "req_1") || !req1.TryGetProperty("code", out var status) ||
            status.GetInt32() != 0) return false;
        req1.TryGetProperty("data", out var data);
        return CommitScan(scan, data, uin, ct);
    }

    // ---------- 微信扫码登录 QQ 音乐 ----------

    private const string WxAppId = "wx48db31d50e334801";

    /// <summary>获取 QQ 音乐官方微信扫码登录二维码 PNG。</summary>
    public Task<byte[]?> CreateWeChatLoginQrAsync(CancellationToken ct = default) => CreateScanAsync(true, ct);

    private static async Task<(byte[]?, string?)> FetchWeChatQrAsync(Scan scan, CancellationToken ct)
    {
        var pageUrl =
            $"https://open.weixin.qq.com/connect/qrconnect?appid={WxAppId}" +
            "&redirect_uri=https%3A%2F%2Fy.qq.com%2Fportal%2Fwx_redirect.html%3Flogin_type%3D2%26surl%3Dhttps%253A%252F%252Fy.qq.com%252F" +
            "&response_type=code&scope=snsapi_login&state=STATE";

        var html = await scan.Client.GetStringAsync(pageUrl, ct);
        var uuid = Extract(html, @"/connect/qrcode/([0-9A-Za-z_-]+)");
        if (string.IsNullOrEmpty(uuid))
            return default;

        var qrUrl = $"https://open.weixin.qq.com/connect/qrcode/{uuid}";
        using var resp = await scan.Client.GetAsync(qrUrl, ct);
        if (!resp.IsSuccessStatusCode)
            return default;

        var png = await resp.Content.ReadAsByteArrayAsync(ct);
        return (png, uuid);
    }

    /// <summary>长轮询微信扫码状态；手机微信确认后自动换取 QQ 音乐登录态并落盘。</summary>
    public Task<QqQrState> PollWeChatQrLoginAsync(CancellationToken ct = default) => PollScanAsync(true, ct);

    private async Task<QqQrState> PollWeChatAsync(Scan scan, CancellationToken ct)
    {
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var url = $"https://lp.open.weixin.qq.com/connect/l/qrconnect?uuid={Uri.EscapeDataString(scan.Id!)}&_={ts}";

        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pollCts.CancelAfter(TimeSpan.FromSeconds(15));

        string text;
        try
        {
            text = await scan.Client.GetStringAsync(url, pollCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new QqQrState(QqQrStatus.Waiting, "请使用关联应用扫码");
        }

        if (!IsCurrent(scan)) return new QqQrState(QqQrStatus.Failed, "二维码已失效");
        var errCode = Extract(text, @"wx_errcode=(\d+)");
        var wxCode = Extract(text, @"wx_code='([^']*)'");

        return errCode switch
        {
            "408" => new QqQrState(QqQrStatus.Waiting, "请使用关联应用扫码"),
            "404" => new QqQrState(QqQrStatus.Scanned, "已扫码，请在关联应用上确认登录"),
            "402" or "403" => new QqQrState(QqQrStatus.Expired, "微信二维码已过期"),
            "405" when !string.IsNullOrEmpty(wxCode) => await CompleteWeChatLoginAsync(scan, wxCode, ct)
                ? new QqQrState(QqQrStatus.Success, "微信登录成功")
                : new QqQrState(QqQrStatus.Failed, "微信换取 QQ 音乐票据失败，请重试"),
            _ => new QqQrState(QqQrStatus.Waiting, "请使用关联应用扫码")
        };
    }

    private async Task<bool> CompleteWeChatLoginAsync(Scan scan, string wxCode, CancellationToken ct)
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

        using var doc = await PostJsonAsync(body, ct, scan.Client);
        if (!TryPath(doc.RootElement, out var req1, "req_1") || !req1.TryGetProperty("code", out var status) ||
            status.GetInt32() != 0) return false;
        req1.TryGetProperty("data", out var data);
        return CommitScan(scan, data, "0", ct);
    }

    /// <summary>把内存里的音乐站 Cookie 序列化落盘，下次启动直接复用。</summary>
    private void PersistCookies()
    {
        if (!PersistState)
            return;
        var parts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in new[] { "https://u.y.qq.com", "https://y.qq.com", "https://graph.qq.com" })
        {
            CookieCollection jar;
            try { jar = _cookies.GetCookies(new Uri(host)); }
            catch { continue; }

            foreach (Cookie c in jar)
            {
                if (string.IsNullOrEmpty(c.Value) || !seen.Add(c.Name))
                    continue;
                parts.Add($"{c.Name}={c.Value}");
            }
        }

        if (parts.Count == 0)
            return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CookiePath)!);
            File.WriteAllText(CookiePath, string.Join("; ", parts));
        }
        catch { }
    }

    private string? ReadCookie(string name, string uri) => ReadCookie(_cookies, name, uri);

    private static string? ReadCookie(CookieContainer cookies, string name, string uri)
    {
        try
        {
            var jar = cookies.GetCookies(new Uri(uri));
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
        using var sbResp = await _http.SendAsync(sbReq, ct);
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

    /// <summary>搜索 QQ 音乐歌单（DoSearchForQQMusicDesktop search_type=3）。</summary>
    public async Task<List<PlaylistItem>> SearchPlaylistsAsync(string keyword, int limit = 12, CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        if (string.IsNullOrWhiteSpace(keyword))
            return list;

        try
        {
            var param = new Dictionary<string, object?>
            {
                ["query"] = keyword.Trim(),
                ["page_num"] = 1,
                ["num_per_page"] = Math.Clamp(limit, 1, 30),
                ["search_type"] = 3
            };

            using var doc = await PostPublicAsync("music.search.SearchCgiService", "DoSearchForQQMusicDesktop", param, ct);
            foreach (var item in Children(doc.RootElement, "req_1", "data", "body", "songlist", "list"))
            {
                string dissid = GetString(item, "dissid");
                if (string.IsNullOrWhiteSpace(dissid)) continue;
                string name = System.Net.WebUtility.HtmlDecode(GetString(item, "dissname")).Trim();
                if (string.IsNullOrWhiteSpace(name)) continue;

                long.TryParse(dissid, out long numId);
                string cover = NormalizeImageUrl(GetString(item, "imgurl"));
                int count = GetInt(item, "song_count");
                long listen = GetLong(item, "listennum");
                string creator = string.Empty;
                if (TryPath(item, out var cr, "creator"))
                    creator = System.Net.WebUtility.HtmlDecode(GetString(cr, "name"));

                list.Add(new PlaylistItem
                {
                    Id = numId,
                    ExternalId = dissid,
                    Source = MusicSource.QQ,
                    Name = name,
                    CoverUrl = cover,
                    TrackCount = count,
                    PlayCount = listen,
                    CreatorName = creator,
                    IsMine = false
                });
                if (list.Count >= limit) break;
            }
        }
        catch { }

        return list;
    }

    /// <summary>搜索 QQ 音乐专辑（search_type=2）。</summary>
    public async Task<List<AlbumItem>> SearchAlbumsAsync(string keyword, int limit = 20, CancellationToken ct = default)
    {
        var list = new List<AlbumItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(keyword))
            return list;

        try
        {
            var param = new Dictionary<string, object?>
            {
                ["query"] = keyword.Trim(),
                ["page_num"] = 1,
                ["num_per_page"] = Math.Clamp(limit, 1, 30),
                ["search_type"] = 2
            };

            using var doc = await PostPublicAsync("music.search.SearchCgiService", "DoSearchForQQMusicDesktop", param, ct);
            foreach (var item in Children(doc.RootElement, "req_1", "data", "body", "album", "list"))
            {
                string mid = GetString(item, "albumMID");
                if (string.IsNullOrWhiteSpace(mid)) mid = GetString(item, "albumMid");
                string name = System.Net.WebUtility.HtmlDecode(GetString(item, "albumName")).Trim();
                if (string.IsNullOrWhiteSpace(mid) || string.IsNullOrWhiteSpace(name) || !seen.Add(mid))
                    continue;

                long id = GetLong(item, "albumID");
                string cover = NormalizeImageUrl(GetString(item, "albumPic"));
                if (string.IsNullOrWhiteSpace(cover))
                    cover = $"https://y.gtimg.cn/music/photo_new/T002R300x300M000{mid}.jpg";
                string artistName = System.Net.WebUtility.HtmlDecode(GetString(item, "singerName")).Trim();
                int size = GetInt(item, "song_count");
                long pubMs = 0;
                var pubStr = GetString(item, "publicTime");
                if (DateTimeOffset.TryParse(pubStr, out var parsed))
                    pubMs = parsed.ToUnixTimeMilliseconds();

                list.Add(new AlbumItem
                {
                    Id = id,
                    ExternalId = mid,
                    Source = MusicSource.QQ,
                    Name = name,
                    ArtistName = artistName,
                    CoverUrl = cover,
                    Size = size,
                    PublishTimeMs = pubMs
                });
                if (list.Count >= limit) break;
            }
        }
        catch { }

        return list;
    }

    /// <summary>搜索页配套的相关艺人列表（用于展示「艺人」直达卡片）。</summary>
    public async Task<List<ArtistSuggestion>> SearchArtistsAsync(string keyword, IReadOnlyList<TrackItem>? fallbackTracks = null, int limit = 12, CancellationToken ct = default)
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
            using var resp = await _http.SendAsync(req, ct);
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

        // 补充 QQ 桌面端歌手搜索（search_type=9），严格过滤普通用户/搬运号，同名去重
        if (list.Count < limit)
        {
            var seenNames = new HashSet<string>(list.Select(x => x.Name), StringComparer.OrdinalIgnoreCase);
            try
            {
                var param = new Dictionary<string, object?>
                {
                    ["query"] = keyword.Trim(),
                    ["page_num"] = 1,
                    ["num_per_page"] = Math.Clamp(limit * 2, 20, 30),
                    ["search_type"] = 9
                };
                using var doc = await PostPublicAsync("music.search.SearchCgiService", "DoSearchForQQMusicDesktop", param, ct);
                foreach (var sg in Children(doc.RootElement, "req_1", "data", "body", "singer", "list"))
                {
                    var mid = GetString(sg, "singerMID");
                    if (string.IsNullOrWhiteSpace(mid)) mid = GetString(sg, "singerMid");
                    var name = System.Net.WebUtility.HtmlDecode(GetString(sg, "singerName")).Trim();
                    if (string.IsNullOrWhiteSpace(mid) || string.IsNullOrWhiteSpace(name) || !seen.Add(mid) || !seenNames.Add(name))
                        continue;
                    // 仅保留有正式 MV/作品发行的专业艺人，过滤普通用户/翻唱搬运账号
                    int albumNum = GetInt(sg, "albumNum");
                    int songNum = GetInt(sg, "songNum");
                    int mvNum = GetInt(sg, "mvNum");
                    bool isExact = name.Equals(keyword.Trim(), StringComparison.OrdinalIgnoreCase);
                    if (isExact)
                    {
                        if (mvNum <= 0 && (albumNum <= 0 || songNum < 3)) continue;
                    }
                    else
                    {
                        if (mvNum <= 0) continue;
                        if (name.Contains("翻唱", StringComparison.Ordinal) ||
                            name.Contains("伴奏", StringComparison.Ordinal) ||
                            name.Contains("粉丝", StringComparison.Ordinal) ||
                            name.Contains("后援", StringComparison.Ordinal) ||
                            name.Contains("搬运", StringComparison.Ordinal))
                            continue;
                    }
                    var pic = NormalizeImageUrl(GetString(sg, "singerPic"));
                    if (string.IsNullOrWhiteSpace(pic))
                        pic = $"https://y.gtimg.cn/music/photo_new/T001R300x300M000{mid}.jpg";
                    list.Add(new ArtistSuggestion
                    {
                        Id = GetLong(sg, "singerID"),
                        Source = MusicSource.QQ,
                        ExternalId = mid,
                        Name = name,
                        AvatarUrl = pic
                    });
                    if (list.Count >= limit)
                        return list;
                }
            }
            catch { }
        }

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

    // ---------- 歌词 ----------

    /// <summary>
    /// 拉取 QQ 音乐 LRC 歌词与中文翻译（优先走新版 PlayLyricInfo 获取完整双语译文，失败再回落旧接口），
    /// 返回与网易云完全一致的 LyricLine 列表以复用沉浸歌词页全部动效与「译」按钮。
    /// </summary>
    public async Task<List<LyricLine>> GetLyricsAsync(string songMid, long songId = 0, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(songMid))
            return [];

        if (_lyricCache.TryGetValue(songMid, out var cached))
            return cached;

        try
        {
            string lrcB64 = string.Empty;
            string transB64 = string.Empty;
            string romaB64 = string.Empty;

            // 1) 首选 musicu PlayLyricInfo：支持返回完整中文翻译 trans 与音译/罗马音 roma（需要正整数 songID）
            long resolvedSongId = songId > 0 ? songId : 0;
            if (resolvedSongId <= 0)
            {
                try
                {
                    using var detDoc = await PostPublicAsync("music.pf_song_detail_svr", "get_song_detail_yqq",
                        new Dictionary<string, object?> { ["song_mid"] = songMid, ["song_id"] = 0 }, ct);
                    if (TryPath(detDoc.RootElement, out var ti, "req_1", "data", "track_info"))
                        resolvedSongId = GetLong(ti, "id");
                }
                catch { }
            }

            if (resolvedSongId > 0)
            {
                try
                {
                    using var lrcDoc = await PostWebPublicAsync("music.musichallSong.PlayLyricInfo", "GetPlayLyricInfo",
                        new Dictionary<string, object?>
                        {
                            ["songMID"] = songMid,
                            ["songID"] = resolvedSongId,
                            ["trans"] = 1,
                            ["roma"] = 1,
                            ["qrc"] = 0,
                            ["lrc_t"] = 0,
                            ["trans_t"] = 0,
                            ["roma_t"] = 0,
                            ["type"] = 0
                        }, ct);

                    if (GetInt(lrcDoc.RootElement, "req_1", "code") == 0 &&
                        TryPath(lrcDoc.RootElement, out var data, "req_1", "data"))
                    {
                        lrcB64 = GetString(data, "lyric");
                        transB64 = GetString(data, "trans");
                        romaB64 = GetString(data, "roma");
                    }
                }
                catch { }
            }

            // 2) 兜底旧接口 fcg_query_lyric_new.fcg
            if (string.IsNullOrEmpty(lrcB64))
            {
                var url = $"https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid={Uri.EscapeDataString(songMid)}&format=json&nobase64=0";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Referrer = new Uri("https://y.qq.com/");
                using var resp = await _http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode)
                {
                    var json = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    lrcB64 = GetString(root, "lyric");
                    if (string.IsNullOrEmpty(transB64))
                        transB64 = GetString(root, "trans");
                    if (string.IsNullOrEmpty(romaB64))
                        romaB64 = GetString(root, "roma");
                }
            }

            var lrc = DecodeBase64Lrc(lrcB64);
            var trans = DecodeBase64Lrc(transB64);
            var roma = DecodeBase64Lrc(romaB64);

            var parsed = LrcParser.Parse(lrc, trans, roma);
            if (parsed.Count > 0)
            {
                if (_lyricCache.Count > 40)
                    _lyricCache.Clear();
                _lyricCache[songMid] = parsed;
            }
            return parsed;
        }
        catch
        {
            return [];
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
    public Task<(string? Url, AudioQuality? ActualQuality, string? Error)> GetSongUrlAsync(string songMid, AudioQuality quality, string? mediaMidHint = null, CancellationToken ct = default)
        => ResolveSongAccessAsync(songMid, quality, mediaMidHint, ct, null);

    internal async Task<(string? Url, AudioQuality? ActualQuality, string? Error)> ResolveSongAccessAsync(
        string songMid, AudioQuality quality, string? mediaMidHint, CancellationToken ct, Action? onRestricted)
    {
        if (string.IsNullOrEmpty(songMid))
            return (null, null, "缺少 QQ 音乐歌曲标识");

        // 解析真实的 file.media_mid 与各音质可用性（命中内存缓存 0ms；未命中仅查一次 get_song_detail_yqq）
        var meta = await ResolveSongFileMetaAsync(songMid, mediaMidHint, ct);
        string mm = !string.IsNullOrEmpty(meta?.MediaMid)
            ? meta.MediaMid
            : (!string.IsNullOrEmpty(mediaMidHint) ? mediaMidHint : songMid);

        bool isSuperVip = _isVip && (VipLabel.Contains("超级", StringComparison.OrdinalIgnoreCase) || VipLabel.Contains("黑钻", StringComparison.OrdinalIgnoreCase));
        bool canMaster = isSuperVip && meta != null && meta.SizeMaster > 0;
        bool canAtmos = isSuperVip && meta != null && meta.SizeAtmos > 0;
        bool canHires = _isVip && meta != null && meta.SizeHires > 0;
        bool canFlac = meta == null || meta.SizeFlac > 0;
        bool can320 = meta == null || meta.Size320 > 0;
        bool can192Ogg = meta != null && meta.Size192Ogg > 0;
        bool can128 = meta == null || meta.Size128 > 0;

        var candidates = new List<string?>();
        void AddIf(bool cond, string? fn)
        {
            if (cond && !candidates.Contains(fn))
                candidates.Add(fn);
        }

        // 对齐 QQ 音乐官方 6 档音质：臻品母带 2.0(AI00) / 臻品全景声(Q000) / Hi-Res(RS01) / SQ无损(F000) / HQ高品质(M800/O600) / 标准(M500/C400)
        switch (quality)
        {
            case AudioQuality.Master:
                AddIf(canMaster, $"AI00{mm}.flac");
                AddIf(canHires, $"RS01{mm}.flac");
                AddIf(canFlac, $"F000{mm}.flac");
                AddIf(can320, $"M800{mm}.mp3");
                AddIf(can192Ogg, $"O600{mm}.ogg");
                AddIf(can128, $"M500{mm}.mp3");
                AddIf(true, $"C400{mm}.m4a");
                AddIf(true, null);
                break;
            case AudioQuality.Spatial:
                AddIf(canAtmos, $"Q000{mm}.flac");
                AddIf(canFlac, $"F000{mm}.flac");
                AddIf(can320, $"M800{mm}.mp3");
                AddIf(can192Ogg, $"O600{mm}.ogg");
                AddIf(can128, $"M500{mm}.mp3");
                AddIf(true, $"C400{mm}.m4a");
                AddIf(true, null);
                break;
            case AudioQuality.HiRes:
                AddIf(canHires, $"RS01{mm}.flac");
                AddIf(canFlac, $"F000{mm}.flac");
                AddIf(can320, $"M800{mm}.mp3");
                AddIf(can192Ogg, $"O600{mm}.ogg");
                AddIf(can128, $"M500{mm}.mp3");
                AddIf(true, $"C400{mm}.m4a");
                AddIf(true, null);
                break;
            case AudioQuality.Lossless:
                AddIf(canFlac, $"F000{mm}.flac");
                AddIf(can320, $"M800{mm}.mp3");
                AddIf(can192Ogg, $"O600{mm}.ogg");
                AddIf(can128, $"M500{mm}.mp3");
                AddIf(true, $"C400{mm}.m4a");
                AddIf(true, null);
                break;
            case AudioQuality.ExHigh:
            case AudioQuality.Higher:
                AddIf(can320, $"M800{mm}.mp3");
                AddIf(can192Ogg, $"O600{mm}.ogg");
                AddIf(can128, $"M500{mm}.mp3");
                AddIf(true, $"C400{mm}.m4a");
                AddIf(true, null);
                break;
            default:
                AddIf(can128, $"M500{mm}.mp3");
                AddIf(true, $"C400{mm}.m4a");
                AddIf(true, null);
                break;
        }

        int lastResult = 0;
        if (HasCookie)
        {
            foreach (var fileName in candidates)
            {
                // 高音质返回 104003 时继续降级尝试低一档音质，确保无超清权限的曲目也能平滑回落到可播直链
                var (url, result) = await RequestVkeyAsync(songMid, fileName, useWebFallback: false, ct);
                if (!string.IsNullOrEmpty(url))
                {
                    // AI00 臻品母带 / Q000 全景声 / RS01 Hi-Res 个别曲目可能下发空资源，轻量探测确保 200 OK，不通则无缝降级 F000 FLAC
                    if (fileName != null &&
                        (fileName.StartsWith("AI00", StringComparison.Ordinal) ||
                         fileName.StartsWith("Q000", StringComparison.Ordinal) ||
                         fileName.StartsWith("RS01", StringComparison.Ordinal)) &&
                        !await ProbeUrlReachableAsync(url, ct))
                    {
                        continue;
                    }
                    return (url, InferQualityFromUrl(url), null);
                }
                lastResult = result;
                if (result == -1314)
                    break;
            }
        }

        // 兜底：不传 filename 让 QQ 服务端自动按真实 media_mid 下发默认直链
        var (autoUrl, autoResult) = await RequestVkeyAsync(songMid, fileName: null, useWebFallback: !HasCookie, ct);
        if (!string.IsNullOrEmpty(autoUrl))
            return (autoUrl, InferQualityFromUrl(autoUrl), null);
        if (lastResult == 0)
            lastResult = autoResult;

        // 再兜底：Web 端 CgiGetVkey（ct=24）拉取直链
        foreach (var webFile in new string?[] { null, $"M800{mm}.mp3", $"M500{mm}.mp3", $"C400{mm}.m4a" })
        {
            var (webUrl, webResult) = await RequestVkeyAsync(songMid, webFile, useWebFallback: true, ct);
            if (!string.IsNullOrEmpty(webUrl))
                return (webUrl, InferQualityFromUrl(webUrl), null);
            if (lastResult == 0)
                lastResult = webResult;
        }

        if (!HasCookie)
            return (null, null, "尚未登录 QQ 音乐，登录后可重新检查播放权限");

        if (lastResult == 104003) onRestricted?.Invoke();
        return (null, null, lastResult switch
        {
            104003 => "QQ 音乐未下发明文直链（可能需要绿钻 VIP，或该已购版权曲仅限官方 App 加密格式播放）",
            -1314 => "QQ 音乐提示版权受限，无法播放",
            _ => "QQ 音乐未返回可播放地址，具体原因未确认"
        });
    }

    private static AudioQuality InferQualityFromUrl(string url)
    {
        if (url.Contains("AI00", StringComparison.OrdinalIgnoreCase)) return AudioQuality.Master;
        if (url.Contains("Q000", StringComparison.OrdinalIgnoreCase) || url.Contains("Q001", StringComparison.OrdinalIgnoreCase)) return AudioQuality.Spatial;
        if (url.Contains("RS01", StringComparison.OrdinalIgnoreCase)) return AudioQuality.HiRes;
        if (url.Contains("F000", StringComparison.OrdinalIgnoreCase) || url.Contains(".flac", StringComparison.OrdinalIgnoreCase)) return AudioQuality.Lossless;
        if (url.Contains("M800", StringComparison.OrdinalIgnoreCase) || url.Contains("O600", StringComparison.OrdinalIgnoreCase)) return AudioQuality.ExHigh;
        return AudioQuality.Standard;
    }

    private void CacheSongFileMeta(string songMid, SongFileMeta meta)
    {
        if (string.IsNullOrEmpty(songMid) || string.IsNullOrEmpty(meta.MediaMid))
            return;
        lock (_fileMetaLock)
        {
            if (_songFileMetaCache.Count > 500)
                _songFileMetaCache.Clear();
            _songFileMetaCache[songMid] = meta;
        }
    }

    private async Task<SongFileMeta?> ResolveSongFileMetaAsync(string songMid, string? mediaMidHint, CancellationToken ct)
    {
        lock (_fileMetaLock)
        {
            if (_songFileMetaCache.TryGetValue(songMid, out var cached))
                return cached;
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

                var meta = ParseSongFileMeta(fileEl, mm);
                CacheSongFileMeta(songMid, meta);
                return meta;
            }
        }
        catch
        {
        }

        return !string.IsNullOrEmpty(mediaMidHint)
            ? new SongFileMeta(mediaMidHint, 0, 0, 0, 1, 1, 0, 1)
            : null;
    }

    private static SongFileMeta ParseSongFileMeta(JsonElement fileEl, string mediaMid)
    {
        long sizeMaster = 0;
        long sizeAtmos = 0;
        if (fileEl.TryGetProperty("size_new", out var sizeNew) && sizeNew.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var el in sizeNew.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var val))
                {
                    if (idx == 0) sizeMaster = val;
                    else if (idx is 1 or 2 && val > sizeAtmos) sizeAtmos = val;
                }
                idx++;
                if (idx > 2) break;
            }
        }

        return new SongFileMeta(
            mediaMid,
            sizeMaster,
            sizeAtmos,
            GetLong(fileEl, "size_hires"),
            GetLong(fileEl, "size_flac"),
            GetLong(fileEl, "size_320mp3"),
            GetLong(fileEl, "size_192ogg"),
            GetLong(fileEl, "size_128mp3"));
    }

    private async Task<bool> ProbeUrlReachableAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            req.Headers.Referrer = new Uri("https://y.qq.com/");
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private async Task<(string? Url, int Result)> RequestVkeyAsync(string songMid, string? fileName, bool useWebFallback, CancellationToken ct)
    {
        try
        {
            var param = new Dictionary<string, object?>
            {
                ["guid"] = "10000",
                ["songmid"] = new[] { songMid },
                ["songtype"] = new[] { 0 },
                ["uin"] = HasCookie ? _uin : "0",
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
                        ["uin"] = HasCookie ? _uin : "0",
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
                doc = await PostJsonAsync(webPayload, ct);
            }
            else
            {
                // 使用完整安卓登录信封（带 authst / tmeAppID / tmeLoginType），确保服务端正确识别已购数字专辑与会员权益
                doc = await PostAndroidAsync("vkey.GetVkeyServer", "CgiGetVkey", param, ct);
            }

            using (doc)
            {
                var root = doc.RootElement;

                if (!root.TryGetProperty("req_1", out var req) ||
                    !req.TryGetProperty("data", out var data))
                    return (null, root.TryGetProperty("code", out var rc) ? rc.GetInt32() : 0);

                int result = 0;
                if (data.TryGetProperty("midurlinfo", out var infos) && infos.ValueKind == JsonValueKind.Array)
                {
                    foreach (var info in infos.EnumerateArray())
                    {
                        if (info.TryGetProperty("result", out var r) && r.TryGetInt32(out var rv))
                            result = rv;

                        var purl = GetString(info, "purl");
                        if (string.IsNullOrEmpty(purl))
                            continue;

                        if (purl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            purl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            return (purl, result);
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

                        return (sip + purl, result);
                    }
                }

                return (null, result);
            }
        }
        catch
        {
            return (null, 0);
        }
    }

    /// <summary>
    /// 使用 QQ 音乐专用 HttpClient（带 y.qq.com Referer 与 QQ Cookie）下载音频到临时文件，
    /// 避免走网易云 HttpClient（带 music.163.com Referer）被 QQ 音乐 CDN 403 拦截。
    /// </summary>
    public async Task<string?> DownloadAudioToTempFileAsync(string url, long songId, CancellationToken ct = default)
    {
        try
        {
            var tempDir = StreamTempStore.Prepare(AppSettingsService.ActiveAudioTempCacheDir, MusicSource.QQ);
            string ext = ".mp3";
            if (url.Contains(".flac", StringComparison.OrdinalIgnoreCase)) ext = ".flac";
            else if (url.Contains(".ogg", StringComparison.OrdinalIgnoreCase)) ext = ".ogg";
            else if (url.Contains(".m4a", StringComparison.OrdinalIgnoreCase)) ext = ".m4a";

            // 构造候选地址：原地址 + http/https 协议切换 + 备用 QQ CDN 节点，避免单节点 TLS/403 导致免费曲缓冲失败
            var urls = new List<string> { url };
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                urls.Add("http://" + url.Substring(8));
            else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                urls.Add("https://" + url.Substring(7));

            if (Uri.TryCreate(url, UriKind.Absolute, out var parsed) && !string.IsNullOrEmpty(parsed.PathAndQuery))
            {
                var mirror = "https://ws.stream.qqmusic.qq.com" + parsed.PathAndQuery;
                if (!urls.Contains(mirror, StringComparer.OrdinalIgnoreCase))
                    urls.Add(mirror);
            }

            foreach (var candidateUrl in urls)
            {
                try
                {
                    var filePath = Path.Combine(tempDir, $"stream_{songId}_{Guid.NewGuid():N}{ext}");
                    using var req = new HttpRequestMessage(HttpMethod.Get, candidateUrl);
                    req.Headers.Referrer = new Uri("https://y.qq.com/");
                    using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (!resp.IsSuccessStatusCode)
                    {
                        DiagnosticLogger.Info("QQDownload", $"HTTP {(int)resp.StatusCode} for {candidateUrl.Split('?')[0]}");
                        continue;
                    }
                    bool created = false, completed = false;
                    try
                    {
                        await using (var fs = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            created = true;
                            await resp.Content.CopyToAsync(fs, ct);
                            if (fs.Length <= 1024) continue;
                        }
                        ct.ThrowIfCancellationRequested();
                        completed = true;
                        return filePath;
                    }
                    finally
                    {
                        if (created && !completed)
                        {
                            try { File.Delete(filePath); }
                            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                        }
                    }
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
    private Dictionary<string, object?> AndroidEnvelope(string module, string method, object param)
    {
        var comm = new Dictionary<string, object?>
        {
            ["ct"] = 11,
            ["cv"] = 14090008,
            ["v"] = 14090008,
            ["chid"] = "10003505",
            ["tmeAppID"] = "qqmusic",
            ["qq"] = _uin,
            ["uin"] = _uin,
            ["authst"] = ReadCookie("qm_keyst", "https://u.y.qq.com")
                          ?? ReadCookie("qqmusic_key", "https://u.y.qq.com")
                          ?? string.Empty,
            ["tmeLoginType"] = _loginType,
            ["format"] = "json"
        };
        var openId = ReadCookie("wxopenid", "https://u.y.qq.com");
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

    private async Task<JsonDocument> PostAndroidAsync(string module, string method, object param, CancellationToken ct)
    {
        if (!HasCookie)
            throw new InvalidOperationException("QQ 音乐需要先扫码登录");

        return await PostJsonAsync(AndroidEnvelope(module, method, param), ct,
            noReplay: module is "music.musicasset.PlaylistBaseWrite" or "music.musicasset.PlaylistDetailWrite");
    }

    /// <summary>拉"我喜欢" + 自建歌单 + 收藏的他人歌单（只要列表，不含歌曲）。</summary>
    public Task<List<PlaylistItem>> GetUserPlaylistsAsync(CancellationToken ct = default)
        => GetUserPlaylistsCoreAsync(LoginGeneration, isRetry: false, ct);

    private async Task<List<PlaylistItem>> GetUserPlaylistsCoreAsync(long generation, bool isRetry, CancellationToken ct)
    {
        var result = new List<PlaylistItem>();
        bool sawUnauth = false;

        bool Current() => !ct.IsCancellationRequested && IsCurrentLogin(generation);
        if (!Current()) return [];
        try
        {
            using var doc = await PostAndroidAsync("music.musicasset.PlaylistBaseRead", "GetPlaylistByUin",
                new { uin = _uin }, ct);

            if (!Current()) return [];
            int baseCode = GetInt(doc.RootElement, "req_1", "code");
            if (IsUnauthenticatedCode(baseCode))
                sawUnauth = true;

            foreach (var p in Children(doc.RootElement, "req_1", "data", "v_playlist"))
            {
                // 歌单条目里带账号昵称，业务卡拿不到时可以用它兜底
                if (string.IsNullOrEmpty(_nickname) && GetString(p, "nick") is { Length: > 0 } nick)
                {
                    lock (_sessionLock)
                    {
                        if (!Current()) return [];
                        if (string.IsNullOrEmpty(_nickname))
                        {
                            _nickname = nick;
                            SaveCachedProfile();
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
        catch
        {
            // 自建歌单失败不影响收藏列表
        }

        if (!Current()) return [];
        if (!isRetry && sawUnauth && await TryRefreshSessionAsync(force: true, ct))
            return await GetUserPlaylistsCoreAsync(generation, isRetry: true, ct);
        if (!Current()) return [];

        try
        {
            using var doc = await PostAndroidAsync("music.musicasset.PlaylistFavRead", "CgiGetPlaylistFavInfo",
                new { uin = EncUin, offset = 0, size = 100 }, ct);

            foreach (var p in Children(doc.RootElement, "req_1", "data", "v_list"))
            {
                long tid = GetLong(p, "tid");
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
        }
        catch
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
    public Task<List<TrackItem>> GetPlaylistSongsAsync(string externalId, int dirId = 0, CancellationToken ct = default,
        bool requireComplete = false)
        => GetPlaylistSongsCoreAsync(externalId, dirId, isRetry: false, ct, requireComplete);

    private async Task<List<TrackItem>> GetPlaylistSongsCoreAsync(string externalId, int dirId, bool isRetry, CancellationToken ct, bool requireComplete)
    {
        bool liked = string.Equals(externalId, "liked", StringComparison.OrdinalIgnoreCase);
        long disstid = liked ? 0 : long.TryParse(externalId, out var d) ? d : 0;

        var param = new Dictionary<string, object?>
        {
            ["disstid"] = disstid,
            ["dirid"] = liked ? 201 : dirId,
            ["tag"] = true,
            ["song_begin"] = 0,
            ["song_num"] = PageSize,
            ["userinfo"] = true,
            ["orderlist"] = true,
            ["enc_host_uin"] = EncUin
        };

        // 歌单是分页的：一页最多 100 首，一直翻到 total_song_num 为止，
        // 同时按 songmid 去重，防止翻页期间增删歌曲引起列表平移重复。
        var songs = new List<TrackItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int total = 0;
        int begin = 0;
        const int maxSongs = 4000;

        while (true)
        {
            param["song_begin"] = begin;

            using var doc = await PostAndroidAsync("music.srfDissInfo.DissInfo", "CgiGetDiss", param, ct);

            int code = GetInt(doc.RootElement, "req_1", "code");
            if (code != 0)
            {
                if (songs.Count > 0) break;
                if (!isRetry && IsUnauthenticatedCode(code) && await TryRefreshSessionAsync(force: true, ct))
                    return await GetPlaylistSongsCoreAsync(externalId, dirId, isRetry: true, ct, requireComplete);
                throw new InvalidOperationException($"QQ 音乐歌单读取失败（code {code}）");
            }

            if (requireComplete &&
                (!TryField(doc.RootElement, out var status, "req_1", "code") || status.GetInt32() != 0 ||
                 !TryField(doc.RootElement, out var count, "req_1", "data", "total_song_num") ||
                 !count.TryGetInt32(out int size) || size < 0 || size > maxSongs || (begin > 0 && total != size) ||
                 !TryPath(doc.RootElement, out var items, "req_1", "data", "songlist") ||
                 items.ValueKind != JsonValueKind.Array))
                throw new InvalidDataException("无法核对 QQ 音乐歌单完整曲目");

            if (total == 0 && TryField(doc.RootElement, out var totalEl, "req_1", "data", "total_song_num")
                && totalEl.ValueKind == JsonValueKind.Number
                && totalEl.TryGetInt32(out var totalValue))
                total = totalValue;

            int rawCount = 0;
            int added = 0;
            foreach (var s in Children(doc.RootElement, "req_1", "data", "songlist"))
            {
                rawCount++;
                var track = MapSong(s);
                if (track == null) continue;
                if (!string.IsNullOrEmpty(track.ExternalId) && !seen.Add(track.ExternalId))
                    continue;
                track.Index = songs.Count + 1;
                songs.Add(track);
                added++;
            }

            if (requireComplete && (rawCount != added || songs.Count > total))
                throw new InvalidDataException("QQ 音乐歌单曲目不完整");
            if (rawCount == 0 || added == 0) break;

            begin += PageSize;
            if ((total > 0 && begin >= total) || begin >= maxSongs) break;
            if (rawCount < PageSize && total <= 0) break;

            // 首屏拿到 total_song_num 后，剩余分页最多 4 路并发拉取，大幅缩短大歌单冷加载耗时
            if (total > begin)
            {
                int targetTotal = Math.Min(total, maxSongs);
                var offsets = new List<int>();
                for (int off = begin; off < targetTotal; off += PageSize)
                    offsets.Add(off);

                if (offsets.Count > 1)
                {
                    using var gate = new SemaphoreSlim(4, 4);
                    var pageTasks = offsets.Select(async off =>
                    {
                        await gate.WaitAsync(ct);
                        try
                        {
                            var pageParam = new Dictionary<string, object?>(param)
                            {
                                ["song_begin"] = off,
                                ["userinfo"] = false
                            };
                            using var pDoc = await PostAndroidAsync("music.srfDissInfo.DissInfo", "CgiGetDiss", pageParam, ct);
                            if (GetInt(pDoc.RootElement, "req_1", "code") != 0)
                                return new List<TrackItem>();
                            var pageSongs = new List<TrackItem>(PageSize);
                            foreach (var s in Children(pDoc.RootElement, "req_1", "data", "songlist"))
                            {
                                var tr = MapSong(s);
                                if (tr != null) pageSongs.Add(tr);
                            }
                            return pageSongs;
                        }
                        catch
                        {
                            return new List<TrackItem>();
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }).ToList();

                    var pageResults = await Task.WhenAll(pageTasks);
                    foreach (var part in pageResults)
                    {
                        foreach (var tr in part)
                        {
                            if (!string.IsNullOrEmpty(tr.ExternalId) && !seen.Add(tr.ExternalId))
                                continue;
                            tr.Index = songs.Count + 1;
                            songs.Add(tr);
                        }
                    }
                    break;
                }
            }
        }

        if (requireComplete && (songs.Count != total || songs.Any(t => !PlaylistSongEditor.CanWrite(t)) ||
            songs.Select(t => t.Id).Distinct().Count() != total))
            throw new InvalidDataException("QQ 音乐歌单计数不符或存在无法核对的编号");
        return songs;
    }

    /// <summary>轻量取 QQ 歌单第一首歌曲封面（只拉 1 首，用于侧边栏自建歌单快速对齐首曲封面）。</summary>
    public async Task<string?> GetPlaylistFirstSongCoverAsync(string externalId, int dirId = 0, CancellationToken ct = default)
    {
        try
        {
            bool liked = string.Equals(externalId, "liked", StringComparison.OrdinalIgnoreCase);
            long disstid = liked ? 0 : long.TryParse(externalId, out var d) ? d : 0;
            var param = new Dictionary<string, object?>
            {
                ["disstid"] = disstid,
                ["dirid"] = liked ? 201 : dirId,
                ["tag"] = false,
                ["song_begin"] = 0,
                ["song_num"] = 3,
                ["userinfo"] = false,
                ["orderlist"] = true,
                ["enc_host_uin"] = EncUin
            };
            using var doc = await PostAndroidAsync("music.srfDissInfo.DissInfo", "CgiGetDiss", param, ct);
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
            IsSyntheticQqId = songId <= 0,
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

    /// <summary>收藏/取消收藏单曲到"我喜欢"（QQ 的私有写接口，会真实修改账号数据）。</summary>
    public Task<bool> AddTrackToPlaylistAsync(int dirId, long tid, long songId, int songType = 0, CancellationToken ct = default)
        => WritePlaylistSongAsync(dirId, tid, songId, songType, add: true, ct: ct);

    /// <summary>从 QQ 音乐自建歌单中移除单曲。</summary>
    public Task<bool> RemoveTrackFromPlaylistAsync(int dirId, long tid, long songId, int songType = 0, CancellationToken ct = default)
        => WritePlaylistSongAsync(dirId, tid, songId, songType, add: false, ct: ct);

    public Task<bool> SetSongLikedAsync(long songId, int songType, bool liked, CancellationToken ct = default)
        => WritePlaylistSongAsync(201, 0, songId, songType, liked, ct);

    internal async Task<int> CreatePlaylistAsync(string name, CancellationToken ct = default)
    {
        if (!HasCookie || string.IsNullOrWhiteSpace(name)) return 0;
        using var doc = await PostAndroidAsync("music.musicasset.PlaylistBaseWrite", "AddPlaylist",
            new { dirName = name.Trim() }, ct);
        if (!TryField(doc.RootElement, out var code, "req_1", "code") || code.GetInt32() != 0 ||
            !TryPath(doc.RootElement, out var data, "req_1", "data") || GetInt(data, "retCode") != 0 ||
            !TryPath(data, out var result, "result")) return 0;
        int dir = GetInt(result, "dirId");
        return dir == 201 ? 0 : dir;
    }

    internal Task<bool> ChangePlaylistSongAsync(PlaylistItem playlist, TrackItem song, bool add, CancellationToken ct = default)
    {
        if (!PlaylistSongEditor.CanEdit(playlist) || playlist.Source != MusicSource.QQ ||
            song.Source != MusicSource.QQ || song.IsSyntheticQqId || song.Id is >= 0 or long.MinValue)
            return Task.FromResult(false);
        return WritePlaylistSongAsync(playlist.ExternalKind, long.Parse(playlist.ExternalId), -song.Id, 0, add, ct);
    }

    private async Task<bool> WritePlaylistSongAsync(int directory, long tid, long songId, int songType, bool add, CancellationToken ct)
    {
        if (songId <= 0 || !HasCookie || (directory <= 0 && tid <= 0))
            return false;

        var param = new Dictionary<string, object?>
        {
            ["dirId"] = directory,
            ["tid"] = tid,
            ["bFmtUtf8"] = true,
            ["v_songInfo"] = new[]
            {
                new Dictionary<string, object?> { ["songId"] = songId, ["songType"] = songType }
            }
        };

        try
        {
            using var doc = await PostAndroidAsync("music.musicasset.PlaylistDetailWrite",
                add ? "AddSonglist" : "DelSonglist", param, ct);

            int code = GetInt(doc.RootElement, "req_1", "code");
            if (directory != 201 && (!TryField(doc.RootElement, out var status, "req_1", "code") ||
                status.GetInt32() != 0)) return false;
            int retCode = 0;
            if (doc.RootElement.TryGetProperty("req_1", out var req) &&
                req.TryGetProperty("data", out var data) &&
                data.TryGetProperty("retCode", out var rc) &&
                rc.TryGetInt32(out var rcValue))
            {
                retCode = rcValue;
            }

            return code == 0 && retCode == 0;
        }
        catch
        {
            return false;
        }
    }

    // ---------- 首页推荐 / 新歌 / 漫游 / 榜单（匿名即可用） ----------

    /// <summary>公开位信封：匿名也能调；已登录时自动带上票据，拿到的是个性化内容。</summary>
    private Dictionary<string, object?> PublicEnvelope(string module, string method, object param)
    {
        var comm = new Dictionary<string, object?>
        {
            ["format"] = "json"
        };

        if (HasCookie)
        {
            comm["ct"] = 11;
            comm["cv"] = 14090008;
            comm["v"] = 14090008;
            comm["chid"] = "10003505";
            comm["tmeAppID"] = "qqmusic";
            comm["qq"] = _uin;
            comm["uin"] = _uin;
            comm["authst"] = ReadCookie("qm_keyst", "https://u.y.qq.com")
                              ?? ReadCookie("qqmusic_key", "https://u.y.qq.com")
                              ?? string.Empty;
            comm["tmeLoginType"] = _loginType;
            var openId = ReadCookie("wxopenid", "https://u.y.qq.com");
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
        => PostJsonAsync(PublicEnvelope(module, method, param), ct);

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
    public async Task<List<TrackItem>> GetRadarSongsAsync(int page = 1, IReadOnlyList<long>? seeds = null, IReadOnlyList<long>? favSongs = null, CancellationToken ct = default)
    {
        var result = new List<TrackItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            var param = new Dictionary<string, object?>
            {
                ["Page"] = page,
                ["ReqType"] = 0,
                ["FavSongs"] = favSongs?.ToArray() ?? Array.Empty<long>(),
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

    /// <summary>歌手专辑列表（匿名可用，支持自动分页拉全量专辑）。</summary>
    public async Task<List<AlbumItem>> GetArtistAlbumsAsync(string singerMid, int count = 500, CancellationToken ct = default)
    {
        var result = new List<AlbumItem>();
        if (string.IsNullOrEmpty(singerMid))
            return result;

        int maxItems = Math.Clamp(count, 1, 800);
        const int pageSize = 80;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            for (int begin = 0; begin < maxItems && !ct.IsCancellationRequested; begin += pageSize)
            {
                int fetch = Math.Min(pageSize, maxItems - begin);
                var param = new Dictionary<string, object?>
                {
                    ["singerMid"] = singerMid,
                    ["order"] = 0,
                    ["begin"] = begin,
                    ["num"] = fetch,
                    ["songNumTag"] = 1,
                    ["singerID"] = 0
                };

                using var doc = await PostWebPublicAsync("music.musichallAlbum.AlbumListServer", "GetAlbumList", param, ct);

                int total = 0;
                if (doc.RootElement.TryGetProperty("req_1", out var req1El)
                    && req1El.ValueKind == JsonValueKind.Object
                    && req1El.TryGetProperty("data", out var dataEl)
                    && dataEl.ValueKind == JsonValueKind.Object)
                    total = GetInt(dataEl, "total");

                int rawCount = 0;
                int addedInPage = 0;
                foreach (var al in Children(doc.RootElement, "req_1", "data", "albumList"))
                {
                    rawCount++;
                    var albumMid = GetString(al, "albumMid");
                    var albumName = GetString(al, "albumName");
                    if (string.IsNullOrEmpty(albumMid) || string.IsNullOrEmpty(albumName))
                        continue;
                    if (!seen.Add(albumMid))
                        continue;

                    long publishMs = 0;
                    var publishDate = GetString(al, "publishDate");
                    if (DateTimeOffset.TryParse(publishDate, out var parsed))
                        publishMs = parsed.ToUnixTimeMilliseconds();

                    addedInPage++;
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

                if (rawCount < fetch || addedInPage == 0)
                    break;
                if (total > 0 && begin + rawCount >= total)
                    break;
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
            using var doc = await PostAndroidAsync("music.musicasset.AlbumFavRead", "GetAlbumFavInfo",
                new { uin = EncUin, offset = 0, size = limit }, ct);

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

    /// <summary>
    /// 我的听歌排行：最近播放里按累计次数排序。
    /// QQ 没有公开的"周榜/总榜"接口，所以这里用服务端返回的 listenCnt（累计次数）近似。
    /// </summary>
    public async Task<List<(TrackItem Track, int ListenCount)>> GetListenRankAsync(int take = 20, CancellationToken ct = default)
    {
        var result = new List<(TrackItem, int)>();
        if (!HasCookie)
            return result;

        try
        {
            var param = new Dictionary<string, object?>
            {
                ["requestCnt"] = 200,
                ["type"] = 2,
                ["updateTime"] = 0,
                ["lastTime"] = 0
            };

            using var doc = await PostPublicAsync("music.musicasset.PlayRecentlyRead", "GetPlayRecentlyInfo", param, ct);
            if (!TryPath(doc.RootElement, out var data, "req_1", "data", "data"))
                return result;

            foreach (var row in Children(data, "songList"))
            {
                if (!row.TryGetProperty("track", out var t))
                    continue;

                var track = MapSong(t);
                if (track == null)
                    continue;

                result.Add((track, GetInt(row, "listenCnt")));
            }
        }
        catch
        {
        }

        return result
            .OrderByDescending(x => x.Item2)
            .Take(Math.Max(1, take))
            .ToList();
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

    private async Task<JsonDocument> PostJsonAsync(object body, CancellationToken ct, HttpClient? client = null, bool noReplay = false)
    {
        var json = JsonSerializer.Serialize(body);
        using var request = new HttpRequestMessage(HttpMethod.Post, MusicuUrl);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (noReplay) request.Options.Set(ProxyFallbackHttpHandler.NoReplay, true);
        using var resp = await (client ?? _http).SendAsync(request, ct);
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
        lock (_sessionLock)
        {
            InvalidateScan();
            _http.Dispose();
            _sharedHandler?.Dispose();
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
