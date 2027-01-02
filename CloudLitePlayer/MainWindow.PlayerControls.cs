using CloudLitePlayer.Models;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Shape = System.Windows.Shapes.Shape;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private void MiniCreditsSlot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // The available lane depends on both time labels, the action buttons and DPI.
        bool stacked = e.NewSize.Width < 200;
        if (e.NewSize.Width <= 0 || stacked == MiniCredits.Stacked) return;
        MiniCredits.SetStacked(stacked);
        MiniCredits.Margin = stacked ? default : new Thickness(0, 6, 0, 0);
        MiniDivider.Visibility = stacked ? Visibility.Collapsed : Visibility.Visible;
        MiniTitleText.FontSize = stacked ? 13.5 : 16;
        MiniTitleText.FontWeight = stacked ? FontWeights.Normal : FontWeights.SemiBold;
        MiniArtistText.FontSize = stacked ? 11.5 : 14;
    }

    private void SetMiniCredits(TrackItem? track)
    {
        MiniTitleText.Text = track?.Name?.ReplaceLineEndings(" ") ?? "未播放音乐";
        MiniImported.DataContext = track;
        SetArtistNames(MiniArtistText, track);
        if (track == null) MiniArtistText.Inlines.Add(new Run("选择歌曲开始聆听"));
        MiniArtistGroup.Visibility = MiniArtistText.Inlines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MiniArtistText.ToolTip = track == null ? null : MiniArtistText.Text + "\n点击展开歌词 · 右键查看歌手主页";
    }

    // A new row can inherit its item before the template wires DataContextChanged.
    private void RowArtists_Loaded(object sender, RoutedEventArgs e)
    {
        var label = (TextBlock)sender;
        SetArtistNames(label, label.DataContext as TrackItem);
    }

    private void RowArtists_Changed(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBlock { IsLoaded: true } label)
            SetArtistNames(label, e.NewValue as TrackItem);
    }

    // A single line can trim the whole collaboration in the space it was given.
    // Keep individual links and clear them when a virtualized row is recycled.
    private void SetArtistNames(TextBlock label, TrackItem? track)
    {
        var names = label.Inlines;
        bool player = label == MiniArtistText;
        if (!player && track != null && RefreshArtistLinks(names, track)) return;
        names.Clear();
        if (track == null) return;
        var link = player ? null : (Style)FindResource("ListArtistLink");
        foreach (var artist in track.ArtistList)
        {
            if (artist == null || string.IsNullOrWhiteSpace(artist.Name)) continue;
            if (names.Count > 0) names.Add(new Run(" / "));
            var name = new Run(artist.Name.ReplaceLineEndings(" ")) { Tag = artist };
            if (player) name.MouseRightButtonUp += SingleArtist_Click;
            else
            {
                name.Style = link;
                name.MouseLeftButtonUp += SingleArtist_Click;
            }
            names.Add(name);
        }
        if (names.Count == 0 && !string.IsNullOrWhiteSpace(track.Artists))
            names.Add(new Run(track.Artists.ReplaceLineEndings(" ")));
    }

    // A recycled row can receive both DataContextChanged and Loaded. Preserve
    // each Run and separator when the number of links still matches, even
    // for collaborations. A display name alone never identifies a link.
    private static bool RefreshArtistLinks(InlineCollection names, TrackItem track)
    {
        if (names.FirstInline is not Run { Tag: ArtistRef } first) return false;
        var artists = track.ArtistList;
        if (artists.Count * 2 - 1 != names.Count) return false;
        Inline? cursor = first;
        foreach (var artist in artists)
        {
            if (artist == null || string.IsNullOrWhiteSpace(artist.Name)) continue;
            if (cursor is not Run { Tag: ArtistRef } link) return false;
            link.Tag = artist;
            var text = artist.Name.ReplaceLineEndings(" ");
            if (link.Text != text) link.Text = text;
            cursor = link.NextInline?.NextInline;
        }
        return cursor == null;
    }

    private void LyricsOptions_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (LyricsOptionsCard.IsVisible) { CloseLyricsOptions(); return; }
        ClosePlayerFlyouts();
        var point = LyricsOptionsButton.TranslatePoint(new Point(0, LyricsOptionsButton.ActualHeight), PlayerFlyouts);
        Canvas.SetLeft(LyricsOptionsCard, Math.Round(point.X));
        Canvas.SetTop(LyricsOptionsCard, Math.Round(point.Y + 8));
        LyricsOptionsCard.Visibility = Visibility.Visible;
        LyricsOptionsCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(145))
            { EasingFunction = SharedEaseOutCubic, FillBehavior = FillBehavior.Stop });
        if (!LyricsOptionsButton.IsMouseOver) LyricsSizeReset.Focus();
    }

    private void CloseLyricsOptions()
    {
        if (LyricsOptionsCard?.Visibility != Visibility.Visible) return;
        SweepPopup.IsOpen = LyricTimingPopup.IsOpen = false;
        if (LyricsOptionsCard.IsKeyboardFocusWithin) LyricsOptionsButton.Focus();
        LyricsOptionsCard.Visibility = Visibility.Collapsed;
        SyncImmersiveAutoHideTimer();
    }

    private void MoreLyricsSettings_Click(object sender, RoutedEventArgs e)
    {
        CloseLyricsOptions();
        SettingsBtn_Click(sender, e);
        GoToPreference("Sweep");
    }

    private Button SongMenuAnchor => _miniFromLyrics ? BigCollectBtn : MiniAddBtn;
    private bool _miniFromLyrics;

    private void RotateLyricsAdd(double angle)
    {
        if (_miniFromLyrics)
            LyricsAddRotation.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(angle, TimeSpan.FromMilliseconds(165)) { EasingFunction = SharedEaseOutCubic });
    }

    private TrackItem? _miniAddTrack;
    private Rect _miniAddBounds;

    private void MiniAdd_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_miniAddTrack != null) { CloseMiniAdd(); return; }
        if (_player.CurrentTrack is not { } song || BatchActive || sender is not Button { IsVisible:true }) return;
        ClosePlayerFlyouts();
        _miniFromLyrics = sender == BigCollectBtn;
        MiniCommentsButton.Visibility = MiniLikeBtn.Visibility = _miniFromLyrics ? Visibility.Collapsed : Visibility.Visible;
        LyricsCoverRhythm.Visibility = _miniFromLyrics ? Visibility.Visible : Visibility.Collapsed;
        RotateLyricsAdd(45);
        _miniAddTrack = song;
        RenderDownload(MiniDownloadButton, song);
        UpdateBigLikeVisual(song);
        bool glass = NormalizedGlassIntensity != "Off";
        MiniAddReflection.Visual = glass ? (_miniFromLyrics ? ImmersiveLyricsLayer : MainViewportLayer) : null;
        MiniAddBlur.Radius = glass ? GlassBlurRadius(14) : 0;
        if (_miniFromLyrics)
        {
            MiniAddCard.Resources["ThemeSurfaceBrush"] = FindResource("LyricMenuSurface");
            MiniAddCard.Resources["ThemeIconFill"] = MiniAddCard.Resources["ThemeTextPrimary"] = FindResource("LyricInk");
            MiniAddCard.Resources["ThemeTextSecondary"] = FindResource("LyricSecondary");
        }
        MiniAddTint.Background = AudioSurface(_miniFromLyrics, glass);
        MiniAddCard.Visibility = Visibility.Visible;
        MiniAddCard.Measure(new Size(MiniAddCard.Width, double.PositiveInfinity));
        _miniAddBounds = Rect.Empty;
        MiniAddCard.LayoutUpdated += PositionMiniAdd;
        PositionMiniAdd(null, EventArgs.Empty);
        MiniAddCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0,1,TimeSpan.FromMilliseconds(155))
            { EasingFunction = SharedEaseOutCubic, FillBehavior = FillBehavior.Stop });
        if (IsActive && !SongMenuAnchor.IsMouseOver) (MiniLikeBtn.IsVisible && MiniLikeBtn.IsEnabled ? MiniLikeBtn : MiniCollectBtn).Focus();
    }

    private void PositionMiniAdd(object? sender, EventArgs e)
    {
        if (!SongMenuAnchor.IsVisible || BatchActive || !ReferenceEquals(_miniAddTrack, _player.CurrentTrack))
        {
            CloseMiniAdd();
            return;
        }
        var p = SongMenuAnchor.TranslatePoint(new Point(SongMenuAnchor.ActualWidth / 2, 0), PlayerFlyouts);
        double w = MiniAddCard.Width, h = MiniAddCard.DesiredSize.Height;
        double left = p.X - w / 2;
        if (_miniFromLyrics && DesktopLyricsToggleBtn.IsVisible)
        {
            var icon = DesktopLyricsToggleBtn.TranslatePoint(new Point(DesktopLyricsToggleBtn.ActualWidth, 0), PlayerFlyouts);
            left = Math.Max(left, icon.X + 8);
        }
        var bounds = new Rect(Math.Round(Math.Clamp(left, 6, Math.Max(6, PlayerFlyouts.ActualWidth - w - 6))),
            Math.Round(Math.Max(6, p.Y - h - 12)), w, h);
        if (_miniAddBounds == bounds) return;
        if (bounds.Size != _miniAddBounds.Size)
            MiniAddGlass.Clip = new RectangleGeometry(new Rect(bounds.Size), 17, 17);
        _miniAddBounds = bounds;
        Canvas.SetLeft(MiniAddCard, bounds.X);
        Canvas.SetTop(MiniAddCard, bounds.Y);
        if (MiniAddReflection.Visual is UIElement bg)
        {
            var origin = PlayerFlyouts.TranslatePoint(new Point(bounds.X - 12, bounds.Y - 12), bg);
            MiniAddReflection.Viewbox = new Rect(origin, new Size(w + 24,h + 24));
        }
    }

    private void CloseMiniAdd()
    {
        if (_miniAddTrack == null) return;
        RotateLyricsAdd(0);
        _miniAddTrack = null;
        MiniAddCard.LayoutUpdated -= PositionMiniAdd;
        if (IsActive && MiniAddCard.IsKeyboardFocusWithin && SongMenuAnchor.IsVisible) SongMenuAnchor.Focus();
        MiniAddCard.Visibility = Visibility.Collapsed;
        MiniAddReflection.Visual = null;
        if (_miniFromLyrics)
        {
            MiniAddCard.Resources.Remove("ThemeSurfaceBrush");
            MiniAddCard.Resources.Remove("ThemeIconFill");
            MiniAddCard.Resources.Remove("ThemeTextPrimary");
            MiniAddCard.Resources.Remove("ThemeTextSecondary");
        }
    }

    private void MiniAddAction_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var song = _miniAddTrack;
        CloseMiniAdd();
        if (song == null || !ReferenceEquals(song, _player.CurrentTrack)) return;
        if (sender == MiniLikeBtn) BigLikeBtn_Click(sender,e);
        else if (sender == MiniCommentsButton) MiniComments_Click(sender, e);
        else if (sender == MiniDownloadButton) _ = QuickDownloadAsync(song);
        else OpenSongActions(SongMenuAnchor, song, System.Windows.Controls.Primitives.PlacementMode.Top, collectOnly: true);
    }

    // A mouse-up over a card can start anywhere, including outside the window.
    // Only activate the same item, before either drag threshold is crossed.
    private (FrameworkElement Target, object? Item, Point Start, MouseButton Button)? _surfacePress;

    private static object? SurfaceItem(FrameworkElement element, MouseButtonEventArgs e)
    {
        if (element is ListBox list)
            return e.OriginalSource is DependencyObject node &&
                   ItemsControl.ContainerFromElement(list, node) is ListBoxItem row ? row.DataContext : null;
        return element.Tag ?? element.DataContext;
    }

    private void SurfacePressed(object sender, MouseButtonEventArgs e)
    {
        CancelSurfacePress();
        if (sender is not FrameworkElement target) return;
        var item = SurfaceItem(target, e);
        if (target is ListBox && item is not TrackItem) return;
        _surfacePress = (target, item, e.GetPosition(this), e.ChangedButton);
        target.PreviewMouseMove += CheckSurfaceDrag;
        target.MouseLeave += CancelSurfacePress;
        target.Unloaded += CancelSurfacePress;
    }

    private static bool IsTapDistance(Point start, Point end) =>
        Math.Abs(start.X - end.X) < SystemParameters.MinimumHorizontalDragDistance &&
        Math.Abs(start.Y - end.Y) < SystemParameters.MinimumVerticalDragDistance;

    private void CheckSurfaceDrag(object sender, MouseEventArgs e)
    {
        if (_surfacePress is { } press && !IsTapDistance(press.Start, e.GetPosition(this)))
            CancelSurfacePress();
    }

    private void CancelSurfacePress(object? sender = null, RoutedEventArgs? e = null)
    {
        if (_surfacePress is not { } press) return;
        _surfacePress = null;
        press.Target.PreviewMouseMove -= CheckSurfaceDrag;
        press.Target.MouseLeave -= CancelSurfacePress;
        press.Target.Unloaded -= CancelSurfacePress;
    }

    private bool IsSurfaceClick(object sender, MouseButtonEventArgs e)
    {
        if (_surfacePress is not { } press || press.Button != e.ChangedButton) return false;
        CancelSurfacePress();
        return press.Target == sender && ReferenceEquals(press.Item, SurfaceItem(press.Target, e)) &&
               IsTapDistance(press.Start, e.GetPosition(this));
    }

    private Point? _lyricsPress;
    private FrameworkElement? _volumeAnchor;
    private DispatcherTimer? _audioHintTimer;
    private bool _dismissedByPress;
    private Rect _volumeBounds;

    // Use a press/release pair. A captured seek, button drag or release over the
    // pill after pressing elsewhere must never be treated as a lyrics shortcut.
    private bool IsLyricsEntry(Point p)
    {
        if (BatchActive || !NormalPlayerControls.IsVisible || _isLyricsViewOpen ||
            !new Rect(-14, 0, NormalPlayerControls.ActualWidth + 28, NormalPlayerControls.ActualHeight).Contains(p)) return false;
        var rail = MiniProgressTrack.TranslatePoint(new Point(), NormalPlayerControls);
        var left = MiniTransport.TranslatePoint(new Point(MiniTransport.ActualWidth, 0), NormalPlayerControls).X;
        var right = MiniActions.TranslatePoint(new Point(), NormalPlayerControls).X;
        if (p.X < left + 4) return false;
        var actions = MiniActions.TranslatePoint(new Point(), NormalPlayerControls);
        if (new Rect(right - 2, actions.Y - 3, MiniActions.ActualWidth + 4, MiniActions.ActualHeight + 6).Contains(p)) return false;
        return !new Rect(rail.X - 3, rail.Y - 1, MiniProgressTrack.ActualWidth + 6, MiniProgressTrack.ActualHeight + 4).Contains(p);
    }

    private void PlayerPress(object sender, MouseButtonEventArgs e)
    {
        var point = e.GetPosition(NormalPlayerControls);
        _lyricsPress = !_dismissedByPress && IsLyricsEntry(point) ? point : null;
    }

    private void PlayerRelease(object sender, MouseButtonEventArgs e)
    {
        var start = _lyricsPress;
        _lyricsPress = null;
        var end = e.GetPosition(NormalPlayerControls);
        if (start is not Point p || _isDraggingSlider || !IsLyricsEntry(end) ||
            !IsTapDistance(p, end)) return;
        e.Handled = true;
        OpenLyricsView_Click(this, e);
    }

    private static void SetExclusiveGlyph(Shape glyph, bool lyric, bool enabled, bool active)
    {
        glyph.SetResourceReference(Shape.StrokeProperty, enabled
            ? lyric ? "LyricAccent" : "ThemeAccentBrush"
            : lyric ? "LyricInk" : "ThemeIconFill");
        glyph.Opacity = enabled && !active ? .68 : 1;
    }

    private void VolumeMute(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        e.Handled = true;
        MuteBtn_Click(sender, e);
    }

    private DispatcherTimer? _volumeDelay;
    private bool _autoVolume;

    private void VolumeButtonClick(object sender, RoutedEventArgs e)
    {
        if (MuteBtn.IsMouseOver && Mouse.DirectlyOver != null && !Keyboard.IsKeyDown(Key.Space))
            MuteBtn_Click(sender, e);
        else ToggleVolume(sender, e);
    }

    private void VolumeHover(object sender, MouseEventArgs e) => PlanVolume(true);
    private void VolumeAway(object sender, MouseEventArgs e) => PlanVolume(false);
    private void PlanVolume(bool entering)
    {
        if (_volumeDelay == null)
        {
            _volumeDelay = new DispatcherTimer();
            _volumeDelay.Tick += (_,_) =>
            {
                _volumeDelay.Stop();
                if (_volumeAnchor == null && MuteBtn.IsMouseOver && IsActive &&
                    !_isSettingsOpen && _qualityAnchor == null && _miniAddTrack == null &&
                    Mouse.Captured == null && Mouse.LeftButton == MouseButtonState.Released)
                {
                    ToggleVolume(MuteBtn,new RoutedEventArgs());
                    _autoVolume = _volumeAnchor != null;
                }
                else if (_autoVolume && !VolumeCard.IsMouseOver && !MuteBtn.IsMouseOver)
                {
                    if (VolumeCard.IsMouseCaptureWithin) _volumeDelay.Start();
                    else CloseVolumeCard();
                }
            };
        }
        _volumeDelay.Stop();
        _volumeDelay.Interval = TimeSpan.FromMilliseconds(entering ? 160 : 330);
        _volumeDelay.Start();
    }

    private void ToggleVolume(object sender, RoutedEventArgs e)
    {
        if (_isLyricsViewOpen || sender != MuteBtn || BatchActive || !MuteBtn.IsVisible) return;
        var anchor = MuteBtn;
        if (_volumeAnchor == anchor) { CloseVolumeCard(); return; }
        ClosePlayerFlyouts();
        _volumeAnchor = anchor;
        UpdateVolumeCaption();
        bool glass = NormalizedGlassIntensity != "Off";
        VolumeReflection.Visual = glass ? MainViewportLayer : null;
        VolumeBlur.Radius = glass ? GlassBlurRadius(14) : 0;
        VolumeTint.Background = AudioSurface(false, glass);
        VolumePercent.SetResourceReference(Control.ForegroundProperty, "ThemeTextPrimary");
        VolumeCard.Visibility = Visibility.Visible;
        _volumeBounds = Rect.Empty;
        VolumeCard.LayoutUpdated += PositionVolume;
        PositionVolume(null, EventArgs.Empty);
        VolumeCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(175))
            { EasingFunction = SharedEaseOutCubic, FillBehavior = FillBehavior.Stop });
        if (IsActive && (Keyboard.IsKeyDown(Key.Space) || !anchor.IsMouseOver)) VolumeSlider.Focus();
    }

    private SolidColorBrush AudioSurface(bool lyric, bool glass)
    {
        bool light = lyric ? LyricsAreLight : IsCurrentThemeLight;
        byte a = glass ? (byte)Math.Clamp(218 - Look.Transparency, 130, 210) : (byte)255;
        return FreezeBrush(light ? Color.FromArgb(a, 249, 249, 252) : Color.FromArgb(a, 32, 33, 40));
    }

    private void PositionVolume(object? sender, EventArgs e)
    {
        if (_volumeAnchor == null) return;
        if (!_volumeAnchor.IsVisible || BatchActive) { CloseVolumeCard(); return; }
        var pos = _volumeAnchor.TranslatePoint(new Point(_volumeAnchor.ActualWidth * .5, 0), PlayerFlyouts);
        var r = new Rect(Math.Round(Math.Clamp(pos.X - VolumeCard.Width / 2, 6,
                Math.Max(6, PlayerFlyouts.ActualWidth - VolumeCard.Width - 6))),
            Math.Round(Math.Max(6, pos.Y - VolumeCard.Height - 3)), VolumeCard.Width, VolumeCard.Height);
        if (r == _volumeBounds) return;
        _volumeBounds = r;
        Canvas.SetLeft(VolumeCard, r.Left);
        Canvas.SetTop(VolumeCard, r.Top);
        if (VolumeReflection.Visual is UIElement bg)
        {
            var o = PlayerFlyouts.TranslatePoint(new Point(r.Left - 12, r.Top - 12), bg);
            VolumeReflection.Viewbox = new Rect(o.X, o.Y, r.Width + 24, r.Height + 17);
        }
    }

    private void CloseVolumeCard()
    {
        _volumeDelay?.Stop();
        _autoVolume = false;
        if (_volumeAnchor == null) return;
        var anchor = _volumeAnchor;
        _volumeAnchor = null;
        VolumeCard.LayoutUpdated -= PositionVolume;
        if (IsActive && VolumeCard.IsKeyboardFocusWithin && anchor.IsVisible) anchor.Focus();
        if (VolumeCard.IsMouseCaptureWithin) Mouse.Capture(null);
        VolumeCard.Visibility = Visibility.Collapsed;
        VolumeReflection.Visual = null;
    }

    private void DismissVolumeOutside(MouseButtonEventArgs e)
    {
        _dismissedByPress = false;
        _lyricsPress = null;
        if (LyricsOptionsCard.IsVisible && !LyricsOptionsCard.IsMouseOver && !LyricsOptionsButton.IsMouseOver)
        {
            _dismissedByPress = true;
            CloseLyricsOptions();
        }
        if (_miniAddTrack != null && !MiniAddCard.IsMouseOver && !SongMenuAnchor.IsMouseOver)
        {
            _dismissedByPress = true;
            CloseMiniAdd();
        }
        if (_volumeAnchor == null || VolumeCard.IsMouseOver || _volumeAnchor.IsMouseOver) return;
        _dismissedByPress = true;
        CloseVolumeCard();
    }

    private bool HandleVolumeKey(KeyEventArgs e)
    {
        if (LyricsOptionsCard.IsVisible && e.Key == Key.Escape)
        {
            CloseLyricsOptions();
            e.Handled = true;
            return true;
        }
        if (_miniAddTrack != null)
        {
            if (e.Key == Key.Escape) { CloseMiniAdd(); e.Handled = true; return true; }
            if (e.Key is Key.Down or Key.Up)
            {
                System.Windows.Controls.Primitives.ButtonBase[] items = [MiniLikeBtn, MiniCollectBtn, MiniDownloadButton, LyricsCoverRhythm, MiniCommentsButton];
                int i = Array.FindIndex(items, b => b.IsKeyboardFocused);
                if (i < 0 && e.Key == Key.Up) i = 0;
                for (int n = 0; n < items.Length; n++)
                {
                    i = (i + (e.Key == Key.Down ? 1 : -1) + items.Length) % items.Length;
                    if (items[i].IsVisible && items[i].IsEnabled && items[i].Focus()) break;
                }
                e.Handled = true;
                return true;
            }
            if (MiniAddCard.IsKeyboardFocusWithin) return true;
        }
        if (_volumeAnchor == null) return false;
        if (e.Key == Key.Escape) { CloseVolumeCard(); e.Handled = true; return true; }
        if (e.Key == Key.Tab) { CloseVolumeCard(); return false; }
        if (e.Key is Key.Up or Key.Down)
        {
            AdjustVolumeByDelta(e.Key == Key.Up ? 2 : -2);
            e.Handled = true;
            return true;
        }
        return VolumeCard.IsKeyboardFocusWithin;
    }

    private void UpdateVolumeCaption()
    {
        if (VolumePercent == null) return;
        VolumePercent.Content = $"{(_player.IsMuted ? 0 : Math.Round(Math.Clamp(_player.Volume, 0, 1) * 100))}%";
    }

    private DispatcherTimer? _lyricsVolumeBadgeTimer;
    private bool _lyricsVolumeBadgeShown;

    private void LyricsVolume_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateLyricsVolumeBadge();

    private void UpdateLyricsVolumeBadge()
    {
        if (BigVolumeBadge == null || BigVolumeSlider?.Parent is not Grid host) return;
        double ratio = BigVolumeSlider.Value;
        BigVolumeBadge.Text = Math.Round(ratio * 100).ToString("0");
        BigVolumeBadgeTranslate.X = ratio * host.ActualWidth - BigVolumeBadge.Width / 2;
    }

    private void SetLyricsVolumeBadge(bool show, int ms)
    {
        if (_lyricsVolumeBadgeShown == show) return;
        _lyricsVolumeBadgeShown = show;
        BigVolumeBadge.BeginAnimation(OpacityProperty,
            new DoubleAnimation(show ? .92 : 0, TimeSpan.FromMilliseconds(ms)) { EasingFunction = SharedEaseOutCubic });
    }

    private void VolumeArea_MouseEnter(object sender, MouseEventArgs e)
    {
        _lyricsVolumeBadgeTimer?.Stop();
        UpdateLyricsVolumeBadge();
        SetLyricsVolumeBadge(true, 110);
    }

    private void VolumeArea_MouseLeave(object sender, MouseEventArgs e)
    {
        _lyricsVolumeBadgeTimer?.Stop();
        SetLyricsVolumeBadge(false, 180);
    }

    private void ShowTransientVolumeBadge()
    {
        UpdateVolumeCaption();
        if (_initializingSettings || !IsLoaded || _volumeAnchor != null || _isInLowPowerBackground || _isSettingsOpen) return;
        if (!_isLyricsViewOpen)
        {
            ShowAudioHint(MuteBtn, _player.IsMuted ? "已静音" : $"音量 {VolumePercent.Content}", 850);
            return;
        }
        UpdateLyricsVolumeBadge();
        SetLyricsVolumeBadge(true, 90);
        _lyricsVolumeBadgeTimer?.Stop();
        if (BigVolumeArea.IsMouseOver) return;
        if (_lyricsVolumeBadgeTimer == null)
        {
            _lyricsVolumeBadgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
            _lyricsVolumeBadgeTimer.Tick += (_, _) =>
            {
                _lyricsVolumeBadgeTimer.Stop();
                if (!BigVolumeArea.IsMouseOver) SetLyricsVolumeBadge(false, 220);
            };
        }
        _lyricsVolumeBadgeTimer.Start();
    }

    private void ShowAudioHint(FrameworkElement anchor, string text, int duration = 1750)
    {
        if (!anchor.IsVisible || !IsVisible) return;
        bool lyric = anchor == LyricsExclusiveButton;
        AudioHintText.Text = text;
        AudioHintText.SetResourceReference(TextBlock.ForegroundProperty, lyric ? "LyricInk" : "ThemeTextPrimary");
        AudioHint.Background = AudioSurface(lyric, false);
        AudioHint.Visibility = Visibility.Visible;
        AudioHint.Measure(new Size(270, double.PositiveInfinity));
        var pos = anchor.TranslatePoint(new Point(anchor.ActualWidth * .5, 0), PlayerFlyouts);
        var size = AudioHint.DesiredSize;
        Canvas.SetLeft(AudioHint, Math.Clamp(pos.X - size.Width * .5, 8, Math.Max(8, PlayerFlyouts.ActualWidth - size.Width - 8)));
        Canvas.SetTop(AudioHint, pos.Y > size.Height + 12 ? pos.Y - size.Height - 7 : pos.Y + anchor.ActualHeight + 7);
        AudioHintTravel.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(210)) { EasingFunction = SharedEaseOutCubic });
        AudioHint.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(135)));
        if (_audioHintTimer == null)
        {
            _audioHintTimer = new DispatcherTimer();
            _audioHintTimer.Tick += (_, _) =>
            {
                _audioHintTimer.Stop();
                var hide = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
                hide.Completed += (_, _) => { if (!_audioHintTimer.IsEnabled) AudioHint.Visibility = Visibility.Collapsed; };
                AudioHint.BeginAnimation(OpacityProperty, hide);
            };
        }
        _audioHintTimer.Stop();
        _audioHintTimer.Interval = TimeSpan.FromMilliseconds(duration);
        _audioHintTimer.Start();
    }

    private void ClosePlayerFlyouts()
    {
        CloseLyricsOptions();
        _lyricsPress = null;
        CloseMiniAdd();
        CloseQualityMenu();
        CloseVolumeCard();
        _lyricsVolumeBadgeTimer?.Stop();
        if (BigVolumeBadge != null) SetLyricsVolumeBadge(false, 180);
        _audioHintTimer?.Stop();
        if (AudioHint != null) AudioHint.Visibility = Visibility.Collapsed;
    }
}
