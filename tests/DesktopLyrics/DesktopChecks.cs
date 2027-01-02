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

internal static class DesktopChecks
{
    // Skip the player mutex, setup, launcher, sign-in, and application-level startup.
    private sealed class TestApp : App { protected override void OnStartup(StartupEventArgs e) { } }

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
            // Mock HttpClient emits RequestStart, even with no transport attached.
            // Keep the hard stop on any name resolution, socket or unrelated URI.
            if (e.EventName == "RequestStart" && Environment.GetCommandLineArgs().Contains("--locator") &&
                e.Payload is { Count: >= 4 } values && ((values[1] as string == "music.163.com" &&
                values[3] as string is "/weapi/v6/playlist/detail" or "/weapi/v3/song/detail" or "/weapi/playlist/manipulate/tracks"
                    or "/weapi/user/playlist") || (values[1] as string == "u.y.qq.com" && values[3] as string == "/cgi-bin/musicu.fcg"))) return;
            if (e.EventName == "RequestStart" && Environment.GetCommandLineArgs().Contains("--artwork") &&
                e.Payload is { Count: >= 4 } request && request[1] as string == "y.gtimg.cn" &&
                (request[3] as string)?.StartsWith("/music/photo_new/T002", StringComparison.Ordinal) == true) return;
            Console.Error.WriteLine($"Unexpected {e.EventSource.Name} {e.EventName} operation in offline desktop lyric check.");
            Environment.Exit(2);
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        using var offline = new Offline();
        if (args is ["--desktop-test-host", var mode]) return MainWindow.RunGameHost(mode);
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
        var path = Path.Combine(AppPaths.DataDirectory, "settings.json");
        File.WriteAllText(path, """{"HideLyricsInGames":true,"HideLyricsInFullscreen":true}""");
        var old = AppSettingsService.Load();
        File.WriteAllText(path, """{"DesktopLyricsClickThrough":true}""");
        var legacy = AppSettingsService.Load();
        if (!legacy.DesktopLyrics.Locked || legacy.DesktopLyricsClickThrough)
            throw new InvalidOperationException("Legacy passthrough did not migrate to one lock");
        if (!old.DesktopLyrics.HideOnGame || !old.DesktopLyrics.HideOnFullscreen)
            throw new InvalidOperationException("Lost explicit legacy hide preferences");
        File.WriteAllText(path, """{"HideLyricsInGames":true,"HideLyricsInFullscreen":false,"DesktopLyrics":{"HideOnFullscreen":true}}""");
        var nested = AppSettingsService.Load();
        if (!nested.HideLyricsInFullscreen || !nested.DesktopLyrics.HideOnGame)
            throw new InvalidOperationException("Nested fullscreen preference ignored");
        Console.WriteLine("PASS explicit fullscreen and game hide preferences survive migration");
        File.WriteAllText(Path.Combine(AppPaths.DataDirectory, "settings.json"), """
            {
              "AutoCheckUpdates": false, "AutoMatchLocalLyrics": false, "KeepSignedIn": false,
              "EnableCoverRhythm": false, "EnableLyricsVisualizer": false, "AutoHideImmersiveControls": false,
              "Appearance": { "LyricsBackdrop": "CinematicCover" }
            }
            """);
        var app = new TestApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        app.Dispatcher.InvokeAsync(() =>
        {
            try
            {
                if (args.Contains("--locator")) new MainWindow(new PlaylistEditChecks.Response()).CheckDesktop();
                else if (args.Contains("--artwork")) new MainWindow(new CoverResponse()).CheckDesktop();
                else new MainWindow().CheckDesktop();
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


    internal void CheckDesktop()
    {
        Loaded -= MainWindow_Loaded;
        ContentRendered -= AfterInitialLayout;
        Activated -= Window_Activated;
        PreviewKeyDown -= Window_PreviewKeyDown;
        _fullscreenWatchTimer.Stop();
        Closing -= Window_Closing;
        ShowActivated = false;
        Opacity = 0;
        Show();
        if (Environment.GetCommandLineArgs().Contains("--naraka-title"))
        {
            CheckNarakaTitle(DesktopLyricsWindow.Pump);
            Close();
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--locator"))
        {
            CheckLocator(DesktopLyricsWindow.Pump);
            Close();
            return;
        }
        if (Environment.GetCommandLineArgs().Contains("--artwork"))
        {
            CheckArtwork(DesktopLyricsWindow.Pump);
            Close();
            return;
        }
        CheckDesktopSync(DesktopLyricsWindow.Pump);
        new DesktopLyricsWindow().CheckLayouts();
        Close();
    }
}

public partial class DesktopLyricsWindow
{
    internal static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    internal void CheckLayouts()
    {
        static void Check(bool pass, string reason)
        {
            if (!pass) throw new InvalidOperationException(reason);
        }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        void CheckPointer(bool through, string stage)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            Check(hwnd != IntPtr.Zero && _isClickThrough == through && IsHitTestVisible == !through &&
                ((style & WS_EX_TRANSPARENT) != 0) == through, $"native/WPF hit testing: {stage}");
            Check(Handles.Visibility == (through ? Visibility.Collapsed : Visibility.Visible), $"resize handles: {stage}");
            if (through)
                Check(!ControlBar.IsOpen && !ControlBar.Child.IsHitTestVisible &&
                    ControlBar.PopupAnimation == System.Windows.Controls.Primitives.PopupAnimation.None &&
                    _menu?.IsOpen != true && _preferences == null &&
                    HoverFrameBorder.Opacity == 0 && ResizeCornerThumb.Opacity == 0, $"controls open: {stage}");
        }

        var o = new DesktopLyricsOptions();
        ApplyOptions(o);
        ApplySavedConfig("Classic", 29, 23, .88, 722, 144, 461, 354, -30000, 30000, true, false);
        Check(o.Layout == "Classic" && Current.FontSize == 29 && o.Opacity == .88 &&
            Width == 722 && Top < SystemParameters.VirtualScreenHeight, "legacy config or detached screen");
        SelectLayout("Single");
        var lines = new List<LyricLine>();
        for (int i = 0; i < 13; ++i)
        {
            string words = i == 7 ? string.Concat(Enumerable.Repeat("晚风轻轻绕过窗台 🌙 ", 6)) :
                i == 8 ? "东边\n的灯" : i == 5 ? "山风停在窗前" : "山的那边亮起一盏灯";
            lines.Add(new LyricLine { Text = words, Time = TimeSpan.FromSeconds(i * 4),
                Translation = i == 6 ? "A light across the hills" : "", Romanization = i == 6 ? "shān" : "",
                Words = i == 6 ? [new(0, 4, 24000, 1500), new(4, 5, 25500, 2500)] : [] });
        }
        void CheckStillRow()
        {
            var row = _rows[0];
            Check(_animateUntil == 0 && !row.Motion.HasAnimatedProperties &&
                row.Stack.RenderTransform.Value.IsIdentity && !row.Stack.LayoutTransform.HasAnimatedProperties &&
                row.Stack.Opacity == 1 && !DependencyPropertyHelper.GetValueSource(row.Stack, OpacityProperty).IsAnimated,
                "single layout moved or faded on line change");
        }
        SetLyricsList(lines, null);
        UpdateActiveLine(5, lines[5]);
        Show();
        Pump(90);
        Check(ActiveText?.Text == lines[5].Text, "single layout before cue");
        UpdateActiveLine(6, lines[6]);
        CheckStillRow();
        Check(VisibleRows == 1 && ActiveText?.Text == lines[6].Text && ActiveText.Parts.Count >= 2, "single line");
        SyncPosition(TimeSpan.FromSeconds(24.2), true);
        Pump(60);
        Check(IsRendering && ActiveText!.Parts.Any(x => x.Seen), "clock running");
        SyncPosition(TimeSpan.FromSeconds(26), false);
        Check(!IsRendering, "paused still rendering");
        o.DimOnPause = true;
        UpdateAppearance();
        Check(LyricsContentContainer.Opacity < o.Opacity, "paused SDR was not dimmed");
        SyncPosition(TimeSpan.FromSeconds(26), true);
        Check(LyricsContentContainer.Opacity == o.Opacity, "resume left lyric dimmed");
        SyncPosition(TimeSpan.FromSeconds(26), false);
        Check(LyricsContentContainer.Opacity < o.Opacity, "second pause did not dim");
        o.DimOnPause = false;
        UpdateAppearance();
        Check(LyricsContentContainer.Opacity == o.Opacity, "disabling dim on pause");
        ShowToolbar(true);
        Pump(65);
        Check(ControlBar.IsOpen && ControlBar.Child.RenderSize.Width <= Width, "toolbar clipping");
        Click(SweepBtn);
        Check(o.Sweep == "Line", "single click line");
        Click(SweepBtn);
        Check(o.Sweep == "Real", "resume real timing");
        SelectStrategy("Smart");
        Click(SweepBtn);
        Click(SweepBtn);
        Check(o.Sweep == "Smart", "restore smart timing");
        SelectStrategy("Follow");
        SetMainSweepMode(2);
        Click(SweepBtn);
        Check(o.Sweep is "Real" or "Smart", "independent activation from main line mode");
        Click(ModeToggleBtn);
        Pump(50);
        Check(_menu is { IsOpen: true } && _menu.Items.Count == 6, "layout menu");
        var openedMenu = _menu!;
        Click(LockButton);
        Check(o.Locked && !openedMenu.IsOpen && !openedMenu.IsHitTestVisible,
            "lock did not immediately dismiss an existing popup");
        CheckPointer(true, "lock button");
        SetClickThrough(false);
        Window_MouseEnter(this, new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount));
        CheckPointer(true, "mouse enter while locked");
        ShowMore(true);
        CheckPointer(true, "context menu while locked");
        Click(ModeToggleBtn);
        CheckPointer(true, "layout menu while locked");
        Click(LockButton);
        Click(SettingsBtn);
        Pump(80);
        CheckPointer(true, "hover, context menu and queued toolbar clicks while locked");
        _unlockWatch!.Stop(); // Supply a deterministic pointer and clock.
        ResetUnlockHover();
        var text = ActiveText!;
        var hover = Enumerable.Range(0, (int)text.ActualWidth)
            .Select(x => text.TranslatePoint(new Point(x, text.ActualHeight / 2), Root))
            .First(p => !TextAt(p).IsEmpty);
        AdvanceUnlockHover(hover, 1000);
        AdvanceUnlockHover(hover, 1699);
        Check(!UnlockHint.IsOpen, "premature unlock");
        AdvanceUnlockHover(hover, 1700);
        Pump(60);
        Check(UnlockHint.IsOpen && UnlockHint.Child.IsHitTestVisible && !IsHitTestVisible, "only unlock button may receive input");
        AdvanceUnlockHover(new Point(-300, -300), 2100);
        Check(!UnlockHint.IsOpen && o.Locked, "leaving hint must not unlock");
        AdvanceUnlockHover(hover, 4000);
        AdvanceUnlockHover(hover, 4700);
        Pump(80);
        Click((Button)UnlockHint.Child);
        Check(!UnlockHint.IsOpen && !o.Locked, "hover unlock");
        CheckPointer(false, "unlock with interactive preference");
        Console.WriteLine("PASS locked hover 700ms, click-through, dismiss and unlock");
        ShowToolbar(true);
        Check(ControlBar.IsOpen && ControlBar.Child.IsHitTestVisible, "toolbar unavailable after unlock");
        Click(SettingsBtn);
        Pump(100);
        var preferences = _preferences!;
        Check(preferences.IsVisible && preferences.Editor.Sections.Children.Count == 5, "preferences");
        static IEnumerable<T> Find<T>(DependencyObject root) where T : FrameworkElement
        {
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<FrameworkElement>())
            {
                if (child is T item) yield return item;
                foreach (var nested in Find<T>(child)) yield return nested;
            }
        }
        static string Label(DependencyObject item) => System.Windows.Automation.AutomationProperties.GetName(item);
        var sections = preferences.Editor.Sections.Children.Cast<RadioButton>().ToArray();
        StackPanel[] pages = [preferences.Editor.LayoutPage, preferences.Editor.MotionPage, preferences.Editor.FontPage,
            preferences.Editor.ColorPage, preferences.Editor.VisibilityPage];
        Check(pages[0].Children.Count > 0 && pages.Skip(1).Where(p => p != preferences.Editor.ColorPage).All(p => p.Children.Count == 0) &&
            preferences.Editor.ColorTargets.Children.Count == 0,
            "unvisited desktop settings were eagerly constructed");
        var scroll = preferences.Editor.Scroller;
        int updates = 0;
        void Changed() => ++updates;
        OptionsChanged += Changed;
        for (int pass = 0; pass < 2; pass++)
        {
            if (pass == 1)
            {
                preferences.Width = preferences.MinWidth;
                preferences.Height = 340;
            }
            for (int tab = 0; tab < pages.Length; ++tab)
            {
                var page = pages[tab];
                sections[tab].IsChecked = true; // Checked drives navigation, not Button.Click.
                Pump(45);
                Check(page.IsVisible && pages.Count(p => p.IsVisible) == 1 && scroll.VerticalOffset < 1,
                    $"page did not open at the top: {page.Name}");
                var font = page == preferences.Editor.FontPage ? Find<ComboBox>(page).Single() : null;
                if (font != null)
                {
                    var wait = Stopwatch.StartNew();
                    while (!font.IsEnabled && wait.ElapsedMilliseconds < 8000) Pump(40);
                    Check(font.IsEnabled && font.Items.OfType<PlayerFont>().Any(f => f.Id == PlayerFonts.SourceHan),
                        "font list did not load");
                }
                Check(scroll.ViewportWidth > 0 && scroll.ViewportHeight > 0 &&
                    scroll.ExtentWidth <= scroll.ViewportWidth + 1 && scroll.ExtentHeight + 1 >= page.ActualHeight,
                    $"unreachable content: {page.Name}");
                var controls = Find<Control>(page).Where(c => c.IsVisible).ToArray();
                Check(controls.Length > 0, $"empty page: {page.Name}");
                foreach (var control in controls)
                {
                    var pos = control.TranslatePoint(new Point(), page);
                    Check(control.ActualWidth > 0 && control.ActualHeight > 0 && pos.X >= -1 && pos.Y >= -1 &&
                        pos.X + control.ActualWidth <= page.ActualWidth + 1 &&
                        pos.Y + control.ActualHeight <= page.ActualHeight + 1,
                        $"clipped control: {page.Name} {control.GetType().Name} {Label(control)}");
                }
                if (scroll.ScrollableHeight > 0)
                {
                    scroll.ScrollToBottom();
                    Pump(40);
                    Check(scroll.VerticalOffset + 1 >= scroll.ScrollableHeight, $"cannot reach bottom: {page.Name}");
                }
                if (pass != 0) continue;
                int before = updates;
                void Choose(string name) => controls.OfType<RadioButton>().Single(c => Label(c) == name).IsChecked = true;
                if (page == preferences.Editor.LayoutPage)
                {
                    Choose("游戏静态");
                    Check(o.Layout == "Game" && VisibleRows == 1, "game layout choice");
                    sections[1].IsChecked = true;
                    Pump(40);
                    Check(preferences.Editor.MotionPage.Children.Cast<UIElement>().Count(c => c.IsVisible) == 1 &&
                        !Find<RadioButton>(preferences.Editor.MotionPage).Any(c => c.IsVisible),
                        "static mode exposed animated controls");
                    sections[0].IsChecked = true;
                    Pump(40);
                    Choose("上下双行");
                    Check(o.Layout == "Double" && VisibleRows == 2, "layout change");
                    Choose("极简单行");
                }
                else if (page == preferences.Editor.MotionPage)
                {
                    string previous = o.Sweep;
                    Choose("整句");
                    Check(o.Sweep == "Line" && !controls.OfType<RadioButton>().Single(c => Label(c) == "微浮逐字").IsEnabled,
                        "line strategy did not disable effects");
                    Choose(previous == "Smart" ? "智能逐字" : "真实逐字");
                }
                else if (font != null)
                {
                    font.SelectedValue = PlayerFonts.SourceHan;
                    Check(o.FontName == PlayerFonts.SourceHan && _selectedFont != null, "font selection");
                    font.SelectedValue = "";
                    var size = controls.OfType<Slider>().Single(c => Label(c) == "当前布局字号");
                    double old = size.Value;
                    size.Value = old + 2;
                    Check(Current.FontSize == old + 2 && ActiveText?.FontSize == old + 2, "font slider");
                    size.Value = old;
                }
                else if (page == preferences.Editor.ColorPage)
                {
                    Click(controls.OfType<Button>().Single(c => Label(c) == "选取颜色 #FF88AD"));
                    Check(o.SungColor == "#FF88AD" && preferences.Editor.Hex.Text == o.SungColor &&
                        ActiveText?.Accent == Color.FromRgb(255, 136, 173), "swatch");
                    Click(controls.OfType<Button>().Single(c => Label(c) == "选取颜色 #FFFFFF"));
                }
                else
                {
                    var snap = controls.OfType<CheckBox>().Single(c => Equals(c.Content, "靠近屏幕边缘时自动吸附"));
                    var mirror = controls.OfType<CheckBox>().Single(c => Equals(c.Content, "全屏时临时将歌词移到另一块屏幕"));
                    Check(!o.AlternateScreenOnFullscreen, "must opt in before moving lyrics");
                    mirror.IsChecked = true;
                    mirror.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    Check(o.AlternateScreenOnFullscreen &&
                        System.Text.Json.JsonSerializer.Deserialize<DesktopLyricsOptions>(
                            System.Text.Json.JsonSerializer.Serialize(o))!.AlternateScreenOnFullscreen, "alternate monitor preference");
                    mirror.IsChecked = false;
                    mirror.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    Check(!o.AlternateScreenOnFullscreen, "disable alternate monitor");
                    bool original = o.Snap;
                    snap.IsChecked = !original;
                    snap.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    Check(o.Snap != original, "snap switch");
                    snap.IsChecked = original;
                    snap.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                }
                Check(updates > before, $"no change callback: {page.Name}");
            }
        }
        // Lock last: applying the preference also dismisses its own editor.
        var locked = Find<CheckBox>(preferences.Editor.VisibilityPage).Single(c =>
            c.Content is string label && label.StartsWith("锁定", StringComparison.Ordinal));
        int beforeLock = updates;
        locked.IsChecked = true;
        locked.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Check(updates > beforeLock && o.Locked && !preferences.IsVisible, "lock switch and editor dismissal");
        CheckPointer(true, "preferences lock");
        SetLocked(false);
        SetClickThrough(true);
        SetLocked(true);
        SetLocked(false);
        CheckPointer(true, "unlock with independent click-through preference");
        SetClickThrough(false);
        CheckPointer(false, "interactive again");
        OptionsChanged -= Changed;
        Console.WriteLine("PASS 5 desktop preference pages, callbacks, async font loading, narrow layout and scrolling");
        Width = 310;
        EmitConfigChanged();
        Pump(70);
        ShowToolbar(true);
        Pump(70);
        Check(ControlBar.Child.RenderSize.Width <= Width && TypeTools.Visibility == Visibility.Collapsed, "compact mode");
        ShowToolbar(false);
        foreach (string overflow in new[] { "Smart", "Follow", "Scroll", "Shrink" })
        {
            o.LongLine = overflow;
            UpdateActiveLine(7, lines[7]);
            SyncPosition(TimeSpan.FromSeconds(28), true, true);
            Pump(48);
            double start = ActiveText!.Origin.X;
            SyncPosition(TimeSpan.FromSeconds(31.92), false);
            Check(VisibleRows == 1 && ActiveText.Parts.Select(p => p.Run.BaselineOrigin.Y).Distinct().Count() == 1,
                "long line wrapped");
            if (overflow == "Shrink" || !SystemParameters.ClientAreaAnimation)
                Check(ActiveText.LineScale < .5 && !ActiveText.NeedsAnimation, "shrink");
            else Check(start - ActiveText.Origin.X > 100, "horizontal follow");
        }
        UpdateActiveLine(8, lines[8]);
        CheckStillRow();
        Pump(30);
        Check(!ActiveText!.Text.Contains('\n'), "embedded break");
        Console.WriteLine("PASS single row, word clock, compact controls, saved sweep modes, 4 long-line strategies");
        var savedEffects = (o.LongLine, o.Hdr, o.Sweep);
        o.LongLine = "Scroll";
        o.Hdr = true;
        o.Sweep = "Real";
        if (HdrDisplay.Read(new WindowInteropHelper(this).Handle).HasRoom && o.HdrStrength > 0)
        {
            UpdateActiveLine(6, lines[6]);
            SyncPosition(TimeSpan.FromSeconds(25.4), true, true);
            for (int i = 0; i < 40 && !HasDesktopHdr; i++) Pump(40);
            Check(HasDesktopHdr, "Missing desktop lyric HDR on a compatible screen");
            Console.WriteLine("PASS desktop HDR on current display before entering static game mode");
        }
        SelectLayout("Game");
        // Use the test host as a stand-in target, never a user's foreground window.
        var game = new WindowInteropHelper(Application.Current.MainWindow!).Handle;
        Check(game != IntPtr.Zero && game != new WindowInteropHelper(this).Handle, "missing test game target");
        Check(OverlayOrigin((-1920, -80, 1920, 1040), 800, 70) == (-1360, 854), "left-hand monitor");
        Check(OverlayOrigin((3840, 0, 800, 600), 950, 700) == (3840, 0), "narrow monitor");
        RememberBounds();
        var normal = new Rect(Left, Top, Width, Height);
        var config = (Current.Left, Current.Top, Current.Width, Current.Height);
        var lyricsHandle = new WindowInteropHelper(this).Handle;
        MoveOverlayToArea(lyricsHandle, AppSettingsService.GetMonitorHandleForWindow(game), (0, 0, 1024, 600));
        Check(_beforeFullscreen != null && (Math.Abs(Left - normal.Left) > 1 || Math.Abs(Top - normal.Top) > 1),
            "temporary placement unchanged");
        RememberBounds();
        Check(config == (Current.Left, Current.Top, Current.Width, Current.Height), "temporary placement persisted");
        SetGameOverlay(IntPtr.Zero, false, false);
        Check(_beforeFullscreen == null && Math.Abs(Left - normal.Left) < 1 && Math.Abs(Top - normal.Top) < 1,
            "temporary placement not restored");
        Console.WriteLine("PASS synthetic alternate placement, temporary position ignored and restored");
        foreach (string layout in new[] { "Single", "Game" })
        {
            SelectLayout(layout);
            Pump(60);
            RememberBounds();
            var profile = (Current.Left, Current.Top, Current.Width, Current.Height);
            for (int attempt = 0; attempt < 2; ++attempt)
            {
                // Simulate a resolution change without changing the real display mode.
                int below = (int)((SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight) * 4 + 5000);
                Check(SetWindowPos(lyricsHandle, IntPtr.Zero, 10, below, 0, 0, TemporaryMove), "move test lyrics");
                Pump(40);
                Check(AppSettingsService.TryGetMonitorWorkAreaPixels(lyricsHandle, out var leftPx, out var y,
                    out var width, out var height), "test work area");
                Check(PointToScreen(default).Y > y + height, "test window did not leave display");
                SetGameOverlay(game, false, false);
                Pump(55);
                var startPx = PointToScreen(default);
                var endPx = PointToScreen(new Point(ActualWidth, ActualHeight));
                Check(startPx.X >= leftPx - 2 && startPx.Y >= y - 2 && endPx.X <= leftPx + width + 2 &&
                    endPx.Y <= y + height + 2, $"game lyrics stranded outside work area ({layout}, {attempt})");
                RememberBounds();
                Check(profile == (Current.Left, Current.Top, Current.Width, Current.Height), "rescue changed profile");
                SetGameOverlay(game, false, false);
                Pump(36);
                Check((PointToScreen(default) - startPx).Length <= 1, "rescue moved a healthy overlay");
            }
            SetGameOverlay(IntPtr.Zero, false, false);
            Pump(40);
            Check(_beforeFullscreen == null, "rescue snapshot survived exit");
        }
        Console.WriteLine("PASS off-screen recovery on entry and same HWND, profile and stable position");
        SetLocked(true);
        SetGameOverlay(game, false, false);
        SetLocked(false);
        SetClickThrough(false);
        CheckPointer(true, "unlock during fullscreen");
        var nativeStyle = GetWindowLongPtr(lyricsHandle, GWL_EXSTYLE).ToInt64();
        SetWindowLongPtr(lyricsHandle, GWL_EXSTYLE, new IntPtr(nativeStyle & ~WS_EX_TRANSPARENT));
        Check((GetWindowLongPtr(lyricsHandle, GWL_EXSTYLE).ToInt64() & WS_EX_TRANSPARENT) == 0, "style not removed");
        SetGameOverlay(game, false, false);
        CheckPointer(true, "same foreground lost native click-through");
        Check(Topmost, "unlock dropped game pin");
        SetGameOverlay(IntPtr.Zero, false, false);
        CheckPointer(false, "game exited after unlock");
        SetGameOverlay(game, false, false);
        SetLocked(true);
        SetGameOverlay(IntPtr.Zero, false, false);
        Check(!Topmost && o.Locked, "game exit lost lock or kept forced pin");
        CheckPointer(true, "game exited before unlock");
        SetLocked(false);
        CheckPointer(false, "unlock after fullscreen");
        Console.WriteLine("PASS native lock, popup suppression, click-through preferences and game overlap");
        UpdateActiveLine(6, lines[6]);
        SyncPosition(TimeSpan.FromSeconds(24.2), true);
        Pump(60);
        CheckStillRow();
        Check(VisibleRows == 1 && !IsRendering && !HasDesktopHdr &&
            ActiveText is { NeedsAnimation: false } && !SweepBtn.IsVisible, "game mode ran a word clock");
        UpdateActiveLine(7, lines[7]);
        SyncPosition(TimeSpan.FromSeconds(28), true);
        Pump(50);
        CheckStillRow();
        var x = ActiveText!.Origin.X;
        SyncPosition(TimeSpan.FromSeconds(31.8), true);
        Check(!IsRendering && !ActiveText.NeedsAnimation && ActiveText.LineScale < 1 &&
            x == ActiveText.Origin.X && o.LongLine == "Scroll" && o.Hdr && o.Sweep == "Real",
            "game mode moved a long line or overwrote preferences");
        Console.WriteLine("PASS game static: no transitions, scrolling, word clock or HDR surface; preferences retained");
        (o.LongLine, o.Hdr, o.Sweep) = savedEffects;
        SelectLayout("Double");
        UpdateActiveLine(5, lines[5]);
        UpdateActiveLine(6, lines[6]);
        if (SystemParameters.ClientAreaAnimation && !o.ReducedMotion)
            Check(_animateUntil > 0 && _rows[0].Motion.HasAnimatedProperties, "double layout lost row animation");
        Pump(40);
        Check(VisibleRows == 2 && ActiveText == _rows[0].Text && _rows[1].Text.Text == lines[7].Text, "stack");
        SelectLayout("Alternate");
        Check(o.Alignment == "Alternate", "stagger alignment");
        UpdateActiveLine(7, lines[7]);
        Check(ActiveText == _rows[1].Text && _rows[0].Text.Text == "东边 的灯", "odd line");
        SelectLayout("Classic");
        o.Translation = "All";
        Click(DeskTranslateBtn);
        Check(o.Translation == "Original", "translation hidden");
        Click(DeskTranslateBtn);
        Check(o.Translation == "All", "restore translation and romanization");
        UpdateActiveLine(6, lines[6]);
        Check(_rows[0].Translation.IsVisible && _rows[0].Phonetic.IsVisible, "auxiliary rows");
        UpdateActiveLine(7, lines[7]);
        Check(!_rows[0].Translation.IsVisible && !_rows[0].Phonetic.IsVisible, "stale translation");
        SelectLayout("Immersive");
        foreach (int count in new[] { 3, 5, 7, 0 })
        {
            o.LineCount = count;
            UpdateActiveLine(6, lines[6]);
            Check(count == 0 ? VisibleRows is 3 or 5 or 7 : VisibleRows == count, "immersive count");
        }
        for (int i = 0; i < 100; ++i) SelectLayout(Layouts.Keys.ElementAt(i % Layouts.Count));
        SelectLayout("Single");
        Pump(50);
        Check(Width == 310 && VisibleRows == 1 && _rows.Count <= 7, "layout memory / row reuse");
        for (int i = 0; i < 30; ++i)
        {
            SetLyricsList([], new TrackItem { Name = $"测试 {i}" });
            Check(ActiveText == null && _rows[0].Text.Text == $"测试 {i}", "stale track");
            SetLyricsList(lines, null);
            UpdateActiveLine(6, lines[6]);
            SyncPosition(TimeSpan.FromSeconds(25), true);
        }
        Hide();
        Check(!IsRendering && !IsEditing, "hidden window still ticking");
        Close();
        Console.WriteLine("PASS migration, preferences, 6 layouts, 100 layout switches, 30 rapid track resets, hidden idle");
    }
}
