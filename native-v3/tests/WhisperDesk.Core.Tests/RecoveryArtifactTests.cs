using WhisperDesk.Core;
using Microsoft.Data.Sqlite;

namespace WhisperDesk.Core.Tests;

[Collection("RecoverySerial")]
public sealed class RecoveryArtifactTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task WavLengthAndHeaderVariantsAreNeverReadOrDeleted(int variant)
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        var selection = session.Descriptor!.Selection;
        await session.DisposeAsync();
        var bytes = await File.ReadAllBytesAsync(capture.Artifact.Path);
        bytes = variant switch
        {
            0 => bytes[..^1],
            1 => [.. bytes, 0],
            2 => bytes.Select((value, index) => index == 4 ? (byte)(value ^ 1) : value).ToArray(),
            _ => bytes.Select((value, index) => index == 22 ? (byte)2 : value).ToArray(),
        };
        await File.WriteAllBytesAsync(capture.Artifact.Path, bytes);

        var opened = await fixture.Service.OpenSelectedAsync(selection);
        Assert.Equal(RecoveryResultCode.Success, opened.Code);
        await using var owner = opened.Session!;
        Assert.Equal(RecoveryResultCode.UnavailableArtifact, (await owner.OpenReadAsync()).Code);
        Assert.Equal(RecoveryResultCode.CleanupPending, (await owner.DiscardAsync()).Code);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(capture.Artifact.Path));
    }

    [Fact]
    public async Task NonzeroRecoveryLockOccupantRefusesOwnershipWithoutTruncation()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateLiveOwnerAsync();
        await using var owner = session;
        var lockPath = Path.Combine(fixture.Paths.Data, "native-v3-recovery.lock");
        var sentinel = new byte[] { 7, 8, 9 };
        await File.WriteAllBytesAsync(lockPath, sentinel);

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, (await owner.RegisterCompleteAsync()).Code);
        Assert.Equal(sentinel, await File.ReadAllBytesAsync(lockPath));
        Assert.True(File.Exists(capture.Artifact.Path));
        Assert.Empty((await fixture.Service.ListAsync()).Items);
    }

    [Fact]
    public async Task AliasedRecoveryLockRefusesOwnershipAndPreservesBothNames()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateLiveOwnerAsync();
        await using var owner = session;
        var lockPath = Path.Combine(fixture.Paths.Data, "native-v3-recovery.lock");
        var alias = Path.Combine(fixture.Paths.Data, "recovery-lock-alias");
        await File.WriteAllBytesAsync(lockPath, []);
        Assert.True(CreateHardLink(alias, lockPath, IntPtr.Zero));

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, (await owner.RegisterCompleteAsync()).Code);
        Assert.True(File.Exists(lockPath));
        Assert.True(File.Exists(alias));
        Assert.True(File.Exists(capture.Artifact.Path));
    }

    [Fact]
    public async Task DirectoryAtRecoveryLockPathReturnsFixedUnavailableAndPreservesAudio()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateLiveOwnerAsync();
        await using var owner = session;
        var lockPath = Path.Combine(fixture.Paths.Data, "native-v3-recovery.lock");
        Directory.CreateDirectory(lockPath);

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, (await owner.RegisterCompleteAsync()).Code);
        Assert.True(Directory.Exists(lockPath));
        Assert.True(File.Exists(capture.Artifact.Path));
    }

    [Fact]
    public async Task ReparseRecoveryLockRefusesOwnershipWithoutFollowingTargetAndReleasesClaim()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateLiveOwnerAsync();
        await using var owner = session;
        var lockPath = Path.Combine(fixture.Paths.Data, "native-v3-recovery.lock");
        var target = Path.Combine(fixture.Root, "owned-reparse-lock-target");
        var sentinel = new byte[] { 11, 12, 13 };
        await File.WriteAllBytesAsync(target, sentinel);
        File.CreateSymbolicLink(lockPath, target);
        Assert.True(File.GetAttributes(lockPath).HasFlag(FileAttributes.ReparsePoint));

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, (await owner.RegisterCompleteAsync()).Code);
        Assert.Equal(sentinel, await File.ReadAllBytesAsync(target));
        Assert.True(File.Exists(capture.Artifact.Path));
        Assert.Empty((await fixture.Service.ListAsync()).Items);

        File.Delete(lockPath);
        Assert.Equal(RecoveryResultCode.Success, (await owner.RegisterCompleteAsync()).Code);
        Assert.Single((await fixture.Service.ListAsync()).Items);
    }

    [Fact]
    public async Task DigestMismatchWithSameHeaderAndLengthIsRejectedAndPreserved()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, capture) = await fixture.CreateRegisteredAsync();
        var selection = owner.Descriptor!.Selection;
        await owner.DisposeAsync();
        var bytes = await File.ReadAllBytesAsync(capture.Artifact.Path);
        bytes[44] ^= 0x7f;
        await File.WriteAllBytesAsync(capture.Artifact.Path, bytes);

        var opened = await fixture.Service.OpenSelectedAsync(selection);

        Assert.Equal(RecoveryResultCode.Success, opened.Code);
        Assert.Equal(RecoveryResultCode.UnavailableArtifact, (await opened.Session!.OpenReadAsync()).Code);
        Assert.Equal(RecoveryResultCode.CleanupPending, (await opened.Session.DiscardAsync()).Code);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(capture.Artifact.Path));
        Assert.Equal(RecoveryState.DiscardRequested, Assert.Single((await fixture.Service.ListAsync()).Items).State);
        await opened.Session.DisposeAsync();
    }

    [Fact]
    public async Task PendingAbsenceCannotBeReadButExplicitDiscardAuthorizesVerifiedAbsentRemoval()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, capture) = await fixture.CreateRegisteredAsync();
        var selection = owner.Descriptor!.Selection;
        await owner.DisposeAsync();
        File.Delete(capture.Artifact.Path);

        var opened = await fixture.Service.OpenSelectedAsync(selection);

        Assert.Equal(RecoveryResultCode.Success, opened.Code);
        Assert.Equal(RecoveryResultCode.UnavailableArtifact, (await opened.Session!.OpenReadAsync()).Code);
        var discarded = await opened.Session.DiscardAsync();
        Assert.Equal(RecoveryResultCode.Success, discarded.Code);
        Assert.True(discarded.CleanupCompleted);
        Assert.Empty((await fixture.Service.ListAsync()).Items);
        await opened.Session.DisposeAsync();
    }

    [Fact]
    public async Task ExclusiveSharingBlockPreservesPendingAudioAndMetadata()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, capture) = await fixture.CreateRegisteredAsync();
        var selection = owner.Descriptor!.Selection;
        await owner.DisposeAsync();
        using var blocker = new FileStream(capture.Artifact.Path, FileMode.Open, FileAccess.Read, FileShare.None);

        var opened = await fixture.Service.OpenSelectedAsync(selection);

        Assert.Equal(RecoveryResultCode.Success, opened.Code);
        Assert.Equal(RecoveryResultCode.UnavailableArtifact, (await opened.Session!.OpenReadAsync()).Code);
        Assert.True(File.Exists(capture.Artifact.Path));
        Assert.Equal(RecoveryState.Pending, Assert.Single((await fixture.Service.ListAsync()).Items).State);
        await opened.Session.DisposeAsync();
    }

    [Fact]
    public async Task ReplacementAtRegisteredLeafIsNeverReadOrDeleted()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, capture) = await fixture.CreateRegisteredAsync();
        var selection = owner.Descriptor!.Selection;
        await owner.DisposeAsync();
        File.Delete(capture.Artifact.Path);
        var replacement = Enumerable.Repeat((byte)0x5a, 52).ToArray();
        await File.WriteAllBytesAsync(capture.Artifact.Path, replacement);

        var opened = await fixture.Service.OpenSelectedAsync(selection);
        Assert.Equal(RecoveryResultCode.Success, opened.Code);
        var read = await opened.Session!.OpenReadAsync();
        Assert.Equal(RecoveryResultCode.UnavailableArtifact, read.Code);
        var cleanup = await opened.Session.DiscardAsync();
        Assert.Equal(RecoveryResultCode.CleanupPending, cleanup.Code);
        Assert.Equal(replacement, await File.ReadAllBytesAsync(capture.Artifact.Path));
        Assert.Equal(RecoveryState.DiscardRequested, Assert.Single((await fixture.Service.ListAsync()).Items).State);
        await opened.Session.DisposeAsync();
    }

    [Fact]
    public async Task ReparseArtifactLeafIsInspectedWithoutFollowingTargetAndClaimIsReleased()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        var selection = session.Descriptor!.Selection;
        await session.DisposeAsync();
        var target = Path.Combine(fixture.Root, "owned-reparse-audio-target.wav");
        var bytes = await File.ReadAllBytesAsync(capture.Artifact.Path);
        var sentinelPath = Path.Combine(fixture.Root, "artifact-reparse-sentinel");
        await File.WriteAllBytesAsync(sentinelPath, [21, 22, 23]);
        File.Move(capture.Artifact.Path, target);
        File.CreateSymbolicLink(capture.Artifact.Path, target);
        Assert.True(File.GetAttributes(capture.Artifact.Path).HasFlag(FileAttributes.ReparsePoint));

        var opened = await fixture.Service.OpenSelectedAsync(selection);
        Assert.Equal(RecoveryResultCode.Success, opened.Code);
        await using (var owner = opened.Session!)
        {
            Assert.Equal(RecoveryResultCode.UnavailableArtifact, (await owner.OpenReadAsync()).Code);
            Assert.Equal(RecoveryResultCode.CleanupPending, (await owner.DiscardAsync()).Code);
        }

        Assert.Equal(bytes, await File.ReadAllBytesAsync(target));
        Assert.Equal(new byte[] { 21, 22, 23 }, await File.ReadAllBytesAsync(sentinelPath));
        Assert.Equal(RecoveryState.DiscardRequested, Assert.Single((await fixture.Service.ListAsync()).Items).State);
        File.Delete(capture.Artifact.Path);
        File.Move(target, capture.Artifact.Path);
        var current = Assert.IsType<RecoverySelection>(Assert.Single((await fixture.Service.ListAsync()).Items).Selection);
        var reopened = await fixture.Service.OpenSelectedAsync(current);
        Assert.Equal(RecoveryResultCode.Success, reopened.Code);
        await using var replacementOwner = reopened.Session!;
        Assert.Equal(RecoveryResultCode.Success, (await replacementOwner.CompleteCleanupAsync()).Code);
        Assert.Empty((await fixture.Service.ListAsync()).Items);
    }

    [Fact]
    public async Task AuthorizedOwnerPreventsSessionsRenameUntilClaimIsReleased()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        var selection = session.Descriptor!.Selection;
        await session.DisposeAsync();
        var bytes = await File.ReadAllBytesAsync(capture.Artifact.Path);
        var sentinelPath = Path.Combine(fixture.Root, "parent-error-sentinel");
        var sentinel = new byte[] { 31, 32, 33 };
        await File.WriteAllBytesAsync(sentinelPath, sentinel);
        var opened = await fixture.Service.OpenSelectedAsync(selection);
        await using var owner = opened.Session ?? throw new InvalidOperationException("Expected the selected recovery owner.");
        Assert.Equal(RecoveryResultCode.Success, opened.Code);
        var movedParent = fixture.Paths.Sessions + ".owned-parent";
        Assert.False(Directory.Exists(movedParent));
        Assert.False(File.Exists(movedParent));
        CaptureHandleIdentity before;
        using (var inspection = CaptureDirectoryLease.Acquire(fixture.Paths.Sessions)) before = inspection.Directory;

        try
        {
            using (var blocker = new FileStream(capture.Artifact.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.Equal(RecoveryResultCode.CleanupPending, (await owner.DiscardAsync()).Code);
            var error = Assert.Throws<IOException>(() => Directory.Move(fixture.Paths.Sessions, movedParent));
            Assert.Equal(32, error.HResult & 0xffff);
            Assert.True(Directory.Exists(fixture.Paths.Sessions));
            Assert.False(Directory.Exists(movedParent));
            using var inspection = CaptureDirectoryLease.Acquire(fixture.Paths.Sessions);
            Assert.Equal(before.VolumeSerialNumber, inspection.Directory.VolumeSerialNumber);
            Assert.Equal(before.FileIndex, inspection.Directory.FileIndex);
            Assert.Equal(before.FinalPath, inspection.Directory.FinalPath, ignoreCase: true);
            Assert.Equal(1L, await PendingCountAsync(fixture));
            Assert.Equal(RecoveryState.DiscardRequested, Assert.Single((await fixture.Service.ListAsync()).Items).State);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(capture.Artifact.Path));
            Assert.Equal(sentinel, await File.ReadAllBytesAsync(sentinelPath));
        }
        finally { await owner.DisposeAsync(); }

        var moved = false;
        try
        {
            Directory.Move(fixture.Paths.Sessions, movedParent);
            moved = true;
            Assert.True(Directory.Exists(movedParent));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(movedParent, Path.GetFileName(capture.Artifact.Path))));
        }
        finally
        {
            if (moved) Directory.Move(movedParent, fixture.Paths.Sessions);
        }

        var current = Assert.IsType<RecoverySelection>(Assert.Single((await fixture.Service.ListAsync()).Items).Selection);
        var reopened = await fixture.Service.OpenSelectedAsync(current);
        await using var replacementOwner = reopened.Session ?? throw new InvalidOperationException("Expected the restored recovery owner.");
        Assert.Equal(RecoveryResultCode.Success, reopened.Code);
        Assert.Equal(RecoveryResultCode.Success, (await replacementOwner.CompleteCleanupAsync()).Code);
        Assert.Empty((await fixture.Service.ListAsync()).Items);
        Assert.Equal(sentinel, await File.ReadAllBytesAsync(sentinelPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrFileAtSessionsParentRefusesBeforeOwnershipAndReacquiresAfterRestore(bool installFileAtParent)
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (session, capture) = await fixture.CreateRegisteredAsync();
        var selection = session.Descriptor!.Selection;
        await session.DisposeAsync();
        var bytes = await File.ReadAllBytesAsync(capture.Artifact.Path);
        var sentinelPath = Path.Combine(fixture.Root, "preacquisition-parent-sentinel");
        var sentinel = new byte[] { 51, 52, 53 };
        await File.WriteAllBytesAsync(sentinelPath, sentinel);
        var movedParent = fixture.Paths.Sessions + ".owned-preacquisition-parent";
        Assert.False(Directory.Exists(movedParent));
        Assert.False(File.Exists(movedParent));
        var moved = false;

        try
        {
            Directory.Move(fixture.Paths.Sessions, movedParent);
            moved = true;
            if (installFileAtParent) await File.WriteAllBytesAsync(fixture.Paths.Sessions, [61]);

            var refused = await fixture.Service.OpenSelectedAsync(selection);

            Assert.Equal(RecoveryResultCode.UnavailableMetadata, refused.Code);
            Assert.Null(refused.Session);
            Assert.Equal(1L, await PendingCountAsync(fixture));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(movedParent, Path.GetFileName(capture.Artifact.Path))));
            Assert.Equal(sentinel, await File.ReadAllBytesAsync(sentinelPath));
        }
        finally
        {
            if (installFileAtParent && File.Exists(fixture.Paths.Sessions)) File.Delete(fixture.Paths.Sessions);
            if (moved) Directory.Move(movedParent, fixture.Paths.Sessions);
        }

        var reopened = await fixture.Service.OpenSelectedAsync(selection);
        Assert.Equal(RecoveryResultCode.Success, reopened.Code);
        await using var owner = reopened.Session!;
        Assert.Equal(RecoveryResultCode.Success, (await owner.DiscardAsync()).Code);
        Assert.Empty((await fixture.Service.ListAsync()).Items);
        Assert.Equal(sentinel, await File.ReadAllBytesAsync(sentinelPath));
    }

    [Fact]
    public async Task HardlinkAndMalformedHeaderAreRejectedWithoutReadingOrDeletingEitherName()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, capture) = await fixture.CreateRegisteredAsync();
        var selection = owner.Descriptor!.Selection;
        await owner.DisposeAsync();
        var alias = Path.Combine(fixture.Paths.Sessions, "alias.wav");
        Assert.True(CreateHardLink(alias, capture.Artifact.Path, IntPtr.Zero));

        var opened = await fixture.Service.OpenSelectedAsync(selection);
        Assert.Equal(RecoveryResultCode.Success, opened.Code);
        Assert.Equal(RecoveryResultCode.UnavailableArtifact, (await opened.Session!.OpenReadAsync()).Code);
        await opened.Session.DisposeAsync();
        Assert.True(File.Exists(alias));
        Assert.True(File.Exists(capture.Artifact.Path));
        File.Delete(alias);

        var bytes = await File.ReadAllBytesAsync(capture.Artifact.Path);
        bytes[0] = (byte)'X';
        await File.WriteAllBytesAsync(capture.Artifact.Path, bytes);
        opened = await fixture.Service.OpenSelectedAsync(selection);
        Assert.Equal(RecoveryResultCode.Success, opened.Code);
        Assert.Equal(RecoveryResultCode.UnavailableArtifact, (await opened.Session!.OpenReadAsync()).Code);
        Assert.Equal(RecoveryResultCode.CleanupPending, (await opened.Session.DiscardAsync()).Code);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(capture.Artifact.Path));
        await opened.Session.DisposeAsync();
    }

    [Fact]
    public async Task CopiedDatabaseAndAudioCannotTransferRecoveryAuthorityToAnotherRoot()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, capture) = await fixture.CreateRegisteredAsync();
        var selection = owner.Descriptor!.Selection;
        var leaf = Path.GetFileName(capture.Artifact.Path);
        await owner.DisposeAsync();

        var copiedRoot = Path.Combine(Path.GetTempPath(), "WhisperDeskRecoveryCopy", Guid.NewGuid().ToString("N"));
        try
        {
            var copiedPaths = new AppPaths(copiedRoot);
            copiedPaths.EnsureCreated();
            File.Copy(fixture.Paths.Database, copiedPaths.Database);
            File.Copy(capture.Artifact.Path, Path.Combine(copiedPaths.Sessions, leaf));
            var copiedStore = new NativeStore(copiedPaths);
            await copiedStore.InitializeAsync();

            var result = await new RecoveryService(copiedStore, copiedPaths).OpenSelectedAsync(selection);

            Assert.Equal(RecoveryResultCode.UnavailableMetadata, result.Code);
            Assert.Null(result.Session);
            Assert.True(File.Exists(Path.Combine(copiedPaths.Sessions, leaf)));
        }
        finally { try { Directory.Delete(copiedRoot, true); } catch { } }
    }

    [Fact]
    public async Task ReplacedDatabaseAtSamePathCannotAdoptOrDeleteOriginalAudio()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, capture) = await fixture.CreateRegisteredAsync();
        var selection = owner.Descriptor!.Selection;
        await owner.DisposeAsync();
        SqliteConnection.ClearAllPools();
        var originalDatabase = fixture.Paths.Database + ".original";
        File.Move(fixture.Paths.Database, originalDatabase);
        File.Copy(originalDatabase, fixture.Paths.Database);

        var result = await fixture.Service.OpenSelectedAsync(selection);

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, result.Code);
        Assert.Null(result.Session);
        Assert.True(File.Exists(capture.Artifact.Path));
    }

    [Fact]
    public async Task SameAudioMovedUnderReplacementSessionsDirectoryCannotBeRebound()
    {
        await using var fixture = await RecoveryTestFixture.CreateAsync();
        var (owner, capture) = await fixture.CreateRegisteredAsync();
        var selection = owner.Descriptor!.Selection;
        await owner.DisposeAsync();
        var originalSessions = fixture.Paths.Sessions + ".original";
        Directory.Move(fixture.Paths.Sessions, originalSessions);
        Directory.CreateDirectory(fixture.Paths.Sessions);
        var oldAudio = Path.Combine(originalSessions, Path.GetFileName(capture.Artifact.Path));
        var movedAudio = Path.Combine(fixture.Paths.Sessions, Path.GetFileName(capture.Artifact.Path));
        File.Move(oldAudio, movedAudio);

        var result = await fixture.Service.OpenSelectedAsync(selection);

        Assert.Equal(RecoveryResultCode.UnavailableMetadata, result.Code);
        Assert.Null(result.Session);
        Assert.True(File.Exists(movedAudio));
        Assert.False(File.Exists(oldAudio));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);

    private static async Task<long> PendingCountAsync(RecoveryTestFixture fixture)
    {
        await using var connection = new SqliteConnection($"Data Source={fixture.Paths.Database};Mode=ReadOnly;Pooling=False");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM pending_recordings";
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
