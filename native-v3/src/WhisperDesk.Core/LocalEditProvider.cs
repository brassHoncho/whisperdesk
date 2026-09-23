using System.Security.Cryptography;

namespace WhisperDesk.Core;

internal enum LocalEditProviderState
{
    Idle,
    Opening,
    Running,
    Completing,
    Retiring,
    Quarantined,
    Disposing,
    Disposed
}

internal sealed class PendingLocalEditCompletion
{
    internal PendingLocalEditCompletion(LocalEditWireCandidate? candidate, LocalEditWireFailure? failure)
    {
        Candidate = candidate;
        Failure = failure;
    }
    internal LocalEditWireCandidate? Candidate { get; }
    internal LocalEditWireFailure? Failure { get; }
    public override string ToString() => "PendingLocalEditCompletion([redacted])";
}

public sealed class LocalEditProvider : ILocalEditProvider
{
    private readonly object _gate = new();
    private readonly ILocalEditPeerFactory _factory;
    private readonly LocalEditProfile _profile;
    private readonly TimeProvider _timeProvider;
    private LocalEditProviderState _state = LocalEditProviderState.Idle;
    private Attempt? _active;
    private bool _disposeRequested;
    private Task? _disposeTask;

    internal LocalEditProvider(ILocalEditPeerFactory factory, LocalEditProfile profile, TimeProvider timeProvider)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public Task<LocalEditResult> GenerateAsync(LocalEditRequest request, CancellationToken cancellationToken)
    {
        Attempt? attempt;
        lock (_gate)
        {
            ReconcileQuarantineLocked();
            var refusal = AdmissionRefusalLocked();
            if (refusal is not null)
                return Task.FromResult(LocalEditResult.Failure(request?.SessionId ?? Guid.Empty,
                    request?.AttemptId ?? Guid.Empty, refusal.Value));

            var invalid = LocalEditValidation.ValidateRequest(request, _profile);
            if (invalid is not null)
                return Task.FromResult(LocalEditResult.Failure(request?.SessionId ?? Guid.Empty,
                    request?.AttemptId ?? Guid.Empty, invalid.Value));
            if (cancellationToken.IsCancellationRequested)
                return Task.FromResult(LocalEditResult.Failure(request.SessionId, request.AttemptId, LocalEditStatus.Cancelled));

            long startTimestamp;
            try { startTimestamp = _timeProvider.GetTimestamp(); }
            catch
            {
                return Task.FromResult(LocalEditResult.Failure(request.SessionId, request.AttemptId,
                    LocalEditStatus.RuntimeUnavailable));
            }
            ILocalEditAttemptOwner owner;
            try
            {
                var identity = new LocalEditAttemptIdentity(request.SessionId, request.AttemptId);
                owner = _factory.CreateOwner(identity);
                if (owner is null) throw new InvalidOperationException();
            }
            catch
            {
                return Task.FromResult(LocalEditResult.Failure(request.SessionId, request.AttemptId,
                    LocalEditStatus.RuntimeUnavailable));
            }

            attempt = new Attempt(request, owner, cancellationToken, startTimestamp);
            _active = attempt;
            _state = LocalEditProviderState.Opening;
        }

        try { RegisterTerminalSignals(attempt); }
        catch { Invalidate(attempt, LocalEditStatus.RuntimeUnavailable); }
        attempt.GenerationTask = RunAttemptAsync(attempt);
        return attempt.GenerationTask;
    }

    public ValueTask DisposeAsync()
    {
        Attempt? attempt;
        Task result;
        TaskCompletionSource? completion = null;
        lock (_gate)
        {
            if (_disposeTask is not null) return new ValueTask(_disposeTask);
            _disposeRequested = true;
            completion = NewSource();
            _disposeTask = completion.Task;
            result = _disposeTask;
            attempt = _active;
            if (attempt is null)
            {
                _state = LocalEditProviderState.Disposed;
                completion.TrySetResult();
                return new ValueTask(result);
            }
            _state = LocalEditProviderState.Disposing;
            LatchCauseLocked(attempt, LocalEditStatus.Disposed);
        }

        SignalAndRetire(attempt);
        _ = CompleteDisposalAsync(attempt, completion);
        return new ValueTask(result);
    }

    private async Task<LocalEditResult> RunAttemptAsync(Attempt attempt)
    {
        PendingLocalEditCompletion? pending = null;
        try
        {
            ObserveExternalTerminal(attempt);
            if (!HasCause(attempt))
            {
                Task<LocalEditConnection> openTask;
                try { openTask = attempt.Owner.OpenAsync() ?? Task.FromException<LocalEditConnection>(
                    new InvalidOperationException("The local edit runtime is unavailable.")); }
                catch { openTask = Task.FromException<LocalEditConnection>(new InvalidOperationException("The local edit runtime is unavailable.")); }
                TrackOperation(attempt, openTask, opening: true);
                var open = await AwaitOperationOrTerminalAsync(attempt, openTask).ConfigureAwait(false);
                if (open.Completed)
                {
                    if (open.Error)
                    {
                        Invalidate(attempt, LocalEditStatus.RuntimeUnavailable);
                    }
                    else
                    {
                        var connection = openTask.Result;
                        if (connection is null) Invalidate(attempt, LocalEditStatus.RuntimeUnavailable);
                        else
                        {
                            attempt.Connection = connection;
                            lock (_gate)
                                if (IsActiveLocked(attempt) && attempt.LocalCause is null) _state = LocalEditProviderState.Running;
                        }
                    }
                }
            }

            if (!HasCause(attempt) && attempt.Connection is not null)
            {
                var wire = new LocalEditWire(attempt.Connection.Duplex);
                var hello = await ReadAsync(attempt, wire).ConfigureAwait(false);
                if (hello is not LocalEditHello validHello || !Matches(attempt, validHello) ||
                    !CryptographicOperations.FixedTimeEquals(validHello.EnginePin, _profile.EnginePinBytes) ||
                    !CryptographicOperations.FixedTimeEquals(validHello.HelperBuildIdentity, _profile.HelperBuildIdentityBytes))
                    throw new LocalEditProtocolException();

                ObserveExternalTerminal(attempt);
                if (!HasCause(attempt))
                    await WriteBeginAsync(attempt, wire).ConfigureAwait(false);

                if (!HasCause(attempt))
                {
                    var completion = await ReadAsync(attempt, wire).ConfigureAwait(false);
                    pending = completion switch
                    {
                        LocalEditWireCandidate candidate when Matches(attempt, candidate) =>
                            new PendingLocalEditCompletion(ValidateCandidate(candidate), null),
                        LocalEditWireFailureMessage failure when Matches(attempt, failure) =>
                            new PendingLocalEditCompletion(null, failure.Failure),
                        _ => throw new LocalEditProtocolException()
                    };
                }

                if (!HasCause(attempt))
                {
                    var end = await ReadAsync(attempt, wire).ConfigureAwait(false);
                    if (end is not LocalEditWireEnd validEnd || !Matches(attempt, validEnd) || pending is null ||
                        !EndMatches(pending, validEnd)) throw new LocalEditProtocolException();
                }

                if (!HasCause(attempt))
                {
                    var eofTask = wire.ReadEofAsync(attempt.TransportCancellation.Token);
                    TrackOperation(attempt, eofTask);
                    var eof = await AwaitOperationOrTerminalAsync(attempt, eofTask).ConfigureAwait(false);
                    if (eof.Completed && (eof.Error || !eofTask.Result)) throw new LocalEditProtocolException();
                }

                if (!HasCause(attempt))
                {
                    lock (_gate)
                        if (IsActiveLocked(attempt)) _state = LocalEditProviderState.Completing;
                    var exit = attempt.Owner.Exit;
                    if (exit is null) throw new LocalEditProtocolException();
                    TrackOperation(attempt, exit);
                    var exited = await AwaitOperationOrTerminalAsync(attempt, exit).ConfigureAwait(false);
                    if (exited.Completed)
                    {
                        if (exited.Error) Invalidate(attempt, LocalEditStatus.ChildFailed);
                        else if (exit.Result.ExitCode != 0) Invalidate(attempt, LocalEditStatus.ChildFailed);
                        else attempt.CleanExit = true;
                    }
                }
            }
        }
        catch (LocalEditProtocolException) { Invalidate(attempt, LocalEditStatus.ProtocolViolation); }
        catch (OperationCanceledException)
        {
            ObserveExternalTerminal(attempt);
            if (!HasCause(attempt)) Invalidate(attempt, LocalEditStatus.GenerationFailed);
        }
        catch (IOException) { Invalidate(attempt, LocalEditStatus.GenerationFailed); }
        catch { Invalidate(attempt, LocalEditStatus.GenerationFailed); }
        finally
        {
            lock (_gate) attempt.Pending = attempt.LocalCause is null ? pending : null;
            attempt.OperationsClosed.TrySetResult();
            RequestRetirement(attempt);
        }

        LocalEditResult result;
        try { result = await CompleteAfterRetirementAsync(attempt).ConfigureAwait(false); }
        finally { attempt.GenerationSettled.TrySetResult(); }
        return result;
    }

    private async Task<LocalEditPeerMessage> ReadAsync(Attempt attempt, LocalEditWire wire)
    {
        var task = wire.ReadPeerAsync(attempt.TransportCancellation.Token);
        TrackOperation(attempt, task);
        var outcome = await AwaitOperationOrTerminalAsync(attempt, task).ConfigureAwait(false);
        if (!outcome.Completed) throw new OperationCanceledException();
        if (outcome.Error) await task.ConfigureAwait(false);
        return task.Result;
    }

    private async Task WriteBeginAsync(Attempt attempt, LocalEditWire wire)
    {
        var request = attempt.Request;
        var task = wire.WriteBeginAsync(request.SessionId, request.AttemptId, request.Source,
            request.Instruction, request.Model, attempt.TransportCancellation.Token);
        TrackOperation(attempt, task);
        var outcome = await AwaitOperationOrTerminalAsync(attempt, task).ConfigureAwait(false);
        if (!outcome.Completed) throw new OperationCanceledException();
        if (outcome.Error) await task.ConfigureAwait(false);
    }

    private LocalEditWireCandidate ValidateCandidate(LocalEditWireCandidate candidate)
    {
        if (candidate.ActualModelBytes > long.MaxValue || (long)candidate.ActualModelBytes != _profile.ExpectedModelBytes ||
            !CryptographicOperations.FixedTimeEquals(candidate.ActualModelSha256, _profile.ModelSha256Bytes) ||
            !CryptographicOperations.FixedTimeEquals(candidate.ActualTemplateSha256, _profile.TemplateSha256Bytes) ||
            candidate.TemplateProfileId != _profile.TemplateProfileId || _profile.ContainsForbiddenControl(candidate.Text))
            throw new LocalEditProtocolException();
        return candidate;
    }

    private static bool EndMatches(PendingLocalEditCompletion pending, LocalEditWireEnd end)
    {
        if (pending.Candidate is not null)
        {
            if (end.Outcome != LocalEditEndOutcome.Candidate || end.FailureCode != 0) return false;
            var bytes = LocalEditValidation.EncodeUtf8(pending.Candidate.Text);
            return end.CandidateByteCount == bytes.Length &&
                CryptographicOperations.FixedTimeEquals(end.CandidateSha256, SHA256.HashData(bytes));
        }
        return pending.Failure is not null && end.Outcome == LocalEditEndOutcome.Failure &&
            end.CandidateByteCount == 0 && end.CandidateSha256.All(value => value == 0) &&
            end.FailureCode == (ushort)pending.Failure.Value;
    }

    private async Task<LocalEditResult> CompleteAfterRetirementAsync(Attempt attempt)
    {
        var cleanup = EnsureCleanupJoined(attempt);
        var joined = await ObserveCleanupAsync(attempt, cleanup).ConfigureAwait(false);
        lock (_gate)
        {
            if (!IsActiveLocked(attempt) && attempt.CommittedResult is not null) return attempt.CommittedResult;
            if (!joined)
            {
                var uncertain = LocalEditResult.Failure(attempt.Request.SessionId, attempt.Request.AttemptId,
                    LocalEditStatus.CleanupUnconfirmed);
                attempt.Pending = null;
                attempt.CommittedResult = uncertain;
                attempt.ResultCommitted = true;
                _state = _disposeRequested ? LocalEditProviderState.Disposing : LocalEditProviderState.Quarantined;
                ReconcileQuarantineLocked();
                return uncertain;
            }

            ObservePublicationTerminalLocked(attempt);
            LocalEditResult result;
            if (attempt.LocalCause is not null)
            {
                result = LocalEditResult.Failure(attempt.Request.SessionId, attempt.Request.AttemptId,
                    attempt.LocalCause.Value);
            }
            else if (!attempt.CleanExit || attempt.Pending is null)
            {
                result = LocalEditResult.Failure(attempt.Request.SessionId, attempt.Request.AttemptId,
                    LocalEditStatus.ProtocolViolation);
            }
            else if (attempt.Pending.Failure is not null)
            {
                result = LocalEditResult.Failure(attempt.Request.SessionId, attempt.Request.AttemptId,
                    LocalEditWire.MapFailure(attempt.Pending.Failure.Value));
            }
            else
            {
                try
                {
                    var wireCandidate = attempt.Pending.Candidate ?? throw new LocalEditProtocolException();
                    var candidate = LocalEditCandidate.Create(wireCandidate.Text);
                    var evidence = LocalEditEvidence.Create((long)wireCandidate.ActualModelBytes,
                        wireCandidate.ActualModelSha256, wireCandidate.ActualTemplateSha256,
                        wireCandidate.TemplateProfileId, wireCandidate.PromptTokenCount,
                        wireCandidate.GeneratedTokenCount, wireCandidate.FinishReason,
                        wireCandidate.RequestedDevice, wireCandidate.ReportedDevice);
                    result = LocalEditResult.Completed(attempt.Request.SessionId, attempt.Request.AttemptId,
                        candidate, evidence, _profile);
                }
                catch
                {
                    result = LocalEditResult.Failure(attempt.Request.SessionId, attempt.Request.AttemptId,
                        LocalEditStatus.ProtocolViolation);
                }
            }

            attempt.Pending = null;
            attempt.CommittedResult = result;
            attempt.ResultCommitted = true;
            if (!_disposeRequested)
            {
                _active = null;
                _state = LocalEditProviderState.Idle;
            }
            return result;
        }
    }

    private async Task<bool> ObserveCleanupAsync(Attempt attempt, Task cleanup)
    {
        if (cleanup.IsCompletedSuccessfully) return true;
        var elapsed = _timeProvider.GetElapsedTime(attempt.RetirementTimestamp ?? _timeProvider.GetTimestamp());
        var remaining = LocalEditLimits.CleanupObservation - elapsed;
        if (remaining <= TimeSpan.Zero) return cleanup.IsCompletedSuccessfully;
        var timeout = NewSource();
        using var timer = _timeProvider.CreateTimer(static state => ((TaskCompletionSource)state!).TrySetResult(),
            timeout, remaining, Timeout.InfiniteTimeSpan);
        await Task.WhenAny(cleanup, timeout.Task).ConfigureAwait(false);
        return cleanup.IsCompletedSuccessfully;
    }

    private Task EnsureCleanupJoined(Attempt attempt)
    {
        TaskCompletionSource? completion = null;
        Task cleanup;
        lock (_gate)
        {
            if (attempt.CleanupJoined is not null) return attempt.CleanupJoined;
            completion = NewSource();
            cleanup = completion.Task;
            attempt.CleanupJoined = cleanup;
        }
        _ = CompleteCleanupOutsideGateAsync(attempt, completion);
        _ = cleanup.ContinueWith(_ => ReconcileCompletedCleanup(attempt),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return cleanup;
    }

    private async Task CompleteCleanupOutsideGateAsync(Attempt attempt, TaskCompletionSource completion)
    {
        try
        {
            await JoinCleanupAsync(attempt).ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch { }
    }

    private async Task JoinCleanupAsync(Attempt attempt)
    {
        var ownershipConfirmed = false;
        try
        {
            await attempt.Owner.RetirementConfirmed.ConfigureAwait(false);
            ownershipConfirmed = true;
        }
        catch { }

        await attempt.OperationsClosed.Task.ConfigureAwait(false);
        Task[] operations;
        lock (_gate) operations = attempt.Operations.ToArray();
        foreach (var operation in operations)
        {
            try { await operation.ConfigureAwait(false); }
            catch { }
        }
        if (!ownershipConfirmed || attempt.RetirementRequestFailed) await NewSource().Task.ConfigureAwait(false);
        attempt.CancellationRegistration.Dispose();
        attempt.DeadlineTimer?.Dispose();
        attempt.TransportCancellation.Dispose();
    }

    private async Task CompleteDisposalAsync(Attempt attempt, TaskCompletionSource completion)
    {
        try
        {
            await EnsureCleanupJoined(attempt).ConfigureAwait(false);
            await attempt.GenerationSettled.Task.ConfigureAwait(false);
            lock (_gate)
            {
                if (ReferenceEquals(_active, attempt)) _active = null;
                _state = LocalEditProviderState.Disposed;
            }
            completion.TrySetResult();
        }
        catch { }
    }

    private void RegisterTerminalSignals(Attempt attempt)
    {
        attempt.CancellationRegistration = attempt.CallerToken.Register(static state =>
        {
            var item = ((LocalEditProvider Provider, Attempt Attempt))state!;
            item.Provider.Invalidate(item.Attempt, LocalEditStatus.Cancelled);
        }, (this, attempt));
        var remaining = LocalEditLimits.TotalDeadline - _timeProvider.GetElapsedTime(attempt.StartTimestamp);
        if (remaining <= TimeSpan.Zero)
        {
            Invalidate(attempt, LocalEditStatus.TimedOut);
            return;
        }
        attempt.DeadlineTimer = _timeProvider.CreateTimer(static state =>
        {
            var item = ((LocalEditProvider Provider, Attempt Attempt))state!;
            item.Provider.Invalidate(item.Attempt, LocalEditStatus.TimedOut);
        }, (this, attempt), remaining, Timeout.InfiniteTimeSpan);
        ObserveExternalTerminal(attempt);
    }

    private void ObserveExternalTerminal(Attempt attempt)
    {
        LocalEditStatus? cause = null;
        lock (_gate)
        {
            if (!IsActiveLocked(attempt) || attempt.ResultCommitted) return;
            if (_disposeRequested) cause = LocalEditStatus.Disposed;
            else if (attempt.CallerToken.IsCancellationRequested) cause = LocalEditStatus.Cancelled;
            else if (_timeProvider.GetElapsedTime(attempt.StartTimestamp) >= LocalEditLimits.TotalDeadline)
                cause = LocalEditStatus.TimedOut;
            if (cause is not null) LatchCauseLocked(attempt, cause.Value);
        }
        if (cause is not null) SignalAndRetire(attempt);
    }

    private void ObservePublicationTerminalLocked(Attempt attempt)
    {
        if (attempt.LocalCause is not null) return;
        if (_disposeRequested) LatchCauseLocked(attempt, LocalEditStatus.Disposed);
        else if (attempt.CallerToken.IsCancellationRequested) LatchCauseLocked(attempt, LocalEditStatus.Cancelled);
        else if (_timeProvider.GetElapsedTime(attempt.StartTimestamp) >= LocalEditLimits.TotalDeadline)
            LatchCauseLocked(attempt, LocalEditStatus.TimedOut);
    }

    private void Invalidate(Attempt attempt, LocalEditStatus cause)
    {
        var signal = false;
        lock (_gate)
        {
            if (!IsActiveLocked(attempt) || attempt.ResultCommitted) return;
            signal = LatchCauseLocked(attempt, cause);
        }
        if (signal) SignalAndRetire(attempt);
    }

    private bool LatchCauseLocked(Attempt attempt, LocalEditStatus cause)
    {
        if (attempt.LocalCause is not null) return false;
        attempt.LocalCause = cause;
        attempt.Pending = null;
        attempt.TerminalSignal.TrySetResult();
        if (_state != LocalEditProviderState.Disposing) _state = LocalEditProviderState.Retiring;
        return true;
    }

    private void SignalAndRetire(Attempt attempt)
    {
        try { attempt.TransportCancellation.Cancel(); } catch { }
        RequestRetirement(attempt);
    }

    private void RequestRetirement(Attempt attempt)
    {
        if (Interlocked.Exchange(ref attempt.RetirementRequested, 1) != 0) return;
        try { attempt.RetirementTimestamp = _timeProvider.GetTimestamp(); }
        catch { attempt.RetirementTimestamp = attempt.StartTimestamp; }
        lock (_gate)
            if (IsActiveLocked(attempt) && _state != LocalEditProviderState.Disposing)
                _state = LocalEditProviderState.Retiring;
        try { attempt.Owner.RequestRetirement(); }
        catch { attempt.RetirementRequestFailed = true; }
    }

    private void TrackOperation(Attempt attempt, Task task, bool opening = false)
    {
        lock (_gate)
        {
            attempt.Operations.Add(task);
            if (opening) attempt.OpenTask = task;
        }
    }

    private static async Task<OperationOutcome> AwaitOperationOrTerminalAsync(Attempt attempt, Task operation)
    {
        var completed = await Task.WhenAny(operation, attempt.TerminalSignal.Task).ConfigureAwait(false);
        if (!ReferenceEquals(completed, operation)) return new OperationOutcome(false, false);
        return new OperationOutcome(true, operation.IsFaulted || operation.IsCanceled);
    }

    private bool HasCause(Attempt attempt)
    {
        lock (_gate) return attempt.LocalCause is not null;
    }

    private bool Matches(Attempt attempt, LocalEditPeerMessage message) =>
        message.SessionId == attempt.Request.SessionId && message.AttemptId == attempt.Request.AttemptId;

    private LocalEditStatus? AdmissionRefusalLocked()
    {
        if (_disposeRequested || _state is LocalEditProviderState.Disposing or LocalEditProviderState.Disposed)
            return LocalEditStatus.Disposed;
        if (_state == LocalEditProviderState.Quarantined) return LocalEditStatus.CleanupUnconfirmed;
        if (_state is LocalEditProviderState.Opening or LocalEditProviderState.Running or
            LocalEditProviderState.Completing or LocalEditProviderState.Retiring) return LocalEditStatus.Busy;
        return null;
    }

    private void ReconcileCompletedCleanup(Attempt attempt)
    {
        lock (_gate)
        {
            if (!IsActiveLocked(attempt) || attempt.CleanupJoined is not { IsCompletedSuccessfully: true }) return;
            ReconcileQuarantineLocked();
        }
    }

    private void ReconcileQuarantineLocked()
    {
        if (_state == LocalEditProviderState.Quarantined && _active is { } attempt &&
            attempt.ResultCommitted && attempt.CleanupJoined is { IsCompletedSuccessfully: true } && !_disposeRequested)
        {
            _active = null;
            _state = LocalEditProviderState.Idle;
        }
    }

    private bool IsActiveLocked(Attempt attempt) => ReferenceEquals(_active, attempt);
    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly record struct OperationOutcome(bool Completed, bool Error);

    private sealed class Attempt
    {
        internal Attempt(LocalEditRequest request, ILocalEditAttemptOwner owner, CancellationToken callerToken,
            long startTimestamp)
        {
            Request = request;
            Owner = owner;
            CallerToken = callerToken;
            StartTimestamp = startTimestamp;
        }
        internal LocalEditRequest Request { get; }
        internal ILocalEditAttemptOwner Owner { get; }
        internal CancellationToken CallerToken { get; }
        internal long StartTimestamp { get; }
        internal CancellationTokenSource TransportCancellation { get; } = new();
        internal TaskCompletionSource TerminalSignal { get; } = NewSource();
        internal TaskCompletionSource OperationsClosed { get; } = NewSource();
        internal TaskCompletionSource GenerationSettled { get; } = NewSource();
        internal List<Task> Operations { get; } = [];
        internal CancellationTokenRegistration CancellationRegistration;
        internal ITimer? DeadlineTimer;
        internal LocalEditConnection? Connection;
        internal Task? OpenTask;
        internal Task<LocalEditResult>? GenerationTask;
        internal Task? CleanupJoined;
        internal PendingLocalEditCompletion? Pending;
        internal LocalEditStatus? LocalCause;
        internal LocalEditResult? CommittedResult;
        internal long? RetirementTimestamp;
        internal int RetirementRequested;
        internal volatile bool RetirementRequestFailed;
        internal bool CleanExit;
        internal bool ResultCommitted;
    }
}
