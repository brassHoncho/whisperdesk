using Microsoft.Win32.SafeHandles;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace WhisperDesk.Core;

internal sealed class OwnedChildPrivatePipeValidationException : Exception;

/// <summary>Current-user-only, first-instance pipe authenticated to one owned child PID.</summary>
internal sealed class OwnedChildPrivatePipe : IDisposable
{
    private const uint PipeAccessDuplex = 0x00000003;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint FileFlagFirstPipeInstance = 0x00080000;
    private const uint PipeRejectRemoteClients = 0x00000008;
    private OwnedChildPrivatePipe(string name, NamedPipeServerStream stream) { Name = name; Stream = stream; }

    internal string Name { get; }
    internal NamedPipeServerStream Stream { get; }

    internal static OwnedChildPrivatePipe Create(string namePrefix)
    {
        if (!OperatingSystem.IsWindows() || namePrefix is not ("whisperdesk-" or "whisperdesk-insertion-" or "whisperdesk-edit-" or "whisperdesk-vad-")) throw Invalid();
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value ?? throw Invalid();
        var name = namePrefix + Guid.NewGuid().ToString("N");
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW($"O:{sid}D:P(A;;GA;;;{sid})", 1, out var descriptor, out _)) throw Invalid();
        try
        {
            var security = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor, Inherit = false };
            var handle = CreateNamedPipeW(@"\\.\pipe\" + name,
                PipeAccessDuplex | FileFlagOverlapped | FileFlagFirstPipeInstance,
                PipeRejectRemoteClients, 1, 8192, 8192, 0, ref security);
            if (handle.IsInvalid) { handle.Dispose(); throw Invalid(); }
            try { return new(name, new NamedPipeServerStream(PipeDirection.InOut, true, false, handle)); }
            catch { handle.Dispose(); throw; }
        }
        finally { _ = LocalFree(descriptor); }
    }

    internal void Authenticate(int ownedProcessId)
    {
        if (ownedProcessId <= 0 || !GetNamedPipeClientProcessId(Stream.SafePipeHandle, out var actual) || actual != (uint)ownedProcessId) throw Invalid();
    }

    public void Dispose() => Stream.Dispose();
    private static OwnedChildPrivatePipeValidationException Invalid() => new();

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public nint Descriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool Inherit;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, out nint descriptor, out uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode, uint instances, uint outputBytes, uint inputBytes, uint timeout, ref SecurityAttributes security);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}
