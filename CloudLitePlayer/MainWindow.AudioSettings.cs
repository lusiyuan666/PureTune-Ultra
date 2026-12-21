using System.Windows;
using System.Windows.Controls;
using System.IO;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private CancellationTokenSource? _qualityChangeCts;
    private int _qualityRevision;

    private sealed record DeviceRow(OutputDevice Device, string Check);
    private int _deviceQuery;
    private bool _switchingDevice;

    private async Task<bool> RefreshOutputDevicesAsync()
    {
        int version = ++_deviceQuery;
        try
        {
            var devices = await Task.Run(BassOutput.ListDevices);
            if (version != _deviceQuery || _isReallyExiting || _switchingDevice) return false;
            string selected = _player.OutputDeviceId;
            var rows = devices.Select(device => new DeviceRow(device,
                device.Id == selected ? "✓" : "")).ToArray();
            if (OutputDevices.ItemsSource is not DeviceRow[] current || !current.SequenceEqual(rows))
                OutputDevices.ItemsSource = rows;
            OutputDeviceLabel.Text = devices.Find(x => x.Id == selected)?.Name ?? "设备已断开";
            OutputDeviceButton.ToolTip = OutputDeviceLabel.Text;
            OutputStatus.Text = _player.OutputDescription;
            return true;
        }
        catch (Exception ex)
        {
            if (version != _deviceQuery) return false;
            DiagnosticLogger.Error("Audio", "Enumerating output devices", ex);
            OutputStatus.Text = "无法读取播放设备，请检查系统声音设置后重试";
            return false;
        }
    }

    private async void OutputDevice_Click(object sender, RoutedEventArgs e)
    {
        if (_switchingDevice || !MenuExclusiveButton.IsEnabled) return;
        bool waiting = !OutputDevices.HasItems;
        if (!waiting) OutputDevicePopup.IsOpen = true;
        if (await RefreshOutputDevicesAsync() && waiting && _isSettingsOpen && OutputDeviceButton.IsVisible &&
            OutputDevices.HasItems) OutputDevicePopup.IsOpen = true;
    }

    private async void SelectOutputDevice_Click(object sender, RoutedEventArgs e)
    {
        OutputDevicePopup.IsOpen = false;
        if (_switchingDevice || !MenuExclusiveButton.IsEnabled ||
            sender is not Button { DataContext: DeviceRow row } || row.Device.Id == _player.OutputDeviceId) return;
        _switchingDevice = true;
        ++_deviceQuery;
        OutputDeviceButton.IsEnabled = false;
        OutputStatus.Text = "正在切换输出设备…";
        string failure = "";
        try
        {
            failure = await Task.Run(() => _player.SetOutputDevice(row.Device.Id, out var error) ? "" : error);
            if (_isReallyExiting) return;
            _settings.OutputDeviceId = _player.OutputDeviceId;
            _settings.ExclusiveOutput = _player.ExclusiveRequested;
            AppSettingsService.SaveAsync(_settings);
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Error("Audio", "Selecting output device", ex);
            failure = "切换设备失败，请检查设备连接";
        }
        finally
        {
            _switchingDevice = false;
            OutputDeviceButton.IsEnabled = true;
        }
        SyncExclusiveButtons();
        await RefreshOutputDevicesAsync();
        if (failure.Length > 0) OutputStatus.Text = failure;
    }

    private void SettingsQuality_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string tag ||
            !Enum.TryParse<MusicSource>(tag, out var source)) return;
        ToggleQualityMenu(button, source);
    }

    private void ShowQualityPreference(MusicSource source, Button button, ContentControl mark, TextBlock label)
    {
        var quality = GetPreferredQuality(source);
        var symbol = QualitySymbol(quality, source);
        if (Equals(mark.Content, symbol)) return;
        mark.Content = symbol;
        var title = quality.ToDisplayName(source);
        label.Text = title.StartsWith(symbol + " ", StringComparison.Ordinal) ? title[(symbol.Length + 1)..] : title;
        System.Windows.Automation.AutomationProperties.SetName(button, $"{PlatformName(source)}首选音质，{title}");
    }

    private void RefreshQualitySettings()
    {
        ShowQualityPreference(MusicSource.Netease, SettingsNeteaseQualityBtn, SettingsNeteaseQualityMark, SettingsNeteaseQualityLabel);
        ShowQualityPreference(MusicSource.QQ, SettingsQQQualityBtn, SettingsQQQualityMark, SettingsQQQualityLabel);
        var track = _player.CurrentTrack;
        if (track == null)
        {
            SettingsQualityStatusText.Text = "两个音源分别保存偏好，重新打开后继续使用。";
            return;
        }
        if (track.IsLocal || track.OfflineOnly)
        {
            SettingsQualityStatusText.Text = track.OfflineOnly
                ? "离线缓存 · 标准音质。首选音质将在下次在线播放时使用。"
                : "本地音乐 · 按原文件音质播放";
            return;
        }
        string source = track.Source == MusicSource.QQ ? "QQ 音乐" : "网易云音乐";
        string actual = CurrentPlaybackQuality(track) is { } quality
            ? (_playingSource == track.Source ? "" : PlatformName(_playingSource) + " · ") + quality.ToDisplayName(_playingSource) : "待音源确认";
        SettingsQualityStatusText.Text = $"{source} · 目标：{GetPreferredQuality(track.Source).ToDisplayName(track.Source)} · 实际：{actual}";
    }

    private bool CanRetryQuality(MusicSource source, AudioQuality quality) =>
        source is MusicSource.QQ or MusicSource.Netease &&
        (quality == AudioQuality.Master || source == MusicSource.QQ && quality is (AudioQuality.Spatial or AudioQuality.QqPremium) ||
         quality == AudioQuality.HiRes && CanOfferHiRes(source)) &&
        HasMembershipForQuality(source, quality) &&
        _player.CurrentTrack is { CloudSongId: 0, OfflineOnly: false } track && track.Source == source && _player.IsCurrentTrackLoaded &&
        _qualityChangeCts == null && _startingTrackCts == null &&
        (_playingSource != source || !quality.IncludesStream(source, CurrentPlaybackQuality(track)));

    private void QualityOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } ||
            !Enum.TryParse<AudioQuality>(tag, out var quality) || !Enum.IsDefined(quality)) return;
        var source = _qualityPopupSource;
        if (source != MusicSource.QQ && quality == AudioQuality.QqPremium) return;
        if (source == MusicSource.QQ && quality == AudioQuality.Higher) quality = AudioQuality.ExHigh;
        if (quality == AudioQuality.HiRes && !CanOfferHiRes(source)) return;
        if (source == MusicSource.QQ && quality is AudioQuality.Sky or AudioQuality.Dolby) return;
        bool changed = GetPreferredQuality(source) != quality;
        CloseQualityMenu();
        if (!changed)
        {
            if (!CanRetryQuality(source, quality)) return;
            ShowToast($"正在重新确认本曲的{quality.ToDisplayName(source)}音源");
        }
        else
        {
            if (source == MusicSource.QQ) _settings.QQQuality = quality;
            else _settings.Quality = quality;
            if (_activeSource == source) _player.Quality = quality;
            AppSettingsService.SaveAsync(_settings);
        }

        if (_player.CurrentTrack is { OfflineOnly: true } offline && offline.Source == source)
        {
            RefreshQualitySettings();
            ShowToast($"已保存「{quality.ToDisplayName(source)}」，将在下次在线播放时使用");
            return;
        }
        bool affectsCurrentTrack = _player.CurrentTrack?.Source == source;
        if (affectsCurrentTrack)
        {
            ++_qualityRevision;
            _qualityChangeCts?.Cancel();
        }
        _playbackRevisions.Advance(source);
        InvalidatePlaybackArtifacts(source);
        // 首次起播仍由 PlayTrackAsync 独占提交；它会发现新偏好并重新取链。
        bool starting = IsPreparingTrack;
        if (!starting && _player.CurrentTrack?.Source == source)
        {
            _ = ApplyQualityToCurrentTrackAsync(quality, source, retry: !changed);
            return;
        }
        UpdateQualityBadgeTexts();
        if (starting) return;
        if (_player.PeekNextTrack()?.Source == source) PrefetchAfterQualityChange();
        ShowToast($"已保存{(source == MusicSource.QQ ? "QQ 音乐" : "网易云音乐")}目标音质：{quality.ToDisplayName(source)}");
    }

    private void PrefetchAfterQualityChange()
    {
        // A one-track queue or a single loop points back at this same recording. Use the normal
        // end-of-track prefetch so we don't open two large streams while changing quality.
        if (_player.PeekNextTrack() is not { } next || AudioPlayerService.SameSong(_player.CurrentTrack, next)) return;
        _ = _player.NetworkStreamingUnsupported ? PrefetchNextTrackAudioAsync() : PrefetchNextTrackUrlAsync();
    }

    private async Task ApplyQualityToCurrentTrackAsync(AudioQuality quality, MusicSource source, bool retry = false)
    {
        if (_player.CurrentTrack is not TrackItem track || track.Source != source) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_playTrackCts?.Token ?? CancellationToken.None);
        _qualityChangeCts = cts;
        var ct = cts.Token;
        int revision = _qualityRevision;
        bool IsCurrentRequest() => !ct.IsCancellationRequested && revision == _qualityRevision &&
            ReferenceEquals(_player.CurrentTrack, track) && GetPreferredQuality(source) == quality;
        string target = quality.ToDisplayName(source);
        try
        {
            // The old stream stays active until the replacement opens. Publish the new
            // preference only after registering this request, never as a failed fallback.
            UpdateQualityBadgeTexts();
            bool local = _player.NetworkStreamingUnsupported;
            bool openFailed = false;
            var resolved = await PlaybackPreparation.PrepareAsync(() =>
                {
                    if (!IsCurrentRequest()) throw new OperationCanceledException(ct);
                    return CapturePlaybackKey(track);
                },
                (key, token) =>
                {
                    openFailed = false;
                    return ResolvePlayUrlAsync(track, key, token, forceRefresh: retry);
                },
                async (value, token) =>
                {
                    // If the preferred tier is still unavailable, keep the current decoder and its buffered audio.
                    if (retry && _player.IsCurrentTrackLoaded && IsCurrentRequest() && IsPlaybackCurrent(value.Key) &&
                        (!quality.IncludesStream(source, value.ActualQuality) || value.Key.AudioSource != source ||
                         (_playingSource == source && value.ActualQuality == CurrentPlaybackQuality(track))))
                    {
                        var reason = value.QualityNote ?? $"暂未取得{target}音源";
                        _qualityFallback = (quality, reason);
                        return value with { Url = null, Error = reason + "，继续使用当前音源" };
                    }
                    if (local) value = await PrepareBufferedPlaybackAsync(track, value, token);
                    token.ThrowIfCancellationRequested();
                    if (!IsCurrentRequest()) throw new OperationCanceledException(token);
                    if (!IsPlaybackCurrent(value.Key)) return value;
                    if (string.IsNullOrEmpty(value.Url) || (local && !File.Exists(value.Url)))
                        return value with { Url = null, Error = $"音质缓冲失败，已保存目标「{target}」，继续当前播放" };
                    // 每次提交读取进度；同一请求的原生重试保留最新播放/暂停意图。
                    bool started = await _player.SwitchQualityKeepingPositionAsync(track, value.Url,
                        _player.Position, _player.PlayWhenReady, local,
                        isValid: () => IsPlaybackCurrent(value.Key), cancellationToken: token);
                    token.ThrowIfCancellationRequested();
                    if (!started && IsPlaybackCurrent(value.Key) && !local)
                    {
                        value = await PrepareBufferedPlaybackAsync(track, value, token);
                        token.ThrowIfCancellationRequested();
                        if (!IsCurrentRequest()) throw new OperationCanceledException(token);
                        if (!IsPlaybackCurrent(value.Key)) return value;
                        if (string.IsNullOrEmpty(value.Url) || !File.Exists(value.Url))
                            return value with { Url = null, Error = $"音质缓冲失败，已保存目标「{target}」，继续当前播放" };
                        started = await _player.SwitchQualityKeepingPositionAsync(track, value.Url,
                            _player.Position, _player.PlayWhenReady, isLocalFile: true,
                            isValid: () => IsPlaybackCurrent(value.Key), cancellationToken: token);
                        token.ThrowIfCancellationRequested();
                        if (started) _bufferedAudio[value.Key] = new(value.Url, value.ActualQuality, value.QualityNote);
                    }
                    openFailed = !started;
                    return started ? value : value with { Url = null };
                }, IsPlaybackCurrent, ct);
            if (!IsCurrentRequest()) return;
            if (string.IsNullOrEmpty(resolved.Url))
            {
                if (!openFailed)
                    ShowToast(resolved.Error ?? $"《{track.Name}》暂无可播音质，已保存目标「{target}」，继续当前播放");
                return;
            }
            var actual = resolved.ActualQuality;
            if (local) _bufferedAudio[resolved.Key] = new(resolved.Url, actual, resolved.QualityNote);
            MarkAudioSource(resolved);
            string result = actual is { } granted ? granted.ToDisplayName(_playingSource) : "音源未报告";
            if (_playingSource != source) result = PlatformName(_playingSource) + " · " + result;
            ShowToast(_playingSource == source && actual != null && !quality.IncludesStream(source, actual)
                ? $"首选「{target}」，本次实际播放「{result}」"
                : $"音质已应用 · 目标：{target} · 实际：{result}");
            PrefetchAfterQualityChange();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (IsCurrentRequest()) ShowToast($"切换音质失败：{ex.Message}；目标「{target}」已保存，继续当前播放");
        }
        finally
        {
            if (ReferenceEquals(_qualityChangeCts, cts))
            {
                _qualityChangeCts = null;
                if (!_isReallyExiting) UpdateQualityBadgeTexts();
            }
        }
    }
}
