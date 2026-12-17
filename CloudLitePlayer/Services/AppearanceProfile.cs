using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CloudLitePlayer.Services;

// Only appearance options are shareable. Local image paths, fonts, accounts
// and other player preferences intentionally live outside this record.
public sealed record AppearanceProfile
{
    public string Mode { get; init; } = "Light";
    public bool Graphite { get; init; }
    public string Accent { get; init; } = "#FA2D48";
    public string Background { get; init; } = "Solid";
    public int Strength { get; init; } = 60;
    public int Saturation { get; init; } = 100;
    public bool Motion { get; init; }
    public int Speed { get; init; } = 100;
    public int Transition { get; init; } = 800;
    public int ImageBlur { get; init; } = 12;
    public int ImageBrightness { get; init; } = 100;
    public string Glass { get; init; } = "Standard";
    public int Transparency { get; init; } = 65;
    public int Blur { get; init; } = 100;
    public int Rim { get; init; } = 100;
    public string Tint { get; init; } = "Neutral";
    public string LyricsMode { get; init; } = "Dark";
    public string LyricsBackdrop { get; init; } = "CinematicCover";
    public string LyricsHighlight { get; init; } = "White";
    public string CustomLyricColor { get; init; } = "#73D9FF";

    public static AppearanceProfile Preset(string? key) => key switch
    {
        "Porcelain" => new() { Accent = "#335EEA" },
        "WarmSand" or "DynamicLight" => new() { Background = "Flow" },
        "Carbon" or "Obsidian" or "Ocean" or "Velvet" => new() { Mode = "Dark", Graphite = true, Accent = "#4F75FF" },
        "PureBlack" or "MidnightTeal" or "Emerald" => new() { Mode = "Dark" },
        "Dynamic" => new() { Mode = "Dark", Background = "Flow" },
        _ => new()
    };

    public static AppearanceProfile Migrate(string? preset, string? glass, string? lyric) =>
        Preset(preset) with
        {
            Glass = glass switch { "Off" => "Off", "Strong" or "High" => "High", _ => "Standard" },
            LyricsBackdrop = lyric is "DominantBlur" or "FluidGlow" ? "DominantBlur" : "CinematicCover"
        };

    public static bool Hex(string? value) => value is { Length: 7 } && Regex.IsMatch(value, "^#[0-9a-fA-F]{6}$");
    public bool Valid() =>
        Mode is "Light" or "Dark" or "System" &&
        (Accent == "Cover" || Hex(Accent)) &&
        Background is "Solid" or "Diffuse" or "Flow" or "Artwork" or "Image" &&
        Strength is >= 0 and <= 100 && Saturation is >= 0 and <= 150 &&
        Speed is >= 25 and <= 200 && Transition is >= 300 and <= 2000 &&
        ImageBlur is >= 0 and <= 40 && ImageBrightness is >= 40 and <= 140 &&
        Glass is "Off" or "Standard" or "High" &&
        Transparency is >= 0 and <= 85 && Blur is >= 0 and <= 150 && Rim is >= 0 and <= 150 &&
        Tint is "Neutral" or "Cover" or "Accent" &&
        LyricsMode is "Light" or "Dark" or "Follow" &&
        LyricsBackdrop is "Follow" or "Classic" or "CinematicCover" or "DominantBlur" or "Solid" or "Artwork" &&
        Hex(CustomLyricColor) &&
        (LyricsHighlight is "White" or "Black" or "Auto" or "Accent" or "Cover" || Hex(LyricsHighlight));

    // Pin previously linked choices once, preserving the user's current look.
    public AppearanceProfile Independent(bool systemLight)
    {
        bool light = LyricsMode == "Light" || (LyricsMode == "Follow" &&
            (Mode == "Light" || (Mode == "System" && systemLight)));
        var ink = LyricsHighlight switch
        {
            "Auto" => light ? "Black" : "White",
            "Accent" => Accent,
            _ => LyricsHighlight
        };
        return this with
        {
            LyricsMode = light ? "Light" : "Dark",
            LyricsHighlight = ink,
            CustomLyricColor = Hex(ink) ? ink : CustomLyricColor,
            LyricsBackdrop = LyricsBackdrop != "Follow" ? LyricsBackdrop : Background switch
            {
                "Solid" => "Solid", "Flow" or "Diffuse" => "DominantBlur", _ => "CinematicCover"
            }
        };
    }
}

public sealed record SavedAppearance(string Name, AppearanceProfile Profile)
{
    public bool Valid() => Name is { Length: > 0 and <= 30 } && Name.Trim() == Name &&
        !Name.Any(char.IsControl) && Profile?.Valid() == true;
}

internal static class AppearanceFile
{
    private sealed record FileData(int Format, SavedAppearance Theme);
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 5, WriteIndented = true
    };

    public static byte[] Encode(SavedAppearance theme)
    {
        if (!theme.Valid()) throw new InvalidDataException("外观名称或参数无效。");
        return JsonSerializer.SerializeToUtf8Bytes(new FileData(1, theme), Options);
    }

    public static SavedAppearance Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is 0 or > 16384) throw new InvalidDataException("外观文件大小异常。");
        var doc = JsonSerializer.Deserialize<FileData>(bytes, Options);
        if (doc is not { Format: 1, Theme: not null } || !doc.Theme.Valid())
            throw new InvalidDataException("外观文件版本或参数无效。");
        return doc.Theme;
    }

    public static async Task<SavedAppearance> ReadAsync(string path)
    {
        await using var input = File.OpenRead(path);
        if (input.Length is 0 or > 16384) throw new InvalidDataException("请选择不超过 16 KB 的外观 JSON。");
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes);
        return Decode(bytes);
    }
}
