using System.Windows;
using System.Windows.Threading;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private DispatcherTimer? _hdrSettingsSaveTimer;

    private void InitializeHdrSettings()
    {
        HdrLyricBoostSlider.Value = _settings.HdrLyricBoost;
        HdrCoverBoostSlider.Value = _settings.HdrCoverBoost;
        ChkHdrHighlights.IsChecked = _settings.EnableHdrHighlights;
    }

    private void ShowHdrStatus(string message)
    {
        if (HdrStatusText.Text != message) HdrStatusText.Text = message;
    }

    private void UpdateHdrStatus()
    {
        var display = _hdrDisplay;
        if (_hdrFailed)
            ShowHdrStatus("高亮图层暂不可用，已恢复普通亮度。请关闭后重新开启 HDR 高亮。");
        else if (!display.Enabled)
            ShowHdrStatus(display.Status ?? "正在检测当前显示器的 HDR 状态…");
        else if (HdrHighlights.LyricExtra(display, 100) <= 0)
            ShowHdrStatus("当前屏幕没有足够的高光余量");
        else
        {
            double target = display.PaperWhite + 80 * HdrHighlights.LyricExtra(display, _settings.HdrLyricBoost);
            string lyric = _settings.HdrLyricBoost == 0 ? "歌词高亮已关闭" : $"白色歌词目标峰值约 {target:0} 尼特";
            ShowHdrStatus($"Windows {display.Status}\n{lyric}");
        }
    }

    private void HdrHighlights_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        _settings.EnableHdrHighlights = ChkHdrHighlights.IsChecked == true;
        _hdrSettingsSaveTimer?.Stop();
        AppSettingsService.SaveAsync(_settings);
        RefreshHdrHighlights();
    }

    private void HdrBoost_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializingSettings || !_settings.EnableHdrHighlights) return;
        _settings.HdrLyricBoost = (int)Math.Round(HdrLyricBoostSlider.Value);
        _settings.HdrCoverBoost = (int)Math.Round(HdrCoverBoostSlider.Value);
        UpdateHdrStatus();
        // The overlay already hides both highlights. Its closing event applies
        // the final slider values without querying the display on every step.
        if (!SettingsOverlay.IsVisible) RefreshHdrHighlights();

        if (_hdrSettingsSaveTimer == null)
        {
            _hdrSettingsSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _hdrSettingsSaveTimer.Tick += (_, _) =>
            {
                _hdrSettingsSaveTimer.Stop();
                AppSettingsService.SaveAsync(_settings);
            };
        }
        _hdrSettingsSaveTimer.Stop();
        _hdrSettingsSaveTimer.Start();
    }
}
