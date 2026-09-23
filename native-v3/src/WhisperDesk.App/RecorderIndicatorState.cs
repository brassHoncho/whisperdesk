using WhisperDesk.Core;

namespace WhisperDesk_App;

internal enum RecorderIndicatorAction { Stop, Cancel, Review }
internal sealed record RecorderIndicatorCommand(RecorderIndicatorAction Action, Guid? RecordingId,
    Guid? AttemptId, long? PreparationRevision = null, Guid? RecoveryRevision = null);

internal sealed record RecorderIndicatorState(bool Visible, string Label, bool ShowMeter, string Elapsed,
    RecorderIndicatorCommand? Primary, string? PrimaryLabel,
    RecorderIndicatorCommand? Secondary, string? SecondaryLabel, bool Attention)
{
    internal static RecorderIndicatorState Build(RecorderSnapshot snapshot, long? preparationRevision = null,
        bool preparationCancelled = false, DictationDeliverySnapshot? delivery = null)
    {
        RecorderIndicatorCommand Command(RecorderIndicatorAction action) => new(action,
            snapshot.RecordingId, snapshot.AttemptId, RecoveryRevision: snapshot.Recovery?.Revision);
        var active = snapshot.State is SessionState.Starting or SessionState.Recording or
            SessionState.Transcribing or SessionState.Cancelling || snapshot.Recovery is { IsReserved: true };
        if (preparationRevision is not null && !active)
            return new(true, preparationCancelled ? "Cancelling…" : "Preparing microphone…", false, "",
                preparationCancelled ? null : new(RecorderIndicatorAction.Cancel, null, null, preparationRevision),
                preparationCancelled ? null : "Cancel", null, null, false);
        var elapsed = snapshot.State == SessionState.Recording
            ? $"{(int)snapshot.Elapsed.TotalMinutes:00}:{snapshot.Elapsed.Seconds:00}" : "";
        if (active)
        {
            var recording = snapshot.State == SessionState.Recording;
            var cancelling = snapshot.State == SessionState.Cancelling ||
                snapshot.Recovery is { IsReserved: true, Action: not RecorderRecoveryAction.Retry };
            var label = cancelling ? "Stopping…" : recording ? "Listening"
                : snapshot.State == SessionState.Starting ? "Starting microphone…" : "Processing…";
            var controllable = !cancelling && snapshot.RecordingId is not null && snapshot.AttemptId is not null;
            return new(true, label, recording, elapsed,
                !controllable ? null : Command(recording ? RecorderIndicatorAction.Stop : RecorderIndicatorAction.Cancel),
                !controllable ? null : recording ? "Stop" : "Cancel",
                recording && controllable ? Command(RecorderIndicatorAction.Cancel) : null,
                recording && controllable ? "Cancel" : null, false);
        }
        if (IsSettledIdleOutcome(snapshot))
        {
            var noSpeech = snapshot.CompletionReason == RecorderCompletionReason.NoSpeech ||
                snapshot.Message?.StartsWith("No speech", StringComparison.OrdinalIgnoreCase) == true;
            var accessDenied = snapshot.MicrophoneAccessDenied ||
                snapshot.Message?.StartsWith("Microphone access was denied", StringComparison.OrdinalIgnoreCase) == true;
            return new(true, accessDenied ? "Microphone access was denied. Open microphone settings." :
                noSpeech ? "No speech heard. Try again." : "Could not transcribe. Try again.", false, "",
                null, null, null, null, false);
        }
        var attention = snapshot.State == SessionState.Error || snapshot.Capture is not null ||
            snapshot.Recovery is { AudioRetained: true } || snapshot.ShutdownPreservation is not null ||
            (snapshot.State == SessionState.Completed && !snapshot.HistorySaved &&
                snapshot.CompletionReason != RecorderCompletionReason.NoSpeech &&
                (string.IsNullOrWhiteSpace(snapshot.FinalText) || snapshot.Message is not null));
        if (attention)
            return new(true, snapshot.CompletionReason == RecorderCompletionReason.NoSpeech
                    ? "No speech detected" : "Recording needs attention", false, "",
                Command(RecorderIndicatorAction.Review), snapshot.CompletionReason == RecorderCompletionReason.NoSpeech ? "Review" : "Details", null, null, true);
        if (delivery is { } outcome && snapshot.RecordingId == outcome.RecordingId &&
            snapshot.AttemptId == outcome.AttemptId && !string.IsNullOrWhiteSpace(snapshot.FinalText))
        {
            var label = outcome.State switch
            {
                DictationDeliveryState.Pending => "Inserting…",
                DictationDeliveryState.Confirmed => "Inserted",
                DictationDeliveryState.ManualCopy => snapshot.HistorySaved
                    ? "Saved — available in Clipboard" : "Saving transcript…",
                DictationDeliveryState.Refused => snapshot.HistorySaved
                    ? "Couldn’t insert here — text saved" : "Couldn’t insert here — text available",
                DictationDeliveryState.Unconfirmed => "Insertion unconfirmed — check the field",
                DictationDeliveryState.Cancelled => snapshot.HistorySaved
                    ? "Text available in History" : "Saving transcript…",
                _ => null
            };
            if (label is not null)
                return new(true, label, false, "", null, null, null, null, false);
        }
        return new(false, "", false, "", null, null, null, null, false);
    }

    internal static bool IsSettledIdleOutcome(RecorderSnapshot snapshot) =>
        snapshot.State == SessionState.Idle && snapshot.Capture is null && snapshot.Recovery is null &&
        (snapshot.MicrophoneAccessDenied || !string.IsNullOrWhiteSpace(snapshot.Message)) &&
        (snapshot.MicrophoneAccessDenied || snapshot.CompletionReason == RecorderCompletionReason.NoSpeech ||
         snapshot.Message?.StartsWith("No speech", StringComparison.OrdinalIgnoreCase) == true ||
         snapshot.Message?.StartsWith("Could not transcribe", StringComparison.OrdinalIgnoreCase) == true ||
         snapshot.Message?.StartsWith("Microphone access was denied", StringComparison.OrdinalIgnoreCase) == true);

    internal static string? SettledOutcomeKey(RecorderSnapshot snapshot)
    {
        if (!IsSettledIdleOutcome(snapshot)) return null;
        return $"{snapshot.RecordingId:D}|{snapshot.AttemptId:D}|{snapshot.CompletionReason}|{snapshot.Message}";
    }

    internal static bool Allows(RecorderIndicatorCommand command, RecorderSnapshot snapshot,
        long? preparationRevision = null, bool preparationCancelled = false, DictationDeliverySnapshot? delivery = null)
    {
        var current = Build(snapshot, preparationRevision, preparationCancelled, delivery);
        // Equality includes action and every displayed identity; a stale Stop can
        // never toggle, and an old Cancel cannot discard another retained attempt.
        return command == current.Primary || command == current.Secondary;
    }
}

internal readonly record struct IndicatorBounds(int X, int Y, int Width, int Height)
{
    internal static IndicatorBounds Place(int workX, int workY, int workWidth, int workHeight, uint dpi)
    {
        var scale = (dpi == 0 ? 96 : dpi) / 96d;
        var width = Math.Min(Math.Max(1, workWidth), (int)Math.Round(400 * scale));
        var height = Math.Min(Math.Max(1, workHeight), (int)Math.Round(92 * scale));
        var margin = Math.Min((int)Math.Round(16 * scale), Math.Max(0, (workHeight - height) / 2));
        return new(workX + (workWidth - width) / 2, workY + workHeight - height - margin, width, height);
    }
}
