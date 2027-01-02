using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public enum FreeListenScope { Off, Platform, Global }

// The key is the existing platform-specific owner hash. No entry means "ask", never "allow".
public sealed record AutoCacheChoice(bool Playback = false, bool Snapshots = false, bool Deferred = false);

public class AppSettings
{
    public static string CurrentAppVersion => BuildInfo.Version;
    public string InterfaceFont { get; set; } = "";
    public string LyricsFont { get; set; } = "";
    public bool LocalOrderAcknowledged { get; set; }
    public bool ReportQqListening { get; set; } = true;
    public bool ReportNeteaseListening { get; set; } = true;
    public FreeListenScope NeteaseFreeListenScope { get; set; } = FreeListenScope.Platform;
    public FreeListenScope QqFreeListenScope { get; set; } = FreeListenScope.Platform;
    public bool ShowFreeListenCountdown { get; set; } = true;
    public Dictionary<string, AutoCacheChoice> AutoCacheChoices { get; set; } = [];
    internal AutoCacheChoice? CacheChoice(string owner) =>
        owner is { Length: 64 } ? AutoCacheChoices.GetValueOrDefault(owner) : null;

    // Older versions stored platform defaults, including implicit true values. Keep those fields
    // for round trips only. They cannot express a user's consent for a particular account.
    public bool NeteaseAutoOfflineCache { get; set; }
    public bool QqAutoOfflineCache { get; set; }
    public bool KeepSignedIn { get; set; } = true;
    public bool FreeSnapshotAuto { get; set; }
    public int FreeSnapshotLimitMb { get; set; } = FreeSnapshotStore.DefaultLimitMb;

    // Capacity preferences still inherit the earlier shared limit.
    public bool? NeteaseSnapshotAuto { get; set; }
    public bool? QqSnapshotAuto { get; set; }
    public int? NeteaseSnapshotMb { get; set; }
    public int? QqSnapshotMb { get; set; }
    internal int SnapshotLimit(MusicSource source)
    {
        int? selected = source == MusicSource.QQ ? QqSnapshotMb : NeteaseSnapshotMb;
        return selected is >= 256 and <= FreeSnapshotStore.MaximumLimitMb
            ? selected.Value : FreeSnapshotStore.Limit(FreeSnapshotLimitMb);
    }

    public HashSet<string> SourceLocks { get; set; } = [];
    public Dictionary<string, DateTime> RecentSync { get; set; } = [];
    public bool SmartSourceFallback { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
    public string UpdateChannel { get; set; } = UpdateConfig.Stable;
    public DateTimeOffset? LastUpdateCheck { get; set; }
    public string? LastCheckedChannel { get; set; }

    public string LastSeenVersion { get; set; } = string.Empty;
    public bool ShowAtLogin { get; set; }
    public bool ResumeAtLogin { get; set; } = true;
    public bool DeepSaver { get; set; }
    public string PerformanceMode { get; set; } = "";
    public bool DetectFullscreenGames { get; set; } = true;
    public bool SwitchForGames { get; set; } = true;
    public bool RestoreAfterGame { get; set; } = true;
    public bool ShowResourceUsage { get; set; } = true;
    public string[] GamePrograms { get; set; } = [];
    internal PowerProfile Profile => PerformancePolicy.Parse(PerformanceMode, AutoBackgroundSaver, DeepSaver);
    public string WatchedMusicFolder { get; set; } = "";
    public string BufferDirectory { get; set; } = "";
    public string MusicDownloadDirectory { get; set; } = "";
    public string CacheMode { get; set; } = "Adaptive";
    public int CacheProvider { get; set; } = 4;
    public int CacheTotal { get; set; } = 8;
    public int CacheBackground { get; set; } = 4;
    public int SongCacheLimitMb { get; set; } = 2048;
    public bool StartInBackground { get; set; }
    public MusicSource ActiveSource { get; set; } = MusicSource.Netease;
    // RosePaper (默认绯红浅白), Porcelain, DynamicLight, Carbon, PureBlack, Dynamic
    public AppearanceProfile? Appearance { get; set; }
    public List<SavedAppearance> AppearanceLibrary { get; set; } = [];
    public string WallpaperPath { get; set; } = "";
    public Dictionary<string, string> LocalWallpapers { get; set; } = [];
    public string ThemePreset { get; set; } = "RosePaper";
    // "CinematicCover"（流光氛围）或 "DominantBlur"（主色纯晕）
    public string LyricsBackgroundStyle { get; set; } = "CinematicCover";
    // 全局液态毛玻璃画质档位："Off"（关 - 极速） / "Standard"（标准 - 默认） / "High"（强 - 实时液态折射）
    public string GlassIntensity { get; set; } = "Standard";
    public bool GlassQualityUserCustomized { get; set; } = false;
    public bool EnableAmbientMotion { get; set; } = true;
    public bool IsSidebarCollapsed { get; set; } = false;
    public HashSet<string> HiddenSidebarItems { get; set; } = [];
    public string LocalMusicSection { get; set; } = "Songs";
    public bool SkipRoamConfirmation { get; set; }
    public bool ExclusiveOutput { get; set; }
    public Dictionary<string, ListeningProfile> ListeningProfiles { get; set; } = new();
    public string OutputDeviceId { get; set; } = string.Empty;
    public bool EnableCoverRhythm { get; set; }
    public bool EnableLyricsVisualizer { get; set; } = true;
    public bool AutoMatchLocalLyrics { get; set; } = true;
    public bool AllowDirectReads { get; set; }
    public bool LineLyrics { get; set; }
    public Dictionary<string, int> SongSweepModes { get; set; } = [];
    public bool PinDesktopLyrics { get; set; } = true;
    // Keep old values for downgrade compatibility only. Fullscreen no longer
    // implicitly disables desktop lyrics.
    public bool HideLyricsInGames { get; set; }
    public bool HideLyricsInFullscreen { get; set; }
    public bool WaitForNextLyric { get; set; }
    public int LyricSweepPace { get; set; } = 1; // Legacy index, only read until the first adjustment.
    public double? LyricSweepSpeedPercent { get; set; }
    public bool EstimateLyricSweep { get; set; } = true;
    public bool EnableLyricBlur { get; set; } = true;
    public int LyricBlurStrengthPercent { get; set; } = 100;
    public int LyricsSizePercent { get; set; } = 100;
    public bool EnableHdrHighlights { get; set; }
    public int HdrBaseBrightness { get; set; } = 100;
    public int HdrLyricBoost { get; set; } = 70;
    internal static bool IsManualLyricPeak(int nits) => nits is 800 or 1000 or 1200 or 1500 or 2000 or 2500 or 3000;
    public int HdrLyricPeakNits { get; set; } // 0 follows the display, preset values refer to the signal.
    public int HdrCoverBoost { get; set; } = 38;
    public int LyricOffsetStepMs { get; set; } = 100;
    public int GlobalLyricOffsetSteps { get; set; }
    public Dictionary<string, int> SongLyricOffsetSteps { get; set; } = [];
    public bool AutoHideImmersiveControls { get; set; } = true;
    public bool AutoHideOnLyricsPage { get; set; } = true;
    public bool AutoHideOnCoverFocusPage { get; set; } = true;
    public bool AutoBackgroundSaver { get; set; } = true;
    public bool UltraLowMemoryMode { get; set; } = false;
    // 0 = 垂直同步（自动匹配显示器原生刷新率），或固定档位 30 / 60 / 120
    public int TargetFps { get; set; } = 0;
    public string WindowPresentation { get; set; } = "Auto";
    public int PauseFadeMs { get; set; } = 650;
    public bool EnableGlobalHotkeys { get; set; } = false;
    public string HotkeyPlayPause { get; set; } = "Ctrl+Shift+Space";
    public string HotkeyNext { get; set; } = "Ctrl+Shift+Right";
    public string HotkeyPrev { get; set; } = "Ctrl+Shift+Left";
    public string HotkeyVolUp { get; set; } = "Ctrl+Shift+Up";
    public string HotkeyVolDown { get; set; } = "Ctrl+Shift+Down";
    public string HotkeyDesktopLyrics { get; set; } = "Ctrl+Shift+L";
    public double Volume { get; set; } = 0.75;
    public bool IsMuted { get; set; } = false;
    public SavedTrackSnapshot? LastTrack { get; set; }
    public double LastPositionSeconds { get; set; } = 0;
    // Keep the row in the same atomic checkpoint as the song and position.
    // Missing = legacy install. -1 = explicitly cleared, even if startup_cache.json is stale.
    public int? LastQueueIndex { get; set; }
    internal bool QueueWasCleared => LastQueueIndex == -1 && LastTrack == null;

    internal void ClearLastPlayback()
    {
        LastTrack = null;
        LastPositionSeconds = 0;
        LastQueueIndex = -1;
    }

    internal TrackItem RestoreQueueRow(List<TrackItem> queue, TrackItem saved)
    {
        // Queue edits and progress saves run independently. Never trust a stale index
        // without checking the platform, song, cloud copy and owner as well.
        int index = LastQueueIndex ?? -1;
        if (index < 0 || index >= queue.Count || !AudioPlayerService.SameSong(queue[index], saved))
        {
            index = queue.FindIndex(t => AudioPlayerService.SameSong(t, saved) && t.OfflineOnly == saved.OfflineOnly);
            if (index < 0) index = queue.FindIndex(t => AudioPlayerService.SameSong(t, saved));
        }
        if (index < 0)
        {
            queue.Insert(0, saved);
            return saved;
        }
        if (queue[index].OfflineOnly != saved.OfflineOnly) queue[index] = saved;
        return queue[index];
    }
    // Written in the same atomic snapshot as the song and position. Only the
    // matching updater restart may consume it. Normal launches never autoplay.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? UpdateResumeId { get; set; }

    internal bool TakeUpdateResume(string[] args)
    {
        string? id = UpdateResumeId;
        UpdateResumeId = null;
        int index = Array.IndexOf(args, "--after-update");
        return LastTrack != null && Guid.TryParseExact(id, "N", out _) &&
               index >= 0 && index + 1 < args.Length && args[index + 1] == id;
    }

    // A paused device can return zero after the output has been released. Retain
    // the last saved timestamp only for the same song and a nonzero displayed position.
    internal void RememberTrack(TrackItem current, double seconds, bool playing, bool showingProgress, int? queueIndex = null)
    {
        if (seconds > 0 || playing || !showingProgress || LastTrack == null ||
            LastTrack.CloudOwnerId != current.CloudOwnerId || LastTrack.CloudSongId != current.CloudSongId || LastTrack.Id != current.Id || LastTrack.Source != current.Source)
            LastPositionSeconds = Math.Max(0, seconds);
        LastTrack = SavedTrackSnapshot.FromPlayback(current);
        LastQueueIndex = queueIndex >= 0 ? queueIndex : null;
    }

    public int LastPlayMode { get; set; } = 0;
    private AudioQuality _quality = AudioQuality.ExHigh;
    public AudioQuality Quality
    {
        get => _quality;
        set => _quality = value == AudioQuality.QqPremium ? AudioQuality.ExHigh : value;
    }
    private AudioQuality _qqQuality = AudioQuality.ExHigh;
    public AudioQuality QQQuality
    {
        get => _qqQuality;
        set => _qqQuality = value.ForQqPreference();
    }
    public bool ShowLyricsTranslation { get; set; } = true;
    public bool ShowLyricsRomanization { get; set; }

    // 桌面顶层歌词设置（特调版默认最小化自动开启；标准版默认关闭）
    public bool? DesktopLyricsOnMinimize { get; set; }
    // 鼠标穿透模式（开启后悬停不显示任何按钮/背板，鼠标直接穿透点击底层应用）
    public bool DesktopLyricsClickThrough { get; set; } = false;
    // Keep the old style and dimensions until the desktop window imports them.
    public string DesktopLyricsStyle { get; set; } = "Single";
    public DesktopLyricsOptions DesktopLyrics { get; set; } = new();
    public double DesktopLyricsFontSize { get; set; } = 26.0;
    public double DesktopLyricsImmersiveFontSize { get; set; } = 22.0;
    public double DesktopLyricsOpacity { get; set; } = 0.92;
    public double DesktopLyricsWidth { get; set; } = 740.0;
    public double DesktopLyricsHeight { get; set; } = 152.0;
    public double DesktopLyricsImmersiveWidth { get; set; } = 460.0;
    public double DesktopLyricsImmersiveHeight { get; set; } = 360.0;
    public double? DesktopLyricsLeft { get; set; }
    public double? DesktopLyricsTop { get; set; }
}

/// <summary>用于持久化“上次播放曲目”的精简快照（JSON 体积 < 400B）。</summary>
public class SavedTrackSnapshot
{
    // Only queue/resume snapshots persist the choice of playing from the offline list.
    // A song copied to a playlist must remain a normal platform reference.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool OfflineOnly { get; set; }

    internal static SavedTrackSnapshot FromPlayback(TrackItem song)
    {
        var snapshot = FromTrack(song);
        snapshot.OfflineOnly = song.OfflineOnly;
        return snapshot;
    }

    public bool IsImported { get; set; }
    public long Id { get; set; }
    public long CloudSongId { get; set; }
    public long CloudOwnerId { get; set; }
    public MusicSource Source { get; set; } = MusicSource.Netease;
    public string ExternalId { get; set; } = string.Empty;
    public string MediaMid { get; set; } = string.Empty;
    public string LocalFilePath { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Artists { get; set; } = string.Empty;
    public long PrimaryArtistId { get; set; }
    public string PrimaryArtistName { get; set; } = string.Empty;
    public string ExternalArtistId { get; set; } = string.Empty;
    public string ExternalAlbumId { get; set; } = string.Empty;
    public long AlbumId { get; set; }
    public string Album { get; set; } = string.Empty;
    public string CoverUrl { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    public int Fee { get; set; }

    public static SavedTrackSnapshot FromTrack(TrackItem t) => new()
    {
        Id = t.Id, CloudSongId = t.CloudSongId, CloudOwnerId = t.CloudOwnerId,
        Source = t.Source,
        IsImported = t.IsImported,
        ExternalId = t.ExternalId,
        MediaMid = t.MediaMid,
        LocalFilePath = t.LocalReference,
        Name = t.Name,
        Artists = t.Artists,
        PrimaryArtistId = t.PrimaryArtistId,
        PrimaryArtistName = t.PrimaryArtistName,
        ExternalArtistId = t.ExternalArtistId,
        ExternalAlbumId = t.ExternalAlbumId,
        AlbumId = t.AlbumId,
        Album = t.Album,
        CoverUrl = t.CoverUrl,
        DurationMs = t.DurationMs,
        Fee = t.Fee
    };

    public TrackItem ToTrackItem() => ToTrackItem(false);

    internal TrackItem ToPlaybackTrack() => ToTrackItem(OfflineOnly);

    private TrackItem ToTrackItem(bool offlineOnly) => new()
    {
        OfflineOnly = offlineOnly,
        Id = Id, CloudSongId = CloudSongId, CloudOwnerId = CloudOwnerId,
        Source = Source,
        IsImported = IsImported,
        ExternalId = ExternalId,
        MediaMid = MediaMid,
        LocalFilePath = LocalFilePath,
        Name = Name,
        Artists = Artists,
        PrimaryArtistId = PrimaryArtistId,
        PrimaryArtistName = PrimaryArtistName,
        ExternalArtistId = ExternalArtistId,
        ExternalAlbumId = ExternalAlbumId,
        AlbumId = AlbumId,
        Album = Album,
        CoverUrl = CoverUrl,
        DurationMs = DurationMs,
        Fee = Fee
    };
}

public class SavedQueueSnapshot
{
    public string SourceName { get; set; } = string.Empty;
    public List<SavedTrackSnapshot> Tracks { get; set; } = [];
}

public static class AppSettingsService
{
    private static readonly string SettingsPath = Path.Combine(AppPaths.DataDirectory, "settings.json");

    private static bool _protectSettings;
    public static AppSettings Load()
    {
        lock (_saveLock) return LoadCore();
    }

    private static AppSettings LoadCore()
    {
        _protectSettings = false;
        try
        {
            // Windows can refuse to replace an open destination. Coordinate the short
            // file read with the atomic rename, leaving parsing outside the write lock.
            string? json = null;
            for (int attempt = 0; ; attempt++)
            {
                try { json = File.ReadAllText(SettingsPath); break; }
                catch (FileNotFoundException) { break; }
                catch (DirectoryNotFoundException) { break; }
                catch (IOException) when (attempt < 3) { Thread.Sleep(40); }
            }
            if (json != null)
            {
                using var doc = JsonDocument.Parse(json);
                var settings = doc.RootElement.Deserialize<AppSettings>() ?? throw new JsonException();
                if (!Enum.IsDefined(settings.NeteaseFreeListenScope)) settings.NeteaseFreeListenScope = FreeListenScope.Off;
                if (!Enum.IsDefined(settings.QqFreeListenScope)) settings.QqFreeListenScope = FreeListenScope.Off;
                settings.SongCacheLimitMb = SongFileStore.Limit(settings.SongCacheLimitMb);
                if (settings.FreeSnapshotLimitMb is < 256 or > FreeSnapshotStore.MaximumLimitMb)
                    settings.FreeSnapshotLimitMb = FreeSnapshotStore.DefaultLimitMb;
                PerformancePolicy.Select(settings, settings.Profile);
                settings.GamePrograms = PerformancePolicy.CleanNames(settings.GamePrograms);
                settings.HdrBaseBrightness = Math.Clamp(settings.HdrBaseBrightness, 50, 150);
                settings.HdrLyricBoost = Math.Clamp(settings.HdrLyricBoost, 0, 100);
                if (!AppSettings.IsManualLyricPeak(settings.HdrLyricPeakNits))
                    settings.HdrLyricPeakNits = 0;
                settings.HdrCoverBoost = Math.Clamp(settings.HdrCoverBoost, 0, 150);
                settings.DesktopLyrics ??= new();
                settings.DesktopLyrics.Normalize();
            // Migrate the legacy independent switch once. Unlock must always restore input.
            settings.DesktopLyrics.Locked |= settings.DesktopLyricsClickThrough;
            settings.DesktopLyricsClickThrough = false;
                settings.DesktopLyrics.HideOnGame = settings.HideLyricsInGames;
                // Older installs stored this preference only on the main settings page.
                if (doc.RootElement.TryGetProperty(nameof(AppSettings.DesktopLyrics), out var desktop) &&
                    desktop.ValueKind == JsonValueKind.Object &&
                    desktop.TryGetProperty(nameof(DesktopLyricsOptions.HideOnFullscreen), out _))
                    settings.HideLyricsInFullscreen = settings.DesktopLyrics.HideOnFullscreen;
                else
                    settings.DesktopLyrics.HideOnFullscreen = settings.HideLyricsInFullscreen;
                settings.SongLyricOffsetSteps ??= [];
                settings.SongSweepModes ??= [];
            settings.SourceLocks ??= [];
            settings.AutoCacheChoices ??= [];
            settings.RecentSync ??= [];
                // Versions without a unit stored half-seconds. Preserve the
                // audible delay and save tenths from now on.
                if (!doc.RootElement.TryGetProperty(nameof(AppSettings.LyricOffsetStepMs), out _) ||
                    settings.LyricOffsetStepMs == 500)
                {
                    settings.LyricOffsetStepMs = 100;
                    static int Tenths(int old) => (int)Math.Clamp(5L * old, int.MinValue, int.MaxValue);
                    settings.GlobalLyricOffsetSteps = Tenths(settings.GlobalLyricOffsetSteps);
                    foreach (string key in settings.SongLyricOffsetSteps.Keys)
                        settings.SongLyricOffsetSteps[key] = Tenths(settings.SongLyricOffsetSteps[key]);
                }
                if (!Enum.IsDefined(settings.ActiveSource))
                    settings.ActiveSource = MusicSource.Netease;
                return settings;
            }
            // Only a fresh install follows the build channel. Keep the saved choice on upgrade.
            return new AppSettings { UpdateChannel = BuildInfo.ReleaseChannel };
        }
        catch (JsonException)
        {
            try
            {
                var backup = SettingsPath + ".corrupt";
                if (File.Exists(backup)) backup += "." + Guid.NewGuid().ToString("N");
                File.Copy(SettingsPath, backup);
            }
            catch { _protectSettings = true; }
        }
        catch { _protectSettings = true; }
        return new AppSettings();
    }

    private static readonly object _saveLock = new();
    private static long _saveVersion;
    private static long _writtenVersion;

    private static void WriteSettings(string json, long version)
    {
        try
        {
            lock (_saveLock)
            {
                // 较早排队的播放进度快照不能覆盖刚保存的音源选择。
                if (_protectSettings || version <= _writtenVersion) return;
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
                var tempPath = SettingsPath + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, SettingsPath, overwrite: true);
                _writtenVersion = version;
            }
        }
        catch { }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            long version = Interlocked.Increment(ref _saveVersion);
            WriteSettings(JsonSerializer.Serialize(settings), version);
        }
        catch { }
    }

    public static void SaveAsync(AppSettings settings)
    {
        try
        {
            long version = Interlocked.Increment(ref _saveVersion);
            string json = JsonSerializer.Serialize(settings);
            _ = Task.Run(() => WriteSettings(json, version));
        }
        catch { }
    }

    private static readonly string LastQueuePath = Path.Combine(AppPaths.DataDirectory, "last_queue.json");

    public static void SaveLastQueue(string sourceName, IReadOnlyList<TrackItem> queue) =>
        SaveLastQueue(sourceName, queue, LastQueuePath);

    internal static void SaveLastQueue(string sourceName, IReadOnlyList<TrackItem> queue, string path)
    {
        lock (_saveLock) SaveQueueCore(sourceName, queue, path);
    }

    private static void SaveQueueCore(string sourceName, IReadOnlyList<TrackItem> queue, string path)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (queue.Count == 0) { File.Delete(path); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Serialize the full selection incrementally and never replace a good queue with a partial write.
            using (var stream = File.Create(temp))
                JsonSerializer.Serialize(stream, new
                {
                    SourceName = sourceName ?? string.Empty,
                    Tracks = queue.Select(SavedTrackSnapshot.FromPlayback)
                });
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Error("Queue", "Unable to persist queue", ex);
            try { File.Delete(temp); } catch { }
        }
    }

    public static (string SourceName, List<TrackItem> Tracks) LoadLastQueue() => LoadLastQueue(LastQueuePath);

    internal static (string SourceName, List<TrackItem> Tracks) LoadLastQueue(string path)
    {
        try
        {
            if (!File.Exists(path))
                return (string.Empty, []);
            using var file = File.OpenRead(path);
            var payload = JsonSerializer.Deserialize<SavedQueueSnapshot>(file);
            if (payload?.Tracks == null || payload.Tracks.Count == 0)
                return (string.Empty, []);
            return (payload.SourceName ?? string.Empty, payload.Tracks.Select(t => t.ToPlaybackTrack()).ToList());
        }
        catch
        {
            return (string.Empty, []);
        }
    }

    // Before WPF creates the HWND, its effective DPI may still be 96.
    // Use physical pixels, independent of the desktop scaling factor.
    internal static long GetPrimaryDisplayPixels()
    {
        var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        return EnumDisplaySettingsW(null, -1, ref dm) ? (long)dm.dmPelsWidth * dm.dmPelsHeight : 0;
    }

    /// <summary>通过 Win32 EnumDisplaySettings 读取主显示器真实物理刷新率（Hz），用于真正意义上的垂直同步。</summary>
    public static int GetMonitorRefreshRate()
    {
        try
        {
            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettingsW(null, -1, ref dm) && dm.dmDisplayFrequency >= 30 && dm.dmDisplayFrequency <= 480)
                return (int)dm.dmDisplayFrequency;
        }
        catch { }
        return 60;
    }

    /// <summary>获取窗口当前所在显示器的工作区物理像素矩形（rcWork，自动适配多屏不同分辨率与任务栏位置）。</summary>
    public static bool TryGetMonitorWorkAreaPixels(IntPtr hwnd, out int left, out int top, out int width, out int height)
    {
        left = top = width = height = 0;
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            IntPtr hMon = MonitorFromWindow(hwnd, 2);
            if (hMon != IntPtr.Zero)
            {
                var mi = new MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
                if (GetMonitorInfoW(hMon, ref mi))
                {
                    left = mi.rcWork.Left;
                    top = mi.rcWork.Top;
                    width = mi.rcWork.Right - mi.rcWork.Left;
                    height = mi.rcWork.Bottom - mi.rcWork.Top;
                    return width > 0 && height > 0;
                }
            }
        }
        catch { }
        return false;
    }

    /// <summary>极轻量获取窗口当前所在显示器句柄（仅 1 次 ~0.5μs 句柄查询，用于拖动时快速短路零开销）。</summary>
    public static IntPtr GetMonitorHandleForWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        try { return MonitorFromWindow(hwnd, 2); } catch { return IntPtr.Zero; }
    }

    /// <summary>
    /// 根据显示器句柄读取该屏幕的真实物理刷新率（Hz），仅在跨屏瞬间调用一次。
    /// </summary>
    public static int GetMonitorRefreshRateForHandle(IntPtr monitorHandle)
    {
        if (monitorHandle != IntPtr.Zero)
        {
            try
            {
                var mi = new MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
                if (GetMonitorInfoW(monitorHandle, ref mi) && !string.IsNullOrEmpty(mi.szDevice))
                {
                    var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                    if (EnumDisplaySettingsW(mi.szDevice, -1, ref dm) && dm.dmDisplayFrequency >= 30 && dm.dmDisplayFrequency <= 480)
                        return (int)dm.dmDisplayFrequency;
                }
            }
            catch { }
        }
        return GetMonitorRefreshRate();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    private delegate bool MonitorCallback(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorCallback callback, IntPtr data);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    internal static (int X, int Y, int Width, int Height)? OtherMonitorWorkArea(IntPtr excluded)
    {
        if (excluded == IntPtr.Zero || GetSystemMetrics(80) < 2) return null; // SM_CMONITORS
        (int, int, int, int)? area = null;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            if (monitor == excluded) return true;
            var mi = new MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
            if (!GetMonitorInfoW(monitor, ref mi)) return true;
            var r = mi.rcWork;
            if (r.Right <= r.Left || r.Bottom <= r.Top) return true;
            area = (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            return false;
        }, IntPtr.Zero);
        return area;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? deviceName, int modeNum, ref DEVMODE devMode);
}
