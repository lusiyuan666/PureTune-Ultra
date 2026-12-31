using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class DesktopLyricsWindow
{
    // Only move the lyric HWND. The original per-layout DIPs remain authoritative.
    private (IntPtr GameMonitor, Rect Bounds, Point Origin)? _beforeFullscreen;
    private const uint TemporaryMove = SWP_NOACTIVATE | SWP_NOSIZE | 4; // SWP_NOZORDER

    internal static (int X, int Y) OverlayOrigin((int X, int Y, int Width, int Height) area, int width, int height)
        => (area.X + Math.Max(0, (area.Width - width) / 2),
            area.Y + Math.Max(0, area.Height - height - 36));

    private void PlaceGameOverlay(IntPtr foreground)
    {
        var target = foreground != IntPtr.Zero && _options.AlternateScreenOnFullscreen
            ? AppSettingsService.GetMonitorHandleForWindow(foreground) : IntPtr.Zero;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (_beforeFullscreen is { } before)
        {
            // Alt+Tab, a game changing outputs, an unplugged monitor or a preference change.
            if (before.GameMonitor == target && AppSettingsService.GetMonitorHandleForWindow(hwnd) != target)
                return;
            RestoreOverlayPosition();
        }
        if (target == IntPtr.Zero || hwnd == IntPtr.Zero || _dragging ||
            AppSettingsService.GetMonitorHandleForWindow(hwnd) != target ||
            AppSettingsService.OtherMonitorWorkArea(target) is not { } area) return;
        MoveOverlayToArea(hwnd, target, area);
    }

    private void MoveOverlayToArea(IntPtr hwnd, IntPtr target, (int X, int Y, int Width, int Height) area)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var (x, y) = OverlayOrigin(area, (int)Math.Round(ActualWidth * dpi.DpiScaleX),
            (int)Math.Round(ActualHeight * dpi.DpiScaleY));
        _beforeFullscreen = (target, new Rect(Left, Top, Width, Height), PointToScreen(new Point()));
        if (!SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, TemporaryMove))
            _beforeFullscreen = null;
        else FitToScreen(false);
    }

    private void RestoreOverlayPosition()
    {
        if (_beforeFullscreen is not { } saved) return;
        // Return to the original output in physical pixels before sizing in DIPs.
        // Left/Top on the temporary monitor may use a different DPI.
        var hwnd = new WindowInteropHelper(this).Handle;
        var bounds = saved.Bounds;
        if (hwnd == IntPtr.Zero || !SetWindowPos(hwnd, IntPtr.Zero, (int)saved.Origin.X, (int)saved.Origin.Y,
            0, 0, TemporaryMove))
        {
            Left = bounds.Left;
            Top = bounds.Top;
        }
        _beforeFullscreen = null;
        Width = bounds.Width;
        Height = bounds.Height;
        FitToScreen(false);
    }
}
