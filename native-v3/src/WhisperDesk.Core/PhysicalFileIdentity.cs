using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WhisperDesk.Core;

internal readonly record struct PhysicalFile(string FinalPath, ulong VolumeSerialNumber, ulong FileIndex, uint NumberOfLinks);

internal static class PhysicalFileIdentity
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint WriteAttributes = 0x00000100;
    private const uint FileReadAttributes = 0x80;
    private const uint FileShareRead = 0x1;
    private const uint FileShareWrite = 0x2;
    private const uint FileShareDelete = 0x4;
    private const uint OpenExisting = 3;
    private const uint CreateNew = 1;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileDispositionInfo = 4;

    public static PhysicalFile ResolveExistingFile(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("The selected database does not exist.");
        using var handle = OpenPath(fullPath);
        return ReadIdentity(handle);
    }

    internal static PhysicalFile ResolveExistingDirectory(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!Directory.Exists(fullPath)) throw new DirectoryNotFoundException(fullPath);
        using var handle = OpenDirectoryHandle(fullPath, FileShare.Read | FileShare.Write | FileShare.Delete);
        return ReadIdentity(handle);
    }

    internal static PhysicalFile ReadIdentity(SafeFileHandle handle)
    {
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var information))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return new(
            FinalPath(handle),
            information.VolumeSerialNumber,
            ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow,
            information.NumberOfLinks);
    }

    internal static SafeFileHandle OpenDirectoryHandle(string path, FileShare share, bool openReparsePoint = false)
    {
        var handle = CreateFile(
            Path.GetFullPath(path), FileReadAttributes, (uint)share, IntPtr.Zero,
            OpenExisting, FileFlagBackupSemantics | (openReparsePoint ? FileFlagOpenReparsePoint : 0), IntPtr.Zero);
        if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
        return handle;
    }

    /// <summary>Creates a name guard without opening the file data stream.</summary>
    internal static SafeFileHandle CreateNewMetadataHandle(string path, FileShare share)
    {
        var handle = CreateFile(Path.GetFullPath(path), FileReadAttributes, (uint)share, IntPtr.Zero,
            CreateNew, 0, IntPtr.Zero);
        if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
        return handle;
    }

    internal static SafeFileHandle CreateNewFileHandle(string path, FileAccess access, FileShare share)
    {
        var desiredAccess = access switch
        {
            FileAccess.Read => GenericRead,
            FileAccess.Write => GenericWrite,
            _ => GenericRead | GenericWrite
        };
        var handle = CreateFile(Path.GetFullPath(path), desiredAccess, (uint)share, IntPtr.Zero,
            CreateNew, 0, IntPtr.Zero);
        if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
        return handle;
    }

    internal static SafeFileHandle ReopenFile(SafeFileHandle existing, FileAccess access, FileShare share, bool delete = false, bool writeAttributes = false)
    {
        var desiredAccess = access switch
        {
            FileAccess.Read => GenericRead,
            FileAccess.Write => GenericWrite,
            _ => GenericRead | GenericWrite
        } | (delete ? DeleteAccess : 0) | (writeAttributes ? WriteAttributes : 0);
        var handle = ReOpenFile(existing, desiredAccess, (uint)share, 0);
        if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
        return handle;
    }

    /// <summary>Reopens the same object for metadata only; it cannot read or write file bytes.</summary>
    internal static SafeFileHandle ReopenMetadataHandle(SafeFileHandle existing, FileShare share)
    {
        var handle = ReOpenFile(existing, FileReadAttributes, (uint)share, 0);
        if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
        return handle;
    }

    /// <summary>Reopens the same object for read access while denying write/delete sharing.</summary>
    internal static SafeFileHandle ReopenReadProtectedHandle(SafeFileHandle existing)
    {
        var handle = ReOpenFile(existing, GenericRead, FileShareRead, 0);
        if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error); }
        return handle;
    }

    internal static void DeleteByHandle(SafeFileHandle handle)
    {
        var disposition = new FileDispositionInformation { DeleteFile = true };
        if (!SetFileInformationByHandle(handle, FileDispositionInfo, ref disposition, (uint)Marshal.SizeOf<FileDispositionInformation>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    internal static bool IsReparsePoint(SafeFileHandle handle) =>
        !handle.IsInvalid && GetFileInformationByHandle(handle, out var information) &&
        (information.FileAttributes & 0x400) != 0;

    internal static bool HasSameIdentity(PhysicalFile expected, SafeFileHandle handle) =>
        !handle.IsInvalid && GetFileInformationByHandle(handle, out var information) &&
        expected.VolumeSerialNumber == information.VolumeSerialNumber &&
        expected.FileIndex == (((ulong)information.FileIndexHigh << 32) | information.FileIndexLow) &&
        expected.NumberOfLinks == information.NumberOfLinks;

    public static string ResolveProspectivePath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath)) return ResolveExistingFile(fullPath).FinalPath;

        var missing = new Stack<string>();
        var ancestor = fullPath;
        while (!Directory.Exists(ancestor) && !File.Exists(ancestor))
        {
            var name = Path.GetFileName(ancestor);
            if (string.IsNullOrEmpty(name)) throw new IOException("The destination path cannot be resolved safely.");
            missing.Push(name);
            ancestor = Path.GetDirectoryName(ancestor) ?? throw new IOException("The destination path cannot be resolved safely.");
        }

        using var handle = OpenPath(ancestor);
        var resolved = FinalPath(handle);
        while (missing.Count != 0) resolved = Path.Combine(resolved, missing.Pop());
        return Path.GetFullPath(resolved);
    }

    public static bool RefersToSameFile(PhysicalFile source, string otherPath)
    {
        if (!File.Exists(otherPath)) return false;
        var other = ResolveExistingFile(otherPath);
        return source.VolumeSerialNumber == other.VolumeSerialNumber && source.FileIndex == other.FileIndex;
    }

    private static SafeFileHandle OpenPath(string path)
    {
        var handle = CreateFile(
            path,
            FileReadAttributes,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        return handle;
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

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", EntryPoint = "ReOpenFile", SetLastError = true)]
    private static extern SafeFileHandle ReOpenFile(
        SafeFileHandle hOriginalFile,
        uint dwDesiredAccess,
        uint dwShareMode,
        uint dwFlagsAndAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle hFile,
        uint FileInformationClass,
        ref FileDispositionInformation lpFileInformation,
        uint dwBufferSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInformation
    {
        [MarshalAs(UnmanagedType.Bool)] public bool DeleteFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint pathLength, uint flags);
}
