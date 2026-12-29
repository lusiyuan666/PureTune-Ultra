using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Data;
using System.Windows.Media;
using CloudLitePlayer;
using CloudLitePlayer.Models;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        int count = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException(name);
            count++;
        }

        var words = new List<LyricWord>
        {
            new() { Text = "A", Duration = TimeSpan.FromSeconds(1) },
            new() { Text = "B", Start = TimeSpan.FromSeconds(1) }
        };
        var line = new LyricLine { Text = "A B", Words = words, HasTimedWords = true };
        var estimated = new LyricLine { Text = "A B", Words = words };
        Check(!DesktopWordHighlight.Enabled("Line", true, false, line), "整句");
        Check(!DesktopWordHighlight.Enabled("Follow", false, false, line), "跟随关闭");
        Check(DesktopWordHighlight.Enabled("Follow", true, false, line), "跟随开启");
        Check(DesktopWordHighlight.Enabled("Smart", false, false, estimated), "估算时间");
        Check(!DesktopWordHighlight.Enabled("Timed", true, false, estimated), "拒绝估算");
        Check(DesktopWordHighlight.Enabled("Timed", false, false, line), "独立逐字");
        Check(!DesktopWordHighlight.Enabled("Smart", true, true, line), "游戏静态");
        Check(!DesktopWordHighlight.Enabled("Smart", true, false, new()), "无词");
        var block = new TextBlock();
        block.SetBinding(TextBlock.TextProperty, new Binding("Text") { Source = line });
        var highlight = new DesktopWordHighlight();
        highlight.Attach(block, line);
        byte Alpha(int i) => ((SolidColorBrush)block.TextEffects[i].Foreground).Color.A;
        Check(block.TextEffects.Count == 2 && block.TextEffects[1].PositionStart == 2, "空格");
        block.Foreground = Brushes.White;
        block.FontSize = 36;
        int PixelAlpha()
        {
            block.Measure(new Size(160, 64));
            block.Arrange(new Rect(0, 0, 160, 64));
            block.UpdateLayout();
            var bitmap = new RenderTargetBitmap(160, 64, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(block);
            var buffer = new byte[160 * 64 * 4];
            bitmap.CopyPixels(buffer, 160 * 4, 0);
            int sum = 0;
            for (int i = 3; i < buffer.Length; i += 4) sum += buffer[i];
            return sum;
        }
        int start = PixelAlpha();
        highlight.Paint(TimeSpan.FromMilliseconds(500));
        int middle = PixelAlpha();
        Check(Alpha(0) > Alpha(1) && Alpha(0) < 255, "词中");
        highlight.Paint(TimeSpan.FromSeconds(1));
        Check(Alpha(0) == 255 && Alpha(1) == 255, "零时长");
        Check(start > 0 && start < middle && middle < PixelAlpha(), "WPF 文字实际亮度递增");
        highlight.Paint(TimeSpan.Zero);
        Check(PixelAlpha() == start, "回退实际渲染");
        Check(Alpha(0) == Alpha(1) && Alpha(0) < 255, "回退");
        highlight.Clear();
        Check(!highlight.IsAttached && block.TextEffects.Count == 0
            && BindingOperations.IsDataBound(block, TextBlock.TextProperty), "清理后保留绑定");
        highlight.Attach(block, new() { Words = [new() { Text = "A" }] });
        Check(block.TextEffects.Count == 0, "文本不匹配");
        Console.WriteLine($"DesktopChecks passed: {count}");
    }
}
