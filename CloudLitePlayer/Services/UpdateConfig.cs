using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudLitePlayer.Services;

// MSBuild writes the same properties into the player, its native launcher and Setup.
public static class BuildInfo
{
    private static readonly Assembly App = typeof(BuildInfo).Assembly;
    private static readonly Dictionary<string, string?> Metadata = App.GetCustomAttributes<AssemblyMetadataAttribute>()
        .ToDictionary(m => m.Key, m => m.Value);
    internal static string Get(string key) => Metadata[key]!;
    public static string Version => App.GetName().Version!.ToString(3);
    internal static string ReleaseChannel => Metadata.GetValueOrDefault("ReleaseChannel") == UpdateConfig.Beta
        ? UpdateConfig.Beta : UpdateConfig.Stable;
    // The update protocol, tag URLs and Windows metadata require major.minor.patch.
    // Suppress only a zero patch in the UI, keeping all comparisons on the full value.
    internal static string ShortVersion(string value) =>
        value.EndsWith(".0", StringComparison.Ordinal) && value.Count(c => c == '.') == 2
            ? value[..^2] : value;
    public const string ReferenceEdition = "1.4.2 · U3";
    public static string DisplayVersion => ReferenceEdition + (ReleaseChannel == UpdateConfig.Beta ? " Beta" : "");
    public static string Product => App.GetCustomAttribute<AssemblyProductAttribute>()!.Product;
    public static bool Ultra => Get("Edition") == "ultra";
    public static string Badge => Ultra ? Get("UltraBadge") : "";
    public static string UltraLabel => Ultra ? Get("UltraLabel") : "";
    public static string SidebarLabel => string.Join("\u2009", UltraLabel.ToCharArray());
    public static bool Header => Get("UltraBadgePlacement") == "Header";
    public static string Build => $"{DisplayVersion}  ·  {Get("BuildUTC")}  ·  {Get("BuildCommit")}";
    public static string Developer => !Ultra ? "" : string.Join("\n",
        App.GetCustomAttribute<AssemblyCompanyAttribute>()!.Company +
            (Metadata.GetValueOrDefault("UltraEmail") is { Length: > 0 } email ? "  ·  " + email : ""),
        UpdateConfig.Homepage,
        App.GetCustomAttribute<AssemblyCopyrightAttribute>()!.Copyright + "  ·  " + Get("LicenseName"));
}

public static class UpdateConfig
{
    public const string Stable = "stable", Beta = "beta";
    public static IReadOnlyList<string> Channels { get; } = Array.AsReadOnly(new[] { Stable, Beta });
    public static string Repo => BuildInfo.Get("UpdateRepository");
    public static string Homepage => "https://github.com/" + Repo;
    internal static string Releases => Homepage + "/releases";
    internal static string Api => "https://api.github.com/repos/" + Repo + "/releases";
    internal static string Manifest(string channel) =>
        $"https://raw.githubusercontent.com/{Repo}/{BuildInfo.Get("UpdateBranch")}/update{(channel == Beta ? "-beta" : "")}.json";
    internal static string ManifestUrl(string channel, bool signature, bool api)
    {
        var suffix = signature ? ".sig" : "";
        if (!api) return Manifest(channel) + suffix + "?v=" + BuildInfo.Version;
        string file = channel == Beta ? "update-beta.json" : "update.json";
        return $"https://api.github.com/repos/{Repo}/contents/{file}{suffix}?ref={Uri.EscapeDataString(BuildInfo.Get("UpdateBranch"))}";
    }
    internal static readonly TimeSpan Delay = TimeSpan.FromSeconds(3);
    internal const string PublicKey = "MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAo6ODG6tLDYQGVWxmAUthk0qAepB/1aj/oQxMmRjSeKu9d1OyYOder3JW/xVHkAbsqYtVxDndSWIh79LGvj4iy4oaRL5kCrDSTWlBojRU2C7pBgWR8ALn8HOFXO6wDpsJ3pGs/sHDBRYArQslF6HQSYa20kJjMOvem64+KpF8cHLZNFY4zUnBwxAJbJZuCghBLrv+ICrJBnXAxByn/GV7pIivadblW0bah9PB2VlBD5XTma4hLcekxkbzLdAR2UIhA+U5ITbKA92sTDEeVVCmJec3HWzGh++XVDVjQSRTLBhdOQFhUw1+6xR9Lcj6HHoxp6N3ApH4zSKTs5hV9Ii8RDdDfZHmpMJ080SYgypdQdO0ePzp3ZcBTv3MlMlVkNgIukN+QxqKdEa4NnYw2m+/aVaV7ObVykwYbjF1jrira71HWbjMVMwyguouWMsgGZ4u0yCv+3dPW6LS2j+JsWlVHpTWtsPN4gYSZ8KJfmjZGkBPkqEdsRSTAH0aPSMb4muBAgMBAAE=";
    internal static string DirectoryPath => Path.Combine(AppPaths.DataDirectory, "Updates");
    internal static string LogPath => Path.Combine(AppPaths.DataDirectory, "Logs", "update.log");
    internal static string SkipFile(string channel) => Path.Combine(DirectoryPath, channel == Beta ? "skip-beta" : "skip-stable");
    internal static bool Skipped(UpdateOffer offer)
    {
        try { return !offer.Item.Force && File.ReadAllText(SkipFile(offer.Item.Channel)) == offer.Item.Version; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
    internal static void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTimeOffset.Now:O} {line.ReplaceLineEndings(" ")}\r\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    internal static bool Automatic(AppSettings s, string[] args, DateTimeOffset now) =>
        s.AutoCheckUpdates && !args.Any(a => a.Equals("/NOLAUNCH", StringComparison.OrdinalIgnoreCase)) &&
        (s.LastCheckedChannel != s.UpdateChannel || s.LastUpdateCheck is not { } last || last > now || now - last >= TimeSpan.FromHours(24));
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
        MaxDepth = 4
    };
}
