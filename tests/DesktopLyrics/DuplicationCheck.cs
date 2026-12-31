using System.Runtime.InteropServices;
using System.Windows;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Point = System.Windows.Point;

namespace CloudLitePlayer;

internal static class DuplicationCheck
{
    // Cross-check a synthetic desktop capture with the DXGI output. Never part
    // of the release executable. Copy the label ROI only, don't save any pixels.
    internal static int Read(FrameworkElement label, Func<bool> focused)
    {
        using var device = D3D11.D3D11CreateDevice(DriverType.Hardware,
            DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0]);
        using var context = device.ImmediateContext;
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgi.GetAdapter();
        var p = label.PointToScreen(default);
        var q = label.PointToScreen(new Point(label.ActualWidth, label.ActualHeight));
        int width = (int)Math.Ceiling(q.X - p.X), height = (int)Math.Ceiling(q.Y - p.Y);
        for (uint i = 0; adapter.EnumOutputs(i, out var o).Success; i++)
        {
            using var output = o;
            var area = output.Description.DesktopCoordinates;
            int x = (int)p.X - area.Left, y = (int)p.Y - area.Top;
            if (x < 0 || y < 0 || x + width > area.Right-area.Left || y + height > area.Bottom-area.Top) continue;
            using var modern = output.QueryInterface<IDXGIOutput1>();
            using var duplicate = modern.DuplicateOutput(device);
            using var cpu = device.CreateTexture2D(new Texture2DDescription {
                Width = (uint)width, Height = (uint)height, Format = Format.B8G8R8A8_UNorm,
                ArraySize = 1, MipLevels = 1, SampleDescription = new(1, 0),
                Usage = ResourceUsage.Staging, CPUAccessFlags = CpuAccessFlags.Read
            });
            for (int frame = 0; frame < 4 && focused(); frame++)
            {
                var result = duplicate.AcquireNextFrame(250, out var info, out var resource);
                // A static desktop may publish just one frame after duplication starts.
                // Do not wait for two more changes that may never occur.
                if (result.Code == unchecked((int)0x887A0027)) continue; // DXGI_ERROR_WAIT_TIMEOUT
                result.CheckError();
                try
                {
                    using var image = resource;
                    if (info.LastPresentTime == 0) continue;
                    using var texture = image.QueryInterface<ID3D11Texture2D>();
                    context.CopySubresourceRegion(cpu, 0, 0, 0, 0, texture, 0, new Box(x, y, 0, x + width, y + height, 1));
                    var data = context.Map(cpu, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
                    try
                    {
                        byte[] row = new byte[width * 4];
                        int count = 0;
                        for (int j = 0; j < height; j++)
                        {
                            Marshal.Copy(data.DataPointer + checked((int)data.RowPitch * j), row, 0, row.Length);
                            for (int k = 0; k < row.Length; k += 4)
                                if (row[k] > 100 && row[k + 1] > 100 && row[k + 2] > 100) count++;
                        }
                        return focused() ? count : -1;
                    }
                    finally { context.Unmap(cpu, 0); }
                }
                finally { duplicate.ReleaseFrame(); }
            }
        }
        return -1;
    }
}
