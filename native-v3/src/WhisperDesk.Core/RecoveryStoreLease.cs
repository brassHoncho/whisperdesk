using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WhisperDesk.Core;

internal sealed class RecoveryLeaseException : Exception
{
    internal RecoveryLeaseException(RecoveryResultCode code, string message, Exception? inner = null)
        : base(message, inner) => Code = code;

    internal RecoveryResultCode Code { get; }
}

internal sealed class RecoveryStoreLease : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint OpenAlways = 4;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private readonly CaptureDirectoryLease _data;
    private readonly CaptureDirectoryLease _sessions;
    private readonly FileStream _database;
    private readonly SafeFileHandle? _exclusiveLock;
    private bool _disposed;

    private RecoveryStoreLease(
        CaptureDirectoryLease data,
        CaptureDirectoryLease sessions,
        FileStream database,
        CaptureHandleIdentity databaseIdentity,
        SafeFileHandle? exclusiveLock)
    {
        _data = data;
        _sessions = sessions;
        _database = database;
        DatabaseIdentity = databaseIdentity;
        _exclusiveLock = exclusiveLock;
    }

    internal CaptureHandleIdentity DataIdentity => _data.Directory;
    internal CaptureHandleIdentity SessionsIdentity => _sessions.Directory;
    internal CaptureHandleIdentity DatabaseIdentity { get; }
    internal bool IsExclusive => _exclusiveLock is not null;

    internal static RecoveryStoreLease Acquire(NativeStore store, AppPaths paths, bool exclusive)
    {
        CaptureDirectoryLease? data = null;
        CaptureDirectoryLease? sessions = null;
        FileStream? database = null;
        SafeFileHandle? claim = null;
        try
        {
            data = CaptureDirectoryLease.Acquire(paths.Data);
            sessions = CaptureDirectoryLease.Acquire(paths.Sessions);
            database = new FileStream(store.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var databaseIdentity = CaptureHandleIdentityReader.Read(database.SafeFileHandle);
            DemandOrdinaryFile(databaseIdentity, store.DatabasePath, requireZeroLength: false);
            DemandCurrentDatabasePath(store.DatabasePath, databaseIdentity);

            if (exclusive)
            {
                var lockPath = Path.Combine(data.Directory.FinalPath, "native-v3-recovery.lock");
                claim = CreateFile(lockPath, GenericRead, 0, IntPtr.Zero, OpenAlways, FileFlagOpenReparsePoint, IntPtr.Zero);
                if (claim.IsInvalid)
                {
                    var error = Marshal.GetLastWin32Error();
                    claim.Dispose();
                    claim = null;
                    throw new RecoveryLeaseException(
                        error is ErrorSharingViolation or ErrorLockViolation ? RecoveryResultCode.Busy : RecoveryResultCode.UnavailableMetadata,
                        error is ErrorSharingViolation or ErrorLockViolation
                            ? "Another process owns recovery for this data store."
                            : "Recovery ownership is unavailable.",
                        new Win32Exception(error));
                }
                var claimIdentity = CaptureHandleIdentityReader.Read(claim);
                DemandOrdinaryFile(claimIdentity, lockPath, requireZeroLength: true);
                if (claimIdentity.VolumeSerialNumber != data.Directory.VolumeSerialNumber ||
                    !SamePath(Path.GetDirectoryName(claimIdentity.FinalPath), data.Directory.FinalPath))
                    throw new RecoveryLeaseException(RecoveryResultCode.UnavailableMetadata, "The recovery lock is outside the guarded data directory.");
            }

            var result = new RecoveryStoreLease(data, sessions, database, databaseIdentity, claim);
            data = null;
            sessions = null;
            database = null;
            claim = null;
            return result;
        }
        catch (RecoveryLeaseException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or Win32Exception or CaptureException)
        {
            throw new RecoveryLeaseException(RecoveryResultCode.UnavailableMetadata, "Recovery ownership is unavailable.", error);
        }
        finally
        {
            claim?.Dispose();
            database?.Dispose();
            sessions?.Dispose();
            data?.Dispose();
        }
    }

    internal void DemandCurrent(NativeStore store)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var held = CaptureHandleIdentityReader.Read(_database.SafeFileHandle);
        if (!held.IsSameFile(DatabaseIdentity) ||
            held.NumberOfLinks != 1 ||
            (held.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            !SamePath(held.FinalPath, DatabaseIdentity.FinalPath))
            throw new RecoveryLeaseException(RecoveryResultCode.UnavailableMetadata, "The recovery database handle changed.");
        DemandCurrentDatabasePath(store.DatabasePath, held);
    }

    private static void DemandCurrentDatabasePath(string databasePath, CaptureHandleIdentity held)
    {
        var physical = PhysicalFileIdentity.ResolveExistingFile(databasePath);
        if (physical.NumberOfLinks != 1 ||
            physical.VolumeSerialNumber != held.VolumeSerialNumber ||
            physical.FileIndex != held.FileIndex ||
            !SamePath(physical.FinalPath, held.FinalPath) ||
            !SamePath(databasePath, held.FinalPath))
            throw new RecoveryLeaseException(RecoveryResultCode.UnavailableMetadata, "The recovery database path changed or is aliased.");
    }

    private static void DemandOrdinaryFile(CaptureHandleIdentity identity, string expectedPath, bool requireZeroLength)
    {
        CaptureDirectoryLease.DemandLocal(identity.FinalPath);
        if ((identity.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            identity.NumberOfLinks != 1 ||
            (requireZeroLength && identity.FileSize != 0) ||
            !SamePath(identity.FinalPath, expectedPath))
            throw new RecoveryLeaseException(RecoveryResultCode.UnavailableMetadata, "A recovery ownership file is unsafe or aliased.");
    }

    private static bool SamePath(string? left, string? right) =>
        left is not null && right is not null && string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _exclusiveLock?.Dispose();
        _database.Dispose();
        _sessions.Dispose();
        _data.Dispose();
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
