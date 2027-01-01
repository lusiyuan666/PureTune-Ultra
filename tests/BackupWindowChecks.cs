using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using CloudLitePlayer;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

// Run separately on an STA with a fresh --data-dir. No App.OnStartup, Show,
// credential loading from the installed player, or native file-picker automation.
internal static class BackupWindowChecks
{
    private sealed class TestApp : App
    {
        protected override void OnStartup(StartupEventArgs e) { }
    }

    [STAThread]
    public static void Main()
    {
        string path = AppPaths.DataDirectory;
        if (!Environment.GetCommandLineArgs().Contains("--check-backup-window") ||
            !Environment.GetCommandLineArgs().Contains("--data-dir") ||
            Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
            throw new InvalidOperationException("Use a new, empty --data-dir for the WPF check.");
        var app = new TestApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var frame = new DispatcherFrame();
        var check = app.Dispatcher.InvokeAsync(RunCheck).Task.Unwrap();
        _ = check.ContinueWith(_ => app.Dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        check.GetAwaiter().GetResult();
        Console.WriteLine("PASS isolated WPF");
    }

    private sealed class Offline : HttpMessageHandler
    {
        public int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Count);
            throw new Exception("unexpected request");
        }
    }

    private static async Task RunCheck()
    {
        var w = new MainWindow();
        var root = (FrameworkElement)w.Content;
        var ty = w.GetType();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        object? Call(string name, params object?[] args) => ty.GetMethod(name, flags)!.Invoke(w, args);
        T Field<T>(string name) => (T)ty.GetField(name, flags)!.GetValue(w)!;
        void Set(string name, object? arg) => ty.GetField(name, flags)!.SetValue(w, arg);
        void Layout(double width = 1160) { root.Measure(new Size(width, 740)); root.Arrange(new Rect(0, 0, width, 740)); root.UpdateLayout(); }
        void Check(bool cond, string msg) { if (!cond) throw new Exception(msg); }
        var settings = Field<AppSettings>("_settings");
        settings.ActiveSource = MusicSource.Netease;
        Set("_isSettingsOpen", true);
        var qqHttp = new Offline();
        var neHttp = new Offline();
        using var ne = new NeteaseApiClient(neHttp); ne.CurrentUser.UserId = 210;
        using var qq = new QQMusicApiClient(qqHttp);
        typeof(QQMusicApiClient).GetMethod("ApplyCookieString", flags)!.Invoke(qq, ["uin=456; qqmusic_key=fixture"]);
        Set("_api", ne); Set("_qq", qq);
        var neKey = new PlaylistOwner(MusicSource.Netease, "210", 789);
        var qqKey = new PlaylistOwner(MusicSource.QQ, "456", -22);
        var list = new PlaylistItem { Id = 789, Source = MusicSource.Netease, IsMine = true, Name = "测试歌单", ExternalKind = 0 };
        Field<System.Collections.ObjectModel.ObservableCollection<PlaylistItem>>("_userPlaylists").Add(list);
        Call("SyncSidebarPlaylistGroups");
        var qlist = new PlaylistItem { Id = -22, Source = MusicSource.QQ, IsMine = true, Name = "测试2" };
        Call("RememberList", qlist, qqKey);
        var names = Field<Dictionary<PlaylistOwner, string>>("_backupNames");
        var scope = new PlaylistBackupScope(new Dictionary<MusicSource, string> { { neKey.Platform, neKey.User }, { qqKey.Platform, qqKey.User } }, names);
        var data = AppPaths.DataDirectory;
        var source = new CrossPlaylistStore(Path.Combine(data, "donor")); var file = Path.Combine(data, "backup.json");
        var dest = Field<CrossPlaylistStore>("_crossStore");
        await source.OrderAsync(qqKey, [], [-3, -2, -1]);
        await source.ChangeAsync(neKey, [new TrackItem { Id = -500, Name = "Song", Source = MusicSource.QQ, ExternalId = "m500" }], false);
        await source.OrderAsync(neKey, await source.LoadAsync(neKey), [2, 1]);
        await source.ExportAsync(file, scope, () => true);
        var activeView = ty.GetProperty("_activeViewKey", flags)
            ?? throw new MissingMemberException(ty.FullName, "_activeViewKey");
        activeView.SetValue(w, "pl_789");
        Call("ShowTrackView", list.Name, "test", null);
        Set("_openOwner", neKey); Set("_openPlaylist", list);
        // Reflection does not supply the optional background refresh and scroll offset.
        Call("ReplaceCurrentTracks", new List<TrackItem> { new() { Id = 1, Name = "A", Source = MusicSource.Netease }, new() { Id = 2, Name = "B", Source = MusicSource.Netease } }, false, false, 0d);
        Layout();
        Task Restore() => (Task)Call("RestoreBackupAsync", file, scope, (Func<bool>)(() => true))!;
        async Task Decide(bool yes)
        {
            var action = Restore();
            for (int i = 0; i < 120 && w.RoamPrompt.Visibility != Visibility.Visible && !action.IsCompleted; i++) await Task.Delay(10);
            Layout();
            if (action.IsFaulted) await action;
            Check(w.RoamPrompt.Visibility == Visibility.Visible && w.OrderPromptText.Text.Contains("测试2") && w.OrderPromptText.Text.Contains("测试歌单") && w.RoamAccept.Content.ToString() == "确认恢复", "preview " + w.BackupStatus.Text);
            Check((await dest.LoadSnapshotAsync(qqKey)).NativeOrder.Length == 0, "before confirmation");
            Call(yes ? "RoamAccept_Click" : "RoamCancel_Click", yes ? w.RoamAccept : w.RoamCancel, new RoutedEventArgs());
            await action.WaitAsync(TimeSpan.FromSeconds(5)); Layout();
        }
        await Decide(false);
        Check((await dest.LoadSnapshotAsync(neKey)).Rows.Length == 0 && w.BackupStatus.Text.Contains("已取消"), "cancel");
        await Decide(true);
        Check(w.TracksListBox.Items.Cast<TrackItem>().Select(t => t.Id).SequenceEqual(new long[] { -500, 2, 1 }) && list.ImportedCount == 1, "immediate UI " + w.BackupStatus.Text);
        Check((await dest.LoadSnapshotAsync(qqKey)).NativeOrder.Length == 3, "inactive platform order");
        await Restore().WaitAsync(TimeSpan.FromSeconds(5));
        Check(w.BackupStatus.Text.Contains("无须写入") && w.RoamPrompt.Visibility != Visibility.Visible, "duplicate");
        Check(qqHttp.Count == 0 && neHttp.Count == 0, "network writes");
        Console.WriteLine("PASS WPF preview, cancel, apply, visible order and count, second platform, repeat; QQ requests=" + qqHttp.Count + ", NE requests=" + neHttp.Count);
    }
}
