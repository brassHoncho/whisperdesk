namespace WhisperDesk.Core;

public enum FirstDictationInitialDestination
{
    None,
    Dictate,
    GetStarted,
}

public enum FirstDictationAction
{
    Models,
    MicrophoneSettings,
    Shortcuts,
    RuntimeSettings,
    Dictate,
    ExternalTextField,
    History,
    Output,
}

public sealed record FirstDictationInitialNavigationInput(
    bool StartupSucceeded,
    bool Loading,
    bool Terminal,
    bool HasExistingSelection,
    bool RuntimeUnconfigured);

public sealed record FirstDictationGuideInput(
    bool FreshSetup,
    bool ConfigurationChecked,
    bool OptionalPreviewModelReady,
    bool BuiltinPackageAvailable,
    bool MicrophoneSelected,
    SessionState RecorderState,
    bool RecorderHasRetainedAudio,
    bool RecorderCanRetry,
    bool SessionSucceeded,
    bool EffectiveShortcutReady = false,
    bool ExternalTextFieldReady = false,
    bool UsesCustomRuntime = false,
    bool AutomaticOutputReady = false,
    bool ManualCopySelected = false);

public sealed record FirstDictationGuidePresentation(
    string SetupCopy,
    string SetupStatus,
    string MicrophoneStatus,
    string DictationStatus,
    FirstDictationAction PrimaryAction,
    string PrimaryActionLabel,
    bool ShowFreshModelAction,
    bool ShowCustomSettingsAction);

public static class FirstDictationGuide
{
    public static FirstDictationInitialDestination ChooseInitialDestination(
        FirstDictationInitialNavigationInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.StartupSucceeded || input.Loading || input.Terminal || input.HasExistingSelection)
            return FirstDictationInitialDestination.None;
        return input.RuntimeUnconfigured
            ? FirstDictationInitialDestination.GetStarted
            : FirstDictationInitialDestination.Dictate;
    }

    public static FirstDictationGuidePresentation Build(FirstDictationGuideInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var setupCopy = input.FreshSetup
            ? "Use the available local model, choose a microphone, save the effective recording shortcut, then try one sentence in another app."
            : "Your saved choices are preserved. Finish any missing setup step below before trying a sentence in another app.";
        var setupStatus = SetupStatus(input);
        var microphoneStatus = input.MicrophoneSelected
            ? "Microphone selected; access not tested. Windows checks access when recording starts."
            : "No microphone selected. Choose one on Audio.";

        var (dictationStatus, action, label) = NextStep(input);
        return new(
            setupCopy,
            setupStatus,
            microphoneStatus,
            dictationStatus,
            action,
            label,
            ShowFreshModelAction: input.FreshSetup,
            ShowCustomSettingsAction: input.UsesCustomRuntime && !input.ConfigurationChecked);
    }

    public static bool IsSuccessfulLocalRecording(RecorderSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.State == SessionState.Completed &&
            snapshot.HistorySaved &&
            snapshot.RecordingId is not null &&
            !string.IsNullOrWhiteSpace(snapshot.FinalText);
    }

    private static string SetupStatus(FirstDictationGuideInput input)
    {
        if (!input.ConfigurationChecked)
            return input.UsesCustomRuntime
                ? "Custom speech settings need review before recording."
                : !input.OptionalPreviewModelReady || !input.BuiltinPackageAvailable
                    ? "The local speech model or components need repair."
                    : "The local speech model and components are ready to check with a recording.";

        if (input.UsesCustomRuntime)
            return "Custom speech settings are saved. Microphone access is checked when recording starts.";
        return input.OptionalPreviewModelReady && input.BuiltinPackageAvailable
            ? "Local speech model and components are ready. Microphone access is checked when recording starts."
            : "Local speech setup needs repair before recording.";
    }

    private static (string Status, FirstDictationAction Action, string Label) NextStep(FirstDictationGuideInput input)
    {
        if (input.RecorderState is SessionState.Starting or SessionState.Recording or SessionState.Transcribing or SessionState.Cancelling)
            return ("A local recording is active. Continue on Audio.", FirstDictationAction.Dictate, "Open Audio");
        if (input.RecorderHasRetainedAudio || input.RecorderCanRetry)
            return ("Recording needs attention. Review recovery in History & recovery.",
                FirstDictationAction.History, "Review recovery");
        if (input.RecorderState == SessionState.Error)
            return ("Recording setup needs attention. Review Audio before trying again.",
                FirstDictationAction.Dictate, "Open Audio");
        if (input.FreshSetup)
            return ("Choose Set up dictation to finish speech model setup, then continue.",
                FirstDictationAction.Models, "Set up dictation");
        if (!input.ConfigurationChecked)
        {
            if (input.UsesCustomRuntime)
                return ("Your custom speech settings need attention before the first dictation.",
                    FirstDictationAction.RuntimeSettings, "Review advanced settings");
            if (!input.OptionalPreviewModelReady || !input.BuiltinPackageAvailable)
                return ("The built-in speech model or components need attention before recording.",
                    FirstDictationAction.Models, "Repair speech setup");
            return ("Check your microphone before recording.",
                FirstDictationAction.MicrophoneSettings, "Choose microphone");
        }
        if (!input.MicrophoneSelected)
            return ("Choose a microphone before recording.",
                FirstDictationAction.MicrophoneSettings, "Choose microphone");
        if (!input.EffectiveShortcutReady)
            return ("Save an effective recording shortcut. Its current binding and hold/toggle behavior are shown in Shortcuts.",
                FirstDictationAction.Shortcuts, "Set recording shortcut");
        if (!input.AutomaticOutputReady)
            return (input.ManualCopySelected
                    ? "Automatic first-dictation setup needs Output set to Insert automatically. Your Save for Copy choice is preserved."
                    : "Automatic first-dictation setup needs a recognized, available Output choice.",
                FirstDictationAction.Output, "Set automatic output");
        if (!input.ExternalTextFieldReady)
            return ("Focus a text field in the app you use, then use the saved shortcut and speak one sentence.",
                FirstDictationAction.ExternalTextField, "Try a sentence in a text field");
        return ("Ready. Return to your app and use the saved shortcut for everyday dictation.",
            FirstDictationAction.ExternalTextField, "Return to your app");
    }
}
