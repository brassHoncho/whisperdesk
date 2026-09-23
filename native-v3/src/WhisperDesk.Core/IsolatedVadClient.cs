namespace WhisperDesk.Core;

internal enum VadClientStatus { Opened, Succeeded, Unavailable, Cancelled, Closing, RetirementPending, Busy, InvalidInput, ProtocolError, InferenceFailed, TimedOut }
internal sealed record VadOpenResult(VadClientStatus Status, IsolatedVadSession? Session = null);
internal sealed record VadPrediction(VadClientStatus Status, float? Probability = null);

/// <summary>Inert, single-owner service. Unconfirmed attempts stay rooted; this is not a bounded-dispose promise.</summary>
internal sealed class IsolatedVadClient(VadRuntimeDescriptor descriptor, IVadWindowsBindings? bindings = null, TimeProvider? timeProvider = null)
{
    private readonly object _gate = new();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly IVadWindowsBindings _bindings = bindings ?? new VadWindowsBindings();
    private readonly TaskCompletionSource _shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WindowsVadAttemptOwner? _owner;
    private Task? _retirementObserver;
    private bool _closing;

    internal Task<VadOpenResult> TryOpenAsync(Guid recordingId, CancellationToken token = default)
    {
        if (recordingId == Guid.Empty) return Task.FromResult(new VadOpenResult(VadClientStatus.InvalidInput));
        if (token.IsCancellationRequested) return Task.FromResult(new VadOpenResult(VadClientStatus.Cancelled));
        WindowsVadAttemptOwner owner;
        lock (_gate)
        {
            if (_closing) return Task.FromResult(new VadOpenResult(VadClientStatus.Closing));
            if (_owner is not null) return Task.FromResult(new VadOpenResult(VadClientStatus.RetirementPending));
            owner = new WindowsVadAttemptOwner(descriptor, _bindings, _time, recordingId);
            _owner = owner;
            _retirementObserver = ObserveOwnerAsync(owner);
        }
        return owner.OpenAsync(token);
    }
    private async Task ObserveOwnerAsync(WindowsVadAttemptOwner owner)
    {
        await owner.RetirementConfirmed.ConfigureAwait(false);
        lock (_gate)
        {
            if (!ReferenceEquals(_owner, owner)) return;
            _owner = null;
            if (_closing) _shutdown.TrySetResult();
        }
    }
    internal void RequestShutdown()
    {
        WindowsVadAttemptOwner? owner;
        lock (_gate) { _closing = true; owner = _owner; if (owner is null) _shutdown.TrySetResult(); }
        owner?.RequestAbort();
    }
    internal async Task<bool> ObserveShutdownAsync(TimeSpan budget, CancellationToken token = default)
    {
        if (budget < TimeSpan.Zero || budget > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(budget));
        try { await _shutdown.Task.WaitAsync(budget, _time, token).ConfigureAwait(false); return true; }
        catch (TimeoutException) { return false; }
        catch (OperationCanceledException) { return false; }
    }
    internal Task RetirementConfirmed => _shutdown.Task;
    // Snapshot the retained attempt's complete retirement, including admission release.
    // Cancelling a consumer's wait never cancels the underlying owner.
    internal Task ObserveCurrentRetirementAsync() { lock (_gate) return _retirementObserver ?? Task.CompletedTask; }
}
