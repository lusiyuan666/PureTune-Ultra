using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private MusicSource _qualityPopupSource = MusicSource.Netease;
    private TrackItem? _qualityLookupTrack;
    private CancellationTokenSource? _qualityLookupCts;

    private AudioQuality GetPreferredQuality(MusicSource source)
    {
        if (source == MusicSource.Local) return AudioQuality.Standard;
        if (source == MusicSource.QQ) return _settings.QQQuality;
        var q = _settings.Quality;
        return Enum.IsDefined(q) ? q : AudioQuality.ExHigh;
    }

    private static string QualitySymbol(AudioQuality quality, MusicSource source) => quality switch
    {
        AudioQuality.Standard => "标准",
        AudioQuality.Higher when source == MusicSource.Netease => "较高",
        AudioQuality.ExHigh or AudioQuality.Higher => "HQ",
        AudioQuality.Lossless => "SQ",
        AudioQuality.Master => source == MusicSource.QQ ? "Hi-Res" : "母带",
        AudioQuality.HiRes => "HR",
        AudioQuality.QqPremium => "臻品",
        AudioQuality.Spatial => source == MusicSource.QQ ? "全景" : "臻音",
        AudioQuality.Sky => "环绕",
        AudioQuality.Dolby => "臻音全景",
        _ => "音质"
    };

    private AudioQuality? CurrentPlaybackQuality(TrackItem? song) =>
        song != null && _actualQualityTrackId == song.Id && _actualQualitySource == song.Source &&
        _qualityCloud == (song.CloudSongId, song.CloudOwnerId) ? _actualTrackQuality : null;

    private bool CanOfferHiRes(MusicSource source) =>
        source == MusicSource.Netease &&
        _player.CurrentTrack is { Source: MusicSource.Netease, CloudSongId: 0 } song &&
        ((song.ReportedTiers & (1 << (int)AudioQuality.HiRes)) != 0 ||
         (_playingSource == source && CurrentPlaybackQuality(song) == AudioQuality.HiRes));

    // Only fill gaps for the open menu. Normal search/playlist rows already carry these fields.
    private async Task CheckMissingTiersAsync(MusicSource source, TrackItem? track)
    {
        if (_qualityAnchor == null || _qualityPopupSource != source ||
            ReferenceEquals(_qualityLookupTrack, track)) return;
        _qualityLookupCts?.Cancel();
        _qualityLookupTrack = track;
        if (source != MusicSource.Netease || CanOfferHiRes(source) ||
            track is not { Source: MusicSource.Netease, CloudSongId: 0, Id: > 0, ReportedTiers: 0 }) return;

        using var check = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        _qualityLookupCts = check;
        long session = _api.SessionRevision;
        try
        {
            var (tiers, rate) = await _api.GetSongTiersAsync(track.Id, check.Token);
            if (tiers == 0 || check.IsCancellationRequested || _isReallyExiting ||
                session != _api.SessionRevision || !ReferenceEquals(track, _player.CurrentTrack) ||
                _qualityAnchor == null || _qualityPopupSource != source) return;
            track.ReportedTiers = tiers;
            track.HiResSampleRate = rate;
            UpdateQualityPopupForSource(source);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is System.Net.Http.HttpRequestException or
            System.Text.Json.JsonException or System.IO.IOException or InvalidOperationException)
        {
            DiagnosticLogger.Warn("Quality", $"NetEase tier details unavailable ({error.GetType().Name})");
        }
        finally
        {
            if (ReferenceEquals(_qualityLookupCts, check)) _qualityLookupCts = null;
        }
    }

    private string QualityStatus(MusicSource source)
    {
        var song = _player.CurrentTrack;
        if (song == null || song.Source != source) return "";
        if (song.IsLocal) return "本地音乐 · 原文件音质";
        if (CurrentPlaybackQuality(song) is not { } quality)
            return "实际音质待音源确认";
        var status = $"实际播放 · {PlatformName(_playingSource)} · {quality.ToDisplayName(_playingSource)}";
        if (_qualityChangeCts is { IsCancellationRequested: false }) return status + "\n正在切换音质";
        if (_playingSource != source) return status + "\n原音源不可用，已切换平台";
        var preferred = GetPreferredQuality(source);
        if (preferred.IncludesStream(source, quality)) return status;
        if (_qualityFallback.Requested == preferred && _qualityFallback.Reason is { } reason)
            return status + "\n" + reason;
        if (preferred == AudioQuality.HiRes && song.ReportedTiers != 0 && !CanOfferHiRes(source))
            return status + "\n本曲未列出独立 HR 音源";
        return status + "\n首选音质暂不可用，已按可用档位播放";
    }

    private bool _hasConfirmedQualityMark;
    private bool _qualityMarkDeferred;

    private void FinishTrackStart(CancellationTokenSource owner)
    {
        if (!ReferenceEquals(_startingTrackCts, owner)) return;
        _startingTrackCts = null;
        // Failed or unknown streams must also settle, even if no audio event arrives.
        if (_qualityMarkDeferred && !_isReallyExiting) UpdateQualityBadgeTexts();
    }

    private void UpdateQualityBadgeTexts()
    {
        var song = _player.CurrentTrack;
        var source = song?.Source ?? _activeSource;
        bool local = song?.IsLocal == true;
        var quality = GetPreferredQuality(source);
        string actual = QualityStatus(source);
        string tip = local ? "本地音乐 · 按原文件音质播放" :
            $"{PlatformName(source)} · 已选 {quality.PreferenceName(source)}" +
            (actual.Length == 0 ? "" : "\n" + actual) + "\n点击切换音质";
        var playing = CurrentPlaybackQuality(song);
        // Only a confirmed master gets the provider's artwork. A preference stays neutral.
        // Selection and stream attachment can each notify us before the decoder
        // confirms the new tier. Hold only the artwork, never the playback metadata.
        _qualityMarkDeferred = _hasConfirmedQualityMark && song != null && !local && playing == null &&
            _startingTrackCts is { IsCancellationRequested: false };
        if (!_qualityMarkDeferred)
        {
            _hasConfirmedQualityMark = local || playing != null;
            string symbol = local ? "原音" : playing is { } tier
                ? QualitySymbol(tier, _playingSource)
                : quality == AudioQuality.HiRes && !CanOfferHiRes(source) ? "音质" : QualitySymbol(quality, source);
            MiniQualityMark.Tag = BigQualityMark.Tag = !_hasConfirmedQualityMark && quality == AudioQuality.Master ? "Pending" : null;
            MiniQualityMark.Content = BigQualityMark.Content = symbol;
        }
        if (playing is AudioQuality.Master or AudioQuality.HiRes or AudioQuality.QqPremium or AudioQuality.Spatial &&
            _player.DecodedFormat is { Length: > 0 } format)
            tip += "\n音源格式 · " + format;
        if (_playingSource == MusicSource.QQ && playing == AudioQuality.Spatial)
            tip += "\n多声道音源 · 立体声输出";
        BigQualityBadge.ToolTip = MiniQualityBadge.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(BigQualityBadge, tip);
        System.Windows.Automation.AutomationProperties.SetName(MiniQualityBadge, tip);
        if (_qualityAnchor != null) UpdateQualityPopupForSource(_qualityPopupSource);
        RefreshQualitySettings();
    }

    private void QualityBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button target) return;
        if (_player.CurrentTrack?.IsLocal == true)
        {
            ClosePlayerFlyouts();
            ShowToast("本地音乐按原文件音质播放");
            return;
        }
        ToggleQualityMenu(target, _player.CurrentTrack?.Source ?? _activeSource);
    }

    private Button? _qualityAnchor;
    private Rect _qualityBounds = Rect.Empty;
    private Rect _qualitySeed;
    private bool _qualityLight;
    private bool _qualityAbove;
    private bool _qualityOpening;
    private int _qualityTransition;
    private const string DefaultQualityHelp = "按账号权限和曲目可用音质播放";

    private double QualityMenuLimit(Button anchor, double anchorTop)
    {
        double height = Math.Max(1, QualityLayer.ActualHeight - 20);
        if (anchor != MiniQualityBadge && anchor != BigQualityBadge) return height;
        // Scroll the options inside the panel. Leave the trigger and title bar accessible.
        double above = anchorTop - 8 - (anchor == BigQualityBadge ? LyricsToolbarClearance : 48);
        return Math.Min(height, Math.Max(180, Math.Floor(above)));
    }

    private void ToggleQualityMenu(Button anchor, MusicSource source)
    {
        if (_qualityAnchor == anchor) { CloseQualityMenu(); return; }
        ClosePlayerFlyouts();
        ++_qualityTransition;
        _qualityAnchor = anchor;
        _qualityPopupSource = source;
        bool lyric = anchor == BigQualityBadge;
        bool settings = anchor == SettingsQQQualityBtn || anchor == SettingsNeteaseQualityBtn;
        bool glass = NormalizedGlassIntensity != "Off";
        bool light = _qualityLight = lyric ? LyricsAreLight : IsCurrentThemeLight;
        var ink = light ? Color.FromRgb(19, 21, 29) : Colors.White;
        QualityCard.Resources["QualityInk"] = FreezeBrush(ink);
        QualityCard.Resources["QualitySecondary"] = FreezeBrush(WithAlpha(ink, 196));
        QualityCard.Resources["ThemeTrackBgBrush"] = FreezeBrush(WithAlpha(ink, 48));
        QualityCard.Resources["ThemeHoverBrush"] = FreezeBrush(WithAlpha(ink, 25));
        QualityTint.Background = AudioSurface(lyric, glass);
        QualityAmbient.Visual = glass && !lyric ? ShellPaint : null;
        QualityReflection.Visual = !glass ? null : settings ? SettingsOverlay :
            lyric ? ImmersiveLyricsLayer : MainViewportLayer;
        QualityBlur.Radius = glass ? GlassBlurRadius(18) : 0;
        QualityBackdrop.Margin = new Thickness(-Math.Ceiling(QualityBlur.Radius));
        QualityRim.Data = QualityMask;
        QualityRim.Visibility = glass ? Visibility.Visible : Visibility.Hidden;
        QualityHelp.Text = DefaultQualityHelp;
        UpdateQualityPopupForSource(source);
        QualityScroll.ScrollToTop();
        QualityCard.MaxHeight = QualityMenuLimit(anchor, anchor.TranslatePoint(new Point(), QualityLayer).Y);
        QualityCard.Visibility = Visibility.Visible;
        QualityCard.IsHitTestVisible = true;
        _qualityBounds = Rect.Empty;
        _qualityOpening = true;
        QualityCard.LayoutUpdated += PositionQualityMenu;
    }

    private void PositionQualityMenu(object? sender, EventArgs e)
    {
        if (_qualityAnchor is not { } anchor) return;
        if (!anchor.IsVisible || !IsVisible) { CloseQualityMenu(); return; }
        var size = QualityCard.RenderSize;
        double width = QualityLayer.ActualWidth, height = QualityLayer.ActualHeight;
        if (size.Width < 1 || size.Height < 1 || width < 1 || height < 1) return;
        var top = anchor.TranslatePoint(new Point(anchor.ActualWidth * .5, 0), QualityLayer);
        double maxHeight = QualityMenuLimit(anchor, top.Y);
        if (QualityCard.MaxHeight != maxHeight) QualityCard.MaxHeight = maxHeight;
        var bottom = anchor.TranslatePoint(new Point(anchor.ActualWidth * .5, anchor.ActualHeight), QualityLayer);
        bool below = height - bottom.Y >= size.Height + 16 && anchor != MiniQualityBadge && anchor != BigQualityBadge;
        double x = Math.Clamp(top.X - size.Width * .5, 8, Math.Max(8, width - size.Width - 8));
        double y = Math.Clamp(below ? bottom.Y + 8 : top.Y - size.Height - 8, 8, Math.Max(8, height - size.Height - 8));
        var bounds = new Rect(new Point(Math.Round(x), Math.Round(y)), size);
        if (_qualityBounds == bounds) return;
        _qualityBounds = bounds;
        _qualityAbove = !below;
        Canvas.SetLeft(QualityCard, bounds.X);
        Canvas.SetTop(QualityCard, bounds.Y);
        if (QualityReflection.Visual is UIElement page)
        {
            // The sampled pixels stay anchored to the page throughout the mask animation.
            var pad = -QualityBackdrop.Margin.Left;
            var origin = QualityLayer.TranslatePoint(new Point(bounds.X-pad, bounds.Y-pad), page);
            var sample = new Size(size.Width + 2*pad, size.Height + 2*pad);
            QualityReflection.Viewbox = new Rect(origin, sample);
            if (QualityAmbient.Visual is UIElement ambient)
                QualityAmbient.Viewbox = new Rect(QualityLayer.TranslatePoint(new Point(bounds.X-pad, bounds.Y-pad), ambient), sample);
        }
        _qualitySeed = new Rect(Math.Clamp(top.X-bounds.X-30, 0, size.Width-60), below ? 0 : size.Height-34, 60, 34);
        if (_qualityOpening)
        {
            _qualityOpening = false;
            AnimateQualityMenu(true);
            if (anchor.IsKeyboardFocused)
                QualityScroll.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }
        else
        {
            QualityMask.BeginAnimation(RectangleGeometry.RectProperty, null);
            QualityMask.Rect = new Rect(size);
        }
    }

    private void CloseQualityMenu()
    {
        if (_qualityAnchor is not { } anchor) return;
        _qualityAnchor = null;
        _qualityLookupCts?.Cancel();
        _qualityLookupTrack = null;
        QualityCard.LayoutUpdated -= PositionQualityMenu;
        if (IsActive && QualityCard.IsKeyboardFocusWithin && anchor.IsVisible) anchor.Focus();
        QualityCard.IsHitTestVisible = false;
        if (_qualityOpening)
        {
            // A second click or a track change can arrive before the first layout.
            _qualityOpening = false;
            ReleaseQualityMenu();
            return;
        }
        AnimateQualityMenu(false);
    }

    private void AnimateQualityMenu(bool show)
    {
        int generation = ++_qualityTransition;
        var duration = TimeSpan.FromMilliseconds(show ? 235 : 165);
        var easing = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseInOut };
        bool fresh = show && QualityCard.Opacity < .01;
        var rect = show ? new Rect(QualityCard.RenderSize) : _qualitySeed;
        var reveal = new RectAnimation(fresh ? _qualitySeed : QualityMask.Rect, rect, duration)
            { EasingFunction = easing, FillBehavior = FillBehavior.Stop };
        double shift = _qualityAbove ? 10 : -10;
        var slide = new DoubleAnimation(fresh ? shift : QualitySlide.Y, show ? 0 : shift, duration)
            { EasingFunction = easing, FillBehavior = FillBehavior.Stop };
        var fade = new DoubleAnimation(QualityCard.Opacity, show ? 1 : 0, duration)
            { EasingFunction = easing, FillBehavior = FillBehavior.Stop };
        if (!show) fade.Completed += (_, _) =>
        {
            if (generation != _qualityTransition) return;
            ReleaseQualityMenu();
        };
        QualityMask.Rect = rect;
        QualitySlide.Y = show ? 0 : shift;
        QualityCard.Opacity = show ? 1 : 0;
        QualityMask.BeginAnimation(RectangleGeometry.RectProperty, reveal);
        QualitySlide.BeginAnimation(TranslateTransform.YProperty, slide);
        QualityCard.BeginAnimation(OpacityProperty, fade);
    }

    private void ReleaseQualityMenu()
    {
        QualityCard.Visibility = Visibility.Collapsed;
        QualityAmbient.Visual = QualityReflection.Visual = null;
        QualityCard.BeginAnimation(OpacityProperty, null);
        QualityCard.Opacity = 0;
    }

    private void QualityHelp_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not Control control) return;
        QualityHelp.Text = control.IsMouseOver || control.IsKeyboardFocusWithin
            ? System.Windows.Automation.AutomationProperties.GetHelpText(control)
            : DefaultQualityHelp;
    }
}
