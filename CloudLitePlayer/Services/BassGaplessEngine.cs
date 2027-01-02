using System.IO;
using CloudLitePlayer.Models;
using ManagedBass;
using ManagedBass.Mix;

namespace CloudLitePlayer.Services;

/// <summary>
/// Float32 stereo streaming on a decoding mixer. Keep equal-rate tracks on
/// one endpoint, and reconfigure on a worker for native exclusive playback.
/// </summary>
public sealed class BassGaplessEngine : IDisposable
{
    internal const int DefaultRate = 48000;
    public const int OutputChannels = 2;
    // BASSmix otherwise takes only front L/R from surround recordings, losing
    // the centre vocal and surrounds. Use the same matrix policy on every attach.
    internal const BassFlags DecoderMixFlags = BassFlags.MixerChanNoRampin | BassFlags.AutoFree |
        BassFlags.MixerChanDownMix;

    // Control threads: _outputGate (when needed) -> _lock -> native mixer -> source.
    // The mixer serializes the state shared with mixtime. That callback must NEVER
    // take either control gate. Replacement/free only run with the endpoint stopped.
    private readonly object _lock = new();
    private int _depth;
    private bool _flushPending;

    private MixerScope EnterMixer()
    {
        Monitor.Enter(_lock);
        try
        {
            int mixer = _mixer;
            if (mixer != 0 && !Bass.ChannelLock(mixer, true))
                throw new InvalidOperationException($"Cannot lock active mixer: {Bass.LastError}");
            _depth++;
            return new MixerScope(this, mixer);
        }
        catch { Monitor.Exit(_lock); throw; }
    }

    private readonly struct MixerScope(BassGaplessEngine engine, int mixer) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                if (mixer != 0) Bass.ChannelLock(mixer, false);
                // A shared sink pulls from the mixer, never lock it in reverse.
                if (--engine._depth == 0 && engine._flushPending)
                {
                    engine._flushPending = false;
                    engine._output.FlushSharedBuffer();
                }
            }
            finally { Monitor.Exit(engine._lock); }
        }
    }

    private int _inFlight;
    private sealed class NativeWork : IDisposable
    {
        private readonly BassGaplessEngine _engine;
        internal NativeWork(BassGaplessEngine engine)
        {
            _engine = engine;
            Interlocked.Increment(ref engine._inFlight);
        }
        public void Dispose() => Interlocked.Decrement(ref _engine._inFlight);
    }
    private readonly SyncProcedure _mixtimeEndProc;

    private readonly object _outputGate = new();
    private readonly BassOutput _output = new();
    private volatile bool _preferExclusive;
    internal bool ExclusiveRequested => _preferExclusive;
    internal event Action<string>? OutputFallback;
    private volatile int _sourceRate;
    private int _mixerRate;

    internal string OutputDescription
    {
        get
        {
            int source = _sourceRate, rate = _output.SampleRate;
            if (!_output.IsOpen || rate == 0) return _preferExclusive ? "设备已释放，播放时自动申请独占" : "播放时使用系统共享输出";
            string mode = _output.IsExclusive ? "WASAPI 独占" : "系统共享";
            string format = _output.ExclusiveFormat switch
            {
                0 => " · 浮点", 1 => " · 8 位", 2 => " · 16 位", 3 => " · 24 位", 4 => " · 32 位", _ => ""
            };
            string input = source > 0 ? $"音源 {source / 1000d:0.###} kHz → " : "";
            string conversion = source > 0 && source != rate ? " · 高质量重采样" : "";
            return $"{input}{mode} {rate / 1000d:0.###} kHz{format} · 双声道{conversion}";
        }
    }


    internal string OutputDeviceId => _output.SelectedId;

    internal void RestoreOutputPreference(bool exclusive, string? id = null)
    {
        _preferExclusive = exclusive;
        _output.SelectedId = id ?? "";
    }

    internal bool SetOutputDevice(string id, out string error)
    {
        lock (_outputGate)
        {
            error = "";
            if (_disposed) { error = "播放器已关闭"; return false; }
            if (id == _output.SelectedId) return true;
            if (BassOutput.SharedIndex(id) == 0) { error = "设备已断开，请刷新设备列表"; return false; }
            string previous = _output.SelectedId;
            if (_isPlaying && _preferExclusive)
            {
                int device = BassOutput.WasapiIndex(id, out var endpoint);
                if (device < 0) { error = "无法在所选设备开启独占"; return false; }
                if (!AudioSessionGuard.CanAcquire(endpoint, out error)) return false;
            }
            // The decode cursor can lead the audible position by an entire endpoint
            // buffer. Do not discard that part of a seekable file on a device swap.
            int handle;
            long position, revision;
            using (EnterMixer())
            {
                handle = _currentHandle;
                revision = _seekRevision;
                position = _output.IsOpen && handle != 0 && _currentIsLocalFile
                    ? BassMix.ChannelGetPosition(handle, PositionFlags.Bytes) : -1;
            }
            if (_output.IsOpen && !_output.Close()) { error = "音频设备释放失败，请重试"; return false; }
            if (position >= 0)
            {
                using (EnterMixer())
                {
                    if (_currentHandle == handle && revision == _seekRevision)
                        BassMix.ChannelSetPosition(handle, position, PositionFlags.Bytes);
                }
            }
            _output.SelectedId = id;
            if (!_isPlaying) return true;
            if (_output.Open(MixerForRate, _preferExclusive, _sourceRate, out error))
            {
                if (!_isPlaying) ReleaseIdleEndpoint();
                return true;
            }

            _output.SelectedId = previous;
            if (!_isPlaying) return false;
            if (EnsureInitialized(_sourceRate))
            {
                if (!_isPlaying) ReleaseIdleEndpoint();
                error = $"无法切换到所选设备（{error}），已恢复原输出";
                return false;
            }
            Pause();
            error = "所选设备和原设备都无法打开，播放已暂停";
            return false;
        }
    }

    internal bool SetExclusive(bool exclusive, out string error)
    {
        lock (_outputGate)
        {
            error = "";
            if (_disposed) { error = "播放器已关闭"; return false; }
            if (!_isPlaying)
            {
                if (_output.IsOpen && (exclusive || _output.IsExclusive) && !_output.Close())
                {
                    error = "未能释放独占设备，请重试";
                    return false;
                }
                _preferExclusive = exclusive;
                return true;
            }
            if (_output.IsOpen && _output.IsExclusive == exclusive)
            {
                _preferExclusive = exclusive;
                return true;
            }
            // Protect an already playing shared stream (including ours). Open checks
            // again before acquisition, also covering resume, startup and device changes.
            if (exclusive && !_output.TryGetFreeEndpoint(out _, out error)) return false;
            if (!EnsureMixer()) { error = "无法初始化音频引擎"; return false; }
            if (!_output.Close()) { error = "未能释放独占设备，请重试"; return false; }
            if (_output.Open(MixerForRate, exclusive, _sourceRate, out error))
            {
                _preferExclusive = exclusive;
                return true;
            }

            // A failed return to shared output must never reacquire exclusive mode.
            _preferExclusive = false;
            if (!exclusive) Thread.Sleep(35); // endpoint may still be changing format
            if (_output.Open(MixerForRate, false, _sourceRate, out string restoreError))
            {
                if (exclusive) return false;
                error = "";
                return true;
            }
            Pause();
            error = $"共享输出不可用（{restoreError}），已暂停播放";
            return false;
        }
    }

    private void ReopenChangedDevice(int generation)
    {
        lock (_outputGate)
        {
            if (_disposed || !_output.IsOpen || generation != _output.Generation) return;
            // Don't play through a different speaker when the user unplugs headphones.
            if (_output.SelectedId.Length != 0)
            {
                bool playing = _isPlaying;
                if (playing) Pause();
                if (!_output.Close()) return;
                _output.SelectedId = "";
                _preferExclusive = false;
                NotifyFallback(playing ? "输出设备已断开，已暂停。继续播放将使用系统默认设备" :
                    "输出设备已断开，下次播放将使用系统默认设备");
                return;
            }
            if (!_output.Close() || !_isPlaying) return;
            if (!EnsureInitialized(_sourceRate))
            {
                Pause();
                NotifyFallback("默认设备不可用，已暂停播放");
            }
        }
    }

    private bool EnsureInitialized(int sourceRate)
    {
        lock (_outputGate)
        {
            if (_disposed || !EnsureMixer()) return false;
            if (_output.IsOpen)
            {
                if (_output.IsExclusive == _preferExclusive && (!_output.IsExclusive || sourceRate == _mixerRate || !_output.Accepts(sourceRate))) return true;
                if (!_output.Close()) return false;
            }
            if (_output.SelectedId.Length != 0 && BassOutput.SharedIndex(_output.SelectedId) == 0)
            {
                _output.SelectedId = "";
                _preferExclusive = false;
                NotifyFallback("保存的设备不可用，已切换到系统默认设备");
            }
            if (_output.Open(MixerForRate, _preferExclusive, sourceRate, out string error)) return true;
            if (!_preferExclusive) return false;
            _preferExclusive = false;
            bool shared = _output.Open(MixerForRate, false, sourceRate, out _);
            NotifyFallback(shared ? $"独占输出不可用（{error}），已使用共享输出" : $"音频输出不可用（{error}）");
            return shared;
        }
    }

    private bool _initialized;
    internal static int LoadDecoder(string name)
    {
        var paths = AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string ?? string.Empty;
        foreach (string dir in paths.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                                    .Prepend(AppContext.BaseDirectory))
        {
            string path = Path.Combine(dir, name);
            if (!File.Exists(path)) continue;
            int handle = Bass.PluginLoad(path);
            if (handle != 0) return handle;
        }
        return 0;
    }

    private int _flacPlugin;
    private int _alacPlugin, _opusPlugin;
    private int _mixer;
    private MixerEffects? _effects;
    private ListeningProfile _profile = new();
    // Local sampling follows the upstream MIT implementation. Never seek the active stream.
    private readonly Dictionary<string, SongLevel> _localGainCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _levelGate = new();
    private volatile int _levelRevision;
    private SongLevel? _currentLevel;

    private void RequestLevelLocked()
    {
        if (!_profile.Normalize || _currentHandle == 0 || _currentTrack is not { IsLocal: true } track) return;
        int revision = _levelRevision;
        _ = Task.Run(() =>
        {
            SongLevel? level;
            lock (_levelGate) level = ScanLocalFileLoudness(track.LocalFilePath, revision);
            if (level == null) return;
            using (EnterMixer())
                if (!_disposed && _profile.Normalize && revision == _levelRevision && _currentHandle != 0 &&
                    ReferenceEquals(track, _currentTrack))
                {
                    _currentLevel = level;
                    _effects?.SetLevel(level);
                }
        });
    }

    private void ChangeLevelLocked(TrackItem track)
    {
        ++_levelRevision;
        _currentLevel = track.Source == MusicSource.Netease ? track.PlaybackLevel : null;
        _effects?.NewTrack(_currentLevel);
    }

    internal SongLevel? ScanLocalFileLoudness(string filePath, int revision)
    {
        try
        {
            if (_disposed || revision != _levelRevision || !Path.IsPathFullyQualified(filePath) ||
                filePath.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(filePath))
                return null;
            var fi = new FileInfo(filePath);
            string cacheKey = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            lock (_localGainCache)
            {
                if (_localGainCache.TryGetValue(cacheKey, out var cached))
                    return cached;
            }

            int handle = 0;
            try
            {
                Bass.CurrentDevice = 0;
                handle = Bass.CreateStream(filePath, 0, 0, BassFlags.Decode | BassFlags.Float);
                if (handle == 0) return null;
                if (!Bass.ChannelGetInfo(handle, out var info) || info.Frequency is < 8000 or > 384000 || info.Channels is < 1 or > 8)
                    return null;
                long totalBytes = Bass.ChannelGetLength(handle, PositionFlags.Bytes);
                double durationSec = totalBytes > 0 ? Bass.ChannelBytes2Seconds(handle, totalBytes) : 0;
                if (durationSec <= 0.5) return null;

                const int segments = 14;
                int channels = info.Channels;
                int fs = info.Frequency;
                int windowFrames = Math.Max(2048, (int)(fs * 0.25));
                var buf = new float[windowFrames * channels];
                double hpAlpha = 1.0 - Math.Exp(-2.0 * Math.PI * 65.0 / fs);

                double sumEnergy = 0;
                long totalActive = 0;
                double maxPeak = 0;

                for (int s = 0; s < segments; s++)
                {
                    if (_disposed || revision != _levelRevision) return null;
                    double frac = (s + 0.5) / segments;
                    double targetSec = durationSec * (0.04 + 0.92 * frac);
                    long bytePos = Bass.ChannelSeconds2Bytes(handle, targetSec);
                    if (bytePos < 0 || !Bass.ChannelSetPosition(handle, bytePos, PositionFlags.Bytes))
                        continue;

                    int readBytes = Bass.ChannelGetData(handle, buf, buf.Length * sizeof(float));
                    if (readBytes <= 0) continue;
                    int floatsRead = Math.Min(buf.Length, readBytes / sizeof(float));
                    int framesRead = floatsRead / channels;
                    double hpL = 0, hpR = 0;
                    for (int f = 0; f < framesRead; f++)
                    {
                        int baseIdx = f * channels;
                        double l = buf[baseIdx];
                        double r = channels > 1 ? buf[baseIdx + 1] : l;
                        double absMax = Math.Max(Math.Abs(l), Math.Abs(r));
                        if (!double.IsFinite(absMax)) return null;
                        if (absMax > maxPeak) maxPeak = absMax;

                        hpL += hpAlpha * (l - hpL);
                        hpR += hpAlpha * (r - hpR);
                        double dl = l - hpL;
                        double dr = r - hpR;
                        double energy = 0.5 * (dl * dl + dr * dr);
                        if (energy > 1e-4)
                        {
                            sumEnergy += energy;
                            totalActive++;
                        }
                    }
                }

                if (totalActive < 512 || maxPeak < 0.005)
                    return null;

                double rms = Math.Sqrt(sumEnergy / totalActive);
                double lufsApprox = 20.0 * Math.Log10(Math.Max(rms, 1e-6)) - 0.691;
                double gainDb = Math.Clamp(-18.0 - lufsApprox, -24.0, 18.0);
                double peak = Math.Clamp(maxPeak, 0.02, 4.0);
                var result = new SongLevel(gainDb, peak, "本地采样");
                lock (_localGainCache)
                {
                    if (_localGainCache.Count > 256) _localGainCache.Clear();
                    _localGainCache[cacheKey] = result;
                }
                return result;
            }
            finally
            {
                if (handle != 0)
                {
                    try { Bass.StreamFree(handle); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("ReplayGain", $"Local scan failed: {ex.GetType().Name}");
            return null;
        }
    }

    internal void ApplyEffects(ListeningProfile profile)
    {
        using (EnterMixer())
        {
            bool wasEnabled = _profile.Normalize;
            _profile = profile.Normalized();
            _effects?.Configure(_profile);
            if (wasEnabled != _profile.Normalize)
            {
                ++_levelRevision;
                if (_profile.Normalize) RequestLevelLocked();
            }
        }
    }

    private int _currentHandle;
    private long _seekRevision;
    private bool _waitingForSeek;
    private OpeningSeek? _openingSeek;

    // Each open has its own target. A later click can supersede an earlier, still
    // unbuffered position without reopening the URL or letting the intro reach the mixer.
    private sealed class OpeningSeek(TrackItem track, long generation, TimeSpan? start)
    {
        internal TrackItem Track { get; } = track;
        internal long Generation { get; } = generation;
        internal long Ticks = Math.Max(0, start?.Ticks ?? 0);
    }

    internal bool UpdateOpeningSeek(TrackItem track, long generation, TimeSpan position)
    {
        using (EnterMixer())
        {
            if (_disposed || _openingSeek is not { } open || open.Generation != generation ||
                !SameTrack(open.Track, track)) return false;
            Interlocked.Exchange(ref open.Ticks, Math.Max(0, position.Ticks));
            return true;
        }
    }
    private TrackItem? _currentTrack;
    private double _currentDurationSec;
    // BASS reports the audible position after subtracting device latency.
    // As queued samples drain that correction changes even for a paused input.
    // Keep the user's pause/seek point stable without rewinding a live stream.
    private TimeSpan? _pausedPosition;
    private bool _currentIsLocalFile;

    private int _nextHandle;
    private int _nextRate;
    private bool _nextNative;
    private TrackItem? _nextTrack;
    private double _nextDurationSec;
    private string? _nextUrl;
    private Func<bool>? _nextIsValid;
    private long _preloadGeneration;
    private long _currentGeneration;
    private long _transition;
    private volatile bool _playWhenReady;
    private bool _nextIsLocalFile;

    private volatile bool _isPlaying;
    private volatile bool _isMuted;
    private volatile float _volume = 0.75f;
    private volatile bool _disposed;

    public event Action<TrackItem>? GaplessAdvanced;
    public event Action<TrackItem, int>? TrackFinished;
    public event Action<TrackItem>? TrackEndedWithoutNext;
    public event Action<TrackItem, TimeSpan>? StreamStalledOrDropped;
    public event Action<TrackItem, string, string>? PlaybackFailed;
    internal event Action<TrackItem, long, long>? GaplessAdvancedForPlayback;
    internal event Action<TrackItem, long, long>? TrackEndedForPlayback;
    internal event Action<TrackItem, TimeSpan, long, long>? StreamStalledOrDroppedForPlayback;
    internal event Action<TrackItem, string, string, long>? PlaybackFailedForPlayback;

    private void NotifyFallback(string message) => AfterOutput(() => OutputFallback?.Invoke(message));

    private void AfterOutput(Action notify)
    {
        if (!Monitor.IsEntered(_outputGate)) { notify(); return; }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_outputGate) { if (_disposed) return; }
            notify();
        });
    }

    private void ReportPlaybackFailure(TrackItem track, string url, string error, long generation)
    {
        AfterOutput(() =>
        {
            PlaybackFailedForPlayback?.Invoke(track, url, error, generation);
            PlaybackFailed?.Invoke(track, url, error);
        });
    }

    public BassGaplessEngine()
    {
        // 保持强引用，防止原生 C 回调期间被 GC 回收
        _mixtimeEndProc = OnMixtimeTrackEnd;
        _output.DeviceChanged += ReopenChangedDevice;
    }

    public double Volume
    {
        get => _volume;
        set
        {
            _volume = (float)Math.Clamp(value, 0.0, 1.0);
            ApplyMixerVolume();
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            _isMuted = value;
            ApplyMixerVolume();
        }
    }

    public bool IsPlaying => _isPlaying;
    public bool CurrentIsLocalFile
    {
        get { using (EnterMixer()) return _currentIsLocalFile; }
    }

    internal bool IsCurrentTransition(long transition)
    {
        using (EnterMixer()) return !_disposed && transition == _transition;
    }

    public TimeSpan Position
    {
        get
        {
            using (EnterMixer())
            {
                if (_currentHandle == 0) return TimeSpan.Zero;
                if (_pausedPosition is { } paused) return paused;
                long posBytes = BassMix.ChannelGetPosition(_currentHandle, PositionFlags.Bytes);
                if (posBytes < 0) return TimeSpan.Zero;
                double sec = Bass.ChannelBytes2Seconds(_currentHandle, posBytes);
                return sec > 0 ? TimeSpan.FromSeconds(sec) : TimeSpan.Zero;
            }
        }
    }

    public TimeSpan Duration
    {
        get
        {
            using (EnterMixer())
            {
                if (_currentDurationSec > 0)
                    return TimeSpan.FromSeconds(_currentDurationSec);
                if (_currentHandle != 0)
                {
                    long lenBytes = Bass.ChannelGetLength(_currentHandle, PositionFlags.Bytes);
                    if (lenBytes > 0)
                    {
                        double sec = Bass.ChannelBytes2Seconds(_currentHandle, lenBytes);
                        if (sec > 0)
                        {
                            _currentDurationSec = sec;
                            return TimeSpan.FromSeconds(sec);
                        }
                    }
                }
                return _currentTrack != null ? TimeSpan.FromMilliseconds(_currentTrack.DurationMs) : TimeSpan.Zero;
            }
        }
    }

    // 保留上游按 ID 查询的接口；内部路径使用 Source + Id 的强身份版本。
    public bool HasPreloaded(long trackId)
    {
        using (EnterMixer())
            return _nextHandle != 0 && _nextTrack?.Id == trackId && _nextIsValid?.Invoke() != false;
    }

    public bool HasPreloaded(TrackItem track)
    {
        using (EnterMixer())
        {
            return _nextHandle != 0 && SameTrack(_nextTrack, track) && _nextIsValid?.Invoke() != false;
        }
    }

    public bool HasLoadedTrack(long trackId)
    {
        using (EnterMixer())
            return _currentHandle != 0 && _currentTrack?.Id == trackId;
    }

    public bool HasLoadedTrack(TrackItem track)
    {
        using (EnterMixer())
        {
            return _currentHandle != 0 && SameTrack(_currentTrack, track);
        }
    }

    internal static bool SameTrack(TrackItem? left, TrackItem right) =>
        AudioPlayerService.SameSong(left, right);

    private bool EnsureMixer()
    {
        if (_disposed) return false;
        if (_initialized) return true;

        try
        {
            // 网络预缓冲参数控制起播条件，不限制可定位网络流占用的总内存。
            Bass.Configure(Configuration.NetBufferLength, 15000);
            Bass.Configure(Configuration.NetPreBuffer, 10);
            Bass.Configure(Configuration.NetReadTimeOut, 30000);
            Bass.Configure(Configuration.NetTimeOut, 15000);
            Bass.NetAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
            Bass.Configure(Configuration.UpdatePeriod, 15);
            Bass.Configure(Configuration.PlaybackBufferLength, 120);

            if (!Bass.Init(0, DefaultRate, DeviceInitFlags.Default))
            {
                var err = Bass.LastError;
                if (err != Errors.Already)
                {
                    DiagnosticLogger.Error("BASS", $"Bass.Init failed: {err}");
                    return false;
                }
            }

            Bass.CurrentDevice = 0;
            // BASS loads plugins itself. In a single-file build the host extracts native
            // libraries into its own search directory, separate from the player's EXE.
            _flacPlugin = LoadDecoder("bassflac.dll");
            _alacPlugin = LoadDecoder("bassalac.dll");
            _opusPlugin = LoadDecoder("bassopus.dll");
            DiagnosticLogger.Info("BASS", $"Decoder handles FLAC={_flacPlugin}, ALAC={_alacPlugin}");

            if (MixerForRate(DefaultRate) == 0)
            {
                DiagnosticLogger.Error("BASS", $"CreateMixerStream failed: {Bass.LastError}");
                return false;
            }

            ApplyMixerVolume();
            _initialized = true;
            DiagnosticLogger.Info("BASS", $"Engine initialized | BASS={Bass.Version} | Mixer={_mixer}");
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Error("BASS", "EnsureInitialized exception", ex);
            return false;
        }
    }

    // Called under _outputGate with the endpoint stopped. Transfer the same
    // decoder (including HTTP buffer and pause state) on a rate-changing toggle.
    private int MixerForRate(int rate)
    {
        if (_mixer != 0 && _mixerRate == rate) return _mixer;
        Bass.CurrentDevice = 0;
        int replacement = BassMix.CreateMixerStream(rate, OutputChannels,
            BassFlags.Float | BassFlags.MixerNonStop | BassFlags.Decode | BassFlags.MixerPositionEx);
        if (replacement == 0) return 0;
        lock (_lock)
        {
            int old = _mixer;
            var oldEffects = _effects;
            var nextEffects = new MixerEffects(rate, _profile);
            if (_currentHandle != 0) nextEffects.SetLevel(_currentLevel);
            if (Bass.ChannelSetDSP(replacement, nextEffects.Callback, IntPtr.Zero, 10) == 0)
            {
                Bass.StreamFree(replacement);
                DiagnosticLogger.Error("BASS", "Cannot attach stereo processing");
                return 0;
            }
            if (_currentHandle != 0)
            {
                int decoder = _currentHandle;
                var flags = DecoderMixFlags;
                if (!_isPlaying) flags |= BassFlags.MixerChanPause;
                BassMix.ChannelFlags(decoder, 0, BassFlags.AutoFree);
                if (!BassMix.MixerRemoveChannel(decoder) || !BassMix.MixerAddChannel(replacement, decoder, flags))
                {
                    if (BassMix.MixerAddChannel(old, decoder, flags))
                        BassMix.ChannelSetSync(decoder, SyncFlags.End | SyncFlags.Mixtime, 0, _mixtimeEndProc, IntPtr.Zero);
                    Bass.StreamFree(replacement);
                    return 0;
                }
                BassMix.ChannelSetSync(decoder, SyncFlags.End | SyncFlags.Mixtime, 0, _mixtimeEndProc, IntPtr.Zero);
            }
            _effects = nextEffects;
            _mixer = replacement;
            _mixerRate = rate;
            ApplyMixerVolume();
            if (old != 0) Bass.StreamFree(old);
            GC.KeepAlive(oldEffects);
            return replacement;
        }
    }

    private void ApplyMixerVolume()
    {
        if (_effects is { } fx) fx.Volume = _isMuted ? 0f : _volume;
    }

    // BASS 2.4.18 duplicates this handle. The OS removes the temporary file
    // when both the producer and the last decoder have released it.
    [System.Runtime.InteropServices.DllImport("bass", EntryPoint = "BASS_StreamCreateFile")]
    private static extern int OpenBufferedFile(int fileType, Microsoft.Win32.SafeHandles.SafeFileHandle file,
        long offset, long length, BassFlags flags);

    private static int CreateDecodeStream(TrackItem track, string url, bool isLocalFile, out double durationSec,
        out Errors lastErr, FileStream? buffered = null)
    {
        Bass.CurrentDevice = 0;
        durationSec = track.DurationMs > 0 ? track.DurationMs / 1000.0 : 0;
        lastErr = Errors.OK;

        int handle;
        if (buffered != null)
        {
            const int BassFileHandle = 4;
            handle = OpenBufferedFile(BassFileHandle, buffered.SafeFileHandle, 0, 0,
                BassFlags.Decode | BassFlags.Float | BassFlags.Prescan);
        }
        else if (isLocalFile)
        {
            handle = Bass.CreateStream(url, 0, 0, BassFlags.Decode | BassFlags.Float | BassFlags.Prescan);
        }
        else
        {
            // 按实际 URL 域名决定自定义 Header（避免 QQ→网易云兜底直链误带 y.qq.com Referer 被 403）
            bool isQqCdn = PlaybackPreparation.IsQqCdnUrl(url);
            string bassUrl = isQqCdn
                ? $"{url}\r\nReferer: https://y.qq.com/\r\nUser-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36\r\n"
                : url;
            handle = Bass.CreateStream(bassUrl, 0, BassFlags.Decode | BassFlags.Float, null, IntPtr.Zero);
        }

        if (handle == 0)
        {
            lastErr = Bass.LastError;
            return 0;
        }

        // BASSmix reads the SRC quality on the source stream. Matching
        // rates bypass conversion entirely. Level 6 selects 256-point sinc.
        Bass.ChannelSetAttribute(handle, ChannelAttribute.SampleRateConversion, 6);
        long lenBytes = Bass.ChannelGetLength(handle, PositionFlags.Bytes);
        if (lenBytes > 0)
        {
            double sec = Bass.ChannelBytes2Seconds(handle, lenBytes);
            if (sec > 0) durationSec = sec;
        }
        return handle;
    }

    /// <summary>
    /// 后台预取下一首，省内存模式下优先使用可定位的短期文件。
    /// </summary>
    public async Task<bool> PreloadNextAsync(TrackItem track, string url, bool isLocalFile, CancellationToken ct,
        Func<bool>? isValid = null, Func<CancellationToken, Task<FileStream?>>? prepare = null)
    {
        using var work = new NativeWork(this);
        if (_disposed || string.IsNullOrEmpty(url))
            return false;

        long generation;
        using (EnterMixer())
        {
            generation = _preloadGeneration;
            if (ct.IsCancellationRequested || _disposed || isValid?.Invoke() == false) return false;
            if (_nextHandle != 0 && SameTrack(_nextTrack, track) && _nextUrl == url && _nextIsValid?.Invoke() != false)
                return true;
        }

        int newHandle = 0;
        double newDur = 0;
        Errors err = Errors.OK;

        await Task.Run(async () =>
        {
            if (ct.IsCancellationRequested || _disposed) return;
            using var buffered = !isLocalFile && prepare != null ? await prepare(ct).ConfigureAwait(false) : null;
            using (EnterMixer())
                if (ct.IsCancellationRequested || _disposed || generation != _preloadGeneration || isValid?.Invoke() == false) return;
            lock (_outputGate) if (_disposed || ct.IsCancellationRequested || !EnsureMixer()) return;
            if (buffered != null)
            {
                newHandle = CreateDecodeStream(track, url, true, out newDur, out err, buffered);
                if (newHandle != 0) isLocalFile = true;
            }
            if (newHandle == 0 && !ct.IsCancellationRequested)
                newHandle = CreateDecodeStream(track, url, isLocalFile, out newDur, out err);
        }, ct).ConfigureAwait(false);

        if (newHandle == 0)
        {
            DiagnosticLogger.Warn("BASS", $"PreloadNext failed ({track.Name}): {err}");
            return false;
        }

        if (ct.IsCancellationRequested || _disposed)
        {
            Bass.StreamFree(newHandle);
            return false;
        }

        int nextRate = Bass.ChannelGetInfo(newHandle).Frequency;
        bool native = _output.Accepts(nextRate);
        int oldNext = 0;
        bool committed = false;
        using (EnterMixer())
        {
            if (!ct.IsCancellationRequested && !_disposed && generation == _preloadGeneration && isValid?.Invoke() != false)
            {
                oldNext = _nextHandle;
                _nextHandle = newHandle;
                _nextRate = nextRate;
                _nextNative = native;
                _nextTrack = track;
                _nextDurationSec = newDur;
                _nextUrl = url;
                _nextIsValid = isValid;
                _nextIsLocalFile = isLocalFile;
                committed = true;
            }
        }
        if (!committed)
        {
            Bass.StreamFree(newHandle);
            return false;
        }

        if (oldNext != 0)
            Bass.StreamFree(oldNext);

        DiagnosticLogger.Info("BASS", $"Preloaded next track ready: {track.Name} (handle={newHandle})");
        return true;
    }

    /// <summary>
    /// 播放指定曲目：命中已预热的 Next 句柄则 0ms 热切换；否则后台打开解码流并无缝接入单一常开混音器。
    /// </summary>
    public Task<bool> PlayAsync(TrackItem track, string url, bool isLocalFile, TimeSpan? startPosition, bool startPlaying, CancellationToken ct, Func<bool>? isValid = null, long playbackGeneration = 0)
    {
        // Register play/pause intent synchronously. Waiting for an endpoint change,
        // opening the mixer and attaching a preloaded track must not stall the UI.
        var open = new OpeningSeek(track, playbackGeneration, startPosition);
        using (EnterMixer())
        {
            if (_disposed || ct.IsCancellationRequested || isValid?.Invoke() == false) return Task.FromResult(false);
            ++_seekRevision;
            _openingSeek = open;
            _playWhenReady = startPlaying;
        }
        return Task.Run(async () =>
        {
            try { return await OpenTrackAsync(track, url, isLocalFile, open, ct, isValid, playbackGeneration).ConfigureAwait(false); }
            finally
            {
                using (EnterMixer())
                {
                    if (_openingSeek == open)
                    {
                        _openingSeek = null;
                        EndSeekHoldLocked();
                    }
                }
            }
        });
    }

    private async Task<bool> OpenTrackAsync(TrackItem track, string url, bool isLocalFile, OpeningSeek open,
        CancellationToken ct, Func<bool>? isValid, long playbackGeneration)
    {
        using var work = new NativeWork(this);
        lock (_outputGate)
        {
            if (_disposed || ct.IsCancellationRequested || isValid?.Invoke() == false) return false;
            if (!EnsureMixer())
            {
                ReportPlaybackFailure(track, url, "音频引擎初始化失败", playbackGeneration);
                return false;
            }
        }

        int newHandle = 0;
        double newDur = 0;
        if (Interlocked.Read(ref open.Ticks) == 0)
        {
            int staleNext;
            using (EnterMixer())
            {
                staleNext = DetachInvalidPreloadLocked();
                if (!ct.IsCancellationRequested && !_disposed && isValid?.Invoke() != false &&
                    _nextHandle != 0 && SameTrack(_nextTrack, track) && _nextUrl == url)
                {
                    newHandle = _nextHandle;
                    newDur = _nextDurationSec;
                    isLocalFile = _nextIsLocalFile;
                    _nextHandle = 0;
                    _nextTrack = null;
                    _nextDurationSec = 0;
                    _nextUrl = null;
                    _nextIsValid = null;
                    _nextIsLocalFile = false;
                }
            }
            if (staleNext != 0) Bass.StreamFree(staleNext);
        }

        Errors err = Errors.OK;
        if (newHandle == 0)
        {
            try
            {
                if (ct.IsCancellationRequested || _disposed) return false;
                newHandle = CreateDecodeStream(track, url, isLocalFile, out newDur, out err);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

        if (ct.IsCancellationRequested || _disposed || isValid?.Invoke() == false)
        {
            if (newHandle != 0) Bass.StreamFree(newHandle);
            return false;
        }

        if (newHandle == 0)
        {
            DiagnosticLogger.Error("BASS", $"CreateDecodeStream failed ({track.Name}): {err}");
            ReportPlaybackFailure(track, url, $"BASS 解码失败 ({err})", playbackGeneration);
            return false;
        }

        }
        int dupNext = 0;
        int sourceRate = Bass.ChannelGetInfo(newHandle).Frequency;
        long applied = 0;
        while (true)
        {
            long requested = Interlocked.Read(ref open.Ticks);
            if (requested != applied)
            {
                double seconds = TimeSpan.FromTicks(requested).TotalSeconds;
                if (newDur > 0) seconds = Math.Min(seconds, Math.Max(0, newDur - 0.05));
                long bytePos = Bass.ChannelSeconds2Bytes(newHandle, seconds);
                bool positioned = bytePos >= 0 && Bass.ChannelSetPosition(newHandle, bytePos, PositionFlags.Bytes);
                if (!positioned && !isLocalFile && bytePos >= 0)
                {
                    positioned = await WaitForSeekAsync(() =>
                    {
                        if (_disposed || isValid?.Invoke() == false ||
                            requested != Interlocked.Read(ref open.Ticks)) return (false, -1L);
                        if (Bass.ChannelSetPosition(newHandle, bytePos, PositionFlags.Bytes)) return (true, 0L);
                        return (false, DownloadedBytes(newHandle));
                    }, ct).ConfigureAwait(false);
                }
                if (!positioned)
                {
                    if (!ct.IsCancellationRequested && !_disposed && isValid?.Invoke() != false &&
                        requested != Interlocked.Read(ref open.Ticks))
                    {
                        applied = -1; // Even a superseding request for 0 must be honoured.
                        continue;
                    }
                    Bass.StreamFree(newHandle);
                    if (!ct.IsCancellationRequested && !_disposed && isValid?.Invoke() != false)
                        ReportPlaybackFailure(track, url, "音频恢复位置定位失败", playbackGeneration);
                    return false;
                }
                applied = requested;
            }
            lock (_outputGate)
            {
                if (_disposed || ct.IsCancellationRequested || isValid?.Invoke() == false || (_playWhenReady && !EnsureInitialized(sourceRate)))
                {
                    FreeChannelDetached(newHandle);
                    if (!_disposed && !ct.IsCancellationRequested && isValid?.Invoke() != false) ReportPlaybackFailure(track, url, "音频输出初始化失败", playbackGeneration);
                    return false;
                }
                using (EnterMixer())
                {
                    if (_disposed || ct.IsCancellationRequested || isValid?.Invoke() == false) { FreeChannelDetached(newHandle); ReleaseIdleEndpoint(); return false; }
                    if (_openingSeek != open)
                    {
                        FreeChannelDetached(newHandle);
                        ReleaseIdleEndpoint();
                        return false;
                    }
                    // The last click may have arrived while opening the audio device.
                    // Check under the same lock as UpdateOpeningSeek before enabling output.
                    if (requested != Interlocked.Read(ref open.Ticks)) continue;
                    // Attach paused so that a failed format change cannot silently
                    // detach the previous song, or mix the two songs together.
                    if (!BassMix.MixerAddChannel(_mixer, newHandle,
                        DecoderMixFlags | BassFlags.MixerChanPause))
                    {
                        var reason = Bass.LastError;
                        FreeChannelDetached(newHandle);
                        ReleaseIdleEndpoint();
                    ReportPlaybackFailure(track, url, $"无法连接音频混音器（{reason}）", playbackGeneration);
                        return false;
                    }
                    if (_nextHandle != 0 && SameTrack(_nextTrack, track))
                    {
                        dupNext = _nextHandle;
                        _nextHandle = 0;
                        _nextTrack = null;
                        _nextDurationSec = 0;
                        _nextUrl = null;
                        _nextIsValid = null;
                        _nextIsLocalFile = false;
                    }
                    _openingSeek = null;
                    _sourceRate = sourceRate;
                    AttachAsCurrentLocked(newHandle, track, newDur, isLocalFile, _playWhenReady, playbackGeneration);
                }
            }
            break;
        }
        if (dupNext != 0) Bass.StreamFree(dupNext);
        DiagnosticLogger.Info("BASS", $"PlayAsync started: {track.Name} ({track.Source}, local={isLocalFile}, handle={newHandle})");
        return true;
    }

    private void AttachAsCurrentLocked(int handle, TrackItem track, double durationSec, bool isLocalFile,
        bool startPlaying, long playbackGeneration)
    {
        if (_currentHandle != 0)
            DetachAndFree(_currentHandle);

        ++_seekRevision;
        _waitingForSeek = false;
        _currentHandle = handle;
        _pausedPosition = null;
        _currentTrack = track;
        _effects?.Reset();
        ChangeLevelLocked(track);
        RequestLevelLocked();
        _currentDurationSec = durationSec;
        _currentGeneration = playbackGeneration;
        ++_transition;
        _currentIsLocalFile = isLocalFile;
        _isPlaying = startPlaying;

        BassMix.ChannelSetSync(handle, SyncFlags.End | SyncFlags.Mixtime, 0, _mixtimeEndProc, IntPtr.Zero);
        if (startPlaying)
            BassMix.ChannelFlags(handle, 0, BassFlags.MixerChanPause);
        // 清空混音器旧残留缓冲，切歌/定位瞬时生效，同时声卡保持常开
        _flushPending = true;
        ApplyMixerVolume();
    }

    /// <summary>
    /// 在 BASS 原生混音线程的精确最后一个采样点触发：
    /// 立刻把预热的 _nextHandle 接入同一混音器，实现 0.000ms 真·采样级无缝拼接！
    /// </summary>
    private void OnMixtimeTrackEnd(int syncHandle, int channel, int data, IntPtr user)
    {
        TrackItem? finishedTrack = null;
        int finishedSecs = 0;
        TrackItem? promotedTrack = null;
        long playbackGeneration;
        long transition;
        TrackItem? droppedTrack = null;
        double droppedPosSec = 0;

        // BASS already serializes this mixtime callback with EnterMixer().
        {
            if (channel != _currentHandle || _disposed)
                return;

            // 在原生 EOF 创建事件时保存身份，后续线程池/Dispatcher 都不得重新捕获。
            playbackGeneration = _currentGeneration;
            ++_seekRevision;
            _waitingForSeek = false;
            transition = ++_transition;

            // 关键：区分“真正播完”与“弱网断流导致提前 EOF”。位置查询失败时不据此判定断流。
            long posBytes = BassMix.ChannelGetPosition(channel, PositionFlags.Bytes);
            double posSec = posBytes >= 0 ? Bass.ChannelBytes2Seconds(channel, posBytes) : 0;
            bool isPrematureNetworkDrop = !_currentIsLocalFile
                && posBytes >= 0 && _currentDurationSec > 10.0
                && posSec < (_currentDurationSec - 3.5);

            if (isPrematureNetworkDrop)
            {
                droppedTrack = _currentTrack;
                droppedPosSec = Math.Max(0, posSec);
                _currentHandle = 0;
                _sourceRate = 0;
                _currentTrack = null;
                _currentDurationSec = 0;
                _currentIsLocalFile = false;
                _isPlaying = false;
            }
            else
            {
                finishedTrack = _currentTrack;
                finishedSecs = (int)Math.Max(0, _currentDurationSec);

                int invalidNext = DetachInvalidPreloadLocked();
                if (invalidNext != 0) FreeChannelDetached(invalidNext);
                // Never tear down a WASAPI endpoint on its own mix thread.
                // Leave a different-rate preload for the normal playback worker.
                bool changeFormat = _output.IsExclusive && _nextNative && _nextRate != _mixerRate;
                if (_nextHandle != 0 && _nextTrack != null && !changeFormat)
                {
                    int nextH = _nextHandle;
                    var nextT = _nextTrack;
                    double nextD = _nextDurationSec;
                    bool nextLocal = _nextIsLocalFile;

                    _nextHandle = 0;
                    _nextTrack = null;
                    _nextDurationSec = 0;
                    _nextUrl = null;
                    _nextIsValid = null;
                    _nextIsLocalFile = false;

                    // 关键：在同一个 Mixtime 回调里将下一首直接拼进混音器！
                    // 严禁调用 ChannelSetPosition(_mixer, 0) 以免丢弃当前曲目最后几十毫秒的缓冲尾部！
                    var flags = DecoderMixFlags;
                    if (!_playWhenReady) flags |= BassFlags.MixerChanPause;
                    if (BassMix.MixerAddChannel(_mixer, nextH, flags))
                    {
                        BassMix.ChannelSetSync(nextH, SyncFlags.End | SyncFlags.Mixtime, 0, _mixtimeEndProc, IntPtr.Zero);
                        _currentHandle = nextH;
                        _pausedPosition = null;
                        _sourceRate = _nextRate;
                        _currentTrack = nextT;
                        ChangeLevelLocked(nextT);
                        _currentDurationSec = nextD;
                        _currentIsLocalFile = nextLocal;
                        _isPlaying = _playWhenReady;
                        promotedTrack = nextT;
                    }
                    else
                    {
                        FreeChannelDetached(nextH);
                        _currentHandle = 0;
                        _currentTrack = null;
                        _currentDurationSec = 0;
                        _currentIsLocalFile = false;
                        _isPlaying = false;
                    }
                }
                else
                {
                    _currentHandle = 0;
                    _currentTrack = null;
                    _currentDurationSec = 0;
                    _currentIsLocalFile = false;
                    _isPlaying = false;
                }
                if (_currentHandle == 0) _sourceRate = 0;
            }
        }

        // 所有 UI 事件投递到线程池，绝不阻塞原生音频混音线程
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (promotedTrack is { IsLocal: true })
            {
                using (EnterMixer()) if (!_disposed && ReferenceEquals(_currentTrack, promotedTrack)) RequestLevelLocked();
            }
            if (promotedTrack == null || !_isPlaying) ReleaseIdleEndpoint();
            if (droppedTrack != null)
            {
                DiagnosticLogger.Warn("BASS", $"Premature network drop at {droppedPosSec:F1}s: {droppedTrack.Name}");
                var resumePosition = TimeSpan.FromSeconds(droppedPosSec);
                StreamStalledOrDroppedForPlayback?.Invoke(droppedTrack, resumePosition, playbackGeneration, transition);
                StreamStalledOrDropped?.Invoke(droppedTrack, resumePosition);
                return;
            }

            if (finishedTrack != null)
                TrackFinished?.Invoke(finishedTrack, finishedSecs);

            if (promotedTrack != null)
            {
                DiagnosticLogger.Info("BASS", $"Gapless mixtime spliced -> {promotedTrack.Name}");
                GaplessAdvancedForPlayback?.Invoke(promotedTrack, playbackGeneration, transition);
                GaplessAdvanced?.Invoke(promotedTrack);
            }
            else if (finishedTrack != null)
            {
                TrackEndedForPlayback?.Invoke(finishedTrack, playbackGeneration, transition);
                TrackEndedWithoutNext?.Invoke(finishedTrack);
            }
        });
    }

    internal void SetPlaybackIntent(bool playWhenReady)
    {
        using (EnterMixer())
        {
            if (playWhenReady) _pausedPosition = null;
            else if (_currentHandle != 0) _pausedPosition ??= Position;
            _playWhenReady = playWhenReady;
        }
    }

    internal bool ExclusiveActive => _output.IsExclusive && _output.IsOpen;

    // Never free the endpoint from a BASS mixer callback or while holding the channel lock.
    private void ReleaseIdleEndpoint()
    {
        if (!_output.IsExclusive) return;
        _ = Task.Run(() =>
        {
            lock (_outputGate)
            {
                if (!_disposed && !_isPlaying && _output.IsExclusive) _output.Close();
            }
        });
    }

    public void Pause()
    {
        using (EnterMixer())
        {
            if (_currentHandle != 0) _pausedPosition ??= Position;
            _playWhenReady = false;
            _isPlaying = false;
            if (_currentHandle != 0)
                BassMix.ChannelFlags(_currentHandle, BassFlags.MixerChanPause, BassFlags.MixerChanPause);
        }
        ReleaseIdleEndpoint();
    }

    internal async Task<bool> ResumeAsync()
    {
        int handle;
        using (EnterMixer())
        {
            _playWhenReady = true;
            handle = _currentHandle;
            if (handle == 0) return false;
        }
        bool Start()
        {
            lock (_outputGate)
            {
                if (_disposed || !_playWhenReady || _currentHandle != handle) return false;
                if (!EnsureInitialized(_sourceRate)) return false;
                using (EnterMixer())
                {
                    if (_playWhenReady && _currentHandle == handle)
                    {
                        if (!_waitingForSeek) BassMix.ChannelFlags(handle, 0, BassFlags.MixerChanPause);
                        _pausedPosition = null;
                        _isPlaying = true;
                        return true;
                    }
                }
                ReleaseIdleEndpoint();
                return false;
            }
        }
        return await Task.Run(Start);
    }

    public void SilenceAndDetachCurrent()
    {
        int oldCur;
        using (EnterMixer())
        {
            _playWhenReady = false;
            _isPlaying = false;
            oldCur = _currentHandle;
            ++_seekRevision;
            _openingSeek = null;
            _waitingForSeek = false;
            _currentHandle = 0;
            _sourceRate = 0;
            _currentTrack = null;
            _currentDurationSec = 0;
            _currentIsLocalFile = false;
            if (oldCur != 0)
                DetachAndFree(oldCur);
            if (_mixer != 0)
                _flushPending = true;
        }
        ReleaseIdleEndpoint();

    }

    private int DetachInvalidPreloadLocked()
    {
        if (_nextHandle == 0 || _nextIsValid?.Invoke() != false) return 0;
        int stale = _nextHandle;
        _nextHandle = 0;
        _nextTrack = null;
        _nextDurationSec = 0;
        _nextUrl = null;
        _nextIsValid = null;
        _nextIsLocalFile = false;
        return stale;
    }

    public bool ClearInvalidPreload()
    {
        int stale;
        using (EnterMixer())
        {
            stale = DetachInvalidPreloadLocked();
            if (stale != 0) FreeChannelDetached(stale);
        }
        return stale != 0;
    }

    public void ClearPreload(TrackItem? preserveTrack = null)
    {
        int oldNext;
        using (EnterMixer())
        {
            ++_preloadGeneration;
            if (preserveTrack != null && _nextHandle != 0 && SameTrack(_nextTrack, preserveTrack) && _nextIsValid?.Invoke() != false)
                return;
            oldNext = _nextHandle;
            _nextHandle = 0;
            _nextTrack = null;
            _nextDurationSec = 0;
            _nextUrl = null;
            _nextIsValid = null;
            _nextIsLocalFile = false;
            if (oldNext != 0) FreeChannelDetached(oldNext);
        }
    }

    // A large FLAC can still be making progress after the old fixed 12 second timeout.
    // Keep the stall budget, cap the total wait, and never spin on the UI or audio thread.
    internal struct SeekWindow(long started)
    {
        private readonly long _started = started;
        private long _lastProgress = started;
        private long _bytes;

        internal bool Continue(long now, long bytes)
        {
            if (bytes < 0 || now - _started >= 60_000 || now - _lastProgress >= 12_000) return false;
            if (bytes > _bytes)
            {
                _lastProgress = now;
                _bytes = bytes;
            }
            return true;
        }
    }

    private static long DownloadedBytes(int handle) =>
        Math.Max(0, Bass.StreamGetFilePosition(handle, FileStreamPosition.Download));

    private static async Task<bool> WaitForSeekAsync(Func<(bool Success, long Bytes)> attempt, CancellationToken ct)
    {
        var wait = new SeekWindow(Environment.TickCount64);
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(100, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
            if (ct.IsCancellationRequested) return false;
            var (success, bytes) = attempt();
            if (success) return true;
            if (!wait.Continue(Environment.TickCount64, bytes)) break;
        }
        return false;
    }

    public void Seek(TimeSpan position) => _ = SeekWhenBufferedAsync(position);

    internal Task<bool> SeekWhenBufferedAsync(TimeSpan position)
    {
        using (EnterMixer())
        {
            long revision = ++_seekRevision;
            int handle = _currentHandle;
            if (handle == 0 || _disposed) return Task.FromResult(false);
            double target = Math.Max(0, position.TotalSeconds);
            if (_currentDurationSec > 0) target = Math.Min(target, _currentDurationSec);
            long bytes = Bass.ChannelSeconds2Bytes(handle, target);
            if (bytes < 0 || SeekLocked(handle, bytes, target))
            {
                EndSeekHoldLocked();
                return Task.FromResult(bytes >= 0);
            }
            if (_currentIsLocalFile) return Task.FromResult(false);

            // A network decoder keeps downloading while its mixer input is held.
            // Preserve the user's pause/resume intent separately from this temporary hold.
            if (!_waitingForSeek)
            {
                BassMix.ChannelFlags(handle, BassFlags.MixerChanPause, BassFlags.MixerChanPause);
                _waitingForSeek = true;
                _flushPending = true;
            }
            return FinishNetworkSeekAsync(handle, revision, bytes, target);
        }
    }

    private async Task<bool> FinishNetworkSeekAsync(int handle, long revision, long bytes, double target)
    {
        try
        {
            return await WaitForSeekAsync(() =>
            {
                using (EnterMixer())
                {
                    if (_disposed || handle != _currentHandle || revision != _seekRevision) return (false, -1L);
                    if (SeekLocked(handle, bytes, target)) return (true, 0L);
                    return (false, DownloadedBytes(handle));
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            using (EnterMixer())
                if (!_disposed && handle == _currentHandle && revision == _seekRevision) EndSeekHoldLocked();
        }
    }

    private void EndSeekHoldLocked()
    {
        if (!_waitingForSeek) return;
        _waitingForSeek = false;
        if (_currentHandle != 0 && _playWhenReady && _isPlaying)
            BassMix.ChannelFlags(_currentHandle, 0, BassFlags.MixerChanPause);
    }

    private bool SeekLocked(int handle, long bytes, double seconds)
    {
        if (!BassMix.ChannelSetPosition(handle, bytes, PositionFlags.Bytes)) return false;
        _effects?.Reset();
        if (!_playWhenReady || !_isPlaying) _pausedPosition = TimeSpan.FromSeconds(seconds);
        if (_mixer != 0) _flushPending = true;
        return true;
    }

    internal string DecodedFormat
    {
        get
        {
            using (EnterMixer())
            {
                if (_currentHandle == 0 || _disposed) return "";
                var info = Bass.ChannelGetInfo(_currentHandle);
                if (info.Frequency <= 0) return "";
                var depth = info.OriginalResolution;
                return $"{info.Frequency / 1000d:0.###} kHz" + (depth is > 0 and <= 64 ? $" / {depth} bit" : "") +
                    (info.Channels > OutputChannels ? $" / {info.Channels} 声道" : "");
            }
        }
    }

    private void DetachAndFree(int handle)
    {
        // Transfer ownership from BASSmix before detaching. Never free a stale
        // numeric handle if the mixer has already removed the source.
        if ((int)BassMix.ChannelFlags(handle, 0, BassFlags.AutoFree) == -1) return;
        if (BassMix.MixerRemoveChannel(handle)) FreeChannelDetached(handle);
        else BassMix.ChannelFlags(handle, BassFlags.AutoFree, BassFlags.AutoFree);
    }

    private void FreeChannelDetached(int handle)
    {
        var work = new NativeWork(this);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { Bass.StreamFree(handle); }
            catch { }
            finally { work.Dispose(); }
        });
    }

    public bool TryGetSpectrum(float[] fft128)
    {
        if (fft128.Length < 128 || !Monitor.TryEnter(_outputGate)) return false;
        try { return !_disposed && _output.ReadSpectrum(fft128); }
        finally { Monitor.Exit(_outputGate); }
    }

    private void RetainNativeCallbacks()
    {
        // Failed shutdown: native code may still execute DSP/sync delegates.
        // Keep their owner alive until process exit instead of unloading BASS.
        System.Runtime.InteropServices.GCHandle.Alloc(this);
        DiagnosticLogger.Warn("BASS", "Output or native work still active; retaining engine until process exit");
    }

    public void Dispose()
    {
        lock (_outputGate)
        {
            if (_disposed) return;
            _disposed = true;
            _isPlaying = false;
            if (_initialized && !_output.Close())
            {
                RetainNativeCallbacks();
                return;
            }
        }
        // No gate held while pending opens unwind or worker frees complete.
        lock (_lock) { } // drain control calls that owned a detached handle
        if (!SpinWait.SpinUntil(() => Volatile.Read(ref _inFlight) == 0, 1500))
        {
            RetainNativeCallbacks();
            return;
        }

        lock (_levelGate)
        lock (_lock)
        {
            _isPlaying = false;
            if (_currentHandle != 0) { try { Bass.StreamFree(_currentHandle); } catch { } _currentHandle = 0; }
            if (_nextHandle != 0) { try { Bass.StreamFree(_nextHandle); } catch { } _nextHandle = 0; }
            if (_mixer != 0) { try { Bass.StreamFree(_mixer); } catch { } _mixer = 0; }
            if (_flacPlugin != 0) { try { Bass.PluginFree(_flacPlugin); } catch { } _flacPlugin = 0; }
            if (_opusPlugin != 0) { try { Bass.PluginFree(_opusPlugin); } catch { } _opusPlugin = 0; }
            if (_alacPlugin != 0) { try { Bass.PluginFree(_alacPlugin); } catch { } _alacPlugin = 0; }
            if (_initialized) { try { Bass.CurrentDevice = 0; Bass.Free(); } catch { } _initialized = false; }
        }
    }
}
