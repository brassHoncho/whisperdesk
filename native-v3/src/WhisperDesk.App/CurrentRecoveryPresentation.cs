using WhisperDesk.Core;

namespace WhisperDesk_App;

internal sealed record CurrentRecoveryPresentation(
    bool Visible,
    string Heading,
    string Detail,
    string StorageDetail,
    string? Text,
    RecorderRetainedTarget? Target,
    bool CanRetry,
    string RetryLabel,
    bool CanDiscard,
    string DiscardLabel)
{
    internal static CurrentRecoveryPresentation Build(
        RecorderSnapshot snapshot,
        bool settled,
        bool admitted,
        bool retryRunning = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var hasCapture = snapshot.Capture is not null;
        var hasRetainedRecovery = snapshot.Recovery is { AudioRetained: true };
        var text = string.IsNullOrWhiteSpace(snapshot.FinalText) ? null : snapshot.FinalText;
        var hasIdentifiedFailure = snapshot.State == SessionState.Error &&
            snapshot.RecordingId is not null && snapshot.AttemptId is not null &&
            (hasCapture || hasRetainedRecovery || text is not null);
        var hasRecoveryEvidence = hasCapture || hasRetainedRecovery || hasIdentifiedFailure;
        var visible = hasRecoveryEvidence && (!snapshot.Busy || retryRunning);
        var cleanupPending = snapshot.HistorySaved || snapshot.Recovery is { State: RecoveryState.SavedCleanupPending };

        var heading = retryRunning
            ? "Retrying transcription"
            : cleanupPending
                ? "Current transcript saved; audio cleanup remains"
                : text is not null
                    ? "Transcript ready to save"
                    : snapshot.CompletionReason == RecorderCompletionReason.NoSpeech
                        ? "No speech was detected"
                : "Current recording needs attention";

        var detail = retryRunning
            ? "The local retry is in progress."
            : cleanupPending
                ? "The transcript is saved in History. The remaining audio can be cleaned up."
                : text is not null
                    ? "The transcript is ready to save to History or discard with the recording."
                    : snapshot.CompletionReason == RecorderCompletionReason.NoSpeech
                        ? snapshot.CanRetry && hasCapture ? "No speech was recognized. You can retry or discard this current recording. Settings changes apply only to the next recording."
                            : hasCapture ? "No speech was recognized. You can discard the retained audio." : "No speech was recognized."
                : hasCapture ? snapshot.CanRetry ? "You can retry or discard this current recording. Settings changes apply only to the next recording."
                            : "This current audio cannot be retried. You can discard the retained recording."
                : "Review this current recording below. You can repair audio and shortcut settings for the next recording without changing it.";

        var storageDetail = snapshot.Recovery is { RestartAvailable: true }
            ? "Audio is stored on this PC and can be recovered after a restart."
            : hasRetainedRecovery || hasCapture
                ? hasCapture ? "This current recording is stored locally on this PC. Its original attempt is preserved while you repair the next recording."
                    : "An earlier recording is stored locally on this PC."
                : "No recoverable audio is available.";

        return new(
            visible,
            heading,
            detail,
            storageDetail,
            text,
            RecorderRetainedTarget.From(snapshot),
            settled && !snapshot.Busy && admitted && hasCapture && snapshot.CanRetry && !cleanupPending,
            text is not null && !snapshot.HistorySaved ? "Save transcript" : "Retry current recording",
            settled && !snapshot.Busy && admitted && hasCapture,
            cleanupPending ? "Finish audio cleanup" : "Discard recording");
    }
}
