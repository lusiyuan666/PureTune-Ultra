using System.IO;
using System.Linq;
using System.Reflection;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using System.Windows.Threading;
using CloudLitePlayer;
using CloudLitePlayer.Views;
using CloudLitePlayer.Services;
using CloudLitePlayer.Models;

internal static class QqLabWindowChecks
{
    private sealed class LabApp : App { protected override void OnStartup(StartupEventArgs e) {} }
    private static string dir = "";
    private static void Expect(bool ok, string reason)
    {
        if(!ok) throw new InvalidOperationException(reason);
    }
    static void Pump(int ms)
    {
        var frame=new DispatcherFrame();
        var timer=new DispatcherTimer{ Interval=TimeSpan.FromMilliseconds(ms) };
        timer.Tick+=(_,_)=>{ timer.Stop(); frame.Continue=false; };
        timer.Start(); Dispatcher.PushFrame(frame);
    }
    static void WaitCheck(QqListenWindow w)
    {
        for(int i=0; i<100 && w.Again.Content.ToString()=="检查中…"; i++) Pump(20);
        Expect(w.Again.Content.ToString()!="检查中…","stalled"); w.UpdateLayout();
    }
    static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,b));
    static void Save(QqListenWindow w, string name)
    {
        w.UpdateLayout();
        double scale=VisualTreeHelper.GetDpi(w).DpiScaleX;
        var root=(FrameworkElement)w.Content;
        var img=new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth*scale),(int)Math.Ceiling(root.ActualHeight*scale),96*scale,96*scale,PixelFormats.Pbgra32);
        img.Render(root);
        var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(img));
        using var f=File.Create(Path.Combine(dir,name+".png"));png.Save(f);
        if(w.QrCard.IsVisible)
        {
            var start=w.SongCode.TranslatePoint(new Point(0,0),w.Body).Y;
            Expect(start >= 0 && start + w.SongCode.ActualHeight <= w.Body.ActualHeight+1, "uncropped QR");
        }
        var buttons=new[] {w.Arm,w.Later,w.Again,w.Play}.Where(b=>b.IsVisible).ToArray();
        double right=0;
        foreach(var button in buttons)
        {
            double x=button.TranslatePoint(new Point(0,0),root).X;
            Expect(x>=right-1 && x+button.ActualWidth<=root.ActualWidth && button.ActualWidth>64,"button overflow "+name);
            right=x+button.ActualWidth;
        }
        Console.WriteLine($"WPF {name} {img.PixelWidth}x{img.PixelHeight} buttons={buttons.Length} status={w.First.Text}/{w.Next.Text}");
    }
    private static void Invoke(QqListenWindow w, string name) =>
        typeof(QqListenWindow).GetMethod(name,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(w,[w,EventArgs.Empty]);
    private static QqListenWindow View(ListenProbe probe,TrackItem track, bool small = false)
    {
        var w = new QqListenWindow(probe,track) {ShowActivated=false, ShowInTaskbar=false,
            WindowStartupLocation=WindowStartupLocation.Manual, Left=-16800, Top=-15800 };
        if(small)w.MaxHeight=360;
        w.Show(); WaitCheck(w);return w;
    }
    internal static Task<HttpResponseMessage> MockOriginal(Uri uri, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var bytes = new byte[32768];
        bytes[0] = bytes[417] = 0xff;
        bytes[1] = bytes[418] = 0xfb;
        bytes[2] = bytes[419] = 0x90;
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentLength = 3200411;
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
    }

    [STAThread] static int Main(string[] args)
    {
        try
        {
            Expect((args.Length==5 || args.Length==6 && args[5]=="--playback") && args[0]=="--data-dir" && args[2]=="/NOLAUNCH" &&
                args[3]=="--renders" && !Directory.Exists(args[4]),"fresh renders directory required");
            dir=Path.GetFullPath(args[4]);
            Expect(AppPaths.DataDirectory==Path.GetFullPath(args[1]) && AppPaths.DataDirectory!=dir &&
                !Directory.Exists(AppPaths.DataDirectory),"isolated test data required");
            Directory.CreateDirectory(dir);
            var app=new LabApp{ShutdownMode=ShutdownMode.OnExplicitShutdown}; app.InitializeComponent();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            Expect(BuildInfo.ReleaseChannel==UpdateConfig.Stable && !BuildInfo.DisplayVersion.EndsWith(" Beta"),
                "stable build identity");
            var settings=AppSettingsService.Load();
            Expect(settings.UpdateChannel==UpdateConfig.Stable,"new stable install");
            Directory.CreateDirectory(AppPaths.DataDirectory);
            var path=Path.Combine(AppPaths.DataDirectory,"settings.json");
            foreach(var channel in new[] {UpdateConfig.Beta,UpdateConfig.Stable})
            {
                File.WriteAllText(path,System.Text.Json.JsonSerializer.Serialize(new {
                    UpdateChannel=channel, AutoCheckUpdates=false,
                    QqFreeListenScope=2, QqAutoOfflineCache=true, NeteaseFreeListenScope=2,
                    NeteaseAutoOfflineCache=true, FreeSnapshotLimitMb=4096
                }));
                var restored=AppSettingsService.Load();
                Expect(restored.UpdateChannel==channel && !restored.AutoCheckUpdates,"preserve update preference");
                Expect(restored.NeteaseFreeListenScope==FreeListenScope.Global && restored.NeteaseAutoOfflineCache &&
                    restored.FreeSnapshotLimitMb==4096, "preserve NetEase settings when reading an older profile");
                AppSettingsService.Save(restored);
                using var saved=System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                Expect(!saved.RootElement.TryGetProperty("QqFreeListenScope", out _) &&
                    !saved.RootElement.TryGetProperty("QqAutoOfflineCache", out _) &&
                    saved.RootElement.TryGetProperty("NeteaseFreeListenScope", out _), "retire only QQ reward keys");
            }
            Expect(settings.AutoCheckUpdates && settings.SmartSourceFallback &&
                settings.ActiveSource==MusicSource.Netease,"standard app defaults");
            using var accounts=QqListenChecks.Client(new QqListenChecks.Api());
            using var cloud=new NeteaseApiClient(new NeteaseListeningChecks.Reply());
            var m = new MainWindow(accounts,cloud);
            Expect(m.AutoUpdateBox.Visibility==Visibility.Visible && m.UpdateChannelPicker.Visibility==Visibility.Visible,
                "updates available");
            Expect(m.ValidateLabMenu(),"NetEase-only access and ordinary QQ file actions");
            m.VerifyFreeListeningUi(dir, Pump);
            if (args.Length == 6)
            {
                var playback = m.VerifyEarlySeeksAsync();
                while (!playback.IsCompleted) Pump(10);
                playback.GetAwaiter().GetResult();
            }
            m.ApplyLabColors(true);
            var track=new TrackItem { Source=MusicSource.Netease, Id=71, DurationMs=200000, Fee=1,
                Name="城市的另一面（演示曲目）", Artists="PureTune 测试音频" };
            var preview=NeteaseListeningChecks.Audio(128001, trial:new { start=0, end=30 });
            var full=NeteaseListeningChecks.Audio(128002);
            var api=new NeteaseListeningChecks.Reply { Item=preview };
            using var client=new NeteaseApiClient(api);
            client.CurrentUser.UserId=9001;
            client.CurrentUser.MembershipKnown=true;
            int reads=0;
            Task<HttpResponseMessage> Read(Uri uri, CancellationToken ct)
            {
                Expect(uri.Host=="m7.music.126.net" && uri.Scheme=="https", "only the expected synthetic media");
                reads++;
                return MockOriginal(uri,ct);
            }
            long now=2000;
            var p=new NeteaseListenProbe(client,track,Read,()=>now);
            var w=View(p,track);
            Expect(w.First.Text.Contains("仅可试听") && !w.Play.IsVisible && w.Arm.IsVisible,"initial");
            Save(w,"before");
            Expect(w.CopyResult.IsEnabled,"can copy");
            Click(w.Phone);Pump(60);Expect(w.QrCard.IsVisible && w.SongCode.Source!=null,"QR");Save(w,"qr");
            Click(w.Phone);Pump(45);Expect(!w.QrCard.IsVisible,"close QR");
            var requests=api.Calls;
            Click(w.Arm); Invoke(w,"ActivatedWindow"); Pump(25);
            Expect(requests==api.Calls,"activation without leaving");
            Invoke(w,"DeactivatedWindow");
            api.Item=full;
            Invoke(w,"ActivatedWindow"); WaitCheck(w);
            Expect(w.Next.Text.Contains("可读") && w.Play.IsVisible && reads==1,"recheck");
            Save(w,"after");
            Expect(!w.Later.IsVisible && !w.Arm.IsVisible && w.Play.Content.ToString()=="播放 网易云 原曲","no timer needed");
            now+=60001;Invoke(w,"RecheckTick");Pump(30);
            Expect(w.Play.IsVisible && w.Play.Content.ToString()=="重新检查并播放","refresh expired URL");
            requests=api.Calls;
            Invoke(w,"DeactivatedWindow"); Invoke(w,"ActivatedWindow");Pump(25);
            Expect(requests==api.Calls,"already consumed");
            api.Item=preview;
            Click(w.Again);WaitCheck(w);
            Expect(w.Next.Text.Contains("仅可试听") && !w.Play.IsVisible,"preview");
            Save(w,"short");
            Click(w.Arm);Click(w.Arm);requests=api.Calls;
            Invoke(w,"DeactivatedWindow"); Invoke(w,"ActivatedWindow");Pump(25);
            Expect(requests==api.Calls,"opt out");
            Click(w.Later);Save(w,"timer");
            now+=59000;Invoke(w,"DeactivatedWindow");Invoke(w,"ActivatedWindow");Pump(25);
            Expect(requests==api.Calls && w.Later.Content.ToString()!.Contains("1 秒"),"waiting for phone");
            api.Item=full;
            now+=1000;Invoke(w,"RecheckTick");WaitCheck(w);
            Expect(requests<api.Calls && w.Play.IsVisible && w.IsVisible,"timed result, no autoplay");
            requests=api.Calls;
            now+=63000;Invoke(w,"RecheckTick");Invoke(w,"ActivatedWindow");Pump(25);
            Expect(requests==api.Calls,"timer consumed");
            api.Item=preview;
            Click(w.Again);WaitCheck(w);Click(w.Later);Click(w.Again);WaitCheck(w);requests=api.Calls;
            now+=62000;Invoke(w,"RecheckTick"); Pump(25);
            Expect(requests==api.Calls && !w.Play.IsVisible,"manual check supersedes timer");
            Click(w.Later);
            track.Id=72;now+=60000;Invoke(w,"RecheckTick");Pump(25);
            Expect(requests==api.Calls && !w.Again.IsEnabled && !w.Play.IsVisible && !w.Later.IsVisible &&
                !w.CopyResult.IsEnabled && !w.Phone.IsEnabled,"discard automatic check on change");
            track.Id=71;
            w.Close();
            m.ApplyLabColors(false);
            client.CurrentUser.VipType=11;
            api.Item=full;
            var v=View(new NeteaseListenProbe(client,track,Read),track);
            Expect(v.Conclusion.Text.Contains("会员"),"member");
            Save(v,"member");v.Close();
            client.CurrentUser.VipType=0;
            var oneShot=new NeteaseListenProbe(client,track,Read,()=>now);
            var revalidate=new QqListenWindow(oneShot,track) { ShowActivated=false,ShowInTaskbar=false,
                WindowStartupLocation=WindowStartupLocation.Manual, Left=-16800, Top=-15800 };
            var decision=revalidate.ShowCheckAsync();
            WaitCheck(revalidate);
            Expect(revalidate.IsFor(track) && !decision.IsCompleted && revalidate.Play.IsVisible,"explicit playback only");
            now+=60000;api.Item=preview;
            Click(revalidate.Play);WaitCheck(revalidate);
            Expect(!decision.IsCompleted && !revalidate.Play.IsVisible && !oneShot.HasFreshPlayback,"expired grant refused");
            api.Item=full;Click(revalidate.Again);WaitCheck(revalidate);
            Expect(!decision.IsCompleted && revalidate.Play.IsVisible,"recheck cannot start playback");
            Click(revalidate.Play);Pump(40);
            Expect(decision.IsCompletedSuccessfully && decision.Result && !revalidate.IsFor(track) &&
                oneShot.TakePlayback(track)!=null && oneShot.TakePlayback(track)==null,"one explicit play");
            var closing=new QqListenWindow(new NeteaseListenProbe(client,track,Read),track){ ShowActivated=false,ShowInTaskbar=false,
                WindowStartupLocation=WindowStartupLocation.Manual, Left=-16800, Top=-15800 };
            var dismissed=closing.ShowCheckAsync();WaitCheck(closing);closing.Close();Pump(25);
            Expect(dismissed.IsCompletedSuccessfully && !dismissed.Result,"close never starts playback");
            using var guest=new NeteaseApiClient(new NeteaseListeningChecks.Reply());
            track.Name=new string('曲',120);track.Artists=new string('A',250);
            var g=View(new NeteaseListenProbe(guest,track,Read),track,true);
            Expect(g.Conclusion.Text.Contains("游客")&&!g.Arm.IsVisible,"guest");
            Save(g,"compact");
            Click(g.Phone);Pump(100);Save(g,"compact-qr");g.Close();
            using var stopped=new CancellationTokenSource();
            async Task<HttpResponseMessage> Block(Uri uri, CancellationToken ct)
            {
                try { await Task.Delay(Timeout.Infinite,ct); }
                finally { stopped.Cancel(); }
                return await MockOriginal(uri,ct);
            }
            var cancel=new QqListenWindow(new NeteaseListenProbe(client,track,Block),track){ ShowActivated=false,
                ShowInTaskbar=false, WindowStartupLocation=WindowStartupLocation.Manual, Left=-16800,Top=-15800 };
            cancel.Show();Pump(75);Expect(cancel.Again.Content.ToString()=="检查中…","pending");
            cancel.Close();Pump(100);
            Expect(cancel.Play.Visibility==Visibility.Collapsed && stopped.IsCancellationRequested,"cancelled");
            Console.WriteLine("PASS lab UI, zero external account actions");
            Environment.Exit(0);return 0;
        }
        catch(Exception e){ Console.WriteLine("FAIL "+e.GetType().Name+" "+e.Message+" "+e.StackTrace?.Split('\n').FirstOrDefault()); Environment.Exit(2);return 2; }
    }
}
namespace CloudLitePlayer
{
    public partial class MainWindow
    {
        internal bool ValidateLabMenu()
        {
            _settings.NeteaseFreeListenScope=FreeListenScope.Platform;
            _api.CurrentUser.UserId=9001;
            _api.CurrentUser.MembershipKnown=true;
            var track=QqListenChecks.Song();
            bool Valid(MusicSource source, bool collectOnly, Visibility expected)
            {
                track.Source=source;
                SetSongMenuTrack(track,collectOnly);
                SongMenuTrack.Measure(new Size(252,double.PositiveInfinity));
                SongMenuTrack.Arrange(new Rect(0,0,252,SongMenuTrack.DesiredSize.Height));
                Console.WriteLine($"menu {source} collectOnly={collectOnly} {QqAccessAction.Visibility} {QqAccessAction.ActualWidth:F0}x{QqAccessAction.ActualHeight:F3} Save={SaveSongAction.ActualWidth:F2} cache={CacheSongAction.ActualWidth:F2} files={SongFileActions.Visibility}");
                return QqAccessAction.Visibility == expected &&
                    (expected==Visibility.Collapsed || (QqAccessAction.ActualHeight >=31 && QqAccessAction.ActualWidth >= 76 && SaveSongAction.ActualWidth >= 76 && CacheSongAction.ActualWidth >= 76));
            }
            _player.SetQueueAndSelect([track],track);
            UpdateQualityPopupForSource(MusicSource.QQ);
            if(QqQualityAccess.Visibility!=Visibility.Collapsed || !Valid(MusicSource.QQ,false,Visibility.Collapsed)
                || SaveSongAction.Visibility!=Visibility.Visible || SaveSongAction.ActualWidth<100 ||
                CacheSongAction.Visibility!=Visibility.Visible || CacheSongAction.ActualWidth<100)return false;
            UpdateQualityPopupForSource(MusicSource.Netease);
            if(QqQualityAccess.Visibility!=Visibility.Collapsed)return false;
            track.Source=MusicSource.Netease;
            UpdateQualityPopupForSource(MusicSource.Netease);
            return QqQualityAccess.Visibility==Visibility.Visible && Valid(MusicSource.QQ,true,Visibility.Collapsed)
                && Valid(MusicSource.Netease,false,Visibility.Visible) && Valid(MusicSource.Netease,true,Visibility.Collapsed)
                && Valid(MusicSource.Local,false,Visibility.Collapsed)
                && Valid(MusicSource.QQ,false,Visibility.Collapsed);
        }
        internal void ApplyLabColors(bool light) => ApplyShellTextContrast(light, Color.FromRgb(250,45,72));
    }
}
