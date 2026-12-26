using System.Windows;
using System.Windows.Threading;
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
