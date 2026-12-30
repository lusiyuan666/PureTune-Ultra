using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace CloudLitePlayer.Services;

// Some drivers keep reporting the old resolution and refresh rate after the last
// physical output disappears, but stop presenting ordinary WPF windows. The
// dispatcher (including buttons) may keep working behind a completely stale frame.
internal sealed class DisplayRenderGuard : IDisposable
{
    private const uint ActivePaths = 2, ForcedBySystem = 0x10;
    private readonly DispatcherTimer _refresh;
    private readonly Application _app;
    private bool _disposed;
    private long _checkedAt;
    internal bool UsingFallback { get; private set; }

    internal DisplayRenderGuard(Application app)
    {
        _app = app;
        _refresh = new DispatcherTimer(DispatcherPriority.Background, app.Dispatcher);
        _refresh.Tick += Refresh;
        _app.Activated += Activated;
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
        SystemEvents.PowerModeChanged += PowerChanged;
        Refresh(null, EventArgs.Empty);
    }

    private void Activated(object? sender, EventArgs e)
    {
        if (UsingFallback || Environment.TickCount64 - _checkedAt >= 5000)
            Schedule();
    }

    private void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) DisplayChanged(sender, e);
    }

    private void DisplayChanged(object? sender, EventArgs e)
    {
        if (!_app.Dispatcher.HasShutdownStarted)
            _app.Dispatcher.InvokeAsync(Schedule, DispatcherPriority.Background);
    }

    internal void Schedule()
    {
        if (_disposed) return;
        _refresh.Stop();
        _refresh.Interval = TimeSpan.FromMilliseconds(400);
        _refresh.Start();
    }

    private void Refresh(object? sender, EventArgs e)
    {
        _refresh.Stop();
        if (_disposed) return;
        _checkedAt = Environment.TickCount64;
        // Never override a software renderer selected externally.
        if (!UsingFallback && RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly) return;
        try
        {
            if (ReadTargets() is bool fallback && fallback != UsingFallback)
            {
                RenderOptions.ProcessRenderMode = fallback ? RenderMode.SoftwareOnly : RenderMode.Default;
                UsingFallback = fallback;
                DiagnosticLogger.Info("Display", $"Temporary software fallback={fallback}");
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or EntryPointNotFoundException)
        {
            DiagnosticLogger.Warn("Display", $"Render mode unchanged ({ex.GetType().Name})");
        }
        // Reconnecting at the same resolution might not cause WM_DISPLAYCHANGE.
        if (UsingFallback)
        {
            _refresh.Interval = TimeSpan.FromSeconds(5);
            _refresh.Start();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _refresh.Stop();
        _refresh.Tick -= Refresh;
        _app.Activated -= Activated;
        SystemEvents.DisplaySettingsChanged -= DisplayChanged;
        SystemEvents.PowerModeChanged -= PowerChanged;
    }

    // Unknown is distinct from false: keep the current mode during a topology race.
    internal static bool? NeedsFallback(ReadOnlySpan<(uint Flags, bool? HasPath)> targets)
    {
        bool unknown = targets.IsEmpty;
        foreach (var target in targets)
        {
            if ((target.Flags & ForcedBySystem) == 0 || target.HasPath == true) return false;
            unknown |= target.HasPath == null;
        }
        return unknown ? null : true;
    }

    internal static bool? ReadTargets()
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (GetDisplayConfigBufferSizes(ActivePaths, out uint count, out uint modes) != 0 ||
                count is 0 or > 256 || modes is 0 or > 1024) return null;
            var paths = new PathInfo[count];
            int error = QueryDisplayConfig(ActivePaths, ref count, paths, ref modes, new ModeInfo[modes], IntPtr.Zero);
            if (error == 122) continue; // ERROR_INSUFFICIENT_BUFFER
            if (error != 0) return null;
            var targets = new (uint, bool?)[count];
            for (int i = 0; i < count; ++i)
            {
                var p = paths[i];
                if ((p.TargetStatus & ForcedBySystem) == 0) return false;
                var name = new TargetName { Type = 2, Size = (uint)Marshal.SizeOf<TargetName>(),
                    Adapter = p.Adapter, Id = p.Id };
                targets[i] = (p.TargetStatus, DisplayConfigGetDeviceInfo(ref name) == 0 ? name.PathStart != 0 : null);
            }
            return NeedsFallback(targets);
        }
        return null;
    }

    // Fixed Win32 layouts from wingdi.h. Read only status and whether the UTF-16
    // monitorDevicePath is empty. No device name or path leaves this method.
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct PathInfo
    {
        [FieldOffset(20)] public long Adapter;
        [FieldOffset(28)] public uint Id;
        [FieldOffset(64)] public uint TargetStatus;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct ModeInfo { [FieldOffset(0)] public uint Type; }

    [StructLayout(LayoutKind.Explicit, Size = 420)]
    private struct TargetName
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(4)] public uint Size;
        [FieldOffset(8)] public long Adapter;
        [FieldOffset(16)] public uint Id;
        [FieldOffset(164)] public ushort PathStart;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] PathInfo[] pathInfo,
        ref uint modes, [Out] ModeInfo[] modeInfo, IntPtr topology);
    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref TargetName name);
}
