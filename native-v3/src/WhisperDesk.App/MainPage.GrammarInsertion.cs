using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private readonly GrammarInsertionAppFlow _grammarInsertion;
    private readonly ObservableCollection<GrammarCustomWordRow> _grammarCustomWords = [];
    private bool _grammarControlsLoaded;
    private bool _grammarDraftDirty;

    private async Task InitializeGrammarInsertionAsync()
    {
        var saved = await _store.GetSettingsAsync(
            [GrammarSettingsCodec.EnabledKey, GrammarSettingsCodec.LevelKey, GrammarSettingsCodec.CustomWordsKey,
             DictationOutputSettings.Key, .. CleanupSettingsCodec.Keys]);
        if (_terminal) return;
        ShowOutputSettings(_grammarInsertion.LoadOutputSettings(saved));
        ShowCleanupSettings(_grammarInsertion.LoadCleanupSettings(saved));
        var loaded = _grammarInsertion.LoadSettings(saved, _vocabulary);
        ShowGrammarDraft(loaded);
        RenderGrammarStatus(loaded);
        await _grammarInsertion.InitializeAsync(_committedShortcut.Chord.VirtualKey);
        if (!_terminal)
        {
            RenderGrammarStatus();
            RenderOutputStatus();
        }
    }

    private void ShowGrammarDraft(GrammarSettingsLoadResult loaded)
    {
        _grammarControlsLoaded = false;
        try
        {
            GrammarEnabledBox.IsChecked = loaded.Settings.Enabled;
            GrammarLevelBox.SelectedIndex = loaded.Settings.Level == GrammarLevel.High ? 1 : 0;
            _grammarCustomWords.Clear();
            if (loaded.IsValid)
            {
                foreach (var value in loaded.Settings.CustomWords) _grammarCustomWords.Add(new(value));
            }
            else if (loaded.StoredValues.TryGetValue(GrammarSettingsCodec.CustomWordsKey, out var raw) && raw is not null)
            {
                _grammarCustomWords.Add(new(raw));
            }
            GrammarCustomWordsList.ItemsSource = _grammarCustomWords;
            _grammarDraftDirty = false;
        }
        finally { _grammarControlsLoaded = true; }
    }

    private async void SaveGrammarSettings_Click(object sender, RoutedEventArgs e)
    {
        using var work = _lifetime.Enter();
        if (work is null || !_grammarControlsLoaded || !GrammarConfigurationAvailable()) return;
        GrammarSettings draft;
        try
        {
            draft = new GrammarSettings(
                GrammarEnabledBox.IsChecked == true,
                GrammarLevelBox.SelectedIndex == 1 ? GrammarLevel.High : GrammarLevel.Medium,
                GrammarInsertionAppFlow.CopyRows(_grammarCustomWords.Select(static row => row.Value)));
        }
        catch (GrammarValidationException error)
        {
            GrammarSaveStatusText.Text = error.Message;
            return;
        }

        SetGrammarControlsEnabled(false);
        GrammarSaveStatusText.Text = "Saving grammar settings…";
        var result = await _grammarInsertion.SaveSettingsAsync(draft, async (values, token) =>
        {
            await _settingsGate.WaitAsync(token);
            try { await _store.SetSettingsAsync(values, token); }
            finally { _settingsGate.Release(); }
        });
        if (_terminal) return;
        if (result.State == GrammarAppSaveState.Saved) _grammarDraftDirty = false;
        GrammarSaveStatusText.Text = result.State switch
        {
            GrammarAppSaveState.Saved => "Grammar settings saved.",
            GrammarAppSaveState.Cancelled => "Grammar settings were not saved.",
            _ => result.Error ?? "Grammar settings could not be saved."
        };
        RenderGrammarStatus();
        SetGrammarControlsEnabled(GrammarConfigurationAvailable());
    }

    private void AddGrammarWord_Click(object sender, RoutedEventArgs e)
    {
        if (!_grammarControlsLoaded || !GrammarConfigurationAvailable()) return;
        _grammarCustomWords.Add(new(""));
        _grammarDraftDirty = true;
    }

    private void RemoveGrammarWord_Click(object sender, RoutedEventArgs e)
    {
        if (!_grammarControlsLoaded || !GrammarConfigurationAvailable() ||
            (sender as Button)?.DataContext is not GrammarCustomWordRow row) return;
        _grammarCustomWords.Remove(row);
        _grammarDraftDirty = true;
    }

    private void GrammarWord_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_grammarControlsLoaded && (sender as TextBox)?.DataContext is GrammarCustomWordRow row && sender is TextBox box)
        {
            row.Value = box.Text;
            _grammarDraftDirty = true;
        }
    }

    private Task ObserveGrammarVocabularyAsync(IReadOnlyList<VocabularyEntry> entries) =>
        _grammarInsertion.PublishVocabularyAsync(entries);

    private void GrammarDraft_Changed(object sender, RoutedEventArgs e)
    {
        if (_grammarControlsLoaded && !_terminal && !_dataBusy) _grammarDraftDirty = true;
    }

    private void GrammarDraft_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_grammarControlsLoaded && !_terminal && !_dataBusy) _grammarDraftDirty = true;
    }

    private void RenderGrammarStatus(GrammarSettingsLoadResult? loaded = null)
    {
        if (_terminal) return;
        var status = _grammarInsertion.Status;
        GrammarOperationStatusText.Text = $"{status.Label} — {status.Detail}";
        GrammarSaveStatusText.Text = loaded is not null && !_grammarInsertion.SettingsValid
            ? "Saved grammar settings or dictionary are invalid. Review the preserved values and choose Save grammar settings."
            : loaded?.Warning == GrammarSettingsWarning.UnknownLevel
                ? "The saved grammar level is unknown. Medium is selected; choose Save grammar settings to replace it."
                : GrammarSaveStatusText.Text;
        RefreshControlledInsertionControls();
    }

    private bool GrammarConfigurationAvailable() => !_terminal && _startupSucceeded && !_loading && !_dataBusy && !_modelBusy &&
        !_preStartBusy && !_sessions.Snapshot.Busy && _recorderGate.CurrentCount != 0 &&
        _hotkey is not { HasActiveGesture: true };

    private void SetGrammarControlsEnabled(bool enabled)
    {
        if (!_grammarControlsLoaded) return;
        enabled = enabled && GrammarConfigurationAvailable();
        GrammarEnabledBox.IsEnabled = GrammarLevelBox.IsEnabled = GrammarCustomWordsList.IsEnabled =
            AddGrammarWordButton.IsEnabled = SaveGrammarSettingsButton.IsEnabled = enabled;
    }

    private sealed class GrammarCustomWordRow(string value)
    {
        public string Value { get; set; } = value;
    }
}
