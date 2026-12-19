using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Automation;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using Windows.Media.Control;

namespace CloudLitePlayer;

public partial class MainWindow
{
    [DllImport("user32.dll")]
    private static extern int GetGuiResources(IntPtr process, uint flags);

    internal async Task SmokeAsync(bool media)
    {
        Loaded -= MainWindow_Loaded;
        _fullscreenWatchTimer.Stop();
        ShowActivated = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Top = Left = -16000;
        Width = 1160;
        Height = 740;
        Show();
        await Task.Delay(250);
        static void Expect(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException(name);
        }

        string prefix = "UltraTest-" + Environment.ProcessId;
        var row = new TrackItem { Source=MusicSource.Local, Id=3000, Name=prefix, Artists="offline",
            DurationMs=100000, LocalFilePath=Path.Combine(AppPaths.DataDirectory, "absent.wav") };
        if (media)
        {
            _smtc = new SmtcService();
            Expect(_smtc.Initialize(new WindowInteropHelper(this).Handle), "SMTC startup");
            _settings.LastTrack = SavedTrackSnapshot.FromTrack(row);
            _settings.LastPositionSeconds = 24;
            RestoreLastPlaybackState();
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            async Task Verify(string title, bool timeline)
            {
                var watch = Stopwatch.StartNew();
                string last = "session unavailable";
                while (watch.Elapsed.TotalSeconds < 6)
                {
                    await Task.Delay(180);
                    foreach (var session in manager.GetSessions())
                    {
                        if (!session.SourceAppUserModelId.Contains("PureTune",StringComparison.OrdinalIgnoreCase)) continue;
                        var data = await session.TryGetMediaPropertiesAsync();
                        if (data.Title != title) continue;
                        var state = session.GetPlaybackInfo().PlaybackStatus;
                        double position = session.GetTimelineProperties().Position.TotalSeconds;
                        last = $"paused={state} thumbnail={data.Thumbnail != null} position={position:F2}";
                        if (data.Thumbnail != null && state == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused &&
                            (!timeline || Math.Abs(position-24) < 1))
                        {
                            Console.WriteLine("PASS shell " + last);
                            return;
                        }
                    }
                }
                throw new Exception(last);
            }
            await Verify(prefix, true);
            for (int n=1;n<=8;n++)
            {
                var item = new TrackItem { Source=MusicSource.Local, Id=3000+n, Name=prefix+"-"+n,
                    Artists="offline",DurationMs=100000,LocalFilePath=Path.Combine(AppPaths.DataDirectory,n+".wav") };
                _pendingResumeTrack = null;
                _player.SetQueueAndSelect([item],item);
                OnTrackChanged(item);
                _ = LoadArtworkAndAmbientAsync(item,default);
            }
            await Task.Delay(700);
            await Verify(prefix + "-8", false);
            Expect(TaskbarItemInfo.Description.Contains(prefix+"-8"), "stale taskbar");
            ResetEmptyQueue();
            _smtc.Dispose();
            return;
        }

        // Real mounted artwork and the production disk decoder. Simulate
        // reusing a hidden row for another song while saving memory.
        static string WriteCover(long id, byte shade)
        {
            string file = LocalArtwork.ManualPath(id);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            byte[] pixels = new byte[256 * 256];
            Array.Fill(pixels, shade);
            var bmp = BitmapSource.Create(256, 256, 96, 96, PixelFormats.Gray8, null, pixels, 256);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using (var stream = File.Create(file)) encoder.Save(stream);
            return LocalArtwork.Register(file, id);
        }
        var firstCover = WriteCover(444001, 80);
        var nextCover = WriteCover(444002, 200);
        var card = new System.Windows.Controls.Image { Width=160, Height=160 };
        MainShellGrid.Children.Add(card);
        AsyncImage.SetDecodeSize(card, 256);
        AsyncImage.SetUrl(card, firstCover);
        async Task<BitmapSource> LoadedCover()
        {
            for (int i=0; i<100 && card.Source==null; ++i) await Task.Delay(40);
            return card.Source as BitmapSource ?? throw new InvalidOperationException("cover did not load");
        }
        var original = await LoadedCover();
        Expect(AsyncImage.SuspendArtwork(false)>0 && card.Source==null, "large cover retained");
        card.Visibility = Visibility.Collapsed;
        AsyncImage.SetUrl(card, nextCover);
        AsyncImage.ResumeArtwork();
        Expect(card.Source==null, "invisible row eagerly reloaded");
        card.Visibility = Visibility.Visible;
        var replacement = await LoadedCover();
        byte[] pixel = new byte[8];
        replacement.CopyPixels(new Int32Rect(0,0,1,1),pixel,8,0);
        Expect(!ReferenceEquals(original, replacement) && pixel[0]==200, "stale brush on resume");
        AsyncImage.SuspendArtwork(true);
        AsyncImage.SetUrl(card, null);
        AsyncImage.ResumeArtwork();
        Expect(card.Source==null, "cleared binding came back");
        MainShellGrid.Children.Remove(card);
        Console.WriteLine("PASS mounted cover release, hidden row reuse, cleared binding and resume");

        await OpenDeviceLists();
        Expect(OnMix && DeviceBar.IsVisible, "library entry");
        DeviceName.Text = "Offline";
        DeviceAction_Click(new System.Windows.Controls.Button { Tag="new" },new RoutedEventArgs());
        await Task.Delay(400);
        Expect(ActiveMix?.Name == "Offline", "create local list");
        var other = new TrackItem { Source=MusicSource.Local, Id=3100, Name="second",
            Artists="test", LocalFilePath=Path.Combine(AppPaths.DataDirectory,"second.wav") };
        await AddDeviceSongs(ActiveMix!.Key,[row,other,row],false);
        Expect(_allTracksInView.Count==2 && SortablePlaylist(row) == null && SortablePlaylist(_allTracksInView[0])==_deviceDrag, "list insertion");
        await ReorderDevice(0,1);
        Expect(_allTracksInView[0].Id==other.Id,"device reorder");
        var removal = RemoveDeviceSongs([other]);
        await Task.Delay(300);
        Expect(_orderDecision != null && RoamPrompt.IsVisible,"delete guard");
        RoamAccept.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        await removal.WaitAsync(TimeSpan.FromSeconds(3));
        Expect(_allTracksInView.Count==1, "device removal");
        Console.WriteLine("PASS isolated device create, append, duplicate, reorder, remove");
        var raw = new List<LyricLine>{ new(){ Time=TimeSpan.Zero,Text="test", Words=[new LyricWord(0,4,0,1000)] } };
        SetLyricSweep(raw, 4000);
        SweepMode.SelectedIndex=2;
        Expect(_lyrics[0].Words.Count == 0 && raw[0].Words.Count==1, "line mode must retain word data");
        SweepMode.SelectedIndex=1;
        Expect(_lyrics[0].Words.Count == 1, "precise mode");
        SweepMode.SelectedIndex=0;
        Console.WriteLine("PASS real word data restored without a second download");
        _lyricTimingTrackKey = "QQ:mid:fixture";
        SongSweep_Click(LineSweep, new RoutedEventArgs());
        Expect(_lyrics[0].Words.Count == 0 && GlobalSweepMode == 0, "per-song line mode");
        _lyricTimingTrackKey = "Netease:id:fixture";
        RebuildSweep();
        Expect(EffectiveSweepMode == 0 && _lyrics[0].Words.Count != 0, "per-song setting leaked");
        _lyricTimingTrackKey = "QQ:mid:fixture";
        RebuildSweep();
        Expect(EffectiveSweepMode == 2 && _lyrics[0].Words.Count == 0, "per-song setting not restored");
        SongSweep_Click(UseDefaultSweep, new RoutedEventArgs());
        Expect(SongSweepMode == -1 && _lyrics[0].Words.Count == 1, "per-song reset");
        AppSettingsService.Save(_settings);
        Expect(!AppSettingsService.Load().SongSweepModes.ContainsKey(_lyricTimingTrackKey), "stale saved override");
        Console.WriteLine("PASS per-song mode, isolation, raw timing and reset");
        UpdateQualityPopupForSource(MusicSource.Netease);
        Expect(QualOptSky.Visibility == Visibility.Visible && QualOptDolby.Visibility == Visibility.Visible &&
            !Equals(OptMarkSky.Content,OptMarkSpatial.Content) && !Equals(OptMarkSky.Content,OptMarkDolby.Content), "missing distinct tiers");
        // The glass menu shows help inline, including keyboard focus, without a native tooltip.
        Expect(QualOptStandard.ToolTip == null && QualOptHigher.ToolTip == null &&
            QualOptHigher.Visibility == Visibility.Visible &&
            AutomationProperties.GetHelpText(QualOptStandard).Contains(QualBadgeTextStandard.Text) &&
            AutomationProperties.GetHelpText(QualOptHigher).Contains(QualBadgeTextHigher.Text) &&
               !string.IsNullOrWhiteSpace(QualBadgeTextStandard.Text) &&
               !string.IsNullOrWhiteSpace(QualBadgeTextHigher.Text), "basic quality tier status missing");
        UpdateQualityPopupForSource(MusicSource.QQ);
        Expect(QualOptSky.Visibility == Visibility.Collapsed && QualOptDolby.Visibility == Visibility.Collapsed &&
            QualOptHigher.Visibility == Visibility.Collapsed, "QQ tier leak");
        Expect(!string.IsNullOrWhiteSpace(QualBadgeTextStandard.Text) &&
            AutomationProperties.GetHelpText(QualOptStandard).Contains(QualBadgeTextStandard.Text), "QQ basic quality status missing");
        for (int k=0; k<80; k++)
        {
            var old = BeginTrackWork(row).Token;
            using var pending = PrefetchDeadline(10);
            var fresh = BeginTrackWork(other);
            Expect(!fresh.IsCancellationRequested && old.IsCancellationRequested && pending.IsCancellationRequested, "stale token");
        }
        Console.WriteLine("PASS quality menus and 160 request turnovers");
        var proc = Process.GetCurrentProcess();
        int gdi = GetGuiResources(proc.Handle,0);
        foreach (int count in new[]{500,5000})
        {
            var rows = Enumerable.Range(0,count).Select(i=>new TrackItem{Id=10000+i,Source=MusicSource.Local,
                Name="Offline "+i,DurationMs=6000,LocalFilePath=row.LocalFilePath}).ToArray();
            _player.SetQueueAndSelect(rows,rows[count-5]);
            _queueRowsDirty=true;
            var watch = Stopwatch.StartNew();
            SetQueueOpen(true);
            double open = watch.Elapsed.TotalMilliseconds;
            await Task.Delay(800);
            Expect(QueueListBox.Items.Count==count && QueueListBox.SelectedItem == rows[count-5], "queue locate");
            _player.SetQueueAndSelect(rows,rows[count/2]);
            RefreshQueueList();
            await Task.Delay(600);
            Expect(QueueListBox.SelectedItem == rows[count/2], "queue relocation");
            QueueListBox.ScrollIntoView(rows[count/2]);
            await Task.Delay(700);
            double TopOfRow() => ((FrameworkElement)QueueListBox.ItemContainerGenerator.ContainerFromIndex(count/2)).TranslatePoint(new Point(),this).Y;
            double y=TopOfRow();
            await Task.Delay(350);
            double diff=TopOfRow()-y;
            Expect(Math.Abs(diff)<0.01, "unstable row");
            SetQueueOpen(false);
            await Task.Delay(450);
            Console.WriteLine($"PASS {count} queue openCallMs={open:F2} deltaY={diff:F3}");
        }
        for (int i=0;i<10;i++) { SetQueueOpen(true); await Task.Delay(70); SetQueueOpen(false); await Task.Delay(70); }
        await Task.Delay(650);
        var growth=GetGuiResources(proc.Handle,0)-gdi;
        Console.WriteLine("GDI handle growth " + growth);
        Expect(growth < 64,"GDI growth");

        // Exercise actual native opens under overlapping switches, all offline.
        string audio = Path.Combine(AppPaths.DataDirectory,"rapid.wav");
        using (var file = new BinaryWriter(File.Create(audio)))
        {
            int size = 44100 * 4 * 60;
            file.Write("RIFF"u8); file.Write(36+size); file.Write("WAVEfmt "u8);
            file.Write(16); file.Write((short)1); file.Write((short)2); file.Write(44100);
            file.Write(176400); file.Write((short)4); file.Write((short)16);
            file.Write("data"u8); file.Write(size); file.BaseStream.SetLength(44+size);
        }
        await OpenLocalMusicAsync();
        await ImportLocalMusicAsync([audio], false);
        var folder = Directory.CreateDirectory(Path.Combine(AppPaths.DataDirectory, "watched")).FullName;
        WatchFolder(folder);
        for (int i = 0; i < 40 && _importingLocalMusic; i++) await Task.Delay(50);
        try
        {
            MultiTracks.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            SetBatchChecks(true);
            Expect(BatchActive && SelectedBatch().Count == 1, "initial selection");
            File.Copy(audio, Path.Combine(folder, "added.wav"));
            for (int i = 0; i < 160 && !_libraryRefreshPending; i++) await Task.Delay(50);
            Expect(_libraryRefreshPending && SelectedBatch().Count == 1 && _currentTracks.Count == 1,
                "watcher disturbed batch selection");
            CloseBatch();
            for (int i = 0; i < 60 && _currentTracks.Count != 2; i++) await Task.Delay(50);
            Expect(_currentTracks.Count == 2 && !_libraryRefreshPending && !BatchActive,
                "new track invisible after dismissing batch");
        }
        finally { WatchFolder(""); }
        Console.WriteLine("PASS live folder monitoring during batch and deferred refresh");

        var switching = Enumerable.Range(0,24).Select(i => new TrackItem { Source=MusicSource.Local,
            Id=77000+i, LocalFilePath=audio, DurationMs=60000, Name="Switch "+i }).ToArray();
        _player.RestoreOutputPreference(false, BassOutput.ListDevices().Last().Id);
        var starts = new List<Task>();
        foreach (var item in switching)
        {
            _player.SetQueueAndSelect(switching,item);
            starts.Add(PlayTrackAsync(item));
            await Task.Delay(40);
        }
        await Task.WhenAll(starts).WaitAsync(TimeSpan.FromSeconds(12));
        await Task.Delay(500);
        Expect(ReferenceEquals(_player.CurrentTrack,switching[^1]) && _player.IsPlaying &&
               MiniTitleText.Text == switching[^1].Name && BigTitleText.Text == switching[^1].Name &&
               _lyricTimingTrackKey == LyricTimingKey(switching[^1]) && TaskbarItemInfo.Description.Contains(switching[^1].Name),
               "late playback or title after rapid track changes");
        _player.StopImmediatelyForSwitch();
        Console.WriteLine("PASS 24 rapid local native switches, final playback, lyrics, title and taskbar");
    }
}
