using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudLitePlayer.Services;
using CloudLitePlayer.Models;

namespace CloudLitePlayer;

internal static class PreferenceChecks
{
    private sealed class TestApp : App { protected override void OnStartup(StartupEventArgs e) { } }

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            var dir = AppPaths.DataDirectory;
            if (!args.Contains("--data-dir") || Directory.Exists(dir)) throw new InvalidOperationException("Requires fresh data");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "settings.json"),
                """{"AutoCheckUpdates":false,"ThemePreset":"RosePaper","EnableGlobalHotkeys":false,"LyricSweepPace":1}""");
            var app = new TestApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
            new MainWindow().TestPreferences(dir, args.Contains("--visible"));
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}

public partial class MainWindow
{
    protected override void OnSourceInitialized(EventArgs e)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        ApplyTextDpi(dpi);
        ApplyAntiBandingDither(dpi);
    }

    internal void TestPreferences(string dir, bool visible)
    {
        Loaded -= MainWindow_Loaded;
        _fullscreenWatchTimer.Stop();
        ShowActivated = ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = Top = visible ? 28 : -15000;
        Width = 1160; Height = 740;
        Show();

        static void Require(bool ok, string text)
        {
            if (!ok) throw new InvalidOperationException(text);
        }
        void Pump(int ms = 65)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (_,_) => {timer.Stop();frame.Continue = false;};
            timer.Start();
            Dispatcher.PushFrame(frame);
            UpdateLayout();
        }
        void Shot(string name)
        {
            var bmp = new RenderTargetBitmap((int)RootGrid.ActualWidth, (int)RootGrid.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(RootGrid);
            using var stream = File.Create(Path.Combine(dir, name + ".png"));
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            enc.Save(stream);
        }
        void Click(ButtonBase button, int delay = 65)
        {
            Require(button.IsVisible && button.IsEnabled, "not clickable " + button.Name + " " + button.Content);
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump(delay);
        }
        Rect Bounds() => new(SettingsCard.TranslatePoint(new Point(), RootGrid), SettingsCard.RenderSize);
        Rect expected = default;
        void Stable(string test)
        {
            Require(Bounds() == expected, $"{test} frame changed {expected} > {Bounds()}");
        }
        Pump(220);
        Require(FindName("SkinBtn") == null && SettingsBtn.IsVisible, "title bar settings entry");
        Require(SettingsBtn.TranslatePoint(new Point(), TopRightControlsBorder).X < 10, "empty title bar slot");
        Require(CompactPlayer.IsVisible && CompactPlayer.TranslatePoint(new Point(),TopRightControlsBorder).X >= SettingsBtn.ActualWidth, "compact beside settings");
        for(int n=0;n<3;n++)
        {
            _lyrics=[new() { Text="测试样本",Time=TimeSpan.Zero,Words=[new(0,2,0,230),new(2,2,230,500)] }];
            Click(CompactPlayer,130);
            Require(_compact is { IsVisible:true } && _compact.ActualWidth==394,"compact visible");
            Click(CompactPlayer,100);
            Require(_compact==null,"compact closed");
            _lyrics=[];
        }
        Console.WriteLine("PASS compact open and close x3");
        var songA=new TrackItem{ Id=101,Name="sample A" };
        var songB=new TrackItem{ Id=102,Name="sample B" };
        var testBook=new DeviceBook(1, [DevicePlaylistStore.Append(new DeviceList(Guid.NewGuid(),"test",[]),[songA,songB])]);
        for(int n=0;n<2;n++)
        {
            var picker=new MixPicker(this,testBook,Guid.Empty,[songA],"test page",false);
            picker.ShowActivated=picker.ShowInTaskbar=false;
            picker.WindowStartupLocation=WindowStartupLocation.Manual;
            picker.Left=picker.Top=-14000;
            picker.Prepare=(items,ct)=>{
                var selected=items.OfType<DeviceList>().Single();
                var source=items.OfType<List<TrackItem>>().Single().Concat(selected.Songs.Select(s=>s.ToTrackItem()));
                return Task.FromResult(MixPlan.Prepare(testBook,Guid.Empty,"mix",source,0,0));
            };
            Exception? error=null;
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>{
                try
                {
                    var outer=(DockPanel)picker.Content;
                    var source=(StackPanel)((ScrollViewer)outer.Children[2]).Content;
                    source.Children.OfType<StackPanel>().Single().Children.OfType<CheckBox>().Last().IsChecked=true;
                    var actions=((WrapPanel)outer.Children[0]).Children.OfType<Button>().ToList();
                    Click(actions.Last());
                    Require(picker.Plan is { Added:2,Duplicates:1 } && !source.IsEnabled && actions[0].IsVisible,"merge preview");
                    if(n==0) Click(actions[0]);
                    Require(n==1 || picker.Plan==null && source.IsEnabled,"merge back");
                    Click(actions[n==0?1:2]);
                }
                catch(Exception ex) {error=ex;picker.Close();}
            }));
            Require((picker.ShowDialog()==true)==(n==1) && error==null,"merge confirmation "+error);
        }
        var mosaic=MixTile(new[]{Colors.Red,Colors.Blue,Colors.Lime,Colors.White}.Select(t=>
            BitmapSource.Create(2,1,96,96,PixelFormats.Bgra32,null,new byte[]{t.B,t.G,t.R,255,t.B,t.G,t.R,255},8)).ToArray());
        var bytes=new byte[4];
        mosaic.CopyPixels(new Int32Rect(130,350,1,1),bytes,4,0);
        Require(bytes[1]==255 && bytes[2]==0 && mosaic.PixelHeight==512 && mosaic.PixelWidth==512,"square mosaic");
        Console.WriteLine("PASS WPF merge preview, back, cancel, confirm and mosaic");
        Shot("title-bar");
        Click(SettingsBtn, 380);
        Require(PreferenceGroups.Length == 9 && PreferenceGroups.Sum(g => g.Pages.Length) == 27, "navigation map");
        int checkedRoutes = 0;
        foreach (int width in new[] { 1160, 920, 1440 })
        {
            Width = width;
            Height = width == 920 ? 600 : width == 1160 ? 740 : 900;
            Pump(200);
            expected = Bounds();
            Require(PrefRailScroll.ScrollableHeight <= 1, $"navigation overflow {width} {PrefRailScroll.ScrollableHeight}");
            Console.WriteLine("FRAME " + width + " " + expected);
            foreach (var group in PreferenceGroups)
            {
                Click(_preferenceButtons[group]);
                Stable(group.Title);
                foreach (var page in group.Pages)
                {
                    if (group.Pages.Length > 1) Click(_tabButtons[page.Id]);
                    else Require(!PrefTabs.IsVisible && PreferenceTabRow.ActualHeight == 0 && _tabButtons.Count == 0,
                        "single page uses full viewport " + page.Id);
                    Stable(page.Id);
                    checkedRoutes++;
                    var scroll = CurrentPreferenceScroll;
                    Require(_preferenceId == page.Id && scroll.IsVisible && scroll.ViewportHeight > 100 && scroll.ExtentHeight > 20, page.Id);
                    Require(!PrefTabs.IsVisible || PrefTabs.DesiredSize.Width <= PrefTabs.ActualWidth + 1, "tab overflow " + page.Id);
                    if (page.Id=="Effects")
                    {
                        Require(_bands.Count==10 && _bands.All(s=>s.ActualWidth>5 && s.Visibility==Visibility.Visible),"EQ geometry");
                        EqPresetChoice.SelectedIndex=1;
                        Require(CurrentEffects.Equalizer && CurrentEffects.Bands.SequenceEqual(AudioEqualizerDsp.Presets[1].Bands),"EQ preset");
                        LevelMatch.IsChecked=true; SpaceMode.SelectedIndex=2;
                        _bands[0].Value=-3; Pump();
                        Require(CurrentEffects.Normalize && CurrentEffects.Bands[0]==-3 && CurrentEffects.Space==SpatialAudioMode.Wide3D &&
                            FxClarityPanel.IsVisible && !FxOrbitPanel.IsVisible,"effects apply");
                        Require(_bands.All(s=>s.IsVisible && s.IsEnabled && s.ActualHeight>=100), "all ten EQ bands reachable");
                        BypassEffects(this,new RoutedEventArgs()); Pump();
                        Require(!CurrentEffects.Equalizer && !CurrentEffects.Normalize && CurrentEffects.Space==0 && CurrentEffects.Bands[0]==-3,"bypass keeps curve");
                        Console.WriteLine("PASS EQ, preset, DSP, bypass and recall "+width);
                    }
                    if (DesktopEditorHost.Content is DesktopLyricsEditor editor)
                        Require(editor.Section == Array.IndexOf(group.Pages, page), page.Id + " editor");
                    else
                        Require((EditingAppearance ? SkinPanels : PrefPanels).Children.OfType<StackPanel>().Count(p => p.IsVisible) == 1, "panel " + page.Id);
                    if (page.Id == "Storage") Require(CacheModePicker.IsVisible && PlaybackAutoOptions.IsVisible &&
                        NeteaseAutoCache.IsVisible && QqAutoCache.IsVisible && ClearSongCache.IsVisible &&
                        CacheQueueSettings.IsVisible && ShowOfflineList.IsVisible, "storage switches and shortcuts");
                    if (page.Id == "Accounts") Require(QqListeningBox.IsVisible && NeteaseListeningBox.IsVisible, "history");
                    if (page.Id == "Render") Require(UsageSection.IsVisible && ShowUsage.IsVisible, "usage");
                    if (page.Id == "Startup") Require(KeysSection.IsVisible && ChkGlobalHotkeys.IsVisible, "hotkeys");
                    if (page.Id == "Snapshots")
                    {
                        Require(SnapshotGuide.IsVisible && SnapshotGuide.Text.Contains("一次广告") &&
                            SnapshotLoginHint.IsVisible && SnapshotLoginText.Text.Contains("网易云音乐或 QQ 音乐") &&
                            !QqSnapshotCard.IsVisible && !NeteaseSnapshotCard.IsVisible, "combined guest page");
                        Require(group.Title == "下载与缓存" && page.Title == "免费听歌与缓存快照" &&
                                !PreferenceGroups.SelectMany(g => g.Pages).Any(p => p.Id == "Free") &&
                                FreeListenSettings.IsVisible && FreeListenCountdownBox.IsVisible &&
                                !FreeListenCountdownBox.IsEnabled, "single listening and snapshots page");
                        Require(SnapshotGuide.Text.Contains("免费时长结束后") && SnapshotGuide.Text.Contains("同一账号") &&
                                SnapshotGuide.Text.Contains("不用再看广告") && SnapshotRetention.Text.Contains("不会删除快照") && SnapshotRetention.Text.Contains("容量上限"),
                                "snapshot lifetime and cleanup distinction");
                    }
                    if (EditingAppearance)
                    {
                        var image = SkinIllustration;
                        Require(image.IsVisible && image.Stretch == Stretch.Uniform &&
                                image.Source is DrawingImage art && Math.Abs(image.ActualHeight - image.ActualWidth * art.Height / art.Width) < 1.5 &&
                                Math.Abs(image.ActualWidth - SkinPreview.ActualWidth) < 1.5, "preview proportions " + page.Id);
                    }
                    if (page.Id == "Library")
                    {
                        Require(PresetTiles.Children.Count == 6, "all preset thumbnails");
                        foreach (Button tile in PresetTiles.Children)
                        {
                            var thumbnail = ((StackPanel)tile.Content).Children.OfType<Image>().Single();
                            Require(thumbnail.IsVisible && thumbnail.Stretch == Stretch.Uniform &&
                                    tile.ActualHeight <= 50 && thumbnail.ActualWidth is > 0 and <= 85 &&
                                ((StackPanel)tile.Content).DesiredSize.Width <= tile.ActualWidth - 16 && Math.Abs(thumbnail.ActualHeight - thumbnail.ActualWidth * 155 / 556) < 1.5,
                                    "preset proportions " + width);
                        }
                    }
                    if (width != 1440) Shot(width + "-" + page.Id);
                    if (scroll.ScrollableHeight > 2)
                    {
                        scroll.ScrollToBottom();
                        Pump(55);
                        Stable("scroll " + page.Id);
                        if (width == 920) Shot(width + "-" + page.Id + "-end");
                        scroll.ScrollToTop();
                        Pump(35);
                    }
                }
                Console.WriteLine("PASS " + width + " " + group.Title);
            }
        }
        GoToPreference("Background"); Pump();
        var offset = Math.Min(100, SkinScroll.ScrollableHeight);
        Require(offset > 10, "scroll fixture");
        SkinScroll.ScrollToVerticalOffset(offset); Pump();
        Click(_tabButtons["Glass"]);
        Click(_tabButtons["Background"]);
        Require(Math.Abs(SkinScroll.VerticalOffset - offset) <= 1, "tab scroll restore");
        PreferenceSearch.Text = "没有这样的项目"; Pump();
        Stable("empty results");
        Require(PrefResultsTitle.IsVisible && !SkinFooter.IsVisible && !PrefTabs.IsVisible && PrefResults.Children[0] is TextBlock, "empty results");
        Click(PrefClear);
        Require(SkinFooter.IsVisible && PrefTabs.IsVisible && SkinScroll.IsVisible, "clear restores preview");
        foreach (string query in new[] { "QQ 快照", "网易云快照", "看广告", "缓存快照", "一次广告", "免费听歌", "免费听提醒", "倒计时", "自动保存快照" })
        {
            PreferenceSearch.Text = query; Pump();
            Require(PrefResults.Children.Count == 1 && PrefResults.Children[0] is Button { Tag: "Snapshots" },
                "combined search " + query);
        }
        Click((Button)PrefResults.Children[0]);
        Require(_preferenceId == "Snapshots" && SnapshotGuide.IsVisible, "open combined search result");
        Require(ManageSnapshotsLink.IsVisible && SnapshotListeningLink.IsVisible, "both shortcuts retained");
        Click(ManageSnapshotsLink);
        Click(SnapshotListeningLink);
        foreach (var (term, page, section) in new (string, string, FrameworkElement)[]
        {
            ("收听同步", "Accounts", HistorySection), ("快捷键", "Startup", KeysSection),
            ("资源与诊断", "Render", UsageSection), ("普通播放自动缓存", "Storage", PlaybackAutoOptions),
            ("普通缓存", "Storage", PlaybackAutoOptions), ("并发速度", "Storage", SpeedSection)
        })
        {
            PreferenceSearch.Text = term; Pump();
            Click(PrefResults.Children.OfType<Button>().First(b => (string)b.Tag is
                "History" or "Keys" or "Usage" or "AutoCache" or "Storage" or "Speed"));
            Pump(140);
            var point = section.TranslatePoint(new Point(0, 0), SettingsScroll);
            Require(_preferenceId == page && section.IsVisible && point.Y >= -2 &&
                point.Y < SettingsScroll.ViewportHeight, "search section " + term + " y=" + point.Y);
        }
        int preset = CacheModePicker.SelectedIndex;
        CacheModePicker.SelectedIndex = 4; Pump();
        Require(CacheTotalPicker.IsVisible && CacheProviderPicker.IsVisible && CacheAutoPicker.IsVisible, "custom limits");
        CacheTotalPicker.SelectedItem = 16; Pump();
        Require(CacheCaution.IsVisible, "high concurrency confirmation");
        CacheModePicker.SelectedIndex = preset; Pump();
        Require(!CacheCaution.IsVisible && !CacheAdvanced.IsVisible, "preset collapses custom limits");
        Console.WriteLine("PASS merged shortcuts, search anchors, storage options, custom limits and high concurrency guard");
        PreferenceSearch.Text = "提前换行";
        Pump();
        Require(PrefResults.Children.Count == 1 && !PreferenceViewport.IsVisible, "search filter");
        Shot("search");
        Click((Button)PrefResults.Children[0]);
        Require(PrefCue.IsVisible && PrefCue.SelectedIndex == 0 && PreferenceSearch.Text == "", "search destination");
        var savedLyrics = _lyrics;
        _lyrics = [new() { Time = TimeSpan.Zero, VocalEnd = TimeSpan.FromSeconds(2) },
                   new() { Time = TimeSpan.FromSeconds(4) }];
        var desktopCue = LyricCueTime(1, _lyrics);
        Require(LyricCueTime(1) == TimeSpan.FromSeconds(2) + _lyricOffset, "cue waits for vocal end only");
        PrefCue.SelectedIndex = 1;
        Require(LyricCueTime(1) == TimeSpan.FromSeconds(4) + _lyricOffset &&
            LyricCueTime(1, _lyrics) == desktopCue, "cue at next vocal; independent desktop");
        _lyrics = savedLyrics;
        SweepMode.SelectedIndex = 2;
        Require(_settings.WaitForNextLyric && !SweepPace.IsEnabled, "line mode");
        SweepMode.SelectedIndex = 1;
        Require(SweepPace.IsEnabled && SweepPace.Value == 100 && !SweepPace.IsSnapToTickEnabled, "continuous sweep mode");
        foreach (double speed in new[] { 20, 38.25, 38.5, 170, 80, 124, 168, 56.75 })
        {
            SweepPace.Value = speed;
            Require(_wordClock.SweepPace == speed && _settings.LyricSweepSpeedPercent == speed && _settings.WaitForNextLyric,
                "fine sweep update " + speed);
            Stable("fine sweep");
        }
        Click(ResetSweepPace);
        Require(_wordClock.SweepPace == 100 && SweepPace.Value == 100, "reset sweep");
        SweepPace.Value = 38.5;
        Pump(600);
        Require(AppSettingsService.Load().LyricSweepSpeedPercent == 38.5, "fractional slider save");
        Console.WriteLine("PASS continuous sweep, fractional changes, reset and saved speed");
        Click(_tabButtons["Ink"]);
        var oldTranslation = _settings.ShowLyricsTranslation;
        Click(PrefTranslation);
        Require(oldTranslation != _settings.ShowLyricsTranslation, "translation");
        Click(PrefLarger);
        Click(PrefFontLink, 550);
        Stable("fonts");
        Require(FontChooser.IsVisible && _choosingLyrics, "font chooser");
        Shot("font-list");
        FontSearch.Text = "跟随界面"; Pump(180);
        Require(FontChoiceList.Items.Count == 1, "font filter");
        var item = (ListBoxItem)FontChoiceList.ItemContainerGenerator.ContainerFromIndex(0);
        var choice = FindDescendant<Button>(item);
        Require(choice != null, "font button");
        Click(choice!);
        Require(!FontChooser.IsVisible && _settings.LyricsFont == PlayerFonts.Follow, "font selection");
        GoToPreference("Ink"); Pump();
        Require(SkinTranslation.IsVisible == _settings.ShowLyricsTranslation &&
            Equals(SkinLineSample.FontFamily, LyricsItemsControl.FontFamily), "lyrics font and translation preview");
        GoToPreference("Fonts"); Pump();
        Click(_tabButtons["Theme"]);
        var original = _settings.Appearance;
        Click(ChoiceMode.Children.OfType<Button>().First());
        Require(Look.Mode == "Dark", "dark theme preview");
        Shot("dark");
        Click(_preferenceButtons[PreferenceGroups[6]]);
        Require(Look.Mode == "Dark" && ApplySkinButton.IsVisible, "draft retained");
        Click(CancelSkinButton, 300);
        Require(!_isSettingsOpen && _settings.Appearance == original, "cancel");
        Click(SettingsBtn, 360);
        Click(_preferenceButtons[PreferenceGroups[0]]);
        Click(_tabButtons["Library"]);
        Require(PresetTiles.IsVisible, "presets via appearance settings");
        Stable("skin entry");
        var cards = new[] { ThemeCardRosePaper, ThemeCardPorcelain, ThemeCardDynamicLight,
                            ThemeCardCarbon, ThemeCardPureBlack, ThemeCardDynamic };
        var savedKey = _settings.ThemePreset;
        void CheckSelection(Button[] choices, Button? selected, string step)
        {
            var marked = choices.Where(b => b.BorderBrush == FindResource("ThemeAccentBrush")).ToArray();
            Require(selected == null ? marked.Length == 0 : marked.Length == 1 && marked[0] == selected,
                step + " expected " + selected?.Name + " marked " + string.Join(",", marked.Select(b => b.Name)));
            Stable(step);
        }
        var tiles = PresetTiles.Children.OfType<Button>().ToArray();
        foreach (var tile in tiles)
        {
            Click(tile);
            CheckSelection(tiles, tile, "full preset");
            Require(Equals(tile.Tag, Look) && _settings.Appearance == original, "full draft not committed");
        }
        Shot("selected-look");
        Click(ClassicColorsLink);
        Require(_preferenceId == "Theme", "palette link");
        CheckSelection(cards, null, "custom colors");
        var lyrics = Look.LyricsBackdrop;
        foreach (var card in cards.Skip(2).Concat(cards.Take(2)))
        {
            Click(card);
            CheckSelection(cards, card, "preview color " + card.Tag);
            Require(PreviewTitle.Text == System.Windows.Automation.AutomationProperties.GetName(card), "palette title");
            if (card == ThemeCardDynamic) Shot("selected-dark");
            Require(Look.LyricsBackdrop == lyrics && Look.Glass == "High", "colors overwrote full preset");
            Require(_settings.ThemePreset == savedKey && _settings.Appearance == original, "draft must stay private");
        }
        Click(CompareSkinButton);
        CheckSelection(cards, ThemeCardRosePaper, "compare original");
        Click(CompareSkinButton);
        CheckSelection(cards, ThemeCardPorcelain, "return to preview");
        Click(_tabButtons["Library"]);
        CheckSelection(tiles, null, "custom preset");
        Click(_tabButtons["Theme"]);
        CheckSelection(cards, ThemeCardPorcelain, "back to palette");
        Click(UndoLookButton);
        CheckSelection(cards, ThemeCardRosePaper, "undo palette");
        Console.WriteLine("PASS 6 previews, 6 color shortcuts, custom, compare and undo");
        Click(ChoiceMode.Children.OfType<Button>().First());
        Click(ApplySkinButton, 450);
        Require(!_isSettingsOpen && _settings.Appearance?.Mode == "Dark", "apply");
        Click(SettingsBtn, 330);
        Click(_preferenceButtons[PreferenceGroups[2]]);
        Click(_tabButtons["Layout"]);
        Stable("desktop");
        foreach (var (term, destination) in new[] { ("整体不透明度", "Typeface"), ("底板不透明度", "Color"), ("其他全屏窗口", "Visibility") })
        {
            PreferenceSearch.Text = "桌面歌词 " + term;
            Pump();
            var hit = PrefResults.Children.OfType<Button>().Single(b => Equals(b.Tag, destination));
            Click(hit);
            Require(_preferenceId == destination && DesktopEnabled.IsVisible && PinLyricsBox.IsVisible &&
                DesktopLocked.IsVisible && DesktopPassThrough.IsVisible, "desktop search " + term);
            Stable("desktop " + term);
        }
        Click(DesktopSettingsBack);
        Require(DesktopEditorHost.Content == null, "back");
        Click(PrefClose, 350);
        Pump(600);
        var saved = AppSettingsService.Load();
        Require(saved.WaitForNextLyric && saved.LyricSweepSpeedPercent == 38.5 && saved.LyricsFont == PlayerFonts.Follow && saved.ShowLyricsTranslation != oldTranslation &&
            saved.Appearance?.Mode == "Dark", "settings did not persist");
        Console.WriteLine($"PASS {checkedRoutes} routes, stable dimensions + origin, query, fonts, lyrics, draft apply/cancel, persisted settings");
    }
}
