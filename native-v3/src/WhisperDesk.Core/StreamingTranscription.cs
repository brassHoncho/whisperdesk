namespace WhisperDesk.Core;

public sealed record NativeHostSettings(string ExecutablePath, string RuntimeDirectory, string RuntimeArchive)
{
    public bool CollectOwnedProcessResources { get; init; }
}
public sealed record StreamingModel(string Path, string ExpectedSha256, long ExpectedBytes, int Device = -1);
public sealed record StreamingRequest(Guid SessionId, StreamingModel Model);
public sealed record NativeHostMetadata(string RuntimeArchive, int RequestedDevice, string? ActualBackend, bool ReusedRecognizer)
{
    public Guid? SessionId { get; init; }
}
public sealed record NativeLoadObservation(Guid SessionId, long RequestTicks, long? ValidatedLoadedTicks,
    long TimestampFrequency, bool? ReusedRecognizer);
/// <summary>Each text replaces the preceding hypothesis; it is never an append-only utterance.</summary>
public sealed record StreamingRevision(Guid SessionId, string Text, bool IsFinal);
public interface IStreamingTranscriptionProvider
{
    ProviderCapabilities Capabilities { get; }
    IAsyncEnumerable<StreamingRevision> StreamAsync(StreamingRequest request, IAsyncEnumerable<ReadOnlyMemory<byte>> frames, CancellationToken cancellationToken = default);
}
