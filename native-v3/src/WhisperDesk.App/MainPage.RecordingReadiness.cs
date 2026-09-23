using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private string? _recordingConfigurationError;
    private bool _recordingSelectedModelExists;
    private bool _openingMicrophoneSettings;
    private DictationReadinessPresentation? _recordingReadiness;
    private string? _lastRecordingAnnouncement;

    private void SetRecordingStatus(string heading, string detail = "")
    {
        if (StateText.Text != heading) StateText.Text = heading;
        var announcement = string.IsNullOrWhiteSpace(detail) ? heading : $"{heading} {detail}";
        if (AutomationProperties.GetName(StateText) != announcement)
            AutomationProperties.SetName(StateText, announcement);
        if (_lastRecordingAnnouncement == announcement) return;
        _lastRecordingAnnouncement = announcement;
        AnnounceDictationChange(StateText);
    }

    private void AnnounceDictationChange(FrameworkElement element)
    {
        if (!element.IsLoaded || DictatePanel.Visibility != Visibility.Visible ||
            Application.Current is not App { SettingsVisible: true }) return;
        var peer = FrameworkElementAutomationPeer.FromElement(element)
            ?? FrameworkElementAutomationPeer.CreatePeerForElement(element);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void RefreshRecordingReadiness()
    {
        if (_terminal || RecordingSetupButton is null) return;
        var snapshot = _sessions.Snapshot;
        var raw = _runtimeDraft?.Raw;
        var fresh = raw is not null && RuntimeSetupPolicy.IsUnconfigured(raw);
        var selectedModel = raw?.GetValueOrDefault("model");
        var selectedMic = raw?.GetValueOrDefault("microphone");
        var recordingState = _appSession.RecordingState;
        var input = new DictationReadinessInput
        {
            StartupSucceeded = _startupSucceeded, Loading = _loading,
            State = snapshot.State, Busy = snapshot.Busy, HasRetainedAudio = snapshot.Capture is not null,
            RecorderAvailable = _recorderGate.CurrentCount != 0 &&
                (snapshot.State != SessionState.Idle || _sessions.Completion.IsCompleted),
            DataBusy = _dataBusy, ModelBusy = _modelBusy, ModelActivity = recordingState.ModelActivity.Message,
            OtherOperation = _preStartBusy ? _preStartStatus
                : _recoveryInbox.ActionBusy ? _recoveryInbox.RetryBusy
                    ? "Retrying unfinished recording locally." : "Finishing local recovery action."
                : _retentionReviewBusy ? "Finish reviewing retained recordings before recording."
                : null,
            FreshSetup = fresh, CatalogModelReady = _modelStatus?.State == ModelLocalState.Ready,
            CatalogModelConflict = _modelStatus?.State == ModelLocalState.Conflict,
            ExistingModelFound = _existingModelCandidate is not null,
            BuiltinRuntimeAvailable = CachedInspectionForCurrentRoot()?.Status == BundledSpeechRuntimeStatus.Available,
            UsesBuiltinRuntime = raw?.GetValueOrDefault(RuntimeSetupPolicy.SelectionKey) == RuntimeSetupPolicy.BuiltinSelection,
            ConfigurationError = _recordingConfigurationError,
            MicrophoneSelected = recordingState.SelectedMicrophone is not null, HasMicrophones = recordingState.Microphones.Count > 0,
            SavedMicrophoneMissing = !string.IsNullOrWhiteSpace(selectedMic) && recordingState.SelectedMicrophone is null,
            MicrophoneCheckFailed = recordingState.MicrophoneCheckFailed,
            MicrophoneAccessDenied = snapshot.MicrophoneAccessDenied,
            HasFinalText = !string.IsNullOrWhiteSpace(snapshot.FinalText), HistorySaved = snapshot.HistorySaved,
            SessionMessage = snapshot.Message
        };
        var presentation = DictationReadiness.Build(input);
        _recordingReadiness = presentation;
        // Byte-count progress stays visible without repeatedly announcing it on the timer.
        SetRecordingStatus(_exitProgress ?? presentation.Heading, input.ModelBusy
            ? "Wait for the local model setup operation to finish." : presentation.Detail);
        if (RecordingSetupDetailText.Text != presentation.Detail) RecordingSetupDetailText.Text = presentation.Detail;
        if (!Equals(RecordButton.Content, presentation.RecordLabel)) RecordButton.Content = presentation.RecordLabel;
        AutomationProperties.SetName(RecordButton, presentation.RecordLabel);
        AutomationProperties.SetHelpText(RecordButton, presentation.Detail);
        if (!Equals(RecordingSetupButton.Content, presentation.ActionLabel)) RecordingSetupButton.Content = presentation.ActionLabel;
        RecordingSetupButton.Style = presentation.CanRecord ? null : RecordButton.Style;
        AutomationProperties.SetName(RecordingSetupButton, presentation.ActionLabel);
        AutomationProperties.SetHelpText(RecordingSetupButton, presentation.Detail);
        RecordingSetupButton.Visibility = presentation.Action == DictationSetupAction.None ? Visibility.Collapsed : Visibility.Visible;
        RecordButton.IsEnabled = presentation.CanRecord && (!_exitDecisionPending || snapshot.State == SessionState.Recording);
        var settledOutcome = RecorderIndicatorState.IsSettledIdleOutcome(snapshot);
        if (snapshot.State == SessionState.Error && !settledOutcome)
            ConfigWarning.Text = presentation.Detail;
        ConfigWarning.Visibility = settledOutcome ? Visibility.Collapsed
            : snapshot.State == SessionState.Error || !string.IsNullOrWhiteSpace(_recordingConfigurationError)
                ? Visibility.Visible : Visibility.Collapsed;
        AmplitudeBar.Visibility = snapshot.State == SessionState.Recording ? Visibility.Visible : Visibility.Collapsed;
        PartialText.Visibility = string.IsNullOrWhiteSpace(snapshot.Partial) ? Visibility.Collapsed : Visibility.Visible;
        ElapsedText.Visibility = snapshot.State is SessionState.Idle ? Visibility.Collapsed : Visibility.Visible;
        RecordingSetupButton.IsEnabled = !_openingMicrophoneSettings && !_loading && _startupSucceeded && !_modelBusy && !_dataBusy && !_preStartBusy &&
            !snapshot.Busy && (snapshot.Capture is null || presentation.Action == DictationSetupAction.ReviewRecovery) && _recorderGate.CurrentCount != 0 &&
            !_retentionReviewBusy && ExistingOperationModalAdmissionAvailable();
        var automaticPasteReady = _grammarInsertion.AutomaticOutputReadyForShortcut;
        var standardShortcutUnavailable = _committedShortcut.Enabled && _hotkey?.ActiveRegistrationId is null;
        ShortcutReadinessText.Text = ShortcutsPaused
            ? "Keyboard starts paused. Resume from the tray menu."
            : !automaticPasteReady
                ? "Automatic paste is unavailable. Open Output settings and save the output choice, then retry."
                : standardShortcutUnavailable
                    ? _rightCtrlRuntimeActive && RightCtrlRuntimeHealthy() && presentation.CanRecord
                        ? "The saved shortcut is unavailable. Right Ctrl is ready to dictate."
                        : _rightCtrlRuntimeActive && RightCtrlRuntimeHealthy()
                            ? $"Shortcut unavailable. Right Ctrl is enabled but not ready: {presentation.Heading}."
                            : "Shortcut unavailable. Assign another key below, or enable Right Ctrl."
                    : presentation.CanRecord && snapshot.State != SessionState.Recording
                        ? "Dictation is ready. Choose how you want to start and stop recording."
                        : $"{presentation.Heading}. {presentation.Detail}";
        ShortcutSetupButton.Content = !automaticPasteReady ? "Open Output settings" : presentation.ActionLabel;
        // Output repair is a settings action and must remain available even when the
        // recorder itself is blocked by model, microphone, or retained-session state.
        ShortcutSetupButton.Visibility = !automaticPasteReady ? Visibility.Visible : RecordingSetupButton.Visibility;
        ShortcutSetupButton.IsEnabled = !automaticPasteReady
            ? !_loading && _startupSucceeded && !_terminal && !_exitDecisionPending &&
              ExistingOperationModalAdmissionAvailable()
            : RecordingSetupButton.IsEnabled;
        var selectedName = string.IsNullOrWhiteSpace(selectedModel) ? "" :
            string.Equals(Path.GetFileName(selectedModel), _previewModel.FileName, StringComparison.OrdinalIgnoreCase)
                ? "Nemotron English" : Path.GetFileNameWithoutExtension(selectedModel);
        var selectedCatalogModel = _modelStatus?.State == ModelLocalState.Ready &&
            string.Equals(selectedModel, _modelStatus.Path, StringComparison.OrdinalIgnoreCase);
        RecordingModelStatusText.Text = _modelBusy ? recordingState.ModelActivity.Message
            : !string.IsNullOrWhiteSpace(selectedModel)
                ? _recordingSelectedModelExists
                    ? selectedCatalogModel ? $"Model: {selectedName} · Downloaded and selected"
                        : $"Model: {selectedName} · Selected on this PC"
                    : $"Model: {selectedName} · Selected file is missing"
                : _modelStatus?.State switch
                {
                    ModelLocalState.Ready => "Model: Nemotron English · Already downloaded and checked",
                    ModelLocalState.Conflict => "Model: A local file needs attention",
                    ModelLocalState.Missing => _existingModelCandidate is not null
                        ? "Model: Nemotron English found on this PC; ready to copy and use"
                        : "Model: Not found in the checked locations",
                    _ => "Model: Checking local availability…"
                };
        CopyTranscriptButton.IsEnabled = !_dataBusy && !string.IsNullOrWhiteSpace(TranscriptBox.Text);
        CancelButton.Visibility = CancelButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        RecordingModelCancelButton.Visibility = _modelBusy && _modelCancellation is not null ? Visibility.Visible : Visibility.Collapsed;
        RecordingExistingModelButton.Visibility = fresh && _modelStatus?.State == ModelLocalState.Missing
            ? Visibility.Visible : Visibility.Collapsed;
        RecordingExistingModelButton.IsEnabled = ChooseExistingModelButton.IsEnabled;
        RefreshRecorderActionAdmission();
    }

    private async void RecordingSetup_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null) return;
        ValidateConfiguration();
        if (ReferenceEquals(sender, ShortcutSetupButton) && !_grammarInsertion.AutomaticOutputReadyForShortcut)
        {
            if (!ShortcutSetupButton.IsEnabled) return;
            NavigateSettingsTarget("output", SettingsPanel, OutputSettingsSection, DictationOutputModeBox);
            return;
        }
        if (!RecordingSetupButton.IsEnabled) return;
        switch (_recordingReadiness?.Action)
        {
            case DictationSetupAction.OpenMicrophoneSettings:
                await OpenMicrophoneSettingsAsync();
                break;
            case DictationSetupAction.ReuseModel:
                await ImportExistingModelAsync(_existingModelCandidate);
                break;
            case DictationSetupAction.DownloadModel:
                await DownloadPreviewModelAsync();
                if (!_terminal && _modelStatus?.State == ModelLocalState.Ready && _runtimeDraft is not null &&
                    RuntimeSetupPolicy.IsUnconfigured(_runtimeDraft.Raw)) await ActivateBuiltinRuntimeAsync();
                break;
            case DictationSetupAction.FinishSetup:
                await ActivateBuiltinRuntimeAsync();
                break;
            case DictationSetupAction.CheckComponents:
                await RefreshRuntimeStatusAsync();
                break;
            case DictationSetupAction.ChooseMicrophone:
                SelectExistingNavigationItem("dictate");
                if (SelectedNavigationTag() != "dictate") break;
                MicBox.StartBringIntoView();
                MicBox.Focus(FocusState.Programmatic);
                MicBox.IsDropDownOpen = true;
                break;
            case DictationSetupAction.RefreshMicrophones:
                await LoadMicrophonesAsync();
                break;
            case DictationSetupAction.ReviewSettings:
                if (_runtimeDraft is not null && RuntimeSetupPolicy.IsUnconfigured(_runtimeDraft.Raw))
                    SelectExistingNavigationItem("models");
                else RunFirstDictationNavigation(FirstDictationAction.RuntimeSettings);
                break;
            case DictationSetupAction.ReviewRecovery:
                RevealCurrentRecovery();
                break;
        }
        if (!_terminal) ValidateConfiguration();
    }

    private void RecordingHistory_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is not null && FirstDictationNavigationAvailable())
            RunFirstDictationNavigation(FirstDictationAction.History);
    }

    private async Task OpenMicrophoneSettingsAsync()
    {
        if (_openingMicrophoneSettings || _terminal) return;
        _openingMicrophoneSettings = true;
        RefreshRecordingReadiness();
        try
        {
            var opened = await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:privacy-microphone"));
            if (!opened) ShowMicrophoneSettingsHelp();
        }
        catch (Exception) { ShowMicrophoneSettingsHelp(); }
        finally
        {
            _openingMicrophoneSettings = false;
            if (!_terminal) RefreshRecordingReadiness();
        }
    }

    private void ShowMicrophoneSettingsHelp()
    {
        if (_terminal) return;
        AppMessage.Title = "Open Windows microphone settings";
        AppMessage.Message = "Open Windows Settings, then Privacy & security > Microphone. Review microphone access and access for desktop apps, then return here and try again.";
        AppMessage.Severity = InfoBarSeverity.Error;
        AppMessage.IsOpen = true;
    }
}
