using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CloudLitePlayer;

// Only sample the test label while our cooperating host has focus. No pixels
// are saved. A desktop capture cannot prove what an independent scanout displays.
internal static class GamePixelChecks
{
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint source);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint source, int w, int h);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint item);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint item);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint op);

    internal static int BrightPixels(FrameworkElement label, bool? cyan = null)
    {
        var p = label.PointToScreen(default);
        var q = label.PointToScreen(new Point(label.ActualWidth, label.ActualHeight));
        int width = (int)Math.Ceiling(q.X - p.X), height = (int)Math.Ceiling(q.Y - p.Y);
        if (width <= 0 || height <= 0 || (long)width * height > 2_000_000) throw new InvalidOperationException("Invalid label size");
        var src = GetDC(0);
        var dst = CreateCompatibleDC(src);
        var bitmap = CreateCompatibleBitmap(src, width, height);
        var old = SelectObject(dst, bitmap);
        try
        {
            if (!BitBlt(dst, 0, 0, width, height, src, (int)p.X, (int)p.Y, 0x40CC0020))
                throw new InvalidOperationException("Desktop sampling unavailable");
            SelectObject(dst, old);
            var image = Imaging.CreateBitmapSourceFromHBitmap(bitmap, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var bgra = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            var pixels = new byte[4 * width * height];
            bgra.CopyPixels(pixels, 4 * width, 0);
            int count = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                int b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                if (cyan == null ? b > 100 && g > 100 && r > 100 :
                    cyan.Value ? b > 155 && g > 155 && r < 100 : b > 155 && r > 155 && g < 100)
                    count++;
            }
            Console.WriteLine($"CAPTURE label={width}x{height} at={p.X:F0},{p.Y:F0} min={pixels.Where((_, i) => i % 4 == 1).Min()} max={pixels.Where((_, i) => i % 4 == 1).Max()}");
            return count;
        }
        finally
        {
            SelectObject(dst, old);
            DeleteObject(bitmap);
            DeleteDC(dst);
            ReleaseDC(0, src);
        }
    }
}
