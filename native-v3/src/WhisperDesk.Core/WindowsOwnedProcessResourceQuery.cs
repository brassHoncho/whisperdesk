using System.Runtime.InteropServices;

namespace WhisperDesk.Core;

internal sealed class WindowsOwnedProcessResourceQuery : IOwnedProcessResourceQuery
{
    internal static WindowsOwnedProcessResourceQuery Instance { get; } = new();
    public bool TryGetCpu(nint ownedHandle, out ulong kernel100ns, out ulong user100ns)
    {
        var ok = GetProcessTimes(ownedHandle, out _, out _, out var kernel, out var user);
        kernel100ns = ((ulong)kernel.High << 32) | kernel.Low;
        user100ns = ((ulong)user.High << 32) | user.Low;
        return ok;
    }
    public bool TryGetMemory(nint ownedHandle, out ulong workingSetBytes, out ulong peakWorkingSetBytes, out ulong privateCommitBytes)
    {
        var counters = new MemoryCounters { Cb = (uint)Marshal.SizeOf<MemoryCounters>() };
        var ok = K32GetProcessMemoryInfo(ownedHandle, ref counters, counters.Cb);
        workingSetBytes = counters.WorkingSetSize; peakWorkingSetBytes = counters.PeakWorkingSetSize; privateCommitBytes = counters.PrivateUsage;
        return ok;
    }
    [StructLayout(LayoutKind.Sequential)] private struct FileTime { internal uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct MemoryCounters
    {
        internal uint Cb, PageFaultCount;
        internal nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }
    [DllImport("kernel32.dll")][return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(nint process, out FileTime creation, out FileTime exit, out FileTime kernel, out FileTime user);
    [DllImport("kernel32.dll")][return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(nint process, ref MemoryCounters counters, uint size);
}
