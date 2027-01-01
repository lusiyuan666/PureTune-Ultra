using CloudLitePlayer.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private bool _syncEffects;
    private readonly List<Slider> _bands = [];
    private readonly List<TextBlock> _db = [];
    private string EffectKey => string.IsNullOrEmpty(_player.OutputDeviceId) ? "default" : _player.OutputDeviceId;
    private ListeningProfile CurrentEffects =>
        (_settings.ListeningProfiles ??= new()).GetValueOrDefault(EffectKey)?.Normalized() ?? new();

    private void RestoreEffects()
    {
        _player.ApplyEffects(CurrentEffects);
        if (_preferenceId == "Effects") LoadEffects();
    }

    private void LoadEffects()
    {
        var settings = CurrentEffects;
        _syncEffects = true;
        try
        {
            if (_bands.Count == 0)
            {
                EqPresetChoice.ItemsSource = AudioEqualizerDsp.Presets.Select(p => p.Name).Append("自定义").ToArray();
                for (int i = 0; i < 10; i++)
                {
                    string name = AudioEqualizerDsp.BandLabels[i];
                    var group = new StackPanel();
                    TextBlock Label(string text)
                    {
                        var label = new TextBlock { Text = text, TextAlignment = TextAlignment.Center, FontSize = 12 };
                        label.SetResourceReference(ForegroundProperty, "ThemeTextPrimary");
                        group.Children.Add(label);
                        return label;
                    }
                    _db.Add(Label(""));
                    var slider = new Slider { Minimum = -12, Maximum = 12, Orientation = Orientation.Vertical,
                        Height = 112, Margin = new Thickness(0,5,0,5), SmallChange = .5, LargeChange = 2,
                        TickFrequency = .5, IsSnapToTickEnabled = true, IsMoveToPointEnabled = true,
                        HorizontalAlignment = HorizontalAlignment.Center, ToolTip = name + " Hz · 双击归零" };
                    AutomationProperties.SetName(slider, name + " Hz");
                    slider.ValueChanged += EffectChanged;
                    slider.PreviewMouseDoubleClick += (_, e) => { slider.Value = 0; e.Handled = true; };
                    _bands.Add(slider);
                    group.Children.Add(slider);
                    Label(name);
                    EqControls.Children.Add(group);
                }
            }
            string label = "跟随系统默认";
            if (EffectKey != "default")
            {
                label = "独立播放设备";
                try { label = BassOutput.ListDevices().Find(d => d.Id == EffectKey)?.Name ?? label; }
                catch (Exception ex) { DiagnosticLogger.Warn("Effects",ex.GetType().Name); }
            }
            EffectDevice.Text = "当前输出 · " + label;
            for (int i = 0; i < 10; i++) _bands[i].Value = settings.Bands[i];
            EnableEq.IsChecked = settings.Equalizer;
            SpaceMode.SelectedIndex = (int)settings.Space;
            LevelMatch.IsChecked = settings.Normalize;
            FxDepth.Value = 100 * settings.Depth;
            FxClarity.Value = 100 * settings.Clarity;
            FxOrbit.Value = 100 * settings.Orbit;
            PaintEffectState(settings);
        }
        finally { _syncEffects = false; }
    }

    private void PaintEffectState(ListeningProfile p)
    {
        for (int i = 0; i < 10; i++) _db[i].Text = p.Bands[i].ToString("+0.#;-0.#;0");
        int index = Array.FindIndex(AudioEqualizerDsp.Presets, preset => preset.Bands.SequenceEqual(p.Bands));
        EqPresetChoice.SelectedIndex = index < 0 ? AudioEqualizerDsp.Presets.Length : index;
        SpaceDetails.Visibility = p.Space == SpatialAudioMode.Off ? Visibility.Collapsed : Visibility.Visible;
        FxClarityPanel.Visibility = p.Space == SpatialAudioMode.Wide3D ? Visibility.Visible : Visibility.Collapsed;
        FxOrbitPanel.Visibility = p.Space == SpatialAudioMode.Orbit3D ? Visibility.Visible : Visibility.Collapsed;
        EffectsStatus.Text = p.Space != SpatialAudioMode.Off || p.Normalize || (p.Equalizer && p.Bands.Any(x=>x != 0))
            ? "音效处理中 · 不改变原始音频文件" : "音效已旁路 · 保留原播放音量";
    }

    private void EqPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        int i = EqPresetChoice.SelectedIndex;
        if (_syncEffects || i < 0 || i >= AudioEqualizerDsp.Presets.Length) return;
        UseBands(AudioEqualizerDsp.Presets[i].Bands);
    }

    private void ResetEq(object sender, RoutedEventArgs e) => UseBands(new double[10]);

    private void UseBands(double[] values)
    {
        _syncEffects = true;
        for (int i = 0; i < 10; i++) _bands[i].Value = values[i];
        EnableEq.IsChecked = true;
        _syncEffects = false;
        EffectChanged(this, new RoutedEventArgs());
    }

    private void BypassEffects(object sender, RoutedEventArgs e)
    {
        _syncEffects = true;
        LevelMatch.IsChecked = EnableEq.IsChecked = false;
        SpaceMode.SelectedIndex = 0;
        _syncEffects = false;
        EffectChanged(this, e);
    }

    private void EffectChanged(object sender, RoutedEventArgs e)
    {
        if (_syncEffects || _bands.Count != 10 || _initializingSettings) return;
        _syncEffects = true;
        try
        {
            if (sender is Slider slider && _bands.Contains(slider)) EnableEq.IsChecked = true;
            var p = new ListeningProfile
            {
                Equalizer = EnableEq.IsChecked == true, Normalize = LevelMatch.IsChecked == true,
                Bands = _bands.Select(s => s.Value).ToArray(),
                Space = (SpatialAudioMode)SpaceMode.SelectedIndex,
                Depth = FxDepth.Value / 100, Clarity = FxClarity.Value / 100, Orbit = FxOrbit.Value / 100
            };
            _settings.ListeningProfiles[EffectKey] = p;
            _player.ApplyEffects(p);
            PaintEffectState(p);
            AppSettingsService.SaveAsync(_settings);
        }
        finally { _syncEffects = false; }
    }
}
