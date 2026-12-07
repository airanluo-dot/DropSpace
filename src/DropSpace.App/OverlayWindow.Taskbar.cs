using DropSpace.App.Services;
using DropSpace.Core.Compatibility;
using DropSpace.Core.Models;
using DropSpace.Core.Overlay;

namespace DropSpace.App;

public sealed partial class OverlayWindow
{
    internal TaskbarLayoutSnapshot? TaskbarLayout { get; set; }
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
        ? _monitor.EffectiveWorkLeft + _monitor.EffectiveWorkWidth - slot.LeftPixels
        : _monitor.EffectiveWorkWidth;

    private int AvailableContentHeightPixels => _taskbarAnchor is { } slot
        ? slot.BottomPixels - _monitor.EffectiveWorkTop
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
        _taskbarAnchor = TaskbarPlacementEnabled ? TaskbarLayout?.GetDockSlot() : null;
    }

    private OverlayResolvedPlacement ResolvePresentationPlacement(FileDragWakeMode wakeMode,
        OverlayMonitorPlacement placement) =>
        _taskbarAnchor is { } slot
            ? new(slot.LeftPixels, slot.BottomPixels - ToPixels(HostHeight), 0, false)
            : ResolvePlacement(wakeMode, placement);

    private OverlayFrameGeometry ProjectFrame(OverlayMotionValues values) =>
        _taskbarAnchor is { } slot
            ? OverlayFrameGeometry.CreateBottomLeft(values, HostWidth, _monitor.Scale,
                slot.BottomPixels - _resolvedPlacement.HostTopPixels)
            : OverlayFrameGeometry.Create(values, HostWidth, _monitor.Scale);

    private OverlayRegionSignature CurrentSurfaceRegion() =>
        ProjectFrame(ProjectMotionToHostSurface(_motion.Current.ProjectToSafeRange())).Region;
}
