using System.IO;
using System.Windows;
using System.Windows.Input;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private LocalLyricsMatcher? _localMatcher;
    private LocalLyricsMatcher Matcher => _localMatcher ??=
        new(_qq, _api, Path.Combine(AppPaths.DataDirectory, "LocalLyrics"));

    private CancellationTokenSource? _lyricsLookup, _lyricsPicker;
    private TrackItem? _lyricsTarget;
    private string _lyricsSource = "";

    private void SetLyricsTarget(TrackItem? track)
    {
        _lyricsLookup?.Cancel();
        _lyricsPicker?.Cancel();
        LyricsMatchPopup.IsOpen = false;
        _lyricsTarget = track;
        if (_isSettingsOpen) SyncSongPreferences();
        MatchResetButton.Content = track?.IsLocal == true ? "重新自动匹配" : "恢复原版歌词";
        MatchResetButton.ToolTip = track?.IsLocal == true ? "清除手动选择，优先使用同名 LRC 歌词" : "清除本曲手动匹配，恢复当前音源的歌词";
        LyricsMatchBtn.Visibility = _lyricsTarget != null ? Visibility.Visible : Visibility.Collapsed;
        _lyricsSource = "";
        LyricsMatchBtn.ToolTip = "从 QQ 音乐或网易云音乐选择歌词，保留当前音频";
    }

    private async Task ResolveLyricsAsync(TrackItem song, CancellationToken ct, bool reset = false)
    {
        _lyricsLookup?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _lyricsLookup = request;
        var token = request.Token;
        var matcher = Matcher;
        var preferred = _activeSource;
        bool online = !song.IsLocal || reset || _settings.AutoMatchLocalLyrics;
        try
        {
            if (_lyrics.Count == 0 && _isLyricsViewOpen)
                NoLyricsText.Text = online ? "正在匹配歌词…" : "正在读取歌词…";
            var result = await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                if (reset) matcher.Reset(song);
                return await matcher.ResolveAsync(song, preferred, online, token);
            }, token);
            // A local/cache hit can arrive during the same dispatcher turn as
            // the track switch. Let pending visuals present before layout.
            if (_isLyricsViewOpen && _startingTrackCts != null && !token.IsCancellationRequested)
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Loaded);
            if (token.IsCancellationRequested || LyricTimingKey(song) != _lyricTimingTrackKey) return;
            ApplyMatchedLyrics(song, result);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DiagnosticLogger.Error("Lyrics", "Lyrics lookup failed", ex);
            if (!token.IsCancellationRequested && LyricTimingKey(song) == _lyricTimingTrackKey)
            {
                if (_lyrics.Count == 0) ApplyMatchedLyrics(song, LocalLyrics.Empty);
                if (reset) ShowToast("重新匹配失败，请稍后重试");
            }
        }
        finally { if (_lyricsLookup == request) _lyricsLookup = null; }
    }

    private void ApplyMatchedLyrics(TrackItem track, LocalLyrics result)
    {
        _lyricsSource = result.Source;
        LyricsMatchBtn.ToolTip = $"当前歌词：{result.Source}，点击更换版本";
        ApplyTrackLyrics(track, result.Lines);
        if (track.Source == MusicSource.QQ && _chorusCts?.IsCancellationRequested != true &&
            _currentChorusTrack == null && result.Lines.Count is >= 6 and <= 1600)
            _ = EstimateQqChorusAsync(track, result.Lines, _playTrackCts?.Token ?? _updateLifetime.Token);
    }

    private void AutoMatchLocalLyrics_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        _settings.AutoMatchLocalLyrics = ChkAutoMatchLocalLyrics.IsChecked == true;
        AppSettingsService.SaveAsync(_settings);
        if (_lyricsTarget is { IsLocal: true } track)
            _ = ResolveLyricsAsync(track, CancellationToken.None);
    }

    private void LyricsMatch_Click(object sender, RoutedEventArgs e)
    {
        if (_lyricsTarget is not { } song) return;
        CloseLyricsOptions();
        MatchQuery.Text = LocalLyricsMatcher.Query(song);
        SetMatchProvider(song.IsLocal ? _activeSource : _lyrics.Count == 0 ? Other(song.Source) : song.Source);
        MatchStatus.Text = "当前歌词 · " + (_lyricsSource.Length == 0 ? "正在读取" : _lyricsSource);
        MatchResults.ItemsSource = null;
        _idleHideTimer.Stop();
        LyricsMatchPopup.SetCurrentValue(System.Windows.Controls.Primitives.Popup.PlacementTargetProperty,
            sender == PrefMatch ? PrefMatch : LyricsOptionsButton);
        LyricsMatchPopup.IsOpen = true;
        MatchQuery.Focus();
        MatchQuery.SelectAll();
        if (MatchQuery.Text.Length > 0) MatchSearch_Click(sender, e);
    }

    private void SetMatchProvider(MusicSource source)
    {
        MatchProvider.Tag = source;
        MatchProvider.Content = source == MusicSource.QQ ? "QQ 音乐 ⇄" : "网易云 ⇄";
    }

    private void MatchProvider_Click(object sender, RoutedEventArgs e)
    {
        SetMatchProvider((MusicSource)MatchProvider.Tag == MusicSource.QQ ? MusicSource.Netease : MusicSource.QQ);
        MatchSearch_Click(sender, e);
    }

    private void LyricsMatch_Closed(object sender, EventArgs e)
    {
        _lyricsPicker?.Cancel();
        MatchResults.ItemsSource = null;
        if (_isLyricsViewOpen) SyncImmersiveAutoHideTimer();
    }

    private void MatchPopup_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) LyricsMatchPopup.IsOpen = false;
        else if (e.Key == Key.Enter && MatchQuery.IsKeyboardFocusWithin) MatchSearch_Click(sender, e);
        else return;
        e.Handled = true;
    }

    private void MatchQuery_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (LyricsMatchPopup?.IsOpen != true) return;
        _lyricsPicker?.Cancel();
        MatchResults.ItemsSource = null;
        MatchStatus.Text = string.IsNullOrWhiteSpace(MatchQuery.Text) ? "请输入歌名和歌手" : "按回车或点击搜索";
    }

    private async void MatchSearch_Click(object sender, RoutedEventArgs e)
    {
        _lyricsPicker?.Cancel();
        MatchResults.ItemsSource = null;
        string query = MatchQuery.Text.Trim();
        if (query.Length == 0) { MatchStatus.Text = "请输入歌名和歌手"; return; }
        using var request = _lyricsPicker = new CancellationTokenSource();
        MatchStatus.Text = $"正在搜索{PlatformName((MusicSource)MatchProvider.Tag)}…";
        try
        {
            var source = (MusicSource)MatchProvider.Tag;
            var songs = await Matcher.SearchAsync(query, source, request.Token);
            if (request.IsCancellationRequested) return;
            MatchResults.ItemsSource = songs;
            MatchStatus.Text = songs.Count > 0 ? "选择歌词版本，音频和播放进度保持不变" : "未取得结果，请修改关键词或更换音源";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception) { if (!request.IsCancellationRequested) MatchStatus.Text = "搜索失败，请重试"; }
        finally { if (request == _lyricsPicker) _lyricsPicker = null; }
    }

    private async void MatchSelect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: TrackItem online } || _lyricsTarget is not { } song) return;
        _lyricsPicker?.Cancel();
        using var request = _lyricsPicker = new CancellationTokenSource();
        var token = request.Token;
        var matcher = Matcher;
        MatchStatus.Text = "正在获取歌词…";
        try
        {
            var result = await matcher.FetchAsync(online, true, token);
            if (token.IsCancellationRequested || LyricTimingKey(song) != _lyricTimingTrackKey) return;
            if (result.Lines.Count == 0) { MatchStatus.Text = "未取得此版本的歌词，请选择其他版本"; return; }
            _lyricsLookup?.Cancel();
            bool saved = await Task.Run(() => matcher.Save(song, result, token), token);
            if (token.IsCancellationRequested || LyricTimingKey(song) != _lyricTimingTrackKey) return;
            ApplyMatchedLyrics(song, result);
            LyricsMatchPopup.IsOpen = false;
            ShowToast(saved ? "已为本曲记住歌词版本" : "已应用歌词，本次未能保存");
            if (_lyricTimingTrackKey is { } key && SongLyricSteps != 0 &&
                await ConfirmOrderAsync("新歌词的校时", $"本曲沿用 {FormatLyricOffset(SongLyricSteps)} 的校时。要清零本曲校时吗？取消将沿用旧值，全局校时保持不变。", "清零本曲") &&
                key == _lyricTimingTrackKey)
            {
                _settings.SongLyricOffsetSteps.Remove(key);
                ApplyLyricTimingChange();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { if (!token.IsCancellationRequested) MatchStatus.Text = "读取失败，请重试"; }
        finally { if (request == _lyricsPicker) _lyricsPicker = null; }
    }

    private void MatchReset_Click(object sender, RoutedEventArgs e)
    {
        LyricsMatchPopup.IsOpen = false;
        if (_lyricsTarget is { } song) _ = ResolveLyricsAsync(song, CancellationToken.None, reset: true);
    }
}
