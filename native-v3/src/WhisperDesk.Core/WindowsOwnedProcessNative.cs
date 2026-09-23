using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;

namespace WhisperDesk.Core;

internal readonly record struct OwnedPipeHandles(nint Read, nint Write);
internal readonly record struct OwnedStartupStorage(
    nint AttributeList, nint HandleList, bool AttributeListInitialized);
internal readonly record struct OwnedCreatedProcess(nint ProcessHandle, nint ThreadHandle, int ProcessId);

internal enum OwnedNativeWaitResult : byte
{
    Signaled = 1,
    Timeout = 2,
    Failed = 3
}

internal interface IWindowsOwnedProcessNative
{
    bool IsSupported { get; }
    bool TryCreatePipe(out OwnedPipeHandles handles);
    bool TrySetHandleNonInheritable(nint handle);
    bool TryOpenNullInput(out nint handle);
    bool TryCreateJob(out nint handle);
    bool TryConfigureKillOnCloseJob(nint job);
    bool TryAllocateStartupStorage(nint stdin, nint stdoutWrite, nint stderrWrite,
        out OwnedStartupStorage storage);
    bool TryCreateSuspended(string applicationName, string commandLine, string? workingDirectory,
        nint stdin, nint stdoutWrite, nint stderrWrite, OwnedStartupStorage storage,
        out OwnedCreatedProcess process);
    bool TryAssignProcessToJob(nint job, nint process);
    bool TryResumeThread(nint thread);
    bool TryTerminateProcess(nint process, uint exitCode);
    bool TryTerminateJob(nint job, uint exitCode);
    OwnedNativeWaitResult WaitForSingleObject(nint handle, uint milliseconds);
    bool TryQueryJobActiveProcesses(nint job, out uint activeProcesses);
    bool TryGetExitCode(nint process, out int exitCode);
    Stream CreateBorrowedReadStream(nint handle, OwnedProcessOutputMode outputMode, bool standardError);
    bool TryCloseHandle(nint handle);
    bool TryReleaseStartupStorage(OwnedStartupStorage storage);
}

internal sealed class WindowsOwnedProcessNative : IWindowsOwnedProcessNative
{
    private const uint HandleFlagInherit = 0x00000001;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectBasicAccountingInformation = 1;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateNoWindow = 0x08000000;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint StartfUseStdHandles = 0x00000100;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 258;
    private static readonly nint ProcThreadAttributeHandleList = new(0x00020002);

    internal static WindowsOwnedProcessNative Instance { get; } = new();
    private WindowsOwnedProcessNative() { }

    public bool IsSupported => OperatingSystem.IsWindows();

    public bool TryCreatePipe(out OwnedPipeHandles handles)
    {
        var security = new SECURITY_ATTRIBUTES
        {
            nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
            bInheritHandle = true
        };
        var success = CreatePipe(out var read, out var write, ref security, 0);
        handles = new(read, write);
        return success;
    }

    public bool TrySetHandleNonInheritable(nint handle) =>
        SetHandleInformation(handle, HandleFlagInherit, 0);

    public bool TryOpenNullInput(out nint handle)
    {
        var security = new SECURITY_ATTRIBUTES
        {
            nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
            bInheritHandle = true
        };
        handle = CreateFileW("NUL", 0x80000000, 0x1 | 0x2, ref security, 3, 0, 0);
        return IsUsable(handle);
    }

    public bool TryCreateJob(out nint handle)
    {
        handle = CreateJobObjectW(0, null);
        return IsUsable(handle);
    }

    public bool TryConfigureKillOnCloseJob(nint job)
    {
        var information = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        information.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var pointer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(information, pointer, false);
            return SetInformationJobObject(job, JobObjectExtendedLimitInformation, pointer, (uint)size);
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    public bool TryAllocateStartupStorage(nint stdin, nint stdoutWrite, nint stderrWrite,
        out OwnedStartupStorage storage)
    {
        nint attributes = 0;
        nint handles = 0;
        var initialized = false;
        storage = default;
        try
        {
            nuint bytes = 0;
            _ = InitializeProcThreadAttributeList(0, 1, 0, ref bytes);
            if (bytes == 0) return false;
            attributes = Marshal.AllocHGlobal(checked((int)bytes));
            storage = new(attributes, 0, false);
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref bytes)) return false;
            initialized = true;
            handles = Marshal.AllocHGlobal(IntPtr.Size * 3);
            storage = new(attributes, handles, true);
            Marshal.WriteIntPtr(handles, 0, stdin);
            Marshal.WriteIntPtr(handles, IntPtr.Size, stdoutWrite);
            Marshal.WriteIntPtr(handles, IntPtr.Size * 2, stderrWrite);
            return UpdateProcThreadAttribute(attributes, 0, ProcThreadAttributeHandleList, handles,
                (nuint)(IntPtr.Size * 3), 0, 0);
        }
        catch (Exception error) when (error is ArgumentException or ArithmeticException or OutOfMemoryException)
        {
            storage = new(attributes, handles, initialized);
            return false;
        }
    }

    public bool TryCreateSuspended(string applicationName, string commandLine, string? workingDirectory,
        nint stdin, nint stdoutWrite, nint stderrWrite, OwnedStartupStorage storage,
        out OwnedCreatedProcess process)
    {
        var startup = new STARTUPINFOEX
        {
            StartupInfo = new STARTUPINFO
            {
                cb = (uint)Marshal.SizeOf<STARTUPINFOEX>(),
                dwFlags = StartfUseStdHandles,
                hStdInput = stdin,
                hStdOutput = stdoutWrite,
                hStdError = stderrWrite
            },
            lpAttributeList = storage.AttributeList
        };
        var mutableCommandLine = new StringBuilder(commandLine);
        var success = CreateProcessW(applicationName, mutableCommandLine, 0, 0, true,
            CreateSuspended | CreateNoWindow | ExtendedStartupInfoPresent, 0, workingDirectory,
            ref startup, out var information);
        if (!success || information.dwProcessId == 0 || information.dwProcessId > int.MaxValue)
        {
            process = new(information.hProcess, information.hThread, 0);
            return false;
        }
        process = new(information.hProcess, information.hThread, checked((int)information.dwProcessId));
        return true;
    }

    public bool TryAssignProcessToJob(nint job, nint process) => AssignProcessToJobObject(job, process);
    public bool TryResumeThread(nint thread) => ResumeThread(thread) != uint.MaxValue;
    public bool TryTerminateProcess(nint process, uint exitCode) => TerminateProcess(process, exitCode);
    public bool TryTerminateJob(nint job, uint exitCode) => TerminateJobObject(job, exitCode);

    public OwnedNativeWaitResult WaitForSingleObject(nint handle, uint milliseconds) =>
        WaitForSingleObjectNative(handle, milliseconds) switch
        {
            WaitObject0 => OwnedNativeWaitResult.Signaled,
            WaitTimeout => OwnedNativeWaitResult.Timeout,
            _ => OwnedNativeWaitResult.Failed
        };

    public bool TryQueryJobActiveProcesses(nint job, out uint activeProcesses)
    {
        var success = QueryInformationJobObject(job, JobObjectBasicAccountingInformation,
            out var information, (uint)Marshal.SizeOf<JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(), 0);
        activeProcesses = success ? information.ActiveProcesses : 0;
        return success;
    }

    public bool TryGetExitCode(nint process, out int exitCode)
    {
        var success = GetExitCodeProcess(process, out var value);
        exitCode = unchecked((int)value);
        return success;
    }

    public Stream CreateBorrowedReadStream(nint handle, OwnedProcessOutputMode outputMode, bool standardError) =>
        new FileStream(new SafeFileHandle(handle, ownsHandle: false), FileAccess.Read, 4096, isAsync: false);

    public bool TryCloseHandle(nint handle) => !IsUsable(handle) || CloseHandle(handle);

    public bool TryReleaseStartupStorage(OwnedStartupStorage storage)
    {
        try
        {
            if (storage.AttributeList != 0)
            {
                if (storage.AttributeListInitialized)
                    DeleteProcThreadAttributeList(storage.AttributeList);
                Marshal.FreeHGlobal(storage.AttributeList);
            }
            if (storage.HandleList != 0) Marshal.FreeHGlobal(storage.HandleList);
            return true;
        }
        catch (Exception error) when (error is ArgumentException or OutOfMemoryException)
        {
            return false;
        }
    }

    private static bool IsUsable(nint handle) => handle != 0 && handle != new nint(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public nint lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public uint cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public nint lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out nint read, out nint write,
        ref SECURITY_ATTRIBUTES attributes, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(nint handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateJobObjectW(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(nint job, int infoClass, nint info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(nint job, int infoClass,
        out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION information, uint length, nint returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine,
        nint processAttributes, nint threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint flags, nint environment, string? currentDirectory, ref STARTUPINFOEX startup,
        out PROCESS_INFORMATION information);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(nint thread);

    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "WaitForSingleObject")]
    private static extern uint WaitForSingleObjectNative(nint handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(nint process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(nint process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(nint job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateFileW(string name, uint access, uint sharing,
        ref SECURITY_ATTRIBUTES security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count,
        uint flags, ref nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nint attribute,
        nint value, nuint size, nint previous, nint returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
