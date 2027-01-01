using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // Read the composed SDR pixels, including WPF colour interpolation and side bearings.
    // No lyrics, audio or account data are required.
    private static void CheckSdrSweep()
    {
        int[] durations = [448, 448, 448, 512, 424, 474, 462];
        var words = durations.Select((n, i) => new LyricWord(i, 1, durations.Take(i).Sum(), n)).ToArray();
        var clock = new LyricWordClock();
        clock.SetPace(20);
        var line = new KaraokeText {
            Clock = clock, FontSize = 64, LineHeight = 96,
            FontFamily = new FontFamily("Microsoft YaHei UI"), FontWeight = FontWeights.Bold,
            Highlight = Brushes.White, Foreground = clock.RestingBrush, Singing = true,
            DataContext = new LyricLine { Text = "春风轻拂过山间", Words = words }
        };
        const int w = 480, h = 104;
        line.Measure(new Size(w,h)); line.Arrange(new Rect(0,0,w,h)); line.UpdateLayout();
        var sheet = new WriteableBitmap(w, 9*h, 96, 96, PixelFormats.Pbgra32, null);
        double[] Capture(int ms, int k = -1)
        {
            line.ShowPosition(ms);
            var frame = new RenderTargetBitmap(w,h,96,96,PixelFormats.Pbgra32);
            frame.Render(line);
            var data = new byte[w*h*4];
            frame.CopyPixels(data,w*4,0);
            if (k>=0) sheet.WritePixels(new Int32Rect(0,k*h,w,h),data,w*4,0);
            var columns = new double[w];
            for(int i=0;i<data.Length;i+=4) columns[i/4%w]+=data[i];
            return columns;
        }
        var gray = Capture(-10);
        var white = Capture(durations.Sum()+100);
        var parts = line.HighlightRuns!.Parts;
        if (parts.Count != 7) throw new InvalidOperationException("Missing WPF glyph runs");
        var maxError = 0d;
        var leak = 0d;
        for (int j=0; j<parts.Count; ++j)
        {
            var run = parts[j].Run;
            var bounds = run.ComputeInkBoundingBox();
            var left = run.BaselineOrigin.X + bounds.Left;
            var samples = new List<double>();
            for(int k=0;k<=8;k++)
            {
                var ink = Capture(words[j].StartMs+(int)Math.Round(durations[j]*k/8d),j==1?k:-1);
                var levels = new List<double>();
                for (int x=0;x<w;x++)
                {
                    double range = white[x]-gray[x];
                    if(range<350)continue;
                    double amount = Math.Clamp((ink[x]-gray[x])/range,0,1);
                    if (x+.5>=left && x+.5<=left+bounds.Width) levels.Add(amount);
                    else if(x < left-2) leak=Math.Max(leak,1-amount);
                    else if(x > left+bounds.Width+2) leak=Math.Max(leak,amount);
                }
                double brightness = levels.Average();
                samples.Add(brightness);
                maxError=Math.Max(maxError,Math.Abs(brightness-k/8d));
            }
            Console.WriteLine($"SDR glyph={j} ms={durations[j]} samples={string.Join(",",samples.Select(v=>v.ToString("F3")))}");
        }
        Console.WriteLine($"SDR maxError={maxError:F3} adjacent={leak:F3}");
        if (Environment.GetEnvironmentVariable("PURETUNE_SWEEP_STRIP") == "1")
        {
            using var stream = File.Create(Path.Combine(CloudLitePlayer.Services.AppPaths.DataDirectory, "sdr-strip.png"));
            var encoder=new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(sheet)); encoder.Save(stream);
        }
        if(maxError>.10 || leak>.04) throw new InvalidOperationException("Uneven SDR progression or adjacent character lit");
        Console.WriteLine("PASS SDR painted pixels over seven contiguous uneven syllables at 20%");

        // Independent of the brush formula: check the crossing against the
        // physical outline and verify painted pixels bracketing each join.
        line.DataContext = new LyricLine {
            Text = "山林间", Words = [new(0,1,0,192), new(1,1,192,448), new(2,1,640,2323)]
        };
        line.Measure(new Size(w,h)); line.Arrange(new Rect(0,0,w,h)); line.UpdateLayout();
        var dark = Capture(0);
        var lit = Capture(2963);
        foreach (var (j, start, duration) in new[] { (0,0,192), (1,192,448), (2,640,2323) })
        {
            var (glyph, part) = line.HighlightRuns!.Parts[j];
            var outline = glyph.BuildGeometry().Bounds;
            var columns = Enumerable.Range(0, w).Where(x => x+.5 >= outline.Left &&
                x+.5 <= outline.Right && lit[x]-dark[x] > 80).ToArray();
            foreach (double fraction in new[] { .01, .25, .5, .75, .99 })
            {
                line.ShowPosition(start + duration * fraction);
                double center = (part.Ink.StartPoint.X + part.Ink.EndPoint.X) / 2;
                if (Math.Abs(center - (outline.Left + fraction * outline.Width)) > .51)
                    throw new InvalidOperationException($"Sweep spent time outside stroke {j} at {fraction}");
            }
            var early = Capture(start + (int)Math.Ceiling(.025 * duration));
            var late = Capture(start + (int)Math.Floor(.975 * duration));
            if (!columns.Any(x => early[x]-dark[x] > 12) || !columns.Any(x => lit[x]-late[x] > 12))
                throw new InvalidOperationException($"Blank lead or stalled tail at {j}");
        }
        Console.WriteLine("PASS contiguous 192/448/2323 ms outline travel and first/last 2.5% painted");

        // A provider may give a whole phrase a single timestamp. Avoid
        // restarting the wipe on each wrapped fragment, or lighting a rest.
        line.DataContext = new LyricLine {
            Text = "I山水",
            Words = [new(0,1,0,650), new(1,2,850,900)]
        };
        line.Measure(new Size(108, 320));
        line.Arrange(new Rect(0, 0, 108, 320));
        line.UpdateLayout();
        _ = Capture(0);
        var split = line.HighlightRuns!.Parts;
        if (split.Count != 3) throw new InvalidOperationException("Missing split glyph runs");
        var first = split[0];
        line.ShowPosition(325);
        var narrow = first.Run.BuildGeometry().Bounds;
        var half = (first.Part.Ink.StartPoint.X + first.Part.Ink.EndPoint.X) / 2;
        if (Math.Abs(half - narrow.Left - narrow.Width / 2) > .01)
            throw new InvalidOperationException("Narrow initial letter swept the side bearing");
        line.ShowPosition(800);
        if (!first.Part.IsLit || !split[1].Part.IsUnsung(800) || !split[2].Part.IsUnsung(800))
            throw new InvalidOperationException("Real pause was not respected");
        line.ShowPosition(1075);
        double front = split[1].Part.Ink.EndPoint.X;
        if (front <= split[1].Run.BaselineOrigin.X || !split[2].Part.IsUnsung(1075))
            throw new InvalidOperationException("Split word swept simultaneously");
        line.ShowPosition(1750);
        if (split.Any(p => !p.Part.IsLit)) throw new InvalidOperationException("Incomplete split word");
        line.ShowPosition(1075);
        if (front != split[1].Part.Ink.EndPoint.X || !split[2].Part.IsUnsung(1075))
            throw new InvalidOperationException("Rewind retained the previous wipe");
        Console.WriteLine("PASS narrow initial, true rest, wrapped CJK token and rewind");
    }
}
