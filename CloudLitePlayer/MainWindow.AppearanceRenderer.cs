using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Services;
using Microsoft.Win32;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private static readonly AppearanceProfile DefaultLook = new();
    private AppearanceProfile Look => _skinDraft ?? _settings.Appearance ?? DefaultLook;
    private (bool Light, bool Graphite, Color Accent)? _textKey;
    private (bool Light, bool Graphite, string Glass, int Alpha, int Blur, int Rim, string Tint, Color Dye)? _glassKey;
    private bool _systemLight;
    private bool LyricsAreLight => Look.LyricsMode == "Light";
    private (BitmapSource? Source, bool Light, string Background, int Saturation, Color Primary)? _backgroundKey;
    private (bool On, int Speed)? _flowKey;
    private string? _wallpaperLoaded;
    private int _wallpaperGeneration;
    private double BackgroundOpacity => Look.Strength * (IsCurrentThemeLight ? .0065 : .0080);

    private static bool ReadSystemLight()
    {
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is not 0;
        }
        catch { return true; }
    }

    private void SystemAppearanceChanged(object sender, UserPreferenceChangedEventArgs args)
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.InvokeAsync(() =>
        {
            bool next = ReadSystemLight();
            if (next == _systemLight) return;
            _systemLight = next;
            if (Look.Mode == "System") ApplyPaletteToVisuals(_lastCoverPalette);
        });
    }

    private static Color Mix(Color a, Color b, double amount)
    {
        static byte Blend(byte x, byte y, double t) => (byte)Math.Clamp((int)Math.Round(x + (y - x) * t), 0, 255);
        return Color.FromRgb(Blend(a.R, b.R, amount), Blend(a.G, b.G, amount), Blend(a.B, b.B, amount));
    }

    private static Color WithAlpha(Color c, int a) => Color.FromArgb((byte)Math.Clamp(a, 0, 255), c.R, c.G, c.B);
    private static Color Saturate(Color c, int percent)
    {
        var gray = (byte)(c.R * .2126 + c.G * .7152 + c.B * .0722);
        return Mix(Color.FromRgb(gray, gray, gray), c, percent / 100d);
    }
    private static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    private static Color FromHex(string s) => Color.FromRgb(Convert.ToByte(s[1..3], 16), Convert.ToByte(s[3..5], 16), Convert.ToByte(s[5..7], 16));

    private static double Luma(Color color)
    {
        static double Channel(byte x) => x <= 10 ? x / 3294.6 : Math.Pow((x / 255d + .055) / 1.055, 2.4);
        return Channel(color.R) * .2126 + Channel(color.G) * .7152 + Channel(color.B) * .0722;
    }

    private Color ReadableAccent(string selection, bool light)
    {
        var c = selection == "Cover" ? _lastCoverPalette.ArtworkColor ?? FromHex("#FA2D48") : FromHex(selection);
        if (c.A == 0) c = FromHex("#FA2D48");
        // Keep the hue. Move very bright or dark cover colours away from the ground.
        for (int i = 0; i < 20 && (light ? Luma(c) > .235 : Luma(c) < .28); ++i)
            c = Mix(c, light ? Colors.Black : Colors.White, .08);
        return c;
    }

    private double GlassBlurRadius(double basis) => Math.Max(0, basis * Look.Blur / 100d);
    private BlurEffect GlassBlur(double size) => new() { Radius = GlassBlurRadius(size), RenderingBias = RenderingBias.Performance };

    private void SetGlassBlur(UIElement target, double radius)
    {
        if (target.Effect is BlurEffect blur && Math.Abs(blur.Radius - GlassBlurRadius(radius)) < .01) return;
        target.Effect = GlassBlur(radius);
    }

    private Brush GlassEdge(string key)
    {
        var original = (Brush)FindResource(key);
        if (Look.Rim == 100) return original;
        var copy = original.CloneCurrentValue();
        double factor = Look.Rim / 100d;
        if (copy is GradientBrush gradient)
            foreach (var stop in gradient.GradientStops)
                stop.Color = WithAlpha(stop.Color, (int)Math.Round(stop.Color.A * factor));
        else if (copy is SolidColorBrush flat)
            flat.Color = WithAlpha(flat.Color, (int)Math.Round(flat.Color.A * factor));
        else copy.Opacity = Math.Min(1, copy.Opacity * factor);
        if (copy.CanFreeze) copy.Freeze();
        return copy;
    }

    private static Color LyricHighlightColor(AppearanceProfile p, Color? sampled) => p.LyricsHighlight switch
    {
        "White" => Colors.White,
        "Black" => Colors.Black,
        "Cover" => sampled ?? (p.LyricsMode == "Light" ? Colors.Black : Colors.White),
        _ when AppearanceProfile.Hex(p.LyricsHighlight) => FromHex(p.LyricsHighlight),
        _ => p.LyricsMode == "Light" ? Colors.Black : Colors.White
    };

    // A write to a live WPF resource dictionary walks the visual tree.
    // Build each related group off-tree and swap once. Keep the other
    // merged dictionaries (including the quality icons) intact.
    private static void ReplacePalette(ResourceDictionary resources, string marker, ResourceDictionary next)
    {
        var groups = resources.MergedDictionaries;
        for (int i = 0; i < groups.Count; i++)
        {
            if (!groups[i].Contains(marker)) continue;
            groups[i] = next;
            return;
        }
        groups.Add(next);
    }

    private Color? _lyricAlbumColor;
    private (bool Light, bool Opaque, Color Accent, Color Highlight)? _lyricPalette;

    private void UpdateAlbumInk(Color? sampled)
    {
        _lyricAlbumColor = sampled;
        if (Look.LyricsHighlight == "Cover") ApplyLyricColors();
        if (_skinDraft != null) RenderSkinPreview();
    }

    private void ApplyLyricColors()
    {
        bool light = LyricsAreLight;
        bool opaque = NormalizedGlassIntensity == "Off";
        Color accent = ReadableAccent(Look.Accent, light);
        Color highlight = LyricHighlightColor(Look, _lyricAlbumColor);
        var key = (light, opaque, accent, highlight);
        if (_lyricPalette == key) return;
        Color ink = light ? Color.FromRgb(16,17,22) : Colors.White;
        var menu = light ? Color.FromRgb(250, 250, 253) : Color.FromRgb(32, 33, 40);
        ReplacePalette(Resources, "LyricInk", new ResourceDictionary
        {
            ["LyricInk"] = FreezeBrush(ink),
            ["LyricMenuSurface"] = FreezeBrush(WithAlpha(menu, opaque ? 255 : 239)),
            ["LyricSecondary"] = FreezeBrush(WithAlpha(ink, 182)),
            ["LyricAccent"] = FreezeBrush(accent),
            ["LyricShade"] = FreezeBrush(WithAlpha(ink, 26)),
            ["LyricRail"] = FreezeBrush(WithAlpha(ink, 53)),
            ["LyricHighlight"] = FreezeBrush(highlight),
            ["LyricQueueTint"] = FreezeBrush(light ? Color.FromArgb(206,250,250,252) : Color.FromArgb(100,6,10,18)),
            ["LyricsRowHover"] = FreezeBrush(WithAlpha(ink, 23))
        });
        _lyricPalette = key;
    }

    private void ApplyLyricPalette(bool trackChange)
    {
        ApplyLyricColors();
        if (trackChange && _skinDraft != null) RenderSkinPreview();
        var light = LyricsAreLight;
        bool solid = Look.LyricsBackdrop == "Solid";
        var baseColor = light ? Colors.White : solid || _lastCoverPalette.DeepBase.A == 0 ? Colors.Black : _lastCoverPalette.DeepBase;
        var tint = new ColorAnimation(baseColor, TimeSpan.FromMilliseconds(trackChange ? 800 : 100));
        AmbientBaseBrush.BeginAnimation(SolidColorBrush.ColorProperty, tint);
        AmbientBlobsLayer.BaseTone.BeginAnimation(SolidColorBrush.ColorProperty, tint);
        // Both album modes already include the tone veil in the filtered pixels.
        int veil = !solid && light && SelectedBackdrop == null ? 165 : 0;
        _lyricVeilAlpha = (byte)veil;
        LyricVeil.Background = BaseToneBrush(_lyricVeilAlpha);
        RefreshRestingInk(trackChange);
    }

    // Preserve the same background when changing glass quality. No live visual
    // is sampled from a subtree containing its own reflection.
    private void UpdateBackgroundLayer(bool force = false)
    {
        bool image = Look.Background == "Image";
        bool ambient = Look.Background is "Flow" or "Diffuse" or "Artwork" && Look.Strength > 0;
        ShellAmbientSurfaceHost.Visibility = image || ambient ? Visibility.Visible : Visibility.Collapsed;
        ShellAmbientGlassCurr.Visibility = ShellAmbientGlassPrev.Visibility =
            ambient ? Visibility.Visible : Visibility.Collapsed;
        LocalWallpaper.Visibility = image ? Visibility.Visible : Visibility.Collapsed;
        ShellDitherLayer.Visibility = ambient || (image && Look.ImageBlur > 0)
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateFlowMotion();
        if (image)
        {
            ShellAmbientSurfaceHost.Opacity = Math.Clamp((IsCurrentThemeLight ? .38 : .46) *
                (IsCurrentThemeLight ? 2 - Look.ImageBrightness / 100d : Look.ImageBrightness / 100d), .14, .56);
            LocalWallpaper.Margin = new Thickness(-Look.ImageBlur);
            LocalWallpaper.Effect = Look.ImageBlur == 0 ? null :
                new BlurEffect { Radius = Look.ImageBlur, RenderingBias = RenderingBias.Quality };
            _ = LoadLocalWallpaperAsync();
        }
        else
        {
            if (_wallpaperLoaded != null)
            {
                ++_wallpaperGeneration;
                _wallpaperLoaded = null;
                LocalWallpaper.Source = null;
            }
            ShellAmbientSurfaceHost.Opacity = BackgroundOpacity;
        }
        if (!ambient)
        {
            if (_backgroundKey != null) ReleaseLiquidGlassSnapshots();
            _backgroundKey = null;
            return;
        }
        var key = (_lastCoverSourceForGlass, IsCurrentThemeLight, Look.Background, Look.Saturation, _lastCoverPalette.Primary);
        if (!force && key == _backgroundKey) return;
        if (_backgroundKey is { } oldKey && oldKey.Light != IsCurrentThemeLight)
            ReleaseLiquidGlassSnapshots();
        _backgroundKey = key;
        _ = RefreshLiquidGlassSnapshotsAsync();
    }

    private async Task LoadLocalWallpaperAsync()
    {
        string path = SkinWallpaper;
        if (string.IsNullOrWhiteSpace(path) || path == _wallpaperLoaded) return;
        int generation = ++_wallpaperGeneration;
        _wallpaperLoaded = path;
        LocalWallpaper.Source = null;
        try
        {
            var bitmap = await Task.Run(() =>
            {
                using var stream = File.OpenRead(path);
                if (stream.Length > 64 * 1024 * 1024) throw new InvalidDataException();
                var info = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
                int w = info.PixelWidth, h = info.PixelHeight;
                if (w <= 0 || h <= 0 || (long)w * h > 100_000_000) throw new InvalidDataException();
                stream.Position = 0;
                var b = new BitmapImage();
                b.BeginInit();
                b.CacheOption = BitmapCacheOption.OnLoad;
                if (w >= h) b.DecodePixelWidth = Math.Min(2560, w);
                else b.DecodePixelHeight = Math.Min(2560, h);
                b.StreamSource = stream;
                b.EndInit();
                b.Freeze();
                return b;
            });
            await Dispatcher.InvokeAsync(() =>
            {
                if (generation == _wallpaperGeneration) { LocalWallpaper.Source = bitmap; RenderSkinPreview(); }
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.WriteLine("Wallpaper decode " + ex.GetType().Name);
            await Dispatcher.InvokeAsync(() =>
            {
                if (generation == _wallpaperGeneration)
                {
                    _wallpaperLoaded = null;
                    WallpaperLabel.Text = "图片无法读取，请重新选择";
                }
            });
        }
    }

    private AnimationClock? _flowX, _flowY;

    private (TimeSpan X, TimeSpan Y)? _hiddenFlowTime;

    private void SetFlowPaused(bool paused)
    {
        if (paused)
        {
            if (_flowX == null || _flowY == null) return;
            // These independent, infinitely repeating clocks reverse direction
            // every half-cycle. Preserve the return leg as well as the position.
            static TimeSpan Phase(AnimationClock clock)
            {
                var time = clock.CurrentTime ?? TimeSpan.Zero;
                var duration = clock.Timeline.Duration.TimeSpan;
                return clock.CurrentGlobalSpeed < 0 ? duration + (duration - time) : time;
            }
            _hiddenFlowTime = (Phase(_flowX), Phase(_flowY));
            var held = (FlowDrift.X, FlowDrift.Y);
            DetachFlowClocks();
            (FlowDrift.X, FlowDrift.Y) = held;
        }
        else if (!_isLyricsViewOpen && !PlaybackVisualsSuspended && _hiddenFlowTime is { } phase)
        {
            _flowKey = null;
            UpdateFlowMotion();
            _flowX?.Controller?.SeekAlignedToLastTick(phase.X, TimeSeekOrigin.BeginTime);
            _flowY?.Controller?.SeekAlignedToLastTick(phase.Y, TimeSeekOrigin.BeginTime);
        }
    }

    private void DetachFlowClocks()
    {
        _flowX?.Controller?.Remove();
        _flowY?.Controller?.Remove();
        _flowX = _flowY = null;
        FlowDrift.BeginAnimation(TranslateTransform.XProperty, null);
        FlowDrift.BeginAnimation(TranslateTransform.YProperty, null);
    }

    private void StopFlowMotion()
    {
        DetachFlowClocks();
        _flowKey = null;
        _hiddenFlowTime = null;
        FlowDrift.X = FlowDrift.Y = 0;
        FlowScale.ScaleX = FlowScale.ScaleY = 1;
    }

    private void UpdateFlowMotion()
    {
        // Opening lyrics only covers the home page. Preserve its scale and both
        // drift phases through the transition, including artwork changes while hidden.
        bool on = Look.Background is "Flow" or "Diffuse" or "Artwork" && Look.Strength > 0 && Look.Motion &&
            !_settings.UltraLowMemoryMode && SystemParameters.ClientAreaAnimation;
        if (_flowKey == (on, Look.Speed)) return;
        StopFlowMotion();
        _flowKey = (on, Look.Speed);
        if (!on) return;
        // Leave enough margin at the smallest supported window (920 x 600).
        FlowScale.ScaleX = FlowScale.ScaleY = 1.16;
        DoubleAnimation Drift(double amount, double seconds) => new(-amount, amount, TimeSpan.FromSeconds(seconds * 100 / Look.Speed))
        {
            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        _flowX = Drift(59, 8).CreateClock();
        _flowY = Drift(38, 11).CreateClock();
        FlowDrift.ApplyAnimationClock(TranslateTransform.XProperty, _flowX);
        FlowDrift.ApplyAnimationClock(TranslateTransform.YProperty, _flowY);
        if (PlaybackVisualsSuspended || _isLyricsViewOpen) SetFlowPaused(true);
    }
}
