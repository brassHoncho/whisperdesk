using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private bool _exitDecisionPending;
    private string? _exitProgress;

    internal async Task<bool> ConfirmExitAsync()
    {
        if (_terminal) return true; // The existing terminal cleanup outcome owns further Exit requests.
        if (SettingsNavigationBlocked || _recoveryInbox.ActionBusy)
        {
            ShowExitDecisionAttention("Finish or cancel the open operation, then choose Exit again.");
            return false;
        }

        _exitDecisionPending = true;
        var settingsWereVisible = ((App)Application.Current).SettingsVisible;
        var keepRunning = false;
        var committed = false;
        string? attention = null;
        try
        {
            RefreshExitAdmission();
            var snapshot = _sessions.Snapshot;
            var preparation = _preStartBusy ? _preStartCancellation : null;
            var preparationRevision = Volatile.Read(ref _preStartRevision);
            if (preparation is null && !snapshot.Busy)
            {
                // Completed is published before the final source teardown and
                // the presentation queue may not have offered the saved result yet.
                // Observe both owners before the terminal boundary can cancel them.
                await _sessions.Completion;
                await _grammarInsertion.ObserveRecorderSnapshot(_sessions.Snapshot);
                return committed = true; // Existing shutdown preserves retained audio; Exit does not discard it.
            }

            var starting = preparation is not null || snapshot.State == SessionState.Starting;
            var cancelling = snapshot.State == SessionState.Cancelling;
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = starting ? "Cancel recording and exit?" : cancelling ? "Wait for cancellation and exit?" : "Exit during dictation?",
                Content = new TextBlock
                {
                    Text = starting
                        ? "Recording is starting. Cancelling discards any audio from this recording. Saved transcripts stay in History."
                        : cancelling ? "WhisperDesk is cleaning up the cancelled recording. It must finish before the app can exit."
                        : "Finish stops the microphone and saves the transcription before exiting. Discard cancels this recording and removes its unsaved audio. Saved transcripts stay in History.",
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = starting ? "Cancel recording and exit" : cancelling ? "Wait and exit" : "Finish and exit",
                SecondaryButtonText = starting || cancelling ? "" : "Discard and exit",
                CloseButtonText = "Keep running",
                DefaultButton = ContentDialogButton.Close
            };
            var choice = await ShowOwnedDialogAsync(dialog);
            if (choice == ContentDialogResult.None) { keepRunning = true; return false; }
            if (_terminal) return committed = true;

            var discard = starting || choice == ContentDialogResult.Secondary;
            if (discard) _grammarInsertion.CancelActiveCapture("The recording was discarded when exiting.");
            if (preparation is not null)
            {
                // No new start is admitted during this decision. Let this exact
                // preparation settle before looking for an operation it admitted.
                if (preparationRevision != Volatile.Read(ref _preStartRevision)) return false;
                if (ReferenceEquals(preparation, _preStartCancellation)) CancelPendingPreStart();
                await _recorderGate.WaitAsync();
                _recorderGate.Release();
                var prepared = _sessions.Snapshot;
                if (prepared.RecordingId == snapshot.RecordingId && prepared.AttemptId == snapshot.AttemptId &&
                    !prepared.Busy && prepared.Capture is null)
                    return committed = true;
                snapshot = prepared;
            }

            _exitProgress = discard ? "Discarding recording before exit…" : "Finishing dictation before exit…";
            RefreshRecordingReadiness();
            if (snapshot.RecordingId is not Guid recordingId || snapshot.AttemptId is not Guid attemptId ||
                !await _sessions.SettleForExitAsync(recordingId, attemptId, discard))
            {
                attention = "WhisperDesk is still running. Review the recording before exiting. " + _sessions.Snapshot.Message;
                return false;
            }
            // The final presentation callback may still be queued. Offer the
            // saved result explicitly before shutdown can close insertion ownership.
            await _grammarInsertion.ObserveRecorderSnapshot(_sessions.Snapshot);
            return committed = true;
        }
        catch (Exception error)
        {
            attention = "WhisperDesk is still running. The exit action could not finish: " + error.Message;
            return false;
        }
        finally
        {
            // Keep new starts blocked across the immediate handoff into shutdown.
            // No lifetime lease or recorder gate survives that handoff.
            if (!committed)
            {
                _exitDecisionPending = false;
                _exitProgress = null;
                if (!_terminal)
                {
                    RefreshExitAdmission();
                    if (attention is not null) ShowExitDecisionAttention(attention);
                    else if (keepRunning && !settingsWereVisible) ((App)Application.Current).HideSettings();
                }
            }
        }
    }

    private void RefreshExitAdmission()
    {
        RefreshReciprocalAdmissionControls();
        SetConfigurationEnabled(true);
        RefreshRecordingReadiness();
        RefreshRecorderActionAdmission();
    }

    private void ShowExitDecisionAttention(string message)
    {
        ((App)Application.Current).EnsureSettingsVisible();
        if (!SettingsNavigationBlocked) RevealCurrentRecovery();
        AppMessage.Title = "WhisperDesk is still running";
        AppMessage.Message = message;
        AppMessage.Severity = InfoBarSeverity.Warning;
        AppMessage.IsOpen = true;
    }
}
