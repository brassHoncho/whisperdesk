using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public sealed class MicrophonePermissionRecorderTests
{
    [Fact]
    public async Task EmptyPermissionDenialIsDeletedAndASecondManualStartCanRecord()
    {
        using var fixture = new LiveRecorderTests.Fixture();
        var denied = new PermissionSource(fixture.Directory) { Failure = PermissionFailure.AccessDenied };
        var healthy = new PermissionSource(fixture.Directory);
        var sources = new Queue<IRecorderSource>([denied, healthy]);
        await using var recorder = Create(fixture, () => sources.Dequeue());

        await recorder.StartAsync(fixture.Request());
        await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(denied.StartEntered.Task.IsCompletedSuccessfully);
        Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
        Assert.True(recorder.Snapshot.MicrophoneAccessDenied);
        Assert.Null(recorder.Snapshot.Capture);
        Assert.Empty(Directory.GetFiles(fixture.Directory));
        Assert.Contains("Microphone access was denied", recorder.Snapshot.Message);

        await recorder.StartAsync(fixture.Request());
        Assert.Equal(SessionState.Recording, recorder.Snapshot.State);
        Assert.False(recorder.Snapshot.MicrophoneAccessDenied);
        healthy.Emit([0.25f]);
        await recorder.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SessionState.Completed, recorder.Snapshot.State);
    }

    [Fact]
    public async Task GenericStartFailureDoesNotClaimPermissionDenial()
    {
        using var fixture = new LiveRecorderTests.Fixture();
        var source = new PermissionSource(fixture.Directory) { Failure = PermissionFailure.Generic };
        await using var recorder = Create(fixture, () => source);

        await recorder.StartAsync(fixture.Request());
        await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(source.StartEntered.Task.IsCompletedSuccessfully);
        Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
        Assert.False(recorder.Snapshot.MicrophoneAccessDenied);
        Assert.Null(recorder.Snapshot.Capture);
        Assert.False(recorder.Snapshot.CanRetry);
    }

    [Fact]
    public async Task PermissionDenialAfterAcceptingSamplesRetainsOwnedCapture()
    {
        using var fixture = new LiveRecorderTests.Fixture();
        var source = new PermissionSource(fixture.Directory) { Failure = PermissionFailure.AccessDenied, EmitBeforeFailure = true };
        await using var recorder = Create(fixture, () => source);

        await recorder.StartAsync(fixture.Request());
        await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(source.StartEntered.Task.IsCompletedSuccessfully);
        Assert.True(recorder.Snapshot.MicrophoneAccessDenied);
        Assert.NotNull(recorder.Snapshot.Capture);
        Assert.True(recorder.Snapshot.Capture!.AcceptedSamples > 0);
        Assert.True(File.Exists(recorder.Snapshot.Capture.Artifact.Path));
    }

    [Fact]
    public async Task SharingConflictPreservesEmptyDeniedCapture()
    {
        using var fixture = new LiveRecorderTests.Fixture();
        var source = new PermissionSource(fixture.Directory) { Failure = PermissionFailure.AccessDenied, HoldArtifactOpen = true };
        await using var recorder = Create(fixture, () => source);
        try
        {
            await recorder.StartAsync(fixture.Request());
            await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(source.StartEntered.Task.IsCompletedSuccessfully);
            Assert.True(recorder.Snapshot.MicrophoneAccessDenied);
            Assert.NotNull(recorder.Snapshot.Capture);
            Assert.True(File.Exists(recorder.Snapshot.Capture!.Artifact.Path));
        }
        finally
        {
            source.ReleaseArtifact();
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task TeardownFailurePreservesCaptureAndPermissionState(bool failStop, bool failDispose)
    {
        using var fixture = new LiveRecorderTests.Fixture();
        var source = new PermissionSource(fixture.Directory)
        {
            Failure = PermissionFailure.AccessDenied,
            FailStop = failStop,
            FailDispose = failDispose
        };
        await using var recorder = Create(fixture, () => source);

        await recorder.StartAsync(fixture.Request());
        await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(source.StartEntered.Task.IsCompletedSuccessfully);
        Assert.True(recorder.Snapshot.MicrophoneAccessDenied);
        Assert.NotNull(recorder.Snapshot.Capture);
        Assert.True(File.Exists(recorder.Snapshot.Capture!.Artifact.Path));
    }

    [Fact]
    public async Task CancellationBeforeLatePermissionFailureDoesNotLatchPermissionState()
    {
        using var fixture = new LiveRecorderTests.Fixture();
        var source = new PermissionSource(fixture.Directory) { Failure = PermissionFailure.AccessDenied, DelayFailure = true };
        await using var recorder = Create(fixture, () => source);
        try
        {
            var start = recorder.StartAsync(fixture.Request());
            await source.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var cancel = recorder.CancelAsync();
            source.ReleaseStart.TrySetResult();
            await Task.WhenAll(start, cancel).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(recorder.Snapshot.MicrophoneAccessDenied);
            Assert.Equal(SessionState.Idle, recorder.Snapshot.State);
        }
        finally
        {
            source.ReleaseStart.TrySetResult();
        }
    }

    private static LiveRecorderCoordinator Create(LiveRecorderTests.Fixture fixture, Func<IRecorderSource> sourceFactory) =>
        new(fixture.Directory, sourceFactory, (_, _) => Task.CompletedTask);

    private enum PermissionFailure { None, AccessDenied, Generic }

    private sealed class PermissionSource : IRecorderSource
    {
        private readonly string _directory;
        private CaptureSamples? _samples;
        private FileStream? _artifactLease;

        internal PermissionSource(string directory) => _directory = directory;

        internal PermissionFailure Failure { get; init; }
        internal bool EmitBeforeFailure { get; init; }
        internal bool HoldArtifactOpen { get; init; }
        internal bool DelayFailure { get; init; }
        internal bool FailStop { get; init; }
        internal bool FailDispose { get; init; }
        internal TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task StartAsync(string device, CaptureSamples samples, Action fault, CancellationToken token)
        {
            _samples = samples;
            StartEntered.TrySetResult();
            if (DelayFailure) await ReleaseStart.Task.ConfigureAwait(false);
            if (EmitBeforeFailure) samples([0.2f]);
            if (HoldArtifactOpen)
            {
                var path = Directory.GetFiles(_directory).Single();
                _artifactLease = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            }
            if (Failure == PermissionFailure.AccessDenied)
                throw new TranscriptionException(TranscriptionErrorCode.MicrophoneAccessDenied, "denied");
            if (Failure == PermissionFailure.Generic)
                throw new IOException("generic failure");
        }

        internal void Emit(float[] samples) => _samples!(samples);

        public Task StopAsync() => FailStop ? Task.FromException(new IOException("stop failure")) : Task.CompletedTask;

        public ValueTask DisposeAsync() => FailDispose
            ? ValueTask.FromException(new IOException("dispose failure"))
            : ValueTask.CompletedTask;

        internal void ReleaseArtifact()
        {
            _artifactLease?.Dispose();
            _artifactLease = null;
        }
    }
}
