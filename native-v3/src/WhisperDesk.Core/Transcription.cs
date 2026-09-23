namespace WhisperDesk.Core;

public enum ProviderDestination { Local, Cloud }

public sealed record ProviderCapabilities(
    string Id,
    string DisplayName,
    ProviderDestination Destination,
    bool SupportsStreaming,
    bool SupportsVocabularyHints,
    IReadOnlySet<string> Languages);

public sealed record ProviderSettings(
    string ExecutablePath,
    string ModelPath,
    string ExpectedModelSha256,
    int ThreadCount = 0)
{
    public bool CollectOwnedProcessResources { get; init; }
}

public sealed record TranscriptionRequest(
    Guid SessionId,
    string AudioPath,
    string Language = "en",
    IReadOnlyList<string>? Vocabulary = null);

public sealed record TranscriptionResult(Guid SessionId, string Text, string ProviderId, long ElapsedMs);

public interface ITranscriptionProvider
{
    ProviderCapabilities Capabilities { get; }
    Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken);
}

public enum TranscriptionErrorCode
{
    ModelMissing,
    ModelHashMismatch,
    RuntimeMissing,
    AudioInvalid,
    MicrophoneUnavailable,
    ProviderFailed,
    Cancelled,
    PrivacyDenied,
    MicrophoneAccessDenied
}

public sealed class TranscriptionException : Exception
{
    public TranscriptionException(TranscriptionErrorCode code, string message)
        : base(message) => Code = code;

    public TranscriptionErrorCode Code { get; }
}

public interface IProviderConsent
{
    bool HasSessionConsent(Guid sessionId, string providerId);
}

public sealed class LocalOnlyProviderPolicy
{
    private readonly IProviderConsent? _consent;
    public LocalOnlyProviderPolicy(IProviderConsent? consent = null) => _consent = consent;

    public void DemandAllowed(Guid sessionId, ProviderCapabilities capabilities)
    {
        if (capabilities.Destination == ProviderDestination.Cloud &&
            !(_consent?.HasSessionConsent(sessionId, capabilities.Id) ?? false))
            throw new TranscriptionException(TranscriptionErrorCode.PrivacyDenied,
                $"Cloud provider '{capabilities.Id}' requires explicit consent for this session.");
    }
}
