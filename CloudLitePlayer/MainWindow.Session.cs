using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using Microsoft.Win32;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly DispatcherTimer _loginMaintenance = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromHours(6) };
    private CancellationTokenSource? _maintenanceLifetime;
    private readonly Dictionary<MusicSource, long> _scheduledChecks = new();

    private void KeepSignedIn_Click(object sender, RoutedEventArgs e)
    {
        _settings.KeepSignedIn = KeepSignedInSwitch.IsChecked == true;
        AppSettingsService.SaveAsync(_settings);
        if (_settings.KeepSignedIn)
        {
            StartLoginMaintenance();
            QueueLoginCheck();
        }
        else StopLoginMaintenance();
    }

    private void StartLoginMaintenance()
    {
        _qq.KeepSignedIn = _api.KeepSignedIn = _settings.KeepSignedIn;
        if (!_settings.KeepSignedIn || _maintenanceLifetime != null || _isReallyExiting) return;
        _maintenanceLifetime = new();
        _loginMaintenance.Tick += OnLoginTimer;
        _loginMaintenance.Start();
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailability;
        SystemEvents.PowerModeChanged += OnPowerChange;
    }

    private void StopLoginMaintenance()
    {
        _qq.KeepSignedIn = _api.KeepSignedIn = false;
        if (_maintenanceLifetime is not { } lifetime) return;
        _maintenanceLifetime = null;
        _loginMaintenance.Stop();
        _loginMaintenance.Tick -= OnLoginTimer;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailability;
        SystemEvents.PowerModeChanged -= OnPowerChange;
        lifetime.Cancel();
        lifetime.Dispose();
        _scheduledChecks.Clear();
    }

    private void OnLoginTimer(object? sender, EventArgs args) => QueueLoginCheck();
    private void OnNetworkAvailability(object? sender, NetworkAvailabilityEventArgs args)
    {
        if (args.IsAvailable && !Dispatcher.HasShutdownStarted) Dispatcher.InvokeAsync(QueueLoginCheck);
    }

    private void OnPowerChange(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode == PowerModes.Resume && !Dispatcher.HasShutdownStarted) Dispatcher.InvokeAsync(QueueLoginCheck);
    }

    private void QueueLoginCheck()
    {
        QueueLoginCheck(MusicSource.QQ, retryOnly: false);
        QueueLoginCheck(MusicSource.Netease, retryOnly: false);
    }

    private void ScheduleProfileRetry() => QueueLoginCheck(MusicSource.Netease, retryOnly: true);

    private async Task LoadQqProfileForDisplayAsync(CancellationToken ct = default)
    {
        if (await _qq.CheckProfileAsync(ct) == QQMusicApiClient.ProfileCheck.TransientFailure &&
            !ct.IsCancellationRequested)
            QueueLoginCheck(MusicSource.QQ, retryOnly: true);
    }

    private void QueueLoginCheck(MusicSource source, bool retryOnly)
    {
        if (_maintenanceLifetime == null || _isReallyExiting) return;
        bool qq = source == MusicSource.QQ;
        if (qq ? !_qq.HasCookie : !_api.HasAccountSession) return;
        long login = qq ? _qq.LoginGeneration : _api.SessionRevision;
        if (_scheduledChecks.TryGetValue(source, out var pending) && pending == login) return;
        _scheduledChecks[source] = login;
        _ = RunLoginCheckAsync(source, login, retryOnly, _maintenanceLifetime.Token);
    }

    private async Task RunLoginCheckAsync(MusicSource source, long login, bool retryOnly, CancellationToken ct)
    {
        try
        {
            // 合并同一账号的唤醒与重连事件。启动时已经失败过一次的只补查两次。
            await Task.Delay(retryOnly ? 5000 : 2000, ct);
            if (_isReallyExiting) return;
            if (retryOnly && source == MusicSource.Netease && !_api.LastProfileRefreshTransientError) return;

            TimeSpan[] delays = retryOnly ? [TimeSpan.FromSeconds(20)] :
                [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)];
            await SessionRetry.RunAsync(() => source == MusicSource.QQ
                ? MaintainQqAsync(login, ct) : MaintainNeteaseAsync(login, ct), ct, delays);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { DiagnosticLogger.Warn("Login", $"Background check: {ex.GetType().Name}"); }
        finally
        {
            if (!ct.IsCancellationRequested && _scheduledChecks.TryGetValue(source, out var active) && active == login)
                _scheduledChecks.Remove(source);
        }
    }

    private async Task<bool> MaintainQqAsync(long generation, CancellationToken ct)
    {
        bool Current() => !_isReallyExiting && !ct.IsCancellationRequested && generation == _qq.LoginGeneration && _qq.HasCookie;
        if (!Current()) return false;
        bool wasMissing = !_qq.HasHomeProfile || _qq.NeedsLogin;
        // 即使本机已有资料，唤醒后也要复核头像和会员状态。续期由资料请求按需执行。
        var result = await _qq.CheckProfileAsync(ct);
        if (!Current()) return false;
        if (result == QQMusicApiClient.ProfileCheck.TransientFailure) return true;
        UpdateSourceVisuals();
        if (SettingsOverlay.Visibility == Visibility.Visible) RefreshSettingsDynamicInfo();
        if (_activeSource != MusicSource.QQ || result != QQMusicApiClient.ProfileCheck.Updated) return false;
        RenderQQUserHeader(true);
        _ = LoadUserAvatarAsync(_qq.AvatarUrl);
        if (wasMissing && _qq.HasHomeProfile && !_qq.NeedsLogin) await LoadQQLibraryAsync(quiet: true);
        return false;
    }

    private async Task<bool> MaintainNeteaseAsync(long revision, CancellationToken ct)
    {
        if (_isReallyExiting || ct.IsCancellationRequested || revision != _api.SessionRevision ||
            !_api.HasAccountSession) return false;
        long previous = _api.CurrentUser.UserId;
        bool restoring = _api.LastProfileRefreshTransientError;
        var user = await _api.RefreshUserProfileAsync(ct);
        if (ct.IsCancellationRequested || _isReallyExiting || !ReferenceEquals(user, _api.CurrentUser)) return false;
        if (_api.LastProfileRefreshTransientError) return true;
        UpdateSourceVisuals();
        if (SettingsOverlay.Visibility == Visibility.Visible) RefreshSettingsDynamicInfo();
        if (_activeSource != MusicSource.Netease) return false;
        if (restoring || previous != user.UserId) await ApplyUserProfileAsync(user);
        else if (user.IsLoggedIn)
        {
            RenderUserHeader(user);
            _ = LoadUserAvatarAsync(user.AvatarUrl);
        }
        return false;
    }
}
