using System.Runtime.InteropServices;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct OverlayRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", EntryPoint = "GetWindowRect")]
    private static extern bool ReadOverlayBounds(IntPtr hwnd, out OverlayRect bounds);

    private void PlaceGameOverlay(IntPtr foreground)
    {
        if (foreground == IntPtr.Zero)
        {
            RestoreOverlayPosition();
            return;
        }
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || _dragging) return;

        var target = _options.AlternateScreenOnFullscreen
            ? AppSettingsService.GetMonitorHandleForWindow(foreground) : IntPtr.Zero;
        // Zero in the snapshot denotes a same-screen rescue. Only an actual
        // alternate-screen move needs undoing when the game changes outputs.
        if (_beforeFullscreen is { } before && before.GameMonitor != IntPtr.Zero &&
            (before.GameMonitor != target || AppSettingsService.GetMonitorHandleForWindow(hwnd) == target))
            RestoreOverlayPosition();

        if (target != IntPtr.Zero && AppSettingsService.GetMonitorHandleForWindow(hwnd) == target &&
            AppSettingsService.OtherMonitorWorkArea(target) is { } other)
        {
            MoveOverlayToArea(hwnd, target, other);
            return;
        }

        // A game can lower the resolution without a DPI or foreground change.
        // Check physical bounds on the lyrics' own monitor, including on Alt+Tab
        // return. Leave visible windows on the user's chosen display untouched.
        if (!ReadOverlayBounds(hwnd, out var r) || r.Right <= r.Left || r.Bottom <= r.Top ||
            !AppSettingsService.TryGetMonitorWorkAreaPixels(hwnd, out int x, out int y, out int w, out int h))
            return;
        if (r.Left >= x - 2 && r.Top >= y - 2 && r.Right <= x + w + 2 && r.Bottom <= y + h + 2)
            return;
        MoveOverlayToArea(hwnd, _beforeFullscreen?.GameMonitor ?? IntPtr.Zero, (x, y, w, h));
    }

    private void MoveOverlayToArea(IntPtr hwnd, IntPtr target, (int X, int Y, int Width, int Height) area)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var (x, y) = OverlayOrigin(area, (int)Math.Round(ActualWidth * dpi.DpiScaleX),
            (int)Math.Round(ActualHeight * dpi.DpiScaleY));
        var previous = _beforeFullscreen;
        _beforeFullscreen = previous is { } saved ? (target, saved.Bounds, saved.Origin)
            : (target, new Rect(Left, Top, Width, Height), PointToScreen(new Point()));
        if (!SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, TemporaryMove))
            _beforeFullscreen = previous;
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
