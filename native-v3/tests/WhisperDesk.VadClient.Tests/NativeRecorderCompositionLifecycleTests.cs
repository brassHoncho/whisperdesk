using System.Runtime.Versioning;
using WhisperDesk.Core;

namespace WhisperDesk.VadClient.Tests;

[SupportedOSPlatform("windows")]
public sealed class NativeRecorderCompositionLifecycleTests
{
    [Fact]
    public async Task Recording_cancellation_waits_for_ignored_preparation_settlement_and_never_starts_capture()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var entered = Signals.New();
        var release = Signals.New();
        var composition = NativeRecorderComposition.CreateForTests(
            fixture.Directory,
            () => fixture.Source,
            (_, _) => Task.CompletedTask,
            async _ =>
            {
                entered.TrySetResult();
                await release.Task;
                return NativeRecorderPreparation.Unavailable;
            });

        try
        {
            var start = composition.Coordinator.StartAsync(fixture.Request(new RecorderVadOptions()));
            await entered.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            var cancel = composition.Coordinator.CancelAsync();

            await Task.Delay(20);
            Assert.False(start.IsCompleted);
            Assert.False(cancel.IsCompleted);
            Assert.Equal(0, fixture.Source.Starts);

            release.TrySetResult();
            await Task.WhenAll(start, cancel).WaitAsync(RecorderVadIntegrationFixture.Limit);
            Assert.Equal(0, fixture.Source.Starts);
            Assert.Equal(SessionState.Idle, composition.Coordinator.Snapshot.State);
        }
        finally
        {
            release.TrySetResult();
            composition.RequestShutdown();
            await composition.ShutdownCompletion.WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Prepared_after_recording_cancellation_is_retired_and_cleaned_without_late_publication_or_replacement()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var clientFixture = new ClientFixture();
        var client = clientFixture.Client();
        var preparationEntered = Signals.New();
        var preparationRelease = Signals.New();
        var cleanupEntered = Signals.New();
        var cleanupRelease = Signals.New();
        var preparations = 0;
        var cleanupCalls = 0;
        var composition = NativeRecorderComposition.CreateForTests(
            fixture.Directory,
            () => fixture.Source,
            (_, _) => Task.CompletedTask,
            async _ =>
            {
                preparations++;
                preparationEntered.TrySetResult();
                await preparationRelease.Task;
                return new(VadMaterializationState.Prepared, client, async () =>
                {
                    Assert.True(client.RetirementConfirmed.IsCompleted);
                    cleanupCalls++;
                    cleanupEntered.TrySetResult();
                    await cleanupRelease.Task;
                    return new(VadCleanupState.Released, "released");
                });
            });

        try
        {
            var start = composition.Coordinator.StartAsync(fixture.Request(new RecorderVadOptions()));
            await preparationEntered.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            var cancel = composition.Coordinator.CancelAsync();
            preparationRelease.TrySetResult();

            await RecorderVadIntegrationFixture.WaitUntilAsync(
                () => composition.VadAvailability.State != NativeVadAvailabilityState.Preparing);
            Assert.NotEqual(NativeVadAvailabilityState.Ready, composition.VadAvailability.State);
            await cleanupEntered.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            Assert.False(start.IsCompleted);
            Assert.False(cancel.IsCompleted);
            Assert.Equal(0, clientFixture.Creates);
            Assert.Equal(0, fixture.Source.Starts);

            cleanupRelease.TrySetResult();
            await Task.WhenAll(start, cancel).WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(NativeVadAvailabilityState.Unavailable, composition.VadAvailability.State);
            Assert.Equal(SessionState.Idle, composition.Coordinator.Snapshot.State);
            Assert.Equal(1, preparations);
            Assert.Equal(1, cleanupCalls);

            await composition.Coordinator.StartAsync(fixture.Request(new RecorderVadOptions()));
            Assert.Equal(RecorderVadStatus.Unavailable, composition.Coordinator.Snapshot.VadStatus);
            fixture.Source.Emit(new float[512]);
            await composition.Coordinator.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(1, preparations);
            Assert.Equal(0, clientFixture.Creates);
            Assert.Equal(1, fixture.Source.Starts);
        }
        finally
        {
            preparationRelease.TrySetResult();
            cleanupRelease.TrySetResult();
            clientFixture.Retire();
            composition.RequestShutdown();
            await composition.ShutdownCompletion.WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Prepared_after_budget_cancellation_coalesces_retirement_and_storage_attention_with_shutdown()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var time = new ManualClock();
        var clientFixture = new ClientFixture();
        var client = clientFixture.Client();
        var preparationEntered = Signals.New();
        var preparationRelease = Signals.New();
        var cleanupEntered = Signals.New();
        var cleanupRelease = Signals.New();
        var cleanupCalls = 0;
        var composition = NativeRecorderComposition.CreateForTests(
            fixture.Directory,
            () => fixture.Source,
            (_, _) => Task.CompletedTask,
            async _ =>
            {
                preparationEntered.TrySetResult();
                await preparationRelease.Task;
                return new(VadMaterializationState.Prepared, client, async () =>
                {
                    Assert.True(client.RetirementConfirmed.IsCompleted);
                    cleanupCalls++;
                    cleanupEntered.TrySetResult();
                    await cleanupRelease.Task;
                    return new(VadCleanupState.StorageAttention, "storage-attention");
                });
            },
            timeProvider: time);

        try
        {
            var start = composition.Coordinator.StartAsync(fixture.Request(new RecorderVadOptions()));
            await preparationEntered.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            await time.TimerCreated(TimeSpan.FromSeconds(30));
            time.Advance(TimeSpan.FromSeconds(30));
            preparationRelease.TrySetResult();

            await RecorderVadIntegrationFixture.WaitUntilAsync(
                () => composition.VadAvailability.State != NativeVadAvailabilityState.Preparing);
            Assert.NotEqual(NativeVadAvailabilityState.Ready, composition.VadAvailability.State);
            await cleanupEntered.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            Assert.False(start.IsCompleted);
            Assert.Equal(0, clientFixture.Creates);
            Assert.Equal(0, fixture.Source.Starts);

            composition.RequestShutdown();
            var shutdown = composition.ShutdownCompletion;
            Assert.False(shutdown.IsCompleted);

            cleanupRelease.TrySetResult();
            await start.WaitAsync(RecorderVadIntegrationFixture.Limit);
            var result = await shutdown.WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(1, cleanupCalls);
            Assert.Equal(NativeRecorderShutdownState.StorageAttention, result.State);
            Assert.Equal(NativeVadAvailabilityState.StorageAttention, composition.VadAvailability.State);
            Assert.Equal(0, clientFixture.Creates);
            Assert.Equal(0, fixture.Source.Starts);
        }
        finally
        {
            preparationRelease.TrySetResult();
            cleanupRelease.TrySetResult();
            clientFixture.Retire();
            composition.RequestShutdown();
            await composition.ShutdownCompletion.WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Thirty_second_budget_cancels_preparation_before_manual_capture_starts()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var time = new ManualClock();
        await using var composition = NativeRecorderComposition.CreateForTests(
            fixture.Directory,
            () => fixture.Source,
            (_, _) => Task.CompletedTask,
            async token =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return NativeRecorderPreparation.Unavailable;
            },
            timeProvider: time);

        var start = composition.Coordinator.StartAsync(fixture.Request(new RecorderVadOptions()));
        await time.TimerCreated(TimeSpan.FromSeconds(30));
        Assert.False(start.IsCompleted);
        Assert.Equal(0, fixture.Source.Starts);

        time.Advance(TimeSpan.FromSeconds(30));
        await start.WaitAsync(RecorderVadIntegrationFixture.Limit);

        Assert.Equal(1, fixture.Source.Starts);
        Assert.Equal(RecorderVadStatus.Unavailable, composition.Coordinator.Snapshot.VadStatus);
        await composition.Coordinator.CancelAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
    }

    [Fact]
    public async Task Shutdown_during_preparation_wins_publication_and_waits_for_late_settlement()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var clientFixture = new ClientFixture();
        var client = clientFixture.Client();
        var entered = Signals.New();
        var release = Signals.New();
        var cleanupCalls = 0;
        var composition = NativeRecorderComposition.CreateForTests(
            fixture.Directory,
            () => fixture.Source,
            (_, _) => Task.CompletedTask,
            async _ =>
            {
                entered.TrySetResult();
                await release.Task;
                return new(VadMaterializationState.Prepared, client, () =>
                {
                    Assert.True(client.RetirementConfirmed.IsCompleted);
                    cleanupCalls++;
                    return Task.FromResult(new VadCleanupResult(VadCleanupState.Released, "released"));
                });
            });

        try
        {
            var start = composition.Coordinator.StartAsync(fixture.Request(new RecorderVadOptions()));
            await entered.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            composition.RequestShutdown();
            var stable = composition.ShutdownCompletion;
            composition.RequestShutdown();

            Assert.Same(stable, composition.ShutdownCompletion);
            Assert.False(stable.IsCompleted);
            Assert.Equal(0, fixture.Source.Starts);

            release.TrySetResult();
            var result = await stable.WaitAsync(RecorderVadIntegrationFixture.Limit);
            await start.WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(NativeRecorderShutdownState.Closed, result.State);
            Assert.Equal(1, cleanupCalls);
            Assert.Equal(0, fixture.Source.Starts);
            Assert.Equal(NativeVadAvailabilityState.Closed, composition.VadAvailability.State);
        }
        finally
        {
            release.TrySetResult();
            clientFixture.Retire();
            composition.RequestShutdown();
            await composition.ShutdownCompletion.WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Active_client_retirement_is_confirmed_before_cleanup_and_shutdown_completion()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var clientFixture = new ClientFixture();
        var client = clientFixture.Client();
        var cleanupCalls = 0;
        var composition = NativeRecorderComposition.CreateForTests(
            fixture.Directory,
            () => fixture.Source,
            (_, _) => Task.CompletedTask,
            _ => Task.FromResult(new NativeRecorderPreparation(
                VadMaterializationState.Prepared,
                client,
                () =>
                {
                    Assert.True(client.RetirementConfirmed.IsCompleted);
                    cleanupCalls++;
                    return Task.FromResult(new VadCleanupResult(VadCleanupState.Released, "released"));
                })));

        try
        {
            await composition.Coordinator.StartAsync(fixture.Request(new RecorderVadOptions()));
            composition.RequestShutdown();
            await clientFixture.Child.Stopped.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            await RecorderVadIntegrationFixture.WaitUntilAsync(
                () => composition.VadAvailability.State == NativeVadAvailabilityState.RetirementPending);

            Assert.False(composition.ShutdownCompletion.IsCompleted);
            Assert.Equal(0, cleanupCalls);

            clientFixture.Retire();
            var result = await composition.ShutdownCompletion.WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(NativeRecorderShutdownState.Closed, result.State);
            Assert.Equal(1, cleanupCalls);
        }
        finally
        {
            clientFixture.Retire();
            composition.RequestShutdown();
            await composition.ShutdownCompletion.WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Cleanup_failure_finishes_with_storage_attention_and_preserves_terminal_truth()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var clientFixture = new ClientFixture();
        var client = clientFixture.Client();
        var composition = NativeRecorderComposition.CreateForTests(
            fixture.Directory,
            () => fixture.Source,
            (_, _) => Task.CompletedTask,
            _ => Task.FromResult(new NativeRecorderPreparation(
                VadMaterializationState.Prepared,
                client,
                () => Task.FromResult(new VadCleanupResult(VadCleanupState.StorageAttention, "storage-attention")))));

        try
        {
            var start = composition.Coordinator.StartAsync(fixture.Request(new RecorderVadOptions()));
            await start.WaitAsync(RecorderVadIntegrationFixture.Limit);
            composition.RequestShutdown();
            await clientFixture.Child.Stopped.Task.WaitAsync(RecorderVadIntegrationFixture.Limit);
            clientFixture.Retire();

            var result = await composition.ShutdownCompletion.WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(NativeRecorderShutdownState.StorageAttention, result.State);
            Assert.Equal(NativeVadAvailabilityState.StorageAttention, composition.VadAvailability.State);
        }
        finally
        {
            clientFixture.Retire();
            composition.RequestShutdown();
            await composition.ShutdownCompletion.WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task One_prepared_client_is_reused_across_successive_recordings()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var bindings = new ClientFixture();
        var children = new List<FakeChild>();
        bindings.LeaseFactory = () => new FakeLease();
        bindings.PipeFactory = () => new FakePipe();
        bindings.ChildFactory = () =>
        {
            var child = new FakeChild();
            children.Add(child);
            return child;
        };
        var client = bindings.Client();
        var preparations = 0;
        var cleanupCalls = 0;
        var composition = NativeRecorderComposition.CreateForTests(
            fixture.Directory,
            () => fixture.Source,
            (_, _) => Task.CompletedTask,
            _ =>
            {
                preparations++;
                return Task.FromResult(new NativeRecorderPreparation(
                    VadMaterializationState.Prepared,
                    client,
                    () =>
                    {
                        cleanupCalls++;
                        return Task.FromResult(new VadCleanupResult(VadCleanupState.Released, "released"));
                    }));
            });
        try
        {
            await RunAndRetireAsync(composition, fixture, client, children, 0);
            await RunAndRetireAsync(composition, fixture, client, children, 1);

            composition.RequestShutdown();
            var result = await composition.ShutdownCompletion.WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(1, preparations);
            Assert.Equal(2, bindings.Creates);
            Assert.Equal(1, cleanupCalls);
            Assert.Equal(NativeRecorderShutdownState.Closed, result.State);
        }
        finally
        {
            foreach (var child in children) Retire(child);
            composition.RequestShutdown();
            await composition.ShutdownCompletion.WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    [Fact]
    public async Task Retained_attempt_retirement_never_creates_a_replacement_client()
    {
        using var fixture = new RecorderVadIntegrationFixture();
        var bindings = new ClientFixture();
        var client = bindings.Client();
        var preparations = 0;
        var composition = NativeRecorderComposition.CreateForTests(
            fixture.Directory,
            () => fixture.Source,
            (_, _) => Task.CompletedTask,
            _ =>
            {
                preparations++;
                return Task.FromResult(new NativeRecorderPreparation(
                    VadMaterializationState.Prepared,
                    client,
                    () => Task.FromResult(new VadCleanupResult(VadCleanupState.Released, "released"))));
            });
        try
        {
            await composition.Coordinator.StartAsync(fixture.Request(new RecorderVadOptions()));
            fixture.Source.Emit(new float[512]);
            await composition.Coordinator.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

            await composition.Coordinator.StartAsync(fixture.Request(new RecorderVadOptions()));
            Assert.Equal(RecorderVadStatus.Unavailable, composition.Coordinator.Snapshot.VadStatus);
            fixture.Source.Emit(new float[512]);
            await composition.Coordinator.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);

            Assert.Equal(1, preparations);
            Assert.Equal(1, bindings.Creates);
        }
        finally
        {
            bindings.Retire();
            composition.RequestShutdown();
            await composition.ShutdownCompletion.WaitAsync(RecorderVadIntegrationFixture.Limit);
        }
    }

    private static async Task RunAndRetireAsync(
        NativeRecorderComposition composition,
        RecorderVadIntegrationFixture fixture,
        IsolatedVadClient client,
        List<FakeChild> children,
        int index)
    {
        await composition.Coordinator.StartAsync(fixture.Request(new RecorderVadOptions()));
        fixture.Source.Emit(new float[512]);
        await composition.Coordinator.StopAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
        Assert.True(children.Count > index);
        Retire(children[index]);
        await client.ObserveCurrentRetirementAsync().WaitAsync(RecorderVadIntegrationFixture.Limit);
    }

    private static void Retire(FakeChild child)
    {
        child.Exit.TrySetResult(new OwnedParentExit(0));
        child.Retired.TrySetResult(OwnedProcessRetirement.Create(OwnedRetirementKind.CreatedChildTreeExited));
    }
}
