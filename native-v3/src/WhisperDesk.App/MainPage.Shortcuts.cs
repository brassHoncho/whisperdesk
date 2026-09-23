using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private HotkeyService? _hotkey => _appSession.InputHost is { ShortcutsStopped: false } input ? input.Service : null;
    private UiHotkeyDispatcher? _hotkeyDispatcher => _appSession.InputHost?.Dispatcher as UiHotkeyDispatcher;
    private bool _shortcutHandlerInstalled => _appSession.InputHost?.HandlerInstalled == true;
    private RecordingShortcutSettings _committedShortcut = RecordingShortcutSettings.Default;
    private HotkeyHoldTicket? _pendingHoldTicket;
    private HotkeyHoldTicket? _activeHoldTicket;
    private string? _shortcutStartupError;

    private async Task InitializeShortcutsAsync()
    {
        var saved = await _store.GetSettingsAsync(RecordingShortcutSettings.Keys);
        if (_terminal) return;
        var loaded = RecordingShortcutSettings.FromSettings(saved);
        _committedShortcut = loaded.Settings;
        ShowShortcutDraft(loaded.Settings);
        if (!loaded.IsValid && saved.TryGetValue(RecordingShortcutSettings.ChordKey, out var rawChord) && rawChord is not null)
            HotkeyChordBox.Text = rawChord;
        if (!loaded.IsValid)
        {
            _shortcutStartupError = loaded.Error;
            ShortcutStatus.Text = loaded.Error;
            ConfigWarning.Text = loaded.Error;
        }

        var input = _appSession.InputHost;
        if (input is null || !input.AttachCommands(ShortcutAction, ReportShortcutError, ResidentInputLost))
        {
            ShortcutStatus.Text = "Global shortcut unavailable: the resident input handler could not be installed.";
            _shortcutStartupError = ShortcutStatus.Text;
            return;
        }
        if (!loaded.IsValid) return;
        if (!input.Service.Activate(loaded.Settings))
        {
            ShortcutStatus.Text = $"Global shortcut unavailable: {loaded.Settings.Chord.Display} may be owned by another app.";
            _shortcutStartupError = ShortcutStatus.Text;
            return;
        }
        RenderShortcutStatus();
    }

    private async void SaveHotkey_Click(object sender, RoutedEventArgs e)
        => await SaveRecordingShortcutAsync();

    private async Task SaveRecordingShortcutAsync()
    {
        using var work = _lifetime.Enter();
        if (work is null || _hotkey is null) return;
        if (!RecordingShortcutChord.TryParse(HotkeyChordBox.Text, out var chord, out var validation))
        {
            RenderShortcutStatus();
            ShortcutStatus.Text += $" {validation}";
            ConfigWarning.Text = validation;
            return;
        }
        var mode = (HotkeyModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "hold"
            ? RecordingShortcutMode.Hold : RecordingShortcutMode.Toggle;
        var draft = new RecordingShortcutSettings(HotkeyBox.IsChecked == true, chord!, mode);
        if (!ShortcutConfigurationAvailable() || !_recorderGate.Wait(0))
        {
            RenderShortcutStatus();
            ShortcutStatus.Text += " Finish or cancel the active recording, model work, or data transfer before saving the shortcut. Retained audio is kept with its original attempt.";
            return;
        }

        SetConfigurationEnabled(false);
        ShortcutStatus.Text = "Saving shortcut…";
        try
        {
            var previousInvocationKey = _committedShortcut.Chord.VirtualKey;
            var result = await _hotkey.SaveAsync(draft, PersistShortcutAsync, () => _terminal);
            if (_terminal) return;
            if (result.Saved)
            {
                _committedShortcut = draft;
                _shortcutStartupError = null;
                ShowShortcutDraft(draft);
                RenderShortcutStatus();
                ShortcutStatus.Text = "Saved. " + ShortcutStatus.Text;
                if (previousInvocationKey != draft.Chord.VirtualKey)
                {
                    try
                    {
                        var reconciliation = await _grammarInsertion.ReplaceInvocationKeyForReconciliationAsync(draft.Chord.VirtualKey);
                        if (!_terminal && !reconciliation.IsReconciled &&
                            reconciliation.State != GrammarReconciliationState.Inactive)
                            ShortcutStatus.Text += $" Automatic insertion needs attention: {reconciliation.Detail ?? "The insertion adapter could not be rebound."}";
                    }
                    catch (Exception error) when (!_terminal)
                    {
                        ShortcutStatus.Text += $" Automatic insertion needs attention: {error.Message}";
                    }
                }
            }
            else
            {
                ShowShortcutDraft(_committedShortcut);
                RenderShortcutStatus();
                ShortcutStatus.Text += " " + (result.Error ?? "The shortcut could not be saved; the previous shortcut remains active.");
            }
        }
        catch (Exception error)
        {
            if (!_terminal)
            {
                ShowShortcutDraft(_committedShortcut);
                RenderShortcutStatus();
                ShortcutStatus.Text += " The shortcut could not be saved; the previous shortcut remains active.";
                ShowError("Shortcut could not be saved", error);
            }
        }
        finally
        {
            ModelSetupPolicy.ReleaseRecorderGateAndRefresh(_recorderGate, SetModelControls);
            if (!_terminal) { SetConfigurationEnabled(true); ValidateConfiguration(); }
        }
    }

    private async Task PersistShortcutAsync(RecordingShortcutSettings settings)
    {
        await _settingsGate.WaitAsync();
        try { await _store.SetSettingsAsync(settings.ToSettings()); }
        finally { _settingsGate.Release(); }
    }

    private bool ShortcutConfigurationAvailable() => !_terminal && !_loading && !_dataBusy && !_modelBusy &&
        !_sessions.Snapshot.Busy && _recorderGate.CurrentCount != 0 && _hotkey is { HasActiveGesture: false };

    private bool HasPendingShortcutDraft()
    {
        if (_loading || HotkeyChordBox is null || HotkeyBox is null || HotkeyModeBox is null) return false;
        if (!RecordingShortcutChord.TryParse(HotkeyChordBox.Text, out var chord, out _)) return true;
        var mode = (HotkeyModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "hold"
            ? RecordingShortcutMode.Hold : RecordingShortcutMode.Toggle;
        return new RecordingShortcutSettings(HotkeyBox.IsChecked == true, chord!, mode) != _committedShortcut;
    }

    private void ShowShortcutDraft(RecordingShortcutSettings settings)
    {
        HotkeyBox.IsChecked = settings.Enabled;
        HotkeyChordBox.Text = settings.Chord.Display;
        HotkeyModeBox.SelectedIndex = settings.Mode == RecordingShortcutMode.Hold ? 1 : 0;
    }

    // Wired by the settings page for every draft field. Keep the working
    // binding visible while a draft is being edited; a draft never changes the
    // resident registration until Save succeeds.
    private void HotkeyDraft_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _terminal || HotkeyChordBox is null || HotkeyBox is null || HotkeyModeBox is null || ShortcutStatus is null) return;
        RenderShortcutStatus();
    }

    private void RenderShortcutStatus()
    {
        if (_terminal || _loading || ShortcutStatus is null || HotkeyChordBox is null || HotkeyBox is null || HotkeyModeBox is null) return;
        var effective = ShortcutsPaused ? "Keyboard starts paused. Resume from the tray menu."
            : !_committedShortcut.Enabled ? "Global shortcut disabled"
            : _hotkey?.ActiveRegistrationId is null ? $"Global shortcut unavailable: {_committedShortcut.Chord.Display} is not registered"
            : $"Global shortcut: {_committedShortcut.Chord.Display} · {(_committedShortcut.Mode == RecordingShortcutMode.Toggle ? "press to toggle" : "hold to record")}";
        if (!ShortcutsPaused && _committedShortcut.Enabled && !_grammarInsertion.AutomaticOutputReadyForShortcut)
            effective += " Not ready: automatic paste is unavailable. Open Output settings and save to retry.";
        if (!ShortcutsPaused && _committedShortcut.Enabled && _hotkey?.ActiveRegistrationId is null &&
            _rightCtrlRuntimeActive && RightCtrlRuntimeHealthy())
            effective += _recordingReadiness?.CanRecord == true && _grammarInsertion.AutomaticOutputReadyForShortcut
                ? " Right Ctrl is ready to dictate."
                : " Right Ctrl is enabled but not ready for recording.";
        if (!ShortcutsPaused && _committedShortcut.Enabled && _hotkey?.ActiveRegistrationId is not null &&
            _recordingReadiness is { CanRecord: false } readiness && _sessions.Snapshot.State != SessionState.Recording)
            effective += $" Not ready: {readiness.Heading}.";
        if (!HasPendingShortcutDraft()) { ShortcutStatus.Text = "Effective now: " + effective; return; }
        if (!RecordingShortcutChord.TryParse(HotkeyChordBox.Text, out var chord, out _) || chord is null)
        {
            ShortcutStatus.Text = $"Effective now: {effective} Unsaved draft is not a supported shortcut.";
            return;
        }
        var mode = (HotkeyModeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() == "hold"
            ? "hold to record" : "press to toggle";
        var draftConflict = HotkeyBox.IsChecked == true && _committedPaletteShortcut.Enabled &&
            chord == _committedPaletteShortcut.Chord;
        ShortcutStatus.Text = draftConflict
            ? $"Effective now: {effective} Draft: {chord.Display} · {mode}. This conflicts with the saved palette shortcut."
            : $"Effective now: {effective} Draft not saved: {chord.Display} · {mode}. Choose Save shortcut to apply it.";
    }

    private void RefreshShortcutAvailability()
    {
        if (_terminal || _hotkey is null) return;
        var available = ShortcutConfigurationAvailable();
        SaveHotkeyButton.IsEnabled = HotkeyBox.IsEnabled = HotkeyChordBox.IsEnabled = HotkeyModeBox.IsEnabled = available;
        CaptureHotkeyButton.IsEnabled = available && ExistingOperationModalAdmissionAvailable();
        RefreshRightCtrlAvailability();
    }

    private void RefreshRecorderActionAdmission()
    {
        RefreshPaletteShortcutAdmission();
        if (_terminal || _hotkey is null) return;
        var snapshot = _sessions.Snapshot;
        var admission = !_startupComplete || _recorderGate.CurrentCount == 0 || _hotkey.HasActiveGesture
            ? HotkeyRecorderActionAdmission.Unavailable
            : snapshot.State == SessionState.Recording ? HotkeyRecorderActionAdmission.CanStop
            : _exitDecisionPending || _loading || _dataBusy || _modelBusy || _audioPath is not null || snapshot.Busy ||
                _recordingReadiness?.CanRecord != true || !_grammarInsertion.AutomaticOutputReadyForShortcut
                ? HotkeyRecorderActionAdmission.Unavailable
            : HotkeyRecorderActionAdmission.CanStart;
        _hotkey.SetRecorderActionAdmission(admission);
    }

    private async void ShortcutAction(HotkeyAction action)
    {
        using var work = _lifetime.Enter();
        if (work is null) return;
        try
        {
            if (action.Kind is HotkeyActionKind.HoldReleased or HotkeyActionKind.HoldCancelled)
            {
                await ReleaseHoldRecorderAsync(action.Ticket, cancel: action.Kind == HotkeyActionKind.HoldCancelled);
                return;
            }
            if (action.Kind == HotkeyActionKind.HoldPressed)
            {
                _pendingHoldTicket = action.Ticket;
                SetConfigurationEnabled(false);
            }
            var source = action.Kind == HotkeyActionKind.HoldPressed
                ? RecorderVadStartSource.Hold : RecorderVadStartSource.Toggle;
            await RunRecorderCommandAsync(source, action.Kind == HotkeyActionKind.HoldPressed ? action.Ticket : null);
        }
        catch (Exception error) { ShowError("Recording shortcut action failed", error); }
        finally { RequestRecorderPresentation(); }
    }

    private bool BindHoldRecorder(HotkeyHoldTicket ticket, RecorderSnapshot snapshot)
    {
        if (_hotkey?.BindRecorder(ticket, snapshot) != true) return false;
        _activeHoldTicket = ticket;
        return true;
    }

    private async Task ReleaseHoldRecorderAsync(HotkeyHoldTicket? ticket, bool cancel = false)
    {
        CancelPendingPreStart(ticket);
        if (ticket is not null && ReferenceEquals(ticket, _pendingHoldTicket)) _pendingHoldTicket = null;
        SetConfigurationEnabled(true);
        var recorderAction = _hotkey?.ReleaseRecorder(ticket, _sessions.Snapshot, cancel) ?? HoldRecorderAction.None;
        if (ticket is not null && ReferenceEquals(ticket, _activeHoldTicket)) _activeHoldTicket = null;
        if (recorderAction != HoldRecorderAction.None)
            _hotkey?.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.Unavailable);
        else
            RefreshRecorderActionAdmission();
        var task = recorderAction switch
        {
            HoldRecorderAction.Cancel => _sessions.CancelAsync(),
            HoldRecorderAction.Stop => _sessions.StopAsync(),
            _ => Task.CompletedTask
        };
        if (recorderAction == HoldRecorderAction.Cancel) _grammarInsertion.CancelActiveCapture("The hold recording was cancelled.");
        await task;
        if (!_terminal) RenderRecorder();
    }

    private void InvalidatePendingHold()
    {
        CancelPendingPreStart(_pendingHoldTicket);
        _hotkey?.InvalidateTicket(_pendingHoldTicket ?? _activeHoldTicket);
        _pendingHoldTicket = null;
        _activeHoldTicket = null;
    }

    private void DetachCompletedHoldTarget(RecorderSnapshot snapshot)
    {
        if (_hotkey?.RefreshRecorderTarget(snapshot) != true) return;
        _activeHoldTicket = null;
        _hotkey.AdvanceActionBoundary();
    }

    private void ReportShortcutError(string message)
    {
        if (!_terminal) ShortcutStatus.Text = message;
    }

    private async void ResidentInputLost(HotkeyInputLoss loss)
    {
        using var work = _lifetime.Enter();
        if (work is null) return;
        try
        {
            if (loss.Ticket is not null)
            {
                CancelPendingPreStart(loss.Ticket);
                if (ReferenceEquals(_pendingHoldTicket, loss.Ticket)) _pendingHoldTicket = null;
                if (ReferenceEquals(_activeHoldTicket, loss.Ticket)) _activeHoldTicket = null;
            }
            // Select and issue the action on this dispatcher before any await.
            // A lost hold cannot stop another attempt, manual capture or a retry.
            var action = loss.ActionFor(_sessions.Snapshot);
            if (action != HoldRecorderAction.None)
                _grammarInsertion.CancelActiveCapture("The recording shortcut became unavailable.");
            var settlement = action switch
            {
                HoldRecorderAction.Cancel => _sessions.CancelAsync(),
                HoldRecorderAction.Stop => _sessions.StopAsync(),
                _ => Task.CompletedTask
            };
            await settlement;
            if (!_terminal) { SetConfigurationEnabled(true); RenderRecorder(); }
        }
        catch (Exception error)
        {
            if (!_terminal) ShowError("The interrupted recording needs attention", error);
        }
    }

}
