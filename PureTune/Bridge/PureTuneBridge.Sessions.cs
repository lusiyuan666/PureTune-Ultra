using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using Microsoft.Win32;
using System.Net.NetworkInformation;
using System.Windows.Threading;

namespace CloudLitePlayer.Bridge;

public sealed partial class PureTuneBridge
{
    private readonly DispatcherTimer _loginTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMinutes(30) };
    private SessionCheckQueue? _loginQueue;
    private long _qqLoadId, _neLoadId, _collectionLoadId;

    private void ConfigureSessionChecks()
    {
        _loginTimer.Stop();
        _loginTimer.Tick -= LoginTimerTick;
        NetworkChange.NetworkAvailabilityChanged -= LoginNetworkChanged;
        SystemEvents.PowerModeChanged -= LoginPowerChanged;
        _loginQueue?.Dispose();
        _loginQueue = null;
        if (_disposed || !_settings.RecheckLogin) return;
        _loginQueue = new(CheckLoginsAsync, TimeSpan.FromSeconds(2));
        _loginTimer.Tick += LoginTimerTick;
        NetworkChange.NetworkAvailabilityChanged += LoginNetworkChanged;
        SystemEvents.PowerModeChanged += LoginPowerChanged;
        _loginTimer.Start();
        RequestLoginCheck();
    }

    private void LoginTimerTick(object? sender, EventArgs e) => RequestLoginCheck();
    private void LoginNetworkChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable) RequestLoginCheck();
    }
    private void LoginPowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) RequestLoginCheck();
    }
    private void RequestLoginCheck()
    {
        if (!_dispatcher.HasShutdownStarted)
            _dispatcher.BeginInvoke(new Action(() => { _ = _loginQueue?.RequestAsync(); }));
    }

    private async Task CheckLoginsAsync(CancellationToken ct)
    {
        var qq = _qq.LoginGeneration;
        var ne = _netease.SessionRevision;
        TimeSpan[] delays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)];
        try
        {
            await Task.WhenAll(
                SessionCheckQueue.RetryTransientAsync(async () =>
                {
                    if (!_qq.IsCurrentLogin(qq)) return false;
                    return await ReloadQqAsync(true, ct);
                }, ct, delays),
                SessionCheckQueue.RetryTransientAsync(async () =>
                {
                    if (_netease.SessionRevision != ne || !_netease.HasSavedLoginTicket) return false;
                    return await ReloadNeteaseAsync(true, ct);
                }, ct, delays));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { DiagnosticLogger.Warn("Session", ex.GetType().Name); }
    }

    // Only a transient failure may consume a retry. Old results never update the current library.
    private async Task<bool> ReloadQqAsync(bool background = false, CancellationToken ct = default)
    {
        var generation = _qq.LoginGeneration;
        long id = ++_qqLoadId;
        bool Current() => !_disposed && !ct.IsCancellationRequested && id == _qqLoadId && _qq.IsCurrentLogin(generation);
        if (!Current()) return false;
        try
        {
            var result = background ? await _qq.CheckSavedProfileStatusAsync(ct)
                : await _qq.LoadProfileAsync(ct) ? QQMusicApiClient.ProfileCheck.Updated : QQMusicApiClient.ProfileCheck.TransientFailure;
            if (!Current() || result == QQMusicApiClient.ProfileCheck.Skipped) return false;
            if (result != QQMusicApiClient.ProfileCheck.Updated) return true;
            _qqProfileReady = true;
            if (!background || _qqPlaylists.Count == 0)
            {
                var lists = await _qq.GetUserPlaylistsAsync(ct);
                if (!Current()) return false;
                _qqPlaylists = lists;
            }
            PushLibraryUpdated();
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            DiagnosticLogger.Warn("Session.QQ", ex.GetType().Name);
            return Current();
        }
    }

    private async Task<bool> ReloadNeteaseAsync(bool background = false, CancellationToken ct = default)
    {
        var revision = _netease.SessionRevision;
        long id = ++_neLoadId;
        bool Current() => !_disposed && !ct.IsCancellationRequested && id == _neLoadId && revision == _netease.SessionRevision;
        if (!Current() || !_netease.HasSavedLoginTicket) return false;
        try
        {
            var profile = await _netease.RefreshUserProfileAsync(ct);
            if (!Current()) return false;
            if (_netease.LastProfileRefreshTransientError) return true;
            if (!profile.IsLoggedIn)
            {
                if (_neteaseProfile.IsLoggedIn) ResetLibrary(MusicSource.Netease);
                return false;
            }
            if (!background || profile.UserId != _neteaseProfile.UserId || _neteasePlaylists.Count == 0)
            {
                var lists = _netease.GetUserPlaylistsAsync(profile.UserId, ct);
                var likes = _netease.GetLikedSongIdsAsync(profile.UserId, ct);
                await Task.WhenAll(lists, likes);
                if (!Current()) return false;
                _neteasePlaylists = lists.Result;
                _neteaseLikedIds = likes.Result;
            }
            _neteaseProfile = profile;
            PushLibraryUpdated();
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            DiagnosticLogger.Warn("Session.Netease", ex.GetType().Name);
            return Current();
        }
    }

    private void ResetLibrary(MusicSource source)
    {
        if (source == MusicSource.QQ) ++_trialQqRevision;
        ClearTrial(source);
        if (source == MusicSource.QQ)
        {
            ++_qqLoadId;
            _qqProfileReady = false;
            _qqPlaylists = [];
        }
        else
        {
            ++_neLoadId;
            _neteaseProfile = new UserProfile();
            _neteasePlaylists = [];
            _neteaseLikedIds = [];
        }
        if (_activeSource == source) { ++_collectionLoadId; _collectedAlbums = []; }
        _dailyTrackCache.TryRemove(source, out _);
        var prefix = source == MusicSource.QQ ? "qq_" : "ne_";
        foreach (var key in _playlistTrackCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList()) _playlistTrackCache.Remove(key);
        foreach (var key in _albumCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList()) _albumCache.Remove(key);
        foreach (var key in _artistCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList()) _artistCache.Remove(key);
        PushLibraryUpdated();
    }
}
