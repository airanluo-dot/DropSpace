using DropSpace.App.Services;
using DropSpace.Core.Compatibility;
using DropSpace.Core.Models;
using DropSpace.Core.Overlay;
using Microsoft.UI.Xaml;
using Windows.Foundation;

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
        _taskbarAnchor = TaskbarPlacementEnabled ? _measuredSlot : null;
    }

    private void SetPlacement(OverlayResolvedPlacement placement)
    {
        var before = _resolvedPlacement.Anchor;
        var anchor = placement.Anchor;
        _resolvedPlacement = placement;
        _compositionAnimator.Anchor = anchor;
        if (before?.Centered != anchor?.Centered || before?.FromRight != anchor?.FromRight ||
            before?.FromBottom != anchor?.FromBottom)
        {
            // Align the XAML layout itself, not a centered surface plus a
            // width-dependent translation that may arrive one frame later.
            var horizontal = anchor is not { Centered: false } side ? HorizontalAlignment.Center :
                side.FromRight ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            var vertical = anchor is { FromBottom: true } ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            Surface.HorizontalAlignment = CompactPanel.HorizontalContentAlignment = horizontal;
            Surface.VerticalAlignment = vertical;
            CompactPanel.VerticalContentAlignment = anchor.HasValue ? vertical : VerticalAlignment.Center;
            Surface.RenderTransformOrigin = new Point(
                horizontal == HorizontalAlignment.Center ? .5 : horizontal == HorizontalAlignment.Right ? 1 : 0,
                !anchor.HasValue ? .5 : vertical == VerticalAlignment.Bottom ? 1 : 0);
        }
        if (_glow.DockEdge != ExpansionEdge) ApplyDockEdge();
    }

    private TaskbarEdge ExpansionEdge => _taskbarAnchor?.Edge ??
        (_resolvedPlacement.Anchor is { FromBottom: true } ? TaskbarEdge.Bottom : TaskbarEdge.Top);

    private void ApplyDockEdge()
    {
        var edge = ExpansionEdge;
        _glow.DockEdge = edge;
        _compositionAnimator.Edge = edge;
        (CollapseChevron.SymbolKey, FileChevron.SymbolKey) = edge switch
        {
            TaskbarEdge.Bottom => ("chevron.down", "chevron.up"),
            TaskbarEdge.Left => ("chevron.left", "chevron.right"),
            TaskbarEdge.Right => ("chevron.right", "chevron.left"),
            _ => ("chevron.up", "chevron.down"),
        };
    }

    private OverlayResolvedPlacement ResolvePresentationPlacement(FileDragWakeMode wakeMode,
        OverlayMonitorPlacement placement)
    {
        if (_taskbarAnchor is not { } slot) return ResolvePlacement(wakeMode, placement);
        var width = ToPixels(HostWidth);
        var height = ToPixels(HostHeight);
        var x = slot.Centered ? width / 2 : slot.FromRight ? width : 0;
        var y = slot.FromBottom ? height : 0;
        return new(slot.AnchorX - x, slot.AnchorY - y, 0, false)
        {
            Anchor = new(x, y, width, height, slot.Centered, slot.FromRight, slot.FromBottom),
        };
    }

    private OverlayFrameGeometry ProjectFrame(OverlayMotionValues values) =>
        OverlayFrameGeometry.Create(values, HostWidth, _monitor.Scale, _resolvedPlacement.Anchor);

    private OverlayRegionSignature CurrentSurfaceRegion() =>
        ProjectFrame(ProjectMotionToHostSurface(_motion.Current.ProjectToSafeRange())).Region;
}
