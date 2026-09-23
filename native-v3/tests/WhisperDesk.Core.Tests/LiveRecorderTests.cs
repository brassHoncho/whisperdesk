using System.Runtime.CompilerServices;
using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class LiveRecorderTests
{
    [Fact]
    public async Task StartPublishesAdmissionIdsSynchronouslyBeforeStartedCompletes()
    {
        using var fixture = new Fixture(); var source = new Source { DelayStart = true };
        await using var recorder = fixture.Create(source);
        try
        {
            var started = recorder.StartAsync(fixture.Request());
            var snapshot = recorder.Snapshot;
            Assert.Equal(SessionState.Starting, snapshot.State);
            Assert.NotNull(snapshot.RecordingId);
            Assert.NotNull(snapshot.AttemptId);
            Assert.False(started.IsCompleted);
            source.Release.TrySetResult();
            await started;
        }
        finally { source.Release.TrySetResult(); }
    }

    [Fact]
    public async Task ImmediateSourceFailureResolvesStartedButSnapshotReportsError()
    {
        using var fixture = new Fixture(); var source = new Source { FailStart = true };
        await using var recorder = fixture.Create(source);

        var started = recorder.StartAsync(fixture.Request());
        await started;

        Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
        Assert.NotNull(recorder.Snapshot.RecordingId);
        Assert.Null(recorder.Snapshot.Capture);
        Assert.False(recorder.Snapshot.CanRetry);
    }

    [Fact]
    public async Task StartingCancellationDisposesLateSourceAndRejectsFrames()
    {
        using var fixture = new Fixture();
        var source = new Source { DelayStart = true };
        await using var recorder = fixture.Create(source);
        try
        {
        var start = recorder.StartAsync(fixture.Request());
        await source.Entered.Task;
        Assert.Equal(SessionState.Starting, recorder.Snapshot.State);
        var cancel = recorder.CancelAsync();
        Assert.Equal(SessionState.Cancelling, recorder.Snapshot.State);
        source.Release.TrySetResult();
        await Task.WhenAll(start, cancel).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(source.Stopped);
        Assert.True(source.Disposed);
        Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
        Assert.Equal(0, fixture.Saves);
        }
        finally { source.Release.TrySetResult(); }
    }

    [Fact]
    public async Task NativeReplacesPartialFreezesProfileAndSavesOnce()
    {
        using var fixture = new Fixture();
        var source = new Source();
        var provider = new Provider();
        await using var recorder = fixture.Create(source);
        var entries = new List<VocabularyEntry> { new(1, "work", "hello", "Hello Inc"), new(2, "general", "world", "WRONG") };
        var request = fixture.Request(provider, "work", entries);
        await recorder.StartAsync(request);
        entries.Clear();
        source.Emit([0.2f, -0.2f]);
        await provider.Partial.Task;
        Assert.Equal("hello world", recorder.Snapshot.Partial);
        await Task.WhenAll(recorder.StopAsync(), recorder.StopAsync());
        Assert.Equal("Hello Inc world", recorder.Snapshot.FinalText);
        Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
        Assert.Equal(1, fixture.Saves);
        Assert.Null(recorder.Snapshot.Capture);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task SourceFailureStopsWithoutAnotherClickAndRetryHasFreshAttempt()
    {
        using var fixture = new Fixture();
        var source = new Source(); var provider = new Provider();
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request(provider));
        source.Emit([0.1f, 0.2f]);
        await provider.Partial.Task;
        source.Fail();
        await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(source.Stopped);
        Assert.Equal(SessionState.Error, recorder.Snapshot.State);
        Assert.True(recorder.Snapshot.CanRetry);
        var identity = recorder.Snapshot.RecordingId;
        await recorder.RetryAsync();
        Assert.Equal(2, provider.Attempts.Distinct().Count());
        Assert.Equal(identity, recorder.Snapshot.RecordingId);
        Assert.Equal(1, source.Starts);
        Assert.Equal(1, fixture.Saves);
    }

    [Fact]
    public async Task PrivacyRejectedBeforeSourceCreation()
    {
        using var fixture = new Fixture(); var source = new Source();
        await using var recorder = fixture.Create(source);
        var provider = new Provider { Cloud = true };
        await Assert.ThrowsAsync<TranscriptionException>(() => recorder.StartAsync(fixture.Request(provider)));
        Assert.Equal(0, source.Starts);
        Assert.Empty(Directory.GetFiles(fixture.Directory));
    }

    [Fact]
    public async Task PersistenceFailureKeepsFinalAndRetryDoesNotRerunProvider()
    {
        using var fixture = new Fixture { FailSave = true }; var source = new Source(); var provider = new Provider();
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request(provider));
        source.Emit([0.2f]); await recorder.StopAsync();
        Assert.Equal("hello world", recorder.Snapshot.FinalText);
        Assert.True(recorder.Snapshot.CanRetry);
        fixture.FailSave = false;
        await recorder.RetryAsync();
        Assert.Single(provider.Attempts);
        Assert.Equal(1, fixture.Saves);
    }

    [Fact]
    public async Task FinalOnlyUsesDisposedSpoolAndCompleteCanonicalWav()
    {
        using var fixture = new Fixture(); var source = new Source(); var provider = new Provider { CheckWav = true };
        await using var recorder = fixture.Create(source);
        var request = fixture.Request(provider);
        await recorder.StartAsync(new(request.Configuration, request.Microphone, request.Profile, [], provider));
        source.Emit([0.5f, -0.5f]);
        await recorder.StopAsync();
        Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
        Assert.Equal(2, provider.WavSamples);
        Assert.Equal(1, fixture.Saves);
    }

    [Fact]
    public async Task SlowNativeConsumerLetsStopSealDiskBeforeFinal()
    {
        using var fixture = new Fixture(); var source = new Source(); var provider = new Provider { DelayRead = true };
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request(provider));
        source.Emit([0.5f]);
        var stop = recorder.StopAsync();
        await source.StopEntered.Task;
        Assert.False(stop.IsCompleted);
        provider.ReadRelease.TrySetResult();
        await stop;
        Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
    }

    [Fact]
    public async Task EngineFailureStopsSourceWithoutUserStop()
    {
        using var fixture = new Fixture(); var source = new Source(); var provider = new Provider { FailEngine = true };
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request(provider));
        await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(source.Stopped); Assert.True(source.Disposed);
        Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
        Assert.Null(recorder.Snapshot.Capture);
        Assert.False(recorder.Snapshot.CanRetry);
        Assert.DoesNotContain("secret", recorder.Snapshot.Message);
    }

    [Fact]
    public async Task InvalidMicrophoneSampleIsFailureNotSilence()
    {
        using var fixture = new Fixture(); var source = new Source();
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request());
        source.Emit([float.NaN]);
        await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(source.Stopped);
        Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
        Assert.Null(recorder.Snapshot.Capture);
        Assert.False(recorder.Snapshot.CanRetry);
    }

    [Fact]
    public async Task CancelInvalidatesBeforeLatePersistenceAndDuplicateCancelConverges()
    {
        using var fixture = new Fixture(); var source = new Source();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var recorder = new LiveRecorderCoordinator(fixture.Directory, () => source, async (row, token) =>
        { entered.TrySetResult(); await release.Task; fixture.Saves++; });
        try
        {
            await recorder.StartAsync(fixture.Request()); source.Emit([0.25f]);
            var stop = recorder.StopAsync(); await entered.Task;
            var first = recorder.CancelAsync(); var second = recorder.CancelAsync();
            Assert.Same(first, second);
            Assert.Equal(SessionState.Cancelling, recorder.Snapshot.State);
            release.TrySetResult(); await Task.WhenAll(stop, first, second);
            Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
            // Cancellation suppresses output, but cannot undo a committed history save.
            Assert.True(recorder.Snapshot.HistorySaved);
            Assert.Equal(1, fixture.Saves);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task CancelDuringStartingAndTerminalCloseShareOwnedTeardown()
    {
        using var fixture = new Fixture(); var source = new Source { DelayStart = true };
        var recorder = fixture.Create(source);
        try
        {
            var start = recorder.StartAsync(fixture.Request()); await source.Entered.Task;
            var cancel = recorder.CancelAsync(); var close = recorder.DisposeAsync().AsTask();
            source.Release.TrySetResult(); await Task.WhenAll(start, cancel, close);
            Assert.True(source.Disposed); Assert.Empty(Directory.GetFiles(fixture.Directory));
        }
        finally { source.Release.TrySetResult(); await recorder.DisposeAsync(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SpoolReadOrWriteFailureStopsRealCoordinatorSource(bool readFailure)
    {
        using var fixture = new Fixture(); var source = new Source();
        var hooks = readFailure
            ? new CaptureSpoolTestHooks(BeforeReadAsync: (_, _) => throw new IOException("private read path"))
            : new CaptureSpoolTestHooks(BeforeDataWriteAsync: (_, _) => throw new IOException("private write path"));
        await using var recorder = new LiveRecorderCoordinator(fixture.Directory, () => source, (_, _) => Task.CompletedTask,
            (id, token) => CaptureSpool.CreateForTestingAsync(id, fixture.Directory, hooks: hooks, cancellationToken: token));
        await recorder.StartAsync(fixture.Request()); source.Emit([0.5f]);
        await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(source.Stopped); Assert.Equal(SessionState.Error, recorder.Snapshot.State);
        Assert.DoesNotContain("private", recorder.Snapshot.Message);
    }

    [Fact]
    public async Task UnverifiedCreationNeverBecomesCleanupAuthority()
    {
        using var fixture = new Fixture(); var source = new Source();
        var path = Path.Combine(fixture.Directory, "unverified.tmp"); await File.WriteAllTextAsync(path, "synthetic");
        await using var recorder = new LiveRecorderCoordinator(fixture.Directory, () => source, (_, _) => Task.CompletedTask,
            (_, _) => throw new CaptureException(CaptureErrorCode.WriteFailed, "sanitized", null, new(path)));
        await recorder.StartAsync(fixture.Request()); await recorder.Completion;
        Assert.Equal(0, source.Starts); Assert.Null(recorder.Snapshot.Capture); Assert.False(recorder.Snapshot.CanRetry);
        Assert.Contains("unverified temporary file may remain", recorder.Snapshot.Message);
        await recorder.CancelAsync(); Assert.True(File.Exists(path));
        Assert.Contains("not deleted", recorder.Snapshot.Message);
    }

    [Fact]
    public async Task DeviceFaultDuringStopCannotPublishSuccessfulFinal()
    {
        using var fixture = new Fixture(); var source = new Source { DelayStop = true };
        await using var recorder = fixture.Create(source);
        try
        {
            await recorder.StartAsync(fixture.Request()); source.Emit([0.5f]);
            var stop = recorder.StopAsync(); await source.StopEntered.Task;
            source.Fail(); source.StopRelease.TrySetResult(); await stop;
            Assert.Equal(SessionState.Error, recorder.Snapshot.State);
            Assert.Equal(0, fixture.Saves);
        }
        finally { source.StopRelease.TrySetResult(); }
    }

    [Fact]
    public async Task OverflowStopsSourceAndPreservesAuthoritativeCounts()
    {
        using var fixture = new Fixture(); var source = new Source();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hooks = new CaptureSpoolTestHooks(BeforeDataWriteAsync: async (_, _) => { entered.TrySetResult(); await release.Task; });
        await using var recorder = new LiveRecorderCoordinator(fixture.Directory, () => source, (_, _) => Task.CompletedTask,
            (id, token) => CaptureSpool.CreateForTestingAsync(id, fixture.Directory, new(1), hooks, token));
        try
        {
            await recorder.StartAsync(fixture.Request()); source.Emit([0.1f]); await entered.Task;
            source.Emit([0.2f]); source.Emit([0.3f]);
            await source.StopEntered.Task; release.TrySetResult(); await recorder.Completion;
            Assert.Equal(SessionState.Error, recorder.Snapshot.State);
            Assert.Equal(CaptureErrorCode.QueueOverflow, recorder.Snapshot.Capture!.ErrorCode);
            Assert.Equal(2, recorder.Snapshot.Capture.AcceptedSamples);
            Assert.True(recorder.Snapshot.Capture.CommittedSamples <= 2);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task OldCallbackCannotModifyNewSession()
    {
        using var fixture = new Fixture(); var source = new Source();
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request());
        var staleCallback = source.Sink;
        await recorder.CancelAsync();
        await recorder.StartAsync(fixture.Request());
        staleCallback!([0.9f]);
        Assert.Equal(0, recorder.Snapshot.AcceptedSamples);
        source.Emit([0.2f]); await recorder.StopAsync();
        Assert.Equal(1, recorder.Snapshot.AcceptedSamples);
    }

    [Fact]
    public async Task ExplicitDiscardCanRetryAfterSharingConflictEnds()
    {
        using var fixture = new Fixture { FailSave = true }; var source = new Source();
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request()); source.Emit([0.5f]); await recorder.StopAsync();
        var artifact = recorder.Snapshot.Capture!.Artifact;
        using (var reader = File.Open(artifact.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await recorder.CancelAsync(); Assert.Equal(SessionState.Error, recorder.Snapshot.State);
        }
        await recorder.CancelAsync();
        Assert.Equal(SessionState.Idle, recorder.Snapshot.State); Assert.False(File.Exists(artifact.Path));
    }

    [Fact]
    public async Task RetryRejectsReplacementBeforeInvokingProvider()
    {
        using var fixture = new Fixture(); var source = new Source(); var provider = new Provider();
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request(provider)); source.Emit([0.5f]); await provider.Partial.Task;
        source.Fail(); await recorder.Completion;
        var artifact = recorder.Snapshot.Capture!.Artifact;
        File.Move(artifact.Path, artifact.Path + ".original"); await File.WriteAllTextAsync(artifact.Path, "replacement");
        await recorder.RetryAsync();
        Assert.Single(provider.Attempts); Assert.Equal(SessionState.Error, recorder.Snapshot.State);
        Assert.Equal("replacement", await File.ReadAllTextAsync(artifact.Path));
    }

    [Fact]
    public async Task FaultDuringSourceDisposalCannotPublishFinal()
    {
        using var fixture = new Fixture(); var source = new Source { FaultOnDispose = true };
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request()); source.Emit([0.4f]); await recorder.StopAsync();
        Assert.Equal(SessionState.Error, recorder.Snapshot.State);
        Assert.Equal(0, fixture.Saves);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HealthyActiveCloseDiscardsCancelledCapture(bool includeSample)
    {
        using var fixture = new Fixture(); var source = new Source();
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request()); if (includeSample) source.Emit([0.4f]);
        await recorder.DisposeAsync();
        Assert.True(source.Disposed); Assert.Empty(Directory.GetFiles(fixture.Directory));
        Assert.Null(recorder.Snapshot.Capture); Assert.Equal(0, fixture.Saves);
    }

    [Fact]
    public async Task CloseRetriesExplicitDiscardAfterSharingConflictEnds()
    {
        using var fixture = new Fixture { FailSave = true }; var source = new Source();
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request()); source.Emit([0.5f]); await recorder.StopAsync();
        var artifact = recorder.Snapshot.Capture!.Artifact;
        using (var reader = File.Open(artifact.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
            await recorder.CancelAsync();
        Assert.True(File.Exists(artifact.Path));
        await recorder.DisposeAsync();
        Assert.False(File.Exists(artifact.Path)); Assert.Null(recorder.Snapshot.Capture);
    }

    [Fact]
    public async Task ClosePreservesRealSourceFailureEvenIfFaultArrivesDuringTeardown()
    {
        using var fixture = new Fixture(); var source = new Source { FaultOnDispose = true };
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request()); source.Emit([0.4f]);
        await recorder.DisposeAsync();
        Assert.NotNull(recorder.Snapshot.Capture);
        Assert.True(File.Exists(recorder.Snapshot.Capture.Artifact.Path));
        Assert.Contains("retained", recorder.Snapshot.Message);
    }

    [Fact]
    public async Task FailedShutdownCleanupPublishesSanitizedPreservation()
    {
        using var fixture = new Fixture { FailSave = true }; var source = new Source();
        await using var recorder = fixture.Create(source);
        await recorder.StartAsync(fixture.Request()); source.Emit([0.5f]); await recorder.StopAsync();
        var artifact = recorder.Snapshot.Capture!.Artifact;
        using var reader = File.Open(artifact.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
        await recorder.CancelAsync(); await recorder.DisposeAsync();
        Assert.True(File.Exists(artifact.Path));
        Assert.Contains("during close", recorder.Snapshot.Message);
        Assert.Contains("preserved", recorder.Snapshot.Message);
        Assert.DoesNotContain(artifact.Path, recorder.Snapshot.Message);
        Assert.Equal(recorder.Snapshot.Message, recorder.Snapshot.ShutdownPreservation);
    }

    [Fact]
    public async Task SavedAudioCleanupFailureOnCloseIsReported()
    {
        using var fixture = new Fixture(); var source = new Source(); FileStream? sharingConflict = null;
        await using var recorder = new LiveRecorderCoordinator(fixture.Directory, () => source, (_, _) =>
        {
            sharingConflict = File.Open(Directory.GetFiles(fixture.Directory).Single(), FileMode.Open, FileAccess.Read, FileShare.Read);
            return Task.CompletedTask;
        });
        try
        {
            await recorder.StartAsync(fixture.Request()); source.Emit([0.5f]); await recorder.StopAsync();
            Assert.True(recorder.Snapshot.HistorySaved);
            var artifact = recorder.Snapshot.Capture!.Artifact;
            await recorder.DisposeAsync();
            Assert.True(File.Exists(artifact.Path));
            Assert.Contains("during close", recorder.Snapshot.ShutdownPreservation);
            Assert.DoesNotContain(artifact.Path, recorder.Snapshot.ShutdownPreservation);
        }
        finally { sharingConflict?.Dispose(); }
    }

    [Fact]
    public async Task HealthyStartingCloseDisposesLateSourceAndDiscardsEmptyArtifact()
    {
        using var fixture = new Fixture(); var source = new Source { DelayStart = true };
        await using var recorder = fixture.Create(source);
        try
        {
            var start = recorder.StartAsync(fixture.Request()); await source.Entered.Task;
            var close = recorder.DisposeAsync().AsTask();
            source.Release.TrySetResult(); await Task.WhenAll(start, close);
            Assert.True(source.Disposed); Assert.Empty(Directory.GetFiles(fixture.Directory));
            Assert.Null(recorder.Snapshot.ShutdownPreservation);
        }
        finally { source.Release.TrySetResult(); }
    }

    internal sealed class Fixture : IDisposable
    {
        internal readonly string Directory = Path.Combine(Path.GetTempPath(), "WhisperDeskLiveTests", Guid.NewGuid().ToString("N"));
        internal int Saves; internal bool FailSave;
        internal Fixture() => System.IO.Directory.CreateDirectory(Directory);
        internal LiveRecorderCoordinator Create(Source source) => new(Directory, () => source, (row, token) =>
        { if (FailSave) throw new IOException("private path"); Saves++; return Task.CompletedTask; });
        internal RecorderRequest Request(Provider? provider = null, string profile = "general", IReadOnlyList<VocabularyEntry>? entries = null)
        {
            provider ??= new();
            return new(new("NemoNative", "cli", "model", new string('a', 64), "host", "runtime", 123, -1), "selected-mic", profile, entries ?? [], provider, provider);
        }
        public void Dispose() { foreach (var file in System.IO.Directory.GetFiles(Directory)) File.Delete(file); System.IO.Directory.Delete(Directory); }
    }
    internal sealed class Source : IRecorderSource
    {
        private CaptureSamples? _samples; private Action? _fault;
        internal CaptureSamples? Sink => _samples;
        internal bool DelayStart, DelayStop, Stopped, Disposed, FaultOnDispose, FailStart; internal int Starts;
        internal TaskCompletionSource StopRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously), Release = new(TaskCreationOptions.RunContinuationsAsynchronously), StopEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task StartAsync(string device, CaptureSamples samples, Action fault, CancellationToken token)
        { Starts++; _samples = samples; _fault = fault; Entered.TrySetResult(); if (FailStart) throw new IOException("private start"); if (DelayStart) await Release.Task; }
        internal void Emit(float[] samples) => _samples!(samples);
        internal void Fail() => _fault!();
        public async Task StopAsync() { Stopped = true; StopEntered.TrySetResult(); if (DelayStop) await StopRelease.Task; }
        public ValueTask DisposeAsync() { if (!Disposed && FaultOnDispose) _fault!(); Disposed = true; return ValueTask.CompletedTask; }
    }
    internal sealed class Provider : IStreamingTranscriptionProvider, ITranscriptionProvider
    {
        internal bool Cloud, CheckWav, DelayRead, FailEngine;
        internal long WavSamples;
        internal TaskCompletionSource ReadRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<Guid> Attempts = [];
        internal TaskCompletionSource Partial = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ProviderCapabilities Capabilities => new("fake", "fake", Cloud ? ProviderDestination.Cloud : ProviderDestination.Local, true, false, new HashSet<string> { "en" });
        public async IAsyncEnumerable<StreamingRevision> StreamAsync(StreamingRequest request, IAsyncEnumerable<ReadOnlyMemory<byte>> frames, [EnumeratorCancellation] CancellationToken token = default)
        {
            Attempts.Add(request.SessionId);
            if (FailEngine) throw new IOException("secret engine path");
            if (DelayRead) await ReadRelease.Task.WaitAsync(token);
            await foreach (var frame in frames.WithCancellation(token))
            { yield return new(request.SessionId, "hello", false); yield return new(request.SessionId, "hello world", false); Partial.TrySetResult(); }
            yield return new(request.SessionId, "hello world", true);
        }
        public async Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken token)
        {
            Attempts.Add(request.SessionId);
            if (CheckWav) { await using var wav = CanonicalWav.Open(request.AudioPath); WavSamples = wav.TotalSamples; }
            return new(request.SessionId, "hello world", "fake", 0);
        }
    }
}
