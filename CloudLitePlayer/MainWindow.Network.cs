using System.Net;
using System.Net.Http;
using System.Windows;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private void OnProxyFailure() => Dispatcher.InvokeAsync(() =>
    {
        if (_isReallyExiting || ReadFallback.Enabled) return;
        NetworkResult.Text = "系统代理拒绝连接。检查代理设置，或在网络允许时临时启用只读回退。";
        if (IsActive && !PlaybackVisualsSuspended) ShowToast("代理连接失败，可在设置中选择「仅本次运行」只读回退");
    });

    private void DirectOnce_Click(object sender, RoutedEventArgs e)
    {
        ReadFallback.Enabled = _settings.AllowDirectReads || DirectOnce.IsChecked == true;
        NetworkResult.Text = ReadFallback.Enabled
            ? "仅本次运行允许部分只读查询及封面直连，请重试之前的操作。"
            : "已恢复跟随系统代理。";
    }

    private async void NetworkTest_Click(object sender, RoutedEventArgs e)
    {
        if (!NetworkTest.IsEnabled) return;
        NetworkTest.IsEnabled = false;
        NetworkResult.Text = "正在检查系统网络…";
        var ct = _updateLifetime.Token;
        try
        {
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
                { Timeout = TimeSpan.FromSeconds(6) };
            async Task<string> Check(string address)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Head, address);
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                    return response.StatusCode switch
                    {
                        HttpStatusCode.ProxyAuthenticationRequired => "代理需要认证",
                        HttpStatusCode.TooManyRequests => "服务器限流",
                        _ when (int)response.StatusCode < 400 => "连接正常",
                        _ => $"已连接，HTTP {(int)response.StatusCode}"
                    };
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
                {
                    return ReadFallback.Explain(error);
                }
            }
            var results = await Task.WhenAll(Check("https://music.163.com/"), Check("https://c.y.qq.com/"));
            if (ct.IsCancellationRequested) return;
            string qq = _qq.NeedsLogin ? "需要重新登录" : !_qq.HasCookie ? "未登录" : _qq.IsVip ? "有会员记录" : "有登录记录";
            var user = _api.CurrentUser;
            string ne = !user.IsLoggedIn ? "未登录" : user.VipType > 0 ? "有会员记录" : "有登录记录";
            NetworkResult.Text = $"网易云 · {results[0]} · {ne}\nQQ 音乐 · {results[1]} · {qq}\n仅检测站点连通性，播放权限以歌曲实际返回为准。";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!ct.IsCancellationRequested) NetworkResult.Text = "网络检查失败，请稍后重试";
        }
        finally { NetworkTest.IsEnabled = true; }
    }
}
