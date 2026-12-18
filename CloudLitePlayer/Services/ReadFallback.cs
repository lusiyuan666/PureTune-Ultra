using System.Net;
using System.Net.Http;
namespace CloudLitePlayer.Services;

// Only explicit queries may be replayed. Login, audio, telemetry and edits never opt in.
internal sealed class ReadFallback : DelegatingHandler
{
    internal static volatile bool Enabled;
    private readonly HttpMessageInvoker _direct;
    private readonly bool _art;
    internal ReadFallback(HttpMessageHandler primary, HttpMessageHandler? direct = null, bool art = false) : base(primary)
    {
        _direct = new(direct ?? new HttpClientHandler
        {
            UseCookies = false, AllowAutoRedirect = false, UseProxy = false, AutomaticDecompression = DecompressionMethods.All
        });
        _art = art;
    }

    internal static bool Query(HttpRequestMessage request, bool art)
    {
        if (request.RequestUri is not { Scheme: "https", IsDefaultPort: true, UserInfo: "" } uri) return false;
        if (request.Method == HttpMethod.Get)
            return art ? uri.Host.EndsWith(".music.126.net", StringComparison.OrdinalIgnoreCase)
                          || uri.Host is "y.gtimg.cn" or "y.qq.com" or "qpic.y.qq.com"
                       : uri.Host == "c.y.qq.com" && uri.AbsolutePath == "/splcloud/fcgi-bin/smartbox_new.fcg";
        return request.Method == HttpMethod.Post && uri.Host is "music.163.com" or "interfacepc.music.163.com"
            && uri.AbsolutePath is "/weapi/v1/cloud/get" or "/weapi/user/playlist" or "/weapi/v6/playlist/detail"
            or "/weapi/song/lyric/v1" or "/weapi/cloudsearch/get/web" or "/eapi/cloudsearch/pc" or "/weapi/search/suggest/web";
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (!Enabled || !Query(request, _art)) return await base.SendAsync(request, ct).ConfigureAwait(false);
        using var retry = new HttpRequestMessage(request.Method, request.RequestUri);
        foreach (var h in request.Headers)
            if (!h.Key.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) && h.Key != "Authorization")
                retry.Headers.TryAddWithoutValidation(h.Key, h.Value);
        if (request.Content != null)
        {
            retry.Content = new ByteArrayContent(await request.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            foreach (var h in request.Content.Headers) retry.Content.Headers.TryAddWithoutValidation(h.Key, h.Value);
        }
        try
        {
            var response = await base.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.ProxyAuthenticationRequired || !Enabled) return response;
            response.Dispose();
        }
        catch (HttpRequestException ex) when (Enabled && ex.HttpRequestError is
            HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.ProxyTunnelError) { }
        ct.ThrowIfCancellationRequested();
        if (!Enabled) throw new HttpRequestException("已关闭直连回退");
        return await _direct.SendAsync(retry, ct).ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _direct.Dispose();
        base.Dispose(disposing);
    }
}
