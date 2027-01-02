using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace CloudLitePlayer.Models;

public enum AudioQuality
{
    Standard,
    Higher,
    ExHigh,
    Lossless,
    HiRes,
    Spatial,
    Master,
    // Append only. Old settings persist numeric quality IDs.
    Sky,
    Dolby,
    // QQ's independent stereo preference. Never send it as a NetEase API level.
    QqPremium
}

public static class AudioQualityExtensions
{
    // QQ merged its old preference into Master. Netease's separate HR level keeps its ID.
    internal static AudioQuality ForQqPreference(this AudioQuality q) => q switch
    {
        AudioQuality.HiRes => AudioQuality.Master,
        AudioQuality.Higher or AudioQuality.Sky or AudioQuality.Dolby => AudioQuality.ExHigh,
        _ => Enum.IsDefined(q) ? q : AudioQuality.ExHigh
    };

    internal static bool IncludesStream(this AudioQuality preference, MusicSource source, AudioQuality? actual) =>
        preference == actual && (source == MusicSource.QQ || preference != AudioQuality.QqPremium);

    public static string ToApiLevel(this AudioQuality q) => q switch
    {
        AudioQuality.Standard => "standard",
        AudioQuality.Higher => "higher",
        AudioQuality.ExHigh => "exhigh",
        AudioQuality.Lossless => "lossless",
        AudioQuality.HiRes => "hires",
        AudioQuality.Spatial => "jyeffect",
        AudioQuality.Sky => "sky",
        AudioQuality.Dolby => "dolby",
        AudioQuality.Master => "jymaster",
        _ => "exhigh"
    };

    public static AudioQuality? FromApiLevel(string? level) => (level ?? string.Empty).ToLowerInvariant() switch
    {
        "jymaster" => AudioQuality.Master,
        "jyeffect" => AudioQuality.Spatial,
        "sky" => AudioQuality.Sky,
        "dolby" => AudioQuality.Dolby,
        "hires" => AudioQuality.HiRes,
        "lossless" => AudioQuality.Lossless,
        "exhigh" => AudioQuality.ExHigh,
        "higher" => AudioQuality.Higher,
        "standard" => AudioQuality.Standard,
        _ => null
    };

    public static string ToDisplayName(this AudioQuality q, MusicSource source = MusicSource.Netease)
    {
        if (source == MusicSource.QQ)
        {
            return q switch
            {
                AudioQuality.Master => "臻品母带",
                AudioQuality.QqPremium => "臻品音质",
                AudioQuality.Spatial => "臻品全景声",
                AudioQuality.HiRes => "Hi-Res 品质",
                AudioQuality.Lossless => "SQ 无损",
                AudioQuality.ExHigh or AudioQuality.Higher => "HQ 高品质",
                AudioQuality.Standard => "标准品质",
                _ => "HQ 高品质"
            };
        }

        return q switch
        {
            AudioQuality.Master => "超清母带",
            AudioQuality.Spatial => "高清臻音",
            AudioQuality.Sky => "沉浸环绕声",
            AudioQuality.Dolby => "臻音全景",
            AudioQuality.HiRes => "HR 高解析无损",
            AudioQuality.Lossless => "无损",
            AudioQuality.ExHigh => "极高",
            AudioQuality.Higher => "较高",
            AudioQuality.Standard => "标准",
            _ => "极高"
        };
    }

    public static string ToBadgeText(this AudioQuality q, MusicSource source = MusicSource.Netease)
    {
        if (source == MusicSource.QQ)
            return q.ToDisplayName(MusicSource.QQ);

        return q switch
        {
            AudioQuality.Master => "超清母带",
            AudioQuality.Spatial => "高清臻音",
            AudioQuality.Sky => "沉浸环绕声",
            AudioQuality.Dolby => "臻音全景",
            AudioQuality.HiRes => "HR 高解析无损",
            AudioQuality.Lossless => "无损音质",
            AudioQuality.ExHigh => "极高音质",
            AudioQuality.Higher => "较高音质",
            AudioQuality.Standard => "标准音质",
            _ => "极高音质"
        };
    }
}

public enum MusicSource
{
    Netease,
    QQ,
    Local
}

public enum PlayMode
{
    Sequential,
    SingleLoop,
    Shuffle,
    Heartbeat
}

public class ArtistRef
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    /// <summary>QQ 音乐侧用来定位歌手的 mid（网易云为空字符串）。</summary>
    public string ExternalId { get; set; } = string.Empty;
    public bool HasTrailingSeparator { get; set; }
    public bool IsLocal { get; set; }
}

internal sealed record SongLevel(double Db, double? Peak, string Source);

public class TrackItem : INotifyPropertyChanged
{
    internal bool OfflineOnly { get; init; }
    internal volatile SongLevel? PlaybackLevel;
    public long CloudSongId { get; set; }
    public long CloudOwnerId { get; set; }
    public long Id { get; set; }
    /// <summary>曲目来源；Id 与 ExternalId 都只在各自来源内唯一。</summary>
    public MusicSource Source { get; set; } = MusicSource.Netease;
    /// <summary>本地歌曲的原文件绝对路径；导入只建立索引，不复制音频。</summary>
    internal string LocalReference { get; private set; } = "";
    public string LocalFilePath
    {
        get => IsLocal ? Services.LocalLocations.Resolve(LocalReference) : LocalReference;
        set { LocalReference = value ?? ""; _localArtwork = null; }
    }
    public bool IsLocal => Source == MusicSource.Local;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsImported { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public LocalTrackTags? LocalTags { get; set; }
    /// <summary>源站自己的标识（QQ 音乐是 songmid），网易云曲目留空。</summary>
    public string ExternalId { get; set; } = string.Empty;
    /// <summary>QQ 音乐音频文件标识（file.media_mid，常与 songmid 不同，取直链必须用它）；网易云曲目留空。</summary>
    public string MediaMid { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Artists { get; set; } = string.Empty;
    public long PrimaryArtistId { get; set; }
    public string PrimaryArtistName { get; set; } = string.Empty;
    /// <summary>QQ 音乐的歌手 mid（歌手主页/关注用）；网易云曲目留空。</summary>
    public string ExternalArtistId { get; set; } = string.Empty;
    /// <summary>QQ 音乐的专辑 mid（专辑页用）；网易云曲目留空。</summary>
    public string ExternalAlbumId { get; set; } = string.Empty;

    private List<ArtistRef>? _artistList;
    public List<ArtistRef> ArtistList
    {
        get
        {
            if (_artistList is { Count: > 0 })
                return _artistList;
            // Fallback for older cached tracks without ArtistList
            var parts = IsLocal ? Services.LocalMusicCatalog.Artists(Artists) : Artists.Split([" / ", "/"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            _artistList = parts.Select((name, i) => new ArtistRef
            {
                Id = i == 0 ? PrimaryArtistId : 0,
                Name = name,
                IsLocal = IsLocal,
                HasTrailingSeparator = i < parts.Length - 1
            }).ToList();
            return _artistList;
        }
        set => _artistList = value;
    }

    public long AlbumId { get; set; }
    public string Album { get; set; } = string.Empty;
    private string? _localArtwork;
    private int _localCoverGeneration;
    private string _coverUrl = string.Empty;
    public string CoverUrl
    {
        get
        {
            if (!IsLocal || string.IsNullOrWhiteSpace(LocalReference)) return _coverUrl;
            var generation = Services.LocalArtwork.Generation;
            if (_localArtwork == null || _localCoverGeneration != generation)
            {
                _localArtwork = Services.LocalArtwork.Register(LocalReference, Id);
                _localCoverGeneration = generation;
            }
            return _localArtwork;
        }
        set
        {
            if (_coverUrl != value)
            {
                _coverUrl = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ThumbCoverUrl));
            }
        }
    }
    public string ThumbCoverUrl => string.IsNullOrWhiteSpace(CoverUrl)
        ? string.Empty
        : (IsLocal ? CoverUrl : Source == MusicSource.QQ
            ? CoverUrl.Replace("R300x300", "R150x150", StringComparison.OrdinalIgnoreCase)
            : CoverUrl.Contains("param=", StringComparison.OrdinalIgnoreCase)
                ? CoverUrl
                : $"{CoverUrl}{(CoverUrl.Contains('?') ? "&" : "?")}param=80y80");
    public long DurationMs { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int ReportedTiers { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int HiResSampleRate { get; set; }
    public int Fee { get; set; }
    public int Index { get; set; }
    public string IndexText => Index > 0 ? Index.ToString("D2") : string.Empty;

    public string DurationText
    {
        get
        {
            var ts = TimeSpan.FromMilliseconds(DurationMs);
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
        }
    }

    public string VipBadge => Fee == 1 ? "VIP" : string.Empty;

    private bool _isBatchChecked;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsBatchChecked
    {
        get => _isBatchChecked;
        set
        {
            if (_isBatchChecked == value) return;
            _isBatchChecked = value;
            OnPropertyChanged();
        }
    }

    private bool _isPlaying;
    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            if (_isPlaying != value)
            {
                _isPlaying = value;
                OnPropertyChanged();
            }
        }
    }

    private bool _isLiked;
    public bool IsLiked
    {
        get => _isLiked;
        set
        {
            if (_isLiked != value)
            {
                _isLiked = value;
                OnPropertyChanged();
            }
        }
    }

    // A repeated reference needs its own WPF container identity, without
    // forwarding notifications to views bound to the original row.
    internal TrackItem CopyQueueRow()
    {
        var copy = (TrackItem)MemberwiseClone();
        copy.PropertyChanged = null;
        copy._isPlaying = copy._isBatchChecked = false;
        return copy;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class PlaylistItem : INotifyPropertyChanged
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;

    /// <summary>所属音源；侧边栏里的歌单按当前音源切换。</summary>
    public MusicSource Source { get; set; } = MusicSource.Netease;

    /// <summary>音源内的原始 id（QQ 音乐是 dissid，专门用于取歌单歌曲）。</summary>
    public string ExternalId { get; set; } = string.Empty;

    /// <summary>QQ 音乐的 dirId（201 为收藏），或网易云的 specialType（0 为普通歌单）。</summary>
    public int ExternalKind { get; set; }
    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive != value)
            {
                _isActive = value;
                OnPropertyChanged();
            }
        }
    }
    private string _coverUrl = string.Empty;
    public string CoverUrl
    {
        get => _coverUrl;
        set
        {
            if (_coverUrl != value)
            {
                _coverUrl = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ThumbCoverUrl));
            }
        }
    }
    public string ThumbCoverUrl => string.IsNullOrWhiteSpace(CoverUrl)
        ? string.Empty
        : (Source == MusicSource.QQ
            ? CoverUrl.Replace("R300x300", "R150x150", StringComparison.OrdinalIgnoreCase)
            : CoverUrl.Contains("param=", StringComparison.OrdinalIgnoreCase)
                ? CoverUrl
                : $"{CoverUrl}{(CoverUrl.Contains('?') ? "&" : "?")}param=80y80");

    private int _importedCount;
    [System.Text.Json.Serialization.JsonIgnore]
    public int ImportedCount
    {
        get => _importedCount;
        set
        {
            if (_importedCount == value) return;
            _importedCount = value;
            OnPropertyChanged(nameof(TotalTrackCount));
        }
    }
    [System.Text.Json.Serialization.JsonIgnore]
    public int TotalTrackCount => TrackCount + ImportedCount;

    private int _trackCount;
    public int TrackCount
    {
        get => _trackCount;
        set
        {
            if (_trackCount != value)
            {
                _trackCount = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(TotalTrackCount));
            }
        }
    }

    public long PlayCount { get; set; }
    public string PlayCountText => PlayCount switch
    {
        >= 100_000_000 => $"{PlayCount / 100_000_000.0:0.#}亿",
        >= 10_000 => $"{PlayCount / 10_000}万",
        > 0 => PlayCount.ToString(),
        _ => string.Empty
    };
    public string UpdateFrequency { get; set; } = string.Empty;
    public string CreatorName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool IsMine { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class UserProfile
{
    public long UserId { get; set; }
    public string Nickname { get; set; } = string.Empty;
    public string AvatarUrl { get; set; } = string.Empty;
    public int VipType { get; set; }
    // Only a fresh, explicit membership response can authorize automatic listening reminders.
    internal bool MembershipKnown { get; set; }
    public bool IsLoggedIn => UserId > 0;
}

// UTF-16 ranges index the displayed line. QQ supplies absolute song times in milliseconds.
public readonly record struct LyricWord(int Offset, int Length, int StartMs, int DurationMs);

public class LyricLine : INotifyPropertyChanged
{
    public TimeSpan Time { get; set; }
    public string Text { get; set; } = string.Empty;
    // Keep the vocal boundary even when the user disables word-by-word painting.
    // Overlapping tokens can finish out of order. Compute this once per row.
    internal TimeSpan? VocalStart { get; init; }
    internal TimeSpan? VocalEnd { get; init; }
    public IReadOnlyList<LyricWord> Words
    {
        get;
        init
        {
            field = value;
            if (value == null) return;
            int start = int.MaxValue;
            long end = long.MinValue;
            foreach (var word in value)
            {
                if (word.DurationMs <= 0) continue;
                start = Math.Min(start, word.StartMs);
                end = Math.Max(end, (long)word.StartMs + word.DurationMs);
            }
            if (end == long.MinValue) return;
            VocalStart = TimeSpan.FromMilliseconds(start);
            VocalEnd = TimeSpan.FromMilliseconds(end);
        }
    } = [];
    internal bool IsCredit { get; init; }
    public string Translation { get; set; } = string.Empty;
    public bool HasTranslation => !string.IsNullOrWhiteSpace(Translation);

    public string Romanization { get; set; } = string.Empty;
    public bool HasRomanization => !string.IsNullOrWhiteSpace(Romanization);
    public bool DisplayRomanization => _showRomanization && HasRomanization;

    private bool _showRomanization;
    public bool ShowRomanization
    {
        get => _showRomanization;
        set
        {
            if (_showRomanization == value) return;
            _showRomanization = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayRomanization));
        }
    }

    private bool _showTranslation = true;
    public bool ShowTranslation
    {
        get => _showTranslation;
        set
        {
            if (_showTranslation != value)
            {
                _showTranslation = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayTranslation));
            }
        }
    }

    public bool DisplayTranslation => _showTranslation && HasTranslation;

    private bool _isActive;
    // Focus drives scale, blur and scrolling. Whole-line colour waits for the cue.
    private bool _waitingForStart;
    internal double FadeInMs { get; set; } = 260;
    internal TimeSpan SingingStart => VocalStart is { } first && first > Time ? first : Time;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSinging => IsActive && !_waitingForStart;
    internal void WaitForStart(bool waiting)
    {
        if (_waitingForStart == waiting) return;
        _waitingForStart = waiting;
        if (IsActive) OnPropertyChanged(nameof(IsSinging));
    }
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive != value)
            {
                _isActive = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsSinging));
            }
        }
    }

    private bool _isPast;
    public bool IsPast
    {
        get => _isPast;
        set
        {
            if (_isPast != value)
            {
                _isPast = value;
                OnPropertyChanged();
            }
        }
    }

    private double _blurRadius;
    public double BlurRadius
    {
        get => _blurRadius;
        set
        {
            if (Math.Abs(_blurRadius - value) > 0.01)
            {
                _blurRadius = value;
                OnPropertyChanged();
            }
        }
    }

    // Set before BlurRadius. Only adjacent playback cues animate, never a newly bound or sought row.
    internal int FocusDurationMs { get; set; }
    internal int FocusDelayMs { get; set; }
    internal int ApproachFps { get; set; }
    internal bool ReleaseHighlight { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public class AlbumItem
{
    public long Id { get; set; }
    public MusicSource Source { get; set; } = MusicSource.Netease;
    public string ExternalId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ArtistName { get; set; } = string.Empty;
    public string CoverUrl { get; set; } = string.Empty;
    public int Size { get; set; }
    public long PublishTimeMs { get; set; }
    public string YearText => PublishTimeMs > 0
        ? DateTimeOffset.FromUnixTimeMilliseconds(PublishTimeMs).LocalDateTime.ToString("yyyy年")
        : string.Empty;
    public string DateText => PublishTimeMs > 0
        ? DateTimeOffset.FromUnixTimeMilliseconds(PublishTimeMs).LocalDateTime.ToString("yyyy年M月d日")
        : string.Empty;
}

public class ArtistSuggestion
{
    public long Id { get; set; }
    public MusicSource Source { get; set; } = MusicSource.Netease;
    public string ExternalId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string AvatarUrl { get; set; } = string.Empty;
}

public class SearchSuggestResult
{
    public List<string> Keywords { get; set; } = [];
    public List<ArtistSuggestion> Artists { get; set; } = [];
    public List<TrackItem> Songs { get; set; } = [];
}

public class AmbientPalette
{
    // Literal sampled colour, separate from the graded backdrop palette.
    public Color? ArtworkColor { get; init; }
    public Color Primary { get; set; } = Color.FromRgb(48, 36, 78);
    public Color Secondary { get; set; } = Color.FromRgb(28, 52, 88);
    public Color Accent { get; set; } = Color.FromRgb(96, 42, 74);
    public Color DeepBase { get; set; } = Color.FromRgb(14, 14, 20);
}
