using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private DictationOutputSettingsLoad? _savedOutputSettings;
    private bool _outputControlsLoaded;
    private bool _outputSaving;
    private bool _outputDraftDirty;

    private void ShowOutputSettings(DictationOutputSettingsLoad loaded)
    {
        _outputControlsLoaded = false;
        _savedOutputSettings = loaded;
        DictationOutputModeBox.SelectedIndex = (int)loaded.Settings.Mode;
        DictationOutputControls.Visibility = _insertionEngineeringPreview ? Visibility.Collapsed : Visibility.Visible;
        _outputDraftDirty = false;
        _outputControlsLoaded = true;
        RenderOutputStatus();
    }

    private void RenderOutputStatus()
    {
        if (_terminal || _savedOutputSettings is not { } saved) return;
        DictationOutputStatusText.Text = !saved.Recognized
            ? "The saved output choice is not recognized. Text is kept for Copy; the saved value is preserved until you save a new choice."
            : saved.Settings.Mode == DictationOutputMode.SaveForCopy
                ? "Saved: Save for Copy. The insertion helper is not active."
                : _grammarInsertion.OutputInsertionReady
                    ? "Saved: Insert automatically. Ready for your next recording shortcut. History and Copy keep the original text."
                    : "Saved: Insert automatically. Insertion is unavailable in this build or could not start. Your text remains available for Copy.";
    }

    private bool OutputConfigurationAvailable() => !_insertionEngineeringPreview && !_outputSaving &&
        CleanupConfigurationAvailable();

    private void SetOutputControlsEnabled(bool enabled)
    {
        if (!_outputControlsLoaded) return;
        enabled = enabled && OutputConfigurationAvailable();
        DictationOutputModeBox.IsEnabled = SaveDictationOutputButton.IsEnabled = enabled;
        DiscardDictationOutputButton.IsEnabled = enabled && _outputDraftDirty;
    }

    private void DictationOutputMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_outputControlsLoaded || _outputSaving) return;
        _outputDraftDirty = true;
        DictationOutputStatusText.Text = "Unsaved output choice. Save to apply it to future recordings.";
        SetOutputControlsEnabled(true);
    }

    private void DiscardDictationOutput_Click(object sender, RoutedEventArgs e)
    {
        if (!OutputConfigurationAvailable() || _savedOutputSettings is not { } saved) return;
        ShowOutputSettings(saved);
        SetOutputControlsEnabled(true);
    }

    private async void SaveDictationOutput_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || !_outputControlsLoaded || !OutputConfigurationAvailable() ||
            DictationOutputModeBox.SelectedIndex is < 0 or > 1 || !await _recorderGate.WaitAsync(0)) return;
        var draft = new DictationOutputSettings((DictationOutputMode)DictationOutputModeBox.SelectedIndex);
        var persisted = false;
        _outputSaving = true;
        try
        {
            SetConfigurationEnabled(false);
            ValidateConfiguration();
            RefreshReciprocalAdmissionControls();
            DictationOutputStatusText.Text = "Saving output choice…";
            var values = draft.ToSettings();
            await _settingsGate.WaitAsync();
            try { await _store.SetSettingsAsync(values); }
            finally { _settingsGate.Release(); }
            persisted = true;
            var raw = values.ToDictionary(static item => item.Key, static item => (string?)item.Value, StringComparer.Ordinal);
            _savedOutputSettings = DictationOutputSettings.FromSettings(raw);
            _outputDraftDirty = false;
            // Keep the recorder reservation until saved state and helper ownership
            // agree. Publication also defensively cancels any old insertion ticket.
            var result = await _grammarInsertion.PublishCommittedOutputSettingsAsync(raw,
                _committedShortcut.Chord.VirtualKey);
            if (_terminal) return;
            RenderOutputStatus();
            if (!result.IsReconciled)
                DictationOutputStatusText.Text = "Output choice saved, but its runtime could not settle. Restart WhisperDesk before using automatic insertion. Text is kept for Copy.";
            RenderGrammarStatus();
        }
        catch
        {
            if (!_terminal) DictationOutputStatusText.Text = persisted
                ? "Output choice saved, but it could not be applied. Restart WhisperDesk before using automatic insertion."
                : "Output choice could not be saved. Your previous choice remains in use.";
        }
        finally
        {
            _outputSaving = false;
            _recorderGate.Release();
            if (!_terminal)
            {
                SetConfigurationEnabled(true);
                ValidateConfiguration();
                RefreshReciprocalAdmissionControls();
            }
        }
    }
}
