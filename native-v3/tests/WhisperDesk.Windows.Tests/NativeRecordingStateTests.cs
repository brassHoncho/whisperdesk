using Xunit;
using WhisperDesk.Core;
using WhisperDesk.Windows;
using WhisperDesk_App;

namespace WhisperDesk.Windows.Tests;

public sealed class NativeRecordingStateTests
{
    [Theory]
    [InlineData("NemoNative")]
    [InlineData("WhisperCpp")]
    public void CapturesSupportedViewFreeConfigurationWithoutOpeningModel(string provider)
    {
        var state = ReadyState(provider, "mic-a");

        Assert.True(state.TryCaptureInputs(out var inputs, out var error));
        Assert.Null(error);
        Assert.NotNull(inputs);
        Assert.Equal(provider, inputs!.Configuration.Kind);
        Assert.Equal("mic-a", inputs.MicrophoneId);
        Assert.Equal("general", inputs.Profile);
        Assert.Equal("synthetic-model.gguf", inputs.Configuration.Model);
    }

    [Fact]
    public void PendingRuntimeEditBlocksCaptureUntilItsExactSaveIsAcknowledged()
    {
        var state = ReadyState("NemoNative", "mic-a");
        state.RuntimeDraft!.Edit(new Dictionary<string, string> { ["microphone"] = "mic-b" });
        var pending = state.RuntimeDraft.CapturePending();

        Assert.False(state.TryCaptureInputs(out _, out var pendingError));
        Assert.Contains("still being saved", pendingError);

        state.RuntimeDraft.Acknowledge(pending);
        Assert.True(state.TryCaptureInputs(out var inputs, out var error));
        Assert.Null(error);
        Assert.Equal("mic-b", inputs!.MicrophoneId);
    }

    [Fact]
    public void SavedMissingMicrophoneNeverFallsBackToRecommendedDefault()
    {
        var state = new NativeRecordingState();
        state.PublishCommittedRuntime(Settings("NemoNative", "missing-mic"));

        var recommendation = state.PublishMicrophones(
            [new("mic-a", "Microphone A"), new("mic-b", "Microphone B")], "mic-a");

        Assert.Null(recommendation);
        Assert.Null(state.SelectedMicrophone);
        Assert.False(state.TryCaptureInputs(out _, out var error));
        Assert.Contains("selected microphone is unavailable", error);
    }

    [Fact]
    public void FreshDefaultIsRecommendationOnlyUntilPersistedThroughDraft()
    {
        var state = new NativeRecordingState();
        state.PublishCommittedRuntime(Settings("NemoNative", null));

        var recommendation = state.PublishMicrophones([new("mic-a", "Microphone A")], "mic-a");

        Assert.Equal("mic-a", recommendation);
        Assert.Null(state.SelectedMicrophone);
        Assert.False(state.TryCaptureInputs(out _, out _));
        state.RuntimeDraft!.Edit(new Dictionary<string, string> { ["microphone"] = recommendation! });
        var save = state.RuntimeDraft.CapturePending();
        Assert.False(state.TryCaptureInputs(out _, out _));
        state.RuntimeDraft.Acknowledge(save);
        Assert.True(state.TryCaptureInputs(out var inputs, out var error));
        Assert.Null(error);
        Assert.Equal("mic-a", inputs!.MicrophoneId);
    }

    [Fact]
    public void FailedRefreshRetainsDisplayListButBlocksCaptureUntilSuccessfulRefresh()
    {
        var state = ReadyState("NemoNative", "mic-a");
        var displayedDevices = state.Microphones;
        Assert.Equal(2, displayedDevices.Count);
        state.ReportMicrophoneCheckFailure();

        Assert.Same(displayedDevices, state.Microphones);
        Assert.NotNull(state.SelectedMicrophone);
        Assert.False(state.TryCaptureInputs(out _, out var failedError));
        Assert.Contains("could not be checked", failedError);

        state.PublishMicrophones([new("mic-a", "Microphone A")], "mic-a");
        Assert.True(state.TryCaptureInputs(out _, out var recoveredError));
        Assert.Null(recoveredError);
    }

    [Fact]
    public void PublishedCollectionsAndCapturedInputsAreDetachedSnapshots()
    {
        var devices = new List<MicrophoneChoice> { new("mic-a", "Microphone A") };
        var vocabulary = new List<VocabularyEntry> { new(1, "work", "alpha", "ALPHA") };
        var state = new NativeRecordingState();
        state.PublishCommittedRuntime(Settings("NemoNative", "mic-a"));
        state.PublishMicrophones(devices, "mic-a");
        state.PublishVocabulary("work", vocabulary);
        Assert.True(state.TryCaptureInputs(out var captured, out _));

        devices.Clear();
        vocabulary.Clear();
        state.PublishMicrophones([new("mic-b", "Microphone B")], "mic-b");
        state.PublishVocabulary("later", [new(2, "later", "beta", "BETA")]);
        state.RuntimeDraft!.Edit(new Dictionary<string, string> { ["model"] = "later-model.gguf" });

        Assert.Single(captured!.Vocabulary);
        Assert.Equal("alpha", captured.Vocabulary[0].Spoken);
        Assert.Equal("work", captured.Profile);
        Assert.Equal("mic-a", captured.MicrophoneId);
        Assert.Equal("synthetic-model.gguf", captured.RawSettings["model"]);
        Assert.Single(state.Microphones);
        Assert.Single(state.Vocabulary);
    }

    [Fact]
    public void CommittedPublicationPreservesDraftIdentityRejectsDirtyAndInvalidatesOldEpoch()
    {
        var state = ReadyState("NemoNative", "mic-a");
        var draft = state.RuntimeDraft!;
        draft.Edit(new Dictionary<string, string> { ["model"] = "pending-model.gguf" });
        var oldPending = draft.CapturePending();

        Assert.Throws<InvalidOperationException>(() => state.PublishCommittedRuntime(Settings("WhisperCpp", "mic-b")));
        Assert.Same(draft, state.RuntimeDraft);
        Assert.True(state.RuntimeNeedsReconciliation);
        draft.Acknowledge(oldPending);
        Assert.False(state.TryCaptureInputs(out _, out var reconciliationError));
        Assert.Contains("could not be refreshed", reconciliationError);
        state.PublishCommittedRuntime(Settings("WhisperCpp", "mic-b"));

        Assert.Same(draft, state.RuntimeDraft);
        Assert.False(state.RuntimeNeedsReconciliation);
        Assert.Equal("WhisperCpp", draft.Raw["provider"]);
        Assert.True(state.TryCaptureInputs(out var inputs, out var error));
        Assert.Null(error);
        Assert.Equal("mic-b", inputs!.MicrophoneId);
        Assert.Throws<ArgumentException>(() => draft.Acknowledge(oldPending));
    }

    [Fact]
    public void VocabularyPublicationChangesProfileAndEntriesAtomically()
    {
        var state = ReadyState("NemoNative", "mic-a");
        var entries = new List<VocabularyEntry> { new(8, "work", "hello", "Hello Inc") };

        state.PublishVocabulary("work", entries);
        entries[0] = new(9, "other", "changed", "Changed");
        Assert.True(state.TryCaptureInputs(out var inputs, out _));

        Assert.Equal("work", inputs!.Profile);
        Assert.Single(inputs.Vocabulary);
        Assert.Equal("hello", inputs.Vocabulary[0].Spoken);
    }

    private static NativeRecordingState ReadyState(string provider, string microphone)
    {
        var state = new NativeRecordingState();
        state.PublishCommittedRuntime(Settings(provider, microphone));
        state.PublishMicrophones(
            [new("mic-a", "Microphone A"), new("mic-b", "Microphone B")], "mic-a");
        return state;
    }

    private static IReadOnlyDictionary<string, string?> Settings(string provider, string? microphone) =>
        new Dictionary<string, string?>
        {
            ["provider"] = provider,
            ["runtime"] = "synthetic-runtime.exe",
            ["model"] = "synthetic-model.gguf",
            ["hash"] = new string('a', 64),
            ["native_host"] = "synthetic-host.exe",
            ["native_runtime"] = "synthetic-native-runtime",
            ["model_bytes"] = "123",
            ["requested_device"] = "-1",
            ["microphone"] = microphone,
        };
}
