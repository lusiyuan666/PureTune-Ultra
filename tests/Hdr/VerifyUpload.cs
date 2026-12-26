using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace CloudLitePlayer.Helpers;

internal sealed partial class HighlightScene
{
    internal static bool VerifyPixels, ArtVerified, TextVerified, ChromeVerified;

    // Read only our own just-written box, before EndDraw. Never capture the screen.
    partial void VerifyUpload(ID3D11Texture2D texture, Box box, Half[] pixels, int width, int height)
    {
        if (!VerifyPixels) return;
        bool art = width >= 160 && width == height;
        bool chrome = (width, height) is (128, 12) or (88, 88);
        if ((art ? ArtVerified : chrome ? ChromeVerified : TextVerified) || pixels.Max() <= (Half)0) return;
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
        Console.WriteLine($"FP16 {(art ? "cover" : chrome ? "glass" : "lyric")} {width}x{height} peak +{pixels.Max()} scRGB");
        if (art) ArtVerified = true;
        else if (chrome) ChromeVerified = true;
        else TextVerified = true;
    }
}
