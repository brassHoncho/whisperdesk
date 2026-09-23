using WhisperDesk.Core;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class RecorderSnapshotNotificationTests
{
    [Fact]
    public async Task ChangeBetweenSnapshotReadAndWaitIsNotLost()
    {
        using var fixture = new Fixture();
        var source = new Source { DelayStart = true };
        await using var recorder = fixture.Create(source);
        var observed = recorder.Snapshot.Revision;

        var start = recorder.StartAsync(fixture.Request());
        await source.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await recorder.WaitForSnapshotChangeAsync(observed, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(SessionState.Starting, recorder.Snapshot.State);
        source.StartRelease.TrySetResult();
        await start.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task StructuralLifecycleChangesWakeObserversThroughSavedCompletion()
    {
        using var fixture = new Fixture();
        var source = new Source { DelayStart = true };
        var provider = new Provider { DelayTranscription = true };
        await using var recorder = fixture.Create(source);

        var idle = recorder.Snapshot;
        var startingChanged = recorder.WaitForSnapshotChangeAsync(idle.Revision, CancellationToken.None);
        var start = recorder.StartAsync(fixture.Request(provider));
        await startingChanged.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SessionState.Starting, recorder.Snapshot.State);

        var starting = recorder.Snapshot;
        var recordingChanged = recorder.WaitForSnapshotChangeAsync(starting.Revision, CancellationToken.None);
        source.StartRelease.TrySetResult();
        await start.WaitAsync(TimeSpan.FromSeconds(5));
        await recordingChanged.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SessionState.Recording, recorder.Snapshot.State);
        source.Emit(Enumerable.Repeat(0.5f, 16_000).ToArray());

        var recording = recorder.Snapshot;
        var transcribingChanged = recorder.WaitForSnapshotChangeAsync(recording.Revision, CancellationToken.None);
        var stop = recorder.StopAsync();
        await transcribingChanged.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SessionState.Transcribing, recorder.Snapshot.State);
        await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var transcribing = recorder.Snapshot;
        var completedChanged = recorder.WaitForSnapshotChangeAsync(transcribing.Revision, CancellationToken.None);
        provider.Release.TrySetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        await completedChanged.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
        Assert.True(recorder.Snapshot.HistorySaved);
        Assert.Equal(1, fixture.Saves);
    }

    [Fact]
    public async Task AmplitudeOnlyChangesDoNotWakeAndCancelledObserverDoesNotCancelRecorder()
    {
        using var fixture = new Fixture();
        var source = new Source();
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request());
        var recording = recorder.Snapshot;
        using var observerCancellation = new CancellationTokenSource();
        var wait = recorder.WaitForSnapshotChangeAsync(recording.Revision, observerCancellation.Token);

        source.Emit([0.25f, 0.5f, 0.75f]);
        await Task.Delay(100);
        Assert.False(wait.IsCompleted);
        Assert.Equal(recording.Revision, recorder.Snapshot.Revision);
        Assert.True(recorder.Snapshot.Amplitude > 0);

        observerCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Equal(SessionState.Recording, recorder.Snapshot.State);
        Assert.False(recorder.Completion.IsCompleted);

        source.Emit(Enumerable.Repeat(0.5f, 16_000).ToArray());
        await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
    }

    [Fact]
    public async Task ExplicitDiscardPublishesCancellingAndIdleChanges()
    {
        using var fixture = new Fixture();
        var source = new Source();
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request());
        source.Emit([0.5f]);

        var recording = recorder.Snapshot;
        var cancellingChanged = recorder.WaitForSnapshotChangeAsync(recording.Revision, CancellationToken.None);
        var discard = recorder.CancelAsync();
        await cancellingChanged.WaitAsync(TimeSpan.FromSeconds(5));
        var cancelling = recorder.Snapshot;
        Assert.Equal(SessionState.Cancelling, cancelling.State);

        var idleChanged = recorder.WaitForSnapshotChangeAsync(cancelling.Revision, CancellationToken.None);
        await discard.WaitAsync(TimeSpan.FromSeconds(5));
        await idleChanged.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly string DirectoryPath = Path.Combine(
            Path.GetTempPath(), "WhisperDeskSnapshotNotificationTests", Guid.NewGuid().ToString("N"));
        internal int Saves;

        internal Fixture() => Directory.CreateDirectory(DirectoryPath);

        internal LiveRecorderCoordinator Create(Source source) => new(
            DirectoryPath,
            () => source,
            (_, _) => { Saves++; return Task.CompletedTask; });

        internal RecorderRequest Request(ITranscriptionProvider? provider = null)
        {
            provider ??= new Provider();
            return new RecorderRequest(
                new RecorderConfiguration("Nemo", "runtime", "model", new string('a', 64)),
                "selected-microphone", "general", [], provider);
        }

        public void Dispose()
        {
            if (!Directory.Exists(DirectoryPath)) return;
            foreach (var path in Directory.GetFiles(DirectoryPath)) File.Delete(path);
            Directory.Delete(DirectoryPath);
        }
    }

    private sealed class Source : IRecorderSource
    {
        private CaptureSamples? _samples;
        internal bool DelayStart;
        internal TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource StartRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task StartAsync(string selectedDevice, CaptureSamples samples, Action fault,
            CancellationToken cancellationToken)
        {
            _samples = samples;
            StartEntered.TrySetResult();
            if (DelayStart) await StartRelease.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        internal void Emit(float[] samples) => _samples!(samples);
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Provider : ITranscriptionProvider
    {
        internal bool DelayTranscription;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ProviderCapabilities Capabilities { get; } = new(
            "snapshot-test", "Snapshot test", ProviderDestination.Local, false, false,
            new HashSet<string>(StringComparer.Ordinal) { "en" });

        public async Task<TranscriptionResult> TranscribeAsync(
            TranscriptionRequest request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            if (DelayTranscription) await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new TranscriptionResult(request.SessionId, "local transcript", Capabilities.Id, 0);
        }
    }
}
