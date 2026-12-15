using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Microsoft.UI.Xaml.Media;

namespace DropSpace.Rendering;

/// <summary>
/// One UI-thread Rendering subscription for consumers that only need a tick.
/// Subscribe and unsubscribe on the owning UI thread. Discarding the native
/// event arguments at the boundary avoids a tracked WinRT object per refresh.
/// </summary>
public static class CompositionFrames
{
    [ThreadStatic] private static FrameHandler? _active;

    public static event Action Tick
    {
        add
        {
            if (value is null) return;
            if (_active is { } current) { current.Listeners += value; return; }
            var next = new FrameHandler { Listeners = value };
            next.Start();
            _active = next;
        }
        remove
        {
            if (_active is not { } current) return;
            current.Listeners -= value;
            if (current.Listeners is not null) return;
            // An event already copied by WinUI can still arrive. Leave
            // this handler empty and give any new subscription its own sink.
            _active = null;
            current.Stop();
        }
    }
}

// Windows.Foundation.EventHandler<IInspectable>. Invoke receives sender
// and args for this call only. Neither is projected, stored or released.
[GeneratedComInterface, Guid("c50898f6-c536-5f47-8583-8b2c2438a13b")]
internal partial interface IFrameHandler
{
    void Invoke(nint sender, nint args);
}

[GeneratedComClass]
internal sealed partial class FrameHandler : IFrameHandler
{
    // Microsoft.UI.Xaml.winmd, ICompositionTargetStatics. Rendering is
    // the first add/remove pair after the six IInspectable slots.
    private static readonly Guid StaticsId = new("12a4be6f-6db1-5165-b622-d57ab782745b");
    private WinRT.IObjectReference? _statics;
    private long _token;
    internal Action? Listeners;

    public void Invoke(nint sender, nint args) => Listeners?.Invoke();
    private void ProjectedTick(object? sender, object args) => Listeners?.Invoke();

    internal unsafe void Start()
    {
        try
        {
            _statics = WinRT.ActivationFactory.Get("Microsoft.UI.Xaml.Media.CompositionTarget", StaticsId);
            var instance = _statics.ThisPtr;
            var add = (delegate* unmanaged[Stdcall]<nint, void*, long*, int>)(*(nint**)instance)[6];
            var handler = ComInterfaceMarshaller<IFrameHandler>.ConvertToUnmanaged(this);
            try
            {
                long token;
                Marshal.ThrowExceptionForHR(add(instance, handler, &token));
                _token = token;
            }
            finally { ComInterfaceMarshaller<IFrameHandler>.Free(handler); }
        }
        catch (Exception error) when (error is COMException or InvalidCastException or NotSupportedException)
        {
            _statics?.Dispose();
            _statics = null;
            System.Diagnostics.Trace.TraceWarning("Using projected rendering event: {0}", error.Message);
            CompositionTarget.Rendering += ProjectedTick;
        }
    }

    internal unsafe void Stop()
    {
        if (_statics is null) { CompositionTarget.Rendering -= ProjectedTick; return; }
        using var statics = _statics;
        _statics = null;
        var instance = statics.ThisPtr;
        var remove = (delegate* unmanaged[Stdcall]<nint, long, int>)(*(nint**)instance)[7];
        Marshal.ThrowExceptionForHR(remove(instance, _token));
    }
}
