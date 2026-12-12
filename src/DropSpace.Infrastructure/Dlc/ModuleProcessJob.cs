using System.ComponentModel;
using System.Runtime.InteropServices;
using DropSpace.Infrastructure.Processes;
using Microsoft.Win32.SafeHandles;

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

    private readonly Lock _sync = new();
    private readonly List<SafeProcessHandle> _members = [];
    private bool _terminating;
    private uint? _observedCount;

    public void Terminate()
    {
        lock (_sync)
        {
            if (_terminating || Handle.IsClosed) return;
            // Windows may report zero active processes before the last file
            // handle is released. Retain the actual kernel objects first.
            _observedCount = ObserveMembers();
            _terminating = TerminateJobObject(Handle, 1);
        }
    }

    private uint? ObserveMembers()
    {
        if (!TryReadAccounting(out var info)) return null;
        // The caller already owns the root handle.
        if (info.TotalProcesses <= 1 || info.ActiveProcesses == 0) return info.TotalProcesses;
        // JOBOBJECT_BASIC_PROCESS_ID_LIST has two DWORDs and a pointer-sized ID array.
        var ids = new byte[checked(8 + (int)info.ActiveProcesses * IntPtr.Size)];
        if (!QueryProcessIds(Handle, 3, ids, (uint)ids.Length, 0)) return null;
        var listed = BitConverter.ToUInt32(ids, 4);
        if (listed > info.ActiveProcesses || listed != BitConverter.ToUInt32(ids, 0)) return null;
        for (var i = 0; i < listed; i++)
        {
            var id = BitConverter.ToUInt32(ids, 8 + i * IntPtr.Size);
            var process = OpenProcess(0x00101000 /* SYNCHRONIZE | QUERY_LIMITED_INFORMATION */, false, id);
            if (process.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                process.Dispose();
                if (error == 87) continue; // Already gone.
                return null;
            }
            // A recycled ID must never make us wait on an unrelated process.
            var queried = IsProcessInJob(process, Handle, out var member);
            if (queried && member) _members.Add(process);
            else process.Dispose();
            if (!queried) return null;
        }
        return info.TotalProcesses;
    }

    public async Task<bool> ConfirmExitAsync(SafeProcessHandle root, CancellationToken token)
    {
        await WindowsJobProcess.WaitForExitSignalAsync(root, token).ConfigureAwait(false);
        lock (_sync)
            if (!_terminating) return false;

        // Once termination is requested the member list stays fixed until the
        // serialized stop either confirms exit or permits a later retry.
        foreach (var process in _members)
            await WindowsJobProcess.WaitForExitSignalAsync(process, token).ConfigureAwait(false);

        while (TryReadAccounting(out var info))
        {
            if (info.ActiveProcesses == 0)
            {
                if (_observedCount == info.TotalProcesses) return true;
                // A member appeared during shutdown or the snapshot failed.
                // Keep ownership and allow a fresh observation on cleanup retry.
                lock (_sync) _terminating = false;
                return false;
            }
            await Task.Delay(10, token).ConfigureAwait(false);
        }
        return false;
    }

    private bool TryReadAccounting(out BasicAccounting info) =>
        QueryInformationJobObject(Handle, 1, out info, (uint)Marshal.SizeOf<BasicAccounting>(), 0);

    [StructLayout(LayoutKind.Sequential)] private struct BasicAccounting
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            Handle.Dispose();
            foreach (var process in _members) process.Dispose();
            _members.Clear();
        }
    }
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
    [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryProcessIds(SafeFileHandle job, int informationClass, [Out] byte[] ids, uint length, nint returnedLength);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint id);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool member);
}
