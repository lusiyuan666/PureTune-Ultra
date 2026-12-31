using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private bool _gameHeld;
    private string? _lastGameSummary;
    private DispatcherTimer? _usageTimer;
    private long _usageTime;
    private TimeSpan _usageCpu;
    private bool FastForeground => PerformancePolicy.FastForeground(_settings, _gameHeld);

    private void RefreshTrayState() =>
        _trayIcon?.UpdateTooltip(_deepIdle && PlaybackVisualsSuspended ? "游戏极省 · " + Title : Title);

    private void LoadPerformanceOptions()
    {
        ExtremeCard.IsChecked = _settings.Profile == PowerProfile.Extreme;
        AdaptiveCard.IsChecked = _settings.Profile == PowerProfile.Adaptive;
        BalancedCard.IsChecked = _settings.Profile == PowerProfile.Balanced;
        GameCard.IsChecked = _settings.Profile == PowerProfile.Game;
        DetectGames.IsChecked = _settings.DetectFullscreenGames;
        AutoGame.IsChecked = _settings.SwitchForGames;
        RestoreGame.IsChecked = _settings.RestoreAfterGame;
        PinLyricsBox.IsChecked = _settings.PinDesktopLyrics;
        ShowGameLyricsBox.IsChecked = !_settings.HideLyricsInGames;
        ShowFullLyricsBox.IsChecked = !_settings.HideLyricsInFullscreen;
        ShowUsage.IsChecked = _settings.ShowResourceUsage;
        GameList.ItemsSource = _settings.GamePrograms;
        RefreshProfile();
    }

    // The live glass samples MainViewportLayer. Reuse that layer at native scale
    // while the modal is open. WPF still invalidates changed pixels on a song or
    // theme change. Keep the pill refraction, scrolling controls and drift live.
    private BitmapCache? _preferenceCache;

    private void SyncPreferenceCache()
    {
        if (!_isSettingsOpen || !FastForeground || PlaybackVisualsSuspended ||
            (RenderCapability.Tier >> 16) < 2 || SystemParameters.IsRemoteSession ||
            RenderOptions.ProcessRenderMode == System.Windows.Interop.RenderMode.SoftwareOnly)
        {
            ReleasePreferenceCache();
            return;
        }

        if (_preferenceCache != null && _preferenceCache.EnableClearType == _lowDpiText)
            ReleasePreferenceCache();
        if (_preferenceCache == null)
        {
            _preferenceCache = new BitmapCache { EnableClearType = !_lowDpiText };
            _preferenceCache.Freeze();
        }

        MainViewportLayer.CacheMode ??= _preferenceCache;
        SidebarClipHost.CacheMode ??= _preferenceCache;
        if (_skinDraft != null)
            SkinPreview.CacheMode ??= _preferenceCache;
        else if (SkinPreview.CacheMode == _preferenceCache)
            SkinPreview.CacheMode = null;
    }

    private void ReleasePreferenceCache()
    {
        if (_preferenceCache == null) return;
        if (MainViewportLayer.CacheMode == _preferenceCache) MainViewportLayer.CacheMode = null;
        if (SidebarClipHost.CacheMode == _preferenceCache) SidebarClipHost.CacheMode = null;
        if (SkinPreview.CacheMode == _preferenceCache) SkinPreview.CacheMode = null;
        _preferenceCache = null;
    }

    private void RefreshProfile()
    {
        if (_isSettingsOpen) SyncPreferenceCache();
        bool adaptive = _settings.Profile == PowerProfile.Adaptive;
        AdaptiveOptions.IsEnabled = adaptive;
        AdaptiveOptions.Opacity = adaptive ? 1 : 0.55;
        RestoreGame.IsEnabled = _settings.SwitchForGames;
        LiveMemoryText.Visibility = _settings.ShowResourceUsage ? Visibility.Visible : Visibility.Collapsed;
        string state = PlaybackVisualsSuspended
            ? (_deepIdle ? "游戏节能中" : "后台播放")
            : FastForeground ? "前台高性能" : _gameHeld ? "保留游戏极省" :
                _settings.DeepSaver ? "游戏极省 · 前台" : "均衡 · 前台";
        string detail = adaptive
            ? _gameHeld ? "自动恢复已关。本次运行保留游戏极省，重新点击模式卡片即可解除。"
              : !_settings.SwitchForGames ? "自动切换已关。游戏时沿用普通后台策略。"
              : _settings.DetectFullscreenGames ? "识别全屏和指定游戏。全屏视频也可能触发。"
              : _settings.GamePrograms.Length > 0 ? "仅识别下方指定的前台游戏。" : "全屏识别已关。请添加指定游戏或重新开启识别。"
            : "场景开关仅用于智能自适应。手动模式保持所选策略。";
        string last = _lastGameSummary == null ? "" : "  ·  " + _lastGameSummary;
        ProfileState.Text = $"{state}  ·  动画目标 {EffectiveAnimationFps} Hz  ·  玻璃{_settings.GlassIntensity switch { "High" => "强", "Off" => "关闭", _ => "标准" }}";
        ProfileDetail.Text = detail + last;
    }

    private void ChooseProfile(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings || sender is not RadioButton { Tag: string key } ||
            !Enum.TryParse<PowerProfile>(key, out var mode)) return;
        _gameHeld = false;
        PerformancePolicy.Select(_settings, mode);
        // Never override a deliberately chosen global frame cap.
        if (mode == PowerProfile.Extreme && _settings.TargetFps > 0)
            ShowToast("已保留手动帧率上限。选择垂直同步可跟随显示器刷新率。");
        PerformanceChanged();
    }

    private void PerformanceOption_Click(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        _settings.DetectFullscreenGames = DetectGames.IsChecked == true;
        _settings.SwitchForGames = AutoGame.IsChecked == true;
        _settings.RestoreAfterGame = RestoreGame.IsChecked == true;
        _settings.ShowResourceUsage = ShowUsage.IsChecked == true;
        if (_settings.RestoreAfterGame || !_settings.SwitchForGames) _gameHeld = false;
        PerformanceChanged();
    }

    private void PerformanceChanged()
    {
        // A running storyboard owns a copy of its timeline. Preserve its
        // phase when changing the foreground rate without restarting the app.
        DetachAmbientClock();
        ApplyAmbientFrameRate(_settings.TargetFps);
        RestoreAmbientClock();
        RefreshProfile();
        ShowPresentationStatus();
        SyncUsageMeter();
        AppSettingsService.SaveAsync(_settings);
    }

    private void AddGame_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择游戏主程序", Filter = "游戏程序 (*.exe)|*.exe", Multiselect = true,
            CheckFileExists = true, AddToRecent = false
        };
        if (picker.ShowDialog(this) != true) return;
        var names = PerformancePolicy.CleanNames(_settings.GamePrograms.Concat(picker.SafeFileNames));
        if (names.Length == _settings.GamePrograms.Length)
        {
            ShowToast("请选择尚未添加的 .exe 文件，最多 64 个");
            return;
        }
        SaveGameList(names);
        if (picker.SafeFileNames.Any(n => !names.Contains(n, StringComparer.OrdinalIgnoreCase)))
            ShowToast("部分程序未添加，最多支持 64 个 .exe 文件");
    }

    private void RemoveGame_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name })
            SaveGameList(_settings.GamePrograms.Where(n => !n.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray());
    }

    private void SaveGameList(string[] names)
    {
        _settings.GamePrograms = names;
        GameList.ItemsSource = names;
        RefreshProfile();
        AppSettingsService.SaveAsync(_settings);
    }

    private bool CanSampleUsage => _settings.ShowResourceUsage && _isSettingsOpen && _skinDraft == null &&
        !PlaybackVisualsSuspended && !_isReallyExiting && SettingsScroll.IsVisible;

    private void SyncUsageMeter()
    {
        _usageTimer?.Stop();
        _usageTime = 0;
        if (!CanSampleUsage) return;
        if (_usageTimer == null)
        {
            _usageTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
            _usageTimer.Tick += (_, _) => RefreshLiveMemoryLabel();
        }
        RefreshLiveMemoryLabel();
        _usageTimer.Start();
    }

    private void RefreshLiveMemoryLabel()
    {
        if (!CanSampleUsage) { _usageTimer?.Stop(); return; }
        if (_inSizeMove || _globalSmoothScrolls.ContainsKey(SettingsScroll)) return;
        try
        {
            using var proc = Process.GetCurrentProcess();
            var now = Stopwatch.GetTimestamp();
            var cpu = proc.TotalProcessorTime;
            if (_usageTime != 0 && Stopwatch.GetElapsedTime(_usageTime, now).TotalMilliseconds < 200) return;
            var usage = _usageTime == 0 ? "采样中" :
                $"{Math.Clamp((cpu - _usageCpu).TotalSeconds * 100 / Environment.ProcessorCount / Stopwatch.GetElapsedTime(_usageTime, now).TotalSeconds, 0, 100):F2}%";
            _usageTime = now;
            _usageCpu = cpu;
            LiveMemoryText.Text = $"CPU {usage}   ·   工作集 {proc.WorkingSet64 / 1048576d:F0} MiB   ·   专用提交 {proc.PrivateMemorySize64 / 1048576d:F0} MiB";
        }
        catch (InvalidOperationException) { LiveMemoryText.Text = "当前无法读取资源占用"; }
        catch (System.ComponentModel.Win32Exception) { LiveMemoryText.Text = "当前无法读取资源占用"; }
    }
}
