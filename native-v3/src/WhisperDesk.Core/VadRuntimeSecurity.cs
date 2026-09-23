using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WhisperDesk.Core;

[SupportedOSPlatform("windows")]
internal static class VadRuntimeSecurity
{
    internal static SafeFileHandle OpenHeld(string path, bool directory)
    {
        var handle = CreateFileW(VadNativePath.ForIo(path), 0x80020000, 1, 0, 3, 0x00200000u | (directory ? 0x02000000u : 0), 0);
        if (handle.IsInvalid) { handle.Dispose(); throw new IOException("VAD runtime handle unavailable."); }
        return handle;
    }

    internal static VadRootIdentity ValidateHeld(SafeFileHandle handle, string path, bool directory)
    {
        if (!GetFileInformationByHandle(handle, out var info) || ((info.Attributes & 0x10) != 0) != directory || (info.Attributes & 0x400) != 0 || (info.High == 0 && info.Low == 0))
            throw new IOException("VAD runtime identity rejected.");
        var final = new StringBuilder(32768);
        var count = GetFinalPathNameByHandleW(handle, final, (uint)final.Capacity, 0);
        if (count == 0 || count >= final.Capacity || !string.Equals(final.ToString(), VadNativePath.ForIo(path), StringComparison.OrdinalIgnoreCase))
            throw new IOException("VAD runtime path rejected.");
        var status = GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out var security);
        try
        {
            if (status != 0 || security == 0) throw new IOException("VAD runtime security unavailable.");
            var size = GetSecurityDescriptorLength(security);
            if (size is 0 or > 65536) throw new IOException("VAD runtime security unavailable.");
            var bytes = new byte[(int)size]; Marshal.Copy(security, bytes, 0, bytes.Length);
            using var current = WindowsIdentity.GetCurrent();
            ValidateDescriptor(new RawSecurityDescriptor(bytes, 0), current.User ?? throw new IOException(), directory);
        }
        finally { if (security != 0) _ = LocalFree(security); }
        return new(info.Volume, ((ulong)info.High << 32) | info.Low);
    }
    // Same mutation-principal policy as local-edit, scoped to the complete VAD startup tree.
    internal static void ValidateDescriptor(RawSecurityDescriptor descriptor, SecurityIdentifier currentUser, bool directory)
    {
        var trusted = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { currentUser.Value, "S-1-5-18", "S-1-5-32-544" };
        if (descriptor.Owner is null || !trusted.Contains(descriptor.Owner.Value) || descriptor.DiscretionaryAcl is null ||
            !descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclPresent) || !descriptor.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected))
            throw new IOException("VAD runtime security rejected.");
        foreach (GenericAce ace in descriptor.DiscretionaryAcl)
        {
            if (ace is not CommonAce common || common.IsCallback || common.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                throw new IOException("VAD runtime security rejected.");
            if (common.AceQualifier == AceQualifier.AccessDenied || common.AceFlags.HasFlag(AceFlags.InheritOnly)) continue;
            var original = unchecked((uint)common.AccessMask);
            var mapped = original & 0x0fffffff;
            if ((original & 0x80000000) != 0) mapped |= 0x00120089;
            if ((original & 0x40000000) != 0) mapped |= 0x00120116;
            if ((original & 0x20000000) != 0) mapped |= 0x001200a0;
            if ((original & 0x10000000) != 0) mapped |= 0x001f01ff;
            if ((mapped & (directory ? 0x000d0156u : 0x000d0116u)) != 0 && !trusted.Contains(common.SecurityIdentifier.Value))
                throw new IOException("VAD runtime security rejected.");
        }
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct Info { internal uint Attributes; internal long Created, Accessed, Written; internal uint Volume, SizeHigh, SizeLow, Links, High, Low; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Info info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityInfo(SafeFileHandle handle, int type, uint flags, out nint owner, out nint group, out nint dacl, out nint sacl, out nint descriptor);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityDescriptorLength(nint descriptor);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint value);
}
