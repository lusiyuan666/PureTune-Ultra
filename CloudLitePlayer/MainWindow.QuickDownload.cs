using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly HashSet<Button> _downloadButtons = [];
    private readonly Dictionary<(MusicSource Source, long Id), (int Progress, string? File)> _downloadState = [];

    private void DownloadLoaded(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        _downloadButtons.Add(button);
        RenderDownload(button, button.DataContext as TrackItem);
    }

    private void DownloadUnloaded(object sender, RoutedEventArgs e) => _downloadButtons.Remove((Button)sender);

    private void DownloadRebound(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is Button { IsLoaded: true } button) RenderDownload(button, e.NewValue as TrackItem);
    }

    private void UpdateDownload(TrackItem track, int percent, string? file = null)
    {
        var key = (track.Source, track.Id);
        if (percent == -1) _downloadState.Remove(key);
        else _downloadState[key] = (percent, file);
        foreach (var button in _downloadButtons)
            if (button.DataContext is TrackItem item && (item.Source, item.Id) == key)
                RenderDownload(button, item);
        if (_miniAddTrack is { } current && (current.Source, current.Id) == key)
            RenderDownload(MiniDownloadButton, current);
    }

    private void RenderDownload(Button button, TrackItem? track)
    {
        bool menu = button == MiniDownloadButton;
        bool supported = track != null && PublicSongFile.Supported(track);
        int percent = supported && _downloadState.TryGetValue((track!.Source, track.Id), out var state)
            ? state.Progress : -1;
        var (glyph, label) = percent switch
        {
            100 => ("\uE73E", "已下载"),
            >= 0 => ("\uE895", $"下载中 {percent}%"),
            -2 => ("\uE72C", "重新下载"),
            _ => ("\uE896", "下载歌曲")
        };
        if (!supported) label = track?.IsLocal == true ? "本地歌曲" : "暂不支持下载";
        button.IsEnabled = supported && (percent < 0 || percent == 100);
        button.ToolTip = supported && percent == -1 ? "下载歌曲 · 仅限平台允许的免费标准音频" : label;
        AutomationProperties.SetName(button, label);
        if (menu)
        {
            MiniDownloadGlyph.Text = glyph;
            MiniDownloadText.Text = label;
        }
        else
        {
            button.Content = glyph;
            button.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async void QuickDownload_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!BatchActive && sender is Button { DataContext: TrackItem track })
            await QuickDownloadAsync(track);
    }

    private Task QuickDownloadAsync(TrackItem song)
    {
        if (!PublicSongFile.Supported(song)) return Task.CompletedTask;
        if (_downloadState.TryGetValue((song.Source, song.Id), out var state) && File.Exists(state.File) &&
            string.Equals(Path.GetDirectoryName(state.File), _settings.MusicDownloadDirectory, StringComparison.OrdinalIgnoreCase))
        {
            ShowToast("已在下载目录中");
            return Task.CompletedTask;
        }
        return SaveSongAsync(song, false);
    }

    private void CoverDownload_Opening(object sender, ContextMenuEventArgs e)
    {
        e.Handled = true;
        if (_player.CurrentTrack is not { } track) return;
        var menu = new ContextMenu { PlacementTarget = BigCoverContainer, Placement = PlacementMode.MousePoint };
        var item = new MenuItem { Header = track.IsLocal ? "本地歌曲" : "下载当前歌曲", IsEnabled = PublicSongFile.Supported(track) };
        item.Click += async (_, _) =>
        {
            if (ReferenceEquals(track, _player.CurrentTrack)) await QuickDownloadAsync(track);
        };
        menu.Items.Add(item);
        menu.IsOpen = true;
    }
}
