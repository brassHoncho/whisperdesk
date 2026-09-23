namespace WhisperDesk.Core;

public sealed record RecorderRetainedTarget(Guid RecordingId, Guid AttemptId, Guid? RecoveryRevision)
{
    public static RecorderRetainedTarget? From(RecorderSnapshot snapshot) =>
        snapshot.RecordingId is Guid recording && snapshot.AttemptId is Guid attempt
            ? new(recording, attempt, snapshot.Recovery?.Revision) : null;

    public bool Matches(RecorderSnapshot snapshot) => RecordingId == snapshot.RecordingId &&
        AttemptId == snapshot.AttemptId && RecoveryRevision == snapshot.Recovery?.Revision;
}

public sealed partial class LiveRecorderCoordinator
{
    private Guid? _retainedRetryAttempt;

    /// <summary>Retry only the settled retained recording displayed by the caller.</summary>
    public Task<bool> RetryRetainedAsync(RecorderRetainedTarget target)
    {
        lock (_gate)
        {
            if (!RetainedTargetAvailable(target) || !_snapshot.CanRetry || _snapshot.HistorySaved ||
                _snapshot.Recovery is { State: RecoveryState.SavedCleanupPending })
                return Task.FromResult(false);
            var completion = RetryAsync();
            _retainedRetryAttempt = _operation!.AttemptId;
            return ObserveRetainedCommandAsync(completion);
        }
    }

    /// <summary>Explicit retained-audio discard/cleanup, never a live-recording cancellation.</summary>
    public Task<bool> DiscardRetainedAsync(RecorderRetainedTarget target)
    {
        lock (_gate)
        {
            if (!RetainedTargetAvailable(target)) return Task.FromResult(false);
            return ObserveRetainedCommandAsync(CancelAsync());
        }
    }

    /// <summary>Cancel processing for this manual retry while keeping its retained audio.</summary>
    public Task<bool> StopRetainedRetryAsync(Guid recordingId, Guid attemptId)
    {
        CancellationTokenSource cancellation;
        Task completion;
        lock (_gate)
        {
            if (_terminal || _selectedRecovery is not null || _operation is not { } operation ||
                operation.RecordingId != recordingId || operation.AttemptId != attemptId ||
                _retainedRetryAttempt != attemptId || operation.Completion.IsCompleted || operation.ExplicitDiscard)
                return Task.FromResult(false);
            cancellation = operation.Cancellation;
            completion = operation.Completion;
        }
        // Provider cancellation callbacks run outside the coordinator lock and
        // target the captured token source even if a later attempt replaces it.
        try { cancellation.Cancel(); }
        catch (ObjectDisposedException) when (completion.IsCompleted) { return Task.FromResult(false); }
        return ObserveRetainedCommandAsync(completion);
    }

    private bool RetainedTargetAvailable(RecorderRetainedTarget target) => !_terminal &&
        _selectedRecovery is null && target.Matches(_snapshot) && !_snapshot.Busy &&
        _snapshot.Capture is not null && _operation is { } operation && operation.Completion.IsCompleted &&
        (operation.Discard is null || operation.Discard.IsCompleted);

    private static async Task<bool> ObserveRetainedCommandAsync(Task completion)
    {
        await completion.ConfigureAwait(false);
        return true; // Admitted and settled, not a claim of save/deletion success. Read the snapshot.
    }
}
