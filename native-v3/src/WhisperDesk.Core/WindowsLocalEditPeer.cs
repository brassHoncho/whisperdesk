using System.Globalization;

namespace WhisperDesk.Core;

internal interface ILocalEditPipePort : IDisposable
{
    string Name { get; }
    Stream Duplex { get; }
    Task WaitForConnectionAsync(CancellationToken cancellationToken);
    void Authenticate(int ownedProcessId);
}

internal interface ILocalEditChildPort
{
    Task<OwnedProcessStartResult> StartAsync(CancellationToken cancellationToken);
    Task<OwnedParentExit> ParentExit { get; }
    Task<OwnedProcessRetirement> RetirementConfirmed { get; }
    void RequestStop();
}

internal sealed class LocalEditWindowsBindings
{
    internal LocalEditWindowsBindings(
        Func<LocalEditDeveloperBuild, ILocalEditRuntimeLease> createRuntimeLease,
        Func<ILocalEditPipePort> createPipe,
        Func<ProcessRequest, string, OwnedProcessOutputMode, ILocalEditChildPort> createChild)
    {
        CreateRuntimeLease = createRuntimeLease ?? throw new ArgumentNullException(nameof(createRuntimeLease));
        CreatePipe = createPipe ?? throw new ArgumentNullException(nameof(createPipe));
        CreateChild = createChild ?? throw new ArgumentNullException(nameof(createChild));
    }

    internal Func<LocalEditDeveloperBuild, ILocalEditRuntimeLease> CreateRuntimeLease { get; }
    internal Func<ILocalEditPipePort> CreatePipe { get; }
    internal Func<ProcessRequest, string, OwnedProcessOutputMode, ILocalEditChildPort> CreateChild { get; }
    internal static LocalEditWindowsBindings Production { get; } = new(
        build => new LocalEditExecutableLease(build),
        OwnedPipePort.Create,
        static (request, directory, outputMode) => OwnedChildPort.Create(request, directory, outputMode));

    private sealed class OwnedPipePort : ILocalEditPipePort
    {
        private readonly OwnedChildPrivatePipe _pipe;
        private OwnedPipePort(OwnedChildPrivatePipe pipe) => _pipe = pipe;
        internal static ILocalEditPipePort Create()
        {
            OwnedChildPrivatePipe? pipe = null;
            try { pipe = OwnedChildPrivatePipe.Create("whisperdesk-edit-"); return new OwnedPipePort(pipe); }
            catch { pipe?.Dispose(); throw; }
        }
        public string Name => _pipe.Name;
        public Stream Duplex => _pipe.Stream;
        public Task WaitForConnectionAsync(CancellationToken cancellationToken) =>
            _pipe.Stream.WaitForConnectionAsync(cancellationToken);
        public void Authenticate(int ownedProcessId) => _pipe.Authenticate(ownedProcessId);
        public void Dispose() => _pipe.Dispose();
    }

    private sealed class OwnedChildPort : ILocalEditChildPort
    {
        private readonly WindowsOwnedProcess _owner;
        private OwnedChildPort(WindowsOwnedProcess owner) => _owner = owner;
        internal static ILocalEditChildPort Create(ProcessRequest request, string directory, OwnedProcessOutputMode outputMode)
        {
            if (outputMode != OwnedProcessOutputMode.DiscardBytes) throw new ArgumentOutOfRangeException(nameof(outputMode));
            return new OwnedChildPort(WindowsOwnedProcess.Create(request, directory, outputMode));
        }
        public Task<OwnedProcessStartResult> StartAsync(CancellationToken cancellationToken) => _owner.StartAsync(cancellationToken);
        public Task<OwnedParentExit> ParentExit => _owner.ParentExit;
        public Task<OwnedProcessRetirement> RetirementConfirmed => _owner.RetirementConfirmed;
        public void RequestStop() => _owner.RequestStop();
    }
}

internal sealed class WindowsLocalEditPeerFactory : ILocalEditPeerFactory
{
    private readonly LocalEditDeveloperBuild _acceptedBuild;
    private readonly LocalEditWindowsBindings _bindings;

    internal WindowsLocalEditPeerFactory(LocalEditDeveloperBuild acceptedBuild)
        : this(acceptedBuild, LocalEditWindowsBindings.Production) { }

    internal WindowsLocalEditPeerFactory(LocalEditDeveloperBuild acceptedBuild, LocalEditWindowsBindings bindings)
    {
        _acceptedBuild = acceptedBuild ?? throw new ArgumentNullException(nameof(acceptedBuild));
        _bindings = bindings ?? throw new ArgumentNullException(nameof(bindings));
    }

    public ILocalEditAttemptOwner CreateOwner(LocalEditAttemptIdentity identity)
    {
        if (!identity.IsValid) throw new ArgumentException("The local edit identity is invalid.", nameof(identity));
        return new WindowsLocalEditAttemptOwner(_acceptedBuild, _bindings, identity);
    }
}

internal sealed class WindowsLocalEditAttemptOwner : ILocalEditAttemptOwner
{
    private readonly object _gate = new();
    private readonly LocalEditDeveloperBuild _build;
    private readonly LocalEditWindowsBindings _bindings;
    private readonly LocalEditAttemptIdentity _identity;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<LocalEditConnection> _open = NewSource<LocalEditConnection>();
    private readonly TaskCompletionSource<LocalEditPeerExit> _exit = NewSource<LocalEditPeerExit>();
    private readonly TaskCompletionSource _retirement = NewSource();
    private bool _openAdmitted;
    private bool _stopLatched;
    private bool _retirementStarted;
    private bool _releaseFailed;
    private ReleaseState _pipeReleaseState;
    private ReleaseState _leaseReleaseState;
    private bool _childStopForwarded;
    private Task? _openingWorker;
    private Task? _connectionTask;
    private Task<OwnedProcessStartResult>? _startTask;
    private Task? _exitObserver;
    private ILocalEditRuntimeLease? _lease;
    private ILocalEditPipePort? _pipe;
    private ILocalEditChildPort? _child;

    internal WindowsLocalEditAttemptOwner(LocalEditDeveloperBuild build, LocalEditWindowsBindings bindings,
        LocalEditAttemptIdentity identity)
    { _build = build; _bindings = bindings; _identity = identity; }

    public Task<LocalEditConnection> OpenAsync()
    {
        lock (_gate)
        {
            if (_openAdmitted || _stopLatched) return _open.Task;
            _openAdmitted = true;
            _openingWorker = Task.Run(OpenWorkerAsync);
            return _open.Task;
        }
    }

    public Task<LocalEditPeerExit> Exit => _exit.Task;
    public Task RetirementConfirmed => _retirement.Task;

    public void RequestRetirement()
    {
        ILocalEditPipePort? pipe;
        ILocalEditChildPort? child;
        var retireImmediately = false;
        lock (_gate)
        {
            if (_stopLatched) return;
            _stopLatched = true;
            if (!_openAdmitted)
            {
                _openAdmitted = true;
                _open.TrySetCanceled();
                _exit.TrySetCanceled();
                retireImmediately = true;
            }
            pipe = _pipe;
            child = _child;
            if (!_retirementStarted) _retirementStarted = true;
        }
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        ClosePipeOnce(pipe);
        RequestChildStopOnce(child);
        if (retireImmediately) _retirement.TrySetResult();
        else _ = Task.Run(RetireAsync);
    }

    private async Task OpenWorkerAsync()
    {
        try
        {
            ThrowIfStopped();
            var lease = _bindings.CreateRuntimeLease(_build) ?? throw new InvalidOperationException();
            PublishLease(lease);
            ThrowIfStopped();
            await lease.VerifyAsync(_stop.Token).ConfigureAwait(false);
            ThrowIfStopped();

            var pipe = _bindings.CreatePipe() ?? throw new InvalidOperationException();
            PublishPipe(pipe);
            ThrowIfStopped();
            var connectionTask = pipe.WaitForConnectionAsync(_stop.Token) ?? throw new InvalidOperationException();
            lock (_gate) _connectionTask = connectionTask;
            ThrowIfStopped();

            var request = new ProcessRequest(_build.ExecutablePath,
            [
                pipe.Name,
                Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                _identity.SessionId.ToString("N"),
                _identity.AttemptId.ToString("N"),
                "1"
            ]);
            var child = _bindings.CreateChild(request, _build.WorkingDirectory,
                OwnedProcessOutputMode.DiscardBytes) ?? throw new InvalidOperationException();
            PublishChild(child);
            ThrowIfStopped();
            var startTask = child.StartAsync(_stop.Token) ?? throw new InvalidOperationException();
            lock (_gate) _startTask = startTask;
            var start = await startTask.ConfigureAwait(false);
            if (start.Status != OwnedProcessStartStatus.Started)
                throw new InvalidOperationException("The local edit child did not start.");
            _exitObserver = ObserveExitAsync(child);
            await connectionTask.ConfigureAwait(false);
            ThrowIfStopped();
            pipe.Authenticate(start.ProcessId);
            ThrowIfStopped();
            _open.TrySetResult(new LocalEditConnection(pipe.Duplex));
        }
        catch (OperationCanceledException) { _open.TrySetCanceled(); SetNeverStartedExit(); }
        catch { _open.TrySetException(new InvalidOperationException("The local edit runtime is unavailable.")); SetNeverStartedExit(); }
    }

    private async Task ObserveExitAsync(ILocalEditChildPort child)
    {
        try
        {
            var actual = await (child.ParentExit ?? throw new InvalidOperationException()).ConfigureAwait(false);
            _exit.TrySetResult(new LocalEditPeerExit(actual.ExitCode));
        }
        catch (OperationCanceledException) { _exit.TrySetCanceled(); }
        catch { _exit.TrySetException(new InvalidOperationException("The local edit child exit is unavailable.")); }
    }

    private async Task RetireAsync()
    {
        Task? opening;
        lock (_gate) opening = _openingWorker;
        if (opening is not null) await ObserveAsync(opening).ConfigureAwait(false);

        ILocalEditChildPort? child;
        ILocalEditPipePort? pipe;
        ILocalEditRuntimeLease? lease;
        Task? exitObserver;
        Task? connectionTask;
        Task? startTask;
        lock (_gate)
        {
            child = _child; pipe = _pipe; lease = _lease; exitObserver = _exitObserver;
            connectionTask = _connectionTask; startTask = _startTask;
        }
        if (connectionTask is not null) await ObserveAsync(connectionTask).ConfigureAwait(false);
        if (startTask is not null) await ObserveAsync(startTask).ConfigureAwait(false);
        if (child is not null)
        {
            RequestChildStopOnce(child);
            try { await (child.RetirementConfirmed ?? throw new InvalidOperationException()).ConfigureAwait(false); }
            catch { MarkReleaseFailed(); }
        }
        if (exitObserver is not null) await ObserveAsync(exitObserver).ConfigureAwait(false);
        var pipeReleased = ClosePipeOnce(pipe);
        var leaseReleased = DisposeLeaseOnce(lease);
        lock (_gate)
        {
            if (pipeReleased && ReferenceEquals(_pipe, pipe)) _pipe = null;
            if (leaseReleased && ReferenceEquals(_lease, lease)) _lease = null;
            if (!_releaseFailed && _pipe is null && _lease is null) _retirement.TrySetResult();
        }
    }

    private void PublishLease(ILocalEditRuntimeLease lease)
    {
        var stopped = false;
        lock (_gate)
        {
            if (_lease is not null) throw new InvalidOperationException();
            _lease = lease;
            stopped = _stopLatched;
        }
        if (stopped) ThrowIfStopped();
    }

    private void PublishPipe(ILocalEditPipePort pipe)
    {
        var stopped = false;
        lock (_gate)
        {
            if (_pipe is not null) throw new InvalidOperationException();
            _pipe = pipe;
            stopped = _stopLatched;
        }
        if (stopped) { ClosePipeOnce(pipe); ThrowIfStopped(); }
    }

    private void PublishChild(ILocalEditChildPort child)
    {
        var stopped = false;
        lock (_gate)
        {
            if (_child is not null) throw new InvalidOperationException();
            _child = child;
            stopped = _stopLatched;
        }
        if (stopped)
        {
            RequestChildStopOnce(child);
            ThrowIfStopped();
        }
    }

    private void SetNeverStartedExit()
    {
        lock (_gate)
        {
            if (_child is null || _startTask is null ||
                (_startTask.IsCompletedSuccessfully && _startTask.Result.Status != OwnedProcessStartStatus.Started))
                _exit.TrySetException(new InvalidOperationException("No local edit child exit exists."));
        }
    }

    internal bool HoldsPipeForTest(ILocalEditPipePort pipe)
    {
        lock (_gate) return ReferenceEquals(_pipe, pipe);
    }

    internal bool HoldsLeaseForTest(ILocalEditRuntimeLease lease)
    {
        lock (_gate) return ReferenceEquals(_lease, lease);
    }

    internal bool PipeReleaseInProgressForTest
    {
        get { lock (_gate) return _pipeReleaseState == ReleaseState.InProgress; }
    }

    private bool ClosePipeOnce(ILocalEditPipePort? pipe)
    {
        if (pipe is null) return true;
        lock (_gate)
        {
            if (_pipeReleaseState == ReleaseState.Succeeded) return true;
            if (_pipeReleaseState is ReleaseState.InProgress or ReleaseState.Failed) return false;
            _pipeReleaseState = ReleaseState.InProgress;
        }
        try
        {
            pipe.Dispose();
            lock (_gate) _pipeReleaseState = ReleaseState.Succeeded;
            return true;
        }
        catch
        {
            lock (_gate)
            {
                _pipeReleaseState = ReleaseState.Failed;
                _releaseFailed = true;
            }
            return false;
        }
    }

    private void RequestChildStopOnce(ILocalEditChildPort? child)
    {
        if (child is null) return;
        lock (_gate)
        {
            if (_childStopForwarded) return;
            _childStopForwarded = true;
        }
        try { child.RequestStop(); }
        catch { MarkReleaseFailed(); }
    }

    private bool DisposeLeaseOnce(ILocalEditRuntimeLease? lease)
    {
        if (lease is null) return true;
        lock (_gate)
        {
            if (_leaseReleaseState == ReleaseState.Succeeded) return true;
            if (_leaseReleaseState is ReleaseState.InProgress or ReleaseState.Failed) return false;
            _leaseReleaseState = ReleaseState.InProgress;
        }
        try
        {
            lease.Dispose();
            lock (_gate) _leaseReleaseState = ReleaseState.Succeeded;
            return true;
        }
        catch
        {
            lock (_gate)
            {
                _leaseReleaseState = ReleaseState.Failed;
                _releaseFailed = true;
            }
            return false;
        }
    }

    private void MarkReleaseFailed() { lock (_gate) _releaseFailed = true; }
    private void ThrowIfStopped() { if (_stop.IsCancellationRequested) throw new OperationCanceledException(_stop.Token); }
    private static async Task ObserveAsync(Task task) { try { await task.ConfigureAwait(false); } catch { } }
    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TaskCompletionSource<T> NewSource<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private enum ReleaseState
    {
        NotStarted,
        InProgress,
        Succeeded,
        Failed
    }
}
