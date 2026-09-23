using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WhisperDesk.Core;

internal readonly record struct CaptureHandleIdentity(
    string FinalPath,
    ulong VolumeSerialNumber,
    ulong FileIndex,
    FileAttributes Attributes,
    uint NumberOfLinks,
    ulong FileSize)
{
    public CaptureArtifact ToArtifact() => new(FinalPath, VolumeSerialNumber, FileIndex);

    public bool IsSameFile(CaptureHandleIdentity other) =>
        VolumeSerialNumber == other.VolumeSerialNumber && FileIndex == other.FileIndex;
}

internal static class CaptureHandleIdentityReader
{
    internal static CaptureHandleIdentity Read(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var information))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return new(
            FinalPath(handle),
            information.VolumeSerialNumber,
            ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow,
            (FileAttributes)information.FileAttributes,
            information.NumberOfLinks,
            ((ulong)information.FileSizeHigh << 32) | information.FileSizeLow);
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var capacity = 512;
        while (true)
        {
            var buffer = new char[capacity];
            var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (length < buffer.Length) return NormalizeDevicePath(new string(buffer, 0, checked((int)length)));
            capacity = checked((int)length + 1);
        }
    }

    private static string NormalizeDevicePath(string path)
    {
        const string uncPrefix = @"\\?\UNC\";
        const string devicePrefix = @"\\?\";
        if (path.StartsWith(uncPrefix, StringComparison.OrdinalIgnoreCase)) return @"\\" + path[uncPrefix.Length..];
        return path.StartsWith(devicePrefix, StringComparison.OrdinalIgnoreCase) ? path[devicePrefix.Length..] : path;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle file,
        out ByHandleFileInformation information);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(
        SafeFileHandle file,
        [Out] char[] path,
        uint pathLength,
        uint flags);
}

internal sealed class CaptureDirectoryLease : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x1;
    private const uint FileShareWrite = 0x2;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private readonly List<SafeFileHandle> _handles;

    private CaptureDirectoryLease(List<SafeFileHandle> handles, CaptureHandleIdentity directory)
    {
        _handles = handles;
        Directory = directory;
    }

    internal CaptureHandleIdentity Directory { get; }

    internal static CaptureDirectoryLease Acquire(string directory) => AcquireCore(directory, extendedNativePaths: false);

    internal static CaptureDirectoryLease AcquireValidatedExtendedPath(string directory)
    {
        _ = VadNativePath.ForIo(directory);
        return AcquireCore(directory, extendedNativePaths: true);
    }

    private static CaptureDirectoryLease AcquireCore(string directory, bool extendedNativePaths)
    {
        if (string.IsNullOrWhiteSpace(directory) ||
            !Path.IsPathFullyQualified(directory) ||
            directory.StartsWith(@"\\", StringComparison.Ordinal))
            throw new CaptureException(CaptureErrorCode.UnsafePath, "The capture session directory must be a fully qualified local path.");

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!System.IO.Directory.Exists(extendedNativePaths ? VadNativePath.ForIo(full) : full))
            throw new CaptureException(CaptureErrorCode.UnsafePath, "The capture session directory does not exist.");

        var chain = new Stack<string>();
        for (DirectoryInfo? current = new(full); current is not null; current = current.Parent)
            chain.Push(current.FullName);

        var handles = new List<SafeFileHandle>(chain.Count);
        try
        {
            CaptureHandleIdentity identity = default;
            while (chain.Count != 0)
            {
                var path = chain.Pop();
                var handle = CreateFile(
                    extendedNativePaths ? VadNativePath.ForIo(path) : path,
                    GenericRead,
                    FileShareRead | FileShareWrite,
                    IntPtr.Zero,
                    OpenExisting,
                    FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                    IntPtr.Zero);
                if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                handles.Add(handle);
                identity = CaptureHandleIdentityReader.Read(handle);
                if ((identity.Attributes & FileAttributes.Directory) == 0 ||
                    (identity.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new CaptureException(CaptureErrorCode.UnsafePath, "A reparse point cannot own newly captured audio.");
            }

            DemandLocal(identity.FinalPath);
            return new(handles, identity);
        }
        catch
        {
            foreach (var handle in handles) handle.Dispose();
            throw;
        }
    }

    internal static void DemandLocal(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new CaptureException(CaptureErrorCode.UnsafePath, "A network path cannot own newly captured audio.");
        var root = Path.GetPathRoot(path) ??
            throw new CaptureException(CaptureErrorCode.UnsafePath, "The capture path has no local drive.");
        var driveType = new DriveInfo(root).DriveType;
        if (driveType is DriveType.Network or DriveType.NoRootDirectory or DriveType.CDRom or DriveType.Unknown)
            throw new CaptureException(CaptureErrorCode.UnsafePath, "A network or non-writable drive cannot own newly captured audio.");
    }

    public void Dispose()
    {
        foreach (var handle in _handles) handle.Dispose();
        _handles.Clear();
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);
}
