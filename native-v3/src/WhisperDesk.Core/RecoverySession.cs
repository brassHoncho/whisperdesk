namespace WhisperDesk.Core;

public sealed class RecoverySession : IAsyncDisposable
{
    private readonly NativeStore _store;
    private readonly AppPaths? _paths;
    private readonly RecoveryRegistrationDraft? _draft;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private RecoveryStoreLease? _lease;
    private RecoveryReadLease? _read;
    private PendingRecording? _registrationCandidate;
    private RecoveryResult? _terminalResult;
    private RecoveryCleanupEvidence? _cleanupEvidence;
    private bool _disposed;

    private RecoverySession(NativeStore store, AppPaths? paths, RecoveryRegistrationDraft? draft, RecoveryStoreLease? lease, PendingRecording? descriptor)
    {
        _store = store;
        _paths = paths;
        _draft = draft;
        _lease = lease;
        Descriptor = descriptor;
        RegistrationKnowledge = descriptor is null ? RecoveryRegistrationKnowledge.NotAttempted : RecoveryRegistrationKnowledge.Present;
    }

    public PendingRecording? Descriptor { get; private set; }
    public RecoveryRegistrationKnowledge RegistrationKnowledge { get; private set; }

    internal static RecoverySession CreateLive(NativeStore store, AppPaths paths, RecoveryRegistrationDraft draft) => new(store, paths, draft, null, null);
    internal static RecoverySession CreateSelected(NativeStore store, RecoveryStoreLease lease, PendingRecording descriptor) => new(store, null, null, lease, descriptor);

    public async Task<RecoveryResult> RegisterCompleteAsync(CancellationToken cancellationToken = default)
    {
        try { await _serial.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return Result(RecoveryResultCode.Cancelled, "Recovery registration was cancelled."); }
        try
        {
            DemandNotDisposed();
            if (_terminalResult is not null) return _terminalResult;
            return await RegisterCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return Result(RecoveryResultCode.Cancelled, "Recovery registration was cancelled."); }
        finally { _serial.Release(); }
    }

    public async Task<RecoveryReadResult> OpenReadAsync(CancellationToken cancellationToken = default)
    {
        try { await _serial.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(RecoveryResultCode.Cancelled, "Opening recovery audio was cancelled.", null); }
        try
        {
            DemandNotDisposed();
            if (Descriptor is null || _lease is null)
                return new(RecoveryResultCode.UnavailableMetadata, "Recovery metadata is unavailable.", null);
            if (_read is { IsHeld: true }) return new(RecoveryResultCode.Success, "Recovery audio is protected.", _read.Capture);
            if (_store.RecoveryHooks.BeforeOpenReadAsync is { } beforeOpenRead)
                await beforeOpenRead(cancellationToken).ConfigureAwait(false);
            _read = await RecoveryArtifact.OpenReadAsync(_lease, Descriptor, cancellationToken).ConfigureAwait(false);
            return new(RecoveryResultCode.Success, "Recovery audio is protected.", _read.Capture);
        }
        catch (OperationCanceledException) { return new(RecoveryResultCode.Cancelled, "Opening recovery audio was cancelled.", null); }
        catch (RecoveryLeaseException error) { return new(error.Code, error.Message, null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        { return new(RecoveryResultCode.UnavailableArtifact, "Recovery audio is unavailable.", null); }
        finally { _serial.Release(); }
    }

    public async Task<RecoveryResult> CommitTranscriptAsync(string interpretedFinal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(interpretedFinal);
        try { await _serial.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return Result(RecoveryResultCode.Cancelled, "Recovery transcript commit was cancelled."); }
        try
        {
            DemandNotDisposed();
            if (Descriptor is null || _lease is null) return Result(RecoveryResultCode.UnavailableMetadata, "Recovery metadata is unavailable.");
            if (_read is not { IsHeld: true }) return Result(RecoveryResultCode.UnavailableArtifact, "Recovery audio must remain protected through transcript commit.");
            var transcript = new TranscriptRecord(Descriptor.RecordingId.ToString("D"), interpretedFinal, Descriptor.CreatedUtc, Descriptor.Provider.ProviderId);
            var mutation = await _store.CommitRecoveryTranscriptAsync(_lease, Descriptor, transcript, cancellationToken).ConfigureAwait(false);
            if (mutation.Code == RecoveryResultCode.Success)
            {
                if (mutation.Descriptor is not null) Descriptor = mutation.Descriptor;
                RegistrationKnowledge = RecoveryRegistrationKnowledge.Present;
            }
            ReleaseRead();
            return new(mutation.Code,
                mutation.Code == RecoveryResultCode.Success ? "The recovery transcript was committed; audio cleanup is pending." : "The recovery transcript conflicts with existing data.",
                Descriptor?.State, Descriptor?.Revision, mutation.HistoryCommitted, false);
        }
        catch (OperationCanceledException) { return Result(RecoveryResultCode.Cancelled, "Recovery transcript commit was cancelled."); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or RecoveryLeaseException)
        {
            RegistrationKnowledge = RecoveryRegistrationKnowledge.OutcomeUnknown;
            ReleaseRead();
            return Result(RecoveryResultCode.PersistenceUncertain, "The recovery transcript outcome could not be established.");
        }
        finally { _serial.Release(); }
    }

    public async Task<RecoveryResult> DiscardAsync(CancellationToken cancellationToken = default)
    {
        try { await _serial.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return Result(RecoveryResultCode.Cancelled, "Recovery discard was cancelled."); }
        try
        {
            DemandNotDisposed();
            if (_terminalResult is not null) return _terminalResult;
            var registration = await RegisterCoreAsync(cancellationToken).ConfigureAwait(false);
            if (registration.Code != RecoveryResultCode.Success || Descriptor is null || _lease is null) return registration;
            var mutation = await _store.RequestRecoveryDiscardAsync(_lease, Descriptor, cancellationToken).ConfigureAwait(false);
            if (mutation.Code != RecoveryResultCode.Success) return Result(mutation.Code, "The recovery item changed before discard.");
            if (mutation.Descriptor is not null) Descriptor = mutation.Descriptor;
            ReleaseRead();
            try { return await CleanupCoreAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or RecoveryLeaseException)
            { return Result(RecoveryResultCode.CleanupPending, "Recovery audio was preserved; cleanup remains pending."); }
        }
        catch (OperationCanceledException) { return Result(RecoveryResultCode.Cancelled, "Recovery discard was cancelled."); }
        catch (RecoveryLeaseException error) { return Result(error.Code, error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ArgumentException)
        {
            RegistrationKnowledge = RecoveryRegistrationKnowledge.OutcomeUnknown;
            return Result(RecoveryResultCode.PersistenceUncertain, "The recovery discard outcome could not be established.");
        }
        finally { _serial.Release(); }
    }

    public async Task<RecoveryResult> CompleteCleanupAsync(CancellationToken cancellationToken = default)
    {
        try { await _serial.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { return Result(RecoveryResultCode.Cancelled, "Recovery cleanup was cancelled."); }
        try
        {
            DemandNotDisposed();
            if (_terminalResult is not null) return _terminalResult;
            return await CleanupCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return Result(RecoveryResultCode.Cancelled, "Recovery cleanup was cancelled."); }
        catch (RecoveryLeaseException error) { return Result(error.Code, error.Message); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ArgumentException)
        { return Result(RecoveryResultCode.PersistenceUncertain, "Recovery cleanup metadata could not be completed."); }
        finally { _serial.Release(); }
    }

    private async Task<RecoveryResult> RegisterCoreAsync(CancellationToken ct)
    {
        if (_terminalResult is not null) return _terminalResult;
        if (Descriptor is not null && _lease is not null && RegistrationKnowledge == RecoveryRegistrationKnowledge.Present)
            return Result(RecoveryResultCode.Success, "Recovery metadata is durable.");
        try
        {
            if (RegistrationKnowledge == RecoveryRegistrationKnowledge.OutcomeUnknown)
            {
                if (_lease is null || (Descriptor is null && _registrationCandidate is null))
                    return Result(RecoveryResultCode.UnavailableMetadata, "Recovery registration is unavailable.");
                var trusted = Descriptor ?? _registrationCandidate!;
                var reconciled = await _store.ReconcilePendingAsync(_lease, trusted, ct).ConfigureAwait(false);
                if (reconciled.Status == RecoveryReconcileStatus.Identical && reconciled.Descriptor is not null)
                {
                    Descriptor = reconciled.Descriptor;
                    RegistrationKnowledge = RecoveryRegistrationKnowledge.Present;
                    return Result(RecoveryResultCode.Success, "Recovery metadata was reconciled as durable.");
                }
                if (reconciled.Status == RecoveryReconcileStatus.Conflict)
                    return Result(RecoveryResultCode.Conflict, "Recovery metadata conflicts with the trusted item.");
                RegistrationKnowledge = RecoveryRegistrationKnowledge.AbsentVerified;
                if (_draft is null)
                    return Result(RecoveryResultCode.Conflict, "The selected recovery item is no longer present.");
            }
            if (_draft is null || _paths is null) return Result(RecoveryResultCode.UnavailableMetadata, "Recovery registration is unavailable.");
            _lease ??= RecoveryStoreLease.Acquire(_store, _paths, exclusive: true);
            _registrationCandidate ??= await RecoveryArtifact.RegisterAsync(_lease, _draft, ct).ConfigureAwait(false);
            var mutation = await _store.InsertPendingAsync(_lease, _registrationCandidate, ct).ConfigureAwait(false);
            if (mutation.Code == RecoveryResultCode.Success && mutation.Descriptor is not null)
            {
                Descriptor = mutation.Descriptor;
                RegistrationKnowledge = RecoveryRegistrationKnowledge.Present;
                return Result(RecoveryResultCode.Success, "Recovery metadata is durable.");
            }
            RegistrationKnowledge = RecoveryRegistrationKnowledge.OutcomeUnknown;
            return Result(mutation.Code, "Recovery metadata conflicts with an existing item.");
        }
        catch (OperationCanceledException) { throw; }
        catch (RecoveryLeaseException error)
        {
            if (Descriptor is null && RegistrationKnowledge != RecoveryRegistrationKnowledge.OutcomeUnknown)
                RegistrationKnowledge = RecoveryRegistrationKnowledge.NotAttempted;
            return Result(error.Code, error.Message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ArgumentException)
        {
            RegistrationKnowledge = RecoveryRegistrationKnowledge.OutcomeUnknown;
            return Result(RecoveryResultCode.PersistenceUncertain, "Recovery metadata could not be established; audio was preserved.");
        }
    }

    private async Task<RecoveryResult> CleanupCoreAsync(CancellationToken ct)
    {
        if (Descriptor is null || _lease is null) return Result(RecoveryResultCode.UnavailableMetadata, "Recovery metadata is unavailable.");
        if (Descriptor.State is not (RecoveryState.DiscardRequested or RecoveryState.SavedCleanupPending))
            return Result(RecoveryResultCode.Conflict, "The recovery item is not authorized for cleanup.");
        if (_cleanupEvidence is not null)
        {
            var reconciled = await _store.ReconcilePendingAsync(_lease, Descriptor, ct).ConfigureAwait(false);
            if (reconciled.Status == RecoveryReconcileStatus.Absent) return SetTerminal();
            if (reconciled.Status == RecoveryReconcileStatus.Conflict)
                return Result(RecoveryResultCode.Conflict, "Recovery metadata changed before cleanup completed.");
            var retried = await _store.RemoveCleanedRecoveryAsync(_lease, Descriptor, _cleanupEvidence, ct).ConfigureAwait(false);
            return retried.Code == RecoveryResultCode.Success ? SetTerminal() : Result(retried.Code, "Recovery metadata changed before cleanup completed.");
        }
        var admission = await _store.AdmitRecoveryCleanupAsync(_lease, Descriptor, ct).ConfigureAwait(false);
        if (admission.Code != RecoveryResultCode.Success)
            return Result(admission.Code, "Recovery metadata changed before cleanup admission.");
        if (_store.RecoveryHooks.BeforeCleanupArtifactAsync is { } beforeCleanupArtifact)
            await beforeCleanupArtifact(ct).ConfigureAwait(false);
        ReleaseRead();
        var evidence = await RecoveryArtifact.CleanupAsync(_lease, Descriptor, ct).ConfigureAwait(false);
        if (evidence.Outcome == RecoveryCleanupOutcome.Preserved)
            return Result(RecoveryResultCode.CleanupPending, "Recovery audio was preserved; cleanup remains pending.");
        _cleanupEvidence = evidence;
        var mutation = await _store.RemoveCleanedRecoveryAsync(_lease, Descriptor, evidence, ct).ConfigureAwait(false);
        if (mutation.Code != RecoveryResultCode.Success)
        {
            return Result(mutation.Code, "Recovery metadata changed before cleanup completed.");
        }
        return SetTerminal();
    }

    private RecoveryResult SetTerminal()
    {
        Descriptor = null;
        RegistrationKnowledge = RecoveryRegistrationKnowledge.AbsentVerified;
        return _terminalResult ??= new(RecoveryResultCode.Success, "Recovery cleanup completed.", null, null, false, true);
    }

    private RecoveryResult Result(RecoveryResultCode code, string message) => new(code, message, Descriptor?.State, Descriptor?.Revision);
    private void ReleaseRead() { _read?.Dispose(); _read = null; }
    private void DemandNotDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public async ValueTask DisposeAsync()
    {
        await _serial.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseRead();
            _lease?.Dispose();
            _lease = null;
        }
        finally { _serial.Release(); }
    }
}
