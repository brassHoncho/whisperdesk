using System.Collections.Frozen;
using System.Collections.Immutable;

namespace WhisperDesk.Core;

/// <summary>Stable identifiers for the small, explicitly compatible legacy preference surface.</summary>
public enum LegacyPreferenceId
{
    Container,
    RecordingShortcut,
    ActiveVocabularyProfile,
    GrammarLevel,
    GrammarCustomWords,
    GrammarEnabled,
    VadEnabled,
    VadTrailingSilence,
    SavedLicense,
    CleanupEnabled,
    CleanupSmartSpacing,
    CleanupDisabledApps,
    CleanupPerAppInstructions
}

public enum LegacyPreferenceStatus
{
    Ready,
    Missing,
    Invalid,
    Unsupported,
    Unavailable,
    RequiresNativeEnable,
    DestinationConflict,
    PendingEditConflict,
    AlreadyImported,
    NotSelected
}

public enum LegacyPreferencesPreparationFailureReason
{
    SnapshotCreation,
    SnapshotReference,
    SnapshotBackup,
    SnapshotProtection,
    SnapshotInspection
}

public enum LegacyPreferencesPreparationCleanupStatus
{
    Removed,
    Retained,
    Unavailable
}

/// <summary>Finite, non-secret failure disclosure when a private import snapshot cannot be settled.</summary>
public sealed class LegacyPreferencesPreparationException : IOException
{
    internal const string FixedMessage = "The legacy preferences import could not prepare its private snapshot safely.";

    internal LegacyPreferencesPreparationException(
        LegacyPreferencesPreparationFailureReason reason,
        LegacyPreferencesPreparationCleanupStatus cleanupStatus,
        bool wasCancelled)
        : base(FixedMessage)
    {
        Reason = reason;
        CleanupStatus = cleanupStatus;
        WasCancelled = wasCancelled;
    }

    public LegacyPreferencesPreparationFailureReason Reason { get; }
    public LegacyPreferencesPreparationCleanupStatus CleanupStatus { get; }
    public bool WasCancelled { get; }
}

/// <summary>Finite incompatible legacy preference families. Values are stable UI/API identifiers.</summary>
public enum LegacyUnsupportedCategory
{
    HistoryArchiving,
    AppCleanupAndSpacing,
    ModelProvider,
    Microphone,
    ContentLocations,
    StartupAndIntegrations,
    InputAndProcessing,
    LicenseSidecar
}

/// <summary>Finite reason identifiers; raw legacy keys and values never cross the preview boundary.</summary>
public enum LegacyUnsupportedReason
{
    HistoryPrivacy,
    AppCleanup,
    GlobalSmartSpacing,
    ProviderModelLanguage,
    AudioDevice,
    ContentRootOrVault,
    StartupOrIntegration,
    OtherInputProcessing,
    LicenseSidecar
}

public enum LegacyUnsupportedInspectionStatus
{
    Present,
    Absent,
    NotInspected
}

public sealed record LegacyUnsupportedPreferenceSummary(
    LegacyUnsupportedCategory Category,
    LegacyUnsupportedReason Reason,
    LegacyUnsupportedInspectionStatus Status,
    int RecognizedSettingCount)
{
    public string? Warning => Category == LegacyUnsupportedCategory.LicenseSidecar
        ? "The legacy database may hold an older license code; the sidecar was not inspected."
        : null;
    public override string ToString() => $"{Category}/{Reason}: {Status} ({RecognizedSettingCount})";
}

public sealed record LegacyPreferenceIssue(
    LegacyPreferenceId Id,
    LegacyPreferenceStatus Status,
    string Reason,
    int? ItemCount = null)
{
    public override string ToString() => $"{Id}: {Status} ({Reason})";
}

public enum LegacyImportOutcomeResolutionStatus { Committed, NotCommitted, OutcomeUncertain }

/// <summary>Opaque, non-secret proof handle for one completed legacy commit attempt.</summary>
public sealed class LegacyImportOutcomeReceipt
{
    private readonly Guid _ownerNonce;
    private readonly PhysicalFile _destinationIdentity;
    private readonly string _operationMarkerKey;
    private readonly IReadOnlySet<LegacyPreferenceId> _affectedPreferences;
    private readonly DataTransferCategories _contentCategories;
    private readonly bool _rollbackSettled;

    private LegacyImportOutcomeReceipt(Guid ownerNonce, PhysicalFile destinationIdentity,
        string operationMarkerKey, IReadOnlySet<LegacyPreferenceId> affectedPreferences,
        DataTransferCategories contentCategories, bool rollbackSettled)
    {
        _ownerNonce = ownerNonce;
        _destinationIdentity = destinationIdentity;
        _operationMarkerKey = operationMarkerKey;
        _affectedPreferences = affectedPreferences.ToFrozenSet();
        _contentCategories = contentCategories;
        _rollbackSettled = rollbackSettled;
    }

    internal static LegacyImportOutcomeReceipt Create(Guid ownerNonce, PhysicalFile destinationIdentity,
        string operationMarkerKey, IReadOnlySet<LegacyPreferenceId> affectedPreferences,
        DataTransferCategories contentCategories, bool rollbackSettled) =>
        new(ownerNonce, destinationIdentity, operationMarkerKey, affectedPreferences,
            contentCategories, rollbackSettled);

    internal bool BelongsTo(Guid ownerNonce) => _ownerNonce == ownerNonce;
    internal PhysicalFile DestinationIdentity => _destinationIdentity;
    public IReadOnlySet<LegacyPreferenceId> AffectedPreferenceIds => _affectedPreferences;
    public DataTransferCategories AffectedContentCategories => _contentCategories;
    internal string OperationMarkerKey => _operationMarkerKey;
    internal IReadOnlySet<LegacyPreferenceId> AffectedPreferences => _affectedPreferences;
    internal DataTransferCategories ContentCategories => _contentCategories;
    internal bool RollbackSettled => _rollbackSettled;
}

public sealed record LegacyImportOutcomeResolution(
    LegacyImportOutcomeResolutionStatus Status,
    IReadOnlyCollection<LegacyPreferenceId> AffectedPreferences,
    DataTransferCategories ContentCategories)
{
    public bool IsCommitted => Status == LegacyImportOutcomeResolutionStatus.Committed;
    public bool IsSettled => Status != LegacyImportOutcomeResolutionStatus.OutcomeUncertain;
}

public sealed record LegacyShortcutCandidate(
    string SourceText,
    RecordingShortcutChord? Chord,
    LegacyPreferenceStatus Status,
    string? Reason)
{
    public override string ToString() =>
        $"LegacyShortcutCandidate(status={Status}, chord={(Chord is null ? "none" : Chord.Display)})";
}

/// <summary>Parsed values contain only allowlisted fields; unknown JSON is never returned.</summary>
public sealed class LegacyPreferencesParseResult
{
    internal LegacyPreferencesParseResult(
        IReadOnlyDictionary<LegacyPreferenceId, string> values,
        IReadOnlyCollection<LegacyShortcutCandidate> shortcuts,
        IReadOnlyCollection<LegacyPreferenceIssue> issues,
        int schemaVersion,
        IReadOnlyCollection<LegacyUnsupportedPreferenceSummary>? unsupported = null,
        bool requiresHistoryPrivacyAcknowledgement = false)
    {
        Values = values.ToFrozenDictionary();
        ShortcutCandidates = shortcuts.ToImmutableArray();
        Issues = issues.ToImmutableArray();
        SchemaVersion = schemaVersion;
        Unsupported = (unsupported ?? []).ToImmutableArray();
        RequiresHistoryPrivacyAcknowledgement = requiresHistoryPrivacyAcknowledgement;
    }

    internal IReadOnlyDictionary<LegacyPreferenceId, string> Values { get; }
    internal IReadOnlyCollection<LegacyShortcutCandidate> ShortcutCandidates { get; }
    public IReadOnlyCollection<LegacyPreferenceIssue> Issues { get; }
    public int SchemaVersion { get; }
    /// <summary>Structural, finite summaries only; no source names, paths, or scalar values.</summary>
    public IReadOnlyCollection<LegacyUnsupportedPreferenceSummary> Unsupported { get; }
    public bool RequiresHistoryPrivacyAcknowledgement { get; }
    public bool IsContainerValid => !Issues.Any(static issue => issue.Id == LegacyPreferenceId.Container);
    internal bool HasValue(LegacyPreferenceId id) => Values.ContainsKey(id);
}

public sealed class LegacyPreferencesImportOptions
{
    public IReadOnlySet<LegacyPreferenceId> Selected { get; init; } =
        new HashSet<LegacyPreferenceId>();
    public int MaxFieldBytes { get; init; } = 8 * 1024 * 1024;
    public long MaxSourceBytes { get; init; } = 1024L * 1024 * 1024;
    public DateOnly? LocalDate { get; init; }
    public string DictionaryRevision { get; init; } = "legacy-import";
    /// <summary>Optional content categories committed with the selected preferences in one transaction.</summary>
    public DataTransferCategories Categories { get; init; } = DataTransferCategories.None;
    /// <summary>Injected native license service; null makes a selected legacy license unavailable.</summary>
    public NativeLicenseStore? LicenseStore { get; init; }
    public bool RequireHistoryPrivacyAcknowledgement { get; init; } = true;
}

public sealed record LegacyPreferenceDecision(
    LegacyPreferenceId Id,
    bool Import,
    bool ConfirmDestinationConflict = false,
    bool ConfirmRequiresNativeEnable = false,
    bool EnableGlobalShortcut = false,
    bool PreserveNativeHoldMode = false,
    string? SelectedShortcutSource = null);

public sealed class LegacyPreferencesImportDecisions
{
    public LegacyPreferencesImportDecisions(IEnumerable<LegacyPreferenceDecision> decisions,
        bool historyPrivacyAcknowledged = false,
        DataTransferCategories? finalContentCategories = null)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        Decisions = decisions.ToFrozenDictionary(static d => d.Id);
        HistoryPrivacyAcknowledged = historyPrivacyAcknowledged;
        FinalContentCategories = finalContentCategories;
    }

    public IReadOnlyDictionary<LegacyPreferenceId, LegacyPreferenceDecision> Decisions { get; }
    public bool ShouldImport(LegacyPreferenceId id) => Decisions.TryGetValue(id, out var decision) && decision.Import;
    public bool ConfirmsConflict(LegacyPreferenceId id) => Decisions.TryGetValue(id, out var decision) && decision.ConfirmDestinationConflict;
    public string? SelectedShortcutSource => Decisions.TryGetValue(LegacyPreferenceId.RecordingShortcut, out var decision) ? decision.SelectedShortcutSource : null;
    public bool HistoryPrivacyAcknowledged { get; }
    /// <summary>Optional final content subset chosen from this prepared plan.</summary>
    public DataTransferCategories? FinalContentCategories { get; }

    public LegacyPreferencesImportDecisions WithFinalContentCategories(DataTransferCategories? categories) =>
        new(Decisions.Values, HistoryPrivacyAcknowledged, categories);
}

public enum LegacyPreferencesCommitStatus
{
    NotCommitted,
    Committed,
    CommittedRefreshUnavailable,
    OutcomeUncertain
}

public sealed record LegacyPreferenceImportResult(
    IReadOnlyCollection<LegacyPreferenceId> Imported,
    IReadOnlyCollection<LegacyPreferenceIssue> Issues,
    bool Committed,
    LegacyPreferencesCommitStatus Outcome = LegacyPreferencesCommitStatus.NotCommitted)
{
    public bool IsSuccess => Outcome == LegacyPreferencesCommitStatus.Committed && Committed && Issues.Count == 0;
    public int ImportedHistory { get; init; }
    public int ImportedVocabulary { get; init; }
    public int ImportedSnippets { get; init; }
    public string? NativeBackupFileName { get; init; }
    /// <summary>Read-only resolver handle; it carries no source values or secrets.</summary>
    public LegacyImportOutcomeReceipt? OutcomeReceipt { get; init; }
}
