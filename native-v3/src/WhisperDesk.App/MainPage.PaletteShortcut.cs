using Microsoft.UI.Xaml;
using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private PaletteShortcutSettings _committedPaletteShortcut = PaletteShortcutSettings.Default;
    private bool _paletteShortcutSaving;
    private bool _paletteShortcutInstalled;
    private HotkeyService? PaletteHotkey => _appSession.InputHost is { ShortcutsStopped: false } input ? input.PaletteService : null;
    private string? ActivePaletteShortcutLabel => PaletteHotkey is { ActiveRegistrationId: not null, CurrentSettings.Enabled: true } service
        ? service.CurrentSettings.Chord.Display : null;

    private async Task InitializePaletteShortcutAsync()
    {
        var saved = await _store.GetSettingsAsync(PaletteShortcutSettings.Keys);
        if (_terminal) return;
        var loaded = PaletteShortcutSettings.FromSettings(saved);
        _committedPaletteShortcut = loaded.Settings;
        ShowPaletteShortcutDraft();
        if (!loaded.IsValid && saved.GetValueOrDefault(PaletteShortcutSettings.ChordKey) is { } raw)
            PaletteShortcutChordBox.Text = raw;
        _paletteShortcutInstalled = _appSession.InputHost?.AttachPaletteCommands(new UiHotkeyTimer(),
            ((App)Application.Current).InvokePaletteShortcut, ReportPaletteShortcutError) == true;
        if (!_paletteShortcutInstalled) { ReportPaletteShortcutError("The palette shortcut handler is unavailable. Use Clipboard in the tray menu."); return; }
        if (!loaded.IsValid) { ReportPaletteShortcutError(loaded.Error!); return; }
        if (PaletteHotkey!.Activate(loaded.Settings.ToRecordingShortcut())) RenderPaletteShortcutStatus();
    }

    private void ShowPaletteShortcutDraft()
    {
        PaletteShortcutEnabledBox.IsChecked = _committedPaletteShortcut.Enabled;
        PaletteShortcutChordBox.Text = _committedPaletteShortcut.Chord.Display;
    }

    private void ReportPaletteShortcutError(string message)
    {
        if (!_terminal) PaletteShortcutStatusText.Text = message;
    }

    private void RenderPaletteShortcutStatus() => ReportPaletteShortcutError(
        ShortcutsPaused ? "Palette shortcut paused for this session. Clipboard remains available in the tray menu."
        : !_committedPaletteShortcut.Enabled ? "Palette shortcut is off. Clipboard remains available in the tray menu."
        : ActivePaletteShortcutLabel is { } chord ? $"{chord} opens the clipboard palette. Release the keys before typing or pressing Enter to copy."
        : "The palette shortcut is unavailable. Choose another combination or use the tray menu.");

    private void RefreshPaletteShortcutAdmission() => PaletteHotkey?.SetRecorderActionAdmission(
        PaletteAvailable && !_paletteShortcutSaving ? HotkeyRecorderActionAdmission.CanStart : HotkeyRecorderActionAdmission.Unavailable);

    private void RefreshPaletteShortcutControls()
    {
        if (PaletteShortcutEnabledBox is null) return;
        var enabled = !_terminal && _startupSucceeded && _paletteShortcutInstalled && !_paletteShortcutSaving &&
            !SettingsNavigationBlocked && ShortcutConfigurationAvailable();
        PaletteShortcutEnabledBox.IsEnabled = PaletteShortcutChordBox.IsEnabled = SavePaletteShortcutButton.IsEnabled = enabled;
        CapturePaletteHotkeyButton.IsEnabled = enabled;
    }

    private async void SavePaletteShortcut_Click(object sender, RoutedEventArgs e)
        => await SavePaletteShortcutAsync();

    private async Task SavePaletteShortcutAsync()
    {
        using var work = _lifetime.Enter();
        if (work is null || !_startupSucceeded || !_paletteShortcutInstalled || _paletteShortcutSaving ||
            SettingsNavigationBlocked || !ShortcutConfigurationAvailable() || PaletteHotkey is not { } service) return;
        if (!RecordingShortcutChord.TryParse(PaletteShortcutChordBox.Text, out var chord, out var error))
        {
            ReportPaletteShortcutError(error ?? "Choose a valid palette shortcut.");
            return;
        }
        if (!_recorderGate.Wait(0)) return;
        var draft = new PaletteShortcutSettings(PaletteShortcutEnabledBox.IsChecked == true, chord!);
        _paletteShortcutSaving = true;
        ReportPaletteShortcutError("Saving shortcut…");
        SetConfigurationEnabled(false);
        RefreshPaletteShortcutAdmission();
        try
        {
            var result = await service.SaveAsync(draft.ToRecordingShortcut(), async _ =>
            {
                await _settingsGate.WaitAsync();
                try { await _store.SetSettingsAsync(draft.ToSettings()); }
                finally { _settingsGate.Release(); }
            }, () => _terminal);
            if (_terminal) return;
            if (result.Saved)
            {
                _committedPaletteShortcut = draft;
                ShowPaletteShortcutDraft();
                RenderPaletteShortcutStatus();
                PaletteShortcutStatusText.Text = "Saved. " + PaletteShortcutStatusText.Text;
            }
            else ReportPaletteShortcutError(result.Error ?? "The shortcut could not be saved. The previous binding is kept.");
        }
        catch { ReportPaletteShortcutError("The palette shortcut could not be saved. Use the tray menu and try again."); }
        finally
        {
            _paletteShortcutSaving = false;
            ModelSetupPolicy.ReleaseRecorderGateAndRefresh(_recorderGate, SetModelControls);
            if (!_terminal) { SetConfigurationEnabled(true); RefreshPaletteShortcutAdmission(); }
        }
    }
}
