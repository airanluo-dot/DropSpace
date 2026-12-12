using Microsoft.UI.Xaml.Media;

namespace DropSpace.App.Views.Island;

/// <summary>Coalesces notification bursts into one frame and retains hidden-view invalidation.</summary>
internal sealed class MediaRenderQueue(Func<bool> canRender, Action render)
{
    private bool _dirty;
    private bool _queued;
    private EventHandler<object>? _handler;

    public void Request()
    {
        _dirty = true;
        if (_queued || !canRender()) return;
        _queued = true;
        _handler ??= CreateHandler();
        CompositionTarget.Rendering += _handler;
    }

    private EventHandler<object> CreateHandler()
    {
        EventHandler<object>? handler = null;
        handler = (_, _) =>
        {
            if (!_queued || !ReferenceEquals(handler, _handler)) return;
            CompositionTarget.Rendering -= handler;
            _queued = false;
            if (!canRender()) return;
            _dirty = false;
            render();
        };
        return handler;
    }

    /// <summary>Consumes current invalidation before a host reads its first-frame geometry.</summary>
    public void RenderPending()
    {
        Cancel();
        if (!_dirty) return;
        _dirty = false;
        render();
    }

    public void Cancel()
    {
        if (!_queued) return;
        CompositionTarget.Rendering -= _handler;
        _queued = false;
        // WinUI may already have copied this callback for the current frame. Only
        // a cancelled subscription needs a fresh identity on the next request.
        _handler = null;
    }
}
