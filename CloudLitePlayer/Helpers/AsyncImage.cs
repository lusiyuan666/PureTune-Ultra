using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Helpers;

/// <summary>
/// Attached property that loads artwork through our fast pooled + disk-cached ImageCacheService
/// instead of WPF's slow WinINet URL loader, with automatic cancellation on virtualized item recycling
/// and frame-paced UI texture commits (max 3 covers/frame).
/// </summary>
public static class AsyncImage
{
    public static ImageCacheService? CacheService { get; set; }

    private static readonly DoubleAnimation SharedFadeInAnim = CreateFrozenFadeIn();

    // 按帧分批提交封面到 UI 树，避免 20~40 张图同一帧集中上传 GPU 纹理引发瞬时掉帧
    private const int MaxCommitsPerFrame = 3;
    private static readonly Queue<(FrameworkElement Img, string Url, int Size, BitmapImage Bmp)> PendingCommits = new();
    private static bool _drainScheduled;
    private static TimeSpan? _lastCommitFrame;

    private static DoubleAnimation CreateFrozenFadeIn()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        var anim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
        anim.Freeze();
        return anim;
    }

    public static readonly DependencyProperty UrlProperty =
        DependencyProperty.RegisterAttached(
            "Url",
            typeof(string),
            typeof(AsyncImage),
            new PropertyMetadata(null, OnUrlChanged));

    public static readonly DependencyProperty DecodeSizeProperty =
        DependencyProperty.RegisterAttached(
            "DecodeSize",
            typeof(int),
            typeof(AsyncImage),
            new PropertyMetadata(80, OnDecodeSizeChanged));

    private static void OnDecodeSizeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement img && img is Image or Border && !string.IsNullOrWhiteSpace(GetUrl(img)))
        {
            LoadImageForElement(img, GetUrl(img));
        }
    }

    private static readonly DependencyProperty ActiveCtsProperty =
        DependencyProperty.RegisterAttached(
            "ActiveCts",
            typeof(CancellationTokenSource),
            typeof(AsyncImage),
            new PropertyMetadata(null));

    public static string? GetUrl(DependencyObject obj) => (string?)obj.GetValue(UrlProperty);
    public static void SetUrl(DependencyObject obj, string? value) => obj.SetValue(UrlProperty, value);

    public static int GetDecodeSize(DependencyObject obj) => (int)obj.GetValue(DecodeSizeProperty);
    public static void SetDecodeSize(DependencyObject obj, int value) => obj.SetValue(DecodeSizeProperty, value);

    private static void OnUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement img || img is not (Image or Border))
            return;
        img.Loaded -= ArtworkLoaded;
        img.Unloaded -= ArtworkUnloaded;
        img.Loaded += ArtworkLoaded;
        img.Unloaded += ArtworkUnloaded;
        if (img.IsLoaded) Mounted.Add(img);
        LoadImageForElement(img, e.NewValue as string);
    }

    // Recycled rows have a fixed artwork slot. Repainting a brush does not
    // invalidate the row's measured size as changing Image.Source would.
    private static ImageSource? Current(FrameworkElement view) => view is Image image
        ? image.Source : ((view as Border)?.Background as ImageBrush)?.ImageSource;

    private static void Paint(FrameworkElement view, BitmapImage? bitmap)
    {
        if (view is Image image) { image.Source = bitmap; return; }
        if (view is not Border slot) return;
        if (bitmap == null) { slot.Background = null; return; }
        var brush = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
        brush.Freeze();
        slot.Background = brush;
    }

    private static bool InViewport(FrameworkElement view)
    {
        if (!view.IsVisible) return false;
        for (DependencyObject? p = view; p != null; p = VisualTreeHelper.GetParent(p))
        {
            if (p is not ScrollViewer scroll) continue;
            var bounds = view.TransformToAncestor(scroll).TransformBounds(new Rect(view.RenderSize));
            return bounds.IntersectsWith(new Rect(scroll.RenderSize));
        }
        return true;
    }

    // Only re-evaluate mounted artwork after a monitor transition has settled.
    private static readonly HashSet<FrameworkElement> Mounted = [];
    private static bool _suspended;
    private static readonly DependencyProperty Deferred = DependencyProperty.RegisterAttached(
        "Deferred", typeof(bool), typeof(AsyncImage), new PropertyMetadata(false));

    // The LRU isn't the only bitmap owner. A hidden card can still hold a
    // decoded cover through its brush, or be waiting for a frame that never
    // arrives while minimized. Retain only the binding and the requested size.
    internal static long SuspendArtwork(bool deep)
    {
        _suspended = true;
        ++_resumeGeneration;
        if (_drainScheduled)
        {
            CompositionTarget.Rendering -= DrainPendingCommits;
            _drainScheduled = false;
        }
        while (PendingCommits.TryDequeue(out var item))
            if (GetUrl(item.Img) == item.Url) Defer(item.Img);

        long released = 0;
        foreach (var view in Mounted.ToArray())
        {
            var bitmap = Current(view) as BitmapSource;
            if (!deep && bitmap is { PixelWidth: <= 128, PixelHeight: <= 128 }) continue;
            if (bitmap != null) released += 4L * bitmap.PixelWidth * bitmap.PixelHeight;
            Defer(view);
        }
        return released;
    }

    private static int _resumeGeneration;
    internal static void ResumeArtwork()
    {
        if (!_suspended) return;
        _suspended = false;
        int epoch = ++_resumeGeneration;
        var pending = Mounted.Where(view => view.IsVisible && (bool)view.GetValue(Deferred))
            .OrderByDescending(InViewport).ToArray();
        int cursor = 0;
        // Re-check visibility and URL at dispatch time: rows may be recycled
        // or the player may be minimized again before the next batch.
        void RestoreBatch()
        {
            if (epoch != _resumeGeneration || _suspended) return;
            int end = Math.Min(cursor + 8, pending.Length);
            while (cursor < end) TryResume(pending[cursor++]);
            if (cursor < pending.Length)
                pending[cursor].Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, RestoreBatch);
        }
        RestoreBatch();
    }

    private static void Defer(FrameworkElement view)
    {
        if (view.GetValue(ActiveCtsProperty) is CancellationTokenSource pending) pending.Cancel();
        if (Current(view) != null) Paint(view, null);
        if ((bool)view.GetValue(Deferred) || string.IsNullOrWhiteSpace(GetUrl(view))) return;
        view.SetValue(Deferred, true);
        view.IsVisibleChanged += VisibilityChanged;
    }

    private static void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is true) TryResume((FrameworkElement)sender);
    }

    private static void TryResume(FrameworkElement view)
    {
        if (!_suspended && view.IsLoaded && view.IsVisible && (bool)view.GetValue(Deferred))
            LoadImageForElement(view, GetUrl(view));
    }

    private static int _generation;
    private static void ArtworkLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement view && Mounted.Add(view))
        {
            TryResume(view);
            Upgrade(view);
        }
    }
    private static void ArtworkUnloaded(object sender, RoutedEventArgs args)
    {
        var view = (FrameworkElement)sender;
        Mounted.Remove(view);
        // Recycled rows may be reattached on the next foreground frame.
        // Keep their matching brush so the artwork doesn't blink while scrolling.
        if (_suspended) Defer(view);
    }
    public static async void MonitorChanged()
    {
        int epoch = ++_generation;
        await Task.Delay(240);
        if (epoch != _generation) return;
        foreach (var view in Mounted.ToArray()) Upgrade(view);
    }
    private static void Upgrade(FrameworkElement view)
    {
        if (!view.IsVisible || Current(view) is not BitmapSource bmp || !InViewport(view)) return;
        int size = DecodeTarget(view);
        if (size > GetDecodeSize(view) && bmp.PixelWidth + 4 < size && view.GetValue(ActiveCtsProperty) == null)
            LoadImageForElement(view, GetUrl(view), true);
    }
    internal static int ScaleSize(int baseline, double width, double dpi) =>
        baseline is <= 0 or >= 400 || width <= 0 ? baseline :
        Math.Max(baseline, (int)Math.Min(400, Math.Ceiling(Math.Min(width, baseline) * dpi / 8) * 8));
    private static int DecodeTarget(FrameworkElement view) =>
        ScaleSize(GetDecodeSize(view), view.ActualWidth > 0 ? view.ActualWidth :
            double.IsFinite(view.Width) ? view.Width : 0, VisualTreeHelper.GetDpi(view).DpiScaleX);

    private static readonly DependencyProperty Requested = DependencyProperty.RegisterAttached("Requested", typeof(int), typeof(AsyncImage));
    private static async void LoadImageForElement(FrameworkElement img, string? url, bool upgrade = false)
    {
        if (CacheService == null)
            return;

        if (_suspended && !string.IsNullOrWhiteSpace(url))
        {
            Defer(img);
            return;
        }
        if ((bool)img.GetValue(Deferred))
        {
            img.ClearValue(Deferred);
            img.IsVisibleChanged -= VisibilityChanged;
        }

        // Cancel any previous in-flight load for this recycled Image control
        if (img.GetValue(ActiveCtsProperty) is CancellationTokenSource oldCts)
        {
            oldCts.Cancel();
            oldCts.Dispose();
            img.SetValue(ActiveCtsProperty, null);
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            Paint(img, null);
            return;
        }

        int size = DecodeTarget(img);
        img.SetValue(Requested, size);

        // 0ms synchronous RAM cache hit
        var cached = CacheService.TryGetCached(url, size);
        if (cached != null)
        {
            img.BeginAnimation(UIElement.OpacityProperty, null);
            img.Opacity = 1.0;
            if (!ReferenceEquals(Current(img), cached)) Paint(img, cached);
            return;
        }

        if (!upgrade) Paint(img, null);

        var cts = new CancellationTokenSource();
        img.SetValue(ActiveCtsProperty, cts);

        try
        {
            var bmp = await CacheService.GetImageAsync(url, size, cts.Token);
            if (cts.IsCancellationRequested || GetUrl(img) != url) return;
            if (_suspended) { Defer(img); return; }
            if (!cts.IsCancellationRequested && bmp != null && GetUrl(img) == url && (int)img.GetValue(Requested) == size)
            {
                EnqueueCommit(img, url, size, bmp);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(img.GetValue(ActiveCtsProperty), cts))
                img.SetValue(ActiveCtsProperty, null);
            cts.Dispose();
        }
    }

    private static void EnqueueCommit(FrameworkElement img, string url, int size, BitmapImage bmp)
    {
        PendingCommits.Enqueue((img, url, size, bmp));
        if (_drainScheduled)
            return;

        _drainScheduled = true;
        CompositionTarget.Rendering += DrainPendingCommits;
    }

    private static void DrainPendingCommits(object? sender, EventArgs e)
    {
        var frame = ((RenderingEventArgs)e).RenderingTime;
        if (_lastCommitFrame == frame) return;
        _lastCommitFrame = frame;
        int committed = 0;
        int remainingChecks = MaxCommitsPerFrame * 4;
        while (PendingCommits.Count > 0 && committed < MaxCommitsPerFrame && remainingChecks-- > 0)
        {
            var (img, url, size, bmp) = PendingCommits.Dequeue();

            // 已被虚拟化回收或已切换 URL/不可见的控件直接跳过，0ms 省去无效 GPU 纹理上传
            if ((bool)img.GetValue(Deferred) || GetUrl(img) != url ||
                (int)img.GetValue(Requested) != size || ReferenceEquals(Current(img), bmp))
                continue;

            bool first = Current(img) == null;
            Paint(img, bmp);
            if (first && size > 80 && img.IsVisible && InViewport(img))
            {
                img.BeginAnimation(UIElement.OpacityProperty, SharedFadeInAnim);
            }
            else
            {
                img.BeginAnimation(UIElement.OpacityProperty, null);
                img.Opacity = 1.0;
            }
            committed++;
        }

        if (PendingCommits.Count > 0) return;
        CompositionTarget.Rendering -= DrainPendingCommits;

        _drainScheduled = false;
    }
}
