using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Effects;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

public partial class MainWindow : Window
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, char[] lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    private readonly NeteaseApiClient _api = new();
    private readonly AudioPlayerService _player = new();
    private readonly ImageCacheService _imageCache = new();
    private readonly TaskbarPreviewService _taskbarPreview;
    private readonly PlaybackRevisions _playbackRevisions = new();
    private int _prefetchRevision; // 队列、播放模式或当前曲目变化；音质失效按源记录。
    private long _observedNeteaseSessionRevision;
    private readonly QQMusicApiClient _qq = new();
    // 当前选中的音源：网易云 / QQ 音乐，两个源不并存，界面同一时间只服务于一个
    private MusicSource _activeSource => _settings.ActiveSource;
    private readonly DispatcherTimer _fullscreenWatchTimer;
    private readonly char[] _fgClassBuf = new char[64];
    private IntPtr _lastCoveringWindow;
    private bool _coverAnimationsSuspended;
    private bool _isInLowPowerBackground;
    // 遮挡只冻结主窗口时钟。仅最小化或托盘状态可以释放视觉资源。
    private bool PlaybackVisualsSuspended => _isInLowPowerBackground || _coverAnimationsSuspended;
    private bool _artworkDeferred;
    private bool _lyricsCoverUpgradeDeferred;

    public static readonly DependencyProperty AnimatePlaybackBarsProperty =
        DependencyProperty.Register(nameof(AnimatePlaybackBars), typeof(bool), typeof(MainWindow));
    public bool AnimatePlaybackBars
    {
        get => (bool)GetValue(AnimatePlaybackBarsProperty);
        private set => SetValue(AnimatePlaybackBarsProperty, value);
    }
    private TrayIconService? _trayIcon;
    private GlobalHotkeyService? _globalHotkeys;
    private HotkeyAction? _recordingHotkeyAction;
    private uint _showInstanceMsg;
    private bool _isHiddenToTray;
    private bool _isReallyExiting;
    private bool _isSilentStartup;
    private bool _playbackStateRestored;
    private bool _syncingStartupRegistration;
    private int _backgroundResumeVersion;
    private readonly StartupRegistrationService _startupRegistration = new();
    private readonly AppSettings _settings = AppSettingsService.Load();
    private AmbientPalette _lastCoverPalette = new();
    private bool _initializingSettings = true;

    private readonly ObservableCollection<PlaylistItem> _userPlaylists = [];
    private readonly ObservableCollection<PlaylistItem> _createdPlaylists = [];
    private readonly ObservableCollection<PlaylistItem> _favPlaylists = [];
    private readonly ObservableCollection<AlbumItem> _collectedAlbums = [];
    private readonly ObservableCollection<PlaylistItem> _discoverPlaylists = [];
    private readonly ObservableCollection<PlaylistItem> _discoverPlaylistsRow2 = [];
    private readonly ObservableCollection<PlaylistItem> _topLists = [];
    private readonly ObservableCollection<TrackItem> _newSongs = [];
    private readonly ObservableCollection<TrackItem> _artistTopSongs9 = [];
    private readonly ObservableCollection<AlbumItem> _artistAlbums = [];
    // 曲目列表整批替换（List + 重新赋 ItemsSource），而不是对 ObservableCollection 逐个 Add：
    // 上千首歌逐个 Add 会触发上千次 CollectionChanged，切页时肉眼可见地卡。
    private List<TrackItem> _currentTracks = [];
    private List<TrackItem> _allTracksInView = [];
    private List<TrackItem> _dailyPreviewTracks = [];
    private List<TrackItem> _currentArtistAllHotSongs = [];
    private AlbumItem? _currentArtistLatestAlbum;
    private long _currentArtistId;
    private bool _currentArtistFollowed;
    private string _currentArtistMid = string.Empty;
    private bool _currentArtistIsQQ;
    private string _currentArtistBrief = string.Empty;
    private string _currentArtistName = string.Empty;
    private string _currentArtistAvatar = string.Empty;
    private CancellationTokenSource? _suggestCts;

    // QQ 音乐"我喜欢"的曲目 mid 集合，用来点亮收藏红心（网易云的 _likedSongIds 只对网易云有效）
    private readonly HashSet<string> _qqLikedExternalIds = [];

    // Navigation history stack & collapsible sidebar state
    private readonly Stack<NavigationEntry> _navHistory = new();
    private Func<Task>? _currentNavAction;
    private NavigationEntry? _returning;
    private TrackPosition? _pendingTrackPosition;
    private int _albumLoadingGen;
    private bool _isSidebarDrawerOpen;
    private int _sidebarLoadingGen;
    private bool _isSidebarLoading;
    private bool _isRoamingMode;
    private MusicSource _roamSource;
    private int _sourceSwitchGen;

    private void ReplacePlaybackQueue(IEnumerable<TrackItem> tracks, TrackItem selected, string sourceName,
        bool roaming = false, bool heartbeat = false)
    {
        ++_queueResetGeneration;
        _isRoamingMode = roaming;
        if (roaming) _roamSource = selected.Source;
        _isHeartbeatQueueActive = heartbeat;
        _queueSourceName = sourceName;
        _player.SetQueueAndSelect(tracks, selected);
    }
    private bool _isFetchingRoamBatch;
    private bool _isHeartbeatQueueActive;
    private long _heartbeatPlaylistId, _heartbeatAccount, _heartbeatRevision;
    private int _heartbeatRequest;
    internal static long HeartbeatListId(IEnumerable<PlaylistItem> lists) =>
        lists.FirstOrDefault(p => p.Source == MusicSource.Netease && p.Id > 0 && IsLikes(p))?.Id ?? 0;
    private long _heartbeatLastSeedSongId;
    private bool _isFetchingHeartbeatBatch;
    private List<LyricLine> _lyrics = [];
    private bool _lyricsBound;
    private bool _initialLyricPlacement;
    private (MusicSource Source, long Id)? _lastUiTrack;
    private readonly Dictionary<string, List<TrackItem>> _playlistMemoryCache = new();
    private HashSet<long> _likedSongIds = [];

    private long _currentSourcePlaylistId;
    private string _queueSourceName = string.Empty;

    private bool _isDraggingSlider;
    private double _currentProgressRatio;
    private bool _isLyricsViewOpen;
    private bool _isImmersiveIdle;
    private int _activeLyricIndex = -1;
    private static readonly TimeSpan LyricCueLead = TimeSpan.FromMilliseconds(120);
    private DesktopLyricsWindow? _desktopLyricsWindow;
    private int _desktopLyricIndex = -1;
    private readonly DispatcherTimer _idleHideTimer;
    private Point _lastMousePos;

    private readonly LyricFollowMotion _lyricFollow = new();
    private readonly LyricWordClock _wordClock;

    private CancellationTokenSource? _toastCts;
    private CancellationTokenSource? _playTrackCts;
    private CancellationTokenSource? _startingTrackCts;
    private TrackItem? _pendingResumeTrack;
    private double _pendingResumeSeconds;
    private long _lastProgressSaveTickMs;
    private (TrackItem[] Rows, string Source)? _lastSavedQueue;
    private SmtcService? _smtc;

    // 共享冻结缓动函数：避免每次动画在 UI 线程分配新对象，同时允许 WPF 合成线程走零拷贝快速路径
    private static readonly CubicEase SharedEaseOutCubic = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseOut });
    private static readonly CubicEase SharedEaseInOutCubic = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseInOut });
    private static readonly SineEase SharedEaseInOutSine = FreezeEase(new SineEase { EasingMode = EasingMode.EaseInOut });
    private static readonly CubicEase SharedEaseInCubic = FreezeEase(new CubicEase { EasingMode = EasingMode.EaseIn });
    private static readonly QuarticEase SharedEaseOutQuart = FreezeEase(new QuarticEase { EasingMode = EasingMode.EaseOut });
    private static readonly ExponentialEase SharedEaseOutExpo = FreezeEase(new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4.5 });
    private static readonly BackEase SharedBackEaseOut = FreezeEase(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 });

    // 冻结画刷单例：消除高频交互/切歌/弹窗时的非冻结 Freezable 堆分配与合成器订阅开销

    private static readonly SolidColorBrush BrushGlassPillOnBg = FreezeBrush(Color.FromArgb(32, 255, 255, 255));
    private static readonly SolidColorBrush BrushGlassPillOnBorder = FreezeBrush(Color.FromArgb(135, 255, 255, 255));
    private static readonly SolidColorBrush BrushGlassPillOffBg = FreezeBrush(Color.FromArgb(20, 255, 255, 255));
    private static readonly SolidColorBrush BrushGlassPillOffBorder = FreezeBrush(Color.FromArgb(44, 255, 255, 255));
    private static readonly SolidColorBrush BrushGlassPillOffFg = FreezeBrush(Color.FromArgb(148, 255, 255, 255));
    private static readonly SolidColorBrush BrushNeteaseRed = FreezeBrush(Color.FromRgb(250, 45, 72));
    private static readonly SolidColorBrush BrushNeteaseRedBg = FreezeBrush(Color.FromArgb(40, 250, 45, 72));
    private static readonly SolidColorBrush BrushQQGreen = FreezeBrush(Color.FromRgb(49, 194, 124));
    private static readonly SolidColorBrush BrushQQGreenBg = FreezeBrush(Color.FromArgb(42, 49, 194, 124));
    private static readonly SolidColorBrush BrushVipGold = FreezeBrush(Color.FromRgb(229, 181, 92));
    private static readonly SolidColorBrush BrushVipGoldBg = FreezeBrush(Color.FromArgb(42, 229, 181, 92));

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static T FreezeEase<T>(T ease) where T : Freezable
    {
        ease.Freeze();
        return ease;
    }

    // --- 2026-12 优化：并发导航 / 过滤防抖 / 上报收尾 ---
    private int _loadingGeneration;              // LoadingOverlay 代际，防止旧请求关掉新请求的遮罩
    private CancellationTokenSource? _filterCts; // 过滤框防抖
    private CancellationTokenSource? _searchCts; // 搜索请求取消（防止连续回车旧结果覆盖）
    private bool _skeletonActive;                // 骨架屏是否正在展示
    private int _neteaseDiscoverOffset = (DateTime.Now.DayOfYear * 12) % 120;
    private int _qqDiscoverOffset = (DateTime.Now.DayOfYear * 12) % 84;
    private bool _refreshingDiscoverRow2;
    private readonly List<Task> _pendingReports = [];
    private int _lastProgressSecond = -1;
    private string _lastTotalTimeText = string.Empty;
    private bool _ambientPaused;

    // Small UI labels at 96/120 dpi benefit from display metrics. Transparent
    // panels cannot guarantee an opaque RGB backdrop for subpixel text.
    // The lyric presenter explicitly keeps Ideal and Animated for word timing.
    private bool _lowDpiText;
    internal void ApplyTextDpi(DpiScale dpi)
    {
        bool lowDpi = PlayerFonts.IsLowDpi(dpi);
        if (_lowDpiText == lowDpi) return;
        _lowDpiText = lowDpi;
        if (_isSettingsOpen)
        {
            PreparePreferenceCards(CurrentPreferenceScroll);
            SyncPreferenceCache();
        }
        ApplyPlayerFonts();
        TextOptions.SetTextFormattingMode(this, lowDpi ? TextFormattingMode.Display : TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(this, lowDpi ? TextRenderingMode.Grayscale : TextRenderingMode.ClearType);
        RenderOptions.SetClearTypeHint(this, lowDpi ? ClearTypeHint.Auto : ClearTypeHint.Enabled);
    }

    private readonly ScrollViewer LyricsScrollViewer;
    private readonly VirtualizingStackPanel _lyricRows;
    private readonly Canvas _seekTrail;
    private bool _seekingTrack;

    public MainWindow()
    {
        AsyncImage.CacheService = _imageCache;
        InitializeComponent();
        // Keep the existing storyboard names and the pause/resume path for individual lights.
        RegisterName(nameof(Blob1Translate), Blob1Translate);
        RegisterName(nameof(Blob2Translate), Blob2Translate);
        RegisterName(nameof(Blob3Translate), Blob3Translate);
        RegisterName(nameof(Blob4Translate), Blob4Translate);
        InitializeCacheSettings();
        InitializeCacheInvite();
        LyricsItemsControl.ApplyTemplate();
        LyricsScrollViewer = (ScrollViewer)LyricsItemsControl.Template.FindName("Viewport", LyricsItemsControl);
        _lyricRows = (VirtualizingStackPanel)LyricsItemsControl.Template.FindName("Rows", LyricsItemsControl);
        _seekTrail = (Canvas)LyricsItemsControl.Template.FindName("SeekTrail", LyricsItemsControl);
        LyricsScrollViewer.ScrollChanged += (_, e) =>
        {
            if (e.OriginalSource == LyricsScrollViewer && _isLyricsViewOpen && !_browsingLyrics &&
                !_isCoverFocusMode && !PlaybackVisualsSuspended && _lyricsBound)
                _lyricFollow.CorrectEstimate(LyricsItemsControl, LyricsScrollViewer);
        };
        ConfigurePresentation();
        ApplyPlayerFonts();
        // The queue samples the viewport in window coordinates. Move only its
        // aperture, shadow and controls, using one shared transform for all three.
        QueueGlassClip.Transform = QueueShadowBorder.RenderTransform = QueuePanelTranslate;
        PinGlassBackdrop(SettingsBackdrop, SettingsCardTranslate);
        PinGlassBackdrop(RoamBackdrop, RoamTravel);
        // Register once. Changing a resource dictionary on mouse wake invalidates every lyric row.
        var lyricHover = new SolidColorBrush(Color.FromArgb(0x14, 255, 255, 255));
        BindingOperations.SetBinding(lyricHover, Brush.OpacityProperty, new Binding(nameof(Opacity)) { Source = ImmersiveTopBar });
        LyricsItemsControl.Resources["LyricsRowHover"] = lyricHover;
        _wordClock = (LyricWordClock)Resources["WordClock"];
        _lyricWakeTimer.Tick += CheckLyricCue;
        _inkTimer.Tick += AdvanceRestingInk;
        LyricsItemsControl.IsVisibleChanged += (_, _) => RefreshRestingInk(false);
        _lyricReturnTimer.Tick += (_, _) => EndLyricBrowse(recenter: true);
        _player.RestoreOutputPreference(_settings.ExclusiveOutput, _settings.OutputDeviceId);
        RestoreEffects();
        SyncExclusiveButtons();
        _player.OutputFallback += reason =>
        {
            _settings.ExclusiveOutput = _player.ExclusiveRequested;
            _settings.OutputDeviceId = _player.OutputDeviceId;
            RestoreEffects();
            if (_isSettingsOpen) _ = RefreshOutputDevicesAsync();
            AppSettingsService.SaveAsync(_settings);
            SyncExclusiveButtons();
            if (MenuExclusiveButton.IsEnabled) ShowToast(reason);
        };
        _player.QueueChanged += () =>
        {
            if (_player.CurrentTrack == null) SubmitListening(_listening.Finish());
            if (VisibleComments != null) SyncComments(CommentTrack);
            _queueRowsDirty = true;
            if (_miniAddTrack != null && !ReferenceEquals(_miniAddTrack, _player.CurrentTrack)) CloseMiniAdd();
            if (_player.CurrentTrack is not { } selected || _lastUiTrack != (selected.Source, selected.Id))
            {
                UpdateQualityBadgeTexts();
                UpdateBigLikeVisual(_player.CurrentTrack);
            }
            RefreshCoverQueue(queueChanged: true);
            ScheduleQueueWarmup();
        };
        _taskbarPreview = new TaskbarPreviewService(this,
            () => PrevBtn_Click(this, new RoutedEventArgs()),
            () => PlayPauseBtn_Click(this, new RoutedEventArgs()),
            () => NextBtn_Click(this, new RoutedEventArgs()));

        UserPlaylistsList.ItemsSource = _createdPlaylists;
        FavPlaylistsList.ItemsSource = _favPlaylists;
        FavAlbumsList.ItemsSource = _collectedAlbums;
        InitializeSidebarChoices();
        InitializeSidebarLens();
        EnableThumbTracking(LocalCards);
        EnableThumbTracking(TracksListBox);
        TracksListBox.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(PrefetchTrackRows), true);
        QueueBtn.MouseEnter += (_, _) => PrepareQueueView();
        EnableRowOrdering(TracksListBox);
        EnableRowOrdering(QueueListBox);
        EnableRowOrdering(CoverQueueList);
        Deactivated += (_, _) => { CancelSurfacePress(); CancelHotkeyRecording(); ClearDrag(); ClosePlayerFlyouts(); };
        ImmersiveTrackInfoPanel.SizeChanged += (_, _) => SyncCoverQueueSize();
        ImmersiveControlsPanel.SizeChanged += (_, _) => UpdateFullscreenProportions();
        DiscoverPlaylistsGrid.ItemsSource = _discoverPlaylists;
        DiscoverPlaylistsRow2Grid.ItemsSource = _discoverPlaylistsRow2;
        TopListsGrid.ItemsSource = _topLists;
        NewSongsGrid.ItemsSource = _newSongs;
        ArtistTopSongsGrid.ItemsSource = _artistTopSongs9;
        ArtistAlbumsGrid.ItemsSource = _artistAlbums;
        TracksListBox.ItemsSource = _currentTracks;
        RegisterTrackLocator(TracksListBox, LocateTrackButton);
        RegisterTrackLocator(QueueListBox, LocateQueueButton);
        RegisterTrackLocator(CoverQueueList, LocateCoverQueueButton);
        LyricsItemsControl.ItemsSource = null;

        ApplyLyricsTypography(ImmersiveLyricsLayer.RenderSize);
        UpdateDiscoverGreeting(null);
        UpdateSourceVisuals();
        UpdateLyricsTranslationVisual();
        if (QQCookieStatusText != null)
            QQCookieStatusText.Text = _qq.HasCookie ? "QQ 音乐：Cookie 已保存" : "QQ 音乐：尚未配置 Cookie";

        SourceInitialized += (_, _) =>
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            ApplyTextDpi(dpi);
            ApplyAntiBandingDither(dpi);
            if (HwndSource.FromHwnd(new WindowInteropHelper(this).Handle) is HwndSource src)
            {
                src.AddHook(WndProcHook);
                const int extendedStyle = -20, layered = 0x00080000;
                bool nativeLayered = (GetExtendedStyle(src.Handle, extendedStyle) & layered) != 0;
                DiagnosticLogger.Info("Presentation", $"Layered={nativeLayered} | DPI={dpi.PixelsPerInchX:0} | Tier={RenderCapability.Tier >> 16}");
                _showInstanceMsg = App.RegisterWindowMessageW(App.ShowInstanceMessageName);
                try
                {
                    _trayIcon = new TrayIconService(src.Handle, () => TransportWantsPlay);
                    _trayIcon.RestoreRequested += () => Dispatcher.BeginInvoke(RestoreFromTray);
                    _trayIcon.PlayPauseRequested += () => Dispatcher.BeginInvoke(() => PlayPauseBtn_Click(this, new RoutedEventArgs()));
                    _trayIcon.NextTrackRequested += () => Dispatcher.BeginInvoke(() => NextBtn_Click(this, new RoutedEventArgs()));
                    _trayIcon.DesktopLyricsRequested += () => Dispatcher.BeginInvoke(RestoreDesktopLyrics);
                _trayIcon.ExitRequested += () => Dispatcher.BeginInvoke(ExitFromTray);
                    _trayIcon.VisibilityChanged += visible =>
                    {
                        if (!visible && _isHiddenToTray && !_isReallyExiting)
                            Dispatcher.BeginInvoke(RestoreFromTray);
                    };
                    _trayIcon.Show("PureTune");
                }
                catch (Exception ex)
                {
                    DiagnosticLogger.Error("Tray", "Tray initialization failed", ex);
                    _trayIcon?.Dispose();
                    _trayIcon = null;
                }

                _globalHotkeys = new GlobalHotkeyService(src.Handle);
                _globalHotkeys.HotkeyPressed += action => Dispatcher.BeginInvoke(() => HandleGlobalHotkeyAction(action));
                ApplyGlobalHotkeys(showConflictToast: false);

                _smtc = new SmtcService();
                if (_smtc.Initialize(src.Handle))
                {
                    _smtc.PlayRequested += () => Dispatcher.BeginInvoke(() =>
                    {
                        if (!TransportWantsPlay)
                            PlayPauseBtn_Click(this, new RoutedEventArgs());
                    });
                    _smtc.PauseRequested += () => Dispatcher.BeginInvoke(() =>
                    {
                        if (TransportWantsPlay || _automaticAdvance != null)
                            PlayPauseBtn_Click(this, new RoutedEventArgs());
                    });
                    _smtc.NextRequested += () => Dispatcher.BeginInvoke(() => NextBtn_Click(this, new RoutedEventArgs()));
                    _smtc.PreviousRequested += () => Dispatcher.BeginInvoke(() => PrevBtn_Click(this, new RoutedEventArgs()));
                }

                ApplyGlassMaterialStyling();
            }
            if (Application.Current != null)
                Application.Current.SessionEnding += (_, _) => _isReallyExiting = true;
        };

        SearchBox.TextChanged += async (_, _) =>
        {
            var kw = SearchBox.Text;
            bool empty = string.IsNullOrEmpty(kw);
            SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            SearchClearBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            await TriggerSearchSuggestAsync(kw);
        };

        _observedNeteaseSessionRevision = _api.SessionRevision;
        _api.SessionChanged += OnNeteaseSessionChanged;
        _player.TrackChanged += OnTrackChanged;
        _player.TrackFinished += OnTrackFinished;
        _player.ListeningTick += ObserveListening;
        _player.ListeningInterrupted += _listening.Interrupt;
        _player.PlayStateChanged += OnPlayStateChanged;
        _player.PositionUpdated += OnPositionUpdated;
        _player.SeekCompleted += reached =>
        {
            RefreshTransportButtons();
            if (!reached) ShowToast("未能跳到目标位置，已保留当前播放位置");
            else if (!_player.PlayWhenReady && _pendingResumeTrack == null)
                SaveLastPlaybackState(saveToDisk: true, explicitSeek: true);
        };
        _player.PlaybackError += msg => Dispatcher.Invoke(() => ShowToast($"播放失败：{msg}"));
        _player.RequestPlayTrack += track => Dispatcher.Invoke(async () =>
            await PlayTrackAsync(track, _player.GetResumePosition(track)?.TotalSeconds ?? 0));
        _player.AutomaticAdvanceRequested += () => _ = AdvanceAfterEndAsync();
        _player.GaplessTrackAdvanced += track => Dispatcher.Invoke(async () => await OnGaplessTrackAdvancedAsync(track));
        _player.RequestNextPrefetch += next => Dispatcher.Invoke(async () => await PrefetchNextTrackWithSkipAsync(next));
        _player.PlaybackOrderChanged += OnPlaybackOrderChanged;
        _player.StreamReconnectRequested += (track, resumePos) => Dispatcher.Invoke(async () => await ReconnectCurrentTrackAsync(track, resumePos));

        InitializeUpdates();
        Loaded += MainWindow_Loaded;
        WireHdrHighlights();
        ContentRendered += AfterInitialLayout;
        ContentRendered += WarmPlaybackCode;
        LocationChanged += (_, _) => { if (!_inSizeMove) RefreshCurrentMonitorHz(); };
        DpiChanged += (_, args) =>
        {
            // Image raises this routed event on its first measure, too. A new cover
            // must not reconfigure the monitor or invalidate resources on the whole window.
            if (!ReferenceEquals(args.OriginalSource, this)) return;
            ApplyTextDpi(args.NewDpi);
            AsyncImage.MonitorChanged();
            ApplyAntiBandingDither(args.NewDpi);
            RefreshCurrentMonitorHz(force: true);
        };
        Deactivated += (_, _) =>
        {
            SetImmersiveCursorHidden(false);
            if (IsDesktopLyricsEnabled)
                Dispatcher.BeginInvoke(DispatcherPriority.Background, CheckDesktopVisibility);
        };

        _idleHideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _idleHideTimer.Tick += (_, _) =>
        {
            if (LyricsOptionsCard.IsVisible || MiniAddCard.IsVisible || _isDraggingSlider || HdrCompareButton.IsPressed || BigVolumeSlider.IsMouseCaptureWithin || LyricsScrollViewer.IsMouseCaptured ||
                AddToPlaylistPopup.IsOpen || ClearQueuePrompt.IsOpen || _inSizeMove) return;
            _idleHideTimer.Stop();
            if (_isLyricsViewOpen && ShouldAutoHideImmersiveControlsNow)
                SetImmersiveIdleState(true);
            else if (_isLyricsViewOpen && IsLyricsFullscreen && !BatchActive && !_coverQueueOpen &&
                     !SweepPopup.IsOpen && !LyricTimingPopup.IsOpen && !LyricsMatchPopup.IsOpen)
                SetLyricsToolbarIdle(true);
        };

        // 依据前台窗口的可见边框暂停被完全遮挡的主窗口绘制。
        _fullscreenWatchTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _fullscreenWatchTimer.Tick += (_, _) => CheckFullscreenOcclusion();
        _fullscreenWatchTimer.Start();

        PreviewMouseDown += Window_PreviewMouseDown;
        PreviewMouseWheel += Window_PreviewMouseWheel;
        PreviewKeyDown += Window_PreviewKeyDown;

        LoadAndApplySettings();
        StartLibraryTools();
    }

    /// <summary>Create the message HWND and tray without ever showing the window.</summary>
    public void StartInTray()
    {
        _isSilentStartup = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        try
        {
            new WindowInteropHelper(this).EnsureHandle();
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Error("Tray", "Cannot prepare background window", ex);
        }

        RestoreLastPlaybackState();
        if (_trayIcon?.IsVisible != true)
        {
            RestoreFromTray();
            ShowToast("系统托盘不可用，已显示主窗口");
            if (_settings.ResumeAtLogin) _ = ResumeAfterBackgroundStartupAsync();
            return;
        }

        _isHiddenToTray = true;
        // Keep the main window and desktop lyrics hidden while resuming audio.
        UpdateLowPowerBackgroundState();
        DiagnosticLogger.Info("App", "Background startup ready in tray");
        if (_settings.ResumeAtLogin) _ = ResumeAfterBackgroundStartupAsync();
    }

    private async Task ResumeAfterBackgroundStartupAsync(bool afterUpdate = false)
    {
        var track = _pendingResumeTrack;
        if (track == null) return;
        double seconds = _pendingResumeSeconds;
        int version = _backgroundResumeVersion;
        int transport = _transportRevision;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            // Logon can precede network readiness. Manual transport/track actions
            // invalidate this request and must never be undone by an old retry.
            await Task.Delay(attempt == 0 ? (afterUpdate ? 300 : 1500) : attempt * 3000);
            if (_isReallyExiting || version != _backgroundResumeVersion || transport != _transportRevision ||
                _player.IsPlaying || !ReferenceEquals(_pendingResumeTrack, track)) return;
            DiagnosticLogger.Info("App", $"Background resume attempt {attempt + 1}: {track.Name} | savedPosition={seconds:F3}s");
            await PlayTrackAsync(track, seconds, isBackgroundResume: true);
            if (_isReallyExiting || version != _backgroundResumeVersion || transport != _transportRevision || _player.IsPlaying) return;
            // Failed URL resolution keeps the saved point available for another
            // automatic attempt or a later explicit Play, rather than saving zero.
            _pendingResumeTrack = track;
            _pendingResumeSeconds = seconds;
            SaveLastPlaybackState(saveToDisk: true);
        }
        DiagnosticLogger.Warn("App", "Background resume unavailable; saved track and position retained");
    }

    private void LoadAndApplySettings()
    {
        _initializingSettings = true;
        _player.Quality = GetPreferredQuality(_activeSource);
        _player.PauseFadeMs = _settings.PauseFadeMs;

        _settings.UltraLowMemoryMode = false;
        _settings.EnableAmbientMotion = true;
        LoadPerformanceOptions();
        PresentationMode.SelectedIndex = _settings.WindowPresentation switch { "Standard" => 1, "Layered" => 2, _ => 0 };
        ShowPresentationStatus();
        BackgroundAudioBuffer.DirectoryOverride = _settings.BufferDirectory ?? "";
        UpdateSongStorageOptions();
        _ = UpdateSongCacheAsync();
        ResumeLogin.IsChecked = _settings.ResumeAtLogin;
        KeepSignedInSwitch.IsChecked = _settings.KeepSignedIn;
        _qq.KeepSignedIn = _api.KeepSignedIn = _settings.KeepSignedIn;
        ChkLyricBlur.IsChecked = _settings.EnableLyricBlur;
        ChkAutoMatchLocalLyrics.IsChecked = _settings.AutoMatchLocalLyrics;
            ChkConfirmRoam.IsChecked = !_settings.SkipRoamConfirmation;
            SmartSourceBox.IsChecked = _settings.SmartSourceFallback;
            QqListeningBox.IsChecked = _settings.ReportQqListening;
            NeteaseListeningBox.IsChecked = _settings.ReportNeteaseListening;
        UpdateFreeListenSettings();
        AllowDirectBox.IsChecked = ReadFallback.Enabled = _settings.AllowDirectReads;
        DirectOnce.IsEnabled = !ReadFallback.Enabled;
        ReadFallback.ProxyFailure += OnProxyFailure;
        RefreshSweepChoice();
        SweepPace.Value = LyricWordClock.ResolveSpeed(_settings.LyricSweepSpeedPercent, _settings.LyricSweepPace);
        _wordClock.SetPace(SweepPace.Value);
        PrefCue.SelectedIndex = _settings.WaitForNextLyric ? 1 : 0;
        SweepMode.SelectedIndex = _settings.LineLyrics ? 2 : _settings.EstimateLyricSweep ? 0 : 1;
        SyncLyricBlurStrength();
        InitializeHdrSettings();
        SyncLyricTimingControls();
        if (ChkCoverRhythm != null)
            ChkCoverRhythm.IsChecked = _settings.EnableCoverRhythm;
        if (ChkLyricsVisualizer != null)
            ChkLyricsVisualizer.IsChecked = _settings.EnableLyricsVisualizer;
        if (ChkAutoHideMaster != null)
            ChkAutoHideMaster.IsChecked = _settings.AutoHideImmersiveControls;
        if (ChkAutoHideLyrics != null)
            ChkAutoHideLyrics.IsChecked = _settings.AutoHideOnLyricsPage;
        if (ChkAutoHideCoverFocus != null)
            ChkAutoHideCoverFocus.IsChecked = _settings.AutoHideOnCoverFocusPage;
        if (AutoHideSubPanel != null)
            AutoHideSubPanel.IsEnabled = _settings.AutoHideImmersiveControls;
        if (ChkGlobalHotkeys != null)
            ChkGlobalHotkeys.IsChecked = _settings.EnableGlobalHotkeys;
        UpdateGlobalHotkeyVisuals();
        SetSidebarCollapsed(_settings.IsSidebarCollapsed, animate: false);
        InitLyricsVisualizerBars();
        if (LyricsVisualizerHost != null)
            LyricsVisualizerHost.Visibility = _settings.EnableLyricsVisualizer ? Visibility.Visible : Visibility.Collapsed;
        DesktopLyricsToggleBtn.Visibility = Visibility.Visible;
        UpdateDesktopLyricsToggleVisual();

        UpdateQualityBadgeTexts();
        CurrentFpsText.Text = FormatFpsStatusText(_settings.TargetFps);
        ApplyAmbientFrameRate(_settings.TargetFps);
        // 首次启动且用户未手动改过玻璃强度时，检测远程桌面或低端显卡 (< Tier 2) 自动降级为 Off，其余默认 Standard
        if (!_settings.GlassQualityUserCustomized)
        {
            bool lowCap = SystemParameters.IsRemoteSession || ((RenderCapability.Tier >> 16) < 2);
            _settings.GlassIntensity = lowCap ? "Off" : "Standard";
        }
        else if (string.Equals(_settings.GlassIntensity, "Strong", StringComparison.OrdinalIgnoreCase))
        {
            _settings.GlassIntensity = "High";
        }

        InitializeAppearance();
        ApplyLyricsBackgroundStyleVisuals();
        UpdateGlassIntensityVisuals();
        UpdateFadePresetVisuals();
        UpdateFpsPresetVisuals();

        // 恢复上次记忆的音量与静音状态（静音时滑块视觉归零，取消静音立即还原记忆音量）
        double savedVol = Math.Clamp(_settings.Volume, 0.0, 1.0);
        double visualVol = _settings.IsMuted ? 0.0 : savedVol;
        _syncingVolume = true;
        VolumeSlider.Value = BigVolumeSlider.Value = visualVol;

        _player.Volume = savedVol;
        _player.IsMuted = _settings.IsMuted;
        UpdateMuteGlyph();
        _syncingVolume = false;

        _initializingSettings = false;
    }

    private bool _inSizeMove;
    private int _monitorRefreshHz = AppSettingsService.GetMonitorRefreshRate();
    private IntPtr _currentMonitorHandle;

    private void RefreshCurrentMonitorHz(bool force = false)
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            // 同屏拖动时直接指针比对短路返回（< 1 微秒，零内存分配、零驱动查询）
            IntPtr hMon = AppSettingsService.GetMonitorHandleForWindow(hwnd);
            if (!force && hMon != IntPtr.Zero && hMon == _currentMonitorHandle)
                return;

            bool monitorChanged = _currentMonitorHandle != hMon;
            _currentMonitorHandle = hMon;
            if (_settings.EnableHdrHighlights) RefreshHdrHighlights(monitorChanged);
            int hz = AppSettingsService.GetMonitorRefreshRateForHandle(hMon);
            if (hz != _monitorRefreshHz || force)
            {
                _monitorRefreshHz = hz;
                if (CurrentFpsText != null)
                    CurrentFpsText.Text = FormatFpsStatusText(_settings.TargetFps);
                if (_settings.TargetFps <= 0)
                    ApplyAmbientFrameRate(_settings.TargetFps);
                if (_isSettingsOpen)
                {
                    RefreshProfile();
                    ShowPresentationStatus();
                }
            }
        }
        catch { }
    }

    private int EffectiveAnimationFps => _settings.TargetFps switch
    {
        30 => 30,
        60 => 60,
        120 => 120,
        _ => _monitorRefreshHz
    };

    private string FormatFpsStatusText(int fps) => fps switch
    {
        30 => "当前刷新率：30 Hz（极致省电）",
        60 => "当前刷新率：60 Hz（标准均衡）",
        120 => "当前刷新率：120 Hz（高刷流畅）",
        _ => $"当前刷新率：垂直同步（{_monitorRefreshHz} Hz）"
    };

    private void ApplyAmbientFrameRate(int fps)
    {
        if (_rhythmTimer != null) _rhythmTimer.Interval = RhythmInterval;
        if (Resources["AmbientGlowStoryboard"] is Storyboard sb)
        {
            // Animate transforms on the composition clock, independently of FFT sampling.
            int displayHz = fps > 0 ? fps : _monitorRefreshHz;
            int eff = Math.Max(1, displayHz / Math.Max(1, (int)Math.Ceiling(displayHz / 60d)));
            // Ambient transforms run on the composition clock, not the FFT timer.
            int target = FastForeground ? displayHz : eff;
            if (Timeline.GetDesiredFrameRate(sb) != target)
                Timeline.SetDesiredFrameRate(sb, target);
        }
    }

    private void ApplyAntiBandingDither(DpiScale dpi) =>
        Resources["ScreenDither"] = BackdropDither.ScreenBrush(dpi);

    private void UpdateDiscoverGreeting(string? nickname)
    {
        var now = DateTime.Now;
        string[] weekDays = ["星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六"];
        string dateLabel = $"{now.Month}月{now.Day}日 {weekDays[(int)now.DayOfWeek]}";
        DiscoverDateText.Text = dateLabel;
        DailyBannerDateLabel.Text = $"{dateLabel} · 每天 6:00 更新";
        DailyWatermarkDay.Text = $"{now.Month}/{now.Day}";

        string hello = now.Hour switch
        {
            < 6 => "夜深了",
            < 11 => "早上好",
            < 14 => "中午好",
            < 18 => "下午好",
            _ => "晚上好"
        };
        DiscoverGreetingText.Text = string.IsNullOrWhiteSpace(nickname) ? $"{hello}，音乐探索者" : $"{hello}，{nickname}";
    }

    private void AfterInitialLayout(object? sender, EventArgs e)
    {
        ContentRendered -= AfterInitialLayout;
        QueueViewWarmup();
        // On high-refresh Extreme profiles, some startup template objects
        // have already survived Gen0. Their first Gen1 pause otherwise lands
        // in the middle of a long wheel gesture (~21 ms on our fixture).
        // Retire them once at idle, outside playback and interactive animations.
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            int generation = _settings.Profile == PowerProfile.Extreme ? 1 : 0;
            if (_monitorRefreshHz >= 120 && !_isSilentStartup && IsVisible && !_isReallyExiting &&
                !_inSizeMove && !_isLyricsViewOpen && !_isSidebarAnimating && !_player.IsPlaying &&
                !_isQueueOpen && !_isSettingsOpen && !PlaybackVisualsSuspended && _globalSmoothScrolls.Count == 0 &&
                GC.CollectionCount(generation) == 0 && GC.GetTotalAllocatedBytes(false) >= 12 * 1024 * 1024)
                GC.Collect(generation, GCCollectionMode.Forced, blocking: true, compacting: false);
        }));
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= MainWindow_Loaded;
        _ = InitializeOfflineBadgesAsync();
        StartLoginMaintenance();
        StartUpdateTimer();
        RefreshCurrentMonitorHz(force: true);
        RestoreLastPlaybackState();
        if (_resumeAfterUpdate)
        {
            _resumeAfterUpdate = false;
            _ = ResumeAfterBackgroundStartupAsync(afterUpdate: true);
        }
        UpdateTopBarCompactLayout();
        _ = Task.Delay(450).ContinueWith(_ => Dispatcher.BeginInvoke(MaybeShowWhatsNewModal));
        try
        {
            await LoadInitialDataAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"启动加载失败：{ex.Message}");
        }
    }

    private async Task LoadInitialDataAsync()
    {
        // 启动即首页：这里不走 LoadDiscoverAsync（只刷新数据），所以要自己声明视图 key，
        // 否则侧栏的指南针打开时没有高亮。
        _activeViewKey = "discover";
        _currentSourcePlaylistId = 0;
        UpdateDiscoverHeadings();
        UpdateNavIndicators();

        // 1. Instant 0ms render from local startup cache
        var cached = LocalCacheService.Load();

        // QQ 音乐如果留着登录票据，启动时先把昵称/头像准备好（本地有缓存就零网络）
        if (_activeSource == MusicSource.Netease && _qq.HasCookie)
            _ = LoadSecondaryListeningProfileAsync(MusicSource.QQ);
        else if (_activeSource == MusicSource.QQ && _api.HasAccountSession)
            _ = LoadSecondaryListeningProfileAsync(MusicSource.Netease);

        if (cached != null)
        {
            string? owner = LocalCacheService.LibraryScope(_activeSource, Account(_activeSource));
            bool showLibrary = owner != null && cached.LibraryOwner == owner;
            if (showLibrary && _activeSource == MusicSource.Netease && cached.User is { IsLoggedIn: true } user && user.UserId == _api.CurrentUser.UserId)
            {
                RenderUserHeader(user);
                _ = LoadUserAvatarAsync(user.AvatarUrl);
                if (cached.LikedSongIds.Count > 0)
                    _likedSongIds = [.. cached.LikedSongIds];
            }
            if (showLibrary)
            {
                _userPlaylists.Clear();
                foreach (var p in cached.UserPlaylists.Where(p => p.Source == _activeSource))
                    _userPlaylists.Add(p);
                SyncSidebarPlaylistGroups();
            }
            if (cached.DiscoverPlaylists.Count > 0)
            {
                _discoverPlaylists.Clear();
                _discoverPlaylistsRow2.Clear();
                var playlists = cached.DiscoverPlaylists.Where(p => p.Source == _activeSource);
                foreach (var p in playlists.Take(12)) _discoverPlaylists.Add(p);
                foreach (var p in playlists.Skip(12)) _discoverPlaylistsRow2.Add(p);
                DiscoverRow2Section.Visibility = _discoverPlaylistsRow2.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            if (_activeSource == MusicSource.Netease && cached.TopLists.Count > 0)
            {
                _topLists.Clear();
                foreach (var p in cached.TopLists) _topLists.Add(p);
                TopListsSection.Visibility = Visibility.Visible;
            }
            if (cached.NewSongs.Count > 0)
            {
                _newSongs.Clear();
                foreach (var s in cached.NewSongs.Where(s => s.Source == _activeSource))
                    _newSongs.Add(s);
            }
        }

        // 恢复上次退出前播放栏显示的歌曲与队列（保持暂停状态、零音频流开销，点播放即可直接续听）
        RestoreLastPlayedTrack(cached);
        CheckDesktopVisibility();
        if (DesktopLyricsActive) ShowDesktopLyricsWindow();

        // 2. Refresh user profile, playlists, and rich discover sections concurrently
        _currentNavAction = LoadDiscoverAsync;
        var userTask = RefreshAccountPanelAsync();
        var discoverTask = RefreshDiscoverInBackgroundAsync(showSpinner: _discoverPlaylists.Count == 0);
        await Task.WhenAll(userTask, discoverTask);
        SaveStartupCache();
    }

    /// <summary>
    /// 并发导航时，旧请求的 finally 不能关掉新请求刚打开的遮罩，所以用代际号配对。
    /// 悬浮玻璃药丸平滑淡入/微缩放/下浮，并按需启停旋转弧线动画（隐藏后零开销）。
    /// </summary>
    private int BeginLoading(string? message = null)
    {
        int gen = ++_loadingGeneration;
        LoadingOverlayText.Text = string.IsNullOrWhiteSpace(message) ? "正在加载..." : message;

        bool alreadyVisible = LoadingOverlay.Visibility == Visibility.Visible;
        LoadingOverlay.Visibility = Visibility.Visible;

        var dur = TimeSpan.FromMilliseconds(180);

        if (!alreadyVisible || LoadingOverlay.Opacity < 0.95)
        {
            LoadingOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(LoadingOverlay.Opacity, 1.0, dur) { EasingFunction = SharedEaseOutCubic });
            LoadingPillTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8, 0, dur) { EasingFunction = SharedEaseOutCubic });
            LoadingPillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = SharedEaseOutCubic });
            LoadingPillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, 1.0, dur) { EasingFunction = SharedEaseOutCubic });
        }

        if (Resources["LoadingSpinnerStoryboard"] is Storyboard sb)
            sb.Begin(this, true);

        return gen;
    }

    private void EndLoading(int generation)
    {
        if (generation != _loadingGeneration)
            return;

        var dur = TimeSpan.FromMilliseconds(150);

        var fadeOut = new DoubleAnimation(LoadingOverlay.Opacity, 0.0, dur) { EasingFunction = SharedEaseInOutCubic };
        fadeOut.Completed += (_, _) =>
        {
            if (generation == _loadingGeneration)
            {
                LoadingOverlay.Visibility = Visibility.Collapsed;
                if (Resources["LoadingSpinnerStoryboard"] is Storyboard sb)
                    sb.Stop(this);
            }
        };

        LoadingOverlay.BeginAnimation(OpacityProperty, fadeOut);
        LoadingPillTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -6, dur) { EasingFunction = SharedEaseInOutCubic });
        LoadingPillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.96, dur) { EasingFunction = SharedEaseInOutCubic });
        LoadingPillScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.96, dur) { EasingFunction = SharedEaseInOutCubic });
    }

    /// <summary>进入异步加载（搜索/未缓存歌单/专辑）时，隐藏旧列表并展示轻量呼吸骨架屏，避免旧数据闪烁与布局跳动。</summary>
    private void BeginTrackListSkeleton(bool includeArtistStrip = false)
    {
        _skeletonActive = true;
        TracksListBox.BeginAnimation(OpacityProperty, null);
        TracksListBox.Opacity = 0;
        TracksListBox.IsHitTestVisible = false;

        SearchArtistsSection.Visibility = Visibility.Collapsed;
        SearchArtistsList.ItemsSource = null;

        SearchArtistsSkeleton.Visibility = includeArtistStrip ? Visibility.Visible : Visibility.Collapsed;
        TrackListSkeleton.BeginAnimation(OpacityProperty, null);
        TrackListSkeleton.Visibility = Visibility.Visible;
        TrackListSkeleton.Opacity = 0.65;

        if (Resources["SkeletonPulseStoryboard"] is Storyboard sb)
            sb.Begin(this, true);
    }

    /// <summary>加载完成或取消时收起骨架屏，并可选触发列表与艺人卡片的丝滑上浮淡入。</summary>
    private void EndTrackListSkeleton(bool animateReveal = false)
    {
        if (_skeletonActive)
        {
            _skeletonActive = false;
            if (Resources["SkeletonPulseStoryboard"] is Storyboard sb)
                sb.Stop(this);
            TrackListSkeleton.BeginAnimation(OpacityProperty, null);
            TrackListSkeleton.Visibility = Visibility.Collapsed;
            SearchArtistsSkeleton.Visibility = Visibility.Collapsed;
        }

        TracksListBox.IsHitTestVisible = true;
        if (animateReveal)
        {
            AnimateTrackListReveal();
        }
        else
        {
            TracksListBox.BeginAnimation(OpacityProperty, null);
            TracksListBox.Opacity = 1.0;
            TracksListTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            TracksListTranslate.Y = 0;
        }
    }

    private void AnimateTrackListReveal()
    {
        // Restore base values even when the skeleton is leaving or motion is off.
        TracksListBox.Opacity = 1;
        TracksListTranslate.Y = 0;
        if (!SystemParameters.ClientAreaAnimation || PlaybackVisualsSuspended)
        {
            TracksListBox.BeginAnimation(OpacityProperty, null);
            TracksListTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            return;
        }
        bool playlist = IsPlaylistView;
        const int leadInMs = 32;
        TracksListBox.StageViewport(leadInMs);
        TracksListBox.BeginAnimation(OpacityProperty, CatalogMotion(0, 1, playlist ? 410 : 320, leadInMs));
        TracksListTranslate.BeginAnimation(TranslateTransform.YProperty, CatalogMotion(playlist ? 18 : 14, 0, playlist ? 520 : 365, leadInMs));
        if (playlist) return;

        if (SearchArtistsSection.Visibility == Visibility.Visible)
        {
            var artistDur = TimeSpan.FromMilliseconds(240);
            SearchArtistsSection.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, artistDur) { EasingFunction = SharedEaseOutQuart });
            SearchArtistsTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10.0, 0.0, artistDur) { EasingFunction = SharedEaseOutQuart });
        }
    }

    private void ResetTracksScroll(double verticalOffset = 0)
    {
        if (FindDescendant<ScrollViewer>(TracksListBox) is ScrollViewer sv)
        {
            CancelWheelScroll(sv);
            sv.ScrollToVerticalOffset(verticalOffset);
        }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;
            var nested = FindDescendant<T>(child);
            if (nested != null)
                return nested;
        }
        return null;
    }

    private void MarkUserActivity() => ResumeAmbientMotion();

    private string? PlaylistCacheKey(string page, MusicSource source) =>
        LocalCacheService.LibraryScope(source, Account(source)) is { } scope ? $"{scope}_{page}" : null;

    private void SaveNativeTracks(string page, MusicSource source, List<TrackItem> tracks)
    {
        // Capture the account on the UI thread, before queuing any IO.
        if (PlaylistCacheKey(page, source) is not { } key ||
            tracks.Any(t => t.Source != source || t.IsImported)) return;
        _incompletePlaylists.Remove(key);
        CachePlaylistInMemory(key, tracks);
        _ = Task.Run(() => LocalCacheService.SavePlaylistTracks(key, tracks));
    }

    private void ForgetCachedPlaylist(PlaylistItem playlist)
    {
        if (PlaylistCacheKey($"pl_{playlist.Id}", playlist.Source) is { } key)
            _playlistMemoryCache.Remove(key);
    }

    private void CachePlaylistInMemory(string key, List<TrackItem> tracks)
    {
        // 保留最近访问的 3 个歌单在内存（最小化/全屏自动清空），快速来回切换零磁盘反序列化卡顿
        if (!_playlistMemoryCache.ContainsKey(key) && _playlistMemoryCache.Count >= 3)
        {
            string? active = PlaylistCacheKey(_activeViewKey, _activeSource);
            var oldestKey = _playlistMemoryCache.Keys.FirstOrDefault(k => k != active);
            if (oldestKey != null)
                _playlistMemoryCache.Remove(oldestKey);
        }
        _playlistMemoryCache[key] = tracks;
    }

    private void ReleaseHiddenArtistVisuals()
    {
        if (ArtistProfileView.Visibility == Visibility.Visible)
            return;
        if (_artistAlbums.Count == 0 && _artistTopSongs9.Count == 0 && ArtistHeroAvatarBrush.ImageSource == null)
            return;

        ArtistHeroAvatarBrush.ImageSource = null;
        ArtistLatestCover.Source = null;
        ArtistBioBlurBg.Source = null;
        _artistTopSongs9.Clear();
        _artistAlbums.Clear();
    }

    private async Task RefreshDiscoverInBackgroundAsync(bool showSpinner)
    {
        int sourceGeneration = _sourceSwitchGen;
        if (_activeSource == MusicSource.QQ)
        {
            await RefreshQQDiscoverAsync(showSpinner);
            return;
        }

        int loadingGen = showSpinner ? BeginLoading() : 0;
        try
        {
            var plTask = _api.GetPersonalizedPlaylistsAsync(12);
            var row2Task = _api.GetTopPlaylistsAsync(12, offset: _neteaseDiscoverOffset);
            var topTask = _api.GetTopListsAsync();
            var newTask = _api.GetPersonalizedNewSongsAsync(12);
            await Task.WhenAll(plTask, row2Task, topTask, newTask);
            if (_isReallyExiting || sourceGeneration != _sourceSwitchGen || _activeSource != MusicSource.Netease) return;

            var list = plTask.Result;
            if (list.Count > 0)
            {
                _discoverPlaylists.Clear();
                foreach (var p in list.Take(12)) _discoverPlaylists.Add(p);
            }

            var row2 = row2Task.Result;
            if (row2.Count > 0)
            {
                _discoverPlaylistsRow2.Clear();
                foreach (var p in row2.Take(12)) _discoverPlaylistsRow2.Add(p);
                DiscoverRow2Section.Visibility = Visibility.Visible;
            }
            else if (list.Count > 12)
            {
                _discoverPlaylistsRow2.Clear();
                foreach (var p in list.Skip(12)) _discoverPlaylistsRow2.Add(p);
                DiscoverRow2Section.Visibility = _discoverPlaylistsRow2.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }

            var tops = topTask.Result;
            if (tops.Count > 0)
            {
                _topLists.Clear();
                foreach (var t in tops.Take(12)) _topLists.Add(t);
                TopListsSection.Visibility = Visibility.Visible;
                _ = EnrichTopListCoversAsync(_topLists.ToList());
            }

            var news = newTask.Result;
            if (news.Count > 0)
            {
                _newSongs.Clear();
                foreach (var s in news) _newSongs.Add(s);
            }
        }
        catch (Exception ex)
        {
            if (showSpinner) ShowToast($"加载推荐内容失败：{ex.Message}");
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    /// <summary>将官方排行榜封面替换为各榜第 1 首歌曲的高清专辑封面。</summary>
    private async Task EnrichTopListCoversAsync(List<PlaylistItem> charts)
    {
        var tasks = charts.Select(async chart =>
        {
            var firstCover = await _api.GetPlaylistFirstTrackCoverAsync(chart.Id);
            if (!string.IsNullOrEmpty(firstCover))
            {
                _ = Dispatcher.BeginInvoke(() => chart.CoverUrl = firstCover);
            }
        });
        await Task.WhenAll(tasks);
    }

    /// <summary>QQ 音源的首页：公开推荐歌单 + 新歌速递（匿名即可用）。</summary>
    private async Task RefreshQQDiscoverAsync(bool showSpinner)
    {
        int sourceGeneration = _sourceSwitchGen;
        int loadingGen = showSpinner ? BeginLoading() : 0;
        try
        {
            var plTask = _qq.GetRecommendPlaylistsAsync(12, from: 0);
            var row2Task = _qq.GetRecommendPlaylistsAsync(12, from: 12 + _qqDiscoverOffset);
            var newTask = _qq.GetNewSongsAsync(5);
            await Task.WhenAll(plTask, row2Task, newTask);
            if (_isReallyExiting || sourceGeneration != _sourceSwitchGen || _activeSource != MusicSource.QQ) return;

            var list = plTask.Result;
            if (list.Count > 0)
            {
                _discoverPlaylists.Clear();
                foreach (var p in list.Take(12)) _discoverPlaylists.Add(p);
            }

            var row2 = row2Task.Result;
            if (row2.Count > 0)
            {
                _discoverPlaylistsRow2.Clear();
                foreach (var p in row2.Take(12)) _discoverPlaylistsRow2.Add(p);
                DiscoverRow2Section.Visibility = Visibility.Visible;
            }

            _topLists.Clear();
            TopListsSection.Visibility = Visibility.Collapsed;

            var news = newTask.Result;
            if (news.Count > 0)
            {
                _newSongs.Clear();
                foreach (var s in news.Take(12)) _newSongs.Add(s);
            }

            if (list.Count == 0 && news.Count == 0)
                ShowToast("QQ 音乐推荐内容暂时取不到，检查一下网络");

            // 首页顶部的「每日推荐」横幅也要跟着换成 QQ 的数据
            _ = LoadDailyBannerPreviewAsync();
        }
        catch (Exception ex)
        {
            if (showSpinner) ShowToast($"加载 QQ 音乐推荐失败：{ex.Message}");
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    /// <summary>点击「换一批」：按分页偏移拉取全新 12 个精选好歌单并平滑过渡呈现。</summary>
    private async void RefreshDiscoverRow2Btn_Click(object sender, RoutedEventArgs e)
    {
        if (_refreshingDiscoverRow2)
            return;
        var source = _activeSource;
        int generation = _sourceSwitchGen;
        _refreshingDiscoverRow2 = true;
        RefreshDiscoverRow2Btn.IsEnabled = false;

        try
        {
            var easeOut = new QuarticEase { EasingMode = EasingMode.EaseOut };
            DiscoverPlaylistsRow2Grid.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, 0.28, TimeSpan.FromMilliseconds(140)));

            List<PlaylistItem> nextBatch;
            if (_activeSource == MusicSource.QQ)
            {
                _qqDiscoverOffset = (_qqDiscoverOffset + 12) % 84;
                nextBatch = await _qq.GetRecommendPlaylistsAsync(12, from: 12 + _qqDiscoverOffset);
            }
            else
            {
                _neteaseDiscoverOffset = (_neteaseDiscoverOffset + 12) % 180;
                nextBatch = await _api.GetTopPlaylistsAsync(12, offset: _neteaseDiscoverOffset);
            }

            if (_activeSource != source || generation != _sourceSwitchGen || _isReallyExiting) return;
            if (nextBatch.Count > 0)
            {
                _discoverPlaylistsRow2.Clear();
                foreach (var p in nextBatch.Take(12))
                    _discoverPlaylistsRow2.Add(p);
                DiscoverPlaylistsRow2Scroll.ScrollToHorizontalOffset(0);
                SaveStartupCache();
            }

            DiscoverPlaylistsRow2Grid.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = easeOut });
            DiscoverRow2Translate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(18.0, 0.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = easeOut });
        }
        catch (Exception ex)
        {
            if (generation != _sourceSwitchGen || _isReallyExiting) return;
            DiscoverPlaylistsRow2Grid.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(160)));
            ShowToast($"刷新精选歌单失败：{ex.Message}");
        }
        finally
        {
            if (generation != _sourceSwitchGen && !_isReallyExiting)
                DiscoverPlaylistsRow2Grid.BeginAnimation(OpacityProperty, null);
            RefreshDiscoverRow2Btn.IsEnabled = true;
            _refreshingDiscoverRow2 = false;
        }
    }

    private void SaveStartupCache()
    {
        var curTrack = _player.CurrentTrack;
        var queue = _player.Queue;
        List<TrackItem> savedQueue = [];
        if (queue.Count > 0)
        {
            int start = Math.Max(0, _player.CurrentQueueIndex - 15);
            savedQueue = queue.Skip(start).Take(50).ToList();
        }

        LocalCacheService.Save(new StartupCacheData
        {
            LibraryOwner = LocalCacheService.LibraryScope(_activeSource, Account(_activeSource)),
            User = _api.CurrentUser,
            UserPlaylists = _userPlaylists.ToList(),
            DiscoverPlaylists = _discoverPlaylists.Concat(_discoverPlaylistsRow2).ToList(),
            TopLists = _topLists.ToList(),
            NewSongs = _newSongs.ToList(),
            LikedSongIds = _likedSongIds.ToList(),
            LastPlayedTrack = curTrack,
            LastQueue = savedQueue,
            LastQueueSourceName = _queueSourceName
        });
    }

    /// <summary>启动时将上次听到的歌曲恢复到播控栏与播放队列（仅展示与预备，不自动出声）。</summary>
    private void RestoreLastPlayedTrack(StartupCacheData? cached)
    {
        if (_player.CurrentTrack != null || _settings.QueueWasCleared)
            return;

        var lastTrack = cached?.LastPlayedTrack;
        if (lastTrack == null)
            return;

        var restoredQueue = cached?.LastQueue is { Count: > 0 } q
            ? q
            : [lastTrack];

        if (!restoredQueue.Any(t => AudioPlayerService.SameSong(t, lastTrack)))
            restoredQueue.Insert(0, lastTrack);

        SyncLikedFlags(restoredQueue);
        ReplacePlaybackQueue(restoredQueue, lastTrack, !string.IsNullOrWhiteSpace(cached?.LastQueueSourceName)
            ? cached.LastQueueSourceName
            : string.Empty);
        OnTrackChanged(lastTrack);

        if (lastTrack.DurationMs > 0)
        {
            var durText = FormatTime(TimeSpan.FromMilliseconds(lastTrack.DurationMs));
            BigTotalTimeText.Text = durText;
            _lastTotalTimeText = durText;
        }

        _ = LoadArtworkAndAmbientAsync(lastTrack, CancellationToken.None);
        _ = LoadLyricsAsync(lastTrack, CancellationToken.None);
    }

    private void RenderUserHeader(UserProfile user)
    {
        if (!user.IsLoggedIn)
        {
            UserNameText.Text = "未登录";
            UserSubText.Text = "点击扫码登录网易云";
            LogoutBtn.Visibility = Visibility.Collapsed;
            ClearUserAvatar();
            UpdateDiscoverGreeting(null);
            UpdateSourceVisuals();
            return;
        }
        UserNameText.Text = user.Nickname;
        UserSubText.Text = user.VipType > 0 ? "黑胶 VIP" : "网易云音乐";
        LogoutBtn.Visibility = Visibility.Visible;
        AvatarPlaceholder.Visibility = UserAvatarBrush.ImageSource == null ? Visibility.Visible : Visibility.Collapsed;
        UpdateDiscoverGreeting(user.Nickname);
        UpdateSourceVisuals();
    }

    private readonly AccountAvatarLoader _accountAvatar = new();

    private Task LoadUserAvatarAsync(string avatarUrl)
    {
        var source = _activeSource;
        long owner = source == MusicSource.QQ ? _qq.LoginGeneration : _api.CurrentUser.UserId;
        return _accountAvatar.LoadAsync(source, owner, avatarUrl,
            url => _imageCache.GetImageAsync(url, 96),
            () => !_isReallyExiting && _activeSource == source && (source == MusicSource.QQ
                ? _qq.HasCookie && owner == _qq.LoginGeneration && avatarUrl == _qq.AvatarUrl
                : owner == _api.CurrentUser.UserId && owner > 0),
            image =>
            {
                UserAvatarBrush.ImageSource = image;
                AvatarPlaceholder.Visibility = image == null ? Visibility.Visible : Visibility.Collapsed;
            });
    }

    private void ClearUserAvatar()
    {
        _accountAvatar.Reset();
        UserAvatarBrush.ImageSource = null;
        AvatarPlaceholder.Visibility = Visibility.Visible;
    }

    #region User Account & Navigation

    private async Task ApplyUserProfileAsync(UserProfile user)
    {
        if (_activeSource != MusicSource.Netease || user.UserId != _api.CurrentUser.UserId) return;
        RenderUserHeader(user);
        if (user.IsLoggedIn)
        {
            var avatarTask = LoadUserAvatarAsync(user.AvatarUrl);
            long likeRevision = _neteaseLikeRevision;
            var likedTask = _api.GetLikedSongIdsAsync(user.UserId);
            var plsTask = _api.GetUserPlaylistsAsync(user.UserId);
            var albumsTask = _api.GetCollectedAlbumsAsync(50);
            try
            {
                var pls = await plsTask;
                if (_activeSource != MusicSource.Netease || user.UserId != _api.CurrentUser.UserId) return;
                // 网易云列表接口的摘要 trackCount 经常与详情真实 trackIds 相差 1-2 首；
                // 若本地已核对过真实数量且差值在 2 首以内，保持已核对数量，避免每次打开先显示 1538 点开又变 1539
                var prevCounts = _userPlaylists.ToDictionary(x => x.Id, x => x.TrackCount);
                foreach (var p in pls)
                {
                    if (prevCounts.TryGetValue(p.Id, out int verified) && verified > 0 && Math.Abs(verified - p.TrackCount) <= 2)
                        p.TrackCount = verified;
                }
                _userPlaylists.Clear();
                foreach (var p in pls) _userPlaylists.Add(p);
                SyncSidebarPlaylistGroups();
            }
            catch
            {
                if (_userPlaylists.Count == 0)
                    ShowToast("获取个人歌单失败");
            }
            try
            {
                var albums = await albumsTask;
                if (_activeSource != MusicSource.Netease || user.UserId != _api.CurrentUser.UserId) return;
                _collectedAlbums.Clear();
                foreach (var a in albums) _collectedAlbums.Add(a);
                SyncSidebarAlbumGroup();
            }
            catch { }

            var liked = await likedTask;
            if (_activeSource != MusicSource.Netease || user.UserId != _api.CurrentUser.UserId) return;
            if (liked != null && likeRevision == _neteaseLikeRevision)
            {
                _likedSongIds = liked;
                SyncLoadedLikes();
            }
            _ = LoadDailyBannerPreviewAsync();
            await avatarTask;
        }
        else
        {
            _userPlaylists.Clear();
            _collectedAlbums.Clear();
            SyncSidebarPlaylistGroups();
            SyncSidebarAlbumGroup();
            _likedSongIds.Clear();
            SyncLikedFlags(_allTracksInView);
        }
    }

    private int _dailyPreviewVersion;
    private int _dailyPageVersion;

    private void ResetDailyPreview()
    {
        ++_dailyPreviewVersion;
        _dailyPreviewTracks = [];
        DailyBannerSubText.Text = "根据你的音乐口味每日更新";
        DailyPreview1.Text = DailyPreview2.Text = DailyPreview3.Text = string.Empty;
        DailyCoverFront.Source = DailyCoverBack.Source = null;
    }

    private async Task LoadDailyBannerPreviewAsync()
    {
        try
        {
            List<TrackItem> tracks;
            int version = ++_dailyPreviewVersion;
            var source = _activeSource;
            var owner = Account(source);
            bool Current() => version == _dailyPreviewVersion && _activeSource == source && Account(source) == owner;
            var cacheKey = source == MusicSource.QQ ? "qq_daily_recommend" : "daily_recommend";
            bool personal = true;
            if (source == MusicSource.QQ)
            {
                tracks = await _qq.GetDailyRecommendAsync();
                if (!Current()) return;
                personal = tracks.Count > 0;
                if (!personal) tracks = await _qq.GetChartSongsAsync(26, 0, 12);
                if (tracks.Count == 0) return;
            }
            else
            {
                if (!_api.CurrentUser.IsLoggedIn) return;
                tracks = await _api.GetDailyRecommendSongsAsync();
                if (tracks.Count == 0) return;
            }

            if (!Current()) return;
            if (personal) SaveNativeTracks(cacheKey, source, tracks);
            _dailyPreviewTracks = tracks;
            DailyPreview1.Text = DailyPreview2.Text = DailyPreview3.Text = string.Empty;

            DailyBannerSubText.Text = $"{string.Join("、", tracks.Take(3).Select(t => t.Artists))} 等 {tracks.Count} 首";
            if (tracks.Count > 0) DailyPreview1.Text = $"01   {tracks[0].Name} - {tracks[0].Artists}";
            if (tracks.Count > 1) DailyPreview2.Text = $"02   {tracks[1].Name} - {tracks[1].Artists}";
            if (tracks.Count > 2) DailyPreview3.Text = $"03   {tracks[2].Name} - {tracks[2].Artists}";

            var front = await _imageCache.GetImageAsync(tracks[0].CoverUrl, 200);
            if (!Current()) return;
            DailyCoverFront.Source = front;
            if (tracks.Count < 2) DailyCoverBack.Source = null;
            if (tracks.Count > 1)
            {
                var back = await _imageCache.GetImageAsync(tracks[1].CoverUrl, 200);
                if (!Current()) return;
                DailyCoverBack.Source = back;
            }
        }
        catch { }
    }

    private async void UserCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        if (_isSidebarCollapsed)
        {
            SetSidebarCollapsed(false, animate: true);
            e.Handled = true;
            return;
        }

        await OpenAccountActionAsync();
    }

    private async void AvatarButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isSidebarCollapsed)
        {
            SetSidebarCollapsed(false, animate: true);
            return;
        }

        await OpenAccountActionAsync();
    }

    private async Task OpenAccountActionAsync()
    {
        if (_activeSource == MusicSource.QQ)
        {
            if (_qq.NeedsLogin)
            {
                SettingsQQAuth_Click(SettingsQQAuthBtn, new RoutedEventArgs());
                return;
            }
            if (_qq.HasCookie)
            {
                ShowToast("QQ 音乐已登录");
                return;
            }

            await EnsureQQLoginAsync();
            return;
        }

        await PromptNeteaseLoginAsync();
    }

    /// <summary>
    /// 网易云登录提示：已登录直接返回，否则弹应用内扫码面板并刷新账号信息。
    /// 以前这里靠 UserCard_Click(this, null!) 硬调事件处理器，e 为 null 时会 NRE。
    /// </summary>
    private async Task PromptNeteaseLoginAsync()
    {
        if (_api.CurrentUser.IsLoggedIn)
            return;

        if (!await ShowLoginOverlayAsync(MusicSource.Netease))
            return;

        await ApplyUserProfileAsync(_api.CurrentUser);
        SaveStartupCache();
        ShowToast($"欢迎回来，{_api.CurrentUser.Nickname}");
    }

    private async void LogoutBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        if (_activeSource == MusicSource.QQ)
        {
            ResetFreeListenSession(MusicSource.QQ);
            ForgetAccount(MusicSource.QQ);
            _qq.ClearCookie();
            _playbackRevisions.Advance(MusicSource.QQ);
            InvalidatePlaybackArtifacts(MusicSource.QQ);
            QQCookieStatusText.Text = "QQ 音乐：尚未配置 Cookie";
            await RefreshAccountPanelAsync();
            SaveStartupCache();
            ShowToast("已退出 QQ 音乐");
            return;
        }

        ResetFreeListenSession(MusicSource.Netease);
        ForgetAccount(MusicSource.Netease);
        _api.Logout();
        await ApplyUserProfileAsync(_api.CurrentUser);
        UpdateSourceVisuals();
        SaveStartupCache();
        ShowToast("已退出登录");
    }

    private NavigationEntry? PushNavAction(Func<Task> action, AlbumItem? selectedAlbum = null)
    {
        EndAlbumLoading();
        EndBatchForNavigation();
        var returning = _returning;
        _returning = null;
        if (returning == null) RememberLocalPage();
        if (returning == null && _currentNavAction != null)
        {
            _navHistory.Push(CaptureNavigation(_currentNavAction, selectedAlbum));
            if (_navHistory.Count > 25)
            {
                // Keep history bounded
                var keep = _navHistory.Take(20).Reverse().ToList();
                _navHistory.Clear();
                foreach (var item in keep) _navHistory.Push(item);
            }
        }
        _pendingTrackPosition = returning?.Tracks;
        _currentNavAction = action;
        UpdateBackButtonState();
        return returning;
    }

    private void UpdateBackButtonState()
    {
        bool canBack = _navHistory.Count > 0;
        BackNavBtn.IsEnabled = canBack;
        BackNavBtn.Opacity = canBack ? 1.0 : 0.35;
    }

    private async void BackNavBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_navHistory.Count == 0) return;
        var prev = _navHistory.Pop();
        try
        {
            // Only the synchronous navigation entry belongs to Back. Further clicks
            // while its network request is pending start new visits as usual.
            _returning = prev;
            Task loading;
            try { loading = prev.Open(); }
            finally { _returning = null; }
            await loading;
        }
        catch (Exception ex)
        {
            ShowToast($"返回失败：{ex.Message}");
        }
        finally
        {
            UpdateBackButtonState();
        }
    }

    private void BrandHome_Click(object sender, MouseButtonEventArgs e)
    {
        NavDiscover_Click(this, new RoutedEventArgs());
    }

    private bool _isSidebarCollapsed;
    private int _sidebarAnimGen;
    private bool _isSidebarAnimating;

    private void SidebarCollapseBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarCollapsed(!_isSidebarCollapsed, animate: true);
    }

    private void SidebarLogo_Click(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        if (_isSidebarCollapsed)
        {
            SetSidebarCollapsed(false, animate: true);
            return;
        }
        BrandHome_Click(sender, e);
    }

    private static readonly IEasingFunction SharedEaseOutQuint = CreateFrozenEase(new QuinticEase { EasingMode = EasingMode.EaseOut });
    private static readonly IEasingFunction SharedDrawerEase = CreateFrozenEase(new PowerEase { Power = 3.6, EasingMode = EasingMode.EaseOut });
    private static readonly IEasingFunction SharedAppleSpringRail = CreateFrozenEase(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.30 });
    private static readonly IEasingFunction SharedAppleSpringDrawer = CreateFrozenEase(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.22 });
    private static readonly IEasingFunction SharedAppleSpringContent = CreateFrozenEase(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.14 });
    private static readonly IEasingFunction SharedFastFadeOut = CreateFrozenEase(new QuadraticEase { EasingMode = EasingMode.EaseIn });

    private static T CreateFrozenEase<T>(T ease) where T : Freezable
    {
        ease.Freeze();
        return ease;
    }

    private bool _focusSidebarSearch;

    public static readonly DependencyProperty SidebarDetailOpacityProperty = DependencyProperty.Register(
        nameof(SidebarDetailOpacity), typeof(double), typeof(MainWindow), new PropertyMetadata(1.0));

    public double SidebarDetailOpacity
    {
        get => (double)GetValue(SidebarDetailOpacityProperty);
        set => SetValue(SidebarDetailOpacityProperty, value);
    }

    private readonly HashSet<TrackTextSlot> _resizingCells = [];
    private bool _reservedTrackScrollBar;

    internal bool DeferTrackTrim(TrackTextSlot cell)
    {
        if (!_isSidebarAnimating) return false;
        _resizingCells.Add(cell);
        return true;
    }

    private void SetSidebarCollapsed(bool collapsed, bool animate)
    {
        _isSidebarCollapsed = collapsed;
        int animGen = ++_sidebarAnimGen;
        if (_settings.IsSidebarCollapsed != collapsed)
        {
            _settings.IsSidebarCollapsed = collapsed;
            if (!_initializingSettings)
                AppSettingsService.SaveAsync(_settings);
        }

        if (collapsed)
        {
            _focusSidebarSearch = false;
            DismissSearchSuggestions();
        }
        SidebarLogoBtn.ToolTip = collapsed ? "展开侧边栏" : "返回主页";

        const double WCollapsed = 64.0;
        const double WExpanded = 248.0;
        const double Delta = WExpanded - WCollapsed; // 184px

        if (!SystemParameters.ClientAreaAnimation) animate = false;

        if (SidebarDrawerBackdrop != null) SidebarDrawerBackdrop.Visibility = Visibility.Collapsed;
        if (ContentSwitchTranslate != null) { ContentSwitchTranslate.BeginAnimation(TranslateTransform.XProperty, null); ContentSwitchTranslate.X = 0; }
        if (TopPlayerBarTranslate != null) { TopPlayerBarTranslate.BeginAnimation(TranslateTransform.XProperty, null); TopPlayerBarTranslate.X = 0; }
        if (SidebarSlideTranslate != null) { SidebarSlideTranslate.BeginAnimation(TranslateTransform.XProperty, null); SidebarSlideTranslate.X = 0; }
        if (MainContentContainer != null) { MainContentContainer.CacheMode = null; MainContentContainer.Margin = new Thickness(-Delta, 0, 0, 0); }

        // Reversals start at the currently displayed width, including fractional DIPs.
        double from = SidebarContainer.Width;
        double to = collapsed ? WCollapsed : WExpanded;
        double opacity = SidebarDetailOpacity;
        double targetOpacity = collapsed ? 0 : 1;
        _isSidebarAnimating = animate && Math.Abs(from - to) > 0.01;
        SetSidebarLiveGlassActive(NormalizedGlassIntensity == "High");

        // Auto tries the full viewport first, then subtracts the scrollbar
        // and measures every row again. While the sidebar moves, keep an
        // already-visible scrollbar. Restore Auto even on a cancelled reversal.
        if (_isSidebarAnimating && !_reservedTrackScrollBar && TracksListBox.IsVisible &&
            ScrollViewer.GetVerticalScrollBarVisibility(TracksListBox) == ScrollBarVisibility.Auto &&
            FindDescendant<ScrollViewer>(TracksListBox)?.ComputedVerticalScrollBarVisibility == Visibility.Visible)
        {
            _reservedTrackScrollBar = true;
            TracksListBox.SetCurrentValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Visible);
        }

        void Finish()
        {
            if (animGen != _sidebarAnimGen) return;
            _isSidebarAnimating = false;
            if (_reservedTrackScrollBar)
            {
                _reservedTrackScrollBar = false;
                TracksListBox.SetCurrentValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
            }
            foreach (var cell in _resizingCells) cell.InvalidateMeasure();
            _resizingCells.Clear();
            SidebarContainer.Width = to;
            SidebarLayoutSpacer.Width = to - WCollapsed;
            SidebarDetailOpacity = targetOpacity;
            SidebarContainer.BeginAnimation(WidthProperty, null);
            SidebarLayoutSpacer.BeginAnimation(WidthProperty, null);
            BeginAnimation(SidebarDetailOpacityProperty, null);
            QueueSidebarLens();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (animGen != _sidebarAnimGen) return;
                if (animate && BrowsingLocalCards)
                    LayOutLocalCards(PlaylistFilterBox.Text, resizing: true);
                UpdateGlassBackdropRects();
                if (_focusSidebarSearch && !collapsed)
                {
                    _focusSidebarSearch = false;
                    SearchBox.Focus();
                    SearchBox.SelectAll();
                }
            });
        }

        if (!_isSidebarAnimating)
        {
            Finish();
            return;
        }

        double ms = (collapsed ? 440 : 390) * Math.Sqrt(Math.Abs(from - to) / Delta);
        int fps = EffectiveAnimationFps;
        DoubleAnimation Transition(double start, double end, double duration)
        {
            var animation = new DoubleAnimation(start, end, TimeSpan.FromMilliseconds(duration))
                { EasingFunction = SharedEaseInOutSine };
            if (_settings.TargetFps > 0) Timeline.SetDesiredFrameRate(animation, fps);
            return animation;
        }

        // The icons never fade or change parents. Leave enough room for text before revealing it.
        var width = Transition(from, to, ms);
        var spacer = Transition(from - WCollapsed, to - WCollapsed, ms);
        var detail = Transition(opacity, targetOpacity, ms * (collapsed ? 0.40 : 0.55));
        detail.BeginTime = TimeSpan.FromMilliseconds(collapsed || opacity > 0 ? 0 : ms * 0.42);
        width.Completed += (_, _) => Finish();
        SidebarDetailOpacity = opacity;
        BeginAnimation(SidebarDetailOpacityProperty, detail);
        SidebarContainer.BeginAnimation(WidthProperty, width);
        SidebarLayoutSpacer.BeginAnimation(WidthProperty, spacer);
    }

    private void SidebarGlassClipHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is UIElement { Clip: RectangleGeometry clip })
            clip.Rect = new Rect(e.NewSize);
        if (_isSidebarAnimating)
            SyncLiveViewportGlassBrush(UnifiedSidebar, SidebarLiveBackdrop, SidebarLiveBrush);
    }

    private void SidebarToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        SetSidebarCollapsed(!_isSidebarCollapsed, animate: true);
    }

    private void UpdateLikedSongsShortcut()
    {
        TracksListBox.IsLikedSongsView = _likedPlaylist is { } liked && liked.Source == _activeSource &&
            _currentSourcePlaylistId == liked.Id && _activeViewKey == $"pl_{liked.Id}";
    }

    private void UpdateNavIndicators()
    {
        if (NavDiscoverBtn == null) return;
        UpdateLikedSongsShortcut();
        bool playlist = !_isLyricsViewOpen && IsPlaylistView;
        foreach (var item in _createdPlaylists.Concat(_favPlaylists))
            item.IsActive = playlist && item.Id == _currentSourcePlaylistId;
        if (!playlist)
        {
            UserPlaylistsList.SelectedItem = null;
            FavPlaylistsList.SelectedItem = null;
        }
        if (!_activeViewKey.StartsWith("album_", StringComparison.Ordinal) &&
            !_activeViewKey.StartsWith("qq_album_", StringComparison.Ordinal))
            FavAlbumsList.SelectedItem = null;

        ApplySidebarChoices();
        UpdateLocalMusicVisibility();
        UpdateHistoryVisibility();
        QueueSidebarLens();
    }

    private void SidebarDrawerBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_isSidebarCollapsed)
            SetSidebarCollapsed(true, animate: true);
    }

    private void SetSidebarDrawerOpen(bool open)
    {
        // 侧边栏已升级为常驻悬浮圆角玻璃岛（iPadOS 26 / Apple Music 风格），无需再收起为窄轨
        _isSidebarDrawerOpen = true;
        if (!open)
            DismissSearchSuggestions();
    }

    private void UpdateDiscoverHeadings()
    {
        bool isQQ = _activeSource == MusicSource.QQ;
        ViewTitleText.Text = isQQ ? "QQ 音乐" : "探索推荐";
        ViewSubtitleText.Text = isQQ ? "为你精选 QQ 音乐的热歌与新碟" : "为你精选网易云热门歌单";
    }

    private async Task LoadDiscoverAsync()
    {
        SetSidebarDrawerOpen(false);
        var returning = PushNavAction(LoadDiscoverAsync);

        // 首页也是一个“视图”，必须声明自己的 key：否则返回首页后，
        // 仍在飞行中的歌单/歌手请求会通过 _activeViewKey 校验把首页的曲目集覆盖掉。
        _activeViewKey = "discover";
        UpdateNavIndicators();
        _currentSourcePlaylistId = 0;

        UpdateDiscoverHeadings();

        DiscoverView.Visibility = Visibility.Visible;
        ArtistProfileView.Visibility = Visibility.Collapsed;
        ReleaseHiddenArtistVisuals();
        TrackListView.Visibility = Visibility.Collapsed;
        TrackHeaderPanel.Visibility = Visibility.Collapsed;
        HeroActionRow.Visibility = Visibility.Collapsed;
        HideHeroCover();
        AnimateContentSwitch();

        if (returning?.Home is { } home && home.Source == _activeSource)
        {
            DiscoverView.ScrollToVerticalOffset(home.Top);
            DiscoverPlaylistsScroll.ScrollToHorizontalOffset(home.Playlists);
            DiscoverPlaylistsRow2Scroll.ScrollToHorizontalOffset(home.More);
            TopListsScroll.ScrollToHorizontalOffset(home.Charts);
        }

        if (_discoverPlaylists.Count > 0 && _newSongs.Count > 0)
            return;

        await RefreshDiscoverInBackgroundAsync(showSpinner: _discoverPlaylists.Count == 0);
    }

    private void DailyBanner_Click(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        NavDaily_Click(this, new RoutedEventArgs());
    }

    private async void DailyBannerPlay_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var source = _activeSource;
        if (source == MusicSource.Netease && !_api.CurrentUser.IsLoggedIn)
        {
            ShowToast("请先扫码登录查看每日推荐");
            await PromptNeteaseLoginAsync();
            return;
        }

        var owner = Account(source);
        List<TrackItem> tracks;
        try
        {
            tracks = _dailyPreviewTracks.Count > 0
                ? _dailyPreviewTracks
                : source == MusicSource.QQ
                    ? await _qq.GetDailyRecommendAsync()
                    : await _api.GetDailyRecommendSongsAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"获取每日推荐失败：{ex.Message}");
            return;
        }

        if (source != _activeSource || owner != Account(source)) return;
        if (tracks.Count == 0)
        {
            ShowToast("暂未获取到每日推荐，请稍后重试");
            return;
        }
        ReplacePlaybackQueue(tracks, tracks[0], source == MusicSource.QQ ? "QQ 音乐每日推荐" : "每日推荐");
        await PlayTrackAsync(tracks[0]);
    }

    private async void NewSongCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            ReplacePlaybackQueue(_newSongs, track, _activeSource == MusicSource.QQ ? "QQ 音乐新歌速递" : "新歌速递");
            await PlayTrackAsync(track);
        }
    }

    /// <summary>主页 / 每日推荐 / 漫游 现在两个音源都有；只有网易云歌单类内容需要切回网易云。</summary>
    private bool RequireNeteaseSource()
    {
        if (_activeSource == MusicSource.Netease)
            return true;

        ShowToast("这是网易云专属内容，先在左侧切回网易云音源");
        return false;
    }

    private async void NavDiscover_Click(object sender, RoutedEventArgs e)
    {
        UserPlaylistsList.SelectedItem = null;
        await LoadDiscoverAsync();
    }

    private async void NavDaily_Click(object sender, RoutedEventArgs e)
    {
        await OpenDailyRecommendAsync();
    }

    private bool _startingRoam;
    private IInputElement? _roamReturnFocus;

    private void ShowRoamPrompt()
    {
        if (RoamPrompt.IsVisible) return;
        bool order = _orderDecision != null;
        RoamIcon.Visibility = RoamOptions.Visibility = order ? Visibility.Collapsed : Visibility.Visible;
        OrderPromptText.Visibility = order ? Visibility.Visible : Visibility.Collapsed;
        if (!order)
        {
            DialogHeading.Text = "确认开始歌曲漫游吗";
            RoamAccept.Content = "开始漫游";
        }
        StopWheelScrolling();
        DismissSearchSuggestions();
        _toastCts?.Cancel();
        _roamReturnFocus = Keyboard.FocusedElement;
        RoamRemember.IsChecked = false;
        RoamPrompt.Visibility = Visibility.Visible;
        if (NormalizedGlassIntensity != "Off")
        {
            RoamAmbient.Visual = ShellAmbientHost;
            RoamScene.Visual = MainViewportLayer;
        }
        RoamCancel.Focus();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!RoamPrompt.IsVisible) return;
            SyncDialogGlass();
            if (!SystemParameters.ClientAreaAnimation) return;
            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(185)) { EasingFunction = SharedEaseOutCubic, FillBehavior = FillBehavior.Stop };
            RoamPrompt.BeginAnimation(OpacityProperty, fade);
            RoamTravel.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(245)) { EasingFunction = SharedEaseOutQuart, FillBehavior = FillBehavior.Stop });
        });
    }

    private void CloseRoamPrompt()
    {
        _orderDecision?.TrySetResult(false);
        _orderDecision = null;
        RoamPrompt.Visibility = Visibility.Collapsed;
        RoamPrompt.BeginAnimation(OpacityProperty, null);
        RoamTravel.BeginAnimation(TranslateTransform.YProperty, null);
        RoamAmbient.Visual = RoamScene.Visual = null;
        if (_roamReturnFocus is UIElement { IsVisible: true } previous) previous.Focus();
        _roamReturnFocus = null;
    }

    private void RoamBackdrop_Down(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == RoamPrompt) { CloseRoamPrompt(); e.Handled = true; }
    }

    private void ConfirmRoam_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        _settings.SkipRoamConfirmation = ChkConfirmRoam.IsChecked != true;
        AppSettingsService.SaveAsync(_settings);
    }

    private void RoamCancel_Click(object sender, RoutedEventArgs e) => CloseRoamPrompt();

    private void RoamRemember_Click(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        RoamRemember.IsChecked = RoamRemember.IsChecked != true;
        e.Handled = true;
    }

    private async void RoamAccept_Click(object sender, RoutedEventArgs e)
    {
        if (_orderDecision is { } decision)
        {
            decision.TrySetResult(true);
            CloseRoamPrompt();
            return;
        }
        if (!RoamPrompt.IsVisible || _startingRoam) return;
        if (RoamRemember.IsChecked == true)
        {
            ChkConfirmRoam.IsChecked = false;
        }
        CloseRoamPrompt();
        await BeginSidebarRoamAsync();
    }

    private async void NavRoam_Click(object sender, RoutedEventArgs e)
    {
        if (_startingRoam || RoamPrompt.IsVisible) return;
        if (!_settings.SkipRoamConfirmation && !(_isRoamingMode && _player.CurrentTrack != null))
        {
            ShowRoamPrompt();
            return;
        }
        await BeginSidebarRoamAsync();
    }

    private async Task BeginSidebarRoamAsync()
    {
        _startingRoam = true;
        MoveSidebarLens(NavRoamBtn);
        try { await StartSidebarRoamAsync(); }
        finally { _startingRoam = false; QueueSidebarLens(); }
    }

    private async Task StartSidebarRoamAsync()
    {
        SetSidebarDrawerOpen(false);
        UserPlaylistsList.SelectedItem = null;

        // If already in roaming mode with an active track, jump straight back to its lyrics view
        if (_isRoamingMode && _roamSource == _activeSource && _player.CurrentTrack != null)
        {
            OpenLyricsView_Click(this, new RoutedEventArgs());
            return;
        }

        if (_activeSource == MusicSource.QQ)
        {
            await StartQQRoamAsync();
            return;
        }

        int queueGeneration = _queueResetGeneration, sourceGeneration = _sourceSwitchGen;
        ShowToast("正在开启私人漫游...");

        try
        {
            var tracks = await _api.GetPersonalFmAsync();
            if (_isReallyExiting || sourceGeneration != _sourceSwitchGen || queueGeneration != _queueResetGeneration) return;
            if (tracks.Count == 0)
            {
                ShowToast("暂时无法获取漫游歌曲，请检查网络");
                return;
            }

            SyncLikedFlags(tracks);
            _player.Mode = PlayMode.Sequential;
            ReplacePlaybackQueue(tracks, tracks[0], "歌曲漫游", roaming: true);
            UpdatePlayModeVisual();

            // Open immersive lyrics view immediately and start playing!
            OpenLyricsView_Click(this, new RoutedEventArgs());
            await PlayTrackAsync(tracks[0]);

            // Pre-fetch one extra batch in background for endless seamless roaming
            _ = FetchMoreRoamTracksIfNeededAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"开启漫游失败：{ex.Message}");
        }
    }

    private async Task FetchMoreRoamTracksIfNeededAsync()
    {
        if (!_isRoamingMode || _isFetchingRoamBatch || _player.RemainingCount > 2)
            return;

        _isFetchingRoamBatch = true;
        try
        {
            int generation = _queueResetGeneration;
            var more = await GetMoreRoamTracksAsync();
            if (!_isReallyExiting && _isRoamingMode && generation == _queueResetGeneration && more.Count > 0)
            {
                SyncLikedFlags(more);
                _player.AppendToQueue(more);
            }
        }
        catch { }
        finally
        {
            _isFetchingRoamBatch = false;
        }
    }

    /// <summary>QQ 漫游的翻页游标（雷达接口每页 10 首）。</summary>
    private int _qqRoamPage = 1;

    /// <summary>按当前音源取下一批漫游歌曲。</summary>
    private async Task<List<TrackItem>> GetMoreRoamTracksAsync()
    {
        if (_roamSource == MusicSource.QQ)
        {
            _qqRoamPage++;
            var songs = await _qq.GetRadarSongsAsync(_qqRoamPage);

            // 同一批里可能有重复，队列里已经有的就不再追加
            var existing = _player.Queue.Select(t => t.ExternalId).ToHashSet(StringComparer.Ordinal);
            return songs.Where(s => !existing.Contains(s.ExternalId)).ToList();
        }

        return await _api.GetPersonalFmAsync();
    }

    /// <summary>QQ 音源的漫游：雷达接口匿名也能源源不断地给歌。</summary>
    private async Task StartQQRoamAsync()
    {
        int queueGeneration = _queueResetGeneration, sourceGeneration = _sourceSwitchGen;
        ShowToast("正在开启 QQ 音乐漫游...");

        try
        {
            var tracks = await _qq.GetRadarSongsAsync(1);
            if (_isReallyExiting || sourceGeneration != _sourceSwitchGen || queueGeneration != _queueResetGeneration) return;
            if (tracks.Count == 0)
            {
                ShowToast("暂时无法获取 QQ 音乐漫游歌曲，请检查网络");
                return;
            }

            _qqRoamPage = 1;
            SyncLikedFlags(tracks);
            _player.Mode = PlayMode.Sequential;
            ReplacePlaybackQueue(tracks, tracks[0], "QQ 音乐漫游", roaming: true);
            UpdatePlayModeVisual();

            OpenLyricsView_Click(this, new RoutedEventArgs());
            await PlayTrackAsync(tracks[0]);

            _ = FetchMoreRoamTracksIfNeededAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"开启漫游失败：{ex.Message}");
        }
    }

    private async Task OpenDailyRecommendAsync()
    {
        if (_activeSource == MusicSource.QQ)
        {
            await OpenQQDailyRecommendAsync();
            return;
        }

        SetSidebarDrawerOpen(false);
        UserPlaylistsList.SelectedItem = null;
        if (!_api.CurrentUser.IsLoggedIn)
        {
            ShowToast("请先扫码登录查看每日推荐");
            await PromptNeteaseLoginAsync();
            return;
        }

        PushNavAction(OpenDailyRecommendAsync);
        const string cacheKey = "daily_recommend";
        _activeViewKey = cacheKey;
        UpdateNavIndicators();
        ShowTrackView("每日推荐", "根据你的音乐口味每日更新");

        var owner = Account(MusicSource.Netease);
        int request = ++_dailyPageVersion;
        bool Current() => request == _dailyPageVersion && _activeViewKey == cacheKey &&
            _activeSource == MusicSource.Netease && Account(MusicSource.Netease) == owner;
        var cached = await GetCachedTracksAsync(cacheKey, MusicSource.Netease);
        if (!Current()) return;
        bool hasCache = cached is { Count: > 0 };
        int loadingGen = 0;
        if (hasCache)
        {
            ReplaceCurrentTracks(cached!, animateReveal: true);
            ViewSubtitleText.Text = $"今日为你推荐 {cached!.Count} 首歌曲";
        }
        else
        {
            BeginTrackListSkeleton();
            loadingGen = BeginLoading();
        }

        try
        {
            var tracks = await _api.GetDailyRecommendSongsAsync();
            if (!Current()) return;
            SaveNativeTracks(cacheKey, MusicSource.Netease, tracks);
            ReplaceCurrentTracks(tracks, animateReveal: !hasCache, backgroundRefresh: hasCache);
            ViewSubtitleText.Text = $"今日为你推荐 {tracks.Count} 首歌曲";
        }
        catch (Exception ex)
        {
            if (!hasCache && Current())
            {
                EndTrackListSkeleton(animateReveal: false);
                ShowToast($"获取每日推荐失败：{ex.Message}");
            }
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    /// <summary>QQ 音源的每日推荐。每日 30 首要登录；没登录就退到热歌榜，至少不是空白页。</summary>
    private async Task OpenQQDailyRecommendAsync()
    {
        SetSidebarDrawerOpen(false);
        UserPlaylistsList.SelectedItem = null;

        PushNavAction(OpenQQDailyRecommendAsync);
        const string cacheKey = "qq_daily_recommend";
        _activeViewKey = cacheKey;
        UpdateNavIndicators();
        ShowTrackView("QQ 音乐每日推荐", "根据你的 QQ 音乐口味每日更新");

        var owner = Account(MusicSource.QQ);
        int request = ++_dailyPageVersion;
        bool Current() => request == _dailyPageVersion && _activeViewKey == cacheKey &&
            _activeSource == MusicSource.QQ && Account(MusicSource.QQ) == owner;
        var cached = await GetCachedTracksAsync(cacheKey, MusicSource.QQ);
        if (!Current()) return;
        bool hasCache = cached is { Count: > 0 };
        int loadingGen = 0;
        if (hasCache)
        {
            ReplaceCurrentTracks(cached!, animateReveal: true);
            ViewSubtitleText.Text = $"上次为你推荐 {cached!.Count} 首歌曲";
        }
        else
        {
            BeginTrackListSkeleton();
            loadingGen = BeginLoading();
        }

        try
        {
            var tracks = await _qq.GetDailyRecommendAsync();
            if (!Current()) return;
            bool personal = tracks.Count > 0;

            if (tracks.Count == 0)
            {
                // 没登录 / 接口不给的时候退到热歌榜，保证页面有内容
                tracks = await _qq.GetChartSongsAsync(26, 0, 50);
                if (!Current()) return;
                if (tracks.Count > 0)
                    ViewSubtitleText.Text = "暂未获取到 QQ 音乐每日推荐，先看看热歌榜";
                else if (tracks.Count == 0)
                    ShowToast("QQ 音乐每日推荐需要登录后查看，热歌榜也没取到");
            }
            else
            {
                ViewSubtitleText.Text = $"今日为你推荐 {tracks.Count} 首歌曲";
            }

            if (tracks.Count > 0)
            {
                if (personal) SaveNativeTracks(cacheKey, MusicSource.QQ, tracks);

                ReplaceCurrentTracks(tracks, animateReveal: !hasCache, backgroundRefresh: hasCache);
            }
            else if (!hasCache)
            {
                EndTrackListSkeleton(animateReveal: false);
            }
        }
        catch (Exception ex)
        {
            if (!hasCache && Current())
            {
                EndTrackListSkeleton(animateReveal: false);
                ShowToast($"获取 QQ 音乐每日推荐失败：{ex.Message}");
            }
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    private async Task<List<TrackItem>?> GetCachedTracksAsync(string page, MusicSource? platform = null)
    {
        var source = platform ?? _activeSource;
        if (PlaylistCacheKey(page, source) is not { } key || _incompletePlaylists.Contains(key)) return null;
        if (_playlistMemoryCache.TryGetValue(key, out var mem))
            return mem;
        var disk = await Task.Run(() => LocalCacheService.LoadPlaylistTracks(key));
        if (disk == null || _incompletePlaylists.Contains(key) || PlaylistCacheKey(page, source) != key ||
            disk.Any(t => t == null || t.Source != source || t.IsImported)) return null;
        CachePlaylistInMemory(key, disk);
        return disk;
    }

    private bool _syncingPlaylistSelection;

    private async void UserPlaylistsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingPlaylistSelection) return;
        if (UserPlaylistsList.SelectedItem is not PlaylistItem pl)
            return;
        _syncingPlaylistSelection = true;
        try
        {
            if (FavPlaylistsList != null) FavPlaylistsList.SelectedItem = null;
            if (FavAlbumsList != null) FavAlbumsList.SelectedItem = null;
        }
        finally { _syncingPlaylistSelection = false; }
        await OpenPlaylistAsync(pl);
    }

    private async void DiscoverCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        if (sender is FrameworkElement fe && fe.Tag is PlaylistItem pl)
        {
            await OpenPlaylistAsync(pl);
        }
    }

    /// <summary>首页通透歌单封面悬停选中特效：平滑微浮 + 1.04x 轻缩放 + 毛玻璃播放按钮与光晕边框淡入（独立实例变换，绝不触发冻结异常）。</summary>
    private void CoverCard_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not Panel root) return;
        AnimateCoverCardHover(root, hovered: true);
    }

    private void CoverCard_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not Panel root) return;
        AnimateCoverCardHover(root, hovered: false);
    }

    private static void AnimateCoverCardHover(Panel root, bool hovered)
    {
        if (root.Children.Count == 0 || root.Children[0] is not Grid coverStage)
            return;

        // DataTemplate 内声明的 Transform 会被 WPF 自动 Freeze；在 C# 首次悬停时按需创建可变 TransformGroup，彻底杜绝冻结异常！
        if (coverStage.RenderTransform is not TransformGroup tg || tg.IsFrozen || tg.Children.Count < 2 ||
            tg.Children[0] is not ScaleTransform st || st.IsFrozen ||
            tg.Children[1] is not TranslateTransform tt || tt.IsFrozen)
        {
            st = new ScaleTransform(1.0, 1.0);
            tt = new TranslateTransform(0.0, 0.0);
            tg = new TransformGroup();
            tg.Children.Add(st);
            tg.Children.Add(tt);
            coverStage.RenderTransform = tg;
        }

        var dur = TimeSpan.FromMilliseconds(hovered ? 260 : 220);
        double s = hovered ? 1.04 : 1.0;
        st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(s, dur) { EasingFunction = SharedEaseOutQuart });
        st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(s, dur) { EasingFunction = SharedEaseOutQuart });
        tt.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(hovered ? -5.0 : 0.0, dur) { EasingFunction = SharedEaseOutQuart });

        if (coverStage.FindName("CoverHoverOverlay") is Border overlay)
        {
            overlay.BeginAnimation(OpacityProperty,
                new DoubleAnimation(hovered ? 1.0 : 0.0, TimeSpan.FromMilliseconds(hovered ? 180 : 160)) { EasingFunction = SharedEaseOutCubic });
        }
    }

    private bool IsPlaylistView => _activeViewKey.StartsWith("pl_", StringComparison.Ordinal);
    private int _playlistOpenGen;
    private int _playlistLoadingGen;

    private async Task OpenPlaylistAsync(PlaylistItem pl, List<TrackItem>? located = null, Action? cachedReady = null)
    {
        SetSidebarDrawerOpen(false);
        PushNavAction(() => OpenPlaylistAsync(pl));
        var cacheKey = $"pl_{pl.Id}";
        int myGen = ++_playlistOpenGen;
        string ownerId = Account(pl.Source);
        _activeViewKey = cacheKey;
        _currentSourcePlaylistId = pl.Id;

        // 立即同步展开态与收起态的选中歌单（点一次即精准高亮，无需点两次）
        _syncingPlaylistSelection = true;
        try
        {
            var createdMatch = _createdPlaylists.FirstOrDefault(x => x.Id == pl.Id);
            var favMatch = createdMatch == null ? _favPlaylists.FirstOrDefault(x => x.Id == pl.Id) : null;
            if (UserPlaylistsList != null) UserPlaylistsList.SelectedItem = createdMatch;
            if (FavPlaylistsList != null) FavPlaylistsList.SelectedItem = favMatch;
            if (FavAlbumsList != null) FavAlbumsList.SelectedItem = null;
        }
        finally { _syncingPlaylistSelection = false; }

        UpdateNavIndicators();
        ShowTrackView(pl.Name, $"共 {pl.TotalTrackCount} 首歌曲", pl.CoverUrl);
        if (pl.IsMine && pl.Source == _activeSource)
        {
            try
            {
                if (OwnerOf(pl) is { } owner)
                {
                    var snapshot = await _crossStore.LoadSnapshotAsync(owner);
                    if (myGen != _playlistOpenGen || _activeViewKey != cacheKey || Account(pl.Source) != ownerId || OwnerOf(pl) != owner) return;
                    _openPlaylist = pl;
                    _openOwner = owner;
                    _imports = snapshot.Rows;
                    _nativeOrder = snapshot.NativeOrder;
                    if (_imports.Any(row => row.Song.Source != MusicSource.Local)) _ = EnsureSecondaryLikesAsync(Other(pl.Source));
                }
            }
            catch (Exception)
            {
                if (myGen != _playlistOpenGen || _activeViewKey != cacheKey || Account(pl.Source) != ownerId) return;
                ShowToast("跨平台记录读取失败，本次仅显示在线歌单");
            }
        }

        var cached = located ?? await GetCachedTracksAsync(cacheKey, pl.Source);
        // 快速连点多个歌单时，已过期的旧任务立即丢弃，绝不把旧歌单刷进 TracksListBox
        if (myGen != _playlistOpenGen || _activeViewKey != cacheKey || Account(pl.Source) != ownerId)
            return;

        bool hasCache = cached is { Count: > 0 };
        int loadingGen = 0;
        if (hasCache)
        {
            ReplaceCurrentTracks(ComposePlaylist(pl, cached!), animateReveal: true);
            if (located != null || pl.Source == MusicSource.QQ || pl.TrackCount == 0) pl.TrackCount = cached!.Count;
            ShowPlaylistSummary(_allTracksInView);
            SyncQqPlaylistCoverFromTracks(pl, cached!, cacheKey);

            cachedReady?.Invoke();
            if (located != null)
            {
                SaveNativeTracks(cacheKey, pl.Source, located);
                return;
            }

            // 有缓存时延迟 220ms 再发起后台网络校验：快速连续翻看多个歌单时跳过中间歌单的无效网络与磁盘开销
            await Task.Delay(220);
            if (myGen != _playlistOpenGen || _activeViewKey != cacheKey || Account(pl.Source) != ownerId)
                return;
        }
        else
        {
            BeginTrackListSkeleton();
            loadingGen = _playlistLoadingGen = BeginLoading();
        }

        try
        {
            List<TrackItem> tracks;
            int total;
            if (pl.Source == MusicSource.QQ)
            {
                tracks = await _qq.GetPlaylistSongsAsync(pl.ExternalId, pl.ExternalKind);
                total = tracks.Count;
            }
            else (tracks, total) = await _api.ReadPlaylistForDisplayAsync(pl.Id);
            if (myGen != _playlistOpenGen || _activeViewKey != cacheKey || Account(pl.Source) != ownerId)
                return;

            bool changed = !hasCache || tracks.Count != cached!.Count ||
                           !tracks.Select(t => t.Id).SequenceEqual(cached.Select(t => t.Id));

            if (pl.TrackCount != total)
            {
                pl.TrackCount = total;
                SaveStartupCache();
            }

            if (tracks.Count == total) SaveNativeTracks(cacheKey, pl.Source, tracks);
            else InvalidatePartialPage(cacheKey, pl.Source);
            SyncQqPlaylistCoverFromTracks(pl, tracks, cacheKey);

            if (changed)
            {
                ReplaceCurrentTracks(ComposePlaylist(pl, tracks), animateReveal: !hasCache, backgroundRefresh: hasCache);
                ShowPlaylistSummary(_allTracksInView);
            }
            else if (!hasCache)
            {
                EndTrackListSkeleton(animateReveal: false);
            }
            if (tracks.Count < total)
                ViewSubtitleText.Text = $"共 {pl.TotalTrackCount} 首歌曲 · 部分歌曲资料暂缺";
        }
        catch (Exception ex)
        {
            if (!hasCache && myGen == _playlistOpenGen && _activeViewKey == cacheKey)
            {
                EndTrackListSkeleton(animateReveal: false);
                if (_imports.Length > 0)
                {
                    ReplaceCurrentTracks(ComposePlaylist(pl, []), animateReveal: true);
                    ViewSubtitleText.Text = "在线歌单暂不可用 · 仅显示本机添加";
                }
                ShowToast($"加载歌单失败：{ex.Message}");
            }
        }
        finally
        {
            if (loadingGen != 0 && loadingGen == _playlistLoadingGen)
                EndPlaylistLoading();
        }
    }

    private void EndPlaylistLoading()
    {
        if (_playlistLoadingGen == 0) return;
        EndLoading(_playlistLoadingGen);
        _playlistLoadingGen = 0;
    }

    private async void SingleArtist_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkContentElement { Tag: ArtistRef artist })
        {
            if (artist.IsLocal)
            {
                await OpenLocalPageAsync(new(LocalSection.Artists, LocalMusicCatalog.Key(artist.Name)));
                return;
            }
            if (!string.IsNullOrEmpty(artist.ExternalId))
                await OpenQQArtistProfileAsync(artist.ExternalId, artist.Name);
            else
                await OpenArtistProfileByIdAsync(artist.Id, artist.Name);
        }
    }

    private async void ImmersiveSingleArtist_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is System.Windows.Documents.Hyperlink { Tag: ArtistRef artist })
        {
            if (_isLyricsViewOpen)
                CloseLyricsView_Click(this, new RoutedEventArgs());
            if (artist.IsLocal)
            {
                await OpenLocalPageAsync(new(LocalSection.Artists, LocalMusicCatalog.Key(artist.Name)));
                return;
            }

            if (!string.IsNullOrEmpty(artist.ExternalId))
                await OpenQQArtistProfileAsync(artist.ExternalId, artist.Name);
            else
                await OpenArtistProfileByIdAsync(artist.Id, artist.Name);
        }
    }

    private async void TrackAlbum_Click(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            await OpenAlbumFromTrackAsync(track);
        }
    }

    private async void CurrentAlbum_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_player.CurrentTrack is TrackItem track)
        {
            if (_isLyricsViewOpen)
                CloseLyricsView_Click(this, new RoutedEventArgs());
            await OpenAlbumFromTrackAsync(track);
        }
    }

    private async Task OpenAlbumFromTrackAsync(TrackItem track)
    {
        if (track.IsLocal)
        {
            await OpenLocalPageAsync(new(LocalSection.Albums, albumTrackId: track.Id));
            return;
        }
        if (string.IsNullOrWhiteSpace(track.Album))
            return;

        // QQ 的专辑标识是 mid。按同名曲库检索可能跳去另一平台的不同版本。
        if (track.Source == MusicSource.QQ)
        {
            if (string.IsNullOrWhiteSpace(track.ExternalAlbumId))
            {
                ShowToast("该曲目暂未提供 QQ 音乐专辑信息");
                return;
            }

            await OpenAlbumAsync(new AlbumItem
            {
                Source = MusicSource.QQ,
                ExternalId = track.ExternalAlbumId,
                Name = track.Album,
                ArtistName = track.Artists,
                CoverUrl = track.CoverUrl
            });
            return;
        }

        long albumId = track.AlbumId;
        if (albumId <= 0)
        {
            var originalView = _activeViewKey;
            int albumLoadingGen = BeginLoading();
            try
            {
                albumId = await _api.SearchAlbumIdByNameAsync(track.Album, track.PrimaryArtistName);
            }
            catch
            {
                albumId = 0;
            }
            finally
            {
                EndLoading(albumLoadingGen);
            }
            if (_activeViewKey != originalView || albumLoadingGen != _loadingGeneration) return;
        }

        if (albumId > 0)
        {
            await OpenAlbumAsync(new AlbumItem
            {
                Id = albumId,
                Name = track.Album,
                CoverUrl = track.CoverUrl
            });
        }
        else
        {
            ShowToast($"未找到专辑《{track.Album}》");
        }
    }

    private async void ArtistName_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            await OpenArtistProfileAsync(track);
        }
    }

    private async void CurrentArtist_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_player.CurrentTrack is TrackItem track)
        {
            if (_isLyricsViewOpen)
                CloseLyricsView_Click(this, new RoutedEventArgs());
            await OpenArtistProfileAsync(track);
        }
    }

    private static bool IsQqPlaceholderCover(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return true;
        return url.Contains("mediastyle/y/img/cover_", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("cover_love", StringComparison.OrdinalIgnoreCase) ||
               url.Contains("default", StringComparison.OrdinalIgnoreCase);
    }

    private void SyncQqPlaylistCoverFromTracks(PlaylistItem pl, IReadOnlyList<TrackItem> tracks, string? activeCacheKey = null)
    {
        if (pl.Source != MusicSource.QQ)
            return;
        if (!pl.IsMine && !IsQqPlaceholderCover(pl.CoverUrl))
            return;

        var firstCover = tracks.FirstOrDefault(t => !string.IsNullOrEmpty(t.CoverUrl))?.CoverUrl;
        if (string.IsNullOrEmpty(firstCover))
            return;

        if (!string.Equals(pl.CoverUrl, firstCover, StringComparison.Ordinal))
            pl.CoverUrl = firstCover;

        if (!string.IsNullOrEmpty(activeCacheKey) && _activeViewKey == activeCacheKey)
            _ = LoadHeroCoverAsync(firstCover);
    }

    private async Task OpenArtistProfileAsync(TrackItem track)
    {
        if (track.IsLocal)
        {
            await OpenLocalPageAsync(new(LocalSection.Artists, LocalMusicCatalog.Key(LocalMusicCatalog.Artists(track.Artists)[0])));
            return;
        }
        var artistName = string.IsNullOrWhiteSpace(track.PrimaryArtistName)
            ? track.Artists.Split(" / ")[0].Trim()
            : track.PrimaryArtistName;
        if (string.IsNullOrWhiteSpace(artistName))
            return;

        if (track.Source == MusicSource.QQ)
        {
            var mid = track.ExternalArtistId;
            if (string.IsNullOrWhiteSpace(mid))
            {
                string original = _activeViewKey;
                int generation = BeginLoading();
                try
                {
                    var matches = await _qq.SearchArtistsAsync(artistName);
                    mid = matches.FirstOrDefault(a => string.Equals(a.Name, artistName, StringComparison.OrdinalIgnoreCase))?.ExternalId;
                }
                catch (Exception) { mid = null; }
                finally { EndLoading(generation); }
                if (_activeViewKey != original || generation != _loadingGeneration) return;
            }
            if (string.IsNullOrWhiteSpace(mid)) ShowToast("未找到这位歌手的 QQ 音乐主页");
            else await OpenQQArtistProfileAsync(mid, artistName, track.CoverUrl);
            return;
        }

        await OpenArtistProfileByIdAsync(track.PrimaryArtistId, artistName, track.CoverUrl);
    }

    /// <summary>QQ 音源的歌手主页：歌手详情 + 热门歌曲 + 专辑。</summary>
    private int _artistPageRevision;

    private bool PrepareArtistProfile(string artistName, bool qq, ArtistPosition? returning)
    {
        // Never leave the previous artist's actions live while waiting for this page.
        _artistSession = ArtistSession(qq);
        _artistAlbumsReady = false;
        if (_skeletonActive) EndTrackListSkeleton();
        CancelWheelScroll(ArtistProfileView);
        _currentArtistIsQQ = qq;
        _currentArtistId = 0;
        _currentArtistMid = _currentArtistBrief = _currentArtistAvatar = string.Empty;
        _currentArtistName = artistName;
        _currentArtistAllHotSongs = [];
        _currentArtistLatestAlbum = null;
        _currentArtistAllAlbums = [];
        _currentArtistFollowed = false;
        ArtistFollowBtn.IsEnabled = false;
        UpdateArtistFollowVisual();
        ArtistShowMoreAlbumsBtn.Visibility = Visibility.Collapsed;
        ArtistBioOverlay.Visibility = Visibility.Collapsed;
        DiscoverView.Visibility = Visibility.Collapsed;
        HideHeroCover();
        TrackHeaderPanel.Visibility = Visibility.Collapsed;
        TrackListView.Visibility = Visibility.Collapsed;
        ArtistProfileView.Visibility = Visibility.Visible;
        ArtistHeroNameText.Text = artistName;
        ArtistHeroAvatarBrush.ImageSource = null;
        ArtistHeroAvatarEllipse.BeginAnimation(OpacityProperty, null);
        ArtistHeroAvatarEllipse.Opacity = 0;
        ArtistLatestCover.BeginAnimation(OpacityProperty, null);
        ArtistLatestCover.Source = null;
        ArtistLatestCover.Opacity = 0;
        ArtistLatestPanel.Visibility = Visibility.Collapsed;
        ArtistLatestPanel.Opacity = 0;
        ArtistTopSongsGrid.Opacity = 0;
        ArtistAlbumsGrid.Opacity = 0;
        _artistTopSongs9.Clear();
        _artistAlbums.Clear();
        AnimateContentSwitch();
        if (returning?.Details is { } details && SameArtistVisit(returning))
        {
            PresentArtistDetails(details, animate: false);
            RestoreArtistAlbums(returning, returning.Albums);
            return true;
        }
        ArtistProfileView.ScrollToTop();
        return false;
    }

    private async Task OpenQQArtistProfileAsync(string singerMid, string artistName, string? fallbackAvatar = null)
    {
        if (string.IsNullOrWhiteSpace(singerMid))
            return;

        var returning = PushNavAction(() => OpenQQArtistProfileAsync(singerMid, artistName, fallbackAvatar))?.Artist;
        UserPlaylistsList.SelectedItem = null;
        DismissSearchSuggestions();
        var cacheKey = $"qq_artist_{singerMid}";
        _activeViewKey = cacheKey;
        int request = ++_artistPageRevision;
        bool Current() => request == _artistPageRevision && _activeViewKey == cacheKey;
        UpdateNavIndicators();
        _currentSourcePlaylistId = 0;

        if (PrepareArtistProfile(artistName, qq: true, returning)) return;

        int loadingGen = BeginLoading();

        try
        {
            var infoTask = _qq.GetArtistInfoAsync(singerMid, 50);
            var albumsTask = _qq.GetArtistAlbumsAsync(singerMid, 100);
            var info = await infoTask;

            if (!Current())
                return;

            if (info == null)
            {
                ShowToast("QQ 音乐没返回这位歌手的信息");
                return;
            }

            PresentArtistDetails(new(0, singerMid, string.IsNullOrWhiteSpace(info.Name) ? artistName : info.Name,
                string.IsNullOrEmpty(info.AvatarUrl) ? fallbackAvatar ?? "" : info.AvatarUrl,
                info.Brief, info.IsFollowed, info.HotSongs), animate: true);
            EndLoading(loadingGen);
            loadingGen = 0;

            var albums = await albumsTask;
            if (!Current()) return;
            if (returning != null && SameArtistVisit(returning)) RestoreArtistAlbums(returning, albums);
            else PresentArtistAlbums(albums, animate: true);
            // 粉丝数塞到副标题里，和网易云页面观感一致
            if (info.Fans > 0)
                if (Current()) ViewSubtitleText.Text = $"{_currentArtistName} · {info.Fans:N0} 粉丝";
        }
        catch (Exception ex)
        {
            if (Current()) ShowToast($"加载 QQ 音乐歌手主页失败：{ex.Message}");
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    private async Task OpenArtistProfileByIdAsync(long artistId, string artistName, string? fallbackAvatar = null)
    {
        var returning = PushNavAction(() => OpenArtistProfileByIdAsync(artistId, artistName, fallbackAvatar))?.Artist;
        UserPlaylistsList.SelectedItem = null;
        DismissSearchSuggestions();
        var cacheKey = artistId > 0 ? $"artist_{artistId}" : $"artist_name_{artistName}";
        _activeViewKey = cacheKey;
        int request = ++_artistPageRevision;
        bool Current() => request == _artistPageRevision && _activeViewKey == cacheKey;
        UpdateNavIndicators();
        _currentSourcePlaylistId = 0;

        if (PrepareArtistProfile(artistName, qq: false, returning)) return;

        int loadingGen = BeginLoading();

        try
        {
            // 已知 artistId 时并行拉取歌手详情与全部专辑（最多 100 张），省掉串行等待！
            var detailTask = _api.GetArtistDetailAsync(artistId, artistName);
            Task<List<AlbumItem>>? albumsTask = artistId > 0 ? _api.GetArtistAlbumsAsync(artistId, 100) : null;

            var (resolvedId, name, avatarUrl, brief, isFollowed, hotSongs) = await detailTask;
            if (!Current())
                return;

            albumsTask ??= _api.GetArtistAlbumsAsync(resolvedId, 100);

            PresentArtistDetails(new(resolvedId, "", name,
                string.IsNullOrEmpty(avatarUrl) ? fallbackAvatar ?? "" : avatarUrl,
                brief, isFollowed, hotSongs), animate: true);
            EndLoading(loadingGen);
            loadingGen = 0;

            var albums = await albumsTask;
            if (!Current()) return;
            if (returning != null && SameArtistVisit(returning)) RestoreArtistAlbums(returning, albums);
            else PresentArtistAlbums(albums, animate: true);
        }
        catch (Exception ex)
        {
            if (Current()) ShowToast($"加载歌手主页失败：{ex.Message}");
        }
        finally
        {
            if (loadingGen != 0) EndLoading(loadingGen);
        }
    }

    private async void ArtistInfoBtn_Click(object sender, RoutedEventArgs e)
    {
        ArtistBioNameText.Text = _currentArtistName;
        ArtistBioTagText.Text = _currentArtistIsQQ
            ? $"QQ 音乐人 · 热门 {_currentArtistAllHotSongs.Count} 首"
            : $"网易云音乐人 · 热门 {_currentArtistAllHotSongs.Count} 首";
        ArtistBioHeroImage.Source = ArtistHeroAvatarBrush.ImageSource;
        ArtistBioBlurBg.Source = ArtistHeroAvatarBrush.ImageSource;
        ArtistBioDescText.Text = string.IsNullOrWhiteSpace(_currentArtistBrief)
            ? (_currentArtistIsQQ ? "QQ 音乐暂无这位歌手的简介" : "正在加载完整简介...")
            : _currentArtistBrief;

        ArtistBioOverlay.Visibility = Visibility.Visible;
        ArtistBioOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));

        if (!_currentArtistIsQQ && _currentArtistId > 0)
        {
            int request = _artistPageRevision;
            var fullDesc = await _api.GetArtistFullDescAsync(_currentArtistId, _currentArtistBrief);
            if (request == _artistPageRevision && ArtistBioOverlay.IsVisible && !string.IsNullOrWhiteSpace(fullDesc))
                ArtistBioDescText.Text = fullDesc;
        }
    }

    private void CloseArtistBio_Click(object sender, RoutedEventArgs e)
    {
        ArtistBioOverlay.Visibility = Visibility.Collapsed;
    }

    private void ArtistBioBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        ArtistBioOverlay.Visibility = Visibility.Collapsed;
    }

    private void ArtistBioCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private async void ArtistPlayTop_Click(object sender, RoutedEventArgs e)
    {
        if (_currentArtistAllHotSongs.Count == 0) return;
        ReplacePlaybackQueue(_currentArtistAllHotSongs, _currentArtistAllHotSongs[0], string.IsNullOrWhiteSpace(_currentArtistName)
            ? "歌手热门歌曲"
            : $"{_currentArtistName} · 热门歌曲");
        await PlayTrackAsync(_currentArtistAllHotSongs[0]);
    }

    private void UpdateArtistFollowVisual()
    {
        if (_currentArtistFollowed)
        {
            ArtistFollowGlyph.Text = "★";
            ArtistFollowGlyph.Foreground = new SolidColorBrush(Color.FromRgb(255, 55, 95));
            ArtistFollowBtn.Background = new SolidColorBrush(Color.FromArgb(52, 255, 55, 95));
            ArtistFollowBtn.ToolTip = _currentArtistIsQQ ? "已关注该歌手（点击取消关注，同步到 QQ 音乐）" : "已关注该歌手（点击取消关注）";
        }
        else
        {
            ArtistFollowGlyph.Text = "☆";
            ArtistFollowGlyph.SetResourceReference(TextBlock.ForegroundProperty, "ThemeTextPrimary");
            ArtistFollowBtn.SetResourceReference(Control.BackgroundProperty, "ThemeSurfaceBrush");
            ArtistFollowBtn.ToolTip = _currentArtistIsQQ ? "关注歌手（同步到 QQ 音乐）" : "关注歌手（同步到网易云）";
        }
    }

    private async void ArtistFollowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!ArtistFollowBtn.IsEnabled) return;
        int request = _artistPageRevision;
        string page = _activeViewKey;
        bool qq = _currentArtistIsQQ;
        if (qq ? string.IsNullOrEmpty(_currentArtistMid) : _currentArtistId <= 0) return;
        if (!qq && !_api.CurrentUser.IsLoggedIn)
        {
            ShowToast("请先扫码登录网易云后再关注歌手");
            return;
        }
        if (qq && !_qq.HasCookie && !await EnsureQQLoginAsync())
        {
            ShowToast("请先扫码登录 QQ 音乐后再关注歌手");
            return;
        }
        if (request != _artistPageRevision || _activeViewKey != page) return;

        long session = qq ? _qq.LoginGeneration : _api.SessionRevision;
        bool target = !_currentArtistFollowed;
        ArtistFollowBtn.IsEnabled = false;
        try
        {
            bool ok = qq ? await _qq.SetArtistFollowedAsync(_currentArtistMid, target)
                         : await _api.ToggleFollowArtistAsync(_currentArtistId, target);
            if (request != _artistPageRevision || _activeViewKey != page ||
                session != (qq ? _qq.LoginGeneration : _api.SessionRevision)) return;
            if (ok)
            {
                _currentArtistFollowed = target;
                UpdateArtistFollowVisual();
                ShowToast(target ? $"已关注歌手 {_currentArtistName}" : $"已取消关注 {_currentArtistName}");
            }
            else ShowToast("关注状态同步失败，请稍后重试");
        }
        catch (Exception ex)
        {
            if (request == _artistPageRevision && _activeViewKey == page) ShowToast($"关注操作失败：{ex.Message}");
        }
        finally
        {
            if (request == _artistPageRevision) ArtistFollowBtn.IsEnabled = true;
        }
    }

    private async void ArtistTopSongCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            ReplacePlaybackQueue(_currentArtistAllHotSongs, track, string.IsNullOrWhiteSpace(_currentArtistName)
                ? "歌手热门歌曲"
                : $"{_currentArtistName} · 热门歌曲");
            await PlayTrackAsync(track);
        }
    }

    private List<AlbumItem> _currentArtistAllAlbums = [];

    private void PopulateArtistAlbumsPaged(List<AlbumItem> albums, bool expanded = false)
    {
        _currentArtistAllAlbums = albums;
        _artistAlbums.Clear();
        int initialBatch = expanded ? albums.Count : 24;
        foreach (var al in albums.Take(initialBatch))
            _artistAlbums.Add(al);

        if (albums.Count > initialBatch)
        {
            ArtistShowMoreAlbumsBtn.Content = $"展开全部专辑（还有 {albums.Count - initialBatch} 张）";
            ArtistShowMoreAlbumsBtn.Visibility = Visibility.Visible;
        }
        else
        {
            ArtistShowMoreAlbumsBtn.Visibility = Visibility.Collapsed;
        }
    }

    private async void ArtistShowMoreAlbums_Click(object sender, RoutedEventArgs e)
    {
        if (ArtistShowMoreAlbumsBtn.Visibility != Visibility.Visible) return;
        ArtistShowMoreAlbumsBtn.Visibility = Visibility.Collapsed;
        var albums = _currentArtistAllAlbums;
        int revision = _artistPageRevision;
        // This grid lives inside the profile's ScrollViewer. Each new card
        // realizes its template immediately. Let input and render run between
        // small batches, and never append a previous artist's results.
        while (revision == _artistPageRevision && ReferenceEquals(albums, _currentArtistAllAlbums) &&
               ArtistProfileView.Visibility == Visibility.Visible && !_isReallyExiting)
        {
            int end = Math.Min(albums.Count, _artistAlbums.Count + 8);
            for (int i = _artistAlbums.Count; i < end; i++) _artistAlbums.Add(albums[i]);
            if (end == albums.Count) break;
            await Task.Delay(16);
            await Dispatcher.Yield(DispatcherPriority.Background);
        }
    }

    private void AnimateArtistSectionIn(UIElement el, int delayMs = 0)
    {
        var dur = TimeSpan.FromMilliseconds(320);
        var delay = delayMs > 0 ? TimeSpan.FromMilliseconds(delayMs) : TimeSpan.Zero;

        el.Opacity = 0;
        el.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = SharedEaseOutQuart, BeginTime = delay });

        if (el.RenderTransform is TranslateTransform tt)
        {
            tt.Y = 16;
            tt.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(16.0, 0.0, dur) { EasingFunction = SharedEaseOutQuart, BeginTime = delay });
        }
    }

    private void ArtistShowAllTopSongs_Click(object sender, RoutedEventArgs e)
    {
        if (_currentArtistAllHotSongs.Count == 0) return;
        var name = _currentArtistName;
        var avatar = _currentArtistAvatar;
        var songs = _currentArtistAllHotSongs.ToList();
        _ = ShowArtistAllTopSongsAsync(name, avatar, songs);
    }

    private Task ShowArtistAllTopSongsAsync(string artistName, string avatarUrl, List<TrackItem> songs)
    {
        // 入栈导航历史，确保点左上角返回 / 鼠标侧键时回到「歌手主页」而不是跳回搜索页
        PushNavAction(() => ShowArtistAllTopSongsAsync(artistName, avatarUrl, songs));
        _activeViewKey = $"artist_top_{artistName}";
        UpdateNavIndicators();
        ShowTrackView($"{artistName} · 热门歌曲", $"共 {songs.Count} 首歌曲", avatarUrl);
        ReplaceCurrentTracks(songs);
        return Task.CompletedTask;
    }

    private async void ArtistLatestAlbum_Click(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        if (_currentArtistLatestAlbum != null)
            await OpenAlbumAsync(_currentArtistLatestAlbum);
    }

    private async void AlbumCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        if (sender is FrameworkElement fe && fe.Tag is AlbumItem album)
            await OpenAlbumAsync(album);
    }

    private void EndAlbumLoading()
    {
        if (_albumLoadingGen == 0) return;
        EndLoading(_albumLoadingGen);
        _albumLoadingGen = 0;
    }

    private async Task OpenAlbumAsync(AlbumItem album)
    {
        bool isQQAlbum = album.Source == MusicSource.QQ || !string.IsNullOrEmpty(album.ExternalId);
        if (!isQQAlbum && album.Id <= 0)
        {
            ShowToast("暂无该专辑详情");
            return;
        }

        PushNavAction(() => OpenAlbumAsync(album), album);
        var visit = _currentNavAction;
        var cacheKey = isQQAlbum ? $"qq_album_{album.ExternalId}" : $"album_{album.Id}";
        _activeViewKey = cacheKey;
        UpdateNavIndicators();
        _currentSourcePlaylistId = 0;
        var subtitlePrefix = string.IsNullOrEmpty(album.ArtistName) ? album.DateText : $"{album.ArtistName} · {album.DateText}".Trim(' ', '·');
        ShowTrackView(album.Name, string.IsNullOrEmpty(subtitlePrefix) ? $"共 {album.Size} 首歌曲" : $"{subtitlePrefix} · {album.Size} 首歌曲", album.CoverUrl);
        if (!isQQAlbum && album.Id > 0)
        {
            _currentViewingAlbum = album;
            CollectAlbumBtn.IsEnabled = true;
            _viewedAlbumCollected = _collectedAlbums.Any(a => a.Id == album.Id && a.Source == MusicSource.Netease);
            if (_activeSource != MusicSource.Netease && _api.CurrentUser.IsLoggedIn)
                _ = ReadAlbumCollectionAsync(album);
            UpdateCollectAlbumButtonVisual();
            CollectAlbumBtn.Visibility = Visibility.Visible;
        }
        BeginTrackListSkeleton();
        int loadingGen = _albumLoadingGen = BeginLoading();
        try
        {
            if (isQQAlbum)
            {
                var tracks = await _qq.GetAlbumSongsAsync(album.ExternalId);
                if (_activeViewKey != cacheKey || !ReferenceEquals(_currentNavAction, visit)) return;
                ViewSubtitleText.Text = string.IsNullOrEmpty(album.ArtistName)
                    ? $"QQ 音乐专辑 · 共 {tracks.Count} 首歌曲"
                    : $"{album.ArtistName} · 共 {tracks.Count} 首歌曲";
                ReplaceCurrentTracks(tracks, animateReveal: true);
            }
            else
            {
                var (name, cover, artist, tracks) = await _api.GetAlbumTracksAsync(album.Id);
                if (_activeViewKey != cacheKey || !ReferenceEquals(_currentNavAction, visit)) return;
                if (!string.IsNullOrEmpty(name)) ViewTitleText.Text = name;
                ViewSubtitleText.Text = string.IsNullOrEmpty(artist)
                    ? $"{album.DateText} · 共 {tracks.Count} 首歌曲"
                    : $"{artist} · {album.DateText} · 共 {tracks.Count} 首歌曲";
                ReplaceCurrentTracks(tracks, animateReveal: true);
            }
        }
        catch (Exception ex)
        {
            if (_activeViewKey != cacheKey || !ReferenceEquals(_currentNavAction, visit) || loadingGen != _loadingGeneration) return;
            EndTrackListSkeleton(animateReveal: false);
            ShowToast($"加载专辑失败：{ex.Message}");
        }
        finally
        {
            if (loadingGen == _albumLoadingGen) EndAlbumLoading();
        }
    }

    private void DismissSearchSuggestions()
    {
        _suggestCts?.Cancel();
        SearchSuggestPopup.IsOpen = false;
    }

    private async Task TriggerSearchSuggestAsync(string keyword)
    {
        _suggestCts?.Cancel();

        if (_activeSource == MusicSource.QQ || string.IsNullOrWhiteSpace(keyword))
        {
            SearchSuggestPopup.IsOpen = false;
            return;
        }

        using var request = _suggestCts = new CancellationTokenSource();
        var ct = request.Token;
        try
        {
            await Task.Delay(240, ct);
            var res = await _api.GetSearchSuggestAsync(keyword, ct);
            if (ct.IsCancellationRequested) return;

            bool hasAny = res.Keywords.Count > 0 || res.Artists.Count > 0 || res.Songs.Count > 0;
            if (!hasAny || !SearchBox.IsKeyboardFocusWithin || _activeSource != MusicSource.Netease ||
                SearchBox.Text != keyword)
            {
                SearchSuggestPopup.IsOpen = false;
                return;
            }

            SuggestKeywordsList.ItemsSource = res.Keywords;
            SuggestArtistsList.ItemsSource = res.Artists;
            SuggestSongsList.ItemsSource = res.Songs;
            MultiSuggestions.Visibility = SuggestSongsList.HasItems ? Visibility.Visible : Visibility.Collapsed;

            bool wasOpen = SearchSuggestPopup.IsOpen;
            SearchSuggestPopup.IsOpen = true;
            if (!wasOpen)
            {
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                var dur = TimeSpan.FromMilliseconds(170);
                SearchSuggestCard.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, dur) { EasingFunction = ease });
                SearchSuggestTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8.0, 0.0, dur) { EasingFunction = ease });
            }
        }
        catch (OperationCanceledException) { }
        finally { if (_suggestCts == request) _suggestCts = null; }
    }

    private void SearchClearBtn_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = string.Empty;
        DismissSearchSuggestions();
        SearchBox.Focus();
    }

    private async void SuggestKeyword_Click(object sender, RoutedEventArgs e)
    {
        DismissSearchSuggestions();
        if (sender is FrameworkElement fe && fe.Tag is string kw)
        {
            SearchBox.Text = kw;
            await ExecuteSearchAsync();
        }
    }

    private async void SuggestArtist_Click(object sender, RoutedEventArgs e)
    {
        DismissSearchSuggestions();
        if (sender is FrameworkElement fe && fe.Tag is ArtistSuggestion artist)
        {
            if (artist.Source == MusicSource.QQ && !string.IsNullOrEmpty(artist.ExternalId))
                await OpenQQArtistProfileAsync(artist.ExternalId, artist.Name, artist.AvatarUrl);
            else
                await OpenArtistProfileByIdAsync(artist.Id, artist.Name, artist.AvatarUrl);
        }
    }

    private async void SuggestSong_Click(object sender, RoutedEventArgs e)
    {
        DismissSearchSuggestions();
        if (sender is FrameworkElement fe && fe.Tag is TrackItem song)
        {
            ReplacePlaybackQueue([song], song, "搜索联想");
            await PlayTrackAsync(song);
        }
    }

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            DismissSearchSuggestions();
            await ExecuteSearchAsync();
        }
        else if (e.Key == Key.Escape)
        {
            DismissSearchSuggestions();
        }
    }

    private async void SearchBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isSidebarCollapsed)
        {
            _focusSidebarSearch = true;
            SetSidebarCollapsed(false, animate: true);
            return;
        }
        await ExecuteSearchAsync();
    }

    private async void SourceNeteaseBtn_Click(object sender, RoutedEventArgs e) => await SwitchSourceAsync(MusicSource.Netease);

    private async void SourceQQBtn_Click(object sender, RoutedEventArgs e) => await SwitchSourceAsync(MusicSource.QQ);

    /// <summary>切换音源：两个音源不同时使用，切换后界面只服务于当前选中的那一个，全程平滑淡出/切换/上浮淡入。</summary>
    private async Task SwitchSourceAsync(MusicSource source)
    {
        int generation = ++_sourceSwitchGen;
        bool CurrentSwitch() => generation == _sourceSwitchGen && !_isReallyExiting;
        if (_activeSource == source)
        {
            if (MainContentContainer.Opacity < 1) await FadeContentAsync(true, 0, 150);
            if (!CurrentSwitch()) return;
            ShowToast(_activeSource == MusicSource.QQ ? "当前音源：QQ 音乐" : "当前音源：网易云音乐");
            return;
        }

        // 切到 QQ 源但还没登录时，先把扫码登录走完，避免切过去是一片空列表
        if (source == MusicSource.QQ && !await EnsureQQLoginAsync())
        {
            if (!CurrentSwitch()) return;
            ShowToast("未登录 QQ 音乐，音源保持不变");
            return;
        }

        if (!CurrentSwitch()) return;
        DismissSearchSuggestions();
        // 过渡：内容先平滑淡出并轻微下沉
        await FadeContentAsync(visible: false, offset: 12, milliseconds: 150);

        if (!CurrentSwitch()) return;
        PushNavAction(LoadDiscoverAsync);
        _settings.ActiveSource = source;
        if (source == MusicSource.Netease)
        {
            // 网络不可用时也不能留下上一平台的昵称或头像。
            var user = _api.CurrentUser;
            RenderUserHeader(user);
            if (user.IsLoggedIn) _ = LoadUserAvatarAsync(user.AvatarUrl);
        }
        else ClearUserAvatar();
        AppSettingsService.Save(_settings);
        _player.Quality = GetPreferredQuality(source);
        UpdateSourceVisuals();
        UpdateQualityBadgeTexts();
        SetSidebarDrawerOpen(false);

        // 彻底清空上一音源的首页与侧边栏列表，避免切换后残留网易云/QQ 旧界面
        _discoverPlaylists.Clear();
        _discoverPlaylistsRow2.Clear();
        _topLists.Clear();
        _newSongs.Clear();
        ResetDailyPreview();
        ++_dailyPageVersion;
        _userPlaylists.Clear();
        _collectedAlbums.Clear();
        DiscoverRow2Section.Visibility = Visibility.Collapsed;
        TopListsSection.Visibility = Visibility.Collapsed;
        SyncSidebarPlaylistGroups();
        SyncSidebarAlbumGroup();
        ReplaceCurrentTracks([]);

        // 启动侧边栏自适应时长波浪骨架加载动画（加载多久动画就自然流畅播放多久，数据到位立刻平滑过渡）
        int sidebarGen = BeginSidebarLibraryLoading(
            source == MusicSource.QQ ? "正在同步 QQ 音乐歌单..." : "正在同步网易云歌单...");

        // 先切到首页容器（保持 Opacity=0，等数据拉完再整体丝滑上浮淡入）
        _activeViewKey = "discover";
        UpdateNavIndicators();
        _currentSourcePlaylistId = 0;
        DiscoverView.Visibility = Visibility.Visible;
        ArtistProfileView.Visibility = Visibility.Collapsed;
        ReleaseHiddenArtistVisuals();
        TrackListView.Visibility = Visibility.Collapsed;
        TrackHeaderPanel.Visibility = Visibility.Collapsed;
        HeroActionRow.Visibility = Visibility.Collapsed;
        HideHeroCover();
        UpdateDiscoverHeadings();

        int loadingGen = BeginLoading(source == MusicSource.QQ ? "正在切换至 QQ 音乐..." : "正在切换至网易云音乐...");
        try
        {
            // 并行拉取新音源首页推荐 + 侧边栏账号歌单，缩短切换等待
            var discoverTask = RefreshDiscoverInBackgroundAsync(showSpinner: false);
            var accountTask = RefreshAccountPanelAsync(sidebarLoadingGen: sidebarGen);
            // The matching profile/discovery task already refreshes its daily preview.
            await Task.WhenAll(discoverTask, accountTask);
        }
        catch
        {
            EndSidebarLibraryLoading(sidebarGen, animateReveal: false);
        }
        finally
        {
            EndLoading(loadingGen);
            if (CurrentSwitch())
            {
                DiscoverView.ScrollToTop();
                await FadeContentAsync(visible: true, offset: 0, milliseconds: 260);
            }
        }

        if (!CurrentSwitch()) return;
        ShowToast(source == MusicSource.QQ ? "音源已切换为：QQ 音乐" : "音源已切换为：网易云音乐");
    }

    /// <summary>内容区淡入/淡出（配合 ContentSwitchTranslate 做上浮过渡）。</summary>
    private async Task FadeContentAsync(bool visible, double offset, int milliseconds)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(milliseconds);

        MainContentContainer.BeginAnimation(OpacityProperty,
            new DoubleAnimation(visible ? 1 : 0, dur) { EasingFunction = ease });
        ContentSwitchTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(offset, dur) { EasingFunction = ease });

        await Task.Delay(milliseconds);
    }

    /// <summary>确保 QQ 音乐已登录，没有就在应用内面板里扫码。返回是否已登录。</summary>
    private async Task<bool> EnsureQQLoginAsync()
    {
        if (_qq.HasCookie)
            return true;

        if (!await ShowLoginOverlayAsync(MusicSource.QQ))
            return false;

        await RefreshAccountPanelAsync();
        ShowToast("QQ 音乐登录成功");
        return true;
    }

    // ---------- 应用内扫码登录面板（网易云 / QQ 共用） ----------

    private CancellationTokenSource? _loginCts;
    private TaskCompletionSource<bool>? _loginTcs;
    private MusicSource _loginSource = MusicSource.Netease;
    private bool _useWeChatForQQ;

    private void UpdateQQLoginModeTabs()
    {
        if (QQLoginModeBar == null) return;
        QQLoginModeBar.Visibility = _loginSource == MusicSource.QQ ? Visibility.Visible : Visibility.Collapsed;
        LoginModeQQBtn.Background = !_useWeChatForQQ
            ? new SolidColorBrush(Color.FromRgb(250, 45, 72))
            : Brushes.Transparent;
        LoginModeQQBtn.Foreground = !_useWeChatForQQ ? Brushes.White : new SolidColorBrush(Color.FromArgb(184, 255, 255, 255));
        LoginModeWeChatBtn.Background = _useWeChatForQQ
            ? new SolidColorBrush(Color.FromRgb(28, 196, 102))
            : Brushes.Transparent;
        LoginModeWeChatBtn.Foreground = _useWeChatForQQ ? Brushes.White : new SolidColorBrush(Color.FromArgb(184, 255, 255, 255));

        if (_loginSource == MusicSource.QQ)
        {
            LoginHintText.Text = _useWeChatForQQ
                ? "打开手机微信扫一扫；登录后可同步微信 QQ 音乐歌单与收藏"
                : "打开手机 QQ 扫一扫；登录后可同步我的歌单与收藏";
        }
    }

    private void LoginModeQQ_Click(object sender, RoutedEventArgs e)
    {
        if (!_useWeChatForQQ) return;
        _useWeChatForQQ = false;
        UpdateQQLoginModeTabs();
        LoginRefresh_Click(sender, e);
    }

    private void LoginModeWeChat_Click(object sender, RoutedEventArgs e)
    {
        if (_useWeChatForQQ) return;
        _useWeChatForQQ = true;
        UpdateQQLoginModeTabs();
        LoginRefresh_Click(sender, e);
    }

    /// <summary>打开扫码登录面板并等待结果；关闭面板返回 false。</summary>
    private async Task<bool> ShowLoginOverlayAsync(MusicSource source)
    {
        SetSidebarDrawerOpen(false);

        // Resolve any prior caller before replacing the shared login panel.
        FinishLogin(false);
        _loginCts?.Cancel();
        _loginCts?.Dispose();
        var cts = _loginCts = new CancellationTokenSource();
        var tcs = _loginTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _loginSource = source;

        bool isQQ = source == MusicSource.QQ;
        LoginTitleText.Text = isQQ ? "扫码登录 QQ 音乐" : "扫码登录网易云音乐";
        if (!isQQ)
            LoginHintText.Text = "PC 客户端模式 · 打开手机「网易云音乐」App 扫一扫登录";
        UpdateQQLoginModeTabs();

        LoginOverlay.Visibility = Visibility.Visible;
        LoginOverlay.Focus();
        LoginOverlay.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

        _ = RunLoginLoopAsync(source, cts.Token);

        var ok = await tcs.Task;
        if (_loginTcs != tcs) return false;
        _loginTcs = null;
        var pending = _loginCts;
        _loginCts = null;
        pending?.Cancel();
        pending?.Dispose();
        LoginOverlay.Visibility = Visibility.Collapsed;
        LoginQrImage.Source = null;
        LoginExpiredOverlay.Visibility = Visibility.Collapsed;
        return ok && !_isReallyExiting;
    }

    private async Task RunLoginLoopAsync(MusicSource source, CancellationToken ct)
    {
        LoginQrImage.Source = null;
        LoginExpiredOverlay.Visibility = Visibility.Collapsed;
        LoginStatusText.Text = "正在获取二维码...";

        try
        {
            if (source == MusicSource.QQ)
            {
                var previousAccount = _qq.AccountId;
                bool useWeChat = _useWeChatForQQ;
                var png = useWeChat
                    ? await _qq.CreateWeChatLoginQrAsync(ct)
                    : await _qq.CreateLoginQrAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (png == null)
                    throw new InvalidOperationException("获取二维码失败，请检查网络连接");

                LoginQrImage.Source = QrCodeRenderer.FromBytes(png);
                LoginStatusText.Text = useWeChat ? "请使用手机微信扫码" : "请使用手机 QQ 扫码";

                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(useWeChat ? 400 : 2000, ct);
                    var state = useWeChat
                        ? await _qq.PollWeChatQrLoginAsync(ct)
                        : await _qq.PollQrLoginAsync(ct);
                    ct.ThrowIfCancellationRequested();
                    LoginStatusText.Text = state.Message;

                    if (state.Status == QqQrStatus.Success)
                    {
                        // 扫码成功时客户端已经接管新会话，不能等资料请求结束才淘汰旧播放结果。
                        InvalidateQqAccountState(previousAccount);
                        long login = _qq.LoginGeneration;
                        QQCookieStatusText.Text = useWeChat ? "QQ 音乐（微信）：已登录" : "QQ 音乐：Cookie 已保存";
                    await LoadQqProfileForDisplayAsync(ct);
                        ct.ThrowIfCancellationRequested();
                        FinishLogin(login == _qq.LoginGeneration && _qq.HasCookie);
                        return;
                    }

                    if (state.Status is QqQrStatus.Expired or QqQrStatus.Failed)
                    {
                        LoginExpiredOverlay.Visibility = Visibility.Visible;
                        return;
                    }
                }
            }
            else
            {
                var key = await _api.CreateQrKeyAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(key))
                    throw new InvalidOperationException("获取二维码失败，请检查网络连接");

                LoginQrImage.Source = QrCodeRenderer.FromText(NeteaseApiClient.GetQrLoginUrl(key));
                LoginStatusText.Text = "请使用手机网易云音乐扫码（PC 客户端）";

                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(2000, ct);
                    var (code, message) = await _api.CheckQrStatusAsync(key, ct);
                    ct.ThrowIfCancellationRequested();
                    switch (code)
                    {
                        case 800:
                            LoginStatusText.Text = "二维码已过期";
                            LoginExpiredOverlay.Visibility = Visibility.Visible;
                            return;
                        case 801:
                            LoginStatusText.Text = "等待扫码...";
                            break;
                        case 8821:
                        case 802:
                            LoginStatusText.Text = string.IsNullOrWhiteSpace(message) ? "已扫码，请在手机上确认登录" : message;
                            break;
                        case 803:
                            FinishLogin(true);
                            return;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            LoginStatusText.Text = ex is OperationCanceledException or TimeoutException
                ? "登录请求超时，请检查网络后重试"
                : "登录请求失败，请检查网络后重试";
            LoginExpiredOverlay.Visibility = Visibility.Visible;
        }
    }

    private void FinishLogin(bool ok) => _loginTcs?.TrySetResult(ok);

    private void LoginRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_isReallyExiting || _loginTcs == null || _loginTcs.Task.IsCompleted) return;
        _loginCts?.Cancel();
        _loginCts?.Dispose();
        _loginCts = new CancellationTokenSource();
        _ = RunLoginLoopAsync(_loginSource, _loginCts.Token);
    }

    private void LoginClose_Click(object sender, RoutedEventArgs e)
    {
        _loginCts?.Cancel();
        FinishLogin(false);
    }

    /// <summary>点遮罩空白处等于取消登录（误点进来可以立刻退出，不影响当前音源）。</summary>
    private void LoginBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        LoginClose_Click(sender, e);
    }

    /// <summary>点卡片本体不关闭，避免拖动视角时误杀。</summary>
    private void LoginCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void LoginOverlay_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            LoginClose_Click(sender, e);
        }
    }

    private void UpdateSourceVisuals()
    {
        if (SourceNeteaseBtn == null || SourceQQBtn == null)
            return;

        bool isQQ = _activeSource == MusicSource.QQ;
        RefreshFreeListenAccounts();
        bool neteaseVip = _api.CurrentUser is { IsLoggedIn: true, VipType: > 0 };
        bool qqVip = _qq.HasCookie && _qq.IsVip;

        SourceNeteaseBtn.Opacity = isQQ ? 0.35 : 1.0;
        SourceQQBtn.Opacity = isQQ ? 1.0 : 0.35;
        SourceNeteaseVipBadge.Visibility = neteaseVip ? Visibility.Visible : Visibility.Collapsed;
        SourceQQVipBadge.Visibility = qqVip ? Visibility.Visible : Visibility.Collapsed;

        string neSuffix = neteaseVip ? "（黑胶 VIP）" : string.Empty;
        string qqSuffix = qqVip ? $"（{_qq.VipLabel}）" : string.Empty;
        SourceNeteaseBtn.ToolTip = isQQ ? $"音源：网易云音乐{neSuffix}（点击切换）" : $"当前音源：网易云音乐{neSuffix}";
        SourceQQBtn.ToolTip = isQQ ? $"当前音源：QQ 音乐{qqSuffix}" : $"音源：QQ 音乐{qqSuffix}（点击切换）";
    }

    /// <summary>按当前音源刷新左下角账号卡。</summary>
    private async Task RefreshAccountPanelAsync(int sidebarLoadingGen = 0)
    {
        int sourceGeneration = _sourceSwitchGen;
        if (_activeSource == MusicSource.Netease)
        {
            try
            {
                var user = await _api.RefreshUserProfileAsync();
                if (_isReallyExiting || sourceGeneration != _sourceSwitchGen) return;
                if (_api.LastProfileRefreshTransientError)
                {
                    ScheduleProfileRetry();
                    return;
                }
                await ApplyUserProfileAsync(user);
                UpdateSourceVisuals();
            }
            finally
            {
                if (sidebarLoadingGen != 0)
                    EndSidebarLibraryLoading(sidebarLoadingGen);
            }
            return;
        }

        bool logged = _qq.HasCookie;
        long login = _qq.LoginGeneration;
        RenderQQUserHeader(logged);
        if (logged && (!_qq.ProfileSyncedThisSession || string.IsNullOrEmpty(_qq.Nickname) || string.IsNullOrEmpty(_qq.AvatarUrl)))
        {
            await LoadQqProfileForDisplayAsync();
            if (_isReallyExiting || sourceGeneration != _sourceSwitchGen || _activeSource != MusicSource.QQ || !_qq.HasCookie || login != _qq.LoginGeneration) return;
            RenderQQUserHeader(logged);
        }

        if (logged && !string.IsNullOrEmpty(_qq.AvatarUrl))
        {
            await LoadUserAvatarAsync(_qq.AvatarUrl);
        }
        else
        {
            ClearUserAvatar();
        }

        if (_isReallyExiting || sourceGeneration != _sourceSwitchGen || _activeSource != MusicSource.QQ || login != _qq.LoginGeneration) return;
        if (logged)
            _ = LoadQQLibraryAsync(quiet: false, sidebarLoadingGen: sidebarLoadingGen);
        else
        {
            ClearPlaylistSidebar();
            if (sidebarLoadingGen != 0)
                EndSidebarLibraryLoading(sidebarLoadingGen, animateReveal: false);
        }
    }

    private void RenderQQUserHeader(bool logged)
    {
        UserNameText.Text = !logged
            ? "未登录 QQ 音乐"
            : string.IsNullOrEmpty(_qq.Nickname) ? "QQ 音乐" : _qq.Nickname;
        UserSubText.Text = !logged ? "点击扫码登录 QQ 音乐"
            : _qq.NeedsLogin ? "登录失效 · 重新扫码"
            : _qq.IsVip ? _qq.VipLabel
            : string.IsNullOrEmpty(_qq.Nickname) ? "普通用户" : "QQ 音乐";
        LogoutBtn.Visibility = logged ? Visibility.Visible : Visibility.Collapsed;
        UpdateDiscoverGreeting(logged ? _qq.Nickname : null);
        UpdateSourceVisuals();
    }

    /// <summary>把当前账号的 QQ 歌单（含"我喜欢"）灌进左侧歌单栏。</summary>
    private async Task LoadQQLibraryAsync(bool quiet = false, int sidebarLoadingGen = 0)
    {
        if (!_qq.HasCookie)
        {
            if (sidebarLoadingGen != 0)
                EndSidebarLibraryLoading(sidebarLoadingGen, animateReveal: false);
            return;
        }

        long login = _qq.LoginGeneration;
        bool Current() => _activeSource == MusicSource.QQ && _qq.HasCookie && login == _qq.LoginGeneration;
        bool ownsGen = false;
        if (sidebarLoadingGen == 0 && !quiet && _userPlaylists.Count == 0)
        {
            sidebarLoadingGen = BeginSidebarLibraryLoading("正在同步 QQ 音乐歌单...");
            ownsGen = true;
        }

        try
        {
            var plsTask = _qq.GetUserPlaylistsAsync();
            var albumsTask = _qq.GetCollectedAlbumsAsync(50);
            var playlists = await plsTask;
            if (!Current())
                return;

            _userPlaylists.Clear();
            foreach (var p in playlists)
                _userPlaylists.Add(p);
            SyncSidebarPlaylistGroups();

            // 歌单主体到位立刻结束波浪骨架，优雅上浮淡入，避免等收藏专辑拖慢展现
            if (sidebarLoadingGen != 0)
            {
                EndSidebarLibraryLoading(sidebarLoadingGen);
                sidebarLoadingGen = 0;
            }

            // 立刻用本地缓存或轻量首曲接口把 QQ 自建/我喜欢歌单封面同步为第一首歌曲的封面
            _ = HydrateQQPlaylistFirstSongCoversAsync(playlists);

            try
            {
                var albums = await albumsTask;
                if (Current())
                {
                    _collectedAlbums.Clear();
                    foreach (var a in albums) _collectedAlbums.Add(a);
                    SyncSidebarAlbumGroup();
                }
            }
            catch { }

            // 昵称/头像可能在拉歌单时才补上，顺手把账号卡刷新一下（不覆盖 VIP 标签）
            if (Current() && !string.IsNullOrEmpty(_qq.Nickname))
            {
                RenderQQUserHeader(true);
                _ = LoadUserAvatarAsync(_qq.AvatarUrl);
            }

            if (Current()) _ = LoadQQLikedIdsAsync();
        }
        catch (Exception ex)
        {
            if (!quiet && Current())
                ShowToast($"获取 QQ 歌单失败：{ex.Message}");
        }
        finally
        {
            if (sidebarLoadingGen != 0 && (ownsGen || _isSidebarLoading))
                EndSidebarLibraryLoading(sidebarLoadingGen, animateReveal: false);
        }
    }

    private int BeginSidebarLibraryLoading(string label)
    {
        int gen = ++_sidebarLoadingGen;
        _isSidebarLoading = true;

        SidebarLoadingLabel.Text = label;

        // 现有侧边栏歌单柔和下沉淡出
        SidebarLibraryScroll.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(120)) { EasingFunction = SharedEaseOutCubic });
        SidebarLibraryTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(6.0, TimeSpan.FromMilliseconds(120)) { EasingFunction = SharedEaseOutCubic });

        // 自适应时长波浪骨架顺滑上浮淡入并启动流光呼吸动画
        SidebarLibrarySkeleton.Visibility = Visibility.Visible;
        SidebarLibrarySkeleton.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(190)) { EasingFunction = SharedEaseOutCubic });
        SidebarSkeletonTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(8.0, 0.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = SharedEaseOutCubic });

        if (Resources["SidebarSkeletonStoryboard"] is Storyboard sb)
            sb.Begin(this, true);

        return gen;
    }

    private void EndSidebarLibraryLoading(int gen, bool animateReveal = true)
    {
        if (gen != 0 && gen != _sidebarLoadingGen)
            return;

        _isSidebarLoading = false;

        // 骨架轻盈上浮淡出，结束后立即停止 Storyboard 释放全部动画时钟
        var skelFade = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = SharedEaseOutCubic };
        skelFade.Completed += (_, _) =>
        {
            if (!_isSidebarLoading && (gen == 0 || gen == _sidebarLoadingGen))
            {
                SidebarLibrarySkeleton.Visibility = Visibility.Collapsed;
                if (Resources["SidebarSkeletonStoryboard"] is Storyboard sb)
                    sb.Stop(this);
            }
        };
        SidebarLibrarySkeleton.BeginAnimation(OpacityProperty, skelFade);
        SidebarSkeletonTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(-6.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = SharedEaseOutCubic });

        // 真实歌单列表以苹果级 Quartic 阻尼曲线丝滑上浮显现
        if (animateReveal)
        {
            SidebarLibraryScroll.ScrollToTop();
            SidebarLibraryScroll.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(320)) { EasingFunction = SharedEaseOutQuart });
            SidebarLibraryTranslate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(12.0, 0.0, TimeSpan.FromMilliseconds(340)) { EasingFunction = SharedEaseOutQuart });
        }
        else
        {
            SidebarLibraryScroll.BeginAnimation(OpacityProperty, null);
            SidebarLibraryScroll.Opacity = 1.0;
            SidebarLibraryTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            SidebarLibraryTranslate.Y = 0;
        }
    }

    /// <summary>把 QQ "我喜欢" 的曲目 mid 抓进本地集合，收藏红心才能点亮。</summary>
    private async Task LoadQQLikedIdsAsync()
    {
        if (!_qq.HasCookie)
            return;

        try
        {
            long login = _qq.LoginGeneration;
            long revision = _qqLikeRevision;
            var liked = await _qq.GetPlaylistSongsAsync("liked", 0);
            if (_activeSource != MusicSource.QQ || login != _qq.LoginGeneration || revision != _qqLikeRevision)
                return;

            _qqLikedExternalIds.Clear();
            foreach (var t in liked)
                if (!string.IsNullOrEmpty(t.ExternalId))
                    _qqLikedExternalIds.Add(t.ExternalId);

            // 把「我喜欢的音乐」封面同步为第一首歌曲的封面，并顺手写入缓存加速秒开
            var likedPl = _userPlaylists.FirstOrDefault(p =>
                p.Source == MusicSource.QQ && string.Equals(p.ExternalId, "liked", StringComparison.OrdinalIgnoreCase));
            if (likedPl != null && liked.Count > 0)
            {
                var likedKey = $"pl_{likedPl.Id}";
                SyncQqPlaylistCoverFromTracks(likedPl, liked, likedKey);
                SaveNativeTracks(likedKey, MusicSource.QQ, liked);
            }

            // 已经显示出来的曲目立刻刷新红心，不用切页
            SyncLoadedLikes();
        }
        catch
        {
            // 收藏状态拉失败不该影响播放
        }
    }

    /// <summary>后台把 QQ 自建歌单（含"我喜欢"）或默认占位封面的歌单同步为首曲封面。</summary>
    private async Task HydrateQQPlaylistFirstSongCoversAsync(List<PlaylistItem> playlists)
    {
        long login = _qq.LoginGeneration;
        foreach (var pl in playlists)
        {
            if (_activeSource != MusicSource.QQ || login != _qq.LoginGeneration)
                return;
            if (!pl.IsMine && !IsQqPlaceholderCover(pl.CoverUrl))
                continue;

            var cacheKey = $"pl_{pl.Id}";
            var cached = await GetCachedTracksAsync(cacheKey);
            if (_activeSource != MusicSource.QQ || login != _qq.LoginGeneration)
                return;

            if (cached is { Count: > 0 })
            {
                SyncQqPlaylistCoverFromTracks(pl, cached, cacheKey);
                continue;
            }

            // "liked" 会由 LoadQQLikedIdsAsync 紧接着拉全量并回填封面，避免重复请求
            if (string.Equals(pl.ExternalId, "liked", StringComparison.OrdinalIgnoreCase) || pl.TrackCount <= 0)
                continue;

            var cover = await _qq.GetPlaylistFirstSongCoverAsync(pl.ExternalId, pl.ExternalKind);
            if (_activeSource != MusicSource.QQ || login != _qq.LoginGeneration)
                return;

            if (!string.IsNullOrEmpty(cover))
            {
                pl.CoverUrl = cover;
                if (_activeViewKey == cacheKey)
                    _ = LoadHeroCoverAsync(cover);
            }
        }
    }

    /// <summary>切回网易云时先把 QQ 歌单清掉，避免两种 id 混在一起。</summary>
    private void ClearPlaylistSidebar()
    {
        if (_userPlaylists.Any(p => p.Source == MusicSource.QQ))
        {
            _userPlaylists.Clear();
            SyncSidebarPlaylistGroups();
        }
        if (_collectedAlbums.Any(a => a.Source == MusicSource.QQ))
        {
            _collectedAlbums.Clear();
            SyncSidebarAlbumGroup();
        }
    }

    private void InvalidateQqAccountState(string previousAccount)
    {
        _playbackRevisions.Advance(MusicSource.QQ);
        InvalidatePlaybackArtifacts(MusicSource.QQ);
        ResetFreeListenSession(MusicSource.QQ);
        if (previousAccount.Length != 0 && previousAccount != _qq.AccountId)
        {
            bool accountPage = _activeSource == MusicSource.QQ && _activeViewKey == "qq_daily_recommend"
                || _activeViewKey == RecentPage && _historySource == MusicSource.QQ
                || _openOwner is { Platform: MusicSource.QQ } owner && _activeViewKey == $"pl_{owner.Playlist}";
            ForgetAccount(MusicSource.QQ);
            if (accountPage) ViewSubtitleText.Text = "已切换 QQ 音乐账号，请重新打开此页面";
            if (_activeSource == MusicSource.QQ)
            {
                ClearPlaylistSidebar();
                ClearUserAvatar();
            }
        }
    }

    private async void QQSaveCookie_Click(object sender, RoutedEventArgs e)
    {
        var raw = (QQCookieBox.Text ?? string.Empty).Trim();
        var previousAccount = _qq.AccountId;
        if (raw.Length < 10 || !_qq.SaveCookieString(raw))
        {
            ShowToast("Cookie 需包含有效账号（uin 或 wxuin）和登录密钥（qqmusic_key 或 qm_keyst）");
            return;
        }

        InvalidateQqAccountState(previousAccount);
        long login = _qq.LoginGeneration;
        QQCookieBox.Text = string.Empty;
        RefreshSettingsDynamicInfo();
        ShowToast("QQ 音乐 Cookie 已保存，正在同步账号资料");
        try
        {
            if (_activeSource == MusicSource.QQ)
                await RefreshAccountPanelAsync();
            else
                await LoadSecondaryListeningProfileAsync(MusicSource.QQ);
        }
        catch (Exception)
        {
            if (!_isReallyExiting && login == _qq.LoginGeneration)
                ShowToast("QQ 音乐 Cookie 已保存，暂时无法同步账号资料");
        }
        if (_isReallyExiting || login != _qq.LoginGeneration || !_qq.HasCookie) return;
        if (_isSettingsOpen) RefreshSettingsDynamicInfo();
    }

    private async Task ExecuteSearchAsync()
    {
        var kw = SearchBox.Text.Trim();
        if (string.IsNullOrEmpty(kw))
            return;

        await ExecuteSearchKeywordAsync(kw);
    }

    private string _searchKeyword = "";
    private readonly Dictionary<MusicSource, double> _searchOffsets = [];
    private bool _searchPositionReady;
    private MusicSource _searchPlatform;
    private readonly Dictionary<MusicSource, (List<TrackItem> Tracks, List<ArtistSuggestion> Artists)> _lastResults = [];

    private async void SearchPlatform_Click(object sender, RoutedEventArgs e)
    {
        var platform = sender == SearchQQTab ? MusicSource.QQ : MusicSource.Netease;
        if (platform == _searchPlatform || _searchKeyword.Length == 0) return;
        if (_batchBusy)
        {
            SearchQQTab.IsChecked = _searchPlatform == MusicSource.QQ;
            SearchNETab.IsChecked = !SearchQQTab.IsChecked;
            return;
        }
        await ExecuteSearchKeywordAsync(_searchKeyword, platform, switching: true);
    }

    private async Task ExecuteSearchKeywordAsync(string kw, MusicSource? selected = null, bool switching = false)
    {
        DismissSearchSuggestions();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = _searchCts = new CancellationTokenSource();
        var ct = cts.Token;

        SetSidebarDrawerOpen(false);
        if (BatchActive) CloseBatch();
        var platform = selected ?? _activeSource;
        Task Reopen() => ExecuteSearchKeywordAsync(kw, platform);
        if (!switching)
        {
            var returning = PushNavAction(Reopen);
            _lastResults.Clear();
            _searchOffsets.Clear();
            if (returning?.Tracks?.Search is { } savedSearch)
            {
                foreach (var pair in savedSearch.Results) _lastResults[pair.Key] = pair.Value;
                foreach (var pair in savedSearch.Offsets) _searchOffsets[pair.Key] = pair.Value;
                SearchBox.Text = kw;
                DismissSearchSuggestions();
            }
        }
        else
        {
            _pendingTrackPosition = null;
            _currentNavAction = Reopen;
            if (_searchPositionReady && FindDescendant<ScrollViewer>(TracksListBox) is { } viewer)
                _searchOffsets[_searchPlatform] = viewer.VerticalOffset;
        }
        // Both search tabs share one viewer. Until the new rows have been laid
        // out its offset can still belong to the previous tab or the skeleton.
        _searchPositionReady = false;
        _searchKeyword = kw;
        _searchPlatform = platform;
        _currentSourcePlaylistId = 0;
        UserPlaylistsList.SelectedItem = null;
        var viewKey = $"search_{platform}_{kw}";
        _activeViewKey = viewKey;
        UpdateNavIndicators();
        bool isQQ = platform == MusicSource.QQ;
        ShowTrackView($"搜索：{kw}", isQQ ? "正在检索 QQ 音乐曲库..." : "正在检索网易云曲库...");
        PlaylistFilterBorder.Visibility = Visibility.Collapsed;
        ViewCategoryBadge.Visibility = Visibility.Collapsed;
        SearchPlatforms.Visibility = Visibility.Visible;
        SearchQQTab.IsChecked = isQQ;
        SearchNETab.IsChecked = !isQQ;
        var x = isQQ ? 0 : 104;
        double start = SearchLens.X;
        SearchLens.BeginAnimation(TranslateTransform.XProperty, null);
        SearchLens.X = x;
        if (switching) SearchLens.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(start, x,
            TimeSpan.FromMilliseconds(285)) { EasingFunction = SharedEaseOutQuart, FillBehavior = FillBehavior.Stop });
        if (_lastResults.TryGetValue(platform, out var saved))
        {
            DisplayResults(saved.Tracks, saved.Artists);
            return;
        }
        _allTracksInView = _currentTracks = [];
        if (_settings.UltraLowMemoryMode) TracksListBox.ReplaceTracks(_currentTracks);
        else TracksListBox.PreparePlaylistSwitch(waitForResults: true);
        BeginTrackListSkeleton(includeArtistStrip: true);
        int loadingGen = BeginLoading("正在搜索...");
        try
        {
            // 歌曲与艺人信息完全并行请求，缩短等待时间并保证同一帧落位无跳动
            var tracksTask = isQQ
                ? _qq.SearchSongsAsync(kw, 40, ct)
                : _api.SearchSongsAsync(kw, 40, ct);
            var suggestTask = isQQ
                ? Task.FromResult(new SearchSuggestResult())
                : _api.GetSearchSuggestAsync(kw, ct);
            var qqArtistsTask = isQQ
                ? _qq.SearchArtistsAsync(kw, null, limit: 6, ct)
                : Task.FromResult(new List<ArtistSuggestion>());

            var tracks = await tracksTask;
            if (ct.IsCancellationRequested || _activeViewKey != viewKey) return;

            // 最多额外宽限 240ms 等待艺人卡片，保证卡片与歌曲列表同一帧丝滑浮现
            List<ArtistSuggestion> matchedArtists;
            if (isQQ)
            {
                if (!qqArtistsTask.IsCompleted)
                    await Task.WhenAny(qqArtistsTask, Task.Delay(240, ct));

                matchedArtists = qqArtistsTask.IsCompletedSuccessfully
                    ? new List<ArtistSuggestion>(qqArtistsTask.Result)
                    : [];

                // 若 smartbox 尚未返回或不足 6 个，从命中歌曲里同步补齐，零额外网络等待
                if (matchedArtists.Count < 6)
                {
                    var seenExt = new HashSet<string>(matchedArtists.Select(a => a.ExternalId), StringComparer.Ordinal);
                    foreach (var t in tracks)
                    {
                        if (matchedArtists.Count >= 6) break;
                        if (!string.IsNullOrWhiteSpace(t.ExternalArtistId) &&
                            !string.IsNullOrWhiteSpace(t.PrimaryArtistName) &&
                            seenExt.Add(t.ExternalArtistId))
                        {
                            matchedArtists.Add(new ArtistSuggestion
                            {
                                Source = MusicSource.QQ,
                                ExternalId = t.ExternalArtistId,
                                Name = t.PrimaryArtistName,
                                AvatarUrl = $"https://y.gtimg.cn/music/photo_new/T001R300x300M000{t.ExternalArtistId}.jpg"
                            });
                        }
                    }
                }
            }
            else
            {
                if (!suggestTask.IsCompleted)
                    await Task.WhenAny(suggestTask, Task.Delay(240, ct));

                matchedArtists = [];
                var seenIds = new HashSet<long>();
                if (suggestTask.IsCompletedSuccessfully && suggestTask.Result?.Artists != null)
                {
                    foreach (var a in suggestTask.Result.Artists)
                    {
                        if (a.Id > 0 && seenIds.Add(a.Id))
                            matchedArtists.Add(a);
                    }
                }

                // 搜歌名时如果联想接口没返回歌手，从命中歌曲里提取主唱艺人补齐
                foreach (var t in tracks)
                {
                    if (matchedArtists.Count >= 6) break;
                    if (t.PrimaryArtistId > 0 && !string.IsNullOrWhiteSpace(t.PrimaryArtistName) && seenIds.Add(t.PrimaryArtistId))
                    {
                        matchedArtists.Add(new ArtistSuggestion
                        {
                            Id = t.PrimaryArtistId,
                            Source = MusicSource.Netease,
                            Name = t.PrimaryArtistName,
                            AvatarUrl = t.CoverUrl
                        });
                    }
                }
            }

            if (ct.IsCancellationRequested || _activeViewKey != viewKey) return;

            // 先设置艺人区可见性再一次性提交歌曲并统一触发浮现动画 -> 彻底消除列表下移跳动
            if (tracks.Count != 0) _lastResults[platform] = (tracks, matchedArtists);
            DisplayResults(tracks, matchedArtists);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_activeViewKey != viewKey || ct.IsCancellationRequested) return;
            EndTrackListSkeleton(animateReveal: false);
            ViewSubtitleText.Text = $"{PlatformName(platform)}搜索失败，请重试";
            ShowToast($"搜索失败：{ex.Message}");
        }
        finally
        {
            EndLoading(loadingGen);
        }

        void DisplayResults(List<TrackItem> rows, List<ArtistSuggestion> artists)
        {
            if (platform != _activeSource) _ = EnsureSecondaryLikesAsync(platform);
            SearchArtistsList.ItemsSource = artists;
            SearchArtistsSection.Visibility = artists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ViewSubtitleText.Text = $"{PlatformName(platform)} · 找到 {rows.Count} 首相关歌曲";
            // Queue the final offset once. Resetting to zero first would build
            // two viewports and can briefly display the wrong set of results.
            ReplaceCurrentTracks(rows, animateReveal: true, initialOffset: _searchOffsets.GetValueOrDefault(platform));
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!ct.IsCancellationRequested && _activeViewKey == viewKey)
                    _searchPositionReady = true;
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private async void SearchArtistCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        if (sender is FrameworkElement fe && fe.Tag is ArtistSuggestion artist)
        {
            if (artist.Source == MusicSource.QQ)
                await OpenQQArtistProfileAsync(artist.ExternalId, artist.Name, artist.AvatarUrl);
            else
                await OpenArtistProfileByIdAsync(artist.Id, artist.Name, artist.AvatarUrl);
        }
    }

    private void ShowTrackView(string title, string subtitle, string? heroCoverUrl = null)
    {
        bool keepCover = TrackHeaderPanel.IsVisible && HeroCoverBorder.IsVisible && HeroCoverImage.Source != null &&
                         !string.IsNullOrWhiteSpace(heroCoverUrl);
        ResetImports();
        SearchPlatforms.Visibility = Visibility.Collapsed;
        ViewCategoryBadge.Visibility = Visibility.Visible;
        DiscoverView.Visibility = Visibility.Collapsed;
        ArtistProfileView.Visibility = Visibility.Collapsed;
        ReleaseHiddenArtistVisuals();
        SearchArtistsSection.Visibility = Visibility.Collapsed;
        SearchArtistsList.ItemsSource = null;
        TrackHeaderPanel.Visibility = Visibility.Visible;
        TrackListView.Visibility = Visibility.Visible;
        HeroActionRow.Visibility = Visibility.Visible;
        _currentViewingAlbum = null;
        if (CollectAlbumBtn != null) CollectAlbumBtn.Visibility = Visibility.Collapsed;
        PlaylistFilterBorder.Visibility = Visibility.Visible;
        ViewTitleText.Text = title;
        ViewSubtitleText.Text = subtitle;
        if (ViewCategoryBadgeText != null)
        {
            string srcTag = _activeSource == MusicSource.QQ ? "QQ 音乐" : "网易云音乐";
            string kind = _activeViewKey switch
            {
                "daily_recommend" or "qq_daily_recommend" => "每日推荐",
                "cloud_disk" => "音乐云盘",
                "local_music" => "本地音乐",
                RecentPage => "最近播放",
                "search" => "搜索结果",
                var k when k.StartsWith("album_") || k.StartsWith("qq_album_") => "专辑",
                _ => "歌单"
            };
            ViewCategoryBadgeText.Text = _activeViewKey == "local_music" ? "本地音乐 · 离线曲库" : $"{kind} · {srcTag}";
        }
        // 清空过滤框会触发 TextChanged → 140ms 后再整表重建一次，切页时等于白卡一下
        _filterCts?.Cancel();
        _suppressFilterRebuild = true;
        var position = _pendingTrackPosition?.Key == _activeViewKey ? _pendingTrackPosition : null;
        PlaylistFilterBox.Text = position?.Filter ?? string.Empty;
        _onlyImports = IsPlaylistView && position?.OnlyImports == true;
        _suppressFilterRebuild = false;

        if (!string.IsNullOrWhiteSpace(heroCoverUrl))
        {
            LocalHeroInitial.Text = string.Empty;
            _ = LoadHeroCoverAsync(heroCoverUrl);
        }
        else HideHeroCover();

        if (IsPlaylistView)
            BeginPlaylistSwitch();
        else
        {
            if (_skeletonActive) EndTrackListSkeleton();
            if (_activeViewKey != "local_music") AnimateContentSwitch(keepCover);
        }
    }

    private void StopPlaylistSwitch()
    {
        TracksListBox.FinishPlaylistSwitch();
        EndPlaylistLoading();
        HeroInfo.BeginAnimation(OpacityProperty, null);
        HeroInfoTravel.BeginAnimation(TranslateTransform.YProperty, null);
        EndTrackListSkeleton();
    }

    private void ClearPendingTrackView()
    {
        // The header actions can run while a playlist or the first cloud page
        // is loading. Discard both the previous queue source and its wheel tail.
        _allTracksInView = _currentTracks = [];
        _prefetchPage = -1;
        ++_prefetchEpoch;
        if (FindDescendant<ScrollViewer>(TracksListBox) is { } oldViewer)
            CancelWheelScroll(oldViewer);
        TracksListBox.PreparePlaylistSwitch();
    }

    private void BeginPlaylistSwitch()
    {
        // Never combine a page-wide translation with the row reveal. Leave the cover
        // and column headings stationary while the new title leads the list.
        MainContentContainer.BeginAnimation(OpacityProperty, null);
        ContentSwitchTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        ResetCatalogReveal();
        StopPlaylistSwitch();

        ClearPendingTrackView();
        if (SystemParameters.ClientAreaAnimation && !PlaybackVisualsSuspended)
        {
            HeroInfo.BeginAnimation(OpacityProperty, CatalogMotion(.48, 1, 345, 0));
            HeroInfoTravel.BeginAnimation(TranslateTransform.YProperty, CatalogMotion(12, 0, 435, 0));
        }
    }

    private void AnimateContentSwitch(bool keepCover = false)
    {
        var slide = new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(210)) { EasingFunction = SharedEaseOutQuart, FillBehavior = FillBehavior.Stop };
        var fade = new DoubleAnimation(0.76, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseOutQuart, FillBehavior = FillBehavior.Stop };
        if (keepCover)
        {
            // A page-wide fade would dim even fully opaque artwork. Move only the text and rows.
            ContentSwitchTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            MainContentContainer.BeginAnimation(OpacityProperty, null);
            HeroInfoTravel.BeginAnimation(TranslateTransform.YProperty, slide);
            HeroInfo.BeginAnimation(OpacityProperty, fade);
            LocalListTravel.BeginAnimation(TranslateTransform.YProperty, slide);
            TrackListView.BeginAnimation(OpacityProperty, fade);
        }
        else
        {
            ContentSwitchTranslate.BeginAnimation(TranslateTransform.YProperty, slide);
            MainContentContainer.BeginAnimation(OpacityProperty, fade);
        }
    }

    private int _heroRequest;
    private string? _heroUrl;

    private void ClearHeroCover()
    {
        ++_heroRequest;
        _heroUrl = null;
        HeroCoverFades.Children.Clear();
        HeroCoverImage.Source = null;
        PlaylistHeaderAmbientStop.Color = Colors.Transparent;
    }

    private void HideHeroCover()
    {
        ClearHeroCover();
        HeroCoverBorder.Visibility = Visibility.Collapsed;
        LocalHeroInitial.Text = string.Empty;
    }

    private void ShowHeroImage(ImageSource next)
    {
        var previous = HeroCoverImage.Source;
        if (ReferenceEquals(previous, next)) return;
        HeroCoverImage.Source = next;
        if (previous == null || !SystemParameters.ClientAreaAnimation || PlaybackVisualsSuspended)
        {
            HeroCoverFades.Children.Clear();
            return;
        }

        // The new cover stays opaque underneath. On rapid switches let earlier fades
        // finish above this one so no frame exposes the backing brush or jumps back.
        var outgoing = new Image { Source = previous, Stretch = HeroCoverImage.Stretch };
        RenderOptions.SetBitmapScalingMode(outgoing, RenderOptions.GetBitmapScalingMode(HeroCoverImage));
        HeroCoverFades.Children.Insert(0, outgoing);
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = SharedEaseOutCubic };
        fade.Completed += (_, _) => HeroCoverFades.Children.Remove(outgoing);
        outgoing.BeginAnimation(OpacityProperty, fade);
    }

    private async Task LoadHeroCoverAsync(string url)
    {
        // Sidebar, cached tracks and the refreshed QQ playlist can all report the same cover.
        if (_heroUrl == url) return;
        _heroUrl = url;
        int version = ++_heroRequest;
        HeroCoverBorder.Visibility = Visibility.Visible;
        var full = _imageCache.GetImageAsync(url, 320);
        var preview = full.IsCompleted ? null : _imageCache.TryGetCached(url, 64);
        if (preview != null) ShowHeroImage(preview);

        var bmp = await full;
        if (version != _heroRequest) return;
        if (bmp == null)
        {
            _heroUrl = null; // Allow a later refresh to retry.
            // A usable sidebar thumbnail can survive a failed high-resolution request.
            bmp = preview ?? _imageCache.TryGetCached(url, 64);
            if (bmp == null)
            {
                ClearHeroCover();
                return;
            }
        }
        if (preview != null) HeroCoverImage.Source = bmp;
        else ShowHeroImage(bmp);

        try
        {
            var palette = await Task.Run(() => ColorExtractor.Extract(bmp));
            if (version != _heroRequest) return;
            var c = palette.Accent;
            PlaylistHeaderAmbientStop.Color = Color.FromArgb(20, c.R, c.G, c.B);
        }
        catch { }
    }

    private void SyncLikedFlags(IEnumerable<TrackItem> tracks)
    {
        foreach (var t in tracks)
            t.IsLiked = !t.IsLocal && (t.Source == MusicSource.QQ
                ? _qqLikedExternalIds.Contains(t.ExternalId)
                : _likedSongIds.Contains(t.Id));
    }

    private void ReplaceCurrentTracks(List<TrackItem> tracks, bool animateReveal = false,
        bool backgroundRefresh = false, double initialOffset = 0)
    {
        SyncLikedFlags(tracks);
        SyncPlayingFlags(tracks);
        _allTracksInView = tracks;
        AppendTotalDurationToSubtitle(tracks);
        ApplyPlaylistFilter(PlaylistFilterBox.Text);
        if (_pendingTrackPosition is { } saved && saved.Key == _activeViewKey)
        {
            _pendingTrackPosition = null;
            if (saved.Filter == PlaylistFilterBox.Text) initialOffset = saved.Offset;
        }
        // The background check can finish before the cached page has settled.
        // Rebinding rows must not interrupt the reveal or force a second scroll reset.
        if (!backgroundRefresh || _skeletonActive)
        {
            ResetTracksScroll(initialOffset);
            EndTrackListSkeleton(animateReveal);
        }
        // Match the actual row cache key. Card grids load their own 320px artwork.
        if (BrowsingLocalCards) return;
        int thumbnail = AsyncImage.ScaleSize(72, 36, VisualTreeHelper.GetDpi(TracksListBox).DpiScaleX);
        foreach (var t in tracks.Take(12))
        {
            if (!string.IsNullOrEmpty(t.CoverUrl))
                _ = _imageCache.GetImageAsync(t.CoverUrl, thumbnail);
        }
    }

    private bool _suppressFilterRebuild;

    private void PlaylistFilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var kw = PlaylistFilterBox.Text;
        PlaylistFilterPlaceholder.Visibility = string.IsNullOrEmpty(kw) ? Visibility.Visible : Visibility.Collapsed;
        ClearFilterBtn.Visibility = string.IsNullOrEmpty(kw) ? Visibility.Collapsed : Visibility.Visible;

        if (_suppressFilterRebuild)
            return;

        // 每敲一个字符都 Clear+Add 几百上千行会让输入框明显发涩，这里做 140ms 防抖，
        // 输入过程中只保留最后一次。取消上一次挂起的过滤。
        _filterCts?.Cancel();
        _ = DebouncedFilterAsync(kw);
    }

    private async Task DebouncedFilterAsync(string kw)
    {
        using var owner = _filterCts = new CancellationTokenSource();
        var ct = owner.Token;
        try
        {
            await Task.Delay(140, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally { if (_filterCts == owner) _filterCts = null; }

        if (ct.IsCancellationRequested)
            return;

        ApplyPlaylistFilter(kw);
    }

    /// <summary>
    /// 过滤框只应该改变“看得见的列表”，不该把播放队列裁成匹配子集，
    /// 否则过滤后再点下一首永远只在几十首子集里循环。
    /// </summary>
    private List<TrackItem> QueueSourceFor(List<TrackItem> visibleFallback)
        => _onlyImports && _openOwner is { } owner && Viewing(owner) ? _currentTracks :
            _allTracksInView.Count > 0 ? _allTracksInView : visibleFallback;

    private void ClearFilterBtn_Click(object sender, RoutedEventArgs e)
    {
        PlaylistFilterBox.Text = string.Empty;
        PlaylistFilterBox.Focus();
    }

    private void AppendTotalDurationToSubtitle(List<TrackItem> tracks)
    {
        if (tracks.Count == 0 || ViewSubtitleText == null) return;
        string cur = ViewSubtitleText.Text ?? string.Empty;
        if (cur.Contains("总时长", StringComparison.Ordinal)) return;

        long maximumMs = TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond;
        long totalMs = 0;
        for (int i = 0; i < tracks.Count; i++)
            totalMs += Math.Min(Math.Max(0, tracks[i].DurationMs), maximumMs - totalMs);
        if (totalMs <= 0) return;

        var ts = TimeSpan.FromTicks(totalMs * TimeSpan.TicksPerMillisecond);
        string durText = ts.TotalHours >= 1
            ? $"总时长 {(int)ts.TotalHours} 小时 {ts.Minutes} 分"
            : $"总时长 {Math.Max(1, (int)Math.Round(ts.TotalMinutes))} 分钟";
        ViewSubtitleText.Text = string.IsNullOrWhiteSpace(cur) ? $"{tracks.Count} 首歌曲 · {durText}" : $"{cur} · {durText}";
    }

    private static bool MatchesPlaylistFilter(TrackItem track, string? keyword) =>
        string.IsNullOrEmpty(keyword) ||
        track.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
        track.Artists.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
        track.Album.Contains(keyword, StringComparison.OrdinalIgnoreCase);

    private void ApplyPlaylistFilter(string? keyword)
    {
        var kw = keyword?.Trim();
        if (BrowsingLocalCards) LayOutLocalCards(kw);
        // 统一为当前歌单/专辑/云盘/搜索结果按从顶到底 1, 2, 3... 编号（搜歌单内过滤时仍保留原歌单编号）
        for (int i = 0; i < _allTracksInView.Count; i++)
            _allTracksInView[i].Index = i + 1;

        List<TrackItem> visible;
        if (string.IsNullOrEmpty(kw))
        {
            visible = _allTracksInView;
        }
        else
        {
            visible = new List<TrackItem>(Math.Min(_allTracksInView.Count, 256));
            foreach (var t in _allTracksInView)
            {
                if (MatchesPlaylistFilter(t, kw))
                {
                    visible.Add(t);
                }
            }
        }

        _prefetchPage = -1;
        _prefetchEpoch++;
        if (_onlyImports && _openOwner is { } owner && Viewing(owner))
            visible = visible.Where(t => t.IsImported).ToList();
        _currentTracks = visible;
        // WPF may still realize a collapsed list during ScrollToTop and
        // UpdateLayout. Card views already have their own ItemsSource.
        if (BrowsingLocalCards)
        {
            TracksListBox.ReplaceTracks(Array.Empty<TrackItem>());
            return;
        }
        // 一次 Reset，而不是 Clear+Add 上千次
        TracksListBox.ReplaceTracks(_cloudView != null && _allTracksInView == _cloudView.Tracks
            ? _cloudRows = new CloudTrackRows(_allTracksInView, visible, kw) : (System.Collections.IEnumerable)visible);
    }

    #endregion

    #region Playback & Lyrics Sync

    private async void TracksListBox_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_batchHost == TracksListBox) return;
        if (TracksListBox.SelectedItem is TrackItem track)
        {
            ReplacePlaybackQueue(QueueSourceFor([track]), track, ViewTitleText.Text?.Trim() ?? string.Empty);
            await PlayTrackAsync(track);
        }
    }

    private AlbumItem? _currentViewingAlbum;
    private bool _viewedAlbumCollected;

    private async Task ReadAlbumCollectionAsync(AlbumItem album)
    {
        var session = _api.SessionRevision;
        CollectAlbumBtn.IsEnabled = false;
        try
        {
            var entries = await _api.GetCollectedAlbumsAsync(50);
            if (_currentViewingAlbum != album || _api.SessionRevision != session) return;
            _viewedAlbumCollected = entries.Any(a => a.Id == album.Id);
            UpdateCollectAlbumButtonVisual();
        }
        finally
        {
            if (_currentViewingAlbum == album) CollectAlbumBtn.IsEnabled = true;
        }
    }

    private void UpdateCollectAlbumButtonVisual()
    {
        if (CollectAlbumBtn == null || _currentViewingAlbum == null) return;
        bool collected = _viewedAlbumCollected;
        CollectAlbumStar.Text = collected ? "★" : "☆";
        CollectAlbumStar.SetResourceReference(TextBlock.ForegroundProperty, collected ? "ThemeAccentBrush" : "ThemeTextPrimary");
        CollectAlbumText.Text = collected ? "已收藏专辑" : "收藏专辑";
    }

    private async void CollectAlbumBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!CollectAlbumBtn.IsEnabled || _currentViewingAlbum is not { Id: > 0, Source: MusicSource.Netease } album)
            return;
        if (!_api.CurrentUser.IsLoggedIn)
        {
            ShowToast("请先扫码登录网易云后再收藏专辑");
            return;
        }

        bool target = !_viewedAlbumCollected;
        long session = _api.SessionRevision;
        CollectAlbumBtn.IsEnabled = false;
        try
        {
            bool ok = await _api.ToggleCollectAlbumAsync(album.Id, target);
            if (_api.SessionRevision != session) return;
            if (!ok)
            {
                ShowToast(target ? "收藏专辑失败，请稍后重试" : "取消收藏专辑失败，请稍后重试");
                return;
            }

            // Search results may belong to a different platform than the sidebar.
            if (_activeSource == MusicSource.Netease)
            {
                var found = _collectedAlbums.FirstOrDefault(a => a.Id == album.Id && a.Source == MusicSource.Netease);
                if (target && found == null) _collectedAlbums.Insert(0, album);
                if (!target && found != null) _collectedAlbums.Remove(found);
                SyncSidebarAlbumGroup();
            }
            if (_currentViewingAlbum == album)
            {
                _viewedAlbumCollected = target;
                UpdateCollectAlbumButtonVisual();
            }
            ShowToast(target ? $"已收藏专辑《{album.Name}》" : $"已取消收藏专辑《{album.Name}》");
        }
        finally
        {
            if (_currentViewingAlbum == album) CollectAlbumBtn.IsEnabled = true;
        }
    }

    private async void RowPlayNextBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement fe || fe.Tag is not TrackItem track)
            return;

        await EnqueueNextAsync(track);
    }

    private async Task EnqueueNextAsync(TrackItem track)
    {
        bool hadCurrent = _player.InsertNext(track);
        if (!hadCurrent)
        {
            ++_queueResetGeneration;
            _isRoamingMode = _isHeartbeatQueueActive = false;
            _queueSourceName = ViewTitleText.Text?.Trim() ?? string.Empty;
            if (_isQueueOpen) RefreshQueueList(center: false);
            await PlayTrackAsync(track);
            ShowToast($"已开始播放《{track.Name}》");
            return;
        }

        QueueMutationCompleted();
        ShowToast($"已设为下一首播放：《{track.Name}》");
    }

    private async void RowPlayBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement fe && fe.Tag is TrackItem track)
        {
            TracksListBox.SelectedItem = track;
            ReplacePlaybackQueue(QueueSourceFor([track]), track, ViewTitleText.Text?.Trim() ?? string.Empty);
            await PlayTrackAsync(track);
        }
    }

    private readonly HashSet<(MusicSource Source, long Song, long Session)> _pendingLikes = [];
    private long _neteaseLikeRevision, _qqLikeRevision;

    private async void RowLikeBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is FrameworkElement { Tag: TrackItem track }) await ChangeLikeAsync(track);
    }

    private async void BigLikeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_player.CurrentTrack is { } track) await ChangeLikeAsync(track);
    }

    private void SyncLoadedLikes()
    {
        SyncLikedFlags(_allTracksInView);
        SyncLikedFlags(_player.Queue);
        if (_player.CurrentTrack is { } now)
        {
            SyncLikedFlags([now]);
            UpdateBigLikeVisual(now);
        }
    }

    private void SetSongLiked(TrackItem track, bool liked)
    {
        if (track.Source == MusicSource.Netease)
        {
            if (liked) _likedSongIds.Add(track.Id);
            else _likedSongIds.Remove(track.Id);
        }
        else if (!string.IsNullOrEmpty(track.ExternalId))
        {
            if (liked) _qqLikedExternalIds.Add(track.ExternalId);
            else _qqLikedExternalIds.Remove(track.ExternalId);
        }

        // NetEase likes belong to the catalog ID, even when playback uses a private cloud copy.
        bool SameFavorite(TrackItem item) => track.Source == MusicSource.Netease
            ? item.Source == track.Source && track.Id != 0 && item.Id == track.Id
            : IsSameSong(item, track);

        track.IsLiked = liked;
        foreach (var item in _allTracksInView)
            if (SameFavorite(item)) item.IsLiked = liked;
        foreach (var item in _player.Queue)
            if (SameFavorite(item)) item.IsLiked = liked;
        if (_player.CurrentTrack is { } now && SameFavorite(now))
        {
            now.IsLiked = liked;
            UpdateBigLikeVisual(now);
        }
    }

    private async Task ChangeLikeAsync(TrackItem track)
    {
        if (track.IsLocal) return;
        if (track.Source == MusicSource.Netease && !_api.CurrentUser.IsLoggedIn)
        {
            ShowToast("请先扫码登录网易云后再收藏歌曲");
            return;
        }

        if (track.Source == MusicSource.QQ && (!_qq.HasCookie || _qq.NeedsLogin))
        {
            ShowToast("请先扫码登录 QQ 音乐");
            return;
        }

        bool qq = track.Source == MusicSource.QQ;
        long Session() => qq ? _qq.LoginGeneration : _api.SessionRevision;
        var account = Account(track.Source);
        long session = Session();
        var key = (track.Source, track.Id, session);
        if (!_pendingLikes.Add(key)) return;

        try
        {
            bool target = !PlayerTrackLiked(track);
            SetSongLiked(track, target);
            bool ok;
            try
            {
                ok = qq ? await _qq.SetSongLikedAsync(-track.Id, 0, target)
                        : await _api.ToggleLikeSongAsync(track.Id, target);
            }
            catch (Exception) { ok = false; }

            if (_isReallyExiting || session != Session() || Account(track.Source) != account) return;
            if (qq) ++_qqLikeRevision;
            else ++_neteaseLikeRevision;
            SetSongLiked(track, ok ? target : !target);
            if (!ok)
            {
                ShowToast("收藏状态同步失败，请稍后重试");
                return;
            }
            if (qq) ApplyQqLikedPlaylistUpdate(track, target);
            else ApplyLikedPlaylistMetadataUpdate(track, target);
            ShowToast(target ? $"已喜欢《{track.Name}》" : $"已取消喜欢《{track.Name}》");
        }
        finally { _pendingLikes.Remove(key); }
    }

    private void ApplyQqLikedPlaylistUpdate(TrackItem track, bool targetLike)
    {
        if (_activeSource == MusicSource.QQ)
        {
            var likedPl = _userPlaylists.FirstOrDefault(p =>
                p.Source == MusicSource.QQ && string.Equals(p.ExternalId, "liked", StringComparison.OrdinalIgnoreCase));
            if (likedPl != null)
            {
                var likedKey = $"pl_{likedPl.Id}";
                ForgetCachedPlaylist(likedPl);
                if (targetLike && !string.IsNullOrEmpty(track.CoverUrl))
                {
                    likedPl.CoverUrl = track.CoverUrl;
                    if (_activeViewKey == likedKey)
                        _ = LoadHeroCoverAsync(track.CoverUrl);
                }
            }
        }
        _ = LoadQQLibraryAsync(quiet: true);
    }

    private void ApplyLikedPlaylistMetadataUpdate(TrackItem track, bool liked)
    {
        if (_likedPlaylist is { } likedPl && likedPl.Source == track.Source)
        {
            likedPl.TrackCount = Math.Max(0, likedPl.TrackCount + (liked ? 1 : -1));
            var likedKey = $"pl_{likedPl.Id}";
            ForgetCachedPlaylist(likedPl);

            if (liked && !string.IsNullOrEmpty(track.CoverUrl))
            {
                // Immediately update Liked Songs cover in sidebar & hero header to the newly liked song
                likedPl.CoverUrl = track.CoverUrl;
                if (_activeViewKey == likedKey)
                    _ = LoadHeroCoverAsync(track.CoverUrl);
            }
            else if (!liked)
            {
                // Refresh latest cover from NetEase when unliking
                _ = RefreshLikedPlaylistCoverAsync(likedPl);
            }
        }
        SaveStartupCache();
    }

    private async Task RefreshLikedPlaylistCoverAsync(PlaylistItem likedPl)
    {
        try
        {
            long revision = _neteaseLikeRevision;
            long session = _api.SessionRevision;
            var pls = await _api.GetUserPlaylistsAsync(_api.CurrentUser.UserId);
            if (revision != _neteaseLikeRevision || session != _api.SessionRevision ||
                !ReferenceEquals(_likedPlaylist, likedPl)) return;
            var latest = pls.FirstOrDefault(p => p.Id == likedPl.Id);
            if (latest != null && !string.IsNullOrEmpty(latest.CoverUrl))
            {
                likedPl.CoverUrl = latest.CoverUrl;
                likedPl.TrackCount = latest.TrackCount;
                SaveStartupCache();
            }
        }
        catch { }
    }

    private bool PlayerTrackLiked(TrackItem track) => !track.IsLocal &&
        (track.IsLiked || (track.Source == MusicSource.Netease
            ? _likedSongIds.Contains(track.Id)
            : _qqLikedExternalIds.Contains(track.ExternalId)));

    private void UpdateBigLikeVisual(TrackItem? track)
    {
        if (_miniAddTrack != null && !ReferenceEquals(track, _miniAddTrack)) CloseMiniAdd();
        bool liked = track != null && PlayerTrackLiked(track);
        BigLikeBtn.IsEnabled = MiniLikeBtn.IsEnabled = track is { IsLocal: false };
        MiniLikeBtn.Opacity = MiniLikeBtn.IsEnabled ? 1 : .5;
        MiniLikeBtn.ToolTip = track?.IsLocal == true ? "本地歌曲可添加到歌单，无法收藏到云端我喜欢" : null;
        MiniLikeLabel.Text = liked ? "取消喜欢" : "添加到我喜欢";
        System.Windows.Automation.AutomationProperties.SetName(MiniLikeBtn, MiniLikeLabel.Text);
        MiniAddBtn.IsEnabled = MiniCollectBtn.IsEnabled = BigCollectBtn.IsEnabled = track != null;
        var key = liked ? "IconHeartFilledGeometry" : "IconHeartOutlineGeometry";
        var geom = Application.Current.Resources[key] as Geometry;

        BigLikeBtn.ToolTip = MiniLikeBtn.ToolTip ?? MiniLikeLabel.Text;
        System.Windows.Automation.AutomationProperties.SetName(BigLikeBtn, MiniLikeLabel.Text);
        if (geom != null) BigLikeIcon.Data = geom;
        BigLikeIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, liked ? "ThemeAccentBrush" : "LyricInk");
        if (MiniLikeIcon != null)
        {
            if (geom != null) MiniLikeIcon.Data = geom;
            if (liked)
                MiniLikeIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ThemeAccentBrush");
            else
                MiniLikeIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ThemeIconFill");
        }
    }

    private async void PlayAllBtn_Click(object sender, RoutedEventArgs e)
    {
        var source = QueueSourceFor([]);
        if (source.Count == 0)
            return;
        // 列表被过滤时从“看得见的第一首”开始，但队列仍是完整列表
        var first = _currentTracks.Count > 0 ? _currentTracks[0] : source[0];
        ReplacePlaybackQueue(source, first, ViewTitleText.Text?.Trim() ?? string.Empty);
        await PlayTrackAsync(first);
    }

    private async void ShuffleAllBtn_Click(object sender, RoutedEventArgs e)
    {
        var source = QueueSourceFor([]);
        if (source.Count == 0)
            return;
        _player.Mode = PlayMode.Shuffle;
        UpdatePlayModeVisual();
        var picked = source[Random.Shared.Next(source.Count)];
        ReplacePlaybackQueue(source, picked, ViewTitleText.Text?.Trim() ?? string.Empty);
        await PlayTrackAsync(picked);
    }

    /// <summary>
    /// 按曲目来源解析播放地址：网易云走 _api，QQ 音乐走 _qq（需要 Cookie）。
    /// url 为空时 error 是给用户看的原因。
    /// </summary>
    // 预取的播放地址：只留一条，命中后立刻作废。切歌时省掉一次网络往返。
    private PrefetchedPlayback? _prefetchedUrl;
    private long _actualQualityTrackId;
    private (long Song, long Owner) _qualityCloud;
    private MusicSource _actualQualitySource;
    private AudioQuality? _actualTrackQuality;
    private MusicSource _playingSource;

    private void RecordingLock_Click(object sender, RoutedEventArgs e)
    {
        if (_player.CurrentTrack is not { CloudSongId: 0, IsLocal: false } song || song.Source != _qualityPopupSource) return;
        string id = DevicePlaylistStore.Key(song);
        var next = new HashSet<string>(_settings.SourceLocks);
        if (RecordingLock.IsChecked == true) next.Add(id); else next.Remove(id);
        _settings.SourceLocks = next;
        AppSettingsService.SaveAsync(_settings);
        _playbackRevisions.Advance(song.Source);
        InvalidatePlaybackArtifacts(song.Source);
        ShowToast(next.Contains(id) ? "已锁定原音源，下次播放本曲生效" : "已解除本曲音源锁定");
    }

    private void SmartSource_Click(object sender, RoutedEventArgs e)
    {
        _settings.SmartSourceFallback = SmartSourceBox.IsChecked == true;
        AppSettingsService.SaveAsync(_settings);
        foreach (var source in new[] { MusicSource.Netease, MusicSource.QQ })
        {
            _playbackRevisions.Advance(source);
            InvalidatePlaybackArtifacts(source);
        }
    }

    private (AudioQuality Requested, string? Reason) _qualityFallback;

    private void MarkAudioSource(PlaybackResolution resolved)
    {
        var key = resolved.Key;
        _actualQualityTrackId = key.Id;
        _qualityCloud = (key.CloudSongId, key.CloudOwnerId);
        _actualQualitySource = key.Source;
        _actualTrackQuality = resolved.ActualQuality;
        _qualityFallback = (key.Quality, resolved.QualityNote);
        _playingSource = key.AudioSource;
        StartListening(key);
        if (_player.CurrentTrack is { } current && key.IsTrack(current))
        {
            CheckPlayingPreview(current, key.AudioSource == key.Source && _player.IsCurrentTrackLoaded,
                (long)_player.Duration.TotalMilliseconds);
            if (key.AudioSource == key.Source && _player.IsCurrentTrackLoaded)
                StartAutoCache(current);
        }
        if (key.AudioSource != key.Source)
            ShowToast(_qq.NeedsLogin && key.Source == MusicSource.QQ
                ? "QQ 音乐登录已失效，已用网易云播放。请在设置中重新扫码"
                : $"智能音源补全 · 正在使用{PlatformName(key.AudioSource)}播放");
    }

    private PlaybackCacheKey CapturePlaybackKey(TrackItem track) => new(track.Source, track.Id,
        GetPreferredQuality(track.Source), _playbackRevisions.Get(track.Source),
        track.Source == MusicSource.Netease ? _api.SessionRevision : -1, CloudSongId: track.CloudSongId, CloudOwnerId: track.CloudOwnerId);

    // 也会在 BASS 锁/原生回调中执行：只读取原子修订号，不进入 Dispatcher 或 API 会话锁。
    private bool IsPlaybackCurrent(PlaybackCacheKey key) =>
        (key.OfflineGeneration == null || key.OfflineGeneration == Volatile.Read(ref _songCacheGeneration)) &&
        (key.SnapshotGeneration == null || key.SnapshotGeneration == SnapshotRevision(key.Source)) &&
        _playbackRevisions.IsCurrent(key,
        key.Source == MusicSource.Local ? -1 : _api.SessionRevision);

    private void OnNeteaseSessionChanged(long revision)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        _ = Dispatcher.BeginInvoke(() =>
        {
            long current = _api.SessionRevision;
            if (current == _observedNeteaseSessionRevision) return;
            _observedNeteaseSessionRevision = current;
            if (_freeListenRuns.TryGetValue(MusicSource.Netease, out var ne) && !ne.Probe.IsCurrent)
                ResetFreeListenSession(MusicSource.Netease);
            InvalidatePlaybackArtifacts(MusicSource.Netease, sessionOnly: true);
            if (_cloudView is { } view && view.Session != current)
            {
                _activeViewKey = "cloud_disk"; // Detach and cancel the previous account's enumerator.
                ReplaceCurrentTracks([]);
                ViewSubtitleText.Text = "账号已切换，请重新打开云盘";
            }
        });
    }

    private void OnPlaybackOrderChanged()
    {
        CancelAutomaticAdvance();
        ++_prefetchRevision;
        _prefetchedUrl = null;
        _audioPrefetchCts?.Cancel();
        _audioPrefetchKey = null;
    }

    private void InvalidatePlaybackArtifacts(MusicSource source, bool sessionOnly = false)
    {
        CancelAutomaticAdvance();
        if (!sessionOnly && _player.CurrentTrack?.Source == source)
            _reconnectCts?.Cancel();
        bool Affected(PlaybackCacheKey key) => sessionOnly
            ? key.NeteaseSessionRevision >= 0 && !IsPlaybackCurrent(key)
            : key.Source == source || key.AudioSource == source;
        if (_prefetchedUrl is { } cached && Affected(cached.Resolution.Key)) _prefetchedUrl = null;
        if (_audioPrefetchKey is { } pending && Affected(pending))
        {
            _audioPrefetchCts?.Cancel();
            _audioPrefetchKey = null;
        }
        _player.InvalidateStalePreload();
        foreach (var key in _buffers.Entries.Keys.Where(Affected).ToArray()) _buffers.Remove(key);
    }

    private async Task<PlaybackResolution> ResolvePlayUrlAsync(TrackItem track, PlaybackCacheKey key, CancellationToken ct,
        bool forceRefresh = false, bool allowOffline = false)
    {
        if (track.IsLocal)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(track.LocalFilePath))
                return new(key, null, Error: "本地文件已移动或删除，请从新位置重新添加");
            try
            {
                var localPath = Path.GetExtension(track.LocalFilePath).Equals(".ncm", StringComparison.OrdinalIgnoreCase)
                    ? await _ncmAudio.GetPlayableFileAsync(track.LocalFilePath, ct)
                    : track.LocalFilePath;
                return new(key, localPath);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                return new(key, null, Error: $"本地音频读取失败：{ex.Message}");
            }
        }
        // Playback grants may change while a URL is still in the normal 12-minute cache.
        // Alternate paths (a retry or a stale prefetch) may not resolve an offline selection online.
        if (track.OfflineOnly) return new(key, null, Error: "请从原歌单播放在线版本");
        if (track.CloudSongId == 0 && track.Fee == 1 && IsFreeAccount(track.Source)) forceRefresh = true;
        if (!forceRefresh && _prefetchedUrl is { } cached && cached.Resolution.Key.IsTrack(track)
            && cached.Resolution.Key.Quality == key.Quality && IsPlaybackCurrent(cached.Resolution.Key)
            && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(5))
        {
            _prefetchedUrl = null;
            return cached.Resolution;
        }

        PlaybackResolution original;
        try
        {
            original = await ResolveProviderAsync(track, key, key.Quality, forceRefresh, ct);
        }
        catch (Exception error) when (NeteaseApiClient.LoginFailure(error))
        {
            original = new(key, null, Error: "网易云登录状态已失效，请重新登录");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is System.Net.Http.HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            original = new(key, null, Error: $"{PlatformName(track.Source)} · {ReadFallback.Explain(ex)}");
        }
        ct.ThrowIfCancellationRequested();
        if (allowOffline && (original.Url == null || SongFileStore.CanUseCache(track, original)) &&
            await ReadOfflineSongAsync(track, key, ct) is { } cachedSong) return cachedSong;
        return original.Url != null ? original : await TryOtherSourceAsync(track, original, forceRefresh, ct);
    }

    private async Task<PlaybackResolution> ResolveProviderAsync(TrackItem track, PlaybackCacheKey key,
        AudioQuality quality, bool forceRefresh, CancellationToken ct)
    {
        key = key with { Listener = track.Source == MusicSource.QQ
            ? _qq.CaptureListenTarget(track.Id, track.ExternalId) : _api.CaptureListenTarget(track.Id) };
        if (track.Source == MusicSource.QQ)
        {
            bool knownExpired = _qq.NeedsLogin;
            var stream = await _qq.ResolveAudioAsync(track.ExternalId, quality, track.MediaMid, ct,
                recheck: forceRefresh && quality is (AudioQuality.Master or AudioQuality.QqPremium or AudioQuality.Spatial) && track.Source == key.Source);
            if (knownExpired != _qq.NeedsLogin && !ct.IsCancellationRequested)
            {
                if (_activeSource == MusicSource.QQ) RenderQQUserHeader(true);
                RefreshSettingsDynamicInfo();
            }
            return new(key, stream.Url, stream.ActualQuality, stream.Error, stream.QualityNote);
        }
        if (track.CloudSongId > 0)
        {
            if (track.CloudOwnerId != _api.CurrentUser.UserId || track.CloudOwnerId <= 0)
                return new(key, null, Error: "请切回这首云盘歌曲所属的网易云账号");
            var cloud = forceRefresh ? await _api.RefreshSongUrlAsync(track.CloudSongId, quality, ct)
                : await _api.GetSongUrlAsync(track.CloudSongId, quality, ct);
            if (!string.IsNullOrWhiteSpace(cloud.Url))
                return new(key, cloud.Url, AudioQualityExtensions.FromApiLevel(cloud.Level));
            if (track.CloudSongId == track.Id || !IsPlaybackCurrent(key))
                return new(key, null, Error: "未能取得云盘原曲，请检查登录或稍后重试");
        }
        var result = await _api.ResolveTrackUrlAsync(track, quality, forceRefresh, ct);
        return new(key, result.Url, AudioQualityExtensions.FromApiLevel(result.Level),
            result.Url == null ? (!_api.CurrentUser.IsLoggedIn ? "网易云尚未登录，请先检查登录状态" : result.Issue?.Detail ?? "网易云没有返回完整音源，平台未说明原因") : null);
    }

    private async Task<PlaybackResolution> TryOtherSourceAsync(TrackItem track, PlaybackResolution original,
        bool forceRefresh, CancellationToken ct)
    {
        if (track.CloudSongId > 0 || _settings.SourceLocks.Contains(DevicePlaylistStore.Key(track)) || !_settings.SmartSourceFallback || track.IsLocal || original.Key.AudioSource != track.Source ||
            string.IsNullOrWhiteSpace(track.Name) || track.DurationMs <= 0) return original;
        var target = Other(track.Source);
        if (target == MusicSource.QQ && (!_qq.HasCookie || _qq.NeedsLogin))
            return original with
            {
                Error = $"{original.Error ?? "未获得完整音源"}。QQ 音乐尚未登录，无法补全音源。"
            };
        var revision = _playbackRevisions.Get(target);
        var key = target == MusicSource.QQ ? original.Key with { QqFallbackRevision = revision } :
            original.Key with { NeteaseSessionRevision = _api.SessionRevision, NeteaseFallbackRevision = revision };
        try
        {
            string query = $"{track.Name} {track.PrimaryArtistName}".Trim();
            var results = target == MusicSource.QQ ? await _qq.SearchSongsAsync(query, 12, ct)
                : await _api.SearchSongsAsync(query, 12, ct);
            ct.ThrowIfCancellationRequested();
            foreach (var candidate in RecordingMatcher.Rank(track, results))
            {
                if (!IsPlaybackCurrent(key) || !_settings.SmartSourceFallback) break;
                var match = await ResolveProviderAsync(candidate, key, GetPreferredQuality(target), forceRefresh, ct);
                if (!string.IsNullOrEmpty(match.Url)) return match;
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        ct.ThrowIfCancellationRequested();
        return original;
    }

    private void SaveLastQueueIfChanged(bool force = false)
    {
        try
        {
            // The playback service replaces the snapshot on any row/order change.
            // Changing only the selected row updates settings without rewriting all songs.
            var snapshot = _player.QueueSnapshot;
            string srcName = _queueSourceName;
            if (!force && _lastSavedQueue == (snapshot, srcName)) return;
            _lastSavedQueue = (snapshot, srcName);
            long generation = Interlocked.Increment(ref _queueSaveGeneration);
            _ = Task.Run(() =>
            {
                lock (_queueSaveLock)
                {
                    if (generation == Interlocked.Read(ref _queueSaveGeneration))
                        AppSettingsService.SaveLastQueue(srcName, snapshot);
                }
            });
        }
        catch { }
    }

    private void SaveLastPlaybackState(bool saveToDisk, bool explicitSeek = false)
    {
        try
        {
            if (_player.CurrentTrack is TrackItem cur && _pendingResumeTrack == null)
            {
                _settings.RememberTrack(cur, _player.ReadProgressPosition().TotalSeconds, _player.IsPlaying,
                    !explicitSeek && _currentProgressRatio > 0 && _lastProgressSecond != 0, _player.CurrentQueueIndex);
            }
            else if (_pendingResumeTrack != null)
            {
                _settings.RememberTrack(_pendingResumeTrack, _pendingResumeSeconds, false, false, _player.CurrentQueueIndex);
            }
            _settings.LastPlayMode = (int)_player.Mode;
            if (saveToDisk)
                AppSettingsService.SaveAsync(_settings);
        }
        catch { }
    }

    private void RestoreLastPlaybackState()
    {
        if (_playbackStateRestored) return;
        _playbackStateRestored = true;
        try
        {
            if (Enum.IsDefined(typeof(PlayMode), _settings.LastPlayMode))
            {
                _player.Mode = (PlayMode)_settings.LastPlayMode;
                UpdatePlayModeVisual();
            }

            if (_settings.LastTrack == null || string.IsNullOrWhiteSpace(_settings.LastTrack.Name))
                return;

            var track = _settings.LastTrack.ToPlaybackTrack();
            double totalSec = track.DurationMs > 0 ? track.DurationMs / 1000.0 : 0.0;
            double savedSec = totalSec > 2.0
                ? Math.Clamp(_settings.LastPositionSeconds, 0.0, totalSec - 1.0)
                : Math.Max(0.0, _settings.LastPositionSeconds);

            _pendingResumeTrack = track;
            _pendingResumeSeconds = savedSec;

            // 同时恢复上次播放队列（歌单/专辑/搜索/云盘等），切上一首/下一首和播完连播均无缝衔接
            var (savedQueueSource, savedQueueTracks) = AppSettingsService.LoadLastQueue();
            if (savedQueueTracks.Count > 0)
            {
                track = _settings.RestoreQueueRow(savedQueueTracks, track);
                _pendingResumeTrack = track;
                ReplacePlaybackQueue(savedQueueTracks, track, savedQueueSource);
            }
            else
            {
                ReplacePlaybackQueue([track], track, string.Empty);
            }
            OnTrackChanged(track);

            // 还原上次精准进度条位置与时间显示（暂停态静默就绪，点击播放或按空格即可从上次位置无缝续播）
            if (totalSec > 0.0)
            {
                _currentProgressRatio = Math.Clamp(savedSec / totalSec, 0.0, 1.0);
                UpdateProgressBarVisuals(_currentProgressRatio);
                string curStr = FormatTime(TimeSpan.FromSeconds(savedSec));
                string totStr = FormatTime(TimeSpan.FromSeconds(totalSec));
                CurrentTimeText.Text = curStr;
                BigCurrentTimeText.Text = curStr;
                TotalTimeText.Text = totStr;
                BigTotalTimeText.Text = totStr;
                _smtc?.UpdatePlaybackState(false);
                _smtc?.UpdateTimeline(TimeSpan.FromSeconds(savedSec), TimeSpan.FromSeconds(totalSec));

                // Windows can reset a new media session after the first Loaded handler.
                // Re-publish once after startup, only while this same resume point is pending.
                var restored = track;
                Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
                {
                    if (_isReallyExiting || _player.IsPlaying || !ReferenceEquals(_pendingResumeTrack, restored) ||
                        _lastUiTrack != (restored.Source, restored.Id) ||
                    !AudioPlayerService.SameSong(restored, _player.CurrentTrack) ||
                    _lyricTimingTrackKey != LyricTimingKey(restored)) return;
                    _smtc?.UpdateMetadata(restored.Name, restored.Artists, restored.Album, preserveCover: true);
                    _smtc?.UpdatePlaybackState(false);
                    _smtc?.UpdateTimeline(TimeSpan.FromSeconds(_pendingResumeSeconds), TimeSpan.FromSeconds(totalSec));
                }));
            }

            if (!_isSilentStartup)
            {
                _ = LoadArtworkAndAmbientAsync(track, CancellationToken.None);
                _ = RestoreLastLyricsAsync(track);
            }
        }
        catch { }
    }

    private async Task RestoreLastLyricsAsync(TrackItem track)
    {
        try
        {
            await LoadLyricsAsync(track, CancellationToken.None);
            if (_pendingResumeTrack != null && LyricTimingKey(track) == _lyricTimingTrackKey && _lyrics.Count > 0)
                UpdateActiveLyric(LyricPlaybackPosition);
        }
        catch { }
    }

    // Cancel old work before publishing the next track. A matching audio
    // download can be adopted by the new request; never cancel that handoff.
    private void CancelTrackWork(TrackItem? next)
    {
        ++_prefetchRevision;
        _reconnectCts?.Cancel();
        _qualityChangeCts?.Cancel();
        _playTrackCts?.Cancel();
        if (next == null) CancelFreeListenCheck();
        if (next == null && _startingTrackCts is { } start) FinishTrackStart(start);
        _lyricsLookup?.Cancel();
        _lyricsPicker?.Cancel();
        if (next == null || _player.CurrentTrack == null || !AudioPlayerService.SameSong(next, _player.CurrentTrack))
            _actualTrackQuality = null;
        if (_audioPrefetchKey is { } key && (next == null || !key.IsTrack(next) || !IsPlaybackCurrent(key)))
        {
            _audioPrefetchCts?.Cancel();
            _audioPrefetchKey = null;
            _audioPrefetchTask = null;
        }
        if (next == null || _prefetchedUrl is { } cached && !cached.Resolution.Key.IsTrack(next))
            _prefetchedUrl = null;
    }

    private CancellationTokenSource BeginTrackWork(TrackItem track)
    {
        CancelTrackWork(track);
        var current = ReplaceTrackLifetime();
        _startingLifetimes.Add(current);
        return current;
    }

    // The current track still owns its token after startup for reconnects and artwork.
    // A superseded startup releases its own source once all awaited calls unwind.
    private readonly HashSet<CancellationTokenSource> _startingLifetimes = [];
    private CancellationTokenSource ReplaceTrackLifetime()
    {
        RetireTrackLifetime();
        return _playTrackCts = new CancellationTokenSource();
    }

    private void RetireTrackLifetime()
    {
        var previous = _playTrackCts;
        _playTrackCts = null;
        if (previous != null && !_startingLifetimes.Contains(previous)) previous.Dispose();
    }

    private void EndTrackWork(CancellationTokenSource owner)
    {
        _startingLifetimes.Remove(owner);
        if (_playTrackCts != owner) owner.Dispose();
    }

    private void FinishTrackStart(CancellationTokenSource owner)
    {
        if (!ReferenceEquals(_startingTrackCts, owner)) return;
        _startingTrackCts = null;
        if (!owner.IsCancellationRequested) _player.FinishPreparingPlayback(owner.Token);
        if (_isReallyExiting) return;
        RefreshTransportButtons();
        if (_qualityMarkDeferred) UpdateQualityBadgeTexts();
    }

    private CancellationTokenSource PrefetchDeadline(int seconds)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_playTrackCts?.Token ?? CancellationToken.None);
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        return cts;
    }

    private async Task PlayTrackAsync(TrackItem track, double startPositionSeconds = 0, bool isBackgroundResume = false,
        ListenProbe? verified = null)
    {
        CancelAutomaticAdvance();
        if (!isBackgroundResume) _backgroundResumeVersion++;
        // A seek from the restored, paused player already has this track's lyrics.
        // Rebinding the same cues mid-scroll would reset the virtualized viewport.
        bool resumeWithLyrics = ReferenceEquals(track, _pendingResumeTrack) &&
            _lyricsBound && _lyrics.Count > 0 && LyricTimingKey(track) is string resumeKey && resumeKey == _lyricTimingTrackKey;
        // Preserve a requested resume point through URL/decode preparation and
        // transient Stop notifications; clear it only after actual native seek.
        _pendingResumeTrack = startPositionSeconds > 0.5 ? track : null;
        _pendingResumeSeconds = Math.Max(0, startPositionSeconds);

        if ((isBackgroundResume || startPositionSeconds > 0) && _listening.IsSelected(track.Source, track.Id))
            _listening.Interrupt();
        else
            SubmitListening(_listening.Finish());

        _player.InvalidatePreload(verified == null ? track : null);
        var cts = BeginTrackWork(track);
        _startingTrackCts = cts;
        var ct = cts.Token;

        try
        {
            // Immediately sync UI text; artwork/lyrics start here so they still run in parallel
            // with the audio-URL request, but they are inside try so nothing escapes to async void.
            OnTrackChanged(track);
            var artworkTask = LoadArtworkAndAmbientAsync(track, ct);
            var lyricsTask = resumeWithLyrics ? Task.CompletedTask : LoadLyricsAsync(track, ct);

            // 若下一首已预打开则直接等 PlayUrl 原子互换（省去同步 Close 阻塞）；否则立刻静音卸载旧曲。
            if (!_player.HasPreloadedTrack(track))
                _player.StopImmediatelyForSwitch();

            _player.PreparePlayback(track, ct);
            StartFreeListenCheck(track);
            RefreshTransportButtons();
            TimeSpan? startPos = startPositionSeconds > 0.5 ? TimeSpan.FromSeconds(startPositionSeconds) : null;
            if (verified != null)
            {
                if (!await PlayVerifiedOriginalAsync(verified, track, ct)) return;
            }
            else if (!track.IsLocal && !track.OfflineOnly && _player.NetworkStreamingUnsupported)
            {
                if (!await PlayFromBufferAsync(track, cts, ct, startPos)) return;
            }
            else
            {
                bool openFailed = false;
                var resolved = await PlaybackPreparation.PrepareAsync(() => CapturePlaybackKey(track),
                    (key, token) =>
                    {
                        openFailed = false;
                        return ResolveWithOfflineAsync(track, key, token);
                    },
                    async (value, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (!IsPlaybackCurrent(value.Key)) return value;
                        bool started = await _player.PlayUrlAsync(track, value.Url!, isLocalFile: track.IsLocal || IsOfflinePlayback(value.Key),
                            isValid: () => IsPlaybackCurrent(value.Key), cancellationToken: token, startPosition: startPos);
                        token.ThrowIfCancellationRequested();
                        if (started || !IsPlaybackCurrent(value.Key)) return value;
                        if (IsOfflinePlayback(value.Key))
                        {
                            if (track.OfflineOnly) return value with { Url = null, Error = "缓存文件不可用，请重新打开离线列表或重新缓存" };
                            value = await ResolvePlayUrlAsync(track, CapturePlaybackKey(track), token, forceRefresh: true);
                            if (!IsPlaybackCurrent(value.Key) || string.IsNullOrEmpty(value.Url)) return value;
                            started = await _player.PlayUrlAsync(track, value.Url!, isLocalFile: false,
                                isValid: () => IsPlaybackCurrent(value.Key), cancellationToken: token, startPosition: startPos);
                            if (started || !IsPlaybackCurrent(value.Key)) return value;
                        }
                        if (track.IsLocal)
                        {
                            openFailed = true;
                            return value with { Url = null };
                        }
                        // 网络开流失败的本地缓冲也属于同一请求，避免错误事件另起流程覆盖新流。
                        var buffered = await PrepareBufferedPlaybackAsync(track, value, token);
                        bool Valid() => IsPlaybackCurrent(buffered.Key);
                        started = await _buffers.OpenAsync(buffered, Valid, path =>
                            _player.PlayUrlAsync(track, path, isLocalFile: true,
                                isValid: Valid, cancellationToken: token, startPosition: startPos), token);
                        if (string.IsNullOrEmpty(buffered.Url))
                            return buffered with { Url = null, Error = $"《{track.Name}》缓冲失败，请检查网络" };
                        openFailed = !started;
                        if (!started) return buffered with { Url = null };
                        TrimBufferedAudio(buffered.Key);
                        return buffered;
                    }, IsPlaybackCurrent, ct);
                if (string.IsNullOrEmpty(resolved.Url))
                {
                    // 最终本地开流失败由 PlaybackError 处理；旧会话产物由准备流程重试。
                    if (!openFailed)
                        ShowToast(resolved.Error ?? $"《{track.Name}》暂无可用播放地址（可能需要 VIP 或版权受限）");
                    return;
                }
                MarkAudioSource(resolved);
                UpdateQualityBadgeTexts();
                if (_isRoamingMode) _ = FetchMoreRoamTracksIfNeededAsync();
                if (_isHeartbeatQueueActive && _player.Mode == PlayMode.Heartbeat)
                    _ = FetchMoreHeartbeatTracksIfNeededAsync(track);
            }

            ct.ThrowIfCancellationRequested();
            // Paused opens get no playback ticks. Once attached, use the decoder even
            // if the user pressed pause before the first position notification.
            if (_player.IsCurrentTrackLoaded && AudioPlayerService.SameSong(_pendingResumeTrack, track))
            {
                _pendingResumeTrack = null;
                _pendingResumeSeconds = 0;
            }
            FinishTrackStart(cts);
            // 切歌时异步持久化最新曲目与歌单队列（不阻塞 UI 线程）
            _settings.RememberTrack(track, _player.ReadProgressPosition().TotalSeconds, _player.IsPlaying,
                showingProgress: false, queueIndex: _player.CurrentQueueIndex);
            _settings.LastPlayMode = (int)_player.Mode;
            _lastProgressSaveTickMs = Environment.TickCount64;
            AppSettingsService.SaveAsync(_settings);
            SaveLastQueueIfChanged();

            // 封面/歌词失败绝不该变成未处理异常
            await Task.WhenAll(artworkTask, lyricsTask);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && ReferenceEquals(_playTrackCts, cts))
                ShowToast(verified != null ? $"{verified.Brand} 原曲播放失败，请重新检查后再试" : $"播放出错：{ex.Message}");
        }
        finally
        {
            FinishTrackStart(cts);
            EndTrackWork(cts);
        }
    }

    /// <summary>
    /// 当前曲目剩余约 14 秒时解析并预热下一首。遇到不可用的地址时尝试后续曲目。
    /// </summary>
    private async Task PrefetchNextTrackWithSkipAsync(TrackItem initialNext)
    {
        int revision = _prefetchRevision;
        var currentTrack = _player.CurrentTrack;
        try
        {
            using var cts = PrefetchDeadline(10);
            var candidates = _player.AutomaticCandidates();
            if (candidates.Count == 0 || !AudioPlayerService.SameSong(initialNext, candidates[0])) return;
            foreach (var candidate in candidates)
            {
                if (revision != _prefetchRevision) return;
                if (_player.HasPreloadedTrack(candidate)) return;
                var resolved = await ResolveWithOfflineAsync(candidate, CapturePlaybackKey(candidate), cts.Token);
                if (cts.IsCancellationRequested || revision != _prefetchRevision ||
                    !ReferenceEquals(currentTrack, _player.CurrentTrack) || !IsPlaybackCurrent(resolved.Key)) return;
                if (!string.IsNullOrEmpty(resolved.Url))
                {
                    _prefetchedUrl = IsOfflinePlayback(resolved.Key) ? null : new(resolved, DateTime.UtcNow);
                    PreloadRecording(candidate, resolved, candidate.IsLocal);
                    return;
                }
            }
        }
        catch { }
    }

    private async Task PrefetchNextTrackUrlAsync()
    {
        var currentTrack = _player.CurrentTrack;
        var next = _player.PeekNextTrack();
        if (next == null) return;
        var key = CapturePlaybackKey(next);
        if (_prefetchedUrl is { } cached && cached.Resolution.Key.IsTrack(next) &&
            cached.Resolution.Key.Quality == key.Quality && IsPlaybackCurrent(cached.Resolution.Key) &&
            DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(5)) return;
        int revision = _prefetchRevision;
        try
        {
            using var cts = PrefetchDeadline(8);
            var resolved = await ResolveWithOfflineAsync(next, key, cts.Token);
            if (string.IsNullOrEmpty(resolved.Url) || cts.IsCancellationRequested ||
                revision != _prefetchRevision || !ReferenceEquals(currentTrack, _player.CurrentTrack) ||
                !IsPlaybackCurrent(resolved.Key)) return;
            _prefetchedUrl = IsOfflinePlayback(resolved.Key) ? null : new(resolved, DateTime.UtcNow);
            await Task.Delay(600, cts.Token);
            if (!cts.IsCancellationRequested && revision == _prefetchRevision &&
                ReferenceEquals(currentTrack, _player.CurrentTrack) &&
                (next.IsLocal || IsOfflinePlayback(resolved.Key) || !_player.NetworkStreamingUnsupported) && IsPlaybackCurrent(resolved.Key))
                PreloadRecording(next, resolved, next.IsLocal);
        }
        catch { }
    }

    /// <summary>
    /// 真·无缝切歌回调：音频已在 AudioPlayerService 内部零延迟切换并起播，
    /// 这里只负责同步封面、歌词、队列高亮并继续预加载再下一首。
    /// </summary>
    private async Task OnGaplessTrackAdvancedAsync(TrackItem track)
    {
        if (_isReallyExiting || _player.CurrentTrack is not { } selected || !AudioPlayerService.SameSong(track, selected)) return;
        var owner = BeginTrackWork(track);
        var ct = owner.Token;
        try
        {
            if (_preloadedRecording is { } next && next.Key.IsTrack(track) && IsPlaybackCurrent(next.Key))
                MarkAudioSource(next);
            else
            {
                _actualTrackQuality = null;
                SubmitListening(_listening.Finish());
                _playingSource = track.Source;
            }
            _preloadedRecording = null;
            _prefetchedUrl = null;
            UpdateQualityBadgeTexts();

            if (_isQueueOpen)
                RefreshQueueList();

            var artworkTask = LoadArtworkAndAmbientAsync(track, ct);
            var lyricsTask = LoadLyricsAsync(track, ct);
            if (_isRoamingMode)
                _ = FetchMoreRoamTracksIfNeededAsync();
            if (_isHeartbeatQueueActive && _player.Mode == PlayMode.Heartbeat)
                _ = FetchMoreHeartbeatTracksIfNeededAsync(track);

            await Task.WhenAll(artworkTask, lyricsTask);
        }
        catch (OperationCanceledException) { }
        catch { }
        finally { EndTrackWork(owner); }
    }

    /// <summary>本地缓冲按来源、曲目、音质及会话修订隔离。</summary>
    private readonly PlaybackBufferCache _buffers = new(PlaybackTempFiles.Shared);
    private Task? _audioPrefetchTask;
    private CancellationTokenSource? _audioPrefetchCts;
    private PlaybackCacheKey? _audioPrefetchKey;

    private async Task<PlaybackResolution> PrepareBufferedPlaybackAsync(TrackItem track, PlaybackResolution resolved, CancellationToken ct,
        bool forceRefresh = false)
    {
        if (track.IsLocal) return resolved;
        if (_buffers.Entries.TryGetValue(resolved.Key, out var cached) && File.Exists(cached.Path))
            return cached.Resolve(resolved.Key);
        if (_audioPrefetchTask is { } pending && _audioPrefetchKey == resolved.Key)
        {
            await pending.WaitAsync(ct);
            if (_buffers.Entries.TryGetValue(resolved.Key, out var ready) && File.Exists(ready.Path))
                return ready.Resolve(resolved.Key);
        }
        ct.ThrowIfCancellationRequested();
        bool isQqUrl = PlaybackPreparation.IsQqCdnUrl(resolved.Url!);
        var file = isQqUrl
            ? await _qq.DownloadAudioToTempFileAsync(resolved.Url!, track.Id, ct)
            : await _api.DownloadAudioToTempFileAsync(resolved.Url!, track.Id, ct);
        if (string.IsNullOrEmpty(file))
        {
            var fallback = await TryOtherSourceAsync(track, resolved with { Url = null }, forceRefresh, ct);
            if (fallback.Url != null)
            {
                resolved = fallback;
                file = fallback.Key.AudioSource == MusicSource.QQ
                    ? await _qq.DownloadAudioToTempFileAsync(fallback.Url, track.Id, ct)
                    : await _api.DownloadAudioToTempFileAsync(fallback.Url, track.Id, ct);
            }
        }
        return resolved with { Url = file };
    }

    private async Task<bool> PlayFromBufferAsync(TrackItem track, CancellationTokenSource? cts, CancellationToken ct, TimeSpan? startPosition = null)
    {
        bool openFailed = false;
        var prepared = await PlaybackPreparation.PrepareAsync(() => CapturePlaybackKey(track),
            (key, token) =>
            {
                openFailed = false;
                return ResolvePlayUrlAsync(track, key, token);
            },
            async (value, token) =>
            {
                var buffered = await PrepareBufferedPlaybackAsync(track, value, token);
                bool Valid() => !IsStaleFallback(track, cts) && IsPlaybackCurrent(buffered.Key);
                bool started = await _buffers.OpenAsync(buffered, Valid, path =>
                    _player.PlayUrlAsync(track, path, isLocalFile: true,
                        isValid: Valid, cancellationToken: token, startPosition: startPosition), token);
                openFailed = !started && !string.IsNullOrEmpty(buffered.Url);
                return started ? buffered : buffered with { Url = null };
            }, IsPlaybackCurrent, ct);
        if (ct.IsCancellationRequested || IsStaleFallback(track, cts) || !IsPlaybackCurrent(prepared.Key)) return false;
        if (string.IsNullOrEmpty(prepared.Url) || !File.Exists(prepared.Url))
        {
            if (!openFailed) ShowToast(prepared.Error ?? $"《{track.Name}》缓冲失败，请检查网络");
            return false;
        }
        TrimBufferedAudio(prepared.Key);
        MarkAudioSource(prepared);
        UpdateQualityBadgeTexts();
        _ = PrefetchNextTrackAudioAsync();
        if (_isRoamingMode) _ = FetchMoreRoamTracksIfNeededAsync();
        if (_isHeartbeatQueueActive && _player.Mode == PlayMode.Heartbeat)
            _ = FetchMoreHeartbeatTracksIfNeededAsync(track);
        return true;
    }

    private void TrimBufferedAudio(PlaybackCacheKey keepKey)
    {
        foreach (var key in _buffers.Entries.Keys.ToArray())
        {
            if (key == keepKey || key == _audioPrefetchKey) continue;
            _buffers.Remove(key);
        }
    }

    private Task PrefetchNextTrackAudioAsync()
    {
        int revision = _prefetchRevision;
        var currentTrack = _player.CurrentTrack;
        var next = _player.PeekNextTrack();
        if (next == null) return Task.CompletedTask;
        if (next.IsLocal || next.OfflineOnly) return PrefetchNextTrackUrlAsync();
        var key = CapturePlaybackKey(next);
        var cached = _buffers.Entries.FirstOrDefault(pair => pair.Key.IsTrack(next) &&
            pair.Key.Quality == key.Quality && IsPlaybackCurrent(pair.Key) && File.Exists(pair.Value.Path));
        if (cached.Value != null)
        {
            PreloadRecording(next, cached.Value.Resolve(cached.Key), true);
            return Task.CompletedTask;
        }
        if (_audioPrefetchKey is { } pendingKey && pendingKey.IsTrack(next) &&
            IsPlaybackCurrent(pendingKey) && _audioPrefetchTask is { IsCompleted: false }) return _audioPrefetchTask;
        _audioPrefetchCts?.Cancel();
        _audioPrefetchCts?.Dispose();
        _audioPrefetchCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct = _audioPrefetchCts.Token;
        _audioPrefetchKey = key;
        return _audioPrefetchTask = DownloadNextAsync();

        async Task DownloadNextAsync()
        {
            try
            {
                await Task.Delay(2500, ct);
                if (ct.IsCancellationRequested || revision != _prefetchRevision ||
                    !ReferenceEquals(currentTrack, _player.CurrentTrack) || !IsPlaybackCurrent(key)) return;
                var resolved = await ResolvePlayUrlAsync(next, key, ct);
                if (ct.IsCancellationRequested || revision != _prefetchRevision ||
                    !ReferenceEquals(currentTrack, _player.CurrentTrack) || !IsPlaybackCurrent(resolved.Key) || string.IsNullOrEmpty(resolved.Url)) return;
                _audioPrefetchKey = resolved.Key;
                var file = PlaybackPreparation.IsQqCdnUrl(resolved.Url)
                    ? await _qq.DownloadAudioToTempFileAsync(resolved.Url, next.Id, ct)
                    : await _api.DownloadAudioToTempFileAsync(resolved.Url, next.Id, ct);
                if (string.IsNullOrEmpty(file)) return;
                bool adopted = _startingTrackCts != null && _audioPrefetchKey == resolved.Key &&
                    _player.CurrentTrack is { } active && resolved.Key.IsTrack(active);
                if (ct.IsCancellationRequested || !IsPlaybackCurrent(resolved.Key) || !File.Exists(file) ||
                    (!adopted && (revision != _prefetchRevision || !ReferenceEquals(currentTrack, _player.CurrentTrack))))
                {
                    PlaybackTempFiles.Shared.Release(file);
                    return;
                }
                _buffers.Remember(resolved with { Url = file });
                if (adopted) return;
                if (_player.PeekNextTrack() is { } candidate && resolved.Key.IsTrack(candidate))
                    PreloadRecording(next, resolved with { Url = file }, true);
            }
            catch (OperationCanceledException) { }
            catch { }
        }
    }

    /// <summary>
    /// 判断一次降级播放是否已经过期：用户切歌、或新的播放请求已经取代了它。
    /// 不做过期校验的话，上一首的降级任务会在几十秒后把旧歌重新推回播放器。
    /// </summary>
    private bool IsStaleFallback(TrackItem track, CancellationTokenSource? cts)
    {
        if (!ReferenceEquals(cts, _playTrackCts))
            return true;
        if (cts?.IsCancellationRequested == true)
            return true;
        // CurrentTrack 已经换成别的歌（例如用户点了另一首）→ 本次降级作废
        return _player.CurrentTrack is TrackItem current && !AudioPlayerService.SameSong(current, track);
    }

    private CancellationTokenSource? _reconnectCts;
    private int _transportRevision;

    /// <summary>弱网续连使用同一播放请求的准备与原生提交流程，保留断点并校验曲目、音质与会话。</summary>
    private async Task ReconnectCurrentTrackAsync(TrackItem track, TimeSpan resumePos)
    {
        if (track.IsLocal || track.OfflineOnly) return;
        var parentCts = _playTrackCts;
        if (parentCts == null || IsStaleFallback(track, parentCts) || !_player.PlayWhenReady)
            return;

        _reconnectCts?.Cancel();
        using var reconnectCts = CancellationTokenSource.CreateLinkedTokenSource(parentCts.Token);
        _reconnectCts = reconnectCts;
        var ct = reconnectCts.Token;
        int qualityRevision = _qualityRevision;
        int transportRevision = _transportRevision;
        bool IsCurrentRequest() => !ct.IsCancellationRequested && !IsStaleFallback(track, parentCts) &&
            qualityRevision == _qualityRevision && ReferenceEquals(_reconnectCts, reconnectCts);
        bool beganNativeOpen = false;
        void EnsureCurrentRequest()
        {
            if (!IsCurrentRequest() || (!beganNativeOpen && (transportRevision != _transportRevision || !_player.PlayWhenReady)))
                throw new OperationCanceledException(ct);
        }

        int[] backoffMs = [1500, 3000, 5000, 8000, 12000];
        string posText = FormatTime(resumePos);
        ShowToast($"网络波动，正在从 {posText} 自动续连…");
        try
        {
            for (int attempt = 0; attempt < backoffMs.Length; attempt++)
            {
                if (!IsCurrentRequest() || transportRevision != _transportRevision) return;
                await Task.Delay(backoffMs[attempt], ct);
                EnsureCurrentRequest();
                try
                {
                    // 续连重新取链；上一轮缓存和过期直链均不复用。
                    _prefetchedUrl = null;
                    TimeSpan? seekPos = resumePos.TotalSeconds > 0.5 ? resumePos : null;
                    var resolved = await PlaybackPreparation.PrepareAsync(() =>
                        {
                            EnsureCurrentRequest();
                            return CapturePlaybackKey(track);
                        }, ResolveReconnectUrlAsync, async (value, token) =>
                        {
                            EnsureCurrentRequest();
                            if (!IsPlaybackCurrent(value.Key)) return value;
                            beganNativeOpen = true;
                            bool started = await _player.PlayUrlAsync(track, value.Url!, isLocalFile: false,
                                isValid: () => IsCurrentRequest() && IsPlaybackCurrent(value.Key),
                                cancellationToken: token, startPosition: seekPos);
                            token.ThrowIfCancellationRequested();
                            if (started || !IsPlaybackCurrent(value.Key)) return value;
                            EnsureCurrentRequest();
                            var buffered = await PrepareBufferedPlaybackAsync(track, value, token, forceRefresh: true);
                            bool Valid() => IsCurrentRequest() && IsPlaybackCurrent(buffered.Key);
                            started = await _buffers.OpenAsync(buffered, Valid, path =>
                                _player.PlayUrlAsync(track, path, isLocalFile: true,
                                    isValid: Valid, cancellationToken: token, startPosition: seekPos), token);
                            EnsureCurrentRequest();
                            if (!started) return buffered with { Url = null };
                            TrimBufferedAudio(buffered.Key);
                            return buffered;
                        }, IsPlaybackCurrent, ct);
                    EnsureCurrentRequest();
                    if (transportRevision != _transportRevision) return;
                    if (string.IsNullOrEmpty(resolved.Url)) continue;
                    MarkAudioSource(resolved);
                    UpdateQualityBadgeTexts();
                    if (!_player.IsPlaying) return;

                    double beforeSec = _player.Position.TotalSeconds;
                    await Task.Delay(2600, ct);
                    EnsureCurrentRequest();
                    if (transportRevision != _transportRevision || !_player.IsPlaying) return;
                    double afterSec = _player.Position.TotalSeconds;
                    if (Math.Abs(afterSec - beforeSec) > 0.15 || afterSec > resumePos.TotalSeconds + 0.2)
                    {
                        DiagnosticLogger.Info("AudioPlayer", $"Auto-reconnect succeeded on attempt {attempt + 1} at {posText}: {track.Name}");
                        return;
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    DiagnosticLogger.Warn("AudioPlayer", $"Auto-reconnect attempt {attempt + 1} failed: {ex.Message}");
                }
            }

            if (IsCurrentRequest() && transportRevision == _transportRevision)
            {
                _pendingResumeTrack = track;
                _pendingResumeSeconds = resumePos.TotalSeconds;
                _player.StopImmediatelyForSwitch();
                double totalSec = Math.Max(track.DurationMs / 1000.0, resumePos.TotalSeconds);
                if (totalSec > 0)
                {
                    _currentProgressRatio = Math.Clamp(resumePos.TotalSeconds / totalSec, 0.0, 1.0);
                    UpdateProgressBarVisuals(_currentProgressRatio);
                    CurrentTimeText.Text = posText;
                    BigCurrentTimeText.Text = posText;
                }
                ShowToast($"网络连接中断，恢复后点击播放即可从 {posText} 继续");
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_reconnectCts, reconnectCts)) _reconnectCts = null;
        }

        Task<PlaybackResolution> ResolveReconnectUrlAsync(PlaybackCacheKey key, CancellationToken token)
        {
            EnsureCurrentRequest();
            return ResolvePlayUrlAsync(track, key, token, forceRefresh: true);
        }
    }

    private int _artworkGeneration;
    private string? _lyricsCoverUrl;

    private async Task UpgradeLyricsCoverAsync(CancellationToken ct = default)
    {
        if (!_isLyricsViewOpen || string.IsNullOrEmpty(_lyricsCoverUrl)) return;
        _lyricsCoverUpgradeDeferred = PlaybackVisualsSuspended;
        if (_lyricsCoverUpgradeDeferred) return;

        int generation = _artworkGeneration;
        int opening = _lyricsTransitionGeneration;
        try
        {
            var cover = await _imageCache.GetLyricsCoverAsync(_lyricsCoverUrl, ct);
            if (cover != null && generation == _artworkGeneration && opening == _lyricsTransitionGeneration &&
                _isLyricsViewOpen && !ct.IsCancellationRequested &&
                (BigCoverImage.Source is not System.Windows.Media.Imaging.BitmapSource preview || cover.PixelWidth > preview.PixelWidth))
            {
                if (PlaybackVisualsSuspended) { _lyricsCoverUpgradeDeferred = true; return; }
                BigCoverImage.Source = cover;
                // The HD endpoint can recover after the playback cover failed.
                if (MiniCoverImage.Source == null)
                {
                    MiniCoverImage.Source = cover;
                    _ = PushSmtcThumbnailAsync(cover, ct);
                }
                if (_lastCoverSourceForGlass == null)
                    await UseCoverPaletteAsync(cover, generation, false, ct);
                else
                    await SampleDisplayedAlbumAsync(cover, generation, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task SampleDisplayedAlbumAsync(System.Windows.Media.Imaging.BitmapSource cover,
        int generation, CancellationToken ct)
    {
        var sampled = await Task.Run(() => ColorExtractor.SampleAlbumInk(cover), ct);
        if (generation == _artworkGeneration && !ct.IsCancellationRequested &&
            ReferenceEquals(BigCoverImage.Source, cover) && sampled.HasValue)
        {
            UpdateAlbumInk(sampled);
            SetDesktopAlbumColor(sampled);
        }
    }

    private async Task LoadArtworkAndAmbientAsync(TrackItem track, CancellationToken ct)
    {
        int generation = ++_artworkGeneration;
        _lyricsCoverUrl = null;
        _lyricsCoverUpgradeDeferred = false;
        _artworkDeferred = PlaybackVisualsSuspended;
        if (_artworkDeferred && _smtc == null && !DesktopWantsAlbumColor) return;
        if (track.OfflineOnly)
        {
            await ResolveOfflineArtworkAsync(track, generation, ct);
            if (ct.IsCancellationRequested || generation != _artworkGeneration) return;
        }
        bool placeholder = false;
        // Fast path 1: 0ms switch if 400px cover is already in RAM
        System.Windows.Media.Imaging.BitmapSource? bmp = _imageCache.TryGetCached(track.CoverUrl, 400);
        if (bmp == null)
        {
            // The thumbnail size varies with the source view and display scaling.
            var thumb = _imageCache.TryGetPlaybackPreview(track.CoverUrl);
            if (track.OfflineOnly && thumb == null && !string.IsNullOrEmpty(track.CoverUrl))
            {
                thumb = await _imageCache.ReadOfflinePreviewAsync(track.CoverUrl, ct);
                if (ct.IsCancellationRequested || generation != _artworkGeneration) return;
            }
            if (!PlaybackVisualsSuspended && thumb != null)
            {
                MiniCoverImage.Source = thumb;
                if (!_isLyricsViewOpen)
                    BigCoverImage.Source = thumb;
            }
            bmp = await _imageCache.GetImageAsync(track.CoverUrl, 400, ct);
            if (bmp == null && generation == _artworkGeneration && !ct.IsCancellationRequested &&
                !track.IsLocal && !string.IsNullOrEmpty(track.CoverUrl))
            {
                // The row may have loaded while the cover request was pending.
                bmp = thumb ?? await _imageCache.ReadOfflinePreviewAsync(track.CoverUrl, ct, skipFull: true);
            }
        }
        if (ct.IsCancellationRequested || generation != _artworkGeneration)
            return;
        if (bmp == null && (track.IsLocal || track.OfflineOnly))
        {
            placeholder = true;
            bmp = GetLocalMusicArtwork();
        }

        if (bmp != null) _ = PushSmtcThumbnailAsync(bmp, ct);
        // 媒体键仍使用当前曲目的缩略图，后台不生成大图、模糊层或预取下一首。
        if (PlaybackVisualsSuspended)
        {
            _artworkDeferred = true;
            if (!placeholder && bmp != null && DesktopWantsAlbumColor)
            {
                var ink = await Task.Run(() => ColorExtractor.SampleAlbumInk(bmp), ct);
                if (generation == _artworkGeneration && !ct.IsCancellationRequested) SetDesktopAlbumColor(ink);
            }
            return;
        }
        _artworkDeferred = false;
        if (bmp == null)
        {
            _lyricsCoverUrl = track.CoverUrl;
            MiniCoverImage.Source = BigCoverImage.Source = BigCoverPrevImage.Source = null;
            ClearArtworkPalette();
            _ = UpgradeLyricsCoverAsync(ct);
            return;
        }

        // Start the transition with the preview; replacing its pixels later must not restart the animation.
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        MiniCoverImage.Source = bmp;
        MiniCoverImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });

        if (_isLyricsViewOpen && BigCoverImage.Source != null && !ReferenceEquals(BigCoverImage.Source, bmp))
        {
            BigCoverPrevImage.Source = BigCoverImage.Source;
            var prevFade = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease };
            prevFade.Completed += (_, _) =>
            {
                if (generation == _artworkGeneration)
                    BigCoverPrevImage.Source = null;
            };
            BigCoverPrevImage.BeginAnimation(OpacityProperty, prevFade);
            var prevShrink = new DoubleAnimation(1.0, 0.94, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease };
            BigCoverPrevScale.BeginAnimation(ScaleTransform.ScaleXProperty, prevShrink);
            BigCoverPrevScale.BeginAnimation(ScaleTransform.ScaleYProperty, prevShrink);

            BigCoverImage.Source = bmp;
            BigCoverImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(340)) { EasingFunction = ease });
            var nextZoom = new DoubleAnimation(0.93, 1.0, TimeSpan.FromMilliseconds(420))
            {
                EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.16 }
            };
            BigCoverNextScale.BeginAnimation(ScaleTransform.ScaleXProperty, nextZoom);
            BigCoverNextScale.BeginAnimation(ScaleTransform.ScaleYProperty, nextZoom);
            BigCoverNextTranslate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(14.0, 0.0, TimeSpan.FromMilliseconds(360)) { EasingFunction = ease });
        }
        else
        {
            BigCoverPrevImage.Source = null;
            BigCoverPrevImage.Opacity = 0;
            BigCoverImage.Source = bmp;
            BigCoverImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease });
        }

        await UseCoverPaletteAsync(bmp, generation, placeholder, ct);
        if (generation == _artworkGeneration && !ct.IsCancellationRequested)
        {
            _lyricsCoverUrl = track.CoverUrl;
            _ = UpgradeLyricsCoverAsync(ct);
            if (!PlaybackVisualsSuspended) PreloadNextTrackCover();
        }
    }

    private void ClearArtworkPalette()
    {
        ++_lyricsMeshGeneration;
        _lastCoverSourceForGlass = null;
        _albumBackdrops = null;
        _lyricAlbumColor = null;
        SetDesktopAlbumColor(null);
        LyricsMeshPrevImage.BeginAnimation(OpacityProperty, null);
        LyricsMeshImage1.BeginAnimation(OpacityProperty, null);
        LyricsMeshPrevImage.Source = LyricsMeshImage1.Source = LyricsMeshImage2.Source = null;
        AnimateAmbientPalette(new AmbientPalette());
    }

    private async Task UseCoverPaletteAsync(System.Windows.Media.Imaging.BitmapSource bmp, int generation,
        bool placeholder, CancellationToken ct)
    {
        if (generation != _artworkGeneration || ct.IsCancellationRequested) return;
        try
        {
            bool classic = Look.LyricsBackdrop == "Classic";
            var (palette, sampled, backgrounds) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                Color? ink = null;
                var ambient = placeholder ? new AmbientPalette() : ColorExtractor.Extract(bmp, out ink);
                return (ambient, ink, AlbumBackdrops.Create(bmp, ct, classic));
            }, ct);
            if (ct.IsCancellationRequested || generation != _artworkGeneration) return;
            SetDesktopAlbumColor(sampled);
            if (PlaybackVisualsSuspended) { _artworkDeferred = true; return; }
            _lastCoverSourceForGlass = bmp;
            _lyricAlbumColor = sampled;
            _albumBackdrops = backgrounds;
            PrepareClassicIfNeeded();
            ApplyLyricsMeshWithCrossfade(SelectedBackdrop);
            AnimateAmbientPalette(palette);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task PushSmtcThumbnailAsync(System.Windows.Media.Imaging.BitmapSource bmp, CancellationToken ct)
    {
        int generation = _artworkGeneration;
        if (ct.IsCancellationRequested) return;
        try
        {
            static byte[] Encode(System.Windows.Media.Imaging.BitmapSource source, int limit, int quality)
            {
                double scale = (double)limit / Math.Max(source.PixelWidth, source.PixelHeight);
                if (scale < 1)
                    source = new System.Windows.Media.Imaging.TransformedBitmap(source, new ScaleTransform(scale, scale));
                var encoder = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = quality };
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(source));
                using var ms = new MemoryStream();
                encoder.Save(ms);
                return ms.ToArray();
            }
            var media = _smtc;
            var (bar, card) = await Task.Run(() =>
            {
                var preview = Encode(bmp, 200, 84);
                ct.ThrowIfCancellationRequested();
                // Both encoders start with the decoded cover. Never enlarge a cached preview.
                var thumbnail = media == null ? null : Encode(bmp, 400, 92);
                return (preview, thumbnail);
            }, ct);
            if (ct.IsCancellationRequested || generation != _artworkGeneration) return;
            _taskbarPreview.SetArtwork(bar);
            if (card != null && media != null && ReferenceEquals(media, _smtc))
                await media.UpdateThumbnailAsync(card, ct);
        }
        catch { }
    }

    private int _lyricsMeshGeneration;

    /// <summary>切歌时歌词页封面背景“底图常亮 + 顶层单向淡入（350ms）”，100% 不透底且防连点竞态。</summary>
    private void ApplyLyricsMeshWithCrossfade(System.Windows.Media.Imaging.BitmapSource? newMesh, bool animate = true)
    {
        int gen = Interlocked.Increment(ref _lyricsMeshGeneration);
        if (!animate || newMesh == null)
        {
            LyricsMeshPrevImage.BeginAnimation(OpacityProperty, null);
            LyricsMeshImage1.BeginAnimation(OpacityProperty, null);
            LyricsMeshPrevImage.Source = newMesh;
            LyricsMeshPrevImage.Opacity = 1.0;
            LyricsMeshImage1.Source = newMesh;
            LyricsMeshImage2.Source = null;
            LyricsMeshImage1.Opacity = 0.0;
            return;
        }

        var existing = (LyricsMeshImage1.Opacity > 0.5 && LyricsMeshImage1.Source != null)
            ? LyricsMeshImage1.Source
            : (LyricsMeshPrevImage.Source ?? LyricsMeshImage1.Source);
        if (existing != null && !ReferenceEquals(existing, newMesh) && _isLyricsViewOpen)
        {
            // 下层 Prev 始终保持 1.0 不透明垫底，严禁淡出
            LyricsMeshPrevImage.BeginAnimation(OpacityProperty, null);
            LyricsMeshPrevImage.Source = existing;
            LyricsMeshPrevImage.Opacity = 1.0;

            // 上层 Curr(Image1) 单向从 0 -> 1 淡入，完成后固化到 Prev 并重置 Curr 透明度为 0
            LyricsMeshImage1.BeginAnimation(OpacityProperty, null);
            LyricsMeshImage1.Source = newMesh;
            LyricsMeshImage1.Opacity = 0.0;
            LyricsMeshImage2.Source = newMesh;

            var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(Look.Transition)) { EasingFunction = SharedEaseOutCubic };
            fadeIn.Completed += (_, _) =>
            {
                if (gen != _lyricsMeshGeneration)
                    return;
                LyricsMeshPrevImage.Source = newMesh;
                LyricsMeshPrevImage.Opacity = 1.0;
                LyricsMeshImage1.BeginAnimation(OpacityProperty, null);
                LyricsMeshImage1.Opacity = 0.0;
            };
            LyricsMeshImage1.BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            LyricsMeshPrevImage.BeginAnimation(OpacityProperty, null);
            LyricsMeshImage1.BeginAnimation(OpacityProperty, null);
            LyricsMeshPrevImage.Source = newMesh;
            LyricsMeshPrevImage.Opacity = 1.0;
            LyricsMeshImage1.Source = newMesh;
            LyricsMeshImage1.Opacity = 0.0;
            LyricsMeshImage2.Source = newMesh;
        }
    }

    private string? NextTrackCoverUrl()
    {
        var next = _player.PeekNextTrack();
        return ReferenceEquals(next, _player.CurrentTrack) ? null : next?.CoverUrl;
    }

    private void PreloadNextTrackCover()
    {
        var url = NextTrackCoverUrl();
        if (!string.IsNullOrEmpty(url))
            _ = _imageCache.GetImageAsync(url, 400);
    }

    private bool _lyricsReleased;

    /// <summary>最小化时丢掉歌词列表（纯文本，恢复窗口时重新解析几乎无感）。</summary>
    private void ReleaseLyricsCache()
    {
        _lyricsLookup?.Cancel();
        _rawSweep = [];
        if (_desktopSource != null) ClearDesktopLyricsList(_lyricsTarget);
        if (_lyrics.Count == 0 && !_lyricsBound)
        {
            if (_lyricsTarget != null) _lyricsReleased = true;
            return;
        }

        CancelLyricCue();
        _wordClock.Stop();
        EndLyricBrowse(recenter: false);
        _lyrics = [];
        _lyricsBound = false;
        InterruptLyricFollow();
        LyricsItemsControl.ItemsSource = null;
        _lyricsReleased = true;
        _activeLyricIndex = -1;
        NoLyricsText.Visibility = Visibility.Collapsed;
        UpdateLyricsTranslationVisual();
        LyricsScrollViewer.ScrollToVerticalOffset(0);
    }

    private void ReloadLyricsIfReleased()
    {
        if (!_lyricsReleased)
            return;

        _lyricsReleased = false;
        if ((_lyricsTarget ?? _pendingResumeTrack ?? _player.CurrentTrack) is TrackItem track)
            _ = LoadLyricsAsync(track, _playTrackCts?.Token ?? CancellationToken.None);
    }

    private void BindLyricsToVisualTree()
    {
        CancelLyricCue();
        _lyricsBound = true;
        _initialLyricPlacement = true;
        _activeLyricIndex = -1;
        _wordClock.Stop();
        EndLyricBrowse(recenter: false);
        CancelWheelScroll(LyricsScrollViewer);
        InterruptLyricFollow();
        LyricsScrollViewer.ScrollToVerticalOffset(0);

        if (_lyrics.Count == 0)
        {
            LyricsItemsControl.ItemsSource = null;
            NoLyricsText.Text = _lyricsTarget == null ? "暂无歌词" :
                _lyricsLookup != null && _lyricsSource.Length == 0 ? "正在匹配歌词…" : "暂无歌词，点击上方「匹配歌词」选择版本";
            NoLyricsText.Visibility = Visibility.Visible;
        }
        else
        {
            NoLyricsText.Visibility = Visibility.Collapsed;
            RefreshLyricDepth();
            // 一次性整表绑定，避免逐条 ObservableCollection.Add 触发上百次 UI 树重排
            LyricsItemsControl.ItemsSource = _lyrics;
            // New item containers are not always laid out when the first position arrives.
            QueueLyricAlignment();
        }
    }

    private void AllowDirect_Click(object sender, RoutedEventArgs e)
    {
        ReadFallback.Enabled = _settings.AllowDirectReads = AllowDirectBox.IsChecked == true;
        DirectOnce.IsChecked = false;
        DirectOnce.IsEnabled = !ReadFallback.Enabled;
        AppSettingsService.SaveAsync(_settings);
    }

    private List<LyricLine> _rawSweep = [];
    private bool _usingEstimatedSweep;

    private static List<LyricLine> BuildSweep(List<LyricLine> lines, long durationMs, int mode)
    {
        if (mode == 2)
            lines = lines.Select(l => new LyricLine
            {
                Time = l.Time, VocalStart = l.VocalStart, VocalEnd = l.VocalEnd,
                Text = l.Text, IsCredit = l.IsCredit, Translation = l.Translation, Romanization = l.Romanization,
                ShowTranslation = l.ShowTranslation, ShowRomanization = l.ShowRomanization
            }).ToList();
        return LyricSweep.Create(lines, durationMs, mode == 0);
    }

    private void SetLyricSweep(List<LyricLine> lines, long durationMs)
    {
        _rawSweep = lines;
        int mode = EffectiveSweepMode;
        _lyrics = BuildSweep(lines, durationMs, mode);
        _usingEstimatedSweep = mode == 0 && !ReferenceEquals(lines, _lyrics);
        int timed = _lyrics.Count(l => l.Words.Count != 0);
        LyricTimingSource.Text = _lyrics.Count == 0 ? "暂无歌词"
            : timed == 0 ? "逐行歌词" : _usingEstimatedSweep ? "逐字高亮 · 按行估算" : "逐字高亮 · 原始时间";
        LyricTimingSource.ToolTip = LyricTimingSource.Text;
        DiagnosticLogger.Info("Lyrics", $"rows={_lyrics.Count} timed={timed} estimated={_usingEstimatedSweep}");
    }

    private void SweepPace_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializingSettings) return;
        _settings.LyricSweepSpeedPercent = e.NewValue;
        _wordClock.SetPace(e.NewValue);
        ScheduleSliderSave();
    }

    private void ResetSweepPace_Click(object sender, RoutedEventArgs e) => SweepPace.Value = 100;

    private void EstimateLyricSweep_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        _settings.EstimateLyricSweep = SweepMode.SelectedIndex == 0;
        _settings.LineLyrics = SweepMode.SelectedIndex == 2;
        AppSettingsService.SaveAsync(_settings);
        RebuildSweep();
    }

    private int GlobalSweepMode => _settings.LineLyrics ? 2 : _settings.EstimateLyricSweep ? 0 : 1;
    private int SongSweepMode => _lyricTimingTrackKey is { } key &&
        _settings.SongSweepModes.TryGetValue(key, out int mode) && mode is >= 0 and <= 2 ? mode : -1;
    private int EffectiveSweepMode => SongSweepMode < 0 ? GlobalSweepMode : SongSweepMode;
    private static string SweepLabel(int mode) => mode switch { 2 => "纯逐行", 1 => "仅真实逐字", _ => "自动" };

    private void RefreshSweepChoice()
    {
        if (_isSettingsOpen) SyncSongPreferences();
        SweepButton.Content = (EffectiveSweepMode switch { 2 => "逐行", 1 => "逐字", _ => "自动" }) + " ⌄";
        SweepButton.ToolTip = (SongSweepMode < 0 ? "跟随全局 · " : "本曲 · ") + SweepLabel(EffectiveSweepMode);
        SweepButton.IsEnabled = _lyricTimingTrackKey != null;
    }

    private void SweepButton_Click(object sender, RoutedEventArgs e)
    {
        void Choice(Button button, int mode, string text)
        {
            bool selected = SongSweepMode == mode;
            button.Content = text;
            button.SetResourceReference(Control.ForegroundProperty, selected ? "LyricAccent" : "LyricInk");
            if (selected) button.SetResourceReference(Control.BackgroundProperty, "LyricShade");
            else button.ClearValue(Control.BackgroundProperty);
            button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            System.Windows.Automation.AutomationProperties.SetItemStatus(button, selected ? "已选中" : "");
        }
        Choice(UseDefaultSweep, -1, "跟随全局 · " + SweepLabel(GlobalSweepMode));
        Choice(AutoSweep, 0, SweepLabel(0));
        Choice(RealSweep, 1, SweepLabel(1));
        Choice(LineSweep, 2, SweepLabel(2));
        SweepPopup.IsOpen = true;
        _idleHideTimer.Stop();
    }

    private void SongSweep_Click(object sender, RoutedEventArgs e)
    {
        SweepPopup.IsOpen = false;
        if (_lyricTimingTrackKey is not { } key || sender is not Button { Tag: string value } ||
            !int.TryParse(value, out int mode) || mode is < -1 or > 2) return;
        if (mode == -1) _settings.SongSweepModes.Remove(key);
        else _settings.SongSweepModes[key] = mode;
        AppSettingsService.SaveAsync(_settings);
        RebuildSweep();
    }

    private void RebuildSweep()
    {
        RefreshSweepChoice();
        if (_lyrics.Count == 0 || _rawSweep.Count == 0)
        {
            _desktopLyricsWindow?.SetMainSweepMode(EffectiveSweepMode);
            return;
        }
        CancelLyricCue();
        _wordClock.Stop();
        _activeLyricIndex = -1;
        DropHiddenLyrics();
        SetLyricSweep(_rawSweep, _player.CurrentTrack?.DurationMs ?? 0);
        _lyricsBound = false;
        if (_isLyricsViewOpen && !PlaybackVisualsSuspended)
        {
            BindLyricsToVisualTree();
            UpdateActiveLyric(LyricPlaybackPosition);
        }
        if (_desktopLyricsWindow?.IsVisible == true) SyncDesktopLyricsContent(reloadList: true);
    }

    private Task LoadLyricsAsync(TrackItem track, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || LyricTimingKey(track) != _lyricTimingTrackKey) return Task.CompletedTask;
        if (PlaybackVisualsSuspended && !DesktopLyricsActive && !_desktopWaitingForLyrics)
        {
            _lyricsReleased = true;
            return Task.CompletedTask;
        }
        var request = ResolveLyricsAsync(track, ct);
        // 本地曲目还要跨平台搜索，不阻塞播放和切歌。
        return track.IsLocal ? Task.CompletedTask : request;
    }

    private void ApplyTrackLyrics(TrackItem track, List<LyricLine> lines)
    {
        _lyricsReleased = false;
        foreach (var line in lines)
        {
            line.ShowTranslation = _settings.ShowLyricsTranslation;
            line.ShowRomanization = _settings.ShowLyricsRomanization;
        }
        DropHiddenLyrics();
        SetLyricSweep(lines, track.DurationMs);
        QueueViewWarmup();
        _lyricsBound = false;
        _activeLyricIndex = -1;
        UpdateLyricsTranslationVisual();

        // 只有在歌词页打开时才立即构建歌词 UI 树；未打开时零开销缓存，彻底消除切歌瞬间卡顿！
        if (_isLyricsViewOpen && !PlaybackVisualsSuspended)
        {
            BindLyricsToVisualTree();
            UpdateActiveLyric(LyricPlaybackPosition);
        }

        if (IsDesktopLyricsEnabled) CheckDesktopVisibility();
        SyncDesktopLyricsContent(reloadList: true);
    }

    private void LyricsTranslationBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowLyricsTranslation = !_settings.ShowLyricsTranslation;
        foreach (var line in _lyrics)
            line.ShowTranslation = _settings.ShowLyricsTranslation;
        UpdateLyricLanguage();
    }

    private void LyricsRomanizationBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.ShowLyricsRomanization = !_settings.ShowLyricsRomanization;
        foreach (var line in _lyrics)
            line.ShowRomanization = _settings.ShowLyricsRomanization;
        UpdateLyricLanguage();
    }

    private void UpdateLyricLanguage()
    {
        AppSettingsService.SaveAsync(_settings);
        UpdateLyricsTranslationVisual();
        QueueLyricAlignment();
    }

    private void UpdateLyricsTranslationVisual()
    {
        SetToggle(LyricsTranslationBtn, LyricsTranslationBtnText, "翻译",
            _lyrics.Any(line => line.HasTranslation), _settings.ShowLyricsTranslation);
        SetToggle(LyricsRomanizationBtn, LyricsRomanizationBtnText, "音译",
            _lyrics.Any(line => line.HasRomanization), _settings.ShowLyricsRomanization);

        void SetToggle(Button button, TextBlock label, string name, bool available, bool enabled)
        {
            button.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            label.Text = enabled ? "已开启" : "已关闭";
            label.SetResourceReference(TextBlock.ForegroundProperty, enabled ? "LyricInk" : "LyricSecondary");
            button.ToolTip = (enabled ? "关闭" : "开启") + "歌词" + name;
        }
    }

    private void SyncPlayingFlags(IEnumerable<TrackItem> tracks)
    {
        PlayingCopy(tracks, _player.CurrentTrack, syncFlags: true);
    }

    // Windows has its own metadata lifetime. A lyric timing key can stay the
    // same across tag corrections, and the player also confirms a selection twice.
    private (MusicSource Source, long Id, string Mid, string Path, string Name, string Artists,
        string Album, string Cover, long Cloud, long Owner)? _publishedTrack;

    private void PublishNowPlaying(TrackItem? track)
    {
        if (track == null)
        {
            _publishedTrack = null;
            _taskbarPreview.SetTrack(null);
            Title = BuildInfo.Product;
            RefreshTrayState();
            _smtc?.ClearTrack();
            return;
        }

        var key = (track.Source, track.Id, track.ExternalId, track.LocalFilePath,
            track.Name, track.Artists, track.Album, track.CoverUrl, track.CloudSongId, track.CloudOwnerId);
        if (_publishedTrack == key) return;
        _publishedTrack = key;
        ++_artworkGeneration;
        Title = $"{track.Name} - {track.Artists} | {BuildInfo.Product}";
        _taskbarPreview.SetTrack(track);
        RefreshTrayState();
        _smtc?.UpdateMetadata(track.Name, track.Artists, track.Album);
        if (track.DurationMs > 0)
            _smtc?.UpdateTimeline(TimeSpan.Zero, TimeSpan.FromMilliseconds(track.DurationMs));
        BigTitleText.Text = track.Name;
        SetImmersiveTrackCredits(track);
    }

    private void OnTrackChanged(TrackItem track)
    {
        if (!AudioPlayerService.SameSong(track, _autoCacheTrack)) _autoCacheTransfer?.Cancel();
        if (_freeListenRuns.TryGetValue(track.Source, out var run) && !run.Probe.ForTrack(track))
            CancelFreeListenCheck(track.Source);
        PublishNowPlaying(track);
        SetMiniCredits(track);
        SyncComments(track);
        // PlayTrackAsync can set the title before the engine advances its queue index.
        // Reconcile list highlights and the actual stream quality on the engine notification too.
        RefreshCoverQueue();
        _lastUiTrack = (track.Source, track.Id);
        SyncPlayingFlags(_allTracksInView);
        if (_qualityAnchor == BigQualityBadge || _qualityAnchor == MiniQualityBadge) CloseQualityMenu();
        UpdateQualityBadgeTexts();
        UpdateBigLikeVisual(track);
        var timingKey = LyricTimingKey(track);
        if (timingKey != null && timingKey == _lyricTimingTrackKey)
            return;
        if (_isDraggingSlider && Mouse.Captured is UIElement captured)
            captured.ReleaseMouseCapture();
        SweepPopup.IsOpen = false;
        _rawSweep = [];
        _lyricTimingTrackKey = timingKey;
        RefreshSweepChoice();
        DropHiddenLyrics();
        SetLyricsTarget(track);
        LyricTimingSource.Text = "正在获取歌词…";
        CancelLyricCue();
        _wordClock.Stop();
        SyncLyricTimingControls();
        if (_lyrics.Count > 0)
        {
            _lyrics = [];
            _lyricsBound = false;
            if (_isLyricsViewOpen && !PlaybackVisualsSuspended) BindLyricsToVisualTree();
        }
        LyricsTranslationBtn.Visibility = Visibility.Collapsed;
        LyricsRomanizationBtn.Visibility = Visibility.Collapsed;
        ClearChorusMarker();
        _ = LoadChorusMarkerAsync(track);

        // Smooth text fade transition on track switch
        var fade = new DoubleAnimation(0.25, 1.0, TimeSpan.FromMilliseconds(260));
        MiniTitleText.BeginAnimation(OpacityProperty, fade);
        BigTitleText.BeginAnimation(OpacityProperty, fade);

        _lyricsReleased = false;
        ResetDesktopLyricsTrack(track);
    }

    private void OnPlayStateChanged(bool isPlaying)
    {
        _listening.Interrupt();
        if (isPlaying && _player.CurrentTrack is { } started)
            _ = RecordRecentTrackAsync(started);
        SyncExclusiveButtons();
        AnimatePlaybackBars = isPlaying && !PlaybackVisualsSuspended;
        if (_isLyricsViewOpen && !PlaybackVisualsSuspended && _lyricsBound)
            UpdateActiveLyric(LyricPlaybackPosition);
        if (!isPlaying && _pendingResumeTrack == null && _player.CurrentTrack != null)
            SaveLastPlaybackState(saveToDisk: true);

        _smtc?.UpdatePlaybackState(isPlaying);
        if (_player.Duration > TimeSpan.Zero)
            _smtc?.UpdateTimeline(_player.Position, _player.Duration);

        RefreshTransportButtons();

        // Apple Music signature artwork spring scale on play/pause (skip hidden animation clock when lyrics view is closed)
        var targetScale = isPlaying ? 1.0 : 0.90;
        if (_isLyricsViewOpen && !PlaybackVisualsSuspended)
        {
            SyncAmbientClock();
            var anim = new DoubleAnimation(targetScale, TimeSpan.FromMilliseconds(420))
            {
                EasingFunction = SharedBackEaseOut
            };
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
            if (isPlaying)
                StartCoverRhythm();
        }
        else
        {
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BigCoverScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BigCoverScale.ScaleX = targetScale;
            BigCoverScale.ScaleY = targetScale;
        }
    }

    private void UpdatePlaybackCheckpoint(TimeSpan pos)
    {
        if (_pendingResumeTrack != null && _player.IsPlaying && _player.IsCurrentTrackLoaded &&
            AudioPlayerService.SameSong(_player.CurrentTrack, _pendingResumeTrack) &&
            _player.Position.TotalSeconds >= _pendingResumeSeconds - 0.75)
        {
            _pendingResumeTrack = null;
            _pendingResumeSeconds = 0;
        }
        // 每 5 秒自动静默记录一次当前曲目与精准秒数（最小化/托盘播放期间同样生效，防异常退出丢进度）
        if (_player.IsPlaying && _pendingResumeTrack == null && pos.TotalSeconds >= 1.0)
        {
            long nowMs = Environment.TickCount64;
            if (!_inSizeMove && nowMs - _lastProgressSaveTickMs >= 5000)
            {
                _lastProgressSaveTickMs = nowMs;
                SaveLastPlaybackState(saveToDisk: true);
            }
        }
    }

    private void OnPositionUpdated(TimeSpan pos, TimeSpan dur)
    {
        // Detaching the previous decoder reports (0, 0) before the resumed
        // stream is ready. That notification must not seek back to the intro.
        if (dur == TimeSpan.Zero && pos == TimeSpan.Zero && _pendingResumeTrack is { DurationMs: > 0 } resume)
        {
            pos = TimeSpan.FromSeconds(_pendingResumeSeconds);
            dur = TimeSpan.FromMilliseconds(resume.DurationMs);
        }
        UpdatePlaybackCheckpoint(pos);
        UpdateDesktopLyricPosition(pos, discontinuity: _seekingTrack);
        if (PlaybackVisualsSuspended || WindowState == WindowState.Minimized)
            return;

        _lyricTrackDurationMs = dur.TotalMilliseconds;
        if (!_isDraggingSlider && dur.TotalSeconds > 0)
        {
            _currentProgressRatio = Math.Clamp(pos.TotalSeconds / dur.TotalSeconds, 0.0, 1.0);
            UpdateProgressBarVisuals(_currentProgressRatio);
        }

        // 20Hz tick 里只在“秒”变化时才写 Text：每 50ms 写 4 个 TextBlock 会让排版反复重算。
        var totStr = FormatTime(dur);
        if (totStr != _lastTotalTimeText)
        {
            _lastTotalTimeText = totStr;
            TotalTimeText.Text = totStr;
            BigTotalTimeText.Text = totStr;
        }

        int sec = (int)pos.TotalSeconds;
        if (!_isDraggingSlider && sec != _lastProgressSecond)
        {
            _lastProgressSecond = sec;
            var curStr = FormatTime(pos);
            if (!_isLyricsViewOpen || MainShellGrid.IsVisible) CurrentTimeText.Text = curStr;
            if (_isLyricsViewOpen)
                BigCurrentTimeText.Text = curStr;
        }

        if (_isLyricsViewOpen)
            UpdateActiveLyric(pos, _seekingTrack);
    }

    private void UpdateProgressBarVisuals(double ratio, bool animate = false)
    {
        if (!_isLyricsViewOpen || MainShellGrid.IsVisible) MiniProgressFill?.SetRatio(ratio, animate);
        if (_isLyricsViewOpen) BigProgressFill?.SetRatio(ratio, animate);
    }

    private (MusicSource Source, long Id)? _currentChorusTrack;
    private long _currentChorusStartMs;
    private double _currentChorusRatio = -1;
    private CancellationTokenSource? _chorusCts;

    private void ClearChorusMarker()
    {
        _chorusCts?.Cancel();
        _currentChorusTrack = null;
        _estimatedChorus = null;
        _waitingForReference = false;
        _currentChorusStartMs = 0;
        _currentChorusRatio = -1;
        if (MiniChorusMarker != null) MiniChorusMarker.Visibility = Visibility.Collapsed;
        if (BigChorusMarker != null) BigChorusMarker.Visibility = Visibility.Collapsed;
    }

    private readonly Dictionary<(long Id, long Duration), long> _qqChorusReferences = new();
    private bool _waitingForReference;
    private long? _estimatedChorus;

    private async Task EstimateQqChorusAsync(TrackItem track, List<LyricLine> lines, CancellationToken ct)
    {
        try
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(track.Name + " " + track.Album, @"(?i)\blive\b|现场|演唱会|纯音乐|伴奏|instrumental")) return;
            var start = await Task.Run(() => ChorusLocator.Estimate(lines, track.DurationMs), ct);
            if (ct.IsCancellationRequested || _lastUiTrack != (track.Source, track.Id) ||
                _currentChorusTrack != null || start == null) return;
            _estimatedChorus = start;
            if (!_waitingForReference) ShowChorus(track, start.Value, "歌词估算");
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* Malformed lyrics must never affect playback. */ }
    }

    private async Task LoadChorusMarkerAsync(TrackItem track)
    {
        if (track.IsLocal || _api == null || track.Id == 0) return;
        _chorusCts?.Cancel();
        using var owner = _chorusCts = new CancellationTokenSource();
        var ct = owner.Token;
        var identity = (track.Source, track.Id);
        _waitingForReference = true;
        try
        {
            if (track.Source == MusicSource.Netease)
            {
                var chorus = await _api.GetSongChorusAsync(track.Id, ct);
                if (!ct.IsCancellationRequested && chorus.HasValue)
                    ShowChorus(track, chorus.Value.StartMs, "网易云音乐");
                return;
            }
            if (track.Source != MusicSource.QQ || track.DurationMs <= 0) return;
            var key = (track.Id, track.DurationMs);
            if (_qqChorusReferences.TryGetValue(key, out var cached))
            {
                ShowChorus(track, cached, "同录音参考");
                return;
            }

            // No audio, URL or playback state is changed by this metadata lookup.
            await Task.Delay(350, ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var token = timeout.Token;
            var results = await _api.SearchSongsAsync($"{track.Name} {track.PrimaryArtistName}".Trim(), 12, token);
            token.ThrowIfCancellationRequested();
            var match = RecordingMatcher.Rank(track, results)
                .FirstOrDefault(t => t.Id > 0 && Math.Abs(t.DurationMs - track.DurationMs) <= 1500);
            if (match == null) return;
            var reference = await _api.GetSongChorusAsync(match.Id, token);
            if (token.IsCancellationRequested || reference == null ||
                !ChorusLocator.InRange(reference.Value.StartMs, track.DurationMs)) return;
            if (_qqChorusReferences.Count >= 128) _qqChorusReferences.Clear();
            _qqChorusReferences[key] = reference.Value.StartMs;
            ShowChorus(track, reference.Value.StartMs, "同录音参考");
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* A failed reference query can still use local lyrics. */ }
        finally
        {
            if (_chorusCts == owner) _chorusCts = null;
            if (!ct.IsCancellationRequested && _lastUiTrack == identity)
            {
                _waitingForReference = false;
                if (_currentChorusTrack == null && _estimatedChorus is long estimated)
                    ShowChorus(track, estimated, "歌词估算");
            }
        }
    }

    private void ShowChorus(TrackItem track, long startMs, string source)
    {
        if (_lastUiTrack != (track.Source, track.Id)) return;
        long durationMs = track.DurationMs > 0 ? track.DurationMs : (long)_player.Duration.TotalMilliseconds;
        if (!ChorusLocator.InRange(startMs, durationMs)) return;
        _currentChorusTrack = (track.Source, track.Id);
        _currentChorusStartMs = startMs;
        _currentChorusRatio = (double)startMs / durationMs;
        string tip = $"副歌 {FormatTime(TimeSpan.FromMilliseconds(startMs))} · {source}（点击跳转）";
        MiniChorusMarker.ToolTip = BigChorusMarker.ToolTip = tip;
        MiniChorusMarker.Visibility = BigChorusMarker.Visibility = Visibility.Visible;
        UpdateChorusMarkerPositions();
    }

    private void UpdateChorusMarkerPositions()
    {
        if (_currentChorusRatio < 0)
            return;
        if (MiniProgressTrack != null && MiniChorusTranslate != null && MiniProgressTrack.ActualWidth > 0)
            MiniChorusTranslate.X = Math.Clamp(MiniProgressTrack.ActualWidth * _currentChorusRatio - MiniChorusMarker.Width / 2,
                0, Math.Max(0, MiniProgressTrack.ActualWidth - MiniChorusMarker.Width));
        if (BigProgressTrack != null && BigChorusTranslate != null && BigProgressTrack.ActualWidth > 0)
            BigChorusTranslate.X = Math.Clamp(BigProgressTrack.ActualWidth * _currentChorusRatio - 4.5, 0, Math.Max(0, BigProgressTrack.ActualWidth - 9.0));
    }

    private void ChorusMarker_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_currentChorusStartMs <= 0 || (_pendingResumeTrack ?? _player.CurrentTrack) is not TrackItem track ||
            _currentChorusTrack != (track.Source, track.Id))
            return;
        e.Handled = true;
        var target = TimeSpan.FromMilliseconds(_currentChorusStartMs);
        if (_pendingResumeTrack != null)
            ApplyProgressRatio(_currentChorusRatio, seekNow: true);
        else
        {
            _currentProgressRatio = _currentChorusRatio;
            UpdateProgressBarVisuals(_currentProgressRatio, animate: true);
            SeekCurrentTrack(target);
            _smtc?.UpdateTimeline(target, _player.Duration);
        }
        ShowToast($"已跳转至副歌 {FormatTime(target)}");
    }

    private void ProgressTrack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateProgressBarVisuals(_currentProgressRatio);
        UpdateChorusMarkerPositions();
    }

    private void UpdateActiveLyric(TimeSpan pos, bool seeking = false)
    {
        if (PlaybackVisualsSuspended || _lyrics.Count == 0)
            return;

        _wordClock.Sync((pos - _lyricOffset).TotalMilliseconds, CanFollowLyrics);
        int newIndex = FindActiveLyric(pos);
        // Seeking inside a rest can change the ink without moving the row.
        // Timed glyphs already gate themselves on their individual timestamps.
        if (newIndex >= 0 && _lyrics[newIndex] is { Words.Count: 0 } row)
        {
            var onset = WholeLineOnset(row);
            row.FadeInMs = newIndex + 1 < _lyrics.Count
                ? Math.Clamp((LyricCueTime(newIndex + 1) - onset).TotalMilliseconds * .42, 1, 260) : 260;
            row.WaitForStart(pos < onset);
        }
        ScheduleLyricCheck(pos, newIndex);
        bool fromBrowse = seeking && _browsingLyrics;
        if (fromBrowse) EndLyricBrowse(recenter: false);
        if (newIndex == _activeLyricIndex && !fromBrowse) return;

        int previous = _activeLyricIndex;
        _activeLyricIndex = newIndex;
        if (_hdrAttached && newIndex != previous) _hdrRenderer?.ReleaseOutgoing();
        RefreshLyricDepth(fromBrowse || seeking ? null : previous);

        PrepareNextLyric(newIndex);
        if (_isLyricsViewOpen && !_browsingLyrics)
        {
            ScrollLyricToCenter(Math.Max(0, newIndex), seeking: seeking);
        }
    }

    private void PrepareNextLyric(int index)
    {
        // Keep text shaping and brush creation off the next transition frame.
        int next = index + 1;
        if (next < _lyrics.Count && _lyrics[next].Words.Count > 0 && !_settings.UltraLowMemoryMode)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
            {
                if (_isLyricsViewOpen && !PlaybackVisualsSuspended && !_isCoverFocusMode &&
                    _activeLyricIndex == index && next < _lyrics.Count &&
                    LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(next) is FrameworkElement row)
                {
                    if (FindDescendant<KaraokeText>(row) is not { } text) return;
                    text.Prepare();
                    if (_hdrRenderer != null && !_browsingLyrics && _wordClock.Next?.Layout == text.HighlightLayout)
                    {
                        try { _hdrRenderer.PrepareNext(_wordClock.Next, text); }
                        catch (Exception error) { DiagnosticLogger.Warn("HDR", $"Skipping next mask: {error.GetType().Name}"); }
                    }
                }
            });
        }
    }

    private void ScrollLyricToCenter(int index, bool entering = false, bool seeking = false)
    {
        if ((uint)index >= (uint)_lyrics.Count || !_isLyricsViewOpen || _isCoverFocusMode) return;
        if (PlaybackVisualsSuspended || !LyricsScrollViewer.IsVisible || !_lyricsBound || index >= LyricsItemsControl.Items.Count) return;
        CancelWheelScroll(LyricsScrollViewer);
        double nextCueMs = LyricFocusSpanMs(index);
        int maxDuration = (int)Math.Clamp(nextCueMs * 0.74, 150, 620);
        if (_initialLyricPlacement)
        {
            _initialLyricPlacement = false;
            if (_lyricFollow.PlaceInitial(LyricsItemsControl, LyricsScrollViewer, _lyricRows, index,
                entering, EffectiveAnimationFps)) return;
        }
        seeking |= _lyricFollow.IsSeekingAnotherRow(index);
        if (seeking &&
            _lyricFollow.Seek(LyricsItemsControl, LyricsScrollViewer, _lyricRows, _seekTrail,
                index, maxDuration, EffectiveAnimationFps)) return;

        if (LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement { ActualHeight: > 0 })
        {
            // A seek may land far outside the realized viewport. Let the panel measure the target before centering.
            if (!LyricsScrollViewer.IsLoaded) return;
            InterruptLyricFollow();
            _lyricRows.BringIndexIntoViewPublic(index);
            // A recycled container can already report the preceding line's
            // nonzero height. Resolve the new wrap, margins and pixel offset
            // before computing the jump. Normal adjacent cues never force layout.
            LyricsScrollViewer.UpdateLayout();
            if (LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement { ActualHeight: > 0 })
            {
                // Only retry once after layout. A collapsed view or an empty cue cannot start a dispatcher loop.
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (!_browsingLyrics && _activeLyricIndex == index &&
                        LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement { ActualHeight: > 0 })
                        ScrollLyricToCenter(index, seeking: seeking);
                }));
                return;
            }
        }
        _lyricFollow.Follow(LyricsItemsControl, LyricsScrollViewer, index, maxDuration, EffectiveAnimationFps,
            seeking ? 0 : nextCueMs);
    }

    private double InterruptLyricFollow()
    {
        return _lyricFollow.Interrupt(LyricsScrollViewer);
    }

    private void LyricsViewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        AlignLyricFeathers();
        LyricsItemsControl.SetViewport(e.NewSize.Height);
        QueueLyricAlignment();
    }

    private void LyricsScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        InterruptLyricFollow();
        BeginLyricBrowse();
    }

    private void LyricLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        if (sender is FrameworkElement fe && fe.Tag is LyricLine line)
        {
            SeekCurrentTrack(LyricAudioTime(line));
        }
    }

    #endregion

    #region Immersive Lyrics View & Ambient Animations

    private int _lyricsTransitionGeneration;
    private BitmapCache? _lyricsShellCache;

    private static DoubleAnimationUsingKeyFrames LyricsEntryMotion(double from, double to, int ms, KeySpline curve)
    {
        var motion = new DoubleAnimationUsingKeyFrames();
        motion.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, TimeSpan.Zero));
        motion.KeyFrames.Add(new SplineDoubleKeyFrame(to, TimeSpan.FromMilliseconds(ms), curve));
        return motion;
    }

    private void AnimateLyricsLayer(int generation, Action completed)
    {
        // 中途反向时接续当前合成值，避免从全亮或全透明重新开始。
        bool opening = _isLyricsViewOpen;
        bool hidden = ImmersiveLyricsLayer.Visibility != Visibility.Visible;
        double opacity = hidden ? 0 : ImmersiveLyricsLayer.Opacity;
        double y = hidden ? 36 : LyricsLayerTranslate.Y;
        double targetOpacity = opening ? 1 : 0;
        double targetY = opening ? 0 : 48;

        // Cache the cover independently. A full-layer cache is rebuilt as the lyric highlight changes.
        // Only cache the home layer while both pages are visible. This is a live
        // WPF cache, so progress, glass and hover updates still invalidate it.
        if (MainShellGrid.CacheMode == null && (RenderCapability.Tier >> 16) >= 2 &&
            RenderOptions.ProcessRenderMode != RenderMode.SoftwareOnly && !PlaybackVisualsSuspended)
        {
            _lyricsShellCache = new BitmapCache { SnapsToDevicePixels = true, EnableClearType = !_lowDpiText };
            MainShellGrid.CacheMode = _lyricsShellCache;
        }

        ImmersiveLyricsLayer.Opacity = opacity;
        LyricsLayerTranslate.Y = y;
        ImmersiveLyricsLayer.Visibility = Visibility.Visible;
        // Reversals continue the visible page. A late lyric binding also uses placement only.
        if (opening && _initialLyricPlacement && !_browsingLyrics)
            ScrollLyricToCenter(Math.Max(0, _activeLyricIndex), entering: hidden);

        DoubleAnimationBase fade, slide;
        if (opening && hidden)
        {
            // A warm page can paint immediately. Give the cover and background a
            // gentle start instead of spending most of the lift in the first 60 ms.
            fade = LyricsEntryMotion(opacity, targetOpacity, 340, new KeySpline(0.25, 0.25, 0.25, 1));
            slide = LyricsEntryMotion(y, targetY, 360, new KeySpline(0.25, 0.08, 0.24, 1));
        }
        else
        {
            // 反向时从屏幕当前位置接续。退场先结束淡出，避免最后一帧歌词残影。
            fade = new DoubleAnimation(opacity, targetOpacity, TimeSpan.FromMilliseconds(opening ? 240 : 190))
            {
                EasingFunction = opening ? SharedEaseOutCubic : SharedEaseInOutSine
            };
            slide = new DoubleAnimation(y, targetY, TimeSpan.FromMilliseconds(opening ? 260 : 220))
            {
                EasingFunction = opening ? SharedEaseOutExpo : SharedEaseInOutSine
            };
        }
        int fps = EffectiveAnimationFps;
        Timeline.SetDesiredFrameRate(fade, fps);
        Timeline.SetDesiredFrameRate(slide, fps);
        slide.Completed += (_, _) =>
        {
            if (generation != _lyricsTransitionGeneration || opening != _isLyricsViewOpen) return;

            // 固定最终值后再移除动画时钟。隐藏后才允许拆缓存、替换封面和解绑歌词。
            ImmersiveLyricsLayer.Opacity = targetOpacity;
            LyricsLayerTranslate.Y = targetY;
            if (!opening) ImmersiveLyricsLayer.Visibility = Visibility.Collapsed;
            ImmersiveLyricsLayer.BeginAnimation(OpacityProperty, null);
            LyricsLayerTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            // A reversal hands the cache to the new animation. Only its final
            // completion can release it, and only if we still own the cache.
            if (_lyricsShellCache != null && MainShellGrid.CacheMode == _lyricsShellCache)
                MainShellGrid.CacheMode = null;
            _lyricsShellCache = null;
            completed();
        };
        ImmersiveLyricsLayer.BeginAnimation(OpacityProperty, fade);
        LyricsLayerTranslate.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    // Paint the storyboard's exact first pose even before WPF ticks. Creating
    // ten clocks only to pause them on this frame competes with page layout.
    // SyncAmbientClock starts them when the opening completes and playback needs them.
    private void PrepareLyricsAmbientPose()
    {
        if (!_settings.EnableAmbientMotion || _settings.UltraLowMemoryMode ||
            _hiddenAmbientTime != null || _ambientClock != null ||
            Resources["AmbientGlowStoryboard"] is not Storyboard clock) return;
        foreach (var path in clock.Children.OfType<DoubleAnimation>())
        {
            if (path.From is not double from || path.BeginTime != TimeSpan.Zero ||
                FindName(Storyboard.GetTargetName(path)) is not TranslateTransform offset) continue;
            if (Storyboard.GetTargetProperty(path).Path == nameof(TranslateTransform.X)) offset.X = from;
            else if (Storyboard.GetTargetProperty(path).Path == nameof(TranslateTransform.Y)) offset.Y = from;
        }
    }

    private void OpenLyricsView_Click(object sender, RoutedEventArgs e)
    {
        if (_isLyricsViewOpen) return;
        if (_isQueueOpen) SetQueueOpen(false);
        ClosePlayerFlyouts();
        EndBatchForNavigation();
        _isLyricsViewOpen = true;
        if (IsDesktopLyricsEnabled) CheckDesktopVisibility();
        EnsureHdrScene();
        // Restoring MaxHeight on a partly warmed list forces a complete
        // queue layout inside the synchronous first lyric placement.
        // Keep its current viewport until the shell returns or the user
        // actually opens the queue. Background cleanup still releases it.
        _queueWarmup?.Stop();
        _queueFillTimer?.Stop();
        SetFlowPaused(true);
        int animGen = ++_lyricsTransitionGeneration;
        if (BigCoverImage.Source == null)
            _ = UpgradeLyricsCoverAsync();
        else if (!string.IsNullOrEmpty(_lyricsCoverUrl))
        {
            // The current artwork can paint immediately. Start the optional
            // HD lookup (including URI and regex work) behind the first render.
            int artwork = _artworkGeneration;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (animGen == _lyricsTransitionGeneration && artwork == _artworkGeneration &&
                    _isLyricsViewOpen && !_isReallyExiting) _ = UpgradeLyricsCoverAsync();
            });
        }
        UpdateNavIndicators();

        // 先完成歌词绑定与状态同步，避免在进场动画期间触发布局与重绘
        if (!_lyricsBound)
            BindLyricsToVisualTree();
        var position = LyricPlaybackPosition;
        // During the fade-out playback may have jumped away from the visible cue.
        // Preserve the moving tail only if the same row or the next one still applies.
        _initialLyricPlacement |= ImmersiveLyricsLayer.Visibility != Visibility.Visible ||
            !_lyricFollow.CanContinueAt(LyricsItemsControl, Math.Max(0, FindActiveLyric(position)));
        UpdateActiveLyric(position);

        BigCurrentTimeText.Text = CurrentTimeText.Text;
        BigProgressFill.SetRatio(_currentProgressRatio);
        BigCoverContainer.CacheMode ??= new BitmapCache { RenderAtScale = 1.25 };

        PauseAmbientMotion();
        PrepareLyricsAmbientPose();
        if (LyricsVisualizerHost != null)
            LyricsVisualizerHost.Visibility = Visibility.Collapsed;
        AnimateLyricsLayer(animGen, () =>
        {
            if (!_isInLowPowerBackground)
                MainShellGrid.Visibility = InactiveShellVisibility;

            UpdateChorusMarkerPositions();
            if (!_browsingLyrics && _activeLyricIndex >= 0)
                ScrollLyricToCenter(_activeLyricIndex);

            if (LyricsVisualizerHost != null)
                LyricsVisualizerHost.Visibility = _settings.EnableLyricsVisualizer ? Visibility.Visible : Visibility.Collapsed;

            if (PlaybackVisualsSuspended) DetachAmbientClock();
            ResumeAmbientMotion();
            StartCoverRhythm();
        });

        QueueLyricAlignment();
        SetImmersiveIdleState(false);
        SetImmersiveCursorHidden(false);
        _idleHideTimer.Stop();
        _idleHideTimer.Start();
    }

    private bool _isCoverFocusMode;

    private bool ShouldAutoHideImmersiveControlsNow =>
        _settings.AutoHideImmersiveControls &&
        (_isCoverFocusMode ? _settings.AutoHideOnCoverFocusPage : _settings.AutoHideOnLyricsPage);

    private void SyncImmersiveAutoHideTimer()
    {
        if (!_isLyricsViewOpen) return;
        if (!ShouldAutoHideImmersiveControlsNow)
            SetImmersiveIdleState(false);
        _idleHideTimer.Stop();
        _idleHideTimer.Start();
    }

    private void BigCover_Click(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        if (!_isLyricsViewOpen)
            return;
        if (_coverQueueOpen) SetCoverQueue(false, animate: true);
        else SetCoverFocusMode(!_isCoverFocusMode, animate: true);
        SyncImmersiveAutoHideTimer();
    }

    private int _coverFocusAnimGen;
    private long _coverFocusAnimUntilTicks;

    /// <summary>纯享封面模式：过渡期间将全屏 7 层流光背景压成 1 张 0.5x GPU 纹理、右侧歌词免重排单纹理淡入淡出，彻底消除全屏来回切换掉帧。</summary>
    private void SetCoverFocusMode(bool enabled, bool animate)
    {
        _isCoverFocusMode = enabled;
        if (enabled)
        {
            CancelLyricCue();
            _wordClock.Stop();
        }
        else if (_isLyricsViewOpen) UpdateActiveLyric(LyricPlaybackPosition);
        if (!enabled && !_browsingLyrics)
            ScrollLyricToCenter(_activeLyricIndex);
        int animGen = ++_coverFocusAnimGen;
        double targetX = enabled ? ImmersiveContentGrid.ActualWidth * 0.27 : 0.0;
        double targetScale = enabled ? 1.18 : 1.0;
        double targetCtrlY = enabled ? 32.0 : 0.0;

        ImmersiveRightLyricsColumn.IsHitTestVisible = !enabled;

        if (!animate)
        {
            _coverFocusAnimUntilTicks = 0;
            ImmersiveBackdropHost.CacheMode = null;
            ImmersiveRightLyricsColumn.CacheMode = null;
            ImmersiveControlsPanel.CacheMode = null;
            ImmersiveLeftColumnTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ImmersiveLeftColumnTranslate.X = targetX;
            BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BigCoverFocusScale.ScaleX = targetScale;
            BigCoverFocusScale.ScaleY = targetScale;
            BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            BigCoverAuraFocusScale.ScaleX = targetScale;
            BigCoverAuraFocusScale.ScaleY = targetScale;
            ImmersiveControlsTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            ImmersiveControlsTranslate.Y = targetCtrlY;
            ImmersiveRightLyricsColumn.BeginAnimation(OpacityProperty, null);
            ImmersiveRightLyricsColumn.Opacity = enabled ? 0.0 : 1.0;
            ImmersiveRightLyricsColumn.Visibility = Visibility.Visible;
            ImmersiveLyricsTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ImmersiveLyricsTranslate.X = enabled ? 28.0 : 0.0;
            return;
        }

        int fps = EffectiveAnimationFps;
        int durMs = enabled ? 420 : 400;
        var dur = TimeSpan.FromMilliseconds(durMs);

        // 过渡期间暂缓背景漂移 + 律动，并仅在此 400ms 内把背景临时压为 1 张 0.5x GPU 纹理（动画结束立即摘掉避免动态重绘抖动）
        _coverFocusAnimUntilTicks = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * ((durMs + 40) / 1000.0));
        PauseAmbientMotion();
        ImmersiveBackdropHost.CacheMode = new BitmapCache { RenderAtScale = 0.5 };
        ImmersiveControlsPanel.CacheMode = new BitmapCache { EnableClearType = !_lowDpiText };
        ImmersiveRightLyricsColumn.Visibility = Visibility.Visible;
        ImmersiveRightLyricsColumn.CacheMode = new BitmapCache();

        DoubleAnimation MakeAnim(double to, TimeSpan d, IEasingFunction ease, TimeSpan? begin = null)
        {
            var a = new DoubleAnimation(to, d) { EasingFunction = ease };
            if (begin.HasValue) a.BeginTime = begin.Value;
            Timeline.SetDesiredFrameRate(a, fps);
            return a;
        }

        var moveX = MakeAnim(targetX, dur, SharedEaseOutExpo);
        moveX.Completed += (_, _) =>
        {
            if (animGen == _coverFocusAnimGen)
            {
                ImmersiveBackdropHost.CacheMode = null;
                ImmersiveControlsPanel.CacheMode = null;
                ImmersiveRightLyricsColumn.CacheMode = null;
                ResumeAmbientMotion();
            }
        };
        ImmersiveLeftColumnTranslate.BeginAnimation(TranslateTransform.XProperty, moveX);
        BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, MakeAnim(targetScale, dur, SharedEaseOutExpo));
        BigCoverFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, MakeAnim(targetScale, dur, SharedEaseOutExpo));
        BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleXProperty, MakeAnim(targetScale, dur, SharedEaseOutExpo));
        BigCoverAuraFocusScale.BeginAnimation(ScaleTransform.ScaleYProperty, MakeAnim(targetScale, dur, SharedEaseOutExpo));
        ImmersiveControlsTranslate.BeginAnimation(TranslateTransform.YProperty, MakeAnim(targetCtrlY, dur, SharedEaseOutExpo));

        if (enabled)
        {
            var hideDur = TimeSpan.FromMilliseconds(150);
            ImmersiveRightLyricsColumn.BeginAnimation(OpacityProperty, MakeAnim(0.0, hideDur, SharedEaseOutCubic));
            ImmersiveLyricsTranslate.BeginAnimation(TranslateTransform.XProperty, MakeAnim(24.0, hideDur, SharedEaseOutCubic));
        }
        else
        {
            var showDur = TimeSpan.FromMilliseconds(260);
            var delay = TimeSpan.FromMilliseconds(80);
            var showFade = new DoubleAnimation(0.0, 1.0, showDur) { EasingFunction = SharedEaseOutExpo, BeginTime = delay };
            Timeline.SetDesiredFrameRate(showFade, fps);
            ImmersiveRightLyricsColumn.BeginAnimation(OpacityProperty, showFade);
            var showSlide = new DoubleAnimation(24.0, 0.0, showDur) { EasingFunction = SharedEaseOutExpo, BeginTime = delay };
            Timeline.SetDesiredFrameRate(showSlide, fps);
            ImmersiveLyricsTranslate.BeginAnimation(TranslateTransform.XProperty, showSlide);
        }
    }

    private void CloseLyricsView_Click(object sender, RoutedEventArgs e)
    {
        if (!_isLyricsViewOpen) return;
        int animGen = ++_lyricsTransitionGeneration;
        ClosePlayerFlyouts();
        _isLyricsViewOpen = false;
        if (IsDesktopLyricsEnabled) CheckDesktopVisibility();
        UpdateHdrCompareButton();
        SetFlowPaused(false);
        UpdateFlowMotion();
        SweepPopup.IsOpen = false;
        LyricTimingPopup.IsOpen = false;
        LyricsMatchPopup.IsOpen = false;
        CancelLyricCue();
        EndBatchForNavigation();
        _wordClock.Stop();
        bool leavingBrowse = _browsingLyrics;
        _initialLyricPlacement |= leavingBrowse || _isCoverFocusMode;
        EndLyricBrowse(recenter: false);
        if (leavingBrowse) RefreshLyricDepth();
        SetCoverQueue(false, animate: false);
        CurrentTimeText.Text = BigCurrentTimeText.Text;
        MiniProgressFill?.SetRatio(_currentProgressRatio);
        // Keep the lyrics opaque until the shell can be laid out at its windowed size.
        ExitLyricsFullscreen();
        if (animGen != _lyricsTransitionGeneration) return;
        if (!_isInLowPowerBackground)
            MainShellGrid.Visibility = Visibility.Visible;
        ScheduleQueueWarmup();
        if (_isCoverFocusMode)
            SetCoverFocusMode(false, animate: false);
        UpdateNavIndicators();
        // Let the in-flight tail settle. Interrupt() would queue a scroll to
        // an intermediate offset. Clear it only once the fade is complete.
        _rhythmTimer?.Stop();
        _lastRhythmFrame = null;
        _idleHideTimer.Stop();
        SetImmersiveIdleState(false);
        SetImmersiveCursorHidden(false);

        // Keep the exact last frame through the exit transition. Only detach the clock once hidden.
        PauseAmbientMotion();
        AnimateLyricsLayer(animGen, () =>
        {
            StopCoverRhythm();
            _ambientClock?.Remove(this);
            _ambientClock = null;
            if (_hiddenAmbientTime != null) HoldAmbientOffsets(false);
            _hiddenAmbientTime = null;
            BigCoverContainer.CacheMode = null;
            BigCoverPrevImage.Source = null;
            BigCoverImage.Source = MiniCoverImage.Source;
            FinishLyricsExit(leavingBrowse);
            QueueViewWarmup();
        });
    }

    private void AnimateAmbientPalette(AmbientPalette p)
    {
        _lastCoverPalette = p;
        ApplyPaletteToVisuals(p, trackChange: true);
    }

    private readonly Dictionary<GradientStop,Color> _gradientTargets = [];

    private void AnimateGradient(GradientStop stop, Color to, TimeSpan duration)
    {
        if (_gradientTargets.TryGetValue(stop, out var previous) && previous == to) return;
        _gradientTargets[stop] = to;
        stop.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(to, duration));
    }

    private void ApplyPaletteToVisuals(AmbientPalette cover, bool trackChange = false)
    {
        var dur = TimeSpan.FromMilliseconds(trackChange ? Look.Transition : 120);
        var light = IsCurrentThemeLight;
        var accent = ReadableAccent(Look.Accent, light);
        Color baseTone = light ? Colors.White : Look.Graphite ? Color.FromRgb(28, 28, 30) : Colors.Black;
        bool colored = Look.Background is "Diffuse" or "Flow" or "Artwork";
        double depth = colored ? Look.Strength / 100.0 : 0;
        var first = Saturate(cover.Primary, Look.Saturation);
        var last = Saturate(Look.Background == "Diffuse" ? cover.Primary : cover.Secondary, Look.Saturation);
        void Stop(GradientStop stop, Color to) => AnimateGradient(stop, to, dur);
        Stop(ShellAmbientStart, Mix(baseTone, first, depth * (light ? .29 : .44)));
        Stop(ShellAmbientMid, Mix(baseTone, last, depth * (light ? .05 : .20)));
        Stop(ShellAmbientEnd, Mix(baseTone, last, depth * (light ? .24 : .11)));
        Stop(AmbientBlobsLayer.Lights[0].Tint, WithAlpha(cover.Primary, 205));
        Stop(AmbientBlobsLayer.Lights[1].Tint, WithAlpha(cover.Secondary, 185));
        Stop(AmbientBlobsLayer.Lights[2].Tint, WithAlpha(cover.Accent, 170));
        Stop(AmbientBlobsLayer.Lights[3].Tint, Color.FromArgb(155, cover.Accent.R, cover.Primary.G, cover.Secondary.B));
        Stop(BigCoverAuraColor1, WithAlpha(cover.Primary, 215));
        Stop(BigCoverAuraColor2, WithAlpha(cover.Accent, 115));
        var banner = light ? Color.FromRgb(245,245,247) : Look.Graphite ? Color.FromRgb(36,36,39) : Color.FromRgb(20,20,23);
        ApplyDailyBannerPalette(banner, Mix(banner, first, depth * .07), Mix(banner, last, depth * .12),
            WithAlpha(accent, light ? 23 : 40), WithAlpha(light ? Colors.Black : Colors.White, 19),
            WithAlpha(light ? Colors.Black : Colors.White, 5));
        var textKey = (light, Look.Graphite, accent);
        if (_textKey != textKey)
        {
            _textKey = textKey;
            ApplyShellTextContrast(light, accent);
        }
        ApplyLyricPalette(trackChange);
        var material = (light, Look.Graphite, Look.Glass, Look.Transparency, Look.Blur, Look.Rim, Look.Tint,
            Look.Tint == "Cover" ? cover.Primary : Look.Tint == "Accent" ? accent : Colors.Transparent);
        if (_glassKey != material)
        {
            _glassKey = material;
            ApplyGlassMaterialStyling();
        }
        UpdateBackgroundLayer();
    }

    private void ApplyDailyBannerPalette(Color bg1, Color bg2, Color bg3, Color orb1, Color wm1, Color wm2)
    {
        var dur = TimeSpan.FromMilliseconds(160);
        AnimateGradient(DailyBannerBg1, bg1, dur);
        AnimateGradient(DailyBannerBg2, bg2, dur);
        AnimateGradient(DailyBannerBg3, bg3, dur);
        AnimateGradient(DailyBannerOrb1, orb1, dur);
        AnimateGradient(DailyBannerWatermark1, wm1, dur);
        AnimateGradient(DailyBannerWatermark2, wm2, dur);
    }

    private void ApplyShellTextContrast(bool isLight, Color accent, bool isPureNeutral = true)
    {
        var res = new ResourceDictionary();
        res["ThemeAccentInk"] = Luma(accent) > .22 ? Brushes.Black : Brushes.White;
        res["ThemeAccentBrush"] = FreezeBrush(accent);
        res["ThemeAccentSoftBrush"] = FreezeBrush(Color.FromArgb(isLight ? (byte)20 : (byte)36, accent.R, accent.G, accent.B));
        res["ThemePlayingFill"] = FreezeBrush(Color.FromArgb(0x26, accent.R, accent.G, accent.B));
        res["ThemePlayingEdge"] = FreezeBrush(Color.FromArgb(0x4C, accent.R, accent.G, accent.B));
        res["ThemeCardHoverEdge"] = FreezeBrush(Color.FromArgb(0x66, accent.R, accent.G, accent.B));

        if (isLight)
        {
            res["ThemeSettingsBgBrush"] = FreezeBrush(isPureNeutral ? Color.FromArgb(252, 255, 255, 255) : Color.FromArgb(252, 250, 249, 246));
            res["ThemeSettingsCardBrush"] = FreezeBrush(isPureNeutral ? Color.FromRgb(245, 245, 247) : Color.FromRgb(242, 240, 235));
            res["ThemeTextPrimary"] = FreezeBrush(isPureNeutral ? Color.FromRgb(13, 13, 15) : Color.FromRgb(28, 27, 25));
            res["ThemeTextSecondary"] = FreezeBrush(isPureNeutral ? Color.FromRgb(115, 115, 120) : Color.FromRgb(120, 117, 112));
            res["ThemeIconFill"] = FreezeBrush(isPureNeutral ? Color.FromRgb(24, 24, 27) : Color.FromRgb(38, 36, 33));
            res["ThemeSurfaceBrush"] = FreezeBrush(Color.FromArgb(13, 0, 0, 0));
            res["ThemeBorderBrush"] = FreezeBrush(Color.FromArgb(18, 0, 0, 0));
            res["ThemeHoverBrush"] = FreezeBrush(Color.FromArgb(14, 0, 0, 0));
            res["ThemeTrackBgBrush"] = FreezeBrush(Color.FromArgb(28, 0, 0, 0));
            res["ThemeTrackFillBrush"] = FreezeBrush(accent);
            res["ThemeScrollTrackBrush"] = FreezeBrush(Color.FromArgb(10, 0, 0, 0));
            res["ThemeScrollThumbBrush"] = FreezeBrush(Color.FromArgb(64, 0, 0, 0));
            res["ThemeScrollThumbHoverBrush"] = FreezeBrush(Color.FromArgb(120, 0, 0, 0));
        }
        else
        {
            bool isOled = !Look.Graphite;
            res["ThemeSettingsBgBrush"] = FreezeBrush(isOled ? Color.FromArgb(252, 14, 14, 16) : Color.FromArgb(250, 28, 28, 30));
            res["ThemeSettingsCardBrush"] = FreezeBrush(isOled ? Color.FromRgb(22, 22, 25) : Color.FromRgb(38, 38, 41));
            res["ThemeTextPrimary"] = FreezeBrush(Color.FromRgb(255, 255, 255));
            res["ThemeTextSecondary"] = FreezeBrush(Color.FromRgb(152, 152, 157));
            res["ThemeIconFill"] = FreezeBrush(Color.FromRgb(235, 235, 240));
            res["ThemeSurfaceBrush"] = FreezeBrush(Color.FromArgb(18, 255, 255, 255));
            res["ThemeBorderBrush"] = FreezeBrush(Color.FromArgb(22, 255, 255, 255));
            res["ThemeHoverBrush"] = FreezeBrush(Color.FromArgb(20, 255, 255, 255));
            res["ThemeTrackBgBrush"] = FreezeBrush(Color.FromArgb(38, 255, 255, 255));
            res["ThemeTrackFillBrush"] = FreezeBrush(accent);
            res["ThemeScrollTrackBrush"] = FreezeBrush(Color.FromArgb(14, 255, 255, 255));
            res["ThemeScrollThumbBrush"] = FreezeBrush(Color.FromArgb(72, 255, 255, 255));
            res["ThemeScrollThumbHoverBrush"] = FreezeBrush(Color.FromArgb(140, 255, 255, 255));
        }

        var primary = (Brush)res["ThemeTextPrimary"];
        var secondary = (Brush)res["ThemeTextSecondary"];
        res["TextPrimaryBrush"] = primary;
        res["TextSecondaryBrush"] = secondary;
        ReplacePalette(Application.Current.Resources, "ThemeAccentBrush", res);
        Foreground = primary;
        UpdateThemeCardHighlights();
        UpdateFadePresetVisuals();
        UpdateGlassIntensityVisuals();
        UpdateFpsPresetVisuals();
    }

    #endregion

    #region Transport, Sliders & Window Controls

    private bool IsPreparingTrack => _startingTrackCts is { IsCancellationRequested: false } start &&
        ReferenceEquals(start, _playTrackCts);
    private bool TransportWantsPlay => IsPreparingTrack ? _player.PlayWhenReady : _player.IsPlaying;

    private void RefreshTransportButtons()
    {
        bool preparing = IsPreparingTrack || _player.IsWaitingForSeek;
        bool pause = TransportWantsPlay;
        _taskbarPreview.SetPlaying(pause);
        if (IsDesktopLyricsEnabled && _settings.DesktopLyrics.PauseHideSeconds > 0)
            CheckDesktopVisibility();
        _desktopLyricsWindow?.SetPlayState(pause);
        if (_desktopLyricsWindow?.IsVisible == true)
            UpdateDesktopLyricPosition(LyricPlaybackPosition, discontinuity: _seekingTrack);
        if (Application.Current.Resources[pause ? "IconPauseGeometry" : "IconPlayGeometry"] is Geometry icon)
        {
            PlayPauseIcon.Data = BigPlayPauseIcon.Data = icon;
            PlayPauseIcon.Margin = pause ? default : new Thickness(1.5, 0, 0, 0);
            BigPlayPauseIcon.Margin = pause ? default : new Thickness(2, 0, 0, 0);
        }
        PlayBufferRing.Visibility = BigPlayBufferRing.Visibility = preparing ? Visibility.Visible : Visibility.Collapsed;
        PlayGlyph.Width = PlayGlyph.Height = preparing ? 11 : 17;
        BigPlayGlyph.Width = BigPlayGlyph.Height = preparing ? 15 : 24;
        PlayPauseBtn.ToolTip = BigPlayPauseBtn.ToolTip = preparing
            ? (pause ? "正在缓冲，点击暂停" : "已暂停，点击继续播放")
            : "播放 / 暂停";
    }

    private void PlayPauseBtn_Click(object sender, RoutedEventArgs e)
    {
        ++_transportRevision;
        if (CancelAutomaticAdvance()) return;
        if (!TransportWantsPlay && _player.CurrentTrack is { } resumed) StartFreeListenCheck(resumed);
        if (IsPreparingTrack)
        {
            _player.TogglePreparingPlayback(_startingTrackCts!.Token);
            RefreshTransportButtons();
            return;
        }
        if (_pendingResumeTrack != null)
        {
            _ = PlayTrackAsync(_pendingResumeTrack, _pendingResumeSeconds);
            return;
        }
        if (_player.IsPlaying)
        {
            _reconnectCts?.Cancel();
        }
        else if (_player.IsCurrentTrackLoaded && _playTrackCts?.IsCancellationRequested == true)
        {
            // A resumed native stream starts a fresh lifetime for later reconnects;
            // any download prepared before Pause keeps its canceled old token.
            ReplaceTrackLifetime();
        }
        _player.TogglePlayPause();
    }

    private async void NextBtn_Click(object sender, RoutedEventArgs e)
    {
        var next = _player.GetNextTrack(manual: true);
        if (next != null) await PlayTrackAsync(next);
    }

    private async void PrevBtn_Click(object sender, RoutedEventArgs e)
    {
        var prev = _player.GetPreviousTrack();
        if (prev != null) await PlayTrackAsync(prev);
    }

    private void UpdatePlayModeVisual()
    {
        var (iconKey, tip) = _player.Mode switch
        {
            PlayMode.SingleLoop => ("IconRepeatOneGeometry", "单曲循环"),
            PlayMode.Shuffle => ("IconShuffleGeometry", "随机播放"),
            PlayMode.Heartbeat => ("IconHeartbeatGeometry", "心动模式"),
            _ => ("IconRepeatGeometry", "顺序播放")
        };
        if (Application.Current.Resources[iconKey] is Geometry geom)
        {
            PlayModeIcon.Data = geom;
            BigPlayModeIcon.Data = geom;
            if (_player.Mode == PlayMode.Heartbeat)
            {
                PlayModeIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ThemeAccentBrush");
                BigPlayModeIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "LyricAccent");
            }
            else
            {
                PlayModeIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "ThemeIconFill");
                BigPlayModeIcon.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "LyricInk");
            }
        }
        PlayModeBtn.ToolTip = tip;
        BigPlayModeBtn.ToolTip = tip;
    }

    private void PlayModeBtn_Click(object sender, RoutedEventArgs e)
    {
        var mode = _player.CyclePlayMode();
        UpdatePlayModeVisual();
        _settings.LastPlayMode = (int)mode;
        AppSettingsService.SaveAsync(_settings);

        if (mode == PlayMode.Heartbeat)
        {
            _ = ActivateHeartbeatModeAsync();
            return;
        }

        _isHeartbeatQueueActive = false;
        string tip = mode switch
        {
            PlayMode.SingleLoop => "单曲循环",
            PlayMode.Shuffle => "随机播放",
            _ => "顺序播放"
        };
        ShowToast($"已切换：{tip}");
    }

    /// <summary>
    /// 激活网易云官方「心动模式」：以当前歌曲（或红心首曲）与“我喜欢的音乐”歌单为种子，
    /// 拉取官方智能推荐队列并无缝拼接在当前歌曲之后（不中断正在播放的音乐）。
    /// </summary>
    internal static async Task<(long Playlist, long Seed, List<TrackItem> Songs, string? Error)> RequestHeartbeatAsync(
        NeteaseApiClient api, TrackItem? current, Func<bool> active, CancellationToken ct)
    {
        long account = api.CurrentUser.UserId, revision = api.SessionRevision;
        if (account <= 0) return (0, 0, [], "请先登录网易云，已保留当前队列");
        void EnsureCurrent()
        {
            ct.ThrowIfCancellationRequested();
            if (!active() || account != api.CurrentUser.UserId || revision != api.SessionRevision)
                throw new OperationCanceledException(ct);
        }

        EnsureCurrent();
        var lists = await api.GetUserPlaylistsAsync(account, ct);
        EnsureCurrent();
        long playlist = HeartbeatListId(lists);
        if (playlist <= 0) return (0, 0, [], "未找到网易云红心歌单，已保留当前队列");
        long seed = current is { Source: MusicSource.Netease, Id: > 0, CloudSongId: 0 }
            ? current.Id : (await api.GetLikedSongIdsAsync(account, ct))?.FirstOrDefault(id => id > 0) ?? -1;
        EnsureCurrent();
        if (seed < 0) return (0, 0, [], "读取网易云喜欢列表失败，已保留当前队列");
        if (seed == 0) return (0, 0, [], "请先在网易云喜欢一首歌，已保留当前队列");
        var tracks = await api.GetHeartbeatListAsync(seed, playlist, ct: ct);
        EnsureCurrent();
        return (playlist, seed, tracks, null);
    }

    private async Task ActivateHeartbeatModeAsync()
    {
        if (!_api.CurrentUser.IsLoggedIn)
        {
            ShowToast("已切换：心动模式（登录网易云音乐即可同步官方心动推荐）");
            return;
        }

        long revision = _api.SessionRevision, account = _api.CurrentUser.UserId;
        int generation = _queueResetGeneration, request = ++_heartbeatRequest;
        var current = _player.CurrentTrack;
        bool Active() => request == _heartbeatRequest && generation == _queueResetGeneration &&
            _player.Mode == PlayMode.Heartbeat && !_isReallyExiting && _api.CurrentUser.UserId == account &&
            _api.SessionRevision == revision && ReferenceEquals(current, _player.CurrentTrack);
        _isHeartbeatQueueActive = false;
        ShowToast("正在获取网易云心动推荐…");
        long likedPlaylistId, seedSongId;
        List<TrackItem> tracks;
        try
        {
            var response = await RequestHeartbeatAsync(_api, current, Active, _updateLifetime.Token);
            if (!Active()) return;
            if (response.Error != null) { ShowToast(response.Error); return; }
            likedPlaylistId = response.Playlist;
            seedSongId = response.Seed;
            tracks = response.Songs;
        }
        catch (Exception) { if (Active()) ShowToast("暂时无法加载心动推荐，已保留当前队列"); return; }
        _heartbeatAccount = account;
        _heartbeatRevision = revision;
        if (tracks.Count == 0)
        {
            ShowToast("已切换：心动模式（暂未获取到更多心动推荐）");
            return;
        }

        foreach (var t in tracks)
            t.IsLiked = _likedSongIds.Contains(t.Id);

        if (current != null)
        {
            // 保留当前正在播放的曲目在首位不断流，将心动推荐队列无缝排在其后
            var merged = new List<TrackItem>(tracks.Count + 1) { current };
            foreach (var t in tracks)
            {
                if (!AudioPlayerService.SameSong(t, current))
                    merged.Add(t);
            }
            ReplacePlaybackQueue(merged, current, "心动模式 · 网易云智能推荐", heartbeat: true);
            _heartbeatPlaylistId = likedPlaylistId;
            _heartbeatLastSeedSongId = seedSongId;
            if (_isQueueOpen) RefreshQueueList();
            SaveLastQueueIfChanged(force: true);
            ShowToast($"心动模式 · 已同步 {merged.Count} 首心动推荐");
        }
        else
        {
            ReplacePlaybackQueue(tracks, tracks[0], "心动模式 · 网易云智能推荐", heartbeat: true);
            _heartbeatPlaylistId = likedPlaylistId;
            _heartbeatLastSeedSongId = seedSongId;
            if (_isQueueOpen) RefreshQueueList();
            await PlayTrackAsync(tracks[0]);
            ShowToast($"心动模式 · 已同步 {tracks.Count} 首心动推荐");
        }
    }

    /// <summary>
    /// 心动模式自动续杯：切歌时若剩余待播 < 15 首且未在请求中，后台以当前曲目（或随机红心曲）为种子、
    /// 上次种子为 sid 再次拉取官方心动列表，按 SongId 去重后无缝追加到队尾，突破单次上限。
    /// </summary>
    private async Task FetchMoreHeartbeatTracksIfNeededAsync(TrackItem? currentTrack)
    {
        if (!_isHeartbeatQueueActive || _player.Mode != PlayMode.Heartbeat || _isFetchingHeartbeatBatch)
            return;
        int request = _heartbeatRequest, generation = _queueResetGeneration;
        if (_heartbeatPlaylistId <= 0 || !_api.CurrentUser.IsLoggedIn || _heartbeatAccount != _api.CurrentUser.UserId || _heartbeatRevision != _api.SessionRevision)
            return;
        if (_player.RemainingCount >= 15)
            return;

        _isFetchingHeartbeatBatch = true;
        try
        {
            long seedSongId = (currentTrack != null && currentTrack.Source == MusicSource.Netease && currentTrack.CloudSongId == 0 && currentTrack.Id > 0)
                ? currentTrack.Id
                : 0;
            if (seedSongId <= 0) seedSongId = _heartbeatLastSeedSongId;
            if (seedSongId <= 0)
                return;

            long sid = _heartbeatLastSeedSongId > 0 ? _heartbeatLastSeedSongId : seedSongId;
            var batch = await _api.GetHeartbeatListAsync(seedSongId, _heartbeatPlaylistId, startSongId: sid, ct: _updateLifetime.Token);
            if (!_isHeartbeatQueueActive || _player.Mode != PlayMode.Heartbeat || batch.Count == 0 || request != _heartbeatRequest || generation != _queueResetGeneration || _heartbeatAccount != _api.CurrentUser.UserId || _heartbeatRevision != _api.SessionRevision)
                return;

            var existingIds = _player.Queue.Where(t => t.Source == MusicSource.Netease && t.CloudSongId == 0).Select(t => t.Id).ToHashSet();
            var fresh = new List<TrackItem>(batch.Count);
            foreach (var t in batch)
            {
                if (t.Id > 0 && existingIds.Add(t.Id))
                {
                    t.IsLiked = _likedSongIds.Contains(t.Id);
                    fresh.Add(t);
                }
            }

            if (fresh.Count > 0)
            {
                _heartbeatLastSeedSongId = seedSongId;
                _player.AppendToQueue(fresh);
                if (_isQueueOpen)
                    RefreshQueueList();
                if (_player.CurrentTrack is TrackItem cur)
                    SaveLastQueueIfChanged(force: true);
                DiagnosticLogger.Info("Heartbeat", $"Auto-refilled {fresh.Count} tracks (queue={_player.Queue.Count}, remaining={_player.RemainingCount})");
            }
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("Heartbeat", $"Auto-refill failed: {ex.Message}");
        }
        finally
        {
            _isFetchingHeartbeatBatch = false;
        }
    }

    private bool HasMembershipForQuality(MusicSource source, AudioQuality q)
    {
        if (source == MusicSource.QQ)
        {
            if (q <= AudioQuality.Standard) return true;
            if (!_qq.HasCookie || !_qq.IsVip) return false;
            if (q is AudioQuality.Master or AudioQuality.QqPremium or AudioQuality.Spatial) return _qq.IsSuperVip;
            return true; // 绿钻支持 SQ 无损 / HQ 高品质
        }
        else
        {
            if (q <= AudioQuality.Higher) return true;
            return _api.CurrentUser is { IsLoggedIn: true, VipType: > 0 };
        }
    }

    private void UpdateQualityPopupForSource(MusicSource source)
    {
        bool isQQ = source == MusicSource.QQ;
        var activeQ = GetPreferredQuality(source);
        OptMarkStandard.Content = QualitySymbol(AudioQuality.Standard, source);
        OptMarkHigher.Content = QualitySymbol(AudioQuality.Higher, source);
        OptMarkExHigh.Content = QualitySymbol(AudioQuality.ExHigh, source);
        OptMarkLossless.Content = QualitySymbol(AudioQuality.Lossless, source);
        bool offerHr = CanOfferHiRes(source);
        QualOptHiRes.Visibility = offerHr ? Visibility.Visible : Visibility.Collapsed;
        if (offerHr) OptMarkHiRes.Content = QualitySymbol(AudioQuality.HiRes, source);
        QualOptSky.Visibility = QualOptDolby.Visibility = isQQ ? Visibility.Collapsed : Visibility.Visible;
        OptMarkSky.Content = QualitySymbol(AudioQuality.Sky, source);
        OptMarkDolby.Content = QualitySymbol(AudioQuality.Dolby, source);
        OptMarkSpatial.Content = QualitySymbol(AudioQuality.Spatial, source);
        var record = _player.CurrentTrack;
        bool same = record?.Source == source;
        var actualTier = same && _playingSource == source ? CurrentPlaybackQuality(record) : null;
        QualOptPremium.Visibility = isQQ ? Visibility.Visible : Visibility.Collapsed;
        OptMarkPremium.Content = isQQ ? QualitySymbol(AudioQuality.QqPremium, source) : null;
        OptMarkMaster.Content = QualitySymbol(AudioQuality.Master, source);
        QqQualityAccess.ToolTip = FreeListenHelp(source);
        QqQualityAccess.Visibility = same && CanOfferFreeListen(record!)
            ? Visibility.Visible : Visibility.Collapsed;
        RecordingLock.Visibility = same && record is { CloudSongId: 0, IsLocal: false } ? Visibility.Visible : Visibility.Collapsed;
        RecordingLock.IsChecked = same && _settings.SourceLocks.Contains(DevicePlaylistStore.Key(record!));
        var status = same ? QualityStatus(source) : "";
        int lineBreak = status.IndexOf('\n');
        string reason = lineBreak < 0 ? "" : status[(lineBreak + 1)..];
        QualityPlaybackSummary.Visibility = same ? Visibility.Visible : Visibility.Collapsed;
        QualityActual.Text = record?.OfflineOnly == true ? "标准（离线）" :
            same && CurrentPlaybackQuality(record) is { } tier ? tier.ToDisplayName(_playingSource) : "待确认";
        QualityPreferred.Text = activeQ.ToDisplayName(source);
        if (same && _playingSource != source && CurrentPlaybackQuality(record) != null && record?.OfflineOnly != true)
            reason = $"当前使用{PlatformName(_playingSource)}" + (reason == "" ? "" : $" · {reason}");
        else if (same && record!.CloudSongId > 0)
            reason = "来自网易云盘" + (reason == "" ? "" : $" · {reason}");
        if (!same && !isQQ && activeQ == AudioQuality.HiRes)
            reason = "首选 HR 高解析无损，仅在有独立音源时显示";
        QualityPlaybackStatus.Text = reason;
        QualityPlaybackStatus.Visibility = reason.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        var accent = _qualityLight
            ? FreezeBrush(isQQ ? Color.FromRgb(0, 100, 64) : Color.FromRgb(174, 17, 50))
            : isQQ ? BrushQQGreen : FreezeBrush(Color.FromRgb(255, 133, 152));
        var accentBg = isQQ ? BrushQQGreenBg : BrushNeteaseRedBg;
        var gold = _qualityLight ? FreezeBrush(Color.FromRgb(122, 74, 6)) : BrushVipGold;
        var goldBg = BrushVipGoldBg;
        QualBadgeTextSky.Foreground = QualBadgeTextDolby.Foreground = gold;

        QualityPopupHeaderText.Text = isQQ ? "QQ 音乐音质" : "网易云音乐音质";
        QualityMembership.Text = isQQ
            ? !_qq.HasCookie ? "未登录" : _qq.IsVip ? _qq.VipLabel : "权益待确认"
            : _api.CurrentUser is not { IsLoggedIn: true } ? "未登录"
                : _api.CurrentUser.VipType > 0 ? "黑胶 VIP" : "权益待确认";
        QualityMembership.ToolTip = QualityMembership.Text == "权益待确认"
            ? "尚未确认会员权益，以平台返回的可用音质为准" : QualityMembership.Text;
        QqQualityAccess.Foreground = QualityActual.Foreground = accent;
        QualTitleMaster.Text = AudioQuality.Master.ToDisplayName(source);
        QualSubMaster.Text = isQQ ? "无母带时尝试臻品音质" : "最高 192 kHz / 24 bit";
        QualBadgeMaster.Background = goldBg;
        QualBadgeTextMaster.Foreground = gold;
        if (isQQ)
        {
            QualTitlePremium.Text = AudioQuality.QqPremium.ToDisplayName(source);
            QualSubPremium.Text = "双声道 · 无此档时尝试 SQ";
            QualBadgePremium.Background = goldBg;
            QualBadgeTextPremium.Foreground = gold;
            QualTitleSpatial.Text = "臻品全景声";
            QualSubSpatial.Text = "多声道音源 · 立体声输出";
            QualBadgeTextSpatial.Text = "超级会员";
            QualBadgeSpatial.Background = goldBg;
            QualBadgeTextSpatial.Foreground = gold;

            QualTitleLossless.Text = "无损品质";
            QualSubLossless.Text = "CD 级 FLAC 无损音质";
            QualBadgeTextLossless.Text = "绿钻";
            QualBadgeLossless.Background = accentBg;
            QualBadgeTextLossless.Foreground = accent;

            QualTitleExHigh.Text = "高品质";
            QualSubExHigh.Text = "320kbps MP3 / 192k OGG";
            QualBadgeTextExHigh.Text = "绿钻";
            QualBadgeExHigh.Background = accentBg;
            QualBadgeTextExHigh.Foreground = accent;

            QualOptHigher.Visibility = Visibility.Collapsed;

            QualTitleStandard.Text = "标准品质";
            QualSubStandard.Text = "128kbps 流畅省流";
        }
        else
        {
            QualTitleSpatial.Text = "高清臻音";
            QualSubSpatial.Text = "Spatial Audio 空间立体声";
            QualBadgeTextSpatial.Text = "SVIP";
            QualBadgeSpatial.Background = goldBg;
            QualBadgeTextSpatial.Foreground = gold;

            QualSubHiRes.Text = offerHr && record!.HiResSampleRate > 0
                ? $"独立音源 · {record.HiResSampleRate / 1000.0:0.###} kHz" : "独立高解析音源";
            QualBadgeHiRes.Background = accentBg;
            QualBadgeTextHiRes.Foreground = accent;

            QualTitleLossless.Text = "无损";
            QualSubLossless.Text = "SQ 级 FLAC 无损音质";
            QualBadgeTextLossless.Text = "VIP";
            QualBadgeLossless.Background = accentBg;
            QualBadgeTextLossless.Foreground = accent;

            QualTitleExHigh.Text = "极高";
            QualSubExHigh.Text = "320kbps 高品质";
            QualBadgeTextExHigh.Text = "VIP";
            QualBadgeExHigh.Background = accentBg;
            QualBadgeTextExHigh.Foreground = accent;

            QualOptHigher.Visibility = Visibility.Visible;
            QualTitleHigher.Text = "较高";
            QualSubHigher.Text = "192kbps 清晰流畅";

            QualTitleStandard.Text = "标准";
            QualSubStandard.Text = "128kbps 流畅省流";
        }

        RecordingLock.Resources["ThemeAccentBrush"] = accent;
        void Describe(Button button, TextBlock label, ContentControl choice, AudioQuality tier)
        {
            bool preferred = activeQ == tier;
            choice.Foreground = accent;
            choice.Visibility = preferred ? Visibility.Visible : Visibility.Collapsed;
            button.Background = preferred ? accentBg : Brushes.Transparent;
            bool? file = !same ? null : isQQ ? _qq.HasFileTier(record!.ExternalId, tier)
                : (record!.ReportedTiers & (1 << (int)tier)) != 0 ? true : null;
            bool access = HasMembershipForQuality(source, tier);
            bool actual = tier.IncludesStream(source, actualTier);
            if (actual && _player.DecodedFormat is { Length: > 0 } format)
            {
                if (tier == AudioQuality.Master) QualSubMaster.Text = "实际音源 · " + format;
                if (tier == AudioQuality.QqPremium) QualSubPremium.Text = "实际音源 · " + format;
            }
            if (isQQ && actual && tier == AudioQuality.Spatial && _player.DecodedFormat is { Length: > 0 } surround)
                QualSubSpatial.Text = surround + " → 立体声";
            if (actual && tier == AudioQuality.HiRes && _player.DecodedFormat is { Length: > 0 } hiFormat)
                QualSubHiRes.Text = "实际音源 · " + hiFormat;
            bool retry = preferred && CanRetryQuality(source, tier);
            string hint = actual ? "当前播放" : retry ? "点击重试" : file == false ? "未见此档" :
                !access ? "需会员" : file == true ? "有音源" : "待确认";
            label.Text = hint;
            button.Opacity = preferred || actual || access && file != false ? 1 : .78;
            System.Windows.Automation.AutomationProperties.SetHelpText(button, actual
                ? "当前播放 · " + actualTier!.Value.ToDisplayName(source)
                : (preferred ? "首选 · " : "") + hint + " · 播放档位取决于账号和音源");
        }
        Describe(QualOptMaster, QualBadgeTextMaster, CheckMaster, AudioQuality.Master);
        if (isQQ) Describe(QualOptPremium, QualBadgeTextPremium, CheckPremium, AudioQuality.QqPremium);
        else CheckPremium.Visibility = Visibility.Collapsed;
        Describe(QualOptSpatial, QualBadgeTextSpatial, CheckSpatial, AudioQuality.Spatial);
        Describe(QualOptSky, QualBadgeTextSky, CheckSky, AudioQuality.Sky);
        Describe(QualOptDolby, QualBadgeTextDolby, CheckDolby, AudioQuality.Dolby);
        if (offerHr) Describe(QualOptHiRes, QualBadgeTextHiRes, CheckHiRes, AudioQuality.HiRes);
        else CheckHiRes.Visibility = Visibility.Collapsed;
        Describe(QualOptLossless, QualBadgeTextLossless, CheckLossless, AudioQuality.Lossless);
        Describe(QualOptExHigh, QualBadgeTextExHigh, CheckExHigh, AudioQuality.ExHigh);
        QualBadgeStandard.Background = QualBadgeHigher.Background = accentBg;
        QualBadgeTextStandard.Foreground = QualBadgeTextHigher.Foreground = accent;
        Describe(QualOptStandard, QualBadgeTextStandard, CheckStandard, AudioQuality.Standard);
        if (!isQQ) Describe(QualOptHigher, QualBadgeTextHigher, CheckHigher, AudioQuality.Higher);
        _ = CheckMissingTiersAsync(source, record);
    }

    private void ProgressTrack_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement track || track.ActualWidth <= 0 ||
            (_pendingResumeTrack?.DurationMs is not > 0 && _player.Duration <= TimeSpan.Zero) || !track.CaptureMouse())
            return;

        _isDraggingSlider = true;
        if (track == BigProgressTrack) TransportFill.SetHeld(BigProgressRailScale, true);
        ApplyProgressRatio(TransportFill.PointerRatio(track, e.GetPosition(track).X), seekNow: false);
        e.Handled = true;
    }

    private int _miniChorusHoverState; // 0=rest, 1=onTrack, 2=nearMarker
    private int _bigChorusHoverState;

    private void SetChorusMarkerHoverState(bool isBig, int state)
    {
        if (isBig)
        {
            if (_bigChorusHoverState == state || BigChorusMarker == null || BigChorusScale == null) return;
            _bigChorusHoverState = state;
            AnimateChorusMarker(BigChorusMarker, BigChorusScale, state);
        }
        else
        {
            if (_miniChorusHoverState == state || MiniChorusMarker == null || MiniChorusScale == null) return;
            _miniChorusHoverState = state;
            AnimateChorusMarker(MiniChorusMarker, MiniChorusScale, state);
        }
    }

    private static void AnimateChorusMarker(Border marker, ScaleTransform scale, int state)
    {
        double targetOpacity = state switch { 2 => 1.0, 1 => 0.56, _ => 0.34 };
        double targetScale = state switch { 2 => 1.28, 1 => 0.80, _ => 0.58 };
        var dur = TimeSpan.FromMilliseconds(140);
        marker.BeginAnimation(OpacityProperty, new DoubleAnimation(targetOpacity, dur) { EasingFunction = SharedEaseOutCubic });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(targetScale, dur) { EasingFunction = SharedEaseOutCubic });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(targetScale, dur) { EasingFunction = SharedEaseOutCubic });
    }

    private void ProgressTrack_MouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement track)
            return;

        double x = e.GetPosition(track).X;

        if (_currentChorusRatio >= 0 && track.ActualWidth > 0)
        {
            bool isBig = ReferenceEquals(track, BigProgressTrack);
            double markerCenterX = track.ActualWidth * _currentChorusRatio;
            double dist = Math.Abs(x - markerCenterX);
            SetChorusMarkerHoverState(isBig, dist <= 28.0 ? 2 : 1);
        }

        if (!_isDraggingSlider || !track.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed)
            return;

        ApplyProgressRatio(TransportFill.PointerRatio(track, x), seekNow: false);
    }

    private void ProgressTrack_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement track)
            SetChorusMarkerHoverState(ReferenceEquals(track, BigProgressTrack), 0);
    }

    private void ProgressTrack_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingSlider || sender is not FrameworkElement track || !track.IsMouseCaptured)
            return;

        double ratio = TransportFill.PointerRatio(track, e.GetPosition(track).X);
        _isDraggingSlider = false;
        track.ReleaseMouseCapture();
        ApplyProgressRatio(ratio, seekNow: true);
        e.Handled = true;
    }

    private void ProgressTrack_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (sender == BigProgressTrack) TransportFill.SetHeld(BigProgressRailScale, false);
        if (!_isDraggingSlider) return;
        _isDraggingSlider = false;
        _lastProgressSecond = -1;
        var pending = _pendingResumeTrack;
        var position = pending != null ? TimeSpan.FromSeconds(_pendingResumeSeconds) : _player.Position;
        var duration = pending != null ? TimeSpan.FromMilliseconds(pending.DurationMs) : _player.Duration;
        _currentProgressRatio = duration > TimeSpan.Zero ? Math.Clamp(position / duration, 0, 1) : 0;
        UpdateProgressBarVisuals(_currentProgressRatio, animate: true);
        CurrentTimeText.Text = BigCurrentTimeText.Text = FormatTime(position);
    }

    private void ApplyProgressRatio(double ratio, bool seekNow)
    {
        _currentProgressRatio = Math.Clamp(ratio, 0.0, 1.0);
        UpdateProgressBarVisuals(_currentProgressRatio, animate: true);

        if (_pendingResumeTrack != null && _pendingResumeTrack.DurationMs > 0)
        {
            double targetSec = (_pendingResumeTrack.DurationMs / 1000.0) * _currentProgressRatio;
            var formatted = FormatTime(TimeSpan.FromSeconds(targetSec));
            CurrentTimeText.Text = formatted;
            BigCurrentTimeText.Text = formatted;
            if (seekNow)
            {
                if (IsPreparingTrack)
                    SeekCurrentTrack(TimeSpan.FromSeconds(targetSec));
                else
                {
                    if (_isLyricsViewOpen) UpdateActiveLyric(TimeSpan.FromSeconds(targetSec), seeking: true);
                    _ = PlayTrackAsync(_pendingResumeTrack, targetSec);
                }
            }
            return;
        }

        if (_player.Duration.TotalSeconds > 0)
        {
            var target = TimeSpan.FromSeconds(_player.Duration.TotalSeconds * _currentProgressRatio);
            var formatted = FormatTime(target);
            CurrentTimeText.Text = formatted;
            BigCurrentTimeText.Text = formatted;
            if (seekNow)
            {
                SeekCurrentTrack(target);
                _smtc?.UpdateTimeline(target, _player.Duration);
            }
        }
    }

    private void SeekCurrentTrack(TimeSpan position)
    {
        CancelAutomaticAdvance();
        bool reconnecting = _reconnectCts != null;
        if (reconnecting)
        {
            ++_transportRevision;
            _reconnectCts?.Cancel();
        }
        // Seek reports the clamped position synchronously, including when paused.
        _seekingTrack = true;
        try
        {
            if (_pendingResumeTrack is { } pending)
            {
                var duration = TimeSpan.FromMilliseconds(pending.DurationMs);
                _pendingResumeSeconds = Math.Max(0, position.TotalSeconds);
                if (duration > TimeSpan.Zero)
                    _pendingResumeSeconds = Math.Min(_pendingResumeSeconds, duration.TotalSeconds);
                var target = TimeSpan.FromSeconds(_pendingResumeSeconds);
                if (IsPreparingTrack && AudioPlayerService.SameSong(_player.CurrentTrack, pending))
                    _player.Seek(target);
                else
                    OnPositionUpdated(target, duration);
                SaveLastPlaybackState(saveToDisk: true);
            }
            else _player.Seek(position);
        }
        finally { _seekingTrack = false; }
        RefreshTransportButtons();
        if (reconnecting && _player.PlayWhenReady && _player.CurrentTrack is TrackItem track)
            _ = ReconnectCurrentTrackAsync(track, _player.GetResumePosition(track) ?? position);
    }

    private bool _syncingVolume;
    private DispatcherTimer? _sliderSaveTimer;

    private void ScheduleSaveVolume()
    {
        if (_initializingSettings) return;
        _settings.Volume = Math.Clamp(_player.Volume, 0.0, 1.0);
        _settings.IsMuted = _player.IsMuted;
        ScheduleSliderSave();
    }

    private void ScheduleSliderSave()
    {
        if (_sliderSaveTimer == null)
        {
            _sliderSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _sliderSaveTimer.Tick += (_, _) =>
            {
                _sliderSaveTimer.Stop();
                AppSettingsService.SaveAsync(_settings);
            };
        }
        _sliderSaveTimer.Stop();
        _sliderSaveTimer.Start();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingVolume) return;
        _syncingVolume = true;
        if (_player.IsMuted && e.NewValue > 0.005)
            _player.IsMuted = false;
        _player.Volume = e.NewValue;
        if (VolumeSlider != null && BigVolumeSlider != null)
        {
            var other = ReferenceEquals(sender, VolumeSlider) ? (Slider)BigVolumeSlider : VolumeSlider;
            other.Value = e.NewValue;
        }
        UpdateMuteGlyph();
        _syncingVolume = false;
        ShowTransientVolumeBadge();
        ScheduleSaveVolume();
    }

    private void VolumeArea_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        int delta = e.Delta > 0 ? 2 : -2;
        if (_player.IsMuted && delta > 0)
            _player.IsMuted = false;

        int curPct = (int)Math.Round(Math.Clamp(VolumeSlider.Value, 0.0, 1.0) * 100.0);
        int nextPct = Math.Clamp(curPct + delta, 0, 100);
        double next = nextPct / 100.0;

        _syncingVolume = true;
        VolumeSlider.Value = BigVolumeSlider.Value = next;

        _player.Volume = next;
        UpdateMuteGlyph();
        _syncingVolume = false;
        ShowTransientVolumeBadge();
        ScheduleSaveVolume();
        e.Handled = true;
    }

    private void MuteBtn_Click(object sender, RoutedEventArgs e)
    {
        _player.IsMuted = !_player.IsMuted;
        double visualVol = _player.IsMuted ? 0.0 : Math.Clamp(_player.Volume, 0.0, 1.0);
        _syncingVolume = true;
        VolumeSlider.Value = BigVolumeSlider.Value = visualVol;

        _syncingVolume = false;

        UpdateMuteGlyph();
        ShowTransientVolumeBadge();

        // 点静音立即落盘（不等 600ms 防抖）
        _sliderSaveTimer?.Stop();
        _settings.Volume = Math.Clamp(_player.Volume, 0.0, 1.0);
        _settings.IsMuted = _player.IsMuted;
        AppSettingsService.SaveAsync(_settings);
    }

    private void UpdateMuteGlyph()
    {
        if (MuteIcon == null) return;
        var key = (_player.IsMuted || _player.Volume <= 0.01) ? "IconMuteGeometry" : "IconVolumeGeometry";
        if (Application.Current.Resources[key] is Geometry geom)
            MuteIcon.Data = geom;
        UpdateVolumeCaption();
    }

    // 侧栏抽屉盖在内容上时，点窗口按钮（最小化/最大化/关闭）应当先把抽屉收掉，
// 否则最小化回来会看到抽屉还开着、内容仍是旧的。
    private void CollapseSidebarBeforeWindowAction()
    {
        if (_isSidebarDrawerOpen)
            SetSidebarDrawerOpen(false);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        CollapseSidebarBeforeWindowAction();
        WindowState = WindowState.Minimized;
    }

    private bool _isPseudoMaximized;
    private Rect _pseudoRestoreBounds = new(120, 80, 1160, 740);

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        CollapseSidebarBeforeWindowAction();
        SetPseudoMaximized(!_isPseudoMaximized);
    }

    /// <summary>
    /// 使用无边框工作区铺满（保持 WindowState.Normal + GlassFrameThickness=0）替代系统 WindowState.Maximized：
    /// 彻底绕开 Windows 11 + 高刷/VRR/双屏下 WPF WindowChrome 最大化触发的 DWM D3D9 掉帧 Bug，
    /// 让全屏与窗口模式保持 100% 相同的原生满帧流畅度！
    /// </summary>
    private void SetPseudoMaximized(bool maximize)
    {
        if (_isPseudoMaximized == maximize)
            return;

        var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
        if (maximize)
        {
            if (WindowState == WindowState.Normal && Width > 200 && Height > 200)
                _pseudoRestoreBounds = new Rect(Left, Top, Width, Height);

            _isPseudoMaximized = true;
            if (WindowState == WindowState.Maximized)
                WindowState = WindowState.Normal;

            if (chrome != null)
            {
                chrome.GlassFrameThickness = new Thickness(0);
                chrome.CornerRadius = new CornerRadius(0);
            }

            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var dpi = VisualTreeHelper.GetDpi(this);
            if (AppSettingsService.TryGetMonitorWorkAreaPixels(hwnd, out int pxL, out int pxT, out int pxW, out int pxH))
            {
                Left = pxL / dpi.DpiScaleX;
                Top = pxT / dpi.DpiScaleY;
                Width = pxW / dpi.DpiScaleX;
                Height = pxH / dpi.DpiScaleY;
            }
            else
            {
                var wa = SystemParameters.WorkArea;
                Left = wa.Left;
                Top = wa.Top;
                Width = wa.Width;
                Height = wa.Height;
            }
        }
        else
        {
            _isPseudoMaximized = false;
            if (chrome != null)
            {
                chrome.GlassFrameThickness = new Thickness(AllowsTransparency ? 0 : 1);
                chrome.CornerRadius = new CornerRadius(12);
                chrome.ResizeBorderThickness = new Thickness(6);
            }

            Left = _pseudoRestoreBounds.Left;
            Top = _pseudoRestoreBounds.Top;
            Width = _pseudoRestoreBounds.Width;
            Height = _pseudoRestoreBounds.Height;
        }

        UpdateMaximizeIcons();
        MainShellGrid.Margin = new Thickness(0);
        UpdateGlassBackdropRects();
    }

    private void UpdateMaximizeIcons()
    {
        bool isMax = _isPseudoMaximized || WindowState == WindowState.Maximized;
        var maxGeom = Geometry.Parse(isMax
            ? "M 2,4.2 L 7.8,4.2 L 7.8,10 L 2,10 Z M 4.2,4.2 L 4.2,2 L 10,2 L 10,7.8 L 7.8,7.8"
            : "M 2,2.8 A 1,1 0 0 1 3,1.8 L 9,1.8 A 1,1 0 0 1 10,2.8 L 10,9.2 A 1,1 0 0 1 9,10.2 L 3,10.2 A 1,1 0 0 1 2,9.2 Z");
        maxGeom.Freeze();
        if (MaxBtnIcon != null) MaxBtnIcon.Data = maxGeom;
        if (LyricsMaxBtnIcon != null) LyricsMaxBtnIcon.Data = maxGeom;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        CollapseSidebarBeforeWindowAction();
        if (!HideToTray())
            ExitFromTray();
    }

    private bool HideToTray()
    {
        ExitLyricsFullscreen();
        SaveLastPlaybackState(saveToDisk: true);
        if (_isReallyExiting)
            return false;
        try { _trayIcon?.Show(); }
        catch (Exception ex) { DiagnosticLogger.Error("Tray", "Cannot show tray icon", ex); }
        if (_trayIcon?.IsVisible != true)
            return false;
        CloseQqListenWindow();
        _isHiddenToTray = true;
        Hide();
        UpdateLowPowerBackgroundState();
        return true;
    }

    private void RestoreFromTray()
    {
        if (_isReallyExiting) return;
        ResumeGameGraphics();
        if (_isSilentStartup && _pendingResumeTrack != null && !_player.IsPlaying)
            _lyricsReleased = true;
        _isSilentStartup = false;
        _isHiddenToTray = false;
        if (IsDesktopLyricsEnabled)
        {
            CheckDesktopVisibility();
            if (DesktopLyricsActive) ShowDesktopLyricsWindow();
        }
        ShowInTaskbar = true;
        ShowActivated = true;
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
        UpdateLowPowerBackgroundState();
    }

    private void ExitFromTray()
    {
        _isReallyExiting = true;
        _trayIcon?.Dispose();
        _trayIcon = null;
        _globalHotkeys?.Dispose();
        _globalHotkeys = null;
        _smtc?.Dispose();
        _smtc = null;
        Close();
    }

    // During an interactive caption drag WPF normally disables and re-enables its
    // render target on every move. At 160 Hz that handshake costs nearly one frame.
    // On a standard HWND the pre-change notification for a same-monitor move can
    // go directly to Windows. Layered HWNDs must tell WPF their new origin before
    // the next surface upload or a stale frame can move the whole window back.
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacementChange
    {
        public IntPtr Window, InsertAfter;
        public int X, Y, Width, Height;
        public uint Flags;
    }

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW", ExactSpelling = true)]
    private static extern IntPtr DefaultWindowProc(IntPtr hwnd, int msg, IntPtr wp, IntPtr lp);

    private bool _movingWindow;
    private bool _moveFramesActive;
    private TimeSpan? _lastMoveFrame;

    // A high polling-rate mouse can send several native moves between two presents.
    // Keep the latest destination, never queue a backlog of dispatcher operations.
    private bool _pendingMove, _applyingMove;
    private int _moveX, _moveY;
    private IntPtr _moveHandle;
    private long _lastNativeMove;
    // Count distinct WPF render ticks, not input messages. No allocations,
    // synchronous logging or screen capture on the move path.
    private long _moveFirstTick, _moveLastTick, _moveWorstGap;
    private int _moveIntervals, _moveLongGaps;
    private void TrackMoveFrame()
    {
        long tick = Stopwatch.GetTimestamp();
        if (_moveLastTick == 0) _moveFirstTick = tick;
        else
        {
            long gap = tick - _moveLastTick;
            _moveWorstGap = Math.Max(_moveWorstGap, gap);
            if (gap * _monitorRefreshHz > Stopwatch.Frequency * 2) _moveLongGaps++;
            _moveIntervals++;
        }
        _moveLastTick = tick;
    }

    private void EndMoveSample()
    {
        var elapsed = Stopwatch.GetElapsedTime(_moveFirstTick, _moveLastTick).TotalSeconds;
        if (_moveIntervals >= 8 && elapsed >= .15)
        {
            string summary = FormattableString.Invariant($"lyrics={_isLyricsViewOpen} hz={_monitorRefreshHz} duration={elapsed:F3} renderHz={_moveIntervals / elapsed:F1} frames={_moveIntervals} overTwo={_moveLongGaps} maxMs={_moveWorstGap * 1000d / Stopwatch.Frequency:F2}");
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() => DiagnosticLogger.Info("Move", summary)));
        }
        _moveFirstTick = _moveLastTick = _moveWorstGap = 0;
        _moveIntervals = _moveLongGaps = 0;
    }
    private static readonly int MoveFlagsOffset = Marshal.OffsetOf<WindowPlacementChange>(nameof(WindowPlacementChange.Flags)).ToInt32();

    private void PaceShellMove(IntPtr data, WindowPlacementChange pos)
    {
        if (_applyingMove || _settings.TargetFps != 0 || _monitorRefreshHz < 60) return;
        _moveHandle = pos.Window;
        long now = Stopwatch.GetTimestamp();
        double elapsed = Stopwatch.GetElapsedTime(_lastNativeMove, now).TotalMilliseconds;
        if (!_moveFramesActive)
        {
            _moveFramesActive = true;
            CompositionTarget.Rendering += OnShellMoveFrame;
        }
        // First event, slow mouse or stalled compositor: let Windows move immediately.
        // A half-frame guard filters high-polling bursts without rejecting
        // fresh samples arriving slightly early on a high refresh display.
        double spacing = FastForeground && (_monitorRefreshHz >= 120 ||
            (AllowsTransparency && _isLyricsViewOpen && _wordClock.IsRendering))
            ? (_pendingMove ? 1000d : 500d) : (_pendingMove ? 1500d : 850d);
        // A layered move synchronizes the composition channel. Replaying an early
        // sample and then the last one in the same frame can cost two vblanks.
        // At high refresh, retain just the newest target until the next render.
        // Keep the native first move and a fallback if rendering stalls.
        if (AllowsTransparency && _monitorRefreshHz >= 120 && _isLyricsViewOpen)
            spacing = 2000d;
        if (_lastNativeMove == 0 || elapsed >= spacing / _monitorRefreshHz)
        {
            _pendingMove = false;
            _lastNativeMove = now;
            return;
        }
        _moveX = pos.X;
        _moveY = pos.Y;
        _pendingMove = true;
        const int NoMove = 0x02;
        Marshal.WriteInt32(data, MoveFlagsOffset, (int)pos.Flags | NoMove);
    }

    private void ApplyPendingMove()
    {
        if (!_pendingMove || _applyingMove) return;
        _pendingMove = false;
        if (!_movingWindow || _isReallyExiting || WindowState != WindowState.Normal || IsLyricsFullscreen) return;
        _applyingMove = true;
        try
        {
            _lastNativeMove = Stopwatch.GetTimestamp();
            const uint NoSizeOrActivationOrZOrder = 0x01 | 0x04 | 0x10;
            if (_moveHandle != IntPtr.Zero && (!GetWindowRect(_moveHandle, out var current) ||
                current.Left != _moveX || current.Top != _moveY))
                SetWindowPos(_moveHandle, IntPtr.Zero, _moveX, _moveY, 0, 0, NoSizeOrActivationOrZOrder);
        }
        finally { _applyingMove = false; }
    }

    private void OnShellMoveFrame(object? sender, EventArgs e)
    {
        if (!_movingWindow || _isInLowPowerBackground || _isReallyExiting ||
            (!_pendingMove && Stopwatch.GetElapsedTime(_lastNativeMove).TotalMilliseconds > 120))
        {
            StopShellMoveFrames();
            return;
        }
        if (e is not RenderingEventArgs frame || frame.RenderingTime == _lastMoveFrame) return;
        _lastMoveFrame = frame.RenderingTime;
        TrackMoveFrame();
        ApplyPendingMove();
        // Animated lyrics already supply a render clock. Avoid requesting
        // another full layered transfer just to repaint the progress bar.
        if (_isLyricsViewOpen && _player.IsPlaying && _wordClock.IsRendering) return;
        // A static page otherwise alternates between idle and presenting. Invalidate
        // only the thin progress drawing, never the glass scene or the layout.
        var fill = _isLyricsViewOpen ? BigProgressFill : MiniProgressFill;
        if (fill.IsVisible) fill.InvalidateVisual();
    }

    private void StopShellMoveFrames()
    {
        _pendingMove = false;
        _lastNativeMove = 0;
        _moveHandle = IntPtr.Zero;
        _dragMonitor = IntPtr.Zero;
        if (!_moveFramesActive) return;
        CompositionTarget.Rendering -= OnShellMoveFrame;
        EndMoveSample();
        _moveFramesActive = false;
        _lastMoveFrame = null;
    }
    private bool _resizingWindow;

    private RECT _dragMonitorBounds;
    private IntPtr _dragMonitor;
    private bool IsSameMonitorMove(IntPtr hwnd, IntPtr data, out WindowPlacementChange pos)
    {
        const uint NoSize = 0x01, NoMove = 0x02, NoZOrder = 0x04, NoActivate = 0x10;
        const uint FrameChanged = 0x20, Show = 0x40, Hide = 0x80, StateChanged = 0x8000;
        pos = default;
        if (data == IntPtr.Zero) return false;
        pos = Marshal.PtrToStructure<WindowPlacementChange>(data);
        if (pos.Window != hwnd || (pos.Flags & (NoZOrder | NoActivate)) != (NoZOrder | NoActivate) ||
            (pos.Flags & (NoMove | FrameChanged | Show | Hide | StateChanged)) != 0 ||
            !GetWindowRect(hwnd, out var rect)) return false;
        int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
        // WM_MOVING can pass the original dimensions without setting SWP_NOSIZE.
        if ((pos.Flags & NoSize) == 0 && (pos.Width != width || pos.Height != height)) return false;
        var destination = new RECT { Left = pos.X, Top = pos.Y, Right = pos.X + width, Bottom = pos.Y + height };
        // Interior moves stay on the monitor, including negative-coordinate displays.
        // At a boundary revert to the native monitor/DPI and snap logic.
        if (_dragMonitor != IntPtr.Zero && FullyCovers(rect, _dragMonitorBounds) &&
            FullyCovers(destination, _dragMonitorBounds)) return true;
        var monitor = MonitorFromRect(ref rect, 0);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        _dragMonitor = monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info) ? monitor : IntPtr.Zero;
        _dragMonitorBounds = info.rcMonitor;
        return monitor != IntPtr.Zero && monitor == MonitorFromRect(ref destination, 0);
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_showInstanceMsg != 0 && (uint)msg == _showInstanceMsg)
        {
            Dispatcher.BeginInvoke(RestoreFromTray);
            handled = true;
            return IntPtr.Zero;
        }
        if (_trayIcon?.ProcessMessage(msg, lParam) == true)
        {
            handled = true;
            return IntPtr.Zero;
        }
        if (_globalHotkeys?.ProcessMessage(msg, wParam) == true)
        {
            handled = true;
            return IntPtr.Zero;
        }

        const int WM_SETCURSOR = 0x0020;
        const int WM_SYSCOMMAND = 0x0112;
        const int SC_MAXIMIZE = 0xF030;
        const int SC_RESTORE = 0xF120;
        const int WM_WINDOWPOSCHANGING = 0x0046;
        const int WM_MOVING = 0x0216;
        const int WM_SIZING = 0x0214;
        const int WM_ENTERSIZEMOVE = 0x0231;
        const int WM_EXITSIZEMOVE = 0x0232;

        if (msg == 0x0219 && wParam == 7 && Application.Current is App app) // WM_DEVICECHANGE, DBT_DEVNODES_CHANGED
            app.DisplayGuard?.Schedule();

        if (IsLyricsFullscreen && msg is 0x007E or 0x02E0) // WM_DISPLAYCHANGE / WM_DPICHANGED
            Dispatcher.BeginInvoke(RefitLyricsFullscreen);

        if (msg == WM_SETCURSOR && _isImmersiveCursorHidden && _isLyricsViewOpen)
        {
            // 与 PotPlayer / VLC 看视频同款 Win32 底层隐藏指针，覆盖标题栏与所有子控件，静止不闪烁
            SetCursor(IntPtr.Zero);
            handled = true;
            return new IntPtr(1);
        }

        if (msg == WM_SYSCOMMAND)
        {
            long cmd = wParam.ToInt64() & 0xFFF0;
            if (IsLyricsFullscreen && cmd is 0xF000 or 0xF010 or SC_MAXIMIZE) // size / move / maximize
            {
                handled = true;
                return IntPtr.Zero;
            }
            if (IsLyricsFullscreen && cmd == SC_RESTORE && WindowState != WindowState.Minimized)
            {
                Dispatcher.BeginInvoke(ExitLyricsFullscreen);
                handled = true;
                return IntPtr.Zero;
            }
            if (cmd == SC_MAXIMIZE)
            {
                Dispatcher.BeginInvoke(() => SetPseudoMaximized(!_isPseudoMaximized));
                handled = true;
                return IntPtr.Zero;
            }
            if (cmd == SC_RESTORE && _isPseudoMaximized && WindowState != WindowState.Minimized)
            {
                Dispatcher.BeginInvoke(() => SetPseudoMaximized(false));
                handled = true;
                return IntPtr.Zero;
            }
        }

        // A replayed, already validated move still goes through WPF's layered
        // origin synchronization, without probing both monitors a second time.
        if (msg == WM_WINDOWPOSCHANGING && _movingWindow && _applyingMove && AllowsTransparency)
            return IntPtr.Zero;
        if (msg == WM_WINDOWPOSCHANGING && _movingWindow)
        {
            if (!_isInLowPowerBackground && !IsLyricsFullscreen && WindowState == WindowState.Normal &&
                IsSameMonitorMove(hwnd, lParam, out var pos))
            {
                PaceShellMove(lParam, pos);
                // Only actual translations need to synchronize the layered origin.
                if (AllowsTransparency && !_pendingMove) return IntPtr.Zero;
                handled = true;
                return DefaultWindowProc(hwnd, msg, wParam, lParam);
            }
            // A monitor transition, snap or resize supersedes every pending translation.
            StopShellMoveFrames();
        }

        if (msg == WM_ENTERSIZEMOVE)
        {
            StopShellMoveFrames();
            // 若在铺满状态下开始手动拖边缘/拖标题栏，自动退出铺满标记以便随时自由调整大小
            if (_isPseudoMaximized)
            {
                _isPseudoMaximized = false;
                var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
                if (chrome != null)
                {
                    chrome.GlassFrameThickness = new Thickness(AllowsTransparency ? 0 : 1);
                    chrome.CornerRadius = new CornerRadius(12);
                }
                UpdateMaximizeIcons();
            }
            // Moving the native window does not invalidate lyric layout. Let
            // the compositor finish the current line transition while dragging.
            _inSizeMove = true;
            _movingWindow = _resizingWindow = false;
            if (_isLyricsViewOpen)
            {
                // Keep transport, word timing and line follow live. Hold decorative
                // layers at their current values during the native move/resize loop.
                _idleHideTimer.Stop();
                SetImmersiveCursorHidden(false);
            }
        }
        else if (msg == WM_MOVING && _inSizeMove && !_resizingWindow)
        {
            _movingWindow = true;
        }
        else if (msg == WM_SIZING && _inSizeMove && !_resizingWindow)
        {
            StopShellMoveFrames();
            _movingWindow = false;
            _resizingWindow = true;
            if (_isLyricsViewOpen)
            {
                _rhythmTimer?.Stop();
                if (!_ambientPaused) _ambientClock?.Pause(this);
            }
        }
        else if (msg == WM_EXITSIZEMOVE)
        {
            ApplyPendingMove();
            StopShellMoveFrames();
            bool wasResizing = _resizingWindow;
            _inSizeMove = _movingWindow = _resizingWindow = false;
            if (wasResizing && _isLyricsViewOpen && !_isInLowPowerBackground && !_coverAnimationsSuspended)
            {
                if (_isCoverRhythmHooked)
                {
                    _lastRhythmFrame = null;
                    _rhythmTimer?.Start();
                }
                SyncAmbientClock();
            }
            RefreshCurrentMonitorHz();
            SyncImmersiveAutoHideTimer();
        }
        return IntPtr.Zero;
    }

    // Paused, repeating WPF clocks still scheduled render work on a hidden
    // 160 Hz window. Hold the rendered values and detach the clock tree until
    // the player is visible again. No per-frame handlers or bitmap snapshots.
    private Storyboard? _ambientClock;
    private TimeSpan? _hiddenAmbientTime;

    private TranslateTransform Blob1Translate => AmbientBlobsLayer.Lights[0].Offset;
    private TranslateTransform Blob2Translate => AmbientBlobsLayer.Lights[1].Offset;
    private TranslateTransform Blob3Translate => AmbientBlobsLayer.Lights[2].Offset;
    private TranslateTransform Blob4Translate => AmbientBlobsLayer.Lights[3].Offset;

    private void HoldAmbientOffsets(bool hold)
    {
        foreach (var transform in new[] { Blob1Translate, Blob2Translate, Blob3Translate, Blob4Translate, Mesh1Translate })
        {
            if (transform == null || transform.IsFrozen) continue;
            // These transforms have no bindings. Assign their base values so
            // removing the animation doesn't revert them to the origin.
            transform.X = hold ? transform.X : 0d;
            transform.Y = hold ? transform.Y : 0d;
        }
    }

    private void DetachAmbientClock()
    {
        if (!_isLyricsViewOpen || _hiddenAmbientTime != null ||
            _ambientClock is not { } sb ||
            sb.GetCurrentTime(this) is not TimeSpan time) return;
        _hiddenAmbientTime = time;
        HoldAmbientOffsets(true);
        sb.Remove(this);
        _ambientClock = null;
    }

    private void RestoreAmbientClock()
    {
        if (_hiddenAmbientTime is not TimeSpan time || PlaybackVisualsSuspended ||
            Resources["AmbientGlowStoryboard"] is not Storyboard sb) return;
        _hiddenAmbientTime = null;
        HoldAmbientOffsets(false);
        if (!_isLyricsViewOpen) return;
        _ambientClock = sb;
        sb.Begin(this, true);
        sb.SeekAlignedToLastTick(this, time, TimeSeekOrigin.BeginTime);
        SyncAmbientClock();
    }

    private void PauseAmbientMotion()
    {
        _ambientClock?.Pause(this);
        _ambientPaused = true;
    }

    private void ResumeAmbientMotion()
    {
        if (!_ambientPaused)
            return;

        _ambientPaused = false;
        SyncAmbientClock();
    }

    private void SyncAmbientClock()
    {
        if (!_isLyricsViewOpen || _hiddenAmbientTime != null || Resources["AmbientGlowStoryboard"] is not Storyboard sb) return;
        if (_ambientPaused || !_settings.EnableAmbientMotion || _settings.UltraLowMemoryMode ||
            !SystemParameters.ClientAreaAnimation || _isInLowPowerBackground || _coverAnimationsSuspended ||
            _resizingWindow || !_player.IsPlaying || Look.LyricsBackdrop == "Solid")
            _ambientClock?.Pause(this);
        else
        {
            // Motion may have been enabled after the lyrics view was opened.
            if (_ambientClock == null)
            {
                _ambientClock = sb;
                sb.Begin(this, true);
            }
            _ambientClock.SetSpeedRatio(this, _backdropMotion.Speed);
            _ambientClock.Resume(this);
        }
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (IsLyricsFullscreen && WindowState != WindowState.Minimized)
        {
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            Dispatcher.BeginInvoke(RefitLyricsFullscreen);
            UpdateLowPowerBackgroundState();
            return;
        }
        // 拦截标题栏双击 / Aero 拖顶触发的系统 Maximized，自动转成无掉帧的 WorkArea 伪最大化
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            SetPseudoMaximized(true);
            return;
        }

        UpdateMaximizeIcons();
        MainShellGrid.Margin = new Thickness(0);
        UpdateLowPowerBackgroundState();
    }

    private void Window_Activated(object? sender, EventArgs e)
    {
        FreeListenResumed();
        ObserveForegroundCover(IntPtr.Zero);
        if (IsDesktopLyricsEnabled) CheckDesktopVisibility();
    }

    private void CheckFullscreenOcclusion()
    {
        if (!IsLoaded || _inSizeMove || _isInLowPowerBackground || _isReallyExiting)
            return;

        ObserveForegroundCover(IsActive ? IntPtr.Zero : GetCoveringWindow());
    }

    // 同一外部窗口连续完全覆盖两次才暂停刷新，不隐藏窗口、不丢弃最后一帧。
    private void ObserveForegroundCover(IntPtr window)
    {
        bool sustained = window != IntPtr.Zero && window == _lastCoveringWindow;
        _lastCoveringWindow = window;
        if (sustained == _coverAnimationsSuspended)
            return;

        if (!sustained && !_isInLowPowerBackground) ResumeGameGraphics();
        _coverAnimationsSuspended = sustained;
        // 截图结束时焦点可能回到其他程序。即使没有鼠标或激活事件也要恢复。
        _fullscreenWatchTimer.Interval = sustained ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(2);
        if (_isInLowPowerBackground || _isReallyExiting)
            return;

        if (IsDesktopLyricsEnabled) CheckDesktopVisibility();
        if (sustained) SuspendPlaybackVisuals();
        else ResumePlaybackVisuals();
        SyncAmbientClock();
    }

    private DispatcherTimer? _backgroundTrim;
    private long _lastBackgroundCollection;
    private long _backgroundHeapBaseline;
    private long _backgroundCommitBaseline;
    private long _pendingImageRelease;

    private void ScheduleBackgroundTrim(int delayMs = 5000)
    {
        if (_backgroundTrim == null)
        {
            _backgroundTrim = new DispatcherTimer(DispatcherPriority.ContextIdle);
            _backgroundTrim.Tick += TrimAfterInactivity;
        }
        _backgroundTrim.Stop();
        _backgroundTrim.Interval = TimeSpan.FromMilliseconds(delayMs);
        _backgroundTrim.Start();
    }

    // After sustained occlusion/minimize, avoid collecting on each Alt+Tab,
    // while the decoder changes tracks, or during low-latency exclusive playback.
    private bool CanCompactBackground()
    {
        if (!_settings.AutoBackgroundSaver || _player.IsFadingOut || _inSizeMove ||
            _desktopLyricsWindow?.IsEditing == true ||
            (ProtectDesktopAnimations && !_isInLowPowerBackground && _player.IsPlaying))
            return false;
        if (!_player.IsPlaying) return true;
        if (!_player.IsCurrentTrackLoaded || _player.IsWaitingForSeek || _seekingTrack || _player.ExclusiveActive) return false;
        var position = _player.Position;
        var duration = _player.Duration;
        return position.TotalSeconds >= 2 && duration - position > TimeSpan.FromSeconds(3);
    }

    private void TrimAfterInactivity(object? sender, EventArgs args)
    {
        _backgroundTrim?.Stop();
        if (!PlaybackVisualsSuspended || _isReallyExiting) return;
        bool deep = _settings.AutoBackgroundSaver && (_settings.DeepSaver || _deepIdle);
        long released = _imageCache.SetBackgroundBudget(true, deep);
        if (_settings.AutoBackgroundSaver)
        {
            _pendingImageRelease = Math.Max(_pendingImageRelease, released);
            _playlistMemoryCache.Clear();
            if (_isInLowPowerBackground)
            {
                if (_lyricsBound || LyricsItemsControl.ItemsSource != null)
                    DetachLyricRows();
                _qq.TrimLyrics(deep ? 0 : 3);
            }
            // A covered window can be uncovered at any time. Keep its last
            // frame intact and detach artwork only when truly hidden.
            if (_isInLowPowerBackground)
            {
                long detached = AsyncImage.SuspendArtwork(deep || Environment.TickCount64 - _quietSince >= 15000);
                // Drop keys retaining decoded art, without touching visible
                // controls or the minimized taskbar thumbnail.
                _backgroundKey = null;
                // Keep the existing mini preview for the first restored frame,
                // unless the current track changed while hidden.
                _lastCoverSourceForGlass = _artworkDeferred ? null :
                    MiniCoverImage.Source as System.Windows.Media.Imaging.BitmapSource;
                _pendingClassic = null;
                // Both owners may refer to the same bitmap. Let WPF process
                // the changed brushes before collecting their native surfaces.
                _pendingImageRelease = Math.Max(_pendingImageRelease, Math.Max(detached, released));
                if (detached >= 2 * 1024 * 1024)
                {
                    ScheduleBackgroundTrim(450);
                    return;
                }
            }
            released = _pendingImageRelease;
        }
        if ((_isInLowPowerBackground || _settings.AutoBackgroundSaver) &&
            !_isQueueOpen && !BatchActive && QueueOverlay.Visibility != Visibility.Visible &&
            QueueListBox.ItemsSource != null)
        {
            QueueOverlay.Visibility = Visibility.Collapsed;
            QueueListBox.ItemsSource = null;
            _queueRowsDirty = true;
        }

        const int MiB = 1024 * 1024;
        long now = Environment.TickCount64;
        long elapsed = now - _lastBackgroundCollection;
        long heap = GC.GetTotalMemory(false);
        long commit = GC.GetGCMemoryInfo().TotalCommittedBytes;
        if (!_settings.AutoBackgroundSaver)
        {
            // Preserve the ordinary one-shot cache cleanup when the saver is off.
            if ((_lastBackgroundCollection == 0 || elapsed >= 60000) &&
                (released >= 4 * MiB || heap >= 28 * MiB))
            {
                _lastBackgroundCollection = now;
                _ = Task.Run(() => GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false));
            }
            return;
        }

        // Continue sampling while hidden. A second minimize during cooldown must
        // not miss the only chance to return memory for a long game session.
        int interval = deep ? 60000 : 30000;
        if (_lastBackgroundCollection != 0 && elapsed < interval)
        {
            ScheduleBackgroundTrim(Math.Max(1000, interval - (int)elapsed));
            return;
        }

        bool grew = (deep && _lastBackgroundCollection == 0 && heap > 18 * MiB) || heap >= _backgroundHeapBaseline + 12 * MiB ||
                    commit >= _backgroundCommitBaseline + 12 * MiB;
        if (released < (deep ? 2 : 4) * MiB && (!grew || (heap < (deep ? 18 : 28) * MiB && commit < 24 * MiB)))
        {
            ScheduleBackgroundTrim(interval);
            return;
        }
        if (!CanCompactBackground())
        {
            // Don't spend the cooldown on a skipped collection. Give fades and
            // track transitions time to finish. Avoid polling exclusive playback.
            ScheduleBackgroundTrim(_player.ExclusiveActive ? interval : 5000);
            return;
        }

        // A blocking compaction can miss multiple 160 Hz lyric frames. Only
        // compact synchronously if the desktop has no active animation.
        if (DesktopLyricsActive && _desktopLyricsWindow?.IsRendering == true)
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
        else
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        _pendingImageRelease = 0;
        _lastBackgroundCollection = Environment.TickCount64;
        _backgroundHeapBaseline = GC.GetTotalMemory(false);
        _backgroundCommitBaseline = GC.GetGCMemoryInfo().TotalCommittedBytes;
        ScheduleBackgroundTrim(interval);
    }

    private void SuspendPlaybackVisuals()
    {
        _inkTimer.Stop();
        StopHdrRendering();
        ReleasePreferenceCache();
        _usageTimer?.Stop();
        StartIdleProbe();
        RefreshTrayState();
        // Keep warm caches during short Alt+Tab switches in Extreme.
        ScheduleBackgroundTrim(!_settings.AutoBackgroundSaver ? 25000 : _deepIdle ? 2500 : 5000);
        VisibleComments?.Suspend();
        AnimatePlaybackBars = false;
        _player.SetBackgroundMode(true, keepLyricTicks: DesktopLyricsActive);
        CancelLyricCue();
        _wordClock.Stop();
        StopWheelScrolling();
        // A hidden page has no scroll gesture to continue. Do not commit a
        // half-finished row/seek translation as a queued ScrollViewer offset.
        if (_browsingLyrics)
        {
            EndLyricBrowse(recenter: false);
            RefreshLyricDepth();
        }
        _lyricFollow.Clear();
        _rhythmTimer?.Stop();
        _queueWarmup?.Stop();
        _viewWarmup?.Stop();
        DropHiddenLyrics();
        EndQueueFill();
        _lastRhythmFrame = null;
        DetachAmbientClock();
        SetFlowPaused(true);
    }

    private void ResumePlaybackVisuals()
    {
        RefreshRestingInk(false);
        RefreshHdrHighlights();
        _backgroundTrim?.Stop();
        StopIdleProbe();
        RefreshTrayState();
        ApplyAmbientFrameRate(_settings.TargetFps);
        if (_isSettingsOpen) { RefreshProfile(); SyncUsageMeter(); }
        _pendingImageRelease = 0;
        _imageCache.SetBackgroundBudget(false);
        AsyncImage.ResumeArtwork();
        VisibleComments?.Resume();
        AnimatePlaybackBars = _player.IsPlaying;
        RestoreAmbientClock();
        SetFlowPaused(false);
        ReloadLyricsIfReleased();
        if (_isLyricsViewOpen)
        {
            // The page may have finished opening while occluded, before its
            // first clock existed. In that case there was no phase to restore.
            if (_ambientClock == null) SyncAmbientClock();
            if (!_lyricsBound && !_lyricsReleased) BindLyricsToVisualTree();
            if (_lyricsBound && _lyrics.Count > 0)
            {
                // Realign before SetBackgroundMode can send the first playback tick.
                // Restoring a window is neither an entrance nor a sequence of missed cues.
                _initialLyricPlacement = true;
                UpdateActiveLyric(LyricPlaybackPosition);
                if (_initialLyricPlacement) ScrollLyricToCenter(Math.Max(0, _activeLyricIndex));
            }
            StartCoverRhythm();
        }
        // 恢复时只采当前进度，不回放遮挡期间错过的帧。暂停或媒体键定位后也要更新。
        _player.SetBackgroundMode(false);
        if (!_player.IsPlaying && (_player.IsCurrentTrackLoaded || _pendingResumeTrack != null))
        {
            var duration = _pendingResumeTrack is { } pending
                ? TimeSpan.FromMilliseconds(pending.DurationMs) : _player.Duration;
            OnPositionUpdated(LyricPlaybackPosition, duration);
        }
        if (_isLyricsViewOpen) QueueLyricAlignment();
        else if (_queueRowsDirty) ScheduleQueueWarmup();
        QueueViewWarmup();
        if ((_artworkDeferred || BigCoverImage.Source == null) &&
            (_lyricsTarget ?? _pendingResumeTrack ?? _player.CurrentTrack) is TrackItem track)
            _ = LoadArtworkAndAmbientAsync(track, _playTrackCts?.Token ?? CancellationToken.None);
        else if (_lyricsCoverUpgradeDeferred)
            _ = UpgradeLyricsCoverAsync();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT rect, int size);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetExtendedStyle(IntPtr hwnd, int index);

    private static bool TryGetVisibleBounds(IntPtr hwnd, out RECT bounds)
    {
        // GetWindowRect 在高 DPI、最大化窗口下可能包括屏幕外的隐形调整边框。
        const int extendedFrameBounds = 9;
        return (DwmGetWindowAttribute(hwnd, extendedFrameBounds, out bounds, Marshal.SizeOf<RECT>()) == 0
            || GetWindowRect(hwnd, out bounds)) && bounds.Right > bounds.Left && bounds.Bottom > bounds.Top;
    }

    private static bool FullyCovers(RECT bounds, RECT cover) =>
        cover.Left <= bounds.Left && cover.Top <= bounds.Top &&
        cover.Right >= bounds.Right && cover.Bottom >= bounds.Bottom;

    private IntPtr GetCoveringWindow()
    {
        IntPtr mine = new WindowInteropHelper(this).Handle;
        IntPtr foreground = GetForegroundWindow();
        if (mine == IntPtr.Zero || foreground == IntPtr.Zero || foreground == mine ||
            GetWindowThreadProcessId(foreground, out uint pid) == 0 || pid == (uint)Environment.ProcessId)
            return IntPtr.Zero;

        int length = GetClassName(foreground, _fgClassBuf, _fgClassBuf.Length);
        var name = _fgClassBuf.AsSpan(0, length);
        if (name.SequenceEqual("Progman") || name.SequenceEqual("WorkerW") || name.SequenceEqual("Shell_TrayWnd"))
            return IntPtr.Zero;

        // 最大化、演示或游戏状态不能证明此窗口被盖住，尤其是多显示器环境。
        const int extendedStyle = -20, transparent = 0x20, layered = 0x80000;
        if (Topmost || (GetExtendedStyle(foreground, extendedStyle) & (transparent | layered)) != 0)
            return IntPtr.Zero;

        return TryGetVisibleBounds(mine, out var bounds) && TryGetVisibleBounds(foreground, out var cover)
            && FullyCovers(bounds, cover) ? foreground : IntPtr.Zero;
    }

    // Keep the playlist at its windowed layout even across minimize / tray restore in F11.
    private Visibility InactiveShellVisibility => IsLyricsFullscreen ? Visibility.Collapsed : Visibility.Hidden;

    private void UpdateLowPowerBackgroundState()
    {
        bool shouldSleep = WindowState == WindowState.Minimized || _isHiddenToTray;
        if (shouldSleep == _isInLowPowerBackground)
            return;

        if (!shouldSleep) ResumeGameGraphics();
        _isInLowPowerBackground = shouldSleep;
        if (shouldSleep) _freeListenClock?.Stop();
        else FreeListenResumed();
        if (IsDesktopLyricsEnabled) CheckDesktopVisibility();
        bool showDesktopLyrics = DesktopLyricsActive;

        if (shouldSleep)
        {
            ClosePlayerFlyouts();
            ObserveForegroundCover(IntPtr.Zero);
            _fullscreenWatchTimer.Stop();
            SuspendPlaybackVisuals();
            StopCoverRhythm();
            PauseAmbientMotion();

            // 最小化或隐藏时停用实时玻璃采样，遮挡状态不走这条路径。
            MainShellGrid.Visibility = InactiveShellVisibility;

            // Preserve the hot playlist when quick switching in Extreme.
            if (_settings.AutoBackgroundSaver) _playlistMemoryCache.Clear();
            ReleaseHiddenArtistVisuals();
            _albumBackdrops = null;
            // SuspendPlaybackVisuals already detached the home drift clocks.
            // Keep the saved phases for restore, even when lyrics are in front.
            ReleaseLiquidGlassSnapshots();
            BigCoverPrevImage.Source = null;
            BigCoverImage.Source = null;
            LyricsMeshPrevImage.Source = null;
            LyricsMeshImage1.Source = null;
            LyricsMeshImage2.Source = null;
            if (showDesktopLyrics)
                ShowDesktopLyricsWindow();
            else if (!_desktopWaitingForLyrics)
                ReleaseLyricsCache();
        }
        else
        {
            MainShellGrid.Visibility = _isLyricsViewOpen ? InactiveShellVisibility : Visibility.Visible;
            if (showDesktopLyrics && _desktopLyricsWindow?.IsVisible == true)
                _desktopLyricsWindow.EnsureTopmostNoActivate();
            UpdateFullscreenProportions();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateGlassBackdropRects);
            if (_artworkDeferred) _lastCoverSourceForGlass = null;
            UpdateBackgroundLayer(force: true);
            ResumeAmbientMotion();
            _fullscreenWatchTimer.Start();
            ResumePlaybackVisuals();
        }
    }

    private bool IsDesktopLyricsEnabled => _settings.DesktopLyricsOnMinimize == true;

    private void DesktopLyricsToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        SetDesktopLyricsEnabled(!IsDesktopLyricsEnabled, showToast: true);
    }

    private void SetDesktopLyricsEnabled(bool enabled, bool showToast)
    {
        _settings.DesktopLyricsOnMinimize = enabled;
        if (!enabled) _desktopRevealUntil = 0;
        CheckDesktopVisibility();
        AppSettingsService.SaveAsync(_settings);

        if (DesktopLyricsActive)
        {
            ShowDesktopLyricsWindow();
            CheckDesktopVisibility(); // Apply the current foreground before the first poll.
            if (PlaybackVisualsSuspended)
                _player.SetBackgroundMode(true, keepLyricTicks: true);
        }
        else
        {
            HideDesktopLyricsWindow();
            if (PlaybackVisualsSuspended)
                _player.SetBackgroundMode(true, keepLyricTicks: false);
        }

        UpdateDesktopLyricsToggleVisual();
        if (showToast)
        {
            ShowToast(!enabled ? "已关闭桌面歌词" : _deskSuppressed
                ? "桌面歌词已开启，当前按设置隐藏，可从托盘找回"
                : "已开启桌面歌词");
        }
    }


    private void DesktopLyricsLockBtn_Click(object sender, RoutedEventArgs e)
    {
        SetDesktopLocked(!_settings.DesktopLyrics.Locked);
        ShowToast(_settings.DesktopLyrics.Locked ? "已锁定，悬停歌词约 0.7 秒显示解锁按钮" : "桌面歌词已解锁");
    }

    private void UpdateDesktopLyricsToggleVisual()
    {
        if (DesktopLyricsToggleBtn == null || DesktopLocked == null) return;
        DesktopLyricsLockBtn.Visibility = IsDesktopLyricsEnabled ? Visibility.Visible : Visibility.Collapsed;
        DesktopLyricsLockText.Text = _settings.DesktopLyrics.Locked ? "解锁桌面歌词" : "锁定桌面歌词";
        SyncDesktopControls(IsDesktopLyricsEnabled, _settings.DesktopLyrics.Locked);
    }

    private void ShowDesktopLyricsWindow()
    {
        if (!DesktopLyricsActive) return;
        if (_desktopLyricsWindow != null && _desktopLyricsWindow.IsVisible)
        {
            _desktopLyricsWindow.EnsureTopmostNoActivate();
            return;
        }

        var window = EnsureDesktopLyricsWindow();
        window.SetPlayState(TransportWantsPlay);
        window.SetAlbumColor(_desktopAlbumColor);
        ReloadLyricsIfReleased();

        // Prime the correct cue before Show can draw the prior, hidden frame.
        SyncDesktopLyricsContent(reloadList: true);
        window.Show();
        window.EnsureTopmostNoActivate();
        _ = RefreshDesktopAlbumColorAsync();
    }

    // The editor can configure a disabled layout without showing or starting its renderer.
    private DesktopLyricsWindow EnsureDesktopLyricsWindow()
    {
        if (_desktopLyricsWindow == null)
        {
            _desktopLyricsWindow = new DesktopLyricsWindow();
            _desktopLyricsWindow.Closed += DesktopLyricsWindow_Closed;
            if (DesktopEditorHost.Content != null)
                _desktopLyricsWindow.FocusEmbeddedPreferences = FocusDesktopEditor;
            _desktopLyricsWindow.ApplyOptions(_settings.DesktopLyrics);
            _desktopLyricsWindow.ApplyPin(_settings.PinDesktopLyrics);
            _desktopLyricsWindow.PinRequested += () =>
            {
                PinLyricsBox.IsChecked = !_settings.PinDesktopLyrics;
                DesktopPreference_Click(this, new RoutedEventArgs());
            };
            ApplyDesktopFont(_desktopLyricsWindow);
            _desktopLyricsWindow.PrevRequested += () => PrevBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.PlayPauseRequested += () => PlayPauseBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.NextRequested += () => NextBtn_Click(this, new RoutedEventArgs());
            _desktopLyricsWindow.OptionsChanged += DesktopLyricsOptionsChanged;
            _desktopLyricsWindow.RestoreMainRequested += () =>
            {
                RestoreFromTray();
                if (_desktopLyricsWindow?.IsVisible == true)
                    _desktopLyricsWindow.EnsureTopmostNoActivate();
            };
            _desktopLyricsWindow.HideRequested += () =>
            {
                SetDesktopLyricsEnabled(false, showToast: false);
            };
            _desktopLyricsWindow.ConfigChanged += cfg =>
            {
                _settings.DesktopLyricsStyle = cfg.Style;
                _settings.DesktopLyricsFontSize = cfg.ClassicFontSize;
                _settings.DesktopLyricsImmersiveFontSize = cfg.ImmersiveFontSize;
                _settings.DesktopLyricsOpacity = cfg.Opacity;
                _settings.DesktopLyricsWidth = cfg.ClassicWidth;
                _settings.DesktopLyricsHeight = cfg.ClassicHeight;
                _settings.DesktopLyricsImmersiveWidth = cfg.ImmersiveWidth;
                _settings.DesktopLyricsImmersiveHeight = cfg.ImmersiveHeight;
                _settings.DesktopLyricsLeft = cfg.Left;
                _settings.DesktopLyricsTop = cfg.Top;
                ScheduleDesktopSettingsSave();
            };
            _desktopLyricsWindow.ApplySavedConfig(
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
                _settings.DesktopLyricsClickThrough);
        }
        return _desktopLyricsWindow;
    }

    private void HideDesktopLyricsWindow()
    {
        if (_desktopLyricsWindow != null && _desktopLyricsWindow.IsVisible)
            _desktopLyricsWindow.Hide();
    }

    private void SyncSidebarPlaylistGroups()
    {
        if (_creationSource != _activeSource) CreatePlaylistEditor.Visibility = Visibility.Collapsed;
        _likedPlaylist = _userPlaylists.FirstOrDefault(IsLikes);
        _ = LoadImportCountsAsync(_userPlaylists.Where(p => p.IsMine).ToArray());
        UpdateLikedSongsShortcut();
        _createdPlaylists.Clear();
        _favPlaylists.Clear();
        foreach (var p in _userPlaylists)
        {
            if (IsLikes(p)) continue;
            if (p.IsMine) _createdPlaylists.Add(p);
            else _favPlaylists.Add(p);
        }
        CreatedCountText.Text = _createdPlaylists.Count > 0 ? $"({_createdPlaylists.Count})" : string.Empty;
        FavCountText.Text = _favPlaylists.Count > 0 ? $"({_favPlaylists.Count})" : string.Empty;
        FavPlaylistsSection.Visibility = _favPlaylists.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SyncSidebarAlbumGroup()
    {
        AlbumsCountText.Text = _collectedAlbums.Count > 0 ? $"({_collectedAlbums.Count})" : string.Empty;
        FavAlbumsSection.Visibility = _collectedAlbums.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool _createdGroupOpen = true;
    private bool _favGroupOpen = true;
    private bool _albumsGroupOpen = true;

    private void ToggleCreatedHeader_Click(object sender, RoutedEventArgs e)
        => ToggleSidebarGroup(CreatedPlaylistsHost, CreatedPlaylistsTranslate, CreatedChevronRotate, ref _createdGroupOpen);

    private void ToggleFavHeader_Click(object sender, RoutedEventArgs e)
        => ToggleSidebarGroup(FavPlaylistsHost, FavPlaylistsTranslate, FavChevronRotate, ref _favGroupOpen);

    private void ToggleAlbumsHeader_Click(object sender, RoutedEventArgs e)
        => ToggleSidebarGroup(FavAlbumsHost, FavAlbumsTranslate, AlbumsChevronRotate, ref _albumsGroupOpen);

    /// <summary>侧边栏歌单/专辑分组的平滑手风琴展开与收起动画（高度 + 透明 + 微位移 + 箭头旋转）。</summary>
    private static void ToggleSidebarGroup(Border host, TranslateTransform slide, RotateTransform chevronRotate, ref bool isOpen)
    {
        isOpen = !isOpen;
        bool opening = isOpen;

        var ease = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseInOut };
        var heightDur = TimeSpan.FromMilliseconds(opening ? 240 : 210);
        var fadeDur = TimeSpan.FromMilliseconds(opening ? 210 : 165);
        var rotDur = TimeSpan.FromMilliseconds(200);

        chevronRotate.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(opening ? 0.0 : -90.0, rotDur) { EasingFunction = ease });

        if (opening)
        {
            host.BeginAnimation(MaxHeightProperty, null);
            host.MaxHeight = double.PositiveInfinity;
            host.Visibility = Visibility.Visible;

            double availW = host.ActualWidth > 10 ? host.ActualWidth : 236;
            host.Measure(new Size(availW, double.PositiveInfinity));
            double targetH = Math.Max(host.DesiredSize.Height, 1.0);
            double startH = host.ActualHeight > 0 && host.ActualHeight < targetH ? host.ActualHeight : 0.0;

            var heightAnim = new DoubleAnimation(startH, targetH, heightDur) { EasingFunction = ease };
            heightAnim.Completed += (_, _) =>
            {
                if (host.Visibility == Visibility.Visible && host.Opacity > 0.5)
                {
                    host.BeginAnimation(MaxHeightProperty, null);
                    host.MaxHeight = double.PositiveInfinity;
                }
            };
            host.BeginAnimation(MaxHeightProperty, heightAnim);
            host.BeginAnimation(OpacityProperty, new DoubleAnimation(host.Opacity < 0.9 ? host.Opacity : 0.0, 1.0, fadeDur) { EasingFunction = ease });
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-6.0, 0.0, fadeDur) { EasingFunction = ease });
        }
        else
        {
            double startH = host.ActualHeight > 0 ? host.ActualHeight : host.DesiredSize.Height;
            var heightAnim = new DoubleAnimation(startH, 0.0, heightDur) { EasingFunction = ease };
            heightAnim.Completed += (_, _) =>
            {
                if (host.Opacity <= 0.05)
                {
                    host.Visibility = Visibility.Collapsed;
                }
            };
            host.BeginAnimation(MaxHeightProperty, heightAnim);
            host.BeginAnimation(OpacityProperty, new DoubleAnimation(host.Opacity, 0.0, fadeDur) { EasingFunction = ease });
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0.0, -6.0, fadeDur) { EasingFunction = ease });
        }
    }

    private async void FavPlaylistsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingPlaylistSelection) return;
        if (FavPlaylistsList.SelectedItem is PlaylistItem pl)
        {
            _syncingPlaylistSelection = true;
            try
            {
                UserPlaylistsList.SelectedItem = null;
                FavAlbumsList.SelectedItem = null;
            }
            finally { _syncingPlaylistSelection = false; }
            await OpenPlaylistAsync(pl);
        }
    }

    private async void FavAlbumsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FavAlbumsList.SelectedItem is AlbumItem album)
        {
            UserPlaylistsList.SelectedItem = null;
            FavPlaylistsList.SelectedItem = null;
            await OpenAlbumAsync(album);
        }
    }

    // The centered player can move without resizing. Its own grid spacer changes
    // size after arrange, when the actual source coordinates are available.
    private void PlayerGlassLayout_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        SyncPlayerGlass();
    }

    private void SyncPlayerGlass()
    {
        if (PlayerPillGlassClipHost == null || !PlayerPillGlassClipHost.IsVisible) return;
        SyncPanelGlass(PlayerPillGlassClipHost, PlayerPillGlassClip, PillAmbient);
        // Use the inner bounds plus the blur margin even when the live rectangle
        // is being re-enabled and has not yet been arranged.
        SyncSceneRegion(PlayerPillGlassClipHost, PlayerPillLiveBrush, 20.0);
        if (_pillRefractionEffect != null && TopPlayerBarBorder != null && TopPlayerBarBorder.ActualWidth > 1 && TopPlayerBarBorder.ActualHeight > 1)
        {
            var ctrlSize = new Point(TopPlayerBarBorder.ActualWidth, TopPlayerBarBorder.ActualHeight);
            if (_pillRefractionEffect.ControlSize != ctrlSize)
                _pillRefractionEffect.ControlSize = ctrlSize;
        }
    }

    private void FloatingGlass_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isSidebarAnimating)
            return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateGlassBackdropRects);
    }

    private void DailyBannerClipHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DailyBannerClip != null && e.NewSize.Width > 0 && e.NewSize.Height > 0)
            DailyBannerClip.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateFullscreenProportions();
        UpdateTopBarCompactLayout();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateGlassBackdropRects);
    }

    private System.Windows.Media.Imaging.BitmapSource? _lastCoverSourceForGlass;
    private LiquidGlassRefractionEffect? _pillRefractionEffect;
    private int _glassRenderGeneration;

    private bool IsCurrentThemeLight => Look.Mode == "Light" || Look.Mode == "System" && _systemLight;
    private string NormalizedGlassIntensity => Look.Glass switch
    {
        "Off" => "Off",
        "High" or "Strong" => "High",
        _ => "Standard"
    };

    private System.Windows.Media.Effects.BlurEffect? _pillLiveBlurEffect;
    private System.Windows.Media.Effects.BlurEffect? _sidebarLiveBlurEffect;

    // Playback glass follows the user's material setting for the entire sidebar transition.
    private void SetPlayerLiveGlassActive(bool active)
    {
        if (active)
        {
            _pillLiveBlurEffect ??= new System.Windows.Media.Effects.BlurEffect { Radius = GlassBlurRadius(5.5), RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance };
            _pillRefractionEffect ??= new LiquidGlassRefractionEffect
            {
                CornerRadius = 28.0,
                BevelWidth = 5.0,
                RefractionStrength = 0.017,
                ChromaticAberration = 0.002
            };

            if (PlayerPillLiveBrush != null) PlayerPillLiveBrush.Visual = MainViewportLayer;
            if (PlayerPillLiveBackdrop != null)
            {
                PlayerPillLiveBackdrop.Effect = _pillLiveBlurEffect;
                PlayerPillLiveBackdrop.Visibility = Visibility.Visible;
            }
            if (PlayerPillLiveRefractHost != null)
            {
                if (TopPlayerBarBorder != null && TopPlayerBarBorder.ActualWidth > 1 && TopPlayerBarBorder.ActualHeight > 1)
                    _pillRefractionEffect.ControlSize = new Point(TopPlayerBarBorder.ActualWidth, TopPlayerBarBorder.ActualHeight);
                PlayerPillLiveRefractHost.Effect = _pillRefractionEffect;
            }
        }
        else
        {
            if (PlayerPillLiveBrush != null) PlayerPillLiveBrush.Visual = null;
            if (PlayerPillLiveBackdrop != null)
            {
                PlayerPillLiveBackdrop.Effect = null;
                PlayerPillLiveBackdrop.Visibility = Visibility.Collapsed;
            }
            if (PlayerPillLiveRefractHost != null) PlayerPillLiveRefractHost.Effect = null;
        }
    }

    private void SetSidebarLiveGlassActive(bool active)
    {
        if (active)
        {
            _sidebarLiveBlurEffect ??= new System.Windows.Media.Effects.BlurEffect { Radius = GlassBlurRadius(7), RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance };
            if (SidebarLiveBrush != null) SidebarLiveBrush.Visual = MainViewportLayer;
            if (SidebarLiveBackdrop != null)
            {
                SidebarLiveBackdrop.Effect = _sidebarLiveBlurEffect;
                SidebarLiveBackdrop.Visibility = Visibility.Visible;
            }
        }
        else
        {
            if (SidebarLiveBrush != null) SidebarLiveBrush.Visual = null;
            if (SidebarLiveBackdrop != null)
            {
                SidebarLiveBackdrop.Effect = null;
                SidebarLiveBackdrop.Visibility = Visibility.Collapsed;
            }
        }
    }

    /// <summary>
    /// 同步所有液态毛玻璃面板坐标：
    /// 1) 侧边栏、窄栏、底栏、搜索框、待播清单与设置弹窗使用相对 RootGrid 的归一化 Viewbox 裁剪（零实时模糊）；
    /// 2) 底部悬浮播放胶囊与侧边栏同步实时采样背后 MainViewportLayer 滚动内容。
    /// </summary>
    private void UpdateGlassBackdropRects()
    {
        try
        {
            double rootW = RootGrid?.ActualWidth ?? 0;
            double rootH = RootGrid?.ActualHeight ?? 0;
            if (rootW <= 1 || rootH <= 1)
                return;

            SyncPanelGlass(SidebarGlassClipHost, SidebarGlassClip);
            SyncPlayerGlass();
            SyncPanelGlass(SettingsGlassClipHost, SettingsGlassClip, SettingsAmbient, SettingsBackdrop);
            SyncPanelGlass(QueueGlassClipHost, QueueGlassClip, QueueAmbient, QueueBackdrop);
            SyncSceneRegion(QueueBackdrop, QueueScene, 19);
            if (RoamPrompt.IsVisible) SyncDialogGlass();
            if (TopRightControlsBorder.IsVisible)
                SetAmbientRegion(WindowButtonsAmbient, new Rect(TopRightControlsBorder.TranslatePoint(new Point(), RootGrid), TopRightControlsBorder.RenderSize));

            SyncLiveViewportGlassBrush(UnifiedSidebar, SidebarLiveBackdrop, SidebarLiveBrush, pad: 24.0);
        }
        catch { }
    }

    // Only the aperture moves. Cancel the parent's translation in the source
    // layer using the SAME WPF transform, including during clock animations.
    // The extra strip in XAML covers the gap to the window edge as it slides.
    private static void PinGlassBackdrop(UIElement source, TranslateTransform travel)
    {
        var reverse = new ScaleTransform(-1, -1);
        reverse.Freeze();
        source.RenderTransform = new TransformGroup { Children = { reverse, travel, reverse } };
    }

    private void SyncDialogGlass()
    {
        SyncPanelGlass(RoamGlass, RoamClip, RoamAmbient, RoamBackdrop);
        SyncSceneRegion(RoamBackdrop, RoamScene, 25);
    }

    // Sample only the viewport behind a floating surface, never its own contents.
    private void SyncSceneRegion(FrameworkElement host, VisualBrush brush, double pad)
    {
        if (brush.Visual == null || !host.IsVisible || host.ActualWidth < 1 || host.ActualHeight < 1) return;
        var origin = host.TranslatePoint(new Point(), MainViewportLayer);
        origin.Offset(-pad, -pad);
        var bounds = new Rect(origin.X, origin.Y, host.ActualWidth + pad * 2, host.ActualHeight + pad * 2);
        if (brush.Viewbox != bounds) brush.Viewbox = bounds;
    }

    private void SyncLiveViewportGlassBrush(FrameworkElement? panel, UIElement? liveBackdrop, VisualBrush? liveBrush, double pad = 24.0)
    {
        if (panel == null || !panel.IsVisible)
            return;
        double pw = panel.ActualWidth;
        double ph = panel.ActualHeight;
        if (double.IsNaN(pw) || double.IsInfinity(pw) || pw <= 1 ||
            double.IsNaN(ph) || double.IsInfinity(ph) || ph <= 1)
            return;
        if (liveBackdrop == null || liveBackdrop.Visibility != Visibility.Visible || liveBrush == null)
            return;
        if (MainViewportLayer == null)
            return;
        double vw = MainViewportLayer.ActualWidth;
        double vh = MainViewportLayer.ActualHeight;
        if (double.IsNaN(vw) || double.IsInfinity(vw) || vw <= 1 ||
            double.IsNaN(vh) || double.IsInfinity(vh) || vh <= 1)
            return;

        Point p = panel.TranslatePoint(new Point(0, 0), MainViewportLayer);
        if (double.IsNaN(p.X) || double.IsInfinity(p.X) || double.IsNaN(p.Y) || double.IsInfinity(p.Y))
            return;

        var vb = new Rect(p.X - pad, p.Y - pad, pw + pad * 2, ph + pad * 2);
        if (vb.Width <= 0 || vb.Height <= 0 || double.IsNaN(vb.Width) || double.IsNaN(vb.Height))
            return;

        if (liveBrush.Viewbox != vb)
            liveBrush.Viewbox = vb;
    }

    private void SyncPanelGlass(FrameworkElement host, RectangleGeometry clip,
        VisualBrush? ambient = null, FrameworkElement? backdrop = null)
    {
        if (!host.IsVisible || host.ActualWidth <= 1 || host.ActualHeight <= 1) return;
        var bounds = new Rect(host.RenderSize);
        if (clip.Rect != bounds) clip.Rect = bounds;
        if (ambient?.Visual == null) return;

        var source = backdrop ?? host;
        var origin = source.TranslatePoint(new Point(), RootGrid);
        var region = new Rect(origin, source.RenderSize);
        if (backdrop == null) SetAmbientRegion(ambient, region);
        // A pinned source extends past the window edge. Clamping its viewbox
        // would offset the whole layer by the extra strip on that side.
        else if (ambient.Viewbox != region) ambient.Viewbox = region;
    }

    // Only the rim carries highlights. A constant low-opacity center preserves
    // the color and geometry behind each lens, independent of its aspect ratio.
    private void ApplyGlassMaterialStyling()
    {
        if (SidebarGlassTint == null || PlayerPillGlassTint == null) return;

        bool off = NormalizedGlassIntensity == "Off";
        bool clear = NormalizedGlassIntensity == "High";
        bool light = IsCurrentThemeLight;
        Color surface = light ? Colors.White : Look.Graphite ? Color.FromRgb(27, 27, 32) : Color.FromRgb(14, 14, 16);
        if (!off && Look.Tint != "Neutral")
            surface = Mix(surface, Look.Tint == "Accent" ? ReadableAccent(Look.Accent, light) : _lastCoverPalette.Primary, .17);
        SolidColorBrush Tint(byte high, byte standard)
        {
            double baseline = clear ? high : standard;
            double alpha = Look.Transparency < 65
                ? 255 - (255 - baseline) * Look.Transparency / 65.0
                : baseline * (100 - Look.Transparency) / 35.0;
            return FreezeBrush(WithAlpha(surface, off ? 255 : (int)Math.Round(alpha)));
        }
        var outline = (Brush)FindResource("ThemeBorderBrush");
        var rim = off ? outline : GlassEdge("GlassRim");
        var glass = new ResourceDictionary();
        glass["GlassDitherVisibility"] = off || Look.Blur == 0 ? Visibility.Collapsed : Visibility.Visible;
        glass["GlassLensEdge"] = rim;
        glass["GlassReturnEdge"] = off ? Brushes.Transparent : GlassEdge("GlassReturn");
        glass["GlassLensFace"] = off ? FindResource("ThemeHoverBrush")
            : FreezeBrush(Color.FromArgb(clear ? (byte)14 : (byte)22, 255, 255, 255));
        glass["GlassDetailText"] = FreezeBrush(light ? Color.FromRgb(68, 67, 74) : Color.FromRgb(204, 204, 211));
        glass["GlassActionTrack"] = off ? FindResource("ThemeHoverBrush")
            : FreezeBrush(light ? Color.FromArgb(10, 0, 0, 0) : Color.FromArgb(12, 255, 255, 255));
        glass["RoamTint"] = light ? Tint(96, 125) : Tint(112, 140);
        glass["GlassPopupTint"] = light ? Tint(28, 51) : Tint(55, 86);
        glass["GlassSettingsGroup"] = off ? FindResource("ThemeSettingsCardBrush") : light ? Tint(36, 62) : Tint(46, 75);
        glass["GlassSettingsTile"] = off ? FindResource("ThemeSettingsBgBrush") : light ? Tint(40, 67) : Tint(60, 85);

        ReplacePalette(Resources, "GlassDitherVisibility", glass);
        SetSidebarLensMaterial(off, clear);
        SetPlayerLiveGlassActive(clear);
        SetSidebarLiveGlassActive(clear);
        SetGlassLayersVisible(!off);
        if (_pillLiveBlurEffect is { IsFrozen: false }) _pillLiveBlurEffect.Radius = GlassBlurRadius(5.5);
        if (_sidebarLiveBlurEffect is { IsFrozen: false }) _sidebarLiveBlurEffect.Radius = GlassBlurRadius(7);
        SetGlassBlur(QueueBehind, 14);
        SetGlassBlur(RoamBehind, 21);
        SetGlassBlur(SongMenuFrost, 8.5);
        UnifiedSidebar.BorderBrush = off ? outline : GlassEdge("GlassPanelRim");
        SettingsCardBorder.BorderBrush = off ? outline : GlassEdge("GlassPanelRim");
        TopPlayerBarBorder.BorderBrush = SearchBarBorder.BorderBrush = TopRightControlsBorder.BorderBrush = rim;
        WindowButtonsAmbient.Visual = off ? null : ShellAmbientHost;
        TopRightControlsBorder.Background = light ? Tint(20, 36) : Tint(36, 54);
        SidebarGlassTint.Background = light ? Tint(10, 24) : Tint(28, 49);
        SearchGlassTint.Background = light ? Tint(18, 31) : Tint(30, 49);

        // Denser text and artwork need a little more separation than the buttons.
        PlayerPillGlassTint.Background = light ? Tint(48, 71) : Tint(74, 100);
        QueueGlassTint.Background = light ? Tint(41, 65) : Tint(67, 96);
        QueueBehind.Opacity = clear ? 0.65 : 0.46;
        // Cover untouched glyphs beneath the panel. Only the softened viewport
        // should show through the glass, otherwise titles appear twice.
        QueueAmbient.Opacity = off ? 0 : 1;
        QueueShade.Background = FreezeBrush(Color.FromArgb(off ? (byte)72 : (byte)36, 6, 6, 12));
        QueuePanel.BorderBrush = rim;
        QueueScene.Visual = !off && QueueOverlay.IsVisible ? MainViewportLayer : null;
        // Keep the glass visible, but protect contrast when the backdrop is
        // still showing a bright frame during a dark-theme preview.
        var sheet = light ? Tint(67, 94) : Tint(98, 128);
        int minOpacity = light ? 150 : 176;
        SettingsGlassTint.Background = sheet.Color.A < minOpacity
            ? FreezeBrush(WithAlpha(sheet.Color, minOpacity)) : sheet;
        PlayerPillShadowEffect.Opacity = light ? 0.12 : 0.26;
        PlayerPillShadowEffect.Color = Colors.Black;
        if (!off) UpdateGlassBackdropRects();
    }

    // Match the ambient layer in device-independent coordinates. Clamping the
    // origin instead of squeezing the viewbox avoids stretching near edges.
    // A Popup has its own HWND. Its first render may lack a cross-window VisualBrush.
    // Share the gradient and album bitmaps directly so text is legible even before
    // the optional live reflection is available. No screen capture or extra blur.
    private DrawingGroup CreatePopupBackdrop()
    {
        var bounds = new RectangleGeometry(new Rect(RootGrid.RenderSize));
        bounds.Freeze();
        var background = new DrawingGroup();
        background.Children.Add(new GeometryDrawing(ShellAmbientBase.Background, null, bounds));
        if (!ShellAmbientSurfaceHost.IsVisible) return background;

        var surface = new DrawingGroup();
        BindingOperations.SetBinding(surface, DrawingGroup.OpacityProperty,
            new Binding(nameof(Opacity)) { Source = ShellAmbientSurfaceHost, Mode = BindingMode.OneWay });
        foreach (var layer in new[] { ShellAmbientGlassPrev, ShellAmbientGlassCurr })
        {
            var image = new ImageBrush { Stretch = Stretch.Fill };
            BindingOperations.SetBinding(image, ImageBrush.ImageSourceProperty,
                new Binding(nameof(Image.Source)) { Source = layer, Mode = BindingMode.OneWay });
            BindingOperations.SetBinding(image, Brush.OpacityProperty,
                new Binding(nameof(Opacity)) { Source = layer, Mode = BindingMode.OneWay });
            surface.Children.Add(new GeometryDrawing(image, null, bounds));
        }
        background.Children.Add(surface);
        return background;
    }

    private void SetAmbientRegion(TileBrush brush, Rect region)
    {
        if (region.Width < 1 || region.Height < 1) return;
        region.X = Math.Clamp(region.X, 0, Math.Max(0, RootGrid.ActualWidth - region.Width));
        region.Y = Math.Clamp(region.Y, 0, Math.Max(0, RootGrid.ActualHeight - region.Height));
        if (brush.Viewbox != region) brush.Viewbox = region;
    }

    private void AmbientPopup_Opened(object sender, EventArgs e)
    {
        if (NormalizedGlassIntensity == "Off" || !ShellAmbientHost.IsVisible) return;
        SuggestAmbient.Drawing = CreatePopupBackdrop();
        SearchSuggestTranslate.Changed += SearchTravelChanged;
        SyncPopupRegion(SearchSuggestCard, SuggestAmbient);
    }

    private void SearchTravelChanged(object? sender, EventArgs e)
    {
        if (SearchSuggestPopup.IsOpen && SearchSuggestCard.IsVisible && IsVisible)
            SyncPopupRegion(SearchSuggestCard, SuggestAmbient);
    }

    private void SyncPopupRegion(FrameworkElement card, DrawingBrush brush)
    {
        var origin = RootGrid.PointFromScreen(card.PointToScreen(new Point()));
        var corner = RootGrid.PointFromScreen(card.PointToScreen(new Point(card.ActualWidth, card.ActualHeight)));
        SetAmbientRegion(brush, new Rect(origin, corner));
    }

    private void AmbientPopup_Closed(object sender, EventArgs e)
    {
        SearchSuggestTranslate.Changed -= SearchTravelChanged;
        SuggestAmbient.Drawing = null;
    }

    private void SetGlassLayersVisible(bool visible)
    {
        var vis = visible ? Visibility.Visible : Visibility.Collapsed;
        SidebarTopHighlight.Visibility = vis;
        PillAmbient.Visual = QueueAmbient.Visual = SettingsAmbient.Visual = visible ? ShellAmbientHost : null;
    }

    private void ReleaseLiquidGlassSnapshots()
    {
        Interlocked.Increment(ref _glassRenderGeneration);
        if (ShellAmbientGlassPrev != null) ShellAmbientGlassPrev.Source = null;
        if (ShellAmbientGlassCurr != null) ShellAmbientGlassCurr.Source = null;
    }

    /// <summary>切歌或切换主题/玻璃强度时后台异步生成 3 档 480×270 冻结快照，并执行 350ms 双图层交叉淡入淡出。</summary>
    private async Task RefreshLiquidGlassSnapshotsAsync(CancellationToken ct = default)
    {
        if (_isInLowPowerBackground)
            return;

        var look = Look;
        if (look.Background is not ("Flow" or "Diffuse" or "Artwork") || look.Strength == 0) return;
        int gen = Interlocked.Increment(ref _glassRenderGeneration);
        var cover = look.Background is "Flow" or "Artwork" ? _lastCoverSourceForGlass : null;
        var palette = _lastCoverPalette;
        if (look.Background == "Diffuse")
            palette = new AmbientPalette { Primary = palette.Primary, Secondary = palette.Primary,
                Accent = palette.Primary, DeepBase = palette.DeepBase };
        bool light = IsCurrentThemeLight;
        System.Windows.Media.Imaging.BitmapSource? surface;
        try
        {
            surface = await Task.Run(() => LiquidGlassService.GenerateSurface(cover, palette, light,
                "Standard", look.Saturation / 100f, artworkOnly: look.Background == "Artwork"), ct);
        }
        catch (OperationCanceledException) { return; }
        catch { return; }
        if (surface == null || ct.IsCancellationRequested || gen != _glassRenderGeneration || _isInLowPowerBackground) return;
        double shellOpacity = BackgroundOpacity;
        CrossfadeShellAmbientImage(surface, shellOpacity, gen);
        UpdateGlassBackdropRects();
    }

    private void CrossfadeShellAmbientImage(System.Windows.Media.Imaging.BitmapSource newBmp, double targetOpacity, int gen)
    {
        if (ShellAmbientSurfaceHost == null || ShellAmbientGlassPrev == null || ShellAmbientGlassCurr == null) return;

        // 外层容器统一承载目标不透明度；内部 Prev 永远为 1.0，Curr 仅单向 0.0 -> 1.0 淡入，数学上 0% 透底闪烁！
        ShellAmbientSurfaceHost.Opacity = targetOpacity;

        var baseSource = (ShellAmbientGlassCurr.Opacity > 0.5 && ShellAmbientGlassCurr.Source != null)
            ? ShellAmbientGlassCurr.Source
            : (ShellAmbientGlassPrev.Source ?? ShellAmbientGlassCurr.Source);
        ShellAmbientGlassPrev.BeginAnimation(OpacityProperty, null);
        ShellAmbientGlassCurr.BeginAnimation(OpacityProperty, null);

        if (baseSource != null)
        {
            ShellAmbientGlassPrev.Source = baseSource;
            ShellAmbientGlassPrev.Opacity = 1.0;
            ShellAmbientGlassCurr.Source = newBmp;
            ShellAmbientGlassCurr.Opacity = 0.0;

            var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(Look.Transition)) { EasingFunction = SharedEaseOutCubic };
            fadeIn.Completed += (_, _) =>
            {
                if (gen != _glassRenderGeneration)
                    return;
                ShellAmbientGlassPrev.Source = newBmp;
                ShellAmbientGlassPrev.Opacity = 1.0;
                ShellAmbientGlassCurr.BeginAnimation(OpacityProperty, null);
                ShellAmbientGlassCurr.Opacity = 0.0;
            };
            ShellAmbientGlassCurr.BeginAnimation(OpacityProperty, fadeIn);
        }
        else
        {
            ShellAmbientGlassPrev.Source = newBmp;
            ShellAmbientGlassPrev.Opacity = 1.0;
            ShellAmbientGlassCurr.Opacity = 0.0;
            ShellAmbientSurfaceHost.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.0, targetOpacity, TimeSpan.FromMilliseconds(320)) { EasingFunction = SharedEaseOutCubic });
        }
    }

    private void UpdateGlassIntensityVisuals()
    {
        if (GlassOptOff == null || GlassOptStandard == null || GlassOptStrong == null) return;
        var activeBg = Application.Current.Resources["ThemeAccentBrush"] as Brush ?? BrushNeteaseRed;
        var normalFg = Application.Current.Resources["ThemeTextSecondary"] as Brush ?? Brushes.Gray;
        string mode = NormalizedGlassIntensity;

        (Button Btn, string Key)[] opts =
        [
            (GlassOptOff, "Off"),
            (GlassOptStandard, "Standard"),
            (GlassOptStrong, "High")
        ];
        foreach (var (btn, key) in opts)
        {
            bool active = mode == key;
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.Foreground = active ? (Brush)FindResource("ThemeAccentInk") : normalFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void GlassIntensity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string intensity)
        {
            string normalized = intensity is "Off" or "High" ? intensity : "Standard";
            if (string.Equals(NormalizedGlassIntensity, normalized, StringComparison.OrdinalIgnoreCase) && _settings.GlassQualityUserCustomized)
                return;

            ChangeLook(Look with { Glass = normalized });
        }
    }

    private void UpdateTopBarCompactLayout()
    {
        // Give the reclaimed horizontal space to the song and seek rail.
        TopPlayerBarHost.Width = Math.Clamp(ActualWidth - 328, 600, 812);
        // At the minimum width the expanded sidebar leaves room for the original
        // 600-DIP pill only. Reclaim spacing instead of clipping either end.
        double gap = TopPlayerBarHost.Width < 620 ? 2 : 8;
        LyricsEntry.Margin = new Thickness(gap, 0, gap, 0);
        // Reserve a few pixels for layout rounding at fractional monitor scales.
        double inset = TopPlayerBarHost.Width < 632 ? 10 : 14;
        NormalPlayerControls.Margin = new Thickness(inset, 0, inset, 0);
        // Keep a full-size quality badge and reserve the seek rail at 920 DIP.
        double actionWidth = 32 - Math.Clamp((680 - TopPlayerBarHost.Width) / 20, 0, 4);
        foreach (Button action in MiniActions.Children)
            action.Width = action == MiniQualityBadge ? actionWidth + 8 : actionWidth;
    }

    private double LyricsToolbarClearance => ImmersiveTopBar.Margin.Top + ImmersiveTopBar.Height + 4;

    private void UpdateFullscreenProportions()
    {
        // Scale immersive lyrics artwork proportionally on large/fullscreen displays
        double coverSize = Math.Clamp(Math.Min(ActualWidth * 0.28, ActualHeight * 0.46), 280, 440);
        // The title can wrap. Keep the controls independent of a last-moment cover
        // reduction so measuring the controls cannot feed back into their own width.
        ImmersiveTransportPanel.MaxWidth = coverSize + 6;
        double pageHeight = ImmersiveContentGrid.ActualHeight;
        double controls = ImmersiveControlsPanel.ActualHeight + ImmersiveControlsPanel.Margin.Top;
        if (pageHeight > 0 && ImmersiveControlsPanel.ActualHeight > 0)
        {
            double top = LyricsToolbarClearance;
            coverSize = Math.Min(coverSize, Math.Max(220, Math.Floor(pageHeight - controls - top - 14)));
            double slack = Math.Max(0, pageHeight - controls - coverSize);
            double inset = Math.Clamp(2 * top - slack, 0, slack);
            ImmersiveLeftColumn.Margin = new Thickness(0, inset, 0, 0);
        }
        BigCoverContainer.Width = coverSize;
        BigCoverContainer.Height = coverSize;
        SyncCoverQueueSize();
        double coverRadius = Math.Round(coverSize * 0.068);
        BigCoverContainer.CornerRadius = new CornerRadius(coverRadius);
        BigCoverClip.Rect = new Rect(0, 0, coverSize, coverSize);
        BigCoverClip.RadiusX = coverRadius;
        BigCoverClip.RadiusY = coverRadius;
        if (_isCoverFocusMode && ImmersiveContentGrid.ActualWidth > 0)
        {
            ImmersiveLeftColumnTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            ImmersiveLeftColumnTranslate.X = ImmersiveContentGrid.ActualWidth * 0.27;
        }
    }

    #region Settings Drawer

    private bool _isSettingsOpen;

    private void MaybeShowWhatsNewModal()
    {
        if (string.Equals(_settings.LastSeenVersion, AppSettings.CurrentAppVersion, StringComparison.OrdinalIgnoreCase))
            return;

        if (WhatsNewOverlay == null) return;

        WhatsNewOverlay.Visibility = Visibility.Visible;
        WhatsNewOverlay.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseOutCubic });
        WhatsNewCardTranslate?.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = SharedEaseOutExpo });
    }

    private void CloseWhatsNew_Click(object sender, RoutedEventArgs e)
    {
        if (WhatsNewOverlay == null || WhatsNewOverlay.Visibility != Visibility.Visible)
            return;
        _settings.LastSeenVersion = AppSettings.CurrentAppVersion;
        AppSettingsService.SaveAsync(_settings);

        var fadeOut = new DoubleAnimation(WhatsNewOverlay.Opacity, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = SharedEaseOutCubic };
        fadeOut.Completed += (_, _) => WhatsNewOverlay.Visibility = Visibility.Collapsed;
        WhatsNewOverlay.BeginAnimation(OpacityProperty, fadeOut);
        WhatsNewCardTranslate?.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(WhatsNewCardTranslate.Y, 12, TimeSpan.FromMilliseconds(160)) { EasingFunction = SharedEaseOutCubic });
    }

    private void WhatsNewBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => CloseWhatsNew_Click(sender, e);
    private void WhatsNewCard_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    // Keep the glass live and cache individual foreground cards at native scale.
    // Hover and live labels can then invalidate one card without repainting the page.
    private void PreparePreferenceCards(ScrollViewer viewer)
    {
        if (viewer.Content is not PanningScrollPresenter { Child: StackPanel sections }) return;
        // The scroll presenter now hosts pages. Cache only their individual cards.
        foreach (StackPanel page in sections.Children.OfType<StackPanel>())
        foreach (Border card in page.Children.OfType<Border>())
        {
            if (page.Tag is "Storage" or "Snapshots" or "Speed" or "Fonts" or "Library") continue;
            if (card.CacheMode is BitmapCache cache && cache.EnableClearType == !_lowDpiText) continue;
            card.CacheMode = new BitmapCache { EnableClearType = !_lowDpiText };
        }
    }

    private void SettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isSettingsOpen)
            return;
        ClosePlayerFlyouts();
        LeaveDesktopEditor();
        _isSettingsOpen = true;
        BeginPanel();
        RenderFreeListen();
        RefreshSettingsDynamicInfo();

        FontChooser.Visibility = Visibility.Collapsed;
        SettingsCard.IsHitTestVisible = true;
        SettingsOverlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, UpdateGlassBackdropRects);

        var fadeIn = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(200)) { EasingFunction = SharedEaseOutQuart };
        SettingsOverlay.BeginAnimation(OpacityProperty, fadeIn);
        SettingsCardTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(18.0, 0.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = SharedEaseOutQuart });

    }

    private int _startupStatusRequest;
    private async Task RefreshStartupRegistrationStatusAsync()
    {
        var request = ++_startupStatusRequest;
        var status = await Task.Run(_startupRegistration.ReadStatus);
        if (request == _startupStatusRequest && _isSettingsOpen)
            ApplyStartupRegistrationStatus(status);
    }

    private void ApplyStartupRegistrationStatus(StartupRegistrationStatus status, string? message = null)
    {
        _syncingStartupRegistration = true;
        try
        {
            if (status.IsKnown)
            {
                LaunchChoice.SelectedIndex = status.IsEnabled ? (_settings.ShowAtLogin ? 2 : 1) : 0;
                if (_settings.StartInBackground != status.IsEnabled)
                {
                    _settings.StartInBackground = status.IsEnabled;
                    AppSettingsService.SaveAsync(_settings);
                }
            }
            else
            {
                LaunchChoice.SelectedIndex = _settings.StartInBackground ? (_settings.ShowAtLogin ? 2 : 1) : 0;
            }
            LaunchChoice.IsEnabled = status.CanChange;
            string? detail = message ?? status.Error;
            StartupStatusText.Text = detail ?? string.Empty;
            StartupStatusText.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        }
        finally
        {
            _syncingStartupRegistration = false;
        }
    }

    private void StartupBackground_Changed(object sender, RoutedEventArgs e)
    {
        ++_startupStatusRequest;
        if (_initializingSettings || _syncingStartupRegistration) return;
        bool show = LaunchChoice.SelectedIndex == 2;
        bool requested = LaunchChoice.SelectedIndex > 0;
        var result = _startupRegistration.SetEnabled(requested);
        // Loading settings and synchronizing the actual registry state are
        // guarded; mouse, keyboard and accessibility toggles are explicit opt-in.
        if (result.Succeeded)
        {
            _settings.ShowAtLogin = show;
            AppSettingsService.SaveAsync(_settings);
        }
        ApplyStartupRegistrationStatus(result.Status, result.Succeeded ? null : result.Error);
        if (result.Succeeded)
            ShowToast(requested ? (show ? "开机后显示主窗口" : "开机后驻留托盘") : "已关闭开机后台启动");
        else
            ShowToast("开机启动设置失败，已恢复 Windows 中的实际状态");
    }

    private void CloseSettingsPanel()
    {
        if (!_isSettingsOpen) return;
        RememberPreference();
        ++_preferenceVisit;
        LyricsMatchPopup.IsOpen = false;
        // The backdrop stays up while the card fades, but the old controls must
        // not receive a second click or keep listening for a global shortcut.
        SettingsCard.IsHitTestVisible = false;
        _clearConfirmation.Clear();
        if (_catalogVisible) HideOfflineList();
        CancelHotkeyRecording();
        ++_deviceQuery;
        OutputDevicePopup.IsOpen = false;
        if (_qualityAnchor == SettingsQQQualityBtn || _qualityAnchor == SettingsNeteaseQualityBtn)
            CloseQualityMenu();
        if (_skinDraft != null) FinishSkinEdit(false);
        else FlushAppearance();
        _isSettingsOpen = false;
        _usageTimer?.Stop();
        CancelWheelScroll(SettingsScroll);
        CancelWheelScroll(SkinScroll);

        var fadeOut = new DoubleAnimation(SettingsOverlay.Opacity, 0.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = SharedEaseInCubic };
        fadeOut.Completed += (_, _) =>
        {
            if (!_isSettingsOpen)
            {
                SettingsOverlay.Visibility = Visibility.Collapsed;
                LeaveDesktopEditor();
                RenderFreeListen();
                ReleasePreferenceCache();
                SkinIllustration.Source = null;
                QueueViewWarmup();
            }
        };
        SettingsOverlay.BeginAnimation(OpacityProperty, fadeOut);
        SettingsCardTranslate.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0.0, 14.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = SharedEaseInCubic });
    }

    private void CloseSettings_Click(object sender, RoutedEventArgs e) => CloseSettingsPanel();

    private void SettingsBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => CloseSettingsPanel();

    private void SettingsCard_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void ThemePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string preset)
        {
            ApplyThemePreset(preset);
        }
    }

    private void ApplyThemePreset(string preset)
    {
        // Shortcuts set shell colours only. Leave glass, lyric and font preferences intact.
        var p = AppearanceProfile.Preset(preset);
        ChangeLook(Look with { Mode = p.Mode, Accent = p.Accent, Graphite = p.Graphite, Background = p.Background, Motion = p.Background == "Flow" || Look.Motion });
    }

    private string? UpdateThemeCardHighlights()
    {
        if (ThemeCardPorcelain == null) return null;
        string? name = null;
        var key = MatchTheme(_compareOriginal ? _lookBefore.Profile : Look);
        foreach (var card in new[] { ThemeCardRosePaper, ThemeCardPorcelain, ThemeCardCarbon,
                                     ThemeCardPureBlack, ThemeCardDynamic, ThemeCardDynamicLight })
        {
            bool match = Equals(card.Tag, key);
            MarkLookTile(card, match);
            if (match) name = System.Windows.Automation.AutomationProperties.GetName(card);
        }
        return name;
    }

    private static void MarkLookTile(Button button, bool active)
    {
        button.SetResourceReference(Control.BorderBrushProperty, active ? "ThemeAccentBrush" : "ThemeBorderBrush");
        button.BorderThickness = new Thickness(active ? 2 : 0);
        System.Windows.Automation.AutomationProperties.SetItemStatus(button, active ? "已选中" : "");
    }

    private void UpdateFadePresetVisuals()
    {
        if (FadeOpt0 == null) return;
        var activeBg = Application.Current.Resources["ThemeAccentBrush"] as Brush ?? BrushNeteaseRed;
        var normalFg = Application.Current.Resources["ThemeTextSecondary"] as Brush ?? Brushes.Gray;
        int ms = _settings.PauseFadeMs;

        (Button Btn, int Value)[] opts =
        [
            (FadeOpt0, 0),
            (FadeOpt400, 400),
            (FadeOpt650, 650),
            (FadeOpt1000, 1000)
        ];
        foreach (var (btn, val) in opts)
        {
            bool active = ms == val;
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.Foreground = active ? (Brush)FindResource("ThemeAccentInk") : normalFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void UpdateFpsPresetVisuals()
    {
        if (FpsOpt30 == null) return;
        var activeBg = Application.Current.Resources["ThemeAccentBrush"] as Brush ?? BrushNeteaseRed;
        var normalFg = Application.Current.Resources["ThemeTextSecondary"] as Brush ?? Brushes.Gray;
        int fps = _settings.TargetFps is 30 or 60 or 120 ? _settings.TargetFps : 0;

        (Button Btn, int Value)[] opts =
        [
            (FpsOpt30, 30),
            (FpsOpt60, 60),
            (FpsOpt120, 120),
            (FpsOptVsync, 0)
        ];
        foreach (var (btn, val) in opts)
        {
            bool active = fps == val;
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.Foreground = active ? (Brush)FindResource("ThemeAccentInk") : normalFg;
            btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void RefreshSettingsDynamicInfo()
    {
        RefreshFreeListenAccounts();
        RefreshQualitySettings();
        UpdateThemeCardHighlights();
        UpdateFadePresetVisuals();
        UpdateFpsPresetVisuals();

        if (_api.CurrentUser.IsLoggedIn)
        {
            string vip = _api.CurrentUser.VipType > 0 ? "黑胶 VIP · " : string.Empty;
            SettingsNeteaseAccountText.Text = $"{vip}{_api.CurrentUser.Nickname}";
            SettingsNeteaseAuthBtn.Content = "退出登录";
        }
        else
        {
            SettingsNeteaseAccountText.Text = _api.LastProfileRefreshTransientError && _api.HasAccountSession
                ? "连接暂时中断，已保留登录信息" : "未登录网易云账号";
            SettingsNeteaseAuthBtn.Content = "扫码登录";
        }

        if (_qq.NeedsLogin)
        {
            QQCookieStatusText.Text = "QQ 音乐登录已失效";
            SettingsQQAuthBtn.Content = "重新扫码";
        }
        else if (_qq.HasCookie)
        {
            string nick = string.IsNullOrEmpty(_qq.Nickname) ? "已登录" : _qq.Nickname;
            string vip = _qq.IsVip ? $"{_qq.VipLabel} · " : string.Empty;
            QQCookieStatusText.Text = $"{vip}{nick}";
            SettingsQQAuthBtn.Content = "退出登录";
        }
        else
        {
            QQCookieStatusText.Text = "未登录 QQ 音乐账号";
            SettingsQQAuthBtn.Content = "扫码登录";
        }
    }

    private void RefreshLiveDiskCacheLabel()
    {
        if (LiveDiskCacheText == null) return;
        _ = Task.Run(() => _imageCache.GetDiskCacheStats()).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) return;
            var (bytes, count) = t.Result;
            double mb = bytes / (1024.0 * 1024.0);
            Dispatcher.BeginInvoke(() =>
            {
                if (LiveDiskCacheText != null)
                    LiveDiskCacheText.Text = $"封面磁盘缓存：{mb:0.1} MB（{count} 张）";
            });
        });
    }

    private void ClearCoverCache_Click(object sender, RoutedEventArgs e)
    {
        _ = Task.Run(() => _imageCache.ClearDiskCache()).ContinueWith(t =>
        {
            int removed = t.IsCompletedSuccessfully ? t.Result : 0;
            Dispatcher.BeginInvoke(() =>
            {
                RefreshLiveDiskCacheLabel();
                RefreshLiveMemoryLabel();
                ShowToast(removed > 0 ? $"已清理 {removed} 张封面缓存" : "封面缓存已清空");
            });
        });
    }

    private void OpenAppDataDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            Process.Start(new ProcessStartInfo(AppPaths.DataDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast($"无法打开目录：{ex.Message}");
        }
    }

    private void OpenGitHubRepo_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(UpdateConfig.Homepage) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowToast($"无法打开链接：{ex.Message}");
        }
    }

    private async void SettingsNeteaseAuth_Click(object sender, RoutedEventArgs e)
    {
        if (_api.CurrentUser.IsLoggedIn)
        {
            ResetFreeListenSession(MusicSource.Netease);
            ForgetAccount(MusicSource.Netease);
            _api.Logout();
            await ApplyUserProfileAsync(_api.CurrentUser);
            UpdateSourceVisuals();
            SaveStartupCache();
            RefreshSettingsDynamicInfo();
            ShowToast("已退出网易云账号");
        }
        else
        {
            CloseSettingsPanel();
            bool ok = await ShowLoginOverlayAsync(MusicSource.Netease);
            if (ok)
            {
                await ApplyUserProfileAsync(_api.CurrentUser);
                UpdateSourceVisuals();
                SaveStartupCache();
                ShowToast($"欢迎回来，{_api.CurrentUser.Nickname}");
            }
        }
    }

    private async void SettingsQQAuth_Click(object sender, RoutedEventArgs e)
    {
        bool renew = _qq.NeedsLogin;
        if (_qq.HasCookie)
        {
            ResetFreeListenSession(MusicSource.QQ);
            ForgetAccount(MusicSource.QQ);
            _qq.ClearCookie();
            _playbackRevisions.Advance(MusicSource.QQ);
            InvalidatePlaybackArtifacts(MusicSource.QQ);
            if (_activeSource == MusicSource.QQ)
                await RefreshAccountPanelAsync();
            UpdateSourceVisuals();
            RefreshSettingsDynamicInfo();
            SaveStartupCache();
            if (!renew)
            {
                ShowToast("已退出 QQ 音乐账号");
                return;
            }
        }
        {
            CloseSettingsPanel();
            bool ok = await ShowLoginOverlayAsync(MusicSource.QQ);
            if (ok)
            {
                if (_activeSource == MusicSource.QQ)
                    await RefreshAccountPanelAsync();
                UpdateSourceVisuals();
                ShowToast("QQ 音乐登录成功");
            }
        }
    }

    private void PerformanceOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;

        _settings.UltraLowMemoryMode = false;
        if (ChkAutoHideMaster != null)
            _settings.AutoHideImmersiveControls = ChkAutoHideMaster.IsChecked == true;
        if (ChkAutoHideLyrics != null)
            _settings.AutoHideOnLyricsPage = ChkAutoHideLyrics.IsChecked == true;
        if (ChkAutoHideCoverFocus != null)
            _settings.AutoHideOnCoverFocusPage = ChkAutoHideCoverFocus.IsChecked == true;
        if (AutoHideSubPanel != null)
            AutoHideSubPanel.IsEnabled = _settings.AutoHideImmersiveControls;
        SyncImmersiveAutoHideTimer();
        _settings.EnableLyricBlur = ChkLyricBlur.IsChecked == true;
        if (ChkCoverRhythm != null)
            _settings.EnableCoverRhythm = ChkCoverRhythm.IsChecked == true;
        if (ChkLyricsVisualizer != null)
            _settings.EnableLyricsVisualizer = ChkLyricsVisualizer.IsChecked == true;
        if (!_settings.EnableLyricsVisualizer) ResetLyricsVisualizerBars();
        if (LyricsVisualizerHost != null)
            LyricsVisualizerHost.Visibility = _settings.EnableLyricsVisualizer ? Visibility.Visible : Visibility.Collapsed;

        if (!_settings.EnableAmbientMotion)
            PauseAmbientMotion();
        else if (_isLyricsViewOpen)
            ResumeAmbientMotion();

        if (_lyricsBound) RefreshLyricDepth();
        if (!_settings.EnableCoverRhythm)
        {
            if (BigCoverBeatScale != null) { BigCoverBeatScale.ScaleX = 1.0; BigCoverBeatScale.ScaleY = 1.0; }
            if (BigCoverBeatRotate != null) BigCoverBeatRotate.Angle = 0.0;
            if (BigCoverAuraScale != null) { BigCoverAuraScale.ScaleX = 1.0; BigCoverAuraScale.ScaleY = 1.0; }
            if (BigCoverAura != null) BigCoverAura.Opacity = 0.24;
        }

        if (_isLyricsViewOpen) StartCoverRhythm();

        AppSettingsService.SaveAsync(_settings);
        RefreshLiveMemoryLabel();
    }

    private string NormalizedLyricsBgStyle => Look.LyricsBackdrop;
    private bool IsCoverBlurBackdrop => NormalizedLyricsBgStyle is "Classic" or "CinematicCover";

    private AlbumBackdrops? _pendingClassic;

    // Previewing a different theme must not synchronously reprocess the cover.
    private async void PrepareClassicIfNeeded()
    {
        if (Look.LyricsBackdrop != "Classic" || _albumBackdrops is not { Classic: null } backgrounds ||
            _lastCoverSourceForGlass is not { } cover || _pendingClassic == backgrounds) return;
        _pendingClassic = backgrounds;
        try
        {
            await Task.Run(() => backgrounds.PrepareClassic(cover, _updateLifetime.Token));
            if (_isReallyExiting || backgrounds != _albumBackdrops || Look.LyricsBackdrop != "Classic") return;
            ApplyLyricsMeshWithCrossfade(SelectedBackdrop, false);
            RefreshRestingInk(true);
            RenderSkinPreview();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { DiagnosticLogger.Error("Lyrics", "Classic cover preview", ex); }
        finally { if (_pendingClassic == backgrounds) _pendingClassic = null; }
    }

    private static readonly Brush CinematicSideFeatherMask = CreateCinematicSideFeatherMask();

    private static Brush CreateCinematicSideFeatherMask()
    {
        var mask = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0.5),
            EndPoint = new Point(1, 0.5)
        };
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.0));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.16));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(255, 0, 0, 0), 0.84));
        mask.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 0, 0), 1.0));
        mask.Freeze();
        return mask;
    }

    private void ApplyLyricsBackgroundStyleVisuals()
    {
        SyncAmbientClock();
        if (_isLyricsViewOpen && !_ambientPaused) StartCoverRhythm();
        PrepareClassicIfNeeded();
        bool image = AlbumBackdrops.IsAlbumEffect(NormalizedLyricsBgStyle);
        LyricsMeshLayer.Visibility = image ? Visibility.Visible : Visibility.Collapsed;
        // Invalidate a pending fade when the user changes the effect or tone.
        var next = SelectedBackdrop;
        if (!ReferenceEquals(LyricsMeshImage1.Source, next))
            ApplyLyricsMeshWithCrossfade(next, false);

        if (Mesh1Scale != null && (!image || !_isLyricsViewOpen || !_settings.EnableAmbientMotion))
        {
            Mesh1Scale.ScaleX = 1.10;
            Mesh1Scale.ScaleY = 1.10;
        }
        if (Mesh1Rotate != null)
            Mesh1Rotate.Angle = 0;
        if (Mesh1Translate != null)
        {
            Mesh1Translate.X = 0;
            Mesh1Translate.Y = 0;
        }
        if (LyricsMeshImage2 != null)
        {
            LyricsMeshImage2.Visibility = Visibility.Collapsed;
            LyricsMeshImage2.Opacity = 0.0;
        }
        bool flow = Look.LyricsBackdrop == "DominantBlur";
        AmbientBlobsLayer.Visibility = flow ? Visibility.Visible : Visibility.Collapsed;
        AmbientBaseLayer.Visibility = flow ? Visibility.Collapsed : Visibility.Visible;
        LyricVeil.Visibility = flow ? Visibility.Collapsed : Visibility.Visible;
        LyricsBackdropFeathers.Visibility = flow ? Visibility.Collapsed : Visibility.Visible;
        LyricsItemsControl.OpacityMask = flow ? (Brush)Resources["FlowLyricsFade"] : null;
        // A newly uncollapsed strip has no layout yet. Wait for its size before sampling.
        if (flow) AlignLyricFeathers();
        else if (_isLyricsViewOpen) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, AlignLyricFeathers);
        LyricsDitherLayer.Visibility = flow || Look.LyricsBackdrop == "Solid" ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FpsPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string s && int.TryParse(s, out int fps))
        {
            if (_settings.TargetFps == fps) return;
            _settings.TargetFps = fps;
            CurrentFpsText.Text = FormatFpsStatusText(fps);
            UpdateFpsPresetVisuals();
            ApplyAmbientFrameRate(fps);
            RefreshProfile();
            AppSettingsService.SaveAsync(_settings);
            ShowToast(fps <= 0
                ? $"已切换为垂直同步（自动匹配显示器 {_monitorRefreshHz} Hz，重启生效）"
                : $"刷新率已设为 {fps} Hz（重启应用后全界面生效）");
        }
    }

    private void FadePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string s && int.TryParse(s, out int ms))
        {
            if (_settings.PauseFadeMs == ms) return;
            _settings.PauseFadeMs = ms;
            _player.PauseFadeMs = ms;
            UpdateFadePresetVisuals();
            AppSettingsService.SaveAsync(_settings);
            ShowToast(ms <= 0 ? "已关闭暂停淡出" : $"暂停淡出已设为 {ms / 1000.0:0.##} 秒");
        }
    }

    private void FreeMemoryNow_Click(object sender, RoutedEventArgs e)
    {
        _playlistMemoryCache.Clear();
        _imageCache.ClearLargePool();
        RefreshLiveMemoryLabel();
        ShowToast("已清理歌单和封面内存缓存");
    }

    #endregion

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    private bool _isImmersiveCursorHidden;

    private void SetImmersiveCursorHidden(bool hidden)
    {
        if (_isImmersiveCursorHidden == hidden)
            return;
        _isImmersiveCursorHidden = hidden;
        Mouse.OverrideCursor = hidden ? Cursors.None : null;
        if (ImmersiveLyricsLayer != null)
        {
            ImmersiveLyricsLayer.ForceCursor = hidden;
            ImmersiveLyricsLayer.Cursor = hidden ? Cursors.None : null;
        }
        if (hidden)
            SetCursor(IntPtr.Zero);
        else
            Mouse.UpdateCursor();
    }

    private void ImmersiveLyricsLayer_MouseMove(object sender, MouseEventArgs e)
    {
        if (_inSizeMove) return;
        if (!_isLyricsViewOpen) return;
        var pos = e.GetPosition(ImmersiveLyricsLayer);
        if (Math.Abs(pos.X - _lastMousePos.X) < 3 && Math.Abs(pos.Y - _lastMousePos.Y) < 3)
            return;
        _lastMousePos = pos;

        if (_isImmersiveCursorHidden)
            SetImmersiveCursorHidden(false);
        if (_isImmersiveIdle || !ImmersiveTopBar.IsHitTestVisible)
            SetImmersiveIdleState(false);

        _idleHideTimer.Stop();
        _idleHideTimer.Start();
    }

    private void ImmersiveLyricsLayer_MouseLeave(object sender, MouseEventArgs e)
    {
        if (_inSizeMove) return;
        if (_isImmersiveCursorHidden)
            SetImmersiveCursorHidden(false);
        if (_isLyricsViewOpen && !_isDraggingSlider && ShouldAutoHideImmersiveControlsNow)
        {
            _idleHideTimer.Stop();
            _idleHideTimer.Start();
        }
    }

    private void SetLyricsToolbarIdle(bool idle)
    {
        if (ImmersiveTopBar.IsHitTestVisible == !idle) return;
        ImmersiveTopBar.IsHitTestVisible = !idle;
        ImmersiveTopBar.BeginAnimation(OpacityProperty, new DoubleAnimation(idle ? 0 : 1,
            TimeSpan.FromMilliseconds(idle ? 350 : 180)) { EasingFunction = SharedEaseOutCubic });
        SetImmersiveCursorHidden(idle && IsActive);
    }

    private void SetImmersiveIdleState(bool idle)
    {
        if (!idle) SetLyricsToolbarIdle(false);
        if ((idle && (BatchActive || _coverQueueOpen || SweepPopup.IsOpen || LyricTimingPopup.IsOpen || LyricsMatchPopup.IsOpen)) || _isImmersiveIdle == idle)
            return;
        _isImmersiveIdle = idle;

        var dur = TimeSpan.FromMilliseconds(idle ? 550 : 240);
        var ease = SharedEaseOutCubic;

        if (idle && IsLyricsFullscreen) SetLyricsToolbarIdle(true);

        ImmersiveAlbumText.BeginAnimation(OpacityProperty, new DoubleAnimation(idle ? 0 : 1, dur) { EasingFunction = ease });
        ImmersiveAlbumText.IsHitTestVisible = !idle;
        // Keep a fixed transport slot. Allow the lifted credits to clear it before
        // the time and progress controls reappear, including a mid-fade reversal.
        double from = ImmersiveTransportPanel.Opacity;
        var fade = new DoubleAnimation(from, idle ? 0 : 1, TimeSpan.FromMilliseconds(idle ? 190 : 220))
        {
            BeginTime = TimeSpan.FromMilliseconds(!idle && from < .02 ? 90 : 0),
            EasingFunction = ease
        };
        ImmersiveTransportPanel.Opacity = from;
        ImmersiveTransportPanel.BeginAnimation(OpacityProperty, fade);
        ImmersiveTransportPanel.IsHitTestVisible = !idle;

        var slideDur = TimeSpan.FromMilliseconds(idle ? 600 : 320);
        var coverYAnim = new DoubleAnimation(idle ? 44.0 : 0.0, slideDur) { EasingFunction = ease };
        var infoYAnim = new DoubleAnimation(ImmersiveTrackInfoTranslate.Y, idle ? 44.0 : 0.0, slideDur) { EasingFunction = ease };
        BigCoverTranslate.BeginAnimation(TranslateTransform.YProperty, coverYAnim);
        BigCoverAuraTranslate.BeginAnimation(TranslateTransform.YProperty, coverYAnim);
        ImmersiveTrackInfoTranslate.BeginAnimation(TranslateTransform.YProperty, infoYAnim);
    }

    private static void CancelOnExit(CancellationTokenSource? source)
    {
        // 窗口关闭时，已完成的异步任务可能已释放自己的令牌。
        try { source?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        CancelLyricCue();
        StopWheelScrolling();
        if (!_isReallyExiting)
        {
            if (HideToTray())
            {
                e.Cancel = true;
                return;
            }
            _isReallyExiting = true;
        }

        StopLoginMaintenance();
        if (_updateLifetime.IsCancellationRequested) return;
        _songTransfer?.Cancel();
        _autoCacheTransfer?.Cancel();
        CancelAllFreeSnapshots();
        CancelFreeListenCheck();
        CloseQqListenWindow();
        if ((PresentationSource.FromVisual(this) as System.Windows.Interop.HwndSource ?? _parkedSource) is { IsDisposed: false } hookSource)
            hookSource.RemoveHook(WndProcHook);
        _watchImport?.Cancel();
        _folderWatch?.Dispose();
        _watchDelay?.Cancel();
        _viewWarmup?.Stop();
        _queueWarmup?.Stop();
        EndQueueFill();
        _fullscreenWatchTimer.Stop();
        _inkTimer.Stop();
        ReadFallback.ProxyFailure -= OnProxyFailure;
        _deskProbe?.Stop();
        StopDesktopForegroundWatch();
        _desktopSettingsSave?.Stop();
        _usageTimer?.Stop();
        StopIdleProbe();
        _backgroundTrim?.Stop();
        VisibleComments?.Cancel();
        _orderDecision?.TrySetResult(false);
        CancelDestinationLoad();
        _updateLifetime.Cancel();
        _trayIcon?.Dispose();
        _trayIcon = null;
        _globalHotkeys?.Dispose();
        _globalHotkeys = null;
        _smtc?.Dispose();
        _smtc = null;

        FlushListeningOnExit();

        try
        {
            _sliderSaveTimer?.Stop();
            _settings.Volume = Math.Clamp(_player.Volume, 0.0, 1.0);
            _settings.IsMuted = _player.IsMuted;
            SaveLastPlaybackState(saveToDisk: false);
            // A pause fade can keep IsPlaying true for several hundred ms.
            _settings.UpdateResumeId = _player.IsPlaying && _player.PlayWhenReady &&
                !_player.IsFadingOut && _player.CurrentTrack != null ? _updateExitId : null;
            AppSettingsService.Save(_settings);
            // Flush explicit clears as well. An older asynchronous write may still
            // own the lock when the user closes immediately after clearing.
            if (_player.Queue.Count > 0 || _settings.QueueWasCleared)
            {
                Interlocked.Increment(ref _queueSaveGeneration);
                lock (_queueSaveLock) AppSettingsService.SaveLastQueue(_queueSourceName, _player.Queue);
            }
        }
        catch { }

        try { SaveStartupCache(); } catch { }

        CancelOnExit(_historyRequest);
        try { _historyWrite.Wait(TimeSpan.FromMilliseconds(400)); } catch (AggregateException) { }
        CancelOnExit(_suggestCts);
        CancelOnExit(_searchCts);
        CancelOnExit(_toastCts);
        CancelOnExit(_lyricsLookup);
        CancelOnExit(_lyricsPicker);
        StopCatalog();
        CancelOnExit(_localImportCts);
        CancelOnExit(_reconnectCts);
        _reconnectCts = null;
        CancelOnExit(_chorusCts);
        _chorusCts = null;
        CancelOnExit(_qualityChangeCts);
        FinishLogin(false);
        CancelOnExit(_loginCts);
        CancelOnExit(_audioPrefetchCts);
        CancelOnExit(_playTrackCts);
        RetireTrackLifetime();
        CancelOnExit(_filterCts);
        _filterCts = null;
        StopShellMoveFrames();
        ++_queueTransition; // Invalidate any pending layout or compositor callback.
        StopQueueMotion();
        _fullscreenWatchTimer.Stop();
        _idleHideTimer.Stop();
        try { _desktopLyricsWindow?.Close(); } catch { }
        _desktopLyricsWindow = null;
        InterruptLyricFollow();
        StopCoverRhythm();
        _peakMeter.Dispose();
        _taskbarPreview.Dispose();
        _player.Dispose();
        PlaybackTempFiles.Shared.Dispose();
        _freeSnapshots.IndexChanged -= QueueBadgeRefresh;
        _freeSnapshots.StopWatching();
        _freeSnapshots.CleanupTemporaryFiles();
        _ncmAudio.Dispose();
        _api.SessionChanged -= OnNeteaseSessionChanged;
        _api.Dispose();
        _imageCache.Dispose();
        _qq.Dispose();
    }

    /// <summary>
    /// 供 App 的全局异常兜底调用。只提示、不抛出、不阻塞。
    /// </summary>
    public void NotifyUnhandledError()
        => ShowToast("操作出错了，已写入数据目录下的 crash.log");

    private async void ShowToast(string message)
    {
        _toastCts?.Cancel();
        using var request = _toastCts = new CancellationTokenSource();
        bool abovePlayer = DeviceBar.IsVisible && !SettingsOverlay.IsVisible && !_isLyricsViewOpen;
        ToastBanner.VerticalAlignment = abovePlayer ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        ToastBanner.Margin = abovePlayer ? new Thickness(0, 0, 0, 96) : new Thickness(0, 62, 0, 0);
        ToastText.Text = message;
        ToastBanner.Visibility = Visibility.Visible;
        try
        {
            await Task.Delay(2600, request.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (request == _toastCts)
            {
                ToastBanner.Visibility = Visibility.Collapsed;
                _toastCts = null;
            }
        }
    }

    private static string FormatTime(TimeSpan ts)
        => ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes:D2}:{ts.Seconds:D2}";

    #endregion

    #region Apple Music Cover Rhythm Effect

    private readonly AudioPeakMeter _peakMeter = new();
    private bool _isCoverRhythmHooked;
    private TimeSpan? _lastRhythmFrame;
    private DispatcherTimer? _rhythmTimer;
    private long _spectrumFrame = -1;
    private bool _hasSpectrum;
    private double _beatEnvelope;
    private double _beatEnergyAvg;
    private double _beatPunch;
    private double _rhythmPhase;
    private double _fluidPhase;
    private readonly BackdropMotion _backdropMotion = new();
    private AlbumBackdrops? _albumBackdrops;
    private System.Windows.Media.Imaging.BitmapSource? SelectedBackdrop =>
        _albumBackdrops?.Select(NormalizedLyricsBgStyle, LyricsAreLight);

    // Audio and the soft decorative layers have their own clock. Timed lyrics and input
    // remain on the display clock without a UI-thread spectrum callback at every vblank.
    private TimeSpan RhythmInterval => TimeSpan.FromSeconds(1d / Math.Min(EffectiveAnimationFps, 48));

    private bool UsesAudioVisuals => !_settings.UltraLowMemoryMode &&
        (_settings.EnableCoverRhythm || _settings.EnableLyricsVisualizer ||
         (_settings.EnableAmbientMotion && SystemParameters.ClientAreaAnimation && Look.LyricsBackdrop != "Solid"));

    private void StartCoverRhythm()
    {
        if (PlaybackVisualsSuspended || !_isLyricsViewOpen) return;
        if (!UsesAudioVisuals || !_player.IsPlaying)
        {
            StopCoverRhythm();
            return;
        }

        if (LyricsMeshPrevImage.Source == null && SelectedBackdrop is { } current)
            ApplyLyricsMeshWithCrossfade(current, false);

        if (!_isCoverRhythmHooked)
        {
            _isCoverRhythmHooked = true;
            if (_rhythmTimer == null)
            {
                _rhythmTimer = new DispatcherTimer(DispatcherPriority.Background);
                _rhythmTimer.Tick += OnRhythmTick;
            }
            _rhythmTimer.Interval = RhythmInterval;
        }
        // A covered window keeps its timer instance but stops its clock.
        if (!_resizingWindow && _rhythmTimer?.IsEnabled == false) _rhythmTimer.Start();
    }

    private void StopCoverRhythm()
    {
        if (_isCoverRhythmHooked)
        {
            _isCoverRhythmHooked = false;
            _rhythmTimer?.Stop();
        }
        _lastRhythmFrame = null;
        _spectrumFrame = -1;
        _hasSpectrum = false;
        ResetCoverRhythmVisuals();
    }

    private void ResetCoverRhythmVisuals()
    {
        _beatEnvelope = 0;
        _beatEnergyAvg = 0;
        _beatPunch = 0;
        _backdropMotion.Reset();
        if (BigCoverBeatScale != null)
        {
            BigCoverBeatScale.ScaleX = 1.0;
            BigCoverBeatScale.ScaleY = 1.0;
        }
        if (BigCoverBeatRotate != null)
            BigCoverBeatRotate.Angle = 0.0;
        if (BigCoverAuraScale != null)
        {
            BigCoverAuraScale.ScaleX = 1.0;
            BigCoverAuraScale.ScaleY = 1.0;
        }
        ResetLyricsVisualizerBars();
        if (BigCoverAura != null)
            BigCoverAura.Opacity = 0.24;
        if (BigCoverSheen != null)
            BigCoverSheen.Opacity = 0.08;
        if (BigCoverSheenTranslate != null)
            BigCoverSheenTranslate.X = 0;
        string style = NormalizedLyricsBgStyle;
        bool isFluid = style == "FluidGlow";
        bool isCinematic = AlbumBackdrops.IsAlbumEffect(style);
        if (LyricsMeshPrevImage != null)
            LyricsMeshPrevImage.Opacity = isFluid ? 0.72 : (isCinematic ? 1.0 : 0.94);
        if (Mesh1Scale != null && (!isCinematic || !_settings.EnableAmbientMotion || _settings.UltraLowMemoryMode))
        {
            double s1 = isFluid ? 1.85 : (isCinematic ? 1.10 : 1.16);
            Mesh1Scale.ScaleX = s1;
            Mesh1Scale.ScaleY = s1;
        }
        if (Mesh1Rotate != null) Mesh1Rotate.Angle = 0;
        if (Mesh1Translate != null) { Mesh1Translate.X = 0; Mesh1Translate.Y = 0; }
        if (Mesh2Scale != null)
        {
            double s2 = isFluid ? 2.15 : 1.16;
            Mesh2Scale.ScaleX = s2;
            Mesh2Scale.ScaleY = s2;
        }
        if (Mesh2Rotate != null) Mesh2Rotate.Angle = isFluid ? 120 : 0;
    }

    private void OnRhythmTick(object? sender, EventArgs e)
    {
        if (!_isLyricsViewOpen || WindowState == WindowState.Minimized || PlaybackVisualsSuspended || !UsesAudioVisuals)
        {
            StopCoverRhythm();
            return;
        }

        if (_resizingWindow || Stopwatch.GetTimestamp() < _coverFocusAnimUntilTicks)
            return;
        var frame = Stopwatch.GetElapsedTime(0);
        var previous = _lastRhythmFrame;
        _lastRhythmFrame = frame;
        double dt = previous.HasValue ? Math.Min((frame - previous.Value).TotalSeconds, 0.05) : 1.0 / EffectiveAnimationFps;

        // 暂停态下律动包络完全回落后自动挂起每帧回调（零空闲 CPU），点击播放立即无缝恢复
        if (!_player.IsPlaying && _beatEnvelope < 0.002 && _beatPunch < 0.002)
        {
            StopCoverRhythm();
            return;
        }

        double targetEnergy = 0.0;
        double targetPunch = 0.0;
        bool isAudible = _player.IsPlaying && !_player.IsMuted && _player.Volume > 0.005;

        bool hasFftFrame = false;
        if (isAudible)
        {
            _rhythmPhase += dt;
            // 直接使用 BASS 进程内 FFT 能量（0 跨进程 COM RPC，彻底消除 WASAPI AudioMeter 偶发阻塞 UI 线程）
            // Sample audio independently of presentation. Reuse the last spectrum
            // while the cover and waveform interpolate on each displayed frame.
            long spectrumFrame = frame.Ticks * 48 / TimeSpan.TicksPerSecond;
            if (spectrumFrame != _spectrumFrame)
            {
                _spectrumFrame = spectrumFrame;
                _hasSpectrum = _player.TryGetSpectrum(_vizFftBuffer);
            }
            hasFftFrame = _hasSpectrum;
            if (hasFftFrame)
            {
                double sum = 0.0;
                for (int b = 1; b <= 24; b++)
                    sum += _vizFftBuffer[b];
                double level = Math.Pow(Math.Clamp((sum / 24.0) * 6.5, 0.0, 1.0), 0.78);
                _beatEnergyAvg += (level - _beatEnergyAvg) * (1.0 - Math.Exp(-3.2 * dt));
                double transient = Math.Max(0.0, level - _beatEnergyAvg * 0.92);
                targetEnergy = level;
                targetPunch = Math.Min(1.0, transient * 2.6);
            }
            else
            {
                targetEnergy = 0.25 + 0.18 * (0.5 + 0.5 * Math.Sin(_rhythmPhase * 2.4));
                targetPunch = 0.12 * Math.Pow(0.5 + 0.5 * Math.Sin(_rhythmPhase * 4.2), 3);
            }
        }

        // 帧率无关的指数平滑（60Hz / 120Hz / 144Hz 观感完全一致）
        double envRate = targetEnergy > _beatEnvelope ? 15.0 : 5.5;
        _beatEnvelope += (targetEnergy - _beatEnvelope) * (1.0 - Math.Exp(-envRate * dt));

        double punchRate = targetPunch > _beatPunch ? 22.0 : 7.5;
        _beatPunch += (targetPunch - _beatPunch) * (1.0 - Math.Exp(-punchRate * dt));

        if (_settings.EnableCoverRhythm)
        {
            // 柔和呼吸 + 节拍脉冲：静音时平滑回归静止，取消静音即刻恢复律动
            double breath = isAudible ? 0.0045 * Math.Sin(_rhythmPhase * 1.9) : 0.0;
            double coverScale = 1.0 + breath + _beatEnvelope * 0.018 + _beatPunch * 0.022;
            BigCoverBeatScale.ScaleX = coverScale;
            BigCoverBeatScale.ScaleY = coverScale;

            // 极轻微的律动浮摆（±0.42°），增加立体呼吸感而不眩晕
            double tilt = isAudible
                ? Math.Sin(_rhythmPhase * 1.35) * (0.22 + _beatEnvelope * 0.24)
                : 0.0;
            BigCoverBeatRotate.Angle = tilt;

            // 封面背光光晕随鼓点扩散与提亮（独立于 BigCoverContainer 外部，不破坏封面 BitmapCache）
            double auraScale = 0.98 + _beatEnvelope * 0.14 + _beatPunch * 0.12;
            BigCoverAuraScale.ScaleX = auraScale;
            BigCoverAuraScale.ScaleY = auraScale;
            BigCoverAura.Opacity = Math.Clamp(0.20 + _beatEnvelope * 0.42 + _beatPunch * 0.26, 0.16, 0.86);
        }

        if (_settings.EnableAmbientMotion && SystemParameters.ClientAreaAnimation && Look.LyricsBackdrop != "Solid" &&
            !_ambientPaused && !_coverAnimationsSuspended && _player.IsPlaying)
        {
            if (_backdropMotion.Advance(hasFftFrame ? _vizFftBuffer : ReadOnlySpan<float>.Empty, dt) &&
                _hiddenAmbientTime == null && !_isInLowPowerBackground &&
                _ambientClock is { } motion &&
                motion.GetCurrentState(this) == ClockState.Active)
                motion.SetSpeedRatio(this, _backdropMotion.Speed);

            double energy = _backdropMotion.Energy;
            _fluidPhase += dt * (0.56 + energy * 0.62);

            if (AlbumBackdrops.IsAlbumEffect(NormalizedLyricsBgStyle))
            {
                // Ease into the new envelope after play/resume without jumping out of the paused frame.
                double target = 1.125 + energy * 0.035 + 0.025 * Math.Sin(_fluidPhase * 0.55);
                double mesh1Scale = Mesh1Scale.ScaleX + (target - Mesh1Scale.ScaleX) * (1 - Math.Exp(-dt * 6));
                Mesh1Scale.ScaleX = mesh1Scale;
                Mesh1Scale.ScaleY = mesh1Scale;
            }
            else
            {
                // 主色弥散：4 团封面主色调柔焦云团随音乐轻柔呼吸漂移
                double b1 = 1.0 + energy * 0.14 + 0.06 * Math.Sin(_fluidPhase * 0.65);
                double b2 = 1.0 + energy * 0.12 + 0.06 * Math.Cos(_fluidPhase * 0.52);
                double b3 = 1.0 + energy * 0.10 + 0.05 * Math.Sin(_fluidPhase * 0.48 + 1.2);
                double b4 = 1.0 + energy * 0.12 + 0.05 * Math.Cos(_fluidPhase * 0.58 + 2.1);
                AmbientBlobsLayer.FollowBeat(b1, b2, b3, b4, dt);
            }
        }

        if (_settings.EnableLyricsVisualizer)
            UpdateLyricsVisualizerFrame(dt, hasFftFrame);
    }

    private const int WavePointCount = 28;
    private const double WaveCanvasW = 360.0;
    private const double WaveCanvasH = 54.0;
    private double[]? _waveFrontLevels;
    private double[]? _waveBackLevels;
    private readonly float[] _vizFftBuffer = new float[128];
    private double _wavePhase;
    private readonly StreamGeometry _waveBackGeometry = new();
    private readonly StreamGeometry _waveFrontGeometry = new();

    private void InitLyricsVisualizerBars()
    {
        if (_waveFrontLevels != null)
            return;

        _waveFrontLevels = new double[WavePointCount];
        _waveBackLevels = new double[WavePointCount];
        LyricsWaveBackPath.Data = _waveBackGeometry;
        LyricsWaveFrontPath.Data = _waveFrontGeometry;
        ResetLyricsVisualizerBars();
    }

    private void ResetLyricsVisualizerBars()
    {
        if (_waveFrontLevels == null || _waveBackLevels == null) return;
        Array.Clear(_waveFrontLevels);
        Array.Clear(_waveBackLevels);
        _waveBackGeometry.Clear();
        _waveFrontGeometry.Clear();
    }

    private void UpdateLyricsVisualizerFrame(double dt, bool hasFft)
    {
        if (_waveFrontLevels == null || _waveBackLevels == null)
            return;

        _wavePhase += dt * (hasFft ? (1.35 + _beatEnvelope * 1.9) : 0.48);

        // 更柔和的液态惯性阻尼（彻底消除瞬时跳变与抖动感）
        double attack = 1.0 - Math.Exp(-6.8 * dt);
        double decay = 1.0 - Math.Exp(-3.2 * dt);

        // 先读取各节点目标高度（低中频驱动中央涌浪，高频驱动两侧微波，左右边缘正弦平滑收束）
        for (int i = 0; i < WavePointCount; i++)
        {
            double t = (double)i / (WavePointCount - 1); // 0..1
            double window = Math.Sin(Math.PI * t);       // 两端柔和归零，中间饱满
            window = Math.Pow(window, 0.78);

            double targetFront = 0.0;
            double targetBack = 0.0;

            if (hasFft)
            {
                // 对称频谱均值采样（用均值代替尖峰最大值，波形如丝绸般顺滑）
                double distFromCenter = Math.Abs(t * 2.0 - 1.0);
                int bin0 = Math.Clamp((int)(1 + Math.Pow(distFromCenter, 1.45) * 44), 1, 116);
                int bin1 = Math.Clamp(bin0 + 3, bin0, 122);
                double sum = 0.0;
                for (int b = bin0; b <= bin1; b++)
                    sum += _vizFftBuffer[b];
                double mag = sum / (bin1 - bin0 + 1);

                double energy = Math.Sqrt(Math.Clamp(mag * (2.6 + distFromCenter * 1.5), 0.0, 1.0));
                double swellFront = 0.58 + 0.42 * Math.Sin(_wavePhase * 1.25 + t * Math.PI * 2.8);
                double swellBack = 0.58 + 0.42 * Math.Cos(_wavePhase * 0.92 - t * Math.PI * 2.2 + 0.8);

                // A constant floor becomes a bright horizontal seam when stretched to fullscreen.
                // Let quiet passages and both ends of the wave settle to the transparent edge.
                double amplitude = energy * (1.5 - 0.5 * energy) * window;
                targetFront = amplitude * (6.0 + 28.0 * swellFront);
                targetBack = amplitude * (8.0 + 35.0 * swellBack);
            }

            double prevF = _waveFrontLevels[i];
            _waveFrontLevels[i] = prevF + (targetFront - prevF) * (targetFront > prevF ? attack : decay);

            double prevB = _waveBackLevels[i];
            _waveBackLevels[i] = prevB + (targetBack - prevB) * (targetBack > prevB ? attack * 0.75 : decay * 0.75);
        }

        // 3 遍空间高斯平滑（[1,2,1]/4），让整条海浪曲线达到液态丝绸级顺滑，绝无折角
        for (int pass = 0; pass < 3; pass++)
        {
            for (int i = 1; i < WavePointCount - 1; i++)
            {
                _waveFrontLevels[i] = (_waveFrontLevels[i - 1] + _waveFrontLevels[i] * 2.0 + _waveFrontLevels[i + 1]) * 0.25;
                _waveBackLevels[i] = (_waveBackLevels[i - 1] + _waveBackLevels[i] * 2.0 + _waveBackLevels[i + 1]) * 0.25;
            }
        }

        UpdateWaveGeometry(_waveBackGeometry, _waveBackLevels);
        UpdateWaveGeometry(_waveFrontGeometry, _waveFrontLevels);
    }

    // Commit each wave as one geometry change so WPF can invalidate its cached surface once.
    private static void UpdateWaveGeometry(StreamGeometry geometry, double[] levels)
    {
        if (levels.Max() < 0.1)
        {
            if (!geometry.IsEmpty()) geometry.Clear();
            return;
        }

        using var context = geometry.Open();
        double step = WaveCanvasW / (levels.Length - 1);
        double y = Math.Clamp(WaveCanvasH - levels[0], 4.0, WaveCanvasH);
        context.BeginFigure(new Point(0, WaveCanvasH), isFilled: true, isClosed: true);
        context.LineTo(new Point(0, y), false, false);
        for (int i = 1; i < levels.Length; i++)
        {
            double next = Math.Clamp(WaveCanvasH - levels[i], 4.0, WaveCanvasH);
            context.QuadraticBezierTo(new Point((i - 1) * step, y),
                new Point((i - 0.5) * step, (y + next) * 0.5), false, false);
            y = next;
        }
        context.LineTo(new Point(WaveCanvasW, y), false, false);
        context.LineTo(new Point(WaveCanvasW, WaveCanvasH), false, false);
    }

    #endregion

    #region Play Queue Drawer & Global Shortcuts

    private bool _isQueueOpen;

    private void QueueBtn_Click(object sender, RoutedEventArgs e)
    {
        SetQueueOpen(!_isQueueOpen || MainComments != null);
    }

    private void CloseQueueBtn_Click(object sender, RoutedEventArgs e)
    {
        SetQueueOpen(false);
    }

    private void QueueOverlayBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        SetQueueOpen(false);
    }

    private void QueuePanel_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private bool _queueRowsDirty = true;
    private int _queueTransition;
    // Cache the moving surface only. Restore native text rendering and virtualized
    // scrolling as soon as the transition ends, including after a reversal.
    private static readonly BitmapCache MovingQueueCache = CreateQueueCache();
    private static BitmapCache CreateQueueCache()
    {
        var cache = new BitmapCache { SnapsToDevicePixels = false };
        cache.Freeze();
        return cache;
    }

    private const double QueueClosedOffset = 384; // Include the right inset and the shadow.

    private DispatcherTimer? _queueWarmup;

    // Build the first hidden viewport in small batches. A long list used to realize the
    // whole visible range plus both cache margins in one pulse after leaving lyrics.
    private DispatcherTimer? _queueFillTimer;
    private VirtualizationCacheLength _queueNormalCache;

    private void BeginQueueFill()
    {
        _queueNormalCache = VirtualizingPanel.GetCacheLength(QueueListBox);
        VirtualizingPanel.SetCacheLength(QueueListBox, new VirtualizationCacheLength(0));
        QueueListBox.MaxHeight = 56;
        _queueFillTimer = new DispatcherTimer(DispatcherPriority.ContextIdle)
        {
            Interval = TimeSpan.FromMilliseconds(35)
        };
        _queueFillTimer.Tick += AdvanceQueueFill;
        _queueFillTimer.Start();
    }

    private void AdvanceQueueFill(object? sender, EventArgs e)
    {
        if (_isQueueOpen || _isLyricsViewOpen || _isReallyExiting || PlaybackVisualsSuspended ||
            QueueOverlay.Visibility != Visibility.Hidden || QueueListBox.MaxHeight >= QueuePanel.ActualHeight ||
            QueueListBox.MaxHeight >= QueueListBox.Items.Count * 56.0)
        {
            EndQueueFill();
            return;
        }
        if (!DeferViewWarmup)
            QueueListBox.MaxHeight += 168;
    }

    private void EndQueueFill()
    {
        if (_queueFillTimer == null) return;
        _queueFillTimer.Stop();
        _queueFillTimer.Tick -= AdvanceQueueFill;
        _queueFillTimer = null;
        if ((_isLyricsViewOpen || PlaybackVisualsSuspended || _isReallyExiting) && QueueOverlay.Visibility == Visibility.Hidden)
            QueueOverlay.Visibility = Visibility.Collapsed;
        QueueListBox.ClearValue(MaxHeightProperty);
        VirtualizingPanel.SetCacheLength(QueueListBox, _queueNormalCache);
    }

    private void ScheduleQueueWarmup()
    {
        if (_isQueueOpen || _isLyricsViewOpen || _isReallyExiting || _settings.UltraLowMemoryMode || PlaybackVisualsSuspended)
            return;
        if (_queueWarmup == null)
        {
            _queueWarmup = new DispatcherTimer(DispatcherPriority.ContextIdle) { Interval = TimeSpan.FromMilliseconds(460) };
            _queueWarmup.Tick += (_, _) =>
            {
                _queueWarmup.Stop();
                if (DeferViewWarmup)
                    ScheduleQueueWarmup();
                else
                    PrepareQueueView();
            };
        }
        _queueWarmup.Stop();
        _queueWarmup.Interval = TimeSpan.FromMilliseconds(_player.Queue.Count >= 1000 ? 120 : 460);
        _queueWarmup.Start();
    }

    private void PrepareQueueView()
    {
        if (_isQueueOpen || _isLyricsViewOpen || _isReallyExiting || PlaybackVisualsSuspended ||
            !IsVisible || _settings.UltraLowMemoryMode || QueueOverlay.Visibility == Visibility.Visible)
            return;
        _queueFillTimer?.Start();
        if (!_queueRowsDirty && QueueListBox.SelectedItem == _player.CurrentTrack &&
            QueueOverlay.Visibility == Visibility.Hidden) return;
        if (QueueListBox.ItemsSource == null && _player.Queue.Count > 6 && _queueFillTimer == null)
            BeginQueueFill();
        // Layout and virtualize the first viewport at idle. Keep live refraction detached until opening.
        QueueOverlay.Visibility = Visibility.Hidden;
        QueuePanelTranslate.X = QueueClosedOffset;
        RefreshQueueList();
    }

    private void SetQueueOpen(bool open, bool comments = false)
    {
        if (_isQueueOpen == open)
        {
            if (open && comments != (MainComments != null))
            {
                EndBatchForNavigation();
                SetMainPanelMode(comments);
                if (!comments) RefreshQueueList();
            }
            return;
        }
        EndQueueFill();
        EndBatchForNavigation();
        _isQueueOpen = open;
        if (open) SetMainPanelMode(comments);
        else MainComments?.Cancel();
        int transition = ++_queueTransition;
        StopQueueMotion();
        // Separate the stationary blur from the sliding foreground. The live
        // VisualBrush still invalidates this surface when the source changes.
        QueuePanel.CacheMode = SystemParameters.ClientAreaAnimation ? MovingQueueCache : null;
        QueueBackdrop.CacheMode = NormalizedGlassIntensity == "Off" ? null : QueuePanel.CacheMode;
        bool closed = QueueOverlay.Visibility != Visibility.Visible;
        if (open)
        {
            if (_isSidebarDrawerOpen) SetSidebarDrawerOpen(false);
            if (!closed && !comments) RefreshQueueList();
            if (closed)
            {
                // Realize and position the current rows off screen. Do not consume the
                // first frames of the slide while WPF is measuring a recycled list.
                QueueScene.Visual = NormalizedGlassIntensity == "Off" ? null : MainViewportLayer;
                QueuePanelTranslate.X = QueueClosedOffset;
                QueueOverlay.Visibility = Visibility.Visible;
                RefreshQueueList();
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    if (transition != _queueTransition) return;
                    UpdateGlassBackdropRects();
                    _ = AnimateQueueAsync(true, transition);
                });
                return;
            }
        }

        _ = AnimateQueueAsync(open, transition);
    }

    private void StopQueueMotion()
    {
        // Snapshot animated values before replacing a clock on rapid reversals.
        double x = QueuePanelTranslate.X, shade = QueueShade.Opacity;
        QueuePanelTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        QueueShade.BeginAnimation(OpacityProperty, null);
        QueuePanelTranslate.X = x;
        QueueShade.Opacity = shade;
    }

    private async Task AnimateQueueAsync(bool open, int transition)
    {
        double from = QueuePanelTranslate.X;
        double to = open ? 0 : QueueClosedOffset;
        double remaining = Math.Clamp(Math.Abs(to - from) / QueueClosedOffset, 0, 1);
        void Finish()
        {
            if (transition != _queueTransition) return;
            QueuePanelTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            QueueShade.BeginAnimation(OpacityProperty, null);
            QueuePanelTranslate.X = to;
            QueueShade.Opacity = open ? 1 : 0;
            QueuePanel.CacheMode = QueueBackdrop.CacheMode = null;
            if (open) UpdateGlassBackdropRects();
            else
            {
                QueueOverlay.Visibility = _settings.UltraLowMemoryMode ? Visibility.Collapsed : Visibility.Hidden;
                QueueScene.Visual = null;
            if (MainComments != null) SetMainPanelMode(false);
            }
        }
        if (!SystemParameters.ClientAreaAnimation || remaining < .001 || !IsVisible || WindowState == WindowState.Minimized)
        {
            Finish();
            return;
        }

        var duration = TimeSpan.FromMilliseconds(Math.Max(100, (open ? 460 : 390) * Math.Sqrt(remaining)));
        var spline = open ? new KeySpline(.24, .04, .22, 1) : new KeySpline(.42, 0, .32, 1);
        double shadeFrom = QueueShade.Opacity, shadeTo = open ? 1 : 0;
        var elapsed = TimeSpan.Zero;

        // On high-refresh desktops WPF can start a new clock at the idle cadence.
        // Wait off the UI thread, with at most one outstanding wait per transition.
        // Drive both properties from elapsed time so a late pulse never adds drift.
        if (_settings.TargetFps == 0 && _monitorRefreshHz > 60)
        {
            long start = Stopwatch.GetTimestamp();
            int missed = 0;
            while (true)
            {
                long before = Stopwatch.GetTimestamp();
                int status = await Task.Run(WaitForDesktopFrame);
                if (transition != _queueTransition) return;
                elapsed = Stopwatch.GetElapsedTime(start);
                if (elapsed >= duration || !IsVisible || WindowState == WindowState.Minimized)
                {
                    Finish();
                    return;
                }
                double interval = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
                missed = interval > 1600.0 / _monitorRefreshHz ? missed + 1 : 0;
                if (status != 0 || interval < 1 || missed >= 4) break;
                double progress = elapsed.TotalMilliseconds / duration.TotalMilliseconds;
                QueuePanelTranslate.X = from + (to - from) * spline.GetSplineProgress(progress);
                QueueShade.Opacity = shadeFrom + (shadeTo - shadeFrom) * (.5 - .5 * Math.Cos(Math.PI * progress));
            }
        }

        // Preserve the requested FPS cap. If desktop pacing is unavailable,
        // continue the very same curve at its current time using WPF clocks.
        var slide = new DoubleAnimationUsingKeyFrames { Duration = duration, BeginTime = -elapsed };
        slide.KeyFrames.Add(new LinearDoubleKeyFrame(from, KeyTime.FromPercent(0)));
        slide.KeyFrames.Add(new SplineDoubleKeyFrame(to, KeyTime.FromPercent(1), spline));
        var fade = new DoubleAnimation(shadeFrom, shadeTo, duration)
        {
            BeginTime = -elapsed,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        if (_settings.TargetFps > 0)
        {
            Timeline.SetDesiredFrameRate(slide, EffectiveAnimationFps);
            Timeline.SetDesiredFrameRate(fade, EffectiveAnimationFps);
        }
        slide.Completed += (_, _) => Finish();
        QueueShade.BeginAnimation(OpacityProperty, fade);
        QueuePanelTranslate.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    private void RefreshQueueList(bool center = true)
    {
        if (MainComments != null) return;
        var queue = _player.Queue;
        // Use a stable snapshot. The player may mutate its List while the hidden view is arranged.
        bool replaced = false;
        if (_queueRowsDirty || QueueListBox.ItemsSource == null)
        {
            var rows = _player.QueueSnapshot;
            replaced = !ReferenceEquals(QueueListBox.ItemsSource, rows);
            if (replaced) QueueListBox.ItemsSource = rows;
            _queueRowsDirty = false;
        }
        if (queue.Count > 0 && !string.IsNullOrWhiteSpace(_queueSourceName))
        {
            QueueSourceText.Text = $"来自：{_queueSourceName}";
            QueueSourceText.ToolTip = _queueSourceName;
            QueueSourceText.Visibility = Visibility.Visible;
        }
        else
        {
            QueueSourceText.Text = string.Empty;
            QueueSourceText.ToolTip = null;
            QueueSourceText.Visibility = Visibility.Collapsed;
        }
        MainClearButton.IsEnabled = queue.Count > 0;
        QueueCountText.Text = $"共 {queue.Count} 首歌曲";

        if (_player.CurrentTrack is TrackItem current)
        {
            int index = _player.CurrentQueueIndex;
            if (QueueListBox.SelectedIndex != index) QueueListBox.SelectedIndex = index;
            if (center && _batchHost != QueueListBox && (replaced || !QueueRowInView()))
            {
                // WPF's ScrollIntoView performs synchronous layout when a recycled
                // panel still has an old extent. Position after the new layout pass.
                if (!replaced && QueueListBox.IsArrangeValid) QueueListBox.ScrollIntoView(current);
                else Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    if (_batchHost != QueueListBox && !PlaybackVisualsSuspended && MainComments == null &&
                        QueueOverlay.Visibility != Visibility.Collapsed && index == _player.CurrentQueueIndex &&
                        ReferenceEquals(current, _player.CurrentTrack) && ReferenceEquals(QueueListBox.ItemsSource, _player.QueueSnapshot))
                        QueueListBox.ScrollIntoView(current);
                });
            }
        }
    }

    private bool QueueRowInView()
    {
        if (QueueListBox.ItemContainerGenerator.ContainerFromIndex(_player.CurrentQueueIndex) is not ListBoxItem row ||
            !row.IsArrangeValid || !row.IsVisible) return false;
        double y = row.TranslatePoint(new Point(), QueueListBox).Y;
        return y >= 0 && y + row.ActualHeight <= QueueListBox.ActualHeight;
    }

    private static bool IsQueueShortcut(MouseButtonEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node != null && node is not ListBoxItem; node = ScrollInputParent(node))
            if (node is ButtonBase or ScrollBar) return true;
        return false;
    }

    private async void QueueListBox_Click(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        if (_batchHost == QueueListBox || IsQueueShortcut(e)) return;
        if (SurfaceItem(QueueListBox, e) is TrackItem track &&
            !ReferenceEquals(_player.CurrentTrack, track))
        {
            await PlayTrackAsync(track);
            RefreshQueueList();
        }
    }

    private async void QueueListBox_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || _batchHost == QueueListBox || IsQueueShortcut(e)) return;
        if (SurfaceItem(QueueListBox, e) is TrackItem track)
        {
            await PlayTrackAsync(track);
            RefreshQueueList();
        }
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        CancelTrackLocator();
        CancelSurfacePress();
        if (_recordingHotkeyAction != null && !GlobalHotkeysPanel.IsMouseOver)
            CancelHotkeyRecording();
        if (_qualityAnchor is { } anchor && !QualityCard.IsMouseOver && !anchor.IsMouseOver)
            CloseQualityMenu();
        DismissVolumeOutside(e);
        if (RoamPrompt.IsVisible)
        {
            if (e.ChangedButton is MouseButton.XButton1 or MouseButton.XButton2) e.Handled = true;
            return;
        }
        MarkUserActivity();
        if (_globalSmoothScrolls.Count > 0)
        {
            for (var node = e.OriginalSource as DependencyObject; node != null; node = ScrollInputParent(node))
            {
                if (node is System.Windows.Controls.Primitives.ScrollBar)
                {
                    StopWheelScrolling();
                    break;
                }
            }
        }

        // 鼠标侧键返回（XButton1）：浏览歌单 / 歌手 / 专辑后一键返回上一页
        if (e.ChangedButton == MouseButton.XButton1 && !BatchActive)
        {
            if (BackNavBtn.IsEnabled)
            {
                BackNavBtn_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
        }
    }

    private void HandleGlobalHotkeyAction(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.PlayPause:
                PlayPauseBtn_Click(this, new RoutedEventArgs());
                break;
            case HotkeyAction.NextTrack:
                NextBtn_Click(this, new RoutedEventArgs());
                break;
            case HotkeyAction.PrevTrack:
                PrevBtn_Click(this, new RoutedEventArgs());
                break;
            case HotkeyAction.VolumeUp:
                AdjustVolumeByDelta(+2);
                break;
            case HotkeyAction.VolumeDown:
                AdjustVolumeByDelta(-2);
                break;
            case HotkeyAction.DesktopLyrics:
                RestoreDesktopLyrics();
                break;
        }
    }

    private void AdjustVolumeByDelta(int deltaPct)
    {
        if (_player.IsMuted && deltaPct > 0)
            _player.IsMuted = false;
        int curPct = (int)Math.Round(Math.Clamp(_player.Volume, 0.0, 1.0) * 100.0);
        int nextPct = Math.Clamp(curPct + deltaPct, 0, 100);
        double next = nextPct / 100.0;
        _syncingVolume = true;
        VolumeSlider.Value = BigVolumeSlider.Value = next;

        _player.Volume = next;
        UpdateMuteGlyph();
        _syncingVolume = false;
        if (!PlaybackVisualsSuspended)
            ShowTransientVolumeBadge();
        ScheduleSaveVolume();
    }

    private void ApplyGlobalHotkeys(bool showConflictToast)
    {
        if (_globalHotkeys == null) return;
        var failed = _globalHotkeys.ApplySettings(_settings);
        UpdateGlobalHotkeyVisuals();
        if (showConflictToast && failed.Count > 0)
            ShowToast($"被其他软件占用：{string.Join("、", failed)}（点击可自定义换键）");
    }

    private void UpdateGlobalHotkeyVisuals()
    {
        if (GlobalHotkeysPanel != null)
            GlobalHotkeysPanel.IsEnabled = _settings.EnableGlobalHotkeys;

        var accent = Application.Current.Resources["ThemeAccentBrush"] as Brush ?? BrushNeteaseRed;

        void StyleBtn(Button? btn, HotkeyAction act, string combo)
        {
            if (btn == null) return;
            bool rec = _recordingHotkeyAction == act;
            bool conflict = !rec && _settings.EnableGlobalHotkeys && (_globalHotkeys?.IsFailed(act) == true);
            btn.Content = rec
                ? "请按下组合键... (Esc取消)"
                : (conflict ? $"{GlobalHotkeyService.FormatDisplay(combo)} · 被占用" : GlobalHotkeyService.FormatDisplay(combo));
            if (rec) btn.Background = accent;
            else btn.SetResourceReference(BackgroundProperty, "ThemeSurfaceBrush");
            if (rec || conflict) btn.Foreground = rec ? Brushes.White : BrushNeteaseRed;
            else btn.SetResourceReference(ForegroundProperty, "ThemeTextPrimary");
        }

        StyleBtn(HotkeyBtnPlayPause, HotkeyAction.PlayPause, _settings.HotkeyPlayPause);
        StyleBtn(HotkeyBtnNext, HotkeyAction.NextTrack, _settings.HotkeyNext);
        StyleBtn(HotkeyBtnPrev, HotkeyAction.PrevTrack, _settings.HotkeyPrev);
        StyleBtn(HotkeyBtnVolUp, HotkeyAction.VolumeUp, _settings.HotkeyVolUp);
        StyleBtn(HotkeyBtnVolDown, HotkeyAction.VolumeDown, _settings.HotkeyVolDown);
        StyleBtn(HotkeyBtnDesktopLyrics, HotkeyAction.DesktopLyrics, _settings.HotkeyDesktopLyrics);
    }

    private void GlobalHotkeysToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        _recordingHotkeyAction = null;
        _settings.EnableGlobalHotkeys = ChkGlobalHotkeys.IsChecked == true;
        UpdateGlobalHotkeyVisuals();
        AppSettingsService.SaveAsync(_settings);
        ApplyGlobalHotkeys(showConflictToast: true);
        if (_settings.EnableGlobalHotkeys)
            ShowToast("已开启全局快捷键（全屏游戏 / 托盘后台均可用）");
        else
            ShowToast("已关闭全局快捷键");
    }

    private void CancelHotkeyRecording()
    {
        if (_recordingHotkeyAction == null) return;
        _recordingHotkeyAction = null;
        if (_globalHotkeys == null) UpdateGlobalHotkeyVisuals();
        else ApplyGlobalHotkeys(showConflictToast: false);
    }

    private void HotkeyRecordBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string tag || !Enum.TryParse<HotkeyAction>(tag, out var act))
            return;

        if (_recordingHotkeyAction == act)
        {
            _recordingHotkeyAction = null;
            ApplyGlobalHotkeys(showConflictToast: false);
        }
        else
        {
            _recordingHotkeyAction = act;
            _globalHotkeys?.UnregisterAll(); // 录制期间暂解绑，避免旧热键拦截新输入
        }
        UpdateGlobalHotkeyVisuals();
    }

    private void ResetHotkeys_Click(object sender, RoutedEventArgs e)
    {
        _recordingHotkeyAction = null;
        _settings.HotkeyPlayPause = "Ctrl+Shift+Space";
        _settings.HotkeyNext = "Ctrl+Shift+Right";
        _settings.HotkeyPrev = "Ctrl+Shift+Left";
        _settings.HotkeyVolUp = "Ctrl+Shift+Up";
        _settings.HotkeyVolDown = "Ctrl+Shift+Down";
        _settings.HotkeyDesktopLyrics = "Ctrl+Shift+L";
        AppSettingsService.SaveAsync(_settings);
        UpdateGlobalHotkeyVisuals();
        ApplyGlobalHotkeys(showConflictToast: true);
        ShowToast("全局快捷键已恢复默认（Ctrl + Shift + 方向键 / 空格 / L）");
    }

    private bool DismissTopPopup()
    {
        // Popup focus can stay on the button in the parent window.
        if (OutputDevicePopup.IsOpen) OutputDevicePopup.IsOpen = false;
        else if (ClearQueuePrompt.IsOpen) ClearQueuePrompt.IsOpen = false;
        else if (AddToPlaylistPopup.IsOpen) AddToPlaylistPopup.IsOpen = false;
        else if (LyricsMatchPopup.IsOpen) LyricsMatchPopup.IsOpen = false;
        else if (SweepPopup.IsOpen) SweepPopup.IsOpen = false;
        else if (LyricTimingPopup.IsOpen) LyricTimingPopup.IsOpen = false;
        else if (CacheInviteCard.IsVisible) ResolveCacheInvite(CacheInviteLater);
        else if (SearchSuggestPopup.IsOpen || (_suggestCts != null && SearchBox.IsKeyboardFocusWithin)) DismissSearchSuggestions();
        else return false;
        return true;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_qualityAnchor != null && e.Key == Key.Escape)
        {
            CloseQualityMenu();
            e.Handled = true;
            return;
        }
        if (HandleVolumeKey(e)) return;
        if (RoamPrompt.IsVisible)
        {
            if (e.Key == Key.Escape) { CloseRoamPrompt(); e.Handled = true; }
            // Tab, Space and Enter stay within the confirmation controls.
            return;
        }
        bool overlayOpen = SettingsOverlay.IsVisible || LoginOverlay.IsVisible ||
            WhatsNewOverlay.IsVisible || ArtistBioOverlay.IsVisible;
        if (BatchActive && !overlayOpen)
        {
            BatchKeyDown(sender, e);
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (PresentationMode.IsDropDownOpen || LaunchChoice.IsDropDownOpen ||
                SweepMode.IsDropDownOpen || DeviceSelector.IsDropDownOpen) return;
            if (DismissTopPopup()) { e.Handled = true; return; }
        }
        if (_rowDrag?.Active == true && e.Key == Key.Escape) { ClearDrag(); e.Handled = true; return; }
        MarkUserActivity();
        if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
            StopWheelScrolling();

        if (_recordingHotkeyAction is HotkeyAction recAction)
        {
            Key actualKey = e.Key == Key.System ? e.SystemKey : e.Key;
            if (actualKey == Key.Escape)
            {
                CancelHotkeyRecording();
                e.Handled = true;
                return;
            }

            var combo = GlobalHotkeyService.BuildComboString(Keyboard.Modifiers, actualKey);
            if (!string.IsNullOrEmpty(combo))
            {
                switch (recAction)
                {
                    case HotkeyAction.PlayPause: _settings.HotkeyPlayPause = combo; break;
                    case HotkeyAction.NextTrack: _settings.HotkeyNext = combo; break;
                    case HotkeyAction.PrevTrack: _settings.HotkeyPrev = combo; break;
                    case HotkeyAction.VolumeUp: _settings.HotkeyVolUp = combo; break;
                    case HotkeyAction.VolumeDown: _settings.HotkeyVolDown = combo; break;
                    case HotkeyAction.DesktopLyrics: _settings.HotkeyDesktopLyrics = combo; break;
                }
                _recordingHotkeyAction = null;
                AppSettingsService.SaveAsync(_settings);
                UpdateGlobalHotkeyVisuals();
                ApplyGlobalHotkeys(showConflictToast: true);
                ShowToast($"快捷键已设为 {GlobalHotkeyService.FormatDisplay(combo)}");
            }
            e.Handled = true;
            return;
        }

        // 输入框内打字时不拦截快捷键（Esc 除外）
        if (_isSettingsOpen && !LoginOverlay.IsVisible && e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            PreferenceSearch.Focus();
            PreferenceSearch.SelectAll();
            e.Handled = true;
            return;
        }
        bool isTyping = Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase;

        if (e.Key == Key.Escape)
        {
            if (LoginOverlay.Visibility == Visibility.Visible)
            {
                LoginClose_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (SettingsOverlay.Visibility == Visibility.Visible)
            {
                if (PreferenceSearch.Text.Length > 0) ClearPreferenceQuery(sender, e);
                else if (Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true }) return;
                else if (FontChooser.Visibility == Visibility.Visible)
                    FontChooser.Visibility = Visibility.Collapsed;
                else if (DesktopEditorHost.Content != null)
                {
                    if (Keyboard.FocusedElement is TextBox or ComboBox { IsDropDownOpen: true }) return;
                    DesktopSettingsBack_Click(this, e);
                }
                else
                    CloseSettings_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (WhatsNewOverlay.Visibility == Visibility.Visible)
            {
                CloseWhatsNew_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (ArtistBioOverlay.Visibility == Visibility.Visible)
            {
                CloseArtistBio_Click(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }
            if (_isQueueOpen)
            {
                SetQueueOpen(false);
                e.Handled = true;
                return;
            }
            if (_coverQueueOpen)
            {
                SetCoverQueue(false, animate: true);
                e.Handled = true;
                return;
            }
            if (OnMix && _addToNew.Count > 0 && !_savingDevice && !_isLyricsViewOpen)
            {
                SetPendingDeviceSongs();
                DeviceName.Clear();
                e.Handled = true;
                return;
            }
            if (_isLyricsViewOpen)
            {
                if (!e.IsRepeat)
                {
                    if (IsLyricsFullscreen) ExitLyricsFullscreen();
                    else CloseLyricsView_Click(this, new RoutedEventArgs());
                }
                e.Handled = true;
                return;
            }
            return;
        }

        if (isTyping || overlayOpen || _qualityAnchor != null || _miniAddTrack != null || _volumeAnchor != null ||
            OutputDevicePopup.IsOpen ||
            AddToPlaylistPopup.IsOpen || ClearQueuePrompt.IsOpen || LyricsMatchPopup.IsOpen ||
            SweepPopup.IsOpen || LyricTimingPopup.IsOpen || DeviceSelector.IsKeyboardFocusWithin ||
            DeviceSelector.IsDropDownOpen || BigVolumeSlider.IsKeyboardFocusWithin)
            return;

        if (e.Key == Key.F11 && Keyboard.Modifiers == ModifierKeys.None && !_isQueueOpen)
        {
            if (!e.IsRepeat)
            {
                if (!_isLyricsViewOpen) OpenLyricsView_Click(this, new RoutedEventArgs());
                ToggleLyricsFullscreen();
            }
            e.Handled = true;
            return;
        }

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

        switch (e.Key)
        {
            case Key.Space:
                if (_player.CurrentTrack != null || _pendingResumeTrack != null)
                {
                    if (!e.IsRepeat) PlayPauseBtn_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                }
                break;

            case Key.Right:
                if (ctrl)
                {
                    NextBtn_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                }
                else if (_player.CurrentTrack != null)
                {
                    SeekCurrentTrack(LyricPlaybackPosition + TimeSpan.FromSeconds(5));
                    e.Handled = true;
                }
                break;

            case Key.Left:
                if (ctrl)
                {
                    PrevBtn_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                }
                else if (_player.CurrentTrack != null)
                {
                    SeekCurrentTrack(LyricPlaybackPosition - TimeSpan.FromSeconds(5));
                    e.Handled = true;
                }
                break;

            case Key.Up when ctrl:
                VolumeSlider.Value = Math.Clamp(Math.Round(VolumeSlider.Value * 100.0) + 2.0, 0.0, 100.0) / 100.0;
                e.Handled = true;
                break;

            case Key.Down when ctrl:
                VolumeSlider.Value = Math.Clamp(Math.Round(VolumeSlider.Value * 100.0) - 2.0, 0.0, 100.0) / 100.0;
                e.Handled = true;
                break;
        }
    }

    private void CarouselScrollBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string tag)
            return;
        var parts = tag.Split(':');
        if (parts.Length != 2 || !double.TryParse(parts[1], out double delta))
            return;
        if (FindName(parts[0]) is not ScrollViewer sv)
            return;

        SmoothScrollHorizontal(sv, delta);
    }

    private void CarouselScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv)
            return;

        // 按住 Shift 滚轮时横向丝滑滚动歌单；普通滚轮直接冒泡给外层 DiscoverView 做纵向滚动
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            SmoothScrollHorizontal(sv, -e.Delta * (320.0 / 120));
            e.Handled = true;
            return;
        }

        e.Handled = true;
        var forward = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
        {
            RoutedEvent = UIElement.MouseWheelEvent,
            Source = sender
        };
        DiscoverView.RaiseEvent(forward);
    }

    private readonly Dictionary<ScrollViewer, WheelScrollMotion> _globalSmoothScrolls = [];
    private TimeSpan? _lastWheelFrame;
    private int _wheelGeneration;

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    private static int WaitForDesktopFrame()
    {
        try { return DwmFlush(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return -1; // Reduced Windows installations may lack desktop composition.
        }
    }

    private async Task PaceWheelScrollAsync(int generation, int refreshHz)
    {
        int missedPeriods = 0;
        while (generation == _wheelGeneration)
        {
            // DWM waits on a worker. Only one UI update can be outstanding,
            // including when the window is cancelled, hidden or retargeted.
            long start = Stopwatch.GetTimestamp();
            int status = await Task.Run(WaitForDesktopFrame);
            if (generation != _wheelGeneration) return;
            double intervalMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            missedPeriods = intervalMs > 1600.0 / refreshHz ? missedPeriods + 1 : 0;
            // On remote desktops or mixed-refresh displays DWM can run on
            // a different clock. Fall back to this window's WPF renderer.
            if (status != 0 || intervalMs < 1 || missedPeriods >= 4)
            {
                CompositionTarget.Rendering += OnGlobalSmoothScrollRendering;
                return;
            }
            AdvanceWheelScroll(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        }
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        CancelTrackLocator();
        if (RoamPrompt.IsVisible) { e.Handled = true; return; }
        MarkUserActivity();

        // 音量区域 / Shift 横向滚轮由各自处理器接管，不抢占
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            return;

        if (e.OriginalSource is not DependencyObject origin)
            return;
        // A lyric or artist Run is a ContentElement, not a visual ancestor.
        while (origin is ContentElement)
        {
            if (ScrollInputParent(origin) is not { } parent) return;
            origin = parent;
        }

        // 跳过音量滑杆区
        DependencyObject? cur = origin;
        while (cur != null)
        {
            if (cur is Slider slider && (!SkinScroll.IsAncestorOf(slider) || slider.IsMouseCaptureWithin))
                return;
            if (cur == MuteBtn || cur == VolumeCard || cur == BigVolumeArea)
                return;
            cur = ScrollInputParent(cur);
        }

        // 查找最近的纵向可滚动 ScrollViewer（跳过横向歌单轮播栏，让纵滑直达外层 DiscoverView）
        if (_qualityAnchor != null && !QualityCard.IsAncestorOf(origin)) CloseQualityMenu();
        ScrollViewer? targetSv = FindVerticalScrollViewer(origin);
        if (targetSv == null && _seekTrail.Children.Count > 0 && LyricsItemsControl.IsAncestorOf(origin))
            targetSv = LyricsScrollViewer;
        if (targetSv == null || targetSv.ScrollableHeight <= 0.5)
            return;

        // 歌词页手动滚轮时暂停自动居中 3.5 秒
        double? visualOffset = null;
        if (ReferenceEquals(targetSv, LyricsScrollViewer))
        {
            visualOffset = InterruptLyricFollow();
            BeginLyricBrowse();
        }

        AddWheelScroll(targetSv, -e.Delta / 120.0 * WheelScrollMotion.DistancePerDetent, horizontal: false, visualOffset);
        e.Handled = true;
    }

    private int _prefetchPage = -1;
    private int _prefetchEpoch;

    private async void PrefetchTrackRows(object sender, ScrollChangedEventArgs e)
    {
        if (_cloudView is { Busy: false, End: false } cloud && e.VerticalChange > 0 && e.ExtentHeight - e.VerticalOffset < e.ViewportHeight * 1.6 && e.OriginalSource is ScrollViewer { TemplatedParent: ListBox })
            _ = ReadCloudPageAsync(cloud);
        if (!TracksListBox.IsVisible || _settings.UltraLowMemoryMode || _currentTracks.Count == 0 ||
            e.OriginalSource is not ScrollViewer { TemplatedParent: ListBox } ||
            e.ExtentHeight <= e.ViewportHeight || e.ViewportHeight < 1) return;
        var tracks = _currentTracks;
        double density = tracks.Count / e.ExtentHeight;
        int step = Math.Clamp((int)Math.Ceiling(e.ViewportHeight * density), 5, 24);
        int page = (int)(e.VerticalOffset * density) / step;
        if (_prefetchPage == page && e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0) return;
        int epoch = ++_prefetchEpoch;
        int direction = page < _prefetchPage ? -1 : 1;
        _prefetchPage = page;
        // WPF creates its cache rows at idle. Also cover the next viewport when a continuous drag keeps it busy.
        int start = direction > 0 ? (page + 1) * step : page * step - 1;
        int thumbnail = AsyncImage.ScaleSize(72, 36, VisualTreeHelper.GetDpi(TracksListBox).DpiScaleX);
        for (int i = 0; i < 3 * step; i++)
        {
            // Cached tasks often complete synchronously. Let input and
            // rendering run before checking the next group of covers.
            if (i > 0 && i % 6 == 0)
                await Dispatcher.Yield(DispatcherPriority.Background);
            int index = start + i * direction;
            if ((uint)index >= (uint)tracks.Count || epoch != _prefetchEpoch || _isReallyExiting ||
                !ReferenceEquals(_currentTracks, tracks) || !TracksListBox.IsVisible) return;
            await _imageCache.GetImageAsync(tracks[index].CoverUrl, thumbnail);
        }
    }

    private void EnableThumbTracking(SongListBox list)
    {
        TrackScrollPanel? dragging = null;
        list.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, e) =>
        {
            if (e.OriginalSource is not Thumb { TemplatedParent: ScrollBar { Orientation: Orientation.Vertical } })
                return;
            dragging = FindDescendant<TrackScrollPanel>(list);
            if (dragging?.ScrollOwner is not { } owner) return;
            CancelWheelScroll(owner);
            dragging.SetThumbTracking(true);
        }), true);
        void Finish()
        {
            dragging?.SetThumbTracking(false);
            dragging = null;
        }
        list.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => Finish()), true);
        list.Unloaded += (_, _) => Finish();
    }

    private static ScrollViewer? FindVerticalScrollViewer(DependencyObject start)
    {
        DependencyObject? cur = start;
        while (cur != null)
        {
            if (cur is ScrollViewer sv &&
                sv.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled &&
                sv.ScrollableHeight > 0.5)
            {
                return sv;
            }
            cur = ScrollInputParent(cur);
        }
        return null;
    }

    private static DependencyObject? ScrollInputParent(DependencyObject node) =>
        node is ContentElement content
            ? ContentOperations.GetParent(content) ?? (content as FrameworkContentElement)?.Parent
            : VisualTreeHelper.GetParent(node);

    private void AddWheelScroll(ScrollViewer viewer, double delta, bool horizontal, double? visualOffset = null)
    {
        var page = !horizontal ? viewer.Content as PanningScrollPresenter : null;
        double offset = visualOffset ?? (horizontal ? viewer.HorizontalOffset : page?.VerticalOffset ?? viewer.VerticalOffset);
        double limit = horizontal ? viewer.ScrollableWidth : viewer.ScrollableHeight;
        if (delta == 0 || !viewer.IsVisible || limit <= 0)
            return;

        bool startRendering = _globalSmoothScrolls.Count == 0;
        if (!_globalSmoothScrolls.TryGetValue(viewer, out var motion))
        {
            var trackPanel = !horizontal && viewer.TemplatedParent is ListBox
                ? FindDescendant<TrackScrollPanel>(viewer) : null;
            offset = trackPanel?.DisplayedOffset ?? offset;
            if (Math.Clamp(offset + delta, 0, limit) == offset)
                return;
            var cadence = page?.WheelCadence ?? trackPanel?.WheelCadence;
            bool preferences = viewer == SettingsScroll || viewer == SkinScroll;
            _globalSmoothScrolls[viewer] = motion = new WheelScrollMotion(horizontal, offset, trackPanel, cadence,
                trackPanel?.UseLayoutRounding == true ? VisualTreeHelper.GetDpi(trackPanel).DpiScaleY :
                preferences ? VisualTreeHelper.GetDpi(viewer).DpiScaleY : 0, preferencePanel: preferences);
        }
        motion.Add(delta, motion.TrackPanel?.DisplayedOffset ?? offset, limit, Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        if (startRendering)
        {
            if (viewer != SettingsScroll && viewer != SkinScroll &&
                page != null && _settings.TargetFps == 0 && _monitorRefreshHz > 60)
                _ = PaceWheelScrollAsync(_wheelGeneration, _monitorRefreshHz);
            else
                CompositionTarget.Rendering += OnGlobalSmoothScrollRendering;
        }
    }

    private void OnGlobalSmoothScrollRendering(object? sender, EventArgs e)
    {
        var frame = ((RenderingEventArgs)e).RenderingTime;
        if (_lastWheelFrame == frame) return;
        _lastWheelFrame = frame;
        AdvanceWheelScroll(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency, frame);
    }

    private void AdvanceWheelScroll(double now, TimeSpan? frame = null)
    {
        foreach (var (viewer, motion) in _globalSmoothScrolls)
        {
            if (viewer.IsVisible)
            {
                // Recycled song rows advance on the same display clock as WPF,
                // without a worker/UI round trip on each refresh.
                double next = frame.HasValue && (viewer == SettingsScroll || viewer == SkinScroll || motion.TrackPanel != null)
                    ? motion.OffsetAtFrame(frame.Value, now, EffectiveAnimationFps)
                    : motion.OffsetAt(now);
                if (motion.Horizontal)
                    viewer.ScrollToHorizontalOffset(Math.Clamp(next, 0, viewer.ScrollableWidth));
                else if (viewer.Content is PanningScrollPresenter page)
                    page.SetVerticalOffset(next);
                else if (motion.TrackPanel is { } panel)
                {
                    panel.Display(Math.Clamp(next, 0, viewer.ScrollableHeight), motion.Finished);
                    if (viewer.TemplatedParent is ListBox list) UpdateTrackLocator(list);
                }
                else
                    viewer.ScrollToVerticalOffset(Math.Clamp(next, 0, viewer.ScrollableHeight));
            }
            else
            {
                motion.TrackPanel?.Stop();
            }
            if (motion.Finished || !viewer.IsVisible)
                _globalSmoothScrolls.Remove(viewer);
        }
        if (_globalSmoothScrolls.Count == 0)
            StopWheelScrolling();
    }

    private void StopWheelScrolling()
    {
        _wheelGeneration++;
        CompositionTarget.Rendering -= OnGlobalSmoothScrollRendering;
        foreach (var motion in _globalSmoothScrolls.Values)
            motion.TrackPanel?.Stop();
        _globalSmoothScrolls.Clear();
        _lastWheelFrame = null;
    }

    private void CancelWheelScroll(ScrollViewer viewer)
    {
        if (_globalSmoothScrolls.Remove(viewer, out var motion))
        {
            motion.TrackPanel?.Stop();
            if (_globalSmoothScrolls.Count == 0)
                StopWheelScrolling();
        }
    }

    private void SmoothScrollHorizontal(ScrollViewer sv, double delta) =>
        AddWheelScroll(sv, delta, horizontal: true);

    #endregion
}
