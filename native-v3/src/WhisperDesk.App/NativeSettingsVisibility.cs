namespace WhisperDesk_App;

internal sealed record SettingsHideState(bool Closing, bool StartupComplete, bool TrayAvailable,
    string? VisibleOperation = null);

/// <summary>Settings visibility never owns recorder or application teardown.</summary>
internal sealed class NativeSettingsVisibility(Action hide, Action show, Action<string> attention)
{
    internal bool TryHide(SettingsHideState state)
    {
        var reason = state.Closing ? "WhisperDesk is closing. Wait for cleanup to finish."
            : !state.StartupComplete ? "Settings stays open until startup has finished."
            : !state.TrayAvailable ? "Tray access is unavailable. Keep Settings open, or choose Exit WhisperDesk."
            : state.VisibleOperation;
        if (reason is not null)
        {
            show();
            attention(reason);
            return false;
        }
        try { hide(); return true; }
        catch (Exception)
        {
            show();
            attention("Settings could not be hidden. You can keep using this window or choose Exit WhisperDesk.");
            return false;
        }
    }
}
