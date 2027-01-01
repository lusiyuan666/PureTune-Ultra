using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private readonly record struct CacheInvite(MusicSource Source, string Owner);
    private CacheInvite? _cacheInvite;
    private bool _cacheInviteRequested;

    private void InitializeCacheInvite()
    {
        foreach (var overlay in new UIElement[] { WhatsNewOverlay, LoginOverlay, ArtistBioOverlay,
                     SettingsOverlay, QueueOverlay, RoamPrompt })
            overlay.IsVisibleChanged += (_, _) =>
            {
                if (IsLoaded && !_isReallyExiting) RenderFreeListen();
            };
    }

    private AutoCacheChoice? CacheChoiceFor(MusicSource source) =>
        _settings.CacheChoice(SnapshotOwners().For(source));

    private bool SnapshotAutoEnabled(MusicSource source) =>
        FreeListenEnabled(source) && CacheChoiceFor(source) is { Deferred: false, Snapshots: true };

    // Both settings switches and the invitation use the same account-specific decision.
    private void SaveCacheChoice(MusicSource source, AutoCacheChoice choice, string? expectedOwner = null)
    {
        string owner = SnapshotOwners().For(source);
        if (!FreeListenEnabled(source) || owner == "guest" || (expectedOwner != null && owner != expectedOwner))
        {
            RenderFreeListen();
            return;
        }
        var previous = _settings.CacheChoice(owner);
        _settings.AutoCacheChoices[owner] = choice;
        AppSettingsService.SaveAsync(_settings);
        UpdateFreeListenSettings();
        RenderFreeListen();

        if ((previous?.Playback == true) != choice.Playback)
        {
            if (!choice.Playback) _autoCacheTransfer?.Cancel();
            else if (_player.IsPlaying && _player.CurrentTrack is { } song && song.Source == source &&
                     AutoCacheEnabled(source)) StartAutoCache(song);
        }
        if (!choice.Snapshots && _freeSnapshotRuns.TryGetValue(source, out var active) && active.Automatic)
            CancelFreeSnapshot(source);
        if (choice.Snapshots && previous?.Snapshots != true && _freeListenRuns.TryGetValue(source, out var run) &&
            CurrentFreeListen(run) && FreshConfirmation(run) && !run.Probe.Track.OfflineOnly)
            EnsureAutoFreeSnapshot(source, run.Probe.Track);
        UpdateFreeSnapshotUi();
    }

    private CacheInvite? NextCacheInvite()
    {
        if (!CanShowFreeListen || SettingsOverlay.IsVisible || LoginOverlay.IsVisible || WhatsNewOverlay.IsVisible ||
            ArtistBioOverlay.IsVisible || QueueOverlay.IsVisible || RoamPrompt.IsVisible) return null;

        CacheInvite? Pending(MusicSource source)
        {
            if (!CanDisplayFreeListen(source)) return null;
            string owner = SnapshotOwners().For(source);
            if (owner == "guest" || _settings.CacheChoice(owner) is { Deferred: false }) return null;
            return new CacheInvite(source, owner);
        }

        var first = _activeSource == MusicSource.QQ ? MusicSource.QQ : MusicSource.Netease;
        return Pending(first) ?? Pending(first == MusicSource.QQ ? MusicSource.Netease : MusicSource.QQ);
    }

    // The preview warning and the consent card share the same corner. Give the warning
    // precedence unless the user deliberately opened the notification.
    private bool RenderCacheInvite(bool previewVisible)
    {
        var next = NextCacheInvite();
        bool changed = _cacheInvite != next;
        if (changed)
        {
            foreach (var button in new[] { CacheInviteAllow, CacheInviteDeny, CacheInviteLater })
                if (button.IsMouseCaptured) button.ReleaseMouseCapture();
            _cacheInviteRequested = false;
            _cacheInvite = next;
        }
        CacheInviteBadge.Visibility = next != null ? Visibility.Visible : Visibility.Collapsed;
        if (next is not { } prompt)
        {
            CacheInviteCard.Visibility = Visibility.Collapsed;
            return false;
        }

        string platform = SnapshotBrand(prompt.Source);
        bool deferred = _settings.CacheChoice(prompt.Owner)?.Deferred == true;
        bool open = _cacheInviteRequested || (!previewVisible && !deferred);
        CacheInviteBadge.ToolTip = open ? "稍后决定，保留右上角提醒" : $"查看{platform}自动缓存提醒";
        if (!open)
        {
            CacheInviteCard.Visibility = Visibility.Collapsed;
            return false;
        }

        bool opening = changed || CacheInviteCard.Visibility != Visibility.Visible;
        CacheInviteHeading.Text = $"为{platform}开启自动缓存？";
        bool playback = _settings.SongCacheLimitMb != 0;
        CacheInviteDetails.Text = playback
            ? "自动缓存当前和接下来的歌曲。免费听生效时，还会为待播清单和歌单中支持的歌曲保存快照。只要快照还在，免费时长结束后也能听。"
            : "普通播放缓存已关闭。开启后，免费听生效时会为待播清单和歌单中支持的歌曲保存快照。只要快照还在，免费时长结束后也能听。";
        string size = (_settings.SnapshotLimit(prompt.Source) / 1024m).ToString("0.###");
        CacheInviteFootnote.Text = $"仅限当前账号 · 快照上限 {size} GB · 可在设置中调整";
        CacheInviteCard.Visibility = Visibility.Visible;
        if (opening && SystemParameters.ClientAreaAnimation)
        {
            CacheInviteSlide.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(-7, 0, TimeSpan.FromMilliseconds(210))
                { EasingFunction = SharedEaseOutQuart, FillBehavior = FillBehavior.Stop });
            CacheInviteCard.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
                { EasingFunction = SharedEaseOutQuart, FillBehavior = FillBehavior.Stop });
        }
        return true;
    }

    private void CacheInviteBadge_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (CacheInviteCard.IsVisible) ResolveCacheInvite(CacheInviteLater);
        else
        {
            _cacheInviteRequested = true;
            RenderFreeListen();
        }
    }

    private void CacheInvite_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ResolveCacheInvite(sender);
    }

    private void ResolveCacheInvite(object sender)
    {
        if (!CacheInviteCard.IsVisible || _cacheInvite is not { } prompt || NextCacheInvite() != prompt)
        {
            RenderFreeListen();
            return;
        }
        bool allow = ReferenceEquals(sender, CacheInviteAllow);
        _cacheInviteRequested = false;
        SaveCacheChoice(prompt.Source, new AutoCacheChoice(
            Playback: allow && _settings.SongCacheLimitMb != 0,
            Snapshots: allow, Deferred: ReferenceEquals(sender, CacheInviteLater)), prompt.Owner);
    }
}
