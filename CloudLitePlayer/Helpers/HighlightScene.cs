using System.Numerics;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace CloudLitePlayer.Helpers;

// Premultiplied scRGB. Lyric base tiles carry coverage, while the matching
// light tiles and the cover carry only additive energy.
internal sealed partial class HighlightScene : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly IDCompositionDesktopDevice _composition;
    private readonly IDCompositionTarget _target;
    private readonly IDCompositionVisual _root, _lyrics;
    private readonly IDCompositionGaussianBlurEffect? _focusBlur;
    internal bool SupportsFocus => _focusBlur != null;
    internal float FocusSigma { get; private set; }
    private bool _dirty, _disposed;
    private bool _visible = true;
    internal bool IsVisible => _visible;

    // The binding's generic factory constrains T to the legacy device. The
    // desktop interface derives from Device2 and is requested by IID instead.
    [System.Runtime.InteropServices.DllImport("dcomp.dll", ExactSpelling = true)]
    private static extern int DCompositionCreateDevice3(IntPtr device, in Guid iid, out IntPtr result);

    internal HighlightScene(IntPtr window)
    {
        try
        {
            _device = D3D11.D3D11CreateDevice(DriverType.Hardware,
                DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0]);
            _context = _device.ImmediateContext;
            using var dxgi = _device.QueryInterface<IDXGIDevice>();
            System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(
                DCompositionCreateDevice3(dxgi.NativePointer, typeof(IDCompositionDesktopDevice).GUID, out var handle));
            _composition = new IDCompositionDesktopDevice(handle);
            _composition.CreateTargetForHwnd(window, false, out _target).CheckError();
            _composition.CreateVisual(out var root).CheckError();
            _root = root;
            _composition.CreateVisual(out var lyrics).CheckError();
            _lyrics = lyrics;
            _root.AddVisual(_lyrics, true, null!).CheckError();
            // One effect on the lyric subtree. Base and additive light are filtered
            // together, never the cover or the entire 4K target.
            using var effects = _composition.QueryInterfaceOrNull<IDCompositionDevice3>();
            if (effects != null && effects.CreateGaussianBlurEffect(out var focus).Success)
                _focusBlur = focus;
            _target.SetRoot(_root).CheckError();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void SetFocus(float sigma)
    {
        if (_focusBlur == null || FocusSigma == sigma) return;
        if (sigma > 0)
        {
            _focusBlur.SetStandardDeviation(sigma).CheckError();
            if (FocusSigma == 0) _lyrics.SetEffect(_focusBlur).CheckError();
        }
        else _lyrics.SetEffect(null!).CheckError();
        FocusSigma = sigma;
        _dirty = true;
    }

    internal void SetVisible(bool visible)
    {
        if (visible == _visible) return;
        _target.SetRoot(visible ? _root : null!).CheckError();
        _visible = visible;
        _dirty = true;
    }

    internal void Commit()
    {
        if (!_dirty) return;
        _composition.Commit().CheckError();
        _dirty = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _target?.SetRoot(null!);
        _composition?.Commit();
        _focusBlur?.Dispose();
        _lyrics?.Dispose();
        _root?.Dispose();
        _target?.Dispose();
        _composition?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }

    // Implemented only in the isolated integration checks, compiled out of the player.
    partial void VerifyUpload(Tile tile, ID3D11Texture2D texture, Box box, Half[] pixels, int width, int height, bool artwork);
    partial void VerifyRemoval(Tile tile);

    internal sealed class Tile : IDisposable
    {
        private bool _disposed;
        private readonly HighlightScene _scene;
        private readonly IDCompositionVisual _visual, _parent;
        private readonly IDCompositionSurface _surface;
        private readonly int _width, _height;
        private Matrix3x2 _matrix;
        private IDCompositionEffectGroup? _fade;
        private float _opacity = 1;

        // Animate the compositor, never re-upload an unchanged glyph or cover.
        internal void SetOpacity(float opacity)
        {
            opacity = Math.Clamp(opacity, 0, 1);
            if (opacity == _opacity) return;
            if (_fade == null)
            {
                _scene._composition.CreateEffectGroup(out _fade).CheckError();
                _visual.SetEffect(_fade).CheckError();
            }
            _fade.SetOpacity(opacity).CheckError();
            _opacity = opacity;
            _scene._dirty = true;
        }

        internal bool IsGlyphBase { get; }
        internal Matrix3x2 Transform => _matrix;

        internal Tile(HighlightScene scene, int width, int height, bool glyphBase = false, bool artwork = false)
        {
            _parent = artwork ? scene._root : scene._lyrics;
            IsGlyphBase = glyphBase;
            _scene = scene;
            _width = width;
            _height = height;
            try
            {
                scene._composition.CreateVisual(out var visual).CheckError();
                _visual = visual;
                scene._composition.CreateSurface((uint)width, (uint)height, Format.R16G16B16A16_Float,
                    AlphaMode.Premultiplied, out _surface).CheckError();
                _visual.SetContent(_surface).CheckError();
                // Put all coverage below additive surfaces, including light
                // allocated later as a syllable begins.
                _parent.AddVisual(_visual, glyphBase, null!).CheckError();
            }
            catch
            {
                _surface?.Dispose();
                _visual?.Dispose();
                throw;
            }
        }

        internal void Move(Matrix3x2 matrix)
        {
            if (_matrix == matrix) return;
            _visual.SetTransform(matrix).CheckError();
            _matrix = matrix;
            _scene._dirty = true;
        }

        internal void Paint(Half[] rgba, bool artwork = false)
        {
            if (rgba.Length != 4 * _width * _height) throw new ArgumentException(nameof(rgba));
            using var region = _surface.BeginDraw<IDXGISurface>(null, out var point);
            try
            {
                // DirectComposition can place this update anywhere in a shared atlas.
                using var texture = region.QueryInterface<ID3D11Texture2D>();
                var box = new Box(point.X, point.Y, 0, point.X + _width, point.Y + _height, 1);
                _scene._context.UpdateSubresource<Half>(rgba, texture, 0, (uint)_width * 8, 0, box);
                _scene.VerifyUpload(this, texture, box, rgba, _width, _height, artwork);
            }
            catch
            {
                try { _surface.EndDraw(); } catch { }
                throw;
            }
            _surface.EndDraw().CheckError();
            _scene._dirty = true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _parent.RemoveVisual(_visual);
            _scene.VerifyRemoval(this);
            _scene._dirty = true;
            _fade?.Dispose();
            _visual.Dispose();
            _surface.Dispose();
        }
    }
}
