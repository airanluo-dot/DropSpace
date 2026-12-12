using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using DropSpace.Infrastructure.Processes;

namespace DropSpace.Infrastructure.Dlc;

/// <summary>Windows lifetime/resource owner, not a permission sandbox. Closing the host handle kills its workers.</summary>
internal sealed class ModuleProcessJob : IDisposable
{
    private const uint KillOnClose = 0x2000;
    internal SafeFileHandle Handle { get; }
    public ModuleProcessJob()
    {
        Handle = CreateJobObjectW(0, null);
        if (Handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            Handle.Dispose();
            throw new Win32Exception(error);
        }
        var limits = new ExtendedLimits
        {
            Basic = new BasicLimits { LimitFlags = KillOnClose },
        };
        if (!SetInformationJobObject(Handle, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
        { var error = Marshal.GetLastWin32Error(); Handle.Dispose(); throw new Win32Exception(error); }
    }
    public void Terminate()
    {
        // A process exit notification can race final disposal. Closing the
        // job already requests termination of every remaining process.
        try { _ = TerminateJobObject(Handle, 1); }
        catch (ObjectDisposedException) { }
    }

    public async Task<bool> ConfirmExitAsync(SafeProcessHandle root, CancellationToken token)
    {
        await WindowsJobProcess.WaitForExitSignalAsync(root, token).ConfigureAwait(false);
        // A worker may finish first while its helper still holds package or
        // data files. Only poll during the bounded post-termination wait.
        while (QueryInformationJobObject(Handle, 1, out var info, (uint)Marshal.SizeOf<BasicAccounting>(), 0))
        {
            if (info.ActiveProcesses == 0) return true;
            await Task.Delay(10, token).ConfigureAwait(false);
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)] private struct BasicAccounting
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    public void Dispose() => Handle.Dispose();
    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)] private struct IoCounters { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimits information, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass,
        out BasicAccounting accounting, uint length, nint returnedLength);
}
