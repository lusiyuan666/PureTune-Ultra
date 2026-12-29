using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

static void Check(bool value, string message)
{
    if (!value) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}

var song = new TrackItem { Source = MusicSource.Local, Id = 23, Name = "Test", Artists = "Alpha", DurationMs = 30000 };
var keys = new[] { song, new TrackItem { Id = 23 }, new TrackItem { Id = 23, CloudSongId = 23 },
    new TrackItem { Id = 23, Source = MusicSource.QQ, ExternalId = "mid" } };
Check(keys.Select(LyricTools.Key).Distinct().Count() == 4 && LyricTools.Key(new()) == null, "isolated keys");
var settings = new AppSettings();
settings.SongLyricOffsetSteps["song"] = -2;
settings.LyricMatches["song"] = new(MusicSource.QQ, 23, "mid", "Title", "Artist");
var copy = settings.Snapshot();
settings.SongLyricOffsetSteps.Clear();
settings.LyricMatches.Clear();
Check(copy.SongLyricOffsetSteps["song"] == -2 && copy.LyricMatches["song"].ExternalId == "mid", "save snapshot");

static TimeSpan Ms(int n) => TimeSpan.FromMilliseconds(n);
List<LyricLine> original = [new() { Time = Ms(1000), Text = "A", HasTimedWords = true,
    Words = [new() { Start = Ms(1010), Duration = Ms(100), Text = "A" }], Translation = "B", Romaji = "C" }];
var shifted = LyricTools.Shift(original, 3, -5).Single();
Check(shifted.Time == Ms(800) && shifted.Words[0].Start == Ms(810) && shifted.Words[0].Duration == Ms(100) &&
    shifted.HasTimedWords && shifted.Translation == "B" && shifted.Romaji == "C", "combined 100ms offset");
Check(LyricTools.Shift(original, 2, -2).Single().Time == Ms(1000) && original[0].Words[0].Start == Ms(1010),
    "no accumulated drift");
Check(LyricTools.Shift(original, int.MaxValue, int.MinValue).Single().Time == Ms(1000), "out-of-range settings");

int queries = 0;
Task<List<TrackItem>> Search(string query, int limit, CancellationToken ct)
{
    ++queries;
    Check(query == "Test Alpha", "send metadata only");
    return Task.FromResult<List<TrackItem>>([
        new() { Id = 9, Name = "Test (Live)", Artists = "Alpha", DurationMs = 30000 },
        new() { Id = 10, Name = "Test", Artists = "Alpha", DurationMs = 42000 },
        new() { Id = 11, Name = "Test", Artists = "Alpha", DurationMs = 30100 }]);
}

Task<List<LyricLine>> Fetch(long id, CancellationToken ct)
{
    Check(id == 11, "reject incorrect versions and durations");
    return Task.FromResult(original);
}

await LyricTools.LocalAsync(song, [], false, Fetch, Search, default);
await LyricTools.LocalAsync(song, original, true, Fetch, Search, default);
Check(queries == 0, "offline by default, prefer sidecar");
var result = await LyricTools.LocalAsync(song, [], true, Fetch, Search, default);
Check(queries == 1 && result == original, "opt-in matching");

namespace CloudLitePlayer.Services
{
    internal static class AudioEqualizerDsp { internal const int BandCount = 10; }
    internal static class DiagnosticLogger
    {
        internal static void Warn(string component, string message) => throw new InvalidOperationException(message);
    }
}
