using WhisperDesk.Vad.Protocol;

namespace WhisperDesk.Core;

internal sealed class VadCallFailure(VadClientStatus status) : Exception("The isolated VAD operation is unavailable.")
{ internal VadClientStatus Status { get; } = status; }

/// <summary>One attempt owns every late task and partial acquisition until confirmed release.</summary>
internal sealed class WindowsVadAttemptOwner(VadRuntimeDescriptor descriptor, IVadWindowsBindings bindings, TimeProvider time, Guid identity)
{
    private static readonly object RootsGate = new();
    private static readonly HashSet<WindowsVadAttemptOwner> Roots = [];
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _aborted = NewSource();
    private readonly TaskCompletionSource _openingSettled = NewSource();
    private readonly TaskCompletionSource _retired = NewSource();
    private readonly List<Task> _work = [];
    private IVadRuntimeLease? _lease;
    private IVadPipePort? _pipe;
    private IVadChildPort? _child;
    private Task<OwnedProcessRetirement>? _childRetirement;
    private Task? _pipeRelease, _childStop, _cancelWork, _cleanup;
    private bool _started, _terminal, _releaseFailed;
    internal Task RetirementConfirmed => _retired.Task;
    internal bool IsAborted => _aborted.Task.IsCompleted;

    internal async Task<VadOpenResult> OpenAsync(CancellationToken token)
    {
        Task<IsolatedVadSession> opening;
        lock (_gate)
        {
            if (_started) throw new InvalidOperationException();
            _started = true;
            lock (RootsGate) Roots.Add(this);
            opening = RunTracked(async () =>
            {
                try { return await OpenWorkerAsync().ConfigureAwait(false); }
                finally { _openingSettled.TrySetResult(); }
            });
        }
        try { return new(VadClientStatus.Opened, await ObserveAsync(opening, TimeSpan.FromSeconds(5), token).ConfigureAwait(false)); }
        catch (VadCallFailure failure) { RequestAbort(); return new(failure.Status); }
    }

    private async Task<IsolatedVadSession> OpenWorkerAsync()
    {
        CheckActive();
        var lease = bindings.CreateLease(descriptor) ?? throw new IOException();
        lock (_gate) _lease = lease;
        CheckActive();
        await RunTracked(async () => { await lease.VerifyAsync(_stop.Token).ConfigureAwait(false); return true; }).ConfigureAwait(false);
        CheckActive();
        var pipe = bindings.CreatePipe() ?? throw new IOException();
        lock (_gate) { _pipe = pipe; if (IsAborted) ScheduleStopLocked(); }
        CheckActive();
        var connect = RunTracked(async () => { await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false); return true; });
        lease.Recheck(); CheckActive();
        var child = bindings.CreateChild(descriptor, pipe.Name) ?? throw new IOException();
        lock (_gate) { _child = child; if (IsAborted) ScheduleStopLocked(); }
        // Accessors are boundary work too: an uncooperative port cannot hold an admission gate.
        var retirement = child.RetirementConfirmed ?? throw new IOException();
        lock (_gate) _childRetirement = retirement;
        var parentExit = child.ParentExit ?? throw new IOException();
        _ = RunTracked(async () =>
        {
            try
            {
                await Task.WhenAny(parentExit, retirement).ConfigureAwait(false);
                if (!parentExit.IsCompleted && (await retirement.ConfigureAwait(false)).Kind == OwnedRetirementKind.NoChildCreated) return true;
                await parentExit.ConfigureAwait(false);
            }
            catch { }
            // A terminal exchange may still be draining a valid Bye after the parent exits.
            lock (_gate) { if (_terminal) return true; }
            RequestAbort(); return true;
        });
        CheckActive();
        var start = await RunTracked(() => child.StartAsync(_stop.Token)).ConfigureAwait(false);
        if (start.Status != OwnedProcessStartStatus.Started) throw new IOException();
        await connect.ConfigureAwait(false); CheckActive();
        pipe.Authenticate(start.ProcessId); CheckActive();
        var hello = new VadIdentityMessage(VadMessageKind.Hello, 1, Guid.Empty, VadModelIdentity.ModelBytes,
            Convert.FromHexString(VadModelIdentity.Sha256), VadModelIdentity.SampleRate, VadModelIdentity.WindowSamples);
        var ready = await ExchangeAsync(hello, VadMessageKind.Ready).ConfigureAwait(false);
        if (ready is not VadIdentityMessage actual || actual.ModelBytes != VadModelIdentity.ModelBytes ||
            actual.SampleRate != VadModelIdentity.SampleRate || actual.WindowSamples != VadModelIdentity.WindowSamples ||
            !actual.HashSpan.SequenceEqual(Convert.FromHexString(VadModelIdentity.Sha256))) throw new VadProtocolException();
        await ExchangeAsync(new VadSignalMessage(VadMessageKind.Start, 2, identity), VadMessageKind.Started).ConfigureAwait(false);
        CheckActive(); return new IsolatedVadSession(this, identity);
    }

    internal async Task<VadMessage> ExchangeAsync(VadMessage request, VadMessageKind expected)
    {
        CheckActive();
        var pipe = _pipe ?? throw new IOException();
        await VadWireStream.WriteAsync(pipe.Duplex, request, _stop.Token).ConfigureAwait(false);
        var reply = await VadWireStream.ReadAsync(pipe.Duplex, _stop.Token).ConfigureAwait(false);
        CheckActive();
        if (reply is null || reply.RequestId != request.RequestId || reply.SessionId != request.SessionId) throw new VadProtocolException();
        if (reply is VadErrorMessage error) throw new VadCallFailure(error.Code == VadErrorCode.InferenceFailed ? VadClientStatus.InferenceFailed : VadClientStatus.Unavailable);
        if (reply.Kind != expected) throw new VadProtocolException();
        return reply;
    }

    internal Task<T> BeginExchange<T>(Func<Task<T>> body, bool terminal = false)
    {
        lock (_gate)
        {
            if (IsAborted) return Task.FromException<T>(new VadCallFailure(VadClientStatus.Closing));
            if (terminal) _terminal = true;
            return RunTracked(body);
        }
    }

    internal async Task<T> ObserveAsync<T>(Task<T> work, TimeSpan budget, CancellationToken token)
    {
        using var timerStop = new CancellationTokenSource();
        var delay = Task.Delay(budget, time, timerStop.Token);
        var cancelled = NewSource();
        using var registration = token.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), cancelled);
        try
        {
            await Task.WhenAny(work, delay, cancelled.Task, _aborted.Task).ConfigureAwait(false);
            if (token.IsCancellationRequested) throw new VadCallFailure(VadClientStatus.Cancelled);
            if (IsAborted) throw new VadCallFailure(VadClientStatus.Closing);
            if (delay.IsCompletedSuccessfully) throw new VadCallFailure(VadClientStatus.TimedOut);
            return await work.ConfigureAwait(false);
        }
        catch (VadCallFailure) { RequestAbort(); throw; }
        catch (VadProtocolException) { RequestAbort(); throw new VadCallFailure(VadClientStatus.ProtocolError); }
        catch (EndOfStreamException) { RequestAbort(); throw new VadCallFailure(VadClientStatus.ProtocolError); }
        catch { RequestAbort(); throw new VadCallFailure(VadClientStatus.Unavailable); }
        finally
        {
            await timerStop.CancelAsync().ConfigureAwait(false);
            try { await delay.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    internal void RequestAbort()
    {
        lock (_gate)
        {
            _aborted.TrySetResult();
            _cancelWork ??= RunRelease(() => _stop.CancelAsync());
            ScheduleStopLocked();
            _cleanup ??= Task.Run(RetireAsync);
        }
    }
    private void ScheduleStopLocked()
    {
        if (_pipe is { } pipe) _pipeRelease ??= RunRelease(() => { pipe.Dispose(); return Task.CompletedTask; });
        if (_child is { } child) _childStop ??= RunRelease(() => { child.RequestStop(); return Task.CompletedTask; });
    }

    private async Task RetireAsync()
    {
        lock (_gate) { } // Publication barrier; no external action happens under the gate.
        await _openingSettled.Task.ConfigureAwait(false);
        Task[] work;
        lock (_gate) { ScheduleStopLocked(); work = _work.ToArray(); }
        // All future acquisition/exchange admission is closed and opening has settled.
        foreach (var task in work) { try { await task.ConfigureAwait(false); } catch { } }
        if (_child is { } child)
        {
            try { await (_childRetirement ?? throw new IOException()).ConfigureAwait(false); }
            catch { return; } // A faulted retirement promise is not retirement.
            await RunRelease(async () => await child.DisposeAsync().ConfigureAwait(false)).ConfigureAwait(false);
        }
        if (_lease is { } lease) await RunRelease(() => { lease.Dispose(); return Task.CompletedTask; }).ConfigureAwait(false);
        lock (_gate)
        {
            if (_releaseFailed) return;
            _stop.Dispose();
            lock (RootsGate) Roots.Remove(this);
            _retired.TrySetResult();
        }
    }

    private Task RunRelease(Func<Task> release) => RunTracked(async () =>
    {
        try { await release().ConfigureAwait(false); }
        catch { lock (_gate) _releaseFailed = true; }
        return true;
    });
    private Task<T> RunTracked<T>(Func<Task<T>> body)
    {
        lock (_gate)
        {
            var task = Task.Run(async () => { lock (_gate) { } return await body().ConfigureAwait(false); });
            _work.Add(task); return task;
        }
    }
    private void CheckActive() { if (IsAborted) throw new VadCallFailure(VadClientStatus.Closing); }
    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
