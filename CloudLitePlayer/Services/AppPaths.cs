using System.IO;

namespace CloudLitePlayer.Services;

internal static class AppPaths
{
    // The portable launcher selects a .NET host before WPF starts. Keep all app
    // state, installer shortcuts and the logon command anchored to the entry EXE.
    private static readonly string? Launcher = ResolveLauncher();
    internal static string? ExecutablePath => Launcher ?? Environment.ProcessPath;
    internal static readonly string DataDirectory = ResolveDataDirectory();

    private static string ResolveDataDirectory()
    {
        if (Launcher != null) return Path.GetFullPath(Environment.GetEnvironmentVariable("PURETUNE_DATA")!);
        string root = AppContext.BaseDirectory;
        var args = Environment.GetCommandLineArgs();
        int index = Array.FindLastIndex(args, a => a.Equals("--data-dir", StringComparison.OrdinalIgnoreCase));
        if (index > 0 && index + 1 < args.Length) return Path.GetFullPath(args[index + 1], root);
        var config = Path.Combine(root, "data.path");
        var value = File.Exists(config) ? File.ReadAllText(config).Trim() : "";
        return Path.GetFullPath(value.Length == 0 ? "Data" : value, root);
    }
    internal static readonly string AudioTempDirectory = Path.Combine(DataDirectory, "Temp");

    private static string? ResolveLauncher()
    {
        var entry = Environment.GetEnvironmentVariable("PURETUNE_LAUNCHER");
        if (string.IsNullOrWhiteSpace(entry) || !Path.IsPathFullyQualified(entry) ||
            !Path.GetExtension(entry).Equals(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(entry))
            return null;

        var host = new DirectoryInfo(AppContext.BaseDirectory);
        if (host.Name is not ("Standard" or "Compatible")) return null;
        var data = Environment.GetEnvironmentVariable("PURETUNE_DATA");
        if (string.IsNullOrEmpty(data) || !Path.IsPathFullyQualified(data)) return null;
        string expected = Path.Combine(data, "Runtime", host.Name, "PureTune.exe");
        return SameHostPath(expected, Environment.ProcessPath) ? entry : null;
    }

    // CreateProcessW uses the handle-verified extended path. PURETUNE_DATA
    // contains the plain drive path. Only fold that prefix, never UNC/devices.
    internal static bool SameHostPath(string expected, string? processPath)
    {
        if (processPath == null) return false;
        if (processPath.StartsWith(@"\\?\", StringComparison.Ordinal) &&
            processPath.Length >= 7 && char.IsAsciiLetter(processPath[4]) &&
            processPath[5] == ':' && processPath[6] == '\\')
            processPath = processPath[4..];
        return expected.Equals(processPath, StringComparison.OrdinalIgnoreCase);
    }
}
