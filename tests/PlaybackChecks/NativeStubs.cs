using System.Collections.Concurrent;

// Only the native boundary is replaced. Tests compile the production engine unchanged.
namespace ManagedBass
{
    public enum Errors { OK, Already }
    public enum Configuration { FloatDSP, SRCQuality, NetBufferLength, NetPreBuffer, NetReadTimeOut, NetTimeOut, UpdatePeriod, PlaybackBufferLength }
    public enum DeviceInitFlags { Default, Frequency }
    [Flags] public enum BassFlags { Float = 1, MixerNonStop = 2, Decode = 4, Prescan = 8, MixerChanNoRampin = 16, AutoFree = 32, MixerChanPause = 64 }
    [Flags] public enum SyncFlags { End = 1, Mixtime = 2 }
    public enum PositionFlags { Bytes }
    public enum DataFlags { FFT256 }
    public enum ChannelAttribute { Volume, SampleRateConversion }
    public enum PlaybackState { Stopped, Playing }
    public readonly record struct DeviceInfo(string Name, bool IsEnabled, bool IsDefault, string? Driver = null);
    public delegate void DSPProcedure(int handle, int channel, IntPtr buffer, int lengthBytes, IntPtr user);
    public readonly record struct ChannelInfo(int Frequency, int Channels);
    public readonly record struct BassInfo(int SampleRate);
    public delegate void SyncProcedure(int syncHandle, int channel, int data, IntPtr user);

    public static class Bass
    {
        private static int _handle = 100;
        public static Action<int>? Creating;
        public static Action<int>? Seeking;
        public static bool FailSeek;
        public static bool FailCreate;
        public static readonly ConcurrentDictionary<int, BassFlags> Flags = new();
        public static readonly ConcurrentDictionary<int, long> Positions = new();
        public static readonly ConcurrentDictionary<int, long> SeekRequests = new();
        public static readonly ConcurrentDictionary<int, bool> Freed = new();
        public static readonly ConcurrentDictionary<int, bool> Attached = new();
        public static Errors LastError => Errors.OK;
        public static string NetAgent { get; set; } = "";
        public static int Version => 1;
        public static bool Configure(Configuration option, int value) => true;
        public static bool Configure(Configuration option, bool value) => true;
        public static int ChannelSetDSP(int mixer, DSPProcedure procedure, IntPtr user, int priority) => priority;
        public static bool ChannelRemoveDSP(int mixer, int dsp) => true;
        public static bool ChannelStop(int mixer) => true;
        public static bool GetInfo(out BassInfo info) { info = new(48000); return true; }
        public static bool ChannelGetInfo(int handle, out ChannelInfo info)
        {
            info = new(48000, 2);
            return handle != 0 && !Freed.ContainsKey(handle);
        }
        public static int CurrentDevice { get; set; } = 1;
        public static int DeviceCount => 2;
        public static bool GetDeviceInfo(int device, out DeviceInfo info)
        {
            info = new DeviceInfo("Test output", true, true);
            return device == 1;
        }
        public static bool ChannelSetDevice(int handle, int device) => true;
        public static PlaybackState ChannelIsActive(int handle) => PlaybackState.Playing;
        public static bool Init(int device, int rate, DeviceInitFlags flags) => true;
        public static int PluginLoad(string path) => 1;
        public static bool PluginFree(int handle) => true;
        public static bool ChannelPlay(int handle, bool restart) => true;
        public static bool ChannelSetAttribute(int handle, ChannelAttribute attribute, float value) => true;
        public static int ChannelGetData(int handle, float[] data, int flags) => data.Length * sizeof(float);
        public static int CreateStream(string url, long offset, long length, BassFlags flags) => Create();
        public static int CreateStream(string url, long offset, BassFlags flags, object? callback, IntPtr user) => Create();
        private static int Create()
        {
            if (FailCreate) return 0;
            int handle = Interlocked.Increment(ref _handle);
            Creating?.Invoke(handle);
            return handle;
        }
        public static long ChannelGetLength(int handle, PositionFlags flags) => 1000;
        public static double ChannelBytes2Seconds(int handle, long bytes) => bytes / 10.0;
        public static long ChannelSeconds2Bytes(int handle, double seconds) => (long)(seconds * 10);
        public static bool ChannelSetPosition(int handle, long value, PositionFlags flags)
        {
            SeekRequests[handle] = value;
            if (value > 0) Seeking?.Invoke(handle);
            if (FailSeek) return false;
            Positions[handle] = value;
            return true;
        }
        public static bool StreamFree(int handle) { Freed[handle] = true; return true; }
        public static bool Start() => true;
        public static bool Free() => true;
    }
}

namespace ManagedBass.Mix
{
    public static class BassMix
    {
        public static int CreateMixerStream(int rate, int channels, ManagedBass.BassFlags flags) => 1;
        public static bool MixerAddChannel(int mixer, int handle, ManagedBass.BassFlags flags)
        {
            ManagedBass.Bass.Attached[handle] = true;
            ManagedBass.Bass.Flags[handle] = flags;
            return true;
        }
        public static bool MixerRemoveChannel(int handle) => true;
        public static int ChannelSetSync(int handle, ManagedBass.SyncFlags flags, long value, ManagedBass.SyncProcedure callback, IntPtr user) => 1;
        public static long ChannelGetPosition(int handle, ManagedBass.PositionFlags flags) => ManagedBass.Bass.Positions.GetValueOrDefault(handle);
        public static ManagedBass.BassFlags ChannelFlags(int handle, ManagedBass.BassFlags flags, ManagedBass.BassFlags mask)
        {
            return ManagedBass.Bass.Flags.AddOrUpdate(handle, flags, (_, old) => (old & ~mask) | flags);
        }
        public static bool ChannelSetPosition(int handle, long value, ManagedBass.PositionFlags flags)
        {
            ManagedBass.Bass.Positions[handle] = value;
            return true;
        }
    }
}

// Avoid registering a notification callback or opening a real output device on the test host.
namespace NAudio.CoreAudioApi.Interfaces
{
    public interface IMMNotificationClient
    {
        void OnDeviceStateChanged(string deviceId, DeviceState newState);
        void OnDeviceAdded(string deviceId);
        void OnDeviceRemoved(string deviceId);
        void OnPropertyValueChanged(string deviceId, PropertyKey key);
        void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId);
    }
}

namespace NAudio.CoreAudioApi
{
    public enum DeviceState { Active }
    public enum DataFlow { Render }
    public enum Role { Multimedia }
    public readonly struct PropertyKey { }
    public sealed class MMDeviceEnumerator : IDisposable
    {
        public sealed class Device : IDisposable
        {
            public string FriendlyName => "Mock";
            public string ID => "fake-endpoint";
            public void Dispose() { }
        }
        public Device GetDefaultAudioEndpoint(DataFlow flow, Role role) => new();
        public Device[] EnumerateAudioEndPoints(DataFlow flow, DeviceState state) => [new()];
        public void RegisterEndpointNotificationCallback(Interfaces.IMMNotificationClient client) { }
        public void UnregisterEndpointNotificationCallback(Interfaces.IMMNotificationClient client) { }
        public void Dispose() { }
    }
}

namespace CloudLitePlayer.Services
{
    internal sealed class WasapiExclusiveSink : IDisposable
    {
        public bool IsRunning => true;
        public string? ActiveEndpointId => "fake-endpoint";
        public int SampleRate { get; private set; }
        public int BitDepth => 32;
        public bool IsFloat => true;
        public string DeviceName => "Test output";
        public bool TryStart(string? name, int rate, Func<int> getMixer, Func<float> getVolume, out string? error)
        {
            SampleRate = rate;
            error = null;
            return true;
        }
        public void PrepareRate(int rate) { }
        public bool NeedsSwitch(int rate) => rate != SampleRate;
        public void DrainBoundary() { }
        public bool TryGetSpectrum(float[] data) => false;
        public void Stop() => SampleRate = 0;
        public void Dispose() => Stop();
    }

    public static class DiagnosticLogger
    {
        public static void Info(string area, string message) { }
        public static void Warn(string area, string message) { }
        public static void Error(string area, string message, Exception? exception = null) { }
    }
}
