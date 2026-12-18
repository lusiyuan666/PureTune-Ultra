using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    internal void StartAtLogin()
    {
        if (!_settings.ShowAtLogin) { StartInTray(); return; }
        Show();
        RestoreLastPlaybackState();
        if (_settings.ResumeAtLogin) _ = ResumeAfterBackgroundStartupAsync();
    }

    private void ResumeLogin_Click(object sender, RoutedEventArgs e)
    {
        _settings.ResumeAtLogin = ResumeLogin.IsChecked == true;
        AppSettingsService.SaveAsync(_settings);
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);
    private bool GameForeground()
    {
        // Windows QUNS_RUNNING_D3D_FULL_SCREEN is only a hint. Never suspend a visible monitor on this signal alone.
        return !IsActive && SHQueryUserNotificationState(out int state) == 0 && state == 3;
    }

    private static string BufferInfo(string directory)
    {
        var drive = new DriveInfo(Path.GetPathRoot(directory)!);
        if (drive.DriveType != DriveType.Fixed || drive.AvailableFreeSpace < 256L * 1024 * 1024)
            throw new IOException("请使用至少有 256 MiB 可用空间的本机固定磁盘");
        return $"下首预缓冲 · {directory} · 可用 {drive.AvailableFreeSpace / 1073741824d:F1} GiB";
    }

    private async void BufferFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = "";
        if (sender is not Button { Tag: "reset" })
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "只移动后续临时预缓冲，保留原曲库与配置" };
            if (dialog.ShowDialog(this) != true) return;
            path = Path.Combine(dialog.FolderName, "PureTune-Temp");
        }
        try
        {
            var target = path.Length == 0 ? AppPaths.AudioTempDirectory : path;
            string result = await Task.Run(() =>
            {
                var message = BufferInfo(target);
                Directory.CreateDirectory(target);
                using var probe = new FileStream(Path.Combine(target, $"{Guid.NewGuid():N}.tmp"),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose);
                return message;
            });
            if (_isReallyExiting) return;
            _settings.BufferDirectory = BackgroundAudioBuffer.DirectoryOverride = path;
            AppSettingsService.SaveAsync(_settings);
            DiagnosticsText.Text = result;
        }
        catch (Exception ex) { ShowToast("未更改预缓冲目录 · " + ex.Message); }
    }

    private async void Diagnostics_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        button.IsEnabled = false;
        try
        {
            using var process = Process.GetCurrentProcess();
            var before = process.TotalProcessorTime;
            var watch = Stopwatch.StartNew();
            DiagnosticsText.Text = "正在采样…";
            await Task.Delay(1000);
            process.Refresh();
            var cpu = (process.TotalProcessorTime - before).TotalSeconds / watch.Elapsed.TotalSeconds / Environment.ProcessorCount;
            var (bytes,hits,misses) = _imageCache.Statistics();
            string path;
            try { path = await Task.Run(() => BufferInfo(BackgroundAudioBuffer.Location)); }
            catch { path = "临时目录暂不可用，缓冲失败时回退流式播放"; }
            DiagnosticsText.Text = $"进程 CPU {cpu:P2} · 工作集 {process.WorkingSet64 / 1048576d:F1} MiB · 私有提交 {process.PrivateMemorySize64 / 1048576d:F1} MiB\n" +
                $"封面内存缓存 {bytes/1048576d:F2} MiB · 查询命中 {hits}/{hits + misses}（{(double)hits/Math.Max(1,hits+misses):P0}）\n" +
                path + "\n" + (_lastUpdateDetails ?? "本次启动尚未检查更新");
        }
        catch (Exception) { DiagnosticsText.Text = "本次采样暂不可用"; }
        finally { button.IsEnabled = true; }
    }
    private string? _lastUpdateDetails;
}
