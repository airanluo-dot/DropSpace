using System.Runtime.InteropServices;
using System.Threading;
using System.Text;
using DropSpace.Core.Overlay;
using Microsoft.Extensions.Logging;

namespace DropSpace.App.Services;

public sealed record MonitorDescriptor(
    string Id,
    nint Handle,
    int Left,
    int Top,
    int Width,
    int Height,
    uint Dpi,
    bool IsPrimary,
    int? WorkLeft = null,
    int? WorkTop = null,
    int? WorkWidth = null,
    int? WorkHeight = null,
    bool IsPersistent = true)
{
    public double Scale => Dpi / 96d;

    public int EffectiveWorkLeft => WorkLeft ?? Left;
    public int EffectiveWorkTop => WorkTop ?? Top;
    public int EffectiveWorkWidth => WorkWidth ?? Width;
    public int EffectiveWorkHeight => WorkHeight ?? Height;
}

public sealed class MonitorLayoutService(
    DisplayIdentityService displayIdentity,
    ILogger<MonitorLayoutService> logger)
{
    private const uint MonitorInfoPrimary = 0x00000001;
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const int DpiEffective = 0;
    private const int StyleIndex = -16;
    private const int ExtendedStyleIndex = -20;
    private const int DwmWindowAttributeCloaked = 14;
    private IReadOnlyDictionary<string, double> _refreshRates =
        new Dictionary<string, double>(StringComparer.Ordinal);

    private bool _foregroundIsShellFlyout;
    private readonly IAppVisibility? _appVisibility = OpenAppVisibility();
    public bool ShellPopupVisible { get; private set; }

    [ComImport, Guid("2246EA2D-CAEA-4444-A3C4-6DE827E44313"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAppVisibility
    {
        [PreserveSig] int GetAppVisibilityOnMonitor(nint monitor, out int visibility);
        [PreserveSig] int IsLauncherVisible(out int visible);
    }

    private static IAppVisibility? OpenAppVisibility()
    {
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("7E5FE3D9-985F-4908-91F9-EE19F9FD1514"));
            return type is null ? null : Activator.CreateInstance(type) as IAppVisibility;
        }
        catch (COMException) { return null; }
    }

    private bool LauncherVisible() => _appVisibility is { } api && api.IsLauncherVisible(out var visible) >= 0 && visible != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public NativeRectangle CaretRect;
    }

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);

    private static bool TaskbarMenuVisible(uint thread, MonitorDescriptor? monitor)
    {
        if (thread == 0 || monitor is null) return false;
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        if (!GetGUIThreadInfo(thread, ref info) || (info.Flags & 0x1c) == 0) return false;
        var taskbar = TaskbarLayoutProbe.FindTaskbar(monitor);
        return taskbar != 0 && thread == GetWindowThreadProcessId(taskbar, out _);
    }

    public ForegroundPresentationSnapshot Foreground { get; private set; } = new(0, 0, 0, null, false);
    public ForegroundPresentationSnapshot CaptureForeground(IReadOnlyList<MonitorDescriptor> monitors)
    {
        var window = GetForegroundWindow();
        var thread = GetWindowThreadProcessId(window, out var pid);
        var target = MonitorFromWindow(window, MonitorDefaultToNearest);
        MonitorDescriptor? monitor = null;
        for (var index = 0; index < monitors.Count; index++)
        {
            if (monitors[index].Handle != target) continue;
            monitor = monitors[index];
            break;
        }

        long started = 0;
        var shellFlyout = false;
        if (pid != 0)
        {
            try
            {
                // A PID may be reused. Sample the process creation time on each
                // observation, but only resolve its shell identity on a change.
                using var handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
                if (!handle.IsInvalid)
                {
                    if (GetProcessTimes(handle, out var created, out _, out _, out _))
                        started = DateTime.FromFileTimeUtc(created).Ticks;
                    shellFlyout = started != 0 && Foreground.ProcessId == pid && Foreground.ProcessStarted == started
                        ? _foregroundIsShellFlyout
                        : IsShellFlyout(pid, handle);
                }
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or OverflowException) { }
        }
        ShellPopupVisible = shellFlyout || LauncherVisible() || TaskbarMenuVisible(thread, monitor);
        var fullscreen = monitor is not null && !ShellPopupVisible && IsWindowFullscreen(window, pid, monitor);
        _foregroundIsShellFlyout = shellFlyout;
        var previous = Foreground;
        if (previous.Window == window && previous.ProcessId == pid && previous.ProcessStarted == started &&
            previous.MonitorId == monitor?.Id && previous.IsFullscreen == fullscreen) return previous;

        logger.LogInformation("Foreground {Window}, PID {Pid}/{Started}, monitor {Monitor}, fullscreen {Fullscreen}",
            window, pid, started, monitor?.Id, fullscreen);
        return Foreground = new ForegroundPresentationSnapshot(window, pid, started, monitor?.Id, fullscreen);
    }

    private static bool IsShellFlyout(uint pid, Microsoft.Win32.SafeHandles.SafeProcessHandle handle)
    {
        using var process = System.Diagnostics.Process.GetProcessById(checked((int)pid));
        if (!FullscreenWindowClassifier.IsShellFlyoutHost(process.ProcessName)) return false;
        // Query the installed identity, also on non-default package volumes.
        uint length = 0;
        if (GetPackageFamilyName(handle, ref length, null) == 122 /* ERROR_INSUFFICIENT_BUFFER */)
        {
            var family = new StringBuilder(checked((int)length));
            if (GetPackageFamilyName(handle, ref length, family) == 0 && family.ToString() is ( "Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy" or
                    "Microsoft.Windows.ShellExperienceHost_cw5n1h2txyewy" or "Microsoft.Windows.Search_cw5n1h2txyewy" or
                    "MicrosoftWindows.Client.CBS_cw5n1h2txyewy" or "MicrosoftWindows.Client.Core_cw5n1h2txyewy" or
                    "MicrosoftWindows.Client.WebExperience_cw5n1h2txyewy")) return true;
        }
        // Unpackaged ShellHost on newer builds lives in the system directory.
        var path = process.MainModule?.FileName;
        var systemApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SystemApps") + Path.DirectorySeparatorChar;
        return path?.StartsWith(systemApps, StringComparison.OrdinalIgnoreCase) == true ||
            string.Equals(Path.GetDirectoryName(path), Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll")]
    private static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFamilyName(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        ref uint length, StringBuilder? family);

    // This lookup never enumerates displays or calls a native API.
    public double? GetCachedRefreshRateHz(string monitorId) =>
        Volatile.Read(ref _refreshRates).TryGetValue(monitorId, out var rate) ? rate : null;

    public IReadOnlyList<MonitorDescriptor> GetMonitors()
    {
        var monitors = new List<MonitorDescriptor>();
        var refreshRates = new Dictionary<string, double>(StringComparer.Ordinal);
        EnumDisplayMonitors(nint.Zero, nint.Zero, (monitor, _, _, _) =>
        {
            var info = new MonitorInfoEx
            {
                Size = (uint)Marshal.SizeOf<MonitorInfoEx>(),
                DeviceName = string.Empty,
            };
            if (!GetMonitorInfo(monitor, ref info))
            {
                return true;
            }

            var dpi = GetMonitorDpi(monitor);
            var identity = displayIdentity.Resolve(monitor, info.DeviceName);
            if (identity.RefreshRateHz is { } rate && double.IsFinite(rate) && rate > 0)
            {
                refreshRates[identity.Id] = rate;
            }

            monitors.Add(new MonitorDescriptor(
                identity.Id,
                monitor,
                info.Monitor.Left,
                info.Monitor.Top,
                info.Monitor.Right - info.Monitor.Left,
                info.Monitor.Bottom - info.Monitor.Top,
                dpi,
                (info.Flags & MonitorInfoPrimary) != 0,
                info.WorkArea.Left,
                info.WorkArea.Top,
                info.WorkArea.Right - info.WorkArea.Left,
                info.WorkArea.Bottom - info.WorkArea.Top,
                identity.IsPersistent));
            return true;
        }, nint.Zero);

        if (monitors.Count == 0)
        {
            throw new InvalidOperationException("Windows did not report an active display.");
        }

        // Publish a completed immutable-by-convention snapshot. Subsequent enumerations
        // replace it; they never mutate a dictionary being read by animation callbacks.
        Volatile.Write(ref _refreshRates, refreshRates);
        return monitors;
    }

    public MonitorDescriptor GetPrimaryMonitor()
    {
        var monitors = GetMonitors();
        return monitors.FirstOrDefault(monitor => monitor.IsPrimary) ?? monitors[0];
    }

    public MonitorDescriptor GetMonitorAtPoint(int x, int y)
    {
        var monitors = GetMonitors();
        return monitors.FirstOrDefault(monitor =>
                   x >= monitor.Left && x < monitor.Left + monitor.Width &&
                   y >= monitor.Top && y < monitor.Top + monitor.Height)
               ?? monitors.OrderBy(monitor => DistanceSquaredToBounds(monitor, x, y)).First();
    }

    private static long DistanceSquaredToBounds(MonitorDescriptor monitor, int x, int y)
    {
        var nearestX = Math.Clamp(x, monitor.Left, monitor.Left + monitor.Width - 1);
        var nearestY = Math.Clamp(y, monitor.Top, monitor.Top + monitor.Height - 1);
        var deltaX = (long)x - nearestX;
        var deltaY = (long)y - nearestY;
        return deltaX * deltaX + deltaY * deltaY;
    }

    public bool IsForegroundFullscreen(MonitorDescriptor monitor) => Foreground.IsFullscreen && Foreground.MonitorId == monitor.Id;
    private bool IsWindowFullscreen(nint foreground, uint processId, MonitorDescriptor monitor)
    {
        if (foreground == nint.Zero ||
            !GetWindowRect(foreground, out var bounds))
        {
            return false;
        }

        // Most foreground windows do not cover a display. Avoid class, style
        // and DWM calls until this necessary condition is met. Recheck monitor
        // membership for the covering case in case the window moved.
        var covers = bounds.Left <= monitor.Left && bounds.Top <= monitor.Top &&
            bounds.Right >= monitor.Left + monitor.Width && bounds.Bottom >= monitor.Top + monitor.Height;
        if (!covers) return false;
        var foregroundMonitor = MonitorFromWindow(foreground, MonitorDefaultToNearest);
        var classNameBuffer = new StringBuilder(256);
        _ = GetClassName(foreground, classNameBuffer, classNameBuffer.Capacity);
        var className = classNameBuffer.ToString();
        var cloaked = 0;
        var cloakedResult = DwmGetWindowAttribute(
            foreground,
            DwmWindowAttributeCloaked,
            out cloaked,
            sizeof(int));
        var facts = new ForegroundWindowFacts(
            IsWindowVisible(foreground),
            cloakedResult >= 0 && cloaked != 0,
            IsIconic(foreground),
            foreground == GetDesktopWindow() || foreground == GetShellWindow(),
            foregroundMonitor == monitor.Handle,
            covers,
            GetWindowLongPointer(foreground, StyleIndex).ToInt64(),
            GetWindowLongPointer(foreground, ExtendedStyleIndex).ToInt64(),
            className);
        var fullscreen = FullscreenWindowClassifier.IsFullscreenApplication(facts);
        if (fullscreen && logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(
                "Foreground HWND {WindowHandle}, PID {ProcessId}, class {ClassName} is a visible uncloaked full-screen application on monitor {MonitorId}.",
                foreground,
                processId,
                className,
                monitor.Id);
        }

        return fullscreen;
    }

    private static nint GetWindowLongPointer(nint window, int index) => IntPtr.Size == 8
        ? GetWindowLongPtr64(window, index)
        : new nint(GetWindowLong32(window, index));

    private static uint GetMonitorDpi(nint monitor)
    {
        try
        {
            return GetDpiForMonitor(monitor, DpiEffective, out var dpiX, out _) >= 0 && dpiX > 0
                ? dpiX
                : 96;
        }
        catch (DllNotFoundException)
        {
            return 96;
        }
        catch (EntryPointNotFoundException)
        {
            return 96;
        }
    }

    private delegate bool MonitorEnumerationCallback(
        nint monitor,
        nint deviceContext,
        nint monitorRectangle,
        nint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRectangle
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public uint Size;
        public NativeRectangle Monitor;
        public NativeRectangle WorkArea;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(
        nint deviceContext,
        nint clipRectangle,
        MonitorEnumerationCallback callback,
        nint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfoEx info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out NativeRectangle rectangle);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetDesktopWindow();

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder className, int maximumCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr64(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(nint window, int index);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(
        nint window,
        int attribute,
        out int value,
        int valueSize);
}
