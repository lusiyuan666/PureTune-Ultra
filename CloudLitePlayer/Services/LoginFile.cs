using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CloudLitePlayer.Services;

internal static class LoginFile
{
    private static ReadOnlySpan<byte> Magic => "PTLOGIN1\0"u8;
    private const int Limit = 65536;
    private static byte[] Scope(string path) => Encoding.UTF8.GetBytes(
        Path.GetFileName(path).Equals("qq_cookie.txt", StringComparison.OrdinalIgnoreCase)
            ? "PureTune/login/QQ/v1" : "PureTune/login/Netease/v1");

    internal static string Read(string path, out bool legacy)
    {
        legacy = false;
        var file = new FileInfo(path);
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
            LocalMusicLibraryService.HasLinkedAncestor(path) || file.Length is <= 0 or > Limit)
            return "";
        byte[] bytes;
        using (var input = File.OpenRead(path))
        {
            if (input.Length > Limit) return "";
            bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
        }
        legacy = !bytes.AsSpan().StartsWith(Magic);
        try
        {
            if (!legacy) bytes = ProtectedData.Unprotect(bytes[Magic.Length..], Scope(path), DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        }
        catch (CryptographicException) { return ""; }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static void Save(string path, string text)
    {
        if (LocalMusicLibraryService.HasLinkedAncestor(path) ||
            File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("拒绝写入链接");
        byte[] raw = Encoding.UTF8.GetBytes(text);
        byte[] data;
        try { data = ProtectedData.Protect(raw, Scope(path), DataProtectionScope.CurrentUser); }
        catch (CryptographicException ex) { throw new IOException("无法保存登录态", ex); }
        finally { CryptographicOperations.ZeroMemory(raw); }
        if (data.Length + Magic.Length > Limit) throw new IOException("登录文件太大");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        File.Delete(temp);
        bool created = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(Magic);
                stream.Write(data);
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { if (created) File.Delete(temp); }
    }

    internal static void Clear(string path)
    {
        if (LocalMusicLibraryService.HasLinkedAncestor(path)) return;
        foreach (var file in new[] { path, path + ".tmp" })
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
