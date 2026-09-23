using Microsoft.Win32.SafeHandles;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public sealed class BoundedGateProcessResult
{
    public BoundedGateJobSnapshot BeforeTermination { get; set; }
    public int ProcessId { get; set; }
    public int? ExitCode { get; set; }
    public bool TimedOut { get; set; }
    public bool CleanupConfirmed { get; set; }
    public bool DescendantsTerminated { get; set; }
    public ulong PeakJobMemoryBytes { get; set; }
    public ulong AppliedJobMemoryLimitBytes { get; set; }
    public string Stdout { get; set; } = "";
    public string Stderr { get; set; } = "";
    public bool OutputTruncated { get; set; }
    public long DurationMilliseconds { get; set; }
    public DateTime StartedUtc { get; set; }
    public string Error { get; set; } = "";
}

public sealed class BoundedGateJobSnapshot
{
    public uint ActiveProcesses { get; set; }
    public uint AssignedProcesses { get; set; }
    public uint ListedProcesses { get; set; }
    public bool Truncated { get; set; }
    public int QueryError { get; set; }
    public string Error { get; set; } = "";
    public BoundedGateJobProcess[] Processes { get; set; } = Array.Empty<BoundedGateJobProcess>();
}

public sealed class BoundedGateJobProcess
{
    public uint ProcessId { get; set; }
    public bool IsRoot { get; set; }
    public bool MembershipConfirmed { get; set; }
    public bool? Signaled { get; set; }
    public uint? ExitCode { get; set; }
    public string ImageName { get; set; } = "";
    public int QueryError { get; set; }
}

public static partial class BoundedGateProcess
{
    private const uint CREATE_SUSPENDED = 0x00000004;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint STARTF_USESTDHANDLES = 0x00000100;
    private const uint HANDLE_FLAG_INHERIT = 0x00000001;
    private const uint JOB_OBJECT_LIMIT_JOB_MEMORY = 0x00000200;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    private const uint WAIT_OBJECT_0 = 0;
    private const uint WAIT_TIMEOUT = 258;
    private const int JobObjectBasicAccountingInformation = 1;
    private const int JobObjectExtendedLimitInformation = 9;
    private const int JobObjectBasicProcessIdList = 3;
    private static readonly IntPtr PROC_THREAD_ATTRIBUTE_HANDLE_LIST = new IntPtr(0x00020002);

    public static BoundedGateProcessResult Run(string exe, string[] args, string cwd,
        int timeoutSeconds, long memoryLimitBytes, int logLimitBytes)
        => RunCore(exe, args, cwd, timeoutSeconds, memoryLimitBytes, logLimitBytes, null);

    private static BoundedGateProcessResult RunCore(string exe, string[] args, string cwd,
        int timeoutSeconds, long memoryLimitBytes, int logLimitBytes,
        Action<IntPtr, IntPtr, int, Func<long>> completeOwnedService)
    {
        var result = new BoundedGateProcessResult { StartedUtc = DateTime.UtcNow };
        var timer = Stopwatch.StartNew();
        IntPtr job = IntPtr.Zero, process = IntPtr.Zero, thread = IntPtr.Zero;
        IntPtr stdin = IntPtr.Zero, stdoutRead = IntPtr.Zero, stdoutWrite = IntPtr.Zero;
        IntPtr stderrRead = IntPtr.Zero, stderrWrite = IntPtr.Zero;
        IntPtr attributes = IntPtr.Zero, handleList = IntPtr.Zero;
        bool attributesInitialized = false, assigned = false;
        CaptureDrain stdoutDrain = null, stderrDrain = null;
        var budget = new OutputBudget(logLimitBytes);
        try
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) throw new PlatformNotSupportedException("Windows is required.");
            if (string.IsNullOrWhiteSpace(exe) || args == null || string.IsNullOrWhiteSpace(cwd)) throw new ArgumentException("Executable, arguments, and working directory are required.");
            if (timeoutSeconds <= 0 || memoryLimitBytes <= 0 || logLimitBytes <= 0) throw new ArgumentOutOfRangeException("Bounds must be positive.");
            exe = Path.GetFullPath(exe); cwd = Path.GetFullPath(cwd);
            if (!File.Exists(exe) || !Directory.Exists(cwd)) throw new FileNotFoundException("Executable or working directory is missing.");

            job = CreateJobObjectW(IntPtr.Zero, null);
            DemandHandle(job, "CreateJobObject");
            ConfigureJob(job, memoryLimitBytes);
            JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits;
            if (!QueryInformationJobObject(job, JobObjectExtendedLimitInformation, out limits,
                    (uint)Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)), IntPtr.Zero))
                ThrowNative("Read back job limits");
            if ((ulong)limits.JobMemoryLimit != (ulong)memoryLimitBytes ||
                (limits.BasicLimitInformation.LimitFlags & (JOB_OBJECT_LIMIT_JOB_MEMORY | JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE)) !=
                (JOB_OBJECT_LIMIT_JOB_MEMORY | JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE))
                throw new InvalidOperationException("Job limits were not applied.");
            result.AppliedJobMemoryLimitBytes = (ulong)limits.JobMemoryLimit;
            CreateOwnedPipe(out stdoutRead, out stdoutWrite);
            CreateOwnedPipe(out stderrRead, out stderrWrite);
            var inputSecurity = InheritableSecurity();
            stdin = CreateFileW("NUL", 0x80000000, 0x1 | 0x2, ref inputSecurity, 3, 0, IntPtr.Zero);
            DemandHandle(stdin, "Open NUL");

            nuint attributeBytes = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attributeBytes);
            if (attributeBytes == 0) ThrowNative("Size startup attribute list");
            attributes = Marshal.AllocHGlobal(checked((int)attributeBytes));
            if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref attributeBytes)) ThrowNative("Initialize startup attribute list");
            attributesInitialized = true;
            handleList = Marshal.AllocHGlobal(IntPtr.Size * 3);
            Marshal.WriteIntPtr(handleList, 0, stdin);
            Marshal.WriteIntPtr(handleList, IntPtr.Size, stdoutWrite);
            Marshal.WriteIntPtr(handleList, IntPtr.Size * 2, stderrWrite);
            if (!UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                    handleList, (nuint)(IntPtr.Size * 3), IntPtr.Zero, IntPtr.Zero))
                ThrowNative("Restrict inherited handles");

            var startup = new STARTUPINFOEX();
            startup.StartupInfo.cb = (uint)Marshal.SizeOf(typeof(STARTUPINFOEX));
            startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
            startup.StartupInfo.hStdInput = stdin;
            startup.StartupInfo.hStdOutput = stdoutWrite;
            startup.StartupInfo.hStdError = stderrWrite;
            startup.lpAttributeList = attributes;
            PROCESS_INFORMATION created;
            var commandLine = new StringBuilder(Quote(exe) + BuildArguments(args));
            bool createdSuccessfully = CreateProcessW(exe, commandLine, IntPtr.Zero, IntPtr.Zero, true,
                    CREATE_SUSPENDED | CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT,
                    IntPtr.Zero, cwd, ref startup, out created);
            process = created.hProcess; thread = created.hThread;
            if (!createdSuccessfully) ThrowNative("CreateProcess");
            result.ProcessId = checked((int)created.dwProcessId);
            if (!AssignProcessToJobObject(job, process)) ThrowNative("AssignProcessToJobObject");
            assigned = true;
            if (timer.ElapsedMilliseconds >= timeoutSeconds * 1000L)
            {
                result.TimedOut = true;
                throw new TimeoutException("The execution deadline expired before the worker could resume.");
            }
            if (ResumeThread(thread) == uint.MaxValue) ThrowNative("ResumeThread");
            Close(ref thread); Close(ref stdoutWrite); Close(ref stderrWrite); Close(ref stdin);
            stdoutDrain = StartDrain(stdoutRead, budget); stdoutRead = IntPtr.Zero;
            stderrDrain = StartDrain(stderrRead, budget); stderrRead = IntPtr.Zero;

            uint wait = WaitUntilDeadline(timeoutSeconds * 1000L,
                () => timer.ElapsedMilliseconds, milliseconds => WaitForSingleObject(process, milliseconds));
            if (wait == WAIT_TIMEOUT)
            {
                result.TimedOut = true;
                result.BeforeTermination = CaptureJobSnapshot(job, result.ProcessId);
                result.DescendantsTerminated = TerminateJobObject(job, 1460);
                if (!result.DescendantsTerminated) AppendError(result, "Timed-out job termination failed (Win32 " + Marshal.GetLastWin32Error() + ").");
            }
            else if (wait != WAIT_OBJECT_0) ThrowNative("WaitForSingleObject");
            else
            {
                uint code;
                if (!GetExitCodeProcess(process, out code)) ThrowNative("GetExitCodeProcess");
                result.ExitCode = unchecked((int)code);
                if (completeOwnedService != null)
                    completeOwnedService(job, process, result.ProcessId, () => timer.ElapsedMilliseconds);
                uint accounting = DrainExitedJobAccounting(timeoutSeconds * 1000L,
                    () => timer.ElapsedMilliseconds, () =>
                    {
                        uint active;
                        if (!QueryActive(job, out active)) ThrowNative("Query job accounting");
                        return active;
                    }, milliseconds => Thread.Sleep(milliseconds));
                if (accounting != WAIT_OBJECT_0)
                {
                    if (accounting == WAIT_TIMEOUT) result.TimedOut = true;
                    result.BeforeTermination = CaptureJobSnapshot(job, result.ProcessId);
                    result.DescendantsTerminated = TerminateJobObject(job, 1460);
                    if (!result.DescendantsTerminated) AppendError(result, "Descendant termination failed (Win32 " + Marshal.GetLastWin32Error() + ").");
                }
            }
            result.CleanupConfirmed = ConfirmCleanup(process, job, 5000);
            if (!result.CleanupConfirmed) AppendError(result, "Owned process cleanup was not confirmed within five seconds.");
            QueryPeak(job, result);
        }
        catch (Exception error)
        {
            if (error is TimeoutException) result.TimedOut = true;
            AppendError(result, error.Message);
            if (assigned && Usable(job) && result.BeforeTermination == null)
            {
                try { result.BeforeTermination = CaptureJobSnapshot(job, result.ProcessId); }
                catch { /* Diagnostic failure must not skip owned-job termination. */ }
            }
            bool terminated;
            if (assigned && Usable(job))
            {
                terminated = TerminateJobObject(job, 1460);
                result.DescendantsTerminated = terminated;
            }
            else terminated = !Usable(process) || TerminateProcess(process, 1460);
            if (!terminated) AppendError(result, "Owned process termination failed (Win32 " + Marshal.GetLastWin32Error() + ").");
            if (Usable(process) || Usable(job))
            {
                result.CleanupConfirmed = ConfirmCleanup(process, job, 5000);
                if (!result.CleanupConfirmed) AppendError(result, "Owned process cleanup was not confirmed within five seconds.");
            }
            QueryPeak(job, result);
        }
        finally
        {
            Close(ref stdin); Close(ref stdoutWrite); Close(ref stderrWrite);
            if (assigned && !result.CleanupConfirmed && Usable(job) && !TerminateJobObject(job, 1460))
                AppendError(result, "Final job termination failed (Win32 " + Marshal.GetLastWin32Error() + ").");
            else if (!assigned && Usable(process) && !TerminateProcess(process, 1460))
                AppendError(result, "Final process termination failed (Win32 " + Marshal.GetLastWin32Error() + ").");
            Close(ref thread); Close(ref process); Close(ref job);
            Close(ref stdoutRead); Close(ref stderrRead);
            if (attributesInitialized) DeleteProcThreadAttributeList(attributes);
            if (attributes != IntPtr.Zero) Marshal.FreeHGlobal(attributes);
            if (handleList != IntPtr.Zero) Marshal.FreeHGlobal(handleList);
            SettleDrains(stdoutDrain, stderrDrain, result);
            result.OutputTruncated = budget.Truncated;
            result.DurationMilliseconds = timer.ElapsedMilliseconds;
        }
        return result;
    }

    private static uint WaitUntilDeadline(long deadlineMilliseconds, Func<long> elapsed, Func<uint, uint> wait)
    {
        // Windows waits exclude time in low-power states. Recheck our monotonic
        // deadline after every short wait, including a signaled process exit.
        // A late success must not turn an exceeded deadline into a passing gate.
        while (true)
        {
            long remaining = deadlineMilliseconds - elapsed();
            if (remaining <= 0) return WAIT_TIMEOUT;
            uint result = wait((uint)Math.Min(remaining, 250L));
            if (result != WAIT_OBJECT_0 && result != WAIT_TIMEOUT) return result;
            if (elapsed() >= deadlineMilliseconds) return WAIT_TIMEOUT;
            if (result == WAIT_OBJECT_0) return result;
        }
    }

    private static uint DrainExitedJobAccounting(long deadlineMilliseconds, Func<long> elapsed,
        Func<uint> queryActive, Action<int> pause)
    {
        // A signaled root can briefly remain in job accounting after the PID list
        // is empty. Allow only a short drain, never a new execution timeout.
        long started = elapsed();
        while (true)
        {
            long beforeQuery = elapsed();
            if (beforeQuery >= deadlineMilliseconds) return WAIT_TIMEOUT;
            if (beforeQuery - started > 100L) return 1;
            uint active = queryActive();
            long now = elapsed();
            if (now >= deadlineMilliseconds) return WAIT_TIMEOUT;
            if (now - started > 100L) return 1;
            if (active == 0) return WAIT_OBJECT_0;
            long drainRemaining = 100L - (now - started);
            if (drainRemaining <= 0) return 1; // Persistent activity; terminate the job.
            pause((int)Math.Min(10L, Math.Min(drainRemaining, deadlineMilliseconds - now)));
        }
    }

    private sealed class CaptureDrain
    {
        internal readonly SafeFileHandle Handle;
        internal readonly Task<byte[]> Task;
        internal string Error = "";
        internal CaptureDrain(IntPtr handle, OutputBudget budget)
        {
            Handle = new SafeFileHandle(handle, true);
            Task = System.Threading.Tasks.Task.Run(() =>
            {
                using (Handle)
                using (var kept = new MemoryStream())
                {
                    try
                    {
                        using (var stream = new FileStream(Handle, FileAccess.Read, 4096, false))
                        {
                            var buffer = new byte[8192];
                            int read;
                            while ((read = stream.Read(buffer, 0, buffer.Length)) != 0)
                            {
                                int accepted = budget.Take(read);
                                if (accepted != 0) kept.Write(buffer, 0, accepted);
                            }
                        }
                    }
                    catch (Exception error) when (error is IOException || error is ObjectDisposedException)
                    { Error = error.Message; }
                    return kept.ToArray();
                }
            });
        }
    }

    private static CaptureDrain StartDrain(IntPtr handle, OutputBudget budget) => new CaptureDrain(handle, budget);

    private static void SettleDrains(CaptureDrain stdout, CaptureDrain stderr, BoundedGateProcessResult result)
    {
        var tasks = new[] { stdout == null ? Task.CompletedTask : stdout.Task,
                            stderr == null ? Task.CompletedTask : stderr.Task };
        Task all = Task.WhenAll(tasks);
        bool settled = Task.WhenAny(all, Task.Delay(2000)).GetAwaiter().GetResult() == all;
        if (!settled)
        {
            if (stdout != null) stdout.Handle.Dispose();
            if (stderr != null) stderr.Handle.Dispose();
            settled = Task.WhenAny(all, Task.Delay(1000)).GetAwaiter().GetResult() == all;
        }
        if (!settled) AppendError(result, "Output capture did not settle after owned handles were closed.");
        if (all.IsFaulted) AppendError(result, "Output capture task failed: " + all.Exception.GetBaseException().Message);
        if (stdout != null && stdout.Error.Length != 0) AppendError(result, "Stdout capture failed: " + stdout.Error);
        if (stderr != null && stderr.Error.Length != 0) AppendError(result, "Stderr capture failed: " + stderr.Error);
        try
        {
            if (stdout != null && stdout.Task.IsCompletedSuccessfully) result.Stdout = Encoding.UTF8.GetString(stdout.Task.Result);
            if (stderr != null && stderr.Task.IsCompletedSuccessfully) result.Stderr = Encoding.UTF8.GetString(stderr.Task.Result);
        }
        catch (Exception error) { AppendError(result, "Output capture failed: " + error.GetBaseException().Message); }
    }

    private sealed class OutputBudget
    {
        private readonly object gate = new object();
        private int remaining;
        internal bool Truncated { get; private set; }
        internal OutputBudget(int limit) { remaining = Math.Max(0, limit); }
        internal int Take(int requested)
        {
            lock (gate)
            {
                int accepted = Math.Min(remaining, requested);
                remaining -= accepted;
                if (accepted != requested) Truncated = true;
                return accepted;
            }
        }
    }

    private static void CreateOwnedPipe(out IntPtr read, out IntPtr write)
    {
        var security = InheritableSecurity();
        if (!CreatePipe(out read, out write, ref security, 0)) ThrowNative("CreatePipe");
        if (!SetHandleInformation(read, HANDLE_FLAG_INHERIT, 0))
        {
            CloseHandle(read); CloseHandle(write); read = write = IntPtr.Zero;
            ThrowNative("Protect pipe read handle");
        }
    }

    private static SECURITY_ATTRIBUTES InheritableSecurity() => new SECURITY_ATTRIBUTES
    { nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES)), bInheritHandle = true };

    private static void ConfigureJob(IntPtr job, long memoryLimit)
    {
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_JOB_MEMORY;
        info.JobMemoryLimit = checked((nuint)memoryLimit);
        int size = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
        IntPtr pointer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, pointer, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, pointer, (uint)size)) ThrowNative("Configure job limits");
        }
        finally { Marshal.FreeHGlobal(pointer); }
    }

    private static bool ConfirmCleanup(IntPtr process, IntPtr job, int milliseconds)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            bool processDone = !Usable(process) || WaitForSingleObject(process, 0) == WAIT_OBJECT_0;
            uint active = 0;
            bool jobDone = !Usable(job) || (QueryActive(job, out active) && active == 0);
            if (processDone && jobDone) return true;
            Thread.Sleep(20);
        } while (timer.ElapsedMilliseconds < milliseconds);
        return false;
    }

    // Diagnostic only: this never changes whether the owned job is terminated.
    // No machine-wide enumeration, command lines, unbounded buffer growth or waits.
    private static BoundedGateJobSnapshot CaptureJobSnapshot(IntPtr job, int rootPid)
    {
        var snapshot = new BoundedGateJobSnapshot();
        IntPtr buffer = IntPtr.Zero;
        try
        {
            uint active;
            if (QueryActive(job, out active)) snapshot.ActiveProcesses = active;
            else snapshot.QueryError = Marshal.GetLastWin32Error();
            const int capacity = 64;
            int size = checked(8 + capacity * IntPtr.Size);
            buffer = Marshal.AllocHGlobal(size);
            // A failed query must not expose uninitialized allocation contents.
            Marshal.Copy(new byte[size], 0, buffer, size);
            bool queried = QueryInformationJobObject(job, JobObjectBasicProcessIdList, buffer, (uint)size, IntPtr.Zero);
            int error = queried ? 0 : Marshal.GetLastWin32Error();
            if (!queried && error != 234) { snapshot.QueryError = error; return snapshot; }
            snapshot.AssignedProcesses = unchecked((uint)Marshal.ReadInt32(buffer, 0));
            snapshot.ListedProcesses = unchecked((uint)Marshal.ReadInt32(buffer, 4));
            snapshot.Truncated = !queried || snapshot.ListedProcesses > capacity || snapshot.AssignedProcesses > snapshot.ListedProcesses;
            if (!queried) snapshot.QueryError = error;
            int count = (int)Math.Min(snapshot.ListedProcesses, (uint)capacity);
            var processes = new BoundedGateJobProcess[count];
            var timer = Stopwatch.StartNew();
            int collected = 0;
            for (; collected < count; collected++)
            {
                if (timer.ElapsedMilliseconds >= 100) { snapshot.Truncated = true; break; }
                ulong raw = unchecked((ulong)Marshal.ReadIntPtr(buffer, 8 + collected * IntPtr.Size).ToInt64());
                if (raw > uint.MaxValue) { snapshot.Error = "Invalid job process identifier."; snapshot.Truncated = true; break; }
                var item = new BoundedGateJobProcess { ProcessId = (uint)raw, IsRoot = raw == (uint)rootPid };
                processes[collected] = item;
                IntPtr member = OpenProcess(0x00100000 | 0x00001000, false, item.ProcessId); // SYNCHRONIZE | QUERY_LIMITED_INFORMATION
                if (!Usable(member)) { item.QueryError = Marshal.GetLastWin32Error(); continue; }
                try
                {
                    bool belongs;
                    if (!IsProcessInJob(member, job, out belongs)) { item.QueryError = Marshal.GetLastWin32Error(); continue; }
                    item.MembershipConfirmed = belongs;
                    if (!belongs) continue; // PID reuse is not evidence about this job.
                    uint state = WaitForSingleObject(member, 0);
                    if (state == WAIT_OBJECT_0 || state == WAIT_TIMEOUT) item.Signaled = state == WAIT_OBJECT_0;
                    else item.QueryError = Marshal.GetLastWin32Error();
                    uint exitCode;
                    if (GetExitCodeProcess(member, out exitCode)) item.ExitCode = exitCode;
                    else item.QueryError = Marshal.GetLastWin32Error();
                    var image = new StringBuilder(1024); uint characters = 1024;
                    if (QueryFullProcessImageNameW(member, 0, image, ref characters)) item.ImageName = Path.GetFileName(image.ToString());
                    else item.QueryError = Marshal.GetLastWin32Error();
                }
                finally { Close(ref member); }
            }
            if (collected != processes.Length) Array.Resize(ref processes, collected);
            snapshot.Processes = processes;
        }
        catch (Exception error) { snapshot.Error = error.GetType().Name; }
        finally { if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer); }
        return snapshot;
    }

    private static bool QueryActive(IntPtr job, out uint active)
    {
        JOBOBJECT_BASIC_ACCOUNTING_INFORMATION info;
        bool ok = QueryInformationJobObject(job, JobObjectBasicAccountingInformation, out info,
            (uint)Marshal.SizeOf(typeof(JOBOBJECT_BASIC_ACCOUNTING_INFORMATION)), IntPtr.Zero);
        active = ok ? info.ActiveProcesses : 0;
        return ok;
    }

    private static void QueryPeak(IntPtr job, BoundedGateProcessResult result)
    {
        if (!Usable(job)) return;
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION info;
        if (QueryInformationJobObject(job, JobObjectExtendedLimitInformation, out info,
                (uint)Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)), IntPtr.Zero))
            result.PeakJobMemoryBytes = (ulong)info.PeakJobMemoryUsed;
    }

    private static string BuildArguments(string[] args)
    {
        var builder = new StringBuilder();
        foreach (string argument in args) builder.Append(' ').Append(Quote(argument ?? ""));
        return builder.ToString();
    }

    private static string Quote(string value)
    {
        if (value.Length != 0 && value.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return value;
        var result = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') { result.Append('\\', slashes * 2 + 1).Append('"'); slashes = 0; continue; }
            result.Append('\\', slashes).Append(c); slashes = 0;
        }
        result.Append('\\', slashes * 2).Append('"');
        return result.ToString();
    }

    private static void DemandHandle(IntPtr handle, string operation) { if (!Usable(handle)) ThrowNative(operation); }
    private static bool Usable(IntPtr handle) => handle != IntPtr.Zero && handle != new IntPtr(-1);
    private static void Close(ref IntPtr handle) { if (Usable(handle)) CloseHandle(handle); handle = IntPtr.Zero; }
    private static void AppendError(BoundedGateProcessResult result, string message)
    { result.Error = result.Error.Length == 0 ? message : result.Error + " " + message; }
    private static void ThrowNative(string operation) { throw new InvalidOperationException(operation + " failed (Win32 " + Marshal.GetLastWin32Error() + ")."); }

    [StructLayout(LayoutKind.Sequential)] private struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct STARTUPINFO { public uint cb; public string lpReserved, lpDesktop, lpTitle; public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags; public ushort wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError; }
    [StructLayout(LayoutKind.Sequential)] private struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr lpAttributeList; }
    [StructLayout(LayoutKind.Sequential)] private struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public uint dwProcessId, dwThreadId; }
    [StructLayout(LayoutKind.Sequential)] private struct IO_COUNTERS { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [StructLayout(LayoutKind.Sequential)] private struct JOBOBJECT_BASIC_LIMIT_INFORMATION { public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags; public nuint MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit; public nuint Affinity; public uint PriorityClass, SchedulingClass; }
    [StructLayout(LayoutKind.Sequential)] private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION { public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation; public IO_COUNTERS IoInfo; public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed; }
    [StructLayout(LayoutKind.Sequential)] private struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION { public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime; public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses; }

    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreatePipe(out IntPtr read, out IntPtr write, ref SECURITY_ATTRIBUTES attributes, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObjectW(IntPtr attributes, string name);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION info, uint length, IntPtr returned);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, out JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint length, IntPtr returned);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length, IntPtr returned);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsProcessInJob(IntPtr process, IntPtr job, [MarshalAs(UnmanagedType.Bool)] out bool result);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder name, ref uint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateProcessW(string application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, IntPtr environment, string currentDirectory, ref STARTUPINFOEX startup, out PROCESS_INFORMATION information);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TerminateJobObject(IntPtr job, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr CreateFileW(string name, uint access, uint sharing, ref SECURITY_ATTRIBUTES security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, nuint size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
}
