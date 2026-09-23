using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private CleanupRulesDraft? _cleanupDraft;
    private CleanupSettingsLoadResult? _savedCleanupSettings;
    private readonly ObservableCollection<CleanupEditorRow> _cleanupRows = [];
    private bool _cleanupControlsLoaded;
    private bool _cleanupSaving;
    private bool _cleanupResetPending;
    private bool _cleanupDraftDirty;

    private void ShowCleanupSettings(CleanupSettingsLoadResult loaded)
    {
        _cleanupControlsLoaded = false;
        _savedCleanupSettings = loaded;
        _cleanupDraft = loaded.IsValid ? CleanupRulesDraft.FromLoaded(loaded) : null;
        _cleanupRows.Clear();
        if (_cleanupDraft is not null)
            foreach (var row in _cleanupDraft.Rows) _cleanupRows.Add(new(row));
        CleanupRulesList.ItemsSource = _cleanupRows;
        _cleanupResetPending = false;
        _cleanupDraftDirty = false;
        CleanupEnabledBox.IsChecked = loaded.Settings.Enabled;
        SmartSpacingEnabledBox.IsChecked = loaded.Settings.SmartSpacingEnabled;
        CleanupSaveStatusText.Text = loaded.IsValid
            ? $"Saved preferences loaded. App rules preserved: {loaded.Settings.DisabledApps.Count} exclusions, {loaded.Settings.PerAppInstructions.Count} edit instructions."
            : "Saved cleanup preferences are invalid. Cleanup and smart spacing are off. Your saved values are preserved; choose Restore defaults and then Save to replace them.";
        _cleanupControlsLoaded = true;
    }

    private void CleanupDraft_Changed(object sender, RoutedEventArgs e)
    {
        if (_cleanupControlsLoaded && !_cleanupSaving && _cleanupDraft is not null)
        {
            _cleanupDraftDirty = true;
            CleanupSaveStatusText.Text = _cleanupResetPending
                ? "Unsaved changes after Restore defaults. Save will replace the saved app rules with this draft."
                : "Unsaved cleanup changes. Choose Save to apply them to future recordings.";
        }
    }

    private void ResetCleanupDraft_Click(object sender, RoutedEventArgs e)
    {
        if (!_cleanupControlsLoaded || _cleanupSaving || !CleanupConfigurationAvailable()) return;
        _cleanupDraft = CleanupRulesDraft.Defaults();
        _cleanupResetPending = true;
        _cleanupDraftDirty = true;
        _cleanupControlsLoaded = false;
        _cleanupRows.Clear();
        CleanupEnabledBox.IsChecked = true;
        SmartSpacingEnabledBox.IsChecked = true;
        _cleanupControlsLoaded = true;
        CleanupSaveStatusText.Text = "Defaults are ready. Save will enable cleanup and spacing and remove all saved app-specific cleanup rules. Nothing has changed yet.";
        SetCleanupControlsEnabled(true);
    }

    private async void SaveCleanupSettings_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || !_cleanupControlsLoaded || _cleanupSaving || _cleanupDraft is null ||
            !CleanupConfigurationAvailable() || !await _recorderGate.WaitAsync(0)) return;
        _cleanupSaving = true;
        try
        {
            // The recorder reservation prevents capture, import and another save
            // from admitting a new operation before this publication settles.
            SetConfigurationEnabled(false);
            ValidateConfiguration();
            RefreshReciprocalAdmissionControls();
            if (_cleanupRows.Any(row => !row.Disabled && !row.HasInstruction))
            {
                CleanupSaveStatusText.Text = "Each app rule needs an exclusion or a stored instruction. Remove unused rows before saving.";
                return;
            }
            var draft = CleanupRulesDraft.FromRows(_cleanupRows.Select(row =>
                new CleanupRuleRow(row.ProcessBasename, row.Disabled, row.HasInstruction ? row.Instruction : null)))
                .Build(CleanupEnabledBox.IsChecked == true,
                SmartSpacingEnabledBox.IsChecked == true);
            if (!draft.IsValid)
            {
                CleanupSaveStatusText.Text = draft.Error switch
                {
                    CleanupSettingsLoadError.DuplicateSelector => "Use each executable only once. Names are matched without case or surrounding spaces.",
                    CleanupSettingsLoadError.InvalidSelector => "Enter an executable name such as notes.exe, without a folder path.",
                    CleanupSettingsLoadError.InvalidInstruction => "An instruction is invalid or too long. Use at most 4,096 characters per instruction.",
                    CleanupSettingsLoadError.TooLarge => "The app rules are too large. Use at most 64 applications and shorten long instructions.",
                    _ => "Review the app rules before saving. Your saved preferences have not changed."
                };
                return;
            }
            CleanupSaveStatusText.Text = "Saving cleanup preferences…";
            var raw = draft.CanonicalValues.ToDictionary(static item => item.Key,
                static item => (string?)item.Value, StringComparer.Ordinal);
            var result = await _grammarInsertion.SaveCleanupSettingsAsync(raw, async (values, token) =>
            {
                await _settingsGate.WaitAsync(token);
                try { await _store.SetSettingsAsync(values, token); }
                finally { _settingsGate.Release(); }
            });
            if (_terminal) return;
            if (result.State == CleanupAppSaveState.Saved)
            {
                ShowCleanupSettings(result.Effective);
                CleanupSaveStatusText.Text = "Cleanup preferences saved for future recordings. Your output choice is unchanged.";
            }
            else CleanupSaveStatusText.Text = result.State == CleanupAppSaveState.Cancelled
                ? "The save did not finish. Your draft is retained."
                : result.Error ?? "Cleanup preferences could not be saved. Your draft is retained.";
        }
        catch
        {
            if (!_terminal) CleanupSaveStatusText.Text = "Cleanup preferences could not be saved. Your draft is retained.";
        }
        finally
        {
            _cleanupSaving = false;
            _recorderGate.Release();
            if (!_terminal)
            {
                SetConfigurationEnabled(true);
                ValidateConfiguration();
                RefreshReciprocalAdmissionControls();
            }
        }
    }

    private bool CleanupConfigurationAvailable() => GrammarConfigurationAvailable() &&
        !_retentionReviewBusy && ExistingOperationModalAdmissionAvailable();

    private void SetCleanupControlsEnabled(bool enabled)
    {
        if (!_cleanupControlsLoaded) return;
        enabled = enabled && !_cleanupSaving && CleanupConfigurationAvailable();
        ResetCleanupDraftButton.IsEnabled = enabled;
        DiscardCleanupDraftButton.IsEnabled = enabled;
        CleanupEnabledBox.IsEnabled = SmartSpacingEnabledBox.IsEnabled =
            CleanupRulesList.IsEnabled = SaveCleanupSettingsButton.IsEnabled = enabled && _cleanupDraft is not null;
        AddCleanupRuleButton.IsEnabled = enabled && _cleanupDraft is not null && _cleanupRows.Count < 64;
    }

    private void AddCleanupRule_Click(object sender, RoutedEventArgs e)
    {
        if (!_cleanupControlsLoaded || _cleanupSaving || _cleanupDraft is null ||
            !CleanupConfigurationAvailable() || _cleanupRows.Count >= 64) return;
        _cleanupRows.Add(new(new CleanupRuleRow("", true)));
        CleanupDraft_Changed(sender, e);
        SetCleanupControlsEnabled(true);
    }

    private void RemoveCleanupRule_Click(object sender, RoutedEventArgs e)
    {
        if (!_cleanupControlsLoaded || _cleanupSaving || !CleanupConfigurationAvailable() ||
            (sender as Button)?.DataContext is not CleanupEditorRow row) return;
        _cleanupRows.Remove(row);
        CleanupDraft_Changed(sender, e);
        SetCleanupControlsEnabled(true);
    }

    private void CleanupRuleText_Changed(object sender, TextChangedEventArgs e) => CleanupDraft_Changed(sender, e);

    private void DiscardCleanupDraft_Click(object sender, RoutedEventArgs e)
    {
        if (!_cleanupControlsLoaded || _cleanupSaving || !CleanupConfigurationAvailable() || _savedCleanupSettings is null) return;
        ShowCleanupSettings(_savedCleanupSettings);
        SetCleanupControlsEnabled(true);
    }

    private bool HasUnsavedCleanupChanges()
    {
        if (!_cleanupDraftDirty) return false;
        if (_cleanupResetPending || _savedCleanupSettings is not { IsValid: true } ||
            _cleanupRows.Any(row => !row.Disabled && !row.HasInstruction)) return true;
        var draft = CleanupRulesDraft.FromRows(_cleanupRows.Select(row => new CleanupRuleRow(
            row.ProcessBasename, row.Disabled, row.HasInstruction ? row.Instruction : null)))
            .Build(CleanupEnabledBox.IsChecked == true, SmartSpacingEnabledBox.IsChecked == true);
        return !draft.IsValid || draft.CanonicalValues.Any(item =>
            _savedCleanupSettings.CanonicalValues.GetValueOrDefault(item.Key) != item.Value);
    }

    private sealed class CleanupEditorRow(CleanupRuleRow row)
    {
        public string ProcessBasename { get; set; } = row.ProcessBasename;
        public bool Disabled { get; set; } = row.Disabled;
        public bool HasInstruction { get; set; } = row.Instruction is not null;
        public string Instruction { get; set; } = row.Instruction ?? "";
    }
}
