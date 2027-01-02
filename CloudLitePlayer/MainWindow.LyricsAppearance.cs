using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private const int MinLyricsSize = 70;
    private const int MaxLyricsSize = 160;
    private const int LastDepthBand = 7;
    private const int MaxLyricBlurPercent = 200;
    private double _lyricsTypeScale;
    private bool _lyricAlignmentQueued;

    private void AlignLyricFeathers()
    {
        if (LyricsBackdropFeathers.Visibility != Visibility.Visible)
        {
            LyricTopBackdrop.Visual = LyricBottomBackdrop.Visual = null;
            return;
        }
        Align(LyricTopFeather, LyricTopBackdrop);
        Align(LyricBottomFeather, LyricBottomBackdrop);

        void Align(FrameworkElement strip, VisualBrush brush)
        {
            if (!strip.IsVisible || strip.RenderSize.Width <= 0 || strip.RenderSize.Height <= 0) return;
            brush.Visual = ImmersiveBackdropHost;
            brush.Viewbox = new Rect(strip.TranslatePoint(new Point(), ImmersiveBackdropHost), strip.RenderSize);
        }
    }

    private void LyricsPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyLyricsTypography(e.NewSize);
        UpdateFullscreenProportions();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, AlignLyricFeathers);
    }

    private void LyricsSize_Click(object sender, RoutedEventArgs e)
    {
        int step = sender == LyricsSizeReset ? 100 - _settings.LyricsSizePercent : sender == LyricsSizeUp ? 10 : -10;
        _settings.LyricsSizePercent = Math.Clamp(_settings.LyricsSizePercent + step, MinLyricsSize, MaxLyricsSize);
        ApplyLyricsTypography(ImmersiveLyricsLayer.RenderSize);
        AppSettingsService.SaveAsync(_settings);
        SyncImmersiveAutoHideTimer();
    }

    private void ApplyLyricsTypography(Size page)
    {
        // Use the same reference in both window modes; the saved preference is independent of the monitor.
        double fit = page.Width > 0 && page.Height > 0
            ? Math.Clamp(Math.Min(page.Width / 1160, page.Height / 740), 0.72, 3.5)
            : 1;
        ImmersiveTrackInfoScale.ScaleX = ImmersiveTrackInfoScale.ScaleY = fit;
        _settings.LyricsSizePercent = Math.Clamp(_settings.LyricsSizePercent, MinLyricsSize, MaxLyricsSize);
        LyricsSizeReset.Content = $"{_settings.LyricsSizePercent}%";
        LyricsSizeDown.IsEnabled = _settings.LyricsSizePercent > MinLyricsSize;
        LyricsSizeUp.IsEnabled = _settings.LyricsSizePercent < MaxLyricsSize;
        LyricsSizeDown.ToolTip = $"缩小歌词（当前 {_settings.LyricsSizePercent}%）";
        LyricsSizeUp.ToolTip = $"放大歌词（当前 {_settings.LyricsSizePercent}%）";

        double scale = Math.Round(fit * _settings.LyricsSizePercent / 100, 3);
        if (scale == _lyricsTypeScale) return;
        _lyricsTypeScale = scale;
        ImmersiveContentGrid.MaxWidth = Math.Max(1380, 1052 * fit);
        var resources = LyricsItemsControl.Resources;
        resources["LyricsTextSize"] = 31 * scale;
        resources["LyricsLineHeight"] = 41 * scale;
        resources["LyricsTranslationSize"] = 17 * scale;
        resources["LyricsTranslationHeight"] = 24 * scale;
        resources["LyricsRowMargin"] = new Thickness(0, 9 * scale, 0, 9 * scale);
        resources["LyricsRowPadding"] = new Thickness(12 * scale, 6 * scale, 12 * scale, 6 * scale);
        resources["LyricsTranslationMargin"] = new Thickness(0, 3 * scale, 0, 0);
        if (_lyricsBound) RefreshLyricDepth();
        QueueLyricAlignment();
    }

    private void SetImmersiveTrackCredits(TrackItem track)
    {
        var credits = ImmersiveCreditsText.Inlines;
        credits.Clear();
        foreach (var artist in track.ArtistList)
        {
            if (string.IsNullOrWhiteSpace(artist.Name)) continue;
            if (credits.Count > 0) credits.Add(new Run(" / "));
            var link = new Hyperlink(new Run(artist.Name))
            {
                Tag = artist, FontWeight = FontWeights.Medium, ToolTip = $"查看歌手：{artist.Name}"
            };
            link.Click += ImmersiveSingleArtist_Click;
            credits.Add(link);
        }
        if (credits.Count == 0 && !string.IsNullOrWhiteSpace(track.Artists))
            credits.Add(new Run(track.Artists));
        ImmersiveAlbumRun.Text = track.Album;
        ImmersiveAlbumText.Visibility = string.IsNullOrWhiteSpace(track.Album) ? Visibility.Collapsed : Visibility.Visible;
        ImmersiveCreditsText.Visibility = credits.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void QueueLyricAlignment()
    {
        if (!_isLyricsViewOpen || _lyricAlignmentQueued) return;
        _lyricAlignmentQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _lyricAlignmentQueued = false;
            if (_isLyricsViewOpen && !PlaybackVisualsSuspended && _activeLyricIndex >= 0 && !_browsingLyrics)
            {
                ScrollLyricToCenter(_activeLyricIndex);
                PrepareNextLyric(_activeLyricIndex);
            }
        });
    }

    private void SyncLyricBlurStrength()
    {
        int percent = Math.Clamp(_settings.LyricBlurStrengthPercent, 0, MaxLyricBlurPercent);
        _settings.LyricBlurStrengthPercent = percent;
        LyricBlurPercentText.Text = $"{percent}%";
        LyricBlurDown.IsEnabled = percent > 0;
        LyricBlurUp.IsEnabled = percent < MaxLyricBlurPercent;
    }

    private void LyricBlurStrength_Click(object sender, RoutedEventArgs e)
    {
        _settings.LyricBlurStrengthPercent += sender == LyricBlurUp ? 10 : -10;
        SyncLyricBlurStrength();
        if (_lyricsBound) RefreshLyricDepth();
        AppSettingsService.SaveAsync(_settings);
    }

    private void RefreshLyricDepth(int? previous = null)
    {
        int focus = Math.Max(0, _activeLyricIndex);
        int first = 0, last = _lyrics.Count - 1;
        if (previous is int old && Math.Abs(old - focus) <= LastDepthBand)
        {
            first = Math.Max(first, Math.Min(old, focus) - LastDepthBand);
            last = Math.Min(last, Math.Max(old, focus) + LastDepthBand);
        }

        ApplyLyricDepth(first, last, previous >= 0 && previous + 1 == focus && _isLyricsViewOpen);
    }

    private void ApplyLyricDepth(int first, int last, bool animate = false)
    {
        int focus = Math.Max(0, _activeLyricIndex);
        double cueMs = LyricFocusSpanMs(focus);
        double blurScale = _settings.EnableLyricBlur && !_settings.UltraLowMemoryMode
            ? _lyricsTypeScale * (_settings.LyricBlurStrengthPercent / 100d) : 0;
        for (int i = Math.Max(0, first); i <= Math.Min(last, _lyrics.Count - 1); i++)
        {
            var line = _lyrics[i];
            int distance = Math.Abs(i - focus);
            double radius = distance switch
            {
                0 => 0, 1 => 5, 2 => 6.4, 3 => 7.2, 4 => 8, 5 => 8.6, 6 => 9, _ => 9.5
            };
            line.ReleaseHighlight = animate && i == focus - 1 && !_browsingLyrics;
            line.FocusDurationMs = 0;
            line.FocusDelayMs = 0;
            line.ApproachFps = 0;
            if (animate && distance <= 6 && blurScale > 0 && !_browsingLyrics)
            {
                // Share the follower's cue compression and stagger. Do not wait for the
                // focus animation to finish before starting the word clock or its light.
                var (travel, delay) = LyricFollowMotion.LineTiming(i - focus, cueMs);
                line.FocusDurationMs = (int)Math.Round(travel * (distance == 0 ? .62 : distance == 1 ? .68 : .54));
                line.FocusDelayMs = delay;
                // Align the small-text focus ramp to a whole number of frames
                // (160/4, 144/3, 120/3, 60/1). Never cap the singing row.
                if (i > focus && distance <= 2)
                {
                    int hz = Math.Max(1, EffectiveAnimationFps);
                    line.ApproachFps = hz / Math.Max(1, (hz + 12) / 42);
                }
            }
            line.IsActive = i == _activeLyricIndex;
            line.IsPast = i < _activeLyricIndex;
            line.BlurRadius = _browsingLyrics ? 0 : radius * blurScale;
        }
    }
}
