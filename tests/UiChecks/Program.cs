using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using CloudLitePlayer.Bridge;
using CloudLitePlayer.Models;

// Exercise the v1.4 WebView boundary without starting WebView2, audio or any account.
static object? Call(string name, params object?[] args) =>
    (typeof(PureTuneBridge).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(name)).Invoke(null, args);
static void Check(bool ok, string name)
{
    if (!ok) throw new Exception(name);
}
static TrackItem Track(MusicSource source, long id, string mid) => new() { Source = source, Id = id, ExternalId = mid };
var a = Track(MusicSource.QQ, 0, "A");
foreach (var b in new[] { Track(MusicSource.Netease, 0, "A"), Track(MusicSource.QQ, 1, "A"), Track(MusicSource.QQ, 0, "B") })
{
    Check(!(bool)Call("SameTrack", a, b)!, "distinct track");
    Check(!Equals(Call("MakeTrackKey", a), Call("MakeTrackKey", b)), "distinct key");
}
Check((bool)Call("SameTrack", a, Track(MusicSource.QQ, 0, "A"))!, "zero id");
Check(!(bool)Call("SameTrack", a, null)!, "empty queue");
var track = Call("DeserializeTrack", JsonNode.Parse("""{"id":42,"source":"Netease","name":"Test"}""")) as TrackItem;
Check(track is { Id: 42, Source: MusicSource.Netease }, "track DTO");
var lines = new List<LyricLine> { new() { Text = "Demo", Time = TimeSpan.FromSeconds(2), Translation = "测试" } };
var payload = JsonSerializer.SerializeToNode(Call("SerializeLyrics", lines))!;
Check(payload[0]!["text"]!.ToString() == "Demo" && payload[0]!["translation"]!.ToString() == "测试", "lyric DTO");
Console.WriteLine("UI bridge checks passed");
