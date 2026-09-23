using System.Text;

namespace WhisperDesk.Core;

internal enum OwnedProcessOutputMode : byte { CaptureDiagnostics = 0, DiscardBytes = 1 }
internal enum OwnedProcessStartStatus : byte { Unspecified = 0, Started = 1, Cancelled = 2, Failed = 3 }
internal enum OwnedRetirementKind : byte { Unspecified = 0, NoChildCreated = 1, CreatedChildTreeExited = 2 }
internal enum OwnedRetirementObservationKind : byte { Unspecified = 0, Confirmed = 1, Unconfirmed = 2 }

internal enum OwnedProcessFault : ushort
{
    None = 0, InvalidRequest = 1, PlatformUnsupported = 2, PipeSetupFailed = 3,
    NullInputFailed = 4, JobSetupFailed = 5, ProcessCreateFailed = 6,
    JobAssignmentFailed = 7, StreamSetupFailed = 8, ResumeFailed = 9,
    UnassignedTerminationFailed = 10, JobTerminationFailed = 11, ParentWaitFailed = 12,
    JobQueryFailed = 13, ExitCodeFailed = 14, DrainReadFailed = 15,
    StreamDisposeFailed = 16, HandleCloseFailed = 17, StartupStorageReleaseFailed = 18
}

internal sealed class OwnedProcessStartResult
{
    private OwnedProcessStartResult(OwnedProcessStartStatus status, int processId, OwnedProcessFault fault)
    { Status = status; ProcessId = processId; Fault = fault; }
    internal OwnedProcessStartStatus Status { get; }
    internal int ProcessId { get; }
    internal OwnedProcessFault Fault { get; }
    internal static OwnedProcessStartResult Started(int processId) => processId > 0
        ? new(OwnedProcessStartStatus.Started, processId, OwnedProcessFault.None)
        : throw new ArgumentOutOfRangeException(nameof(processId));
    internal static OwnedProcessStartResult Cancelled() => new(OwnedProcessStartStatus.Cancelled, 0, OwnedProcessFault.None);
    internal static OwnedProcessStartResult Failed(OwnedProcessFault fault)
    { ValidateFault(fault, false); return new(OwnedProcessStartStatus.Failed, 0, fault); }
    internal static void ValidateFault(OwnedProcessFault fault, bool allowNone = true)
    {
        if ((!allowNone && fault == OwnedProcessFault.None) || fault > OwnedProcessFault.StartupStorageReleaseFailed)
            throw new ArgumentOutOfRangeException(nameof(fault));
    }
    public override string ToString() => $"{nameof(OwnedProcessStartResult)}({Status},{Fault})";
}

internal sealed class OwnedParentExit
{
    internal OwnedParentExit(int exitCode) => ExitCode = exitCode;
    internal int ExitCode { get; }
    public override string ToString() => nameof(OwnedParentExit);
}

internal sealed class OwnedProcessRetirement
{
    private OwnedProcessRetirement(OwnedRetirementKind kind) => Kind = kind;
    internal OwnedRetirementKind Kind { get; }
    internal static OwnedProcessRetirement Create(OwnedRetirementKind kind) =>
        kind is OwnedRetirementKind.NoChildCreated or OwnedRetirementKind.CreatedChildTreeExited
            ? new(kind) : throw new ArgumentOutOfRangeException(nameof(kind));
    public override string ToString() => $"{nameof(OwnedProcessRetirement)}({Kind})";
}

internal sealed class OwnedRetirementObservation
{
    private OwnedRetirementObservation(OwnedRetirementObservationKind kind,
        OwnedProcessRetirement? retirement, OwnedProcessFault fault)
    { Kind = kind; Retirement = retirement; Fault = fault; }
    internal OwnedRetirementObservationKind Kind { get; }
    internal OwnedProcessRetirement? Retirement { get; }
    internal OwnedProcessFault Fault { get; }
    internal static OwnedRetirementObservation Confirmed(OwnedProcessRetirement retirement, OwnedProcessFault fault)
    { ArgumentNullException.ThrowIfNull(retirement); OwnedProcessStartResult.ValidateFault(fault); return new(OwnedRetirementObservationKind.Confirmed, retirement, fault); }
    internal static OwnedRetirementObservation Unconfirmed(OwnedProcessFault fault)
    { OwnedProcessStartResult.ValidateFault(fault); return new(OwnedRetirementObservationKind.Unconfirmed, null, fault); }
    public override string ToString() => $"{nameof(OwnedRetirementObservation)}({Kind},{Fault})";
}

/// <summary>Owns one Windows process tree from inert creation through verified resource retirement.</summary>
internal sealed class WindowsOwnedProcess : IAsyncDisposable
{
    private const int MaxCapturedCharacters = 16 * 1024;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);
    private static readonly TimeSpan DrainGrace = TimeSpan.FromMilliseconds(500);
    private static readonly object ActiveOwnersGate = new();
    private static readonly HashSet<WindowsOwnedProcess> ActiveOwners = [];
    private readonly object _gate = new();
    private readonly object _resourceGate = new();
    private readonly IOwnedProcessResourceQuery _resourceQuery;
    private ResourceSessionCapture? _resourceCapture;
    private Guid? _resourceGeneration;
    private readonly ProcessRequest _request;
    private readonly string? _workingDirectory;
    private readonly OwnedProcessOutputMode _outputMode;
    private readonly IWindowsOwnedProcessNative _native;
    private readonly TimeProvider _timeProvider;
    private OwnerState _state = OwnerState.Created;
    private OwnedProcessFault _fault;
    private bool _stopRequested, _startCancelled, _setupSettled, _childCreated;
    private bool _assignedToJob, _parentSignaled, _jobEmpty, _releaseUncertain;
    private int _processId;
    private int? _exitCode;
    private CancellationTokenSource? _startupCancellation, _drainCancellation;
    private CancellationTokenRegistration _startupRegistration;
    private TaskCompletionSource<OwnedProcessStartResult>? _startSource;
    private TaskCompletionSource<OwnedParentExit>? _parentExitSource;
    private TaskCompletionSource<OwnedProcessRetirement>? _retirementSource;
    private TaskCompletionSource? _stopSignal;
    private Task? _launchTask, _retirementTask, _stopJoinTask;
    private Task<bool>? _parentWaitTask, _jobWaitTask;
    private Task<DrainResult>? _stdoutDrain, _stderrDrain;
    private Task<ProcessResult>? _completionTask;
    private OwnedHandle? _stdoutRead, _stdoutWrite, _stderrRead, _stderrWrite, _stdin, _job, _process, _thread;
    private OwnedStorage? _startupStorage;
    private OwnedStream? _stdoutStream, _stderrStream;

    private WindowsOwnedProcess(ProcessRequest request, string? workingDirectory,
        OwnedProcessOutputMode outputMode, IWindowsOwnedProcessNative native, TimeProvider timeProvider, IOwnedProcessResourceQuery resourceQuery)
    { _request = request; _workingDirectory = workingDirectory; _outputMode = outputMode; _native = native; _timeProvider = timeProvider; _resourceQuery = resourceQuery; _resourceCapture = request.ResourceCapture; _resourceCapture?.MarkUnavailable(native.IsSupported ? "process_not_created" : "platform_unsupported"); }

    internal void BeginResourceSession(ResourceSessionCapture capture)
    {
        lock (_resourceGate)
        {
            if (_resourceGeneration is { } generation && !capture.BindGeneration(generation)) return;
            _resourceCapture = capture;
        }
    }
    internal void SampleResources(ResourceSessionCapture capture, ResourceBoundary boundary)
    {
        lock (_resourceGate)
        {
            if (_resourceGeneration is not { } generation) return;
            if (!ReferenceEquals(_resourceCapture, capture)) return;
            capture.CaptureOwned(boundary, generation, _process is { Closed: false, CloseAttempted: false } ? _process.Value : null, _resourceQuery);
        }
    }
    internal void EndResourceSession(ResourceSessionCapture capture)
    {
        lock (_resourceGate)
        {
            capture.Freeze();
            if (ReferenceEquals(_resourceCapture, capture)) _resourceCapture = null;
        }
    }

    public int ProcessId => Volatile.Read(ref _processId);
    public Task<ProcessResult> Completion { get { lock (_gate) { EnsureTaskSourcesLocked(); return _completionTask ??= CompleteAsync(); } } }
    public Task<OwnedParentExit> ParentExit { get { lock (_gate) { EnsureTaskSourcesLocked(); return _parentExitSource!.Task; } } }
    public Task<OwnedProcessRetirement> RetirementConfirmed { get { lock (_gate) { EnsureTaskSourcesLocked(); return _retirementSource!.Task; } } }
    public OwnedProcessFault Fault { get { lock (_gate) return _fault; } }

    public static WindowsOwnedProcess Create(ProcessRequest request, string? workingDirectory = null,
        OwnedProcessOutputMode outputMode = OwnedProcessOutputMode.CaptureDiagnostics) =>
        Create(request, workingDirectory, outputMode, WindowsOwnedProcessNative.Instance, TimeProvider.System);

    internal static WindowsOwnedProcess Create(ProcessRequest request, string? workingDirectory,
        OwnedProcessOutputMode outputMode, IWindowsOwnedProcessNative native, TimeProvider timeProvider, IOwnedProcessResourceQuery? resourceQuery = null)
    {
        ArgumentNullException.ThrowIfNull(request); ArgumentNullException.ThrowIfNull(native); ArgumentNullException.ThrowIfNull(timeProvider);
        if (outputMode is not (OwnedProcessOutputMode.CaptureDiagnostics or OwnedProcessOutputMode.DiscardBytes))
            throw new ArgumentOutOfRangeException(nameof(outputMode));
        if (request.ExecutablePath is null || request.ExecutablePath.Contains('\0') || workingDirectory?.Contains('\0') == true ||
            request.Arguments is null || request.Arguments.Any(argument => argument is null || argument.Contains('\0')))
            throw new ArgumentException("The process request is invalid.", nameof(request));
        return new(new ProcessRequest(request.ExecutablePath, request.Arguments.ToArray()) { ResourceCapture = request.ResourceCapture }, workingDirectory,
            outputMode, native, timeProvider, resourceQuery ?? WindowsOwnedProcessResourceQuery.Instance);
    }

    public static Task<WindowsOwnedProcess> LaunchAsync(ProcessRequest request,
        string? workingDirectory = null, CancellationToken cancellationToken = default) =>
        LaunchAsync(request, workingDirectory, cancellationToken,
            WindowsOwnedProcessNative.Instance, TimeProvider.System);

    internal static async Task<WindowsOwnedProcess> LaunchAsync(ProcessRequest request,
        string? workingDirectory, CancellationToken cancellationToken,
        IWindowsOwnedProcessNative native, TimeProvider timeProvider)
    {
        var owner = Create(request, workingDirectory, OwnedProcessOutputMode.CaptureDiagnostics,
            native, timeProvider);
        var result = await owner.StartAsync(cancellationToken).ConfigureAwait(false);
        if (result.Status == OwnedProcessStartStatus.Started) return owner;
        owner.RequestStop();
        await owner.RetirementConfirmed.ConfigureAwait(false);
        if (result.Status == OwnedProcessStartStatus.Cancelled)
        { cancellationToken.ThrowIfCancellationRequested(); throw new OperationCanceledException(); }
        throw RuntimeUnavailable();
    }

    public Task<OwnedProcessStartResult> StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            EnsureTaskSourcesLocked();
            if (_launchTask is not null) return _startSource!.Task;
            RootOwner();
            _startupCancellation = new CancellationTokenSource();
            if (_stopRequested || cancellationToken.IsCancellationRequested)
            {
                _stopRequested = _startCancelled = true; _state = OwnerState.Retiring; _setupSettled = true;
                _startSource!.TrySetResult(OwnedProcessStartResult.Cancelled()); _launchTask = Task.CompletedTask;
                _stopSignal!.TrySetResult(); _retirementTask = Task.Run(RetireCoreAsync); return _startSource.Task;
            }
            _state = OwnerState.Starting;
            _startupRegistration = cancellationToken.Register(static state => ((WindowsOwnedProcess)state!).CancelStartup(), this);
            _launchTask = Task.Run(LaunchCoreAsync); _retirementTask = Task.Run(RetireCoreAsync); return _startSource!.Task;
        }
    }

    public void RequestStop()
    {
        CancellationTokenSource? startupCancellation;
        lock (_gate)
        {
            EnsureTaskSourcesLocked();
            if (_state == OwnerState.Retired) return;
            RootOwner();
            _stopRequested = true;
            if (_state is OwnerState.Created or OwnerState.Starting)
            { _startCancelled = true; _startSource!.TrySetResult(OwnedProcessStartResult.Cancelled()); }
            if (_state == OwnerState.Created)
            { _state = OwnerState.Retiring; _setupSettled = true; _launchTask = Task.CompletedTask; _retirementTask = Task.Run(RetireCoreAsync); }
            else if (_state is OwnerState.Starting or OwnerState.Started) _state = OwnerState.Retiring;
            startupCancellation = _startupCancellation; _stopSignal!.TrySetResult();
        }
        try { startupCancellation?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            if (_stopJoinTask is not null) return _stopJoinTask;
            RequestStop(); return _stopJoinTask = StopAndJoinAsync();
        }
    }
    public ValueTask DisposeAsync() => new(StopAsync());

    public async Task<OwnedRetirementObservation> ObserveRetirementAsync(TimeSpan maximumWait,
        CancellationToken observationCancellation = default)
    {
        if (maximumWait < TimeSpan.Zero || maximumWait > TimeSpan.FromSeconds(30)) throw new ArgumentOutOfRangeException(nameof(maximumWait));
        var retirement = RetirementConfirmed;
        if (retirement.IsCompletedSuccessfully) return OwnedRetirementObservation.Confirmed(retirement.Result, Fault);
        if (maximumWait == TimeSpan.Zero || observationCancellation.IsCancellationRequested) return OwnedRetirementObservation.Unconfirmed(Fault);
        try
        {
            var delay = Task.Delay(maximumWait, _timeProvider, observationCancellation);
            var completed = await Task.WhenAny(retirement, delay).ConfigureAwait(false);
            if (completed == retirement) return OwnedRetirementObservation.Confirmed(await retirement.ConfigureAwait(false), Fault);
            try { await delay.ConfigureAwait(false); } catch (OperationCanceledException) { }
            return OwnedRetirementObservation.Unconfirmed(Fault);
        }
        catch (OperationCanceledException) { return OwnedRetirementObservation.Unconfirmed(Fault); }
    }

    public override string ToString() { lock (_gate) return $"{nameof(WindowsOwnedProcess)}({_state},{_fault})"; }

    private void CancelStartup()
    {
        lock (_gate)
        {
            if (_state != OwnerState.Starting) return;
            _stopRequested = _startCancelled = true; _state = OwnerState.Retiring;
            _startSource!.TrySetResult(OwnedProcessStartResult.Cancelled()); _stopSignal!.TrySetResult();
        }
        try { _startupCancellation?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task LaunchCoreAsync()
    {
        try
        {
            if (!_native.IsSupported) throw new SetupFailure(OwnedProcessFault.PlatformUnsupported);
            var stdoutOk = _native.TryCreatePipe(out var stdoutPipe); AttachPipe(stdoutPipe, false);
            if (!stdoutOk || _stdoutRead is null || !_native.TrySetHandleNonInheritable(_stdoutRead.Value))
                throw new SetupFailure(OwnedProcessFault.PipeSetupFailed);
            var stderrOk = _native.TryCreatePipe(out var stderrPipe); AttachPipe(stderrPipe, true);
            if (!stderrOk || _stderrRead is null || !_native.TrySetHandleNonInheritable(_stderrRead.Value))
                throw new SetupFailure(OwnedProcessFault.PipeSetupFailed);
            var nullOk = _native.TryOpenNullInput(out var stdin); _stdin = TrackHandle(stdin);
            if (!nullOk || _stdin is null) throw new SetupFailure(OwnedProcessFault.NullInputFailed);
            var jobOk = _native.TryCreateJob(out var job); _job = TrackHandle(job);
            if (!jobOk || _job is null || !_native.TryConfigureKillOnCloseJob(_job.Value))
                throw new SetupFailure(OwnedProcessFault.JobSetupFailed);
            var storageOk = _native.TryAllocateStartupStorage(_stdin.Value, _stdoutWrite!.Value, _stderrWrite!.Value, out var storage);
            _startupStorage = new(storage);
            if (!storageOk) throw new SetupFailure(OwnedProcessFault.ProcessCreateFailed);
            var created = _native.TryCreateSuspended(_request.ExecutablePath,
                BuildCommandLine(_request.ExecutablePath, _request.Arguments), _workingDirectory,
                _stdin.Value, _stdoutWrite.Value, _stderrWrite.Value, storage, out var process);
            AttachCreatedProcess(process, created);
            if (!created || process.ProcessId <= 0 || _process is null || _thread is null)
                throw new SetupFailure(OwnedProcessFault.ProcessCreateFailed);
            if (ShouldPreventResume()) return;
            if (!_native.TryAssignProcessToJob(_job.Value, _process.Value)) throw new SetupFailure(OwnedProcessFault.JobAssignmentFailed);
            lock (_gate) _assignedToJob = true;
            RequireClose(_stdoutWrite); RequireClose(_stderrWrite); RequireClose(_stdin); RequireStorageRelease();
            try
            {
                _stdoutStream = new(_native.CreateBorrowedReadStream(_stdoutRead!.Value, _outputMode, false));
                _stderrStream = new(_native.CreateBorrowedReadStream(_stderrRead!.Value, _outputMode, true));
            }
            catch { throw new SetupFailure(OwnedProcessFault.StreamSetupFailed); }
            _drainCancellation = new CancellationTokenSource();
            _stdoutDrain = DrainBytesAsync(_stdoutStream.Stream, _drainCancellation.Token);
            _stderrDrain = _outputMode == OwnedProcessOutputMode.DiscardBytes
                ? DrainBytesAsync(_stderrStream.Stream, _drainCancellation.Token)
                : CaptureStandardErrorAsync(_stderrStream.Stream, _drainCancellation.Token);
            if (ShouldPreventResume()) return;
            if (!_native.TryResumeThread(_thread.Value)) throw new SetupFailure(OwnedProcessFault.ResumeFailed);
            RequireClose(_thread);
            CancellationTokenRegistration registration;
            lock (_gate)
            {
                registration = _startupRegistration;
                if (!_startCancelled && !_stopRequested && _fault == OwnedProcessFault.None)
                { _state = OwnerState.Started; _startSource!.TrySetResult(OwnedProcessStartResult.Started(_processId)); }
            }
            registration.Dispose();
        }
        catch (SetupFailure failure) { RecordFaultAndStop(failure.Fault); }
        catch { RecordFaultAndStop(OwnedProcessFault.ProcessCreateFailed); }
        finally
        {
            lock (_gate)
            {
                _setupSettled = true;
                if (!_startSource!.Task.IsCompleted)
                {
                    if (_startCancelled) _startSource.TrySetResult(OwnedProcessStartResult.Cancelled());
                    else
                    {
                        if (_fault == OwnedProcessFault.None) RecordFaultLocked(OwnedProcessFault.ProcessCreateFailed);
                        _startSource.TrySetResult(OwnedProcessStartResult.Failed(_fault));
                    }
                }
            }
        }
        await Task.CompletedTask;
    }

    private async Task RetireCoreAsync()
    {
        await ObserveTaskAsync(_launchTask ?? Task.CompletedTask).ConfigureAwait(false);
        bool setupSettled, childCreated, assigned; Task<bool>? parentWait; Task stopSignal;
        lock (_gate)
        { setupSettled = _setupSettled; childCreated = _childCreated; assigned = _assignedToJob; parentWait = _parentWaitTask; stopSignal = _stopSignal!.Task; }
        if (!setupSettled) { MarkUnconfirmed(OwnedProcessFault.ProcessCreateFailed); return; }
        var treeProven = !childCreated;
        if (childCreated)
        {
            if (assigned)
            {
                if (parentWait is null) { MarkUnconfirmed(OwnedProcessFault.ParentWaitFailed); return; }
                _ = await Task.WhenAny(parentWait, stopSignal).ConfigureAwait(false);
                if (!_native.TryTerminateJob(_job!.Value, 1)) RecordFault(OwnedProcessFault.JobTerminationFailed);
                if (!await parentWait.ConfigureAwait(false)) { MarkUnconfirmed(); return; }
                lock (_gate)
                {
                    _jobWaitTask ??= Task.Run(async () =>
                    {
                        lock (_gate) { }
                        return await ObserveJobEmptyAsync(_job.Value).ConfigureAwait(false);
                    });
                }
                if (!await _jobWaitTask.ConfigureAwait(false)) { MarkUnconfirmed(); return; }
                treeProven = true;
            }
            else
            {
                if (!_native.TryTerminateProcess(_process!.Value, 1)) RecordFault(OwnedProcessFault.UnassignedTerminationFailed);
                if (parentWait is null || !await parentWait.ConfigureAwait(false)) { MarkUnconfirmed(); return; }
                treeProven = true;
            }
        }
        if (!treeProven) { MarkUnconfirmed(); return; }
        await JoinAndDisposeDrainsAsync().ConfigureAwait(false);
        if (_stdoutStream is not null) await StartStreamDisposal(_stdoutStream).ConfigureAwait(false);
        if (_stderrStream is not null) await StartStreamDisposal(_stderrStream).ConfigureAwait(false);
        if (_stdoutStream is null || _stdoutStream.Disposed) CloseTracked(_stdoutRead);
        if (_stderrStream is null || _stderrStream.Disposed) CloseTracked(_stderrRead);
        CloseTracked(_stdoutWrite); CloseTracked(_stderrWrite); CloseTracked(_stdin); CloseTracked(_thread);
        if (_startupStorage is not null && !_startupStorage.Released) ReleaseStorage(_startupStorage);
        if (childCreated && _parentSignaled) CloseTracked(_process);
        if ((assigned && _jobEmpty) || !assigned) CloseTracked(_job);
        if (!AllAcquiredWorkReleased()) { MarkUnconfirmed(); return; }
        try { ReleaseLifecycleBookkeeping(); }
        catch { RecordFault(OwnedProcessFault.HandleCloseFailed); lock (_gate) _releaseUncertain = true; }
        lock (_gate)
        {
            if (_releaseUncertain) { _state = OwnerState.RetirementUnconfirmed; return; }
            _state = OwnerState.Retired;
            lock (ActiveOwnersGate) ActiveOwners.Remove(this);
            _retirementSource!.TrySetResult(OwnedProcessRetirement.Create(childCreated
                ? OwnedRetirementKind.CreatedChildTreeExited : OwnedRetirementKind.NoChildCreated));
        }
    }

    private async Task<bool> WaitForParentAsync(OwnedHandle process)
    {
        while (true)
        {
            var wait = _native.WaitForSingleObject(process.Value, 0);
            if (wait == OwnedNativeWaitResult.Signaled)
            {
                lock (_resourceGate)
                    if (_resourceCapture is { } capture) SampleResources(capture, ResourceBoundary.ExitObserved);
                lock (_gate) _parentSignaled = true;
                if (_native.TryGetExitCode(process.Value, out var exitCode))
                { lock (_gate) { _exitCode = exitCode; _parentExitSource!.TrySetResult(new OwnedParentExit(exitCode)); } }
                else RecordFault(OwnedProcessFault.ExitCodeFailed);
                return true;
            }
            if (wait == OwnedNativeWaitResult.Failed)
            { RecordFaultAndStop(OwnedProcessFault.ParentWaitFailed); return false; }
            await Task.Delay(PollInterval, _timeProvider).ConfigureAwait(false);
        }
    }

    private async Task<bool> ObserveJobEmptyAsync(nint job)
    {
        while (true)
        {
            if (!_native.TryQueryJobActiveProcesses(job, out var active))
            { RecordFault(OwnedProcessFault.JobQueryFailed); return false; }
            if (active == 0) { lock (_gate) _jobEmpty = true; return true; }
            await Task.Delay(PollInterval, _timeProvider).ConfigureAwait(false);
        }
    }

    private async Task JoinAndDisposeDrainsAsync()
    {
        var drains = new[] { _stdoutDrain, _stderrDrain }.Where(task => task is not null).Cast<Task<DrainResult>>().ToArray();
        if (drains.Length == 0) return;
        var all = Task.WhenAll(drains); var grace = Task.Delay(DrainGrace, _timeProvider);
        if (await Task.WhenAny(all, grace).ConfigureAwait(false) != all)
        {
            try { _drainCancellation?.Cancel(); } catch (ObjectDisposedException) { }
            var disposals = new List<Task>(2);
            if (_stdoutStream is not null) disposals.Add(StartStreamDisposal(_stdoutStream));
            if (_stderrStream is not null) disposals.Add(StartStreamDisposal(_stderrStream));
            await ObserveTaskAsync(all).ConfigureAwait(false);
            foreach (var disposal in disposals) await ObserveTaskAsync(disposal).ConfigureAwait(false);
        }
        else await ObserveTaskAsync(all).ConfigureAwait(false);
        foreach (var drain in drains)
            if (drain.IsCompletedSuccessfully && drain.Result.Status != DrainStatus.Clean)
                RecordFault(OwnedProcessFault.DrainReadFailed);
    }

    private Task StartStreamDisposal(OwnedStream owned)
    {
        lock (owned.Gate)
        {
            return owned.DisposeTask ??= Task.Run(async () =>
            {
                lock (owned.Gate) { }
                await DisposeStreamAsync(owned).ConfigureAwait(false);
            });
        }
    }
    private async Task DisposeStreamAsync(OwnedStream owned)
    {
        try { await owned.Stream.DisposeAsync().ConfigureAwait(false); lock (owned.Gate) owned.Disposed = true; }
        catch { RecordFault(OwnedProcessFault.StreamDisposeFailed); lock (_gate) _releaseUncertain = true; }
    }

    private async Task<DrainResult> DrainBytesAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        try { while (await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false) != 0) { } return DrainResult.EmptySuccess; }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return DrainResult.EmptySuccess; }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { return DrainResult.EmptySuccess; }
        catch { RecordFaultAndStop(OwnedProcessFault.DrainReadFailed); return DrainResult.Failed; }
        finally { Array.Clear(buffer); }
    }

    private async Task<DrainResult> CaptureStandardErrorAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, true, 1024, leaveOpen: true);
        var buffer = new char[1024]; var result = new StringBuilder();
        try
        {
            while (true)
            {
                var count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (count == 0) break;
                if (result.Length < MaxCapturedCharacters) result.Append(buffer, 0, Math.Min(count, MaxCapturedCharacters - result.Length));
            }
            return new(DrainStatus.Clean, result.ToString());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { RecordFault(OwnedProcessFault.DrainReadFailed); return new(DrainStatus.Interrupted, string.Empty); }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        { RecordFault(OwnedProcessFault.DrainReadFailed); return new(DrainStatus.Interrupted, string.Empty); }
        catch { RecordFaultAndStop(OwnedProcessFault.DrainReadFailed); return DrainResult.Failed; }
    }

    private async Task<ProcessResult> CompleteAsync()
    {
        var retirement = await RetirementConfirmed.ConfigureAwait(false);
        if (retirement.Kind != OwnedRetirementKind.CreatedChildTreeExited || _exitCode is null || Fault != OwnedProcessFault.None)
            throw RuntimeUnavailable();
        var stderr = _outputMode == OwnedProcessOutputMode.DiscardBytes ? string.Empty
            : _stderrDrain is { IsCompletedSuccessfully: true } ? _stderrDrain.Result.Text : string.Empty;
        return new(_exitCode.Value, stderr);
    }

    private async Task StopAndJoinAsync()
    {
        var retirement = await RetirementConfirmed.ConfigureAwait(false);
        if (retirement.Kind == OwnedRetirementKind.NoChildCreated && Fault == OwnedProcessFault.None) return;
        await Completion.ConfigureAwait(false);
    }

    private void AttachPipe(OwnedPipeHandles pipe, bool standardError)
    {
        var read = TrackHandle(pipe.Read); var write = TrackHandle(pipe.Write);
        if (standardError) { _stderrRead = read; _stderrWrite = write; } else { _stdoutRead = read; _stdoutWrite = write; }
    }

    private void AttachCreatedProcess(OwnedCreatedProcess process, bool created)
    {
        lock (_resourceGate)
        {
            _process = TrackHandle(process.ProcessHandle); _thread = TrackHandle(process.ThreadHandle);
            if (created && process.ProcessId > 0 && _process is not null && _thread is not null)
            {
                _resourceGeneration = Guid.NewGuid();
                if (_resourceCapture is { } capture)
                {
                    capture.BindGeneration(_resourceGeneration.Value);
                    SampleResources(capture, ResourceBoundary.CreatedSuspended);
                }
            }
        }
        if (_process is null) return;
        var processHandle = _process;
        lock (_gate)
        {
            _childCreated = true;
            if (process.ProcessId > 0) _processId = process.ProcessId;
            _parentWaitTask = Task.Run(async () =>
            {
                lock (_gate) { }
                return await WaitForParentAsync(processHandle).ConfigureAwait(false);
            });
        }
    }

    private bool ShouldPreventResume() { lock (_gate) return _stopRequested || _startCancelled || _fault != OwnedProcessFault.None; }
    private void RequireClose(OwnedHandle? handle) { if (!CloseTracked(handle)) throw new SetupFailure(OwnedProcessFault.HandleCloseFailed); }
    private void RequireStorageRelease() { if (_startupStorage is not null && !ReleaseStorage(_startupStorage)) throw new SetupFailure(OwnedProcessFault.StartupStorageReleaseFailed); }
    private bool CloseTracked(OwnedHandle? handle)
    {
        bool success;
        if (ReferenceEquals(handle, _process)) { lock (_resourceGate) success = CloseHandleCore(handle); }
        else success = CloseHandleCore(handle);
        if (success) return true;
        RecordFault(OwnedProcessFault.HandleCloseFailed); lock (_gate) _releaseUncertain = true; return false;
    }
    private bool CloseHandleCore(OwnedHandle? handle)
    {
        if (handle is null || handle.Closed) return true; if (handle.CloseAttempted) return false; handle.CloseAttempted = true;
        if (_native.TryCloseHandle(handle.Value)) { handle.Closed = true; return true; }
        return false;
    }
    private bool ReleaseStorage(OwnedStorage storage)
    {
        if (storage.Released) return true; if (storage.ReleaseAttempted) return false; storage.ReleaseAttempted = true;
        if (_native.TryReleaseStartupStorage(storage.Value)) { storage.Released = true; return true; }
        RecordFault(OwnedProcessFault.StartupStorageReleaseFailed); lock (_gate) _releaseUncertain = true; return false;
    }
    private bool AllAcquiredWorkReleased()
    {
        static bool HandleReleased(OwnedHandle? handle) => handle is null || handle.Closed;
        static bool DrainSettled(Task<DrainResult>? task) => task is null || task.IsCompleted;
        static bool StreamReleased(OwnedStream? stream) => stream is null ||
            (stream.Disposed && stream.DisposeTask is { IsCompleted: true });
        return !_releaseUncertain && _setupSettled && (_launchTask?.IsCompleted ?? true) &&
            (!_childCreated || (_parentSignaled && _parentWaitTask is { IsCompleted: true })) &&
            (!_assignedToJob || (_jobEmpty && _jobWaitTask is { IsCompleted: true })) &&
            DrainSettled(_stdoutDrain) && DrainSettled(_stderrDrain) &&
            StreamReleased(_stdoutStream) && StreamReleased(_stderrStream) &&
            HandleReleased(_stdoutRead) && HandleReleased(_stdoutWrite) &&
            HandleReleased(_stderrRead) && HandleReleased(_stderrWrite) &&
            HandleReleased(_stdin) && HandleReleased(_job) && HandleReleased(_process) &&
            HandleReleased(_thread) && (_startupStorage is null || _startupStorage.Released);
    }
    private static OwnedHandle? TrackHandle(nint handle) => handle == 0 || handle == new nint(-1) ? null : new(handle);
    private void RecordFaultAndStop(OwnedProcessFault fault)
    {
        lock (_gate) { RecordFaultLocked(fault); _stopRequested = true; if (_state != OwnerState.Retired) _state = OwnerState.Retiring; _stopSignal!.TrySetResult(); }
        try { _startupCancellation?.Cancel(); } catch (ObjectDisposedException) { }
    }
    private void RecordFault(OwnedProcessFault fault) { lock (_gate) RecordFaultLocked(fault); }
    private void RecordFaultLocked(OwnedProcessFault fault)
    { OwnedProcessStartResult.ValidateFault(fault, false); if (_fault == OwnedProcessFault.None) _fault = fault; }
    private void MarkUnconfirmed(OwnedProcessFault? fault = null)
    { lock (_gate) { if (fault.HasValue) RecordFaultLocked(fault.Value); _state = OwnerState.RetirementUnconfirmed; } }
    private void EnsureTaskSourcesLocked()
    {
        _startSource ??= NewSource<OwnedProcessStartResult>(); _parentExitSource ??= NewSource<OwnedParentExit>();
        _retirementSource ??= NewSource<OwnedProcessRetirement>(); _stopSignal ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private static TaskCompletionSource<T> NewSource<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void RootOwner() { lock (ActiveOwnersGate) ActiveOwners.Add(this); }
    private void ReleaseLifecycleBookkeeping()
    { _startupRegistration.Dispose(); _startupCancellation?.Dispose(); _drainCancellation?.Dispose(); }
    private static async Task ObserveTaskAsync(Task task) { try { await task.ConfigureAwait(false); } catch { } }

    private static string BuildCommandLine(string executable, IReadOnlyList<string> arguments)
    { var parts = new List<string>(arguments.Count + 1) { Quote(executable) }; parts.AddRange(arguments.Select(Quote)); return string.Join(' ', parts); }
    private static string Quote(string value)
    {
        if (value.Length > 0 && !value.Any(character => char.IsWhiteSpace(character) || character == '"')) return value;
        var output = new StringBuilder("\""); var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { slashes++; continue; }
            if (character == '"') { output.Append('\\', slashes * 2 + 1).Append(character); slashes = 0; continue; }
            output.Append('\\', slashes).Append(character); slashes = 0;
        }
        output.Append('\\', slashes * 2).Append('"'); return output.ToString();
    }
    private static TranscriptionException RuntimeUnavailable() => new(TranscriptionErrorCode.RuntimeMissing,
        "The local transcription runtime could not be started.");

    private enum OwnerState : byte { Created, Starting, Started, Retiring, RetirementUnconfirmed, Retired }
    private sealed class OwnedHandle(nint value) { internal nint Value { get; } = value; internal bool CloseAttempted { get; set; } internal bool Closed { get; set; } }
    private sealed class OwnedStorage(OwnedStartupStorage value) { internal OwnedStartupStorage Value { get; } = value; internal bool ReleaseAttempted { get; set; } internal bool Released { get; set; } }
    private sealed class OwnedStream(Stream stream) { internal object Gate { get; } = new(); internal Stream Stream { get; } = stream; internal Task? DisposeTask { get; set; } internal bool Disposed { get; set; } }
    private sealed class SetupFailure(OwnedProcessFault fault) : Exception { internal OwnedProcessFault Fault { get; } = fault; }
    private enum DrainStatus : byte { Clean = 1, Interrupted = 2, Failed = 3 }
    private readonly record struct DrainResult(DrainStatus Status, string Text)
    {
        internal static DrainResult EmptySuccess { get; } = new(DrainStatus.Clean, string.Empty);
        internal static DrainResult Failed { get; } = new(DrainStatus.Failed, string.Empty);
    }
}
