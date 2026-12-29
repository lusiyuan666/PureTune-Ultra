namespace CloudLitePlayer.Services;

// Protocol checks never write application logs or user state.
public static class DiagnosticLogger
{
    public static void Warn(string category, string message) { }
    public static void Info(string category, string message) { }
    public static void Error(string category, string message, Exception? exception = null) { }
}

internal static class AppSettingsService
{
    // The real download path prunes stale stream_* files. Never point it at the shared temp root.
    public static string ActiveAudioTempCacheDir { get; } = System.IO.Directory.CreateTempSubdirectory("puretune-checks-").FullName;
}
