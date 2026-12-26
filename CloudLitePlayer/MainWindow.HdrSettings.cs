using System.Windows;
using System.Windows.Controls;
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
        HdrGlassBoostSlider.Value = _settings.HdrGlassBoost;
        foreach (RadioButton option in HdrLyricPeaks.Children)
            option.IsChecked = int.TryParse(option.Tag as string, out int nits) && nits == _settings.HdrLyricPeakNits;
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
            ShowHdrStatus($"Windows {display.Status}\n可用高光余量不足 20 尼特，已保持普通亮度。");
        else
        {
            // Use the same scRGB headroom as the renderer (1.0 = 80 nits).
            double PeakAt(int percent) => display.PaperWhite + 80 * HdrHighlights.LyricExtra(display, percent, _settings.HdrLyricPeakNits);
            int strength = _settings.HdrLyricBoost;
            string lyric = strength == 0 ? "歌词高亮已关闭" : $"白色歌词信号约 {PeakAt(strength):0} 尼特";
            if (strength is > 0 and < 100) lyric += $"（满格 {PeakAt(100):0} 尼特）";
            if (strength > 0 && PeakAt(strength) > display.Peak)
                lyric += " · 实际亮度由屏幕映射";
            else if (strength > 0 && PeakAt(100) <= display.PaperWhite)
                lyric = "所选档位没有足够的高光余量，歌词保持普通亮度";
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

    private void HdrPeak_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings || sender is not RadioButton { Tag: string value } ||
            !int.TryParse(value, out int peak) || _settings.HdrLyricPeakNits == peak) return;
        _settings.HdrLyricPeakNits = peak;
        ApplyHdrStrength();
    }

    private void HdrBoost_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializingSettings || !_settings.EnableHdrHighlights) return;
        _settings.HdrLyricBoost = (int)Math.Round(HdrLyricBoostSlider.Value);
        _settings.HdrCoverBoost = (int)Math.Round(HdrCoverBoostSlider.Value);
        _settings.HdrGlassBoost = (int)Math.Round(HdrGlassBoostSlider.Value);
        ApplyHdrStrength();
    }

    private void ApplyHdrStrength()
    {
        UpdateHdrStatus();
        // Apply the final values when the overlay closes, without querying
        // the display on every slider step.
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
