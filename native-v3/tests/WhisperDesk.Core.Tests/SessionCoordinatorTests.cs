using WhisperDesk.Core;

namespace WhisperDesk.Core.Tests;

public class SessionCoordinatorTests
{
    [Fact]
    public void RepeatedStartIsRejected()
    {
        var coordinator = new SessionCoordinator(); coordinator.StartRecording();
        Assert.Throws<InvalidOperationException>(() => coordinator.StartRecording());
    }

    [Fact]
    public async Task CompletionUsesMatchingSessionAndOverlapIsRejected()
    {
        var provider = new ControlledProvider(); var coordinator = new SessionCoordinator();
        var id = coordinator.StartRecording();
        var pending = coordinator.StopAndTranscribeAsync("C:\\audio.wav", provider);
        Assert.Throws<InvalidOperationException>(() => coordinator.StartRecording());
        provider.Complete(new(id, "hello", "test", 4));
        Assert.Equal("hello", (await pending)!.Text);
        Assert.Equal(SessionState.Completed, coordinator.Snapshot.State);
    }

    [Fact]
    public async Task CancellationInvalidatesAndSuppressesLateCompletion()
    {
        var provider = new ControlledProvider(ignoreCancellation: true); var coordinator = new SessionCoordinator();
        var id = coordinator.StartRecording(); var pending = coordinator.StopAndTranscribeAsync("C:\\audio.wav", provider);
        coordinator.Cancel();
        provider.Complete(new(id, "late", "test", 10));
        Assert.Null(await pending);
        Assert.Null(coordinator.Snapshot.Result);
        Assert.Equal(SessionState.Idle, coordinator.Snapshot.State);
        Assert.NotEqual(id, coordinator.StartRecording());
    }

    [Fact]
    public void CancellingRecordingReturnsToIdleAndAllowsNewSession()
    {
        var coordinator = new SessionCoordinator(); var first = coordinator.StartRecording();
        coordinator.Cancel();
        Assert.Equal(SessionState.Idle, coordinator.Snapshot.State);
        Assert.NotEqual(first, coordinator.StartRecording());
    }

    [Fact]
    public async Task ExternalCancellationSuppressesProviderThatIgnoresToken()
    {
        var provider = new ControlledProvider(ignoreCancellation: true); var coordinator = new SessionCoordinator();
        var id = coordinator.StartRecording(); using var cancellation = new CancellationTokenSource();
        var pending = coordinator.StopAndTranscribeAsync("C:\\audio.wav", provider, cancellationToken: cancellation.Token);
        cancellation.Cancel(); provider.Complete(new(id, "late external", "test", 11));
        Assert.Null(await pending); Assert.Equal(SessionState.Idle, coordinator.Snapshot.State);
    }

    [Fact]
    public void ChangedCallbackCanReenterCoordinator()
    {
        var coordinator = new SessionCoordinator(); var states = new List<SessionState>();
        coordinator.Changed += (_, _) => states.Add(coordinator.Snapshot.State);
        coordinator.StartRecording(); coordinator.Cancel();
        Assert.Equal(new[] { SessionState.Recording, SessionState.Cancelling, SessionState.Idle }, states);
        Assert.Equal(3, coordinator.Snapshot.Revision);
    }

    [Fact]
    public void SnapshotRevisionMatchesLatestPublishedRevision()
    {
        var coordinator = new SessionCoordinator(); long published = -1;
        coordinator.Changed += (_, snapshot) => published = snapshot.Revision;
        coordinator.StartRecording();
        Assert.True(published > 0); Assert.Equal(published, coordinator.Snapshot.Revision);
    }

    [Fact]
    public async Task ReentrantSubscriberDoesNotDeliverStaleStateToLaterSubscriber()
    {
        var provider = new ControlledProvider(ignoreCancellation: true); var coordinator = new SessionCoordinator();
        var observedBySecond = new List<SessionState>();
        coordinator.Changed += (_, snapshot) => { if (snapshot.State == SessionState.Transcribing) coordinator.Cancel(); };
        coordinator.Changed += (_, snapshot) => observedBySecond.Add(snapshot.State);
        var id = coordinator.StartRecording(); var pending = coordinator.StopAndTranscribeAsync("C:\\audio.wav", provider);
        provider.Complete(new(id, "late", "test", 1)); await pending;
        Assert.Equal(new[] { SessionState.Recording, SessionState.Transcribing, SessionState.Cancelling, SessionState.Idle }, observedBySecond);
    }

    [Fact]
    public async Task ProviderErrorsEnterErrorState()
    {
        var coordinator = new SessionCoordinator(); coordinator.StartRecording();
        await Assert.ThrowsAsync<TranscriptionException>(() => coordinator.StopAndTranscribeAsync("C:\\audio.wav", new FailingProvider()));
        Assert.Equal(SessionState.Error, coordinator.Snapshot.State);
        Assert.Null(coordinator.Snapshot.Error!.InnerException);
        Assert.DoesNotContain("secret transcript", coordinator.Snapshot.Error.ToString());
    }

    [Fact]
    public async Task TypedProviderErrorMessageIsAlsoSanitized()
    {
        var coordinator = new SessionCoordinator(); coordinator.StartRecording();
        var error = await Assert.ThrowsAsync<TranscriptionException>(() => coordinator.StopAndTranscribeAsync("C:\\audio.wav", new LeakyTypedProvider()));
        Assert.Equal(TranscriptionErrorCode.ProviderFailed, error.Code);
        Assert.DoesNotContain("dictated secret", error.ToString()); Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task MismatchedProviderSessionIdIsRejected()
    {
        var provider = new ControlledProvider(); var coordinator = new SessionCoordinator();
        coordinator.StartRecording(); var pending = coordinator.StopAndTranscribeAsync("C:\\audio.wav", provider);
        provider.Complete(new(Guid.NewGuid(), "wrong", "test", 1));
        var error = await Assert.ThrowsAsync<TranscriptionException>(() => pending);
        Assert.Equal(TranscriptionErrorCode.ProviderFailed, error.Code);
        Assert.Equal(SessionState.Error, coordinator.Snapshot.State);
    }

    [Fact]
    public async Task CloudWithoutProviderSpecificSessionConsentIsDenied()
    {
        var coordinator = new SessionCoordinator(new LocalOnlyProviderPolicy()); coordinator.StartRecording();
        var error = await Assert.ThrowsAsync<TranscriptionException>(() => coordinator.StopAndTranscribeAsync("C:\\audio.wav", new CloudProvider()));
        Assert.Equal(TranscriptionErrorCode.PrivacyDenied, error.Code);
    }

    private sealed class ControlledProvider(bool ignoreCancellation = false) : ITranscriptionProvider
    {
        private readonly TaskCompletionSource<TranscriptionResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ProviderCapabilities Capabilities { get; } = new("test", "Test", ProviderDestination.Local, false, false, new HashSet<string> { "en" });
        public void Complete(TranscriptionResult result) => _completion.SetResult(result);
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken token) =>
            ignoreCancellation ? _completion.Task : _completion.Task.WaitAsync(token);
    }
    private sealed class FailingProvider : ITranscriptionProvider
    {
        public ProviderCapabilities Capabilities { get; } = new("fail", "Fail", ProviderDestination.Local, false, false, new HashSet<string> { "en" });
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken token) => throw new InvalidOperationException("secret transcript");
    }
    private sealed class CloudProvider : ITranscriptionProvider
    {
        public ProviderCapabilities Capabilities { get; } = new("cloud", "Cloud", ProviderDestination.Cloud, false, false, new HashSet<string> { "en" });
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken token) => throw new Xunit.Sdk.XunitException("must not launch");
    }
    private sealed class LeakyTypedProvider : ITranscriptionProvider
    {
        public ProviderCapabilities Capabilities { get; } = new("leaky", "Leaky", ProviderDestination.Local, false, false, new HashSet<string> { "en" });
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken token) =>
            throw new TranscriptionException(TranscriptionErrorCode.ProviderFailed, "dictated secret");
    }
}
