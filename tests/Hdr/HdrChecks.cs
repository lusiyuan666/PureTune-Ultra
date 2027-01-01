using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

internal static class HdrChecks
{
    // Skip the player mutex, setup, launcher, sign-in, and application-level startup.
    private sealed class TestApp : App
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            if (e.Args.Contains("--measure-lyrics"))
                System.Windows.Media.Animation.Timeline.DesiredFrameRateProperty.OverrideMetadata(
                    typeof(System.Windows.Media.Animation.Timeline),
                    new FrameworkPropertyMetadata { DefaultValue = AppSettingsService.GetMonitorRefreshRate() });
        }
    }

    // Fail the isolated process before a managed network operation can leave the machine.
    private sealed class Offline : EventListener
    {
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name is "System.Net.Http" or "System.Net.NameResolution" or "System.Net.Sockets")
                EnableEvents(source, EventLevel.Informational);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventName is not ("RequestStart" or "ResolutionStart" or "ConnectStart")) return;
            Console.Error.WriteLine($"Unexpected {e.EventSource.Name} operation in offline HDR check.");
            Environment.Exit(2);
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        // Double-clicking the standalone demo must never reuse the installed
        // player profile. Start with an explicit, empty, per-run data directory.
        if (args.Length == 0 && Environment.ProcessPath is { } exe &&
            !Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var data = Path.Combine(Path.GetTempPath(), "PureTune-Hdr-" + Guid.NewGuid().ToString("N"));
            using var child = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                ArgumentList = { "--data-dir", data, "/NOLAUNCH", "--demo" }
            });
            return child == null ? 1 : 0;
        }
        using var offline = new Offline();
        if (args.Length < 2 || args[0] != "--data-dir" || !Path.IsPathFullyQualified(args[1]) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PURETUNE_LAUNCHER")) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PURETUNE_DATA")) ||
            !Path.GetFullPath(args[1]).Equals(AppPaths.DataDirectory, StringComparison.OrdinalIgnoreCase) ||
            Directory.Exists(AppPaths.DataDirectory))
        {
            Console.Error.WriteLine("A fresh, absolute --data-dir outside the launcher is required.");
            return 1;
        }
        Directory.CreateDirectory(AppPaths.DataDirectory);
        bool pacing = args.Contains("--measure-pacing");
        File.WriteAllText(Path.Combine(AppPaths.DataDirectory, "settings.json"), pacing ? """
            {
              "AutoCheckUpdates": false, "AutoMatchLocalLyrics": false, "KeepSignedIn": false,
              "PerformanceMode": "Extreme", "WindowPresentation": "Layered", "GlassIntensity": "High",
              "EnableCoverRhythm": false, "EnableLyricsVisualizer": true, "AutoHideImmersiveControls": false,
              "Appearance": { "LyricsBackdrop": "CinematicCover" }
            }
            """ : """
            {
              "AutoCheckUpdates": false, "AutoMatchLocalLyrics": false, "KeepSignedIn": false,
              "EnableCoverRhythm": false, "EnableLyricsVisualizer": false, "AutoHideImmersiveControls": false,
              "Appearance": { "LyricsBackdrop": "CinematicCover" }
            }
            """);
        var app = new TestApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                var player = new MainWindow();
                if (args.Contains("--test-layered"))
                {
                    player.WindowStyle = WindowStyle.None;
                    player.AllowsTransparency = true;
                }
                await player.CheckHdrAsync(args.Contains("--demo"), args.Contains("--require-hdr"), pacing);
                app.Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); app.Shutdown(1); }
        });
        return app.Run();
    }
}

public partial class MainWindow
{
    // Do not register a tray icon, hotkeys, or system media controls.
    protected override void OnSourceInitialized(EventArgs e) => ApplyTextDpi(VisualTreeHelper.GetDpi(this));

    private static BitmapSource HdrSampleCover()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var sky = new LinearGradientBrush(Color.FromRgb(20, 21, 62), Color.FromRgb(234, 94, 100), 80);
            var glow = new RadialGradientBrush(Color.FromRgb(255, 249, 220), Colors.Transparent);
            dc.DrawRectangle(sky, null, new Rect(0, 0, 640, 640));
            dc.DrawEllipse(glow, null, new Point(362, 244), 298, 298);
            dc.DrawEllipse(Brushes.White, null, new Point(362, 244), 92, 92);
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(20, 23, 51)), null, new Point(186, 814), 680, 414);
        }
        var image = new RenderTargetBitmap(640, 640, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        image.Freeze();
        return image;
    }

    internal async Task CheckHdrAsync(bool demo, bool requireHdr, bool pacing = false)
    {
        static void Check(bool pass, string what)
        {
            if (!pass) throw new InvalidOperationException(what);
        }

        Loaded -= MainWindow_Loaded;
        ContentRendered -= AfterInitialLayout;
        Activated -= Window_Activated;
        PreviewKeyDown -= Window_PreviewKeyDown;
        _fullscreenWatchTimer.Stop();
        Closing -= Window_Closing;
        ((UIElement)Content).IsHitTestVisible = demo;
        var time = new Stopwatch();
        if (demo) Title = "PureTune · HDR 高亮对照";
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Closed += (_, _) => done.TrySetResult();
        PreviewKeyDown += (_, key) =>
        {
            key.Handled = true;
            if (key.Key == Key.Escape) done.TrySetResult();
            if (demo && !key.IsRepeat && key.Key == Key.F11) ToggleLyricsFullscreen();
            if (demo && !key.IsRepeat && key.Key == Key.P)
            {
                if (time.IsRunning) time.Stop(); else time.Start();
            }
            if (demo && !key.IsRepeat && key.Key == Key.Space)
                ChkHdrHighlights.IsChecked = !ChkHdrHighlights.IsChecked;
        };

        CheckSdrSweep();
        var reference = new HdrDisplay(true, 400, 1000, "");
        Check(HdrHighlights.Extra(reference with { Enabled = false }, 100) == 0 &&
              HdrHighlights.Extra(reference with { Peak = 400 }, 150) == 0 &&
              Math.Abs(HdrHighlights.Extra(reference, 150) - 7.35f) < .001, "Incorrect SDR or peak limit");
        Check(HdrHighlights.LyricExtra(reference with { Enabled = false }, 100) == 0 &&
            HdrHighlights.LyricExtra(reference with { Peak = 410 }, 100) == 0 &&
            HdrHighlights.LyricExtra(reference, -5) == 0 &&
            HdrHighlights.LyricExtra(reference, 45) == 3.375f &&
            HdrHighlights.LyricExtra(reference, 150) == 7.5f, "Incorrect lyric headroom");
        var hdr1600 = HdrDisplay.FromPq(200, 1600, 500);
        Check(hdr1600.Headroom == 8 && hdr1600.FullFrame == 500 && !hdr1600.Estimated &&
            Math.Abs(200 + 80 * HdrHighlights.LyricExtra(hdr1600, 70) - 1180) < .001 &&
            HdrHighlights.LyricExtra(hdr1600, 100, 3000) == 35, "Adaptive vs manual brightness");
        var missing = HdrDisplay.FromPq(80, 0, 0);
        Check(missing.Estimated && missing.Headroom == 2 && missing.Status.Contains("估算") &&
            HdrHighlights.LyricExtra(missing, 100) == 1 && HdrHighlights.LyricExtra(missing, 100, 800) == 9 &&
            !HdrDisplay.FromPq(0, 0, 0).Enabled && !HdrDisplay.FromPq(200, double.NaN, 0).Enabled &&
            !HdrDisplay.FromPq(200, 100, 0).Enabled, "Invalid drive metadata or reference white");
        var highWhite = HdrDisplay.FromPq(990, 1600, 600);
        Check(highWhite.FullFrame == 0 && HdrHighlights.LyricExtra(highWhite, 100, 1500) == 6.375f &&
            HdrHighlights.LyricExtra(highWhite, 100, 800) == 0 && HdrHighlights.Extra(highWhite, 38) > 0,
            "Manual peak was limited by another profile");
        foreach (double scale in new[] { 1d, 1.25, 1.5, 2 })
        {
            var mask = new byte[7 * 7 * 4];
            for (int y = 2; y <= 4; ++y)
                for (int x = 2; x <= 4; ++x) mask[(7 * y + x) * 4 + 3] = 255;
            mask[7 * 4 + 3] = mask[8 * 4 + 3] = 255;
            HdrInk.ProtectEdges(mask, 7, scale);
            Check(mask[24 * 4] == 255 && mask[23 * 4] is > 0 and < 255 &&
                mask[7 * 4] is > 0 and < 255 && mask[0] == 0 && mask[23 * 4 + 3] == 255, "Protected edge or thin stem");
        }
        var whiteCover = Enumerable.Repeat((byte)255, 400).ToArray();
        var pin = new byte[400];
        for (int i = 3; i < pin.Length; i += 4) pin[i] = 255;
        pin[0] = pin[1] = pin[2] = 255;
        Check(HdrHighlights.MapCover(whiteCover, new Half[400], 1) == 1 &&
            HdrHighlights.MapCover(pin, new Half[400], 1) == 0, "Broad highlights vs points of light");
        Console.WriteLine("PASS adaptive/unknown/invalid display, manual override, 4 DPI scales and cover area");
        var wideRange = new HdrDisplay(true, 280, 1015, "");
        foreach (int peak in new[] { 800, 1000, 1200, 1500, 2000, 2500, 3000 })
        {
            Check(Math.Abs(280 + 80 * HdrHighlights.LyricExtra(wideRange, 100, peak) - peak) < .01 &&
                HdrHighlights.LyricExtra(wideRange, 0, peak) == 0 &&
                HdrHighlights.LyricExtra(wideRange with { Enabled = false }, 100, peak) == 0,
                "Incorrect manual lyric signal");
            float gain = HdrHighlights.LyricExtra(wideRange, 100, peak);
            var coverage = new float[256];
            HdrInk.Fill(coverage, gain);
            Check(coverage[0] == 0 && coverage[255] == 1, "HDR changed the background or solid stroke");
            for (int i = 1; i < coverage.Length; i++)
            {
                float a = i / 255f;
                Check(coverage[i] > coverage[i-1] && coverage[i] <= a * a,
                    "HDR fringe must be smooth and confined to the base glyph");
            }
            Check(coverage[128] < .15f && coverage[240] > .80f, "Fringe brightened or near-solid strokes dimmed");
        }
        Check(HdrHighlights.LyricExtra(wideRange, 100, 9999) == HdrHighlights.LyricExtra(wideRange, 100),
            "Invalid preset escaped automatic limit");
        Check(Math.Abs(280 + 80 * HdrHighlights.LyricExtra(wideRange, 100) - 1015) < .01 &&
            HdrHighlights.Extra(wideRange, 150) < (1015-280) / 80f, "Lyric peak or independent cover gain changed");
        for (int p = 1; p <= 150; ++p)
            Check(HdrHighlights.Extra(reference, p) > HdrHighlights.Extra(reference, p - 1),
                $"Cover slider stopped responding at {p}%");
        var endOfNote = TimeSpan.FromMilliseconds(2323);
        foreach (var (ms, expected) in new[] { (2223,1f), (2273,1f), (2322,1f), (2323,1f),
            (2348,.84375f), (2373,.5f), (2423,0f), (2500,0f), (2300,1f) })
            Check(HdrHighlights.TimedLight(ms, endOfNote) == expected, $"Timed tail at {ms}");
        Check(HdrHighlights.TimedLight(2380, null) == 1, "Missing end must not dim the row");
        Check(HdrHighlights.LineLight(900, 0) == 0 && HdrHighlights.LineLight(900, .1) is > 0 and < .2f &&
            HdrHighlights.LineLight(900, .25) == .25f && HdrHighlights.LineLight(900, .5) == .5f &&
            HdrHighlights.LineLight(double.PositiveInfinity, 1) == 1 &&
            HdrHighlights.LineLight(80, 1) == .5f && HdrHighlights.LineLight(0, 1) == 0,
            "Plain lyrics must light during travel and fade before handoff");
        foreach (var (index, percent) in new[] { (0, 80), (1, 100), (2, 124), (3, 168), (-1, 100), (4, 100) })
            Check(LyricWordClock.ResolveSpeed(null, index) == percent, "Old sweep speed lost");
        Check(LyricWordClock.ResolveSpeed(38.25, 3) == 38.25 && LyricWordClock.ResolveSpeed(double.NaN, 1) == 100,
            "Invalid or fractional speed");
        foreach (double speed in new[] { 20, 38.25, 38.5, 65, 79.9, 80, 100, 124, 168, 170 })
        foreach (double width in new[] { .24, .5, .84, 1, 3.8 })
        {
            double previous = -2, previousTail = -2, previousLight = 0;
            for (int step = 0; step <= 400; step++)
            {
                double t = step / 400d;
                var (front, size) = KaraokeText.Slice.Sweep(t, 1, width, speed);
                double fractionLit = Math.Clamp((front - width / 2) / size, 0, 1);
                Check(front >= previous - 1e-8 && front - size >= previousTail - 1e-8 && size > 0, "Reversing feather");
                Check(fractionLit >= previousLight - 1e-8 && fractionLit - previousLight < .035, "Step in ink");
                Check(step != 0 || front == 0, "Early word");
                Check(step != 400 || Math.Abs(front - size - width) < .00001, "Incomplete word");
                if (speed == 20 && step > 0 && step < 400)
                    Check(Math.Abs((front - size/2) / width - t) < 1e-7, "Nonlinear slow sweep");
                previous = front;
                previousTail = front - size;
                previousLight = fractionLit;
            }
        }
        foreach (var (speed, middle) in new[] { (20d,.50), (38.25,.53421875), (80,.6125), (100,.65), (170,.725) })
        {
            var (front, size) = KaraokeText.Slice.Sweep(.5, 1, 1, speed);
            Check(Math.Abs(front - size/2 - middle) < .000001, "Sweep position " + speed);
            Check(size is >= .54 and <= .841, "Feather disappeared or spilled");
        }
        Check(KaraokeText.FadeLevel(-1,260) == 0 && KaraokeText.FadeLevel(0,260) == 0 &&
            KaraokeText.FadeLevel(65,260) == .15625f && KaraokeText.FadeLevel(130,260) == .5f &&
            KaraokeText.FadeLevel(195,260) == .84375f && KaraokeText.FadeLevel(260,260) == 1,
            "Whole line onset and midpoints");
        Console.WriteLine("PASS 4 legacy paces, continuous speed and wide ramp, short and long fragments, whole-line ramp");
        foreach (float y in new[] {90f, 84f, 84f, 78f, 40f, 100f, -20f})
        {
            var row = System.Numerics.Matrix3x2.CreateScale(.92f) *
                System.Numerics.Matrix3x2.CreateTranslation(14, y);
            var pose = HdrHighlights.GlyphTransform(row, 2, 3, -5);
            Check(Math.Abs(pose.M32 - (y - 2 * .92f)) < .001f &&
                Math.Abs(pose.M31 - (14 + 2 * .92f)) < .001f, "Glyph or lift lagged its row");
        }
        Half[] light = new Half[16];
        HdrHighlights.MapCover([0,0,0,255, 150,150,150,255, 255,255,255,255, 255,255,255,0], light, 3);
        Check(light[8] == (Half)3 && light.Count(v => v != (Half)0) == 3, "Unexpected dark or transparent boost");
        Check(!_settings.EnableHdrHighlights && ChkHdrHighlights.IsChecked == false &&
              HdrLyricBoostSlider.Value == 70 && HdrCoverBoostSlider.Value == 38 && HdrBaseSlider.Value == 100, "Incorrect HDR defaults");
        Show();
        var cover = HdrSampleCover();
        MiniCoverImage.Source = cover;
        BigCoverImage.Source = cover;
        BigCoverImage.Opacity = 1;
        BigCoverPrevImage.Opacity = 0;
        await UseCoverPaletteAsync(cover, _artworkGeneration, false, CancellationToken.None);
        string[] phrases = ["屋顶落了一层蓝", "海边亮起第一盏灯", "我把窗口开一点", "晚风带来盐的味道",
                            "月亮停在水面上", "远处的小船慢慢靠岸", "夜色沿着石阶生长"];
        int period = pacing ? 1800 : 3600;
        // A sustained, narrow Latin glyph has very little ink near x = 0.
        // Neither a centred row nor a multi-character CJK cue exposes this delay.
        if (!demo) phrases[3] = "I test timing";
        _lyrics = phrases.Select((text, i) => new LyricLine
        {
            Time = TimeSpan.FromMilliseconds(i * period), Text = text,
            Words = i == 1 && !demo ? [] : i == 3 && !demo ?
                [new(0, 1, i * period, 650), new(2, 4, i * period + 650, 530),
                    new(7, 6, i * period + 1180, 2000)] :
                text.Select((_, j) => new LyricWord(j, 1, i * period + j * 360, 360)).ToList()
        }).ToList();
        bool measureLyrics = pacing && Environment.GetCommandLineArgs().Contains("--measure-lyrics");
        if (measureLyrics)
        {
            bool heavy = Environment.GetCommandLineArgs().Contains("--stress-lyrics");
            _lyrics = Enumerable.Range(0, 96).Select(i =>
            {
                string sample = heavy ? "Measuring the motion of a longer mixed line 逐字动画与长句折行 " + i
                    : i % 3 == 0 ? "Quick timing check with a longer line for wrapping" : "窗口全屏换行测试与逐字进度校验";
                // Exact integer intervals for the live clock comparison below.
                // Keep the long wrapping stress sequence at cues 24-28 intact.
                if (heavy) sample = i switch
                {
                    5 => "逐字对照",
                    6 => "连续逐字速度对照测试",
                    7 => "长音节",
                    _ => sample
                };
                return new LyricLine
                {
                    Time = TimeSpan.FromMilliseconds(i * period), Text = sample,
                    Translation = heavy || i % 4 == 0 ? "这是一条用于测量自动折行与行高变化的双语测试字幕。请观察下一行的移动。" : "双语字幕渲染测试",
                    Words = sample.Select((_, j) => heavy && i == 5
                        ? new LyricWord(j, 1, i * period + j * 448, 448)
                        : new LyricWord(j, 1, i * period + j * period / sample.Length, period / sample.Length)).ToList()
                };
            }).ToList();
        }
        _lyricsBound = false;
        OpenLyricsView_Click(this, new RoutedEventArgs());
        BigTitleText.Text = "月亮停在水面上";
        ImmersiveCreditsText.Text = demo ? "空格切换高亮   ·   P 定格   ·   Esc 退出" : "HDR 高亮自动检查";
        void Frame(long ms)
        {
            OnPositionUpdated(TimeSpan.FromMilliseconds(ms), TimeSpan.FromMilliseconds(period * phrases.Length));
            string label = ChkHdrHighlights.IsChecked == true ? HdrStatusText.Text : "HDR 高亮已关闭";
            if (ImmersiveAlbumRun.Text != label) ImmersiveAlbumRun.Text = label;
        }
        await Task.Delay(550);
        if (pacing)
        {
            if (measureLyrics && Environment.GetCommandLineArgs().Contains("--stress-lyrics"))
            {
                SweepPace.Value = 20;
                Check(_wordClock.SweepPace == 20, "Speed did not reach the playback clock");
                Console.WriteLine("PASS stress playback at 20%");
            }
            if (measureLyrics) await MeasureLyricPlaybackAsync(period, requireHdr);
            else await MeasurePacingAsync(period, phrases.Length, requireHdr);
            return;
        }
        Frame(2 * period + 1900);
        await Task.Delay(500);
        Check(_activeLyricIndex == 2 && ImmersiveLyricsLayer.IsVisible && ImmersiveLyricsLayer.Opacity == 1 &&
              _hdrRenderer == null, "Initial SDR layout or current lyric missing");
        // Render the standby drawing in isolation. Check the host separately:
        // native ink owns the focused row and WPF resumes under overlays.
        KaraokeText CueText(int index) =>
            LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement row &&
            FindDescendant<KaraokeText>(row) is { } text ? text : throw new InvalidOperationException("Missing lyric row");
        static int WpfInk(KaraokeText text)
        {
            int w = (int)Math.Ceiling(text.ActualWidth), h = (int)Math.Ceiling(text.ActualHeight);
            var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(text);
            byte[] pixels = new byte[4 * w * h];
            bitmap.CopyPixels(pixels, w * 4, 0);
            int painted = 0;
            for (int i = 3; i < pixels.Length; i += 4)
                if (pixels[i] > 0) ++painted;
            return painted;
        }
        int sdrPixels = WpfInk(CueText(2));
        Check(sdrPixels > 0, "No SDR reference ink");
        (FontWeight Weight, double Size, double Width, double Height, TextHintingMode Hinting) GlyphStyle()
        {
            if (LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(2) is not FrameworkElement row ||
                FindDescendant<KaraokeText>(row) is not { HighlightLayout: { } layout } text)
                throw new InvalidOperationException("Missing current lyric for HDR type comparison");
            return (text.FontWeight, text.FontSize, layout.Width, layout.Height, TextOptions.GetTextHintingMode(text));
        }
        var baseStyle = GlyphStyle();
        var screen = HdrDisplay.Read(new WindowInteropHelper(this).Handle);
        bool hdr = HdrHighlights.LyricExtra(screen, 45) > 0;
        Console.WriteLine($"{screen.Status} | Layered={AllowsTransparency}");
        Check(hdr || !requireHdr, "An HDR monitor with available headroom is required.");
        if (!demo) HighlightScene.VerifyPixels = true;
        ChkHdrHighlights.IsChecked = true;
        if (demo)
        {
            ImmersiveContentGrid.IsHitTestVisible = false;
            ImmersiveTransportPanel.Visibility = Visibility.Collapsed;
            ImmersiveTopBar.Children.Clear();
            var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            ImmersiveTopBar.Children.Add(bar);
            Button Add(string caption, Action click)
            {
                var button = new Button { Content = caption, Style = (Style)FindResource("LyricsToolbarButton") };
                button.Click += (_, _) => click();
                bar.Children.Add(button);
                return button;
            }
            var toggle = Add("关闭高亮", () => ChkHdrHighlights.IsChecked = !ChkHdrHighlights.IsChecked);
            var pause = Add("定格画面", () => { if (time.IsRunning) time.Stop(); else time.Start(); });
            var full = Add("全屏  F11", ToggleLyricsFullscreen);
            Add("退出对照", () => done.TrySetResult());
            time.Start();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
            timer.Tick += (_, _) =>
            {
                toggle.Content = ChkHdrHighlights.IsChecked == true ? "关闭高亮" : "开启高亮";
                full.Content = IsLyricsFullscreen ? "退出全屏  F11" : "全屏  F11";
                pause.Content = time.IsRunning ? "定格画面" : "继续演示";
                Frame((2 * period + 1900 + time.ElapsedMilliseconds) % (period * phrases.Length));
            };
            timer.Start();
            await done.Task;
            timer.Stop();
            return;
        }

        async Task Verify(int lyric, int art)
        {
            HdrLyricBoostSlider.Value = lyric;
            HdrCoverBoostSlider.Value = art;
            await Task.Delay(550);
            bool on = ChkHdrHighlights.IsChecked == true;
            Console.WriteLine($"On={on} Lyric={lyric}/{_hdrRenderer?.HasLyric} Cover={art}/{_hdrRenderer?.HasCover} {HdrStatusText.Text}");
            Check((_hdrRenderer?.HasLyric == true) == (on && hdr && lyric > 0) &&
                  (_hdrRenderer?.HasCover == true) == (on && hdr && art > 0), "Unexpected HDR layers");
            Check(HdrCompareButton.IsVisible == (on && hdr && (lyric > 0 || art > 0) &&
                HdrCompareSlot.ActualWidth >= 70), "Incorrect comparison button state");
            if (on && hdr)
                Check(HdrStatusText.Text.Contains(lyric == 0 ? "歌词高亮已关闭" : "白色歌词信号"),
                    "Incorrect lyric status");
            // Wait for both the debounce and the off-thread write.
            var limit = Stopwatch.StartNew();
            while (true)
            {
                var saved = AppSettingsService.Load();
                if (saved.EnableHdrHighlights == on && saved.HdrLyricBoost == lyric && saved.HdrCoverBoost == art &&
                    saved.HdrLyricPeakNits == _settings.HdrLyricPeakNits && saved.HdrBaseBrightness == _settings.HdrBaseBrightness) break;
                Check(limit.Elapsed < TimeSpan.FromSeconds(3), "HDR settings were not saved");
                await Task.Delay(40);
            }
        }
        await Verify(45, 65);
        Check(GlyphStyle() == baseStyle, "Enabling HDR changed the SDR font or its layout");
        Console.WriteLine("PASS HDR preserves lyric weight, font size, measured bounds and hinting");
        // The light fades out with the page. The device stays warm for re-entry.
        var warm = _hdrRenderer;
        // Freeze halfway through a non-opening CJK character. Exercise the
        // real brush and upload rather than recomputing the width in a test.
        Frame(2 * period + 1980);
        await Task.Delay(120);
        var textAtHalf = CueText(2);
        var parts = textAtHalf.HighlightRuns!.Parts;
        var (glyph, part) = parts[5];
        // Compare each glyph against its OWN final FP16 energy. Summing the
        // whole line hides a flash in a single letter behind all the lit ones.
        if (hdr)
        {
            var oldPeak = HdrLyricPeaks.Children.OfType<RadioButton>().Single(x => x.IsChecked == true);
            HdrLyricPeaks.Children.OfType<RadioButton>().Single(x => x.Tag.ToString() == "3000").IsChecked = true;
            await Verify(100, 65);
            var targets = parts.Skip(3).Take(3).Select(p => p.Part).ToArray();
            int[] slow = new int[targets.Length];
            bool distinct = true;
            foreach (int rate in new[] { 20, 100 })
            {
                SweepPace.Value = rate;
                var trace = targets.Select(_ => new List<double>()).ToArray();
                for (int ms = -120; ms <= 1416; ms += 12)
                {
                    Frame(2 * period + 1080 + ms);
                    await Task.Delay(24);
                    for (int j = 0; j < targets.Length; ++j)
                        trace[j].Add(warm!.GlyphEnergy(targets[j]));
                }
                for (int j = 0; j < targets.Length; ++j)
                {
                    double peak = trace[j].Max();
                    Check(peak > 0, "No light uploaded for timed glyph");
                    int At(double ratio) => trace[j].FindIndex(v => v >= ratio * peak) * 12 - 120 - 360 * j;
                    int duration = At(.9) - At(.1);
                    double jump = trace[j].Zip(trace[j].Skip(1), (a,b) => (b-a)/peak).Max();
                    Console.WriteLine($"GLYPH FP16 speed={rate} index={j} t10={At(.1)} t50={At(.5)} t90={At(.9)} rise={duration}ms max12ms={jump:P1}");
                if (rate == 20)
                {
                    slow[j] = At(.5);
                    Check(At(.1) >= 0 && At(.5) is >= 132 and <= 228 && At(.9) <= 360, "FP16 out of time");
                }
                else distinct &= slow[j] - At(.5) >= 24;
                    Check(jump < .15, "Abruptly lit glyph");
                }
            }
            Check(distinct, "20% and 100% have nearly identical half-light timestamps in FP16 lyrics");
            oldPeak.IsChecked = true;
            await Verify(45, 65);
            Frame(2 * period + 1980);
            await Task.Delay(100);
        }
        var box = KaraokeText.StrokeBounds(glyph);
        double origin = glyph.BaselineOrigin.X + box.Left;
        foreach (int duration in new[] { 75, 240, 360, 448, 1870 })
        {
            var focus = new KaraokeText.Slice(glyph, new LyricWord(0,1,0,duration),
                glyph.AdvanceWidths.Sum(), 0, glyph.AdvanceWidths.Sum(), textAtHalf.FontSize, box.Left, box.Right);
            var earlier = new double[duration+1];
            foreach (double speed in new[] { 20d, 40, 65, 79.9, 80, 100, 124, 168, 170 })
            {
                double previous = 0, previousTail = 0;
                int mid = -1;
                for (int i = 0; i <= duration; i++)
                {
                    focus.Update(i, speed);
                    double a = (focus.Ink.StartPoint.X - origin) / box.Width;
                    double b = (focus.Ink.EndPoint.X - origin) / box.Width;
                    double x = Math.Clamp((a+b)/2, 0, 1);
                    if (speed == 20) Check(Math.Abs(x-i/(double)duration) < 1e-6, "20% must traverse actual ink linearly");
                    Check(x >= earlier[i] - 1e-6, "Slower sweep overtook faster pace");
                    earlier[i] = x;
                    if (mid < 0 && x >= .5) mid = i;
                    Check(i == 0 || (a >= previousTail - 1e-6 && b >= previous - 1e-6), "Ink receded");
                    previousTail = a; previous = b;
                    Check(i != 0 || b <= 0, "Early word");
                    Check(i != duration || a >= 1, "Unfinished word");
                    if (i > 0 && i < duration) Check(x > 0 && x < 1, "Sweep finished early and waited");
                }
                if (speed == 100) Check(mid < .41 * duration, "Slider insensitive");
                if (speed == 170) Check(mid < .36 * duration, "Fast sweep insensitive");
            }
        }
        Console.WriteLine("PASS full stroke duration, ink position and exposure order at 9 speeds / 5 durations");
        double softWidth = (part.Ink.EndPoint.X - part.Ink.StartPoint.X) / box.Width;
        double centre = (part.Ink.StartPoint.X + part.Ink.EndPoint.X) / 2 - origin;
        int intermediate = warm?.SoftColumns() ?? 0;
        Check(softWidth is > .60 and <= .85 && Math.Abs(centre / box.Width - .65) < .01 &&
            parts[4].Part.IsLit && parts[6].Part.IsUnsung(1980 + 2 * period) &&
            (!hdr || intermediate >= 5), $"Hard edge or mistimed sweep width={softWidth:F2}, columns={intermediate}");
        Console.WriteLine($"PASS soft sweep width={softWidth:F2} of ink FP16 intermediate columns={intermediate}");
        foreach (var dt in new[] { -120, -30, 0, 30, 120, 0, -120 })
        {
            Frame(2 * period + 1800 + dt);
            await Task.Delay(60);
            var l = parts[4].Part;
            var r = parts[5].Part;
            if (dt <= 0) Check(r.IsUnsung(textAtHalf.HighlightPosition), "Early neighbour");
            if (dt >= 0) Check(l.IsLit, "Neighbour tail persisted");
            if (dt > 0) Check(!r.IsUnsung(textAtHalf.HighlightPosition), "Late neighbour");
        }
        Console.WriteLine("PASS no neighbouring spill, no wait and reverse seek");
        foreach (double speed in new[] { 20d, 40, 76.25, 170, 100 })
        {
            SweepPace.Value = speed;
            Frame(2 * period + 1980);
            await Task.Delay(80);
            double band = (part.Ink.EndPoint.X - part.Ink.StartPoint.X) / box.Width;
            int count = warm?.SoftColumns() ?? 0;
            Check(band is >= .53 and <= .85 && (!hdr || count >= 5), "Live gradient " + speed);
            Console.WriteLine($"PASS live sweep {speed}% width={band:P1} of ink FP16 intermediate columns={count}");
        }
        // Compare the same timestamps after the real slider passes through
        // the word clock and the FP16 upload. Check both directions while paused.
        foreach (int offset in new[] { 90, 180, 270 })
        {
            double lastPosition = -1, lastSignal = -1;
            foreach (double speed in new[] { 20d, 40, 100, 170 })
            {
                SweepPace.Value = speed;
                Frame(2 * period + 1800 + offset);
                await Task.Delay(85);
                double position = (part.Ink.EndPoint.X + part.Ink.StartPoint.X) / 2 - glyph.BaselineOrigin.X;
                double signal = hdr ? warm!.HighlightEnergy() : 0;
                Console.WriteLine($"SAMPLE {offset}ms speed={speed} position={position:F3} HDR={signal:F2}");
                Check(position > lastPosition && (!hdr || signal > lastSignal), "Live sweep inversion or stale highlight");
                lastPosition = position;
                lastSignal = signal;
            }
        }
        SweepPace.Value = 100;
        Frame(2 * period + 1900);
        await Task.Delay(100);
        if (hdr)
        {
            Check(CueText(2).FallbackHost?.Opacity == 0, "WPF doubled active native ink");
            int basePixels = WpfInk(CueText(2));
            double originalLeft = Left;
            var hwnd = new WindowInteropHelper(this).Handle;
            void MoveMessage(int message)
            {
                bool handled = false;
                WndProcHook(hwnd, message, IntPtr.Zero, IntPtr.Zero, ref handled);
            }
            int lost = 0, moves = 0;
            MoveMessage(0x0231); // WM_ENTERSIZEMOVE
            try
            {
                for (int i = 1; i <= 12; ++i)
                {
                    MoveMessage(0x0216); // WM_MOVING
                    Left = originalLeft + 3 * i;
                    await Task.Delay(24);
                    if (_hdrRenderer != warm || warm is not { HasCover: true, HasLyric: true }) ++lost;
                    if (Math.Abs(Left - originalLeft) > 1) ++moves;
                }
            }
            finally
            {
                MoveMessage(0x0232); // WM_EXITSIZEMOVE
                Left = originalLeft;
            }
            Console.WriteLine($"SDR pixels={sdrPixels}, base with HDR={basePixels}, moved={moves}, HDR missing={lost}/12");
            Check(moves > 0 && lost == 0, "Lost HDR on same-monitor move");
            Check(basePixels == sdrPixels, "HDR changed the underlying glyph coverage");
            await Task.Delay(200);
            Check(_hdrRenderer == warm && warm?.HasLyric == true, "Moving recreated the HDR scene");
            double originalWidth = Width;
            MoveMessage(0x0231);
            try
            {
                MoveMessage(0x0214); // WM_SIZING
                for (int i = 1; i <= 4; ++i)
                {
                    Width = originalWidth + i * 12;
                    await Task.Delay(64);
                    var row = CueText(2);
                    int pixels = WpfInk(row);
                    Check(_hdrRenderer == warm && warm?.HasLyric == true && pixels > 0,
                        $"Resize {i}: scene={_hdrRenderer == warm} HDR={warm?.HasLyric} WPF={pixels} " +
                        $"active={row.Singing} layout={row.HighlightRuns?.Layout == row.HighlightLayout} " +
                        $"valid={row.IsMeasureValid}/{row.IsArrangeValid} ready={row.HasSingingLayout}");
                }
            }
            finally
            {
                MoveMessage(0x0232);
                Width = originalWidth;
            }
            Console.WriteLine("PASS live resize and move without recreating the HDR scene");

            // Seek within one line. A previously lit syllable must upload a
            // completely dark tile again, not leave a trail behind the sweep.
            HighlightScene.TailVerified = false;
            Frame(2 * period - 30);
            await Task.Delay(120);
            Check(HighlightScene.TailVerified && WpfInk(CueText(2)) > 0, "Rewind lost the base or left old light");
            Frame(2 * period + 1900);

            // Inspect the actual base drawings as well as native targeting.
            // An owner pointer alone cannot catch a hole between two presents.
            await Task.Delay(200);
            // A plain line between two timed lines must emit light well
            // before it arrives. Checking just Lights(row) missed this bug.
            Frame(400);
            await Task.Delay(750);
            var plain = CueText(1);
            var samples = new List<(double Progress, double Travel, float Light)>();
            var transfer = new List<(double Progress, double Backing)>();
            warm!.LyricSample = (row, opacity) =>
            {
                if (ReferenceEquals(row, plain)) transfer.Add((plain.FocusProgress, plain.FallbackHost!.Opacity));
                if (ReferenceEquals(row, plain))
                    samples.Add((_lyricFollow.CueProgress, _lyricFollow.RemainingCueTravel, opacity));
            };
            try
            {
                // Time jumps to the start of the next vocal. In a real rest the
                // row can already have settled; this covers onset during travel.
                var play = Stopwatch.StartNew();
                while (play.ElapsedMilliseconds < 780)
                {
                    Frame(period + play.ElapsedMilliseconds);
                    await Task.Delay(10);
                }
            }
            finally { warm.LyricSample = null; }
            Check(_lyrics[1].Words.Count == 0 && _activeLyricIndex == 1 && samples.Count > 0 &&
                samples.Any(s => s.Progress is > .05 and < .45 && s.Travel > 9 && s.Light is > .02f and < 1) &&
                samples[^1].Light > .99f && samples[^1].Progress == 1 &&
                samples.Zip(samples.Skip(1)).All(pair => pair.First.Light <= pair.Second.Light + .001f),
                "Plain lyric stayed dark while moving, pulsed on arrival or failed to settle");
            if (_settings.EnableLyricBlur && SystemParameters.ClientAreaAnimation)
                Check(transfer.Any(v => v.Progress < .1) &&
                      transfer.Any(v => v.Progress is > .1 and < .9) &&
                      transfer.All(v => v.Progress == 0 || v.Backing == 0),
                    "Moving whole-line HDR has a second WPF drawing or skipped focus");
            Console.WriteLine($"PASS early whole-line HDR on moving lyrics, no second moving base ({samples.Count} samples)");
            Frame(2 * period + 1900);
            await Task.Delay(720);
            // Focus moves before the word begins. Freeze the word clock
            // before and just after the timestamp while WPF is still moving.
            var english = CueText(3);
            var savedUpload = HighlightScene.TextVerified;
            samples.Clear();
            try
            {
                warm.LyricSample = (row, opacity) =>
                {
                    if (ReferenceEquals(row, english))
                        samples.Add((_lyricFollow.CueProgress, _lyricFollow.RemainingCueTravel, opacity));
                };
                HighlightScene.TextVerified = false;
                Frame(3 * period - 96);
                await Task.Delay(85);
                Check(_activeLyricIndex == 3 && warm.Lights(english) && !HighlightScene.TextVerified,
                    "First word lit before its timestamp");
                samples.Clear();
                Frame(3 * period + 48);
                await Task.Delay(100);
                Check(HighlightScene.TextVerified &&
                    samples.Any(s => s.Progress < .5 && s.Travel > 9 && s.Light > .98f),
                    "No illuminated pixels on the opening English stroke during travel");
                Console.WriteLine("PASS English onset before centring, no pre-light");
            }
            finally
            {
                warm.LyricSample = null;
                HighlightScene.TextVerified |= savedUpload;
            }
            Frame(2 * period + 1900);
            await Task.Delay(720);
            // A 141 ms dispatcher stall can jump over a 105 ms handoff.
            // Check the host, since rendering its child alone ignores parent opacity.
            // The 7-token line ends 1080 ms before the next vocal.
            Frame(2 * period + 7 * 360 - 135);
            await Task.Delay(180);
            Check(_activeLyricIndex == 2 && warm.Lights(CueText(2)) &&
                  CueText(2).FallbackHost?.Opacity == 1,
                  "Departing row has no WPF standby ahead of a stalled cue");
            Console.WriteLine("PASS prepared WPF standby 135 ms before cue");
            int sampled = 0, stale = 0, unowned = 0, blank = 0;
            void SampleTarget(object? sender, EventArgs args)
            {
                ++sampled;
                for (int i = 1; i <= 3; ++i)
                {
                    var row = CueText(i);
                    bool targeted = _hdrRenderer?.Lights(row) == true;
                    if (i != _activeLyricIndex && targeted) ++stale;
                    if (i == _activeLyricIndex && !targeted) ++unowned;
                }
            }
            CompositionTarget.Rendering += SampleTarget;
            try
            {
                foreach (int index in new[] { 3, 2, 1, 2, 3, 2, 1, 2 })
                {
                    var outgoing = CueText(_activeLyricIndex);
                    Frame(index * period + 360);
                    // Check the first update too, before the transition settles.
                    var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void Presented(object? sender, EventArgs args)
                    {
                        CompositionTarget.Rendering -= Presented;
                        first.TrySetResult();
                    }
                    CompositionTarget.Rendering += Presented;
                    try { await first.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
                    finally { CompositionTarget.Rendering -= Presented; }
                    var incoming = CueText(index);
                    if (WpfInk(outgoing) == 0 || WpfInk(incoming) == 0) ++blank;
                    await Task.Delay(100);
                    Check(_activeLyricIndex == index && warm?.Lights(incoming) == true &&
                        WpfInk(incoming) > 0, $"Missing lyric or lost light target on cue {index}");
                    Frame(index * period + 20);
                    await Task.Delay(40);
                }
            }
            finally { CompositionTarget.Rendering -= SampleTarget; }
            Console.WriteLine($"Handoffs frames={sampled}, stale={stale}, unowned={unowned}, blank={blank}");
            Check(sampled > 0 && stale == 0 && unowned == 0 && blank == 0, "Stale, untargeted or blank cue during transition");
            Frame(2 * period + 1900);
            await Task.Delay(400);

            // While the composition tree is hidden, WPF must keep painting the
            // current cue. Switching cues under a flyout must not revive old ink.
            ToggleQualityMenu(BigQualityBadge, MusicSource.Netease);
            await Task.Delay(330);
            Check(QualityCard.IsVisible && warm is { HasLyric: false, HasCover: false } &&
                WpfInk(CueText(2)) > 0 && CueText(2).FallbackHost?.Opacity == 1, "Missing WPF fallback under quality flyout");
            Frame(3 * period + 600);
            await Task.Delay(200);
            Check(WpfInk(CueText(3)) > 0 && warm?.Lights(CueText(2)) == false, "Stale cue under flyout");
            CloseQualityMenu();
            await Task.Delay(350);
            Check(!QualityCard.IsVisible && warm?.HasLyric == true && warm.Lights(CueText(3)) &&
                WpfInk(CueText(3)) > 0, "Wrong cue after flyout");
            BeginLyricBrowse();
            await Task.Delay(120);
            Check(warm is { HasLyric: false, HasCover: true } && WpfInk(CueText(3)) > 0,
                "Browsing hid the base lyric or cover");
            EndLyricBrowse(recenter: true);
            Frame(2 * period + 1900);
            await Task.Delay(480);
            Check(_hdrRenderer == warm && warm?.Lights(CueText(2)) == true && !warm.Lights(CueText(3)) &&
                WpfInk(CueText(2)) > 0, "Wrong lyric after browsing and rewinding");
            Console.WriteLine("PASS flyout cue change, browsing, rewind and HDR handoff");
        }
        HdrBaseSlider.Value = 85;
        await Verify(70, 38);
        Check(_hdrBase == (hdr ? 85 : 100) && _hdrRenderer == warm, "SDR base influenced HDR scene");
        if (hdr)
        {
            var pressed = typeof(System.Windows.Controls.Primitives.ButtonBase).GetProperty("IsPressed")!;
            pressed.SetValue(HdrCompareButton, true);
            Check(_hdrBase == 100 && ShellBaseTone.Visibility == Visibility.Collapsed, "Comparison left a tint");
            await Task.Delay(80);
            Check(warm is { HasLyric: false, HasCover: false }, "Comparison left scene visible");
            Check(WpfInk(CueText(2)) > 0 && CueText(2).FallbackHost?.Opacity == 1, "Comparison lost the SDR lyric");
            pressed.SetValue(HdrCompareButton, false);
            Check(_hdrRenderer == warm && _hdrBase == 85, "Comparison did not restore the scene");
            // Exercise a display update through the production handler, without
            // changing global Windows display settings on the test computer.
            ApplyHdrDisplay(HdrDisplay.FromPq(200, 1000, 500));
            Check(_hdrRenderer == warm && _hdrBase == 85, "White-level change rebuilt the device");
            ApplyHdrDisplay(new(false, 80, 80, "SDR"));
            Check(WpfInk(CueText(2)) > 0, "SDR transition blanked the current lyric");
            Check(_hdrBase == 100 && _hdrRenderer == null && !_hdrAttached && !HdrCompareButton.IsVisible,
                "SDR left HDR content active");
            ApplyHdrDisplay(screen);
            await Verify(70, 38);
            warm = _hdrRenderer;
            Check(warm != null && _hdrBase == 85, "HDR did not recover after SDR");
            Console.WriteLine("PASS comparison, simulated white change, HDR to SDR and back");
        }
        HdrBaseSlider.Value = 150;
        Check(_hdrBase == (hdr ? 150 : 100), "SDR upper limit");
        ResetHdrBase_Click(this, new RoutedEventArgs());
        Check(_hdrBase == 100 && HdrBaseSlider.Value == 100, "SDR reset");
        CloseLyricsView_Click(this, new RoutedEventArgs());
        await Task.Delay(480);
        Check(!ImmersiveLyricsLayer.IsVisible && _hdrRenderer?.HasLyric != true &&
            _hdrRenderer?.HasCover != true && !HdrCompareButton.IsVisible, "Stale HDR after leaving lyrics");
        Check(!hdr || (warm != null && _hdrRenderer == warm && !_hdrAttached), "Home did not park HDR");
        EnsureHdrScene();
        Check(!_hdrAttached && _hdrRenderer == warm, "Display poll restarted a dormant HDR scene");
        int earlyFrames = 0;
        double earliest = 1;
        void Observe(object? s, EventArgs args)
        {
            double alpha = ImmersiveLyricsLayer.Opacity;
            if (alpha > 0 && alpha < .99 && _hdrRenderer?.HasLyric == true)
            {
                earliest = Math.Min(earliest, alpha);
                earlyFrames++;
            }
        }
        CompositionTarget.Rendering += Observe;
        OpenLyricsView_Click(this, new RoutedEventArgs());
        BigCoverImage.Source = cover;
        Frame(2 * period + 1900);
        await Task.Delay(550);
        CompositionTarget.Rendering -= Observe;
        Console.WriteLine($"Entry: {earlyFrames} lit transition frames, first at opacity {earliest:0.000}");
        Check(!hdr || (earlyFrames > 0 && earliest < .85 && _hdrRenderer == warm), "Late HDR entry");
        await Verify(45, 65);
        ToggleLyricsFullscreen();
        Check(IsLyricsFullscreen, "Could not enter full screen");
        await Verify(45, 65);
        var dpi = VisualTreeHelper.GetDpi(this);
        Console.WriteLine($"Fullscreen {ActualWidth * dpi.DpiScaleX:0}x{ActualHeight * dpi.DpiScaleY:0}");
        if (hdr)
        {
            var original = Look;
            ChangeLook(original with { LyricsBackdrop = "DominantBlur", Motion = true });
            HdrBaseSlider.Value = 80;
            Frame(2 * period + 320);
            PrepareNextLyric(2);
            await Task.Delay(470);
            Check(AmbientBlobsLayer.IsVisible && !LyricVeil.IsVisible && _hdrBase == 80,
                "Flow base brightness was not isolated from the static veil");
            Check(_wordClock.Next != null, "Next timed lyric was not prepared");
            async Task SampleFlow(bool compare)
            {
                var pressed = typeof(System.Windows.Controls.Primitives.ButtonBase).GetProperty("IsPressed")!;
                pressed.SetValue(HdrCompareButton, compare);
                Frame(2 * period + 320);
                await Task.Delay(320);
                List<double> gaps = [];
                var pulse = Stopwatch.StartNew();
                double last = 0;
                int lit = 0;
                void Advance(object? sender, EventArgs args)
                {
                    double now = pulse.Elapsed.TotalMilliseconds;
                    if (last > 0) gaps.Add(now - last);
                    last = now;
                    if (_hdrRenderer?.HasLyric == true) ++lit;
                    Frame(2 * period + 320 + Math.Min(1940, (long)now));
                }
                CompositionTarget.Rendering += Advance;
                try { await Task.Delay(1900); }
                finally { CompositionTarget.Rendering -= Advance; }
                gaps.Sort();
                Check(gaps.Count > 0 && (compare ? lit == 0 : lit > 0), "Flow rendering or comparison failed");
                Console.WriteLine($"Flow {(compare ? "comparison" : "HDR")} WPF callbacks={gaps.Count+1} lit={lit} elapsed={last:0}ms p95={gaps[(int)(gaps.Count*.95)]:0.00}ms");
            }
            await SampleFlow(true);
            await SampleFlow(false);
            Frame(3 * period + 700);
            await Task.Delay(680);
            Check(_activeLyricIndex == 3 && _hdrRenderer?.HasLyric == true, "Missing HDR after line change");
            ChangeLook(original);
            ResetHdrBase_Click(this, new RoutedEventArgs());
            Frame(2 * period + 1900);
            await Verify(45, 65);
        }
        ToggleLyricsFullscreen();
        Check(!IsLyricsFullscreen, "Could not leave full screen");
        await Verify(45, 65);
        SetCoverFocusMode(true, animate: false);
        await Task.Delay(110);
        Check(_hdrRenderer?.HasLyric != true, "Lyrics still lit in focus mode");
        SetCoverFocusMode(false, animate: true);
        Frame(2 * period + 1900);
        await Task.Delay(40);
        if (ImmersiveRightLyricsColumn.Opacity == 0)
            Check(_hdrRenderer?.HasLyric != true, "Lyric light appeared before the text");
        await Task.Delay(500);
        await Verify(45, 65);
        SettingsOverlay.Visibility = Visibility.Visible;
        await Task.Delay(150);
        Check(_hdrRenderer == null && !HdrCompareButton.IsVisible, "HDR rendered across the settings overlay");
        if (HdrStatusText.Parent is FrameworkElement panel && panel.IsVisible)
        {
            panel.BringIntoView();
            await Task.Delay(250);
            Check(panel.ActualWidth > 0 && HdrBaseSlider.ActualWidth > 80, "HDR adjustment area too narrow");
            var preview = new RenderTargetBitmap((int)Math.Ceiling(panel.ActualWidth * dpi.DpiScaleX),
                (int)Math.Ceiling(panel.ActualHeight * dpi.DpiScaleY), 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            var card = new DrawingVisual();
            using (var dc = card.RenderOpen())
            {
                Rect bounds = new(panel.RenderSize);
                dc.DrawRectangle(IsCurrentThemeLight ? Brushes.WhiteSmoke : Brushes.Black, null, bounds);
                dc.DrawRectangle(new VisualBrush(panel) { Stretch = Stretch.Fill }, null, bounds);
            }
            preview.Render(card);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(preview));
            using var file = File.Create(Path.Combine(AppPaths.DataDirectory, "hdr-settings.png"));
            png.Save(file);
        }
        if (hdr)
        {
            _hdrFailed = true;
            RefreshHdrHighlights();
            await Task.Delay(250);
            Check(HdrStatusText.Text.Contains("高亮图层暂不可用"), "Monitor poll hid the renderer error");
        }
        SettingsOverlay.Visibility = Visibility.Collapsed;
        await Verify(0, 0);
        Check(_hdrRenderer == null && !_hdrAttached, "Zero-strength highlighter still rendering");
        await Verify(0, 150);
        Check(WpfInk(CueText(2)) > 0, "Cover-only HDR hid the lyric");
        await Verify(100, 0);
        Check(HdrLyricPeaks.Children.Count == 8, "Missing lyric signal options");
        foreach (System.Windows.Controls.RadioButton choice in HdrLyricPeaks.Children)
        {
            choice.IsChecked = true;
            Check($"{_settings.HdrLyricPeakNits}" == choice.Tag.ToString(), "Incorrect peak selection");
            await Verify(100, 0);
        }
        ((System.Windows.Controls.RadioButton)HdrLyricPeaks.Children[0]).IsChecked = true;
        await Verify(100, 0);
        if (hdr) Check(HighlightScene.BaseVerified && HighlightScene.ArtVerified && HighlightScene.TextVerified && HighlightScene.TailVerified,
            "Missing GPU verification for cover or lyric");
        await CheckCueMatrixAsync(hdr, CueText, WpfInk);
        ChkHdrHighlights.IsChecked = false;
        await Verify(100, 0);
        if (hdr) await CheckCueMatrixAsync(false, CueText, WpfInk);
        Check(_hdrRenderer == null && BigCoverImage.Source == cover && _lyrics[2].IsActive, "SDR restore failed");
        Check(WpfInk(CueText(2)) > 0 && CueText(2).FallbackHost?.Opacity == 1, "Renderer disposal lost the base ink");
        ChkHdrHighlights.IsChecked = true;
        HdrLyricBoostSlider.Value = 38;
        HdrCoverBoostSlider.Value = 49;
        ChkHdrHighlights.IsChecked = false;
        await Verify(38, 49);
        Check(!_hdrAttached && _hdrPoll?.IsEnabled != true, "Disabled HDR still polling or rendering");
        Console.WriteLine(hdr ? "PASS: HDR layer switching and settings" : "PASS: SDR fallback and settings (HDR layers not tested)");
    }
}
