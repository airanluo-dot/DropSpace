using System.Runtime.InteropServices;

namespace DropSpace.App.Services;

// Along runs left-to-right or top-to-bottom. Across increases towards the
// outside of the display, so all four edges can use the same slot calculation.
internal enum TaskbarEdge : uint { Left, Top, Right, Bottom }

internal readonly record struct TaskbarBand(int Start, int End, int Inner, int Outer)
{
    public static TaskbarBand From(TaskbarEdge edge, int left, int top, int right, int bottom) => edge switch
    {
        TaskbarEdge.Top => new(left, right, -bottom, -top),
        TaskbarEdge.Left => new(top, bottom, -right, -left),
        TaskbarEdge.Right => new(top, bottom, left, right),
        _ => new(left, right, top, bottom),
    };

    public static TaskbarBand Work(TaskbarEdge edge, MonitorDescriptor m) =>
        From(edge, m.EffectiveWorkLeft, m.EffectiveWorkTop, m.EffectiveWorkLeft + m.EffectiveWorkWidth,
            m.EffectiveWorkTop + m.EffectiveWorkHeight);
}

internal readonly record struct TaskbarDockSlot(TaskbarEdge Edge, int Along, int Across, int Length,
    int Thickness, bool ReverseAlong, bool InTaskbar)
{
    public bool Centered { get; init; }
    public bool Vertical => Edge is TaskbarEdge.Left or TaskbarEdge.Right;
    public int AnchorX => Vertical ? Edge == TaskbarEdge.Left ? -Across : Across : Along;
    public int AnchorY => Vertical ? Along : Edge == TaskbarEdge.Top ? -Across : Across;
    public bool FromRight => Vertical ? Edge == TaskbarEdge.Right : ReverseAlong;
    public bool FromBottom => Vertical ? ReverseAlong : Edge == TaskbarEdge.Bottom;
    public int AvailableWidthPixels => Vertical ? Thickness : Length;
    public int CompactHeightPixels => Vertical ? Length : Thickness;
}

internal sealed record TaskbarLayoutSnapshot(MonitorDescriptor Monitor, TaskbarEdge Edge, TaskbarBand Band,
    bool IsAvailable, bool IsAutoHide, TaskbarLayoutSnapshot.TaskbarSlot? Slots,
    int ControlThickness, int AlongGap, int AcrossGap)
{
    internal sealed record TaskbarSlot(int Left, int Right, TaskbarSlot? Next);
    public bool ButtonsLeftAligned { get; init; }
    public bool ControlsMeasured { get; init; }

    internal static readonly TaskbarEdge[] Edges = [TaskbarEdge.Bottom, TaskbarEdge.Top, TaskbarEdge.Left, TaskbarEdge.Right];

    public static TaskbarLayoutSnapshot Fallback(MonitorDescriptor monitor, TaskbarEdge? knownEdge = null)
    {
        // Before Explorer answers, infer its reserved strip from this monitor's
        // work area. Bottom is the tie-breaker on a completely unreserved display.
        var edge = knownEdge ?? Edges.MaxBy(e => Screen(e, monitor).Outer - TaskbarBand.Work(e, monitor).Outer);
        var work = TaskbarBand.Work(edge, monitor);
        var (thickness, alongGap, acrossGap) = TaskbarLayoutProbe.ReadSystemMetrics(monitor.Dpi, edge);
        return new(monitor, edge, work with { Inner = work.Outer, Outer = Screen(edge, monitor).Outer },
            false, false, null, thickness, alongGap, acrossGap);
    }

    public static TaskbarBand Screen(TaskbarEdge edge, MonitorDescriptor m) =>
        TaskbarBand.From(edge, m.Left, m.Top, m.Left + m.Width, m.Top + m.Height);

    public bool IsInconclusiveAfter(TaskbarLayoutSnapshot previous) =>
        previous.ControlsMeasured && !ControlsMeasured && !IsAutoHide && Monitor == previous.Monitor &&
        (!IsAvailable || Edge == previous.Edge && Band == previous.Band);

    public TaskbarDockSlot GetDockSlot(TaskbarDockSlot? previous = null, bool centerWhenLeftAligned = false)
    {
        var work = TaskbarBand.Work(Edge, Monitor);
        var barThickness = Band.Outer - Band.Inner;
        var inset = Math.Min(Math.Max(0, (barThickness - 1) / 2), AcrossGap);
        var thickness = barThickness > 0 ? Math.Clamp(ControlThickness, 1, barThickness - 2 * inset) : ControlThickness;
        if (IsAvailable && !IsAutoHide && barThickness > 0)
        {
            var across = Band.Inner + (barThickness + thickness) / 2;
            var middle = Band.Start + (Band.End - Band.Start) / 2;
            TaskbarSlot? best = null;
            var bestScore = 0;
            var center = centerWhenLeftAligned && ButtonsLeftAligned && Edge is TaskbarEdge.Top or TaskbarEdge.Bottom;
            TaskbarDockSlot? centered = null;
            var nearest = int.MaxValue;
            for (var slot = Slots; slot is not null; slot = slot.Next)
            {
                var length = slot.Right - slot.Left;
                if (length < thickness) continue;
                if (center)
                {
                    // Use the physical taskbar midpoint wherever possible. A blocked
                    // midpoint uses the nearest gap with room on both sides.
                    var half = thickness / 2;
                    var nearestCenter = Math.Clamp(middle, slot.Left + half, slot.Right - (thickness - half));
                    var distance = Math.Abs(nearestCenter - middle);
                    var x = distance == 0 ? middle : slot.Left + length / 2;
                    var span = Math.Min((x - slot.Left) * 2 + 1, (slot.Right - x) * 2);
                    if (distance < nearest || distance == nearest && span > centered?.Length)
                    {
                        nearest = distance;
                        centered = new TaskbarDockSlot(Edge, x, across, span, thickness, false, true) { Centered = true };
                    }
                    continue;
                }
                if (previous is { InTaskbar: true, Centered: false } old && old.Edge == Edge &&
                    old.Along >= slot.Left && old.Along <= slot.Right)
                {
                    var retained = old.ReverseAlong ? old.Along - slot.Left : slot.Right - old.Along;
                    if (retained >= thickness)
                        return new(Edge, old.Along, across, retained, thickness, old.ReverseAlong, true);
                }
                // Prefer a leading-half slot. If it is full, use free space at
                // the far end and grow back towards the center of the display.
                var leadingSpace = Math.Min(middle, slot.Right) - slot.Left;
                var score = leadingSpace > 0 ? work.End - work.Start + leadingSpace : length;
                if (score > bestScore) { best = slot; bestScore = score; }
            }
            if (centered.HasValue) return centered.Value;
            if (best is not null)
            {
                var reverse = best.Left >= middle;
                return new(Edge, reverse ? best.Right : best.Left, across, best.Right - best.Left, thickness, reverse, true);
            }
        }
        var gap = Math.Min(AlongGap, (work.End - work.Start - 1) / 2);
        var outsideBar = Math.Clamp(Math.Min(Band.Inner, work.Outer) - AcrossGap, work.Inner + 1, work.Outer);
        return new(Edge, work.Start + gap, outsideBar, work.End - work.Start - 2 * gap,
            Math.Min(thickness, outsideBar - work.Inner), false, false);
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
    internal static (int Thickness, int AlongGap, int AcrossGap) ReadSystemMetrics(uint dpi, TaskbarEdge edge)
    {
        var vertical = edge is TaskbarEdge.Left or TaskbarEdge.Right;
        var edgeX = Math.Max(1, GetSystemMetricsForDpi(MetricEdgeWidth, dpi));
        var edgeY = Math.Max(1, GetSystemMetricsForDpi(MetricEdgeHeight, dpi));
        var across = vertical ? edgeX : edgeY;
        var along = vertical ? edgeY : edgeX;
        var icon = GetSystemMetricsForDpi(vertical ? 11 /* SM_CXICON */ : MetricIconHeight, dpi);
        return (Math.Max(1, icon) + 2 * across, along + GetSystemMetricsForDpi(MetricPaddedBorder, dpi), across);
    }

    public static TaskbarLayoutSnapshot Capture(MonitorDescriptor monitor)
    {
        var screenRect = new NativeRect(monitor.Left, monitor.Top, monitor.Left + monitor.Width, monitor.Top + monitor.Height);
        var data = new AppBarData { Size = (uint)Marshal.SizeOf<AppBarData>() };
        nint bar = 0;
        TaskbarEdge? hiddenEdge = null;
        foreach (var edge in TaskbarLayoutSnapshot.Edges)
        {
            data.Edge = (uint)edge;
            data.Bounds = screenRect;
            bar = (nint)SHAppBarMessage(AppBarGetAutoHideBarEx, ref data);
            if (bar != 0) { hiddenEdge = edge; break; }
        }
        if (bar == 0) bar = FindTaskbar(monitor);
        if (bar == 0 || !GetWindowRect(bar, out var rect) || rect.Right <= rect.Left || rect.Bottom <= rect.Top)
            return TaskbarLayoutSnapshot.Fallback(monitor, hiddenEdge);

        var vertical = rect.Bottom - rect.Top > rect.Right - rect.Left;
        var edgeOfBar = hiddenEdge ?? (vertical
            ? Math.Abs(rect.Left - screenRect.Left) < Math.Abs(rect.Right - screenRect.Right) ? TaskbarEdge.Left : TaskbarEdge.Right
            : Math.Abs(rect.Top - screenRect.Top) < Math.Abs(rect.Bottom - screenRect.Bottom) ? TaskbarEdge.Top : TaskbarEdge.Bottom);
        var fallback = TaskbarLayoutSnapshot.Fallback(monitor, edgeOfBar);
        var screen = screenRect.Band(edgeOfBar);
        var band = rect.Band(edgeOfBar);
        var thickness = band.Outer - band.Inner;
        if (thickness <= 0 || thickness > (screen.Outer - screen.Inner) / 2 ||
            band.Outer < screen.Outer - fallback.AcrossGap) return fallback;
        var autoHide = hiddenEdge.HasValue || (fallback.Band.Inner == screen.Outer &&
            (SHAppBarMessage(AppBarGetState, ref data) & 1) != 0);
        if (!autoHide && (!IsWindowVisible(bar) || band.Inner >= screen.Outer - fallback.AcrossGap)) return fallback;
        if (autoHide)
        {
            var reserved = thickness;
            if (reserved <= fallback.AcrossGap)
            {
                reserved = screen.Outer - fallback.Band.Inner;
                if (monitor.IsPrimary && SHAppBarMessage(AppBarGetTaskbarPos, ref data) != 0 && data.Edge == (uint)edgeOfBar)
                {
                    var registered = data.Bounds.Band(edgeOfBar);
                    reserved = Math.Max(reserved, registered.Outer - registered.Inner);
                }
                if (reserved <= fallback.AcrossGap) reserved = fallback.ControlThickness + 2 * fallback.AcrossGap;
            }
            return fallback with { IsAvailable = true, IsAutoHide = true,
                Band = band with { Inner = Math.Min(fallback.Band.Inner, screen.Outer - reserved), Outer = screen.Outer } };
        }

        band = band with { Outer = Math.Min(band.Outer, screen.Outer) };
        if (fallback.Band.Inner < band.Inner) return fallback with { IsAvailable = true };
        var controls = ReadOccupiedIntervals(bar, band, edgeOfBar);
        var measured = fallback with { IsAvailable = true, Band = band,
            ControlThickness = controls?.StartHeight ?? band.Outer - band.Inner };
        if (controls is null) return measured;

        var tray = FindWindowEx(bar, 0, "TrayNotifyWnd", null);
        if (tray != 0 && GetWindowRect(tray, out var bounds))
        {
            var trayBand = bounds.Band(edgeOfBar);
            controls.Intervals.Add((trayBand.Start, trayBand.End));
        }
        var work = TaskbarBand.Work(edgeOfBar, monitor);
        var leftAligned = Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAl", null) is int alignment && alignment == 0;
        return measured with { ControlsMeasured = true, ButtonsLeftAligned = leftAligned, Slots = GetFreeSlots(controls.Intervals,
            Math.Max(band.Start, work.Start), Math.Min(band.End, work.End), measured.AlongGap) };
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

    internal static nint FindTaskbar(MonitorDescriptor monitor)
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
    private static TaskbarControls? ReadOccupiedIntervals(nint bar, TaskbarBand band, TaskbarEdge edge)
    {
        // Thread-pool callers can arrive on a fresh thread with no COM apartment.
        var comResult = CoInitializeEx(0, 0); // COINIT_MULTITHREADED
        if (comResult < 0) return null;
        try
        {
            if (UiaNodeFromHandle(bar, out var node) < 0 || node == 0) return null;
            try { return ReadTaskbarTree(node, band, edge); }
            finally { UiaNodeRelease(node); }
        }
        finally { CoUninitialize(); }
    }

    private static TaskbarControls? ReadTaskbarTree(nint node, TaskbarBand band, TaskbarEdge edge)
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
                    bounds[2] <= 0 || bounds[3] <= 0) continue;
                var control = TaskbarBand.From(edge, (int)Math.Floor(bounds[0]), (int)Math.Floor(bounds[1]),
                    (int)Math.Ceiling(bounds[0] + bounds[2]), (int)Math.Ceiling(bounds[1] + bounds[3]));

                var id = rows[i, 3] as string;
                var className = rows[i, 5] as string;
                var isStart = id is "StartButton" or "Start" || className is "StartButton" or "Start";
                var isWidget = id?.Contains("Widget", StringComparison.OrdinalIgnoreCase) == true ||
                    id?.Contains("AugmentedEntryPoint", StringComparison.OrdinalIgnoreCase) == true;
                // Popup controls can be present in the subtree and touch the
                // taskbar by a shadow or border. Only controls centered in its
                // actual vertical band can occupy a permanent slot.
                var center = control.Inner + (control.Outer - control.Inner) / 2;
                if (center < band.Inner || center >= band.Outer) continue;
                if (!isStart && !isWidget && (control.Outer - control.Inner > band.Outer - band.Inner ||
                    (type == 50025 && control.End - control.Start >= band.End - band.Start))) continue;
                // Reserve actionable taskbar controls. Layout containers, focus indicators,
                // text, popup menus and decorative XAML elements do not own taskbar slots.
                var taskButton = className is "Taskbar.TaskListButton" or "TaskListButton" or "SystemTray.NormalButton";
                if (!isStart && !isWidget && !taskButton && (rows[i, 6] is false ||
                    type is not (50000 or 50002 or 50004 or 50007 or 50019 or 50031))) continue;
                var left = Math.Max(band.Start, control.Start);
                var right = Math.Min(band.End, control.End);
                if (right <= left) continue;
                if (isStart)
                {
                    var inside = Math.Min(band.Outer, control.Outer) - Math.Max(band.Inner, control.Inner);
                    startHeight = Math.Max(startHeight, inside);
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
        public readonly TaskbarBand Band(TaskbarEdge edge) => TaskbarBand.From(edge, Left, Top, Right, Bottom);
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
