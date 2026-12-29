using System.IO;
using System.Text.Json.Nodes;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Bridge;

public sealed partial class PureTuneBridge
{
    private readonly Dictionary<MusicSource, TrialSnapshot> _trials = [];
    private CancellationTokenSource? _trialTimer;
    private TrialSnapshot? _checkingTrial;
    private int _trialQqRevision;
    private int _trialObservation;
    private bool _trialObserved;

    private int TrialMode(MusicSource source) => source == MusicSource.QQ
        ? _settings.QqTrialReminder : _settings.NeteaseTrialReminder;

    private string? TrialAccount(MusicSource source)
    {
        if (source == MusicSource.QQ)
        {
            if (!_qq.HasCookie || !_qq.HasCheckedMembership || _qq.IsVip) return null;
            return _qq.AccountCacheKey is { } id && id != "anon" ? id : null;
        }
        var user = _netease.CurrentUser;
        return source == MusicSource.Netease && user.IsLoggedIn && user.TrialMembershipKnown &&
            !user.IsSvip && user.VipType <= 0 ? user.UserId.ToString() : null;
    }

    private PlaybackCacheKey TrialKey(TrackItem track) => new(track.Source, track.Id,
        AudioQuality.Standard, track.Source == MusicSource.QQ ? _trialQqRevision : 0,
        track.Source == MusicSource.Netease ? _netease.LoginStamp : -1);

    private TrialSnapshot? Recent(MusicSource source)
    {
        if (!_trials.TryGetValue(source, out var item)) return null;
        if (item.IsValid(TrialAccount(source), item.Key == TrialKey(item.Track), DateTimeOffset.UtcNow)) return item;
        _trials.Remove(source);
        return null;
    }

    private TrialSnapshot? CurrentTrial()
    {
        if (_disposed || _player.CurrentTrack is not { } track ||
            !TrialSnapshot.InScope(TrialMode(track.Source), track.Source, _activeSource)) return null;
        var item = Recent(track.Source);
        return item != null && SameTrack(item.Track, track) ? item : null;
    }

    private object TrialStatus()
    {
        object? Status(TrialSnapshot? item) => item == null ? null : new
        {
            source = item.Track.Source.ToString(), title = item.Track.Name,
            at = item.At.ToUnixTimeMilliseconds(), playable = item.Playable
        };
        return new { active = Status(CurrentTrial()), qq = Status(Recent(MusicSource.QQ)),
            netease = Status(Recent(MusicSource.Netease)) };
    }

    private void NotifyTrial() { if (!_disposed) PostEvent("trial.changed", TrialStatus()); }

    private void StopTrialTimer()
    {
        _trialTimer?.Cancel();
        _trialTimer?.Dispose();
        _trialTimer = null;
    }

    private void ClearTrial(MusicSource source)
    {
        _trials.Remove(source);
        if (_player.CurrentTrack?.Source == source)
        {
            ++_trialObservation;
            StopTrialTimer();
            _trialObserved = true;
        }
        NotifyTrial();
    }

    private void StartTrialObservation()
    {
        ++_trialObservation;
        StopTrialTimer();
        _trialObserved = false;
        if (_trials.Count > 0) NotifyTrial();
    }

    private async Task<bool> RecordTrialAsync(TrackItem track, PlaybackCacheKey key, bool playable)
    {
        var source = track.Source;
        int observation = _trialObservation;
        bool Valid() => !_disposed && observation == _trialObservation && SameTrack(_player.CurrentTrack, track)
            && TrialSnapshot.InScope(TrialMode(source), source, _activeSource) && key == TrialKey(track);
        if (!Valid()) return false;
        if (TrialAccount(source) == null && !HasVip(source))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            try
            {
                if (source == MusicSource.QQ && _qq.HasCookie && !_qq.HasCheckedMembership)
                    await _qq.LoadProfileAsync(timeout.Token);
                else if (source == MusicSource.Netease && _netease.HasSavedLoginTicket &&
                    !_netease.CurrentUser.TrialMembershipKnown) await _netease.RefreshUserProfileAsync(timeout.Token);
            }
            catch (Exception) { return false; }
        }
        if (!Valid() || TrialAccount(source) is not { } account) return false;
        var item = new TrialSnapshot(key, account, track, DateTimeOffset.UtcNow, playable);
        _trials[source] = item;
        NotifyTrial();
        ScheduleTrialChecks();
        return true;
    }

    private void ObserveTrial(TimeSpan pos, TimeSpan duration)
    {
        if (_trialObserved || pos.TotalSeconds < 0.2 || _player.CurrentTrack is not { } track ||
            !TrialSnapshot.InScope(TrialMode(track.Source), track.Source, _activeSource)) return;
        bool preview = TrialSnapshot.IsPreview(track.DurationMs, duration.TotalSeconds);
        if (!preview && !TrialSnapshot.IsFull(track.DurationMs, duration.TotalSeconds)) return;
        _trialObserved = true;
        if (preview || CurrentTrial() != null) _ = RecordTrialAsync(track, TrialKey(track), !preview);
    }

    private void ScheduleTrialChecks()
    {
        StopTrialTimer();
        if (!_settings.RecheckTrialAccess || CurrentTrial() is not { Playable: false } item) return;
        _trialTimer = new();
        _ = CheckLaterAsync(item, _trialTimer.Token);
    }

    private async Task CheckLaterAsync(TrialSnapshot item, CancellationToken ct)
    {
        try
        {
            foreach (int seconds in new[] { 15, 45, 105 })
            {
                var delay = item.At.AddSeconds(seconds) - DateTimeOffset.UtcNow;
                if (delay <= TimeSpan.Zero) continue;
                await Task.Delay(delay, ct);
                if (ct.IsCancellationRequested || !ReferenceEquals(item, CurrentTrial())) return;
                await CheckTrialAsync(item, ct, false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task CheckTrialAsync(TrialSnapshot item, CancellationToken ct, bool manual)
    {
        if (_checkingTrial == item || !ReferenceEquals(item, CurrentTrial())) return;
        _checkingTrial = item;
        int observation = _trialObservation;
        bool Valid() => !ct.IsCancellationRequested && observation == _trialObservation && ReferenceEquals(item, CurrentTrial());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var track = item.Track;
            string? url = track.Source == MusicSource.QQ
                ? (await _qq.GetSongUrlAsync(track.ExternalId, AudioQuality.Standard, track.MediaMid, timeout.Token)).Url
                : (await _netease.RefreshSongUrlDetailedAsync(track.CloudSongId > 0 ? track.CloudSongId : track.Id,
                    AudioQuality.Standard, timeout.Token)).Url;
            if (!Valid() || timeout.IsCancellationRequested) return;
            if (!string.IsNullOrWhiteSpace(url))
            {
                _trials[track.Source] = item with { At = DateTimeOffset.UtcNow, Playable = true };
                NotifyTrial();
            }
            else if (manual) PushToast("暂未确认本曲可以完整播放。");
        }
        catch (Exception) { if (manual && Valid()) PushToast("暂时无法确认，请稍后重试。"); }
        finally { if (ReferenceEquals(_checkingTrial, item)) _checkingTrial = null; }
    }

    private async Task<object> TrialRpcAsync(JsonObject p)
    {
        if (GetStr(p, "action") == "clear") ClearTrial(GetStr(p, "source") == "QQ" ? MusicSource.QQ : MusicSource.Netease);
        if (GetStr(p, "action") == "check" && CurrentTrial() is { } item)
            await CheckTrialAsync(item, default, true);
        return TrialStatus();
    }

    private void UpdateTrialSettings(JsonObject p)
    {
        if (p["neteaseTrialReminder"] != null)
            _settings.NeteaseTrialReminder = Math.Clamp(GetInt(p, "neteaseTrialReminder"), 0, 2);
        if (p["qqTrialReminder"] != null)
            _settings.QqTrialReminder = Math.Clamp(GetInt(p, "qqTrialReminder"), 0, 2);
        if (p["recheckTrialAccess"] != null) _settings.RecheckTrialAccess = GetBool(p, "recheckTrialAccess");
        if (_settings.NeteaseTrialReminder == 0) _trials.Remove(MusicSource.Netease);
        if (_settings.QqTrialReminder == 0) _trials.Remove(MusicSource.QQ);
        ScheduleTrialChecks();
        NotifyTrial();
    }
}
