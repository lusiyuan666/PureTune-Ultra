using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using CloudLitePlayer.Views;

namespace CloudLitePlayer.Services;

// Run the same WPF binary under a separate name. The update window owns its own
// message loop and cannot hold the installed launcher or its runtime image open.
internal sealed class UpdateSession(int parentId, string id, string installDir)
{
    private const string Gate = @"Local\PureTune.Ultra.Update";
    private const string Wake = Gate + ".Show";
    private static string RequestPath(string key) => Path.Combine(UpdateConfig.DirectoryPath, key + ".offer");
    private static string WorkerPath => Path.Combine(UpdateConfig.DirectoryPath, "PureTuneUpdate-" + BuildInfo.Version + ".exe");
    private string Launcher => Path.Combine(installDir, "PureTune.exe");

    // After a successful update the original player is gone before the
    // worker exits. Reclaim only old copies of our own single-file worker.
    internal static void CleanupWorkers()
    {
        try
        {
            if (!Directory.Exists(UpdateConfig.DirectoryPath)) return;
            foreach (var file in Directory.EnumerateFiles(UpdateConfig.DirectoryPath, "PureTuneUpdate-*.exe"))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                if (stem.StartsWith("PureTuneUpdate-", StringComparison.Ordinal) &&
                    Version.TryParse(stem["PureTuneUpdate-".Length..], out var version) &&
                    version.ToString() != BuildInfo.Version)
                    UpdatePackage.Discard(file);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static async Task OpenAsync(UpdateOffer offer, Action<string> shutdown, CancellationToken lifetime)
    {
        if (EventWaitHandle.TryOpenExisting(Wake, out var existing))
        {
            using (existing) existing.Set();
            return;
        }
        string key = Guid.NewGuid().ToString("N");
        string root = Path.GetDirectoryName(AppPaths.ExecutablePath!)!;
        var exit = new EventWaitHandle(false, EventResetMode.AutoReset, Gate + key);
        var dispatcher = Application.Current.Dispatcher;
        string staging = WorkerPath + "." + key + ".tmp";
        try
        {
            Directory.CreateDirectory(UpdateConfig.DirectoryPath);
            await File.WriteAllBytesAsync(RequestPath(key), JsonSerializer.SerializeToUtf8Bytes(offer.Source), lifetime);
            var start = new ProcessStartInfo { UseShellExecute = false, WorkingDirectory = UpdateConfig.DirectoryPath };
            if (string.Equals(BuildInfo.Get("SingleFile"), "true", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Run(() =>
                {
                    File.Copy(Environment.ProcessPath!, staging);
                    File.Move(staging, WorkerPath, true);
                }, lifetime);
                start.FileName = WorkerPath;
            }
            else start.FileName = Environment.ProcessPath!; // Framework-dependent developer builds.
            foreach (var arg in new[] { "--update-window", key, Environment.ProcessId.ToString(), root, offer.Item.Channel,
                         "--data-dir", AppPaths.DataDirectory }) start.ArgumentList.Add(arg);
            lifetime.ThrowIfCancellationRequested();
            var worker = Process.Start(start) ?? throw new UpdateError("无法启动更新进程。");
            var reg = ThreadPool.RegisterWaitForSingleObject(exit, (_, _) =>
            {
                if (!lifetime.IsCancellationRequested) dispatcher.BeginInvoke(() => shutdown(key));
            }, null, Timeout.Infinite, true);
            _ = ObserveWorkerAsync(worker, reg, exit, key);
        }
        catch
        {
            exit.Dispose();
            UpdatePackage.Discard(staging);
            UpdatePackage.Discard(RequestPath(key));
            throw;
        }
    }

    private static async Task ObserveWorkerAsync(Process worker, RegisteredWaitHandle reg, EventWaitHandle exit, string key)
    {
        try { await worker.WaitForExitAsync().ConfigureAwait(false); }
        finally
        {
            reg.Unregister(null);
            worker.Dispose();
            exit.Dispose();
            UpdatePackage.Discard(RequestPath(key));
            UpdatePackage.Discard(WorkerPath);
        }
    }

    internal static void StartWindow(App app, string[] args)
    {
        app.ShutdownMode = ShutdownMode.OnMainWindowClose;
        try
        {
            if (args.Length != 7 || !Guid.TryParseExact(args[1], "N", out _) ||
                !int.TryParse(args[2], out int pid) || pid <= 0 || !Path.IsPathFullyQualified(args[3]) ||
                !UpdateConfig.Channels.Contains(args[4]) || args[5] != "--data-dir") throw new UpdateError("更新请求无效。");
            var gate = new Mutex(false, Gate, out bool created);
            if (!created)
            {
                gate.Dispose();
                if (EventWaitHandle.TryOpenExisting(Wake, out var other)) { using (other) other.Set(); }
                app.Shutdown();
                return;
            }
            var path = RequestPath(args[1]);
            if (new FileInfo(path).Length > 110000) throw new UpdateError("更新请求过大。");
            var source = JsonSerializer.Deserialize<SignedFeed>(File.ReadAllBytes(path)) ?? throw new JsonException();
            File.Delete(path);
            var offer = UpdateFeed.Verify(source, args[4]);
            UpdateFeed.AcceptPublished(offer.Item, BuildInfo.Version, UpdateConfig.DirectoryPath);
            if (offer.Signer == UpdateFeed.VersionOnly) throw new UpdateError("此版本仅提供手动安装。");
            if (!UpdateFeed.Available(offer.Item, BuildInfo.Version)) throw new UpdateError("此版本无需更新。");
            var window = new UpdateWindow(offer, new UpdateSession(pid, args[1], Path.GetFullPath(args[3])));
            var wake = new EventWaitHandle(false, EventResetMode.AutoReset, Wake);
            var reg = ThreadPool.RegisterWaitForSingleObject(wake, (_, _) => app.Dispatcher.BeginInvoke(() =>
            {
                window.WindowState = WindowState.Normal;
                window.Activate();
            }), null, Timeout.Infinite, false);
            window.Closed += (_, _) => { reg.Unregister(null); wake.Dispose(); gate.Dispose(); };
            app.MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            UpdateConfig.Log("更新窗口 " + UpdateFeed.Explain(ex));
            MessageBox.Show(UpdateFeed.Explain(ex), BuildInfo.Product);
            app.Shutdown(1);
        }
    }

    private async Task StopPlayer()
    {
        Process? player;
        try { player = Process.GetProcessById(parentId); }
        catch (ArgumentException) { return; }
        using (player)
        {
            if (player.HasExited) return;
            if (EventWaitHandle.TryOpenExisting(Gate + id, out var exit))
            {
                using (exit) exit.Set();
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(18));
                try { await player.WaitForExitAsync(limit.Token); return; }
                catch (OperationCanceledException) { }
            }
            throw new UpdateError("播放器尚未退出，请从系统托盘手动退出后重试。");
        }
    }

    private async Task VerifyInstallation(string version)
    {
        string file = Path.Combine(installDir, "version.json");
        if (!File.Exists(file) || !File.Exists(Launcher))
            throw new UpdateError("未找到安装记录，请在原目录使用完整安装包。");
        using var meta = JsonDocument.Parse(await File.ReadAllBytesAsync(file));
        var entry = meta.RootElement;
        string data = Path.GetFullPath(entry.GetProperty("Data").GetString()!, installDir);
        if (!Path.TrimEndingDirectorySeparator(data).Equals(Path.TrimEndingDirectorySeparator(AppPaths.DataDirectory),
                StringComparison.OrdinalIgnoreCase))
            throw new UpdateError("当前数据目录与安装记录不一致，为保护数据已停止。");
        if (entry.GetProperty("Product").GetString() != "PureTune" ||
            entry.GetProperty("Version").GetString() != version ||
            UpdateFeed.Number(FileVersionInfo.GetVersionInfo(Launcher).FileVersion!) != UpdateFeed.Number(version))
            throw new UpdateError("安装记录与程序版本不匹配，请核对安装目录。");
        await using var stream = File.OpenRead(Launcher);
        var hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream));
        if (!hash.Equals(entry.GetProperty("SHA256").GetString(), StringComparison.OrdinalIgnoreCase))
            throw new UpdateError("播放器文件校验失败，请使用完整安装包修复。");
    }

    private bool NeedsElevation()
    {
        try
        {
            using var probe = new FileStream(Path.Combine(installDir, Path.GetRandomFileName()),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return false;
        }
        catch (UnauthorizedAccessException) { return true; }
    }

    internal async Task<bool> InstallAsync(UpdateOffer offer, string path, Action<string> stage,
        Action beginInstall, CancellationToken token)
    {
        if (offer.RequiresManual || !UpdateFeed.Available(offer.Item, BuildInfo.Version))
            throw new UpdateError("当前版本不适用于此更新。");
        // Do not release this handle between verification and installer exit.
        await using var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
        var target = Path.Combine(UpdateConfig.DirectoryPath, offer.Item.Sha256.ToLowerInvariant() + ".exe");
        path = UpdatePackage.FinalPath(locked);
        if (!string.Equals(path, Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
            throw new UpdateError("安装包不在指定的更新目录中。");
        await UpdatePackage.VerifyReleaseAsync(locked, offer, token);
        UpdateFeed.AcceptPublished(offer.Item, BuildInfo.Version, UpdateConfig.DirectoryPath);
        UpdateConfig.Log("安装包校验通过 v" + offer.Item.Version);
        await VerifyInstallation(BuildInfo.Version);
        if (UpdateFeed.Number(FileVersionInfo.GetVersionInfo(path).FileVersion ?? "") != UpdateFeed.Number(offer.Item.Version))
            throw new UpdateError("安装包版本与清单不一致。");
        var info = new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = installDir };
        if (NeedsElevation()) info.Verb = "runas";
        foreach (var arg in new[] { "/VERYSILENT", "/UPGRADE", "/KEEPDATA", "/NOLAUNCH",
                     "/INAPP=" + offer.Item.Version, "/DIR=" + installDir,
                     "/LOG=" + Path.Combine(AppPaths.DataDirectory, "Logs", "update-install.log") })
            info.ArgumentList.Add(arg);
        if (offer.Item.Force && UpdateFeed.Number(offer.Item.Version) < UpdateFeed.Number(BuildInfo.Version))
            info.ArgumentList.Add("/allow-downgrade");
        token.ThrowIfCancellationRequested();
        beginInstall();
        stage("正在保存播放进度并等待播放器退出…");
        await StopPlayer();
        stage("正在原目录覆盖安装，保留配置和曲库…");
        int code;
        try
        {
            UpdateFeed.AcceptPublished(offer.Item, BuildInfo.Version, UpdateConfig.DirectoryPath);
            UpdatePackage.FinalPath(locked);
            using var installer = Process.Start(info) ?? throw new UpdateError("无法启动安装程序。");
            await installer.WaitForExitAsync();
            code = installer.ExitCode;
            if (code is 1223 or 2) throw new System.ComponentModel.Win32Exception(1223);
            if (code is not (0 or 3010))
                throw new UpdateError($"安装未完成（{code}），请检查权限并关闭其他播放器实例后重试。");
            stage("正在核对安装后的版本和程序文件…");
            await VerifyInstallation(offer.Item.Version);
            UpdateConfig.Log("安装验证通过 v" + offer.Item.Version);
        }
        catch
        {
            // Restart only if the original installation is still intact.
            try
            {
                await VerifyInstallation(BuildInfo.Version);
                Restart();
            }
            catch (Exception error) { UpdateConfig.Log("恢复播放器 " + UpdateFeed.Explain(error)); }
            throw;
        }
        if (code == 3010) return true;
        Restart();
        return false;
    }

    internal void Restart()
    {
        var launch = new ProcessStartInfo(Launcher) { UseShellExecute = false, WorkingDirectory = installDir };
        launch.ArgumentList.Add("--data-dir");
        launch.ArgumentList.Add(AppPaths.DataDirectory);
        launch.ArgumentList.Add("--after-update");
        launch.ArgumentList.Add(id);
        if (Process.Start(launch) is not { } process) throw new UpdateError("请手动启动播放器。");
        process.Dispose();
    }
}
