using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class FirstDictationGuideTests
{
    [Fact]
    public void FreshSetupAndMicrophoneOnlySetupStartOnSetupHelp()
    {
        Assert.Equal(FirstDictationInitialDestination.GetStarted, Initial(new Dictionary<string, string?>()));
        Assert.Equal(FirstDictationInitialDestination.GetStarted, Initial(
            new Dictionary<string, string?> { ["microphone"] = "selected" }));
    }

    [Theory]
    [MemberData(nameof(PreservedRuntimeIntent))]
    public void BlankPartialAndSavedCustomRuntimeIntentChooseDictate(IReadOnlyDictionary<string, string?> raw)
    {
        Assert.Equal(FirstDictationInitialDestination.Dictate, Initial(raw));
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, false, true)]
    public void FailedLoadingTerminalOrAlreadySelectedStartupPreservesSelection(
        bool startupSucceeded, bool loading, bool terminal, bool hasExistingSelection)
    {
        var destination = FirstDictationGuide.ChooseInitialDestination(new(
            startupSucceeded, loading, terminal, hasExistingSelection, RuntimeUnconfigured: true));

        Assert.Equal(FirstDictationInitialDestination.None, destination);
    }

    [Fact]
    public void FreshRouteExplainsModelSetupWithoutClaimingRuntimeReadiness()
    {
        var result = FirstDictationGuide.Build(Input(
            freshSetup: true, configurationChecked: false, previewModelReady: true, builtinPackageAvailable: true));

        Assert.True(result.ShowFreshModelAction);
        Assert.False(result.ShowCustomSettingsAction);
        Assert.Equal(FirstDictationAction.Models, result.PrimaryAction);
        Assert.Equal("Set up dictation", result.PrimaryActionLabel);
        Assert.Equal(
            "Use the available local model, choose a microphone, save the effective recording shortcut, then try one sentence in another app.",
            result.SetupCopy);
        Assert.Equal(
            "The local speech model and components are ready to check with a recording.",
            result.SetupStatus);
        Assert.Contains("ready", result.SetupStatus, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExistingCustomRouteNeverBorrowsFreshPreviewOrPackageEvidence()
    {
        var withCachedPreview = FirstDictationGuide.Build(Input(
            freshSetup: false, configurationChecked: true, previewModelReady: true, builtinPackageAvailable: true,
            usesCustomRuntime: true));
        var withoutCachedPreview = FirstDictationGuide.Build(Input(
            freshSetup: false, configurationChecked: true, previewModelReady: false, builtinPackageAvailable: false,
            usesCustomRuntime: true));

        Assert.False(withCachedPreview.ShowFreshModelAction);
        Assert.False(withCachedPreview.ShowCustomSettingsAction);
        Assert.Equal("Custom speech settings are saved. Microphone access is checked when recording starts.", withCachedPreview.SetupStatus);
        Assert.Equal(withoutCachedPreview.SetupStatus, withCachedPreview.SetupStatus);
        Assert.DoesNotContain("model", withCachedPreview.SetupStatus, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("package", withCachedPreview.SetupStatus, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InvalidCustomConfigurationRoutesToExistingAdvancedSettings()
    {
        var result = FirstDictationGuide.Build(Input(freshSetup: false, configurationChecked: false, usesCustomRuntime: true));

        Assert.Equal(FirstDictationAction.RuntimeSettings, result.PrimaryAction);
        Assert.Equal("Review advanced settings", result.PrimaryActionLabel);
        Assert.Equal("Custom speech settings need review before recording.", result.SetupStatus);
    }

    [Fact]
    public void SelectedMicrophoneNeverClaimsAccessOrPermissionWasTested()
    {
        var result = FirstDictationGuide.Build(Input(
            freshSetup: false, configurationChecked: true, microphoneSelected: true));

        Assert.Equal("Microphone selected; access not tested. Windows checks access when recording starts.", result.MicrophoneStatus);
        Assert.Equal(FirstDictationAction.ExternalTextField, result.PrimaryAction);
        Assert.Equal("Try a sentence in a text field", result.PrimaryActionLabel);
        Assert.Contains("Focus a text field", result.DictationStatus, StringComparison.Ordinal);
        Assert.DoesNotContain("permission granted", result.MicrophoneStatus, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MissingOrUnselectedMicrophoneRequestsSelectionOnAudio()
    {
        var result = FirstDictationGuide.Build(Input(
            freshSetup: false, configurationChecked: true, microphoneSelected: false));

        Assert.Equal("No microphone selected. Choose one on Audio.", result.MicrophoneStatus);
        Assert.Equal(FirstDictationAction.MicrophoneSettings, result.PrimaryAction);
        Assert.Equal("Choose microphone", result.PrimaryActionLabel);
    }

    [Theory]
    [InlineData(SessionState.Starting)]
    [InlineData(SessionState.Recording)]
    [InlineData(SessionState.Transcribing)]
    [InlineData(SessionState.Cancelling)]
    public void ActiveRecorderRoutesToExistingAudioSurface(SessionState state)
    {
        var result = FirstDictationGuide.Build(Input(
            freshSetup: false, configurationChecked: true, microphoneSelected: true, recorderState: state));

        Assert.Equal(FirstDictationAction.Dictate, result.PrimaryAction);
        Assert.Equal("A local recording is active. Continue on Audio.", result.DictationStatus);
        Assert.Equal("Open Audio", result.PrimaryActionLabel);
    }

    [Theory]
    [InlineData(SessionState.Error, false, false, FirstDictationAction.Dictate, "Open Audio")]
    [InlineData(SessionState.Error, true, true, FirstDictationAction.History, "Review recovery")]
    [InlineData(SessionState.Completed, true, true, FirstDictationAction.History, "Review recovery")]
    public void RetainedRecoveryRoutesToHistory_while_plain_error_routes_to_audio(SessionState state, bool retainedAudio, bool canRetry, FirstDictationAction expectedAction, string expectedLabel)
    {
        var result = FirstDictationGuide.Build(Input(
            freshSetup: false, configurationChecked: true, microphoneSelected: true,
            recorderState: state, recorderHasRetainedAudio: retainedAudio, recorderCanRetry: canRetry));

        Assert.Equal(expectedAction, result.PrimaryAction);
        Assert.Equal(expectedLabel, result.PrimaryActionLabel);
    }

    [Fact]
    public void CompletedWithoutQualifiedSaveStaysIncomplete()
    {
        var result = FirstDictationGuide.Build(Input(
            freshSetup: false, configurationChecked: true, microphoneSelected: true,
            recorderState: SessionState.Completed));

        Assert.Equal(FirstDictationAction.ExternalTextField, result.PrimaryAction);
        Assert.Equal("Try a sentence in a text field", result.PrimaryActionLabel);
    }

    [Theory]
    [InlineData(SessionState.Completed, true, false)]
    [InlineData(SessionState.Completed, false, true)]
    [InlineData(SessionState.Error, false, false)]
    [InlineData(SessionState.Error, true, true)]
    public void HistoricalSuccessDoesNotMaskCurrentRecovery(
        SessionState state, bool retainedAudio, bool canRetry)
    {
        var result = FirstDictationGuide.Build(Input(
            freshSetup: false, configurationChecked: true, microphoneSelected: true,
            recorderState: state, recorderHasRetainedAudio: retainedAudio,
            recorderCanRetry: canRetry, sessionSucceeded: true));

        if (retainedAudio || canRetry)
        {
            Assert.Equal(FirstDictationAction.History, result.PrimaryAction);
            Assert.Equal("Review recovery", result.PrimaryActionLabel);
            Assert.Equal("Recording needs attention. Review recovery in History & recovery.", result.DictationStatus);
        }
        else
        {
            Assert.Equal(FirstDictationAction.Dictate, result.PrimaryAction);
            Assert.Equal("Open Audio", result.PrimaryActionLabel);
            Assert.Equal("Recording setup needs attention. Review Audio before trying again.", result.DictationStatus);
        }
    }

    [Theory]
    [InlineData(SessionState.Starting)]
    [InlineData(SessionState.Recording)]
    [InlineData(SessionState.Transcribing)]
    [InlineData(SessionState.Cancelling)]
    public void HistoricalSuccessDoesNotMaskActiveRecording(SessionState state)
    {
        var result = FirstDictationGuide.Build(Input(
            freshSetup: false, configurationChecked: true, microphoneSelected: true,
            recorderState: state, sessionSucceeded: true));

        Assert.Equal(FirstDictationAction.Dictate, result.PrimaryAction);
        Assert.Equal("Open Audio", result.PrimaryActionLabel);
        Assert.Equal("A local recording is active. Continue on Audio.", result.DictationStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ActiveTranscribingWithCaptureIsNotMislabeledAsRecovery(bool sessionSucceeded)
    {
        var result = FirstDictationGuide.Build(Input(
            freshSetup: false, configurationChecked: true, microphoneSelected: true,
            recorderState: SessionState.Transcribing, recorderHasRetainedAudio: true,
            sessionSucceeded: sessionSucceeded));

        Assert.Equal(FirstDictationAction.Dictate, result.PrimaryAction);
        Assert.Equal("Open Audio", result.PrimaryActionLabel);
        Assert.Equal("A local recording is active. Continue on Audio.", result.DictationStatus);
    }

    [Fact]
    public void SuccessRequiresCompletedSavedIdentifiedNonblankRecorderSnapshot()
    {
        var id = Guid.NewGuid();
        var successful = new RecorderSnapshot(id, Guid.NewGuid(), SessionState.Completed, 7,
            FinalText: "local words", HistorySaved: true);

        Assert.True(FirstDictationGuide.IsSuccessfulLocalRecording(successful));
        Assert.False(FirstDictationGuide.IsSuccessfulLocalRecording(successful with { State = SessionState.Transcribing }));
        Assert.False(FirstDictationGuide.IsSuccessfulLocalRecording(successful with { HistorySaved = false }));
        Assert.False(FirstDictationGuide.IsSuccessfulLocalRecording(successful with { RecordingId = null }));
        Assert.False(FirstDictationGuide.IsSuccessfulLocalRecording(successful with { FinalText = null }));
        Assert.False(FirstDictationGuide.IsSuccessfulLocalRecording(successful with { FinalText = " \t\r\n" }));
    }

    [Fact]
    public void SessionSuccessRemainsHistoricalWhileCurrentPrerequisitesStillUpdate()
    {
        var result = FirstDictationGuide.Build(Input(
            freshSetup: true, configurationChecked: false, previewModelReady: false,
            builtinPackageAvailable: false, microphoneSelected: false,
            recorderState: SessionState.Idle, sessionSucceeded: true));

        Assert.Equal(FirstDictationAction.Models, result.PrimaryAction);
        Assert.Equal("Set up dictation", result.PrimaryActionLabel);
        Assert.Equal("Choose Set up dictation to finish speech model setup, then continue.", result.DictationStatus);
        Assert.Equal("No microphone selected. Choose one on Audio.", result.MicrophoneStatus);
        Assert.Contains("need repair", result.SetupStatus, StringComparison.OrdinalIgnoreCase);
    }

    public static TheoryData<IReadOnlyDictionary<string, string?>> PreservedRuntimeIntent => new()
    {
        new Dictionary<string, string?> { ["provider"] = "" },
        new Dictionary<string, string?> { ["model"] = "model.gguf" },
        new Dictionary<string, string?> { ["provider"] = "WhisperCpp", ["runtime"] = "custom" },
        new Dictionary<string, string?> { [RuntimeSetupPolicy.SelectionKey] = RuntimeSetupPolicy.BuiltinSelection },
    };

    private static FirstDictationInitialDestination Initial(IReadOnlyDictionary<string, string?> raw) =>
        FirstDictationGuide.ChooseInitialDestination(new(
            StartupSucceeded: true,
            Loading: false,
            Terminal: false,
            HasExistingSelection: false,
            RuntimeUnconfigured: RuntimeSetupPolicy.IsUnconfigured(raw)));

    private static FirstDictationGuideInput Input(
        bool freshSetup,
        bool configurationChecked,
        bool previewModelReady = false,
        bool builtinPackageAvailable = false,
        bool microphoneSelected = false,
        SessionState recorderState = SessionState.Idle,
        bool recorderHasRetainedAudio = false,
        bool recorderCanRetry = false,
        bool sessionSucceeded = false,
        bool effectiveShortcutReady = true,
        bool externalTextFieldReady = false,
        bool automaticOutputReady = true,
        bool usesCustomRuntime = false) =>
        new(freshSetup, configurationChecked, previewModelReady, builtinPackageAvailable, microphoneSelected,
            recorderState, recorderHasRetainedAudio, recorderCanRetry, sessionSucceeded,
            effectiveShortcutReady, externalTextFieldReady, usesCustomRuntime, automaticOutputReady,
            ManualCopySelected: false);
}
