using WhisperDesk.Core;
using System.Runtime.Versioning;
using System.Diagnostics;
using System.Security.AccessControl;

namespace WhisperDesk.VadClient.Tests;

[SupportedOSPlatform("windows")]
public sealed class VadPrivateMaterializerTests
{
    [Fact]
    public async Task SyntheticClosureBecomesPrivateLeaseVerifiedDescriptorAndCleansExactly()
    {
        using var fixture = new VadMaterializationFixture();
        const AccessControlSections aclSections = AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;
        var sourceAcl = FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(fixture.SourceRoot), aclSections).GetSecurityDescriptorBinaryForm();
        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, null, CancellationToken.None);
        VadMaterializationResult? next = null;
        try
        {
            Assert.Equal(VadMaterializationState.Prepared, result.State);
            Assert.NotNull(result.Descriptor);
            Assert.NotNull(result.Owner);
            using (var lease = new VadRuntimeLease(result.Descriptor!)) await lease.VerifyAsync(CancellationToken.None);
            Assert.Throws<IOException>(() => Directory.Move(result.Descriptor!.StageRoot, result.Descriptor.StageRoot + "-moved"));
            Assert.Equal(fixture.Approval.Entries.Sum(entry => entry.Bytes) + fixture.Approval.GetManifestBytes().LongLength, result.ContentBytes);

            var cleanup = await result.Owner!.CleanupAfterRetirementAsync();
            Assert.Equal(VadCleanupState.Released, cleanup.State);
            Assert.Equal(VadCleanupState.Released, (await result.Owner.CleanupAfterRetirementAsync()).State);

            next = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, null, CancellationToken.None);
            Assert.Equal(VadMaterializationState.Prepared, next.State);
            Assert.Equal(VadCleanupState.Released, (await next.Owner!.CleanupAfterRetirementAsync()).State);
            Assert.Equal(sourceAcl, FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(fixture.SourceRoot), aclSections).GetSecurityDescriptorBinaryForm());
        }
        finally
        {
            await EnsureOwnerSettledAsync(result);
            if (next is not null) await EnsureOwnerSettledAsync(next);
        }
    }

    [Fact]
    public async Task MissingIsolationAndDefaultCompiledAbsenceWriteNothing()
    {
        using var fixture = new VadMaterializationFixture();
        var before = Directory.GetFileSystemEntries(fixture.Destination);
        VadMaterializationResult? compiled = null;
        try
        {
            var missingIsolation = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), null, null, CancellationToken.None);
            compiled = await VadPrivateMaterializer.PrepareCurrentApplicationAsync(fixture.Destination, CancellationToken.None);

            Assert.Equal(VadMaterializationState.Unavailable, missingIsolation.State);
#if WHISPERDESK_VAD_CATALOG_EXPECTED
            Assert.Equal(VadMaterializationState.Unavailable, compiled.State);
#else
            Assert.Equal(VadMaterializationState.Unavailable, compiled.State);
#endif
            Assert.Equal(before, Directory.GetFileSystemEntries(fixture.Destination));
        }
        finally { if (compiled is not null) await EnsureOwnerSettledAsync(compiled); }
    }

    [Fact]
    public async Task CancellationBeforeCreationWritesNothing()
    {
        using var fixture = new VadMaterializationFixture();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(
            fixture.Context(), fixture.Destination, null, cancellation.Token);
        try
        {
            Assert.Equal(VadMaterializationState.Cancelled, result.State);
            Assert.Null(result.Owner);
            Assert.Empty(Directory.GetFileSystemEntries(fixture.Destination));
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task LowSpaceStopsBeforeReservationOrPayloadCopy()
    {
        using var fixture = new VadMaterializationFixture();
        var options = new VadMaterializationTestOptions(AvailableFreeBytes: 0);

        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, options, CancellationToken.None);
        try
        {
            Assert.Equal(VadMaterializationState.Unavailable, result.State);
            Assert.Empty(Directory.GetFileSystemEntries(fixture.Destination));
            Assert.Equal(0, result.ContentBytes);
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task ReparseDestinationParentIsRejectedWithoutMutation()
    {
        using var fixture = new VadMaterializationFixture();
        fixture.ReplaceDestinationWithJunction();

        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, null, CancellationToken.None);
        try
        {
            Assert.Equal(VadMaterializationState.Unavailable, result.State);
            Assert.Empty(Directory.GetFileSystemEntries(fixture.Destination));
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task ConcurrentPreparationsHaveExactlyOneReservationWinner()
    {
        using var fixture = new VadMaterializationFixture();
        var first = VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, null, CancellationToken.None);
        var second = VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, null, CancellationToken.None);

        var results = await Task.WhenAll(first, second);
        try
        {
            var prepared = Assert.Single(results, result => result.State == VadMaterializationState.Prepared);
            Assert.Single(results, result => result.State == VadMaterializationState.Unavailable);
            Assert.Equal(VadCleanupState.Released, (await prepared.Owner!.CleanupAfterRetirementAsync()).State);
        }
        finally { foreach (var result in results) await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task OccupiedSlotCannotBeBypassedByAnotherCatalogAttempt()
    {
        using var fixture = new VadMaterializationFixture();
        var first = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, null, CancellationToken.None);
        try
        {
            var changed = VadSourceApproval.CreateSyntheticTestOnly(
                "engineering-preview", "vad-dev-preview-v1", "x64", "WhisperDesk.VadPreview", new string('b', 40),
                fixture.Approval.GetManifestBytes(), fixture.Approval.Entries);
            var secondContext = new VadApplicationSourceTestContext(changed, fixture.AppBase, fixture.ProcessPath, System.Runtime.InteropServices.Architecture.X64);
            var second = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(secondContext, fixture.Destination, null, CancellationToken.None);
            Assert.Equal(VadMaterializationState.Prepared, first.State);
            Assert.Equal(VadMaterializationState.Unavailable, second.State);
            Assert.True(File.Exists(Path.Combine(fixture.Destination, "vad-materialization", "reservation")));
            Assert.Equal(VadCleanupState.Released, (await first.Owner!.CleanupAfterRetirementAsync()).State);
        }
        finally { await EnsureOwnerSettledAsync(first); }
    }

    [Fact]
    public async Task UnknownExistingAreaOccupantIsPreservedWithoutTraversalOrRepair()
    {
        using var fixture = new VadMaterializationFixture();
        var area = Path.Combine(fixture.Destination, "vad-materialization");
        Directory.CreateDirectory(area);
        var unknown = Path.Combine(area, "unknown.bin");
        File.WriteAllBytes(unknown, [2, 4, 6]);

        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, null, CancellationToken.None);
        try
        {
            Assert.Equal(VadMaterializationState.Unavailable, result.State);
            Assert.Null(result.Owner);
            Assert.Equal(new byte[] { 2, 4, 6 }, File.ReadAllBytes(unknown));
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Theory]
    [InlineData("bad-hash")]
    [InlineData("partial-write")]
    public async Task FailedCopyNeverPublishesAndSettlesOwnedCleanup(string failure)
    {
        using var fixture = new VadMaterializationFixture();
        VadMaterializationTestOptions? options = null;
        if (failure == "bad-hash")
        {
            var path = fixture.SourcePath("Runtime/Vad/host/WhisperDesk.VadHost.exe");
            var bytes = File.ReadAllBytes(path); bytes[0] ^= 1; File.WriteAllBytes(path, bytes);
        }
        else options = new VadMaterializationTestOptions(FailAfterWrittenBytes: 5);

        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, options, CancellationToken.None);
        try
        {
            Assert.Equal(VadMaterializationState.Unavailable, result.State);
            Assert.Null(result.Descriptor);
            Assert.NotNull(result.Owner);
            Assert.Equal(VadCleanupState.Released, result.Owner!.CleanupResult.State);
            Assert.False(File.Exists(Path.Combine(fixture.Destination, "vad-materialization", "reservation")));
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task CancellationAfterReservationSettlesAndCleansWithoutLatePublication()
    {
        using var fixture = new VadMaterializationFixture();
        using var cancellation = new CancellationTokenSource();
        var options = new VadMaterializationTestOptions(Checkpoint: checkpoint =>
        {
            if (checkpoint == VadMaterializationCheckpoint.ReservationCreated) cancellation.Cancel();
        });

        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, options, cancellation.Token);
        try
        {
            Assert.Equal(VadMaterializationState.Cancelled, result.State);
            Assert.Null(result.Descriptor);
            Assert.Equal(VadCleanupState.Released, result.Owner!.CleanupResult.State);
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task CleanupRequestedWhilePreparationIsPendingCoalescesAndPreventsPublication()
    {
        using var fixture = new VadMaterializationFixture();
        Task<VadCleanupResult>? cleanup = null;
        var options = new VadMaterializationTestOptions(OwnerCreated: owner => cleanup = owner.CleanupAfterRetirementAsync());

        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, options, CancellationToken.None);

        try
        {
            Assert.NotNull(cleanup);
            Assert.Equal(VadMaterializationState.Unavailable, result.State);
            Assert.Null(result.Descriptor);
            Assert.Equal(VadCleanupState.Released, (await cleanup!).State);
            Assert.Same(cleanup, result.Owner!.CleanupAfterRetirementAsync());
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Theory]
    [InlineData("BeforeManifest")]
    [InlineData("DuringManifest")]
    [InlineData("DuringPayload")]
    [InlineData("BeforeVerification")]
    [InlineData("BeforePublication")]
    public async Task CancellationAtCopyAndPublicationBoundariesNeverEscapesDescriptor(string checkpointName)
    {
        using var fixture = new VadMaterializationFixture();
        using var cancellation = new CancellationTokenSource();
        var stop = Enum.Parse<VadMaterializationCheckpoint>(checkpointName);
        var options = new VadMaterializationTestOptions(Checkpoint: checkpoint => { if (checkpoint == stop) cancellation.Cancel(); });

        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, options, cancellation.Token);
        try
        {
            Assert.Equal(VadMaterializationState.Cancelled, result.State);
            Assert.Null(result.Descriptor);
            Assert.Equal(VadCleanupState.Released, result.Owner!.CleanupResult.State);
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task UnknownAdditionBlocksCleanupAndPreservesReservation()
    {
        using var fixture = new VadMaterializationFixture();
        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, null, CancellationToken.None);
        try
        {
            File.WriteAllBytes(Path.Combine(result.Descriptor!.StageRoot, "unknown.bin"), [1]);
            var cleanup = await result.Owner!.CleanupAfterRetirementAsync();
            Assert.Equal(VadCleanupState.StorageAttention, cleanup.State);
            Assert.True(File.Exists(Path.Combine(fixture.Destination, "vad-materialization", "reservation")));
            Assert.True(File.Exists(Path.Combine(result.Descriptor.StageRoot, "unknown.bin")));
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Theory]
    [InlineData("leaf")]
    [InlineData("root")]
    [InlineData("reservation")]
    public async Task ReplacementAtValidatedDeletionBoundaryCannotRedirectCleanup(string targetKind)
    {
        using var fixture = new VadMaterializationFixture();
        var boundaryReached = false;
        var replacementDenied = false;
        var options = new VadMaterializationTestOptions(CleanupCheckpoint: (checkpoint, path) =>
        {
            var matches = targetKind switch
            {
                "leaf" => checkpoint == VadCleanupCheckpoint.LeafValidated && path.EndsWith("Silero-VAD-LICENSE.txt", StringComparison.Ordinal),
                "root" => checkpoint == VadCleanupCheckpoint.DirectoryValidated && Path.GetFileName(path).StartsWith("copy-", StringComparison.Ordinal),
                _ => checkpoint == VadCleanupCheckpoint.ReservationValidated
            };
            if (!matches || boundaryReached) return;
            boundaryReached = true;
            try
            {
                if (targetKind == "root")
                {
                    Directory.Delete(path, false);
                    Directory.CreateDirectory(path);
                }
                else
                {
                    File.Delete(path);
                    File.WriteAllBytes(path, [7]);
                }
            }
            catch (IOException) { replacementDenied = true; }
        });
        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(
            fixture.Context(), fixture.Destination, options, CancellationToken.None);
        try
        {
            Assert.Equal(VadMaterializationState.Prepared, result.State);
            var cleanup = await result.Owner!.CleanupAfterRetirementAsync();
            Assert.True(boundaryReached);
            Assert.True(replacementDenied);
            Assert.Equal(VadCleanupState.Released, cleanup.State);
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task AreaSiblingBesideCopyBlocksCleanupAndPreservesReservation()
    {
        using var fixture = new VadMaterializationFixture();
        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(
            fixture.Context(), fixture.Destination, null, CancellationToken.None);
        var sibling = Path.Combine(fixture.Destination, "vad-materialization", "unknown-sibling.bin");
        try
        {
            Assert.Equal(VadMaterializationState.Prepared, result.State);
            File.WriteAllBytes(sibling, [5]);

            var cleanup = await result.Owner!.CleanupAfterRetirementAsync();

            Assert.Equal(VadCleanupState.StorageAttention, cleanup.State);
            Assert.True(File.Exists(sibling));
            Assert.True(File.Exists(Path.Combine(fixture.Destination, "vad-materialization", "reservation")));
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task LateAreaSiblingBeforeReservationReleaseBlocksCleanup()
    {
        using var fixture = new VadMaterializationFixture();
        var sibling = Path.Combine(fixture.Destination, "vad-materialization", "late-sibling.bin");
        var options = new VadMaterializationTestOptions(CleanupCheckpoint: (checkpoint, _) =>
        {
            if (checkpoint == VadCleanupCheckpoint.BeforeReservationRelease) File.WriteAllBytes(sibling, [6]);
        });
        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(
            fixture.Context(), fixture.Destination, options, CancellationToken.None);
        try
        {
            Assert.Equal(VadMaterializationState.Prepared, result.State);
            var cleanup = await result.Owner!.CleanupAfterRetirementAsync();
            Assert.Equal(VadCleanupState.StorageAttention, cleanup.State);
            Assert.True(File.Exists(sibling));
            Assert.True(File.Exists(Path.Combine(fixture.Destination, "vad-materialization", "reservation")));
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task PartialReservationOnlySetupRejectsUnknownAreaSibling()
    {
        using var fixture = new VadMaterializationFixture();
        using var cancellation = new CancellationTokenSource();
        var sibling = Path.Combine(fixture.Destination, "vad-materialization", "partial-sibling.bin");
        var options = new VadMaterializationTestOptions(OwnerCreated: _ =>
        {
            File.WriteAllBytes(sibling, [8]);
            cancellation.Cancel();
        });

        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(
            fixture.Context(), fixture.Destination, options, cancellation.Token);
        try
        {
            Assert.Equal(VadMaterializationState.StorageAttention, result.State);
            Assert.Null(result.Descriptor);
            Assert.Equal(VadCleanupState.StorageAttention, result.Owner!.CleanupResult.State);
            Assert.True(File.Exists(sibling));
            Assert.True(File.Exists(Path.Combine(fixture.Destination, "vad-materialization", "reservation")));
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task IndeterminateLeafOpenPreservesSlotInsteadOfClaimingAbsence()
    {
        using var fixture = new VadMaterializationFixture();
        var options = new VadMaterializationTestOptions(CleanupOpenError: (path, directory) =>
            !directory && path.EndsWith("Silero-VAD-LICENSE.txt", StringComparison.Ordinal) ? 5 : null);
        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(
            fixture.Context(), fixture.Destination, options, CancellationToken.None);
        try
        {
            Assert.Equal(VadMaterializationState.Prepared, result.State);
            var cleanup = await result.Owner!.CleanupAfterRetirementAsync();
            Assert.Equal(VadCleanupState.StorageAttention, cleanup.State);
            Assert.True(File.Exists(Path.Combine(fixture.Destination, "vad-materialization", "reservation")));
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Theory]
    [InlineData("DirectoryBeforeRegistration")]
    [InlineData("FileBeforeRegistration")]
    public async Task CreationFollowedByRegistrationFailureRetainsBlockedOwner(string faultName)
    {
        using var fixture = new VadMaterializationFixture();
        var fault = Enum.Parse<VadCreationFault>(faultName);
        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(
            fixture.Context(), fixture.Destination, new VadMaterializationTestOptions(CreationFault: fault), CancellationToken.None);
        try
        {
            Assert.Equal(VadMaterializationState.StorageAttention, result.State);
            Assert.Null(result.Descriptor);
            Assert.NotNull(result.Owner);
            Assert.Equal(VadCleanupState.StorageAttention, result.Owner!.CleanupResult.State);
            Assert.True(File.Exists(Path.Combine(fixture.Destination, "vad-materialization", "reservation")));
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task CancellationWhileRealDestinationVerificationIsPendingSettlesCleanup()
    {
        using var fixture = VadMaterializationFixture.CreateLargeSyntheticClosure(8 * 1024 * 1024);
        using var cancellation = new CancellationTokenSource();
        var observedPending = false;
        Task? verificationTask = null;
        var options = new VadMaterializationTestOptions(VerificationInFlight: verification =>
        {
            verificationTask = verification;
            observedPending = !verification.IsCompleted;
            if (observedPending) cancellation.Cancel();
        });

        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(
            fixture.Context(), fixture.Destination, options, cancellation.Token);
        try
        {
            Assert.True(observedPending);
            Assert.NotNull(verificationTask);
            Assert.True(verificationTask!.IsCanceled);
            Assert.Equal(VadMaterializationState.Cancelled, result.State);
            Assert.Null(result.Descriptor);
            Assert.Equal(VadCleanupState.Released, result.Owner!.CleanupResult.State);
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task ClosedValidPrivateCrashReservationBlocksWithoutMutation()
    {
        using var fixture = new VadMaterializationFixture();
        var reservation = fixture.CreatePrivateCrashLeftReservation();
        var before = File.ReadAllBytes(reservation);

        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(
            fixture.Context(), fixture.Destination, null, CancellationToken.None);
        try
        {
            Assert.Equal(VadMaterializationState.Unavailable, result.State);
            Assert.Null(result.Owner);
            Assert.Equal(before, File.ReadAllBytes(reservation));
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task PermissiveAreaCreatedWithBadSecurityCannotPublish()
    {
        using var fixture = new VadMaterializationFixture();
        var area = fixture.CreatePermissiveMaterializationArea();

        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(
            fixture.Context(), fixture.Destination, null, CancellationToken.None);
        try
        {
            Assert.Equal(VadMaterializationState.Unavailable, result.State);
            Assert.Null(result.Descriptor);
            Assert.Empty(Directory.GetFileSystemEntries(area));
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task MissingExactLeafIsReconciledUnderVerifiedOwnedParent()
    {
        using var fixture = new VadMaterializationFixture();
        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, null, CancellationToken.None);
        try
        {
            File.Delete(Path.Combine(result.Descriptor!.StageRoot, "Runtime", "Vad", "notices", "Silero-VAD-LICENSE.txt"));
            var cleanup = await result.Owner!.CleanupAfterRetirementAsync();
            Assert.Equal(VadCleanupState.Released, cleanup.State);
        }
        finally { await EnsureOwnerSettledAsync(result); }
    }

    [Theory]
    [InlineData("changed-identity")]
    [InlineData("held-open")]
    public async Task ChangedOrSharingDeniedLeafPreservesBlockedSlot(string mutation)
    {
        using var fixture = new VadMaterializationFixture();
        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, null, CancellationToken.None);
        var leaf = result.Descriptor is null ? string.Empty : Path.Combine(result.Descriptor.StageRoot, "Runtime", "Vad", "notices", "Silero-VAD-LICENSE.txt");
        FileStream? held = null;
        try
        {
            Assert.Equal(VadMaterializationState.Prepared, result.State);
            if (mutation == "changed-identity")
            {
                var bytes = File.ReadAllBytes(leaf); File.Delete(leaf); File.WriteAllBytes(leaf, bytes);
            }
            else held = File.Open(leaf, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var cleanup = await result.Owner!.CleanupAfterRetirementAsync();
            Assert.Equal(VadCleanupState.StorageAttention, cleanup.State);
            Assert.True(File.Exists(Path.Combine(fixture.Destination, "vad-materialization", "reservation")));
        }
        finally { held?.Dispose(); await EnsureOwnerSettledAsync(result); }
    }

    [Fact]
    public async Task ActualApprovedClosureMaterializesLeasesAndCleansWithoutHostLaunch()
    {
        using var fixture = VadMaterializationFixture.CreateActualApprovedClosure();
        var before = new DriveInfo(Path.GetPathRoot(fixture.Destination)!).AvailableFreeSpace;
        var timer = Stopwatch.StartNew();
        VadMaterializationResult? result = null;
        try
        {
            result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(fixture.Context(), fixture.Destination, null, CancellationToken.None);
            timer.Stop();
            Assert.Equal(VadMaterializationState.Prepared, result.State);
            Assert.NotNull(result.Descriptor);
            Assert.NotNull(result.Owner);
            using (var lease = new VadRuntimeLease(result.Descriptor!)) await lease.VerifyAsync(CancellationToken.None);
            var after = new DriveInfo(Path.GetPathRoot(fixture.Destination)!).AvailableFreeSpace;
            var cleanup = await result.Owner!.CleanupAfterRetirementAsync();
            File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("WHISPERDESK_E3V2_SCRATCH")!, "actual-closure-observation-final.txt"),
                $"state={result.State}\ncontentBytes={result.ContentBytes}\nelapsedMs={timer.ElapsedMilliseconds}\navailableBefore={before}\navailableAfterMaterialization={after}\ncleanup={cleanup.State}\n");

            Assert.Equal(101283578, result.ContentBytes);
            Assert.Equal(VadCleanupState.Released, cleanup.State);
        }
        finally { if (result is not null) await EnsureOwnerSettledAsync(result); }
    }

    private static async Task EnsureOwnerSettledAsync(VadMaterializationResult result)
    {
        if (result.Owner is { } owner && owner.CleanupResult.State == VadCleanupState.NotRequested)
            _ = await owner.CleanupAfterRetirementAsync();
    }
}
