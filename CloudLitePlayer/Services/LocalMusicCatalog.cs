using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;
using System.Runtime.InteropServices;

namespace CloudLitePlayer.Services;

internal enum LocalSection { Songs, Albums, Artists }

internal sealed class LocalGroup(string key, string name, string subtitle, string detail, List<TrackItem> songs, bool artist)
    : INotifyPropertyChanged
{
    public string Key { get; } = key;
    public string Name { get; } = name;
    public string Subtitle { get; } = subtitle;
    public string Detail { get; } = detail;
    public List<TrackItem> Songs { get; } = songs;
    public bool IsArtist { get; } = artist;
    public string Initial => System.Globalization.StringInfo.GetNextTextElement(Name);
    public string? Art => IsArtist ? _avatar : Songs[0].CoverUrl;
    private static readonly PropertyChangedEventArgs SlotChanged = new(nameof(SlotWidth));
    private double _slotWidth;
    public double SlotWidth
    {
        get => _slotWidth;
        set
        {
            if (_slotWidth == value) return;
            _slotWidth = value;
            PropertyChanged?.Invoke(this, SlotChanged);
        }
    }
    private string? _avatar;
    public void SetAvatar(string url)
    {
        _avatar = url;
        PropertyChanged?.Invoke(this, new(nameof(Art)));
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

internal static class LocalMusicCatalog
{
    private static readonly Regex Credits = new(@"[/、，;；]|,\s+|\s+(?:&|feat\.?|ft\.?)\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(200));

    public static string[] Artists(string text)
    {
        string[] parts;
        try { parts = Credits.Split(text); }
        catch (RegexMatchTimeoutException) { return [text]; }
        var names = parts.Select(n => n.Trim()).Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return names.Length == 0 ? ["未知艺术家"] : names;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int LCMapStringEx(string locale, uint flags, string source, int length,
        [Out] char[] result, int capacity, IntPtr version, IntPtr reserved, IntPtr handle);

    public static string Key(string text)
    {
        string clean = string.Join(' ', text.Normalize(NormalizationForm.FormKC)
            .Split((char[]?)null, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        if (clean.Any(c => c >= '\u3400' && c <= '\u9fff'))
        {
            var result = new char[clean.Length * 2];
            int length = LCMapStringEx("zh-CN", 0x02000000, clean, clean.Length, result, result.Length,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (length > 0) clean = new string(result, 0, length);
        }
        return clean.ToUpperInvariant();
    }

    private static string Release(TrackItem t)
    {
        var date = t.LocalTags?.Date ?? "";
        return Regex.Match(date, @"^\d{4}(?:-\d\d(?:-\d\d)?)?").Value;
    }

    private static int TrackNo(TrackItem t)
    {
        if (t.LocalTags is { Track: > 0 } tag) return tag.Track;
        var prefix = Regex.Match(Path.GetFileNameWithoutExtension(t.LocalFilePath), @"^\d{1,4}(?=[.\s_-])");
        return int.TryParse(prefix.Value, out int n) ? n : int.MaxValue;
    }

    private static string FolderKey(TrackItem track)
    {
        string directory = Path.GetDirectoryName(track.LocalFilePath) ?? "";
        if (Regex.IsMatch(Path.GetFileName(directory), @"^(?:cd|disc|disk)[ _-]*\d+$", RegexOptions.IgnoreCase))
            directory = Path.GetDirectoryName(directory) ?? directory;
        return directory.ToUpperInvariant();
    }

    // Recover missing album artists from other tracks on that release. Keep compilations
    // together by folder when there is no unambiguous credit.
    private static Dictionary<(string Album, string Folder), string> InferOwners(
        IReadOnlyList<TrackItem> tracks, CancellationToken ct)
    {
        var owners = new Dictionary<(string, string), string>();
        if (tracks.All(t => !string.IsNullOrWhiteSpace(t.LocalTags?.AlbumArtist))) return owners;
        foreach (var group in tracks.GroupBy(t => (Key(t.Album), FolderKey(t))))
        {
            ct.ThrowIfCancellationRequested();
            var credits = group.Select(t => t.LocalTags?.AlbumArtist).OfType<string>()
                .Where(n => !string.IsNullOrWhiteSpace(n)).Select(Key).Distinct().Take(2).ToList();
            if (credits.Count == 0)
                credits = group.Select(t => Key(Artists(t.Artists)[0])).Distinct().Take(2).ToList();
            if (credits.Count == 1 && credits[0] != "未知艺术家") owners[group.Key] = credits[0];
        }
        return owners;
    }

    public static List<LocalGroup> Build(IReadOnlyList<TrackItem> tracks, LocalSection section, CancellationToken ct)
    {
        var buckets = new Dictionary<string, List<TrackItem>>();
        var labels = new Dictionary<string, string>();
        bool artist = section == LocalSection.Artists;
        var inferred = artist ? null : InferOwners(tracks, ct);
        foreach (var track in tracks)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var label in artist ? Artists(track.Artists) : [track.Album])
            {
                string key = Key(label);
                if (!artist)
                {
                    var owner = track.LocalTags?.AlbumArtist;
                    // An album can have many guest singers. Only a real album artist identifies
                    // the release across directories. Untagged albums stay in their own folder.
                    string folder = FolderKey(track);
                    if (string.IsNullOrWhiteSpace(owner)) inferred!.TryGetValue((key, folder), out owner);
                    string scope = !string.IsNullOrWhiteSpace(owner) && label != "未知专辑"
                        ? "artist:" + Key(owner) : "dir:" + folder;
                    key += "\0" + scope;
                }
                if (!buckets.TryGetValue(key, out var list))
                {
                    buckets[key] = list = [];
                    labels[key] = label;
                }
                if (list.Count == 0 || !ReferenceEquals(list[^1], track)) list.Add(track);
            }
        }

        var groups = new List<LocalGroup>();
        foreach (var (key, group) in buckets)
        {
            ct.ThrowIfCancellationRequested();
            if (artist)
            {
                int albums = group.Select(t => Key(t.Album)).Distinct().Count();
                groups.Add(new(key, labels[key], $"{group.Count} 首 · {albums} 张专辑", "", group, true));
                continue;
            }
            var ordered = group.OrderBy(t => Math.Max(1, t.LocalTags?.Disc ?? 1)).ThenBy(TrackNo).ToList();
            var people = group.Select(t => t.Artists).Distinct().Take(2).ToList();
            string by = group.Select(t => t.LocalTags?.AlbumArtist).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? "";
            if (string.IsNullOrWhiteSpace(by)) by = people.Count == 1 ? people[0] : "群星";
            string date = group.Select(Release).Max(StringComparer.Ordinal) ?? "";
            string detail = date.Length == 0 ? $"{group.Count} 首" : $"{date} · {group.Count} 首";
            groups.Add(new(key, labels[key], by, detail, ordered, false));
        }
        return artist ? groups.OrderByDescending(g => g.Songs.Count).ThenBy(g => g.Name).ToList()
            : groups.OrderByDescending(g => Release(g.Songs[0]), StringComparer.Ordinal).ThenBy(g => g.Name).ToList();
    }
}
