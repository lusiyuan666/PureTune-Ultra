using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // Only the draft drives the on-screen preview. Background saves of volume,
    // playback position etc. still serialize the last committed appearance.
    private AppearanceProfile? _skinDraft;
    private string _draftImage = "";
    private string _skinPage = "Home";
    private bool _compareOriginal;
    private string SkinWallpaper
    {
        get => _skinDraft == null ? _settings.WallpaperPath : _draftImage;
        set
        {
            if (_skinDraft == null) _settings.WallpaperPath = value;
            else _draftImage = value;
        }
    }

    private void InitializeSkinChoices()
    {
        // Changing tabs or opening a picker resizes the same glass sheet.
        SettingsGlassClipHost.SizeChanged += (_, _) =>
            SyncPanelGlass(SettingsGlassClipHost, SettingsGlassClip, SettingsAmbient, SettingsBackdrop);
        foreach (var hex in new[] { "#FF769E","#FF563E","#FFAD42","#FFDB73","#63E6AD",
                                     "#6BDDFF","#428AFF","#BE9BFF","#CC3692","#175C70" })
        {
            var button = new Button
            {
                Content = new Border { CornerRadius = new CornerRadius(9), Width = 18, Height = 18,
                    Background = FreezeBrush(FromHex(hex)) },
                Height = 29, Padding = new Thickness(2), Style = (Style)FindResource("IconButtonStyle"),
                Tag = hex, ToolTip = hex
            };
            System.Windows.Automation.AutomationProperties.SetName(button,"歌词颜色 " + hex);
            button.Click += (_, _) => ChangeLook(Look with { LyricsHighlight = hex });
            LyricSwatches.Children.Add(button);
        }
    }

        private void BuildPresetTiles()
    {
        if (PresetTiles.Children.Count > 0) return;
        (string Name, AppearanceProfile Profile)[] profiles =
        [
            ("恢复经典", new() { LyricsBackdrop = "Classic" }),
            ("极简纯白", new() { Accent = "#335EEA", LyricsMode="Light", LyricsHighlight="Black", LyricsBackdrop="Solid" }),
            ("纯粹极黑", new() { Mode="Dark", LyricsBackdrop="Solid" }),
            ("浅色流光", new() { Background="Flow", Motion=true, LyricsMode="Light", LyricsHighlight="Black", LyricsBackdrop="DominantBlur" }),
            ("深色流光", new() { Mode="Dark", Background="Flow", Motion=true, LyricsBackdrop="DominantBlur" }),
            ("专辑沉浸", new() { Background="Artwork", Accent="Cover", Glass="High", LyricsBackdrop="CinematicCover" })
        ];
        foreach (var (name, profile) in profiles)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new Image { Source = DrawSkin(profile, false, profile.Mode == "Light", false),
                Stretch = Stretch.Uniform, Width = 84, VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(9,0,0,0) });
            var item = new Button { Style = (Style)SettingsContent.FindResource("LookTile"),
                Content = panel, Tag = profile, Padding = new Thickness(8,8,8,8) };
            System.Windows.Automation.AutomationProperties.SetName(item, name);
            item.Click += (_, _) => ChangeLook(profile);
            PresetTiles.Children.Add(item);
        }
    }

    private void FinishSkinEdit(bool commit)
    {
        if (_skinDraft is not { } draft) return;
        _lookDelay.Stop();
        _lookDirty = false;
        _skinDraft = null;
        _compareOriginal = false;
        if (commit)
        {
            _settings.Appearance = draft;
            _settings.WallpaperPath = _draftImage;
            _settings.GlassQualityUserCustomized = true;
            UpdateLegacyOptions();
            AppSettingsService.SaveAsync(_settings);
        }
        ApplyLyricsBackgroundStyleVisuals();
        ApplyPaletteToVisuals(_lastCoverPalette);
    }

    private void ApplySkin_Click(object sender, RoutedEventArgs e)
    {
        if (_skinDraft == null) return;
        if (AppearanceProfile.Hex(Look.LyricsHighlight) &&
            !String.Equals(LyricHex.Text.Trim(), Look.LyricsHighlight, StringComparison.OrdinalIgnoreCase) &&
            !ApplyLyricInput()) return;
        FinishSkinEdit(true);
        CloseSettingsPanel();
    }

    private void CompareSkin_Click(object sender, RoutedEventArgs e)
    {
        _compareOriginal = !_compareOriginal;
        SyncSkinPages(Look);
    }

    private void SetLyricHex_Click(object sender, RoutedEventArgs e) => ApplyLyricInput();

    private bool ApplyLyricInput()
    {
        var value = LyricHex.Text.Trim().ToUpperInvariant();
        if (!value.StartsWith('#')) value = "#" + value;
        if (!AppearanceProfile.Hex(value))
        {
            LyricColorStatus.Text = "请输入六位色值，例如 #65D5FF";
            LyricHex.Focus();
            LyricHex.SelectAll();
            return false;
        }
        ChangeLook(Look with { LyricsHighlight = value });
        return true;
    }

    private void LyricHex_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; ApplyLyricInput(); }
    }

    private void SyncSkinPages(AppearanceProfile p)
    {
        var preview = _compareOriginal ? _lookBefore.Profile : p;
        bool lyrics = _skinPage == "Lyrics";
        SkinPreview.Width = lyrics ? 480 : 304;
        PreviewDetails.Visibility = lyrics ? Visibility.Collapsed : Visibility.Visible;
        var paletteName = UpdateThemeCardHighlights();
        string? selected = null;
        foreach (Button tile in PresetTiles.Children)
        {
            bool match = Equals(tile.Tag, preview);
            MarkLookTile(tile, match);
            if (match) selected = System.Windows.Automation.AutomationProperties.GetName(tile);
        }
        PreviewTitle.Text = _compareOriginal ? "原来的外观" : _skinPage == "Theme" ? paletteName ?? "自定义配色"
            : _skinPage == "Library" ? selected ?? "自定义搭配" : "当前预览";
        CurrentThemeText.Text = (preview.Mode == "System" ? "跟随系统" : preview.Mode == "Light" ? "浅色" : preview.Graphite ? "石墨深灰" : "深色") +
            "  ·  " + (preview.Accent == "Cover" ? "强调色随封面" : preview.Accent) + "  ·  " +
            (preview.Background switch { "Solid" => "纯色", "Flow" => "流光沉浸", "Diffuse" => "主色弥散", "Artwork" => "封面模糊", _ => "本地图片" });
        LyricPicker.IsEnabled = AppearanceProfile.Hex(p.LyricsHighlight);
        LyricHex.Text = p.CustomLyricColor;
        foreach (Button b in LyricSwatches.Children)
            if (b.Content is Border swatch)
            {
                swatch.BorderBrush = (Brush)FindResource("ThemeTextPrimary");
                swatch.BorderThickness = new Thickness(String.Equals((string)b.Tag,p.LyricsHighlight,
                    StringComparison.OrdinalIgnoreCase) ? 2 : 0);
            }
        RenderSkinPreview();
    }

    private void RenderSkinPreview()
    {
        if (_skinDraft == null) return;
        var p = _compareOriginal ? _lookBefore.Profile : Look;
        bool lyric = _skinPage == "Lyrics";
        bool light = lyric ? p.LyricsMode == "Light" : p.Mode == "Light" || p.Mode == "System" && _systemLight;
        var sampled = _lyricAlbumColor;
        Color ink = LyricHighlightColor(p, sampled);
        var color = FreezeBrush(ink);
        var plain = light ? Brushes.Black : Brushes.White;
        SkinLyricsPreview.Visibility = lyric ? Visibility.Visible : Visibility.Collapsed;
        SkinLit.Foreground = LyricColorChip.Background = color;
        SkinUnlit.Foreground = FreezeBrush(WithAlpha(plain.Color,119));
        SkinPreviousLine.Foreground = SkinNextLine.Foreground = SkinTranslation.Foreground = plain;
        LyricColorStatus.Text = (p.LyricsHighlight == "Cover"
            ? sampled == null ? "暂无专辑图片，暂用 " : "专辑图片取色  "
            : "高亮  ") + ToHex(ink);
        CompareSkinButton.Content = _compareOriginal ? "回到预览" : "看原样";
        SkinIllustration.Source = DrawSkin(p, lyric, light, _skinPage == "Glass");
    }

    // A single, frozen vector illustration for the selected category. No
    // additional backdrop captures, image downloads or playback subscriptions.
    private DrawingImage DrawSkin(AppearanceProfile p, bool lyrics, bool light, bool glass)
    {
        var group = new DrawingGroup();
        const int width = 556, height = 155;
        var surface = new Rect(0,0,width,height);
        string effect = lyrics ? p.LyricsBackdrop : p.Background;
        Color tone = light ? Color.FromRgb(249,249,253) : Color.FromRgb(21,23,35);
        Color accent = ReadableAccent(p.Accent, light);
        var cover = _lastCoverPalette.ArtworkColor ?? Color.FromRgb(86,154,193);
        var sunset = Color.FromRgb(254,183,131);
        var sea = Color.FromRgb(34,56,94);
        var darkInk = Color.FromRgb(24,30,49);
        Color text = light ? darkInk : Colors.White;
        var baseColor = Mix(tone,cover,light ? .24 : .37);
        var strong = effect=="Diffuse" ? cover : _lastCoverPalette.Secondary;
        using (var dc = group.Open())
        {
            void Block(Color c,double x,double y,double w,double h,double radius=4)
                => dc.DrawRoundedRectangle(FreezeBrush(c), null,new Rect(x,y,w,h),radius,radius);
            void Picture(double x,double y,double side, int variant)
            {
                var rect = new Rect(x,y,side,side);
                dc.PushClip(new RectangleGeometry(rect,10,10));
                if (variant == 0 && _lastCoverSourceForGlass is { } art)
                    dc.DrawRectangle(new ImageBrush(art) { Stretch = Stretch.UniformToFill }, null, rect);
                else
                {
                    dc.PushTransform(new MatrixTransform(side/100,0,0,side/100,x,y));
                    var sky = variant switch { 1 => Color.FromRgb(164,121,181), 2 => Color.FromRgb(42,128,155), _ => cover };
                    Block(sky,0,0,100,100,0);
                    Block(sunset,0,32,100,38,0);
                    dc.DrawEllipse(Brushes.LemonChiffon,null,new Point(67,37),12,12);
                    dc.DrawGeometry(FreezeBrush(Mix(sea,sky,.42)),null,Geometry.Parse("M0,38 L27,50 45,46 65,55 100,40 100,100 0,100 Z"));
                    Block(sea,0,62,100,38,0);
                    Block(Color.FromRgb(255,244,220),-5,59,82,18);
                    for(int j=0;j<6;j++) Block(sea,3+j*12,62,9,6,1);
                    Block(Color.FromRgb(223,78,71),0,69,77,3,0);
                    Block(sea,14,9,1.65,71,0);
                    dc.DrawGeometry(null,new Pen(FreezeBrush(sea),1),Geometry.Parse("M0,11 Q46,28 105,12 M0,43 L100,36"));
                    dc.Pop();
                }
                dc.Pop();
            }
            double shade = AlbumBackdrops.IsAlbumEffect(effect) ? .32 : .51;
            dc.PushClip(new RectangleGeometry(surface,16,16));
            if (!lyrics)
            {
                cover = Saturate(cover,p.Saturation);
                strong = Saturate(strong,p.Saturation);
            }
            Brush back = effect == "Solid" ? FreezeBrush(tone) : new LinearGradientBrush(
                Mix(tone,cover,.46),Mix(tone,strong,shade),28);
            var preview = _albumBackdrops?.Select(lyrics ? effect : "CinematicCover", lyrics && light);
            if (AlbumBackdrops.IsAlbumEffect(effect) && preview != null)
                back = new ImageBrush(preview) { Stretch=Stretch.UniformToFill };
            else if (!lyrics && effect=="Image" && LocalWallpaper.Source != null && !_compareOriginal)
                back = new ImageBrush(LocalWallpaper.Source) { Stretch=Stretch.UniformToFill };
            dc.DrawRectangle(back,null,surface);
            if (effect is "DominantBlur" or "Flow")
            {
                var glow = lyrics ? _lastCoverPalette.Accent : Saturate(_lastCoverPalette.Accent,p.Saturation);
                dc.DrawEllipse(new RadialGradientBrush(WithAlpha(glow,130),WithAlpha(glow,0)),
                    null,new Point(248,16),208,115);
            }
            if (!lyrics && effect=="Artwork" && back is ImageBrush)
                Block(WithAlpha(tone,light ? 172 : 88),0,0,width,height,0);
            if (!lyrics && effect is "Artwork" or "Flow" or "Diffuse")
                Block(WithAlpha(tone,(100-p.Strength)*255/100),0,0,width,height,0);
            if (lyrics)
            {
                if (back is not ImageBrush && effect == "Artwork")
                {
                    // Keep the two choices distinct even before a song has been opened.
                    dc.DrawEllipse(FreezeBrush(sunset),null,new Point(316,53),48,48);
                    dc.DrawGeometry(FreezeBrush(cover),null,Geometry.Parse("M0,44 L285,99 385,67 556,101 556,155 0,155 Z"));
                    dc.DrawGeometry(FreezeBrush(sea),null,Geometry.Parse("M0,127 L245,88 440,124 556,105 556,155 0,155 Z"));
                }
                int a = back is ImageBrush ? 0 : effect=="Artwork" ? (light ? 192 : 155) : light ? 50 : 96;
                Block(WithAlpha(tone,a),0,0,width,height,0);
                Picture(60,15,125,0);
            }
            else
            {
                var tint = p.Tint switch
                {
                    "Accent" => Mix(tone,accent,.17), "Cover" => Mix(tone,cover,.17), _ => tone
                };
                int alpha = p.Glass=="Off" ? 255 : Math.Clamp((p.Glass=="High" ? 166 : 218)-p.Transparency,60,236);
                var pane = FreezeBrush(WithAlpha(tint,alpha));
                var edge = new Pen(FreezeBrush(WithAlpha(Colors.White,Math.Clamp(85+p.Rim,40,248))),1);
                void Glass(Rect r, int radius) => dc.DrawRoundedRectangle(pane,edge,r,radius,radius);
                if (glass)
                {
                    var violet = Mix(Color.FromRgb(124,99,172),cover,.28);
                    var sky = new LinearGradientBrush(violet,sunset,78);
                    sky.GradientStops.Insert(1, new GradientStop(Mix(violet, sunset, .58), .52));
                    dc.DrawRectangle(sky,null,surface);
                    dc.DrawEllipse(new RadialGradientBrush(WithAlpha(sunset,210),WithAlpha(sunset,0)),
                        null,new Point(472,62),120,110);
                    dc.DrawEllipse(Brushes.Cornsilk,null,new Point(472,58),18,18);
                    dc.DrawGeometry(FreezeBrush(Mix(violet,sunset,.38)),null,
                        Geometry.Parse("M0,64 Q66,34 143,89 T353,86 Q404,40 454,79 T556,58 V160 H0 Z"));
                    dc.DrawGeometry(new LinearGradientBrush(violet,sea,18),null,
                        Geometry.Parse("M0,85 C104,34 160,154 293,95 S421,136 556,76 V160 H0 Z"));
                    dc.DrawGeometry(FreezeBrush(WithAlpha(sea,185)),null,
                        Geometry.Parse("M0,132 Q106,84 256,128 T556,98 V160 H0 Z"));
                    Glass(new Rect(105,28,346,99),22);
                    Picture(121,41,73,0);
                    Block(text,218,49,105,10);
                    Block(WithAlpha(text,153),218,68,73,6);
                    Block(WithAlpha(text,38),218,91,198,5);
                    Block(accent,218,91,77,5);
                }
                else
                {
                    Glass(new Rect(12,11,126,133),13);
                    Block(text,27,28,70,7);
                    for(int i=0;i<4;i++)
                    {
                        var c = i==0 ? accent : WithAlpha(text,116);
                        Block(c,27,54+21*i,9,9,5);
                        Block(c,46,56+21*i, i%2==0 ? 49 : 68,5);
                    }
                    Block(text,163,10,94,8);
                    for(int i=0;i<4;i++) Picture(163+i*97,25,73,i%3);
                    Glass(new Rect(178,104,337,37),18);
                    dc.DrawGeometry(FreezeBrush(text),null,Geometry.Parse("M203,116 L213,122 203,128 Z M231,116 L241,122 231,128 Z"));
                    Block(WithAlpha(text,40),258,121,191,4);
                    Block(accent,258,121,84,4);
                    dc.DrawEllipse(FreezeBrush(accent),null,new Point(481,123),7,7);
                }
            }
            dc.Pop();
        }
        group.Freeze();
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }
}
