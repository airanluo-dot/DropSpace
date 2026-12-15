using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;

namespace DropSpace.Rendering;

internal static class CaptureInterop
{
    [StructLayout(LayoutKind.Sequential)] internal struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] internal struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] internal struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] internal static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool ClientToScreen(nint window, ref Point point);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);
    [DllImport("d3d11.dll")] private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint device, out nint result);
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string text, int length, out nint value);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint value);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint name, in Guid iid, out nint factory);

    internal static IDirect3DDevice CreateCaptureDevice(ID3D11Device device)
    {
        using var dxgi = device.QueryInterface<IDXGIDevice>();
        Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var result));
        try { return WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(result); }
        finally { Marshal.Release(result); }
    }

    internal static unsafe GraphicsCaptureItem CreateMonitorItem(nint monitor)
    {
        const string name = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(name, name.Length, out var className));
        nint factory = 0, item = 0;
        try
        {
            var interopId = new Guid("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(className, in interopId, out factory));
            var itemId = new Guid("79c3f95b-31f7-4ec2-a464-632ef5d30760");
            var create = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)(*(nint**)factory)[4];
            Marshal.ThrowExceptionForHR(create(factory, monitor, &itemId, &item));
            return WinRT.MarshalInspectable<GraphicsCaptureItem>.FromAbi(item);
        }
        finally
        {
            if (item != 0) Marshal.Release(item);
            if (factory != 0) Marshal.Release(factory);
            WindowsDeleteString(className);
        }
    }

    private static readonly Guid PoolId = new("24eb6d22-1975-422e-82e7-780dbd8ddf24");
    private static readonly Guid ClosableId = new("30d5a829-7fa4-4026-83bb-d75bae4ea99e");
    private static readonly Guid SurfaceAccessId = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");
    private static readonly Guid TextureId = typeof(ID3D11Texture2D).GUID;

    // windows.graphics.capture.h: the pool and frame interfaces start with
    // IInspectable's six slots. Retain one owned frame reference across the
    // existing latest-frame handoff. The surface and texture never outlive it.
    internal sealed unsafe class FrameReader : IDisposable
    {
        private nint _pool;

        internal FrameReader(Direct3D11CaptureFramePool pool)
        {
            var pointer = WinRT.MarshalInspectable<Direct3D11CaptureFramePool>.FromManaged(pool);
            try { Marshal.ThrowExceptionForHR(Marshal.QueryInterface(pointer, in PoolId, out _pool)); }
            finally { Marshal.Release(pointer); }
        }

        internal FrameLease? TryGetNextFrame()
        {
            var pool = _pool;
            ObjectDisposedException.ThrowIf(pool == 0, this);
            nint frame = 0;
            var next = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)pool)[7];
            Marshal.ThrowExceptionForHR(next(pool, &frame));
            return frame == 0 ? null : new FrameLease(frame);
        }

        public void Dispose()
        {
            var pool = Interlocked.Exchange(ref _pool, 0);
            if (pool != 0) Marshal.Release(pool);
        }
    }

    internal sealed unsafe class FrameLease(nint frame) : IDisposable
    {
        private nint _frame = frame;
        internal nint Handle => _frame != 0 ? _frame : throw new ObjectDisposedException(nameof(FrameLease));

        internal TimeSpan SystemRelativeTime
        {
            get
            {
                var value = Handle;
                long ticks;
                var read = (delegate* unmanaged[Stdcall]<nint, long*, int>)(*(nint**)value)[7];
                Marshal.ThrowExceptionForHR(read(value, &ticks));
                return TimeSpan.FromTicks(ticks);
            }
        }

        internal Windows.Graphics.SizeInt32 ContentSize
        {
            get
            {
                var value = Handle;
                Windows.Graphics.SizeInt32 size;
                var read = (delegate* unmanaged[Stdcall]<nint, Windows.Graphics.SizeInt32*, int>)(*(nint**)value)[8];
                Marshal.ThrowExceptionForHR(read(value, &size));
                return size;
            }
        }

        public void Dispose()
        {
            var value = Interlocked.Exchange(ref _frame, 0);
            if (value == 0) return;
            nint closable = 0;
            try
            {
                // IClosable.Close returns the buffer to WGC before Release.
                // An already closed pool must not prevent retiring the rest of
                // the session, including restoration of capture visibility.
                var status = Marshal.QueryInterface(value, in ClosableId, out closable);
                if (status >= 0)
                {
                    var close = (delegate* unmanaged[Stdcall]<nint, int>)(*(nint**)closable)[6];
                    status = close(closable);
                }
                if (status < 0) System.Diagnostics.Trace.TraceWarning("WGC frame close failed (0x{0:X8}).", status);
            }
            finally
            {
                if (closable != 0) Marshal.Release(closable);
                Marshal.Release(value);
            }
        }
    }

    internal static unsafe ID3D11Texture2D GetTexture(FrameLease frame)
    {
        var capture = frame.Handle;
        nint surface = 0, access = 0, texture = 0;
        try
        {
            var getSurface = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(nint**)capture)[6];
            Marshal.ThrowExceptionForHR(getSurface(capture, &surface));
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(surface, in SurfaceAccessId, out access));
            var textureId = TextureId;
            var get = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)access)[3];
            Marshal.ThrowExceptionForHR(get(access, &textureId, &texture));
            var owned = new ID3D11Texture2D(texture);
            texture = 0;
            return owned;
        }
        finally
        {
            if (texture != 0) Marshal.Release(texture);
            if (access != 0) Marshal.Release(access);
            if (surface != 0) Marshal.Release(surface);
        }
    }
}
