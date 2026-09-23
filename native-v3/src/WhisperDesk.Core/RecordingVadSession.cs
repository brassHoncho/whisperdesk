namespace WhisperDesk.Core;

/// <summary>
/// Per-recording, logically bounded VAD analysis. Disposal observes this worker only; it does not
/// prove retirement of the application-lifetime client's retained child attempt.
/// A future coordinator may enter this worker while holding its own gate; this worker never calls
/// consumers or awaits while holding its gate, so the lock order remains coordinator then worker.
/// </summary>
internal sealed class RecordingVadSession : IAsyncDisposable
{
    private const int BufferCount = 32;
    private const int BufferSamples = 1280;
    private const int WindowSamples = 512;
    private const long MaximumEndpointLagSamples = 8000;

    private readonly object _gate = new();
    private readonly IsolatedVadClient? _client;
    private readonly Guid _recordingId;
    private readonly RecorderVadOptions _options;
    private readonly Action<RecordingVadEndpointCandidate>? _endpoint;
    private readonly VadEndpointPolicy _policy;
    private readonly Queue<BufferLease> _queue = new(BufferCount);
    private readonly Stack<float[]> _pool = new(BufferCount);
    private readonly float[] _accumulator = new float[WindowSamples];
    private readonly BoundedWakeSignal _available = new();
    private readonly CancellationTokenSource _abort = new();
    private readonly TaskCompletionSource<RecordingVadReadiness> _readiness = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<RecordingVadEvidence> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IsolatedVadSession? _session;
    private CancellationTokenRegistration _externalCancellation;
    private int _started;
    private bool _admissionClosed;
    private bool _cancelled;
    private bool _finalized;
    private bool _modelAccepting;
    private bool _energyCoverageComplete = true;
    private bool _hasPartialTail;
    private long _nextOffset;
    private long _admittedSamples;
    private long _analyzedSamples;
    private long _admissionVersion;
    private double _sumSquares;
    private int _completeWindows;
    private float? _minimumProbability;
    private float? _maximumProbability;
    private float? _latestProbability;
    private long? _endpointCandidateSamplePosition;
    private long? _endpointCandidateAdmissionVersion;
    private RecordingVadDegradation _degradation;
    private RecordingVadTerminalOutcome _terminalOutcome = RecordingVadTerminalOutcome.Running;

    internal RecordingVadSession(
        IsolatedVadClient? client,
        Guid recordingId,
        RecordingOrigin origin,
        RecorderVadOptions options,
        Action<RecordingVadEndpointCandidate>? endpoint = null)
    {
        if (recordingId == Guid.Empty) throw new ArgumentException("A recording identity is required.", nameof(recordingId));
        ArgumentNullException.ThrowIfNull(options);
        _client = client;
        _recordingId = recordingId;
        _options = options;
        _endpoint = endpoint;
        _policy = new VadEndpointPolicy(options, origin);
        _modelAccepting = options.Enabled && client is not null;
        for (var i = 0; i < BufferCount; i++) _pool.Push(new float[BufferSamples]);
    }

    internal Task<RecordingVadReadiness> Readiness => _readiness.Task;
    internal Task<RecordingVadEvidence> Completion => _completion.Task;

    internal void Start(CancellationToken token = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("Recording VAD can only be started once.");
        _externalCancellation = token.Register(static state => ((RecordingVadSession)state!).RequestAbort(), this);
        _ = Task.Factory.StartNew(
            static state => ((RecordingVadSession)state!).RunAsync(),
            this,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default).Unwrap();
    }

    internal bool TryAppend(long originalSampleOffset, ReadOnlySpan<float> samples)
    {
        if (samples.Length is < 1 or > BufferSamples)
        {
            DegradeInvalid(RecordingVadDegradation.InvalidInput);
            return false;
        }

        double sumSquares = 0;
        foreach (var sample in samples)
        {
            if (!float.IsFinite(sample))
            {
                DegradeInvalid(RecordingVadDegradation.InvalidInput);
                return false;
            }
            sumSquares += (double)sample * sample;
        }

        bool wakeReader = false;
        lock (_gate)
        {
            if (_admissionClosed) return false;
            if (originalSampleOffset < 0 || originalSampleOffset != _nextOffset)
            {
                DegradeLocked(RecordingVadDegradation.OffsetDiscontinuity, invalidatesEnergy: true);
                return false;
            }
            if (originalSampleOffset > long.MaxValue - samples.Length || _admittedSamples > long.MaxValue - samples.Length)
            {
                DegradeLocked(RecordingVadDegradation.CounterOverflow, invalidatesEnergy: true);
                return false;
            }

            _nextOffset = originalSampleOffset + samples.Length;
            _admittedSamples += samples.Length;
            _sumSquares += sumSquares;
            AdvanceVersionLocked();

            if (!_modelAccepting) return true;
            if (!_pool.TryPop(out var buffer))
            {
                DegradeLocked(RecordingVadDegradation.QueueExhausted);
                _modelAccepting = false;
                return false;
            }

            samples.CopyTo(buffer);
            wakeReader = _queue.Count == 0;
            _queue.Enqueue(new BufferLease(buffer, samples.Length));
        }

        if (wakeReader) _available.Signal();
        return true;
    }

    internal void CompleteInput()
    {
        lock (_gate)
        {
            if (_admissionClosed) return;
            _admissionClosed = true;
            AdvanceVersionLocked();
        }
        _available.Signal();
    }

    internal void RequestAbort()
    {
        var finalizeWithoutRunner = Interlocked.CompareExchange(ref _started, 1, 0) == 0;
        IsolatedVadSession? session;
        lock (_gate)
        {
            if (_cancelled || _finalized) return;
            _cancelled = true;
            _admissionClosed = true;
            _modelAccepting = false;
            AdvanceVersionLocked();
            DegradeLocked(RecordingVadDegradation.Cancelled);
            session = _session;
        }
        _abort.Cancel();
        _available.Signal();
        session?.RequestAbort();
        if (finalizeWithoutRunner) FinalizeWithoutRunner(RecordingVadReadiness.Cancelled);
    }

    internal RecordingVadEvidence Snapshot()
    {
        lock (_gate) return SnapshotLocked();
    }

    public async ValueTask DisposeAsync()
    {
        RequestAbort();
        await Completion.ConfigureAwait(false);
    }

    private async Task RunAsync()
    {
        try
        {
            if (_cancelled)
            {
                _readiness.TrySetResult(RecordingVadReadiness.Cancelled);
                return;
            }
            if (!_options.Enabled)
            {
                lock (_gate) _modelAccepting = false;
                _readiness.TrySetResult(RecordingVadReadiness.Disabled);
                await WaitForAdmissionCloseAsync().ConfigureAwait(false);
                return;
            }
            if (_client is null)
            {
                lock (_gate)
                {
                    _modelAccepting = false;
                    DegradeLocked(RecordingVadDegradation.BackendUnavailable);
                }
                _readiness.TrySetResult(RecordingVadReadiness.Unavailable);
                await WaitForAdmissionCloseAsync().ConfigureAwait(false);
                return;
            }

            var opened = await _client.TryOpenAsync(_recordingId, _abort.Token).ConfigureAwait(false);
            if (opened.Status != VadClientStatus.Opened || opened.Session is null)
            {
                lock (_gate)
                {
                    _modelAccepting = false;
                    DegradeLocked(opened.Status == VadClientStatus.Cancelled
                        ? RecordingVadDegradation.Cancelled
                        : RecordingVadDegradation.BackendUnavailable | FailureReason(opened.Status));
                    ReturnQueuedLocked();
                }
                _readiness.TrySetResult(opened.Status == VadClientStatus.Cancelled
                    ? RecordingVadReadiness.Cancelled
                    : RecordingVadReadiness.Degraded);
                await WaitForAdmissionCloseAsync().ConfigureAwait(false);
                return;
            }

            bool abortReturnedSession;
            lock (_gate)
            {
                abortReturnedSession = _cancelled;
                if (!abortReturnedSession) _session = opened.Session;
            }
            if (abortReturnedSession)
            {
                opened.Session.RequestAbort();
                _readiness.TrySetResult(RecordingVadReadiness.Cancelled);
                return;
            }

            _readiness.TrySetResult(RecordingVadReadiness.Healthy);
            await ConsumeAsync(opened.Session).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_gate) DegradeLocked(RecordingVadDegradation.Cancelled);
            _readiness.TrySetResult(RecordingVadReadiness.Cancelled);
        }
        catch
        {
            lock (_gate) DegradeLocked(RecordingVadDegradation.ModelFailure);
            _readiness.TrySetResult(RecordingVadReadiness.Degraded);
            _session?.RequestAbort();
        }
        finally
        {
            _externalCancellation.Dispose();
            lock (_gate)
            {
                _modelAccepting = false;
                ReturnQueuedLocked();
                _session = null;
                if (_cancelled) _terminalOutcome = RecordingVadTerminalOutcome.Cancelled;
                else if (!_options.Enabled) _terminalOutcome = RecordingVadTerminalOutcome.Disabled;
                else if (_degradation != RecordingVadDegradation.None) _terminalOutcome = RecordingVadTerminalOutcome.Degraded;
                else _terminalOutcome = RecordingVadTerminalOutcome.Completed;
                _finalized = true;
                _completion.TrySetResult(SnapshotLocked());
            }
            _readiness.TrySetResult(_cancelled ? RecordingVadReadiness.Cancelled : RecordingVadReadiness.Degraded);
        }
    }

    private async Task ConsumeAsync(IsolatedVadSession session)
    {
        var accumulatorCount = 0;
        var modelActive = true;

        while (true)
        {
            BufferLease lease;
            lock (_gate)
            {
                if (_queue.TryDequeue(out lease!)) { }
                else if (_admissionClosed) break;
                else lease = default;
            }
            if (lease.Buffer is null)
            {
                await _available.WaitAsync(_abort.Token).ConfigureAwait(false);
                continue;
            }

            try
            {
                var consumed = 0;
                while (consumed < lease.Count)
                {
                    var take = Math.Min(WindowSamples - accumulatorCount, lease.Count - consumed);
                    lease.Buffer.AsSpan(consumed, take).CopyTo(_accumulator.AsSpan(accumulatorCount));
                    accumulatorCount += take;
                    consumed += take;
                    if (accumulatorCount != WindowSamples) continue;
                    if (modelActive) modelActive = await PredictAsync(session, _accumulator, WindowSamples, completeWindow: true).ConfigureAwait(false);
                    accumulatorCount = 0;
                }
            }
            finally
            {
                lock (_gate) _pool.Push(lease.Buffer);
            }
        }

        if (_cancelled)
        {
            session.RequestAbort();
            return;
        }
        if (accumulatorCount > 0)
        {
            lock (_gate) _hasPartialTail = true;
            if (modelActive)
            {
                Array.Clear(_accumulator, accumulatorCount, WindowSamples - accumulatorCount);
                modelActive = await PredictAsync(session, _accumulator, checked((ushort)accumulatorCount), completeWindow: false).ConfigureAwait(false);
            }
        }
        if (!modelActive)
        {
            session.RequestAbort();
            return;
        }

        var end = await session.EndAsync(_abort.Token).ConfigureAwait(false);
        if (end != VadClientStatus.Succeeded)
        {
            lock (_gate) DegradeLocked(end == VadClientStatus.Cancelled
                ? RecordingVadDegradation.Cancelled
                : RecordingVadDegradation.EndFailure | FailureReason(end));
        }
    }

    private async Task<bool> PredictAsync(IsolatedVadSession session, float[] samples, ushort realSamples, bool completeWindow)
    {
        var prediction = await session.PredictAsync(samples, realSamples, _abort.Token).ConfigureAwait(false);
        if (prediction.Status != VadClientStatus.Succeeded || prediction.Probability is null)
        {
            lock (_gate) DegradeLocked(prediction.Status == VadClientStatus.Cancelled
                ? RecordingVadDegradation.Cancelled
                : RecordingVadDegradation.ModelFailure | FailureReason(prediction.Status));
            return false;
        }

        RecordingVadEndpointCandidate? candidate = null;
        lock (_gate)
        {
            _analyzedSamples += realSamples;
            _latestProbability = prediction.Probability;
            _minimumProbability = _minimumProbability is null
                ? prediction.Probability
                : Math.Min(_minimumProbability.Value, prediction.Probability.Value);
            _maximumProbability = _maximumProbability is null
                ? prediction.Probability
                : Math.Max(_maximumProbability.Value, prediction.Probability.Value);
            if (completeWindow) _completeWindows++;
            if (_admittedSamples - _analyzedSamples > MaximumEndpointLagSamples)
                DegradeLocked(RecordingVadDegradation.LagExceeded);
            var endpointPosition = _policy.Observe(
                prediction.Probability.Value,
                realSamples,
                _analyzedSamples,
                _degradation == RecordingVadDegradation.None);
            if (endpointPosition is not null)
            {
                _endpointCandidateSamplePosition = endpointPosition.Value;
                _endpointCandidateAdmissionVersion = _admissionVersion;
                candidate = new(_recordingId, endpointPosition.Value, _admissionVersion);
            }
        }

        if (candidate is not null && _endpoint is not null)
        {
            try { _endpoint(candidate); }
            catch { }
        }
        return true;
    }

    private async Task WaitForAdmissionCloseAsync()
    {
        while (true)
        {
            lock (_gate) if (_admissionClosed) return;
            await _available.WaitAsync(_abort.Token).ConfigureAwait(false);
        }
    }

    private void DegradeInvalid(RecordingVadDegradation degradation)
    {
        lock (_gate)
        {
            if (_admissionClosed) return;
            DegradeLocked(degradation, invalidatesEnergy: true);
        }
    }

    private void DegradeLocked(RecordingVadDegradation degradation, bool invalidatesEnergy = false)
    {
        _degradation |= degradation;
        if (invalidatesEnergy) _energyCoverageComplete = false;
    }

    private bool AdvanceVersionLocked()
    {
        if (_admissionVersion == long.MaxValue)
        {
            DegradeLocked(RecordingVadDegradation.CounterOverflow);
            return false;
        }
        _admissionVersion++;
        return true;
    }

    private static RecordingVadDegradation FailureReason(VadClientStatus status) => status switch
    {
        VadClientStatus.TimedOut => RecordingVadDegradation.TimedOut,
        VadClientStatus.ProtocolError or VadClientStatus.InvalidInput => RecordingVadDegradation.ProtocolError,
        VadClientStatus.InferenceFailed or VadClientStatus.Busy => RecordingVadDegradation.InferenceFailed,
        _ => RecordingVadDegradation.None
    };

    private void ReturnQueuedLocked()
    {
        while (_queue.TryDequeue(out var lease)) _pool.Push(lease.Buffer);
    }

    private RecordingVadEvidence SnapshotLocked()
    {
        var modelCoverage = _terminalOutcome == RecordingVadTerminalOutcome.Completed &&
            _degradation == RecordingVadDegradation.None && _analyzedSamples == _admittedSamples;
        double? rms = _energyCoverageComplete && _admittedSamples > 0
            ? Math.Sqrt(_sumSquares / _admittedSamples)
            : null;
        return new(
            _recordingId,
            _admissionVersion,
            _admittedSamples,
            _analyzedSamples,
            _energyCoverageComplete,
            modelCoverage,
            _degradation,
            rms,
            _hasPartialTail,
            _policy.SustainedSpeech,
            _completeWindows,
            _minimumProbability,
            _maximumProbability,
            _latestProbability,
            _endpointCandidateSamplePosition,
            _endpointCandidateAdmissionVersion,
            _terminalOutcome);
    }

    private void FinalizeWithoutRunner(RecordingVadReadiness readiness)
    {
        _readiness.TrySetResult(readiness);
        lock (_gate)
        {
            ReturnQueuedLocked();
            _terminalOutcome = RecordingVadTerminalOutcome.Cancelled;
            _finalized = true;
            _completion.TrySetResult(SnapshotLocked());
        }
    }

    internal sealed class BoundedWakeSignal
    {
        private readonly object _gate = new();
        private bool _signaled;
        private TaskCompletionSource? _waiter;

        internal void Signal()
        {
            TaskCompletionSource? waiter = null;
            lock (_gate)
            {
                if (_waiter is not null)
                {
                    waiter = _waiter;
                    _waiter = null;
                }
                else
                {
                    _signaled = true;
                }
            }
            waiter?.TrySetResult();
        }

        internal Task WaitAsync(CancellationToken token)
        {
            lock (_gate)
            {
                if (_signaled)
                {
                    _signaled = false;
                    return Task.CompletedTask;
                }
                if (_waiter is not null) throw new InvalidOperationException("Only one VAD queue reader may wait.");
                var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiter = waiter;
                return WaitCoreAsync(waiter, token);
            }
        }

        private async Task WaitCoreAsync(TaskCompletionSource waiter, CancellationToken token)
        {
            try
            {
                await waiter.Task.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_waiter, waiter)) _waiter = null;
                }
                throw;
            }
        }
    }

    private readonly record struct BufferLease(float[] Buffer, int Count);
}
