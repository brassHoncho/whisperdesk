using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private bool _firstDictationSucceeded;
    private bool _firstDictationConfigurationChecked;
    private FirstDictationGuidePresentation? _firstDictationPresentation;

    private void ObserveFirstDictationSuccess(RecorderSnapshot snapshot)
    {
        // A saved transcript proves local transcription only. Setup is complete
        // after the insertion flow reports a confirmed external delivery.
        if (_grammarInsertion.Delivery is not { State: DictationDeliveryState.Confirmed } delivery ||
            delivery.RecordingId != snapshot.RecordingId || delivery.AttemptId != snapshot.AttemptId ||
            !snapshot.HistorySaved || string.IsNullOrWhiteSpace(snapshot.FinalText)) return;
        _firstDictationSucceeded = true;
        RefreshFirstDictationGuide();
    }

    private void RefreshFirstDictationGuide(bool? configurationChecked = null)
    {
        if (_terminal || !_startupSucceeded || _runtimeDraft is null || GuideProgressText is null) return;
        if (configurationChecked is not null) _firstDictationConfigurationChecked = configurationChecked.Value;
        var snapshot = _sessions.Snapshot;
        var raw = _runtimeDraft.Raw;
        var fresh = RuntimeSetupPolicy.IsUnconfigured(raw);
        var usesCustomRuntime = !fresh &&
            !string.Equals(raw.GetValueOrDefault(RuntimeSetupPolicy.SelectionKey), RuntimeSetupPolicy.BuiltinSelection, StringComparison.Ordinal);
        var externalTextFieldReady = _firstDictationSucceeded;
        var presentation = FirstDictationGuide.Build(new(
            fresh,
            _firstDictationConfigurationChecked,
            _modelStatus?.State == ModelLocalState.Ready,
            CachedInspectionForCurrentRoot()?.Status == BundledSpeechRuntimeStatus.Available,
            _appSession.RecordingState.SelectedMicrophone is not null,
            snapshot.State,
            snapshot.Capture is not null,
            snapshot.CanRetry,
            _firstDictationSucceeded,
            EffectiveShortcutReady: !ShortcutsPaused &&
                ((_committedShortcut.Enabled && _hotkey?.ActiveRegistrationId is not null) ||
                 (_committedRightCtrlEnabled && RightCtrlRuntimeHealthy())),
            ExternalTextFieldReady: externalTextFieldReady,
            UsesCustomRuntime: usesCustomRuntime,
            AutomaticOutputReady: _savedOutputSettings is { Recognized: true, Settings.Mode: DictationOutputMode.InsertIntoSupportedField } &&
                _grammarInsertion.OutputInsertionReady,
            ManualCopySelected: _savedOutputSettings is { Recognized: true, Settings.Mode: DictationOutputMode.SaveForCopy }));
        if (presentation == _firstDictationPresentation) return;

        _firstDictationPresentation = presentation;
        GuideSetupCopyText.Text = presentation.SetupCopy;
        GuideSetupStatusText.Text = presentation.SetupStatus;
        GuideMicrophoneStatusText.Text = presentation.MicrophoneStatus;
        GuideProgressText.Text = presentation.DictationStatus;
        GuideNextButton.Content = presentation.PrimaryActionLabel;
        AutomationProperties.SetName(GuideNextButton, presentation.PrimaryActionLabel);
        GuideOpenModelsButton.Visibility = presentation.ShowFreshModelAction ? Visibility.Visible : Visibility.Collapsed;
        GuideReviewCustomButton.Visibility = presentation.ShowCustomSettingsAction ? Visibility.Visible : Visibility.Collapsed;
    }

    private void GuideOpenModels_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is not null && FirstDictationNavigationAvailable())
            RunFirstDictationNavigation(FirstDictationAction.Models);
    }

    private void GuideReviewCustom_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is not null && FirstDictationNavigationAvailable())
            RunFirstDictationNavigation(FirstDictationAction.RuntimeSettings);
    }

    private void GuideOpenShortcuts_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is not null && FirstDictationNavigationAvailable())
            RunFirstDictationNavigation(FirstDictationAction.Shortcuts);
    }

    private void GuideChooseMicrophone_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is not null && FirstDictationNavigationAvailable())
            RunFirstDictationNavigation(FirstDictationAction.MicrophoneSettings);
    }

    private void GuideOpenDictate_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is not null && FirstDictationNavigationAvailable())
            RunFirstDictationNavigation(FirstDictationAction.Dictate);
    }

    private void GuideNext_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is not null && FirstDictationNavigationAvailable() && _firstDictationPresentation is not null)
            RunFirstDictationNavigation(_firstDictationPresentation.PrimaryAction);
    }

    private void RunFirstDictationNavigation(FirstDictationAction action)
    {
        switch (action)
        {
            case FirstDictationAction.Models:
                SelectAndFocus("models", ModelsPanel, DownloadModelButton);
                break;
            case FirstDictationAction.MicrophoneSettings:
                SelectAndFocus("dictate", DictatePanel, MicBox);
                break;
            case FirstDictationAction.Shortcuts:
                NavigateSettingsTarget("settings", SettingsPanel, DictationSettingsSection, HotkeyBox);
                break;
            case FirstDictationAction.RuntimeSettings:
                NavigateSettingsTarget("advanced", SettingsPanel, AdvancedSettingsSection, RuntimeBox);
                break;
            case FirstDictationAction.Output:
                NavigateSettingsTarget("output", SettingsPanel, OutputSettingsSection, DictationOutputModeBox);
                break;
            case FirstDictationAction.Dictate:
                RevealDictationTest(RecordButton);
                break;
            case FirstDictationAction.ExternalTextField:
                ((App)Application.Current).HideSettings();
                break;
            case FirstDictationAction.History:
                if (_sessions.Snapshot.Capture is not null || _sessions.Snapshot.State == SessionState.Error)
                    RevealCurrentRecovery();
                else SelectAndFocus("history", HistoryPanel, HistorySearch);
                break;
        }
    }

    private bool FirstDictationNavigationAvailable() =>
        !_terminal && !_loading && _startupSucceeded && !_retentionReviewBusy &&
        ExistingOperationModalAdmissionAvailable();

    private void SelectAndFocus(string exactTag, FrameworkElement targetPanel, Control focusTarget)
    {
        SelectExistingNavigationItem(exactTag);
        if (SelectedNavigationTag() != exactTag || targetPanel.Visibility != Visibility.Visible) return;
        targetPanel.UpdateLayout();
        targetPanel.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        focusTarget.Focus(FocusState.Programmatic);
    }

    private string? SelectedNavigationTag() =>
        (Nav.SelectedItem as NavigationViewItem)?.Tag?.ToString();
}
