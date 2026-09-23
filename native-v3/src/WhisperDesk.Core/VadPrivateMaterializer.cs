using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace WhisperDesk.Core;

internal enum VadMaterializationCheckpoint { ReservationCreated, BeforeManifest, DuringManifest, DuringPayload, BeforeVerification, BeforePublication }
internal enum VadCreationFault { DirectoryBeforeRegistration, FileBeforeRegistration }
internal sealed record VadMaterializationTestOptions(
    long? AvailableFreeBytes = null,
    long? FailAfterWrittenBytes = null,
    Action<VadMaterializationCheckpoint>? Checkpoint = null,
    Action<VadMaterializationOwner>? OwnerCreated = null,
    Action<VadCleanupCheckpoint, string>? CleanupCheckpoint = null,
    Func<string, bool, int?>? CleanupOpenError = null,
    VadCreationFault? CreationFault = null,
    Action<Task>? VerificationInFlight = null);

[SupportedOSPlatform("windows")]
internal static class VadPrivateMaterializer
{
    private const long FreeSpaceHeadroom = 64L * 1024 * 1024;
    private const long BookkeepingLimit = 64L * 1024;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint Delete = 0x00010000;
    private const uint FileShareRead = 1;
    private const uint CreateNew = 1;
    private const uint FileFlagOverlapped = 0x40000000;
    private const int ErrorAlreadyExists = 183;

    internal static async Task<VadMaterializationResult> PrepareCurrentApplicationAsync(string? destinationParent, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Cancelled(null, 0);
        if (string.IsNullOrWhiteSpace(destinationParent)) return Unavailable();
        VadApplicationSource? source;
        try { source = VadApplicationSource.OpenCurrentApplication(); }
        catch (IOException) { return Unavailable(); }
        if (source is null) return Unavailable();
        using (source) return await PrepareAsync(source, destinationParent, null, token).ConfigureAwait(false);
    }

    internal static async Task<VadMaterializationResult> PrepareInjectedTestOnlyAsync(
        VadApplicationSourceTestContext context,
        string? destinationParent,
        VadMaterializationTestOptions? options,
        CancellationToken token)
    {
        if (token.IsCancellationRequested) return Cancelled(null, 0);
        if (string.IsNullOrWhiteSpace(destinationParent)) return Unavailable();
        VadApplicationSource source;
        try { source = VadApplicationSource.OpenInjectedTestOnly(context); }
        catch (IOException) { return Unavailable(); }
        using (source) return await PrepareAsync(source, destinationParent, options, token).ConfigureAwait(false);
    }

    private static async Task<VadMaterializationResult> PrepareAsync(
        VadApplicationSource source,
        string destinationParent,
        VadMaterializationTestOptions? options,
        CancellationToken token)
    {
        CaptureDirectoryLease? parentLease = null;
        SafeFileHandle? areaHandle = null;
        SafeFileHandle? reservationHandle = null;
        VadMaterializationOwner? owner = null;
        var written = new WriteCounter(options?.FailAfterWrittenBytes);
        try
        {
            token.ThrowIfCancellationRequested();
            var parent = CanonicalDestinationParent(destinationParent);
            parentLease = CaptureDirectoryLease.AcquireValidatedExtendedPath(parent);
            if (!string.Equals(parentLease.Directory.FinalPath, parent, StringComparison.OrdinalIgnoreCase)) return Unavailable();
            var approval = source.Approval;
            var manifest = approval.GetManifestBytes();
            var payloadBytes = approval.Entries.Aggregate(0L, (total, entry) => checked(total + entry.Bytes));
            if (approval.Entries.Count is < 1 or > 512 || manifest.Length is < 1 or > 1048576 || payloadBytes > 536870912L) return Unavailable();
            var contentBytes = checked(payloadBytes + manifest.LongLength);
            if (checked(contentBytes + BookkeepingLimit) < contentBytes) return Unavailable();
            var available = options?.AvailableFreeBytes ?? new DriveInfo(Path.GetPathRoot(parent)!).AvailableFreeSpace;
            if (available < checked(contentBytes + FreeSpaceHeadroom)) return Unavailable();

            var area = Path.Combine(parent, "vad-materialization");
            var reservation = Path.Combine(area, "reservation");
            var root = Path.Combine(area, "copy-" + Guid.NewGuid().ToString("N"));
            var directories = ExpectedDirectories(root, approval.Entries);
            ValidateGeneratedPaths(area, reservation, root, directories, approval.Entries);

            using var security = new PrivateSecurityAttributes();
            if (!CreateDirectoryW(VadNativePath.ForIo(area), ref security.Attributes))
            {
                if (Marshal.GetLastWin32Error() != ErrorAlreadyExists) return Unavailable();
            }
            areaHandle = VadRuntimeSecurity.OpenHeld(area, true);
            var areaIdentity = CaptureHandleIdentityReader.Read(areaHandle);
            _ = VadRuntimeSecurity.ValidateHeld(areaHandle, area, true);
            if (Directory.EnumerateFileSystemEntries(area).Take(1).Any()) return Unavailable();

            reservationHandle = CreateFileW(VadNativePath.ForIo(reservation), GenericRead | GenericWrite | Delete, FileShareRead, ref security.Attributes, CreateNew, 0, 0);
            if (reservationHandle.IsInvalid) return Unavailable();
            var ownedReservationHandle = reservationHandle;
            owner = new(parentLease, area, areaHandle, areaIdentity, reservation, ownedReservationHandle,
                options?.CleanupCheckpoint, options?.CleanupOpenError);
            parentLease = null; areaHandle = null; reservationHandle = null;
            options?.OwnerCreated?.Invoke(owner);
            var reservationIdentity = CaptureHandleIdentityReader.Read(ownedReservationHandle);
            _ = VadRuntimeSecurity.ValidateHeld(ownedReservationHandle, reservation, false);
            owner.SetReservationIdentity(reservationIdentity);
            options?.Checkpoint?.Invoke(VadMaterializationCheckpoint.ReservationCreated);
            token.ThrowIfCancellationRequested();

            CreatePrivateDirectory(root, security, owner, options);
            foreach (var directory in directories) CreatePrivateDirectory(directory, security, owner, options);

            options?.Checkpoint?.Invoke(VadMaterializationCheckpoint.BeforeManifest);
            token.ThrowIfCancellationRequested();
            var manifestHash = SHA256.HashData(manifest);
            await CopyOneAsync(source, owner, security, root, "manifest.json", manifest.LongLength,
                Convert.ToHexString(manifestHash).ToLowerInvariant(), written, options, VadMaterializationCheckpoint.DuringManifest, token).ConfigureAwait(false);
            foreach (var entry in approval.Entries)
            {
                token.ThrowIfCancellationRequested();
                await CopyOneAsync(source, owner, security, root, entry.RelativePath, entry.Bytes, entry.Sha256, written, options, VadMaterializationCheckpoint.DuringPayload, token).ConfigureAwait(false);
            }
            if (written.Value != contentBytes) throw new IOException("VAD materialization byte bound rejected.");

            source.Recheck();
            options?.Checkpoint?.Invoke(VadMaterializationCheckpoint.BeforeVerification);
            token.ThrowIfCancellationRequested();
            var rootIdentity = PrivateIdentity(root, true);
            var descriptor = VadRuntimeDescriptor.FromValidatedPreviewMaterialization(root, manifest.Length, manifestHash,
                new(checked((uint)rootIdentity.VolumeSerialNumber), rootIdentity.FileIndex), approval.ReviewIdentity);
            using (var lease = new VadRuntimeLease(descriptor))
            {
                var verification = lease.VerifyAsync(token);
                options?.VerificationInFlight?.Invoke(verification);
                await verification.ConfigureAwait(false);
            }
            source.Recheck();
            options?.Checkpoint?.Invoke(VadMaterializationCheckpoint.BeforePublication);
            token.ThrowIfCancellationRequested();
            if (owner.CleanupRequested) throw new IOException("VAD materialization cleanup already requested.");
            owner.Publish(descriptor);
            owner.MarkPreparationSettled();
            return new(VadMaterializationState.Prepared, "prepared", owner, descriptor, written.Value);
        }
        catch (OperationCanceledException)
        {
            if (owner is not null)
            {
                owner.MarkPreparationSettled();
                var cleanup = await owner.CleanupUnpublishedAsync().ConfigureAwait(false);
                return cleanup.State == VadCleanupState.Released ? Cancelled(owner, written.Value) : StorageAttention(owner, written.Value);
            }
            return Cancelled(null, written.Value);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CaptureException or System.ComponentModel.Win32Exception or OverflowException)
        {
            if (owner is not null)
            {
                owner.MarkPreparationSettled();
                var cleanup = await owner.CleanupUnpublishedAsync().ConfigureAwait(false);
                return cleanup.State == VadCleanupState.Released ? Unavailable(owner, written.Value) : StorageAttention(owner, written.Value);
            }
            return Unavailable(null, written.Value);
        }
        finally
        {
            reservationHandle?.Dispose();
            areaHandle?.Dispose();
            parentLease?.Dispose();
        }
    }

    private static async Task CopyOneAsync(
        VadApplicationSource source,
        VadMaterializationOwner owner,
        PrivateSecurityAttributes security,
        string root,
        string relative,
        long bytes,
        string sha256,
        WriteCounter counter,
        VadMaterializationTestOptions? options,
        VadMaterializationCheckpoint copyCheckpoint,
        CancellationToken token)
    {
        var target = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        var handle = CreateFileW(VadNativePath.ForIo(target), GenericRead | GenericWrite | Delete, FileShareRead, ref security.Attributes, CreateNew, FileFlagOverlapped, 0);
        if (handle.IsInvalid) { handle.Dispose(); throw new IOException("VAD materialization file creation failed."); }
        var recorded = false;
        try
        {
            if (options?.CreationFault == VadCreationFault.FileBeforeRegistration)
                throw new IOException("Injected test-only file registration failure.");
            var identity = CaptureHandleIdentityReader.Read(handle);
            _ = VadRuntimeSecurity.ValidateHeld(handle, target, false);
            owner.Record(target, false, identity);
            recorded = true;
            using var stream = new FileStream(handle, FileAccess.ReadWrite, 128 * 1024, isAsync: true);
            handle = null!;
            using var bounded = new BoundedWriteStream(stream, counter, () => options?.Checkpoint?.Invoke(copyCheckpoint));
            await source.CopyVerifiedAsync(relative, bounded, bytes, sha256, token).ConfigureAwait(false);
            await bounded.FlushAsync(token).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }
        finally
        {
            if (!recorded) owner.RecordUnverified(target, false);
            handle?.Dispose();
        }
    }

    private static void CreatePrivateDirectory(
        string path,
        PrivateSecurityAttributes security,
        VadMaterializationOwner owner,
        VadMaterializationTestOptions? options)
    {
        if (!CreateDirectoryW(VadNativePath.ForIo(path), ref security.Attributes)) throw new IOException("VAD materialization directory creation failed.");
        SafeFileHandle? handle = null;
        var recorded = false;
        try
        {
            if (options?.CreationFault == VadCreationFault.DirectoryBeforeRegistration)
                throw new IOException("Injected test-only directory registration failure.");
            handle = VadRuntimeSecurity.OpenHeld(path, true);
            var identity = CaptureHandleIdentityReader.Read(handle);
            _ = VadRuntimeSecurity.ValidateHeld(handle, path, true);
            owner.Record(path, true, identity, handle);
            recorded = true;
            handle = null;
        }
        finally
        {
            if (!recorded) owner.RecordUnverified(path, true);
            handle?.Dispose();
        }
    }

    private static IReadOnlyList<string> ExpectedDirectories(string root, IReadOnlyList<VadRuntimeEntry> entries)
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            for (var parent = Path.GetDirectoryName(Path.Combine(root, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)))!;
                 !string.Equals(parent, root, StringComparison.OrdinalIgnoreCase); parent = Path.GetDirectoryName(parent)!) directories.Add(parent);
        }
        return directories.OrderBy(path => path.Count(c => c == Path.DirectorySeparatorChar)).ThenBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void ValidateGeneratedPaths(
        string area,
        string reservation,
        string root,
        IReadOnlyList<string> directories,
        IReadOnlyList<VadRuntimeEntry> entries)
    {
        _ = VadNativePath.ForIo(area);
        _ = VadNativePath.ForIo(reservation);
        _ = VadNativePath.ForIo(root);
        foreach (var directory in directories) _ = VadNativePath.ForIo(directory);
        _ = VadNativePath.ForIo(Path.Combine(root, "manifest.json"));
        foreach (var entry in entries)
            _ = VadNativePath.ForIo(Path.Combine(root, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
    }

    private static string CanonicalDestinationParent(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32767 || path.StartsWith(@"\\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(path))
            throw new IOException("VAD materialization destination rejected.");
        var supplied = Path.TrimEndingDirectorySeparator(path);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!string.Equals(supplied, full, StringComparison.Ordinal)) throw new IOException("VAD materialization destination rejected.");
        var native = VadNativePath.ForIo(full);
        if (!Directory.Exists(native)) throw new IOException("VAD materialization destination rejected.");
        var depth = 0;
        for (DirectoryInfo? current = new(full); current is not null; current = current.Parent)
            if (++depth > 256) throw new IOException("VAD materialization destination rejected.");
        var type = new DriveInfo(Path.GetPathRoot(full)!).DriveType;
        if (type is DriveType.Network or DriveType.CDRom or DriveType.NoRootDirectory or DriveType.Unknown)
            throw new IOException("VAD materialization destination rejected.");
        return full;
    }

    private static CaptureHandleIdentity PrivateIdentity(string path, bool directory)
    {
        using var handle = VadRuntimeSecurity.OpenHeld(path, directory);
        _ = VadRuntimeSecurity.ValidateHeld(handle, path, directory);
        return CaptureHandleIdentityReader.Read(handle);
    }

    private static VadMaterializationResult Unavailable(VadMaterializationOwner? owner = null, long bytes = 0) =>
        new(VadMaterializationState.Unavailable, "unavailable", owner, null, bytes);
    private static VadMaterializationResult Cancelled(VadMaterializationOwner? owner, long bytes) =>
        new(VadMaterializationState.Cancelled, "cancelled", owner, null, bytes);
    private static VadMaterializationResult StorageAttention(VadMaterializationOwner owner, long bytes) =>
        new(VadMaterializationState.StorageAttention, "storage-attention", owner, null, bytes);

    private sealed class WriteCounter(long? failAfter)
    {
        internal long Value;
        internal long? FailAfter { get; } = failAfter;
    }

    private sealed class BoundedWriteStream(Stream inner, WriteCounter counter, Action afterWrite) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (counter.FailAfter is { } limit)
            {
                var remaining = limit - counter.Value;
                if (remaining <= 0) throw new IOException("Injected test-only materialization write failure.");
                if (buffer.Length > remaining)
                {
                    var partial = buffer[..checked((int)remaining)];
                    await inner.WriteAsync(partial, cancellationToken).ConfigureAwait(false);
                    counter.Value = checked(counter.Value + partial.Length);
                    throw new IOException("Injected test-only materialization write failure.");
                }
            }
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            counter.Value = checked(counter.Value + buffer.Length);
            afterWrite();
            cancellationToken.ThrowIfCancellationRequested();
        }
        protected override void Dispose(bool disposing) { }
    }

    private sealed class PrivateSecurityAttributes : IDisposable
    {
        private readonly GCHandle _pin;
        internal SecurityAttributes Attributes;

        internal PrivateSecurityAttributes()
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User?.Value ?? throw new IOException("VAD materialization identity unavailable.");
            var descriptor = new RawSecurityDescriptor($"O:{user}G:{user}D:P(A;;FA;;;{user})(A;;FA;;;SY)(A;;FA;;;BA)");
            var bytes = new byte[descriptor.BinaryLength]; descriptor.GetBinaryForm(bytes, 0);
            _pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            Attributes = new() { Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = _pin.AddrOfPinnedObject() };
        }

        public void Dispose() { if (_pin.IsAllocated) _pin.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SecurityAttributes { internal int Size; internal nint Descriptor; internal int Inherit; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, ref SecurityAttributes attributes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, ref SecurityAttributes attributes, uint creation, uint flags, nint template);
}
