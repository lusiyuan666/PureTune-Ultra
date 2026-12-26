using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CloudLitePlayer.Services;
using Microsoft.Win32;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private bool _choosingLyrics;
    private bool _importingFont;
    private Task<PlayerFont[]>? _fontChoices;
    private DispatcherTimer? _fontSearchTimer;
    private FontFamily? _selectedLyricFont;

    // Keep Display metrics for compact labels. Large Chinese titles need fractional
    // glyph placement even when the window itself is aligned to device pixels.
    private void ApplyPlayerFonts()
    {
        var ui = PlayerFonts.Resolve(_settings.InterfaceFont, out var uiName);
        if (ui == null) ClearValue(FontFamilyProperty);
        else FontFamily = ui;
        InterfaceFontLabel.Text = uiName.Length > 0 ? uiName : "系统默认";

        var lyric = PlayerFonts.Resolve(_settings.LyricsFont, out var lyricName);
        bool follow = _settings.LyricsFont == PlayerFonts.Follow;
        _selectedLyricFont = follow ? FontFamily : lyric;
        LyricsFontLabel.Text = follow ? "跟随界面" : lyricName.Length > 0 ? lyricName
            : _lowDpiText ? "自动 · 思源黑体" : "自动 · 跟随界面";
        LyricsItemsControl.FontFamily = _selectedLyricFont ?? (_lowDpiText ? PlayerFonts.BuiltIn : FontFamily);
        FontSample.FontFamily = LyricsItemsControl.FontFamily;
        if (_desktopLyricsWindow != null) ApplyDesktopFont(_desktopLyricsWindow);
        QueueLyricAlignment();
    }

    internal void ApplyDesktopFont(DesktopLyricsWindow window) => window.SetLyricFont(_selectedLyricFont);

    private async void ChooseFont_Click(object sender, RoutedEventArgs e)
    {
        bool lyrics = sender == ChooseLyricsFont;
        if (_importingFont) return;
        if (FontChooser.Visibility == Visibility.Visible && lyrics == _choosingLyrics)
        {
            FontChooser.Visibility = Visibility.Collapsed;
            return;
        }
        _choosingLyrics = lyrics;
        FontChooser.Visibility = Visibility.Visible;
        FontSearch.Text = "";
        FontChoiceList.ItemsSource = null;
        FontHint.Text = "正在读取字体…";
        try
        {
            await (_fontChoices ??= Task.Run(PlayerFonts.List));
            if (_choosingLyrics != lyrics || FontChooser.Visibility != Visibility.Visible || _isReallyExiting) return;
            FilterFonts();
            if (FontChooser.IsVisible) FontChooser.BringIntoView();
        }
        catch (Exception)
        {
            _fontChoices = null;
            FontHint.Text = "读取字体失败，请检查字体目录后重试。";
        }
    }

    private void FontSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        // Replacing ItemsSource rebuilds the realized choice buttons. Batch
        // intermediate IME edits and fast keystrokes into a single reset.
        if (_fontChoices is not { IsCompletedSuccessfully: true }) return;
        if (_fontSearchTimer == null)
        {
            _fontSearchTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            { Interval = TimeSpan.FromMilliseconds(85) };
            _fontSearchTimer.Tick += (_, _) => FilterFonts();
        }
        _fontSearchTimer.Stop();
        _fontSearchTimer.Start();
    }

    private void FilterFonts()
    {
        _fontSearchTimer?.Stop();
        if (_isReallyExiting || FontChooser.Visibility != Visibility.Visible ||
            _fontChoices is not { IsCompletedSuccessfully: true } choices) return;
        string query = FontSearch.Text.Trim();
        string selected = _choosingLyrics ? _settings.LyricsFont : _settings.InterfaceFont;
        var options = new List<PlayerFont> { new("", _choosingLyrics ? "自动选择" : "系统默认", "") };
        if (_choosingLyrics) options.Add(new(PlayerFonts.Follow, "跟随界面", ""));
        options.AddRange(choices.Result);
        FontChoiceList.ItemsSource = options
            .Where(f => f.Caption.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        f.Id[(f.Id.LastIndexOf('|') + 1)..].Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(f => new { Font = f, Check = selected == f.Id ? "✓" : "" }).ToArray();
        if (FontChoiceList.Items.Count > 0) FontChoiceList.ScrollIntoView(FontChoiceList.Items[0]);
        FontHint.Text = FontChoiceList.Items.Count == 0 ? "没有符合条件的字体。"
            : _choosingLyrics ? "选择歌词字体，主歌词和桌面歌词会一起切换。" : "选择界面字体，列表和标题会一起切换。";
    }

    private void SelectFont_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PlayerFont option } || _importingFont) return;
        if (option.Id is not ("" or PlayerFonts.Follow) && PlayerFonts.Resolve(option.Id, out _) == null)
        {
            FontHint.Text = "该字体已不可用，请选择其他字体。";
            return;
        }
        SetPlayerFont(_choosingLyrics, option.Id);
        FontChooser.Visibility = Visibility.Collapsed;
    }

    internal void SetPlayerFont(bool lyrics, string id)
    {
        if (lyrics) _settings.LyricsFont = id;
        else _settings.InterfaceFont = id;
        ApplyPlayerFonts();
        AppSettingsService.SaveAsync(_settings);
    }

    private void ResetFonts_Click(object sender, RoutedEventArgs e)
    {
        if (_importingFont) return;
        _settings.LyricsFont = "";
        SetPlayerFont(false, "");
        FontChooser.Visibility = Visibility.Collapsed;
    }

    private async void ImportFont_Click(object sender, RoutedEventArgs e)
    {
        if (_importingFont) return;
        var dialog = new OpenFileDialog
        {
            Title = "导入本地字体",
            Filter = "字体文件 (*.ttf;*.otf;*.ttc)|*.ttf;*.otf;*.ttc",
            CheckFileExists = true, Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;
        _importingFont = true;
        ImportFontButton.IsEnabled = false;
        try
        {
            var path = dialog.FileName;
            var result = await Task.Run(() => (Added: PlayerFonts.Import(path), All: PlayerFonts.List()));
            if (_isReallyExiting) return;
            _fontChoices = Task.FromResult(result.All);
            FontSearch.Text = "";
            FilterFonts();
            FontHint.Text = $"已载入 {result.Added.Length} 个字体系列，请在下方选择。";
        }
        catch (InvalidDataException ex) { FontHint.Text = ex.Message; }
        catch (Exception) { FontHint.Text = "导入失败，请检查字体是否损坏及数据目录写入权限。"; }
        finally
        {
            _importingFont = false;
            ImportFontButton.IsEnabled = true;
        }
    }
}
