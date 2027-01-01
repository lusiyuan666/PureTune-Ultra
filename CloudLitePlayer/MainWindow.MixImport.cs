using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private MixPlan? _lastMix;
    private bool _importing;

    private async void MergeLists_Click(object sender, RoutedEventArgs e)
    {
        if (_importing || _savingDevice || _skeletonActive) { ShowToast("请等待列表加载完成"); return; }
        _importing = true;
        try
        {
            bool device = OnMix;
            var page = !device && sender == ImportPage ? _allTracksInView.ToList() : null;
            string title = ViewTitleText.Text;
            var book = await Task.Run(_devices.Load);
            if (_isReallyExiting || !IsVisible) return;
            var net = _api.CurrentUser.UserId;
            var qq = Account(MusicSource.QQ);
            bool Fresh() => net == _api.CurrentUser.UserId && qq == Account(MusicSource.QQ) && !_isReallyExiting;
            var dialog = new MixPicker(this, book, device ? _mixKey : Guid.Empty, page, title, _lastMix?.After == book);
            dialog.GetLists = async (source, token) =>
            {
                if (!Fresh()) throw new OperationCanceledException();
                if (source == MusicSource.QQ && (qq.Length == 0 || _qq.NeedsLogin) ||
                    source == MusicSource.Netease && !_api.CurrentUser.IsLoggedIn)
                    throw new InvalidOperationException("请先登录对应的音乐平台。");
                var results = source == MusicSource.QQ ? await _qq.GetUserPlaylistsAsync(token) :
                    await _api.GetUserPlaylistsAsync(net,token);
                if (!Fresh()) throw new OperationCanceledException();
                return results.Where(x=>x.Source == source).ToList();
            };
            dialog.Prepare = async (selection, token) =>
            {
                List<TrackItem> all = [];
                int skipped = 0;
                var library = selection.Any(x=> x is string) ? await _localMusicLibrary.LoadAsync() : null;
                foreach (var item in selection)
                {
                    token.ThrowIfCancellationRequested();
                    if (!Fresh()) throw new OperationCanceledException();
                    switch (item)
                    {
                        case DeviceList d: all.AddRange(d.Songs.Select(s=>s.ToTrackItem())); break;
                        case List<TrackItem> songs: all.AddRange(songs); break;
                        case string file when file.Length == 0: all.AddRange(library!); break;
                        case string file:
                            var preview = await Task.Run(()=> DevicePlaylistStore.Preview(file,library!,net),token);
                            skipped += preview.Skipped;
                            all.AddRange(preview.Book.Lists.SelectMany(x=>x.Songs).Select(s=>s.ToTrackItem()));
                            break;
                        case PlaylistItem p:
                            var remote = p.Source == MusicSource.QQ ?
                                await _qq.GetPlaylistSongsAsync(p.ExternalId,p.ExternalKind,token,requireComplete:true) :
                                await _api.GetPlaylistTracksAsync(p.Id,token,requireComplete:true);
                            if (remote.Count == 0) throw new InvalidOperationException("歌单为空或无权读取，请核对所选歌单和登录状态。");
                            all.AddRange(remote);
                            break;
                    }
                    if (all.Count > 100000) throw new InvalidOperationException("一次最多读取十万条，请分批导入。");
                }
                Guid key = dialog.Key;
                string name = dialog.NewName;
                return await Task.Run(()=>MixPlan.Prepare(book,key,name,all,net,skipped),token);
            };
            if (dialog.ShowDialog() != true) return;
            if (!Fresh()) { ShowToast("账号已切换，请重新选择歌单"); return; }
            if (dialog.Undo && _lastMix is { } last && ReferenceEquals(book,last.After))
            {
                if (await SaveDevice(book,last.Before)) { _lastMix = null; RenderDevice(); ShowToast("已撤销上次合并"); }
            }
            else if (dialog.Plan is { Added: > 0 } plan && await SaveDevice(book,plan.After))
            {
                _lastMix = plan;
                if (OnMix) { _mixKey = plan.Target.Key; RenderDevice(); }
                ShowToast($"「{plan.Target.Name}」已新增 {plan.Added} 首 · 仅保存在本机");
            }
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("Mix",ex.GetType().Name);
            ShowToast("无法完成合并，请检查歌单文件和本机权限");
        }
        finally { _importing = false; }
    }
}

internal sealed class MixPicker : Window
{
    internal Func<MusicSource,CancellationToken,Task<List<PlaylistItem>>> GetLists = null!;
    internal Func<List<object>,CancellationToken,Task<MixPlan>> Prepare = null!;
    private readonly ComboBox _targets = new(), _platform = new();
    private readonly TextBox _name = new() { MaxLength=40, Text="合并歌单" }, _ids = new() { MaxLength=16384, AcceptsReturn=true, Height=62, VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
    private readonly StackPanel _choices = new(), _body = new();
    private readonly TextBlock _status = new() { TextWrapping=TextWrapping.Wrap, Margin=new(0,10,0,10) };
    private readonly Button _next, _back;
    private readonly CancellationTokenSource _life = new();
    internal Guid Key => (_targets.SelectedItem as DeviceList)?.Key ?? Guid.Empty;
    internal string NewName => _name.Text;
    internal MixPlan? Plan { get; private set; }
    internal bool Undo { get; private set; }

    internal MixPicker(Window owner, DeviceBook book,Guid key,List<TrackItem>? page,string title,bool undo)
    {
        Owner=owner; Title="合并导入歌单"; ShowInTaskbar=false;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        Width=560; Height=Math.Min(690,SystemParameters.WorkArea.Height-20); MinWidth=430; MinHeight=360;
        Background=(Brush)owner.FindResource("ThemeSettingsBgBrush");
        Foreground=(Brush)owner.FindResource("ThemeTextPrimary");
        FontFamily=owner.FontFamily; FontSize=14;
        var layout=new DockPanel { Margin=new(21,14,21,18) };
        Content=layout;
        Button Action(string text, RoutedEventHandler click,bool primary=false)
        {
            var b=new Button { Content=text, Margin=new(0,0,6,4), Padding=new(12,7,12,7),
                Style=(Style)owner.FindResource(primary?"AccentButtonStyle":"IconButtonStyle") };
            if (!primary) { b.Foreground=Foreground; b.Background=(Brush)owner.FindResource("ThemeSurfaceBrush"); }
            b.Click+=click;
            return b;
        }
        var bar=new WrapPanel { HorizontalAlignment=HorizontalAlignment.Right };
        DockPanel.SetDock(bar,Dock.Bottom); layout.Children.Add(bar);
        _back=Action("返回选择",(_,_)=>{ Plan=null; Undo=false; SetMode(false,false); _status.Text="请重新预览后确认"; });
        _next=Action("预览合并",Next,true);
        bar.Children.Add(_back); bar.Children.Add(Action("取消",(_,_)=>Close())); bar.Children.Add(_next);
        DockPanel.SetDock(_status,Dock.Bottom);layout.Children.Add(_status);
        layout.Children.Add(new ScrollViewer { Content=_body, VerticalScrollBarVisibility=ScrollBarVisibility.Auto });
        void Label(string value) => _body.Children.Add(new TextBlock { Text=value,FontWeight=FontWeights.SemiBold,Margin=new(0,10,0,7) });
        Label("保存到本机歌单");
        _targets.DisplayMemberPath="Name";
        _targets.Items.Add(new DeviceList(Guid.Empty,"＋ 新建歌单",[]));
        foreach (var list in book.Lists) _targets.Items.Add(list);
        _targets.SelectionChanged+=(_,_)=>_name.Visibility=Key==Guid.Empty ? Visibility.Visible:Visibility.Collapsed;
        _targets.SelectedIndex=book.Lists.FindIndex(x=>x.Key==key)+1;
        foreach(var control in new Control[]{_targets,_name,_platform,_ids})
        { control.Padding=new Thickness(8,5,8,5); control.Margin=new Thickness(0,0,5,5); }
        _body.Children.Add(_targets); _body.Children.Add(_name);
        Label("选择来源 · 按列表顺序合并");
        var row=new WrapPanel();
        foreach(var source in new[]{MusicSource.Netease,MusicSource.QQ})
            row.Children.Add(Action(source==MusicSource.QQ?"读取 QQ 歌单":"读取网易云歌单",async(sender,_)=>{
                var b=(Button)sender;
                await Run(async token=>{
                    var items=await GetLists(source,token);
                    token.ThrowIfCancellationRequested();
                    foreach(var x in items) Add((source==MusicSource.QQ?"QQ":"网易云")+" · "+x.Name,x);
                    b.Visibility=items.Count==0?Visibility.Visible:Visibility.Collapsed;
                    _status.Text=$"已读取 {items.Count} 个歌单，请勾选需要合并的歌单。";
                });
            }));
        row.Children.Add(Action("选择 JSON",(_,_)=>{
            var open=new OpenFileDialog { Filter="Ultra 本机歌单备份|*.json",Multiselect=true };
            if(open.ShowDialog(this)==true)
                foreach(string f in open.FileNames) Add("备份 · "+Path.GetFileName(f),f,true);
        }));
        _body.Children.Add(row); _body.Children.Add(_choices);
        if (page is {Count:>0}) Add($"当前列表 · {title}（已加载 {page.Count} 首）",page,true);
        Add("本地曲库 · 已入库的全部音乐","");
        foreach(var x in book.Lists) Add($"本机 · {x.Name}（{x.Songs.Count} 首）",x);
        Label("歌单链接或数字 ID · 每行一条，链接自动识别平台");
        _platform.ItemsSource=new[]{"数字 ID 属于网易云","数字 ID 属于 QQ 音乐"};_platform.SelectedIndex=0;
        _body.Children.Add(_platform); _body.Children.Add(_ids);
        if(undo) _body.Children.Add(Action("撤销上次合并…",(_,_)=>{
            Undo=true; _status.Text="恢复到上一次合并前的本机歌单，不删除音乐文件。"; SetMode(false,true);
        }));
        _status.Text="保留原有顺序，按平台和歌曲 ID 去重。不会写入云端。";
        SetMode(false,false);
        Closed+=(_,_)=>_life.Cancel();
    }
    private void Add(string text,object item,bool chosen=false)
    {
        _choices.Children.Add(new CheckBox { Content=new TextBlock { Text=text,TextWrapping=TextWrapping.Wrap },
            Foreground=Foreground, Tag=item, IsChecked=chosen, Margin=new(2,5,8,5) });
    }
    private void SetMode(bool busy,bool ready)
    {
        _body.IsEnabled=!busy&&!ready; _next.IsEnabled=!busy;
        _back.Visibility=ready?Visibility.Visible:Visibility.Collapsed;
        _next.Content=ready?(Undo?"确认撤销":"确认合并"):"预览合并";
    }
    private async Task Run(Func<CancellationToken,Task> work)
    {
        SetMode(true,false); _status.Text="正在读取，取消不会改动歌单…";
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        try { await work(limit.Token); }
        catch (OperationCanceledException) { _status.Text="读取超时或账号变化，未写入歌单。"; }
        catch (FormatException) { _status.Text="请粘贴完整歌单链接或数字 ID，每行一条。"; }
        catch (ArgumentException) { _status.Text="请检查新歌单名称，避免与已有歌单重名。"; }
        catch (InvalidOperationException ex) when(ex.Message.StartsWith("请先登录") || ex.Message.StartsWith("歌单为空") || ex.Message.StartsWith("一次最多")) { _status.Text=ex.Message; }
        catch (Exception) { _status.Text="读取失败，请检查网络、歌单权限及备份格式。未写入歌单。"; }
        finally { SetMode(false,Plan!=null); }
    }
    private async void Next(object sender,RoutedEventArgs e)
    {
        if (Undo || Plan!=null) { DialogResult=true; return; }
        await Run(async token=>{
            var items=_choices.Children.OfType<CheckBox>().Where(c=>c.IsChecked==true).Select(c=>c.Tag!).ToList();
            foreach(var a in _ids.Text.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)
                .Select(x=>PlaylistAddress.Parse(x,_platform.SelectedIndex==1?MusicSource.QQ:MusicSource.Netease)).Distinct())
                items.Add(new PlaylistItem { Source=a.Source,Id=a.Id,ExternalId=a.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            if(items.Count==0 || items.Count>500) { _status.Text="请选择 1 到 500 个来源。"; return; }
            var result=await Prepare(items,token);
            token.ThrowIfCancellationRequested();
            _status.Text=$"「{result.Target.Name}」新增 {result.Added} 首，去重 {result.Duplicates} 首，跳过 {result.Skipped} 首。合并后共 {result.Target.Songs.Count} 首。";
            if(result.Added>0) Plan=result;
        });
    }
}
