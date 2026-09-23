using WhisperDesk.Core;

namespace WhisperDesk_App;

public enum LegacyImportWorkflowState
{
    ConfirmationRequired,
    ReviewRequired,
    Completed,
    NotCommitted,
    ReconciliationBlocked,
    OutcomeUncertain,
    Terminal
}

public sealed record LegacyImportPresentation(
    LegacyImportWorkflowState State,
    string Message,
    IReadOnlyCollection<LegacyPreferenceIssue> Issues,
    bool RetryAvailable = false,
    bool ContinuePreview = false,
    bool OperationBlocked = false,
    bool AdmissionReleased = false)
{
    public bool IsTerminal => State == LegacyImportWorkflowState.Terminal;
}

public sealed record LegacyImportWorkflowResult(
    LegacyImportPresentation Presentation,
    LegacyPreferencesImportDecisions? Decisions = null,
    LegacyPreferencesImportController? Controller = null,
    LegacyImportControllerResult? ControllerResult = null);

/// <summary>
/// Shared confirmation/result boundary used by initial and retry handlers.
/// It owns final drain/conflict decisions and maps finite controller outcomes
/// to the same presentation model rendered by the MainPage.
/// </summary>
public sealed class LegacyImportWorkflow
{
    private readonly LegacyImportPreviewSession _session;
    private readonly Func<LegacyPreferencesImportDecisions, LegacyPreferencesImportController> _controllerFactory;
    private readonly Func<CancellationToken, Task<LegacyImportDrainResult>> _drain;
    private LegacyPreferencesImportController? _controller;

    public LegacyImportWorkflow(
        LegacyImportPreviewSession session,
        Func<LegacyPreferencesImportDecisions, LegacyPreferencesImportController> controllerFactory,
        Func<CancellationToken, Task<LegacyImportDrainResult>> drain)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _controllerFactory = controllerFactory ?? throw new ArgumentNullException(nameof(controllerFactory));
        _drain = drain ?? throw new ArgumentNullException(nameof(drain));
    }

    public async Task<LegacyImportWorkflowResult> RunPreviewAsync(
        Func<LegacyImportPreviewSession, Task<LegacyPreferencesImportDecisions?>> showPreview,
        Func<LegacyPreferencesImportDecisions, RecordingShortcutSettings?, Task<RecordingShortcutSettings?>> proposedShortcut,
        Func<RecordingShortcutSettings?> currentShortcut,
        Func<LegacyPreferencesImportDecisions, DataTransferCategories> finalContentCategories,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(showPreview);
        ArgumentNullException.ThrowIfNull(proposedShortcut);
        ArgumentNullException.ThrowIfNull(currentShortcut);
        ArgumentNullException.ThrowIfNull(finalContentCategories);
        while (true)
        {
            _session.PrepareForReview();
            var decisions = await showPreview(_session);
            if (decisions is null)
                return new(new(LegacyImportWorkflowState.NotCommitted, "Import cancelled; no data changed.", [], AdmissionReleased: true));
            _session.Adopt(decisions);
            var current = currentShortcut();
            var proposed = await proposedShortcut(decisions, current);
            if (proposed is null)
            {
                if (decisions.SelectedShortcutSource is { Length: > 0 } source)
                    _session.RejectShortcutCandidate(source, "The selected recording shortcut is unavailable; choose another candidate or skip it.");
                continue;
            }
            var result = await ConfirmAsync(decisions, finalContentCategories(decisions), proposed, current, cancellationToken);
            if (result.Presentation.State is LegacyImportWorkflowState.ReviewRequired)
                continue;
            if (result.Presentation.State is LegacyImportWorkflowState.NotCommitted &&
                result.ControllerResult?.Execution.Status == LegacyImportExecutionStatus.CandidateRejected)
            {
                if (decisions.SelectedShortcutSource is { Length: > 0 } source)
                    _session.RejectShortcutCandidate(source,
                        result.ControllerResult.Execution.Detail ?? "The selected recording shortcut is unavailable; choose another supported candidate or skip it.");
                continue;
            }
            return result;
        }
    }

    public async Task<LegacyImportWorkflowResult> ConfirmAsync(
        LegacyPreferencesImportDecisions decisions,
        DataTransferCategories finalContentCategories,
        RecordingShortcutSettings? proposedShortcut,
        RecordingShortcutSettings? currentShortcut,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        if ((finalContentCategories & ~DataTransferCategories.AllUserContent) != DataTransferCategories.None ||
            (finalContentCategories & ~(_session.Categories & DataTransferCategories.AllUserContent)) != DataTransferCategories.None)
        {
            var invalidIssues = new[] { new LegacyPreferenceIssue(LegacyPreferenceId.Container, LegacyPreferenceStatus.Invalid,
                "Choose only content categories prepared in this preview.") };
            _session.SetIssues(invalidIssues);
            return new(new(LegacyImportWorkflowState.ReviewRequired,
                "The selected content is not part of this prepared preview.", invalidIssues, ContinuePreview: true), _session.Decisions, _controller);
        }
        // Persist the exact controls that the user confirmed before the
        // asynchronous drain. If a late draft is discovered, the same
        // session can reopen with unrelated choices intact; nothing is
        // silently filtered or replaced by an older decision set.
        _session.SetFinalContentCategories(finalContentCategories);
        var finalDecisions = decisions.WithFinalContentCategories(_session.FinalContentCategories);
        _session.Adopt(finalDecisions);
        var drain = await _drain(cancellationToken);
        if (drain is { IsClean: false })
            return Review("Pending local changes must settle before confirmation.", drain.PendingEditConflicts, drain.PendingContentCategories);
        _session.UpdatePendingDraftConflicts(drain.PendingEditConflicts, drain.PendingContentCategories);
        var selectedIds = decisions.Decisions.Values.Where(static d => d.Import).Select(static d => d.Id).ToHashSet();
        if (drain.PendingEditConflicts.Overlaps(selectedIds) ||
            (drain.PendingContentCategories & finalContentCategories) != DataTransferCategories.None)
            return Review("A visible local draft changed during review; confirm the updated preview before importing.",
                drain.PendingEditConflicts, drain.PendingContentCategories);

        _session.Adopt(finalDecisions);
        _controller = _controllerFactory(finalDecisions);
        var result = await _controller.ExecuteAsync(proposedShortcut, currentShortcut, cancellationToken);
        return Map(result, finalDecisions, _controller);
    }

    public async Task<LegacyImportWorkflowResult> RetryAsync(CancellationToken cancellationToken = default)
    {
        if (_controller is null)
            return new(new(LegacyImportWorkflowState.NotCommitted, "There is no pending import reconciliation.", []));
        var result = await _controller.RetryAsync(cancellationToken);
        return Map(result, _session.Decisions, _controller);
    }

    private LegacyImportWorkflowResult Review(string message, IReadOnlySet<LegacyPreferenceId> ids,
        DataTransferCategories categories)
    {
        _session.UpdatePendingDraftConflicts(ids, categories);
        var issues = ids.Select(id => new LegacyPreferenceIssue(id, LegacyPreferenceStatus.PendingEditConflict,
            "A visible native draft must be resolved before this item is imported.")).ToList();
        if (categories != DataTransferCategories.None)
            issues.Add(new(LegacyPreferenceId.ActiveVocabularyProfile, LegacyPreferenceStatus.PendingEditConflict,
                "Vocabulary content has a visible native draft and must be reconfirmed."));
        _session.SetIssues(issues);
        return new(new(LegacyImportWorkflowState.ReviewRequired, message, issues, ContinuePreview: true), _session.Decisions, _controller);
    }

    private static LegacyImportWorkflowResult Map(LegacyImportControllerResult result,
        LegacyPreferencesImportDecisions? decisions, LegacyPreferencesImportController controller)
    {
        var (state, message) = result.State switch
        {
            LegacyImportControllerState.Completed => (LegacyImportWorkflowState.Completed, "Selected preferences imported and affected local views refreshed."),
            LegacyImportControllerState.NotCommitted when result.Resolution?.Status == LegacyImportOutcomeResolutionStatus.NotCommitted =>
                (LegacyImportWorkflowState.NotCommitted, "No import was committed. Recording and local writes are available again."),
            LegacyImportControllerState.NotCommitted => (LegacyImportWorkflowState.NotCommitted, "No preferences were changed."),
            LegacyImportControllerState.ReconciliationBlocked => (LegacyImportWorkflowState.ReconciliationBlocked, result.Reconciliation?.Detail ?? "Affected local state remains blocked."),
            LegacyImportControllerState.OutcomeUncertain => (LegacyImportWorkflowState.OutcomeUncertain, "Import outcome remains unavailable; recording and writes stay blocked."),
            LegacyImportControllerState.Terminal => (LegacyImportWorkflowState.Terminal, "WhisperDesk is closing; no import presentation was published."),
            _ => (LegacyImportWorkflowState.NotCommitted, "No preferences were changed.")
        };
        var blocked = state is LegacyImportWorkflowState.ReconciliationBlocked or LegacyImportWorkflowState.OutcomeUncertain;
        var released = state is LegacyImportWorkflowState.Completed or LegacyImportWorkflowState.NotCommitted;
        return new(new(state, message, [], RetryAvailable: blocked, OperationBlocked: blocked, AdmissionReleased: released), decisions, controller, result);
    }
}
