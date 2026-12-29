using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    // One bounded monitor per service. A QQ playback must not replace a NetEase check in flight.
    private readonly Dictionary<MusicSource, FreeListenRun> _freeListenRuns = [];
    private readonly FreeListenReminder _qqFreeReminder = new(), _neteaseFreeReminder = new();
    private FreeListenRun? _cardOwner, _badgeOwner;
    private (FreeListenRun Owner, CancellationTokenSource? Request)? _freeListenToast;
    private DispatcherTimer? _freeListenClock;

    private sealed class FreeListenRun(ListenProbe probe, bool manual)
    {
        internal readonly ListenProbe Probe = probe;
        internal readonly CancellationTokenSource Stop = new();
        internal readonly bool FromMenu = manual;
        internal TaskCompletionSource? Wake;
        internal string? PendingNotice;
        internal string? Heading;
        internal string Pending = "后台自动检测中";
        internal bool ShowResult = manual;
        internal bool Confirmed, Dismissed, Checking, Done, SawPreview;
        internal long LastCheck;
    }

    private ListenProbe CreateListenProbe(TrackItem track) => track.Source switch
    {
        MusicSource.QQ => new QqListenProbe(_qq, track),
        MusicSource.Netease => new NeteaseListenProbe(_api, track),
        _ => throw new ArgumentException("此音源不支持免费听核对", nameof(track))
    };

    private FreeListenReminder FreeReminder(MusicSource source) =>
        source == MusicSource.QQ ? _qqFreeReminder : _neteaseFreeReminder;

    private FreeListenScope ScopeFor(MusicSource source) => source switch
    {
        MusicSource.QQ => _settings.QqFreeListenScope,
        MusicSource.Netease => _settings.NeteaseFreeListenScope,
        _ => FreeListenScope.Off
    };

    // A confirmed account may manage its local storage even when it has a subscription.
    private bool HasListenProfile(MusicSource source) => source switch
    {
        MusicSource.QQ => _qq.HasHomeProfile && _qq.MembershipKnown &&
            !_qq.NeedsLogin && _qq.HasCookie && _qq.AccountId.Length > 0,
        MusicSource.Netease => _api.CurrentUser is { IsLoggedIn: true, MembershipKnown: true },
        _ => false
    };

    private bool IsFreeAccount(MusicSource source) => HasListenProfile(source) &&
        (source == MusicSource.QQ ? !_qq.IsVip : _api.CurrentUser.VipType == 0);

    private bool FreeListenEnabled(MusicSource source) =>
        ScopeFor(source) is FreeListenScope.Platform or FreeListenScope.Global && IsFreeAccount(source);

    private bool CanDisplayFreeListen(MusicSource source) =>
        FreeListenEnabled(source) && (source == _activeSource || ScopeFor(source) == FreeListenScope.Global);

    private bool CanOfferFreeListen(TrackItem track) =>
        !track.OfflineOnly && CanDisplayFreeListen(track.Source) && ListenProbe.CanCheck(track);

    private static string FreeListenHelp(MusicSource source) =>
        $"核对{(source == MusicSource.QQ ? "QQ" : "网易云")}原曲播放权限，按住 Shift 点击查看详情。";

    private async Task LoadSecondaryListeningProfileAsync(MusicSource source)
    {
        try
        {
            if (source == MusicSource.QQ) await LoadQqProfileForDisplayAsync();
            else
            {
                await _api.RefreshUserProfileAsync();
                if (_api.LastProfileRefreshTransientError) ScheduleProfileRetry();
            }
            if (_isReallyExiting) return;
            UpdateSourceVisuals();
        }
        catch (Exception) { /* An unconfirmed account is silent. */ }
    }

    private void UpdateFreeListenSettings()
    {
        if (FreeListenSettings == null || _isReallyExiting) return;
        bool qq = HasListenProfile(MusicSource.QQ), netease = HasListenProfile(MusicSource.Netease);
        FreeListenSettings.Visibility = qq || netease ? Visibility.Visible : Visibility.Collapsed;
        QqFreeListenRow.Visibility = qq ? Visibility.Visible : Visibility.Collapsed;
        NeteaseFreeListenRow.Visibility = netease ? Visibility.Visible : Visibility.Collapsed;
        NeteaseAutoCacheRow.Visibility = netease ? Visibility.Visible : Visibility.Collapsed;
        QqAutoCacheRow.Visibility = qq ? Visibility.Visible : Visibility.Collapsed;
        NeteaseAutoCache.IsEnabled = _settings.SongCacheLimitMb != 0 && FreeListenEnabled(MusicSource.Netease);
        QqAutoCache.IsEnabled = _settings.SongCacheLimitMb != 0 && FreeListenEnabled(MusicSource.QQ);
        NeteaseAutoCache.IsChecked = AutoCacheEnabled(MusicSource.Netease);
        QqAutoCache.IsChecked = AutoCacheEnabled(MusicSource.QQ);
        FreeListenCountdownBox.IsEnabled = FreeListenEnabled(MusicSource.Netease) || FreeListenEnabled(MusicSource.QQ);
        FreeListenCountdownBox.IsChecked = FreeListenCountdownBox.IsEnabled && _settings.ShowFreeListenCountdown;
        Paint(MusicSource.QQ, QqFreeListenOptions, QqMemberNotice);
        Paint(MusicSource.Netease, NeteaseFreeListenOptions, NeteaseMemberNotice);
        FreeSnapshotPanel.Visibility = qq || netease ? Visibility.Visible : Visibility.Collapsed;
        UpdateFreeSnapshotUi();
        if (_snapshotIssues.Count > 0) QueueBadgeRefresh();

        void Paint(MusicSource source, UniformGrid group, TextBlock notice)
        {
            bool free = IsFreeAccount(source);
            // Display the effective state without overwriting the user's non-member preference.
            var selected = free ? ScopeFor(source) : FreeListenScope.Off;
            group.IsEnabled = free;
            notice.Visibility = HasListenProfile(source) && !free ? Visibility.Visible : Visibility.Collapsed;
            foreach (Button option in group.Children)
            {
                bool active = option.Tag as string == selected.ToString();
                if (active) option.SetResourceReference(BackgroundProperty, "ThemeAccentBrush");
                else option.Background = Brushes.Transparent;
                option.SetResourceReference(ForegroundProperty, active ? "ThemeAccentInk" : "ThemeTextSecondary");
                option.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
                System.Windows.Automation.AutomationProperties.SetItemStatus(option, active ? "已选中" : "");
            }
        }
    }

    private void RefreshFreeListenAccounts()
    {
        UpdateFreeListenSettings();
        SyncCacheAccounts();
        foreach (var run in _freeListenRuns.Values.ToArray())
            if (!CurrentFreeListen(run)) ResetFreeListenSession(run.Probe.Source);
        if (_qqListenWindow is { } window && (!window.Probe.IsCurrent || !CanDisplayFreeListen(window.Probe.Source)))
            CloseQqListenWindow();
        if (SongMenuTrack?.DataContext is TrackItem song && !CanOfferFreeListen(song))
            QqAccessAction.Visibility = Visibility.Collapsed;
        if (_player.CurrentTrack is not { } track || !CanOfferFreeListen(track))
            QqQualityAccess.Visibility = Visibility.Collapsed;
        RenderFreeListen();
        // A saved queue may have been resumed before the profile call completed.
        if (_player.IsPlaying && _player.CurrentTrack is { } current && !_freeListenRuns.ContainsKey(current.Source))
            StartFreeListenCheck(current);
    }

    private void FreeListenSetting_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } button ||
            !Enum.TryParse<FreeListenScope>(tag, out var selection) || !Enum.IsDefined(selection)) return;
        bool qq = QqFreeListenOptions.Children.Contains(button);
        if (!qq && !NeteaseFreeListenOptions.Children.Contains(button)) return;
        var source = qq ? MusicSource.QQ : MusicSource.Netease;
        if (!IsFreeAccount(source) || selection == ScopeFor(source)) return;
        if (source == MusicSource.QQ) _settings.QqFreeListenScope = selection;
        else _settings.NeteaseFreeListenScope = selection;
        AppSettingsService.SaveAsync(_settings);
        if (selection == FreeListenScope.Off)
        {
            ResetFreeListenSession(source);
            _autoCacheTransfer?.Cancel();
        }
        RefreshFreeListenAccounts();
        if (selection != FreeListenScope.Off && !_freeListenRuns.ContainsKey(source) &&
            _player.CurrentTrack is { } song && song.Source == source)
            StartFreeListenCheck(song);
    }

    private void FreeListenCountdown_Click(object sender, RoutedEventArgs e)
    {
        if (!FreeListenCountdownBox.IsEnabled) return;
        _settings.ShowFreeListenCountdown = FreeListenCountdownBox.IsChecked == true;
        AppSettingsService.SaveAsync(_settings);
        RefreshFreeListenBadge();
    }

    private void FreeListenDismiss_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (_cardOwner is { } run) run.Dismissed = true;
        RenderFreeListen();
    }

    private void FreeListenRetry_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var run = ReferenceEquals(sender, FreeListenRecheck) ? _cardOwner : _badgeOwner;
        if (run != null && VisibleRun(run)) StartFreeListenCheck(run.Probe.Track, manual: true);
    }

    private bool CanShowFreeListen => !_isReallyExiting && !_isHiddenToTray && IsVisible &&
        WindowState != WindowState.Minimized && !_isInLowPowerBackground && !_isSettingsOpen;

    private void ResetFreeListenSession(MusicSource source)
    {
        CancelFreeListenCheck(source);
        FreeReminder(source).Reset();
        if (_qqListenWindow?.Probe.Source == source) CloseQqListenWindow();
    }

    private void CancelFreeListenCheck(MusicSource? source = null)
    {
        foreach (var slot in _freeListenRuns.Keys.ToArray())
        {
            if (source != null && source != slot) continue;
            var pending = _freeListenRuns[slot];
            _freeListenRuns.Remove(slot);
            if (!pending.Done) pending.Stop.Cancel();
        }
        RenderFreeListen();
    }

    private bool CurrentFreeListen(FreeListenRun run) => !_isReallyExiting &&
        ReferenceEquals(_freeListenRuns.GetValueOrDefault(run.Probe.Source), run) &&
        !run.Stop.IsCancellationRequested && FreeListenEnabled(run.Probe.Source) &&
        run.Probe.IsCurrent && !run.Probe.LoginExpired && run.Probe.ProfileKnown && !run.Probe.Member;

    private bool VisibleRun(FreeListenRun run) => CurrentFreeListen(run) && CanDisplayFreeListen(run.Probe.Source);

    private FreeListenRun? SelectFreeListenRun(Func<FreeListenRun, bool> match)
    {
        FreeListenRun? other = null;
        foreach (var run in _freeListenRuns.Values)
        {
            if (!VisibleRun(run) || !match(run)) continue;
            if (run.Probe.Source == _activeSource) return run;
            other = run;
        }
        return other;
    }

    private void FreeListenResumed()
    {
        if (!CanShowFreeListen) return;
        foreach (var run in _freeListenRuns.Values.ToArray())
        {
            if (!CurrentFreeListen(run)) { ResetFreeListenSession(run.Probe.Source); continue; }
            if (run.Probe.Now - run.LastCheck < 3000) continue;
            if (run.Done && run.SawPreview)
            {
                bool dismissed = run.Dismissed;
                StartFreeListenCheck(run.Probe.Track);
                if (_freeListenRuns.TryGetValue(run.Probe.Source, out var fresh)) fresh.Dismissed = dismissed;
            }
            else run.Wake?.TrySetResult();
        }
        RenderFreeListen();
    }

    private void Notice(FreeListenRun run, string text)
    {
        if (!CanShowFreeListen || !VisibleRun(run)) return;
        ShowToast(text);
        _freeListenToast = (run, _toastCts);
    }

    private void RenderFreeListen()
    {
        if (_freeListenToast is { } toast && (!VisibleRun(toast.Owner) || !CanShowFreeListen))
        {
            if (toast.Request != null && ReferenceEquals(toast.Request, _toastCts))
            {
                toast.Request.Cancel();
                ToastBanner.Visibility = Visibility.Collapsed;
            }
            _freeListenToast = null;
        }
        RefreshFreeListenBadge();
        var card = CanShowFreeListen ? SelectFreeListenRun(r => r.Heading != null && !r.Dismissed) : null;
        if (RenderCacheInvite(card != null)) card = null;
        bool opening = card != null && _cardOwner != card;
        _cardOwner = card;
        if (card == null)
        {
            FreeListenCard.Visibility = Visibility.Collapsed;
            FreeListenSong.Text = FreeListenHeading.Text = FreeListenInstructions.Text = "";
        }
        else
        {
            var probe = card.Probe;
            FreeListenHeading.Text = card.Heading;
            FreeListenSong.Text = $"《{probe.Track.Name}》  {probe.Track.Artists}";
            FreeListenInstructions.Text = probe.Source == MusicSource.QQ
                ? "打开手机 QQ 音乐，用同一账号完成看广告免费听领取。领取后会自动检测这首歌的播放权限。"
                : $"请在手机{probe.Platform}用同一账号看广告领取免费时长。领取后会自动检测，无需一直停在此页。";
            FreeListenPending.Text = card.Pending;
            FreeListenCard.Visibility = Visibility.Visible;
            if (opening && SystemParameters.ClientAreaAnimation)
            {
                FreeListenSlide.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(-7, 0, TimeSpan.FromMilliseconds(210)) { EasingFunction = SharedEaseOutQuart, FillBehavior = FillBehavior.Stop });
                FreeListenCard.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = SharedEaseOutQuart, FillBehavior = FillBehavior.Stop });
            }
        }
        if (CanShowFreeListen && _badgeOwner is { PendingNotice: { } text } ready)
        {
            ready.PendingNotice = null;
            Notice(ready, text);
        }
    }

    private bool FreshConfirmation(FreeListenRun run) => run.Confirmed &&
        run.Probe.Now - run.LastCheck is >= 0 and <= 150000 &&
        !FreeReminder(run.Probe.Source).Clock.HasExpired(run.Probe.Now);

    private void RefreshFreeListenBadge()
    {
        _badgeOwner = SelectFreeListenRun(FreshConfirmation);
        if (_badgeOwner is not { } run)
        {
            _freeListenClock?.Stop();
            FreeListenBadge.Visibility = Visibility.Collapsed;
            FreeListenStatus.Text = "";
            FreeListenBadge.ToolTip = null;
            return;
        }
        var probe = run.Probe;
        int? remaining = _settings.ShowFreeListenCountdown
            ? FreeReminder(probe.Source).Clock.SecondsLeft(probe.Now) : null;
        FreeListenStatus.Text = remaining is int seconds ? $"{probe.Brand}免费听 {FreeListenClock.Format(seconds)}"
            : $"{probe.Brand}免费听已生效";
        FreeListenBadge.ToolTip = $"已核对《{probe.Track.Name}》原曲，可点击重新检测。" +
            (remaining == null ? "剩余时长以手机官方 App 为准。" : "剩余时间来自平台。");
        FreeListenBadge.Visibility = Visibility.Visible;
        if (remaining == null || !CanShowFreeListen)
        {
            _freeListenClock?.Stop();
            return;
        }
        if (_freeListenClock == null)
        {
            _freeListenClock = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
            _freeListenClock.Tick += (_, _) => RefreshFreeListenBadge();
        }
        _freeListenClock.Start();
    }

    private void StartFreeListenCheck(TrackItem track, bool manual = false)
    {
        if (_isReallyExiting || track.OfflineOnly || !FreeListenEnabled(track.Source) || !ListenProbe.CanCheck(track)) return;
        if (_freeListenRuns.TryGetValue(track.Source, out var active))
        {
            if (!active.Done && active.Probe.ForTrack(track) && CurrentFreeListen(active))
            {
                if (manual)
                {
                    active.ShowResult = true;
                    active.Dismissed = false;
                    active.Pending = "正在检测…";
                    RenderFreeListen();
                    if (_cardOwner != active) Notice(active, $"正在检测{active.Probe.Brand}原曲…");
                }
                if (!active.Checking) active.Wake?.TrySetResult();
                return;
            }
            if (!active.Probe.ForTrack(track)) CancelFreeListenCheck(track.Source);
        }
        BeginFreeListenCheck(CreateListenProbe(track), manual);
    }

    private void BeginFreeListenCheck(ListenProbe probe, bool manual)
    {
        if (!FreeListenEnabled(probe.Source) || !probe.IsCurrent || probe.Member || !probe.ProfileKnown ||
            probe.LoginExpired || (!manual && !FreeListenReminder.Eligible(probe))) return;
        CancelFreeListenCheck(probe.Source);
        var run = _freeListenRuns[probe.Source] = new FreeListenRun(probe, manual);
        if (manual) Notice(run, $"正在检测{probe.Brand}原曲…");
        _ = RunFreeListenCheckAsync(run);
    }

    private void CheckPlayingPreview(TrackItem track, bool original, long decodedMs)
    {
        if (!FreeListenEnabled(track.Source) || !ListenProbe.CanCheck(track)) return;
        if (!_freeListenRuns.TryGetValue(track.Source, out var run) || !run.Probe.ForTrack(track))
            StartFreeListenCheck(track);
        if (!original || decodedMs is < 28000 or > 32000 ||
            !_freeListenRuns.TryGetValue(track.Source, out run) || !run.Probe.ForTrack(track) ||
            !CurrentFreeListen(run) || !FreeListenReminder.Eligible(run.Probe)) return;
        var sample = new ListenSample(QqAccess.Short, decodedMs);
        PublishFreeListen(run, sample, FreeReminder(track.Source).Observe(run.Probe, sample, false), false);
        if (!run.Checking) run.Wake?.TrySetResult();
    }

    private void PublishFreeListen(FreeListenRun run, ListenSample sample, FreeListenDecision decision, bool manual)
    {
        var probe = run.Probe;
        if (probe.IsCurrent && FreeListenEnabled(probe.Source))
        {
            if (decision.Playable) NoteCacheIssue(probe.Track, null);
            else if (SongAccessIssue.FromProbe(sample) is { } issue)
                NoteCacheIssue(probe.Track, SongAccessIssue.Prefer(GetCacheIssue(probe.Track), issue));
        }
        bool wasConfirmed = run.Confirmed;
        run.Confirmed = decision.Playable;
        if (!wasConfirmed && decision.Playable) OnFreeSnapshotAccessConfirmed(probe.Source, probe.Track);
        else if (wasConfirmed && !decision.Playable && sample.Access is (QqAccess.Preview or QqAccess.Denied or
                     QqAccess.Short or QqAccess.RightsRestricted or QqAccess.Expired or QqAccess.Changed))
            OnFreeSnapshotAccessLost(probe.Source);
        if (!run.Confirmed) run.PendingNotice = null;
        else run.Dismissed = false;
        if (decision.Recheck || decision.Playable && !wasConfirmed)
        {
            if (probe.Source == MusicSource.Netease) _api.InvalidateSongUrl(probe.Track.Id);
            if (_prefetchedUrl is { } prefetched && prefetched.Resolution.Key.IsTrack(probe.Track))
                _prefetchedUrl = null;
        }
        if (decision.Playable || !FreeListenReminder.Eligible(probe) ||
            sample.Access is QqAccess.RightsRestricted or QqAccess.Expired or QqAccess.Changed)
        {
            run.Heading = null;
            run.SawPreview = false;
        }
        if (FreeListenReminder.IsPreview(sample)) run.SawPreview = true;
        if (decision.Prompt && !run.Dismissed)
        {
            string duration = sample.DurationMs > 0 ? $" {Math.Round(sample.DurationMs / 1000.0)} 秒" : "";
            run.Heading = sample.Access == QqAccess.Denied
                ? $"{probe.Brand} · 暂未获得整首播放权限"
                : $"{probe.Brand} · 仅可试听{duration}";
        }
        if (run.Heading != null)
            run.Pending = manual && run.LastCheck != 0
                ? FreeListenReminder.IsPreview(sample) ? "仍仅可试听，稍后再查" : sample.Summary
                : "后台自动检测中";
        if (decision.Playable && decision.Text != null) run.PendingNotice = decision.Text;
        RenderFreeListen();
        if (manual && !decision.Playable && decision.Text is { } text && _cardOwner != run)
            Notice(run, text);
    }

    private async Task RunFreeListenCheckAsync(FreeListenRun run)
    {
        var ct = run.Stop.Token;
        var probe = run.Probe;
        var reminder = FreeReminder(probe.Source);
        long started = probe.Now;
        int attempt = 0, failures = 0;
        bool waiting = false;
        try
        {
            if (!run.FromMenu) await Task.Delay(250, ct);
            while (CurrentFreeListen(run))
            {
                if (!run.ShowResult && !FreeListenReminder.Eligible(probe)) break;
                run.Checking = true;
                var sample = await Task.Run(() => probe.CheckAsync(ct), ct);
                if (!CurrentFreeListen(run)) break;
                run.LastCheck = probe.Now;
                bool manual = run.ShowResult;
                run.Checking = run.ShowResult = false;
                var decision = reminder.Observe(probe, sample, manual);
                probe.DiscardPlayback();
                bool monitoring = waiting || run.SawPreview || run.Confirmed || failures > 0;
                PublishFreeListen(run, sample, decision, manual);
                if (!FreeListenReminder.Eligible(probe)) break;

                if (manual || decision.Recheck && !waiting || decision.Playable && waiting)
                {
                    started = probe.Now;
                    attempt = 0;
                }
                bool retryable = sample.Access is QqAccess.Network or QqAccess.Unverified or QqAccess.Unknown;
                waiting = decision.Recheck || (waiting && retryable);
                bool confirm = decision.Playable && sample.FreeTimeReading > 0 &&
                    reminder.Clock.SecondsLeft(probe.Now) == null;
                failures = retryable && monitoring ? failures + 1 : 0;
                int delay = FreeListenReminder.NextDelaySeconds(attempt++, probe.Now - started,
                    waiting, decision.Playable, confirm, failures);
                if (delay <= 0) break;
                if (decision.Playable && reminder.Clock.SecondsLeft(probe.Now) is int left)
                    delay = Math.Min(left, delay);
                var wake = run.Wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
                try { await wake.Task.WaitAsync(TimeSpan.FromSeconds(delay), ct); }
                catch (TimeoutException) { }
                run.Wake = null;
                if (run.Confirmed && !FreshConfirmation(run)) RenderFreeListen();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            if (run.ShowResult) Notice(run, $"暂时无法检测{probe.Brand}原曲，请稍后再试");
        }
        finally
        {
            run.Done = true;
            run.Wake = null;
            run.Checking = false;
            probe.DiscardPlayback();
            if (_freeListenRuns.GetValueOrDefault(probe.Source) == run)
            {
                if (!CurrentFreeListen(run)) CancelFreeListenCheck(probe.Source);
                else
                {
                    run.Pending = "可手动重新检测";
                    if (run.Confirmed)
                    {
                        run.Confirmed = false;
                        run.PendingNotice = null;
                    }
                    RenderFreeListen();
                }
            }
            run.Stop.Dispose();
        }
    }
}
