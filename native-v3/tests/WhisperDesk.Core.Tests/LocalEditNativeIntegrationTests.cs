using System.Collections.Concurrent;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit.Abstractions;

namespace WhisperDesk.Core.Tests;

[SupportedOSPlatform("windows")]
public sealed class LocalEditNativeIntegrationTests
{
    private static readonly Guid Session = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid Attempt = Guid.Parse("10213243-5465-7687-98a9-bacbdcedfe0f");
    private static readonly TimeSpan TestBound = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan SyntheticBound = TimeSpan.FromSeconds(30);
    private const string Hash = "0102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f20";
    private readonly ITestOutputHelper _output;

    public LocalEditNativeIntegrationTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void ManagedBuildDescriptorIsImmutableValidatedAndInert()
    {
        Assert.Throws<ArgumentException>(() => new LocalEditDeveloperBuild("relative.exe", @"C:\runtime", 1, Hash, Hash));
        Assert.Throws<ArgumentException>(() => new LocalEditDeveloperBuild(@"C:\runtime\edit.exe", @"C:\runtime", 0, Hash, Hash));
        Assert.Throws<ArgumentException>(() => new LocalEditDeveloperBuild(@"C:\runtime\edit.exe", @"C:\runtime", 1, Hash.ToUpperInvariant(), Hash));
        Assert.Throws<ArgumentException>(() => new LocalEditDeveloperBuild(@"C:\runtime\edit.exe", @"C:\runtime", 1, Hash, "00"));

        var build = Build();
        Assert.Equal(@"C:\runtime\WhisperDesk.Edit.exe", build.ExecutablePath);
        Assert.Equal(@"C:\runtime", build.WorkingDirectory);
        Assert.Equal(17, build.ExecutableBytes);
        Assert.Equal(Hash, build.ExecutableSha256);
        Assert.Equal(Hash, build.BuildIdentitySha256);
    }

    public static IEnumerable<object[]> RuntimeNonMutationRights()
    {
        foreach (var value in new uint[] { 0x1, 0x8, 0x20, 0x80, 0x20000, 0x100000, 0x001200A9, 0x80000000, 0x20000000 })
            yield return [value];
    }

    [Theory]
    [MemberData(nameof(RuntimeNonMutationRights))]
    public void ManagedRuntimeAclAllowsReadExecuteSynchronizeAndMappedGenericRead(uint rights)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var current = identity.User!;
        var world = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var descriptor = RuntimeDescriptor(current, RuntimeAllow(world, rights));
        LocalEditExecutableLease.ValidateSecurityDescriptorForTest(descriptor, current, directory: false);
        LocalEditExecutableLease.ValidateSecurityDescriptorForTest(descriptor, current, directory: true);
    }

    public static IEnumerable<object[]> RuntimeMutationRights()
    {
        foreach (var value in new uint[] { 0x2, 0x4, 0x10, 0x100, 0x10000, 0x40000, 0x80000 })
        {
            yield return [value, false];
            yield return [value, true];
        }
        yield return [0x40u, true];
        yield return [0x40000000u, false];
        yield return [0x40000000u, true];
        yield return [0x10000000u, false];
        yield return [0x10000000u, true];
    }

    [Theory]
    [MemberData(nameof(RuntimeMutationRights))]
    public void ManagedRuntimeAclRejectsEveryMutationBitAndMappedGenericWrite(uint rights, bool directory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var current = identity.User!;
        var world = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        Assert.Throws<IOException>(() => LocalEditExecutableLease.ValidateSecurityDescriptorForTest(
            RuntimeDescriptor(current, RuntimeAllow(world, rights)), current, directory));
    }

    [Fact]
    public void ManagedRuntimeAclUsesEffectiveAcesAndRejectsUnknownSemantics()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var current = identity.User!;
        var world = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        LocalEditExecutableLease.ValidateSecurityDescriptorForTest(RuntimeDescriptor(current,
            RuntimeAllow(world, 0x2, AceFlags.InheritOnly)), current, directory: false);
        LocalEditExecutableLease.ValidateSecurityDescriptorForTest(RuntimeDescriptor(current,
            new CommonAce(AceFlags.None, AceQualifier.AccessDenied, 0x2, world, isCallback: false, opaque: null)),
            current, directory: false);
        LocalEditExecutableLease.ValidateSecurityDescriptorForTest(RuntimeDescriptor(current,
            RuntimeAllow(world, 0x40)), current, directory: false);
        Assert.Throws<IOException>(() => LocalEditExecutableLease.ValidateSecurityDescriptorForTest(RuntimeDescriptor(current,
            RuntimeAllow(world, 0x40)), current, directory: true));
        Assert.Throws<IOException>(() => LocalEditExecutableLease.ValidateSecurityDescriptorForTest(RuntimeDescriptor(current,
            RuntimeAllow(world, 0x2, AceFlags.Inherited)), current, directory: false));
        Assert.Throws<IOException>(() => LocalEditExecutableLease.ValidateSecurityDescriptorForTest(RuntimeDescriptor(current,
            new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, 0x1, world, isCallback: true, opaque: [1, 2, 3, 4])),
            current, directory: false));
        Assert.Throws<IOException>(() => LocalEditExecutableLease.ValidateSecurityDescriptorForTest(RuntimeDescriptor(current,
            new ObjectAce(AceFlags.None, AceQualifier.AccessAllowed, 0x1, world, ObjectAceFlags.None,
                Guid.Empty, Guid.Empty, isCallback: false, opaque: null)), current, directory: false));
    }

    [Fact]
    public void ManagedRuntimeAclRequiresProtectedNonNullDaclAndTrustedActualOwner()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var current = identity.User!;
        var world = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var acl = new RawAcl(GenericAcl.AclRevision, 0);
        var unprotected = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent, current, null, null, acl);
        var nullDacl = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent |
            ControlFlags.DiscretionaryAclProtected, current, null, null, null);
        var wrongOwner = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent |
            ControlFlags.DiscretionaryAclProtected, world, null, null, acl);
        Assert.Throws<IOException>(() => LocalEditExecutableLease.ValidateSecurityDescriptorForTest(unprotected, current, false));
        Assert.Throws<IOException>(() => LocalEditExecutableLease.ValidateSecurityDescriptorForTest(nullDacl, current, false));
        Assert.Throws<IOException>(() => LocalEditExecutableLease.ValidateSecurityDescriptorForTest(wrongOwner, current, false));
    }

    [Fact]
    public void ManagedRuntimeAclAcceptsOnlyTheThreeTrustedOwnersAndTheirMutationAces()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var current = identity.User!;
        var trusted = new[]
        {
            current,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        };
        foreach (var owner in trusted)
        {
            LocalEditExecutableLease.ValidateSecurityDescriptorForTest(RuntimeDescriptor(owner,
                RuntimeAllow(owner, LocalEditExecutableLease.DirectoryMutationMask)), current, directory: true);
            LocalEditExecutableLease.ValidateSecurityDescriptorForTest(RuntimeDescriptor(owner,
                RuntimeAllow(owner, LocalEditExecutableLease.FileMutationMask)), current, directory: false);
        }
    }

    [Fact]
    public async Task ManagedRuntimeMetadataOnlyHoldDoesNotPinRenameButQualifyingHoldDoes()
    {
        await using var fixture = PrivateRuntimeFixture.Create();
        var metadata = fixture.CreateDirectory("metadata");
        var metadataMoved = fixture.Path("metadata-moved");
        using (LocalEditExecutableLease.OpenDirectoryForTest(metadata, qualifying: false))
            Assert.True(TestNative.TryMove(metadata, metadataMoved, replace: false, out var metadataError), $"metadata move failed: {metadataError}");
        fixture.TrackDirectory(metadataMoved);

        var qualifying = fixture.CreateDirectory("qualifying");
        var qualifyingMoved = fixture.Path("qualifying-moved");
        using (LocalEditExecutableLease.OpenDirectoryForTest(qualifying, qualifying: true))
        {
            Assert.False(TestNative.TryMove(qualifying, qualifyingMoved, replace: false, out var heldError));
            Assert.Contains(heldError, new[] { 5, 32 });
        }
        Assert.True(TestNative.TryMove(qualifying, qualifyingMoved, replace: false, out var releasedError), $"released move failed: {releasedError}");
        fixture.TrackDirectory(qualifyingMoved);
    }

    [Fact]
    public async Task ManagedRuntimeHeldChainPinsAncestorsAndReleasesEveryLevel()
    {
        await using var fixture = PrivateRuntimeFixture.Create();
        var outer = fixture.CreateDirectory("outer");
        var leaf = fixture.CreateDirectory("runtime", outer);
        var executable = fixture.CreateFile(leaf, "WhisperDesk.Edit.exe", [1, 2, 3, 4, 5]);
        using (var lease = RuntimeLease(executable))
        {
            await VerifyRuntimeLeaseAsync(lease, TestBound);
            Assert.False(TestNative.TryMove(leaf, fixture.Path("runtime-moved", outer), replace: false, out var leafError));
            Assert.Contains(leafError, new[] { 5, 32 });
            Assert.False(TestNative.TryMove(outer, fixture.Path("outer-moved"), replace: false, out var outerError));
            Assert.Contains(outerError, new[] { 5, 32 });
        }

        var movedLeaf = fixture.Path("runtime-moved", outer);
        Assert.True(TestNative.TryMove(leaf, movedLeaf, replace: false, out var releasedLeafError), $"released leaf move failed: {releasedLeafError}");
        fixture.TrackDirectory(movedLeaf);
        fixture.TrackFile(Path.Combine(movedLeaf, "WhisperDesk.Edit.exe"));
        var movedOuter = fixture.Path("outer-moved");
        Assert.True(TestNative.TryMove(outer, movedOuter, replace: false, out var releasedOuterError), $"released outer move failed: {releasedOuterError}");
        fixture.TrackDirectory(movedOuter);
        fixture.TrackDirectory(Path.Combine(movedOuter, "runtime-moved"));
        fixture.TrackFile(Path.Combine(movedOuter, "runtime-moved", "WhisperDesk.Edit.exe"));
    }

    [Fact]
    public async Task ManagedRuntimeHeldExecutableDeniesMutationUntilLeaseRelease()
    {
        await using var fixture = PrivateRuntimeFixture.Create();
        var leaf = fixture.CreateDirectory("runtime");
        var executable = fixture.CreateFile(leaf, "WhisperDesk.Edit.exe", [9, 8, 7, 6]);
        var replacement = fixture.CreateFile(leaf, "replacement.exe", [4, 3, 2, 1]);
        using (var lease = RuntimeLease(executable))
        {
            await VerifyRuntimeLeaseAsync(lease, TestBound);
            Assert.False(TestNative.TryOpenWrite(executable, out var writeError));
            Assert.Contains(writeError, new[] { 5, 32 });
            Assert.False(TestNative.TryMove(replacement, executable, replace: true, out var replaceError));
            Assert.Contains(replaceError, new[] { 5, 32 });
            Assert.False(TestNative.TryDelete(executable, out var deleteError));
            Assert.Contains(deleteError, new[] { 5, 32 });
            Assert.True(File.Exists(executable));
        }
        Assert.True(TestNative.TryMove(replacement, executable, replace: true, out var releasedReplaceError), $"released replacement failed: {releasedReplaceError}");
        Assert.True(TestNative.TryOpenWrite(executable, out var releasedWriteError), $"released write failed: {releasedWriteError}");
        Assert.True(TestNative.TryDelete(executable, out var releasedDeleteError), $"released delete failed: {releasedDeleteError}");
        Assert.False(File.Exists(executable));
    }

    [Fact]
    public async Task ManagedRuntimeConflictingDeleteHandleFailsClosedThenVerifiesAfterRelease()
    {
        await using var fixture = PrivateRuntimeFixture.Create();
        var leaf = fixture.CreateDirectory("runtime");
        var executable = fixture.CreateFile(leaf, "WhisperDesk.Edit.exe", [1, 3, 5, 7]);
        using (TestNative.OpenDirectoryForDelete(leaf))
        using (var rejected = RuntimeLease(executable))
            await Assert.ThrowsAsync<IOException>(() => VerifyRuntimeLeaseAsync(rejected, TestBound));
        using var accepted = RuntimeLease(executable);
        await VerifyRuntimeLeaseAsync(accepted, TestBound);
    }

    [Fact]
    public async Task ManagedRuntimeIdentityDaclAndPathFailuresNeverVerify()
    {
        await using var fixture = PrivateRuntimeFixture.Create();
        var leaf = fixture.CreateDirectory("runtime");
        var bytes = new byte[] { 2, 4, 6, 8, 10 };
        var executable = fixture.CreateFile(leaf, "WhisperDesk.Edit.exe", bytes);
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        using (var wrongSize = new LocalEditExecutableLease(new LocalEditDeveloperBuild(executable, leaf,
                   bytes.Length + 1, digest, Hash)))
            await Assert.ThrowsAsync<IOException>(() => VerifyRuntimeLeaseAsync(wrongSize, TestBound));
        using (var wrongHash = new LocalEditExecutableLease(new LocalEditDeveloperBuild(executable, leaf,
                   bytes.Length, Hash, Hash)))
            await Assert.ThrowsAsync<IOException>(() => VerifyRuntimeLeaseAsync(wrongHash, TestBound));

        fixture.AllowWorldMutation(executable, directory: false);
        using (var wrongDacl = new LocalEditExecutableLease(new LocalEditDeveloperBuild(executable, leaf,
                   bytes.Length, digest, Hash)))
            await Assert.ThrowsAsync<IOException>(() => VerifyRuntimeLeaseAsync(wrongDacl, TestBound));

        var wrongLeaf = fixture.CreateDirectory("wrong-directory-dacl");
        var wrongLeafExecutable = fixture.CreateFile(wrongLeaf, "WhisperDesk.Edit.exe", bytes);
        fixture.AllowWorldMutation(wrongLeaf, directory: true);
        using (var wrongDirectoryDacl = new LocalEditExecutableLease(new LocalEditDeveloperBuild(wrongLeafExecutable,
                   wrongLeaf, bytes.Length, digest, Hash)))
            await Assert.ThrowsAsync<IOException>(() => VerifyRuntimeLeaseAsync(wrongDirectoryDacl, TestBound));

        Assert.Throws<ArgumentException>(() => new LocalEditDeveloperBuild(executable,
            fixture.CreateDirectory("other"), bytes.Length, digest, Hash));
    }

    [Fact]
    public async Task ManagedRuntimeCancellationAndInjectedPartialFailureReleaseAcquiredChain()
    {
        await using var fixture = PrivateRuntimeFixture.Create();
        var leaf = fixture.CreateDirectory("runtime");
        var executable = fixture.CreateFile(leaf, "WhisperDesk.Edit.exe", [1, 1, 2, 3, 5, 8]);
        var heldCount = RuntimeDirectoryHandleCount(leaf);
        using (var cancellation = new CancellationTokenSource())
        using (var cancelled = new LocalEditExecutableLease(BuildFor(executable), new LocalEditRuntimeLeaseTestHooks
        {
            AfterDirectoryAcquired = count => { if (count == heldCount) cancellation.Cancel(); cancellation.Token.ThrowIfCancellationRequested(); }
        }))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.VerifyAsync(cancellation.Token));
        var afterCancellation = fixture.Path("after-cancellation");
        Directory.Move(leaf, afterCancellation);
        fixture.TrackDirectory(afterCancellation);
        fixture.TrackFile(Path.Combine(afterCancellation, "WhisperDesk.Edit.exe"));

        var failureLeaf = fixture.CreateDirectory("failure-runtime");
        var failureExecutable = fixture.CreateFile(failureLeaf, "WhisperDesk.Edit.exe", [13, 21, 34]);
        var failureCount = RuntimeDirectoryHandleCount(failureLeaf);
        using (var failed = new LocalEditExecutableLease(BuildFor(failureExecutable), new LocalEditRuntimeLeaseTestHooks
        {
            AfterDirectoryAcquired = count => { if (count == failureCount) throw new IOException("injected"); }
        }))
            await Assert.ThrowsAsync<IOException>(() => failed.VerifyAsync(default));
        var afterFailure = fixture.Path("after-failure");
        Directory.Move(failureLeaf, afterFailure);
        fixture.TrackDirectory(afterFailure);
        fixture.TrackFile(Path.Combine(afterFailure, "WhisperDesk.Edit.exe"));

        var executableCancellationLeaf = fixture.CreateDirectory("executable-cancellation");
        var executableCancellationPath = fixture.CreateFile(executableCancellationLeaf, "WhisperDesk.Edit.exe", [55, 89]);
        using var executableCancellation = new CancellationTokenSource();
        using (var cancelledAfterFile = new LocalEditExecutableLease(BuildFor(executableCancellationPath),
                   new LocalEditRuntimeLeaseTestHooks
                   {
                       AfterExecutableAcquired = () =>
                       {
                           executableCancellation.Cancel();
                           executableCancellation.Token.ThrowIfCancellationRequested();
                       }
                   }))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                cancelledAfterFile.VerifyAsync(executableCancellation.Token));
        using var reopened = File.Open(executableCancellationPath, FileMode.Open, FileAccess.Write, FileShare.None);
    }

    [Fact]
    public async Task ManagedRuntimeVerificationFailureRetainsDirectoryWhenReleaseIsUncertain()
    {
        await using var fixture = PrivateRuntimeFixture.Create();
        var leaf = fixture.CreateDirectory("directory-release-uncertain");
        var executable = fixture.CreateFile(leaf, "WhisperDesk.Edit.exe", [1, 2, 3]);
        var heldCount = RuntimeDirectoryHandleCount(leaf);
        var releaseFailure = new IOException("injected-directory-release");
        var lease = new LocalEditExecutableLease(BuildFor(executable), new LocalEditRuntimeLeaseTestHooks
        {
            AfterDirectoryAcquired = count =>
            {
                if (count == heldCount) throw new IOException("injected-verification");
            },
            AfterDirectoryReleased = ordinal =>
            {
                if (ordinal == heldCount) throw releaseFailure;
            }
        });

        var failure = await Assert.ThrowsAsync<AggregateException>(() => lease.VerifyAsync(default));
        Assert.Contains(failure.InnerExceptions, error => error is IOException { Message: "injected-verification" });
        Assert.Contains(failure.InnerExceptions, error => ReferenceEquals(error, releaseFailure));
        var ownership = lease.ObserveOwnershipForTest();
        Assert.Equal(1, ownership.DirectoryReferences);
        Assert.Equal(heldCount, ownership.DirectoryReleaseAttempts);
        Assert.Equal(heldCount - 1, ownership.DirectoryReleasesEstablished);
        Assert.False(ownership.ExecutableReferenced);
        Assert.True(ownership.ReleaseFailureRecorded);
        Assert.Same(releaseFailure, Assert.Throws<IOException>(() => lease.Dispose()));
    }

    [Fact]
    public async Task ManagedRuntimeVerificationFailureRetainsExecutableWhenReleaseIsUncertain()
    {
        await using var fixture = PrivateRuntimeFixture.Create();
        var leaf = fixture.CreateDirectory("executable-release-uncertain");
        var executable = fixture.CreateFile(leaf, "WhisperDesk.Edit.exe", [3, 2, 1]);
        var releaseFailure = new IOException("injected-executable-release");
        var lease = new LocalEditExecutableLease(BuildFor(executable), new LocalEditRuntimeLeaseTestHooks
        {
            AfterExecutableAcquired = () => throw new IOException("injected-verification"),
            AfterExecutableReleased = () => throw releaseFailure
        });

        var failure = await Assert.ThrowsAsync<AggregateException>(() => lease.VerifyAsync(default));
        Assert.Contains(failure.InnerExceptions, error => error is IOException { Message: "injected-verification" });
        Assert.Contains(failure.InnerExceptions, error => ReferenceEquals(error, releaseFailure));
        var ownership = lease.ObserveOwnershipForTest();
        Assert.Equal(0, ownership.DirectoryReferences);
        Assert.True(ownership.ExecutableReferenced);
        Assert.True(ownership.ExecutableReleaseAttempted);
        Assert.False(ownership.ExecutableReleaseEstablished);
        Assert.True(ownership.ReleaseFailureRecorded);
        Assert.Same(releaseFailure, Assert.Throws<IOException>(() => lease.Dispose()));
    }

    [Fact]
    public async Task ManagedRuntimeReparseNegativeAndEmptyPositiveControlAreFinite()
    {
        await using var fixture = PrivateRuntimeFixture.Create();
        var target = fixture.CreateDirectory("junction-target");
        var nonempty = fixture.CreateDirectory("nonempty");
        var heldExecutable = fixture.CreateFile(nonempty, "WhisperDesk.Edit.exe", [1]);
        using (var heldChain = RuntimeLease(heldExecutable))
        {
            await VerifyRuntimeLeaseAsync(heldChain, TestBound);
            Assert.False(TestNative.TrySetJunction(nonempty, target, out var nonemptyError));
            Assert.Equal(145, nonemptyError);
            Assert.False((File.GetAttributes(nonempty) & FileAttributes.ReparsePoint) != 0);
        }

        var empty = fixture.CreateDirectory("empty-junction");
        Assert.True(TestNative.TrySetJunction(empty, target, out var setError), $"junction set failed: {setError}");
        fixture.TrackReparse(empty);
        Assert.True((File.GetAttributes(empty) & FileAttributes.ReparsePoint) != 0);
        var linkExecutable = Path.Combine(empty, "WhisperDesk.Edit.exe");
        using var rejected = new LocalEditExecutableLease(new LocalEditDeveloperBuild(linkExecutable, empty, 1, Hash, Hash));
        await Assert.ThrowsAsync<IOException>(() => VerifyRuntimeLeaseAsync(rejected, TestBound));
        TestNative.RemoveJunction(empty);
        fixture.MarkReparseRemoved(empty);
    }

    [Fact]
    public async Task ManagedRuntimeOwnDummyFixtureCompletesProductionVerificationWithoutLaunch()
    {
        await using var fixture = PrivateRuntimeFixture.Create();
        var leaf = fixture.CreateDirectory("runtime");
        var executable = fixture.CreateFile(leaf, "WhisperDesk.Edit.exe", Enumerable.Range(0, 257).Select(value => (byte)value).ToArray());
        using var lease = RuntimeLease(executable);
        await VerifyRuntimeLeaseAsync(lease, TestBound);
        Assert.True(File.Exists(executable));
    }

    [Fact]
    public async Task ManagedCanonicalRecordRejectsMissingTamperingSetupIdentityAndEnvironment()
    {
        var accepted = AcceptedRuntimeAuthority.LoadFromEnvironment();
        await using var fixture = PrivateRuntimeFixture.Create();

        var missing = fixture.CreateRecordVariant("missing-canonical.json", record =>
            record["privateRuntime"]!.AsObject().Remove("canonicalRuntimeRoot"));
        Assert.Throws<KeyNotFoundException>(() => AcceptedRuntimeAuthority.Load(missing, FileSha(missing), accepted.CanonicalRoot));

        var canonical = fixture.CreateRecordVariant("tampered-canonical.json", record =>
            record["privateRuntime"]!["canonicalRuntimeRoot"] = fixture.Root);
        Assert.Throws<IOException>(() => AcceptedRuntimeAuthority.Load(canonical, FileSha(canonical), accepted.CanonicalRoot));

        var identity = fixture.CreateRecordVariant("tampered-root-identity.json", record =>
            record["privateRuntime"]!["heldRootIdentity"]!["fileIndex"] = accepted.FileIndex + 1);
        Assert.Throws<IOException>(() => AcceptedRuntimeAuthority.Load(identity, FileSha(identity), accepted.CanonicalRoot));

        var setup = fixture.CreateRecordVariant("tampered-setup-sha.json", record =>
            record["privateRuntimeSetup"]!["record"]!["sha256"] = Hash);
        Assert.Throws<InvalidOperationException>(() => AcceptedRuntimeAuthority.Load(setup, FileSha(setup), accepted.CanonicalRoot));

        Assert.Throws<InvalidOperationException>(() => AcceptedRuntimeAuthority.Load(
            accepted.RecordPath, accepted.RecordSha256, fixture.Root));
    }

    [Fact]
    public async Task ManagedCanonicalRelationshipRejectsDifferentSameBasenameObjectAndPhysicalReparse()
    {
        var accepted = AcceptedRuntimeAuthority.LoadFromEnvironment();
        await using var fixture = PrivateRuntimeFixture.Create();
        var firstParent = fixture.CreateDirectory("first-parent");
        var secondParent = fixture.CreateDirectory("second-parent");
        var first = fixture.CreateDirectory("same", firstParent);
        var second = fixture.CreateDirectory("same", secondParent);
        using (var firstLease = TestNative.HoldCanonicalRoot(first))
            Assert.Throws<IOException>(() => AcceptedRuntimeAuthority.ValidateCanonicalRelationship(second,
                firstLease.CanonicalRoot, firstLease.VolumeSerialNumber, firstLease.FileIndex));

        var target = fixture.CreateDirectory("canonical-reparse-target");
        var reparse = fixture.CreateDirectory("canonical-reparse");
        Assert.True(TestNative.TrySetJunction(reparse, target, out var error), $"junction set failed: {error}");
        fixture.TrackReparse(reparse);
        Assert.Throws<IOException>(() => AcceptedRuntimeAuthority.ValidateCanonicalRelationship(reparse,
            accepted.CanonicalRoot, accepted.VolumeSerialNumber, accepted.FileIndex));
    }

    [Fact]
    public async Task ManagedQwenCompositionRejectsEveryReviewedControlBeforeFactoryUse()
    {
        await using var provider = LocalEditDeveloperRuntime.CreateQwen35AcceptanceProvider(Build(), TimeProvider.System);
        var controls = ReviewedControls();
        Assert.Equal(276, controls.Count);
        foreach (var control in controls)
        {
            var result = await provider.GenerateAsync(QwenRequest(control, "Correct the grammar."), CancellationToken.None);
            Assert.Equal(LocalEditStatus.UnsupportedControlContent, result.Status);
        }
    }

    [Fact]
    public async Task ManagedFactoryCreationIsInertAndRepeatedOpenReturnsRegisteredTask()
    {
        var lease = new ControlledLease();
        var pipeCreates = 0;
        var childCreates = 0;
        var bindings = new LocalEditWindowsBindings(
            _ => { lease.Created++; return lease; },
            () => { pipeCreates++; return new ControlledPipe(); },
            (_, _, _) => { childCreates++; return new ControlledChild(); });
        var owner = NewOwner(bindings);
        Assert.Equal(0, lease.Created);

        var first = owner.OpenAsync();
        var second = owner.OpenAsync();
        Assert.Same(first, second);
        await lease.VerifyEntered.Task.WaitAsync(TestBound);
        Assert.Equal(1, lease.Created);
        Assert.Equal(0, pipeCreates);
        Assert.Equal(0, childCreates);

        owner.RequestRetirement();
        await owner.RetirementConfirmed.WaitAsync(TestBound);
        Assert.Equal(1, lease.DisposeCount);
    }

    [Fact]
    public async Task ManagedOpenVerifiesBeforePipeAndStartAndUsesExactLaunchContract()
    {
        var lease = new ControlledLease();
        var pipe = new ControlledPipe();
        var child = new ControlledChild();
        var owner = NewOwner(Bindings(lease, pipe, child));
        var opening = owner.OpenAsync();
        await lease.VerifyEntered.Task.WaitAsync(TestBound);
        Assert.Equal(0, pipe.Created);
        lease.ReleaseVerification();
        await pipe.ConnectionEntered.Task.WaitAsync(TestBound);
        await child.StartEntered.Task.WaitAsync(TestBound);
        Assert.Equal(1, pipe.Created);
        Assert.Equal(@"C:\runtime\WhisperDesk.Edit.exe", child.Request!.ExecutablePath);
        Assert.Equal([pipe.Name, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Session.ToString("N"), Attempt.ToString("N"), "1"], child.Request.Arguments);
        Assert.Equal(@"C:\runtime", child.Directory);
        Assert.Equal(OwnedProcessOutputMode.DiscardBytes, child.Output);
        child.CompleteStart(123);
        pipe.CompleteConnection();
        var connection = await opening.WaitAsync(TestBound);
        Assert.Equal(123, pipe.AuthenticatedPid);
        Assert.Same(pipe.Duplex, connection.Duplex);
        await CompleteSuccessfulRetirement(owner, child, 9);
        Assert.Equal(9, (await owner.Exit.WaitAsync(TestBound)).ExitCode);
        Assert.Equal(1, pipe.DisposeCount);
        Assert.Equal(1, lease.DisposeCount);
    }

    [Fact]
    public void ManagedRetirementBeforeOpenClosesAdmissionAndSettlesWithoutResources()
    {
        var creates = 0;
        var bindings = new LocalEditWindowsBindings(
            _ => { creates++; throw new InvalidOperationException(); },
            () => { creates++; throw new InvalidOperationException(); },
            (_, _, _) => { creates++; throw new InvalidOperationException(); });
        var owner = new WindowsLocalEditPeerFactory(Build(), bindings)
            .CreateOwner(new LocalEditAttemptIdentity(Session, Attempt));
        owner.RequestRetirement();
        Assert.True(owner.RetirementConfirmed.IsCompletedSuccessfully);
        Assert.True(owner.OpenAsync().IsCanceled || owner.OpenAsync().IsFaulted);
        Assert.True(owner.Exit.IsCanceled || owner.Exit.IsFaulted);
        Assert.Equal(0, creates);
    }

    [Fact]
    public async Task ManagedRetirementDuringVerifyCancelsJoinsAndDisposesLeaseExactlyOnce()
    {
        var lease = new ControlledLease { IgnoreCancellation = true };
        var pipeCreates = 0;
        var owner = NewOwner(new LocalEditWindowsBindings(_ => lease,
            () => { pipeCreates++; return new ControlledPipe(); }, (_, _, _) => new ControlledChild()));
        _ = owner.OpenAsync();
        await lease.VerifyEntered.Task.WaitAsync(TestBound);
        owner.RequestRetirement();
        owner.RequestRetirement();
        await lease.CancellationObserved.Task.WaitAsync(TestBound);
        Assert.False(owner.RetirementConfirmed.IsCompleted);
        lease.ReleaseVerification();
        await owner.RetirementConfirmed.WaitAsync(TestBound);
        Assert.Equal(0, pipeCreates);
        Assert.Equal(1, lease.DisposeCount);
    }

    [Fact]
    public async Task ManagedRetirementDuringPausedCreatePipePublishesAndClosesLatePipeExactlyOnce()
    {
        var lease = ControlledLease.Completed();
        var pipe = new ControlledPipe();
        await using var callback = new BlockingCallback<ILocalEditPipePort>(pipe);
        var childCreates = 0;
        var owner = NewOwner(new LocalEditWindowsBindings(_ => lease, callback.Invoke,
            (_, _, _) => { childCreates++; return new ControlledChild(); }));
        _ = owner.OpenAsync();
        await callback.Entered.Task.WaitAsync(TestBound);
        owner.RequestRetirement();
        Assert.False(owner.RetirementConfirmed.IsCompleted);
        callback.Release();
        await owner.RetirementConfirmed.WaitAsync(TestBound);
        Assert.Equal(1, pipe.DisposeCount);
        Assert.Equal(0, pipe.WaitCount);
        Assert.Equal(0, childCreates);
        Assert.Equal(1, lease.DisposeCount);
    }

    [Fact]
    public async Task ManagedRetirementDuringPausedCreateChildPublishesAndStopsLateChildWithoutStarting()
    {
        var lease = ControlledLease.Completed();
        var pipe = new ControlledPipe();
        var child = new ControlledChild();
        await using var callback = new BlockingCallback<ILocalEditChildPort>(child);
        var owner = NewOwner(new LocalEditWindowsBindings(_ => lease, () => pipe,
            (request, directory, output) =>
            {
                child.Capture(request, directory, output);
                return callback.Invoke();
            }));
        _ = owner.OpenAsync();
        await callback.Entered.Task.WaitAsync(TestBound);
        owner.RequestRetirement();
        callback.Release();
        await child.StopObserved.Task.WaitAsync(TestBound);
        Assert.Equal(0, child.StartCount);
        child.CompleteRetirement();
        await owner.RetirementConfirmed.WaitAsync(TestBound);
        Assert.Equal(1, child.StopCount);
        Assert.Equal(1, pipe.DisposeCount);
        Assert.Equal(1, lease.DisposeCount);
    }

    [Fact]
    public async Task ManagedRetirementDuringPendingStartJoinsStartConnectionAndChildRetirement()
    {
        var lease = ControlledLease.Completed();
        var pipe = new ControlledPipe { IgnoreConnectionCancellation = true };
        var child = new ControlledChild { IgnoreStartCancellation = true };
        var owner = NewOwner(Bindings(lease, pipe, child));
        _ = owner.OpenAsync();
        await child.StartEntered.Task.WaitAsync(TestBound);
        owner.RequestRetirement();
        owner.RequestRetirement();
        await pipe.CancellationObserved.Task.WaitAsync(TestBound);
        await child.StartCancellationObserved.Task.WaitAsync(TestBound);
        Assert.False(owner.RetirementConfirmed.IsCompleted);
        child.CompleteStart(123);
        pipe.CompleteConnection();
        child.CompleteExit(17);
        Assert.False(owner.RetirementConfirmed.IsCompleted);
        child.CompleteRetirement();
        await owner.RetirementConfirmed.WaitAsync(TestBound);
        Assert.Equal(1, child.StopCount);
        Assert.Equal(1, pipe.DisposeCount);
        Assert.Equal(1, lease.DisposeCount);
    }

    [Fact]
    public async Task ManagedStartFailureStillTracksPendingConnectionAndNeverSynthesizesExitZero()
    {
        var lease = ControlledLease.Completed();
        var pipe = new ControlledPipe { IgnoreConnectionCancellation = true };
        var child = new ControlledChild();
        var owner = NewOwner(Bindings(lease, pipe, child));
        var opening = owner.OpenAsync();
        await child.StartEntered.Task.WaitAsync(TestBound);
        child.FailStart(OwnedProcessFault.ProcessCreateFailed);
        await AssertFaultedOrCanceled(opening);
        await AssertFaultedOrCanceled(owner.Exit);
        owner.RequestRetirement();
        Assert.False(owner.RetirementConfirmed.IsCompleted);
        pipe.CompleteConnection();
        child.CompleteRetirement(OwnedRetirementKind.NoChildCreated);
        await owner.RetirementConfirmed.WaitAsync(TestBound);
    }

    [Fact]
    public async Task ManagedAuthenticationUsesStartedPidOnlyAfterConnectionAndPublishesAfterAuthentication()
    {
        var lease = ControlledLease.Completed();
        var pipe = new ControlledPipe();
        var child = new ControlledChild();
        var owner = NewOwner(Bindings(lease, pipe, child));
        var opening = owner.OpenAsync();
        await child.StartEntered.Task.WaitAsync(TestBound);
        child.CompleteStart(321);
        Assert.Equal(0, pipe.AuthenticateCount);
        Assert.False(opening.IsCompleted);
        pipe.CompleteConnection();
        await pipe.AuthenticationObserved.Task.WaitAsync(TestBound);
        var connection = await opening.WaitAsync(TestBound);
        Assert.Equal(1, pipe.AuthenticateCount);
        Assert.Equal(321, pipe.AuthenticatedPid);
        Assert.Same(pipe.Duplex, connection.Duplex);
        await CompleteSuccessfulRetirement(owner, child);
    }

    [Fact]
    public async Task ManagedAuthenticationFailureClosesPipeStopsChildAndWithholdsPublication()
    {
        var lease = ControlledLease.Completed();
        var pipe = new ControlledPipe { AuthenticationFailure = new InvalidOperationException() };
        var child = new ControlledChild();
        var owner = NewOwner(Bindings(lease, pipe, child));
        var opening = owner.OpenAsync();
        await child.StartEntered.Task.WaitAsync(TestBound);
        child.CompleteStart(123);
        pipe.CompleteConnection();
        await AssertFaultedOrCanceled(opening);
        owner.RequestRetirement();
        child.CompleteExit(4);
        child.CompleteRetirement();
        await owner.RetirementConfirmed.WaitAsync(TestBound);
        Assert.Equal(1, pipe.DisposeCount);
        Assert.Equal(1, child.StopCount);
        Assert.Equal(1, lease.DisposeCount);
    }

    [Fact]
    public async Task ManagedParentExitIsIndependentFromRetirementAndMapsOnlyActualExit()
    {
        var lease = ControlledLease.Completed();
        var pipe = new ControlledPipe();
        var child = new ControlledChild();
        var owner = NewOwner(Bindings(lease, pipe, child));
        var opening = owner.OpenAsync();
        await child.StartEntered.Task.WaitAsync(TestBound);
        child.CompleteStart(123);
        pipe.CompleteConnection();
        await opening.WaitAsync(TestBound);
        child.CompleteExit(37);
        Assert.Equal(37, (await owner.Exit.WaitAsync(TestBound)).ExitCode);
        Assert.False(owner.RetirementConfirmed.IsCompleted);
        owner.RequestRetirement();
        child.CompleteRetirement();
        await owner.RetirementConfirmed.WaitAsync(TestBound);
        Assert.Equal(37, (await owner.Exit.WaitAsync(TestBound)).ExitCode);
    }

    [Fact]
    public async Task ManagedPipeCloseFailureLeavesRetirementUnconfirmedAndOwnershipRooted()
    {
        var lease = ControlledLease.Completed();
        var pipe = new ControlledPipe { DisposeFailure = new IOException() };
        var child = new ControlledChild();
        var owner = await OpenOwner(lease, pipe, child);
        owner.RequestRetirement();
        child.CompleteExit();
        child.CompleteRetirement();
        await child.Retirement.Task.WaitAsync(TestBound);
        await lease.Disposed.Task.WaitAsync(TestBound);
        Assert.False(owner.RetirementConfirmed.IsCompleted);
        Assert.Equal(1, pipe.DisposeCount);
        Assert.True(owner.HoldsPipeForTest(pipe));
    }

    [Fact]
    public async Task ManagedPipeReleaseInProgressRetainsOwnershipAndCannotConfirmRetirement()
    {
        var lease = ControlledLease.Completed();
        using var release = new ManualResetEventSlim();
        var pipe = new ControlledPipe { DisposeGate = release };
        var child = new ControlledChild();
        var owner = await OpenOwner(lease, pipe, child);
        Task? request = null;
        try
        {
            request = Task.Run(owner.RequestRetirement);
            await pipe.DisposeEntered.Task.WaitAsync(TestBound);
            Assert.True(owner.HoldsPipeForTest(pipe));
            Assert.True(owner.PipeReleaseInProgressForTest);
            Assert.False(owner.RetirementConfirmed.IsCompleted);
        }
        finally
        {
            release.Set();
            if (request is not null) await request.WaitAsync(TestBound);
        }
        child.CompleteExit();
        child.CompleteRetirement();
        await owner.RetirementConfirmed.WaitAsync(TestBound);
        Assert.False(owner.HoldsPipeForTest(pipe));
    }

    [Fact]
    public async Task ManagedLeaseReleaseFailureLeavesRetirementUnconfirmedAndOwnershipRooted()
    {
        var lease = ControlledLease.Completed();
        lease.DisposeFailure = new IOException();
        var pipe = new ControlledPipe();
        var child = new ControlledChild();
        var owner = await OpenOwner(lease, pipe, child);
        owner.RequestRetirement();
        child.CompleteExit();
        child.CompleteRetirement();
        await lease.Disposed.Task.WaitAsync(TestBound);
        Assert.False(owner.RetirementConfirmed.IsCompleted);
        Assert.Equal(1, lease.DisposeCount);
        Assert.True(owner.HoldsLeaseForTest(lease));
    }

    [Fact]
    public async Task ManagedVerificationAndReleaseFailureRemainRootedByAttemptOwner()
    {
        await using var fixture = PrivateRuntimeFixture.Create();
        var leaf = fixture.CreateDirectory("owner-release-uncertain");
        var executable = fixture.CreateFile(leaf, "WhisperDesk.Edit.exe", [8, 5, 3]);
        var lease = new LocalEditExecutableLease(BuildFor(executable), new LocalEditRuntimeLeaseTestHooks
        {
            AfterExecutableAcquired = () => throw new IOException("injected-verification"),
            AfterExecutableReleased = () => throw new IOException("injected-release")
        });
        var owner = NewOwner(new LocalEditWindowsBindings(_ => lease,
            () => new ControlledPipe(), (_, _, _) => new ControlledChild()));

        await Assert.ThrowsAsync<InvalidOperationException>(() => owner.OpenAsync());
        owner.RequestRetirement();
        Assert.True(owner.HoldsLeaseForTest(lease));
        Assert.False(owner.RetirementConfirmed.IsCompleted);
        var ownership = lease.ObserveOwnershipForTest();
        Assert.True(ownership.ExecutableReferenced);
        Assert.True(ownership.ExecutableReleaseAttempted);
        Assert.False(ownership.ExecutableReleaseEstablished);
        Assert.True(ownership.ReleaseFailureRecorded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedChildStopOrRetirementFailureLeavesRetirementUnconfirmed(bool retirementFailure)
    {
        var lease = ControlledLease.Completed();
        var pipe = new ControlledPipe();
        var child = new ControlledChild
        {
            StopFailure = retirementFailure ? null : new InvalidOperationException()
        };
        var owner = await OpenOwner(lease, pipe, child);
        owner.RequestRetirement();
        child.CompleteExit();
        if (retirementFailure) child.FailRetirement();
        else child.CompleteRetirement();
        await lease.Disposed.Task.WaitAsync(TestBound);
        Assert.False(owner.RetirementConfirmed.IsCompleted);
        Assert.Equal(1, child.StopCount);
    }

    [Fact]
    public async Task ManagedProviderCancellationQuarantinesUntilAdapterRetirementSettles()
    {
        var clock = new ManualTimeProvider();
        var lease = new ControlledLease { IgnoreCancellation = true };
        var bindings = new LocalEditWindowsBindings(_ => lease, () => new ControlledPipe(),
            (_, _, _) => new ControlledChild());
        var provider = new LocalEditProvider(new WindowsLocalEditPeerFactory(Build(), bindings),
            SyntheticProfile(), clock);
        try
        {
            using var cancellation = new CancellationTokenSource();
            var generation = provider.GenerateAsync(SyntheticRequest(), cancellation.Token);
            await lease.VerifyEntered.Task.WaitAsync(TestBound);
            cancellation.Cancel();
            await lease.CancellationObserved.Task.WaitAsync(TestBound);
            await WaitUntil(() => clock.PendingTimerCount >= 2);
            clock.Advance(LocalEditLimits.CleanupObservation);
            Assert.Equal(LocalEditStatus.CleanupUnconfirmed, (await generation.WaitAsync(TestBound)).Status);
            Assert.Equal(LocalEditStatus.CleanupUnconfirmed,
                (await provider.GenerateAsync(SyntheticRequest(Guid.NewGuid(), Guid.NewGuid()), default)).Status);
            lease.ReleaseVerification();
            await lease.Disposed.Task.WaitAsync(TestBound);
            using var alreadyCancelled = new CancellationTokenSource();
            alreadyCancelled.Cancel();
            await WaitUntil(async () =>
                (await provider.GenerateAsync(SyntheticRequest(Guid.NewGuid(), Guid.NewGuid()), alreadyCancelled.Token)).Status == LocalEditStatus.Cancelled);
        }
        finally
        {
            lease.ReleaseVerification();
            await provider.DisposeAsync().AsTask().WaitAsync(TestBound);
        }
    }

    [Fact]
    public async Task ManagedProviderDisposeWaitsForAdapterRetirementAndFinalIoSettlement()
    {
        var lease = ControlledLease.Completed();
        var stream = new ControlledDuplexStream(LocalEditWire.EncodeHello(Session, Attempt,
            Enumerable.Range(1, 20).Select(value => (byte)value).ToArray(),
            Enumerable.Range(21, 32).Select(value => (byte)value).ToArray()));
        var pipe = new ControlledPipe(stream);
        var child = new ControlledChild();
        var provider = new LocalEditProvider(new WindowsLocalEditPeerFactory(Build(), Bindings(lease, pipe, child)),
            SyntheticProfile(), new ManualTimeProvider());
        try
        {
            var generation = provider.GenerateAsync(SyntheticRequest(), default);
            await child.StartEntered.Task.WaitAsync(TestBound);
            child.CompleteStart(123);
            pipe.CompleteConnection();
            await stream.BlockedReadEntered.Task.WaitAsync(TestBound);
            var disposal = provider.DisposeAsync().AsTask();
            await child.StopObserved.Task.WaitAsync(TestBound);
            child.CompleteExit();
            child.CompleteRetirement();
            await lease.Disposed.Task.WaitAsync(TestBound);
            Assert.False(disposal.IsCompleted);
            stream.ReleaseBlockedRead();
            await disposal.WaitAsync(TestBound);
            Assert.Equal(LocalEditStatus.Disposed, (await generation.WaitAsync(TestBound)).Status);
        }
        finally
        {
            child.CompleteExit();
            child.CompleteRetirement();
            stream.ReleaseBlockedRead();
            await provider.DisposeAsync().AsTask().WaitAsync(TestBound);
        }
    }

    [Fact]
    public void ManagedWireCorpusHasIndependentRfcGuidOrderAndDigests()
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "local-edit-native.json")));
        var root = document.RootElement;
        Assert.Equal("00112233445566778899aabbccddeeff", root.GetProperty("identity").GetProperty("rfcSessionHex").GetString());
        foreach (var frame in root.GetProperty("frames").EnumerateArray())
        {
            var bytes = Convert.FromHexString(frame.GetProperty("fullHex").GetString()!);
            Assert.Equal("WDEV", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.Equal(frame.GetProperty("sha256").GetString(), Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
            Assert.Equal("00112233445566778899aabbccddeeff", Convert.ToHexString(bytes.AsSpan(12, 16)).ToLowerInvariant());
            Assert.Equal("102132435465768798a9bacbdcedfe0f", Convert.ToHexString(bytes.AsSpan(28, 16)).ToLowerInvariant());
        }
    }

    [Fact]
    public async Task SyntheticScenario0001PublishesOnlyAfterActualExitAndRetirement()
    {
        await using var observation = new SyntheticObservations();
        await using var provider = SyntheticProvider(observation);
        var result = await provider.GenerateAsync(SyntheticRequest(Guid.NewGuid(), ScenarioAttempt(0x0001)), CancellationToken.None);
        Assert.True(result.IsSuccess);
        Assert.True(result.Candidate?.Text == "ok");
        Assert.Equal(LocalEditDevice.Cpu, result.Evidence?.ReportedDevice);
        await AssertActualRetirement(observation, 0);
    }

    public static IEnumerable<object[]> SyntheticFailureCases()
    {
        yield return [0x0011, LocalEditStatus.InvalidRequest];
        yield return [0x0012, LocalEditStatus.InputTooLarge];
        yield return [0x0013, LocalEditStatus.UnsupportedControlContent];
        yield return [0x0014, LocalEditStatus.ModelUnavailable];
        yield return [0x0015, LocalEditStatus.ModelIdentityMismatch];
        yield return [0x0016, LocalEditStatus.UnsupportedModelOrTemplate];
        yield return [0x0017, LocalEditStatus.ContextLimit];
        yield return [0x0018, LocalEditStatus.OutputLimit];
        yield return [0x0019, LocalEditStatus.EmptyCandidate];
        yield return [0x001a, LocalEditStatus.GenerationFailed];
        yield return [0x001b, LocalEditStatus.RuntimeUnavailable];
    }

    [Theory]
    [MemberData(nameof(SyntheticFailureCases))]
    public async Task SyntheticScenarios0011Through001bMapEveryFiniteFailure(int suffix, LocalEditStatus expected)
    {
        await using var observation = new SyntheticObservations();
        await using var provider = SyntheticProvider(observation);
        var result = await provider.GenerateAsync(SyntheticRequest(Guid.NewGuid(), ScenarioAttempt(suffix)), default);
        Assert.Equal(expected, result.Status);
        Assert.Null(result.Candidate);
        await AssertActualRetirement(observation, 0);
    }

    public static IEnumerable<object[]> SyntheticProtocolCases()
    {
        foreach (var suffix in Enumerable.Range(0x0020, 6).Concat(Enumerable.Range(0x0030, 10)))
            yield return [suffix];
    }

    [Theory]
    [MemberData(nameof(SyntheticProtocolCases))]
    public async Task SyntheticMalformedIdentityAndTransportScenariosAreProtocolViolations(int suffix)
    {
        await using var observation = new SyntheticObservations();
        await using var provider = SyntheticProvider(observation);
        var result = await provider.GenerateAsync(SyntheticRequest(Guid.NewGuid(), ScenarioAttempt(suffix)), default);
        Assert.Equal(LocalEditStatus.ProtocolViolation, result.Status);
        Assert.Null(result.Candidate);
        await AssertActualRetirement(observation);
    }

    [Fact]
    public async Task SyntheticScenario0040ValidTransportWithNonzeroExitWithholdsPublication()
    {
        await using var observation = new SyntheticObservations();
        await using var provider = SyntheticProvider(observation);
        var result = await provider.GenerateAsync(SyntheticRequest(Guid.NewGuid(), ScenarioAttempt(0x0040)), default);
        Assert.Equal(LocalEditStatus.ChildFailed, result.Status);
        Assert.Null(result.Candidate);
        Assert.Equal(17, (await observation.ActualParentExit.Task.WaitAsync(SyntheticBound)).ExitCode);
        await AssertActualRetirement(observation, 17);
    }

    [Theory]
    [InlineData(0x0041)]
    [InlineData(0x0042)]
    public async Task SyntheticScenarios0041And0042CancelOnlyAtObservedRealHang(int suffix)
    {
        var session = Guid.NewGuid();
        var attempt = ScenarioAttempt(suffix);
        using var stages = new SyntheticStages(Environment.ProcessId, session, attempt);
        await using var observation = new SyntheticObservations();
        await using var provider = SyntheticProvider(observation);
        using var cancellation = new CancellationTokenSource();
        SyntheticOperation? retainedOperation = null;
        try
        {
            var generation = provider.GenerateAsync(SyntheticRequest(session, attempt), cancellation.Token);
            await stages.WaitAsync(attempt, "TerminalSent");
            await observation.ActualStartedPid.Task.WaitAsync(SyntheticBound);
            Assert.False(stages.IsSet(attempt, "Release"));
            if (suffix == 0x0041)
            {
                retainedOperation = await observation.WaitAsync("DelegatedReadPending", item =>
                    item.RequestedBytes == 1);
                Assert.True(retainedOperation.Incomplete);
                Assert.False(retainedOperation.Operation.IsCompleted);
            }
            else
            {
                retainedOperation = await observation.WaitAsync("DelegatedReadPending", item => item.RequestedBytes == 1);
                var eofRead = Assert.IsAssignableFrom<Task<int>>(retainedOperation.Operation);
                Assert.Equal(0, await eofRead.WaitAsync(SyntheticBound));
                Assert.False(observation.ActualParentExit.Task.IsCompleted);
            }
            Assert.False(stages.IsSet(attempt, "Release"));
            cancellation.Cancel();
            var result = await generation.WaitAsync(SyntheticBound);
            Assert.Equal(LocalEditStatus.Cancelled, result.Status);
            Assert.Null(result.Candidate);
            if (retainedOperation is not null) await JoinObservedOperation(retainedOperation.Operation);
            await AssertActualRetirement(observation);
        }
        finally { stages.Release(attempt); }
    }

    [Fact]
    public async Task SyntheticScenario0050CancelsDelegatedProductionConnection()
    {
        var session = Guid.NewGuid(); var attempt = ScenarioAttempt(0x0050);
        using var stages = new SyntheticStages(Environment.ProcessId, session, attempt);
        await using var observation = new SyntheticObservations();
        await using var provider = SyntheticProvider(observation);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var generation = provider.GenerateAsync(SyntheticRequest(session, attempt), cancellation.Token);
            await stages.WaitAsync(attempt, "Boot");
            await observation.ActualStartedPid.Task.WaitAsync(SyntheticBound);
            var pending = await observation.WaitAsync("DelegatedConnectionPending", _ => true);
            Assert.True(pending.Incomplete);
            Assert.False(pending.Operation.IsCompleted);
            Assert.False(stages.IsSet(attempt, "Release"));
            cancellation.Cancel();
            Assert.Equal(LocalEditStatus.Cancelled, (await generation.WaitAsync(SyntheticBound)).Status);
            await JoinObservedOperation(pending.Operation);
            await AssertActualRetirement(observation);
        }
        finally { stages.Release(attempt); }
    }

    [Fact]
    public async Task SyntheticScenario0051CancelsDelegatedProductionRead()
    {
        var session = Guid.NewGuid(); var attempt = ScenarioAttempt(0x0051);
        using var stages = new SyntheticStages(Environment.ProcessId, session, attempt);
        await using var observation = new SyntheticObservations();
        await using var provider = SyntheticProvider(observation);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var generation = provider.GenerateAsync(SyntheticRequest(session, attempt), cancellation.Token);
            await stages.WaitAsync(attempt, "BeginRead");
            var pending = await observation.WaitAsync("DelegatedReadPending", item =>
                item.RequestedBytes == LocalEditWire.HeaderBytes && item.Incomplete && !item.Operation.IsCompleted);
            Assert.True(pending.Incomplete);
            Assert.False(pending.Operation.IsCompleted);
            Assert.False(stages.IsSet(attempt, "Release"));
            cancellation.Cancel();
            Assert.Equal(LocalEditStatus.Cancelled, (await generation.WaitAsync(SyntheticBound)).Status);
            await JoinObservedOperation(pending.Operation);
            await AssertActualRetirement(observation);
        }
        finally { stages.Release(attempt); }
    }

    [Fact]
    public async Task SyntheticScenario0052RequiresActualDelegatedBeginWriteToRemainPending()
    {
        var session = Guid.NewGuid(); var attempt = ScenarioAttempt(0x0052);
        using var stages = new SyntheticStages(Environment.ProcessId, session, attempt);
        await using var observation = new SyntheticObservations();
        await using var provider = SyntheticProvider(observation);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var request = SyntheticRequest(session, attempt, new string('s', 16384), new string('i', 4096));
            var generation = provider.GenerateAsync(request, cancellation.Token);
            await stages.WaitAsync(attempt, "Connected");
            var pending = await observation.WaitAsync("DelegatedWritePending", item => item.RequestedBytes > 8192);
            Assert.True(pending.Incomplete, "NOT_ESTABLISHED: the delegated production Begin write completed before cancellation.");
            Assert.False(pending.Operation.IsCompleted, "NOT_ESTABLISHED: the retained delegated Begin write is no longer pending.");
            Assert.False(stages.IsSet(attempt, "Release"));
            cancellation.Cancel();
            Assert.Equal(LocalEditStatus.Cancelled, (await generation.WaitAsync(SyntheticBound)).Status);
            await JoinObservedOperation(pending.Operation);
            await AssertActualRetirement(observation);
        }
        finally { stages.Release(attempt); }
    }

    [Fact]
    public async Task SyntheticScenario0060RejectsAllowlistedWrongClientAndRetiresItsJobTree()
    {
        var session = Guid.NewGuid(); var attempt = ScenarioAttempt(0x0060); var childAttempt = ScenarioAttempt(0x0062);
        using var stages = new SyntheticStages(Environment.ProcessId, session, attempt, childAttempt);
        await using var observation = new SyntheticObservations();
        await using var provider = SyntheticProvider(observation);
        try
        {
            var generation = provider.GenerateAsync(SyntheticRequest(session, attempt), default);
            await stages.WaitAsync(childAttempt, "Boot");
            Assert.False(stages.IsSet(attempt, "Release"));
            Assert.False(stages.IsSet(childAttempt, "Release"));
            var startedPid = await observation.ActualStartedPid.Task.WaitAsync(SyntheticBound);
            var result = await generation.WaitAsync(SyntheticBound);
            Assert.Equal(LocalEditStatus.RuntimeUnavailable, result.Status);
            Assert.Null(result.Candidate);
            var authentication = await observation.Authentication.Task.WaitAsync(SyntheticBound);
            Assert.True(authentication.SnapshotSucceeded);
            Assert.True(authentication.ActualClientPid > 0);
            Assert.Equal(startedPid, authentication.ExpectedRootPid);
            Assert.NotEqual(checked((uint)authentication.ExpectedRootPid), authentication.ActualClientPid);
            Assert.True(authentication.DelegatedRejected);
            await AssertActualRetirement(observation);
        }
        finally { stages.Release(attempt); stages.Release(childAttempt); }
    }

    [Fact]
    public async Task SyntheticScenario0061RejectsWrongClaimedServerPidThroughRealOwnedPipeAndOwner()
    {
        if (!OperatingSystem.IsWindows()) return;
        var descriptor = AcceptedDescriptor("WhisperDesk.Edit.SyntheticHelper.exe");
        using var lease = LocalEditWindowsBindings.Production.CreateRuntimeLease(descriptor);
        await VerifyRuntimeLeaseAsync(lease, SyntheticBound);
        var session = Guid.NewGuid(); var attempt = ScenarioAttempt(0x0061);
        using var pipe = OwnedChildPrivatePipe.Create("whisperdesk-edit-");
        var request = new ProcessRequest(descriptor.ExecutablePath,
        [
            pipe.Name,
            checked(Environment.ProcessId + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            session.ToString("N"), attempt.ToString("N"), "1"
        ]);
        await using var owner = WindowsOwnedProcess.Create(request, descriptor.WorkingDirectory,
            OwnedProcessOutputMode.DiscardBytes);
        using var connectionCancellation = new CancellationTokenSource();
        var connection = pipe.Stream.WaitForConnectionAsync(connectionCancellation.Token);
        OwnedProcessStartResult? started = null;
        OwnedParentExit? exit = null;
        OwnedProcessRetirement? retirement = null;
        try
        {
            started = await owner.StartAsync().WaitAsync(SyntheticBound);
            await connection.WaitAsync(SyntheticBound);
            exit = await owner.ParentExit.WaitAsync(SyntheticBound);
        }
        finally
        {
            connectionCancellation.Cancel();
            owner.RequestStop();
            await JoinObservedOperation(connection);
            retirement = await owner.RetirementConfirmed.WaitAsync(SyntheticBound);
        }
        Assert.NotNull(started);
        Assert.NotNull(exit);
        Assert.NotNull(retirement);
        Assert.Equal(OwnedProcessStartStatus.Started, started.Status);
        Assert.True(started.ProcessId > 0);
        Assert.Equal(3, exit.ExitCode);
        Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited, retirement.Kind);
    }

    [Fact]
    public async Task SyntheticScenario0070DrainsFixedOutputPressureAndCancelsRealTree()
    {
        var session = Guid.NewGuid(); var attempt = ScenarioAttempt(0x0070);
        using var stages = new SyntheticStages(Environment.ProcessId, session, attempt);
        await using var observation = new SyntheticObservations();
        await using var provider = SyntheticProvider(observation);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var generation = provider.GenerateAsync(SyntheticRequest(session, attempt), cancellation.Token);
            await stages.WaitAsync(attempt, "WritersHeld");
            Assert.False(stages.IsSet(attempt, "Release"));
            cancellation.Cancel();
            Assert.Equal(LocalEditStatus.Cancelled, (await generation.WaitAsync(SyntheticBound)).Status);
            await AssertActualRetirement(observation);
        }
        finally { stages.Release(attempt); }
    }

    [Fact]
    public async Task SyntheticScenario0071PublishesOnlyAfterHeldWriterDescendantRetires()
    {
        var session = Guid.NewGuid(); var attempt = ScenarioAttempt(0x0071); var childAttempt = ScenarioAttempt(0x0072);
        using var stages = new SyntheticStages(Environment.ProcessId, session, attempt, childAttempt);
        await using var observation = new SyntheticObservations();
        await using var provider = SyntheticProvider(observation);
        try
        {
            var generation = provider.GenerateAsync(SyntheticRequest(session, attempt), default);
            await stages.WaitAsync(childAttempt, "WritersHeld");
            Assert.False(stages.IsSet(attempt, "Release"));
            Assert.False(stages.IsSet(childAttempt, "Release"));
            var result = await generation.WaitAsync(SyntheticBound);
            Assert.True(result.IsSuccess);
            Assert.Equal("ok", result.Candidate?.Text);
            await AssertActualRetirement(observation, 0);
        }
        finally { stages.Release(attempt); stages.Release(childAttempt); }
    }

    [Fact]
    public async Task RealModelFixedFixtureUsesActualProviderOnceAndMatchesWithoutDiagnosticText()
    {
        var descriptor = AcceptedDescriptor("WhisperDesk.Edit.exe");
        await using var provider = LocalEditDeveloperRuntime.CreateQwen35AcceptanceProvider(descriptor, TimeProvider.System);
        var modelPath = Environment.GetEnvironmentVariable("WD_EDIT_REAL_MODEL_PATH");
        Assert.False(string.IsNullOrWhiteSpace(modelPath));
        Assert.True(Path.IsPathFullyQualified(modelPath!));
        var request = new LocalEditRequest(Session, Attempt, "The meeting are at noon.", "Correct the grammar.",
            new LocalEditModelSpec(modelPath!, 1_270_808_448,
                "516a5ce4d26131c7e8278b57fa3ee877ca85c98a8a2bbe8ff0fd52aa8cc4322b",
                LocalEditTemplateProfileId.Qwen35_2B_NoThinking));
        var result = await provider.GenerateAsync(request, CancellationToken.None);
        const string fixedGolden = "The meeting is at noon.";
        var candidateBytes = result.Candidate is null ? null : Encoding.UTF8.GetBytes(result.Candidate.Text);
        var evidence = result.Evidence;
        var retained = new
        {
            schema = "whisperdesk-task12d-real-model-evidence-v1",
            providerInvocationCount = 1,
            status = result.Status.ToString(),
            statusCode = (ushort)result.Status,
            isSuccess = result.IsSuccess,
            candidate = new
            {
                present = result.Candidate is not null,
                matchesFixedGolden = string.Equals(result.Candidate?.Text, fixedGolden, StringComparison.Ordinal),
                utf8Bytes = candidateBytes?.Length,
                sha256 = candidateBytes is null ? null :
                    Convert.ToHexString(SHA256.HashData(candidateBytes)).ToLowerInvariant()
            },
            evidence = new
            {
                present = evidence is not null,
                actualModelBytes = evidence?.ActualModelBytes,
                actualModelSha256 = evidence?.ActualModelSha256,
                actualTemplateSha256 = evidence?.ActualTemplateSha256,
                templateProfile = evidence?.TemplateProfileId.ToString(),
                templateProfileCode = evidence is null ? null : (ushort?)evidence.TemplateProfileId,
                promptTokenCount = evidence?.PromptTokenCount,
                generatedTokenCount = evidence?.GeneratedTokenCount,
                finishReason = evidence?.FinishReason.ToString(),
                finishReasonCode = evidence is null ? null : (byte?)evidence.FinishReason,
                requestedDevice = evidence?.RequestedDevice.ToString(),
                requestedDeviceCode = evidence is null ? null : (byte?)evidence.RequestedDevice,
                reportedDevice = evidence?.ReportedDevice.ToString(),
                reportedDeviceCode = evidence is null ? null : (byte?)evidence.ReportedDevice
            },
            retirement = new
            {
                separatelyObserved = false,
                basis = "successful-result-invariant",
                successfulResultIndicatesCleanupConfirmed = result.IsSuccess ? true : (bool?)null
            }
        };
        _output.WriteLine("TASK12D_REAL_MODEL_EVIDENCE " + JsonSerializer.Serialize(retained));

        Assert.Equal(1_270_808_448, request.Model.ExpectedBytes);
        Assert.Equal("516a5ce4d26131c7e8278b57fa3ee877ca85c98a8a2bbe8ff0fd52aa8cc4322b", request.Model.ExpectedSha256);
        Assert.Equal(LocalEditTemplateProfileId.Qwen35_2B_NoThinking, request.Model.TemplateProfileId);
        Assert.True(result.IsSuccess);
        Assert.True(result.Candidate?.Text == fixedGolden);
        Assert.Equal(LocalEditDevice.Cpu, result.Evidence?.ReportedDevice);
    }

    private static LocalEditDeveloperBuild Build() => new(@"C:\runtime\WhisperDesk.Edit.exe", @"C:\runtime", 17, Hash, Hash);

    private static WindowsLocalEditAttemptOwner NewOwner(LocalEditWindowsBindings bindings) =>
        new(Build(), bindings, new LocalEditAttemptIdentity(Session, Attempt));

    private static LocalEditWindowsBindings Bindings(ControlledLease lease, ControlledPipe pipe, ControlledChild child) =>
        new(_ => { lease.Created++; return lease; },
            () => { pipe.Created++; return pipe; },
            (request, directory, output) => { child.Capture(request, directory, output); return child; });

    private static async Task<WindowsLocalEditAttemptOwner> OpenOwner(
        ControlledLease lease, ControlledPipe pipe, ControlledChild child)
    {
        var owner = NewOwner(Bindings(lease, pipe, child));
        var opening = owner.OpenAsync();
        await child.StartEntered.Task.WaitAsync(TestBound);
        child.CompleteStart(123);
        pipe.CompleteConnection();
        await opening.WaitAsync(TestBound);
        return owner;
    }

    private static async Task CompleteSuccessfulRetirement(
        ILocalEditAttemptOwner owner, ControlledChild child, int exitCode = 0)
    {
        owner.RequestRetirement();
        child.CompleteExit(exitCode);
        child.CompleteRetirement();
        await owner.RetirementConfirmed.WaitAsync(TestBound);
    }

    private static async Task AssertFaultedOrCanceled(Task task)
    {
        try { await task.WaitAsync(TestBound); }
        catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException) { return; }
        Assert.Fail("The operation unexpectedly completed successfully.");
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TestBound);
        while (!condition()) await Task.Delay(1, timeout.Token);
    }

    private static async Task WaitUntil(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TestBound);
        while (!await condition()) await Task.Delay(1, timeout.Token);
    }

    private static LocalEditProfile SyntheticProfile()
    {
        var engine = Enumerable.Range(1, 20).Select(value => (byte)value).ToArray();
        var build = Enumerable.Range(21, 32).Select(value => (byte)value).ToArray();
        var model = Enumerable.Range(53, 32).Select(value => (byte)value).ToArray();
        var template = Enumerable.Range(85, 32).Select(value => (byte)value).ToArray();
        return new LocalEditProfile(engine, build, 7, model, template,
            LocalEditTemplateProfileId.SyntheticFixture, ["<synthetic-control>"], syntheticFixture: true);
    }

    private static Guid ScenarioAttempt(int suffix)
    {
        if (suffix is < 0 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(suffix));
        return Guid.Parse($"10213243-5465-7687-98a9-bacbdced{suffix:x4}");
    }

    private static LocalEditRequest SyntheticRequest(Guid? session = null, Guid? attempt = null,
        string source = "x", string instruction = "y")
    {
        var model = Enumerable.Range(53, 32).Select(value => (byte)value).ToArray();
        return new LocalEditRequest(session ?? Session, attempt ?? Attempt, source, instruction,
            new LocalEditModelSpec(@"C:\models\fixture.gguf", 7,
                Convert.ToHexString(model).ToLowerInvariant(), LocalEditTemplateProfileId.SyntheticFixture));
    }

    private static LocalEditProvider SyntheticProvider(SyntheticObservations observations)
    {
        var production = LocalEditWindowsBindings.Production;
        var bindings = new LocalEditWindowsBindings(
            production.CreateRuntimeLease,
            () => CreateObservedPipe(production, observations),
            (request, directory, output) =>
                new ObservedChild(production.CreateChild(request, directory, output), observations));
        return new LocalEditProvider(
            new WindowsLocalEditPeerFactory(AcceptedDescriptor("WhisperDesk.Edit.SyntheticHelper.exe"), bindings),
            SyntheticProfile(), TimeProvider.System);
    }

    private static ILocalEditPipePort CreateObservedPipe(
        LocalEditWindowsBindings production, SyntheticObservations observations)
    {
        var inner = production.CreatePipe();
        try { return new ObservedPipe(inner, observations); }
        catch { inner.Dispose(); throw; }
    }

    private static async Task AssertActualRetirement(SyntheticObservations observations, int? expectedExitCode = null)
    {
        Assert.True(await observations.ActualStartedPid.Task.WaitAsync(SyntheticBound) > 0);
        var exit = await observations.ActualParentExit.Task.WaitAsync(SyntheticBound);
        if (expectedExitCode is not null) Assert.Equal(expectedExitCode.Value, exit.ExitCode);
        var retirement = await observations.ActualRetirement.Task.WaitAsync(SyntheticBound);
        Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited, retirement.Kind);
        await observations.JoinLifecycleAsync().WaitAsync(SyntheticBound);
    }

    private static async Task JoinObservedOperation(Task operation)
    {
        try { await operation.WaitAsync(SyntheticBound); }
        catch (Exception) when (operation.IsCompleted) { }
        Assert.True(operation.IsCompleted);
    }

    private static LocalEditDeveloperBuild AcceptedDescriptor(string binaryName)
    {
        return AcceptedRuntimeAuthority.LoadFromEnvironment().Descriptor(binaryName);
    }

    private static string FileSha(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private sealed class AcceptedRuntimeAuthority
    {
        private AcceptedRuntimeAuthority(string recordPath, string recordSha256, byte[] recordBytes,
            string logicalRoot, string canonicalRoot, uint volumeSerialNumber, ulong fileIndex)
        {
            RecordPath = recordPath;
            RecordSha256 = recordSha256;
            RecordBytes = recordBytes;
            LogicalRoot = logicalRoot;
            CanonicalRoot = canonicalRoot;
            VolumeSerialNumber = volumeSerialNumber;
            FileIndex = fileIndex;
        }

        internal string RecordPath { get; }
        internal string RecordSha256 { get; }
        internal byte[] RecordBytes { get; }
        internal string LogicalRoot { get; }
        internal string CanonicalRoot { get; }
        internal uint VolumeSerialNumber { get; }
        internal ulong FileIndex { get; }

        internal static AcceptedRuntimeAuthority LoadFromEnvironment(bool requirePrivateRoot = false)
        {
            var recordPath = Environment.GetEnvironmentVariable("WD_EDIT_ACCEPTED_RECORD") ??
                throw new InvalidOperationException("The accepted build record is required.");
            var recordSha = Environment.GetEnvironmentVariable("WD_EDIT_ACCEPTED_RECORD_SHA256") ??
                throw new InvalidOperationException("The accepted build record identity is required.");
            var fixtureRoot = Environment.GetEnvironmentVariable("WD_EDIT_PRIVATE_RUNTIME_ROOT");
            if (requirePrivateRoot && string.IsNullOrWhiteSpace(fixtureRoot))
                throw new InvalidOperationException("The canonical private runtime root is required.");
            return Load(recordPath, recordSha, fixtureRoot);
        }

        internal static AcceptedRuntimeAuthority Load(string recordPath, string recordSha256, string? environmentRoot)
        {
            recordPath = Path.GetFullPath(recordPath);
            var recordBytes = File.ReadAllBytes(recordPath);
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(recordBytes)).ToLowerInvariant(), recordSha256,
                    StringComparison.Ordinal))
                throw new InvalidOperationException("The accepted build record identity differs.");
            using var document = JsonDocument.Parse(recordBytes);
            var root = document.RootElement;
            if (root.GetProperty("schema").GetString() != "whisperdesk-local-edit-accepted-build-v4" ||
                root.GetProperty("phase").GetString() != "Compile" || root.GetProperty("testsExecuted").GetBoolean() ||
                root.GetProperty("helpersExecuted").GetBoolean() || root.GetProperty("modelOpened").GetBoolean())
                throw new InvalidOperationException("The accepted build record schema differs.");

            var setupIdentity = root.GetProperty("privateRuntimeSetup").GetProperty("record");
            var setupEvidence = root.GetProperty("privateRuntimeSetup");
            if (setupEvidence.GetProperty("schema").GetString() !=
                    "whisperdesk-task12d-private-runtime-setup-evidence-v1" ||
                setupIdentity.GetProperty("name").GetString() != "task-12d-private-runtime-setup-result.json")
                throw new InvalidOperationException("The private runtime setup evidence differs.");
            var setupPath = Path.GetFullPath(setupIdentity.GetProperty("path").GetString()!);
            var setupBytes = File.ReadAllBytes(setupPath);
            var setupSha = Convert.ToHexString(SHA256.HashData(setupBytes)).ToLowerInvariant();
            if (setupIdentity.GetProperty("bytes").GetInt64() != setupBytes.LongLength ||
                !string.Equals(setupIdentity.GetProperty("sha256").GetString(), setupSha, StringComparison.Ordinal))
                throw new InvalidOperationException("The private runtime setup identity differs.");
            using var setupDocument = JsonDocument.Parse(setupBytes);
            var setup = setupDocument.RootElement;
            if (setup.GetProperty("schema").GetString() != "whisperdesk-task12d-private-runtime-setup-v1" ||
                setup.GetProperty("result").GetString() != "PASS" || !setup.GetProperty("created").GetBoolean() ||
                !setup.GetProperty("localAppDataValidated").GetBoolean() ||
                !setup.GetProperty("parentReparseFree").GetBoolean() || !setup.GetProperty("directChild").GetBoolean() ||
                !setup.GetProperty("ownerMatches").GetBoolean() || !setup.GetProperty("daclProtected").GetBoolean() ||
                !setup.GetProperty("accessRulesCanonical").GetBoolean() || !setup.GetProperty("exactAllowedRules").GetBoolean() ||
                setup.GetProperty("explicitRuleCount").GetInt32() != 3 ||
                setup.GetProperty("inheritedRuleCount").GetInt32() != 0 ||
                setup.GetProperty("allowedPrincipalCount").GetInt32() != 3 ||
                setup.GetProperty("attributes").GetInt32() != 16 || setup.GetProperty("reparsePoint").GetBoolean() ||
                !setup.GetProperty("empty").GetBoolean())
                throw new InvalidOperationException("The private runtime setup record differs.");
            var logicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(setup.GetProperty("createdPath").GetString()!));
            var localAppData = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
            if (!string.Equals(Path.GetDirectoryName(logicalRoot), localAppData, StringComparison.OrdinalIgnoreCase) ||
                !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(logicalRoot),
                    "^WhisperDesk-NativeOverhaul-DevRuntime-[0-9a-f]{32}$",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant) ||
                !string.Equals(setupEvidence.GetProperty("approvedRoot").GetString(), logicalRoot,
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(setupEvidence.GetProperty("setupScriptSha256").GetString(),
                    setup.GetProperty("scriptSha256").GetString(), StringComparison.Ordinal))
                throw new InvalidOperationException("The logical private runtime approval differs.");
            var runtime = root.GetProperty("privateRuntime");
            if (!string.Equals(runtime.GetProperty("logicalSetupRoot").GetString(), logicalRoot,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The logical private runtime root differs.");
            var canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                runtime.GetProperty("canonicalRuntimeRoot").GetString()!));
            var expectedIdentity = runtime.GetProperty("heldRootIdentity");
            var volume = expectedIdentity.GetProperty("volumeSerialNumber").GetUInt32();
            var fileIndex = expectedIdentity.GetProperty("fileIndex").GetUInt64();
            ValidateCanonicalRelationship(logicalRoot, canonicalRoot, volume, fileIndex);
            if (!string.IsNullOrWhiteSpace(environmentRoot) &&
                !string.Equals(Path.GetFullPath(environmentRoot), canonicalRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The canonical private runtime environment differs.");
            ValidateLayout(runtime, canonicalRoot);
            return new AcceptedRuntimeAuthority(recordPath, recordSha256, recordBytes, logicalRoot, canonicalRoot,
                volume, fileIndex);
        }

        internal static void ValidateCanonicalRelationship(string logicalRoot, string expectedCanonicalRoot,
            uint expectedVolumeSerialNumber, ulong expectedFileIndex)
        {
            using var lease = TestNative.HoldCanonicalRoot(logicalRoot);
            if (!string.Equals(lease.CanonicalRoot, Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedCanonicalRoot)),
                    StringComparison.OrdinalIgnoreCase) || lease.VolumeSerialNumber != expectedVolumeSerialNumber ||
                lease.FileIndex != expectedFileIndex || expectedVolumeSerialNumber == 0 || expectedFileIndex == 0)
                throw new IOException("The canonical private runtime relationship differs.");
            lease.Revalidate();
        }

        internal LocalEditDeveloperBuild Descriptor(string binaryName)
        {
            using var document = JsonDocument.Parse(RecordBytes);
            var root = document.RootElement;
            var identity = root.GetProperty("buildIdentitySha256").GetString()!;
            foreach (var binary in root.GetProperty("binaries").EnumerateArray())
            {
                if (!string.Equals(binary.GetProperty("name").GetString(), binaryName, StringComparison.Ordinal)) continue;
                var path = Path.GetFullPath(binary.GetProperty("path").GetString()!);
                var runtime = root.GetProperty("privateRuntime");
                var expectedPath = binaryName switch
                {
                    "WhisperDesk.Edit.exe" => runtime.GetProperty("productionExecutable").GetString(),
                    "WhisperDesk.Edit.SyntheticHelper.exe" => runtime.GetProperty("syntheticExecutable").GetString(),
                    _ => null
                };
                if (!path.StartsWith(CanonicalRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    path.Length >= 260 || expectedPath is null ||
                    !string.Equals(path, Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The accepted binary path differs.");
                return new LocalEditDeveloperBuild(path, Path.GetDirectoryName(path)!, binary.GetProperty("bytes").GetInt64(),
                    binary.GetProperty("sha256").GetString()!, identity);
            }
            throw new InvalidOperationException("The accepted binary is unavailable.");
        }

        private static void ValidateLayout(JsonElement runtime, string canonicalRoot)
        {
            var build = Path.GetFullPath(runtime.GetProperty("buildDirectory").GetString()!);
            if (!string.Equals(Path.GetDirectoryName(build), canonicalRoot, StringComparison.OrdinalIgnoreCase) ||
                !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(build), "^build-[0-9a-f]{32}$"))
                throw new InvalidOperationException("The accepted runtime build directory differs.");
            var production = Path.GetFullPath(runtime.GetProperty("productionDirectory").GetString()!);
            var synthetic = Path.GetFullPath(runtime.GetProperty("syntheticDirectory").GetString()!);
            var productionExecutable = Path.GetFullPath(runtime.GetProperty("productionExecutable").GetString()!);
            var syntheticExecutable = Path.GetFullPath(runtime.GetProperty("syntheticExecutable").GetString()!);
            if (!string.Equals(production, Path.Combine(build, "production"), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(synthetic, Path.Combine(build, "synthetic"), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(productionExecutable, Path.Combine(production, "WhisperDesk.Edit.exe"), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(syntheticExecutable, Path.Combine(synthetic, "WhisperDesk.Edit.SyntheticHelper.exe"), StringComparison.OrdinalIgnoreCase) ||
                new[] { production, synthetic, productionExecutable, syntheticExecutable }.Any(path => path.Length >= 260))
                throw new InvalidOperationException("The accepted runtime layout differs.");
        }
    }

    private static LocalEditRequest QwenRequest(string source, string instruction) => new(Session, Attempt, source, instruction,
        new LocalEditModelSpec(@"C:\tools\whisper_dictation\text_to_voice_v4\resources\models\Qwen3.5-2B-Q4_K_M.gguf",
            1_270_808_448, "516a5ce4d26131c7e8278b57fa3ee877ca85c98a8a2bbe8ff0fd52aa8cc4322b",
            LocalEditTemplateProfileId.Qwen35_2B_NoThinking));

    private static IReadOnlyList<string> ReviewedControls()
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
        return active.Concat(Enumerable.Range(248077, 243).Select(id => $"[PAD{id}]")).ToArray();
    }

    private static CommonAce RuntimeAllow(SecurityIdentifier sid, uint rights, AceFlags flags = AceFlags.None) =>
        new(flags, AceQualifier.AccessAllowed, unchecked((int)rights), sid, isCallback: false, opaque: null);

    private static RawSecurityDescriptor RuntimeDescriptor(SecurityIdentifier owner, params GenericAce[] aces)
    {
        var acl = new RawAcl(GenericAcl.AclRevisionDS, aces.Length);
        for (var index = 0; index < aces.Length; index++) acl.InsertAce(index, aces[index]);
        return new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent |
            ControlFlags.DiscretionaryAclProtected, owner, null, null, acl);
    }

    private static LocalEditExecutableLease RuntimeLease(string executable) =>
        new(BuildFor(executable));

    private static async Task VerifyRuntimeLeaseAsync(ILocalEditRuntimeLease lease, TimeSpan bound)
    {
        using var cancellation = new CancellationTokenSource(bound);
        var verification = lease.VerifyAsync(cancellation.Token);
        await verification;
        Assert.True(verification.IsCompleted);
    }

    private static LocalEditDeveloperBuild BuildFor(string executable)
    {
        var bytes = File.ReadAllBytes(executable);
        return new LocalEditDeveloperBuild(executable, Path.GetDirectoryName(executable)!, bytes.LongLength,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), Hash);
    }

    private static int RuntimeDirectoryHandleCount(string directory)
    {
        var full = Path.GetFullPath(directory);
        var root = Path.GetPathRoot(full)!;
        return 1 + full[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    private sealed class PrivateRuntimeFixture : IAsyncDisposable
    {
        private readonly List<string> _files = new(32);
        private readonly List<string> _directories = new(32);
        private readonly HashSet<string> _reparseNodes = new(StringComparer.OrdinalIgnoreCase);
        private readonly TestNative.CanonicalRootLease _approvedRootHold;

        private PrivateRuntimeFixture(string root, TestNative.CanonicalRootLease approvedRootHold)
        {
            Root = root;
            _approvedRootHold = approvedRootHold;
            _reparseNodes.EnsureCapacity(4);
            _directories.Add(root);
        }

        internal string Root { get; }

        internal static PrivateRuntimeFixture Create()
        {
            var authority = AcceptedRuntimeAuthority.LoadFromEnvironment(requirePrivateRoot: true);
            var approved = authority.CanonicalRoot;
            AssertExistingDirectoriesNotReparse(approved);
            var approvedRootHold = TestNative.HoldCanonicalRoot(authority.LogicalRoot);
            try
            {
                if (!string.Equals(approvedRootHold.CanonicalRoot, approved, StringComparison.OrdinalIgnoreCase) ||
                    approvedRootHold.VolumeSerialNumber != authority.VolumeSerialNumber ||
                    approvedRootHold.FileIndex != authority.FileIndex)
                    throw new IOException("The retained private runtime root identity differs.");
                approvedRootHold.Revalidate();
                AssertExistingDirectoriesNotReparse(approved);
                AssertExactPrivateDirectorySecurity(approved);
                var root = System.IO.Path.Combine(approved, "managed-fixture-" + Guid.NewGuid().ToString("N"));
                TestNative.CreatePrivateDirectory(root, PrivateSecurityDescriptor(directory: true));
                try { return new PrivateRuntimeFixture(root, approvedRootHold); }
                catch (Exception original)
                {
                    try { Directory.Delete(root, recursive: false); }
                    catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                    throw;
                }
            }
            catch
            {
                approvedRootHold.Dispose();
                throw;
            }
        }

        internal string CreateRecordVariant(string name, Action<JsonObject> mutate)
        {
            var authority = AcceptedRuntimeAuthority.LoadFromEnvironment(requirePrivateRoot: true);
            var record = JsonNode.Parse(authority.RecordBytes)?.AsObject() ??
                throw new InvalidOperationException("The accepted build record could not be copied.");
            mutate(record);
            return CreateFile(Root, name, Encoding.UTF8.GetBytes(record.ToJsonString()));
        }

        internal string Path(string name, string? parent = null)
        {
            var basePath = parent ?? Root;
            var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(basePath, name));
            var prefix = Root + System.IO.Path.DirectorySeparatorChar;
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(System.IO.Path.GetDirectoryName(path), basePath, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The fixture path escaped its owned parent.");
            return path;
        }

        internal string CreateDirectory(string name, string? parent = null)
        {
            var path = Path(name, parent);
            ValidateOwnedPathForCleanup(parent ?? Root, directory: true);
            TestNative.CreatePrivateDirectory(path, PrivateSecurityDescriptor(directory: true));
            try { _directories.Add(path); }
            catch (Exception original)
            {
                try { Directory.Delete(path, recursive: false); }
                catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                throw;
            }
            return path;
        }

        internal string CreateFile(string directory, string name, byte[] bytes)
        {
            var path = Path(name, directory);
            ValidateOwnedPathForCleanup(directory, directory: true);
            using var handle = TestNative.CreatePrivateFile(path, PrivateSecurityDescriptor(directory: false));
            try { _files.Add(path); }
            catch (Exception original)
            {
                handle.Dispose();
                try { File.Delete(path); }
                catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                throw;
            }
            using var stream = new FileStream(handle, FileAccess.Write, bufferSize: 4096, isAsync: false);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
            return path;
        }

        internal void TrackDirectory(string path)
        {
            EnsureContained(path);
            ValidateOwnedPathForCleanup(path, directory: true);
            if (!_directories.Contains(path, StringComparer.OrdinalIgnoreCase)) _directories.Add(path);
        }

        internal void TrackFile(string path)
        {
            EnsureContained(path);
            ValidateOwnedPathForCleanup(path, directory: false);
            if (!_files.Contains(path, StringComparer.OrdinalIgnoreCase)) _files.Add(path);
        }

        internal void TrackReparse(string path)
        {
            EnsureContained(path);
            try { _reparseNodes.Add(path); }
            catch (Exception original)
            {
                try { TestNative.RemoveJunction(path); }
                catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                throw;
            }
        }

        internal void MarkReparseRemoved(string path) => _reparseNodes.Remove(path);

        internal void AllowWorldMutation(string path, bool directory)
        {
            EnsureContained(path);
            var world = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            if (directory)
            {
                var info = new DirectoryInfo(path);
                var security = FileSystemAclExtensions.GetAccessControl(info, AccessControlSections.Owner | AccessControlSections.Access);
                security.AddAccessRule(new FileSystemAccessRule(world, FileSystemRights.CreateFiles,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
                FileSystemAclExtensions.SetAccessControl(info, security);
            }
            else
            {
                var info = new FileInfo(path);
                var security = FileSystemAclExtensions.GetAccessControl(info, AccessControlSections.Owner | AccessControlSections.Access);
                security.AddAccessRule(new FileSystemAccessRule(world, FileSystemRights.WriteData,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
                FileSystemAclExtensions.SetAccessControl(info, security);
            }
        }

        public ValueTask DisposeAsync()
        {
            var failures = new List<Exception>();
            var blockedReparsePaths = new List<string>();
            foreach (var path in _reparseNodes.ToArray())
            {
                try
                {
                    if (!Directory.Exists(path)) continue;
                    AssertNoReparseAncestors(path, includeFinal: false);
                    TestNative.ValidateOwnedPath(path, directory: true, allowReparse: true);
                    TestNative.RemoveJunction(path);
                    TestNative.ValidateOwnedPath(path, directory: true, allowReparse: false);
                    _reparseNodes.Remove(path);
                }
                catch (Exception exception)
                {
                    failures.Add(exception);
                    blockedReparsePaths.Add(path);
                }
            }
            for (var index = _files.Count - 1; index >= 0; index--)
            {
                var path = _files[index];
                if (IsBlocked(path, blockedReparsePaths)) continue;
                try
                {
                    if (!File.Exists(path)) continue;
                    ValidateOwnedPathForCleanup(path, directory: false);
                    File.Delete(path);
                }
                catch (Exception exception) { failures.Add(exception); }
            }
            foreach (var path in _directories.Distinct(StringComparer.OrdinalIgnoreCase)
                         .OrderByDescending(value => value.Length))
            {
                if (IsBlocked(path, blockedReparsePaths)) continue;
                try
                {
                    if (!Directory.Exists(path)) continue;
                    ValidateOwnedPathForCleanup(path, directory: true);
                    Directory.Delete(path, recursive: false);
                }
                catch (Exception exception) { failures.Add(exception); }
            }
            try { _approvedRootHold.Dispose(); }
            catch (Exception exception) { failures.Add(exception); }
            if (failures.Count != 0)
                return ValueTask.FromException(new AggregateException("Private runtime fixture cleanup failed.", failures));
            return ValueTask.CompletedTask;
        }

        private void EnsureContained(string path)
        {
            var full = System.IO.Path.GetFullPath(path);
            if (!string.Equals(full, Root, StringComparison.OrdinalIgnoreCase) &&
                !full.StartsWith(Root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The fixture path escaped its owned root.");
        }

        private void ValidateOwnedPathForCleanup(string path, bool directory)
        {
            EnsureContained(path);
            AssertNoReparseAncestors(path, includeFinal: false);
            TestNative.ValidateOwnedPath(path, directory, allowReparse: false);
        }

        private void AssertNoReparseAncestors(string path, bool includeFinal)
        {
            EnsureContained(path);
            var full = System.IO.Path.GetFullPath(path);
            var relative = System.IO.Path.GetRelativePath(Root, full);
            var current = Root;
            TestNative.ValidateOwnedPath(current, directory: true, allowReparse: false);
            var components = relative == "." ? Array.Empty<string>() : relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            var count = includeFinal ? components.Length : Math.Max(0, components.Length - 1);
            for (var index = 0; index < count; index++)
            {
                current = System.IO.Path.Combine(current, components[index]);
                TestNative.ValidateOwnedPath(current, directory: true, allowReparse: false);
            }
        }

        private static bool IsBlocked(string path, IReadOnlyList<string> blocked)
        {
            var full = System.IO.Path.GetFullPath(path);
            foreach (var blockedPath in blocked)
            {
                var normalized = System.IO.Path.GetFullPath(blockedPath);
                if (string.Equals(full, normalized, StringComparison.OrdinalIgnoreCase) ||
                    full.StartsWith(normalized + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static void AssertExistingDirectoriesNotReparse(string path)
        {
            var root = System.IO.Path.GetPathRoot(path) ?? throw new IOException();
            var current = root;
            foreach (var component in path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                current = System.IO.Path.Combine(current, component);
                if (!Directory.Exists(current) || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The private runtime fixture ancestry is invalid.");
            }
        }

        private static byte[] PrivateSecurityDescriptor(bool directory)
        {
            using var identity = WindowsIdentity.GetCurrent();
            var current = identity.User ?? throw new IOException("The fixture owner is unavailable.");
            var principals = new[]
            {
                current,
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
            };
            var inheritance = directory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
            if (directory)
            {
                var security = new DirectorySecurity();
                security.SetOwner(current);
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                foreach (var principal in principals) security.AddAccessRule(new FileSystemAccessRule(principal,
                    FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
                return security.GetSecurityDescriptorBinaryForm();
            }
            var fileSecurity = new FileSecurity();
            fileSecurity.SetOwner(current);
            fileSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var principal in principals) fileSecurity.AddAccessRule(new FileSystemAccessRule(principal,
                FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
            return fileSecurity.GetSecurityDescriptorBinaryForm();
        }

        private static void AssertExactPrivateDirectorySecurity(string path)
        {
            using var identity = WindowsIdentity.GetCurrent();
            var current = identity.User ?? throw new IOException("The fixture owner is unavailable.");
            var security = FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(path),
                AccessControlSections.Owner | AccessControlSections.Access);
            if (!current.Equals(security.GetOwner(typeof(SecurityIdentifier))) || !security.AreAccessRulesProtected)
                throw new IOException("The private runtime root ACL is invalid.");
            var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                current.Value,
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value
            };
            var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true,
                typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
            if (rules.Length != 3 || rules.Any(rule => rule.IsInherited || rule.AccessControlType != AccessControlType.Allow ||
                    rule.FileSystemRights != FileSystemRights.FullControl ||
                    rule.InheritanceFlags != (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit) ||
                    rule.PropagationFlags != PropagationFlags.None ||
                    !expected.Remove(((SecurityIdentifier)rule.IdentityReference).Value)) || expected.Count != 0)
                throw new IOException("The private runtime root ACL is invalid.");
        }
    }

    private static class TestNative
    {
        private const uint Delete = 0x00010000;
        private const uint ReadControl = 0x00020000;
        private const uint FileListDirectory = 0x00000001;
        private const uint FileReadAttributes = 0x00000080;
        private const uint FileWriteAttributes = 0x00000100;
        private const uint GenericWrite = 0x40000000;
        private const uint FileShareRead = 0x1;
        private const uint FileShareAll = 0x7;
        private const uint CreateNew = 1;
        private const uint OpenExisting = 3;
        private const uint FileAttributeNormal = 0x00000080;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint FileFlagOpenReparsePoint = 0x00200000;
        private const uint FsctlSetReparsePoint = 0x000900A4;
        private const uint FsctlDeleteReparsePoint = 0x000900AC;
        private const uint MountPointTag = 0xA0000003;
        private const uint MoveFileReplaceExisting = 0x1;
        private const int SeFileObject = 1;
        private const uint OwnerSecurityInformation = 0x00000001;
        private const int FileAttributeTagInfo = 9;

        internal sealed class CanonicalRootLease : IDisposable
        {
            private SafeFileHandle? _logical;
            private List<SafeFileHandle>? _physical;
            private List<DirectorySnapshot>? _snapshots;

            internal CanonicalRootLease(string logicalRoot, string canonicalRoot, uint volumeSerialNumber,
                ulong fileIndex, SafeFileHandle logical, List<SafeFileHandle> physical,
                List<DirectorySnapshot> snapshots)
            {
                LogicalRoot = logicalRoot;
                CanonicalRoot = canonicalRoot;
                VolumeSerialNumber = volumeSerialNumber;
                FileIndex = fileIndex;
                _logical = logical;
                _physical = physical;
                _snapshots = snapshots;
            }

            internal string LogicalRoot { get; }
            internal string CanonicalRoot { get; }
            internal uint VolumeSerialNumber { get; }
            internal ulong FileIndex { get; }

            internal void Revalidate()
            {
                if (_logical is null || _physical is null || _snapshots is null || _physical.Count == 0 ||
                    _physical.Count != _snapshots.Count)
                    throw new ObjectDisposedException(nameof(CanonicalRootLease));
                var logical = SnapshotDirectory(_logical);
                ValidateCanonicalDirectory(logical, CanonicalRoot, VolumeSerialNumber);
                if (logical.FileIndex != FileIndex)
                    throw new IOException("The canonical private runtime identity changed.");
                string? previous = null;
                for (var index = 0; index < _physical.Count; index++)
                {
                    var current = SnapshotDirectory(_physical[index]);
                    var expected = _snapshots[index];
                    ValidateCanonicalDirectory(current, expected.FinalPath, expected.VolumeSerialNumber);
                    if (current.FileIndex != expected.FileIndex || current.Attributes != expected.Attributes ||
                        current.ReparseTag != expected.ReparseTag ||
                        (previous is not null && !string.Equals(Path.GetDirectoryName(current.FinalPath),
                            Path.TrimEndingDirectorySeparator(previous), StringComparison.OrdinalIgnoreCase)))
                        throw new IOException("The canonical private runtime ancestry changed.");
                    previous = current.FinalPath;
                }
                var physical = SnapshotDirectory(_physical[^1]);
                if (physical.FileIndex != FileIndex || physical.VolumeSerialNumber != VolumeSerialNumber ||
                    !string.Equals(physical.FinalPath, logical.FinalPath, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The canonical private runtime identity changed.");
            }

            public void Dispose()
            {
                var failures = new List<Exception>();
                if (_physical is not null)
                {
                    DisposeHandles(_physical, failures);
                    _physical = null;
                    _snapshots = null;
                }
                if (_logical is not null)
                {
                    try { _logical.Dispose(); }
                    catch (Exception exception) { failures.Add(exception); }
                    _logical = null;
                }
                if (failures.Count != 0)
                    throw new AggregateException("Canonical private runtime cleanup failed.", failures);
            }
        }

        internal static CanonicalRootLease HoldCanonicalRoot(string logicalRoot)
        {
            var logical = NormalizeDirectory(logicalRoot);
            SafeFileHandle? logicalHandle = null;
            List<SafeFileHandle>? physicalHandles = null;
            try
            {
                logicalHandle = OpenCanonicalDirectory(logical);
                var logicalSnapshot = SnapshotDirectory(logicalHandle);
                ValidateCanonicalDirectory(logicalSnapshot, logicalSnapshot.FinalPath, null);
                var canonical = logicalSnapshot.FinalPath;
                if (!string.Equals(Path.GetFileName(logical), Path.GetFileName(canonical), StringComparison.Ordinal) ||
                    canonical.Length >= 260)
                    throw new IOException("The canonical private runtime path shape differs.");
                var chain = PhysicalChain(canonical);
                physicalHandles = new List<SafeFileHandle>(chain.Count);
                var snapshots = new List<DirectorySnapshot>(chain.Count);
                string? previous = null;
                foreach (var path in chain)
                {
                    SafeFileHandle? handle = null;
                    try
                    {
                        handle = OpenCanonicalDirectory(path);
                        var snapshot = SnapshotDirectory(handle);
                        ValidateCanonicalDirectory(snapshot, path, logicalSnapshot.VolumeSerialNumber);
                        if (previous is not null && !string.Equals(Path.GetDirectoryName(snapshot.FinalPath),
                                Path.TrimEndingDirectorySeparator(previous), StringComparison.OrdinalIgnoreCase))
                            throw new IOException("The canonical private runtime ancestry differs.");
                        physicalHandles.Add(handle);
                        handle = null;
                        snapshots.Add(snapshot);
                        previous = snapshot.FinalPath;
                    }
                    finally { handle?.Dispose(); }
                }
                var physicalRoot = SnapshotDirectory(physicalHandles[^1]);
                if (logicalSnapshot.VolumeSerialNumber != physicalRoot.VolumeSerialNumber ||
                    logicalSnapshot.FileIndex != physicalRoot.FileIndex ||
                    !string.Equals(logicalSnapshot.FinalPath, physicalRoot.FinalPath, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The logical and canonical private runtime objects differ.");
                var lease = new CanonicalRootLease(logical, canonical, logicalSnapshot.VolumeSerialNumber,
                    logicalSnapshot.FileIndex, logicalHandle, physicalHandles, snapshots);
                logicalHandle = null;
                physicalHandles = null;
                try
                {
                    lease.Revalidate();
                    return lease;
                }
                catch (Exception original)
                {
                    try { lease.Dispose(); }
                    catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
                    throw;
                }
            }
            catch (Exception original)
            {
                var failures = new List<Exception> { original };
                if (physicalHandles is not null) DisposeHandles(physicalHandles, failures);
                if (logicalHandle is not null)
                {
                    try { logicalHandle.Dispose(); }
                    catch (Exception cleanup) { failures.Add(cleanup); }
                }
                if (failures.Count != 1) throw new AggregateException("Canonical private runtime acquisition failed.", failures);
                throw;
            }
        }

        private static SafeFileHandle OpenCanonicalDirectory(string path)
        {
            var handle = CreateFileW(path, FileListDirectory | FileReadAttributes | ReadControl, FileShareRead,
                nint.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, nint.Zero);
            if (!handle.IsInvalid) return handle;
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"The canonical private runtime directory could not be opened ({error}).");
        }

        private static DirectorySnapshot SnapshotDirectory(SafeFileHandle handle)
        {
            var buffer = new char[4096];
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0 || length >= buffer.Length)
                throw new IOException("The canonical private runtime final path is unavailable.");
            if (!GetFileInformationByHandle(handle, out var identity))
                throw new IOException("The canonical private runtime identity is unavailable.");
            if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out var tag,
                    (uint)Marshal.SizeOf<FileAttributeTag>()))
                throw new IOException("The canonical private runtime attributes are unavailable.");
            var finalPath = new string(buffer, 0, checked((int)length));
            if (finalPath.StartsWith(@"\\?\", StringComparison.Ordinal)) finalPath = finalPath[4..];
            return new DirectorySnapshot(NormalizeDirectory(finalPath), tag.Attributes, tag.ReparseTag,
                identity.VolumeSerialNumber, ((ulong)identity.FileIndexHigh << 32) | identity.FileIndexLow);
        }

        private static void ValidateCanonicalDirectory(DirectorySnapshot snapshot, string expectedPath,
            uint? expectedVolume)
        {
            if ((snapshot.Attributes & FileAttributes.Directory) == 0 ||
                (snapshot.Attributes & FileAttributes.ReparsePoint) != 0 || snapshot.ReparseTag != 0 ||
                snapshot.VolumeSerialNumber == 0 || snapshot.FileIndex == 0 ||
                (expectedVolume.HasValue && snapshot.VolumeSerialNumber != expectedVolume.Value) ||
                !string.Equals(snapshot.FinalPath, NormalizeDirectory(expectedPath), StringComparison.OrdinalIgnoreCase))
                throw new IOException("The canonical private runtime directory differs.");
        }

        private static List<string> PhysicalChain(string canonicalRoot)
        {
            var canonical = NormalizeDirectory(canonicalRoot);
            var root = Path.GetPathRoot(canonical);
            if (root is null || root.Length != 3 || canonical.IndexOf(':', 2) >= 0 || canonical.Length >= 260)
                throw new IOException("The canonical private runtime path shape differs.");
            var components = canonical[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (components.Length is < 1 or > 64)
                throw new IOException("The canonical private runtime component count differs.");
            var result = new List<string>(components.Length + 1) { root };
            var current = root;
            foreach (var component in components)
            {
                if (component.Length is < 1 or > 255 || component is "." or ".." ||
                    component.EndsWith(' ') || component.EndsWith('.'))
                    throw new IOException("The canonical private runtime component differs.");
                current = Path.Combine(current, component);
                result.Add(NormalizeDirectory(current));
            }
            return result;
        }

        private static string NormalizeDirectory(string path) =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

        private static void DisposeHandles(List<SafeFileHandle> handles, List<Exception> failures)
        {
            for (var index = handles.Count - 1; index >= 0; index--)
            {
                try { handles[index].Dispose(); }
                catch (Exception exception) { failures.Add(exception); }
            }
        }

        internal static void CreatePrivateDirectory(string path, byte[] securityDescriptor)
        {
            var pinned = GCHandle.Alloc(securityDescriptor, GCHandleType.Pinned);
            try
            {
                var attributes = new SecurityAttributes
                {
                    Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
                    SecurityDescriptor = pinned.AddrOfPinnedObject(),
                    InheritHandle = 0
                };
                if (!CreateDirectoryWithSecurityW(path, ref attributes))
                    throw new IOException($"The private fixture directory could not be created ({Marshal.GetLastWin32Error()}).");
            }
            finally { pinned.Free(); }
        }

        internal static SafeFileHandle CreatePrivateFile(string path, byte[] securityDescriptor)
        {
            var pinned = GCHandle.Alloc(securityDescriptor, GCHandleType.Pinned);
            try
            {
                var attributes = new SecurityAttributes
                {
                    Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
                    SecurityDescriptor = pinned.AddrOfPinnedObject(),
                    InheritHandle = 0
                };
                var handle = CreateFileWithSecurityW(path, GenericWrite, 0, ref attributes, CreateNew,
                    FileAttributeNormal | FileFlagOpenReparsePoint, nint.Zero);
                if (!handle.IsInvalid) return handle;
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException($"The private fixture file could not be created ({error}).");
            }
            finally { pinned.Free(); }
        }

        internal static void ValidateOwnedPath(string path, bool directory, bool allowReparse)
        {
            var flags = FileFlagOpenReparsePoint | (directory ? FileFlagBackupSemantics : 0);
            using var handle = CreateFileW(path, FileReadAttributes | ReadControl, FileShareAll, nint.Zero,
                OpenExisting, flags, nint.Zero);
            if (handle.IsInvalid) throw new IOException("The owned fixture path could not be reopened.");
            if (!GetFileInformationByHandle(handle, out var information))
                throw new IOException("The owned fixture identity is unavailable.");
            var actualDirectory = (information.FileAttributes & FileAttributes.Directory) != 0;
            var actualReparse = (information.FileAttributes & FileAttributes.ReparsePoint) != 0;
            if (actualDirectory != directory || (actualReparse && !allowReparse))
                throw new IOException("The owned fixture path shape changed.");
            var status = GetSecurityInfo(handle, SeFileObject, OwnerSecurityInformation, out var owner,
                out _, out _, out _, out var descriptor);
            if (status != 0 || owner == nint.Zero || descriptor == nint.Zero)
            {
                if (descriptor != nint.Zero) _ = LocalFree(descriptor);
                throw new IOException("The owned fixture owner is unavailable.");
            }
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                if (identity.User is null || !identity.User.Equals(new SecurityIdentifier(owner)))
                    throw new IOException("The owned fixture owner changed.");
            }
            finally { _ = LocalFree(descriptor); }
        }

        internal static SafeFileHandle OpenDirectoryForDelete(string path)
        {
            var handle = CreateFileW(path, Delete, FileShareAll, nint.Zero, OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint, nint.Zero);
            if (handle.IsInvalid) { handle.Dispose(); throw new IOException("The delete-capable fixture handle is unavailable."); }
            return handle;
        }

        internal static bool TryMove(string source, string destination, bool replace, out int error)
        {
            var success = MoveFileExW(source, destination, replace ? MoveFileReplaceExisting : 0);
            error = success ? 0 : Marshal.GetLastWin32Error();
            return success;
        }

        internal static bool TryDelete(string path, out int error)
        {
            var success = DeleteFileW(path);
            error = success ? 0 : Marshal.GetLastWin32Error();
            return success;
        }

        internal static bool TryOpenWrite(string path, out int error)
        {
            using var handle = CreateFileW(path, GenericWrite, 0x1, nint.Zero, OpenExisting, 0, nint.Zero);
            var success = !handle.IsInvalid;
            error = success ? 0 : Marshal.GetLastWin32Error();
            return success;
        }

        internal static bool TrySetJunction(string path, string target, out int error)
        {
            using var handle = OpenReparseForWrite(path);
            var substitute = System.Text.Encoding.Unicode.GetBytes(@"\??\" + System.IO.Path.GetFullPath(target) + '\0');
            var print = System.Text.Encoding.Unicode.GetBytes(System.IO.Path.GetFullPath(target) + '\0');
            var dataLength = checked((ushort)(8 + substitute.Length + print.Length));
            var buffer = new byte[8 + dataLength];
            WriteUInt32(buffer, 0, MountPointTag);
            WriteUInt16(buffer, 4, dataLength);
            WriteUInt16(buffer, 8, 0);
            WriteUInt16(buffer, 10, checked((ushort)(substitute.Length - 2)));
            WriteUInt16(buffer, 12, checked((ushort)substitute.Length));
            WriteUInt16(buffer, 14, checked((ushort)(print.Length - 2)));
            Buffer.BlockCopy(substitute, 0, buffer, 16, substitute.Length);
            Buffer.BlockCopy(print, 0, buffer, 16 + substitute.Length, print.Length);
            var success = DeviceIoControl(handle, FsctlSetReparsePoint, buffer, (uint)buffer.Length,
                null, 0, out _, nint.Zero);
            error = success ? 0 : Marshal.GetLastWin32Error();
            return success;
        }

        internal static void RemoveJunction(string path)
        {
            using var handle = OpenReparseForWrite(path);
            var buffer = new byte[8];
            WriteUInt32(buffer, 0, MountPointTag);
            if (!DeviceIoControl(handle, FsctlDeleteReparsePoint, buffer, (uint)buffer.Length,
                    null, 0, out _, nint.Zero))
                throw new IOException("The fixture reparse tag could not be removed.");
        }

        private static SafeFileHandle OpenReparseForWrite(string path)
        {
            var handle = CreateFileW(path, FileWriteAttributes, FileShareAll, nint.Zero, OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint, nint.Zero);
            if (handle.IsInvalid) { handle.Dispose(); throw new IOException("The fixture reparse handle is unavailable."); }
            return handle;
        }

        private static void WriteUInt16(byte[] buffer, int offset, ushort value) =>
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(offset, 2), value);
        private static void WriteUInt32(byte[] buffer, int offset, uint value) =>
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset, 4), value);

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            internal uint Length;
            internal nint SecurityDescriptor;
            internal int InheritHandle;
        }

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

        internal readonly record struct DirectorySnapshot(string FinalPath, FileAttributes Attributes,
            uint ReparseTag, uint VolumeSerialNumber, ulong FileIndex);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
            uint disposition, uint flags, nint template);
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileWithSecurityW(string path, uint access, uint share,
            ref SecurityAttributes security, uint disposition, uint flags, nint template);
        [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateDirectoryWithSecurityW(string path, ref SecurityAttributes security);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file,
            out ByHandleFileInformation information);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path,
            uint pathLength, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass,
            out FileAttributeTag information, uint bufferSize);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern uint GetSecurityInfo(SafeFileHandle handle, int objectType, uint securityInformation,
            out nint owner, out nint group, out nint dacl, out nint sacl, out nint securityDescriptor);
        [DllImport("kernel32.dll")]
        private static extern nint LocalFree(nint memory);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode, byte[] input,
            uint inputBytes, byte[]? output, uint outputBytes, out uint bytesReturned, nint overlapped);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileExW(string existingName, string newName, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteFileW(string path);
    }

    private sealed record SyntheticOperation(string Kind, int RequestedBytes, bool Incomplete, Task Operation);
    private sealed record SyntheticAuthentication(
        int ExpectedRootPid, uint ActualClientPid, bool SnapshotSucceeded, bool DelegatedRejected);

    private sealed class SyntheticObservations : IAsyncDisposable
    {
        private readonly ConcurrentQueue<SyntheticOperation> _operations = new();
        private readonly ConcurrentQueue<Task> _lifecycleObservers = new();
        private readonly SemaphoreSlim _changed = new(0);
        internal TaskCompletionSource<int> ActualStartedPid { get; } = NewSource<int>();
        internal TaskCompletionSource<OwnedParentExit> ActualParentExit { get; } = NewSource<OwnedParentExit>();
        internal TaskCompletionSource<OwnedProcessRetirement> ActualRetirement { get; } = NewSource<OwnedProcessRetirement>();
        internal TaskCompletionSource<SyntheticAuthentication> Authentication { get; } = NewSource<SyntheticAuthentication>();

        internal void Publish(string kind, int requestedBytes, Task operation)
        {
            try
            {
                _operations.Enqueue(new SyntheticOperation(kind, requestedBytes, !operation.IsCompleted, operation));
                _changed.Release();
            }
            catch { }
        }

        internal void TrackLifecycle(Task operation)
        {
            try { _lifecycleObservers.Enqueue(operation); }
            catch { }
        }
        internal Task JoinLifecycleAsync() => Task.WhenAll(_lifecycleObservers.ToArray());
        public async ValueTask DisposeAsync() =>
            await JoinLifecycleAsync().WaitAsync(SyntheticBound);

        internal async Task<SyntheticOperation> WaitAsync(string kind, Func<SyntheticOperation, bool> predicate)
        {
            using var timeout = new CancellationTokenSource(SyntheticBound);
            while (true)
            {
                var match = _operations.FirstOrDefault(item =>
                    string.Equals(item.Kind, kind, StringComparison.Ordinal) && predicate(item));
                if (match is not null) return match;
                await _changed.WaitAsync(timeout.Token);
            }
        }
    }

    private sealed class ObservedPipe : ILocalEditPipePort
    {
        private readonly ILocalEditPipePort _inner;
        private readonly SyntheticObservations _observations;
        private readonly Stream _duplex;
        internal ObservedPipe(ILocalEditPipePort inner, SyntheticObservations observations)
        {
            _inner = inner;
            _observations = observations;
            _duplex = new ObservedStream(inner.Duplex, observations);
        }
        public string Name => _inner.Name;
        public Stream Duplex => _duplex;
        public Task WaitForConnectionAsync(CancellationToken cancellationToken)
        {
            var operation = _inner.WaitForConnectionAsync(cancellationToken);
            _observations.Publish("DelegatedConnectionPending", 0, operation);
            return operation;
        }
        public void Authenticate(int ownedProcessId)
        {
            uint actualClientPid = 0;
            var snapshotSucceeded = false;
            try
            {
                snapshotSucceeded = _inner.Duplex is System.IO.Pipes.NamedPipeServerStream pipe &&
                    GetNamedPipeClientProcessId(pipe.SafePipeHandle, out actualClientPid);
            }
            catch { snapshotSucceeded = false; actualClientPid = 0; }
            try
            {
                _inner.Authenticate(ownedProcessId);
                try { _observations.Authentication.TrySetResult(
                    new SyntheticAuthentication(ownedProcessId, actualClientPid, snapshotSucceeded, false)); }
                catch { }
            }
            catch
            {
                try { _observations.Authentication.TrySetResult(
                    new SyntheticAuthentication(ownedProcessId, actualClientPid, snapshotSucceeded, true)); }
                catch { }
                throw;
            }
        }
        public void Dispose() => _inner.Dispose();
    }

    private sealed class ObservedChild : ILocalEditChildPort
    {
        private readonly ILocalEditChildPort _inner;
        private readonly SyntheticObservations _observations;
        private int _parentObserved;
        private int _retirementObserved;
        internal ObservedChild(ILocalEditChildPort inner, SyntheticObservations observations)
        { _inner = inner; _observations = observations; }

        public Task<OwnedProcessStartResult> StartAsync(CancellationToken cancellationToken)
        {
            var operation = _inner.StartAsync(cancellationToken);
            _observations.TrackLifecycle(ObserveStartAsync(operation));
            return operation;
        }

        public Task<OwnedParentExit> ParentExit
        {
            get
            {
                var operation = _inner.ParentExit;
                if (Interlocked.CompareExchange(ref _parentObserved, 1, 0) == 0)
                    _observations.TrackLifecycle(ObserveParentExitAsync(operation));
                return operation;
            }
        }

        public Task<OwnedProcessRetirement> RetirementConfirmed
        {
            get
            {
                var operation = _inner.RetirementConfirmed;
                if (Interlocked.CompareExchange(ref _retirementObserved, 1, 0) == 0)
                    _observations.TrackLifecycle(ObserveRetirementAsync(operation));
                return operation;
            }
        }

        public void RequestStop() => _inner.RequestStop();

        private async Task ObserveStartAsync(Task<OwnedProcessStartResult> operation)
        {
            try
            {
                var result = await operation.ConfigureAwait(false);
                if (result.Status == OwnedProcessStartStatus.Started)
                    _observations.ActualStartedPid.TrySetResult(result.ProcessId);
            }
            catch (OperationCanceledException) { _observations.ActualStartedPid.TrySetCanceled(); }
            catch (Exception exception) { _observations.ActualStartedPid.TrySetException(exception); }
        }

        private async Task ObserveParentExitAsync(Task<OwnedParentExit> operation)
        {
            try { _observations.ActualParentExit.TrySetResult(await operation.ConfigureAwait(false)); }
            catch (OperationCanceledException) { _observations.ActualParentExit.TrySetCanceled(); }
            catch (Exception exception) { _observations.ActualParentExit.TrySetException(exception); }
        }

        private async Task ObserveRetirementAsync(Task<OwnedProcessRetirement> operation)
        {
            try { _observations.ActualRetirement.TrySetResult(await operation.ConfigureAwait(false)); }
            catch (OperationCanceledException) { _observations.ActualRetirement.TrySetCanceled(); }
            catch (Exception exception) { _observations.ActualRetirement.TrySetException(exception); }
        }
    }

    private sealed class ObservedStream : Stream
    {
        private readonly Stream _inner;
        private readonly SyntheticObservations _observations;
        internal ObservedStream(Stream inner, SyntheticObservations observations)
        { _inner = inner; _observations = observations; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var delegated = _inner.ReadAsync(buffer, cancellationToken);
            var operation = delegated.AsTask();
            _observations.Publish("DelegatedReadPending", buffer.Length, operation);
            return new ValueTask<int>(operation);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var delegated = _inner.WriteAsync(buffer, cancellationToken);
            var operation = delegated.AsTask();
            _observations.Publish("DelegatedWritePending", buffer.Length, operation);
            return new ValueTask(operation);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
    }

    private sealed class SyntheticStages : IDisposable
    {
        private static readonly string[] StageNames = ["Boot", "Connected", "BeginRead", "TerminalSent", "WritersHeld", "Release"];
        private readonly Dictionary<(Guid Attempt, string Stage), EventWaitHandle> _events = new();
        private readonly int _serverPid;
        private readonly Guid _session;
        private bool _disposed;

        internal SyntheticStages(int serverPid, Guid session, params Guid[] attempts)
        {
            if (!OperatingSystem.IsWindows() || serverPid <= 0 || session == Guid.Empty || attempts.Length == 0 ||
                attempts.Any(value => value == Guid.Empty) || attempts.Distinct().Count() != attempts.Length)
                throw new ArgumentException("The synthetic event identity is invalid.");
            _serverPid = serverPid;
            _session = session;
            try
            {
                foreach (var attempt in attempts)
                foreach (var stage in StageNames)
                {
                    var handle = new EventWaitHandle(false, EventResetMode.ManualReset, Name(attempt, stage), out var createdNew);
                    if (!createdNew || !GetHandleInformation(handle.SafeWaitHandle.DangerousGetHandle(), out var flags) ||
                        (flags & HandleFlagInherit) != 0)
                    {
                        handle.Dispose();
                        throw new InvalidOperationException("A synthetic event was not created as a private noninheritable handle.");
                    }
                    _events.Add((attempt, stage), handle);
                }
            }
            catch
            {
                foreach (var handle in _events.Values) handle.Dispose();
                _events.Clear();
                throw;
            }
        }

        internal bool IsSet(Guid attempt, string stage) => Event(attempt, stage).WaitOne(TimeSpan.Zero);
        internal void Release(Guid attempt) => Assert.True(Event(attempt, "Release").Set());

        internal async Task WaitAsync(Guid attempt, string stage)
        {
            var callbackObserved = NewSource<bool>();
            var callbackExited = NewSource();
            var registration = ThreadPool.RegisterWaitForSingleObject(Event(attempt, stage), (_, timedOut) =>
            {
                try { callbackObserved.TrySetResult(!timedOut); }
                finally { callbackExited.TrySetResult(); }
            }, null, SyntheticBound - TimeSpan.FromSeconds(1), executeOnlyOnce: true);
            bool signaled;
            try { signaled = await callbackObserved.Task.WaitAsync(SyntheticBound); }
            finally
            {
                try { await callbackExited.Task.WaitAsync(SyntheticBound); }
                finally { _ = registration.Unregister(null); }
            }
            Assert.True(signaled, $"Synthetic stage '{stage}' was not observed within the bound.");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var handle in _events.Values) handle.Dispose();
            _events.Clear();
        }

        private EventWaitHandle Event(Guid attempt, string stage)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _events.TryGetValue((attempt, stage), out var handle) ? handle :
                throw new ArgumentOutOfRangeException(nameof(stage));
        }

        private string Name(Guid attempt, string stage) =>
            $@"Local\WhisperDesk.Edit.Task12d.{_serverPid}.{_session:N}.{attempt:N}.{stage}";

        private const uint HandleFlagInherit = 0x00000001;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetHandleInformation(nint handle, out uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(
        Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);

    private sealed class ControlledLease : ILocalEditRuntimeLease
    {
        internal int Created;
        internal int DisposeCount;
        internal bool IgnoreCancellation { get; init; }
        internal Exception? DisposeFailure { get; set; }
        internal TaskCompletionSource VerifyEntered { get; } = NewSource();
        internal TaskCompletionSource Verification { get; } = NewSource();
        internal TaskCompletionSource CancellationObserved { get; } = NewSource();
        internal TaskCompletionSource Disposed { get; } = NewSource();

        internal static ControlledLease Completed()
        {
            var lease = new ControlledLease();
            lease.ReleaseVerification();
            return lease;
        }

        internal void ReleaseVerification() => Verification.TrySetResult();

        public async Task VerifyAsync(CancellationToken cancellationToken)
        {
            VerifyEntered.TrySetResult();
            using var registration = cancellationToken.Register(() => CancellationObserved.TrySetResult());
            if (IgnoreCancellation) await Verification.Task;
            else await Verification.Task.WaitAsync(cancellationToken);
        }

        public void Dispose()
        {
            DisposeCount++;
            Disposed.TrySetResult();
            if (DisposeFailure is not null) throw DisposeFailure;
        }
    }

    private sealed class ControlledPipe : ILocalEditPipePort
    {
        internal int Created;
        internal int DisposeCount;
        internal int AuthenticatedPid;
        internal int AuthenticateCount;
        internal int WaitCount;
        internal bool IgnoreConnectionCancellation { get; init; }
        internal Exception? AuthenticationFailure { get; init; }
        internal Exception? DisposeFailure { get; init; }
        internal ManualResetEventSlim? DisposeGate { get; init; }
        internal TaskCompletionSource DisposeEntered { get; } = NewSource();
        internal TaskCompletionSource ConnectionEntered { get; } = NewSource();
        internal TaskCompletionSource Connection { get; } = NewSource();
        internal TaskCompletionSource CancellationObserved { get; } = NewSource();
        internal TaskCompletionSource AuthenticationObserved { get; } = NewSource();
        internal Stream Duplex { get; }

        internal ControlledPipe(Stream? duplex = null) => Duplex = duplex ?? new ControlledDuplexStream([]);
        string ILocalEditPipePort.Name => "whisperdesk-edit-00112233445566778899aabbccddeeff";
        Stream ILocalEditPipePort.Duplex => Duplex;

        internal void CompleteConnection() => Connection.TrySetResult();

        public async Task WaitForConnectionAsync(CancellationToken cancellationToken)
        {
            WaitCount++;
            ConnectionEntered.TrySetResult();
            using var registration = cancellationToken.Register(() => CancellationObserved.TrySetResult());
            if (IgnoreConnectionCancellation) await Connection.Task;
            else await Connection.Task.WaitAsync(cancellationToken);
        }

        public void Authenticate(int ownedProcessId)
        {
            AuthenticateCount++;
            AuthenticatedPid = ownedProcessId;
            AuthenticationObserved.TrySetResult();
            if (AuthenticationFailure is not null) throw AuthenticationFailure;
        }

        public void Dispose()
        {
            DisposeCount++;
            DisposeEntered.TrySetResult();
            if (DisposeGate is not null && !DisposeGate.Wait(TestBound))
                throw new TimeoutException("The controlled pipe release did not resume.");
            Duplex.Dispose();
            if (DisposeFailure is not null) throw DisposeFailure;
        }
        internal string Name => ((ILocalEditPipePort)this).Name;
    }

    private sealed class ControlledChild : ILocalEditChildPort
    {
        internal ProcessRequest? Request;
        internal string? Directory;
        internal OwnedProcessOutputMode Output;
        internal int StopCount;
        internal int StartCount;
        internal bool IgnoreStartCancellation { get; init; }
        internal Exception? StopFailure { get; init; }
        internal TaskCompletionSource StartEntered { get; } = NewSource();
        internal TaskCompletionSource StartCancellationObserved { get; } = NewSource();
        internal TaskCompletionSource StopObserved { get; } = NewSource();
        internal TaskCompletionSource<OwnedProcessStartResult> Start { get; } = NewSource<OwnedProcessStartResult>();
        internal TaskCompletionSource<OwnedParentExit> ParentExitSource { get; } = NewSource<OwnedParentExit>();
        internal TaskCompletionSource<OwnedProcessRetirement> Retirement { get; } = NewSource<OwnedProcessRetirement>();

        internal void Capture(ProcessRequest request, string directory, OwnedProcessOutputMode output)
        { Request = request; Directory = directory; Output = output; }

        internal void CompleteStart(int processId) => Start.TrySetResult(OwnedProcessStartResult.Started(processId));
        internal void FailStart(OwnedProcessFault fault) => Start.TrySetResult(OwnedProcessStartResult.Failed(fault));
        internal void CompleteExit(int exitCode = 0) => ParentExitSource.TrySetResult(new OwnedParentExit(exitCode));
        internal void CompleteRetirement(OwnedRetirementKind kind = OwnedRetirementKind.CreatedChildTreeExited) =>
            Retirement.TrySetResult(OwnedProcessRetirement.Create(kind));
        internal void FailRetirement() => Retirement.TrySetException(new InvalidOperationException());

        public async Task<OwnedProcessStartResult> StartAsync(CancellationToken cancellationToken)
        {
            StartCount++;
            StartEntered.TrySetResult();
            using var registration = cancellationToken.Register(() => StartCancellationObserved.TrySetResult());
            return IgnoreStartCancellation ? await Start.Task : await Start.Task.WaitAsync(cancellationToken);
        }

        public Task<OwnedParentExit> ParentExit => ParentExitSource.Task;
        public Task<OwnedProcessRetirement> RetirementConfirmed => Retirement.Task;
        public void RequestStop()
        {
            StopCount++;
            StopObserved.TrySetResult();
            if (StopFailure is not null) throw StopFailure;
        }
    }

    private sealed class BlockingCallback<T> : IAsyncDisposable where T : class
    {
        private readonly ManualResetEventSlim _release = new(false);
        private readonly T _value;
        internal BlockingCallback(T value) => _value = value;
        internal TaskCompletionSource Entered { get; } = NewSource();
        internal TaskCompletionSource Exited { get; } = NewSource();
        internal T Invoke()
        {
            Entered.TrySetResult();
            try
            {
                if (!_release.Wait(TestBound)) throw new TimeoutException("The controlled callback was not released.");
                return _value;
            }
            finally
            {
                Exited.TrySetResult();
            }
        }
        internal void Release() => _release.Set();
        public async ValueTask DisposeAsync()
        {
            _release.Set();
            await Exited.Task.WaitAsync(TestBound);
            _release.Dispose();
        }
    }

    private sealed class ControlledDuplexStream : Stream
    {
        private readonly byte[] _initialRead;
        private int _readOffset;
        private readonly MemoryStream _writes = new();
        internal ControlledDuplexStream(byte[] initialRead) => _initialRead = initialRead.ToArray();
        internal TaskCompletionSource BlockedReadEntered { get; } = NewSource();
        internal TaskCompletionSource ReadCancellationObserved { get; } = NewSource();
        internal TaskCompletionSource Disposed { get; } = NewSource();
        internal TaskCompletionSource BlockedReadRelease { get; } = NewSource();
        internal void ReleaseBlockedRead() => BlockedReadRelease.TrySetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_readOffset < _initialRead.Length)
            {
                var count = Math.Min(buffer.Length, _initialRead.Length - _readOffset);
                _initialRead.AsMemory(_readOffset, count).CopyTo(buffer);
                _readOffset += count;
                return count;
            }
            BlockedReadEntered.TrySetResult();
            using var registration = cancellationToken.Register(() => ReadCancellationObserved.TrySetResult());
            await BlockedReadRelease.Task;
            return 0;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _writes.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed.TrySetResult();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TaskCompletionSource<T> NewSource<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
