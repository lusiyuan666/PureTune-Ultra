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
            var panel = new StackPanel();
            panel.Children.Add(new Image { Source = DrawSkin(profile, false, profile.Mode == "Light", false),
                Stretch = Stretch.Uniform, Margin = new Thickness(3) });
            panel.Children.Add(new TextBlock { Text = name, HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0,3,0,3), FontWeight=FontWeights.SemiBold });
            var item = new Button { Style = (Style)FindResource("IconButtonStyle"), Content = panel, Tag = profile,
                Padding = new Thickness(4), Margin = new Thickness(4), HorizontalContentAlignment=HorizontalAlignment.Stretch };
            item.SetResourceReference(BackgroundProperty, "ThemeSurfaceBrush");
            item.SetResourceReference(ForegroundProperty, "ThemeTextPrimary");
            System.Windows.Automation.AutomationProperties.SetName(item, name);
            item.Click += (_, _) => ChangeLook(profile);
            PresetTiles.Children.Add(item);
        }
    }

    private void BeginPanel(bool skins)
    {
        SkinBody.Visibility = skins ? Visibility.Visible : Visibility.Collapsed;
        SettingsScroll.Visibility = skins ? Visibility.Collapsed : Visibility.Visible;
        SettingsCard.Width = skins ? 610 : 568;
        // Constrain to the available window height and the card's 700 DIP cap.
        SettingsCard.VerticalAlignment = skins ? VerticalAlignment.Stretch : VerticalAlignment.Center;
        PanelTitle.Text = skins ? "皮肤" : "偏好设置";
        PanelSubtitle.Text = skins ? "主页与歌词页可独立设置" : "PureTune · 播放、显示、性能与账号";
        if (!skins) return;
        _skinPage = "Presets";
        BuildPresetTiles();
        _draftImage = _settings.WallpaperPath;
        _skinDraft = Look;
        _compareOriginal = false;
        BeginAppearanceSession();
        SkinScroll.ScrollToTop();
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

    private void SkinTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tab }) return;
        if (_skinPage == "Lyrics" && AppearanceProfile.Hex(Look.LyricsHighlight) &&
            !String.Equals(LyricHex.Text.Trim(), Look.LyricsHighlight, StringComparison.OrdinalIgnoreCase) &&
            !ApplyLyricInput()) return;
        CancelWheelScroll(SkinScroll);
        _skinPage = tab;
        _compareOriginal = false;
        SkinScroll.ScrollToTop();
        SyncSkinPages(Look);
    }

    private void CompareSkin_Click(object sender, RoutedEventArgs e)
    {
        _compareOriginal = !_compareOriginal;
        RenderSkinPreview();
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
        foreach (Button b in SkinTabs.Children)
        {
            bool active = (string)b.Tag == _skinPage;
            b.Background = active ? (Brush)FindResource("ThemeSurfaceBrush") : Brushes.Transparent;
            b.Foreground = (Brush)FindResource(active ? "ThemeTextPrimary" : "ThemeTextSecondary");
            b.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
        }
        foreach (Button tile in PresetTiles.Children)
        {
            if (tile.Content is StackPanel panel && panel.Children[1] is TextBlock caption)
                caption.SetResourceReference(ForegroundProperty, Equals(tile.Tag, p) ? "ThemeAccentBrush" : "ThemeTextPrimary");
        }
        PresetTiles.Visibility = _skinPage == "Presets" ? Visibility.Visible : Visibility.Collapsed;
        SkinHomeOptions.Visibility = _skinPage == "Home" ? Visibility.Visible : Visibility.Collapsed;
        SkinLyricsOptions.Visibility = _skinPage == "Lyrics" ? Visibility.Visible : Visibility.Collapsed;
        SkinGlassOptions.Visibility = _skinPage == "Glass" ? Visibility.Visible : Visibility.Collapsed;
        SkinLibraryOptions.Visibility = _skinPage == "Library" ? Visibility.Visible : Visibility.Collapsed;
        LyricPicker.Visibility = AppearanceProfile.Hex(p.LyricsHighlight) ? Visibility.Visible : Visibility.Collapsed;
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
                    dc.DrawImage(art, rect);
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
                    Block(baseColor,0,0,width,height,0);
                    dc.DrawEllipse(FreezeBrush(sunset),null,new Point(178,60),53,53);
                    dc.DrawGeometry(FreezeBrush(cover),null,Geometry.Parse("M0,73 L116,41 204,102 379,35 503,77 556,44 556,160 0,160 Z"));
                    dc.DrawGeometry(FreezeBrush(sea),null,Geometry.Parse("M0,109 L154,86 256,134 396,80 556,113 556,160 0,160 Z"));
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
                    Block(accent,25,24,16,16);
                    Block(text,49,28,53,7);
                    for(int i=0;i<4;i++)
                    {
                        var c = i==0 ? accent : WithAlpha(text,116);
                        Block(c,27,54+21*i,9,9,5);
                        Block(c,46,56+21*i, i%2==0 ? 49 : 68,5);
                    }
                    Block(text,163,18,94,9);
                    for(int i=0;i<4;i++) Picture(163+i*97,36,79,i%3);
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
