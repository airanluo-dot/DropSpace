using System.Runtime.InteropServices;

namespace DropSpace.App.Services;

internal readonly record struct TaskbarDockSlot(
    int LeftPixels, int BottomPixels, int SlotRightPixels, int CompactHeightPixels)
{
    public int AvailableWidthPixels => SlotRightPixels - LeftPixels;
}

// All coordinates are physical pixels in the virtual desktop. Only free intervals
// survive the probe; no Explorer HWND, automation element or COM provider is retained.
internal sealed record TaskbarLayoutSnapshot(
    MonitorDescriptor Monitor,
    int TaskbarTopPixels,
    int TaskbarBottomPixels,
    bool IsAvailable,
    bool IsAutoHide,
    TaskbarLayoutSnapshot.TaskbarSlot? Slots,
    int ControlHeightPixels,
    int HorizontalGapPixels,
    int VerticalGapPixels)
{
    internal sealed record TaskbarSlot(int Left, int Right, TaskbarSlot? Next);

    public static TaskbarLayoutSnapshot Fallback(MonitorDescriptor monitor)
    {
        var bottom = monitor.EffectiveWorkTop + monitor.EffectiveWorkHeight;
        var (height, gapX, gapY) = TaskbarLayoutProbe.ReadSystemMetrics(monitor.Dpi);
        return new(monitor, bottom, bottom, false, false, null, height, gapX, gapY);
    }

    public TaskbarDockSlot GetDockSlot()
    {
        var workLeft = Monitor.EffectiveWorkLeft;
        var workRight = workLeft + Monitor.EffectiveWorkWidth;
        var barHeight = TaskbarBottomPixels - TaskbarTopPixels;
        // Some shell versions expose a hit rectangle spanning the whole taskbar.
        // Keep the system edge around the capsule even in that case.
        var inset = Math.Min(Math.Max(0, (barHeight - 1) / 2), VerticalGapPixels);
        var height = barHeight > 0 ? Math.Clamp(ControlHeightPixels, 1, barHeight - 2 * inset) : ControlHeightPixels;
        if (IsAvailable && !IsAutoHide && barHeight > 0)
        {
            // Use the same vertical center and height for idle, files, lyrics and
            // notifications. Keep the whole compact body within a smaller taskbar.
            var bottom = TaskbarTopPixels + (barHeight + height) / 2;
            // Prefer the gap with the most usable space on the taskbar's left
            // half. A large gap beside the clock should never pull the island to
            // the right. A tie keeps the leftmost gap. Content is not an input.
            var middle = workLeft + Monitor.EffectiveWorkWidth / 2;
            TaskbarSlot? best = null;
            var bestWidthOnLeft = 0;
            for (var slot = Slots; slot is not null && slot.Left < middle; slot = slot.Next)
            {
                var widthOnLeft = Math.Min(slot.Right, middle) - slot.Left;
                if (slot.Right - slot.Left >= height && widthOnLeft > bestWidthOnLeft)
                {
                    best = slot;
                    bestWidthOnLeft = widthOnLeft;
                }
            }
            if (best is not null)
                return new(best.Left, bottom, best.Right, height);
        }

        var horizontalInset = Math.Min(HorizontalGapPixels, (Monitor.EffectiveWorkWidth - 1) / 2);
        var fallbackBottom = Math.Max(Monitor.EffectiveWorkTop + 1, TaskbarTopPixels - VerticalGapPixels);
        var fallbackHeight = Math.Min(height, fallbackBottom - Monitor.EffectiveWorkTop);
        return new(workLeft + horizontalInset, fallbackBottom, workRight - horizontalInset, fallbackHeight);
    }
}

internal static class TaskbarLayoutProbe
{
    private const int MetricIconHeight = 12; // SM_CYICON
    private const int MetricEdgeWidth = 45; // SM_CXEDGE
    private const int MetricEdgeHeight = 46; // SM_CYEDGE
    private const int MetricPaddedBorder = 92; // SM_CXPADDEDBORDER
    private const uint AppBarGetTaskbarPos = 5;
    private const uint AppBarGetState = 4;
    private const uint AppBarGetAutoHideBarEx = 11;
    private const uint AppBarEdgeBottom = 3;

    internal static (int ControlHeight, int GapX, int GapY) ReadSystemMetrics(uint dpi)
    {
        var edgeX = Math.Max(1, GetSystemMetricsForDpi(MetricEdgeWidth, dpi));
        var edgeY = Math.Max(1, GetSystemMetricsForDpi(MetricEdgeHeight, dpi));
        var paddedBorder = GetSystemMetricsForDpi(MetricPaddedBorder, dpi);
        var iconHeight = GetSystemMetricsForDpi(MetricIconHeight, dpi);
        return (Math.Max(1, iconHeight) + 2 * edgeY, edgeX + paddedBorder, edgeY);
    }

    // Run from a worker thread. Query the taskbar subtree by HWND so that our own
    // topmost island cannot obscure the controls being measured. This is read-only.
    public static TaskbarLayoutSnapshot Capture(MonitorDescriptor monitor)
    {
        var fallback = TaskbarLayoutSnapshot.Fallback(monitor);
        var screenBottom = monitor.Top + monitor.Height;
        var data = new AppBarData
        {
            Size = (uint)Marshal.SizeOf<AppBarData>(),
            Edge = AppBarEdgeBottom,
            Bounds = new(monitor.Left, monitor.Top, monitor.Left + monitor.Width, screenBottom),
        };
        // A retracted HWND can be mostly inside the next monitor. Ask the shell
        // which monitor owns the autohide edge before relying on its HWND bounds.
        var autoHideBar = (nint)SHAppBarMessage(AppBarGetAutoHideBarEx, ref data);
        var bar = autoHideBar != 0 ? autoHideBar : FindTaskbar(monitor);
        if (bar == 0 || !GetWindowRect(bar, out var rect) || rect.Right <= rect.Left)
            return fallback;

        var height = rect.Bottom - rect.Top;
        if (height <= 0 || height > monitor.Height / 2 ||
            rect.Right - rect.Left < height || rect.Bottom < screenBottom - fallback.VerticalGapPixels)
            return fallback;

        var autoHide = autoHideBar != 0 ||
            (SHAppBarMessage(AppBarGetState, ref data) & 1) != 0;
        if (autoHide || rect.Top >= screenBottom - fallback.VerticalGapPixels || !IsWindowVisible(bar))
        {
            // An offscreen window generally still reports its revealed height. For
            // a shell which only exposes the activation strip, first use the monitor
            // work area or the shell's primary-taskbar rectangle, then a system icon
            // plus its native padding if no measurement of the revealed bar exists.
            var reserved = height;
            if (reserved <= fallback.VerticalGapPixels)
            {
                reserved = screenBottom - fallback.TaskbarTopPixels;
                if (monitor.IsPrimary && SHAppBarMessage(AppBarGetTaskbarPos, ref data) != 0 &&
                    data.Edge == AppBarEdgeBottom)
                    reserved = Math.Max(reserved, data.Bounds.Bottom - data.Bounds.Top);
                if (reserved <= fallback.VerticalGapPixels)
                    reserved = fallback.ControlHeightPixels + 2 * fallback.VerticalGapPixels;
            }
            return fallback with
            {
                IsAvailable = true, IsAutoHide = autoHide,
                TaskbarTopPixels = Math.Min(fallback.TaskbarTopPixels, screenBottom - reserved),
                TaskbarBottomPixels = screenBottom,
            };
        }

        var measured = fallback with
        {
            IsAvailable = true, TaskbarTopPixels = rect.Top, TaskbarBottomPixels = Math.Min(rect.Bottom, screenBottom),
        };
        // Another appbar can reserve the strip between Explorer and the work
        // area. Keep expanded and tall layouts on the usable side of that strip.
        if (fallback.TaskbarTopPixels < rect.Top)
            return fallback with { IsAvailable = true };

        var controls = ReadOccupiedIntervals(bar, rect);
        // Even an incomplete automation tree yields a known taskbar height from
        // the HWND. Use its inner height when the Start button cannot be measured.
        measured = measured with { ControlHeightPixels = controls?.StartHeight ?? measured.TaskbarBottomPixels - rect.Top };
        if (controls is null) return measured;
        var occupied = controls.Intervals;

        // Native tray descendants cover things like the show-desktop strip even
        // on builds which expose only individual notification icons to UIA.
        var tray = FindWindowEx(bar, 0, "TrayNotifyWnd", null);
        if (tray != 0 && GetWindowRect(tray, out var trayBounds))
            occupied.Add((trayBounds.Left, trayBounds.Right));

        var left = Math.Max(rect.Left, monitor.EffectiveWorkLeft);
        var right = Math.Min(rect.Right, monitor.EffectiveWorkLeft + monitor.EffectiveWorkWidth);
        return measured with { Slots = GetFreeSlots(occupied, left, right, measured.HorizontalGapPixels) };
    }

    internal static TaskbarLayoutSnapshot.TaskbarSlot? GetFreeSlots(
        List<(int Left, int Right)> occupied, int left, int right, int gap)
    {
        // Walk from right to left so the resulting immutable list is in visual
        // order. Overlapping rectangles (e.g. an icon inside a button) merge.
        occupied.Sort(static (a, b) => b.Right.CompareTo(a.Right));
        TaskbarLayoutSnapshot.TaskbarSlot? slots = null;
        var end = right - gap;
        foreach (var interval in occupied)
        {
            if (interval.Left >= right || interval.Right <= left) continue;
            var start = interval.Right + gap;
            if (start < end) slots = new(start, end, slots);
            end = Math.Min(end, interval.Left - gap);
        }
        if (left + gap < end) slots = new(left + gap, end, slots);
        return slots;
    }

    private static nint FindTaskbar(MonitorDescriptor monitor)
    {
        var bar = FindWindowEx(0, 0, "Shell_TrayWnd", null);
        if (bar != 0 && MonitorFromWindow(bar, 2) == monitor.Handle) return bar;
        bar = 0;
        while ((bar = FindWindowEx(0, bar, "Shell_SecondaryTrayWnd", null)) != 0)
        {
            if (MonitorFromWindow(bar, 2) == monitor.Handle) return bar;
        }
        return 0;
    }

    private sealed record TaskbarControls(List<(int Left, int Right)> Intervals, int StartHeight);

    // UIAutomationCore's cache API returns control bounds, type and nonlocalized
    // identifiers for the entire subtree in one call. Mode_None requests property
    // values only. The shell may change its buttons or replace the provider at any
    // time; without the Start control we cannot establish that its tree is complete.
    private static TaskbarControls? ReadOccupiedIntervals(nint bar, NativeRect barBounds)
    {
        // Thread-pool callers can arrive on a fresh thread with no COM apartment.
        var comResult = CoInitializeEx(0, 0); // COINIT_MULTITHREADED
        if (comResult < 0) return null;
        try
        {
            if (UiaNodeFromHandle(bar, out var node) < 0 || node == 0) return null;
            try { return ReadTaskbarTree(node, barBounds); }
            finally { UiaNodeRelease(node); }
        }
        finally { CoUninitialize(); }
    }

    private static TaskbarControls? ReadTaskbarTree(nint node, NativeRect barBounds)
    {
        // First integer is the true view condition; the rest are UIA property IDs.
        int[] query = [0, 30001, 30003, 30011, 30022, 30012, 30016]; // bounds, type, id, offscreen, class, control element
        var pin = GCHandle.Alloc(query, GCHandleType.Pinned);
        try
        {
            var address = pin.AddrOfPinnedObject();
            var request = new CacheRequest
            {
                Condition = address, Scope = 7, // TreeScope_Subtree
                Properties = address + sizeof(int), PropertyCount = query.Length - 1,
            };
            if (UiaGetUpdatedCache(node, ref request, 0, 0, out var rows, out _) < 0 ||
                rows is null || rows.GetLength(1) != query.Length) return null;

            var occupied = new List<(int, int)>();
            var startHeight = 0;
            for (var i = 0; i < rows.GetLength(0); i++)
            {
                if (rows[i, 4] is true || rows[i, 1] is not double[] { Length: 4 } bounds ||
                    rows[i, 2] is not int type || !bounds.All(double.IsFinite) ||
                    bounds[2] <= 0 || bounds[3] <= 0 || bounds[1] >= barBounds.Bottom ||
                    bounds[1] + bounds[3] <= barBounds.Top) continue;

                var id = rows[i, 3] as string;
                var className = rows[i, 5] as string;
                var isStart = id is "StartButton" or "Start" || className is "StartButton" or "Start";
                var isWidget = id?.Contains("Widget", StringComparison.OrdinalIgnoreCase) == true ||
                    id?.Contains("AugmentedEntryPoint", StringComparison.OrdinalIgnoreCase) == true;
                // Ignore layout containers, whose rect can span the entire taskbar.
                // Buttons, list items, search, images/text, custom controls and tray
                // elements all reserve their measured width.
                if (!isStart && !isWidget && (rows[i, 6] is false || type is
                    50008 or 50009 or 50010 or 50018 or 50021 or 50023 or 50026 or 50032 or 50033))
                    continue;
                var left = (int)Math.Max(barBounds.Left, Math.Floor(bounds[0]));
                var right = (int)Math.Min(barBounds.Right, Math.Ceiling(bounds[0] + bounds[2]));
                if (right <= left) continue;
                if (isStart)
                {
                    var top = Math.Max(barBounds.Top, bounds[1]);
                    var bottom = Math.Min(barBounds.Bottom, bounds[1] + bounds[3]);
                    startHeight = Math.Max(startHeight, (int)Math.Round(bottom - top));
                }
                occupied.Add((left, right));
            }
            return startHeight > 0 ? new(occupied, startHeight) : null;
        }
        catch (Exception error) when (error is COMException or InvalidCastException or SafeArrayTypeMismatchException)
        {
            return null;
        }
        finally
        {
            pin.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect(int left, int top, int right, int bottom)
    {
        public int Left = left, Top = top, Right = right, Bottom = bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        public uint Size;
        public nint Window;
        public uint Callback, Edge;
        public NativeRect Bounds;
        public nint Parameter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CacheRequest
    {
        public nint Condition;
        public int Scope;
        public nint Properties;
        public int PropertyCount;
        public nint Patterns;
        public int PatternCount, ElementMode;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string className, string? title);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("shell32.dll")]
    private static extern nuint SHAppBarMessage(uint message, ref AppBarData data);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint reserved, uint flags);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("UIAutomationCore.dll")]
    private static extern int UiaNodeFromHandle(nint window, out nint node);

    [DllImport("UIAutomationCore.dll")]
    private static extern bool UiaNodeRelease(nint node);

    [DllImport("UIAutomationCore.dll")]
    private static extern int UiaGetUpdatedCache(nint node, ref CacheRequest request, int normalize, nint condition,
        [MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_VARIANT)] out object[,] rows,
        [MarshalAs(UnmanagedType.BStr)] out string tree);
}
