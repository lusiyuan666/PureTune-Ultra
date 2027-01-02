using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

public partial class App : Application
{
    public const string ShowInstanceMessageName = "PureTune_ShowExistingInstance_v1";
    private const string SingleInstanceMutexName = @"Local\PureTune_SingleInstance_Mutex_v1";
    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);

    private static readonly string CrashLogPath = Path.Combine(AppPaths.DataDirectory, "crash.log");

    internal DisplayRenderGuard? DisplayGuard { get; private set; }
    internal void WatchStandardWindow() => DisplayGuard ??= new DisplayRenderGuard(this);

    private Mutex? _singleInstanceMutex;
    private DateTime _lastNotifyUtc = DateTime.MinValue;

    protected override void OnStartup(StartupEventArgs e)
    {
        // The native setup starts a private runtime before committing an upgrade.
        // Exit before acquiring the user mutex or starting a player session.
        if (e.Args is ["--setup-check", "--data-dir", var probe])
        {
            base.OnStartup(e);
            bool isolated = string.Equals(Path.GetFullPath(probe), AppPaths.DataDirectory,
                StringComparison.OrdinalIgnoreCase);
            // --data-dir alone can mask a failed launcher's path check.
            var entry = Environment.GetEnvironmentVariable("PURETUNE_LAUNCHER");
            bool recognized = entry == null || string.Equals(entry, AppPaths.ExecutablePath, StringComparison.OrdinalIgnoreCase);
            Shutdown(isolated && recognized && Resources.Count + Resources.MergedDictionaries.Count > 0 ? 73 : 74);
            return;
        }
        InstallGlobalExceptionHandlers();
        if (e.Args.FirstOrDefault() == "--update-window")
        {
            base.OnStartup(e);
            WatchStandardWindow();
            UpdateSession.StartWindow(this, e.Args);
            return;
        }

        bool isBackgroundStartup = StartupRegistrationService.IsBackgroundLaunch(e.Args);
        // A logon command must never enter the embedded installer, even when
        // somebody has renamed this deployed executable to include "Setup".
        bool isInstallerMode = !isBackgroundStartup &&
            StartupRegistrationService.IsInstallerLaunch(AppPaths.ExecutablePath, e.Args);

        if (!isInstallerMode)
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
            if (!createdNew)
            {
                // A normal second launch restores the existing tray instance;
                // duplicate logon launches must remain silent.
                if (!isBackgroundStartup)
                {
                    uint showMsg = RegisterWindowMessageW(ShowInstanceMessageName);
                    if (showMsg != 0)
                        PostMessageW(HWND_BROADCAST, showMsg, IntPtr.Zero, IntPtr.Zero);
                }
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
                Shutdown(0);
                return;
            }
        }

        DiagnosticLogger.Info("App", $"Startup | OS={Environment.OSVersion} | .NET={Environment.Version} | Host={new DirectoryInfo(AppContext.BaseDirectory).Name}");

        var settings = AppSettingsService.Load();
        int monitorHz = AppSettingsService.GetMonitorRefreshRate();
        int fps = settings.TargetFps switch
        {
            30 => 30,
            60 => 60,
            120 => 120,
            _ => monitorHz   // 0（垂直同步）或旧档位自动对齐显示器真实物理刷新率
        };
        Timeline.DesiredFrameRateProperty.OverrideMetadata(
            typeof(Timeline),
            new FrameworkPropertyMetadata { DefaultValue = fps });

        base.OnStartup(e);

        ShutdownMode = ShutdownMode.OnMainWindowClose;
        if (isInstallerMode)
        {
            MainWindow = new InstallerWindow();
            MainWindow.Show();
        }
        else
        {
            var playerWindow = new MainWindow();
            MainWindow = playerWindow;
            playerWindow.PrepareUpdateRestart(e.Args);
            if (isBackgroundStartup)
                playerWindow.StartAtLogin();
            else
                playerWindow.Show();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        _singleInstanceMutex = null;
        DisplayGuard?.Dispose();
        base.OnExit(e);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// 任何一处 async void 都可能把异常抛到调度器上。没有这层兜底，
    /// 一次网络抖动（TLS 失败 / 接口返回 HTML）就会让整个播放器进程消失。
    /// </summary>
    private void InstallGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("DispatcherUnhandledException", args.Exception);
            DiagnosticLogger.Error("Crash", "DispatcherUnhandledException", args.Exception);
            args.Handled = true;
            TryNotifyUser();
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogCrash("AppDomain.UnhandledException", args.ExceptionObject as Exception);

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };
    }

    private void TryNotifyUser()
    {
        var now = DateTime.UtcNow;
        if (now - _lastNotifyUtc < TimeSpan.FromSeconds(10)) return;
        _lastNotifyUtc = now;

        try
        {
            if (MainWindow is MainWindow main) main.NotifyUnhandledError();
        }
        catch
        {
            // 任何情况下都不允许兜底逻辑自己再抛异常
        }
    }

    private static void LogCrash(string source, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            if (File.Exists(CrashLogPath) && new FileInfo(CrashLogPath).Length > 512 * 1024)
                File.Delete(CrashLogPath);

            var text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}{Environment.NewLine}" +
                       $"{ex?.ToString() ?? "(no exception object)"}{Environment.NewLine}" +
                       new string('-', 60) + Environment.NewLine;
            File.AppendAllText(CrashLogPath, text);
        }
        catch
        {
            // 日志失败不能影响主流程
        }
    }
}
