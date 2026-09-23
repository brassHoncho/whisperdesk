using WhisperDesk.Core;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class RecorderVadAppFlowTests
{
    [Fact]
    public void MalformedLoadPublishesDisabledEffectivePreferences()
    {
        var flow = new RecorderVadAppFlow();

        var loaded = flow.Load(new Dictionary<string, string?>
        {
            [RecorderVadSettings.EnabledKey] = "true",
            [RecorderVadSettings.AutoStopKey] = "true",
            [RecorderVadSettings.TrailingSilenceMsKey] = "NaN"
        });

        Assert.False(loaded.IsValid);
        Assert.Equal("Saved voice detection settings are invalid. Voice detection and automatic stop are off. Review settings and save again.", loaded.Error);
        Assert.Equal(new RecorderVadOptions(false, false, 2200), flow.Effective);
    }

    [Fact]
    public async Task FailedPersistenceKeepsPreviousEffectivePreferencesAndDraftCanBeRetried()
    {
        var flow = Loaded(new RecorderVadOptions(false, true, 2200));
        var draft = new RecorderVadOptions(true, true, 3100);

        var failed = await flow.SaveAsync(draft, true, (_, _) => Task.FromException(new IOException("disk full")));
        var savedValues = new Dictionary<string, string>();
        var retried = await flow.SaveAsync(draft, true, (values, _) =>
        {
            foreach (var value in values) savedValues[value.Key] = value.Value;
            return Task.CompletedTask;
        });

        Assert.Equal(RecorderVadPreferenceSaveState.Failed, failed.State);
        Assert.Equal(new RecorderVadOptions(false, true, 2200), failed.Effective);
        Assert.Equal(RecorderVadPreferenceSaveState.Saved, retried.State);
        Assert.Equal(new RecorderVadOptions(true, true, 3100), flow.Effective);
        Assert.Equal(new Dictionary<string, string>
        {
            ["vad_enabled"] = "true",
            ["vad_auto_stop"] = "true",
            ["vad_trailing_silence_ms"] = "3100"
        }, savedValues);
    }

    [Fact]
    public async Task EffectivePreferencesPublishOnlyAfterAtomicPersistenceSettles()
    {
        var flow = Loaded(new RecorderVadOptions(false, false, 2200));
        var persistenceEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePersistence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IReadOnlyDictionary<string, string>? persisted = null;

        var saving = flow.SaveAsync(new RecorderVadOptions(true, false, 9876), true, async (values, _) =>
        {
            persisted = new Dictionary<string, string>(values);
            persistenceEntered.SetResult();
            await releasePersistence.Task;
        });
        await persistenceEntered.Task;

        Assert.True(flow.SavePending);
        Assert.Equal(new RecorderVadOptions(false, false, 2200), flow.Effective);
        Assert.Equal("true", persisted!["vad_enabled"]);
        Assert.Equal("false", persisted["vad_auto_stop"]);
        Assert.Equal("9876", persisted["vad_trailing_silence_ms"]);

        releasePersistence.SetResult();
        var result = await saving;
        Assert.Equal(RecorderVadPreferenceSaveState.Saved, result.State);
        Assert.False(flow.SavePending);
        Assert.Equal(new RecorderVadOptions(true, false, 9876), flow.Effective);
    }

    [Fact]
    public async Task BlockedOrClosingAdmissionStartsNeitherSaveNorCapture()
    {
        var flow = Loaded(new RecorderVadOptions(true, true, 2500));
        var writes = 0;
        var save = await flow.SaveAsync(new RecorderVadOptions(false, false, 2200), false, (_, _) =>
        {
            writes++;
            return Task.CompletedTask;
        });

        var created = flow.TryCreateRequest(false, RecorderVadStartSource.Button, Configuration(), "mic", "general", [], new Provider(), null, out var request);

        Assert.Equal(RecorderVadPreferenceSaveState.Blocked, save.State);
        Assert.Equal(0, writes);
        Assert.False(created);
        Assert.Null(request);
    }

    [Fact]
    public async Task PendingSavePreventsOverlappingSaveAndCapture()
    {
        var flow = Loaded(new RecorderVadOptions(false, false, 2200));
        var persistenceEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePersistence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = 0;
        var saving = flow.SaveAsync(new RecorderVadOptions(true, true, 3000), true, async (_, _) =>
        {
            writes++;
            persistenceEntered.SetResult();
            await releasePersistence.Task;
        });
        await persistenceEntered.Task;

        var overlappingSave = await flow.SaveAsync(new RecorderVadOptions(true, false, 4000), true, (_, _) =>
        {
            writes++;
            return Task.CompletedTask;
        });
        var created = flow.TryCreateRequest(true, RecorderVadStartSource.Toggle, Configuration(), "mic", "general", [], new Provider(), null, out var request);

        Assert.Equal(RecorderVadPreferenceSaveState.Blocked, overlappingSave.State);
        Assert.False(created);
        Assert.Null(request);
        Assert.Equal(1, writes);

        releasePersistence.SetResult();
        await saving;
    }

    [Fact]
    public async Task EachRequestFreezesEffectiveOptionsAndExplicitOrigin()
    {
        var flow = Loaded(new RecorderVadOptions(true, true, 2600));
        var provider = new Provider();
        var configuration = Configuration();

        Assert.True(flow.TryCreateRequest(true, RecorderVadStartSource.Button, configuration, "mic", "general", [], provider, null, out var button));
        await flow.SaveAsync(new RecorderVadOptions(false, true, 9000), true, (_, _) => Task.CompletedTask);
        Assert.True(flow.TryCreateRequest(true, RecorderVadStartSource.Toggle, configuration, "mic", "general", [], provider, null, out var toggle));
        Assert.True(flow.TryCreateRequest(true, RecorderVadStartSource.Hold, configuration, "mic", "general", [], provider, null, out var hold));

        Assert.Equal(new RecorderVadOptions(true, true, 2600), button!.VadOptions);
        Assert.Equal(RecordingOrigin.Button, button.Origin);
        Assert.Equal(new RecorderVadOptions(false, true, 9000), toggle!.VadOptions);
        Assert.Equal(RecordingOrigin.Toggle, toggle.Origin);
        Assert.Equal(RecordingOrigin.Hold, hold!.Origin);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    [InlineData("199")]
    [InlineData("10001")]
    [InlineData(" 2200")]
    public void InvalidDurationIsRejectedWithoutRoundingOrClamping(string raw)
    {
        var result = RecorderVadAppFlow.CreateDraft(true, true, raw);

        Assert.Null(result.Options);
        Assert.Equal("Enter whole milliseconds from 200 through 10000.", result.Error);
    }

    [Fact]
    public void PreviewLaunchRequiresCapableBuildAndOneIsolatedAbsoluteRoot()
    {
        var defaultRoot = Path.GetFullPath(@"C:\Users\tester\AppData\Local\WhisperDesk");
        var isolated = Path.GetFullPath(@"C:\WhisperDeskEngineering\case-17");

        var incapable = RecorderVadAppFlow.ValidateLaunch(["app.exe", "--vad-engineering-preview", "--data-root", isolated], false, defaultRoot);
        var missing = RecorderVadAppFlow.ValidateLaunch(["app.exe", "--vad-engineering-preview"], true, defaultRoot);
        var duplicate = RecorderVadAppFlow.ValidateLaunch(["app.exe", "--vad-engineering-preview", "--data-root", isolated, "--data-root", @"C:\another"], true, defaultRoot);
        var nonCanonical = RecorderVadAppFlow.ValidateLaunch(["app.exe", "--vad-engineering-preview", "--data-root", isolated + @"\child\.."], true, defaultRoot);
        var network = RecorderVadAppFlow.ValidateLaunch(["app.exe", "--vad-engineering-preview", "--data-root", @"\\server\share\preview"], true, defaultRoot);
        var normal = RecorderVadAppFlow.ValidateLaunch(["app.exe", "--vad-engineering-preview", "--data-root", defaultRoot], true, defaultRoot);
        var nested = RecorderVadAppFlow.ValidateLaunch(["app.exe", "--vad-engineering-preview", "--data-root", Path.Combine(defaultRoot, "preview")], true, defaultRoot);
        var accepted = RecorderVadAppFlow.ValidateLaunch(["app.exe", "--vad-engineering-preview", "--data-root", isolated], true, defaultRoot);

        Assert.False(incapable.Accepted);
        Assert.Equal("This build does not include the VAD engineering preview.", incapable.Error);
        Assert.False(missing.Accepted);
        Assert.False(duplicate.Accepted);
        Assert.False(nonCanonical.Accepted);
        Assert.False(network.Accepted);
        Assert.False(normal.Accepted);
        Assert.False(nested.Accepted);
        Assert.True(accepted.Accepted);
        Assert.True(accepted.EngineeringPreview);
        Assert.Equal(isolated, accepted.DataRoot, ignoreCase: true);
        Assert.Equal(Path.Combine(isolated, "VadRuntime"), accepted.RuntimeParent, ignoreCase: true);
    }

    [Fact]
    public void PreviewMixedWithSmokeIsRejectedWithoutCreatingTheRequestedRoot()
    {
        var marker = Guid.NewGuid().ToString("N");
        var requestedRoot = Path.Combine(Path.GetTempPath(), "WhisperDeskLaunchValidation", marker);

        var result = RecorderVadAppFlow.ValidateLaunch(
            ["app.exe", "--vad-engineering-preview", "--data-root", requestedRoot, "--smoke-wav", @"C:\input.wav", "--smoke-result", @"C:\result.json"],
            true,
            Path.GetFullPath(@"C:\Users\tester\AppData\Local\WhisperDesk"));

        Assert.False(result.Accepted);
        Assert.Equal("VAD engineering preview cannot be combined with smoke mode.", result.Error);
        Assert.False(Directory.Exists(requestedRoot));
    }

    private static RecorderVadAppFlow Loaded(RecorderVadOptions options)
    {
        var flow = new RecorderVadAppFlow();
        var values = RecorderVadSettings.ToSettings(options).ToDictionary(static pair => pair.Key, static pair => (string?)pair.Value);
        flow.Load(values);
        return flow;
    }

    private static RecorderConfiguration Configuration() => new("Nemo", "runtime", "model", new string('a', 64));

    private sealed class Provider : ITranscriptionProvider
    {
        public ProviderCapabilities Capabilities { get; } = new(
            "test", "Test", ProviderDestination.Local, false, false, new HashSet<string> { "en" });

        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new TranscriptionResult(request.SessionId, "test", "test", 0));
    }
}
