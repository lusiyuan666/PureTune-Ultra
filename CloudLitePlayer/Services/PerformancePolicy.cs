using System.IO;

namespace CloudLitePlayer.Services;

internal enum PowerProfile { Extreme, Adaptive, Balanced, Game }

internal static class PerformancePolicy
{
    // A legacy balanced install used automatic fullscreen detection.
    internal static PowerProfile Parse(string? mode, bool auto, bool deep) => mode switch
    {
        nameof(PowerProfile.Extreme) => PowerProfile.Extreme,
        nameof(PowerProfile.Balanced) => PowerProfile.Balanced,
        nameof(PowerProfile.Game) => PowerProfile.Game,
        null or "" when !auto => PowerProfile.Extreme,
        null or "" when deep => PowerProfile.Game,
        _ => PowerProfile.Adaptive
    };

    internal static void Select(AppSettings settings, PowerProfile profile)
    {
        settings.PerformanceMode = profile.ToString();
        // Also keep rollback to a pre-profile version safe.
        settings.AutoBackgroundSaver = profile != PowerProfile.Extreme;
        settings.DeepSaver = profile == PowerProfile.Game;
    }

    internal static string[] CleanNames(IEnumerable<string>? names) =>
        (names ?? []).Where(n => !string.IsNullOrWhiteSpace(n) && n.Length is > 4 and <= 255
            && n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && n.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && n.Trim() == n)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(64).ToArray();

    internal static bool GameBudget(AppSettings s, bool sustained, bool held) =>
        s.Profile == PowerProfile.Game || (s.Profile == PowerProfile.Adaptive &&
        s.SwitchForGames && (sustained || (!s.RestoreAfterGame && held)));

    internal static bool FastForeground(AppSettings s, bool held) =>
        s.Profile == PowerProfile.Extreme ||
        (s.Profile == PowerProfile.Adaptive && !GameBudget(s, false, held));
}
