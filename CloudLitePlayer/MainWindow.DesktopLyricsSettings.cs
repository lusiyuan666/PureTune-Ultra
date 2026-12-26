using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private bool _applyingDesktopEditor;

    private void SyncDesktopControls(bool on, bool locked, bool pass)
    {
        DesktopScreenOutline.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        DesktopScreenActive.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        string status = locked ? "已锁定" : pass ? "鼠标穿透" : "";
        string action = on ? "关闭桌面歌词" : "开启桌面歌词";
        string suffix = status.Length == 0 ? "" : " · " + status;
        MiniDesktopLyricsButton.ToolTip = action + suffix + " · 右键设置";
        AutomationProperties.SetName(MiniDesktopLyricsButton, action);
        AutomationProperties.SetItemStatus(MiniDesktopLyricsButton, (on ? "已开启" : "已关闭") + suffix);
        AutomationProperties.SetHelpText(MiniDesktopLyricsButton, "右键打开桌面歌词设置");
        DesktopEnabled.IsChecked = DesktopLyricsSwitch.IsChecked = on;
        DesktopLocked.IsChecked = locked;
        DesktopPassThrough.IsChecked = locked || pass;
        DesktopPassThrough.IsEnabled = !locked;
        DesktopPassThrough.Opacity = locked ? .55 : 1;
        DesktopPassThrough.ToolTip = locked ? "锁定时自动穿透，解锁后恢复原设置" : "将鼠标操作交给歌词下方的窗口";
        string layout = _settings.DesktopLyrics.Layout;
        DesktopSettingsSummary.Text = DesktopLyricsWindow.LayoutName(
            string.IsNullOrEmpty(layout) ? _settings.DesktopLyricsStyle : layout) + suffix;
        if (DesktopEditorHost.Content != null)
            PanelSubtitle.Text = locked ? "已锁定，鼠标自动穿透，悬停和右键不再弹出菜单"
                : pass ? "鼠标穿透已开启，可在这里关闭" : "更改即时保存，关闭歌词时也可设置";
    }

    private void DesktopLocked_Click(object sender, RoutedEventArgs e) =>
        SetDesktopLocked(DesktopLocked.IsChecked == true);

    private void SetDesktopLocked(bool locked)
    {
        if (_settings.DesktopLyrics.Locked == locked) return;
        if (_desktopLyricsWindow is { } window)
        {
            // Lock lives in the header. Keep the current tab, input focus and scroll offset.
            _applyingDesktopEditor = true;
            try { window.SetLocked(locked); }
            finally { _applyingDesktopEditor = false; }
        }
        else
        {
            _settings.DesktopLyrics.Locked = locked;
            UpdateDesktopLyricsToggleVisual();
            ScheduleDesktopSettingsSave();
        }
    }

    private void DesktopLyricsSettings_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (!IsSurfaceClick(sender, e)) return;
        e.Handled = true;
        DesktopSettingsEntry_Click(sender, e);
    }

    private void DesktopSettingsEntry_Click(object sender, RoutedEventArgs e)
    {
        if (!_isSettingsOpen) SettingsBtn_Click(SettingsBtn, e);
        if (_skinDraft != null || DesktopEditorHost.Content != null) return;
        CancelHotkeyRecording();
        CancelWheelScroll(SettingsScroll);
        OutputDevicePopup.IsOpen = false;
        CloseQualityMenu();
        var window = EnsureDesktopLyricsWindow();
        window.ClosePreferences();
        window.FocusEmbeddedPreferences = FocusDesktopEditor;
        SettingsScroll.Visibility = Visibility.Collapsed;
        DesktopSettingsBody.Visibility = DesktopSettingsBack.Visibility = Visibility.Visible;
        SettingsHeading.Margin = new Thickness(42, 0, 42, 0);
        SettingsCard.VerticalAlignment = VerticalAlignment.Stretch;
        PanelTitle.Text = "桌面歌词";
        LoadDesktopEditor(0);
        UpdateDesktopLyricsToggleVisual();
        SyncUsageMeter();
        DesktopSettingsBack.Focus();
    }

    private void FocusDesktopEditor()
    {
        if (PlaybackVisualsSuspended) RestoreFromTray();
        if (!_isSettingsOpen) DesktopSettingsEntry_Click(DesktopSettingsEntry, new RoutedEventArgs());
        Activate();
        DesktopSettingsBack.Focus();
    }

    private void LoadDesktopEditor(int section)
    {
        // The floating toolbar can change the same options. Refresh only in that
        // direction so a slider in the embedded editor keeps its mouse capture.
        if (DesktopEditorHost.Content is DesktopLyricsEditor old) CancelWheelScroll(old.Scroller);
        var editor = new DesktopLyricsEditor(_settings.DesktopLyrics, ApplyDesktopEditor, embedded: true);
        DesktopEditorHost.Content = editor;
        editor.Section = section;
    }

    private void ApplyDesktopEditor()
    {
        _applyingDesktopEditor = true;
        try { EnsureDesktopLyricsWindow().OptionsUpdated(); }
        finally { _applyingDesktopEditor = false; }
    }

    private void DesktopSettingsBack_Click(object sender, RoutedEventArgs e)
    {
        LeaveDesktopEditor();
        SyncUsageMeter();
        DesktopSettingsEntry.Focus();
    }

    private void LeaveDesktopEditor()
    {
        if (DesktopEditorHost.Content is not DesktopLyricsEditor editor) return;
        if (_desktopLyricsWindow != null) _desktopLyricsWindow.FocusEmbeddedPreferences = null;
        CancelWheelScroll(editor.Scroller);
        DesktopEditorHost.Content = null;
        DesktopSettingsBody.Visibility = DesktopSettingsBack.Visibility = Visibility.Collapsed;
        SettingsHeading.Margin = new Thickness(0, 0, 42, 0);
        BeginPanel(false);
    }
}
