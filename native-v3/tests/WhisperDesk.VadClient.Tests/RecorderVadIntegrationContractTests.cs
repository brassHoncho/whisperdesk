using WhisperDesk.Core;

namespace WhisperDesk.VadClient.Tests;

public sealed class RecorderVadIntegrationContractTests
{
    [Fact]
    public void Existing_request_defaults_to_disabled_manual_vad_and_snapshot_defaults_are_safe()
    {
        var provider = new ContractProvider();
        var request = new RecorderRequest(
            new("NemoNative", "cli", "model", new string('a', 64), "host", "runtime", 123, -1),
            "selected-mic",
            "general",
            [],
            provider);
        var snapshot = new RecorderSnapshot(null, null, SessionState.Idle, 0);

        Assert.Same(RecorderVadOptions.Disabled, request.VadOptions);
        Assert.Equal(RecordingOrigin.Manual, request.Origin);
        Assert.Equal(RecorderCompletionReason.None, snapshot.CompletionReason);
        Assert.Equal(RecorderVadStatus.Disabled, snapshot.VadStatus);
    }

    private sealed class ContractProvider : ITranscriptionProvider
    {
        public ProviderCapabilities Capabilities { get; } = new(
            "contract", "contract", ProviderDestination.Local, false, false, new HashSet<string> { "en" });

        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken token) =>
            Task.FromResult(new TranscriptionResult(request.SessionId, "unused", "contract", 0));
    }
}
