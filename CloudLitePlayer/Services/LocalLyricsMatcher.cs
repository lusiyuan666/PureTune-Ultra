using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;
using Microsoft.VisualBasic;

namespace CloudLitePlayer.Services;

internal sealed record LocalLyrics(List<LyricLine> Lines, string Source, bool Manual = false)
{
    public static LocalLyrics Empty => new([], "未匹配");
    public bool Timed => Lines.Any(line => line.Words.Count != 0);
}

// Only a title/artist search goes to a music provider. Matching never changes the local
// track ID, playback URL, cover, audio quality or the user's per-track timing adjustment.
internal sealed class LocalLyricsMatcher(QQMusicApiClient qq, NeteaseApiClient netease, string cacheDirectory)
{
    private sealed record Row(TimeSpan Time, string Text, string Translation, string Romanization, LyricWord[] Words, bool IsCredit = false);
    private sealed record Cache(long Size, long Modified, string Source, bool Manual, Row[] Lines);

    private static (string Title, string Artist) Metadata(TrackItem t)
    {
        string title = t.Name.Trim();
        string artist = t.Artists.Trim();
        if (artist is "未知艺术家" or "未知歌手" or "Unknown Artist") artist = "";
        if (t.IsLocal && title == Path.GetFileNameWithoutExtension(t.LocalFilePath))
        {
            title = Regex.Replace(title, @"^\d{1,3}[\s._-]+(?=\S)", "");
            var parts = title.Split(" - ", 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && (artist.Length == 0 || Normalize(parts[0]) == Normalize(artist)))
                (artist, title) = (parts[0], parts[1]);
        }
        return (title, artist);
    }

    public static string Query(TrackItem t)
    {
        var (title, artist) = Metadata(t);
        string value = $"{title} {artist.Split(" / ")[0]}".Trim();
        return TextLimits.Prefix(value, 160);
    }

    private static string Normalize(string s)
    {
        s = s.Normalize(NormalizationForm.FormKC);
        if (s.Any(c => c >= '\u3400'))
        {
            try { s = Strings.StrConv(s, VbStrConv.SimplifiedChinese, 0x804) ?? s; }
            catch (ArgumentException) { }
        }
        return new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }

    private static string BaseTitle(string title) =>
        Normalize(Regex.Replace(title, @"\s*[\(\[（【].*?[\)\]）】]", ""));
    private static bool Live(string title) =>
        Regex.IsMatch(title, @"(?i)(?<![a-z])live(?![a-z])|现场|現場|演唱会|演唱會");
    private static string Variant(string s) =>
        Normalize(Regex.Match(s, @"(?i)伴奏|纯音乐|純音樂|instrumental|remix|翻唱|demo|加速|降调|慢速|消音|karaoke").Value);

    // Different recordings of the same song often have different lyric timing.
    internal static int Score(TrackItem local, TrackItem online)
    {
        var (title, artist) = Metadata(local);
        var name = Normalize(title);
        if (name.Length == 0 || online.DurationMs <= 0 || local.DurationMs <= 0) return -1;
        long delta = Math.Abs(local.DurationMs - online.DurationMs);
        var who = Normalize(artist);
        if (delta > (who.Length == 0 ? 1800 : 5500)) return -1;
        bool exact = name == Normalize(online.Name);
        if (!exact && (BaseTitle(title).Length == 0 || BaseTitle(title) != BaseTitle(online.Name))) return -1;
        if (Live(title) != Live(online.Name) || Variant(title) != Variant(online.Name)) return -1;
        if (who.Length == 0 && !exact) return -1;
        if (who.Length > 0 && who != Normalize(online.Artists) &&
            !artist.Split([" / ", "、", "&", " feat. "], StringSplitOptions.RemoveEmptyEntries)
                .Select(Normalize).Intersect(online.Artists.Split([" / ", "、", "&", " feat. "],
                    StringSplitOptions.RemoveEmptyEntries).Select(Normalize)).Any(a => a.Length > 0))
            return -1;
        bool sameAlbum = !string.IsNullOrEmpty(local.Album) && Normalize(local.Album) == Normalize(online.Album);
        return 100 + (exact ? 25 : 0) + (sameAlbum ? 35 : 0) - (int)(delta / 100);
    }

    public async Task<List<TrackItem>> SearchAsync(string query, MusicSource source, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var songs = source == MusicSource.QQ
                ? await qq.SearchSongsAsync(query, 16, timeout.Token).ConfigureAwait(false)
                : await netease.SearchSongsAsync(query, 16, timeout.Token).ConfigureAwait(false);
            return songs.Where(t => !t.IsLocal).Take(16).ToList();
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return []; }
    }

    public async Task<LocalLyrics> FetchAsync(TrackItem online, bool manual, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            var lines = online.Source == MusicSource.QQ
                ? await qq.GetLyricsAsync(online.ExternalId, online.Id < 0 ? -online.Id : 0, timeout.Token).ConfigureAwait(false)
                : await netease.GetLyricsAsync(online.Id, timeout.Token).ConfigureAwait(false);
            if (lines.Count == 0 || !lines.Any(l => !l.IsCredit && !string.IsNullOrWhiteSpace(l.Text) && l.Time > TimeSpan.Zero)) return LocalLyrics.Empty;
            string platform = online.Source == MusicSource.QQ ? "QQ 音乐" : "网易云音乐";
            return new(lines, $"{platform} · {online.Name} / {online.Artists} · {online.Album}", manual);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return LocalLyrics.Empty; }
    }

    public async Task<LocalLyrics> ResolveAsync(TrackItem t, MusicSource preferred, bool allowOnline, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (t.CloudSongId > 0 && (t.CloudOwnerId <= 0 || t.CloudOwnerId != netease.CurrentUser.UserId))
            return LocalLyrics.Empty;
        var saved = ReadCache(t);
        if (saved?.Manual == true) return saved;
        if (!t.IsLocal)
        {
            // 在线曲目只替换用户明确选过的歌词，默认始终读原音源。
            var lines = t.Source == MusicSource.QQ
                ? await qq.GetLyricsAsync(t.ExternalId, t.Id < 0 ? -t.Id : 0, ct).ConfigureAwait(false)
                : t.CloudSongId > 0 ? await CloudLyrics.ResolveAsync(t, netease.GetLyricsAsync, netease.SearchSongsAsync, ct).ConfigureAwait(false)
                : await netease.GetLyricsAsync(t.Id, ct).ConfigureAwait(false);
            return lines.Count == 0 ? LocalLyrics.Empty :
                new(lines, t.Source == MusicSource.QQ ? "QQ 音乐 · 原版" : "网易云音乐 · 原版");
        }
        var sidecar = await ReadSidecarAsync(t.LocalFilePath, ct).ConfigureAwait(false);
        if (sidecar.Count > 0) return new(sidecar, "同名 LRC");
        if (saved != null) return saved;
        string query = Query(t);
        if (!allowOnline || query.Length == 0) return LocalLyrics.Empty;

        var first = preferred == MusicSource.QQ ? MusicSource.QQ : MusicSource.Netease;
        var second = first == MusicSource.QQ ? MusicSource.Netease : MusicSource.QQ;
        var best = LocalLyrics.Empty;
        foreach (var provider in new[] { first, second })
        {
            ct.ThrowIfCancellationRequested();
            var list = await SearchAsync(query, provider, ct).ConfigureAwait(false);
            var candidate = list.Select(song => (Song: song, Score: Score(t, song)))
                .Where(pair => pair.Score >= 0).OrderByDescending(pair => pair.Score).FirstOrDefault().Song;
            if (candidate == null) continue;
            var result = await FetchAsync(candidate, false, ct).ConfigureAwait(false);
            if (result.Timed || best.Lines.Count == 0) best = result;
            if (best.Timed) break;
        }
        if (best.Lines.Count != 0) Save(t, best, ct);
        return best;
    }

    private string CacheFile(TrackItem t)
    {
        if (t.IsLocal) return Path.Combine(cacheDirectory, $"{t.Id:X16}.json");
        var identity = t.CloudSongId > 0 ? $"cloud:{t.CloudOwnerId}:{t.CloudSongId}" : t.Source == MusicSource.QQ && !string.IsNullOrWhiteSpace(t.ExternalId)
            ? $"QQ:mid:{t.ExternalId}" : FormattableString.Invariant($"{t.Source}:id:{t.Id}");
        return Path.Combine(cacheDirectory, "online-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))) + ".json");
    }

    private LocalLyrics? ReadCache(TrackItem t)
    {
        try
        {
            var file = new FileInfo(CacheFile(t));
            if (!file.Exists || file.Length > 4 * 1024 * 1024) return null;
            var audio = t.IsLocal ? new FileInfo(t.LocalFilePath) : null;
            using var stream = file.OpenRead();
            var entry = JsonSerializer.Deserialize<Cache>(stream);
            if (entry?.Lines is not { Length: > 0 and <= 10000 } || entry.Size != (audio?.Length ?? 0) ||
                entry.Modified != (audio?.LastWriteTimeUtc.Ticks ?? 0) || (!t.IsLocal && !entry.Manual)) return null;
            var lines = new List<LyricLine>(entry.Lines.Length);
            foreach (var r in entry.Lines)
            {
                if (r?.Text == null || r.Words == null || r.Time < TimeSpan.Zero ||
                    r.Words.Any(w => w.Offset < 0 || w.Length < 0 || w.Offset > r.Text.Length - w.Length)) return null;
                lines.Add(new LyricLine { Time = r.Time, Text = r.Text, Translation = r.Translation ?? "",
                    Romanization = r.Romanization ?? "", Words = r.Words, IsCredit = r.IsCredit });
            }
            return new(lines, entry.Source, entry.Manual);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return null; }
    }

    public bool Save(TrackItem t, LocalLyrics value, CancellationToken ct)
    {
        if (value.Lines.Count == 0 || (!t.IsLocal && !value.Manual)) return false;
        var file = CacheFile(t);
        string temp = $"{file}.{Guid.NewGuid():N}.tmp";
        try
        {
            ct.ThrowIfCancellationRequested();
            var audio = t.IsLocal ? new FileInfo(t.LocalFilePath) : null;
            var data = new Cache(audio?.Length ?? 0, audio?.LastWriteTimeUtc.Ticks ?? 0, value.Source, value.Manual,
                value.Lines.Select(l => new Row(l.Time, l.Text, l.Translation, l.Romanization, l.Words.ToArray(), l.IsCredit)).ToArray());
            Directory.CreateDirectory(cacheDirectory);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, data);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, file, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return false; }
        finally
        {
            try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Reset(TrackItem t)
    {
        if (File.Exists(CacheFile(t))) File.Delete(CacheFile(t));
    }

    private static async Task<List<LyricLine>> ReadSidecarAsync(string audioPath, CancellationToken ct)
    {
        try
        {
            var lyricPath = Path.ChangeExtension(audioPath, ".lrc");
            if (!File.Exists(lyricPath) || new FileInfo(lyricPath).Length > 2 * 1024 * 1024) return [];
            return LrcParser.Parse(await File.ReadAllTextAsync(lyricPath, ct));
        }
        catch (OperationCanceledException) { throw; }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
        catch (ArgumentException) { return []; }
    }
}
