using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

static void Check(bool pass, string title)
{
    if (!pass) throw new Exception("FAILED: " + title);
}

var ne = new TrackItem { Id = 11, Name = "第一首" };
var qq = new TrackItem { Id = -11, Source = MusicSource.QQ, Name = "第二首", ExternalId = "mid" };
var source = new PlaylistItem { Id = 101, Name = "source", IsMine = true, IsLikedPlaylist = false };
var target = new PlaylistItem { Id = 102, Name = "target", IsMine = true, IsLikedPlaylist = false };
var qqList = new PlaylistItem { Id = -11, IsMine = true, Source = MusicSource.QQ, ExternalKind = 8, ExternalId = "11" };
var files = Path.Combine(Path.GetTempPath(), "PlaylistChecks-" + Guid.NewGuid().ToString("N"));
var local = new TrackItem { Source = MusicSource.Local, Id = 11, ExternalId = Path.Combine(files, "demo.wav") };
try
{
    var store = new DevicePlaylistStore(files);
    var item = store.Create("混合清单");
    foreach (var t in new[] { ne, qq, local })
        Check(store.Change(item.Key, t, true) && !store.Change(item.Key, t, true), "identity / dedup");
    var loaded = new DevicePlaylistStore(files).Lists().Single();
    Check(loaded.Tracks.Count == 3 && loaded.Tracks[1].ExternalId == "mid" &&
        loaded.Tracks[2].ExternalId == local.ExternalId, "restart / source IDs / paths");
    Check(store.Change(item.Key, ne, false) && store.Read(item.Key).Tracks.Count == 2, "remove reference");
    var key = DevicePlaylistStore.Overlay(qqList, "abc");
    Check(store.Change(key, ne, true) && store.Read(DevicePlaylistStore.Overlay(qqList, "def")).Tracks.Count == 0, "account scope");
    Check(store.Change(DevicePlaylistStore.Overlay(source, "101"), qq, true), "QQ on NetEase");
    try { store.Change(key, qq, true); throw new Exception("same platform overlaid"); }
    catch (InvalidOperationException) { }
    try { store.Read("../elsewhere"); throw new Exception("unsafe key"); }
    catch (InvalidDataException) { }
    store.Delete(item.Key);
    Check(!store.Lists().Any() && store.Read(key).Tracks.Count == 1, "local delete scope");
    var path = Path.Combine(files, key + ".json");
    File.WriteAllText(path, "{");
    try { store.Change(key, ne, false); throw new Exception("corrupt overlay overwritten"); }
    catch (System.Text.Json.JsonException) { }
    Check(File.ReadAllText(path) == "{", "damaged data preserved");
}
finally { if (Directory.Exists(files)) Directory.Delete(files, recursive: true); }

foreach (string mode in new[] { "move", "duplicate", "stale", "relogin", "partial", "no-ack", "timeout", "changed", "delete-fail", "read-only", "cross", "synthetic", "local", "add", "remove" })
{
    bool loggedIn = true;
    Dictionary<long, List<TrackItem>> data = new() { [source.Id] = [ne], [target.Id] = mode == "duplicate" ? [ne] : [] };
    List<string> writes = [];
    int reads = 0;
    var editor = new PlaylistSongEditor(() => loggedIn,
        () => Task.FromResult(new List<PlaylistItem>(mode == "stale" ? [source] : [source, target, qqList])),
        p =>
        {
            reads++;
            if (mode == "partial" && reads == 3) throw new InvalidDataException();
            if (mode == "changed" && reads == 4) data[target.Id].Clear();
            return Task.FromResult(data[p.Id].ToList());
        },
        (p, song, add) =>
        {
            writes.Add(add ? "+" : "-");
            if (mode == "timeout") throw new TimeoutException();
            if (mode == "relogin") loggedIn = false;
            if (add) data[p.Id].Add(song);
            else if (mode == "delete-fail") throw new IOException();
            else data[p.Id].Remove(song);
            return Task.FromResult(mode != "no-ack");
        },
        (_, _) => { });
    var track = mode switch
    {
        "cross" => qq, "local" => local,
        "synthetic" => new TrackItem { Source = MusicSource.QQ, Id = -11, IsSyntheticQqId = true },
        _ => ne
    };
    var from = mode switch
    {
        "add" or "synthetic" => null, "read-only" => new PlaylistItem { Id = 101 }, _ => source
    };
    await editor.EditAsync(track, from, mode switch { "remove" => null, "synthetic" => qqList, _ => target });
    string expected = mode switch
    {
        "move" or "delete-fail" => "+-", "remove" => "-",
        "relogin" or "partial" or "no-ack" or "timeout" or "changed" or "add" => "+", _ => ""
    };
    Check(string.Concat(writes) == expected, mode + " write order");
    Check((data[source.Id].Count == 0) == (mode is "move" or "remove"), mode + " source retention");
}
Check(!PlaylistSongEditor.CanEdit(new() { Id = 1, IsMine = true, IsLikedPlaylist = true }) &&
    !PlaylistSongEditor.CanEdit(new() { Id = -1, Source = MusicSource.QQ, IsMine = true, ExternalKind = 201, ExternalId = "1" }),
    "both liked lists are read-only");

static async Task Reject(Func<Task<List<TrackItem>>> read)
{
    try { await read(); throw new Exception("incomplete data accepted"); }
    catch (InvalidDataException) { }
}

// Only in-memory handlers are used. Session file loading and saving are disabled.
var neMock = new Stub();
using var neClient = new NeteaseApiClient(neMock);
neClient.CurrentUser.UserId = 77;
neMock.Json = """{"code":200,"playlist":{"id":101,"userId":77,"trackCount":1,"trackIds":[{"id":11}],"tracks":[{"id":11,"name":"test"}]}}""";
Check((await neClient.GetPlaylistTracksAsync(101, requireComplete: true)).Single().Id == 11, "NetEase read");
await Reject(() => neClient.GetPlaylistTracksAsync(102, requireComplete: true));
neMock.Json = """{"code":200,"playlist":{"id":101,"userId":77,"trackCount":1,"trackIds":[],"tracks":[]}}""";
await Reject(() => neClient.GetPlaylistTracksAsync(101, requireComplete: true));
Check((await neClient.GetPlaylistTracksAsync(101)).Count == 0, "browsing still tolerant");

var qqMock = new Stub();
const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
using var qqClient = (QQMusicApiClient)typeof(QQMusicApiClient).GetConstructor(flags, null, [typeof(HttpMessageHandler)], null)!.Invoke([qqMock]);
var cookies = (CookieContainer)typeof(QQMusicApiClient).GetField("_cookies", flags)!.GetValue(qqClient)!;
cookies.Add(new Uri("https://u.y.qq.com"), new Cookie("qm_keyst", "test"));
qqMock.Json = """{"req_1":{"code":0,"data":{"total_song_num":1,"songlist":[{"id":11,"mid":"mid","name":"test"}]}}}""";
Check((await qqClient.GetPlaylistSongsAsync("11", 8, requireComplete: true)).Single().Id == -11, "QQ read");
qqMock.Json = """{"req_1":{"code":0,"data":{"total_song_num":2,"songlist":[{"id":11,"mid":"mid","name":"test"}]}}}""";
await Reject(() => qqClient.GetPlaylistSongsAsync("11", 8, requireComplete: true));
qqMock.Json = """{"req_1":{"code":0,"data":{"total_song_num":1,"songlist":[{"mid":"no-id"}]}}}""";
await Reject(() => qqClient.GetPlaylistSongsAsync("11", 8, requireComplete: true));
// Exercise the real write request builders against the same offline stubs.
static Task<T> Call<T>(object api, string method, params object[] args) =>
    (Task<T>)api.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(api, args)!;
JsonElement payload = default;
typeof(NeteaseApiClient).GetProperty("RequestPayloadObserver", flags)!.SetValue(neClient,
    new Action<string, JsonElement>((_, data) => payload = data));
neMock.Json = """{"code":200,"playlist":{"id":123}}""";
Check(await Call<long>(neClient, "CreatePlaylistAsync", "new", CancellationToken.None) == 123 &&
    payload.GetProperty("privacy").GetInt32() == 10 && neMock.NoReplay, "private playlist creation");
neMock.Json = """{"code":200}""";
var removed = await Call<(bool Ok, bool AlreadyExists)>(neClient, "ChangePlaylistSongAsync", 101L, 11L, false, CancellationToken.None);
Check(removed.Ok && payload.GetProperty("op").GetString() == "del" &&
    payload.GetProperty("pid").GetInt64() == 101 && neMock.NoReplay, "NetEase scoped removal");
qqMock.Json = """{"req_1":{"code":0,"data":{"retCode":0,"result":{"dirId":8}}}}""";
Check(await Call<int>(qqClient, "CreatePlaylistAsync", "new", CancellationToken.None) == 8 &&
    qqMock.NoReplay, "QQ create");
Check(await Call<bool>(qqClient, "ChangePlaylistSongAsync", qqList, qq, true, CancellationToken.None) &&
    qqMock.NoReplay, "QQ add");
using var sent = JsonDocument.Parse(qqMock.Body);
var req = sent.RootElement.GetProperty("req_1");
var param = req.GetProperty("param");
Check(req.GetProperty("method").GetString() == "AddSonglist" &&
    param.GetProperty("dirId").GetInt32() == 8 && param.GetProperty("tid").GetInt64() == 11 &&
    param.GetProperty("v_songInfo")[0].GetProperty("songId").GetInt64() == 11, "QQ write IDs");

var primary = new Stub { Fail = true };
var direct = new Stub { Json = """{"code":200}""" };
var handlerType = typeof(NeteaseApiClient).Assembly.GetType("CloudLitePlayer.Services.ProxyFallbackHttpHandler")!;
var fallback = (HttpMessageHandler)Activator.CreateInstance(handlerType, primary, direct)!;
using var client = new NeteaseApiClient(fallback);
client.CurrentUser.UserId = 77;
Check(!(await client.AddTrackToPlaylistAsync(101, 11)).Ok && primary.Calls == 1 && direct.Calls == 0,
    "proxy write must not replay");
await client.GetPlaylistTracksAsync(101);
Check(primary.Calls == 2 && direct.Calls == 1, "existing read fallback");
Console.WriteLine("PASS: device/cross-platform persistence, 15 edit flows, QQ/NetEase mocked reads and writes, no write replay");

sealed class Stub : HttpMessageHandler
{
    public string Json { get; set; } = "";
    public bool Fail { get; init; }
    public bool NoReplay { get; private set; }
    public string Body { get; private set; } = "";
    public int Calls { get; private set; }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        if (Fail) throw new HttpRequestException("simulated transport failure");
        NoReplay = request.Options.TryGetValue(new HttpRequestOptionsKey<bool>("PureTune.NoReplay"), out var value) && value;
        Body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(Json, Encoding.UTF8, "application/json") };
    }
}
