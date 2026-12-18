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
        bool software, bool standardOverride, bool memorySaver = false) => !standardOverride && choice switch
    {
        "Standard" => false,
        "Layered" => true,
        _ => hz >= 120 && tier >= 2 && !remote && !software && !memorySaver
    };

    private bool WantsLayeredWindow(bool standardOverride) =>
        UseLayeredWindow(_settings.WindowPresentation, _monitorRefreshHz, RenderCapability.Tier >> 16,
            SystemParameters.IsRemoteSession, RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly, standardOverride,
            _settings.AutoBackgroundSaver && _settings.DeepSaver);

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
            : $"当前为{current}。分层窗口优先改善高刷流畅度，标准窗口更省内存。";
    }

    private void PresentationMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingSettings || PresentationMode.SelectedIndex < 0) return;
        _settings.WindowPresentation = PresentationMode.SelectedIndex switch { 1 => "Standard", 2 => "Layered", _ => "Auto" };
        ShowPresentationStatus();
        Services.AppSettingsService.SaveAsync(_settings);
    }
}
