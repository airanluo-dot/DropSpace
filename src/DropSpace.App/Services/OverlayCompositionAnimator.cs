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
    private Vector3KeyFrameAnimation? _release;
    private ScalarKeyFrameAnimation? _hoverFade;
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
        _reducedMotion = reducedMotion;
        _contentIncomingOffsetDip = profile.IncomingOffsetDip;
        // A system-preference change can arrive while the pointer is still down.
        // Retire the old scale immediately instead of waiting for a release event.
        if (reducedMotion || target.CompactContent == 0)
        {
            ApplyPress(false, reducedMotion);
            ApplyHover(false, reducedMotion);
        }
    }

    public OverlayFrameAnchor? Anchor { get; set; }
    public TaskbarEdge Edge { get; set; } = TaskbarEdge.Top;

    public void ApplyMotion(OverlayMotionValues values)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        SetOpacity(_surface, ref _surfaceOpacity, values.Opacity);
        // Concentrate legibility on one layer. Derive the overlap from the live
        // channels, never from a direction or a restarted animation clock.
        var compact = values.CompactContent;
        var drag = values.DragContent;
        var expanded = values.ExpandedContent;
        SetOpacity(_compact, ref _compactPose.Opacity, ContentOpacity(compact, drag + expanded));
        SetOpacity(_drag, ref _dragPose.Opacity, ContentOpacity(drag, compact + expanded));
        SetOpacity(_expanded, ref _expandedPose.Opacity, ContentOpacity(expanded, compact + drag));
        ApplyContentPose(_compact, ref _compactPose, values.CompactContent);
        ApplyContentPose(_drag, ref _dragPose, values.DragContent);
        ApplyContentPose(_expanded, ref _expandedPose, values.ExpandedContent);
        ApplyContentScale();
        SetOpacity(_interactionTint, ref _tintOpacity, _hoverOpacity);
    }

    private double ContentOpacity(double progress, double others)
    {
        if (_reducedMotion || others <= 0) return progress;
        // At a 50:50 handoff each layer contributes 12.5% instead of two
        // equally dark layers of moving text. A lone reveal is unaffected.
        var weight = 1 - Math.Clamp(others, 0, 1);
        return progress * weight * weight;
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
        // A capsule press belongs to the outgoing compact layer. Its release
        // must never keep scaling a newly revealed list, lyric, or widget.
        var size = _content.Size;
        var center = new Vector3(size.X / 2, size.Y / 2, 0);
        if (Anchor is { } pin)
        {
            if (Edge is TaskbarEdge.Left or TaskbarEdge.Right) center.Y = pin.FromBottom ? size.Y : 0;
            else if (!pin.Centered) center.X = pin.FromRight ? size.X : 0;
        }
        _contentPose.SetCenter(_content, center);
        _contentPose.SetScale(_content, _pressScale);
    }

    private void ApplyContentPose(Visual visual, ref Pose applied, double progress)
    {
        var slot = Anchor;
        var pose = OverlayContentPose.FromProgress(progress, _reducedMotion, _contentIncomingOffsetDip);
        var size = slot is { Centered: false, FromRight: false, FromBottom: false } ? default : visual.Size;
        var center = slot is { } anchor
            ? new Vector3(anchor.Centered ? size.X / 2 : anchor.FromRight ? size.X : 0, anchor.FromBottom ? size.Y : 0, 0)
            : new Vector3(size.X / 2, 0, 0);
        applied.SetCenter(visual, center);
        var offset = (float)pose.OffsetY;
        var translation = Edge switch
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
        if (_release is not null) _content.StopAnimation("Scale");
        if (_hoverFade is not null) _interactionTint.StopAnimation("Opacity");
        _hoverOpacity = 0;
        _pressScale = 1;
        ApplyMotion(values);
    }

    public void ApplyHover(bool entered, bool reducedMotion)
    {
        if (_disposed) return;
        var to = entered ? .08f : 0;
        if (!reducedMotion && _hoverOpacity == to) return;
        _hoverOpacity = to;
        if (!entered && !reducedMotion)
        {
            if (_hoverFade is null)
            {
                _hoverFade = _interactionTint.Compositor.CreateScalarKeyFrameAnimation();
                _hoverFade.InsertKeyFrame(1, 0);
                _hoverFade.Duration = TimeSpan.FromMilliseconds(OverlayMotionTokens.FasterMilliseconds);
            }
            _tintOpacity = 0;
            _interactionTint.StartAnimation("Opacity", _hoverFade);
            return;
        }
        if (_hoverFade is not null) _interactionTint.StopAnimation("Opacity");
        _tintOpacity = null;
        SetOpacity(_interactionTint, ref _tintOpacity, to);
    }

    public void ApplyPress(bool pressed, bool reducedMotion)
    {
        if (_disposed) return;
        var to = pressed && !reducedMotion ? (float)OverlayMotionTokens.PressScale : 1;
        if (!reducedMotion && _pressScale == to) return;
        _pressScale = to;
        if (!pressed && !reducedMotion)
        {
            _release ??= ButtonFeedback.Return(_content.Compositor);
            // The compositor owns the return. A new press takes ownership in
            // the same pointer event, with no completion callback to race it.
            _contentPose.Scale = 1;
            _content.StartAnimation("Scale", _release);
            return;
        }
        if (_release is not null) _content.StopAnimation("Scale");
        _contentPose.Scale = null;
        ApplyContentScale();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _release?.Dispose();
        _hoverFade?.Dispose();
    }
}
