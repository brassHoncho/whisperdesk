using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WhisperDesk.Core;

namespace WhisperDesk_App;

public sealed partial class MainPage
{
    private bool _startupNavigationRequested;

    private void Nav_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (!_startupComplete) _startupNavigationRequested = true;
    }

    private NativeStartupResult DescribeStartup()
    {
        if (!_startupSucceeded || _runtimeDraft is null)
            return new(false, false, "Startup could not finish. Review the error in Settings and restart WhisperDesk.");
        if (AppMessage.IsOpen && AppMessage.Severity == InfoBarSeverity.Error)
            return new(true, false, AppMessage.Message);
        if (_runtimeDraft.HasPendingChanges)
            return new(true, false, "Settings have not finished saving. Review your configuration before recording.");
        if (RuntimeSetupPolicy.IsUnconfigured(_runtimeDraft.Raw))
            return new(true, true, Destination: "get-started");
        if (!_grammarInsertion.AutomaticOutputReadyForShortcut)
            return new(true, false, "Automatic paste is unavailable. Choose and save an output method before recording.", "output");
        if (_recordingReadiness?.CanRecord != true)
            return new(true, false, _recordingReadiness?.Detail ?? "Review the microphone and speech model settings.");
        if (_shortcutStartupError is not null)
            return new(true, false, _shortcutStartupError);
        if (_rightCtrlInvalidPreference || _rightCtrlSettingsUnavailable ||
            (_committedRightCtrlEnabled && !RightCtrlRuntimeHealthy()))
            return new(true, false, RightCtrlStatusText.Text);
        if (_vadSettingsMessage is not null) return new(true, false, _vadSettingsMessage);
        if (!_grammarInsertion.SettingsValid || _savedCleanupSettings?.IsValid != true)
            return new(true, false, "Saved grammar or cleanup preferences need review. The saved values were kept.");
        // Unsupported engineering-only grammar/insertion is a passive status in
        // ordinary builds. Its absence must not open Settings on every launch.
        return new(true, false);
    }

    internal void PresentStartup(NativeStartupResult result)
    {
        if (_terminal) return;
        // Only navigate when the surface has actually been requested/shown.
        if (_traySettingsRequested) OpenTraySettings();
        else if (!_startupNavigationRequested) SelectExistingNavigationItem(result.Destination);
        if (result.Attention is not null && (!AppMessage.IsOpen || AppMessage.Severity != InfoBarSeverity.Error))
        {
            AppMessage.Title = "Startup needs attention";
            AppMessage.Message = result.Attention;
            AppMessage.Severity = InfoBarSeverity.Warning;
            AppMessage.IsOpen = true;
        }
    }
}
