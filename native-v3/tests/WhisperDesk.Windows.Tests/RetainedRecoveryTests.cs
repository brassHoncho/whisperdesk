using WhisperDesk.Core;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class RetainedRecoveryTests
{
    [Fact]
    public async Task RetainedRetryChangesAttemptAndSavesTranscript()
    {
        using var fixture = new Fixture();
        var source = new Source();
        var provider = new Provider { Fail = true };
        await using var recorder = fixture.Create(source);
        var failed = await fixture.CreateRetainedAsync(recorder, source, provider);
        var target = RecorderRetainedTarget.From(failed)!;
        provider.Fail = false;

        Assert.True(await recorder.RetryRetainedAsync(target).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(target.RecordingId, recorder.Snapshot.RecordingId);
        Assert.NotEqual(target.AttemptId, recorder.Snapshot.AttemptId);
        Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
        Assert.True(recorder.Snapshot.HistorySaved);
        Assert.Null(recorder.Snapshot.Capture);
        Assert.Equal(1, fixture.Saves);
    }

    [Fact]
    public async Task StopDelayedManualRetryKeepsAudioAndAllowsAnotherRetry()
    {
        using var fixture = new Fixture();
        var source = new Source();
        var provider = new Provider { Fail = true };
        await using var recorder = fixture.Create(source);
        var failed = await fixture.CreateRetainedAsync(recorder, source, provider);
        provider.Fail = false;
        provider.Delay = true;
        var retry = recorder.RetryRetainedAsync(RecorderRetainedTarget.From(failed)!);
        await provider.RetryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var retrying = recorder.Snapshot;

        Assert.False(await recorder.StopRetainedRetryAsync(retrying.RecordingId!.Value, failed.AttemptId!.Value));
        Assert.True(await recorder.StopRetainedRetryAsync(
            retrying.RecordingId.Value, retrying.AttemptId!.Value).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await retry.WaitAsync(TimeSpan.FromSeconds(5)));

        var retained = recorder.Snapshot;
        Assert.Equal(SessionState.Error, retained.State);
        Assert.NotNull(retained.Capture);
        Assert.True(retained.CanRetry);
        provider.Delay = false;
        Assert.True(await recorder.RetryRetainedAsync(RecorderRetainedTarget.From(retained)!)
            .WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(recorder.Snapshot.HistorySaved);
    }

    [Fact]
    public async Task StaleTargetCannotDiscardNewRetryAttemptButCurrentTargetCan()
    {
        using var fixture = new Fixture();
        var source = new Source();
        var provider = new Provider { Fail = true };
        await using var recorder = fixture.Create(source);
        var failed = await fixture.CreateRetainedAsync(recorder, source, provider);
        var stale = RecorderRetainedTarget.From(failed)!;
        provider.Fail = false;
        provider.Delay = true;
        var retry = recorder.RetryRetainedAsync(stale);
        await provider.RetryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(await recorder.DiscardRetainedAsync(stale));
        var retrying = recorder.Snapshot;
        Assert.True(await recorder.StopRetainedRetryAsync(
            retrying.RecordingId!.Value, retrying.AttemptId!.Value).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(await retry.WaitAsync(TimeSpan.FromSeconds(5)));
        var current = RecorderRetainedTarget.From(recorder.Snapshot)!;
        Assert.NotEqual(stale.AttemptId, current.AttemptId);
        Assert.False(await recorder.DiscardRetainedAsync(stale));
        Assert.True(await recorder.DiscardRetainedAsync(current).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
        Assert.Null(recorder.Snapshot.Capture);
    }

    [Fact]
    public async Task LiveCaptureCannotBeDiscardedThroughRetainedCommand()
    {
        using var fixture = new Fixture();
        var source = new Source();
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request()).WaitAsync(TimeSpan.FromSeconds(5));
        var live = RecorderRetainedTarget.From(recorder.Snapshot)!;

        Assert.False(await recorder.DiscardRetainedAsync(live));
        Assert.Equal(SessionState.Recording, recorder.Snapshot.State);
        Assert.False(source.Stopped);
    }

    [Fact]
    public async Task DiscardDuringLateSaveIsRejectedAndCommittedHistoryIsPreserved()
    {
        using var fixture = new Fixture { FailSavesRemaining = 1 };
        var source = new Source();
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request()).WaitAsync(TimeSpan.FromSeconds(5));
        source.Emit(Speech());
        await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var failedSave = recorder.Snapshot;
        Assert.NotNull(failedSave.FinalText);
        Assert.NotNull(failedSave.Capture);
        fixture.DelaySave = true;

        var retry = recorder.RetryRetainedAsync(RecorderRetainedTarget.From(failedSave)!);
        await fixture.SecondSaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await recorder.DiscardRetainedAsync(RecorderRetainedTarget.From(failedSave)!));
        fixture.SaveRelease.TrySetResult();
        Assert.True(await retry.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(recorder.Snapshot.HistorySaved);
        Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
        Assert.Equal(1, fixture.Saves);
    }

    [Fact]
    public void RecoveryRevisionIsPartOfRetainedTargetIdentity()
    {
        var recordingId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var revision = Guid.NewGuid();
        var snapshot = new RecorderSnapshot(recordingId, attemptId, SessionState.Error, 1,
            Capture: Capture(recordingId), CanRetry: true,
            Recovery: new(RecorderRecoveryAction.None, false, Revision: revision, AudioRetained: true));
        var target = RecorderRetainedTarget.From(snapshot)!;

        Assert.True(target.Matches(snapshot));
        Assert.False(target.Matches(snapshot with
        {
            Recovery = snapshot.Recovery! with { Revision = Guid.NewGuid() }
        }));
        Assert.False(target.Matches(snapshot with { Recovery = null }));
    }

    private static float[] Speech() => Enumerable.Repeat(0.5f, 16_000).ToArray();
    private static CaptureResult Capture(Guid recordingId) => new(recordingId, CaptureOutcome.Complete,
        new("synthetic.wav", 1, 2), 80, 80, true, null);

    private sealed class Fixture : IDisposable
    {
        internal string DirectoryPath { get; } = Path.Combine(
            Path.GetTempPath(), "WhisperDeskRetainedRecoveryTests", Guid.NewGuid().ToString("N"));
        internal int FailSavesRemaining;
        internal bool DelaySave;
        internal int SaveCalls;
        internal int Saves;
        internal TaskCompletionSource SecondSaveEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SaveRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Fixture() => Directory.CreateDirectory(DirectoryPath);
        internal LiveRecorderCoordinator Create(Source source) => new(DirectoryPath, () => source, async (_, token) =>
        {
            SaveCalls++;
            if (SaveCalls == 2) SecondSaveEntered.TrySetResult();
            if (DelaySave) await SaveRelease.Task.ConfigureAwait(false);
            if (FailSavesRemaining-- > 0) throw new IOException("save failed");
            Saves++;
        });
        internal RecorderRequest Request(Provider? provider = null) => new(
            new RecorderConfiguration("Nemo", "runtime", "model", new string('a', 64)),
            "selected-microphone", "general", [], provider ?? new Provider());
        internal async Task<RecorderSnapshot> CreateRetainedAsync(
            LiveRecorderCoordinator recorder, Source source, Provider provider)
        {
            await recorder.StartAsync(Request(provider)).WaitAsync(TimeSpan.FromSeconds(5));
            source.Emit(Speech());
            await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(SessionState.Error, recorder.Snapshot.State);
            Assert.NotNull(recorder.Snapshot.Capture);
            Assert.True(recorder.Snapshot.CanRetry);
            return recorder.Snapshot;
        }
        public void Dispose()
        {
            SaveRelease.TrySetResult();
            if (!Directory.Exists(DirectoryPath)) return;
            foreach (var file in Directory.GetFiles(DirectoryPath)) File.Delete(file);
            Directory.Delete(DirectoryPath);
        }
    }

    private sealed class Source : IRecorderSource
    {
        private CaptureSamples? _samples;
        internal bool Stopped;
        public Task StartAsync(string selectedDevice, CaptureSamples samples, Action fault, CancellationToken cancellationToken)
        { _samples = samples; return Task.CompletedTask; }
        internal void Emit(float[] samples) => _samples!(samples);
        public Task StopAsync() { Stopped = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Provider : ITranscriptionProvider
    {
        internal bool Fail;
        internal bool Delay;
        internal int Calls;
        internal TaskCompletionSource RetryEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ProviderCapabilities Capabilities { get; } = new(
            "retained-test", "Retained test", ProviderDestination.Local, false, false,
            new HashSet<string>(StringComparer.Ordinal) { "en" });
        public async Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            if (Calls == 2) RetryEntered.TrySetResult();
            if (Delay) await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (Fail) throw new IOException("transcription failed");
            return new(request.SessionId, "retained transcript", Capabilities.Id, 0);
        }
    }
}
