using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

// Compiled only by QqListenLab.targets. Synthetic accounts and in-memory replies only.
public partial class MainWindow
{
    internal MainWindow(QQMusicApiClient qq, NeteaseApiClient cloud) : this()
    {
        _qq = qq;
        _api = cloud;
        Loaded -= MainWindow_Loaded;
        ContentRendered -= AfterInitialLayout;
        _fullscreenWatchTimer.Stop();
        ShowActivated = ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = Top = -15000;
        Width = 1100;
        Height = 740;
        _settings.ReportQqListening = _settings.ReportNeteaseListening = false;
    }

    protected override void OnSourceInitialized(EventArgs e) => ApplyTextDpi(VisualTreeHelper.GetDpi(this));

    private static void Snapshot(FrameworkElement control, string path)
    {
        control.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(1.5 * control.ActualWidth),
            (int)Math.Ceiling(1.5 * control.ActualHeight), 144, 144, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            var bounds = new Rect(new Point(), control.RenderSize);
            drawing.DrawRectangle(Brushes.WhiteSmoke, null, bounds);
            drawing.DrawRectangle(new VisualBrush(control) { Stretch = Stretch.Fill }, null, bounds);
        }
        image.Render(visual);
        var png = new PngBitmapEncoder();
        var bytes = new byte[image.PixelWidth * image.PixelHeight * 4];
        image.CopyPixels(bytes, image.PixelWidth * 4, 0);
        if (!bytes.Any(v => v < 220)) throw new InvalidOperationException("Empty WPF rendering " + Path.GetFileName(path));
        png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(path);
        png.Save(file);
    }

    internal void VerifyFreeListeningUi(string dir, Action<int> pump)
    {
        int checks = 0;
        void Require(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException("Listening UI: " + reason);
            ++checks;
        }
        void Wait(Func<bool> condition, string reason)
        {
            for (int i = 0; i < 200 && !condition(); i++) pump(15);
            Require(condition(), reason);
        }
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
        void Switch(MusicSource source)
        {
            _settings.ActiveSource = source;
            UpdateSourceVisuals();
            UpdateLayout();
        }
        var qq = MusicSource.QQ;
        var ne = MusicSource.Netease;
        void Scope(MusicSource source, FreeListenScope value)
        {
            var options = source == qq ? QqFreeListenOptions : NeteaseFreeListenOptions;
            Click(options.Children.OfType<Button>().Single(b => b.Tag as string == value.ToString()));
            Require(ScopeFor(source) == value, "scope selection");
        }
        var track = QqListenChecks.Song();
        var netSong = new TrackItem { Id = 71, Name = "片段练习", Artists = "演示歌手", Fee = 1,
            Source = ne, DurationMs = 200000 };
        _player.SetQueueAndSelect([track], track);
        Show();
        Switch(ne);
        Scope(qq, FreeListenScope.Platform);
        BeginPanel(false);
        SettingsOverlay.Visibility = Visibility.Visible;
        UpdateLayout();
        FreeListenSettings.BringIntoView();
        pump(100);
        UpdateLayout();
        Require(FreeListenSettings.IsVisible && QqFreeListenRow.IsVisible && NeteaseFreeListenRow.IsVisible,
            "both accounts have their own settings");
        Require(NeteaseFreeListenRow.ActualWidth > 295 && QqFreeListenOptions.ActualWidth >= 200, "settings fit");
        Snapshot(FreeListenSettings, Path.Combine(dir, "free-settings.png"));
        Require(QqAutoCacheRow.IsVisible && NeteaseAutoCacheRow.IsVisible && AutoCacheEnabled(qq) &&
            AutoCacheEnabled(ne), "independent offline cache controls");
        QqAutoCache.IsChecked = false;
        QqAutoCache.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, QqAutoCache));
        Require(!AutoCacheEnabled(qq) && AutoCacheEnabled(ne), "switch does not affect other provider");
        QqAutoCache.IsChecked = true;
        QqAutoCache.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, QqAutoCache));
        UpdateSongStorageOptions();
        void SetLimit(int n) => Click(SongCacheOptions.Children.OfType<Button>().Single(b => b.Tag as string == n.ToString()));
        SetLimit(0);
        Require(!AutoCacheEnabled(ne) && !QqAutoCache.IsEnabled, "cache disabled");
        SetLimit(20480);
        Require(AutoCacheEnabled(qq) && SongLimitLabel.Text == "20 GB", "20 GB preset");
        SongCacheCustom.Text = "100.5";
        Click(ApplyCacheLimit);
        Require(_settings.SongCacheLimitMb == 20480, "reject over-limit value");
        SongCacheCustom.Text = "7.5";
        Click(ApplyCacheLimit);
        Require(_settings.SongCacheLimitMb == 7680, "custom capacity");
        SetLimit(2048);
        SongStoragePanel.BringIntoView();
        pump(130);
        Snapshot(SongStoragePanel, Path.Combine(dir, "storage.png"));
        SettingsOverlay.Visibility = Visibility.Collapsed;
        _isSettingsOpen = false;
        SetSongMenuTrack(netSong, false);
        SongMenuHost.Opacity = 1;
        SongMenuTrack.Measure(new Size(252, double.PositiveInfinity));
        SongMenuTrack.Arrange(new Rect(0, 0, 252, SongMenuTrack.DesiredSize.Height));
        Snapshot(SongMenuTrack, Path.Combine(dir, "track-menu.png"));
        var replies = new QqListenChecks.Api { Code = 0 };
        var audio = new QqListenChecks.Cdn { Content = QqListenChecks.Movie(30) };
        using var cdn = new HttpClient(audio);
        using var account = QqListenChecks.Client(replies);
        var qprobe = new QqListenProbe(account, track, cdn);
        BeginFreeListenCheck(qprobe, false);
        Wait(() => _freeListenRuns.TryGetValue(qq, out var run) && run.Heading != null, "detect short QQ media");
        var qrun = _freeListenRuns[qq];
        Require(!FreeListenCard.IsVisible && !FreeListenBadge.IsVisible, "QQ preview hidden on NetEase");
        Scope(qq, FreeListenScope.Global);
        pump(260);
        Require(FreeListenCard.IsVisible && FreeListenHeading.Text.Contains("QQ") &&
            FreeListenHeading.Text.Contains("30 秒") && !FreeListenBadge.IsVisible, "QQ global preview");
        Snapshot(FreeListenCard, Path.Combine(dir, "qq-trial.png"));
        Scope(qq, FreeListenScope.Platform);
        Require(!FreeListenCard.IsVisible, "withdraw immediately on scope change");
        Switch(qq);
        Require(FreeListenCard.IsVisible && CanOfferFreeListen(track) && !CanOfferFreeListen(netSong),
            "platform scope covers menus and prompt");
        Click(FreeListenDismiss);
        Require(!FreeListenCard.IsVisible && qrun.Wake != null, "dismiss does not cancel background");
        audio.Content = QqListenChecks.Movie(200);
        _isHiddenToTray = true;
        Hide();
        qrun.Wake!.TrySetResult();
        Wait(() => qrun.Confirmed, "hidden check recovers");
        Require(qrun.PendingNotice != null && _freeListenClock?.IsEnabled != true, "no countdown without measured time");
        _isHiddenToTray = false;
        Show();
        FreeListenResumed();
        Require(FreeListenBadge.IsVisible && FreeListenStatus.Text == "QQ免费听已生效" &&
            ToastText.Text.Contains("已恢复") && qrun.PendingNotice == null && !FreeListenCard.IsVisible, "inline success");
        Switch(ne);
        Require(!FreeListenBadge.IsVisible && !ToastBanner.IsVisible, "no stale QQ toast after switching");
        Scope(qq, FreeListenScope.Global);
        Require(FreeListenBadge.IsVisible && _badgeOwner == qrun, "show global confirmation");
        var reply = new NeteaseListeningChecks.Reply
        {
            Item = NeteaseListeningChecks.Audio(128001, trial: new { start = 0, end = 30 })
        };
        using var net = new NeteaseApiClient(reply);
        net.CurrentUser.UserId = _api.CurrentUser.UserId;
        net.CurrentUser.MembershipKnown = true;
        Task<HttpResponseMessage> Read(Uri uri, CancellationToken ct)
        {
            var bytes = new byte[32768];
            bytes[0] = bytes[417] = 0xff;
            bytes[1] = bytes[418] = 0xfb;
            bytes[2] = bytes[419] = 0x90;
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentLength = 3200411;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
        var nprobe = new NeteaseListenProbe(net, netSong, Read);
        BeginFreeListenCheck(nprobe, false);
        Wait(() => FreeListenCard.IsVisible, "detect NetEase preview");
        var nrun = _freeListenRuns[ne];
        Require(_freeListenRuns.Count == 2 && _badgeOwner == qrun && _cardOwner == nrun &&
            FreeListenHeading.Text.Contains("网易云"), "independent notifications");
        QqListenChecks.Login(_qq, "125", member: true);
        RefreshFreeListenAccounts();
        UpdateQualityPopupForSource(qq);
        SetSongMenuTrack(track, false);
        Click(QqAccessAction);
        StartFreeListenCheck(track);
        Require(!_freeListenRuns.ContainsKey(qq) && !FreeListenBadge.IsVisible && !CanOfferFreeListen(track) &&
            QqFreeListenRow.Visibility == Visibility.Collapsed && QqQualityAccess.Visibility == Visibility.Collapsed &&
            QqAccessAction.Visibility == Visibility.Collapsed && _cardOwner == nrun, "paid QQ silent; NetEase kept");
        Switch(qq);
        Require(!FreeListenCard.IsVisible, "platform-only NetEase");
        Scope(ne, FreeListenScope.Global);
        Require(_cardOwner == nrun && FreeListenCard.IsVisible && !CanOfferFreeListen(track), "NetEase on QQ");
        reply.Item = NeteaseListeningChecks.Audio(128002);
        Click(FreeListenRecheck);
        Wait(() => nrun.Confirmed && FreeListenBadge.IsVisible, "recheck targets NetEase");
        Require(!FreeListenCard.IsVisible && FreeListenStatus.Text.StartsWith("网易云") &&
            !FreeListenStatus.Text.Contains(':') && Application.Current.Windows.OfType<QqListenWindow>().Count() == 0,
            "recovery without countdown or modal");
        var clock = FreeReminder(ne).Clock;
        clock.Observe(600, nprobe.Now - 6000);
        clock.Observe(594, nprobe.Now);
        RefreshFreeListenBadge();
        Require(FreeListenStatus.Text.Contains("09:") && _freeListenClock?.IsEnabled == true, "confirmed timer");
        FreeListenCountdownBox.IsChecked = false;
        FreeListenCountdownBox.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, FreeListenCountdownBox));
        Require(!FreeListenStatus.Text.Contains(':') && _freeListenClock?.IsEnabled == false &&
            FreeListenBadge.IsVisible, "countdown independently disabled");
        Scope(ne, FreeListenScope.Off);
        Wait(() => nrun.Done, "cancel disabled platform");
        Require(!FreeListenBadge.IsVisible && !FreeListenCard.IsVisible && !CanOfferFreeListen(netSong) &&
            _freeListenRuns.Count == 0 && !ToastBanner.IsVisible, "off removes all related UI");
        AppSettingsService.Save(_settings);
        var saved = AppSettingsService.Load();
        Require(saved.QqFreeListenScope == FreeListenScope.Global && saved.NeteaseFreeListenScope == FreeListenScope.Off &&
            !saved.ShowFreeListenCountdown, "restore independent choices");
        _api.CurrentUser.VipType = 11;
        RefreshFreeListenAccounts();
        Require(FreeListenSettings.Visibility == Visibility.Collapsed && !AutoCacheEnabled(qq) &&
            !AutoCacheEnabled(ne) && !NeteaseAutoCacheRow.IsVisible && !QqAutoCacheRow.IsVisible,
            "both paid, no free surfaces or automated transfers");
        _api.CurrentUser.VipType = 0;
        _api.CurrentUser.MembershipKnown = false;
        QqListenChecks.Login(_qq, "126", synced: false);
        RefreshFreeListenAccounts();
        Require(FreeListenSettings.Visibility == Visibility.Collapsed && !CanOfferFreeListen(track) &&
            !CanOfferFreeListen(netSong), "unknown status is quiet");
        QqListenChecks.Login(_qq, "127");
        RefreshFreeListenAccounts();
        replies.Block = new(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginFreeListenCheck(qprobe, true);
        Wait(() => _freeListenRuns[qq].Checking, "test in-flight cancellation");
        var pending = _freeListenRuns[qq];
        QqListenChecks.Login(_qq, "128", member: true);
        RefreshFreeListenAccounts();
        replies.Block.TrySetResult();
        Wait(() => pending.Done, "stop after becoming a member");
        Require(_freeListenRuns.Count == 0 && !FreeListenCard.IsVisible && !FreeListenBadge.IsVisible &&
            !ToastBanner.IsVisible, "late response does not leak across accounts");
        // The settings menu can change another service without restarting the current song.
        Switch(qq);
        _player.SetQueueAndSelect([netSong], netSong);
        var cloudPreference = _settings.Quality;
        BeginPanel(false);
        SettingsOverlay.Visibility = Visibility.Visible;
        UpdateLayout();
        SettingsQQQualityBtn.BringIntoView();
        pump(320);
        Click(SettingsQQQualityBtn);
        pump(250);
        Require(QualOptPremium.IsVisible && QualOptMaster.IsVisible && QualOptSpatial.IsVisible &&
            Equals(OptMarkPremium.Content, "臻品") && Equals(OptMarkMaster.Content, "Hi-Res"),
            "separate premium and gold choices");
        Click(QualOptPremium);
        pump(240);
        AppSettingsService.Save(_settings);
        Require(AppSettingsService.Load().QQQuality == AudioQuality.QqPremium &&
            _settings.Quality == cloudPreference && SettingsQQQualityLabel.Text == "臻品音质",
            "save independent stereo preference");
        Click(SettingsQQQualityBtn);
        pump(250);
        Require(CheckPremium.IsVisible && !CheckMaster.IsVisible && !CheckSpatial.IsVisible,
            "single stereo choice");
        Click(QualOptMaster);
        pump(240);
        Require(_settings.QQQuality == AudioQuality.Master && Equals(SettingsQQQualityMark.Content, "Hi-Res"),
            "master preference keeps square gold badge");
        SettingsOverlay.Visibility = Visibility.Collapsed;
        _isSettingsOpen = false;
        _player.SetQueueAndSelect([track], track);
        _actualQualityTrackId = track.Id;
        _qualityCloud = (track.CloudSongId, track.CloudOwnerId);
        _actualQualitySource = _playingSource = qq;
        _actualTrackQuality = AudioQuality.QqPremium;
        UpdateQualityBadgeTexts();
        UpdateLayout();
        Click(MiniQualityBadge);
        pump(260);
        Require(CheckMaster.IsVisible && !CheckPremium.IsVisible &&
            QualBadgeTextMaster.Text != "当前播放" && QualBadgeTextPremium.Text == "当前播放" &&
            Equals(MiniQualityMark.Content, "臻品") && Equals(BigQualityMark.Content, "臻品"),
            "stereo fallback belongs to its own row, no false gold badge");
        Snapshot(QualityCard, Path.Combine(dir, "quality-split.png"));
        _actualTrackQuality = AudioQuality.Master;
        UpdateQualityBadgeTexts();
        Require(Equals(BigQualityMark.Content, "Hi-Res") && Equals(MiniQualityMark.Content, "Hi-Res") &&
            QualBadgeTextMaster.Text == "当前播放" && QualBadgeTextPremium.Text != "当前播放",
            "master playback badges");
        CloseQualityMenu();
        pump(250);
        UpdateQualityPopupForSource(ne);
        Require(QualOptPremium.Visibility == Visibility.Collapsed && Equals(OptMarkMaster.Content, "母带"),
            "NetEase vinyl has no QQ stereo row");
        Hide();
        Console.WriteLine($"PASS {checks} per-platform scope, prompt, timers, mixed membership, quality and cancellation checks");
    }
}
