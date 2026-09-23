using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace WhisperDesk.Core;

internal enum VadMaterializationState { Prepared, Unavailable, Cancelled, StorageAttention }
internal enum VadCleanupState { NotRequested, Released, StorageAttention }
internal sealed record VadCleanupResult(VadCleanupState State, string Reason);
internal sealed record VadMaterializationResult(
    VadMaterializationState State,
    string Reason,
    VadMaterializationOwner? Owner,
    VadRuntimeDescriptor? Descriptor,
    long ContentBytes);
internal enum VadCleanupCheckpoint { LeafValidated, DirectoryValidated, BeforeReservationRelease, ReservationValidated }

[SupportedOSPlatform("windows")]
internal sealed class VadMaterializationOwner
{
    private const uint FileReadAttributes = 0x80;
    private const uint ReadControl = 0x00020000;
    private const uint Delete = 0x00010000;
    private const uint FileShareRead = 1;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int ErrorFileNotFound = 2;
    private readonly object _gate = new();
    private readonly CaptureDirectoryLease _parentLease;
    private readonly CaptureHandleIdentity _parentIdentity;
    private readonly string _areaPath;
    private readonly CaptureHandleIdentity _areaIdentity;
    private readonly SafeFileHandle _areaHandle;
    private readonly string _reservationPath;
    private CaptureHandleIdentity? _reservationIdentity;
    private readonly SafeFileHandle _reservationHandle;
    private readonly Action<VadCleanupCheckpoint, string>? _cleanupCheckpoint;
    private readonly Func<string, bool, int?>? _cleanupOpenError;
    private readonly Dictionary<string, OwnedEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly TaskCompletionSource _preparationSettled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<VadCleanupResult>? _cleanupTask;
    private bool _handlesReleased;

    internal VadMaterializationOwner(
        CaptureDirectoryLease parentLease,
        string areaPath,
        SafeFileHandle areaHandle,
        CaptureHandleIdentity areaIdentity,
        string reservationPath,
        SafeFileHandle reservationHandle,
        Action<VadCleanupCheckpoint, string>? cleanupCheckpoint,
        Func<string, bool, int?>? cleanupOpenError)
    {
        _parentLease = parentLease;
        _parentIdentity = parentLease.Directory;
        _areaPath = areaPath;
        _areaHandle = areaHandle;
        _areaIdentity = areaIdentity;
        _reservationPath = reservationPath;
        _reservationHandle = reservationHandle;
        _cleanupCheckpoint = cleanupCheckpoint;
        _cleanupOpenError = cleanupOpenError;
    }

    internal VadRuntimeDescriptor? Descriptor { get; private set; }
    internal VadCleanupResult CleanupResult { get; private set; } = new(VadCleanupState.NotRequested, "not-requested");
    internal bool CleanupRequested { get { lock (_gate) return _cleanupTask is not null; } }

    internal void Record(string path, bool directory, CaptureHandleIdentity identity, SafeFileHandle? retainedDirectoryHandle = null)
    {
        if (!_entries.TryAdd(path, new(path, directory, identity, retainedDirectoryHandle)))
        {
            retainedDirectoryHandle?.Dispose();
            throw new IOException("VAD materialization ownership rejected.");
        }
    }

    internal void RecordUnverified(string path, bool directory)
    {
        if (!_entries.ContainsKey(path)) _entries.Add(path, new(path, directory, null, null));
    }

    internal void SetReservationIdentity(CaptureHandleIdentity identity) => _reservationIdentity = identity;

    internal void Publish(VadRuntimeDescriptor descriptor) => Descriptor = descriptor;
    internal void MarkPreparationSettled() => _preparationSettled.TrySetResult();

    internal Task<VadCleanupResult> CleanupAfterRetirementAsync() => StartCleanup();
    internal Task<VadCleanupResult> CleanupUnpublishedAsync() => StartCleanup();

    private Task<VadCleanupResult> StartCleanup()
    {
        lock (_gate) return _cleanupTask ??= CleanupCoreAsync();
    }

    private async Task<VadCleanupResult> CleanupCoreAsync()
    {
        await _preparationSettled.Task.ConfigureAwait(false);
        try
        {
            ValidateAnchorsAndClosure();
            foreach (var entry in _entries.Values.Where(entry => !entry.Directory).OrderByDescending(entry => entry.Path.Length))
                DeleteOwned(entry, allowMissingLeaf: true, VadCleanupCheckpoint.LeafValidated);

            foreach (var entry in _entries.Values.Where(entry => entry.Directory).OrderByDescending(entry => entry.Path.Length))
            {
                entry.RetainedHandle?.Dispose();
                entry.RetainedHandle = null;
                DeleteOwned(entry, allowMissingLeaf: false, VadCleanupCheckpoint.DirectoryValidated);
            }

            _cleanupCheckpoint?.Invoke(VadCleanupCheckpoint.BeforeReservationRelease, _reservationPath);
            ValidateAreaOccupancy(includeRoot: false);
            if (_reservationIdentity is not { } reservationIdentity)
                throw new IOException("VAD materialization reservation identity unavailable.");
            ValidateRetained(_reservationHandle, reservationIdentity, _reservationPath, false);
            _cleanupCheckpoint?.Invoke(VadCleanupCheckpoint.ReservationValidated, _reservationPath);
            MarkDelete(_reservationHandle);
            _reservationHandle.Dispose();
            ReleaseRemainingHandles();
            CleanupResult = new(VadCleanupState.Released, "released");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            ReleaseRemainingHandles();
            CleanupResult = new(VadCleanupState.StorageAttention, "storage-attention");
        }
        return CleanupResult;
    }

    private void ValidateAnchorsAndClosure()
    {
        using (var parent = File.OpenHandle(VadNativePath.ForIo(_parentIdentity.FinalPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                   (FileOptions)0x02000000))
        {
            var current = CaptureHandleIdentityReader.Read(parent);
            if (!current.IsSameFile(_parentIdentity) || (current.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("VAD materialization parent changed.");
        }
        ValidateRetained(_areaHandle, _areaIdentity, _areaPath, true);
        if (_reservationIdentity is not { } reservationIdentity) throw new IOException("VAD materialization reservation identity unavailable.");
        ValidateRetained(_reservationHandle, reservationIdentity, _reservationPath, false);
        ValidateAreaOccupancy(includeRoot: true);

        var root = RootEntry();
        if (root is not null)
        {
            if (root.Identity is not { } rootIdentity || root.RetainedHandle is null) throw new IOException("VAD materialization root identity unavailable.");
            ValidateRetained(root.RetainedHandle, rootIdentity, root.Path, true);
            var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root.Path };
            var pending = new Stack<string>(); pending.Push(root.Path);
            while (pending.TryPop(out var directory))
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (actual.Count >= _entries.Count || !actual.Add(path) || !_entries.TryGetValue(path, out var expected))
                        throw new IOException("VAD materialization closure changed.");
                    if (expected.Directory) pending.Push(path);
                }
            }
        }
    }

    private void ValidateAreaOccupancy(bool includeRoot)
    {
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _reservationPath };
        if (includeRoot && RootEntry() is { } root) expected.Add(root.Path);
        var limit = expected.Count;
        var count = 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(_areaPath))
        {
            if (++count > limit || !expected.Remove(path))
                throw new IOException("VAD materialization area occupancy changed.");
        }
        if (expected.Count != 0) throw new IOException("VAD materialization area occupancy changed.");
    }

    private OwnedEntry? RootEntry() =>
        _entries.Values.Where(entry => entry.Directory).OrderBy(entry => entry.Path.Length).FirstOrDefault();

    private void DeleteOwned(OwnedEntry entry, bool allowMissingLeaf, VadCleanupCheckpoint checkpoint)
    {
        using var handle = OpenForDeletion(entry, allowMissingLeaf);
        if (handle is null) return;
        _cleanupCheckpoint?.Invoke(checkpoint, entry.Path);
        MarkDelete(handle);
    }

    private SafeFileHandle? OpenForDeletion(OwnedEntry entry, bool allowMissingLeaf)
    {
        if (entry.Identity is not { } expectedIdentity)
            throw new IOException("VAD materialization identity unavailable.");
        var injectedError = _cleanupOpenError?.Invoke(entry.Path, entry.Directory);
        if (injectedError is { } fault)
        {
            if (fault == ErrorFileNotFound && allowMissingLeaf) return ReconcileMissingLeaf(entry);
            throw new IOException($"VAD materialization cleanup open failed: {fault}.");
        }
        var handle = CreateFileW(VadNativePath.ForIo(entry.Path), FileReadAttributes | ReadControl | Delete, FileShareRead, 0, OpenExisting,
            FileFlagOpenReparsePoint | (entry.Directory ? FileFlagBackupSemantics : 0), 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error == ErrorFileNotFound && allowMissingLeaf) return ReconcileMissingLeaf(entry);
            throw new IOException($"VAD materialization cleanup open failed: {error}.");
        }
        try
        {
            var current = CaptureHandleIdentityReader.Read(handle);
            if (!current.IsSameFile(expectedIdentity)) throw new IOException("VAD materialization identity changed.");
            _ = VadRuntimeSecurity.ValidateHeld(handle, entry.Path, entry.Directory);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private SafeFileHandle? ReconcileMissingLeaf(OwnedEntry entry)
    {
        var parentPath = Path.GetDirectoryName(entry.Path) ?? throw new IOException("VAD materialization parent unavailable.");
        if (!_entries.TryGetValue(parentPath, out var parent) || !parent.Directory ||
            parent.Identity is not { } parentIdentity || parent.RetainedHandle is null)
            throw new IOException("VAD materialization parent unavailable.");
        ValidateRetained(parent.RetainedHandle, parentIdentity, parent.Path, true);
        return null;
    }

    private static void MarkDelete(SafeFileHandle handle)
    {
        var disposition = new FileDispositionInfo { DeleteFile = true };
        if (!SetFileInformationByHandle(handle, 4, ref disposition, (uint)Marshal.SizeOf<FileDispositionInfo>()))
            throw new IOException($"VAD materialization handle deletion failed: {Marshal.GetLastWin32Error()}.");
    }

    private static void ValidateRetained(SafeFileHandle handle, CaptureHandleIdentity expected, string path, bool directory)
    {
        var current = CaptureHandleIdentityReader.Read(handle);
        if (!current.IsSameFile(expected)) throw new IOException("VAD materialization identity changed.");
        _ = VadRuntimeSecurity.ValidateHeld(handle, path, directory);
    }

    private void ReleaseRemainingHandles()
    {
        if (_handlesReleased) return;
        _handlesReleased = true;
        foreach (var entry in _entries.Values)
        {
            entry.RetainedHandle?.Dispose();
            entry.RetainedHandle = null;
        }
        _reservationHandle.Dispose();
        _areaHandle.Dispose();
        _parentLease.Dispose();
    }

    private sealed class OwnedEntry(string path, bool directory, CaptureHandleIdentity? identity, SafeFileHandle? retainedHandle)
    {
        internal string Path { get; } = path;
        internal bool Directory { get; } = directory;
        internal CaptureHandleIdentity? Identity { get; } = identity;
        internal SafeFileHandle? RetainedHandle { get; set; } = retainedHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo { [MarshalAs(UnmanagedType.Bool)] internal bool DeleteFile; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string path, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle handle, int informationClass, ref FileDispositionInfo information, uint size);
}
