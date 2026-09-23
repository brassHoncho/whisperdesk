using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private bool _traySettingsRequested;
    internal bool PaletteAvailable => !_terminal && _startupComplete && _startupSucceeded && !_loading &&
        !_dataBusy && !_legacyReconciliationBlocked && _hotkey?.HasActiveGesture != true &&
        !SettingsNavigationBlocked && ExistingOperationModalAdmissionAvailable();
    private bool SettingsNavigationBlocked => _exitDecisionPending || _currentRecoveryBusy || _ownedDialog is not null || _modelConsentOwner is not null ||
        _modelPickerOpen || _dataBusy || _diagnosticOwner is not null || _retentionReviewBusy;
    internal SettingsHideState GetSettingsHideState(bool trayAvailable) => new(
        _terminal, _startupComplete && _startupSucceeded, trayAvailable,
        _exitDecisionPending ? "Finish the exit action or choose Keep running before closing Settings."
            : _currentRecoveryBusy ? "Finish the recovery action or stop the retry before closing Settings."
            : _ownedDialog is not null || _modelConsentOwner is not null
            ? "Finish or cancel the open dialog before closing Settings."
            : _modelPickerOpen ? "Choose a model file or cancel the picker before closing Settings."
            : _dataBusy ? "Finish or cancel the data operation before closing Settings."
            : _diagnosticOwner is not null ? "Finish or cancel the diagnostic export before closing Settings."
            : _retentionReviewBusy ? "Finish or cancel the history review before closing Settings."
            : null);

    internal void ShowSettingsVisibilityAttention(string message)
    {
        if (_terminal) return; // Keep the specific shutdown/cleanup outcome visible.
        AppMessage.Title = "Settings stays open";
        AppMessage.Message = message;
        AppMessage.Severity = Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational;
        AppMessage.IsOpen = true;
    }

    private async void ExitWhisperDesk_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        try { await ((App)Microsoft.UI.Xaml.Application.Current).RequestExitAsync(); }
        catch (Exception error)
        {
            ShowExitAttention(new(false, false, error.Message));
        }
    }
    internal TrayMenuState GetTrayState()
    {
        var snapshot = _sessions.Snapshot;
        var recording = snapshot.State == SessionState.Recording;
        var available = !_terminal && _startupComplete && _startupSucceeded && !_loading && _recorderGate.CurrentCount != 0 &&
            (recording || (!snapshot.Busy && snapshot.Capture is null && !_dataBusy && !_modelBusy &&
                !_retentionReviewBusy && !_recoveryInbox.ActionBusy && ExistingOperationModalAdmissionAvailable() &&
                _recordingReadiness?.CanRecord == true));
        var reason = _terminal ? "WhisperDesk is closing…" : _loading ? "WhisperDesk is starting…"
            : !_startupSucceeded ? "Open Settings to resolve the startup problem."
            : _recordingReadiness?.Heading ?? "Open Settings to check recording setup.";
        return new(recording ? TrayCommand.StopRecording : TrayCommand.StartRecording, available,
            !ShortcutsPaused && _committedShortcut.Enabled ? _committedShortcut.Chord.Display : null,
            available ? null : reason, PaletteAvailable, ShortcutsPaused ? null : ActivePaletteShortcutLabel,
            ShortcutsPaused: ShortcutsPaused, ShortcutPauseEnabled: !_terminal && _startupComplete && _startupSucceeded);
    }

    internal Task ExecuteTrayRecordingAsync(TrayCommand command)
    {
        RefreshRecordingReadiness();
        if (command is not (TrayCommand.StartRecording or TrayCommand.StopRecording) ||
            !GetTrayState().Allows(command)) return Task.CompletedTask;
        // Button-source recording does not claim a foreground editor/insertion
        // target from the tray popup's activation. Existing output gates remain.
        return RunRecorderCommandAsync(RecorderVadStartSource.Button, expectedTrayCommand: command);
    }

    internal void OpenTraySettings()
    {
        if (_terminal) return;
        _startupNavigationRequested = true;
        if (_loading) { _traySettingsRequested = true; return; }
        _traySettingsRequested = false;
        if (!_startupSucceeded) return;
        // An existing modal interaction is revealed in place. Do not queue a
        // surprise navigation for after its decision has completed.
        if (SettingsNavigationBlocked) return;
        SelectExistingNavigationItem("dictate");
        if (SelectedNavigationTag() == "dictate" && !_indicatorUnavailable)
            DictationTestSection.IsExpanded = false;
    }

    internal void ShowTrayAttention(string message)
    {
        if (_terminal) return;
        AppMessage.Title = "Tray access needs attention";
        AppMessage.Message = message;
        AppMessage.Severity = Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error;
        AppMessage.IsOpen = true;
    }

    internal void ShowExitAttention(NativeExitResult outcome)
    {
        AppMessage.Title = "Cleanup needs attention";
        AppMessage.Severity = Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error;
        AppMessage.Message = (outcome.RecorderStopped ? "Recording is stopped. " : "Recorder shutdown could not be confirmed. ") +
            "WhisperDesk is staying open because cleanup is incomplete. " + outcome.Attention;
        AppMessage.IsOpen = true;
    }
}
