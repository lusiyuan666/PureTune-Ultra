using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private sealed record WindowedLayout(RECT Bounds, WindowChrome? Chrome, WindowStyle Style,
        ResizeMode Resize, double MinimumWidth, double MinimumHeight);

    private WindowedLayout? _beforeLyricsFullscreen;
    private bool IsLyricsFullscreen => _beforeLyricsFullscreen != null;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y,
        int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref RECT rect, uint flags);

    private static bool PositionWindow(IntPtr hwnd, RECT bounds) =>
        SetWindowPos(hwnd, IntPtr.Zero, bounds.Left, bounds.Top,
            bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, 0x0004 | 0x0010); // NOZORDER | NOACTIVATE

    private void LyricsFullscreen_Click(object sender, RoutedEventArgs e) => ToggleLyricsFullscreen();

    private void ToggleLyricsFullscreen()
    {
        if (!_isLyricsViewOpen) return;
        // Recheck after monitor wake even when the resolution did not change.
        if (Application.Current is App { DisplayGuard: { UsingFallback: true } guard })
            guard.Schedule();
        if (IsLyricsFullscreen)
        {
            ExitLyricsFullscreen();
            return;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetWindowRect(hwnd, out var bounds) || !GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref info))
            return;

        _beforeLyricsFullscreen = new(bounds, WindowChrome.GetWindowChrome(this), WindowStyle, ResizeMode, MinWidth, MinHeight);
        // A Hidden shell is still measured. Do not realize another screen
        // of playlist rows under the opaque fullscreen lyric layer.
        if (MainShellGrid.Visibility == Visibility.Hidden)
            MainShellGrid.Visibility = Visibility.Collapsed;
        WindowChrome.SetWindowChrome(this, null);
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        MinWidth = MinHeight = 0;
        if (!PositionWindow(hwnd, info.rcMonitor))
        {
            ExitLyricsFullscreen();
            return;
        }
        UpdateLyricsFullscreenControls();
    }

    private void ExitLyricsFullscreen()
    {
        if (_beforeLyricsFullscreen is not { } saved) return;
        _beforeLyricsFullscreen = null;
        WindowStyle = saved.Style;
        ResizeMode = saved.Resize;
        MinWidth = saved.MinimumWidth;
        MinHeight = saved.MinimumHeight;
        WindowChrome.SetWindowChrome(this, saved.Chrome);

        var bounds = saved.Bounds;
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (GetMonitorInfo(MonitorFromRect(ref bounds, 2), ref info))
        {
            if (_isPseudoMaximized)
                bounds = info.rcWork;
            else if (MonitorFromRect(ref bounds, 0) == IntPtr.Zero)
            {
                // The old display was disconnected while the lyrics were open.
                int width = Math.Min(bounds.Right - bounds.Left, info.rcWork.Right - info.rcWork.Left);
                int height = Math.Min(bounds.Bottom - bounds.Top, info.rcWork.Bottom - info.rcWork.Top);
                bounds = new RECT { Left = info.rcWork.Left, Top = info.rcWork.Top,
                    Right = info.rcWork.Left + width, Bottom = info.rcWork.Top + height };
            }
        }
        PositionWindow(new WindowInteropHelper(this).Handle, bounds);
        if (MainShellGrid.Visibility == Visibility.Collapsed)
            MainShellGrid.Visibility = Visibility.Hidden;
        UpdateLyricsFullscreenControls();
    }

    private void RefitLyricsFullscreen()
    {
        if (!IsLyricsFullscreen || WindowState != WindowState.Normal) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref info)) return;
        var target = info.rcMonitor;
        if (GetWindowRect(hwnd, out var bounds) &&
            bounds.Left == target.Left && bounds.Top == target.Top &&
            bounds.Right == target.Right && bounds.Bottom == target.Bottom) return;
        PositionWindow(hwnd, target);
    }

    private void UpdateLyricsFullscreenControls()
    {
        bool full = IsLyricsFullscreen;
        LyricsWindowButtons.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        LyricsFullscreenLabel.Text = full ? "退出全屏" : "全屏";
        LyricsFullscreenButton.ToolTip = full ? "退出全屏（Esc / F11）" : "沉浸式全屏（F11）";
        AutomationProperties.SetName(LyricsFullscreenButton, full ? "退出沉浸式全屏" : "进入沉浸式全屏");
        LyricsFullscreenGlyph.Data = Geometry.Parse(full
            ? "M 1,5 H 5 V 1 M 13,5 H 9 V 1 M 5,13 V 9 H 1 M 9,13 V 9 H 13"
            : "M 5,1 H 1 V 5 M 9,1 H 13 V 5 M 1,9 V 13 H 5 M 9,13 H 13 V 9");
        SetImmersiveIdleState(false);
        SyncImmersiveAutoHideTimer();
    }
}
