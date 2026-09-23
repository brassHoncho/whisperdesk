using WhisperDesk.Core;

namespace WhisperDesk_App;

/// <summary>Independent durable facts used to select affected consumers.</summary>
public sealed record LegacyImportAffectedState(
    IReadOnlySet<LegacyPreferenceId> PreferenceIds,
    DataTransferCategories ContentCategories)
{
    public static LegacyImportAffectedState FromExecution(LegacyImportExecutionResult execution)
    {
        ArgumentNullException.ThrowIfNull(execution);
        var core = execution.CoreResult;
        return new(
            core?.OutcomeReceipt?.AffectedPreferenceIds.ToHashSet() ?? core?.Imported.ToHashSet() ?? [],
            core?.OutcomeReceipt?.AffectedContentCategories ?? DataTransferCategories.None);
    }

    public static LegacyImportAffectedState FromResolution(
        LegacyImportAffectedState prior, LegacyImportOutcomeResolution resolution)
    {
        ArgumentNullException.ThrowIfNull(prior);
        ArgumentNullException.ThrowIfNull(resolution);
        return new(prior.PreferenceIds.Union(resolution.AffectedPreferences).ToHashSet(),
            prior.ContentCategories | resolution.ContentCategories);
    }

    public bool Has(LegacyPreferenceId id) => PreferenceIds.Contains(id);
    public bool HasContent(DataTransferCategories category) => ContentCategories.HasFlag(category);
}

public sealed record LegacyImportConsumerAdapters(
    Func<CancellationToken, Task<LegacyImportReconciliationResult>>? Shortcut = null,
    Func<CancellationToken, Task<LegacyImportReconciliationResult>>? Vocabulary = null,
    Func<CancellationToken, Task<LegacyImportReconciliationResult>>? Grammar = null,
    Func<CancellationToken, Task<LegacyImportReconciliationResult>>? Vad = null,
    Func<CancellationToken, Task<LegacyImportReconciliationResult>>? History = null,
    Func<CancellationToken, Task<LegacyImportReconciliationResult>>? Snippets = null,
    Func<CancellationToken, Task<LegacyImportReconciliationResult>>? License = null,
    Func<CancellationToken, Task<LegacyImportReconciliationResult>>? Cleanup = null);

/// <summary>
/// Production consumer selection and sequencing. Each consumer is explicit;
/// row counts never decide whether a durable affected category is reconciled.
/// </summary>
public sealed class LegacyImportConsumerReconciler
{
    public async Task<LegacyImportReconciliationResult> ReconcileAsync(
        LegacyImportAffectedState affected,
        LegacyImportConsumerAdapters adapters,
        CancellationToken cancellationToken = default,
        Func<bool>? isTerminal = null)
    {
        ArgumentNullException.ThrowIfNull(affected);
        ArgumentNullException.ThrowIfNull(adapters);
        isTerminal ??= static () => false;

        var steps = new List<(string Name, Func<CancellationToken, Task<LegacyImportReconciliationResult>>? Run)>();
        if (affected.Has(LegacyPreferenceId.RecordingShortcut)) steps.Add(("shortcut", adapters.Shortcut));
        if (affected.Has(LegacyPreferenceId.ActiveVocabularyProfile) || affected.HasContent(DataTransferCategories.Vocabulary))
            steps.Add(("vocabulary", adapters.Vocabulary));
        if (affected.Has(LegacyPreferenceId.GrammarEnabled) || affected.Has(LegacyPreferenceId.GrammarLevel) ||
            affected.Has(LegacyPreferenceId.GrammarCustomWords) || affected.HasContent(DataTransferCategories.Vocabulary))
            steps.Add(("grammar", adapters.Grammar));
        if (affected.Has(LegacyPreferenceId.VadEnabled) || affected.Has(LegacyPreferenceId.VadTrailingSilence))
            steps.Add(("vad", adapters.Vad));
        if (affected.Has(LegacyPreferenceId.CleanupEnabled) || affected.Has(LegacyPreferenceId.CleanupSmartSpacing) ||
            affected.Has(LegacyPreferenceId.CleanupDisabledApps) || affected.Has(LegacyPreferenceId.CleanupPerAppInstructions))
            steps.Add(("cleanup", adapters.Cleanup));
        if (affected.HasContent(DataTransferCategories.History)) steps.Add(("history", adapters.History));
        if (affected.HasContent(DataTransferCategories.Snippets)) steps.Add(("snippets", adapters.Snippets));
        if (affected.Has(LegacyPreferenceId.SavedLicense)) steps.Add(("license", adapters.License));

        foreach (var (name, run) in steps)
        {
            if (isTerminal()) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
            if (run is null) return LegacyImportReconciliationResult.Failed(name, $"The {name} consumer is unavailable.");
            LegacyImportReconciliationResult result;
            try { result = await run(cancellationToken); }
            catch (OperationCanceledException) { return LegacyImportReconciliationResult.Failed(name, $"The {name} consumer was cancelled before settling."); }
            catch { return LegacyImportReconciliationResult.Failed(name, $"The {name} consumer could not settle."); }
            if (isTerminal()) return LegacyImportReconciliationResult.Failed("shutdown", "WhisperDesk is closing.");
            if (!result.Reconciled) return result with { Consumer = string.IsNullOrWhiteSpace(result.Consumer) ? name : result.Consumer };
        }
        return LegacyImportReconciliationResult.Success("all");
    }
}
