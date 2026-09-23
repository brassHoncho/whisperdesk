using System.Text.Json;
using WhisperDesk.Core;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

/// <summary>Safe typed preview state rendered by the production App flow.</summary>
public sealed record LegacyPreferencePreviewItem(
    LegacyPreferenceId Id,
    string Label,
    LegacyPreferenceStatus Status,
    bool IsSelected,
    string? LegacyValue,
    string? NativeValue,
    int? ItemCount,
    bool IsSensitive,
    bool RequiresExplicitChoice,
    IReadOnlyList<LegacyShortcutCandidate> ShortcutCandidates);

/// <summary>Mutable state captured from actual preview controls.</summary>
public sealed record LegacyPreferenceSelection(
    LegacyPreferenceId Id,
    bool Import = false,
    bool ConfirmDestinationConflict = false,
    bool ConfirmRequiresNativeEnable = false,
    bool EnableGlobalShortcut = false,
    bool PreserveNativeHoldMode = false,
    string? SelectedShortcutSource = null);

/// <summary>Safe result of turning UI state into accepted Core decisions.</summary>
public sealed record LegacyPreferenceDecisionBuildResult(
    LegacyPreferencesImportDecisions? Decisions,
    IReadOnlyCollection<LegacyPreferenceIssue> Issues)
{
    public bool IsValid => Decisions is not null && Issues.Count == 0;
}

public enum LegacyImportDrainStatus { Clean, SettingsSaveFailed, RuntimeDraftDirty, PendingWriteFailed, Cancelled }

public sealed record LegacyImportDrainResult(LegacyImportDrainStatus Status, string? Detail = null)
{
    public bool IsClean => Status == LegacyImportDrainStatus.Clean;
    public IReadOnlySet<LegacyPreferenceId> PendingEditConflicts { get; init; } =
        new HashSet<LegacyPreferenceId>();
    public DataTransferCategories PendingContentCategories { get; init; } = DataTransferCategories.None;
}

public sealed record LegacyImportDraftConflict(
    IReadOnlySet<LegacyPreferenceId> PreferenceIds, string Reason);

public enum LegacyImportExecutionStatus
{
    NotStarted,
    AdmissionBlocked,
    DrainBlocked,
    CandidateRejected,
    NotCommitted,
    Committed,
    RefreshRequired,
    OutcomeUncertain
}

public sealed record LegacyImportExecutionResult(
    LegacyImportExecutionStatus Status,
    LegacyPreferenceImportResult? CoreResult = null,
    string? Detail = null)
{
    public bool IsCommitted => Status is LegacyImportExecutionStatus.Committed or LegacyImportExecutionStatus.RefreshRequired;
}

public sealed record LegacyImportReconciliationResult(
    bool Reconciled, string Consumer, string? Detail = null)
{
    public static LegacyImportReconciliationResult Success(string consumer = "all") =>
        new(true, consumer);
    public static LegacyImportReconciliationResult Failed(string consumer, string detail) =>
        new(false, consumer, detail);
}

/// <summary>
/// Production import executor boundary. MainPage supplies its existing
/// lifetime/admission, drain, Core transfer, and HotkeyService callbacks; the
/// class owns ordering and exactly-once callback accounting.
/// </summary>
public sealed class LegacyPreferencesImportCoordinator
{
    private readonly Func<bool> _admissionAvailable;
    private readonly Func<CancellationToken, Task<LegacyImportDrainResult>> _drain;
    private readonly Func<CancellationToken, Task<LegacyPreferenceImportResult>> _commit;
    private readonly Func<RecordingShortcutSettings, Func<RecordingShortcutSettings, Task>, Func<bool>, Task<HotkeySaveResult>>? _saveShortcut;
    private readonly Func<bool> _isTerminal;

    public LegacyPreferencesImportCoordinator(
        Func<bool> admissionAvailable,
        Func<CancellationToken, Task<LegacyImportDrainResult>> drain,
        Func<CancellationToken, Task<LegacyPreferenceImportResult>> commit,
        Func<RecordingShortcutSettings, Func<RecordingShortcutSettings, Task>, Func<bool>, Task<HotkeySaveResult>>? saveShortcut = null,
        Func<bool>? isTerminal = null)
    {
        _admissionAvailable = admissionAvailable ?? throw new ArgumentNullException(nameof(admissionAvailable));
        _drain = drain ?? throw new ArgumentNullException(nameof(drain));
        _commit = commit ?? throw new ArgumentNullException(nameof(commit));
        _saveShortcut = saveShortcut;
        _isTerminal = isTerminal ?? (() => false);
    }

    public async Task<LegacyImportExecutionResult> ExecuteAsync(
        RecordingShortcutSettings? proposedShortcut,
        RecordingShortcutSettings? currentShortcut,
        CancellationToken cancellationToken = default)
    {
        // Admission is intentionally synchronous, before the first await.
        if (!_admissionAvailable()) return new(LegacyImportExecutionStatus.AdmissionBlocked);
        LegacyImportDrainResult drain;
        try { drain = await _drain(cancellationToken); }
        catch (OperationCanceledException) { return new(LegacyImportExecutionStatus.DrainBlocked, Detail: "Import drain was cancelled."); }
        if (!drain.IsClean) return new(LegacyImportExecutionStatus.DrainBlocked, Detail: drain.Detail);
        // A reciprocal operation may have become active while an async drain
        // was waiting. Recheck before any confirmation/commit callback.
        if (!_admissionAvailable()) return new(LegacyImportExecutionStatus.AdmissionBlocked);

        LegacyPreferenceImportResult? coreResult = null;
        var callbackCalls = 0;
        async Task PersistWholeImportAsync(RecordingShortcutSettings _)
        {
            callbackCalls++;
            if (callbackCalls != 1) throw new InvalidOperationException("The import transaction callback was invoked more than once.");
            if (!_admissionAvailable()) throw new LegacyImportCallbackRejectedException();
            coreResult = await _commit(cancellationToken);
            // HotkeyService treats any normally-returning callback as a
            // successful persistence and promotes its candidate. A durable
            // Core rejection or uncertainty must instead restore the prior
            // binding while the captured result remains available to the UI.
            if (coreResult.Outcome is LegacyPreferencesCommitStatus.NotCommitted or LegacyPreferencesCommitStatus.OutcomeUncertain)
                throw new LegacyImportCallbackRejectedException();
        }

        try
        {
            if (proposedShortcut is not null && currentShortcut is not null && proposedShortcut != currentShortcut)
            {
                if (_saveShortcut is null)
                    return new(LegacyImportExecutionStatus.NotCommitted, Detail: "Shortcut persistence is unavailable.");
                // SaveAsync asserts its owner thread again after awaiting the
                // persistence callback; keep this continuation on MainPage's
                // UI context instead of opting out with ConfigureAwait(false).
                var saved = await _saveShortcut(proposedShortcut, PersistWholeImportAsync, _isTerminal);
                if (coreResult is not null) return Map(coreResult);
                return new(saved.Saved ? LegacyImportExecutionStatus.NotCommitted : LegacyImportExecutionStatus.CandidateRejected,
                    Detail: saved.Error);
            }

            coreResult = await _commit(cancellationToken);
            return Map(coreResult);
        }
        catch (OperationCanceledException)
        {
            return coreResult is not null ? Map(coreResult) : new(LegacyImportExecutionStatus.NotCommitted, Detail: "Import was cancelled before its outcome was established.");
        }
        catch (Exception)
        {
            return coreResult is not null ? Map(coreResult) : new(LegacyImportExecutionStatus.NotCommitted, Detail: "Import could not be committed.");
        }
    }

    private sealed class LegacyImportCallbackRejectedException : Exception { }

    private static LegacyImportExecutionResult Map(LegacyPreferenceImportResult result) =>
        result.Outcome switch
        {
            LegacyPreferencesCommitStatus.Committed => new(LegacyImportExecutionStatus.Committed, result),
            LegacyPreferencesCommitStatus.CommittedRefreshUnavailable => new(LegacyImportExecutionStatus.RefreshRequired, result),
            LegacyPreferencesCommitStatus.OutcomeUncertain => new(LegacyImportExecutionStatus.OutcomeUncertain, result),
            _ => new(LegacyImportExecutionStatus.NotCommitted, result)
        };
}

/// <summary>Pure App-side admission and typed preview/decision policy.</summary>
public static class LegacyPreferencesImportAppFlow
{
    public static readonly IReadOnlyList<LegacyPreferenceId> SelectablePreferenceIds =
    [
        LegacyPreferenceId.RecordingShortcut,
        LegacyPreferenceId.ActiveVocabularyProfile,
        LegacyPreferenceId.GrammarLevel,
        LegacyPreferenceId.GrammarCustomWords,
        LegacyPreferenceId.GrammarEnabled,
        LegacyPreferenceId.VadEnabled,
        LegacyPreferenceId.VadTrailingSilence,
        LegacyPreferenceId.SavedLicense,
        LegacyPreferenceId.CleanupEnabled,
        LegacyPreferenceId.CleanupSmartSpacing,
        LegacyPreferenceId.CleanupDisabledApps,
        LegacyPreferenceId.CleanupPerAppInstructions
    ];

    public static bool CanStart(bool terminal, bool dataBusy, bool modelBusy, bool loading,
        bool recorderBusy, bool hotkeyGestureActive) =>
        !terminal && !dataBusy && !modelBusy && !loading && !recorderBusy && !hotkeyGestureActive;

    /// <summary>Build item state without selecting anything implicitly.</summary>
    public static IReadOnlyList<LegacyPreferencePreviewItem> BuildPreviewItems(
        LegacyPreferencesImportPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.Selected
            .OrderBy(static id => PreferenceOrder(id))
            .Select(id => BuildItem(plan, id))
            .ToArray();
    }

    /// <summary>
    /// Compatibility name retained for callers of the old count-only helper.
    /// It now returns explicit no-op decisions for every prepared item.
    /// </summary>
    public static LegacyPreferencesImportDecisions SelectReady(
        LegacyPreferencesImportPlan plan, bool confirmDestinationConflicts = false)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new LegacyPreferencesImportDecisions(
            plan.Selected.Select(id => new LegacyPreferenceDecision(id, Import: false)));
    }

    /// <summary>Convert actual checkbox/chord/conflict state to Core decisions.</summary>
    public static LegacyPreferenceDecisionBuildResult BuildDecisions(
        LegacyPreferencesImportPlan plan,
        IEnumerable<LegacyPreferenceSelection> selections,
        bool historyPrivacyAcknowledged,
        IReadOnlySet<LegacyPreferenceId>? pendingEditConflicts = null,
        IReadOnlySet<string>? unavailableShortcutSources = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(selections);

        var issues = new List<LegacyPreferenceIssue>();
        var selectionList = selections.ToArray();
        var duplicateIds = selectionList.GroupBy(static selection => selection.Id)
            .Where(static group => group.Count() > 1)
            .Select(static group => group.Key)
            .ToArray();
        if (duplicateIds.Length != 0)
            return new(null, duplicateIds.Select(id => new LegacyPreferenceIssue(
                id, LegacyPreferenceStatus.Invalid, "Each preview item may have only one decision.")).ToArray());
        var byId = selectionList.ToDictionary(static selection => selection.Id);
        foreach (var selection in byId.Values)
        {
            if (!plan.Selected.Contains(selection.Id))
            {
                issues.Add(new(LegacyPreferenceId.Container, LegacyPreferenceStatus.Invalid,
                    "A preview decision referred to an item that was not prepared."));
                continue;
            }

            if (!selection.Import) continue;
            var item = BuildItem(plan, selection.Id);
            if (pendingEditConflicts?.Contains(selection.Id) == true)
            {
                issues.Add(new(selection.Id, LegacyPreferenceStatus.PendingEditConflict,
                    "An explicit native draft is still being edited; this item remains disabled."));
                continue;
            }
            if (selection.Id == LegacyPreferenceId.RecordingShortcut &&
                selection.SelectedShortcutSource is not null &&
                unavailableShortcutSources?.Contains(selection.SelectedShortcutSource) == true)
            {
                issues.Add(new(selection.Id, LegacyPreferenceStatus.Unavailable,
                    "That recording shortcut is unavailable; choose another candidate."));
                continue;
            }
            var explicitShortcut = selection.Id == LegacyPreferenceId.RecordingShortcut &&
                item.RequiresExplicitChoice && item.ShortcutCandidates.Any(candidate =>
                    candidate.Status == LegacyPreferenceStatus.Ready &&
                    string.Equals(candidate.SourceText, selection.SelectedShortcutSource, StringComparison.Ordinal));
            if (selection.Id == LegacyPreferenceId.RecordingShortcut && selection.SelectedShortcutSource is not null &&
                !item.ShortcutCandidates.Any(candidate => candidate.Status == LegacyPreferenceStatus.Ready &&
                    string.Equals(candidate.SourceText, selection.SelectedShortcutSource, StringComparison.Ordinal)))
            {
                issues.Add(new(selection.Id, LegacyPreferenceStatus.Unavailable,
                    "The selected recording shortcut is not supported by the prepared preview."));
                continue;
            }
            if ((item.Status is LegacyPreferenceStatus.Missing or LegacyPreferenceStatus.Invalid or
                LegacyPreferenceStatus.Unsupported or LegacyPreferenceStatus.Unavailable or
                LegacyPreferenceStatus.RequiresNativeEnable or LegacyPreferenceStatus.PendingEditConflict)
                && !explicitShortcut)
            {
                issues.Add(new(selection.Id, item.Status, "This item is not available for import."));
                continue;
            }
            if (item.RequiresExplicitChoice && selection.Id == LegacyPreferenceId.RecordingShortcut && !explicitShortcut)
            {
                issues.Add(new(selection.Id, LegacyPreferenceStatus.Invalid,
                    "Choose one supported recording shortcut before importing."));
                continue;
            }
            if (item.Status == LegacyPreferenceStatus.DestinationConflict &&
                !selection.ConfirmDestinationConflict)
            {
                issues.Add(new(selection.Id, LegacyPreferenceStatus.DestinationConflict,
                    "Confirm replacement of the existing native value."));
                continue;
            }
            if (item.Status == LegacyPreferenceStatus.RequiresNativeEnable &&
                !selection.ConfirmRequiresNativeEnable)
            {
                issues.Add(new(selection.Id, LegacyPreferenceStatus.RequiresNativeEnable,
                    "Native enablement must be explicitly confirmed."));
            }
        }

        if (plan.RequireHistoryPrivacyAcknowledgement && !historyPrivacyAcknowledged)
        {
            issues.Add(new(LegacyPreferenceId.Container, LegacyPreferenceStatus.Invalid,
                "Acknowledge the native history-saving behavior before importing."));
        }
        if (issues.Count != 0) return new(null, issues);

        var decisions = new LegacyPreferencesImportDecisions(
            plan.Selected.Select(id => byId.TryGetValue(id, out var selection)
                ? new LegacyPreferenceDecision(id, selection.Import,
                    selection.ConfirmDestinationConflict, selection.ConfirmRequiresNativeEnable,
                    selection.EnableGlobalShortcut, selection.PreserveNativeHoldMode,
                    selection.SelectedShortcutSource)
                : new LegacyPreferenceDecision(id, Import: false)),
            historyPrivacyAcknowledged);
        return new(decisions, []);
    }

    /// <summary>Preserve explicit drafts while excluding only coupled imports.</summary>
    public static LegacyPreferencesImportDecisions ExcludePendingDraftConflicts(
        LegacyPreferencesImportDecisions decisions, IReadOnlySet<LegacyPreferenceId> conflicts)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        ArgumentNullException.ThrowIfNull(conflicts);
        var retained = decisions.Decisions.Values.Select(decision =>
            conflicts.Contains(decision.Id) ? decision with { Import = false } : decision);
        return new LegacyPreferencesImportDecisions(retained, decisions.HistoryPrivacyAcknowledged);
    }

    public static string Describe(LegacyPreferencesImportPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var items = BuildPreviewItems(plan);
        var ready = items.Count(item => item.Status is LegacyPreferenceStatus.Ready or LegacyPreferenceStatus.DestinationConflict);
        var review = items.Count(item => item.Status is not LegacyPreferenceStatus.Ready);
        return $"Captured {items.Count} compatible legacy preference item(s); {ready} can be reviewed for import and {review} require review or remain unavailable. The source snapshot is immutable for this review.";
    }

    public static string Label(LegacyPreferenceId id) => id switch
    {
        LegacyPreferenceId.RecordingShortcut => "Recording shortcut",
        LegacyPreferenceId.ActiveVocabularyProfile => "Active vocabulary profile",
        LegacyPreferenceId.GrammarLevel => "Grammar level",
        LegacyPreferenceId.GrammarCustomWords => "Grammar custom words",
        LegacyPreferenceId.GrammarEnabled => "Grammar enabled preference",
        LegacyPreferenceId.VadEnabled => "Voice detection enabled",
        LegacyPreferenceId.VadTrailingSilence => "Voice detection pause",
        LegacyPreferenceId.SavedLicense => "Saved license",
        LegacyPreferenceId.CleanupEnabled => "Application-aware cleanup",
        LegacyPreferenceId.CleanupSmartSpacing => "Cleanup smart spacing",
        LegacyPreferenceId.CleanupDisabledApps => "Cleanup application exclusions",
        LegacyPreferenceId.CleanupPerAppInstructions => "Stored edit instructions (inactive)",
        _ => "Legacy preference"
    };

    /// <summary>Message used by the production preview when no vocabulary rows accompany a profile.</summary>
    public static string? EmptyProfileNotice(LegacyPreferencesImportPlan plan,
        DataTransferCategories categories)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return categories.HasFlag(DataTransferCategories.Vocabulary) &&
            plan.Selected.Contains(LegacyPreferenceId.ActiveVocabularyProfile) &&
            plan.Values.ContainsKey(LegacyPreferenceId.ActiveVocabularyProfile) &&
            plan.SelectedVocabularyRows == 0
            ? "An empty profile is valid; native WhisperDesk will remember the profile without inventing entries."
            : null;
    }

    /// <summary>Finite, non-secret presentation for preparation failure before a plan exists.</summary>
    public static string DescribePreparationFailure(LegacyPreferencesPreparationException failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        var cleanup = failure.CleanupStatus switch
        {
            LegacyPreferencesPreparationCleanupStatus.Retained => " The private review snapshot was retained safely for cleanup review.",
            LegacyPreferencesPreparationCleanupStatus.Unavailable => " Private snapshot cleanup status is unavailable; review the local recovery state.",
            _ => string.Empty
        };
        return failure.WasCancelled
            ? "Preference preview cancelled before a plan was available; no values changed." + cleanup
            : "Preference preview could not be prepared; no values changed." + cleanup;
    }

    private static LegacyPreferencePreviewItem BuildItem(LegacyPreferencesImportPlan plan,
        LegacyPreferenceId id)
    {
        var issue = plan.Issues.LastOrDefault(item => item.Id == id);
        var status = issue?.Status ?? (plan.Values.ContainsKey(id)
            ? LegacyPreferenceStatus.Ready
            : LegacyPreferenceStatus.Missing);
        var candidates = id == LegacyPreferenceId.RecordingShortcut
            ? plan.Parsed.ShortcutCandidates.ToArray()
            : Array.Empty<LegacyShortcutCandidate>();
        var requiresChoice = id == LegacyPreferenceId.RecordingShortcut &&
            candidates.Any(candidate => candidate.Status == LegacyPreferenceStatus.Ready);

        plan.Values.TryGetValue(id, out var legacy);
        plan.Destination.TryGetValue(id, out var native);

        // The Core parser reports a requested grammar enable as a warning for
        // every source. It is importable when native grammar is already on;
        // otherwise the warning remains a hard, explicit native-control step.
        if (id == LegacyPreferenceId.GrammarEnabled && issue?.Status == LegacyPreferenceStatus.RequiresNativeEnable &&
            string.Equals(native, "true", StringComparison.Ordinal) && string.Equals(legacy, "true", StringComparison.Ordinal))
            status = LegacyPreferenceStatus.Ready;

        // A destination difference is a separate explicit choice in the UI.
        if (issue is null && plan.Values.TryGetValue(id, out var sourceValue) &&
            plan.Destination.TryGetValue(id, out var destinationValue) &&
            destinationValue is not null && !string.Equals(
                ProposedDestination(id, sourceValue), destinationValue, StringComparison.Ordinal))
            status = LegacyPreferenceStatus.DestinationConflict;

        var itemCount = id == LegacyPreferenceId.GrammarCustomWords
            ? CountWords(legacy)
            : issue?.ItemCount;
        return new(id, Label(id), status, false,
            SafeDisplay(id, legacy), SafeDisplay(id, native), itemCount,
            id == LegacyPreferenceId.SavedLicense, requiresChoice, candidates);
    }

    private static int PreferenceOrder(LegacyPreferenceId id) => id switch
    {
        LegacyPreferenceId.RecordingShortcut => 0,
        LegacyPreferenceId.ActiveVocabularyProfile => 1,
        LegacyPreferenceId.GrammarLevel => 2,
        LegacyPreferenceId.GrammarCustomWords => 3,
        LegacyPreferenceId.GrammarEnabled => 4,
        LegacyPreferenceId.VadEnabled => 5,
        LegacyPreferenceId.VadTrailingSilence => 6,
        LegacyPreferenceId.SavedLicense => 7,
        LegacyPreferenceId.CleanupEnabled => 8,
        LegacyPreferenceId.CleanupSmartSpacing => 9,
        LegacyPreferenceId.CleanupDisabledApps => 10,
        LegacyPreferenceId.CleanupPerAppInstructions => 11,
        _ => 99
    };

    private static string? ProposedDestination(LegacyPreferenceId id, string? value) => id switch
    {
        LegacyPreferenceId.RecordingShortcut => value is null ? null : $"true\u001f{value}\u001ftoggle",
        _ => value
    };

    private static string? SafeDisplay(LegacyPreferenceId id, string? value)
    {
        if (value is null || id == LegacyPreferenceId.SavedLicense) return null;
        if (id == LegacyPreferenceId.RecordingShortcut && value.Contains('\u001f'))
        {
            var parts = value.Split('\u001f');
            return parts.Length >= 3
                ? $"Enabled: {parts[0]}; chord: {parts[1]}; mode: {parts[2]}"
                : "Native shortcut settings are present (details unavailable).";
        }
        if (id == LegacyPreferenceId.GrammarCustomWords)
            return $"{CountWords(value)} custom word(s) (word text hidden)";
        if (id == LegacyPreferenceId.CleanupDisabledApps)
            return $"{CountWords(value)?.ToString() ?? "Unknown number of"} excluded application(s). Review executable names in Cleanup settings after import.";
        if (id == LegacyPreferenceId.CleanupPerAppInstructions)
            return $"{CountInstructions(value)?.ToString() ?? "Unknown number of"} stored instruction(s). Text is hidden here and remains inactive; importing does not apply instructions to dictation.";
        if (id == LegacyPreferenceId.VadTrailingSilence)
            return $"{value} milliseconds";
        return value;
    }

    private static int? CountWords(string? value)
    {
        if (string.IsNullOrEmpty(value)) return value is null ? null : 0;
        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.GetArrayLength()
                : null;
        }
        catch (JsonException) { return null; }
    }

    private static int? CountInstructions(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.EnumerateObject().Count() : null;
        }
        catch (JsonException) { return null; }
    }
}
