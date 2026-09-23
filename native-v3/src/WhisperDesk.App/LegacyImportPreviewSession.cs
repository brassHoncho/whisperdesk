using WhisperDesk.Core;

namespace WhisperDesk_App;

/// <summary>
/// Durable state for one prepared preview. UI dialogs are projections of this
/// object and may be recreated without losing explicit choices or issues.
/// </summary>
public sealed class LegacyImportPreviewSession : IDisposable
{
    private readonly HashSet<string> _unavailableShortcutSources = new(StringComparer.Ordinal);
    private readonly List<LegacyPreferenceIssue> _issues = [];
    private LegacyPreferencesImportDecisions? _decisions;
    private bool _consumed;
    private bool _disposed;

    public LegacyImportPreviewSession(
        LegacyPreferencesImportPlan plan,
        string sourceName,
        DataTransferCategories categories,
        IReadOnlySet<LegacyPreferenceId>? pendingEditConflicts = null,
        DataTransferCategories pendingContentCategories = DataTransferCategories.None)
    {
        Plan = plan ?? throw new ArgumentNullException(nameof(plan));
        SourceName = sourceName ?? throw new ArgumentNullException(nameof(sourceName));
        Categories = categories;
        _pendingEditConflicts = pendingEditConflicts is null
            ? new HashSet<LegacyPreferenceId>()
            : pendingEditConflicts.ToHashSet();
        PendingContentCategories = pendingContentCategories;
        FinalContentCategories = categories & DataTransferCategories.AllUserContent;
    }

    public LegacyPreferencesImportPlan Plan { get; }
    public string SourceName { get; }
    public DataTransferCategories Categories { get; }
    private HashSet<LegacyPreferenceId> _pendingEditConflicts;
    public IReadOnlySet<LegacyPreferenceId> PendingEditConflicts => _pendingEditConflicts;
    public DataTransferCategories PendingContentCategories { get; private set; }
    public DataTransferCategories FinalContentCategories { get; private set; }
    public IReadOnlySet<string> UnavailableShortcutSources => _unavailableShortcutSources;
    public IReadOnlyList<LegacyPreferenceIssue> Issues => _issues;
    public LegacyPreferencesImportDecisions? Decisions => _decisions;
    public bool IsConsumed => _consumed;
    public bool IsDisposed => _disposed;

    public void UpdatePendingDraftConflicts(IReadOnlySet<LegacyPreferenceId> preferenceIds,
        DataTransferCategories contentCategories = DataTransferCategories.None)
    {
        EnsureLive();
        _pendingEditConflicts = preferenceIds?.ToHashSet() ?? throw new ArgumentNullException(nameof(preferenceIds));
        PendingContentCategories = contentCategories;
    }

    public void SetFinalContentCategories(DataTransferCategories categories)
    {
        EnsureLive();
        if ((categories & ~DataTransferCategories.AllUserContent) != DataTransferCategories.None ||
            (categories & ~(Categories & DataTransferCategories.AllUserContent)) != DataTransferCategories.None)
            throw new ArgumentException("Final content categories must be a subset of this prepared preview.", nameof(categories));
        FinalContentCategories = categories;
    }

    public void SetIssues(IEnumerable<LegacyPreferenceIssue> issues)
    {
        EnsureLive();
        _issues.Clear();
        _issues.AddRange(issues ?? throw new ArgumentNullException(nameof(issues)));
    }

    /// <summary>
    /// Projects the current confirmed choices into the safe state shown by the
    /// next preview. This is deliberately done before the dialog is shown;
    /// issues remain owned by the session and are not cleared by projection.
    /// </summary>
    public void PrepareForReview()
    {
        EnsureLive();
        FinalContentCategories &= ~PendingContentCategories;
        if (_decisions is null || _pendingEditConflicts.Count == 0) return;

        _decisions = new LegacyPreferencesImportDecisions(
            _decisions.Decisions.Values.Select(decision =>
                _pendingEditConflicts.Contains(decision.Id)
                    ? decision with { Import = false, ConfirmDestinationConflict = false }
                    : decision),
            _decisions.HistoryPrivacyAcknowledged,
            _decisions.FinalContentCategories is { } categories
                ? categories & ~PendingContentCategories
                : null);
    }

    public LegacyPreferenceDecisionBuildResult Capture(
        IEnumerable<LegacyPreferenceSelection> selections,
        bool historyPrivacyAcknowledged)
    {
        EnsureLive();
        var result = LegacyPreferencesImportAppFlow.BuildDecisions(
            Plan, selections, historyPrivacyAcknowledged, PendingEditConflicts,
            _unavailableShortcutSources);
        _issues.Clear();
        _issues.AddRange(result.Issues);
        if (result.IsValid) _decisions = result.Decisions;
        return result;
    }

    /// <summary>Adopts a validated decision set produced by the visible controls.</summary>
    public void Adopt(LegacyPreferencesImportDecisions decisions)
    {
        EnsureLive();
        _decisions = decisions ?? throw new ArgumentNullException(nameof(decisions));
        _issues.Clear();
    }

    /// <summary>Rejects the exact source identity, preserving all other choices.</summary>
    public void RejectShortcutCandidate(string sourceText, string? reason = null)
    {
        EnsureLive();
        if (string.IsNullOrWhiteSpace(sourceText)) throw new ArgumentException("A candidate source is required.", nameof(sourceText));
        _unavailableShortcutSources.Add(sourceText);
        _issues.RemoveAll(issue => issue.Id == LegacyPreferenceId.RecordingShortcut);
        _issues.Add(new(LegacyPreferenceId.RecordingShortcut, LegacyPreferenceStatus.Unavailable,
            reason ?? "The selected shortcut is unavailable; choose another supported candidate."));
    }

    public bool IsCandidateAvailable(string sourceText) =>
        !_unavailableShortcutSources.Contains(sourceText);

    public void MarkConsumed()
    {
        EnsureLive();
        if (_decisions is null) throw new InvalidOperationException("Explicit preview confirmation is required.");
        _consumed = true;
    }

    public void MarkPreparationFailure(string detail)
    {
        EnsureLive();
        _issues.Clear();
        _issues.Add(new(LegacyPreferenceId.Container, LegacyPreferenceStatus.Invalid,
            string.IsNullOrWhiteSpace(detail) ? "The private preview could not be prepared safely." : detail));
    }

    private void EnsureLive()
    {
        if (_disposed || Plan.IsDisposed) throw new ObjectDisposedException(nameof(LegacyImportPreviewSession));
        if (_consumed) throw new InvalidOperationException("The prepared preview has already been consumed.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Plan.Dispose();
    }
}
