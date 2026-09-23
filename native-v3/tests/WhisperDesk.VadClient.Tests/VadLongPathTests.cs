using System.Runtime.Versioning;
using System.Security.AccessControl;
using WhisperDesk.Core;

namespace WhisperDesk.VadClient.Tests;

[SupportedOSPlatform("windows")]
public sealed class VadLongPathTests
{
    [Fact]
    public void CanonicalLocalPathConvertsToExtendedNativeRepresentation()
    {
        var canonical = Path.Combine(Path.GetPathRoot(Path.GetFullPath("."))!, "valid-用户", "payload.bin");

        var native = VadNativePath.ForIo(canonical);

        Assert.Equal(@"\\?\" + canonical, native);
    }

    [Theory]
    [MemberData(nameof(RejectedNativeInputs))]
    public void MalformedOrUnrepresentableNativeInputIsRejected(string path)
    {
        Assert.Throws<IOException>(() => VadNativePath.ForIo(path));
    }

    [Fact]
    public void GeneratedSuffixBeyondExtendedBufferIsRejectedBeforeIo()
    {
        var root = Path.GetPathRoot(Path.GetFullPath("."))!;
        var admittedParent = BuildCanonicalLength(root, 32750);

        Assert.Equal(32750, admittedParent.Length);
        Assert.StartsWith(@"\\?\", VadNativePath.ForIo(admittedParent), StringComparison.Ordinal);
        Assert.Throws<IOException>(() => VadNativePath.ForIo(Path.Combine(admittedParent, "vad-materialization")));
    }

    [Fact]
    public void OrdinaryAndExtendedLeaseSeamsRetainCanonicalDriveAncestorIdentity()
    {
        using var fixture = new VadMaterializationFixture();
        using var ordinary = CaptureDirectoryLease.Acquire(fixture.Destination);
        using var extended = CaptureDirectoryLease.AcquireValidatedExtendedPath(fixture.Destination);

        Assert.Equal(fixture.Destination, ordinary.Directory.FinalPath, ignoreCase: true);
        Assert.Equal(ordinary.Directory, extended.Directory);
        Assert.DoesNotContain(@"\\?\", extended.Directory.FinalPath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LongSourceAndDestinationMaterializeVerifyAndReleaseExactly()
    {
        using var fixture = VadMaterializationFixture.CreateLongPathSyntheticClosure();
        const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;
        var beforeSecurity = FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(Native(fixture.Destination)), sections)
            .GetSecurityDescriptorBinaryForm();
        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(
            fixture.Context(), fixture.Destination, null, CancellationToken.None);
        try
        {
            Assert.True(fixture.Destination.Length > 260, $"destination={fixture.Destination.Length}");
            Assert.True(fixture.Approval.Entries.Max(entry => fixture.SourcePath(entry.RelativePath).Length) > 260);
            Assert.Equal(VadMaterializationState.Prepared, result.State);
            Assert.NotNull(result.Descriptor);
            Assert.DoesNotContain(@"\\?\", result.Descriptor!.StageRoot, StringComparison.Ordinal);
            var longestTarget = fixture.Approval.Entries.Max(entry =>
                Path.Combine(result.Descriptor.StageRoot, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)).Length);
            Assert.True(longestTarget > 260, $"target={longestTarget}");

            using (var lease = new VadRuntimeLease(result.Descriptor))
            {
                await lease.VerifyAsync(CancellationToken.None);
                lease.Recheck();
            }

            Assert.Equal(VadCleanupState.Released, (await result.Owner!.CleanupAfterRetirementAsync()).State);
            Assert.Empty(Directory.EnumerateFileSystemEntries(Native(Path.Combine(fixture.Destination, "vad-materialization"))));
            var afterSecurity = FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(Native(fixture.Destination)), sections)
                .GetSecurityDescriptorBinaryForm();
            Assert.Equal(beforeSecurity, afterSecurity);
        }
        finally { await SettleAsync(result); }
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("cancellation")]
    public async Task LongPathFailureAndCancellationAwaitReleasedCleanup(string outcome)
    {
        using var fixture = VadMaterializationFixture.CreateLongPathSyntheticClosure();
        using var cancellation = new CancellationTokenSource();
        var options = outcome == "failure"
            ? new VadMaterializationTestOptions(FailAfterWrittenBytes: 1)
            : new VadMaterializationTestOptions(Checkpoint: checkpoint =>
            {
                if (checkpoint == VadMaterializationCheckpoint.DuringPayload) cancellation.Cancel();
            });

        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(
            fixture.Context(), fixture.Destination, options, cancellation.Token);
        try
        {
            Assert.Equal(outcome == "failure" ? VadMaterializationState.Unavailable : VadMaterializationState.Cancelled, result.State);
            Assert.NotNull(result.Owner);
            Assert.Equal(VadCleanupState.Released, result.Owner!.CleanupResult.State);
            Assert.Empty(Directory.EnumerateFileSystemEntries(Native(Path.Combine(fixture.Destination, "vad-materialization"))));
        }
        finally { await SettleAsync(result); }
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("changed-identity")]
    public async Task LongPathUnknownOrChangedEntryRetainsStorageAttention(string mutation)
    {
        using var fixture = VadMaterializationFixture.CreateLongPathSyntheticClosure();
        var result = await VadPrivateMaterializer.PrepareInjectedTestOnlyAsync(
            fixture.Context(), fixture.Destination, null, CancellationToken.None);
        try
        {
            Assert.Equal(VadMaterializationState.Prepared, result.State);
            var retained = mutation == "unknown"
                ? Path.Combine(result.Descriptor!.StageRoot, "unknown.bin")
                : Path.Combine(result.Descriptor!.StageRoot, "Runtime", "Vad", "notices", "Silero-VAD-LICENSE.txt");
            if (mutation == "unknown")
            {
                File.WriteAllBytes(Native(retained), [9]);
            }
            else
            {
                var bytes = File.ReadAllBytes(Native(retained));
                File.Delete(Native(retained));
                File.WriteAllBytes(Native(retained + ".original"), bytes);
                File.WriteAllBytes(Native(retained), [9]);
            }

            Assert.Equal(VadCleanupState.StorageAttention, (await result.Owner!.CleanupAfterRetirementAsync()).State);
            Assert.True(File.Exists(Native(retained)));
            Assert.True(File.Exists(Native(Path.Combine(fixture.Destination, "vad-materialization", "reservation"))));
        }
        finally { await SettleAsync(result); }
    }

    private static string Native(string path) => @"\\?\" + path;

    public static IEnumerable<object[]> RejectedNativeInputs()
    {
        var root = Path.GetPathRoot(Path.GetFullPath("."))!;
        yield return ["relative\\payload.bin"];
        yield return [@"\\server\share\payload.bin"];
        yield return [@"\\?\C:\payload.bin"];
        yield return [Path.Combine(root, "parent", "..", "payload.bin")];
        yield return [root + "trailing.\\payload.bin"];
        yield return [root + "trailing \\payload.bin"];
        yield return [root + "CON\\payload.bin"];
        yield return [root + "payload.bin:stream"];
        yield return [root + "forward/slash.bin"];
        yield return [root + new string('x', 256) + "\\payload.bin"];
        yield return [BuildOverlongCanonical(root)];
    }

    private static string BuildOverlongCanonical(string root)
    {
        var path = root;
        while (path.Length <= 32762) path = Path.Combine(path, new string('x', 255));
        return path;
    }

    private static string BuildCanonicalLength(string root, int length)
    {
        var path = root;
        while (length - path.Length - 1 > 255) path = Path.Combine(path, new string('x', 255));
        var remainder = length - path.Length - 1;
        return remainder == 0 ? path : Path.Combine(path, new string('x', remainder));
    }

    private static async Task SettleAsync(VadMaterializationResult result)
    {
        if (result.Owner is { } owner && owner.CleanupResult.State == VadCleanupState.NotRequested)
            await owner.CleanupUnpublishedAsync();
    }
}
