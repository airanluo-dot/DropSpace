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
    private ID3D11DeviceContext1 _context = null!;
    private SwapChainPanelPresenter _presenter = null!;
    private ID3D11VertexShader _vertex = null!;
    private ID3D11PixelShader _blur = null!, _blurExact = null!, _glass = null!;
    private ID3D11Buffer _horizontalConstants = null!, _verticalConstants = null!;
    private Constants _uploadedConstants;
    private ID3D11SamplerState _sampler = null!;
    private Texture? _crop, _horizontal, _vertical, _previous;
    private ID3D11Predicate _changed = null!;
    private ID3D11PixelShader _compare = null!;
    private ID3D11ComputeShader _checkStable = null!;
    private ID3D11Texture2D _flag = null!, _flagRead = null!;
    private ID3D11UnorderedAccessView _flagTarget = null!;
    private bool _flagIsCurrent;
    private ID3D11RasterizerState _scissored = null!;
    private ID3D11Texture2D? _sampledFrame;
    private RawRect _sampledCrop, _copied, _blurred, _pendingBlur;
    private float _blurSigma;
    private GlassFrame _presentedShape;
    private (int X, int Y, float ScaleX, float ScaleY, GlassOptions Options) _presentedSource;
    private readonly AutoResetEvent _completion = new(false);
    private IDXGIDevice2 _notificationDevice = null!;
    private RegisteredWaitHandle? _completionWait;
    private bool _checking, _superseded, _compared;
    private long _nextComparison;
    private int _continuousChanges;
    private bool _shareBlur;
    private bool _disposed;
    internal long PresentedFrames { get; private set; }
    internal nint DiagnosticSwapChainAddress => _presenter.DiagnosticSwapChainAddress;
    internal GlassRefreshMeasurement? Measurement { get; set; }
    [StructLayout(LayoutKind.Sequential)]
    private record struct Constants(Vector4 Size, Vector4 Shape, Vector4 Optics, Vector4 Crop, Vector4 Lens, Vector4 TextureScale, Vector4 SampleBounds);

    internal LiquidGlassRenderer(SwapChainPanel panel, Action<bool> onCompared)
    {
        try
        {
            D3D11.D3D11CreateDevice(nint.Zero, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_0], out ID3D11Device? created).CheckError();
            var device = created ?? throw new InvalidOperationException("D3D11 device creation returned no device.");
            Device = Own(device);
            using var immediate = device.ImmediateContext;
            _context = Own(immediate.QueryInterface<ID3D11DeviceContext1>());
            _notificationDevice = Own(device.QueryInterface<IDXGIDevice2>());
            var queue = panel.DispatcherQueue;
            Microsoft.UI.Dispatching.DispatcherQueueHandler complete = () =>
            {
                if (_disposed || !_checking) return;
                _checking = false;
                if (_superseded) return;
                bool changed;
                try { changed = !RepeatedCapture(); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    // This completion runs outside Render's exception boundary.
                    // A failed query cannot authorize reuse. Retry through the
                    // ordinary presentation path so device loss retires safely.
                    System.Diagnostics.Trace.TraceWarning("Glass comparison failed: {0}", error.Message);
                    changed = true;
                }
                if (changed) UseDirectDraws();
                else { _blurred = _pendingBlur; _continuousChanges = 0; }
                onCompared(changed);
            };
            _completionWait = ThreadPool.RegisterWaitForSingleObject(_completion, (_, _) =>
            {
                if (Volatile.Read(ref _disposed)) return;
                try { queue.TryEnqueue(complete); }
                catch (Exception error) when (error is ObjectDisposedException or COMException)
                {
                    // A completion can already be in flight when the dispatcher closes.
                    System.Diagnostics.Trace.TraceWarning("Glass dispatcher retired: {0}", error.Message);
                }
            }, null, Timeout.Infinite, false);
            _presenter = Own(new SwapChainPanelPresenter(panel, alphaMode: AlphaMode.Premultiplied));
            _presenter.Initialize(device);
            _vertex = Own(device.CreateVertexShader(Shaders.Vertex("VS")));
            _blur = Own(device.CreatePixelShader(Shaders.Pixel("Blur")));
            _blurExact = Own(device.CreatePixelShader(Shaders.Pixel("BlurExact")));
            _glass = Own(device.CreatePixelShader(Shaders.Pixel("Glass")));
            _compare = Own(device.CreatePixelShader(Shaders.Pixel("Changed")));
            _checkStable = Own(device.CreateComputeShader(Shaders.Compute("CheckStable")));
            var flagDescription = new Texture2DDescription
            {
                Width = 1, Height = 1, MipLevels = 1, ArraySize = 1, Format = Format.R32_UInt,
                SampleDescription = new(1, 0), Usage = ResourceUsage.Default, BindFlags = BindFlags.UnorderedAccess,
            };
            _flag = Own(device.CreateTexture2D(flagDescription));
            _flagTarget = Own(device.CreateUnorderedAccessView(_flag));
            flagDescription.Usage = ResourceUsage.Staging;
            flagDescription.BindFlags = BindFlags.None;
            flagDescription.CPUAccessFlags = CpuAccessFlags.Read;
            _flagRead = Own(device.CreateTexture2D(flagDescription));
            _changed = Own(device.CreatePredicate(new QueryDescription(QueryType.OcclusionPredicate)));
            ID3D11Buffer ConstantBuffer() => Own(device.CreateBuffer(Marshal.SizeOf<Constants>(), BindFlags.ConstantBuffer,
                ResourceUsage.Default, CpuAccessFlags.None, ResourceOptionFlags.None, 0));
            _horizontalConstants = ConstantBuffer();
            _verticalConstants = ConstantBuffer();
            var rasterizer = RasterizerDescription.CullBack;
            rasterizer.MultisampleEnable = false;
            rasterizer.ScissorEnable = true;
            _scissored = Own(device.CreateRasterizerState(rasterizer));
            _sampler = Own(device.CreateSamplerState(new SamplerDescription(Filter.MinMagMipLinear,
                TextureAddressMode.Clamp, 0, 1, ComparisonFunction.Never, 0, float.MaxValue)));
        }
        catch { Dispose(); throw; }
    }

    // Back off the equality test only. A sustained movie always gets a
    // direct draw for each new image. Start with a short window for isolated
    // changes and bound it by wall time even on a low-rate capture session.
    private void UseDirectDraws()
    {
        var window = (System.Diagnostics.Stopwatch.Frequency / 16L) << _continuousChanges;
        _nextComparison = System.Diagnostics.Stopwatch.GetTimestamp() + window;
        if (_continuousChanges < 3) _continuousChanges++;
    }

    private bool RepeatedCapture() => TryReadChange(out var result) && result == 0;

    private bool TryReadChange(out int result)
    {
        if (!_flagIsCurrent) return _context.GetData(_changed, AsyncGetDataFlags.DoNotFlush, out result);
        result = 1;
        var status = _context.Map(_flagRead, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.DoNotWait, out var mapped);
        const int DxgiErrorWasStillDrawing = unchecked((int)0x887A000A);
        if (status.Code == DxgiErrorWasStillDrawing) return false;
        status.CheckError();
        try { result = Marshal.ReadInt32(mapped.DataPointer); }
        finally { _context.Unmap(_flagRead, 0); }
        return true;
    }

    // A stationary surface needs only a single result bit. This path
    // neither maps the captured image nor waits for a drawing command.
    private void CompareInputs(Texture current, Texture previous, RawRect rect)
    {
        _context.ClearUnorderedAccessView(_flagTarget, default(Vortice.Mathematics.Int4));
        _context.CSSetConstantBuffer(0, _horizontalConstants);
        _context.CSSetShader(_checkStable);
        _context.CSSetShaderResource(0, current.Source);
        _context.CSSetShaderResource(1, previous.Source);
        _context.CSSetUnorderedAccessView(0, _flagTarget, -1);
        _context.Dispatch((rect.Right - rect.Left + 15) / 16, (rect.Bottom - rect.Top + 15) / 16, 1);
        _context.CSUnsetUnorderedAccessView(0, -1);
        _context.CSUnsetShaderResource(0);
        _context.CSUnsetShaderResource(1);
        _context.CopyResource(_flagRead, _flag);
    }

    private T Own<T>(T value) where T : IDisposable { _owned.Add(value); return value; }
    internal void CopyFrame(ID3D11Texture2D target, ID3D11Texture2D source) => _context.CopyResource(target, source);

    internal void Render(ID3D11Texture2D frame, int x, int y, GlassFrame shape, GlassOptions options,
        float panelScaleX, float panelScaleY) =>
        RenderCore(frame, x, y, shape, options, panelScaleX, panelScaleY, readBack: false);

    private byte[]? RenderCore(ID3D11Texture2D frame, int x, int y, GlassFrame shape, GlassOptions options,
        float panelScaleX, float panelScaleY, bool readBack, bool fullRegion = false)
    {
        if (_checking) _superseded = true;
        var desc = frame.Description;
        var padding = (int)Math.Ceiling((options.Blur * 3 + 64) * shape.Dpi);
        // For an unchanged desktop the entire morph needs just one blur.
        // Work in the stationary panel's pixel domain and move only the
        // final lens over that image. Bound this optimization to ordinary
        // panels and rays contained in the original 64 DIP padding.
        if (_nextComparison != 0 && System.Diagnostics.Stopwatch.GetTimestamp() >= _nextComparison)
            _nextComparison = 0;
        if (!shape.Morphing) _shareBlur = false;
        else if (!_presentedShape.Morphing) _shareBlur = _nextComparison == 0 || ReferenceEquals(frame, _sampledFrame);
        var shared = _shareBlur && !readBack &&
            (long)shape.HostWidth * shape.HostHeight <= 1_500_000 &&
            Math.Abs(options.Refraction / 100) * (1 + Math.Abs(options.Dispersion / 200)) * 25 <= 60;
        var originX = shared ? x - shape.Left : x;
        var originY = shared ? y - shape.Top : y;
        var left = Math.Clamp(originX - padding, 0, desc.Width - 1);
        var top = Math.Clamp(originY - padding, 0, desc.Height - 1);
        var right = Math.Clamp(originX + (shared ? shape.HostWidth : shape.Width) + padding, left + 1, desc.Width);
        var bottom = Math.Clamp(originY + (shared ? shape.HostHeight : shape.Height) + padding, top + 1, desc.Height);
        // Keep the exact padded extent as the sampler's UV denominator.
        var w = right - left; var h = bottom - top;
        // Each capture lease has its own managed texture wrapper. Never use
        // the native pointer as an identity: WGC recycles pool buffers.
        var crop = new RawRect(left, top, right, bottom);
        var domain = shared ? shape with { Width = shape.HostWidth, Height = shape.HostHeight } : shape;
        var (background, horizontal, vertical) = SamplingBounds(originX - left, originY - top, w, h, domain, options, shared);
        if (fullRegion) background = new RawRect(0, 0, w, h);
        var sameSource = !readBack && ReferenceEquals(frame, _sampledFrame) && SameBounds(crop, _sampledCrop) &&
            Contains(_copied, background);
        // Only allocate the portion reachable by the two scissored passes.
        // Rounding the viewport itself moves high-contrast sub-texels. A power
        // of two backing extent instead makes the UV rescale a binary shift.
        // A stationary lens can use unscaled UVs on a resident exact texture.
        var sourceState = (x, y, panelScaleX, panelScaleY, options);
        var stationary = !readBack && _presentedShape == shape && sourceState == _presentedSource &&
            shape.ExpandedProgress is 0 or 1;
        var exact = stationary || fullRegion || shared;
        var textureWidth = sameSource ? _crop!.Width : exact ? w :
            (int)BitOperations.RoundUpToPowerOf2((uint)background.Right);
        var textureHeight = sameSource ? _crop!.Height : exact ? h :
            (int)BitOperations.RoundUpToPowerOf2((uint)background.Bottom);
        var compare = !readBack && !sameSource && _sampledFrame is not null && _vertical is not null &&
            _vertical.Width == textureWidth && _vertical.Height == textureHeight &&
            _blurSigma == options.Blur * shape.Dpi && options.Blur > 0 && SameBounds(_blurred, vertical) &&
            SameBounds(_sampledCrop, crop) && SameBounds(background, _copied);
        // Continuous motion behind the lens should take the original direct
        // path. Back off only the duplicate test, never a capture or a draw.
        if (_checking || _nextComparison != 0) compare = false;
        if (compare && _compared)
        {
            var completed = TryReadChange(out int result);
            if (completed && result != 0)
            {
                UseDirectDraws();
                _shareBlur = false;
                compare = false;
            }
            else if (!completed && !shared) compare = false;
        }
        var quiet = compare && _compared && _presentedShape == shape && sourceState == _presentedSource;
        _compared = compare;
        if (compare) (_previous, _crop) = (_crop, _previous);
        if (!sameSource)
        {
            _sampledFrame = null;
            Ensure(ref _crop, textureWidth, textureHeight, renderTarget: false);
            _context.CopySubresourceRegion(_crop!.Image, 0, background.Left, background.Top, 0, frame, 0,
                new Vortice.Mathematics.Box(left + background.Left, top + background.Top, 0,
                    left + background.Right, top + background.Bottom, 1));
            _copied = background;
            Measurement?.CopiedRegion(background.Right - background.Left, background.Bottom - background.Top);
        }
        var constants = new Constants
        {
            Size = new(shape.Width, shape.Height, w, h),
            SampleBounds = new(background.Left, background.Top, background.Right, background.Bottom),
            TextureScale = new((float)w / textureWidth, (float)h / textureHeight,
                (w - .5f) / textureWidth, (h - .5f) / textureHeight),
            Shape = new(shape.TopRadius, shape.BottomRadius, shape.Dpi, options.Blur * shape.Dpi),
            Optics = new(options.Refraction / 100, options.Dispersion / 100, options.DarkOverlay / 100, options.BlackGradient ? (options.ReverseGradient ? -1 : 1) : 0),
            Crop = new(x - left, y - top, 1, 0),
            Lens = new(1 + (options.RefractionWidth / 100 - 1) * Math.Clamp(shape.ExpandedProgress, 0, 1), 0, 0, 0),
        };
        // WGC can replace the image at display cadence without changing a
        // single coordinate. The blur directions use independent buffers so
        // none of the passes has to overwrite constants still in flight.
        if (_uploadedConstants != constants)
        {
            _context.UpdateSubresource(in constants, _horizontalConstants);
            var verticalParameters = constants with { Crop = new(x - left, y - top, 0, 1) };
            _context.UpdateSubresource(in verticalParameters, _verticalConstants);
            _uploadedConstants = constants;
        }
        _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _context.VSSetShader(_vertex);
        _context.PSSetSampler(0, _sampler);
        var source = _crop!;
        if (options.Blur > 0)
        {
            if (!sameSource || _vertical is null || _blurSigma != constants.Shape.W || !Contains(_blurred, vertical))
            {
                _sampledFrame = null;
                Ensure(ref _horizontal, textureWidth, textureHeight);
                Ensure(ref _vertical, textureWidth, textureHeight);
                // Keep the original viewport and interpolation. Only fragment
                // coverage changes. Diagnostics retain an unscissored reference.
                if (!fullRegion) _context.RSSetState(_scissored);
                try
                {
                    _context.PSSetConstantBuffer(0, _horizontalConstants);
                    if (compare)
                    {
                        // WGC reports changes outside the Island, including its
                        // own excluded surface. Only an exact comparison of every
                        // input texel can reuse the previous two-pass blur.
                        _flagIsCurrent = !shared;
                        if (_flagIsCurrent) CompareInputs(source, _previous!, background);
                        else
                        {
                            _context.RSSetScissorRect(background);
                            _context.PSSetShaderResource(1, _previous!.Source);
                            _context.Begin(_changed);
                            Pass(source, _horizontal!.Target!, w, h, _compare);
                            _context.End(_changed);
                            _context.PSUnsetShaderResource(1);
                        }
                        if (quiet)
                        {
                            // Retain the new input but invalidate reuse until
                            // equality is confirmed. A superseding render or a
                            // positive result computes both passes immediately.
                            _pendingBlur = vertical;
                            _blurred = default;
                            _sampledFrame = frame;
                            _sampledCrop = crop;
                            _superseded = false;
                            _checking = true;
                            _context.UnsetRenderTargets();
                            _notificationDevice.EnqueueSetEvent(_completion.SafeWaitHandle.DangerousGetHandle());
                            return null;
                        }
                        // A changing silhouette always needs a new final pass.
                        // Keep the decision about the two blur passes on the GPU.
                        if (shared) _context.SetPredication(_changed, false);
                    }
                    var blur = w == textureWidth && h == textureHeight ? _blurExact : _blur;
                    if (!fullRegion) _context.RSSetScissorRect(horizontal);
                    Pass(source, _horizontal!.Target!, w, h, blur);
                    _context.PSSetConstantBuffer(0, _verticalConstants);
                    if (!fullRegion) _context.RSSetScissorRect(vertical);
                    Pass(_horizontal, _vertical!.Target!, w, h, blur);
                }
                finally
                {
                    if (shared && compare) _context.SetPredication(null, false);
                    if (!fullRegion) _context.RSSetState(null);
                }
                _blurred = vertical;
                _blurSigma = constants.Shape.W;
            }
            source = _vertical!;
        }
        else
        {
            ReleaseBlurTextures();
        }
        _sampledFrame = frame;
        _sampledCrop = crop;

        // One swap-chain pixel per client pixel. The viewport and source move
        // together; a compositor commit cannot relocate an older glass sample.
        // SetSourceSize would instead stretch a small source to the full buffer.
        var moving = _presentedShape != shape;
        _presenter.EnsureSize(shape.HostWidth, shape.HostHeight, panelScaleX, panelScaleY);
        RawRect? damage = null;
        var full = shape.Width == shape.HostWidth && shape.Height == shape.HostHeight;
        if (!full && (_presentedShape.HostWidth != shape.HostWidth || _presentedShape.HostHeight != shape.HostHeight))
        {
            _context.ClearRenderTargetView(_presenter.RenderTarget, default);
        }
        else if (!full)
        {
            // Supply every pixel in the union, including the part just uncovered.
            // The glass shader writes transparent corners, so expansion and
            // steady frames do not need a clear or a full-host compositor copy.
            var prior = _presentedShape;
            var area = new RawRect(Math.Min(shape.Left, prior.Left), Math.Min(shape.Top, prior.Top),
                Math.Max(shape.Left + shape.Width, prior.Left + prior.Width),
                Math.Max(shape.Top + shape.Height, prior.Top + prior.Height));
            if (area.Left != shape.Left || area.Top != shape.Top ||
                area.Right != shape.Left + shape.Width || area.Bottom != shape.Top + shape.Height)
            {
                Span<RawRect> exposed = stackalloc RawRect[1] { area };
                _context.ClearView(_presenter.RenderTarget, default, exposed);
            }
            damage = area;
        }
        _context.PSSetConstantBuffer(0, options.Blur > 0 ? _verticalConstants : _horizontalConstants);
        Pass(source, _presenter.RenderTarget, shape.Width, shape.Height, _glass, shape.Left, shape.Top);
        _context.UnsetRenderTargets();
        // A diagnostic comparison must sample the completed output before the
        // flip advances buffer zero. Normal presentation never reads it back.
        var pixels = readBack ? ReadDiagnosticOutput(shape) : null;
        var measuredAt = Measurement is null ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
        _presenter.Present(replacePending: moving && !readBack, damage);
        _presentedShape = shape;
        _presentedSource = sourceState;
        if (measuredAt != 0) Measurement?.Present(measuredAt);
        Device.DeviceRemovedReason.CheckError();
        PresentedFrames++;
        return pixels;
    }

    // Vortice's RawRect uses ValueType.Equals. Comparing these hot rectangles
    // field by field avoids boxing both sides for each live capture.
    private static bool SameBounds(RawRect a, RawRect b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    private static bool Contains(RawRect outer, RawRect inner) =>
        outer.Left <= inner.Left && outer.Top <= inner.Top && outer.Right >= inner.Right && outer.Bottom >= inner.Bottom;

    private static (RawRect Background, RawRect Horizontal, RawRect Vertical) SamplingBounds(
        int x, int y, int width, int height, GlassFrame shape, GlassOptions options, bool shared)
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
        // For a shared domain, bound every intermediate silhouette. The
        // bevel grows at .32 times the short side, then caps at 20 DIPs.
        // The largest possible overreach is at the cap or at zero.
        int Margin(int extent)
        {
            var bounded = shared ? Math.Min(extent, 20 * shape.Dpi / .32f) : extent;
            return 3 + (int)Math.Ceiling(Math.Max(0, displacement - (inward ? bounded * .5f : 0)));
        }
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
        ID3D11PixelShader shader, int left = 0, int top = 0)
    {
        _context.OMSetRenderTargets(target, null);
        _context.RSSetViewport(left, top, width, height);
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

    private byte[] ReadDiagnosticOutput(GlassFrame shape)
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
            var stride = shape.Width * 4;
            var bytes = new byte[stride * shape.Height];
            for (var row = 0; row < shape.Height; row++)
                Marshal.Copy(mapped.DataPointer + (row + shape.Top) * mapped.RowPitch + 4 * shape.Left, bytes, row * stride, stride);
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
        _previous?.Dispose();
        _previous = _crop = null;
        _sampledFrame = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        Volatile.Write(ref _disposed, true);
        _completionWait?.Unregister(null);
        _completionWait = null;
        _context?.ClearState();
        ReleaseSamplingTextures();
        for (var i = _owned.Count - 1; i >= 0; i--) _owned[i].Dispose();
        _owned.Clear();
        _completion.Dispose();
    }
}
