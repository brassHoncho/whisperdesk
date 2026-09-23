using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

// Loaded together with BoundedGateProcess.cs only by the explicit compiler worker.
// Generic Run neither creates this lease nor permits service retirement.
public sealed class CompilerToolchainLease : IDisposable
{
    private readonly FileStream compiler;
    private readonly FileStream auxiliary;
    private bool disposed;
    public string CompilerPath { get; }
    public string AuxiliaryPath { get; }
    public string CompilerSha256 { get; }
    public string AuxiliarySha256 { get; }
    internal string AuxiliaryIdentity { get; }

    public CompilerToolchainLease(string compilerPath)
    {
        if (!Path.IsPathFullyQualified(compilerPath) ||
            !string.Equals(Path.GetFileName(compilerPath), "cl.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("An absolute installed cl.exe path is required.");
        try
        {
            compiler = Open(compilerPath);
            CompilerPath = FinalPath(compiler);
            auxiliary = Open(Path.Combine(Path.GetDirectoryName(CompilerPath), "vctip.exe"));
            AuxiliaryPath = FinalPath(auxiliary);
            if (!string.Equals(Path.GetDirectoryName(CompilerPath), Path.GetDirectoryName(AuxiliaryPath), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Compiler auxiliary must be in the compiler directory.");
            CompilerSha256 = Hash(compiler);
            AuxiliarySha256 = Hash(auxiliary);
            AuxiliaryIdentity = Identity(auxiliary);
        }
        catch { auxiliary?.Dispose(); compiler?.Dispose(); throw; }
    }

    internal void DemandOpen()
    {
        if (disposed || compiler.SafeFileHandle.IsClosed || auxiliary.SafeFileHandle.IsClosed)
            throw new ObjectDisposedException(nameof(CompilerToolchainLease));
    }

    internal void DemandAuxiliary(string imagePath)
    {
        DemandOpen();
        // Opening the reported image also resolves aliases. Both its exact final
        // path and physical identity must match the file retained before launch.
        using (var image = Open(imagePath))
            if (!string.Equals(FinalPath(image), AuxiliaryPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Identity(image), AuxiliaryIdentity, StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected live compiler descendant image.");
    }

    private static FileStream Open(string path) => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    private static string Hash(FileStream stream)
    {
        if (stream.Length <= 0 || stream.Length > 8 * 1024 * 1024)
            throw new InvalidOperationException("Installed compiler image exceeds its verification bound.");
        stream.Position = 0;
        using (var sha = SHA256.Create()) return Convert.ToHexString(sha.ComputeHash(stream));
    }
    private static string FinalPath(FileStream stream)
    {
        var text = new StringBuilder(1024);
        uint length = GetFinalPathNameByHandleW(stream.SafeFileHandle.DangerousGetHandle(), text, (uint)text.Capacity, 0);
        if (length == 0 || length >= text.Capacity) throw new IOException("Cannot resolve installed toolchain image.");
        var path = text.ToString();
        if (path.StartsWith("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase)) return "\\\\" + path.Substring(8);
        return path.StartsWith("\\\\?\\", StringComparison.Ordinal) ? path.Substring(4) : path;
    }
    private static string Identity(FileStream stream)
    {
        FILE_INFORMATION info;
        if (!GetFileInformationByHandle(stream.SafeFileHandle.DangerousGetHandle(), out info))
            throw new IOException("Cannot identify installed toolchain image.");
        return info.VolumeSerialNumber.ToString("X8") + info.FileIndexHigh.ToString("X8") + info.FileIndexLow.ToString("X8");
    }
    public void Dispose() { if (disposed) return; disposed = true; auxiliary.Dispose(); compiler.Dispose(); }
    [StructLayout(LayoutKind.Sequential)] private struct FILE_INFORMATION
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint VolumeSerialNumber, SizeHigh, SizeLow, Links, FileIndexHigh, FileIndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern uint GetFinalPathNameByHandleW(IntPtr file, StringBuilder name, uint size, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(IntPtr file, out FILE_INFORMATION info);
}

public sealed class CompilerAuxiliaryRetirement
{
    public uint ProcessId { get; set; }
    public string ImageName { get; set; } = "vctip.exe";
    public bool IdentityVerified { get; set; }
    public bool TerminationRequested { get; set; }
    public bool ExitConfirmed { get; set; }
}

public sealed class CompilerRunResult
{
    public BoundedGateProcessResult Process { get; set; }
    public string CompilerSha256 { get; set; }
    public string AuxiliarySha256 { get; set; }
    public CompilerAuxiliaryRetirement[] Auxiliaries { get; set; } = Array.Empty<CompilerAuxiliaryRetirement>();
}

public static partial class BoundedGateProcess
{
    public static CompilerRunResult RunCompiler(CompilerToolchainLease lease, string[] args, string cwd,
        int timeoutSeconds, long memoryLimitBytes, int logLimitBytes)
    {
        if (lease == null) throw new ArgumentNullException(nameof(lease));
        lease.DemandOpen();
        var retired = new List<CompilerAuxiliaryRetirement>();
        var result = new CompilerRunResult { CompilerSha256 = lease.CompilerSha256, AuxiliarySha256 = lease.AuxiliarySha256 };
        result.Process = RunCore(lease.CompilerPath, args, cwd, timeoutSeconds, memoryLimitBytes, logLimitBytes,
            (job, root, rootPid, elapsed) => RetireCompilerAuxiliaries(job, root, rootPid, lease,
                timeoutSeconds * 1000L, elapsed, retired));
        result.Auxiliaries = retired.ToArray();
        return result;
    }

    private static void RetireCompilerAuxiliaries(IntPtr job, IntPtr root, int rootPid,
        CompilerToolchainLease lease, long deadline, Func<long> elapsed, List<CompilerAuxiliaryRetirement> retired)
    {
        if (WaitForSingleObject(root, 0) != WAIT_OBJECT_0)
            throw new InvalidOperationException("Compiler must exit before auxiliary retirement.");
        DemandCompilerDeadline(deadline, elapsed);
        var members = new List<IntPtr>();
        var evidence = new List<CompilerAuxiliaryRetirement>();
        try
        {
            // Retain and verify every live descendant before retiring any. Unknown
            // children fail closed; RunCore then contains and cleans the whole job.
            foreach (uint pid in ReadCompilerJobMembers(job))
            {
                DemandCompilerDeadline(deadline, elapsed);
                if (pid == (uint)rootPid) continue; // The retained root handle is signaled above.
                IntPtr member = OpenProcess(0x00100000 | 0x00001000 | 0x00000001, false, pid);
                if (!Usable(member)) ThrowNative("Open compiler descendant");
                members.Add(member);
                bool belongs;
                if (!IsProcessInJob(member, job, out belongs)) ThrowNative("Verify compiler job membership");
                if (!belongs) throw new InvalidOperationException("Compiler descendant identity changed.");
                uint state = WaitForSingleObject(member, 0);
                if (state == WAIT_OBJECT_0) { evidence.Add(null); continue; }
                if (state != WAIT_TIMEOUT) ThrowNative("Query compiler descendant state");
                var image = new StringBuilder(1024); uint characters = 1024;
                if (!QueryFullProcessImageNameW(member, 0, image, ref characters)) ThrowNative("Query compiler descendant image");
                lease.DemandAuxiliary(image.ToString());
                evidence.Add(new CompilerAuxiliaryRetirement { ProcessId = pid, IdentityVerified = true });
            }
            for (int index = 0; index < members.Count; index++)
            {
                var receipt = evidence[index];
                if (receipt == null) continue;
                DemandCompilerDeadline(deadline, elapsed);
                retired.Add(receipt);
                if (WaitForSingleObject(members[index], 0) != WAIT_OBJECT_0)
                {
                    if (!TerminateProcess(members[index], 0)) ThrowNative("Retire owned compiler auxiliary");
                    receipt.TerminationRequested = true;
                }
                uint wait = WaitUntilDeadline(deadline, elapsed, milliseconds => WaitForSingleObject(members[index], milliseconds));
                if (wait == WAIT_TIMEOUT) throw new TimeoutException("Compiler auxiliary retirement exceeded its original deadline.");
                if (wait != WAIT_OBJECT_0) ThrowNative("Confirm compiler auxiliary exit");
                receipt.ExitConfirmed = true;
            }
            DemandCompilerDeadline(deadline, elapsed);
            // RunCore still requires zero job accounting and confirmed cleanup.
        }
        finally { foreach (var member in members) if (Usable(member)) CloseHandle(member); }
    }

    private static uint[] ReadCompilerJobMembers(IntPtr job)
    {
        const int capacity = 64;
        int size = 8 + capacity * IntPtr.Size;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObject(job, JobObjectBasicProcessIdList, buffer, (uint)size, IntPtr.Zero))
                ThrowNative("Enumerate compiler job");
            uint assigned = unchecked((uint)Marshal.ReadInt32(buffer, 0));
            uint count = unchecked((uint)Marshal.ReadInt32(buffer, 4));
            if (count > capacity || assigned > count) throw new InvalidOperationException("Compiler job enumeration was incomplete.");
            var result = new uint[count];
            for (int index = 0; index < result.Length; index++)
            {
                ulong pid = IntPtr.Size == 8 ? unchecked((ulong)Marshal.ReadInt64(buffer, 8 + index * 8)) : unchecked((uint)Marshal.ReadInt32(buffer, 8 + index * 4));
                if (pid == 0 || pid > uint.MaxValue) throw new InvalidOperationException("Invalid compiler job process identifier.");
                result[index] = (uint)pid;
            }
            return result;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void DemandCompilerDeadline(long deadline, Func<long> elapsed)
    {
        if (elapsed() >= deadline) throw new TimeoutException("Compiler lifecycle exceeded its original deadline.");
    }
}
