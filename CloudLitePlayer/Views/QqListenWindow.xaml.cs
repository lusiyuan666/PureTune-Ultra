using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using CloudLitePlayer.Helpers;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Views;

public partial class QqListenWindow : Window
{
    private readonly ListenProbe _probe;
    private readonly TrackItem _track;
    private readonly ReturnCheck _return = new();
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
    private readonly CancellationTokenSource _stop = new();
    private ListenSample? _before;
    private ListenSample? _last;
    private bool _paired;
    private bool _checking;
    private bool _closed;
    private bool _playRequested;
    private readonly TaskCompletionSource<bool> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal ListenProbe Probe => _probe;
    internal bool IsFor(TrackItem track) => !_closed && _probe.ForTrack(track);
    internal Task<bool> ShowCheckAsync()
    {
        Show();
        return _finished.Task;
    }

    internal QqListenWindow(ListenProbe probe, TrackItem track)
    {
        InitializeComponent();
        _probe = probe;
        ListenTitle.Text = $"{probe.Brand} 免费听歌";
        Title = ListenTitle.Text;
        _track = track;
        _timer.Tick += RecheckTick;
        MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height - 36);
        TrackName.Text = track.Name;
        TrackName.ToolTip = track.Name;
        TrackArtist.Text = $"{ListenSample.Clock(track.DurationMs)}   ·   {track.Artists}";
        TrackArtist.ToolTip = track.Artists;
        First.Text = "准备检查";
        Next.Text = "等待复查";
        RefreshControls();
    }

    private void RefreshControls()
    {
        bool valid = _probe.IsCurrent && !_probe.LoginExpired;
        string profile = !valid ? "请重新检查登录" : !_probe.SignedIn ? "游客" :
            _probe.Member ? "会员账号" : !_probe.ProfileKnown ? "会员状态待确认" : "未检测到会员";
        Profile.Text = $"{_probe.Platform}   /   标准音质   /   {profile}";
        bool canPlay = valid && !_checking && _last?.Access == QqAccess.DurationMatches;
        bool canSchedule = valid && _probe.SignedIn && _before.HasValue && !_checking &&
            _last?.Access is QqAccess.Denied or QqAccess.Short or QqAccess.Preview;
        if (!canSchedule) _return.Clear();
        Arm.Visibility = Later.Visibility = canSchedule ? Visibility.Visible : Visibility.Collapsed;
        Arm.Content = _return.Armed && !_return.Timed ? "取消切回复查" : "切回时复查";
        Later.Content = _return.Timed ? $"取消 · {_return.SecondsLeft(_probe.Now)} 秒" : "60 秒后复查";
        Phone.IsEnabled = valid && _probe.SongPage != null;
        CopyResult.IsEnabled = !_checking && _last.HasValue && valid;
        if (!valid)
        {
            HideQr();
            Conclusion.Text = "账号、登录或歌曲状态发生变化，请关闭后重新检查。";
        }
        Again.IsEnabled = !_checking && valid;
        Again.Content = _checking ? "检查中…" : !_before.HasValue ? "重新检查" : "立即复查";
        Play.Visibility = canPlay ? Visibility.Visible : Visibility.Collapsed;
        Play.Content = canPlay && !_probe.HasFreshPlayback ? "重新检查并播放" : $"播放 {_probe.Brand} 原曲";
        Footnote.Text = _return.Timed ? "倒计时结束只复查这首歌一次，关闭窗口即可取消。" :
            _return.Armed ? "10 分钟内离开再切回时复查一次，关闭窗口即可取消。" :
            $"仅检查 {_probe.Brand} 原曲，不切换音源。能否完整播放以实际收听为准。";
        _timer.IsEnabled = !_closed && (_return.Armed || (canPlay && _probe.HasFreshPlayback));
    }

    private async Task CheckAsync()
    {
        if (_checking || _closed) return;
        _checking = true;
        _last = null;
        HideQr();
        Body.ScrollToTop();
        CopyResult.Content = "复制结果";
        _return.Clear();
        bool initial = !_before.HasValue;
        var status = initial ? First : Next;
        var label = initial ? FirstLabel : NextLabel;
        string action = initial ? "首次" : "复查";
        label.Text = action;
        status.Text = $"正在检查 {_probe.Brand} 原曲…";
        Conclusion.Text = "正在核对播放地址和音频时长，关闭窗口即可取消。";
        RefreshControls();
        try
        {
            var token = _stop.Token;
            var sample = await Task.Run(() => _probe.CheckAsync(token), token);
            if (_closed) return;
            _last = sample;
            _paired = !initial;
            status.Text = sample.Summary;
            label.Text = $"{action}  {DateTime.Now:HH:mm:ss}";
            if (initial && sample.CanCompare) _before = sample;
            Conclusion.Text = _probe.Explain(_before ?? sample, initial ? null : sample);
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception)
        {
            if (_closed) return;
            status.Text = "检查未完成";
            Conclusion.Text = "暂时无法核对这首歌曲，请稍后重试。";
        }
        finally
        {
            _checking = false;
            if (!_closed) RefreshControls();
        }
    }

    private void HideQr()
    {
        QrCard.Visibility = Visibility.Collapsed;
        Conclusion.Visibility = HowTo.Visibility = Visibility.Visible;
        Phone.Content = "手机打开原曲";
    }

    private void PhoneClick(object sender, RoutedEventArgs e)
    {
        if (QrCard.Visibility == Visibility.Visible)
        {
            HideQr();
            Body.ScrollToTop();
            return;
        }
        if (_closed || !_probe.ForTrack(_track) || _probe.SongPage is not { } url) return;
        try
        {
            SongCode.Source ??= QrCodeRenderer.FromText(url);
            Conclusion.Visibility = HowTo.Visibility = Visibility.Collapsed;
            QrCard.Visibility = Visibility.Visible;
            Phone.Content = "收起二维码";
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                if (!_closed && QrCard.IsVisible) QrCard.BringIntoView();
            });
        }
        catch (Exception) { Footnote.Text = "二维码生成失败，请在手机上按歌名和歌手查找原曲。"; }
    }

    private void CopyClick(object sender, RoutedEventArgs e)
    {
        if (_checking || !_last.HasValue || !_probe.IsCurrent || _probe.LoginExpired) return;
        try
        {
            Clipboard.SetText(_probe.Report(_paired ? _before : _last, _paired ? _last : null));
            CopyResult.Content = "已复制";
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            Footnote.Text = "剪贴板正忙，请稍后再试。";
        }
    }

    private async void LoadedWindow(object sender, RoutedEventArgs e) => await CheckAsync();
    private async void AgainClick(object sender, RoutedEventArgs e) => await CheckAsync();
    private void ArmClick(object sender, RoutedEventArgs e)
    {
        if (_checking || _closed || !_probe.SignedIn || !_before.HasValue) return;
        bool timed = ReferenceEquals(sender, Later);
        if (_return.Armed && timed == _return.Timed) _return.Clear();
        else _return.Arm(_probe.Now, timed);
        RefreshControls();
    }

    private void DeactivatedWindow(object? sender, EventArgs e) => _return.Leave();
    private async void ActivatedWindow(object? sender, EventArgs e) => await TryRecheckAsync(activation: true);
    private async void RecheckTick(object? sender, EventArgs e) => await TryRecheckAsync(activation: false);

    private async Task TryRecheckAsync(bool activation)
    {
        if (_closed || _checking) return;
        bool due = _return.Take(_probe.Now, activation);
        if (due && _probe.ForTrack(_track)) await CheckAsync();
        else if (activation || !_return.Armed || !_probe.ForTrack(_track)) RefreshControls();
        else if (_return.Timed) Later.Content = $"取消 · {_return.SecondsLeft(_probe.Now)} 秒";
    }

    private async void PlayClick(object sender, RoutedEventArgs e)
    {
        if (_checking || _closed || _last?.Access != QqAccess.DurationMatches) return;
        if (!_probe.ForTrack(_track)) { RefreshControls(); return; }
        _return.Clear();
        if (!_probe.HasFreshPlayback) await CheckAsync();
        if (!_closed && _probe.HasFreshPlayback && _probe.ForTrack(_track))
        {
            _playRequested = true;
            Close();
        }
    }

    private void KeyDownWindow(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Close(); }
    }

    private void DragTitle(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private void ClosedWindow(object? sender, EventArgs e)
    {
        _closed = true;
        _timer.Stop();
        _timer.Tick -= RecheckTick;
        _return.Clear();
        _stop.Cancel();
        _stop.Dispose();
        _finished.TrySetResult(_playRequested);
    }
}
