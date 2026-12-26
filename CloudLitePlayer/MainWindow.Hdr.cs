using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private HdrHighlights? _hdrRenderer;
    private HdrDisplay _hdrDisplay;
    private DispatcherTimer? _hdrPoll;
    private bool _hdrAttached, _hdrFailed;
    private int _hdrGeneration;
    private bool HdrWanted => _settings.EnableHdrHighlights && IsLoaded && IsVisible && !_isReallyExiting &&
        !PlaybackVisualsSuspended && WindowState != WindowState.Minimized &&
        (_isLyricsViewOpen || SettingsOverlay.IsVisible);
    private KaraokeText? _hdrText;

    private void WireHdrHighlights()
    {
        Loaded += (_, _) => RefreshHdrHighlights();
        HdrCompareSlot.SizeChanged += (_, _) => UpdateHdrCompareButton();
        SettingsOverlay.IsVisibleChanged += (_, _) => RefreshHdrHighlights();
        IsVisibleChanged += (_, _) => RefreshHdrHighlights();
        Closed += (_, _) =>
        {
            _hdrSettingsSaveTimer?.Stop();
            StopHdrRendering();
        };
    }

    private void RefreshHdrHighlights()
    {
        // Opening the settings panel must not hide a renderer failure behind
        // a successful monitor query. Allow a fresh attempt on re-entry.
        if (!_settings.EnableHdrHighlights || (_isLyricsViewOpen && !SettingsOverlay.IsVisible))
            _hdrFailed = false;
        StopHdrRendering();
        if (!HdrWanted) return;
        if (_hdrPoll == null)
        {
            _hdrPoll = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
            _hdrPoll.Tick += (_, _) => CheckHdrDisplay();
        }
        CheckHdrDisplay();
    }

    private async void CheckHdrDisplay()
    {
        _hdrPoll?.Stop();
        if (!HdrWanted)
        {
            StopHdrRendering();
            return;
        }
        var hwnd = new WindowInteropHelper(this).Handle;
        int generation = ++_hdrGeneration;
        // DXGI enumeration and the display driver's color query can block for
        // more than a 160 Hz frame. Discard replies from an earlier view/DPI.
        var current = await Task.Run(() => HdrDisplay.Read(hwnd));
        if (generation != _hdrGeneration || !HdrWanted) return;
        if (current != _hdrDisplay)
        {
            StopHdrRendering();
            _hdrFailed = false;
            _hdrDisplay = current;
        }
        _hdrPoll?.Start();
        UpdateHdrStatus();
        if (_hdrFailed) return;
        bool room = HdrHighlights.LyricExtra(current, 100) > 0;
        if (!room || !_isLyricsViewOpen || SettingsOverlay.IsVisible || _hdrAttached ||
            (_settings.HdrLyricBoost == 0 && _settings.HdrCoverBoost == 0)) return;
        CompositionTarget.Rendering += RenderHdr;
        _hdrAttached = true;
        UpdateHdrCompareButton();
    }

    private void UpdateHdrCompareButton()
    {
        // The optional button must never displace playback or window controls.
        HdrCompareButton.Visibility = _hdrAttached && HdrCompareSlot.ActualWidth >= 70
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StopHdrRendering()
    {
        ++_hdrGeneration;
        _hdrPoll?.Stop();
        if (_hdrAttached) CompositionTarget.Rendering -= RenderHdr;
        _hdrAttached = false;
        UpdateHdrCompareButton();
        _hdrText = null;

        var old = _hdrRenderer;
        _hdrRenderer = null;
        old?.Dispose();
    }

    private bool HdrOccluded(FrameworkElement target)
    {
        if (!FreeListenCard.IsVisible && !CacheActivity.IsVisible && !SongTransferStrip.IsVisible &&
            !BatchFloat.IsVisible && !MiniAddCard.IsVisible && !VolumeCard.IsVisible &&
            !CacheInviteCard.IsVisible) return false;
        var area = target.TransformToAncestor(this).TransformBounds(new Rect(target.RenderSize));
        bool Overlaps(FrameworkElement other) => other.IsVisible &&
            area.IntersectsWith(other.TransformToAncestor(this).TransformBounds(new Rect(other.RenderSize)));
        return Overlaps(FreeListenCard) || Overlaps(CacheActivity) || Overlaps(SongTransferStrip) ||
            Overlaps(BatchFloat) || Overlaps(MiniAddCard) || Overlaps(VolumeCard) || Overlaps(CacheInviteCard);
    }

    private void RenderHdr(object? sender, EventArgs args)
    {
        try
        {
            if (!_isLyricsViewOpen || PlaybackVisualsSuspended || !IsVisible || WindowState == WindowState.Minimized)
            {
                StopHdrRendering();
                return;
            }
            // These WPF overlays belong to the same HWND and must cover the
            // highlights too. A popup HWND already occludes the composition.
            if (!ImmersiveLyricsLayer.IsVisible || ImmersiveLyricsLayer.Opacity < .999 ||
                Math.Abs(LyricsLayerTranslate.Y) > .25 ||
                SettingsOverlay.IsVisible || LoginOverlay.IsVisible || WhatsNewOverlay.IsVisible ||
                ArtistBioOverlay.IsVisible || RoamPrompt.IsVisible || HdrCompareButton.IsPressed ||
                QueueOverlay.IsVisible || QualityCard.IsVisible || _inSizeMove)
            {
                _hdrRenderer?.Hide();
                return;
            }
            _hdrRenderer ??= new HdrHighlights(this, new WindowInteropHelper(this).Handle,
                _hdrDisplay, _settings.HdrLyricBoost, _settings.HdrCoverBoost);
            bool artReady = BigCoverImage.IsVisible && BigCoverImage.Opacity >= .999 &&
                BigCoverPrevImage.Opacity < .001 && !CoverQueuePanel.IsVisible &&
                Math.Abs(BigCoverNextScale.ScaleX - 1) < .001 && Math.Abs(BigCoverNextTranslate.Y) < .1 &&
                !HdrOccluded(BigCoverContainer);
            KaraokeText? active = null;
            if (!_isCoverFocusMode && !_browsingLyrics && LyricsItemsControl.IsVisible &&
                ImmersiveRightLyricsColumn.Opacity >= .999 && Math.Abs(ImmersiveLyricsTranslate.X) < .25 &&
                ImmersiveRightLyricsColumn.CacheMode == null &&
                (uint)_activeLyricIndex < (uint)_lyrics.Count && _settings.HdrLyricBoost > 0)
            {
                if (_hdrText?.IsVisible != true || _hdrText.DataContext != _lyrics[_activeLyricIndex])
                    _hdrText = LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(_activeLyricIndex)
                        is FrameworkElement row ? FindDescendant<KaraokeText>(row) : null;
                if (_hdrText is { Singing: true, IsVisible: true } text && LyricsItemsControl.IsAncestorOf(text))
                {
                    var bounds = text.TransformToAncestor(LyricsItemsControl)
                        .TransformBounds(new Rect(text.RenderSize));
                    double h = LyricsItemsControl.ActualHeight;
                    // Only light the fully opaque part of FlowLyricsFade, never
                    // a row that is scrolling through the fading viewport edges.
                    bool fades = LyricsItemsControl.OpacityMask != null || LyricsBackdropFeathers.IsVisible;
                    if (bounds.Top >= (fades ? .18 * h : 0) && bounds.Bottom <= (fades ? .78 * h : h) &&
                        !HdrOccluded(text))
                    {
                        _wordClock.EnsureRendered(((RenderingEventArgs)args).RenderingTime);
                        active = text;
                    }
                }
            }
            _hdrRenderer.Render(BigCoverContainer, artReady ? BigCoverImage.Source : null,
                BigCoverClip.RadiusX, active);
        }
        catch (Exception error)
        {
            _hdrFailed = true;
            StopHdrRendering();
            DiagnosticLogger.Warn("HDR", $"Layer unavailable: {error.GetType().Name} (0x{error.HResult:X8})");
            UpdateHdrStatus();
        }
    }
}
