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
            var w = new MainWindow();
            w.TestAppearance(dir);
            Console.WriteLine("PASS all appearance tests");
            return 0;
        }
        catch(Exception e) { Console.WriteLine(e.ToString()); return 1; }
    }
}

public partial class MainWindow
{
    // Skip production tray, hotkey and SMTC registration in the isolated test host.
    protected override void OnSourceInitialized(EventArgs e) { }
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

    private void CheckTransportAndScroll(Action<string> shot, Action<int> pump, Action<Button> click, string dir)
    {
        var rows=Enumerable.Range(1,140).Select(i=>new TrackItem { Id=i, Source=MusicSource.QQ,
            Name=$"测试歌曲 {i}", DurationMs=182000+i*1000, Artists="PureTune", ExternalId="test"+i }).ToList();
        var song=rows[0];
        _player.SetQueueAndSelect(rows,song);
        MiniTitleText.Text=song.Name;
        MiniArtistPlaceholder.Visibility=Visibility.Collapsed;
        TotalTimeText.Text=song.DurationText;
        MiniArtistsControl.ItemsSource=song.ArtistList;
        UpdateBigLikeVisual(song);
        UpdateQualityBadgeTexts();
        pump(70);
        AssertLook(!IsLyricsEntry(MiniAddBtn.TranslatePoint(new Point(12,12),NormalPlayerControls)),"+ opens lyrics");
        click(MiniAddBtn);
        pump(250);
        AssertLook(MiniAddCard.IsVisible && MiniLikeBtn.IsEnabled && MiniCollectBtn.IsVisible,"add options");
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
                   new[]{CheckMaster,CheckSpatial,CheckHiRes,CheckLossless,CheckExHigh,CheckStandard}.Count(e=>e.IsVisible)==1,
                   "quality hint and selected tier");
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
        CaptureQuality("quality-netease.png");
        UpdateQualityPopupForSource(MusicSource.QQ);
        Console.WriteLine("PASS quality switch on/off, selected tier and platform isolation");
        var oldLook = Look;
        click(MiniQualityBadge);
        pump(55);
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
        _actualTrackQuality=null;
        foreach(var q in new[]{AudioQuality.Standard,AudioQuality.ExHigh,AudioQuality.HiRes,AudioQuality.Spatial,AudioQuality.Master})
        {
            _settings.QQQuality=q;
            UpdateQualityBadgeTexts();
            AssertLook(Equals(MiniQualityMark.Content,QualitySymbol(q,MusicSource.QQ)) &&
                Equals(MiniQualityMark.Content,BigQualityMark.Content),"selected quality "+q);
        }
        _settings.QQQuality=saveQ;
        click(MiniAddBtn);
        pump(60);
        click(MiniCollectBtn);
        pump(80);
        AssertLook(AddToPlaylistPopup.IsOpen && !MiniAddCard.IsVisible && ReferenceEquals(song,_editSong),"playlist submenu");
        AddToPlaylistPopup.IsOpen=false;
        _player.SetQueueAndSelect([local],local);
        UpdateQualityBadgeTexts();
        click(MiniAddBtn);
        pump(50);
        AssertLook(!MiniLikeBtn.IsEnabled && MiniCollectBtn.IsEnabled && Equals(MiniQualityMark.Content,"原音"),"local player controls");
        ClosePlayerFlyouts();
        Console.WriteLine("PASS recent local and cloud fixtures, quality marks, plus menu");
        CheckPlaylistCoverSwitch(pump);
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
        AssertLook(SettingsContent.CacheMode == null && SettingsScroll.Content is
                   Helpers.PanningScrollPresenter { Child: StackPanel groups } &&
                   groups.Children.OfType<Border>().Count(c => c.CacheMode is BitmapCache { RenderAtScale: 1 }) >= 7,
                   "settings must cache individual cards, not the whole scroll viewport");
        CheckPreferenceCache(true);
        CheckPanelScroll(SettingsScroll,pump);
        SettingsQQQualityBtn.BringIntoView();
        pump(130);
        click(SettingsQQQualityBtn);
        pump(300);
        AssertLook(_qualityAnchor == SettingsQQQualityBtn && QualityReflection.Visual == SettingsOverlay &&
                   _qualityLight == IsCurrentThemeLight, "settings quality theme");
        CloseQualityMenu();
        pump(230);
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
        AdaptiveCard.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        AssertLook(!_gameHeld && FastForeground, "manual reset");
        Console.WriteLine("PASS four performance cards, appearance retained, toggles, usage timer and manual reset");
        var oldFade=_settings.PauseFadeMs;
        foreach (var opt in new[]{FadeOpt400,FadeOpt0,FadeOpt650,FadeOpt1000})
        {
            click(opt);
            pump(60);
            AssertLook(_player.PauseFadeMs==int.Parse((string)opt.Tag),"fade selection");
        }
        _settings.PauseFadeMs=_player.PauseFadeMs=oldFade;
        shot("preferences");
        var yCard=ExtremeCard.TranslatePoint(new Point(), SettingsScroll).Y;
        SettingsScroll.ScrollToVerticalOffset(SettingsScroll.VerticalOffset + yCard - 37);
        pump(300);
        AssertLook(ExtremeCard.ActualWidth>155 && GameCard.ActualWidth==ExtremeCard.ActualWidth, "profile card widths");
        shot("performance");
        SaveGameList(["demo.exe"]);
        AssertLook(GameList.Items.Count==1 && _settings.GamePrograms.Single()=="demo.exe", "game added");
        RemoveGame_Click(new Button{Tag="demo.exe"}, new RoutedEventArgs());
        AssertLook(GameList.Items.Count==0 && _settings.GamePrograms.Length==0,"game removed");
        CloseSettingsPanel();
        AssertLook(_usageTimer?.IsEnabled == false, "usage timer left running");
        pump(300);
        CheckPreferenceCache(false);
        // Reopen mid-fade. A stale completion must not release the new surfaces.
        click(SettingsBtn); pump(80);
        AddWheelScroll(SettingsScroll, 120, false);
        CloseSettingsPanel(); pump(45);
        click(SkinBtn); pump(280);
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
        click(SkinBtn);pump(350);
        AssertLook(SkinBody.IsVisible && !SettingsScroll.IsVisible && PresetTiles.IsVisible && PresetTiles.Children.Count == 6, "preset entry");
            shot("presets");
            click(SkinHomeTab);pump(90);
            AssertLook(SkinHomeOptions.IsVisible, "advanced controls");
        var size=SettingsCard.RenderSize;
        var expander=FindDescendant<Expander>(SkinHomeOptions)!;
        AssertLook(expander.IsExpanded,"home initially expanded");
        expander.IsExpanded=false;
        pump(80);
        AssertLook(SettingsCard.RenderSize==size,"panel shrank after collapse");
        expander.IsExpanded=true;
        pump(80);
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
        foreach(Button tab in SkinTabs.Children)
        {
            click(tab);pump(65);
            AssertLook(SettingsCard.RenderSize==size,"skin tab height "+tab.Tag);
        }
        click(SkinHomeTab);pump(90);
        shot("settings");
        click(SkinLyricsTab);pump(80);
        click(ClassicLyricsButton);pump(80);
        AssertLook(Ink()==Colors.White && !LyricsAreLight && Look.LyricsBackdrop=="Classic" &&
                Look.Valid() && Look.Background==before.Background && Look.Mode==before.Mode, "classic");
            AssertLook(ClassicLyricsButton.ActualWidth>0 && ClassicLyricsButton.IsVisible,"classic choice visible");
        AssertLook(SettingsGlassClip.Rect.Size==SettingsGlassClipHost.RenderSize,"resize after tab switch");
        shot("skin-lyrics");
        click(LyricsLightChoice);click(LyricsFlowChoice);click(BlackLyricInk);pump(80);
        AssertLook(Look.LyricsBackdrop=="DominantBlur" && LyricsAreLight && Ink()==Colors.Black &&
            Look.Background==before.Background && Look.Mode==before.Mode,"black on independent light flow");
        click(WhiteLyricInk);
        AssertLook(Ink()==Colors.White && TryFindResource("LyricContrastPlate")==null,"white on light");
        click(LyricsDarkChoice);click(BlackLyricInk);
        AssertLook(Ink()==Colors.Black && TryFindResource("LyricContrastPlate")==null,"black on dark");
        click(CustomLyricInk);pump(60);
        click((Button)LyricSwatches.Children[0]);
        AssertLook(Ink()==FromHex("#FF769E"),"swatch");
        LyricHex.Text="#garbag";click(ApplySkinButton);
        AssertLook(_skinDraft!=null && Ink()==FromHex("#FF769E") && _settings.Appearance==before,"invalid ink blocked");
        LyricHex.Text="#123ABC";click(SkinHomeTab);click(SkinLyricsTab);
        AssertLook(Ink()==FromHex("#123ABC"),"typed colour retained across tabs");
        LyricHex.Text="#10365A";click(ApplyLyricHex);pump(60);
        AssertLook(Ink()==FromHex("#10365A") && Look.Accent==before.Accent,"hex without tint");
        shot("skin-custom");
        click(CoverLyricInk);
        var old = UseCoverPaletteAsync(Sample((_,_)=>Colors.Purple), ++_artworkGeneration, false, default);
        var current = UseCoverPaletteAsync(mixed, ++_artworkGeneration, false, default);
        for(int i=0;i<160 && !(old.IsCompleted && current.IsCompleted);i++) pump(25);
        AssertLook(old.IsCompletedSuccessfully && current.IsCompletedSuccessfully &&
            Ink()==primary && LyricColorStatus.Text.Contains("#2076AF") &&
            ReferenceEquals(_lastCoverSourceForGlass,mixed),"stale artwork rejected");
        click(LyricsLightChoice);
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
        click(LyricsArtworkChoice);pump(70);
        var originalTexture=SelectedBackdrop;
        AssertLook(originalTexture!=null && Look.LyricsBackdrop=="Artwork" &&
            LyricsArtworkChoice.FontWeight==FontWeights.Bold,"artwork blur option");
        click(LyricsBlurChoice);pump(70);
        AssertLook(IsCoverBlurBackdrop && SelectedBackdrop!=null && SelectedBackdrop!=originalTexture &&
            Ink()==Colors.DeepPink,"soft focus distinct and preserves album ink");
        click(LyricsFlowChoice);
        click(LyricsDarkChoice);
        var next = UseCoverPaletteAsync(Sample((x,y)=>Colors.Orange), ++_artworkGeneration, false, default);
        for(int i=0;i<160 && !next.IsCompleted;i++) pump(25);
        AssertLook(next.IsCompletedSuccessfully,"new track completed");
        AssertLook(Ink()==Colors.Orange,"track switch");
        var missing = UseCoverPaletteAsync(mixed, ++_artworkGeneration, true, default);
        for(int i=0;i<160 && !missing.IsCompleted;i++) pump(25);
        AssertLook(missing.IsCompletedSuccessfully && Ink()==Colors.White,"ignore local placeholder");
        ClearArtworkPalette();
        AssertLook(Ink()==Colors.White,"no stale colour");
        click(LyricsLightChoice);
        AssertLook(Ink()==Colors.Black,"light fallback");
        click(LyricsDarkChoice);
        Console.WriteLine("PASS cover colour, rapid track changes, placeholder, fallback, glass clipping");
        click(CustomLyricInk);
        AssertLook(Ink()==FromHex("#10365A"),"remember custom");
        click(SkinGlassTab);pump(80);shot("skin-glass");
        click(SkinHomeTab);
        click(ChoiceBackground.Children.OfType<Button>().Single(b=>Equals(b.Tag,"Background:Artwork")));
        click(ChoiceMode.Children.OfType<Button>().Single(b=>Equals(b.Tag,"Mode:Dark")));pump(90);
        AssertLook(Look.Background=="Artwork" && Look.LyricsBackdrop=="DominantBlur","two backdrops");
        click(CompareSkinButton);
        AssertLook(_compareOriginal && _settings.Appearance==before,"draft leaked");
        click(CancelSkinButton);pump(260);
        AssertLook(Look==before && _skinDraft==null && !SkinBody.IsVisible,"cancel");
        CheckPreferenceCache(false);
        click(SkinBtn);pump(290);click(SkinLyricsTab);click(CoverLyricInk);click(LyricsLightChoice);click(ApplySkinButton);pump(240);
        AssertLook(Look.LyricsHighlight=="Cover" && LyricsAreLight && _settings.Appearance==Look,"commit");
        var migrated=(before with { Mode="Light",LyricsMode="Follow",LyricsBackdrop="Follow",LyricsHighlight="Auto" }).Independent(false);
        AssertLook(migrated.LyricsMode=="Light" && migrated.LyricsHighlight=="Black" &&
            migrated.LyricsBackdrop!="Follow","migration");
        var copy=AppearanceFile.Decode(AppearanceFile.Encode(new SavedAppearance("颜色",Look)));
        AssertLook(copy.Profile==Look,"skin persistence");
        ChangeLook(before);
        Console.WriteLine("PASS skin tabs, ink, backdrop separation, cover switch, cancel, apply, migration");
    }

    private void CheckBackdropPipeline(Action<int> pump)
    {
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
        foreach (bool light in new[] {false,true})
        {
            var restore=Look;
            ChangeLook(restore with { Mode=light ? "Dark" : "Light", LyricsMode=light ? "Light" : "Dark", Glass="High" });
            pump(260);
            ToggleQualityMenu(BigQualityBadge, MusicSource.Netease);
            pump(315);
            AssertLook(_qualityLight == light && QualityReflection.Visual == ImmersiveLyricsLayer &&
                       QualityTint.Background is SolidColorBrush tint && (tint.Color.R>128)==light,
                       "independent lyrics quality palette");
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
            AssertLook(DesktopLyricsLockBtn.IsVisible==on,"mouse pass switch");
            foreach(var b in new[]{LyricsMatchBtn, DesktopLyricsToggleBtn, DesktopLyricsLockBtn})
                AssertLook(b.Template==LyricTimingButton.Template && b.Height==LyricTimingButton.Height &&
                    b.Padding==LyricTimingButton.Padding && b.BorderThickness==LyricTimingButton.BorderThickness &&
                    b.Background==LyricTimingButton.Background && b.Foreground==LyricTimingButton.Foreground,
                    "unified toolbar "+b.Name);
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
        Console.WriteLine("PASS migration, previews, JSON, invalid input, duplicate import safety");
        void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent,b));
        UndoAppearance(this,new RoutedEventArgs());
        AssertLook(Look==start,"undo");
        var normal = new AppearanceProfile { Glass="High", Motion=true, Background="Flow", Accent="#FA2D48", LyricsMode="Light" };
        ChangeLook(normal);
        Pump(330);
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
            foreach(var c in new FrameworkElement[]{PlayPauseBtn,MiniProgressTrack,MuteBtn,MiniExclusiveButton,MiniQualityBadge,MiniAddBtn,MiniCommentsButton,QueueBtn})
                AssertLook(!IsLyricsEntry(At(c)),c.Name+" forbidden");
            AssertLook(MiniProgressTrack.ActualWidth>=160 && MiniTransport.ActualWidth+MiniActions.ActualWidth+LyricsEntry.ActualWidth<=NormalPlayerControls.ActualWidth+1,"control overlap");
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
            Words=i==3 ? Array.Empty<LyricWord>() : Enumerable.Range(0,6).Select(k=>new LyricWord(k,1,i*2000+300*k,300)).ToArray()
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
        _lyrics[1].LineOpacity=1;
        _lyrics[1].ShowRomanization=true;

        Pump(350);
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
        void CheckRelease(int i, string color, string mode)
        {
            ChangeLook(normal with { LyricsMode=mode, LyricsHighlight=color, LyricsBackdrop="CinematicCover" });
            _activeLyricIndex=i;
            _wordClock.Sync(i*2000+1940,false);
            RefreshLyricDepth();
            Pump(110);
            var row=(FrameworkElement)LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(i);
            var text=FindDescendant<CloudLitePlayer.Helpers.KaraokeText>(row)!;
            var ink=((SolidColorBrush)FindResource("LyricInk")).Color;
            var accent=((SolidColorBrush)FindResource("LyricHighlight")).Color;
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
        _activeLyricIndex=2;
        RefreshLyricDepth(1);
        Pump(18);
        AssertLook(Delta(prefix,SampleGlyph(partialText))<10,"overlapping cue");
        var tail=SampleGlyph(partialText,true);
        AssertLook(tail.A<155 && Math.Abs(unsung.A-tail.A)<15 && Delta(tail,unsung)<10,"unsung tail flashed");
        _activeLyricIndex=1;
        _wordClock.Sync(3900,false);
        RefreshLyricDepth(2);
        Pump(50);
        ChangeLook(Look with { LyricsHighlight="#FF86AE" });
        Pump(400);
        AssertLook(Delta(SampleGlyph(partialText),Color.FromRgb(255,134,174))<8,"old animation recoloured replay");
        Console.WriteLine("PASS overlapping lyrics, rapid reactivation and palette change");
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
            var pt=LyricsExclusiveButton.TranslatePoint(new Point(),BigLikeBtn);
            AssertLook(pt.X<0 && Math.Abs(pt.Y)<4,"exclusive positioning");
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
            Pump(24);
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
            void OnFrame(object? sender, EventArgs args)
            {
                if (!ImmersiveLyricsLayer.IsVisible || ImmersiveLyricsLayer.Opacity <= 0) return;
                visible++;
                if (ImmersiveLyricsLayer.Opacity < 1) partial++;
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
            AssertLook(monotonic && last < 0.1 && (slideRows ? peak > 20 && staggered : peak < 0.1),
                $"entry motion or unwanted replay {expected}");
        }
        CheckEntrance(176, () => OpenLyricsView_Click(this,new RoutedEventArgs()), slideRows: true);
        CloseLyricsView_Click(this,new RoutedEventArgs()); Pump(75);
        CheckEntrance(292, () => OpenLyricsView_Click(this,new RoutedEventArgs()));
        CloseLyricsView_Click(this,new RoutedEventArgs()); Pump(340);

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
                LyricLine_Click(new Border { Tag = _lyrics[expected] },
                    new MouseButtonEventArgs(Mouse.PrimaryDevice,Environment.TickCount,MouseButton.Left));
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
        _pendingResumeTrack = null;
        _pendingResumeSeconds = 0;
        Console.WriteLine("PASS initial placement on resume, reversed close, late lyrics and subsequent motion");
        foreach (int index in new[]{62,292,0,349,148,5})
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
            picker.BringIntoView(); Pump(60);
            var popup=picker.Template.FindName("PART_Popup",picker) as Popup;
            AssertLook(popup!=null && picker.Style==FindResource("PreferencePicker"),picker.Name+" template");
            if(!picker.IsEnabled) continue;
            picker.IsDropDownOpen=true; Pump(230);
            AssertLook(popup!.IsOpen && picker.Items.Count==3,picker.Name+" menu");
            picker.IsDropDownOpen=false; Pump(80);
        }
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
