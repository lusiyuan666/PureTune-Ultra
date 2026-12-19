using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private Border? _lensSeat;
    private bool _lensUpdateQueued;

    private void InitializeSidebarChoices()
    {
        _settings.HiddenSidebarItems ??= [];
        AddChoice(NavRoamBtn, "歌曲漫游");
        AddChoice(NavDiscoverBtn, "主页");
        AddChoice(NavDailyBtn, "每日推荐");
        AddChoice(NavLocalMusicBtn, "本地音乐");
        AddChoice(NavDeviceBtn, "本机歌单");
        AddChoice(NavCloudDiskBtn, "音乐云盘（仅网易云）");
        AddChoice(NavStatsBtn, "最近播放");
        AddChoice(NavLikedBtn, "我喜欢的音乐");
        ApplySidebarChoices();

        void AddChoice(Button target, string label)
        {
            var toggle = new CheckBox
            {
                Content = label, Tag = target,
                IsChecked = !_settings.HiddenSidebarItems.Contains(target.Name),
                Style = (Style)FindResource("MinimalToggleSwitchStyle"),
                FontSize = 13, Margin = new Thickness(12, 7, 12, 7)
            };
            toggle.SetResourceReference(ForegroundProperty, "ThemeTextPrimary");
            toggle.Click += SidebarChoice_Click;
            SidebarChoices.Children.Add(toggle);
        }
    }

    private void ApplySidebarChoices()
    {
        bool any = false, customized = false;
        foreach (CheckBox toggle in SidebarChoices.Children)
        {
            var target = (Button)toggle.Tag;
            bool available = target != NavCloudDiskBtn || _activeSource == MusicSource.Netease;
            bool show = available && toggle.IsChecked == true;
            toggle.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            target.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            any |= show;
            customized |= available && !show;
        }
        SidebarNavigation.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        ResetSidebarChoices.IsEnabled = customized;
    }

    private void SidebarChoice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: Button target } toggle) return;
        if (toggle.IsChecked == true) _settings.HiddenSidebarItems.Remove(target.Name);
        else _settings.HiddenSidebarItems.Add(target.Name);
        SaveSidebarChoices();
    }

    private void ResetSidebarChoices_Click(object sender, RoutedEventArgs e)
    {
        foreach (CheckBox toggle in SidebarChoices.Children)
        {
            if (toggle.Visibility != Visibility.Visible) continue;
            toggle.IsChecked = true;
            _settings.HiddenSidebarItems.Remove(((Button)toggle.Tag).Name);
        }
        SaveSidebarChoices();
    }

    private void SaveSidebarChoices()
    {
        ApplySidebarChoices();
        QueueSidebarLens();
        AppSettingsService.SaveAsync(_settings);
    }

    private void InitializeSidebarLens()
    {
        foreach (var list in new ItemsControl[] { UserPlaylistsList, FavPlaylistsList, FavAlbumsList })
            list.ItemContainerGenerator.StatusChanged += (_, _) => QueueSidebarLens();
        SidebarContainer.IsVisibleChanged += (_, _) => QueueSidebarLens();
        SidebarContent.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(SidebarLensScrolled));
    }

    private void SetSidebarLensMaterial(bool off, bool strong)
    {
        SidebarLensFallback.Visibility = off ? Visibility.Visible : Visibility.Collapsed;
        SidebarLensGlass.Visibility = off ? Visibility.Collapsed : Visibility.Visible;
        SidebarLensGlass.Opacity = strong ? 1 : 0.76;
        if (off && _lensSeat != null) DockSidebarLens(_lensSeat);
    }

    private void QueueSidebarLens()
    {
        if (_lensUpdateQueued) return;
        _lensUpdateQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _lensUpdateQueued = false;
            MoveSidebarLens(FindSidebarSelection());
        });
    }

    private Control? FindSidebarSelection()
    {
        if (_isLyricsViewOpen) return NavRoamBtn;
        switch (_activeViewKey)
        {
            case "discover": return NavDiscoverBtn;
            case "daily_recommend":
            case "qq_daily_recommend": return NavDailyBtn;
            case "device_lists": return NavDeviceBtn;
            case "local_music": return NavLocalMusicBtn;
            case "cloud_disk": return NavCloudDiskBtn;
            case "listening_stats": return NavStatsBtn;
        }
        if (_activeViewKey.StartsWith("pl_", StringComparison.Ordinal))
        {
            if (_likedPlaylist?.Id == _currentSourcePlaylistId) return NavLikedBtn;
            var created = _createdPlaylists.FirstOrDefault(p => p.Id == _currentSourcePlaylistId);
            var list = created != null ? UserPlaylistsList : FavPlaylistsList;
            var item = created ?? _favPlaylists.FirstOrDefault(p => p.Id == _currentSourcePlaylistId);
            return item == null ? null : list.ItemContainerGenerator.ContainerFromItem(item) as ListBoxItem;
        }
        if (_activeViewKey.StartsWith("album_", StringComparison.Ordinal) || _activeViewKey.StartsWith("qq_album_", StringComparison.Ordinal))
        {
            var album = _collectedAlbums.FirstOrDefault(a => _activeViewKey ==
                (a.Source == MusicSource.QQ || !string.IsNullOrEmpty(a.ExternalId) ? $"qq_album_{a.ExternalId}" : $"album_{a.Id}"));
            return album == null ? null : FavAlbumsList.ItemContainerGenerator.ContainerFromItem(album) as ListBoxItem;
        }
        return null;
    }

    private void SidebarLensScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (_lensSeat == null || !_lensSeat.IsVisible) return;
        if (SidebarLens.Parent is Canvas) DockSidebarLens(_lensSeat);
    }

    private static bool FullyVisibleInScroll(FrameworkElement element)
    {
        for (var parent = VisualTreeHelper.GetParent(element); parent is FrameworkElement ancestor; parent = VisualTreeHelper.GetParent(parent))
        {
            if (!ancestor.ClipToBounds && ancestor is not ScrollViewer) continue;
            var rect = element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));
            if (rect.Top < -1 || rect.Bottom > ancestor.ActualHeight + 1) return false;
        }
        return true;
    }

    private void MoveSidebarLens(Control? target)
    {
        if (target?.Visibility == Visibility.Collapsed) target = null;
        target?.ApplyTemplate();
        var seat = target?.Template?.FindName("LensSeat", target) as Border;
        if (seat == _lensSeat && seat != null) return;
        _lensSeat = seat;
        if (seat == null)
        {
            DetachSidebarLens();
            SidebarLens.Visibility = Visibility.Collapsed;
            return;
        }

        var plane = SidebarLensFlight;
        if (_isSidebarAnimating || !SidebarLens.IsVisible || !seat.IsVisible || seat.ActualWidth < 1 || seat.ActualHeight < 1 ||
            !plane.IsVisible || NormalizedGlassIntensity == "Off" || !SystemParameters.ClientAreaAnimation ||
            !FullyVisibleInScroll(seat) || !FullyVisibleInScroll(SidebarLens))
        {
            DockSidebarLens(seat);
            return;
        }
        // Sample the actual animated bounds before interrupting a flight. Rapid clicks continue from here.
        var from = SidebarLens.TransformToVisual(plane).TransformBounds(new Rect(SidebarLens.RenderSize));
        var to = seat.TranslatePoint(new Point(), plane);
        double glint = SidebarLensGlint.X;
        DetachSidebarLens();
        plane.Children.Add(SidebarLens);
        SidebarLens.Width = seat.ActualWidth;
        SidebarLens.Height = seat.ActualHeight;
        double travel = Math.Abs(to.Y - from.Y);
        var duration = TimeSpan.FromMilliseconds(240 + Math.Min(110, travel * 0.35));
        var ease = SharedEaseOutQuart;
        DoubleAnimation Glide(double start, double end) => new(start, end, duration) { EasingFunction = ease };
        var slide = Glide(from.Y, to.Y);
        slide.Completed += (_, _) => { if (_lensSeat == seat && SidebarLens.Parent == plane) DockSidebarLens(seat); };
        SidebarLensTravel.BeginAnimation(TranslateTransform.XProperty, Glide(from.X, to.X));
        SidebarLensTravel.BeginAnimation(TranslateTransform.YProperty, slide);
        SidebarLensScale.BeginAnimation(ScaleTransform.ScaleXProperty, Glide(from.Width / seat.ActualWidth, 1));
        DoubleAnimationUsingKeyFrames Flex(double start, double peak, double end)
        {
            var animation = new DoubleAnimationUsingKeyFrames { Duration = duration };
            animation.KeyFrames.Add(new LinearDoubleKeyFrame(start, KeyTime.FromPercent(0)));
            animation.KeyFrames.Add(new EasingDoubleKeyFrame(peak, KeyTime.FromPercent(0.29)) { EasingFunction = SharedEaseOutCubic });
            animation.KeyFrames.Add(new EasingDoubleKeyFrame(end, KeyTime.FromPercent(1)) { EasingFunction = ease });
            return animation;
        }
        double initial = from.Height / seat.ActualHeight;
        SidebarLensScale.BeginAnimation(ScaleTransform.ScaleYProperty, Flex(initial, Math.Max(1, initial) + Math.Min(0.065, travel / 1500), 1));
        SidebarLensGlint.BeginAnimation(TranslateTransform.XProperty, Flex(glint, Math.Clamp((to.Y - from.Y) / 340, -0.24, 0.5), 0));
    }

    private void DetachSidebarLens()
    {
        SidebarLensTravel.BeginAnimation(TranslateTransform.XProperty, null);
        SidebarLensTravel.BeginAnimation(TranslateTransform.YProperty, null);
        SidebarLensScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        SidebarLensScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        SidebarLensGlint.BeginAnimation(TranslateTransform.XProperty, null);
        if (SidebarLens.Parent is Border seat) seat.Child = null;
        else if (SidebarLens.Parent is Canvas plane) plane.Children.Remove(SidebarLens);
    }

    private void DockSidebarLens(Border seat)
    {
        DetachSidebarLens();
        SidebarLens.Width = SidebarLens.Height = double.NaN;
        seat.Child = SidebarLens;
        SidebarLens.Visibility = Visibility.Visible;
    }
}
