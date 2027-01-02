using System.Windows.Threading;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>
/// BASS 浮点混音，独占优先跟随音源，共享跟随系统。相同输出格式的曲目使用无缝拼接。
/// - 剩余 ~14 秒延迟请求下一首直链并预热解码流。
/// - 保留全部原有队列、淡出暂停、音质切换、后台低占用模式与诊断日志。
/// </summary>
public class AudioPlayerService : IDisposable
{
    private readonly BassGaplessEngine _engine = new();
    private readonly DispatcherTimer _timer;
    private readonly Dispatcher _dispatcher;
    private readonly Random _rng = new();

    private List<TrackItem> _queue = [];
    private int _currentIndex = -1;
    private CancellationTokenSource? _fadeCts;
    private CancellationTokenSource? _playCts;
    private CancellationTokenSource? _preloadCts;
    private Func<bool>? _preloadIsValid;
    private double _targetVolume = 0.75;
    private TimeSpan? _pendingSeekTarget;
    private Task<bool>? _bufferingSeek;
    // Give a new stream its first buffer before dispatching additional background I/O.
    private long _cacheQuietUntil;
    internal bool CacheShouldYield => _pendingGeneration != 0 || IsWaitingForSeek ||
        Environment.TickCount64 < _cacheQuietUntil || (IsPlaying && !_engine.CurrentIsLocalFile &&
        _lastPosAdvanceTickMs is long tick && Environment.TickCount64 - tick >= 1600);
    internal bool IsWaitingForSeek => _bufferingSeek is { IsCompleted: false };
    internal event Action<bool>? SeekCompleted;
    internal string DecodedFormat => IsCurrentTrackLoaded ? _engine.DecodedFormat : "";
    private DateTime _seekHoldUntil = DateTime.MinValue;
    private bool _uiUpdatesSuspended;
    private bool _disposed;
    private long _prefetchTriggeredForTrackId;
    private long _playbackGeneration;
    private long _pendingGeneration;
    private bool _playWhenReady;
    private CancellationToken _logicalRequestToken;
    private TrackItem? _logicalRequestTrack;
    private PlayMode _mode = PlayMode.Sequential;
    private double _lastObservedPosSec = -1;
    private long? _lastPosAdvanceTickMs;
    private bool _reconnectSignaledForCurrentStall;
    private (MusicSource Source, long Id, long Cloud, long Owner, TimeSpan Position)? _resumePoint;
    private long _resumeRevision;
    private long _forwardedSeekRevision = -1;

    public TrackItem? CurrentTrack => (_currentIndex >= 0 && _currentIndex < _queue.Count) ? _queue[_currentIndex] : null;
    public IReadOnlyList<TrackItem> Queue => _queue;
    internal int CurrentQueueIndex => _currentIndex;
    // A view must never bind directly to the mutable playback list.
    private TrackItem[]? _snapshot;
    internal TrackItem[] QueueSnapshot => _snapshot ??= _queue.ToArray();
    private void NotifyRowsChanged()
    {
        _snapshot = null;
        QueueChanged?.Invoke();
    }
    public bool IsPlaying { get; private set; }
    public bool PlayWhenReady => _playWhenReady;
    public bool IsFadingOut { get; private set; }
    public PlayMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value) return;
            _mode = value;
            ResetOrder();
            InvalidatePreload();
            PlaybackOrderChanged?.Invoke();
        }
    }
    public AudioQuality Quality { get; set; } = AudioQuality.ExHigh;
    public int PauseFadeMs { get; set; } = 650;
    public bool NetworkStreamingUnsupported => false;

    public double Volume
    {
        get => _targetVolume;
        set
        {
            _targetVolume = Math.Clamp(value, 0.0, 1.0);
            if (!IsFadingOut)
                _engine.Volume = _targetVolume;
        }
    }

    public bool IsMuted
    {
        get => _engine.IsMuted;
        set => _engine.IsMuted = value;
    }

    public TimeSpan Position
    {
        get
        {
            var track = CurrentTrack;
            if (track == null) return TimeSpan.Zero;
            if (GetResumePosition(track) is { } resumePosition) return resumePosition;
            return _engine.HasLoadedTrack(track) ? _engine.Position : TimeSpan.Zero;
        }
    }

    /// <summary>返回当前曲目尚未完成恢复的断点，身份包含音乐源，成功接入后清除。</summary>
    public TimeSpan? GetResumePosition(TrackItem track) =>
        SameSong(CurrentTrack, track) &&
        _resumePoint is { } point && point.Source == track.Source && point.Id == track.Id && point.Cloud == track.CloudSongId && point.Owner == track.CloudOwnerId
            ? point.Position : null;

    private void RememberResumePosition(TrackItem track, TimeSpan position)
    {
        _resumePoint = (track.Source, track.Id, track.CloudSongId, track.CloudOwnerId, position < TimeSpan.Zero ? TimeSpan.Zero : position);
        ++_resumeRevision;
    }

    private void ClearResumePosition()
    {
        _resumePoint = null;
        _bufferingSeek = null;
        ++_resumeRevision;
        _pendingSeekTarget = null;
    }

    private void DiscardResumePositionForOtherTrack(TrackItem? track)
    {
        if (_resumePoint is { } point && (track == null || point.Source != track.Source || point.Id != track.Id || point.Cloud != track.CloudSongId || point.Owner != track.CloudOwnerId))
            ClearResumePosition();
    }

    internal TimeSpan ReadProgressPosition()
    {
        var position = Position;
        if (_pendingSeekTarget is not { } target) return position;
        if (IsWaitingForSeek) return target;
        if (Math.Abs((position - target).TotalSeconds) >= 1.2 && DateTime.UtcNow <= _seekHoldUntil)
            return target;
        _pendingSeekTarget = null;
        return position;
    }

    public TimeSpan Duration
    {
        get
        {
            // A preloaded switch can leave the previous decoder attached until open succeeds.
            var d = IsCurrentTrackLoaded ? _engine.Duration : TimeSpan.Zero;
            return d > TimeSpan.Zero ? d : TimeSpan.FromMilliseconds(CurrentTrack?.DurationMs ?? 0);
        }
    }

    public event Action<TrackItem>? TrackChanged;
    public bool IsCurrentTrackLoaded => CurrentTrack is { } t && _engine.HasLoadedTrack(t);
    public bool ExclusiveActive => _engine.ExclusiveActive;
    public bool ExclusiveRequested => _engine.ExclusiveRequested;
    public string OutputDescription => _engine.OutputDescription;
    public string OutputDeviceId => _engine.OutputDeviceId;
    internal void ApplyEffects(ListeningProfile profile) => _engine.ApplyEffects(profile);
    public void RestoreOutputPreference(bool exclusive, string? id = null) => _engine.RestoreOutputPreference(exclusive, id);
    public bool SetOutputDevice(string id, out string error)
    {
        bool changed = _engine.SetOutputDevice(id, out error);
        if (!changed) SyncOutputPause();
        return changed;
    }
    public bool SetExclusive(bool exclusive, out string error)
    {
        bool changed = _engine.SetExclusive(exclusive, out error);
        if (!changed) SyncOutputPause();
        return changed;
    }

    private void SyncOutputPause()
    {
        if (!_engine.IsPlaying)
            _dispatcher.BeginInvoke(() =>
            {
                if (!IsPlaying || _engine.IsPlaying || _pendingGeneration != 0) return;
                _playWhenReady = IsPlaying = false;
                _timer.Stop();
                PlayStateChanged?.Invoke(false);
            });
    }
    public event Action<string>? OutputFallback;
    public event Action? QueueChanged;
    internal event Action<TrackItem, TimeSpan>? ListeningTick;
    internal event Action? ListeningInterrupted;
    public event Action<TrackItem, int>? TrackFinished;
    public event Action<bool>? PlayStateChanged;
    public event Action<TimeSpan, TimeSpan>? PositionUpdated;
    public event Action<string>? PlaybackError;
    public event Action<TrackItem>? RequestPlayTrack;
    internal event Action? AutomaticAdvanceRequested;
    public event Action<TrackItem>? GaplessTrackAdvanced;
    public event Action<TrackItem>? RequestNextPrefetch;
    public event Action<TrackItem, string>? StreamPlaybackFailed;
    public event Action? PlaybackOrderChanged;
    public event Action<TrackItem, TimeSpan>? StreamReconnectRequested;

    public AudioPlayerService()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _engine.Volume = _targetVolume;
        _engine.OutputFallback += reason =>
        {
            SyncOutputPause();
            _dispatcher.BeginInvoke(() => OutputFallback?.Invoke(reason));
        };

        _engine.TrackFinished += (track, secs) =>
        {
            _dispatcher.BeginInvoke(() => TrackFinished?.Invoke(track, secs));
        };

        _engine.GaplessAdvancedForPlayback += (nextTrack, generation, transition) =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (generation != _playbackGeneration || !_engine.IsCurrentTransition(transition)) return;
                ClearResumePosition();
                _prefetchTriggeredForTrackId = 0;
                foreach (var t in _queue) t.IsPlaying = false;
                AcceptSelection(nextTrack);
                var idx = FindQueueRow(nextTrack);
                if (idx >= 0)
                {
                    _currentIndex = idx;
                    _queue[idx].IsPlaying = true;
                }
                else
                {
                    nextTrack.IsPlaying = true;
                }

                _playWhenReady = IsPlaying = _engine.IsPlaying;
                // 后台仍需低频时钟驱动听歌计时、断点保存、断流检测和下一首预取。
                if (IsPlaying)
                    StartPlaybackTimer();

                PositionUpdated?.Invoke(TimeSpan.Zero, Duration);
                TrackChanged?.Invoke(nextTrack);
                PlayStateChanged?.Invoke(IsPlaying);
                GaplessTrackAdvanced?.Invoke(nextTrack);
            });
        };

        _engine.StreamStalledOrDroppedForPlayback += (track, resumePos, generation, transition) =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (generation != _playbackGeneration || !_engine.IsCurrentTransition(transition) ||
                    !SameSong(CurrentTrack, track))
                    return;

                // 原生 EOF 已清除句柄；即使暂停先于 Dispatcher 消费，也要保留断点供下次手动恢复。
                // 若用户已在断流后拖动进度，保留更新后的目标而非迟到的 EOF 位置。
                resumePos = GetResumePosition(track) ?? resumePos;
                RememberResumePosition(track, resumePos);
                _pendingSeekTarget = resumePos;
                _seekHoldUntil = DateTime.UtcNow.AddSeconds(15);
                _reconnectSignaledForCurrentStall = true;
                _lastObservedPosSec = resumePos.TotalSeconds;
                _lastPosAdvanceTickMs = Environment.TickCount64;
                if (_playWhenReady && IsPlaying)
                    StreamReconnectRequested?.Invoke(track, resumePos);
            });
        };

        _engine.TrackEndedForPlayback += (_, generation, transition) =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (generation != _playbackGeneration || !_engine.IsCurrentTransition(transition)) return;
                bool advance = _playWhenReady;
                ClearResumePosition();
                _playWhenReady = IsPlaying = false;
                _timer?.Stop();
                PlayStateChanged?.Invoke(false);

                if (!advance || generation != _playbackGeneration) return;
                if (AutomaticAdvanceRequested != null)
                {
                    AutomaticAdvanceRequested.Invoke();
                    return;
                }
                var next = GetNextTrack(manual: false);
                if (next != null)
                    RequestPlayTrack?.Invoke(next);
            });
        };

        _engine.PlaybackFailedForPlayback += (track, url, err, generation) =>
        {
            _dispatcher.BeginInvoke(() =>
            {
                if (generation != _playbackGeneration) return;
                IsPlaying = _engine.HasLoadedTrack(track) && _engine.IsPlaying;
                if (IsPlaying) StartPlaybackTimer(); else _timer?.Stop();
                PlayStateChanged?.Invoke(IsPlaying);
                if (!string.IsNullOrEmpty(url) &&
                    (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                     url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                {
                    StreamPlaybackFailed?.Invoke(track, url);
                }
                else
                {
                    PlaybackError?.Invoke(err);
                }
            });
        };

        // Background-priority timers can starve behind sustained WPF input/render work.
        _timer = new DispatcherTimer(DispatcherPriority.Input, _dispatcher) { Interval = TimeSpan.FromMilliseconds(50) };
        _timer.Tick += (_, _) =>
        {
            if (!IsPlaying || CurrentTrack == null)
                return;

            var pos = ReadProgressPosition();
            if (_pendingGeneration == 0 && _pendingSeekTarget == null && _engine.IsPlaying)
                ListeningTick?.Invoke(CurrentTrack, pos);
            var dur = Duration;

            if (!_uiUpdatesSuspended)
                PositionUpdated?.Invoke(pos, dur);

            // 弱网半开连接看门狗：在线播放期间若进度连续 8 秒完全停滞且未到曲尾，自动触发断点续连
            if (!_engine.CurrentIsLocalFile && _engine.HasLoadedTrack(CurrentTrack) && _pendingGeneration == 0 && !IsFadingOut && _pendingSeekTarget == null && dur.TotalSeconds > 10.0 && pos.TotalSeconds < dur.TotalSeconds - 3.0)
            {
                if (ObserveStreamStall(pos, Environment.TickCount64))
                {
                    DiagnosticLogger.Warn("AudioPlayer", $"Playback stalled for 8s at {pos.TotalSeconds:F1}s, requesting reconnect: {CurrentTrack.Name}");
                    RememberResumePosition(CurrentTrack, pos);
                    StreamReconnectRequested?.Invoke(CurrentTrack, pos);
                }
            }
            else
            {
                _lastPosAdvanceTickMs = null;
            }

            // 剩余 <= 14s 按需延迟拿链 + 预热下一首解码句柄
            if (dur.TotalSeconds > 18 && CurrentTrack != null && _prefetchTriggeredForTrackId != CurrentTrack.Id)
            {
                double remaining = (dur - pos).TotalSeconds;
                if (remaining <= 14.0 && remaining > 0.5)
                {
                    _prefetchTriggeredForTrackId = CurrentTrack.Id;
                    var next = PeekNextTrack(1);
                    if (next != null && !_engine.HasPreloaded(next))
                        RequestNextPrefetch?.Invoke(next);
                }
            }
        };
    }

    private void StartPlaybackTimer()
    {
        // 开流、定位和暂停可能超过 8 秒。只从解码器就绪后的首个有效采样开始计时。
        _lastPosAdvanceTickMs = null;
        _timer.Start();
    }

    internal bool ObserveStreamStall(TimeSpan position, long nowTick)
    {
        if (_lastPosAdvanceTickMs is not long since || Math.Abs(position.TotalSeconds - _lastObservedPosSec) > 0.02)
        {
            _lastObservedPosSec = position.TotalSeconds;
            _lastPosAdvanceTickMs = nowTick;
            _reconnectSignaledForCurrentStall = false;
            return false;
        }
        if (_reconnectSignaledForCurrentStall || nowTick - since < 8000) return false;
        _reconnectSignaledForCurrentStall = true;
        return true;
    }

    public int RemainingCount => _currentIndex < 0 ? 0 : Math.Max(0, _queue.Count - 1 - _currentIndex);

    // A song may appear more than once in a playlist. Queue clicks, preloads and
    // navigation carry the exact row. Only detached song descriptors need an ID lookup.
    private int FindQueueRow(TrackItem track)
    {
        int row = _queue.IndexOf(track);
        if (row >= 0) return row;
        if (SameSong(CurrentTrack, track)) return _currentIndex;
        return _queue.FindIndex(t => SameSong(t, track));
    }

    public void SetQueueAndSelect(IEnumerable<TrackItem> tracks, TrackItem selected)
    {
        ResetOrder();
        var replacement = tracks.ToList();
        bool differentRows = !_queue.SequenceEqual(replacement, ReferenceEqualityComparer.Instance);
        if (differentRows && replacement.Count > 1)
        {
            var seen = new HashSet<TrackItem>(replacement.Count, ReferenceEqualityComparer.Instance);
            for (int i = 0; i < replacement.Count; i++)
                if (!seen.Add(replacement[i])) replacement[i] = replacement[i].CopyQueueRow();
        }
        int previousIndex = _currentIndex;
        foreach (var t in _queue) t.IsPlaying = false;
        _queue = replacement;
        if (differentRows) _currentIndex = -1;
        _currentIndex = FindQueueRow(selected);
        if (_currentIndex < 0 && _queue.Count > 0)
            _currentIndex = 0;
        DiscardResumePositionForOtherTrack(CurrentTrack);
        InvalidatePreload();
        if (differentRows || _currentIndex != previousIndex) PlaybackOrderChanged?.Invoke();
        if (differentRows) _snapshot = null;
        QueueChanged?.Invoke();
    }

    public void AppendToQueue(IEnumerable<TrackItem> tracks)
    {
        var existingIds = _queue.Select(t => (t.Source, t.Id, t.CloudSongId, t.CloudOwnerId)).ToHashSet();
        bool changed = false;
        foreach (var t in tracks)
        {
            if (existingIds.Add((t.Source, t.Id, t.CloudSongId, t.CloudOwnerId)))
            {
                _queue.Add(t);
                changed = true;
            }
        }
        if (changed)
        {
            _shuffleUpcoming.Clear();
            InvalidatePreload();
            PlaybackOrderChanged?.Invoke();
        }
        NotifyRowsChanged();
    }

    /// <summary>将指定曲目插入到当前播放曲目的紧后一位（下一首播放），并清除旧的无缝预加载流。</summary>
    public bool InsertNext(TrackItem track)
    {
        if (track == null) return false;
        if (_queue.Count == 0 || _currentIndex < 0 || _currentIndex >= _queue.Count)
        {
            _queue.Add(track);
            _currentIndex = 0;
            NotifyRowsChanged();
            InvalidatePreload();
            PlaybackOrderChanged?.Invoke();
            return false; // 之前队列为空，调用方可直接起播
        }

        int existingIdx = FindQueueRow(track);
        if (existingIdx == _currentIndex)
            return true;

        if (existingIdx >= 0)
        {
            _queue.RemoveAt(existingIdx);
            if (existingIdx < _currentIndex)
                _currentIndex--;
        }

        int insertAt = Math.Min(_currentIndex + 1, _queue.Count);
        _queue.Insert(insertAt, track);
        _playNext = track;
        _shuffleUpcoming.RemoveAll(t => SameSong(t, track));
        InvalidatePreload();
        PlaybackOrderChanged?.Invoke();
        NotifyRowsChanged();
        return true;
    }

    public void SetBackgroundMode(bool isMinimized, bool keepLyricTicks = false)
    {
        _uiUpdatesSuspended = isMinimized && !keepLyricTicks;
        // 可见桌面歌词与主页面使用相同的 50ms 节拍，避免超过逐字时钟的 85ms 插值上限。
        _timer.Interval = _uiUpdatesSuspended ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(50);
        if ((!isMinimized || keepLyricTicks) && IsPlaying)
            PositionUpdated?.Invoke(ReadProgressPosition(), Duration);
    }

    public void StopImmediatelyForSwitch()
    {
        _cacheQuietUntil = Environment.TickCount64 + 160;
        CancelFadeOut();
        ClearResumePosition();
        ++_playbackGeneration;
        _pendingGeneration = 0;
        _playWhenReady = false;
        _logicalRequestTrack = null;
        _playCts?.Cancel();
        InvalidatePreload();
        _engine.SilenceAndDetachCurrent();
        IsPlaying = false;
        _timer.Stop();
        PlayStateChanged?.Invoke(false);
        PositionUpdated?.Invoke(TimeSpan.Zero, TimeSpan.Zero);
    }



    public bool HasPreloadedTrack(long trackId) => _engine.HasPreloaded(trackId);
    public bool HasPreloadedTrack(TrackItem track) => _engine.HasPreloaded(track);

    public void PreloadNextUrl(long trackId, string url, bool isLocalFile = false)
    {
        var track = _queue.FirstOrDefault(t => t.Id == trackId);
        if (track != null) PreloadNextUrl(track, url, isLocalFile);
    }

    public void PreloadNextUrl(TrackItem track, string url, bool isLocalFile = false, Func<bool>? isValid = null,
        Func<CancellationToken, Task<System.IO.FileStream?>>? prepare = null)
    {
        if (string.IsNullOrEmpty(url) || isValid?.Invoke() == false)
            return;

        _preloadCts?.Cancel();
        var owner = _preloadCts = new CancellationTokenSource();
        var ct = owner.Token;
        _preloadIsValid = isValid;
        int row = FindQueueRow(track);
        _preparingNext = row >= 0 ? _queue[row] : null;
        _ = PreloadAsync();

        async Task PreloadAsync()
        {
            // 同步进入引擎，先捕获预加载代次，再把原生开流移到后台。
            try { await _engine.PreloadNextAsync(track, url, isLocalFile, ct, isValid, prepare); }
            catch (OperationCanceledException) { }
            finally
            {
                Interlocked.CompareExchange(ref _preloadCts, null, owner);
                owner.Dispose();
            }
        }
    }

    public void PlayUrl(TrackItem track, string url, bool isLocalFile = false, int fadeInMs = 0,
        Func<bool>? isValid = null, TimeSpan? startPosition = null) =>
        _ = PlayUrlAsync(track, url, isLocalFile, fadeInMs, isValid, startPosition: startPosition);

    // 兼容上游将恢复位置作为第五个参数传入的调用。
    public void PlayUrl(TrackItem track, string url, bool isLocalFile, int fadeInMs, TimeSpan? position) =>
        _ = PlayUrlAsync(track, url, isLocalFile, fadeInMs, startPosition: position);

    public async Task<bool> PlayUrlAsync(TrackItem track, string url, bool isLocalFile = false, int fadeInMs = 0,
        Func<bool>? isValid = null, CancellationToken cancellationToken = default, TimeSpan? startPosition = null)
    {
        _dispatcher.VerifyAccess();
        cancellationToken.ThrowIfCancellationRequested();
        CancelFadeOut();
        DiscardResumePositionForOtherTrack(track);
        // A seek made while resolving the URL wins over the original checkpoint.
        if (SamePlayRequest(track, cancellationToken) && GetResumePosition(track) is { } latest)
            startPosition = latest;
        else
            startPosition ??= GetResumePosition(track);
        if (startPosition is { } resumePosition) RememberResumePosition(track, resumePosition);
        ListeningInterrupted?.Invoke();
        _pendingSeekTarget = startPosition;
        _seekHoldUntil = startPosition.HasValue ? DateTime.UtcNow.AddMilliseconds(12500) : DateTime.MinValue;
        _prefetchTriggeredForTrackId = 0;

        foreach (var t in _queue) t.IsPlaying = false;
        AcceptSelection(track);
        var idx = FindQueueRow(track);
        if (idx >= 0)
        {
            _currentIndex = idx;
            _queue[idx].IsPlaying = true;
        }
        else
        {
            _queue.Add(track);
            _currentIndex = _queue.Count - 1;
            track.IsPlaying = true;
            NotifyRowsChanged();
        }

        var (generation, owner) = BeginPlayRequest(track, true, cancellationToken);
        try
        {
            var ct = owner.Token;
            _engine.Volume = fadeInMs > 0 ? 0.0 : _targetVolume;
            IsPlaying = false;
            _timer.Stop();
            PositionUpdated?.Invoke(startPosition ?? TimeSpan.Zero, TimeSpan.FromMilliseconds(track.DurationMs));
            TrackChanged?.Invoke(track);
            PlayStateChanged?.Invoke(false);
            return await AttachAsync(track, url, isLocalFile, startPosition, fadeInMs, isValid, generation, ct);
        }
        finally
        {
            Interlocked.CompareExchange(ref _playCts, null, owner);
            owner.Dispose();
        }
    }

    // 取地址、打开解码器和同一次请求的缓冲回退共用播放意图。暂停不应重开音源。
    internal void PreparePlayback(TrackItem track, CancellationToken owner, bool play = true)
    {
        // Use the newly requested song for progress input during provider resolution,
        // including automatic advance and queue-row clicks.
        if (!ReferenceEquals(CurrentTrack, track))
        {
            int index = FindQueueRow(track);
            if (index >= 0 && index != _currentIndex)
            {
                AcceptSelection(track);
                _currentIndex = index;
                DiscardResumePositionForOtherTrack(track);
            }
        }
        _logicalRequestToken = owner;
        _logicalRequestTrack = track;
        _playWhenReady = play;
    }

    internal void TogglePreparingPlayback(CancellationToken owner)
    {
        if (owner.IsCancellationRequested || owner != _logicalRequestToken) return;
        if (_pendingGeneration != 0 || IsPlaying)
            TogglePlayPause();
        else
            _playWhenReady = !_playWhenReady; // 取地址阶段还没有可操作的解码器。
    }

    internal void FinishPreparingPlayback(CancellationToken owner)
    {
        if (owner == _logicalRequestToken && _pendingGeneration == 0 && !IsPlaying && !IsCurrentTrackLoaded)
            _playWhenReady = false;
    }

    private bool SamePlayRequest(TrackItem track, CancellationToken token) =>
        token.CanBeCanceled && token == _logicalRequestToken && SameSong(_logicalRequestTrack, track);

    private (long Generation, CancellationTokenSource Owner) BeginPlayRequest(TrackItem track, bool startPlaying, CancellationToken cancellationToken)
    {
        ListeningInterrupted?.Invoke();
        // PrepareAsync 的修订重试使用同一外部 token；保留该逻辑请求中最新的暂停/恢复意图。
        if (!SamePlayRequest(track, cancellationToken)) PreparePlayback(track, cancellationToken, startPlaying);
        _playCts?.Cancel();
        _playCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _bufferingSeek = null;
        _pendingGeneration = ++_playbackGeneration;
        return (_pendingGeneration, _playCts);
    }

    private async Task<bool> AttachAsync(TrackItem track, string url, bool isLocalFile, TimeSpan? position, int fadeInMs,
        Func<bool>? isValid, long generation, CancellationToken ct)
    {
        long resumeRevision = _resumeRevision;
        bool Valid() => generation == Interlocked.Read(ref _playbackGeneration) && isValid?.Invoke() != false;
        bool ok;
        try
        {
            // 直接在 Dispatcher 上启动，令引擎登记初始意图；等待原生开流后仍回到 UI 消费结果。
            ok = await _engine.PlayAsync(track, url, isLocalFile, position, _playWhenReady, ct, Valid, generation);
        }
        catch (OperationCanceledException) { ok = false; }
        if (generation != _playbackGeneration) return false;

        _pendingGeneration = 0;
        // 取消的半开连接可能仍保留旧句柄；只有本次开流持有的断点才可被消费。
        if (_engine.HasLoadedTrack(track))
        {
            // An in-flight open captures its own position. Replay the newest user seek on the attached stream.
            bool appliedDuringOpen = ok && _forwardedSeekRevision == _resumeRevision;
            var newerTarget = resumeRevision != _resumeRevision && !appliedDuringOpen ? GetResumePosition(track) : null;
            ClearResumePosition();
            if (newerTarget is { } target) Seek(target);
            else if (appliedDuringOpen)
            {
                PositionUpdated?.Invoke(Position, Duration);
                SeekCompleted?.Invoke(true);
            }
        }
        IsPlaying = _engine.HasLoadedTrack(track) && _engine.IsPlaying;
        if (IsPlaying) StartPlaybackTimer(); else _timer.Stop();
        PlayStateChanged?.Invoke(IsPlaying);
        if (ok && fadeInMs > 0 && _playWhenReady) FadeInFromSilence(fadeInMs);
        return ok;
    }

    public void PauseForSwitch() => StopImmediatelyForSwitch();

    public void ResumeAfterFailedSwitch() { }

    public void FadeInFromSilence(int milliseconds = 140)
    {
        _engine.Volume = 0.0;
        _ = FadeInAsync(milliseconds);
    }

    private readonly List<TrackItem> _shuffleUpcoming = [];
    private readonly Stack<TrackItem> _shuffleHistory = new();
    private TrackItem? _playNext;
    private TrackItem? _preparingNext;

    internal static bool SameSong(TrackItem? a, TrackItem? b) =>
        a != null && b != null && a.Source == b.Source && a.Id == b.Id && a.CloudSongId == b.CloudSongId && a.CloudOwnerId == b.CloudOwnerId;

    private void ResetOrder()
    {
        _playNext = _preparingNext = null;
        _shuffleUpcoming.Clear();
        _shuffleHistory.Clear();
    }

    private void AcceptSelection(TrackItem track)
    {
        if (Mode == PlayMode.Shuffle && CurrentTrack is { } old && !ReferenceEquals(old, track))
            _shuffleHistory.Push(old);
        _shuffleUpcoming.RemoveAll(t => SameSong(t, track));
        // A successful gapless transition may have skipped an unavailable
        // explicit "play next". Do not keep forcing it back into the queue.
        if (SameSong(_playNext, track) || SameSong(_preparingNext, track)) _playNext = null;
        _preparingNext = null;
    }

    // Select once per transition. The decoder, the Next button and the end-of-track
    // fallback must agree, even when a URL lookup skips an unavailable song.
    public TrackItem? PeekNextTrack(int offset = 1)
    {
        if (CurrentTrack == null || offset < 1 || offset > _queue.Count) return null;
        if (offset == 1 && _preparingNext != null && _preloadIsValid?.Invoke() != false)
            return _preparingNext;
        if (offset == 1 && _playNext != null) return _playNext;
        if (Mode == PlayMode.SingleLoop || _queue.Count == 1)
            return offset == 1 ? CurrentTrack : null;
        if (Mode != PlayMode.Shuffle)
            return _queue[(_currentIndex + offset) % _queue.Count];

        if (_shuffleUpcoming.Count == 0)
        {
            _shuffleUpcoming.AddRange(_queue.Where(t => !SameSong(t, CurrentTrack) && !SameSong(t, _playNext)));
            // Prefer a different song, but a queue of repeated occurrences must still advance.
            if (_shuffleUpcoming.Count == 0 && _playNext == null)
                _shuffleUpcoming.AddRange(_queue.Where(t => !ReferenceEquals(t, CurrentTrack)));
            _rng.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_shuffleUpcoming));
        }
        int i = offset - 1 - (_playNext == null ? 0 : 1);
        return i >= 0 && i < _shuffleUpcoming.Count ? _shuffleUpcoming[i] : null;
    }

    // Snapshot the same order used by gapless preloading, without selecting
    // an unplayable song or advancing the shuffle history during HTTP requests.
    internal List<TrackItem> AutomaticCandidates()
    {
        var result = new List<TrackItem>(3);
        for (int offset = 1; offset <= _queue.Count && result.Count < 3; offset++)
        {
            var next = PeekNextTrack(offset);
            if (next == null) break;
            if (Mode != PlayMode.SingleLoop && _queue.Count > 1 && ReferenceEquals(next, CurrentTrack)) continue;
            if (!result.Any(x => SameSong(x, next))) result.Add(next);
            if (Mode == PlayMode.SingleLoop) break;
        }
        return result;
    }

    internal void ConsumeSkippedNext(TrackItem skipped)
    {
        if (SameSong(skipped, _playNext)) _playNext = null;
        if (Mode == PlayMode.Shuffle) _shuffleUpcoming.RemoveAll(t => SameSong(t, skipped));
    }

    private void QueueEdited()
    {
        InvalidatePreload();
        PlaybackOrderChanged?.Invoke();
        NotifyRowsChanged();
    }

    internal bool MoveQueuedTrack(TrackItem track, int destination)
    {
        int from = _queue.IndexOf(track);
        if (from < 0 || destination < 0 || destination >= _queue.Count || destination == from) return false;
        var playing = CurrentTrack;
        _queue.RemoveAt(from);
        _queue.Insert(destination, track);
        _currentIndex = playing == null ? 0 : _queue.IndexOf(playing);
        _playNext = null;
        QueueEdited();
        return true;
    }

    internal bool InsertInQueue(TrackItem track, TrackItem? after) => InsertMany([track], after) != 0;

    internal int InsertMany(IEnumerable<TrackItem> tracks, TrackItem? after = null)
    {
        int index = after == null ? _queue.Count : _queue.IndexOf(after) + 1;
        if (after != null && index == 0) return 0;
        var seen = _queue.Select(t => (t.Source, t.Id, t.CloudSongId, t.CloudOwnerId)).ToHashSet();
        var added = tracks.Where(t => seen.Add((t.Source, t.Id, t.CloudSongId, t.CloudOwnerId))).ToList();
        if (added.Count == 0) return 0;
        _queue.InsertRange(index, added);
        if (_currentIndex < 0) _currentIndex = 0;
        else if (index <= _currentIndex) _currentIndex += added.Count;
        if (after != null && ReferenceEquals(after, CurrentTrack)) _playNext = added[0];
        _shuffleUpcoming.Clear();
        QueueEdited();
        return added.Count;
    }

    internal void ClearQueue()
    {
        if (_queue.Count == 0) return;
        StopImmediatelyForSwitch();
        ResetOrder();
        foreach (var song in _queue) song.IsPlaying = false;
        _queue.Clear();
        _currentIndex = -1;
        QueueEdited();
    }

    internal bool RemoveQueuedTrack(TrackItem track) => RemoveQueuedTracks([track]);

    internal bool RemoveQueuedTracks(IEnumerable<TrackItem> tracks)
    {
        var removed = tracks.ToHashSet();
        removed.IntersectWith(_queue);
        if (removed.Count == 0) return false;
        if (_queue.All(removed.Contains)) { ClearQueue(); return true; }

        var current = CurrentTrack;
        if (current != null && removed.Contains(current))
        {
            var next = PeekNextTrack();
            if (next == null || removed.Contains(next))
                next = _queue.Skip(_currentIndex + 1).FirstOrDefault(t => !removed.Contains(t))
                    ?? _queue.First(t => !removed.Contains(t));
            StopImmediatelyForSwitch();
            current = next;
        }
        foreach (var song in removed) song.IsPlaying = false;
        _queue.RemoveAll(removed.Contains);
        _currentIndex = current == null ? 0 : _queue.IndexOf(current);
        if ((_playNext != null && removed.Contains(_playNext)) || SameSong(_playNext, CurrentTrack)) _playNext = null;
        _shuffleUpcoming.RemoveAll(t => removed.Contains(t) || SameSong(t, CurrentTrack));
        _shuffleHistory.Clear();
        QueueEdited();
        return true;
    }

    private bool _openingDevice;

    private async Task<bool> ResumeDeviceAsync()
    {
        long generation = _playbackGeneration;
        _openingDevice = true;
        try
        {
            return await _engine.ResumeAsync() && generation == _playbackGeneration && _playWhenReady;
        }
        catch (Exception error)
        {
            DiagnosticLogger.Error("BASS", "Resume failed", error);
            PlaybackError?.Invoke("恢复音频设备失败，请重试");
            return false;
        }
        finally { _openingDevice = false; }
    }

    public async void TogglePlayPause()
    {
        if (CurrentTrack == null)
            return;

        if (_openingDevice)
        {
            _playWhenReady = false;
            _engine.Pause();
            IsPlaying = false;
            _timer.Stop();
            PlayStateChanged?.Invoke(false);
            return;
        }

        if (_pendingGeneration != 0)
        {
            CancelFadeOut();
            _playWhenReady = !_playWhenReady;
            if (_playWhenReady)
            {
                _engine.Volume = _targetVolume;
                if (IsCurrentTrackLoaded)
                {
                    long generation = _playbackGeneration;
                    await ResumeDeviceAsync();
                    if (generation != _playbackGeneration || _pendingGeneration == 0) return;
                }
                else _engine.SetPlaybackIntent(true);
            }
            else _engine.Pause();
            IsPlaying = _playWhenReady && _engine.IsPlaying && IsCurrentTrackLoaded;
            if (IsPlaying) StartPlaybackTimer(); else _timer.Stop();
            PlayStateChanged?.Invoke(IsPlaying);
            return;
        }

        if (IsFadingOut)
        {
            CancelFadeOut();
            _playWhenReady = true;
            if (!_engine.HasLoadedTrack(CurrentTrack) || GetResumePosition(CurrentTrack).HasValue)
            {
                _engine.SetPlaybackIntent(true);
                RequestPlayTrack?.Invoke(CurrentTrack);
                return;
            }
            if (!await ResumeDeviceAsync()) return;
            IsPlaying = true;
            StartPlaybackTimer();
            PlayStateChanged?.Invoke(true);
            _ = FadeInAsync(220);
            return;
        }

        if (IsPlaying)
        {
            _playWhenReady = false;
            _engine.SetPlaybackIntent(false);
            IsPlaying = false;
            _timer.Stop();
            PlayStateChanged?.Invoke(false);
            if (PauseFadeMs <= 0)
                _engine.Pause();
            else
                _ = FadeOutAndPauseAsync(_engine.ExclusiveActive ? Math.Min(90, PauseFadeMs) : PauseFadeMs);
        }
        else
        {
            // 启动恢复上次歌曲后尚未实际打开音频流时，点播放按钮直接触发联网起播
            if (!_engine.HasLoadedTrack(CurrentTrack) || GetResumePosition(CurrentTrack).HasValue)
            {
                CancelFadeOut();
                _playWhenReady = true;
                _engine.SetPlaybackIntent(true);
                RequestPlayTrack?.Invoke(CurrentTrack);
                return;
            }

            CancelFadeOut();
            _engine.Volume = 0.0;
            _playWhenReady = true;
            if (!await ResumeDeviceAsync()) return;
            IsPlaying = true;
            StartPlaybackTimer();
            PlayStateChanged?.Invoke(true);
            _ = FadeInAsync(220);
        }
    }

    private async Task FadeOutAndPauseAsync(int durationMs)
    {
        CancelFadeOut();
        _fadeCts = new CancellationTokenSource();
        var ct = _fadeCts.Token;
        IsFadingOut = true;

        double startVol = _engine.Volume;
        const int stepMs = 15;
        int steps = Math.Max(1, durationMs / stepMs);

        try
        {
            for (int i = 1; i <= steps; i++)
            {
                await Task.Delay(stepMs, ct);
                double t = (double)i / steps;
                double factor = Math.Pow(0.5 * (1.0 + Math.Cos(Math.PI * t)), 1.5);
                _engine.Volume = Math.Max(0.0, startVol * factor);
            }

            _engine.Volume = 0.0;
            if (!ct.IsCancellationRequested && !IsPlaying)
                _engine.Pause();
        }
        catch (OperationCanceledException) { }
        finally
        {
            IsFadingOut = false;
        }
    }

    private async Task FadeInAsync(int durationMs)
    {
        CancelFadeOut();
        _fadeCts = new CancellationTokenSource();
        var ct = _fadeCts.Token;

        double startVol = _engine.Volume;
        const int stepMs = 20;
        int steps = Math.Max(1, durationMs / stepMs);

        try
        {
            for (int i = 1; i <= steps; i++)
            {
                await Task.Delay(stepMs, ct);
                double t = (double)i / steps;
                double factor = 0.5 * (1.0 - Math.Cos(Math.PI * t));
                _engine.Volume = Math.Clamp(startVol + (_targetVolume - startVol) * factor, 0.0, _targetVolume);
            }
            _engine.Volume = _targetVolume;
        }
        catch (OperationCanceledException) { }
    }

    private void CancelFadeOut()
    {
        _fadeCts?.Cancel();
        _fadeCts?.Dispose();
        _fadeCts = null;
        IsFadingOut = false;
    }

    public void Seek(TimeSpan position)
    {
        _cacheQuietUntil = Environment.TickCount64 + 160;
        if (CurrentTrack == null)
            return;
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;
        if (Duration > TimeSpan.Zero && position > Duration) position = Duration;

        if (_pendingGeneration != 0 || !_engine.HasLoadedTrack(CurrentTrack) || GetResumePosition(CurrentTrack).HasValue)
            RememberResumePosition(CurrentTrack, position);
        if (_pendingGeneration != 0 && _engine.UpdateOpeningSeek(CurrentTrack, _pendingGeneration, position))
            _forwardedSeekRevision = _resumeRevision;
        ListeningInterrupted?.Invoke();
        _lastPosAdvanceTickMs = null;
        _pendingSeekTarget = position;
        _seekHoldUntil = DateTime.UtcNow.AddMilliseconds(900);
        _bufferingSeek = null;
        if (_pendingGeneration == 0 && IsCurrentTrackLoaded)
        {
            var attempt = _engine.SeekWhenBufferedAsync(position);
            if (attempt.IsCompletedSuccessfully)
            {
                if (!attempt.Result) _pendingSeekTarget = null;
                PositionUpdated?.Invoke(attempt.Result ? position : Position, Duration);
                SeekCompleted?.Invoke(attempt.Result);
                return;
            }
            _bufferingSeek = attempt;
            _ = FinishBufferedSeekAsync(attempt, CurrentTrack, _playbackGeneration);
        }
        PositionUpdated?.Invoke(position, Duration);
    }

    private async Task FinishBufferedSeekAsync(Task<bool> attempt, TrackItem track, long generation)
    {
        bool reached = await attempt;
        if (_bufferingSeek != attempt) return;
        _bufferingSeek = null;
        if (_disposed || generation != _playbackGeneration || !SameSong(track, CurrentTrack) || !IsCurrentTrackLoaded) return;
        _pendingSeekTarget = null;
        PositionUpdated?.Invoke(Position, Duration);
        SeekCompleted?.Invoke(reached);
    }

    public TrackItem? GetNextTrack(bool manual = false)
    {
        if (_queue.Count == 0) return null;
        var next = manual && Mode == PlayMode.SingleLoop && _playNext == null
            ? _queue[(_currentIndex + 1) % _queue.Count] : PeekNextTrack();
        if (next == null) return null;
        AcceptSelection(next);
        _currentIndex = _queue.IndexOf(next);
        DiscardResumePositionForOtherTrack(next);
        return next;
    }

    public TrackItem? GetPreviousTrack()
    {
        if (_queue.Count == 0) return null;
        if (Mode == PlayMode.Shuffle && _shuffleHistory.TryPop(out var previous) && _queue.Contains(previous))
        {
            _shuffleUpcoming.Remove(previous);
            if (CurrentTrack is { } t) _shuffleUpcoming.Insert(0, t);
            _currentIndex = _queue.IndexOf(previous);
        }
        else _currentIndex = (_currentIndex - 1 + _queue.Count) % _queue.Count;
        _preparingNext = _playNext = null;
        DiscardResumePositionForOtherTrack(CurrentTrack);
        return CurrentTrack;
    }

    public PlayMode CyclePlayMode()
    {
        Mode = Mode switch
        {
            PlayMode.Sequential => PlayMode.SingleLoop,
            PlayMode.SingleLoop => PlayMode.Shuffle,
            PlayMode.Shuffle => PlayMode.Heartbeat,
            _ => PlayMode.Sequential
        };
        return Mode;
    }

    /// <summary>取消旧预加载；手动切歌可保留目标曲目的热切句柄。</summary>
    public void InvalidatePreload(TrackItem? preserveTrack = null)
    {
        _preloadCts?.Cancel();
        _preparingNext = null;
        _engine.ClearPreload(preserveTrack);
        _prefetchTriggeredForTrackId = 0;
    }

    public void InvalidateStalePreload()
    {
        bool invalidPending = _preloadIsValid?.Invoke() == false;
        if (invalidPending) _preloadCts?.Cancel();
        if (_engine.ClearInvalidPreload() || invalidPending) _prefetchTriggeredForTrackId = 0;
    }

    public void SwitchQualityKeepingPosition(TrackItem track, string url, TimeSpan position, bool wasPlaying, bool isLocalFile = false, Func<bool>? isValid = null) =>
        _ = SwitchQualityKeepingPositionAsync(track, url, position, wasPlaying, isLocalFile, isValid);

    public async Task<bool> SwitchQualityKeepingPositionAsync(TrackItem track, string url, TimeSpan position, bool wasPlaying,
        bool isLocalFile = false, Func<bool>? isValid = null, CancellationToken cancellationToken = default)
    {
        _dispatcher.VerifyAccess();
        cancellationToken.ThrowIfCancellationRequested();
        CancelFadeOut();
        DiscardResumePositionForOtherTrack(track);
        RememberResumePosition(track, position);
        var (generation, owner) = BeginPlayRequest(track, wasPlaying, cancellationToken);
        try
        {
            var ct = owner.Token;
            _engine.ClearInvalidPreload();
            _prefetchTriggeredForTrackId = 0;
            _engine.Volume = _targetVolume;
            return await AttachAsync(track, url, isLocalFile, position, 0, isValid, generation, ct);
        }
        finally
        {
            Interlocked.CompareExchange(ref _playCts, null, owner);
            owner.Dispose();
        }
    }

    public bool TryGetSpectrum(float[] fft128) => IsPlaying && _engine.TryGetSpectrum(fft128);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearResumePosition();
        _playWhenReady = false;
        ++_playbackGeneration;
        _pendingGeneration = 0;
        IsPlaying = false;
        CancelFadeOut();
        _playCts?.Cancel();
        _preloadCts?.Cancel();
        _timer.Stop();
        _engine.Dispose();
    }
}
