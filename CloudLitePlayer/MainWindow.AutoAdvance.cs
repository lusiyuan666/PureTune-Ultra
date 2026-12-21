using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer;

public partial class MainWindow
{
    private CancellationTokenSource? _automaticAdvance;

    private bool CancelAutomaticAdvance()
    {
        if (_automaticAdvance is not { } pending) return false;
        _automaticAdvance = null;
        pending.Cancel();
        return true;
    }

    // Only the natural end-of-track path may skip unavailable recordings.
    // A direct click still opens that exact song and reports its own error.
    private async Task AdvanceAfterEndAsync()
    {
        CancelAutomaticAdvance();
        var candidates = _player.AutomaticCandidates();
        if (candidates.Count == 0 || _isReallyExiting) return;
        var previous = _player.CurrentTrack;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        request.CancelAfter(TimeSpan.FromSeconds(15));
        _automaticAdvance = request;
        bool Current() => ReferenceEquals(_automaticAdvance, request) && !_isReallyExiting &&
                          ReferenceEquals(previous, _player.CurrentTrack);
        try
        {
            var (index, value) = await FindPlayableAsync(candidates,
                (track, ct) => ResolveWithOfflineAsync(track, CapturePlaybackKey(track), ct), Current, request.Token);
            if (!Current()) return;
            if (index < 0 || value == null)
            {
                ShowToast($"接下来的 {candidates.Count} 首歌曲均无法播放，已停止自动切歌");
                return;
            }
            if (!IsPlaybackCurrent(value.Key)) return;
            _automaticAdvance = null;
            for (int i = 0; i < index; i++) _player.ConsumeSkippedNext(candidates[i]);
            if (!candidates[index].IsLocal && value.Key.OfflineGeneration == null) _prefetchedUrl = new(value, DateTime.UtcNow);
            if (index > 0) ShowToast($"已跳过 {index} 首暂时无法播放的歌曲");
            await PlayTrackAsync(candidates[index]);
        }
        catch (OperationCanceledException)
        {
            if (Current() && !_updateLifetime.IsCancellationRequested) ShowToast("下一首加载超时，已停止自动切歌");
        }
        catch (Exception)
        {
            if (Current()) ShowToast("下一首加载失败，请检查网络或手动选歌");
        }
        finally
        {
            if (ReferenceEquals(_automaticAdvance, request)) _automaticAdvance = null;
        }
    }

    internal static async Task<(int Index, PlaybackResolution? Value)> FindPlayableAsync(
        IReadOnlyList<TrackItem> candidates, Func<TrackItem, CancellationToken, Task<PlaybackResolution>> resolve,
        Func<bool> current, CancellationToken ct)
    {
        for (int i = 0; i < Math.Min(candidates.Count, 3); i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!current()) return (-1, null);
            var value = await resolve(candidates[i], ct).WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (!current()) return (-1, null);
            if (value.Key.IsTrack(candidates[i]) && !string.IsNullOrWhiteSpace(value.Url)) return (i, value);
        }
        return (-1, null);
    }
}
