using Microsoft.Win32.SafeHandles;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace WhisperDesk.Core;

internal sealed class LocalEditApprovedRootAnchor
{
    internal LocalEditApprovedRootAnchor(string canonicalDirectoryPath, uint volumeSerialNumber, ulong fileIndex)
    {
        var normalized = NormalizeCanonicalDirectory(canonicalDirectoryPath);
        if (normalized is null || volumeSerialNumber == 0 || fileIndex == 0)
            throw new ArgumentException("The approved local edit root is invalid.");
        CanonicalDirectoryPath = normalized;
        VolumeSerialNumber = volumeSerialNumber;
        FileIndex = fileIndex;
    }

    internal string CanonicalDirectoryPath { get; }
    internal uint VolumeSerialNumber { get; }
    internal ulong FileIndex { get; }

    private static string? NormalizeCanonicalDirectory(string? value)
    {
        if (value is not { Length: >= 3 } || value.Length > 4096 || !char.IsAsciiLetter(value[0]) ||
            value[1] != ':' || value[2] != '\\' || value.StartsWith("\\\\", StringComparison.Ordinal) ||
            value.Contains('/') || value.Contains('\0') || value.IndexOf(':', 2) >= 0)
            return null;
        var tail = value[3..];
        if (tail.EndsWith('\\')) tail = tail[..^1];
        var components = tail.Length == 0 ? [] : tail.Split('\\');
        if (components.Any(component => component.Length is < 1 or > 255 || component is "." or ".." ||
            component.EndsWith(' ') || component.EndsWith('.') ||
            component.Any(character => character < 32 || character is '<' or '>' or '"' or '|' or '?' or '*')))
            return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}

internal sealed class LocalEditDeveloperBuild
{
    internal LocalEditDeveloperBuild(string executablePath, string workingDirectory,
        long executableBytes, string executableSha256, string buildIdentitySha256,
        LocalEditApprovedRootAnchor? approvedRootAnchor = null)
    {
        if (!IsAbsoluteLocal(executablePath) || !IsAbsoluteLocal(workingDirectory) || executableBytes <= 0 ||
            !IsLowerSha256(executableSha256) || !IsLowerSha256(buildIdentitySha256))
            throw new ArgumentException("The accepted local edit build is invalid.");
        var executable = Path.GetFullPath(executablePath);
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory));
        if (!string.Equals(Path.GetDirectoryName(executable), directory, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase) ||
            (approvedRootAnchor is not null &&
             !IsSameOrDescendant(directory, approvedRootAnchor.CanonicalDirectoryPath)))
            throw new ArgumentException("The accepted local edit build is invalid.");
        ExecutablePath = executable;
        WorkingDirectory = directory;
        ExecutableBytes = executableBytes;
        ExecutableSha256 = executableSha256;
        BuildIdentitySha256 = buildIdentitySha256;
        ApprovedRootAnchor = approvedRootAnchor;
    }

    internal string ExecutablePath { get; }
    internal string WorkingDirectory { get; }
    internal long ExecutableBytes { get; }
    internal string ExecutableSha256 { get; }
    internal string BuildIdentitySha256 { get; }
    internal LocalEditApprovedRootAnchor? ApprovedRootAnchor { get; }

    private static bool IsLowerSha256(string? value) => value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static bool IsAbsoluteLocal(string? value) => value is { Length: >= 4 } &&
        char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] == '\\' &&
        !value.Contains('\0') && !value.Contains('/') && !value.StartsWith("\\\\", StringComparison.Ordinal);

    private static bool IsSameOrDescendant(string path, string root)
    {
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

internal interface ILocalEditRuntimeLease : IDisposable
{
    Task VerifyAsync(CancellationToken cancellationToken);
}

internal static class LocalEditDeveloperRuntime
{
    private const long ModelBytes = 1_270_808_448;
    private const string EnginePin = "5266f24da75dc449bd56cbed7addb9c8e4a6a73e";
    private const string ModelSha256 = "516a5ce4d26131c7e8278b57fa3ee877ca85c98a8a2bbe8ff0fd52aa8cc4322b";
    private const string TemplateSha256 = "273d8e0e683b885071fb17e08d71e5f2a5ddfb5309756181681de4f5a1822d80";

    internal static ILocalEditProvider CreateQwen35AcceptanceProvider(
        LocalEditDeveloperBuild acceptedBuild, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(acceptedBuild);
        ArgumentNullException.ThrowIfNull(timeProvider);
        return new LocalEditProvider(new WindowsLocalEditPeerFactory(acceptedBuild),
            CreateQwen35Profile(acceptedBuild), timeProvider);
    }

    internal static LocalEditProfile CreateQwen35Profile(LocalEditDeveloperBuild acceptedBuild)
    {
        ArgumentNullException.ThrowIfNull(acceptedBuild);
        return new LocalEditProfile(Convert.FromHexString(EnginePin),
            Convert.FromHexString(acceptedBuild.BuildIdentitySha256), ModelBytes,
            Convert.FromHexString(ModelSha256), Convert.FromHexString(TemplateSha256),
            LocalEditTemplateProfileId.Qwen35_2B_NoThinking, QwenForbiddenControls());
    }

    private static IEnumerable<string> QwenForbiddenControls()
    {
        string[] active = [
            "<|endoftext|>", "<|im_start|>", "<|im_end|>", "<|object_ref_start|>", "<|object_ref_end|>",
            "<|box_start|>", "<|box_end|>", "<|quad_start|>", "<|quad_end|>", "<|vision_start|>",
            "<|vision_end|>", "<|vision_pad|>", "<|image_pad|>", "<|video_pad|>", "<tool_call>",
            "</tool_call>", "<|fim_prefix|>", "<|fim_middle|>", "<|fim_suffix|>", "<|fim_pad|>",
            "<|repo_name|>", "<|file_sep|>", "<tool_response>", "</tool_response>", "<think>",
            "</think>", "<|audio_start|>", "<|audio_end|>", "<tts_pad>", "<tts_text_bos>",
            "<tts_text_eod>", "<tts_text_bos_single>", "<|audio_pad|>"
        ];
        foreach (var value in active) yield return value;
        for (var id = 248077; id <= 248319; id++) yield return $"[PAD{id}]";
    }
}

internal sealed class LocalEditExecutableLease : ILocalEditRuntimeLease
{
    internal const uint FileMutationMask = 0x000D0116;
    internal const uint DirectoryMutationMask = 0x000D0156;
    private const uint FileListDirectory = 0x1;
    private const uint FileReadAttributes = 0x80;
    private const uint ReadControl = 0x00020000;
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x1;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint OwnerSecurityInformation = 0x1;
    private const uint DaclSecurityInformation = 0x4;
    private const uint ErrorSuccess = 0;
    private const int MaximumPathCharacters = 4096;
    private const int MaximumPathComponents = 64;
    private const int MaximumComponentCharacters = 255;
    private readonly LocalEditDeveloperBuild _build;
    private readonly LocalEditRuntimeLeaseTestHooks? _testHooks;
    private SafeFileHandle? _executableHandle;
    private FileStream? _executable;
    private List<HeldDirectory>? _directories;
    private Exception? _releaseFailure;
    private bool _verificationStarted;
    private bool _executableReleaseAttempted;
    private bool _executableReleaseEstablished;
    private int _directoryReleaseAttempts;
    private int _directoryReleasesEstablished;
    private bool _verified;
    private bool _disposed;

    internal LocalEditExecutableLease(LocalEditDeveloperBuild build,
        LocalEditRuntimeLeaseTestHooks? testHooks = null)
    {
        _build = build ?? throw new ArgumentNullException(nameof(build));
        _testHooks = testHooks;
    }

    public async Task VerifyAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (_disposed || _verified || _verificationStarted) throw new InvalidOperationException("The local edit lease is invalid.");
        _verificationStarted = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var expectedDirectories = ValidatePathShape(_build.WorkingDirectory, _build.ExecutablePath);
            _directories = new List<HeldDirectory>(expectedDirectories.Count);
            uint? volumeSerial = null;
            for (var index = 0; index < expectedDirectories.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                HeldDirectory? held = null;
                try
                {
                    held = AcquireDirectory(expectedDirectories[index], qualifying: true);
                    held.Ordinal = index + 1;
                    _directories.Add(held);
                    held = null;
                    var owned = _directories[^1];
                    PopulateDirectoryIdentity(owned);
                    ValidateHeldDirectory(owned, volumeSerial);
                    volumeSerial ??= owned.Identity.VolumeSerialNumber;
                    _testHooks?.AfterDirectoryAcquired?.Invoke(index + 1);
                }
                finally { held?.Handle.Dispose(); }
            }

            ValidateHeldChain(_directories, expectedDirectories, _build.ApprovedRootAnchor);
            ValidateHeldSecurity(_directories[^1].Handle, directory: true);

            _executableHandle = CreateFileW(_build.ExecutablePath, GenericRead | ReadControl,
                FileShareRead, nint.Zero, OpenExisting,
                FileFlagOverlapped | FileFlagSequentialScan | FileFlagOpenReparsePoint, nint.Zero);
            if (_executableHandle.IsInvalid)
            {
                _executableHandle.Dispose();
                _executableHandle = null;
                throw new IOException("The local edit runtime executable is unavailable.");
            }
            _executable = new FileStream(_executableHandle, FileAccess.Read, 128 * 1024, isAsync: true);
            _testHooks?.AfterExecutableAcquired?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();

            var executableIdentity = QueryIdentity(_executable.SafeFileHandle);
            ValidateHeldFile(_executable.SafeFileHandle, executableIdentity, _directories[^1],
                _build.ExecutablePath, volumeSerial!.Value);
            ValidateHeldSecurity(_executable.SafeFileHandle, directory: false);
            if (_executable.Length != _build.ExecutableBytes)
                throw new IOException("The local edit runtime identity differs.");
            ValidateHeldChain(_directories, expectedDirectories, _build.ApprovedRootAnchor);
            ValidateHeldFile(_executable.SafeFileHandle, executableIdentity, _directories[^1],
                _build.ExecutablePath, volumeSerial.Value);

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            int read;
            while ((read = await _executable.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
            {
                hash.AppendData(buffer, 0, read);
                cancellationToken.ThrowIfCancellationRequested();
            }
            var actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actual, _build.ExecutableSha256, StringComparison.Ordinal))
                throw new IOException("The local edit runtime identity differs.");
            _executable.Position = 0;

            ValidateHeldChain(_directories, expectedDirectories, _build.ApprovedRootAnchor);
            ValidateHeldFile(_executable.SafeFileHandle, executableIdentity, _directories[^1],
                _build.ExecutablePath, volumeSerial.Value);
            ValidateHeldSecurity(_directories[^1].Handle, directory: true);
            ValidateHeldSecurity(_executable.SafeFileHandle, directory: false);
            cancellationToken.ThrowIfCancellationRequested();

            _verified = true;
        }
        catch (Exception verificationFailure)
        {
            try { ReleaseOwnedResources(); }
            catch (Exception releaseFailure)
            {
                throw new AggregateException("Local edit runtime verification and release both failed.",
                    verificationFailure, releaseFailure);
            }
            throw;
        }
    }

    public void Dispose()
    {
        if (!_disposed) _disposed = true;
        ReleaseOwnedResources();
    }

    internal LocalEditRuntimeLeaseOwnershipObservation ObserveOwnershipForTest() => new(
        _directories?.Count ?? 0,
        _directoryReleaseAttempts,
        _directoryReleasesEstablished,
        _executable is not null || _executableHandle is not null,
        _executableReleaseAttempted,
        _executableReleaseEstablished,
        _releaseFailure is not null);

    internal static SafeFileHandle OpenDirectoryForTest(string path, bool qualifying)
    {
        var held = AcquireDirectory(NormalizeDirectory(path), qualifying);
        try
        {
            PopulateDirectoryIdentity(held);
            return held.Handle;
        }
        catch
        {
            held.Handle.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    internal static void ValidateSecurityDescriptorForTest(RawSecurityDescriptor descriptor,
        SecurityIdentifier currentUser, bool directory) => ValidateSecurityDescriptor(descriptor, currentUser, directory);

    internal static void ValidateHeldChainAuthorityForTest(LocalEditDeveloperBuild build,
        IReadOnlyList<LocalEditHeldDirectoryIdentity> held)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(held);
        ValidateHeldChainAuthority(build.ApprovedRootAnchor, held);
    }

    private static List<string> ValidatePathShape(string directory, string executable)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var normalizedDirectory = NormalizeDirectory(directory);
        var normalizedExecutable = Path.GetFullPath(executable);
        if (normalizedDirectory.IndexOf(':', 2) >= 0 || normalizedExecutable.IndexOf(':', 2) >= 0 ||
            !string.Equals(Path.GetDirectoryName(normalizedExecutable), normalizedDirectory,
                StringComparison.OrdinalIgnoreCase))
            throw new IOException("The local edit runtime path is invalid.");
        var root = Path.GetPathRoot(normalizedDirectory) ?? throw new IOException("The local edit runtime path is invalid.");
        if (root.Length != 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\' ||
            normalizedDirectory.Length > MaximumPathCharacters || normalizedExecutable.Length > MaximumPathCharacters)
            throw new IOException("The local edit runtime path is invalid.");
        var components = normalizedDirectory[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (components.Length is < 1 or > MaximumPathComponents ||
            components.Any(component => component.Length is < 1 or > MaximumComponentCharacters ||
                component is "." or ".." || component.EndsWith(' ') || component.EndsWith('.')))
            throw new IOException("The local edit runtime path is invalid.");
        var executableName = Path.GetFileName(normalizedExecutable);
        if (executableName.Length is < 1 or > MaximumComponentCharacters || executableName is "." or ".." ||
            executableName.EndsWith(' ') || executableName.EndsWith('.') || executableName.Contains(':'))
            throw new IOException("The local edit runtime path is invalid.");
        var drive = new DriveInfo(root);
        if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
            throw new IOException("The local edit runtime path is invalid.");

        var result = new List<string>(components.Length + 1) { root };
        var current = root;
        foreach (var component in components)
        {
            current = Path.Combine(current, component);
            result.Add(NormalizeDirectory(current));
        }
        return result;
    }

    private static HeldDirectory AcquireDirectory(string path, bool qualifying)
    {
        var held = new HeldDirectory(path);
        var access = FileReadAttributes | (qualifying ? FileListDirectory | ReadControl : 0u);
        held.Handle = CreateFileW(path, access, FileShareRead, nint.Zero, OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint, nint.Zero);
        if (held.Handle.IsInvalid)
        {
            held.Handle.Dispose();
            throw new IOException("The local edit runtime directory is unavailable.");
        }
        return held;
    }

    private static void PopulateDirectoryIdentity(HeldDirectory held)
    {
        held.Identity = QueryIdentity(held.Handle);
        held.FinalPath = NormalizeDirectory(FinalPath(held.Handle));
    }

    private static void ValidateHeldChain(IReadOnlyList<HeldDirectory> held, IReadOnlyList<string> expected,
        LocalEditApprovedRootAnchor? approvedRootAnchor)
    {
        if (held.Count != expected.Count || held.Count == 0) throw new IOException("The local edit runtime chain is invalid.");
        var volume = held[0].Identity.VolumeSerialNumber;
        for (var index = 0; index < held.Count; index++)
        {
            var current = held[index];
            ValidateHeldDirectory(current, volume);
            if (!string.Equals(current.ExpectedPath, expected[index], StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(current.FinalPath, expected[index], StringComparison.OrdinalIgnoreCase))
                throw new IOException("The local edit runtime chain is invalid.");
            if (index > 0 && !string.Equals(Path.GetDirectoryName(current.FinalPath),
                    Path.TrimEndingDirectorySeparator(held[index - 1].FinalPath), StringComparison.OrdinalIgnoreCase))
                throw new IOException("The local edit runtime chain is invalid.");
        }
        ValidateHeldChainAuthority(approvedRootAnchor, held.Select(directory =>
            new LocalEditHeldDirectoryIdentity(directory.FinalPath, directory.Identity.VolumeSerialNumber,
                directory.Identity.FileIndex)));
    }

    private static void ValidateHeldChainAuthority(LocalEditApprovedRootAnchor? approvedRootAnchor,
        IEnumerable<LocalEditHeldDirectoryIdentity> held) =>
        ValidateApprovedRootAnchor(approvedRootAnchor, held);

    private static void ValidateApprovedRootAnchor(LocalEditApprovedRootAnchor? approvedRootAnchor,
        IEnumerable<LocalEditHeldDirectoryIdentity> held)
    {
        if (approvedRootAnchor is null) return;
        var matched = false;
        foreach (var identity in held)
        {
            string path;
            try
            {
                if (identity.CanonicalDirectoryPath is not { Length: >= 3 } ||
                    !char.IsAsciiLetter(identity.CanonicalDirectoryPath[0]) ||
                    identity.CanonicalDirectoryPath[1] != ':' || identity.CanonicalDirectoryPath[2] != '\\' ||
                    identity.CanonicalDirectoryPath.Contains('\0') || identity.CanonicalDirectoryPath.Contains('/') ||
                    identity.CanonicalDirectoryPath.StartsWith("\\\\", StringComparison.Ordinal) ||
                    identity.VolumeSerialNumber == 0 || identity.FileIndex == 0)
                    throw new IOException("The approved local edit root is unavailable.");
                path = NormalizeDirectory(identity.CanonicalDirectoryPath);
            }
            catch (IOException) { throw; }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new IOException("The approved local edit root is unavailable.", exception);
            }
            if (!string.Equals(path, approvedRootAnchor.CanonicalDirectoryPath,
                    StringComparison.OrdinalIgnoreCase)) continue;
            if (matched || identity.VolumeSerialNumber != approvedRootAnchor.VolumeSerialNumber ||
                identity.FileIndex != approvedRootAnchor.FileIndex)
                throw new IOException("The approved local edit root identity differs.");
            matched = true;
        }
        if (!matched) throw new IOException("The approved local edit root is unavailable.");
    }

    private static void ValidateHeldDirectory(HeldDirectory held, uint? expectedVolume)
    {
        var attributes = QueryAttributes(held.Handle);
        var identity = QueryIdentity(held.Handle);
        var finalPath = NormalizeDirectory(FinalPath(held.Handle));
        if ((attributes.Attributes & FileAttributes.Directory) == 0 ||
            (attributes.Attributes & FileAttributes.ReparsePoint) != 0 || attributes.ReparseTag != 0 ||
            identity.VolumeSerialNumber == 0 || identity.FileIndex == 0 ||
            (expectedVolume.HasValue && identity.VolumeSerialNumber != expectedVolume.Value) ||
            identity != held.Identity || !string.Equals(finalPath, held.FinalPath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The local edit runtime chain is invalid.");
    }

    private static void ValidateHeldFile(SafeFileHandle handle, FileIdentity original,
        HeldDirectory leaf, string expectedPath, uint volume)
    {
        var attributes = QueryAttributes(handle);
        var identity = QueryIdentity(handle);
        var path = Path.GetFullPath(FinalPath(handle));
        if ((attributes.Attributes & FileAttributes.Directory) != 0 ||
            (attributes.Attributes & FileAttributes.ReparsePoint) != 0 || attributes.ReparseTag != 0 ||
            identity.FileIndex == 0 || identity.VolumeSerialNumber != volume || identity != original ||
            !string.Equals(path, Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(path), leaf.ExpectedPath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(path), leaf.FinalPath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The local edit runtime identity differs.");
    }

    [SupportedOSPlatform("windows")]
    private static void ValidateHeldSecurity(SafeFileHandle handle, bool directory)
    {
        var status = GetSecurityInfo(handle, SeFileObject, OwnerSecurityInformation | DaclSecurityInformation,
            out _, out _, out _, out _, out var securityDescriptor);
        if (status != ErrorSuccess || securityDescriptor == nint.Zero)
        {
            if (securityDescriptor != nint.Zero) _ = LocalFree(securityDescriptor);
            throw new IOException("The local edit runtime ACL is unavailable.");
        }
        try
        {
            var length = GetSecurityDescriptorLength(securityDescriptor);
            if (length == 0 || length > 64 * 1024) throw new IOException("The local edit runtime ACL is unavailable.");
            var bytes = new byte[checked((int)length)];
            Marshal.Copy(securityDescriptor, bytes, 0, checked((int)length));
            var descriptor = new RawSecurityDescriptor(bytes, 0);
            using var identity = WindowsIdentity.GetCurrent();
            var current = identity.User ?? throw new IOException("The local edit runtime ACL is unavailable.");
            ValidateSecurityDescriptor(descriptor, current, directory);
        }
        finally { _ = LocalFree(securityDescriptor); }
    }

    [SupportedOSPlatform("windows")]
    private static void ValidateSecurityDescriptor(RawSecurityDescriptor descriptor,
        SecurityIdentifier currentUser, bool directory)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(currentUser);
        var owner = descriptor.Owner ?? throw new IOException("The local edit runtime ACL is not private.");
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        if (!owner.Equals(currentUser) && !owner.Equals(system) && !owner.Equals(administrators))
            throw new IOException("The local edit runtime ACL is not private.");
        if ((descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 ||
            (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0 ||
            descriptor.DiscretionaryAcl is null)
            throw new IOException("The local edit runtime ACL is not private.");

        var trusted = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { currentUser.Value, system.Value, administrators.Value };
        var mutationMask = directory ? DirectoryMutationMask : FileMutationMask;
        foreach (GenericAce ace in descriptor.DiscretionaryAcl)
        {
            if (ace is not CommonAce common || common.IsCallback ||
                common.AceQualifier is not (AceQualifier.AccessAllowed or AceQualifier.AccessDenied))
                throw new IOException("The local edit runtime ACL is unsupported.");
            if ((common.AceFlags & AceFlags.InheritOnly) != 0 || common.AceQualifier == AceQualifier.AccessDenied)
                continue;
            var rights = MapGenericRights(unchecked((uint)common.AccessMask));
            if ((rights & mutationMask) != 0 && !trusted.Contains(common.SecurityIdentifier.Value))
                throw new IOException("The local edit runtime ACL is not private.");
        }
    }

    private static uint MapGenericRights(uint rights)
    {
        const uint genericRead = 0x80000000;
        const uint genericWrite = 0x40000000;
        const uint genericExecute = 0x20000000;
        const uint genericAll = 0x10000000;
        const uint fileGenericRead = 0x00120089;
        const uint fileGenericWrite = 0x00120116;
        const uint fileGenericExecute = 0x001200A0;
        const uint fileAllAccess = 0x001F01FF;
        var mapped = rights & ~(genericRead | genericWrite | genericExecute | genericAll);
        if ((rights & genericRead) != 0) mapped |= fileGenericRead;
        if ((rights & genericWrite) != 0) mapped |= fileGenericWrite;
        if ((rights & genericExecute) != 0) mapped |= fileGenericExecute;
        if ((rights & genericAll) != 0) mapped |= fileAllAccess;
        return mapped;
    }

    private static FileIdentity QueryIdentity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var information))
            throw new IOException("The local edit runtime identity is unavailable.");
        return new FileIdentity(information.VolumeSerialNumber,
            ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow);
    }

    private static FileAttributeTag QueryAttributes(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out var information,
                (uint)Marshal.SizeOf<FileAttributeTag>()))
            throw new IOException("The local edit runtime identity is unavailable.");
        return information;
    }

    private static string NormalizeDirectory(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private void ReleaseOwnedResources()
    {
        Exception? currentFailure = null;
        if ((_executable is not null || _executableHandle is not null) && !_executableReleaseAttempted)
        {
            _executableReleaseAttempted = true;
            try
            {
                if (_executable is not null) _executable.Dispose();
                else _executableHandle!.Dispose();
                _testHooks?.AfterExecutableReleased?.Invoke();
                _executableReleaseEstablished = true;
                _executable = null;
                _executableHandle = null;
            }
            catch (Exception exception) { currentFailure = exception; }
        }

        if (_directories is not null)
        {
            for (var index = _directories.Count - 1; index >= 0; index--)
            {
                var directory = _directories[index];
                if (directory.ReleaseAttempted) continue;
                directory.ReleaseAttempted = true;
                _directoryReleaseAttempts++;
                try
                {
                    directory.Handle.Dispose();
                    _testHooks?.AfterDirectoryReleased?.Invoke(directory.Ordinal);
                    directory.ReleaseEstablished = true;
                    _directoryReleasesEstablished++;
                    _directories.RemoveAt(index);
                }
                catch (Exception exception) { currentFailure ??= exception; }
            }
            if (_directories.Count == 0) _directories = null;
        }

        _releaseFailure ??= currentFailure;
        if (_releaseFailure is not null) throw _releaseFailure;
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        var buffer = new char[MaximumPathCharacters];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0 || length >= buffer.Length) throw new IOException("The local edit runtime identity is unavailable.");
        var value = new string(buffer, 0, checked((int)length));
        return value.StartsWith("\\\\?\\", StringComparison.Ordinal) ? value[4..] : value;
    }

    private sealed class HeldDirectory
    {
        internal HeldDirectory(string expectedPath) => ExpectedPath = expectedPath;

        internal string ExpectedPath { get; }
        internal string FinalPath { get; set; } = string.Empty;
        internal FileIdentity Identity { get; set; }
        internal SafeFileHandle Handle { get; set; } = null!;
        internal int Ordinal { get; set; }
        internal bool ReleaseAttempted { get; set; }
        internal bool ReleaseEstablished { get; set; }
    }
    private readonly record struct FileIdentity(uint VolumeSerialNumber, ulong FileIndex);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        internal FileAttributes FileAttributes;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTag
    {
        internal FileAttributes Attributes;
        internal uint ReparseTag;
    }

    private const int SeFileObject = 1;
    private const int FileAttributeTagInfo = 9;

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint pathLength, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass,
        out FileAttributeTag information, uint bufferSize);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, int objectType, uint securityInformation,
        out nint owner, out nint group, out nint dacl, out nint sacl, out nint securityDescriptor);
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityDescriptorLength(nint securityDescriptor);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}

internal sealed class LocalEditRuntimeLeaseTestHooks
{
    internal Action<int>? AfterDirectoryAcquired { get; init; }
    internal Action? AfterExecutableAcquired { get; init; }
    internal Action<int>? AfterDirectoryReleased { get; init; }
    internal Action? AfterExecutableReleased { get; init; }
}

internal readonly record struct LocalEditRuntimeLeaseOwnershipObservation(
    int DirectoryReferences,
    int DirectoryReleaseAttempts,
    int DirectoryReleasesEstablished,
    bool ExecutableReferenced,
    bool ExecutableReleaseAttempted,
    bool ExecutableReleaseEstablished,
    bool ReleaseFailureRecorded);

internal readonly record struct LocalEditHeldDirectoryIdentity(
    string CanonicalDirectoryPath,
    uint VolumeSerialNumber,
    ulong FileIndex);
