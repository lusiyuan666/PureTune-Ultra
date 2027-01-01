using System.Diagnostics;
using System.IO;
using CloudLitePlayer.Models;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // Exercise the production translation toggle, virtualization, word sweep and line changes.
    // Drive the real local decoder, playback timer, spectrum, word and background clocks.
    // The file contains silence. Frame times describe WPF callbacks only.
    private async Task MeasureLyricPlaybackAsync(int period, bool hdr)
    {
        if (hdr && !HdrDisplay.Read(new WindowInteropHelper(this).Handle).Enabled)
            throw new InvalidOperationException("An active HDR output is required");
        ChkHdrHighlights.IsChecked = hdr;
        ChangeLook(Look with { LyricsBackdrop = "DominantBlur", Motion = true });
        var dpi = VisualTreeHelper.GetDpi(this);
        _settings.AutoHideImmersiveControls = true;
        SyncImmersiveAutoHideTimer();
        var file = Path.Combine(AppPaths.DataDirectory, "clock.wav");
        const int rate = 44100, seconds = 65, length = rate * 2 * seconds;
        using (var writer = new BinaryWriter(File.Create(file)))
        {
            writer.Write("RIFF"u8); writer.Write(length + 36); writer.Write("WAVEfmt "u8);
            writer.Write(16); writer.Write((short)1); writer.Write((short)1);
            writer.Write(rate); writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
            writer.Write("data"u8); writer.Write(length); writer.Write(new byte[length]);
        }
        var track = new TrackItem { Source = MusicSource.Local, LocalFilePath = file, Name = "Clock", Id = 7, DurationMs = seconds * 1000 };
        _player.TrackChanged -= OnTrackChanged;
        _player.ListeningTick -= ObserveListening;
        _player.Volume = .01;
        var start = TimeSpan.FromMilliseconds(period * 24 - 850);
        if (!await _player.PlayUrlAsync(track, file, true, startPosition: start))
            throw new InvalidOperationException("Silent local playback failed");
        foreach (var (full, translated) in new[] { (true, true), (true, false), (false, false), (false, true) })
        {
            if (IsLyricsFullscreen != full) ToggleLyricsFullscreen();
            if (_settings.ShowLyricsTranslation != translated)
                LyricsTranslationBtn_Click(this, new System.Windows.RoutedEventArgs());
            _player.Seek(start);
            await Task.Delay(1150);
            // Capture four full changes, not the seek or fullscreen entrance.
            var gaps = new List<double>(2000);
            var motion = new List<double>(1000);
            var stable = new List<double>(1000);
            int previous = _activeLyricIndex;
            int clockFrames = 0;
            double phase = _wavePhase;
            var trace = new List<(double Ms, int Cue, double Offset, double Y, double Travel, double Ink)>(2000);
            long origin = Stopwatch.GetTimestamp();
            var clock = Stopwatch.StartNew();
            int changes = 0, framesHdr = 0;
            int beforeMasks = _hdrRenderer?.AdoptedMasks ?? 0;
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            double first = -1, last = 0;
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
                    (_wordClock.Position % period < 960 ? motion : stable).Add(t - last);
                }
                last = t;
                if (_hdrRenderer is { HasLyric: true } renderer)
                {
                    framesHdr++;
                    renderer.CheckWarmMasks();
                }
                if (_wordClock.IsRendering) clockFrames++;
                if (LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(_activeLyricIndex) is System.Windows.FrameworkElement row)
                    trace.Add((t, _activeLyricIndex, LyricsScrollViewer.VerticalOffset, row.TranslatePoint(new(), LyricsScrollViewer).Y + row.ActualHeight/2,
                        _lyricFollow.RemainingCueTravel, _wordClock.Position));
                if (_activeLyricIndex != previous) { changes++; previous = _activeLyricIndex; }
            }
            CompositionTarget.Rendering += Tick;
            // Capture starts ~300 ms into cue 24. Long bilingual rows can need
            // 900 ms + 50 ms lead to settle. Leave a margin for the audio
            // buffer and still stop well before cue 29 (period is 1800 ms).
            try { await Task.Delay(4 * period + 1000); }
            finally { CompositionTarget.Rendering -= Tick; }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            File.WriteAllLines(Path.Combine(AppPaths.DataDirectory, $"trace-{full}-{translated}.csv"),
                trace.Select(x=> FormattableString.Invariant($"{x.Ms:F3},{x.Cue},{x.Offset:F3},{x.Y:F3},{x.Travel:F3},{x.Ink:F3}")));
            var peaks = new List<double>();
            foreach (var cue in trace.GroupBy(x => x.Cue))
            {
                var row = cue.ToArray();
                if (cue.Key == 24) continue;
                if (!row.Any(x => x.Travel > 1) || row[^1].Travel > 1)
                    throw new InvalidOperationException($"Cue {cue.Key} missing movement or did not settle");
                for (int i = 1; i < row.Length; ++i)
                {
                    double step = row[i-1].Y - row[i].Y;
                    if (step < -1.0) throw new InvalidOperationException($"Cue {cue.Key} reversed {step:F2} DIP");
                    if (step > .05) peaks.Add(step * dpi.DpiScaleY);
                }
            }
            peaks.Sort();
            if (!_player.IsPlaying || _wavePhase == phase || clockFrames == 0 || peaks.Count == 0 || changes != 4 || _activeLyricIndex != 28 || motion.Count < 10 || stable.Count < 10 ||
                _lyrics[28].DisplayTranslation != translated || !AmbientBlobsLayer.IsVisible ||
                hdr != (framesHdr > 0) || full != IsLyricsFullscreen)
                throw new InvalidOperationException($"Invalid lyric run: wave={_wavePhase - phase} frames={clockFrames} changes={changes} index={_activeLyricIndex} motion={motion.Count} stable={stable.Count} hdr={framesHdr}");
            int masks = (_hdrRenderer?.AdoptedMasks ?? 0) - beforeMasks;
            if (hdr && (framesHdr < gaps.Count * .9 || (EffectiveAnimationFps >= 60 && masks < 2)))
                throw new InvalidOperationException($"Missing HDR coverage or prepared masks: {framesHdr}/{gaps.Count}, masks={masks}");
            gaps.Sort(); motion.Sort(); stable.Sort();
            static double P(List<double> a, double q) => a[(int)(q * (a.Count - 1))];
            Console.WriteLine($"LYRICS qpc={origin} {ActualWidth*dpi.DpiScaleX:F0}x{ActualHeight*dpi.DpiScaleY:F0} trans={translated} layered={AllowsTransparency} target={EffectiveAnimationFps} hdr={framesHdr} adopted={masks} " +
                $"hz={1000*gaps.Count/(last-first):F1} p50={P(gaps,.5):F2} p95={P(gaps,.95):F2} p99={P(gaps,.99):F2} max={gaps[^1]:F2} " +
                $"move95={P(motion,.95):F2} steady95={P(stable,.95):F2} over10={gaps.Count(x=>x>10)} over20={gaps.Count(x=>x>20)} " +
                $"step95px={P(peaks,.95):F2} maxStepPx={peaks[^1]:F2} frames={clockFrames} KB={allocated/1024}");
        }
        if (Environment.GetCommandLineArgs().Contains("--stress-lyrics"))
            await CompareLiveSweeps(period);
        _player.StopImmediatelyForSwitch();
    }

    // Exercise the real mixer, slider, presentation clock and visible WPF runs.
    // Measure wall time between the two strokes, independent of arrival delay.
    // Bracket each crossing. Counting the first frame after each threshold
    // can add or subtract a whole refresh interval, especially on slow outputs.
    private static double Crossing(double time0, double x0, double time1, double x1, double threshold)
    {
        if (!(time1 > time0 && x0 < threshold && x1 >= threshold))
            throw new InvalidOperationException($"Unbracketed sweep at {threshold}: {x0} -> {x1}");
        return time0 + (time1 - time0) * ((threshold - x0) / (x1 - x0));
    }

    private async Task CompareLiveSweeps(int period)
    {
        foreach (bool full in new[] { false, true })
        {
            if (IsLyricsFullscreen != full) ToggleLyricsFullscreen();
            await Task.Delay(520);
            var elapsed = new Dictionary<(int, int), double>();
            foreach (int speed in new[] { 100, 20, 40, 170 })
            {
                SweepPace.Value = speed;
                var passes = new Dictionary<(int, int), (double Start, double Finish, int Frames, double RawStart, double RawEnd)>();
                var previous = new Dictionary<(int, int), (double Time, double X)>();
                var boxes = new Dictionary<GlyphRun, System.Windows.Rect>();
                _player.Seek(TimeSpan.FromMilliseconds(5 * period - 380));
                var watch = Stopwatch.StartNew();
                TimeSpan? lastFrame = null;
                void Sample(object? sender, EventArgs args)
                {
                    if (args is not RenderingEventArgs frame || frame.RenderingTime == lastFrame) return;
                    lastFrame = frame.RenderingTime;
                    int which = _activeLyricIndex;
                    if (which is < 5 or > 7 ||
                        LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(which) is not System.Windows.FrameworkElement row ||
                        FindDescendant<Helpers.KaraokeText>(row) is not { HighlightRuns: { } runs } text) return;
                    double now = watch.Elapsed.TotalMilliseconds;
                    for (int j = 1; j < runs.Parts.Count - 1; ++j)
                    {
                        var (glyph, slice) = runs.Parts[j];
                        if (!boxes.TryGetValue(glyph, out var box))
                            boxes[glyph] = box = Helpers.KaraokeText.StrokeBounds(glyph);
                        double x = ((slice.Ink.StartPoint.X + slice.Ink.EndPoint.X) * .5 -
                            glyph.BaselineOrigin.X - box.Left) / box.Width;
                        var word = _lyrics[which].Words[j];
                        double phase = Math.Clamp((text.HighlightPosition - word.StartMs) / word.DurationMs, 0, 1);
                        if (speed == 20 && Math.Abs(Math.Clamp(x, 0, 1) - phase) > .001)
                            throw new InvalidOperationException($"Uneven playback cue={which} word={j} {phase:F3} -> {x:F3}");
                        var key = (which, j);
                        bool hasPrior = previous.TryGetValue(key, out var prior);
                        previous[key] = (now, x);
                        if (x < .25) continue;
                        if (!hasPrior) throw new InvalidOperationException($"Missing lead-in at cue={which} word={j}");
                        if (!passes.TryGetValue(key, out var pass))
                            pass = (Crossing(prior.Time, prior.X, now, x, .25), 0, 0, now, 0);
                        if (pass.Finish > 0) continue;
                        // Still require a real sample inside the middle half. A
                        // skipped stroke must not pass on interpolation alone.
                        bool done = x >= .75;
                        passes[key] = (pass.Start, done ? Crossing(prior.Time, prior.X, now, x, .75) : 0,
                            pass.Frames + 1, pass.RawStart, done ? now : 0);
                    }
                }
                CompositionTarget.Rendering += Sample;
                try { await Task.Delay(3 * period + 620); }
                finally { CompositionTarget.Rendering -= Sample; }
                foreach (int cue in new[] { 5, 6, 7 })
                {
                    var spans = passes.Where(p => p.Key.Item1 == cue).Select(p => p.Value).ToArray();
                    if (!_player.IsPlaying || _wordClock.SweepPace != speed || IsLyricsFullscreen != full ||
                        spans.Length != _lyrics[cue].Words.Count - 2 ||
                        spans.Any(p => p.Finish <= p.Start || p.Frames < 2))
                        throw new InvalidOperationException($"Missing stroke samples at {speed}% cue={cue}");
                    double mean = spans.Average(p => p.Finish - p.Start);
                    elapsed[(speed, cue)] = mean;
                    var duration = _lyrics[cue].Words[1].DurationMs;
                    if (speed == 20 && Math.Abs(mean - duration*.5) > 24)
                        throw new InvalidOperationException($"Nonlinear playback {duration}ms centre25-75={mean:F1}ms");
                    Console.WriteLine($"LIVE full={full} speed={speed} word={duration}ms " +
                        $"centre25-75={mean:F1}ms raw={spans.Average(p => p.RawEnd - p.RawStart):F1}ms callbacks={spans.Average(p => p.Frames - 1):F1} n={spans.Length}");
                }
            }
            foreach (int cue in new[] { 5, 6, 7 })
                if (elapsed[(20, cue)] - elapsed[(100, cue)] < .055 * _lyrics[cue].Words[1].DurationMs ||
                    elapsed[(40, cue)] <= elapsed[(100, cue)] || elapsed[(100, cue)] <= elapsed[(170, cue)])
                    throw new InvalidOperationException($"Indistinguishable speeds on real playback clock, cue={cue}");
        }
        SweepPace.Value = 20;
    }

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
