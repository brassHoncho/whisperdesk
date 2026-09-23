using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private RecorderProviderCache _providers => _appSession.Providers;
    private TerminalOperations _lifetime => _appSession.Lifetime;
    private bool _terminal => _lifetime.IsClosing;
    private RecorderHud? _hud;
    private Task? _shutdown;
    private ContentDialog? _ownedDialog;
    private IReadOnlyList<VocabularyEntry> _vocabulary => _appSession.RecordingState.Vocabulary;
    private string _profile => _appSession.RecordingState.Profile;
    private long _renderedRevision = -1;
    private string? _renderedFinal;
    private Guid? _historyRefreshed;
    private long _amplitudeSamples;
    private string? _audioPath => _sessions.Snapshot.Capture?.Artifact.Path;

    private async void RecordButton_Click(object sender, RoutedEventArgs e)
    { await RunRecorderCommandAsync(RecorderVadStartSource.Button); }

    private async Task RunRecorderCommandAsync(RecorderVadStartSource source, HotkeyHoldTicket? holdTicket = null,
        TrayCommand? expectedTrayCommand = null)
    {
        using var work = _lifetime.Enter(); if (work is null || !_startupComplete || !_startupSucceeded ||
            (_exitDecisionPending && _sessions.Snapshot.State != SessionState.Recording) ||
            (_sessions.Snapshot.State != SessionState.Recording && (_dataBusy || _modelBusy || _loading))) return;
        if (holdTicket is not null && _hotkey?.IsGestureActive(holdTicket) != true) return;
        if (!_recorderGate.Wait(0)) return;
        RefreshRecorderActionAdmission();
        CancellationTokenSource? preStartOwner = null;
        GrammarCaptureAdmission? grammarAdmission = null;
        var manualCopyRecording = false;
        var grammarBound = false;
        long preStartRevision = 0;
        try
        {
            if (_terminal || (_exitDecisionPending && _sessions.Snapshot.State != SessionState.Recording)) return;
            if (expectedTrayCommand == TrayCommand.StartRecording && _sessions.Snapshot.State == SessionState.Recording) return;
            if (expectedTrayCommand == TrayCommand.StopRecording && _sessions.Snapshot.State != SessionState.Recording) return;
            if (_sessions.Snapshot.State == SessionState.Recording)
            {
                if (holdTicket is not null) return;
                InvalidatePendingHold();
                await _sessions.StopAsync();
                return;
            }
            if (_sessions.Snapshot.Busy || _audioPath is not null ||
                (ShortcutsPaused && source != RecorderVadStartSource.Button)) return;
            if (source != RecorderVadStartSource.Button && !_grammarInsertion.AutomaticOutputReadyForShortcut)
            {
                ConfigWarning.Text = "Automatic paste is unavailable. Open Settings to repair dictation output.";
                SetRecordingStatus("Automatic paste unavailable", "Open Settings to repair dictation output.");
                PublishPaletteApplyResult("Automatic paste unavailable. Open Output settings and save to retry.", TimeSpan.FromSeconds(4));
                return;
            }

            grammarAdmission = _grammarInsertion.BeginCapture(source, "en");
            manualCopyRecording = _grammarInsertion.IsManualCopyRecording(source);

            BeginPreStart(holdTicket, "Preparing local recording…", source != RecorderVadStartSource.Button);
            preStartOwner = _preStartCancellation!;
            preStartRevision = Volatile.Read(ref _preStartRevision);
            var token = preStartOwner.Token;
            if (holdTicket is not null) _pendingHoldTicket = holdTicket;

            var flush = await FlushPendingSettingsAsync(token);
            if (!PreStartIsCurrent(preStartRevision, preStartOwner, holdTicket) || flush is SettingsSaveOutcome.Cancelled) return;
            if (flush == SettingsSaveOutcome.Failed) return;

            if (!_appSession.RecordingState.TryCaptureInputs(out var inputs, out var error))
            {
                ConfigWarning.Text = error;
                return;
            }
            var logical = inputs!.Configuration;

            RecorderConfiguration? configuration;
            if (logical!.RuntimeSelection == RuntimeSetupPolicy.BuiltinSelection)
            {
                UpdatePreStartStatus("Checking built-in runtime…");
                var inspection = await InspectApplicationRuntimeAsync(token);
                if (!PreStartIsCurrent(preStartRevision, preStartOwner, holdTicket)) return;
                var resolution = RuntimeSetupPolicy.ResolveEffective(logical, inspection);
                configuration = resolution.Configuration;
                error = resolution.Error;
            }
            else
            {
                var resolution = RuntimeSetupPolicy.ResolveEffective(logical, null);
                configuration = resolution.Configuration;
                error = resolution.Error;
            }
            if (configuration is null || error is not null)
            {
                ConfigWarning.Text = error ?? "The local runtime selection is unavailable.";
                return;
            }
            error = configuration.Validate();
            if (error is not null) { ConfigWarning.Text = error; return; }

            UpdatePreStartStatus("Starting…");
            // Provider replacement may await disposal. It has no cancellation parameter, so settle it and check ownership afterward.
            var provider = await _providers.GetAsync(configuration, idle: true);
            if (!PreStartIsCurrent(preStartRevision, preStartOwner, holdTicket)) return;
            token.ThrowIfCancellationRequested();
            if (!PreStartIsCurrent(preStartRevision, preStartOwner, holdTicket)) return;
            if (!_vadFlow.TryCreateRequest(
                    PreStartIsCurrent(preStartRevision, preStartOwner, holdTicket), source,
                    configuration, inputs.MicrophoneId, inputs.Profile, inputs.Vocabulary, provider,
                    configuration.IsNative ? provider as IStreamingTranscriptionProvider : null,
                    out var request) || request is null) return;
            await RightCtrlAppFlow.StartAndBindAsync(
                () => PreStartIsCurrent(preStartRevision, preStartOwner, holdTicket),
                () => { _preStartCaptureStarted = true; return _sessions.StartAsync(request); },
                () => _sessions.Snapshot,
                snapshot => holdTicket is null || BindHoldRecorder(holdTicket, snapshot),
                () => _sessions.CancelAsync(),
                () =>
                {
                    _renderedFinal = null; RenderRecorder();
                });
            if (!PreStartIsCurrent(preStartRevision, preStartOwner, holdTicket)) return;
            var startedSnapshot = _sessions.Snapshot;
            grammarBound = grammarAdmission is not null && startedSnapshot.RecordingId is Guid recordingId &&
                _grammarInsertion.BindRecording(grammarAdmission, recordingId, startedSnapshot.AttemptId);
            if (!grammarBound) _grammarInsertion.TrackRecordingWithoutInsertion(startedSnapshot, manualCopyRecording);
            RequestRecorderPresentation();
            DetachCompletedHoldTarget(_sessions.Snapshot); RenderRecorder();
        }
        catch (OperationCanceledException)
        {
            if (!_terminal && preStartOwner is not null && ReferenceEquals(_preStartCancellation, preStartOwner))
                SetRecordingStatus("Recording start cancelled.");
        }
        catch (Exception error) { ShowError("Recording could not start", error); }
        finally
        {
            if (!grammarBound && grammarAdmission is not null) _grammarInsertion.CancelUnboundCapture(grammarAdmission);
            if (preStartOwner is not null) EndPreStart(preStartRevision, preStartOwner);
            if (holdTicket is not null && ReferenceEquals(_pendingHoldTicket, holdTicket)) _pendingHoldTicket = null;
            ModelSetupPolicy.ReleaseRecorderGateAndRefresh(_recorderGate, SetModelControls);
            if (!_terminal) { SetConfigurationEnabled(true); await ValidateConfigurationAsync(); }
        }
    }

    private async void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        await RunCurrentRecoveryAsync(discard: false);
    }

    private async void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter(); if (work is null || _dataBusy) return;
        if (_recoveryInbox.RetryBusy)
        {
            _recoveryInbox.StopRetry();
            SetRecordingStatus("Stopping retry and keeping local audio…");
            RefreshRecoveryInboxControls();
            return;
        }
        if (_recoveryInbox.ActionBusy) return;
        if (_currentRetryTarget is { } retryTarget)
        {
            await StopCurrentRecoveryRetryAsync(retryTarget);
            return;
        }
        if (!_preStartBusy && !_sessions.Snapshot.Busy && _pendingHoldTicket is null) return;
        InvalidatePendingHold();
        if (_preStartBusy)
        {
            CancelPendingPreStart();
            UpdatePreStartStatus("Cancelling recording start…");
        }
        _hotkey?.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.Unavailable);
        _grammarInsertion.CancelActiveCapture("Recording or retained audio was cancelled.");
        try { await _sessions.CancelAsync(); if (!_terminal) RenderRecorder(); }
        catch (Exception error) { ShowError("Audio cleanup could not complete", error); }
    }

    private void RenderRecorder()
    {
        if (_terminal) return;
        var snapshot = _sessions.Snapshot;
        DetachCompletedHoldTarget(snapshot);
        if (((App)Application.Current).SettingsVisible) RenderRecorderTelemetry(snapshot);
        RenderIndicator(snapshot);
        RenderCurrentRecovery();
        RefreshPrivacyStatus();
        RefreshDiagnosticControls();
        RefreshRecoveryInboxControls();
        UpdateRetentionControls();
        RenderVadStatus();
        if (_preStartBusy)
        {
            RecordButton.IsEnabled = false;
            CancelButton.Content = "Cancel";
            CancelButton.IsEnabled = true;
            RetryButton.IsEnabled = false;
            SetConfigurationEnabled(false);
            SetModelControls();
            RefreshRecordingReadiness();
            return;
        }
        if (_recoveryInbox.ActionBusy)
        {
            RecordButton.IsEnabled = false;
            RetryButton.IsEnabled = false;
            CancelButton.Content = _recoveryInbox.RetryBusy ? "Stop retry, keep audio" : "Recovery action in progress";
            CancelButton.IsEnabled = _recoveryInbox.RetryBusy;
            SetConfigurationEnabled(false);
            SetModelControls();
            RefreshRecordingReadiness();
            return;
        }
        if (snapshot.Revision <= _renderedRevision) return;
        _renderedRevision = snapshot.Revision;
        PartialText.Text = snapshot.Partial;
        if (snapshot.FinalText is not null && snapshot.FinalText != _renderedFinal)
        { TranscriptBox.Text = snapshot.FinalText; _renderedFinal = snapshot.FinalText; }
        CancelButton.Content = _currentRetryTarget is not null ? "Stop retry, keep audio" : "Cancel recording";
        CancelButton.IsEnabled = _pendingHoldTicket is not null || snapshot.Busy;
        // A settled retained capture is immutable recovery data, not an active
        // recorder operation. Keep preferences repairable while the capture is
        // retained; the start admission below still blocks a fresh attempt.
        SetConfigurationEnabled(!snapshot.Busy);
        SetModelControls(); ValidateConfiguration();
    }

    private void ValidateConfiguration()
    {
        if (_terminal || ProviderBox is null || NativeHostBox is null) return;
        var valid = TryGetEffectiveConfiguration(out var configuration, out var resolutionError);
        var error = valid ? configuration!.Validate() : resolutionError;
        var snapshot = _sessions.Snapshot;
        ConfigWarning.Text = snapshot.Message ?? error ?? "";
        _recordingConfigurationError = error;
        _recordingSelectedModelExists = File.Exists(_runtimeDraft?.Raw.GetValueOrDefault("model"));
        RefreshRecordingReadiness();
        RefreshFirstDictationGuide(error is null);
    }
    private void RenderRecorderTelemetry(RecorderSnapshot snapshot)
    {
        ElapsedText.Text = snapshot.Elapsed.ToString(@"mm\:ss");
        AmplitudeBar.Value = snapshot.State == SessionState.Recording && snapshot.AcceptedSamples != _amplitudeSamples ? snapshot.Amplitude * 100 : 0;
        _amplitudeSamples = snapshot.AcceptedSamples;
    }
    private Task ValidateConfigurationAsync() { ValidateConfiguration(); return Task.CompletedTask; }

    private void SetConfigurationEnabled(bool enabled)
    {
        if (_terminal) return;
        RefreshPresentationAdmission();
        // Retained audio belongs to the completed attempt. It must continue to be
        // protected, but it must not lock the preferences needed to repair the
        // next attempt. Capture/recovery admission remains gated separately below.
        enabled = enabled && !_exitDecisionPending && _startupSucceeded && !_loading && !_dataBusy && !_modelBusy && !_preStartBusy && !_sessions.Snapshot.Busy &&
            _recorderGate.CurrentCount != 0 && _hotkey is not { HasActiveGesture: true };
        ProviderBox.IsEnabled = MicBox.IsEnabled = RuntimeBox.IsEnabled = ModelBox.IsEnabled = HashBox.IsEnabled = enabled;
        NativeHostBox.IsEnabled = NativeRuntimeBox.IsEnabled = ExpectedBytesBox.IsEnabled = RequestedDeviceBox.IsEnabled = enabled;
        RefreshVocabularyConfigurationControls(enabled);
        RefreshMicrophonesButton.IsEnabled = enabled;
        RefreshShortcutAvailability();
        RefreshPaletteShortcutControls();
        RefreshRightCtrlAvailability();
        RefreshVadControls(enabled);
        SetGrammarControlsEnabled(enabled);
        SetCleanupControlsEnabled(enabled);
        SetOutputControlsEnabled(enabled);
        RefreshControlledInsertionControls();
        RefreshRecorderActionAdmission();
        if (!enabled)
        {
            SaveHotkeyButton.IsEnabled = HotkeyBox.IsEnabled = HotkeyChordBox.IsEnabled = HotkeyModeBox.IsEnabled = false;
            if (!_startupSucceeded || _preStartBusy)
                _hotkey?.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.Unavailable);
        }
    }

    private async Task<ContentDialogResult> ShowOwnedDialogAsync(ContentDialog dialog)
    {
        if (_terminal || _diagnosticOwner is not null || _ownedDialog is not null) return ContentDialogResult.None;
        _ownedDialog = dialog;
        RefreshReciprocalAdmissionControls();
        try
        {
            ((App)Application.Current).EnsureSettingsVisible();
            // ContentDialog is presented outside the page visual tree; copy the
            // active page theme so dialogs follow the selected light/dark mode.
            dialog.RequestedTheme = RequestedTheme == ElementTheme.Default ? ActualTheme : RequestedTheme;
            return await dialog.ShowAsync();
        }
        finally
        {
            if (ReferenceEquals(_ownedDialog, dialog)) _ownedDialog = null;
            if (!_terminal) RefreshReciprocalAdmissionControls();
        }
    }

    public Task ShutdownAsync()
    {
        if (_shutdown is not null) return _shutdown;
        ((App)Application.Current).BeginPaletteShutdown();
        var drain = _appSession.BeginShutdown(); // terminal before cancellation/awaited teardown
        CloseRecorderPresentation();
        var grammarShutdown = _grammarInsertion.BeginShutdown();
        _insertionPreviewCancellation.Cancel();
        _recoveryInbox.Close();
        _historyBrowser.Close();
        HideRecoveryDialogForShutdown();
#if WHISPERDESK_VOICE_EDIT_ENGINEERING_PREVIEW
        BeginVoiceEditPreviewShutdown();
#endif
        var rightCtrlShutdown = BeginRightCtrlShutdown();
        _nativeLicenseOperations.Cancel(); ClearNativeLicenseEntry();
        InvalidateDiagnosticForShutdown();
        Interlocked.Increment(ref _modelRevision); Interlocked.Increment(ref _settingsRevision);
        _settingsDebounce?.Cancel(); _dataCancellation?.Cancel(); _modelCancellation?.Cancel(); CancelPendingPreStart();
        _ownedDialog?.Hide(); _timer.Stop(); InvalidatePendingHold(); _appSession.InputHost?.StopShortcuts();
        SetRecordingStatus("Closing… Finish any open Windows picker to continue.");
        RecordButton.IsEnabled = CancelButton.IsEnabled = RetryButton.IsEnabled = false;
        RecoveryRefreshButton.IsEnabled = RecoveryPreviousButton.IsEnabled = RecoveryNextButton.IsEnabled = false;
        HistoryRefreshButton.IsEnabled = HistoryLoadMoreButton.IsEnabled = false;
        return _shutdown = FinishShutdownAsync(drain, grammarShutdown, rightCtrlShutdown.Adapter, rightCtrlShutdown.StopReport, _pendingVadSave);
    }
    private async Task FinishShutdownAsync(
        Task drain,
        Task<GrammarRuntimeCleanupReport> grammarShutdown,
        RightCtrlInputAdapter? rightCtrlAdapter,
        Task<RightCtrlStopResult> rightCtrlStopReport,
        Task<RecorderVadPreferenceSaveResult> pendingVadSave)
    {
        await pendingVadSave;
        var compositionShutdown = await _appSession.StopRecorderAsync();
        var preservation = _sessions.Snapshot.ShutdownPreservation;
        if (preservation is not null) { SetRecordingStatus("Local audio preserved"); ConfigWarning.Text = preservation; }
        if (compositionShutdown.State == NativeRecorderShutdownState.StorageAttention)
        {
            SetRecordingStatus("Local recorder storage needs attention");
            ConfigWarning.Text = preservation is null
                ? "WhisperDesk closed recording work, but private voice-detection files still need cleanup."
                : preservation + " Private voice-detection files also still need cleanup.";
        }
        if (_recorderWatch is not null) await _recorderWatch;
        await drain; await _pendingSettingsSave; var grammarCleanup = await grammarShutdown;
        _presentationCancellation.Dispose();
        await FinishControlledInsertionShutdownAsync();
#if WHISPERDESK_VOICE_EDIT_ENGINEERING_PREVIEW
        if (_voiceEditPreviewCloseTask is not null) await _voiceEditPreviewCloseTask;
#endif
        await Task.WhenAll(_rightCtrlSaveOperations.ToArray());
        await FinishRightCtrlShutdownAsync(rightCtrlAdapter, rightCtrlStopReport);
        await Task.WhenAll(_rightCtrlCompletionObservers.ToArray());
        if (_rightCtrlCleanupRetry is not null) await _rightCtrlCleanupRetry;
        await _appSession.RetireResourcesAsync();
        _settingsDebounce?.Dispose(); _dataCancellation?.Dispose(); _modelCancellation?.Dispose();
        _dataReservation.Dispose();
        _hud?.Close(); _hud = null;
        await ((App)Application.Current).ClosePaletteWindowAsync();
        var attention = GrammarInsertionAppFlow.ProjectShutdownAttention(grammarCleanup, preservation);
        if (attention is not null)
        {
            // Terminal acknowledgement only: no recording, provider or data operation can restart.
            var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = attention.Title,
                Content = new TextBlock { Text = attention.Message, TextWrapping = TextWrapping.Wrap }, CloseButtonText = "Close WhisperDesk" };
            await dialog.ShowAsync();
        }
    }
}
