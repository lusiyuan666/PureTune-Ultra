using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace CloudLitePlayer;

public partial class DesktopLyricsWindow
{
    private DesktopLyricsPreferences? _preferences;
    private ContextMenu? _menu;
    private readonly DispatcherTimer _hover = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    internal bool IsConfiguring => _preferences != null || _dragging || _menu?.IsOpen == true;
    internal bool IsEditing => IsConfiguring || ControlBar.IsOpen;
    private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(198, 38, 69));

    private void ConfigureToolbar()
    {
        _hover.Tick += (_, _) =>
        {
            if (!IsMouseOver && !_dragging && _menu?.IsOpen != true && !ControlBar.Child.IsMouseOver)
                ShowToolbar(false);
        };
        _returnToSong.Tick += (_, _) => { ResetPreview(); Redraw(false); };
    }

    private void UpdateButtons()
    {
        var compact = Width < 490;
        ModeToggleBtnText.Text = Layouts[_layout];
        TypeTools.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        PrevBtn.Visibility = NextBtn.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        DeskTranslateBtn.Visibility = !compact && _layout is "Classic" or "Immersive" ? Visibility.Visible : Visibility.Collapsed;
        DeskTranslateBtn.Background = _options.Translation == "Original" ? Brushes.Transparent : Accent;
        FontSizeLabel.Text = Current.FontSize.ToString("0");
        LockButton.Background = _options.Locked ? Accent : Brushes.Transparent;
        LockGlyph.Data = Geometry.Parse(_options.Locked
            ? "M4,7 V5 A4,4 0 0 1 12,5 V7 M3,7 H13 V15 H3 Z M8,10 V12"
            : "M4,7 V5 A4,4 0 0 1 12,5 M3,7 H13 V15 H3 Z M8,10 V12");
        bool words = _options.Sweep != "Line" && !(_options.Sweep == "Follow" && _mainSweep == 2);
        SweepBtn.Visibility = _layout == "Game" ? Visibility.Collapsed : Visibility.Visible;
        SweepBtn.Background = words ? Accent : Brushes.Transparent;
        string mode = Strategies[_options.Sweep];
        if (words && _lines.Count > 0 && !_lines.Any(l => l.Words.Count != 0))
            mode += " · 本曲没有逐字时间，按整句显示";
        SweepBtn.ToolTip = mode + "。点击切换，右键选择逐字方式";
        if (ControlBar.IsOpen)
        {
            ControlBar.HorizontalOffset = .01;
            ControlBar.HorizontalOffset = 0;
        }
    }

    private static readonly Dictionary<string, string> Strategies = new()
    {
        ["Real"] = "仅真实逐字", ["Smart"] = "智能逐字", ["Follow"] = "跟随主歌词页", ["Line"] = "整句显示"
    };

    private void OpenMenu(FrameworkElement target, bool mouse, IEnumerable<(string Title, Action? Click, bool Selected)> items)
    {
        if (_isClickThrough) return;
        if (_menu != null) _menu.IsOpen = false;
        var menu = new ContextMenu
        {
            PlacementTarget = target,
            Placement = mouse ? PlacementMode.MousePoint : PlacementMode.Bottom,
            FontSize = 13, MinWidth = 160
        };
        foreach (var (title, click, selected) in items)
        {
            if (click == null) { menu.Items.Add(new Separator()); continue; }
            var item = new MenuItem { Header = title, IsChecked = selected, Padding = new Thickness(6, 5, 10, 5) };
            item.Click += (_, _) => { if (!_isClickThrough) click(); };
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) => { if (_menu == menu) _menu = null; };
        _menu = menu;
        menu.IsOpen = true;
    }

    private void ShowMore(bool mouse)
    {
        OpenMenu(mouse ? Root : MoreBtn, mouse,
        [
            ("桌面歌词设置…", OpenSettings, false),
            .. (_layout == "Game" ? Array.Empty<(string, Action?, bool)>() : [("逐字方式…", ShowStrategies, false)]),
            ("上一首", () => PrevRequested?.Invoke(), false),
            ("下一首", () => NextRequested?.Invoke(), false),
            ("", null, false),
            ("锁定桌面歌词（托盘可解锁）", LockFromControls, _options.Locked),
            ("置顶显示", () => PinRequested?.Invoke(), Topmost),
            ("鼠标穿透（托盘可找回）", () => ClickThroughRequested?.Invoke(), false),
            ("重置当前布局的位置与字号", ResetLayout, false),
            ("返回主界面", () => RestoreMainRequested?.Invoke(), false),
            ("关闭桌面歌词", () => HideRequested?.Invoke(), false)
        ]);
    }

    private void ResetLayout()
    {
        _preferences?.Close();
        _options.Bounds.Remove(_layout);
        EnsureBounds();
        _options.Alignment = _layout == "Alternate" ? "Alternate" : "Center";
        ApplyWindowBounds();
        OptionsUpdated();
    }

    private void ShowStrategies() => OpenMenu(SweepBtn, false, Strategies.Select<KeyValuePair<string, string>, (string, Action?, bool)>(pair =>
        (pair.Value, (Action?)(() => SelectStrategy(pair.Key)), pair.Key == _options.Sweep)));

    internal void SelectStrategy(string next)
    {
        if (!Strategies.ContainsKey(next)) return;
        _preferences?.Close();
        if (_options.Sweep != "Line") _options.LastSweep = _options.Sweep;
        _options.Sweep = next;
        OptionsUpdated();
    }

    private void SweepBtn_Click(object sender, RoutedEventArgs e)
    {
        bool line = _options.Sweep == "Line" || _options.Sweep == "Follow" && _mainSweep == 2;
        string resume = _options.LastSweep;
        if (resume == "Follow" && _mainSweep == 2) resume = "Real";
        SelectStrategy(line ? resume : "Line");
    }

    private void TranslateBtn_Click(object sender, RoutedEventArgs e)
    {
        _preferences?.Close();
        if (_options.Translation == "Original") _options.Translation = _options.LastTranslation;
        else
        {
            _options.LastTranslation = _options.Translation;
            _options.Translation = "Original";
        }
        OptionsUpdated();
    }

    private void ModeToggleBtn_Click(object sender, RoutedEventArgs e) =>
        OpenMenu(ModeToggleBtn, false, Layouts.Select<KeyValuePair<string, string>, (string, Action?, bool)>(pair =>
            (pair.Value, (Action?)(() => { _preferences?.Close(); SelectLayout(pair.Key); }), pair.Key == _layout)));

    private void SweepBtn_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ShowStrategies();
    }

    private void Window_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (!_isClickThrough && !e.Handled) ShowMore(true);
    }

    private void MoreBtn_Click(object sender, RoutedEventArgs e) => ShowMore(false);
    private void LockBtn_Click(object sender, RoutedEventArgs e) => LockFromControls();
    private void LockFromControls()
    {
        if (!_isClickThrough) SetLocked(true);
    }

    internal void SetLocked(bool locked)
    {
        if (_options.Locked == locked)
        {
            RefreshClickThrough();
            return;
        }
        _options.Locked = locked;
        // A lock by itself need not move the window or restart the active lyric.
        RefreshClickThrough();
        UpdateButtons();
        EmitConfigChanged();
        OptionsChanged?.Invoke();
    }

    private void SettingsBtn_Click(object sender, RoutedEventArgs e) => OpenSettings();
    internal void ClosePreferences() => _preferences?.Close();
    internal Action? FocusEmbeddedPreferences { get; set; }

    internal void OpenSettings()
    {
        if (_isClickThrough) return;
        if (FocusEmbeddedPreferences is { } focus)
        {
            focus();
            return;
        }
        if (_preferences != null) { _preferences.Activate(); return; }
        _preferences = new DesktopLyricsPreferences(_options, OptionsUpdated) { Owner = this };
        _preferences.Closed += (_, _) => _preferences = null;
        ShowToolbar(false);
        _preferences.Show();
    }

    private void CloseControls()
    {
        if (_menu is { } menu)
        {
            menu.IsHitTestVisible = false;
            menu.IsOpen = false;
        }
        _preferences?.Close();
        ShowToolbar(false);
        if (Mouse.Captured is Thumb grip && Handles.IsAncestorOf(grip)) grip.CancelDrag();
        if (_preview >= 0)
        {
            ResetPreview();
            if (IsVisible) Redraw(false);
        }
    }

    private void ShowToolbar(bool show)
    {
        _hover.Stop();
        if (show && (!IsVisible || _isClickThrough || _dragging)) return;
        HoverFrameBorder.Opacity = show ? 1 : 0;
        ResizeCornerThumb.Opacity = show ? 1 : 0;
        // The floating toolbar has its own HWND. Do not leave an interactive
        // fade-out area over another application after the lyrics are locked.
        ControlBar.PopupAnimation = _isClickThrough ? PopupAnimation.None : PopupAnimation.Fade;
        ControlBar.Child.IsHitTestVisible = !_isClickThrough;
        ControlBar.IsOpen = show;
        if (show) _hover.Start();
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e) => ShowToolbar(true);
    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!ControlBar.IsOpen) return;
        _hover.Stop();
        _hover.Start();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isClickThrough || e.Handled || e.LeftButton != MouseButtonState.Pressed) return;
        if (e.ClickCount == 2) { RestoreMainRequested?.Invoke(); return; }
        _dragging = true;
        ShowToolbar(false);
        try { DragMove(); }
        catch (InvalidOperationException) { }
        finally { EndDrag(); }
    }

    private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isClickThrough) return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            e.Handled = true;
            AdjustFontSize(e.Delta > 0 ? 2 : -2);
        }
        else if (_layout == "Immersive" && _lines.Count > 0)
        {
            e.Handled = true;
            int start = _preview < 0 ? _index : _preview;
            _preview = Math.Clamp(start - Math.Sign(e.Delta), 0, _lines.Count - 1);
            _returnToSong.Stop();
            _returnToSong.Start();
            Redraw(true);
        }
    }

    private void AdjustFontSize(double delta)
    {
        _preferences?.Close();
        Current.FontSize = Math.Clamp(Current.FontSize + delta, 14, 72);
        OptionsUpdated();
    }

    private void FontSmallerBtn_Click(object sender, RoutedEventArgs e) => AdjustFontSize(-2);
    private void FontLargerBtn_Click(object sender, RoutedEventArgs e) => AdjustFontSize(2);
    private void PrevBtn_Click(object sender, RoutedEventArgs e) => PrevRequested?.Invoke();
    private void PlayPauseBtn_Click(object sender, RoutedEventArgs e) => PlayPauseRequested?.Invoke();
    private void NextBtn_Click(object sender, RoutedEventArgs e) => NextRequested?.Invoke();
    private void CloseBtn_Click(object sender, RoutedEventArgs e) => HideRequested?.Invoke();

    private void ResizeThumb_DragStarted(object sender, DragStartedEventArgs e)
    {
        if (_isClickThrough)
        {
            ((Thumb)sender).CancelDrag();
            return;
        }
        _dragging = true;
        ShowToolbar(false);
    }

    private void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e) => EndDrag();

    private void EndDrag()
    {
        _dragging = false;
        if (_isClickThrough) return;
        FitToScreen(true);
        EmitConfigChanged();
        if (IsMouseOver) ShowToolbar(true);
    }

    private void ResizeTopThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_isClickThrough) return;
        double minH = MinHeight;
        double maxH = MaxHeight;
        double nextH = Math.Clamp(Height - e.VerticalChange, minH, maxH);
        double actualDelta = Height - nextH;
        Top += actualDelta;
        Height = nextH;
    }

    private void ResizeRightThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_isClickThrough) return;
        Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, MaxWidth);
    }

    private void ResizeLeftThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_isClickThrough) return;
        double nextW = Math.Clamp(Width - e.HorizontalChange, MinWidth, MaxWidth);
        double actualDelta = Width - nextW;
        Left += actualDelta;
        Width = nextW;
    }

    private void ResizeBottomThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_isClickThrough) return;
        double minH = MinHeight;
        double maxH = MaxHeight;
        Height = Math.Clamp(Height + e.VerticalChange, minH, maxH);
    }

    private void ResizeCornerThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_isClickThrough) return;
        double minH = MinHeight;
        double maxH = MaxHeight;
        Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, MaxWidth);
        Height = Math.Clamp(Height + e.VerticalChange, minH, maxH);
    }
}
