using System.IO;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

// Device lists and cross-platform appendices only hold track references.
// A damaged file is never interpreted as an empty list during a write.
internal sealed class DevicePlaylistStore(string directory)
{
    private static readonly JsonSerializerOptions Options = new() { IgnoreReadOnlyProperties = true };
    internal sealed record Entry(string Key, string Name, List<TrackItem> Tracks);
    internal static string Overlay(PlaylistItem p, string account)
    {
        if (!PlaylistSongEditor.CanEdit(p) || string.IsNullOrWhiteSpace(account) ||
            account == "anon" || !account.All(char.IsAsciiLetterOrDigit))
            throw new InvalidOperationException("请先登录并确认歌单归属");
        return $"extra_{p.Source}_{account}_{p.Id}";
    }

    private string FileName(string key)
    {
        if (string.IsNullOrEmpty(key) || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-'))
            throw new InvalidDataException("无效的本机歌单编号");
        return Path.Combine(directory, key + ".json");
    }

    internal Entry Read(string key)
    {
        var file = FileName(key);
        if (key.StartsWith("extra_", StringComparison.Ordinal) && !File.Exists(file))
            return new(key, "", []);
        var entry = JsonSerializer.Deserialize<Entry>(File.ReadAllBytes(file), Options);
        if (entry == null || entry.Key != key || entry.Name == null || entry.Tracks == null ||
            entry.Tracks.Any(t => t == null || !Valid(t)))
            throw new InvalidDataException("本机歌单数据异常，已保留原文件");
        return entry;
    }

    internal IEnumerable<Entry> Lists()
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (var file in Directory.EnumerateFiles(directory, "device_*.json"))
        {
            Entry list;
            try { list = Read(Path.GetFileNameWithoutExtension(file)); }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException) { continue; }
            yield return list;
        }
    }

    private void Save(Entry list, bool create = false)
    {
        Directory.CreateDirectory(directory);
        string file = FileName(list.Key), temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(list, Options));
            File.Move(temp, file, overwrite: !create);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal Entry Create(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || Lists().Any(x => x.Name == name.Trim()))
            throw new InvalidOperationException("本机歌单名为空或已存在");
        Entry item = new("device_" + Guid.NewGuid().ToString("N"), name.Trim(), []);
        Save(item, create: true);
        return item;
    }

    internal void Delete(string key)
    {
        if (!key.StartsWith("device_", StringComparison.Ordinal)) throw new InvalidOperationException();
        Read(key);
        File.Delete(FileName(key));
    }

    private static bool Valid(TrackItem t) => t.Source switch
    {
        MusicSource.Local => Path.IsPathFullyQualified(t.ExternalId),
        MusicSource.Netease => t.Id > 0 && (t.CloudSongId == 0 || t.HasCloudCatalogMatch),
        MusicSource.QQ => t.Id < 0 && !string.IsNullOrWhiteSpace(t.ExternalId),
        _ => false
    };

    internal bool Change(string key, TrackItem song, bool add)
    {
        if (!Valid(song) || (!key.StartsWith("device_", StringComparison.Ordinal) &&
            !(key.StartsWith("extra_QQ_", StringComparison.Ordinal) && song.Source == MusicSource.Netease) &&
            !(key.StartsWith("extra_Netease_", StringComparison.Ordinal) && song.Source == MusicSource.QQ)))
            throw new InvalidOperationException("不支持该曲目或歌单");
        var list = Read(key);
        int index = list.Tracks.FindIndex(t => t.Source == song.Source && t.Source switch
        {
            MusicSource.Local => string.Equals(t.ExternalId, song.ExternalId, StringComparison.OrdinalIgnoreCase),
            MusicSource.QQ => t.ExternalId == song.ExternalId,
            _ => t.Id == song.Id
        });
        if ((index >= 0) == add) return false;
        if (add) list.Tracks.Add(song);
        else list.Tracks.RemoveAt(index);
        Save(list);
        return true;
    }
}
