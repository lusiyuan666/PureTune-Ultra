using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using CloudLitePlayer.Helpers;
using Part = CloudLitePlayer.Helpers.HdrChrome.Part;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private HdrChrome? _hdrChrome;
    private FrameworkElement? _chromeHoverHost;
    private Visual? _chromeHoverSource;
    private ButtonBase? _chromeHoverButton;
    private const int ChromeSettleMs = 680;
    private long _hdrChromeIdleAt;
    private bool HdrGlassEnabled => _settings.HdrGlassBoost > 0 && NormalizedGlassIntensity != "Off";

    // Keep the DComp scene and its last frame, not a permanent WPF render loop.
    private void StartHdrFrames()
    {
        _hdrChromeIdleAt = Environment.TickCount64 + ChromeSettleMs;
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

    private void WakeHdrChrome()
    {
        if (_hdrRenderer == null || _isLyricsViewOpen || !HdrGlassEnabled || !HdrWanted) return;
        StartHdrFrames();
    }

    private void SyncHdrGlass()
    {
        if (!HdrWanted || SettingsOverlay.IsVisible) return;
        if (HdrGlassEnabled)
        {
            EnsureHdrScene();
            WakeHdrChrome();
            return;
        }
        if (_hdrRenderer == null) return;
        try
        {
            DisposeHdrChrome();
            _hdrRenderer.Scene.Commit();
            if (!_isLyricsViewOpen && !ImmersiveLyricsLayer.IsVisible) PauseHdrFrames();
            UpdateHdrCompareButton();
        }
        catch (Exception error) { FailHdr(error); }
    }

    private void WireHdrChromeActivity()
    {
        PreviewMouseMove += (_, _) => WakeHdrChrome();
        PreviewMouseDown += (_, _) => WakeHdrChrome();
        PreviewMouseUp += (_, _) => WakeHdrChrome();
        MouseLeave += (_, _) => WakeHdrChrome();
        PreviewKeyDown += (_, _) => WakeHdrChrome();
        Activated += (_, _) => WakeHdrChrome();
        Deactivated += (_, _) => WakeHdrChrome();
        SizeChanged += (_, _) => WakeHdrChrome();
        LocationChanged += (_, _) => WakeHdrChrome();

        // Same-HWND flyouts can appear without user input. Re-evaluate both
        // occlusion and geometry even when the client was completely idle.
        foreach (var view in new FrameworkElement[] {
            LoginOverlay, WhatsNewOverlay, ArtistBioOverlay, RoamPrompt, QueueOverlay, QualityCard,
            FreeListenCard, CacheActivity, SongTransferStrip, BatchFloat, MiniAddCard, VolumeCard,
            CacheInviteCard, ToastBanner, DragCard, SearchBarBorder, SidebarContainer, TopRightControlsBorder,
            MainShellGrid, HeroActionRow, TrackHeaderPanel, PlayAllBtn, TopPlayerBarHost, NormalPlayerControls,
            PlayPauseBtn, PlayBufferRing })
        {
            view.IsVisibleChanged += (_, _) => WakeHdrChrome();
            view.SizeChanged += (_, _) => WakeHdrChrome();
        }
        PlayPauseBtn.IsEnabledChanged += (_, _) => WakeHdrChrome();
        PlayAllBtn.IsEnabledChanged += (_, _) => WakeHdrChrome();
    }

    private void UpdateHdrChrome(HdrHighlights renderer, bool lyrics, double opacity)
    {
        if (opacity <= .001)
        {
            _hdrChrome?.EndFrame();
            return;
        }

        var chrome = _hdrChrome ??= new HdrChrome(renderer.Scene, HdrHighlights.LyricExtra(_hdrDisplay, 100));
        bool pointer = IsActive && IsMouseOver;
        chrome.BeginFrame(pointer ? Mouse.GetPosition(this) : null, VisualTreeHelper.GetDpi(this),
            opacity * Math.Clamp(_settings.HdrGlassBoost, 0, 100) / 100);

        // Only fixed, non-scrolling chrome is eligible for extra light. WPF's
        // clips and same-HWND overlays do not automatically clip DComp visuals.
        var viewport = new Rect(RenderSize);
        var toast = Bounds(ToastBanner);
        var drag = Bounds(DragCard);
        Rect Bounds(FrameworkElement view) => view.IsVisible && view.Opacity > 0
            ? view.TransformToAncestor(this).TransformBounds(new Rect(view.RenderSize)) : Rect.Empty;

        void Rim(Part part, FrameworkElement view, double radius, double fade, double idle)
        {
            if (fade <= .001 || !view.IsEnabled) return;
            Rect box = Bounds(view);
            if (box.Width < 18 || box.Height < 16 || !viewport.Contains(box) ||
                toast.IntersectsWith(box) || drag.IntersectsWith(box) || HdrOccluded(view)) return;
            bool hover = pointer && view.IsMouseOver;
            chrome.Place(part, box, radius * box.Width / view.ActualWidth, fade * view.Opacity,
                hover, hover && view is ButtonBase { IsPressed: true }, idle);
            if (part == Part.Player)
                chrome.Place(Part.Return, box, radius, fade * view.Opacity * .39, hover, false, .33);
        }

        if (lyrics)
        {
            // The toolbar and transport have independent idle animations.
            double top = ImmersiveTopBar.Opacity;
            double controls = ImmersiveControlsPanel.Opacity * ImmersiveTransportPanel.Opacity;
            Rim(Part.Window, LyricsWindowButtons, 15, top, .36);
            Rim(Part.Timing, LyricTimingButton, 8, top, .29);
            Rim(Part.Match, LyricsMatchBtn, 8, top, .23);
            Rim(Part.Sweep, SweepButton, 8, top, .26);
            Rim(Part.Desktop, DesktopLyricsToggleBtn, 8, top, .32);
            Rim(Part.Lock, DesktopLyricsLockBtn, 8, top, .24);
            if (!BigPlayBufferRing.IsVisible)
                Rim(Part.Play, BigPlayPauseBtn, 0, controls, _player.IsPlaying ? .46 : .34);
            if (HoveredTransportButton(pointer, ImmersiveTransportPanel) is { } button)
                Rim(Part.Hover, button, 8, controls, 0);
        }
        else
        {
            double player = TopPlayerBarHost.Opacity;
            double controls = player * TopPlayerBarBorder.Opacity * NormalPlayerControls.Opacity;
            Rim(Part.Player, TopPlayerBarBorder, 28, player, .5);
            Rim(Part.Window, TopRightControlsBorder, 16, 1, .37);
            if (!_isSidebarAnimating && SidebarContainer.ActualWidth >= SearchBarBorder.ActualWidth)
                Rim(Part.Search, SearchBarBorder, 17, SidebarContainer.Opacity, .32);
            Rim(Part.PlayAll, PlayAllBtn, 16, MainContentContainer.Opacity * HeroActionRow.Opacity, .31);
            if (!PlayBufferRing.IsVisible)
                Rim(Part.Play, PlayPauseBtn, 0, controls, _player.IsPlaying ? .46 : .34);
            if (HoveredTransportButton(pointer, NormalPlayerControls) is { } button)
                Rim(Part.Hover, button, 8, controls, 0);
        }
        chrome.EndFrame();
    }

    // Only walk the short path from a new hit to the transport, never the
    // window tree. A popup or another HWND must not contribute a target.
    private ButtonBase? HoveredTransportButton(bool pointer, FrameworkElement host)
    {
        var hit = pointer && host.IsMouseOver ? Mouse.DirectlyOver as Visual : null;
        if (hit != _chromeHoverSource || host != _chromeHoverHost)
        {
            _chromeHoverSource = hit;
            // Keep the last button only while its glint fades out, never
            // across pages. A different button takes over immediately.
            if (host != _chromeHoverHost) _chromeHoverButton = null;
            _chromeHoverHost = host;
            if (hit != null && host.IsAncestorOf(hit))
            {
                for (Visual? p = hit; p != null && p != host; p = VisualTreeHelper.GetParent(p) as Visual)
                {
                    if (p is not ButtonBase button) continue;
                    if (button != PlayPauseBtn && button != BigPlayPauseBtn) _chromeHoverButton = button;
                    break;
                }
            }
        }
        if ((!pointer || _chromeHoverButton is { IsMouseOver: false }) && _hdrChrome?.HoverVisible != true)
            _chromeHoverButton = null;
        return _chromeHoverButton;
    }

    private void DisposeHdrChrome()
    {
        _chromeHoverHost = null;
        _chromeHoverSource = null;
        _chromeHoverButton = null;
        _hdrChrome?.Dispose();
        _hdrChrome = null;
    }
}
