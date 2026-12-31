using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace CloudLitePlayer;

// Real hardware flip-model presentation in a child HWND of the test game.
// Opt-in fullscreen requests use only our test surface at the native resolution.
internal sealed class GameSurface : HwndHost
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(int exStyle, string windowClass, string name,
        int style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hwnd);

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(12) };
    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _context = null!;
    private IDXGISwapChain1 _chain = null!;
    private ID3D11RenderTargetView _view = null!;
    internal int Frames { get; private set; }

    internal void SetExclusive(bool enter)
    {
        if (_chain == null) return;
        _timer.Stop();
        _view.Dispose();
        _context.ClearState();
        _context.Flush();
        var hr = _chain.SetFullscreenState(enter, null);
        var state = _chain.GetFullscreenState(out var active);
        Console.WriteLine($"D3D exclusive request={enter} hr=0x{hr.Code:X8} query=0x{state.Code:X8} fullscreen={(bool)active}");
        if (hr.Success) _chain.ResizeBuffers(0, 0, 0, Format.Unknown, SwapChainFlags.None).CheckError();
        using var back = _chain.GetBuffer<ID3D11Texture2D>(0);
        _view = _device.CreateRenderTargetView(back);
        _timer.Start();
    }

    internal bool Fullscreen => _chain != null && _chain.IsFullscreen;

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        int width = (int)Math.Round(System.Windows.SystemParameters.PrimaryScreenWidth * dpi.DpiScaleX);
        int height = (int)Math.Round(System.Windows.SystemParameters.PrimaryScreenHeight * dpi.DpiScaleY);
        var hwnd = CreateWindowEx(0, "STATIC", "", 0x50000000, 0, 0, width, height, parent.Handle, 0, 0, 0);
        if (hwnd == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        CreateSurface(hwnd, width, height, () => IsVisible);
        return new HandleRef(this, hwnd);
    }

    internal void CreateSurface(nint hwnd, int width, int height, Func<bool> visible)
    {
        _device = D3D11.D3D11CreateDevice(DriverType.Hardware,
            DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0]);
        _context = _device.ImmediateContext;
        using var dxgi = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgi.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>()!;
        _chain = factory.CreateSwapChainForHwnd(_device, hwnd, new SwapChainDescription1
        {
            Width = (uint)width, Height = (uint)height, Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0), BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2, SwapEffect = SwapEffect.FlipDiscard
        });
        using var back = _chain.GetBuffer<ID3D11Texture2D>(0);
        _view = _device.CreateRenderTargetView(back);
        _timer.Tick += (_, _) =>
        {
            if (!visible()) return;
            float wave = 0.045f * MathF.Sin(Frames * 0.03f);
            _context.ClearRenderTargetView(_view, new Color4(0.08f, 0.11f + wave, 0.16f - wave, 1f));
            var result = _chain.Present(1, PresentFlags.None);
            result.CheckError();
            if (result.Code == 0) Frames++;
        };
        Console.WriteLine($"D3D11 FlipDiscard buffers=2 size={width}x{height}");
        _timer.Start();
    }

    protected override void DestroyWindowCore(HandleRef window)
    {
        ReleaseSurface();
        DestroyWindow(window.Handle);
    }

    internal void ReleaseSurface()
    {
        _timer.Stop();
        _view?.Dispose();
        if (Fullscreen) _chain.SetFullscreenState(false, null);
        _chain?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }
}
