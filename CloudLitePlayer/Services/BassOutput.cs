using System.Runtime.InteropServices;
using ManagedBass;
using ManagedBass.Mix;

namespace CloudLitePlayer.Services;

// The song mixer and its decoders live on BASS's no-sound device. Only the
// final output is replaced, so switching endpoints doesn't reopen a network stream.
internal sealed record OutputDevice(string Id, string Name);

internal sealed class BassOutput
{
    // Use endpoint IDs, never the transient BASS or WASAPI device number.
    static BassOutput() => Bass.Configure(Configuration.UnicodeDeviceInformation, true);
    internal volatile string SelectedId = "";
    private volatile int _watchedDevice = -1;
    internal static List<OutputDevice> ListDevices()
    {
        List<OutputDevice> devices = [new("", "跟随系统默认")];
        for (int i = 1; Bass.GetDeviceInfo(i, out var info); i++)
        {
            if (!info.IsEnabled || info.IsLoopback || string.IsNullOrEmpty(info.Driver)) continue;
            if (!devices.Any(x => string.Equals(x.Id, info.Driver, StringComparison.OrdinalIgnoreCase)))
                devices.Add(new(info.Driver, info.Name));
        }
        return devices;
    }

    internal static int SharedIndex(string id)
    {
        if (id.Length == 0) return -1; // BASS follows the Windows default device.
        for (int i = 1; Bass.GetDeviceInfo(i, out var info); i++)
            if (info.IsEnabled && !info.IsLoopback && string.Equals(info.Driver, id, StringComparison.OrdinalIgnoreCase))
                return i;
        return 0; // unavailable, never open the no-sound device as a playback sink
    }
    private readonly object _sharedGate = new();
    private int _sharedStream;
    private int _sharedDevice = -1;
    private bool _ownsSharedDevice;
    private volatile int _exclusiveDevice = -1;
    private int _generation;
    private readonly DeviceNotify _notify;
    internal event Action<int>? DeviceChanged;
    internal int Generation => Volatile.Read(ref _generation);

    internal BassOutput() => _notify = OnDeviceNotification;

    private void OnDeviceNotification(int notification, int device, nint user)
    {
        const int disabled = 1, defaultOutput = 2, failed = 0x100;
        int current = _watchedDevice;
        if (current < 0 || !((device == current && notification is disabled or failed)
            || (SelectedId.Length == 0 && device != current && notification == defaultOutput))) return;
        int generation = (int)user;
        ThreadPool.QueueUserWorkItem(_ => DeviceChanged?.Invoke(generation));
    }
    internal bool IsExclusive => _exclusiveDevice >= 0;
    internal bool IsOpen => IsExclusive || _sharedStream != 0;

    internal int SampleRate { get; private set; }
    internal int ExclusiveFormat { get; private set; } = -1;

    internal bool Accepts(int rate)
    {
        if (rate <= 0) return false;
        int device = _exclusiveDevice;
        if (device < 0 && SelectedId.Length != 0) device = WasapiIndex(SelectedId, out _);
        return (device >= 0 || SelectedId.Length == 0) && Supports(device, rate);
    }

    private static bool Supports(int device, int rate) => rate > 0 &&
        BASS_WASAPI_CheckFormat(device, rate, BassGaplessEngine.OutputChannels, 1) >= 0;

    internal static int WasapiIndex(string selected, out string? endpoint)
    {
        const uint enabled = 1, isDefault = 2, input = 16;
        for (int i = 0; BASS_WASAPI_GetDeviceInfo(i, out var info); i++)
        {
            if ((info.Flags & (enabled | input)) != enabled) continue;
            var id = Marshal.PtrToStringUTF8(info.Id);
            if (selected.Length == 0 ? (info.Flags & isDefault) == 0 :
                !string.Equals(id, selected, StringComparison.OrdinalIgnoreCase)) continue;
            endpoint = id;
            return i;
        }
        endpoint = null;
        return -1;
    }

    internal bool TryGetFreeEndpoint(out int device, out string error)
    {
        device = WasapiIndex(SelectedId, out var endpoint);
        if (device >= 0) return AudioSessionGuard.CanAcquire(endpoint, out error);
        error = "所选播放设备已断开";
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo
    {
        internal nint Name, Id;
        internal uint Type, Flags;
        internal float MinimumPeriod, DefaultPeriod;
        internal uint Rate, Channels;
    }

    internal bool Open(Func<int, int> mixerForRate, bool exclusive, int sourceRate, out string error)
    {
        // Pin the checked endpoint by index even if the default changes mid-switch.
        int device = -1;
        if (exclusive && !TryGetFreeEndpoint(out device, out error)) return false;
        bool ready = exclusive ? OpenExclusive(device, mixerForRate, sourceRate) : OpenShared(mixerForRate);
        var reason = Bass.LastError;
        error = ready ? "" : reason switch
        {
            Errors.Busy or Errors.Already => "播放设备正在被占用",
            Errors.SampleFormat => "设备不支持请求的双声道格式",
            Errors.NotAvailable => "设备或系统设置不支持此模式",
            _ => reason.ToString()
        };
        if (!ready) Close();
        return ready;
    }

    private bool OpenShared(Func<int, int> mixerForRate)
    {
        int index = SharedIndex(SelectedId);
        if (index == 0) return false;
        _ownsSharedDevice = Bass.Init(index, BassGaplessEngine.DefaultRate);
        if (!_ownsSharedDevice && Bass.LastError != Errors.Already) return false;
        if (!_ownsSharedDevice)
        {
            if (index == -1)
            {
                for (int i = 1; Bass.GetDeviceInfo(i, out var info); i++)
                {
                    if (!info.IsEnabled || info.IsLoopback || !info.IsInitialized) continue;
                    if (index < 0 || info.IsDefault) index = i;
                    if (info.IsDefault) break;
                }
                if (index < 1) return false;
            }
            Bass.CurrentDevice = index;
        }
        _sharedDevice = Bass.CurrentDevice;
        if (_sharedDevice <= 0 || (index > 0 && _sharedDevice != index)) return false;
        if (SelectedId.Length != 0)
        {
            _watchedDevice = WasapiIndex(SelectedId, out _);
            if (_watchedDevice >= 0) BASS_WASAPI_SetNotify(_notify, Generation);
        }
        // Match the Windows endpoint mix, rather than resampling both here
        // and in the system mixer. Keep the song mixer on device zero.
        int rate = Bass.Info.SampleRate;
        SampleRate = rate > 0 ? rate : BassGaplessEngine.DefaultRate;
        int mixer = mixerForRate(SampleRate);
        Bass.CurrentDevice = _sharedDevice;
        if (mixer == 0) return false;
        lock (_sharedGate)
            _sharedStream = BassMix.CreateMixerStream(SampleRate,
            BassGaplessEngine.OutputChannels, BassFlags.Float | BassFlags.MixerNonStop);
        Bass.ChannelSetAttribute(mixer, ChannelAttribute.MixerLatency, 0);
        return _sharedStream != 0 && BassMix.MixerAddChannel(_sharedStream, mixer, BassFlags.MixerChanNoRampin)
            && Bass.ChannelPlay(_sharedStream, false);
    }

    private bool OpenExclusive(int device, Func<int, int> mixerForRate, int sourceRate)
    {
        const uint exclusive = 1, buffered = 4, eventDriven = 16;
        int rate = Supports(device, sourceRate) ? sourceRate :
            new[] { BassGaplessEngine.DefaultRate, 44100, 96000, 88200, 192000, 176400 }.FirstOrDefault(rate => Supports(device, rate));
        if (rate == 0) return false;

        // WASAPIPROC_BASS takes its format from the decoding mixer (the
        // frequency and channel arguments to Init are ignored for this proc).
        int mixer = mixerForRate(rate);
        if (mixer == 0) return false;
        if (!BASS_WASAPI_Init(device, 0, 0, exclusive | buffered | eventDriven, 0.03f, 0, -1, mixer)
            && !BASS_WASAPI_Init(device, 0, 0, exclusive | buffered, 0.06f, 0, -1, mixer))
            return false;
        _exclusiveDevice = BASS_WASAPI_GetDevice();
        if (!BASS_WASAPI_GetInfo(out var info) || (info.Flags & exclusive) == 0 ||
            info.Rate != rate || info.Channels != BassGaplessEngine.OutputChannels) return false;
        SampleRate = (int)info.Rate;
        ExclusiveFormat = (int)info.Format;
        float latency = (float)info.BufferBytes / (info.Rate * info.Channels * sizeof(float));
        Bass.ChannelSetAttribute(mixer, ChannelAttribute.MixerLatency, latency);
        _watchedDevice = _exclusiveDevice;
        BASS_WASAPI_SetNotify(_notify, Generation);
        return BASS_WASAPI_Start();
    }

    internal bool ReadSpectrum(float[] data) => IsExclusive
        ? BASS_WASAPI_SetDevice(_exclusiveDevice) && BASS_WASAPI_GetData(data, (int)DataFlags.FFT256) > 0
        : _sharedStream != 0 && Bass.ChannelGetData(_sharedStream, data, (int)DataFlags.FFT256) > 0;

    internal void FlushSharedBuffer()
    {
        lock (_sharedGate)
        {
            int output = Volatile.Read(ref _sharedStream);
            if (output != 0) Bass.ChannelSetPosition(output, 0, PositionFlags.Bytes);
        }
    }

    internal bool Close()
    {
        if (_watchedDevice >= 0)
        {
            _watchedDevice = -1;
            BASS_WASAPI_SetNotify(null, 0);
        }
        if (_exclusiveDevice >= 0)
        {
            if (BASS_WASAPI_SetDevice(_exclusiveDevice))
            {
                BASS_WASAPI_Stop(true);
                if (!BASS_WASAPI_Free() && Bass.LastError != Errors.Init) return false;
            }
            else if (Bass.LastError != Errors.Init && Bass.LastError != Errors.Device) return false;
            _exclusiveDevice = -1;
        }
        SampleRate = 0;
        ExclusiveFormat = -1;
        Interlocked.Increment(ref _generation);
        lock (_sharedGate)
        {
            if (_sharedStream != 0) Bass.StreamFree(_sharedStream);
            _sharedStream = 0;
        }
        if (_sharedDevice >= 0 && _ownsSharedDevice)
        {
            Bass.CurrentDevice = _sharedDevice;
            if (Bass.CurrentDevice == _sharedDevice) Bass.Free();
        }
        _sharedDevice = -1;
        _ownsSharedDevice = false;
        Bass.CurrentDevice = 0;
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EndpointInfo
    {
        internal uint Flags, Rate, Channels, Format, BufferBytes;
        internal float MaxVolume, MinVolume, VolumeStep;
    }

    private delegate void DeviceNotify(int notification, int device, nint user);
    [DllImport("basswasapi")] private static extern bool BASS_WASAPI_SetNotify(DeviceNotify? notify, nint user);
    [DllImport("basswasapi")] private static extern int BASS_WASAPI_CheckFormat(int device, int freq, int chans, uint flags);
    [DllImport("basswasapi")] private static extern bool BASS_WASAPI_Init(int device, int freq, int chans, uint flags, float buffer, float period, nint proc, nint user);
    [DllImport("basswasapi")] private static extern int BASS_WASAPI_GetDevice();
    [DllImport("basswasapi")] private static extern bool BASS_WASAPI_SetDevice(int device);
    [DllImport("basswasapi")] private static extern bool BASS_WASAPI_GetInfo(out EndpointInfo info);
    [DllImport("basswasapi")] private static extern bool BASS_WASAPI_Start();
    [DllImport("basswasapi")] private static extern bool BASS_WASAPI_GetDeviceInfo(int device, out DeviceInfo info);
    [DllImport("basswasapi")] private static extern bool BASS_WASAPI_Stop(bool reset);
    [DllImport("basswasapi")] private static extern bool BASS_WASAPI_Free();
    [DllImport("basswasapi")] private static extern int BASS_WASAPI_GetData([Out] float[] buffer, int length);
}
