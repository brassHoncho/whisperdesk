using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WhisperDesk.Core;

[assembly: SupportedOSPlatform("windows")]

return NativePathSmoke.Run(args);

[SupportedOSPlatform("windows")]
internal static class NativePathSmoke
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileReadAttributes = 0x80;
    private const uint FileShareRead = 1;
    private const uint FileShareWrite = 2;
    private const uint FileShareDelete = 4;
    private const uint CreateNew = 1;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint InvalidFileAttributes = 0xffffffff;
    private static readonly byte[] KnownBytes = [0x57, 0x44, 0x2d, 0x52, 0x31];

    internal static int Run(string[] args)
    {
        if (args.Length == 1 && args[0] == "--check-existence-policy") return CheckExistencePolicy();
        if (args.Length != 2 || !IsSha256(args[1])) return Fail("usage: WhisperDesk.NativePathSmoke <absolute-scenario> <helper-sha256>");
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath) || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return Fail("public-win-x64-apphost-required");

        string scenario;
        try { scenario = ValidateScenario(args[0]); }
        catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException)
        { return Fail("scenario-rejected"); }

        var createdFiles = new List<string>();
        var createdDirectories = new List<string>();
        var result = 1;
        var cleanupConfirmed = false;
        try
        {
            if (Exists(VadNativePath.ForIo(scenario))) return Fail("scenario-must-start-absent");
            Console.WriteLine($"process={processPath}");
            Console.WriteLine($"processLength={processPath.Length} architecture=x64 helperSourceSha256={args[1].ToUpperInvariant()}");

            CreateOwnedDirectory(scenario, useExtended: false, createdDirectories);
            RunShortControls(scenario, createdFiles, createdDirectories);

            var longParent = CreateLongParent(scenario, 248, createdDirectories);
            var longDirectory = Path.Combine(longParent, "directory-boundary");
            var longFile = Path.Combine(longDirectory, "payload.bin");
            Console.WriteLine($"scenarioLength={scenario.Length} longParentLength={longParent.Length} longDirectoryCanonicalLength={longDirectory.Length} longDirectoryNativeLength={VadNativePath.ForIo(longDirectory).Length} longFileCanonicalLength={longFile.Length} longFileNativeLength={VadNativePath.ForIo(longFile).Length}");

            if (TryCreateDirectoryBare(longDirectory, createdDirectories, out var bareDirectoryCreateError))
            {
                Console.WriteLine("bareDirectoryCreateSucceeded=true evidenceLimited=true");
                throw new BarePathSucceededException();
            }
            Console.WriteLine($"bareDirectoryCreateSucceeded=false win32Error={bareDirectoryCreateError} artifactAbsent={(!Exists(VadNativePath.ForIo(longDirectory))).ToString().ToLowerInvariant()}");
            if (Exists(VadNativePath.ForIo(longDirectory))) throw new IOException("Bare directory failure left an artifact.");

            CreateOwnedDirectory(longDirectory, useExtended: true, createdDirectories);
            if (TryOpenDirectory(longDirectory, useExtended: false, out var bareDirectoryOpenError, out var bareDirectoryHandle))
            {
                bareDirectoryHandle!.Dispose();
                Console.WriteLine("bareDirectoryOpenSucceeded=true evidenceLimited=true");
                throw new BarePathSucceededException();
            }
            Console.WriteLine($"bareDirectoryOpenSucceeded=false win32Error={bareDirectoryOpenError}");
            using (var directoryHandle = OpenDirectory(longDirectory, useExtended: true))
            {
                var identity = Identity(directoryHandle);
                var finalPath = CanonicalFinalPath(directoryHandle);
                if (!string.Equals(finalPath, longDirectory, StringComparison.OrdinalIgnoreCase) ||
                    (identity.Attributes & FileAttributes.Directory) == 0 ||
                    (identity.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Extended directory identity rejected.");
                Console.WriteLine($"extendedDirectoryCreate=true extendedDirectoryOpen=true finalCanonicalMatch=true volume={identity.Volume} fileIndex={identity.FileIndex}");
            }

            if (TryCreateFileBare(longFile, createdFiles, out var bareFileCreateError, out var bareCreatedFile))
            {
                bareCreatedFile!.Dispose();
                Console.WriteLine("bareFileCreateSucceeded=true evidenceLimited=true");
                throw new BarePathSucceededException();
            }
            Console.WriteLine($"bareFileCreateSucceeded=false win32Error={bareFileCreateError} artifactAbsent={(!Exists(VadNativePath.ForIo(longFile))).ToString().ToLowerInvariant()}");
            if (Exists(VadNativePath.ForIo(longFile))) throw new IOException("Bare file failure left an artifact.");

            HandleIdentity createdIdentity;
            using (var created = CreateOwnedFile(longFile, useExtended: true, createdFiles))
            {
                WriteKnownBytes(created);
                createdIdentity = Identity(created);
                if (!string.Equals(CanonicalFinalPath(created), longFile, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Extended created-file path rejected.");
            }

            if (TryOpenFile(longFile, useExtended: false, out var bareFileOpenError, out var bareOpenedFile))
            {
                bareOpenedFile!.Dispose();
                Console.WriteLine("bareFileOpenSucceeded=true evidenceLimited=true");
                throw new BarePathSucceededException();
            }
            Console.WriteLine($"bareFileOpenSucceeded=false win32Error={bareFileOpenError}");
            using (var reopened = OpenFile(longFile, useExtended: true))
            {
                var reopenedIdentity = Identity(reopened);
                var bytes = ReadKnownBytes(reopened);
                if (reopenedIdentity.Volume != createdIdentity.Volume || reopenedIdentity.FileIndex != createdIdentity.FileIndex ||
                    !string.Equals(CanonicalFinalPath(reopened), longFile, StringComparison.OrdinalIgnoreCase) ||
                    !bytes.SequenceEqual(KnownBytes))
                    throw new IOException("Extended file reopen identity or bytes rejected.");
                Console.WriteLine($"extendedFileCreate=true extendedFileOpen=true finalCanonicalMatch=true identityMatch=true bytesMatch=true bytes={Convert.ToHexString(bytes)} volume={reopenedIdentity.Volume} fileIndex={reopenedIdentity.FileIndex}");
            }

            Console.WriteLine("nativeIoDifferential=bare-failed-extended-succeeded");
            result = 0;
        }
        catch (BarePathSucceededException)
        {
            result = 3;
        }
        catch (Exception exception) when (exception is IOException or Win32Exception or UnauthorizedAccessException or OverflowException)
        {
            Console.Error.WriteLine($"failure={exception.GetType().Name}:{exception.Message}");
            result = 1;
        }
        finally
        {
            try
            {
                CleanupExact(createdFiles, createdDirectories);
                cleanupConfirmed = !Exists(VadNativePath.ForIo(scenario));
                Console.WriteLine($"cleanupExact={cleanupConfirmed.ToString().ToLowerInvariant()} scenarioAbsent={cleanupConfirmed.ToString().ToLowerInvariant()}");
            }
            catch (Exception cleanup) when (cleanup is IOException or Win32Exception or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"cleanupFailure={cleanup.GetType().Name}:{cleanup.Message}");
                result = 4;
            }
        }
        return cleanupConfirmed ? result : 4;
    }

    private static string ValidateScenario(string supplied)
    {
        if (string.IsNullOrWhiteSpace(supplied) || supplied.StartsWith(@"\\", StringComparison.Ordinal) || supplied.Contains('/') || !Path.IsPathFullyQualified(supplied))
            throw new IOException("Scenario path rejected.");
        var scenario = Path.TrimEndingDirectorySeparator(Path.GetFullPath(supplied));
        if (!string.Equals(supplied, scenario, StringComparison.Ordinal)) throw new IOException("Scenario path rejected.");
        _ = VadNativePath.ForIo(scenario);
        var scope = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")));
        if (!string.Equals(Path.GetDirectoryName(scenario), scope, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(scenario).Equals("scenario-nativeio-用户", StringComparison.Ordinal))
            throw new IOException("Scenario path escaped task scope.");
        return scenario;
    }

    private static void RunShortControls(string scenario, List<string> files, List<string> directories)
    {
        var directory = Path.Combine(scenario, "short-control");
        var file = Path.Combine(directory, "control.bin");
        CreateOwnedDirectory(directory, useExtended: false, directories);
        HandleIdentity createdIdentity;
        using (var created = CreateOwnedFile(file, useExtended: false, files))
        {
            WriteKnownBytes(created);
            createdIdentity = Identity(created);
        }
        using var reopened = OpenFile(file, useExtended: false);
        var reopenedIdentity = Identity(reopened);
        var bytes = ReadKnownBytes(reopened);
        if (createdIdentity.Volume != reopenedIdentity.Volume || createdIdentity.FileIndex != reopenedIdentity.FileIndex || !bytes.SequenceEqual(KnownBytes))
            throw new IOException("Short-path control failed.");
        Console.WriteLine($"shortControlDirectoryLength={directory.Length} shortControlFileLength={file.Length} bareCreate=true bareOpen=true identityMatch=true bytesMatch=true");
    }

    private static string CreateLongParent(string scenario, int targetLength, List<string> directories)
    {
        var current = scenario;
        var index = 0;
        while (targetLength - current.Length - 1 > 60)
        {
            var component = $"unicode-{index++:D2}-тест-" + new string('x', 44);
            current = Path.Combine(current, component);
            CreateOwnedDirectory(current, useExtended: true, directories);
        }
        var remaining = targetLength - current.Length - 1;
        if (remaining < 4) throw new IOException("Long parent construction rejected.");
        current = Path.Combine(current, "用户-" + new string('x', remaining - 3));
        CreateOwnedDirectory(current, useExtended: true, directories);
        if (current.Length != targetLength) throw new IOException("Long parent length rejected.");
        return current;
    }

    private static bool TryCreateDirectoryBare(string path, List<string> directories, out int error)
    {
        var created = CreateDirectoryW(path, 0);
        error = created ? 0 : Marshal.GetLastWin32Error();
        if (created) directories.Add(path);
        return created;
    }

    private static void CreateOwnedDirectory(string path, bool useExtended, List<string> directories)
    {
        var io = useExtended ? VadNativePath.ForIo(path) : path;
        if (!CreateDirectoryW(io, 0)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Owned directory creation failed.");
        directories.Add(path);
    }

    private static bool TryOpenDirectory(string path, bool useExtended, out int error, out SafeFileHandle? handle)
    {
        handle = CreateFileW(useExtended ? VadNativePath.ForIo(path) : path, FileReadAttributes,
            FileShareRead | FileShareWrite | FileShareDelete, 0, OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint, 0);
        if (!handle.IsInvalid) { error = 0; return true; }
        error = Marshal.GetLastWin32Error();
        handle.Dispose(); handle = null;
        return false;
    }

    private static SafeFileHandle OpenDirectory(string path, bool useExtended)
    {
        if (TryOpenDirectory(path, useExtended, out var error, out var handle)) return handle!;
        throw new Win32Exception(error, "Directory open failed.");
    }

    private static bool TryCreateFileBare(string path, List<string> files, out int error, out SafeFileHandle? handle)
    {
        handle = CreateFileW(path, GenericRead | GenericWrite, FileShareRead, 0, CreateNew, 0, 0);
        if (!handle.IsInvalid) { error = 0; files.Add(path); return true; }
        error = Marshal.GetLastWin32Error();
        handle.Dispose(); handle = null;
        return false;
    }

    private static SafeFileHandle CreateOwnedFile(string path, bool useExtended, List<string> files)
    {
        var handle = CreateFileW(useExtended ? VadNativePath.ForIo(path) : path,
            GenericRead | GenericWrite, FileShareRead, 0, CreateNew, 0, 0);
        if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error, "Owned file creation failed."); }
        files.Add(path);
        return handle;
    }

    private static bool TryOpenFile(string path, bool useExtended, out int error, out SafeFileHandle? handle)
    {
        handle = CreateFileW(useExtended ? VadNativePath.ForIo(path) : path,
            GenericRead, FileShareRead, 0, OpenExisting, FileFlagOpenReparsePoint, 0);
        if (!handle.IsInvalid) { error = 0; return true; }
        error = Marshal.GetLastWin32Error();
        handle.Dispose(); handle = null;
        return false;
    }

    private static SafeFileHandle OpenFile(string path, bool useExtended)
    {
        if (TryOpenFile(path, useExtended, out var error, out var handle)) return handle!;
        throw new Win32Exception(error, "File open failed.");
    }

    private static void WriteKnownBytes(SafeFileHandle handle)
    {
        if (!WriteFile(handle, KnownBytes, KnownBytes.Length, out var written, 0) || written != KnownBytes.Length || !FlushFileBuffers(handle))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Known-byte write failed.");
    }

    private static byte[] ReadKnownBytes(SafeFileHandle handle)
    {
        var bytes = new byte[KnownBytes.Length];
        if (!ReadFile(handle, bytes, bytes.Length, out var read, 0) || read != bytes.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Known-byte read failed.");
        return bytes;
    }

    private static HandleIdentity Identity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var information)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return new(information.VolumeSerialNumber,
            ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow,
            (FileAttributes)information.FileAttributes);
    }

    private static string CanonicalFinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity) throw new Win32Exception(Marshal.GetLastWin32Error());
        const string prefix = @"\\?\";
        var final = buffer.ToString();
        if (!final.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new IOException("Final path was not a local device path.");
        return final[prefix.Length..];
    }

    private static bool Exists(string nativePath)
    {
        var attributes = GetFileAttributesW(nativePath);
        var error = attributes == InvalidFileAttributes ? Marshal.GetLastWin32Error() : 0;
        return AttributesExist(attributes, error);
    }

    private static bool AttributesExist(uint attributes, int error)
    {
        if (attributes != InvalidFileAttributes) return true;
        if (error is 2 or 3) return false;
        throw new Win32Exception(error, "Native attributes query was indeterminate.");
    }

    private static int CheckExistencePolicy()
    {
        try
        {
            if (!AttributesExist(0x80, 5) || !AttributesExist(0x10, 5)) return Fail("existence-policy-success-case-failed");
            if (AttributesExist(InvalidFileAttributes, 2) || AttributesExist(InvalidFileAttributes, 3)) return Fail("existence-policy-missing-case-failed");
            foreach (var error in new[] { 5, 32, 87, 123, 0 })
            {
                try
                {
                    _ = AttributesExist(InvalidFileAttributes, error);
                    return Fail($"existence-policy-indeterminate-error-not-thrown:{error}");
                }
                catch (Win32Exception exception) when (exception.NativeErrorCode == error)
                {
                }
            }

            Console.WriteLine("existencePolicy=passed");
            return 0;
        }
        catch (Exception exception)
        {
            return Fail($"existence-policy-failed:{exception.GetType().Name}:{exception.Message}");
        }
    }

    private static void CleanupExact(List<string> files, List<string> directories)
    {
        for (var index = files.Count - 1; index >= 0; index--)
        {
            var path = files[index];
            if (Exists(VadNativePath.ForIo(path)) && !DeleteFileW(VadNativePath.ForIo(path)))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Exact file cleanup failed.");
        }
        for (var index = directories.Count - 1; index >= 0; index--)
        {
            var path = directories[index];
            if (Exists(VadNativePath.ForIo(path)) && !RemoveDirectoryW(VadNativePath.ForIo(path)))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Exact directory cleanup failed.");
        }
    }

    private static bool IsSha256(string value) => value.Length == 64 && value.All(static c => char.IsAsciiHexDigit(c));
    private static int Fail(string message) { Console.Error.WriteLine(message); return 2; }

    private sealed class BarePathSucceededException : Exception;
    private readonly record struct HandleIdentity(uint Volume, ulong FileIndex, FileAttributes Attributes);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        internal uint FileAttributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        internal uint VolumeSerialNumber;
        internal uint FileSizeHigh;
        internal uint FileSizeLow;
        internal uint NumberOfLinks;
        internal uint FileIndexHigh;
        internal uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, nint securityAttributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteFile(SafeFileHandle handle, byte[] buffer, int bytes, out int written, nint overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(SafeFileHandle handle, byte[] buffer, int bytes, out int read, nint overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(SafeFileHandle handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteFileW(string path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveDirectoryW(string path);
}
