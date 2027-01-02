using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CloudLitePlayer.Services;

public sealed partial class QQMusicApiClient
{
    private sealed record Renewal(string Key, string Token, string OpenId, string UnionId, long Created);
    private readonly string? _sessionDirectory;
    private readonly HttpClient _renewHttp;
    private readonly object _renewLock = new();
    private readonly SemaphoreSlim _renewGate = new(1, 1);
    private CancellationTokenSource _loginChanged = new();
    private Renewal? _renewal;
    private long _nextRefresh, _lastRenewed;
    private bool _keepSignedIn = true;
    internal bool KeepSignedIn
    {
        get { lock (_renewLock) return _keepSignedIn; }
        set
        {
            lock (_renewLock)
            {
                if (_keepSignedIn == value) return;
                _keepSignedIn = value;
                if (!value)
                {
                    _loginChanged.Cancel();
                    _loginChanged.Dispose();
                    _loginChanged = new();
                }
            }
        }
    }

    private string MusicKey => ReadCookie("qm_keyst", MusicuUrl) ?? ReadCookie("qqmusic_key", MusicuUrl) ?? "";
    private string RenewalPath => Path.Combine(_sessionDirectory!, "qq_renewal.bin");
    private byte[] RenewalScope() => SHA256.HashData(Encoding.UTF8.GetBytes(
        $"PureTune/QQ/session/{_loginType}/{_uin}/{MusicKey}"));

    private Renewal? ReadRenewal(JsonElement data, Renewal? prior = null)
    {
        string Field(string field, string cookie, string? fallback) =>
            GetString(data, field) is { Length: > 0 } value ? value :
            fallback ?? ReadCookie(cookie, MusicuUrl) ?? "";
        string token = Field("refresh_token", _loginType == 2 ? "psrf_qqrefresh_token" : "refresh_token",
            prior?.Token);
        if (token.Length == 0 && prior == null) token = ReadCookie("refresh_token", MusicuUrl) ?? "";
        string key = Field("refresh_key", "refresh_key", prior?.Key);
        if (key.Length == 0 && token.Length == 0) return null;
        long created = GetLong(data, "musickeyCreateTime");
        if (created > 100000000000) created /= 1000;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (created > now || created <= 0 && prior != null) created = now;
        return new(key, token, Field("openid", "wxopenid", prior?.OpenId),
            Field("unionid", "wxunionid", prior?.UnionId), created);
    }

    private void SetMusicKey(string key)
    {
        if (key.Length == 0) return;
        var first = new Cookie("qm_keyst", key, "/", ".qq.com");
        var second = new Cookie("qqmusic_key", key, "/", ".qq.com");
        first.Secure = second.Secure = true;
        var validated = new CookieContainer();
        validated.Add(first);
        validated.Add(second);
        foreach (Cookie c in _cookies.GetCookies(new Uri(MusicuUrl)))
            if (c.Name is "qm_keyst" or "qqmusic_key") c.Expired = true;
        _cookies.Add(first);
        _cookies.Add(second);
    }

    private void RestoreRenewal()
    {
        if (_sessionDirectory == null || !HasCookie) return;
        try
        {
            var file = new FileInfo(RenewalPath);
            if (!file.Exists || file.Length is <= 0 or > 65536 || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            byte[] raw = ProtectedData.Unprotect(File.ReadAllBytes(file.FullName), RenewalScope(), DataProtectionScope.CurrentUser);
            try
            {
                var item = JsonSerializer.Deserialize<Renewal>(raw);
                if (item is { Key: not null, Token: not null, OpenId: not null, UnionId: not null } &&
                    (item.Key.Length > 0 || item.Token.Length > 0)) _renewal = item;
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or JsonException) { }
    }

    private void ForgetRenewal()
    {
        if (_sessionDirectory == null) return;
        try { File.Delete(RenewalPath); File.Delete(RenewalPath + ".tmp"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void SaveRenewal()
    {
        if (_renewal == null) { ForgetRenewal(); return; }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(_renewal);
        try
        {
            var encrypted = ProtectedData.Protect(bytes, RenewalScope(), DataProtectionScope.CurrentUser);
            File.WriteAllBytes(RenewalPath + ".tmp", encrypted);
            File.Move(RenewalPath + ".tmp", RenewalPath, true);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    // A renewal rotates credentials for the same identity. Do not invalidate queues or pending playlist edits.
    internal async Task<bool> TryRefreshSessionAsync(bool force, CancellationToken ct = default)
    {
        long generation = LoginGeneration;
        CancellationToken changed;
        lock (_renewLock)
        {
            if (!_keepSignedIn || _renewal == null || !HasCookie) return false;
            changed = _loginChanged.Token;
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, changed);
        var token = lifetime.Token;
        try { await _renewGate.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        bool Current() => generation == LoginGeneration && !token.IsCancellationRequested && _keepSignedIn;
        try
        {
            string payload;
            long id;
            lock (_renewLock)
            {
                if (!Current() || _renewal is not { } r || !HasCookie ||
                    !long.TryParse(NormalizeUin(_uin), out id) || id <= 0) return false;
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (_lastRenewed != 0 && now - _lastRenewed is >= 0 and < 60) return true;
                if (now < _nextRefresh || !force && now - r.Created < 12 * 3600) return false;
                var comm = new Dictionary<string, object>
                {
                    ["tmeAppID"] = "qqmusic", ["tmeLoginType"] = _loginType, ["ct"] = 11, ["cv"] = 14090008,
                    ["v"] = 14090008, ["format"] = "json", ["uin"] = id.ToString(), ["qq"] = id.ToString(), ["authst"] = MusicKey
                };
                var args = new Dictionary<string, object>
                {
                    ["musicid"] = id, ["musickey"] = MusicKey, ["refresh_key"] = r.Key.Length == 0 ? r.Token : r.Key,
                    ["loginMode"] = _loginType, ["strAppid"] = _loginType == 1 ? WxAppId : "716027609"
                };
                if (r.Token.Length > 0) args["refresh_token"] = r.Token;
                if (r.OpenId.Length > 0) args["openid"] = r.OpenId;
                if (r.UnionId.Length > 0) args["unionid"] = r.UnionId;
                if (_loginType == 1 && r.OpenId.Length > 0) comm["openid"] = r.OpenId;
                payload = JsonSerializer.Serialize(new { comm, req_1 = new
                    { module = "music.login.LoginServer", method = "Login", param = args } });
                _nextRefresh = now + 180;
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, MusicuUrl)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            request.Headers.Referrer = _http.DefaultRequestHeaders.Referrer;
            request.Headers.UserAgent.ParseAdd(_http.DefaultRequestHeaders.UserAgent.ToString());
            using var response = await _renewHttp.SendAsync(request, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.TryGetProperty("code", out var code) && (!code.TryGetInt32(out var rc) || rc != 0) ||
                !root.TryGetProperty("req_1", out var req) || !req.TryGetProperty("code", out var result) ||
                !result.TryGetInt32(out int status) || status != 0 || !req.TryGetProperty("data", out var data) ||
                GetString(data, "musickey") is not { Length: > 0 } newKey ||
                data.TryGetProperty("musicid", out _) && GetLong(data, "musicid") != id) return false;
            lock (_renewLock)
            {
                if (!Current() || _renewal == null || !HasCookie) return false;
                SetMusicKey(newKey);
                _renewal = ReadRenewal(data, _renewal);
                _lastRenewed = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                _nextRefresh = _verifiedAt = 0;
                NeedsLogin = false;
                PersistCookies();
                return true;
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or
            OperationCanceledException or JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            return false;
        }
        finally { _renewGate.Release(); }
    }
}
