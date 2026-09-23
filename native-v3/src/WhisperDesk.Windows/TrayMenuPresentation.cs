namespace WhisperDesk.Windows;

public enum TrayCommand
{
    None = 0, StartRecording = 1, StopRecording = 2, Settings = 3, Exit = 4, Clipboard = 5,
    PauseShortcuts = 6, ResumeShortcuts = 7
}
public sealed record TrayMenuItem(TrayCommand Command, string Text, bool Enabled = true, bool Separator = false, bool Checked = false);
public sealed record TrayMenuState(TrayCommand RecordingCommand, bool RecordingEnabled,
    string? Shortcut = null, string? UnavailableReason = null, bool ClipboardEnabled = false,
    string? ClipboardShortcut = null, bool ShortcutsPaused = false, bool ShortcutPauseEnabled = false)
{
    public IReadOnlyList<TrayMenuItem> Items()
    {
        var command = RecordingCommand == TrayCommand.StopRecording ? TrayCommand.StopRecording : TrayCommand.StartRecording;
        var label = command == TrayCommand.StopRecording ? "Stop recording" : "Start recording";
        if (!string.IsNullOrWhiteSpace(Shortcut)) label += "\t" + Shortcut;
        var items = new List<TrayMenuItem> { new(command, label, RecordingEnabled) };
        if (!RecordingEnabled && !string.IsNullOrWhiteSpace(UnavailableReason))
        {
            var reason = UnavailableReason.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Replace("&", "&&");
            if (reason.Length > 100) reason = reason[..97] + "…";
            items.Add(new(TrayCommand.None, reason, false));
        }
        items.Add(new(TrayCommand.Clipboard, "Clipboard…" +
            (string.IsNullOrWhiteSpace(ClipboardShortcut) ? "" : "\t" + ClipboardShortcut), ClipboardEnabled));
        items.Add(new(TrayCommand.None, "", false, true));
        items.Add(new(ShortcutsPaused ? TrayCommand.ResumeShortcuts : TrayCommand.PauseShortcuts,
            "Pause keyboard shortcuts", ShortcutPauseEnabled, Checked: ShortcutsPaused));
        items.Add(new(TrayCommand.Settings, "Settings…"));
        items.Add(new(TrayCommand.None, "", false, true));
        items.Add(new(TrayCommand.Exit, "Exit WhisperDesk"));
        return items.AsReadOnly();
    }

    public bool Allows(TrayCommand command) => command switch
    {
        TrayCommand.StartRecording or TrayCommand.StopRecording => RecordingEnabled && RecordingCommand == command,
        TrayCommand.Settings or TrayCommand.Exit => true,
        TrayCommand.Clipboard => ClipboardEnabled,
        TrayCommand.PauseShortcuts => ShortcutPauseEnabled && !ShortcutsPaused,
        TrayCommand.ResumeShortcuts => ShortcutPauseEnabled && ShortcutsPaused,
        _ => false
    };
}

public interface ITrayNative
{
    uint RegisterTaskbarCreatedMessage();
    nint LoadIcon(string path);
    bool DestroyIcon(nint icon);
    bool AddIcon(nint hwnd, uint iconId, uint callbackMessage, nint icon);
    bool SetIconVersion4(nint hwnd, uint iconId);
    bool DeleteIcon(nint hwnd, uint iconId);
    void ReturnFocus(nint hwnd, uint iconId);
    TrayCommand ShowMenu(nint hwnd, uint iconId, IReadOnlyList<TrayMenuItem> items, int x, int y);
}
