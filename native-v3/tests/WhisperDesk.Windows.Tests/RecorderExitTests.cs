using WhisperDesk.Core;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class RecorderExitTests
{
    [Fact]
    public async Task StaleIdsAndPriorAttemptCannotSettleCurrentRecording()
    {
        using var fixture = new Fixture();
        var first = new Source();
        var second = new Source();
        var sources = new Queue<IRecorderSource>([first, second]);
        await using var recorder = fixture.Create(() => sources.Dequeue());
        await recorder.StartAsync(fixture.Request()).WaitAsync(TimeSpan.FromSeconds(5));
        var firstIdentity = recorder.Snapshot;

        Assert.False(await recorder.SettleForExitAsync(Guid.NewGuid(), firstIdentity.AttemptId!.Value, discard: true));
        Assert.False(await recorder.SettleForExitAsync(firstIdentity.RecordingId!.Value, Guid.NewGuid(), discard: false));
        Assert.Equal(SessionState.Recording, recorder.Snapshot.State);
        Assert.False(first.Stopped);

        Assert.True(await recorder.SettleForExitAsync(
            firstIdentity.RecordingId.Value, firstIdentity.AttemptId.Value, discard: true).WaitAsync(TimeSpan.FromSeconds(5)));
        await recorder.StartAsync(fixture.Request()).WaitAsync(TimeSpan.FromSeconds(5));
        var secondIdentity = recorder.Snapshot;
        Assert.NotEqual(firstIdentity.RecordingId, secondIdentity.RecordingId);

        Assert.False(await recorder.SettleForExitAsync(
            firstIdentity.RecordingId.Value, firstIdentity.AttemptId.Value, discard: true));
        Assert.Equal(secondIdentity.RecordingId, recorder.Snapshot.RecordingId);
        Assert.Equal(SessionState.Recording, recorder.Snapshot.State);
        Assert.False(second.Stopped);

        await recorder.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await recorder.SettleForExitAsync(
            secondIdentity.RecordingId!.Value, secondIdentity.AttemptId!.Value, discard: true));
    }

    [Fact]
    public async Task FinishStopsProcessesAndReturnsTrueOnlyAfterSavedCompletion()
    {
        using var fixture = new Fixture();
        var source = new Source();
        await using var recorder = fixture.Create(() => source);
        await recorder.StartAsync(fixture.Request()).WaitAsync(TimeSpan.FromSeconds(5));
        source.Emit(Speech());
        var identity = recorder.Snapshot;

        var settled = await recorder.SettleForExitAsync(
            identity.RecordingId!.Value, identity.AttemptId!.Value, discard: false).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(settled);
        Assert.True(source.Stopped);
        Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
        Assert.True(recorder.Snapshot.HistorySaved);
        Assert.Null(recorder.Snapshot.Capture);
        Assert.Equal(1, fixture.Saves);
    }

    [Fact]
    public async Task FinishAwaitsInFlightTranscription()
    {
        using var fixture = new Fixture();
        var source = new Source();
        var provider = new Provider { Delay = true };
        await using var recorder = fixture.Create(() => source);
        await recorder.StartAsync(fixture.Request(provider)).WaitAsync(TimeSpan.FromSeconds(5));
        source.Emit(Speech());
        var identity = recorder.Snapshot;

        var settlement = recorder.SettleForExitAsync(
            identity.RecordingId!.Value, identity.AttemptId!.Value, discard: false);
        await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SessionState.Transcribing, recorder.Snapshot.State);
        Assert.False(settlement.IsCompleted);

        provider.Release.TrySetResult();
        Assert.True(await settlement.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(recorder.Snapshot.HistorySaved);
    }

    [Fact]
    public async Task FailedFinishReturnsFalseAndRetainsRecoverableAudio()
    {
        using var fixture = new Fixture();
        var source = new Source();
        var provider = new Provider { Fail = true };
        await using var recorder = fixture.Create(() => source);
        await recorder.StartAsync(fixture.Request(provider)).WaitAsync(TimeSpan.FromSeconds(5));
        source.Emit(Speech());
        var identity = recorder.Snapshot;

        Assert.False(await recorder.SettleForExitAsync(
            identity.RecordingId!.Value, identity.AttemptId!.Value, discard: false).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(SessionState.Error, recorder.Snapshot.State);
        Assert.NotNull(recorder.Snapshot.Capture);
        Assert.False(recorder.Snapshot.HistorySaved);
        Assert.Equal(0, fixture.Saves);
    }

    [Fact]
    public async Task DiscardUnsavedRecordingRemovesCaptureWithoutSaving()
    {
        using var fixture = new Fixture();
        var source = new Source();
        await using var recorder = fixture.Create(() => source);
        await recorder.StartAsync(fixture.Request()).WaitAsync(TimeSpan.FromSeconds(5));
        source.Emit(Speech());
        var identity = recorder.Snapshot;

        Assert.True(await recorder.SettleForExitAsync(
            identity.RecordingId!.Value, identity.AttemptId!.Value, discard: true).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
        Assert.Null(recorder.Snapshot.Capture);
        Assert.False(recorder.Snapshot.HistorySaved);
        Assert.Equal(0, fixture.Saves);
        Assert.Empty(Directory.GetFiles(fixture.DirectoryPath));
    }

    [Fact]
    public async Task LateDiscardNeverErasesHistoryAfterCommitWins()
    {
        using var fixture = new Fixture { DelaySave = true };
        var source = new Source();
        await using var recorder = fixture.Create(() => source);
        await recorder.StartAsync(fixture.Request()).WaitAsync(TimeSpan.FromSeconds(5));
        source.Emit(Speech());
        var identity = recorder.Snapshot;
        var ordinaryStop = recorder.StopAsync();
        await fixture.SaveEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var discard = recorder.SettleForExitAsync(
            identity.RecordingId!.Value, identity.AttemptId!.Value, discard: true);
        Assert.False(discard.IsCompleted);
        fixture.SaveRelease.TrySetResult();
        await ordinaryStop.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await discard.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(recorder.Snapshot.HistorySaved);
        Assert.Null(recorder.Snapshot.Capture);
        Assert.Equal(1, fixture.Saves);
    }

    [Fact]
    public async Task RetryChangesAttemptAndRejectsDiscardFromPriorAttemptOfSameRecording()
    {
        using var fixture = new Fixture();
        var source = new Source();
        var provider = new Provider { Fail = true };
        await using var recorder = fixture.Create(() => source);
        await recorder.StartAsync(fixture.Request(provider)).WaitAsync(TimeSpan.FromSeconds(5));
        source.Emit(Speech());
        await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var failed = recorder.Snapshot;
        Assert.True(failed.CanRetry);
        Assert.NotNull(failed.Capture);

        provider.Fail = false;
        provider.Delay = true;
        var retry = recorder.RetryAsync();
        await provider.RetryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var current = recorder.Snapshot;
        Assert.Equal(failed.RecordingId, current.RecordingId);
        Assert.NotEqual(failed.AttemptId, current.AttemptId);

        Assert.False(await recorder.SettleForExitAsync(
            failed.RecordingId!.Value, failed.AttemptId!.Value, discard: true));
        Assert.False(retry.IsCompleted);
        Assert.Equal(current.AttemptId, recorder.Snapshot.AttemptId);

        provider.Release.TrySetResult();
        await retry.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(recorder.Snapshot.HistorySaved);
    }

    [Fact]
    public async Task DiscardReturnsFalseWhenSourceTeardownCannotBeConfirmed()
    {
        using var fixture = new Fixture();
        var source = new Source { FailStop = true };
        await using var recorder = fixture.Create(() => source);
        await recorder.StartAsync(fixture.Request()).WaitAsync(TimeSpan.FromSeconds(5));
        source.Emit(Speech());
        var identity = recorder.Snapshot;

        Assert.False(await recorder.SettleForExitAsync(
            identity.RecordingId!.Value, identity.AttemptId!.Value, discard: true).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(source.StopCalls > 0);
        Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
        Assert.Null(recorder.Snapshot.Capture);
        Assert.Equal(0, fixture.Saves);
    }

    [Fact]
    public async Task FinishDuringExistingCancelWaitsOwnedDiscardAndAcceptsCleanIdle()
    {
        using var fixture = new Fixture();
        var source = new Source { DelayStop = true };
        await using var recorder = fixture.Create(() => source);
        await recorder.StartAsync(fixture.Request()).WaitAsync(TimeSpan.FromSeconds(5));
        source.Emit(Speech());
        var identity = recorder.Snapshot;

        var cancel = recorder.CancelAsync();
        await source.StopEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var settlement = recorder.SettleForExitAsync(
            identity.RecordingId!.Value, identity.AttemptId!.Value, discard: false);
        Assert.False(cancel.IsCompleted);
        Assert.False(settlement.IsCompleted);

        source.StopRelease.TrySetResult();
        await cancel.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await settlement.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
        Assert.Null(recorder.Snapshot.Capture);
        Assert.Equal(0, fixture.Saves);
    }

    private static float[] Speech() => Enumerable.Repeat(0.5f, 16_000).ToArray();

    private sealed class Fixture : IDisposable
    {
        internal string DirectoryPath { get; } = Path.Combine(
            Path.GetTempPath(), "WhisperDeskRecorderExitTests", Guid.NewGuid().ToString("N"));
        internal bool DelaySave;
        internal int Saves;
        internal TaskCompletionSource SaveEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SaveRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Fixture() => Directory.CreateDirectory(DirectoryPath);

        internal LiveRecorderCoordinator Create(Func<IRecorderSource> sourceFactory) => new(
            DirectoryPath, sourceFactory, async (_, token) =>
            {
                SaveEntered.TrySetResult();
                // Model a store commit that has already crossed its cancellation boundary.
                if (DelaySave) await SaveRelease.Task.ConfigureAwait(false);
                Saves++;
            });

        internal RecorderRequest Request(ITranscriptionProvider? provider = null) => new(
            new RecorderConfiguration("Nemo", "runtime", "model", new string('a', 64)),
            "selected-microphone", "general", [], provider ?? new Provider());

        public void Dispose()
        {
            SaveRelease.TrySetResult();
            if (!Directory.Exists(DirectoryPath)) return;
            foreach (var path in Directory.GetFiles(DirectoryPath)) File.Delete(path);
            Directory.Delete(DirectoryPath);
        }
    }

    private sealed class Source : IRecorderSource
    {
        private CaptureSamples? _samples;
        internal bool Stopped;
        internal bool DelayStop;
        internal bool FailStop;
        internal int StopCalls;
        internal TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource StopRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartAsync(string selectedDevice, CaptureSamples samples, Action fault,
            CancellationToken cancellationToken)
        {
            _samples = samples;
            return Task.CompletedTask;
        }

        internal void Emit(float[] samples) => _samples!(samples);
        public async Task StopAsync()
        {
            StopCalls++;
            Stopped = true;
            StopEntered.TrySetResult();
            if (DelayStop) await StopRelease.Task.ConfigureAwait(false);
            if (FailStop) throw new IOException("source stop failed");
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Provider : ITranscriptionProvider
    {
        internal bool Delay;
        internal bool Fail;
        internal int Calls;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource RetryEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ProviderCapabilities Capabilities { get; } = new(
            "exit-test", "Exit test", ProviderDestination.Local, false, false,
            new HashSet<string>(StringComparer.Ordinal) { "en" });

        public async Task<TranscriptionResult> TranscribeAsync(
            TranscriptionRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            Entered.TrySetResult();
            if (Calls == 2) RetryEntered.TrySetResult();
            if (Delay) await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (Fail) throw new IOException("transcription failed");
            return new(request.SessionId, "local transcript", Capabilities.Id, 0);
        }
    }
}
