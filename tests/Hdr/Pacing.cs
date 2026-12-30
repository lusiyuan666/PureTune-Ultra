using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // Count distinct WPF composition callbacks. This is not a display scanout measurement.
    private async Task MeasurePacingAsync(int period, int count, bool requireHdr)
    {
        static void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException(reason);
        }
        var display = HdrDisplay.Read(new WindowInteropHelper(this).Handle);
        Check(!requireHdr || display.Enabled, "An active HDR output is required");
        var dpi = VisualTreeHelper.GetDpi(this);
        Console.WriteLine($"DISPLAY {display.Status} dpi={dpi.DpiScaleX} forced={DisplayRenderGuard.ReadTargets()} " +
            $"layered={AllowsTransparency} renderer={RenderOptions.ProcessRenderMode} target={EffectiveAnimationFps}");
        ChkHdrHighlights.IsChecked = true;
        HdrLyricBoostSlider.Value = 100;
        HdrCoverBoostSlider.Value = 16;
        HdrBaseSlider.Value = 90;
        HdrLyricPeaks.Children.OfType<RadioButton>().Single(x => x.Tag.ToString() == "3000").IsChecked = true;
        ChangeLook(Look with { LyricsBackdrop = "DominantBlur", Motion = true });
        var duration = TimeSpan.FromMilliseconds(period * count);
        void Step(double t) => OnPositionUpdated(TimeSpan.FromMilliseconds(period * 2 + t), duration);
        foreach (var mode in new[] { "window", "full", "sdr", "full" })
        {
            if ((mode != "window") != IsLyricsFullscreen) ToggleLyricsFullscreen();
            ChkHdrHighlights.IsChecked = mode != "sdr";
            Step(100);
            await Task.Delay(950);
            var gaps = new List<double>(2000);
            var transitions = new List<double>(800);
            var clock = Stopwatch.StartNew();
            double first = -1, last = 0;
            int lit = 0, focused = 0, colored = 0, sampled = 0;
            float maximum = 0;
            var levels = new HashSet<int>();
            var prior = TimeSpan.MinValue;
            void Tick(object? sender, EventArgs e)
            {
                var at = ((RenderingEventArgs)e).RenderingTime;
                if (at == prior) return;
                prior = at;
                double t = clock.Elapsed.TotalMilliseconds;
                if (first < 0) first = t;
                else
                {
                    gaps.Add(t - last);
                    if ((t + 300) % period < 850) transitions.Add(t - last);
                }
                last = t;
                if (_hdrRenderer is { HasLyric: true } renderer)
                {
                    lit++;
                    if (lit % 25 == 1 && renderer.CheckRestingPixels()) sampled++;
                    var sigma = renderer.FocusSigma;
                    if (sigma > 0)
                    {
                        focused++;
                        levels.Add((int)Math.Round(sigma * 100));
                        maximum = Math.Max(maximum, sigma);
                    }
                    if (renderer.RestingTone == _wordClock.RestingBrush.Color) colored++;
                }
                Step(300 + t);
            }
            CompositionTarget.Rendering += Tick;
            try { await Task.Delay(4 * period - 360); }
            finally { CompositionTarget.Rendering -= Tick; }
            Check(gaps.Count > 0 && transitions.Count > 0 && _activeLyricIndex >= 5 &&
                AmbientBlobsLayer.IsVisible, "Incomplete fullscreen pacing sample");
            if (mode == "sdr") Check(lit == 0, "Stale HDR ink in SDR");
            else if (requireHdr) Check(lit > 0, "No HDR lyric signal during pacing test");
            Console.WriteLine($"FOCUS capable={_hdrRenderer?.SupportsFocus} count={focused} levels={levels.Count} max={maximum:F2} matched={colored}/{lit} pixels={sampled} tone={_wordClock.RestingBrush.Color}");
            if (mode != "sdr" && requireHdr)
            {
                Check(sampled >= 5 && colored >= lit * .98, "No shared HDR resting tone");
                if (System.Windows.SystemParameters.ClientAreaAnimation)
                    Check(levels.Count >= 8 && focused < lit * .60 && _hdrRenderer?.SupportsFocus == true,
                        "Gradual HDR focus missing or never cleared");
            }
            gaps.Sort();
            transitions.Sort();
            static double P(List<double> a, double q) => a[(int)(q * (a.Count - 1))];
            Console.WriteLine($"RESULT {mode} {ActualWidth * dpi.DpiScaleX:F0}x{ActualHeight * dpi.DpiScaleY:F0} " +
                $"lit={lit} intervals={gaps.Count} hz={1000 * gaps.Count / (last - first):F1} " +
                $"p50={P(gaps,.5):F2} p95={P(gaps,.95):F2} p99={P(gaps,.99):F2} max={P(gaps,1):F2} " +
                $"move95={P(transitions,.95):F2} over10={gaps.Count(x => x > 10)} over20={gaps.Count(x => x > 20)}");
        }
    }
}
