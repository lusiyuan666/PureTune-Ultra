using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ShapePath = System.Windows.Shapes.Path;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private Window? _compact;
    private void Compact_Click(object sender, RoutedEventArgs e)
    {
        if (_compact != null) { _compact.Close(); return; }
        var panel=new Window
        {
            WindowStyle=WindowStyle.None, ResizeMode=ResizeMode.NoResize, ShowActivated=false, ShowInTaskbar=false,
            SizeToContent=SizeToContent.Manual, Width=394, Height=104, Topmost=true,
            AllowsTransparency=true, Background=Brushes.Transparent, Title="PureTune · 迷你播放",
            WindowStartupLocation=WindowStartupLocation.Manual, FontFamily=FontFamily
        };
        var area=SystemParameters.WorkArea;
        panel.Left=area.Right-panel.Width-22;
        panel.Top=area.Bottom-panel.Height-22;
        var grid=new Grid();
        panel.Content=new Border { CornerRadius=new CornerRadius(19), Padding=new Thickness(12),
            Background=(Brush)FindResource("ThemeSettingsBgBrush"), BorderBrush=(Brush)FindResource("ThemeBorderBrush"),
            BorderThickness=new Thickness(1), Child=grid };
        var art=new Image { Width=76,Height=76,Stretch=Stretch.UniformToFill,Clip=new RectangleGeometry(new Rect(0,0,76,76),11,11),
            HorizontalAlignment=HorizontalAlignment.Left,Cursor=Cursors.Hand,ToolTip="返回主窗口" };
        art.MouseLeftButtonUp+=(_,args)=>{ args.Handled=true; Show(); if(WindowState==WindowState.Minimized) WindowState=WindowState.Normal; Activate(); };
        grid.Children.Add(art);
        var right=new Grid { Margin=new Thickness(89,0,0,0) };
        grid.Children.Add(right);
        var title=new TextBlock { FontSize=14, FontWeight=FontWeights.SemiBold, TextTrimming=TextTrimming.CharacterEllipsis,
            Margin=new Thickness(0,0,0,0), VerticalAlignment=VerticalAlignment.Top, Foreground=(Brush)FindResource("ThemeTextPrimary") };
        right.Children.Add(title);
        var clock=new LyricWordClock();
        var tint=(SolidColorBrush)FindResource("ThemeTextSecondary");
        clock.SetRestingInk(tint.Color);
        var motion=new TranslateTransform();
        var ink=new KaraokeText { FontSize=14,FontFamily=FontFamily,LineHeight=23,Clock=clock,Foreground=tint,
            Highlight=(Brush)FindResource("ThemeAccentBrush"),RenderTransform=motion };
        var clip=new Canvas { Height=25, ClipToBounds=true, Margin=new Thickness(0,-8,0,0), Children={ink} };
        clip.VerticalAlignment=VerticalAlignment.Center;
        right.Children.Add(clip);
        var buttons=new StackPanel { Orientation=Orientation.Horizontal, VerticalAlignment=VerticalAlignment.Bottom };
        right.Children.Add(buttons);
        Button Make(string label,object content,RoutedEventHandler click)
        {
            var b=new Button { Width=36,Height=27,Style=(Style)FindResource("IconButtonStyle"),ToolTip=label,
                Foreground=(Brush)FindResource("ThemeTextPrimary"),Content=content,Padding=new Thickness(0) };
            System.Windows.Automation.AutomationProperties.SetName(b,label);
            b.Click+=click; buttons.Children.Add(b);return b;
        }
        ShapePath Icon(string id) => new() { Data=(Geometry)FindResource(id), Width=13, Height=13,
            Stretch=Stretch.Uniform, Fill=(Brush)FindResource("ThemeIconFill") };
        Make("上一首",Icon("IconPrevGeometry"),PrevBtn_Click);
        var play=Icon("IconPlayGeometry");
        Make("播放或暂停",play,PlayPauseBtn_Click);
        Make("下一首",Icon("IconNextGeometry"),NextBtn_Click);
        var pin=Make("切换置顶","置顶",(s,_)=>{panel.Topmost=!panel.Topmost; ((Button)s).Content=panel.Topmost?"置顶":"普通";});
        pin.Width=56;pin.Margin=new Thickness(67,0,0,0);
        Make("关闭迷你播放","×",(_,_)=>panel.Close());
        panel.MouseLeftButtonDown+=(_,args)=>{
            if (art.IsMouseOver || buttons.IsMouseOver || args.ButtonState!=MouseButtonState.Pressed) return;
            try { panel.DragMove(); } catch(InvalidOperationException) { }
        };
        panel.KeyDown+=(_,args)=>{ if(args.Key==Key.Escape) panel.Close(); };
        var timer=new DispatcherTimer(DispatcherPriority.Background);
        var fallback=new LyricLine();
        void Refresh(object? _,EventArgs args)
        {
            bool playing=_player.IsPlaying;
            var pos=LyricPlaybackPosition;
            var interval=TimeSpan.FromMilliseconds(playing?1000d/60:300);
            if(timer.Interval!=interval) timer.Interval=interval;
            var song=_pendingResumeTrack ?? _player.CurrentTrack;
            title.Text=song?.Name ?? MiniTitleText.Text;
            play.Data=PlayPauseIcon.Data;
            art.Source=MiniCoverImage.Source;
            int i=FindActiveLyric(pos);
            if(i<0 && fallback.Text!=(song?.Artists ?? "PureTune Ultra")) fallback=new LyricLine { Text=song?.Artists ?? "PureTune Ultra" };
            var line=i>=0 ? _lyrics[i] : fallback;
            if(!ReferenceEquals(ink.DataContext,line))
            {
                motion.X=0;
                ink.DataContext=line;
            }
            if(clock.SweepPace!=_wordClock.SweepPace) clock.SetPace(_wordClock.SweepPace);
            clock.Sync((pos-_lyricOffset).TotalMilliseconds,false);
            ink.Singing=i>=0 && (line.Words.Count>0 || pos>=WholeLineOnset(line));
            var extent=ink.ActualWidth-clip.ActualWidth;
            if(i>=0 && extent>0)
            {
                var start=WholeLineOnset(line);
                var end=i+1<_lyrics.Count ? LyricCueTime(i+1) : _player.Duration;
                var progress=Math.Clamp((pos-start).TotalMilliseconds/Math.Max(1,(end-start).TotalMilliseconds),0,1);
                motion.X=-extent*Math.Clamp((progress-.12)/.76,0,1);
            }
            else motion.X=0;
        }
        void Shutdown(object? _,EventArgs args) => panel.Close();
        Closed+=Shutdown;
        panel.Closed+=(_,_)=>{
            timer.Stop(); timer.Tick-=Refresh;clock.Stop();Closed-=Shutdown;
            _compact=null;
        };
        _compact=panel;
        timer.Tick+=Refresh;
        Refresh(null,EventArgs.Empty);
        panel.Show();
        timer.Start();
    }
}
