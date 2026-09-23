namespace WhisperDesk.Core;

public enum DictationSetupAction { None, DownloadModel, FinishSetup, CheckComponents, ChooseMicrophone, RefreshMicrophones, ReviewSettings, ReviewRecovery, ReuseModel, OpenMicrophoneSettings }

public sealed record DictationReadinessInput
{
    public bool StartupSucceeded { get; init; }
    public bool Loading { get; init; }
    public bool Terminal { get; init; }
    public SessionState State { get; init; }
    public bool Busy { get; init; }
    public bool HasRetainedAudio { get; init; }
    public bool RecorderAvailable { get; init; }
    public bool ModelBusy { get; init; }
    public string? ModelActivity { get; init; }
    public bool DataBusy { get; init; }
    public string? OtherOperation { get; init; }
    public bool FreshSetup { get; init; }
    public bool CatalogModelReady { get; init; }
    public bool CatalogModelConflict { get; init; }
    public bool ExistingModelFound { get; init; }
    public bool BuiltinRuntimeAvailable { get; init; }
    public bool UsesBuiltinRuntime { get; init; }
    public string? ConfigurationError { get; init; }
    public bool MicrophoneSelected { get; init; }
    public bool HasMicrophones { get; init; }
    public bool SavedMicrophoneMissing { get; init; }
    public bool MicrophoneCheckFailed { get; init; }
    public bool MicrophoneAccessDenied { get; init; }
    public bool HasFinalText { get; init; }
    public bool HistorySaved { get; init; }
    public string? SessionMessage { get; init; }
}

public sealed record DictationReadinessPresentation(string Heading, string Detail, bool CanRecord,
    string RecordLabel, DictationSetupAction Action = DictationSetupAction.None, string ActionLabel = "");

/// <summary>One explanation and next action for every recorder availability decision.</summary>
public static class DictationReadiness
{
    public static DictationReadinessPresentation Build(DictationReadinessInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Terminal) return Blocked("Closing WhisperDesk", "Recording is unavailable while the app closes.");
        if (input.State == SessionState.Recording) return new("Recording", "Speak now. Stop recording when you are finished.", true, "Stop recording");
        if (input.Loading) return Blocked("Checking your setup…", "Checking local speech files and available microphones.");
        if (!input.StartupSucceeded) return Blocked("Startup needs attention", "Review the startup message before recording.", DictationSetupAction.ReviewSettings, "Review settings");
        if (!string.IsNullOrWhiteSpace(input.OtherOperation)) return Blocked("Please wait", input.OtherOperation);
        if (input.DataBusy) return Blocked("Your data is being updated", "Finish the current data operation before recording.");
        if (input.ModelBusy) return Blocked("Preparing local speech", TextOr(input.ModelActivity, "Checking local speech files. Recording will be available when this finishes."));
        if (input.State == SessionState.Transcribing) return Blocked("Turning speech into text…", "Your words are being prepared for the text field you started from.");
        if (input.State == SessionState.Starting) return Blocked("Starting your microphone…", "Windows checks microphone access when recording starts.");
        if (input.State == SessionState.Cancelling) return Blocked("Stopping…", "Wait for the recording to finish stopping.");
        if (input.Busy) return Blocked("Recording is busy", "Wait for the current recording operation to finish.");
        if (input.HasRetainedAudio) return Blocked("Recording could not finish",
            "WhisperDesk could not safely finish the last attempt. Restart the app to try again; your audio is kept.",
            DictationSetupAction.ReviewSettings, "Open settings");
        if (!input.RecorderAvailable) return Blocked("Recording is temporarily unavailable", "Finish or close the current operation before recording.");
        if (input.FreshSetup)
        {
            if (input.CatalogModelConflict) return Blocked("Your model needs attention", "A model file is present but did not pass verification. Review it before setup.", DictationSetupAction.ReviewSettings, "Review model setup");
            if (!input.CatalogModelReady && input.ExistingModelFound) return Blocked("A speech model is already on this PC", "Use the existing model to finish setup. WhisperDesk will verify and copy it locally; no download is needed.", DictationSetupAction.ReuseModel, "Use existing model");
            if (!input.CatalogModelReady) return Blocked("Set up local dictation", "No supported model was found in the checked locations. Download one, or choose an existing model file below.", DictationSetupAction.DownloadModel, "Download and set up");
            if (!input.BuiltinRuntimeAvailable) return Components();
            return Blocked("Your model is already downloaded", "Finish setup to use this model. This does not start the microphone.", DictationSetupAction.FinishSetup, "Finish setup");
        }
        if (input.UsesBuiltinRuntime && !input.BuiltinRuntimeAvailable) return Components();
        if (!string.IsNullOrWhiteSpace(input.ConfigurationError)) return Blocked("Your recording setup needs attention", input.ConfigurationError, DictationSetupAction.ReviewSettings, "Review setup");
        if (input.MicrophoneCheckFailed) return Blocked("Microphones could not be checked", "Check your microphone connection, then try again.", DictationSetupAction.RefreshMicrophones, "Check microphones again");
        if (!input.MicrophoneSelected)
        {
            if (input.SavedMicrophoneMissing) return Blocked("Your saved microphone is unavailable", "Connect it or choose another microphone in Audio.", DictationSetupAction.ChooseMicrophone, "Choose microphone");
            if (!input.HasMicrophones) return Blocked("No microphone found", "Connect a microphone, then check again.", DictationSetupAction.RefreshMicrophones, "Check microphones again");
            return Blocked("Choose your microphone", "Select a microphone in Audio before recording.", DictationSetupAction.ChooseMicrophone, "Choose microphone");
        }
        if (input.MicrophoneAccessDenied && input.State is SessionState.Error or SessionState.Idle)
            return new("Microphone access was denied", "Review microphone access in Windows Settings, then return here and try recording again.",
                true, "Try recording again", DictationSetupAction.OpenMicrophoneSettings, "Open microphone settings");
        if (input.State == SessionState.Completed && input.HasFinalText)
            return new("Your transcript is ready", input.HistorySaved ? "Saved locally. The recorder indicator shows the delivery result." : "Could not confirm saving. Your text is available in History recovery.", true, "Start recording");
        if (input.State == SessionState.Completed)
            return new("No speech was transcribed", "Try another recording and check that the microphone level responds.", true, "Start recording");
        if (input.State == SessionState.Error)
            return new("Recording needs attention", "The recording could not be completed. Try again; any saved transcript remains available.", true, "Try recording again");
        return new("Ready to record", "Use your recording shortcut or the tray menu. The microphone starts only when you start recording; Windows may request access.", true, "Start recording");
    }

    private static DictationReadinessPresentation Components() => Blocked("Speech components need attention",
        "Your model selection is kept. Check again; if files are missing or damaged, reinstall the complete app package.", DictationSetupAction.CheckComponents, "Check speech components");
    private static string TextOr(string? text, string fallback) => string.IsNullOrWhiteSpace(text) ? fallback : text;
    private static DictationReadinessPresentation Blocked(string heading, string detail, DictationSetupAction action = DictationSetupAction.None, string label = "") =>
        new(heading, detail, false, "Start recording", action, label);
}
