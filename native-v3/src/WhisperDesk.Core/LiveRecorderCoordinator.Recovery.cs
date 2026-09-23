namespace WhisperDesk.Core;

internal sealed record LiveRecorderCoordinatorRecoveryHooks(
    Func<CancellationToken, Task>? BeforeSelectedOpenAsync = null);

public sealed partial class LiveRecorderCoordinator
{
    private sealed class SelectedRecoveryAction(
        RecoverySelection selection,
        RecorderRecoveryAction action,
        CancellationToken cancellationToken)
    {
        internal readonly RecoverySelection Selection = selection;
        internal readonly RecorderRecoveryAction Action = action;
        internal readonly CancellationTokenSource Cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        internal Task Completion = Task.CompletedTask;
        internal bool Adopted;
    }

    private sealed class RecoveryCoordinatorException(RecoveryResultCode code, string safeMessage) : Exception(safeMessage)
    {
        internal RecoveryResultCode Code { get; } = code;
        internal string SafeMessage { get; } = safeMessage;
    }

    public Task<RecoveryListingResult> ListRecoveryAsync(string? cursor = null, CancellationToken cancellationToken = default) =>
        ListRecoveryCoreAsync(cursor, cancellationToken);

    public Task RecoverAsync(
        RecoverySelection selection,
        Func<RecoveryProviderIdentity, CancellationToken, Task<ResolvedRecoveryProvider>> resolveCurrent,
        CancellationToken cancellationToken = default)
        => RecoverAsync(selection, resolveCurrent, RecoveryRetryChoice.Original, cancellationToken);

    public Task RecoverAsync(
        RecoverySelection selection,
        Func<RecoveryProviderIdentity, CancellationToken, Task<ResolvedRecoveryProvider>> resolveCurrent,
        RecoveryRetryChoice choice,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resolveCurrent);
        if (!Enum.IsDefined(choice)) throw new ArgumentOutOfRangeException(nameof(choice));
        return BeginSelectedAction(selection, RecorderRecoveryAction.Retry,
            action => RunSelectedRetryAsync(action, resolveCurrent, choice), cancellationToken);
    }

    public Task DiscardRecoveryAsync(RecoverySelection selection, CancellationToken cancellationToken = default) =>
        BeginSelectedAction(selection, RecorderRecoveryAction.Discard, RunSelectedDiscardAsync, cancellationToken);

    public Task CleanupRecoveryAsync(RecoverySelection selection, CancellationToken cancellationToken = default) =>
        BeginSelectedAction(selection, RecorderRecoveryAction.Cleanup, RunSelectedCleanupAsync, cancellationToken);

    private Task BeginSelectedAction(
        RecoverySelection selection,
        RecorderRecoveryAction kind,
        Func<SelectedRecoveryAction, Task> run,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_terminal, this);
            if (_selectedRecovery is not null || _snapshot.Busy || _operation?.Capture is not null ||
                _operation is { Completion.IsCompleted: false })
                throw new InvalidOperationException("Finish or discard retained audio first.");
            var action = new SelectedRecoveryAction(selection, kind, cancellationToken);
            _selectedRecovery = action;
            _snapshot = _snapshot with
            {
                RecordingId = selection.RecordingId == Guid.Empty ? null : selection.RecordingId,
                AttemptId = null,
                State = SessionState.Idle,
                Partial = "",
                FinalText = null,
                Message = null,
                Capture = null,
                CanRetry = false,
                HistorySaved = false,
                CompletionReason = RecorderCompletionReason.None,
                Recovery = new(kind, true, State: selection.State, Revision: selection.Revision),
                Revision = _snapshot.Revision + 1
            };
            action.Completion = run(action);
            return action.Completion;
        }
    }

    private async Task<RecoveryListingResult> ListRecoveryCoreAsync(string? cursor, CancellationToken cancellationToken)
    {
        if (_recoveryService is null)
            return new(RecoveryResultCode.UnavailableMetadata, "Recovery storage is not available.", null);
        try
        {
            var page = await _recoveryService.ListAsync(cursor, cancellationToken).ConfigureAwait(false);
            return new(RecoveryResultCode.Success, "Recovery items loaded.", page);
        }
        catch (OperationCanceledException)
        {
            return new(RecoveryResultCode.Cancelled, "Recovery listing was cancelled.", null);
        }
        catch (RecoveryLeaseException error)
        {
            return error.Code == RecoveryResultCode.Busy
                ? new(error.Code, "Recovery storage is busy.", null)
                : new(error.Code, "Recovery metadata is unavailable.", null);
        }
        catch (Exception error) when (IsExpectedRecoveryFailure(error))
        {
            return new(RecoveryResultCode.UnavailableMetadata, "Recovery metadata is unavailable.", null);
        }
    }

    private async Task RunSelectedRetryAsync(
        SelectedRecoveryAction action,
        Func<RecoveryProviderIdentity, CancellationToken, Task<ResolvedRecoveryProvider>> resolveCurrent,
        RecoveryRetryChoice choice)
    {
        await Task.Yield();
        RecoverySession? session = null;
        try
        {
            if (_recoveryService is null)
            {
                PublishSelectedOutcome(action, RecoveryResultCode.UnavailableMetadata, "Recovery storage is not available.");
                return;
            }
            var opened = await OpenSelectedForActionAsync(action).ConfigureAwait(false);
            session = opened.Session;
            if (opened.Code != RecoveryResultCode.Success || session?.Descriptor is null)
            {
                PublishSelectedOutcome(action, opened.Code, opened.Message);
                return;
            }
            if (session.Descriptor.State != RecoveryState.Pending)
            {
                PublishSelectedOutcome(action, RecoveryResultCode.Conflict, "The selected recovery item is cleanup-only.", session);
                return;
            }
            if (choice == RecoveryRetryChoice.Cpu && !RecoveryRetryPolicy.IsCpuEligible(session.Descriptor.Provider))
            {
                PublishSelectedOutcome(action, RecoveryResultCode.ConfigurationMismatch,
                    "CPU retry is available only for unfinished native-streaming recordings that requested a GPU.", session);
                return;
            }
            var read = await session.OpenReadAsync(action.Cancellation.Token).ConfigureAwait(false);
            if (read.Code != RecoveryResultCode.Success || read.Capture is null)
            {
                PublishSelectedOutcome(action, read.Code, read.Message, session);
                return;
            }

            ResolvedRecoveryProvider? resolved;
            try { resolved = await resolveCurrent(session.Descriptor.Provider, action.Cancellation.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (action.Cancellation.IsCancellationRequested)
            {
                PublishSelectedOutcome(action, RecoveryResultCode.Cancelled, "Recovery provider resolution was cancelled.", session);
                return;
            }
            catch (Exception error) when (IsExpectedRecoveryFailure(error))
            {
                PublishSelectedOutcome(action, RecoveryResultCode.ConfigurationMismatch,
                    "Select the matching local provider configuration and retry.", session);
                return;
            }
            if (action.Cancellation.IsCancellationRequested)
            {
                PublishSelectedOutcome(action, RecoveryResultCode.Cancelled, "Recovery provider resolution was cancelled.", session);
                return;
            }
            if (!RecoveryRetryPolicy.MatchesResolved(session.Descriptor.Provider, resolved, choice))
            {
                PublishSelectedOutcome(action, RecoveryResultCode.ConfigurationMismatch,
                    "Select the matching local provider configuration and retry.", session);
                return;
            }

            var descriptor = session.Descriptor;
            var request = new RecorderRequest(
                resolved!.Configuration,
                "",
                descriptor.Profile,
                descriptor.Vocabulary,
                resolved.Provider,
                streaming: null,
                RecorderVadOptions.Disabled,
                RecordingOrigin.Manual);
            Operation operation;
            lock (_gate)
            {
                if (_selectedRecovery != action || _terminal || action.Cancellation.IsCancellationRequested)
                {
                    PublishSelectedOutcomeLocked(action, RecoveryResultCode.Cancelled,
                        "Recovery was cancelled before transcription began.", session);
                    return;
                }
                operation = new Operation(request, descriptor.RecordingId, descriptor.CreatedUtc, action.Cancellation)
                {
                    Capture = read.Capture,
                    Recovery = session,
                    RecoveryOwnerAttached = true,
                    RetainNoSpeechAudio = true
                };
                _operation?.Cancellation.Dispose();
                _operation = operation;
                action.Adopted = true;
                operation.Completion = action.Completion;
                _snapshot = new(operation.RecordingId, operation.AttemptId, SessionState.Transcribing, _snapshot.Revision + 1,
                    Capture: operation.Capture,
                    Recovery: RecoveryStatus(operation, RecorderRecoveryAction.Retry, true,
                        state: descriptor.State, revision: descriptor.Revision, audioRetained: true, restartAvailable: true));
            }
            await RunRetryAsync(operation).ConfigureAwait(false);
            session = null;
        }
        catch (Exception error) when (IsExpectedRecoveryFailure(error))
        {
            PublishSelectedOutcome(action,
                action.Cancellation.IsCancellationRequested ? RecoveryResultCode.Cancelled : RecoveryResultCode.UnavailableMetadata,
                action.Cancellation.IsCancellationRequested ? "Recovery was cancelled." : "Recovery metadata is unavailable.",
                session);
        }
        finally
        {
            if (!action.Adopted && session is not null) await session.DisposeAsync().ConfigureAwait(false);
            FinishSelectedAction(action);
        }
    }

    private Task RunSelectedDiscardAsync(SelectedRecoveryAction action) =>
        RunSelectedMutationAsync(action, cleanupOnly: false);

    private Task RunSelectedCleanupAsync(SelectedRecoveryAction action) =>
        RunSelectedMutationAsync(action, cleanupOnly: true);

    private async Task RunSelectedMutationAsync(SelectedRecoveryAction action, bool cleanupOnly)
    {
        await Task.Yield();
        RecoverySession? session = null;
        try
        {
            if (_recoveryService is null)
            {
                PublishSelectedOutcome(action, RecoveryResultCode.UnavailableMetadata, "Recovery storage is not available.");
                return;
            }
            var opened = await OpenSelectedForActionAsync(action).ConfigureAwait(false);
            session = opened.Session;
            if (opened.Code != RecoveryResultCode.Success || session?.Descriptor is null)
            {
                PublishSelectedOutcome(action, opened.Code, opened.Message);
                return;
            }
            if (cleanupOnly && session.Descriptor.State == RecoveryState.Pending)
            {
                PublishSelectedOutcome(action, RecoveryResultCode.Conflict,
                    "Pending recovery audio must be retried or discarded explicitly.", session);
                return;
            }
            var result = cleanupOnly
                ? await session.CompleteCleanupAsync(action.Cancellation.Token).ConfigureAwait(false)
                : await session.DiscardAsync(action.Cancellation.Token).ConfigureAwait(false);
            PublishSelectedOutcome(action, result.Code, result.Message, session, result);
        }
        catch (Exception error) when (IsExpectedRecoveryFailure(error))
        {
            PublishSelectedOutcome(action,
                action.Cancellation.IsCancellationRequested ? RecoveryResultCode.Cancelled : RecoveryResultCode.UnavailableMetadata,
                action.Cancellation.IsCancellationRequested ? "Recovery was cancelled." : "Recovery metadata is unavailable.",
                session);
        }
        finally
        {
            if (session is not null) await session.DisposeAsync().ConfigureAwait(false);
            FinishSelectedAction(action);
        }
    }

    private async Task<bool> RegisterRecoveryAsync(Operation operation, CancellationToken cancellationToken)
    {
        if (_recoveryService is null) return false;
        lock (_gate) if (operation.RecoveryOwnerAttached) return
            operation.Recovery?.RegistrationKnowledge == RecoveryRegistrationKnowledge.Present &&
            operation.Recovery.Descriptor?.State == RecoveryState.Pending;
        try
        {
            var recoveryRequest = CanonicalRecoveryRequest(operation.Request);
            var owner = _recoveryService.CreateLiveOwner(
                operation.RecordingId, operation.CreatedUtc, recoveryRequest, operation.Capture!);
            var attached = false;
            lock (_gate)
            {
                if (Owns(operation) && !operation.Saved && !operation.ExplicitDiscard && !operation.CloseRequested)
                {
                    operation.Recovery = owner;
                    operation.RecoveryOwnerAttached = true;
                    Update(operation, s => s with
                    { Recovery = RecoveryStatus(operation, RecorderRecoveryAction.Registering, true, audioRetained: true) });
                    attached = true;
                }
            }
            if (!attached) { await owner.DisposeAsync().ConfigureAwait(false); return false; }
            var result = await owner.RegisterCompleteAsync(cancellationToken).ConfigureAwait(false);
            PublishRecoveryResult(operation, RecorderRecoveryAction.Registering, result, audioRetained: true);
            lock (_gate) return Owns(operation) && !operation.Saved && !operation.ExplicitDiscard &&
                !operation.CloseRequested && ReferenceEquals(operation.Recovery, owner) &&
                result.Code == RecoveryResultCode.Success &&
                owner.RegistrationKnowledge == RecoveryRegistrationKnowledge.Present &&
                owner.Descriptor?.State == RecoveryState.Pending;
        }
        catch (Exception error) when (IsExpectedRecoveryFailure(error))
        {
            lock (_gate) if (_operation == operation) Update(operation, s => s with
            {
                Recovery = RecoveryStatus(operation, RecorderRecoveryAction.Registering, false,
                    cancellationToken.IsCancellationRequested ? RecoveryResultCode.Cancelled : RecoveryResultCode.PersistenceUncertain,
                    audioRetained: true),
                Message = "No-speech audio was retained, but restart recovery could not be established."
            });
            return false;
        }
    }

    private async Task<RecoveryOpenResult> OpenSelectedForActionAsync(SelectedRecoveryAction action)
    {
        if (_recoveryHooks?.BeforeSelectedOpenAsync is { } beforeSelectedOpen)
            await beforeSelectedOpen(action.Cancellation.Token).ConfigureAwait(false);
        return await _recoveryService!.OpenSelectedAsync(action.Selection, action.Cancellation.Token).ConfigureAwait(false);
    }

    private async Task<bool> PrepareRecoveryRetryAsync(Operation operation, CancellationToken cancellationToken)
    {
        if (operation.Recovery is null)
            throw new RecoveryCoordinatorException(RecoveryResultCode.UnavailableMetadata, "Recovery metadata is unavailable.");
        var registration = await operation.Recovery.RegisterCompleteAsync(cancellationToken).ConfigureAwait(false);
        PublishRecoveryResult(operation, RecorderRecoveryAction.Retry, registration, audioRetained: true);
        if (registration.Code != RecoveryResultCode.Success || operation.Recovery.Descriptor is null)
        {
            lock (_gate) if (_operation == operation) Update(operation, s => s with
            {
                State = SessionState.Error,
                CanRetry = true,
                Message = registration.Message
            });
            return false;
        }
        if (operation.Recovery.Descriptor.State is RecoveryState.SavedCleanupPending or RecoveryState.DiscardRequested)
        {
            operation.Saved |= operation.Recovery.Descriptor.State == RecoveryState.SavedCleanupPending;
            var cleaned = await CompleteSavedRecoveryAsync(operation, cancellationToken).ConfigureAwait(false);
            lock (_gate) if (_operation == operation) Update(operation, s => s with
            {
                State = cleaned ? SessionState.Completed : SessionState.Error,
                HistorySaved = operation.Saved,
                CanRetry = false,
                Capture = operation.Capture,
                Message = cleaned ? "Recovery cleanup completed." : "Recovery cleanup remains pending."
            });
            return false;
        }
        var read = await operation.Recovery.OpenReadAsync(cancellationToken).ConfigureAwait(false);
        PublishRecoveryRead(operation, read);
        if (read.Code != RecoveryResultCode.Success || read.Capture is null)
        {
            lock (_gate) if (_operation == operation) Update(operation, s => s with
            {
                State = SessionState.Error,
                CanRetry = true,
                Message = read.Message
            });
            return false;
        }
        operation.Capture = read.Capture;
        return true;
    }

    private async Task<bool> CompleteSavedRecoveryAsync(Operation operation, CancellationToken cancellationToken)
    {
        if (operation.Recovery is null) return false;
        var result = await operation.Recovery.CompleteCleanupAsync(cancellationToken).ConfigureAwait(false);
        PublishRecoveryResult(operation, RecorderRecoveryAction.Cleanup, result, audioRetained: !result.CleanupCompleted);
        if (!result.CleanupCompleted) return false;
        await operation.Recovery.DisposeAsync().ConfigureAwait(false);
        operation.Recovery = null;
        operation.Capture = null;
        operation.RecoveryCleanupCompleted = true;
        return true;
    }

    private static async Task<RecoveryResult> ReconcileRecoveryCommitAsync(
        Operation operation,
        RecoveryResult uncertain)
    {
        if (operation.Recovery is null) return uncertain;
        var reconciled = await operation.Recovery.RegisterCompleteAsync(CancellationToken.None).ConfigureAwait(false);
        var descriptor = operation.Recovery.Descriptor;
        if (reconciled.Code == RecoveryResultCode.Success && descriptor?.State == RecoveryState.SavedCleanupPending)
        {
            return new(
                RecoveryResultCode.Success,
                "The recovery transcript was reconciled as committed; audio cleanup is pending.",
                descriptor.State,
                descriptor.Revision,
                HistoryCommitted: true);
        }
        if (reconciled.Code == RecoveryResultCode.Success && descriptor is not null)
            return uncertain with { State = descriptor.State, Revision = descriptor.Revision };
        return reconciled;
    }

    private async Task<bool> DiscardRecoveryOwnerAsync(Operation operation)
    {
        if (operation.RecoveryCleanupCompleted) return true;
        if (operation.Recovery is null)
        {
            lock (_gate) if (_operation == operation) Update(operation, s => s with
            {
                Recovery = RecoveryStatus(operation, RecorderRecoveryAction.Discard, false,
                    RecoveryResultCode.UnavailableMetadata, audioRetained: true),
                Message = "Recovery metadata is unavailable; audio was preserved."
            });
            return false;
        }
        var registration = await operation.Recovery.RegisterCompleteAsync(CancellationToken.None).ConfigureAwait(false);
        PublishRecoveryResult(operation, RecorderRecoveryAction.Discard, registration, audioRetained: true);
        if (registration.Code != RecoveryResultCode.Success) return false;
        if (operation.Recovery.Descriptor?.State == RecoveryState.SavedCleanupPending)
        {
            operation.Saved = true;
            lock (_gate) if (_operation == operation && !_snapshot.HistorySaved)
                _snapshot = _snapshot with { HistorySaved = true, Revision = _snapshot.Revision + 1 };
        }
        var result = await operation.Recovery.DiscardAsync(CancellationToken.None).ConfigureAwait(false);
        PublishRecoveryResult(operation, RecorderRecoveryAction.Discard, result, audioRetained: !result.CleanupCompleted);
        if (!result.CleanupCompleted) return false;
        await operation.Recovery.DisposeAsync().ConfigureAwait(false);
        operation.Recovery = null;
        operation.Capture = null;
        operation.RecoveryCleanupCompleted = true;
        return true;
    }

    private async Task<RecoveryResult> SettleRecoveryOnShutdownAsync(Operation operation)
    {
        if (operation.RecoveryCleanupCompleted)
            return new(RecoveryResultCode.Success, "Recovery cleanup completed.", CleanupCompleted: true);
        if (operation.Recovery is null)
            return new(RecoveryResultCode.UnavailableMetadata, "Recovery metadata is unavailable; audio was preserved.");
        RecoveryResult result;
        var descriptor = operation.Recovery.Descriptor;
        if (descriptor?.State is RecoveryState.SavedCleanupPending or RecoveryState.DiscardRequested)
        {
            result = await operation.Recovery.CompleteCleanupAsync(CancellationToken.None).ConfigureAwait(false);
            if (result.CleanupCompleted) operation.Capture = null;
        }
        else
        {
            result = new(RecoveryResultCode.CleanupPending,
                operation.Recovery.RegistrationKnowledge == RecoveryRegistrationKnowledge.Present
                    ? "No-speech audio is durably recoverable after close."
                    : "Audio was retained, but restart recovery could not be established.",
                descriptor?.State, descriptor?.Revision);
        }
        PublishRecoveryResult(operation, RecorderRecoveryAction.Cleanup, result, audioRetained: operation.Capture is not null);
        await operation.Recovery.DisposeAsync().ConfigureAwait(false);
        operation.Recovery = null;
        return result;
    }

    private void PublishRecoveryRead(Operation operation, RecoveryReadResult read)
    {
        lock (_gate) if (_operation == operation) Update(operation, s => s with
        {
            Recovery = RecoveryStatus(operation, RecorderRecoveryAction.Retry, _selectedRecovery is not null, read.Code,
                audioRetained: true, restartAvailable: operation.Recovery?.Descriptor is not null)
        });
    }

    private void PublishRecoveryResult(
        Operation operation,
        RecorderRecoveryAction action,
        RecoveryResult result,
        bool audioRetained)
    {
        lock (_gate) if (_operation == operation) Update(operation, s => s with
        {
            Recovery = RecoveryStatus(operation, action, _selectedRecovery is not null, result.Code,
                result.State, result.Revision, audioRetained,
                restartAvailable: result.Code == RecoveryResultCode.Success && result.State == RecoveryState.Pending,
                cleanupCompleted: result.CleanupCompleted)
        });
    }

    private RecorderRecoveryStatus RecoveryStatus(
        Operation operation,
        RecorderRecoveryAction action,
        bool reserved,
        RecoveryResultCode? code = null,
        RecoveryState? state = null,
        Guid? revision = null,
        bool audioRetained = false,
        bool restartAvailable = false,
        bool cleanupCompleted = false) => new(
            action,
            reserved,
            code,
            state ?? operation.Recovery?.Descriptor?.State,
            revision ?? operation.Recovery?.Descriptor?.Revision,
            operation.Recovery?.RegistrationKnowledge ?? RecoveryRegistrationKnowledge.NotAttempted,
            audioRetained,
            restartAvailable,
            cleanupCompleted);

    private void PublishSelectedOutcome(
        SelectedRecoveryAction action,
        RecoveryResultCode code,
        string message,
        RecoverySession? session = null,
        RecoveryResult? result = null)
    {
        lock (_gate) PublishSelectedOutcomeLocked(action, code, message, session, result);
    }

    private void PublishSelectedOutcomeLocked(
        SelectedRecoveryAction action,
        RecoveryResultCode code,
        string message,
        RecoverySession? session = null,
        RecoveryResult? result = null)
    {
        if (_selectedRecovery != action || action.Adopted) return;
        _snapshot = _snapshot with
        {
            Message = message,
            Recovery = new(
                action.Action,
                true,
                code,
                result?.State ?? session?.Descriptor?.State ?? action.Selection.State,
                result?.Revision ?? session?.Descriptor?.Revision ?? action.Selection.Revision,
                session?.RegistrationKnowledge ?? RecoveryRegistrationKnowledge.NotAttempted,
                AudioRetained: session?.Descriptor is not null && !(result?.CleanupCompleted ?? false),
                RestartAvailable: session?.Descriptor?.State == RecoveryState.Pending,
                CleanupCompleted: result?.CleanupCompleted ?? false),
            Revision = _snapshot.Revision + 1
        };
    }

    private void FinishSelectedAction(SelectedRecoveryAction action)
    {
        lock (_gate)
        {
            if (_selectedRecovery != action) return;
            _selectedRecovery = null;
            if (_snapshot.Recovery is { } status)
                _snapshot = _snapshot with
                {
                    Recovery = status with { IsReserved = false },
                    Revision = _snapshot.Revision + 1
                };
        }
        if (!action.Adopted) action.Cancellation.Dispose();
    }

    private static RecorderRequest CanonicalRecoveryRequest(RecorderRequest request)
    {
        var canonicalHash = request.Configuration.Hash.ToLowerInvariant();
        if (string.Equals(canonicalHash, request.Configuration.Hash, StringComparison.Ordinal)) return request;
        return new RecorderRequest(
            request.Configuration with { Hash = canonicalHash },
            request.Microphone,
            request.Profile,
            request.Vocabulary,
            request.Provider,
            request.Streaming,
            request.VadOptions,
            request.Origin);
    }

    private static bool IsExpectedRecoveryFailure(Exception error) => error is
        OperationCanceledException or IOException or UnauthorizedAccessException or InvalidDataException or
        ArgumentException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or RecoveryLeaseException;

    private static string NoSpeechMessage(Operation operation)
    {
        if (!operation.RecoveryOwnerAttached) return "No speech detected. Retry transcribes this audio; Discard removes it.";
        var recovery = operation.Recovery;
        return recovery?.RegistrationKnowledge == RecoveryRegistrationKnowledge.Present &&
            recovery.Descriptor?.State == RecoveryState.Pending
            ? "No speech detected. Audio is retained for Retry or Discard, including after restart."
            : "No speech detected. Audio was retained, but restart recovery could not be established; retry or discard in this session.";
    }
}
