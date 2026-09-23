using Microsoft.Win32.SafeHandles;

namespace WhisperDesk.Core;

/// <summary>Owns an import file and its containing directory for the complete operation.</summary>
internal sealed class PreparedImportFileLease : IDisposable, IAsyncDisposable
{
    private FileStream? _stream;
    private SafeFileHandle? _metadataGuard;
    private SafeFileHandle? _objectReference;
    private SafeFileHandle? _readProtection;
    private readonly IReadOnlyList<DirectoryGuard> _directories;
    private readonly bool _deleteOnDispose;
    private readonly PhysicalFile _identity;
    private readonly string _path;

    private PreparedImportFileLease(string path, FileStream? stream, SafeFileHandle? metadataGuard,
        SafeFileHandle? objectReference, SafeFileHandle? readProtection, IReadOnlyList<DirectoryGuard> directories,
        PhysicalFile identity, bool deleteOnDispose)
    {
        _path = Path.GetFullPath(path); _stream = stream; _metadataGuard = metadataGuard;
        _objectReference = objectReference; _readProtection = readProtection; _directories = directories;
        _identity = identity; _deleteOnDispose = deleteOnDispose;
    }

    private sealed record DirectoryGuard(SafeFileHandle Handle, PhysicalFile Identity);

    /// <summary>Data stream access is available only for the general export lease.</summary>
    internal FileStream Stream => _stream ?? throw new InvalidOperationException("This metadata lease has no data stream.");
    internal PhysicalFile Identity => _identity;

    /// <summary>Creates the private snapshot name and owns its object before SQLite opens it.</summary>
    internal static PreparedImportFileLease CreateForBackup(string path, bool deleteOnDispose, Action? beforeReturn = null,
        Action? beforeReferenceAcquisition = null)
    {
        var fullPath = Path.GetFullPath(path);
        var parentPath = Path.GetDirectoryName(fullPath) ?? throw new IOException("The import file has no parent directory.");
        var directories = OpenDirectoryChain(parentPath, FileShare.Read);
        SafeFileHandle? metadataGuard = null;
        SafeFileHandle? reference = null;
        var created = false;
        var referenceAcquisitionStarted = false;
        try
        {
            // This is metadata-only: SQLite owns the temporary writer, while this
            // handle keeps the created child name from rename/delete substitution.
            metadataGuard = PhysicalFileIdentity.CreateNewMetadataHandle(fullPath, FileShare.Read | FileShare.Write);
            created = true;
            // Acquire the same-object reference while the CREATE_NEW guard remains live.
            referenceAcquisitionStarted = true;
            beforeReferenceAcquisition?.Invoke();
            reference = PhysicalFileIdentity.ReopenMetadataHandle(metadataGuard, FileShare.Read | FileShare.Write | FileShare.Delete);
            var identity = PhysicalFileIdentity.ReadIdentity(metadataGuard);
            if (identity.NumberOfLinks != 1) throw new InvalidOperationException("The import file must have exactly one link.");
            beforeReturn?.Invoke();
            return new PreparedImportFileLease(fullPath, null, metadataGuard, reference, null, directories, identity, deleteOnDispose);
        }
        catch (Exception exception)
        {
            if (!created)
            {
                try { metadataGuard?.Dispose(); } catch { }
                try { reference?.Dispose(); } catch { }
                try { DisposeDirectories(directories); } catch { }
                throw;
            }
            string? failure = null;
            try { TryDisposeAndDeleteCreated(fullPath, metadataGuard, reference, out failure); }
            catch { failure = "SnapshotCleanupUnavailable"; }
            try { DisposeDirectories(directories); } catch { failure ??= "SnapshotCleanupUnavailable"; }
            if (failure is not null)
                throw new LegacyPreferencesPreparationException(
                    referenceAcquisitionStarted && reference is null
                        ? LegacyPreferencesPreparationFailureReason.SnapshotReference
                        : LegacyPreferencesPreparationFailureReason.SnapshotCreation,
                    CleanupStatusFor(failure), exception is OperationCanceledException);
            throw;
        }
    }

    internal static PreparedImportFileLease Open(string path, bool deleteOnDispose, bool denyParentDelete = false)
    {
        var fullPath = Path.GetFullPath(path);
        var parentPath = Path.GetDirectoryName(fullPath) ?? throw new IOException("The import file has no parent directory.");
        var directories = denyParentDelete
            ? OpenDirectoryChain(parentPath, FileShare.Read)
            : OpenDirectoryChain(parentPath, FileShare.Read | FileShare.Write | FileShare.Delete);
        FileStream? stream = null;
        try
        {
            // General destination/export callers retain their established writable
            // stream semantics; the snapshot path uses the metadata-only factory above.
            stream = new FileStream(fullPath, FileMode.Open, FileAccess.ReadWrite,
                FileShare.Read | FileShare.Write, 4096, FileOptions.SequentialScan | FileOptions.Asynchronous);
            var identity = PhysicalFileIdentity.ReadIdentity(stream.SafeFileHandle);
            if (identity.NumberOfLinks != 1) throw new InvalidOperationException("The import file must have exactly one link.");
            return new PreparedImportFileLease(fullPath, stream, null, null, null, directories, identity, deleteOnDispose);
        }
        catch
        {
            stream?.Dispose(); DisposeDirectories(directories); throw;
        }
    }

    /// <summary>Transitions a prepared snapshot from SQLite backup to read-protected lifetime.</summary>
    internal void EstablishReadProtection()
    {
        var guard = _metadataGuard ?? throw new ObjectDisposedException(nameof(PreparedImportFileLease));
        var reference = _objectReference ?? throw new ObjectDisposedException(nameof(PreparedImportFileLease));
        if (_readProtection is not null) return;
        if (!IsCurrent()) throw new InvalidOperationException("The prepared snapshot identity or parent changed.");
        _readProtection = PhysicalFileIdentity.ReopenReadProtectedHandle(reference);
    }

    internal bool HasReadProtection => _readProtection is not null;

    internal void EnsureReadProtectedCurrent(PhysicalFile expected)
    {
        if (_readProtection is null) throw new InvalidOperationException("The prepared snapshot has no read protection.");
        if (!IsCurrent() || !PhysicalFileIdentity.HasSameIdentity(expected, _metadataGuard ?? throw new ObjectDisposedException(nameof(PreparedImportFileLease))))
            throw new InvalidOperationException("The prepared snapshot identity or parent changed.");
    }

    internal bool IsCurrent()
    {
        var file = _stream?.SafeFileHandle ?? _metadataGuard;
        return file is not null && !file.IsInvalid &&
            PhysicalFileIdentity.HasSameIdentity(_identity, file) &&
            _identity.NumberOfLinks == 1 &&
            _directories.All(static directory => !directory.Handle.IsInvalid && !PhysicalFileIdentity.IsReparsePoint(directory.Handle) &&
                PhysicalFileIdentity.HasSameIdentity(directory.Identity, directory.Handle));
    }

    internal bool TryDeleteOwned(out string? failure, Action? beforeDisposition = null)
    {
        failure = null;
        if (!_deleteOnDispose) return true;
        var reference = _objectReference;
        var file = _stream;
        var metadataGuard = _metadataGuard;
        if (reference is null || (file is null && metadataGuard is null)) { failure = "SnapshotCleanupUnavailable"; return false; }
        if (!IsCurrent()) { failure = "SnapshotIdentityChanged"; return false; }

        // Close all data/name guards only after SQL has closed. The retained
        // object reference remains alive so cleanup never re-resolves a pathname.
        _stream = null; file?.Dispose();
        _metadataGuard = null; metadataGuard?.Dispose();
        _readProtection?.Dispose(); _readProtection = null;
        DisposeDirectories(_directories);
        try
        {
            beforeDisposition?.Invoke();
            using var deleteHandle = PhysicalFileIdentity.ReopenFile(reference, FileAccess.Read, FileShare.Read | FileShare.Write | FileShare.Delete, delete: true, writeAttributes: true);
            var current = PhysicalFileIdentity.ReadIdentity(deleteHandle);
            if (!PhysicalFileIdentity.HasSameIdentity(_identity, deleteHandle) || current.NumberOfLinks != 1)
            { failure = "SnapshotIdentityChanged"; return false; }
            PhysicalFileIdentity.DeleteByHandle(deleteHandle);
            _objectReference = null;
            reference.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { failure = "SnapshotDeleteFailed"; return false; }
    }

    public void Dispose()
    {
        if (_stream is null && _metadataGuard is null && _objectReference is null && _readProtection is null) return;
        if (_deleteOnDispose) _ = TryDeleteOwned(out _);
        _stream?.Dispose(); _stream = null;
        _readProtection?.Dispose(); _readProtection = null;
        _metadataGuard?.Dispose(); _metadataGuard = null;
        _objectReference?.Dispose(); _objectReference = null;
        DisposeDirectories(_directories);
    }

    public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }

    private static IReadOnlyList<DirectoryGuard> OpenDirectoryChain(string parentPath, FileShare share)
    {
        var paths = new List<string>();
        var current = Path.GetFullPath(parentPath);
        while (true)
        {
            paths.Add(current);
            var root = Path.GetPathRoot(current);
            if (string.Equals(current, root, StringComparison.OrdinalIgnoreCase)) break;
            current = Directory.GetParent(current)?.FullName ?? throw new IOException("The import directory chain cannot be resolved safely.");
        }
        paths.Reverse();
        var opened = new List<DirectoryGuard>(paths.Count);
        try
        {
            foreach (var path in paths)
            {
                var handle = PhysicalFileIdentity.OpenDirectoryHandle(path, share, openReparsePoint: true);
                try
                {
                    if (PhysicalFileIdentity.IsReparsePoint(handle)) throw new IOException("The import directory chain contains a reparse point.");
                    opened.Add(new(handle, PhysicalFileIdentity.ReadIdentity(handle)));
                }
                catch { handle.Dispose(); throw; }
            }
            return opened;
        }
        catch { DisposeDirectories(opened); throw; }
    }

    private static void DisposeDirectories(IEnumerable<DirectoryGuard> directories)
    {
        foreach (var directory in directories.Reverse()) directory.Handle.Dispose();
    }

    private static bool TryDisposeAndDeleteCreated(string path, SafeFileHandle? metadataGuard, SafeFileHandle? reference, out string? failure)
    {
        failure = null;
        metadataGuard?.Dispose();
        if (reference is null)
        {
            failure = "SnapshotCleanupUnavailable";
            return false;
        }
        try
        {
            using var deleteHandle = PhysicalFileIdentity.ReopenFile(reference, FileAccess.Read, FileShare.Read | FileShare.Write | FileShare.Delete, delete: true, writeAttributes: true);
            PhysicalFileIdentity.DeleteByHandle(deleteHandle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            failure = "SnapshotDeleteFailed";
            reference.Dispose();
            return false;
        }
        reference.Dispose();
        return true;
    }

    internal static LegacyPreferencesPreparationCleanupStatus CleanupStatusFor(string failure) =>
        string.Equals(failure, "SnapshotCleanupUnavailable", StringComparison.Ordinal)
            ? LegacyPreferencesPreparationCleanupStatus.Unavailable
            : LegacyPreferencesPreparationCleanupStatus.Retained;
}
