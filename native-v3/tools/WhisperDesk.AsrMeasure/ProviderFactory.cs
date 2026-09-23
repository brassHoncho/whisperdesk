using WhisperDesk.Core;

namespace WhisperDesk.AsrMeasure;

internal interface IMeasureProvider : IAsyncDisposable
{
    ProviderCapabilities Capabilities { get; }
    NativeHostMetadata? Metadata { get; }
    NativeLoadObservation? LoadObservation => null;
    OwnedProcessResourceObservation? ResourceObservation => null;
    IAsyncEnumerable<StreamingRevision> StreamAsync(StreamingRequest request, IAsyncEnumerable<ReadOnlyMemory<byte>> frames, CancellationToken cancellationToken);
    Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken);
}

internal interface IMeasureProviderFactory
{
    IMeasureProvider Create(ParsedPlan plan, string scratchDirectory);
}

internal sealed record ProviderConstruction(string Kind, bool Streaming, string LifecycleDetail);

internal sealed class MeasureProviderFactory : IMeasureProviderFactory
{
    internal static ProviderConstruction Describe(ParsedPlan plan) => plan.Adapter switch
    {
        "native-streaming" => new("native", plan.Mode == "streamed-realtime-v1", plan.Lifetime == "fresh-request-v1" ? "fresh-provider" : "reused-recognizer"),
        "whisper-cpp-cli" => new("whisper-cpp-cli", false, "fresh-process"),
        "nemo-cli" => new("nemo-cli", false, "fresh-process"),
        _ => throw new PlanValidationException("adapter_invalid")
    };

    public IMeasureProvider Create(ParsedPlan plan, string scratchDirectory)
    {
        if (plan.Adapter == "native-streaming")
        {
            var native = new NativeStreamingProvider(new(plan.Runtime.Executable, plan.Runtime.RuntimeDirectory!, plan.Runtime.ArchiveLabel) { CollectOwnedProcessResources = true },
                new(plan.Model.Path, plan.Model.Sha256, plan.Model.Bytes, plan.Provider.Device));
            return new NativeOwner(native);
        }
        var kind = plan.Adapter == "whisper-cpp-cli" ? LocalCliKind.WhisperCpp : LocalCliKind.Nemo;
        return new CliOwner(new LocalCliProvider(kind, new(plan.Runtime.Executable, plan.Model.Path, plan.Model.Sha256, plan.Provider.ThreadCount) { CollectOwnedProcessResources = true }, null, scratchDirectory));
    }

    private sealed class NativeOwner(NativeStreamingProvider provider) : IMeasureProvider
    {
        public ProviderCapabilities Capabilities => provider.Capabilities;
        public NativeHostMetadata? Metadata => provider.Metadata;
        public NativeLoadObservation? LoadObservation => provider.LoadObservation;
        public OwnedProcessResourceObservation? ResourceObservation => provider.ResourceObservation;
        public IAsyncEnumerable<StreamingRevision> StreamAsync(StreamingRequest request, IAsyncEnumerable<ReadOnlyMemory<byte>> frames, CancellationToken cancellationToken) => provider.StreamAsync(request, frames, cancellationToken);
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken) => provider.TranscribeAsync(request, cancellationToken);
        public ValueTask DisposeAsync() => provider.DisposeAsync();
    }
    private sealed class CliOwner(LocalCliProvider provider) : IMeasureProvider
    {
        public ProviderCapabilities Capabilities => provider.Capabilities;
        public NativeHostMetadata? Metadata => null;
        public NativeLoadObservation? LoadObservation => null;
        public OwnedProcessResourceObservation? ResourceObservation => provider.ResourceObservation;
        public IAsyncEnumerable<StreamingRevision> StreamAsync(StreamingRequest request, IAsyncEnumerable<ReadOnlyMemory<byte>> frames, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken) => provider.TranscribeAsync(request, cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
