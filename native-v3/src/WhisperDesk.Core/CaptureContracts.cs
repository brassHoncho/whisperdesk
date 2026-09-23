namespace WhisperDesk.Core;

public enum CaptureOutcome
{
    Complete,
    Cancelled,
    FailedIncomplete,
}

public enum CaptureErrorCode
{
    InvalidSample,
    InvalidSession,
    InvalidFrame,
    Sealed,
    QueueOverflow,
    DurationExceeded,
    Cancelled,
    WriteFailed,
    FinalizationFailed,
    UnsafePath,
    EmptyCapture,
    SecondReader,
}

public sealed class CaptureException : Exception
{
    public CaptureException(CaptureErrorCode code, string message)
        : base(message) => Code = code;

    internal CaptureException(
        CaptureErrorCode code,
        string message,
        CaptureResult? failureResult,
        UnverifiedCaptureArtifact? unverifiedArtifact)
        : base(message)
    {
        Code = code;
        FailureResult = failureResult;
        UnverifiedArtifact = unverifiedArtifact;
    }

    public CaptureErrorCode Code { get; }
    public CaptureResult? FailureResult { get; }
    public UnverifiedCaptureArtifact? UnverifiedArtifact { get; }
}

public sealed record UnverifiedCaptureArtifact(string Path);

public sealed record CaptureArtifact(
    string Path,
    ulong VolumeSerialNumber,
    ulong FileIndex);

public sealed record CaptureResult(
    Guid SessionId,
    CaptureOutcome Outcome,
    CaptureArtifact Artifact,
    long AcceptedSamples,
    long CommittedSamples,
    bool IsReadableWav,
    CaptureErrorCode? ErrorCode);

public sealed record CaptureSpoolOptions(int QueueCapacity = 32);
