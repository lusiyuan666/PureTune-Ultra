using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // Animate the row's child only. TrackScrollPanel owns the item transform used by smooth scrolling.
    private sealed record ShiftedRow(Transform Original, TranslateTransform Shift, double Opacity)
    {
        public double Target;
        public int Index = -1;
    }

    private sealed class RowDrag(ListBox list, ListBoxItem row, TrackItem song, Point down, int index, PlaylistItem? playlist)
    {
        public readonly ListBox List = list;
        public readonly ListBoxItem Row = row;
        public readonly TrackItem Track = song;
        public readonly Point Down = down;
        public readonly int Start = index;
        public readonly PlaylistItem? Playlist = playlist;
        public int Target = index;
        public readonly Dictionary<UIElement, ShiftedRow> Shifts = [];
        public Point Grab;
        public double Height;
        public bool Active;
        public TimeSpan? Frame;
        public ScrollViewer? Viewer;
        public VirtualizingStackPanel? Rows;
    }

    private RowDrag? _rowDrag;

    private void EnableRowOrdering(ListBox list)
    {
        list.PreviewMouseLeftButtonDown += BeginRowPress;
        list.PreviewMouseMove += CheckDragThreshold;
        list.PreviewMouseLeftButtonUp += EndRowPress;
        list.LostMouseCapture += (_, _) =>
        {
            if (_rowDrag is { Active: true } drag && drag.List == list && Mouse.Captured != list)
                ClearDrag();
        };
        list.IsVisibleChanged += (_, _) => { if (!list.IsVisible && _rowDrag?.List == list) ClearDrag(); };
        list.PreviewMouseWheel += (_, e) => { if (_rowDrag?.Active == true) e.Handled = true; };
    }

    private PlaylistItem? SortablePlaylist(TrackItem song)
    {
        if (OnMix && !_savingDevice && string.IsNullOrWhiteSpace(PlaylistFilterBox.Text) && _allTracksInView.Contains(song)) return _deviceDrag;
        if (_editingPlaylist || _onlyImports || !string.IsNullOrWhiteSpace(PlaylistFilterBox.Text) ||
            !ReferenceEquals(TracksListBox.ItemsSource, _allTracksInView) ||
            _openOwner is not { } owner || !Viewing(owner) ||
            _openPlaylist is not { } list || OwnerOf(list) != owner) return null;
        if (song.IsImported && song.Source != list.Source) return list;
        return song.Source == list.Source && (PlaylistSongEditor.CanEdit(list) || IsLikes(list)) ? list : null;
    }

    private void BeginRowPress(object sender, MouseButtonEventArgs e)
    {
        ClearDrag();
        if (sender == _batchHost || e.ClickCount != 1 || sender is not ListBox list || e.OriginalSource is not DependencyObject node ||
            ItemsControl.ContainerFromElement(list, node) is not ListBoxItem { DataContext: TrackItem song } row) return;
        var playlist = list == TracksListBox ? SortablePlaylist(song) : null;
        if (list == TracksListBox && playlist == null) return;
        for (var n = node; n != null && n != row; n = ScrollInputParent(n))
            if (n is ScrollBar or System.Windows.Documents.Hyperlink || n is ButtonBase btn && (list != CoverQueueList || btn.Name != "CoverRowPlay")) return;
        int index = list.ItemContainerGenerator.IndexFromContainer(row);
        if (index >= 0 && list.Items.Count > 1)
            _rowDrag = new RowDrag(list, row, song, e.GetPosition(list), index, playlist);
    }

    private void CheckDragThreshold(object sender, MouseEventArgs e)
    {
        if (_rowDrag is not { Active: false } d || d.List != sender) return;
        if (e.LeftButton != MouseButtonState.Pressed) { ClearDrag(); return; }
        if (Math.Abs(e.GetPosition(d.List).Y - d.Down.Y) < Math.Max(5, SystemParameters.MinimumVerticalDragDistance)) return;
        if (d.Row.DataContext != d.Track || d.Row.ActualHeight < 1) { ClearDrag(); return; }
        d.Viewer = FindDescendant<ScrollViewer>(d.List);
        d.Rows = FindDescendant<VirtualizingStackPanel>(d.List);
        if (d.Viewer == null || d.Rows == null || !d.List.CaptureMouse()) { ClearDrag(); return; }
        e.Handled = true;
        CancelWheelScroll(d.Viewer);
        d.Active = true;
        d.Grab = d.List.TranslatePoint(d.Down, d.Row);
        d.Height = d.Row.ActualHeight;
        var dpi = VisualTreeHelper.GetDpi(d.Row);
        var image = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(d.Row.ActualWidth * dpi.DpiScaleX)),
            (int)Math.Ceiling(d.Height * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var dc = drawing.RenderOpen())
            dc.DrawRectangle(new VisualBrush(d.Row) { Stretch = Stretch.Fill }, null, new Rect(d.Row.RenderSize));
        image.Render(drawing);
        image.Freeze();
        DragImage.Source = image;
        DragCard.Width = d.Row.ActualWidth;
        DragCard.Height = d.Height;
        DragCard.Background = d.List == CoverQueueList ? FreezeBrush(Color.FromArgb(212, 48, 49, 56)) :
            FreezeBrush(IsCurrentThemeLight ? Color.FromArgb(233, 247, 247, 249) : Color.FromArgb(228, 44, 44, 48));
        DragCard.Visibility = Visibility.Visible;
        DragCard.BeginAnimation(OpacityProperty, new DoubleAnimation(.68, .96, TimeSpan.FromMilliseconds(130)) { EasingFunction = SharedEaseOutCubic });
        UpdateDrag(d, e.GetPosition(d.List), 0);
        CompositionTarget.Rendering += DragFrame;
    }

    private void DragFrame(object? sender, EventArgs e)
    {
        if (_rowDrag is not { Active: true } d || e is not RenderingEventArgs frame || frame.RenderingTime == d.Frame) return;
        if (Mouse.LeftButton != MouseButtonState.Pressed || !d.List.IsMouseCaptured ||
            d.Start >= d.List.Items.Count || d.List.Items[d.Start] != d.Track) { ClearDrag(); return; }
        double dt = d.Frame is { } last ? Math.Clamp((frame.RenderingTime - last).TotalSeconds, 0, .04) : 0;
        d.Frame = frame.RenderingTime;
        UpdateDrag(d, Mouse.GetPosition(d.List), dt);
    }

    private void UpdateDrag(RowDrag d, Point mouse, double dt)
    {
        var list = d.List;
        var panel = d.Rows!;
        double top = mouse.Y - d.Grab.Y;
        var at = list.TranslatePoint(new Point(0, Math.Clamp(top, 0, Math.Max(0, list.ActualHeight - d.Height))), RootGrid);
        DragTravel.X = at.X;
        DragTravel.Y = at.Y;
        double edge = Math.Min(44, list.ActualHeight * .2);
        double velocity = mouse.Y < edge ? mouse.Y - edge : Math.Max(0, mouse.Y - list.ActualHeight + edge);
        if (dt > 0 && Math.Abs(velocity) > 0 && d.Viewer is { } scroll)
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + Math.Clamp(velocity * 17, -900, 900) * dt);

        int target = -1;
        foreach (UIElement element in panel.Children)
        {
            if (element is not ListBoxItem row || row.ActualHeight <= 0) continue;
            int i = list.ItemContainerGenerator.IndexFromContainer(row);
            if (i < 0) continue;
            double y = row.TranslatePoint(new Point(), list).Y;
            if (target < 0 || top + d.Height / 2 >= y) target = i;
        }
        if (target < 0) return;
        d.Target = target;
        foreach (UIElement element in panel.Children)
        {
            if (element is not ListBoxItem row || VisualTreeHelper.GetChildrenCount(row) == 0 ||
                VisualTreeHelper.GetChild(row, 0) is not UIElement child) continue;
            int i = list.ItemContainerGenerator.IndexFromContainer(row);
            if (i < 0) continue;
            if (!d.Shifts.TryGetValue(child, out var state))
            {
                state = new ShiftedRow(child.RenderTransform, new TranslateTransform(), child.Opacity);
                d.Shifts.Add(child, state);
                child.RenderTransform = state.Shift;
            }
            double pitch = d.Height + d.Row.Margin.Top + d.Row.Margin.Bottom;
            double shift = i > d.Start && i <= target ? -pitch : i >= target && i < d.Start ? pitch : 0;
            if (state.Index != i)
            {
                child.Opacity = i == d.Start ? 0 : state.Opacity;
                state.Shift.BeginAnimation(TranslateTransform.YProperty, null);
                state.Shift.Y = state.Index < 0 ? 0 : shift;
                state.Target = state.Shift.Y;
                state.Index = i;
            }
            if (shift == state.Target) continue;
            state.Target = shift;
            state.Shift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(state.Shift.Y, shift, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseOutCubic });
        }
    }

    private void ClearDrag()
    {
        var d = _rowDrag;
        _rowDrag = null;
        if (d?.Active != true) return;
        CompositionTarget.Rendering -= DragFrame;
        if (d.List.IsMouseCaptured) d.List.ReleaseMouseCapture();
        DragCard.Visibility = Visibility.Collapsed;
        DragImage.Source = null;
        foreach (var (element, state) in d.Shifts)
        {
            state.Shift.BeginAnimation(TranslateTransform.YProperty, null);
            element.RenderTransform = state.Original;
            element.Opacity = state.Opacity;
        }
        if (d.List != TracksListBox) d.List.SelectedItem = _player.CurrentTrack;
    }

    private async void EndRowPress(object sender, MouseButtonEventArgs e)
    {
        if (_rowDrag is not { } d) return;
        if (!d.Active) { ClearDrag(); return; }
        e.Handled = true;
        Point mouse = e.GetPosition(d.List);
        UpdateDrag(d, mouse, 0);
        ClearDrag();
        if (mouse.X < 0 || mouse.X > d.List.ActualWidth || mouse.Y < -16 || mouse.Y > d.List.ActualHeight + 16 ||
            d.Target == d.Start || d.Start >= d.List.Items.Count || d.List.Items[d.Start] != d.Track) return;
        if (d.Playlist == null)
        {
            if (_player.MoveQueuedTrack(d.Track, d.Target)) QueueMutationCompleted();
        }
        else if (d.Playlist == _deviceDrag && SortablePlaylist(d.Track) == _deviceDrag) await ReorderDevice(d.Start, d.Target);
        else if (d.Playlist == SortablePlaylist(d.Track)) await CommitPlaylistOrderAsync(d.Playlist, d.Start, d.Target);
    }

    private async Task CommitPlaylistOrderAsync(PlaylistItem playlist, int from, int to)
    {
        if (_editingPlaylist || from < 0 || to < 0 || Math.Max(from, to) >= _allTracksInView.Count) return;
        var before = _allTracksInView;
        if (from == to || _openOwner is not { } owner || !Viewing(owner) ||
            playlist != SortablePlaylist(before[from]) ||
            before.Any(t => (t.IsLocal && !t.IsImported) || t.IsImported != (t.Source != playlist.Source))) return;
        var updated = before.ToList();
        updated.RemoveAt(from);
        updated.Insert(to, before[from]);

        var original = before.Where(t => !t.IsImported).Select(t => t.Id).ToArray();
        var native = updated.Where(t => !t.IsImported).ToList();
        var next = native.Select(t => t.Id).ToArray();
        bool changed = !original.SequenceEqual(next);
        bool sync = changed && playlist.Source == MusicSource.Netease && PlaylistSongEditor.CanEdit(playlist);
        long[]? localOrder = changed && !sync ? next : null;
        var rows = ImportedTrack.Capture(updated, playlist.Source);
        _editingPlaylist = true;
        try
        {
            if (localOrder != null && !_settings.LocalOrderAcknowledged)
            {
                if (!await ConfirmOrderAsync("此排序仅保存在本机",
                    "此歌单暂不支持将顺序写回平台。确认后可在本机拖动排序，随时到设置中选择「恢复官方歌单顺序」。仅提示一次。",
                    "继续排序")) return;
                _settings.LocalOrderAcknowledged = true;
                AppSettingsService.SaveAsync(_settings);
                if (!Viewing(owner) || _isReallyExiting) return;
                if (!ReferenceEquals(_allTracksInView, before))
                {
                    ShowToast("歌单已刷新，请重新拖动");
                    return;
                }
            }
            if (sync) ++_playlistOpenGen;
            DisplayOrder(updated);
            if (sync)
            {
                bool confirmed = false;
                try
                {
                    confirmed = await _api.ReorderPlaylistAsync(playlist.Id, original, next,
                        _updateLifetime.Token);
                }
                catch (Exception) { /* Re-read before deciding which order to display. */ }
                if (OwnerOf(playlist) != owner || _isReallyExiting) return;
                if (!confirmed)
                {
                    if (ReferenceEquals(_allTracksInView, updated)) DisplayOrder(before);
                    try
                    {
                        var fresh = await _api.GetPlaylistTracksAsync(playlist.Id, _updateLifetime.Token, requireComplete: true);
                        if (OwnerOf(playlist) != owner || _isReallyExiting) return;
                        if (fresh.Select(t => t.Id).SequenceEqual(next)) confirmed = true;
                        else if (fresh.Count > 0) ApplyPlaylistEdit(playlist, fresh);
                    }
                    catch (Exception) { }
                    if (!confirmed) { ShowToast("网易云未确认新顺序，已撤回本次拖动，请刷新核对"); return; }
                }
            }

            // Re-anchor imports even when the dragged native song crossed only an imported row.
            // Save after confirmation, so a refused network request leaves both orders unchanged.
            if (rows.Length > 0 || localOrder != null)
            {
                try
                {
                    rows = await _crossStore.OrderAsync(owner, rows, localOrder, playlist.Name);
                }
                catch (Exception)
                {
                    if (sync && OwnerOf(playlist) == owner)
                    {
                        ApplyPlaylistEdit(playlist, native);
                        ShowToast("网易云顺序已同步，跨平台位置保存失败，请检查本机目录");
                    }
                    else
                    {
                        if (ReferenceEquals(_allTracksInView, updated)) DisplayOrder(before);
                        ShowToast("本机排序保存失败，已恢复原顺序");
                    }
                    return;
                }
            }
            if (OwnerOf(playlist) != owner || _isReallyExiting) return;
            if (Viewing(owner))
            {
                _imports = rows;
                if (localOrder != null)
                {
                    _nativeOrder = localOrder;
                    ViewCategoryBadgeText.Text = $"{PlatformName(playlist.Source)} · 排序仅本机";
                }
                if (!sync && !ReferenceEquals(_allTracksInView, updated)) ShowImports(playlist, owner, rows);
            }
            if (sync)
            {
                ApplyPlaylistEdit(playlist, native, updated);
                ShowToast("本平台歌曲顺序已同步到网易云音乐");
            }
        }
        finally { _editingPlaylist = false; }

        void DisplayOrder(List<TrackItem> rows)
        {
            var viewer = FindDescendant<ScrollViewer>(TracksListBox);
            if (viewer != null) CancelWheelScroll(viewer);
            double y = viewer?.VerticalOffset ?? 0;
            _allTracksInView = rows;
            ApplyPlaylistFilter(PlaylistFilterBox.Text);
            viewer?.ScrollToVerticalOffset(y);
        }
    }
}
