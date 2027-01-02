using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using ManagedBass;
using ManagedBass.Mix;

namespace CloudLitePlayer;

internal static class BackgroundChecks
{
    private sealed class TestApp : App { protected override void OnStartup(StartupEventArgs e) { } }
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            var dir = AppPaths.DataDirectory;
            if (args.Length < 2 || args[0] != "--data-dir" ||
                !Path.GetFullPath(args[1]).Equals(dir, StringComparison.OrdinalIgnoreCase) || Directory.Exists(dir))
                throw new InvalidOperationException("Isolated --data-dir required");
            Directory.CreateDirectory(dir);
            var fresh = AppSettingsService.Load();
            if (fresh.EnableCoverRhythm || !fresh.EnableLyricsVisualizer)
                throw new InvalidOperationException("Cover rhythm must default off independently of the visualizer");
            foreach (bool enabled in new[] { true, false })
            {
                fresh.EnableCoverRhythm = enabled;
                AppSettingsService.Save(fresh);
                if (!File.Exists(Path.Combine(dir, "settings.json")) || AppSettingsService.Load().EnableCoverRhythm != enabled)
                    throw new InvalidOperationException("Saved cover rhythm changed on reload");
            }
            Console.WriteLine("PASS new profile cover rhythm off, visualizer on, saved on/off restored");
            File.WriteAllText(Path.Combine(dir, "settings.json"),
                """
                {
                    "AutoCheckUpdates": false, "AutoMatchLocalLyrics": false,
                    "Appearance": { "Glass": "High", "LyricsBackdrop": "CinematicCover" },
                    "GlassIntensity": "High", "GlassQualityUserCustomized": true,
                    "EnableAmbientMotion": true, "EnableLyricsVisualizer": true,
                    "ExclusiveOutput": false, "DesktopLyricsOnMinimize": false
                }
                """);
            var app = new TestApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
            var window = new MainWindow();
            if (args.Contains("--smoke") || args.Contains("--media") || args.Contains("--artwork"))
            {
                var test = args.Contains("--artwork") ? window.CheckArtworkAsync() : window.SmokeAsync(args.Contains("--media"));
                var frame = new DispatcherFrame();
                _ = test.ContinueWith(_ => app.Dispatcher.InvokeAsync(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
                test.GetAwaiter().GetResult();
            }
            else window.CheckBackground(dir);
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }
}
public partial class MainWindow
{
    // No tray icon, global hotkeys, media registration or automatic sign-in in this build.
    protected override void OnSourceInitialized(EventArgs e)
    {
        // Match the real window's initial DPI setup without registering OS hooks.
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        ApplyTextDpi(dpi);
        ApplyAntiBandingDither(dpi);
    }
    // Decode-only. Each channel has its own time slot, so a silent centre
    // or discarded surround channels cannot be hidden by front L/R audio.
    private static void VerifyStereoMix(string directory, int channels)
    {
        const int rate = 48000, frames = 512;
        string file = Path.Combine(directory, $"mix-{channels}.wav");
        using (var w = new BinaryWriter(File.Create(file)))
        {
            int bytes = frames * channels * channels * sizeof(short);
            w.Write("RIFF"u8);
            w.Write(36 + bytes);
            w.Write("WAVEfmt "u8);
            w.Write(16);
            w.Write((short)1);
            w.Write((short)channels);
            w.Write(rate);
            w.Write(rate * channels * sizeof(short));
            w.Write((short)(channels * sizeof(short)));
            w.Write((short)16);
            w.Write("data"u8);
            w.Write(bytes);
            for (int active = 0; active < channels; active++)
                for (int i = 0; i < frames; i++)
                    for (int c = 0; c < channels; c++)
                        w.Write((short)(c == active ? 8192 * Math.Sin(2 * Math.PI * i / 32) : 0));
        }

        int mixer = BassMix.CreateMixerStream(rate, 2, BassFlags.Decode | BassFlags.Float);
        if (mixer == 0) throw new InvalidOperationException($"stereo mixer {Bass.LastError}");
        try
        {
            int track = Bass.CreateStream(file, 0, 0, BassFlags.Decode | BassFlags.Float);
            if (track == 0) throw new InvalidOperationException($"multichannel PCM {Bass.LastError}");
            if (!BassMix.MixerAddChannel(mixer, track, BassGaplessEngine.DecoderMixFlags))
            {
                var error = Bass.LastError;
                Bass.StreamFree(track);
                throw new InvalidOperationException($"multichannel attach {error}");
            }
            var data = new float[frames * channels * 2];
            int bytes = data.Length * sizeof(float);
            if (Bass.ChannelGetData(mixer, data, bytes) != bytes)
                throw new InvalidOperationException($"incomplete multichannel mix {Bass.LastError}");
            for (int c = 0; c < channels; c++)
            {
                if (c == 3) continue; // Bass management for LFE is output dependent.
                float left = 0, right = 0;
                for (int i = c * frames; i < (c + 1) * frames; i++)
                {
                    left = Math.Max(left, Math.Abs(data[i * 2]));
                    right = Math.Max(right, Math.Abs(data[i * 2 + 1]));
                }
                bool routed = c == 2 ? left > .01 && Math.Abs(left - right) < .001 :
                    c % 2 == 0 ? left > .01 && left > right : right > .01 && right > left;
                if (!routed || channels == 2 && Math.Abs(Math.Max(left, right) - .25) > .001)
                    throw new InvalidOperationException($"{channels}ch source channel {c} got L={left:F4}, R={right:F4}");
            }
            Console.WriteLine($"PASS native {channels}ch to stereo routing");
        }
        finally { Bass.StreamFree(mixer); }
    }

    internal void CheckBackground(string dir)
    {
        try { RunPlaybackChecks(dir); }
        finally
        {
            _fullscreenWatchTimer.Stop();
            _player.Dispose();
        }
    }

    // Render the real overlay in isolation. A low, full-width strip is easy to
    // miss in geometry-only checks when fill gradients follow the path bounds.
    private void CheckLyricsWave()
    {
        var host = LyricsVisualizerHost;
        var parent = (System.Windows.Controls.Panel)host.Parent;
        int index = parent.Children.IndexOf(host);
        var visibility = host.Visibility;
        double phase = _wavePhase;
        var root = new System.Windows.Controls.Grid();
        parent.Children.RemoveAt(index);
        try
        {
            root.Children.Add(host);
            host.Visibility = Visibility.Visible;
            const int width = 3840, height = 144; // 96 DIP at 150% on a 4K display
            root.Measure(new Size(2560, 96));
            root.Arrange(new Rect(0, 0, 2560, 96));
            var pixels = new byte[width * height * 4];
            (int Peak, int Edge) Sample()
            {
                root.UpdateLayout();
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    width, height, 144, 144, System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(root);
                bitmap.CopyPixels(pixels, width * 4, 0);
                int peak = 0, edge = 0;
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        int alpha = pixels[(y * width + x) * 4 + 3];
                        peak = Math.Max(peak, alpha);
                        if (x < 32 || x >= width - 32) edge = Math.Max(edge, alpha);
                    }
                return (peak, edge);
            }
            void Advance(int frames, bool fft)
            {
                for (int i = 0; i < frames; i++) UpdateLyricsVisualizerFrame(1d / 160, fft);
            }
            ResetLyricsVisualizerBars();
            Array.Clear(_vizFftBuffer);
            Advance(160, true);
            if (Sample().Peak != 0) throw new InvalidOperationException("Visible wave during silence");
            Array.Fill(_vizFftBuffer, .2f);
            Advance(160, true);
            var wave = Sample();
            if (wave.Peak < 8 || wave.Edge > 3) throw new InvalidOperationException($"Wave peak/edge {wave}");
            Advance(16, false);
            if (Sample().Peak == 0) throw new InvalidOperationException("Abrupt wave cutoff");
            Advance(480, false);
            if (Sample().Peak != 0) throw new InvalidOperationException("Stale wave without spectrum");
            Advance(160, true);
            ResetLyricsVisualizerBars();
            if (Sample().Peak != 0) throw new InvalidOperationException("Visible wave after stop");
            Console.WriteLine($"PASS 4K lyrics wave, peak={wave.Peak}, edge={wave.Edge}, silence/mute/stop clear");
        }
        finally
        {
            ResetLyricsVisualizerBars();
            _wavePhase = phase;
            Array.Clear(_vizFftBuffer);
            root.Children.Remove(host);
            host.Visibility = visibility;
            parent.Children.Insert(index, host);
        }
    }

    private void RunPlaybackChecks(string dir)
    {
        Loaded -= MainWindow_Loaded;
        CheckLyricsWave();
        // This off-screen HWND can be activated by unrelated desktop focus changes.
        // Drive both cover detection and activation explicitly for the simulated game.
        Activated -= Window_Activated;
        _fullscreenWatchTimer.Stop();
        ShowActivated = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Top = Left = -16000;
        Width = 1160;
        Height = 740;
        // Inject synthetic word timing and keep platform APIs out of the offline test.
        _player.TrackChanged -= OnTrackChanged;
        Show();
        void Pump(int ms)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
        Pump(350);
        string wav = Path.Combine(dir, "silence.wav");
        using (var w = new BinaryWriter(File.Create(wav)))
        {
            int size = 44100 * 2 * 2 * 100;
            w.Write("RIFF"u8);
            w.Write(36 + size);
            w.Write("WAVEfmt "u8);
            w.Write(16);
            w.Write((short)1);
            w.Write((short)2);
            w.Write(44100);
            w.Write(176400);
            w.Write((short)4);
            w.Write((short)16);
            w.Write("data"u8);
            w.Write(size);
            w.BaseStream.SetLength(44 + size);
        }
        var track = new TrackItem { Source = MusicSource.Local, Id = 252, Name = "Offline playback", LocalFilePath = wav, DurationMs = 100000 };
        _player.SetQueueAndSelect(new[] { track }, track);
        var devices = BassOutput.ListDevices();
        Console.WriteLine($"Output choices: {devices.Count}");
        _player.OutputFallback += s => Console.WriteLine("Output: " + s);
        _player.StreamPlaybackFailed += (t, e) => Console.WriteLine("Playback: " + e);
        bool ok = false;
        Check(devices.Count > 0, "No shared-mode audio output available");
        foreach (var dev in devices.Skip(1).Reverse().Concat(devices.Take(1)))
        {
            _player.RestoreOutputPreference(false, dev.Id);
            var loading = _player.PlayUrlAsync(track, wav, true);
            var deadline = Stopwatch.StartNew();
            while (!loading.IsCompleted && deadline.ElapsedMilliseconds < 6000) Pump(30);
            if (loading.IsCompleted && loading.GetAwaiter().GetResult()) { ok = true; break; }
            Pump(100);
        }
        if (!ok) throw new InvalidOperationException("Playback failed");
        foreach (int channels in new[] { 2, 6, 8 }) VerifyStereoMix(dir, channels);
        var startDsp = _player.ReadProgressPosition();
        for (var j = 0; j < 2; j++)
        {
            foreach (var spatialFx in Enum.GetValues<SpatialAudioMode>())
            {
                _player.ApplyEffects(new ListeningProfile { Normalize = true, Equalizer = true, Space = spatialFx,
                    Bands = AudioEqualizerDsp.Presets[1].Bands });
                Pump(95);
                Check(_player.IsPlaying, "effects stopped shared playback");
            }
            _player.ApplyEffects(new ListeningProfile());
            Pump(60);
        }
        Check(_player.ReadProgressPosition() - startDsp > TimeSpan.FromMilliseconds(300), "DSP clock stalled");
        Console.WriteLine("PASS two shared playback cycles of EQ, spatial, normalization and bypass");
        int visual = 0, clock = 0;
        _player.PositionUpdated += (_, _) => visual++;
        _player.ListeningTick += (_, _) => clock++;
        void LoadSample()
        {
            _lyrics = Enumerable.Range(0, 80).Select(i => new LyricLine
            {
                Time = TimeSpan.FromMilliseconds(i * 1100),
                Text = "轻风吹过远方山林",
                Words = Enumerable.Range(0, 8).Select(j => new LyricWord(j, 1, i * 1100 + j * 125, 125)).ToList()
            }).ToList();
            _lyricsBound = false;
        }
        LoadSample();
        var originalLook = Look;
        ChangeLook(Look with { Background = "Flow", LyricsBackdrop = "DominantBlur", Motion = true, Speed = 100, Strength = 60 });
        Pump(250);
        for (int pass = 0; pass < 2; pass++)
        {
            bool checkPhase = SystemParameters.ClientAreaAnimation && !_settings.UltraLowMemoryMode;
            if (checkPhase && pass == 0)
                _flowX?.Controller?.SeekAlignedToLastTick(TimeSpan.FromSeconds(12), System.Windows.Media.Animation.TimeSeekOrigin.BeginTime);
            Point home = new(FlowDrift.X, FlowDrift.Y);
            bool returning = _flowX?.CurrentGlobalSpeed < 0;
            var lights = AmbientBlobsLayer.Lights;
            Point Pose(int index) => new(lights[index].Offset.X, lights[index].Offset.Y);
            var seen = new Point[lights.Length];
            double peakShift = 0, peakScale = 0;
            var scales = new double[lights.Length];
            int frames = 0;
            void Observe(object? sender, EventArgs args)
            {
                if (!ImmersiveLyricsLayer.IsVisible || ImmersiveLyricsLayer.Opacity < .01) return;
                for (int i = 0; i < lights.Length; i++)
                {
                    if (frames > 0)
                    {
                        peakShift = Math.Max(peakShift, (Pose(i) - seen[i]).Length);
                        peakScale = Math.Max(peakScale, Math.Abs(lights[i].Scale - scales[i]));
                    }
                    seen[i] = Pose(i);
                    scales[i] = lights[i].Scale;
                }
                frames++;
            }
            System.Windows.Media.CompositionTarget.Rendering += Observe;
            try
            {
                OpenLyricsView_Click(this, new RoutedEventArgs());
                Pump(980);
            }
            finally { System.Windows.Media.CompositionTarget.Rendering -= Observe; }
            Check(LyricsDitherLayer.Visibility != Visibility.Visible, "duplicate flow grain");
            Console.WriteLine($"Flow renderer gpu={AmbientBlobsLayer.UsesHardwareLighting}");
            if (AmbientBlobsLayer.UsesHardwareLighting)
            {
                var shader = AmbientBlobsLayer.Effect!;
                System.Windows.Media.Media3D.Point3D ReadSpot()
                {
                    var constants = shader.GetLocalValueEnumerator();
                    while (constants.MoveNext())
                        if (constants.Current.Property.Name == "Parameter5")
                            return (System.Windows.Media.Media3D.Point3D)constants.Current.Value;
                    throw new Exception("First light is not bound to the GPU");
                }
                AmbientBlobsLayer.UpdateLayout();
                var before = ReadSpot();
                Check(Math.Abs(before.X - (270 + lights[0].Offset.X)) < .001 &&
                      Math.Abs(before.Y - (230 + lights[0].Offset.Y)) < .001,
                      "animated light drift did not update the shader");
                AmbientBlobsLayer.FollowBeat(lights[0].Scale + .01, lights[1].Scale,
                    lights[2].Scale, lights[3].Scale, .01);
                var pulse = ReadSpot();
                Check(pulse.Z < before.Z && pulse.X == before.X && pulse.Y == before.Y &&
                      AmbientBlobsLayer.IsArrangeValid && ReferenceEquals(shader, AmbientBlobsLayer.Effect),
                      "flow pulse did not update the retained shader in-place");
            }
            if (checkPhase)
                Check(_flowX == null && _flowY == null && _hiddenFlowTime != null &&
                      Math.Abs(FlowScale.ScaleX - 1.16) < .001 &&
                      (new Point(FlowDrift.X, FlowDrift.Y) - home).Length < 1,
                      "home flow jumped while opening lyrics");
            Check(frames >= 5 && peakShift < 5 && peakScale < .03 && Math.Abs(Blob1Translate.X) > 50 &&
                AmbientBlobsLayer.IsVisible && LyricsItemsControl.OpacityMask != null &&
                LyricBottomBackdrop.Visual == null && LyricTopBackdrop.Visual == null,
                $"Flow entry {pass} frames={frames} peak={peakShift} scale={peakScale} x={Blob1Translate.X}");
            Console.WriteLine($"PASS flow entry {pass+1} frames={frames} peakShift={peakShift:F3} peakScale={peakScale:F4}");
            if (pass == 0)
            {
                CloseLyricsView_Click(this, new RoutedEventArgs());
                if (checkPhase)
                {
                    Check(_hiddenFlowTime == null && _flowX != null && _flowY != null &&
                          (new Point(FlowDrift.X, FlowDrift.Y) - home).Length < 2 &&
                          returning == (_flowX.CurrentGlobalSpeed < 0), "home flow phase wasn't restored");
                    Console.WriteLine("PASS home flow position, direction, scale and single dither");
                }
                Pump(400);
                LoadSample();
            }
        }
        ChangeLook(originalLook);
        Pump(250);
        Check(!AmbientBlobsLayer.IsVisible && LyricsItemsControl.OpacityMask == null &&
              LyricTopBackdrop.Visual == ImmersiveBackdropHost && LyricBottomBackdrop.Visual == ImmersiveBackdropHost,
              $"Album feathers not restored ({Look.LyricsBackdrop}, {LyricTopFeather.RenderSize}, {LyricTopFeather.IsVisible})");
        void Cover(nint win) { ObserveForegroundCover(win); ObserveForegroundCover(win); }
        // CPU is expressed as a percentage of one logical processor. Performance counters are informational.
        void Measure(string phase, int ms)
        {
            int vi = visual, li = clock;
            var t0 = _player.Position.TotalSeconds;
            using var pr = Process.GetCurrentProcess();
            var a = pr.TotalProcessorTime;
            var alloc = GC.GetTotalAllocatedBytes(false);
            var watch = Stopwatch.StartNew();
            Pump(ms);
            pr.Refresh();
            var elapsed = watch.Elapsed.TotalSeconds;
            var progress = _player.Position.TotalSeconds - t0;
            double core = (pr.TotalProcessorTime - a).TotalSeconds * 100 / elapsed;
            double allocated = (GC.GetTotalAllocatedBytes(false) - alloc) / 1024 / elapsed;
            Console.WriteLine($"{phase} s={elapsed:F2} audio={progress:F2} core%={core:F2} allocKiB/s={allocated:F0} " +
                $"ticks={visual - vi} listen={clock - li} pos={_lastProgressSecond} wsMiB={pr.WorkingSet64 / 1048576} " +
                $"privateCommitMiB={pr.PrivateMemorySize64 / 1048576} handles={pr.HandleCount} rhythm={_rhythmTimer?.IsEnabled}");
            if (Math.Abs(progress - elapsed) > 0.65 || li == clock) throw new InvalidOperationException($"Audio or listening stalled ({phase}, elapsed={elapsed:F2}, audio={progress:F2}, ticks={clock - li})");
        }
        static void Check(bool pass, string message)
        {
            if (!pass) throw new InvalidOperationException(message);
        }
        void AssertFrozen(string phase, int ms)
        {
            var before = visual;
            int second = _lastProgressSecond;
            Measure(phase, ms);
            Check(before == visual && _lastProgressSecond == second && !CanFollowLyrics &&
                _rhythmTimer?.IsEnabled != true && !AnimatePlaybackBars, "Active hidden rendering " + phase);
        }
        void AssertAligned()
        {
            Check(_player.IsPlaying && !PlaybackVisualsSuspended && _lyricsBound && CanFollowLyrics &&
                _rhythmTimer?.IsEnabled == true && AnimatePlaybackBars &&
                Math.Abs(_player.Position.TotalSeconds - _lastProgressSecond) < 1.4 &&
                Math.Abs(FindActiveLyric(_player.Position) - _activeLyricIndex) <= 1,
                $"Lost state after resume (playing={_player.IsPlaying}, clock={CanFollowLyrics}, audio={_player.Position.TotalSeconds:F2}, UI={_lastProgressSecond}, lyric={_activeLyricIndex})");
        }
        // A transient overlay and switching between different windows must not freeze the UI.
        void CheckRestoreFrame(string scenario)
        {
            int index = _activeLyricIndex;
            Check(index >= 0 && LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement,
                $"No current row on restore: {scenario}");
            var row = (FrameworkElement)LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index);
            double center = row.TranslatePoint(new Point(), LyricsScrollViewer).Y + row.ActualHeight * .5;
            double delta = center - _lyricRows.ViewportHeight * Helpers.LyricFollowMotion.FocusHeight;
            Check(Math.Abs(delta) < 2 && _seekTrail.Children.Count == 0, $"Restore motion: {scenario}, {delta:F2}");
            Console.WriteLine($"PASS {scenario} restore at line {index}, delta={delta:F2}");
        }

        var otherMonitor = new RECT { Left = -1920, Top = 0, Right = 0, Bottom = 1080 };
        var sameMonitor = new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        Check(!FullyCovers(otherMonitor, sameMonitor) &&
            !FullyCovers(sameMonitor, new RECT { Left = 1, Top = 0, Right = 1920, Bottom = 1080 }) &&
            FullyCovers(sameMonitor, sameMonitor), "False positive on partial or secondary display");
        Check(TryGetVisibleBounds(new System.Windows.Interop.WindowInteropHelper(this).Handle, out _),
            "No visible window bounds");
        AssertAligned();
        ObserveForegroundCover(11);
        ObserveForegroundCover(12);
        AssertAligned();
        ObserveForegroundCover(0);
        Measure("lyrics", 1500);
        var saved = _settings.LastPositionSeconds;
        const long bigSet = 320L * 1024 * 1024;
        Check(!AllowResidentRelease(false, false, 40000, 200000, bigSet, true, true, false) &&
            !AllowResidentRelease(true, false, 7999, 200000, bigSet, true, true, false) &&
            !AllowResidentRelease(true, false, 17999, 200000, bigSet, false, true, false) &&
            !AllowResidentRelease(true, false, 40000, 179999, bigSet, true, true, false) &&
            !AllowResidentRelease(true, false, 40000, 200000, bigSet, true, false, false) &&
            !AllowResidentRelease(false, true, 40000, 200000, bigSet, true, true, true) &&
            AllowResidentRelease(true, false, 40000, 200000, bigSet, true, true, true) &&
            !AllowResidentRelease(true, false, 40000, 200000, 92L * 1024 * 1024, true, true, false),
            "Unsafe working-set release");
        Check(AllowResidentRelease(false, true, 8000, 200000, bigSet, true, true, false) &&
              AllowResidentRelease(true, false, 18000, 200000, bigSet, false, true, false),
            "Sustained quiet background should be eligible");
        Console.WriteLine("PASS sustained idle guards, visible, audio, desktop lyrics and cooldown");
        Check(CanParkGraphics(true, false, true, 8000, true, false, false) &&
              CanParkGraphics(false, true, true, 8000, true, false, false) &&
              !CanParkGraphics(false, false, true, 60000, true, false, false) &&
              !CanParkGraphics(true, false, false, 60000, true, false, false) &&
              !CanParkGraphics(true, false, true, 7999, true, false, false) &&
              !CanParkGraphics(true, false, true, 9000, false, false, false) &&
              !CanParkGraphics(false, true, true, 9000, true, true, false) &&
            CanParkGraphics(true, false, true, 9000, true, true, false) &&
              !CanParkGraphics(false, true, true, 9000, true, false, true),
              "Graphics must never park on a visible window, brief overlay or unsafe audio");
        Check(_settings.Profile == PowerProfile.Adaptive && new AppSettings().Profile == PowerProfile.Adaptive
            && PerformancePolicy.Parse(null, true, true) == PowerProfile.Game
            && PerformancePolicy.Parse("", false, false) == PowerProfile.Extreme
            && PerformancePolicy.Parse("unknown", true, true) == PowerProfile.Adaptive, "migration");
        var sample = new AppSettings();
        Check(PerformancePolicy.GameBudget(sample, true, false) && !PerformancePolicy.GameBudget(sample, false, true)
            && PerformancePolicy.FastForeground(sample, false), "adaptive");
        sample.RestoreAfterGame = false;
        Check(PerformancePolicy.GameBudget(sample, false, true) && !PerformancePolicy.FastForeground(sample, true), "hold game mode");
        sample.SwitchForGames = false;
        Check(!PerformancePolicy.GameBudget(sample, true, true), "auto-switch disabled");
        foreach (var profile in new[] { PowerProfile.Extreme, PowerProfile.Balanced, PowerProfile.Game })
        {
            PerformancePolicy.Select(sample, profile);
            Check(PerformancePolicy.GameBudget(sample, true, true) == (profile == PowerProfile.Game) &&
                PerformancePolicy.FastForeground(sample, false) == (profile == PowerProfile.Extreme), "manual mode priority");
        }
        Check(PerformancePolicy.CleanNames(["game.exe", "GAME.exe", "x.bat", @"d:\x.exe", "", "a/b.exe"]).SequenceEqual(["game.exe"]),
            "only unique executable names");
        Check(PerformancePolicy.CleanNames(Enumerable.Range(0, 90).Select(n => n + ".exe")).Length == 64, "game list bound");
        Console.WriteLine("PASS performance settings migration, override priorities, game exit, list safeguards");
        PerformancePolicy.Select(_settings, PowerProfile.Extreme);
        Cover(22);
        Check(_idleProbe?.IsEnabled != true && !_deepIdle && FastForeground, "extreme must not start game detection");
        Cover(0);
        PerformancePolicy.Select(_settings, PowerProfile.Game);
        Cover(22);
        Check(_idleProbe?.IsEnabled == true && _deepIdle && !DetectingGames, "manual deep mode");
        var target = ((System.Windows.Interop.HwndSource)PresentationSource.FromVisual(this)).CompositionTarget!;
        var mode = target.RenderMode;
        int reloaded = 0;
        RoutedEventHandler countLoads = (_, _) => ++reloaded;
        Loaded += countLoads;
        for (int i = 0; i < 3; i++)
        {
            if (i != 0) Cover(22);
            ParkGameGraphics();
            ParkGameGraphics();
            Pump(100);
            Check(IsLoaded && ReferenceEquals(target.RootVisual, this) && _player.IsPlaying, "Lost window or audio on park");
            Cover(0);
            Pump(160);
            Check(_parkedTarget == null && target.RenderMode == mode && ReferenceEquals(target.RootVisual, this)
                && IsLoaded && reloaded == 0, "Graphics did not recover cleanly");
            AssertAligned();
        }
        Loaded -= countLoads;
        Console.WriteLine("PASS game graphics guards, reentry, original mode, lyric alignment and no duplicate startup");
        PerformancePolicy.Select(_settings, PowerProfile.Adaptive);
        _settings.DetectFullscreenGames = false;
        Check(!DetectingGames, "detection disabled");
        _settings.GamePrograms = ["test.exe"];
        Check(DetectingGames, "manual list disabled by fullscreen setting");
        _settings.GamePrograms = [];
        _settings.DetectFullscreenGames = true;
        Console.WriteLine("PASS extreme suspension, direct game budget, independent named-game detection");
        Cover(22);
        Check(_idleProbe?.IsEnabled == true, "Missing late fullscreen check");
        Check(_backgroundTrim?.IsEnabled == true, "Missing delayed trim");
        Cover(0);
        Check(!_backgroundTrim!.IsEnabled && _lastBackgroundCollection == 0 && !_idleProbe!.IsEnabled &&
            !_deepIdle && !_residentAttempted, "Transient cover triggered trimming");
        Cover(22);
        AssertFrozen("covered", 6600);
        Check(_hiddenAmbientTime.HasValue, "Ambient animation clock still attached");
        double heldX = Blob1Translate.X;
        int renders = 0;
        void CountRenders(object? sender, DispatcherHookEventArgs e)
        {
            if (e.Operation.Priority == DispatcherPriority.Render) renders++;
        }
        Dispatcher.Hooks.OperationStarted += CountRenders;
        try { Pump(700); }
        finally { Dispatcher.Hooks.OperationStarted -= CountRenders; }
        Check(renders < 25 && Blob1Translate.X == heldX, $"Background rendering continued ({renders})");
        Console.WriteLine($"PASS ambient clock detached ({renders} render dispatches)");
        Check(_backgroundTrim is { IsEnabled: true } && _backgroundTrim.Interval > TimeSpan.FromSeconds(5),
            "No follow-up check while covered");
        Check(CanCompactBackground(), $"No sustained saver (on={_settings.AutoBackgroundSaver}, " +
            $"loaded={_player.IsCurrentTrackLoaded}, exclusive={_player.ExclusiveActive}, fading={_player.IsFadingOut}, " +
            $"moving={_inSizeMove}, pos={_player.Position}, duration={_player.Duration})");
        _settings.AutoBackgroundSaver = false;
        Check(!CanCompactBackground(), "Disabled background saver ignored");
        _settings.AutoBackgroundSaver = true;
        var previousTrim = _lastBackgroundCollection;
        TrimAfterInactivity(null, EventArgs.Empty);
        Check(_lastBackgroundCollection == previousTrim, "Repeated collection during cooldown");
        // Simulate pressure after a quick return to the foreground. Move the
        // test clock near the end of cooldown instead of sleeping for 30 s.
        var pressure = new byte[32 * 1024 * 1024];
        _lastBackgroundCollection = Environment.TickCount64 - 28500;
        var duringCooldown = _lastBackgroundCollection;
        TrimAfterInactivity(null, EventArgs.Empty);
        Check(_lastBackgroundCollection == duringCooldown && _backgroundTrim.IsEnabled &&
            _backgroundTrim.Interval <= TimeSpan.FromSeconds(2), "Missed retry at end of cooldown");
        var retryClock = Stopwatch.StartNew();
        while (_lastBackgroundCollection == duringCooldown && retryClock.ElapsedMilliseconds < 4500) Pump(50);
        GC.KeepAlive(pressure);
        Check(_lastBackgroundCollection > duringCooldown, "No collection after delayed retry");
        Console.WriteLine("PASS sustained background reclaim after cooldown");
        Check(_settings.LastPositionSeconds > saved && _settings.LastTrack?.Id == track.Id, "Lost checkpoint");
        Check(ImmersiveLyricsLayer.IsVisible && !CanFollowLyrics, "Surface discarded");
        Window_Activated(this, EventArgs.Empty);
        Check(!_coverAnimationsSuspended, "Activation did not clear the simulated cover");
        CheckRestoreFrame("covered playback");
        Check(!_backgroundTrim.IsEnabled && !_hiddenAmbientTime.HasValue, "Background state survived foreground restore");
        Check(Math.Abs(Blob1Translate.X - heldX) < 2, $"Ambient position jumped on resume ({heldX} to {Blob1Translate.X})");
        Pump(450);
        Check(Blob1Translate.X != heldX, "Ambient motion failed to resume");
        AssertAligned();

        _player.PauseFadeMs = 0;
        Cover(22);
        _player.TogglePlayPause();
        Pump(200);
        _player.Seek(TimeSpan.FromSeconds(31));
        Pump(300);
        Cover(0);
        Pump(400);
        Check(!_player.IsPlaying && _lastProgressSecond is >= 30 and <= 32 && !AnimatePlaybackBars, "Pause/seek restore");
        var reopening = _player.SwitchQualityKeepingPositionAsync(track, wav, _player.Position, false, isLocalFile: true);
        _player.Seek(TimeSpan.FromSeconds(52));
        _player.Seek(TimeSpan.FromSeconds(33));
        var openingTime = Stopwatch.StartNew();
        while (!reopening.IsCompleted && openingTime.ElapsedMilliseconds < 5000) Pump(20);
        Check(reopening.IsCompletedSuccessfully && reopening.Result && !_player.IsPlaying &&
            !_player.PlayWhenReady && !_player.IsWaitingForSeek && !_player.GetResumePosition(track).HasValue &&
            Math.Abs(_player.Position.TotalSeconds - 33) < .05 && _player.DecodedFormat.Contains("kHz"),
            "Only the final seek must survive a paused source change");
        Console.WriteLine("PASS paused quality change with two concurrent user seeks, decoder format and resume state");
        _player.TogglePlayPause();
        Pump(800);
        AssertAligned();
        Console.WriteLine("PASS transient cover, frozen window, position save, pause and seek");

        Cover(22);
        WindowState = WindowState.Minimized;
        Pump(450);
        Check(!_fullscreenWatchTimer.IsEnabled && _isInLowPowerBackground && !_coverAnimationsSuspended,
            "Minimize during coverage");
        AssertFrozen("minimized", 2200);
        LoadSample();
        _lyricsReleased = false;
        WindowState = WindowState.Normal;
        CheckRestoreFrame("minimized playback");
        Pump(600);
        _fullscreenWatchTimer.Stop();
        AssertAligned();
        for (int i = 0; i < 12; i++)
        {
            Cover(22);
            Pump(90);
            Check(!CanFollowLyrics && !_rhythmTimer!.IsEnabled, "Clock still running");
            Cover(0);
            CheckRestoreFrame($"cycle {i}");
            Pump(130);
            AssertAligned();
        }
        Console.WriteLine("PASS minimize-under-cover and 12 restore cycles");

        // Exercise the real desktop lyric window off screen using this test's private settings.
        _desktopLyricsWindow = new DesktopLyricsWindow
        {
            ShowActivated = false,
            ShowInTaskbar = false,
            IsHitTestVisible = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Top = -16000,
            Left = -16000,
            Opacity = 0
        };
        _desktopLyricsWindow.Show();
        _settings.DesktopLyricsOnMinimize = true;
        _desktopLyricsWindow.ApplyPin(false);
        _desktopLyricsWindow.EnsureTopmostNoActivate();
        Check(!_desktopLyricsWindow.Topmost, "Unpinned lyrics became topmost");
        _desktopLyricsWindow.ApplyPin(true);
        Check(_desktopLyricsWindow.Topmost, "Pin did not apply");
        ApplyDesktopSuppression(true);
        Check(_settings.DesktopLyricsOnMinimize == true && !_desktopLyricsWindow.IsVisible &&
              !DesktopLyricsActive, "Temporary hide changed preference");
        ApplyDesktopSuppression(false);
        Check(_desktopLyricsWindow.IsVisible && DesktopLyricsActive, "Desktop lyrics not restored");
        Console.WriteLine("PASS pin, no forced repin, temporary game hide and restore");
        SyncDesktopLyricsContent(reloadList: true);
        // Simulate the saved F11 layout without moving this test window onto the display.
        _beforeLyricsFullscreen = new(default, null, WindowStyle, ResizeMode, MinWidth, MinHeight);
        MainShellGrid.Visibility = Visibility.Collapsed;
        _isHiddenToTray = true;
        Hide();
        UpdateLowPowerBackgroundState();
        Pump(300);
        var mainBefore = _lastProgressSecond;
        int index = _desktopLyricIndex;
        Measure("desktop", 2550);
        Check(_desktopLyricIndex > index && _lastProgressSecond == mainBefore && !CanFollowLyrics,
            "Desktop lyrics must advance without main UI updates");
        SetDesktopLyricsEnabled(false, false);
        Pump(250);
        AssertFrozen("tray", 2200);
        _isHiddenToTray = false;
        Show();
        UpdateLowPowerBackgroundState();
        Pump(600);
        _fullscreenWatchTimer.Stop();
        Check(IsLyricsFullscreen && MainShellGrid.Visibility == Visibility.Collapsed,
            "Restoring fullscreen lyrics laid out the hidden playlist");
        _beforeLyricsFullscreen = null;
        MainShellGrid.Visibility = Visibility.Hidden;
        AssertAligned();
        _desktopLyricsWindow.Close();
        Console.WriteLine("PASS desktop and tray");

        Cover(22);
        _settings.AutoMatchLocalLyrics = false;
        var song = new TrackItem
        {
            Source = MusicSource.Local,
            Id = 253,
            Name = "Background change",
            LocalFilePath = wav,
            DurationMs = 100000
        };
        File.WriteAllText(Path.ChangeExtension(wav, ".lrc"), "[00:00.00]First line\n[00:02.00]Second line\n[00:10.00]Final line");
        _player.SetQueueAndSelect(new[] { track, song }, song);
        OnTrackChanged(song);
        Check(Title.Contains(song.Name) && TaskbarItemInfo.Description.Contains(song.Name),
            "Background song selection did not update shell metadata");
        var art = LoadArtworkAndAmbientAsync(song, CancellationToken.None);
        var lyrics = LoadLyricsAsync(song, CancellationToken.None);
        var switching = _player.PlayUrlAsync(song, wav, true);
        var wait = Stopwatch.StartNew();
        while (!switching.IsCompleted && wait.ElapsedMilliseconds < 6000) Pump(25);
        Check(switching.IsCompletedSuccessfully && switching.Result && art.IsCompletedSuccessfully &&
            lyrics.IsCompletedSuccessfully && _artworkDeferred && _lyricsReleased && !_lyricsBound,
            "Unexpected hidden song work");
        Pump(1000);
        Cover(0);
        wait.Restart();
        while ((!_lyricsBound || _lyrics.Count < 3 || _albumBackdrops == null) && wait.ElapsedMilliseconds < 5000) Pump(50);
        Pump(400);
        AssertAligned();
        Check(!_artworkDeferred && !_lyricsReleased && _lyrics.Count == 3 &&
            _lyrics[0].Text == "First line" && _albumBackdrops != null && BigCoverImage.Source != null &&
            _player.CurrentTrack?.Id == song.Id, "Failed deferred local artwork/lyrics");
        Console.WriteLine("PASS second track, deferred cover and offline lyrics");
        _settings.EnableCoverRhythm = false;
        _settings.EnableLyricsVisualizer = false;
        _settings.Appearance = Look with { LyricsBackdrop = "Solid" };
        ApplyLyricsBackgroundStyleVisuals();
        Pump(100);
        Check(_rhythmTimer?.IsEnabled != true, "Unused spectrum sampler running on a solid background");
        _settings.EnableLyricsVisualizer = true;
        _settings.Appearance = Look with { LyricsBackdrop = "CinematicCover" };
        ApplyLyricsBackgroundStyleVisuals();
        Pump(100);
        Check(_rhythmTimer?.IsEnabled == true, "Spectrum clock did not restart with the visualizer");
        Console.WriteLine("PASS static background and visualizer restart");
        // Real button handlers, isolated fixture songs, no platform requests.
        void Click(System.Windows.Controls.Button b) =>
            b.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Click(BigCollectBtn);
        Pump(200);
        Check(LyricsCoverRhythm.IsVisible && !MiniCommentsButton.IsVisible && !MiniLikeBtn.IsVisible,
            "Lyrics menu must provide rhythm without duplicating the rail");
        Click(BigCollectBtn);
        Click(CoverCommentsButton);
        Pump(510);
        Check(CoverComments != null && CoverCommentsHost.IsVisible && !CoverQueueContent.IsVisible &&
              CoverComments.Message.Text.Contains("本地") && !CoverComments.HotButton.IsEnabled,
              "Local song should not request platform comments");
        Click(CoverQueueButton);
        Pump(100);
        Check(CoverComments == null && CoverQueueList.IsVisible && _coverQueueOpen,
              "Comment to queue did not switch in place");
        Click(CoverCommentsButton);
        Click(CoverPanelClose);
        Pump(430);
        Check(!_coverQueueOpen && CoverComments == null && CoverQueuePanel.Visibility == Visibility.Collapsed,
              "Cover comments retained after close");
        Console.WriteLine("PASS cover comments, local isolation and switch to queue");
        CloseLyricsView_Click(this, new RoutedEventArgs());
        _settings.Appearance = Look with { Motion = true, Background = "Flow" };
        UpdateFlowMotion();
        Pump(1000);
        Cover(42);
        Pump(250);
        double heldFlow = FlowDrift.X;
        AssertFrozen("home-covered", 2200);
        if (SystemParameters.ClientAreaAnimation) Check(_flowX == null && _flowY == null && _hiddenFlowTime != null, "Flow still active");
        Cover(0);
        Check(Math.Abs(FlowDrift.X - heldFlow) < 2, "Flow position jumped on resume");
        Pump(350);
        if (SystemParameters.ClientAreaAnimation) Check(_flowX?.IsPaused == false && _flowY?.IsPaused == false, "Failed to resume flow");
        Console.WriteLine("PASS home motion");

        Click(SettingsBtn);
        Pump(320);
        GoToPreference("Storage"); Pump(85);
        bool hadCache = _preferenceCache != null;
        AddWheelScroll(SettingsScroll, 200, false);
        Pump(55);
        Cover(42);
        Check(_isSettingsOpen && _preferenceCache == null && MainViewportLayer.CacheMode == null &&
              SidebarClipHost.CacheMode == null && !_globalSmoothScrolls.ContainsKey(SettingsScroll),
              "Background kept the preferences cache or wheel clock");
        double heldOffset = SettingsScroll.VerticalOffset;
        Pump(240);
        Cover(0);
        Pump(100);
        Check((_preferenceCache != null) == hadCache && Math.Abs(SettingsScroll.VerticalOffset - heldOffset) < .01,
              "Preferences did not resume at their held offset");
        CloseSettingsPanel();
        Pump(250);
        Check(_preferenceCache == null, "Panel cache remained after close");
        Console.WriteLine("PASS preferences release and restore while covered");

        var rows = Enumerable.Range(0, 560).Select(i => new TrackItem
        {
            Source = MusicSource.Local, Id = 1000 + i, LocalFilePath = wav, Name = "Row " + i, DurationMs = 100000
        }).ToArray();
        rows[320] = song;
        _player.SetQueueAndSelect(rows, song);
        QueueListBox.ItemsSource = null;
        _queueRowsDirty = true;
        PrepareQueueView();
        Check(_queueFillTimer?.IsEnabled == true, "Long queue did not start staged warmup");
        Pump(55);
        SetQueueOpen(true);
        Pump(750);
        Check(_queueFillTimer == null && double.IsPositiveInfinity(QueueListBox.MaxHeight) &&
              QueueListBox.Items.Count == rows.Length && QueueListBox.SelectedItem == song &&
              QueueOverlay.Visibility == Visibility.Visible, "Opening during warmup left an incomplete queue");
        var snapshot = QueueListBox.ItemsSource;
        _player.SetQueueAndSelect(rows, song);
        _queueRowsDirty = true;
        RefreshQueueList();
        Check(ReferenceEquals(snapshot, QueueListBox.ItemsSource), "Same queue rebuilt its rows");
        (rows[0], rows[1]) = (rows[1], rows[0]);
        _player.SetQueueAndSelect(rows, song);
        _queueRowsDirty = true;
        RefreshQueueList();
        Check(ReferenceEquals(rows[0], QueueListBox.Items[0]), "Reordered queue kept stale metadata");
        SetQueueOpen(false);
        Pump(65);
        SetQueueOpen(true);
        Pump(80);
        SetQueueOpen(false);
        Pump(750);
        Check(!_isQueueOpen && QueueScene.Visual == null && QueuePanel.CacheMode == null &&
              QueueOverlay.Visibility != Visibility.Visible, "Queue retained its live scene after rapid reversal");
        Console.WriteLine("PASS interrupted warmup, row reuse, reorder and rapid queue reversal");

        Click(MiniAddBtn);
        Click(MiniCommentsButton);
        Pump(700);
        Check(MainComments?.IsVisible == true && !QueueContent.IsVisible, "Home comments did not open");
        // Replacing a cached comment tab in the middle of a wheel gesture
        // must not let the previous tab move the new one below the first reply.
        var replies = Enumerable.Range(1, 20).Select(i => new SongComment(i.ToString(), "Test",
            i % 2 == 0 ? new string('测', 120) : "Short reply", "", "", 0)).ToArray();
        var threaded = new Views.SongCommentsView((_, _, _) => Task.FromResult(
            new SongCommentPage(replies, replies.Reverse().ToArray(), 48, true)), false, CancelWheelScroll);
        MainComments!.Cancel();
        MainCommentsHost.Content = threaded;
        threaded.ChangeSong(new TrackItem { Source = MusicSource.QQ, Id = -55 }, false);
        Pump(360);
        var discussion = FindDescendant<System.Windows.Controls.ScrollViewer>(threaded);
        Check(discussion?.ScrollableHeight > 100 && threaded.Rows.ItemContainerGenerator.ContainerFromIndex(19) == null,
            "A long comment thread wasn't virtualized");
        discussion!.ScrollToBottom();
        Pump(180);
        Check(discussion.VerticalOffset > 0 && threaded.Rows.ItemContainerGenerator.ContainerFromIndex(19) != null,
            "Trailing replies are not reachable");
        AddWheelScroll(discussion, -420, false);
        Check(_globalSmoothScrolls.ContainsKey(discussion), "No pending comment scroll");
        Click(threaded.LatestButton);
        Pump(260);
        Check(!_globalSmoothScrolls.ContainsKey(discussion) && discussion.VerticalOffset < 1 &&
            threaded.Rows.ItemContainerGenerator.ContainerFromIndex(0) != null && threaded.Next.IsEnabled,
            "Previous tab inertia displaced the first reply");
        Click(QueueBtn);
        Check(MainComments == null && QueueContent.IsVisible && _isQueueOpen, "Home queue did not return");
        Click(MiniAddBtn);
        Click(MiniCommentsButton);
        Click(MiniAddBtn);
        Click(MiniCommentsButton);
        Pump(700);
        Check(MainComments == null && !_isQueueOpen && QueueScene.Visual == null, "Closed comments retained scene");

        using var qqJson = System.Text.Json.JsonDocument.Parse("""
            {"code":0,"topid":42,"morecomment":1,"hot_comment":{"commentlist":[{"commentid":"5","nick":"A","rootcommentcontent":"a &amp; b"}]},
             "comment":{"commenttotal":33,"commentlist":[{"commentid":"6","nick":"A","time":1700000000,
             "rootcommentcontent":"original","middlecommentcontent":[{"replynick":"B","subcommentcontent":"reply"}]}]}}
            """);
        using var netJson = System.Text.Json.JsonDocument.Parse("""
            {"code":200,"comments":[{"commentId":6,"user":{"nickname":"C"},"content":"new","time":1700000000000,"likedCount":123},
            {"commentId":6,"content":"duplicate"}],"more":false,"total":1}
            """);
        var a = SongComments.Parse(qqJson.RootElement, true, 42, 0);
        var b = SongComments.Parse(netJson.RootElement, false, 42, 0);
        Check(a.Hot.Single().Text == "a & b" && a.Latest.Single() is { Text: "reply", Author: "B", Quote: "original" }
              && a.More && b.Latest.Single() is { Likes: 123, Text: "new" } && !b.More &&
              a.Latest[0].Time == b.Latest[0].Time, "Comment field mapping or time mismatch");
        try { SongComments.Parse(qqJson.RootElement, true, 43, 0); throw new Exception("Wrong song accepted"); }
        catch (InvalidDataException) { }

        var late = new TaskCompletionSource<SongCommentPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken oldToken = default;
        var panel = new Views.SongCommentsView((item, page, token) =>
        {
            if (item.Source != MusicSource.QQ) return Task.FromResult(b);
            oldToken = token;
            return late.Task;
        }, false);
        var qqTrack = new TrackItem { Source = MusicSource.QQ, Id = -42 };
        var netTrack = new TrackItem { Source = MusicSource.Netease, Id = 42 };
        panel.ChangeSong(qqTrack, false);
        Pump(230);
        panel.ChangeSong(netTrack, false);
        Pump(230);
        late.SetResult(a);
        Pump(80);
        Check(oldToken.IsCancellationRequested && ReferenceEquals(panel.Rows.ItemsSource, b.Latest),
              "Slow QQ response replaced new NetEase comments");
        int calls = 0;
        var retry = new Views.SongCommentsView((item, page, token) => ++calls == 1
            ? Task.FromException<SongCommentPage>(new System.Net.Http.HttpRequestException())
            : Task.FromResult(page == 0 ? a : b), true);
        retry.ChangeSong(qqTrack, true);
        Pump(190);
        Check(calls == 0, "Hidden comments requested data");
        retry.Resume();
        Pump(240);
        Check(retry.Retry.Visibility == Visibility.Visible, "No comment retry");
        Click(retry.Retry);
        Pump(240);
        Check(ReferenceEquals(retry.Rows.ItemsSource, a.Hot), "Retry did not show hot comments");
        Click(retry.LatestButton);
        Click(retry.Next);
        Pump(240);
        Check(ReferenceEquals(retry.Rows.ItemsSource, b.Latest) && !retry.Next.IsEnabled && calls == 3,
              "Pagination failed");
        Click(retry.Prev);
        Check(ReferenceEquals(retry.Rows.ItemsSource, a.Latest) && calls == 3, "First page not reused");
        Console.WriteLine("PASS home comments, parsing, cancellation, deferral, retry and pagination");

        _player.TrackChanged += OnTrackChanged;
        _player.SetQueueAndSelect(new[] { song, track }, song);
        int gaplessCount = 0;
        _player.GaplessTrackAdvanced += _ => gaplessCount++;
        Cover(22);
        static HttpResponseMessage Audio(Stream body) => new(System.Net.HttpStatusCode.OK)
        {
            Content = new StreamContent(body)
        };
        static bool HasBuffer() => Directory.Exists(AppPaths.AudioTempDirectory) &&
            Directory.EnumerateFiles(AppPaths.AudioTempDirectory, "background-*.tmp").Any();

        Check(BackgroundAudioBuffer.Prepare("https://qq.com.invalid/x", _api) == null &&
              BackgroundAudioBuffer.Prepare("file:///X:/song.wav", _api) == null &&
              BackgroundAudioBuffer.Prepare("https://ws.stream.qqmusic.qq.com/test", _api) != null,
              "Unexpected background audio host policy");
        foreach (long length in new[] { 0L, 4096L, 150L * 1024 * 1024 })
        {
            var invalid = Audio(new MemoryStream(new byte[2048]));
            invalid.Content.Headers.ContentLength = length;
            var read = BackgroundAudioBuffer.TryOpenAsync(_ => Task.FromResult(invalid), CancellationToken.None);
            Check(read.GetAwaiter().GetResult() == null && !HasBuffer(), "Invalid response kept a temp file");
        }
        using (var cancel = new CancellationTokenSource())
        {
            var canceled = BackgroundAudioBuffer.TryOpenAsync(_ =>
            {
                cancel.Cancel();
                return Task.FromResult(Audio(new MemoryStream(new byte[8192])));
            }, cancel.Token);
            try { canceled.GetAwaiter().GetResult(); throw new Exception("Cancellation ignored"); }
            catch (OperationCanceledException) { }
            Check(!HasBuffer(), "Cancelled prefetch left a file");
        }
        Console.WriteLine("PASS rejected truncated, oversized and cancelled audio buffers");
        var seekWindow = new BassGaplessEngine.SeekWindow(0);
        Check(seekWindow.Continue(11000, 1) && seekWindow.Continue(21000, 2) &&
              seekWindow.Continue(32999, 2) && !seekWindow.Continue(33000, 2), "Seek stall timeout");
        seekWindow = new(0);
        for (int i = 1; i <= 5; ++i) Check(seekWindow.Continue(i * 11000, i), "Slow download is advancing");
        Check(!seekWindow.Continue(60000, 6) && !new BassGaplessEngine.SeekWindow(0).Continue(5, -1),
            "Seek deadline/cancellation");
        Console.WriteLine("PASS bounded wait for an advancing stream, cancellation and stall deadline");
        _player.Seek(TimeSpan.FromSeconds(96));
        _player.PreloadNextUrl(track, "https://audio.invalid/next", prepare: ct =>
            BackgroundAudioBuffer.TryOpenAsync(_ => Task.FromResult(Audio(File.OpenRead(wav))), ct));
        wait.Restart();
        while (!_player.HasPreloadedTrack(track) && wait.ElapsedMilliseconds < 2600) Pump(35);
        Check(_player.HasPreloadedTrack(track) && HasBuffer(), "BASS did not retain temporary file handle");
        wait.Restart();
        while (gaplessCount == 0 && wait.ElapsedMilliseconds < 8000) Pump(40);
        Check(gaplessCount == 1 && _player.CurrentTrack?.Id == track.Id && _player.IsPlaying, "No gapless transition");
        Check(Title.Contains(track.Name) && TaskbarItemInfo.Description.Contains(track.Name) &&
            MiniTitleText.Text == track.Name && BigTitleText.Text == track.Name, "Stale title after gapless switch");
        AssertFrozen("gapless", 2550);
        Cover(0);
        Pump(600);
        Check(_lastProgressSecond is >= 1 and <= 6 && _player.IsPlaying, "Bad display after gapless advance");
        _player.Seek(TimeSpan.FromSeconds(45));
        Pump(450);
        Check(_player.Position.TotalSeconds is >= 44 and <= 47 && _player.IsPlaying, "Seek on buffered song failed");
        // Use a real silent local stream to avoid disconnecting the machine or changing platform data.
        using (var stale = new CancellationTokenSource())
        {
            int originalRevision = _transportRevision;
            _reconnectCts = stale;
            SeekCurrentTrack(TimeSpan.FromSeconds(27));
            _reconnectCts = null;
            Pump(100);
            Check(stale.IsCancellationRequested && originalRevision != _transportRevision &&
                _player.Position.TotalSeconds is >= 26 and < 29, "Reconnect overwrote user seek");
        }
        var switchingDecoder = _player.SwitchQualityKeepingPositionAsync(track, wav, _player.Position, true, isLocalFile:true);
        _player.TogglePlayPause();
        wait.Restart();
        while (!switchingDecoder.IsCompleted && wait.ElapsedMilliseconds < 4500) Pump(30);
        Pump(200);
        Check(switchingDecoder.IsCompletedSuccessfully && switchingDecoder.Result && !_player.PlayWhenReady && !_player.IsPlaying &&
            _player.Position.TotalSeconds is >= 26 and < 29, "Quality switch ignored pause or position");
        Console.WriteLine("PASS seek cancels pending reconnect, pause during real decoder switch");
        _player.StopImmediatelyForSwitch();
        wait.Restart();
        while (HasBuffer() && wait.ElapsedMilliseconds < 2000) Pump(40);
        Check(!HasBuffer(), "Decoder left a temporary file after release");
        Console.WriteLine("PASS buffered gapless advance, seek and temp file cleanup");
        var corrected = new TrackItem { Id = track.Id, Source = track.Source, Name = "Corrected title",
            Artists = "New artist", LocalFilePath = wav, DurationMs = track.DurationMs };
        OnTrackChanged(corrected);
        int version = _artworkGeneration;
        OnTrackChanged(corrected);
        Check(Title.Contains(corrected.Name) && TaskbarItemInfo.Description.Contains(corrected.Artists) &&
            BigTitleText.Text == corrected.Name && MiniTitleText.Text == corrected.Name && version == _artworkGeneration,
            "Same lyric key suppressed metadata or invalidated current art twice");
        ResetEmptyQueue();
        Check(Title == BuildInfo.Product && TaskbarItemInfo.Description == BuildInfo.Product &&
            TaskbarItemInfo.ThumbButtonInfos.All(b => !b.IsEnabled), "Queue reset retained media metadata");
        Console.WriteLine("PASS taskbar metadata, gapless playback, refreshed tags and queue reset");
        _player.PauseFadeMs = 0;
        _player.Mode = PlayMode.Sequential;
        var absent = new TrackItem { Id=44401, Source=MusicSource.Local, Name="Missing", LocalFilePath=Path.Combine(dir,"missing.wav") };
        var after = new TrackItem { Id=44402, Source=MusicSource.Local, Name="Playable", LocalFilePath=wav, DurationMs=100000 };
        _player.SetQueueAndSelect([track,absent,after], track);
        var opened = _player.PlayUrlAsync(track, wav, true, startPosition:TimeSpan.FromSeconds(99.6));
        wait.Restart();
        while (wait.ElapsedMilliseconds < 5500 && (!ReferenceEquals(_player.CurrentTrack,after) || !_player.IsPlaying)) Pump(30);
        Check(opened.IsCompletedSuccessfully && _player.IsPlaying && ReferenceEquals(_player.CurrentTrack,after),
            "Natural end failed to skip unavailable track");
        Pump(550);
        _player.TogglePlayPause();
        var paused = _player.Position;
        Pump(700);
        Check(paused.TotalMilliseconds > 100 && _player.Position == paused, "Paused output buffer drift");
        // Reuse the same position across a long seek and pause. A stale clock must not
        // immediately reconnect at the first stationary sample after either operation.
        var seekSample = TimeSpan.FromSeconds(15);
        long sampleTick = Environment.TickCount64;
        _player.ObserveStreamStall(seekSample, sampleTick);
        _player.Seek(seekSample);
        Check(!_player.ObserveStreamStall(seekSample, sampleTick + 16000), "Seek counted as stalled playback");
        Pump(250);
        Check(_player.Position == seekSample && _settings.LastPositionSeconds == 15, "Paused seek lost its checkpoint");
        SeekCurrentTrack(TimeSpan.Zero);
        Check(_settings.LastPositionSeconds == 0 && !_player.IsPlaying, "Explicit rewind while paused ignored");
        SeekCurrentTrack(seekSample);
        Check(_settings.LastPositionSeconds == 15 && !_player.IsPlaying, "Paused seek started playback");
        Console.WriteLine("PASS paused seek and explicit rewind checkpoint without resuming");
        _player.TogglePlayPause();
        Pump(900);
        Check(_player.IsPlaying && _player.Position.TotalSeconds is > 15.2 and < 17, "Resume after paused seek");
        Console.WriteLine($"PASS natural end skipped missing file, pause held at {paused.TotalSeconds:F3}s, seek and resume");
        _player.StopImmediatelyForSwitch();
        // A saved progress bar can exist before there is a decoder. Exercise the
        // actual buttons in that state, including a failed first open and retry.
        var restored = new TrackItem { Source = MusicSource.Local, Id = 44403, Name = "Restored",
            LocalFilePath = Path.Combine(dir, "restored.wav"), DurationMs = 100000 };
        _settings.LastTrack = SavedTrackSnapshot.FromTrack(restored);
        _settings.LastPositionSeconds = 37.6;
        AppSettingsService.SaveLastQueue("Resume test", [restored, after]);
        RestoreLastPlaybackState();
        Check(_pendingResumeTrack?.Id == restored.Id && !_player.IsCurrentTrackLoaded, "Missing cold resume selection");
        Click(PlayPauseBtn);
        Pump(80);
        Check(!IsPreparingTrack && !_player.PlayWhenReady && _pendingResumeSeconds == 37.6 &&
            PlayBufferRing.Visibility == Visibility.Collapsed && BigPlayBufferRing.Visibility == Visibility.Collapsed,
            "Failed start left a busy button or lost the resume point");
        File.Copy(wav, restored.LocalFilePath);
        Click(PlayPauseBtn);
        var firstOpen = _playTrackCts;
        Click(BigPlayPauseBtn);
        Check(firstOpen == _playTrackCts && !_player.PlayWhenReady, "Pause restarted a cold open");
        wait.Restart();
        while (IsPreparingTrack && wait.ElapsedMilliseconds < 6000) Pump(20);
        Check(!IsPreparingTrack && _pendingResumeTrack == null && _player.IsCurrentTrackLoaded &&
            !_player.IsPlaying && Math.Abs(_player.Position.TotalSeconds - 37.6) < .1, "Late audio after pause while loading");
        // Seed an old stationary sample, then check at device start, before any timer tick.
        var startSample = TimeSpan.FromSeconds(37.6);
        long firstTick = Environment.TickCount64 + 16000;
        _player.ObserveStreamStall(startSample, firstTick - 16000);
        bool? earlyReconnect = null;
        void SampleOnResume(bool playing)
        {
            if (playing) earlyReconnect = _player.ObserveStreamStall(startSample, firstTick);
        }
        _player.PlayStateChanged += SampleOnResume;
        Click(PlayPauseBtn);
        Pump(650);
        _player.PlayStateChanged -= SampleOnResume;
        Check(earlyReconnect == false, "Paused or opening time counted as a stall");
        Check(_player.IsPlaying && _playTrackCts == firstOpen && _player.Position.TotalSeconds is > 37.8 and < 40,
            "First play after paused open reloaded the file or lost position");
        Console.WriteLine("PASS cold resume, failure retry, pause before first tick, continue on the same decoder");
        Check(!_player.ObserveStreamStall(startSample, firstTick) &&
              !_player.ObserveStreamStall(startSample + TimeSpan.FromMilliseconds(18), firstTick + 7999) &&
               _player.ObserveStreamStall(startSample, firstTick + 8000) &&
              !_player.ObserveStreamStall(startSample, firstTick + 18000), "Stall deadline or duplicate reconnect");
        var advanced = startSample + TimeSpan.FromSeconds(1);
        Check(!_player.ObserveStreamStall(advanced, firstTick + 18010) &&
               _player.ObserveStreamStall(advanced, firstTick + 26010), "Progress did not rearm stall detection");
        Console.WriteLine("PASS slow first sample, 8s real stall, single reconnect and recovery");

        // Hold the URL resolution phase open deterministically, without network access.
        _player.StopImmediatelyForSwitch();
        var selected = _player.CurrentTrack!;
        _pendingResumeTrack = selected;
        _pendingResumeSeconds = 37.6;
        var request = BeginTrackWork(selected);
        _startingTrackCts = request;
        _player.PreparePlayback(selected, request.Token);
        RefreshTransportButtons();
        Check(PlayBufferRing.Visibility == Visibility.Visible && BigPlayBufferRing.Visibility == Visibility.Visible,
            "No immediate buffering feedback");
        for (int i = 0; i < 6; i++)
        {
            Click(i % 2 == 0 ? PlayPauseBtn : BigPlayPauseBtn);
            Check(!request.IsCancellationRequested && _playTrackCts == request && TransportWantsPlay == (i % 2 != 0),
                "Repeated input replaced a pending request or lost the latest intent");
        }
        Click(PlayPauseBtn);
        ApplyProgressRatio(.42, true);
        ApplyProgressRatio(.17, true);
        Check(!request.IsCancellationRequested && !_player.PlayWhenReady && _pendingResumeSeconds == 17,
            "Dragging during preparation restarted playback");
        var attach = _player.PlayUrlAsync(selected, selected.LocalFilePath, true,
            cancellationToken: request.Token, startPosition: TimeSpan.FromSeconds(37.6));
        wait.Restart();
        while (!attach.IsCompleted && wait.ElapsedMilliseconds < 6000) Pump(20);
        Check(attach.IsCompletedSuccessfully && attach.Result && !_player.IsPlaying &&
            Math.Abs(_player.Position.TotalSeconds - 17) < .1, "New seek or pause lost at attachment");
        _ = PlayTrackAsync(after);
        var replacement = _startingTrackCts;
        FinishTrackStart(request);
        Check(request.IsCancellationRequested && _startingTrackCts == replacement,
            "A stale completion modified the new start");
        wait.Restart();
        while (IsPreparingTrack && wait.ElapsedMilliseconds < 6000) Pump(20);
        Check(!IsPreparingTrack && _player.IsPlaying && _player.CurrentTrack?.Id == after.Id &&
            PlayBufferRing.Visibility == Visibility.Collapsed && BigPlayBufferRing.Visibility == Visibility.Collapsed,
            "The new selection inherited the previous pause or remained busy");
        Console.WriteLine("PASS repeated play/pause, shared loading state, latest seek and song replacement");
        _player.StopImmediatelyForSwitch();
        Console.WriteLine("PASS isolated playback");
    }
}
