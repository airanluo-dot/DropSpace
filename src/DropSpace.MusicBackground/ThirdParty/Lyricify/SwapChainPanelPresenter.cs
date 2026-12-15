// Derived from Lyricify Backgrounds by XY Wang / contributors, Apache-2.0.
// Pinned upstream: cbef8a667c02a01707c78c7e76dc67d65cf161ed.
// DropSpace modifications are documented in UPSTREAM.md; see LICENSE.txt.
using Microsoft.UI.Xaml.Controls;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Format = Vortice.DXGI.Format;

namespace Lyricify.Backgrounds.AppleMusicInspired.Ios.WinUI;

internal sealed class SwapChainPanelPresenter : IDisposable
{
    private static readonly Guid NativeInterfaceId =
        new("63aad0b8-7c24-40ff-85a8-640d944cc325");

    private readonly SwapChainPanel panel;
    private readonly Action? firstFramePresented;
    private readonly AlphaMode alphaMode;
    private ID3D11Device? device;
    private IntPtr panelReference;
    private IntPtr panelNative;
    private IDXGISwapChain1? swapChain;
    private ID3D11RenderTargetView? renderTarget;
    private Matrix3x2? appliedTransform;
    internal int Width { get; private set; }
    internal int Height { get; private set; }
    internal ID3D11RenderTargetView RenderTarget =>
        renderTarget ?? throw new InvalidOperationException("The swap chain has no drawable back buffer.");
    private bool firstFrameRaised;
    private readonly PresentParameters partialFrame = new() { DirtyRectangles = new Vortice.RawRect[1] };

    internal nint DiagnosticSwapChainAddress => swapChain?.NativePointer ?? 0;

    public SwapChainPanelPresenter(
        SwapChainPanel panel,
        Action? firstFramePresented = null,
        AlphaMode alphaMode = AlphaMode.Ignore)
    {
        this.panel = panel ?? throw new ArgumentNullException(nameof(panel));
        this.firstFramePresented = firstFramePresented;
        this.alphaMode = alphaMode;
        AttachNativePanel();
    }

    public void Initialize(ID3D11Device value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (device?.NativePointer == value.NativePointer) return;
        ReleaseSwapChain();
        device = value;
    }

    public void EnsureSize(int pixelWidth, int pixelHeight, float scaleX, float scaleY)
    {
        pixelWidth = Math.Max(1, pixelWidth);
        pixelHeight = Math.Max(1, pixelHeight);
        if (device == null) throw new InvalidOperationException("Presenter is not initialized.");
        if (swapChain == null)
        {
            using IDXGIDevice dxgiDevice = device.QueryInterface<IDXGIDevice>();
            using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
            using IDXGIFactory2 factory = adapter.GetParent<IDXGIFactory2>();
            var description = new SwapChainDescription1(
                pixelWidth,
                pixelHeight,
                Format.B8G8R8A8_UNorm,
                false,
                Usage.RenderTargetOutput,
                2,
                Scaling.Stretch,
                SwapEffect.FlipSequential,
                alphaMode,
                SwapChainFlags.None);
            swapChain = factory.CreateSwapChainForComposition(device, description, null);
            SetSwapChain(swapChain.NativePointer);
        }
        else if (Width != pixelWidth || Height != pixelHeight)
        {
            // Both renderers unbind the target before Present. The view owns
            // the final buffer reference and must be released before resize.
            ReleaseTarget();
            swapChain.ResizeBuffers(
                2,
                pixelWidth,
                pixelHeight,
                Format.B8G8R8A8_UNorm,
                SwapChainFlags.None).CheckError();
        }

        Width = pixelWidth;
        Height = pixelHeight;
        if (renderTarget is null)
        {
            // D3D11 tracks back buffer zero across flip-model presents. Rebind
            // this view for each final pass, retaining it only until resize.
            using var buffer = swapChain.GetBuffer<ID3D11Texture2D>(0);
            renderTarget = device.CreateRenderTargetView(buffer);
        }

        var transform = Matrix3x2.CreateScale(
            1f / Math.Max(0.001f, scaleX),
            1f / Math.Max(0.001f, scaleY));
        if (appliedTransform == transform) return;
        using var swapChain2 = swapChain.QueryInterface<IDXGISwapChain2>();
        SetMatrixTransform(swapChain2.NativePointer, transform);
        appliedTransform = transform;
    }

    // Caller owns the temporary texture reference and must read it before Present.
    internal ID3D11Texture2D GetDiagnosticBackBuffer() =>
        swapChain?.GetBuffer<ID3D11Texture2D>(0) ?? throw new InvalidOperationException("No swap chain.");

    public void Present(bool replacePending = false, Vortice.RawRect? damage = null)
    {
        if (swapChain == null) return;
        // A newly sized Island supersedes the previous outline. DWM still
        // composites at vblank. Neither the chain nor this call allows tearing.
        var interval = replacePending ? 0 : 1;
        if (damage is { } rect)
        {
            partialFrame.DirtyRectangles[0] = rect;
            swapChain.Present(interval, PresentFlags.None, partialFrame).CheckError();
        }
        else swapChain.Present(interval, PresentFlags.None).CheckError();
        if (firstFrameRaised) return;
        firstFrameRaised = true;
        firstFramePresented?.Invoke();
    }

    private void AttachNativePanel()
    {
        panelReference = WinRT.MarshalInspectable<SwapChainPanel>.FromManaged(panel);
        Guid iid = NativeInterfaceId;
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(panelReference, in iid, out panelNative));
        }
        catch
        {
            Marshal.Release(panelReference);
            panelReference = IntPtr.Zero;
            throw;
        }
    }

    private unsafe void SetSwapChain(IntPtr value)
    {
        void** vtable = *(void***)panelNative;
        var setSwapChain = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)vtable[3];
        Marshal.ThrowExceptionForHR(setSwapChain(panelNative, value));
    }

    private static unsafe void SetMatrixTransform(IntPtr swapChain2, Matrix3x2 value)
    {
        // IDXGISwapChain2::SetMatrixTransform is vtable slot 34. Vortice 3.2
        // exposes IDXGISwapChain2 but does not wrap this method.
        void** vtable = *(void***)swapChain2;
        var setMatrixTransform =
            (delegate* unmanaged[Stdcall]<IntPtr, Matrix3x2*, int>)vtable[34];
        Marshal.ThrowExceptionForHR(setMatrixTransform(swapChain2, &value));
    }

    public void Dispose()
    {
        try { ReleaseSwapChain(); }
        finally
        {
            if (panelNative != IntPtr.Zero)
            {
                Marshal.Release(panelNative);
                panelNative = IntPtr.Zero;
            }
            if (panelReference != IntPtr.Zero)
            {
                Marshal.Release(panelReference);
                panelReference = IntPtr.Zero;
            }
        }
    }

    private void ReleaseTarget()
    {
        renderTarget?.Dispose();
        renderTarget = null;
        appliedTransform = null;
    }

    private void ReleaseSwapChain()
    {
        ReleaseTarget();
        try
        {
            if (panelNative != IntPtr.Zero && swapChain != null) SetSwapChain(IntPtr.Zero);
        }
        finally
        {
            swapChain?.Dispose();
            swapChain = null;
            device = null;
            Width = 0;
            Height = 0;
            firstFrameRaised = false;
        }
    }
}
