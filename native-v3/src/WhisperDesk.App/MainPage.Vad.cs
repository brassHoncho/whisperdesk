using Microsoft.UI.Xaml;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private readonly RecorderVadAppFlow _vadFlow = new();
    private bool _suppressVadEvents;
    private bool _vadDraftDirty;
    private string? _vadSettingsMessage;
    private Task<RecorderVadPreferenceSaveResult> _pendingVadSave = Task.FromResult(
        new RecorderVadPreferenceSaveResult(RecorderVadPreferenceSaveState.Blocked, RecorderVadOptions.Disabled));

    private async Task InitializeVadAsync()
    {
        var saved = await _store.GetSettingsAsync(RecorderVadSettings.Keys);
        if (_terminal) return;
        var loaded = _vadFlow.Load(saved);
        _vadSettingsMessage = loaded.IsValid ? null : loaded.Error;
        ShowVadDraft(loaded.Options);
        _vadDraftDirty = false;
        RenderVadStatus();
        if (!loaded.IsValid) ConfigWarning.Text = loaded.Error;
    }

    private void ShowVadDraft(RecorderVadOptions options)
    {
        _suppressVadEvents = true;
        try
        {
            VoiceDetectionBox.IsChecked = options.Enabled;
            VoiceAutoStopBox.IsChecked = options.AutoStop;
            VoicePauseMsBox.Text = options.TrailingSilenceMs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        finally { _suppressVadEvents = false; }
    }

    private void VadDraft_Changed(object sender, RoutedEventArgs e)
    {
        if (_terminal || _loading || _suppressVadEvents) return;
        var draft = RecorderVadAppFlow.CreateDraft(
            VoiceDetectionBox.IsChecked == true,
            VoiceAutoStopBox.IsChecked == true,
            VoicePauseMsBox.Text);
        _vadDraftDirty = draft.Options is null || draft.Options != _vadFlow.Effective;
        _vadSettingsMessage = null;
        RenderVadStatus();
        RefreshVadControls(SettableConfigurationAvailable());
    }

    private async void SaveVoiceSettings_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null) return;
        var draft = RecorderVadAppFlow.CreateDraft(
            VoiceDetectionBox.IsChecked == true,
            VoiceAutoStopBox.IsChecked == true,
            VoicePauseMsBox.Text);
        if (draft.Options is null)
        {
            _vadSettingsMessage = draft.Error;
            RenderVadStatus();
            return;
        }
        if (!VadConfigurationAvailable() || !_recorderGate.Wait(0))
        {
            _vadSettingsMessage = "Finish or cancel recording, retained audio, model work, data transfer, or another voice-settings save first.";
            RenderVadStatus();
            return;
        }

        SetConfigurationEnabled(false);
        try
        {
            var save = _vadFlow.SaveAsync(draft.Options, admissionAvailable: !_terminal, PersistVadAsync);
            _pendingVadSave = save;
            var result = await save;
            if (_terminal) return;
            if (result.State == RecorderVadPreferenceSaveState.Saved)
            {
                _vadDraftDirty = false;
                _vadSettingsMessage = "Voice settings saved.";
            }
            else if (result.State == RecorderVadPreferenceSaveState.Failed)
            {
                _vadSettingsMessage = "Voice settings could not be saved. Your previous settings remain active; your changes are still shown.";
            }
            else if (result.State == RecorderVadPreferenceSaveState.Blocked)
            {
                _vadSettingsMessage = "Voice settings are busy. Finish the current operation and try Save voice settings again.";
            }
            RenderVadStatus();
        }
        finally
        {
            ModelSetupPolicy.ReleaseRecorderGateAndRefresh(_recorderGate, SetModelControls);
            if (!_terminal) { SetConfigurationEnabled(true); ValidateConfiguration(); }
        }
    }

    private async Task PersistVadAsync(IReadOnlyDictionary<string, string> settings, CancellationToken token)
    {
        await _settingsGate.WaitAsync(token);
        try { await _store.SetSettingsAsync(settings, token); }
        finally { _settingsGate.Release(); }
    }

    private bool SettableConfigurationAvailable() => !_terminal && !_loading && _startupSucceeded &&
        !_dataBusy && !_modelBusy && !_preStartBusy && !_sessions.Snapshot.Busy && _audioPath is null &&
        _recorderGate.CurrentCount != 0 && _hotkey is not { HasActiveGesture: true };

    private bool VadConfigurationAvailable() => SettableConfigurationAvailable() && !_vadFlow.SavePending;

    private void RefreshVadControls(bool configurationEnabled)
    {
        if (_terminal || VoiceDetectionBox is null) return;
        var enabled = configurationEnabled && !_vadFlow.SavePending;
        VoiceDetectionBox.IsEnabled = VoiceAutoStopBox.IsEnabled = VoicePauseMsBox.IsEnabled = enabled;
        SaveVoiceSettingsButton.IsEnabled = enabled && _vadDraftDirty;
    }

    private void RenderVadStatus()
    {
        if (_terminal || VoiceDetectionStatusText is null) return;
        var effective = _vadFlow.Effective;
        var preference = effective.Enabled
            ? $"Effective preference: voice detection on; {(effective.AutoStop ? $"automatic stop after {effective.TrailingSilenceMs} ms" : "automatic stop off")}."
            : $"Effective preference: voice detection off; automatic stop {(effective.AutoStop ? "is saved for later" : "off")}.";
        var actual = DescribeActualVad(effective);
        var unsaved = _vadDraftDirty ? "Unsaved changes. " : string.Empty;
        var message = string.IsNullOrWhiteSpace(_vadSettingsMessage) ? string.Empty : _vadSettingsMessage + " ";
        VoiceDetectionStatusText.Text = message + unsaved + preference + " " + actual;
    }

    private string DescribeActualVad(RecorderVadOptions effective)
    {
        if (!effective.Enabled) return "Actual recorder: voice detection disabled.";
        var snapshot = _sessions.Snapshot;
        return snapshot.VadStatus switch
        {
            RecorderVadStatus.Initializing => "Actual recorder: voice detection preparing.",
            RecorderVadStatus.Active => "Actual recorder: voice detection active.",
            RecorderVadStatus.Unavailable => "Actual recorder: voice detection unavailable; manual stop remains available.",
            RecorderVadStatus.Degraded => "Actual recorder: voice detection degraded; manual stop remains available.",
            RecorderVadStatus.Complete => "Actual recorder: voice detection complete.",
            _ when _recorderComposition.VadAvailability.State == NativeVadAvailabilityState.Preparing =>
                "Actual recorder: voice detection preparing.",
            _ when _recorderComposition.VadAvailability.State == NativeVadAvailabilityState.StorageAttention =>
                "Actual recorder: voice detection degraded and private storage needs attention; manual stop remains available.",
            _ when !_vadEngineeringPreview =>
                "Actual recorder: voice detection unavailable in this build; manual stop remains available.",
            _ => "Actual recorder: voice detection is disabled until the next new recording."
        };
    }
}
