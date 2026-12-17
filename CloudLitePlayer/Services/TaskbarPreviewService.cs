using System.Windows;
using System.Windows.Media;
using System.Windows.Shell;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

/// <summary>保留缩略图播放按钮，让 Windows 按实际窗口合成任务栏和 Alt+Tab 预览。</summary>
internal sealed class TaskbarPreviewService : IDisposable
{
    private readonly Window _window;
    private readonly MinimizedTrackPreview _preview;
    private readonly TaskbarItemInfo _itemInfo;
    private readonly ThumbButtonInfo _previous;
    private readonly ThumbButtonInfo _playPause;
    private readonly ThumbButtonInfo _next;
    private readonly ImageSource _playIcon;
    private readonly ImageSource _pauseIcon;
    private bool _disposed;

    public TaskbarPreviewService(Window window, Action previous, Action playPause, Action next)
    {
        _window = window;
        _preview = new(window);
        _playIcon = CreateButtonImage("IconPlayGeometry");
        _pauseIcon = CreateButtonImage("IconPauseGeometry");
        _previous = CreateButton("上一首", CreateButtonImage("IconPrevGeometry"), previous);
        _playPause = CreateButton("播放", _playIcon, playPause);
        _next = CreateButton("下一首", CreateButtonImage("IconNextGeometry"), next);
        _itemInfo = new TaskbarItemInfo
        {
            Description = "PureTune · 尚未播放歌曲",
            ThumbButtonInfos = new ThumbButtonInfoCollection { _previous, _playPause, _next }
        };
        window.TaskbarItemInfo = _itemInfo;
        window.Closed += OnClosed;
    }

    private static ThumbButtonInfo CreateButton(string description, ImageSource image, Action action)
    {
        var button = new ThumbButtonInfo
        {
            Description = description,
            ImageSource = image,
            IsEnabled = false,
            // 连续切歌时保持预览展开，也不激活主窗口。
            DismissWhenClicked = false
        };
        button.Click += (_, _) => action();
        return button;
    }

    private ImageSource CreateButtonImage(string resourceKey)
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            // 固定深色底使图标在 Windows 的浅色、深色任务栏上都清晰可见。
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(36, 36, 44)), null,
                new Rect(0, 0, 28, 28), 5, 5);
            if (_window.TryFindResource(resourceKey) is Geometry geometry)
            {
                dc.PushTransform(new TranslateTransform(4, 4));
                dc.PushTransform(new ScaleTransform(20.0 / 24, 20.0 / 24));
                dc.DrawGeometry(Brushes.White, null, geometry);
                dc.Pop();
                dc.Pop();
            }
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    public void SetTrack(TrackItem? track)
    {
        if (_disposed) return;
        _itemInfo.Description = track == null ? BuildInfo.Product : $"{track.Name} — {track.Artists} | {BuildInfo.Product}";
        _previous.IsEnabled = _playPause.IsEnabled = _next.IsEnabled = track != null;
        _preview.Change(track?.Name ?? "未播放音乐", track?.Artists ?? "");
    }

    public void SetArtwork(byte[] jpeg) => _preview.SetArtwork(jpeg);

    public void SetPlaying(bool playing)
    {
        if (_disposed) return;
        _playPause.Description = playing ? "暂停" : "播放";
        _playPause.ImageSource = playing ? _pauseIcon : _playIcon;
    }

    private void OnClosed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _preview.Dispose();
        _window.Closed -= OnClosed;
        if (ReferenceEquals(_window.TaskbarItemInfo, _itemInfo)) _window.TaskbarItemInfo = null;
    }
}
