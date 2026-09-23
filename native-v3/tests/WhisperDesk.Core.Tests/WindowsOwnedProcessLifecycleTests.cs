using System.Collections.Concurrent;
using System.Text;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class WindowsOwnedProcessLifecycleTests
{
    [Fact]
    public async Task CreateIsInertAndSnapshotsArguments()
    {
        var native = new ScriptedNative();
        var clock = new ManualTimeProvider();
        var arguments = new List<string> { "first", "before" };

        var owned = WindowsOwnedProcess.Create(new ProcessRequest(@"C:\synthetic\host.exe", arguments),
            @"C:\synthetic", OwnedProcessOutputMode.CaptureDiagnostics, native, clock);
        arguments[1] = "after";

        Assert.Equal(0, native.CallCount);
        Assert.Equal(0, owned.ProcessId);
        var start = owned.StartAsync();
        native.AllowCreate.Set();
        Assert.True(native.CreateEntered.Wait(TimeSpan.FromSeconds(1)));
        Assert.DoesNotContain("after", native.CommandLine, StringComparison.Ordinal);
        Assert.Equal(OwnedProcessStartStatus.Started, (await start).Status);
        owned.RequestStop();
        native.ParentSignaled = true;
        native.ActiveProcesses = 0;
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));
        await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void CreateRejectsInvalidRequestsAndDiscriminantsSynchronously()
    {
        var native = new ScriptedNative();
        Assert.Throws<ArgumentNullException>(() => WindowsOwnedProcess.Create(null!, null,
            OwnedProcessOutputMode.CaptureDiagnostics, native, TimeProvider.System));
        Assert.Throws<ArgumentException>(() => WindowsOwnedProcess.Create(new("bad\0path", []), null,
            OwnedProcessOutputMode.CaptureDiagnostics, native, TimeProvider.System));
        Assert.Throws<ArgumentException>(() => WindowsOwnedProcess.Create(new("host", new string[] { null! }), null,
            OwnedProcessOutputMode.CaptureDiagnostics, native, TimeProvider.System));
        Assert.Throws<ArgumentOutOfRangeException>(() => WindowsOwnedProcess.Create(new("host", []), null,
            (OwnedProcessOutputMode)200, native, TimeProvider.System));
        Assert.Throws<ArgumentOutOfRangeException>(() => OwnedProcessStartResult.Failed((OwnedProcessFault)ushort.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => OwnedProcessRetirement.Create((OwnedRetirementKind)byte.MaxValue));
        Assert.Equal(0, native.CallCount);
    }

    [Fact]
    public async Task StopBeforeStartCreatesNoChildAndSharesTheJoin()
    {
        var native = new ScriptedNative();
        var owned = NewOwner(native);

        var first = owned.StopAsync();
        var second = owned.StopAsync();
        var start = await owned.StartAsync();
        var retirement = await owned.RetirementConfirmed;

        Assert.Same(first, second);
        Assert.Equal(OwnedProcessStartStatus.Cancelled, start.Status);
        Assert.Equal(OwnedRetirementKind.NoChildCreated, retirement.Kind);
        Assert.Equal(0, native.CallCount);
        Assert.False(owned.ParentExit.IsCompleted);
    }

    [Fact]
    public async Task PreCancelledStartNeverSchedulesNativeSetup()
    {
        var native = new ScriptedNative();
        var owned = NewOwner(native);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var first = owned.StartAsync(cancellation.Token);
        var second = owned.StartAsync();

        Assert.Same(first, second);
        Assert.Equal(OwnedProcessStartStatus.Cancelled, (await first).Status);
        Assert.Equal(OwnedRetirementKind.NoChildCreated, (await owned.RetirementConfirmed).Kind);
        Assert.Equal(0, native.CallCount);
    }

    [Fact]
    public async Task ParentExitDoesNotProveTreeRetirement()
    {
        var clock = new ManualTimeProvider();
        var native = new ScriptedNative { SignalParentOnResume = true, ExitCode = 23, ActiveProcesses = 1 };
        var owned = NewOwner(native, clock);

        Assert.Equal(OwnedProcessStartStatus.Started, (await owned.StartAsync()).Status);
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));
        var parent = await owned.ParentExit.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(23, parent.ExitCode);
        Assert.False(owned.RetirementConfirmed.IsCompleted);
        Assert.False(owned.Completion.IsCompleted);
        native.ActiveProcesses = 0;
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));

        Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited,
            (await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1))).Kind);
        Assert.Equal(23, (await owned.Completion).ExitCode);
        Assert.Equal(1, native.TerminateJobCalls);
    }

    [Fact]
    public async Task CancellationCanWinWhileCreateReturnsLateWithoutAbandoningChild()
    {
        var clock = new ManualTimeProvider();
        var native = new ScriptedNative { BlockCreate = true, SignalParentOnTerminateProcess = true };
        var owned = NewOwner(native, clock);
        using var cancellation = new CancellationTokenSource();

        var start = owned.StartAsync(cancellation.Token);
        Assert.True(native.CreateEntered.Wait(TimeSpan.FromSeconds(1)));
        cancellation.Cancel();

        Assert.Equal(OwnedProcessStartStatus.Cancelled, (await start).Status);
        Assert.Equal(OwnedRetirementObservationKind.Unconfirmed,
            (await owned.ObserveRetirementAsync(TimeSpan.Zero)).Kind);
        native.AllowCreate.Set();
        Assert.True(native.TerminateProcessCalled.Wait(TimeSpan.FromSeconds(1)));
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));

        Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited,
            (await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1))).Kind);
        Assert.True(owned.ProcessId > 0);
        Assert.Equal(0, native.AssignCalls);
        Assert.Equal(0, native.ResumeCalls);
        Assert.Equal(1, native.TerminateProcessCalls);
    }

    [Theory]
    [InlineData("pipe", 3)]
    [InlineData("null", 4)]
    [InlineData("job", 5)]
    [InlineData("create", 6)]
    [InlineData("assign", 7)]
    [InlineData("stream", 8)]
    [InlineData("resume", 9)]
    public async Task SetupFailuresPublishFiniteFaultAndRetireAttachedResources(string failure,
        ushort expectedValue)
    {
        var native = new ScriptedNative
        {
            FailureAt = failure,
            SignalParentOnTerminateProcess = true,
            ActiveProcesses = 0
        };
        var owned = NewOwner(native);

        var result = await owned.StartAsync();

        var expected = (OwnedProcessFault)expectedValue;
        Assert.Equal(OwnedProcessStartStatus.Failed, result.Status);
        Assert.Equal(expected, result.Fault);
        Assert.Equal(expected, owned.Fault);
        Assert.True((await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1))).Kind is
            OwnedRetirementKind.NoChildCreated or OwnedRetirementKind.CreatedChildTreeExited);
        Assert.True(native.AllAcquiredHandlesReleasedExactlyOnce());
        Assert.True(native.StartupStorageReleaseCalls <= 1);
    }

    [Fact]
    public async Task DiscardModeDrainsInvalidAndLargeBytesWithoutReturningText()
    {
        var secret = Encoding.UTF8.GetBytes("synthetic-secret");
        var bytes = Enumerable.Repeat((byte)0xff, 1024 * 1024).Concat(secret).ToArray();
        var native = new ScriptedNative
        {
            StandardOutput = bytes,
            StandardError = bytes,
            SignalParentOnResume = true,
            ActiveProcesses = 0
        };
        var owned = NewOwner(native, outputMode: OwnedProcessOutputMode.DiscardBytes);

        Assert.Equal(OwnedProcessStartStatus.Started, (await owned.StartAsync()).Status);
        var result = await owned.Completion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(string.Empty, result.StandardError);
        Assert.Equal(OwnedProcessOutputMode.DiscardBytes, native.LastOutputMode);
        Assert.DoesNotContain("synthetic-secret", owned.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CaptureModePreservesUtf8ReplacementAndSixteenKCharacterBound()
    {
        var bytes = new byte[] { 0xef, 0xbb, 0xbf, (byte)'x', 0xff }
            .Concat(Enumerable.Repeat((byte)'e', 1024 * 1024)).ToArray();
        var native = new ScriptedNative
        {
            StandardError = bytes,
            SignalParentOnResume = true,
            ActiveProcesses = 0
        };
        var owned = NewOwner(native);

        await owned.StartAsync();
        var result = await owned.Completion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(16 * 1024, result.StandardError.Length);
        Assert.Equal('x', result.StandardError[0]);
        Assert.Equal('\ufffd', result.StandardError[1]);
    }

    [Fact]
    public async Task CancelledObservationDoesNotCancelRetirement()
    {
        var clock = new ManualTimeProvider();
        var native = new ScriptedNative { ActiveProcesses = 1 };
        var owned = NewOwner(native, clock);
        await owned.StartAsync();
        using var observation = new CancellationTokenSource();

        var pending = owned.ObserveRetirementAsync(TimeSpan.FromSeconds(1), observation.Token);
        observation.Cancel();

        Assert.Equal(OwnedRetirementObservationKind.Unconfirmed, (await pending).Kind);
        Assert.False(owned.RetirementConfirmed.IsCompleted);
        owned.RequestStop();
        native.ParentSignaled = true;
        native.ActiveProcesses = 0;
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));
        Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited,
            (await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1))).Kind);
    }

    [Fact]
    public async Task CloseFailureCannotBeReportedAsConfirmedRetirement()
    {
        var clock = new ManualTimeProvider();
        var native = new ScriptedNative
        {
            SignalParentOnResume = true,
            ActiveProcesses = 0,
            FailCloseHandle = true
        };
        var owned = NewOwner(native, clock);
        await owned.StartAsync();
        await WaitUntilAsync(() => clock.PendingTimerCount > 0);
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));
        Assert.True(native.CloseAttempted.Wait(TimeSpan.FromSeconds(1)));

        var observation = await owned.ObserveRetirementAsync(TimeSpan.Zero);

        Assert.Equal(OwnedRetirementObservationKind.Unconfirmed, observation.Kind);
        Assert.Equal(OwnedProcessFault.HandleCloseFailed, owned.Fault);
        Assert.False(owned.RetirementConfirmed.IsCompleted);
    }

    [Fact]
    public async Task UnexpectedDrainFailureDoesNotBecomeCleanCompletionButRetirementCanStillBeProven()
    {
        var clock = new ManualTimeProvider();
        var failedRead = new BarrierReadStream(ignoreCancellation: true, readFailure: true);
        var native = new ScriptedNative
        {
            SignalParentOnTerminateJob = true,
            ActiveProcesses = 0,
            StandardErrorStream = failedRead
        };
        var owned = NewOwner(native, clock);
        Assert.Equal(OwnedProcessStartStatus.Started, (await owned.StartAsync()).Status);
        await failedRead.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        failedRead.AllowRead.TrySetResult();
        Assert.True(native.TerminateJobCalled.Wait(TimeSpan.FromSeconds(1)));
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));
        failedRead.AllowDispose.TrySetResult();

        await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1));
        var error = await Assert.ThrowsAsync<TranscriptionException>(() => owned.Completion);

        Assert.Equal(TranscriptionErrorCode.RuntimeMissing, error.Code);
        Assert.Equal(OwnedProcessFault.DrainReadFailed, owned.Fault);
    }

    [Fact]
    public async Task StopAfterNaturalRetirementDoesNotRootOwnerAgain()
    {
        var clock = new ManualTimeProvider();
        var native = new ScriptedNative { SignalParentOnResume = true, ActiveProcesses = 0 };
        var baseline = ActiveOwnerCount();
        var owned = NewOwner(native, clock);

        await owned.StartAsync();
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));
        await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(baseline, ActiveOwnerCount());

        owned.RequestStop();
        owned.RequestStop();
        await owned.DisposeAsync();
        await owned.StopAsync();

        Assert.Equal(baseline, ActiveOwnerCount());
    }

    [Fact]
    public async Task RetirementPublicationIsLastObservableCleanupStep()
    {
        var clock = new ManualTimeProvider();
        var native = new ScriptedNative { SignalParentOnResume = true, ActiveProcesses = 0 };
        var baseline = ActiveOwnerCount();
        var owned = NewOwner(native, clock);
        await owned.StartAsync();
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));

        await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(baseline, ActiveOwnerCount());
        Assert.True(native.AllAcquiredHandlesReleasedExactlyOnce());
        Assert.Equal(1, native.StartupStorageReleaseCalls);
    }

    [Fact]
    public async Task BlockedReadAndDisposalKeepRetirementUnconfirmedUntilBothSettle()
    {
        var clock = new ManualTimeProvider();
        var blocked = new BarrierReadStream(ignoreCancellation: true);
        var native = new ScriptedNative
        {
            SignalParentOnResume = true,
            ActiveProcesses = 0,
            StandardErrorStream = blocked
        };
        var owned = NewOwner(native, clock);
        await owned.StartAsync();
        await blocked.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => clock.PendingTimerCount > 0);
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));
        Assert.True(native.JobQueryCalled.Wait(TimeSpan.FromSeconds(1)));
        await WaitUntilAsync(() => clock.PendingTimerCount > 0);
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(500));
        await blocked.DisposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.False(owned.RetirementConfirmed.IsCompleted);
        Assert.Equal(1, blocked.DisposeCalls);
        blocked.AllowDispose.TrySetResult();
        Assert.False(owned.RetirementConfirmed.IsCompleted);
        blocked.AllowRead.TrySetResult();

        await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, blocked.DisposeCalls);
    }

    [Fact]
    public async Task FaultedDisposalIsNeverRetriedAndCannotPublishRetirement()
    {
        var clock = new ManualTimeProvider();
        var blocked = new BarrierReadStream(ignoreCancellation: true, disposeFailure: true);
        var native = new ScriptedNative
        {
            SignalParentOnResume = true,
            ActiveProcesses = 0,
            StandardErrorStream = blocked
        };
        var owned = NewOwner(native, clock);
        await owned.StartAsync();
        await blocked.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => clock.PendingTimerCount > 0);
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));
        Assert.True(native.JobQueryCalled.Wait(TimeSpan.FromSeconds(1)));
        await WaitUntilAsync(() => clock.PendingTimerCount > 0);
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(500));
        await blocked.DisposeStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        blocked.AllowRead.TrySetResult();
        await WaitUntilAsync(() => owned.Fault == OwnedProcessFault.StreamDisposeFailed);

        Assert.Equal(1, blocked.DisposeCalls);
        Assert.False(owned.RetirementConfirmed.IsCompleted);
        Assert.Equal(OwnedRetirementObservationKind.Unconfirmed,
            (await owned.ObserveRetirementAsync(TimeSpan.Zero)).Kind);
    }

    [Fact]
    public async Task InterruptedCaptureFailsCompletionAfterPhysicalRetirement()
    {
        var clock = new ManualTimeProvider();
        var blocked = new BarrierReadStream(ignoreCancellation: false);
        var native = new ScriptedNative
        {
            SignalParentOnResume = true,
            ActiveProcesses = 0,
            StandardErrorStream = blocked
        };
        var owned = NewOwner(native, clock);
        await owned.StartAsync();
        await blocked.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => clock.PendingTimerCount > 0);
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));
        Assert.True(native.JobQueryCalled.Wait(TimeSpan.FromSeconds(1)));
        await WaitUntilAsync(() => clock.PendingTimerCount > 0);
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(500));
        blocked.AllowDispose.TrySetResult();

        await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<TranscriptionException>(() => owned.Completion);
        Assert.Equal(OwnedProcessFault.DrainReadFailed, owned.Fault);
    }

    [Fact]
    public async Task HandleBearingCreateWithInvalidPidCannotBecomeNoChildRetirement()
    {
        var clock = new ManualTimeProvider();
        var native = new ScriptedNative
        {
            CreatedProcessId = 0,
            SignalParentOnTerminateProcess = true,
            ActiveProcesses = 0
        };
        var owned = NewOwner(native, clock);

        var start = await owned.StartAsync();
        Assert.Equal(OwnedProcessStartStatus.Failed, start.Status);
        Assert.True(native.TerminateProcessCalled.Wait(TimeSpan.FromSeconds(1)));
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));

        Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited,
            (await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1))).Kind);
        Assert.Equal(0, owned.ProcessId);
        Assert.Equal(1, native.TerminateProcessCalls);
        Assert.True(native.AllAcquiredHandlesReleasedExactlyOnce());
    }

    [Fact]
    public async Task UninitializedStartupStorageStateIsPreservedThroughRelease()
    {
        var native = new ScriptedNative { FailureAt = "storage-uninitialized" };
        var owned = NewOwner(native);

        var start = await owned.StartAsync();
        await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(OwnedProcessStartStatus.Failed, start.Status);
        Assert.False(native.LastReleasedStorage.AttributeListInitialized);
        Assert.Equal(1, native.StartupStorageReleaseCalls);
    }

    [Fact]
    public async Task ParentWaitFailureNeverPublishesRetirement()
    {
        var native = new ScriptedNative { FailureAt = "wait-parent", BlockParentWaitFailure = true };
        var owned = NewOwner(native);

        var startTask = owned.StartAsync();
        Assert.True(native.ParentWaitFailureBlocked.Wait(TimeSpan.FromSeconds(1)));
        var start = await startTask;

        Assert.Equal(OwnedProcessStartStatus.Started, start.Status);
        Assert.Equal(OwnedProcessFault.None, owned.Fault);
        native.AllowParentWaitFailure.Set();
        await WaitUntilAsync(() => owned.Fault == OwnedProcessFault.ParentWaitFailed);
        Assert.False(owned.RetirementConfirmed.IsCompleted);
        Assert.Equal(1, native.WaitFailureCalls);
    }

    [Fact]
    public async Task JobQueryFailureNeverClosesJobOrPublishesRetirement()
    {
        var clock = new ManualTimeProvider();
        var native = new ScriptedNative { SignalParentOnResume = true, FailureAt = "query-job" };
        var owned = NewOwner(native, clock);
        await owned.StartAsync();
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));
        await WaitUntilAsync(() => owned.Fault == OwnedProcessFault.JobQueryFailed);

        Assert.False(owned.RetirementConfirmed.IsCompleted);
        Assert.Equal(0, native.CloseCount(native.JobHandle));
        Assert.Equal(1, native.JobQueryCalls);
    }

    [Fact]
    public async Task ExitCodeFailureRetiresResourcesWithoutFabricatingParentExit()
    {
        var clock = new ManualTimeProvider();
        var native = new ScriptedNative { SignalParentOnResume = true, ActiveProcesses = 0, FailureAt = "exit-code" };
        var owned = NewOwner(native, clock);
        await owned.StartAsync();
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));

        Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited,
            (await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1))).Kind);
        Assert.False(owned.ParentExit.IsCompleted);
        Assert.Equal(OwnedProcessFault.ExitCodeFailed, owned.Fault);
        await Assert.ThrowsAsync<TranscriptionException>(() => owned.Completion);
    }

    [Fact]
    public async Task FailedDirectTerminationCanBeSupersededOnlyByObservedParentExit()
    {
        var clock = new ManualTimeProvider();
        var native = new ScriptedNative { FailureAt = "assign,terminate-process", ActiveProcesses = 0 };
        var owned = NewOwner(native, clock);
        var start = await owned.StartAsync();
        Assert.Equal(OwnedProcessStartStatus.Failed, start.Status);
        Assert.True(native.TerminateProcessCalled.Wait(TimeSpan.FromSeconds(1)));
        Assert.False(owned.RetirementConfirmed.IsCompleted);
        native.ParentSignaled = true;
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));

        Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited,
            (await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1))).Kind);
        Assert.Equal(OwnedProcessFault.JobAssignmentFailed, owned.Fault);
        Assert.Equal(1, native.TerminateProcessCalls);
    }

    [Fact]
    public async Task FailedJobTerminationCanBeSupersededByParentAndEmptyJobProof()
    {
        var clock = new ManualTimeProvider();
        var native = new ScriptedNative
        {
            FailureAt = "terminate-job",
            SignalParentOnResume = true,
            ActiveProcesses = 0
        };
        var owned = NewOwner(native, clock);
        await owned.StartAsync();
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));

        Assert.Equal(OwnedRetirementKind.CreatedChildTreeExited,
            (await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1))).Kind);
        Assert.Equal(OwnedProcessFault.JobTerminationFailed, owned.Fault);
        Assert.Equal(1, native.TerminateJobCalls);
    }

    [Fact]
    public async Task StartupStorageReleaseFailureIsAttemptedOnceAndNeverProvesRetirement()
    {
        var native = new ScriptedNative { FailureAt = "release-storage", SignalParentOnTerminateJob = true, ActiveProcesses = 0 };
        var owned = NewOwner(native);
        var start = await owned.StartAsync();
        await WaitUntilAsync(() => owned.Fault == OwnedProcessFault.StartupStorageReleaseFailed);

        Assert.Equal(OwnedProcessStartStatus.Failed, start.Status);
        Assert.Equal(1, native.StartupStorageReleaseCalls);
        Assert.False(owned.RetirementConfirmed.IsCompleted);
    }

    [Fact]
    public async Task ConvenienceLaunchDoesNotThrowUntilBlockedCleanupSettles()
    {
        var native = new ScriptedNative { FailureAt = "pipe", BlockClose = true };
        var launch = WindowsOwnedProcess.LaunchAsync(new(@"C:\synthetic\missing.exe", []), null,
            CancellationToken.None, native, TimeProvider.System);
        Assert.True(native.CloseBlocked.Wait(TimeSpan.FromSeconds(1)));
        Assert.False(launch.IsCompleted);
        native.AllowClose.Set();

        var error = await Assert.ThrowsAsync<TranscriptionException>(() => launch);
        Assert.Equal(TranscriptionErrorCode.RuntimeMissing, error.Code);
    }

    [Fact]
    public async Task CancellationImmediatelyBeforeStartedPublicationWins()
    {
        var clock = new ManualTimeProvider();
        var native = new ScriptedNative
        {
            BlockThreadClose = true,
            HoldFirstParentTimeout = true,
            SignalParentOnTerminateJob = true,
            ActiveProcesses = 0
        };
        var owned = NewOwner(native, clock);
        using var cancellation = new CancellationTokenSource();
        native.AllowLateParentTimeout.Reset();
        try
        {
            var start = owned.StartAsync(cancellation.Token);
            Assert.True(native.ThreadCloseBlocked.Wait(TimeSpan.FromSeconds(1)));
            Assert.True(native.FirstParentTimeoutHeld.Wait(TimeSpan.FromSeconds(1)));
            cancellation.Cancel();
            native.AllowThreadClose.Set();

            Assert.Equal(OwnedProcessStartStatus.Cancelled, (await start).Status);
            native.AllowLateParentTimeout.Set();
            Assert.True(native.TerminateJobCalled.Wait(TimeSpan.FromSeconds(1)));
            await WaitUntilAsync(() => owned.RetirementConfirmed.IsCompleted || clock.PendingTimerCount > 0);
            if (!owned.RetirementConfirmed.IsCompleted) clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));
            await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(1, native.ResumeCalls);
        }
        finally
        {
            await CleanupSyntheticRetirementAsync(owned, native, clock);
        }
    }

    [Fact]
    public async Task CancellationAfterStartedPublicationDoesNotStopOwner()
    {
        var clock = new ManualTimeProvider();
        var native = new ScriptedNative { SignalParentOnTerminateJob = true, ActiveProcesses = 0 };
        var owned = NewOwner(native, clock);
        using var cancellation = new CancellationTokenSource();
        Assert.Equal(OwnedProcessStartStatus.Started, (await owned.StartAsync(cancellation.Token)).Status);

        cancellation.Cancel();
        Assert.Equal(0, native.TerminateJobCalls);
        Assert.False(owned.RetirementConfirmed.IsCompleted);
        owned.RequestStop();
        Assert.True(native.TerminateJobCalled.Wait(TimeSpan.FromSeconds(1)));
        await WaitUntilAsync(() => clock.PendingTimerCount > 0);
        clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));
        await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, native.TerminateJobCalls);
    }

    private static int ActiveOwnerCount()
    {
        var field = typeof(WindowsOwnedProcess).GetField("ActiveOwners",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        return (int)field.FieldType.GetProperty("Count")!.GetValue(field.GetValue(null))!;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        for (var index = 0; index < 10_000 && !predicate(); index++) await Task.Yield();
        Assert.True(predicate(), "Expected lifecycle state was not reached.");
    }

    private static async Task CleanupSyntheticRetirementAsync(WindowsOwnedProcess owned, ScriptedNative native,
        ManualTimeProvider clock)
    {
        native.AllowLateParentTimeout.Set();
        native.AllowThreadClose.Set();
        owned.RequestStop();
        for (var index = 0; index < 10_000 && !owned.RetirementConfirmed.IsCompleted; index++)
        {
            if (clock.PendingTimerCount > 0) clock.AdvanceMonotonic(TimeSpan.FromMilliseconds(25));
            await Task.Yield();
        }
        await owned.RetirementConfirmed.WaitAsync(TimeSpan.FromSeconds(1));
    }

    private static WindowsOwnedProcess NewOwner(ScriptedNative native, TimeProvider? clock = null,
        OwnedProcessOutputMode outputMode = OwnedProcessOutputMode.CaptureDiagnostics) =>
        WindowsOwnedProcess.Create(new ProcessRequest(@"C:\synthetic\host.exe", ["argument"]),
            @"C:\synthetic", outputMode, native, clock ?? TimeProvider.System);

    internal sealed class ScriptedNative : IWindowsOwnedProcessNative
    {
        private int _nextHandle = 10;
        private int _calls;
        internal readonly ManualResetEventSlim CreateEntered = new(false);
        internal readonly ManualResetEventSlim AllowCreate = new(true);
        internal readonly ManualResetEventSlim CloseAttempted = new(false);
        internal readonly ManualResetEventSlim TerminateProcessCalled = new(false);
        internal readonly ManualResetEventSlim TerminateJobCalled = new(false);
        internal readonly ManualResetEventSlim JobQueryCalled = new(false);
        internal readonly ManualResetEventSlim CloseBlocked = new(false);
        internal readonly ManualResetEventSlim AllowClose = new(false);
        internal readonly ManualResetEventSlim ThreadCloseBlocked = new(false);
        internal readonly ManualResetEventSlim AllowThreadClose = new(false);
        internal readonly ManualResetEventSlim FirstParentTimeoutHeld = new(false);
        internal readonly ManualResetEventSlim AllowLateParentTimeout = new(true);
        internal readonly ManualResetEventSlim ParentWaitFailureBlocked = new(false);
        internal readonly ManualResetEventSlim AllowParentWaitFailure = new(false);
        internal string? FailureAt { get; init; }
        internal bool BlockCreate { get; init; }
        internal bool BlockClose { get; init; }
        internal bool BlockThreadClose { get; init; }
        internal bool HoldFirstParentTimeout { get; init; }
        internal bool BlockParentWaitFailure { get; init; }
        internal bool SignalParentOnResume { get; init; }
        internal bool SignalParentOnTerminateProcess { get; init; }
        internal bool SignalParentOnTerminateJob { get; init; }
        internal bool ThrowOnStandardErrorRead { get; init; }
        internal bool FailCloseHandle { get; init; }
        internal int CreatedProcessId { get; init; } = 4242;
        internal volatile bool ParentSignaled;
        internal volatile uint ActiveProcesses = 1;
        internal int ExitCode { get; init; }
        internal byte[] StandardOutput { get; init; } = [];
        internal byte[] StandardError { get; init; } = [];
        internal Stream? StandardErrorStream { get; init; }
        internal string CommandLine { get; private set; } = "";
        internal int CallCount => Volatile.Read(ref _calls);
        internal int AssignCalls;
        internal int ResumeCalls;
        internal int TerminateProcessCalls;
        internal int TerminateJobCalls;
        internal int JobQueryCalls;
        internal int WaitFailureCalls;
        internal int StartupStorageReleaseCalls;
        internal nint JobHandle;
        internal nint ProcessHandle;
        internal string? CreateShape;
        internal Action? OnResume;
        internal OwnedStartupStorage LastReleasedStorage;
        private int _closeCalls;
        private readonly ConcurrentBag<nint> _acquiredHandles = [];
        private readonly ConcurrentDictionary<nint, int> _closeCounts = [];
        internal OwnedProcessOutputMode LastOutputMode;
        internal bool Supported = true;
        public bool IsSupported => Supported;
        private int _heldParentTimeout;

        private bool Fails(string operation) => FailureAt?.Split(',').Contains(operation, StringComparer.Ordinal) == true;
        private nint Handle()
        {
            Interlocked.Increment(ref _calls);
            var handle = Interlocked.Increment(ref _nextHandle);
            _acquiredHandles.Add(handle);
            return handle;
        }
        private nint StorageToken()
        { Interlocked.Increment(ref _calls); return Interlocked.Increment(ref _nextHandle); }
        public bool TryCreatePipe(out OwnedPipeHandles handles)
        {
            handles = new(Handle(), Handle());
            return !Fails("pipe");
        }
        public bool TrySetHandleNonInheritable(nint handle) { Interlocked.Increment(ref _calls); return true; }
        public bool TryOpenNullInput(out nint handle) { handle = Handle(); return !Fails("null"); }
        public bool TryCreateJob(out nint handle) { handle = JobHandle = Handle(); return !Fails("job"); }
        public bool TryConfigureKillOnCloseJob(nint job) { Interlocked.Increment(ref _calls); return !Fails("job-configure"); }
        public bool TryAllocateStartupStorage(nint stdin, nint stdoutWrite, nint stderrWrite,
            out OwnedStartupStorage storage)
        {
            storage = new(StorageToken(), StorageToken(), !Fails("storage-uninitialized"));
            return !Fails("storage") && !Fails("storage-uninitialized");
        }
        public bool TryCreateSuspended(string applicationName, string commandLine, string? workingDirectory,
            nint stdin, nint stdoutWrite, nint stderrWrite, OwnedStartupStorage storage,
            out OwnedCreatedProcess process)
        {
            Interlocked.Increment(ref _calls);
            CommandLine = commandLine;
            if (BlockCreate) AllowCreate.Reset();
            CreateEntered.Set();
            if (BlockCreate) AllowCreate.Wait();
            if (Fails("create") && CreateShape is null) { process = default; return false; }
            var returnedProcess = CreateShape == "null_process" ? 0 : CreateShape == "invalid_process" ? new nint(-1) : Handle();
            var returnedThread = CreateShape == "null_thread" ? 0 : CreateShape == "invalid_thread" ? new nint(-1) : Handle();
            process = new(ProcessHandle = returnedProcess, returnedThread, CreatedProcessId);
            return !Fails("create");
        }
        public bool TryAssignProcessToJob(nint job, nint process)
        { Interlocked.Increment(ref _calls); Interlocked.Increment(ref AssignCalls); return !Fails("assign"); }
        public bool TryResumeThread(nint thread)
        {
            Interlocked.Increment(ref _calls); Interlocked.Increment(ref ResumeCalls);
            OnResume?.Invoke();
            if (SignalParentOnResume) ParentSignaled = true;
            return !Fails("resume");
        }
        public bool TryTerminateProcess(nint process, uint exitCode)
        {
            Interlocked.Increment(ref _calls); Interlocked.Increment(ref TerminateProcessCalls);
            if (SignalParentOnTerminateProcess) ParentSignaled = true;
            TerminateProcessCalled.Set();
            return !Fails("terminate-process");
        }
        public bool TryTerminateJob(nint job, uint exitCode)
        {
            Interlocked.Increment(ref _calls); Interlocked.Increment(ref TerminateJobCalls);
            if (SignalParentOnTerminateJob || SignalParentOnTerminateProcess) ParentSignaled = true;
            TerminateJobCalled.Set();
            return !Fails("terminate-job");
        }
        public OwnedNativeWaitResult WaitForSingleObject(nint handle, uint milliseconds)
        {
            Interlocked.Increment(ref _calls);
            if (Fails("wait-parent"))
            {
                if (BlockParentWaitFailure)
                { ParentWaitFailureBlocked.Set(); AllowParentWaitFailure.Wait(); }
                Interlocked.Increment(ref WaitFailureCalls);
                return OwnedNativeWaitResult.Failed;
            }
            var result = ParentSignaled ? OwnedNativeWaitResult.Signaled : OwnedNativeWaitResult.Timeout;
            if (HoldFirstParentTimeout && result == OwnedNativeWaitResult.Timeout &&
                Interlocked.Exchange(ref _heldParentTimeout, 1) == 0)
            {
                // Keep the captured timeout from registering its manual poll delay until the test releases it.
                FirstParentTimeoutHeld.Set();
                AllowLateParentTimeout.Wait();
            }
            return result;
        }
        public bool TryQueryJobActiveProcesses(nint job, out uint activeProcesses)
        {
            Interlocked.Increment(ref _calls); Interlocked.Increment(ref JobQueryCalls); JobQueryCalled.Set();
            activeProcesses = ActiveProcesses; return !Fails("query-job");
        }
        public bool TryGetExitCode(nint process, out int exitCode)
        { Interlocked.Increment(ref _calls); exitCode = ExitCode; return !Fails("exit-code"); }
        public Stream CreateBorrowedReadStream(nint handle, OwnedProcessOutputMode outputMode, bool standardError)
        {
            Interlocked.Increment(ref _calls);
            LastOutputMode = outputMode;
            if (Fails("stream")) throw new IOException("synthetic stream setup failure");
            var bytes = standardError ? StandardError : StandardOutput;
            if (standardError && StandardErrorStream is not null) return StandardErrorStream;
            return standardError && ThrowOnStandardErrorRead
                ? new ThrowingReadStream()
                : new MemoryStream(bytes, writable: false);
        }
        public bool TryCloseHandle(nint handle)
        {
            Interlocked.Increment(ref _calls);
            var close = Interlocked.Increment(ref _closeCalls);
            if (BlockClose && close == 1) { CloseBlocked.Set(); AllowClose.Wait(); }
            if (BlockThreadClose && close == 4) { ThreadCloseBlocked.Set(); AllowThreadClose.Wait(); }
            var success = !FailCloseHandle || close < 5;
            if (!success) CloseAttempted.Set();
            _closeCounts.AddOrUpdate(handle, 1, static (_, count) => count + 1);
            return success;
        }
        public bool TryReleaseStartupStorage(OwnedStartupStorage storage)
        {
            Interlocked.Increment(ref _calls); Interlocked.Increment(ref StartupStorageReleaseCalls);
            LastReleasedStorage = storage;
            return !Fails("release-storage");
        }

        internal int CloseCount(nint handle) => _closeCounts.TryGetValue(handle, out var count) ? count : 0;
        internal bool AllAcquiredHandlesRemainUnclosed() => _acquiredHandles.All(handle => CloseCount(handle) == 0);
        internal bool AllAcquiredHandlesReleasedExactlyOnce() =>
            _acquiredHandles.All(handle => CloseCount(handle) == 1);
    }

    private sealed class ThrowingReadStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("synthetic-secret-read-failure"));
    }

    private sealed class BarrierReadStream : Stream
    {
        private readonly bool _ignoreCancellation;
        private readonly bool _disposeFailure;
        private readonly bool _readFailure;
        internal TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource DisposeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource AllowRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource AllowDispose { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int DisposeCalls;

        internal BarrierReadStream(bool ignoreCancellation, bool disposeFailure = false, bool readFailure = false)
        {
            _ignoreCancellation = ignoreCancellation;
            _disposeFailure = disposeFailure;
            _readFailure = readFailure;
            if (disposeFailure) AllowDispose.TrySetResult();
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            new(ReadCoreAsync(cancellationToken));
        private async Task<int> ReadCoreAsync(CancellationToken cancellationToken)
        {
            ReadStarted.TrySetResult();
            if (_ignoreCancellation) await AllowRead.Task.ConfigureAwait(false);
            else await AllowRead.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (_readFailure) throw new IOException("synthetic read failure");
            return 0;
        }
        public override ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref DisposeCalls);
            DisposeStarted.TrySetResult();
            return _disposeFailure
                ? ValueTask.FromException(new IOException("synthetic dispose failure"))
                : new ValueTask(AllowDispose.Task);
        }
    }
}
