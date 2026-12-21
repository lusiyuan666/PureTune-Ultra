using System.Diagnostics;
using System.Windows;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // State transitions and the playback timer all run on the dispatcher. Background
    // workers receive immutable events, never a pointer to the current UI selection.
    private readonly ListeningSession _listening = new();
    private PlaybackResolution? _preloadedRecording;
    private CancellationTokenSource _qqReports = new();
    private CancellationTokenSource _neteaseReports = new();
    private Task _listeningTail = Task.CompletedTask;

    private void ListeningSetting_Click(object sender, RoutedEventArgs e)
    {
        _settings.ReportQqListening = QqListeningBox.IsChecked == true;
        _settings.ReportNeteaseListening = NeteaseListeningBox.IsChecked == true;
        if (!_settings.ReportQqListening) CancelListening(MusicSource.QQ);
        if (!_settings.ReportNeteaseListening) CancelListening(MusicSource.Netease);
        AppSettingsService.SaveAsync(_settings);
    }

    private void CancelListening(MusicSource source)
    {
        if (_listening.IsProvider(source)) _listening.Finish(discard: true);
        ref var pending = ref (source == MusicSource.QQ ? ref _qqReports : ref _neteaseReports);
        var old = pending;
        pending = new();
        old.Cancel();
        old.Dispose();
    }

    private bool ReportsEnabled(MusicSource source) => source switch
    {
        MusicSource.Netease => _settings.ReportNeteaseListening,
        MusicSource.QQ => _settings.ReportQqListening,
        _ => false
    };

    private void PreloadRecording(TrackItem track, PlaybackResolution resolved, bool local)
    {
        var key = resolved.Key;
        if (!IsPlaybackCurrent(key) || string.IsNullOrEmpty(resolved.Url)) return;
        local |= key.OfflineGeneration != null;
        var url = resolved.Url;
        _preloadedRecording = resolved;
        var prepare = !local && PlaybackVisualsSuspended && _settings.AutoBackgroundSaver &&
                      _player.Duration - _player.Position > TimeSpan.FromSeconds(10)
            ? BackgroundAudioBuffer.Prepare(url, _api) : null;
        _player.PreloadNextUrl(track, url, isLocalFile: local, isValid: () => IsPlaybackCurrent(key),
            prepare: prepare);
    }

    private void StartListening(PlaybackCacheKey key)
    {
        // Do not attribute queue playback to an unrelated playlist opened later.
        var playlist = _activeSource == key.Source && _currentSourcePlaylistId > 0 &&
            _player.CurrentTrack is { } song && _allTracksInView.Contains(song) ? _currentSourcePlaylistId : 0;
        var target = ReportsEnabled(key.AudioSource) && key.Listener?.Source == key.AudioSource ? key.Listener : null;
        SubmitListening(_listening.Start(key.Source, key.Id, target, playlist, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    }

    private void ObserveListening(TrackItem track, TimeSpan position)
    {
        _listening.Observe(track.Source, track.Id, position, Stopwatch.GetElapsedTime(0).Ticks);
        // 关闭界面节拍后仍由真实播放时钟保存断点，暂停、缓冲期间不写入。
        if (PlaybackVisualsSuspended && !DesktopLyricsActive)
            UpdatePlaybackCheckpoint(position);
        if (_listening.TakeStart() is { } start) SubmitListening(start);
    }

    private void OnTrackFinished(TrackItem track, int _)
    {
        if (_listening.IsSelected(track.Source, track.Id)) SubmitListening(_listening.Finish());
    }

    private void SubmitListening(ListeningReport? value)
    {
        if (value is not { } report || !ReportsEnabled(report.Target.Source)) return;
        bool qq = report.Target.Source == MusicSource.QQ;
        var token = (qq ? _qqReports : _neteaseReports).Token;
        var previous = _listeningTail;
        _listeningTail = Task.Run(async () =>
        {
            try
            {
                // Preserve start/end ordering. Never retry an ambiguous acknowledgement.
                await previous.ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var sent = qq ? await _qq.ReportListeningAsync(report, timeout.Token).ConfigureAwait(false)
                              : await _api.ReportListeningAsync(report, timeout.Token).ConfigureAwait(false);
                if (!sent && !token.IsCancellationRequested)
                    DiagnosticLogger.Warn("History", $"{report.Target.Source}: listening event not acknowledged");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception e)
            {
                // Never log request URLs, identifiers or session data.
                DiagnosticLogger.Warn("History", $"{report.Target.Source}: {e.GetType().Name}");
            }
        });
    }

    private void FlushListeningOnExit()
    {
        SubmitListening(_listening.Finish());
        try { _listeningTail.Wait(TimeSpan.FromMilliseconds(800)); }
        catch (AggregateException) { }
        _qqReports.Cancel();
        _neteaseReports.Cancel();
        _qqReports.Dispose();
        _neteaseReports.Dispose();
    }
}
