namespace WhisperDesk.Core;

internal enum RecordingVadReadiness
{
    Healthy,
    Disabled,
    Unavailable,
    Degraded,
    Cancelled
}

[Flags]
internal enum RecordingVadDegradation
{
    None = 0,
    BackendUnavailable = 1,
    InvalidInput = 2,
    OffsetDiscontinuity = 4,
    CounterOverflow = 8,
    QueueExhausted = 16,
    LagExceeded = 32,
    ModelFailure = 64,
    Cancelled = 128,
    EndFailure = 256,
    TimedOut = 512,
    ProtocolError = 1024,
    InferenceFailed = 2048
}

internal enum RecordingVadTerminalOutcome
{
    Running,
    Completed,
    Disabled,
    Degraded,
    Cancelled
}

internal sealed record RecordingVadEndpointCandidate(Guid RecordingId, long SamplePosition, long AdmissionVersion);

internal sealed record RecordingVadEvidence(
    Guid RecordingId,
    long AdmissionVersion,
    long AdmittedSamples,
    long AnalyzedSamples,
    bool EnergyCoverageComplete,
    bool ModelCoverageComplete,
    RecordingVadDegradation Degradation,
    double? Rms,
    bool HasPartialTail,
    bool SustainedSpeech,
    int CompleteWindowsAnalyzed,
    float? MinimumProbability,
    float? MaximumProbability,
    float? LatestProbability,
    long? EndpointCandidateSamplePosition,
    long? EndpointCandidateAdmissionVersion,
    RecordingVadTerminalOutcome TerminalOutcome);
