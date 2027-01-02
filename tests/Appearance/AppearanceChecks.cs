using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CloudLitePlayer.Services;
using CloudLitePlayer.Models;

namespace CloudLitePlayer;

internal static class AppearanceChecks
{
    private sealed class TestApp : App { protected override void OnStartup(StartupEventArgs e) { } }
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            var dir = AppPaths.DataDirectory;
            if (!args.Contains("--data-dir") || Directory.Exists(dir)) throw new InvalidOperationException("Use a new --data-dir");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir,"settings.json"),"""{"ThemePreset":"Carbon","GlassIntensity":"High","GlassQualityUserCustomized":true,"LyricsBackgroundStyle":"DominantBlur","AutoCheckUpdates":false}""");
            var app = new TestApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
            if (DisplayRenderGuard.NeedsFallback([(0x11u, false)]) != true ||
                DisplayRenderGuard.NeedsFallback([(0x11u, true)]) != false ||
                DisplayRenderGuard.NeedsFallback([(0x11u, false), (1u, true)]) != false ||
                DisplayRenderGuard.NeedsFallback([(1u, false)]) != false ||
                DisplayRenderGuard.NeedsFallback([(0x11u, null)]) != null ||
                DisplayRenderGuard.NeedsFallback([]) != null)
                throw new InvalidOperationException("Incorrect fallback on mixed, missing or unverified display");
            var w = new MainWindow();
            // TestAppearance places the HWND at (-15000, -15000). An occluded
            // WPF window can skip entire transitions, including scroll inertia.
            // Keep it painting. These are state assertions, not FPS benchmarks.
            var pulse = new DispatcherTimer(DispatcherPriority.Background)
                { Interval = TimeSpan.FromMilliseconds(12) };
            pulse.Tick += (_, _) => w.InvalidateVisual();
            pulse.Start();
            try { w.TestAppearance(dir); }
            finally { pulse.Stop(); }
            Console.WriteLine("PASS all appearance tests");
            return 0;
        }
        catch(Exception e) { Console.WriteLine(e.ToString()); return 1; }
    }
}

public partial class MainWindow
{
    // Skip production tray, hotkey and SMTC registration in the isolated test host.
    protected override void OnSourceInitialized(EventArgs e)
    {
        // Match the real window's initial DPI setup without registering OS hooks.
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        ApplyTextDpi(dpi);
        ApplyAntiBandingDither(dpi);
    }
    private static void AssertLook(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
    }

    private void CheckPreferenceCache(bool fast, bool skin = false)
    {
        bool enabled = fast && (RenderCapability.Tier >> 16) >= 2 && !SystemParameters.IsRemoteSession &&
            RenderOptions.ProcessRenderMode != System.Windows.Interop.RenderMode.SoftwareOnly;
        AssertLook((_preferenceCache != null) == enabled, "foreground cache policy");
        AssertLook(MainViewportLayer.CacheMode == _preferenceCache && SidebarClipHost.CacheMode == _preferenceCache &&
            SkinPreview.CacheMode == (skin ? _preferenceCache : null), "preference cache ownership");
        AssertLook(PlayerPillLiveRefractHost.CacheMode == null && SettingsContent.CacheMode == null &&
            ShellAmbientHost.CacheMode == null, "moving glass or scrolling viewport was flattened");
    }

    private void CheckPanelScroll(ScrollViewer viewer,Action<int> pump)
    {
        AssertLook(viewer.Content is Helpers.PanningScrollPresenter && viewer.ScrollableHeight>30, viewer.Name+" pan");
        var timings = new List<double>();
        var clock=Stopwatch.StartNew();
        double last=0;
        TimeSpan? previous=null;
        double y=0;
        void Measure(object? sender, EventArgs args)
        {
            var frame=((RenderingEventArgs)args).RenderingTime;
            if(previous==frame) return;
            previous=frame;
            var offset=((Helpers.PanningScrollPresenter)viewer.Content).VerticalOffset;
            if(Math.Abs(y-offset)<.00001) return;
            y=offset;
            var now=clock.Elapsed.TotalMilliseconds;
            if(last>0) timings.Add(now-last);
            last=now;
        }
        CompositionTarget.Rendering+=Measure;
        try
        {
            foreach(int delta in new[]{-60,-60,-60,60})
            {
                var e=new MouseWheelEventArgs(Mouse.PrimaryDevice,Environment.TickCount,delta) { RoutedEvent=Mouse.PreviewMouseWheelEvent };
                ((UIElement)viewer.Content).RaiseEvent(e);
                AssertLook(e.Handled,viewer.Name+" wheel not routed");
                pump(85);
            }
            pump(310);
        }
        finally { CompositionTarget.Rendering-=Measure; }
        AssertLook(viewer.VerticalOffset>0 && !_globalSmoothScrolls.ContainsKey(viewer), "wheel "+viewer.Name);
        timings.Sort();
        if(timings.Count>0) Console.WriteLine($"scroll {viewer.Name} frames={timings.Count} p95={timings[(int)(.95*timings.Count)]:F1} max={timings[^1]:F1}");
        var page=(Helpers.PanningScrollPresenter)viewer.Content;
        AssertLook(Math.Abs(page.VerticalOffset-viewer.VerticalOffset)<.01,"wheel offset stale");
        AddWheelScroll(viewer,100,false);
        var beforeWheel = viewer.VerticalOffset;
        pump(78);
        AssertLook(viewer.VerticalOffset > beforeWheel && viewer.VerticalOffset < beforeWheel + 100,
            "scroll thumb follows moving content " + viewer.Name);
        CancelWheelScroll(viewer);
        pump(65);
        AssertLook(Math.Abs(page.VerticalOffset-viewer.VerticalOffset)<.01,"interrupted wheel offset");
        var bar=(ScrollBar)viewer.Template.FindName("PART_VerticalScrollBar",viewer);
        AssertLook(bar != null && Math.Abs(bar.Value-page.VerticalOffset)<.01,"thumb lost offset");
        ScrollBar.ScrollToVerticalOffsetCommand.Execute(22d,bar!);
        pump(75);
        AssertLook(Math.Abs(page.VerticalOffset-22)<1 && Math.Abs(viewer.VerticalOffset-page.VerticalOffset)<.01,"drag");
        viewer.ScrollToTop();
        pump(50);
    }

    private void CheckAccountIsolation()
    {
        var source = _settings.ActiveSource;
        var page = _activeViewKey;
        var nav = _currentNavAction;
        var history = _navHistory.Reverse().ToArray();
        try
        {
            _settings.ActiveSource = MusicSource.QQ;
            _activeViewKey = "qq_daily_recommend";
            var song = new TrackItem { Source = MusicSource.QQ, Id = -90, Name = "测试" };
            _dailyPreviewTracks = [song];
            DailyPreview1.Text = DailyPreview2.Text = DailyPreview3.Text = song.Name;
            _navHistory.Push(new NavigationEntry(OpenQQDailyRecommendAsync));
            _playlistMemoryCache["pl_-1"] = [song];
            AssertLook(GetCachedTracksAsync("pl_-1") is { IsCompletedSuccessfully: true, Result: null },
                "unscoped liked cache must not be used without an owner");
            _qqLikedExternalIds.Add("test-previous-like");
            int qqRevision = _playbackRevisions.Get(MusicSource.QQ);
            int neteaseRevision = _playbackRevisions.Get(MusicSource.Netease);
            InvalidateQqAccountState("test-previous-account");
            AssertLook(_playbackRevisions.Get(MusicSource.QQ) != qqRevision &&
                _playbackRevisions.Get(MusicSource.Netease) == neteaseRevision &&
                !_qqLikedExternalIds.Contains("test-previous-like") && ViewSubtitleText.Text.Contains("已切换"),
                "QQ account replacement must invalidate only QQ playback and clear old likes");
            AssertLook(_dailyPreviewTracks.Count == 0 && _navHistory.Count == 0 && !BackNavBtn.IsEnabled &&
                _currentNavAction == null && _playlistMemoryCache.Count == 0 &&
                string.IsNullOrEmpty(DailyPreview1.Text + DailyPreview2.Text + DailyPreview3.Text),
                "previous account daily and navigation state");
        }
        finally
        {
            _settings.ActiveSource = source;
            _activeViewKey = page;
            _currentNavAction = nav;
            _navHistory.Clear();
            foreach (var action in history) _navHistory.Push(action);
            UpdateBackButtonState();
        }
    }

    private void CheckAccountCaption()
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var fields = new[] { "_nickname", "_isVip", "_vipLabel" }.Select(name => _qq.GetType().GetField(name, flags)!).ToArray();
        var values = fields.Select(f => f.GetValue(_qq)).ToArray();
        var state = _qq.GetType().GetProperty("NeedsLogin", flags)!;
        bool expired = _qq.NeedsLogin;
        var source = _settings.ActiveSource;
        try
        {
            _settings.ActiveSource = MusicSource.QQ;
            fields[0].SetValue(_qq, "测试用户");
            fields[1].SetValue(_qq, true);
            fields[2].SetValue(_qq, "年费超级会员");
            state.SetValue(_qq, false);
            RenderQQUserHeader(true);
            UpdateLayout();
            AssertLook(UserNameText.Text == "测试用户" && UserSubText.Text == "年费超级会员" &&
                LogoutBtn.Visibility == Visibility.Visible, "QQ VIP caption");
            fields[1].SetValue(_qq, false);
            RenderQQUserHeader(true);
            AssertLook(UserSubText.Text == "QQ 音乐", "QQ ordinary account caption");
            state.SetValue(_qq, true);
            RenderQQUserHeader(true);
            AssertLook(UserSubText.Text.Contains("失效") && UserSubText.Text.Contains("扫码"), "account expiration hidden");
            RenderQQUserHeader(false);
            AssertLook(UserSubText.Text.Contains("扫码登录") && LogoutBtn.Visibility == Visibility.Collapsed, "signed-out caption");
            _settings.ActiveSource = MusicSource.Netease;
            var profile = new UserProfile { UserId=20, Nickname="测试账号", VipType=1 };
            RenderUserHeader(profile);
            AssertLook(UserSubText.Text == "黑胶 VIP", "Netease VIP caption");
            profile.VipType=0;
            RenderUserHeader(profile);
            AssertLook(UserSubText.Text == "网易云音乐", "Netease ordinary account caption");
        }
        finally
        {
            for (int i=0; i<fields.Length; ++i) fields[i].SetValue(_qq, values[i]);
            state.SetValue(_qq, expired);
            _settings.ActiveSource = source;
            if (source == MusicSource.QQ) RenderQQUserHeader(_qq.HasCookie);
            else RenderUserHeader(_api.CurrentUser);
        }
        Console.WriteLine("PASS concise QQ and Netease user captions, sign-in prompts and expired session");
    }

    private void CheckSidebarChoices(Action<int> pump, Action<string> shot)
    {
        var source = _settings.ActiveSource;
        var view = _activeViewKey;
        var collapsed = _isSidebarCollapsed;
        var choices = SidebarChoices.Children.Cast<CheckBox>().ToArray();
        CheckBox Choice(Button button) => choices.Single(box => box.Tag == button);
        void Toggle(CheckBox box)
        {
            box.IsChecked = !box.IsChecked;
            box.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, box));
        }
        void Reset() => ResetSidebarChoices.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, ResetSidebarChoices));
        void CheckSaved()
        {
            var timer = Stopwatch.StartNew();
            do
            {
                pump(20);
                if (_settings.HiddenSidebarItems.SetEquals(AppSettingsService.Load().HiddenSidebarItems)) return;
            } while (timer.ElapsedMilliseconds < 3000);
            throw new InvalidOperationException("sidebar choices not saved");
        }
        _settings.ActiveSource = MusicSource.QQ;
        _activeViewKey = "discover";
        UpdateNavIndicators();
        pump(60);
        var qq = choices.Where(c => c.Visibility == Visibility.Visible).ToArray();
        AssertLook(qq.Length == 7 && qq.All(c => c.IsChecked == true) &&
            !NavCloudDiskBtn.IsVisible && !ResetSidebarChoices.IsEnabled, "QQ defaults");
        SettingsScroll.ScrollToVerticalOffset(SettingsScroll.VerticalOffset + SidebarChoices.TranslatePoint(new Point(), SettingsScroll).Y - 80);
        pump(80);
        shot("sidebar-choices");
        var daily = NavDailyBtn.TranslatePoint(new Point(), SidebarContent).Y;
        Toggle(Choice(NavDiscoverBtn));
        CheckSaved();
        AssertLook(!NavDiscoverBtn.IsVisible && _activeViewKey == "discover" && !SidebarLens.IsVisible &&
            Math.Abs(daily - NavDailyBtn.TranslatePoint(new Point(), SidebarContent).Y - 40) < 1, "hidden current row left a gap or stale highlight");
        SetSidebarCollapsed(true, animate:false);
        foreach (var box in qq.Where(b => b.IsChecked == true)) Toggle(box);
        pump(45);
        AssertLook(!SidebarNavigation.IsVisible && SidebarChoices.IsVisible && ResetSidebarChoices.IsEnabled, "all hidden recovery");
        _settings.ActiveSource = MusicSource.Netease;
        UpdateNavIndicators();
        pump(45);
        AssertLook(NavCloudDiskBtn.IsVisible && Choice(NavCloudDiskBtn).IsVisible && !NavLocalMusicBtn.IsVisible, "platform-specific entry");
        Toggle(Choice(NavCloudDiskBtn));
        CheckSaved();
        _settings.ActiveSource = MusicSource.QQ;
        UpdateNavIndicators();
        Reset();
        CheckSaved();
        AssertLook(qq.All(b => b.IsChecked == true && ((Button)b.Tag).IsVisible) && !NavCloudDiskBtn.IsVisible &&
            !_settings.HiddenSidebarItems.Contains(NavDiscoverBtn.Name) && SidebarLens.IsVisible,
            "restore QQ sidebar");
        _settings.ActiveSource = MusicSource.Netease;
        UpdateNavIndicators();
        AssertLook(!NavCloudDiskBtn.IsVisible, "reset changed unavailable item");
        Reset();
        CheckSaved();
        AssertLook(NavCloudDiskBtn.IsVisible && _settings.HiddenSidebarItems.Count == 0, "cloud restore");
        _settings.ActiveSource = source;
        _activeViewKey = view;
        SetSidebarCollapsed(collapsed, animate:false);
        UpdateNavIndicators();
        SettingsScroll.ScrollToTop();
        pump(60);
        Console.WriteLine("PASS sidebar choices, hidden highlight, collapsed mode, all off, restore, persistence, QQ and Netease");
    }

    private static bool IsFlatIcon(Drawing art) => art switch
    {
        DrawingGroup group => group.Opacity == 1 && group.OpacityMask == null &&
            group.Children.Count != 0 && group.Children.All(IsFlatIcon),
        GeometryDrawing shape => (shape.Brush == null || shape.Brush is SolidColorBrush { Color.A: 255, Opacity: 1 }) &&
            (shape.Pen == null || shape.Pen.Brush is SolidColorBrush { Color.A: 255, Opacity: 1 }),
        _ => false
    };

    private static void CheckQualityIcon(ContentControl mark, string expected)
    {
        mark.ApplyTemplate();
        var element = (FrameworkElement)mark.Template.FindName("QualityArtwork", mark);
        AssertLook(Equals(mark.Content, expected) && mark.Width == 36 && mark.Height == 26 &&
            element is { Width: 26, Height: 26, Effect: null }, $"unstable {expected} icon on {mark.Name}");

        bool master = mark.Tag == null && expected is ("母带" or "Hi-Res");
        double glyphSize = mark.Name == "BigQualityMark" ? (master ? 18 : 23.4) : 26;
        var display = mark.RenderTransform.TransformBounds(new Rect(0, 0, element.Width, element.Height));
        AssertLook(Math.Abs(display.Width - glyphSize) < .01 && Math.Abs(display.Height - glyphSize) < .01,
            $"wrong rendered size on {mark.Name}: {expected}");
        if (master)
        {
            var icon = (DrawingImage)mark.FindResource(expected == "母带" ? "QualityVinyl" : "QualityHiRes");
            AssertLook(element is Image { Stretch: Stretch.Uniform } image && image.Source == icon &&
                icon.Drawing.Bounds == new Rect(0, 0, 26, 26) && IsFlatIcon(icon.Drawing), "stale or clipped master");
            var layers = ((DrawingGroup)icon.Drawing).Children;
            if (expected == "母带")
                AssertLook(layers[0] is GeometryDrawing { Geometry: EllipseGeometry rim } &&
                    rim.Center == new Point(13, 13) && rim.RadiusX == rim.RadiusY &&
                    layers[^1] is GeometryDrawing { Geometry: EllipseGeometry spindle } &&
                    spindle.Center == rim.Center && spindle.RadiusX < 2, "misaligned vinyl");
            else
                AssertLook(layers[1] is GeometryDrawing top && top.Geometry.FillContains(new Point(3.4, 5)) &&
                    !top.Geometry.FillContains(new Point(14.5, 5.8)) &&
                    layers[2] is GeometryDrawing bottom && !bottom.Geometry.FillContains(new Point(13, 13)) &&
                    bottom.Geometry.FillContains(new Point(3, 13)) && bottom.Geometry.FillContains(new Point(21.45, 19.6)) &&
                    !bottom.Geometry.FillContains(new Point(19.5, 19.6)), "Hi-Res counters clipped");
            return;
        }

        var (fillKey, lineKey) = expected switch
        {
            "标准" => ("StandardShape", null), "较高" => ("HigherShape", null),
            "HQ" or "SQ" or "HR" => (expected, "Wave"),
            "臻品" => ("PremiumShape", null), "全景" => ("PanoramaShape", "PanoramaLine"), "臻音" => (null, "SpatialLine"),
            "环绕" => ("SkyShape", "SkyLine"), "臻音全景" => ("StageShape", "StageLine"),
            "原音" => (null, "OriginalLine"), "音质" or "母带" or "Hi-Res" => ("AdjustShape", "AdjustLine"),
            _ => throw new InvalidOperationException("Missing artwork for " + expected)
        };
        Geometry? Shape(string? suffix) => suffix == null ? null : (Geometry)mark.FindResource("Quality" + suffix);
        var solid = (System.Windows.Shapes.Path)mark.Template.FindName("Silhouette", mark);
        var line = (System.Windows.Shapes.Path)mark.Template.FindName("Line", mark);
        AssertLook(element is Canvas { Background: null, Children.Count: 2 } &&
            solid.Fill == mark.Foreground && line.Stroke == mark.Foreground &&
            solid.Data == Shape(fillKey) && line.Data == Shape(lineKey), "background, stale path or wrong ink on " + expected);
        if (lineKey != "Wave")
        {
            AssertLook(solid.RenderTransform.Value.IsIdentity, "stale letter placement on " + expected);
            return;
        }

        var glyph = (GeometryGroup)solid.Data;
        var box = solid.RenderTransform.TransformBounds(glyph.Bounds);
        AssertLook(Math.Abs(box.Left + box.Right - 26) < .65 && box.Top > 2 && box.Bottom < line.Data.Bounds.Top - 1,
            "letters and wave collide on " + expected);
        if (expected == "HR")
            AssertLook(glyph.Children[0] == mark.FindResource("QualityH") && glyph.FillContains(new Point(11, 4)) &&
                !glyph.FillContains(new Point(14, 4)) && glyph.FillContains(new Point(17.5, 9.5)), "broken HR glyph");
        else
            AssertLook(glyph.Children[1] == mark.FindResource("QualityQ") &&
                !glyph.FillContains(new Point(14.5, 5.5)) && glyph.FillContains(new Point(18, 9)) &&
                glyph.FillContains(new Point(1, 1.5)) == (expected == "HQ"), "broken letter or Q tail on " + expected);
    }

    private void CheckQualityOptions(MusicSource platform)
    {
        CheckQualityIcon(OptMarkExHigh, "HQ");
        CheckQualityIcon(OptMarkLossless, "SQ");
        bool qq = platform == MusicSource.QQ;
        AssertLook(QualOptPremium.Visibility == (qq ? Visibility.Visible : Visibility.Collapsed),
            "stereo row must only be available on QQ");
        if (qq)
        {
            AssertLook(QualTitleMaster.Text == "臻品母带" && QualTitlePremium.Text == "臻品音质",
                "separate QQ choices");
            CheckQualityIcon(OptMarkPremium, "臻品");
        }
        CheckQualityIcon(OptMarkStandard, "标准");
        CheckQualityIcon(OptMarkSpatial, qq ? "全景" : "臻音");
        if (!qq)
        {
            CheckQualityIcon(OptMarkHigher, "较高");
            CheckQualityIcon(OptMarkSky, "环绕");
            CheckQualityIcon(OptMarkDolby, "臻音全景");
        }
        AssertLook(QualOptHiRes.Visibility == Visibility.Collapsed,
            "offered HR for a QQ song or an unrelated platform");
        CheckQualityIcon(OptMarkMaster, qq ? "Hi-Res" : "母带");
        AssertLook(qq || QualTitleMaster.Text == "超清母带", "wrong master name");
    }

    private void CheckNeteaseGrades(Action<Button> click, Action<int> pump)
    {
        var preference = _settings.Quality;
        var track = new TrackItem { Id = 401, Source = MusicSource.Netease, Name = "独立文件",
            ReportedTiers = (1 << (int)AudioQuality.HiRes) | (1 << (int)AudioQuality.Lossless),
            HiResSampleRate = 88200 };
        var standard = new TrackItem { Id = 402, Source = MusicSource.Netease, Name = "无独立文件",
            ReportedTiers = 1 << (int)AudioQuality.Lossless };
        _settings.Quality = AudioQuality.Master;
        _player.SetQueueAndSelect([track, standard], track);
        _actualQualityTrackId = track.Id;
        _actualQualitySource = _playingSource = MusicSource.Netease;
        _actualTrackQuality = null;
        UpdateQualityBadgeTexts();
        AssertLook(MiniQualityMark.Tag != null && BigQualityMark.Tag != null, "unconfirmed vinyl");
        CheckQualityIcon(MiniQualityMark, "母带");
        _actualTrackQuality = AudioQuality.Master;
        UpdateQualityBadgeTexts();
        click(MiniQualityBadge);
        pump(340);
        AssertLook(QualOptHiRes.IsVisible && QualTitleMaster.Text == "超清母带" &&
            QualBadgeTextMaster.Text == "当前播放" && QualSubHiRes.Text.Contains("88.2") &&
            OptMarkHiRes.ActualHeight == OptMarkMaster.ActualHeight, "Netease HR metadata or master");
        CheckQualityIcon(OptMarkHiRes, "HR");
        CheckQualityIcon(OptMarkMaster, "母带");
        CheckQualityIcon(MiniQualityMark, "母带");
        CheckQualityIcon(BigQualityMark, "母带");
        _playingSource = MusicSource.QQ;
        UpdateQualityBadgeTexts();
        CheckQualityIcon(MiniQualityMark, "Hi-Res");
        CheckQualityIcon(BigQualityMark, "Hi-Res");
        _playingSource = MusicSource.Netease;
        _actualTrackQuality = AudioQuality.HiRes;
        UpdateQualityBadgeTexts();
        CheckQualityIcon(MiniQualityMark, "HR");
        CheckQualityIcon(BigQualityMark, "HR");
        AssertLook(QualBadgeTextHiRes.Text == "当前播放" && CheckMaster.IsVisible &&
            !CheckHiRes.IsVisible, "preferred master and actual HR");
        CloseQualityMenu();
        pump(215);
        _settings.Quality = AudioQuality.HiRes;
        _player.SetQueueAndSelect([standard, track], standard);
        UpdateQualityBadgeTexts();
        click(MiniQualityBadge);
        pump(330);
        AssertLook(!QualOptHiRes.IsVisible && !CheckHiRes.IsVisible && !CanOfferHiRes(MusicSource.Netease),
            "previous song's HR leaked after switching");
        CheckQualityIcon(MiniQualityMark, "音质");
        _actualQualityTrackId = standard.Id;
        _actualTrackQuality = AudioQuality.ExHigh;
        UpdateQualityBadgeTexts();
        CheckQualityIcon(MiniQualityMark, "HQ");
        AssertLook(!QualOptHiRes.IsVisible && QualBadgeTextExHigh.Text == "当前播放", "fallback created HR");
        _actualTrackQuality = AudioQuality.HiRes;
        UpdateQualityBadgeTexts();
        pump(45);
        AssertLook(QualOptHiRes.IsVisible && CheckHiRes.IsVisible &&
            !QualSubHiRes.Text.Contains("88.2"), "confirmed HR unavailable or stale rate");
        CheckQualityIcon(MiniQualityMark, "HR");
        CloseQualityMenu();
        pump(210);
        foreach (var (tier, name) in new[]
        {
            (AudioQuality.Standard, "标准"), (AudioQuality.Higher, "较高"),
            (AudioQuality.ExHigh, "HQ"), (AudioQuality.Lossless, "SQ"),
            (AudioQuality.HiRes, "HR"), (AudioQuality.Spatial, "臻音"),
            (AudioQuality.Dolby, "臻音全景"), (AudioQuality.Sky, "环绕"), (AudioQuality.Master, "母带")
        })
        {
            _actualTrackQuality = tier;
            UpdateQualityBadgeTexts();
            CheckQualityIcon(MiniQualityMark, name);
            CheckQualityIcon(BigQualityMark, name);
        }
        _settings.Quality = preference;
        _actualTrackQuality = null;
        Console.WriteLine("PASS Netease vinyl, QQ master, plain HR, distinct file, missing tier, actual fallback and switching");
    }

    private void CheckQualityHandoff(Action<int> pump)
    {
        var original = _settings.QQQuality;
        var first = new TrackItem { Id = 461, Source = MusicSource.QQ, Name = "金标" };
        var next = new TrackItem { Id = 462, Source = MusicSource.QQ, Name = "下一首" };
        var other = new TrackItem { Id = 462, Source = MusicSource.Netease, Name = "相同编号" };
        void Select(TrackItem song) => _player.SetQueueAndSelect([first, next, other], song);
        void Confirm(TrackItem song, AudioQuality quality)
        {
            _playingSource = _actualQualitySource = song.Source;
            _actualQualityTrackId = song.Id;
            _actualTrackQuality = quality;
            UpdateQualityBadgeTexts();
        }
        void Verify(string symbol)
        {
            pump(32);
            AssertLook(MiniQualityMark.Tag == null && BigQualityMark.Tag == null, "transient placeholder");
            CheckQualityIcon(MiniQualityMark, symbol);
            CheckQualityIcon(BigQualityMark, symbol);
        }

        _settings.QQQuality = AudioQuality.Master;
        Select(first);
        Confirm(first, AudioQuality.Master);
        Verify("Hi-Res");
        _settings.QQQuality = AudioQuality.Spatial;
        using (var change = _qualityChangeCts = new CancellationTokenSource())
        {
            UpdateQualityBadgeTexts();
            Verify("Hi-Res");
            foreach (var badge in new[] { MiniQualityBadge, BigQualityBadge })
            {
                string label = System.Windows.Automation.AutomationProperties.GetName(badge);
                AssertLook(label == badge.ToolTip as string && label.Contains("正在切换音质") &&
                    label.Contains("实际播放 · QQ 音乐 · 臻品母带") && !label.Contains("首选音质暂不可用"),
                    "quality switch reported a premature fallback");
            }
            change.Cancel();
            UpdateQualityBadgeTexts();
            AssertLook(!QualityStatus(first.Source).Contains("正在切换音质"), "cancelled switch still pending");
            _qualityChangeCts = null;
        }
        _settings.QQQuality = AudioQuality.Master;
        UpdateQualityBadgeTexts();
        var start = _startingTrackCts = BeginTrackWork(next);
        Select(next);
        OnTrackChanged(next);
        Verify("Hi-Res");
        OnTrackChanged(next); // selection followed by stream attachment
        Verify("Hi-Res");
        AssertLook(CurrentPlaybackQuality(next) == null && QualityStatus(next.Source).Contains("待音源确认"),
            "held artwork must not confirm the new track");
        Confirm(next, AudioQuality.Lossless);
        FinishTrackStart(start);
        Verify("SQ");

        var obsolete = _startingTrackCts = BeginTrackWork(first);
        Select(first);
        UpdateQualityBadgeTexts();
        var latest = _startingTrackCts = BeginTrackWork(other);
        Select(other);
        UpdateQualityBadgeTexts();
        FinishTrackStart(obsolete);
        Verify("SQ");
        Confirm(other, AudioQuality.Master);
        FinishTrackStart(latest);
        Verify("母带");

        var failed = _startingTrackCts = BeginTrackWork(next);
        Select(next);
        UpdateQualityBadgeTexts();
        Verify("母带");
        FinishTrackStart(failed);
        AssertLook(MiniQualityMark.Tag != null && BigQualityMark.Tag != null && !_qualityMarkDeferred,
            "failed track left stale master artwork");
        _settings.QQQuality = original;
        Console.WriteLine("PASS stable quality on select, attach, rapid switches, failure and cross-source fallback");
    }

    private void CheckMiniCredits(Action<int> pump)
    {
        var pair = new TrackItem { Name = "晴天来信", Artists = "林夏 / 许星" };
        var longSong = new TrackItem
        {
            Name = "在夏天结束之前再听一遍这首歌（特别现场录音版）",
            Artists = "春天的城市乐团 / 山海交响乐团 / A Very Long Artist Name",
            Source = MusicSource.QQ, IsImported = true
        };
        Rect Bounds(FrameworkElement element) => new(element.TranslatePoint(new Point(), NormalPlayerControls), element.RenderSize);
        void Show(TrackItem song)
        {
            SetMiniCredits(song);
            UpdateLayout();
            var title = Bounds(MiniTitleText);
            var artist = Bounds(MiniArtistText);
            AssertLook(title.Width > 0 && artist.Width > 0, "missing credits");
            if (MiniCredits.Stacked)
                AssertLook(MiniTitleText.FontWeight == FontWeights.Normal && MiniArtistText.FontWeight == FontWeights.Normal &&
                    !MiniDivider.IsVisible && title.Bottom <= artist.Top + 1 &&
                    Math.Abs(Bounds(MiniTitleGroup).Left + MiniTitleGroup.ActualWidth/2 - artist.Left - artist.Width/2) < 2,
                    "stacked title and artist should be centered, without a divider");
            else
                AssertLook(MiniTitleText.FontWeight == FontWeights.SemiBold && MiniArtistText.FontWeight == FontWeights.Normal &&
                    MiniDivider.IsVisible && MiniDivider.Text == "–" && title.Right < artist.Left &&
                    Math.Abs(title.Top + title.Height/2 - artist.Top - artist.Height/2) < 2 &&
                    Bounds(MiniCredits).Top + MiniCredits.ActualHeight/2 > Bounds(MiniCreditsSlot).Top + MiniCreditsSlot.ActualHeight/2 + 2,
                    "wide credits should share a lower baseline with a dash");
            foreach (var label in new[] { title, artist })
            {
                AssertLook(IsLyricsEntry(new Point(label.Left + 1, label.Top + label.Height/2)), "credit must open lyrics");
                foreach (var neighbor in new FrameworkElement[] { CurrentTimeText, TotalTimeText, MiniProgressTrack })
                {
                    var overlap = Rect.Intersect(label, Bounds(neighbor));
                    AssertLook(overlap.IsEmpty || overlap.Width < 1 || overlap.Height < 1, "credit covers " + neighbor.Name);
                }
            }
            AssertLook(MiniTitleText.ToolTip as string == song.Name && MiniArtistText.ToolTip is string tip &&
                tip.Contains(song.Artists), "truncated tooltips");
        }
        AssertLook(MiniTitleText.FontSize > 12.5 && MiniArtistText.FontSize > 10.5 &&
            MiniTitleText.TextTrimming == TextTrimming.CharacterEllipsis &&
            MiniArtistText.TextTrimming == TextTrimming.CharacterEllipsis, "credit fonts or trimming");
        foreach (int width in new[] { 920, 960, 1027, 1028, 1038, 1039, 1060, 1160, 1640, 920, 1160 })
        {
            Width = width;
            pump(30);
            UpdateTopBarCompactLayout();
            Show(longSong);
            AssertLook(MiniCredits.Stacked == (MiniCreditsSlot.ActualWidth < 200), "stale layout across resize");
            AssertLook(MiniImported.IsVisible && !Bounds(MiniImported).IntersectsWith(Bounds(MiniArtistText)), "source badge overlaps artist");
            double sharedTitle = MiniTitleGroup.ActualWidth, sharedArtist = MiniArtistGroup.ActualWidth;
            Show(new TrackItem { Name = "夜", Artists = longSong.Artists });
            AssertLook(MiniCredits.Stacked || MiniArtistGroup.ActualWidth > sharedArtist, "artist could not use spare width");
            Show(new TrackItem { Name = longSong.Name, Artists = "星" });
            AssertLook(MiniCredits.Stacked || MiniTitleGroup.ActualWidth > sharedTitle, "title could not use spare width");
            Show(pair);
            var people = MiniArtistText.Inlines.OfType<System.Windows.Documents.Run>().Where(x => x.Tag is ArtistRef).ToList();
            AssertLook(people.Count == 2 && people[1].Tag == pair.ArtistList[1] &&
                MiniArtistText.InputHitTest(new Point(5, MiniArtistText.ActualHeight/2)) == people[0], "artist link target");
            var times = (CurrentTimeText.Text, TotalTimeText.Text);
            CurrentTimeText.Text = "1:02:34";
            TotalTimeText.Text = "2:58:59";
            Show(longSong);
            AssertLook(CurrentTimeText.ActualWidth + 1 >= CurrentTimeText.DesiredSize.Width - CurrentTimeText.Margin.Right &&
                TotalTimeText.ActualWidth + 1 >= TotalTimeText.DesiredSize.Width - TotalTimeText.Margin.Left,
                "hour-long time labels clipped");
            (CurrentTimeText.Text, TotalTimeText.Text) = times;
        }
        Width = 1160;
        pump(40);
        SetMiniCredits(new TrackItem { Name = "无署名" });
        AssertLook(MiniArtistGroup.Visibility == Visibility.Collapsed && !MiniArtistText.Inlines.Any(), "empty artist separator");
        SetMiniCredits(null);
        AssertLook(MiniArtistGroup.IsVisible && MiniArtistText.Text == "选择歌曲开始聆听" &&
            MiniArtistText.ToolTip == null && MiniImported.DataContext == null, "stale credits");
        Console.WriteLine("PASS credit line, collaboration links, source badge, independent trimming and time bounds across nine widths and reverse resize");
    }

    private void CheckDeviceLayout(Action<int> pump, Action<Button> click, Action<string> shot)
    {
        var previous = (_deviceBook, _mixKey, _activeViewKey, Width, Height);
        try
        {
            Width = 920;
            Height = 600;
            _activeViewKey = "device_lists";
            UpdateNavIndicators();
            _deviceBook = new DeviceBook(1, []);
            RenderDevice();
            pump(250);
            AssertLook(DeviceBar.IsVisible && !DeviceSelector.IsVisible && !HeroActionRow.IsVisible && !TrackColumns.IsVisible &&
                DeviceName.Style == FindResource("PanelInput"), "empty mix actions");
            shot("device-empty");
            var empty = new DeviceList(Guid.NewGuid(), "未添加歌曲", []);
            var full = DevicePlaylistStore.Append(new DeviceList(Guid.NewGuid(), new string('歌', 38), []),
                Enumerable.Range(1, 48).Select(i => new TrackItem
                {
                    Id = i, ExternalId = $"test{i}", Source = MusicSource.QQ, Name = $"第{i}场演出",
                    Artists = $"音量乐团{i} / 黎夏 / 远方交响乐团 / 音乐学院合唱团", DurationMs = 210000
                }));
            _deviceBook = new DeviceBook(1, [empty, full]);
            RenderDevice();
            pump(160);
            AssertLook(DeviceSelector.IsVisible && DeviceSelector.Style == FindResource("PreferencePicker") &&
                DeviceSelector.SelectedIndex == 0 && !HeroActionRow.IsVisible, "empty named mix");
            SetPendingDeviceSongs([full.Songs[0].ToTrackItem(), full.Songs[0].ToTrackItem()]);
            pump(50);
            AssertLook(DeviceCancelButton.IsVisible && Equals(DeviceNewButton.Content, "新建并加入 1 首") &&
                !DeviceManageButtons.IsVisible, "pending local songs not identified");
            click(DeviceCancelButton);
            AssertLook(_addToNew.Count == 0 && !DeviceCancelButton.IsVisible, "cancel local list creation");
            SetPendingDeviceSongs([full.Songs[0].ToTrackItem()]);
            DeviceSelector.SelectedIndex = 1;
            pump(300);
            AssertLook(_addToNew.Count == 0 && DeviceManageButtons.IsVisible &&
                Equals(DeviceNewButton.Content, "新建"), "pending tracks leaked into another list");
            AssertLook(_mixKey == full.Key && Equals(DeviceSelector.ToolTip, full.Name) &&
                MultiTracks.IsVisible && TrackColumns.IsVisible && TracksListBox.Items.Count == full.Songs.Count, "mix picker and actions");

            TextBlock ArtistsAt(int index)
            {
                var row = (ListBoxItem)TracksListBox.ItemContainerGenerator.ContainerFromIndex(index);
                var host = FindDescendant<ContentPresenter>(row)!;
                var label = (TextBlock)TracksListBox.ItemTemplate.FindName("RowArtists", host);
                var track = (TrackItem)row.DataContext;
                AssertLook(label.TextTrimming == TextTrimming.CharacterEllipsis && Equals(label.ToolTip, track.Artists) &&
                    label.Text == track.Artists && label.Inlines.Count(x => x.Tag is ArtistRef) == 4, "collaborator list " + index);
                return label;
            }

            var artists = ArtistsAt(0);
            var run = artists.Inlines.FirstInline!;
            AssertLook(artists.InputHitTest(new Point(4, artists.ActualHeight/2)) == run &&
                ItemsControl.ContainerFromElement(TracksListBox, run) is ListBoxItem, "clickable artist to row");
            shot("device-long");
            var scroll = FindDescendant<ScrollViewer>(TracksListBox)!;
            var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                { RoutedEvent = Mouse.PreviewMouseWheelEvent };
            run.RaiseEvent(wheel);
            pump(390);
            AssertLook(wheel.Handled && scroll.VerticalOffset > 1, "wheel over a linked artist");
            click(MultiTracks);
            pump(180);
            click(BatchAll);
            AssertLook(BatchActive && SelectedBatch().Count == full.Songs.Count, "multi-select artist rows");
            scroll.ScrollToBottom();
            pump(240);
            ArtistsAt(full.Songs.Count - 1);
            CloseBatch();
            DeviceSelector.SelectedIndex = 0;
            pump(180);
            AssertLook(!HeroActionRow.IsVisible && TracksListBox.Items.Count == 0, "switch back to empty mix");
            Console.WriteLine("PASS device playlists, empty actions, long collaborators, wheel on artist, multi-select and recycled rows");
        }
        finally
        {
            if (BatchActive) CloseBatch();
            (_deviceBook, _mixKey, _activeViewKey, Width, Height) = previous;
            pump(180);
        }
    }

    private void CheckCompactLyrics(Action<int> pump, Action<string> shot)
    {
        var previous = (Width, Height, BigTitleText.Text);
        Rect Bounds(FrameworkElement e) => new(e.TranslatePoint(new Point(), RootGrid), e.RenderSize);
        try
        {
            Width = 920;
            Height = 600;
            BigTitleText.Text = "双行歌名与加长演唱会特别版本，致我们青春的一封长信（第二乐章）";
            pump(270);
            ToggleQualityMenu(BigQualityBadge, MusicSource.Netease);
            pump(320);
            double toolbar = Bounds(ImmersiveTopBar).Bottom;
            AssertLook(Bounds(BigCoverStage).Top >= toolbar && Bounds(ImmersiveLeftColumn).Bottom <= RootGrid.ActualHeight + 1,
                "compact lyrics cover overlaps controls");
            AssertLook(Bounds(QualityCard).Bottom < Bounds(BigQualityBadge).Top && Bounds(QualityCard).Top >= toolbar - 1 &&
                QualityScroll.ScrollableHeight > 0, "compact quality menu covers trigger or toolbar");
            shot("compact-lyrics-quality");
            QualityScroll.ScrollToBottom();
            pump(150);
            AssertLook(Bounds(QualOptStandard).Bottom <= Bounds(QualityScroll).Bottom + 1 &&
                Bounds(QualOptStandard).Top >= Bounds(QualityScroll).Top, "last quality unreachable");
            Console.WriteLine("PASS compact lyrics toolbar, wrapped title, quality anchor and scroll to last option");
        }
        finally
        {
            CloseQualityMenu();
            (Width, Height, BigTitleText.Text) = previous;
            pump(270);
        }
    }

    private void CheckPlaylistCoverSwitch(Action<int> pump)
    {
        static string Artwork(long id, byte shade)
        {
            string file = LocalArtwork.ManualPath(id);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var bmp = BitmapSource.Create(80, 80, 96, 96, PixelFormats.Gray8, null,
                Enumerable.Repeat(shade, 80 * 80).ToArray(), 80);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var output = File.Create(file);
            encoder.Save(output);
            return LocalArtwork.Register(file, id);
        }
        void Finish(Task work)
        {
            var timeout = Stopwatch.StartNew();
            while (!work.IsCompleted && timeout.ElapsedMilliseconds < 4000) pump(10);
            AssertLook(work.IsCompletedSuccessfully, "cover load did not settle");
        }

        string a = Artwork(841, 24), b = Artwork(842, 144), c = Artwork(843, 78);
        var first = _imageCache.GetImageAsync(a).GetAwaiter().GetResult();
        var second = _imageCache.GetImageAsync(b).GetAwaiter().GetResult();
        AssertLook(first != null && second != null, "cover fixtures");
        _activeViewKey = "pl_1";
        ShowTrackView("A", "", a);
        pump(300);
        var origin = HeroCoverBorder.TranslatePoint(new Point(), RootGrid);
        var playlist = new PlaylistItem {Id=2, Name="B", Source=MusicSource.QQ, IsMine=true, CoverUrl=b};
        var row = new TrackItem {Id=2, Source=MusicSource.QQ, CoverUrl=b};
        int frames = 0;
        bool steady = true;
        void Observe(object? sender, EventArgs e)
        {
            frames++;
            steady &= HeroCoverImage.Source != null && HeroCoverImage.Opacity == 1 && MainContentContainer.Opacity == 1 &&
                HeroCoverBorder.IsVisible && (HeroCoverBorder.TranslatePoint(new Point(), RootGrid) - origin).Length < .1;
        }
        CompositionTarget.Rendering += Observe;
        try
        {
            _activeViewKey = "pl_2";
            ShowTrackView("B", "", b);
            int request = _heroRequest;
            if (SystemParameters.ClientAreaAnimation && !PlaybackVisualsSuspended)
                AssertLook(HeroCoverFades.Children.Count == 1 && HeroCoverFades.Children[0] is Image old &&
                    old.Source == first && HeroCoverImage.Source == second, "crossfade must start with the old image over the new cover");
            pump(55);
            SyncQqPlaylistCoverFromTracks(playlist, [row], _activeViewKey);
            pump(235);
            SyncQqPlaylistCoverFromTracks(playlist, [row], _activeViewKey);
            pump(65);
            AssertLook(request == _heroRequest && HeroCoverFades.Children.Count == 0 && HeroCoverImage.Source == second,
                "cache or network refresh replayed the cover");
            var thumbnail = _imageCache.GetImageAsync(c, 64).GetAwaiter().GetResult();
            var loading = LoadHeroCoverAsync(c);
            int inFlight = _heroRequest;
            _ = LoadHeroCoverAsync(c);
            AssertLook(_heroRequest == inFlight, "duplicate request while loading");
            AssertLook(HeroCoverImage.Source == thumbnail || HeroCoverImage.Source == _imageCache.TryGetCached(c), "missing preview");
            Finish(loading);
            AssertLook(HeroCoverImage.Source == _imageCache.TryGetCached(c), "large image did not replace the preview");
            foreach (string key in new[] { a, b, c, b, a }) { ShowTrackView("Switch", "", key); pump(25); }
            pump(320);
            AssertLook(HeroCoverImage.Source == first && HeroCoverFades.Children.Count == 0, "stale artwork after rapid switching");
        }
        finally { CompositionTarget.Rendering -= Observe; }
        AssertLook(frames > 0 && steady, "blank, faded or displaced cover");

        string partial = Artwork(846, 70);
        var small = _imageCache.GetImageAsync(partial, 64).GetAwaiter().GetResult();
        string original = LocalArtwork.ManualPath(846);
        File.Move(original, original + ".offline");
        try
        {
            Finish(LoadHeroCoverAsync(partial));
            AssertLook(small != null && HeroCoverImage.Source == small && _heroUrl == null, "failed full image lost its thumbnail");
        }
        finally { File.Move(original + ".offline", original); }
        Finish(LoadHeroCoverAsync(partial));
        AssertLook(HeroCoverImage.Source != null && HeroCoverImage.Source != small, "full image retry kept the thumbnail");

        var pending = LoadHeroCoverAsync(Artwork(844, 17));
        ShowTrackView("No cover", "");
        Finish(pending);
        AssertLook(HeroCoverImage.Source == null && !HeroCoverBorder.IsVisible && HeroCoverFades.Children.Count == 0 &&
                   PlaylistHeaderAmbientStop.Color == Colors.Transparent, "late artwork after navigation");
        ShowTrackView("A", "", a);
        string missing = LocalArtwork.Register(LocalArtwork.ManualPath(845), 845);
        Finish(LoadHeroCoverAsync(missing));
        AssertLook(HeroCoverImage.Source == null && _heroUrl == null, "failed load retained unrelated artwork");
        Finish(LoadHeroCoverAsync(Artwork(845, 125)));
        AssertLook(HeroCoverImage.Source != null && HeroCoverImage.Source != first, "cover retry");
        Console.WriteLine($"PASS playlist cover stability across {frames} frames, duplicate refresh, rapid retarget, preview, stale load and retry");
    }

    private void CheckPopupInput(TrackItem song, Action<Button> click)
    {
        KeyEventArgs Press(Key key, IInputElement control)
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this), 1, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent, Source = control };
            Window_PreviewKeyDown(this, args);
            return args;
        }

        _player.SetQueueAndSelect([song], song);
        AssertLook(!Press(Key.Right, HotkeyBtnNext).Handled, "settings arrow unexpectedly triggered seek");
        PresentationMode.IsDropDownOpen = true;
        AssertLook(!Press(Key.Escape, PresentationMode).Handled && _isSettingsOpen, "combo Escape closed settings");
        PresentationMode.IsDropDownOpen = false;
        GoToPreference("Output");
        OutputDevicePopup.IsOpen = true;
        AssertLook(Press(Key.Escape, OutputDeviceButton).Handled && !OutputDevicePopup.IsOpen && _isSettingsOpen,
            "device Escape closed settings");
        var oldEnabled = _settings.EnableGlobalHotkeys;
        _settings.EnableGlobalHotkeys = true;
        UpdateGlobalHotkeyVisuals();
        GoToPreference("Keys");
        click(HotkeyBtnPlayPause);
        AssertLook(_recordingHotkeyAction == HotkeyAction.PlayPause && Press(Key.Escape, HotkeyBtnPlayPause).Handled &&
            _recordingHotkeyAction == null && _isSettingsOpen, "Escape did not cancel hotkey capture alone");
        click(HotkeyBtnNext);
        AssertLook(_recordingHotkeyAction == HotkeyAction.NextTrack, "shortcut recorder not active");
        CloseSettingsPanel();
        AssertLook(_recordingHotkeyAction == null && !SettingsCard.IsHitTestVisible &&
            !HotkeyBtnNext.Content.ToString()!.Contains("请按下"), "settings closed with recording or input still active");
        _settings.EnableGlobalHotkeys = oldEnabled;
        UpdateGlobalHotkeyVisuals();
        _player.ClearQueue();

        using var suggestion = _suggestCts = new CancellationTokenSource();
        SearchSuggestPopup.IsOpen = true;
        AssertLook(Press(Key.Escape, SearchBox).Handled && !SearchSuggestPopup.IsOpen &&
            suggestion.IsCancellationRequested, "delayed suggestions can reopen after dismissal");
        _suggestCts = null;
        SetMatchProvider(MusicSource.QQ);
        MatchQuery.Text = song.Name;
        LyricsMatchPopup.IsOpen = true;
        MatchResults.ItemsSource = new[] { song };
        using var lookup = _lyricsPicker = new CancellationTokenSource();
        MatchQuery.Text = " ";
        click(MatchProvider);
        AssertLook(lookup.IsCancellationRequested && !MatchResults.HasItems &&
            (MusicSource)MatchProvider.Tag == MusicSource.Netease, "stale lyrics after provider change with blank keyword");
        _lyricsPicker = null;
        MatchResults.ItemsSource = new[] { song };
        MatchQuery.Text = "另一首歌";
        AssertLook(!MatchResults.HasItems, "old version still selectable after editing lyrics query");
        AssertLook(Press(Key.Escape, MatchQuery).Handled && !LyricsMatchPopup.IsOpen, "Escape did not close picker");
        Console.WriteLine("PASS popup Escape, hotkey cancellation, input isolation and invalidating delayed search results");
    }

    private void CheckTransportAndScroll(Action<string> shot, Action<int> pump, Action<Button> click, string dir)
    {
        var rows=Enumerable.Range(1,140).Select(i=>new TrackItem { Id=i, Source=MusicSource.QQ,
            Name=$"测试歌曲 {i}", DurationMs=182000+i*1000, Artists="PureTune", ExternalId="test"+i }).ToList();
        var song=rows[0];
        _player.SetQueueAndSelect(rows,song);
        SetMiniCredits(song);
        TotalTimeText.Text=song.DurationText;
        UpdateBigLikeVisual(song);
        UpdateQualityBadgeTexts();
        pump(70);
        AssertLook(!IsLyricsEntry(MiniAddBtn.TranslatePoint(new Point(12,12),NormalPlayerControls)),"+ opens lyrics");
        click(MiniAddBtn);
        pump(250);
        AssertLook(MiniAddCard.IsVisible && MiniLikeBtn.IsEnabled && MiniCollectBtn.IsVisible && MiniCommentsButton.IsVisible && MiniDownloadButton.IsVisible,"add options");
        shot("add");
        ClosePlayerFlyouts();
        click(MiniQualityBadge);
        click(MiniQualityBadge);
        AssertLook(!QualityCard.IsVisible && _qualityAnchor == null && QualityReflection.Visual == null, "dismiss before layout");
        click(MiniQualityBadge);
        AssertLook(_qualityAnchor == MiniQualityBadge && _qualityPopupSource == MusicSource.QQ, "quality click should open QQ popup");
        pump(80);
        AssertLook(QualityCard.IsVisible && QualityMask.Rect.Width > 0 && QualityMask.Rect.Width < QualityCard.ActualWidth &&
                   QualityAmbient.Visual == ShellPaint && QualityReflection.Visual == MainViewportLayer && QualityBlur.Radius > 0, $"quality glass reveal vis={QualityCard.IsVisible} mask={QualityMask.Rect} w={QualityCard.ActualWidth} blur={QualityBlur.Radius} alpha={QualityCard.Opacity} view={QualityReflection.Viewbox} glass={NormalizedGlassIntensity}");
        var aligned = QualityReflection.Viewbox;
        pump(230);
        AssertLook(aligned == QualityReflection.Viewbox && aligned == QualityAmbient.Viewbox && QualityMask.Rect.Size == QualityCard.RenderSize,
                   "quality sampling must not travel with the reveal");
        AssertLook(_qualityAnchor == MiniQualityBadge && _qualityPopupSource==MusicSource.QQ,"quality popup source");
        void CaptureQuality(string filename)
        {
            var bmp=new RenderTargetBitmap((int)RootGrid.ActualWidth,(int)RootGrid.ActualHeight,96,96,PixelFormats.Pbgra32);
            bmp.Render(RootGrid);
            var area=QualityCard.TranslatePoint(new Point(), RootGrid);
            var crop=new CroppedBitmap(bmp,new Int32Rect((int)area.X,(int)area.Y,
                (int)Math.Ceiling(QualityCard.ActualWidth),(int)Math.Ceiling(QualityCard.ActualHeight)));
            var enc=new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(crop));
            using var output=File.Create(Path.Combine(dir,filename));
            enc.Save(output);
        }
        var toggleStyle = FindResource("MinimalToggleSwitchStyle");
        AssertLook(RecordingLock.Style == toggleStyle && RecordingLock.IsVisible &&
                   RecordingLock.Template.FindName("Track",RecordingLock) is Border { CornerRadius.TopLeft: > 0 } &&
                   RecordingLock.Template.FindName("Caption",RecordingLock) is TextBlock text &&
                   text.ActualWidth > 100 && RecordingLock.ActualWidth > 200, "quality capsule and label");
        AssertLook(QualOptMaster.ToolTip == null && QualityHelp.IsVisible &&
                   new[]{CheckMaster,CheckPremium,CheckSpatial,CheckHiRes,CheckLossless,CheckExHigh,CheckStandard}.Count(e=>e.IsVisible)==1,
                   "quality hint and selected tier");
        CheckQualityOptions(MusicSource.QQ);
        CaptureQuality("quality.png");
        string lockKey = DevicePlaylistStore.Key(song);
        bool oldLock = _settings.SourceLocks.Contains(lockKey);
        foreach (bool enabled in new[]{!oldLock,oldLock})
        {
            RecordingLock.IsChecked=enabled;
            RecordingLock.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            UpdateQualityPopupForSource(MusicSource.QQ);
            pump(60);
            AssertLook(RecordingLock.IsChecked==enabled && _settings.SourceLocks.Contains(lockKey)==enabled,
                       "original source toggle");
            if (enabled) CaptureQuality("quality-locked.png");
        }
        UpdateQualityPopupForSource(MusicSource.Netease);
        pump(65);
        AssertLook(!RecordingLock.IsVisible, "wrong platform offered the current track lock");
        CheckQualityOptions(MusicSource.Netease);
        CaptureQuality("quality-netease.png");
        // Mirror the compact header when the provider has not confirmed VIP access.
        var priorAccess = QqQualityAccess.Visibility;
        var beforeNet = _settings.Quality;
        var netRow = new TrackItem { Id=42, Source=MusicSource.Netease, Name="音质排版测试", ReportedTiers=1 };
        _settings.Quality = AudioQuality.Master;
        _player.SetQueueAndSelect([netRow],netRow);
        _actualTrackQuality=AudioQuality.ExHigh;
        _actualQualitySource=_playingSource=MusicSource.Netease;
        _actualQualityTrackId=netRow.Id;
        UpdateQualityPopupForSource(MusicSource.Netease);
        QqQualityAccess.Visibility = Visibility.Visible;
        QualityMembership.Text = "权益待确认";
        pump(120);
        AssertLook(QualityMembership.ActualWidth >= 58 && QualityPopupHeaderText.ActualHeight < 24
            && QualityMembership.ActualHeight < 24 && QqQualityAccess.IsVisible
            && QualityActual.Text=="极高" && QualityPreferred.Text=="超清母带" && QualityPlaybackStatus.IsVisible,
            "single line entitlement + action with distinct actual and preferred tiers");
        CaptureQuality("quality-access.png");
        _settings.Quality=beforeNet;
        _player.SetQueueAndSelect(rows,song);
        _actualTrackQuality=null;
        _actualQualityTrackId=0;
        _actualQualitySource=_playingSource=MusicSource.QQ;
        QqQualityAccess.Visibility = priorAccess;
        UpdateQualityPopupForSource(MusicSource.QQ);
        Console.WriteLine("PASS quality switch on/off, selected tier and platform isolation");
        var oldLook = Look;
        // Off-screen WPF windows may still be at the first frame after 55 ms.
        // Interrupt an observed fade, not a timer. A jump straight to zero
        // must still fail, even if the menu eventually releases its backdrop.
        var closing = new DispatcherFrame();
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timeout.Tick += (_, _) => closing.Continue = false;
        void ObserveClose(object? sender, EventArgs e)
        {
            if (QualityCard.Opacity < 1 || !QualityCard.IsVisible) closing.Continue = false;
        }
        click(MiniQualityBadge);
        CompositionTarget.Rendering += ObserveClose;
        timeout.Start();
        try { Dispatcher.PushFrame(closing); }
        finally
        {
            timeout.Stop();
            CompositionTarget.Rendering -= ObserveClose;
        }
        Console.WriteLine($"Quality close sampled opacity={QualityCard.Opacity:F5}");
        AssertLook(_qualityAnchor == null && !QualityCard.IsHitTestVisible && QualityCard.Opacity is >0 and <1, "quality close");
        click(MiniQualityBadge);
        pump(305);
        AssertLook(QualityCard.IsVisible && QualityCard.Opacity == 1 && QualityReflection.Visual != null, "interrupted close");
        CloseQualityMenu();
        pump(230);
        AssertLook(!QualityCard.IsVisible && QualityReflection.Visual == null && QualityAmbient.Visual == null, "quality backdrop release");
        foreach (bool light in new[] {true,false})
        {
            ChangeLook(oldLook with { Mode=light ? "Light" : "Dark", LyricsMode=light ? "Dark" : "Light", Glass="High" });
            pump(260);
            click(MiniQualityBadge);
            pump(325);
            AssertLook(QualityTint.Background is SolidColorBrush fill && (fill.Color.R>128)==light && fill.Color.A<255 &&
                       QualTitleMaster.Foreground is SolidColorBrush ink && (ink.Color.R<128)==light, "quality contrast");
            CheckQualityOptions(MusicSource.QQ);
            CaptureQuality(light ? "quality-light.png" : "quality-dark.png");
            CloseQualityMenu();
            pump(210);
        }
        ChangeLook(oldLook with { Mode="Light", Glass="Off" });
        pump(120);
        click(MiniQualityBadge);
        pump(285);
        AssertLook(QualityTint.Background is SolidColorBrush { Color.A: 255, Color.R: >200 } &&
                   QualityAmbient.Visual == null && QualityReflection.Visual == null, "opaque fallback follows the light skin");
        CloseQualityMenu();
        pump(210);
        ChangeLook(oldLook);
        AssertLook(Equals(MiniQualityMark.Content, BigQualityMark.Content),"quality mismatch");
        click(MiniAddBtn);
        pump(40);
        click(MiniLikeBtn);
        pump(60);
        AssertLook(!MiniAddCard.IsVisible && !song.IsLiked,"signed out like should not mutate");
        AssertLook(QqListeningBox.IsChecked == true && NeteaseListeningBox.IsChecked == true, "report settings defaults");
        QqListeningBox.IsChecked = false;
        ListeningSetting_Click(QqListeningBox, new RoutedEventArgs());
        AssertLook(!ReportsEnabled(MusicSource.QQ) && ReportsEnabled(MusicSource.Netease), "QQ reports disabled independently");
        QqListeningBox.IsChecked = true;
        NeteaseListeningBox.IsChecked = false;
        ListeningSetting_Click(NeteaseListeningBox, new RoutedEventArgs());
        AssertLook(ReportsEnabled(MusicSource.QQ) && !ReportsEnabled(MusicSource.Netease) && !ReportsEnabled(MusicSource.Local),
            "NetEase reports disabled independently");
        NeteaseListeningBox.IsChecked = true;
        ListeningSetting_Click(NeteaseListeningBox, new RoutedEventArgs());
        var appFolder = AppPaths.DataDirectory;
        AssertLook(!_deviceHistory.Result.Any(),"queue selection should not record playback");
        using(var ne = JsonDocument.Parse("""{"code":200,"data":{"list":[{"data":{"id":42,"name":"A"}},{"data":null},{"data":{"id":3,"name":"B"}},{"data":{"id":42,"name":"A"}}]}}"""))
            AssertLook(NeteaseApiClient.ParseRecentSongs(ne.RootElement,default).Select(x=>x.Id).SequenceEqual(new long[]{42,3}),"NetEase history order");
        using(var qq = JsonDocument.Parse("""{"code":0,"req_1":{"code":0,"data":{"data":{"songList":[{"listenCnt":1,"track":{"mid":"A","name":"A"}},{"track":null},{"listenCnt":70,"track":{"mid":"B","name":"B"}}]}}}}"""))
            AssertLook(_qq.ParseRecentRows(qq.RootElement,default).Select(x=>x.Track.ExternalId).SequenceEqual(new[]{"A","B"}),"QQ history order");
        var local = new TrackItem{Id=1,Source=MusicSource.Local,LocalFilePath=Path.Combine(appFolder,"demo.flac"), Name="本地音乐"};
        foreach(var item in rows) RecordRecentTrackAsync(item).GetAwaiter().GetResult();
        var net=new TrackItem{Id=1,Source=MusicSource.Netease,Name="最近歌曲"};
        RecordRecentTrackAsync(net).GetAwaiter().GetResult();
        RecordRecentTrackAsync(local).GetAwaiter().GetResult();
        RecordRecentTrackAsync(song).GetAwaiter().GetResult();
        RecordRecentTrackAsync(song).GetAwaiter().GetResult();
        AssertLook(_historyWrite.Wait(6000),"recent save");
        var disk=ReadDeviceHistory();
        AssertLook(disk.Count==100 && disk[0].Source==MusicSource.QQ && disk[1].IsLocal &&
            disk[2].Source==MusicSource.Netease && disk[3].Name==rows[^1].Name,"history dedup, cap or mixed source");
        AssertLook(NavStatsBtn.TranslatePoint(new Point(),this).Y < NavLikedBtn.TranslatePoint(new Point(),this).Y, "recent before liked");
        click(NavStatsBtn);
        pump(350);
        AssertLook(RecentTabs.IsVisible && !ViewCategoryBadge.IsVisible && _allTracksInView.Count==100,"recent navigation");
        shot("recent");
        OpenHistoryAsync(MusicSource.QQ).GetAwaiter().GetResult();
        pump(40);
        AssertLook(!HistoryProviders.IsVisible && DeviceTab.IsChecked==true && CloudTab.IsChecked!=true && _currentTracks.Count==100 && ViewSubtitleText.Text.Contains("登录") && ViewSubtitleText.Text.Contains("本机"),"failed cloud must return to labeled local tab");
        OpenHistoryAsync(null).GetAwaiter().GetResult();
        var saveQ=_settings.QQQuality;
        _settings.QQQuality=AudioQuality.Lossless;
        _actualTrackQuality=AudioQuality.ExHigh;
        _actualQualitySource=_playingSource=MusicSource.QQ;
        _actualQualityTrackId=song.Id;
        UpdateQualityBadgeTexts();
        AssertLook(MiniQualityMark.Parent == MiniQualityBadge && BigQualityMark.Parent == BigQualityBadge &&
            Equals(MiniQualityMark.Content,QualitySymbol(AudioQuality.ExHigh,MusicSource.QQ)) && Equals(BigQualityMark.Content,MiniQualityMark.Content) &&
            BigQualityBadge.ToolTip.ToString()!.Contains("实际播放"), "quality fallback");
        UpdateQualityPopupForSource(MusicSource.QQ);
        AssertLook(CheckLossless.Visibility == Visibility.Visible && CheckExHigh.Visibility == Visibility.Collapsed &&
                   QualBadgeTextExHigh.Text == "当前播放" && QualBadgeTextLossless.Text != "当前播放",
                   "source fallback must not move the preferred tier");
        _settings.QQQuality=AudioQuality.HiRes;
        AssertLook(_settings.QQQuality == AudioQuality.Master, "legacy QQ Hi-Res preference");
        _qualityFallback=(AudioQuality.Master, "QQ 当前音源文件不可用（404）");
        _actualTrackQuality=AudioQuality.Lossless;
        UpdateQualityBadgeTexts();
        UpdateQualityPopupForSource(MusicSource.QQ);
        CheckQualityIcon(MiniQualityMark, "SQ");
        AssertLook(QualityPlaybackStatus.Text.Contains("404") && QualBadgeTextLossless.Text=="当前播放" &&
            QualOptHiRes.Visibility == Visibility.Collapsed && CheckMaster.Visibility == Visibility.Visible,
            "missing Hi-Res file should show SQ and why");
        _actualTrackQuality=AudioQuality.Master;
        UpdateQualityBadgeTexts();
        CheckQualityIcon(MiniQualityMark, "Hi-Res");
        CheckQualityIcon(BigQualityMark, "Hi-Res");
        UpdateQualityPopupForSource(MusicSource.QQ);
        AssertLook(QualBadgeTextMaster.Text == "当前播放" && QualTitleMaster.Text == "臻品母带" &&
            QualOptHiRes.Visibility == Visibility.Collapsed, "gold badge must correspond to QQ master");
        UpdateQualityPopupForSource(MusicSource.Netease);
        AssertLook(QualOptHiRes.Visibility == Visibility.Collapsed && Equals(OptMarkMaster.Content, "母带") &&
            QualTitleMaster.Text == "超清母带", "Netease master or unrelated HR row");
        UpdateQualityPopupForSource(MusicSource.QQ);
        AssertLook(MiniQualityMark.Tag==null && BigQualityMark.Tag==null &&
            !MiniQualityBadge.ToolTip.ToString()!.Contains("404"), "stale fallback on successful recheck");
        _qualityFallback=(AudioQuality.Master, "本曲未提供臻品母带");
        _actualTrackQuality=AudioQuality.QqPremium;
        UpdateQualityBadgeTexts();
        UpdateQualityPopupForSource(MusicSource.QQ);
        CheckQualityIcon(MiniQualityMark, "臻品");
        CheckQualityIcon(BigQualityMark, "臻品");
        CheckQualityIcon(OptMarkMaster, "Hi-Res");
        CheckQualityIcon(OptMarkPremium, "臻品");
        AssertLook(QualBadgeTextMaster.Text!="当前播放" && QualBadgeTextPremium.Text=="当前播放" &&
            CheckMaster.Visibility == Visibility.Visible && CheckPremium.Visibility == Visibility.Collapsed &&
            !QualityPlaybackStatus.Text.Contains("404") && QualityPlaybackStatus.Text.Contains("本曲未提供臻品母带"),
            "actual stereo stream must not light up master");
        _settings.QQQuality=AudioQuality.QqPremium;
        UpdateQualityBadgeTexts();
        UpdateQualityPopupForSource(MusicSource.QQ);
        AssertLook(CheckMaster.Visibility == Visibility.Collapsed && CheckPremium.Visibility == Visibility.Visible &&
            !QualityPlaybackStatus.Text.Contains("本曲未提供臻品母带") && !QualityPlaybackStatus.Text.Contains("暂不可用"),
            "selecting stereo must clear the earlier master reason");
        _settings.QQQuality=AudioQuality.Spatial;
        _actualTrackQuality=AudioQuality.Spatial;
        UpdateQualityBadgeTexts();
        UpdateQualityPopupForSource(MusicSource.QQ);
        CheckQualityIcon(MiniQualityMark, "全景");
        CheckQualityIcon(BigQualityMark, "全景");
        CheckQualityIcon(OptMarkSpatial, "全景");
        AssertLook(QualBadgeTextSpatial.Text=="当前播放" && QualTitleSpatial.Text=="臻品全景声" &&
            QualSubSpatial.Text.Contains("立体声") && CheckSpatial.Visibility==Visibility.Visible &&
            QualBadgeTextMaster.Text!="当前播放" && BigQualityBadge.ToolTip.ToString()!.Contains("立体声输出"),
            "spatial preference stays separate and describes the output");
        _actualTrackQuality=null;
        _qualityFallback=default;
        foreach(var q in new[]{AudioQuality.Standard,AudioQuality.ExHigh,AudioQuality.Lossless,AudioQuality.HiRes,AudioQuality.Spatial,AudioQuality.Master,AudioQuality.QqPremium})
        {
            _settings.QQQuality=q;
            UpdateQualityBadgeTexts();
            var expected = QualitySymbol(q.ForQqPreference(), MusicSource.QQ);
            if (q is AudioQuality.HiRes or AudioQuality.Master) AssertLook(MiniQualityMark.Tag != null && BigQualityMark.Tag != null,
                "unconfirmed preference displayed in gold");
            CheckQualityIcon(MiniQualityMark, expected);
            CheckQualityIcon(BigQualityMark, expected);
        }
        _settings.QQQuality=saveQ;
        var sourceBeforePicker = _settings.ActiveSource;
        var destinations = Enumerable.Range(60001, 120).Select(id => new PlaylistItem
        {
            Source = song.Source, Id = id, Name = $"选择歌单 {id}",
            IsMine = true, ExternalId = id.ToString(), ExternalKind = 1
        }).ToArray();
        try
        {
            _settings.ActiveSource = song.Source;
            foreach (var playlist in destinations) _createdPlaylists.Add(playlist);
            click(MiniAddBtn);
            pump(80);
            click(MiniCollectBtn);
            pump(220);
            AssertLook(AddToPlaylistPopup.IsOpen && !MiniAddCard.IsVisible && ReferenceEquals(song, _editSong),
                "playlist submenu");
            var destinationScroll = FindDescendant<ScrollViewer>(AddToPlaylistList)!;
            var destinationRows = FindDescendant<VirtualizingStackPanel>(AddToPlaylistList)!;
            int realized = VisualTreeHelper.GetChildrenCount(destinationRows);
            AssertLook(AddToPlaylistList.Items.Count >= destinations.Length && realized is > 0 and < 30,
                $"playlist picker realized {realized} rows for {AddToPlaylistList.Items.Count} destinations");
            destinationScroll.ScrollToBottom();
            pump(165);
            AssertLook(destinationScroll.VerticalOffset > 3000 &&
                       AddToPlaylistList.ItemContainerGenerator.ContainerFromIndex(AddToPlaylistList.Items.Count - 1)
                           is FrameworkElement { DataContext: PlaylistItem last } && last == destinations[^1],
                "playlist picker did not reach the last destination");
            ShowSongDestinations();
            pump(165);
            AssertLook(destinationScroll.VerticalOffset == 0, "stale destination offset");
        }
        finally
        {
            AddToPlaylistPopup.IsOpen = false;
            foreach (var playlist in destinations) _createdPlaylists.Remove(playlist);
            _settings.ActiveSource = sourceBeforePicker;
        }
        CheckNeteaseGrades(click, pump);
        CheckQualityHandoff(pump);
        _player.SetQueueAndSelect([local],local);
        UpdateQualityBadgeTexts();
        click(MiniAddBtn);
        pump(50);
        AssertLook(!MiniLikeBtn.IsEnabled && MiniCollectBtn.IsEnabled && Equals(MiniQualityMark.Content,"原音"),"local player controls");
        ClosePlayerFlyouts();
        CheckQualityIcon(MiniQualityMark, "原音");
        CheckQualityIcon(BigQualityMark, "原音");
        Console.WriteLine("PASS recent local and cloud fixtures, shared HQ/SQ vectors, local fallback, plus menu");
        CheckPlaylistCoverSwitch(pump);
        CheckPlaylistMotion(pump);
        CheckCloudPaging(pump);
        CheckArtistAlbums(pump);
        CheckNavigationHistory(pump, click);
        CheckDeviceLayout(pump, click, shot);
        _activeViewKey="daily_recommend";
        UpdateNavIndicators();
        _player.ClearQueue();
        ShowTrackView("滚动检查","");
        ReplaceCurrentTracks(rows);
        pump(160);
        void CheckScroll(ListBox list)
        {
            var panel=FindDescendant<Helpers.TrackScrollPanel>(list)!;
            var sv=panel.ScrollOwner!;
            var width = sv.ViewportWidth;
            var scrollBar = (ScrollBar)sv.Template.FindName("PART_VerticalScrollBar", sv);
            var scrollTrack = (Track)scrollBar.Template.FindName("PART_Track", scrollBar);
            AssertLook(scrollBar.IsVisible && scrollTrack.IsHitTestVisible &&
                       scrollTrack.Thumb.ActualHeight > 0 && scrollTrack.Opacity == 0, "idle scrollbar visibility");
            double max=0;
            foreach(double step in new[]{110.4,220.8,110.4,-110.4,33.12,-55.2})
            {
                AddWheelScroll(sv,step,false);
                var motion=_globalSmoothScrolls[sv];
                var now=Stopwatch.GetTimestamp()/(double)Stopwatch.Frequency;
                for(int i=1;i<100 && !motion.Finished;i++)
                {
                    double expected=motion.OffsetAt(now+i*.00625);
                    double original=panel.DisplayedOffset;
                    var item=(ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(6);
                    double y=item.TranslatePoint(new Point(),list).Y;
                    AdvanceWheelScroll(now+i*.00625);
                    UpdateLayout();
                    double drift=item.TranslatePoint(new Point(),list).Y-y+expected-original;
                    max=Math.Max(max,Math.Abs(drift));
                }
                var row=(ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(6);
                var final=row.TranslatePoint(new Point(),list).Y;
                pump(95);
                max=Math.Max(max,Math.Abs(final-row.TranslatePoint(new Point(),list).Y));
            }
            Console.WriteLine($"scroll {list.Name} drift={max:F5} dpi={VisualTreeHelper.GetDpi(panel).DpiScaleY}");
            AssertLook(max<.01,"list moved at rest");
            AssertLook(scrollTrack.Opacity == 0 && Math.Abs(width - sv.ViewportWidth) < .01, "idle scrollbar layout shift");
        }
        CheckScroll(TracksListBox);
        var queueCopy = new TrackItem { Id = -903, ExternalId = "favorite-check", Source = MusicSource.QQ };
        var rowCopy = new TrackItem { Id = queueCopy.Id, ExternalId = queueCopy.ExternalId, Source = queueCopy.Source };
        var otherSource = new TrackItem { Id = 903, ExternalId = queueCopy.ExternalId, Source = MusicSource.Netease };
        _player.SetQueueAndSelect([queueCopy, otherSource], queueCopy);
        SetSongLiked(rowCopy, true);
        AssertLook(queueCopy.IsLiked && rowCopy.IsLiked && !otherSource.IsLiked &&
                   MiniLikeLabel.Text == "取消喜欢", "liked state did not reach the player");
        SetSongLiked(rowCopy, false);
        AssertLook(!queueCopy.IsLiked && !rowCopy.IsLiked && MiniLikeLabel.Text == "添加到我喜欢",
            "unlike did not clear queue state");
        SetSongLiked(rowCopy, true);
        ForgetAccount(MusicSource.QQ);
        AssertLook(!queueCopy.IsLiked && !PlayerTrackLiked(queueCopy) && MiniLikeLabel.Text == "添加到我喜欢",
            "account logout retained the queue's heart");
        // Reuse the popup and its virtualizing viewer. Replacing the results
        // alone used to leave the first page at the old scroll offset.
        click(QueueBtn);
        pump(610);
        click(QueueAddButton);
        pump(350);
        var pickScroll = FindDescendant<ScrollViewer>(QueueCandidates)!;
        AssertLook(pickScroll.ScrollableHeight > 0, "queue picker needs multiple pages");
        pickScroll.ScrollToBottom();
        pump(170);
        AssertLook(pickScroll.VerticalOffset > 0, "queue picker scrolling");
        QueueFilter.Text = "测试歌曲";
        pump(155);
        AssertLook(QueueCandidates.Items.Count > 20 && pickScroll.VerticalOffset == 0,
            "queue search retained a stale position");
        pickScroll.ScrollToBottom();
        pump(155);
        AddToPlaylistPopup.IsOpen = false;
        pump(220);
        if (!_isQueueOpen) { click(QueueBtn); pump(510); }
        click(QueueAddButton);
        pump(312);
        AssertLook(QueueFilter.Text.Length == 0 && QueueCandidates.Items.Count > 20 && pickScroll.VerticalOffset == 0,
            "reopening queue picker retained a stale position");
        AddToPlaylistPopup.IsOpen = false;
        pump(215);
        if (_isQueueOpen) { click(QueueBtn); pump(522); }
        _player.SetQueueAndSelect(rows,song);
        click(QueueBtn);
        pump(730);
        CheckScroll(QueueListBox);
        click(MainClearButton);
        pump(110);
        AssertLook(ClearQueuePrompt.Child is Border { Background: SolidColorBrush surface } &&
                   (surface.Color.R>128) == IsCurrentThemeLight, "clear prompt follows home skin");
        CancelClearQueue_Click(MainClearButton, new RoutedEventArgs());
        pump(170);
        click(QueueBtn);
        pump(575);
        _player.ClearQueue();
        ReplaceCurrentTracks([]);
        var prior=GetPreferredQuality(_activeSource);
        _qualityPopupSource=_activeSource;
        click(QualOptLossless);
        AssertLook(Equals(MiniQualityMark.Content,"SQ") && Equals(BigQualityMark.Content,"SQ"),"quality click");
        if(_activeSource==MusicSource.QQ) _settings.QQQuality=prior;
        else _settings.Quality=prior;
        _player.Quality=GetPreferredQuality(_activeSource);
        UpdateQualityBadgeTexts();
        click(SettingsBtn);
        pump(70);
        GoToPreference("Fonts"); pump(80);
        AssertLook(SettingsContent.CacheMode == null && SettingsScroll.Content is
                   Helpers.PanningScrollPresenter { Child: StackPanel groups } &&
                   groups.Children.OfType<StackPanel>().All(page => page.CacheMode == null) &&
            groups.Children.OfType<StackPanel>().SelectMany(page => page.Children.OfType<Border>())
                .Count(c => c.CacheMode is BitmapCache { RenderAtScale: 1 }) >= 7,
                   "settings must cache individual cards, not the whole scroll viewport");
        CheckPreferenceCache(true);
        GoToPreference("Accounts"); pump(80);
        CheckAccountIsolation();
        CheckAccountCaption();
        GoToPreference("Fonts"); pump(80);
        CheckSidebarChoices(pump,shot);
        GoToPreference("Storage"); pump(80);
        var previousHeight = Height;
        Height = 600; pump(160);
        CheckPanelScroll(SettingsScroll,pump);
        Height = previousHeight; pump(160);
        if (Account(MusicSource.Netease).Length == 0 && Account(MusicSource.QQ).Length == 0)
        {
            GoToPreference("Playlists"); pump(80);
            SettingsScroll.ScrollToTop();
            pump(60);
            ExportCrossButton.BringIntoView();
            pump(100);
            click(ExportCrossButton);
            pump(155);
            double resultBottom = BackupStatus.TranslatePoint(new Point(0, BackupStatus.ActualHeight), SettingsScroll).Y;
            AssertLook(BackupStatus.IsVisible && BackupStatus.Text.Contains("登录") &&
                resultBottom > 0 && resultBottom <= SettingsScroll.ActualHeight + 1,
                "backup status outside visible settings area");
        }
        GoToPreference("Output"); pump(80);
        SettingsQQQualityBtn.BringIntoView();
        pump(130);
        var savedNe = _settings.Quality;
        var savedQq = _settings.QQQuality;
        _settings.Quality = AudioQuality.HiRes;
        _settings.QQQuality = AudioQuality.Lossless;
        RefreshQualitySettings();
        pump(85);
        CheckQualityIcon(SettingsQQQualityMark, "SQ");
        CheckQualityIcon(SettingsNeteaseQualityMark, "HR");
        AssertLook(SettingsQQQualityLabel.Text == "无损" && SettingsNeteaseQualityLabel.Text == "高解析无损" &&
            System.Windows.Automation.AutomationProperties.GetName(SettingsQQQualityBtn).Contains("SQ 无损") &&
            SettingsNeteaseQualityLabel.ActualWidth >= 5 * SettingsNeteaseQualityLabel.FontSize &&
            SettingsQQQualityBtn.ActualWidth == SettingsNeteaseQualityBtn.ActualWidth,
            "preference labels duplicate their badges, clip or lose their accessible names");
        shot("quality-preferences");
        _settings.Quality = _settings.QQQuality = AudioQuality.Master;
        RefreshQualitySettings();
        CheckQualityIcon(SettingsQQQualityMark, "Hi-Res");
        CheckQualityIcon(SettingsNeteaseQualityMark, "母带");
        _settings.QQQuality = savedQq;
        _settings.Quality = savedNe;
        RefreshQualitySettings();
        click(SettingsQQQualityBtn);
        pump(300);
        AssertLook(_qualityAnchor == SettingsQQQualityBtn && QualityReflection.Visual == SettingsOverlay &&
                   _qualityLight == IsCurrentThemeLight && QualTitleExHigh.Text == "高品质" &&
            QualTitleLossless.Text == "无损品质", "settings quality theme or duplicate QQ labels");
        CloseQualityMenu();
        pump(230);
        GoToPreference("Render"); pump(80);
        AssertLook(AdaptiveCard.IsChecked == true && _settings.Profile == PowerProfile.Adaptive, "adaptive default");
        var glass = _settings.GlassIntensity;
        var visualMotion = _settings.EnableAmbientMotion;
        foreach (var card in new[] {ExtremeCard, BalancedCard, GameCard, AdaptiveCard})
        {
            card.IsChecked = true;
            card.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var mode = _settings.Profile;
            AssertLook(mode.ToString() == (string)card.Tag && _settings.AutoBackgroundSaver == (mode != PowerProfile.Extreme)
                && _settings.DeepSaver == (mode == PowerProfile.Game), "performance selection");
            AssertLook(_settings.GlassIntensity == glass && _settings.EnableAmbientMotion == visualMotion,
                "performance changed appearance");
            AssertLook(AdaptiveOptions.IsEnabled == (mode == PowerProfile.Adaptive), "automatic controls");
            CheckPreferenceCache(mode is PowerProfile.Adaptive or PowerProfile.Extreme);
        }
        foreach (var toggle in new[]{ DetectGames, AutoGame, RestoreGame, ShowUsage })
        {
            GoToPreference(toggle == ShowUsage ? "Usage" : "Games"); pump(55);
            toggle.IsChecked = false;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            AssertLook(toggle == DetectGames ? !_settings.DetectFullscreenGames :
                toggle == AutoGame ? !_settings.SwitchForGames && !RestoreGame.IsEnabled :
                toggle == RestoreGame ? !_settings.RestoreAfterGame :
                    !_settings.ShowResourceUsage && _usageTimer?.IsEnabled != true, "game options");
            toggle.IsChecked = true;
            toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }
        AssertLook(_usageTimer?.IsEnabled == true, "no live usage");
        _gameHeld = true;
        GoToPreference("Render"); pump(80);
        AdaptiveCard.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        AssertLook(!_gameHeld && FastForeground, "manual reset");
        Console.WriteLine("PASS four performance cards, appearance retained, toggles, usage timer and manual reset");
        GoToPreference("Play"); pump(80);
        var oldFade=_settings.PauseFadeMs;
        foreach (var opt in new[]{FadeOpt400,FadeOpt0,FadeOpt650,FadeOpt1000})
        {
            click(opt);
            pump(60);
            AssertLook(_player.PauseFadeMs==int.Parse((string)opt.Tag),"fade selection");
        }
        _settings.PauseFadeMs=_player.PauseFadeMs=oldFade;
        shot("preferences");
        GoToPreference("Render"); pump(80);
        var yCard=ExtremeCard.TranslatePoint(new Point(), SettingsScroll).Y;
        SettingsScroll.ScrollToVerticalOffset(SettingsScroll.VerticalOffset + yCard - 37);
        pump(300);
        AssertLook(ExtremeCard.ActualWidth>155 && GameCard.ActualWidth==ExtremeCard.ActualWidth, "profile card widths");
        shot("performance");
        GoToPreference("Games"); pump(80);
        SaveGameList(["demo.exe"]);
        AssertLook(GameList.Items.Count==1 && _settings.GamePrograms.Single()=="demo.exe", "game added");
        RemoveGame_Click(new Button{Tag="demo.exe"}, new RoutedEventArgs());
        AssertLook(GameList.Items.Count==0 && _settings.GamePrograms.Length==0,"game removed");
        GoToPreference("Render"); pump(80);
        CheckPopupInput(song, click);
        AssertLook(_usageTimer?.IsEnabled == false, "usage timer left running");
        pump(300);
        CheckPreferenceCache(false);
        // Reopen mid-fade. A stale completion must not release the new surfaces.
        click(SettingsBtn); pump(80);
        GoToPreference("Storage"); pump(80);
        AssertLook(SettingsCard.IsHitTestVisible, "reopened settings do not accept input");
        AddWheelScroll(SettingsScroll, 120, false);
        CloseSettingsPanel(); pump(45);
        click(SettingsBtn); pump(280);
        click(_preferenceButtons[PreferenceGroups[0]]); click(_tabButtons["Library"]); pump(90);
        CheckPreferenceCache(true, true);
        AssertLook(!_globalSmoothScrolls.ContainsKey(SettingsScroll) && SkinBody.IsVisible, "stale settings scroll");
        CloseSettingsPanel(); pump(220);
        CheckPreferenceCache(false);
        Console.WriteLine("PASS preference surface lifecycle, performance changes, rapid reopen and interrupted scrolling");
    }

    private void CheckSkins(Action<string> shot, Action<int> pump, Action<Button> click)
    {
        Color Ink() => ((SolidColorBrush)FindResource("LyricHighlight")).Color;
        static BitmapSource Sample(Func<int,int,Color> pixel)
        {
            var bytes=new byte[120*120*4];
            for (int y=0;y<120;y++)
            for (int x=0;x<120;x++)
            {
                var c=pixel(x,y);
                int p=(y*120+x)*4;
                bytes[p]=c.B;bytes[p+1]=c.G;bytes[p+2]=c.R;bytes[p+3]=c.A;
            }
            var src=BitmapSource.Create(120,120,96,96,PixelFormats.Bgra32,null,bytes,480);
            src.Freeze();
            return src;
        }
        foreach(var c in new[]{Colors.Red,Colors.Blue,Colors.Black,Colors.White,Colors.Gray,
            Color.FromRgb(2,11,14),Color.FromRgb(255,252,208),Color.FromRgb(42,173,194)})
            AssertLook(ColorExtractor.Extract(Sample((_,_)=>c)).ArtworkColor==c, "literal artwork "+c);
        var primary=Color.FromRgb(32,118,175);
        var mixed=Sample((x,y)=>x<76?primary:x<109?Colors.Tomato:Colors.Lime);
        var neutralEdge=Sample((x,y)=>x<85?Colors.Black:primary);
        var blackAndBlue=ColorExtractor.Extract(neutralEdge,out var target);
        AssertLook(blackAndBlue.ArtworkColor==Colors.Black && target==primary,"album not background");
        AssertLook(ColorExtractor.SampleAlbumInk(Sample((x,y)=>x<100?Colors.White:Colors.DarkOrange))==Colors.DarkOrange,"white matte");
        AssertLook(ColorExtractor.SampleAlbumInk(Sample((_,_)=>Colors.DarkGray))==Colors.DarkGray,"monochrome cover");
        var palette=ColorExtractor.Extract(mixed);
        AssertLook(palette.ArtworkColor==primary,"largest area beats third hue");
        AssertLook(ColorExtractor.Extract(Sample((x,y)=>x<105?Colors.Transparent:primary)).ArtworkColor==primary,"transparent border");
        AssertLook(ColorExtractor.Extract(Sample((_,_)=>Colors.Transparent)).ArtworkColor==null,"empty image");
        Console.WriteLine("PASS artwork source pixels x8, dominant area, transparent edges, empty image");
        var before=Look;
        click(SettingsBtn);pump(350);
        click(_preferenceButtons[PreferenceGroups[0]]); click(_tabButtons["Library"]); pump(90);
        AssertLook(SkinBody.IsVisible && !SettingsScroll.IsVisible && PresetTiles.IsVisible && PresetTiles.Children.Count == 6, "preset entry");
            shot("presets");
            GoToPreference("Background");pump(90);
            AssertLook(SkinHomeOptions.IsVisible, "advanced controls");
        var size=SettingsCard.RenderSize;
        GoToPreference("Glass"); pump(80);
        AssertLook(SettingsCard.RenderSize==size,"panel shrank after changing section");
        GoToPreference("Background"); pump(80);
        CheckPreferenceCache(true, true);
        CheckPanelScroll(SkinScroll,pump);
        var slider = new[] { TuneStrength, TuneSaturation, TuneBrightness, TuneTransition, TuneR, TuneImageBlur }
            .First(s => s.IsVisible);
        double sliderValue = slider.Value;
        var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount,-120)
            { RoutedEvent = Mouse.PreviewMouseWheelEvent };
        slider.RaiseEvent(wheel);
        pump(300);
        AssertLook(wheel.Handled && SkinScroll.VerticalOffset > 0 && slider.Value == sliderValue,
                   "scroll above appearance slider");
        SkinScroll.ScrollToTop();
        pump(45);
        foreach(string tab in new[] { "Theme", "Background", "Glass", "Library", "Ink", "Scene" })
        {
            GoToPreference(tab);pump(65);
            AssertLook(SettingsCard.RenderSize==size,"skin tab height "+tab);
        }
        GoToPreference("Background");pump(90);
        shot("settings");
        GoToPreference("Scene");pump(80);
        click(ClassicLyricsButton);pump(80);
        AssertLook(Ink()==Colors.White && !LyricsAreLight && Look.LyricsBackdrop=="Classic" &&
                Look.Valid() && Look.Background==before.Background && Look.Mode==before.Mode, "classic");
            AssertLook(ClassicLyricsButton.ActualWidth>0 && ClassicLyricsButton.IsVisible,"classic choice visible");
        AssertLook(SettingsGlassClip.Rect.Size==SettingsGlassClipHost.RenderSize,"resize after tab switch");
        shot("skin-lyrics");
        GoToPreference("Scene");click(LyricsLightChoice);GoToPreference("Scene");click(LyricsFlowChoice);GoToPreference("Ink");click(BlackLyricInk);pump(80);
        AssertLook(Look.LyricsBackdrop=="DominantBlur" && LyricsAreLight && Ink()==Colors.Black &&
            Look.Background==before.Background && Look.Mode==before.Mode,"black on independent light flow");
        GoToPreference("Ink");click(WhiteLyricInk);
        AssertLook(Ink()==Colors.White && TryFindResource("LyricContrastPlate")==null,"white on light");
        GoToPreference("Scene");click(LyricsDarkChoice);GoToPreference("Ink");click(BlackLyricInk);
        AssertLook(Ink()==Colors.Black && TryFindResource("LyricContrastPlate")==null,"black on dark");
        GoToPreference("Ink");click(CustomLyricInk);pump(60);
        click((Button)LyricSwatches.Children[0]);
        AssertLook(Ink()==FromHex("#FF769E"),"swatch");
        LyricHex.Text="#garbag";click(ApplySkinButton);
        AssertLook(_skinDraft!=null && Ink()==FromHex("#FF769E") && _settings.Appearance==before,"invalid ink blocked");
        LyricHex.Text="#123ABC";GoToPreference("Background");GoToPreference("Ink");
        AssertLook(Ink()==FromHex("#123ABC"),"typed colour retained across tabs");
        LyricHex.Text="#10365A";click(ApplyLyricHex);pump(60);
        AssertLook(Ink()==FromHex("#10365A") && Look.Accent==before.Accent,"hex without tint");
        shot("skin-custom");
        GoToPreference("Ink");click(CoverLyricInk);
        var old = UseCoverPaletteAsync(Sample((_,_)=>Colors.Purple), ++_artworkGeneration, false, default);
        var current = UseCoverPaletteAsync(mixed, ++_artworkGeneration, false, default);
        for(int i=0;i<160 && !(old.IsCompleted && current.IsCompleted);i++) pump(25);
        AssertLook(old.IsCompletedSuccessfully && current.IsCompletedSuccessfully &&
            Ink()==primary && LyricColorStatus.Text.Contains("#2076AF") &&
            ReferenceEquals(_lastCoverSourceForGlass,mixed),"stale artwork rejected");
        GoToPreference("Scene");click(LyricsLightChoice);
        pump(140);
        AssertLook(Ink()==primary && SettingsGlassClip.Rect.Size==SettingsGlassClipHost.RenderSize,"light cover ink");
        shot("skin-cover");
        var hd=Sample((x,y)=>x<95?Colors.Black:Colors.DeepPink);
        BigCoverImage.Source=hd;
        var hdTask=SampleDisplayedAlbumAsync(hd,_artworkGeneration,default);
        for(int i=0;i<120 && !hdTask.IsCompleted;i++) pump(20);
        AssertLook(hdTask.IsCompletedSuccessfully && Ink()==Colors.DeepPink,"actual high-resolution album");
        var late=SampleDisplayedAlbumAsync(mixed,_artworkGeneration-1,default);
        for(int i=0;i<120 && !late.IsCompleted;i++) pump(20);
        AssertLook(late.IsCompletedSuccessfully && Ink()==Colors.DeepPink,"late album ignored");
        BigCoverImage.Source=null;
        GoToPreference("Scene");click(LyricsArtworkChoice);pump(70);
        var originalTexture=SelectedBackdrop;
        AssertLook(originalTexture!=null && Look.LyricsBackdrop=="Artwork" &&
            LyricsArtworkChoice.FontWeight==FontWeights.Bold,"artwork blur option");
        GoToPreference("Scene");click(LyricsBlurChoice);pump(70);
        AssertLook(IsCoverBlurBackdrop && SelectedBackdrop!=null && SelectedBackdrop!=originalTexture &&
            Ink()==Colors.DeepPink,"soft focus distinct and preserves album ink");
        GoToPreference("Scene");click(LyricsFlowChoice);
        GoToPreference("Scene");click(LyricsDarkChoice);
        var next = UseCoverPaletteAsync(Sample((x,y)=>Colors.Orange), ++_artworkGeneration, false, default);
        for(int i=0;i<160 && !next.IsCompleted;i++) pump(25);
        AssertLook(next.IsCompletedSuccessfully,"new track completed");
        AssertLook(Ink()==Colors.Orange,"track switch");
        var missing = UseCoverPaletteAsync(mixed, ++_artworkGeneration, true, default);
        for(int i=0;i<160 && !missing.IsCompleted;i++) pump(25);
        AssertLook(missing.IsCompletedSuccessfully && Ink()==Colors.White,"ignore local placeholder");
        ClearArtworkPalette();
        AssertLook(Ink()==Colors.White,"no stale colour");
        GoToPreference("Scene");click(LyricsLightChoice);
        AssertLook(Ink()==Colors.Black,"light fallback");
        GoToPreference("Scene");click(LyricsDarkChoice);
        Console.WriteLine("PASS cover colour, rapid track changes, placeholder, fallback, glass clipping");
        GoToPreference("Ink");click(CustomLyricInk);
        AssertLook(Ink()==FromHex("#10365A"),"remember custom");
        GoToPreference("Glass");pump(80);shot("skin-glass");
        GoToPreference("Background");
        click(ChoiceBackground.Children.OfType<Button>().Single(b=>Equals(b.Tag,"Background:Artwork")));
        GoToPreference("Theme"); pump(80);
        click(ChoiceMode.Children.OfType<Button>().Single(b=>Equals(b.Tag,"Mode:Dark")));pump(90);
        AssertLook(Look.Background=="Artwork" && Look.LyricsBackdrop=="DominantBlur","two backdrops");
        click(CompareSkinButton);
        AssertLook(_compareOriginal && _settings.Appearance==before,"draft leaked");
        click(CancelSkinButton);pump(260);
        AssertLook(Look==before && _skinDraft==null && !SkinBody.IsVisible,"cancel");
        CheckPreferenceCache(false);
        click(SettingsBtn);pump(290);GoToPreference("Scene");GoToPreference("Ink");click(CoverLyricInk);GoToPreference("Scene");click(LyricsLightChoice);click(ApplySkinButton);pump(240);
        AssertLook(Look.LyricsHighlight=="Cover" && LyricsAreLight && _settings.Appearance==Look,"commit");
        var migrated=(before with { Mode="Light",LyricsMode="Follow",LyricsBackdrop="Follow",LyricsHighlight="Auto" }).Independent(false);
        AssertLook(migrated.LyricsMode=="Light" && migrated.LyricsHighlight=="Black" &&
            migrated.LyricsBackdrop!="Follow","migration");
        var copy=AppearanceFile.Decode(AppearanceFile.Encode(new SavedAppearance("颜色",Look)));
        AssertLook(copy.Profile==Look,"skin persistence");
        ChangeLook(before);
        Console.WriteLine("PASS skin tabs, ink, backdrop separation, cover switch, cancel, apply, migration");
    }

    private static void CheckFlowField()
    {
        var field = new Helpers.FlowBackdrop();
        field.Lights[0].Tint.Color = Color.FromArgb(205, 215, 60, 132);
        field.Lights[1].Tint.Color = Color.FromArgb(185, 60, 82, 230);
        field.Lights[2].Tint.Color = Color.FromArgb(170, 238, 143, 73);
        field.Lights[3].Tint.Color = Color.FromArgb(155, 190, 65, 215);
        const int width = Helpers.FlowBackdrop.Columns;
        const int height = Helpers.FlowBackdrop.Rows;
        foreach (var tone in new[] { Color.FromRgb(16, 12, 23), Colors.White })
        {
            field.BaseTone.Color = tone;
            int[] frame = field.PaintField().ToArray();
            AssertLook(field.PaintField().SequenceEqual(frame), "stationary flow grain changed");
            int steepest = 0;
            for (int i = width; i < width * height; i++)
            {
                for (int shift = 0; shift <= 16; shift += 8)
                {
                    int level = (frame[i] >> shift) & 255;
                    steepest = Math.Max(steepest, Math.Abs(level - ((frame[i-width] >> shift) & 255)));
                    if (i % width != 0)
                        steepest = Math.Max(steepest, Math.Abs(level - ((frame[i-1] >> shift) & 255)));
                }
            }
            AssertLook(steepest <= 5 && steepest > 0, $"flow field discontinuity {steepest}");
            field.Lights[0].Offset.X = 116;
            AssertLook(!field.PaintField().SequenceEqual(frame), "flow not following the storyboard");
            field.Lights[0].Offset.X = 0;
            field.FollowBeat(1.1, .96, 1.08, 1.04, .02);
            AssertLook(!field.PaintField().SequenceEqual(frame), "flow not following the beat");
            Console.WriteLine($"PASS Gaussian flow tone={tone} peakStep={steepest} stable grain, motion and beat");
        }
    }

    private void CheckBackdropPipeline(Action<int> pump)
    {
        CheckFlowField();
        foreach (double scale in new[]{1d, 1.25, 1.5, 1.75, 2d})
        {
            var tile = BackdropDither.ScreenBrush(new DpiScale(scale,scale));
            AssertLook(tile.IsFrozen && Math.Abs(tile.Viewport.Width*scale - BackdropDither.Size)<.001 &&
                Math.Abs(tile.Viewport.Height*scale - BackdropDither.Size)<.001, "physical dither scale");
        }
        for (int y=0; y<BackdropDither.Size; y++)
        for (int x=0; x<BackdropDither.Size; x+=4)
        {
            double row=0, col=0;
            for (int i=0;i<4;i++)
            {
                row+=BackdropDither.Threshold(x+i,y);
                col+=BackdropDither.Threshold(y,x+i);
            }
            AssertLook(row==2 && col==2, "dither drift");
        }
        AssertLook(LyricsDitherLayer.Background is ImageBrush && !LyricsDitherLayer.IsHitTestVisible,
            "stationary dither missing");
        AssertLook(VisualTreeHelper.GetParent(LyricsMeshPrevImage)==AlbumMotionPlane &&
            VisualTreeHelper.GetParent(LyricsMeshImage1)==AlbumMotionPlane, "crossfade motion mismatch");

        // Advance the production storyboard without an audio device or a network connection.
        var motion = (Storyboard)Resources["AmbientGlowStoryboard"];
        motion.Begin(this,true);
        try
        {
            var previous=Mesh1Translate.X;
            double travel=0;
            for(int i=0;i<240;i++)
            {
                motion.SeekAlignedToLastTick(this,TimeSpan.FromSeconds(i*.125),TimeSeekOrigin.BeginTime);
                if(i>0) travel+=Math.Abs(Mesh1Translate.X-previous);
                previous=Mesh1Translate.X;
                AssertLook(Math.Abs(previous)<MinWidth*(Mesh1Scale.ScaleX-1)/2 &&
                    Math.Abs(Mesh1Translate.Y)<MinHeight*(Mesh1Scale.ScaleY-1)/2, "exposed album edge");
            }
            AssertLook(travel>200 && Math.Abs(Blob4Translate.X)>1, "stationary layer");
            var other = _albumBackdrops!.Select("Artwork", false)!;
            ApplyLyricsMeshWithCrossfade(other);
            pump(Look.Transition+120);
            AssertLook(ReferenceEquals(LyricsMeshPrevImage.Source, other) && LyricsMeshImage1.Opacity==0 &&
                LyricsMeshPrevImage.Opacity==1, "crossfade did not settle");
            double Position() => LyricsMeshPrevImage.TranslatePoint(new Point(0,0),LyricsMeshLayer).X;
            motion.SeekAlignedToLastTick(this,TimeSpan.FromSeconds(4),TimeSeekOrigin.BeginTime);
            double left=Position();
            motion.SeekAlignedToLastTick(this,TimeSpan.FromSeconds(12),TimeSeekOrigin.BeginTime);
            double offset=Math.Abs(left-Position());
            AssertLook(offset>68,"visible layer lost motion");
            motion.Pause(this);
            pump(50);
            double frozen=Position();
            pump(100);
            AssertLook(Math.Abs(frozen-Position())<.01,"ambient pause");
            motion.Resume(this);
            motion.SeekAlignedToLastTick(this,TimeSpan.FromSeconds(16),TimeSeekOrigin.BeginTime);
            AssertLook(Math.Abs(frozen-Position())>20,"ambient resume");
            Console.WriteLine($"PASS visible background after crossfade: {offset:F1} DIP, 240 positions, pause/resume, 5 DPI scales");
        }
        finally
        {
            motion.Remove(this);
            ApplyLyricsMeshWithCrossfade(SelectedBackdrop,false);
        }
    }

    private static void CheckLyricTiming()
    {
        for (int i=-1;i<=10;i++)
        {
            var (travel,delay)=Helpers.LyricFollowMotion.LineTiming(i,2000);
            AssertLook(travel==600 && delay==(i+1)*50,"line order or stagger");
            var fast=Helpers.LyricFollowMotion.LineTiming(i,360);
            AssertLook(fast.Duration>0 && fast.Duration+fast.Delay<360,"fast cue overrun");
            AssertLook(Helpers.LyricFollowMotion.LineTiming(i,360,150)==fast,"wrapped fast cue overrun");
            AssertLook(Helpers.LyricFollowMotion.LineTiming(i,1170,150)==(600,delay),"no time for extra travel");
            AssertLook(Helpers.LyricFollowMotion.LineTiming(i,1240,150)==(670,delay),"wrapped cue ignored remaining time");
            AssertLook(Helpers.LyricFollowMotion.LineTiming(i,2000,150)==(750,delay),"wrapped cue travel or stagger");
            AssertLook(Helpers.LyricFollowMotion.LineTiming(i,1800,500)==(900,delay),"long translation travel cap");
            AssertLook(Helpers.LyricFollowMotion.LineTiming(i,1330,300)==(760,delay),"long translation next cue limit");
        }
        double[] reference=[0,.058,.230,.426,.597,.731,.830,.898,.940,.967,.984,.993,1];
        double error=reference.Select((x,i)=>Math.Abs(x-Helpers.LyricFollowMotion.LineTravel.GetSplineProgress(i/12d))).Max();
        AssertLook(error<.025,"line travel curve");
        foreach (int fps in new[]{30,60,120,160})
        {
            var flow=new Helpers.BackdropMotion();
            var bands=new float[128];
            for(int i=0;i<2*fps;i++) flow.Advance(bands,1d/fps);
            double low=flow.Speed;
            for(int i=1;i<=24;i++) bands[i]=.085f;
            double previous=low;
            int changes=0;
            for(int i=0;i<fps;i++)
            {
                if(flow.Advance(bands,1d/fps)) changes++;
                AssertLook(Math.Abs(flow.Speed-previous)<.14 && flow.Speed<=2.02,"ambient speed discontinuity");
                previous=flow.Speed;
            }
            AssertLook(low<.75 && previous>1.45 && changes is >0 and <=10,"ambient did not respond");
            for(int i=0;i<fps*4;i++) flow.Advance([],1d/fps);
            AssertLook(Math.Abs(flow.Speed-low)<.01,"spectrum loss");
        }
        Console.WriteLine($"PASS row stagger 50ms, reference error {error:P2}, rapid cues, spectrum response at 30/60/120/160Hz");
    }

    private static void CheckWordLift(Helpers.KaraokeText text)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        // Measure the first glyph on the real WPF surface, including the
        // fractional-pixel translation and a seek back to the beginning.
        double Centroid(double ms)
        {
            text.ShowPosition(ms);
            int w=(int)(text.FontSize*3.8), h=(int)Math.Ceiling(text.ActualHeight*4);
            var bitmap=new RenderTargetBitmap(w,h,384,384,PixelFormats.Pbgra32);
            bitmap.Render(text);
            var bytes=new byte[w*h*4];
            bitmap.CopyPixels(bytes,4*w,0);
            double weight=0, moment=0;
            for(int p=3;p<bytes.Length;p+=4)
            {
                weight+=bytes[p];
                moment+=bytes[p]*(p/4/w);
            }
            return moment/weight/4;
        }
        double baseline=Centroid(2000);
        var heights=new[]{2150,2450,2950,3550,3940,2000}.Select(ms=>(baseline-Centroid(ms))/text.FontSize).ToArray();
        Console.WriteLine("Rendered word lift (em) "+string.Join(", ",heights.Select(h=>h.ToString("F4"))));
        AssertLook(heights[0] < heights[1] && heights[1] < heights[2] &&
            Math.Abs(heights[1]-.034)<.009 && Math.Abs(heights[3]-6d/88)<.006 &&
            Math.Abs(heights[4]-heights[3])<.001 && Math.Abs(heights[5])<.001,"word lift, hold or seek");
        text.ShowPosition(3940);
    }

    private void CheckAlbumLayers(Action<string> shot, Action<int> pump, Func<FrameworkElement,Color> sample)
    {
        static BitmapSource Album(bool ramp)
        {
            const int n = 400;
            var data = new byte[n*n*4];
            for (int y=0;y<n;y++)
            for (int x=0;x<n;x++)
            {
                int i = (y*n+x)*4;
                if (ramp)
                {
                    byte g = (byte)(15+x*49/(n-1));
                    data[i] = data[i+1] = data[i+2] = g;
                }
                else
                {
                    var c = Color.FromRgb((byte)(17+y*.54), (byte)(53+y*.27), (byte)(105+y*.1));
                    if (y>152) c = Color.FromRgb(244,148,103);
                    if ((x-248)*(x-248)+(y-195)*(y-195)<52*52) c = Color.FromRgb(255,240,178);
                    if (y>184+x*.32+44*Math.Sin(x*.02)) c = Color.FromRgb(34,95,130);
                    if (y>203+(400-x)*.27+28*Math.Cos(x*.015)) c = Color.FromRgb(24,48,84);
                    if (y>293) c = Color.FromRgb(50,125,157);
                    if (y>293 && y%9<4 && Math.Abs(248-x)<(y-255)*.5+17*Math.Cos(y)) c = Color.FromRgb(255,186,118);
                    if (y>323+x*.21 || y>367+(400-x)*.2) c = Color.FromRgb(12,31,62);
                    data[i]=c.B; data[i+1]=c.G; data[i+2]=c.R;
                }
                data[i+3]=255;
            }
            var b = BitmapSource.Create(n,n,96,96,PixelFormats.Bgra32,null,data,n*4);
            b.Freeze();
            return b;
        }
        void SetAlbum(BitmapSource source)
        {
            BigCoverImage.Source = source;
            var work = UseCoverPaletteAsync(source, ++_artworkGeneration,false,default);
            for(int i=0;i<120 && !work.IsCompleted;i++) pump(20);
            AssertLook(work.IsCompletedSuccessfully,"album background loading");
            pump(460);
        }
        var saved = Look;
        var artist = BigCoverImage.Source;
        var match = LyricsMatchBtn.Visibility;
        var enabled = _settings.DesktopLyricsOnMinimize;
        LyricsMatchBtn.Visibility=Visibility.Visible;
        _settings.DesktopLyricsOnMinimize=false;
        UpdateDesktopLyricsToggleVisual();
        _activeLyricIndex=1;
        _wordClock.Sync(3350,false);
        RefreshLyricDepth();
        SetAlbum(Album(false));
        foreach(var bg in new[]{"Classic","CinematicCover","Artwork"})
        {
            ChangeLook(saved with { LyricsBackdrop=bg, LyricsMode="Dark", LyricsHighlight="White" });
            pump(220);
            AssertLook(LyricsMeshLayer.IsVisible && ReferenceEquals(LyricsMeshImage1.Source,SelectedBackdrop),"correct image "+bg);
            if (bg=="Classic")
            {
                AssertLook(SelectedBackdrop is { IsFrozen:true, PixelWidth:512, PixelHeight:512 } &&
                    SelectedBackdrop != _albumBackdrops?.Select("CinematicCover",false),"legacy texture");
                SetAlbum(Album(false));
                AssertLook(SelectedBackdrop?.PixelWidth==512,"classic after switching cover");
                CheckBackdropPipeline(pump);
                Console.WriteLine("PASS classic lyrics texture, preview, cover changes and independent home theme");
            }
            shot("album-"+bg);
        }
        ChangeLook(saved with { LyricsBackdrop="Artwork", LyricsMode="Light", LyricsHighlight="Cover" });
        pump(240);
        CheckCompactLyrics(pump, shot);
        foreach (bool light in new[] {false,true})
        {
            var restore=Look;
            ChangeLook(restore with { Mode=light ? "Dark" : "Light", LyricsMode=light ? "Light" : "Dark", Glass="High" });
            pump(260);
            ToggleQualityMenu(BigQualityBadge, MusicSource.Netease);
            pump(315);
            AssertLook(_qualityLight == light && QualityReflection.Visual == ImmersiveLyricsLayer &&
                       QualityTint.Background is SolidColorBrush tint && (tint.Color.R>128)==light,
                       $"independent lyrics quality palette expected={light} menu={_qualityLight} color={QualityTint.Background} active={_qualityAnchor != null}");
            CheckQualityOptions(MusicSource.Netease);
            shot(light ? "lyrics-quality-light" : "lyrics-quality-dark");
            CloseQualityMenu();
            pump(220);
            foreach (var popup in new[]{LyricTimingPopup, SweepPopup, LyricsMatchPopup})
            {
                popup.IsOpen = true;
                pump(90);
                AssertLook(popup.Child is Border { Background: SolidColorBrush menu } && (menu.Color.R>128)==light,
                    "lyric popup contrast " + popup.Name);
                popup.IsOpen=false;
            }
            ChangeLook(restore);
            pump(240);
        }
        var active=(FrameworkElement)LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(1);
        var glyph=FindDescendant<CloudLitePlayer.Helpers.KaraokeText>(active)!;
        var painted=sample(glyph);
        AssertLook(_lyricAlbumColor is Color ink && Math.Abs(painted.R-ink.R)<4 &&
            Math.Abs(painted.G-ink.G)<4 && Math.Abs(painted.B-ink.B)<4,"album RGB on actual sung glyph");
        Console.WriteLine($"PASS album pixel {_lyricAlbumColor} to rendered glyph {painted}");
        shot("album-ink");
        foreach(bool on in new[]{true,false})
        {
            _settings.DesktopLyricsOnMinimize=on;
            UpdateDesktopLyricsToggleVisual();
            pump(50);
            AssertLook(DesktopLyricsToggleBtn.IsVisible && LyricsDesktopScreenActive.IsVisible == on &&
                       LyricsDesktopScreenOutline.IsVisible != on, "desktop icon in playback controls");
            LyricsOptions_Click(LyricsOptionsButton, new RoutedEventArgs());
            pump(80);
            AssertLook(DesktopLyricsLockBtn.IsVisible == on && LyricsMatchBtn.IsVisible && SweepButton.IsVisible, "lyrics options");
            CloseLyricsOptions();
        }
        Console.WriteLine("PASS lyric toolbar on and off, two album textures");
        double savedW=Width, savedH=Height;
        Width=2020; Height=1180;
        ImmersiveBackdropHost.Width=1920;
        ImmersiveBackdropHost.Height=1080;
        pump(100);
        SetAlbum(Album(true));
        foreach(var bg in new[]{"Classic","CinematicCover","Artwork"})
        foreach(var tone in new[]{"Dark","Light"})
        {
            if (bg=="Classic" && tone=="Light") continue;
            ChangeLook(saved with { LyricsBackdrop=bg, LyricsMode=tone });
            pump(210);
            int width=(int)ImmersiveBackdropHost.ActualWidth, height=(int)ImmersiveBackdropHost.ActualHeight;
            var frame = new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
            frame.Render(ImmersiveBackdropHost);
            var px = new byte[width*height*4];
            frame.CopyPixels(px,width*4,0);
            // Long flat runs and abrupt column-to-column steps are both visible as bands.
            int equal=0, samples=0, bigSteps=0;
            double peak=0,prev=0,min=255,max=0;
            for (int x=50;x<width-50;x++)
            {
                double sum=0;
                for(int y=height/2-80;y<height/2+80;y++)
                {
                    int i=(y*width+x)*4;
                    if (px[i+3]<250) throw new InvalidDataException($"clipped backdrop at {x},{y}");
                    if(px[i+1]==px[i-3]) equal++;
                    sum+=px[i+1];
                    samples++;
                }
                var mean=sum/160;
                if(x>50)
                {
                    var step=Math.Abs(mean-prev);
                    peak=Math.Max(peak,step);
                    if(step>.60) bigSteps++;
                }
                min=Math.Min(min,mean);
                max=Math.Max(max,mean);
                prev=mean;
            }
            AssertLook(width==1920 && height==1080 && max-min>3 && bigSteps<3, "smooth non-flat ramp "+bg+tone+" "+bigSteps+" "+(max-min));
            Console.WriteLine($"ramp {bg} {tone} {width}x{height} range={max-min:F2} equal={equal*100d/samples:F1}% steps={bigSteps} peak={peak:F3}");
        }
        Width=savedW;Height=savedH;
        ImmersiveBackdropHost.ClearValue(WidthProperty);
        ImmersiveBackdropHost.ClearValue(HeightProperty);
        _settings.DesktopLyricsOnMinimize=enabled;
        UpdateDesktopLyricsToggleVisual();
        LyricsMatchBtn.Visibility=match;
        BigCoverImage.Source=artist;
        ClearArtworkPalette();
        ChangeLook(saved);
        pump(180);
    }


    internal void TestAppearance(string dir)
    {
        Loaded -= MainWindow_Loaded;
        _fullscreenWatchTimer.Stop();
        ShowActivated = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -15000; Top = -15000;
        Width = 1160; Height = 740;
        Show();
        void Pump(int ms = 40)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (_,_) => {timer.Stop();frame.Continue=false;};
            timer.Start();
            Dispatcher.PushFrame(frame);
            UpdateLayout();
        }
        void Shot(string file)
        {
            var bmp = new RenderTargetBitmap((int)RootGrid.ActualWidth,(int)RootGrid.ActualHeight,96,96,PixelFormats.Pbgra32);
            bmp.Render(RootGrid);
            using var stream=File.Create(Path.Combine(dir,file+".png"));
            var enc=new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            enc.Save(stream);
        }
        Pump(160);
        var start = Look;
        AssertLook(start.Mode=="Dark" && start.Graphite && start.Glass=="High" && start.LyricsBackdrop=="DominantBlur", "legacy migration");
        foreach (var preset in new[]{"Porcelain","RosePaper","PureBlack","Dynamic","Carbon","DynamicLight"})
        {
            ApplyThemePreset(preset);
            AssertLook(Look.Glass==start.Glass && Look.LyricsBackdrop==start.LyricsBackdrop, "preset changed independent fields");
        }
        var w = new SavedAppearance("本地外观",Look with { Motion=true, Accent="#1188AA", LyricsHighlight="#CC3300", Background="Image" });
        byte[] json=AppearanceFile.Encode(w);
        AssertLook(AppearanceFile.Decode(json)==w,"round trip");
        string payload=Encoding.UTF8.GetString(json);
        foreach(string bad in new[]{payload.Replace("\"Format\": 1","\"Format\": 3"),payload.Replace("\"Format\": 1","\"Format\": 1, \"Format\": 1"),
            payload.Replace("\"Profile\": {","\"Profile\": { \"WallpaperPath\": \"D:\\\\private.jpg\","),
            payload.Replace("#1188AA","xx"),payload.Replace("\"Speed\": 100","\"Speed\": 333"),
            new string('1',16385),"null","[]","{}"})
        {
            bool rejected=false;
            try { AppearanceFile.Decode(Encoding.UTF8.GetBytes(bad)); }
            catch (Exception e) when(e is JsonException or InvalidDataException){ rejected=true; }
            AssertLook(rejected,"accepted invalid input "+bad[..Math.Min(35,bad.Length)]);
        }
        var saved=Look;
        AddLook(w,true);AddLook(w,true);
        AssertLook(_settings.AppearanceLibrary.Count==2 && _settings.AppearanceLibrary[1].Name!=w.Name && Look==saved,"import affected active data");
        var emojiName = new string('曲', 24) + "🎧";
        _settings.AppearanceLibrary.Add(w with { Name = emojiName });
        AssertLook(AvailableName(emojiName)==emojiName+" (2)" &&
            AvailableName(new string('歌',29)+"🎧")==new string('歌',29) &&
            TextLimits.Prefix("a👩‍🎤b", 4) == "a" && TextLimits.Prefix("ae\u0301", 2) == "a",
            "truncating a duplicate name split a text element");
        _settings.AppearanceLibrary.RemoveAt(_settings.AppearanceLibrary.Count-1);
        Console.WriteLine("PASS migration, previews, JSON, invalid input, duplicate import safety and Unicode text limits");
        void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,b));
        UndoAppearance(this,new RoutedEventArgs());
        AssertLook(Look==start,"undo");
        var normal = new AppearanceProfile { Glass="High", Motion=true, Background="Flow", Accent="#FA2D48", LyricsMode="Light" };
        ChangeLook(normal);
        Pump(330);
        CheckMiniCredits(ms=>Pump(ms));
        foreach(var width in new[]{920,1060,1160,1640})
        {
            Width=width;
            UpdateTopBarCompactLayout();
            UpdateFullscreenProportions();
            Pump(70);
            var playerHostSlot = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(TopPlayerBarHost);
            AssertLook(TopPlayerBarHost.ActualWidth <= playerHostSlot.Width + 1, "player pill clipped by layout slot");
            Point At(FrameworkElement b) => b.TranslatePoint(new Point(b.ActualWidth/2,b.ActualHeight/2),NormalPlayerControls);
            foreach(var c in new FrameworkElement[]{MiniCoverImage,MiniTitleText,CurrentTimeText,TotalTimeText,LyricsEntry})
                AssertLook(IsLyricsEntry(At(c)),c.Name+" must open lyrics");
            foreach(var c in new FrameworkElement[]{PlayPauseBtn,MiniProgressTrack,MuteBtn,MiniExclusiveButton,MiniQualityBadge,MiniDesktopLyricsButton,MiniAddBtn,QueueBtn})
                AssertLook(!IsLyricsEntry(At(c)),c.Name+" forbidden");
            AssertLook(MiniProgressTrack.ActualWidth>=160 && MiniTransport.ActualWidth+MiniActions.ActualWidth+LyricsEntry.ActualWidth<=NormalPlayerControls.ActualWidth+1,"control overlap");
            AssertLook(CurrentTimeText.FontSize >= 12 && TotalTimeText.FontSize == CurrentTimeText.FontSize &&
                MiniProgressFill.Height == 5 && MiniProgressTrack.ActualHeight >= 9 &&
                MiniProgressTrack.Children[0] is Border rail && rail.ActualHeight == MiniProgressFill.ActualHeight,
                "mini time and progress geometry");
            foreach (double fraction in new[] { 0, .25, .5, .9, 1 })
                AssertLook(Math.Abs(Helpers.TransportFill.PointerRatio(MiniProgressTrack,
                    MiniProgressTrack.ActualWidth * fraction) - fraction) < .0001, "mini seek mapping");
            Click(MuteBtn);
            Pump(55);
            AssertLook(VolumeCard.IsVisible && VolumeSlider.ActualHeight>100 && _volumeBounds.Top>0 && _volumeBounds.Right<ActualWidth,"popup bounds");
            VolumeSlider.Value=.36;
            AssertLook(Math.Abs(_player.Volume-.36)<.001 && Math.Abs(BigVolumeSlider.Value-.36)<.001 && VolumePercent.Content.ToString()!.Contains("36"),"volume sync");
            Console.WriteLine($"PASS {width} rail {MiniProgressTrack.ActualWidth} volume {VolumeSlider.ActualHeight}");
            if(width==1160) Shot("player");
            Click(MuteBtn);
            AssertLook(!VolumeCard.IsVisible && VolumeReflection.Visual==null,"popup leaked");
        }
        Width=1160;
        Pump();
        CheckTransportAndScroll(Shot,ms=>Pump(ms),Click,dir);
        void TestExclusive(Button button, bool want)
        {
            AssertLook(!_player.IsPlaying, "test must run without playback");
            Click(button);
            for(int spin=0; spin<60 && !button.IsEnabled; spin++) Pump(30);
            AssertLook(button.IsEnabled && _player.ExclusiveRequested==want && !_player.ExclusiveActive &&
                       AudioHint.IsVisible && AudioHintText.Text.Contains(want?"待机":"关闭"),"idle exclusive status "+AudioHintText.Text);
            ClosePlayerFlyouts();
        }
        TestExclusive(MiniExclusiveButton, true);
        TestExclusive(MiniExclusiveButton, false);
        Console.WriteLine("PASS idle exclusive toggle on home");
        // Exercise the skin entry and buttons through the same WPF routes as clicks.
        CheckSkins(Shot, ms=>Pump(ms), Click);
        foreach(var m in new[]{"Light","Dark","System"})
        foreach(var bg in new[]{"Solid","Diffuse","Flow","Image","Artwork"})
        foreach(var g in new[]{"Off","Standard","High"})
        {
            ChangeLook(normal with { Mode=m,Glass=g,Background=bg, Accent="Cover", Blur=80, Rim=130, Tint="Cover" });
            var accentColor = ((System.Windows.Media.SolidColorBrush)FindResource("ThemeAccentBrush")).Color;
            AssertLook(Application.Current.Resources.MergedDictionaries.Count(d => d.Contains("ThemeAccentBrush")) == 1 &&
                Resources.MergedDictionaries.Count(d => d.Contains("GlassDitherVisibility")) == 1 &&
                Resources.MergedDictionaries.Count(d => d.Contains("LyricInk")) == 1, "palette replacement leaked dictionaries");
            foreach (var key in new[] { "ThemePlayingFill", "ThemePlayingEdge", "ThemeCardHoverEdge" })
            {
                var tint = ((System.Windows.Media.SolidColorBrush)FindResource(key)).Color;
                AssertLook((tint.R, tint.G, tint.B) == (accentColor.R, accentColor.G, accentColor.B), "track tint " + key);
            }
            AssertLook((ShellAmbientSurfaceHost.Visibility==Visibility.Visible)==(bg!="Solid"),"glass coupled to background");
            AssertLook((ShellDitherLayer.Visibility==Visibility.Visible)==(bg!="Solid"),"shell dither "+bg);
            AssertLook((Visibility)FindResource("GlassDitherVisibility")== (g=="Off"? Visibility.Collapsed : Visibility.Visible), "glass dither "+g);
            AssertLook(FlowDrift.HasAnimatedProperties==(SystemParameters.ClientAreaAnimation && (bg is "Diffuse" or "Flow" or "Artwork")), "home motion "+bg);
        }
        _settings.WallpaperPath=Path.Combine(dir,"settings.png");
        ChangeLook(normal with { Background="Image" });
        for (int i=0;i<35 && LocalWallpaper.Source==null;i++) Pump(80);
        Console.WriteLine($"wallpaper {WallpaperLabel.Text} {Look.Background} gen={_wallpaperGeneration}");
        AssertLook(LocalWallpaper.Source!=null, "wallpaper loading");
        ChangeLook(normal);Pump(80);
        AssertLook(LocalWallpaper.Source==null,"wallpaper release");
        Console.WriteLine("PASS 45 theme combinations and wallpaper");
        // Exercise the real lyrics template with synthetic, time-aligned words.
        _lyrics = Enumerable.Range(0,8).Select(i => new LyricLine
        {
            Time=TimeSpan.FromSeconds(i*2), Text="风吹过了海岸",
            Translation="示例译文", Romanization="Sample",
            Words=i==3 ? Array.Empty<LyricWord>() : i==5 ? [new LyricWord(0,6,10000,1800)]
                : Enumerable.Range(0,6).Select(k=>new LyricWord(k,1,i*2000+300*k,300)).ToArray()
        }).ToList();
        BindLyricsToVisualTree();
        ImmersiveLyricsLayer.Visibility=Visibility.Visible;
        ImmersiveLyricsLayer.Opacity=1;
        LyricsLayerTranslate.Y=0;
        _isLyricsViewOpen=true;
        MainShellGrid.Visibility=Visibility.Hidden;
        BigTitleText.Text="晴空";
        BigProgressFill.SetRatio(.42);
        _lyrics[1].IsActive=true;
        _lyrics[1].ShowRomanization=true;

        Pump(350);
        CheckLyricTiming();
        CheckAlbumLayers(Shot, ms=>Pump(ms), glyph=>SampleGlyph(glyph));
        // Inspect actual rendered glyph pixels. Test both QRC and plain LRC at the cue boundary.
        static Color SampleGlyph(FrameworkElement text, bool lastGlyph = false)
        {
            int width=(int)Math.Ceiling(text.ActualWidth), height=(int)Math.Ceiling(text.ActualHeight);
            var bitmap=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
            bitmap.Render(text);
            var bytes=new byte[width*height*4];
            bitmap.CopyPixels(bytes,4*width,0);
            int p=0, minX=0;
            if(lastGlyph)
            {
                int right=0;
                for(int i=0;i<bytes.Length;i+=4)
                    if(bytes[i+3]>10) right=Math.Max(right,(i/4)%width);
                minX=Math.Max(0,right-8);
            }
            for (int i=0;i<bytes.Length;i+=4)
                if ((i/4)%width>=minX && bytes[i+3]>bytes[p+3]) p=i;
            int a=bytes[p+3];
            AssertLook(a>10,"no lyric glyph pixels");
            byte Channel(int offset) => (byte)Math.Min(255,(bytes[p+offset]*255+a/2)/a);
            return Color.FromArgb((byte)a,Channel(2),Channel(1),Channel(0));
        }
        static int Delta(Color a, Color b) => Math.Max(Math.Abs(a.R-b.R),Math.Max(Math.Abs(a.G-b.G),Math.Abs(a.B-b.B)));
        foreach (bool light in new[] { false, true })
        {
            var amber=RestingInk(Color.FromRgb(105,52,15),light);
            var ocean=RestingInk(Color.FromRgb(15,52,105),light);
            var flat=RestingInk(Color.FromRgb(40,40,40),light);
            AssertLook(amber.R>amber.B && ocean.B>ocean.R && flat.R==flat.G && flat.G==flat.B,
                "wrong neutral hue");
            AssertLook(Math.Abs(InkLuminance(amber)-InkLuminance(ocean))<.045 &&
                (light ? flat.R<110 : flat.R>140),"neutral contrast drift");
        }
        Helpers.KaraokeText RowInk(int i) => FindDescendant<Helpers.KaraokeText>(
            (FrameworkElement)LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(i))!;
        if(SystemParameters.ClientAreaAnimation && _settings.EnableLyricBlur)
        {
            _activeLyricIndex=1;
            _wordClock.Sync(2900,false);
            RefreshLyricDepth();
            Pump(90);
            double oldRadius=RowInk(2).FocusRadius;
            double farRadius=RowInk(3).FocusRadius;
            _activeLyricIndex=2;
            _wordClock.Sync(4000,false);
            RefreshLyricDepth(1);
            Pump(150);
            double incoming=RowInk(2).FocusRadius, outgoing=RowInk(1).FocusRadius;
            Pump(115);
            double later=RowInk(2).FocusRadius;
            AssertLook(RowInk(3).FocusRadius < farRadius && RowInk(3).FocusRadius > _lyrics[3].BlurRadius,
                "blurred rows must still interpolate during the wave");
            AssertLook(oldRadius>incoming && incoming>later && later>0 && outgoing>0 &&
                RowInk(1).FocusRadius>outgoing,"missing continuous focus");
            Pump(290);
            AssertLook(RowInk(2).FocusRadius==0 && RowInk(1).FocusRadius==_lyrics[1].BlurRadius &&
                RowInk(3).FocusRadius==_lyrics[3].BlurRadius,"focus not settled");
            Console.WriteLine($"PASS smooth focus {oldRadius:F2} -> {incoming:F2} -> {later:F2} -> 0, outgoing={outgoing:F2}");
            _activeLyricIndex=3;
            RefreshLyricDepth(2);
            Pump(140);
            _activeLyricIndex=1;
            RefreshLyricDepth();
            Pump(20);
            AssertLook(RowInk(1).FocusRadius==0 && RowInk(3).FocusRadius==_lyrics[3].BlurRadius,"focus held after seek");
            _activeLyricIndex=2;
            RefreshLyricDepth(1);
            Pump(15);
            _activeLyricIndex=3;
            RefreshLyricDepth();
            Pump(200);
            AssertLook(RowInk(3).FocusRadius==0, "late background focus overrode seek");
        }
        void CheckRelease(int i, string color, string mode)
        {
            ChangeLook(normal with { LyricsMode=mode, LyricsHighlight=color, LyricsBackdrop="CinematicCover" });
            _activeLyricIndex=i;
            _wordClock.Sync(i*2000+1940,false);
            RefreshLyricDepth();
            Pump(110);
            var row=(FrameworkElement)LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(i);
            var text=FindDescendant<CloudLitePlayer.Helpers.KaraokeText>(row)!;
            var accent=((SolidColorBrush)FindResource("LyricHighlight")).Color;
            if(i==1 && color=="#28D5FE") CheckWordLift(text);
            var before=SampleGlyph(text);
            _wordClock.Sync((i+1)*2000,false);
            _activeLyricIndex=i+1;
            RefreshLyricDepth(i);
            Pump(16);
            var boundary=SampleGlyph(text);
            Pump(63);
            var fading=SampleGlyph(text);
            Pump(380);
            var after=SampleGlyph(text);
            var ink=_wordClock.RestingBrush.Color;
            Console.WriteLine($"Cue {i} {mode} expected {accent}, sung {before}, first {boundary}, fading {fading}, settled {after}");
            AssertLook(Delta(before,accent)<8 && Delta(after,ink)<8, "active and neutral colours");
            AssertLook(Delta(boundary,accent)<12 && Delta(fading,accent)<25, "lyric colour flash at deactivation");
        }
        CheckRelease(1,"#28D5FE","Dark");
        CheckRelease(3,"#FF86AE","Dark");
        CheckRelease(1,"#1755BA","Light");
        CheckRelease(3,"Auto","Dark");
        // Simulate a cue change half-way through a word-timed line.
        ChangeLook(normal with { LyricsMode="Dark", LyricsHighlight="#28D5FE" });
        _activeLyricIndex=1;
        _wordClock.Sync(2580,false);
        RefreshLyricDepth();
        Pump(90);
        var partialRow=(FrameworkElement)LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(1);
        var partialText=FindDescendant<CloudLitePlayer.Helpers.KaraokeText>(partialRow)!;
        var prefix=SampleGlyph(partialText);
        var unsung=SampleGlyph(partialText,true);
        var pastTone=SampleGlyph(RowInk(0));
        var futureTone=SampleGlyph(RowInk(2));
        Console.WriteLine($"TONE unsung={unsung} past={pastTone} future={futureTone} shared={_wordClock.RestingBrush.Color}");
        AssertLook(Delta(unsung,pastTone)<8 && Delta(unsung,futureTone)<8 && Delta(prefix,unsung)>35,
            "three resting colours differ or active text not distinct");
        _activeLyricIndex=2;
        RefreshLyricDepth(1);
        Pump(18);
        AssertLook(Delta(prefix,SampleGlyph(partialText))<10,"overlapping cue");
        var tail=SampleGlyph(partialText,true);
        AssertLook(tail.A>230 && Delta(tail,_wordClock.RestingBrush.Color)<8 && Math.Abs(unsung.A-tail.A)<15 && Delta(tail,unsung)<10,"unsung tail flashed");
        _activeLyricIndex=1;
        _wordClock.Sync(3900,false);
        RefreshLyricDepth(2);
        Pump(50);
        ChangeLook(Look with { LyricsHighlight="#FF86AE" });
        Pump(400);
        AssertLook(Delta(SampleGlyph(partialText),Color.FromRgb(255,134,174))<8,"old animation recoloured replay");
        Console.WriteLine("PASS overlapping lyrics, rapid reactivation and palette change");
        ChangeLook(Look with { LyricsHighlight="White" });
        _activeLyricIndex=5;
        _wordClock.Sync(10580,false);
        RefreshLyricDepth();
        Pump(100);
        var groupedRow=(FrameworkElement)LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(5);
        var grouped=FindDescendant<Helpers.KaraokeText>(groupedRow)!;
        var stillDim=SampleGlyph(grouped,true);
        _activeLyricIndex=6;
        RefreshLyricDepth(5);
        Pump(22);
        AssertLook(stillDim.A>230 && Delta(stillDim,_wordClock.RestingBrush.Color)<8 && Math.Abs(SampleGlyph(grouped,true).A-stillDim.A)<15,
            "grouped unsung characters flashed on a neutral highlight");
        Console.WriteLine("PASS grouped words and neutral transition");
        ChangeLook(normal with { Mode="Light", LyricsMode="Light", LyricsBackdrop="Solid", LyricsHighlight="#0057AD" });
        AssertLook(((SolidColorBrush)FindResource("LyricHighlight")).Color==FromHex("#0057AD"),"literal hex");
        var homeLook=Look;
        Click(ClassicLyricsButton);
        var classic=homeLook with { LyricsMode="Dark", LyricsBackdrop="Classic", LyricsHighlight="White" };
        AssertLook(Look==classic && ((SolidColorBrush)FindResource("LyricHighlight")).Color==Colors.White,"restore only classic lyric appearance");
        Click(DefaultLyricsButton);
        AssertLook(Look==(classic with { LyricsBackdrop="CinematicCover" }),"modern soft preset still available");
        Click(ClassicLyricsButton);
        var stored = System.Text.Json.JsonSerializer.Deserialize<AppearanceProfile>(
            System.Text.Json.JsonSerializer.Serialize(Look));
        AssertLook(stored==classic && stored.Valid() && stored.Independent(true)==classic,"classic persisted");
        foreach(var skin in new[]{"PureBlack","Porcelain","DynamicLight"})
        {
            ApplyThemePreset(skin);
            AssertLook(!LyricsAreLight && IsCoverBlurBackdrop &&
                ((SolidColorBrush)FindResource("LyricHighlight")).Color==Colors.White,"independent classic lyrics");
        }
        Console.WriteLine("PASS classic white and dark blurred cover independent of three home themes");
        _activeLyricIndex=1;
        _wordClock.Sync(3150,false);
        RefreshLyricDepth();
        Pump(50);
        foreach(var tone in new[]{"Light","Dark","Follow"})
        foreach(var bg in new[]{"Solid","CinematicCover","DominantBlur","Artwork","Follow"})
        {
            ChangeLook(normal with { LyricsMode=tone, LyricsBackdrop=bg, LyricsHighlight="Accent" });
            var c=((SolidColorBrush)FindResource("LyricInk")).Color;
            AssertLook(LyricsAreLight== (c.R<100),"lyrics contrast");
        }
        foreach(var width in new[]{920,1160,1920})
        {
            Width=width;Height=width==920?600:width==1160?740:1080;
            UpdateFullscreenProportions();
            Pump(100);
            var pt=BigLikeBtn.TranslatePoint(new Point(),BigCollectBtn);
            AssertLook(Math.Abs(pt.X + BigLikeBtn.ActualWidth) < 1, "like directly before plus");
            AssertLook(BigLikeBtn.IsVisible && pt.X<0 && Math.Abs(pt.Y)<1, "like next to song menu");
            FrameworkElement[] badges = [LyricsExclusiveButton, BigQualityBadge, CoverCommentsButton, DesktopLyricsToggleBtn];
            for (int i = 0; i < badges.Length; i++)
            {
                var offset = badges[i].TranslatePoint(new Point(), badges[0]);
                AssertLook(badges[i].IsVisible && badges[i].RenderSize == badges[0].RenderSize &&
                    Math.Abs(offset.Y) < 1 && Math.Abs(offset.X - i * badges[0].ActualWidth) < 1, "lyrics badge row " + badges[i].Name);
            }
            AssertLook(LyricsOptionsButton.Background is SolidColorBrush { Color.A: 0 }, "lyrics options transparent at rest");
            var volumeIcons = ((Grid)BigVolumeArea.Child).Children.OfType<System.Windows.Shapes.Path>().ToArray();
            AssertLook(volumeIcons.Length == 2 && volumeIcons.All(icon =>
                Math.Abs(icon.TranslatePoint(new Point(0, icon.ActualHeight / 2), BigVolumeSlider).Y
                    - BigVolumeSlider.ActualHeight / 2) <= 0.51), "inline volume icons centered");
            var end=BigVolumeArea.TranslatePoint(new Point(0,BigVolumeArea.ActualHeight),this);
            AssertLook(BigVolumeSlider.IsVisible && BigVolumeSlider.Orientation == Orientation.Horizontal &&
                BigVolumeSlider.ActualWidth>150 && end.Y<=ActualHeight && !VolumeCard.IsVisible,"inline lyrics volume "+end);
            BigVolumeSlider.Value=.61;
            AssertLook(Math.Abs(VolumeSlider.Value-.61)<.001 && Math.Abs(_player.Volume-.61)<.001,"lyrics to main");
            var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount,120)
                { RoutedEvent = Mouse.PreviewMouseWheelEvent };
            BigVolumeSlider.RaiseEvent(wheel);
            AssertLook(wheel.Handled && BigVolumeBadge.Text=="63" && Math.Abs(VolumeSlider.Value-.63)<.001 &&
                Math.Abs(BigVolumeSlider.Value-.63)<.001 && !VolumeCard.IsVisible,"lyrics wheel");
            MuteBtn_Click(VolumePercent,new RoutedEventArgs());
            AssertLook(VolumeSlider.Value==0 && BigVolumeSlider.Value==0 && _player.IsMuted,"mute");
            MuteBtn_Click(VolumePercent,new RoutedEventArgs());
            AssertLook(Math.Abs(BigVolumeSlider.Value-.63)<.001 && !_player.IsMuted,"restore audio");
            Pump(190);
            if (width==1160) Shot("lyrics");
            ShowAudioHint(LyricsExclusiveButton,"独占待机 · 播放时启用",280);
            AssertLook(AudioHint.IsVisible && !AudioHint.IsHitTestVisible,"audio hint");
            ClosePlayerFlyouts();
        }
        TestExclusive(LyricsExclusiveButton,true);
        TestExclusive(LyricsExclusiveButton,false);
        Console.WriteLine("PASS idle exclusive toggle in lyrics");
        Width=1160;Height=740;
        ChangeLook(normal with { LyricsMode="Dark", LyricsHighlight="#70E2F9", LyricsBackdrop="Solid" });
        Pump(280);
        Shot("dark-lyrics");

        CloseLyricsView_Click(this,new RoutedEventArgs()); Pump(800);
        AssertLook(MainShellGrid.IsVisible && !_isLyricsViewOpen && !VolumeCard.IsVisible,"closing lyrics");
        var latencies=new List<double>();
        for(int i=0;i<24;i++)
        {
            var tick=Stopwatch.GetTimestamp();
            Click(MuteBtn);
            UpdateLayout();
            latencies.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
            AssertLook(VolumeCard.IsVisible && _volumeAnchor == MuteBtn, $"volume failed to open {i}");
            string? closedBy = null;
            void CaptureClose(object sender, DependencyPropertyChangedEventArgs e)
            {
                if (e.NewValue is false) closedBy ??= Environment.StackTrace;
            }
            VolumeCard.IsVisibleChanged += CaptureClose;
            try { Pump(24); }
            finally { VolumeCard.IsVisibleChanged -= CaptureClose; }
            AssertLook(VolumeCard.IsVisible && _volumeAnchor == MuteBtn,
                $"volume interrupted before second click {i}, active={IsActive}, anchor={_volumeAnchor?.Name}, closed by {closedBy}");
            Click(MuteBtn);
            AssertLook(!VolumeCard.IsVisible && VolumeReflection.Visual==null,"close during animation");
        }
        latencies.Sort();
        Console.WriteLine($"WPF volume open + layout n=24 median={latencies[12]:0.00}ms p95={latencies[22]:0.00}ms max={latencies[^1]:0.00}ms");
        for(int i=0;i<4;i++)
        {
            OpenLyricsView_Click(this,new RoutedEventArgs());
            Pump(i==3?760:95);
            if (i == 3) AssertLook(MainShellGrid.CacheMode == null, "release home cache after opening");
            CloseLyricsView_Click(this,new RoutedEventArgs());
            Pump(i==3?760:120);
        }
        AssertLook(MainShellGrid.IsVisible && !_isLyricsViewOpen && !ImmersiveLyricsLayer.IsVisible && !VolumeCard.IsVisible,"transition");
        AssertLook(MainShellGrid.CacheMode == null && _lyricsShellCache == null, "release home cache after reversed transitions");
        Console.WriteLine("PASS rapid switching, animated close and home cache release");

        // Simulate a partly prepared queue at exactly the point of lyric entry.
        // It must neither expand synchronously nor stay height-limited on return.
        if (FastForeground && !_settings.UltraLowMemoryMode)
        {
            _queueWarmup?.Stop();
            EndQueueFill();
            QueueOverlay.Visibility = Visibility.Hidden;
            BeginQueueFill();
            var pausedFill = _queueFillTimer;
            OpenLyricsView_Click(this, new RoutedEventArgs());
            Pump(450);
            AssertLook(pausedFill != null && !pausedFill.IsEnabled && QueueListBox.MaxHeight == 56 &&
                _queueFillTimer == pausedFill, "hidden queue expanded during lyric entry");
            CloseLyricsView_Click(this, new RoutedEventArgs());
            Pump(340);
            AssertLook(_lyricsBound && ReferenceEquals(LyricsItemsControl.ItemsSource, _lyrics) &&
                _initialLyricPlacement && !_wordClock.IsRendering, "warm exit lost the viewport or kept animating");
            for (int i = 0; i < 40 && _queueFillTimer != null; i++) Pump(50);
            AssertLook(_queueFillTimer == null && double.IsPositiveInfinity(QueueListBox.MaxHeight),
                "queue did not complete after closing lyrics");
            Console.WriteLine("PASS queue preparation pauses on lyric entry and resumes at idle");
        }

        _lyrics = Enumerable.Range(0,350).Select(i => new LyricLine
        {
            Time=TimeSpan.FromSeconds(i*2),
            Text=i%4==0 ? "测试长句换行后的定位，手动跳到歌曲中部以后仍然保持在高亮位置" : $"测试第 {i} 行",
            Translation="Translation", ShowTranslation=i%3==0
        }).ToList();
        _lyricsBound = false;
        _pendingResumeTrack = new TrackItem { Source=MusicSource.Local, Id=902, Name="Resume", DurationMs=720000 };
        _lyricOffset = TimeSpan.Zero;
        void CheckEntrance(int expected, Action show, bool slideRows = false)
        {
            _pendingResumeSeconds = expected*2 + 0.4;
            double worst = 0, peak = 0, last = double.PositiveInfinity;
            int visible = 0, partial = 0, missing = 0;
            bool staggered = false;
            bool monotonic = true;
            var watch = Stopwatch.StartNew();
            double previousOpacity = 0, previousLift = 36;
            double mostlyVisibleMs = -1, liftEndMs = -1;
            bool smoothPage = true;
            void OnFrame(object? sender, EventArgs args)
            {
                if (!ImmersiveLyricsLayer.IsVisible || ImmersiveLyricsLayer.Opacity <= 0) return;
                visible++;
                double opacity = ImmersiveLyricsLayer.Opacity, lift = LyricsLayerTranslate.Y;
                if (opacity < 1) partial++;
                smoothPage &= opacity + 0.001 >= previousOpacity && lift <= previousLift + 0.01 && lift >= -0.01;
                if (mostlyVisibleMs < 0 && opacity >= .9) mostlyVisibleMs = watch.Elapsed.TotalMilliseconds;
                if (liftEndMs < 0 && lift < .1) liftEndMs = watch.Elapsed.TotalMilliseconds;
                previousOpacity = opacity;
                previousLift = lift;
                if (_activeLyricIndex != expected ||
                    LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(expected) is not FrameworkElement { ActualHeight: > 0 } row)
                {
                    missing++;
                    return;
                }
                double y = row.TranslatePoint(new Point(), LyricsScrollViewer).Y + row.ActualHeight/2;
                double shift = (row.RenderTransform as TranslateTransform)?.Y ?? 0;
                // Remove just the intentional translation. Any change to the underlying
                // focus or realization is still a failed frame, even during fade-in.
                double focus = LyricsScrollViewer.ViewportHeight * Helpers.LyricFollowMotion.FocusHeight;
                worst = Math.Max(worst, Math.Abs(y - shift - focus));
                double limit = Math.Min(220, LyricsScrollViewer.ViewportHeight * 0.35);
                monotonic &= shift >= -0.01 && shift <= last + 0.01 && shift <= limit + 0.01;
                last = shift;
                peak = Math.Max(peak, shift);
                if (LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(expected + 1) is
                    FrameworkElement { RenderTransform: TranslateTransform next } && next.Y > shift + 1)
                    staggered = true;
            }
            CompositionTarget.Rendering += OnFrame;
            try { show(); Pump(650); }
            finally { CompositionTarget.Rendering -= OnFrame; }
            Console.WriteLine($"entrance line={expected} visible={visible} fade={partial} missing={missing} travel={peak:F2} maxError={worst:F2}");
            AssertLook(visible > 0 && partial > 0 && missing == 0 && worst < 2, $"initial lyric placement {expected}");
            if (slideRows)
            {
                // Bound the page itself, independently of the text underneath. The old
                // front-loaded curve could finish most of the lift in a few frames.
                Console.WriteLine($"entry layer 90%={mostlyVisibleMs:F1}ms lift end={liftEndMs:F1}ms");
                AssertLook(smoothPage && mostlyVisibleMs >= 145 && liftEndMs >= 250 &&
                    previousOpacity == 1 && previousLift == 0 && MainShellGrid.Visibility == Visibility.Hidden,
                    "page opens gradually and completes without a jump");
            }
            AssertLook(monotonic && last < 0.1 && (slideRows ? peak > 20 && staggered : peak < 0.1),
                $"entry motion or unwanted replay {expected}");
        }
        CheckEntrance(176, () => OpenLyricsView_Click(this,new RoutedEventArgs()), slideRows: true);
        CloseLyricsView_Click(this,new RoutedEventArgs()); Pump(75);
        CheckEntrance(292, () => OpenLyricsView_Click(this,new RoutedEventArgs()));

        // A distant seek above must be placed immediately. For the same cue or
        // its successor the visible tail must instead survive a close reversal.
        if (SystemParameters.ClientAreaAnimation)
        {
            _pendingResumeSeconds += 2;
            UpdateActiveLyric(LyricPlaybackPosition);
            Pump(85);
            CloseLyricsView_Click(this, new RoutedEventArgs()); Pump(60);
            var movingRow = (FrameworkElement)LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(293);
            double RowShift() => (movingRow.RenderTransform as TranslateTransform)?.Y ?? 0;
            double carried = RowShift();
            OpenLyricsView_Click(this, new RoutedEventArgs());
            AssertLook(carried > 1 && Math.Abs(RowShift() - carried) < .1,
                "reversing close snapped the active cue");
            Pump(85);
            CloseLyricsView_Click(this, new RoutedEventArgs()); Pump(60);
            _pendingResumeSeconds += 2;
            OpenLyricsView_Click(this, new RoutedEventArgs()); Pump(60);
            var nextRow = (FrameworkElement)LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(294);
            AssertLook(_activeLyricIndex == 294 && nextRow.RenderTransform is TranslateTransform { Y: > 1 },
                "reversing close snapped the next cue");
            Pump(720);
            double center = nextRow.TranslatePoint(new Point(), LyricsScrollViewer).Y + nextRow.ActualHeight / 2;
            AssertLook(Math.Abs(center - LyricsScrollViewer.ViewportHeight * Helpers.LyricFollowMotion.FocusHeight) < 2,
                "reversing close left the next cue off center");
            Console.WriteLine($"PASS same and adjacent cue close reversals, retained shift={carried:F2}");
        }
        CloseLyricsView_Click(this,new RoutedEventArgs()); Pump(340);

        // Switch cues on a rendering tick, just as the playback clock does.
        // Track the same physical rows on both sides of the index change.
        _pendingResumeSeconds = 79 * 2 + .4;
        double prior = double.PositiveInfinity, rebound = 0, nextPosition = 0, firstShift = 0;
        bool changed = false;
        void ChangeDuringEntrance(object? sender, EventArgs e)
        {
            if (ImmersiveLyricsLayer.Opacity <= 0 ||
                LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(80) is not FrameworkElement row) return;
            double Center() => row.TranslatePoint(new Point(), LyricsScrollViewer).Y + row.ActualHeight / 2;
            if (!changed && ImmersiveLyricsLayer.Opacity >= .35)
            {
                firstShift = (row.RenderTransform as TranslateTransform)?.Y ?? 0;
                double before = Center();
                _pendingResumeSeconds += 2;
                UpdateActiveLyric(LyricPlaybackPosition);
                rebound = Math.Abs(Center() - before);
                changed = true;
            }
            nextPosition = Center();
            rebound = Math.Max(rebound, nextPosition - prior);
            prior = nextPosition;
        }
        CompositionTarget.Rendering += ChangeDuringEntrance;
        try { OpenLyricsView_Click(this, new RoutedEventArgs()); Pump(1000); }
        finally { CompositionTarget.Rendering -= ChangeDuringEntrance; }
        AssertLook(changed && _activeLyricIndex == 80 && firstShift > 1 && rebound < 2 &&
            Math.Abs(nextPosition - LyricsScrollViewer.ViewportHeight * Helpers.LyricFollowMotion.FocusHeight) < 2,
            $"interrupted entry snapped or reversed by {rebound:F2}");
        Console.WriteLine($"PASS entry across cue boundary; initial shift={firstShift:F2} bounce={rebound:F2}");

        if (SystemParameters.ClientAreaAnimation)
        {
            Pump(300);
            // Observe the actual visual positions, not just the easing function.
            var rows=Enumerable.Range(80,4).Select(i=>
                (FrameworkElement)LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(i)).ToArray();
            double Top(int i) => rows[i].TranslatePoint(new Point(),LyricsScrollViewer).Y;
            var initial=Enumerable.Range(0,4).Select(Top).ToArray();
            var frames=new List<(double At,double[] Y)>();
            void RecordRows(object? sender, EventArgs e) => frames.Add((
                ((RenderingEventArgs)e).RenderingTime.TotalMilliseconds,Enumerable.Range(0,4).Select(Top).ToArray()));
            CompositionTarget.Rendering+=RecordRows;
            try
            {
                _pendingResumeSeconds+=2;
                UpdateActiveLyric(LyricPlaybackPosition);
                Pump(1000);
            }
            finally { CompositionTarget.Rendering-=RecordRows; }
            AssertLook(frames.Count>10 && _activeLyricIndex==81,"automatic advance");
            double HalfWay(int i)
            {
                double distance=initial[i]-Top(i);
                AssertLook(distance>10,"no visible movement");
                double mid=initial[i]-distance*.5;
                for (int j=1;j<frames.Count;j++)
                {
                    var before=frames[j-1];
                    var after=frames[j];
                    if (before.Y[i]>mid && after.Y[i]<=mid)
                        return before.At+(after.At-before.At)*(before.Y[i]-mid)/(before.Y[i]-after.Y[i]);
                }
                throw new InvalidOperationException("row skipped the transition");
            }
            double[] times=Enumerable.Range(0,4).Select(HalfWay).ToArray();
            double[] delays=Enumerable.Range(1,3).Select(i=>times[i]-times[i-1]).ToArray();
            Console.WriteLine("Rendered stagger (ms) "+string.Join(", ",delays.Select(t=>t.ToString("F1"))));
            AssertLook(delays.All(t=>Math.Abs(t-50)<20),"neighbouring rows did not stagger");
        }
        CloseLyricsView_Click(this, new RoutedEventArgs()); Pump(340);

        // A prebound view and short lyrics must take the same time to enter.
        var regularCues = _lyrics;
        _lyrics = LrcParser.Parse("""
            {"t":-400,"c":[{"tx":"作词: 甲"}]}
            {"t":0,"c":[{"tx":"作曲: 乙"}]}
            [0,800](0,800,0)开始
            [800,600](800,600,0)继续
            {"t":2000,"c":[{"tx":"混音: 丙"}]}
            """);
        AssertLook(_lyrics.Count == 5 && FindActiveLyric(_lyricOffset) == 2 &&
            FindActiveLyric(_lyricOffset + TimeSpan.FromMilliseconds(799)) == 2 &&
            FindActiveLyric(_lyricOffset + TimeSpan.FromMilliseconds(800)) == 3 &&
            FindActiveLyric(_lyricOffset + TimeSpan.FromSeconds(2)) == 4,
            "credits must not displace the first sung line or interrupt native word timing");
        Console.WriteLine("PASS simultaneous credits, immediate vocals and end credits");
        _lyrics = Enumerable.Range(0, 160).Select(i => new LyricLine
        {
            Time = TimeSpan.FromMilliseconds(i * 200), Text = $"短句 {i}"
        }).ToList();
        _lyricsBound = false;
        CheckEntrance(42, () =>
        {
            _pendingResumeSeconds = 8.45;
            BindLyricsToVisualTree();
            OpenLyricsView_Click(this,new RoutedEventArgs());
        }, slideRows: true);
        CloseLyricsView_Click(this,new RoutedEventArgs()); Pump(340);
        _lyrics = regularCues;
        _lyricsBound = false;
        CheckEntrance(0, () => OpenLyricsView_Click(this,new RoutedEventArgs()));
        CloseLyricsView_Click(this,new RoutedEventArgs()); Pump(340);

        var receivedLyrics = _lyrics;
        _lyrics = [];
        _lyricsBound = false;
        OpenLyricsView_Click(this,new RoutedEventArgs()); Pump(85);
        CheckEntrance(62, () =>
        {
            _lyrics = receivedLyrics;
            BindLyricsToVisualTree();
            UpdateActiveLyric(LyricPlaybackPosition);
        });
        _pendingResumeSeconds = 63*2 + 0.4;
        UpdateActiveLyric(LyricPlaybackPosition);
        Pump(70);
        var following = LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(63) as FrameworkElement;
        AssertLook(following?.RenderTransform is TranslateTransform { HasAnimatedProperties: true },
            "preserve normal cue-to-cue motion after opening");
        Pump(650);
        // A release from a drag that started off the lyric, or from a recycled row,
        // must not change the saved position of a paused track.
        MouseButtonEventArgs LeftButton(RoutedEvent kind) =>
            new(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = kind };
        var lineBorder = FindDescendant<Border>(following!)!;
        AssertLook(lineBorder.Tag == _lyrics[63], "current lyric target");
        double resumeBeforeDrag = _pendingResumeSeconds;
        lineBorder.RaiseEvent(LeftButton(UIElement.MouseLeftButtonUpEvent));
        AssertLook(_pendingResumeSeconds == resumeBeforeDrag, "release over lyrics without a press");
        var wrongRow = new Border { Tag = _lyrics[62] };
        SurfacePressed(wrongRow, LeftButton(UIElement.PreviewMouseLeftButtonDownEvent));
        lineBorder.RaiseEvent(LeftButton(UIElement.MouseLeftButtonUpEvent));
        AssertLook(_pendingResumeSeconds == resumeBeforeDrag, "release over another lyric row");
        SurfacePressed(wrongRow, LeftButton(UIElement.PreviewMouseLeftButtonDownEvent));
        wrongRow.Tag = _lyrics[64];
        LyricLine_Click(wrongRow, LeftButton(UIElement.MouseLeftButtonUpEvent));
        AssertLook(_pendingResumeSeconds == resumeBeforeDrag && _surfacePress == null, "recycled lyric row");
        lineBorder.RaiseEvent(LeftButton(UIElement.PreviewMouseLeftButtonDownEvent));
        AssertLook(_surfacePress?.Target == lineBorder, "lyric press registered");
        lineBorder.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseLeaveEvent });
        lineBorder.RaiseEvent(LeftButton(UIElement.MouseLeftButtonUpEvent));
        AssertLook(_pendingResumeSeconds == resumeBeforeDrag && !IsTapDistance(new Point(), new Point(120, 0)) &&
                   !IsTapDistance(new Point(), new Point(0, 90)), "drag cannot become a lyric click");
        Console.WriteLine("PASS lyric release, cross-row drag and recycled item guards");

        void CheckSeek(int expected, int direction, bool fromBrowse = false)
        {
            if (fromBrowse)
            {
                BeginLyricBrowse();
                LyricsScrollViewer.ScrollToVerticalOffset(LyricsScrollViewer.VerticalOffset + 300);
                Pump(60);
            }
            int original = _activeLyricIndex;
            ApplyProgressRatio(0.25, seekNow: false);
            ApplyProgressRatio(0.85, seekNow: false);
            AssertLook(_activeLyricIndex == original, "drag preview must not jump to intermediate cues");

            int samples = 0;
            double peak = 0, last = double.PositiveInfinity, worst = 0, bounce = 0;
            void OnFrame(object? sender, EventArgs args)
            {
                AssertLook(_activeLyricIndex == expected && !_browsingLyrics, "seek follows the selected cue only");
                var target = LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(expected) as FrameworkElement;
                AssertLook(target is { ActualHeight: > 0 }, "target cue present from first frame");
                double distance = target!.TranslatePoint(new Point(), LyricsItemsControl).Y + target.ActualHeight / 2 -
                    LyricsScrollViewer.ViewportHeight * Helpers.LyricFollowMotion.FocusHeight;
                double shift = (LyricsScrollViewer.RenderTransform as TranslateTransform)?.Y ?? 0;
                worst = Math.Max(worst, Math.Abs(distance - shift));
                peak = Math.Max(peak, direction * distance);
                bounce = Math.Max(bounce, Math.Max(direction * distance - last, -direction * distance));
                last = direction * distance;
                samples++;
            }
            CompositionTarget.Rendering += OnFrame;
            try
            {
                var target = new Border { Tag = _lyrics[expected] };
                SurfacePressed(target, LeftButton(UIElement.PreviewMouseLeftButtonDownEvent));
                LyricLine_Click(target, LeftButton(UIElement.MouseLeftButtonUpEvent));
                OnPositionUpdated(TimeSpan.Zero, TimeSpan.Zero); // decoder detach during resume
                Pump(450);
            }
            finally { CompositionTarget.Rendering -= OnFrame; }
            AssertLook(samples > 1 && peak > 15 && worst < 2 && bounce < 2 && Math.Abs(last) < 2,
                $"seek {expected}: frames={samples}, peak={peak:F1}, layout={worst:F2}, bounce={bounce:F2}, last={last:F2}");
            AssertLook(_seekTrail.Children.Count == 0 && !LyricsScrollViewer.RenderTransform.HasAnimatedProperties,
                "release seek visuals after arrival");
        }
        CheckSeek(65, 1);
        CheckSeek(292, 1, fromBrowse: true);
        CheckSeek(0, -1);
        CheckSeek(349, 1);
        CheckSeek(45, -1);
        foreach (int index in new[] { 303, 14, 180 })
        {
            _pendingResumeSeconds = index * 2 + 0.1;
            UpdateActiveLyric(LyricPlaybackPosition, seeking: true);
            Pump(50);
        }
        Pump(400);
        AssertLook(_activeLyricIndex == 180 && _seekTrail.Children.Count == 0, "last rapid seek wins");
        Console.WriteLine("PASS nonlinear lyric seek, both directions, first/last, browse, resume and rapid retarget");
        void CheckRestoredCue(int expected)
        {
            ObserveForegroundCover(23);
            ObserveForegroundCover(23);
            _pendingResumeSeconds = expected * 2 + .15;
            double drift = 0;
            int samples = 0, missing = 0;
            void Restored(object? sender, EventArgs e)
            {
                samples++;
                if (_activeLyricIndex != expected || _seekTrail.Children.Count != 0 || _browsingLyrics ||
                    LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(expected) is not FrameworkElement row)
                {
                    missing++;
                    return;
                }
                double center = row.TranslatePoint(new Point(), LyricsScrollViewer).Y + row.ActualHeight / 2;
                drift = Math.Max(drift, Math.Abs(center - LyricsScrollViewer.ViewportHeight * Helpers.LyricFollowMotion.FocusHeight));
                foreach (FrameworkElement visible in _lyricRows.Children)
                    if (visible.RenderTransform is TranslateTransform move) drift = Math.Max(drift, Math.Abs(move.Y));
            }
            CompositionTarget.Rendering += Restored;
            try { ObserveForegroundCover(0); Pump(245); }
            finally { CompositionTarget.Rendering -= Restored; }
            AssertLook(samples > 0 && missing == 0 && drift < 2, $"resume {expected} missing={missing} drift={drift:F2}");
            Console.WriteLine($"PASS resume line={expected} samples={samples} drift={drift:F2}");
        }
        _pendingResumeSeconds += 2;
        UpdateActiveLyric(LyricPlaybackPosition);
        Pump(80);
        CheckRestoredCue(181);
        CheckRestoredCue(184);
        CheckRestoredCue(220);
        _pendingResumeSeconds = 12.1;
        UpdateActiveLyric(LyricPlaybackPosition, seeking: true);
        Pump(55);
        CheckRestoredCue(31);
        BeginLyricBrowse();
        LyricsScrollViewer.ScrollToVerticalOffset(LyricsScrollViewer.VerticalOffset + 290);
        Pump(60);
        CheckRestoredCue(31);
        AssertLook(!_browsingLyrics && _lyrics[30].BlurRadius>0, "stale browse mode after restore");
        _pendingResumeTrack = null;
        _pendingResumeSeconds = 0;
        Console.WriteLine("PASS initial placement on resume, reversed close, late lyrics and subsequent motion");
        // Recycled containers at both ends have different heights and padding.
        foreach (int index in new[]{62,292,0,349,148,5,349,0,349,75,0,349})
        {
            _activeLyricIndex=index;
            RefreshLyricDepth();
            ScrollLyricToCenter(index);
            Pump(850);
            var target=LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement;
            AssertLook(target != null && VisualTreeHelper.GetChildrenCount(_lyricRows)<100,"bounded lyric viewport");
            double y=target!.TranslatePoint(new Point(),LyricsScrollViewer).Y+target.ActualHeight/2;
            AssertLook(Math.Abs(y-LyricsScrollViewer.ViewportHeight*Helpers.LyricFollowMotion.FocusHeight)<2,
                $"seek alignment {index} at {y:F2}");
        }
        InterruptLyricFollow();
        BeginLyricBrowse();
        LyricsScrollViewer.ScrollToVerticalOffset(1700);
        Pump(240);
        AssertLook(_browsingLyrics && LyricsScrollViewer.VerticalOffset>1000,$"manual scroll overrides auto alignment browsing={_browsingLyrics} offset={LyricsScrollViewer.VerticalOffset}");
        CloseLyricsView_Click(this,new RoutedEventArgs()); Pump(480);
        AssertLook(LyricsItemsControl.ItemsSource==null,"closing releases virtualized cues");
        Console.WriteLine("PASS 350 variable-height lyric lines, first/last, seeks and manual scrolling");
        SettingsBtn_Click(SettingsBtn,new RoutedEventArgs()); Pump(480);
        GoToPreference("Speed"); Pump(80);
        AssertLook(CacheModePicker.SelectedIndex == 2 && _cacheTransfers.Limits.Total == 8, "adaptive cache default");
        CacheModePicker.SelectedIndex = 4;
        CacheTotalPicker.SelectedItem = 32;
        AssertLook(CacheCaution.IsVisible && _cacheTransfers.Limits.Total == 8 && _settings.CacheTotal == 8,
            "high cache limits require confirmation");
        Click(CacheReject);
        AssertLook(!CacheCaution.IsVisible && (int)CacheTotalPicker.SelectedItem == 8 &&
            _cacheTransfers.Limits.Total == 8, "reject restores applied limits");
        foreach (var cap in new[] { 16, 32 })
        {
            CacheTotalPicker.SelectedItem = cap;
            AssertLook(CacheCaution.IsVisible && _cacheTransfers.Limits.Total < cap, "warning before apply");
            Click(CacheAccept);
            AssertLook(_cacheTransfers.Limits.Total == cap && _cacheTransfers.Limits.Provider == cap &&
                !CacheCaution.IsVisible, "accepted custom concurrency");
        }
        CacheTotalPicker.SelectedItem = 8;
        CacheProviderPicker.SelectedItem = 4;
        CacheModePicker.SelectedIndex = 2;
        AssertLook(_cacheTransfers.Limits.Total == 8 && _settings.CacheMode == "Adaptive", "return to adaptive");
        Console.WriteLine("PASS adaptive cache, 16/32 confirmation, cancel and restore");
        GoToPreference("Storage"); Pump(80);
        var progressFixture = new CacheRun();
        progressFixture.Finish(new TrackItem { Source = MusicSource.QQ, Id = 1 }, SongCacheResult.Existing);
        _publicReports[MusicSource.QQ] = CacheReport.Public(MusicSource.QQ, 1, progressFixture, false);
        RenderCacheStrip();
        Click(CacheOpenProgress);
        Pump(400);
        AssertLook(CacheActivity.IsVisible && CacheHeadline.Text.Contains("1/1"), "cache progress after settings closes");
        Click(CacheDismiss);
        AssertLook(!CacheActivity.IsVisible, "dismiss cache progress");
        _publicReports.Clear();
        RenderCacheStrip();
        SettingsBtn_Click(SettingsBtn,new RoutedEventArgs()); Pump(480);
        Console.WriteLine("PASS opening cache progress from settings and dismissing it");
        GoToPreference("Render"); Pump(80);
        var originalPresentation = PresentationMode.SelectedIndex;
        PresentationMode.SelectedIndex = 2;
        AssertLook(_settings.WindowPresentation == "Layered" &&
            PresentationStatus.Text.Contains(AllowsTransparency ? "当前为分层窗口" : "当前为标准窗口"),
            "show the active presentation separately from the saved preference");
        AssertLook(PresentationStatus.Text.Contains("重启") == (PreferredPresentation().Layered != AllowsTransparency),
            "only request restart when the effective presentation changes");
        PresentationMode.SelectedIndex = originalPresentation;
        foreach(var picker in new[]{PresentationMode,LaunchChoice,SweepMode})
        {
            GoToPreference(picker == PresentationMode ? "Render" : picker == LaunchChoice ? "Startup" : "Sweep"); Pump(80);
            picker.BringIntoView(); Pump(60);
            var popup=picker.Template.FindName("PART_Popup",picker) as Popup;
            AssertLook(popup!=null && picker.Style==FindResource("PreferencePicker"),picker.Name+" template");
            if(!picker.IsEnabled) continue;
            picker.IsDropDownOpen=true; Pump(230);
            AssertLook(popup!.IsOpen && picker.Items.Count==3,picker.Name+" menu");
            picker.IsDropDownOpen=false; Pump(80);
        }
        GoToPreference("Network"); Pump(80);
        foreach(var toggle in new[]{ResumeLogin,AllowDirectBox,DirectOnce})
            AssertLook(toggle.Template.FindName("Caption",toggle) is TextBlock label && label.Text==(string)toggle.Content &&
                       toggle.Template.FindName("Track",toggle) is Border, toggle.Name+" labeled switch");
        CloseSettingsPanel(); Pump(400);
        Console.WriteLine("PASS shared preference pickers and labeled switches");
        AppSettingsService.Save(_settings);
        AssertLook(AppSettingsService.Load().Appearance==Look,"persistence");
        Console.WriteLine("PASS lyrics modes, inline volume, exclusive placement, persistence");
    }
}
