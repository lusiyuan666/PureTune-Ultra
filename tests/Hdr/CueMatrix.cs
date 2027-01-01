using System.Diagnostics;
using System.Windows;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private void CheckVocalBoundaries()
    {
        var saved = _lyrics;
        var offset = _lyricOffset;
        static TimeSpan Ms(int n) => TimeSpan.FromMilliseconds(n);
        try
        {
            // A held note ends later than the last listed token, then a long rest.
            // The next pair overlaps. The last two plain lines are only 50 ms apart.
            List<LyricLine> source =
            [
                new() { Time = Ms(1000), Text = "AB", Words = [new(0,1,1000,1800), new(1,1,1800,300)] },
                new() { Time = Ms(8500), Text = "C", Words = [new(0,1,8600,1800)] },
                new() { Time = Ms(9900), Text = "D" },
                new() { Time = Ms(9950), Text = "E" },
                new() { Time = Ms(12000), Text = "F" }
            ];
            foreach (int mode in new[] { 1, 2 })
            foreach (int delay in new[] { -240, 0, 370 })
            {
                _lyrics = BuildSweep(source, 14000, mode);
                _lyricOffset = Ms(delay);
                if (WholeLineOnset(_lyrics[1]) != Ms(8600 + delay))
                    throw new InvalidOperationException("Delayed vocal onset was lost");
                foreach (var (time, expected) in new[] { (2799,0), (2800,1), (8499,1), (8500,1),
                    (9899,1), (9900,2), (9949,2), (9950,3), (11879,3), (11880,4), (5200,1), (1900,0) })
                    if (FindActiveLyric(Ms(time + delay)) != expected)
                        throw new InvalidOperationException($"Bad handoff at {time}ms, mode={mode}, offset={delay}");
                if (FindActiveLyric(Ms(5000 + delay), _lyrics) != 0)
                    throw new InvalidOperationException("Desktop single line moved during a long rest");
            }
            Console.WriteLine("PASS exact end, long rest, overlap, short cues, offsets, rewind and desktop isolation");
        }
        finally { _lyrics = saved; _lyricOffset = offset; }
    }

    // No wall-clock audio, media session, profile or network. Drive the same clock, mode
    // rebuild and render paths as the player, including when the mixer reports a seek.
    private async Task CheckCueMatrixAsync(bool hdr, Func<int,KaraokeText> row, Func<KaraokeText,int> ink)
    {
        const int period = 3600, start = 2 * period;
        var originalFps = _settings.TargetFps;
        int physical = _monitorRefreshHz;
        var originalMode = SweepMode.SelectedIndex;
        var cases = new[]
        {
            (Name: "lrc", Source: false, Mode: 1, Timed: false),
            (Name: "estimate", Source: false, Mode: 0, Timed: true),
            (Name: "force", Source: true, Mode: 2, Timed: false),
            (Name: "native", Source: true, Mode: 1, Timed: true)
        };
        static List<LyricLine> Lines(bool source) => Enumerable.Range(0, 6).Select(i =>
            new LyricLine { Time = TimeSpan.FromMilliseconds(i * period), Text = "I test timing",
                Translation = "合成时序测试", ShowTranslation = true,
                Words = source ? [new(0, 1, i * period, 650), new(2, 4, i * period + 650, 530),
                    new(7, 6, i * period + 1180, 2000)] : [] }).ToList();
        void Frame(int time, bool seek = false) => UpdateActiveLyric(TimeSpan.FromMilliseconds(time), seek);
        string label = "matrix";
        void Require(bool ok, string what)
        {
            if (!ok) throw new InvalidOperationException($"{label}: {what}");
        }

        // Fixed-step envelopes also run on SDR-only builders. The display is never
        // switched to another refresh rate by this test.
        foreach (int hz in new[] { 30, 60, 120, 160 })
        {
            float prior = 0;
            int exitLine = -1, exitWord = -1, entry = -1;
            for (int i = 0; i <= hz + (hz + 9) / 10; i++)
            {
                double ms = i * 1000d / hz;
                var gain = HdrHighlights.LineLight(1000-ms, KaraokeText.FadeLevel(ms,260));
                var word = HdrHighlights.TimedLight(ms, TimeSpan.FromSeconds(1));
                Require(ms <= 1000 ? word == 1 : ms < 1100 ? word > 0 && word < 1 : word == 0,
                    "premature or late timed release");
                Require(gain is >= 0 and <= 1 && word is >= 0 and <= 1, "invalid gain");
                if (gain > 0 && entry < 0) entry = i;
                if (ms > 300 && gain < 1 && exitLine < 0) exitLine = i;
                if (word < 1 && exitWord < 0) exitWord = i;
                Require(ms < 800 ? gain >= prior : gain <= prior, "gain reversal");
                prior = gain;
            }
            Require(entry == 1 && exitLine == hz*84/100+1 && exitWord == hz+1 &&
                prior == 0, "fade boundaries");
            Console.WriteLine($"PASS synthetic {hz}Hz entry={entry} lineFade={exitLine} wordFade={exitWord}");
        }
        var native = Lines(true);
        Require(ReferenceEquals(BuildSweep(native, 6*period, 0), native), "estimates displaced original timings");
        CheckVocalBoundaries();
        int total = 0;
        try
        {
            foreach (bool full in new[] { false, true })
            {
                if (full != IsLyricsFullscreen) { ToggleLyricsFullscreen(); await Task.Delay(600); }
                Require(IsLyricsFullscreen == full, "fullscreen transition");
                foreach (int hz in new[] { 30, 60, 120, 160 })
                {
                    // 160 uses the production auto-refresh path with a simulated monitor value.
                    _monitorRefreshHz = hz == 160 ? hz : physical;
                    _settings.TargetFps = hz == 160 ? 0 : hz;
                    foreach (var test in cases)
                    {
                        label = $"{(hdr ? "HDR" : "SDR")} {(full ? "fullscreen" : "window")} target={hz} {test.Name}";
                        var raw = Lines(test.Source);
                        var old = row(_activeLyricIndex);
                        _rawSweep = raw;
                        if (SweepMode.SelectedIndex == test.Mode) RebuildSweep();
                        else SweepMode.SelectedIndex = test.Mode;
                        Frame(period+1000, true);
                        await Task.Delay(hdr ? 550 : 150);
                        Require(EffectiveAnimationFps == hz && _activeLyricIndex == 1 &&
                            (_lyrics[2].Words.Count > 0) == test.Timed &&
                            _usingEstimatedSweep == (test.Name == "estimate") &&
                            raw.All(l => l.Words.Count == (test.Source ? 3 : 0)), "mode rebuild or raw timeline");
                        var renderer = _hdrRenderer;
                        var before = row(1);
                        Require(ink(before) > 0 && (hdr ? renderer?.Lights(before) == true : renderer == null),
                            "previous cue lost after mode switch");
                        Require(old == before || renderer?.Lights(old) != true, "previous mode still targeted");
                        // Independent oracle: LRC has no end, the 3 estimated words
                        // get a total of 1800 ms, the source holds its last word to 3180.
                        int cue = period + (test.Name switch
                        {
                            "lrc" => 3480, "estimate" => 1800, _ => 3180
                        });
                        Require(LyricCueTime(2).TotalMilliseconds == cue, "incorrect rest boundary");
                        int fade = test.Timed ? 100 : 160;
                        float last = 1;
                        int stale = 0;
                        var values = new List<(double Ms, double Progress, float Opacity, float Output)>();
                        var watch = new Stopwatch();
                        if (renderer != null) renderer.LyricSample = (target, opacity) =>
                        {
                            var signal = renderer.InspectLight();
                            if (target != null && target.FocusProgress is > 0 and < 1 && signal.Peak * opacity > 0)
                                Require(target.FallbackHost?.Opacity == 0, "WPF duplicate underneath moving HDR text");
                            if (signal.Stale > 0 || target != null && target.DataContext != _lyrics[_activeLyricIndex]) stale++;
                            last = opacity;
                            if (watch.IsRunning)
                                values.Add((watch.Elapsed.TotalMilliseconds, _lyricFollow.CueProgress, opacity,
                                    target == null ? 0 : signal.Peak * opacity));
                        };
                        try
                        {
                            foreach (var (left, expected) in new[] { (fade + 10, 1f), (fade/2, test.Timed ? 1f : .5f),
                                (5, test.Timed ? 1f : 0f) })
                            {
                                Frame(cue-left);
                                await Task.Delay(hdr ? 72 : 35);
                                Require(_activeLyricIndex == 1 && (!hdr || Math.Abs(last-expected) < .025),
                                    $"fade at -{left}ms was {last:F3}, expected {expected}");
                            }
                            if (hdr) HighlightScene.TextVerified = false;
                            Frame(cue);
                            await Task.Delay(45);
                            Require(_activeLyricIndex == 2 && _lyrics[2].IsActive &&
                                !_lyrics[1].IsActive && _lyricFollow.CueProgress < 1, "no motion at vocal end");
                            Frame(start - 1);
                            await Task.Delay(30);
                            var waiting = row(2);
                            Require(_activeLyricIndex == 2 && ink(waiting) > 0 &&
                                (test.Timed ? waiting.HighlightRuns?.Parts.All(p =>
                                    p.Part.Ink.EndPoint.X < p.Run.BaselineOrigin.X) == true : !waiting.Singing),
                                "waiting lyric blank or lit before its timestamp");
                            Require(!hdr || (!HighlightScene.TextVerified && renderer!.InspectLight().Peak == 0),
                                "premature HDR or stale light on rewind");
                            watch.Start();
                            Frame(start + (test.Timed ? 48 : 0));
                            if (test.Timed) await Task.Delay(hdr ? 740 : 170);
                            else
                            {
                                // No player in the isolated harness. Advance the injected audio
                                // clock explicitly, including a hold at 50% and after a long rest.
                                await Task.Delay(20);
                                Require(row(2).LineLevel == 0 && (!hdr || last == 0), "whole line flashed at onset");
                                foreach (var (dt, expected) in new[] { (40, .0637f), (130, .5f), (195, .84375f), (260, 1f) })
                                {
                                    Frame(start + dt);
                                    await Task.Delay(45);
                                    Require(Math.Abs(row(2).LineLevel - expected) < .004 &&
                                        (!hdr || Math.Abs(last - expected) < .004), $"incorrect fade at {dt}ms");
                                }
                                await Task.Delay(hdr ? 540 : 10);
                            }
                            watch.Stop();
                            var active = row(2);
                            Require(active.Singing && ink(active) > 0 && ink(before) > 0 && _activeLyricIndex == 2,
                                "blank base or no onset during handoff");
                            if (hdr)
                            {
                                var onset = values.FirstOrDefault(s => s.Output > .01f);
                                // Measured from the injected position, not from perceived audio onset.
                                // For timed rows the probe already advances the word clock by 48 ms.
                                Require(onset.Output > 0 && onset.Ms < (test.Timed ? 52 : 100) && onset.Progress < .55 &&
                                    HighlightScene.TextVerified, $"late or absent light at {onset.Ms:F1}ms, progress {onset.Progress:F2}");
                                Require(values.Count >= 4 && values[^1].Opacity > .99 &&
                                    values.Zip(values.Skip(1)).All(p => p.Second.Output+.002 >= p.First.Output),
                                    "flash, blank or drop during incoming cue");
                                Require(renderer!.Lights(active) && !renderer.Lights(before) && stale == 0, "stale or double light");
                                Console.WriteLine($"PASS {label} fade={fade}ms firstSubmit={onset.Ms:F1}ms travelProgress={onset.Progress:F3} samples={values.Count} stale={stale}");
                            }
                            else
                            {
                                Require(_hdrRenderer == null && !_hdrAttached, "unexpected HDR layer");
                                Console.WriteLine($"PASS {label} WPF fallback only");
                            }
                            if (!test.Timed)
                            {
                                Frame(start + 130, true);
                                await Task.Delay(55);
                                Require(Math.Abs(row(2).LineLevel - .5) < .005 &&
                                    (!hdr || Math.Abs(last - .5) < .005), "same-line seek lost fade");
                            }
                            ++total;
                        }
                        finally { if (renderer != null) renderer.LyricSample = null; }
                        Frame(start - 1, true);
                        await Task.Delay(80);
                        Require(_activeLyricIndex == 2 && (test.Timed || !row(2).Singing) &&
                            (!hdr || renderer!.InspectLight().Peak == 0), "rewinding inside a rest left old light");
                    }
                    foreach (int index in new[] { 4, 1, 3, 2 })
                    {
                        Frame(index*period+500, true);
                        await Task.Delay(35);
                    }
                    await Task.Delay(450);
                    Require(_activeLyricIndex == 2 && ink(row(2)) > 0 &&
                        (!hdr || (_hdrRenderer?.Lights(row(2)) == true && _hdrRenderer.InspectLight().Stale == 0)),
                        "rapid seek or rewind left old light");
                }
            }
        }
        finally
        {
            if (IsLyricsFullscreen) ToggleLyricsFullscreen();
            _settings.TargetFps = originalFps;
            _monitorRefreshHz = physical;
            SweepMode.SelectedIndex = originalMode;
        }
        Frame(start+950, true);
        await Task.Delay(600);
        Require(total == 32, "incomplete matrix");
        Console.WriteLine($"PASS cue matrix cases={total} hardwareHdr={hdr} monitor={physical}Hz");
    }
}
