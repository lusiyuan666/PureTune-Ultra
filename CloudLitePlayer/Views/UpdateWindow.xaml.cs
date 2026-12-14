using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Views;

public partial class UpdateWindow : Window
{
    private readonly UpdateOffer _offer;
    private readonly UpdateSession _session;
    private CancellationTokenSource? _transfer;
    private bool _installing, _done;

    internal UpdateWindow(UpdateOffer offer, UpdateSession session)
    {
        InitializeComponent();
        _offer = offer;
        _session = session;
        var item = offer.Item;
        Title = "软件更新 · " + BuildInfo.Product;
        Headline.Text = $"发现新版本 v{item.Version}";
        Summary.Text = $"{item.Channel}   ·   {item.PublishedAt.ToLocalTime():yyyy-MM-dd HH:mm}   ·   {item.Size / 1048576d:F1} MB";
        Notes.Text = item.Notes;
        Skip.IsEnabled = !item.Force;
        Status.Text = offer.RequiresManual ? $"本次更新最低需要 v{item.MinVersion}，请查看详情获取完整安装包。" :
            "下载并验证成功后，将保存播放进度、退出播放器并自动重启。";
        Install.IsEnabled = !offer.RequiresManual;
        Closing += (_, e) =>
        {
            if (_transfer == null) return;
            e.Cancel = true;
            if (!_installing) _transfer.Cancel();
        };
    }

    private void Later_Click(object sender, RoutedEventArgs e)
    {
        if (_transfer == null) Close();
        else if (!_installing) _transfer.Cancel();
    }

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(UpdateConfig.DirectoryPath);
            File.WriteAllText(UpdateConfig.SkipFile(_offer.Item.Channel), _offer.Item.Version);
            Close();
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void Details_Click(object sender, RoutedEventArgs e) => Open(_offer.Details);
    private void Log_Click(object sender, RoutedEventArgs e) => Open(UpdateConfig.LogPath);
    private void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch { Status.Text = "无法打开 " + target; }
    }

    private void Fail(Exception ex)
    {
        Status.Text = ex is Win32Exception { NativeErrorCode: 1223 }
            ? "已取消授权或安装。已清理安装包，可重试。" : UpdateFeed.Explain(ex);
        LogButton.Visibility = Visibility.Visible;
        UpdateConfig.Log($"v{_offer.Item.Version} {ex.GetType().Name} {Status.Text}");
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_transfer != null || _done || _offer.RequiresManual) return;
        var item = _offer.Item;
        using var cancel = _transfer = new CancellationTokenSource();
        var token = cancel.Token;
        string stem = Path.Combine(UpdateConfig.DirectoryPath, item.Sha256.ToLowerInvariant());
        string partial = stem + ".part", package = stem + ".exe";
        Install.IsEnabled = Skip.IsEnabled = false;
        Later.Content = "取消下载";
        LogButton.Visibility = Visibility.Collapsed;
        Status.Text = "正在连接 GitHub…";
        Bar.Value = 0;
        bool downloading = true;
        try
        {
            UpdateConfig.Log("开始下载 v" + item.Version);
            var report = new Progress<Transfer>(p =>
            {
                if (!downloading || token.IsCancellationRequested) return;
                Bar.Value = (double)p.Received / p.Length;
                var seconds = (p.Length - p.Received) / Math.Max(1, p.BytesPerSecond);
                Status.Text = $"{Bar.Value:P0}  ·  {p.Received / 1048576d:F1} MB  ·  {p.BytesPerSecond / 1048576:F2} MB/s  ·  约剩 {Math.Ceiling(seconds)} 秒";
            });
            await UpdatePackage.Download(UpdateFeed.Client, item, partial, report, token);
            downloading = false;
            Bar.Value = 1;
            Bar.IsIndeterminate = true;
            Later.Content = "取消";
            Status.Text = "正在校验 SHA-256…";
            token.ThrowIfCancellationRequested();
            File.Move(partial, package, true);
            await using var locked = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
            await UpdatePackage.CheckHash(locked, item, token);
            Status.Text = "正在验证 Windows 数字签名和发布者…";
            await Task.Run(() => UpdatePackage.CheckPublisher(package, _offer.Signer), token);
            token.ThrowIfCancellationRequested();
            _installing = true;
            Later.IsEnabled = false;
            bool reboot = await _session.InstallAsync(_offer, package, text => Status.Text = text);
            Status.Text = reboot ? "安装完成，请重启 Windows。" : "更新完成，已重新启动播放器。";
            _done = true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Status.Text = "已取消下载，临时文件已清理。";
            UpdateConfig.Log("已取消下载");
        }
        catch (Exception ex)
        {
            Fail(ex);
            if (File.Exists(partial)) Status.Text += " 已保留下载进度，可断点续传。";
        }
        finally
        {
            downloading = false;
            _installing = false;
            _transfer = null;
            UpdatePackage.Discard(package);
            if (token.IsCancellationRequested) UpdatePackage.Discard(partial);
            Bar.IsIndeterminate = false;
            Install.Content = _done ? "已完成" : "重试";
            Later.Content = _done ? "完成" : "稍后";
            Later.IsEnabled = true;
            Install.IsEnabled = !_done;
            Skip.IsEnabled = !_done && !item.Force;
        }
    }
}
