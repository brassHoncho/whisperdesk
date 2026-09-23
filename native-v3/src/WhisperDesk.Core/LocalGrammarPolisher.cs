namespace WhisperDesk.Core;

internal sealed class LocalGrammarPolisherTestHooks
{
    internal Func<Task>? BeforeMarkUnusableAsync { get; init; }
}

public sealed class LocalGrammarPolisher : ILocalGrammarPolisher
{
    private readonly HarperRuntimeOwner _owner;
    private readonly TimeProvider _timeProvider;
    private readonly LocalGrammarPolisherTestHooks? _testHooks;

    public LocalGrammarPolisher(HarperRuntimeOwner owner, TimeProvider timeProvider)
        : this(owner, timeProvider, null) { }

    internal LocalGrammarPolisher(HarperRuntimeOwner owner, TimeProvider timeProvider,
        LocalGrammarPolisherTestHooks? testHooks)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _testHooks = testHooks;
    }

    public async Task<GrammarResult> PolishAsync(GrammarRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var bypass = GrammarPolicy.GetBypassReason(request.Snapshot, request.Policy, request.OriginalText);
        if (bypass is not null)
            return GrammarResult.Unchanged(request, _timeProvider.GetTimestamp(), GrammarOutcome.Bypassed, bypass.Value);
        if (cancellationToken.IsCancellationRequested)
            return GrammarResult.Cancelled(request, _timeProvider.GetTimestamp());
        var started = _timeProvider.GetTimestamp();
        if (started >= request.GrammarDeadlineTimestamp)
            return GrammarResult.Unchanged(request, _timeProvider.GetTimestamp(), GrammarOutcome.FailedOpen, GrammarReason.BudgetExpired);
        var lease = _owner.TryAcquire(request.Snapshot.DictionaryRevision);
        if (lease is null)
            return GrammarResult.Unchanged(request, _timeProvider.GetTimestamp(), GrammarOutcome.FailedOpen,
                _owner.MissingLeaseReason(request.Snapshot.DictionaryRevision));
        using (lease)
        {
            using var budgetCancellation = new CancellationTokenSource(
                _timeProvider.GetElapsedTime(started, request.GrammarDeadlineTimestamp), _timeProvider);
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, budgetCancellation.Token);
            try
            {
                var response = await lease.Client.PolishAsync(request.OriginalText, request.Snapshot.Level,
                    request.GrammarDeadlineTimestamp, _timeProvider, linkedCancellation.Token).ConfigureAwait(false);
                var completed = _timeProvider.GetTimestamp();
                if (completed >= request.GrammarDeadlineTimestamp)
                    return GrammarResult.Unchanged(request, completed, GrammarOutcome.FailedOpen, GrammarReason.BudgetExpired);
                return response.Edits.Applied
                    ? new GrammarResult(request.OperationId, request.Generation, request.RecordingId,
                        request.SnapshotId, GrammarOutcome.Applied, GrammarReason.None,
                        response.Edits.Text, completed)
                    : GrammarResult.Unchanged(request, completed);
            }
            catch (OperationCanceledException)
            {
                var reason = cancellationToken.IsCancellationRequested ? GrammarReason.RuntimeUnavailable : GrammarReason.BudgetExpired;
                if (_testHooks?.BeforeMarkUnusableAsync is not null)
                    await _testHooks.BeforeMarkUnusableAsync().ConfigureAwait(false);
                await _owner.MarkUnusableAsync(lease, reason).ConfigureAwait(false);
                return cancellationToken.IsCancellationRequested
                    ? GrammarResult.Cancelled(request, _timeProvider.GetTimestamp())
                    : GrammarResult.Unchanged(request, _timeProvider.GetTimestamp(), GrammarOutcome.FailedOpen, GrammarReason.BudgetExpired);
            }
            catch (HarperProtocolException error)
            {
                if (_testHooks?.BeforeMarkUnusableAsync is not null)
                    await _testHooks.BeforeMarkUnusableAsync().ConfigureAwait(false);
                await _owner.MarkUnusableAsync(lease, error.Reason).ConfigureAwait(false);
                return GrammarResult.Unchanged(request, _timeProvider.GetTimestamp(), GrammarOutcome.FailedOpen, error.Reason);
            }
            catch
            {
                if (_testHooks?.BeforeMarkUnusableAsync is not null)
                    await _testHooks.BeforeMarkUnusableAsync().ConfigureAwait(false);
                await _owner.MarkUnusableAsync(lease, GrammarReason.EngineError).ConfigureAwait(false);
                return GrammarResult.Unchanged(request, _timeProvider.GetTimestamp(), GrammarOutcome.FailedOpen, GrammarReason.EngineError);
            }
        }
    }
}
