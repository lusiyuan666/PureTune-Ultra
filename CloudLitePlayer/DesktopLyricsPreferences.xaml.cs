using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class DesktopLyricsPreferences : Window
{
    internal DesktopLyricsEditor Editor { get; }

    public DesktopLyricsPreferences(DesktopLyricsOptions options, Action changed)
    {
        InitializeComponent();
        EditorHost.Content = Editor = new DesktopLyricsEditor(options, changed);
        // A window may be dragged between monitors with different work areas.
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(() => FitWindow(false));
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (Application.Current?.MainWindow is Window main) FontFamily = main.FontFamily;
        FitWindow(true);
    }

    private void FitWindow(bool opening)
    {
        if (!IsLoaded || WindowState != WindowState.Normal) return;
        var handle = new WindowInteropHelper(this).Handle;
        if (!AppSettingsService.TryGetMonitorWorkAreaPixels(handle, out int x, out int y, out int w, out int h)) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var area = new Rect(x / dpi.DpiScaleX, y / dpi.DpiScaleY, w / dpi.DpiScaleX, h / dpi.DpiScaleY);
        MaxHeight = Math.Max(MinHeight, area.Height - 12);
        MaxWidth = Math.Clamp(area.Width - 12, MinWidth, 680);
        if (opening && Owner is DesktopLyricsWindow owner)
        {
            // Keep the live lyrics in sight while adjusting the controls.
            if (owner.Top - Height - 8 >= area.Top) Top = owner.Top - Height - 8;
            else if (owner.Top + owner.ActualHeight + Height + 8 <= area.Bottom)
                Top = owner.Top + owner.ActualHeight + 8;
            else if (owner.Left - Width - 8 >= area.Left) Left = owner.Left - Width - 8;
            else if (owner.Left + owner.ActualWidth + Width + 8 <= area.Right)
                Left = owner.Left + owner.ActualWidth + 8;
        }
        Left = Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - Width));
        Top = Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - Height));
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }
}
