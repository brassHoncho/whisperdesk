using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;
using Windows.UI.Core;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private async void CaptureHotkey_Click(object sender, RoutedEventArgs e) => await CaptureShortcutAsync(false);
    private async void CapturePaletteHotkey_Click(object sender, RoutedEventArgs e) => await CaptureShortcutAsync(true);

    private async Task CaptureShortcutAsync(bool palette)
    {
        using var work = _lifetime.Enter();
        if (work is null || !ShortcutConfigurationAvailable() || !ExistingOperationModalAdmissionAvailable() ||
            (palette && (!_paletteShortcutInstalled || _paletteShortcutSaving)) || !_recorderGate.Wait(0)) return;
        var recordingService = _hotkey;
        var paletteService = PaletteHotkey;
        var rightCtrl = _rightCtrlAdapter;
        RecordingShortcutChord? chosen = null;
        var accepted = false;
        var keys = new TextBox
        {
            Header = "Press your new shortcut", IsReadOnly = true,
            PlaceholderText = "Press a function key such as F9, or hold Ctrl or Alt and press another key", MinWidth = 320
        };
        var help = new TextBlock
        {
            Text = "Keyboard recording and palette starts are paused while assigning. Press Escape to cancel.",
            TextWrapping = TextWrapping.Wrap
        };
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(keys);
        content.Children.Add(help);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = palette ? "Change palette shortcut" : "Change recording shortcut",
            Content = content, PrimaryButtonText = "Save shortcut", CloseButtonText = "Cancel",
            IsPrimaryButtonEnabled = false, DefaultButton = ContentDialogButton.None
        };
        void Capture(RecordingShortcutChord chord)
        {
            if (_terminal || !ReferenceEquals(_ownedDialog, dialog) || keys.FocusState == FocusState.Unfocused) return;
            chosen = chord;
            keys.Text = chord.Display;
            help.Text = "Release the keys, then choose Save shortcut. Your saved shortcut only changes after saving succeeds.";
            dialog.IsPrimaryButtonEnabled = true;
        }
        keys.KeyDown += (_, args) =>
        {
            if (args.Key is VirtualKey.Escape or VirtualKey.Tab) return;
            args.Handled = true;
            if (args.KeyStatus.WasKeyDown) return;
            if (args.Key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl)
            {
                help.Text = "Right Ctrl alone is available below. Recording shortcuts use Ctrl or Alt with another key.";
                return;
            }
            if (args.Key is VirtualKey.Menu or VirtualKey.Shift or VirtualKey.LeftMenu or VirtualKey.RightMenu
                or VirtualKey.LeftShift or VirtualKey.RightShift) return;
            static bool Down(VirtualKey key) => (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;
            var modifiers = (Down(VirtualKey.Control) ? RecordingShortcutModifiers.Control : 0)
                | (Down(VirtualKey.Menu) ? RecordingShortcutModifiers.Alt : 0)
                | (Down(VirtualKey.Shift) ? RecordingShortcutModifiers.Shift : 0);
            if (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows))
            {
                chosen = null;
                keys.Text = "";
                help.Text = "Choose a shortcut with Ctrl or Alt, without the Windows key.";
                dialog.IsPrimaryButtonEnabled = false;
            }
            else if (RecordingShortcutChord.TryFromKey(modifiers, (int)args.Key, out var chord, out var error)) Capture(chord!);
            else
            {
                chosen = null;
                keys.Text = "";
                help.Text = error ?? "Choose a supported shortcut.";
                dialog.IsPrimaryButtonEnabled = false;
            }
        };
        dialog.Opened += (_, _) => keys.Focus(FocusState.Programmatic);
        try
        {
            SetConfigurationEnabled(false);
            rightCtrl?.SetStartsPaused(true);
            recordingService?.SetStartsPaused(true);
            paletteService?.SetStartsPaused(true);
            recordingService?.SetShortcutCapture(Capture);
            paletteService?.SetShortcutCapture(Capture);
            accepted = await ShowOwnedDialogAsync(dialog) == ContentDialogResult.Primary && chosen is not null && !_terminal;
        }
        catch (Exception error) { if (!_terminal) ShowError("Shortcut assignment unavailable", error); }
        finally
        {
            recordingService?.SetShortcutCapture(null);
            paletteService?.SetShortcutCapture(null);
            rightCtrl?.SetStartsPaused(ShortcutsPaused);
            recordingService?.SetStartsPaused(ShortcutsPaused);
            paletteService?.SetStartsPaused(ShortcutsPaused);
            ModelSetupPolicy.ReleaseRecorderGateAndRefresh(_recorderGate, SetModelControls);
            if (!_terminal) { SetConfigurationEnabled(true); RefreshRecorderActionAdmission(); }
        }
        if (!accepted) return;
        if (palette)
        {
            PaletteShortcutChordBox.Text = chosen!.Display;
            await SavePaletteShortcutAsync();
        }
        else
        {
            HotkeyChordBox.Text = chosen!.Display;
            await SaveRecordingShortcutAsync();
        }
    }
}
