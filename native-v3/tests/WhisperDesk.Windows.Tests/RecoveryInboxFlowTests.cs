using WhisperDesk.Core;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class RecoveryInboxFlowTests
{
    [Fact]
    public async Task CpuRetryIsOfferedOnlyForAvailablePendingEligibleRows()
    {
        var lifetime = new TerminalOperations();
        using var gate = new SemaphoreSlim(1, 1);
        var pending = Summary(Selection(RecoveryState.Pending)) with { CanRetryOnCpu = true };
        var saved = Summary(Selection(RecoveryState.SavedCleanupPending)) with { CanRetryOnCpu = true };
        var unavailable = pending with { IsAvailable = false };
        var ordinary = Summary(Selection(RecoveryState.Pending));
        var flow = new RecoveryInboxFlow(lifetime, gate, () => true,
            (_, _) => Task.FromResult(Success(new RecoveryPage([pending, saved, unavailable, ordinary], false, null))));
        await flow.RefreshAsync();
        Assert.Equal([true, false, false, false], flow.Snapshot.Items.Select(item => item.CanRetryOnCpu));
        var calls = 0;
        foreach (var row in flow.Snapshot.Items.Skip(1))
            Assert.Null(await flow.RunActionAsync(row, RecoveryInboxAction.RetryCpu,
                _ => Task.FromResult(true), _ => { calls++; return Task.FromResult(new RecoveryInboxActionResult(RecoveryResultCode.Success, "unexpected")); }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task CpuRetryOwnsRecorderReservationAndStopPreservesAudio()
    {
        var lifetime = new TerminalOperations();
        using var gate = new SemaphoreSlim(1, 1);
        var summary = Summary(Selection(RecoveryState.Pending)) with { CanRetryOnCpu = true };
        var flow = LoadedFlow(lifetime, gate, summary);
        await flow.RefreshAsync();
        var entered = new TaskCompletionSource<RecoveryInboxActionExecution>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = flow.RunActionAsync(Assert.Single(flow.Snapshot.Items), RecoveryInboxAction.RetryCpu,
            _ => Task.FromResult(true), async execution =>
            {
                entered.SetResult(execution);
                await Task.Delay(Timeout.Infinite, execution.Token);
                throw new InvalidOperationException("Cancellation should stop this retry.");
            });
        var execution = await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(summary.Selection, execution.Selection);
        Assert.True(flow.RetryBusy);
        Assert.Equal(0, gate.CurrentCount);
        Assert.Contains("CPU requested", flow.Snapshot.ActionStatus);
        flow.StopRetry();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(RecoveryResultCode.Cancelled, result!.Code);
        Assert.True(result.AudioRetained);
        Assert.True(execution.Token.IsCancellationRequested);
        Assert.False(flow.RetryBusy);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task RefreshRejectsStaleCpuRetryRow()
    {
        var lifetime = new TerminalOperations();
        using var gate = new SemaphoreSlim(1, 1);
        var flow = LoadedFlow(lifetime, gate, Summary(Selection(RecoveryState.Pending)) with { CanRetryOnCpu = true });
        await flow.RefreshAsync();
        var stale = Assert.Single(flow.Snapshot.Items);
        await flow.RefreshAsync();
        Assert.Null(await flow.RunActionAsync(stale, RecoveryInboxAction.RetryCpu,
            _ => throw new InvalidOperationException("Stale action must not be confirmed."),
            _ => throw new InvalidOperationException("Stale action must not execute.")));
    }

    [Fact]
    public async Task BackgroundBuiltinConfigurationResolutionRunsOnlyThroughAcceptedUiQueue()
    {
        Action? queued = null;
        var uiContext = false;
        var operationCalls = 0;
        var dispatcher = new RecoveryUiDispatcher(
            () => uiContext,
            action => { queued = action; return true; });

        var result = Task.Run(() => dispatcher.RunAsync(
            CancellationToken.None,
            () => true,
            async _ =>
            {
                operationCalls++;
                Assert.True(uiContext);
                await Task.Yield();
                Assert.True(uiContext);
                return "current built-in runtime inspection";
            }));

        await WaitUntilAsync(() => queued is not null);
        Assert.Equal(0, operationCalls);
        Assert.False(result.IsCompleted);

        uiContext = true;
        queued!();

        Assert.Equal("current built-in runtime inspection", await result.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, operationCalls);
    }

    [Fact]
    public async Task UiDispatchPropagatesOperationExceptionWithoutHanging()
    {
        Action? queued = null;
        var dispatcher = new RecoveryUiDispatcher(
            () => false,
            action => { queued = action; return true; });
        var result = dispatcher.RunAsync<int>(
            CancellationToken.None,
            () => true,
            _ => throw new InvalidOperationException("settings failure"));

        Assert.NotNull(queued);
        queued!();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => result.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("settings failure", error.Message);
    }

    [Fact]
    public async Task UiDispatchCancellationInvalidatesQueuedWorkBeforeItCanPublish()
    {
        Action? queued = null;
        var current = true;
        var calls = 0;
        using var cancellation = new CancellationTokenSource();
        var dispatcher = new RecoveryUiDispatcher(
            () => false,
            action => { queued = action; return true; });
        var result = dispatcher.RunAsync(
            cancellation.Token,
            () => current,
            _ => { calls++; return Task.FromResult("stale provider"); });

        Assert.NotNull(queued);
        current = false;
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => result.WaitAsync(TimeSpan.FromSeconds(2)));
        queued!();
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task UiDispatchCancellationWaitsForWorkThatAlreadyStartedToSettle()
    {
        Action? queued = null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var dispatcher = new RecoveryUiDispatcher(
            () => false,
            action => { queued = action; return true; });
        var result = dispatcher.RunAsync(
            cancellation.Token,
            () => true,
            _ =>
            {
                entered.TrySetResult();
                return release.Task;
            });

        Assert.NotNull(queued);
        queued!();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        Assert.False(result.IsCompleted);

        release.TrySetResult("late value must not publish");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => result.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task UiDispatchRefusedQueueSettlesAsFailure()
    {
        var dispatcher = new RecoveryUiDispatcher(() => false, _ => false);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.RunAsync(
            CancellationToken.None,
            () => true,
            _ => Task.FromResult("must not run")));

        Assert.Equal("The recovery UI is no longer available.", error.Message);
    }

    [Theory]
    [InlineData(RecoveryResultCode.ConfigurationMismatch, 0, false, false, "Refresh and review this item in History.")]
    [InlineData(RecoveryResultCode.Cancelled, 0, false, false, "Refresh and review this item in History.")]
    [InlineData(RecoveryResultCode.UnavailableArtifact, 1, false, false, "Refresh and review this item in History.")]
    [InlineData(RecoveryResultCode.Cancelled, 0, true, true, "Review the current recording above to retry or discard its audio.")]
    public void RetainedAudioGuidanceMatchesWhetherCurrentRecoveryActuallyOwnsTheCapture(
        RecoveryResultCode code,
        int actionValue,
        bool hasCapture,
        bool canRetry,
        string expectedGuidance)
    {
        var capture = hasCapture
            ? new CaptureResult(Guid.NewGuid(), CaptureOutcome.Complete,
                new CaptureArtifact("synthetic.wav", 1, 2), 80, 80, true, null)
            : null;
        var snapshot = new RecorderSnapshot(
            Guid.NewGuid(),
            Guid.NewGuid(),
            SessionState.Error,
            1,
            Message: "provider result",
            Capture: capture,
            CanRetry: canRetry,
            Recovery: new RecorderRecoveryStatus(
                RecorderRecoveryAction.Retry,
                false,
                code,
                RecoveryState.Pending,
                AudioRetained: true));

        var result = RecoveryInboxSettlement.Describe(
            snapshot,
            (RecoveryInboxAction)actionValue,
            cancellationRequested: code == RecoveryResultCode.Cancelled);

        Assert.Contains(expectedGuidance, result.Message);
        Assert.Equal(hasCapture && canRetry,
            result.Message.Contains("current recording above", StringComparison.Ordinal));
    }

    [Fact]
    public void SavedAndCompletedSettlementMessagesTakePriorityOverRetainedAudioGuidance()
    {
        var saved = new RecorderSnapshot(
            Guid.NewGuid(), null, SessionState.Completed, 1,
            HistorySaved: true,
            Recovery: new RecorderRecoveryStatus(
                RecorderRecoveryAction.Retry,
                false,
                RecoveryResultCode.CleanupPending,
                RecoveryState.SavedCleanupPending,
                AudioRetained: true));
        var cleaned = saved with
        {
            Recovery = saved.Recovery! with
            {
                ResultCode = RecoveryResultCode.Success,
                CleanupCompleted = true,
                AudioRetained = false
            }
        };

        var savedResult = RecoveryInboxSettlement.Describe(saved, RecoveryInboxAction.Retry, false);
        var cleanedResult = RecoveryInboxSettlement.Describe(cleaned, RecoveryInboxAction.Retry, false);

        Assert.Equal("Transcript is saved; local recovery audio cleanup is still pending.", savedResult.Message);
        Assert.Equal("Transcript saved; local recovery audio cleanup completed.", cleanedResult.Message);
    }

    [Fact]
    public async Task DynamicAdmissionDisablesOnlyActionsWhileSafeListingStillWorks()
    {
        var lifetime = new TerminalOperations();
        using var recorderGate = new SemaphoreSlim(1, 1);
        var admission = true;
        var listCalls = 0;
        var flow = new RecoveryInboxFlow(
            lifetime,
            recorderGate,
            () => admission,
            (_, _) =>
            {
                listCalls++;
                return Task.FromResult(Success(Page(Summary(Selection(RecoveryState.Pending)), false, null)));
            });
        await flow.RefreshAsync();
        var item = Assert.Single(flow.Snapshot.Items);

        flow.RefreshActionAdmission();
        Assert.True(item.ActionControlsEnabled);

        admission = false;
        flow.RefreshActionAdmission();
        Assert.False(item.ActionControlsEnabled);
        await flow.RefreshAsync();
        Assert.Equal(2, listCalls);

        admission = true;
        Assert.True(recorderGate.Wait(0));
        try
        {
            flow.RefreshActionAdmission();
            Assert.False(Assert.Single(flow.Snapshot.Items).ActionControlsEnabled);
            await flow.RefreshAsync();
            Assert.Equal(3, listCalls);
        }
        finally { recorderGate.Release(); }

        flow.RefreshActionAdmission();
        Assert.True(Assert.Single(flow.Snapshot.Items).ActionControlsEnabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdmissionRaceReportsBusyInsteadOfSilentlySwallowingClick(bool occupyRecorderGate)
    {
        var lifetime = new TerminalOperations();
        using var recorderGate = new SemaphoreSlim(1, 1);
        var admission = true;
        var executes = 0;
        var flow = new RecoveryInboxFlow(
            lifetime,
            recorderGate,
            () => admission,
            (_, _) => Task.FromResult(Success(Page(Summary(Selection(RecoveryState.Pending)), false, null))));
        await flow.RefreshAsync();
        var item = Assert.Single(flow.Snapshot.Items);
        flow.RefreshActionAdmission();
        Assert.True(item.ActionControlsEnabled);

        if (occupyRecorderGate) Assert.True(recorderGate.Wait(0));
        else admission = false;
        try
        {
            var result = await flow.RunActionAsync(
                item,
                RecoveryInboxAction.Retry,
                _ => Task.FromResult(true),
                _ => { executes++; return Task.FromResult(new RecoveryInboxActionResult(RecoveryResultCode.Success, "wrong")); });

            Assert.Equal(RecoveryResultCode.Busy, result!.Code);
            Assert.Equal("Finish the current recording or local settings operation, then try this recovery action again.",
                flow.Snapshot.ActionStatus);
            Assert.Equal(0, executes);
        }
        finally
        {
            if (occupyRecorderGate) recorderGate.Release();
        }
    }

    [Fact]
    public async Task RefreshAndNextForwardOpaqueCursorAndInvalidatePriorPageSelection()
    {
        var lifetime = new TerminalOperations();
        using var recorderGate = new SemaphoreSlim(1, 1);
        var cursors = new List<string?>();
        var firstSelection = Selection(RecoveryState.Pending);
        var secondSelection = Selection(RecoveryState.SavedCleanupPending);
        var pages = new Queue<RecoveryListingResult>(
        [
            Success(Page(Summary(firstSelection), hasMore: true, nextCursor: "opaque::next/+==")),
            Success(Page(Summary(secondSelection), hasMore: false, nextCursor: null))
        ]);
        var flow = new RecoveryInboxFlow(
            lifetime,
            recorderGate,
            () => true,
            (cursor, _) =>
            {
                cursors.Add(cursor);
                return Task.FromResult(pages.Dequeue());
            });

        await flow.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(2));
        var first = Assert.Single(flow.Snapshot.Items);
        Assert.Same(firstSelection, first.Summary.Selection);

        await flow.NextAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(new string?[] { null, "opaque::next/+==" }, cursors);
        Assert.False(flow.IsCurrent(first));
        Assert.Same(secondSelection, Assert.Single(flow.Snapshot.Items).Summary.Selection);
        Assert.True(flow.Snapshot.CanGoBack);
        Assert.False(flow.Snapshot.CanGoForward);
    }

    [Fact]
    public async Task NewRefreshCancelsOlderOwnerAndRejectsItsLatePage()
    {
        var lifetime = new TerminalOperations();
        using var recorderGate = new SemaphoreSlim(1, 1);
        var firstEntered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<RecoveryListingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newestSelection = Selection(RecoveryState.Pending);
        var calls = 0;
        var flow = new RecoveryInboxFlow(lifetime, recorderGate, () => true, (cursor, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstEntered.TrySetResult(token);
                return releaseFirst.Task;
            }
            return Task.FromResult(Success(Page(Summary(newestSelection), false, null)));
        });

        var older = flow.RefreshAsync();
        var olderToken = await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await flow.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(olderToken.IsCancellationRequested);
        Assert.Same(newestSelection, Assert.Single(flow.Snapshot.Items).Summary.Selection);

        releaseFirst.TrySetResult(Success(Page(Summary(Selection(RecoveryState.Pending)), false, null)));
        await older.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(newestSelection, Assert.Single(flow.Snapshot.Items).Summary.Selection);
    }

    [Fact]
    public async Task PreviousLoadsThePriorOpaqueCursorWithoutReconstructingIt()
    {
        var lifetime = new TerminalOperations();
        using var recorderGate = new SemaphoreSlim(1, 1);
        var cursors = new List<string?>();
        var pages = new Queue<RecoveryListingResult>(
        [
            Success(Page(Summary(Selection(RecoveryState.Pending)), true, "cursor-two")),
            Success(Page(Summary(Selection(RecoveryState.Pending)), false, null)),
            Success(Page(Summary(Selection(RecoveryState.Pending)), true, "cursor-two"))
        ]);
        var flow = new RecoveryInboxFlow(lifetime, recorderGate, () => true, (cursor, _) =>
        {
            cursors.Add(cursor);
            return Task.FromResult(pages.Dequeue());
        });

        await flow.RefreshAsync();
        await flow.NextAsync();
        await flow.PreviousAsync();

        Assert.Equal(new string?[] { null, "cursor-two", null }, cursors);
        Assert.False(flow.Snapshot.CanGoBack);
        Assert.True(flow.Snapshot.CanGoForward);
    }

    [Fact]
    public async Task EmptySuccessFailureAndUnavailableRowsRemainDistinct()
    {
        var lifetime = new TerminalOperations();
        using var recorderGate = new SemaphoreSlim(1, 1);
        var results = new Queue<RecoveryListingResult>(
        [
            Success(new RecoveryPage(Array.Empty<RecoverySummary>(), false, null)),
            new(RecoveryResultCode.UnavailableMetadata, "safe listing failure", null),
            Success(Page(new RecoverySummary(null, "unknown", "", null, false, null), false, null))
        ]);
        var flow = new RecoveryInboxFlow(lifetime, recorderGate, () => true,
            (_, _) => Task.FromResult(results.Dequeue()));

        await flow.RefreshAsync();
        Assert.Equal(RecoveryInboxLoadState.Empty, flow.Snapshot.LoadState);

        await flow.RefreshAsync();
        Assert.Equal(RecoveryInboxLoadState.Failed, flow.Snapshot.LoadState);
        Assert.Empty(flow.Snapshot.Items);

        await flow.RefreshAsync();
        var unavailable = Assert.Single(flow.Snapshot.Items);
        Assert.Equal(RecoveryInboxLoadState.Ready, flow.Snapshot.LoadState);
        Assert.Equal(RecoveryInboxAllowedActions.None, unavailable.AllowedActions);
    }

    [Fact]
    public async Task AvailableRowsExposeOnlyActionsAllowedByTheirExactState()
    {
        var lifetime = new TerminalOperations();
        using var recorderGate = new SemaphoreSlim(1, 1);
        var pending = Selection(RecoveryState.Pending);
        var saved = Selection(RecoveryState.SavedCleanupPending);
        var discardRequested = Selection(RecoveryState.DiscardRequested);
        var mismatched = Selection(RecoveryState.Pending);
        var page = new RecoveryPage(
        [
            Summary(pending),
            Summary(saved),
            Summary(discardRequested),
            new(DateTimeOffset.UtcNow, "local-provider", "general", RecoveryState.SavedCleanupPending, true, mismatched),
            new(DateTimeOffset.UtcNow, "local-provider", "general", RecoveryState.Pending, false, pending)
        ], false, null);
        var flow = new RecoveryInboxFlow(lifetime, recorderGate, () => true,
            (_, _) => Task.FromResult(Success(page)));

        await flow.RefreshAsync();

        Assert.Equal(
        [
            RecoveryInboxAllowedActions.Retry | RecoveryInboxAllowedActions.Discard,
            RecoveryInboxAllowedActions.Cleanup,
            RecoveryInboxAllowedActions.Cleanup,
            RecoveryInboxAllowedActions.None,
            RecoveryInboxAllowedActions.None
        ], flow.Snapshot.Items.Select(item => item.AllowedActions));
    }

    [Fact]
    public async Task ReservationPrecedesConfirmationAndCancellationStartsNoDestructiveCall()
    {
        var lifetime = new TerminalOperations();
        using var recorderGate = new SemaphoreSlim(1, 1);
        var selection = Selection(RecoveryState.Pending);
        var confirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var flow = LoadedFlow(lifetime, recorderGate, Summary(selection));
        await flow.RefreshAsync();
        var item = Assert.Single(flow.Snapshot.Items);
        var executes = 0;

        var operation = flow.RunActionAsync(
            item,
            RecoveryInboxAction.Discard,
            _ => confirmation.Task,
            _ =>
            {
                executes++;
                return Task.FromResult(new RecoveryInboxActionResult(RecoveryResultCode.Success, "discarded"));
            });

        Assert.True(flow.ActionBusy);
        Assert.Equal(0, recorderGate.CurrentCount);
        Assert.False(operation.IsCompleted);
        Assert.Null(await flow.RunActionAsync(item, RecoveryInboxAction.Discard,
            _ => Task.FromResult(true),
            _ => throw new InvalidOperationException("overlap must not execute")));

        confirmation.TrySetResult(false);
        Assert.Null(await operation.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, executes);
        Assert.False(flow.ActionBusy);
        Assert.Equal(1, recorderGate.CurrentCount);
    }

    [Fact]
    public async Task StopRetryCancelsOnlyItsOwnedTokenAndReleasesAdmissionAfterSettlement()
    {
        var lifetime = new TerminalOperations();
        using var recorderGate = new SemaphoreSlim(1, 1);
        var selection = Selection(RecoveryState.Pending);
        var flow = LoadedFlow(lifetime, recorderGate, Summary(selection));
        await flow.RefreshAsync();
        var item = Assert.Single(flow.Snapshot.Items);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSettlement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var operation = flow.RunActionAsync(
            item,
            RecoveryInboxAction.Retry,
            _ => Task.FromResult(true),
            async execution =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, execution.Token); }
                catch (OperationCanceledException) when (execution.Token.IsCancellationRequested)
                {
                    cancellationObserved.TrySetResult();
                }
                await allowSettlement.Task;
                return new(RecoveryResultCode.Cancelled, "Retry stopped; local audio was kept.",
                    RecoveryState.Pending, AudioRetained: true);
            });

        Assert.False(operation.IsCompleted);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        flow.StopRetry();
        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, recorderGate.CurrentCount);
        Assert.True(flow.ActionBusy);

        allowSettlement.TrySetResult();
        var result = await operation.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(RecoveryResultCode.Cancelled, result!.Code);
        Assert.True(result.AudioRetained);
        Assert.Equal(1, recorderGate.CurrentCount);
        Assert.False(flow.ActionBusy);
    }

    [Fact]
    public async Task ActionUsesCurrentImmutableSelectionAndRejectsWrongOrStaleAction()
    {
        var lifetime = new TerminalOperations();
        using var recorderGate = new SemaphoreSlim(1, 1);
        var selection = Selection(RecoveryState.Pending);
        var flow = LoadedFlow(lifetime, recorderGate, Summary(selection));
        await flow.RefreshAsync();
        var stale = Assert.Single(flow.Snapshot.Items);
        var calls = 0;

        Assert.Null(await flow.RunActionAsync(stale, RecoveryInboxAction.Cleanup,
            _ => Task.FromResult(true),
            _ => { calls++; return Task.FromResult(new RecoveryInboxActionResult(RecoveryResultCode.Success, "wrong")); }));

        await flow.RefreshAsync();
        Assert.Null(await flow.RunActionAsync(stale, RecoveryInboxAction.Retry,
            _ => Task.FromResult(true),
            _ => { calls++; return Task.FromResult(new RecoveryInboxActionResult(RecoveryResultCode.Success, "stale")); }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task SuccessfulActionStatusSurvivesFailedFollowUpRefresh()
    {
        var lifetime = new TerminalOperations();
        using var recorderGate = new SemaphoreSlim(1, 1);
        var selection = Selection(RecoveryState.SavedCleanupPending);
        var listings = new Queue<RecoveryListingResult>(
        [
            Success(Page(Summary(selection), false, null)),
            new(RecoveryResultCode.UnavailableMetadata, "Unfinished recordings could not refresh.", null)
        ]);
        var flow = new RecoveryInboxFlow(lifetime, recorderGate, () => true,
            (_, _) => Task.FromResult(listings.Dequeue()));
        await flow.RefreshAsync();

        var result = await flow.RunActionAsync(
            Assert.Single(flow.Snapshot.Items),
            RecoveryInboxAction.Cleanup,
            _ => Task.FromResult(true),
            _ => Task.FromResult(new RecoveryInboxActionResult(
                RecoveryResultCode.Success,
                "Saved transcript kept; local audio cleanup completed.",
                RecoveryState.SavedCleanupPending,
                HistoryCommitted: true,
                CleanupCompleted: true)));

        Assert.Equal(RecoveryResultCode.Success, result!.Code);
        Assert.Equal(RecoveryInboxLoadState.Failed, flow.Snapshot.LoadState);
        Assert.Equal("Saved transcript kept; local audio cleanup completed.", flow.Snapshot.ActionStatus);
        Assert.Equal("Unfinished recordings could not refresh.", flow.Snapshot.ListStatus);
        Assert.Equal(1, recorderGate.CurrentCount);
    }

    [Fact]
    public async Task CloseCancelsOwnersAndPreventsLateListOrActionPublication()
    {
        var lifetime = new TerminalOperations();
        using var recorderGate = new SemaphoreSlim(1, 1);
        var selection = Selection(RecoveryState.Pending);
        var first = Success(Page(Summary(selection), false, null));
        var slowList = new TaskCompletionSource<RecoveryListingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        CancellationToken lateListToken = default;
        var flow = new RecoveryInboxFlow(lifetime, recorderGate, () => true, (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1) return Task.FromResult(first);
            lateListToken = token;
            return slowList.Task;
        });
        await flow.RefreshAsync();
        var item = Assert.Single(flow.Snapshot.Items);
        var lateList = flow.RefreshAsync();

        flow.Close();
        Assert.True(lateListToken.IsCancellationRequested);
        slowList.TrySetResult(Success(Page(Summary(Selection(RecoveryState.Pending)), false, null)));
        await lateList.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(RecoveryInboxLoadState.Closed, flow.Snapshot.LoadState);
        Assert.Empty(flow.Snapshot.Items);

        Assert.Null(await flow.RunActionAsync(item, RecoveryInboxAction.Retry,
            _ => Task.FromResult(true),
            _ => throw new InvalidOperationException("closed flow must not execute")));
    }

    [Fact]
    public async Task CloseCancelsActiveActionButReleasesRecorderGateOnlyAfterItsLateSettlement()
    {
        var lifetime = new TerminalOperations();
        using var recorderGate = new SemaphoreSlim(1, 1);
        var flow = LoadedFlow(lifetime, recorderGate, Summary(Selection(RecoveryState.Pending)));
        await flow.RefreshAsync();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var action = flow.RunActionAsync(
            Assert.Single(flow.Snapshot.Items),
            RecoveryInboxAction.Retry,
            _ => Task.FromResult(true),
            async execution =>
            {
                entered.TrySetResult(execution.Token);
                await release.Task;
                return new(RecoveryResultCode.Success, "late success", CleanupCompleted: true);
            });
        var actionToken = await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        flow.Close();

        Assert.True(actionToken.IsCancellationRequested);
        Assert.Equal(RecoveryInboxLoadState.Closed, flow.Snapshot.LoadState);
        Assert.Equal(0, recorderGate.CurrentCount);
        release.TrySetResult();
        await action.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, recorderGate.CurrentCount);
        Assert.Equal(RecoveryInboxLoadState.Closed, flow.Snapshot.LoadState);
        Assert.Null(flow.Snapshot.ActionStatus);
        Assert.Empty(flow.Snapshot.Items);
    }

    private static RecoveryInboxFlow LoadedFlow(
        TerminalOperations lifetime,
        SemaphoreSlim recorderGate,
        RecoverySummary summary) =>
        new(lifetime, recorderGate, () => true,
            (_, _) => Task.FromResult(Success(Page(summary, false, null))));

    private static RecoverySelection Selection(RecoveryState state) =>
        new(Guid.NewGuid(), Guid.NewGuid(), state);

    private static RecoverySummary Summary(RecoverySelection selection) =>
        new(new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero), "local-provider", "general",
            selection.State, true, selection);

    private static RecoveryPage Page(RecoverySummary item, bool hasMore, string? nextCursor) =>
        new(new[] { item }, hasMore, nextCursor);

    private static RecoveryListingResult Success(RecoveryPage page) =>
        new(RecoveryResultCode.Success, "loaded", page);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("The expected bounded condition was not reached.");
            await Task.Yield();
        }
    }
}
