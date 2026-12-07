using DropSpace.App.Services;
using DropSpace.Core.Compatibility;
using DropSpace.Core.Models;
using DropSpace.Core.Overlay;

namespace DropSpace.App;

public sealed partial class OverlayWindow
{
    // The service samples Explorer off the UI thread. Geometry and input use the
    // same immutable snapshot throughout a frame, including during spring reversals.
    internal TaskbarLayoutSnapshot? TaskbarLayout { get; set; }
    internal bool ClassicTopEdgeDragActive { get; set; }
    private OverlayRegionSignature? _directDropBounds;
    internal bool DirectSurfaceDragActive
    {
        set
        {
            if (!value)
                _directDropBounds = null;
            else if (_directDropBounds is null && _taskbarAnchor.HasValue &&
                     _nativeRegionController.LastApplied is { IsEmpty: false } body)
                _directDropBounds = body with
                {
                    LeftPixels = _positionedHostLeftPixels + body.LeftPixels,
                    TopPixels = _positionedHostTopPixels + body.TopPixels,
                };
        }
    }

    private TaskbarFrameAnchor? _taskbarAnchor;
    private (int Width, int Height) _dockedCompactSize;
    private int AvailableContentHeightPixels =>
        !ClassicTopEdgeDragActive && !_placementEditActive && _mediaViewModel.Settings.IslandAppearance.TaskbarLeft &&
        TaskbarLayout is { } layout
            ? Math.Clamp(layout.TaskbarTopPixels - _monitor.EffectiveWorkTop, 1, _monitor.EffectiveWorkHeight)
            : _monitor.EffectiveWorkHeight;

    private OverlayResolvedPlacement ResolvePresentationPlacement(FileDragWakeMode wakeMode,
        OverlayMonitorPlacement placement, OverlayState state)
    {
        _taskbarAnchor = null;
        if (!WindowsCompatibilityPolicy.IsWindows11OrLater(_operatingSystemBuild) || !_mediaViewModel.Settings.IslandAppearance.TaskbarLeft)
        {
            _dockedCompactSize = default;
            return ResolvePlacement(wakeMode, placement);
        }
        if (ClassicTopEdgeDragActive)
            return ResolvePlacement(wakeMode, new OverlayMonitorPlacement(OverlayPlacementMode.Automatic, 0, 0));

        // Keep the compact origin through an expansion, even when changing
        // pages changes which content the coordinator would show on collapse.
        if (_dockedCompactSize.Width == 0 || state == OverlayState.Compact)
            _dockedCompactSize = (ToPixels(_compactSurface.Width), ToPixels(_compactSurface.Height));
        var layout = TaskbarLayout ?? TaskbarLayoutSnapshot.Fallback(_monitor);
        var slot = layout.GetAnchor(_dockedCompactSize.Width, _dockedCompactSize.Height);
        var right = _monitor.EffectiveWorkLeft + _monitor.EffectiveWorkWidth;
        var anchor = new TaskbarFrameAnchor(slot.LeftPixels, slot.BottomPixels,
            slot.SlotRightPixels, layout.TaskbarTopPixels, right, _dockedCompactSize.Width);
        if (_directDropBounds is { } dropBounds)
        {
            // Moving a live OLE target out from under the pointer would deliver a
            // premature DragLeave. Grow from the rectangle the pointer actually entered.
            var bottom = dropBounds.TopPixels + dropBounds.HeightPixels;
            anchor = new TaskbarFrameAnchor(dropBounds.LeftPixels, bottom, right, bottom, right);
        }
        _taskbarAnchor = anchor;
        var hostLeft = Math.Min(anchor.LeftPixels, right - ToPixels(HostWidth));
        return new(Math.Max(_monitor.EffectiveWorkLeft, hostLeft),
            anchor.BottomPixels - ToPixels(HostHeight), 0, false);
    }

    private OverlayFrameGeometry ProjectFrame(OverlayMotionValues values)
    {
        if (_taskbarAnchor is not { } anchor)
            return OverlayFrameGeometry.Create(values, HostWidth, _monitor.Scale);

        var pixelWidth = ToPixels(values.Width * Math.Min(values.DropTargetScale, 1));
        var (left, bottom) = anchor.Resolve(pixelWidth, values.ExpandedContent, values.DragContent);
        return OverlayFrameGeometry.CreateBottomLeft(values, HostWidth, _monitor.Scale,
            (int)Math.Round(bottom) - _resolvedPlacement.HostTopPixels,
            (int)Math.Round(left) - _resolvedPlacement.HostLeftPixels);
    }

    private OverlayRegionSignature CurrentSurfaceRegion() =>
        ProjectFrame(ProjectMotionToHostSurface(_motion.Current.ProjectToSafeRange())).Region;
}
