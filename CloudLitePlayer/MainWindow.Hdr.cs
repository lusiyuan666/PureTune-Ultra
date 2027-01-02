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
        !PlaybackVisualsSuspended && WindowState != WindowState.Minimized;
    private KaraokeText? _hdrText;

    private void WireHdrHighlights()
    {
        var pressed = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(
            System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, HdrCompareButton.GetType());
        pressed.AddValueChanged(HdrCompareButton, HdrComparisonChanged);
        Closed += (_, _) => pressed.RemoveValueChanged(HdrCompareButton, HdrComparisonChanged);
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

    private void HdrComparisonChanged(object? sender, EventArgs e) => ApplyHdrBase();

    private int _hdrBase = 100;
    private byte _lyricVeilAlpha;
    private void ApplyHdrBase()
    {
        int level = HdrWanted && !_hdrFailed && _hdrDisplay.HasRoom && !HdrCompareButton.IsPressed
            ? Math.Clamp(_settings.HdrBaseBrightness, 50, 150) : 100;
        if (_hdrBase == level) return;
        _hdrBase = level;
        // Fold the adjustment into the existing flow field or the existing
        // backdrop veil. Never run a second blur/shader across the lyrics.
        AmbientBlobsLayer.SetBaseGain(level / 100f);
        ShellBaseTone.Visibility = level == 100 ? Visibility.Collapsed : Visibility.Visible;
        ShellBaseTone.Background = level == 100 ? null : BaseToneBrush(0);
        LyricVeil.Background = BaseToneBrush(_lyricVeilAlpha);
    }

    private SolidColorBrush BaseToneBrush(byte veil)
    {
        // Combine the palette's white veil and the user's tint in one pass.
        double tint = _hdrBase < 100 ? (100 - _hdrBase) / 100d : (_hdrBase - 100) / 400d;
        double white = (1 - tint) * veil / 255d;
        double alpha = tint + white;
        byte gray = (byte)Math.Round(255 * (alpha == 0 ? 0 : (_hdrBase >= 100 ? 1 : white / alpha)));
        return FreezeBrush(Color.FromArgb((byte)Math.Round(255 * alpha), gray, gray, gray));
    }

    private void RefreshHdrHighlights(bool monitorChanged = false)
    {
        // Opening the settings panel must not hide a renderer failure behind
        // a successful monitor query. Allow a fresh attempt on re-entry.
        if (!_settings.EnableHdrHighlights || (_isLyricsViewOpen && !SettingsOverlay.IsVisible))
            _hdrFailed = false;
        StopHdrRendering();
        if (!HdrWanted || monitorChanged)
        {
            _hdrDisplay = default;
            ApplyHdrBase();
            UpdateHdrCompareButton();
            if (!HdrWanted) return;
            UpdateHdrStatus();
        }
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
        ApplyHdrDisplay(current);
    }

    private void ApplyHdrDisplay(HdrDisplay current)
    {
        if (current != _hdrDisplay)
        {
            _hdrFailed = false;
            _hdrDisplay = current;
            if (!current.HasRoom) StopHdrRendering();
        }
        _hdrPoll?.Start();
        ApplyHdrBase();
        UpdateHdrStatus();
        EnsureHdrScene();
    }

    // Keep the display result and device across page changes. A monitor
    // change, DPI change, suspend or settings change still resets the scene.
    private void EnsureHdrScene()
    {
        if (!HdrWanted || _hdrFailed || SettingsOverlay.IsVisible || !_hdrDisplay.HasRoom) return;
        if (HdrHighlights.LyricExtra(_hdrDisplay, _settings.HdrLyricBoost, _settings.HdrLyricPeakNits) <= 0 &&
            HdrHighlights.Extra(_hdrDisplay, _settings.HdrCoverBoost) <= 0)
        {
            if (_hdrRenderer != null)
            {
                StopHdrRendering();
                _hdrPoll?.Start();
            }
            UpdateHdrCompareButton();
            return;
        }
        try
        {
            _hdrRenderer?.SetLevels(_hdrDisplay, _settings.HdrLyricBoost,
                _settings.HdrCoverBoost, _settings.HdrLyricPeakNits);
            _hdrRenderer ??= new HdrHighlights(this, new WindowInteropHelper(this).Handle,
                _hdrDisplay, _settings.HdrLyricBoost, _settings.HdrCoverBoost, _settings.HdrLyricPeakNits);
            // A monitor poll must not restart an already parked homepage.
            if (_isLyricsViewOpen || ImmersiveLyricsLayer.IsVisible)
                StartHdrFrames();
            UpdateHdrCompareButton();
        }
        catch (Exception error) { FailHdr(error); }
    }

    private void StartHdrFrames()
    {
        if (_hdrAttached) return;
        CompositionTarget.Rendering += RenderHdr;
        _hdrAttached = true;
    }

    private void PauseHdrFrames()
    {
        if (!_hdrAttached) return;
        CompositionTarget.Rendering -= RenderHdr;
        _hdrAttached = false;
    }

    private void FailHdr(Exception error)
    {
        _hdrFailed = true;
        ApplyHdrBase();
        StopHdrRendering();
        DiagnosticLogger.Warn("HDR", $"Layer unavailable: {error.GetType().Name} (0x{error.HResult:X8})");
        UpdateHdrStatus();
    }

    private void UpdateHdrCompareButton()
    {
        // The optional button must never displace playback or window controls.
        HdrCompareButton.Visibility = _isLyricsViewOpen && !SettingsOverlay.IsVisible && (_hdrAttached ||
            (HdrWanted && !_hdrFailed && _hdrDisplay.HasRoom && _settings.HdrBaseBrightness != 100)) &&
            HdrCompareSlot.ActualWidth >= 70
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StopHdrRendering()
    {
        ++_hdrGeneration;
        _hdrPoll?.Stop();
        PauseHdrFrames();
        UpdateHdrCompareButton();
        _hdrText = null;

        var old = _hdrRenderer;
        _hdrRenderer = null;
        old?.Dispose();
    }

    private bool HdrOccluded(FrameworkElement target)
    {
        if (!FreeListenCard.IsVisible && !CacheActivity.IsVisible && !SongTransferStrip.IsVisible &&
            !BatchFloat.IsVisible && !LyricsOptionsCard.IsVisible && !MiniAddCard.IsVisible && !VolumeCard.IsVisible &&
            !CacheInviteCard.IsVisible) return false;
        var area = target.TransformToAncestor(this).TransformBounds(new Rect(target.RenderSize));
        bool Overlaps(FrameworkElement other) => other.IsVisible &&
            area.IntersectsWith(other.TransformToAncestor(this).TransformBounds(new Rect(other.RenderSize)));
        return Overlaps(FreeListenCard) || Overlaps(CacheActivity) || Overlaps(SongTransferStrip) ||
            Overlaps(BatchFloat) || Overlaps(LyricsOptionsCard) || Overlaps(MiniAddCard) || Overlaps(VolumeCard) || Overlaps(CacheInviteCard);
    }

    private static double Feather(double distance, double low, double high, double full)
    {
        const double a = 66d / 255, b = 206d / 255;
        if (distance < low) return a * distance / low;
        if (distance < high) return a + (b - a) * (distance - low) / (high - low);
        return distance < full ? b + (1 - b) * (distance - high) / (full - high) : 1;
    }

    private void RenderHdr(object? sender, EventArgs args)
    {
        try
        {
            if (!HdrWanted || _hdrRenderer == null)
            {
                StopHdrRendering();
                return;
            }
            // A flyout may still be up on the last frame. Clear the page's surfaces
            // before testing occlusion, leaving just a warm device for the next entry.
            if (!ImmersiveLyricsLayer.IsVisible)
            {
                _hdrRenderer.Render(BigCoverContainer, null, BigCoverClip.RadiusX, null);
                _hdrText = null;
                if (!_isLyricsViewOpen) PauseHdrFrames();
                UpdateHdrCompareButton();
                return;
            }
            // These WPF overlays belong to the same HWND and must cover the
            // highlights too. A popup HWND already occludes the composition.
            if (SettingsOverlay.IsVisible || LoginOverlay.IsVisible || WhatsNewOverlay.IsVisible ||
                ArtistBioOverlay.IsVisible || RoamPrompt.IsVisible || HdrCompareButton.IsPressed ||
                QueueOverlay.IsVisible || QualityCard.IsVisible)
            {
                _hdrRenderer.Hide();
                return;
            }
            float fade = (float)ImmersiveLyricsLayer.Opacity;
            bool artReady = fade > 0 && BigCoverImage.IsVisible && BigCoverImage.Opacity >= .999 &&
                BigCoverPrevImage.Opacity < .001 && !CoverQueuePanel.IsVisible &&
                Math.Abs(BigCoverNextScale.ScaleX - 1) < .001 && Math.Abs(BigCoverNextTranslate.Y) < .1 &&
                !HdrOccluded(BigCoverContainer);
            KaraokeText? active = null;
            bool warmNext = false;
            float standby = 0;
            float baseOpacity = 1;
            float rowLight = 1;
            if (!_isCoverFocusMode && !_browsingLyrics && LyricsItemsControl.IsVisible &&
                ImmersiveRightLyricsColumn.Opacity > 0 &&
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
                    // A newly centred row can start a few pixels inside the
                    // feather. Match the mask continuously, rather than waiting
                    // for its entire layout box to pass the 78% boundary.
                    if (bounds.Top >= 0 && bounds.Bottom <= h && h > 0 && !HdrOccluded(text))
                    {
                        if (LyricsItemsControl.OpacityMask != null || LyricsBackdropFeathers.IsVisible)
                            rowLight = (float)Math.Min(Feather(bounds.Top / h, .055, .125, .18),
                                Feather(1 - bounds.Bottom / h, .06, .15, .22));
                        _wordClock.EnsureRendered(((RenderingEventArgs)args).RenderingTime);
                        int next = _activeLyricIndex + 1;
                        double msLeft = next < _lyrics.Count
                            ? (LyricCueTime(next) - _lyricOffset).TotalMilliseconds - _wordClock.Position
                            : double.PositiveInfinity;
                        // Track the moving text in both modes. Only plain rows
                        // need a fade-in, timed rows already have a glyph mask.
                        double progress = _lyricFollow.CueProgress;
                        // Let WPF warm the departing row behind the opaque base
                        // while it is still stationary. Removing the native surface
                        // at the cue must not uncover an empty previous WPF frame.
                        warmNext = progress >= 1 && fade >= .999f && msLeft > 80;
                        // For an early move through a long rest there is no light
                        // yet. Leave the waiting row in its existing blur until
                        // it has focused, and finish the transfer before onset.
                        var current = _lyrics[_activeLyricIndex];
                        double untilVoice = (current.VocalStart?.TotalMilliseconds ?? 0) - text.HighlightPosition;
                        if (current.Words.Count > 0 && untilVoice > 0 && current.VocalStart is { } first &&
                            (first + _lyricOffset - LyricCueTime(_activeLyricIndex)).TotalMilliseconds >=
                                current.FocusDelayMs + current.FocusDurationMs + 120)
                            standby = (float)Math.Clamp((untilVoice - 40) / 80, 0, 1);
                        else if (progress >= 1 && fade >= .999f)
                            standby = (float)Math.Clamp((250 - msLeft) / 100, 0, 1);
                        else if (progress < 1 && text.FocusProgress == 0)
                            standby = _lyricFollow.IncomingStandby;
                        baseOpacity = fade * rowLight * (float)ImmersiveRightLyricsColumn.Opacity;
                        rowLight *= current.Words.Count == 0
                            ? HdrHighlights.LineLight(msLeft, text.LineLevel)
                            : HdrHighlights.TimedLight(text.HighlightPosition, current.VocalEnd);
                        active = text;
                    }
                }
            }
            // The glyphs and their light share one HWND-local transform and
            // opacity. Native movement of that HWND needs no screen offset.
            _hdrRenderer.Render(BigCoverContainer, artReady ? BigCoverImage.Source : null,
                BigCoverClip.RadiusX, active, fade * rowLight * (float)ImmersiveRightLyricsColumn.Opacity, fade, baseOpacity, standby);
            if (warmNext)
            {
                try { _hdrRenderer.WarmNext(_wordClock.Next, ((RenderingEventArgs)args).RenderingTime); }
                catch (Exception error)
                {
                    _hdrRenderer.PrepareNext(null);
                    DiagnosticLogger.Warn("HDR", $"Skipping next mask: {error.GetType().Name}");
                }
            }
        }
        catch (Exception error) { FailHdr(error); }
    }
}
