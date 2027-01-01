using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudLitePlayer;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class LargeTypeChecks
{
    static void Must(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
    }

    static void Layout(FrameworkElement root, double width, double height)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
    }

    static IEnumerable<GlyphRun> Runs(Drawing drawing)
    {
        if (drawing is GlyphRunDrawing glyph) yield return glyph.GlyphRun;
        if (drawing is DrawingGroup group)
            foreach (Drawing d in group.Children)
                foreach (var run in Runs(d)) yield return run;
    }

    // Measure both axes in an unscaled, neutral-colour crop. A blank image or
    // a blurred-out label can have few hard transitions, so also check coverage.
    static (int hard, int white, int partial) Edges(BitmapSource page, Int32Rect area)
    {
        int stride = area.Width * 4;
        var pixels = new byte[stride * area.Height];
        page.CopyPixels(area, pixels, stride, 0);
        int hard = 0, white = 0, partial = 0;
        for (int y = 1; y < area.Height; y++)
        for (int x = 1; x < area.Width; x++)
        {
            int i = y * stride + x * 4 + 1;
            int value = pixels[i];
            if (value > 240) white++;
            if (value is > 10 and < 245) partial++;
            if (Math.Abs(value - pixels[i - 4]) > 236) hard++;
            if (Math.Abs(value - pixels[i - stride]) > 236) hard++;
        }
        return (hard, white, partial);
    }

    static void CheckDesktop(MainWindow w, double scale)
    {
        var desktop = new DesktopLyricsWindow();
        // Start on a dense display while the player stays on a low-DPI display.
        VisualTreeHelper.SetRootDpi(desktop, new DpiScale(2, 2));
        w.ApplyDesktopFont(desktop);
        Must(!desktop.MainFace.Source.Contains("Source Han Sans"), "desktop follows wrong monitor");
        VisualTreeHelper.SetRootDpi(desktop, new DpiScale(scale, scale));
        Must(desktop.MainFace == PlayerFonts.BuiltIn &&
             desktop.TranslationFace == PlayerFonts.BuiltIn, "desktop did not switch to low-DPI font");
        var cue = new CloudLitePlayer.Models.LyricLine { Text = "光落在窗边" };
        desktop.SetLyricsList([cue], null);
        desktop.UpdateActiveLine(0, cue);
        var root = (Grid)desktop.Content;
        root.Background = Brushes.Black;
        // Normalize the user opacity so the white > 240 threshold measures glyph coverage.
        desktop.LyricsContentContainer.Opacity = 1;
        // Offscreen rendering starts below the window. Include its visual hint as on screen.
        TextOptions.SetTextHintingMode(root, TextOptions.GetTextHintingMode(desktop));
        VisualTreeHelper.SetRootDpi(root, new DpiScale(scale, scale));
        const int width = 400, height = 160;
        (int hard, int white, int partial) Measure()
        {
            Layout(root, width, height);
            int px = (int)(width * scale), py = (int)(height * scale);
            var page = new RenderTargetBitmap(px, py, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            page.Render(root);
            return Edges(page, new Int32Rect(0, 0, px, py));
        }

        var current = Measure();
        TextOptions.SetTextHintingMode(desktop.ActiveText!, TextHintingMode.Animated);
        var reference = Measure();
        VisualTreeHelper.SetRootDpi(desktop, new DpiScale(1.5, 1.5));
        Must(!desktop.TranslationFace.Source.Contains("Source Han Sans"), "desktop did not restore native font");
        desktop.Close();
        Console.WriteLine($"Desktop lyric {scale * 100}% hard edges {reference.hard} -> {current.hard}, intermediate {reference.partial} -> {current.partial}");
        Must(current.white > 200 && current.partial > 200, "desktop lyric missing or indistinct");
        Must(current.hard < reference.hard && current.partial >= current.white * .55, "desktop lyric edge regression");
    }

    internal static void Render(MainWindow w, double scale, string dir)
    {
        var heading = w.ArtistHeroNameText;
        var lyrics = w.LyricsItemsControl;
        var low = scale < 1.5;
        if (low) CheckDesktop(w, scale);
        Must(TextOptions.GetTextHintingMode(w.MiniCredits) == TextHintingMode.Animated, "compact playback credits");
        foreach (TextBlock title in new[] { heading, w.BigTitleText, w.DiscoverGreetingText, w.ViewTitleText,
                     w.LocalHeroInitial, w.PreferencesHeading, w.PanelTitle, (TextBlock)w.SkinLit.Parent, w.FontSample, w.LoginTitleText })
        {
            Must(TextOptions.GetTextFormattingMode(title) == TextFormattingMode.Ideal &&
                 TextOptions.GetTextHintingMode(title) == TextHintingMode.Animated &&
                 TextOptions.GetTextRenderingMode(title) == TextRenderingMode.Grayscale,
                 $"heading profile at {scale * 100}%: {title.Name} {title.Text}");
        }
        var board = new Canvas { Width = 660, Height = 224, Background = Brushes.White };
        var depth = new LyricDepthPresenter { Child = new TextBlock { Text = string.Empty } };
        board.Children.Add(depth);
        VisualTreeHelper.SetRootDpi(board, new DpiScale(scale, scale));
        Layout(board,660,224);
        depth.Radius = 2;
        Must((depth.CacheMode == null) == low, $"shallow blur cache {scale}, actual {VisualTreeHelper.GetDpi(depth).DpiScaleY}, radius {depth.Radius}, mode {depth.CacheMode}");
        depth.Radius = 0;
        Must(depth.CacheMode == null, "active lyric cache");

        var line = new LyricLine { Text = "光落在窗边", Words = Enumerable.Range(0,5)
            .Select(i => new LyricWord(i,1,300*i,300)).ToArray() };
        var rows = new List<KaraokeText>();
        for (int row = 0; row < 2; row++)
        {
            int top = row * 112;
            var artist = new TextBlock { Text = "小霞", FontSize = heading.FontSize, FontWeight = heading.FontWeight,
                FontFamily = heading.FontFamily, Foreground = Brushes.Black, UseLayoutRounding = true, SnapsToDevicePixels = true };
            TextOptions.SetTextFormattingMode(artist, row == 0 && low ? TextFormattingMode.Display : TextOptions.GetTextFormattingMode(heading));
            TextOptions.SetTextRenderingMode(artist, TextOptions.GetTextRenderingMode(heading));
            TextOptions.SetTextHintingMode(artist, row == 0 ? TextHintingMode.Auto : TextOptions.GetTextHintingMode(heading));
            var dark = new Border { Background = new SolidColorBrush(Color.FromRgb(28,30,32)), Width = 458, Height = 110 };
            var lyric = new KaraokeText { Clock = new LyricWordClock(), DataContext = line,
                FontFamily = row == 0 ? w.FontFamily : lyrics.FontFamily, FontSize = 43.25, LineHeight = 57,
                Foreground = Brushes.White, FontWeight = FontWeights.Bold, Singing = true };
            TextOptions.SetTextFormattingMode(lyric, TextOptions.GetTextFormattingMode(lyrics));
            TextOptions.SetTextRenderingMode(lyric, TextOptions.GetTextRenderingMode(lyrics));
            TextOptions.SetTextHintingMode(lyric, TextOptions.GetTextHintingMode(lyrics));
            rows.Add(lyric);
            Place(artist, 44, top+42);
            Place(new TextBlock { Text = row == 0 ? "对照" : "当前", Foreground = Brushes.DimGray, FontSize = 13 }, 44, top+14);
            Place(dark, 202, top);
            Place(lyric, 230, top+23);
        }
        void Place(UIElement el, double x, double y)
        {
            Canvas.SetLeft(el,x); Canvas.SetTop(el,y); board.Children.Add(el);
        }
        VisualTreeHelper.SetRootDpi(board, new DpiScale(scale, scale));
        Layout(board,660,224);
        foreach (var row in rows) row.ShowPosition(790);
        var img = new RenderTargetBitmap((int)(660*scale),(int)(224*scale),96*scale,96*scale,PixelFormats.Pbgra32);
        img.Render(board);
        var runs = Runs(VisualTreeHelper.GetDrawing(rows[1])).ToArray();
        Must(runs.Length >= 5 && runs.All(r=>r.GlyphIndices.All(i=>i!=0)), "missing timed lyric glyphs");
        if (low) Must(runs.All(r=>r.GlyphTypeface.FontUri.ToString().Contains("SourceHanSansCN-Bold",StringComparison.OrdinalIgnoreCase)), "bundled bold not used: "+runs[0].GlyphTypeface.FontUri);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(img));
        using (var file = File.Create(Path.Combine(dir,$"titles-{scale*100}.png"))) png.Save(file);
        var artistArea = new Int32Rect((int)(30 * scale), (int)(36 * scale), (int)(103 * scale), (int)(60 * scale));
        var reference = Edges(img, artistArea);
        artistArea.Y += (int)(112 * scale);
        var current = Edges(img, artistArea);
        Console.WriteLine($"Artist hard transitions at {scale * 100}%: {reference.hard} -> {current.hard}");
        Must(current.partial > 100 && current.hard <= reference.hard, "artist edge regression");
        if (scale == 1)
        {
            var clock = Stopwatch.StartNew();
            for (int i=0;i<3000;i++) rows[1].ShowPosition(i%240*6.25);
            Console.WriteLine($"3,000 word-clock updates {clock.Elapsed.TotalMilliseconds:F2}ms (no screen presentation)");
        }
        var next = rows[1];
        next.Singing = false;
        Layout(board,660,224);
        next.Prepare();
        var old = next.Clock.Next;
        Must(old!=null, "prepare");
        VisualTreeHelper.SetRootDpi(board,new DpiScale(scale+.25,scale+.25));
        Layout(board,660,224);
        next.Prepare();
        Must(next.Clock.Next!=null && next.Clock.Next!=old, "stale shaped line after DPI change");
    }

    // Exercise the actual WPF title and the DataTemplate, with the reported screen size.
    // This is a software-rendered presentation check, not a desktop frame-rate measurement.
    static void CheckLayout1080(MainWindow w)
    {
        var root = (FrameworkElement)w.Content;
        var dpi = new DpiScale(1,1);
        VisualTreeHelper.SetRootDpi(root,dpi);
        w.ApplyTextDpi(dpi);
        w.ArtistProfileView.Visibility = Visibility.Visible;
        w.ArtistHeroNameText.Text = "小霞";
        Layout(root,1920,1032);
        Must(w.ArtistHeroNameText.ActualWidth>=40 && w.ArtistHeroNameText.ActualHeight>=25,"artist title geometry");
        w.ArtistProfileView.Visibility = Visibility.Collapsed;
        w.ImmersiveLyricsLayer.Visibility = Visibility.Visible;
        w.ImmersiveLyricsLayer.Opacity = 1;
        w.BigTitleText.Text = "秘密";
        var line = new LyricLine { Text = "光落在窗边", IsActive = true, Translation="测试译文",
            ShowTranslation = true, Romanization="guang luo zai chuang bian", ShowRomanization = true,
            Words = Enumerable.Range(0,5).Select(i=>new LyricWord(i,1,300*i,300)).ToArray() };
        w.LyricsItemsControl.ItemsSource=new[]{line};
        Layout(root,1920,1032);
        var item = w.LyricsItemsControl.ItemContainerGenerator.ContainerFromIndex(0);
        var text = Find<KaraokeText>(item);
        Must(text is { Singing:true, ActualHeight: > 0 } && text.FontSize > 40, "real lyric layout");
        var page = new RenderTargetBitmap(1920,1032,96,96,PixelFormats.Pbgra32);
        text!.ShowPosition(660);
        page.Render(w.ImmersiveLyricsLayer);
        string ActiveFace() => Runs(VisualTreeHelper.GetDrawing(text)).First().GlyphTypeface.FontUri.ToString();
        Must(ActiveFace().Contains("SourceHan",StringComparison.OrdinalIgnoreCase),"actual lyric font inheritance "+ActiveFace());
        w.SetPlayerFont(true,PlayerFonts.Follow);
        Layout(root,1920,1032);
        page.Render(w.ImmersiveLyricsLayer);
        Must(!ActiveFace().Contains("SourceHan",StringComparison.OrdinalIgnoreCase),"active lyric stale after change");
        w.LyricsItemsControl.ItemsSource=null;
        w.ImmersiveLyricsLayer.Visibility=Visibility.Collapsed;
        w.SetPlayerFont(true,"");
        Console.WriteLine("PASS 1920x1032 WPF artist and active lyric, romanization, translation, live font change");
    }

    static T? Find<T>(DependencyObject parent) where T:DependencyObject
    {
        if (parent is T b) return b;
        for (int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
            if (Find<T>(VisualTreeHelper.GetChild(parent,i)) is T child) return child;
        return null;
    }

    internal static async Task TestPicker(MainWindow w, string dir)
    {
        CheckLayout1080(w);
        var faces = await Task.Run(PlayerFonts.List);
        Must(faces.Length>1, "no system fonts");
        var basic = faces.First(f=>f.Id=="system:Segoe UI");
        var resolved = PlayerFonts.Resolve(basic.Id,out _);
        Must(resolved!=null, "resolve system family");
        Must(PlayerFonts.Resolve("font:../Fonts|junk",out _)==null &&
             PlayerFonts.Resolve("system:https://invalid/#Test",out _)==null &&
             PlayerFonts.Resolve("system:PureTune_No_Such_Family",out _)==null, "invalid font accepted");
        var bad = Path.Combine(dir, "not-font.ttf");
        File.WriteAllText(bad,"not a font file");
        try { PlayerFonts.Import(bad); throw new Exception("bad font"); }
        catch(InvalidDataException) {}
        string fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        // Exercise the same OTF parser as the file dialog, with a redistributable source.
        var otf = Path.Combine(dir, "思源 兼容.otf");
        using (var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/Fonts/SourceHanSansCN-Regular.otf")).Stream)
        using (var copy = File.Create(otf)) stream.CopyTo(copy);
        foreach (var f in new[]{otf,"arial.ttf","msyh.ttc"})
        {
            var original = Path.Combine(fonts,f);
            if (!File.Exists(original)) continue;
            var temp = Path.Combine(dir, "字体 测试"+Path.GetExtension(f));
            File.Copy(original,temp);
            var first = await Task.Run(()=>PlayerFonts.Import(temp));
            var second = await Task.Run(()=>PlayerFonts.Import(temp));
            File.Delete(temp);
            Must(first.SequenceEqual(second) && first.Length>0,"repeat font import");
            Must(PlayerFonts.Resolve(first[0].Id,out _) is not null, "portable font resolution");
            var all = await Task.Run(PlayerFonts.List);
            Must(all.Count(x=>x.Id==first[0].Id)==1,"import duplicate");
            w.SetPlayerFont(true,first[0].Id);
            Must(w.LyricsItemsControl.FontFamily.BaseUri?.IsFile==true, "imported lyric family");
            var test = new TextBlock { Text = "晴天 ABC", FontFamily = w.LyricsItemsControl.FontFamily, FontSize = 23 };
            Layout(test,240,60);
            var runs = Runs(VisualTreeHelper.GetDrawing(test)).ToArray();
            Must(runs.Any(r=>r.GlyphTypeface.FontUri.LocalPath.StartsWith(dir,StringComparison.OrdinalIgnoreCase)) &&
                runs.All(r=>r.GlyphIndices.All(index=>index!=0)), "imported glyphs or mixed language fallback");
            Console.WriteLine($"PASS {Path.GetExtension(f)} copy, resolve, deduplicate: {first.Length} families");
        }
        w.SetPlayerFont(false,basic.Id);
        w.SetPlayerFont(true,PlayerFonts.SourceHan);
        Must(w.ArtistHeroNameText.FontFamily.Source.StartsWith("Segoe UI"),"interface selection");
        Must(w.LyricsItemsControl.FontFamily.Source.Contains("Source Han Sans"),"independent lyric selection");
        for (int i=0;i<50 && AppSettingsService.Load().LyricsFont != PlayerFonts.SourceHan;i++) await Task.Delay(20);
        var saved = AppSettingsService.Load();
        Must(saved.LyricsFont==PlayerFonts.SourceHan && saved.InterfaceFont==basic.Id,"font persistence");
        var restored = new MainWindow();
        Must(restored.FontFamily.Source==w.FontFamily.Source && restored.LyricsItemsControl.FontFamily.Source==w.LyricsItemsControl.FontFamily.Source,"new window restored preferences");
        var desktop = new DesktopLyricsWindow();
        w.ApplyDesktopFont(desktop);
        Must(desktop.MainFace.Source.Contains("Source Han Sans"), "desktop lyric selection");
        w.SetPlayerFont(true, PlayerFonts.Follow);
        Must(w.LyricsItemsControl.FontFamily==w.FontFamily,"follow interface");
        w.ApplyDesktopFont(desktop);
        VisualTreeHelper.SetRootDpi(desktop, new DpiScale(1, 1));
        Must(desktop.MainFace == w.FontFamily, "DPI switch replaced follow-interface choice");
        desktop.Close();
        w.SettingsBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(360);
        w.PrefTabs.Children.OfType<Button>().Single(b => (string)b.Tag == "Fonts")
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Layout((FrameworkElement)w.Content,920,600);
        Must(w.FontSettingsSection.Visibility == Visibility.Visible, "font preferences route");
        w.ChooseLyricsFont.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (int i=0;i<100 && w.FontChoiceList.Items.Count==0;i++) await Task.Delay(30);
        Must(w.FontChoiceList.Items.Count>3,"font chooser empty");
        int totalChoices=w.FontChoiceList.Items.Count;
        w.FontSearch.Text="no-matching-font-1266";
        w.FontSearch.Text="思源黑体";
        for (int i=0;i<50 && w.FontChoiceList.Items.Count==totalChoices;i++) await Task.Delay(30);
        Must(w.FontChoiceList.Items.Count>0 && w.FontChoiceList.Items.Count<totalChoices,"search final filter");
        w.FontSearch.Text="";
        for (int i=0;i<50 && w.FontChoiceList.Items.Count!=totalChoices;i++) await Task.Delay(30);
        Must(w.FontChoiceList.Items.Count==totalChoices,"clear font search");
        Layout((FrameworkElement)w.Content,920,600);
        Must(w.FontChoiceList.ActualWidth>100 && w.FontChoiceList.ActualHeight>0,"font chooser layout");
        var panel = w.FontSettingsSection;
        w.SettingsScroll.ScrollToVerticalOffset(panel.TranslatePoint(new Point(), w.SettingsScroll).Y + w.SettingsScroll.VerticalOffset);
        Layout((FrameworkElement)w.Content,1160,820);
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        panel.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(panel.ActualWidth*1.5),(int)Math.Ceiling(panel.ActualHeight*1.5),144,144,PixelFormats.Pbgra32);
        var paper = new DrawingVisual();
        using (var dc = paper.RenderOpen())
        {
            var box = new Rect(panel.RenderSize);
            dc.DrawRectangle(Brushes.WhiteSmoke, null, box);
            dc.DrawRectangle(new VisualBrush(panel) { Stretch = Stretch.None, AlignmentY = AlignmentY.Top }, null, box);
        }
        image.Render(paper);
        var preview = new PngBitmapEncoder();
        preview.Frames.Add(BitmapFrame.Create(image));
        using(var file=File.Create(Path.Combine(dir,"picker.png"))) preview.Save(file);
        Must(w.FontChoiceList.ItemContainerGenerator.ContainerFromIndex(0)!=null,"choice not rendered");
        var row = (ListBoxItem)w.FontChoiceList.ItemContainerGenerator.ContainerFromIndex(2);
        var button = Find<Button>(row);
        Must(button != null, "font button missing");
        button!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Must(w.FontChooser.Visibility == Visibility.Collapsed && w.LyricsItemsControl.FontFamily.Source.Contains("Source Han Sans"),"apply picked font");
        w.SetPlayerFont(false,"");
        w.SetPlayerFont(true,"");
        Console.WriteLine($"PASS {faces.Length} fonts, selector, filtering, follow, reset, persistence");
    }
}
