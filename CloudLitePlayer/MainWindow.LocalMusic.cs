using System.IO;
using System.Windows;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using Microsoft.Win32;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly LocalMusicLibraryService _localMusicLibrary = new();
    private readonly NcmAudioService _ncmAudio = new();
    private List<TrackItem> _localMusicTracks = [];
    private bool _importingLocalMusic;
    private CancellationTokenSource? _localImportCts;

    private async void NavLocalMusic_Click(object sender, RoutedEventArgs e)
    {
        await OpenLocalMusicAsync();
    }

    private Task OpenLocalMusicAsync()
    {
        var section = _settings.LocalMusicSection switch
        {
            nameof(LocalSection.Albums) => LocalSection.Albums,
            nameof(LocalSection.Artists) => LocalSection.Artists,
            _ => LocalSection.Songs
        };
        return OpenLocalPageAsync(new(section) { Offset = _localTabOffsets.GetValueOrDefault(section) });
    }

    private bool _libraryRefreshPending;

    private async Task RefreshLocalMusicViewAsync()
    {
        // Replacing the rows invalidates multi-selection. Defer a single refresh
        // until selection ends, even when several watched files arrive together.
        _libraryRefreshPending = !_isReallyExiting && _activeViewKey == "local_music" && BatchActive;
        if (_libraryRefreshPending || _isReallyExiting || _activeViewKey != "local_music") return;
        RememberLocalPage();
        await OpenLocalPageAsync(_localPage, navigate: false);
    }

    private async void RemoveLocalMusic_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_importingLocalMusic || _activeViewKey != "local_music") return;
        bool clear = sender == ClearLocalMusicBtn;
        var song = sender == LocalRemoveAction ? _editSong : (sender as FrameworkElement)?.Tag as TrackItem;
        AddToPlaylistPopup.IsOpen = false;
        if (!clear && song?.IsLocal != true) return;
        if (clear && MessageBox.Show(this, $"从本地曲库移除全部 {_localMusicTracks.Count} 首歌曲？\n磁盘文件和待播清单都会保留。",
            "清空本地曲库", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        await RemoveLocalSelectionAsync(clear ? null : [song!]);
    }

    private async Task RemoveLocalSelectionAsync(List<TrackItem>? selection)
    {
        bool clear = selection == null;
        _importingLocalMusic = true;
        AddLocalFolderBtn.IsEnabled = AddLocalFilesBtn.IsEnabled = ClearLocalMusicBtn.IsEnabled = false;
        try
        {
            var remaining = clear ? await _localMusicLibrary.ClearAsync()
                                  : await _localMusicLibrary.RemoveManyAsync(selection!.Select(t => t.LocalFilePath));
            _localMusicTracks = remaining.ToList();
            LocalMusicImportStatus.Visibility = Visibility.Collapsed;
            await RefreshLocalMusicViewAsync();
            ShowToast(clear ? "曲库已清空，原文件已保留" : "已从本地曲库移除，原文件已保留");
        }
        catch (Exception ex) { ShowToast($"移除失败：{ex.Message}"); }
        finally
        {
            _importingLocalMusic = false;
            AddLocalFolderBtn.IsEnabled = AddLocalFilesBtn.IsEnabled = true;
            UpdateLocalMusicVisibility();
        }
    }

    private async void AddLocalFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_importingLocalMusic) return;
        var dialog = new OpenFolderDialog
        {
            Title = "添加音乐文件夹（包含子文件夹）",
            Multiselect = true
        };
        if (dialog.ShowDialog(this) == true)
            await ImportLocalMusicAsync(dialog.FolderNames, includeSubdirectories: true);
    }

    private async void AddLocalFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_importingLocalMusic) return;
        var dialog = new OpenFileDialog
        {
            Title = "添加本地音乐文件",
            Filter = LocalMusicLibraryService.FileDialogFilter,
            Multiselect = true,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
            await ImportLocalMusicAsync(dialog.FileNames, includeSubdirectories: false);
    }

    private async Task ImportLocalMusicAsync(IEnumerable<string> paths, bool includeSubdirectories)
    {
        if (_importingLocalMusic) return;
        _importingLocalMusic = true;
        AddLocalFolderBtn.IsEnabled = false;
        AddLocalFilesBtn.IsEnabled = false;
        LocalMusicImportStatus.Text = "正在扫描并读取歌曲信息...";
        LocalMusicImportStatus.Visibility = Visibility.Visible;
        UpdateLocalMusicVisibility();
        using var cts = new CancellationTokenSource();
        _localImportCts = cts;
        try
        {
            var result = await _localMusicLibrary.ImportAsync(paths, includeSubdirectories, cts.Token);
            _localMusicTracks = result.Tracks.ToList();
            await RefreshLocalMusicViewAsync();
            var parts = new List<string> { $"已添加 {result.AddedCount} 首" };
            if (result.DuplicateCount > 0) parts.Add($"重复 {result.DuplicateCount} 首");
            if (result.SkippedCount > 0) parts.Add($"跳过 {result.SkippedCount} 项");
            string summary = string.Join(" · ", parts);
            LocalMusicImportStatus.Text = summary;
            ShowToast(summary);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LocalMusicImportStatus.Text = "导入未完成，请重试";
            ShowToast($"添加本地音乐失败：{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_localImportCts, cts)) _localImportCts = null;
            _importingLocalMusic = false;
            AddLocalFolderBtn.IsEnabled = true;
            AddLocalFilesBtn.IsEnabled = true;
            UpdateLocalMusicVisibility();
        }
    }

    private System.Windows.Media.Imaging.BitmapSource? _localMusicArtwork;

    private System.Windows.Media.Imaging.BitmapSource GetLocalMusicArtwork()
    {
        if (_localMusicArtwork != null) return _localMusicArtwork;
        var visual = new System.Windows.Media.DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var background = new System.Windows.Media.LinearGradientBrush(
                System.Windows.Media.Color.FromRgb(53, 64, 112),
                System.Windows.Media.Color.FromRgb(106, 88, 157), 45);
            dc.DrawRectangle(background, null, new Rect(0, 0, 400, 400));
            var note = System.Windows.Media.Geometry.Parse("M220,104 L220,260 C220,300 140,308 140,266 C140,234 188,224 204,238 L204,124 L294,100 L294,236 C294,276 216,282 216,244 C216,212 262,204 278,216 L278,136 Z");
            dc.DrawGeometry(System.Windows.Media.Brushes.White, null, note);
        }
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(400, 400, 96, 96,
            System.Windows.Media.PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return _localMusicArtwork = bitmap;
    }
}
