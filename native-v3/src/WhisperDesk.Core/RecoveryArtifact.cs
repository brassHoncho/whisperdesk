using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace WhisperDesk.Core;

internal enum RecoveryCleanupOutcome { Deleted, VerifiedAbsent, Preserved }

internal sealed class RecoveryCleanupEvidence
{
    internal RecoveryCleanupEvidence(PendingRecording descriptor, RecoveryCleanupOutcome outcome)
    {
        Descriptor = descriptor;
        Outcome = outcome;
    }

    internal PendingRecording Descriptor { get; }
    internal RecoveryCleanupOutcome Outcome { get; }
}

internal sealed class RecoveryReadLease : IDisposable
{
    private SafeFileHandle? _handle;

    internal RecoveryReadLease(SafeFileHandle handle, CaptureResult capture)
    {
        _handle = handle;
        Capture = capture;
    }

    internal CaptureResult Capture { get; }
    internal bool IsHeld => _handle is { IsClosed: false, IsInvalid: false };

    public void Dispose() => Interlocked.Exchange(ref _handle, null)?.Dispose();
}

internal static class RecoveryArtifact
{
    private const uint GenericRead = 0x80000000;
    private const uint Delete = 0x00010000;
    private const uint OpenExisting = 3;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int ErrorFileNotFound = 2;

    internal static async Task<PendingRecording> RegisterAsync(
        RecoveryStoreLease lease,
        RecoveryRegistrationDraft draft,
        CancellationToken ct)
    {
        if (!lease.IsExclusive) throw new InvalidOperationException("Registration requires exclusive recovery ownership.");
        if (draft.RecordingId == Guid.Empty || draft.Capture.SessionId != draft.RecordingId ||
            draft.Capture.Outcome != CaptureOutcome.Complete || !draft.Capture.IsReadableWav ||
            draft.Capture.AcceptedSamples <= 0 || draft.Capture.AcceptedSamples != draft.Capture.CommittedSamples)
            throw new RecoveryLeaseException(RecoveryResultCode.UnavailableArtifact, "The retained capture is not complete recovery audio.");
        RecoveryProviderIdentity provider;
        string profile;
        IReadOnlyList<VocabularyEntry> vocabulary;
        DateTimeOffset createdUtc;
        try
        {
            createdUtc = draft.CreatedUtc;
            if (createdUtc.Offset != TimeSpan.Zero || createdUtc.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture).Length != 28)
                throw new ArgumentException("The original creation time must be UTC.");
            var capabilities = draft.Request.Provider.Capabilities;
            if (capabilities.Destination != ProviderDestination.Local)
                throw new ArgumentException("Only a local provider can own recovery audio.");
            profile = draft.Request.Profile;
            RecoveryValidation.DemandText(profile, nameof(draft.Request), 256, 1024, allowEmpty: true);
            vocabulary = draft.Request.Vocabulary;
            _ = RecoveryVocabularyCodec.Encode(profile, vocabulary);
            provider = RecoveryProviderIdentity.Create(
                draft.Request.Configuration.Kind, capabilities.Id, draft.Request.Configuration.Hash,
                draft.Request.Configuration.ExpectedBytes, draft.Request.Configuration.RequestedDevice,
                draft.Request.Configuration.RuntimeSelection);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            throw new RecoveryLeaseException(RecoveryResultCode.UnavailableMetadata, "Recovery metadata is unavailable; audio was preserved.", error);
        }

        var leaf = Path.GetFileName(draft.Capture.Artifact.Path);
        RecoveryValidation.DemandLeaf(leaf, draft.RecordingId);
        var expectedPath = Path.Combine(lease.SessionsIdentity.FinalPath, leaf);
        if (!SamePath(expectedPath, draft.Capture.Artifact.Path))
            throw new RecoveryLeaseException(RecoveryResultCode.UnavailableArtifact, "The retained capture is outside the current Sessions directory.");

        SafeFileHandle? handle = null;
        try
        {
            handle = File.OpenHandle(expectedPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
            var identity = CaptureHandleIdentityReader.Read(handle);
            DemandHeldArtifact(lease, identity, expectedPath, draft.Capture.Artifact.VolumeSerialNumber, draft.Capture.Artifact.FileIndex);
            var digest = await VerifyWavAsync(handle, draft.Capture.AcceptedSamples, draft.Capture.CommittedSamples, ct).ConfigureAwait(false);
            return new PendingRecording(
                draft.RecordingId, 1, createdUtc, RecoveryState.Pending, Guid.NewGuid(), leaf,
                lease.SessionsIdentity.VolumeSerialNumber, lease.SessionsIdentity.FileIndex,
                lease.DatabaseIdentity.VolumeSerialNumber, lease.DatabaseIdentity.FileIndex,
                identity.VolumeSerialNumber, identity.FileIndex,
                draft.Capture.AcceptedSamples, draft.Capture.CommittedSamples, checked((long)identity.FileSize), digest,
                provider, profile, vocabulary);
        }
        catch (RecoveryLeaseException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or NotSupportedException or CryptographicException)
        {
            throw new RecoveryLeaseException(RecoveryResultCode.UnavailableArtifact, "The retained recovery audio could not be verified.", error);
        }
        finally { handle?.Dispose(); }
    }

    internal static async Task<RecoveryReadLease> OpenReadAsync(RecoveryStoreLease lease, PendingRecording descriptor, CancellationToken ct)
    {
        DemandBinding(lease, descriptor);
        var path = Path.Combine(lease.SessionsIdentity.FinalPath, descriptor.WavLeaf);
        SafeFileHandle? handle = null;
        try
        {
            handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
            var identity = CaptureHandleIdentityReader.Read(handle);
            DemandHeldArtifact(lease, identity, path, descriptor.WavVolume, descriptor.WavFile);
            var digest = await VerifyWavAsync(handle, descriptor.AcceptedSamples, descriptor.CommittedSamples, ct).ConfigureAwait(false);
            if (!string.Equals(digest, descriptor.WavSha256, StringComparison.Ordinal) || identity.FileSize != (ulong)descriptor.WavBytes)
                throw new RecoveryLeaseException(RecoveryResultCode.UnavailableArtifact, "The retained recovery audio changed.");
            var result = new CaptureResult(descriptor.RecordingId, CaptureOutcome.Complete,
                identity.ToArtifact(), descriptor.AcceptedSamples, descriptor.CommittedSamples, true, null);
            var owned = new RecoveryReadLease(handle, result);
            handle = null;
            return owned;
        }
        catch (RecoveryLeaseException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or NotSupportedException or CryptographicException)
        {
            throw new RecoveryLeaseException(RecoveryResultCode.UnavailableArtifact, "The retained recovery audio could not be opened.", error);
        }
        finally { handle?.Dispose(); }
    }

    internal static async Task<RecoveryCleanupEvidence> CleanupAsync(RecoveryStoreLease lease, PendingRecording descriptor, CancellationToken ct)
    {
        if (descriptor.State is not (RecoveryState.DiscardRequested or RecoveryState.SavedCleanupPending))
            throw new InvalidOperationException("Only a persisted cleanup state authorizes recovery deletion.");
        DemandBinding(lease, descriptor);
        var path = Path.Combine(lease.SessionsIdentity.FinalPath, descriptor.WavLeaf);
        var handle = CreateFile(path, GenericRead | Delete, 0, IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error == ErrorFileNotFound) return new(descriptor, RecoveryCleanupOutcome.VerifiedAbsent);
            return new(descriptor, RecoveryCleanupOutcome.Preserved);
        }

        using (handle)
        {
            try
            {
                var identity = CaptureHandleIdentityReader.Read(handle);
                DemandHeldArtifact(lease, identity, path, descriptor.WavVolume, descriptor.WavFile);
                var digest = await VerifyWavAsync(handle, descriptor.AcceptedSamples, descriptor.CommittedSamples, ct).ConfigureAwait(false);
                if (!string.Equals(digest, descriptor.WavSha256, StringComparison.Ordinal) || identity.FileSize != (ulong)descriptor.WavBytes)
                    return new(descriptor, RecoveryCleanupOutcome.Preserved);
                var disposition = new FileDispositionInfo { DeleteFile = true };
                if (!SetFileInformationByHandle(handle, FileInfoByHandleClass.FileDispositionInfo, ref disposition, (uint)Marshal.SizeOf<FileDispositionInfo>()))
                    return new(descriptor, RecoveryCleanupOutcome.Preserved);
            }
            catch (OperationCanceledException) { throw; }
            catch (RecoveryLeaseException) { return new(descriptor, RecoveryCleanupOutcome.Preserved); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or CryptographicException)
            {
                return new(descriptor, RecoveryCleanupOutcome.Preserved);
            }
        }
        return new(descriptor, RecoveryCleanupOutcome.Deleted);
    }

    internal static void DemandBinding(RecoveryStoreLease lease, PendingRecording descriptor)
    {
        if (descriptor.SessionsVolume != lease.SessionsIdentity.VolumeSerialNumber ||
            descriptor.SessionsFile != lease.SessionsIdentity.FileIndex ||
            descriptor.DatabaseVolume != lease.DatabaseIdentity.VolumeSerialNumber ||
            descriptor.DatabaseFile != lease.DatabaseIdentity.FileIndex)
            throw new RecoveryLeaseException(RecoveryResultCode.UnavailableMetadata, "The recovery descriptor belongs to a different data store.");
    }

    private static void DemandHeldArtifact(RecoveryStoreLease lease, CaptureHandleIdentity identity, string expectedPath, ulong volume, ulong file)
    {
        if ((identity.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || identity.NumberOfLinks != 1 ||
            identity.VolumeSerialNumber != volume || identity.FileIndex != file ||
            identity.VolumeSerialNumber != lease.SessionsIdentity.VolumeSerialNumber ||
            !SamePath(identity.FinalPath, expectedPath) || !SamePath(Path.GetDirectoryName(identity.FinalPath), lease.SessionsIdentity.FinalPath))
            throw new RecoveryLeaseException(RecoveryResultCode.UnavailableArtifact, "The retained recovery audio changed or is aliased.");
    }

    private static async Task<string> VerifyWavAsync(SafeFileHandle handle, long acceptedSamples, long committedSamples, CancellationToken ct)
    {
        if (acceptedSamples is <= 0 or > CapturePcm16.MaxCaptureSamples || committedSamples != acceptedSamples)
            throw new InvalidDataException();
        var pcmBytes = checked(committedSamples * CapturePcm16.BytesPerSample);
        var totalBytes = checked(44 + pcmBytes);
        var identity = CaptureHandleIdentityReader.Read(handle);
        if (identity.FileSize != (ulong)totalBytes) throw new InvalidDataException();
        var header = new byte[44];
        await ReadExactlyAsync(handle, header, 0, ct).ConfigureAwait(false);
        if (!header.AsSpan(0, 4).SequenceEqual("RIFF"u8) || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4)) != 36 + pcmBytes ||
            !header.AsSpan(8, 8).SequenceEqual("WAVEfmt "u8) || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16, 4)) != 16 ||
            BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(20, 2)) != 1 || BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(22, 2)) != 1 ||
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24, 4)) != CapturePcm16.SampleRate ||
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(28, 4)) != CapturePcm16.SampleRate * CapturePcm16.BytesPerSample ||
            BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(32, 2)) != CapturePcm16.BytesPerSample ||
            BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(34, 2)) != 16 || !header.AsSpan(36, 4).SequenceEqual("data"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(40, 4)) != pcmBytes)
            throw new InvalidDataException();

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long offset = 0;
        while (offset < totalBytes)
        {
            var length = (int)Math.Min(buffer.Length, totalBytes - offset);
            var read = await RandomAccess.ReadAsync(handle, buffer.AsMemory(0, length), offset, ct).ConfigureAwait(false);
            if (read <= 0) throw new EndOfStreamException();
            hash.AppendData(buffer, 0, read);
            offset += read;
        }
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static async Task ReadExactlyAsync(SafeFileHandle handle, Memory<byte> destination, long offset, CancellationToken ct)
    {
        var read = 0;
        while (read < destination.Length)
        {
            var count = await RandomAccess.ReadAsync(handle, destination[read..], offset + read, ct).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException();
            read += count;
        }
    }

    private static bool SamePath(string? left, string? right) => left is not null && right is not null && string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo { [MarshalAs(UnmanagedType.Bool)] public bool DeleteFile; }
    private enum FileInfoByHandleClass { FileDispositionInfo = 4 }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, FileInfoByHandleClass fileInformationClass, ref FileDispositionInfo fileInformation, uint bufferSize);
}
