using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

internal static class RecordingMatcher
{
    // A false positive changes the recording underneath the listener's lyrics.
    // Prefer a missed match to a cover, live recording, remix or shortened preview.
    internal static IEnumerable<TrackItem> Rank(TrackItem original, IEnumerable<TrackItem> candidates)
    {
        static string Normal(string value) => new(value.Normalize(System.Text.NormalizationForm.FormKC)
            .Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        static string Artist(TrackItem t) => Normal(string.IsNullOrWhiteSpace(t.PrimaryArtistName)
            ? t.Artists.Split(" / ")[0] : t.PrimaryArtistName);
        var name = Normal(original.Name);
        var artist = Artist(original);
        var album = Normal(original.Album);
        if (original.DurationMs <= 0 || name.Length == 0 || artist.Length == 0 || original.IsLocal) return [];
        return candidates.Where(t => t.Source != original.Source && !t.IsLocal && t.DurationMs > 0 &&
                Math.Abs(t.DurationMs - original.DurationMs) <= 3000 &&
                Normal(t.Name) == name && Artist(t) == artist && Normal(t.Artists) == Normal(original.Artists))
            .DistinctBy(t => t.Id)
            .OrderByDescending(t => album.Length > 0 && Normal(t.Album) == album)
            .ThenBy(t => Math.Abs(t.DurationMs - original.DurationMs)).Take(3);
    }
}
