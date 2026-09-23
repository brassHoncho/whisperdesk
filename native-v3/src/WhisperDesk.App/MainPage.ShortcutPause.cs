using Microsoft.UI.Xaml;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    internal bool ShortcutsPaused => _appSession.ShortcutsPaused;

    internal void ExecuteShortcutPause(TrayCommand command)
    {
        if (!GetTrayState().Allows(command) || command is not (TrayCommand.PauseShortcuts or TrayCommand.ResumeShortcuts)) return;
        _appSession.ShortcutsPaused = command == TrayCommand.PauseShortcuts;
        // Publish intentional pause before changing external-admission generation,
        // so pending Right Ctrl evidence is not mistaken for an input fault.
        _rightCtrlAdapter?.SetStartsPaused(ShortcutsPaused);
        _hotkey?.SetStartsPaused(ShortcutsPaused);
        PaletteHotkey?.SetStartsPaused(ShortcutsPaused);
        if (ShortcutsPaused)
        {
            // Starting the recorder already claims audio ownership. Preserve it
            // and its exact hold release; cancel only the preceding preparation.
            if (_preStartBusy && _preStartFromShortcut && !_preStartCaptureStarted)
                CancelPendingPreStart();
            ((App)Application.Current).CancelPendingPaletteShortcut();
        }
        RenderShortcutPause();
        RenderShortcutStatus();
        RenderPaletteShortcutStatus();
        RenderRightCtrlStatus();
        RefreshRecorderActionAdmission();
    }

    private void RenderShortcutPause()
    {
        ShortcutPauseStatusText.Visibility = ShortcutsPaused ? Visibility.Visible : Visibility.Collapsed;
        ShortcutPauseStatusText.Text = "Keyboard starts are paused for this session. Active recording can still be stopped. Resume from the tray menu; saved key combinations stay reserved.";
    }
}
