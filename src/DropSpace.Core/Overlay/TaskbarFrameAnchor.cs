namespace DropSpace.Core.Overlay;

/// <summary>
/// Screen-space anchor measured on the same monitor as the HWND. Right and bottom
/// coordinates are exclusive. A fallback above the taskbar has BottomPixels &lt;= TaskbarTopPixels.
/// </summary>
public readonly record struct TaskbarFrameAnchor(
    int LeftPixels,
    int BottomPixels,
    int SlotRightPixels,
    int TaskbarTopPixels,
    int WorkRightPixels,
    int CompactWidthPixels = 0)
{
    public (double LeftPixels, double BottomPixels) Resolve(
        double widthPixels, double expandedProgress, double dragProgress)
    {
        var rightmostLeft = WorkRightPixels - widthPixels;
        var left = Math.Min(LeftPixels, rightmostLeft);
        if (BottomPixels <= TaskbarTopPixels)
            return (left, BottomPixels);

        // Start lifting before a widening frame reaches an occupied button.
        // A wide compact surface can use the whole slot when it is at rest.
        var slotWidth = (double)SlotRightPixels - LeftPixels;
        var clearance = BottomPixels - (double)TaskbarTopPixels;
        var runway = Math.Min(clearance, Math.Max(0, slotWidth - CompactWidthPixels));
        var edgeProgress = runway > 0
            ? Math.Clamp(1 - (slotWidth - widthPixels) / runway, 0, 1)
            : widthPixels > slotWidth ? 1d : 0d;
        var lift = Math.Clamp(Math.Max(edgeProgress, Math.Max(expandedProgress, dragProgress)), 0, 1);
        return (left, BottomPixels - clearance * lift);
    }
}
