namespace WhisperDesk.Core;

/// <summary>Finite presentation states for an in-memory Voice Edit preview.</summary>
public enum VoiceEditPreviewState : byte
{
    Idle = 0,
    Generating = 1,
    PreviewReady = 2,
    Cancelled = 3,
    Failed = 4,
    Closing = 5,
    Closed = 6
}

/// <summary>Coarse failure classification that never carries provider diagnostics or user text.</summary>
public enum VoiceEditPreviewFailureReason : byte
{
    None = 0,
    InvalidInput = 1,
    ProviderFailure = 2
}

/// <summary>Finite completion result for a generation command; preview text is available only from Snapshot.</summary>
public enum VoiceEditPreviewGenerateOutcome : byte
{
    PreviewReady = 0,
    Cancelled = 1,
    Failed = 2,
    RejectedBusy = 3,
    RejectedClosed = 4
}

/// <summary>
/// Immutable current presentation state. Text is populated only while State is PreviewReady and is never an
/// authorization to mutate an external target.
/// </summary>
public sealed class VoiceEditPreviewSnapshot
{
    internal VoiceEditPreviewSnapshot(Guid sessionId, Guid? attemptId, long revision,
        VoiceEditPreviewState state, VoiceEditPreviewFailureReason failureReason,
        string? source, string? instruction, string? candidate)
    {
        SessionId = sessionId;
        AttemptId = attemptId;
        Revision = revision;
        State = state;
        FailureReason = failureReason;
        Source = source;
        Instruction = instruction;
        Candidate = candidate;
    }

    public Guid SessionId { get; }
    public Guid? AttemptId { get; }
    public long Revision { get; }
    public VoiceEditPreviewState State { get; }
    public VoiceEditPreviewFailureReason FailureReason { get; }
    public string? Source { get; }
    public string? Instruction { get; }
    public string? Candidate { get; }
    public override string ToString() => "VoiceEditPreviewSnapshot([redacted])";
}
