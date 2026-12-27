using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CloudLitePlayer.Models;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly Dictionary<ListBox, (Button Button, int Index)> _trackLocators = [];

    private void RegisterTrackLocator(ListBox list, Button button)
    {
        button.Tag = list;
        _trackLocators[list] = (button, -1);
        void Resolve() => ResolveTrackLocator(list);
        _player.TrackChanged += _ => Resolve();
        _player.QueueChanged += Resolve;
        ((INotifyCollectionChanged)list.Items).CollectionChanged += (_, _) =>
        {
            // Keep incremental WPF notifications but scan the song list just
            // once per cloud page, including pages with no visible matches.
            if (list.ItemsSource is not CloudTrackRows { Appending: true }) Resolve();
        };
        list.IsVisibleChanged += (_, _) => Resolve();
        list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => UpdateTrackLocator(list)));
        list.SizeChanged += (_, _) => UpdateTrackLocator(list);
        list.IsHitTestVisibleChanged += (_, _) => UpdateTrackLocator(list);
    }

    private void ResolveTrackLocator(ListBox list)
    {
        var button = _trackLocators[list].Button;
        var current = _player.CurrentTrack;
        int index = -1;
        if (list.IsVisible && current != null)
        {
            index = list.Items.IndexOf(current);
            // Reopened playlists, filtered results and restored queues may use distinct instances.
            if (index < 0)
            {
                for (int i = 0; i < list.Items.Count; i++)
                {
                    if (list.Items[i] is TrackItem item && IsSameSong(item, current))
                    {
                        index = i;
                        break;
                    }
                }
            }
        }
        _trackLocators[list] = (button, index);
        if (list == TracksListBox)
            button.ToolTip = index >= 0 ? "定位当前播放歌曲" :
                current != null && _allTracksInView.Any(t => IsSameSong(t, current))
                    ? "清除筛选并定位当前播放歌曲" : "在待播清单中定位当前播放歌曲";
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => UpdateTrackLocator(list));
    }

    private static bool IsSameSong(TrackItem item, TrackItem track) =>
        item.Source == track.Source && item.CloudSongId == track.CloudSongId &&
        item.CloudOwnerId == track.CloudOwnerId && (item.Id != 0 && item.Id == track.Id ||
            !string.IsNullOrEmpty(item.ExternalId) && item.ExternalId == track.ExternalId);

    private void UpdateTrackLocator(ListBox list)
    {
        // The wheel driver also serves catalog grids and other lists without a locator.
        if (!_trackLocators.TryGetValue(list, out var locator)) return;
        var (button, index) = locator;
        bool hasRow = index >= 0 && index < list.Items.Count;
        bool show = list.IsVisible && list.IsHitTestVisible && (hasRow ||
            list == TracksListBox && _allTracksInView.Count > 0 && _player.CurrentTrack != null && _player.Queue.Count > 0);
        if (show && hasRow && list.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement row && row.IsVisible)
        {
            double top = row.TranslatePoint(new Point(), list).Y;
            double bottom = list.ActualHeight;
            if (list == TracksListBox && PlayerPillGlassClipHost.IsVisible)
                bottom = Math.Min(bottom, PlayerPillGlassClipHost.TranslatePoint(new Point(), list).Y);
            show = top + row.ActualHeight / 2 <= 0 || top + row.ActualHeight / 2 >= bottom;
        }
        var visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (button.Visibility != visibility) button.Visibility = visibility;
    }

    private void LocatePlaying_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ListBox list } || !_trackLocators.TryGetValue(list, out var locator)) return;
        int index = locator.Index;
        if (index < 0 && list == TracksListBox && _player.CurrentTrack is TrackItem current)
        {
            if (_allTracksInView.Any(t => IsSameSong(t, current)))
            {
                _filterCts?.Cancel();
                _suppressFilterRebuild = true;
                try { PlaylistFilterBox.Clear(); }
                finally { _suppressFilterRebuild = false; }
                ApplyPlaylistFilter(null);
            }
            else
            {
                // Preserve the playlist being browsed when the song belongs to another one.
                SetQueueOpen(true);
                list = QueueListBox;
            }
            index = _trackLocators[list].Index;
        }
        if (index < 0 || index >= list.Items.Count) return;
        var track = list.Items[index];
        if (FindDescendant<ScrollViewer>(list) is not { } viewer) return;
        CancelWheelScroll(viewer);
        list.ScrollIntoView(track);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!list.IsVisible || list.ItemContainerGenerator.ContainerFromItem(track) is not FrameworkElement row) return;
            double center = row.TranslatePoint(new Point(0, row.ActualHeight / 2), viewer).Y;
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset + center - viewer.ViewportHeight / 2);
            UpdateTrackLocator(list);
        });
    }
}
