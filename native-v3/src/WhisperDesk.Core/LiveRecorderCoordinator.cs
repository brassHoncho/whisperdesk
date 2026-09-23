using System.Diagnostics;

namespace WhisperDesk.Core;

/// <summary>One capture and one retained recovery. Structural changes wake observers; audio callbacks never dispatch UI.</summary>
public sealed partial class LiveRecorderCoordinator : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly Func<IRecorderSource> _sourceFactory;
    private readonly Func<TranscriptRecord, CancellationToken, Task> _save;
    private readonly Func<Guid, CancellationToken, Task<CaptureSpool>> _createSpool;
    private readonly IsolatedVadClient? _vadClient;
    private readonly Func<CancellationToken, Task<IsolatedVadClient?>>? _acquireVadClient;
    private readonly RecoveryService? _recoveryService;
    private readonly LiveRecorderCoordinatorRecoveryHooks? _recoveryHooks;
    private RecorderSnapshot _currentSnapshot = new(null, null, SessionState.Idle, 0);
    private TaskCompletionSource _snapshotChanged = NewSignal();
    // All reads/writes already hold _gate. Completing an asynchronous signal here
    // never invokes consumer code under the recorder lock. Frame telemetry keeps
    // its revision and is read only by an actively recording surface.
    private RecorderSnapshot _snapshot
    {
        get => _currentSnapshot;
        set
        {
            var changed = value.Revision != _currentSnapshot.Revision;
            _currentSnapshot = value;
            if (!changed) return;
            var signal = _snapshotChanged;
            _snapshotChanged = NewSignal();
            signal.TrySetResult();
        }
    }
    private Operation? _operation;
    private SelectedRecoveryAction? _selectedRecovery;
    private bool _terminal;
    private Task? _shutdown;
    private enum ArtifactDisposition { Retain, Discard }

    private sealed class Operation(RecorderRequest request, Guid? recordingId = null, DateTimeOffset? createdUtc = null,
        CancellationTokenSource? cancellation = null)
    {
        internal readonly RecorderRequest Request = request;
        internal readonly Guid RecordingId = recordingId ?? Guid.NewGuid();
        internal readonly DateTimeOffset CreatedUtc = createdUtc ?? DateTimeOffset.UtcNow;
        internal Guid AttemptId = Guid.NewGuid();
        internal CancellationTokenSource Cancellation = cancellation ?? new();
        internal readonly TaskCompletionSource Started = NewSignal();
        internal readonly TaskCompletionSource Stop = NewSignal();
        internal readonly TaskCompletionSource Fault = NewSignal();
        internal Task Completion = Task.CompletedTask;
        internal Task? Discard;
        internal CaptureResult? Capture;
        internal bool Valid = true, Accepting, Saved, CaptureTeardownCompleted;
        internal bool UnverifiedArtifact;
        internal bool ExplicitDiscard, CloseRequested, HasFailure, RetainNoSpeechAudio;
        internal bool BackgroundHandoffCommitted;
        internal ArtifactDisposition Disposition => Saved || ExplicitDiscard || (CloseRequested && !HasFailure && !RetainNoSpeechAudio)
            ? ArtifactDisposition.Discard : ArtifactDisposition.Retain;
        internal string? Final;
        internal long StartedAt;
        internal RecordingVadSession? Vad;
        internal RecoverySession? Recovery;
        internal bool RecoveryOwnerAttached;
        internal bool RecoveryCleanupCompleted;
    }

    public LiveRecorderCoordinator(string sessionDirectory, Func<IRecorderSource> sourceFactory,
        Func<TranscriptRecord, CancellationToken, Task> save)
        : this(sessionDirectory, sourceFactory, save, (id, token) => CaptureSpool.CreateAsync(id, sessionDirectory, cancellationToken: token), null, null) { }
    public LiveRecorderCoordinator(string sessionDirectory, Func<IRecorderSource> sourceFactory,
        Func<TranscriptRecord, CancellationToken, Task> save, RecoveryService? recoveryService)
        : this(sessionDirectory, sourceFactory, save, (id, token) => CaptureSpool.CreateAsync(id, sessionDirectory, cancellationToken: token), null, recoveryService) { }
    internal LiveRecorderCoordinator(string sessionDirectory, Func<IRecorderSource> sourceFactory,
        Func<TranscriptRecord, CancellationToken, Task> save, Func<Guid, CancellationToken, Task<CaptureSpool>> createSpool)
        : this(sessionDirectory, sourceFactory, save, createSpool, null, null) { }
    internal LiveRecorderCoordinator(string sessionDirectory, Func<IRecorderSource> sourceFactory,
        Func<TranscriptRecord, CancellationToken, Task> save, Func<Guid, CancellationToken, Task<CaptureSpool>> createSpool,
        IsolatedVadClient? vadClient)
        : this(sessionDirectory, sourceFactory, save, createSpool, vadClient, null) { }
    internal LiveRecorderCoordinator(string sessionDirectory, Func<IRecorderSource> sourceFactory,
        Func<TranscriptRecord, CancellationToken, Task> save, Func<Guid, CancellationToken, Task<CaptureSpool>> createSpool,
        IsolatedVadClient? vadClient, RecoveryService? recoveryService)
        : this(sessionDirectory, sourceFactory, save, createSpool, vadClient, recoveryService, null) { }
    internal LiveRecorderCoordinator(string sessionDirectory, Func<IRecorderSource> sourceFactory,
        Func<TranscriptRecord, CancellationToken, Task> save, Func<Guid, CancellationToken, Task<CaptureSpool>> createSpool,
        IsolatedVadClient? vadClient, RecoveryService? recoveryService, LiveRecorderCoordinatorRecoveryHooks? recoveryHooks)
        : this(sessionDirectory, sourceFactory, save, createSpool, vadClient, null, recoveryService, recoveryHooks) { }
    private LiveRecorderCoordinator(string sessionDirectory, Func<IRecorderSource> sourceFactory,
        Func<TranscriptRecord, CancellationToken, Task> save, Func<Guid, CancellationToken, Task<CaptureSpool>> createSpool,
        IsolatedVadClient? vadClient, Func<CancellationToken, Task<IsolatedVadClient?>>? acquireVadClient,
        RecoveryService? recoveryService, LiveRecorderCoordinatorRecoveryHooks? recoveryHooks)
    {
        _directory = sessionDirectory;
        _sourceFactory = sourceFactory;
        _save = save;
        _createSpool = createSpool;
        _vadClient = vadClient;
        _acquireVadClient = acquireVadClient;
        _recoveryService = recoveryService;
        _recoveryHooks = recoveryHooks;
    }

    internal static LiveRecorderCoordinator CreateWithVadAcquisition(
        string sessionDirectory,
        Func<IRecorderSource> sourceFactory,
        Func<TranscriptRecord, CancellationToken, Task> save,
        Func<Guid, CancellationToken, Task<CaptureSpool>> createSpool,
        Func<CancellationToken, Task<IsolatedVadClient?>> acquireVadClient,
        RecoveryService? recoveryService = null) =>
        new(sessionDirectory, sourceFactory, save, createSpool, null, acquireVadClient, recoveryService, null);

    public RecorderSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                var snapshot = _operation is { StartedAt: > 0 } operation && _snapshot.State == SessionState.Recording
                    ? _snapshot with { Elapsed = Stopwatch.GetElapsedTime(operation.StartedAt) } : _snapshot;
                return CurrentVadSnapshotLocked(_operation, snapshot);
            }
        }
    }
    public Task Completion
    {
        get
        {
            lock (_gate)
                return _operation?.Discard ?? _selectedRecovery?.Completion ?? _operation?.Completion ?? Task.CompletedTask;
        }
    }

    /// <summary>Waits without polling until a structural revision differs. Cancel to detach the observer.</summary>
    public Task WaitForSnapshotChangeAsync(long observedRevision, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _snapshot.Revision != observedRevision
                ? Task.CompletedTask : _snapshotChanged.Task.WaitAsync(cancellationToken);
        }
    }

    public Task StartAsync(RecorderRequest request)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_terminal, this);
            if (_selectedRecovery is not null || _snapshot.Busy || _operation?.Capture is not null || _operation is { Completion.IsCompleted: false })
                throw new InvalidOperationException("Finish or discard retained audio first.");
            if (string.IsNullOrWhiteSpace(request.Microphone)) throw new TranscriptionException(TranscriptionErrorCode.MicrophoneUnavailable, "Select a microphone first.");
            // Reject cloud before creating any source or artifact, even if a caller bypasses Settings.
            if (request.Provider.Capabilities.Destination != ProviderDestination.Local || request.Streaming?.Capabilities.Destination == ProviderDestination.Cloud)
                throw new TranscriptionException(TranscriptionErrorCode.PrivacyDenied, "This recorder requires an explicitly local provider.");
            _operation?.Cancellation.Dispose();
            var operation = _operation = new(request);
            _snapshot = new(operation.RecordingId, operation.AttemptId, SessionState.Starting, _snapshot.Revision + 1,
                VadStatus: request.VadOptions.Enabled ? RecorderVadStatus.Initializing : RecorderVadStatus.Disabled);
            operation.Completion = RunCaptureAsync(operation);
            return operation.Started.Task;
        }
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            if (_selectedRecovery is { } selected) return selected.Completion;
            if (_operation is not { } operation) return Task.CompletedTask;
            operation.Stop.TrySetResult();
            return operation.Completion;
        }
    }

    public Task CancelAsync()
    {
        Operation? operation;
        lock (_gate)
        {
            if (_selectedRecovery is { } selected && !selected.Adopted)
            {
                selected.Cancellation.Cancel();
                return selected.Completion;
            }
            operation = _operation;
            if (operation is null) return Task.CompletedTask;
            if (operation.BackgroundHandoffCommitted) return operation.Completion;
            if (operation.Discard is { IsCompleted: false }) return operation.Discard;
            operation.ExplicitDiscard = true;
            operation.Valid = false; operation.Accepting = false;
            Update(operation, s => s with { State = SessionState.Cancelling, Partial = "", CanRetry = false });
            operation.Stop.TrySetResult();
            return operation.Discard = DiscardAsync(operation);
        }
    }

    private async Task DiscardAsync(Operation operation)
    {
        await Task.Yield();
        operation.Cancellation.Cancel();
        await operation.Completion.ConfigureAwait(false);
        var deleted = operation.RecoveryOwnerAttached
            ? await DiscardRecoveryOwnerAsync(operation).ConfigureAwait(false)
            : operation.Capture is null || CaptureArtifactCleanup.Delete(operation.Capture.Artifact) == ArtifactCleanupResult.Deleted;
        lock (_gate)
        {
            if (_operation != operation) return;
            if (deleted) { operation.Capture = null; _operation = null; }
            _snapshot = _snapshot with { State = deleted ? SessionState.Idle : SessionState.Error, Capture = operation.Capture,
                HistorySaved = operation.Saved,
                Revision = _snapshot.Revision + 1, Message = operation.RecoveryOwnerAttached ? _snapshot.Message
                    : operation.UnverifiedArtifact ? "No audio was recorded. An unverified temporary file may remain and was not deleted."
                    : deleted ? null : "Audio could not be safely discarded. The file was preserved; try Discard again.", CanRetry = false,
                CompletionReason = deleted ? RecorderCompletionReason.None : _snapshot.CompletionReason };
        }
    }

    private async Task RunCaptureAsync(Operation operation)
    {
        await Task.Yield(); // publish the owned completion before any source or observer can complete synchronously
        CaptureSpool? spool = null; IRecorderSource? source = null; Task<string>? provider = null;
        RecordingVadEvidence? vadEvidence = null;
        var failed = false;
        var normalRequestedStop = false;
        try
        {
            var token = operation.Cancellation.Token;
            if (operation.Request.VadOptions.Enabled)
            {
                var vadClient = _vadClient;
                if (_acquireVadClient is not null)
                {
                    vadClient = await _acquireVadClient(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    lock (_gate) if (!Owns(operation)) throw new OperationCanceledException(token);
                }
                var vad = new RecordingVadSession(vadClient, operation.RecordingId, operation.Request.Origin,
                    operation.Request.VadOptions, candidate => OnVadEndpoint(operation, candidate));
                lock (_gate)
                {
                    if (!Owns(operation)) throw new OperationCanceledException(token);
                    operation.Vad = vad;
                }
                vad.Start(token);
                var readiness = await vad.Readiness.ConfigureAwait(false);
                lock (_gate) if (Owns(operation)) Update(operation, s => s with { VadStatus = StatusFor(readiness) });
                token.ThrowIfCancellationRequested();
            }
            spool = await _createSpool(operation.RecordingId, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            source = _sourceFactory();
            var activeSpool = spool;
            lock (_gate) operation.Accepting = operation.Valid;
            try
            {
                await source.StartAsync(operation.Request.Microphone, samples => Accept(operation, activeSpool, samples),
                    () => LatchSourceFault(operation), token).ConfigureAwait(false);
            }
            catch (TranscriptionException error) when (error.Code == TranscriptionErrorCode.MicrophoneAccessDenied)
            {
                lock (_gate)
                    if (Owns(operation) && !token.IsCancellationRequested)
                        Update(operation, s => s with { MicrophoneAccessDenied = true });
                throw;
            }
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (!Owns(operation)) throw new OperationCanceledException(token);
                operation.StartedAt = Stopwatch.GetTimestamp();
                Update(operation, s => s with { State = SessionState.Recording });
            }
            operation.Started.TrySetResult();
            if (operation.Request.Streaming is not null)
                provider = ConsumeAsync(operation, spool.ReadFramesAsync(token), token);
            var stop = operation.Stop.Task;
            var winner = await Task.WhenAny(stop, operation.Fault.Task, spool.Completion, provider ?? Task.Delay(Timeout.Infinite, token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (_gate) if (!Owns(operation)) throw new OperationCanceledException(token);
            failed = operation.Fault.Task.IsCompleted || winner != stop;
            normalRequestedStop = !failed && winner == stop;
            if (failed) MarkFailure(operation);
            lock (_gate)
            {
                operation.Accepting = false;
                Update(operation, s => s with { State = SessionState.Transcribing,
                    Elapsed = operation.StartedAt == 0 ? default : Stopwatch.GetElapsedTime(operation.StartedAt) });
            }
            await source.StopAsync().ConfigureAwait(false);
            await source.DisposeAsync().ConfigureAwait(false); source = null;
            failed |= operation.Fault.Task.IsCompleted;
            lock (_gate) if (!Owns(operation)) throw new OperationCanceledException(token);
            operation.Vad?.CompleteInput();
            operation.Capture = failed ? await spool.CancelAsync().ConfigureAwait(false) : await spool.StopAsync(token).ConfigureAwait(false);
            if (operation.Vad is not null)
            {
                vadEvidence = await operation.Vad.Completion.ConfigureAwait(false);
                lock (_gate) if (Owns(operation)) Update(operation, s => s with { VadStatus = StatusFor(vadEvidence) });
            }
            if (operation.Capture.Outcome != CaptureOutcome.Complete)
            {
                failed = true;
                MarkFailure(operation, operation.Capture.Outcome == CaptureOutcome.Cancelled ? new OperationCanceledException() : null);
            }
            if (failed) operation.Cancellation.Cancel();
            var noSpeech = !failed && IsNoSpeech(operation, operation.Capture, vadEvidence, normalRequestedStop);
            if (noSpeech)
            {
                lock (_gate)
                {
                    noSpeech = Owns(operation) && !operation.HasFailure && !operation.Fault.Task.IsCompleted &&
                        !operation.ExplicitDiscard && !operation.CloseRequested && !token.IsCancellationRequested;
                    if (noSpeech) operation.RetainNoSpeechAudio = true;
                }
            }
            string? final = null;
            if (provider is not null) final = await provider.ConfigureAwait(false);
            await spool.DisposeAsync().ConfigureAwait(false); spool = null;
            if (failed) throw new IOException();
            if (noSpeech)
            {
                lock (_gate)
                {
                    if (_operation != operation || operation.HasFailure || operation.Fault.Task.IsCompleted)
                        throw new IOException();
                    if (!_terminal) Update(operation, s => s with
                    {
                        State = SessionState.Completed,
                        CompletionReason = RecorderCompletionReason.NoSpeech,
                        Partial = "",
                        FinalText = null,
                        Capture = operation.Capture,
                        CanRetry = true,
                        HistorySaved = false,
                        Message = NoSpeechMessage(operation)
                    });
                }
                return;
            }
            token.ThrowIfCancellationRequested();
            if (final is null) final = await TranscribeRetainedAsync(operation, token).ConfigureAwait(false);
            await AcceptFinalAsync(operation, final, token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failed = true;
            MarkFailure(operation, error);
            if (error is CaptureException captureError)
            {
                operation.Capture ??= captureError.FailureResult;
                if (captureError.UnverifiedArtifact is not null)
                {
                    operation.UnverifiedArtifact = true;
                    SetMessage(operation, "No audio was recorded. An unverified temporary file may remain and was not deleted.");
                }
            }
        }
        finally
        {
            lock (_gate) operation.Accepting = false;
            // Teardown is owned and observed. Windows may not promptly complete a native operation;
            // we never claim forced cancellation or abandon a still-owned source.
            var teardownSucceeded = true;
            if (source is not null)
            {
                try { await source.StopAsync().ConfigureAwait(false); } catch (Exception error) { failed = true; teardownSucceeded = false; MarkFailure(operation, error); }
                try { await source.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { failed = true; teardownSucceeded = false; MarkFailure(operation, error); }
            }
            if (operation.Fault.Task.IsCompleted) { failed = true; MarkFailure(operation); }
            if (operation.Vad is not null)
            {
                if (!operation.Vad.Completion.IsCompleted) operation.Vad.RequestAbort();
                try
                {
                    var evidence = await operation.Vad.Completion.ConfigureAwait(false);
                    lock (_gate) if (_operation == operation) Update(operation, s => s with { VadStatus = StatusFor(evidence) });
                }
                catch (Exception error) { failed = true; MarkFailure(operation, error); }
            }
            if (spool is not null)
            {
                try { operation.Capture = await spool.CancelAsync().ConfigureAwait(false); } catch (Exception error) { failed = true; MarkFailure(operation, error); }
                if (operation.Capture?.Outcome == CaptureOutcome.FailedIncomplete) MarkFailure(operation);
                operation.Cancellation.Cancel();
                if (provider is not null) { try { await provider.ConfigureAwait(false); } catch (Exception error) { failed = true; MarkFailure(operation, error); } }
                try { await spool.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { failed = true; teardownSucceeded = false; MarkFailure(operation, error); }
            }
            lock (_gate) operation.CaptureTeardownCompleted = teardownSucceeded;
            var settledForNextAttempt = false;
            string? settledMessage = null;
            if (teardownSucceeded)
            {
                var settled = await TrySettlePostCaptureAsync(operation).ConfigureAwait(false);
                settledForNextAttempt = settled.Settled;
                settledMessage = settled.Message;
            }
            lock (_gate)
            {
                if (Owns(operation) && _snapshot.MicrophoneAccessDenied && teardownSucceeded &&
                    !operation.UnverifiedArtifact && operation.StartedAt == 0 && spool?.AcceptedSamples == 0 &&
                    operation.Capture is { CommittedSamples: 0 } emptyCapture &&
                    CaptureArtifactCleanup.Delete(emptyCapture.Artifact) == ArtifactCleanupResult.Deleted)
                {
                    operation.Capture = null;
                    Update(operation, s => s with { Message = "Microphone access was denied by Windows. No audio was recorded." });
                }
                if (settledForNextAttempt && Owns(operation))
                    Update(operation, s => s with { State = SessionState.Idle, Partial = "", Capture = null,
                        Recovery = null, CanRetry = false,
                        Message = s.MicrophoneAccessDenied
                            ? "Microphone access was denied. Open microphone settings."
                            : settledMessage });
                else if (failed && Owns(operation))
                    Update(operation, s => s with { State = SessionState.Error, Partial = "", Capture = operation.Capture,
                        CanRetry = Retryable(operation), Message = s.Message ??
                            (s.MicrophoneAccessDenied ? "Microphone access was denied. " : "") + RecoveryMessage(operation) });
            }
            operation.Started.TrySetResult();
        }
    }

    private void Accept(Operation operation, CaptureSpool spool, ReadOnlySpan<float> samples)
    {
        lock (_gate)
        {
            if (!Owns(operation) || !operation.Accepting || operation.Fault.Task.IsCompleted) return;
            try
            {
                for (var offset = 0; offset < samples.Length; offset += CapturePcm16.MaxFrameSamples)
                {
                    var frame = samples.Slice(offset, Math.Min(CapturePcm16.MaxFrameSamples, samples.Length - offset));
                    var originalSampleOffset = spool.AcceptedSamples;
                    spool.Append(operation.RecordingId, frame);
                    if (operation.Vad is not null && !operation.Vad.TryAppend(originalSampleOffset, frame))
                        _snapshot = _snapshot with { VadStatus = RecorderVadStatus.Degraded };
                    double energy = 0; foreach (var sample in frame) energy += sample * (double)sample;
                    _snapshot = _snapshot with { Amplitude = Math.Min(1, Math.Sqrt(energy / frame.Length)), AcceptedSamples = spool.AcceptedSamples };
                }
            }
            catch { operation.Accepting = false; LatchSourceFault(operation); }
        }
    }

    private async Task<string> ConsumeAsync(Operation operation, IAsyncEnumerable<ReadOnlyMemory<byte>> frames, CancellationToken token)
    {
        string? final = null;
        await foreach (var revision in operation.Request.Streaming!.StreamAsync(new(operation.AttemptId, operation.Request.Configuration.StreamingModel), frames, token).ConfigureAwait(false))
        {
            if (revision.SessionId != operation.AttemptId || final is not null) throw new IOException();
            token.ThrowIfCancellationRequested();
            if (revision.IsFinal) final = revision.Text;
            else lock (_gate) { if (Owns(operation)) Update(operation, s => s with { Partial = revision.Text }); }
        }
        return final ?? throw new IOException();
    }

    private async Task<string> TranscribeRetainedAsync(Operation operation, CancellationToken token)
    {
        if (!Retryable(operation)) throw new IOException();
        RecoveryReadResult? recoveryRead = null;
        IDisposable? ordinaryRead = null;
        if (operation.RecoveryOwnerAttached)
        {
            if (operation.Recovery is null) throw new InvalidOperationException("Recovery ownership is unavailable.");
            recoveryRead = await operation.Recovery.OpenReadAsync(token).ConfigureAwait(false);
            if (recoveryRead.Code != RecoveryResultCode.Success || recoveryRead.Capture is null)
                throw new RecoveryCoordinatorException(recoveryRead.Code, recoveryRead.Message);
            operation.Capture = recoveryRead.Capture;
        }
        else ordinaryRead = CaptureArtifactCleanup.LockForRetry(operation.Capture!.Artifact);
        using (ordinaryRead)
        {
            var hints = operation.Request.Provider.Capabilities.SupportsVocabularyHints ? operation.Request.Vocabulary.Select(x => x.Spoken).ToArray() : null;
            var result = await operation.Request.Provider.TranscribeAsync(new(operation.AttemptId, operation.Capture.Artifact.Path, Vocabulary: hints), token).ConfigureAwait(false);
            if (result.SessionId != operation.AttemptId) throw new IOException();
            return result.Text;
        }
    }

    private async Task AcceptFinalAsync(Operation operation, string text, CancellationToken token)
    {
        var interpreted = operation.Request.Interpret(text);
        if (string.IsNullOrWhiteSpace(interpreted))
        {
            lock (_gate)
            {
                if (!Owns(operation)) return;
                operation.Final = null;
                operation.RetainNoSpeechAudio = true;
                Update(operation, s => s with { FinalText = null, Partial = "", Capture = operation.Capture });
            }

            lock (_gate)
            {
                if (!Owns(operation) || operation.ExplicitDiscard) return;
                token.ThrowIfCancellationRequested();
                if (!_terminal)
                    Update(operation, s => s with
                    {
                        State = SessionState.Completed,
                        CompletionReason = RecorderCompletionReason.NoSpeech,
                        FinalText = null,
                        Partial = "",
                        Capture = operation.Capture,
                        CanRetry = true,
                        HistorySaved = false,
                        Message = NoSpeechMessage(operation)
                    });
            }
            return;
        }

        lock (_gate)
        {
            if (!Owns(operation)) return;
            operation.Final ??= interpreted;
            Update(operation, s => s with { FinalText = operation.Final, Partial = "", Capture = operation.Capture });
        }
        if (!operation.Saved)
        {
            try
            {
                if (operation.RecoveryOwnerAttached)
                {
                    if (operation.Recovery is null) throw new InvalidOperationException("Recovery ownership is unavailable.");
                    var committed = await operation.Recovery.CommitTranscriptAsync(operation.Final!, token).ConfigureAwait(false);
                    if (committed.Code == RecoveryResultCode.PersistenceUncertain)
                        committed = await ReconcileRecoveryCommitAsync(operation, committed).ConfigureAwait(false);
                    PublishRecoveryResult(operation, RecorderRecoveryAction.Retry, committed, audioRetained: true);
                    if (committed.Code != RecoveryResultCode.Success ||
                        (!committed.HistoryCommitted && committed.State != RecoveryState.SavedCleanupPending))
                    {
                        lock (_gate) if (_operation == operation) Update(operation, s => s with
                        {
                            State = SessionState.Error,
                            CanRetry = committed.State == RecoveryState.Pending,
                            Message = committed.Message
                        });
                        return;
                    }
                }
                else await _save(new(operation.RecordingId.ToString("D"), operation.Final!, operation.CreatedUtc, operation.Request.Provider.Capabilities.Id), token).ConfigureAwait(false);
                // Successful commit is remembered even if cancel wins while persistence completes.
                operation.Saved = true;
                if (operation.RecoveryOwnerAttached)
                {
                    lock (_gate) if (_operation == operation)
                        _snapshot = _snapshot with { HistorySaved = true, Revision = _snapshot.Revision + 1 };
                }
            }
            catch (Exception error)
            {
                MarkFailure(operation, error);
                lock (_gate) if (Owns(operation)) Update(operation, s => s with { State = SessionState.Error,
                    CanRetry = true, Message = "Final text is available. History could not save; Retry saves this same recording again." });
                return;
            }
        }
        lock (_gate) if (!Owns(operation)) return;
        var deleted = operation.RecoveryOwnerAttached
            ? await CompleteSavedRecoveryAsync(operation, token).ConfigureAwait(false)
            : operation.Capture is null || CaptureArtifactCleanup.Delete(operation.Capture.Artifact) == ArtifactCleanupResult.Deleted;
        lock (_gate)
        {
            if (!Owns(operation)) return;
            if (deleted) operation.Capture = null;
            Update(operation, s => s with { State = SessionState.Completed, HistorySaved = true, CanRetry = false,
                Capture = operation.Capture, Message = deleted ? "Complete. Saved locally." : "Saved locally. Audio could not be safely deleted; Discard can retry cleanup." });
        }
    }

    public Task RetryAsync()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_terminal, this);
            var operation = _operation;
            if (operation is null || _snapshot.Busy || !operation.Completion.IsCompleted || !_snapshot.CanRetry) throw new InvalidOperationException("No retry is available.");
            operation.Cancellation.Dispose(); operation.Cancellation = new(); operation.AttemptId = Guid.NewGuid(); operation.Valid = true;
            Update(operation, s => s with { AttemptId = operation.AttemptId, State = SessionState.Transcribing, CanRetry = false,
                Message = null, CompletionReason = RecorderCompletionReason.None });
            return operation.Completion = RunRetryAsync(operation);
        }
    }
    private async Task RunRetryAsync(Operation operation)
    {
        await Task.Yield();
        try
        {
            if (operation.RecoveryOwnerAttached)
            {
                var ready = await PrepareRecoveryRetryAsync(operation, operation.Cancellation.Token).ConfigureAwait(false);
                if (!ready) return;
            }
            var text = operation.Final ?? await TranscribeRetainedAsync(operation, operation.Cancellation.Token).ConfigureAwait(false);
            await AcceptFinalAsync(operation, text, operation.Cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            MarkFailure(operation, error);
            lock (_gate) if (Owns(operation)) Update(operation, s => s with
            {
                State = SessionState.Error,
                CanRetry = Retryable(operation),
                Message = error is RecoveryCoordinatorException recoveryError ? recoveryError.SafeMessage : RecoveryMessage(operation),
                Recovery = error is RecoveryCoordinatorException fixedError
                    ? RecoveryStatus(operation, RecorderRecoveryAction.Retry, false, fixedError.Code, audioRetained: true)
                    : s.Recovery
            });
        }
    }
    private async Task<(bool Settled, string? Message)> TrySettlePostCaptureAsync(Operation operation)
    {
        CaptureResult? capture;
        RecoverySession? recovery;
        lock (_gate)
        {
            if (!Owns(operation) || operation.Saved || !operation.CaptureTeardownCompleted ||
                operation.ExplicitDiscard || operation.CloseRequested || operation.UnverifiedArtifact) return (false, null);
            capture = operation.Capture;
            recovery = operation.RecoveryOwnerAttached ? operation.Recovery : null;
            if (capture is null) return (false, null);
            if (capture.AcceptedSamples == 0 && capture.CommittedSamples == 0 && !operation.RecoveryOwnerAttached)
            {
                if (CaptureArtifactCleanup.Delete(capture.Artifact) == ArtifactCleanupResult.Deleted)
                {
                    operation.Capture = null;
                    return (true, "No speech heard. Try again.");
                }
                return (false, null);
            }
            if (capture is not { Outcome: CaptureOutcome.Complete, IsReadableWav: true, CommittedSamples: > 0 })
                return (false, null);
        }

        if (recovery is null)
        {
            if (_recoveryService is null) return (false, null);
            using var registrationDeadline = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
            registrationDeadline.CancelAfter(TimeSpan.FromSeconds(5));
            if (!await RegisterRecoveryAsync(operation, registrationDeadline.Token).ConfigureAwait(false))
                return (false, null);
            lock (_gate)
            {
                if (!Owns(operation) || operation.Saved || operation.ExplicitDiscard || operation.CloseRequested) return (false, null);
                recovery = operation.Recovery;
            }
        }
        if (recovery is null || recovery.Descriptor?.State != RecoveryState.Pending ||
            recovery.RegistrationKnowledge != RecoveryRegistrationKnowledge.Present ||
            capture is null || capture.SessionId != operation.RecordingId ||
            recovery.Descriptor.RecordingId != operation.RecordingId ||
            !string.Equals(recovery.Descriptor.WavLeaf, Path.GetFileName(capture.Artifact.Path), StringComparison.Ordinal) ||
            recovery.Descriptor.AcceptedSamples != capture.AcceptedSamples ||
            recovery.Descriptor.CommittedSamples != capture.CommittedSamples ||
            recovery.Descriptor.WavVolume != capture.Artifact.VolumeSerialNumber ||
            recovery.Descriptor.WavFile != capture.Artifact.FileIndex)
            return (false, null);
        lock (_gate)
        {
            if (!Owns(operation) || operation.Saved || operation.ExplicitDiscard || operation.CloseRequested ||
                !ReferenceEquals(operation.Recovery, recovery) || operation.Capture is null ||
                operation.Capture.SessionId != operation.RecordingId ||
                operation.Capture.Artifact.VolumeSerialNumber != recovery.Descriptor.WavVolume ||
                operation.Capture.Artifact.FileIndex != recovery.Descriptor.WavFile)
                return (false, null);
            operation.BackgroundHandoffCommitted = true;
        }
        try { await recovery.DisposeAsync().ConfigureAwait(false); }
        catch { return (false, null); }

        lock (_gate)
        {
            if (!operation.BackgroundHandoffCommitted ||
                !ReferenceEquals(operation.Recovery, recovery) || operation.Capture is null ||
                operation.Capture.SessionId != operation.RecordingId ||
                !string.Equals(recovery.Descriptor.WavLeaf, Path.GetFileName(operation.Capture.Artifact.Path), StringComparison.Ordinal) ||
                recovery.Descriptor.AcceptedSamples != operation.Capture.AcceptedSamples ||
                recovery.Descriptor.CommittedSamples != operation.Capture.CommittedSamples ||
                operation.Capture.Artifact.VolumeSerialNumber != recovery.Descriptor.WavVolume ||
                operation.Capture.Artifact.FileIndex != recovery.Descriptor.WavFile)
                return (false, null);
            operation.Recovery = null;
            operation.RecoveryOwnerAttached = false;
            operation.Capture = null;
            return (true, operation.RetainNoSpeechAudio
                ? "No speech heard. Try again."
                : "Could not transcribe. Try again.");
        }
    }

    private static bool Retryable(Operation operation) => operation.Capture is { IsReadableWav: true, CommittedSamples: > 0 };
    private static string RecoveryMessage(Operation operation) => Retryable(operation)
        ? "INCOMPLETE or failed recording retained. Retry explicitly transcribes only the readable audio prefix; Discard removes it."
        : "No usable audio was recorded. A temporary artifact may remain; Discard attempts safe cleanup.";
    private bool Owns(Operation operation) => _operation == operation && operation.Valid && !_terminal;
    private void SetMessage(Operation operation, string message) { lock (_gate) if (Owns(operation)) Update(operation, s => s with { Message = message }); }
    private void Update(Operation operation, Func<RecorderSnapshot, RecorderSnapshot> update)
    { if (_operation == operation) _snapshot = update(_snapshot) with { Revision = _snapshot.Revision + 1 }; }
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void LatchSourceFault(Operation operation)
    {
        lock (_gate) { operation.HasFailure = true; operation.Fault.TrySetResult(); }
    }
    private void MarkFailure(Operation operation, Exception? error = null)
    {
        lock (_gate)
        {
            var expectedCancellation = (operation.ExplicitDiscard || operation.CloseRequested) &&
                (error is OperationCanceledException || error is CaptureException { Code: CaptureErrorCode.Cancelled } ||
                 error is TranscriptionException { Code: TranscriptionErrorCode.Cancelled });
            if (!expectedCancellation) operation.HasFailure = true;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_shutdown is not null) return new(_shutdown);
            _terminal = true;
            var selected = _selectedRecovery;
            selected?.Cancellation.Cancel();
            var operation = _operation;
            if (operation is not null) { operation.CloseRequested = true; operation.Valid = false; operation.Accepting = false; operation.Stop.TrySetResult(); }
            return new(_shutdown = ShutdownAsync(operation, selected));
        }
    }
    private async Task ShutdownAsync(Operation? operation, SelectedRecoveryAction? selected)
    {
        await Task.Yield();
        if (selected is not null) await selected.Completion.ConfigureAwait(false);
        lock (_gate) operation ??= _operation;
        if (operation is null) return;
        operation.Cancellation.Cancel(); await operation.Completion.ConfigureAwait(false);
        if (operation.Discard is not null) await operation.Discard.ConfigureAwait(false);
        var capture = operation.Capture;
        string? preserved = null;
        if (operation.RecoveryOwnerAttached)
        {
            var recoveryResult = await SettleRecoveryOnShutdownAsync(operation).ConfigureAwait(false);
            capture = operation.Capture;
            if (!recoveryResult.CleanupCompleted && capture is not null)
                preserved = recoveryResult.Message;
        }
        else if (operation.UnverifiedArtifact)
            preserved = "No audio was recorded. An unverified temporary file may remain and was not deleted.";
        else if (capture is not null)
        {
            ArtifactDisposition disposition;
            lock (_gate) disposition = operation.Disposition;
            if (disposition == ArtifactDisposition.Discard)
            {
                // Close retries an explicit discard even if an earlier sharing-conflicted attempt finished.
                if (CaptureArtifactCleanup.Delete(capture.Artifact) == ArtifactCleanupResult.Deleted) operation.Capture = null;
                else preserved = "Audio could not be safely deleted during close. It was preserved locally.";
            }
            else preserved = operation.RetainNoSpeechAudio && !operation.HasFailure
                ? "No-speech audio retained locally during close. Retry is unavailable after shutdown; Discard removes it."
                : "Failed recording retained locally during close for manual recovery. It was not deleted.";
        }
        lock (_gate)
        {
            _snapshot = _snapshot with { Capture = operation.Capture, CanRetry = false, Partial = "",
                State = preserved is not null
                    ? operation.RetainNoSpeechAudio && !operation.HasFailure ? SessionState.Completed : SessionState.Error
                    : operation.Saved ? SessionState.Completed : SessionState.Idle,
                Message = preserved ?? (operation.Saved ? "Complete. Saved locally." : "Cancelled audio discarded during close."),
                ShutdownPreservation = preserved, Revision = _snapshot.Revision + 1 };
        }
        operation.Cancellation.Dispose();
    }
}
