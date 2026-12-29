using System.IO;
using System.Text.Json.Nodes;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

namespace CloudLitePlayer.Bridge;

public sealed partial class PureTuneBridge
{
    private List<LyricLine> _unshiftedLyrics = [];
    private string? _timingTrack;
    private long _matchVersion;

    private List<LyricLine> ApplyTiming(TrackItem track) => LyricTools.Shift(_unshiftedLyrics,
        _settings.GlobalLyricOffsetSteps, _settings.SongLyricOffsetSteps.GetValueOrDefault(LyricTools.Key(track) ?? ""));

    private Task<List<LyricLine>> FetchVersionAsync(LyricMatch version) =>
        version.Source == MusicSource.QQ ? _qq.GetLyricsAsync(version.ExternalId, version.Id)
            : _netease.GetLyricsAsync(version.Id);

    private async Task<List<LyricLine>> DefaultLyricsAsync(TrackItem track, bool online)
    {
        if (track.Source == MusicSource.Local)
        {
            string path = Path.ChangeExtension(track.ExternalId, ".lrc");
            if (File.Exists(path)) return LrcParser.Parse(await File.ReadAllTextAsync(path), null);
            return await LyricTools.LocalAsync(track, [], online, _netease.GetLyricsAsync, _netease.SearchSongsAsync, default);
        }
        if (track.Source == MusicSource.QQ) return await _qq.GetLyricsAsync(track.ExternalId, track.Id);
        return await _netease.GetLyricsAsync(track.CloudSongId > 0 ? track.CloudSongId : track.Id);
    }

    private async Task<object> EditLyricsAsync(JsonObject p)
    {
        if (_player.CurrentTrack is not { } track || !SameTrack(track, DeserializeTrack(p["track"]?.AsObject())))
            throw new InvalidOperationException("歌曲已切换");
        string key = LyricTools.Key(track) ?? "";
        string action = GetStr(p, "action");
        if (action == "search")
        {
            string query = GetStr(p, "query").Trim();
            if (query.Length == 0) return Array.Empty<object>();
            var songs = GetStr(p, "source") == "QQ" ? await _qq.SearchSongsAsync(query, 15)
                : await _netease.SearchSongsAsync(query, 15);
            return songs.Select(SerializeTrack).ToList();
        }
        if (action is "match" or "reset" or "local")
        {
            long version = ++_matchVersion;
            long sidecar = _sidecarVersion;
            LyricMatch? candidate = null;
            if (action == "match")
            {
                var t = DeserializeTrack(p["candidate"]?.AsObject());
                if (t == null || t.Source == MusicSource.Local || key == "" || LyricTools.Key(t) == null)
                    throw new InvalidOperationException("无法识别歌曲");
                candidate = new LyricMatch(t.Source, t.Id, t.ExternalId, t.Name, t.Artists);
            }
            if (action == "local")
            {
                _settings.MatchLocalLyricsOnline = GetBool(p, "enabled");
                AppSettingsService.SaveAsync(_settings);
            }
            if (action != "local" || (track.Source == MusicSource.Local && !_settings.LyricMatches.ContainsKey(key)))
            {
                var result = candidate != null ? await FetchVersionAsync(candidate)
                    : await DefaultLyricsAsync(track, _settings.MatchLocalLyricsOnline);
                if (version != _matchVersion || sidecar != _sidecarVersion || _disposed || !SameTrack(track, _player.CurrentTrack))
                    throw new InvalidOperationException("歌曲已切换");
                if (candidate != null && result.Count == 0) throw new InvalidOperationException("该版本暂无歌词，已保留原歌词");
                if (candidate != null) _settings.LyricMatches[key] = candidate;
                else _settings.LyricMatches.Remove(key);
                _timingTrack = MakeTrackKey(track);
                _unshiftedLyrics = result;
            }
        }
        if (action == "global") _settings.GlobalLyricOffsetSteps = LyricTools.Clamp(GetInt(p, "value"));
        if (action == "song" && key != "")
        {
            int steps = LyricTools.Clamp(GetInt(p, "value"));
            if (steps == 0) _settings.SongLyricOffsetSteps.Remove(key);
            else _settings.SongLyricOffsetSteps[key] = steps;
        }
        if (action != "read")
        {
            AppSettingsService.SaveAsync(_settings);
            if (_timingTrack == MakeTrackKey(track))
            {
                _currentLyrics = ApplyTiming(track);
                _lyricCues = LyricCues.Build(_currentLyrics);
                _activeLyricIndex = -1;
                if (_desktopLyrics is { IsVisible: true } win)
                {
                    if (_currentLyrics.Count != 0) win.SetLyricsList(_currentLyrics, track);
                    else win.SetTrackFallback(track, false, false);
                }
                UpdateActiveLyricLine(_player.Position);
                PushLyricsPayload(track);
            }
        }
        return new { global = _settings.GlobalLyricOffsetSteps, song = _settings.SongLyricOffsetSteps.GetValueOrDefault(key),
            local = _settings.MatchLocalLyricsOnline, canMatch = key.Length > 0,
            match = _settings.LyricMatches.GetValueOrDefault(key)?.Name };
    }
}
