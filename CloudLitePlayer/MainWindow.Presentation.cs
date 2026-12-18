using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // Layered HWNDs bypass the standard WPF D3D9 present path, at the cost of
    // extra surface transfers. Keep remote and software-rendered sessions on
    // the normal path in Auto, with a command-line escape hatch before Show().
    internal static bool UseLayeredWindow(string? choice, int hz, int tier, bool remote,
        bool software, bool standardOverride, bool memorySaver = false, double dpiScale = 1) => !standardOverride && choice switch
    {
        "Standard" => false,
        "Layered" => true,
        // A 1160 x 740 DIP window at 150% already transfers ~1.9M pixels per layered frame.
        // Prefer normal GPU presentation here. Explicit Layered remains available.
        _ => hz >= 120 && tier >= 2 && !remote && !software && !memorySaver && dpiScale < 1.5
    };

    private bool WantsLayeredWindow(bool standardOverride) =>
        UseLayeredWindow(_settings.WindowPresentation, _monitorRefreshHz, RenderCapability.Tier >> 16,
            SystemParameters.IsRemoteSession, RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly, standardOverride,
            _settings.AutoBackgroundSaver && _settings.DeepSaver, VisualTreeHelper.GetDpi(this).DpiScaleX);

    private void ConfigurePresentation()
    {
        if (!WantsLayeredWindow(Environment.GetCommandLineArgs().Contains("--standard-window", StringComparer.OrdinalIgnoreCase)))
            return;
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
        PresentationStatus.Text = WantsLayeredWindow(false) != AllowsTransparency
            ? $"当前为{current}。退出并重新打开播放器后生效。"
            : $"当前为{current}。自动模式会根据缩放比例、刷新率和显卡选择，均保留玻璃特效。";
    }

    private void PresentationMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingSettings || PresentationMode.SelectedIndex < 0) return;
        _settings.WindowPresentation = PresentationMode.SelectedIndex switch { 1 => "Standard", 2 => "Layered", _ => "Auto" };
        ShowPresentationStatus();
        Services.AppSettingsService.SaveAsync(_settings);
    }
}
