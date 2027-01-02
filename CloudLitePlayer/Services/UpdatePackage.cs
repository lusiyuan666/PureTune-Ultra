using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CloudLitePlayer.Services;

internal readonly record struct Transfer(long Received, long Length, double BytesPerSecond);

internal static class UpdatePackage
{
    private static bool TrustedRedirect(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0 &&
        url.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com";

    private static async Task<HttpResponseMessage> Open(HttpClient client, Uri uri, long start, CancellationToken token)
    {
        for (int i = 0; i < 5; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (start != 0) request.Headers.Range = new RangeHeaderValue(start, null);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is < 300 or >= 400) return response;
            using (response)
            {
                if (response.Headers.Location is not { IsAbsoluteUri: true } target || !TrustedRedirect(target))
                    throw new UpdateError("安装包下载地址跳转到非授权站点，已阻止。");
                uri = target;
            }
        }
        throw new UpdateError("下载跳转次数过多。");
    }

    internal static void Discard(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) { UpdateConfig.Log("清理临时文件失败 " + ex.GetType().Name); }
    }

    internal static async Task Download(HttpClient client, UpdateItem item, string path, IProgress<Transfer> progress, CancellationToken token)
    {
        UpdateFeed.CheckFields(item, item.Channel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            await using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 131072, true);
            long start = file.Length;
            if (start == item.Size) return;
            if (start > item.Size) { file.SetLength(0); start = 0; }
            using var response = await Open(client, new Uri(item.InstallerUrl), start, limit.Token);
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                var range = response.Content.Headers.ContentRange;
                if (range?.Unit != "bytes" || range.From != start || range.To != item.Size - 1 || range.Length != item.Size)
                    throw new InvalidDataException("断点范围与安装包不一致，已清除缓存。");
            }
            else if (response.StatusCode == HttpStatusCode.OK) { file.SetLength(0); start = 0; }
            else
            {
                response.EnsureSuccessStatusCode();
                throw new InvalidDataException("服务器没有返回完整安装包。");
            }
            if (response.Content.Headers.ContentLength is long length && length != item.Size - start)
                throw new InvalidDataException("安装包长度与清单不符。");
            file.Position = start;
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            var buffer = new byte[131072];
            var clock = Stopwatch.StartNew();
            long last = -150;
            while (true)
            {
                limit.CancelAfter(TimeSpan.FromSeconds(30));
                int count = await stream.ReadAsync(buffer, limit.Token);
                if (count == 0) break;
                if (file.Position + count > item.Size) throw new InvalidDataException("下载超出声明的安装包大小。");
                await file.WriteAsync(buffer.AsMemory(0, count), limit.Token);
                if (clock.ElapsedMilliseconds - last >= 120 || file.Position == item.Size)
                {
                    last = clock.ElapsedMilliseconds;
                    progress.Report(new(file.Position, item.Size, (file.Position - start) / Math.Max(.01, clock.Elapsed.TotalSeconds)));
                }
            }
            if (file.Position != item.Size) throw new HttpRequestException("下载中断。");
            await file.FlushAsync(token);
        }
        catch (InvalidDataException) { Discard(path); throw; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { Discard(path); throw; }
        // Only transport interruptions keep a non-executable .part for a Range retry.
        catch (Exception ex) when (ex is not HttpRequestException and not OperationCanceledException)
        { Discard(path); throw; }
    }

    internal static async Task CheckHash(FileStream stream, UpdateItem item, CancellationToken token)
    {
        if (stream.Length != item.Size ||
            !CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(stream, token), Convert.FromHexString(item.Sha256)))
            throw new InvalidDataException("安装包 SHA-256 不匹配，已拒绝安装。");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustFile { public uint Size; public IntPtr Path, Handle, Subject; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public IntPtr Policy, Client;
        public uint UI, Revocation, Choice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr State, Url;
        public uint Flags, UIContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref TrustData data);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCert { public uint Size; public IntPtr Context; }
    [StructLayout(LayoutKind.Sequential)]
    private struct CertContext { public uint Encoding; public IntPtr Encoded; public int Length; }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint index, bool counterSigner, uint counterIndex);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint index);

    private static string VerifiedSigner(IntPtr state)
    {
        var provider = WTHelperProvDataFromStateData(state);
        var signer = provider == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
        var leaf = signer == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvCertFromChain(signer, 0);
        if (leaf == IntPtr.Zero) throw new UpdateError("无法读取已验证的签名证书。");
        var context = Marshal.PtrToStructure<ProviderCert>(leaf).Context;
        if (context == IntPtr.Zero) throw new UpdateError("找不到签名证书。");
        var cert = Marshal.PtrToStructure<CertContext>(context);
        if (cert.Length is < 1 or > 1048576 || cert.Encoded == IntPtr.Zero) throw new UpdateError("签名证书异常。");
        var raw = new byte[cert.Length];
        Marshal.Copy(cert.Encoded, raw, 0, raw.Length);
        return Convert.ToHexString(SHA256.HashData(raw));
    }

    // The detached signature covers the EXE itself. Its URL is derived from
    // the authenticated release URL, with the same HTTPS/redirect policy.
    internal static async Task VerifyDetachedAsync(HttpClient client, UpdateItem item, RSA key, CancellationToken token)
    {
        UpdateFeed.CheckFields(item, item.Channel);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await Open(client, new Uri(item.InstallerUrl + ".sig"), 0, limit.Token);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new UpdateError($"无法获取安装包签名（HTTP {(int)response.StatusCode}），请稍后重试。");
        int length = key.KeySize / 8;
        if (response.Content.Headers.ContentLength is long size && size != length)
            throw new UpdateError("安装包签名长度异常。");
        var signature = new byte[length + 1];
        await using var input = await response.Content.ReadAsStreamAsync(limit.Token);
        int read = await input.ReadAtLeastAsync(signature, signature.Length, false, limit.Token);
        if (read != length || !key.VerifyHash(Convert.FromHexString(item.Sha256), signature.AsSpan(0, length),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new UpdateError("安装包的 PureTune 发布签名无效，已停止更新。");
    }

    internal static async Task VerifyReleaseAsync(FileStream file, UpdateOffer offer, CancellationToken token)
    {
        // Only a verified manifest can authorize the package. Never switch
        // signers after a failure, even if the Windows signature is missing.
        var verified = UpdateFeed.Verify(offer.Source, offer.Item.Channel);
        if (verified.Item != offer.Item || verified.Signer != offer.Signer || offer.Signer == UpdateFeed.VersionOnly)
            throw new UpdateError("此清单未授权安装该版本。");
        await CheckHash(file, verified.Item, token);
        if (verified.Signer == UpdateFeed.ProjectSigner)
        {
            using var key = RSA.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(UpdateConfig.PublicKey), out _);
            await VerifyDetachedAsync(UpdateFeed.Client, verified.Item, key, token);
        }
        else
        {
            await Task.Run(() => CheckPublisher(file, verified.Signer), token);
        }
    }

    internal static string FinalPath(FileStream file)
    {
        var buffer = new char[32768];
        uint n = GetFinalPathNameByHandleW(file.SafeFileHandle, buffer, (uint)buffer.Length, 0);
        if (n == 0 || n >= buffer.Length) throw new UpdateError("无法核对安装包路径。");
        var actual = new string(buffer, 0, (int)n);
        if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual[4..];
        if (!string.Equals(actual, Path.GetFullPath(file.Name), StringComparison.OrdinalIgnoreCase))
            throw new UpdateError("安装包实际位置与下载位置不符。");
        for (string? part = actual; part != null; part = Path.GetDirectoryName(part))
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new UpdateError("更新路径不能包含链接或挂载点。");
        return actual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle file,
        [Out] char[] path, uint length, uint flags);

    internal static void CheckPublisher(string path, string expected)
    {
        using var locked = File.OpenRead(path);
        CheckPublisher(locked, expected);
    }

    private static void CheckPublisher(FileStream locked, string expected)
    {
        var file = FinalPath(locked);
        var handle = locked.SafeFileHandle;
        bool retained = false;
        try
        {
            handle.DangerousAddRef(ref retained);
            CheckPublisher(file, handle.DangerousGetHandle(), expected);
        }
        finally { if (retained) handle.DangerousRelease(); }
    }

    private static void CheckPublisher(string file, IntPtr handle, string expected)
    {
        // VERIFY_V2 checks the PE signature and Windows trust chain. Keep FileShare.Read
        // on the same package from hashing through CreateProcess to prevent replacement.
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        var entry = new TrustFile { Handle = handle, Size = (uint)Marshal.SizeOf<TrustFile>(), Path = Marshal.StringToCoTaskMemUni(file) };
        var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), UI = 2, Revocation = 1,
            Choice = 1, File = Marshal.AllocHGlobal((int)entry.Size), StateAction = 1, Flags = 0x80 | 0x2000 };
        try
        {
            Marshal.StructureToPtr(entry, data.File, false);
            int result = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            if (result == unchecked((int)0x800B0100)) throw new UpdateError("安装包没有 Authenticode 数字签名，已拒绝安装。");
            if (result != 0) throw new UpdateError($"Windows 签名验证失败（0x{result:X8}），已拒绝安装。");
            if (!string.Equals(VerifiedSigner(data.State), expected, StringComparison.OrdinalIgnoreCase))
                throw new UpdateError("安装包签名与开发者证书不符，已拒绝安装。");
        }
        finally
        {
            data.StateAction = 2;
            WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            Marshal.FreeHGlobal(data.File);
            Marshal.FreeCoTaskMem(entry.Path);
        }
    }
}
