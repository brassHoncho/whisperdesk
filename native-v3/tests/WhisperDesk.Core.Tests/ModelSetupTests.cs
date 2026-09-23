using WhisperDesk.Core;
using Microsoft.Data.Sqlite;

namespace WhisperDesk.Core.Tests;

public sealed class ModelSetupTests
{
    [Fact]
    public void ModelSelectionPatchRequiresExplicitCompatibleProviderAndPreservesOtherRawFields()
    {
        var raw = new Dictionary<string, string?>
        {
            ["provider"] = "Nemo",
            ["runtime"] = " malformed runtime ",
            ["native_host"] = "keep",
            ["microphone"] = "mic",
            [RuntimeSetupPolicy.SelectionKey] = "",
        };

        var result = ModelSetupPolicy.BuildModelSelectionPatch(
            "C:\\Models\\verified.gguf", ModelCatalog.NemotronEnglish06BQ8Preview, raw);

        Assert.Null(result.Error);
        Assert.Equal(new[] { "hash", "model", "model_bytes" }, result.Settings!.Keys.Order());
        Assert.Equal("C:\\Models\\verified.gguf", result.Settings["model"]);
        Assert.DoesNotContain("runtime", result.Settings);
        Assert.Equal(" malformed runtime ", raw["runtime"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("WhisperCpp")]
    [InlineData("unknown")]
    public void ModelSelectionPatchNeverInfersNemoProvider(string? provider)
    {
        var result = ModelSetupPolicy.BuildModelSelectionPatch("C:\\Models\\verified.gguf",
            ModelCatalog.NemotronEnglish06BQ8Preview, new Dictionary<string, string?> { ["provider"] = provider });
        Assert.Null(result.Settings);
        Assert.InRange(result.Error!.Length, 1, 240);
    }

    [Fact]
    public void BuiltinModelPatchRefusesConflictingLogicalPlaceholders()
    {
        var raw = new Dictionary<string, string?>
        {
            ["provider"] = "NemoNative", ["requested_device"] = "-1", ["runtime"] = "conflict",
            ["native_host"] = "", ["native_runtime"] = "", [RuntimeSetupPolicy.SelectionKey] = RuntimeSetupPolicy.BuiltinSelection,
        };
        var result = ModelSetupPolicy.BuildModelSelectionPatch("C:\\Models\\verified.gguf", ModelCatalog.NemotronEnglish06BQ8Preview, raw);
        Assert.Null(result.Settings);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task ModelOnlyPatchIsAtomicAndPreservesStoredRuntimeOriginFields()
    {
        using var fixture = new StoreFixture();
        var store = new NativeStore(fixture.Paths);
        await store.InitializeAsync();
        await store.SetSettingsAsync(new Dictionary<string, string>
        {
            ["provider"] = "Nemo", ["runtime"] = "raw-runtime", ["microphone"] = "mic", [RuntimeSetupPolicy.SelectionKey] = "",
        });
        var raw = await store.GetSettingsAsync(RecorderConfiguration.Keys.Append("microphone").ToArray());
        var patch = ModelSetupPolicy.BuildModelSelectionPatch("C:\\Models\\verified.gguf", ModelCatalog.NemotronEnglish06BQ8Preview, raw);
        await store.SetSettingsAsync(patch.Settings!);
        var after = await store.GetSettingsAsync(new[] { "runtime", "microphone", RuntimeSetupPolicy.SelectionKey, "model" });
        Assert.Equal("raw-runtime", after["runtime"]);
        Assert.Equal("mic", after["microphone"]);
        Assert.Equal("", after[RuntimeSetupPolicy.SelectionKey]);
        Assert.Equal("C:\\Models\\verified.gguf", after["model"]);
    }

    public static TheoryData<ModelSetupActivity> BlockedActivities => new()
    {
        new(SessionState.Recording, false, false, true, false),
        new(SessionState.Transcribing, false, false, true, false),
        new(SessionState.Cancelling, false, false, true, false),
        new(SessionState.Idle, true, false, true, false),
        new(SessionState.Idle, false, false, false, false),
        new(SessionState.Idle, false, false, true, true),
    };

    [Theory]
    [MemberData(nameof(BlockedActivities))]
    public void ActiveRecordingRetryTransferOrModelWorkBlocksModelChanges(ModelSetupActivity activity)
    {
        Assert.False(ModelSetupPolicy.CanChangeModel(activity));
    }

    [Fact]
    public void IdleActivityWithOrWithoutRetainedAudioAllowsModelChanges()
    {
        Assert.True(ModelSetupPolicy.CanChangeModel(new(SessionState.Idle, false, false, true, false)));
        Assert.True(ModelSetupPolicy.CanChangeModel(new(SessionState.Idle, false, true, true, false)));
    }

    [Fact]
    public void ActivationSnapshotPreservesRuntimeAndMicrophoneAndSelectsVerifiedCatalogModel()
    {
        var descriptor = ModelCatalog.NemotronEnglish06BQ8Preview;

        var snapshot = ModelSetupPolicy.BuildActivationSettings(
            "C:\\custom\\nemo.exe", "C:\\app-data\\Models\\verified.gguf", descriptor, "microphone-id");

        Assert.Equal("C:\\custom\\nemo.exe", snapshot["runtime"]);
        Assert.Equal("C:\\app-data\\Models\\verified.gguf", snapshot["model"]);
        Assert.Equal(descriptor.Sha256, snapshot["hash"]);
        Assert.Equal("Nemo", snapshot["provider"]);
        Assert.Equal("microphone-id", snapshot["microphone"]);
    }

    [Fact]
    public async Task CompletionNotificationStaysBlockedUntilRecorderCleanupReleaseRefreshesControls()
    {
        using var recorderGate = new SemaphoreSlim(1, 1);
        Assert.True(await recorderGate.WaitAsync(0));
        var coordinator = new SessionCoordinator();
        var retainedAudio = true;
        bool? allowedAtCompletedNotification = null;
        bool? allowedAfterCleanup = null;
        coordinator.Changed += (_, snapshot) =>
        {
            if (snapshot.State == SessionState.Completed)
                allowedAtCompletedNotification = ModelSetupPolicy.CanChangeModel(new(
                    snapshot.State, false, retainedAudio, recorderGate.CurrentCount != 0, false));
        };
        var sessionId = coordinator.StartRecording();

        await coordinator.StopAndTranscribeAsync("C:\\synthetic.wav", new ImmediateProvider(sessionId));

        Assert.False(allowedAtCompletedNotification);
        retainedAudio = false;
        ModelSetupPolicy.ReleaseRecorderGateAndRefresh(recorderGate, () =>
            allowedAfterCleanup = ModelSetupPolicy.CanChangeModel(new(
                coordinator.Snapshot.State, false, retainedAudio, recorderGate.CurrentCount != 0, false)));
        Assert.True(allowedAfterCleanup);
    }

    private sealed class ImmediateProvider(Guid sessionId) : ITranscriptionProvider
    {
        public ProviderCapabilities Capabilities { get; } = new(
            "test", "Test", ProviderDestination.Local, false, false, new HashSet<string> { "en" });
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken token) =>
            Task.FromResult(new TranscriptionResult(sessionId, "synthetic", "test", 1));
    }

    private sealed class StoreFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "whisperdesk-model-patch-" + Guid.NewGuid().ToString("N"));
        internal AppPaths Paths => new(_root);
        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
    }
}
