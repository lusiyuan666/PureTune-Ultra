using System.Diagnostics;
using System.Windows;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;

namespace CloudLitePlayer;

public partial class MainWindow
{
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
            for (int i = 0; i <= hz; i++)
            {
                double ms = i * 1000d / hz;
                var gain = HdrHighlights.LineLight(1000-ms, ms/600);
                var word = HdrHighlights.TimedLight(1000-ms);
                Require(gain is >= 0 and <= 1 && word is >= 0 and <= 1, "invalid gain");
                if (gain > 0 && entry < 0) entry = i;
                if (ms > 300 && gain < 1 && exitLine < 0) exitLine = i;
                if (word < 1 && exitWord < 0) exitWord = i;
                Require(ms < 800 ? gain >= prior : gain <= prior, "gain reversal");
                prior = gain;
            }
            Require(entry == 1 && exitLine == hz*84/100+1 && exitWord == hz*90/100+1 &&
                prior == 0 && HdrHighlights.TimedLight(0) == 0, "fade boundaries");
            Console.WriteLine($"PASS synthetic {hz}Hz entry={entry} lineFade={exitLine} wordFade={exitWord}");
        }
        var native = Lines(true);
        Require(ReferenceEquals(BuildSweep(native, 6*period, 0), native), "estimates displaced original timings");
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
                        Frame(start-600, true);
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
                        int cue = (int)LyricCueTime(2).TotalMilliseconds;
                        int fade = test.Timed ? 100 : 160;
                        float last = 1;
                        int stale = 0;
                        var values = new List<(double Ms, double Progress, float Opacity, float Output)>();
                        var watch = new Stopwatch();
                        if (renderer != null) renderer.LyricSample = (target, opacity) =>
                        {
                            var signal = renderer.InspectLight();
                            if (signal.Stale > 0 || target != null && target.DataContext != _lyrics[_activeLyricIndex]) stale++;
                            last = opacity;
                            if (watch.IsRunning)
                                values.Add((watch.Elapsed.TotalMilliseconds, _lyricFollow.CueProgress, opacity,
                                    target == null ? 0 : signal.Peak * opacity));
                        };
                        try
                        {
                            foreach (var (left, expected) in new[] { (fade + 10, 1f), (fade/2, .5f), (5, 0f) })
                            {
                                Frame(cue-left);
                                await Task.Delay(hdr ? 72 : 35);
                                Require(_activeLyricIndex == 1 && (!hdr || Math.Abs(last-expected) < .025),
                                    $"fade at -{left}ms was {last:F3}, expected {expected}");
                            }
                            if (hdr) HighlightScene.TextVerified = false;
                            Frame(cue);
                            if (test.Timed)
                            {
                                await Task.Delay(70);
                                Require(!hdr || (!HighlightScene.TextVerified && renderer!.InspectLight().Peak == 0),
                                    "word lit before its timestamp or stale light on rewind");
                            }
                            watch.Start();
                            if (test.Timed) Frame(start + 48);
                            await Task.Delay(hdr ? 740 : 170);
                            watch.Stop();
                            var active = row(2);
                            Require(ink(active) > 0 && ink(before) > 0 && _activeLyricIndex == 2, "blank base during handoff");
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
                            ++total;
                        }
                        finally { if (renderer != null) renderer.LyricSample = null; }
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
