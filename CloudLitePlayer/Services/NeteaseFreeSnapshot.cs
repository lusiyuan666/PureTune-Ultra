using System.IO;
using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public partial class NeteaseApiClient
{
    /// <summary>
    /// Resolve a fresh full-original URL only when the current non-member account is
    /// receiving it without a trial marker. Standard is preferred; free tracks that have
    /// no 128 kbps encode can fall up to ExHigh/Lossless. The normal URL cache is bypassed
    /// so a stale signed URL from before expiry can never be captured.
    /// </summary>
    internal async Task<FreeSnapshotAsset?> GetFreeSnapshotAssetAsync(TrackItem song, CancellationToken ct,
        Action<SongAccessIssue>? unavailable = null)
    {
        if (song.Source != MusicSource.Netease || song.CloudSongId != 0 || song.Id <= 0 ||
            song.DurationMs is < 45000 or > 86400000 || !NeteaseListenProbe.Supports(song))
        {
            unavailable?.Invoke(new("不适用", "曲目不适用"));
            return null;
        }

        long revision, account;
        lock (_sessionLock)
        {
            revision = _sessionRevision;
            account = CurrentUser.UserId;
            if (!CurrentUser.IsLoggedIn || !CurrentUser.MembershipKnown || CurrentUser.VipType != 0)
            {
                unavailable?.Invoke(new("账号受限", "账号状态不适用"));
                return null;
            }
        }

        AudioQuality[] qualities = song.Fee == 0
            ? [AudioQuality.Standard, AudioQuality.ExHigh, AudioQuality.Lossless]
            : [AudioQuality.Standard, AudioQuality.ExHigh];
        SongAccessIssue? issue = song.Fee == 4 ? SongAccessIssue.Album : null;
        void Notice(SongAccessIssue? next) => issue = SongAccessIssue.Prefer(issue, next);
        foreach (var quality in qualities)
        {
            bool matched = false, preview = false;
            long time = 0, bytes = 0;
            void Observe(JsonElement root)
            {
                Notice(SongAccessIssue.Netease(root, song.Id));
                matched = false;
                preview = false;
                time = bytes = 0;
                if (!root.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array ||
                    rows.GetArrayLength() != 1 || rows[0].ValueKind != JsonValueKind.Object) return;
                var item = rows[0];
                if (Number(item, "id") != song.Id || Number(item, "code") is not (200 or 0)) return;
                matched = true;
                time = Number(item, "time");
                bytes = Number(item, "size");
                preview = item.TryGetProperty("freeTrialInfo", out var trial) && trial.ValueKind != JsonValueKind.Null;
            }

            var result = await InspectAsync(song.Id, quality, Observe, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (SessionRevision != revision)
            {
                unavailable?.Invoke(new("账号变化", "账号会话已变化"));
                return null;
            }
            lock (_sessionLock)
            {
                if (CurrentUser.UserId != account || !CurrentUser.IsLoggedIn || !CurrentUser.MembershipKnown ||
                    CurrentUser.VipType != 0)
                {
                    unavailable?.Invoke(new("账号变化", "账号状态已变化"));
                    return null;
                }
            }
            if (!matched)
            {
                Notice(SongAccessIssue.Unknown);
                continue;
            }
            if (preview)
            {
                Notice(SongAccessIssue.Trial);
                if (song.Fee != 0) break;
                continue;
            }
            if (string.IsNullOrWhiteSpace(result.Url))
            {
                Notice(SongAccessIssue.Unknown);
                continue;
            }
            if (bytes < 0 || result.Size != bytes || bytes > PublicSongFile.MaxBytes)
            {
                Notice(SongAccessIssue.Invalid);
                continue;
            }
            if (time is < 45000 or > 86400000)
            {
                Notice(SongAccessIssue.Invalid);
                continue;
            }
            if (!NeteaseAudioUrlPolicy.TryGetTrustedUri(result.Url, out var address))
            {
                Notice(SongAccessIssue.Unknown);
                continue;
            }

            var uri = new UriBuilder(address) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
            string extension = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            if (extension is not (".mp3" or ".m4a" or ".flac" or ".ogg")) extension = ".mp3";
            return new FreeSnapshotAsset(uri, extension, bytes > 1024 ? bytes : 0, time);
        }
        unavailable?.Invoke(issue ?? SongAccessIssue.Unknown);
        return null;
    }

    private static long Number(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out long value) ? value : -1;
}
