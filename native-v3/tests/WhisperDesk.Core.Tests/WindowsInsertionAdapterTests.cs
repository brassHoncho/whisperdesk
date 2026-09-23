using System.Diagnostics;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class WindowsInsertionAdapterTests
{
    [Fact]
    public async Task SyntheticOwnedPeerCompletesBoundedFiveStageProtocol()
    {
        var fake = GetAuthorizedFakePeer();
        await using var adapter = await WindowsInsertionAdapter.StartAsync(new WindowsInsertionSettings(fake, []), default);
        var operation = Guid.NewGuid();
        var captureCall = new InsertionCall(operation, 1, Guid.NewGuid(), 1000);
        var captured = Assert.IsType<Captured>(await adapter.CaptureOriginalAsync(captureCall, default));
        var snapshot = Snapshot();
        var contextCall = new InsertionCall(operation, 1, Guid.NewGuid(), 1000);
        var context = Assert.IsType<ContextReady>(await adapter.ReadContextOnceAsync(
            contextCall, captured.Target, snapshot, default));
        Assert.Equal(snapshot.SnapshotId, context.Policy.SnapshotId);
        var batch = Assert.IsType<UnicodeBatchCreated>(UnicodeInsertionBatch.TryCreate("A🙂")).Batch;
        var prepareCall = new InsertionCall(operation, 1, Guid.NewGuid(), 1000);
        var ready = Assert.IsType<Ready>(await adapter.PrepareAsync(prepareCall, context.Evidence, batch, default));
        var dispatchCall = new InsertionCall(operation, 1, Guid.NewGuid(), 1000);
        var submitted = Assert.IsType<SubmissionCount>(await adapter.DispatchOnceAsync(dispatchCall, ready.Target, batch, default));
        Assert.Equal(batch.Events.Count, submitted.AcceptedEvents);
        var observeCall = new InsertionCall(operation, 1, Guid.NewGuid(), 2000);
        Assert.IsType<ExactInsertedSpanObserved>(await adapter.ObserveAsync(observeCall, ready.Target, default));
    }

    [Fact]
    public async Task TargetAddressedOwnedPeerReturnsMutationReceiptAndExactObservation()
    {
        var settings = new WindowsInsertionSettings(
            GetAuthorizedFakePeer(), [], dispatchMode: InsertionDispatchMode.TargetAddressedEdit);
        await using var adapter = await WindowsInsertionAdapter.StartAsync(settings, default);
        var operation = Guid.NewGuid();
        var captured = Assert.IsType<Captured>(await adapter.CaptureOriginalAsync(
            NewCall(operation, 1, 1000), default));
        var snapshot = Snapshot();
        var context = Assert.IsType<ContextReady>(await adapter.ReadContextOnceAsync(
            NewCall(operation, 1, 1000), captured.Target, snapshot, default));
        Assert.Equal(snapshot.SnapshotId, context.Policy.SnapshotId);
        var batch = Assert.IsType<UnicodeBatchCreated>(UnicodeInsertionBatch.TryCreate("targeted edit")).Batch;
        var ready = Assert.IsType<Ready>(await adapter.PrepareAsync(
            NewCall(operation, 1, 1000), context.Evidence, batch, default));

        var receipt = await adapter.DispatchOnceAsync(
            NewCall(operation, 1, 1000), ready.Target, batch, default);

        Assert.IsType<TargetedMutationAttempted>(receipt);
        Assert.IsNotType<SubmissionCount>(receipt);
        Assert.IsType<ExactInsertedSpanObserved>(await adapter.ObserveAsync(
            NewCall(operation, 1, 2000), ready.Target, default));
    }

    [Fact]
    public async Task DefaultOwnedPeerStillNegotiatesLegacyKeyboardCount()
    {
        await using var adapter = await WindowsInsertionAdapter.StartAsync(
            new WindowsInsertionSettings(GetAuthorizedFakePeer(), []), default);
        var operation = Guid.NewGuid();
        var batch = Assert.IsType<UnicodeBatchCreated>(UnicodeInsertionBatch.TryCreate("legacy")).Batch;
        var captured = Assert.IsType<Captured>(await adapter.CaptureOriginalAsync(
            NewCall(operation, 1, 1000), default));
        var context = Assert.IsType<ContextReady>(await adapter.ReadContextOnceAsync(
            NewCall(operation, 1, 1000), captured.Target, Snapshot(), default));
        var ready = Assert.IsType<Ready>(await adapter.PrepareAsync(
            NewCall(operation, 1, 1000), context.Evidence, batch, default));

        var reply = await adapter.DispatchOnceAsync(NewCall(operation, 1, 1000), ready.Target, batch, default);

        Assert.Equal(batch.Events.Count, Assert.IsType<SubmissionCount>(reply).AcceptedEvents);
        Assert.IsNotType<TargetedMutationAttempted>(reply);
    }

    [Theory]
    [InlineData(239)]
    [InlineData(252)]
    public async Task TargetAddressedInitializationRejectsLegacyCapabilityDowngrade(int mode)
    {
        var settings = new WindowsInsertionSettings(
            GetAuthorizedFakePeer(), [(ushort)mode], dispatchMode: InsertionDispatchMode.TargetAddressedEdit);

        await Assert.ThrowsAsync<InsertionProtocolException>(() =>
            WindowsInsertionAdapter.StartAsync(settings, default));
    }

    [Fact]
    public async Task OldPeerRemainsUnableToConfirmObservation()
    {
        await using var adapter = await StartModeAsync(239);
        var observed = Assert.IsType<ObservationUnconfirmed>(await DriveToObservationAsync(adapter));
        Assert.Equal(InsertionRefusalReason.ObservationUnavailable, observed.Reason);
    }

    [Fact]
    public async Task MalformedObservationSuccessFaultsAndRetires()
    {
        await using var adapter = await StartModeAsync(238);
        await Assert.ThrowsAsync<InsertionProtocolException>(() => DriveToObservationAsync(adapter));
        Assert.IsType<CaptureRefused>(await adapter.CaptureOriginalAsync(NewCall(Guid.NewGuid(), 2, 1000), default));
    }

    [Theory]
    [InlineData(253)] // unknown capability bit
    [InlineData(254)] // missing mandatory candidate bit
    public async Task InvalidHelloCapabilityMaskFaultsInitialization(int mode)
    {
        await Assert.ThrowsAsync<InsertionProtocolException>(() => StartModeAsync((ushort)mode));
    }

    [Fact]
    public async Task CapacityOneRejectsOverlapWithoutQueueing()
    {
        var fake = GetAuthorizedFakePeer();
        await using var adapter = await WindowsInsertionAdapter.StartAsync(new WindowsInsertionSettings(fake, [255]), default);
        var operation = Guid.NewGuid();
        using var cancellation = new CancellationTokenSource();
        var first = adapter.CaptureOriginalAsync(new InsertionCall(operation, 1, Guid.NewGuid(), 1000), cancellation.Token);
        await Task.Yield();
        var watch = Stopwatch.StartNew();
        var secondCall = new InsertionCall(Guid.NewGuid(), 2, Guid.NewGuid(), 1000);
        var refused = Assert.IsType<CaptureRefused>(await adapter.CaptureOriginalAsync(secondCall, default));
        Assert.Equal(InsertionRefusalReason.AdapterUnavailable, refused.Reason);
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(250));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
    }

    [Fact]
    public async Task InvalidHelperPathFaultsInitializationWithoutLaunching()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.exe");
        await Assert.ThrowsAsync<InsertionProtocolException>(() => WindowsInsertionAdapter.StartAsync(new WindowsInsertionSettings(path, []), default));
    }

    [Fact]
    public async Task InitializationDoesNotPostLaunchWorkToCallerSynchronizationContext()
    {
        var fake = GetAuthorizedFakePeer();
        var prior = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new RejectingSynchronizationContext());
        Task<WindowsInsertionAdapter> start;
        try { start = WindowsInsertionAdapter.StartAsync(new WindowsInsertionSettings(fake, []), default); }
        finally { SynchronizationContext.SetSynchronizationContext(prior); }
        await using var adapter = await start;
    }

    [Fact]
    public async Task DisposalObservesAuthenticatedByeBeforeOwnedJobRetirement()
    {
        var adapter = await WindowsInsertionAdapter.StartAsync(new WindowsInsertionSettings(GetAuthorizedFakePeer(), []), default);
        Assert.False(adapter.OrderlyShutdownAcknowledged);
        await adapter.DisposeAsync();
        Assert.True(adapter.OrderlyShutdownAcknowledged);
    }

    [Fact]
    public async Task FragmentedSyntheticRepliesUseProductionReader()
    {
        await using var adapter = await StartModeAsync(240);
        var reply = await adapter.CaptureOriginalAsync(NewCall(Guid.NewGuid(), 1, 1000), default);
        Assert.IsType<Captured>(reply);
    }

    [Theory]
    [InlineData(241)] // invalid declared length
    [InlineData(242)] // wrong protocol version
    [InlineData(243)] // wrong echoed request UUID
    [InlineData(244)] // wrong helper epoch
    [InlineData(247)] // invalid closed-alternative tag
    public async Task MalformedOrMismatchedSyntheticReplyFaultsAndRetires(int mode)
    {
        await using var adapter = await StartModeAsync((ushort)mode);
        await Assert.ThrowsAsync<InsertionProtocolException>(() =>
            adapter.CaptureOriginalAsync(NewCall(Guid.NewGuid(), 1, 1000), default));
        var unavailable = Assert.IsType<CaptureRefused>(await adapter.CaptureOriginalAsync(NewCall(Guid.NewGuid(), 2, 1000), default));
        Assert.Equal(InsertionRefusalReason.AdapterUnavailable, unavailable.Reason);
    }

    [Theory]
    [InlineData(235)] // wrong echoed snapshot UUID
    [InlineData(236)] // matched slot is absent from the pinned snapshot
    public async Task InvalidContextSelectionFaultsAndRetires(int mode)
    {
        await using var adapter = await StartModeAsync((ushort)mode);
        var operation = Guid.NewGuid();
        var target = Assert.IsType<Captured>(await adapter.CaptureOriginalAsync(
            NewCall(operation, 1, 1000), default)).Target;

        await Assert.ThrowsAsync<InsertionProtocolException>(() => adapter.ReadContextOnceAsync(
            NewCall(operation, 1, 1000), target, Snapshot(), default));
        var unavailable = Assert.IsType<CaptureRefused>(await adapter.CaptureOriginalAsync(
            NewCall(Guid.NewGuid(), 2, 1000), default));
        Assert.Equal(InsertionRefusalReason.AdapterUnavailable, unavailable.Reason);
    }

    [Fact]
    public async Task SyntheticPeerCrashFaultsCurrentCallAndRetiresEpoch()
    {
        await using var adapter = await StartModeAsync(245);
        await Assert.ThrowsAsync<InsertionProtocolException>(() =>
            adapter.CaptureOriginalAsync(NewCall(Guid.NewGuid(), 1, 1000), default));
        var unavailable = Assert.IsType<CaptureRefused>(await adapter.CaptureOriginalAsync(NewCall(Guid.NewGuid(), 2, 1000), default));
        Assert.Equal(InsertionRefusalReason.AdapterUnavailable, unavailable.Reason);
    }

    [Fact]
    public async Task LateSyntheticReplyCannotReviveTimedOutEpoch()
    {
        await using var adapter = await StartModeAsync(246);
        await Assert.ThrowsAsync<TimeoutException>(() =>
            adapter.CaptureOriginalAsync(NewCall(Guid.NewGuid(), 1, 100), default));
        var unavailable = Assert.IsType<CaptureRefused>(await adapter.CaptureOriginalAsync(NewCall(Guid.NewGuid(), 2, 1000), default));
        Assert.Equal(InsertionRefusalReason.AdapterUnavailable, unavailable.Reason);
    }

    [Theory]
    [InlineData(248, 0)]
    [InlineData(249, 1)]
    [InlineData(250, 2)]
    [InlineData(251, 3)]
    [InlineData(237, 4)]
    public async Task CancellationAtEveryOrdinaryStageRetiresWithoutAnotherAdmission(int mode, int stage)
    {
        await using var adapter = await StartModeAsync((ushort)mode);
        var operation = Guid.NewGuid();
        var batch = Assert.IsType<UnicodeBatchCreated>(UnicodeInsertionBatch.TryCreate("cancel-stage")).Batch;
        TargetToken? target = null;
        PreparationEvidenceToken? evidence = null;
        PreparedTargetToken? prepared = null;
        if (stage > 0)
            target = Assert.IsType<Captured>(await adapter.CaptureOriginalAsync(NewCall(operation, 1, 1000), default)).Target;
        if (stage > 1)
            evidence = Assert.IsType<ContextReady>(await adapter.ReadContextOnceAsync(
                NewCall(operation, 1, 1000), target!, Snapshot(), default)).Evidence;
        if (stage > 2)
            prepared = Assert.IsType<Ready>(await adapter.PrepareAsync(NewCall(operation, 1, 1000), evidence!, batch, default)).Target;
        if (stage > 3)
            _ = Assert.IsType<SubmissionCount>(await adapter.DispatchOnceAsync(NewCall(operation, 1, 1000), prepared!, batch, default));

        using var cancellation = new CancellationTokenSource();
        Task pending = stage switch
        {
            0 => adapter.CaptureOriginalAsync(NewCall(operation, 1, 1000), cancellation.Token),
            1 => adapter.ReadContextOnceAsync(NewCall(operation, 1, 1000), target!, Snapshot(), cancellation.Token),
            2 => adapter.PrepareAsync(NewCall(operation, 1, 1000), evidence!, batch, cancellation.Token),
            3 => adapter.DispatchOnceAsync(NewCall(operation, 1, 1000), prepared!, batch, cancellation.Token),
            4 => adapter.ObserveAsync(NewCall(operation, 1, 2000), prepared!, cancellation.Token),
            _ => throw new InvalidOperationException()
        };
        await Task.Yield();
        Assert.False(pending.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        var unavailable = Assert.IsType<CaptureRefused>(await adapter.CaptureOriginalAsync(NewCall(Guid.NewGuid(), 2, 1000), default));
        Assert.Equal(InsertionRefusalReason.AdapterUnavailable, unavailable.Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetirementOwnsHeldOrdinaryAndCancelIoAfterChildExit(bool holdWrite)
    {
        var transport = new ControlledTransport(holdWrite);
        var childExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aborted = 0;
        var adapter = WindowsInsertionAdapter.CreateForSyntheticOwnedIoTest(transport, () => Interlocked.Increment(ref aborted), async () => { stopStarted.TrySetResult(); await childExited.Task; }, Guid.NewGuid(),connection.Task);
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() => adapter.CaptureOriginalAsync(NewCall(Guid.NewGuid(), 1, 40), default));
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(500));
        Assert.IsType<CaptureRefused>(await adapter.CaptureOriginalAsync(NewCall(Guid.NewGuid(), 2, 1000), default));
        await stopStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        childExited.TrySetResult();
        var retirement = adapter.DisposeAsync().AsTask();
        await Task.Delay(20);
        Assert.False(retirement.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref aborted));

        if (holdWrite) transport.ReleaseOrdinaryWriteWithLateFault(); else transport.ReleaseReadWithLateFault();
        await transport.CancelWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(retirement.IsCompleted);
        transport.ReleaseCancelWriteWithLateFault();
        await Task.Delay(20);Assert.False(retirement.IsCompleted);
        connection.TrySetException(new IOException("synthetic late connection fault"));
        await retirement.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task SyntheticSuccessPeerRejectsRequestReuseCrossGenerationAndConsumedEvidence()
    {
        await using (var reused = await WindowsInsertionAdapter.StartAsync(
            new WindowsInsertionSettings(GetAuthorizedFakePeer(), []), default))
        {
            var operation = Guid.NewGuid();
            var request = Guid.NewGuid();
            var call = new InsertionCall(operation, 1, request, 1000);
            var target = Assert.IsType<Captured>(await reused.CaptureOriginalAsync(call, default)).Target;
            await Assert.ThrowsAsync<InsertionProtocolException>(() => reused.ReadContextOnceAsync(
                new InsertionCall(operation, 1, request, 1000), target, Snapshot(), default));
        }

        await using (var crossGeneration = await WindowsInsertionAdapter.StartAsync(
            new WindowsInsertionSettings(GetAuthorizedFakePeer(), []), default))
        {
            var operation = Guid.NewGuid();
            var target = Assert.IsType<Captured>(await crossGeneration.CaptureOriginalAsync(
                NewCall(operation, 1, 1000), default)).Target;
            await Assert.ThrowsAsync<InsertionProtocolException>(() => crossGeneration.ReadContextOnceAsync(
                NewCall(operation, 2, 1000), target, Snapshot(), default));
        }

        await using (var consumed = await WindowsInsertionAdapter.StartAsync(
            new WindowsInsertionSettings(GetAuthorizedFakePeer(), []), default))
        {
            var operation = Guid.NewGuid();
            var batch = Assert.IsType<UnicodeBatchCreated>(UnicodeInsertionBatch.TryCreate("one use")).Batch;
            var target = Assert.IsType<Captured>(await consumed.CaptureOriginalAsync(NewCall(operation, 1, 1000), default)).Target;
            var evidence = Assert.IsType<ContextReady>(await consumed.ReadContextOnceAsync(
                NewCall(operation, 1, 1000), target, Snapshot(), default)).Evidence;
            _ = Assert.IsType<Ready>(await consumed.PrepareAsync(NewCall(operation, 1, 1000), evidence, batch, default));
            await Assert.ThrowsAsync<InsertionProtocolException>(() => consumed.PrepareAsync(
                NewCall(operation, 1, 1000), evidence, batch, default));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedStopFailureIsReportedAfterConnectionDrainAndRemainsFailed(bool synchronous)
    {
        var connection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = WindowsInsertionAdapter.CreateForSyntheticOwnedIoTest(new ControlledTransport(false), () => { }, () =>
        {
            stopped.SetResult();
            if (synchronous) throw new IOException("Synthetic stop invocation failure.");
            return Task.FromException(new IOException("Synthetic stop completion failure."));
        }, Guid.NewGuid(), connection.Task);
        var disposal = adapter.DisposeAsync().AsTask();
        await stopped.Task;
        Assert.False(disposal.IsCompleted);
        connection.SetException(new IOException("Expected aborted connection."));
        var error = await Assert.ThrowsAsync<InsertionCleanupException>(() => disposal);
        Assert.Equal(InsertionCleanupFailure.StopFailed, error.Reason);
        Assert.Same(adapter, error.Adapter);
        Assert.Same(error, await Assert.ThrowsAsync<InsertionCleanupException>(() => adapter.DisposeAsync().AsTask()));
        Assert.IsType<CaptureRefused>(await adapter.CaptureOriginalAsync(NewCall(Guid.NewGuid(), 1, 1000), default));
    }

    [Fact]
    public async Task UnconfirmedRetirementRetainsPendingStopAndDoesNotReportSuccessfulDisposal()
    {
        var pendingStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = WindowsInsertionAdapter.CreateForSyntheticOwnedIoTest(new ControlledTransport(false), () => { },
            () => pendingStop.Task, Guid.NewGuid(), connection.Task, () => Task.FromResult(false));
        var disposal = adapter.DisposeAsync().AsTask();
        Assert.False(disposal.IsCompleted);
        connection.SetResult();
        var error = await Assert.ThrowsAsync<InsertionCleanupException>(() => disposal);
        Assert.Equal(InsertionCleanupFailure.RetirementUnconfirmed, error.Reason);
        Assert.False(pendingStop.Task.IsCompleted);
        Assert.Same(adapter, error.Adapter);
        pendingStop.SetException(new IOException("Late owned retirement failure."));
        Assert.Same(error, await Assert.ThrowsAsync<InsertionCleanupException>(() => adapter.DisposeAsync().AsTask()));
    }

    [Fact]
    public async Task ConfirmedNativeRetirementDistinguishesOriginalProcessFaultFromCleanupFailure()
    {
        var adapter = WindowsInsertionAdapter.CreateForSyntheticOwnedIoTest(new ControlledTransport(false), () => { },
            () => Task.FromException(new IOException("Original process startup fault.")), Guid.NewGuid(),
            observeRetirement: () => Task.FromResult(true));
        await adapter.DisposeAsync();
    }

    [Fact]
    public async Task TransportRetirementFailureIsNotReportedAsConfirmedCleanup()
    {
        var adapter = WindowsInsertionAdapter.CreateForSyntheticOwnedIoTest(new ControlledTransport(false),
            () => throw new IOException("Synthetic transport close failure."), () => Task.CompletedTask, Guid.NewGuid());
        var error = await Assert.ThrowsAsync<InsertionCleanupException>(() => adapter.DisposeAsync().AsTask());
        Assert.Equal(InsertionCleanupFailure.TransportRetirementFailed, error.Reason);
    }

    private static Task<WindowsInsertionAdapter> StartModeAsync(ushort mode) =>
        WindowsInsertionAdapter.StartAsync(new WindowsInsertionSettings(GetAuthorizedFakePeer(), [mode]), default);

    private static async Task<ObservationReply> DriveToObservationAsync(WindowsInsertionAdapter adapter)
    {
        var operation = Guid.NewGuid();
        var batch = Assert.IsType<UnicodeBatchCreated>(UnicodeInsertionBatch.TryCreate("observe")).Batch;
        var target = Assert.IsType<Captured>(await adapter.CaptureOriginalAsync(NewCall(operation, 1, 1000), default)).Target;
        var evidence = Assert.IsType<ContextReady>(await adapter.ReadContextOnceAsync(
            NewCall(operation, 1, 1000), target, Snapshot(), default)).Evidence;
        var prepared = Assert.IsType<Ready>(await adapter.PrepareAsync(NewCall(operation, 1, 1000), evidence, batch, default)).Target;
        _ = Assert.IsType<SubmissionCount>(await adapter.DispatchOnceAsync(NewCall(operation, 1, 1000), prepared, batch, default));
        return await adapter.ObserveAsync(NewCall(operation, 1, 2000), prepared, default);
    }

    private static InsertionCall NewCall(Guid operation, long generation, int budget) =>
        new(operation, generation, Guid.NewGuid(), budget);

    private static InsertionPolicySnapshot Snapshot() =>
        new(Guid.NewGuid(), InsertionPolicySnapshot.CurrentRulesRevision, true, []);

    private static string GetAuthorizedFakePeer()
    {
        var path = Environment.GetEnvironmentVariable("WHISPERDESK_INSERTION_FAKE_HOST");
        Assert.False(string.IsNullOrWhiteSpace(path), "The explicit synthetic insertion test command must provide WHISPERDESK_INSERTION_FAKE_HOST.");
        Assert.True(File.Exists(path));
        return Path.GetFullPath(path);
    }

    private sealed class RejectingSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => throw new InvalidOperationException("Initialization posted to the caller context.");
    }

    private sealed class ControlledTransport(bool holdWrite) : IInsertionTransport
    {
        private readonly TaskCompletionSource _ordinaryWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<InsertionFrame> _read = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writes;
        internal TaskCompletionSource CancelWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WriteAsync(InsertionFrame frame, CancellationToken cancellationToken)
        {
            _ = frame;_ = cancellationToken;
            if (Interlocked.Increment(ref _writes) == 1) return holdWrite ? _ordinaryWrite.Task : Task.CompletedTask;
            CancelWriteStarted.TrySetResult();return _cancelWrite.Task;
        }
        public Task<InsertionFrame> ReadAsync(CancellationToken cancellationToken) { _ = cancellationToken;return _read.Task; }
        internal void ReleaseOrdinaryWriteWithLateFault() => _ordinaryWrite.TrySetException(new IOException("synthetic late write fault"));
        internal void ReleaseReadWithLateFault() => _read.TrySetException(new IOException("synthetic late read fault"));
        internal void ReleaseCancelWriteWithLateFault() => _cancelWrite.TrySetException(new IOException("synthetic late cancel fault"));
    }
}
