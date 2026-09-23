namespace WhisperDesk.Core;

/// <summary>
/// Owns only an in-memory Voice Edit preview lifecycle. The provider and model specification are borrowed and are
/// never disposed, provisioned, or certified by this session.
/// </summary>
public sealed class VoiceEditPreviewSession
{
    private readonly object _gate = new();
    private readonly ILocalEditProvider _provider;
    private readonly LocalEditModelSpec _model;
    private readonly Guid _sessionId = Guid.NewGuid();
    private readonly TaskCompletionSource _closeCompletion = NewSource();
    private Attempt? _active;
    private long _revision;
    private Guid? _attemptId;
    private VoiceEditPreviewState _state = VoiceEditPreviewState.Idle;
    private VoiceEditPreviewFailureReason _failureReason;
    private string? _source;
    private string? _instruction;
    private string? _candidate;
    private bool _closeStarted;

    public VoiceEditPreviewSession(ILocalEditProvider provider, LocalEditModelSpec model)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _model = model ?? throw new ArgumentNullException(nameof(model));
    }

    public Guid SessionId => _sessionId;

    /// <summary>Returns an immutable current snapshot; only PreviewReady snapshots contain text.</summary>
    public VoiceEditPreviewSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                var includeText = _state == VoiceEditPreviewState.PreviewReady;
                return new VoiceEditPreviewSnapshot(_sessionId, _attemptId, _revision, _state, _failureReason,
                    includeText ? _source : null, includeText ? _instruction : null,
                    includeText ? _candidate : null);
            }
        }
    }

    /// <summary>
    /// Admits one generation only while open and quiescent. Accepted input is preserved exactly; the finite return
    /// value carries no text and a candidate can be read only from Snapshot.
    /// </summary>
    public Task<VoiceEditPreviewGenerateOutcome> GenerateAsync(string? source, string? instruction,
        CancellationToken cancellationToken = default)
    {
        var validInput = IsValidInput(source, instruction);
        Attempt attempt;
        lock (_gate)
        {
            if (_closeStarted) return Task.FromResult(VoiceEditPreviewGenerateOutcome.RejectedClosed);
            if (_active is not null) return Task.FromResult(VoiceEditPreviewGenerateOutcome.RejectedBusy);
            if (!validInput)
            {
                _attemptId = null;
                ClearTextLocked();
                _state = VoiceEditPreviewState.Failed;
                _failureReason = VoiceEditPreviewFailureReason.InvalidInput;
                _revision = checked(_revision + 1);
                return Task.FromResult(VoiceEditPreviewGenerateOutcome.Failed);
            }

            var attemptId = Guid.NewGuid();
            _revision = checked(_revision + 1);
            attempt = new Attempt(_sessionId, attemptId, _revision, source!, instruction!);
            _active = attempt;
            _attemptId = attemptId;
            ClearTextLocked();
            _state = VoiceEditPreviewState.Generating;
            _failureReason = VoiceEditPreviewFailureReason.None;
        }

        return RunAttemptAsync(attempt, cancellationToken);
    }

    /// <summary>Synchronously revokes the current preview/work and requests cancellation of that exact attempt.</summary>
    public void Cancel() => RevokeCurrent();

    /// <summary>Synchronously invalidates the current preview/work and shares the cancellation semantics of Cancel.</summary>
    public void Invalidate() => RevokeCurrent();

    /// <summary>
    /// Latches terminal admission closure, clears text immediately, and returns one stable task that completes only
    /// after this owner's invocation and cancellation callbacks have actually quiesced. It does not prove that the
    /// borrowed provider or any provider-owned process has retired.
    /// </summary>
    public Task CloseAsync()
    {
        Attempt? cancellation = null;
        lock (_gate)
        {
            if (_closeStarted) return _closeCompletion.Task;
            _closeStarted = true;
            ClearTextLocked();
            _failureReason = VoiceEditPreviewFailureReason.None;
            _revision = checked(_revision + 1);
            if (_active is null)
            {
                _state = VoiceEditPreviewState.Closed;
                _revision = checked(_revision + 1);
                _closeCompletion.TrySetResult();
            }
            else
            {
                _state = VoiceEditPreviewState.Closing;
                _active.Cancelled = true;
                _active.Outcome = VoiceEditPreviewGenerateOutcome.Cancelled;
                ClearAttemptInputLocked(_active);
                cancellation = ReserveCancellationLocked(_active);
            }
        }
        if (cancellation is not null) StartCancellation(cancellation);
        return _closeCompletion.Task;
    }

    private async Task<VoiceEditPreviewGenerateOutcome> RunAttemptAsync(Attempt attempt,
        CancellationToken callerToken)
    {
        InstallCallerRegistration(attempt, callerToken);
        await attempt.RegistrationSetup.Task.ConfigureAwait(false);

        LocalEditRequest? request = null;
        lock (_gate)
        {
            if (ReferenceEquals(_active, attempt) && !_closeStarted && !attempt.Cancelled &&
                !callerToken.IsCancellationRequested)
            {
                attempt.ProviderAdmitted = true;
                request = new LocalEditRequest(attempt.SessionId, attempt.AttemptId,
                    attempt.Source!, attempt.Instruction!, _model);
            }
            else
            {
                attempt.ProviderCompletion.TrySetResult();
                if (attempt.Outcome != VoiceEditPreviewGenerateOutcome.Failed)
                    attempt.Outcome = VoiceEditPreviewGenerateOutcome.Cancelled;
            }
        }

        LocalEditResult? result = null;
        var providerFailed = false;
        if (request is not null)
        {
            try
            {
                var providerTask = _provider.GenerateAsync(request, attempt.Cancellation.Token);
                if (providerTask is null) providerFailed = true;
                else
                {
                    result = await providerTask.ConfigureAwait(false);
                    providerFailed = result is null;
                }
            }
            catch
            {
                providerFailed = true;
            }

            lock (_gate)
            {
                if (ReferenceEquals(_active, attempt) && !_closeStarted && !attempt.Cancelled &&
                    _state == VoiceEditPreviewState.Generating && _revision == attempt.AdmissionRevision)
                {
                    if (!providerFailed && IsPublishable(attempt, result))
                    {
                        _source = attempt.Source;
                        _instruction = attempt.Instruction;
                        _candidate = result!.Candidate!.Text;
                        _state = VoiceEditPreviewState.PreviewReady;
                        _failureReason = VoiceEditPreviewFailureReason.None;
                        _revision = checked(_revision + 1);
                        attempt.Outcome = VoiceEditPreviewGenerateOutcome.PreviewReady;
                    }
                    else
                    {
                        FailCurrentLocked();
                        attempt.Outcome = VoiceEditPreviewGenerateOutcome.Failed;
                    }
                }
                else if (attempt.Outcome != VoiceEditPreviewGenerateOutcome.Failed)
                {
                    attempt.Outcome = VoiceEditPreviewGenerateOutcome.Cancelled;
                }
                ClearAttemptInputLocked(attempt);
                attempt.ProviderCompletion.TrySetResult();
            }
        }

        var registrationFailed = false;
        try
        {
            await attempt.Registration.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            registrationFailed = true;
        }

        Task cancellationCompletion;
        lock (_gate)
        {
            attempt.CancellationAdmissionClosed = true;
            cancellationCompletion = attempt.CancellationCompletion?.Task ?? Task.CompletedTask;
            if (registrationFailed)
            {
                attempt.LifecycleFault = true;
                if (ReferenceEquals(_active, attempt) && !_closeStarted) FailCurrentLocked();
            }
        }

        await attempt.ProviderCompletion.Task.ConfigureAwait(false);
        await cancellationCompletion.ConfigureAwait(false);
        attempt.Cancellation.Dispose();

        VoiceEditPreviewGenerateOutcome outcome;
        lock (_gate)
        {
            if (attempt.CancellationFault || attempt.LifecycleFault)
            {
                attempt.Outcome = VoiceEditPreviewGenerateOutcome.Failed;
                if (ReferenceEquals(_active, attempt) && !_closeStarted) FailCurrentLocked();
            }
            outcome = attempt.Outcome;
            if (ReferenceEquals(_active, attempt)) _active = null;
            attempt.Source = null;
            attempt.Instruction = null;
            if (_closeStarted)
            {
                ClearTextLocked();
                _failureReason = VoiceEditPreviewFailureReason.None;
                _state = VoiceEditPreviewState.Closed;
                _revision = checked(_revision + 1);
                _closeCompletion.TrySetResult();
            }
        }
        return outcome;
    }

    private void InstallCallerRegistration(Attempt attempt, CancellationToken callerToken)
    {
        var registration = default(CancellationTokenRegistration);
        var setupFailed = false;
        try
        {
            if (callerToken.CanBeCanceled)
                registration = callerToken.Register(static state =>
                {
                    var callback = (CallerCancellation)state!;
                    callback.Owner.RevokeExact(callback.Attempt);
                }, new CallerCancellation(this, attempt));
        }
        catch
        {
            setupFailed = true;
        }

        Attempt? cancellation = null;
        lock (_gate)
        {
            attempt.Registration = registration;
            if (setupFailed)
            {
                attempt.Cancelled = true;
                attempt.LifecycleFault = true;
                attempt.Outcome = VoiceEditPreviewGenerateOutcome.Failed;
                ClearAttemptInputLocked(attempt);
                if (ReferenceEquals(_active, attempt) && !_closeStarted) FailCurrentLocked();
                cancellation = ReserveCancellationLocked(attempt);
            }
            attempt.RegistrationSetup.TrySetResult();
        }
        if (cancellation is not null) StartCancellation(cancellation);
    }

    private void RevokeCurrent()
    {
        Attempt? cancellation = null;
        lock (_gate)
        {
            if (_closeStarted) return;
            ClearTextLocked();
            _failureReason = VoiceEditPreviewFailureReason.None;
            _state = VoiceEditPreviewState.Cancelled;
            _revision = checked(_revision + 1);
            if (_active is not null)
            {
                _active.Cancelled = true;
                _active.Outcome = VoiceEditPreviewGenerateOutcome.Cancelled;
                ClearAttemptInputLocked(_active);
                cancellation = ReserveCancellationLocked(_active);
            }
        }
        if (cancellation is not null) StartCancellation(cancellation);
    }

    private void RevokeExact(Attempt attempt)
    {
        Attempt? cancellation = null;
        lock (_gate)
        {
            if (!ReferenceEquals(_active, attempt) || _attemptId != attempt.AttemptId) return;
            attempt.Cancelled = true;
            if (!_closeStarted)
            {
                ClearTextLocked();
                _failureReason = VoiceEditPreviewFailureReason.None;
                _state = VoiceEditPreviewState.Cancelled;
                _revision = checked(_revision + 1);
            }
            attempt.Outcome = VoiceEditPreviewGenerateOutcome.Cancelled;
            ClearAttemptInputLocked(attempt);
            cancellation = ReserveCancellationLocked(attempt);
        }
        if (cancellation is not null) StartCancellation(cancellation);
    }

    private static Attempt? ReserveCancellationLocked(Attempt attempt)
    {
        if (attempt.CancellationAdmissionClosed || attempt.CancellationStartReserved) return null;
        attempt.CancellationStartReserved = true;
        attempt.CancellationCompletion = NewSource();
        return attempt;
    }

    private void StartCancellation(Attempt attempt)
    {
        Task notification;
        try { notification = attempt.Cancellation.CancelAsync(); }
        catch { notification = Task.FromException(new InvalidOperationException()); }
        attempt.CancellationObserver = ObserveCancellationAsync(attempt, notification);
    }

    private async Task ObserveCancellationAsync(Attempt attempt, Task notification)
    {
        var failed = false;
        try { await notification.ConfigureAwait(false); }
        catch { failed = true; }
        lock (_gate)
        {
            if (failed)
            {
                attempt.CancellationFault = true;
                attempt.Outcome = VoiceEditPreviewGenerateOutcome.Failed;
                if (ReferenceEquals(_active, attempt) && !_closeStarted) FailCurrentLocked();
            }
            attempt.CancellationCompletion!.TrySetResult();
        }
    }

    private bool IsPublishable(Attempt attempt, LocalEditResult? result) =>
        attempt.SessionId == _sessionId && attempt.AttemptId == _attemptId &&
        result is not null && result.SessionId == attempt.SessionId &&
        result.AttemptId == attempt.AttemptId && result.IsSuccess;

    private static bool IsValidInput(string? source, string? instruction)
    {
        if (source is null || instruction is null || source.Length == 0 ||
            string.IsNullOrWhiteSpace(instruction) || source.Contains('\0') || instruction.Contains('\0') ||
            !LocalEditValidation.TryGetUtf8Length(source, out var sourceBytes) ||
            !LocalEditValidation.TryGetUtf8Length(instruction, out var instructionBytes)) return false;
        return sourceBytes <= LocalEditLimits.SourceBytes && instructionBytes <= LocalEditLimits.InstructionBytes;
    }

    private void FailCurrentLocked()
    {
        ClearTextLocked();
        _state = VoiceEditPreviewState.Failed;
        _failureReason = VoiceEditPreviewFailureReason.ProviderFailure;
        _revision = checked(_revision + 1);
    }

    private void ClearTextLocked()
    {
        _source = null;
        _instruction = null;
        _candidate = null;
    }

    private static void ClearAttemptInputLocked(Attempt attempt)
    {
        attempt.Source = null;
        attempt.Instruction = null;
    }

    private static TaskCompletionSource NewSource() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Attempt(Guid sessionId, Guid attemptId, long admissionRevision,
        string source, string instruction)
    {
        internal Guid SessionId { get; } = sessionId;
        internal Guid AttemptId { get; } = attemptId;
        internal long AdmissionRevision { get; } = admissionRevision;
        internal string? Source { get; set; } = source;
        internal string? Instruction { get; set; } = instruction;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal TaskCompletionSource RegistrationSetup { get; } = NewSource();
        internal TaskCompletionSource ProviderCompletion { get; } = NewSource();
        internal CancellationTokenRegistration Registration { get; set; }
        internal TaskCompletionSource? CancellationCompletion { get; set; }
        internal Task? CancellationObserver { get; set; }
        internal VoiceEditPreviewGenerateOutcome Outcome { get; set; } = VoiceEditPreviewGenerateOutcome.Cancelled;
        internal bool ProviderAdmitted { get; set; }
        internal bool Cancelled { get; set; }
        internal bool CancellationStartReserved { get; set; }
        internal bool CancellationAdmissionClosed { get; set; }
        internal bool CancellationFault { get; set; }
        internal bool LifecycleFault { get; set; }
    }

    private sealed record CallerCancellation(VoiceEditPreviewSession Owner, Attempt Attempt);
}
