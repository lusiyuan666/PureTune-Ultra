using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using Microsoft.Win32;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private string _libraryRule = "";
    private FileSystemWatcher? _folderWatch;
    private CancellationTokenSource? _watchDelay, _watchImport;
    private static string LocationsFile => Path.Combine(AppPaths.DataDirectory, "local-locations.json");

    private void StartLibraryTools()
    {
        try { LocalLocations.Load(LocationsFile); }
        catch (Exception) { DiagnosticLogger.Info("Local", "Relocation map unavailable"); }
        if (!string.IsNullOrEmpty(_settings.WatchedMusicFolder))
            Dispatcher.InvokeAsync(() => WatchFolder(_settings.WatchedMusicFolder), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    private void WatchFolder(string path)
    {
        if (_isReallyExiting) return;
        try
        {
            FileSystemWatcher? next = null;
            if (path.Length > 0)
            {
                path = SongFileStore.LocalFolder(path);
                if (!Directory.Exists(path) || LocalMusicLibraryService.HasLinkedAncestor(path)
                    || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException();
                next = new(path) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size };
                next.Created += ScheduleImport;
                next.Renamed += ScheduleImport;
                next.Changed += ScheduleImport;
                next.Error += (_,_) => Dispatcher.InvokeAsync(() => { if (next == _folderWatch) ShowToast("目录监听中断，请重新选择文件夹"); });
                try { next.EnableRaisingEvents = true; } catch { next.Dispose(); throw; }
            }
            _watchImport?.Cancel();
        _watchDelay?.Cancel();
            _watchDelay = null;
            _watchPaths.Clear();
            _folderWatch?.Dispose();
            _folderWatch = next;
            if (_settings.WatchedMusicFolder != path)
            {
                _settings.WatchedMusicFolder = path;
                AppSettingsService.SaveAsync(_settings);
                if (path.Length > 0) _ = ImportLocalMusicAsync([path], true);
                else ShowToast("已停止监听，已有歌曲保留");
            }
        }
        catch (Exception) { ShowToast("监听目录不可用，请检查磁盘或重新选择文件夹"); }
    }

    private readonly HashSet<string> _watchPaths = new(StringComparer.OrdinalIgnoreCase);
    private int _watchEpoch;
    private void ScheduleImport(object sender, FileSystemEventArgs args)
    {
        string path = args.FullPath;
        if (!LocalMusicLibraryService.SupportedExtensions.Contains(Path.GetExtension(path),StringComparer.OrdinalIgnoreCase)
            && !Directory.Exists(path)) return;
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.InvokeAsync(async () =>
        {
            if (sender != _folderWatch || _isReallyExiting) return;
            _watchPaths.Add(path);
            if (_watchDelay != null) { ++_watchEpoch; return; }
            using var delay = _watchDelay = new();
            try
            {
                int epoch;
                do { epoch = _watchEpoch; await Task.Delay(1800,delay.Token); }
                while (epoch != _watchEpoch || _importingLocalMusic || _watchImport != null);
                if (_isReallyExiting || sender != _folderWatch) return;
                var incoming = _watchPaths.ToArray();
                _watchPaths.Clear();
                _watchDelay = null;
                using var import = _watchImport = new CancellationTokenSource();
                try
                {
                    var result = await _localMusicLibrary.ImportAsync(incoming, true, import.Token);
                    if (import.IsCancellationRequested || sender != _folderWatch || _isReallyExiting) return;
                    _localMusicTracks = result.Tracks.ToList();
                    if (result.AddedCount > 0) await RefreshLocalMusicViewAsync();
                }
                finally { if (_watchImport == import) _watchImport = null; }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { ShowToast("自动导入失败，请手动重新扫描"); }
            finally { if (delay == _watchDelay) _watchDelay = null; }
        });
    }

    private async void LibraryMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_importingLocalMusic || BatchActive || sender is not Button button) return;
        try
        {
            var tracks = await _localMusicLibrary.LoadTaggedAsync(default);
            if (_activeViewKey != "local_music" || !button.IsVisible || BatchActive || _importingLocalMusic) return;
            var menu = new ContextMenu
            {
                PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                Style = (Style)FindResource("LibraryMenu"), VerticalOffset = 4
            };
            var commandStyle = (Style)FindResource("LibraryCommand");
            MenuItem Item(string title, ItemCollection parent)
            {
                var item = new MenuItem { Header = title, Style = commandStyle };
                parent.Add(item);
                return item;
            }
            var filter = Item("筛选歌曲", menu.Items);
            var years = tracks.Select(t => t.LocalTags?.Date).Where(d => d is {Length: >=4} && d[..4].All(char.IsDigit))
                .Select(d => d![..4]).Distinct().OrderDescending();
            var formats = tracks.Select(t => Path.GetExtension(t.LocalFilePath).ToLowerInvariant()).Distinct().Order();
            foreach (var rule in new[]{"", "疑似重复","路径失效","无损格式"}.Concat(formats).Concat(years))
            {
                var row = Item(rule == "" ? "全部歌曲" : rule,filter.Items);
                row.IsChecked = rule == _libraryRule;
                row.Click += async (_,_) => { _libraryRule = rule; await OpenLocalPageAsync(new(LocalSection.Songs)); };
            }
            Item("监听文件夹并导入新增歌曲…", menu.Items).Click += (_,_) =>
            {
                var dialog = new OpenFolderDialog { Title = "首次扫描后，仅自动添加新音乐，不会删除歌曲" };
                if (dialog.ShowDialog(this) == true) WatchFolder(dialog.FolderName);
            };
            if (!string.IsNullOrEmpty(_settings.WatchedMusicFolder))
                Item("停止监听",menu.Items).Click += (_,_) => WatchFolder("");
            var roots = Item("失效文件 · 更换根目录", menu.Items);
            roots.IsEnabled = tracks.Count > 0;
            if (roots.IsEnabled)
            {
                var paths = new ListBox
                {
                    MinWidth = 260, MaxWidth = 520, MaxHeight = 320,
                    Background = System.Windows.Media.Brushes.Transparent, BorderThickness = new Thickness(0),
                    ItemContainerStyle = (Style)FindResource("LibraryPath")
                };
                ScrollViewer.SetHorizontalScrollBarVisibility(paths, ScrollBarVisibility.Disabled);
                VirtualizingPanel.SetIsVirtualizing(paths, true);
                VirtualizingPanel.SetVirtualizationMode(paths, VirtualizationMode.Recycling);
                roots.Items.Add(new MenuItem { Header = paths, Style = commandStyle });
                roots.SubmenuOpened += async (_,_) =>
                {
                    if (paths.ItemsSource != null) return;
                    try
                    {
                        paths.ItemsSource = await Task.Run(() => tracks.Select(t => Path.GetDirectoryName(t.LocalFilePath))
                            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                            .SelectMany(Ancestors).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray());
                    }
                    catch (Exception) { ShowToast("无法列出旧目录，请尝试单首重新定位"); }
                };
                paths.SelectionChanged += async (_,_) =>
                {
                    if (paths.SelectedItem is not string path) return;
                    menu.IsOpen = false;
                    await Relink(tracks, path, null);
                };
            }
            menu.IsOpen = true;
        }
        catch (Exception) { ShowToast("曲库管理暂时不可用"); }

        static IEnumerable<string> Ancestors(string folder)
        {
            for (var f = new DirectoryInfo(folder); f != null; f = f.Parent) yield return f.FullName;
        }
    }

    private async void ReplaceLocal_Click(object sender,RoutedEventArgs e)
    {
        var song = _editSong;
        AddToPlaylistPopup.IsOpen = false;
        if (song?.IsLocal == true) await Relink(_localMusicTracks,"",song);
    }

    private async Task Relink(IEnumerable<TrackItem> tracks,string from, TrackItem? song)
    {
        try
        {
            string to;
            if (song == null)
            {
                var dialog = new OpenFolderDialog { Title = $"选择新位置，保留 {from} 下的相对路径" };
                if (dialog.ShowDialog(this) != true) return;
                to = dialog.FolderName;
            }
            else
            {
                if (File.Exists(song.LocalFilePath)) { ShowToast("原文件仍可访问，无需重新定位"); return; }
                var dialog = new OpenFileDialog { Title = "重新定位 · " + song.Name, Filter = LocalMusicLibraryService.FileDialogFilter };
                if (dialog.ShowDialog(this) != true) return;
                to = dialog.FileName;
                from = song.LocalFilePath;
            }
            var moves = await Task.Run(() => LocalLocations.Plan(tracks, from, to, song));
            if (moves.Count == 0) { ShowToast("没有匹配的失效文件，请检查路径、时长和重复项"); return; }
            if (!await ConfirmOrderAsync("重新定位本地音乐", $"仅更新 {moves.Count} 个失效引用，不移动文件。\n{from}\n→ {to}\n{string.Join("、",moves.Take(3).Select(m=> Path.GetFileName(m.Target)))}", "更新引用")) return;
            await Task.Run(() => LocalLocations.Save(LocationsFile, moves));
            OnPlaybackOrderChanged();
            await RefreshLocalMusicViewAsync();
            ShowToast($"已重新定位 {moves.Count} 首，本机歌单和队列继续使用原记录");
        }
        catch (Exception) { ShowToast("定位未完成，请检查权限或文件是否有变化"); }
    }

    private async void ManualCover_Click(object sender,RoutedEventArgs e)
    {
        var song = _editSong;
        AddToPlaylistPopup.IsOpen = false;
        if (song?.IsLocal != true) return;
        var dialog = new OpenFileDialog { Title = "为此曲目选择本机封面", Filter = "图片|*.jpg;*.jpeg;*.png" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var source = dialog.FileName;
            await Task.Run(() =>
            {
                using var input = File.OpenRead(source);
                if (input.Length > 16 * 1024 * 1024) throw new InvalidDataException();
                var frame = BitmapFrame.Create(input,BitmapCreateOptions.DelayCreation,BitmapCacheOption.None);
                if ((long)frame.PixelWidth * frame.PixelHeight > 36000000) throw new InvalidDataException();
                input.Position = 0;
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = input;
                if (frame.PixelWidth >= frame.PixelHeight) image.DecodePixelWidth = Math.Min(1000, frame.PixelWidth);
                else image.DecodePixelHeight = Math.Min(1000, frame.PixelHeight);
                image.EndInit();
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(image));
                string file = LocalArtwork.ManualPath(song.Id);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                var tmp = file + "." + Guid.NewGuid().ToString("N");
                try { using (var output = File.Create(tmp)) encoder.Save(output); File.Move(tmp,file,true); }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
            });
            LocalArtwork.Changed(song.Id);
            if (_player.CurrentTrack is { } active && AudioPlayerService.SameSong(song, active) && !_isReallyExiting)
                _ = LoadArtworkAndAmbientAsync(active, _updateLifetime.Token);
            await RefreshLocalMusicViewAsync();
            ShowToast("本机封面已更新，音频文件保持原样");
        }
        catch (Exception) { ShowToast("无法设置封面，请使用不超过 16 MiB、3600 万像素的图片"); }
    }
}
