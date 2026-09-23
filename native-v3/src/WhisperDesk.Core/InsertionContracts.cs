namespace WhisperDesk.Core;

public interface IInsertionAdapter
{
    Task<CaptureReply> CaptureOriginalAsync(InsertionCall call, CancellationToken ct);
    Task<ContextReply> ReadContextOnceAsync(InsertionCall call, TargetToken target,
        InsertionPolicySnapshot snapshot, CancellationToken ct);
    Task<PrepareReply> PrepareAsync(InsertionCall call, PreparationEvidenceToken evidence,
        UnicodeInsertionBatch batch, CancellationToken ct);
    Task<DispatchReply> DispatchOnceAsync(InsertionCall call, PreparedTargetToken target,
        UnicodeInsertionBatch batch, CancellationToken ct);
    Task<ObservationReply> ObserveAsync(InsertionCall call, PreparedTargetToken target,
        CancellationToken ct);
}

public sealed class InsertionCall
{
    public const int CurrentProtocolVersion = 2;

    internal InsertionCall(Guid operationId, long generation, Guid requestId,
        int remainingBudgetMilliseconds)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("Operation ID is required.", nameof(operationId));
        if (generation <= 0) throw new ArgumentOutOfRangeException(nameof(generation));
        if (requestId == Guid.Empty) throw new ArgumentException("Request ID is required.", nameof(requestId));
        if (remainingBudgetMilliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(remainingBudgetMilliseconds));
        OperationId = operationId;
        Generation = generation;
        RequestId = requestId;
        RemainingBudgetMilliseconds = remainingBudgetMilliseconds;
    }

    public int ProtocolVersion => CurrentProtocolVersion;
    public Guid OperationId { get; }
    public long Generation { get; }
    public Guid RequestId { get; }
    public int RemainingBudgetMilliseconds { get; }
}

public sealed class InsertionReplyIdentity
{
    public InsertionReplyIdentity(int protocolVersion, Guid operationId, long generation,
        Guid requestId, Guid helperEpoch)
    {
        if (protocolVersion != InsertionCall.CurrentProtocolVersion)
            throw new ArgumentOutOfRangeException(nameof(protocolVersion));
        if (operationId == Guid.Empty) throw new ArgumentException("Operation ID is required.", nameof(operationId));
        if (generation <= 0) throw new ArgumentOutOfRangeException(nameof(generation));
        if (requestId == Guid.Empty) throw new ArgumentException("Request ID is required.", nameof(requestId));
        if (helperEpoch == Guid.Empty) throw new ArgumentException("Helper epoch is required.", nameof(helperEpoch));
        ProtocolVersion = protocolVersion;
        OperationId = operationId;
        Generation = generation;
        RequestId = requestId;
        HelperEpoch = helperEpoch;
    }

    public int ProtocolVersion { get; }
    public Guid OperationId { get; }
    public long Generation { get; }
    public Guid RequestId { get; }
    public Guid HelperEpoch { get; }
}

public sealed class TargetToken
{
    public TargetToken(Guid helperEpoch, Guid value)
    {
        if (helperEpoch == Guid.Empty) throw new ArgumentException("Helper epoch is required.", nameof(helperEpoch));
        if (value == Guid.Empty) throw new ArgumentException("Token is required.", nameof(value));
        HelperEpoch = helperEpoch;
        Value = value;
    }

    public Guid HelperEpoch { get; }
    public Guid Value { get; }
}

public sealed class PreparedTargetToken
{
    public PreparedTargetToken(Guid helperEpoch, Guid value)
    {
        if (helperEpoch == Guid.Empty) throw new ArgumentException("Helper epoch is required.", nameof(helperEpoch));
        if (value == Guid.Empty) throw new ArgumentException("Token is required.", nameof(value));
        HelperEpoch = helperEpoch;
        Value = value;
    }

    public Guid HelperEpoch { get; }
    public Guid Value { get; }
}

public enum InsertionRefusalReason
{
    AdapterUnavailable = 0,
    UnsupportedAdapter = 1,
    ProtectedTarget = 2,
    ElevatedTarget = 3,
    StaleTarget = 4,
    NonOriginalFocus = 5,
    HeldKeys = 6,
    UnsupportedComposition = 7,
    NonEditableTarget = 8,
    NonCollapsedSelection = 9,
    UnknownSafety = 10,
    ObservationUnavailable = 11,
    WorkerLost = 12
}

public abstract class CaptureReply
{
    private protected CaptureReply(InsertionReplyIdentity identity) =>
        Identity = identity ?? throw new ArgumentNullException(nameof(identity));
    public InsertionReplyIdentity Identity { get; }
}

public sealed class Captured : CaptureReply
{
    public Captured(InsertionReplyIdentity identity, TargetToken target) : base(identity) =>
        Target = target ?? throw new ArgumentNullException(nameof(target));
    public TargetToken Target { get; }
}

public sealed class CaptureRefused : CaptureReply
{
    public CaptureRefused(InsertionReplyIdentity identity, InsertionRefusalReason reason) : base(identity)
    {
        ValidateReason(reason);
        Reason = reason;
    }
    public InsertionRefusalReason Reason { get; }

    private static void ValidateReason(InsertionRefusalReason reason)
    {
        if (!Enum.IsDefined(reason)) throw new ArgumentOutOfRangeException(nameof(reason));
    }
}

public abstract class PrepareReply
{
    private protected PrepareReply(InsertionReplyIdentity identity) =>
        Identity = identity ?? throw new ArgumentNullException(nameof(identity));
    public InsertionReplyIdentity Identity { get; }
}

public sealed class Ready : PrepareReply
{
    public Ready(InsertionReplyIdentity identity, PreparedTargetToken target) : base(identity) =>
        Target = target ?? throw new ArgumentNullException(nameof(target));
    public PreparedTargetToken Target { get; }
}

public sealed class PrepareRefused : PrepareReply
{
    public PrepareRefused(InsertionReplyIdentity identity, InsertionRefusalReason reason) : base(identity)
    {
        if (!Enum.IsDefined(reason)) throw new ArgumentOutOfRangeException(nameof(reason));
        Reason = reason;
    }
    public InsertionRefusalReason Reason { get; }
}

public abstract class DispatchReply
{
    private protected DispatchReply(InsertionReplyIdentity identity) =>
        Identity = identity ?? throw new ArgumentNullException(nameof(identity));
    public InsertionReplyIdentity Identity { get; }
}

public sealed class NoInputSubmitted : DispatchReply
{
    public NoInputSubmitted(InsertionReplyIdentity identity, InsertionRefusalReason reason) : base(identity)
    {
        if (!Enum.IsDefined(reason)) throw new ArgumentOutOfRangeException(nameof(reason));
        Reason = reason;
    }
    public InsertionRefusalReason Reason { get; }
}

/// <summary>A target-specific mutation was invoked. Delivery remains unconfirmed until observation.</summary>
public sealed class TargetedMutationAttempted : DispatchReply
{
    public TargetedMutationAttempted(InsertionReplyIdentity identity) : base(identity) { }
}

public sealed class SubmissionCount : DispatchReply
{
    public SubmissionCount(InsertionReplyIdentity identity, int acceptedEvents) : base(identity)
    {
        if (acceptedEvents < 0) throw new ArgumentOutOfRangeException(nameof(acceptedEvents));
        AcceptedEvents = acceptedEvents;
    }
    public int AcceptedEvents { get; }
}

public abstract class ObservationReply
{
    private protected ObservationReply(InsertionReplyIdentity identity) =>
        Identity = identity ?? throw new ArgumentNullException(nameof(identity));
    public InsertionReplyIdentity Identity { get; }
}

public sealed class ExactInsertedSpanObserved : ObservationReply
{
    public ExactInsertedSpanObserved(InsertionReplyIdentity identity) : base(identity) { }
}

public sealed class ObservationUnconfirmed : ObservationReply
{
    public ObservationUnconfirmed(InsertionReplyIdentity identity, InsertionRefusalReason reason) : base(identity)
    {
        if (!Enum.IsDefined(reason)) throw new ArgumentOutOfRangeException(nameof(reason));
        Reason = reason;
    }
    public InsertionRefusalReason Reason { get; }
}

public enum InsertionState
{
    Capturing = 0,
    AwaitingFinal = 1,
    Preparing = 2,
    Attempted = 3,
    Observing = 4,
    Terminal = 5,
    ReadingContext = 6
}

public enum InsertionOutcome
{
    RefusedBeforeDelivery = 0,
    SubmittedUnconfirmed = 1,
    ConfirmedByAdapterObservation = 2
}

public enum InsertionResultReason
{
    Confirmed = 0,
    AdapterUnavailable = 1,
    CaptureRefused = 2,
    PrepareRefused = 3,
    InvalidText = 4,
    InvalidReply = 5,
    AdapterFailure = 6,
    CaptureTimedOut = 7,
    TicketExpired = 8,
    PreflightTimedOut = 9,
    DispatchTimedOut = 10,
    ObservationTimedOut = 11,
    Cancelled = 12,
    Closed = 13,
    NoInputSubmitted = 14,
    SubmissionCountMismatch = 15,
    ObservationUnconfirmed = 16,
    WorkerLost = 17,
    ContextRefused = 18
}

public enum OfferRejectionReason
{
    UnknownTicket = 0,
    RecordingNotBound = 1,
    RecordingMismatch = 2,
    ConflictingFinal = 3
}

public abstract class TargetCaptureStatus
{
    private protected TargetCaptureStatus() { }
}

public sealed class TargetCaptured : TargetCaptureStatus
{
    internal TargetCaptured(TargetToken target) => Target = target;
    internal TargetToken Target { get; }
}

public sealed class TargetCaptureRefused : TargetCaptureStatus
{
    internal TargetCaptureRefused(InsertionResultReason reason, InsertionRefusalReason? adapterReason = null)
    {
        Reason = reason;
        AdapterReason = adapterReason;
    }
    public InsertionResultReason Reason { get; }
    public InsertionRefusalReason? AdapterReason { get; }
}

public sealed class InsertionResult
{
    internal InsertionResult(Guid operationId, long generation, string finalText,
        InsertionOutcome outcome, InsertionResultReason reason, bool attempted,
        int? acceptedEventCount, InsertionRefusalReason? adapterReason,
        GrammarOutcome? grammarOutcome = null, GrammarReason? grammarReason = null)
    {
        OperationId = operationId;
        Generation = generation;
        FinalText = finalText;
        Outcome = outcome;
        Reason = reason;
        Attempted = attempted;
        AcceptedEventCount = acceptedEventCount;
        AdapterReason = adapterReason;
        GrammarOutcome = grammarOutcome;
        GrammarReason = grammarReason;
    }

    public Guid OperationId { get; }
    public long Generation { get; }
    public string FinalText { get; }
    public InsertionOutcome Outcome { get; }
    public InsertionResultReason Reason { get; }
    public bool Attempted { get; }
    public int? AcceptedEventCount { get; }
    public InsertionRefusalReason? AdapterReason { get; }
    public GrammarOutcome? GrammarOutcome { get; }
    public GrammarReason? GrammarReason { get; }

    public override string ToString() =>
        $"InsertionResult(OperationId={OperationId}, Generation={Generation}, Outcome={Outcome}, Reason={Reason}, Attempted={Attempted}, AcceptedEventCount={AcceptedEventCount?.ToString() ?? "null"}, GrammarOutcome={GrammarOutcome?.ToString() ?? "none"}, GrammarReason={GrammarReason?.ToString() ?? "none"}, FinalTextLength={FinalText.Length})";
}

public abstract class InsertionOfferResult
{
    private protected InsertionOfferResult() { }
}

public sealed class InsertionOfferAdmitted : InsertionOfferResult
{
    internal InsertionOfferAdmitted(InsertionResult result) => Result = result;
    public InsertionResult Result { get; }
    public override string ToString() => $"InsertionOfferAdmitted({Result})";
}

public sealed class InsertionOfferRejected : InsertionOfferResult
{
    internal InsertionOfferRejected(OfferRejectionReason reason) => Reason = reason;
    public OfferRejectionReason Reason { get; }
}

public sealed class InsertionSnapshot
{
    internal InsertionSnapshot(Guid operationId, long generation, long revision,
        InsertionState state, bool attempted, string? finalText, InsertionResult? result,
        GrammarOutcome? grammarOutcome = null, GrammarReason? grammarReason = null)
    {
        OperationId = operationId;
        Generation = generation;
        Revision = revision;
        State = state;
        Attempted = attempted;
        FinalText = finalText;
        Result = result;
        GrammarOutcome = grammarOutcome;
        GrammarReason = grammarReason;
    }

    public Guid OperationId { get; }
    public long Generation { get; }
    public long Revision { get; }
    public InsertionState State { get; }
    public bool Attempted { get; }
    public string? FinalText { get; }
    public InsertionResult? Result { get; }
    public GrammarOutcome? GrammarOutcome { get; }
    public GrammarReason? GrammarReason { get; }

    public override string ToString() =>
        $"InsertionSnapshot(OperationId={OperationId}, Generation={Generation}, Revision={Revision}, State={State}, Attempted={Attempted}, HasFinalText={FinalText is not null}, FinalTextLength={FinalText?.Length ?? 0}, HasResult={Result is not null}, GrammarOutcome={GrammarOutcome?.ToString() ?? "none"}, GrammarReason={GrammarReason?.ToString() ?? "none"})";
}
