using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using QRCoder;

namespace CloudLitePlayer.Bridge;

public sealed partial class PureTuneBridge
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly MainWindow _window;
    private readonly AppSettings _settings;
    private readonly AudioPlayerService _player = new();
    private readonly NeteaseApiClient _netease = new();
    private readonly QQMusicApiClient _qq = new();
    private readonly LocalMusicService _local = new();
    private readonly Dispatcher _dispatcher;

    private CoreWebView2? _webView;
    private SmtcService? _smtc;
    private TrayIconService? _trayIcon;
    private DesktopLyricsWindow? _desktopLyrics;
    private GlobalHotkeyService? _hotkeys;
    private TaskbarPreviewService? _taskbarPreview;
    private DispatcherTimer? _deviceDebounce;
    private DispatcherTimer? _sleepTimer;
    private DispatcherTimer? _spectrumTimer;
    private readonly float[] _fftBuf = new float[128];
    private readonly double[] _waveBins = new double[28];
    private static readonly (int Start, double Gain)[] SpectrumBands = Enumerable.Range(0, 28).Select(b =>
    {
        double distance = Math.Abs(b / 27.0 * 2.0 - 1.0);
        return ((int)(1 + Math.Pow(distance, 1.45) * 44), 2.6 + distance * 1.5);
    }).ToArray();
    private BitmapImage? _currentCoverImage;
    private bool _lyricsOverlayOpen;
    private bool _hasLoadedAudio;
    private int _sleepChoice;
    private DateTime? _sleepDeadlineUtc;
    private long _pendingResumeTrackId;
    private double _pendingResumeSec;
    private TrackItem? _activeScrobbleTrack;
    private DateTime _activeScrobbleStartUtc;
    private long _lastScrobbleReportedId;
    private DateTime _lastScrobbleReportedUtc;

    private MusicSource _activeSource = MusicSource.Netease;
    private UserProfile _neteaseProfile = new();
    private List<PlaylistItem> _neteasePlaylists = [];
    private List<PlaylistItem> _qqPlaylists = [];
    private List<AlbumItem> _collectedAlbums = [];
    private HashSet<long> _neteaseLikedIds = [];
    private HashSet<string> _qqLikedKeys = new(StringComparer.OrdinalIgnoreCase);

    private List<LyricLine> _currentLyrics = [];
    private TimeSpan[] _lyricCues = [];
    private int _activeLyricIndex = -1;
    private long _playRequestSeq;
    private bool _isLoadingTrack;
    private long _clientPlayId;
    private PlayMode _globalPlayMode;
    private readonly DispatcherTimer _modeSaveTimer = new();
    private long _modeChangedAt;
    private IReadOnlyList<TrackItem>? _heartbeatQueue;
    private List<TrackItem>? _preHeartbeatQueue;
    private long _preHeartbeatLikedId;
    private string _preHeartbeatQueueSource = string.Empty;
    private string _currentQueueSource = string.Empty;
    private MusicSource _heartbeatSource;
    private readonly LibraryCache<(List<TrackItem> Tracks, DateTime FetchedUtc)> _playlistTrackCache = new(6, 6000, item => item.Tracks.Count);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _playlistRefreshing = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<MusicSource, (List<TrackItem> Tracks, DateTime FetchedUtc)> _dailyTrackCache = new();
    private readonly LibraryCache<(string Name, string ArtistName, string CoverUrl, List<TrackItem> Tracks, DateTime FetchedUtc)> _albumCache = new(60, 2500, item => item.Tracks.Count);
    private readonly LibraryCache<(long Id, string ExtId, string Name, string AvatarUrl, string BriefDesc, bool IsFollowed, List<TrackItem> Tracks, List<AlbumItem> Albums, DateTime FetchedUtc)> _artistCache = new(60, 4000, item => item.Tracks.Count + item.Albums.Count);
    private static readonly TimeSpan PlaylistCacheTtl = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan DailyCacheTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan DetailCacheTtl = TimeSpan.FromMinutes(10);
    private long _heartbeatRequest, _qualityRequest;
    private (string Key, AudioQuality Value)? _actualQuality;
    private (string Key, AudioQuality Target, AudioQuality? Actual)? _nextQuality;
    private bool _qqProfileReady;
    private long _sidecarVersion;
    private string? _sidecarKey;
    private bool _sidecarDeferredWhileHidden;
    private bool _lyricsDirtyWhileHidden;
    private long _lastPositionPushTick;
    private long _lastSmtcTimelineTick;
    private bool IsUiActivelyVisible => !_disposed && _window.IsVisible && _window.WindowState != WindowState.Minimized;
    private static readonly System.Net.Http.HttpClient CoverHttp = new() { Timeout = TimeSpan.FromSeconds(5) };

    private void PushPosition(TimeSpan pos, TimeSpan dur, bool immediate = false)
    {
        if (!IsUiActivelyVisible) return;
        long now = Environment.TickCount64;
        if (!immediate && now - _lastPositionPushTick < (_lyricsOverlayOpen ? 250 : 200)) return;
        _lastPositionPushTick = now;
        PostEvent("player.position", new
        {
            positionMs = (long)pos.TotalMilliseconds,
            durationMs = (long)dur.TotalMilliseconds,
            activeLyricIndex = _activeLyricIndex
        });
    }
    private (long StartMs, long EndMs)? _currentChorus;
    private string _currentEditorialColor = "#242429";
    private string _currentDeepBaseColor = "#101018";
    private string _currentPrimaryColor = "#2A2444";
    private string _currentSecondaryColor = "#1D2842";
    private string _currentAccentColor = "#FA2D48";
    private string _lastSavedTrackKey = string.Empty;
    private bool _disposed;

    public PureTuneBridge(MainWindow window)
    {
        _window = window;
        _dispatcher = window.Dispatcher;
        _settings = AppSettingsService.Load();
        RefreshVisualBudget();

        // 若用户未手动锁死流光氛围，保持默认「纯净主色」与 v1.3.1 / 私享版一致
        if (!_settings.LyricsBgStyleUserCustomized &&
            string.Equals(_settings.LyricsBackgroundStyle, "CinematicCover", StringComparison.OrdinalIgnoreCase))
        {
            _settings.LyricsBackgroundStyle = "EditorialTone";
            AppSettingsService.SaveAsync(_settings);
        }

        _activeSource = string.Equals(_settings.LastMusicSource, "QQ", StringComparison.OrdinalIgnoreCase)
            ? MusicSource.QQ
            : MusicSource.Netease;

        // 恢复音频引擎参数
        _player.Volume = Math.Clamp(_settings.Volume, 0.0, 1.0);
        _player.IsMuted = _settings.IsMuted;
        var saved = (PlayMode)_settings.LastPlayMode;
        _globalPlayMode = saved is PlayMode.SingleLoop or PlayMode.Shuffle ? saved : PlayMode.Sequential;
        _settings.LastPlayMode = (int)_globalPlayMode;
        _player.Mode = _globalPlayMode;
        _modeSaveTimer.Tick += (_, _) => CommitSettledMode();
        _player.Quality = _activeSource == MusicSource.QQ ? _settings.QQQuality : _settings.Quality;
        _player.PauseFadeMs = Math.Clamp(_settings.PauseFadeMs, 0, 2000);
        _player.SetPreferredOutputDevice(_settings.PreferredAudioDeviceName);
        _player.SetExclusiveModePreference(_settings.AudioExclusiveMode);
        _player.ConfigureEqualizer(_settings.EqEnabled, _settings.EqBands);
        var spatialMode = Enum.TryParse<SpatialAudioMode>(_settings.SpatialAudioMode, true, out var sm)
            ? sm
            : SpatialAudioMode.Off;
        _player.ConfigureSpatialAndLoudness(spatialMode, _settings.SpatialOrbitSpeed, _settings.SpatialDepth, _settings.LoudnessNormEnabled, _settings.SpatialClarity);

        WirePlayerEvents();
    }

    public bool IsPlaying => _isLoadingTrack || _player.IsPlaying;
    public TrackItem? CurrentTrack => _player.CurrentTrack;
    public BitmapImage? CurrentCoverImage => _currentCoverImage;
    public bool IsSpatialEnabled => _player.GetAudioEngineStatus().SpatialMode != SpatialAudioMode.Off;
    public string ThemePreset => _settings.ThemePreset ?? "Obsidian";
    public bool IsDarkTheme => IsDarkPreset(_settings.ThemePreset);
    public int SleepChoice => _sleepChoice;
    public bool DesktopLyricsClickThrough => _settings.DesktopLyricsClickThrough;
    public bool DesktopLyricsTopmost => _settings.DesktopLyricsTopmost;
    public bool DesktopLyricsImmersiveFade => _settings.DesktopLyricsImmersiveFade;
    public bool DesktopLyricsOnMinimize => _settings.DesktopLyricsOnMinimize == true;
    public bool TaskbarCoverPreview => _settings.TaskbarCoverPreview;

    internal void AttachNativeServices(SmtcService? smtc, TrayIconService? trayIcon, DesktopLyricsWindow? desktopLyrics, GlobalHotkeyService? hotkeys = null, TaskbarPreviewService? taskbarPreview = null)
    {
        _smtc = smtc;
        _trayIcon = trayIcon;
        _desktopLyrics = desktopLyrics;
        _hotkeys = hotkeys;
        _taskbarPreview = taskbarPreview;
        _hotkeys?.ApplySettings(_settings);
    }

    public void ApplyDesktopLyricsSavedConfig(DesktopLyricsWindow win)
    {
        win.ApplySavedConfig(
            _settings.DesktopLyricsStyle,
            _settings.DesktopLyricsFontSize,
            _settings.DesktopLyricsImmersiveFontSize,
            _settings.DesktopLyricsOpacity,
            _settings.DesktopLyricsWidth,
            _settings.DesktopLyricsHeight,
            _settings.DesktopLyricsImmersiveWidth,
            _settings.DesktopLyricsImmersiveHeight,
            _settings.DesktopLyricsLeft,
            _settings.DesktopLyricsTop,
            _settings.ShowLyricsTranslation,
            _settings.DesktopLyricsClickThrough, _settings.DesktopLyricsGameMode);
        win.SetTopmost(_settings.DesktopLyricsTopmost);
        win.SetImmersiveFade(_settings.DesktopLyricsImmersiveFade);
        win.SetWordByWordEnabled(false); // A single painter owns the desktop word effects.
        win.SetRomajiState(_settings.ShowLyricsRomaji, _currentLyrics.Any(l => l.HasRomaji));
    }

    public void SaveDesktopLyricsConfig(DesktopLyricsWindow.DesktopLyricsConfig cfg)
    {
        if (!_settings.DesktopLyricsGameMode) _settings.DesktopLyricsStyle = cfg.Style;
        _settings.DesktopLyricsFontSize = cfg.ClassicFontSize;
        _settings.DesktopLyricsImmersiveFontSize = cfg.ImmersiveFontSize;
        _settings.DesktopLyricsOpacity = cfg.Opacity;
        _settings.DesktopLyricsWidth = cfg.ClassicWidth;
        _settings.DesktopLyricsHeight = cfg.ClassicHeight;
        _settings.DesktopLyricsImmersiveWidth = cfg.ImmersiveWidth;
        _settings.DesktopLyricsImmersiveHeight = cfg.ImmersiveHeight;
        _settings.DesktopLyricsLeft = cfg.Left;
        _settings.DesktopLyricsTop = cfg.Top;
        AppSettingsService.SaveAsync(_settings);
    }

    public void ToggleDesktopLyricsTranslationFromWindow()
    {
        _settings.ShowLyricsTranslation = !_settings.ShowLyricsTranslation;
        _desktopLyrics?.SetTranslationState(_settings.ShowLyricsTranslation, _currentLyrics.Any(l => l.HasTranslation));
        AppSettingsService.SaveAsync(_settings);
        PostEvent("settings.updated", BuildSettingsDto());
    }

    public void ToggleDesktopLyricsRomajiFromWindow()
    {
        _settings.ShowLyricsRomaji = !_settings.ShowLyricsRomaji;
        _desktopLyrics?.SetRomajiState(_settings.ShowLyricsRomaji, _currentLyrics.Any(l => l.HasRomaji));
        AppSettingsService.SaveAsync(_settings);
        PostEvent("settings.updated", BuildSettingsDto());
    }

    public void ToggleDesktopLyricsClickThroughFromWindow()
    {
        _settings.DesktopLyricsClickThrough = !_settings.DesktopLyricsClickThrough;
        _desktopLyrics?.SetClickThrough(_settings.DesktopLyricsClickThrough);
        AppSettingsService.SaveAsync(_settings);
        PostEvent("settings.updated", BuildSettingsDto());
    }

    public void ToggleDesktopLyricsTopmostFromWindow()
    {
        _settings.DesktopLyricsTopmost = !_settings.DesktopLyricsTopmost;
        _desktopLyrics?.SetTopmost(_settings.DesktopLyricsTopmost);
        AppSettingsService.SaveAsync(_settings);
        PostEvent("settings.updated", BuildSettingsDto());
    }

    public void ToggleDesktopLyricsImmersiveFadeFromWindow()
    {
        _settings.DesktopLyricsImmersiveFade = !_settings.DesktopLyricsImmersiveFade;
        _desktopLyrics?.SetImmersiveFade(_settings.DesktopLyricsImmersiveFade);
        AppSettingsService.SaveAsync(_settings);
        PostEvent("settings.updated", BuildSettingsDto());
    }

    public void HandleGlobalHotkey(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.PlayPause: TogglePlayPause(); break;
            case HotkeyAction.NextTrack: PlayNextFromHost(); break;
            case HotkeyAction.PrevTrack: PlayPrevFromHost(); break;
            case HotkeyAction.VolumeUp: SetVolume(_player.Volume + 0.02); break;
            case HotkeyAction.VolumeDown: SetVolume(_player.Volume - 0.02); break;
        }
    }

    public object SetSleepChoice(int choice)
    {
        _sleepChoice = Math.Clamp(choice, 0, 4);
        _sleepTimer?.Stop();
        _sleepDeadlineUtc = null;
        _player.PauseAtEndOf(null);

        if (_sleepChoice is 1 or 2 or 3)
        {
            int mins = _sleepChoice == 1 ? 15 : _sleepChoice == 2 ? 30 : 60;
            _sleepDeadlineUtc = DateTime.UtcNow.AddMinutes(mins);
            _sleepTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _sleepTimer.Tick -= OnSleepTick;
            _sleepTimer.Tick += OnSleepTick;
            _sleepTimer.Start();
            PushToast($"睡眠定时已开启：{mins} 分钟后暂停播放", "info");
        }
        else if (_sleepChoice == 4)
        {
            if (_player.CurrentTrack != null)
                _player.PauseAtEndOf(_player.CurrentTrack);
            PushToast("将在当前歌曲播完后暂停播放", "info");
        }
        else
        {
            PushToast("已关闭睡眠定时", "info");
        }
        return BuildSystemInfoDto();
    }

    private void OnSleepTick(object? sender, EventArgs e)
    {
        if (_sleepDeadlineUtc == null)
        {
            _sleepTimer?.Stop();
            return;
        }
        if (DateTime.UtcNow >= _sleepDeadlineUtc.Value)
        {
            _sleepTimer?.Stop();
            _sleepDeadlineUtc = null;
            _sleepChoice = 0;
            if (_player.IsPlaying) _player.TogglePlayPause();
            PushToast("睡眠定时已到达，已自动暂停播放", "info");
        }
    }

    public void AttachDesktopLyrics(DesktopLyricsWindow win)
    {
        _desktopLyrics = win;
        win.SetPlayState(_player.IsPlaying);
        if (_currentLyrics.Count > 0)
            win.SetLyricsList(_currentLyrics, _player.CurrentTrack);
        else
            win.SetTrackFallback(_player.CurrentTrack, false, false);
        SyncForegroundLyricsCadence();
    }

    private void SyncLyricsSurfaceBackdrop()
    {
        string? hex = _lyricsOverlayOpen
            ? (string.Equals(_settings.LyricsBackgroundStyle, "CinematicCover", StringComparison.OrdinalIgnoreCase)
                ? _currentDeepBaseColor
                : _currentEditorialColor)
            : null;
        _window.SetSurfaceOverrideHex(hex);
    }

    private void SyncForegroundLyricsCadence()
    {
        _player.SetForegroundLyricsActive(_lyricsOverlayOpen || _desktopLyrics is { IsVisible: true });
    }

    public void AttachWebView(CoreWebView2 core)
    {
        _webView = core;
        _window.UpdateThemeSurface(IsDarkTheme);
    }

    private (string Key, string Name, string Artists, string Album)? _publishedTrack;

    private void UpdatePlaybackMetadata(TrackItem track)
    {
        var metadata = (MakeTrackKey(track), track.Name, track.Artists, track.Album);
        if (_publishedTrack == metadata) return;
        _publishedTrack = metadata;
        string title = $"{track.Name} - {track.Artists} | PureTune";
        if (_window.Title != title) _window.Title = title;
        _trayIcon?.UpdateTooltip($"{track.Name} - {track.Artists}");
        _smtc?.UpdateMetadata(track.Name, track.Artists, track.Album);
        _taskbarPreview?.SetTrack(track);
    }

    private void WirePlayerEvents()
    {
        _player.PlayStateChanged += playing =>
        {
            _smtc?.UpdatePlaybackState(playing);
            _desktopLyrics?.SetPlayState(playing);
            _taskbarPreview?.SetPlaying(playing);
            SyncSpectrumTimer();
            PushPlayerState();
        };

        _player.TrackFinished += (endedTrack, playedSecs) =>
        {
            ReportScrobbleIfEligible(endedTrack, playedSecs, "playend");
        };

        _player.PositionUpdated += (pos, dur) =>
        {
            ObserveTrial(pos, dur);
            UpdateActiveLyricLine(pos);
            bool boundary = pos == TimeSpan.Zero || pos == dur;
            PushPosition(pos, dur, boundary);
            long nowTick = Environment.TickCount64;
            if (boundary || nowTick - _lastSmtcTimelineTick >= 1000)
            {
                _lastSmtcTimelineTick = nowTick;
                _smtc?.UpdateTimeline(pos, dur);
            }
        };

        _player.TrackChanged += track =>
        {
            StartTrialObservation();
            CheckHeartbeatTrack(track);
            var effectivePos = _player.Position > TimeSpan.Zero
                ? _player.Position
                : (!_hasLoadedAudio && _pendingResumeTrackId == track.Id && _pendingResumeSec > 0
                    ? TimeSpan.FromSeconds(_pendingResumeSec)
                    : TimeSpan.Zero);
            _lastSmtcTimelineTick = 0;
            PushPosition(effectivePos, _player.Duration, immediate: true);
            FlushPreviousScrobble(track);
            SyncTrackLikedFlag(track);
            UpdatePlaybackMetadata(track);
            SaveLastTrackSnapshot(track);
            _ = LoadTrackSidecarsAsync(track);
            PushPlayerState();
        };

        _player.RequestPlayTrack += track =>
        {
            _ = PlayResolvedTrackAsync(track, manualQueue: null);
        };

        _player.GaplessTrackAdvanced += track =>
        {
            if (_nextQuality is { } next && next.Key == MakeTrackKey(track))
                RecordQuality(track, next.Target, next.Actual);
            _nextQuality = null;
            // TrackChanged already published the title, artwork and lyric request.
            PushPlayerState();
        };

        _player.RequestNextPrefetch += nextTrack =>
        {
            _ = PrefetchTrackAsync(nextTrack);
        };

        _player.AudioEngineStatusChanged += () => PushPlayerState();
        _player.ExclusiveFallbackNotice += msg => PushToast(msg, "warn");
        _player.PlaybackError += msg => PushToast(msg, "error");
        _player.StreamReconnectRequested += (track, resumePos) =>
        {
            _ = PlayResolvedTrackAsync(track, manualQueue: null, seekTo: resumePos);
        };

        _player.DefaultOutputDeviceChanged += () =>
        {
            if (_disposed || !string.IsNullOrWhiteSpace(_settings.PreferredAudioDeviceName)) return;
            _deviceDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
            _deviceDebounce.Tick -= OnDeviceDebounceTick;
            _deviceDebounce.Tick += OnDeviceDebounceTick;
            _deviceDebounce.Stop();
            _deviceDebounce.Start();
        };
    }

    private void OnDeviceDebounceTick(object? sender, EventArgs e)
    {
        _deviceDebounce?.Stop();
        if (_disposed || !string.IsNullOrWhiteSpace(_settings.PreferredAudioDeviceName)) return;
        _player.SwitchOutputDevice(-1, string.Empty);
        PushPlayerState();
    }

    public void TogglePlayPause()
    {
        if (_isLoadingTrack)
        {
            Interlocked.Increment(ref _playRequestSeq);
            _isLoadingTrack = _hasLoadedAudio = false;
            _player.StopImmediatelyForSwitch();
            return;
        }
        if (_player.CurrentTrack == null && _settings.LastTrack != null)
        {
            var restored = ToTrackFromSnapshot(_settings.LastTrack);
            var resumePos = _pendingResumeTrackId == restored.Id && _pendingResumeSec > 2.0
                ? TimeSpan.FromSeconds(_pendingResumeSec)
                : (TimeSpan?)null;
            _ = PlayResolvedTrackAsync(restored, [restored], seekTo: resumePos);
            return;
        }
        if (!_player.IsPlaying && _player.CurrentTrack is { } cur && !_hasLoadedAudio)
        {
            var resumePos = _pendingResumeTrackId == cur.Id && _pendingResumeSec > 2.0
                ? TimeSpan.FromSeconds(_pendingResumeSec)
                : (TimeSpan?)null;
            _ = PlayResolvedTrackAsync(cur, manualQueue: null, seekTo: resumePos);
            return;
        }
        _player.TogglePlayPause();
        if (_player.IsFadingOut) PushPlayerState();
    }

    public void PlayNextFromHost()
    {
        var next = _player.GetNextTrack(manual: true);
        if (next != null) _ = PlayResolvedTrackAsync(next, manualQueue: null);
    }

    public void PlayPrevFromHost()
    {
        var prev = _player.GetPreviousTrack();
        if (prev != null) _ = PlayResolvedTrackAsync(prev, manualQueue: null);
    }

    public void ToggleSpatialQuick()
    {
        var nextMode = IsSpatialEnabled ? SpatialAudioMode.Off : SpatialAudioMode.Wide3D;
        _settings.SpatialAudioMode = nextMode.ToString();
        _player.ConfigureSpatialAndLoudness(nextMode, _settings.SpatialOrbitSpeed, _settings.SpatialDepth, _settings.LoudnessNormEnabled, _settings.SpatialClarity);
        AppSettingsService.SaveAsync(_settings);
        PushPlayerState();
    }

    public void OnHiddenToTray()
    {
        _spectrumTimer?.Stop();
        _player.SetBackgroundMode(true, keepLyricTicks: _desktopLyrics is { IsVisible: true });
    }
    public void OnRestoredFromTray()
    {
        if (!IsUiActivelyVisible) return;
        SyncForegroundLyricsCadence();
        _player.SetBackgroundMode(false);
        SyncSpectrumTimer();
        PushPlayerState();
        PushWindowState(_window.WindowState == WindowState.Maximized, _window.IsFullscreen);
        if (_player.CurrentTrack is { } cur)
        {
            if (_sidecarDeferredWhileHidden)
            {
                _sidecarDeferredWhileHidden = false;
                _ = LoadTrackSidecarsAsync(cur);
            }
            else if (_lyricsDirtyWhileHidden)
            {
                _lyricsDirtyWhileHidden = false;
                PushLyricsPayload(cur);
            }
        }
    }

    public void OnDesktopLyricsShown()
    {
        SyncForegroundLyricsCadence();
        if (_activeLyricIndex >= 0 && _activeLyricIndex < _currentLyrics.Count)
            _desktopLyrics?.UpdateActiveLine(_activeLyricIndex, _currentLyrics[_activeLyricIndex]);
        PostEvent("settings.updated", BuildSettingsDto());
        if (_sidecarDeferredWhileHidden && _player.CurrentTrack is { } cur)
        {
            _sidecarDeferredWhileHidden = false;
            _ = LoadTrackSidecarsAsync(cur);
        }
    }
    public void OnWindowMinimized() => OnHiddenToTray();
    public void OnDesktopLyricsHidden() => PostEvent("settings.updated", BuildSettingsDto());

    public void PushWindowState(bool isMaximized, bool isFullscreen) =>
        PostEvent("window.state", new { isMaximized, isFullscreen });

    public void SaveAndDispose()
    {
        if (_disposed) return;
        CommitSettledMode();
        _modeSaveTimer.Stop();
        ++_heartbeatRequest;
        ++_playRequestSeq;
        _disposed = true;
        ConfigureSessionChecks();
        StopTrialTimer();
        _spectrumTimer?.Stop();
        try
        {
            if (_activeScrobbleTrack != null && _activeScrobbleTrack.Source == MusicSource.Netease && _activeScrobbleTrack.Id > 0)
            {
                int secs = (int)Math.Max(0, (DateTime.UtcNow - _activeScrobbleStartUtc).TotalSeconds);
                if (secs >= 30)
                {
                    int durSec = (int)Math.Max(0, _activeScrobbleTrack.DurationMs / 1000);
                    _ = Task.Run(() => _netease.ScrobbleTrackAsync(_activeScrobbleTrack.Id, _activeScrobbleTrack.Id, secs, "ui", durSec));
                }
            }
            _settings.Volume = _player.Volume;
            _settings.IsMuted = _player.IsMuted;
            _settings.LastPlayMode = (int)_globalPlayMode;
            _settings.LastMusicSource = _activeSource == MusicSource.QQ ? "QQ" : "Netease";
            if (_player.CurrentTrack != null)
            {
                _settings.LastTrack = SavedTrackSnapshot.FromTrack(_player.CurrentTrack);
                _settings.LastPositionSeconds = _player.Position.TotalSeconds;
                lock (_queueWriteGate)
                    AppSettingsService.SaveLastQueue(_activeSource.ToString(), _player.Queue, _player.CurrentTrack.Id, _player.LikedPlaylistId, _currentQueueSource, _player.CurrentTrack.Source);
            }
            AppSettingsService.Save(_settings);
        }
        catch { }
        try { _player.Dispose(); } catch { }
    }

    private void FlushPreviousScrobble(TrackItem nextTrack)
    {
        var prev = _activeScrobbleTrack;
        if (prev != null && !SameTrack(prev, nextTrack))
        {
            int elapsed = (int)Math.Max(0, (DateTime.UtcNow - _activeScrobbleStartUtc).TotalSeconds);
            ReportScrobbleIfEligible(prev, elapsed, "ui");
        }
        _activeScrobbleTrack = nextTrack;
        _activeScrobbleStartUtc = DateTime.UtcNow;
    }

    private void ReportScrobbleIfEligible(TrackItem track, int playedSeconds, string reason)
    {
        if (track.Source != MusicSource.Netease || track.Id <= 0 || playedSeconds < 25) return;
        var now = DateTime.UtcNow;
        if (_lastScrobbleReportedId == track.Id && (now - _lastScrobbleReportedUtc).TotalSeconds < 20) return;
        _lastScrobbleReportedId = track.Id;
        _lastScrobbleReportedUtc = now;
        int durSec = (int)Math.Max(0, track.DurationMs / 1000);
        _ = _netease.ScrobbleTrackAsync(track.Id, track.Id, playedSeconds, reason, durSec);
    }

    private VisualBudget _budget;
    private void RefreshVisualBudget()
    {
        _budget = VisualBudget.For(_settings.LyricsPerformance, AppSettingsService.GetMonitorRefreshRate());
    }

    private void SyncSpectrumTimer()
    {
        bool shouldRun = _lyricsOverlayOpen && _settings.EnableLyricsVisualizer && _player.IsPlaying && IsUiActivelyVisible;
        if (!shouldRun)
        {
            _spectrumTimer?.Stop();
            return;
        }
        if (_budget.RhythmHz <= 0) RefreshVisualBudget();
        _spectrumTimer ??= new DispatcherTimer(DispatcherPriority.Render);
        _spectrumTimer.Interval = TimeSpan.FromMilliseconds(1000d / _budget.RhythmHz);
        _spectrumTimer.Tick -= OnSpectrumTick;
        _spectrumTimer.Tick += OnSpectrumTick;
        if (!_spectrumTimer.IsEnabled) _spectrumTimer.Start();
    }

    private void OnSpectrumTick(object? sender, EventArgs e)
    {
        if (!_lyricsOverlayOpen || !_settings.EnableLyricsVisualizer || !_player.IsPlaying || !IsUiActivelyVisible)
        {
            _spectrumTimer?.Stop();
            return;
        }
        if (!_player.TryGetSpectrum(_fftBuf)) return;
        // Symmetric center-bass bin averaging matching v1.3.1 ocean wave visualizer
        for (int b = 0; b < 28; b++)
        {
            var (bin0, gain) = SpectrumBands[b];
            int bin1 = bin0 + 3;
            double sum = 0.0;
            for (int k = bin0; k <= bin1; k++)
                sum += _fftBuf[k];
            double mag = sum / (bin1 - bin0 + 1);
            double energy = Math.Sqrt(Math.Clamp(mag * gain, 0.0, 1.0));
            _waveBins[b] = _waveBins[b] * 0.58 + energy * 0.42;
        }
        PostEvent("player.spectrum", _waveBins);
    }

    // ─── WebView2 JSON-RPC Router ───────────────────────────────────────────

    public void HandleWebMessage(string json)
    {
        try
        {
            var node = JsonNode.Parse(json)?.AsObject();
            if (node == null) return;
            string? id = node["id"]?.GetValue<string>();
            string? method = node["method"]?.GetValue<string>();
            var p = node["params"]?.AsObject() ?? new JsonObject();
            if (string.IsNullOrEmpty(method)) return;

            _ = HandleRpcAsync(id, method, p);
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("Bridge", $"Malformed web message: {ex.Message}");
        }
    }

    private async Task HandleRpcAsync(string? id, string method, JsonObject p)
    {
        try
        {
            object? result = method switch
            {
                // Window chrome
                "window.drag" => DoOnUi(() => { _window.BeginNativeDrag(); return true; }),
                "window.minimize" => DoOnUi(() => { _window.MinimizeWindow(); return true; }),
                "window.toggleMaximize" => DoOnUi(() => { _window.ToggleMaximizeWindow(); return true; }),
                "window.close" => DoOnUi(() => { _window.HideToTray(); return true; }),
                "window.exit" => DoOnUi(() => { _window.ExitApplication(); return true; }),
                "window.setFullscreen" => DoOnUi(() => { _window.SetFullscreen(GetBool(p, "enable")); return true; }),

                // Bootstrap & Account
                "app.bootstrap" => await BootstrapAsync(),
                "account.switchSource" => await SwitchSourceAsync(GetStr(p, "source")),
                "account.startNeteaseQr" => await StartNeteaseQrAsync(),
                "account.pollNeteaseQr" => await PollNeteaseQrAsync(GetStr(p, "key")),
                "account.loginNeteaseCookie" => await LoginNeteaseCookieAsync(GetStr(p, "cookie")),
                "account.startQqQr" => await StartQqQrAsync(GetBool(p, "wechat")),
                "account.pollQqQr" => await PollQqQrAsync(GetBool(p, "wechat")),
                "account.loginQqCookie" => await LoginQqCookieAsync(GetStr(p, "cookie")),
                "trial.status" => await TrialRpcAsync(p),
                "account.logout" => await LogoutAsync(GetStr(p, "source")),

                // Discovery & Library
                "discover.load" => await LoadDiscoverAsync(),
            "discover.featured" => await LoadFeaturedAsync(GetStr(p, "source"), GetInt(p, "offset")),
                "daily.load" => await LoadDailyAsync(),
                "playlist.load" => await LoadPlaylistAsync(p),
                "playlist.addTrack" => await AddTrackToPlaylistAsync(p),
                "playlist.removeTrack" => await RemoveTrackFromPlaylistAsync(p),
                "album.load" => await LoadAlbumAsync(p),
                "album.collect" => await CollectAlbumAsync(p),
                "artist.load" => await LoadArtistAsync(p),
                "artist.follow" => await FollowArtistAsync(p),
                "cloud.load" => await LoadCloudDiskAsync(),
                "local.load" => LoadLocalTracks(),
                "local.addFolder" => AddLocalFolder(),
                "local.removeTrack" => RemoveLocalTrack(GetStr(p, "path")),
                "local.openLocation" => OpenLocalFileLocation(GetStr(p, "path")),
                "lyrics.edit" => await EditLyricsAsync(p),
                "search.run" => await RunSearchAsync(GetStr(p, "keyword"), GetStr(p, "source")),
                "search.suggest" => await GetSearchSuggestAsync(GetStr(p, "keyword")),
                "stats.load" => await LoadStatsAsync(),
                "roam.start" => await StartRoamAsync(),

                // Playback
                "player.playTrack" => await PlayTrackRpcAsync(p),
                "player.togglePlay" => DoOnUi(() => { TogglePlayPause(); return true; }),
                "player.next" => DoOnUi(() => { PlayNextFromHost(); return true; }),
                "player.prev" => DoOnUi(() => { PlayPrevFromHost(); return true; }),
                "player.seek" => DoOnUi(() => { _lastPositionPushTick = 0; _player.Seek(TimeSpan.FromMilliseconds(GetDouble(p, "positionMs"))); return true; }),
                "player.setVolume" => SetVolume(GetDouble(p, "volume")),
                "player.toggleMute" => ToggleMute(),
                "player.setPlayMode" => SetPlayMode(GetInt(p, "mode")),
                "player.startHeartbeat" => await StartHeartbeatRpcAsync(GetLong(p, "likedPlaylistId")),
                "player.insertNext" => InsertNextRpc(p),
                "lyrics.setOpen" => DoOnUi(() => { _lyricsOverlayOpen = GetBool(p, "open"); SyncLyricsSurfaceBackdrop(); SyncForegroundLyricsCadence(); SyncSpectrumTimer(); return true; }),
                "player.setQuality" => await SetQualityRpcAsync(GetInt(p, "quality")),
                "player.toggleLike" => await ToggleLikeRpcAsync(p),
                "player.editQueue" => await EditQueueAsync(p),
                "player.getQueue" => _player.Queue.Select(SerializeTrack).ToList(),
                "player.getLyrics" => SerializeLyrics(_currentLyrics),

                // Audio & Settings
                "audio.getDevices" => GetAudioDevicesDto(),
                "audio.switchDevice" => SwitchAudioDevice(GetInt(p, "index", -1), GetStr(p, "name")),
                "audio.setExclusive" => SetExclusiveModeRpc(GetBool(p, "enabled")),
                "audio.setEqualizer" => SetEqualizerRpc(p),
                "audio.setSpatial" => SetSpatialRpc(p),
                "settings.update" => UpdateSettingsRpc(p),
                "settings.setQualityForSource" => await SetQualityForSourceRpcAsync(GetStr(p, "source"), GetInt(p, "quality")),
                "settings.resetHotkeys" => ResetHotkeysRpc(),
                "system.getInfo" => BuildSystemInfoDto(),
                "system.freeMemory" => FreeMemoryNowRpc(),
                "system.clearCache" => ClearCacheNowRpc(),
                "system.openDataDir" => OpenDataDirRpc(),
                "system.changeTempDir" => ChangeTempDirRpc(),
                "system.resetTempDir" => ResetTempDirRpc(),
                "system.setStartup" => SetStartupRpc(GetBool(p, "enabled"), GetBool(p, "silent")),
                "system.setSleepTimer" => DoOnUi(() => SetSleepChoice(GetInt(p, "choice"))),
                "system.checkUpdate" => await CheckUpdateRpcAsync(),
                "system.openExternalUrl" => OpenExternalUrlRpc(GetStr(p, "url")),
                _ => throw new InvalidOperationException($"Unknown RPC method: {method}")
            };

            if (!string.IsNullOrEmpty(id))
                PostRaw(new { id, result });
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("Bridge", $"RPC {method} failed: {ex.Message}");
            if (!string.IsNullOrEmpty(id))
                PostRaw(new { id, error = ex.Message });
        }
    }

    // ─── Bootstrap & Library ────────────────────────────────────────────────

    private async Task<object> BootstrapAsync()
    {
        // 并行刷新双平台已保存登录态
        await Task.WhenAll(ReloadNeteaseAsync(), ReloadQqAsync());
        ConfigureSessionChecks();
        await RefreshCollectedAlbumsAsync();

        // 恢复上次退出时的完整播放队列与进度秒数（不自动出声）
        if (_player.CurrentTrack == null && _settings.LastTrack != null)
        {
            var snap = ToTrackFromSnapshot(_settings.LastTrack);
            SyncTrackLikedFlag(snap);
            var (_, savedQueue, likedId, savedQueueTitle) = AppSettingsService.LoadLastQueue();
            var matched = savedQueue.FirstOrDefault(t => SameTrack(t, snap));
            if (savedQueue.Count > 0 && matched != null)
            {
                IndexTracks(savedQueue);
                _player.SetQueueAndSelect(savedQueue, matched, likedId, preserveOrder: true);
                _currentQueueSource = !string.IsNullOrWhiteSpace(savedQueueTitle)
                    ? savedQueueTitle
                    : (likedId != 0 ? "我喜欢的音乐" : "上次播放队列");
            }
            else
            {
                _player.SetQueueAndSelect([snap], snap);
                _currentQueueSource = !string.IsNullOrWhiteSpace(savedQueueTitle) ? savedQueueTitle : "上次播放";
            }
            _pendingResumeTrackId = snap.Id;
            _pendingResumeSec = Math.Max(0, _settings.LastPositionSeconds);
            _taskbarPreview?.SetTrack(snap);
            _ = LoadTrackSidecarsAsync(snap);
        }

        _ = Task.Run(PrewarmTopPlaylistsAsync);

        return new
        {
            version = AppSettings.CurrentAppVersion,
            activeSource = _activeSource.ToString(),
            accounts = BuildAccountsDto(),
            playlists = GetActivePlaylists().Select(SerializePlaylist).ToList(),
            collectedAlbums = _collectedAlbums.Select(SerializeAlbum).ToList(),
            settings = BuildSettingsDto(),
            player = BuildPlayerStateDto(),
            lyrics = SerializeLyrics(_currentLyrics),
            eqPresets = AudioEqualizerDsp.Presets.Select(x => new { key = x.Key, name = x.Name, bands = x.Bands }).ToList(),
            eqFrequencies = AudioEqualizerDsp.CenterFrequencies,
            audioDevices = GetAudioDevicesDto(),
            window = new { isMaximized = _window.WindowState == WindowState.Maximized, isFullscreen = _window.IsFullscreen }
        };
    }

    private async Task RefreshCollectedAlbumsAsync()
    {
        long version = ++_collectionLoadId;
        var source = _activeSource;
        try
        {
            List<AlbumItem> albums = source == MusicSource.QQ && _qq.HasCookie
                ? await _qq.GetCollectedAlbumsAsync(40)
                : source == MusicSource.Netease && _neteaseProfile.IsLoggedIn
                    ? await _netease.GetCollectedAlbumsAsync(40) : [];
            if (!_disposed && version == _collectionLoadId && source == _activeSource) _collectedAlbums = albums;
        }
        catch { if (version == _collectionLoadId) _collectedAlbums = []; }
    }

    private async Task<object> SwitchSourceAsync(string source)
    {
        var target = string.Equals(source, "QQ", StringComparison.OrdinalIgnoreCase)
            ? MusicSource.QQ
            : MusicSource.Netease;
        ++_heartbeatRequest;
        _activeSource = target;
        ScheduleTrialChecks();
        NotifyTrial();
        _settings.LastMusicSource = target == MusicSource.QQ ? "QQ" : "Netease";
        _player.Quality = target == MusicSource.QQ ? _settings.QQQuality : _settings.Quality;
        AppSettingsService.SaveAsync(_settings);

        if (target == MusicSource.QQ && _qq.HasCookie && _qqPlaylists.Count == 0)
        {
            await ReloadQqAsync();
        }
        else if (target == MusicSource.Netease && _neteaseProfile.IsLoggedIn && _neteasePlaylists.Count == 0)
        {
            await ReloadNeteaseAsync();
        }
        await RefreshCollectedAlbumsAsync();

        var payload = new
        {
            activeSource = _activeSource.ToString(),
            accounts = BuildAccountsDto(),
            playlists = GetActivePlaylists().Select(SerializePlaylist).ToList(),
            collectedAlbums = _collectedAlbums.Select(SerializeAlbum).ToList(),
            settings = BuildSettingsDto()
        };
        PostEvent("library.updated", payload);
        return payload;
    }

    // ─── Login Flows (NetEase & QQ) ─────────────────────────────────────────

    private async Task<object> StartNeteaseQrAsync()
    {
        string? key = await _netease.CreateQrKeyAsync();
        if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("获取网易云二维码失败");
        string url = NeteaseApiClient.GetQrLoginUrl(key);
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        using var png = new PngByteQRCode(data);
        byte[] bytes = png.GetGraphic(8);
        return new { key, qrDataUrl = "data:image/png;base64," + Convert.ToBase64String(bytes) };
    }

    private async Task<object> PollNeteaseQrAsync(string key)
    {
        var (code, msg) = await _netease.CheckQrStatusAsync(key);
        if (code == 803)
        {
            ResetLibrary(MusicSource.Netease);
            await ReloadNeteaseAsync();
            if (_activeSource == MusicSource.Netease) await RefreshCollectedAlbumsAsync();
            PushLibraryUpdated();
        }
        return new { code, message = msg, loggedIn = code == 803 };
    }

    private async Task<object> LoginNeteaseCookieAsync(string cookie)
    {
        var (ok, msg) = await _netease.LoginWithCookieAsync(cookie);
        if (ok)
        {
            ResetLibrary(MusicSource.Netease);
            await ReloadNeteaseAsync();
            if (_activeSource == MusicSource.Netease) await RefreshCollectedAlbumsAsync();
            PushLibraryUpdated();
        }
        return new { ok, message = msg };
    }

    private async Task<object> StartQqQrAsync(bool wechat)
    {
        byte[]? bytes = wechat
            ? await _qq.CreateWeChatLoginQrAsync()
            : await _qq.CreateLoginQrAsync();
        if (bytes == null || bytes.Length == 0)
            throw new InvalidOperationException(wechat ? "获取微信二维码失败" : "获取 QQ 二维码失败");
        return new { qrDataUrl = "data:image/png;base64," + Convert.ToBase64String(bytes) };
    }

    private async Task<object> PollQqQrAsync(bool wechat)
    {
        var state = wechat
            ? await _qq.PollWeChatQrLoginAsync()
            : await _qq.PollQrLoginAsync();
        bool loggedIn = state.Status == QqQrStatus.Success;
        if (loggedIn)
        {
            var generation = _qq.LoginGeneration;
            ResetLibrary(MusicSource.QQ);
            await ReloadQqAsync();
            loggedIn = _qq.IsCurrentLogin(generation) && _qqProfileReady;
            if (_activeSource == MusicSource.QQ) await RefreshCollectedAlbumsAsync();
            PushLibraryUpdated();
        }
        return new { status = state.Status.ToString(), message = state.Message, loggedIn };
    }

    private async Task<object> LoginQqCookieAsync(string cookie)
    {
        bool saved = _qq.SaveCookieString(cookie);
        if (!saved) return new { ok = false, message = "Cookie 格式无效，请包含 uin 与 qm_keyst" };
        var generation = _qq.LoginGeneration;
        ResetLibrary(MusicSource.QQ);
        await ReloadQqAsync();
        bool ok = _qq.IsCurrentLogin(generation) && _qqProfileReady;
        if (ok)
        {
            if (_activeSource == MusicSource.QQ) await RefreshCollectedAlbumsAsync();
            PushLibraryUpdated();
        }
        return new { ok, message = ok ? $"已登录 QQ 音乐：{_qq.Nickname}" : "Cookie 校验失败或已过期" };
    }

    private async Task<object> LogoutAsync(string source)
    {
        if (string.Equals(source, "QQ", StringComparison.OrdinalIgnoreCase))
        {
            _qq.ClearCookie();
            ResetLibrary(MusicSource.QQ);
        }
        else
        {
            _netease.Logout();
            ResetLibrary(MusicSource.Netease);
        }
        await RefreshCollectedAlbumsAsync();
        PushLibraryUpdated();
        return new { ok = true };
    }

    // ─── Discover / Playlists / Search / Artist / Album / Stats ─────────────

    private async Task<object> LoadFeaturedAsync(string source, int offset)
    {
        offset = Math.Clamp(offset, 0, 1200);
        var items = source == "QQ"
            ? await _qq.GetRecommendPlaylistsAsync(12, from: 12 + offset)
            : await _netease.GetTopPlaylistsAsync(12, offset: offset);
        return items.Select(SerializePlaylist).ToList();
    }

    private async Task<object> LoadDiscoverAsync()
    {
        if (_activeSource == MusicSource.QQ)
        {
            var dailyTask = _qq.HasCookie ? _qq.GetDailyRecommendAsync() : Task.FromResult(new List<TrackItem>());
            var recTask = _qq.GetRecommendPlaylistsAsync(12);
            var featured = LoadFeaturedAsync("QQ", 0);
            var newTask = _qq.GetNewSongsAsync(5);
            await Task.WhenAll(dailyTask, recTask, newTask, featured);
            var daily = dailyTask.Result;
            var newSongs = newTask.Result;
            if (daily.Count > 0) _dailyTrackCache[MusicSource.QQ] = (daily, DateTime.UtcNow);
            foreach (var t in daily) SyncTrackLikedFlag(t);
            foreach (var t in newSongs) SyncTrackLikedFlag(t);
            return new
            {
                source = "QQ",
                dailyPreview = daily.Take(6).Select(SerializeTrack).ToList(),
                dailyCount = daily.Count,
                featured = featured.Result,
                recommendPlaylists = recTask.Result.Select(SerializePlaylist).ToList(),
                newSongs = newSongs.Take(10).Select(SerializeTrack).ToList()
            };
        }
        else
        {
            var dailyTask = _neteaseProfile.IsLoggedIn ? _netease.GetDailyRecommendSongsAsync() : Task.FromResult(new List<TrackItem>());
            var recTask = _netease.GetPersonalizedPlaylistsAsync(12);
            var featured = LoadFeaturedAsync("Netease", 0);
            var charts = _netease.GetTopListsAsync();
            var newTask = _netease.GetPersonalizedNewSongsAsync(10);
            await Task.WhenAll(dailyTask, recTask, newTask, featured, charts);
            var daily = dailyTask.Result;
            var newSongs = newTask.Result;
            if (daily.Count > 0) _dailyTrackCache[MusicSource.Netease] = (daily, DateTime.UtcNow);
            foreach (var t in daily) SyncTrackLikedFlag(t);
            foreach (var t in newSongs) SyncTrackLikedFlag(t);
            return new
            {
                source = "Netease",
                dailyPreview = daily.Take(6).Select(SerializeTrack).ToList(),
                dailyCount = daily.Count,
                featured = featured.Result,
                recommendPlaylists = recTask.Result.Select(SerializePlaylist).ToList(),
                charts = charts.Result.Select(SerializePlaylist).ToList(),
                newSongs = newSongs.Select(SerializeTrack).ToList()
            };
        }
    }

    private async Task<object> LoadDailyAsync()
    {
        var source = _activeSource;
        List<TrackItem> tracks;
        if (_dailyTrackCache.TryGetValue(source, out var cached) &&
            cached.Tracks.Count > 0 &&
            (DateTime.UtcNow - cached.FetchedUtc) < DailyCacheTtl &&
            cached.FetchedUtc.ToLocalTime().Date == DateTime.Today)
        {
            tracks = cached.Tracks;
        }
        else
        {
            tracks = source == MusicSource.QQ
                ? await _qq.GetDailyRecommendAsync()
                : await _netease.GetDailyRecommendSongsAsync();
            if (tracks.Count > 0)
                _dailyTrackCache[source] = (tracks, DateTime.UtcNow);
        }
        IndexTracks(tracks);
        return new
        {
            title = "每日推荐",
            subtitle = $"{(source == MusicSource.QQ ? "QQ 音乐" : "网易云音乐")} · 根据你的听歌口味每日 6:00 更新",
            coverUrl = NormalizeCoverUrl(tracks.FirstOrDefault()?.CoverUrl),
            tracks = tracks.Select(SerializeTrack).ToList()
        };
    }

    private static string MakePlaylistCacheKey(MusicSource source, long id, string extId, int extKind)
    {
        string raw = source == MusicSource.QQ
            ? $"qq_{(string.IsNullOrEmpty(extId) ? id.ToString() : extId)}_{extKind}"
            : $"ne_{id}";
        var chars = raw.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray();
        return new string(chars);
    }

    private static bool PlaylistTracksChanged(List<TrackItem> oldList, List<TrackItem> newList)
    {
        if (oldList.Count != newList.Count) return true;
        for (int i = 0; i < oldList.Count; i++)
        {
            if (oldList[i].Id != newList[i].Id ||
                !string.Equals(oldList[i].ExternalId ?? "", newList[i].ExternalId ?? "", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private object BuildPlaylistPayload(MusicSource source, long id, string extId, int extKind, string fallbackName, string fallbackCreator, List<TrackItem> tracks)
    {
        if (source == MusicSource.QQ && extKind == 201)
            _qqLikedKeys = tracks.Select(MakeTrackKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        IndexTracks(tracks);

        var matched = (source == MusicSource.QQ ? _qqPlaylists : _neteasePlaylists)
            .FirstOrDefault(pl => source == MusicSource.QQ
                ? (!string.IsNullOrEmpty(extId) && pl.ExternalId == extId) || pl.Id == id
                : pl.Id == id);

        return new
        {
            id,
            externalId = extId,
            externalKind = extKind,
            source = source.ToString(),
            name = matched?.Name ?? fallbackName,
            creatorName = matched?.CreatorName ?? fallbackCreator,
            description = matched?.Description ?? string.Empty,
            coverUrl = NormalizeCoverUrl(matched?.CoverUrl ?? tracks.FirstOrDefault()?.CoverUrl),
            isMine = matched?.IsMine ?? false,
            tracks = tracks.Select(SerializeTrack).ToList()
        };
    }

    private async Task<List<TrackItem>> FetchPlaylistTracksLiveAsync(MusicSource source, long id, string extId, int extKind)
    {
        return source == MusicSource.QQ
            ? await _qq.GetPlaylistSongsAsync(string.IsNullOrEmpty(extId) ? id.ToString() : extId, extKind)
            : await _netease.GetPlaylistTracksAsync(id);
    }

    private async Task RefreshPlaylistInBackgroundAsync(MusicSource source, long id, string extId, int extKind,
        string cacheKey, string fallbackName, string fallbackCreator, List<TrackItem> previousTracks)
    {
        if (_disposed || !_playlistRefreshing.TryAdd(cacheKey, 1)) return;
        try
        {
            var fresh = await FetchPlaylistTracksLiveAsync(source, id, extId, extKind);
            if (_disposed || fresh.Count == 0) return;
            _playlistTrackCache[cacheKey] = (fresh, DateTime.UtcNow);
            _ = Task.Run(() => LocalCacheService.SavePlaylistTracks(cacheKey, fresh));
            if (PlaylistTracksChanged(previousTracks, fresh))
            {
                PostEvent("playlist.refreshed", BuildPlaylistPayload(source, id, extId, extKind, fallbackName, fallbackCreator, fresh));
            }
        }
        catch { }
        finally
        {
            _playlistRefreshing.TryRemove(cacheKey, out _);
        }
    }

    private async Task PrewarmTopPlaylistsAsync()
    {
        try
        {
            await Task.Delay(1800);
            if (_disposed) return;
            var targets = GetActivePlaylists().Take(3).ToList();
            foreach (var pl in targets)
            {
                if (_disposed) return;
                string cacheKey = MakePlaylistCacheKey(pl.Source, pl.Id, pl.ExternalId ?? "", pl.ExternalKind);
                if (_playlistTrackCache.ContainsKey(cacheKey)) continue;
                var disk = LocalCacheService.LoadPlaylistTracks(cacheKey);
                if (disk is { Count: > 0 }) continue; // 磁盘已有缓存，打开时 <3ms 秒读，不占常驻内存
                var fresh = await FetchPlaylistTracksLiveAsync(pl.Source, pl.Id, pl.ExternalId ?? "", pl.ExternalKind);
                if (fresh.Count > 0)
                    LocalCacheService.SavePlaylistTracks(cacheKey, fresh);
            }
        }
        catch { }
    }

    private async Task<object> LoadPlaylistAsync(JsonObject p)
    {
        long id = GetLong(p, "id");
        string extId = GetStr(p, "externalId");
        int extKind = GetInt(p, "externalKind");
        string fallbackName = GetStr(p, "name");
        string fallbackCreator = GetStr(p, "creatorName");
        string sourceStr = GetStr(p, "source");
        var source = string.Equals(sourceStr, "QQ", StringComparison.OrdinalIgnoreCase)
            ? MusicSource.QQ
            : string.Equals(sourceStr, "Netease", StringComparison.OrdinalIgnoreCase)
                ? MusicSource.Netease
                : _activeSource;

        string cacheKey = MakePlaylistCacheKey(source, id, extId, extKind);

        // 1. RAM cache hit → instant return, background refresh only if stale
        if (_playlistTrackCache.TryGetValue(cacheKey, out var mem) && mem.Tracks.Count > 0)
        {
            if ((DateTime.UtcNow - mem.FetchedUtc) > PlaylistCacheTtl)
                _ = RefreshPlaylistInBackgroundAsync(source, id, extId, extKind, cacheKey, fallbackName, fallbackCreator, mem.Tracks);
            return BuildPlaylistPayload(source, id, extId, extKind, fallbackName, fallbackCreator, mem.Tracks);
        }

        // 2. Disk cache hit → instant return + silent background revalidation
        var diskTracks = await Task.Run(() => LocalCacheService.LoadPlaylistTracks(cacheKey));
        if (_disposed) throw new OperationCanceledException();
        if (diskTracks is { Count: > 0 })
        {
            _playlistTrackCache[cacheKey] = (diskTracks, DateTime.MinValue);
            _ = RefreshPlaylistInBackgroundAsync(source, id, extId, extKind, cacheKey, fallbackName, fallbackCreator, diskTracks);
            return BuildPlaylistPayload(source, id, extId, extKind, fallbackName, fallbackCreator, diskTracks);
        }

        // 3. Cold miss → fetch live & populate RAM + disk cache
        List<TrackItem> tracks = await FetchPlaylistTracksLiveAsync(source, id, extId, extKind);
        if (tracks.Count > 0)
        {
            _playlistTrackCache[cacheKey] = (tracks, DateTime.UtcNow);
            _ = Task.Run(() => LocalCacheService.SavePlaylistTracks(cacheKey, tracks));
        }
        return BuildPlaylistPayload(source, id, extId, extKind, fallbackName, fallbackCreator, tracks);
    }

    private async Task<object> AddTrackToPlaylistAsync(JsonObject p)
    {
        var source = string.Equals(GetStr(p, "source"), "QQ", StringComparison.OrdinalIgnoreCase) ? MusicSource.QQ : MusicSource.Netease;
        long playlistId = GetLong(p, "playlistId");
        int dirId = GetInt(p, "externalKind");
        long trackId = GetLong(p, "trackId");
        if (source == MusicSource.QQ)
        {
            bool ok = await _qq.AddTrackToPlaylistAsync(dirId, playlistId, trackId);
            if (ok) _playlistTrackCache.Remove(MakePlaylistCacheKey(MusicSource.QQ, playlistId, "", dirId));
            return new { ok, alreadyExists = false };
        }
        var (added, exists) = await _netease.AddTrackToPlaylistAsync(playlistId, trackId);
        if (added) _playlistTrackCache.Remove(MakePlaylistCacheKey(MusicSource.Netease, playlistId, "", 0));
        return new { ok = added, alreadyExists = exists };
    }

    private async Task<object> RemoveTrackFromPlaylistAsync(JsonObject p)
    {
        var source = string.Equals(GetStr(p, "source"), "QQ", StringComparison.OrdinalIgnoreCase) ? MusicSource.QQ : MusicSource.Netease;
        long playlistId = GetLong(p, "playlistId");
        int dirId = GetInt(p, "externalKind");
        long trackId = GetLong(p, "trackId");
        bool ok = source == MusicSource.QQ
            ? await _qq.RemoveTrackFromPlaylistAsync(dirId, playlistId, trackId)
            : await _netease.RemoveTrackFromPlaylistAsync(playlistId, trackId);
        if (ok)
        {
            if (source == MusicSource.QQ)
            {
                foreach (var k in _playlistTrackCache.Keys.Where(k => k.StartsWith("qq_", StringComparison.OrdinalIgnoreCase)).ToList())
                    _playlistTrackCache.Remove(k);
            }
            else
            {
                _playlistTrackCache.Remove(MakePlaylistCacheKey(MusicSource.Netease, playlistId, "", 0));
            }
        }
        return new { ok };
    }

    private async Task<object> LoadAlbumAsync(JsonObject p)
    {
        long id = GetLong(p, "id");
        string extId = GetStr(p, "externalId");
        var source = string.Equals(GetStr(p, "source"), "QQ", StringComparison.OrdinalIgnoreCase) ? MusicSource.QQ : _activeSource;
        string cacheKey = source == MusicSource.QQ ? $"qq_{extId}" : $"ne_{id}";

        if (_albumCache.TryGetValue(cacheKey, out var cached) && (DateTime.UtcNow - cached.FetchedUtc) < DetailCacheTtl)
        {
            IndexTracks(cached.Tracks);
            return new
            {
                id,
                externalId = source == MusicSource.QQ ? extId : "",
                source = source.ToString(),
                name = cached.Name,
                artistName = cached.ArtistName,
                coverUrl = cached.CoverUrl,
                isCollected = source == MusicSource.Netease && _collectedAlbums.Any(a => a.Source == MusicSource.Netease && a.Id == id),
                tracks = cached.Tracks.Select(SerializeTrack).ToList()
            };
        }

        if (source == MusicSource.QQ)
        {
            var tracks = await _qq.GetAlbumSongsAsync(extId);
            IndexTracks(tracks);
            string albumName = GetStr(p, "name");
            string artistName = tracks.FirstOrDefault()?.Artists ?? GetStr(p, "artistName");
            string coverUrl = NormalizeCoverUrl(tracks.FirstOrDefault()?.CoverUrl ?? GetStr(p, "coverUrl"));
            if (tracks.Count > 0)
            {
                _albumCache[cacheKey] = (albumName, artistName, coverUrl, tracks, DateTime.UtcNow);
            }
            return new
            {
                id,
                externalId = extId,
                source = "QQ",
                name = albumName,
                artistName,
                coverUrl,
                isCollected = false,
                tracks = tracks.Select(SerializeTrack).ToList()
            };
        }
        var (name, cover, artist, neTracks) = await _netease.GetAlbumTracksAsync(id);
        IndexTracks(neTracks);
        string normCover = NormalizeCoverUrl(cover);
        if (neTracks.Count > 0)
        {
            _albumCache[cacheKey] = (name, artist, normCover, neTracks, DateTime.UtcNow);
        }
        bool isCollected = _collectedAlbums.Any(a => a.Source == MusicSource.Netease && a.Id == id);
        return new
        {
            id,
            externalId = "",
            source = "Netease",
            name,
            artistName = artist,
            coverUrl = normCover,
            isCollected,
            tracks = neTracks.Select(SerializeTrack).ToList()
        };
    }

    private async Task<object> CollectAlbumAsync(JsonObject p)
    {
        var source = string.Equals(GetStr(p, "source"), "QQ", StringComparison.OrdinalIgnoreCase) ? MusicSource.QQ : _activeSource;
        long id = GetLong(p, "id");
        bool collect = GetBool(p, "collect");
        if (source != MusicSource.Netease || id <= 0)
            return new { ok = false, isCollected = false };
        bool ok = await _netease.ToggleCollectAlbumAsync(id, collect);
        if (ok)
        {
            await RefreshCollectedAlbumsAsync();
            PushLibraryUpdated();
        }
        return new { ok, isCollected = ok ? collect : !collect };
    }

    private async Task<object> LoadArtistAsync(JsonObject p)
    {
        long id = GetLong(p, "id");
        string extId = GetStr(p, "externalId");
        string fallbackName = GetStr(p, "name");
        var source = GetStr(p, "source") switch
        {
            "QQ" => MusicSource.QQ,
            "Netease" => MusicSource.Netease,
            _ => _activeSource
        };

        string lookupKey = source == MusicSource.QQ
            ? (!string.IsNullOrWhiteSpace(extId) ? $"qq_{extId}" : $"qq_name_{fallbackName.Trim()}")
            : (id > 0 ? $"ne_{id}" : $"ne_name_{fallbackName.Trim()}");

        if (_artistCache.TryGetValue(lookupKey, out var cached) && (DateTime.UtcNow - cached.FetchedUtc) < DetailCacheTtl)
        {
            IndexTracks(cached.Tracks);
            return new
            {
                id = cached.Id,
                externalId = cached.ExtId,
                source = source.ToString(),
                name = cached.Name,
                avatarUrl = cached.AvatarUrl,
                briefDesc = cached.BriefDesc,
                isFollowed = cached.IsFollowed,
                tracks = cached.Tracks.Select(SerializeTrack).ToList(),
                albums = cached.Albums.Select(SerializeAlbum).ToList()
            };
        }

        if (source == MusicSource.QQ && string.IsNullOrWhiteSpace(extId))
        {
            var matches = await _qq.SearchArtistsAsync(fallbackName);
            var match = matches.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.ExternalId) &&
                a.Name.Equals(fallbackName.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? matches.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.ExternalId));
            if (match == null)
                return new { id, externalId = "", source = "QQ", name = fallbackName, avatarUrl = "",
                    briefDesc = "", isFollowed = false, tracks = Array.Empty<object>(), albums = Array.Empty<object>() };
            extId = match.ExternalId;
            id = match.Id;
        }

        if (source == MusicSource.QQ && !string.IsNullOrEmpty(extId))
        {
            var infoTask = _qq.GetArtistInfoAsync(extId, 50);
            var albumsTask = _qq.GetArtistAlbumsAsync(extId, 500);
            await Task.WhenAll(infoTask, albumsTask);
            var info = infoTask.Result;
            var tracks = info?.HotSongs ?? [];
            var albums = albumsTask.Result;
            IndexTracks(tracks);
            var entry = (id, extId, info?.Name ?? fallbackName, NormalizeCoverUrl(info?.AvatarUrl),
                info?.Brief ?? string.Empty, info?.IsFollowed ?? false, tracks, albums, DateTime.UtcNow);
            _artistCache[$"qq_{extId}"] = entry;
            _artistCache[lookupKey] = entry;
            return new
            {
                id = entry.id,
                externalId = entry.extId,
                source = "QQ",
                name = entry.Item3,
                avatarUrl = entry.Item4,
                briefDesc = entry.Item5,
                isFollowed = entry.Item6,
                tracks = tracks.Select(SerializeTrack).ToList(),
                albums = albums.Select(SerializeAlbum).ToList()
            };
        }
        else
        {
            var detailTask = _netease.GetArtistDetailAsync(id, fallbackName);
            var albumsTask = id > 0 ? _netease.GetArtistAlbumsAsync(id, 500) : null;
            var d = await detailTask;
            var albums = await (albumsTask ?? _netease.GetArtistAlbumsAsync(d.ArtistId, 500));
            IndexTracks(d.HotSongs);
            var entry = (d.ArtistId, "", d.Name, NormalizeCoverUrl(d.AvatarUrl), d.BriefDesc, d.IsFollowed, d.HotSongs, albums, DateTime.UtcNow);
            if (d.ArtistId > 0) _artistCache[$"ne_{d.ArtistId}"] = entry;
            _artistCache[lookupKey] = entry;
            return new
            {
                id = d.ArtistId,
                externalId = "",
                source = "Netease",
                name = d.Name,
                avatarUrl = entry.Item4,
                briefDesc = d.BriefDesc,
                isFollowed = d.IsFollowed,
                tracks = d.HotSongs.Select(SerializeTrack).ToList(),
                albums = albums.Select(SerializeAlbum).ToList()
            };
        }
    }

    private async Task<object> FollowArtistAsync(JsonObject p)
    {
        var source = string.Equals(GetStr(p, "source"), "QQ", StringComparison.OrdinalIgnoreCase) ? MusicSource.QQ : _activeSource;
        long id = GetLong(p, "id");
        string extId = GetStr(p, "externalId");
        bool follow = GetBool(p, "follow");
        bool ok = source == MusicSource.QQ
            ? await _qq.SetArtistFollowedAsync(extId, follow)
            : await _netease.ToggleFollowArtistAsync(id, follow);
        if (ok)
        {
            foreach (var kv in _artistCache.ToArray())
            {
                bool match = source == MusicSource.QQ
                    ? (!string.IsNullOrEmpty(extId) && kv.Value.ExtId == extId)
                    : (id > 0 && kv.Value.Id == id);
                if (match)
                    _artistCache[kv.Key] = (kv.Value.Id, kv.Value.ExtId, kv.Value.Name, kv.Value.AvatarUrl, kv.Value.BriefDesc, follow, kv.Value.Tracks, kv.Value.Albums, kv.Value.FetchedUtc);
            }
        }
        return new { ok, isFollowed = follow };
    }

    private async Task<object> LoadCloudDiskAsync()
    {
        var (tracks, total, used, max) = await _netease.GetCloudDiskTracksAsync();
        IndexTracks(tracks);
        return new
        {
            totalCount = total,
            usedSize = used,
            maxSize = max,
            tracks = tracks.Select(SerializeTrack).ToList()
        };
    }

    private object LoadLocalTracks()
    {
        var tracks = _local.BuildTrackList();
        IndexTracks(tracks);
        return new { count = tracks.Count, tracks = tracks.Select(SerializeTrack).ToList() };
    }

    private object AddLocalFolder() => DoOnUi<object>(() =>
    {
        var dlg = new OpenFolderDialog { Title = "选择本地音乐文件夹" };
        if (dlg.ShowDialog(_window) != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return new { cancelled = true, added = 0, tracks = _local.BuildTrackList().Select(SerializeTrack).ToList() };

        var (added, skipped) = _local.AddFolder(dlg.FolderName);
        var tracks = _local.BuildTrackList();
        IndexTracks(tracks);
        return new { cancelled = false, added, skipped, tracks = tracks.Select(SerializeTrack).ToList() };
    });

    private object RemoveLocalTrack(string path)
    {
        bool ok = _local.RemoveFile(path);
        var tracks = _local.BuildTrackList();
        IndexTracks(tracks);
        return new { ok, tracks = tracks.Select(SerializeTrack).ToList() };
    }

    private object OpenLocalFileLocation(string path)
    {
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        return new { ok = true };
    }

    private async Task<object> RunSearchAsync(string keyword, string source)
    {
        if (string.IsNullOrWhiteSpace(keyword))
            return new { keyword = "", tracks = Array.Empty<object>(), artists = Array.Empty<object>(), albums = Array.Empty<object>(), playlists = Array.Empty<object>() };

        if (source == "QQ" || (source != "Netease" && _activeSource == MusicSource.QQ))
        {
            var sTask = _qq.SearchSongsAsync(keyword, 50);
            var alTask = _qq.SearchAlbumsAsync(keyword, 20);
            var plTask = _qq.SearchPlaylistsAsync(keyword, 20);
            await Task.WhenAll(sTask, alTask, plTask);
            var tracks = sTask.Result;
            var artists = await _qq.SearchArtistsAsync(keyword, tracks, 12);
            IndexTracks(tracks);
            return new
            {
                keyword,
                source = "QQ",
                tracks = tracks.Select(SerializeTrack).ToList(),
                artists = artists.Select(SerializeArtistSuggestion).ToList(),
                albums = alTask.Result.Select(SerializeAlbum).ToList(),
                playlists = plTask.Result.Select(SerializePlaylist).ToList()
            };
        }
        else
        {
            var sTask = _netease.SearchSongsAsync(keyword, 50);
            var arTask = _netease.SearchArtistsAsync(keyword, 16);
            var alTask = _netease.SearchAlbumsAsync(keyword, 20);
            var plTask = _netease.SearchPlaylistsAsync(keyword, 20);
            await Task.WhenAll(sTask, arTask, alTask, plTask);
            var tracks = sTask.Result;
            IndexTracks(tracks);
            return new
            {
                keyword,
                source = "Netease",
                tracks = tracks.Select(SerializeTrack).ToList(),
                artists = arTask.Result.Select(SerializeArtistSuggestion).ToList(),
                albums = alTask.Result.Select(SerializeAlbum).ToList(),
                playlists = plTask.Result.Select(SerializePlaylist).ToList()
            };
        }
    }

    private async Task<object> GetSearchSuggestAsync(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword) || _activeSource == MusicSource.QQ)
            return new { keywords = Array.Empty<string>(), artists = Array.Empty<object>(), songs = Array.Empty<object>() };
        var res = await _netease.GetSearchSuggestAsync(keyword);
        return new
        {
            keywords = res.Keywords,
            artists = res.Artists.Select(SerializeArtistSuggestion).ToList(),
            songs = res.Songs.Take(5).Select(SerializeTrack).ToList()
        };
    }

    private long LikedOrigin(PlaylistItem pl)
    {
        if (!pl.IsMine) return 0;
        if (pl.Source == MusicSource.QQ)
            return pl.ExternalKind == 201 || pl.ExternalId == "liked" ? -1 : 0;
        if (pl.Source != MusicSource.Netease || pl.Id <= 0) return 0;
        if (pl.IsLikedPlaylist == true) return pl.Id;
        if (pl.IsLikedPlaylist == null && !_neteasePlaylists.Any(p => p.IsMine && p.IsLikedPlaylist == true) &&
            _neteasePlaylists.FirstOrDefault(p => p.IsMine)?.Id == pl.Id &&
            (pl.Name == "我喜欢的音乐" || pl.Name == _neteaseProfile.Nickname + "喜欢的音乐"))
            return pl.Id;
        return 0;
    }

    private bool CanUseHeartbeatMode(TrackItem? track)
    {
        if (track == null || track.Source == MusicSource.Local || track.CloudSongId > 0) return false;
        if (_player.Mode == PlayMode.Heartbeat)
            return ReferenceEquals(_heartbeatQueue, _player.Queue) && track.Source == _heartbeatSource;
        return _player.HasLikedOrigin(track.Source);
    }

    private void CheckHeartbeatTrack(TrackItem? track)
    {
        if (_player.Mode != PlayMode.Heartbeat || CanUseHeartbeatMode(track)) return;
        ++_heartbeatRequest;
        _heartbeatQueue = null;
        _player.Mode = _globalPlayMode;
    }

    private async Task<object> StartHeartbeatRpcAsync(long requestedOrigin)
    {
        var current = _player.CurrentTrack;
        var queue = _player.Queue;
        var source = current?.Source ?? _activeSource;
        long likedId = current == null ? requestedOrigin : _player.LikedPlaylistId;
        if (_player.Mode == PlayMode.Heartbeat) return new { ok = true, count = queue.Count };
        if (current != null ? !CanUseHeartbeatMode(current) ||
            (requestedOrigin != 0 && requestedOrigin != likedId)
            : likedId == 0 || !GetActivePlaylists().Any(p => LikedOrigin(p) == likedId))
            throw new InvalidOperationException("请先从「我喜欢的音乐」中播放歌曲");

        CommitSettledMode();
        _modeSaveTimer.Stop();
        long request = ++_heartbeatRequest;
        List<TrackItem> recommendations;
        if (source == MusicSource.QQ)
            recommendations = await _qq.GetRadarSongsAsync(1);
        else
        {
            long seedId = current?.Id ?? _neteaseLikedIds.FirstOrDefault();
            if (seedId <= 0)
                seedId = (await _netease.GetPlaylistTracksAsync(likedId)).FirstOrDefault()?.Id ?? 0;
            if (seedId <= 0) throw new InvalidOperationException("红心歌单暂无歌曲，无法开启心动模式");
            recommendations = await _netease.GetHeartbeatListAsync(seedId, likedId);
        }
        if (request != _heartbeatRequest || _disposed || !ReferenceEquals(queue, _player.Queue) ||
            !ReferenceEquals(current, _player.CurrentTrack)) return new { ok = false, count = 0 };

        var heartTracks = recommendations.Where(t => t.Source == source && t.CloudSongId <= 0 && !SameTrack(t, current))
            .DistinctBy(MakeTrackKey).ToList();
        if (heartTracks.Count == 0) throw new InvalidOperationException("暂时没有新的心动推荐");
        IndexTracks(heartTracks);
        _heartbeatSource = source;
        string heartbeatLabel = source == MusicSource.QQ ? "心动模式 · QQ 私人雷达" : "心动模式 · 红心推荐";
        if (current != null)
        {
            _preHeartbeatQueue = (_player.OriginalQueue.Count > 0 ? _player.OriginalQueue : _player.Queue).ToList();
            _preHeartbeatLikedId = likedId;
            _preHeartbeatQueueSource = string.IsNullOrWhiteSpace(_currentQueueSource) ? "我喜欢的音乐" : _currentQueueSource;
            _player.ReplaceQueueKeepingCurrentTrack(current, heartTracks);
            _heartbeatQueue = _player.Queue;
            _currentQueueSource = heartbeatLabel;
            PushPlayerState();
            PushToast($"已开启心动模式，下一首起播放红心推荐（共 {heartTracks.Count} 首）", "info");
        }
        else
        {
            _preHeartbeatQueue = null;
            _preHeartbeatLikedId = 0;
            _preHeartbeatQueueSource = string.Empty;
            _player.Mode = PlayMode.Heartbeat;
            _player.SetQueueAndSelect(heartTracks, heartTracks[0]);
            _heartbeatQueue = _player.Queue;
            _currentQueueSource = heartbeatLabel;
            await PlayResolvedTrackAsync(heartTracks[0], null, queueSource: heartbeatLabel);
        }
        return new { ok = true, count = heartTracks.Count };
    }

    private async Task<object> LoadStatsAsync()
    {
        if (_activeSource == MusicSource.QQ)
        {
            var statTask = _qq.GetListeningStatAsync();
            var rankTask = _qq.GetListenRankAsync(20);
            var friendTask = _qq.GetFriendRankAsync(10);
            await Task.WhenAll(statTask, rankTask, friendTask);
            var st = statTask.Result;
            return new
            {
                source = "QQ",
                summaryCards = new[]
                {
                    new { label = "今日听歌", value = st != null ? $"{Math.Max(0, st.Value.TodaySeconds / 60)} 分钟" : "--" },
                    new { label = "音响力等级", value = st != null ? $"Lv.{st.Value.Level} {st.Value.LevelName}" : "--" },
                    new { label = "成长值", value = st != null ? $"{st.Value.Value:N0}" : "--" }
                },
                rank = rankTask.Result.Select((x, i) => new
                {
                    rank = (i + 1).ToString("D2"),
                    countText = $"{x.ListenCount} 次",
                    track = SerializeTrack(x.Track)
                }).ToList(),
                friends = friendTask.Result.Select((f, i) => new
                {
                    rank = (i + 1).ToString("D2"),
                    nickname = f.Nickname,
                    durationText = $"{Math.Max(1, f.Seconds / 60)} 分钟"
                }).ToList()
            };
        }
        else
        {
            var statTask = _netease.GetListenStatsAsync();
            var weekTask = _netease.GetListenRankAsync(25, week: true);
            var allTask = _netease.GetListenRankAsync(25, week: false);
            await Task.WhenAll(statTask, weekTask, allTask);
            var (level, listenSongs) = statTask.Result;
            var bestRank = weekTask.Result.Count > 0 ? weekTask.Result : allTask.Result;
            return new
            {
                source = "Netease",
                summaryCards = new[]
                {
                    new { label = "累计听歌", value = listenSongs > 0 ? $"{listenSongs:N0} 首" : "--" },
                    new { label = "账号等级", value = level > 0 ? $"Lv.{level}" : "--" },
                    new { label = "排行来源", value = weekTask.Result.Count > 0 ? "最近一周" : "历史全部" }
                },
                rank = bestRank.Select((x, i) => new
                {
                    rank = (i + 1).ToString("D2"),
                    countText = x.PlayCount > 0 ? $"{x.PlayCount} 次" : "高频",
                    track = SerializeTrack(x.Track)
                }).ToList(),
                friends = Array.Empty<object>()
            };
        }
    }

    private async Task<object> StartRoamAsync()
    {
        List<TrackItem> tracks = _activeSource == MusicSource.QQ
            ? await _qq.GetRadarSongsAsync(1)
            : await _netease.GetPersonalFmAsync();
        if (tracks.Count == 0)
            throw new InvalidOperationException("暂未获取到漫游歌曲，请确认已登录");
        IndexTracks(tracks);
        string roamLabel = _activeSource == MusicSource.QQ ? "私人漫游 · QQ 雷达" : "私人漫游";
        await PlayResolvedTrackAsync(tracks[0], tracks, queueSource: roamLabel);
        return new { count = tracks.Count, first = SerializeTrack(tracks[0]) };
    }

    // ─── Playback & URL Resolution ──────────────────────────────────────────

    private async Task<object> PlayTrackRpcAsync(JsonObject p)
    {
        var track = DeserializeTrack(p["track"]?.AsObject());
        if (track == null) throw new InvalidOperationException("缺少歌曲信息");

        List<TrackItem>? queue = null;
        if (p["queue"] is JsonArray arr && arr.Count > 0)
        {
            queue = arr.Select(x => DeserializeTrack(x?.AsObject())).Where(x => x != null).Cast<TrackItem>().ToList();
        }

        long likedId = GetLong(p, "likedPlaylistId");
        if (likedId != 0 && queue != null)
        {
            var library = track.Source == MusicSource.QQ ? _qqPlaylists : _neteasePlaylists;
            if (!library.Any(pl => LikedOrigin(pl) == likedId)) likedId = 0;
        }
        string queueSource = GetStr(p, "queueSource").Trim();
        _clientPlayId = GetLong(p, "clientPlayId");
        await PlayResolvedTrackAsync(track, queue, likedPlaylistId: likedId, queueSource: queueSource);
        return new { ok = true };
    }

    private async Task PlayResolvedTrackAsync(TrackItem track, List<TrackItem>? manualQueue,
        TimeSpan? seekTo = null, long likedPlaylistId = 0, string? queueSource = null)
    {
        long seq = Interlocked.Increment(ref _playRequestSeq);
        bool Current() => seq == Interlocked.Read(ref _playRequestSeq) && !_disposed;
        bool started = false;
        _isLoadingTrack = true;
        try
        {
            SyncTrackLikedFlag(track);
            if (seekTo == null)
            {
                _pendingResumeSec = 0;
                _pendingResumeTrackId = 0;
            }
            if (manualQueue is { Count: > 0 })
            {
                ++_heartbeatRequest;
                _heartbeatQueue = null;
                _preHeartbeatQueue = null;
                _preHeartbeatLikedId = 0;
                _preHeartbeatQueueSource = string.Empty;
                if (_player.Mode == PlayMode.Heartbeat)
                    _player.Mode = _globalPlayMode;
                _player.SetQueueAndSelect(manualQueue, track, likedPlaylistId);
                _currentQueueSource = !string.IsNullOrWhiteSpace(queueSource)
                    ? queueSource.Trim()
                    : (likedPlaylistId != 0 ? "我喜欢的音乐" : "当前歌单");
            }
            else if (!_player.SelectTrackInCurrentQueue(track))
            {
                _preHeartbeatQueue = null;
                _preHeartbeatLikedId = 0;
                _preHeartbeatQueueSource = string.Empty;
                _player.SetQueueAndSelect([track], track);
                _currentQueueSource = !string.IsNullOrWhiteSpace(queueSource) ? queueSource.Trim() : "单曲播放";
            }
            else
            {
                track = _player.CurrentTrack!;
                if (!string.IsNullOrWhiteSpace(queueSource) && string.IsNullOrWhiteSpace(_currentQueueSource))
                    _currentQueueSource = queueSource.Trim();
            }

            CheckHeartbeatTrack(track);
            PushPlayerState();
            UpdatePlaybackMetadata(track);
            FlushPreviousScrobble(track);
            SaveLastTrackSnapshot(track);
            ScheduleQueueSave(track);
            _ = LoadTrackSidecarsAsync(track);

            var target = TargetQuality(track.Source);
            StartTrialObservation();
            var trialKey = TrialKey(track);
            bool limited = false;
            var (url, isLocal, error, actual) = await ResolvePlayableUrlAsync(track, target, () => limited = true);
            if (!Current()) return;
            if (string.IsNullOrEmpty(url))
            {
                if ((limited || error == nameof(NeteaseApiClient.SongUrlFailureReason.VipRequired)) &&
                    await RecordTrialAsync(track, trialKey, false)) return;
                if (!Current()) return;
                PushToast(error ?? $"《{track.Name}》暂无可用播放音源", "warn");
                return;
            }

            started = await _player.PlayUrlAsync(track, url, isLocalFile: isLocal, fadeInMs: 40,
                isValid: Current, startPosition: seekTo);
            if (!Current()) return;
            if (!started)
            {
                PushToast($"播放失败：{track.Name}", "error");
                return;
            }
            _hasLoadedAudio = true;
            _pendingResumeSec = 0;
            _pendingResumeTrackId = 0;
            RecordQuality(track, target, actual);
            if (track.Source == MusicSource.Netease && track.Id > 0)
                _ = _netease.ReportStartPlayAsync(track.Id, track.Id);
        }
        finally
        {
            if (Current())
            {
                _isLoadingTrack = false;
                if (!started)
                {
                    _hasLoadedAudio = false;
                    _player.StopImmediatelyForSwitch();
                }
                else PushPlayerState();
            }
        }
    }

    private async Task PrefetchTrackAsync(TrackItem track)
    {
        try
        {
            if (_player.HasPreloadedTrack(track)) return;
            var target = TargetQuality(track.Source);
            var (url, isLocal, _, actual) = await ResolvePlayableUrlAsync(track, target);
            if (string.IsNullOrEmpty(url) || !SameTrack(track, _player.PeekNextTrack()) ||
                target != TargetQuality(track.Source) || _disposed) return;
            _nextQuality = (MakeTrackKey(track), target, actual);
            _player.PreloadNextUrl(track, url, isLocalFile: isLocal);
        }
        catch { }
    }

    private AudioQuality TargetQuality(MusicSource source) =>
        source == MusicSource.QQ ? _settings.QQQuality : _settings.Quality;

    private bool HasSvip(MusicSource source) => source == MusicSource.QQ
        ? _qq.HasCookie && _qq.IsVip && (_qq.VipLabel.Contains("超级") || _qq.VipLabel.Contains("黑钻") ||
            _qq.VipLabel.Contains("SVIP", StringComparison.OrdinalIgnoreCase))
        : _neteaseProfile.IsLoggedIn && _neteaseProfile.IsSvip;

    private bool HasVip(MusicSource source) => HasSvip(source) || (source == MusicSource.QQ
        ? _qq.HasCookie && _qq.IsVip : _neteaseProfile.IsLoggedIn && _neteaseProfile.VipType > 0);

    private static bool ShouldLowerPreference(MusicSource source, AudioQuality target, AudioQuality actual,
        bool vip, bool svip, bool pending)
    {
        if (pending || actual.ToRank() >= target.ToRank() || svip) return false;
        bool premium = target is AudioQuality.Master or AudioQuality.Sky ||
            (source == MusicSource.QQ && target == AudioQuality.Spatial);
        return premium || (!vip && target.ToRank() >= AudioQuality.ExHigh.ToRank());
    }

    private void SaveTarget(MusicSource source, AudioQuality quality)
    {
        if (source == MusicSource.QQ) _settings.QQQuality = quality;
        else _settings.Quality = quality;
        if (_activeSource == source) _player.Quality = quality;
        _player.InvalidatePreload();
        _nextQuality = null;
        AppSettingsService.SaveAsync(_settings);
        PostEvent("settings.updated", BuildSettingsDto());
    }

    private void RecordQuality(TrackItem track, AudioQuality target, AudioQuality? actual)
    {
        var source = track.Source;
        if (!SameTrack(track, _player.CurrentTrack) || target != TargetQuality(source)) return;
        _actualQuality = null;
        if (source == MusicSource.Local || track.CloudSongId > 0 || actual is not { } granted) return;
        _actualQuality = (MakeTrackKey(track), granted);
        if (granted.ToRank() >= target.ToRank()) return;

        bool pending = source == MusicSource.QQ ? _qq.HasCookie && !_qqProfileReady
            : !_neteaseProfile.IsLoggedIn && _netease.HasSavedLoginTicket;
        var name = target.ToDisplayName(source);
        var received = granted.ToDisplayName(source);
        if (ShouldLowerPreference(source, target, granted, HasVip(source), HasSvip(source), pending))
        {
            SaveTarget(source, granted);
            PushToast($"当前账号权限不支持「{name}」，已自动回退为「{received}」", "info");
        }
        else
            PushToast($"本曲以「{received}」播放，已保留「{name}」设置", "info");
    }

    private async Task<(string? Url, bool IsLocal, string? Error, AudioQuality? Actual)> ResolvePlayableUrlAsync(
        TrackItem track, AudioQuality target, Action? restricted = null)
    {
        if (track.Source == MusicSource.Local)
        {
            if (!string.IsNullOrWhiteSpace(track.ExternalId) && File.Exists(track.ExternalId))
                return (track.ExternalId, true, null, null);
            return (null, true, "本地音频文件不存在", null);
        }
        if (track.Source == MusicSource.QQ)
        {
            var (url, actual, err) = await _qq.ResolveSongAccessAsync(track.ExternalId, target, track.MediaMid, default, restricted);
            return (url, false, err, actual);
        }
        long playId = track.CloudSongId > 0 ? track.CloudSongId : track.Id;
        var res = await _netease.GetSongUrlDetailedAsync(playId, target);
        // Do not retry a preview, rate limit or policy rejection as if it were an expired URL.
        if (string.IsNullOrEmpty(res.Url) && res.FailureReason == NeteaseApiClient.SongUrlFailureReason.None)
            res = await _netease.RefreshSongUrlDetailedAsync(playId, target);
        return (res.Url, false, string.IsNullOrEmpty(res.Url) ? ExplainUnavailable(res) : null,
            AudioQualityExtensions.FromApiLevel(res.Level));
    }

    internal static string ExplainUnavailable(NeteaseApiClient.SongUrlResolution result) =>
        result.FailureReason switch
        {
            NeteaseApiClient.SongUrlFailureReason.VipRequired when result.PreviewSeconds is > 0 =>
                $"仅可试听 {result.PreviewSeconds} 秒，未获得完整播放权限",
            NeteaseApiClient.SongUrlFailureReason.VipRequired => "仅提供试听，未获得完整播放权限",
            NeteaseApiClient.SongUrlFailureReason.RateLimitedOrRisk => "网易云音乐请求受限，请稍后再试",
            NeteaseApiClient.SongUrlFailureReason.NetworkOrPolicyError => "音频服务或网络连接异常，请稍后重试",
            _ => "网易云音乐未返回可播放地址，具体原因未确认"
        };

    private void PushLyricsPayload(TrackItem track)
    {
        if (!IsUiActivelyVisible)
        {
            _lyricsDirtyWhileHidden = true;
            return;
        }
        _lyricsDirtyWhileHidden = false;
        PostEvent("player.lyrics", new
        {
            trackKey = MakeTrackKey(track),
            lines = SerializeLyrics(_currentLyrics),
            chorus = _currentChorus is { } c ? new { startMs = c.StartMs, endMs = c.EndMs } : null,
            editorialColor = _currentEditorialColor,
            deepBaseColor = _currentDeepBaseColor,
            primaryColor = _currentPrimaryColor,
            secondaryColor = _currentSecondaryColor,
            accentColor = _currentAccentColor
        });
    }

    private async Task LoadTrackSidecarsAsync(TrackItem track)
    {
        if (!IsUiActivelyVisible && _desktopLyrics is not { IsVisible: true })
        {
            Interlocked.Increment(ref _sidecarVersion);
            _sidecarKey = null;
            _currentLyrics = [];
            _lyricCues = [];
            _activeLyricIndex = -1;
            _currentChorus = null;
            _currentCoverImage = null;
            _sidecarDeferredWhileHidden = true;
            // Even while hidden in tray, keep Windows Control Center SMTC artwork synced to the current track
            _ = PushSmtcArtworkOnlyAsync(track);
            return;
        }
        _sidecarDeferredWhileHidden = false;
        string key = MakeTrackKey(track);
        if (_sidecarKey == key) return;
        _sidecarKey = key;
        long version = Interlocked.Increment(ref _sidecarVersion);
        try
        {
            var selected = _settings.LyricMatches.GetValueOrDefault(LyricTools.Key(track) ?? "");
            bool online = _settings.MatchLocalLyricsOnline;
            long matchVersion = _matchVersion;
            var lyricTask = Task.Run(async () =>
            {
                if (selected != null)
                {
                    try
                    {
                        var lines = await FetchVersionAsync(selected);
                        if (lines.Count > 0) return lines;
                    }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
                }
                return await DefaultLyricsAsync(track, online);
            });

            var chorusTask = track.Source == MusicSource.Netease && track.Id > 0
                ? _netease.GetSongChorusAsync(track.Id)
                : Task.FromResult<(long, long)?>(null);

            var colorTask = Task.Run(() => ExtractEditorialColorAsync(track));

            await Task.WhenAll(lyricTask, chorusTask, colorTask);
            if (_disposed || version != Interlocked.Read(ref _sidecarVersion) || !SameTrack(_player.CurrentTrack, track)) return;

            if (matchVersion == _matchVersion || _timingTrack != key)
            {
                _unshiftedLyrics = lyricTask.Result;
                _timingTrack = key;
            }
            _currentLyrics = ApplyTiming(track);
            _lyricCues = LyricCues.Build(_currentLyrics);
            _activeLyricIndex = -1;
            _currentChorus = chorusTask.Result;
            var (edHex, deepHex, priHex, secHex, accHex) = colorTask.Result;
            _currentEditorialColor = edHex;
            _currentDeepBaseColor = deepHex;
            _currentPrimaryColor = priHex;
            _currentSecondaryColor = secHex;
            _currentAccentColor = accHex;

            _ = _dispatcher.BeginInvoke(() =>
            {
                if (version != Interlocked.Read(ref _sidecarVersion)) return;
                SyncLyricsSurfaceBackdrop();
                if (_desktopLyrics != null)
                {
                    if (_currentLyrics.Count > 0) _desktopLyrics.SetLyricsList(_currentLyrics, track);
                    else _desktopLyrics.SetTrackFallback(track, false, false);
                }
            });

            PushLyricsPayload(track);
            PushPlayerState();
        }
        catch (Exception ex)
        {
            if (version == Interlocked.Read(ref _sidecarVersion)) _sidecarKey = null;
            DiagnosticLogger.Warn("Sidecars", $"LoadTrackSidecars failed: {ex.Message}");
        }
    }

    private async Task<(string EditorialHex, string DeepBaseHex, string PrimaryHex, string SecondaryHex, string AccentHex)> ExtractEditorialColorAsync(TrackItem track)
    {
        try
        {
            byte[]? bytes = null;
            if (track.Source == MusicSource.Local)
            {
                bytes = LocalMusicMetadataReader.TryRead(track.ExternalId)?.Picture;
            }
            else
            {
                string cover = NormalizeCoverUrl(track.CoverUrl);
                if (string.IsNullOrEmpty(cover)) cover = NormalizeCoverUrl(track.ThumbCoverUrl);
                if (!string.IsNullOrEmpty(cover))
                {
                    // The same decoded image supplies taskbar artwork and the exact editorial palette.
                    bytes = await CoverHttp.GetByteArrayAsync(cover).ConfigureAwait(false);
                }
            }
            if (bytes is { Length: > 0 })
            {
                BitmapImage bmp = new();
                using (var ms = new MemoryStream(bytes))
                {
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 300;
                    bmp.StreamSource = ms;
                    bmp.EndInit();
                    bmp.Freeze();
                }
                if (SameTrack(_player.CurrentTrack, track))
                {
                    _currentCoverImage = bmp;
                    _ = _dispatcher.BeginInvoke(() => _taskbarPreview?.SetArtwork(track, bmp));
                    byte[]? smtcJpeg = EncodeJpegForSmtc(bmp);
                    if (smtcJpeg is { Length: > 0 } && _smtc != null)
                        _ = _smtc.UpdateThumbnailAsync(smtcJpeg);
                }
                var pal = ColorExtractor.Extract(bmp);
                return ($"#{pal.EditorialTone.R:X2}{pal.EditorialTone.G:X2}{pal.EditorialTone.B:X2}",
                        $"#{pal.DeepBase.R:X2}{pal.DeepBase.G:X2}{pal.DeepBase.B:X2}",
                        $"#{pal.Primary.R:X2}{pal.Primary.G:X2}{pal.Primary.B:X2}",
                        $"#{pal.Secondary.R:X2}{pal.Secondary.G:X2}{pal.Secondary.B:X2}",
                        $"#{pal.Accent.R:X2}{pal.Accent.G:X2}{pal.Accent.B:X2}");
            }
        }
        catch { }
        return (_currentEditorialColor, _currentDeepBaseColor, _currentPrimaryColor, _currentSecondaryColor, _currentAccentColor);
    }

    private static byte[]? EncodeJpegForSmtc(BitmapSource bmp)
    {
        try
        {
            var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private async Task PushSmtcArtworkOnlyAsync(TrackItem track)
    {
        if (_smtc == null || _disposed) return;
        try
        {
            byte[]? bytes = null;
            if (track.Source == MusicSource.Local)
            {
                bytes = LocalMusicMetadataReader.TryRead(track.ExternalId)?.Picture;
            }
            else
            {
                string cover = NormalizeCoverUrl(track.CoverUrl);
                if (string.IsNullOrEmpty(cover)) cover = NormalizeCoverUrl(track.ThumbCoverUrl);
                if (!string.IsNullOrEmpty(cover))
                {
                    if (cover.Contains("music.126.net", StringComparison.OrdinalIgnoreCase) && !cover.Contains('?'))
                        cover += "?param=300y300";
                    bytes = await CoverHttp.GetByteArrayAsync(cover).ConfigureAwait(false);
                }
            }
            if (bytes is not { Length: > 0 } || _disposed || !SameTrack(_player.CurrentTrack, track)) return;

            BitmapImage bmp = new();
            using (var ms = new MemoryStream(bytes))
            {
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 300;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
            }
            byte[]? smtcJpeg = EncodeJpegForSmtc(bmp);
            if (smtcJpeg is { Length: > 0 } && !_disposed && SameTrack(_player.CurrentTrack, track))
                await _smtc.UpdateThumbnailAsync(smtcJpeg).ConfigureAwait(false);
        }
        catch { }
    }

    private void UpdateActiveLyricLine(TimeSpan pos)
    {
        if (_currentLyrics.Count == 0) return;
        int idx = LyricCues.Find(_lyricCues, pos, _activeLyricIndex);
        if (idx != _activeLyricIndex)
        {
            _activeLyricIndex = idx;
            _desktopLyrics?.UpdateActiveLine(idx, idx >= 0 && idx < _currentLyrics.Count ? _currentLyrics[idx] : null);
        }
        if (_desktopLyrics is { IsVisible: true })
        {
            _desktopLyrics.UpdatePlaybackPosition(pos);
            _desktopLyrics.UpdateWords(idx >= 0 && idx < _currentLyrics.Count ? _currentLyrics[idx] : null,
                pos, _settings.DesktopLyricsWords, _settings.EnableWordByWordLyrics);
        }
    }

    // ─── Controls / Audio / Settings RPCs ───────────────────────────────────

    private object SetVolume(double vol)
    {
        _player.Volume = Math.Clamp(vol, 0, 1);
        _settings.Volume = _player.Volume;
        if (_player.Volume > 0 && _player.IsMuted)
        {
            _player.IsMuted = false;
            _settings.IsMuted = false;
        }
        AppSettingsService.SaveAsync(_settings);
        PushPlayerState();
        return new { volume = _player.Volume, isMuted = _player.IsMuted };
    }

    private object ToggleMute()
    {
        _player.IsMuted = !_player.IsMuted;
        _settings.IsMuted = _player.IsMuted;
        AppSettingsService.SaveAsync(_settings);
        PushPlayerState();
        return new { isMuted = _player.IsMuted };
    }

    private void CommitSettledMode()
    {
        if (!_modeSaveTimer.IsEnabled) return;
        var remaining = 1500 - Stopwatch.GetElapsedTime(_modeChangedAt).TotalMilliseconds;
        if (remaining > 0)
        {
            _modeSaveTimer.Interval = TimeSpan.FromMilliseconds(Math.Ceiling(remaining));
            return;
        }
        _modeSaveTimer.Stop();
        if (_player.Mode == PlayMode.Heartbeat) return;
        _globalPlayMode = _player.Mode;
        _settings.LastPlayMode = (int)_globalPlayMode;
        AppSettingsService.SaveAsync(_settings);
    }

    private object SetPlayMode(int mode)
    {
        if (mode is < 0 or > 2) return new { mode = (int)_player.Mode };
        CommitSettledMode();
        ++_heartbeatRequest;
        _heartbeatQueue = null;
        var next = (PlayMode)mode;
        bool wasHeartbeat = _player.Mode == PlayMode.Heartbeat;
        if (wasHeartbeat && _preHeartbeatQueue is { Count: > 0 })
        {
            var restoredQueue = _preHeartbeatQueue;
            long restoredLikedId = _preHeartbeatLikedId;
            string restoredSource = _preHeartbeatQueueSource;
            _preHeartbeatQueue = null;
            _preHeartbeatLikedId = 0;
            _preHeartbeatQueueSource = string.Empty;

            _player.RestoreQueueKeepingCurrentTrack(_player.CurrentTrack, restoredQueue, next, restoredLikedId);
            _currentQueueSource = restoredSource;

            if (_player.CurrentTrack is { } active)
            {
                ScheduleQueueSave(active);
            }
        }
        if (wasHeartbeat || _player.Mode != next || !_modeSaveTimer.IsEnabled)
        {
            _modeSaveTimer.Stop();
            _player.Mode = next;
            if (next != _globalPlayMode)
            {
                _modeChangedAt = Stopwatch.GetTimestamp();
                _modeSaveTimer.Interval = TimeSpan.FromMilliseconds(1500);
                _modeSaveTimer.Start();
            }
        }
        PushPlayerState();
        return new { mode };
    }

    private void ResetEmptyQueue()
    {
        Interlocked.Increment(ref _queueWriteVersion);
        Interlocked.Increment(ref _playRequestSeq);
        Interlocked.Increment(ref _sidecarVersion);
        ++_heartbeatRequest;
        ++_qualityRequest;
        _heartbeatQueue = _preHeartbeatQueue = null;
        _preHeartbeatLikedId = 0;
        _preHeartbeatQueueSource = _currentQueueSource = string.Empty;
        _isLoadingTrack = _hasLoadedAudio = false;
        _pendingResumeSec = _pendingResumeTrackId = 0;
        _nextQuality = null;
        StartTrialObservation();
        _player.ClearQueue();
        NotifyTrial();
        _player.Mode = _globalPlayMode;
        _sidecarKey = null;
        _currentLyrics = _unshiftedLyrics = [];
        _lyricCues = [];
        _timingTrack = null;
        _currentChorus = null;
        _activeLyricIndex = -1;
        _currentCoverImage = null;
        _lastSavedTrackKey = string.Empty;
        _settings.LastTrack = null;
        _settings.LastPositionSeconds = 0;
        _taskbarPreview?.ClearTrack();
        _smtc?.ClearMetadata();
        _desktopLyrics?.SetTrackFallback(new TrackItem(), false, false);
        PostEvent("player.lyrics", new { lines = Array.Empty<object>() });
        PushPosition(TimeSpan.Zero, TimeSpan.Zero, immediate: true);
        PushPlayerState();
        AppSettingsService.SaveAsync(_settings);
        try { lock (_queueWriteGate) AppSettingsService.ClearLastQueue(); }
        catch (Exception) { PushToast("待播清单已清空，但本地队列文件未能删除。", "error"); }
    }

    private async Task<object> EditQueueAsync(JsonObject p)
    {
        string action = GetStr(p, "action");
        int from = GetInt(p, "from", -1), to = GetInt(p, "to", -1);
        bool Matches(int index, string key) => (uint)index < _player.Queue.Count &&
            SameTrack(_player.Queue[index], DeserializeTrack(p[key]?.AsObject()));
        if (action == "clear" && GetInt(p, "count", -1) == _player.Queue.Count && Matches(0, "track"))
            ResetEmptyQueue();
        else if (action == "move" && Matches(from, "track") && Matches(to, "target"))
            _player.MoveQueuedTrack(from, to);
        else if (action == "remove" && Matches(from, "track"))
        {
            var removed = _player.RemoveFromQueue(_player.Queue[from]);
            if (_player.Queue.Count == 0) ResetEmptyQueue();
            else if (removed.NextToPlay is { } next) await PlayResolvedTrackAsync(next, null);
        }
        else PushToast("待播清单已变化，请重新操作。");
        if (_player.CurrentTrack is { } active) ScheduleQueueSave(active);
        return _player.Queue.Select(SerializeTrack).ToList();
    }

    private object InsertNextRpc(JsonObject p)
    {
        var track = DeserializeTrack(p["track"]?.AsObject());
        if (track == null) return new { ok = false };
        bool ok = _player.InsertNext(track);
        if (ok && _player.CurrentTrack is { } current) ScheduleQueueSave(current);
        if (ok) PushToast($"已添加到下一首播放：{track.Name}", "info");
        return new { ok };
    }

    private async Task<object> SetQualityRpcAsync(int qVal)
    {
        var source = _activeSource;
        await SetQualityForSourceRpcAsync(source.ToString(), qVal);
        return new { quality = (int)TargetQuality(source) };
    }

    private async Task<object> ToggleLikeRpcAsync(JsonObject p)
    {
        var track = DeserializeTrack(p["track"]?.AsObject()) ?? _player.CurrentTrack;
        if (track == null || track.Source == MusicSource.Local) return new { ok = false, isLiked = false };

        bool targetLike = p["like"] != null ? GetBool(p, "like") : !IsTrackLiked(track);
        bool ok;
        if (track.Source == MusicSource.QQ)
        {
            ok = await _qq.SetSongLikedAsync(track.Id, 0, targetLike);
            if (ok)
            {
                if (targetLike) _qqLikedKeys.Add(MakeTrackKey(track));
                else _qqLikedKeys.Remove(MakeTrackKey(track));
                foreach (var k in _playlistTrackCache.Keys.Where(k => k.EndsWith("_201", StringComparison.OrdinalIgnoreCase)).ToList())
                    _playlistTrackCache.Remove(k);
            }
        }
        else
        {
            ok = await _netease.ToggleLikeSongAsync(track.Id, targetLike);
            if (ok)
            {
                if (targetLike) _neteaseLikedIds.Add(track.Id);
                else _neteaseLikedIds.Remove(track.Id);
            }
        }

        if (ok && SameTrack(_player.CurrentTrack, track))
        {
            _player.CurrentTrack!.IsLiked = targetLike;
            PushPlayerState();
        }
        return new { ok, isLiked = ok ? targetLike : IsTrackLiked(track) };
    }

    private object GetAudioDevicesDto() =>
        _player.GetOutputDevices().Select(d => new { index = d.Index, name = d.Name, isDefault = d.IsDefault, isCurrent = d.IsCurrent }).ToList();

    private object SwitchAudioDevice(int index, string name)
    {
        _settings.PreferredAudioDeviceName = index < 0 ? string.Empty : name;
        bool ok = _player.SwitchOutputDevice(index, name);
        AppSettingsService.SaveAsync(_settings);
        PushPlayerState();
        return new { ok, devices = GetAudioDevicesDto() };
    }

    private object SetExclusiveModeRpc(bool enabled)
    {
        bool ok = _player.SetExclusiveMode(enabled, out string? error);
        _settings.AudioExclusiveMode = ok && enabled;
        AppSettingsService.SaveAsync(_settings);
        PushPlayerState();
        if (!ok && !string.IsNullOrEmpty(error)) PushToast(error, "warn");
        return new { ok, enabled = _settings.AudioExclusiveMode, error };
    }

    private object SetEqualizerRpc(JsonObject p)
    {
        bool enabled = GetBool(p, "enabled");
        string preset = GetStr(p, "preset");
        double[] bands = _settings.EqBands;
        if (p["bands"] is JsonArray arr && arr.Count == AudioEqualizerDsp.BandCount)
            bands = arr.Select(x => x?.GetValue<double>() ?? 0).ToArray();

        _settings.EqEnabled = enabled;
        if (!string.IsNullOrEmpty(preset)) _settings.EqPreset = preset;
        _settings.EqBands = bands;
        _player.ConfigureEqualizer(enabled, bands);
        AppSettingsService.SaveAsync(_settings);
        PushPlayerState();
        return new { ok = true };
    }

    private object SetSpatialRpc(JsonObject p)
    {
        string modeStr = GetStr(p, "mode");
        var mode = Enum.TryParse<SpatialAudioMode>(modeStr, true, out var m) ? m : SpatialAudioMode.Off;
        double depth = p["depth"] != null ? GetDouble(p, "depth") : _settings.SpatialDepth;
        double clarity = p["clarity"] != null ? GetDouble(p, "clarity") : _settings.SpatialClarity;
        bool loudness = p["loudnessNorm"] != null ? GetBool(p, "loudnessNorm") : _settings.LoudnessNormEnabled;

        _settings.SpatialAudioMode = mode.ToString();
        _settings.SpatialDepth = depth;
        _settings.SpatialClarity = clarity;
        _settings.LoudnessNormEnabled = loudness;
        _player.ConfigureSpatialAndLoudness(mode, _settings.SpatialOrbitSpeed, depth, loudness, clarity);
        AppSettingsService.SaveAsync(_settings);
        PushPlayerState();
        return new { ok = true };
    }

    private object UpdateSettingsRpc(JsonObject p)
    {
        if (p["neteaseTrialReminder"] != null || p["qqTrialReminder"] != null || p["recheckTrialAccess"] != null)
            UpdateTrialSettings(p);
        bool hotkeysTouched = false;
        if (p["themePreset"] != null)
        {
            _settings.ThemePreset = GetStr(p, "themePreset");
            _ = _dispatcher.BeginInvoke(() => _window.UpdateThemeSurface(IsDarkTheme));
        }
        if (p["glassIntensity"] != null) _settings.GlassIntensity = GetStr(p, "glassIntensity");
        if (p["glassOpacity"] != null) _settings.GlassOpacity = Math.Clamp(GetDouble(p, "glassOpacity"), 0.2, 1.0);
        if (p["crystalGlassMode"] != null) _settings.CrystalGlassMode = GetBool(p, "crystalGlassMode");
        if (p["coverAmbientOnHome"] != null) _settings.CoverAmbientOnHome = GetBool(p, "coverAmbientOnHome");
        if (p["lyricsBackgroundStyle"] != null)
        {
            _settings.LyricsBackgroundStyle = GetStr(p, "lyricsBackgroundStyle");
            _settings.LyricsBgStyleUserCustomized = true;
            _ = _dispatcher.BeginInvoke(SyncLyricsSurfaceBackdrop);
        }
        if (p["enableLyricBlur"] != null) _settings.EnableLyricBlur = GetBool(p, "enableLyricBlur");
        if (p["enableCoverRhythm"] != null) _settings.EnableCoverRhythm = GetBool(p, "enableCoverRhythm");
        if (p["recheckLogin"] != null)
        {
            _settings.RecheckLogin = GetBool(p, "recheckLogin");
            ConfigureSessionChecks();
        }
        if (p["lyricsPerformance"] != null)
        {
            _settings.LyricsPerformance = Math.Clamp(GetInt(p, "lyricsPerformance"), 0, 4);
            RefreshVisualBudget();
            SyncSpectrumTimer();
        }
        if (p["enableLyricsVisualizer"] != null)
        {
            _settings.EnableLyricsVisualizer = GetBool(p, "enableLyricsVisualizer");
            _ = _dispatcher.BeginInvoke(SyncSpectrumTimer);
        }
        if (p["showLyricsTranslation"] != null)
        {
            _settings.ShowLyricsTranslation = GetBool(p, "showLyricsTranslation");
            _ = _dispatcher.BeginInvoke(() => _desktopLyrics?.SetTranslationState(_settings.ShowLyricsTranslation, _currentLyrics.Any(l => l.HasTranslation)));
        }
        if (p["showLyricsRomaji"] != null)
        {
            _settings.ShowLyricsRomaji = GetBool(p, "showLyricsRomaji");
            _ = _dispatcher.BeginInvoke(() => _desktopLyrics?.SetRomajiState(_settings.ShowLyricsRomaji, _currentLyrics.Any(l => l.HasRomaji)));
        }
        if (p["enableWordByWordLyrics"] != null)
        {
            _settings.EnableWordByWordLyrics = GetBool(p, "enableWordByWordLyrics");

        }
        if (p["autoHideImmersiveControls"] != null) _settings.AutoHideImmersiveControls = GetBool(p, "autoHideImmersiveControls");
        if (p["autoHideOnCoverFocusPage"] != null) _settings.AutoHideOnCoverFocusPage = GetBool(p, "autoHideOnCoverFocusPage");
        if (p["pauseFadeMs"] != null)
        {
            _settings.PauseFadeMs = Math.Clamp(GetInt(p, "pauseFadeMs"), 0, 2000);
            _player.PauseFadeMs = _settings.PauseFadeMs;
        }
        if (p["autoDeviceAudioProfile"] != null) _settings.AutoDeviceAudioProfile = GetBool(p, "autoDeviceAudioProfile");
        if (p["taskbarCoverPreview"] != null)
        {
            _settings.TaskbarCoverPreview = GetBool(p, "taskbarCoverPreview");
            _ = _dispatcher.BeginInvoke(() => _taskbarPreview?.SetCoverPreviewEnabled(_settings.TaskbarCoverPreview));
        }
        if (p["desktopLyricsOnMinimize"] != null) _settings.DesktopLyricsOnMinimize = GetBool(p, "desktopLyricsOnMinimize");
        if (p["desktopLyricsClickThrough"] != null)
        {
            _settings.DesktopLyricsClickThrough = GetBool(p, "desktopLyricsClickThrough");
            _ = _dispatcher.BeginInvoke(() => _desktopLyrics?.SetClickThrough(_settings.DesktopLyricsClickThrough));
        }
        if (p["desktopLyricsTopmost"] != null)
        {
            _settings.DesktopLyricsTopmost = GetBool(p, "desktopLyricsTopmost");
            _ = _dispatcher.BeginInvoke(() => _desktopLyrics?.SetTopmost(_settings.DesktopLyricsTopmost));
        }
        if (p["desktopLyricsImmersiveFade"] != null)
        {
            _settings.DesktopLyricsImmersiveFade = GetBool(p, "desktopLyricsImmersiveFade");
            _ = _dispatcher.BeginInvoke(() => _desktopLyrics?.SetImmersiveFade(_settings.DesktopLyricsImmersiveFade));
        }
        if (p["desktopLyricsWords"] != null)
            _settings.DesktopLyricsWords = GetStr(p, "desktopLyricsWords") switch
            {
                "Follow" or "Smart" or "Timed" => GetStr(p, "desktopLyricsWords"),
                _ => "Line"
            };
        if (p["desktopLyricsGameMode"] != null)
        {
            _settings.DesktopLyricsGameMode = GetBool(p, "desktopLyricsGameMode");
            if (_desktopLyrics is { } win)
            {
                ApplyDesktopLyricsSavedConfig(win);
                if (win.IsVisible)
                {
                    AttachDesktopLyrics(win);
                    OnDesktopLyricsShown();
                }
            }
        }
        if (p["desktopLyricsVisible"] != null)
        {
            bool show = GetBool(p, "desktopLyricsVisible");
            _window.SetDesktopLyricsVisible(show);
        }
        if (p["enableGlobalHotkeys"] != null) { _settings.EnableGlobalHotkeys = GetBool(p, "enableGlobalHotkeys"); hotkeysTouched = true; }
        if (p["hotkeyPlayPause"] != null) { _settings.HotkeyPlayPause = GetStr(p, "hotkeyPlayPause"); hotkeysTouched = true; }
        if (p["hotkeyNext"] != null) { _settings.HotkeyNext = GetStr(p, "hotkeyNext"); hotkeysTouched = true; }
        if (p["hotkeyPrev"] != null) { _settings.HotkeyPrev = GetStr(p, "hotkeyPrev"); hotkeysTouched = true; }
        if (p["hotkeyVolUp"] != null) { _settings.HotkeyVolUp = GetStr(p, "hotkeyVolUp"); hotkeysTouched = true; }
        if (p["hotkeyVolDown"] != null) { _settings.HotkeyVolDown = GetStr(p, "hotkeyVolDown"); hotkeysTouched = true; }

        if (hotkeysTouched)
        {
            _ = _dispatcher.BeginInvoke(() =>
            {
                var failed = _hotkeys?.ApplySettings(_settings);
                if (failed is { Count: > 0 })
                    PushToast($"以下快捷键被占用：{string.Join("、", failed)}", "warn");
            });
        }

        AppSettingsService.SaveAsync(_settings);
        var dto = BuildSettingsDto();
        PostEvent("settings.updated", dto);
        return dto;
    }

    private async Task<object> SetQualityForSourceRpcAsync(string source, int qVal)
    {
        var platform = source.Equals("QQ", StringComparison.OrdinalIgnoreCase) ? MusicSource.QQ : MusicSource.Netease;
        var q = (AudioQuality)Math.Clamp(qVal, 0, 8);
        SaveTarget(platform, q);
        var cur = _player.CurrentTrack;
        if (cur != null && cur.Source == platform && cur.CloudSongId <= 0 && _player.IsPlaying)
        {
            long request = ++_qualityRequest;
            long play = _playRequestSeq;
            bool Valid() => request == _qualityRequest && play == _playRequestSeq && !_disposed &&
                SameTrack(cur, _player.CurrentTrack) && TargetQuality(platform) == q;
            var (url, isLocal, _, actual) = await ResolvePlayableUrlAsync(cur, q);
            if (!string.IsNullOrEmpty(url) && Valid() && _player.IsPlaying)
            {
                bool ok = await await _dispatcher.InvokeAsync(() => Valid() && _player.IsPlaying
                    ? _player.SwitchQualityKeepingPositionAsync(cur, url, _player.Position, true, isLocal, Valid)
                    : Task.FromResult(false));
                if (ok && Valid()) RecordQuality(cur, q, actual);
            }
        }
        PushPlayerState();
        return BuildSettingsDto();
    }

    private object ResetHotkeysRpc()
    {
        _settings.HotkeyPlayPause = "Ctrl+Shift+Space";
        _settings.HotkeyNext = "Ctrl+Shift+Right";
        _settings.HotkeyPrev = "Ctrl+Shift+Left";
        _settings.HotkeyVolUp = "Ctrl+Shift+Up";
        _settings.HotkeyVolDown = "Ctrl+Shift+Down";
        _ = _dispatcher.BeginInvoke(() => _hotkeys?.ApplySettings(_settings));
        AppSettingsService.SaveAsync(_settings);
        var dto = BuildSettingsDto();
        PostEvent("settings.updated", dto);
        PushToast("已恢复默认全局快捷键", "info");
        return dto;
    }

    private object BuildSystemInfoDto()
    {
        double memMb = Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1);
        long cacheBytes = 0;
        try
        {
            string cacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CloudLitePlayer", "cache");
            if (Directory.Exists(cacheDir))
                cacheBytes += Directory.EnumerateFiles(cacheDir, "*", SearchOption.AllDirectories).Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });

        }
        catch { }

        string root = AppSettingsService.ActiveAudioTempCacheDir;
        var netease = StreamTempStore.Inspect(root, MusicSource.Netease);
        var qq = StreamTempStore.Inspect(root, MusicSource.QQ);
        cacheBytes += netease.Bytes + qq.Bytes;

        string sleepText = _sleepChoice switch
        {
            0 => "未开启",
            4 => "当前曲目播完后暂停",
            _ when _sleepDeadlineUtc != null => $"剩余 {Math.Max(1, (int)Math.Ceiling((_sleepDeadlineUtc.Value - DateTime.UtcNow).TotalMinutes))} 分钟",
            _ => "未开启"
        };

        return new
        {
            memoryMb = memMb,
            diskCacheMb = Math.Round(cacheBytes / (1024.0 * 1024.0), 1),
            neteaseStreamsMb = Math.Round(netease.Bytes / 1048576d, 2),
            qqStreamsMb = Math.Round(qq.Bytes / 1048576d, 2),
            tempCacheDir = AppSettingsService.ActiveAudioTempCacheDir,
            launchAtStartup = AppSettingsService.IsLaunchAtStartupEnabled(),
            launchAtStartupSilent = AppSettingsService.IsLaunchAtStartupSilent(),
            sleepChoice = _sleepChoice,
            sleepStatusText = sleepText
        };
    }

    private object FreeMemoryNowRpc()
    {
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        try { SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, (IntPtr)(-1), (IntPtr)(-1)); } catch { }
        PushToast("已释放闲置内存", "info");
        return BuildSystemInfoDto();
    }

    private object ClearCacheNowRpc()
    {
        try
        {
            AppSettingsService.CleanupAllStreamTempFiles(_settings.CustomTempCacheDir);
            string cacheDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CloudLitePlayer", "cache");
            if (Directory.Exists(cacheDir))
            {
                foreach (var f in Directory.EnumerateFiles(cacheDir, "*", SearchOption.AllDirectories))
                {
                    try { File.Delete(f); } catch { }
                }
            }
        }
        catch { }
        PushToast("磁盘缓存与闲置临时文件已清理", "info");
        return BuildSystemInfoDto();
    }

    private object OpenDataDirRpc()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CloudLitePlayer");
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        return new { ok = true };
    }

    private object ChangeTempDirRpc() => DoOnUi<object>(() =>
    {
        var dlg = new OpenFolderDialog { Title = "选择临时音频缓冲目录" };
        if (dlg.ShowDialog(_window) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _settings.CustomTempCacheDir = dlg.FolderName;
            AppSettingsService.SetActiveAudioTempCacheDir(dlg.FolderName);
            AppSettingsService.SaveAsync(_settings);
            PushToast("已更新临时缓冲目录", "info");
        }
        return BuildSystemInfoDto();
    });

    private object ResetTempDirRpc()
    {
        _settings.CustomTempCacheDir = string.Empty;
        AppSettingsService.SetActiveAudioTempCacheDir(null);
        AppSettingsService.SaveAsync(_settings);
        PushToast("已恢复默认临时缓冲目录", "info");
        return BuildSystemInfoDto();
    }

    private object SetStartupRpc(bool enabled, bool silent)
    {
        bool ok = AppSettingsService.SetLaunchAtStartup(enabled, silent);
        if (!ok) PushToast("更新开机自启失败", "warn");
        return BuildSystemInfoDto();
    }

    private async Task<object> CheckUpdateRpcAsync()
    {
        var info = await AppUpdateService.CheckLatestReleaseAsync();
        return new
        {
            hasUpdate = info.HasUpdate,
            currentVersion = info.CurrentVersion,
            latestVersion = info.LatestVersion,
            releasePageUrl = info.ReleasePageUrl
        };
    }

    private static object OpenExternalUrlRpc(string url)
    {
        if (!string.IsNullOrWhiteSpace(url) && (url.StartsWith("https://") || url.StartsWith("http://")))
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        return new { ok = true };
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    // ─── Helpers & Serialization ────────────────────────────────────────────

    private void PushPlayerState()
    {
        if (!IsUiActivelyVisible) return;
        PostEvent("player.state", BuildPlayerStateDto());
    }

    private void PushLibraryUpdated()
    {
        if (_trials.Count > 0) NotifyTrial();
        PostEvent("library.updated", new
        {
            activeSource = _activeSource.ToString(),
            accounts = BuildAccountsDto(),
            playlists = GetActivePlaylists().Select(SerializePlaylist).ToList(),
            collectedAlbums = _collectedAlbums.Select(SerializeAlbum).ToList(),
            settings = BuildSettingsDto()
        });
    }

    private void PushToast(string message, string kind = "info") =>
        PostEvent("toast", new { message, kind });

    private void PostEvent(string evt, object data)
    {
        if (!IsUiActivelyVisible && evt is "player.state" or "player.position" or "player.lyrics" or "player.spectrum" or "toast")
            return;
        PostRaw(new { @event = evt, data });
    }

    private void PostRaw(object payload)
    {
        var web = _webView;
        if (web == null || _disposed) return;
        string json = JsonSerializer.Serialize(payload, JsonOpts);
        if (_dispatcher.CheckAccess())
        {
            try { web.PostWebMessageAsJson(json); } catch { }
        }
        else
        {
            _ = _dispatcher.BeginInvoke(() => { try { _webView?.PostWebMessageAsJson(json); } catch { } });
        }
    }

    private T DoOnUi<T>(Func<T> action) => _dispatcher.CheckAccess() ? action() : _dispatcher.Invoke(action);

    private List<PlaylistItem> GetActivePlaylists() => _activeSource == MusicSource.QQ ? _qqPlaylists : _neteasePlaylists;

    private object BuildAccountsDto() => new
    {
        netease = new
        {
            isLoggedIn = _neteaseProfile.IsLoggedIn,
            userId = _neteaseProfile.UserId,
            nickname = _neteaseProfile.Nickname,
            avatarUrl = NormalizeCoverUrl(_neteaseProfile.AvatarUrl),
            isVip = HasVip(MusicSource.Netease),
            isSvip = HasSvip(MusicSource.Netease),
            vipLabel = _neteaseProfile.VipDisplayLabel
        },
        qq = new
        {
            isLoggedIn = _qq.HasCookie && !string.IsNullOrWhiteSpace(_qq.Nickname),
            nickname = _qq.Nickname,
            avatarUrl = NormalizeCoverUrl(_qq.AvatarUrl),
            isVip = HasVip(MusicSource.QQ),
            isSvip = HasSvip(MusicSource.QQ),
            vipLabel = _qq.VipLabel
        }
    };

    private object BuildSettingsDto() => new
    {
        neteaseTrialReminder = _settings.NeteaseTrialReminder,
        qqTrialReminder = _settings.QqTrialReminder,
        recheckTrialAccess = _settings.RecheckTrialAccess,
        themePreset = _settings.ThemePreset,
        isDark = IsDarkTheme,
        glassIntensity = _settings.GlassIntensity,
        glassOpacity = _settings.GlassOpacity,
        crystalGlassMode = _settings.CrystalGlassMode,
        coverAmbientOnHome = _settings.CoverAmbientOnHome,
        lyricsBackgroundStyle = _settings.LyricsBackgroundStyle,
        enableLyricBlur = _settings.EnableLyricBlur,
        enableCoverRhythm = _settings.EnableCoverRhythm,
        lyricsPerformance = _settings.LyricsPerformance,
        rhythmHz = _budget.RhythmHz,
        flowHz = _budget.FlowHz,
        enableLyricsVisualizer = _settings.EnableLyricsVisualizer,
        showLyricsTranslation = _settings.ShowLyricsTranslation,
        showLyricsRomaji = _settings.ShowLyricsRomaji,
        enableWordByWordLyrics = _settings.EnableWordByWordLyrics,
        autoHideImmersiveControls = _settings.AutoHideImmersiveControls,
        autoHideOnCoverFocusPage = _settings.AutoHideOnCoverFocusPage,
        pauseFadeMs = _settings.PauseFadeMs,
        autoDeviceAudioProfile = _settings.AutoDeviceAudioProfile,
        taskbarCoverPreview = _settings.TaskbarCoverPreview,
        quality = (int)(_activeSource == MusicSource.QQ ? _settings.QQQuality : _settings.Quality),
        neteaseQuality = (int)_settings.Quality,
        qqQuality = (int)_settings.QQQuality,
        eqEnabled = _settings.EqEnabled,
        eqPreset = _settings.EqPreset,
        eqBands = _settings.EqBands,
        spatialMode = _settings.SpatialAudioMode,
        spatialDepth = _settings.SpatialDepth,
        spatialClarity = _settings.SpatialClarity,
        loudnessNormEnabled = _settings.LoudnessNormEnabled,
        exclusiveMode = _settings.AudioExclusiveMode,
        desktopLyricsWords = _settings.DesktopLyricsWords,
        desktopLyricsGameMode = _settings.DesktopLyricsGameMode,
        recheckLogin = _settings.RecheckLogin,
        desktopLyricsVisible = _desktopLyrics is { IsVisible: true },
        desktopLyricsOnMinimize = _settings.DesktopLyricsOnMinimize == true,
        desktopLyricsClickThrough = _settings.DesktopLyricsClickThrough,
        desktopLyricsTopmost = _settings.DesktopLyricsTopmost,
        desktopLyricsImmersiveFade = _settings.DesktopLyricsImmersiveFade,
        enableGlobalHotkeys = _settings.EnableGlobalHotkeys,
        hotkeyPlayPause = _settings.HotkeyPlayPause,
        hotkeyNext = _settings.HotkeyNext,
        hotkeyPrev = _settings.HotkeyPrev,
        hotkeyVolUp = _settings.HotkeyVolUp,
        hotkeyVolDown = _settings.HotkeyVolDown
    };

    private object BuildPlayerStateDto()
    {
        var status = _player.GetAudioEngineStatus();
        var track = _player.CurrentTrack;
        if (track != null) SyncTrackLikedFlag(track);
        var q = track != null && _actualQuality is { } actual && actual.Key == MakeTrackKey(track)
            ? actual.Value : TargetQuality(track?.Source ?? _activeSource);
        long posMs = _hasLoadedAudio
            ? (long)_player.Position.TotalMilliseconds
            : (track != null && _pendingResumeTrackId == track.Id && _pendingResumeSec > 0 ? (long)(_pendingResumeSec * 1000) : 0);
        return new
        {
            isPlaying = _player.IsPlaying && !_player.IsFadingOut,
            isLoading = _isLoadingTrack,
            clientPlayId = _clientPlayId,
            canUseHeartbeat = CanUseHeartbeatMode(track),
            queueSource = _currentQueueSource,
            track = track != null ? SerializeTrack(track) : null,
            positionMs = posMs,
            durationMs = (long)(_player.Duration.TotalMilliseconds > 0 ? _player.Duration.TotalMilliseconds : (track?.DurationMs ?? 0)),
            volume = _player.Volume,
            isMuted = _player.IsMuted,
            playMode = (int)_player.Mode,
            quality = (int)q,
            qualityBadge = q.ToBadgeText(track?.Source ?? _activeSource),
            editorialColor = _currentEditorialColor,
            deepBaseColor = _currentDeepBaseColor,
            primaryColor = _currentPrimaryColor,
            secondaryColor = _currentSecondaryColor,
            accentColor = _currentAccentColor,
            chorus = _currentChorus is { } c ? new { startMs = c.StartMs, endMs = c.EndMs } : null,
            audioStatus = new
            {
                summary = status.FormatSummary(),
                isExclusive = status.IsExclusiveActive,
                sampleRate = status.OutputSampleRate,
                trackSampleRate = status.TrackSampleRate,
                deviceName = status.DeviceName,
                anyDsp = status.AnyDspActive
            }
        };
    }

    private object SerializeTrack(TrackItem t)
    {
        SyncTrackLikedFlag(t);
        return new
        {
            id = t.Id,
            cloudSongId = t.CloudSongId,
            source = t.Source.ToString(),
            externalId = t.ExternalId,
            mediaMid = t.MediaMid,
            name = t.Name,
            artistList = t.ArtistList.Select(a => new
            {
                id = a.Id, externalId = a.ExternalId, name = a.Name, source = t.Source.ToString()
            }).ToArray(),
            artists = t.Artists,
            primaryArtistId = t.PrimaryArtistId,
            externalArtistId = t.ExternalArtistId,
            albumId = t.AlbumId,
            externalAlbumId = t.ExternalAlbumId,
            album = t.Album,
            coverUrl = NormalizeCoverUrl(t.CoverUrl),
            thumbCoverUrl = NormalizeCoverUrl(t.ThumbCoverUrl),
            durationMs = t.DurationMs,
            durationText = t.DurationText,
            fee = t.Fee,
            index = t.Index,
            isLiked = t.IsLiked
        };
    }

    private static TrackItem? DeserializeTrack(JsonObject? o)
    {
        if (o == null) return null;
        string src = GetStr(o, "source");
        var source = src.Equals("QQ", StringComparison.OrdinalIgnoreCase) ? MusicSource.QQ
            : src.Equals("Local", StringComparison.OrdinalIgnoreCase) ? MusicSource.Local
            : MusicSource.Netease;
        return new TrackItem
        {
            Id = GetLong(o, "id"),
            CloudSongId = GetLong(o, "cloudSongId"),
            Source = source,
            ExternalId = GetStr(o, "externalId"),
            MediaMid = GetStr(o, "mediaMid"),
            Name = GetStr(o, "name"),
            Artists = GetStr(o, "artists"),
            ArtistList = o["artistList"] is JsonArray list
                ? list.OfType<JsonObject>().Select((a, i) => new ArtistRef
                {
                    Id = GetLong(a, "id"), ExternalId = GetStr(a, "externalId"),
                    Name = GetStr(a, "name"), Source = source, HasTrailingSeparator = i + 1 < list.Count
                }).ToList() : [],
            PrimaryArtistId = GetLong(o, "primaryArtistId"),
            ExternalArtistId = GetStr(o, "externalArtistId"),
            AlbumId = GetLong(o, "albumId"),
            ExternalAlbumId = GetStr(o, "externalAlbumId"),
            Album = GetStr(o, "album"),
            CoverUrl = GetStr(o, "coverUrl"),
            DurationMs = GetLong(o, "durationMs"),
            Fee = GetInt(o, "fee"),
            IsLiked = GetBool(o, "isLiked")
        };
    }

    private object SerializePlaylist(PlaylistItem pl) => new
    {
        id = pl.Id,
        externalId = pl.ExternalId,
        externalKind = pl.ExternalKind,
        source = pl.Source.ToString(),
        name = pl.Name,
        coverUrl = NormalizeCoverUrl(pl.CoverUrl),
        thumbCoverUrl = NormalizeCoverUrl(pl.ThumbCoverUrl),
        trackCount = pl.TrackCount,
        playCountText = pl.PlayCountText,
        creatorName = pl.CreatorName,
        description = pl.Description,
        isMine = pl.IsMine,
        isLikedPlaylist = LikedOrigin(pl) != 0
    };

    private static object SerializeAlbum(AlbumItem al) => new
    {
        id = al.Id,
        externalId = al.ExternalId,
        source = al.Source.ToString(),
        name = al.Name,
        artistName = al.ArtistName,
        coverUrl = NormalizeCoverUrl(al.CoverUrl),
        size = al.Size,
        yearText = al.YearText,
        dateText = al.DateText,
        publishTimeMs = al.PublishTimeMs
    };

    private static object SerializeArtistSuggestion(ArtistSuggestion a) => new
    {
        id = a.Id,
        externalId = a.ExternalId,
        source = a.Source.ToString(),
        name = a.Name,
        avatarUrl = NormalizeCoverUrl(a.AvatarUrl)
    };

    private static List<object> SerializeLyrics(IReadOnlyList<LyricLine> lines)
    {
        var cues = LyricCues.Build(lines);
        return lines.Select((l, i) => (object)new
        {
            cueMs = (long)cues[i].TotalMilliseconds,
            timeMs = (long)l.Time.TotalMilliseconds,
            durationMs = (long)l.Duration.TotalMilliseconds,
            text = l.Text,
            translation = l.Translation,
            romaji = l.Romaji,
            hasTimedWords = l.HasTimedWords,
            words = l.Words.Select(w => new
            {
                startMs = (long)w.Start.TotalMilliseconds,
                durationMs = (long)w.Duration.TotalMilliseconds,
                text = w.Text
            }).ToList()
        }).ToList();
    }

    private void IndexTracks(List<TrackItem> tracks)
    {
        for (int i = 0; i < tracks.Count; i++)
        {
            tracks[i].Index = i + 1;
            SyncTrackLikedFlag(tracks[i]);
        }
    }

    private bool IsTrackLiked(TrackItem t) => t.Source switch
    {
        MusicSource.Netease => _neteaseLikedIds.Contains(t.Id),
        MusicSource.QQ => _qqLikedKeys.Contains(MakeTrackKey(t)),
        _ => false
    };

    private void SyncTrackLikedFlag(TrackItem t) => t.IsLiked = IsTrackLiked(t);

    private readonly object _queueWriteGate = new();
    private long _queueWriteVersion;

    private void ScheduleQueueSave(TrackItem active)
    {
        long version = Interlocked.Increment(ref _queueWriteVersion);
        var tracks = AppSettingsService.CaptureQueue(_player.Queue, active.Id, active.Source);
        long origin = _player.LikedPlaylistId;
        string title = _currentQueueSource;
        _ = Task.Run(async () =>
        {
            await Task.Delay(150).ConfigureAwait(false);
            lock (_queueWriteGate)
            {
                if (_disposed || version != Interlocked.Read(ref _queueWriteVersion)) return;
                AppSettingsService.SaveLastQueue(active.Source.ToString(), tracks, active.Id, origin, title, active.Source);
            }
        });
    }

    private void SaveLastTrackSnapshot(TrackItem track)
    {
        string key = MakeTrackKey(track);
        if (key == _lastSavedTrackKey) return;
        _lastSavedTrackKey = key;
        _settings.LastTrack = SavedTrackSnapshot.FromTrack(track);
        AppSettingsService.SaveAsync(_settings);
    }

    private static TrackItem ToTrackFromSnapshot(SavedTrackSnapshot s) => new()
    {
        Id = s.Id,
        CloudSongId = s.CloudSongId,
        Source = s.Source,
        ExternalId = s.ExternalId,
        MediaMid = s.MediaMid,
        Name = s.Name,
        Artists = s.Artists,
        PrimaryArtistId = s.PrimaryArtistId,
        PrimaryArtistName = s.PrimaryArtistName,
        ExternalArtistId = s.ExternalArtistId,
        ExternalAlbumId = s.ExternalAlbumId,
        AlbumId = s.AlbumId,
        Album = s.Album,
        CoverUrl = s.CoverUrl,
        DurationMs = s.DurationMs,
        Fee = s.Fee,
        IsLiked = s.IsLiked
    };

    private static string NormalizeCoverUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim();
        if (s.StartsWith("embedded:", StringComparison.Ordinal))
            return "https://localart.puretune.local/?path=" + Uri.EscapeDataString(s[9..]);
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return "https://" + s[7..];
        return s;
    }

    private static string MakeTrackKey(TrackItem t) => $"{t.Source}:{t.Id}:{t.ExternalId}";

    private static bool SameTrack(TrackItem? a, TrackItem? b) =>
        a != null && b != null && a.Source == b.Source && a.Id == b.Id && string.Equals(a.ExternalId, b.ExternalId, StringComparison.Ordinal);

    private static bool IsDarkPreset(string? preset) =>
        string.Equals(preset, "Carbon", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(preset, "PureBlack", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(preset, "Dynamic", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(preset, "Obsidian", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(preset, "MidnightIndigo", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(preset, "VelvetRose", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(preset, "Dark", StringComparison.OrdinalIgnoreCase);

    private static string GetStr(JsonObject o, string k) => o[k]?.GetValue<string>() ?? string.Empty;
    private static int GetInt(JsonObject o, string k, int fallback = 0) => o[k] != null ? (int)Math.Round(o[k]!.GetValue<double>()) : fallback;
    private static long GetLong(JsonObject o, string k) => o[k] != null ? o[k]!.GetValue<long>() : 0;
    private static double GetDouble(JsonObject o, string k) => o[k] != null ? o[k]!.GetValue<double>() : 0;
    private static bool GetBool(JsonObject o, string k) => o[k] != null && o[k]!.GetValue<bool>();
}
