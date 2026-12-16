using DropSpace.App.Services;
using DropSpace.Core.Compatibility;
using DropSpace.Core.Models;
using DropSpace.Core.Overlay;

namespace DropSpace.App;

public sealed partial class OverlayWindow
{
    internal TaskbarLayoutSnapshot? TaskbarLayout { get; private set; }
    private TaskbarDockSlot? _measuredSlot;

    private TaskbarLayoutSnapshot? _unconfirmedOccupancy;

    internal bool UpdateTaskbarLayout(TaskbarLayoutSnapshot layout)
    {
        if (TaskbarLayout is { } previous)
        {
            if (layout == previous || layout.IsInconclusiveAfter(previous))
            {
                _unconfirmedOccupancy = null;
                return false;
            }
            // Explorer can insert temporary controls under the taskbar HWND.
            // Only a stable change of occupants displaces an established slot.
            if (previous.ControlsMeasured && layout.ControlsMeasured && previous.Monitor == layout.Monitor &&
                previous.Edge == layout.Edge && previous.Band == layout.Band &&
                previous.ButtonsLeftAligned == layout.ButtonsLeftAligned && previous.Slots != layout.Slots &&
                _unconfirmedOccupancy != layout)
            {
                _unconfirmedOccupancy = layout;
                return false;
            }
        }
        _unconfirmedOccupancy = null;
        TaskbarLayout = layout;
        _lastResolvedLayout = null;
        return true;
    }

    private TaskbarLayoutSnapshot? _lastResolvedLayout;
    private bool _centerPreference;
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
        ? slot.Centered ? Math.Max(1, 2 * Math.Min(slot.AnchorX - _monitor.EffectiveWorkLeft, _monitor.EffectiveWorkLeft + _monitor.EffectiveWorkWidth - slot.AnchorX))
            : slot.FromRight ? slot.AnchorX - _monitor.EffectiveWorkLeft
            : _monitor.EffectiveWorkLeft + _monitor.EffectiveWorkWidth - slot.AnchorX
        : _monitor.EffectiveWorkWidth;

    private int AvailableContentHeightPixels => _taskbarAnchor is { } slot
        ? slot.FromBottom ? slot.AnchorY - _monitor.EffectiveWorkTop
            : _monitor.EffectiveWorkTop + _monitor.EffectiveWorkHeight - slot.AnchorY
        : _monitor.EffectiveWorkHeight;

    private int AvailableCompactWidthPixels => _taskbarAnchor?.AvailableWidthPixels ?? _monitor.EffectiveWorkWidth;
    private int AvailableCompactHeightPixels => _taskbarAnchor?.CompactHeightPixels ?? (FloatingVertical
        ? Math.Max(1, _monitor.EffectiveWorkHeight - ToPixels(OverlayPlacementPolicy.DynamicIslandTopGapDips + OverlayPlacementPolicy.HostBottomMarginDips))
        : _monitor.EffectiveWorkHeight);

    private bool TaskbarPlacementEnabled => !_placementEditActive &&
        WindowsCompatibilityPolicy.IsWindows11OrLater(_operatingSystemBuild) &&
        _mediaViewModel.Settings.IslandAppearance.TaskbarLeft;

    // Read the monitor's slot before measuring any presentation. No content or
    // interaction state participates in selecting the screen-space corner.
    private void RefreshTaskbarAnchor()
    {
        var center = _mediaViewModel.Settings.IslandAppearance.CenterOnLeftAlignedTaskbar;
        if (TaskbarLayout is { } layout && (!ReferenceEquals(layout, _lastResolvedLayout) || _centerPreference != center))
        {
            _measuredSlot = layout.GetDockSlot(_measuredSlot, center);
            _lastResolvedLayout = layout;
            _centerPreference = center;
        }
        SetTaskbarAnchor(TaskbarPlacementEnabled ? _measuredSlot : null);
    }

    private void SetTaskbarAnchor(TaskbarDockSlot? anchor)
    {
        var previousEdge = _taskbarAnchor?.Edge;
        _taskbarAnchor = anchor;
        if (previousEdge != anchor?.Edge) ApplyDockEdge();
    }

    private void ApplyDockEdge()
    {
        // Floating placements grow down from their top edge. ReverseAlong only
        // changes which end of a taskbar slot is fixed, never its inward normal.
        var edge = _taskbarAnchor?.Edge ?? TaskbarEdge.Top;
        _glow.DockEdge = edge;
        (CollapseChevron.SymbolKey, FileChevron.SymbolKey) = edge switch
        {
            TaskbarEdge.Bottom => ("chevron.down", "chevron.up"),
            TaskbarEdge.Left => ("chevron.left", "chevron.right"),
            TaskbarEdge.Right => ("chevron.right", "chevron.left"),
            _ => ("chevron.up", "chevron.down"),
        };
    }

    private OverlayResolvedPlacement ResolvePresentationPlacement(FileDragWakeMode wakeMode,
        OverlayMonitorPlacement placement) =>
        _taskbarAnchor is { } slot
            ? new(slot.AnchorX - (slot.Centered ? ToPixels(HostWidth) / 2 : slot.FromRight ? ToPixels(HostWidth) : 0),
                slot.AnchorY - (slot.FromBottom ? ToPixels(HostHeight) : 0), 0, false)
            : ResolvePlacement(wakeMode, placement);

    private OverlayFrameGeometry ProjectFrame(OverlayMotionValues values) =>
        _taskbarAnchor is { } slot
            ? OverlayFrameGeometry.CreateAnchored(values, HostWidth, _monitor.Scale,
                slot.AnchorX - _resolvedPlacement.HostLeftPixels, slot.AnchorY - _resolvedPlacement.HostTopPixels,
                slot.FromRight, slot.FromBottom, slot.Centered)
            : OverlayFrameGeometry.Create(values, HostWidth, _monitor.Scale);

    private OverlayRegionSignature CurrentSurfaceRegion() =>
        ProjectFrame(ProjectMotionToHostSurface(_motion.Current.ProjectToSafeRange())).Region;
}
