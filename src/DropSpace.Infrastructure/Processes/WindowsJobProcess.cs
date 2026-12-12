using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DropSpace.Infrastructure.Processes;

/// <summary>Launches a suspended child in its owner's job. Only the three
/// child pipe handles are inherited. Callers retain ownership of the job.</summary>
internal static class WindowsJobProcess
{
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;

    [SupportedOSPlatform("windows")]
    internal static (Process Process, StreamReader Output, StreamReader Errors, StreamWriter? Input) Start(
        ProcessStartInfo start, SafeHandle job, string? workingDirectory, bool retainStandardInput)
    {
        Process? process = null;
        StreamReader? output = null;
        StreamReader? errors = null;
        StreamWriter? input = null;
        try
        {
            using var stdout = CreateRedirectedPipe(parentReads: true);
            using var stderr = CreateRedirectedPipe(parentReads: true);
            using var stdin = CreateRedirectedPipe(parentReads: false);
            using var attributes = new ProcessAttributes(job, stdin.Child, stdout.Child, stderr.Child);
            var startup = new StartupInfoEx
            {
                StartupInfo = new StartupInfo
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x00000100,
                    StandardInput = stdin.Child.DangerousGetHandle(),
                    StandardOutput = stdout.Child.DangerousGetHandle(),
                    StandardError = stderr.Child.DangerousGetHandle(),
                },
                AttributeList = attributes.Pointer,
            };
            var environment = Marshal.StringToHGlobalUni(BuildEnvironment(start));
            try
            {
                var command = new StringBuilder(BuildCommandLine(start));
                if (!CreateProcess(Path.GetFullPath(start.FileName), command, IntPtr.Zero, IntPtr.Zero, true,
                    CreateSuspended | CreateUnicodeEnvironment | ExtendedStartupInfoPresent | CreateNoWindow,
                    environment, workingDirectory, ref startup, out var info))
                    throw NativeFailure("Unable to launch worker with mandatory Windows limits.");
                using var nativeProcess = new SafeKernelHandle(info.Process);
                using var thread = new SafeKernelHandle(info.Thread);
                try
                {
                    // The thread is suspended and already inside the job, so even parent failure here
                    // closes the non-inherited job handle and terminates the child.
                    process = Process.GetProcessById(checked((int)info.ProcessId));
                    _ = process.Handle;
                    output = new StreamReader(stdout.TakeParentStream(), Encoding.UTF8);
                    errors = new StreamReader(stderr.TakeParentStream(), Encoding.UTF8);
                    if (retainStandardInput)
                        input = new StreamWriter(stdin.TakeParentStream(), new UTF8Encoding(false)) { AutoFlush = true };
                    else stdin.Parent.Dispose(); // Immediate EOF; no interactive input requested.
                    if (ResumeThread(thread) == uint.MaxValue)
                        throw NativeFailure("Unable to resume bounded worker.");
                    return (process, output, errors, input);
                }
                catch
                {
                    _ = TerminateProcess(nativeProcess, 1);
                    throw;
                }
            }
            finally { Marshal.FreeHGlobal(environment); }
        }
        catch
        {
            output?.Dispose();
            errors?.Dispose();
            input?.Dispose();
            process?.Dispose();
            throw;
        }
        finally { GC.KeepAlive(job); }
    }

    internal static string BuildCommandLine(ProcessStartInfo start) =>
        string.Join(' ', new[] { Path.GetFullPath(start.FileName) }.Concat(start.ArgumentList).Select(QuoteArgument));

    internal static async Task WaitForExitSignalAsync(SafeProcessHandle process, CancellationToken token = default)
    {
        // Process.HasExited (also used by .NET 10 WaitForExitAsync) can observe an
        // exit code before the kernel process object signals. Only that signal
        // confirms termination and image teardown; package leases must survive it.
        // Duplicate the already-open handle, never reopen a possibly recycled PID.
        using var wait = new ProcessExitWaitHandle(process);
        if (wait.WaitOne(0)) return;
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = ThreadPool.RegisterWaitForSingleObject(wait,
            static (state, _) => ((TaskCompletionSource)state!).TrySetResult(), exited,
            Timeout.Infinite, executeOnlyOnce: true);
        try { await exited.Task.WaitAsync(token).ConfigureAwait(false); }
        finally { registration.Unregister(null); }
    }

    internal static string QuoteArgument(string value)
    {
        if (value.Contains('\0')) throw new ArgumentException("A process argument contains a null character.");
        var text = new StringBuilder("\"");
        var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { slashes++; continue; }
            if (character == '"') text.Append('\\', slashes * 2 + 1).Append('"');
            else text.Append('\\', slashes).Append(character);
            slashes = 0;
        }
        return text.Append('\\', slashes * 2).Append('"').ToString();
    }

    private static string BuildEnvironment(ProcessStartInfo start) =>
        string.Join('\0', start.Environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key}={pair.Value}")) + "\0\0";

    private static RedirectedPipe CreateRedirectedPipe(bool parentReads)
    {
        var security = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), InheritHandle = true };
        if (!CreatePipe(out var read, out var write, ref security, 0))
            throw NativeFailure("Unable to create worker streams.");
        var parent = parentReads ? read : write;
        var child = parentReads ? write : read;
        if (!SetHandleInformation(parent, 1, 0))
        {
            read.Dispose(); write.Dispose();
            throw NativeFailure("Unable to restrict worker handle inheritance.");
        }
        return new RedirectedPipe(parent, child, parentReads);
    }

    private static IOException NativeFailure(string message) => new(message, new Win32Exception(Marshal.GetLastWin32Error()));

    private sealed class RedirectedPipe(SafeFileHandle parent, SafeFileHandle child, bool parentReads) : IDisposable
    {
        private bool _transferred;
        internal SafeFileHandle Parent { get; } = parent;
        internal SafeFileHandle Child { get; } = child;
        internal FileStream TakeParentStream()
        {
            var stream = new FileStream(Parent, parentReads ? FileAccess.Read : FileAccess.Write, 4096, isAsync: false);
            _transferred = true;
            return stream;
        }
        public void Dispose() { Child.Dispose(); if (!_transferred) Parent.Dispose(); }
    }

    private sealed class ProcessAttributes : IDisposable
    {
        private IntPtr _handles;
        private IntPtr _job;
        private bool _initialized;
        internal IntPtr Pointer { get; private set; }
        internal ProcessAttributes(SafeHandle job, params SafeFileHandle[] handles)
        {
            try
            {
                nuint size = 0;
                _ = InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
                if (size == 0) throw NativeFailure("Windows process attributes are unavailable.");
                Pointer = Marshal.AllocHGlobal(checked((nint)size));
                if (!InitializeProcThreadAttributeList(Pointer, 2, 0, ref size))
                    throw NativeFailure("Unable to initialize worker process attributes.");
                _initialized = true;
                _job = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(_job, job.DangerousGetHandle());
                _handles = Marshal.AllocHGlobal(IntPtr.Size * handles.Length);
                for (var index = 0; index < handles.Length; index++)
                    Marshal.WriteIntPtr(_handles, index * IntPtr.Size, handles[index].DangerousGetHandle());
                if (!UpdateProcThreadAttribute(Pointer, 0, 0x0002000D, _job, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero) ||
                    !UpdateProcThreadAttribute(Pointer, 0, 0x00020002, _handles, (nuint)(IntPtr.Size * handles.Length), IntPtr.Zero, IntPtr.Zero))
                    throw NativeFailure("Windows cannot enforce the worker job and handle restrictions.");
            }
            catch { Dispose(); throw; }
        }
        public void Dispose()
        {
            if (_initialized) DeleteProcThreadAttributeList(Pointer);
            Marshal.FreeHGlobal(Pointer); Marshal.FreeHGlobal(_handles); Marshal.FreeHGlobal(_job);
            Pointer = IntPtr.Zero; _handles = IntPtr.Zero; _job = IntPtr.Zero; _initialized = false;
        }
    }

    private sealed class ProcessExitWaitHandle : WaitHandle
    {
        internal ProcessExitWaitHandle(SafeProcessHandle process)
        {
            var currentProcess = GetCurrentProcess();
            if (!DuplicateHandle(currentProcess, process, currentProcess, out var duplicate,
                    0, false, 0x00000002 /* DUPLICATE_SAME_ACCESS */))
            {
                var error = NativeFailure("Unable to retain the process exit signal.");
                duplicate.Dispose();
                throw error;
            }
            SafeWaitHandle = duplicate;
        }
    }
    private sealed class SafeKernelHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal SafeKernelHandle(IntPtr value) : base(true) => SetHandle(value);
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { internal int Length; internal IntPtr Descriptor; [MarshalAs(UnmanagedType.Bool)] internal bool InheritHandle; }
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        internal int Size; internal IntPtr Reserved; internal IntPtr Desktop; internal IntPtr Title;
        internal uint X; internal uint Y; internal uint XSize; internal uint YSize; internal uint XCountChars;
        internal uint YCountChars; internal uint FillAttribute; internal uint Flags; internal ushort ShowWindow;
        internal ushort ReservedBytes; internal IntPtr ReservedPointer; internal IntPtr StandardInput;
        internal IntPtr StandardOutput; internal IntPtr StandardError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { internal StartupInfo StartupInfo; internal IntPtr AttributeList; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { internal IntPtr Process; internal IntPtr Thread; internal uint ProcessId; internal uint ThreadId; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref SecurityAttributes attributes, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, IntPtr value, nuint size, IntPtr previous, IntPtr returnedSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment, string? directory, ref StartupInfoEx startup, out ProcessInformation process);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeKernelHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeKernelHandle process, uint exitCode);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess, SafeProcessHandle source, IntPtr targetProcess,
        out SafeWaitHandle target, uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint options);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
