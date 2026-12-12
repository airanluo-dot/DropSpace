using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DropSpace.Infrastructure.Processes;
using Microsoft.Win32.SafeHandles;

namespace DropSpace.Infrastructure.Lyrics;

/// <summary>
/// Native resource/lifetime limits, not a security sandbox or network boundary. The job is attached
/// atomically during CreateProcess, before any child code runs. No permissive fallback is allowed.
/// </summary>
internal static class WindowsInferenceProcess
{
    internal const long MaximumMemoryBytes = 3L * 1024 * 1024 * 1024;
    internal const long Hy7BMaximumMemoryBytes = 12L * 1024 * 1024 * 1024;
    private const uint LimitFlags = 0x00000008 | 0x00000100 | 0x00000200 | 0x00002000;

    [SupportedOSPlatform("windows")]
    internal static LocalInferenceProcess Start(ProcessStartInfo start, long memoryLimitBytes = MaximumMemoryBytes,
        bool retainStandardInput = false)
    {
        if (memoryLimitBytes is < 268_435_456 or > Hy7BMaximumMemoryBytes) throw new ArgumentOutOfRangeException(nameof(memoryLimitBytes));
        if (IntPtr.Size != 8) throw new PlatformNotSupportedException("Local inference requires 64-bit Windows.");
        var job = CreateLimitedJob(memoryLimitBytes);
        try
        {
            var child = WindowsJobProcess.Start(start, job, Path.GetDirectoryName(Path.GetFullPath(start.FileName)), retainStandardInput);
            return new LocalInferenceProcess(child.Process, child.Output, child.Errors, child.Input, job);
        }
        catch { job.Dispose(); throw; }
    }

    [SupportedOSPlatform("windows")]
    internal static Task WaitForExitSignalAsync(SafeProcessHandle process) =>
        WindowsJobProcess.WaitForExitSignalAsync(process);

    private static SafeJobHandle CreateLimitedJob(long memoryLimitBytes)
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) { job.Dispose(); throw NativeFailure("Unable to create inference limits."); }
        try
        {
            var limits = new ExtendedLimitInformation
            {
                BasicLimitInformation = new BasicLimitInformation { LimitFlags = LimitFlags, ActiveProcessLimit = 1 },
                ProcessMemoryLimit = (nuint)memoryLimitBytes,
                JobMemoryLimit = (nuint)memoryLimitBytes,
            };
            var length = (uint)Marshal.SizeOf<ExtendedLimitInformation>();
            if (!SetInformationJobObject(job, 9, ref limits, length) ||
                !QueryInformationJobObject(job, 9, out var actual, length, IntPtr.Zero) ||
                actual.BasicLimitInformation.LimitFlags != LimitFlags || actual.BasicLimitInformation.ActiveProcessLimit != 1 ||
                actual.ProcessMemoryLimit != (nuint)memoryLimitBytes || actual.JobMemoryLimit != (nuint)memoryLimitBytes)
                throw NativeFailure("Unable to enforce mandatory inference resource limits.");
            return job;
        }
        catch { job.Dispose(); throw; }
    }

    private static IOException NativeFailure(string message) => new(message, new Win32Exception(Marshal.GetLastWin32Error()));

    private sealed class SafeJobHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        internal long PerProcessUserTimeLimit; internal long PerJobUserTimeLimit; internal uint LimitFlags;
        internal nuint MinimumWorkingSetSize; internal nuint MaximumWorkingSetSize; internal uint ActiveProcessLimit;
        internal nuint Affinity; internal uint PriorityClass; internal uint SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        internal ulong ReadOperationCount; internal ulong WriteOperationCount; internal ulong OtherOperationCount;
        internal ulong ReadTransferCount; internal ulong WriteTransferCount; internal ulong OtherTransferCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        internal BasicLimitInformation BasicLimitInformation; internal IoCounters IoInfo;
        internal nuint ProcessMemoryLimit; internal nuint JobMemoryLimit; internal nuint PeakProcessMemoryUsed; internal nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateJobObjectW")]
    private static extern SafeJobHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeJobHandle job, int informationClass, ref ExtendedLimitInformation information, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeJobHandle job, int informationClass, out ExtendedLimitInformation information, uint size, IntPtr returnedLength);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
