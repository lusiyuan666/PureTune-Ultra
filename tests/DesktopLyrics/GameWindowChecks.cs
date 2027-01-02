using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // Opt-in. This is a second, isolated process with a real foreground HWND.
    // No game attachment, synthetic input, production profile or network access.
    private const int SwitchHost = 0x8000 + 72;
    [DllImport("gdi32.dll", EntryPoint = "D3DKMTCheckExclusiveOwnership")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HasExclusiveOwner();
    internal static int RunGameHost(string mode)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        var host = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            Title = "PureTune QA Fullscreen " + mode, ShowInTaskbar = true, Topmost = true, WindowStartupLocation = WindowStartupLocation.Manual,
            AllowsTransparency = mode == "layered", Background = new SolidColorBrush(Color.FromRgb(18, 23, 33)),
            Left = 0, Top = 0, Width = SystemParameters.PrimaryScreenWidth,
            Height = SystemParameters.PrimaryScreenHeight,
            Content = new TextBlock { Text = "PureTune  ·  无边框全屏测试", FontSize = 20,
                Foreground = Brushes.White, Margin = new Thickness(40) }
        };
        using var surface = mode.StartsWith("dxgi", StringComparison.Ordinal) ? new GameSurface() : null;
        bool exclusive = mode == "dxgi-exclusive";
        if (surface != null && !exclusive) host.Content = surface;
        bool accepted = true;
        void Enter()
        {
            host.Activate();
            if (!exclusive) return;
            // Wait until the native foreground transition actually completes.
            int attempts = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
            timer.Tick += (_, _) =>
            {
                if (++attempts > 290)
                {
                    accepted = false;
                    timer.Stop();
                    return;
                }
                if (GetForegroundWindow() != new WindowInteropHelper(host).Handle) return;
                surface!.SetExclusive(true);
                if (!surface.Fullscreen && attempts < 285) return;
                accepted &= surface.Fullscreen;
                timer.Stop();
            };
            timer.Start();
        }
        // Cooperating second window. Switch real foreground HWNDs on this
        // desktop without sending keystrokes to any unrelated application.
        var other = new Window
        {
            Title = "PureTune QA 切出全屏", Width = 440, Height = 220,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new TextBlock { Text = "正在验证桌面歌词恢复原设置", Margin = new Thickness(30) }
        };
        host.SourceInitialized += (_, _) =>
            HwndSource.FromHwnd(new WindowInteropHelper(host).Handle)!.AddHook(
                (nint hwnd, int message, nint command, nint _, ref bool handled) =>
                {
                    if (message == SwitchHost + 1)
                {
                    handled = true;
                    return surface?.Fullscreen == true ? 1 : 0;
                }
                if (message != SwitchHost) return 0;
                    handled = true;
                    if (!host.IsActive && !other.IsActive) return 0;
                    if (command == 0)
                    {
                        host.Topmost = true;
                        host.Show();
                        Enter();
                        other.Hide();
                    }
                    else
                    {
                        if (exclusive) surface!.SetExclusive(false);
                    host.Topmost = false;
                        other.Show();
                        other.Activate();
                        if (command == 2) host.Hide();
                    }
                    return 0;
                });
        var limit = new DispatcherTimer { Interval = TimeSpan.FromSeconds(55) };
        limit.Tick += (_, _) => host.Close();
        limit.Start();
        host.Loaded += (_, _) =>
        {
            if (exclusive)
            {
                var dpi = VisualTreeHelper.GetDpi(host);
                surface!.CreateSurface(new WindowInteropHelper(host).Handle,
                    (int)Math.Round(host.ActualWidth * dpi.DpiScaleX),
                    (int)Math.Round(host.ActualHeight * dpi.DpiScaleY), () => host.IsVisible);
            }
            Enter();
        };
        host.Closing += (_, _) => { if (exclusive && surface!.Fullscreen) surface.SetExclusive(false); };
        if (exclusive)
        {
            var probe = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            probe.Tick += (_, _) =>
            {
                if (host.IsActive && surface!.Frames > 0)
                    Console.WriteLine($"D3D sample frames={surface.Frames} fullscreen={surface.Fullscreen}");
            };
            probe.Start();
        }
        int result = app.Run(host);
        if (surface == null) return result;
        Console.WriteLine($"D3D11 presented={surface.Frames}");
        if (exclusive) surface.ReleaseSurface();
        return surface.Frames >= 30 && accepted ? result : 3;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindow")]
    private static extern nint TestGetWindow(nint hwnd, uint cmd);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostToGameHost(nint hwnd, uint message, nint w, nint l);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(System.Drawing.Point point);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern nint QueryGameHost(nint hwnd, uint message, nint w, nint l, uint flags, uint timeout, out nint active);

    private void CheckGameWindow(Action<int> pump)
    {
        var window = _desktopLyricsWindow!;
        var options = _settings.DesktopLyrics;
        var pinned = _settings.PinDesktopLyrics;
        var through = _settings.DesktopLyricsClickThrough;
        var programs = _settings.GamePrograms;
        var hide = _settings.HideLyricsInFullscreen;
        var hideGame = _settings.HideLyricsInGames;
        var originalState = WindowState;
        var lyric = new WindowInteropHelper(window).Handle;
        static bool Above(nint upper, nint lower)
        {
            for (int i = 0; i < 128 && lower != 0; ++i)
                if ((lower = TestGetWindow(lower, 3)) == upper) return true;
            return false;
        }
        static void Expect(bool value, string message)
        {
            if (!value) throw new InvalidOperationException("Game overlay: " + message);
        }
        void WaitFor(Func<bool> check, string message, int ms = 2300)
        {
            var timer = Stopwatch.StartNew();
            if (Environment.GetCommandLineArgs().Contains("--exclusive")) ms = Math.Max(5000, ms);
            while (!check() && timer.ElapsedMilliseconds < ms) pump(20);
            if (!check()) Console.WriteLine($"QA timeout state fg={GetForegroundWindow()} visible={window.IsVisible} top={window.Topmost} style={GetExtendedStyle(lyric, -20):X} target={FindFullscreenTarget(true)}");
            Expect(check(), message);
        }
        try
        {
            _settings.DesktopLyricsClickThrough = _settings.PinDesktopLyrics = false;
            window.SetClickThrough(false);
            window.ApplyPin(false);
            _settings.GamePrograms = [];
            Expect(!_settings.HideLyricsInGames && !_settings.HideLyricsInFullscreen, "factory settings required");
            CheckDesktopVisibility();
            int missingGlyphs = 0, lostOrder = 0;
            string[] modes = Environment.GetCommandLineArgs().Contains("--exclusive")
                ? ["dxgi-exclusive"] : ["dxgi", "ordinary", "layered", "dxgi-minimized"];
            foreach (string mode in modes)
            {
                // Repeat the hardware case with the main player minimized and
                // the user's normal pinned setting already on.
                bool keepPin = mode == "dxgi-minimized";
                if (keepPin)
                {
                    _settings.PinDesktopLyrics = true;
                    window.ApplyPin(true);
                    WindowState = WindowState.Minimized;
                    WaitFor(() => _isInLowPowerBackground, "main window did not enter background mode");
                }
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                start.ArgumentList.Add("--desktop-test-host");
                start.ArgumentList.Add(mode);
                using var child = Process.Start(start)!;
                nint game = 0;
                try
                {
                    WaitFor(() =>
                    {
                        if (child.HasExited) throw new InvalidOperationException($"test host exited {child.ExitCode}");
                        var fg = GetForegroundWindow();
                        if (fg == 0 || GetWindowThreadProcessId(fg, out uint pid) == 0 || pid != child.Id) return false;
                        game = fg;
                        return true;
                    }, "test host did not acquire foreground", 20000);
                    bool Overlay() => window.IsVisible && window.Topmost && !window.IsHitTestVisible &&
                        (GetExtendedStyle(lyric, -20) & 0x08000028) == 0x08000028 && Above(lyric, game);
                    Console.WriteLine($"HOST mode={mode} fg={GetForegroundWindow() == game} " +
                        $"style={GetExtendedStyle(game, -20):X} probe={_deskProbe?.IsEnabled == true}");
                    WaitFor(Overlay, $"ordinary lyrics not visible above {mode} fullscreen");
                    if (mode == "dxgi-exclusive") pump(500);
                    Expect(GetForegroundWindow() == game, "activation on overlay entry");
                    const uint still = 0x13; // no move, resize or activation
                    Expect(SetWindowPos(game, new IntPtr(-1), 0, 0, 0, 0, still) && Above(game, lyric),
                        "host could not raise itself");
                    WaitFor(Overlay, "same HWND promoted over the lyrics");
                    Expect(GetForegroundWindow() == game, "activation on overlay repair");

                    Expect(SetWindowPos(lyric, new IntPtr(-2), 0, 0, 0, 0, still) &&
                        (GetExtendedStyle(lyric, -20) & 8) == 0, "cannot lower test lyrics");
                    WaitFor(Overlay, "lost native topmost state not restored");
                    void SwitchRepeatedly(string layout)
                    {
                        for (int iteration = 1; iteration <= 4; ++iteration)
                        {
                            int command = iteration % 2 == 0 ? 2 : 1;
                            var elapsed = Stopwatch.StartNew();
                            Expect(PostToGameHost(game, SwitchHost, command, 0), "cannot switch away");
                            bool Away()
                            {
                                var fg = GetForegroundWindow();
                                return fg != 0 && fg != game && GetWindowThreadProcessId(fg, out uint pid) != 0 &&
                                    pid == child.Id && window.IsVisible && window.IsHitTestVisible && window.Topmost == keepPin &&
                                    (GetExtendedStyle(lyric, -20) & 0x08000028) == (keepPin ? 8 : 0);
                            }
                            WaitFor(Away, $"{layout} did not restore mouse and pin when switching away");
                            long away = elapsed.ElapsedMilliseconds;
                            elapsed.Restart();
                            Expect(PostToGameHost(game, SwitchHost, 0, 0), "cannot switch back");
                            WaitFor(() => GetForegroundWindow() == game && Overlay(), $"{layout} lost after return");
                            long back = elapsed.ElapsedMilliseconds;
                            // Foreground notification now precedes the host's delayed
                            // SetFullscreenState. Measure after that call actually finishes.
                            if (mode == "dxgi-exclusive")
                            {
                                WaitFor(() => QueryGameHost(game, SwitchHost + 1, 0, 0, 2, 800, out var state) != 0 &&
                                    state == 1, "DXGI transition did not complete");
                                Console.WriteLine($"DXGI ready at {elapsed.ElapsedMilliseconds}ms");
                            }
                            pump(mode == "dxgi-exclusive" ? 330 : 100);
                            if (!Overlay() || GetForegroundWindow() != game)
                                Console.WriteLine($"SETTLE fg={GetForegroundWindow() == game} style={GetExtendedStyle(lyric, -20):X} above={Above(lyric, game)} visible={window.IsVisible} top={window.Topmost} pass={!window.IsHitTestVisible} interval={_deskProbe?.Interval.TotalMilliseconds}");
                            Expect(GetForegroundWindow() == game && Overlay(), "overlay lost after settling");
                            Expect(options.Layout == layout && _settings.PinDesktopLyrics == keepPin &&
                                !_settings.DesktopLyricsClickThrough, "temporary changes persisted");
                            Expect(window.ActiveText is { IsVisible: true, Text.Length: > 0 }, "lyrics blank on return");
                            Expect(GetWindowRect(lyric, out var bounds), "missing lyric bounds");
                            var hit = WindowFromPoint(new System.Drawing.Point((bounds.Left + bounds.Right) / 2,
                                (bounds.Top + bounds.Bottom) / 2));
                            Expect(hit != 0 && GetWindowThreadProcessId(hit, out uint hitPid) != 0 &&
                                hitPid == child.Id, "underlying game not receiving mouse hit test");
                            if (layout == "Game") Expect(!window.IsRendering, "game animation resumed");
                            if (mode == "dxgi-exclusive")
                                Expect(QueryGameHost(game, SwitchHost + 1, 0, 0, 2, 800, out var active) != 0 && active == 1,
                                    "DXGI fullscreen state was not confirmed at sample time");
                            SHQueryUserNotificationState(out var shellState);
                            Console.WriteLine($"DISPLAY shell={shellState} exclusiveOwner={HasExclusiveOwner()} target={FindFullscreenTarget(true) == game}");
                            int bright = GamePixelChecks.BrightPixels(window.ActiveText!);
                            Console.WriteLine($"PIXELS host={mode} layout={layout} cycle={iteration} bright={bright}");
                            bool missing = bright <= 50;
                            if (Environment.GetCommandLineArgs().Contains("--duplicate-output"))
                            {
                                int direct = DuplicationCheck.Read(window.ActiveText!, () => GetForegroundWindow() == game);
                                Console.WriteLine($"DIRECT pixels={direct} layout={layout} host={mode}");
                                missing |= direct <= 50;
                            }
                            if (missing) missingGlyphs++;
                            if (GetForegroundWindow() != game || !Overlay())
                            {
                                Console.WriteLine($"ORDER post-capture fg={GetForegroundWindow() == game} style={GetExtendedStyle(lyric, -20):X} above={Above(lyric,game)} visible={window.IsVisible} top={window.Topmost} pass={!window.IsHitTestVisible}");
                                lostOrder++;
                                Expect(GetForegroundWindow() == game, "host lost during sampling");
                                WaitFor(Overlay, "overlay lost after sampling", 700);
                            }
                            Console.WriteLine($"SWITCH host={mode} layout={layout} cycle={iteration} away={away} back={back}");
                        }
                    }
                    if (!Environment.GetCommandLineArgs().Contains("--static-only"))
                        SwitchRepeatedly("Single");
                    _settings.HideLyricsInFullscreen = options.HideOnFullscreen = _settings.HideLyricsInGames = options.HideOnGame = true;
                    CheckDesktopVisibility();
                    Expect(Overlay(), "legacy preferences suppressed full-screen lyrics");
                    window.SelectLayout("Game");
                    WaitFor(Overlay, "static layout lost the overlay");
                    Expect(!window.IsRendering, "static layout started animating");
                    SwitchRepeatedly("Game");
                    _desktopRevealUntil = Environment.TickCount64 + 20_000;
                    CheckDesktopVisibility();
                    Expect(Overlay(), "recovery suspended fullscreen pinning");
                    _desktopRevealUntil = 0;
                    _settings.HideLyricsInGames = options.HideOnGame = false;
                    _settings.GamePrograms = [child.ProcessName + ".exe"];
                    window.SelectLayout("Single");
                    WaitFor(Overlay, "lost named fullscreen game");
                    _settings.HideLyricsInGames = options.HideOnGame = true;
                    _settings.HideLyricsInFullscreen = options.HideOnFullscreen = false;
                    CheckDesktopVisibility();
                    Expect(Overlay(), "legacy flag suppressed named game lyrics");
                    _settings.GamePrograms = [];
                    _settings.HideLyricsInGames = options.HideOnGame = false;
                    CheckDesktopVisibility();
                    WaitFor(Overlay, "lost overlay after clearing legacy fields");
                    Expect(GetForegroundWindow() == game, "lyrics stole gaming focus");
                }
                finally
                {
                    if (game != 0 && GetWindowThreadProcessId(game, out uint pid) != 0 && pid == child.Id)
                        PostToGameHost(game, 0x10, 0, 0);
                    else child.CloseMainWindow();
                    child.WaitForExit(2000);
                }
                Expect(child.HasExited && child.ExitCode == 0, "test host did not finish cleanly");
                WaitFor(() => window.IsVisible && window.IsHitTestVisible && window.Topmost == keepPin,
                    "ordinary preferences not restored on exit");
                Expect(_settings.PinDesktopLyrics == keepPin && !_settings.DesktopLyricsClickThrough,
                    "temporary overlay saved as a preference");
                Console.WriteLine($"QA {mode} sampled missing={missingGlyphs}");
                Expect(missingGlyphs == 0, "missing bright glyphs in desktop sample");
                Expect(lostOrder == 0, "overlay lost during sampling");
                Console.WriteLine($"PASS {mode} foreground, z-order repair, mouse, legacy settings, game mode, named process, exit");
            }
        }
        finally
        {
            if (WindowState != originalState) WindowState = originalState;
            _desktopRevealUntil = 0;
            _settings.GamePrograms = programs;
            _settings.PinDesktopLyrics = pinned;
            _settings.DesktopLyricsClickThrough = through;
            _settings.HideLyricsInFullscreen = options.HideOnFullscreen = hide;
            _settings.HideLyricsInGames = options.HideOnGame = hideGame;
            window.ApplyPin(pinned);
            window.SetClickThrough(through);
            CheckDesktopVisibility();
        }
    }
}
