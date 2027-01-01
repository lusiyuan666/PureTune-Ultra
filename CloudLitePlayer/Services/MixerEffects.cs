using ManagedBass;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public sealed record ListeningProfile
{
    public bool Equalizer { get; init; }
    public double[] Bands { get; init; } = new double[10];
    public bool Normalize { get; init; }
    public SpatialAudioMode Space { get; init; }
    public double Depth { get; init; } = .7;
    public double Clarity { get; init; } = .65;
    public double Orbit { get; init; } = .75;

    internal ListeningProfile Normalized() => this with
    {
        Bands = Enumerable.Range(0, AudioEqualizerDsp.BandCount).Select(i =>
            Bands != null && i < Bands.Length && double.IsFinite(Bands[i]) ? Math.Clamp(Bands[i], -12, 12) : 0).ToArray(),
        Space = Enum.IsDefined(Space) ? Space : SpatialAudioMode.Off,
        Depth = double.IsFinite(Depth) ? Math.Clamp(Depth, 0, 1) : .7,
        Clarity = double.IsFinite(Clarity) ? Math.Clamp(Clarity, 0, 1) : .65,
        Orbit = double.IsFinite(Orbit) ? Math.Clamp(Orbit, .25, 2) : .75
    };
}

// One callback per float stereo mixer. The mix is measured at full scale.
// Apply the user's volume last so normalization can never counteract it.
internal sealed class MixerEffects
{
    private readonly AudioEqualizerDsp _eq = new();
    private readonly AudioSpatialDsp _space = new();
    internal readonly DSPProcedure Callback;
    internal volatile float Volume;
    internal MixerEffects(int rate, ListeningProfile settings)
    {
        Callback = Render;
        _eq.UpdateSampleRate(rate);
        _space.Prepare(rate);
        Configure(settings);
    }

    internal void Configure(ListeningProfile settings)
    {
        bool bypass = _eq.IsBypass;
        _eq.Configure(settings.Equalizer, settings.Bands);
        if (bypass != _eq.IsBypass) _eq.ResetFilterState();
        _space.SetEqualizerCurve(_eq.IsBypass ? null : _eq.GetBandsCopy());
        _space.Configure(settings.Space, settings.Orbit, settings.Depth, settings.Normalize, clarity: settings.Clarity);
    }

    internal void NewTrack(SongLevel? level = null)
    {
        SetLevel(level);
        _space.ResetTrackLevel();
    }
    internal void SetLevel(SongLevel? level) => _space.SetTrackReplayGain(level?.Db, level?.Peak, level?.Source);
    internal void GetLevel(out double? db, out string? label) => _space.GetAppliedLoudnessInfo(out db, out label);
    internal void Reset()
    {
        _eq.ResetFilterState();
        _space.ResetState();
    }

    private unsafe void Render(int handle, int channel, IntPtr buffer, int length, IntPtr user)
    {
        if (buffer == IntPtr.Zero || length < 8) return;
        var stereo = new Span<float>((void*)buffer, length / 8 * 2);
        try { Process(stereo); }
        catch { stereo.Clear(); } // Never propagate a managed exception into BASS.
    }

    internal void Process(Span<float> samples)
    {
        _eq.ProcessStereoFloatSpan(samples);
        _space.ProcessStereoFloatSpan(samples);
        float scale = Volume;
        if (scale <= 0) samples.Clear();
        else if (scale != 1) for (int i = 0; i < samples.Length; i++) samples[i] *= scale;
    }
}
