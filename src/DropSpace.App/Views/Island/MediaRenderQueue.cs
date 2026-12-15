using DropSpace.Rendering;

namespace DropSpace.App.Views.Island;

/// <summary>Coalesces notification bursts into one frame and retains hidden-view invalidation.</summary>
internal sealed class MediaRenderQueue(Func<bool> canRender, Action render)
{
    private bool _dirty;
    private bool _queued;
    private Action? _handler;

    public void Request()
    {
        _dirty = true;
        if (_queued || !canRender()) return;
        _queued = true;
        _handler ??= CreateHandler();
        CompositionFrames.Tick += _handler;
    }

    private Action CreateHandler()
    {
        Action? handler = null;
        handler = () =>
        {
            if (!_queued || !ReferenceEquals(handler, _handler)) return;
            CompositionFrames.Tick -= handler;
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
        CompositionFrames.Tick -= _handler;
        _queued = false;
        // WinUI may already have copied this callback for the current frame. Only
        // a cancelled subscription needs a fresh identity on the next request.
        _handler = null;
    }
}
