using Microsoft.UI.Xaml;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private readonly CancellationTokenSource _presentationCancellation = new();
    private readonly ResidentActivationFlow _presentationQueue = new();
    private Task? _recorderWatch;
    private Task? _observedRecorderCompletion;
    private Task? _observedGrammarCompletion;
    private Guid? _cuedRecording;
    private bool _cuedStop;
    private bool _presentationRunning;
    private bool _presentationDirty;
    private PresentationAdmission? _presentationAdmission;
    private sealed record PresentationAdmission(bool RecorderAvailable, bool StartupComplete, bool StartupSucceeded,
        bool Loading, bool DataBusy, bool ModelBusy, bool Preparing, bool RecoveryBusy, bool RetentionReview,
        bool Dialog, bool Diagnostic, bool Consent, bool Picker, bool Gesture, bool ReconciliationBlocked);

    private void RefreshPresentationAdmission()
    {
        if (_terminal) return;
        var current = new PresentationAdmission(_recorderGate.CurrentCount != 0, _startupComplete, _startupSucceeded,
            _loading, _dataBusy, _modelBusy, _preStartBusy, _recoveryInbox?.ActionBusy == true, _retentionReviewBusy,
            _ownedDialog is not null, _diagnosticOwner is not null, _modelConsentOwner is not null,
            _modelPickerOpen, _hotkey?.HasActiveGesture == true, _legacyReconciliationBlocked);
        if (current == _presentationAdmission) return;
        _presentationAdmission = current;
        RequestRecorderPresentation();
    }

    private void InitializeRecorderPresentation()
    {
        var dispatcher = DispatcherQueue;
        _presentationQueue.Attach(action => dispatcher.TryEnqueue(() => action()), RefreshRecorderPresentation);
        _recorderWatch = WatchRecorderAsync();
        RequestRecorderPresentation();
    }

    private async Task WatchRecorderAsync()
    {
        using var work = _lifetime.Enter();
        if (work is null) return;
        var token = _presentationCancellation.Token;
        try
        {
            while (!token.IsCancellationRequested && !_terminal)
            {
                var revision = _sessions.Snapshot.Revision;
                RequestRecorderPresentation();
                // Wait checks the revision under the same lock as publication,
                // closing the gap between taking the snapshot and subscribing.
                await _sessions.WaitForSnapshotChangeAsync(revision, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { if (!_terminal) ShowError("Recorder status needs attention", error); }
    }

    private void RequestRecorderPresentation()
    {
        if (!_terminal) _presentationQueue.Request();
    }

    internal void SettingsVisibilityChanged() => RequestRecorderPresentation();

    private async void RefreshRecorderPresentation()
    {
        if (_terminal || !_startupComplete) return;
        if (_presentationRunning) { _presentationDirty = true; return; }
        using var work = _lifetime.Enter();
        if (work is null) return;
        _presentationRunning = true;
        try
        {
            do
            {
                _presentationDirty = false;
                var snapshot = _sessions.Snapshot;
                PlayRecordingCues(snapshot);
                var grammar = _grammarInsertion.ObserveRecorderSnapshot(snapshot);
                ((App)Application.Current).RefreshPaletteAdmission();
                UpdateRecorderTimer(snapshot);
                RenderRecorder();
                RefreshRecordingReadiness();
#if WHISPERDESK_VOICE_EDIT_ENGINEERING_PREVIEW
                RefreshVoiceEditPreviewAdmission();
#endif
                ObservePresentationCompletion(grammar, ref _observedGrammarCompletion);
                ObservePresentationCompletion(_sessions.Completion, ref _observedRecorderCompletion);
                RenderGrammarStatus();
                ObserveFirstDictationSuccess(snapshot);
                if (snapshot.HistorySaved && snapshot.RecordingId != _historyRefreshed)
                {
                    _historyRefreshed = snapshot.RecordingId;
                    try { await LoadHistoryAsync(); }
                    catch (Exception error) { if (!_terminal) ShowError("History saved; its list could not refresh", error); }
                }
            } while (_presentationDirty && !_terminal);
        }
        catch (Exception error) { if (!_terminal) ShowError("Recorder status needs attention", error); }
        finally { _presentationRunning = false; }
    }

    private void PlayRecordingCues(RecorderSnapshot snapshot)
    {
        if (snapshot.RecordingId is not Guid recordingId) return;
        if (snapshot.State == SessionState.Recording && _cuedRecording != recordingId)
        {
            _cuedRecording = recordingId;
            _cuedStop = false;
            RecordingCuePlayer.PlayRecordingStarted();
        }
        else if (snapshot.State == SessionState.Transcribing &&
            _cuedRecording == recordingId && !_cuedStop)
        {
            _cuedStop = true;
            RecordingCuePlayer.PlayRecordingStopped();
        }
    }

    private void ObservePresentationCompletion(Task completion, ref Task? observed)
    {
        if (ReferenceEquals(observed, completion)) return;
        observed = completion;
        // Completion can race the render above. Even an already-settled new
        // task gets one final refresh; identity deduplication prevents an idle loop.
        _ = RefreshAfterCompletionAsync(completion);
    }

    private async Task RefreshAfterCompletionAsync(Task completion)
    {
        using var work = _lifetime.Enter();
        if (work is null) return;
        var token = _presentationCancellation.Token;
        try { await completion.WaitAsync(token); }
        catch (OperationCanceledException) { if (token.IsCancellationRequested) return; }
        catch (Exception error) { if (!_terminal) ShowError("Background operation needs attention", error); }
        if (!_terminal) RequestRecorderPresentation();
    }

    private void UpdateRecorderTimer(RecorderSnapshot snapshot)
    {
        var needed = !_terminal && _startupComplete && snapshot.State == SessionState.Recording;
        if (needed && !_timer.IsEnabled) _timer.Start();
        else if (!needed && _timer.IsEnabled) _timer.Stop();
    }

    private void RecorderTimer_Tick(object? sender, object e)
    {
        if (_terminal) { _timer.Stop(); return; }
        var snapshot = _sessions.Snapshot;
        UpdateRecorderTimer(snapshot);
        if (snapshot.State != SessionState.Recording) return;
        RenderIndicator(snapshot);
        if (((App)Application.Current).SettingsVisible)
        {
            RenderRecorderTelemetry(snapshot);
            RenderVadStatus();
        }
    }

    private void CloseRecorderPresentation()
    {
        ClearPaletteApplyResult();
        _indicatorDismissal?.Cancel();
        _indicatorDismissal?.Dispose();
        _indicatorDismissal = null;
        _settledOutcomeDismissal?.Cancel();
        _settledOutcomeDismissal?.Dispose();
        _settledOutcomeDismissal = null;
        _settledOutcomeKey = null;
        _settledOutcomeDismissed = false;
        _presentationQueue.Close();
        _presentationCancellation.Cancel();
        _timer.Stop();
    }
}
