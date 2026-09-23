namespace WhisperDesk.Core;

public sealed class InsertionTicket
{
    internal InsertionTicket(Guid coordinatorId, InsertionCoordinator.Operation operation)
    { CoordinatorId = coordinatorId; Operation = operation; }
    internal Guid CoordinatorId { get; }
    internal InsertionCoordinator.Operation Operation { get; }
    public Guid OperationId => Operation.OperationId;
    public long Generation => Operation.Generation;
    public override string ToString() => $"InsertionTicket(OperationId={OperationId}, Generation={Generation})";
}

public sealed class InsertionCoordinator
{
    private static readonly TimeSpan CaptureBudget = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan TicketLifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan PreflightBudget = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan GrammarBudget = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan PostGrammarReserve = TimeSpan.FromMilliseconds(1100);
    private static readonly TimeSpan ForeignCallBudget = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DispatchBudget = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ObservationBudget = TimeSpan.FromSeconds(2);
    private readonly object _gate = new();
    private readonly Guid _coordinatorId = Guid.NewGuid();
    private readonly IInsertionAdapter _adapter;
    private readonly TimeProvider _timeProvider;
    private readonly ILocalGrammarPolisher? _grammarPolisher;
    private readonly long _timestampFrequency;
    private long _nextGeneration;
    private Operation? _current;
    private ActiveAdapterCall? _activeAdapterCall;
    private bool _closed;

    public InsertionCoordinator(IInsertionAdapter adapter, TimeProvider timeProvider)
        : this(adapter, timeProvider, null)
    { }

    public InsertionCoordinator(IInsertionAdapter adapter, TimeProvider timeProvider,
        ILocalGrammarPolisher? grammarPolisher)
    {
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _grammarPolisher = grammarPolisher;
        _timestampFrequency = timeProvider.TimestampFrequency;
        if (_timestampFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(timeProvider));
    }

    public InsertionTicket BeginCapture() =>
        BeginCapture(InsertionPolicySnapshot.CreateForOperation(CleanupSettings.Default));

    public InsertionTicket BeginCapture(InsertionPolicySnapshot snapshot)
        => BeginCaptureCore(snapshot, null);

    public InsertionTicket BeginCapture(InsertionPolicySnapshot snapshot, GrammarSnapshot grammar)
    {
        ArgumentNullException.ThrowIfNull(grammar);
        return BeginCaptureCore(snapshot, grammar);
    }

    private InsertionTicket BeginCaptureCore(InsertionPolicySnapshot snapshot, GrammarSnapshot? grammar)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (grammar is not null && grammar.SnapshotId != snapshot.SnapshotId)
            throw new GrammarValidationException("Policy and grammar snapshots must share the caller identity.");
        var operationSnapshotId = Guid.NewGuid();
        var pinnedSnapshot = new InsertionPolicySnapshot(
            operationSnapshotId, snapshot.RulesRevision, snapshot.Enabled, snapshot.Entries,
            snapshot.SmartSpacingEnabled);
        var pinnedGrammar = grammar?.CopyForOperation(operationSnapshotId);
        var beganAt = ReadTimestamp();
        Operation operation;
        var unavailable = false;
        PostLockActions unavailableActions = default;
        lock (_gate)
        {
            if (_closed) throw new ObjectDisposedException(nameof(InsertionCoordinator));
            if (_current is { IsTerminal: false }) throw new InvalidOperationException("Only one live insertion ticket is allowed.");
            operation = new Operation(Guid.NewGuid(), checked(++_nextGeneration), beganAt,
                AddDuration(beganAt, TicketLifetime), pinnedSnapshot, pinnedGrammar);
            operation.Ticket = new InsertionTicket(_coordinatorId, operation);
            _current = operation;
            if (_activeAdapterCall is not null)
            {
                unavailable = true;
                operation.CaptureCompletion.TrySetResult(new TargetCaptureRefused(InsertionResultReason.AdapterUnavailable));
                unavailableActions = TerminateLocked(operation, InsertionResultReason.AdapterUnavailable);
            }
        }
        if (unavailable)
        {
            RunPostLock(unavailableActions);
            return operation.Ticket!;
        }
        if (!InstallLeaseTimer(operation)) return operation.Ticket!;
        operation.CaptureWork = CaptureAsync(operation);
        return operation.Ticket!;
    }

    public Task<TargetCaptureStatus> CaptureCompletion(InsertionTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        return Owns(ticket) ? ticket.Operation.CaptureCompletion.Task :
            Task.FromResult<TargetCaptureStatus>(new TargetCaptureRefused(InsertionResultReason.InvalidReply));
    }

    public bool BindRecording(InsertionTicket ticket, Guid recordingId)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (recordingId == Guid.Empty) return false;
        lock (_gate)
        {
            if (!Owns(ticket)) return false;
            var operation = ticket.Operation;
            if (operation.RecordingId is null)
            { operation.RecordingId = recordingId; operation.Revision++; return true; }
            return operation.RecordingId == recordingId;
        }
    }

    /// <summary>Binds non-recording text, such as an explicit palette selection, to one operation.</summary>
    public bool BindSource(InsertionTicket ticket, Guid sourceId) => BindRecording(ticket, sourceId);

    public Task<InsertionOfferResult> OfferSourceTextAsync(InsertionTicket ticket, Guid sourceId,
        string originalText, CancellationToken cancellationToken = default)
        => OfferFinalAsync(ticket, sourceId, originalText, cancellationToken);

    public Task<InsertionOfferResult> OfferFinalAsync(InsertionTicket ticket, Guid recordingId,
        string finalText, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(finalText);
        var admittedAt = ReadTimestamp();
        Operation? start = null;
        PostLockActions actions = default;
        lock (_gate)
        {
            if (!Owns(ticket)) return Rejected(OfferRejectionReason.UnknownTicket);
            var operation = ticket.Operation;
            if (operation.RecordingId is null) return Rejected(OfferRejectionReason.RecordingNotBound);
            if (operation.RecordingId != recordingId) return Rejected(OfferRejectionReason.RecordingMismatch);
            if (operation.FinalText is not null)
                return string.Equals(operation.FinalText, finalText, StringComparison.Ordinal) ?
                    operation.OfferCompletion.Task : Rejected(OfferRejectionReason.ConflictingFinal);
            operation.FinalText = finalText;
            operation.FinalAdmittedTimestamp = admittedAt;
            operation.Revision++;
            if (operation.IsTerminal) CompleteStoredTerminalResultLocked(operation);
            else if (IsAtOrPast(admittedAt, operation.LeaseDeadlineTimestamp))
                actions = TerminateLocked(operation, InsertionResultReason.TicketExpired);
            else
            {
                if (operation.Target is not null) TransitionLocked(operation, InsertionState.ReadingContext);
                operation.PipelineStarted = true;
                start = operation;
            }
        }
        RunPostLock(actions);
        if (cancellationToken.CanBeCanceled)
        {
            var registration = cancellationToken.Register(static state =>
            {
                var pair = ((InsertionCoordinator Coordinator, InsertionTicket Ticket))state!;
                pair.Coordinator.Cancel(pair.Ticket);
            }, (this, ticket));
            bool remove;
            lock (_gate) { ticket.Operation.CallerRegistration = registration; remove = ticket.Operation.IsTerminal; }
            if (remove) registration.Unregister();
        }
        if (start is not null) start.PipelineWork = CompleteOfferAsync(start);
        return ticket.Operation.OfferCompletion.Task;
    }

    public InsertionSnapshot? GetSnapshot(InsertionTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        lock (_gate)
        {
            if (!Owns(ticket)) return null;
            var operation = ticket.Operation;
            return new InsertionSnapshot(operation.OperationId, operation.Generation, operation.Revision,
                operation.State, operation.Attempted, operation.FinalText, operation.Result,
                operation.GrammarOutcome, operation.GrammarReason);
        }
    }

    public void Cancel(InsertionTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        PostLockActions actions;
        lock (_gate)
        {
            if (!Owns(ticket) || ticket.Operation.IsTerminal) return;
            actions = TerminateLocked(ticket.Operation, InsertionResultReason.Cancelled);
        }
        RunPostLock(actions);
    }

    public void Close()
    {
        PostLockActions actions = default;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            if (_current is { IsTerminal: false } operation) actions = TerminateLocked(operation, InsertionResultReason.Closed);
        }
        RunPostLock(actions);
    }

    private bool InstallLeaseTimer(Operation operation)
    {
        var now = ReadTimestamp();
        if (IsAtOrPast(now, operation.LeaseDeadlineTimestamp))
        {
            OnLeaseExpired(operation);
            return false;
        }
        ITimer timer;
        try
        {
            timer = _timeProvider.CreateTimer(static state =>
            {
                var lease = (LeaseTimerState)state!;
                lease.Coordinator.OnLeaseExpired(lease.Operation);
            }, new LeaseTimerState(this, operation),
                TimestampDeltaToTimeSpan(now, operation.LeaseDeadlineTimestamp),
                Timeout.InfiniteTimeSpan);
        }
        catch
        {
            PostLockActions failure;
            lock (_gate)
            {
                operation.CaptureCompletion.TrySetResult(new TargetCaptureRefused(InsertionResultReason.AdapterFailure));
                failure = TerminateLocked(operation, InsertionResultReason.AdapterFailure);
            }
            RunPostLock(failure);
            return false;
        }
        bool keep;
        lock (_gate) { keep = !operation.IsTerminal; if (keep) operation.LeaseTimer = timer; }
        if (!keep) timer.Dispose();
        return keep;
    }

    private void OnLeaseExpired(Operation operation)
    {
        PostLockActions actions;
        lock (_gate)
        {
            if (operation.IsTerminal) return;
            actions = TerminateLocked(operation, InsertionResultReason.TicketExpired);
        }
        RunPostLock(actions);
    }

    private bool Owns(InsertionTicket ticket) => ticket.CoordinatorId == _coordinatorId && ReferenceEquals(ticket.Operation.Ticket, ticket);

    private async Task CaptureAsync(Operation operation)
    {
        var deadline = Min(operation.LeaseDeadlineTimestamp, AddDuration(operation.BeganTimestamp, CaptureBudget));
        var result = await ExecuteAdapterCallAsync(operation, deadline,
            (call, token) => _adapter.CaptureOriginalAsync(call, token)).ConfigureAwait(false);
        PostLockActions actions = default;
        lock (_gate)
        {
            if (operation.IsTerminal) return;
            switch (result.Kind)
            {
                case AdapterCallKind.Completed when result.Value is Captured captured && ReplyMatches(result.Call!, captured.Identity, captured.Target.HelperEpoch):
                    operation.Target = captured.Target;
                    operation.CaptureCompletion.TrySetResult(new TargetCaptured(captured.Target));
                    TransitionLocked(operation, operation.FinalText is null ? InsertionState.AwaitingFinal : InsertionState.ReadingContext);
                    break;
                case AdapterCallKind.Completed when result.Value is CaptureRefused refused && ReplyMatches(result.Call!, refused.Identity):
                    operation.CaptureCompletion.TrySetResult(new TargetCaptureRefused(InsertionResultReason.CaptureRefused, refused.Reason));
                    actions = TerminateLocked(operation, InsertionResultReason.CaptureRefused, refused.Reason);
                    break;
                case AdapterCallKind.TimedOut:
                    operation.CaptureCompletion.TrySetResult(new TargetCaptureRefused(InsertionResultReason.CaptureTimedOut));
                    actions = TerminateLocked(operation, InsertionResultReason.CaptureTimedOut);
                    break;
                case AdapterCallKind.Revoked: break;
                case AdapterCallKind.Unavailable:
                    operation.CaptureCompletion.TrySetResult(new TargetCaptureRefused(InsertionResultReason.AdapterUnavailable));
                    actions = TerminateLocked(operation, InsertionResultReason.AdapterUnavailable);
                    break;
                case AdapterCallKind.Faulted:
                    operation.CaptureCompletion.TrySetResult(new TargetCaptureRefused(InsertionResultReason.AdapterFailure));
                    actions = TerminateLocked(operation, InsertionResultReason.AdapterFailure);
                    break;
                default:
                    operation.CaptureCompletion.TrySetResult(new TargetCaptureRefused(InsertionResultReason.InvalidReply));
                    actions = TerminateLocked(operation, InsertionResultReason.InvalidReply);
                    break;
            }
        }
        RunPostLock(actions);
    }

    private async Task CompleteOfferAsync(Operation operation)
    {
        await operation.CaptureCompletion.Task.ConfigureAwait(false);
        var preflightCheck = ReadTimestamp();
        string finalText;
        long preflightDeadline;
        var preflightExpired = false;
        PostLockActions actions = default;
        lock (_gate)
        {
            if (operation.Result is not null) return;
            if (operation.IsTerminal) { CompleteStoredTerminalResultLocked(operation); return; }
            finalText = operation.FinalText!;
            preflightDeadline = Min(operation.LeaseDeadlineTimestamp, AddDuration(operation.FinalAdmittedTimestamp!.Value, PreflightBudget));
            if (IsAtOrPast(preflightCheck, preflightDeadline))
            {
                preflightExpired = true;
                actions = TerminateLocked(operation, InsertionResultReason.PreflightTimedOut);
            }
            else TransitionLocked(operation, InsertionState.ReadingContext);
        }
        if (preflightExpired) { RunPostLock(actions); return; }

        var contextStarted = ReadTimestamp();
        var contextDeadline = Min(preflightDeadline, AddDuration(contextStarted, ForeignCallBudget));
        var context = await ExecuteAdapterCallAsync(operation, contextDeadline,
            (call, token) => _adapter.ReadContextOnceAsync(
                call, operation.Target!, operation.PolicySnapshot!, token)).ConfigureAwait(false);
        ContextReady? contextReady = null;
        InsertionResultReason? failure = null;
        InsertionRefusalReason? refusal = null;
        lock (_gate)
        {
            if (operation.IsTerminal) return;
            switch (context.Kind)
            {
                case AdapterCallKind.TimedOut: failure = InsertionResultReason.PreflightTimedOut; break;
                case AdapterCallKind.Faulted: failure = InsertionResultReason.AdapterFailure; break;
                case AdapterCallKind.Completed when context.Value is ContextRefused refused &&
                    ReplyMatches(context.Call!, refused.Identity, operation.Target!.HelperEpoch):
                    failure = InsertionResultReason.ContextRefused; refusal = refused.Reason; break;
                case AdapterCallKind.Completed when context.Value is ContextReady ready &&
                    ReplyMatches(context.Call!, ready.Identity, operation.Target!.HelperEpoch) &&
                    ready.Evidence.HelperEpoch == operation.Target.HelperEpoch:
                    try { operation.PolicySnapshot!.ValidateSelection(ready.Policy); contextReady = ready; }
                    catch (ArgumentException) { failure = InsertionResultReason.InvalidReply; }
                    break;
                default: failure = InsertionResultReason.InvalidReply; break;
            }
        }
        if (failure is not null) { Terminate(operation, failure.Value, refusal); return; }

        string? grammarCandidate = finalText;
        var preparationCheck = ReadTimestamp();
        var preparationStopped = false;
        lock (_gate)
        {
            if (operation.IsTerminal) preparationStopped = true;
            else if (UnicodeInsertionBatch.TryCreate(finalText) is not UnicodeBatchCreated)
            {
                actions = TerminateLocked(operation, InsertionResultReason.InvalidText);
                preparationStopped = true;
            }
            else if (IsAtOrPast(preparationCheck, preflightDeadline))
            {
                actions = TerminateLocked(operation, InsertionResultReason.PreflightTimedOut);
                preparationStopped = true;
            }
        }
        if (preparationStopped) { RunPostLock(actions); return; }

        if (_grammarPolisher is not null && operation.GrammarSnapshot is not null)
        {
            var grammarStarted = ReadTimestamp();
            var grammarDeadline = Min(AddDuration(grammarStarted, GrammarBudget),
                SubtractDuration(preflightDeadline, PostGrammarReserve));
            if (IsAtOrPast(grammarStarted, grammarDeadline))
            {
                lock (_gate) { operation.GrammarOutcome = GrammarOutcome.FailedOpen; operation.GrammarReason = GrammarReason.BudgetExpired; operation.Revision++; }
            }
            else
            {
                var request = new GrammarRequest(operation.OperationId, operation.Generation,
                    operation.RecordingId!.Value, operation.GrammarSnapshot.SnapshotId, finalText,
                    operation.GrammarSnapshot, contextReady!.Policy, grammarDeadline);
                GrammarResult? grammarResult = null;
                var timedOut = false;
                var revoked = false;
                using var grammarCancellation = new CancellationTokenSource();
                using var wake = new DeadlineWake(_timeProvider,
                    TimestampDeltaToTimeSpan(grammarStarted, grammarDeadline));
                Task<GrammarResult> grammarTask;
                try { grammarTask = _grammarPolisher.PolishAsync(request, grammarCancellation.Token); }
                catch { grammarTask = Task.FromException<GrammarResult>(new InvalidOperationException("Grammar polisher failed.")); }
                var winner = await Task.WhenAny(grammarTask, wake.Task, operation.Revoked.Task).ConfigureAwait(false);
                if (winner == operation.Revoked.Task) { revoked = true; _ = grammarCancellation.CancelAsync(); }
                else if (winner == wake.Task) { timedOut = true; _ = grammarCancellation.CancelAsync(); }
                else
                {
                    try { grammarResult = await grammarTask.ConfigureAwait(false); }
                    catch { }
                }
                if (revoked) return;
                var grammarReceived = ReadTimestamp();
                lock (_gate)
                {
                    if (operation.IsTerminal || !ReferenceEquals(_current, operation)) return;
                    if (timedOut || IsAtOrPast(grammarReceived, grammarDeadline))
                    {
                        operation.GrammarOutcome = GrammarOutcome.FailedOpen;
                        operation.GrammarReason = GrammarReason.BudgetExpired;
                        operation.Revision++;
                    }
                    else if (grammarResult is null)
                    {
                        operation.GrammarOutcome = GrammarOutcome.FailedOpen;
                        operation.GrammarReason = GrammarReason.EngineError;
                        operation.Revision++;
                    }
                    else
                    {
                        try
                        {
                            request.ValidateResult(grammarResult);
                            if (IsAtOrPast(grammarResult.CompletedTimestamp, grammarDeadline))
                            {
                                operation.GrammarOutcome = GrammarOutcome.FailedOpen;
                                operation.GrammarReason = GrammarReason.BudgetExpired;
                            }
                            else
                            {
                                operation.GrammarOutcome = grammarResult.Outcome;
                                operation.GrammarReason = grammarResult.Reason;
                                if (grammarResult.Outcome == GrammarOutcome.Applied)
                                    grammarCandidate = grammarResult.CandidateText!;
                            }
                            operation.Revision++;
                        }
                        catch (GrammarValidationException)
                        {
                            actions = TerminateLocked(operation, InsertionResultReason.InvalidReply);
                            grammarCandidate = null;
                        }
                    }
                }
                if (grammarCandidate is null) { RunPostLock(actions); return; }
            }
        }

        string? derivedText = null;
        lock (_gate)
        {
            if (operation.IsTerminal) return;
            derivedText = AppCleanupPolicy.PrepareFromFacts(grammarCandidate!, contextReady!.Policy, contextReady.Facts,
                operation.PolicySnapshot!.SmartSpacingEnabled);
        }
        var preparationFinished = ReadTimestamp();
        var preparationFailed = false;
        lock (_gate)
        {
            if (operation.IsTerminal) return;
            if (IsAtOrPast(preparationFinished, preflightDeadline))
            {
                actions = TerminateLocked(operation, InsertionResultReason.PreflightTimedOut);
                preparationFailed = true;
            }
        }
        if (preparationFailed) { RunPostLock(actions); return; }
        var built = UnicodeInsertionBatch.TryCreate(derivedText);
        if (built is not UnicodeBatchCreated created) { Terminate(operation, InsertionResultReason.InvalidText); return; }

        var batchFinished = ReadTimestamp();
        var batchExpired = false;
        lock (_gate)
        {
            if (operation.IsTerminal) return;
            if (IsAtOrPast(batchFinished, preflightDeadline))
            {
                actions = TerminateLocked(operation, InsertionResultReason.PreflightTimedOut);
                batchExpired = true;
            }
            else
            {
                operation.ContextEvidence = contextReady!.Evidence;
                operation.ContextFacts = contextReady.Facts;
                operation.PolicySelection = contextReady.Policy;
                operation.DerivedInsertionText = derivedText;
                operation.DerivedBatch = created.Batch;
                TransitionLocked(operation, InsertionState.Preparing);
            }
        }
        if (batchExpired) { RunPostLock(actions); return; }

        var prepareStarted = ReadTimestamp();
        var prepareDeadline = Min(preflightDeadline, AddDuration(prepareStarted, ForeignCallBudget));
        var prepare = await ExecuteAdapterCallAsync(operation, prepareDeadline,
            (call, token) => _adapter.PrepareAsync(call, operation.ContextEvidence!, operation.DerivedBatch!, token)).ConfigureAwait(false);
        PreparedTargetToken? prepared = null;
        lock (_gate)
        {
            if (operation.IsTerminal) return;
            switch (prepare.Kind)
            {
                case AdapterCallKind.TimedOut: failure = InsertionResultReason.PreflightTimedOut; break;
                case AdapterCallKind.Faulted: failure = InsertionResultReason.AdapterFailure; break;
                case AdapterCallKind.Completed when prepare.Value is PrepareRefused refused && ReplyMatches(prepare.Call!, refused.Identity, operation.ContextEvidence!.HelperEpoch):
                    failure = InsertionResultReason.PrepareRefused; refusal = refused.Reason; break;
                case AdapterCallKind.Completed when prepare.Value is Ready ready && ReplyMatches(prepare.Call!, ready.Identity, operation.ContextEvidence!.HelperEpoch) && ready.Target.HelperEpoch == operation.ContextEvidence.HelperEpoch:
                    prepared = ready.Target; break;
                default: failure = InsertionResultReason.InvalidReply; break;
            }
        }
        if (failure is not null) { Terminate(operation, failure.Value, refusal); return; }

        var attemptedCheck = ReadTimestamp();
        lock (_gate)
        {
            if (operation.IsTerminal) return;
            if (!ReferenceEquals(_current, operation) || IsAtOrPast(attemptedCheck, preflightDeadline)) failure = InsertionResultReason.PreflightTimedOut;
            else
            {
                operation.PreparedTarget = prepared;
                operation.Attempted = true;
                TransitionLocked(operation, InsertionState.Attempted);
            }
        }
        if (failure is not null) { Terminate(operation, failure.Value); return; }

        var dispatchStarted = ReadTimestamp();
        var dispatchDeadline = Min(operation.LeaseDeadlineTimestamp, AddDuration(dispatchStarted, DispatchBudget));
        var dispatch = await ExecuteAdapterCallAsync(operation, dispatchDeadline,
            (call, token) => _adapter.DispatchOnceAsync(call, prepared!, operation.DerivedBatch!, token)).ConfigureAwait(false);
        bool observe = false;
        InsertionResultReason? dispatchFailure = null;
        InsertionRefusalReason? dispatchRefusal = null;
        InsertionOutcome? dispatchOutcome = null;
        lock (_gate)
        {
            if (operation.IsTerminal) return;
            switch (dispatch.Kind)
            {
                case AdapterCallKind.TimedOut: dispatchFailure = InsertionResultReason.DispatchTimedOut; break;
                case AdapterCallKind.Faulted or AdapterCallKind.Revoked or AdapterCallKind.Unavailable: dispatchFailure = InsertionResultReason.AdapterFailure; break;
                case AdapterCallKind.Completed when dispatch.Value is NoInputSubmitted noInput && ReplyMatches(dispatch.Call!, noInput.Identity, prepared!.HelperEpoch):
                    dispatchFailure = InsertionResultReason.NoInputSubmitted; dispatchRefusal = noInput.Reason; dispatchOutcome = InsertionOutcome.RefusedBeforeDelivery; break;
                case AdapterCallKind.Completed when dispatch.Value is TargetedMutationAttempted targeted && ReplyMatches(dispatch.Call!, targeted.Identity, prepared!.HelperEpoch):
                    // A target-addressed call has no keyboard-event count and is not proof of delivery.
                    TransitionLocked(operation, InsertionState.Observing);
                    observe = true;
                    break;
                case AdapterCallKind.Completed when dispatch.Value is SubmissionCount submission && ReplyMatches(dispatch.Call!, submission.Identity, prepared!.HelperEpoch):
                    operation.AcceptedEventCount = submission.AcceptedEvents;
                    if (submission.AcceptedEvents == operation.DerivedBatch!.Events.Count) { TransitionLocked(operation, InsertionState.Observing); observe = true; }
                    else dispatchFailure = InsertionResultReason.SubmissionCountMismatch;
                    break;
                default: dispatchFailure = InsertionResultReason.InvalidReply; break;
            }
        }
        if (dispatchFailure is not null) { Terminate(operation, dispatchFailure.Value, dispatchRefusal, dispatchOutcome); return; }
        if (!observe) return;

        var observationStarted = ReadTimestamp();
        var stageDeadline = Min(operation.LeaseDeadlineTimestamp, AddDuration(observationStarted, ObservationBudget));
        var observationDeadline = Min(stageDeadline, AddDuration(observationStarted, ForeignCallBudget));
        var observation = await ExecuteAdapterCallAsync(operation, observationDeadline,
            (call, token) => _adapter.ObserveAsync(call, prepared!, token)).ConfigureAwait(false);
        InsertionResultReason observationReason;
        InsertionRefusalReason? observationRefusal = null;
        InsertionOutcome? observationOutcome = null;
        lock (_gate)
        {
            if (operation.IsTerminal) return;
            if (observation.Kind == AdapterCallKind.TimedOut) observationReason = InsertionResultReason.ObservationTimedOut;
            else if (observation.Value is ExactInsertedSpanObserved exact && ReplyMatches(observation.Call!, exact.Identity, prepared!.HelperEpoch))
            { observationReason = InsertionResultReason.Confirmed; observationOutcome = InsertionOutcome.ConfirmedByAdapterObservation; }
            else if (observation.Value is ObservationUnconfirmed unconfirmed && ReplyMatches(observation.Call!, unconfirmed.Identity, prepared!.HelperEpoch))
            { observationReason = InsertionResultReason.ObservationUnconfirmed; observationRefusal = unconfirmed.Reason; }
            else observationReason = observation.Kind == AdapterCallKind.Faulted ? InsertionResultReason.AdapterFailure : InsertionResultReason.InvalidReply;
        }
        Terminate(operation, observationReason, observationRefusal, observationOutcome);
    }

    private async Task<AdapterCallResult<T>> ExecuteAdapterCallAsync<T>(Operation operation, long stageDeadline,
        Func<InsertionCall, CancellationToken, Task<T>> invoke)
    {
        var admittedAt = ReadTimestamp();
        var callDeadline = Min(operation.LeaseDeadlineTimestamp, stageDeadline);
        ActiveAdapterCall active;
        InsertionCall call;
        lock (_gate)
        {
            if (operation.IsTerminal) return AdapterCallResult<T>.Revoked();
            if (_activeAdapterCall is not null) return AdapterCallResult<T>.Unavailable();
            if (IsAtOrPast(admittedAt, callDeadline)) return AdapterCallResult<T>.Timeout();
            call = new InsertionCall(operation.OperationId, operation.Generation, Guid.NewGuid(), RemainingMilliseconds(admittedAt, callDeadline));
            active = new ActiveAdapterCall(operation, new CancellationTokenSource());
            _activeAdapterCall = active;
        }
        bool revokedBeforeInvoke;
        lock (_gate)
        {
            revokedBeforeInvoke = operation.IsTerminal;
            if (revokedBeforeInvoke) active.Lifetime.PublishAdapterSettlement();
        }
        if (revokedBeforeInvoke)
        {
            ResolveRunnerDecision(active, cancellationRequired: true);
            return AdapterCallResult<T>.Revoked(call);
        }

        Task<T> adapterTask;
        try { adapterTask = invoke(call, active.Source.Token) ?? Task.FromException<T>(new InvalidOperationException("Adapter returned a null Task.")); }
        catch (Exception error) { adapterTask = Task.FromException<T>(error); }
        var observed = ObserveAdapterTaskAsync(active, adapterTask);
        DeadlineWake? wake = null;
        var cancellationRequired = false;
        try
        {
            var wakeAt = ReadTimestamp();
            if (IsAtOrPast(wakeAt, callDeadline))
            { cancellationRequired = true; return AdapterCallResult<T>.Timeout(call); }
            wake = new DeadlineWake(_timeProvider, TimestampDeltaToTimeSpan(wakeAt, callDeadline));
            var winner = await Task.WhenAny(observed, wake.Task, operation.Revoked.Task).ConfigureAwait(false);
            if (winner == operation.Revoked.Task)
            { cancellationRequired = true; return AdapterCallResult<T>.Revoked(call); }
            if (observed.IsCompleted)
            {
                var outcome = await observed.ConfigureAwait(false);
                if (outcome.Kind == AdapterTaskOutcomeKind.Faulted) return AdapterCallResult<T>.Faulted(call);
                if (IsAtOrPast(outcome.CompletedTimestamp, callDeadline)) return AdapterCallResult<T>.Timeout(call);
                lock (_gate) return operation.IsTerminal ? AdapterCallResult<T>.Revoked(call) : AdapterCallResult<T>.Completed(call, outcome.Value!);
            }
            cancellationRequired = true;
            return AdapterCallResult<T>.Timeout(call);
        }
        catch
        {
            cancellationRequired = true;
            return AdapterCallResult<T>.Faulted(call);
        }
        finally
        {
            try { wake?.Dispose(); }
            finally { ResolveRunnerDecision(active, cancellationRequired); }
        }
    }

    private async Task<AdapterTaskOutcome<T>> ObserveAdapterTaskAsync<T>(ActiveAdapterCall active, Task<T> task)
    {
        try { var value = await task.ConfigureAwait(false); return AdapterTaskOutcome<T>.Completed(value, ReadTimestamp()); }
        catch { return AdapterTaskOutcome<T>.Faulted(); }
        finally
        {
            CancellationTokenSource? source;
            lock (_gate)
            {
                active.Lifetime.PublishAdapterSettlement();
                source = ReleaseIfSettledLocked(active);
            }
            source?.Dispose();
        }
    }

    private static ActiveAdapterCall ReserveCancellationLocked(ActiveAdapterCall active)
    {
        active.Lifetime.RequireCancellation();
        active.CancellationCompletion ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return active;
    }

    private void ResolveRunnerDecision(ActiveAdapterCall active, bool cancellationRequired)
    {
        ActiveAdapterCall? cancellation = null;
        CancellationTokenSource? source;
        lock (_gate)
        {
            if (cancellationRequired)
            {
                active.CancellationCompletion ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                cancellation = active;
            }
            active.Lifetime.ResolveRunnerDecision(cancellationRequired);
            source = ReleaseIfSettledLocked(active);
        }
        if (cancellation is not null) StartCancellation(cancellation);
        source?.Dispose();
    }

    private void StartCancellation(ActiveAdapterCall active)
    {
        if (Interlocked.CompareExchange(ref active.CancellationStarted, 1, 0) != 0) return;
        Task notification;
        try { notification = active.Source.CancelAsync(); }
        catch (Exception error) { notification = Task.FromException(error); }
        lock (_gate) active.CancellationTask = notification;
        active.CancellationWork = ObserveCancellationAsync(active, notification);
    }

    private async Task ObserveCancellationAsync(ActiveAdapterCall active, Task notification)
    {
        try { await notification.ConfigureAwait(false); } catch { }
        CancellationTokenSource? source;
        lock (_gate)
        {
            active.CancellationCompletion!.TrySetResult();
            active.Lifetime.PublishCancellationSettlement();
            source = ReleaseIfSettledLocked(active);
        }
        source?.Dispose();
    }

    private CancellationTokenSource? ReleaseIfSettledLocked(ActiveAdapterCall active)
    {
        if (!active.Released && active.Lifetime.IsReleased)
        {
            active.Released = true;
            if (ReferenceEquals(_activeAdapterCall, active)) _activeAdapterCall = null;
            return active.Source;
        }
        return null;
    }

    private void Terminate(Operation operation, InsertionResultReason reason,
        InsertionRefusalReason? adapterReason = null, InsertionOutcome? outcome = null)
    { PostLockActions actions; lock (_gate) actions = TerminateLocked(operation, reason, adapterReason, outcome); RunPostLock(actions); }

    private PostLockActions TerminateLocked(Operation operation, InsertionResultReason reason,
        InsertionRefusalReason? adapterReason = null, InsertionOutcome? outcome = null)
    {
        if (operation.IsTerminal) return default;
        operation.StoredTerminalReason = reason; operation.StoredAdapterReason = adapterReason; operation.StoredOutcome = outcome;
        operation.State = InsertionState.Terminal; operation.Revision++; operation.Revoked.TrySetResult();
        if (!operation.CaptureCompletion.Task.IsCompleted)
            operation.CaptureCompletion.TrySetResult(new TargetCaptureRefused(reason, adapterReason));
        CompleteStoredTerminalResultLocked(operation);
        operation.PolicySnapshot = null;
        operation.ContextEvidence = null;
        operation.ContextFacts = null;
        operation.PolicySelection = null;
        operation.GrammarSnapshot = null;
        operation.DerivedInsertionText = null;
        operation.DerivedBatch = null;
        var timer = operation.LeaseTimer; operation.LeaseTimer = null;
        var cancellation = _activeAdapterCall is { Operation: var owner } active && ReferenceEquals(owner, operation) ? ReserveCancellationLocked(active) : null;
        var registration = operation.CallerRegistration; operation.CallerRegistration = default;
        return new PostLockActions(timer, cancellation, registration);
    }

    private void CompleteStoredTerminalResultLocked(Operation operation)
    {
        if (operation.Result is not null || operation.FinalText is null || operation.StoredTerminalReason is null) return;
        var outcome = operation.StoredOutcome ?? (operation.Attempted ? InsertionOutcome.SubmittedUnconfirmed : InsertionOutcome.RefusedBeforeDelivery);
        operation.Result = new InsertionResult(operation.OperationId, operation.Generation, operation.FinalText, outcome,
            operation.StoredTerminalReason.Value, operation.Attempted, operation.AcceptedEventCount, operation.StoredAdapterReason,
            operation.GrammarOutcome, operation.GrammarReason);
        operation.OfferResult = new InsertionOfferAdmitted(operation.Result);
        operation.OfferCompletion.TrySetResult(operation.OfferResult);
    }

    private void RunPostLock(PostLockActions actions)
    {
        if (actions.Cancellation is not null) StartCancellation(actions.Cancellation);
        actions.LeaseTimer?.Dispose();
        actions.CallerRegistration.Unregister();
    }

    private static void TransitionLocked(Operation operation, InsertionState state)
    { if (operation.State != state) { operation.State = state; operation.Revision++; } }
    private long ReadTimestamp() => _timeProvider.GetTimestamp();
    private long AddDuration(long timestamp, TimeSpan duration)
    {
        var rounded = decimal.Ceiling((decimal)duration.Ticks * _timestampFrequency / TimeSpan.TicksPerSecond);
        if (rounded >= long.MaxValue) return long.MaxValue;
        var ticks = (long)rounded;
        return timestamp > long.MaxValue - ticks ? long.MaxValue : timestamp + ticks;
    }
    private long SubtractDuration(long timestamp, TimeSpan duration)
    {
        var rounded = decimal.Ceiling((decimal)duration.Ticks * _timestampFrequency / TimeSpan.TicksPerSecond);
        if (rounded >= long.MaxValue) return long.MinValue;
        var ticks = (long)rounded;
        return timestamp < long.MinValue + ticks ? long.MinValue : timestamp - ticks;
    }
    private int RemainingMilliseconds(long now, long deadline)
    {
        var value = decimal.Ceiling(((decimal)deadline - now) * 1000 / _timestampFrequency);
        return Math.Max(1, value >= int.MaxValue ? int.MaxValue : (int)value);
    }
    private TimeSpan TimestampDeltaToTimeSpan(long now, long deadline)
    {
        var ticks = decimal.Ceiling(((decimal)deadline - now) * TimeSpan.TicksPerSecond / _timestampFrequency);
        return ticks >= TimeSpan.MaxValue.Ticks ? TimeSpan.MaxValue : TimeSpan.FromTicks(Math.Max(1, (long)ticks));
    }
    private static bool IsAtOrPast(long timestamp, long deadline) => timestamp >= deadline;
    private static bool ReplyMatches(InsertionCall call, InsertionReplyIdentity identity, Guid? epoch = null) =>
        identity.ProtocolVersion == call.ProtocolVersion && identity.OperationId == call.OperationId &&
        identity.Generation == call.Generation && identity.RequestId == call.RequestId &&
        (epoch is null || identity.HelperEpoch == epoch.Value);
    private static Task<InsertionOfferResult> Rejected(OfferRejectionReason reason) => Task.FromResult<InsertionOfferResult>(new InsertionOfferRejected(reason));
    private static long Min(long first, long second) => first <= second ? first : second;

    internal sealed class Operation
    {
        internal Operation(Guid id, long generation, long began, long deadline,
            InsertionPolicySnapshot policySnapshot, GrammarSnapshot? grammarSnapshot)
        { OperationId = id; Generation = generation; BeganTimestamp = began; LeaseDeadlineTimestamp = deadline; PolicySnapshot = policySnapshot; GrammarSnapshot = grammarSnapshot; }
        internal Guid OperationId { get; }
        internal long Generation { get; }
        internal long BeganTimestamp { get; }
        internal long LeaseDeadlineTimestamp { get; }
        internal long Revision { get; set; } = 1;
        internal InsertionState State { get; set; } = InsertionState.Capturing;
        internal bool IsTerminal => State == InsertionState.Terminal;
        internal InsertionTicket? Ticket { get; set; }
        internal Guid? RecordingId { get; set; }
        internal string? FinalText { get; set; }
        internal long? FinalAdmittedTimestamp { get; set; }
        internal TargetToken? Target { get; set; }
        internal InsertionPolicySnapshot? PolicySnapshot { get; set; }
        internal GrammarSnapshot? GrammarSnapshot { get; set; }
        internal GrammarOutcome? GrammarOutcome { get; set; }
        internal GrammarReason? GrammarReason { get; set; }
        internal PreparationEvidenceToken? ContextEvidence { get; set; }
        internal InsertionContextFacts? ContextFacts { get; set; }
        internal InsertionPolicySelection? PolicySelection { get; set; }
        internal string? DerivedInsertionText { get; set; }
        internal UnicodeInsertionBatch? DerivedBatch { get; set; }
        internal PreparedTargetToken? PreparedTarget { get; set; }
        internal bool Attempted { get; set; }
        internal int? AcceptedEventCount { get; set; }
        internal bool PipelineStarted { get; set; }
        internal InsertionResultReason? StoredTerminalReason { get; set; }
        internal InsertionRefusalReason? StoredAdapterReason { get; set; }
        internal InsertionOutcome? StoredOutcome { get; set; }
        internal InsertionResult? Result { get; set; }
        internal InsertionOfferResult? OfferResult { get; set; }
        internal CancellationTokenRegistration CallerRegistration { get; set; }
        internal ITimer? LeaseTimer { get; set; }
        internal TaskCompletionSource<TargetCaptureStatus> CaptureCompletion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<InsertionOfferResult> OfferCompletion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Revoked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? CaptureWork { get; set; }
        internal Task? PipelineWork { get; set; }
    }

    private sealed class ActiveAdapterCall
    {
        internal ActiveAdapterCall(Operation operation, CancellationTokenSource source) { Operation = operation; Source = source; }
        internal Operation Operation { get; }
        internal CancellationTokenSource Source { get; }
        internal AdapterCallLifetime Lifetime { get; } = new();
        internal bool Released { get; set; }
        internal int CancellationStarted;
        internal TaskCompletionSource? CancellationCompletion { get; set; }
        internal Task? CancellationTask { get; set; }
        internal Task? CancellationWork { get; set; }
    }

    internal sealed class AdapterCallLifetime
    {
        private bool _runnerDecisionPending = true;
        private bool _adapterSettled;
        private bool _cancellationSettled;

        internal bool CancellationRequired { get; private set; }
        internal bool IsReleased { get; private set; }

        internal bool PublishAdapterSettlement()
        {
            _adapterSettled = true;
            return TryRelease();
        }

        internal void RequireCancellation()
        {
            if (IsReleased) throw new InvalidOperationException("Cannot reserve cancellation after adapter-call release.");
            CancellationRequired = true;
        }

        internal bool ResolveRunnerDecision(bool cancellationRequired)
        {
            if (!_runnerDecisionPending) throw new InvalidOperationException("Adapter-call runner decision was already resolved.");
            if (cancellationRequired) CancellationRequired = true;
            _runnerDecisionPending = false;
            return TryRelease();
        }

        internal bool PublishCancellationSettlement()
        {
            _cancellationSettled = true;
            return TryRelease();
        }

        private bool TryRelease()
        {
            if (!IsReleased && !_runnerDecisionPending && _adapterSettled &&
                (!CancellationRequired || _cancellationSettled))
                IsReleased = true;
            return IsReleased;
        }
    }
    private sealed record LeaseTimerState(InsertionCoordinator Coordinator, Operation Operation);
    private readonly record struct PostLockActions(ITimer? LeaseTimer, ActiveAdapterCall? Cancellation,
        CancellationTokenRegistration CallerRegistration);

    private sealed class DeadlineWake : IDisposable
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ITimer? _timer;
        internal DeadlineWake(TimeProvider provider, TimeSpan dueTime) =>
            _timer = provider.CreateTimer(static state => ((TaskCompletionSource)state!).TrySetResult(),
                _completion, dueTime, Timeout.InfiniteTimeSpan);
        internal Task Task => _completion.Task;
        public void Dispose() => Interlocked.Exchange(ref _timer, null)?.Dispose();
    }
    private enum AdapterCallKind { Completed, TimedOut, Revoked, Faulted, Unavailable }
    private enum AdapterTaskOutcomeKind { Completed, Faulted }
    private sealed class AdapterTaskOutcome<T>
    {
        private AdapterTaskOutcome(AdapterTaskOutcomeKind kind, T? value, long timestamp)
        { Kind = kind; Value = value; CompletedTimestamp = timestamp; }
        internal AdapterTaskOutcomeKind Kind { get; }
        internal T? Value { get; }
        internal long CompletedTimestamp { get; }
        internal static AdapterTaskOutcome<T> Completed(T value, long timestamp) => new(AdapterTaskOutcomeKind.Completed, value, timestamp);
        internal static AdapterTaskOutcome<T> Faulted() => new(AdapterTaskOutcomeKind.Faulted, default, 0);
    }
    private sealed class AdapterCallResult<T>
    {
        private AdapterCallResult(AdapterCallKind kind, InsertionCall? call, T? value) { Kind = kind; Call = call; Value = value; }
        internal AdapterCallKind Kind { get; }
        internal InsertionCall? Call { get; }
        internal T? Value { get; }
        internal static AdapterCallResult<T> Completed(InsertionCall call, T value) => new(AdapterCallKind.Completed, call, value);
        internal static AdapterCallResult<T> Timeout(InsertionCall? call = null) => new(AdapterCallKind.TimedOut, call, default);
        internal static AdapterCallResult<T> Revoked(InsertionCall? call = null) => new(AdapterCallKind.Revoked, call, default);
        internal static AdapterCallResult<T> Faulted(InsertionCall call) => new(AdapterCallKind.Faulted, call, default);
        internal static AdapterCallResult<T> Unavailable() => new(AdapterCallKind.Unavailable, null, default);
    }
}
