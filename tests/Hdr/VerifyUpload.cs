using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace CloudLitePlayer.Helpers;

internal sealed partial class HdrHighlights
{
    internal Action<KaraokeText?, float>? LyricSample;
    private sealed partial class Ink
    {
        internal HighlightScene.Tile? TileForCheck => _tile;
        internal HighlightScene.Tile? ToneForCheck => _tone;
        internal HighlightScene.Tile? BaseForCheck => _base;
        internal bool Matches(KaraokeText.Slice target) => ReferenceEquals(slice, target);
        // Count intermediate colours from the actual FP16 buffers. Ignore
        // transparent / antialiased edges; a crisp stroke must stay crisp.
        internal double HighlightEnergy()
        {
            if (_tile == null || _gain <= 0 || _edge == 0) return 0;
            double total = 0;
            for (int i = 0; i < _rgba.Length; i += 4) total += (float)_rgba[i];
            return total;
        }

        internal int SoftColumns(HdrHighlights owner)
        {
            if (_tile == null || _gain <= 0 || _edge == 0 || _fullyLit) return 0;
            int columns = 0;
            for (int x = 0; x < _w; x++)
            for (int i = 4*x; i < _mask.Length; i += 4*_w)
            {
                if (_mask[i] < 160 || _mask[i+3] < 240) continue;
                float peak = owner._accent.ScR * owner._accent.ScA * _gain * owner._coverage[_mask[i]];
                float ratio = (float)_rgba[i] / peak;
                if (ratio is > .04f and < .96f)
                {
                    columns++;
                    break;
                }
            }
            return columns;
        }
        // Sample an opaque pixel from an untouched, not-yet-sung glyph.
        // Confirm coverage, paper white scaling and all three channels.
        internal bool CheckResting(HdrHighlights owner)
        {
            if (_edge != 0 || _base == null || _tile != null) return false;
            for (int i = 0; i < _basePixels.Length; i += 4)
            {
                if (_mask[i+3] < 192) continue;
                float alpha = _mask[i+3]/255f;
                float white = alpha * owner._white;
                if (Math.Abs((float)_basePixels[i+3]-alpha) > .001 ||
                    Math.Abs((float)_basePixels[i]-white*owner._neutral.ScR) > .002 ||
                    Math.Abs((float)_basePixels[i+1]-white*owner._neutral.ScG) > .002 ||
                    Math.Abs((float)_basePixels[i+2]-white*owner._neutral.ScB) > .002)
                    throw new InvalidOperationException("Untouched lyric pixels have different colour or coverage");
                return true;
            }
            return false;
        }
        internal void CheckTransparentPixels()
        {
            for (int i = 0; i < _mask.Length; i += 4)
            {
                if (_mask[i+3] == 0 && (_basePixels[i] != (Half)0 || _basePixels[i+1] != (Half)0 ||
                    _basePixels[i+2] != (Half)0 || _basePixels[i+3] != (Half)0))
                    throw new InvalidOperationException("Stale base coverage after glyph reuse");
                if (_mask[i] == 0 && _rgba.Length != 0 && (_rgba[i] != (Half)0 || _rgba[i+1] != (Half)0 ||
                    _rgba[i+2] != (Half)0 || _rgba[i+3] != (Half)0))
                    throw new InvalidOperationException("Stale highlight after glyph reuse");
            }
        }

        internal bool Aligned => _base != null && (_tile == null || _tile.Transform == _base.Transform) &&
            (_tone == null || _tone.Transform == _base.Transform);
    }
    internal (int Stale, float Peak) InspectLight()
    {
        if (!_scene.IsVisible) return default;
        int stale = 0;
        float peak = 0;
        foreach (var (tile, light) in _scene.LyricTiles)
        {
            if (_ink.Any(i => ReferenceEquals(i.ToneForCheck, tile))) continue;
            if (!_ink.Any(i => ReferenceEquals(i.TileForCheck, tile))) ++stale;
            peak = Math.Max(peak, light);
        }
        foreach (var tile in _scene.Bases)
            if (!_ink.Any(i => ReferenceEquals(i.BaseForCheck, tile))) ++stale;
        return (stale, peak);
    }

    // Test-only observation, including the FP16 base before ownership transfers.
    private readonly HashSet<Ink> _stagedMasks = [];
    internal int AdoptedMasks { get; private set; }

    internal void CheckWarmMasks()
    {
        if (_spareBytes < 0 || _spareBytes > SpareLimit || _spares.Count > 128)
            throw new InvalidOperationException("Unbounded detached glyph storage");
        if (_nextInk.Count > 256 || _nextPixels > 512_000)
            throw new InvalidOperationException("Unbounded next lyric cache");
        if (_nextInk.Count > 0)
        {
            foreach (var mask in _nextInk.Values)
            {
                if (mask.BaseForCheck != null || mask.TileForCheck != null)
                    throw new InvalidOperationException("Upcoming HDR glyph attached early");
                _stagedMasks.Add(mask);
            }
        }
        else if (_stagedMasks.Count != 0)
        {
            int adopted = _ink.Count(i => _stagedMasks.Contains(i));
            if (adopted > 0)
            {
                AdoptedMasks += adopted;
                foreach (var ink in _ink) ink.CheckTransparentPixels();
                CheckRestingPixels();
            }
            _stagedMasks.Clear();
        }
    }

    internal bool CheckRestingPixels() => _ink.Any(ink => ink.CheckResting(this));
    internal double HighlightEnergy() => _ink.Sum(i => i.HighlightEnergy());
    internal double GlyphEnergy(KaraokeText.Slice target) =>
        _ink.Single(i => i.Matches(target)).HighlightEnergy();
    internal int SoftColumns() => _ink.Sum(i => i.SoftColumns(this));
    internal bool SupportsFocus => _scene.SupportsFocus;
    internal float FocusSigma => _scene.FocusSigma;
    internal System.Windows.Media.Color RestingTone => _neutral;

    partial void ObserveLyricLight(KaraokeText? ready, float opacity)
    {
        if (ready != null && (_fallback != ready.FallbackHost || _ink.Count == 0 || _ink.Any(i => !i.Aligned)))
            throw new InvalidOperationException("Missing base tile, duplicate WPF owner or stale HDR pose");
        if (ready != null && _scene.SupportsFocus)
        {
            var matrix = ToWindow(ready);
            if (Math.Abs(ready.FocusRadius * _dpi * Math.Abs(matrix.M11) / 4.2 - FocusSigma) > .001)
                throw new InvalidOperationException("Unequal highlight and text focus");
        }
        LyricSample?.Invoke(ready, opacity);
    }
}

internal sealed partial class HighlightScene
{
    internal static bool VerifyPixels, BaseVerified, ArtVerified, TextVerified, TailVerified;
    internal readonly Dictionary<Tile, float> LyricTiles = [];
    internal readonly HashSet<Tile> Bases = [];
    partial void VerifyRemoval(Tile tile)
    {
        Bases.Remove(tile);
        LyricTiles.Remove(tile);
    }

    // Read only our own just-written box, before EndDraw. Never capture the screen.
    partial void VerifyUpload(Tile tile, ID3D11Texture2D texture, Box box, Half[] pixels, int width, int height, bool artwork)
    {
        if (!VerifyPixels) return;
        if (tile.IsGlyphBase) Bases.Add(tile);
        if (artwork && ArtVerified || tile.IsGlyphBase && BaseVerified) return;
        float peak = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (tile.IsGlyphBase)
            {
                if ((float)pixels[i+3] is < 0 or > 1)
                    throw new InvalidOperationException("Invalid base ink coverage");
                peak = Math.Max(peak, (float)pixels[i+3]);
                continue;
            }
            if (pixels[i+3] != (Half)0)
                throw new InvalidOperationException("The light plane must not replace any base pixels");
            peak = Math.Max(peak, Math.Max((float)pixels[i], Math.Max((float)pixels[i+1], (float)pixels[i+2])));
        }
        if (!artwork && !tile.IsGlyphBase) LyricTiles[tile] = peak;
        bool tail = !artwork && peak == 0;
        if ((artwork || tile.IsGlyphBase) && peak == 0) return;
        if (!tile.IsGlyphBase && !artwork && (tail ? TailVerified : TextVerified)) return;
        var desc = new Texture2DDescription
        {
            Width = (uint)width, Height = (uint)height, Format = Vortice.DXGI.Format.R16G16B16A16_Float,
            ArraySize = 1, MipLevels = 1, SampleDescription = new(1, 0),
            Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read
        };
        using var copy = _device.CreateTexture2D(desc);
        _context.CopySubresourceRegion(copy, 0, 0, 0, 0, texture, 0, box);
        var data = _context.Map(copy, 0, MapMode.Read, MapFlags.None);
        try
        {
            short[] row = new short[width * 4];
            for (int y = 0; y < height; y++)
            {
                Marshal.Copy(data.DataPointer + checked((int)data.RowPitch * y), row, 0, row.Length);
                if (!MemoryMarshal.Cast<short, Half>(row.AsSpan()).SequenceEqual(pixels.AsSpan(y * row.Length, row.Length)))
                    throw new InvalidOperationException($"FP16 data mismatch at row {y}");
            }
        }
        finally { _context.Unmap(copy, 0); }
        if (tile.IsGlyphBase)
        {
            BaseVerified = true;
            Console.WriteLine($"FP16 lyric base {width}x{height} maxAlpha={peak}");
            return;
        }
        Console.WriteLine($"FP16 {(artwork ? "cover" : tail ? "tail" : "lyric")} {width}x{height} peak={peak} scRGB alpha=0");
        if (artwork) ArtVerified = true;
        else if (tail) TailVerified = true;
        else TextVerified = true;
    }
}
