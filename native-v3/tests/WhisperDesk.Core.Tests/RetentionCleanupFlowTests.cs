using WhisperDesk.Core;
using WhisperDesk_App;

namespace WhisperDesk.Core.Tests;

public sealed class RetentionCleanupFlowTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "WhisperDeskRetentionCleanupFlowTests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" 1")]
    [InlineData("1 ")]
    [InlineData("+1")]
    [InlineData("-1")]
    [InlineData("1.0")]
    [InlineData("1e2")]
    [InlineData("1,000")]
    [InlineData("one")]
    [InlineData("١")]
    [InlineData("１２")]
    [InlineData("000001")]
    [InlineData("0")]
    [InlineData("00000")]
    [InlineData("36501")]
    public void RawDayParserRejectsAnythingExceptOneToFiveAsciiDigitsInRange(string? value)
    {
        Assert.False(RetentionCleanupInput.TryParseDays(value, out _));
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("00001", 1)]
    [InlineData("03650", 3650)]
    [InlineData("36500", 36_500)]
    public void RawDayParserAcceptsAsciiBoundsAndInRangeLeadingZeros(string value, int expected)
    {
        Assert.True(RetentionCleanupInput.TryParseDays(value, out var days));
        Assert.Equal(expected, days);
    }

    [Fact]
    public void ProductionInputDecisionDoesNotReuseAValidValueAfterRawTextBecomesInvalid()
    {
        var valid = RetentionCleanupInput.Decide(
            explicitAge: true,
            currentText: "30",
            normalAdmission: true,
            unknownReviewed: true);
        var invalid = RetentionCleanupInput.Decide(
            explicitAge: true,
            currentText: "30x",
            normalAdmission: true,
            unknownReviewed: true);

        Assert.True(valid.CanPreview);
        Assert.Equal(30, valid.Days);
        Assert.False(invalid.CanPreview);
        Assert.Null(invalid.Days);
    }

    [Theory]
    [InlineData(false, 1, "anything", true, false, false)]
    [InlineData(true, 1, "data", false, true, false)]
    [InlineData(true, 1, "privacy", false, true, true)]
    [InlineData(true, 2, "privacy", false, true, false)]
    [InlineData(true, 2, "data", false, true, true)]
    [InlineData(true, 2, null, false, false, true)]
    [InlineData(true, 2, "privacy", false, false, true)]
    [InlineData(true, 2, null, true, false, true)]
    public void BusyNavigationKeepsOnlyTheMappedActiveSurface(
        bool busy,
        int surfaceValue,
        string? selectedTag,
        bool settingsSelected,
        bool ordinaryMenuItem,
        bool expectedRedirect)
    {
        var surface = (DataOperationSurface)surfaceValue;

        Assert.Equal(
            expectedRedirect,
            DataOperationNavigation.ShouldRedirect(
                busy,
                surface,
                selectedTag,
                settingsSelected,
                ordinaryMenuItem));
    }

    [Theory]
    [InlineData(1, "data")]
    [InlineData(2, "privacy")]
    public void DataOperationSurfaceMapsToTheStatusAndCancelDestination(int surfaceValue, string expectedTag)
    {
        Assert.Equal(expectedTag, DataOperationNavigation.ActiveTag((DataOperationSurface)surfaceValue));
    }

    [Fact]
    public void ConfirmationCopyUsesFrozenPreviewCountsCutoffAndRequiredLimits()
    {
        var evaluated = new DateTimeOffset(2026, 9, 9, 15, 14, 13, TimeSpan.Zero).AddTicks(1_234_567);
        var request = HistoryRetentionRequest.Create(HistoryRetentionPolicy.KeepDays(3), evaluated);
        var preview = Ready(request, candidates: 12, unusable: 4);

        var copy = RetentionCleanupText.Confirmation(preview);

        Assert.StartsWith(
            "12 transcripts were older than 2026-09-06 15:14:13.1234567 UTC in this preview. Transcripts at that instant or later are kept.\n\n" +
            "4 rows with unusable metadata will be kept. No transcript text was loaded for this preview.",
            copy);
        Assert.Contains("Vocabulary, snippets, settings, license, recordings and recovery audio, the old app's database and backups stay unchanged.", copy);
        Assert.Contains("This action cannot be undone here. It is not secure erasure; copies may remain in SQLite storage, journals and backups.", copy);
        Assert.Equal("Delete 12 transcripts", RetentionCleanupText.PrimaryButton(preview));
    }

    [Fact]
    public void OutcomeCopyNeverInventsCountsAndSanitizesRefusalDetails()
    {
        Assert.Equal(
            "Deleted 4 transcripts. 1 previewed rows were already missing; 2 had changed and were kept.",
            RetentionCleanupText.Status(new(
                RetentionCleanupStatusKind.Committed,
                ApplyResult: Committed(4, 1, 2))));
        Assert.Equal(
            "Cleanup was refused; this attempt deleted nothing. Preview again before trying another cleanup. The local history database changed after the preview.",
            RetentionCleanupText.Status(new(
                RetentionCleanupStatusKind.Refused,
                ApplyResult: new(
                    HistoryRetentionApplyStatus.Refused,
                    HistoryRetentionRefusal.DatabaseChanged,
                    null,
                    null,
                    null))));
        Assert.Equal(
            "Cleanup outcome is unknown. Some or all selected history may have been deleted. Refresh and review History before starting a new cleanup.",
            RetentionCleanupText.Status(new(RetentionCleanupStatusKind.OutcomeUnknown)));
        Assert.Equal("No matching history", RetentionCleanupText.Status(new(RetentionCleanupStatusKind.NoMatchingHistory)));
        Assert.Equal(
            "This history exceeds the safe cleanup limit. Nothing was deleted. Cleanup is unavailable for this preview.",
            RetentionCleanupText.Status(new(RetentionCleanupStatusKind.LimitExceeded)));
    }

    [Fact]
    public async Task ReadyPreviewUsesFixedClockAndExactPreviewOnceInRequiredOrder()
    {
        var trace = new List<string>();
        var lifetime = new TerminalOperations();
        using var cancellation = new CancellationTokenSource();
        var instant = new DateTimeOffset(2026, 9, 9, 15, 14, 13, 123, TimeSpan.Zero).AddTicks(4567);
        HistoryRetentionPreview? returnedPreview = null;
        HistoryRetentionPreview? confirmedPreview = null;
        HistoryRetentionPreview? appliedPreview = null;
        var statuses = new List<RetentionCleanupStatus>();
        var flow = new RetentionCleanupFlow(
            lifetime,
            new FixedTimeProvider(instant),
            () => { trace.Add("begin"); return cancellation.Token; },
            _ => { trace.Add("drain"); return Task.CompletedTask; },
            (request, _) =>
            {
                trace.Add("preview");
                Assert.Equal(instant, request.EvaluatedAtUtc);
                Assert.Equal(instant.AddDays(-3), request.CutoffUtc);
                return Task.FromResult(returnedPreview = Ready(request, candidates: 2, unusable: 1));
            },
            preview => { trace.Add("confirm"); confirmedPreview = preview; return Task.FromResult(true); },
            (preview, _) =>
            {
                trace.Add("apply");
                appliedPreview = preview;
                return Task.FromResult(Committed(2, 0, 0));
            },
            () => { trace.Add("refresh"); return Task.CompletedTask; },
            () => { trace.Add("end"); return Task.CompletedTask; },
            status => statuses.Add(status));

        var result = await flow.RunAsync(3);

        Assert.Equal(["begin", "drain", "preview", "confirm", "apply", "refresh", "end"], trace);
        Assert.Same(returnedPreview, confirmedPreview);
        Assert.Same(returnedPreview, appliedPreview);
        Assert.Equal(RetentionCleanupStatusKind.Committed, result.Kind);
        Assert.Equal(2, result.ApplyResult?.DeletedRows);
        Assert.Contains(statuses, item => item.Kind == RetentionCleanupStatusKind.AwaitingConfirmation && ReferenceEquals(item.Preview, returnedPreview));
        Assert.Contains(statuses, item => item.Kind == RetentionCleanupStatusKind.Committed && item.ApplyResult?.DeletedRows == 2);
    }

    [Theory]
    [InlineData(HistoryRetentionPreviewStatus.PreserveForever, 0, true, (int)RetentionCleanupStatusKind.NoMatchingHistory)]
    [InlineData(HistoryRetentionPreviewStatus.Ready, 0, true, (int)RetentionCleanupStatusKind.NoMatchingHistory)]
    [InlineData(HistoryRetentionPreviewStatus.Ready, 2, false, (int)RetentionCleanupStatusKind.LimitExceeded)]
    [InlineData(HistoryRetentionPreviewStatus.LimitExceeded, -1, false, (int)RetentionCleanupStatusKind.LimitExceeded)]
    public async Task NonActionablePreviewNeverConfirmsOrApplies(
        HistoryRetentionPreviewStatus previewStatus,
        int candidateCount,
        bool complete,
        int expectedValue)
    {
        var confirmCalls = 0;
        var applyCalls = 0;
        var request = HistoryRetentionRequest.Create(HistoryRetentionPolicy.KeepDays(7), DateTimeOffset.UnixEpoch.AddDays(20));
        var preview = new HistoryRetentionPreview(
            request,
            previewStatus,
            scannedRows: 2,
            candidateCount: candidateCount < 0 ? null : candidateCount,
            preservedUnusableMetadataRows: 0,
            countsComplete: complete);
        var flow = FakeFlow(
            preview: (_, _) => Task.FromResult(preview),
            confirm: _ => { confirmCalls++; return Task.FromResult(true); },
            apply: (_, _) => { applyCalls++; return Task.FromResult(Committed(0, 0, 0)); });

        var result = await flow.RunAsync(7);

        Assert.Equal((RetentionCleanupStatusKind)expectedValue, result.Kind);
        Assert.Equal(0, confirmCalls);
        Assert.Equal(0, applyCalls);
    }

    [Fact]
    public async Task CancellationDuringDrainWaitsForSettlementEndAndLeaseDisposal()
    {
        using var cancellation = new CancellationTokenSource();
        var lifetime = new TerminalOperations();
        var drainStarted = Barrier();
        var releaseDrain = Barrier();
        var endCalls = 0;
        var previewCalls = 0;
        var flow = new RetentionCleanupFlow(
            lifetime,
            TimeProvider.System,
            () => cancellation.Token,
            async _ => { drainStarted.SetResult(); await releaseDrain.Task; cancellation.Token.ThrowIfCancellationRequested(); },
            (_, _) => { previewCalls++; throw new Xunit.Sdk.XunitException("Preview must not run after cancellation."); },
            _ => Task.FromResult(true),
            (_, _) => Task.FromResult(Committed(1, 0, 0)),
            () => Task.CompletedTask,
            () => { endCalls++; return Task.CompletedTask; },
            _ => { });

        var running = flow.RunAsync(1);
        await drainStarted.Task;
        var closing = lifetime.CloseAsync();
        cancellation.Cancel();
        Assert.False(running.IsCompleted);
        Assert.False(closing.IsCompleted);

        releaseDrain.SetResult();
        var result = await running;
        await closing;

        Assert.Equal(RetentionCleanupStatusKind.Cancelled, result.Kind);
        Assert.Equal(0, previewCalls);
        Assert.Equal(1, endCalls);
    }

    [Fact]
    public async Task CancelledPrimaryAndLatePrimaryAfterTerminalNeverApply()
    {
        foreach (var closeTerminal in new[] { false, true })
        {
            using var cancellation = new CancellationTokenSource();
            var lifetime = new TerminalOperations();
            var dialogEntered = Barrier();
            var dialogResult = Barrier<bool>();
            var applyCalls = 0;
            var flow = FakeFlow(
                lifetime: lifetime,
                begin: () => cancellation.Token,
                confirm: async _ => { dialogEntered.SetResult(); return await dialogResult.Task; },
                apply: (_, _) => { applyCalls++; return Task.FromResult(Committed(1, 0, 0)); });
            var running = flow.RunAsync(1);
            await dialogEntered.Task;
            Task? closing = null;
            if (closeTerminal) closing = lifetime.CloseAsync();
            else cancellation.Cancel();
            dialogResult.SetResult(true);

            var result = await running;
            if (closing is not null) await closing;

            Assert.Equal(RetentionCleanupStatusKind.Cancelled, result.Kind);
            Assert.Equal(0, applyCalls);
        }
    }

    [Fact]
    public async Task DeclinedConfirmationDoesNotApplyAndSettlesAsDeclined()
    {
        var applyCalls = 0;
        var flow = FakeFlow(
            confirm: _ => Task.FromResult(false),
            apply: (_, _) => { applyCalls++; return Task.FromResult(Committed(1, 0, 0)); });

        var result = await flow.RunAsync(1);

        Assert.Equal(RetentionCleanupStatusKind.Declined, result.Kind);
        Assert.Equal(0, applyCalls);
    }

    [Fact]
    public async Task CommittedResultSurvivesLateCancelAndRefreshFailure()
    {
        using var cancellation = new CancellationTokenSource();
        var statuses = new List<RetentionCleanupStatus>();
        var endCalls = 0;
        var flow = FakeFlow(
            begin: () => cancellation.Token,
            apply: (_, _) =>
            {
                cancellation.Cancel();
                return Task.FromResult(Committed(4, 1, 2));
            },
            refresh: () => Task.FromException(new IOException("synthetic refresh failure")),
            end: () => { endCalls++; return Task.CompletedTask; },
            publish: item => statuses.Add(item));

        var result = await flow.RunAsync(1);

        Assert.Equal(RetentionCleanupStatusKind.Committed, result.Kind);
        Assert.Equal(4, result.ApplyResult?.DeletedRows);
        Assert.IsType<IOException>(result.RefreshError);
        Assert.Equal(1, endCalls);
        var committedIndex = statuses.FindIndex(item => item.Kind == RetentionCleanupStatusKind.Committed);
        var warningIndex = statuses.FindIndex(item => item.Kind == RetentionCleanupStatusKind.RefreshFailed);
        Assert.True(committedIndex >= 0 && warningIndex > committedIndex);
        Assert.Equal(4, statuses[warningIndex].ApplyResult?.DeletedRows);
    }

    [Theory]
    [InlineData(HistoryRetentionApplyStatus.Refused, (int)RetentionCleanupStatusKind.Refused)]
    [InlineData(HistoryRetentionApplyStatus.OutcomeUnknown, (int)RetentionCleanupStatusKind.OutcomeUnknown)]
    public async Task RefusedAndUnknownNeverRefreshOrRetry(
        HistoryRetentionApplyStatus applyStatus,
        int expectedValue)
    {
        var applyCalls = 0;
        var refreshCalls = 0;
        var outcome = applyStatus == HistoryRetentionApplyStatus.Refused
            ? new HistoryRetentionApplyResult(applyStatus, HistoryRetentionRefusal.DatabaseChanged, null, null, null)
            : new HistoryRetentionApplyResult(applyStatus, HistoryRetentionRefusal.None, null, null, null);
        var flow = FakeFlow(
            apply: (_, _) => { applyCalls++; return Task.FromResult(outcome); },
            refresh: () => { refreshCalls++; return Task.CompletedTask; });

        var result = await flow.RunAsync(1);

        Assert.Equal((RetentionCleanupStatusKind)expectedValue, result.Kind);
        Assert.Equal(1, applyCalls);
        Assert.Equal(0, refreshCalls);
        Assert.Null(result.ApplyResult?.DeletedRows);
    }

    [Fact]
    public async Task UnclassifiedApplyExceptionUsesProductionUnknownMappingWithNullCounts()
    {
        var unexpected = FakeFlow(
            apply: (_, _) => Task.FromException<HistoryRetentionApplyResult>(new IOException("adapter failed")));

        var result = await unexpected.RunAsync(1);

        Assert.Equal(RetentionCleanupStatusKind.OutcomeUnknown, result.Kind);
        Assert.Null(result.ApplyResult);
        Assert.IsType<IOException>(result.OperationError);
    }

    [Fact]
    public async Task CommittedWithoutActualCountsIsReportedAsUnknownAndDoesNotRefresh()
    {
        var refreshCalls = 0;
        var flow = FakeFlow(
            apply: (_, _) => Task.FromResult(new HistoryRetentionApplyResult(
                HistoryRetentionApplyStatus.Committed,
                HistoryRetentionRefusal.None,
                null,
                null,
                null)),
            refresh: () => { refreshCalls++; return Task.CompletedTask; });

        var result = await flow.RunAsync(1);

        Assert.Equal(RetentionCleanupStatusKind.OutcomeUnknown, result.Kind);
        Assert.Equal(0, refreshCalls);
        Assert.Null(result.ApplyResult?.DeletedRows);
    }

    [Fact]
    public async Task UnknownReviewRefreshesBeforeNavigationAndDisablesItselfWhilePending()
    {
        var lifetime = new TerminalOperations();
        var refreshStarted = Barrier();
        var releaseRefresh = Barrier();
        var trace = new List<string>();
        var running = RetentionUnknownReviewFlow.RunAsync(
            lifetime,
            () => true,
            busy => trace.Add(busy ? "busy" : "idle"),
            async () => { trace.Add("refresh"); refreshStarted.SetResult(); await releaseRefresh.Task; },
            () => true,
            () => trace.Add("navigate"),
            _ => trace.Add("failure"));

        await refreshStarted.Task;
        Assert.Equal(["busy", "refresh"], trace);
        releaseRefresh.SetResult();

        Assert.Equal(RetentionUnknownReviewResult.Completed, await running);
        Assert.Equal(["busy", "refresh", "navigate", "idle"], trace);
    }

    [Fact]
    public async Task UnknownReviewFailureStaysPutAndPublishesSeparateFailure()
    {
        var navigations = 0;
        Exception? published = null;
        var busy = false;

        var result = await RetentionUnknownReviewFlow.RunAsync(
            new TerminalOperations(),
            () => true,
            value => busy = value,
            () => Task.FromException(new IOException("synthetic refresh failure")),
            () => true,
            () => navigations++,
            error => published = error);

        Assert.Equal(RetentionUnknownReviewResult.Failed, result);
        Assert.Equal(0, navigations);
        Assert.IsType<IOException>(published);
        Assert.False(busy);
    }

    [Fact]
    public async Task UnknownReviewTerminalCloseWaitsForRefreshAndNeverNavigatesOrPublishes()
    {
        var lifetime = new TerminalOperations();
        var refreshStarted = Barrier();
        var releaseRefresh = Barrier();
        var navigations = 0;
        var failures = 0;
        var running = RetentionUnknownReviewFlow.RunAsync(
            lifetime,
            () => true,
            _ => { },
            async () => { refreshStarted.SetResult(); await releaseRefresh.Task; },
            () => true,
            () => navigations++,
            _ => failures++);
        await refreshStarted.Task;

        var closing = lifetime.CloseAsync();
        Assert.False(closing.IsCompleted);
        releaseRefresh.SetResult();
        Assert.Equal(RetentionUnknownReviewResult.Terminal, await running);
        await closing;

        Assert.Equal(0, navigations);
        Assert.Equal(0, failures);
    }

    [Fact]
    public async Task RealCoreCancellationBeforeCommitRollsBackAndFlowReportsCancelled()
    {
        var (store, _) = await CreateStoreWithOldCandidateAsync("rollback");
        using var cancellation = new CancellationTokenSource();
        var deletionReached = Barrier();
        var releaseDeletion = Barrier();
        store.HistoryRetentionHooks = new()
        {
            AfterDeletion = async (_, _) =>
            {
                deletionReached.SetResult();
                await releaseDeletion.Task;
            }
        };
        var flow = RealStoreFlow(store, cancellation);

        var running = flow.RunAsync(1);
        await deletionReached.Task;
        cancellation.Cancel();
        releaseDeletion.SetResult();
        var result = await running;

        Assert.Equal(RetentionCleanupStatusKind.Cancelled, result.Kind);
        Assert.Equal(["rollback"], (await store.ListTranscriptsAsync()).Select(row => row.Id));
    }

    [Fact]
    public async Task RealCoreCancellationAfterCommitDecisionReturnsActualCommittedCounts()
    {
        var (store, _) = await CreateStoreWithOldCandidateAsync("committed");
        using var cancellation = new CancellationTokenSource();
        var decisionReached = Barrier();
        var releaseDecision = Barrier();
        store.HistoryRetentionHooks = new()
        {
            AfterCommitDecision = async _ =>
            {
                decisionReached.SetResult();
                await releaseDecision.Task;
            }
        };
        var flow = RealStoreFlow(store, cancellation);

        var running = flow.RunAsync(1);
        await decisionReached.Task;
        cancellation.Cancel();
        releaseDecision.SetResult();
        var result = await running;

        Assert.Equal(RetentionCleanupStatusKind.Committed, result.Kind);
        Assert.Equal(1, result.ApplyResult?.DeletedRows);
        Assert.Empty(await store.ListTranscriptsAsync());
    }

    [Fact]
    public async Task RealCoreFlowAppliesOnlyTheOpaquePreviewCandidates()
    {
        var (store, _) = await CreateStoreWithOldCandidateAsync("previewed-old");
        var now = new DateTimeOffset(2026, 9, 9, 12, 0, 0, TimeSpan.Zero);
        var flow = RealStoreFlow(
            store,
            new CancellationTokenSource(),
            now,
            async preview =>
            {
                await store.AddTranscriptAsync(new("later-old", "synthetic", now.AddDays(-10), "test"));
                await store.AddTranscriptAsync(new("later-recent", "synthetic", now, "test"));
                return true;
            });

        var result = await flow.RunAsync(1);

        Assert.Equal(RetentionCleanupStatusKind.Committed, result.Kind);
        Assert.Equal(1, result.ApplyResult?.DeletedRows);
        Assert.Equal(["later-old", "later-recent"], (await store.ListTranscriptsAsync()).Select(row => row.Id).Order());
    }

    private async Task<(NativeStore Store, AppPaths Paths)> CreateStoreWithOldCandidateAsync(string id)
    {
        var paths = new AppPaths(Path.Combine(_root, Guid.NewGuid().ToString("N")));
        var store = new NativeStore(paths);
        await store.InitializeAsync();
        await store.AddTranscriptAsync(new(
            id,
            "synthetic transcript",
            new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero),
            "test"));
        return (store, paths);
    }

    private static RetentionCleanupFlow RealStoreFlow(
        NativeStore store,
        CancellationTokenSource cancellation,
        DateTimeOffset? instant = null,
        Func<HistoryRetentionPreview, Task<bool>>? confirm = null) => new(
        new TerminalOperations(),
        new FixedTimeProvider(instant ?? new DateTimeOffset(2026, 9, 9, 12, 0, 0, TimeSpan.Zero)),
        () => cancellation.Token,
        _ => Task.CompletedTask,
        (request, token) => store.PreviewHistoryRetentionAsync(request, token),
        confirm ?? (_ => Task.FromResult(true)),
        (preview, token) => store.ApplyHistoryRetentionAsync(preview, token),
        () => Task.CompletedTask,
        () => Task.CompletedTask,
        _ => { });

    private static RetentionCleanupFlow FakeFlow(
        TerminalOperations? lifetime = null,
        Func<CancellationToken?>? begin = null,
        Func<HistoryRetentionRequest, CancellationToken, Task<HistoryRetentionPreview>>? preview = null,
        Func<HistoryRetentionPreview, Task<bool>>? confirm = null,
        Func<HistoryRetentionPreview, CancellationToken, Task<HistoryRetentionApplyResult>>? apply = null,
        Func<Task>? refresh = null,
        Func<Task>? end = null,
        Action<RetentionCleanupStatus>? publish = null)
    {
        return new RetentionCleanupFlow(
            lifetime ?? new TerminalOperations(),
            new FixedTimeProvider(new DateTimeOffset(2026, 9, 9, 12, 0, 0, TimeSpan.Zero)),
            begin ?? (() => CancellationToken.None),
            _ => Task.CompletedTask,
            preview ?? ((request, _) => Task.FromResult(Ready(request, 1, 0))),
            confirm ?? (_ => Task.FromResult(true)),
            apply ?? ((_, _) => Task.FromResult(Committed(1, 0, 0))),
            refresh ?? (() => Task.CompletedTask),
            end ?? (() => Task.CompletedTask),
            publish ?? (_ => { }));
    }

    private static HistoryRetentionPreview Ready(HistoryRetentionRequest request, int candidates, int unusable) => new(
        request,
        HistoryRetentionPreviewStatus.Ready,
        scannedRows: candidates + unusable,
        candidateCount: candidates,
        preservedUnusableMetadataRows: unusable,
        countsComplete: true);

    private static HistoryRetentionApplyResult Committed(int deleted, int missing, int changed) => new(
        HistoryRetentionApplyStatus.Committed,
        HistoryRetentionRefusal.None,
        deleted,
        missing,
        changed);

    private static TaskCompletionSource Barrier() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> Barrier<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class FixedTimeProvider(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant;
    }
}
