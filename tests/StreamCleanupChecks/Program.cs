using System.IO;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

var root = Directory.CreateTempSubdirectory("puretune-stream-test-").FullName;
// Isolate all cleanup targets including the process default before touching AppSettingsService.
Environment.SetEnvironmentVariable("TEMP", root);
Environment.SetEnvironmentVariable("TMP", root);
var custom = Directory.CreateDirectory(Path.Combine(root, "my-files")).FullName;
if (!Path.GetFullPath(Path.GetTempPath()).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
    throw new Exception("temporary root is not isolated");
AppSettingsService.SetActiveAudioTempCacheDir(custom);
if (!AppSettingsService.DefaultAudioTempCacheDir.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
    throw new Exception("default directory is not isolated");
string FileIn(string dir, string name)
{
    string path = Path.Combine(dir, name);
    File.WriteAllText(path, "fixture");
    return path;
}
var personal = FileIn(custom, "stream_notes.txt");
var recording = FileIn(custom, "stream_123_456.mp3");
AppSettingsService.CleanupAllStreamTempFiles(custom);
if (!File.Exists(personal) || !File.Exists(recording))
    throw new Exception("清理误删自定义目录中用户的 stream_ 文件");
Console.WriteLine("通过 用户文件保留");

var netease = StreamTempStore.Prepare(custom, MusicSource.Netease);
var qq = StreamTempStore.Prepare(custom, MusicSource.QQ);
string Name(long id) => $"stream_{id}_{Guid.NewGuid():N}.mp3";
var other = FileIn(qq, Name(-23));
var old = FileIn(netease, Name(24));
var recent = FileIn(netease, Name(25));
var keep = FileIn(netease, "stream_private.mp3");
var nested = FileIn(Directory.CreateDirectory(Path.Combine(netease, "backup")).FullName, Name(42));
File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-1));
var info = StreamTempStore.Inspect(custom, MusicSource.Netease);
if (info.Files != 2 || info.Bytes != 14 || !File.Exists(old)) throw new Exception("只读快照");
StreamTempStore.Prepare(custom, MusicSource.Netease);
if (File.Exists(old) || !File.Exists(recent) || !File.Exists(other)) throw new Exception("过期与分平台清理");
if (StreamTempStore.Inspect(custom, MusicSource.Netease, DateTime.MaxValue, new HashSet<string> { recent }).Removed != 0 ||
    !File.Exists(recent)) throw new Exception("保护播放或预加载引用");
using (var handle = File.OpenRead(recent))
{
    var busy = StreamTempStore.Inspect(custom, MusicSource.Netease, DateTime.MaxValue);
    if (busy.Removed != 0 || !File.Exists(recent)) throw new Exception("跳过正在使用的文件");
}
if (StreamTempStore.Inspect(custom, MusicSource.Netease, DateTime.MaxValue).Removed != 1 || !File.Exists(other))
    throw new Exception("手动清理隔离");
if (AppSettingsService.CleanupAllStreamTempFiles(custom) != 1 || File.Exists(other) ||
    !File.Exists(keep) || !File.Exists(nested) || !File.Exists(personal) || !File.Exists(recording))
    throw new Exception("退出清理边界");
Console.WriteLine("通过 双平台统计、过期、文件锁、手动及退出清理");
foreach (string file in new[] { personal, recording, keep, nested }) File.Delete(file);
Directory.Delete(Path.GetDirectoryName(nested)!);
Directory.Delete(netease);
Directory.Delete(qq);
Directory.Delete(custom);
Directory.Delete(root);
