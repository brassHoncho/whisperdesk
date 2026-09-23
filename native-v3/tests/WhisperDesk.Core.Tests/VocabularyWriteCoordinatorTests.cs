using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class VocabularyWriteCoordinatorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupReadFailureLeavesThePrecreatedCoordinatorSafe(bool failEntryRead)
    {
        var state = new VocabularyEditorState("general", null);
        using var uiDataGate = new SemaphoreSlim(1, 1);
        var coordinator = new VocabularyWriteCoordinator(uiDataGate, state, () => false, () => false);
        var entryReads = 0;
        var settingReads = 0;

        await Assert.ThrowsAsync<IOException>(() => coordinator.InitializeStartupAsync(
            () =>
            {
                entryReads++;
                return failEntryRead
                    ? Task.FromException<IReadOnlyList<VocabularyEntry>>(new IOException("synthetic entry read failure"))
                    : Task.FromResult<IReadOnlyList<VocabularyEntry>>([]);
            },
            () =>
            {
                settingReads++;
                return Task.FromException<string?>(new IOException("synthetic setting read failure"));
            }));

        Assert.Equal(1, entryReads);
        Assert.Equal(failEntryRead ? 0 : 1, settingReads);
        Assert.Equal(1, uiDataGate.CurrentCount);
        Assert.Equal("general", state.CurrentProfile);
        Assert.Null(state.RememberedProfile);

        var drain = coordinator.FreezeForTransfer();
        await coordinator.DrainPendingAsync();
        Assert.True(drain.IsCompletedSuccessfully);
        coordinator.EndTransfer();

        Assert.True(state.TryBeginEntryWrite("after", "failure", out var ticket, out _));
        var commits = 0;
        await coordinator.StartAsync<object?>(
            ticket,
            () => { commits++; return Task.CompletedTask; },
            () => Task.FromResult<object?>(null),
            _ => state.CompleteEntryWrite(ticket, committed: true, refreshed: true),
            _ => throw new Xunit.Sdk.XunitException("The post-failure write must not fail."),
            () => throw new Xunit.Sdk.XunitException("The post-failure write must not abort."),
            () => { });

        Assert.Equal(1, commits);
        Assert.False(state.IsMutationPending);
    }

    [Fact]
    public async Task TransferDrainUsesTheFullAdmittedTaskThroughCommitRefreshAndPublication()
    {
        var state = new VocabularyEditorState("general", "general");
        Assert.True(state.TryBeginEntryWrite("spoken", "replacement", out var ticket, out _));
        using var uiDataGate = new SemaphoreSlim(0, 1);
        var dataBusy = false;
        var commitStarted = NewBarrier();
        var releaseCommit = NewBarrier();
        var refreshStarted = NewBarrier();
        var releaseRefresh = NewBarrier();
        var trace = new List<string>();
        var coordinator = new VocabularyWriteCoordinator(uiDataGate, state, () => false, () => dataBusy);

        var pending = coordinator.StartAsync(
            ticket,
            async () =>
            {
                trace.Add("commit");
                commitStarted.SetResult();
                await releaseCommit.Task;
            },
            async () =>
            {
                trace.Add("refresh");
                refreshStarted.SetResult();
                await releaseRefresh.Task;
                return "snapshot";
            },
            result =>
            {
                Assert.True(result.Refreshed);
                Assert.Equal("snapshot", result.Snapshot);
                Assert.Null(result.RefreshError);
                trace.Add("publish");
            },
            _ => trace.Add("failure"),
            () => trace.Add("aborted"),
            () => trace.Add("settled"));

        dataBusy = true;
        var captured = coordinator.FreezeForTransfer();
        Assert.Same(pending, captured);
        var drain = coordinator.DrainPendingAsync();
        Assert.False(drain.IsCompleted);
        Assert.False(state.TryBeginEntryWrite("later", "later", out _, out _));

        uiDataGate.Release();
        await commitStarted.Task;
        Assert.False(drain.IsCompleted);
        releaseCommit.SetResult();
        await refreshStarted.Task;
        Assert.False(drain.IsCompleted);
        releaseRefresh.SetResult();
        await drain;

        Assert.Equal(["commit", "refresh", "publish", "settled"], trace);
        Assert.False(state.IsMutationPending);
        coordinator.EndTransfer();
        Assert.True(state.TryBeginEntryWrite("later", "later", out _, out _));
    }

    [Fact]
    public async Task TerminalBeforeGatePreventsCommitAndReleasesGateAndSlot()
    {
        var state = new VocabularyEditorState("general", "general");
        Assert.True(state.TryBeginEntryWrite("spoken", "replacement", out var ticket, out _));
        using var uiDataGate = new SemaphoreSlim(0, 1);
        var terminal = false;
        var commits = 0;
        var publications = 0;
        var coordinator = new VocabularyWriteCoordinator(uiDataGate, state, () => terminal, () => false);
        var pending = coordinator.StartAsync(
            ticket,
            () => { commits++; return Task.CompletedTask; },
            () => Task.FromResult("snapshot"),
            _ => publications++,
            _ => publications++,
            () => publications++,
            () => { });

        terminal = true;
        uiDataGate.Release();
        await pending;

        Assert.Equal(0, commits);
        Assert.Equal(0, publications);
        Assert.False(state.IsMutationPending);
        Assert.Equal(1, uiDataGate.CurrentCount);
    }

    [Fact]
    public async Task TerminalDuringStartedCommitDrainsCommitWithoutRefreshOrPublication()
    {
        var state = new VocabularyEditorState("general", "general");
        Assert.True(state.TryBeginEntryWrite("spoken", "replacement", out var ticket, out _));
        using var uiDataGate = new SemaphoreSlim(1, 1);
        var terminal = false;
        var commitStarted = NewBarrier();
        var releaseCommit = NewBarrier();
        var refreshes = 0;
        var publications = 0;
        var coordinator = new VocabularyWriteCoordinator(uiDataGate, state, () => terminal, () => false);

        var pending = coordinator.StartAsync(
            ticket,
            async () =>
            {
                commitStarted.SetResult();
                await releaseCommit.Task;
            },
            () => { refreshes++; return Task.FromResult("snapshot"); },
            _ => publications++,
            _ => publications++,
            () => publications++,
            () => { });

        await commitStarted.Task;
        terminal = true;
        releaseCommit.SetResult();
        await pending;

        Assert.Equal(0, refreshes);
        Assert.Equal(0, publications);
        Assert.False(state.IsMutationPending);
        Assert.Equal(1, uiDataGate.CurrentCount);
    }

    [Fact]
    public async Task CommitAndRefreshFailuresUseDistinctCallbacksAndNeverStickAdmission()
    {
        var state = new VocabularyEditorState("general", "general");
        Assert.True(state.TryBeginEntryWrite("first", "1", out var failedCommit, out _));
        using var uiDataGate = new SemaphoreSlim(1, 1);
        var commitFailures = 0;
        var committedPublications = 0;
        var coordinator = new VocabularyWriteCoordinator(uiDataGate, state, () => false, () => false);

        await coordinator.StartAsync<string>(
            failedCommit,
            () => Task.FromException(new IOException("synthetic commit failure")),
            () => Task.FromResult("must not refresh"),
            _ => committedPublications++,
            error => { Assert.Equal("synthetic commit failure", error.Message); commitFailures++; },
            () => { },
            () => { });

        Assert.Equal(1, commitFailures);
        Assert.Equal(0, committedPublications);
        Assert.True(state.TryBeginEntryWrite("second", "2", out var refreshFailure, out _));

        await coordinator.StartAsync<string>(
            refreshFailure,
            () => Task.CompletedTask,
            () => Task.FromException<string>(new IOException("synthetic refresh failure")),
            result =>
            {
                Assert.False(result.Refreshed);
                Assert.Null(result.Snapshot);
                Assert.Equal("synthetic refresh failure", result.RefreshError?.Message);
                committedPublications++;
            },
            _ => commitFailures++,
            () => { },
            () => { });

        Assert.Equal(1, commitFailures);
        Assert.Equal(1, committedPublications);
        Assert.False(state.IsMutationPending);
        Assert.Equal(1, uiDataGate.CurrentCount);
        Assert.True(state.TryBeginEntryWrite("third", "3", out _, out _));
    }

    [Fact]
    public async Task ProfileSelectionsStayOrderedThroughTheProductionPendingTask()
    {
        var state = new VocabularyEditorState("general", "general");
        Assert.True(state.TryBeginProfileSelection("first", out var first));
        using var uiDataGate = new SemaphoreSlim(1, 1);
        var releaseFirst = NewBarrier();
        var stored = "general";
        var coordinator = new VocabularyWriteCoordinator(uiDataGate, state, () => false, () => false);
        var firstPending = coordinator.StartAsync<object?>(
            first,
            async () => { await releaseFirst.Task; stored = first.Profile; },
            () => Task.FromResult<object?>(null),
            _ => Assert.True(state.CompleteProfileSuccess(first)),
            _ => throw new Xunit.Sdk.XunitException("The first profile write must not fail."),
            () => throw new Xunit.Sdk.XunitException("The first profile write must not abort."),
            () => { });

        Assert.False(state.TryBeginProfileSelection("second", out _));
        releaseFirst.SetResult();
        await firstPending;
        Assert.Equal("first", stored);
        Assert.True(state.TryBeginProfileSelection("second", out var second));

        await coordinator.StartAsync<object?>(
            second,
            () => { stored = second.Profile; return Task.CompletedTask; },
            () => Task.FromResult<object?>(null),
            _ => Assert.True(state.CompleteProfileSuccess(second)),
            _ => throw new Xunit.Sdk.XunitException("The second profile write must not fail."),
            () => throw new Xunit.Sdk.XunitException("The second profile write must not abort."),
            () => { });

        Assert.Equal("second", stored);
        Assert.Equal("second", state.CurrentProfile);
        Assert.Equal("second", state.RememberedProfile);
    }

    private static TaskCompletionSource NewBarrier() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}
