using System.Windows.Controls;
using System.Windows;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private MusicSource _qualityPopupSource = MusicSource.Netease;

    private AudioQuality GetPreferredQuality(MusicSource source)
    {
        if (source == MusicSource.Local) return AudioQuality.Standard;
        var q = source == MusicSource.QQ ? _settings.QQQuality : _settings.Quality;
        if (source == MusicSource.QQ && q is AudioQuality.Higher or AudioQuality.Sky or AudioQuality.Dolby)
            return AudioQuality.ExHigh;
        return Enum.IsDefined(q) ? q : AudioQuality.ExHigh;
    }

    private static string QualitySymbol(AudioQuality quality, MusicSource source) => quality switch
    {
        AudioQuality.Standard => "标准",
        AudioQuality.Higher when source == MusicSource.Netease => "较高",
        AudioQuality.ExHigh or AudioQuality.Higher => "HQ",
        AudioQuality.Lossless => "SQ",
        AudioQuality.HiRes => "Hi-Res",
        AudioQuality.Spatial => source == MusicSource.QQ ? "全景" : "臻音",
        AudioQuality.Sky => "环绕",
        AudioQuality.Dolby => "全景",
        AudioQuality.Master => "母带",
        _ => "音质"
    };

    private string QualityStatus(MusicSource source)
    {
        var song = _player.CurrentTrack;
        if (song == null || song.Source != source) return "";
        if (song.IsLocal) return "本地音乐 · 原文件音质";
        if (_actualQualityTrackId != song.Id || _qualityCloud != (song.CloudSongId, song.CloudOwnerId) || _actualQualitySource != source || _actualTrackQuality is not { } quality)
            return "实际音质待音源确认";
        var status = $"实际播放 · {PlatformName(_playingSource)} · {quality.ToDisplayName(_playingSource)}";
        if (_playingSource != source) return status + "\n原音源不可用，已切换平台";
        if (quality == GetPreferredQuality(source)) return status;
        return status + (_qualityChangeCts != null ? "\n正在切换音质" :
            "\n实际与首选不同，可能受曲目、账号权限或解码支持限制");
    }

    private void UpdateQualityBadgeTexts()
    {
        var song = _player.CurrentTrack;
        var source = song?.Source ?? _activeSource;
        bool local = song?.IsLocal == true;
        var quality = GetPreferredQuality(source);
        string actual = QualityStatus(source);
        string tip = local ? "本地音乐 · 按原文件音质播放" :
            $"{PlatformName(source)} · 已选 {quality.ToDisplayName(source)}" +
            (actual.Length == 0 ? "" : "\n" + actual) + "\n点击切换音质";
        var confirmed = song != null && _actualQualityTrackId == song.Id && _qualityCloud == (song.CloudSongId, song.CloudOwnerId) && _actualQualitySource == source && _actualTrackQuality.HasValue;
        MiniQualityMark.Content = BigQualityMark.Content = local ? "原音" :
            confirmed ? QualitySymbol(_actualTrackQuality!.Value, _playingSource) : QualitySymbol(quality, source);
        BigQualityBadge.ToolTip = MiniQualityBadge.ToolTip = tip;
        System.Windows.Automation.AutomationProperties.SetName(BigQualityBadge, tip);
        System.Windows.Automation.AutomationProperties.SetName(MiniQualityBadge, tip);
        if (QualityPopup.IsOpen) UpdateQualityPopupForSource(_qualityPopupSource);
        RefreshQualitySettings();
    }

    private void QualityBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button target) return;
        bool close = QualityPopup.IsOpen && QualityPopup.PlacementTarget == target;
        ClosePlayerFlyouts();
        if (close) return;
        if (_player.CurrentTrack?.IsLocal == true)
        {
            ShowToast("本地音乐按原文件音质播放");
            return;
        }
        _qualityPopupSource = _player.CurrentTrack?.Source ?? _activeSource;
        QualityPopup.PlacementTarget = target;
        QualityPopup.Placement = System.Windows.Controls.Primitives.PlacementMode.Top;
        var p = target.TranslatePoint(new Point(), RootGrid);
        double left = Math.Clamp(p.X + (target.ActualWidth - QualityCard.Width)/2,
            6, Math.Max(6, RootGrid.ActualWidth - QualityCard.Width - 6));
        QualityPopup.HorizontalOffset = left - p.X;
        QualityPopup.VerticalOffset = -8;
        UpdateQualityPopupForSource(_qualityPopupSource);
        QualityPopup.IsOpen = true;
    }
}
