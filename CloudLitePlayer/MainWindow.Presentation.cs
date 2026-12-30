using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // The choice is a preference. Check the presentation cost before WPF creates
    // the HWND, including for saved "Layered" choices from earlier releases.
    internal static (bool Layered, string? Reason) ResolvePresentation(string? choice, int hz, int tier,
        bool remote, bool software, bool standardOverride, bool memorySaver = false, double dpiScale = 1,
        bool forcedDisplay = false, long screenPixels = 0)
    {
        if (standardOverride) return (false, "本次启动指定了标准窗口。");
        if (choice == "Standard") return (false, null);
        if (remote) return (false, "远程桌面使用标准窗口。");
        if (software || tier < 2) return (false, "当前图形加速能力有限，使用标准窗口更流畅。");
        // AllowsTransparency is fixed for the lifetime of the HWND. An output
        // forced by Windows at startup can turn back into a real 4K output after
        // wake. Let DisplayRenderGuard handle the temporary loss of hardware.
        if (dpiScale >= 1.5) return (false, "缩放达到 150% 时，使用标准窗口减少掉帧。");
        if (screenPixels >= 3840L * 2160) return (false, "屏幕达到 4K 像素量，使用标准窗口改善全屏流畅度。");
        if (forcedDisplay)
            return (true, "当前显示输出处于系统兼容状态，本次启动使用分层窗口以避免画面停顿。");
        return (choice == "Layered" || (hz >= 120 && !memorySaver), null);
    }

    private readonly bool _standardWindowOverride =
        Environment.GetCommandLineArgs().Contains("--standard-window", StringComparer.OrdinalIgnoreCase);

    private (bool Layered, string? Reason) PreferredPresentation(bool logStartup = false)
    {
        var forced = Services.DisplayRenderGuard.ReadTargets();
        var pixels = Services.AppSettingsService.GetPrimaryDisplayPixels();
        var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var choice = ResolvePresentation(_settings.WindowPresentation, _monitorRefreshHz, RenderCapability.Tier >> 16,
            SystemParameters.IsRemoteSession, RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly, _standardWindowOverride,
            _settings.AutoBackgroundSaver && _settings.DeepSaver, scale, forced == true, pixels);
        if (logStartup)
            Services.DiagnosticLogger.Info("Presentation", $"Startup scale={scale} pixels={pixels} forced={forced?.ToString() ?? "unknown"} layered={choice.Layered}");
        return choice;
    }

    private void ConfigurePresentation()
    {
        if (!PreferredPresentation(logStartup: true).Layered)
        {
            (Application.Current as App)?.WatchStandardWindow();
            return;
        }
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        // The window remains visually opaque. The reactive glass inside the
        // player still samples the actual live visual tree.
        if (WindowChrome.GetWindowChrome(this) is { } chrome)
            chrome.GlassFrameThickness = new Thickness(0);
    }

    private void ShowPresentationStatus()
    {
        var current = AllowsTransparency ? "分层窗口" : "标准窗口";
        if (Application.Current is App { DisplayGuard.UsingFallback: true })
        {
            PresentationStatus.Text = $"当前为{current}。系统未连接有效显示器，暂用兼容渲染，重新连接后自动恢复。";
            return;
        }
        var (layered, reason) = PreferredPresentation();
        string target = layered ? "分层窗口" : "标准窗口";
        string status = layered == AllowsTransparency
            ? $"当前为{current}。"
            : $"当前为{current}，重启后切换到{target}。";
        PresentationStatus.Text = status + (reason ?? "两种窗口均保留液态玻璃和动画。");
    }

    private void PresentationMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingSettings || PresentationMode.SelectedIndex < 0) return;
        _settings.WindowPresentation = PresentationMode.SelectedIndex switch { 1 => "Standard", 2 => "Layered", _ => "Auto" };
        ShowPresentationStatus();
        Services.AppSettingsService.SaveAsync(_settings);
    }
}
