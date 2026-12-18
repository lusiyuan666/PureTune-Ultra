using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

// Observe only the player's extended frame bounds at the compositor clock.
// This does not capture screen pixels or equate a position change with a present.
// dotnet run -c Release --project tests/MotionChecks -- PID seconds output.csv
internal static class Program
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("dcomp.dll")]
    private static extern uint DCompositionWaitForCompositorClock(uint count, nint handles, uint timeout);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out Rect rect, int size);

    // cbSize, refresh ratio, refresh period, composition ratio, qpcVBlank.
    // Native DWM_TIMING_INFO is packed at 1-byte alignment.
    [StructLayout(LayoutKind.Explicit, Size = 292)]
    private struct Timing
    {
        [FieldOffset(0)] public uint Size;
        [FieldOffset(28)] public long VBlank;
        [FieldOffset(12)] public long Period;
    }
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetCompositionTimingInfo(nint hwnd, ref Timing timing);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern Microsoft.Win32.SafeHandles.SafeWaitHandle CreateWaitableTimerEx(
        nint attributes, string? name, int flags, int access);
    [DllImport("kernel32.dll")]
    private static extern bool SetWaitableTimer(Microsoft.Win32.SafeHandles.SafeWaitHandle timer,
        ref long dueTime, int period, nint callback, nint data, bool resume);

    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) || args.Length != 3 ||
            !int.TryParse(args[0], out int pid) || !int.TryParse(args[1], out int seconds) ||
            seconds is < 1 or > 120 || File.Exists(args[2])) return 2;
        using var process = Process.GetProcessById(pid);
        if (!process.ProcessName.Equals("PureTune", StringComparison.OrdinalIgnoreCase)) return 3;
        var window = process.MainWindowHandle;
        if (window == 0) return 4;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var timing = new Timing { Size = (uint)Marshal.SizeOf<Timing>() };
        bool fallback = false;
        long previous = 0;
        using var delay = new EventWaitHandle(false, EventResetMode.AutoReset);
        delay.SafeWaitHandle = CreateWaitableTimerEx(0, null, 2, 0x100002);
        int switches = 0;
        var samples = new List<(double time, int x, int y)>(seconds * 512);
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed.TotalSeconds < seconds)
        {
            if (process.HasExited) break;
            if (!fallback)
            {
                uint wait = DCompositionWaitForCompositorClock(0, 0, 300);
                if (wait != 0)
                {
                    Console.WriteLine($"clock status={wait:X8}, using timing counters");
                    fallback = true;
                    continue;
                }
            }
            if (fallback)
            {
                int hr = DwmGetCompositionTimingInfo(0, ref timing);
                if (hr != 0) { Console.WriteLine($"DWM={hr:X8}"); return 7; }
                if (timing.Period <= 0 || timing.VBlank <= 0) return 8;
                // cRefresh can increment on every call when the display is
                // occluded. Deduplicate by the predicted vblank timestamp.
                if (previous != 0 && timing.VBlank - previous < timing.Period / 2)
                {
                    var remaining = Math.Max(0, previous - Stopwatch.GetTimestamp());
                    long due = -Math.Clamp(remaining * 10000000 / Stopwatch.Frequency, 6000, 50000);
                    if (delay.SafeWaitHandle.IsInvalid ||
                        !SetWaitableTimer(delay.SafeWaitHandle, ref due, 0, 0, 0, false) || !delay.WaitOne(100)) return 9;
                    continue;
                }
                previous = timing.VBlank;
                switches++;
            }
            int result = DwmGetWindowAttribute(window, 9, out Rect rect, Marshal.SizeOf<Rect>());
            if (result != 0)
            {
                Console.WriteLine($"dwm={result:X8}");
                break;
            }
            samples.Add((timer.Elapsed.TotalMilliseconds, rect.Left, rect.Top));
        }
        Console.WriteLine($"DWM samples={samples.Count} counterSamples={switches}");
        if (samples.Count < 2) return 5;
        using var output = new StreamWriter(new FileStream(args[2], FileMode.CreateNew));
        output.WriteLine("ms,x,y");
        foreach (var s in samples) output.WriteLine($"{s.time:F3},{s.x},{s.y}");
        var gaps = new List<double>();
        double lastChange = -1;
        for (int i = 1; i < samples.Count; i++)
        {
            var a = samples[i - 1];
            var b = samples[i];
            if (a.x == b.x && a.y == b.y) continue;
            // Split drags after 150 ms without movement. Keep raw timestamps
            // so pauses or slow cursor movement can be reviewed separately.
            if (lastChange >= 0 && b.time - lastChange < 150) gaps.Add(b.time - lastChange);
            lastChange = b.time;
        }
        Console.WriteLine($"clock={(samples.Count-1) * 1000 / (samples[^1].time - samples[0].time):F1}/s motionIntervals={gaps.Count}");
        if (gaps.Count < 2) return 6;
        gaps.Sort();
        Console.WriteLine($"motionMs median={gaps[gaps.Count/2]:F2} p95={gaps[(int)(.95*gaps.Count)]:F2} max={gaps[^1]:F2}");
        return 0;
    }
}
