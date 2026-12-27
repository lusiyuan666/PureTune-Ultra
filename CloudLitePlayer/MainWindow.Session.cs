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
    private bool _recheckScheduled, _profileRetryScheduled, _checkingLogin;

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
        _recheckScheduled = _profileRetryScheduled = _checkingLogin = false;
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
        if (_maintenanceLifetime == null || _recheckScheduled || _checkingLogin || _isReallyExiting) return;
        _recheckScheduled = true;
        _ = RunLoginCheckAsync(_maintenanceLifetime.Token, retryOnly: false);
    }

    private void ScheduleProfileRetry()
    {
        if (_maintenanceLifetime == null || _profileRetryScheduled || _isReallyExiting) return;
        _profileRetryScheduled = true;
        _ = RunLoginCheckAsync(_maintenanceLifetime.Token, retryOnly: true);
    }

    private async Task RunLoginCheckAsync(CancellationToken token, bool retryOnly)
    {
        long qq = _qq.LoginGeneration, ne = _api.SessionRevision;
        try
        {
            // Coalesce the resume and network events; retry transient failures only once.
            await Task.Delay(retryOnly ? 5000 : 2000, token);
            if (_isReallyExiting || _checkingLogin ||
                retryOnly && (!_api.LastProfileRefreshTransientError || ne != _api.SessionRevision)) return;
            _checkingLogin = true;
            try
            {
                await Task.WhenAll(retryOnly ? Task.CompletedTask : MaintainQqAsync(qq, token),
                    MaintainNeteaseAsync(ne, token));
                if (token.IsCancellationRequested || _isReallyExiting) return;
                UpdateSourceVisuals();
                if (SettingsOverlay.Visibility == Visibility.Visible) RefreshSettingsDynamicInfo();
            }
            finally { if (!token.IsCancellationRequested) _checkingLogin = false; }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { DiagnosticLogger.Warn("Login", $"Background check: {ex.GetType().Name}"); }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                if (retryOnly) _profileRetryScheduled = false;
                else _recheckScheduled = false;
            }
        }
    }

    private async Task MaintainQqAsync(long generation, CancellationToken ct)
    {
        bool Current() => !_isReallyExiting && !ct.IsCancellationRequested && generation == _qq.LoginGeneration && _qq.HasCookie;
        if (!Current()) return;
        bool wasMissing = !_qq.HasHomeProfile || _qq.NeedsLogin;
        bool renewed = await _qq.TryRefreshSessionAsync(_qq.NeedsLogin, ct);
        if (!Current()) return;
        // A partial homepage can have a nickname but no membership information.
        // Retry it on the next scheduled check without reloading the library.
        if (renewed || wasMissing || !_qq.MembershipKnown) await _qq.LoadProfileAsync(ct);
        if (!Current() || _activeSource != MusicSource.QQ) return;
        RenderQQUserHeader(true);
        if (wasMissing && _qq.HasHomeProfile && !_qq.NeedsLogin) await LoadQQLibraryAsync(quiet: true);
    }

    private async Task MaintainNeteaseAsync(long revision, CancellationToken ct)
    {
        if (revision != _api.SessionRevision || !_api.HasAccountSession) return;
        long previous = _api.CurrentUser.UserId;
        bool restoring = _api.LastProfileRefreshTransientError;
        var user = await _api.RefreshUserProfileAsync(ct);
        if (ct.IsCancellationRequested || _isReallyExiting || !ReferenceEquals(user, _api.CurrentUser) ||
            _api.LastProfileRefreshTransientError || _activeSource != MusicSource.Netease) return;
        if (restoring || previous != user.UserId) await ApplyUserProfileAsync(user);
        else if (user.IsLoggedIn) RenderUserHeader(user);
    }
}
