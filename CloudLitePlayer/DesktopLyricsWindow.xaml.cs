using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class DesktopLyricsWindow : Window
{
    public sealed record DesktopLyricsConfig(
        string Style,
        double ClassicFontSize,
        double ImmersiveFontSize,
        double Opacity,
        double ClassicWidth,
        double ClassicHeight,
        double ImmersiveWidth,
        double ImmersiveHeight,
        double Left,
        double Top);

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int SWP_NOMOVE = 0x0002;
    private const int SWP_NOSIZE = 0x0001;
    private const int SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    static DesktopLyricsWindow()
    {
        Ease.Freeze();
        Accent.Freeze();
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetLong64(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetLong32(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetLong64(IntPtr window, int index, IntPtr value);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetLong32(IntPtr window, int index, int value);

    private static IntPtr GetWindowLongPtr(IntPtr window, int index) =>
        IntPtr.Size == 8 ? GetLong64(window, index) : new IntPtr(GetLong32(window, index));

    public event Action? PrevRequested;
    public event Action? PlayPauseRequested;
    public event Action? NextRequested;
    public event Action? RestoreMainRequested;
    public event Action? HideRequested;
    public event Action<DesktopLyricsConfig>? ConfigChanged;
    public event Action? OptionsChanged;

    private static readonly Dictionary<string, string> Layouts = new()
    {
        ["Single"] = "极简单行", ["Double"] = "上下双行", ["Alternate"] = "交替双行",
        ["Classic"] = "原文与译文", ["Immersive"] = "沉浸滚动", ["Game"] = "游戏静态"
    };
    internal static string LayoutName(string layout) => Layouts.GetValueOrDefault(layout, "极简单行");
    private DesktopLyricsOptions _options = new();
    private string _layout = "Single";
    private DesktopLyricsBounds Current => _options.Bounds[_layout];
    private bool _clickThroughPreference, _isClickThrough, _dragging;
    private FontFamily? _fontOverride, _selectedFont;
    private Color? _albumColor;
    private int _mainSweep;
    private DesktopLyricHighlights? _hdr;

    public DesktopLyricsWindow()
    {
        InitializeComponent();
        EnsureBounds();
        ConfigureToolbar();
        UpdateAppearance();
        SourceInitialized += (_, _) =>
        {
            ApplyWin32ExStyles();
            FitToScreen(false);
            EnsureTopmostNoActivate();
            UpdateAppearance();
        };
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!_dragging && IsVisible) FitToScreen(false);
            UpdateAppearance();
        });
        IsVisibleChanged += (_, _) =>
        {
            UpdateUnlockWatch();
            if (!IsVisible)
            {
                StopFrames();
                CloseControls();
                ResetPreview();
            }
            else
            {
                Redraw(false);
                UpdateFrames();
            }
        };
        Closed += (_, _) =>
        {
            StopUnlockWatch();
            StopFrames();
            CloseControls();
            ResetPreview();
            _hdr?.Dispose();
            _hdr = null;
        };
    }

    public void ApplyOptions(DesktopLyricsOptions options)
    {
        _options = options;
        _options.Normalize();
        EnsureBounds();
        RefreshClickThrough();
    }

    private void EnsureBounds()
    {
        void Add(string key, double w, double h, double size)
        {
            if (!_options.Bounds.TryGetValue(key, out var b) || b == null)
                _options.Bounds[key] = b = new();
            b.Width = double.IsFinite(b.Width) && b.Width > 0 ? Math.Clamp(b.Width, MinWidth, MaxWidth) : w;
            b.Height = double.IsFinite(b.Height) && b.Height > 0 ? Math.Clamp(b.Height, 50, MaxHeight) : h;
            b.FontSize = double.IsFinite(b.FontSize) && b.FontSize > 0 ? Math.Clamp(b.FontSize, 14, 72) : size;
            if (!double.IsFinite(b.Left ?? double.NaN) || !double.IsFinite(b.Top ?? double.NaN))
                b.Left = b.Top = null;
        }
        Add("Single", 800, 76, 30);
        Add("Game", 800, 70, 26);
        Add("Double", 800, 124, 30);
        Add("Alternate", 800, 128, 30);
        Add("Classic", 740, 152, 26);
        Add("Immersive", 460, 360, 22);
    }

    public void ApplySavedConfig(
        string style,
        double classicFontSize,
        double immersiveFontSize,
        double opacity,
        double classicWidth,
        double classicHeight,
        double immersiveWidth,
        double immersiveHeight,
        double? left,
        double? top,
        bool showTranslation,
        bool clickThrough)
    {
        // Import 1.2.65 values once. A temporarily hidden window can be shown many times.
        if (string.IsNullOrEmpty(_options.Layout))
        {
            _options.Layout = Layouts.ContainsKey(style ?? "") ? style! : "Single";
            _options.Opacity = Math.Clamp(opacity, .2, 1);
            if (!showTranslation && _options.Layout is "Classic" or "Immersive") _options.Translation = "Original";
            _options.Bounds["Classic"] = new() { Width = classicWidth, Height = classicHeight, FontSize = classicFontSize };
            _options.Bounds["Immersive"] = new() { Width = immersiveWidth, Height = immersiveHeight, FontSize = immersiveFontSize };
            var active = _options.Bounds[_options.Layout];
            (active.Left, active.Top) = (left, top);
            active.Alignment = _options.Alignment;
            EnsureBounds();
        }
        _layout = _options.Layout;
        ApplyWindowBounds();
        UpdateAppearance();
        SetClickThrough(clickThrough);
    }

    private void ApplyWindowBounds()
    {
        var b = Current;
        SetMinimumHeight();
        var wa = SystemParameters.WorkArea;
        Width = Math.Min(b.Width, Math.Max(MinWidth, wa.Width));
        Height = Math.Clamp(b.Height, MinHeight, Math.Max(MinHeight, wa.Height));
        bool side = _layout == "Immersive";
        Left = b.Left ?? (side ? wa.Right - Width - 28 : wa.Left + (wa.Width - Width) / 2);
        Top = b.Top ?? (side ? wa.Top + (wa.Height - Height) / 2 : wa.Bottom - Height - 36);
        FitToScreen(false);
    }

    private void SetMinimumHeight()
    {
        var lines = _layout switch
        {
            "Single" or "Game" => 1, "Double" or "Alternate" => 2, "Immersive" => 3,
            _ => _options.Translation switch { "Only" or "Original" => 1, "All" => 3, _ => 2 }
        };
        MinHeight = Math.Max(_layout == "Immersive" ? 180 : 50,
            Math.Ceiling((Current.FontSize * 1.55 + _options.Outline * 2 + 4) * lines + 6));
    }

    internal void EnsureOnScreen() => FitToScreen(false);

    private void FitToScreen(bool allowSnap)
    {
        var handle = new WindowInteropHelper(this).Handle;
        Rect wa = SystemParameters.WorkArea;
        if (AppSettingsService.TryGetMonitorWorkAreaPixels(handle, out int x, out int y, out int w, out int h))
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            wa = new Rect(x / dpi.DpiScaleX, y / dpi.DpiScaleY, w / dpi.DpiScaleX, h / dpi.DpiScaleY);
        }
        else if (SystemParameters.VirtualScreenWidth > wa.Width || SystemParameters.VirtualScreenHeight > wa.Height)
        {
            wa = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        }
        Width = Math.Min(Width, wa.Width);
        Height = Math.Min(Height, wa.Height);
        bool snap = allowSnap && _options.Snap && !Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        double Place(double p, double start, double end)
        {
            end = Math.Max(start, end);
            if (snap)
            {
                if (Math.Abs(start - p) <= 12) return start;
                if (Math.Abs(end - p) <= 12) return end;
                if (Math.Abs((start + end) / 2 - p) <= 12) return (start + end) / 2;
            }
            return Math.Clamp(p, start, end);
        }
        Left = Place(Left, wa.Left, wa.Right - Width);
        Top = Place(Top, wa.Top, wa.Bottom - Height);
    }

    private void RememberBounds()
    {
        if (_beforeFullscreen != null) return;
        var b = Current;
        (b.Left, b.Top, b.Width, b.Height, b.Alignment) = (Left, Top, Width, Height, _options.Alignment);
    }

    private void EmitConfigChanged()
    {
        RememberBounds();
        var c = _options.Bounds["Classic"];
        var i = _options.Bounds["Immersive"];
        ConfigChanged?.Invoke(new(_layout, c.FontSize, i.FontSize, _options.Opacity, c.Width,
            c.Height, i.Width, i.Height, _beforeFullscreen?.Bounds.Left ?? Left, _beforeFullscreen?.Bounds.Top ?? Top));
    }

    internal void SelectLayout(string layout)
    {
        if (!Layouts.ContainsKey(layout) || _layout == layout) return;
        _options.Layout = layout;
        OptionsUpdated();
    }

    internal void OptionsUpdated()
    {
        RefreshClickThrough();
        if (_layout != _options.Layout)
        {
            RestoreOverlayPosition();
            RememberBounds();
            ResetPreview();
            _layout = _options.Layout;
            if (_layout == "Game") _clock.Stop();
            _options.Alignment = Current.Alignment is "Left" or "Center" or "Right" or "Alternate"
                ? Current.Alignment : (_layout == "Alternate" ? "Alternate" : "Center");
            ApplyWindowBounds();
        }
        else
        {
            SetMinimumHeight();
            FitToScreen(false);
        }
        UpdateAppearance();
        EmitConfigChanged();
        OptionsChanged?.Invoke();
    }

    internal void SetLyricFont(FontFamily? selected)
    {
        _fontOverride = selected;
        UpdateAppearance();
    }

    internal void SetMainSweepMode(int mode)
    {
        _mainSweep = mode;
        UpdateButtons();
    }

    public void SetAlbumColor(Color? color)
    {
        if (_albumColor == color) return;
        _albumColor = color;
        if (_options.Theme == "Album") UpdateAppearance();
    }

    private IntPtr _gameTarget;
    private const long NoGameActivation = 0x08000000; // WS_EX_NOACTIVATE

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

    private bool NeedsOverlayRaise(IntPtr foreground)
    {
        const int topmost = 0x00000008; // WS_EX_TOPMOST
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return false;
        // WPF's Topmost property may still be true after a native Z-order change.
        long styles = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        const long required = WS_EX_TRANSPARENT | NoGameActivation;
        if (_isClickThrough && (styles & required) != required) ApplyWin32ExStyles();
        if ((styles & topmost) == 0) return true;
        if ((GetWindowLongPtr(foreground, GWL_EXSTYLE).ToInt64() & topmost) == 0) return false;
        const uint previous = 3; // GW_HWNDPREV in the topmost band.
        for (int i = 0; i < 64 && hwnd != IntPtr.Zero; i++)
        {
            hwnd = GetWindow(hwnd, previous);
            if (hwnd == foreground) return true;
        }
        return false;
    }

    internal void SetGameOverlay(IntPtr foreground, bool pinned, bool clickThrough)
    {
        PlaceGameOverlay(foreground);
        if (foreground == _gameTarget)
        {
            if (_clickThroughPreference != clickThrough) SetClickThrough(clickThrough);
            // A game can promote its existing HWND after its intro. Reassert only
            // if it has actually covered us, never on every playback tick.
            if (foreground == IntPtr.Zero) return;
            if (!Topmost) ApplyPin(true);
            else if (NeedsOverlayRaise(foreground)) EnsureTopmostNoActivate();
            return;
        }
        _gameTarget = foreground;
        bool active = foreground != IntPtr.Zero;
        SetClickThrough(clickThrough);
        ApplyWin32ExStyles(); // The game override may change while already locked.
        ApplyPin(active || pinned);
    }

    public void SetClickThrough(bool enabled)
    {
        _clickThroughPreference = enabled;
        RefreshClickThrough();
    }

    private void RefreshClickThrough()
    {
        // The lock and the game overlay are independent overrides. Never save
        // either as the user's mouse preference or undo the other on release.
        bool passThrough = _clickThroughPreference || _options.Locked || _gameTarget != IntPtr.Zero;
        UpdateUnlockWatch();
        if (_isClickThrough == passThrough) return;
        _isClickThrough = passThrough;
        if (passThrough) CloseControls();
        IsHitTestVisible = !passThrough;
        Handles.Visibility = passThrough ? Visibility.Collapsed : Visibility.Visible;
        ApplyWin32ExStyles();
    }

    private void ApplyWin32ExStyles()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        exStyle |= WS_EX_TOOLWINDOW;
        if (_gameTarget != IntPtr.Zero) exStyle |= NoGameActivation;
        else exStyle &= ~NoGameActivation;
        if (_isClickThrough)
            exStyle |= WS_EX_TRANSPARENT;
        else
            exStyle &= ~WS_EX_TRANSPARENT;
        if (IntPtr.Size == 8) SetLong64(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
        else SetLong32(hwnd, GWL_EXSTYLE, unchecked((int)exStyle));
        const uint noZOrder = 4, frameChanged = 0x20;
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | noZOrder | frameChanged);
    }

    public event Action? PinRequested;
    private void PinButton_Click(object sender, RoutedEventArgs e) => PinRequested?.Invoke();

    public void ApplyPin(bool pinned)
    {
        Topmost = pinned;
        PinGlyph.Fill = pinned ? System.Windows.Media.Brushes.White : System.Windows.Media.Brushes.Transparent;
        PinButton.ToolTip = pinned ? "取消置顶" : "置顶桌面歌词";
        if (pinned) EnsureTopmostNoActivate();
    }

    public void EnsureTopmostNoActivate()
    {
        if (!Topmost) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public void SetPlayState(bool isPlaying)
    {
        var iconKey = isPlaying ? "IconPauseGeometry" : "IconPlayGeometry";
        if (TryFindResource(iconKey) is Geometry geom)
        {
            DeskPlayPauseIcon.Data = geom;
            DeskPlayPauseIcon.Margin = isPlaying ? new Thickness(0) : new Thickness(1.5, 0, 0, 0);
        }
    }

}
