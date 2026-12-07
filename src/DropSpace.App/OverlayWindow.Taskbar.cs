using DropSpace.App.Services;
using DropSpace.Core.Compatibility;
using DropSpace.Core.Models;
using DropSpace.Core.Overlay;

namespace DropSpace.App;

public sealed partial class OverlayWindow
{
    internal TaskbarLayoutSnapshot? TaskbarLayout { get; private set; }
    private TaskbarDockSlot? _measuredSlot;

    internal bool UpdateTaskbarLayout(TaskbarLayoutSnapshot layout)
    {
        if (TaskbarLayout is { } previous && (layout == previous || layout.IsInconclusiveAfter(previous)))
            return false;
        TaskbarLayout = layout;
        _measuredSlot = layout.GetDockSlot(_measuredSlot);
        return true;
    }

    private TaskbarDockSlot? _taskbarAnchor;

    private OverlayRegionSignature? _directDropBounds;
    internal bool DirectSurfaceDragActive
    {
        set
        {
            if (!value)
                _directDropBounds = null;
            else if (_directDropBounds is null && _taskbarAnchor.HasValue &&
                     _nativeRegionController.LastApplied is { IsEmpty: false } body)
                _directDropBounds = body;
        }
    }

    private int AvailableContentWidthPixels => _taskbarAnchor is { } slot
        ? slot.FromRight ? slot.AnchorX - _monitor.EffectiveWorkLeft
            : _monitor.EffectiveWorkLeft + _monitor.EffectiveWorkWidth - slot.AnchorX
        : _monitor.EffectiveWorkWidth;

    private int AvailableContentHeightPixels => _taskbarAnchor is { } slot
        ? slot.FromBottom ? slot.AnchorY - _monitor.EffectiveWorkTop
            : _monitor.EffectiveWorkTop + _monitor.EffectiveWorkHeight - slot.AnchorY
        : _monitor.EffectiveWorkHeight;

    private int AvailableCompactWidthPixels => _taskbarAnchor?.AvailableWidthPixels ?? _monitor.EffectiveWorkWidth;
    private int AvailableCompactHeightPixels => _taskbarAnchor?.CompactHeightPixels ?? _monitor.EffectiveWorkHeight;

    private bool TaskbarPlacementEnabled => !_placementEditActive &&
        WindowsCompatibilityPolicy.IsWindows11OrLater(_operatingSystemBuild) &&
        _mediaViewModel.Settings.IslandAppearance.TaskbarLeft;

    // Read the monitor's slot before measuring any presentation. No content or
    // interaction state participates in selecting the screen-space corner.
    private void RefreshTaskbarAnchor()
    {
        _taskbarAnchor = TaskbarPlacementEnabled ? _measuredSlot : null;
    }

    private OverlayResolvedPlacement ResolvePresentationPlacement(FileDragWakeMode wakeMode,
        OverlayMonitorPlacement placement) =>
        _taskbarAnchor is { } slot
            ? new(slot.AnchorX - (slot.FromRight ? ToPixels(HostWidth) : 0),
                slot.AnchorY - (slot.FromBottom ? ToPixels(HostHeight) : 0), 0, false)
            : ResolvePlacement(wakeMode, placement);

    private OverlayFrameGeometry ProjectFrame(OverlayMotionValues values) =>
        _taskbarAnchor is { } slot
            ? OverlayFrameGeometry.CreateAnchored(values, HostWidth, _monitor.Scale,
                slot.AnchorX - _resolvedPlacement.HostLeftPixels, slot.AnchorY - _resolvedPlacement.HostTopPixels,
                slot.FromRight, slot.FromBottom)
            : OverlayFrameGeometry.Create(values, HostWidth, _monitor.Scale);

    private OverlayRegionSignature CurrentSurfaceRegion() =>
        ProjectFrame(ProjectMotionToHostSurface(_motion.Current.ProjectToSafeRange())).Region;
}
