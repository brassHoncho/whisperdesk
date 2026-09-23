using WhisperDesk.Core;

namespace WhisperDesk_App;

public enum LegacyImportControllerState
{
    Completed,
    NotCommitted,
    ReconciliationBlocked,
    OutcomeUncertain,
    Terminal
}

public sealed record LegacyImportControllerResult(
    LegacyImportControllerState State,
    LegacyImportExecutionResult Execution,
    LegacyImportReconciliationResult? Reconciliation = null,
    LegacyImportOutcomeResolution? Resolution = null)
{
    public bool IsCompleted => State == LegacyImportControllerState.Completed;
}

/// <summary>
/// The production sequencing owner for one prepared legacy preferences flow.
/// MainPage supplies control/service adapters; this class owns the finite
/// execute, outcome-resolution, reconciliation and retained-block transitions.
/// </summary>
public sealed class LegacyPreferencesImportController
{
    private readonly Func<RecordingShortcutSettings?, RecordingShortcutSettings?, CancellationToken, Task<LegacyImportExecutionResult>> _execute;
    private readonly Func<LegacyImportOutcomeReceipt?, CancellationToken, Task<LegacyImportOutcomeResolution>> _resolve;
    private readonly Func<LegacyImportExecutionResult, Task> _retain;
    private readonly Func<Task> _release;
    private readonly Func<bool> _isTerminal;
    private readonly Func<bool>? _admissionAvailable;
    private readonly Func<CancellationToken, Task<LegacyImportDrainResult>>? _drain;
    private readonly LegacyImportConsumerReconciler _reconciler;
    private readonly Func<LegacyImportExecutionResult, LegacyImportAffectedState, LegacyImportConsumerAdapters> _consumerAdapters;
    private LegacyImportExecutionResult? _pendingExecution;
    private LegacyImportAffectedState? _pendingAffected;

    public LegacyPreferencesImportController(
        Func<RecordingShortcutSettings?, RecordingShortcutSettings?, CancellationToken, Task<LegacyImportExecutionResult>> execute,
        Func<LegacyImportOutcomeReceipt?, CancellationToken, Task<LegacyImportOutcomeResolution>> resolve,
        Func<LegacyImportExecutionResult, Task> retain,
        Func<Task> release,
        LegacyImportConsumerReconciler reconciler,
        Func<LegacyImportExecutionResult, LegacyImportAffectedState, LegacyImportConsumerAdapters> consumerAdapters,
        Func<bool>? isTerminal = null,
        Func<bool>? admissionAvailable = null,
        Func<CancellationToken, Task<LegacyImportDrainResult>>? drain = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));
        _retain = retain ?? throw new ArgumentNullException(nameof(retain));
        _release = release ?? throw new ArgumentNullException(nameof(release));
        _isTerminal = isTerminal ?? (() => false);
        _admissionAvailable = admissionAvailable;
        _drain = drain;
        _reconciler = reconciler ?? throw new ArgumentNullException(nameof(reconciler));
        _consumerAdapters = consumerAdapters ?? throw new ArgumentNullException(nameof(consumerAdapters));
    }

    public async Task<LegacyImportControllerResult> ExecuteAsync(
        RecordingShortcutSettings? proposedShortcut,
        RecordingShortcutSettings? currentShortcut,
        CancellationToken cancellationToken = default)
    {
        if (_admissionAvailable is not null && !_admissionAvailable())
            return new(LegacyImportControllerState.NotCommitted,
                new LegacyImportExecutionResult(LegacyImportExecutionStatus.AdmissionBlocked));
        if (_drain is not null)
        {
            LegacyImportDrainResult drain;
            try { drain = await _drain(cancellationToken); }
            catch (OperationCanceledException)
            {
                return new(LegacyImportControllerState.NotCommitted,
                    new LegacyImportExecutionResult(LegacyImportExecutionStatus.DrainBlocked,
                        Detail: "Import drain was cancelled."));
            }
            if (!drain.IsClean)
                return new(LegacyImportControllerState.NotCommitted,
                    new LegacyImportExecutionResult(LegacyImportExecutionStatus.DrainBlocked,
                        Detail: drain.Detail));
            if (_admissionAvailable is not null && !_admissionAvailable())
                return new(LegacyImportControllerState.NotCommitted,
                    new LegacyImportExecutionResult(LegacyImportExecutionStatus.AdmissionBlocked));
        }
        var execution = await _execute(proposedShortcut, currentShortcut, cancellationToken);
        if (_isTerminal())
        {
            _pendingExecution = execution;
            await _retain(execution);
            return new(LegacyImportControllerState.Terminal, execution);
        }

        LegacyImportAffectedState? resolvedAffected = null;
        if (execution.Status == LegacyImportExecutionStatus.OutcomeUncertain)
        {
            var resolution = await _resolve(execution.CoreResult?.OutcomeReceipt, cancellationToken);
            if (_isTerminal())
            {
                _pendingExecution = execution;
                await _retain(execution);
                return new(LegacyImportControllerState.Terminal, execution, Resolution: resolution);
            }
            if (resolution.Status == LegacyImportOutcomeResolutionStatus.NotCommitted)
            {
                var settled = AsNotCommitted(execution);
                await _release();
                if (_isTerminal()) return new(LegacyImportControllerState.Terminal, settled, Resolution: resolution);
                return new(LegacyImportControllerState.NotCommitted, settled, Resolution: resolution);
            }
            if (!resolution.IsCommitted)
            {
                _pendingExecution = execution;
                _pendingAffected = LegacyImportAffectedState.FromExecution(execution);
                await _retain(execution);
                return new(LegacyImportControllerState.OutcomeUncertain, execution, Resolution: resolution);
            }
            var core = execution.CoreResult! with
            {
                Imported = resolution.AffectedPreferences,
                Outcome = LegacyPreferencesCommitStatus.Committed,
                Committed = true
            };
            execution = execution with
            {
                Status = LegacyImportExecutionStatus.Committed,
                CoreResult = core
            };
            resolvedAffected = LegacyImportAffectedState.FromResolution(
                LegacyImportAffectedState.FromExecution(execution), resolution);
        }

        if (!execution.IsCommitted)
        {
            // Keep the same reserved operation/plan live for a correctable
            // candidate registration failure. MainPage reopens its preview;
            // cancellation or a terminal path releases the reservation.
            if (execution.Status == LegacyImportExecutionStatus.CandidateRejected)
                return new(LegacyImportControllerState.NotCommitted, execution);
            await _release();
            if (_isTerminal()) return new(LegacyImportControllerState.Terminal, execution);
            return new(LegacyImportControllerState.NotCommitted, execution);
        }

        if (_isTerminal())
        {
            await _retain(execution);
            return new(LegacyImportControllerState.Terminal, execution);
        }
        LegacyImportReconciliationResult? reconciliation = null;
        {
            var affected = resolvedAffected ?? LegacyImportAffectedState.FromExecution(execution);
            var adapters = _consumerAdapters?.Invoke(execution, affected);
            if (adapters is null)
            {
                _pendingExecution = execution;
                _pendingAffected = affected;
                await _retain(execution);
                return new(LegacyImportControllerState.ReconciliationBlocked, execution,
                    LegacyImportReconciliationResult.Failed("reconciliation", "Consumer adapters are unavailable."));
            }
            reconciliation = await _reconciler.ReconcileAsync(affected, adapters, cancellationToken, _isTerminal);
            if (_isTerminal())
            {
                _pendingExecution = execution;
                await _retain(execution);
                return new(LegacyImportControllerState.Terminal, execution, reconciliation);
            }
            if (!reconciliation.Reconciled)
            {
                _pendingExecution = execution;
                _pendingAffected = affected;
                await _retain(execution);
                return new(LegacyImportControllerState.ReconciliationBlocked, execution, reconciliation);
            }
        }
        await _release();
        if (_isTerminal()) return new(LegacyImportControllerState.Terminal, execution, reconciliation);
        return new(LegacyImportControllerState.Completed, execution, reconciliation);
    }

    /// <summary>Retries only durable resolution/reconciliation; it never replays Core.</summary>
    public async Task<LegacyImportControllerResult> RetryAsync(CancellationToken cancellationToken = default)
    {
        var execution = _pendingExecution;
        if (execution is null)
            return new(LegacyImportControllerState.NotCommitted,
                new LegacyImportExecutionResult(LegacyImportExecutionStatus.NotCommitted,
                    Detail: "There is no pending import reconciliation."));
        var affected = _pendingAffected ?? LegacyImportAffectedState.FromExecution(execution);
        LegacyImportOutcomeResolution? resolution = null;
        if (execution.Status == LegacyImportExecutionStatus.OutcomeUncertain)
        {
            resolution = await _resolve(execution.CoreResult?.OutcomeReceipt, cancellationToken);
            if (_isTerminal()) { await _retain(execution); return new(LegacyImportControllerState.Terminal, execution, Resolution: resolution); }
            if (resolution.Status == LegacyImportOutcomeResolutionStatus.NotCommitted)
            {
                var settled = AsNotCommitted(execution);
                _pendingExecution = null; _pendingAffected = null; await _release();
                if (_isTerminal()) return new(LegacyImportControllerState.Terminal, settled, Resolution: resolution);
                return new(LegacyImportControllerState.NotCommitted, settled, Resolution: resolution);
            }
            if (!resolution.IsCommitted)
                return new(LegacyImportControllerState.OutcomeUncertain, execution, Resolution: resolution);
            var core = execution.CoreResult! with
            {
                Imported = resolution.AffectedPreferences,
                Outcome = LegacyPreferencesCommitStatus.Committed,
                Committed = true
            };
            execution = execution with { Status = LegacyImportExecutionStatus.Committed, CoreResult = core };
            affected = LegacyImportAffectedState.FromResolution(affected, resolution);
        }
        if (_reconciler is null || _consumerAdapters is null)
            return new(LegacyImportControllerState.ReconciliationBlocked, execution,
                LegacyImportReconciliationResult.Failed("reconciliation", "Consumer adapters are unavailable."));
        var reconciliation = await _reconciler.ReconcileAsync(affected, _consumerAdapters(execution, affected), cancellationToken, _isTerminal);
        if (_isTerminal()) { _pendingExecution = execution; _pendingAffected = affected; await _retain(execution); return new(LegacyImportControllerState.Terminal, execution, reconciliation, resolution); }
        if (!reconciliation.Reconciled)
        {
            _pendingExecution = execution; _pendingAffected = affected;
            await _retain(execution);
            return new(LegacyImportControllerState.ReconciliationBlocked, execution, reconciliation, resolution);
        }
        _pendingExecution = null; _pendingAffected = null;
        await _release();
        if (_isTerminal()) return new(LegacyImportControllerState.Terminal, execution, reconciliation, resolution);
        return new(LegacyImportControllerState.Completed, execution, reconciliation, resolution);
    }

    private static LegacyImportExecutionResult AsNotCommitted(LegacyImportExecutionResult execution) =>
        execution with
        {
            Status = LegacyImportExecutionStatus.NotCommitted,
            CoreResult = execution.CoreResult is null
                ? null
                : execution.CoreResult with
                {
                    Committed = false,
                    Outcome = LegacyPreferencesCommitStatus.NotCommitted
                }
        };
}
