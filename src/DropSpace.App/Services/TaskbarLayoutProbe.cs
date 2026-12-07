using System.Runtime.InteropServices;
using DropSpace.Core.Island;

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
    TaskbarLayoutSnapshot.TaskbarSlot? Slots)
{
    internal sealed record TaskbarSlot(int Left, int Right, TaskbarSlot? Next);

    public static TaskbarLayoutSnapshot Fallback(MonitorDescriptor monitor)
    {
        var bottom = monitor.EffectiveWorkTop + monitor.EffectiveWorkHeight;
        return new(monitor, bottom, bottom, false, false, null);
    }

    public TaskbarDockSlot GetDockSlot()
    {
        var workLeft = Monitor.EffectiveWorkLeft;
        var workRight = workLeft + Monitor.EffectiveWorkWidth;
        var preferredHeight = Math.Max(1, (int)Math.Round(IslandGeometry.EmptyCompact.Height * Monitor.Scale));
        var barHeight = TaskbarBottomPixels - TaskbarTopPixels;
        if (IsAvailable && !IsAutoHide && barHeight > 0)
        {
            // Use the same vertical center and height for idle, files, lyrics and
            // notifications. Keep the whole compact body within a smaller taskbar.
            var inset = Math.Min((barHeight - 1) / 2, (int)Math.Ceiling(4 * Monitor.Scale));
            var height = Math.Min(preferredHeight, barHeight - 2 * inset);
            var bottom = TaskbarTopPixels + (barHeight + height) / 2;
            var preferredWidth = (int)Math.Ceiling(height * IslandGeometry.EmptyCompactAspectRatio);
            TaskbarSlot? narrow = null;
            for (var slot = Slots; slot is not null; slot = slot.Next)
            {
                if (slot.Left > workLeft + Monitor.EffectiveWorkWidth / 2) break;
                var width = slot.Right - slot.Left;
                if (width >= preferredWidth)
                    return new(slot.Left, bottom, slot.Right, height);
                if (width >= height && (narrow is null || width > narrow.Right - narrow.Left))
                    narrow = slot;
            }
            // A constrained taskbar can still host a compact body at usable height.
            if (narrow is not null)
                return new(narrow.Left, bottom, narrow.Right, height);
        }

        var gap = Math.Max(1, (int)Math.Ceiling(6 * Monitor.Scale));
        var horizontalInset = Math.Min(gap, (Monitor.EffectiveWorkWidth - 1) / 2);
        var fallbackBottom = Math.Max(Monitor.EffectiveWorkTop + 1, TaskbarTopPixels - gap);
        var fallbackHeight = Math.Min(preferredHeight, fallbackBottom - Monitor.EffectiveWorkTop);
        return new(workLeft + horizontalInset, fallbackBottom, workRight - horizontalInset, fallbackHeight);
    }
}

internal static class TaskbarLayoutProbe
{
    private const uint AppBarGetState = 4;
    private const uint AppBarGetAutoHideBarEx = 11;
    private const uint AppBarEdgeBottom = 3;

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
            rect.Right - rect.Left < height || rect.Bottom < screenBottom - 2)
            return fallback;

        var autoHide = autoHideBar != 0 ||
            (SHAppBarMessage(AppBarGetState, ref data) & 1) != 0;
        if (autoHide || rect.Top >= screenBottom - 2 || !IsWindowVisible(bar))
        {
            // An auto-hidden taskbar may report an offscreen HWND or just a two-pixel
            // activation strip. Leave room for the revealed bar, including its controls.
            var reserved = Math.Max(height, (int)Math.Ceiling(48 * monitor.Scale));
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

        var occupied = ReadOccupiedIntervals(bar, rect);
        if (occupied is null) return measured;

        // Native tray descendants cover things like the show-desktop strip even
        // on builds which expose only individual notification icons to UIA.
        var tray = FindWindowEx(bar, 0, "TrayNotifyWnd", null);
        if (tray != 0 && GetWindowRect(tray, out var trayBounds))
            occupied.Add((trayBounds.Left, trayBounds.Right));

        var left = Math.Max(rect.Left, monitor.EffectiveWorkLeft);
        var right = Math.Min(rect.Right, monitor.EffectiveWorkLeft + monitor.EffectiveWorkWidth);
        var gap = Math.Max(1, (int)Math.Ceiling(6 * monitor.Scale));
        return measured with { Slots = GetFreeSlots(occupied, left, right, gap) };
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

    // UIAutomationCore's cache API returns control bounds, type and nonlocalized
    // identifiers for the entire subtree in one call. Mode_None requests property
    // values only. The shell may change its buttons or replace the provider at any
    // time; without the Start control we cannot establish that its tree is complete.
    private static List<(int Left, int Right)>? ReadOccupiedIntervals(nint bar, NativeRect barBounds)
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

    private static List<(int Left, int Right)>? ReadTaskbarTree(nint node, NativeRect barBounds)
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
            var foundStart = false;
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
                foundStart |= isStart;
                occupied.Add((left, right));
            }
            return foundStart ? occupied : null;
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
