namespace WhisperDesk.Core;

public sealed partial class LiveRecorderCoordinator
{
    /// <summary>Settles only the attempt shown by an exit decision. Does not close the recorder.</summary>
    public Task<bool> SettleForExitAsync(Guid recordingId, Guid attemptId, bool discard)
    {
        lock (_gate)
        {
            if (_terminal || _selectedRecovery is not null || _operation is not { } operation ||
                operation.RecordingId != recordingId || operation.AttemptId != attemptId)
                return Task.FromResult(false);

            // Saving may have completed while the decision was open. A late
            // discard never deletes history or turns a saved result into cancellation.
            var completion = operation.Discard ?? (operation.Saved ? operation.Completion
                : discard ? CancelAsync() : StopAsync());
            return ObserveExitSettlementAsync(completion, operation, attemptId, discard || operation.ExplicitDiscard);
        }
    }

    private async Task<bool> ObserveExitSettlementAsync(Task completion, Operation operation, Guid attemptId, bool discard)
    {
        await completion.ConfigureAwait(false);
        lock (_gate)
        {
            var snapshot = _snapshot;
            if (_terminal || !operation.CaptureTeardownCompleted || operation.UnverifiedArtifact ||
                snapshot.RecordingId != operation.RecordingId || snapshot.AttemptId != attemptId ||
                snapshot.Busy || snapshot.Capture is not null || snapshot.Recovery is { AudioRetained: true })
                return false;
            return snapshot.State == SessionState.Completed && snapshot.HistorySaved ||
                discard && snapshot.State == SessionState.Idle;
        }
    }
}
