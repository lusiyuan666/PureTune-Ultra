using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class DesktopLyricsWindow
{
    // Pool just the visible rows. Only one primary text is driven by the word clock.
    private sealed class Row
    {
        internal readonly DesktopLyricText Text = new(), Phonetic = new(), Translation = new();
        internal readonly TranslateTransform Motion = new();
        internal readonly StackPanel Stack = new();

        internal Row()
        {
            Stack.Children.Add(Text);
            Stack.Children.Add(Phonetic);
            Stack.Children.Add(Translation);
            Stack.RenderTransform = Motion;
        }
    }

    private static readonly CubicEase Ease = new() { EasingMode = EasingMode.EaseOut };
    private readonly List<Row> _rows = [];
    private readonly LyricWordClock _clock = new();
    private IReadOnlyList<LyricLine> _lines = [];
    private int _index = -1, _preview = -1;
    private string _title = "PureTune", _artists = "";
    private bool _frames, _playing;
    private long _animateUntil;
    private TimeSpan? _lastRender;
    private Color _sung, _translation;
    private readonly DispatcherTimer _returnToSong = new() { Interval = TimeSpan.FromSeconds(3.5) };
    internal DesktopLyricText? ActiveText { get; private set; }
    internal bool IsRendering => _frames;
    internal int VisibleRows => _rows.Count(r => r.Stack.Visibility == Visibility.Visible);
    internal bool HasDesktopHdr => _hdr?.HasLyric == true;
    internal FontFamily MainFace => _selectedFont ?? _fontOverride ??
        (PlayerFonts.IsLowDpi(VisualTreeHelper.GetDpi(this)) ? PlayerFonts.BuiltIn : (FontFamily)FindResource("DesktopLyricFace"));
    internal FontFamily TranslationFace => _selectedFont ?? _fontOverride ??
        (PlayerFonts.IsLowDpi(VisualTreeHelper.GetDpi(this)) ? PlayerFonts.BuiltIn : (FontFamily)FindResource("DesktopTranslationFace"));

    private static Color Ink(string value) => (Color)ColorConverter.ConvertFromString(value);

    private void ApplyPlaybackOpacity() =>
        LyricsContentContainer.Opacity = _options.Opacity * (!_playing && _options.DimOnPause ? .6 : 1);

    private void UpdateAppearance()
    {
        _selectedFont = PlayerFonts.Resolve(_options.FontName, out _);
        _sung = Ink(_options.SungColor);
        _translation = Ink(_options.TranslationColor);
        var shade = Color.FromRgb(14, 16, 25);
        var rim = Color.FromArgb(60, 255, 255, 255);
        double alpha = _options.BackgroundOpacity;
        switch (_options.Theme)
        {
            case "Album" when _albumColor is { } c:
                // Compress bright artwork into a pastel accent against a dark tint.
                _sung = Color.FromRgb((byte)(196 + c.R * .23), (byte)(196 + c.G * .23), (byte)(196 + c.B * .23));
                shade = Color.FromRgb((byte)(c.R / 5), (byte)(c.G / 5), (byte)(c.B / 5));
                alpha = Math.Max(.56, alpha);
                break;
            case "Contrast":
                _sung = _translation = Colors.White;
                shade = Colors.Black;
                alpha = Math.Max(.8, alpha);
                break;
            case "Clear": alpha = 0; break;
        }
        Brush fill = new SolidColorBrush(shade);
        if (_options.Theme == "Glass")
            fill = new LinearGradientBrush(Color.FromRgb(55, 61, 75), shade, 78);
        fill.Opacity = alpha;
        Backdrop.Background = fill;
        Backdrop.BorderBrush = new SolidColorBrush(rim);
        Backdrop.BorderThickness = new Thickness(alpha > .01 ? 1 : 0);
        Backdrop.CornerRadius = HoverFrameBorder.CornerRadius = new CornerRadius(_options.Radius);
        ApplyPlaybackOpacity();
        Handles.Visibility = _options.Locked ? Visibility.Collapsed : Visibility.Visible;
        UpdateButtons();
        Redraw(false);
    }

    public void SetTrackFallback(TrackItem? track, bool hasTranslation)
    {
        string next = string.IsNullOrWhiteSpace(track?.Name) ? "PureTune" : track.Name;
        if (_title == next && _artists == (track?.Artists ?? "")) return;
        _title = next;
        _artists = track?.Artists ?? "";
        if (_index < 0) Redraw(false);
    }

    public void SetLyricsList(IReadOnlyList<LyricLine> lines, TrackItem? track)
    {
        ResetPreview();
        _lines = lines;
        _index = -1;
        SetTrackFallback(track, false);
        Redraw(false);
        UpdateButtons();
    }

    public void UpdateActiveLine(int index, LyricLine? line)
    {
        int next = line == null || index < 0 || index >= _lines.Count ? -1 : index;
        // Single replaces the row in place. Word highlighting and horizontal follow use their own clock.
        bool animate = _layout is not ("Single" or "Game") && _index >= 0 && next == _index + 1;
        _index = next;
        if (_preview < 0) Redraw(animate);
    }

    private void Stage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateButtons();
        Redraw(false);
    }

    private int RowCount(double height) => _layout switch
    {
        "Double" or "Alternate" => 2,
        "Immersive" when _options.LineCount == 0 => Math.Clamp(2 * (int)(height / (Current.FontSize * 4)) + 1, 3, 7),
        "Immersive" => _options.LineCount,
        _ => 1
    };

    private void Redraw(bool animate)
    {
        double width = LyricsContentContainer.ActualWidth;
        double height = LyricsContentContainer.ActualHeight;
        if (width < 1 || height < 1) return;
        int center = _preview >= 0 ? _preview : _index;
        bool fallback = center < 0 || center >= _lines.Count;
        bool immersive = _layout == "Immersive";
        bool alternate = _layout == "Alternate";
        bool wrap = _layout == "Classic" || immersive;
        int count = fallback ? 1 : RowCount(height);
        int focus = immersive ? count / 2 : alternate && !fallback ? center % 2 : 0;
        if (immersive && _options.FocusAbove && focus > 0) --focus;
        var size = Current.FontSize;
        var face = MainFace;
        var sub = TranslationFace;
        var align = _options.Alignment switch
        {
            "Left" => TextAlignment.Left,
            "Right" => TextAlignment.Right,
            _ => TextAlignment.Center
        };
        while (_rows.Count < count)
        {
            var row = new Row();
            _rows.Add(row);
            LyricsContentContainer.Children.Add(row.Stack);
        }
        _animateUntil = 0;
        ActiveText = null;
        double position = _clock.Position;
        for (int slot = 0; slot < _rows.Count; ++slot)
        {
            var row = _rows[slot];
            int idx = alternate ? (slot == focus ? center : center + 1) : center + slot - focus;
            var stack = row.Stack;
            row.Motion.BeginAnimation(TranslateTransform.YProperty, null);
            row.Motion.Y = 0;
            stack.BeginAnimation(OpacityProperty, null);
            if (slot >= count || (!fallback && (idx < 0 || idx >= _lines.Count)))
            {
                stack.Visibility = Visibility.Collapsed;
                continue;
            }

            bool primary = slot == focus;
            bool active = primary && !fallback && center == _index;
            double scale = primary || alternate ? 1 : immersive ? .91 : .8;
            int distance = Math.Abs(slot - focus);
            var alignment = alternate && _options.Alignment == "Alternate"
                ? (slot == 0 ? TextAlignment.Left : TextAlignment.Right) : align;
            var line = fallback ? null : _lines[idx];
            bool translated = wrap && _options.Translation != "Original";
            bool only = translated && _options.Translation == "Only" && line?.HasTranslation == true;
            string text = only ? line!.Translation : line?.Text ?? _title;
            string roman = translated && _options.Translation is "Roman" or "All" ? line?.Romanization ?? "" : "";
            string trans = fallback && wrap ? _artists : translated && !only && _options.Translation != "Roman"
                ? line?.Translation ?? "" : "";
            double start = line?.Time.TotalMilliseconds ?? 0;
            double end = line == null ? 0 : idx + 1 < _lines.Count ? _lines[idx + 1].Time.TotalMilliseconds :
                line.Words.Count > 0 ? (double)line.Words[^1].StartMs + line.Words[^1].DurationMs : start + 4500;
            stack.Visibility = Visibility.Visible;
            stack.Width = width;
            stack.Opacity = primary ? 1 : Math.Max(.16, .47 - .14 * (distance - 1));
            stack.Effect = !primary && immersive && _options.Blur ? new BlurEffect { Radius = 1 + distance } : null;
            stack.LayoutTransform = Transform.Identity;
            row.Text.Configure(_options, only ? sub : face, size * scale, only ? _translation : _sung, alignment, active && !only, wrap, only);
            row.Text.SetLine(text, active && !only && _layout != "Game" ? line?.Words : null, start, end);
            row.Text.ShowPosition(position);
            void Auxiliary(DesktopLyricText target, string content)
            {
                target.Visibility = string.IsNullOrWhiteSpace(content) ? Visibility.Collapsed : Visibility.Visible;
                if (target.Visibility == Visibility.Collapsed) return;
                target.Configure(_options, sub, Math.Max(11, size * scale * .67), _translation, alignment, false, true, true);
                target.SetLine(content, null, start, end);
            }
            Auxiliary(row.Phonetic, roman);
            Auxiliary(row.Translation, trans);
            if (active && !only) ActiveText = row.Text;

            // A new text run invalidates the child first. Measure the parent now
            // so the next line uses its own height and overflow on its first frame.
            if (!row.Text.IsMeasureValid) stack.InvalidateMeasure();
            stack.Measure(new Size(width, double.PositiveInfinity));
            double band = height / count;
            double factor = Math.Min(1, band / Math.Max(1, stack.DesiredSize.Height));
            double rowHeight = stack.DesiredSize.Height * factor;
            if (factor < 1) stack.LayoutTransform = new ScaleTransform(factor, factor);
            Canvas.SetLeft(stack, alignment == TextAlignment.Left ? 0 : width * (1 - factor) * (alignment == TextAlignment.Right ? 1 : .5));
            Canvas.SetTop(stack, band * slot + (band - rowHeight) / 2);
            if (animate && IsVisible && !_options.ReducedMotion && SystemParameters.ClientAreaAnimation)
            {
                double duration = Math.Clamp((end - start) * .55, 85, immersive ? 380 : 220);
                double delay = immersive ? Math.Min(34, duration / 8) * Math.Max(0, slot - focus) : 0;
                double rise = immersive || _layout == "Double" ? band * .68 : Math.Min(7, size * .22);
                if (alternate) rise = 0;
                var span = TimeSpan.FromMilliseconds(duration);
                if (rise > 0)
                {
                    row.Motion.Y = rise;
                    row.Motion.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(rise, 0, span)
                    {
                        BeginTime = TimeSpan.FromMilliseconds(delay), EasingFunction = Ease,
                        FillBehavior = FillBehavior.HoldEnd
                    });
                }
                stack.BeginAnimation(OpacityProperty, new DoubleAnimation(stack.Opacity * .42, stack.Opacity, span)
                    { EasingFunction = Ease, FillBehavior = FillBehavior.Stop });
                _animateUntil = Math.Max(_animateUntil, Environment.TickCount64 + (long)(duration + delay + 35));
            }
        }
        UpdateFrames();
    }

    private void ResetPreview()
    {
        _returnToSong.Stop();
        _preview = -1;
    }

    public void SyncPosition(TimeSpan adjusted, bool playing, bool discontinuity = false)
    {
        if (discontinuity)
        {
            _clock.Stop();
            ResetPreview();
        }
        if (_playing != playing)
        {
            _playing = playing;
            ApplyPlaybackOpacity();
        }
        // Game has no word clock, marquee or HDR surface. Only a cue change or a
        // cancelled preview needs a redraw, even while the player ticks in the tray.
        if (_layout == "Game")
        {
            if (discontinuity) Redraw(false);
            return;
        }
        _clock.Sync(adjusted.TotalMilliseconds, playing);
        if (discontinuity) Redraw(false);
        UpdateFrames();
    }

    private void UpdateFrames()
    {
        bool animated = _layout != "Game";
        bool hdr = animated && IsVisible && _options.Hdr && ActiveText != null && _options.HdrStrength > 0;
        if (animated && IsVisible) ActiveText?.ShowPosition(_clock.Position);
        if (hdr)
        {
            _hdr ??= new DesktopLyricHighlights(this);
            _hdr.Update(ActiveText, _options.HdrStrength);
        }
        else _hdr?.Update(null, 0);
        bool need = animated && IsVisible && ((_playing && ActiveText?.NeedsAnimation == true) ||
            (hdr && _animateUntil > Environment.TickCount64));
        if (need == _frames) return;
        _frames = need;
        if (need) CompositionTarget.Rendering += Present;
        else CompositionTarget.Rendering -= Present;
    }

    private void Present(object? sender, EventArgs e)
    {
        var stamp = ((RenderingEventArgs)e).RenderingTime;
        if (_lastRender == stamp) return;
        _lastRender = stamp;
        UpdateFrames();
    }

    private void StopFrames()
    {
        _playing = false;
        ApplyPlaybackOpacity();
        _clock.Stop();
        if (_frames) CompositionTarget.Rendering -= Present;
        _frames = false;
        _hdr?.Update(null, 0);
    }
}
