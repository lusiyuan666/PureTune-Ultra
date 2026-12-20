using System.IO;
using System.Security.Cryptography;
using System.Windows.Markup;
using System.Windows.Media;

namespace CloudLitePlayer.Services;

// Keys never contain an absolute file path. A portable copy can use its own Data/Fonts.
internal sealed record PlayerFont(string Id, string Name, string Origin)
{
    public string Caption => Origin.Length == 0 ? Name : $"{Name} · {Origin}";
}

internal static class PlayerFonts
{
    internal static bool IsLowDpi(System.Windows.DpiScale dpi) => dpi.DpiScaleY < 1.5;

    internal const string SourceHan = "builtin:source-han";
    internal const string Follow = "ui";
    private const string SystemPrefix = "system:";
    private const string FilePrefix = "font:";
    private const string Fallback = ", Microsoft YaHei UI, Segoe UI, Microsoft YaHei, SimSun";
    private const long MaxBytes = 64L * 1024 * 1024;
    private static string Root => Path.Combine(AppPaths.DataDirectory, "Fonts");
    private static readonly Uri Pack = new("pack://application:,,,/");
    private static readonly PlayerFont Bundled = new(SourceHan, "思源黑体", "内置");
    private static readonly Lazy<PlayerFont[]> SystemFaces = new(ReadSystemFonts);

    internal static FontFamily BuiltIn { get; } = new(Pack, "./Assets/Fonts/#Source Han Sans CN" + Fallback);

    // Avoid interpreting a font name from a settings file as a WPF URI or a fallback list.
    private static bool Safe(string name) => name.Length is > 0 and <= 150 &&
        name.IndexOfAny(['#', ',', '/', '\\', ':', '|', '%', '\0']) < 0 && !name.Any(char.IsControl);

    private static string FamilyName(FontFamily font, string lang)
        => font.FamilyNames.TryGetValue(XmlLanguage.GetLanguage(lang), out var name) ? name : "";

    private static string Label(FontFamily family, string fallback)
    {
        var localized = FamilyName(family, "zh-cn");
        return string.IsNullOrWhiteSpace(localized) ? fallback : localized;
    }

    private static PlayerFont[] ReadSystemFonts()
    {
        var faces = new List<PlayerFont>();
        foreach (var family in Fonts.SystemFontFamilies)
        {
            var name = family.Source;
            if (string.IsNullOrWhiteSpace(name) || !Safe(name) || name.StartsWith('@')) continue;
            faces.Add(new(SystemPrefix + name, Label(family, name), "系统"));
        }
        return faces.DistinctBy(x => x.Id, StringComparer.OrdinalIgnoreCase).OrderBy(x => x.Name).ToArray();
    }

    private static bool ExtensionAllowed(string ext) => ext is ".ttf" or ".otf" or ".ttc";
    private static bool ValidHash(string hash) => hash.Length == 64 && hash.All(char.IsAsciiHexDigit);
    private static Uri Folder(string hash) => new(Path.Combine(Root, hash) + Path.DirectorySeparatorChar, UriKind.Absolute);

    private static List<PlayerFont> ReadFolder(string hash)
    {
        var result = new List<PlayerFont>();
        if (!ValidHash(hash)) return result;
        var folder = Folder(hash);
        var dir = new DirectoryInfo(folder.LocalPath);
        if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return result;
        foreach (var family in Fonts.GetFontFamilies(folder))
        {
            string name = FamilyName(family, "en-us");
            if (name.Length == 0) name = family.FamilyNames.Values.FirstOrDefault() ?? "";
            if (!Safe(name)) continue;
            if (!family.GetTypefaces().Any(t => t.TryGetGlyphTypeface(out var face) && !face.Symbol)) continue;
            result.Add(new(FilePrefix + hash + "|" + name, Label(family, name), "已导入"));
        }
        return result;
    }

    // Called on a worker only when opening a selector, never on startup or a playback tick.
    internal static PlayerFont[] List()
    {
        var fonts = new List<PlayerFont> { Bundled };
        if (Directory.Exists(Root))
        {
            foreach (var dir in Directory.EnumerateDirectories(Root))
            {
                try { fonts.AddRange(ReadFolder(Path.GetFileName(dir))); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { /* One damaged font must not hide other choices. */ }
            }
        }
        fonts.AddRange(SystemFaces.Value);
        return fonts.ToArray();
    }

    internal static PlayerFont[] Import(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (!ExtensionAllowed(ext)) throw new InvalidDataException("请选择 TTF、OTF 或 TTC 字体文件。");
        using var input = File.OpenRead(path);
        if (input.Length is < 12 or > MaxBytes) throw new InvalidDataException("字体为空或超过 64 MB。");
        Span<byte> signature = stackalloc byte[4];
        input.ReadExactly(signature);
        if (!signature.SequenceEqual("OTTO"u8) && !signature.SequenceEqual("ttcf"u8) &&
            !signature.SequenceEqual("\0\u0001\0\0"u8) && !signature.SequenceEqual("true"u8))
            throw new InvalidDataException("字体格式无效。");
        input.Position = 0;
        string hash = Convert.ToHexString(SHA256.HashData(input));
        string directory = Path.Combine(Root, hash);
        Directory.CreateDirectory(directory);
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        string dest = Path.Combine(directory, "face" + ext);
        bool added = false;
        try
        {
            if (!File.Exists(dest))
            {
                string temp = Path.Combine(directory, Path.GetRandomFileName());
                try
                {
                    input.Position = 0;
                    using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write)) input.CopyTo(output);
                    File.Move(temp, dest);
                    added = true;
                }
                finally { File.Delete(temp); }
            }
            var fonts = ReadFolder(hash);
            if (fonts.Count == 0) throw new InvalidDataException("无法读取字形，请选择常规文字字体。");
            return fonts.ToArray();
        }
        catch
        {
            if (added) File.Delete(dest);
            throw;
        }
    }

    internal static FontFamily? Resolve(string? id, out string name)
    {
        name = "";
        if (string.IsNullOrEmpty(id)) return null;
        if (id == SourceHan) { name = Bundled.Name; return BuiltIn; }
        try
        {
            FontFamily family;
            string requested;
            if (id.StartsWith(SystemPrefix, StringComparison.Ordinal))
            {
                requested = id[SystemPrefix.Length..];
                if (!Safe(requested)) return null;
                family = new FontFamily(requested);
            }
            else if (id.StartsWith(FilePrefix, StringComparison.Ordinal))
            {
                var pair = id[FilePrefix.Length..].Split('|', 2);
                if (pair.Length != 2 || !ValidHash(pair[0]) || !Safe(pair[1])) return null;
                var folder = Folder(pair[0]);
                if (!Directory.Exists(folder.LocalPath) || File.GetAttributes(folder.LocalPath).HasFlag(FileAttributes.ReparsePoint)) return null;
                requested = pair[1];
                family = new FontFamily(folder, "./#" + requested);
            }
            else return null;
            // WPF can silently substitute another face if a file was removed.
            if (!family.FamilyNames.Values.Contains(requested, StringComparer.OrdinalIgnoreCase)) return null;
            name = Label(family, requested);
            return new FontFamily(family.BaseUri, family.Source + Fallback);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }
}
