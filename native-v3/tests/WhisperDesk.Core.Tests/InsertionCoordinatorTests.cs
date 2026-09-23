using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class InsertionCoordinatorTests
{
    [Fact]
    public async Task PinnedSpacingOffStillRunsGrammarAndPreparesUnchangedCandidate()
    {
        UnicodeInsertionBatch? prepared = null;
        var adapter = ScriptedAdapter.Success(
            context: (call, _, snapshot, _) => Task.FromResult<ContextReply>(new ContextReady(
                adapterIdentity(call, ScriptedAdapter.Epoch),
                new PreparationEvidenceToken(ScriptedAdapter.Epoch, Guid.NewGuid()),
                InsertionContextFacts.Unknown,
                new InsertionPolicySelection(snapshot.SnapshotId, snapshot.RulesRevision, 0,
                    InsertionCleanupCategory.Document, CleanupMode.Dictation, ExactTextReason.None))),
            prepare: (call, _, batch, _) =>
            {
                prepared = batch;
                return Task.FromResult<PrepareReply>(new Ready(adapterIdentity(call, ScriptedAdapter.Epoch),
                    new PreparedTargetToken(ScriptedAdapter.Epoch, Guid.NewGuid())));
            });
        var polisher = new ScriptedPolisher(request => new GrammarResult(
            request.OperationId, request.Generation, request.RecordingId, request.SnapshotId,
            GrammarOutcome.Applied, GrammarReason.None, "Corrected", request.GrammarDeadlineTimestamp - 1));
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System, polisher);
        var caller = Guid.NewGuid();
        var ticket = coordinator.BeginCapture(
            new InsertionPolicySnapshot(caller, 1, true, [], smartSpacingEnabled: false),
            new GrammarSnapshot(caller, "c", "d", true, GrammarLevel.Medium, [], "en", true));
        var recording = Guid.NewGuid();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);
        var result = Assert.IsType<InsertionOfferAdmitted>(await coordinator.OfferFinalAsync(ticket, recording, "Original"));

        Assert.Equal("Corrected", prepared!.Text);
        Assert.Single(polisher.Requests);
        Assert.Equal("Original", result.Result.FinalText);
    }

    [Fact]
    public async Task GrammarUsesTheFreshPairedSnapshotBeforeSpacingAndKeepsOriginalFinal()
    {
        UnicodeInsertionBatch? prepared = null;
        var adapter = ScriptedAdapter.Success(
            context: (call, _, snapshot, _) => Task.FromResult<ContextReply>(new ContextReady(
                adapterIdentity(call, ScriptedAdapter.Epoch),
                new PreparationEvidenceToken(ScriptedAdapter.Epoch, Guid.NewGuid()),
                new InsertionContextFacts(ContextSentenceBoundary.Continuation,
                    ContextSeparatorBoundary.Permit, ContextSeparatorBoundary.Permit),
                new InsertionPolicySelection(snapshot.SnapshotId, snapshot.RulesRevision, 0,
                    InsertionCleanupCategory.Document, CleanupMode.Dictation, ExactTextReason.None))),
            prepare: (call, _, batch, _) =>
            {
                prepared = batch;
                return Task.FromResult<PrepareReply>(new Ready(adapterIdentity(call, ScriptedAdapter.Epoch),
                    new PreparedTargetToken(ScriptedAdapter.Epoch, Guid.NewGuid())));
            });
        var polisher = new ScriptedPolisher(request => new GrammarResult(
            request.OperationId, request.Generation, request.RecordingId, request.SnapshotId,
            GrammarOutcome.Applied, GrammarReason.None, "Corrected", request.GrammarDeadlineTimestamp - 1));
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System, polisher);
        var callerId = Guid.NewGuid();
        var policy = new InsertionPolicySnapshot(callerId, InsertionPolicySnapshot.CurrentRulesRevision, true, []);
        var grammar = new GrammarSnapshot(callerId, "c1", "d1", true, GrammarLevel.Medium, [], "en", true);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture(policy, grammar);
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);

        var result = Assert.IsType<InsertionOfferAdmitted>(await coordinator.OfferFinalAsync(ticket, recording, "Original"));

        Assert.Equal("Original", result.Result.FinalText);
        Assert.Equal(" corrected ", prepared!.Text);
        Assert.NotEqual(callerId, polisher.Requests.Single().SnapshotId);
        Assert.Equal(polisher.Requests.Single().SnapshotId, polisher.Requests.Single().Policy.SnapshotId);
        Assert.Equal(GrammarOutcome.Applied, result.Result.GrammarOutcome);
    }

    [Fact]
    public async Task ReusingCallerPairCreatesDistinctSharedIdsAndRetainsRevisions()
    {
        var polisher = new ScriptedPolisher(request => GrammarResult.Unchanged(request, request.GrammarDeadlineTimestamp - 1));
        var coordinator = new InsertionCoordinator(ScriptedAdapter.Success(), TimeProvider.System, polisher);
        var id = Guid.NewGuid();
        var policy = new InsertionPolicySnapshot(id, InsertionPolicySnapshot.CurrentRulesRevision, true, []);
        var grammar = new GrammarSnapshot(id, "configuration-A", "dictionary-A", true,
            GrammarLevel.High, new[] { "Zorptech" }, "en-US", true);
        foreach (var text in new[] { "first", "second" })
        {
            var ticket = coordinator.BeginCapture(policy, grammar);
            var recording = Guid.NewGuid();
            coordinator.BindRecording(ticket, recording);
            await coordinator.CaptureCompletion(ticket);
            await coordinator.OfferFinalAsync(ticket, recording, text);
        }

        Assert.Equal(2, polisher.Requests.Count);
        Assert.NotEqual(polisher.Requests[0].SnapshotId, polisher.Requests[1].SnapshotId);
        Assert.All(polisher.Requests, request =>
        {
            Assert.Equal("configuration-A", request.Snapshot.ConfigurationRevision);
            Assert.Equal("dictionary-A", request.Snapshot.DictionaryRevision);
            Assert.Equal("en-US", request.Snapshot.Language);
            Assert.Equal(new[] { "Zorptech" }, request.Snapshot.DictionaryWords);
        });
    }

    [Fact]
    public void MismatchedCallerSnapshotsCannotBeginCapture()
    {
        var policy = InsertionPolicySnapshot.CreateForOperation(CleanupSettings.Default);
        var grammar = new GrammarSnapshot(Guid.NewGuid(), "c", "d", true, GrammarLevel.Medium, [], "en", true);
        var coordinator = new InsertionCoordinator(ScriptedAdapter.Success(), TimeProvider.System,
            new ScriptedPolisher(request => GrammarResult.Unchanged(request, 1)));

        Assert.Throws<GrammarValidationException>(() => coordinator.BeginCapture(policy, grammar));
    }

    [Fact]
    public async Task CancelDuringGrammarNeverPreparesOrDispatchesAndLateResultCannotResurrect()
    {
        var entered = NewGate();
        var release = NewGate<GrammarResult>();
        var polisher = new ScriptedPolisher(request => { entered.TrySetResult(); return release.Task; });
        var adapter = ScriptedAdapter.Success();
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System, polisher);
        var id = Guid.NewGuid();
        var ticket = coordinator.BeginCapture(
            new InsertionPolicySnapshot(id, InsertionPolicySnapshot.CurrentRulesRevision, true, []),
            new GrammarSnapshot(id, "c", "d", true, GrammarLevel.High, [], "en", true));
        var recording = Guid.NewGuid();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);
        var offer = coordinator.OfferFinalAsync(ticket, recording, "private");
        await entered.Task;

        coordinator.Cancel(ticket);
        var cancelled = Assert.IsType<InsertionOfferAdmitted>(await offer);
        release.SetResult(GrammarResult.Unchanged(polisher.Requests.Single(), long.MaxValue));
        await Task.Yield();

        Assert.Equal(InsertionResultReason.Cancelled, cancelled.Result.Reason);
        Assert.Equal(0, adapter.PrepareCalls);
        Assert.Equal(0, adapter.DispatchCalls);
    }

    [Fact]
    public async Task GrammarOnlyTimeoutFallsBackAtTheExactSevenHundredFiftyMillisecondBudget()
    {
        var clock = new ManualTimeProvider();
        var entered = NewGate();
        var never = NewGate<GrammarResult>();
        var polisher = new ScriptedPolisher(request => { entered.TrySetResult(); return never.Task; });
        var adapter = ScriptedAdapter.Success();
        var coordinator = new InsertionCoordinator(adapter, clock, polisher);
        var caller = Guid.NewGuid();
        var ticket = coordinator.BeginCapture(
            new InsertionPolicySnapshot(caller, InsertionPolicySnapshot.CurrentRulesRevision, true, []),
            new GrammarSnapshot(caller, "configuration-A", "dictionary-A", true, GrammarLevel.High, [], "en", true));
        var recording = Guid.NewGuid();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);
        var offer = coordinator.OfferFinalAsync(ticket, recording, "original");
        await entered.Task;

        var request = Assert.Single(polisher.Requests);
        Assert.Equal(TimeSpan.FromMilliseconds(750),
            clock.GetElapsedTime(clock.GetTimestamp(), request.GrammarDeadlineTimestamp));
        clock.Advance(TimeSpan.FromMilliseconds(750));
        var result = Assert.IsType<InsertionOfferAdmitted>(await offer).Result;

        Assert.Equal(GrammarOutcome.FailedOpen, result.GrammarOutcome);
        Assert.Equal(GrammarReason.BudgetExpired, result.GrammarReason);
        Assert.Equal(InsertionOutcome.ConfirmedByAdapterObservation, result.Outcome);
        Assert.Equal(1, adapter.DispatchCalls);
    }

    [Fact]
    public async Task GrammarResultCompletedExactlyAtDeadlineFallsBackBeforePrepare()
    {
        var clock = new ManualTimeProvider();
        var polisher = new ScriptedPolisher(request =>
        {
            clock.AdvanceMonotonicWithoutFiring(TimeSpan.FromMilliseconds(750));
            return new GrammarResult(request.OperationId, request.Generation, request.RecordingId,
                request.SnapshotId, GrammarOutcome.Applied, GrammarReason.None, "changed",
                request.GrammarDeadlineTimestamp);
        });
        UnicodeInsertionBatch? prepared = null;
        var adapter = ScriptedAdapter.Success(prepare: (call, evidence, batch, _) =>
        {
            prepared = batch;
            return Task.FromResult<PrepareReply>(new Ready(adapterIdentity(call, evidence.HelperEpoch),
                new PreparedTargetToken(evidence.HelperEpoch, Guid.NewGuid())));
        });

        var result = await RunGrammarAsync(adapter, polisher, clock, "original", "configuration-A", "dictionary-A");

        Assert.Equal(GrammarOutcome.FailedOpen, result.GrammarOutcome);
        Assert.Equal(GrammarReason.BudgetExpired, result.GrammarReason);
        Assert.Equal("original", prepared!.Text);
    }

    [Theory]
    [InlineData(false, InsertionResultReason.Closed)]
    [InlineData(true, InsertionResultReason.TicketExpired)]
    public async Task CloseOrTicketExpiryDuringGrammarRevokesAuthorityBeforePrepare(
        bool expire, InsertionResultReason expected)
    {
        var clock = new ManualTimeProvider();
        var entered = NewGate();
        var never = NewGate<GrammarResult>();
        var polisher = new ScriptedPolisher(request => { entered.TrySetResult(); return never.Task; });
        var adapter = ScriptedAdapter.Success();
        var coordinator = new InsertionCoordinator(adapter, clock, polisher);
        var caller = Guid.NewGuid();
        var ticket = coordinator.BeginCapture(
            new InsertionPolicySnapshot(caller, InsertionPolicySnapshot.CurrentRulesRevision, true, []),
            new GrammarSnapshot(caller, "configuration-A", "dictionary-A", true, GrammarLevel.High, [], "en", true));
        var recording = Guid.NewGuid();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);
        var offer = coordinator.OfferFinalAsync(ticket, recording, "original");
        await entered.Task;

        if (expire) clock.Advance(TimeSpan.FromMinutes(30)); else coordinator.Close();
        var result = Assert.IsType<InsertionOfferAdmitted>(await offer).Result;

        Assert.Equal(expected, result.Reason);
        Assert.Equal(0, adapter.PrepareCalls);
        Assert.Equal(0, adapter.DispatchCalls);
    }

    [Fact]
    public async Task PublishedSettingsRevisionPinsPendingRequestAndLateOldResultCannotAffectNewCapture()
    {
        var oldEntered = NewGate();
        var oldResult = NewGate<GrammarResult>();
        var polisher = new ScriptedPolisher(request =>
        {
            if (request.Snapshot.ConfigurationRevision == "configuration-A")
            { oldEntered.TrySetResult(); return oldResult.Task; }
            return Task.FromResult(GrammarResult.Unchanged(request, request.GrammarDeadlineTimestamp - 1));
        });
        var prepared = new List<string>();
        var adapter = ScriptedAdapter.Success(prepare: (call, evidence, batch, _) =>
        {
            prepared.Add(batch.Text);
            return Task.FromResult<PrepareReply>(new Ready(adapterIdentity(call, evidence.HelperEpoch),
                new PreparedTargetToken(evidence.HelperEpoch, Guid.NewGuid())));
        });
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System, polisher);
        var firstCaller = Guid.NewGuid();
        var first = coordinator.BeginCapture(
            new InsertionPolicySnapshot(firstCaller, InsertionPolicySnapshot.CurrentRulesRevision, true, []),
            new GrammarSnapshot(firstCaller, "configuration-A", "dictionary-A", true, GrammarLevel.High, [], "en", true));
        var firstRecording = Guid.NewGuid();
        coordinator.BindRecording(first, firstRecording);
        var firstTarget = Assert.IsType<TargetCaptured>(await coordinator.CaptureCompletion(first)).Target;
        var firstOffer = coordinator.OfferFinalAsync(first, firstRecording, "old original");
        await oldEntered.Task;
        coordinator.Cancel(first);
        await firstOffer;
        adapter.CancelOperation(first.OperationId, first.Generation);

        var secondCaller = Guid.NewGuid();
        var second = coordinator.BeginCapture(
            new InsertionPolicySnapshot(secondCaller, InsertionPolicySnapshot.CurrentRulesRevision, true, []),
            new GrammarSnapshot(secondCaller, "configuration-B", "dictionary-B", true, GrammarLevel.Medium, [], "en", true));
        var secondRecording = Guid.NewGuid();
        coordinator.BindRecording(second, secondRecording);
        var secondTarget = Assert.IsType<TargetCaptured>(await coordinator.CaptureCompletion(second)).Target;
        var secondResult = Assert.IsType<InsertionOfferAdmitted>(
            await coordinator.OfferFinalAsync(second, secondRecording, "new original")).Result;

        var oldRequest = polisher.Requests.Single(request => request.Snapshot.ConfigurationRevision == "configuration-A");
        oldResult.SetResult(new GrammarResult(oldRequest.OperationId, oldRequest.Generation, oldRequest.RecordingId,
            oldRequest.SnapshotId, GrammarOutcome.Applied, GrammarReason.None, "stale change", oldRequest.GrammarDeadlineTimestamp - 1));
        await Task.Yield();

        Assert.Equal(InsertionOutcome.ConfirmedByAdapterObservation, secondResult.Outcome);
        Assert.NotEqual(firstTarget.Value, secondTarget.Value);
        Assert.Equal(new[] { "configuration-A", "configuration-B" },
            polisher.Requests.Select(request => request.Snapshot.ConfigurationRevision));
        Assert.Equal(new[] { "new original" }, prepared);
        Assert.Equal(1, adapter.DispatchCalls);
    }

    [Fact]
    public async Task GrammarActivePrepareAndDispatchReceiveTheIdenticalDerivedBatchReference()
    {
        UnicodeInsertionBatch? prepared = null;
        UnicodeInsertionBatch? dispatched = null;
        var polisher = new ScriptedPolisher(request => new GrammarResult(
            request.OperationId, request.Generation, request.RecordingId, request.SnapshotId,
            GrammarOutcome.Applied, GrammarReason.None, "corrected", request.GrammarDeadlineTimestamp - 1));
        var adapter = ScriptedAdapter.Success(
            prepare: (call, evidence, batch, _) =>
            {
                prepared = batch;
                return Task.FromResult<PrepareReply>(new Ready(adapterIdentity(call, evidence.HelperEpoch),
                    new PreparedTargetToken(evidence.HelperEpoch, Guid.NewGuid())));
            },
            dispatch: (call, target, batch, _) =>
            {
                dispatched = batch;
                return Task.FromResult<DispatchReply>(new SubmissionCount(
                    adapterIdentity(call, target.HelperEpoch), batch.Events.Count));
            });

        var result = await RunGrammarAsync(adapter, polisher, TimeProvider.System,
            "original", "configuration-A", "dictionary-A");

        Assert.Equal(InsertionOutcome.ConfirmedByAdapterObservation, result.Outcome);
        Assert.NotNull(prepared);
        Assert.Same(prepared, dispatched);
        Assert.Equal("corrected", prepared!.Text);
    }

    [Fact]
    public async Task SuccessfulFlowRetainsFinalAndConfirmsOneFullBatch()
    {
        var adapter = ScriptedAdapter.Success();
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();

        Assert.True(coordinator.BindRecording(ticket, recording));
        Assert.IsType<TargetCaptured>(await coordinator.CaptureCompletion(ticket));
        var offered = Assert.IsType<InsertionOfferAdmitted>(await coordinator.OfferFinalAsync(ticket, recording, "hello 👋"));

        Assert.Equal(InsertionOutcome.ConfirmedByAdapterObservation, offered.Result.Outcome);
        Assert.True(offered.Result.Attempted);
        Assert.Equal(16, offered.Result.AcceptedEventCount);
        Assert.Equal("hello 👋", offered.Result.FinalText);
        Assert.Equal(1, adapter.DispatchCalls);
        Assert.Equal(InsertionState.Terminal, coordinator.GetSnapshot(ticket)!.State);
        Assert.DoesNotContain("hello", offered.Result.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("hello", coordinator.GetSnapshot(ticket)!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TargetAddressedAttemptRequiresExactObservationAndHasNoEventCount()
    {
        var adapter = ScriptedAdapter.Success(dispatch: (call, target, _, _) =>
            Task.FromResult<DispatchReply>(new TargetedMutationAttempted(
                adapterIdentity(call, target.HelperEpoch))));

        var result = await RunAsync(adapter, "targeted");

        Assert.Equal(InsertionOutcome.ConfirmedByAdapterObservation, result.Outcome);
        Assert.Equal(InsertionResultReason.Confirmed, result.Reason);
        Assert.True(result.Attempted);
        Assert.Null(result.AcceptedEventCount);
        Assert.Equal(1, adapter.DispatchCalls);
        Assert.Equal(1, adapter.ObserveCalls);
    }

    [Fact]
    public async Task TargetAddressedAttemptWithoutExactObservationRemainsUnconfirmed()
    {
        var adapter = ScriptedAdapter.Success(
            dispatch: (call, target, _, _) => Task.FromResult<DispatchReply>(
                new TargetedMutationAttempted(adapterIdentity(call, target.HelperEpoch))),
            observe: (call, target, _) => Task.FromResult<ObservationReply>(
                new ObservationUnconfirmed(adapterIdentity(call, target.HelperEpoch),
                    InsertionRefusalReason.ObservationUnavailable)));

        var result = await RunAsync(adapter, "targeted");

        Assert.Equal(InsertionOutcome.SubmittedUnconfirmed, result.Outcome);
        Assert.Equal(InsertionResultReason.ObservationUnconfirmed, result.Reason);
        Assert.Null(result.AcceptedEventCount);
        Assert.Equal(1, adapter.DispatchCalls);
        Assert.Equal(1, adapter.ObserveCalls);
    }

    [Fact]
    public async Task DuplicateTargetAddressedOfferSharesObservationTimeoutWithoutRepeatingMutation()
    {
        var clock = new ManualTimeProvider();
        var observation = NewGate<ObservationReply>();
        InsertionCall? observationCall = null;
        PreparedTargetToken? observationTarget = null;
        var adapter = ScriptedAdapter.Success(
            dispatch: (call, target, _, _) => Task.FromResult<DispatchReply>(
                new TargetedMutationAttempted(adapterIdentity(call, target.HelperEpoch))),
            observe: (call, target, _) =>
            {
                observationCall = call;
                observationTarget = target;
                return observation.Task;
            });
        var coordinator = new InsertionCoordinator(adapter, clock);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        Assert.True(coordinator.BindRecording(ticket, recording));
        await coordinator.CaptureCompletion(ticket);

        var first = coordinator.OfferFinalAsync(ticket, recording, "targeted");
        for (var index = 0; index < 100 && adapter.ObserveCalls == 0; index++) await Task.Yield();
        Assert.Equal(1, adapter.ObserveCalls);
        var duplicate = coordinator.OfferFinalAsync(ticket, recording, "targeted");
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Same(await first, await duplicate);
        var result = Assert.IsType<InsertionOfferAdmitted>(await first).Result;
        Assert.Equal(InsertionOutcome.SubmittedUnconfirmed, result.Outcome);
        Assert.Equal(InsertionResultReason.ObservationTimedOut, result.Reason);
        Assert.Null(result.AcceptedEventCount);
        Assert.Equal(1, adapter.DispatchCalls);
        Assert.Equal(1, adapter.ObserveCalls);
        observation.SetResult(new ExactInsertedSpanObserved(
            adapterIdentity(observationCall!, observationTarget!.HelperEpoch)));
        await adapter.LateObservationReturned.Task.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ContextFactsDeriveOneBatchWhileTheOriginalFinalRemainsImmutable()
    {
        UnicodeInsertionBatch? preparedBatch = null;
        UnicodeInsertionBatch? dispatchedBatch = null;
        var adapter = ScriptedAdapter.Success(
            context: (call, _, snapshot, _) => Task.FromResult<ContextReply>(new ContextReady(
                adapterIdentity(call, ScriptedAdapter.Epoch),
                new PreparationEvidenceToken(ScriptedAdapter.Epoch, Guid.NewGuid()),
                new InsertionContextFacts(ContextSentenceBoundary.Continuation,
                    ContextSeparatorBoundary.Permit, ContextSeparatorBoundary.Permit),
                new InsertionPolicySelection(snapshot.SnapshotId, snapshot.RulesRevision, 0,
                    InsertionCleanupCategory.Generic, CleanupMode.Dictation, ExactTextReason.None))),
            prepare: (call, _, batch, _) =>
            {
                preparedBatch = batch;
                return Task.FromResult<PrepareReply>(new Ready(adapterIdentity(call, ScriptedAdapter.Epoch),
                    new PreparedTargetToken(ScriptedAdapter.Epoch, Guid.NewGuid())));
            },
            dispatch: (call, target, batch, _) =>
            {
                dispatchedBatch = batch;
                return Task.FromResult<DispatchReply>(new SubmissionCount(
                    adapterIdentity(call, target.HelperEpoch), batch.Events.Count));
            });

        var result = await RunAsync(adapter, "Hello");

        Assert.Equal("Hello", result.FinalText);
        Assert.Equal(" hello ", preparedBatch!.Text);
        Assert.Same(preparedBatch, dispatchedBatch);
        Assert.Equal(14, result.AcceptedEventCount);
        Assert.Equal(1, adapter.ContextCalls);
    }

    [Fact]
    public async Task EachCapturePinsAFreshSnapshotIdentityEvenWhenSettingsDataIsReused()
    {
        var supplied = InsertionPolicySnapshot.CreateForOperation(CleanupSettings.Default);
        var observed = new List<Guid>();
        var adapter = ScriptedAdapter.Success(context: (call, _, snapshot, _) =>
        {
            observed.Add(snapshot.SnapshotId);
            return Task.FromResult<ContextReply>(new ContextReady(
                adapterIdentity(call, ScriptedAdapter.Epoch),
                new PreparationEvidenceToken(ScriptedAdapter.Epoch, Guid.NewGuid()),
                InsertionContextFacts.Unknown,
                new InsertionPolicySelection(snapshot.SnapshotId, snapshot.RulesRevision, 0,
                    InsertionCleanupCategory.Generic, CleanupMode.Dictation, ExactTextReason.None)));
        });
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System);

        foreach (var text in new[] { "first", "second" })
        {
            var recording = Guid.NewGuid();
            var ticket = coordinator.BeginCapture(supplied);
            Assert.True(coordinator.BindRecording(ticket, recording));
            await coordinator.CaptureCompletion(ticket);
            Assert.IsType<InsertionOfferAdmitted>(await coordinator.OfferFinalAsync(ticket, recording, text));
        }

        Assert.Equal(2, observed.Count);
        Assert.DoesNotContain(supplied.SnapshotId, observed);
        Assert.NotEqual(observed[0], observed[1]);
    }

    [Fact]
    public async Task ContextRefusalAndSpaceInducedOverflowNeverCreateAPrepareBatch()
    {
        var refused = ScriptedAdapter.Success(context: (call, _, _, _) =>
            Task.FromResult<ContextReply>(new ContextRefused(
                adapterIdentity(call, ScriptedAdapter.Epoch), InsertionRefusalReason.StaleTarget)));
        var refusedResult = await RunAsync(refused, "kept");
        Assert.Equal(InsertionResultReason.ContextRefused, refusedResult.Reason);
        Assert.Equal(0, refused.PrepareCalls);

        var overflow = ScriptedAdapter.Success(context: (call, _, snapshot, _) =>
            Task.FromResult<ContextReply>(new ContextReady(
                adapterIdentity(call, ScriptedAdapter.Epoch),
                new PreparationEvidenceToken(ScriptedAdapter.Epoch, Guid.NewGuid()),
                new InsertionContextFacts(ContextSentenceBoundary.Start,
                    ContextSeparatorBoundary.Permit, ContextSeparatorBoundary.Suppress),
                new InsertionPolicySelection(snapshot.SnapshotId, snapshot.RulesRevision, 0,
                    InsertionCleanupCategory.Generic, CleanupMode.Dictation, ExactTextReason.None))));
        var overflowResult = await RunAsync(overflow, new string('a', 4096));
        Assert.Equal(InsertionResultReason.InvalidText, overflowResult.Reason);
        Assert.Equal(0, overflow.PrepareCalls);

        var overCap = ScriptedAdapter.Success(context: (call, _, snapshot, _) =>
            Task.FromResult<ContextReply>(new ContextReady(
                adapterIdentity(call, ScriptedAdapter.Epoch),
                new PreparationEvidenceToken(ScriptedAdapter.Epoch, Guid.NewGuid()),
                new InsertionContextFacts(ContextSentenceBoundary.Continuation,
                    ContextSeparatorBoundary.Permit, ContextSeparatorBoundary.Permit),
                new InsertionPolicySelection(snapshot.SnapshotId, snapshot.RulesRevision, 0,
                    InsertionCleanupCategory.Generic, CleanupMode.Dictation, ExactTextReason.None))));
        var immutableOriginal = new string('b', UnicodeInsertionBatch.MaxUtf16Length + 1);
        var overCapResult = await RunAsync(overCap, immutableOriginal);
        Assert.Equal(InsertionResultReason.InvalidText, overCapResult.Reason);
        Assert.Same(immutableOriginal, overCapResult.FinalText);
        Assert.Equal(0, overCap.PrepareCalls);
    }

    [Fact]
    public async Task WrongContextSnapshotCannotReachPrepare()
    {
        var adapter = ScriptedAdapter.Success(context: (call, _, snapshot, _) =>
            Task.FromResult<ContextReply>(new ContextReady(
                adapterIdentity(call, ScriptedAdapter.Epoch),
                new PreparationEvidenceToken(ScriptedAdapter.Epoch, Guid.NewGuid()),
                InsertionContextFacts.Unknown,
                new InsertionPolicySelection(Guid.NewGuid(), snapshot.RulesRevision, 0,
                    InsertionCleanupCategory.Generic, CleanupMode.Dictation, ExactTextReason.None))));

        var result = await RunAsync(adapter, "kept");

        Assert.Equal(InsertionResultReason.InvalidReply, result.Reason);
        Assert.False(result.Attempted);
        Assert.Equal(0, adapter.PrepareCalls);
    }

    [Fact]
    public async Task EarlyFinalWaitsForTheExistingBoundedCaptureAndSendsOnce()
    {
        var capture = NewGate<CaptureReply>();
        var adapter = ScriptedAdapter.Success(capture: (_, _) => capture.Task);
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);

        var offer = coordinator.OfferFinalAsync(ticket, recording, "early");
        Assert.False(offer.IsCompleted);
        Assert.Equal(0, adapter.DispatchCalls);
        capture.SetResult(adapter.Captured(adapter.LastCaptureCall!));

        Assert.IsType<InsertionOfferAdmitted>(await offer);
        Assert.Equal(1, adapter.DispatchCalls);
    }

    [Fact]
    public async Task BindingAndOfferRejectionsNeverReplaceTheFirstFinalOrSendTwice()
    {
        var dispatch = NewGate<DispatchReply>();
        var adapter = ScriptedAdapter.Success(dispatch: (call, target, batch, _) =>
        {
            adapterDispatchCall = call;
            adapterDispatchTarget = target;
            adapterDispatchBatch = batch;
            return dispatch.Task;
        });
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System);
        var recording = Guid.NewGuid();
        var wrong = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        Assert.True(coordinator.BindRecording(ticket, recording));
        Assert.True(coordinator.BindRecording(ticket, recording));
        Assert.False(coordinator.BindRecording(ticket, wrong));
        await coordinator.CaptureCompletion(ticket);

        var admitted = coordinator.OfferFinalAsync(ticket, recording, "first");
        await adapter.DispatchEntered.Task;
        var duplicate = coordinator.OfferFinalAsync(ticket, recording, "first");
        var conflict = await coordinator.OfferFinalAsync(ticket, recording, "second");
        var mismatch = await coordinator.OfferFinalAsync(ticket, wrong, "first");
        dispatch.SetResult(adapter.Submission(adapterDispatchCall!, adapterDispatchTarget!, adapterDispatchBatch!.Events.Count));

        Assert.Same(await admitted, await duplicate);
        Assert.Equal(OfferRejectionReason.ConflictingFinal, Assert.IsType<InsertionOfferRejected>(conflict).Reason);
        Assert.Equal(OfferRejectionReason.RecordingMismatch, Assert.IsType<InsertionOfferRejected>(mismatch).Reason);
        Assert.Equal("first", Assert.IsType<InsertionOfferAdmitted>(await admitted).Result.FinalText);
        Assert.Equal(1, adapter.DispatchCalls);
    }
    private InsertionCall? adapterDispatchCall;
    private PreparedTargetToken? adapterDispatchTarget;
    private UnicodeInsertionBatch? adapterDispatchBatch;

    [Fact]
    public async Task UnboundAndWrongCoordinatorTicketsAreRejectedWithoutAdapterWork()
    {
        var firstAdapter = ScriptedAdapter.Success();
        var first = new InsertionCoordinator(firstAdapter, TimeProvider.System);
        var second = new InsertionCoordinator(ScriptedAdapter.Success(), TimeProvider.System);
        var ticket = first.BeginCapture();
        await first.CaptureCompletion(ticket);

        Assert.Equal(OfferRejectionReason.RecordingNotBound,
            Assert.IsType<InsertionOfferRejected>(await first.OfferFinalAsync(ticket, Guid.NewGuid(), "x")).Reason);
        Assert.Equal(OfferRejectionReason.UnknownTicket,
            Assert.IsType<InsertionOfferRejected>(await second.OfferFinalAsync(ticket, Guid.NewGuid(), "x")).Reason);
        Assert.Null(second.GetSnapshot(ticket));
        Assert.Equal(0, firstAdapter.DispatchCalls);
    }

    [Theory]
    [InlineData(InsertionRefusalReason.UnsupportedAdapter)]
    [InlineData(InsertionRefusalReason.ProtectedTarget)]
    [InlineData(InsertionRefusalReason.ElevatedTarget)]
    [InlineData(InsertionRefusalReason.StaleTarget)]
    [InlineData(InsertionRefusalReason.NonOriginalFocus)]
    [InlineData(InsertionRefusalReason.HeldKeys)]
    [InlineData(InsertionRefusalReason.UnsupportedComposition)]
    [InlineData(InsertionRefusalReason.NonCollapsedSelection)]
    [InlineData(InsertionRefusalReason.UnknownSafety)]
    public async Task TypedCaptureRefusalsRetainFinalAndStopBeforePrepare(InsertionRefusalReason reason)
    {
        var adapter = ScriptedAdapter.Success(capture: (call, _) => Task.FromResult<CaptureReply>(
            new CaptureRefused(adapterIdentity(call, Guid.NewGuid()), reason)));
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);

        var result = Assert.IsType<InsertionOfferAdmitted>(await coordinator.OfferFinalAsync(ticket, recording, "retained")).Result;

        Assert.Equal(InsertionOutcome.RefusedBeforeDelivery, result.Outcome);
        Assert.False(result.Attempted);
        Assert.Equal("retained", result.FinalText);
        Assert.Equal(0, adapter.PrepareCalls);
        Assert.Equal(0, adapter.DispatchCalls);
    }

    [Theory]
    [InlineData(InsertionRefusalReason.ProtectedTarget)]
    [InlineData(InsertionRefusalReason.NonOriginalFocus)]
    [InlineData(InsertionRefusalReason.HeldKeys)]
    [InlineData(InsertionRefusalReason.UnsupportedComposition)]
    public async Task TypedPrepareRefusalsStopBeforeAttempt(InsertionRefusalReason reason)
    {
        var adapter = ScriptedAdapter.Success(prepare: (call, _, _, _) => Task.FromResult<PrepareReply>(
            new PrepareRefused(adapterIdentity(call, ScriptedAdapter.Epoch), reason)));
        var result = await RunAsync(adapter, "not sent");

        Assert.Equal(InsertionOutcome.RefusedBeforeDelivery, result.Outcome);
        Assert.False(result.Attempted);
        Assert.Equal(0, adapter.DispatchCalls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(99)]
    public async Task ZeroPartialAndImpossibleSubmissionCountsRemainUnconfirmed(int count)
    {
        var adapter = ScriptedAdapter.Success(dispatch: (call, target, _, _) =>
            Task.FromResult<DispatchReply>(new SubmissionCount(adapterIdentity(call, target.HelperEpoch), count)));

        var result = await RunAsync(adapter, "ab");

        Assert.Equal(InsertionOutcome.SubmittedUnconfirmed, result.Outcome);
        Assert.True(result.Attempted);
        Assert.Equal(count, result.AcceptedEventCount);
        Assert.Equal(0, adapter.ObserveCalls);
        Assert.Equal(1, adapter.DispatchCalls);
    }

    [Fact]
    public async Task FullCountWithoutExactObservationRemainsUnconfirmed()
    {
        var adapter = ScriptedAdapter.Success(observe: (call, target, _) =>
            Task.FromResult<ObservationReply>(new ObservationUnconfirmed(
                adapterIdentity(call, target.HelperEpoch), InsertionRefusalReason.ObservationUnavailable)));

        var result = await RunAsync(adapter, "ab");

        Assert.Equal(InsertionOutcome.SubmittedUnconfirmed, result.Outcome);
        Assert.Equal(InsertionResultReason.ObservationUnconfirmed, result.Reason);
    }

    [Fact]
    public async Task TimelyAuthenticatedNoInputReplyPermitsRefusalAfterAttemptLatch()
    {
        var adapter = ScriptedAdapter.Success(dispatch: (call, target, _, _) =>
            Task.FromResult<DispatchReply>(new NoInputSubmitted(
                adapterIdentity(call, target.HelperEpoch), InsertionRefusalReason.NonOriginalFocus)));

        var result = await RunAsync(adapter, "safe");

        Assert.Equal(InsertionOutcome.RefusedBeforeDelivery, result.Outcome);
        Assert.True(result.Attempted);
        Assert.Equal(InsertionResultReason.NoInputSubmitted, result.Reason);
    }

    [Fact]
    public async Task OversizeFinalIsRetainedByReferenceWithoutPrepareOrDispatch()
    {
        var adapter = ScriptedAdapter.Success();
        var text = new string('x', 4097);
        var result = await RunAsync(adapter, text);

        Assert.Same(text, result.FinalText);
        Assert.Equal(InsertionOutcome.RefusedBeforeDelivery, result.Outcome);
        Assert.Equal(InsertionResultReason.InvalidText, result.Reason);
        Assert.Equal(0, adapter.PrepareCalls);
        Assert.Equal(0, adapter.DispatchCalls);
    }

    [Fact]
    public async Task WrongReplyIdentityFailsClosedBeforeDispatch()
    {
        var adapter = ScriptedAdapter.Success(prepare: (call, _, _, _) => Task.FromResult<PrepareReply>(
            new Ready(new InsertionReplyIdentity(InsertionCall.CurrentProtocolVersion, Guid.NewGuid(), call.Generation,
                call.RequestId, ScriptedAdapter.Epoch), new PreparedTargetToken(ScriptedAdapter.Epoch, Guid.NewGuid()))));
        var result = await RunAsync(adapter, "safe");

        Assert.Equal(InsertionOutcome.RefusedBeforeDelivery, result.Outcome);
        Assert.Equal(InsertionResultReason.InvalidReply, result.Reason);
        Assert.Equal(0, adapter.DispatchCalls);
    }

    [Fact]
    public async Task CaptureDeadlineRevokesAuthorityAndLateSuccessCannotResumeTicket()
    {
        var clock = new ManualTimeProvider();
        var capture = NewGate<CaptureReply>();
        var adapter = ScriptedAdapter.Success(capture: (_, _) => capture.Task, returnLateReplies: true);
        var coordinator = new InsertionCoordinator(adapter, clock);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        var offer = coordinator.OfferFinalAsync(ticket, recording, "retained");

        clock.Advance(TimeSpan.FromSeconds(1));
        var result = Assert.IsType<InsertionOfferAdmitted>(await offer).Result;
        Assert.Equal(InsertionResultReason.CaptureTimedOut, result.Reason);
        Assert.False(result.Attempted);

        await adapter.CancellationObserved.Task;
        capture.SetResult(adapter.Captured(adapter.LastCaptureCall!));
        await adapter.LateCaptureReturned.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1,adapter.LateCaptureReplies);
        Assert.Equal(0, adapter.PrepareCalls);
        Assert.Equal(InsertionState.Terminal, coordinator.GetSnapshot(ticket)!.State);
    }

    [Fact]
    public async Task TicketExpiryWhileAwaitingFinalStillAdmitsAndRetainsTheFirstFinal()
    {
        var clock = new ManualTimeProvider();
        var adapter = ScriptedAdapter.Success();
        var coordinator = new InsertionCoordinator(adapter, clock);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        Assert.IsType<TargetCaptured>(await coordinator.CaptureCompletion(ticket));

        clock.Advance(TimeSpan.FromMinutes(30));
        await Task.Yield();
        var result = Assert.IsType<InsertionOfferAdmitted>(
            await coordinator.OfferFinalAsync(ticket, recording, "late final")).Result;

        Assert.Equal(InsertionOutcome.RefusedBeforeDelivery, result.Outcome);
        Assert.Equal(InsertionResultReason.TicketExpired, result.Reason);
        Assert.Equal("late final", result.FinalText);
        Assert.Equal(0, adapter.PrepareCalls);
    }

    [Fact]
    public async Task PrepareDispatchAndObservationCallsUseTheDocumentedOneSecondForeignBudget()
    {
        var calls = new List<InsertionCall>();
        var adapter = ScriptedAdapter.Success(
            prepare: (call, _, _, _) =>
            {
                calls.Add(call);
                return Task.FromResult<PrepareReply>(new Ready(adapterIdentity(call, ScriptedAdapter.Epoch),
                    new PreparedTargetToken(ScriptedAdapter.Epoch, Guid.NewGuid())));
            },
            dispatch: (call, target, batch, _) =>
            {
                calls.Add(call);
                return Task.FromResult<DispatchReply>(new SubmissionCount(
                    adapterIdentity(call, target.HelperEpoch), batch.Events.Count));
            },
            observe: (call, target, _) =>
            {
                calls.Add(call);
                return Task.FromResult<ObservationReply>(new ExactInsertedSpanObserved(
                    adapterIdentity(call, target.HelperEpoch)));
            });

        var result = await RunAsync(adapter, "budgets");

        Assert.Equal(InsertionOutcome.ConfirmedByAdapterObservation, result.Outcome);
        Assert.Equal(3, calls.Count);
        Assert.All(calls, call => Assert.InRange(call.RemainingBudgetMilliseconds, 1, 1000));
        Assert.Equal(3, calls.Select(call => call.RequestId).Distinct().Count());
    }

    [Theory]
    [InlineData("prepare", InsertionResultReason.PreflightTimedOut)]
    [InlineData("dispatch", InsertionResultReason.DispatchTimedOut)]
    [InlineData("observe", InsertionResultReason.ObservationTimedOut)]
    public async Task EachForeignStageTimesOutAgainstTheFakeClock(string stage, InsertionResultReason reason)
    {
        var clock = new ManualTimeProvider();
        var gate = NewGate<object>();
        var adapter = ScriptedAdapter.Success(
            prepare: stage == "prepare" ? async (_, _, _, _) => (PrepareReply)await gate.Task : null,
            dispatch: stage == "dispatch" ? async (_, _, _, _) => (DispatchReply)await gate.Task : null,
            observe: stage == "observe" ? async (_, _, _) => (ObservationReply)await gate.Task : null);
        var coordinator = new InsertionCoordinator(adapter, clock);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);
        var offered = coordinator.OfferFinalAsync(ticket, recording, "timeout");
        if (stage == "prepare") await adapter.PrepareEntered.Task;
        if (stage == "dispatch") await adapter.DispatchEntered.Task;
        if (stage == "observe")
        {
            for (var index = 0; index < 100 && adapter.ObserveCalls == 0; index++) await Task.Yield();
            Assert.Equal(1, adapter.ObserveCalls);
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        var result = Assert.IsType<InsertionOfferAdmitted>(await offered).Result;

        Assert.Equal(reason, result.Reason);
        Assert.Equal(stage == "prepare" ? InsertionOutcome.RefusedBeforeDelivery : InsertionOutcome.SubmittedUnconfirmed,
            result.Outcome);
    }

    [Fact]
    public async Task ReplyAfterAuthoritativeDispatchDeadlineCannotDowngradeUncertaintyWhenTimerCallbackIsDelayed()
    {
        var clock = new ManualTimeProvider();
        var dispatch = NewGate<DispatchReply>();
        var adapter = ScriptedAdapter.Success(dispatch: (_, _, _, _) => dispatch.Task, returnLateReplies: true);
        var coordinator = new InsertionCoordinator(adapter, clock);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);
        var offer = coordinator.OfferFinalAsync(ticket, recording, "deadline");
        await adapter.DispatchEntered.Task;

        clock.AdvanceMonotonicWithoutFiring(TimeSpan.FromSeconds(1));
        dispatch.SetResult(new NoInputSubmitted(adapterIdentity(
            adapter.LastDispatchCall!, adapter.LastPreparedToken!.HelperEpoch),
            InsertionRefusalReason.NonOriginalFocus));
        await Task.Yield();
        clock.FireDueTimers();

        var result = Assert.IsType<InsertionOfferAdmitted>(await offer).Result;
        Assert.Equal(InsertionOutcome.SubmittedUnconfirmed, result.Outcome);
        Assert.Equal(InsertionResultReason.DispatchTimedOut, result.Reason);
        Assert.True(result.Attempted);
    }

    [Fact]
    public async Task BackwardCivilClockAdjustmentCannotExtendTheMonotonicTicketLease()
    {
        var clock = new ManualTimeProvider();
        var adapter = ScriptedAdapter.Success();
        var coordinator = new InsertionCoordinator(adapter, clock);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);

        clock.AdjustUtc(TimeSpan.FromDays(-2));
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(30));
        await Task.Yield();
        var result = Assert.IsType<InsertionOfferAdmitted>(
            await coordinator.OfferFinalAsync(ticket, recording, "expired")).Result;

        Assert.Equal(InsertionResultReason.TicketExpired, result.Reason);
        Assert.Equal(InsertionOutcome.RefusedBeforeDelivery, result.Outcome);
        Assert.Equal(0, adapter.PrepareCalls);
    }

    [Fact]
    public async Task ForwardCivilClockAdjustmentCannotShortenTheMonotonicTicketLease()
    {
        var clock = new ManualTimeProvider();
        var adapter = ScriptedAdapter.Success();
        var coordinator = new InsertionCoordinator(adapter, clock);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);

        clock.AdjustUtc(TimeSpan.FromDays(2));
        var result = Assert.IsType<InsertionOfferAdmitted>(
            await coordinator.OfferFinalAsync(ticket, recording, "still live")).Result;

        Assert.Equal(InsertionOutcome.ConfirmedByAdapterObservation, result.Outcome);
    }

    [Fact]
    public async Task TerminalTicketsDisposeAllOwnedTimersAcrossRefusalSuccessAndClose()
    {
        var clock = new ManualTimeProvider();
        var refusalAdapter = ScriptedAdapter.Success(capture: (call, _) =>
            Task.FromResult<CaptureReply>(new CaptureRefused(
                adapterIdentity(call, ScriptedAdapter.Epoch), InsertionRefusalReason.UnsupportedAdapter)));
        var refusalCoordinator = new InsertionCoordinator(refusalAdapter, clock);
        for (var index = 0; index < 4; index++)
        {
            var recording = Guid.NewGuid();
            var ticket = refusalCoordinator.BeginCapture();
            refusalCoordinator.BindRecording(ticket, recording);
            await refusalCoordinator.CaptureCompletion(ticket);
            await refusalCoordinator.OfferFinalAsync(ticket, recording, new string('r', 5000 + index));
            Assert.Equal(0, clock.PendingTimerCount);
        }

        var successCoordinator = new InsertionCoordinator(ScriptedAdapter.Success(), clock);
        var successRecording = Guid.NewGuid();
        var success = successCoordinator.BeginCapture();
        successCoordinator.BindRecording(success, successRecording);
        await successCoordinator.CaptureCompletion(success);
        await successCoordinator.OfferFinalAsync(success, successRecording, "success");
        Assert.Equal(0, clock.PendingTimerCount);

        var closeCoordinator = new InsertionCoordinator(ScriptedAdapter.Success(), clock);
        var waiting = closeCoordinator.BeginCapture();
        await closeCoordinator.CaptureCompletion(waiting);
        Assert.Equal(1, clock.PendingTimerCount);
        closeCoordinator.Close();
        Assert.Equal(0, clock.PendingTimerCount);
    }

    [Fact]
    public async Task ReentrantClockCancellationCannotLatchAttemptOrResurrectTerminalState()
    {
        var clock = new ManualTimeProvider();
        InsertionCoordinator? coordinator = null;
        InsertionTicket? ticket = null;
        var adapter = ScriptedAdapter.Success(prepare: (call, _, _, _) =>
        {
            clock.OnNextClockRead(() =>
                clock.OnNextClockRead(() => coordinator!.Cancel(ticket!)));
            return Task.FromResult<PrepareReply>(new Ready(
                adapterIdentity(call, ScriptedAdapter.Epoch),
                new PreparedTargetToken(ScriptedAdapter.Epoch, Guid.NewGuid())));
        });
        coordinator = new InsertionCoordinator(adapter, clock);
        var recording = Guid.NewGuid();
        ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);

        var result = Assert.IsType<InsertionOfferAdmitted>(
            await coordinator.OfferFinalAsync(ticket, recording, "cancelled by clock")).Result;
        var snapshot = coordinator.GetSnapshot(ticket)!;

        Assert.Equal(InsertionResultReason.Cancelled, result.Reason);
        Assert.Equal(InsertionOutcome.RefusedBeforeDelivery, result.Outcome);
        Assert.False(result.Attempted);
        Assert.Equal(InsertionState.Terminal, snapshot.State);
        Assert.False(snapshot.Attempted);
        Assert.Equal(0, adapter.DispatchCalls);
    }

    [Fact]
    public async Task CancellationAtPreTransformBoundaryRetainsOriginalAndSkipsLocalPreparationPipeline()
    {
        var clock = new ManualTimeProvider();
        InsertionCoordinator? coordinator = null;
        InsertionTicket? ticket = null;
        var contextReplyReturned=false;
        var completionTimestampReached=false;
        var runnerWakeTimestampReached=false;
        var preparationTimestampReached=false;
        var postTransformTimestampReached=false;
        var original = new string("  mixed CASE with boundary facts  ".ToCharArray());
        var adapter = ScriptedAdapter.Success(context: (call, target, snapshot, _) =>
        {
            clock.OnNextClockRead(() =>
            {
                completionTimestampReached=true;
                clock.OnNextClockRead(() =>
                {
                    runnerWakeTimestampReached=true;
                    clock.OnNextClockRead(() =>
                    {
                        preparationTimestampReached=true;
                        coordinator!.Cancel(ticket!);
                        clock.OnNextClockRead(() => postTransformTimestampReached=true);
                    });
                });
            });
            ContextReply reply=new ContextReady(
                adapterIdentity(call, target.HelperEpoch),
                new PreparationEvidenceToken(target.HelperEpoch, Guid.NewGuid()),
                new InsertionContextFacts(ContextSentenceBoundary.Continuation,
                    ContextSeparatorBoundary.Permit, ContextSeparatorBoundary.Suppress),
                new InsertionPolicySelection(snapshot.SnapshotId, snapshot.RulesRevision, 0,
                    InsertionCleanupCategory.Generic, CleanupMode.Dictation, ExactTextReason.None));
            contextReplyReturned=true;
            return Task.FromResult(reply);
        });
        coordinator = new InsertionCoordinator(adapter, clock);
        var recording = Guid.NewGuid();
        ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);

        var result = Assert.IsType<InsertionOfferAdmitted>(
            await coordinator.OfferFinalAsync(ticket, recording, original)).Result;

        Assert.Equal(InsertionResultReason.Cancelled, result.Reason);
        Assert.False(result.Attempted);
        Assert.Same(original, result.FinalText);
        Assert.True(contextReplyReturned);
        Assert.True(completionTimestampReached);
        Assert.True(runnerWakeTimestampReached);
        Assert.True(preparationTimestampReached);
        Assert.False(postTransformTimestampReached);
        Assert.Equal(0, adapter.PrepareCalls);
        Assert.Equal(0, adapter.DispatchCalls);
    }

    [Fact]
    public async Task SynchronousCaptureAndAsynchronousPrepareExceptionsAreSanitizedRefusals()
    {
        var synchronous = ScriptedAdapter.Success(capture: (_, _) => throw new InvalidOperationException("secret target"));
        var syncResult = await RunAsync(synchronous, "retained");
        Assert.Equal(InsertionResultReason.AdapterFailure, syncResult.Reason);
        Assert.False(syncResult.Attempted);

        var asynchronous = ScriptedAdapter.Success(prepare: async (_, _, _, _) =>
        {
            await Task.Yield();
            throw new InvalidOperationException("secret provider");
        });
        var asyncResult = await RunAsync(asynchronous, "retained");
        Assert.Equal(InsertionResultReason.AdapterFailure, asyncResult.Reason);
        Assert.False(asyncResult.Attempted);
        Assert.DoesNotContain("secret", asyncResult.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConcurrentIdenticalOffersShareOneAdmissionAndOneDispatch()
    {
        var dispatch = NewGate<DispatchReply>();
        var adapter = ScriptedAdapter.Success(dispatch: (_, _, _, _) => dispatch.Task);
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);

        var offers = Enumerable.Range(0, 16)
            .Select(_ => coordinator.OfferFinalAsync(ticket, recording, "same final"))
            .ToArray();
        await adapter.DispatchEntered.Task;
        dispatch.SetResult(adapter.Submission(adapter.LastDispatchCall!, adapter.LastPreparedToken!, 20));
        var results = await Task.WhenAll(offers);

        Assert.All(results, result => Assert.Same(results[0], result));
        Assert.Equal(1, adapter.DispatchCalls);
    }

    [Fact]
    public async Task OldCancelledTicketCannotResurrectAfterANewRecording()
    {
        var adapter = ScriptedAdapter.Success();
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System);
        var oldRecording = Guid.NewGuid();
        var old = coordinator.BeginCapture();
        coordinator.BindRecording(old, oldRecording);
        await coordinator.CaptureCompletion(old);
        coordinator.Cancel(old);
        adapter.CancelOperation(old.OperationId,old.Generation);

        var currentRecording = Guid.NewGuid();
        var current = coordinator.BeginCapture();
        coordinator.BindRecording(current, currentRecording);
        await coordinator.CaptureCompletion(current);
        var currentResult = Assert.IsType<InsertionOfferAdmitted>(
            await coordinator.OfferFinalAsync(current, currentRecording, "new")).Result;
        var oldResult = Assert.IsType<InsertionOfferAdmitted>(
            await coordinator.OfferFinalAsync(old, oldRecording, "old")).Result;

        Assert.Equal(InsertionOutcome.ConfirmedByAdapterObservation, currentResult.Outcome);
        Assert.Equal(InsertionOutcome.RefusedBeforeDelivery, oldResult.Outcome);
        Assert.Equal(InsertionResultReason.Cancelled, oldResult.Reason);
        Assert.Equal(1, adapter.DispatchCalls);
    }

    [Fact]
    public async Task SecondTicketThrowsUntilTheCurrentTicketTerminates()
    {
        var capture = NewGate<CaptureReply>();
        var adapter = ScriptedAdapter.Success(capture: (_, _) => capture.Task);
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System);
        var ticket = coordinator.BeginCapture();

        Assert.Throws<InvalidOperationException>(() => coordinator.BeginCapture());
        coordinator.Cancel(ticket);
        var unavailable = coordinator.BeginCapture();
        Assert.IsType<TargetCaptureRefused>(await coordinator.CaptureCompletion(unavailable));
    }

    [Fact]
    public async Task CancelBeforeAttemptIsImmediateAndRetainsTheFirstFinal()
    {
        var prepare = NewGate<PrepareReply>();
        var adapter = ScriptedAdapter.Success(prepare: (_, _, _, _) => prepare.Task);
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);
        var offer = coordinator.OfferFinalAsync(ticket, recording, "manual copy");
        await adapter.PrepareEntered.Task;

        coordinator.Cancel(ticket);
        var result = Assert.IsType<InsertionOfferAdmitted>(await offer).Result;

        Assert.Equal(InsertionOutcome.RefusedBeforeDelivery, result.Outcome);
        Assert.Equal(InsertionResultReason.Cancelled, result.Reason);
        Assert.False(result.Attempted);
        Assert.Equal("manual copy", result.FinalText);
        Assert.Equal(0, adapter.DispatchCalls);
    }

    [Fact]
    public async Task CancelAfterAttemptIsImmediateAndLateConfirmationStaysUnconfirmed()
    {
        var dispatch = NewGate<DispatchReply>();
        var adapter = ScriptedAdapter.Success(dispatch: (_, _, _, _) => dispatch.Task, returnLateReplies: true);
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);
        var offer = coordinator.OfferFinalAsync(ticket, recording, "maybe");
        await adapter.DispatchEntered.Task;

        coordinator.Cancel(ticket);
        var result = Assert.IsType<InsertionOfferAdmitted>(await offer).Result;
        Assert.Equal(InsertionOutcome.SubmittedUnconfirmed, result.Outcome);
        Assert.True(result.Attempted);

        await adapter.CancellationObserved.Task;
        dispatch.SetResult(adapter.Submission(adapter.LastDispatchCall!, adapter.LastPreparedToken!, 10));
        await adapter.LateDispatchReturned.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1,adapter.LateDispatchReplies);
        Assert.Equal(InsertionOutcome.SubmittedUnconfirmed,
            Assert.IsType<InsertionOfferAdmitted>(await offer).Result.Outcome);
    }

    [Fact]
    public async Task CancelDuringObservationSettlesExplicitLateSuccessfulReplyWithoutConfirmation()
    {
        var observation = NewGate<ObservationReply>();
        var adapter = ScriptedAdapter.Success(observe: (_, _, _) => observation.Task, returnLateReplies: true);
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);
        var offer = coordinator.OfferFinalAsync(ticket, recording, "observe late");
        for(var index=0;index<100&&adapter.ObserveCalls==0;index++)await Task.Yield();
        Assert.Equal(1,adapter.ObserveCalls);

        coordinator.Cancel(ticket);
        var result=Assert.IsType<InsertionOfferAdmitted>(await offer).Result;
        Assert.Equal(InsertionOutcome.SubmittedUnconfirmed,result.Outcome);
        await adapter.CancellationObserved.Task;
        observation.SetResult(new ExactInsertedSpanObserved(adapterIdentity(
            adapter.LastObserveCall!,adapter.LastPreparedToken!.HelperEpoch)));
        await adapter.LateObservationReturned.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1,adapter.LateObservationReplies);
        Assert.Equal(InsertionOutcome.SubmittedUnconfirmed,Assert.IsType<InsertionOfferAdmitted>(await offer).Result.Outcome);
    }

    [Fact]
    public async Task GatedCancellationCallbackDoesNotRunInlineOrBlockLogicalCancellation()
    {
        var adapterTask = NewGate<CaptureReply>();
        var callbackEntered = NewGate();
        var callbackRelease = NewGate();
        var captureNumber = 0;
        var adapter = ScriptedAdapter.Success(capture: async (call, ct) =>
        {
            if (Interlocked.Increment(ref captureNumber) > 1)
                return new Captured(adapterIdentity(call, ScriptedAdapter.Epoch),
                    new TargetToken(ScriptedAdapter.Epoch, Guid.NewGuid()));
            using var registration = ct.Register(() =>
            {
                callbackEntered.SetResult();
                callbackRelease.Task.GetAwaiter().GetResult();
                throw new InvalidOperationException("synthetic callback failure");
            });
            return await adapterTask.Task;
        });
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        var cancelReturned = Task.Run(() => coordinator.Cancel(ticket));
        await cancelReturned.WaitAsync(TimeSpan.FromSeconds(1));
        await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var retained = Assert.IsType<InsertionOfferAdmitted>(
            await coordinator.OfferFinalAsync(ticket, recording, "manual")).Result;

        Assert.Equal(InsertionResultReason.Cancelled, retained.Reason);
        Assert.False(retained.Attempted);

        adapterTask.SetResult(adapter.Captured(adapter.LastCaptureCall!));
        callbackRelease.SetResult();
        InsertionTicket? recovered = null;
        for (var index = 0; index < 100; index++)
        {
            var nextRecording = Guid.NewGuid();
            var next = coordinator.BeginCapture();
            coordinator.BindRecording(next, nextRecording);
            if (await coordinator.CaptureCompletion(next) is TargetCaptured)
            {
                recovered = next;
                break;
            }
            await coordinator.OfferFinalAsync(next, nextRecording, "unavailable");
            await Task.Delay(10);
        }
        Assert.NotNull(recovered);
        Assert.Equal(2, adapter.CaptureCalls);
    }

    [Fact]
    public async Task WrongDispatchAndObservationIdentitiesCanNeverConfirm()
    {
        var wrongDispatch = ScriptedAdapter.Success(dispatch: (call, target, batch, _) =>
            Task.FromResult<DispatchReply>(new SubmissionCount(new InsertionReplyIdentity(
                InsertionCall.CurrentProtocolVersion, call.OperationId, call.Generation, Guid.NewGuid(), target.HelperEpoch), batch.Events.Count)));
        var dispatchResult = await RunAsync(wrongDispatch, "dispatch");
        Assert.Equal(InsertionOutcome.SubmittedUnconfirmed, dispatchResult.Outcome);
        Assert.Equal(InsertionResultReason.InvalidReply, dispatchResult.Reason);

        var wrongObservation = ScriptedAdapter.Success(observe: (call, _, _) =>
            Task.FromResult<ObservationReply>(new ExactInsertedSpanObserved(
                adapterIdentity(call, Guid.NewGuid()))));
        var observationResult = await RunAsync(wrongObservation, "observe");
        Assert.Equal(InsertionOutcome.SubmittedUnconfirmed, observationResult.Outcome);
        Assert.Equal(InsertionResultReason.InvalidReply, observationResult.Reason);
    }

    [Fact]
    public async Task AbandonedCallMakesFreshTicketsRefuseUntilCallAndCancellationSettle()
    {
        var clock = new ManualTimeProvider();
        var capture = NewGate<CaptureReply>();
        var cancellationEntered = NewGate();
        var cancellationRelease = NewGate();
        var captureNumber = 0;
        var adapter = ScriptedAdapter.Success(capture: async (call, ct) =>
        {
            if (Interlocked.Increment(ref captureNumber) > 1)
                return new Captured(adapterIdentity(call, ScriptedAdapter.Epoch),
                    new TargetToken(ScriptedAdapter.Epoch, Guid.NewGuid()));
            using var registration = ct.Register(() =>
            {
                cancellationEntered.SetResult();
                cancellationRelease.Task.GetAwaiter().GetResult();
            });
            return await capture.Task;
        });
        var coordinator = new InsertionCoordinator(adapter, clock);
        var firstRecording = Guid.NewGuid();
        var first = coordinator.BeginCapture();
        coordinator.BindRecording(first, firstRecording);
        var firstOffer = coordinator.OfferFinalAsync(first, firstRecording, "first");
        clock.Advance(TimeSpan.FromSeconds(1));
        await firstOffer;
        await cancellationEntered.Task;

        for (var index = 0; index < 3; index++)
        {
            var recording = Guid.NewGuid();
            var unavailable = coordinator.BeginCapture();
            coordinator.BindRecording(unavailable, recording);
            var refused = Assert.IsType<InsertionOfferAdmitted>(
                await coordinator.OfferFinalAsync(unavailable, recording, $"retained-{index}")).Result;
            Assert.Equal(InsertionResultReason.AdapterUnavailable, refused.Reason);
        }
        Assert.Equal(1, adapter.CaptureCalls);

        capture.SetResult(adapter.Captured(adapter.LastCaptureCall!));
        cancellationRelease.SetResult();
        InsertionTicket? recovered = null;
        for (var index = 0; index < 100; index++)
        {
            var candidateRecording = Guid.NewGuid();
            var candidate = coordinator.BeginCapture();
            coordinator.BindRecording(candidate, candidateRecording);
            if (await coordinator.CaptureCompletion(candidate) is TargetCaptured)
            {
                recovered = candidate;
                break;
            }
            await coordinator.OfferFinalAsync(candidate, candidateRecording, "still unavailable");
            await Task.Delay(10);
        }

        Assert.NotNull(recovered);
        Assert.Equal(2, adapter.CaptureCalls);
    }

    [Fact]
    public void AdapterSettlementBeforeTimeoutCancellationReservationKeepsCallOwned()
    {
        var lifetime = new InsertionCoordinator.AdapterCallLifetime();

        Assert.False(lifetime.PublishAdapterSettlement());
        Assert.False(lifetime.IsReleased);

        Assert.False(lifetime.ResolveRunnerDecision(cancellationRequired: true));
        Assert.True(lifetime.CancellationRequired);
        Assert.False(lifetime.IsReleased);

        Assert.True(lifetime.PublishCancellationSettlement());
        Assert.True(lifetime.IsReleased);
    }

    [Fact]
    public async Task AdapterSettlementDoesNotReleaseSlotWhileCancellationNotificationIsPending()
    {
        var clock = new ManualTimeProvider();
        var adapterSettles = NewGate<CaptureReply>();
        var notificationEntered = NewGate();
        var notificationSettles = NewGate();
        var captureNumber = 0;
        var adapter = ScriptedAdapter.Success(capture: (call, ct) =>
        {
            if (Interlocked.Increment(ref captureNumber) > 1)
                return Task.FromResult<CaptureReply>(new Captured(
                    adapterIdentity(call, ScriptedAdapter.Epoch),
                    new TargetToken(ScriptedAdapter.Epoch, Guid.NewGuid())));
            ct.Register(() =>
            {
                notificationEntered.SetResult();
                notificationSettles.Task.GetAwaiter().GetResult();
            });
            return adapterSettles.Task;
        });
        var coordinator = new InsertionCoordinator(adapter, clock);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        var offer = coordinator.OfferFinalAsync(ticket, recording, "first");
        clock.AdvanceMonotonic(TimeSpan.FromSeconds(1));
        await offer;
        await notificationEntered.Task;

        adapterSettles.SetResult(adapter.Captured(adapter.LastCaptureCall!));
        await Task.Yield();
        await AssertFreshTicketIsUnavailableAsync(coordinator);
        Assert.Equal(1, adapter.CaptureCalls);

        notificationSettles.SetResult();
        await AssertEventuallyCapturesFreshTicketAsync(coordinator);
        Assert.Equal(2, adapter.CaptureCalls);
    }

    [Fact]
    public async Task CompletionTimestampReentrantCancellationReservesNotificationBeforeSlotRelease()
    {
        var clock = new ManualTimeProvider();
        var adapterSettles = NewGate<CaptureReply>();
        var notificationEntered = NewGate();
        var notificationSettles = NewGate();
        var captureNumber = 0;
        InsertionCoordinator? coordinator = null;
        InsertionTicket? ticket = null;
        var adapter = ScriptedAdapter.Success(capture: (call, ct) =>
        {
            if (Interlocked.Increment(ref captureNumber) > 1)
                return Task.FromResult<CaptureReply>(new Captured(
                    adapterIdentity(call, ScriptedAdapter.Epoch),
                    new TargetToken(ScriptedAdapter.Epoch, Guid.NewGuid())));
            ct.Register(() =>
            {
                notificationEntered.SetResult();
                notificationSettles.Task.GetAwaiter().GetResult();
            });
            return adapterSettles.Task;
        });
        coordinator = new InsertionCoordinator(adapter, clock);
        var recording = Guid.NewGuid();
        ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        var offer = coordinator.OfferFinalAsync(ticket, recording, "race");
        clock.OnNextClockRead(() => coordinator.Cancel(ticket));

        adapterSettles.SetResult(adapter.Captured(adapter.LastCaptureCall!));
        var result = Assert.IsType<InsertionOfferAdmitted>(await offer).Result;
        await notificationEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(InsertionResultReason.Cancelled, result.Reason);
        Assert.False(result.Attempted);
        await AssertFreshTicketIsUnavailableAsync(coordinator);
        Assert.Equal(1, adapter.CaptureCalls);

        notificationSettles.SetResult();
        await AssertEventuallyCapturesFreshTicketAsync(coordinator);
        Assert.Equal(2, adapter.CaptureCalls);
    }

    [Fact]
    public async Task CancellationNotificationSettlementDoesNotReleaseSlotWhileAdapterIsPending()
    {
        var clock = new ManualTimeProvider();
        var adapterSettles = NewGate<CaptureReply>();
        var notificationEntered = NewGate();
        var notificationSettles = NewGate();
        var captureNumber = 0;
        var adapter = ScriptedAdapter.Success(capture: (call, ct) =>
        {
            if (Interlocked.Increment(ref captureNumber) > 1)
                return Task.FromResult<CaptureReply>(new Captured(
                    adapterIdentity(call, ScriptedAdapter.Epoch),
                    new TargetToken(ScriptedAdapter.Epoch, Guid.NewGuid())));
            ct.Register(() =>
            {
                notificationEntered.SetResult();
                notificationSettles.Task.GetAwaiter().GetResult();
            });
            return adapterSettles.Task;
        });
        var coordinator = new InsertionCoordinator(adapter, clock);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        var offer = coordinator.OfferFinalAsync(ticket, recording, "first");
        clock.AdvanceMonotonic(TimeSpan.FromSeconds(1));
        await offer;
        await notificationEntered.Task;

        notificationSettles.SetResult();
        await Task.Yield();
        await AssertFreshTicketIsUnavailableAsync(coordinator);
        Assert.Equal(1, adapter.CaptureCalls);

        adapterSettles.SetResult(adapter.Captured(adapter.LastCaptureCall!));
        await AssertEventuallyCapturesFreshTicketAsync(coordinator);
        Assert.Equal(2, adapter.CaptureCalls);
    }

    [Fact]
    public async Task CloseIsIdempotentAndPreventsNewTicketsWithoutBlockingOnAdapter()
    {
        var prepare = NewGate<PrepareReply>();
        var adapter = ScriptedAdapter.Success(prepare: (_, _, _, _) => prepare.Task);
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);
        var offer = coordinator.OfferFinalAsync(ticket, recording, "retained");
        await adapter.PrepareEntered.Task;

        coordinator.Close();
        coordinator.Close();

        var result = Assert.IsType<InsertionOfferAdmitted>(await offer).Result;
        Assert.Equal(InsertionResultReason.Closed, result.Reason);
        Assert.Throws<ObjectDisposedException>(() => coordinator.BeginCapture());
    }

    [Fact]
    public void LogicalValuesRejectEmptyIdsInvalidVersionsAndEnumRanges()
    {
        Assert.Throws<ArgumentException>(() => new TargetToken(Guid.Empty, Guid.NewGuid()));
        Assert.Throws<ArgumentException>(() => new PreparedTargetToken(Guid.NewGuid(), Guid.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => new InsertionReplyIdentity(
            1, Guid.NewGuid(), 1, Guid.NewGuid(), Guid.NewGuid()));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CaptureRefused(
            ValidIdentity(), (InsertionRefusalReason)999));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SubmissionCount(ValidIdentity(), -1));
    }

    private static async Task<InsertionResult> RunAsync(ScriptedAdapter adapter, string text)
    {
        var coordinator = new InsertionCoordinator(adapter, TimeProvider.System);
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);
        return Assert.IsType<InsertionOfferAdmitted>(
            await coordinator.OfferFinalAsync(ticket, recording, text)).Result;
    }

    private static async Task<InsertionResult> RunGrammarAsync(ScriptedAdapter adapter,
        ScriptedPolisher polisher, TimeProvider timeProvider, string text,
        string configurationRevision, string dictionaryRevision, bool smartSpacingEnabled = true)
    {
        var coordinator = new InsertionCoordinator(adapter, timeProvider, polisher);
        var caller = Guid.NewGuid();
        var ticket = coordinator.BeginCapture(
            new InsertionPolicySnapshot(caller, InsertionPolicySnapshot.CurrentRulesRevision, true, [], smartSpacingEnabled),
            new GrammarSnapshot(caller, configurationRevision, dictionaryRevision, true,
                GrammarLevel.High, [], "en", true));
        var recording = Guid.NewGuid();
        coordinator.BindRecording(ticket, recording);
        await coordinator.CaptureCompletion(ticket);
        return Assert.IsType<InsertionOfferAdmitted>(
            await coordinator.OfferFinalAsync(ticket, recording, text)).Result;
    }

    private static InsertionReplyIdentity adapterIdentity(InsertionCall call, Guid epoch) =>
        new(call.ProtocolVersion, call.OperationId, call.Generation, call.RequestId, epoch);

    private static InsertionReplyIdentity ValidIdentity() =>
        new(InsertionCall.CurrentProtocolVersion, Guid.NewGuid(), 1, Guid.NewGuid(), Guid.NewGuid());

    private static TaskCompletionSource<T> NewGate<T>() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource NewGate() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task AssertFreshTicketIsUnavailableAsync(InsertionCoordinator coordinator)
    {
        var recording = Guid.NewGuid();
        var ticket = coordinator.BeginCapture();
        coordinator.BindRecording(ticket, recording);
        var capture = await coordinator.CaptureCompletion(ticket);
        Assert.Equal(InsertionResultReason.AdapterUnavailable,
            Assert.IsType<TargetCaptureRefused>(capture).Reason);
        await coordinator.OfferFinalAsync(ticket, recording, "unavailable");
    }

    private static async Task AssertEventuallyCapturesFreshTicketAsync(InsertionCoordinator coordinator)
    {
        for (var index = 0; index < 100; index++)
        {
            var recording = Guid.NewGuid();
            var ticket = coordinator.BeginCapture();
            coordinator.BindRecording(ticket, recording);
            if (await coordinator.CaptureCompletion(ticket) is TargetCaptured) return;
            await coordinator.OfferFinalAsync(ticket, recording, "unavailable");
            await Task.Delay(10);
        }
        Assert.Fail("The adapter slot did not recover after both settlements.");
    }

    [Fact]
    public async Task ScriptedSuccessAdapterRejectsReusedCrossIdentityAndConsumedStageInputs()
    {
        var reused = ScriptedAdapter.Success();
        var operation = Guid.NewGuid();
        var request = Guid.NewGuid();
        var captureCall = new InsertionCall(operation, 1, request, 1000);
        var target = Assert.IsType<Captured>(await reused.CaptureOriginalAsync(captureCall, default)).Target;
        await Assert.ThrowsAsync<InvalidOperationException>(() => reused.ReadContextOnceAsync(
            new InsertionCall(operation, 1, request, 1000), target, InsertionPolicySnapshot.CreateForOperation(CleanupSettings.Default), default));

        var crossGeneration = ScriptedAdapter.Success();
        target = Assert.IsType<Captured>(await crossGeneration.CaptureOriginalAsync(
            new InsertionCall(operation, 1, Guid.NewGuid(), 1000), default)).Target;
        await Assert.ThrowsAsync<InvalidOperationException>(() => crossGeneration.ReadContextOnceAsync(
            new InsertionCall(operation, 2, Guid.NewGuid(), 1000), target, InsertionPolicySnapshot.CreateForOperation(CleanupSettings.Default), default));

        var consumed = ScriptedAdapter.Success();
        target = Assert.IsType<Captured>(await consumed.CaptureOriginalAsync(
            new InsertionCall(operation, 1, Guid.NewGuid(), 1000), default)).Target;
        var evidence = Assert.IsType<ContextReady>(await consumed.ReadContextOnceAsync(
            new InsertionCall(operation, 1, Guid.NewGuid(), 1000), target, InsertionPolicySnapshot.CreateForOperation(CleanupSettings.Default), default)).Evidence;
        var batch = Assert.IsType<UnicodeBatchCreated>(UnicodeInsertionBatch.TryCreate("one use")).Batch;
        _ = Assert.IsType<Ready>(await consumed.PrepareAsync(
            new InsertionCall(operation, 1, Guid.NewGuid(), 1000), evidence, batch, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => consumed.PrepareAsync(
            new InsertionCall(operation, 1, Guid.NewGuid(), 1000), evidence, batch, default));
    }

    [Fact]
    public async Task ScriptedSuccessAdapterRequiresExplicitCancellationAndSettlementBeforeHigherGenerationCapture()
    {
        var firstReply = NewGate<CaptureReply>();
        var firstOperation = Guid.NewGuid();
        var secondOperation = Guid.NewGuid();
        var firstCall = new InsertionCall(firstOperation, 1, Guid.NewGuid(), 1000);
        var adapter = ScriptedAdapter.Success(capture: (call, _) =>
            call.OperationId == firstOperation
                ? firstReply.Task
                : Task.FromResult<CaptureReply>(new Captured(
                    adapterIdentity(call, ScriptedAdapter.Epoch), new TargetToken(ScriptedAdapter.Epoch, Guid.NewGuid()))));
        using var firstCancellation = new CancellationTokenSource();
        var first = adapter.CaptureOriginalAsync(firstCall, firstCancellation.Token);

        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.CaptureOriginalAsync(
            new InsertionCall(secondOperation, 2, Guid.NewGuid(), 1000), default));
        firstCancellation.Cancel();
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.CaptureOriginalAsync(
            new InsertionCall(secondOperation, 2, Guid.NewGuid(), 1000), default));

        firstReply.SetResult(new Captured(
            adapterIdentity(firstCall, ScriptedAdapter.Epoch), new TargetToken(ScriptedAdapter.Epoch, Guid.NewGuid())));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.IsType<Captured>(await adapter.CaptureOriginalAsync(
            new InsertionCall(secondOperation, 2, Guid.NewGuid(), 1000), default));
        var thirdOperation = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.CaptureOriginalAsync(
            new InsertionCall(thirdOperation, 3, Guid.NewGuid(), 1000), default));
        adapter.CancelOperation(secondOperation, 2);
        Assert.IsType<Captured>(await adapter.CaptureOriginalAsync(
            new InsertionCall(thirdOperation, 3, Guid.NewGuid(), 1000), default));
    }

    [Fact]
    public async Task ScriptedNoncooperativeAdapterReturnsLateCaptureDispatchAndObservationReplies()
    {
        var captureGate=NewGate<CaptureReply>();var dispatchGate=NewGate<DispatchReply>();var observationGate=NewGate<ObservationReply>();
        var firstOperation=Guid.NewGuid();var secondOperation=Guid.NewGuid();var thirdOperation=Guid.NewGuid();
        var adapter=ScriptedAdapter.Success(
            capture:(call,_)=>call.OperationId==firstOperation?captureGate.Task:Task.FromResult<CaptureReply>(new Captured(adapterIdentity(call,ScriptedAdapter.Epoch),new TargetToken(ScriptedAdapter.Epoch,Guid.NewGuid()))),
            dispatch:(call,target,batch,_)=>call.OperationId==secondOperation?dispatchGate.Task:Task.FromResult<DispatchReply>(new SubmissionCount(adapterIdentity(call,target.HelperEpoch),batch.Events.Count)),
            observe:(call,target,_)=>call.OperationId==thirdOperation?observationGate.Task:Task.FromResult<ObservationReply>(new ExactInsertedSpanObserved(adapterIdentity(call,target.HelperEpoch))),
            returnLateReplies:true);

        var firstCall=new InsertionCall(firstOperation,1,Guid.NewGuid(),1000);using var captureCancellation=new CancellationTokenSource();var captureTask=adapter.CaptureOriginalAsync(firstCall,captureCancellation.Token);captureCancellation.Cancel();var lateTarget=new TargetToken(ScriptedAdapter.Epoch,Guid.NewGuid());captureGate.SetResult(new Captured(adapterIdentity(firstCall,ScriptedAdapter.Epoch),lateTarget));var lateCapture=Assert.IsType<Captured>(await captureTask);Assert.Equal(lateTarget,lateCapture.Target);

        var secondCaptureCall=new InsertionCall(secondOperation,2,Guid.NewGuid(),1000);var secondTarget=Assert.IsType<Captured>(await adapter.CaptureOriginalAsync(secondCaptureCall,default)).Target;var secondContextCall=new InsertionCall(secondOperation,2,Guid.NewGuid(),1000);var secondEvidence=Assert.IsType<ContextReady>(await adapter.ReadContextOnceAsync(secondContextCall,secondTarget,InsertionPolicySnapshot.CreateForOperation(CleanupSettings.Default),default)).Evidence;var secondBatch=Assert.IsType<UnicodeBatchCreated>(UnicodeInsertionBatch.TryCreate("late dispatch")).Batch;var secondPrepareCall=new InsertionCall(secondOperation,2,Guid.NewGuid(),1000);var secondPrepared=Assert.IsType<Ready>(await adapter.PrepareAsync(secondPrepareCall,secondEvidence,secondBatch,default)).Target;var secondDispatchCall=new InsertionCall(secondOperation,2,Guid.NewGuid(),1000);using var dispatchCancellation=new CancellationTokenSource();var dispatchTask=adapter.DispatchOnceAsync(secondDispatchCall,secondPrepared,secondBatch,dispatchCancellation.Token);dispatchCancellation.Cancel();dispatchGate.SetResult(new SubmissionCount(adapterIdentity(secondDispatchCall,secondPrepared.HelperEpoch),secondBatch.Events.Count));Assert.IsType<SubmissionCount>(await dispatchTask);

        var thirdCaptureCall=new InsertionCall(thirdOperation,3,Guid.NewGuid(),1000);var thirdTarget=Assert.IsType<Captured>(await adapter.CaptureOriginalAsync(thirdCaptureCall,default)).Target;var thirdContextCall=new InsertionCall(thirdOperation,3,Guid.NewGuid(),1000);var thirdEvidence=Assert.IsType<ContextReady>(await adapter.ReadContextOnceAsync(thirdContextCall,thirdTarget,InsertionPolicySnapshot.CreateForOperation(CleanupSettings.Default),default)).Evidence;var thirdBatch=Assert.IsType<UnicodeBatchCreated>(UnicodeInsertionBatch.TryCreate("late observation")).Batch;var thirdPrepareCall=new InsertionCall(thirdOperation,3,Guid.NewGuid(),1000);var thirdPrepared=Assert.IsType<Ready>(await adapter.PrepareAsync(thirdPrepareCall,thirdEvidence,thirdBatch,default)).Target;var thirdDispatchCall=new InsertionCall(thirdOperation,3,Guid.NewGuid(),1000);Assert.IsType<SubmissionCount>(await adapter.DispatchOnceAsync(thirdDispatchCall,thirdPrepared,thirdBatch,default));var thirdObserveCall=new InsertionCall(thirdOperation,3,Guid.NewGuid(),1000);using var observationCancellation=new CancellationTokenSource();var observationTask=adapter.ObserveAsync(thirdObserveCall,thirdPrepared,observationCancellation.Token);observationCancellation.Cancel();observationGate.SetResult(new ExactInsertedSpanObserved(adapterIdentity(thirdObserveCall,thirdPrepared.HelperEpoch)));Assert.IsType<ExactInsertedSpanObserved>(await observationTask);
        Assert.Equal(1,adapter.LateCaptureReplies);Assert.Equal(1,adapter.LateDispatchReplies);Assert.Equal(1,adapter.LateObservationReplies);
    }

    private sealed class ScriptedPolisher : ILocalGrammarPolisher
    {
        private readonly Func<GrammarRequest, object> _handler;
        internal ScriptedPolisher(Func<GrammarRequest, GrammarResult> handler) => _handler = request => handler(request);
        internal ScriptedPolisher(Func<GrammarRequest, Task<GrammarResult>> handler) => _handler = request => handler(request);
        internal List<GrammarRequest> Requests { get; } = [];
        public Task<GrammarResult> PolishAsync(GrammarRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var value = _handler(request);
            return value is Task<GrammarResult> task ? task : Task.FromResult((GrammarResult)value);
        }
    }

    private sealed class ScriptedAdapter : IInsertionAdapter
    {
        internal static readonly Guid Epoch = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        private readonly Func<InsertionCall, CancellationToken, Task<CaptureReply>> _capture;
        private readonly Func<InsertionCall, TargetToken, InsertionPolicySnapshot, CancellationToken, Task<ContextReply>> _context;
        private readonly Func<InsertionCall, PreparationEvidenceToken, UnicodeInsertionBatch, CancellationToken, Task<PrepareReply>> _prepare;
        private readonly Func<InsertionCall, PreparedTargetToken, UnicodeInsertionBatch, CancellationToken, Task<DispatchReply>> _dispatch;
        private readonly Func<InsertionCall, PreparedTargetToken, CancellationToken, Task<ObservationReply>> _observe;
        private readonly bool _returnLateReplies;
        private readonly object _stateGate = new();
        private ScriptedPhase _phase;
        private Guid _operation;
        private long _generation;
        private long _highWater;
        private readonly HashSet<Guid> _requests = [];
        private TargetToken? _target;
        private PreparationEvidenceToken? _evidence;
        private PreparedTargetToken? _prepared;
        private UnicodeInsertionBatch? _batch;
        private bool _callbackPending;
        private bool _cancelRequested;

        private ScriptedAdapter(
            Func<InsertionCall, CancellationToken, Task<CaptureReply>>? capture,
            Func<InsertionCall, TargetToken, InsertionPolicySnapshot, CancellationToken, Task<ContextReply>>? context,
            Func<InsertionCall, PreparationEvidenceToken, UnicodeInsertionBatch, CancellationToken, Task<PrepareReply>>? prepare,
            Func<InsertionCall, PreparedTargetToken, UnicodeInsertionBatch, CancellationToken, Task<DispatchReply>>? dispatch,
            Func<InsertionCall, PreparedTargetToken, CancellationToken, Task<ObservationReply>>? observe,
            bool returnLateReplies)
        {
            _returnLateReplies = returnLateReplies;
            _capture = capture ?? ((call, _) => Task.FromResult<CaptureReply>(Captured(call)));
            _context = context ?? ((call, _, snapshot, _) => Task.FromResult<ContextReply>(new ContextReady(
                adapterIdentity(call, Epoch), new PreparationEvidenceToken(Epoch, Guid.NewGuid()),
                new InsertionContextFacts(ContextSentenceBoundary.Start, ContextSeparatorBoundary.Suppress, ContextSeparatorBoundary.Suppress),
                new InsertionPolicySelection(snapshot.SnapshotId, snapshot.RulesRevision, 0,
                    InsertionCleanupCategory.Generic, CleanupMode.Dictation, ExactTextReason.None))));
            _prepare = prepare ?? ((call, _, _, _) => Task.FromResult<PrepareReply>(
                new Ready(adapterIdentity(call, Epoch), new PreparedTargetToken(Epoch, Guid.NewGuid()))));
            _dispatch = dispatch ?? ((call, target, batch, _) => Task.FromResult<DispatchReply>(
                Submission(call, target, batch.Events.Count)));
            _observe = observe ?? ((call, target, _) => Task.FromResult<ObservationReply>(
                new ExactInsertedSpanObserved(adapterIdentity(call, target.HelperEpoch))));
        }

        internal int CaptureCalls { get; private set; }
        internal int ContextCalls { get; private set; }
        internal int PrepareCalls { get; private set; }
        internal int DispatchCalls { get; private set; }
        internal int ObserveCalls { get; private set; }
        internal int LateCaptureReplies { get; private set; }
        internal int LateDispatchReplies { get; private set; }
        internal int LateObservationReplies { get; private set; }
        internal InsertionCall? LastCaptureCall { get; private set; }
        internal InsertionCall? LastDispatchCall { get; private set; }
        internal InsertionCall? LastObserveCall { get; private set; }
        internal PreparedTargetToken? LastPreparedToken { get; private set; }
        internal TaskCompletionSource PrepareEntered { get; } = NewGate();
        internal TaskCompletionSource DispatchEntered { get; } = NewGate();
        internal TaskCompletionSource CancellationObserved { get; } = NewGate();
        internal TaskCompletionSource LateCaptureReturned { get; } = NewGate();
        internal TaskCompletionSource LateDispatchReturned { get; } = NewGate();
        internal TaskCompletionSource LateObservationReturned { get; } = NewGate();

        internal static ScriptedAdapter Success(
            Func<InsertionCall, CancellationToken, Task<CaptureReply>>? capture = null,
            Func<InsertionCall, TargetToken, InsertionPolicySnapshot, CancellationToken, Task<ContextReply>>? context = null,
            Func<InsertionCall, PreparationEvidenceToken, UnicodeInsertionBatch, CancellationToken, Task<PrepareReply>>? prepare = null,
            Func<InsertionCall, PreparedTargetToken, UnicodeInsertionBatch, CancellationToken, Task<DispatchReply>>? dispatch = null,
            Func<InsertionCall, PreparedTargetToken, CancellationToken, Task<ObservationReply>>? observe = null,
            bool returnLateReplies = false) =>
            new(capture, context, prepare, dispatch, observe, returnLateReplies);

        public async Task<CaptureReply> CaptureOriginalAsync(InsertionCall call, CancellationToken ct)
        {
            CaptureCalls++; LastCaptureCall = call;
            lock (_stateGate) { if (call.Generation <= _highWater || _phase != ScriptedPhase.Idle) throw Invalid(); Begin(call, ScriptedPhase.Capturing); _highWater = call.Generation; }
            ArmCancellation(call, ct);
            try
            {
                var reply = await _capture(call, ct);
                bool cancelled;
                lock (_stateGate)
                {
                    RequireSettlementOwner(call, ScriptedPhase.Capturing);_callbackPending=false;cancelled=_cancelRequested;
                    if (cancelled) { if(reply is Captured){++LateCaptureReplies;LateCaptureReturned.TrySetResult();}Reset(); }
                    else if (reply is Captured captured && Matches(call, captured.Identity, captured.Target.HelperEpoch)) { _target = captured.Target; _phase = ScriptedPhase.Captured; }
                    else Reset();
                }
                if(cancelled&&!_returnLateReplies)throw new OperationCanceledException(ct);
                return reply;
            }
            catch { lock (_stateGate) ResetOwned(call); throw; }
        }

        public async Task<ContextReply> ReadContextOnceAsync(InsertionCall call, TargetToken target,
            InsertionPolicySnapshot snapshot, CancellationToken ct)
        {
            ContextCalls++;
            lock (_stateGate) { Continue(call, ScriptedPhase.Captured); if (_target != target) throw Invalid(); _phase = ScriptedPhase.ReadingContext;_callbackPending=true;_cancelRequested=false; }
            ArmCancellation(call, ct);
            try
            {
                var reply = await _context(call, target, snapshot, ct);bool cancelled;
                lock (_stateGate)
                {
                    RequireSettlementOwner(call, ScriptedPhase.ReadingContext);_callbackPending=false;cancelled=_cancelRequested;
                    if(cancelled)Reset();
                    else if (reply is ContextReady ready && Matches(call, ready.Identity, target.HelperEpoch) && ready.Evidence.HelperEpoch == target.HelperEpoch) { _evidence = ready.Evidence; _phase = ScriptedPhase.ContextReady; }
                    else Reset();
                }
                if(cancelled&&!_returnLateReplies)throw new OperationCanceledException(ct);
                return reply;
            }
            catch { lock (_stateGate) ResetOwned(call); throw; }
        }

        public async Task<PrepareReply> PrepareAsync(InsertionCall call, PreparationEvidenceToken target,
            UnicodeInsertionBatch batch, CancellationToken ct)
        {
            PrepareCalls++; PrepareEntered.TrySetResult();
            lock (_stateGate) { Continue(call, ScriptedPhase.ContextReady); if (_evidence != target) throw Invalid(); _evidence = null; _phase = ScriptedPhase.Preparing;_callbackPending=true;_cancelRequested=false; }
            ArmCancellation(call, ct);
            try
            {
                var reply = await _prepare(call, target, batch, ct);bool cancelled;
                lock (_stateGate)
                {
                    RequireSettlementOwner(call, ScriptedPhase.Preparing);_callbackPending=false;cancelled=_cancelRequested;
                    if(cancelled)Reset();
                    else if (reply is Ready ready && Matches(call, ready.Identity, target.HelperEpoch)) { _prepared = ready.Target; _batch = batch; _phase = ScriptedPhase.Prepared; }
                    else Reset();
                }
                if(cancelled&&!_returnLateReplies)throw new OperationCanceledException(ct);
                return reply;
            }
            catch { lock (_stateGate) ResetOwned(call); throw; }
        }

        public async Task<DispatchReply> DispatchOnceAsync(InsertionCall call, PreparedTargetToken target,
            UnicodeInsertionBatch batch, CancellationToken ct)
        {
            DispatchCalls++; LastDispatchCall = call; LastPreparedToken = target; DispatchEntered.TrySetResult();
            lock (_stateGate) { Continue(call, ScriptedPhase.Prepared); if (_prepared != target || !ReferenceEquals(_batch, batch)) throw Invalid(); _phase = ScriptedPhase.Dispatching;_callbackPending=true;_cancelRequested=false; }
            ArmCancellation(call, ct);
            try
            {
                var reply = await _dispatch(call, target, batch, ct);bool cancelled;
                lock (_stateGate) { RequireSettlementOwner(call,ScriptedPhase.Dispatching);_callbackPending=false;cancelled=_cancelRequested;if(cancelled){if(reply is SubmissionCount or TargetedMutationAttempted){++LateDispatchReplies;LateDispatchReturned.TrySetResult();}Reset();}else if (reply is SubmissionCount submitted && Matches(call, submitted.Identity, target.HelperEpoch) || reply is TargetedMutationAttempted targeted && Matches(call, targeted.Identity, target.HelperEpoch)) _phase = ScriptedPhase.Dispatched; else Reset(); }
                if(cancelled&&!_returnLateReplies)throw new OperationCanceledException(ct);
                return reply;
            }
            catch { lock (_stateGate) ResetOwned(call); throw; }
        }

        public async Task<ObservationReply> ObserveAsync(InsertionCall call, PreparedTargetToken target,
            CancellationToken ct)
        {
            ObserveCalls++;LastObserveCall=call;
            lock (_stateGate) { Continue(call, ScriptedPhase.Dispatched); if (_prepared != target) throw Invalid(); _phase = ScriptedPhase.Observing;_callbackPending=true;_cancelRequested=false; }
            ArmCancellation(call, ct);
            try { var reply = await _observe(call, target, ct);bool cancelled;lock (_stateGate){RequireSettlementOwner(call,ScriptedPhase.Observing);_callbackPending=false;cancelled=_cancelRequested;if(cancelled&&reply is ExactInsertedSpanObserved){++LateObservationReplies;LateObservationReturned.TrySetResult();}Reset();}if(cancelled&&!_returnLateReplies)throw new OperationCanceledException(ct);return reply; }
            catch { lock (_stateGate) ResetOwned(call); throw; }
        }

        private void Begin(InsertionCall call, ScriptedPhase phase)
        {
            _operation = call.OperationId; _generation = call.Generation; _requests.Clear(); AddRequest(call); _phase = phase;_callbackPending=true;_cancelRequested=false;
        }
        private void Continue(InsertionCall call, ScriptedPhase expected)
        {
            if (_phase != expected || call.OperationId != _operation || call.Generation != _generation) throw Invalid(); AddRequest(call);
        }
        private void AddRequest(InsertionCall call)
        {
            if (call.RequestId == Guid.Empty || _requests.Count >= 5 || !_requests.Add(call.RequestId)) throw Invalid();
        }
        private void Reset()
        {
            _phase = ScriptedPhase.Idle; _operation = Guid.Empty; _generation = 0; _requests.Clear(); _target = null; _evidence = null; _prepared = null; _batch = null;_callbackPending=false;_cancelRequested=false;
        }
        private void ArmCancellation(InsertionCall call,CancellationToken ct)=>ct.Register(() => {lock(_stateGate){if(call.OperationId!=_operation||call.Generation!=_generation||_phase==ScriptedPhase.Idle)return;_cancelRequested=true;CancellationObserved.TrySetResult();if(!_callbackPending)Reset();}});
        private void RequireSettlementOwner(InsertionCall call,ScriptedPhase phase){if(_phase!=phase||call.OperationId!=_operation||call.Generation!=_generation)throw Invalid();}
        private void ResetOwned(InsertionCall call){if(call.OperationId==_operation&&call.Generation==_generation)Reset();}
        internal void CancelOperation(Guid operation,long generation){lock(_stateGate){if(_phase==ScriptedPhase.Idle||operation!=_operation||generation!=_generation)throw Invalid();_cancelRequested=true;if(!_callbackPending)Reset();}}
        private static bool Matches(InsertionCall call, InsertionReplyIdentity identity, Guid epoch) =>
            identity.ProtocolVersion == call.ProtocolVersion && identity.OperationId == call.OperationId && identity.Generation == call.Generation && identity.RequestId == call.RequestId && identity.HelperEpoch == epoch;
        private static InvalidOperationException Invalid() => new("Scripted adapter lifecycle violation.");
        private enum ScriptedPhase { Idle, Capturing, Captured, ReadingContext, ContextReady, Preparing, Prepared, Dispatching, Dispatched, Observing }

        internal CaptureReply Captured(InsertionCall call) => new Captured(
            adapterIdentity(call, Epoch), new TargetToken(Epoch, Guid.NewGuid()));

        internal DispatchReply Submission(InsertionCall call, PreparedTargetToken target, int count) =>
            new SubmissionCount(adapterIdentity(call, target.HelperEpoch), count);

    }
}
