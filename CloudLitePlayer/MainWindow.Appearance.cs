using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CloudLitePlayer.Services;
using Microsoft.Win32;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private bool _syncLook = true;
    private readonly DispatcherTimer _lookDelay = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private (AppearanceProfile Profile, string Image) _lookBefore;
    private bool _lookDirty;
    private const string NoPicture = "未选择图片";
    private const int MaxLooks = 64;

    private void InitializeAppearance()
    {
        _systemLight = ReadSystemLight();
        InitializeSkinChoices();
        if (_settings.Appearance?.Valid() != true)
            _settings.Appearance = AppearanceProfile.Migrate(_settings.ThemePreset, _settings.GlassIntensity, _settings.LyricsBackgroundStyle);
        _settings.AppearanceLibrary = (_settings.AppearanceLibrary ?? []).Where(x => x?.Valid() == true)
            .DistinctBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Take(MaxLooks).ToList();
        _settings.WallpaperPath ??= "";
        _settings.Appearance = _settings.Appearance.Independent(_systemLight);
        _settings.LocalWallpapers ??= [];
        _lookDelay.Tick += (_, _) => FlushAppearance();
        SystemEvents.UserPreferenceChanged += SystemAppearanceChanged;
        Closed += (_, _) =>
        {
            SystemEvents.UserPreferenceChanged -= SystemAppearanceChanged;
            _lookDelay.Stop();
            _audioHintTimer?.Stop();
            if (_lookDirty && _skinDraft == null) AppSettingsService.SaveAsync(_settings);
        };
        UpdateLegacyOptions();
        ApplyPaletteToVisuals(_lastCoverPalette);
        BeginAppearanceSession();
    }

    private void UpdateLegacyOptions()
    {
        _settings.GlassIntensity = Look.Glass;
        _settings.LyricsBackgroundStyle = Look.LyricsBackdrop;
        _settings.ThemePreset = MatchTheme(Look);
    }

    // A palette deliberately ignores lyric, font and glass options.
    private static string MatchTheme(AppearanceProfile look) =>
        new[] { "RosePaper", "Porcelain", "Carbon", "PureBlack", "Dynamic", "DynamicLight" }
            .FirstOrDefault(k =>
            {
                var preset = AppearanceProfile.Preset(k);
                return look.Mode == preset.Mode && string.Equals(look.Accent, preset.Accent, StringComparison.OrdinalIgnoreCase) &&
                    look.Graphite == preset.Graphite && look.Background == preset.Background;
            }) ?? "Custom";

    private void BeginAppearanceSession()
    {
        _lookBefore = (Look, SkinWallpaper);
        SyncLookControls();
        RenderLookLibrary();
    }

    private void SyncLookControls()
    {
        _syncLook = true;
        try
        {
            var p = Look;
            UndoLookButton.IsEnabled = _lookBefore != (p, SkinWallpaper);
            void Select(Panel panel, string value)
            {
                foreach (Button b in panel.Children)
                {
                    bool on = b.Tag is string id && id.EndsWith(":" + value, StringComparison.Ordinal);
                    b.Background = on ? (Brush)FindResource("ThemeAccentSoftBrush") : Brushes.Transparent;
                    b.Foreground = on ? (Brush)FindResource("ThemeAccentBrush") : (Brush)FindResource("ThemeTextPrimary");
                    b.FontWeight = on ? FontWeights.Bold : FontWeights.Normal;
                    if (b.Content is System.Windows.Shapes.Ellipse dot)
                    {
                        dot.StrokeThickness = on ? 2 : 0;
                        dot.Stroke = (Brush)FindResource("ThemeTextPrimary");
                    }
                }
            }
            Select(ChoiceMode, p.Mode);
            Select(ChoiceAccent, p.Accent);
            Select(ChoiceBackground, p.Background);
            Select(ChoiceTint, p.Tint);
            Select(ChoiceLyricsMode, p.LyricsMode);
            Select(ChoiceLyricsBackdrop, p.LyricsBackdrop);
            Select(ChoiceLyricsHighlight, AppearanceProfile.Hex(p.LyricsHighlight) ? "Picker" : p.LyricsHighlight);
            SyncSkinPages(p);
            MotionOption.IsChecked = p.Motion;
            GraphiteOption.IsChecked = p.Graphite;
            GraphiteOption.IsEnabled = p.Mode != "Light";
            GlassAdjust.IsEnabled = p.Glass != "Off";
            ImageOptions.IsEnabled = WallpaperRow.IsEnabled = p.Background == "Image";
            ColorOptions.IsEnabled = MotionOptions.IsEnabled = p.Background is "Diffuse" or "Flow" or "Artwork";
            WallpaperLabel.Text = string.IsNullOrWhiteSpace(SkinWallpaper) ? NoPicture : Path.GetFileName(SkinWallpaper);
            TuneSpeed.IsEnabled = p.Motion;
            TuneSpeed.Value = p.Speed;
            TuneTransition.Value = p.Transition;
            TuneSaturation.Value = p.Saturation;
            TuneStrength.Value = p.Strength;
            TuneImageBlur.Value = p.ImageBlur;
            TuneBrightness.Value = p.ImageBrightness;
            TuneTransparency.Value = p.Transparency;
            TuneBlur.Value = p.Blur;
            TuneRim.Value = p.Rim;
            if (AppearanceProfile.Hex(p.Accent)) SetPicker(FromHex(p.Accent));
            else if (HexInput.Text.Length == 0) SetPicker(_lastCoverPalette.ArtworkColor ?? FromHex("#FA2D48"));
            ReadStrength.Text = p.Strength + "%";
            ReadSaturation.Text = p.Saturation + "%";
            ReadSpeed.Text = (p.Speed / 100d).ToString("0.##") + "×";
            ReadTransition.Text = (p.Transition / 1000d).ToString("0.##") + " 秒";
            ReadBrightness.Text = p.ImageBrightness + "%";
            ReadImageBlur.Text = p.ImageBlur.ToString();
            ReadTransparency.Text = p.Transparency + "%";
            ReadBlur.Text = p.Blur + "%";
            ReadRim.Text = p.Rim + "%";
            UpdateGlassIntensityVisuals();
            if (_isSettingsOpen && !EditingAppearance && PreferenceViewport.IsVisible) UpdatePreferenceScope();
        }
        finally { _syncLook = false; }
    }

    private void ChangeLook(AppearanceProfile next, bool delay = false)
    {
        if (_syncLook || !next.Valid()) return;
        next = next.Independent(_systemLight);
        _compareOriginal = false;
        if (_skinDraft != null) _skinDraft = next;
        else
        {
            _settings.Appearance = next;
            _settings.GlassQualityUserCustomized = true;
            UpdateLegacyOptions();
        }
        _lookDirty = true;
        if (!delay) FlushAppearance();
        else
        {
            _lookDelay.Stop();
            _lookDelay.Start();
        }
    }

    private void FlushAppearance()
    {
        _lookDelay.Stop();
        if (!_lookDirty) return;
        _lookDirty = false;
        ApplyLyricsBackgroundStyleVisuals();
        ApplyPaletteToVisuals(_lastCoverPalette);
        SyncLookControls();
        if (_skinDraft == null) AppSettingsService.SaveAsync(_settings);
    }

    private void RestoreDefaultLyrics(object sender, RoutedEventArgs e) => ChangeLook(Look with
    {
        LyricsMode = DefaultLook.LyricsMode,
        LyricsBackdrop = DefaultLook.LyricsBackdrop,
        LyricsHighlight = DefaultLook.LyricsHighlight
    });

    private void LookChoice(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        var parts = tag.Split(':', 2);
        string value = parts[1];
        if (value == "Picker") value = Look.CustomLyricColor;
        if (value == "Image" && string.IsNullOrWhiteSpace(SkinWallpaper))
        {
            PickWallpaper(sender, e);
            return;
        }
        var choice = parts[0] switch
        {
            "Mode" => Look with { Mode = value },
            "Accent" => Look with { Accent = value },
            "Background" => Look with { Background = value,
                Motion = value == "Flow" || Look.Motion,
                Strength = Look.Strength == 0 && value is ("Artwork" or "Flow" or "Diffuse") ? 60 : Look.Strength },
            "Tint" => Look with { Tint = value },
            "LyricsMode" => Look with { LyricsMode = value,
                LyricsBackdrop = value == "Light" && Look.LyricsBackdrop == "Classic" ? "CinematicCover" : Look.LyricsBackdrop },
            "LyricsBackdrop" when value == "Classic" => Look with
            {
                LyricsMode = "Dark", LyricsBackdrop = "Classic", LyricsHighlight = "White"
            },
            "LyricsBackdrop" => Look with { LyricsBackdrop = value },
            "LyricsHighlight" => Look with { LyricsHighlight = value },
            _ => Look
        };
        if (choice != Look || _compareOriginal || _lookDirty) ChangeLook(choice);
    }

    private void LookToggle(object sender, RoutedEventArgs e) => ChangeLook(Look with
    {
        Motion = MotionOption.IsChecked == true,
        Graphite = GraphiteOption.IsChecked == true
    });

    private void TuneAppearance(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncLook || sender is not Slider { Tag: string key }) return;
        int n = (int)Math.Round(e.NewValue);
        if (key is "R" or "G" or "B")
        {
            SetPicker(Color.FromRgb((byte)TuneR.Value, (byte)TuneG.Value, (byte)TuneB.Value));
            return;
        }
        if (FindName("Read" + key) is TextBlock txt)
            txt.Text = key switch { "Speed" => $"{n / 100d:0.##}×", "Transition" => $"{n / 1000d:0.##} 秒",
                "ImageBlur" => n.ToString(), _ => n + "%" };
        ChangeLook(key switch
        {
            "Strength" => Look with { Strength = n },
            "Speed" => Look with { Speed = n },
            "Saturation" => Look with { Saturation = n },
            "Transition" => Look with { Transition = n },
            "ImageBlur" => Look with { ImageBlur = n },
            "Brightness" => Look with { ImageBrightness = n },
            "Transparency" => Look with { Transparency = n },
            "Blur" => Look with { Blur = n },
            "Rim" => Look with { Rim = n },
            _ => Look
        }, delay: true);
    }

    private void SetPicker(Color color)
    {
        bool old = _syncLook;
        _syncLook = true;
        TuneR.Value = color.R; TuneG.Value = color.G; TuneB.Value = color.B;
        ReadR.Text = color.R.ToString(); ReadG.Text = color.G.ToString(); ReadB.Text = color.B.ToString();
        PickSwatch.Background = FreezeBrush(color);
        string hex = ToHex(color);
        if (!string.Equals(HexInput.Text, hex, StringComparison.OrdinalIgnoreCase)) HexInput.Text = hex;
        _syncLook = old;
    }

    private void HexChanged(object sender, TextChangedEventArgs e)
    {
        if (!_syncLook && AppearanceProfile.Hex(HexInput.Text)) SetPicker(FromHex(HexInput.Text));
    }

    private void ApplyHex(object sender, RoutedEventArgs e)
    {
        string hex = HexInput.Text.ToUpperInvariant();
        if (!AppearanceProfile.Hex(hex)) { ShowToast("请输入六位颜色，例如 #FA2D48"); return; }
        ChangeLook(Look with { Accent = hex });
        SetPicker(FromHex(hex));
    }

    private void PickWallpaper(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "本地图片|*.jpg;*.jpeg;*.png;*.bmp", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        SkinWallpaper = dialog.FileName;
        _wallpaperLoaded = null;
        ChangeLook(Look with { Background = "Image" });
    }

    private void UndoAppearance(object sender, RoutedEventArgs e)
    {
        SkinWallpaper = _lookBefore.Image;
        ChangeLook(_lookBefore.Profile);
    }

    private void ResetAppearance(object sender, RoutedEventArgs e)
    {
        var defaults = DefaultLook;
        if (_preferenceId is "Background" or "Library") SkinWallpaper = "";
        ChangeLook(_preferenceId switch
        {
            "Theme" => Look with { Mode = defaults.Mode, Accent = defaults.Accent, Graphite = defaults.Graphite },
            "Background" => Look with
            {
                Background = defaults.Background, Strength = defaults.Strength, Saturation = defaults.Saturation,
                Motion = defaults.Motion, Speed = defaults.Speed, Transition = defaults.Transition,
                ImageBlur = defaults.ImageBlur, ImageBrightness = defaults.ImageBrightness
            },
            "Glass" => Look with { Glass = defaults.Glass, Transparency = defaults.Transparency,
                Blur = defaults.Blur, Rim = defaults.Rim, Tint = defaults.Tint },
            "Ink" => Look with { LyricsHighlight = defaults.LyricsHighlight, CustomLyricColor = defaults.CustomLyricColor },
            "Scene" => Look with { LyricsMode = defaults.LyricsMode, LyricsBackdrop = defaults.LyricsBackdrop },
            "Library" => defaults,
            _ => Look
        });
    }

    private string AvailableName(string name)
    {
        name = string.IsNullOrWhiteSpace(name) ? "我的搭配" : name.Trim();
        name = TextLimits.Prefix(name, 30).TrimEnd();
        string key = name;
        int i = 2;
        while (_settings.AppearanceLibrary.Any(x => string.Equals(x.Name, key, StringComparison.OrdinalIgnoreCase)))
        {
            string suffix = $" ({i++})";
            key = TextLimits.Prefix(name, 30 - suffix.Length).TrimEnd() + suffix;
        }
        return key;
    }

    private void AddLook(SavedAppearance item, bool importing)
    {
        if (_settings.AppearanceLibrary.Count >= MaxLooks) { LookStatus.Text = "已保存 64 套，请先移除不用的搭配。"; return; }
        var entry = item with { Name = AvailableName(item.Name) };
        if (!entry.Valid()) { LookStatus.Text = "名称只能包含 1 到 30 个可见字符。"; return; }
        _settings.AppearanceLibrary.Add(entry);
        if (!importing && entry.Profile.Background == "Image")
            _settings.LocalWallpapers[entry.Name] = SkinWallpaper;
        AppSettingsService.SaveAsync(_settings);
        RenderLookLibrary();
        LookStatus.Text = importing ? $"已导入「{entry.Name}」，点「试用」预览，再点「应用」生效。" : $"已保存「{entry.Name}」";
    }

    private void SaveLook(object sender, RoutedEventArgs e) =>
        AddLook(new SavedAppearance(LookName.Text, Look), importing: false);

    private void RenderLookLibrary()
    {
        LookLibrary.Children.Clear();
        foreach (var item in _settings.AppearanceLibrary)
        {
            var row = new DockPanel { Margin = new Thickness(1, 2, 1, 2) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(actions, Dock.Right);
            row.Children.Add(actions);
            var label = new TextBlock { Text = item.Name, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = item.Name, FontSize = 12 };
            row.Children.Add(label);
            void ActionButton(string title, RoutedEventHandler onClick)
            {
                var b = new Button { Content = title, Padding = new Thickness(7, 5, 7, 5), FontSize = 11.5,
                    Style = (Style)FindResource("IconButtonStyle") };
                b.Click += onClick;
                actions.Children.Add(b);
            }
            ActionButton("试用", (_, _) =>
            {
                if (item.Profile.Background == "Image")
                {
                    if (!_settings.LocalWallpapers.TryGetValue(item.Name, out string? path) || string.IsNullOrEmpty(path))
                    {
                        var picker = new OpenFileDialog { Filter = "本地图片|*.jpg;*.jpeg;*.png;*.bmp" };
                        if (picker.ShowDialog(this) != true) return;
                        _settings.LocalWallpapers[item.Name] = path = picker.FileName;
                    }
                    SkinWallpaper = path;
                }
                LookName.Text = item.Name;
                ChangeLook(item.Profile);
                LookStatus.Text = $"正在预览「{item.Name}」，点应用后生效";
            });
            ActionButton("更新", (s, _) =>
            {
                if (s is not Button b || !ConfirmLibraryAction(b, "确认更新")) return;
                int i = _settings.AppearanceLibrary.IndexOf(item);
                if (i < 0) return;
                _settings.AppearanceLibrary[i] = item with { Profile = Look };
                _settings.LocalWallpapers.Remove(item.Name);
                if (Look.Background == "Image") _settings.LocalWallpapers[item.Name] = SkinWallpaper;
                SaveLibrary($"已更新「{item.Name}」");
            });
            ActionButton("导出", async (_, _) => await ExportAppearance(item));
            ActionButton("删除", (s, _) =>
            {
                if (s is not Button b || !ConfirmLibraryAction(b, "确认删除")) return;
                _settings.AppearanceLibrary.Remove(item);
                _settings.LocalWallpapers.Remove(item.Name);
                SaveLibrary($"已删除「{item.Name}」");
            });
            LookLibrary.Children.Add(row);
        }
    }

    private static bool ConfirmLibraryAction(Button b, string prompt)
    {
        if (b.Content as string == prompt) return true;
        var before = b.Content;
        b.Content = prompt;
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timeout.Tick += (_, _) => { timeout.Stop(); b.Content = before; };
        timeout.Start();
        return false;
    }

    private void SaveLibrary(string status)
    {
        AppSettingsService.SaveAsync(_settings);
        RenderLookLibrary();
        LookStatus.Text = status;
    }

    private async void ExportLook(object sender, RoutedEventArgs e) =>
        await ExportAppearance(new SavedAppearance(string.IsNullOrWhiteSpace(LookName.Text) ? "我的搭配" : LookName.Text.Trim(), Look));

    private async Task ExportAppearance(SavedAppearance item)
    {
        var dialog = new SaveFileDialog { Filter = "PureTune 外观|*.json", FileName = "PureTune-Theme.json", OverwritePrompt = true };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            byte[] bytes = AppearanceFile.Encode(item);
            string temp = dialog.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, bytes);
                File.Move(temp, dialog.FileName, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            LookStatus.Text = "已导出外观参数和名称，不包含图片、路径或账号。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { LookStatus.Text = "导出失败，请检查文件名或目录权限。"; }
    }

    private async void ImportLook(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "PureTune 外观|*.json", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        try { AddLook(await AppearanceFile.ReadAsync(dialog.FileName), importing: true); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        { LookStatus.Text = "导入失败，请选择有效的 PureTune 外观 JSON 文件，原有搭配未改变。"; }
    }
}
