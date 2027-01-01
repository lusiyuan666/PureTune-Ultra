using System.Windows;
using System.Windows.Controls;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly CancellationTokenSource _updateLifetime = new();
    private readonly UpdateFeed _updateFeed = new(UpdateFeed.Client);
    private Task? _checkingUpdates;
    private UpdateOffer? _pendingUpdate;
    private bool _updatesReady;
    private string? _updateExitId;
    private bool _resumeAfterUpdate;

    internal void PrepareUpdateRestart(string[] args)
    {
        if (_settings.UpdateResumeId == null) return;
        _resumeAfterUpdate = _settings.TakeUpdateResume(args);
        AppSettingsService.Save(_settings);
    }

    private void ExitForUpdate(string key)
    {
        if (_isReallyExiting) return;
        _updateExitId = key;
        ExitFromTray();
    }

    private bool _showUpdateResult;

    private void InitializeUpdates()
    {
        if (!UpdateConfig.Channels.Contains(_settings.UpdateChannel)) _settings.UpdateChannel = UpdateConfig.Stable;
        VersionLabel.Text = $"{BuildInfo.Product}  {BuildInfo.DisplayVersion}  ·  构建 {BuildInfo.Version}";
        UpdateChannelPicker.ItemsSource = UpdateConfig.Channels;
        UpdateChannelPicker.SelectedItem = _settings.UpdateChannel;
        AutoUpdateBox.IsChecked = _settings.AutoCheckUpdates;
        ShowChannelSummary();
        _updatesReady = true;
    }

    private void ShowChannelSummary()
    {
        _pendingUpdate = null;
        ViewUpdateButton.Visibility = Visibility.Collapsed;
        CheckUpdateButton.Content = "检查更新";
        UpdateStateLabel.Text = _settings.UpdateChannel == UpdateConfig.Beta
            ? "接收正式版和测试版更新" : "仅接收正式版更新";
        ShowCheckTime();
    }

    private void ShowCheckTime() => UpdateCheckedLabel.Text = "上次检查  " +
        (_settings.LastCheckedChannel == _settings.UpdateChannel && _settings.LastUpdateCheck is { } last
            ? last.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "尚未检查");

    private async void StartUpdateTimer()
    {
        try
        {
            await Task.Delay(UpdateConfig.Delay, _updateLifetime.Token);
            await Task.Run(UpdateSession.CleanupWorkers, _updateLifetime.Token);
            if (_checkingUpdates == null &&
                UpdateConfig.Automatic(_settings, Environment.GetCommandLineArgs(), DateTimeOffset.UtcNow))
                await CheckUpdatesAsync(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { UpdateConfig.Log("启动检查 " + e.GetType().Name); }
    }

    private void AutoUpdate_Click(object sender, RoutedEventArgs e)
    {
        _settings.AutoCheckUpdates = AutoUpdateBox.IsChecked == true;
        AppSettingsService.SaveAsync(_settings);
    }

    private void UpdateChannel_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatesReady || UpdateChannelPicker.SelectedItem is not string channel) return;
        _settings.UpdateChannel = channel;
        ShowChannelSummary();
        AppSettingsService.SaveAsync(_settings);
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        _showUpdateResult = true;
        await CheckUpdatesAsync(true);
    }

    private async Task CheckUpdatesAsync(bool manual)
    {
        if (_checkingUpdates != null) { await _checkingUpdates; return; }
        _showUpdateResult = manual;
        try { await (_checkingUpdates = CheckCoreAsync()); }
        finally { _checkingUpdates = null; }
    }

    private async Task CheckCoreAsync()
    {
        _pendingUpdate = null;
        CheckUpdateButton.Content = "检查中…";
        CheckUpdateButton.IsEnabled = UpdateChannelPicker.IsEnabled = false;
        UpdateBusy.Visibility = Visibility.Visible;
        UpdateOutcome.Visibility = Visibility.Hidden;
        var channel = _settings.UpdateChannel;
        var token = _updateLifetime.Token;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            var result = await Task.Run(() => _updateFeed.CheckAsync(channel, limit.Token), limit.Token);
            token.ThrowIfCancellationRequested();
            bool show = result.Offer != null && (_showUpdateResult || !UpdateConfig.Skipped(result.Offer));
            _pendingUpdate = result.Offer;
            string message = result.Offer != null ? $"发现新版本 v{BuildInfo.ShortVersion(result.Version)}" :
                UpdateFeed.Number(BuildInfo.Version) > UpdateFeed.Number(result.Version)
                    ? $"已是最新 · 本机版本高于公开版 v{BuildInfo.ShortVersion(result.Version)}" : "已是最新版本";
            UpdateConfig.Log(channel + " " + message);
            _lastUpdateDetails = $"{channel} · {_updateFeed.Steps} · {message}";
            UpdateStateLabel.Text = message;
            ViewUpdateButton.Visibility = result.Offer != null ? Visibility.Visible : Visibility.Collapsed;
            CheckUpdateButton.Content = "检查更新";
            UpdateOutcome.Visibility = Visibility.Visible;
            if (show) await OpenUpdateAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            string reason = UpdateFeed.Explain(ex);
            UpdateConfig.Log($"{channel} {ex.GetType().Name} {reason}");
            _lastUpdateDetails = $"{channel} · {_updateFeed.Steps} · {reason}";
            UpdateStateLabel.Text = "检查失败 · " + reason;
            CheckUpdateButton.Content = "重试";
            ViewUpdateButton.Visibility = Visibility.Collapsed;
            UpdateOutcome.Visibility = Visibility.Visible;
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                _settings.LastUpdateCheck = DateTimeOffset.UtcNow;
                _settings.LastCheckedChannel = channel;
                AppSettingsService.SaveAsync(_settings);
                ShowCheckTime();
                CheckUpdateButton.IsEnabled = UpdateChannelPicker.IsEnabled = true;
                UpdateBusy.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async void ViewUpdate_Click(object sender, RoutedEventArgs e) => await OpenUpdateAsync();

    private async Task OpenUpdateAsync()
    {
        if (_pendingUpdate == null || !ViewUpdateButton.IsEnabled) return;
        ViewUpdateButton.IsEnabled = false;
        try { await UpdateSession.OpenAsync(_pendingUpdate, ExitForUpdate, _updateLifetime.Token); }
        catch (Exception ex)
        {
            UpdateStateLabel.Text = "无法打开更新窗口 · " + UpdateFeed.Explain(ex);
            UpdateConfig.Log("窗口 " + ex.GetType().Name + " " + UpdateStateLabel.Text);
        }
        finally { ViewUpdateButton.IsEnabled = true; }
    }
}
