using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using CloudLitePlayer;
using CloudLitePlayer.Services;
using F=System.Windows.Media.TextFormattingMode;
using R=System.Windows.Media.TextRenderingMode;
using H=System.Windows.Media.TextHintingMode;
using C=System.Windows.Media.ClearTypeHint;

internal static class FontChecks {
    private sealed class TestApp:App {protected override void OnStartup(StartupEventArgs e) {}}
    [STAThread]
    static void Main(string[] args) {
        string dir=AppPaths.DataDirectory;
        if(!args.Contains("--data-dir") || Directory.Exists(dir)) throw new Exception("Fresh directory required");
        Directory.CreateDirectory(dir);
        var app=new TestApp{ ShutdownMode=ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        var w=new MainWindow();
        var root=(FrameworkElement)w.Content;
        root.Measure(new Size(1160,740));root.Arrange(new Rect(0,0,1160,740));root.UpdateLayout();
        var nav=(TextBlock)w.FindName("NavLocalMusicText");
        var lyric=(ItemsControl)w.FindName("LyricsItemsControl");
        var font=nav.FontFamily;
        Console.WriteLine($"WPF font={font.Source} size={nav.FontSize}; nav={TextOptions.GetTextFormattingMode(nav)}/{TextOptions.GetTextRenderingMode(nav)}/{TextOptions.GetTextHintingMode(nav)}; lyrics={TextOptions.GetTextFormattingMode(lyric)}/{TextOptions.GetTextRenderingMode(lyric)}/{TextOptions.GetTextHintingMode(lyric)}; SystemDPI={VisualTreeHelper.GetDpi(w).PixelsPerInchX}");
        var variants=new (string,F,R,H,C)[]{
            ("A",F.Ideal,R.ClearType,H.Auto,C.Enabled),
            ("B",F.Display,R.Grayscale,H.Auto,C.Auto)
        };
        foreach(var scale in new[]{1d,1.25,1.5,1.75,2d,1.25,1.5}){
            var dpi=new DpiScale(scale,scale);
            VisualTreeHelper.SetRootDpi(root,dpi);
            if(Math.Abs(VisualTreeHelper.GetDpi(nav).DpiScaleY-scale)>.001)throw new Exception("nav-DPI");
            w.ApplyTextDpi(dpi);
            LargeTypeChecks.Render(w,scale,dir);
            var props=(TextOptions.GetTextFormattingMode(nav),TextOptions.GetTextRenderingMode(nav),TextOptions.GetTextHintingMode(nav));
            bool low=scale<1.5;
            if(props!=(low?F.Display:F.Ideal,low?R.Grayscale:R.ClearType,H.Auto))throw new Exception("bad nav profile");
            if(TextOptions.GetTextFormattingMode(lyric)!=F.Ideal||TextOptions.GetTextHintingMode(lyric)!=H.Animated ||
                 TextOptions.GetTextRenderingMode(lyric)!=props.Item2)throw new Exception("changed lyrics");
            var labels=new[]{"NavLocalMusicText","NavLikedText","NavDailyText","NavRoamText","NavDiscoverText"};
            int checks=0;
            foreach(var widthDip in new[]{920,1160,1440}){
                root.Measure(new Size(widthDip,740));root.Arrange(new Rect(0,0,widthDip,740));root.UpdateLayout();
                foreach(var name in labels) {
                    var label=(TextBlock)w.FindName(name);
                    if(label.ActualWidth<=0 || label.ActualHeight<=0 || Math.Max(label.DesiredSize.Width-label.ActualWidth,label.DesiredSize.Height-label.ActualHeight)>1.1/scale)
                        throw new Exception($"geometry {name} {widthDip} {label.DesiredSize} {label.ActualWidth} {label.ActualHeight}");
                    checks++;
                }
            }
            Console.WriteLine($"scale={scale} inherited={props} label-layouts={checks} wpfDpi={VisualTreeHelper.GetDpi(nav).PixelsPerInchY}");
            variants[1]=("B",props.Item1,props.Item2,props.Item3,RenderOptions.GetClearTypeHint(w));
            const int row=108,width=660;
            var total=row*variants.Length;
            var board=new Canvas{Background=Brushes.White, Width=width,Height=total,UseLayoutRounding=true,SnapsToDevicePixels=true};
            VisualTreeHelper.SetRootDpi(board,dpi);
            int index=0;
            foreach(var (code,format,render,hint,clear) in variants) {
                var area=new Canvas { Width=width,Height=row };
                Canvas.SetTop(area,index++*row);
                board.Children.Add(area);
                TextOptions.SetTextFormattingMode(area,format);
                TextOptions.SetTextRenderingMode(area,render);
                TextOptions.SetTextHintingMode(area,hint);
                RenderOptions.SetClearTypeHint(area,clear);
                void Line(string text,double size,double x,double y,Brush brush,bool bold=false){
                    var elem=new TextBlock{Text=text,FontSize=size,FontFamily=font,Foreground=brush,FontWeight=bold?FontWeights.SemiBold:FontWeights.Normal};
                    Canvas.SetLeft(elem,x); Canvas.SetTop(elem,y);
                    area.Children.Add(elem);
                }
                var dark=new Border{Background=Brushes.Black,Width=width,Height=32};Canvas.SetTop(dark,72);area.Children.Add(dark);
                Line(code,15,8,6,Brushes.Black,true);
                Line("主页      每日推荐      本地音乐      我喜欢的音乐      源列表      跨平台歌单备份",13,40,6,Brushes.Black);
                Line("夜空中最亮的星    温柔    拥抱     Just My Pride   01:28    04:09",14,40,28,Brushes.Black);
                Line("专辑   ·   发行时间     知足 最真杰作选     半岛铁盒     刻在我心底的名字",12,40,50,Brushes.DimGray);
                Line("我的音乐    偏好设置    曲目排序    账号与播放设备    PureTune ULTRA",13,40,78,Brushes.White);
            }
            if(Math.Abs(VisualTreeHelper.GetDpi(board).DpiScaleY-scale)>.001)throw new Exception("board-DPI");
            board.Measure(new Size(width,total));board.Arrange(new Rect(0,0,width,total));board.UpdateLayout();
            int px=(int)(width*scale),py=(int)(total*scale);
            var target=new RenderTargetBitmap(px,py,96*scale,96*scale,PixelFormats.Pbgra32);target.Render(board);
            var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(target));using var stream=File.Create(Path.Combine(dir,$"sample-{scale*100}.png"));encoder.Save(stream);
            var pixels=new byte[px*py*4];target.CopyPixels(pixels,px*4,0);
            int h=(int)(row*scale);
            var results=new List<string>();
            for(int r=0;r<variants.Length;r++){
                int color=0,ink=0,mid=0;
                for(int y=r*h;y<r*h+72*scale;y++)for(int x=(int)(40*scale);x<px;x++){
                    int n=(y*px+x)*4;
                    int b=pixels[n],g=pixels[n+1],red=pixels[n+2];
                    if(Math.Max(b,Math.Max(g,red))-Math.Min(b,Math.Min(g,red))>4)color++;
                    if(g<250)ink++;
                    if(g>5 && g<250)mid++;
                }
                results.Add($"{variants[r].Item1}={color}/{ink}/{mid}");
            }
            if(low && !results[1]!.StartsWith("B=0/"))throw new Exception("color edges");
            if(!low)for(int y=0;y<h;y++)if(!pixels.AsSpan((y*px+(int)(40*scale))*4, (px-(int)(40*scale))*4)
                .SequenceEqual(pixels.AsSpan(((y+h)*px+(int)(40*scale))*4,(px-(int)(40*scale))*4)))throw new Exception("changed dense display");
            Console.WriteLine($"{scale*100}% colored/ink/partial "+string.Join(" ",results));
        }
        var frame = new System.Windows.Threading.DispatcherFrame();
        var check = app.Dispatcher.InvokeAsync(() => LargeTypeChecks.TestPicker(w,dir)).Task.Unwrap();
        _ = check.ContinueWith(_ => app.Dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        check.GetAwaiter().GetResult();
        Environment.Exit(0);
    }
}
