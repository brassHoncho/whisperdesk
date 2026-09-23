using WhisperDesk.Windows;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class ResidentInstanceIdentityTests
{
    [Fact]
    public void DefaultAndExplicitCaseSeparatorDotAliasesResolveOneKey()
    {
        var root = IsolatedPath("normal-root");
        var defaultIdentity = Resolve(["WhisperDesk.exe"], root);
        var explicitAlias = Resolve(
            ["WhisperDesk.exe", "--data-root", root.ToUpperInvariant() + Path.DirectorySeparatorChar + "."], root);

        Assert.True(defaultIdentity.Accepted);
        Assert.True(explicitAlias.Accepted);
        Assert.Equal(defaultIdentity.InstanceKey, explicitAlias.InstanceKey);
    }

    [Fact]
    public void SeparateRootsHaveSeparateOwnershipKeys()
    {
        var defaultRoot = IsolatedPath("normal-root");
        var first = Resolve(["WhisperDesk.exe", "--data-root", IsolatedPath("one")], defaultRoot);
        var second = Resolve(["WhisperDesk.exe", "--data-root", IsolatedPath("two")], defaultRoot);

        Assert.True(first.Accepted);
        Assert.True(second.Accepted);
        Assert.NotEqual(first.InstanceKey, second.InstanceKey);
    }

    [Fact]
    public void OrdinaryInsertionAndVadProfilesShareOneRootIdentity()
    {
        var defaultRoot = IsolatedPath("normal-root");
        var shared = IsolatedPath("engineering-root");
        var ordinary = Resolve(["WhisperDesk.exe", "--data-root", shared], defaultRoot);
        var insertion = Resolve(
            ["WhisperDesk.exe", "--insertion-engineering-preview", "--data-root", shared],
            defaultRoot, insertionCapable: true);
        var vad = Resolve(
            ["WhisperDesk.exe", "--vad-engineering-preview", "--data-root", shared],
            defaultRoot, vadCapable: true);

        Assert.True(ordinary.Accepted);
        Assert.True(insertion.Accepted);
        Assert.True(vad.Accepted);
        Assert.Equal(ordinary.InstanceKey, insertion.InstanceKey);
        Assert.Equal(ordinary.InstanceKey, vad.InstanceKey);
    }

    [Fact]
    public void InvalidCapabilityDuplicateAndMissingRootRejectBeforeCreatingDirectories()
    {
        var defaultRoot = IsolatedPath("normal-root");
        var candidate = IsolatedPath("must-not-exist");
        var unsupported = Resolve(
            ["WhisperDesk.exe", "--insertion-engineering-preview", "--data-root", candidate], defaultRoot);
        var duplicate = Resolve(
            ["WhisperDesk.exe", "--vad-engineering-preview", "--vad-engineering-preview", "--data-root", candidate],
            defaultRoot, vadCapable: true);
        var missing = Resolve(["WhisperDesk.exe", "--insertion-engineering-preview"],
            defaultRoot, insertionCapable: true);

        Assert.False(unsupported.Accepted);
        Assert.False(duplicate.Accepted);
        Assert.False(missing.Accepted);
        Assert.False(Directory.Exists(candidate));
        Assert.False(Directory.Exists(defaultRoot));
    }

    [Fact]
    public void ValidSmokeUsesSameResidentKeyAndIsMarkedSmoke()
    {
        var defaultRoot = IsolatedPath("normal-root");
        var smokeRoot = IsolatedPath("smoke-root");
        var ordinary = Resolve(["WhisperDesk.exe", "--data-root", smokeRoot], defaultRoot);
        var smoke = Resolve([
            "WhisperDesk.exe",
            "--smoke-wav", IsolatedPath("input.wav"),
            "--smoke-result", IsolatedPath("result.json"),
            "--data-root", smokeRoot], defaultRoot);

        Assert.True(smoke.Accepted);
        Assert.True(smoke.IsSmoke);
        Assert.Equal(ordinary.InstanceKey, smoke.InstanceKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MalformedOrOrphanSmokeArgumentsReject(bool orphanResult)
    {
        var defaultRoot = IsolatedPath("normal-root");
        var arguments = orphanResult
            ? new[] { "WhisperDesk.exe", "--smoke-result", IsolatedPath("result.json"), "--data-root", IsolatedPath("smoke") }
            : new[] { "WhisperDesk.exe", "--smoke-wav", IsolatedPath("input.wav"), "--data-root", IsolatedPath("smoke") };

        var identity = Resolve(arguments, defaultRoot);

        Assert.False(identity.Accepted);
        Assert.True(identity.IsSmoke);
        Assert.Null(identity.InstanceKey);
    }

    [Theory]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    public void TrailingDotOrSpaceAliasesAreRejected(string leaf)
    {
        var identity = Resolve(
            ["WhisperDesk.exe", "--data-root", IsolatedPath(leaf)], IsolatedPath("normal-root"));

        Assert.False(identity.Accepted);
        Assert.Contains("trailing dots or spaces", identity.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DeviceSyntaxAliasIsRejected()
    {
        var identity = Resolve(
            ["WhisperDesk.exe", "--data-root", @"\\?\C:\WhisperDeskAlias"], IsolatedPath("normal-root"));

        Assert.False(identity.Accepted);
        Assert.Contains("device syntax", identity.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RootLeaseExcludesAnotherThreadAndCanBeReacquiredAfterOwnerThreadRelease()
    {
        var key = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var dataRoot = LeasePath("same-key");
        using var ownerAcquired = new ManualResetEventSlim();
        using var competitorFinished = new ManualResetEventSlim();
        using var releaseOwner = new ManualResetEventSlim();
        Exception? ownerError = null;
        Exception? competitorError = null;
        var competitorAcquired = false;
        var owner = new Thread(() =>
        {
            try
            {
                using var lease = ResidentRootLease.TryAcquire(key, dataRoot);
                Assert.NotNull(lease);
                ownerAcquired.Set();
                Assert.True(releaseOwner.Wait(TimeSpan.FromSeconds(5)));
            }
            catch (Exception error) { ownerError = error; ownerAcquired.Set(); }
        });
        var competitor = new Thread(() =>
        {
            try
            {
                Assert.True(ownerAcquired.Wait(TimeSpan.FromSeconds(5)));
                using var lease = ResidentRootLease.TryAcquire(key, dataRoot);
                competitorAcquired = lease is not null;
            }
            catch (Exception error) { competitorError = error; }
            finally { competitorFinished.Set(); }
        });

        owner.IsBackground = true;
        competitor.IsBackground = true;
        var competitorSettled = false;
        try
        {
            owner.Start();
            competitor.Start();
            competitorSettled = competitorFinished.Wait(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseOwner.Set();
        }

        Assert.True(owner.Join(TimeSpan.FromSeconds(5)));
        Assert.True(competitor.Join(TimeSpan.FromSeconds(5)));
        Assert.True(competitorSettled);
        Assert.Null(ownerError);
        Assert.Null(competitorError);
        Assert.False(competitorAcquired);
        var lockPath = Path.Combine(dataRoot, ".resident.lock");
        Assert.True(File.Exists(lockPath));

        using (var reacquired = ResidentRootLease.TryAcquire(key, dataRoot))
        {
            Assert.NotNull(reacquired);
        }

        Assert.True(File.Exists(lockPath));
        Directory.Delete(dataRoot, recursive: true);
    }

    [Fact]
    public void DifferentKeysStillExcludeEachOtherAtTheSamePhysicalRoot()
    {
        var firstKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var secondKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var dataRoot = LeasePath("same-root-different-keys");
        using var ownerAcquired = new ManualResetEventSlim();
        using var competitorFinished = new ManualResetEventSlim();
        using var releaseOwner = new ManualResetEventSlim();
        Exception? ownerError = null;
        Exception? competitorError = null;
        var competitorAcquired = false;
        var owner = new Thread(() =>
        {
            try
            {
                using var lease = ResidentRootLease.TryAcquire(firstKey, dataRoot);
                Assert.NotNull(lease);
                ownerAcquired.Set();
                Assert.True(releaseOwner.Wait(TimeSpan.FromSeconds(5)));
            }
            catch (Exception error) { ownerError = error; ownerAcquired.Set(); }
        }) { IsBackground = true };
        var competitor = new Thread(() =>
        {
            try
            {
                Assert.True(ownerAcquired.Wait(TimeSpan.FromSeconds(5)));
                using var lease = ResidentRootLease.TryAcquire(secondKey, dataRoot);
                competitorAcquired = lease is not null;
            }
            catch (Exception error) { competitorError = error; }
            finally { competitorFinished.Set(); }
        }) { IsBackground = true };

        var competitorSettled = false;
        try
        {
            owner.Start();
            competitor.Start();
            competitorSettled = competitorFinished.Wait(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseOwner.Set();
        }

        Assert.True(owner.Join(TimeSpan.FromSeconds(5)));
        Assert.True(competitor.Join(TimeSpan.FromSeconds(5)));
        Assert.True(competitorSettled);
        Assert.Null(ownerError);
        Assert.Null(competitorError);
        Assert.False(competitorAcquired);
        Directory.Delete(dataRoot, recursive: true);
    }

    [Fact]
    public void DifferentKeysAtDifferentPhysicalRootsCanBeHeldConcurrently()
    {
        var firstKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var secondKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
        var firstRoot = LeasePath("first-root");
        var secondRoot = LeasePath("second-root");
        using var ownerAcquired = new ManualResetEventSlim();
        using var competitorFinished = new ManualResetEventSlim();
        using var releaseOwner = new ManualResetEventSlim();
        Exception? ownerError = null;
        Exception? competitorError = null;
        var competitorAcquired = false;
        var owner = new Thread(() =>
        {
            try
            {
                using var lease = ResidentRootLease.TryAcquire(firstKey, firstRoot);
                Assert.NotNull(lease);
                ownerAcquired.Set();
                Assert.True(releaseOwner.Wait(TimeSpan.FromSeconds(5)));
            }
            catch (Exception error) { ownerError = error; ownerAcquired.Set(); }
        }) { IsBackground = true };
        var competitor = new Thread(() =>
        {
            try
            {
                Assert.True(ownerAcquired.Wait(TimeSpan.FromSeconds(5)));
                using var lease = ResidentRootLease.TryAcquire(secondKey, secondRoot);
                competitorAcquired = lease is not null;
            }
            catch (Exception error) { competitorError = error; }
            finally { competitorFinished.Set(); }
        }) { IsBackground = true };

        var competitorSettled = false;
        try
        {
            owner.Start();
            competitor.Start();
            competitorSettled = competitorFinished.Wait(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseOwner.Set();
        }

        Assert.True(owner.Join(TimeSpan.FromSeconds(5)));
        Assert.True(competitor.Join(TimeSpan.FromSeconds(5)));
        Assert.True(competitorSettled);
        Assert.Null(ownerError);
        Assert.Null(competitorError);
        Assert.True(competitorAcquired);
        Directory.Delete(firstRoot, recursive: true);
        Directory.Delete(secondRoot, recursive: true);
    }

    private static ResidentInstanceIdentity Resolve(
        string[] arguments, string defaultRoot, bool vadCapable = false, bool insertionCapable = false) =>
        ResidentInstanceIdentity.Resolve(arguments, vadCapable, insertionCapable, defaultRoot);

    private static string IsolatedPath(string leaf) => Path.Combine(
        Path.GetTempPath(), "WhisperDeskResidentIdentityTests", Environment.ProcessId.ToString(), leaf);

    private static string LeasePath(string leaf) => Path.Combine(
        Path.GetTempPath(), "WhisperDeskResidentLeaseTests", Environment.ProcessId.ToString(),
        Guid.NewGuid().ToString("N"), leaf);
}
