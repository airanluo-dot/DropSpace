using DropSpace.Core.Models;

namespace DropSpace.Core.Overlay;

/// <summary>
/// Defines one DPI-aware visual anchor for every overlay state. The default leaves
/// a small gap within the monitor work area; no system share-tray offset is reserved.
/// </summary>
public static class OverlayPlacementPolicy
{
    public const double HostWidthDips = 600;
    public const double MaximumSurfaceWidthDips = 560;
    public const double DynamicIslandTopGapDips = 18;
    public const double MaximumSurfaceHeightDips = 340;
    public const double HostBottomMarginDips = 16;
    public const double MinimumHostHeightDips =
        DynamicIslandTopGapDips +
        MaximumSurfaceHeightDips + HostBottomMarginDips;

    public static double GetMinimumHostHeightDips(double monitorScale, double contentScale = 1)
    {
        if (!double.IsFinite(monitorScale) || monitorScale <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(monitorScale));
        }

        return DynamicIslandTopGapDips +
               MaximumSurfaceHeightDips * NormalizeContentScale(contentScale) +
               HostBottomMarginDips;
    }

    public static double GetTopOffsetDips(
        FileDragWakeMode wakeMode,
        double monitorScale)
    {
        if (!double.IsFinite(monitorScale) || monitorScale <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(monitorScale));
        }

        return DynamicIslandTopGapDips;
    }

    /// <summary>
    /// Position a still-invisible body at its resolved anchor before animating size
    /// and opacity. The generic Hidden pose has no monitor or custom-position context.
    /// A visible reversal retains its current pose and spring continuity.
    /// </summary>
    public static OverlayMotionValues AnchorInvisibleSurface(
        OverlayMotionValues current,
        OverlayResolvedPlacement placement) =>
        current.Opacity <= 0.001
            ? current with { TopOffset = placement.SurfaceTopOffsetDips }
            : current;

    public static double FitContentScale(int workWidthPixels, int workHeightPixels,
        double monitorScale, double widthDips, double heightDips, double requestedScale)
    {
        if (workWidthPixels <= 0 || workHeightPixels <= 0 || !double.IsFinite(monitorScale) || monitorScale <= 0 ||
            !double.IsFinite(widthDips) || widthDips <= 0 || !double.IsFinite(heightDips) || heightDips <= 0)
            throw new ArgumentOutOfRangeException(nameof(workWidthPixels));
        var requested = double.IsFinite(requestedScale) ? Math.Clamp(requestedScale, 0.01, 2) : 1;
        var availableWidth = Math.Max(1, workWidthPixels / monitorScale - DynamicIslandTopGapDips * 2);
        var availableHeight = Math.Max(1, workHeightPixels / monitorScale - DynamicIslandTopGapDips - HostBottomMarginDips);
        return Math.Min(requested, Math.Min(availableWidth / widthDips, availableHeight / heightDips));
    }

    public static OverlayResolvedPlacement Resolve(
        OverlayPlacementRequest request,
        OverlayMonitorPlacement placement)
    {
        if (!double.IsFinite(request.Scale) || request.Scale <= 0 ||
            request.WorkWidthPixels <= 0 || request.WorkHeightPixels <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request));
        }

        ArgumentNullException.ThrowIfNull(placement);
        var contentScale = NormalizeContentScale(request.ContentScale);
        var hostWidth = request.HostWidthDips > 0 ? request.HostWidthDips : HostWidthDips * contentScale;

        if (placement.Mode != OverlayPlacementMode.Custom)
        {
            var width = ToPixels(hostWidth, request.Scale);
            return new OverlayResolvedPlacement(
                request.WorkLeftPixels + (request.WorkWidthPixels - width) / 2,
                request.WorkTopPixels,
                GetTopOffsetDips(request.WakeMode, request.Scale),
                false);
        }

        // A saved point identifies the center of the top edge of the
        // collapsed island. Only its footprint limits the placement gesture.
        var workWidth = request.WorkWidthPixels;
        var workHeight = request.WorkHeightPixels;
        var hostPixels = Math.Clamp(ToPixels(hostWidth, request.Scale), 1, workWidth);
        var hostHeight = Math.Clamp(ToPixels(request.HostHeightDips > 0 ? request.HostHeightDips :
            GetMinimumHostHeightDips(request.Scale, contentScale), request.Scale), 1, workHeight);
        var compactWidth = Math.Clamp(ToPixels(request.SurfaceWidthDips > 0 ? request.SurfaceWidthDips :
            Island.IslandGeometry.EmptyCompact.Width * contentScale, request.Scale), 1, hostPixels);
        var compactHeight = Math.Clamp(ToPixels(request.SurfaceHeightDips > 0 ? request.SurfaceHeightDips :
            Island.IslandGeometry.EmptyCompact.Height * contentScale, request.Scale), 1, hostHeight);
        var expandedWidth = Math.Clamp(ToPixels(request.ExpandedWidthDips > 0 ? request.ExpandedWidthDips :
            MaximumSurfaceWidthDips * contentScale, request.Scale), 1, hostPixels);
        var expandedHeight = Math.Clamp(ToPixels(request.ExpandedHeightDips > 0 ? request.ExpandedHeightDips :
            MaximumSurfaceHeightDips * contentScale, request.Scale), 1, hostHeight);

        var requestedLeft = placement.X * request.Scale - compactWidth / 2d;
        var requestedTop = placement.Y * request.Scale;
        var left = (int)Math.Round(Math.Clamp(requestedLeft, 0, workWidth - compactWidth));
        var top = (int)Math.Round(Math.Clamp(requestedTop, 0, workHeight - compactHeight));
        var center = left + compactWidth / 2;
        // Choose the pivot once, before the first spring frame. If neither
        // direction fits (small work area), the final projection slides only
        // as far as necessary to keep the body on this monitor.
        var normalLeft = center - expandedWidth / 2;
        var centered = normalLeft >= 0 && normalLeft + expandedWidth <= workWidth;
        var right = normalLeft + expandedWidth > workWidth;
        var bottom = top + expandedHeight > workHeight;
        var x = centered ? center : right ? left + compactWidth : left;
        var y = bottom ? top + compactHeight : top;
        var hostLeft = Math.Clamp(x - (centered ? hostPixels / 2 : right ? hostPixels : 0), 0, workWidth - hostPixels);
        var hostTop = Math.Clamp(y - (bottom ? hostHeight : 0), 0, workHeight - hostHeight);
        var clamped = requestedLeft < 0 || requestedLeft > workWidth - compactWidth ||
            requestedTop < 0 || requestedTop > workHeight - compactHeight;
        return new(request.WorkLeftPixels + hostLeft, request.WorkTopPixels + hostTop, 0, clamped)
        {
            Anchor = new(x - hostLeft, y - hostTop, hostPixels, hostHeight, centered, right, bottom),
            CompactPosition = new((left + compactWidth / 2d) / request.Scale, top / request.Scale),
        };
    }

    public static OverlayResolvedPlacement Resolve(
        OverlayPlacementRequest request,
        OverlayPlacementMode mode,
        OverlayCustomPlacement? custom) =>
        Resolve(
            request,
            new OverlayMonitorPlacement(
                mode,
                custom?.X ?? 0,
                custom?.Y ?? 0));

    public static OverlayCustomPlacement ProjectResolvedPlacement(
        OverlayResolvedPlacement resolved,
        int workLeftPixels,
        int workTopPixels,
        double scale,
        double contentScale = 1, double hostWidthDips = 0)
    {
        if (!double.IsFinite(scale) || scale <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(scale));
        }

        return resolved.CompactPosition ?? new OverlayCustomPlacement(
            (resolved.HostLeftPixels - workLeftPixels) / scale + (hostWidthDips > 0 ? hostWidthDips : HostWidthDips * NormalizeContentScale(contentScale)) / 2,
            (resolved.HostTopPixels - workTopPixels) / scale + resolved.SurfaceTopOffsetDips);
    }

    private static int ToPixels(double dips, double scale) =>
        Math.Max(0, (int)Math.Round(dips * scale));

    private static double NormalizeContentScale(double scale) =>
        double.IsFinite(scale) ? Math.Clamp(scale, 1, 2) : 1;
}

public readonly record struct OverlayPlacementRequest(
    int WorkLeftPixels,
    int WorkTopPixels,
    int WorkWidthPixels,
    int WorkHeightPixels,
    double Scale,
    FileDragWakeMode WakeMode,
    double ContentScale = 1, double HostWidthDips = 0, double SurfaceWidthDips = 0, double SurfaceHeightDips = 0,
    double HostHeightDips = 0, double ExpandedWidthDips = 0, double ExpandedHeightDips = 0);

public readonly record struct OverlayResolvedPlacement(
    int HostLeftPixels,
    int HostTopPixels,
    double SurfaceTopOffsetDips,
    bool WasClamped)
{
    public OverlayFrameAnchor? Anchor { get; init; }
    public OverlayCustomPlacement? CompactPosition { get; init; }
}

/// <summary>A fixed point in the host's client area, in physical pixels.</summary>
public readonly record struct OverlayFrameAnchor(
    int X, int Y, int Width, int Height, bool Centered, bool FromRight, bool FromBottom)
{
    public int Left(int width) => Math.Clamp(X - (Centered ? width / 2 : FromRight ? width : 0), 0, Math.Max(0, Width - width));
    public int Top(int height) => Math.Clamp(Y - (FromBottom ? height : 0), 0, Math.Max(0, Height - height));
}
