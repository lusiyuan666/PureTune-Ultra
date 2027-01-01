using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class DesktopLyricsEditor : UserControl
{
    private readonly DesktopLyricsOptions _options;
    private readonly Action _changed;
    private readonly StackPanel[] _pages;
    private readonly bool _embedded;
    private Task<PlayerFont[]>? _fonts;

    public DesktopLyricsEditor(DesktopLyricsOptions options, Action changed, bool embedded = false)
    {
        _options = options;
        _changed = changed;
        _embedded = embedded;
        InitializeComponent();
        if (embedded) Sections.Visibility = Visibility.Collapsed;
        _pages = [LayoutPage, MotionPage, FontPage, ColorPage, VisibilityPage];
        string[] names = ["布局", "动效", "字体", "色彩", "显隐"];
        for (int i = 0; i < names.Length; i++)
        {
            var page = _pages[i];
            Sections.Children.Add(Choice(names[i], i == 0, () => OpenPage(page)));
        }
        BuildLayout();
    }

    internal int Section
    {
        get => Array.FindIndex(_pages, p => p.Visibility == Visibility.Visible);
        set
        {
            if (value >= 0 && value < Sections.Children.Count)
                ((RadioButton)Sections.Children[value]).IsChecked = true;
        }
    }

    private void OpenPage(StackPanel page)
    {
        foreach (var panel in _pages) panel.Visibility = panel == page ? Visibility.Visible : Visibility.Collapsed;
        Scroller.ScrollToTop();
        // Defer controls for unopened tabs. Font size is layout-specific, so
        // the font page still reads the current layout every time it opens.
        if (page == FontPage) BuildFonts();
        else if (page == ColorPage && ColorTargets.Children.Count == 0) BuildColors();
        else if (page == VisibilityPage && page.Children.Count == 0) BuildVisibility(_embedded);
        else if (page == MotionPage)
        {
            if (page.Children.Count == 0) BuildMotion();
            bool game = _options.Layout == "Game";
            foreach (UIElement child in MotionPage.Children)
            {
                if (ReferenceEquals(child, _staticHint)) child.Visibility = game ? Visibility.Visible : Visibility.Collapsed;
                else if (_embedded) child.IsEnabled = !game;
                else child.Visibility = game ? Visibility.Collapsed : Visibility.Visible;
            }
        }
    }

    private RadioButton Choice(string label, bool selected, Action select)
    {
        var choice = new RadioButton { Style = (Style)FindResource("Choice"), Content = label, IsChecked = selected };
        AutomationProperties.SetName(choice, label);
        choice.Checked += (_, _) => select();
        return choice;
    }

    private StackPanel Card(Panel page, string title)
    {
        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 7)
        });
        page.Children.Add(new Border { Style = (Style)FindResource("Card"), Child = body });
        return body;
    }

    private TextBlock Hint(Panel panel, string text)
    {
        var hint = new TextBlock { Style = (Style)FindResource("Hint"), Text = text };
        panel.Children.Add(hint);
        return hint;
    }

    private UniformGrid Choices(Panel panel, string selected, Action<string> set, params (string Id, string Name)[] items)
    {
        var row = new UniformGrid { Rows = 1, Margin = new Thickness(-2, 1, -2, 3) };
        foreach (var (id, name) in items)
            row.Children.Add(Choice(name, selected == id, () => { set(id); _changed(); }));
        panel.Children.Add(row);
        return row;
    }

    private void Switch(Panel panel, string name, bool value, Action<bool> set)
    {
        var box = new CheckBox { Content = name, IsChecked = value, MinHeight = 35 };
        box.SetResourceReference(StyleProperty, "MinimalToggleSwitchStyle");
        box.SetResourceReference(ForegroundProperty, "ThemeTextPrimary");
        box.Click += (_, _) => { set(box.IsChecked == true); _changed(); };
        panel.Children.Add(box);
    }

    private static Slider Adjust(Panel panel, string name, double value, double min, double max,
        double step, Action<double> set, Func<double, string>? format = null)
    {
        format ??= v => v.ToString("0.#");
        var row = new DockPanel { MinHeight = 34 };
        var caption = new TextBlock { Text = name, Width = 92, VerticalAlignment = VerticalAlignment.Center };
        var amount = new TextBlock
        {
            Width = 56, FontSize = 12, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center
        };
        amount.SetResourceReference(ForegroundProperty, "ThemeTextSecondary");
        DockPanel.SetDock(amount, Dock.Right);
        var slider = new Slider
        {
            Minimum = min, Maximum = max, Value = value, TickFrequency = step, IsSnapToTickEnabled = true,
            SmallChange = step, LargeChange = Math.Max(step, (max - min) / 10), VerticalAlignment = VerticalAlignment.Center
        };
        amount.Text = format(slider.Value);
        slider.SetResourceReference(StyleProperty, "AppleSliderStyle");
        AutomationProperties.SetName(slider, name);
        slider.ValueChanged += (_, e) =>
        {
            amount.Text = format(e.NewValue);
            set(e.NewValue);
        };
        row.Children.Add(caption);
        row.Children.Add(amount);
        row.Children.Add(slider);
        panel.Children.Add(row);
        return slider;
    }

    private static string Percent(double fraction) => $"{fraction * 100:0}%";

    private void BuildLayout()
    {
        var o = _options;
        var modes = Card(LayoutPage, "歌词布局");
        var detail = new StackPanel();
        bool first = true;
        var choices = Choices(modes, o.Layout == "" ? "Single" : o.Layout, v => o.Layout = v,
            ("Single", "极简单行"), ("Double", "上下双行"), ("Alternate", "交替双行"),
            ("Classic", "原文译文"), ("Immersive", "沉浸滚动"), ("Game", "游戏静态"));
        choices.Rows = 2;
        choices.Columns = 3;
        LayoutPage.Children.Add(detail);
        foreach (RadioButton choice in choices.Children)
        {
            var art = new Grid { Width = 41, Height = 24, Margin = new Thickness(0, 1, 0, 4) };
            (int, int, double)[] lines = choices.Children.IndexOf(choice) switch
            {
                0 => new[] { (31, 11, 1.0) },
                5 => [(39, 11, 1.0)],
                1 => [(34, 6, 1.0), (25, 16, .48)],
                2 => [(23, 6, 1.0), (23, 16, .48)],
                3 => [(34, 7, 1.0), (20, 15, .63)],
                _ => [(24, 2, .28), (35, 11, 1.0), (28, 20, .28)]
            };
            foreach (var (width, top, opacity) in lines)
            {
                var bar = new Border
                {
                    Width = width, Height = opacity < 1 ? 2 : 3, CornerRadius = new CornerRadius(2),
                    VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, top, 0, 0), Opacity = opacity,
                    HorizontalAlignment = choices.Children.IndexOf(choice) == 2
                        ? top == 6 ? HorizontalAlignment.Left : HorizontalAlignment.Right
                        : HorizontalAlignment.Center
                };
                bar.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Foreground") { Source = choice });
                art.Children.Add(bar);
            }
            choice.Content = new StackPanel { Children = { art, new TextBlock { Text = (string)choice.Content } } };
            // Choices applies the new layout synchronously. Re-read the layout's saved alignment afterwards.
            choice.Checked += (_, _) => LayoutDetails();
        }
        LayoutDetails();

        void LayoutDetails()
        {
            detail.Children.Clear();
            VisibilityPage.Children.Clear(); // Rebuild effective game policies after layout changes.
            if (o.Layout == "Game")
            {
                var game = Card(detail, "游戏静态");
                Hint(game, "原位换句，长句缩小。暂停逐字、滚动和桌面 HDR，切换布局后恢复。");
                Hint(game, "游戏和全屏时临时置顶并穿透鼠标，忽略这两项隐藏规则。独占全屏建议改用无边框。");
            }
            else if (!_embedded) Hint(detail, "可在「显隐」中设置游戏和全屏时的显示方式。");
            var align = Card(detail, "文字对齐");
            (string, string)[] positions = [("Left", "左对齐"), ("Center", "居中"), ("Right", "右对齐")];
            if (o.Layout == "Alternate") positions = [.. positions, ("Alternate", "左右交替")];
            Choices(align, o.Alignment, v => o.Alignment = v, positions);
            if (o.Layout is "Classic" or "Immersive")
            {
                var translation = Card(detail, "歌词内容");
                Choices(translation, o.Translation, v =>
        {
            if (v == "Original" && o.Translation != "Original") o.LastTranslation = o.Translation;
            o.Translation = v;
        }, ("Original", "原文"),
                    ("Both", "原译"), ("Roman", "原音"), ("All", "原音译"), ("Only", "仅译文"));
                Hint(translation, "原、音、译分别代表原文、音译和译文。");
            }
            else if (o.Layout != "Game")
            {
                var overflow = Card(detail, "长句处理");
                Choices(overflow, o.LongLine, v => o.LongLine = v,
                    ("Smart", "智能适配"), ("Follow", "跟随进度"), ("Shrink", "缩小字号"), ("Scroll", "匀速滚动"));
                Hint(overflow, "智能适配会先略微缩小字号，仍放不下时跟随演唱位置移动。");
            }
            if (o.Layout == "Immersive")
            {
                var visible = Card(detail, "沉浸歌词行数");
                Choices(visible, o.LineCount.ToString(), v => o.LineCount = int.Parse(v),
                    ("0", "自动"), ("3", "3 行"), ("5", "5 行"), ("7", "7 行"));
                Switch(visible, "当前行靠上显示", o.FocusAbove, v => o.FocusAbove = v);
                Switch(visible, "模糊非当前行", o.Blur, v => o.Blur = v);
            }
            if (!first) Scroller.ScrollToTop();
            first = false;
        }
    }

    private TextBlock? _staticHint;

    private void BuildMotion()
    {
        var o = _options;
        _staticHint = Hint(MotionPage, "游戏静态只在换句时更新文字。切回其他布局即可使用原来的逐字、动效和桌面 HDR 设置。");
        _staticHint.Visibility = Visibility.Collapsed;
        var timing = Card(MotionPage, "逐字时机");
        var effect = Card(MotionPage, "高亮动效");
        var description = new TextBlock { Style = (Style)FindResource("Hint") };
        Choices(timing, o.Sweep, SetStrategy, ("Real", "真实逐字"), ("Smart", "智能逐字"),
            ("Follow", "跟随主歌词"), ("Line", "整句"));
        timing.Children.Add(description);
        Choices(effect, o.Effect, v => o.Effect = v,
            ("Lift", "微浮逐字"), ("Sweep", "纯色扫光"), ("Soft", "柔和扫光"), ("Immersive", "沉浸逐字"));
        var motion = Card(MotionPage, "动画偏好");
        Switch(motion, "减少动态效果", o.ReducedMotion, v => o.ReducedMotion = v);
        var hdr = Card(MotionPage, "HDR 高亮");
        var strength = new StackPanel();
        Switch(hdr, "增强已唱部分亮度", o.Hdr, v => { o.Hdr = v; strength.IsEnabled = v; });
        hdr.Children.Add(strength);
        Adjust(strength, "高亮强度", o.HdrStrength, 0, 1, .01, v => { o.HdrStrength = v; _changed(); }, Percent);
        strength.IsEnabled = o.Hdr;
        Hint(hdr, "需要显示器支持 HDR，并在 Windows 中开启。");
        Describe();

        void SetStrategy(string strategy)
        {
            if (o.Sweep != "Line") o.LastSweep = o.Sweep;
            o.Sweep = strategy;
            Describe();
        }

        void Describe()
        {
            effect.IsEnabled = o.Sweep != "Line";
            effect.Opacity = effect.IsEnabled ? 1 : .5;
            description.Text = o.Sweep switch
            {
                "Smart" => "没有逐字时间时，按歌词内容估算每个字的演唱时间。",
                "Follow" => "使用播放页当前的逐字设置。",
                "Line" => "在每句开始时同时点亮整行。",
                _ => "仅使用歌曲自带的逐字时间。没有逐字时间时整句点亮。"
            };
        }
    }

    private async void BuildFonts()
    {
        var o = _options;
        FontPage.Children.Clear();
        var type = Card(FontPage, "歌词字体");
        var font = new ComboBox
        {
            IsEnabled = false, MaxDropDownHeight = 240, DisplayMemberPath = nameof(PlayerFont.Caption),
            SelectedValuePath = nameof(PlayerFont.Id), ItemsSource = new[] { new PlayerFont("", "正在载入字体…", "") },
            SelectedIndex = 0, Margin = new Thickness(0, 0, 0, 5)
        };
        AutomationProperties.SetName(font, "歌词字体");
        if (Application.Current?.MainWindow?.TryFindResource("PreferencePicker") is Style picker)
            font.Style = picker;
        VirtualizingPanel.SetIsVirtualizing(font, true);
        VirtualizingPanel.SetVirtualizationMode(font, VirtualizationMode.Recycling);
        font.PreviewMouseWheel += (_, e) =>
        {
            if (font.IsDropDownOpen) return;
            e.Handled = true;
            Scroller.ScrollToVerticalOffset(Scroller.VerticalOffset - e.Delta * .5);
        };
        type.Children.Add(font);
        var size = o.Bounds.GetValueOrDefault(o.Layout);
        if (size != null)
        {
            Adjust(type, "当前布局字号", size.FontSize, 14, 72, 1, v => { size.FontSize = v; _changed(); });
        }
        Adjust(type, "字重", o.Weight, 100, 900, 100, v => { o.Weight = (int)v; _changed(); });
        Adjust(type, "字距", o.Spacing, 0, 20, .5, v => { o.Spacing = v; _changed(); });
        var ink = Card(FontPage, "文字效果");
        Adjust(ink, "描边", o.Outline, 0, 4, .1, v => { o.Outline = v; _changed(); });
        Adjust(ink, "阴影", o.Shadow, 0, 1, .01, v => { o.Shadow = v; _changed(); }, Percent);
        Adjust(ink, "整体不透明度", o.Opacity, .2, 1, .01, v => { o.Opacity = v; _changed(); }, Percent);

        try
        {
            var list = await (_fonts ??= Task.Run(PlayerFonts.List));
            if (!IsLoaded || !FontPage.IsAncestorOf(type)) return;
            var items = new List<PlayerFont> { new("", "跟随播放页", "") };
            items.AddRange(list);
            if (!items.Any(x => x.Id == o.FontName))
                items.Add(new(o.FontName, "当前字体不可用", ""));
            font.ItemsSource = items;
            font.SelectedValue = o.FontName;
            font.IsEnabled = true;
            font.SelectionChanged += (_, _) =>
            {
                if (font.SelectedItem is not PlayerFont choice || choice.Id == o.FontName) return;
                o.FontName = choice.Id;
                _changed();
            };
        }
        catch (Exception)
        {
            _fonts = null;
            font.ItemsSource = new[] { new PlayerFont("", "读取失败，请重新打开字体页", "") };
            font.SelectedIndex = 0;
        }
    }

    private void BuildVisibility(bool embedded)
    {
        var o = _options;
        var position = Card(VisibilityPage, "窗口位置");
        Switch(position, "靠近屏幕边缘时自动吸附", o.Snap, v => o.Snap = v);
        if (!embedded)
        {
            Switch(position, "锁定桌面歌词", o.Locked, v => o.Locked = v);
            Hint(position, "锁定后鼠标穿透，工具栏和菜单不再弹出。可从播放器的偏好设置解锁，或通过托盘找回。");
        }
        var full = Card(VisibilityPage, "游戏与全屏");
        if (o.Layout == "Game")
            Hint(full, "游戏静态布局会临时置顶并穿透鼠标。切回普通布局后恢复之前的显隐设置。");
        else
        {
            Switch(full, "在已识别的游戏中显示", !o.HideOnGame, v => o.HideOnGame = !v);
            Switch(full, "在其他全屏窗口中显示", !o.HideOnFullscreen, v => o.HideOnFullscreen = !v);
            Hint(full, "未识别的无边框游戏按其他全屏窗口处理。显示时自动置顶并穿透鼠标，切出后恢复。");
        }
        Switch(full, "全屏时临时将歌词移到另一块屏幕", o.AlternateScreenOnFullscreen,
            v => o.AlternateScreenOnFullscreen = v);
        Hint(full, "独占全屏可绕过桌面合成，置顶也可能看不到歌词。单屏请在游戏中选无边框全屏。双屏可开启临时移屏，切回桌面后自动归位。仅在允许显示歌词时生效。");
        var hide = Card(VisibilityPage, "自动隐藏");
        Switch(hide, "打开主歌词页时隐藏", o.HideOnLyricsPage, v => o.HideOnLyricsPage = v);
        Switch(hide, "没有歌词时隐藏", o.HideWithoutLyrics, v => o.HideWithoutLyrics = v);
        var pause = Card(VisibilityPage, "暂停播放");
        Switch(pause, "暂停时调暗", o.DimOnPause, v => o.DimOnPause = v);
        Adjust(pause, "延时隐藏", o.PauseHideSeconds, 0, 60, 1,
            v => { o.PauseHideSeconds = (int)v; _changed(); }, v => v == 0 ? "不隐藏" : $"{v:0} 秒");
    }

    private int _target;
    private readonly Border[] _samples = new Border[3];
    private readonly Slider[] _channels = new Slider[4];
    private bool _loadingColor;

    private void BuildColors()
    {
        var o = _options;
        string[] labels = ["已唱", "未唱", "译文"];
        for (int i = 0; i < labels.Length; i++)
        {
            int index = i;
            var button = Choice(labels[i], i == 0, () => { _target = index; ShowColor(); });
            var sample = _samples[i] = new Border { CornerRadius = new CornerRadius(4), Height = 11, Width = 24 };
            button.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new Border { Background = Brushes.DimGray, CornerRadius = sample.CornerRadius,
                        Child = sample, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = labels[i] }
                }
            };
            ColorTargets.Children.Add(button);
        }

        foreach (var code in new[] { "#FFFFFF", "#17181E", "#FF88AD", "#FFC278", "#FAE889", "#7DEDC4", "#82D5FF", "#C5ADFF" })
        {
            var color = (Color)ColorConverter.ConvertFromString(code);
            var chip = new Button
            {
                Content = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(65, 120, 120, 130)), BorderThickness = new Thickness(1),
                    Background = new SolidColorBrush(color) },
                Height = 30, ToolTip = code
            };
            AutomationProperties.SetName(chip, "选取颜色 " + code);
            chip.SetResourceReference(StyleProperty, "IconButtonStyle");
            chip.Click += (_, _) => ApplyColor(Color.FromArgb(CurrentColor().A, color.R, color.G, color.B));
            Swatches.Children.Add(chip);
        }
        string[] channels = ["红", "绿", "蓝", "颜色不透明度"];
        for (int i = 0; i < channels.Length; i++)
        {
            int index = i;
            _channels[i] = Adjust(ColorChannels, channels[i], 0, 0, 255, 1, v =>
            {
                if (_loadingColor) return;
                Color color = CurrentColor();
                switch (index)
                {
                    case 0: color.R = (byte)v; break;
                    case 1: color.G = (byte)v; break;
                    case 2: color.B = (byte)v; break;
                    default: color.A = (byte)v; break;
                }
                ApplyColor(color);
            }, i == 3 ? v => Percent(v / 255) : null);
        }
        ShowColor();

        var theme = Card(ColorPage, "歌词底板");
        var background = new StackPanel();
        var hint = new TextBlock { Style = (Style)FindResource("Hint") };
        Choices(theme, o.Theme, v => { o.Theme = v; BackgroundControls(); },
            ("Clear", "透明"), ("Glass", "玻璃"), ("Album", "专辑色"), ("Contrast", "高对比"));
        theme.Children.Add(hint);
        theme.Children.Add(background);
        Adjust(background, "底板不透明度", o.BackgroundOpacity, 0, 1, .01, v => { o.BackgroundOpacity = v; _changed(); }, Percent);
        Adjust(background, "圆角", o.Radius, 0, 40, 1, v => { o.Radius = v; _changed(); });
        BackgroundControls();

        void BackgroundControls()
        {
            background.Visibility = o.Theme == "Clear" ? Visibility.Collapsed : Visibility.Visible;
            hint.Text = o.Theme switch
            {
                "Album" => "有封面配色时，已唱文字跟随封面，底板不透明度至少为 56%。",
                "Contrast" => "已唱文字和译文使用白色，底板不透明度至少为 80%。切回透明或玻璃可恢复自选颜色。",
                _ => ""
            };
            hint.Visibility = hint.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private Color CurrentColor() => ((SolidColorBrush)_samples[_target].Background).Color;

    private void ShowColor()
    {
        string[] colors = [_options.SungColor, _options.UnsungColor, _options.TranslationColor];
        for (int i = 0; i < colors.Length; i++)
            _samples[i].Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i]));
        Hex.Text = colors[_target];
        InvalidColor.Visibility = Visibility.Collapsed;
        var color = CurrentColor();
        _loadingColor = true;
        _channels[0].Value = color.R;
        _channels[1].Value = color.G;
        _channels[2].Value = color.B;
        _channels[3].Value = color.A;
        _loadingColor = false;
    }

    private void ApplyColor(Color color)
    {
        string value = color.A == 255 ? $"#{color.R:X2}{color.G:X2}{color.B:X2}" : color.ToString();
        if (_target == 0) _options.SungColor = value;
        else if (_target == 1) _options.UnsungColor = value;
        else _options.TranslationColor = value;
        ShowColor();
        _changed();
    }

    private void Hex_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { CommitHex(); e.Handled = true; }
        if (e.Key == Key.Escape) { ShowColor(); Keyboard.ClearFocus(); e.Handled = true; }
    }

    private void Hex_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => CommitHex();

    private void CommitHex()
    {
        string text = Hex.Text.Trim();
        if (!text.StartsWith('#')) text = "#" + text;
        if (!DesktopLyricsOptions.IsColor(text))
        {
            InvalidColor.Visibility = Visibility.Visible;
            return;
        }
        InvalidColor.Visibility = Visibility.Collapsed;
        var color = (Color)ColorConverter.ConvertFromString(text);
        if (color != CurrentColor()) ApplyColor(color);
    }
}
