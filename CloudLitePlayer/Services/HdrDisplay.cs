using System.Runtime.InteropServices;
using Vortice.DXGI;

namespace CloudLitePlayer.Services;

// Both luminances are in nits. Read on display/window changes, not per frame:
// a fresh DXGI factory is needed when Windows switches HDR mode.
internal readonly record struct HdrDisplay(bool Enabled, double PaperWhite, double Peak, string Status)
{
    private const uint ActivePaths = 2, GetSourceName = 1, GetSdrWhiteLevel = 11;
    private static HdrDisplay Off(string reason) => new(false, 80, 80, reason);

    internal double FullFrame { get; init; }
    internal bool Estimated { get; init; }
    internal double Headroom => Enabled && PaperWhite > 0 ? Math.Max(1, Peak / PaperWhite) : 1;
    internal bool HasRoom => Enabled && PaperWhite > 0 && Peak - PaperWhite >= 20;

    // Called only for confirmed PQ/BT.2020 output. Some drivers return a zero
    // EDID peak even though Windows provides a valid SDR white for this path.
    internal static HdrDisplay FromPq(double white, double maximum, double fullFrame)
    {
        if (!(white is > 0 and <= 10000)) return Off("无法确认当前屏幕的 SDR 白点");
        bool estimated = maximum == 0;
        if (estimated) maximum = Math.Min(2 * white, 1000);
        if (!(maximum is > 0 and <= 10000)) return Off("无法确认显示器峰值亮度");
        if (maximum <= white) return Off("当前屏幕没有额外的高光亮度空间");
        var limit = estimated ? $"峰值未上报，自动档按 {maximum:0} 尼特估算" : $"报告峰值 {maximum:0} 尼特";
        return new(true, white, maximum, $"HDR 已开启 · SDR 白点 {white:0} 尼特 · {limit}")
        {
            FullFrame = fullFrame > white && fullFrame <= maximum ? fullFrame : 0,
            Estimated = estimated
        };
    }

    public static HdrDisplay Read(IntPtr hwnd)
    {
        try
        {
            var monitor = FindMonitor(hwnd);
            if (monitor == IntPtr.Zero) return Off("未找到窗口所在的显示器");

            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; ++i)
            using (adapter)
            {
                for (uint j = 0; adapter.EnumOutputs(j, out var output).Success; ++j)
                using (output)
                {
                    if (output.Description.Monitor != monitor) continue;
                    using var hdr = output.QueryInterface<IDXGIOutput6>();
                    var desc = hdr.Description1;
                    if (!desc.AttachedToDesktop || desc.Monitor != monitor ||
                        desc.ColorSpace != ColorSpaceType.RgbFullG2084NoneP2020)
                        return Off("当前屏幕未开启 Windows HDR");

                    if (ReadPaperWhite(desc.DeviceName) is not double white)
                        return Off("无法确认当前屏幕的 SDR 白点");
                    if (!factory.IsCurrent || monitor != FindMonitor(hwnd))
                        return Off("显示器配置正在变化");

                    return FromPq(white, desc.MaxLuminance, desc.MaxFullFrameLuminance);
                }
            }
        }
        catch (Exception)
        {
            // DXGI interop can fail during remote sessions or display driver restarts.
            return Off("暂时无法读取显示器 HDR 状态");
        }
        return Off("未找到对应的显示输出");
    }

    // The primary monitor contains (0,0). For a real HWND select the largest
    // intersection; never silently substitute the primary output for a stale HWND.
    private static IntPtr FindMonitor(IntPtr hwnd) => hwnd == IntPtr.Zero
        ? MonitorFromPoint(default, 1) : MonitorFromWindow(hwnd, 0);

    private static double? ReadPaperWhite(string deviceName)
    {
        if (string.IsNullOrEmpty(deviceName)) return null;
        for (int attempt = 0; attempt < 3; ++attempt)
        {
            if (GetDisplayConfigBufferSizes(ActivePaths, out uint count, out uint modes) != 0 ||
                count is 0 or > 256 || modes is 0 or > 1024) return null;
            var paths = new PathInfo[count];
            int error = QueryDisplayConfig(ActivePaths, ref count, paths, ref modes, new ModeInfo[modes], IntPtr.Zero);
            if (error == 122) continue; // ERROR_INSUFFICIENT_BUFFER during a topology change
            if (error != 0) return null;

            // Match the GDI source to DXGI, then query the *target* adapter and id.
            // Cloned targets share a GDI source but can have different HDR capabilities.
            PathInfo? selected = null;
            for (int i = 0; i < count; ++i)
            {
                var p = paths[i];
                var name = new SourceName
                {
                    Header = new(GetSourceName, Marshal.SizeOf<SourceName>(), p.SourceAdapter, p.SourceId)
                };
                if (DisplayConfigGetDeviceInfo(ref name) != 0) return null;
                if (!string.Equals(name.Name, deviceName, StringComparison.OrdinalIgnoreCase)) continue;
                if (selected.HasValue) return null;
                selected = p;
            }
            if (selected is not { } path) return null;
            var level = new WhiteLevel
            {
                Header = new(GetSdrWhiteLevel, Marshal.SizeOf<WhiteLevel>(), path.TargetAdapter, path.TargetId)
            };
            if (DisplayConfigGetDeviceInfo(ref level) != 0 || level.Value == 0) return null;
            // DISPLAYCONFIG_SDR_WHITE_LEVEL is expressed in thousandths of 80 nits.
            return level.Value * 80.0 / 1000.0;
        }
        return null;
    }

    // wingdi.h: LUID is two 32-bit words, aligned to 4 even on x64.
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct PathInfo
    {
        [FieldOffset(0)] public long SourceAdapter;
        [FieldOffset(8)] public uint SourceId;
        [FieldOffset(20)] public long TargetAdapter;
        [FieldOffset(28)] public uint TargetId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct ModeInfo { [FieldOffset(0)] public uint Type; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private readonly record struct Header(uint Type, int Size, long Adapter, uint Id);

    [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
    private struct SourceName
    {
        public Header Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct WhiteLevel { public Header Header; public uint Value; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(System.Drawing.Point point, uint flags);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] PathInfo[] pathInfo,
        ref uint modes, [Out] ModeInfo[] modeInfo, IntPtr topology);
    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref SourceName name);
    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref WhiteLevel level);
}
