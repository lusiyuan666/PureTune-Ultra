using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private string? _lyricTimingTrackKey;
    private TimeSpan _lyricOffset;
    private TimeSpan LyricPlaybackPosition => _pendingResumeTrack != null
        ? TimeSpan.FromSeconds(_pendingResumeSeconds) : _player.ReadProgressPosition();

    private static string? LyricTimingKey(TrackItem track)
    {
        if (track.Source == MusicSource.QQ && !string.IsNullOrWhiteSpace(track.ExternalId))
            return $"QQ:mid:{track.ExternalId}";
        if (track.CloudSongId > 0) return $"cloud:{track.CloudOwnerId}:{track.CloudSongId}";
        return track.Id == 0 ? null : FormattableString.Invariant($"{track.Source}:id:{track.Id}");
    }

    private void LyricTimingButton_Click(object sender, RoutedEventArgs e)
    {
        SyncLyricTimingControls();
        LyricTimingPopup.IsOpen = true;
        _idleHideTimer.Stop();
    }

    private void LyricTimingPopup_Closed(object sender, EventArgs e)
    {
        if (_isLyricsViewOpen) SyncImmersiveAutoHideTimer();
    }

    private void TimingMenu_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        SweepPopup.IsOpen = false;
        LyricTimingPopup.IsOpen = false;
        e.Handled = true;
    }

    // Saved offsets describe cue timestamps. The arrow controls describe the
    // lyric playhead, the inverse convention. Preserve existing song settings.
    private static string FormatLyricOffset(long steps) =>
        (-steps / 10d).ToString("+0.0;-0.0;0.0", CultureInfo.InvariantCulture) + " 秒";

    private int SongLyricSteps => _lyricTimingTrackKey is { } key
        ? _settings.SongLyricOffsetSteps.GetValueOrDefault(key) : 0;

    private void SyncLyricTimingControls()
    {
        int song = SongLyricSteps;
        int global = _settings.GlobalLyricOffsetSteps;
        long total = (long)global + song;
        _lyricOffset = TimeSpan.FromMilliseconds(total * 100L);
        GlobalLyricTimingValue.Content = PopupGlobalLyricTimingValue.Content = FormatLyricOffset(global);
        LyricTimingTotal.Text = $"合计 {FormatLyricOffset(total)}";
        LyricTimingButton.ToolTip = $"歌词校时 · {LyricTimingTotal.Text}";
        SongLyricTimingControls.IsEnabled = _lyricTimingTrackKey != null;
        SongLyricTimingValue.Content = FormatLyricOffset(song);
        SongLyricTimingValue.ToolTip = $"全局 {FormatLyricOffset(global)}，合计 {FormatLyricOffset(total)}。点击重置本曲。";
    }

    private static int AdjustLyricSteps(int steps, object sender) => ((Button)sender).Tag switch
    {
        "-1" => steps == int.MaxValue ? steps : steps + 1,
        "1" => steps == int.MinValue ? steps : steps - 1,
        _ => 0
    };

    private void SongLyricTiming_Click(object sender, RoutedEventArgs e)
    {
        if (_lyricTimingTrackKey is not { } key) return;
        int steps = AdjustLyricSteps(SongLyricSteps, sender);
        if (steps == 0) _settings.SongLyricOffsetSteps.Remove(key);
        else _settings.SongLyricOffsetSteps[key] = steps;
        ApplyLyricTimingChange();
        SyncImmersiveAutoHideTimer();
    }

    private void GlobalLyricTiming_Click(object sender, RoutedEventArgs e)
    {
        _settings.GlobalLyricOffsetSteps = AdjustLyricSteps(_settings.GlobalLyricOffsetSteps, sender);
        ApplyLyricTimingChange();
    }

    private void ApplyLyricTimingChange()
    {
        SyncLyricTimingControls();
        CancelLyricCue();
        var position = LyricPlaybackPosition;
        if (_isLyricsViewOpen) UpdateActiveLyric(position);
        UpdateDesktopLyricPosition(position, discontinuity: true);
        AppSettingsService.SaveAsync(_settings);
    }

    // Positive offsets delay the entire lyric sheet on the audio timeline.
    private TimeSpan LyricAudioTime(LyricLine line) => line.Time + _lyricOffset;

    // Keep the rolling lead-in when there is space between lines, but never
    // take focus away from the final word while its highlight is still moving.
    private TimeSpan LyricCueTime(int index, List<LyricLine>? lines = null)
    {
        lines ??= _lyrics;
        var start = LyricAudioTime(lines[index]);
        if (index == 0 || lines[index - 1].Words is not { Count: > 0 } words)
            return start - LyricCueLead;
        var last = words[^1];
        var end = TimeSpan.FromMilliseconds((long)last.StartMs + last.DurationMs) + _lyricOffset;
        if (end >= start) return start;
        return end > start - LyricCueLead ? end : start - LyricCueLead;
    }

    private int FindActiveLyric(TimeSpan audioPosition, List<LyricLine>? lines = null)
    {
        lines ??= _lyrics;
        int lo = 0, hi = lines.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (LyricCueTime(mid, lines) <= audioPosition) lo = mid + 1;
            else hi = mid;
        }
        return lo - 1;
    }

    // PositionUpdated normally arrives every 50 ms. If the dispatcher is busy,
    // verify the mixer before the 85 ms word interpolation limit, or at the
    // next cue, whichever comes first. Never advance a line on wall time alone.
    private static readonly TimeSpan LyricResyncInterval = TimeSpan.FromMilliseconds(64);
    private readonly DispatcherTimer _lyricWakeTimer = new(DispatcherPriority.Input);
    private bool _checkingLyricFrames;
    private long _lyricCheckAt;
    private double _lyricTrackDurationMs;

    private bool CanFollowLyrics => _isLyricsViewOpen && _lyricsBound && !_isCoverFocusMode &&
        !PlaybackVisualsSuspended && _pendingResumeTrack == null && _player.IsPlaying &&
        WindowState != WindowState.Minimized && _lyrics.Count > 0;

    private void ScheduleLyricCheck(TimeSpan position, int index)
    {
        bool timed = index >= 0 && _lyrics[index].Words.Count > 0;
        int next = index + 1;
        if (!CanFollowLyrics || (!timed && next >= _lyrics.Count))
        {
            CancelLyricCue();
            return;
        }

        var until = next < _lyrics.Count ? LyricCueTime(next) - position : TimeSpan.MaxValue;
        long now = Stopwatch.GetTimestamp();
        // For plain lyrics and long intros sleep until close to the cue, even
        // if all ordinary progress events are delayed. Re-arm on seek/drift.
        if (!timed && until > TimeSpan.FromMilliseconds(100))
        {
            var wakeIn = until - LyricResyncInterval;
            if (wakeIn > TimeSpan.FromMinutes(1)) wakeIn = TimeSpan.FromMinutes(1);
            var deadline = now + (long)(wakeIn.TotalSeconds * Stopwatch.Frequency);
            if (_lyricWakeTimer.IsEnabled && Math.Abs(deadline - _lyricCheckAt) < Stopwatch.Frequency / 32)
                return;
            CancelLyricCue();
            _lyricCheckAt = deadline;
            _lyricWakeTimer.Interval = wakeIn;
            _lyricWakeTimer.Start();
            return;
        }

        _lyricWakeTimer.Stop();
        var delay = until < LyricResyncInterval ? until : LyricResyncInterval;
        _lyricCheckAt = now + (long)(delay.TotalSeconds * Stopwatch.Frequency);
        if (_checkingLyricFrames) return;
        _checkingLyricFrames = true;
        CompositionTarget.Rendering += CheckLyricCue;
    }

    private void CheckLyricCue(object? sender, EventArgs e)
    {
        if (sender == _lyricWakeTimer) _lyricWakeTimer.Stop();
        else if (!_checkingLyricFrames) return;
        else if (Stopwatch.GetTimestamp() < _lyricCheckAt)
        {
            // Sync the seek bar to the same sub-frame clock, even during an
            // instrumental break. This avoids a cold start on the next cue.
            if (!_isDraggingSlider && _lyricTrackDurationMs > 0)
                BigProgressFill.SetRatio((_wordClock.Position + _lyricOffset.TotalMilliseconds) / _lyricTrackDurationMs);
            return;
        }
        if (!CanFollowLyrics)
        {
            CancelLyricCue();
            return;
        }
        // A late frame is still useful. FindActiveLyric resolves the current
        // cue directly, including a seek across several intervening lines.
        UpdateActiveLyric(_player.ReadProgressPosition());
    }

    private void CancelLyricCue()
    {
        _lyricWakeTimer.Stop();
        if (!_checkingLyricFrames) return;
        CompositionTarget.Rendering -= CheckLyricCue;
        _checkingLyricFrames = false;
    }
}
