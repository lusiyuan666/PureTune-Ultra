using System.Windows;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // The historical QqListenWindow name is shared with older builds. Its only remaining provider is NetEase.
    private QqListenWindow? _qqListenWindow;

    private async void QqAccess_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        bool quality = ReferenceEquals(sender, QqQualityAccess);
        var track = quality ? _player.CurrentTrack : SongMenuTrack.DataContext as TrackItem;
        if (track == null || !CanOfferFreeListen(track) || _isReallyExiting) return;
        try
        {
            if (quality) CloseQualityMenu();
            else AddToPlaylistPopup.IsOpen = false;
            if (!System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift))
            {
                CloseQqListenWindow();
                StartFreeListenCheck(track, manual: true);
                return;
            }
            CancelFreeListenCheck(track.Source);
            if (_qqListenWindow is { } previous)
            {
                if (previous.IsFor(track)) { previous.Activate(); return; }
                CloseQqListenWindow();
            }

            var probe = CreateListenProbe(track);
            var check = new QqListenWindow(probe, track) { Owner = this };
            _qqListenWindow = check;
            try
            {
                // Keep transport controls usable while the user is on their phone.
                if (!await check.ShowCheckAsync() || _isReallyExiting || _isHiddenToTray ||
                    !ReferenceEquals(_qqListenWindow, check)) return;
            }
            finally
            {
                if (ReferenceEquals(_qqListenWindow, check)) _qqListenWindow = null;
            }
            if (!probe.ForTrack(track) || !probe.HasFreshPlayback)
            {
                ShowToast("曲目或授权状态已变化，请重新验证");
                return;
            }
            _isRoamingMode = false;
            // PlayUrlAsync selects this song or appends it. Do not replace the user's queue.
            await PlayTrackAsync(track, verified: probe);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { ShowToast("暂时无法检查原曲，请稍后重试"); }
    }

    private void CloseQqListenWindow()
    {
        var window = _qqListenWindow;
        _qqListenWindow = null;
        if (window?.IsVisible == true) window.Close();
    }

    private async Task<bool> PlayVerifiedOriginalAsync(ListenProbe probe, TrackItem track, CancellationToken ct)
    {
        if (probe.TakePlayback(track) is not { } url)
        {
            ShowToast($"请重新验证这首 {probe.Brand} 原曲");
            return false;
        }
        var key = CapturePlaybackKey(track) with { Quality = AudioQuality.Standard };
        bool Valid() => IsPlaybackCurrent(key) && probe.ForTrack(track);
        var started = await _player.PlayUrlAsync(track, url.AbsoluteUri, isLocalFile: false,
            isValid: Valid, cancellationToken: ct);
        ct.ThrowIfCancellationRequested();
        if (!started || !Valid())
        {
            ShowToast($"未能播放已验证的 {probe.Brand} 原曲，未切换到其他音源");
            return false;
        }
        // Do not report a new listen for a lab check or put the key in the URL cache.
        MarkAudioSource(new PlaybackResolution(key, null, AudioQuality.Standard));
        UpdateQualityBadgeTexts();
        return true;
    }
}
