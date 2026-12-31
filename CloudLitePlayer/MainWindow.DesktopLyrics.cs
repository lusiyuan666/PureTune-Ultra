using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private List<LyricLine>? _desktopSource;
    private List<LyricLine> _desktopLines = [];
    private int _desktopSweepMode = -1;
    private Color? _desktopAlbumColor;
    private bool _desktopAlbumTheme;

    // Reuse the provider list for static cues. The desktop renderer ignores its word timings.
    private const int DesktopStaticCues = 3;
    private int DesktopSweepMode => _settings.DesktopLyrics.Layout == "Game" ? DesktopStaticCues : _settings.DesktopLyrics.Sweep switch
    {
        "Follow" => EffectiveSweepMode,
        "Smart" => 0,
        "Line" => 2,
        _ => 1
    };

    private void DesktopLyricsWindow_Closed(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _desktopLyricsWindow)) return;
        // Alt+F4 and the system close command bypass our HideRequested button.
        // A closed WPF window cannot be shown again, even with the same song.
        _desktopLyricsWindow = null;
        _desktopSource = null;
        _desktopLines = [];
        _desktopSweepMode = _desktopLyricIndex = -1;
        if (!_isReallyExiting && !Dispatcher.HasShutdownStarted && IsDesktopLyricsEnabled)
            SetDesktopLyricsEnabled(false, showToast: false);
    }

    private void RestoreDesktopLyrics()
    {
        if (_isReallyExiting) return;
        // An explicit request from the tray may be the first interaction
        // after background sign-in. Do not open or activate the main HWND.
        _isSilentStartup = false;
        _desktopRevealUntil = Environment.TickCount64 + 20_000;
        SetDesktopLocked(false);
        _settings.DesktopLyricsClickThrough = false;
        _desktopLyricsWindow?.SetClickThrough(false);
        SetDesktopLyricsEnabled(true, showToast: false);
        _desktopLyricsWindow?.EnsureOnScreen();
        if (_desktopLyricsWindow is { IsVisible: true, Topmost: false } window)
        {
            // Raise an unpinned window once, without changing its pin or taking focus.
            const uint keepBoundsAndFocus = 0x0001 | 0x0002 | 0x0010;
            SetWindowPos(new WindowInteropHelper(window).Handle, IntPtr.Zero, 0, 0, 0, 0, keepBoundsAndFocus);
        }
    }

    private DispatcherTimer? _desktopSettingsSave;

    private void ScheduleDesktopSettingsSave()
    {
        if (_isReallyExiting) return; // MainWindow saves the entire model synchronously on exit.
        if (_desktopSettingsSave == null)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Background)
                { Interval = TimeSpan.FromMilliseconds(250) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                AppSettingsService.SaveAsync(_settings);
            };
            _desktopSettingsSave = timer;
        }
        _desktopSettingsSave.Stop();
        _desktopSettingsSave.Start();
    }

    private void DesktopLyricsOptionsChanged()
    {
        UpdateDesktopLyricsToggleVisual();
        if (!_applyingDesktopEditor && DesktopEditorHost.Content is DesktopLyricsEditor editor)
            LoadDesktopEditor(editor.Section);
        var options = _settings.DesktopLyrics;
        if (_settings.HideLyricsInGames != options.HideOnGame)
        {
            _settings.HideLyricsInGames = options.HideOnGame;
            ShowGameLyricsBox.IsChecked = !options.HideOnGame;
        }
        if (_settings.HideLyricsInFullscreen != options.HideOnFullscreen)
        {
            _settings.HideLyricsInFullscreen = options.HideOnFullscreen;
            ShowFullLyricsBox.IsChecked = !options.HideOnFullscreen;
        }
        ScheduleDesktopSettingsSave();
        CheckDesktopVisibility();
        if (_desktopAlbumTheme != (options.Theme == "Album"))
            _ = RefreshDesktopAlbumColorAsync();
        if (_desktopSweepMode != DesktopSweepMode)
            SyncDesktopLyricsContent(reloadList: true);
    }

    private bool DesktopWantsAlbumColor => (DesktopLyricsActive || _desktopWaitingForLyrics) &&
        _settings.DesktopLyrics.Theme == "Album";

    private async Task RefreshDesktopAlbumColorAsync()
    {
        // A song may have started in the tray while the clear theme was active.
        // Reuse its local cover only on enabling album colors or showing the window.
        _desktopAlbumTheme = _settings.DesktopLyrics.Theme == "Album";
        if (!_desktopAlbumTheme || !_artworkDeferred || _desktopAlbumColor.HasValue ||
            _desktopLyricsWindow is not { IsVisible: true } window) return;
        var track = _lyricsTarget ?? _pendingResumeTrack ?? _player.CurrentTrack;
        var url = track?.CoverUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        int generation = _artworkGeneration;

        bool Current() => !_isReallyExiting && generation == _artworkGeneration && _artworkDeferred &&
            !_desktopAlbumColor.HasValue && DesktopWantsAlbumColor && window.IsVisible &&
            _desktopLyricsWindow == window && track == (_lyricsTarget ?? _pendingResumeTrack ?? _player.CurrentTrack) &&
            track?.CoverUrl == url;
        try
        {
            var image = await _imageCache.ReadOfflinePreviewAsync(url, CancellationToken.None, includeFull: true);
            if (image == null || !Current()) return;
            var color = await Task.Run(() => ColorExtractor.SampleAlbumInk(image));
            if (color.HasValue && Current()) SetDesktopAlbumColor(color);
        }
        catch (ObjectDisposedException) when (_isReallyExiting) { }
    }

    private void SetDesktopAlbumColor(Color? color)
    {
        if (_desktopAlbumColor == color) return;
        _desktopAlbumColor = color;
        if (_desktopLyricsWindow?.IsVisible == true) _desktopLyricsWindow.SetAlbumColor(color);
    }

    private void ClearDesktopLyricsList(TrackItem? track)
    {
        _desktopLyricIndex = -1;
        if (_desktopLyricsWindow is not { } window) return;
        _desktopSource = null;
        _desktopLines = [];
        window.SetMainSweepMode(EffectiveSweepMode);
        window.SetLyricsList(_desktopLines, track);
        window.SyncPosition(TimeSpan.Zero, false);
    }

    private void ResetDesktopLyricsTrack(TrackItem? track)
    {
        SetDesktopAlbumColor(null);
        // The player queue may still point to the previous song here.
        ClearDesktopLyricsList(track);
        if (IsDesktopLyricsEnabled) CheckDesktopVisibility();
    }

    private void SyncDesktopLyricsContent(bool reloadList)
    {
        if (_desktopLyricsWindow is not { } window || !DesktopLyricsActive) return;
        var track = _lyricsTarget ?? _pendingResumeTrack ?? _player.CurrentTrack;
        int mode = DesktopSweepMode;
        window.SetMainSweepMode(EffectiveSweepMode);
        // Always start from provider data, never a prior estimate. Reuse the
        // main list for matching modes; no request or extra work per tick.
        var source = _rawSweep.Count > 0 ? _rawSweep : _lyrics;
        if (reloadList && (_desktopSweepMode != mode || !ReferenceEquals(source, _desktopSource)))
        {
            _desktopSource = source;
            _desktopSweepMode = mode;
            _desktopLines = mode == DesktopStaticCues ? source : mode == EffectiveSweepMode ? _lyrics :
                BuildSweep(source, track?.DurationMs ?? 0, mode);
            window.SetLyricsList(_desktopLines, track);
            _desktopLyricIndex = -1;
        }
        UpdateDesktopLyricPosition(LyricPlaybackPosition, discontinuity: true);
    }

    private void UpdateDesktopLyricPosition(TimeSpan pos, bool discontinuity = false)
    {
        if (_desktopLyricsWindow is not { } window || !DesktopLyricsActive) return;
        int index = FindActiveLyric(pos, _desktopLines);
        if (index != _desktopLyricIndex)
        {
            _desktopLyricIndex = index;
            window.UpdateActiveLine(index, index < 0 ? null : _desktopLines[index]);
        }
        window.SyncPosition(pos - _lyricOffset,
            _player.IsPlaying && !_player.IsWaitingForSeek && _pendingResumeTrack == null, discontinuity);
    }
}
