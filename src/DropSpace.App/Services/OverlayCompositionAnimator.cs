using System.Numerics;
using DropSpace.Core.Overlay;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace DropSpace.App.Services;

/// <summary>
/// Keeps opacity, content choreography, hover tint, and press feedback on compositor visuals
/// without allocating transient animations. Native geometry remains owned by OverlayWindow so the
/// OLE hit region stays exact and fail-closed.
/// </summary>
internal sealed class OverlayCompositionAnimator : IDisposable
{
    private readonly Visual _surface;
    private readonly Visual _compact;
    private readonly Visual _drag;
    private readonly Visual _expanded;
    private readonly Visual _content;
    private readonly Visual _interactionTint;
    private bool _reducedMotion;
    private double _contentIncomingOffsetDip;
    private float _hoverOpacity;
    private float _pressScale = 1;
    private bool _disposed;
    private float? _surfaceOpacity, _tintOpacity;
    private Pose _compactPose, _dragPose, _expandedPose, _contentPose;

    // Only cache properties this animator owns. XAML still controls Size,
    // which may change even when progress is unchanged.
    private struct Pose
    {
        internal float? Opacity, Scale;
        internal Vector3? Center, Translation;

        internal void SetCenter(Visual visual, Vector3 center)
        {
            if (Center == center) return;
            visual.CenterPoint = center;
            Center = center;
        }

        internal void SetScale(Visual visual, float scale)
        {
            if (Scale == scale) return;
            visual.Scale = new Vector3(scale, scale, 1);
            Scale = scale;
        }
    }

    private void ResetAppliedProperties()
    {
        _surfaceOpacity = _tintOpacity = null;
        _compactPose = _dragPose = _expandedPose = _contentPose = default;
    }


    public OverlayCompositionAnimator(
        FrameworkElement surface,
        FrameworkElement compact,
        FrameworkElement drag,
        FrameworkElement expanded,
        FrameworkElement content,
        FrameworkElement interactionTint)
    {
        _surface = ElementCompositionPreview.GetElementVisual(surface);
        _compact = ElementCompositionPreview.GetElementVisual(compact);
        _drag = ElementCompositionPreview.GetElementVisual(drag);
        _expanded = ElementCompositionPreview.GetElementVisual(expanded);
        _content = ElementCompositionPreview.GetElementVisual(content);
        _interactionTint = ElementCompositionPreview.GetElementVisual(interactionTint);
        ElementCompositionPreview.SetIsTranslationEnabled(compact, true);
        ElementCompositionPreview.SetIsTranslationEnabled(drag, true);
        ElementCompositionPreview.SetIsTranslationEnabled(expanded, true);
    }

    public void AnimateTo(
        OverlayMotionValues current,
        OverlayMotionValues target,
        ContentTransitionProfile profile,
        bool reducedMotion)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ResetAppliedProperties();
        _reducedMotion = reducedMotion;
        _contentIncomingOffsetDip = profile.IncomingOffsetDip;
        // A system-preference change can arrive while the pointer is still down.
        // Retire the old scale immediately instead of waiting for a release event.
        if (reducedMotion) ApplyPress(false, reducedMotion: true);
    }

    public void ApplyMotion(OverlayMotionValues values, TaskbarDockSlot? slot = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SetOpacity(_surface, ref _surfaceOpacity, values.Opacity);
        SetOpacity(_compact, ref _compactPose.Opacity, values.CompactContent);
        SetOpacity(_drag, ref _dragPose.Opacity, values.DragContent);
        SetOpacity(_expanded, ref _expandedPose.Opacity, values.ExpandedContent);
        ApplyContentPose(_compact, ref _compactPose, values.CompactContent, slot);
        ApplyContentPose(_drag, ref _dragPose, values.DragContent, slot);
        ApplyContentPose(_expanded, ref _expandedPose, values.ExpandedContent, slot);
        ApplyContentScale();
        SetOpacity(_interactionTint, ref _tintOpacity, _hoverOpacity);
    }

    private static void SetOpacity(Visual visual, ref float? applied, double progress)
    {
        var opacity = (float)Math.Clamp(progress, 0, 1);
        if (applied == opacity) return;
        visual.Opacity = opacity;
        applied = opacity;
    }

    private void ApplyContentScale()
    {
        // Press feedback follows the content center across layout changes.
        var size = _content.Size;
        _contentPose.SetCenter(_content, new Vector3(size.X / 2, size.Y / 2, 0));
        _contentPose.SetScale(_content, _pressScale);
    }

    private void ApplyContentPose(Visual visual, ref Pose applied, double progress, TaskbarDockSlot? slot)
    {
        var pose = OverlayContentPose.FromProgress(progress, _reducedMotion, _contentIncomingOffsetDip);
        var size = slot is { Centered: false, FromRight: false, FromBottom: false } ? default : visual.Size;
        var center = slot is { } anchor
            ? new Vector3(anchor.Centered ? size.X / 2 : anchor.FromRight ? size.X : 0, anchor.FromBottom ? size.Y : 0, 0)
            : new Vector3(size.X / 2, 0, 0);
        applied.SetCenter(visual, center);
        var offset = (float)pose.OffsetY;
        var translation = slot?.Edge switch
        {
            TaskbarEdge.Bottom => new Vector3(0, -offset, 0),
            TaskbarEdge.Left => new Vector3(offset, 0, 0),
            TaskbarEdge.Right => new Vector3(-offset, 0, 0),
            _ => new Vector3(0, offset, 0),
        };
        if (applied.Translation != translation)
        {
            visual.Properties.InsertVector3("Translation", translation);
            applied.Translation = translation;
        }
        applied.SetScale(visual, (float)pose.Scale);
    }

    public void SnapTo(OverlayMotionValues values)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ResetAppliedProperties();
        _contentIncomingOffsetDip = 0;
        _hoverOpacity = 0;
        _pressScale = 1;
        ApplyMotion(values);
    }

    public void ApplyHover(bool entered, bool reducedMotion)
    {
        if (_disposed) return;
        _hoverOpacity = entered ? 0.08f : 0;
        SetOpacity(_interactionTint, ref _tintOpacity, _hoverOpacity);
    }

    public void ApplyPress(bool pressed, bool reducedMotion)
    {
        if (_disposed) return;
        _pressScale = pressed && !reducedMotion ? (float)OverlayMotionTokens.PressScale : 1;
        ApplyContentScale();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
    }
}
