using System.Numerics;
using System.Runtime.InteropServices;
using Lyricify.Backgrounds.AppleMusicInspired.Ios.WinUI;
using Microsoft.UI.Xaml.Controls;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace DropSpace.Rendering;

/// <summary>UI-thread-owned GPU crop, separable blur and refractive material. No CPU screen readback.</summary>
internal sealed class LiquidGlassRenderer : IDisposable
{
    private static readonly ShaderLibrary Shaders = new(
        "DropSpace.LiquidGlass", "DropSpace.LiquidGlass.hlsl", "LiquidGlass.hlsl");
    private readonly List<IDisposable> _owned = [];
    internal ID3D11Device Device { get; private set; } = null!;
    private ID3D11DeviceContext _context = null!;
    private SwapChainPanelPresenter _presenter = null!;
    private ID3D11VertexShader _vertex = null!;
    private ID3D11PixelShader _blur = null!, _glass = null!;
    private ID3D11Buffer _constants = null!;
    private ID3D11SamplerState _sampler = null!;
    private Texture? _crop, _horizontal, _vertical;
    private ID3D11RasterizerState _scissored = null!;
    private ID3D11Texture2D? _sampledFrame;
    private RawRect _sampledCrop, _copied, _blurred;
    private float _blurSigma;
    private bool _disposed;
    internal long PresentedFrames { get; private set; }
    internal nint DiagnosticSwapChainAddress => _presenter.DiagnosticSwapChainAddress;
    internal GlassRefreshMeasurement? Measurement { get; set; }
    [StructLayout(LayoutKind.Sequential)] private struct Constants { internal Vector4 Size, Shape, Optics, Crop, Lens; }

    internal LiquidGlassRenderer(SwapChainPanel panel)
    {
        try
        {
            D3D11.D3D11CreateDevice(nint.Zero, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_0], out ID3D11Device? created).CheckError();
            var device = created ?? throw new InvalidOperationException("D3D11 device creation returned no device.");
            Device = Own(device); _context = Own(device.ImmediateContext);
            _presenter = Own(new SwapChainPanelPresenter(panel, alphaMode: AlphaMode.Premultiplied));
            _presenter.Initialize(device);
            _vertex = Own(device.CreateVertexShader(Shaders.Vertex("VS")));
            _blur = Own(device.CreatePixelShader(Shaders.Pixel("Blur")));
            _glass = Own(device.CreatePixelShader(Shaders.Pixel("Glass")));
            _constants = Own(device.CreateBuffer(Marshal.SizeOf<Constants>(), BindFlags.ConstantBuffer,
                ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.None, 0));
            var rasterizer = RasterizerDescription.CullBack;
            rasterizer.MultisampleEnable = false;
            rasterizer.ScissorEnable = true;
            _scissored = Own(device.CreateRasterizerState(rasterizer));
            _sampler = Own(device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear,
                TextureAddressMode.Clamp, 0, 1, ComparisonFunction.Never, 0, float.MaxValue)));
        }
        catch { Dispose(); throw; }
    }

    private T Own<T>(T value) where T : IDisposable { _owned.Add(value); return value; }
    internal void CopyFrame(ID3D11Texture2D target, ID3D11Texture2D source) => _context.CopyResource(target, source);

    internal void Render(ID3D11Texture2D frame, int x, int y, GlassFrame shape, GlassOptions options,
        float panelScaleX, float panelScaleY) =>
        RenderCore(frame, x, y, shape, options, panelScaleX, panelScaleY, readBack: false);

    private byte[]? RenderCore(ID3D11Texture2D frame, int x, int y, GlassFrame shape, GlassOptions options,
        float panelScaleX, float panelScaleY, bool readBack, bool fullRegion = false)
    {
        var desc = frame.Description;
        var padding = (int)Math.Ceiling((options.Blur * 3 + 64) * shape.Dpi);
        var left = Math.Clamp(x - padding, 0, desc.Width - 1);
        var top = Math.Clamp(y - padding, 0, desc.Height - 1);
        var right = Math.Clamp(x + shape.Width + padding, left + 1, desc.Width);
        var bottom = Math.Clamp(y + shape.Height + padding, top + 1, desc.Height);
        var w = right - left; var h = bottom - top;
        // Each capture lease has its own managed texture wrapper. Never use
        // the native pointer as an identity: WGC recycles pool buffers.
        var crop = new RawRect(left, top, right, bottom);
        var (background, horizontal, vertical) = SamplingBounds(x - left, y - top, w, h, shape, options);
        if (fullRegion) background = new RawRect(0, 0, w, h);
        var sameSource = !readBack && ReferenceEquals(frame, _sampledFrame) && crop.Equals(_sampledCrop) &&
            Contains(_copied, background);
        if (!sameSource)
        {
            _sampledFrame = null;
            Ensure(ref _crop, w, h, renderTarget: false);
            _context.CopySubresourceRegion(_crop!.Image, 0, background.Left, background.Top, 0, frame, 0,
                new Vortice.Mathematics.Box(left + background.Left, top + background.Top, 0,
                    left + background.Right, top + background.Bottom, 1));
            _copied = background;
            Measurement?.CopiedRegion(background.Right - background.Left, background.Bottom - background.Top);
        }
        var constants = new Constants
        {
            Size = new(shape.Width, shape.Height, w, h),
            Shape = new(shape.TopRadius, shape.BottomRadius, shape.Dpi, options.Blur * shape.Dpi),
            Optics = new(options.Refraction / 100, options.Dispersion / 100, options.DarkOverlay / 100, options.BlackGradient ? (options.ReverseGradient ? -1 : 1) : 0),
            Crop = new(x - left, y - top, 1, 0),
            Lens = new(1 + (options.RefractionWidth / 100 - 1) * Math.Clamp(shape.ExpandedProgress, 0, 1), 0, 0, 0),
        };
        _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _context.VSSetShader(_vertex); _context.PSSetConstantBuffer(0, _constants); _context.PSSetSampler(0, _sampler);
        var source = _crop!;
        if (options.Blur > 0)
        {
            if (!sameSource || _vertical is null || _blurSigma != constants.Shape.W || !Contains(_blurred, vertical))
            {
                _sampledFrame = null;
                Ensure(ref _horizontal, w, h);
                Ensure(ref _vertical, w, h);
                // Keep the original viewport and interpolation. Only fragment
                // coverage changes. Diagnostics retain an unscissored reference.
                if (!fullRegion) _context.RSSetState(_scissored);
                try
                {
                    if (!fullRegion) _context.RSSetScissorRect(horizontal);
                    Pass(source, _horizontal!.Target!, w, h, _blur, constants);
                    constants.Crop.Z = 0; constants.Crop.W = 1;
                    if (!fullRegion) _context.RSSetScissorRect(vertical);
                    Pass(_horizontal, _vertical!.Target!, w, h, _blur, constants);
                }
                finally
                {
                    if (!fullRegion) _context.RSSetState(null);
                }
                _blurred = vertical;
                _blurSigma = constants.Shape.W;
            }
            // Keep the final material constants identical on a cache hit.
            constants.Crop.Z = 0; constants.Crop.W = 1;
            source = _vertical!;
        }
        else
        {
            ReleaseBlurTextures();
        }
        _sampledFrame = frame;
        _sampledCrop = crop;

        _presenter.EnsureSize(shape.Width, shape.Height, panelScaleX, panelScaleY);
        Pass(source, _presenter.RenderTarget, shape.Width, shape.Height, _glass, constants);
        _context.UnsetRenderTargets();
        // A diagnostic comparison must sample the completed output before the
        // flip advances buffer zero. Normal presentation never reads it back.
        var pixels = readBack ? ReadDiagnosticOutput() : null;
        var measuredAt = Measurement is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        _presenter.Present();
        if (measuredAt != 0) Measurement?.Present(measuredAt);
        Device.DeviceRemovedReason.CheckError();
        PresentedFrames++;
        return pixels;
    }

    private static bool Contains(RawRect outer, RawRect inner) =>
        outer.Left <= inner.Left && outer.Top <= inner.Top && outer.Right >= inner.Right && outer.Bottom >= inner.Bottom;

    private static (RawRect Background, RawRect Horizontal, RawRect Vertical) SamplingBounds(
        int x, int y, int width, int height, GlassFrame shape, GlassOptions options)
    {
        // LiquidGlass.hlsl: the unit refracted ray has -z >= eta = 1/1.46.
        // Thus .8 * |ray.xy / ray.z| <= 1.168. Round out to 1.25, include
        // the most displaced color channel and guard the linear filter footprint.
        var bevel = Math.Max(1f, Math.Min(20 * shape.Dpi, Math.Min(shape.Width, shape.Height) * .32f));
        var spread = 1 + Math.Abs(options.Dispersion / 200);
        var displacement = 1.25f * bevel * Math.Abs(options.Refraction / 100) * spread;
        // Each component of the normal points away from the center. Refraction
        // bends inward, so only displacement beyond half the extent on that
        // axis can leave the opposite side. Include three filter/rounding pixels.
        var inward = options.Refraction >= 0 && spread <= 2;
        int Margin(int extent) => 3 + (int)Math.Ceiling(Math.Max(0, displacement - (inward ? extent * .5f : 0)));
        var dx = Margin(shape.Width);
        var dy = Margin(shape.Height);
        var left = Math.Clamp(x - dx, 0, width - 1);
        var top = Math.Clamp(y - dy, 0, height - 1);
        var right = Math.Clamp(x + shape.Width + dx, left + 1, width);
        var bottom = Math.Clamp(y + shape.Height + dy, top + 1, height);
        var vertical = new RawRect(left, top, right, bottom);
        if (options.Blur <= 0) return (vertical, vertical, vertical);

        // Walk back through the two 25-tap passes. Each reaches at most
        // 12 * max(sigma/4, .25) pixels along its axis plus the linear filter.
        var reach = (int)Math.Ceiling(Math.Max(3f, 3 * options.Blur * shape.Dpi)) + 2;
        RawRect Extend(RawRect region, int padX, int padY) => new(
            Math.Max(0, region.Left - padX), Math.Max(0, region.Top - padY),
            Math.Min(width, region.Right + padX), Math.Min(height, region.Bottom + padY));
        var horizontal = Extend(vertical, 2, reach);
        return (Extend(horizontal, reach, 2), horizontal, vertical);
    }

    private void Pass(Texture source, ID3D11RenderTargetView target, int width, int height,
        ID3D11PixelShader shader, Constants constants)
    {
        _context.UpdateSubresource(in constants, _constants);
        _context.OMSetRenderTargets(target, null);
        _context.RSSetViewport(0, 0, width, height);
        _context.PSSetShader(shader); _context.PSSetShaderResource(0, source.Source);
        _context.Draw(3, 0);
        _context.PSUnsetShaderResource(0);
    }

    // Explicit diagnostic only. Compare the old full-copy path with direct region
    // sampling of exactly the same live source, including the final premultiplied alpha.
    internal object CompareSampling(ID3D11Texture2D frame, int x, int y, GlassFrame shape, GlassOptions options,
        float panelScaleX, float panelScaleY, bool compareWidth = false)
    {
        var description = frame.Description;
        description.BindFlags = BindFlags.None; description.MiscFlags = ResourceOptionFlags.None;
        using var fullCopy = Device.CreateTexture2D(description);
        CopyFrame(fullCopy, frame);
        var reference = RenderCore(fullCopy, x, y, shape, compareWidth ? options with { RefractionWidth = 100 } : options,
            panelScaleX, panelScaleY, readBack: true, fullRegion: true)!;
        // Never let pixels from the full reference mask an undersized sampling
        // region. This diagnostic gets independent intermediate textures.
        ReleaseSamplingTextures();
        var direct = RenderCore(frame, x, y, shape, options, panelScaleX, panelScaleY, readBack: true)!;
        var changedPixels = 0;
        for (var offset = 0; offset < direct.Length; offset += 4)
            if (!reference.AsSpan(offset, 4).SequenceEqual(direct.AsSpan(offset, 4))) changedPixels++;
        return new { identical = changedPixels == 0, changedPixels, comparedBytes = direct.Length,
            width = shape.Width, height = shape.Height, shape.ExpandedProgress,
            referenceWidth = compareWidth ? 100 : options.RefractionWidth, options };
    }

    private byte[] ReadDiagnosticOutput()
    {
        using var buffer = _presenter.GetDiagnosticBackBuffer();
        var description = buffer.Description;
        description.MiscFlags = ResourceOptionFlags.None;
        description.Usage = ResourceUsage.Staging; description.BindFlags = BindFlags.None;
        description.CPUAccessFlags = CpuAccessFlags.Read;
        using var staging = Device.CreateTexture2D(description);
        _context.CopyResource(staging, buffer);
        _context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None, out var mapped).CheckError();
        try
        {
            var stride = description.Width * 4;
            var bytes = new byte[stride * description.Height];
            for (var row = 0; row < description.Height; row++)
                Marshal.Copy(mapped.DataPointer + row * mapped.RowPitch, bytes, row * stride, stride);
            return bytes;
        }
        finally { _context.Unmap(staging, 0); }
    }

    private void Ensure(ref Texture? texture, int width, int height, bool renderTarget = true)
    {
        if (texture?.Width == width && texture.Height == height) return;
        var next = new Texture(Device, width, height, renderTarget);
        texture?.Dispose(); texture = next;
    }

    private sealed class Texture : IDisposable
    {
        internal ID3D11Texture2D Image { get; }
        internal ID3D11RenderTargetView? Target { get; }
        internal ID3D11ShaderResourceView Source { get; } = null!;
        internal int Width { get; }
        internal int Height { get; }
        internal Texture(ID3D11Device device, int width, int height, bool renderTarget)
        {
            Width = width; Height = height;
            Image = device.CreateTexture2D(new Texture2DDescription
            {
                Width = width, Height = height, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource | (renderTarget ? BindFlags.RenderTarget : BindFlags.None),
            });
            try
            {
                if (renderTarget) Target = device.CreateRenderTargetView(Image);
                Source = device.CreateShaderResourceView(Image);
            }
            catch { Dispose(); throw; }
        }
        public void Dispose() { Source?.Dispose(); Target?.Dispose(); Image.Dispose(); }
    }

    // Only device-independent bytecode survives hiding the island. A failed compile can retry.
    private void ReleaseBlurTextures()
    {
        _vertical?.Dispose();
        _horizontal?.Dispose();
        _vertical = _horizontal = null;
    }

    private void ReleaseSamplingTextures()
    {
        ReleaseBlurTextures();
        _crop?.Dispose();
        _crop = null;
        _sampledFrame = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _context?.ClearState();
        ReleaseSamplingTextures();
        for (var i = _owned.Count - 1; i >= 0; i--) _owned[i].Dispose();
        _owned.Clear();
    }
}
