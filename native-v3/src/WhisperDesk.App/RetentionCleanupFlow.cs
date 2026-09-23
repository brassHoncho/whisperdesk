using System.Globalization;
using WhisperDesk.Core;

namespace WhisperDesk_App;

internal enum DataOperationSurface { None, DataTransfer, PrivacyCleanup }

internal static class DataOperationNavigation
{
    internal static string ActiveTag(DataOperationSurface surface) =>
        surface == DataOperationSurface.PrivacyCleanup ? "privacy" : "data";

    internal static bool ShouldRedirect(
        bool busy,
        DataOperationSurface surface,
        string? selectedTag,
        bool settingsSelected,
        bool ordinaryMenuItem) =>
        busy &&
        (settingsSelected ||
         !ordinaryMenuItem ||
         !string.Equals(selectedTag, ActiveTag(surface), StringComparison.Ordinal));
}

internal readonly record struct RetentionCleanupInputDecision(bool CanPreview, int? Days);

internal static class RetentionCleanupInput
{
    internal static bool TryParseDays(string? text, out int days)
    {
        days = 0;
        if (string.IsNullOrEmpty(text) || text.Length > 5) return false;
        foreach (var character in text)
        {
            if (character is < '0' or > '9') return false;
            days = checked((days * 10) + character - '0');
        }
        return days is >= 1 and <= 36_500;
    }

    internal static RetentionCleanupInputDecision Decide(
        bool explicitAge,
        string? currentText,
        bool normalAdmission,
        bool unknownReviewed)
    {
        if (!explicitAge || !normalAdmission || !unknownReviewed ||
            !TryParseDays(currentText, out var days))
            return new(false, null);
        return new(true, days);
    }
}

internal enum RetentionCleanupStatusKind
{
    Terminal,
    AdmissionRefused,
    Draining,
    Previewing,
    AwaitingConfirmation,
    Applying,
    Cancelled,
    Declined,
    NoMatchingHistory,
    LimitExceeded,
    PreviewFailed,
    Committed,
    RefreshFailed,
    Refused,
    OutcomeUnknown,
    EndFailed
}

internal sealed record RetentionCleanupStatus(
    RetentionCleanupStatusKind Kind,
    HistoryRetentionPreview? Preview = null,
    HistoryRetentionApplyResult? ApplyResult = null,
    Exception? Error = null);

internal sealed record RetentionCleanupRunResult(
    RetentionCleanupStatusKind Kind,
    HistoryRetentionPreview? Preview = null,
    HistoryRetentionApplyResult? ApplyResult = null,
    Exception? RefreshError = null,
    Exception? OperationError = null);

internal enum RetentionUnknownReviewResult { Refused, Completed, Failed, Terminal }

internal static class RetentionUnknownReviewFlow
{
    internal static async Task<RetentionUnknownReviewResult> RunAsync(
        TerminalOperations lifetime,
        Func<bool> canStart,
        Action<bool> setBusy,
        Func<Task> refresh,
        Func<bool> canNavigate,
        Action navigate,
        Action<Exception> publishFailure)
    {
        using var work = lifetime.Enter();
        if (work is null) return RetentionUnknownReviewResult.Terminal;
        if (!canStart()) return RetentionUnknownReviewResult.Refused;

        setBusy(true);
        try
        {
            await refresh();
            if (lifetime.IsClosing) return RetentionUnknownReviewResult.Terminal;
            if (!canNavigate()) return RetentionUnknownReviewResult.Refused;
            navigate();
            return RetentionUnknownReviewResult.Completed;
        }
        catch (Exception error)
        {
            if (lifetime.IsClosing) return RetentionUnknownReviewResult.Terminal;
            publishFailure(error);
            return RetentionUnknownReviewResult.Failed;
        }
        finally
        {
            if (!lifetime.IsClosing) setBusy(false);
        }
    }
}

internal static class RetentionCleanupText
{
    private const string Unknown = "Cleanup outcome is unknown. Some or all selected history may have been deleted. Refresh and review History before starting a new cleanup.";

    internal static string PrimaryButton(HistoryRetentionPreview preview) =>
        $"Delete {preview.CandidateCount} transcripts";

    internal static string Confirmation(HistoryRetentionPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.Request.CutoffUtc is not { } cutoff || preview.CandidateCount is not { } count)
            throw new ArgumentException("An actionable cleanup preview is required.", nameof(preview));
        var fixedCutoff = cutoff.ToUniversalTime().ToString(
            "yyyy-MM-dd HH:mm:ss.FFFFFFF 'UTC'",
            CultureInfo.InvariantCulture);
        return $"{count} transcripts were older than {fixedCutoff} in this preview. Transcripts at that instant or later are kept.\n\n" +
            $"{preview.PreservedUnusableMetadataRows} rows with unusable metadata will be kept. No transcript text was loaded for this preview.\n\n" +
            "This deletes only the previewed matching history. Vocabulary, snippets, settings, license, recordings and recovery audio, the old app's database and backups stay unchanged. " +
            "This action cannot be undone here. It is not secure erasure; copies may remain in SQLite storage, journals and backups.";
    }

    internal static string Status(RetentionCleanupStatus status) => status.Kind switch
    {
        RetentionCleanupStatusKind.Draining => "Waiting for pending local changes before reviewing history…",
        RetentionCleanupStatusKind.Previewing => "Reviewing bounded transcript metadata…",
        RetentionCleanupStatusKind.AwaitingConfirmation => "Cleanup preview ready. Confirm deletion or close the dialog.",
        RetentionCleanupStatusKind.Applying => "Deleting only the previewed matching history…",
        RetentionCleanupStatusKind.Cancelled => "Cleanup cancelled; no deletion was committed by this attempt.",
        RetentionCleanupStatusKind.Declined => "Cleanup cancelled; nothing was deleted.",
        RetentionCleanupStatusKind.NoMatchingHistory => "No matching history",
        RetentionCleanupStatusKind.LimitExceeded => "This history exceeds the safe cleanup limit. Nothing was deleted. Cleanup is unavailable for this preview.",
        RetentionCleanupStatusKind.PreviewFailed => "Cleanup preview failed. Nothing was deleted. Choose an age and preview again.",
        RetentionCleanupStatusKind.Committed => Committed(status.ApplyResult),
        RetentionCleanupStatusKind.RefreshFailed => Committed(status.ApplyResult),
        RetentionCleanupStatusKind.Refused => Refused(status.ApplyResult),
        RetentionCleanupStatusKind.OutcomeUnknown => Unknown,
        RetentionCleanupStatusKind.EndFailed => "Cleanup work settled, but the controls could not finish restoring. Restart WhisperDesk before trying another cleanup.",
        _ => ""
    };

    private static string Committed(HistoryRetentionApplyResult? result)
    {
        if (result is not { DeletedRows: { } deleted, MissingRows: { } missing, ChangedRows: { } changed })
            return Unknown;
        return $"Deleted {deleted} transcripts. {missing} previewed rows were already missing; {changed} had changed and were kept.";
    }

    private static string Refused(HistoryRetentionApplyResult? result)
    {
        var detail = result?.Refusal switch
        {
            HistoryRetentionRefusal.DatabaseChanged or HistoryRetentionRefusal.WrongStore =>
                "The local history database changed after the preview.",
            HistoryRetentionRefusal.UnsupportedDatabase =>
                "The local history database is not supported for cleanup.",
            HistoryRetentionRefusal.AlreadyConsumed =>
                "That preview was already used.",
            HistoryRetentionRefusal.PreviewNotReady =>
                "The preview was incomplete or invalid.",
            _ => "The preview could not be applied safely."
        };
        return "Cleanup was refused; this attempt deleted nothing. Preview again before trying another cleanup. " + detail;
    }
}

internal sealed class RetentionCleanupFlow
{
    private readonly TerminalOperations _lifetime;
    private readonly TimeProvider _clock;
    private readonly Func<CancellationToken?> _begin;
    private readonly Func<CancellationToken, Task> _drain;
    private readonly Func<HistoryRetentionRequest, CancellationToken, Task<HistoryRetentionPreview>> _preview;
    private readonly Func<HistoryRetentionPreview, Task<bool>> _confirm;
    private readonly Func<HistoryRetentionPreview, CancellationToken, Task<HistoryRetentionApplyResult>> _apply;
    private readonly Func<Task> _refreshCommitted;
    private readonly Func<Task> _end;
    private readonly Action<RetentionCleanupStatus> _publish;

    internal RetentionCleanupFlow(
        TerminalOperations lifetime,
        TimeProvider clock,
        Func<CancellationToken?> begin,
        Func<CancellationToken, Task> drain,
        Func<HistoryRetentionRequest, CancellationToken, Task<HistoryRetentionPreview>> preview,
        Func<HistoryRetentionPreview, Task<bool>> confirm,
        Func<HistoryRetentionPreview, CancellationToken, Task<HistoryRetentionApplyResult>> apply,
        Func<Task> refreshCommitted,
        Func<Task> end,
        Action<RetentionCleanupStatus> publish)
    {
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _begin = begin ?? throw new ArgumentNullException(nameof(begin));
        _drain = drain ?? throw new ArgumentNullException(nameof(drain));
        _preview = preview ?? throw new ArgumentNullException(nameof(preview));
        _confirm = confirm ?? throw new ArgumentNullException(nameof(confirm));
        _apply = apply ?? throw new ArgumentNullException(nameof(apply));
        _refreshCommitted = refreshCommitted ?? throw new ArgumentNullException(nameof(refreshCommitted));
        _end = end ?? throw new ArgumentNullException(nameof(end));
        _publish = publish ?? throw new ArgumentNullException(nameof(publish));
    }

    internal async Task<RetentionCleanupRunResult> RunAsync(int days)
    {
        if (days is < 1 or > 36_500) throw new ArgumentOutOfRangeException(nameof(days));
        using var work = _lifetime.Enter();
        if (work is null) return new(RetentionCleanupStatusKind.Terminal);

        var token = _begin();
        if (token is null) return new(RetentionCleanupStatusKind.AdmissionRefused);

        RetentionCleanupRunResult result;
        try
        {
            result = await RunAdmittedAsync(days, token.Value);
        }
        catch (OperationCanceledException)
        {
            result = Cancelled();
        }
        catch (Exception error)
        {
            result = Failed(RetentionCleanupStatusKind.PreviewFailed, error);
        }

        try
        {
            await _end();
        }
        catch (Exception error)
        {
            Publish(new(RetentionCleanupStatusKind.EndFailed, result.Preview, result.ApplyResult, error));
            result = result with { OperationError = error };
        }

        return result;
    }

    private async Task<RetentionCleanupRunResult> RunAdmittedAsync(int days, CancellationToken token)
    {
        Publish(new(RetentionCleanupStatusKind.Draining));
        await _drain(token);
        if (Stopped(token)) return Cancelled();

        var request = HistoryRetentionRequest.Create(
            HistoryRetentionPolicy.KeepDays(days),
            _clock.GetUtcNow());
        Publish(new(RetentionCleanupStatusKind.Previewing));

        HistoryRetentionPreview preview;
        try
        {
            preview = await _preview(request, token);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) { return Failed(RetentionCleanupStatusKind.PreviewFailed, error); }

        if (Stopped(token)) return Cancelled(preview);
        if (preview.Status == HistoryRetentionPreviewStatus.PreserveForever ||
            preview is { CountsComplete: true, CandidateCount: 0 })
        {
            var noMatches = new RetentionCleanupRunResult(RetentionCleanupStatusKind.NoMatchingHistory, preview);
            Publish(new(RetentionCleanupStatusKind.NoMatchingHistory, preview));
            return noMatches;
        }
        if (preview.Status != HistoryRetentionPreviewStatus.Ready ||
            !preview.CountsComplete ||
            preview.CandidateCount is null)
        {
            var limited = new RetentionCleanupRunResult(RetentionCleanupStatusKind.LimitExceeded, preview);
            Publish(new(RetentionCleanupStatusKind.LimitExceeded, preview));
            return limited;
        }

        Publish(new(RetentionCleanupStatusKind.AwaitingConfirmation, preview));
        var confirmed = await _confirm(preview);
        if (Stopped(token)) return Cancelled(preview);
        if (!confirmed)
        {
            var declined = new RetentionCleanupRunResult(RetentionCleanupStatusKind.Declined, preview);
            Publish(new(RetentionCleanupStatusKind.Declined, preview));
            return declined;
        }

        Publish(new(RetentionCleanupStatusKind.Applying, preview));
        HistoryRetentionApplyResult applyResult;
        try
        {
            applyResult = await _apply(preview, token);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            Publish(new(RetentionCleanupStatusKind.OutcomeUnknown, preview, Error: error));
            return new(RetentionCleanupStatusKind.OutcomeUnknown, preview, OperationError: error);
        }

        // Core owns the commit decision. A returned result wins over cancellation
        // requested while that result was settling.
        if (applyResult.Status == HistoryRetentionApplyStatus.Committed)
        {
            if (applyResult is not { DeletedRows: not null, MissingRows: not null, ChangedRows: not null })
            {
                Publish(new(RetentionCleanupStatusKind.OutcomeUnknown, preview, applyResult));
                return new(RetentionCleanupStatusKind.OutcomeUnknown, preview, applyResult);
            }
            var committed = new RetentionCleanupRunResult(
                RetentionCleanupStatusKind.Committed,
                preview,
                applyResult);
            Publish(new(RetentionCleanupStatusKind.Committed, preview, applyResult));
            try
            {
                await _refreshCommitted();
            }
            catch (Exception error)
            {
                Publish(new(RetentionCleanupStatusKind.RefreshFailed, preview, applyResult, error));
                committed = committed with { RefreshError = error };
            }
            return committed;
        }

        var kind = applyResult.Status == HistoryRetentionApplyStatus.OutcomeUnknown
            ? RetentionCleanupStatusKind.OutcomeUnknown
            : RetentionCleanupStatusKind.Refused;
        Publish(new(kind, preview, applyResult));
        return new(kind, preview, applyResult);
    }

    private bool Stopped(CancellationToken token) => _lifetime.IsClosing || token.IsCancellationRequested;

    private RetentionCleanupRunResult Cancelled(HistoryRetentionPreview? preview = null)
    {
        Publish(new(RetentionCleanupStatusKind.Cancelled, preview));
        return new(RetentionCleanupStatusKind.Cancelled, preview);
    }

    private RetentionCleanupRunResult Failed(
        RetentionCleanupStatusKind kind,
        Exception error,
        HistoryRetentionPreview? preview = null)
    {
        Publish(new(kind, preview, Error: error));
        return new(kind, preview, OperationError: error);
    }

    private void Publish(RetentionCleanupStatus status)
    {
        if (!_lifetime.IsClosing) _publish(status);
    }
}
