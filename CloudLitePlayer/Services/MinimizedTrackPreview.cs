using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CloudLitePlayer.Services;

// Windows freezes a minimized HWND's last frame. Only replace that stale frame
// after a track change. Normal windows always retain their real Alt+Tab preview.
internal sealed class MinimizedTrackPreview(Window window) : IDisposable
{
    private const int ForceIconic = 7, HasBitmap = 10, RequestThumbnail = 0x0323;
    private HwndSource? _source;
    private string _title = "", _artist = "";
    private byte[]? _jpeg;

    public void Change(string title, string artist)
    {
        _title = title;
        _artist = artist;
        _jpeg = null;
        if (window.WindowState != WindowState.Minimized || !window.ShowInTaskbar) return;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (_source == null)
        {
            if (HwndSource.FromHwnd(hwnd) is not { } source) return;
            _source = source;
            source.AddHook(OnMessage);
            window.StateChanged += OnStateChanged;
            int on = 1;
            if (DwmSetWindowAttribute(hwnd, HasBitmap, ref on, 4) < 0 ||
                DwmSetWindowAttribute(hwnd, ForceIconic, ref on, 4) < 0)
            {
                Dispose();
                return;
            }
        }
        DwmInvalidateIconicBitmaps(hwnd);
    }

    public void SetArtwork(byte[] jpeg)
    {
        if (_source is not { IsDisposed: false } source) return;
        _jpeg = jpeg;
        DwmInvalidateIconicBitmaps(source.Handle);
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (window.WindowState != WindowState.Minimized) Dispose();
    }

    public void Dispose()
    {
        window.StateChanged -= OnStateChanged;
        var source = _source;
        _source = null;
        _jpeg = null;
        if (source == null || source.IsDisposed) return;
        source.RemoveHook(OnMessage);
        int off = 0;
        DwmSetWindowAttribute(source.Handle, ForceIconic, ref off, 4);
        DwmSetWindowAttribute(source.Handle, HasBitmap, ref off, 4);
        DwmInvalidateIconicBitmaps(source.Handle);
    }

    private nint OnMessage(nint hwnd, int message, nint wp, nint lp, ref bool handled)
    {
        if (message != RequestThumbnail || _source == null || window.WindowState != WindowState.Minimized) return 0;
        int maxWidth = (int)(lp >> 16) & 65535, maxHeight = (int)lp & 65535;
        int width = Math.Min(640, Math.Min(maxWidth, maxHeight * 2));
        if (width < 2) return 0;
        try
        {
            // The compositor can lower its bitmap limit while a DPI change is in flight.
            handled = Draw(hwnd, width, width / 2) || (width > 160 && Draw(hwnd, 160, 80));
        }
        catch (Exception ex) { DiagnosticLogger.Error("Taskbar", $"Thumbnail unavailable: {ex.HResult:X}"); }
        return 0;
    }

    // Render only on DWM request. Do not wake the full player, read files or poll.
    private bool Draw(nint hwnd, int width, int height)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(width / 320d, height / 160d));
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(29, 30, 36)), null, new Rect(0, 0, 320, 160));
            ImageSource? image = window.Icon;
            if (_jpeg != null)
            {
                using var data = new System.IO.MemoryStream(_jpeg, writable: false);
                image = BitmapFrame.Create(data, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            }
            var cover = new Rect(16, 28, 104, 104);
            dc.PushClip(new RectangleGeometry(cover, 12, 12));
            if (image != null) dc.DrawImage(image, cover);
            dc.Pop();
            void Label(string text, double y, int size, Brush brush)
            {
                var label = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    new Typeface(window.FontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                    size, brush, 1.0) { MaxTextWidth = 168, MaxLineCount = 1, Trimming = TextTrimming.CharacterEllipsis };
                dc.DrawText(label, new Point(136, y));
            }
            Label(BuildInfo.Product, 31, 12, Brushes.LightPink);
            Label(_title, 59, 19, Brushes.White);
            Label(_artist, 94, 14, Brushes.LightGray);
            dc.Pop();
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var header = new BitmapHeader { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        nint handle = CreateDIBSection(0, ref header, 0, out var pixels, 0, 0);
        if (handle == 0) return false;
        try
        {
            if (pixels == 0) return false;
            bitmap.CopyPixels(Int32Rect.Empty, pixels, width * height * 4, width * 4);
            return DwmSetIconicThumbnail(hwnd, handle, 0) >= 0;
        }
        finally { DeleteObject(handle); }
    }

    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct BitmapHeader
    {
        public int Size, Width, Height;
        public ushort Planes, Bits;
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmInvalidateIconicBitmaps(nint hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmSetIconicThumbnail(nint hwnd, nint bitmap, int flags);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapHeader info, int usage, out nint bits, nint section, int offset);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
}
