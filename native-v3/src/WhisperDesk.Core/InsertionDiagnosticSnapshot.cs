namespace WhisperDesk.Core;

/// <summary>Privacy-safe insertion outcome metadata for diagnostic export.</summary>
public sealed record InsertionDiagnosticSnapshot(
    InsertionOutcome? Outcome,
    InsertionResultReason? Reason,
    InsertionRefusalReason? AdapterReason,
    OfferRejectionReason? OfferRejection,
    bool Attempted,
    bool Faulted);
