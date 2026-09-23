using System.Diagnostics;
using System.Globalization;

namespace WhisperDesk.Core;

public enum InsertionDispatchMode { UnicodeKeyboardBatch, TargetAddressedEdit, AutomaticEditableField }

public enum InsertionCleanupFailure { StopFailed, RetirementUnconfirmed, TransportRetirementFailed }

public sealed class InsertionCleanupException : Exception
{
    internal InsertionCleanupException(WindowsInsertionAdapter adapter, InsertionCleanupFailure reason,
        string? processFault = null, Exception? inner = null)
        : base("Insertion helper cleanup could not be confirmed.", inner)
    { Adapter = adapter; Reason = reason; ProcessFault = processFault; }
    public WindowsInsertionAdapter Adapter { get; }
    public InsertionCleanupFailure Reason { get; }
    public string? ProcessFault { get; }
}

public sealed class WindowsInsertionSettings
{
    private readonly ushort[] _invocationVirtualKeys;
    public WindowsInsertionSettings(string helperPath, IReadOnlyList<ushort> invocationVirtualKeys,
        InsertionPreviewTargetBinding? previewTarget = null,
        InsertionDispatchMode dispatchMode = InsertionDispatchMode.UnicodeKeyboardBatch,
        ExpectedInsertionTarget? expectedTarget = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(helperPath);
        ArgumentNullException.ThrowIfNull(invocationVirtualKeys);
        if (expectedTarget is not null && dispatchMode is not (InsertionDispatchMode.TargetAddressedEdit or InsertionDispatchMode.AutomaticEditableField))
            throw new ArgumentException("Expected-target capture requires target-addressed insertion.", nameof(expectedTarget));
        ExpectedTarget = expectedTarget;
        if (!Enum.IsDefined(dispatchMode) ||
            (previewTarget is not null && dispatchMode != InsertionDispatchMode.UnicodeKeyboardBatch))
            throw new ArgumentException("Insertion dispatch mode is invalid for this target.", nameof(dispatchMode));
        if (!Path.IsPathFullyQualified(helperPath) || Path.GetFullPath(helperPath).StartsWith(@"\\", StringComparison.Ordinal) ||
            invocationVirtualKeys.Count > 8 || invocationVirtualKeys.Any(key => key is 0 or > 255) || invocationVirtualKeys.Distinct().Count() != invocationVirtualKeys.Count)
            throw new ArgumentException("Insertion host settings are invalid.");
        HelperPath = Path.GetFullPath(helperPath);
        if (previewTarget is not null && !string.Equals(Path.GetFileName(HelperPath),
            "insertion-preview-host.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A preview target requires the dedicated preview helper.");
        PreviewTarget = previewTarget;
        DispatchMode = dispatchMode;
        _invocationVirtualKeys = invocationVirtualKeys.ToArray();
    }
    public string HelperPath { get; }
    public InsertionPreviewTargetBinding? PreviewTarget { get; }
    public InsertionDispatchMode DispatchMode { get; }
    public ExpectedInsertionTarget? ExpectedTarget { get; }
    public IReadOnlyList<ushort> InvocationVirtualKeys => Array.AsReadOnly(_invocationVirtualKeys);
    internal IReadOnlyList<string> LaunchArguments(string pipeName, int parentProcessId) =>
        PreviewTarget is { } target
            ? [pipeName, parentProcessId.ToString(CultureInfo.InvariantCulture), "--preview-target",
                target.ProcessId.ToString(CultureInfo.InvariantCulture), target.CreationFileTime.ToString(CultureInfo.InvariantCulture),
                target.TopWindow.ToString(CultureInfo.InvariantCulture), target.EditWindow.ToString(CultureInfo.InvariantCulture)]
            : [pipeName, parentProcessId.ToString(CultureInfo.InvariantCulture)];
}

/// <summary>One owned, authenticated insertion helper epoch. Faults retire the epoch; it never relaunches.</summary>
public sealed class WindowsInsertionAdapter : IInsertionAdapter, IAsyncDisposable
{
    private readonly WindowsInsertionSettings _settings;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly object _retirementLock = new();
    private PrivateInsertionPipe? _pipe;
    private WindowsOwnedProcess? _host;
    private IInsertionTransport? _transport;
    private Guid _epoch;
    private InsertionCapabilities _capabilities;
    private int _ordinarySlot;
    private int _closed;
    private Task? _retirement;
    private readonly object _ownedWorkLock = new();
    private Task _ownedIo = Task.CompletedTask;
    private Task _ownedControl = Task.CompletedTask;
    private Task _ownedConnection = Task.CompletedTask;
    private bool _ownedWorkClosed;
    private Action? _abortTransport;
    private Func<Task>? _stopOwnedHost;
    private Func<Task<bool>>? _observeRetirementForTest;
    private readonly List<object> _retainedCleanupOwnership = [];
    private InsertionFrame? _mostRecentOrdinary;
    private int _orderlyShutdownAcknowledged;
    internal bool OrderlyShutdownAcknowledged => Volatile.Read(ref _orderlyShutdownAcknowledged) != 0;

    private WindowsInsertionAdapter(WindowsInsertionSettings settings) => _settings = settings;

    internal static WindowsInsertionAdapter CreateForSyntheticOwnedIoTest(IInsertionTransport transport, Action abortTransport, Func<Task> stopOwnedHost, Guid epoch,Task? ownedConnection=null,
        Func<Task<bool>>? observeRetirement = null)
    {
        ArgumentNullException.ThrowIfNull(transport);ArgumentNullException.ThrowIfNull(abortTransport);ArgumentNullException.ThrowIfNull(stopOwnedHost);
        if (epoch == Guid.Empty) throw new ArgumentException("A synthetic helper epoch is required.", nameof(epoch));
        var settings = new WindowsInsertionSettings(Path.GetFullPath(Environment.ProcessPath!), []);
        return new WindowsInsertionAdapter(settings) { _transport = transport, _abortTransport = abortTransport, _stopOwnedHost = stopOwnedHost, _epoch = epoch,
            _capabilities = InsertionCapabilities.ImplementedCandidateMask, _ownedConnection=ownedConnection??Task.CompletedTask,
            _observeRetirementForTest = observeRetirement };
    }

    public static Task<WindowsInsertionAdapter> StartAsync(WindowsInsertionSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var adapter = new WindowsInsertionAdapter(settings);
        return Task.Factory.StartNew(
            () => InitializeOwnedAsync(adapter, cancellationToken),
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default).Unwrap();
    }

    private static async Task<WindowsInsertionAdapter> InitializeOwnedAsync(WindowsInsertionAdapter adapter, CancellationToken cancellationToken)
    {
        try { await adapter.InitializeAsync(cancellationToken).ConfigureAwait(false); return adapter; }
        catch (OperationCanceledException)
        {
            await adapter.BeginRetirementAsync().ConfigureAwait(false);
            throw;
        }
        catch
        {
            await adapter.BeginRetirementAsync().ConfigureAwait(false);
            throw new InsertionProtocolException();
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_settings.HelperPath)) throw new InsertionProtocolException();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        _pipe = PrivateInsertionPipe.Create();
        var connection = _pipe.Stream.WaitForConnectionAsync(deadline.Token);
        OwnConnection(connection);
        _host = WindowsOwnedProcess.Create(new ProcessRequest(_settings.HelperPath,
            _settings.LaunchArguments(_pipe.Name, Environment.ProcessId)));
        var started = await _host.StartAsync(deadline.Token).ConfigureAwait(false);
        if (started.Status != OwnedProcessStartStatus.Started)
        {
            if (started.Status == OwnedProcessStartStatus.Cancelled) throw new OperationCanceledException(deadline.Token);
            throw new InsertionProtocolException();
        }
        await connection.ConfigureAwait(false);
        _pipe.Authenticate(_host.ProcessId);
        _transport = new InsertionWire(_pipe.Stream);
        _abortTransport = _pipe.Dispose;
        _stopOwnedHost = _host.StopAsync;
        var hello = new InsertionFrame(InsertionMessageKind.Hello, Guid.Empty, 0, Guid.NewGuid(), Guid.Empty, 5000,
            InsertionWire.EncodeHelloBody(_settings.InvocationVirtualKeys, _settings.DispatchMode, _settings.ExpectedTarget is not null));
        var helloWrite = StartOwnedIo(() => _transport.WriteAsync(hello, deadline.Token));await helloWrite.ConfigureAwait(false);
        var helloRead = StartOwnedIo(() => _transport.ReadAsync(deadline.Token));var ack = await helloRead.ConfigureAwait(false);
        if (ack.Kind != InsertionMessageKind.HelloAck || ack.OperationId != Guid.Empty || ack.Generation != 0 ||
            ack.RequestId != hello.RequestId || ack.HelperEpoch == Guid.Empty) throw new InsertionProtocolException();
        _epoch = ack.HelperEpoch;
        _capabilities = InsertionWire.DecodeHelloAckCapabilities(ack, _settings.DispatchMode, _settings.ExpectedTarget is not null);
        _ = ObserveUnexpectedExitAsync(_host);
    }

    public Task<CaptureReply> CaptureOriginalAsync(InsertionCall call, CancellationToken ct) =>
        OrdinaryAsync(call, InsertionMessageKind.Capture, InsertionWire.EncodeCaptureBody(_settings.ExpectedTarget), InsertionMessageKind.CaptureReply, 1000,
            InsertionWire.DecodeCaptureReply, identity => new CaptureRefused(identity, InsertionRefusalReason.AdapterUnavailable), ct);

    public Task<ContextReply> ReadContextOnceAsync(InsertionCall call, TargetToken target,
        InsertionPolicySnapshot snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target); ArgumentNullException.ThrowIfNull(snapshot);
        if (target.HelperEpoch != _epoch) return Task.FromResult<ContextReply>(new ContextRefused(Identity(call), InsertionRefusalReason.StaleTarget));
        return OrdinaryAsync(call, InsertionMessageKind.Context, InsertionWire.EncodeContextBody(target.Value, snapshot),
            InsertionMessageKind.ContextReply, 1000, frame =>
            {
                var reply = InsertionWire.DecodeContextReply(frame);
                if (reply is ContextReady ready) snapshot.ValidateSelection(ready.Policy);
                return reply;
            }, identity => new ContextRefused(identity, InsertionRefusalReason.AdapterUnavailable), ct);
    }

    public Task<PrepareReply> PrepareAsync(InsertionCall call, PreparationEvidenceToken target, UnicodeInsertionBatch batch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target); ArgumentNullException.ThrowIfNull(batch);
        if (target.HelperEpoch != _epoch) return Task.FromResult<PrepareReply>(new PrepareRefused(Identity(call), InsertionRefusalReason.StaleTarget));
        return OrdinaryAsync(call, InsertionMessageKind.Prepare, InsertionWire.EncodeTextBody(target.Value, batch.Text), InsertionMessageKind.PrepareReply, 1000,
            InsertionWire.DecodePrepareReply, identity => new PrepareRefused(identity, InsertionRefusalReason.AdapterUnavailable), ct);
    }

    public Task<DispatchReply> DispatchOnceAsync(InsertionCall call, PreparedTargetToken target, UnicodeInsertionBatch batch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target); ArgumentNullException.ThrowIfNull(batch);
        if (target.HelperEpoch != _epoch) return Task.FromResult<DispatchReply>(new NoInputSubmitted(Identity(call), InsertionRefusalReason.StaleTarget));
        return OrdinaryAsync(call, InsertionMessageKind.Dispatch, InsertionWire.EncodeTextBody(target.Value, batch.Text), InsertionMessageKind.DispatchReply, 1000,
            frame => InsertionWire.DecodeDispatchReply(frame, _capabilities), identity => new NoInputSubmitted(identity, InsertionRefusalReason.AdapterUnavailable), ct);
    }

    public Task<ObservationReply> ObserveAsync(InsertionCall call, PreparedTargetToken target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.HelperEpoch != _epoch) return Task.FromResult<ObservationReply>(new ObservationUnconfirmed(Identity(call), InsertionRefusalReason.StaleTarget));
        if (!_capabilities.HasFlag(InsertionCapabilities.ExactSpanObservationV1))
            return Task.FromResult<ObservationReply>(new ObservationUnconfirmed(Identity(call), InsertionRefusalReason.ObservationUnavailable));
        return OrdinaryAsync(call, InsertionMessageKind.Observe, InsertionWire.EncodeTokenBody(target.Value), InsertionMessageKind.ObserveReply, 2000,
            frame => InsertionWire.DecodeObservationReply(frame, _capabilities), identity => new ObservationUnconfirmed(identity, InsertionRefusalReason.AdapterUnavailable), ct);
    }

    private Task<TReply> OrdinaryAsync<TReply>(InsertionCall call, InsertionMessageKind requestKind, byte[] body,
        InsertionMessageKind replyKind, int maximumBudget, Func<InsertionFrame, TReply> decode,
        Func<InsertionReplyIdentity, TReply> unavailable, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (Volatile.Read(ref _closed) != 0 || Interlocked.CompareExchange(ref _ordinarySlot, 1, 0) != 0)
            return Task.FromResult(unavailable(Identity(call)));
        return ExecuteOrdinaryAsync(call, requestKind, body, replyKind, maximumBudget, decode, cancellationToken);
    }

    private async Task<TReply> ExecuteOrdinaryAsync<TReply>(InsertionCall call, InsertionMessageKind requestKind, byte[] body,
        InsertionMessageKind replyKind, int maximumBudget, Func<InsertionFrame, TReply> decode, CancellationToken cancellationToken)
    {
        var request = new InsertionFrame(requestKind, call.OperationId, call.Generation, call.RequestId, _epoch,
            checked((uint)Math.Min(call.RemainingBudgetMilliseconds, maximumBudget)), body);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), cancelled);
        try
        {
            var timeout = Task.Delay(checked((int)request.RemainingBudgetMilliseconds));
            var write = StartOwnedIo(() => WriteSerializedAsync(_transport!, request, CancellationToken.None));
            var writeCompleted = await Task.WhenAny(write, cancelled.Task, timeout).ConfigureAwait(false);
            if (writeCompleted != write)
            {
                Interlocked.Exchange(ref _closed, 1);
                BeginCancelAndRetirement(request);
                if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
                throw new TimeoutException("The insertion helper exceeded its bounded call budget.");
            }
            await write.ConfigureAwait(false);
            _mostRecentOrdinary = request;
            var read = StartOwnedIo(() => _transport!.ReadAsync(CancellationToken.None));
            var completed = await Task.WhenAny(read, cancelled.Task, timeout).ConfigureAwait(false);
            if (completed != read)
            {
                Interlocked.Exchange(ref _closed, 1);
                BeginCancelAndRetirement(request);
                if (cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
                throw new TimeoutException("The insertion helper exceeded its bounded call budget.");
            }
            var reply = await read.ConfigureAwait(false);
            if (reply.Kind != replyKind || reply.OperationId != request.OperationId || reply.Generation != request.Generation ||
                reply.RequestId != request.RequestId || reply.HelperEpoch != _epoch || reply.RemainingBudgetMilliseconds != 0)
                throw new InsertionProtocolException();
            return decode(reply);
        }
        catch (Exception error) when (error is not OperationCanceledException and not TimeoutException)
        {
            Interlocked.Exchange(ref _closed, 1);
            _ = BeginRetirementAsync();
            throw error is InsertionProtocolException ? error : new InsertionProtocolException();
        }
        finally { Volatile.Write(ref _ordinarySlot, 0); }
    }

    private async Task WriteSerializedAsync(IInsertionTransport transport, InsertionFrame frame, CancellationToken cancellationToken)
    {
        await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await transport.WriteAsync(frame, cancellationToken).ConfigureAwait(false); }
        finally { _writer.Release(); }
    }

    private void BeginCancelAndRetirement(InsertionFrame ordinary)
    {
        lock(_ownedWorkLock){if(!_ownedWorkClosed&&_transport is not null)_ownedControl=SendCancelAsync(_transport,ordinary);}_ = ObserveAsync(BeginRetirementAsync());
    }

    private async Task SendCancelAsync(IInsertionTransport transport,InsertionFrame ordinary)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
            var cancel = new InsertionFrame(InsertionMessageKind.Cancel, ordinary.OperationId, ordinary.Generation,
                Guid.NewGuid(), _epoch, 250, InsertionWire.EncodeTokenBody(ordinary.RequestId));
            await WriteSerializedAsync(transport,cancel, deadline.Token).ConfigureAwait(false);
        }
        catch { }
    }

    private void OwnConnection(Task task) { lock (_ownedWorkLock) _ownedConnection = task; }
    private Task StartOwnedIo(Func<Task> start) {lock(_ownedWorkLock){if(_ownedWorkClosed)throw new InsertionProtocolException();return _ownedIo=start();}}
    private Task<T> StartOwnedIo<T>(Func<Task<T>> start) {lock(_ownedWorkLock){if(_ownedWorkClosed)throw new InsertionProtocolException();var task=start();_ownedIo=task;return task;}}

    private InsertionReplyIdentity Identity(InsertionCall call) => new(InsertionCall.CurrentProtocolVersion, call.OperationId, call.Generation, call.RequestId, _epoch);

    private async Task ObserveUnexpectedExitAsync(WindowsOwnedProcess host)
    {
        try { await host.Completion.ConfigureAwait(false); }
        catch { }
        if (ReferenceEquals(_host, host)) await ObserveAsync(BeginRetirementAsync()).ConfigureAwait(false);
    }

    private Task BeginRetirementAsync()
    {
        lock (_retirementLock) return _retirement ??= RetireCoreAsync();
    }

    private async Task RetireCoreAsync()
    {
        Interlocked.Exchange(ref _closed, 1);
        var pipe = _pipe; _pipe = null; var host = _host; _host = null; _transport = null;
        var abort = _abortTransport;_abortTransport = null;var stop = _stopOwnedHost;_stopOwnedHost = null;
        Exception? transportFailure = null;
        try { if(abort is not null)abort();else pipe?.Dispose(); }
        catch (Exception error)
        {
            if (pipe is null) transportFailure = error;
            else { try { pipe.Dispose(); } catch (Exception fallback) { transportFailure = fallback; } }
        }
        Task ownedIo,ownedControl,ownedConnection;lock(_ownedWorkLock){_ownedWorkClosed=true;ownedIo=_ownedIo;ownedControl=_ownedControl;ownedConnection=_ownedConnection;}
        Task ownedStop;
        try { ownedStop=stop is not null?stop():host is not null?host.StopAsync():Task.CompletedTask; }
        catch (Exception error) { ownedStop=Task.FromException(error); }
        // Start the finite observation immediately, but preserve the existing IO
        // drain contract. A timeout never abandons the owner or its stop task.
        var retirement = host is not null ? ObserveHostRetirementAsync(host) : _observeRetirementForTest?.Invoke();
        await ObserveAsync(ownedIo).ConfigureAwait(false);await ObserveAsync(ownedControl).ConfigureAwait(false);await ObserveAsync(ownedConnection).ConfigureAwait(false);
        if (retirement is not null && !await retirement.ConfigureAwait(false))
        {
            RetainCleanupOwnership(host, pipe, ownedStop);
            throw new InsertionCleanupException(this, InsertionCleanupFailure.RetirementUnconfirmed, host?.Fault.ToString());
        }
        if (retirement is null)
        {
            try { await ownedStop.ConfigureAwait(false); }
            catch (Exception error)
            {
                RetainCleanupOwnership(host, pipe, ownedStop);
                throw new InsertionCleanupException(this, InsertionCleanupFailure.StopFailed, inner: error);
            }
        }
        else await ObserveAsync(ownedStop).ConfigureAwait(false); // Native retirement proves cleanup despite an original process fault.
        if (transportFailure is not null)
        {
            RetainCleanupOwnership(host, pipe, ownedStop);
            throw new InsertionCleanupException(this, InsertionCleanupFailure.TransportRetirementFailed, inner: transportFailure);
        }
    }

    private static async Task<bool> ObserveHostRetirementAsync(WindowsOwnedProcess host) =>
        (await host.ObserveRetirementAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false)).Kind == OwnedRetirementObservationKind.Confirmed;

    private void RetainCleanupOwnership(WindowsOwnedProcess? host, PrivateInsertionPipe? pipe, Task stop)
    {
        if (host is not null) _retainedCleanupOwnership.Add(host);
        if (pipe is not null) _retainedCleanupOwnership.Add(pipe);
        _retainedCleanupOwnership.Add(stop);
        _retainedCleanupOwnership.Add(ObserveAsync(stop));
    }

    private static async Task ObserveAsync(Task task) { try { await task.ConfigureAwait(false); } catch { } }

    public ValueTask DisposeAsync()
    {
        return new(DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0 && _transport is not null && _epoch != Guid.Empty &&
            Volatile.Read(ref _ordinarySlot) == 0 && _host is { Completion.IsCompleted: false })
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                var shutdown = new InsertionFrame(InsertionMessageKind.Shutdown, Guid.Empty, 0, Guid.NewGuid(), _epoch, 250, []);
                var shutdownWrite=StartOwnedIo(()=>WriteSerializedAsync(_transport,shutdown, deadline.Token));await shutdownWrite.ConfigureAwait(false);
                var byeRead = StartOwnedIo(()=>_transport.ReadAsync(deadline.Token));var bye = await byeRead.ConfigureAwait(false);
                if (bye.Kind != InsertionMessageKind.Bye || bye.OperationId != Guid.Empty || bye.Generation != 0 ||
                    bye.RequestId != shutdown.RequestId || bye.HelperEpoch != _epoch || bye.RemainingBudgetMilliseconds != 0)
                    throw new InsertionProtocolException();
                Volatile.Write(ref _orderlyShutdownAcknowledged, 1);
            }
            catch { }
        }
        await BeginRetirementAsync().ConfigureAwait(false);
    }
}
