using CloudLitePlayer.Models;
using System.IO;
using System.Globalization;
using System.Text.RegularExpressions;

namespace CloudLitePlayer.Services;

// Never dereference a pasted URL. Extract the site and a positive ID then use the
// platform reader, with its normal session, pagination and cancellation semantics.
internal readonly record struct PlaylistAddress(MusicSource Source, long Id)
{
    internal static PlaylistAddress Parse(string input, MusicSource preferred)
    {
        string text = input.Trim();
        if (text.Length > 2048) throw new FormatException();
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme is not ("https" or "http") || !uri.IsDefaultPort || uri.UserInfo.Length > 0)
                throw new FormatException();
            var route = uri.Fragment.StartsWith("#/") ? uri.Fragment[1..] : uri.PathAndQuery;
            var pieces = route.Split('?',2);
            string path = pieces[0].TrimEnd('/');
            bool qq = uri.IdnHost is "y.qq.com" or "i.y.qq.com" or "c.y.qq.com";
            if (!qq && uri.IdnHost is not ("music.163.com" or "y.music.163.com")) throw new FormatException();
            preferred = qq ? MusicSource.QQ : MusicSource.Netease;
            var segment = Regex.Match(path, @"(?:^|/)(?:playlist|playsquare|taoge)/(\d+)(?:\.html)?$");
            if (segment.Success) text = segment.Groups[1].Value;
            else
            {
                if (pieces.Length != 2 || !Regex.IsMatch(path, @"(?:^|/)(playlist|playsquare|taoge|singleSonglist)(?:\.html)?$"))
                    throw new FormatException();
                var ids = pieces[1].Split('&').Select(q => q.Split('=',2))
                    .Where(kv => kv.Length == 2 && kv[0] is "id" or "disstid" or "tid").ToArray();
                if (ids.Length != 1) throw new FormatException();
                text = ids[0][1];
            }
        }
        if (preferred is not (MusicSource.Netease or MusicSource.QQ) ||
            !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw new FormatException();
        return new(preferred,id);
    }
}

internal sealed record MixPlan(DeviceBook Before, DeviceBook After, DeviceList Target, int Added, int Duplicates, int Skipped)
{
    internal static MixPlan Prepare(DeviceBook book, Guid targetKey, string name, IEnumerable<TrackItem> tracks, long owner, int skipped)
    {
        var previous = book.Lists.FirstOrDefault(x=>x.Key == targetKey);
        name = name.Trim();
        if (previous == null && (targetKey != Guid.Empty || name.Length is 0 or > 40 || name.Any(char.IsControl) ||
            book.Lists.Count >= 500 || book.Lists.Any(x=>x.Name.Equals(name,StringComparison.OrdinalIgnoreCase))))
            throw new ArgumentException("请为新歌单填写未被使用的名称。");
        var into = previous ?? new DeviceList(Guid.NewGuid(), name, []);
        var unique = into.Songs.Select(t=>DevicePlaylistStore.Key(t.ToTrackItem())).ToHashSet(StringComparer.Ordinal);
        List<TrackItem> additions = [];
        int duplicates = 0;
        foreach (var song in tracks)
        {
            if (song.CloudSongId > 0 && (owner <= 0 || song.CloudOwnerId != owner) ||
                song.Id == 0 || string.IsNullOrWhiteSpace(song.Name) ||
                song.IsLocal && (string.IsNullOrEmpty(song.LocalFilePath) || !File.Exists(song.LocalFilePath)))
            { skipped++; continue; }
            if (!unique.Add(DevicePlaylistStore.Key(song))) { duplicates++; continue; }
            if (unique.Count > 20000) throw new InvalidDataException("合并后超过两万首，请减少来源。");
            additions.Add(song);
        }
        var merged = DevicePlaylistStore.Append(into,additions);
        var lists = book.Lists.ToList();
        if (previous == null) lists.Add(merged);
        else lists[lists.IndexOf(previous)] = merged;
        return new(book,new(1,lists),merged,additions.Count,duplicates,skipped);
    }
}
