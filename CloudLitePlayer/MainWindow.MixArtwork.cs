using CloudLitePlayer.Services;
using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private static string MixArtworkFile(Guid id) =>
        Path.Combine(AppPaths.DataDirectory,"PlaylistArt",id.ToString("N")+".png");

    private static BitmapSource? ReadMixArt(string path)
    {
        if (!File.Exists(path)) return null;
        using var f = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read | FileShare.Delete);
        if (f.Length>16*1024*1024) throw new InvalidDataException();
        var source=BitmapFrame.Create(f,BitmapCreateOptions.DelayCreation,BitmapCacheOption.None);
        if (source.PixelHeight<1 || source.PixelWidth<1 ||
            source.PixelWidth*(long)source.PixelHeight>64_000_000) throw new InvalidDataException();
        f.Position=0;
        var bmp=new BitmapImage();
        bmp.BeginInit();
        bmp.StreamSource=f;
        bmp.CacheOption=BitmapCacheOption.OnLoad;
        if (source.PixelWidth>=source.PixelHeight) bmp.DecodePixelWidth=Math.Min(1024,source.PixelWidth);
        else bmp.DecodePixelHeight=Math.Min(1024,source.PixelHeight);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    internal static BitmapSource MixTile(IReadOnlyList<BitmapSource> images)
    {
        const int size=512;
        var visual=new DrawingVisual();
        using(var c=visual.RenderOpen())
        {
            int cell=images.Count>=4 ? size/2 : size;
            for(int i=0;i<(cell==size?1:4);i++)
            {
                var brush=new ImageBrush(images[i]) { Stretch=Stretch.UniformToFill };
                c.DrawRectangle(brush,null,new Rect(i%2*cell,i/2*cell,cell,cell));
            }
        }
        var target=new RenderTargetBitmap(size,size,96,96,PixelFormats.Pbgra32);
        target.Render(visual);
        target.Freeze();
        return target;
    }

    private async Task ShowMixArtwork(DeviceList list)
    {
        _heroUrl=null;
        int stamp=++_heroRequest;
        bool Current() => stamp==_heroRequest && OnMix && ActiveMix?.Key==list.Key && !_isReallyExiting;
        try
        {
            BitmapSource? image=null;
            try { image=await Task.Run(()=>ReadMixArt(MixArtworkFile(list.Key))); }
            catch(Exception ex) { DiagnosticLogger.Warn("Cover",ex.GetType().Name); }
            if (!Current()) return;
            if(image==null)
            {
                var urls=list.Songs.Take(48).Select(s=>s.ToTrackItem().CoverUrl)
                    .Where(url=>!string.IsNullOrWhiteSpace(url)).Take(4).ToArray();
                if (urls.Length==0) { HideHeroCover();return; }
                if (urls.Length<4) { await LoadHeroCoverAsync(urls[0]);return; }
                var pics=await Task.WhenAll(urls.Distinct().Select(url=>_imageCache.GetImageAsync(url,320)));
                if (!Current()) return;
                var sources=urls.Distinct().Zip(pics).ToDictionary(x=>x.First,x=>x.Second);
                var good=urls.Select(url=>sources[url]).OfType<BitmapSource>().ToList();
                if(good.Count==0) { HideHeroCover();return; }
                image=good.Count>=4 ? MixTile(good) : good[0];
            }
            HeroCoverBorder.Visibility=Visibility.Visible;
            ShowHeroImage(image);
        }
        catch(Exception ex) { if(Current()) HideHeroCover();DiagnosticLogger.Warn("Cover",ex.GetType().Name); }
    }

    private async void MixCover_Click(object sender,RoutedEventArgs e)
    {
        if (!OnMix || ActiveMix is not { } list) return;
        string path=MixArtworkFile(list.Key);
        try
        {
            if(File.Exists(path) && await ConfirmOrderAsync("恢复自动封面？","只移除此歌单的自定义封面副本。选择取消可换一张图片。","恢复自动"))
            {
                File.Delete(path);
            }
            else
            {
                var open=new OpenFileDialog { Filter="图片文件|*.png;*.jpg;*.jpeg;*.bmp",Title="选择本机歌单封面" };
                if(open.ShowDialog(this)!=true) return;
                string original=open.FileName;
                await Task.Run(()=>{
                    var bmp=ReadMixArt(original) ?? throw new InvalidDataException();
                    var png=new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(MixTile([bmp])));
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var tmp=path+"."+Guid.NewGuid().ToString("N");
                    try
                    {
                        using(var stream=File.Create(tmp)) png.Save(stream);
                        File.Move(tmp,path,true);
                    }
                    finally { if(File.Exists(tmp)) File.Delete(tmp); }
                });
            }
            if (OnMix && ActiveMix?.Key==list.Key) await ShowMixArtwork(ActiveMix);
        }
        catch(Exception) { ShowToast("封面保存失败，请选择 16 MB 以内的有效图片"); }
    }
}
