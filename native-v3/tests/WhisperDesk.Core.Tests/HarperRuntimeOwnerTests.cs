using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class HarperRuntimeOwnerTests
{
    [Fact]
    public async Task FreshOwnerIsNotCompleteUntilGateOffDisposalIsAdmitted()
    {
        var owner = new HarperRuntimeOwner(TimeProvider.System);

        var fresh = owner.GetCleanupReport();

        Assert.Equal(GrammarRuntimeCleanupState.NotRequested, fresh.State);
        Assert.Equal(0, fresh.RetainedEpochCount);

        await owner.DisposeAsync();

        var complete = owner.GetCleanupReport();
        Assert.Equal(GrammarRuntimeCleanupState.Complete, complete.State);
        Assert.Equal(0, complete.RetainedEpochCount);
        Assert.Equal(GrammarRuntimeCleanupState.NotRequested, fresh.State);
    }

    [Fact]
    public async Task SyntheticDescriptorWarmsPrivateRevisionAndDisposalNeverSendsShutdown()
    {
        var root = FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        var status = await owner.PrepareAsync(FixtureConfiguration(root, "normal", "revision-A"), default);

        Assert.Equal(GrammarRuntimeAvailability.Ready, status.Availability);
        Assert.True(Directory.Exists(root));
        await owner.DisposeAsync();
        Assert.NotNull(owner.LastRetiredProcessId);
        Assert.True(owner.LastRetirementExitObserved);
        Assert.NotNull(owner.LastPrivateDirectory);
        Assert.False(owner.LastShutdownMarkerObserved);
        Assert.True(owner.LastPrivateDirectoryDeleted);
        Assert.False(Directory.Exists(owner.LastPrivateDirectory));
        Assert.Throws<ArgumentException>(() => System.Diagnostics.Process.GetProcessById(owner.LastRetiredProcessId!.Value));
    }

    [Fact]
    public async Task DisposalCancelsPausedStartupJoinsItAndCleansTheRecordedDirectory()
    {
        var entered = NewGate<string>();
        var hooks = new HarperRuntimeTestHooks
        {
            BeforeProcessStartAsync = async (directory, cancellationToken) =>
            {
                entered.TrySetResult(directory);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            },
        };
        var owner = new HarperRuntimeOwner(TimeProvider.System, hooks);
        var prepare = owner.PrepareAsync(FixtureConfiguration(FixturePrivateRoot(), "normal", "revision-A"), default);
        var directory = await entered.Task;

        await owner.DisposeAsync();
        var status = await prepare;

        Assert.Equal(GrammarRuntimeAvailability.Unavailable, status.Availability);
        Assert.Null(owner.LastRetiredProcessId);
        Assert.Equal(directory, owner.LastPrivateDirectory);
        Assert.True(owner.LastPrivateDirectoryDeleted);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task NewerWarmupCancelsPausedOlderStartupBeforeUsingTheSecondSlot()
    {
        var firstEntered = NewGate<string>();
        var calls = 0;
        var hooks = new HarperRuntimeTestHooks
        {
            BeforeProcessStartAsync = async (directory, cancellationToken) =>
            {
                if (Interlocked.Increment(ref calls) != 1) return;
                firstEntered.TrySetResult(directory);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            },
        };
        await using var owner = new HarperRuntimeOwner(TimeProvider.System, hooks);
        var first = owner.PrepareAsync(FixtureConfiguration(FixturePrivateRoot(), "normal", "revision-A"), default);
        var firstDirectory = await firstEntered.Task;

        var second = await owner.PrepareAsync(FixtureConfiguration(FixturePrivateRoot(), "normal", "revision-B"), default);
        var firstStatus = await first;
        var third = await owner.PrepareAsync(FixtureConfiguration(FixturePrivateRoot(), "normal", "revision-C"), default);

        Assert.Equal(GrammarRuntimeAvailability.Ready, second.Availability);
        Assert.Equal(GrammarRuntimeAvailability.Unavailable, firstStatus.Availability);
        Assert.Equal(GrammarRuntimeAvailability.Ready, third.Availability);
        Assert.False(Directory.Exists(firstDirectory));
    }

    [Fact]
    public async Task PublishingAReplacementRetiresAnIdleSupersededSlot()
    {
        var root = FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        Assert.Equal(GrammarRuntimeAvailability.Ready,
            (await owner.PrepareAsync(FixtureConfiguration(root, "normal", "revision-A"), default)).Availability);
        Assert.Equal(GrammarRuntimeAvailability.Ready,
            (await owner.PrepareAsync(FixtureConfiguration(root, "normal", "revision-B"), default)).Availability);
        Assert.True(owner.LastRetirementExitObserved);
        var third = await owner.PrepareAsync(FixtureConfiguration(root, "normal", "revision-C"), default);

        Assert.Equal(GrammarRuntimeAvailability.Ready, third.Availability);
        Assert.Equal(GrammarReason.None, third.Reason);
    }

    [Fact]
    public async Task LeasedSupersededSlotBlocksAThirdWarmupUntilSettlement()
    {
        var root = FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);
        await owner.PrepareAsync(FixtureConfiguration(root, "normal", "revision-A"), default);
        using var oldLease = owner.TryAcquire("revision-A");
        Assert.NotNull(oldLease);
        await owner.PrepareAsync(FixtureConfiguration(root, "normal", "revision-B"), default);

        var blocked = await owner.PrepareAsync(FixtureConfiguration(root, "normal", "revision-C"), default);

        Assert.Equal(GrammarRuntimeAvailability.Unavailable, blocked.Availability);
        Assert.Equal(GrammarReason.RuntimeBusy, blocked.Reason);
        oldLease.Dispose();
        await owner.WaitForBackgroundRetirementsAsync();
        Assert.Equal(GrammarRuntimeAvailability.Ready,
            (await owner.PrepareAsync(FixtureConfiguration(root, "normal", "revision-C"), default)).Availability);
    }

    [Fact]
    public async Task ContinuousStderrFloodCannotBecomeReadyOrLeakTheOwnedProcess()
    {
        var root = FixturePrivateRoot();
        await using var owner = new HarperRuntimeOwner(TimeProvider.System);

        var status = await owner.PrepareAsync(FixtureConfiguration(root, "stderr-flood", "revision-A"), default);
        await owner.DisposeAsync();

        Assert.NotEqual(GrammarRuntimeAvailability.Ready, owner.GetStatus().Availability);
        Assert.Equal(GrammarRuntimeAvailability.Unavailable, status.Availability);
        Assert.NotNull(owner.LastRetiredProcessId);
        Assert.True(owner.LastRetirementExitObserved);
        Assert.Throws<ArgumentException>(() => System.Diagnostics.Process.GetProcessById(owner.LastRetiredProcessId!.Value));
    }

    [Fact]
    public void StderrLimitsAcceptExactCapsAndRejectCapPlusOne()
    {
        Assert.False(HarperRuntimeOwner.ExceedsStderrLimits(
            HarperLspClient.MaximumProcessStderrBytes, 0, exchangeActive: false));
        Assert.True(HarperRuntimeOwner.ExceedsStderrLimits(
            HarperLspClient.MaximumProcessStderrBytes + 1L, 0, exchangeActive: false));

        const long exchangeStart = 17;
        Assert.False(HarperRuntimeOwner.ExceedsStderrLimits(
            exchangeStart + HarperLspClient.MaximumExchangeStderrBytes, exchangeStart, exchangeActive: true));
        Assert.True(HarperRuntimeOwner.ExceedsStderrLimits(
            exchangeStart + HarperLspClient.MaximumExchangeStderrBytes + 1L, exchangeStart, exchangeActive: true));
    }

    [Fact]
    public async Task FailedKillReportsIncompleteUntilExactOwnedProcessExitIsObserved()
    {
        var hooks = new HarperRuntimeTestHooks { TryKill = _ => false };
        var owner = new HarperRuntimeOwner(TimeProvider.System, hooks);
        await owner.PrepareAsync(FixtureConfiguration(FixturePrivateRoot(), "normal", "revision-A"), default);
        var lease = owner.TryAcquire("revision-A");
        Assert.NotNull(lease);
        var processId = lease!.Epoch.Process!.Id;
        var directory = lease.Epoch.PrivateDirectory!;
        var settlement = lease.Epoch.RetirementSettledSignal.Task;

        await owner.DisposeAsync();

        var incomplete = owner.GetCleanupReport();

        Assert.False(owner.LastRetirementExitObserved);
        Assert.True(Directory.Exists(directory));
        Assert.Equal(GrammarRuntimeCleanupState.Incomplete, incomplete.State);
        Assert.Equal(1, incomplete.RetainedEpochCount);
        using (var process = System.Diagnostics.Process.GetProcessById(processId))
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
        await settlement;
        lease.Dispose();
        await owner.DisposeAsync();

        Assert.True(owner.LastRetirementExitObserved);
        Assert.True(owner.LastPrivateDirectoryDeleted);
        Assert.False(Directory.Exists(directory));
        Assert.Equal(GrammarRuntimeCleanupState.Complete, owner.GetCleanupReport().State);
        Assert.Equal(GrammarRuntimeCleanupState.Incomplete, incomplete.State);
        Assert.Equal(1, incomplete.RetainedEpochCount);
    }

    [Fact]
    public async Task OneAbsoluteRetirementDeadlineCoversCombinedSettlementAndRetainsUntilRetry()
    {
        var clock = new ManualTimeProvider();
        var additional = NewGate();
        var entered = NewGate();
        var hooks = new HarperRuntimeTestHooks
        {
            AdditionalRetirementSettlement = additional.Task,
            AdditionalRetirementEntered = () => entered.TrySetResult(),
        };
        var owner = new HarperRuntimeOwner(clock, hooks);
        await owner.PrepareAsync(FixtureConfiguration(FixturePrivateRoot(), "normal", "revision-A"), default);
        using var lease = owner.TryAcquire("revision-A");
        Assert.NotNull(lease);
        var directory = lease!.Epoch.PrivateDirectory!;
        var settlement = lease.Epoch.RetirementSettledSignal.Task;

        var disposal = owner.DisposeAsync().AsTask();
        var repeated = owner.DisposeAsync().AsTask();
        Assert.Same(disposal, repeated);
        await entered.Task;
        var inProgress = owner.GetCleanupReport();
        Assert.Equal(GrammarRuntimeCleanupState.InProgress, inProgress.State);
        Assert.Equal(1, inProgress.RetainedEpochCount);
        clock.Advance(TimeSpan.FromSeconds(1));
        await Task.WhenAll(disposal, repeated);

        var incomplete = owner.GetCleanupReport();

        Assert.True(owner.LastRetirementExitObserved);
        Assert.False(owner.LastPrivateDirectoryDeleted);
        Assert.True(Directory.Exists(directory));
        Assert.Equal(GrammarRuntimeCleanupState.Incomplete, incomplete.State);
        Assert.Equal(1, incomplete.RetainedEpochCount);

        additional.TrySetResult();
        await settlement;
        Assert.True(owner.LastPrivateDirectoryDeleted);
        Assert.False(Directory.Exists(directory));
        Assert.Equal(GrammarRuntimeCleanupState.Complete, owner.GetCleanupReport().State);
        Assert.Equal(GrammarRuntimeCleanupState.Incomplete, incomplete.State);
        Assert.Equal(1, incomplete.RetainedEpochCount);
    }

    [Fact]
    public async Task NonCooperativeStartupRetainsItsPrivatePathUntilActualSettlement()
    {
        var clock = new ManualTimeProvider();
        var startupEntered = NewGate<string>();
        var retirementEntered = NewGate();
        var releaseStartup = NewGate();
        var hooks = new HarperRuntimeTestHooks
        {
            BeforeProcessStartAsync = (directory, _) =>
            {
                startupEntered.TrySetResult(directory);
                return releaseStartup.Task;
            },
            BeforeStartupSettlementWait = () => retirementEntered.TrySetResult(),
        };
        var owner = new HarperRuntimeOwner(clock, hooks);
        var prepare = owner.PrepareAsync(FixtureConfiguration(FixturePrivateRoot(), "normal", "revision-A"), default);
        var directory = await startupEntered.Task;

        try
        {
            var disposal = owner.DisposeAsync().AsTask();
            await retirementEntered.Task;
            clock.Advance(TimeSpan.FromSeconds(1));
            await disposal.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(Directory.Exists(directory));
            Assert.False(owner.LastPrivateDirectoryDeleted);

            releaseStartup.TrySetResult();
            Assert.Equal(GrammarRuntimeAvailability.Unavailable, (await prepare).Availability);
            Assert.False(Directory.Exists(directory));
            Assert.True(owner.LastPrivateDirectoryDeleted);
        }
        finally
        {
            releaseStartup.TrySetResult();
            await owner.DisposeAsync();
        }
    }

    [Fact]
    public async Task PrepareErrorAfterSuccessfulConcurrentCleanupReturnsFiniteStatus()
    {
        var startupEntered = NewGate();
        var retirementEntered = NewGate();
        var releaseStartup = NewGate();
        var hooks = new HarperRuntimeTestHooks
        {
            BeforeProcessStartAsync = (_, _) =>
            {
                startupEntered.TrySetResult();
                return releaseStartup.Task;
            },
            BeforeStartupSettlementWait = () => retirementEntered.TrySetResult(),
            BeforePrepareErrorRetirementAsync = epoch => epoch.RetirementSettledSignal.Task,
        };
        var owner = new HarperRuntimeOwner(TimeProvider.System, hooks);
        var prepare = owner.PrepareAsync(FixtureConfiguration(FixturePrivateRoot(), "normal", "revision-A"), default);
        await startupEntered.Task;

        try
        {
            var disposal = owner.DisposeAsync().AsTask();
            await retirementEntered.Task;
            releaseStartup.TrySetResult();

            var status = await prepare.WaitAsync(TimeSpan.FromSeconds(2));
            await disposal.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(GrammarRuntimeAvailability.Unavailable, status.Availability);
            Assert.True(owner.LastPrivateDirectoryDeleted);
        }
        finally
        {
            releaseStartup.TrySetResult();
            await owner.DisposeAsync();
        }
    }

    [Fact]
    public async Task NonCooperativeReaderRetainsSlotAndPathUntilActualSettlement()
    {
        var clock = new ManualTimeProvider();
        var retirementEntered = NewGate();
        var releaseReader = NewGate();
        var armed = 0;
        var hooks = new HarperRuntimeTestHooks
        {
            BeforeClientSettlementWait = () => retirementEntered.TrySetResult(),
            ClientHooks = new HarperLspClientTestHooks
            {
                BeforeReaderSettlementAsync = () => Volatile.Read(ref armed) == 0
                    ? Task.CompletedTask
                    : releaseReader.Task,
            },
        };
        var owner = new HarperRuntimeOwner(clock, hooks);
        await owner.PrepareAsync(FixtureConfiguration(FixturePrivateRoot(), "normal", "revision-A"), default);
        using var lease = owner.TryAcquire("revision-A");
        Assert.NotNull(lease);
        var directory = lease!.Epoch.PrivateDirectory!;
        var settlement = lease.Epoch.RetirementSettledSignal.Task;
        Volatile.Write(ref armed, 1);

        try
        {
            var retirement = owner.MarkUnusableAsync(lease, GrammarReason.EngineError);
            await retirementEntered.Task;
            clock.Advance(TimeSpan.FromSeconds(1));
            await retirement.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(Directory.Exists(directory));
            Assert.False(owner.LastPrivateDirectoryDeleted);
            Assert.Equal(GrammarRuntimeAvailability.Ready,
                (await owner.PrepareAsync(FixtureConfiguration(FixturePrivateRoot(), "normal", "revision-B"), default)).Availability);
            Assert.Equal(GrammarReason.RuntimeBusy,
                (await owner.PrepareAsync(FixtureConfiguration(FixturePrivateRoot(), "normal", "revision-C"), default)).Reason);

            releaseReader.TrySetResult();
            await settlement.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(Directory.Exists(directory));
        }
        finally
        {
            releaseReader.TrySetResult();
            await owner.DisposeAsync();
        }
    }

    [Fact]
    public async Task NonCooperativeWriteCannotReleaseSlotOrReviveOperationBeforeSettlement()
    {
        var clock = new ManualTimeProvider();
        var writeEntered = NewGate();
        var retirementEntered = NewGate();
        var releaseWrite = NewGate();
        var armed = 0;
        var hooks = new HarperRuntimeTestHooks
        {
            BeforeClientSettlementWait = () => retirementEntered.TrySetResult(),
            ClientHooks = new HarperLspClientTestHooks
            {
                BeforeWriteAsync = _ =>
                {
                    if (Volatile.Read(ref armed) == 0) return Task.CompletedTask;
                    writeEntered.TrySetResult();
                    return releaseWrite.Task;
                },
            },
        };
        var owner = new HarperRuntimeOwner(clock, hooks);
        await owner.PrepareAsync(FixtureConfiguration(FixturePrivateRoot(), "normal", "revision-A"), default);
        using var lease = owner.TryAcquire("revision-A");
        Assert.NotNull(lease);
        var directory = lease!.Epoch.PrivateDirectory!;
        var settlement = lease.Epoch.RetirementSettledSignal.Task;
        Volatile.Write(ref armed, 1);
        var deadline = checked(clock.GetTimestamp() + clock.TimestampFrequency * 5);
        var polish = lease.Client.PolishAsync("teh cat", GrammarLevel.High, deadline, clock, default);
        await writeEntered.Task;

        try
        {
            var retirement = owner.MarkUnusableAsync(lease, GrammarReason.EngineError);
            await retirementEntered.Task;
            clock.Advance(TimeSpan.FromSeconds(1));
            await retirement.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(Directory.Exists(directory));
            Assert.False(owner.LastPrivateDirectoryDeleted);
            Assert.False(polish.IsCompleted);
            Volatile.Write(ref armed, 0);
            Assert.Equal(GrammarRuntimeAvailability.Ready,
                (await owner.PrepareAsync(FixtureConfiguration(FixturePrivateRoot(), "normal", "revision-B"), default)).Availability);
            Assert.Equal(GrammarReason.RuntimeBusy,
                (await owner.PrepareAsync(FixtureConfiguration(FixturePrivateRoot(), "normal", "revision-C"), default)).Reason);

            releaseWrite.TrySetResult();
            await Assert.ThrowsAnyAsync<Exception>(() => polish);
            await settlement.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(Directory.Exists(directory));
        }
        finally
        {
            releaseWrite.TrySetResult();
            await owner.DisposeAsync();
        }
    }

    [Fact]
    public async Task RepeatedRetirementAfterSuccessfulCleanupIsIdempotent()
    {
        var owner = new HarperRuntimeOwner(TimeProvider.System);
        await owner.PrepareAsync(FixtureConfiguration(FixturePrivateRoot(), "normal", "revision-A"), default);
        var lease = owner.TryAcquire("revision-A");
        Assert.NotNull(lease);

        await owner.MarkUnusableAsync(lease!, GrammarReason.ProtocolInvalid);
        var second = await Record.ExceptionAsync(() =>
            owner.MarkUnusableAsync(lease, GrammarReason.ProtocolInvalid));
        lease.Dispose();
        await owner.DisposeAsync();

        Assert.Null(second);
        Assert.True(owner.LastRetirementExitObserved);
        Assert.True(owner.LastPrivateDirectoryDeleted);
        Assert.Equal(GrammarRuntimeAvailability.Unavailable, owner.GetStatus().Availability);
    }

    internal static GrammarRuntimeConfiguration FixtureConfiguration(string root, string scenario, string revision)
    {
        var directory = Environment.GetEnvironmentVariable("WHISPERDESK_GRAMMAR_FIXTURE_DIRECTORY");
        if (string.IsNullOrWhiteSpace(directory)) throw new InvalidOperationException("Explicit grammar fixture directory is required.");
        var dotnet = Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? "", "dotnet.exe");
        var dll = Path.Combine(directory, "WhisperDesk.Grammar.ProcessFixture.dll");
        return new GrammarRuntimeConfiguration(
            HarperProcessDescriptor.CreateSyntheticFixture(dotnet, dll, scenario), root,
            GrammarDictionary.Build(Array.Empty<string>(), Array.Empty<GrammarProfileProjection>(), revision));
    }

    internal static string FixturePrivateRoot() => Path.Combine(
        Path.GetTempPath(), "whisperdesk-grammar-owned", Guid.NewGuid().ToString("N"));

    private static TaskCompletionSource NewGate() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> NewGate<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
