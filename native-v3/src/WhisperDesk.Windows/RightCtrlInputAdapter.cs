using WhisperDesk.Core;

namespace WhisperDesk.Windows;

public enum RightCtrlInputStatus
{
    Inert,
    Preparing,
    ObservationOnly,
    Arming,
    Ready,
    PendingEvidence,
    Active,
    Unavailable,
    Stopping,
    CleanupPending,
    Stopped
}

public enum RightCtrlPrepareResult { Prepared, Unavailable }
public enum RightCtrlStopResult { Stopped, CleanupPending }

internal interface IRightCtrlWatchdog : IDisposable
{
    void Start(TimeSpan interval, Action tick);
    void Stop();
    bool Drain(TimeSpan timeout);
}

internal interface IRightCtrlOwnership
{
    bool TryAcquire(object owner);
    void Release(object owner);
}

public sealed class RightCtrlInputAdapter
{
    internal const uint WmControl = 0x8000 + 0x574;
    private const uint WmWtsSessionChange = 0x02B1;
    private const uint WmPowerBroadcast = 0x0218;
    private const int CommandStop = 1;
    private const int CommandFault = 2;
    private const int CommandDeactivate = 4;
    private const int CommandActivate = 8;
    private const int CommandArm = 16;
    private const int CommandEvidence = 32;
    private const int CommandAck = 64;
    private const int CommandCommitSeed = 128;
    private const int CommandPause = 256;
    private static readonly long GestureLimitMilliseconds = checked(
        (long)RightCtrlHoldPolicy.RecommendedMaximumGestureDuration.TotalMilliseconds);
    private static readonly TimeSpan ResponsivenessBudget = TimeSpan.FromSeconds(2);
    private static readonly StaticRightCtrlOwnership ProcessOwnership = new();

    private readonly IRightCtrlNative _native;
    private readonly IRightCtrlWatchdog _watchdog;
    private readonly IHotkeyDispatcher _dispatcher;
    private readonly Func<long> _clock;
    private readonly Func<ExternalHoldAdmissionSnapshot> _admission;
    private readonly Func<RightCtrlHoldReceipt, bool> _deliverPress;
    private readonly Func<RightCtrlHoldReceipt, bool> _deliverEnd;
    private readonly Action<string> _reportError;
    private readonly Action? _statusChanged;
    private readonly IRightCtrlOwnership _ownership;
    private readonly Func<TimeSpan, Task> _timeout;
    private readonly RightCtrlHoldPolicy _policy = new(RightCtrlHoldPolicy.RecommendedMaximumGestureDuration);
    private readonly TaskCompletionSource<RightCtrlPrepareResult> _prepared =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AutoResetEvent _retryWake = new(false);
    private readonly bool[] _down = new bool[KeyOccupancy.SlotCount];
    private readonly uint[] _scan = new uint[KeyOccupancy.SlotCount];
    private readonly bool[] _extended = new bool[KeyOccupancy.SlotCount];
    private Thread? _ownerThread;
    private RightCtrlWindowCallback? _windowCallback;
    private RightCtrlKeyboardCallback? _keyboardCallback;
    private nint _window;
    private nint _desktop;
    private nint _hook;
    private bool _classAcquired;
    private bool _sessionRegistered;
    private bool _watchdogDisposed;
    private bool _exitRequested;
    private int _ownerExited;
    private int _status;
    private int _commands;
    private int _prepareStarted;
    private int _stopRequested;
    private int _admissionRequested;
    // Low bit is pause intent; remaining bits are its revision. Publish atomically.
    private long _pauseState;
    private long _appliedPauseRevision;
    private bool _pauseRearmPending;
    private int _awaitingWitness;
    private int _evidenceConfirmed;
    private int _watchdogWakeOutstanding;
    private int _watchdogRunning;
    private int _drainScheduled;
    private int _pressDelivered;
    private int _pressDeliveryInProgress;
    private int _stickyFault;
    private int _faultReported;
    private int _terminalFault;
    private int _controlWakeOutstanding;
    private int _uiDrains;
    private long _sourceEpoch;
    private long _transitionVersion;
    private long _witnessVersion = -1;
    private long _publicationVersion;
    private long _faultVersion;
    private long _controlPublicationVersion;
    private long _lastWatchdogTime = long.MinValue;
    private RightCtrlHoldReceipt? _receipt;
    private MailboxAck? _ack;
    private SeedCandidate? _seedCandidate;
    private bool _ownsProcessSlot;

    public RightCtrlInputAdapter(IHotkeyDispatcher dispatcher,
        Func<ExternalHoldAdmissionSnapshot> admission,
        Func<RightCtrlHoldReceipt, bool> deliverPress,
        Func<RightCtrlHoldReceipt, bool> deliverEnd,
        Action<string> reportError, Action? statusChanged = null)
        : this(new Win32RightCtrlNative(), new SystemRightCtrlWatchdog(), dispatcher,
            () => Environment.TickCount64, admission, deliverPress, deliverEnd, reportError,
            ProcessOwnership, Task.Delay, statusChanged)
    {
    }

    internal RightCtrlInputAdapter(IRightCtrlNative native, IRightCtrlWatchdog watchdog,
        IHotkeyDispatcher dispatcher, Func<long> clock, Func<ExternalHoldAdmissionSnapshot> admission,
        Func<RightCtrlHoldReceipt, bool> deliverPress, Func<RightCtrlHoldReceipt, bool> deliverEnd,
        Action<string> reportError, IRightCtrlOwnership ownership, Func<TimeSpan, Task> timeout,
        Action? statusChanged = null)
    {
        _native = native ?? throw new ArgumentNullException(nameof(native));
        _watchdog = watchdog ?? throw new ArgumentNullException(nameof(watchdog));
        _statusChanged = statusChanged;
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _admission = admission ?? throw new ArgumentNullException(nameof(admission));
        _deliverPress = deliverPress ?? throw new ArgumentNullException(nameof(deliverPress));
        _deliverEnd = deliverEnd ?? throw new ArgumentNullException(nameof(deliverEnd));
        _reportError = reportError ?? throw new ArgumentNullException(nameof(reportError));
        _ownership = ownership ?? throw new ArgumentNullException(nameof(ownership));
        _timeout = timeout ?? throw new ArgumentNullException(nameof(timeout));
        _ownsProcessSlot = ownership.TryAcquire(this);
        SetStatus(_ownsProcessSlot ? RightCtrlInputStatus.Inert : RightCtrlInputStatus.Unavailable);
        if (!_ownsProcessSlot)
        {
            _watchdog.Dispose();
            _watchdogDisposed = true;
            _completion.TrySetResult();
        }
    }

    public RightCtrlInputStatus Status => (RightCtrlInputStatus)Volatile.Read(ref _status);
    public Task Completion => _completion.Task;
    internal long SourceEpoch => Volatile.Read(ref _sourceEpoch);
    internal bool HasRetainedReceipt => Volatile.Read(ref _receipt) is not null;
    internal RightCtrlHoldReceipt? CurrentReceipt => Volatile.Read(ref _receipt);
    internal bool CallbackRootsRetained => _windowCallback is not null || _keyboardCallback is not null;

    public async Task<RightCtrlPrepareResult> PrepareAsync()
    {
        if (!_ownsProcessSlot) return RightCtrlPrepareResult.Unavailable;
        if (Interlocked.CompareExchange(ref _prepareStarted, 1, 0) == 0)
        {
            SetStatus(RightCtrlInputStatus.Preparing);
            _windowCallback = WindowProcedure;
            _keyboardCallback = KeyboardProcedure;
            _ownerThread = new Thread(OwnerMain) { IsBackground = true, Name = "WhisperDesk Right Ctrl input" };
            _ownerThread.Start();
            ThreadPool.QueueUserWorkItem(static state => ((RightCtrlInputAdapter)state!).CompleteAfterOwnerExit(), this);
        }

        var completed = await Task.WhenAny(_prepared.Task, _timeout(ResponsivenessBudget)).ConfigureAwait(false);
        if (completed == _prepared.Task) return await _prepared.Task.ConfigureAwait(false);
        Volatile.Write(ref _stopRequested, 1);
        Volatile.Write(ref _admissionRequested, 0);
        _prepared.TrySetResult(RightCtrlPrepareResult.Unavailable);
        Revoke(RightCtrlCancelReason.Lifecycle);
        SetStatus(RightCtrlInputStatus.CleanupPending);
        Signal(CommandStop);
        return RightCtrlPrepareResult.Unavailable;
    }

    public void Activate()
    {
        if (!_ownsProcessSlot || Completion.IsCompleted) return;
        Volatile.Write(ref _admissionRequested, 1);
        Signal(CommandActivate);
    }

    public void Deactivate()
    {
        Volatile.Write(ref _admissionRequested, 0);
        Revoke(RightCtrlCancelReason.Disabled);
        Signal(CommandDeactivate);
    }

    // Reversible start admission, not revocation of an already delivered hold.
    public void SetStartsPaused(bool paused)
    {
        if (Completion.IsCompleted || Volatile.Read(ref _stopRequested) != 0) return;
        while (true)
        {
            var previous = Volatile.Read(ref _pauseState);
            if ((previous & 1) == (paused ? 1 : 0)) return;
            var next = unchecked(((previous & ~1L) + 2) | (paused ? 1L : 0L));
            if (Interlocked.CompareExchange(ref _pauseState, next, previous) == previous) break;
        }
        if (Volatile.Read(ref _prepareStarted) != 0) Signal(CommandPause);
    }

    private bool StartsPauseSettled
    {
        get
        {
            var state = Volatile.Read(ref _pauseState);
            return (state & 1) == 0 && state == Volatile.Read(ref _appliedPauseRevision) &&
                !Volatile.Read(ref _pauseRearmPending);
        }
    }

    public async Task<RightCtrlStopResult> StopAsync()
    {
        if (!_ownsProcessSlot || Completion.IsCompleted) return RightCtrlStopResult.Stopped;
        Volatile.Write(ref _stopRequested, 1);
        Volatile.Write(ref _admissionRequested, 0);
        Revoke(RightCtrlCancelReason.Lifecycle);
        SetStatus(RightCtrlInputStatus.Stopping);
        _watchdog.Stop();
        if (Volatile.Read(ref _prepareStarted) == 0)
        {
            if (!_watchdogDisposed)
            {
                _watchdog.Dispose();
                _watchdogDisposed = true;
            }
            _windowCallback = null;
            _keyboardCallback = null;
            SetStatus(RightCtrlInputStatus.Stopped);
            ReleaseOwnership();
            _completion.TrySetResult();
            return RightCtrlStopResult.Stopped;
        }
        Signal(CommandStop);
        var completed = await Task.WhenAny(Completion, _timeout(ResponsivenessBudget)).ConfigureAwait(false);
        if (completed == Completion)
        {
            await Completion.ConfigureAwait(false);
            return RightCtrlStopResult.Stopped;
        }
        SetStatus(RightCtrlInputStatus.CleanupPending);
        return RightCtrlStopResult.CleanupPending;
    }

    public void DrainOnUiThread()
    {
        Interlocked.Increment(ref _uiDrains);
        try { DrainCore(); }
        finally
        {
            Interlocked.Decrement(ref _uiDrains);
            if (Volatile.Read(ref _stopRequested) != 0) Signal(CommandStop);
        }
    }

    private void DrainCore()
    {
        Interlocked.Exchange(ref _drainScheduled, 0);
        var observedVersion = Volatile.Read(ref _publicationVersion);
        var receipt = Volatile.Read(ref _receipt);
        if (Interlocked.CompareExchange(ref _stickyFault, 0, 0) != 0 &&
            Interlocked.Exchange(ref _faultReported, 1) == 0)
        {
            try { _reportError("Right Ctrl input became unavailable and was revoked safely."); }
            catch { }
        }

        if (receipt is not null)
        {
            if (!receipt.IsActive)
            {
                try { _ = _deliverEnd(receipt); }
                catch { SetStickyFault(receipt, RightCtrlCancelReason.Lifecycle); }
                if (receipt.IsEndConsumed)
                {
                    var version = Volatile.Read(ref _publicationVersion);
                    Volatile.Write(ref _ack, new(receipt, receipt.Epoch, receipt.Sequence, version));
                    Signal(CommandAck);
                }
            }
            else if (Volatile.Read(ref _evidenceConfirmed) != 0 && Volatile.Read(ref _pressDelivered) == 0 &&
                Volatile.Read(ref _stickyFault) == 0 && Status == RightCtrlInputStatus.PendingEvidence &&
                StartsPauseSettled && AdmissionStillMatches(receipt) &&
                Interlocked.CompareExchange(ref _pressDeliveryInProgress, 1, 0) == 0)
            {
                try
                {
                    var delivered = false;
                    try { delivered = _deliverPress(receipt); }
                    catch { }
                    if (delivered && receipt.IsActive && ReferenceEquals(Volatile.Read(ref _receipt), receipt) &&
                        receipt.Epoch == SourceEpoch && Volatile.Read(ref _admissionRequested) != 0 &&
                        Volatile.Read(ref _stickyFault) == 0)
                    {
                        Volatile.Write(ref _pressDelivered, 1);
                        Interlocked.Increment(ref _publicationVersion);
                        SetStatus(RightCtrlInputStatus.Active);
                    }
                    else if (receipt.IsActive)
                    {
                        SetStickyFault(receipt, RightCtrlCancelReason.Lifecycle);
                    }
                    else TryScheduleDrain();
                }
                finally { Volatile.Write(ref _pressDeliveryInProgress, 0); }
            }
        }

        if (observedVersion != Volatile.Read(ref _publicationVersion)) TryScheduleDrain();
    }

    internal void RetryCleanup()
    {
        if (_ownsProcessSlot && !Completion.IsCompleted) Signal(CommandStop);
    }

    private void OwnerMain()
    {
        try
        {
            if (!SetupOwner())
            {
                while (!NativeCleanupComplete() || !_watchdogDisposed)
                {
                    SetStatus(RightCtrlInputStatus.CleanupPending);
                    _retryWake.WaitOne();
                    if (CleanupOwned()) break;
                }
                return;
            }
            while (!_exitRequested)
            {
                if (_window == 0)
                {
                    _retryWake.WaitOne();
                    ProcessCommands();
                    continue;
                }
                var result = _native.GetMessage(out var message);
                if (result > 0) _native.DispatchMessage(message);
                else if (result == 0)
                {
                    Volatile.Write(ref _terminalFault, 1);
                    Volatile.Write(ref _stopRequested, 1);
                    SetStatus(RightCtrlInputStatus.Unavailable);
                    if (ProgressTerminalCleanup()) break;
                }
                else
                {
                    Volatile.Write(ref _terminalFault, 1);
                    Volatile.Write(ref _stopRequested, 1);
                    SetStickyFault(Volatile.Read(ref _receipt), RightCtrlCancelReason.EvidenceLost);
                    SetStatus(RightCtrlInputStatus.Unavailable);
                    if (ProgressTerminalCleanup()) break;
                }
            }
        }
        catch
        {
            Volatile.Write(ref _terminalFault, 1);
            Volatile.Write(ref _stopRequested, 1);
            SetStickyFault(Volatile.Read(ref _receipt), RightCtrlCancelReason.EvidenceLost);
            SetStatus(RightCtrlInputStatus.Unavailable);
            while (!ProgressTerminalCleanup())
            {
                SetStatus(RightCtrlInputStatus.CleanupPending);
                _retryWake.WaitOne();
            }
        }
        finally
        {
            Volatile.Write(ref _ownerExited, 1);
        }
    }

    private void CompleteAfterOwnerExit()
    {
        _ownerThread!.Join();
        if (!NativeCleanupComplete() || !_watchdogDisposed)
        {
            SetStatus(RightCtrlInputStatus.CleanupPending);
            return;
        }
        _windowCallback = null;
        _keyboardCallback = null;
        SetStatus(Volatile.Read(ref _terminalFault) != 0
            ? RightCtrlInputStatus.Unavailable
            : RightCtrlInputStatus.Stopped);
        ReleaseOwnership();
        _completion.TrySetResult();
    }

    private bool SetupOwner()
    {
        _classAcquired = true;
        var window = _native.CreateHiddenWindow(_windowCallback!);
        if (!window.Succeeded || window.Value == 0) return FailSetup();
        _window = window.Value;
        if (Volatile.Read(ref _stopRequested) != 0) return FailSetup();
        var session = _native.RegisterSessionNotifications(_window);
        if (!session.Succeeded) return FailSetup();
        _sessionRegistered = true;
        if (Volatile.Read(ref _stopRequested) != 0) return FailSetup();
        var desktop = _native.GetOwnerDesktop();
        if (!desktop.Succeeded || desktop.Value == 0 || _native.IsInputDesktop(desktop.Value) != NativeTriState.Yes)
            return FailSetup();
        _desktop = desktop.Value;
        if (Volatile.Read(ref _stopRequested) != 0) return FailSetup();
        var hook = _native.InstallKeyboardHook(_keyboardCallback!);
        if (!hook.Succeeded || hook.Value == 0) return FailSetup();
        _hook = hook.Value;
        if (Volatile.Read(ref _stopRequested) != 0) return FailSetup();
        SetStatus(RightCtrlInputStatus.ObservationOnly);
        _prepared.TrySetResult(RightCtrlPrepareResult.Prepared);
        if (Volatile.Read(ref _commands) != 0) ProcessCommands();
        return true;
    }

    private bool FailSetup()
    {
        if (Volatile.Read(ref _stopRequested) == 0) Volatile.Write(ref _terminalFault, 1);
        SetStatus(RightCtrlInputStatus.Unavailable);
        Revoke(RightCtrlCancelReason.Lifecycle);
        _prepared.TrySetResult(RightCtrlPrepareResult.Unavailable);
        _watchdog.Stop();
        if (CleanupOwned()) _native.PostQuit();
        return false;
    }

    private nint WindowProcedure(nint hwnd, uint message, nint wParam, nint lParam)
    {
        try
        {
            if (message == WmControl)
            {
                var observedVersion = Volatile.Read(ref _controlPublicationVersion);
                Volatile.Write(ref _controlWakeOutstanding, 0);
                ProcessCommands();
                if (observedVersion != Volatile.Read(ref _controlPublicationVersion) &&
                    Volatile.Read(ref _commands) != 0) EnsureControlWake();
                return 0;
            }
            if (message == WmWtsSessionChange)
            {
                ProcessSessionBoundary(unchecked((int)wParam));
                return 0;
            }
            if (message == WmPowerBroadcast)
            {
                ProcessPowerBoundary(unchecked((int)wParam));
                return 0;
            }
            return _native.DefWindowProcedure(hwnd, message, wParam, lParam);
        }
        catch
        {
            SetStickyFault(Volatile.Read(ref _receipt), RightCtrlCancelReason.EvidenceLost);
            Signal(CommandFault);
            return 0;
        }
    }

    private nint KeyboardProcedure(int code, nint wParam, nint lParam)
    {
        if (code < 0) return Forward(code, wParam, lParam);
        try
        {
            var input = _native.ReadKeyboardEvent(lParam);
            if (!TryNormalize(input, unchecked((uint)(long)wParam), out var transition))
            {
                LoseEvidence();
            }
            else
            {
                HandleTransition(transition);
            }
        }
        catch
        {
            LoseEvidence();
        }
        return Forward(code, wParam, lParam);
    }

    private nint Forward(int code, nint wParam, nint lParam)
    {
        try { return _native.CallNext(code, wParam, lParam); }
        catch
        {
            SetStickyFault(Volatile.Read(ref _receipt), RightCtrlCancelReason.EvidenceLost);
            SetStatus(RightCtrlInputStatus.Unavailable);
            return 0;
        }
    }

    private void HandleTransition(RightCtrlKeyTransition transition)
    {
        var version = Interlocked.Increment(ref _transitionVersion);
        if (Volatile.Read(ref _awaitingWitness) != 0 && transition.Identity == RightCtrlKeyIdentity.Selected &&
            transition.Direction == RightCtrlKeyDirection.Up && !transition.IsInjected)
        {
            Volatile.Write(ref _witnessVersion, version);
            Signal(CommandArm);
            return;
        }

        if (Status is RightCtrlInputStatus.ObservationOnly or RightCtrlInputStatus.Arming or RightCtrlInputStatus.Unavailable)
            return;
        var admission = _admission();
        var canStart = StartsPauseSettled && Volatile.Read(ref _admissionRequested) != 0 && Status == RightCtrlInputStatus.Ready &&
            Volatile.Read(ref _receipt) is null && admission.CanStart;
        var effect = _policy.Observe(transition with { SourceEpoch = SourceEpoch }, _clock(), admission.Generation, canStart);
        PublishEffect(effect);
        if (_policy.State == RightCtrlHoldState.Ready && Volatile.Read(ref _receipt) is null)
            SetStatus(RightCtrlInputStatus.Ready);
    }

    private void ProcessCommands()
    {
        Volatile.Write(ref _watchdogWakeOutstanding, 0);
        var commands = Interlocked.Exchange(ref _commands, 0);
        var stopping = Volatile.Read(ref _stopRequested) != 0 || (commands & CommandStop) != 0;
        if ((commands & CommandFault) != 0) SetStatus(RightCtrlInputStatus.Unavailable);
        if (stopping)
        {
            if ((commands & CommandAck) != 0) ApplyAck();
            _ = ProgressTerminalCleanup();
            return;
        }
        if ((commands & CommandDeactivate) != 0)
        {
            Volatile.Write(ref _awaitingWitness, 0);
            _policy.Cancel(RightCtrlCancelReason.Disabled);
            SetStatus(RightCtrlInputStatus.ObservationOnly);
        }
        if ((commands & CommandActivate) != 0) BeginArming();
        ReconcileStartsPause();
        if ((commands & CommandArm) != 0) TryPrepareSeed();
        if ((commands & CommandCommitSeed) != 0) CommitSeed();
        if ((commands & CommandEvidence) != 0) ConfirmPendingEvidence();
        if ((commands & CommandAck) != 0) ApplyAck();
    }

    private void ReconcileStartsPause()
    {
        var revision = Volatile.Read(ref _pauseState);
        if (revision != Volatile.Read(ref _appliedPauseRevision))
        {
            _pauseRearmPending = true;
            Volatile.Write(ref _appliedPauseRevision, revision);
        }
        if (!_pauseRearmPending || Volatile.Read(ref _stopRequested) != 0 ||
            Volatile.Read(ref _stickyFault) != 0 || Volatile.Read(ref _terminalFault) != 0) return;
        if (Volatile.Read(ref _receipt) is { } receipt)
        {
            if (Volatile.Read(ref _pressDelivered) == 0 && Volatile.Read(ref _pressDeliveryInProgress) == 0)
            {
                PublishEffect(_policy.Cancel(RightCtrlCancelReason.Disabled));
                Revoke(RightCtrlCancelReason.Disabled);
            }
            return; // Keep the epoch until the exact receipt has been acknowledged.
        }
        Volatile.Write(ref _awaitingWitness, 0);
        Volatile.Write(ref _seedCandidate, null);
        if ((Volatile.Read(ref _pauseState) & 1) != 0)
        {
            SetStatus(RightCtrlInputStatus.ObservationOnly);
            return;
        }
        _pauseRearmPending = false;
        BeginArming();
    }

    private void BeginArming()
    {
        if (!StartsPauseSettled || Volatile.Read(ref _receipt) is not null ||
            Volatile.Read(ref _admissionRequested) == 0 || _hook == 0) return;
        var epoch = Interlocked.Increment(ref _sourceEpoch);
        _policy.Reset(epoch, new KeyOccupancy());
        Volatile.Write(ref _witnessVersion, -1);
        Volatile.Write(ref _awaitingWitness, 1);
        Volatile.Write(ref _seedCandidate, null);
        SetStatus(RightCtrlInputStatus.Arming);
    }

    private void TryPrepareSeed()
    {
        var witnessVersion = Volatile.Read(ref _witnessVersion);
        var epoch = SourceEpoch;
        if (!StartsPauseSettled || Volatile.Read(ref _admissionRequested) == 0 || Volatile.Read(ref _awaitingWitness) == 0 ||
            witnessVersion < 0 || witnessVersion != Volatile.Read(ref _transitionVersion) ||
            _native.IsInputDesktop(_desktop) != NativeTriState.Yes || Array.Exists(_down, static down => down))
        {
            RejectArmAttempt();
            return;
        }
        var first = _native.SampleInitialKeyboard();
        var second = _native.SampleInitialKeyboard();
        if (!first.Succeeded || !second.Succeeded || !SameSample(first.Occupancy, second.Occupancy) ||
            HasAnyDown(first.Occupancy) || _native.IsInputDesktop(_desktop) != NativeTriState.Yes ||
            epoch != SourceEpoch || witnessVersion != Volatile.Read(ref _transitionVersion))
        {
            RejectArmAttempt();
            return;
        }
        Volatile.Write(ref _seedCandidate, new(epoch, witnessVersion, first.Occupancy,
            Volatile.Read(ref _faultVersion)));
        Signal(CommandCommitSeed);
    }

    private void CommitSeed()
    {
        var candidate = Volatile.Read(ref _seedCandidate);
        if (!StartsPauseSettled || candidate is null || candidate.Epoch != SourceEpoch ||
            candidate.TransitionVersion != Volatile.Read(ref _transitionVersion) ||
            candidate.FaultVersion != Volatile.Read(ref _faultVersion) ||
            Volatile.Read(ref _admissionRequested) == 0 || Volatile.Read(ref _awaitingWitness) == 0 ||
            _native.IsInputDesktop(_desktop) != NativeTriState.Yes || Array.Exists(_down, static down => down) ||
            Volatile.Read(ref _receipt) is not null || Volatile.Read(ref _terminalFault) != 0)
        {
            RejectArmAttempt();
            return;
        }
        if (!TryClearRecoverableFault(candidate.FaultVersion))
        {
            RejectArmAttempt();
            return;
        }
        _policy.Reset(candidate.Epoch, candidate.Occupancy);
        var replay = new RightCtrlKeyTransition(candidate.Epoch, 0xA3, RightCtrlKeyDirection.Up, RightCtrlKeyIdentity.Selected);
        var effect = _policy.Observe(replay, _clock(), 0, false);
        PublishEffect(effect);
        Volatile.Write(ref _awaitingWitness, 0);
        Volatile.Write(ref _witnessVersion, -1);
        Volatile.Write(ref _seedCandidate, null);
        SetStatus(_policy.State == RightCtrlHoldState.Ready ? RightCtrlInputStatus.Ready : RightCtrlInputStatus.Unavailable);
        if (candidate.FaultVersion != Volatile.Read(ref _faultVersion) || Volatile.Read(ref _stickyFault) != 0)
            SetStatus(RightCtrlInputStatus.Unavailable);
    }

    private void ConfirmPendingEvidence()
    {
        var receipt = Volatile.Read(ref _receipt);
        if (receipt is null || !receipt.IsActive || _policy.State != RightCtrlHoldState.Held ||
            !ReferenceEquals(_policy.LatestReceipt, receipt) || receipt.Epoch != SourceEpoch || !OnlySelectedIsDown())
        {
            if (receipt is not null && receipt.IsActive) SetStickyFault(receipt, RightCtrlCancelReason.EvidenceLost);
            return;
        }
        if (Volatile.Read(ref _pressDeliveryInProgress) != 0) return;
        if (Volatile.Read(ref _pressDelivered) != 0)
        {
            SetStatus(RightCtrlInputStatus.Active);
            return;
        }
        if (!StartsPauseSettled || _pauseRearmPending)
        {
            PublishEffect(_policy.Cancel(RightCtrlCancelReason.Disabled));
            Revoke(RightCtrlCancelReason.Disabled);
            return;
        }
        if (Volatile.Read(ref _evidenceConfirmed) == 0 || !AdmissionStillMatches(receipt))
        {
            SetStickyFault(receipt, RightCtrlCancelReason.EvidenceLost);
            return;
        }
        SetStatus(RightCtrlInputStatus.PendingEvidence);
        Interlocked.Increment(ref _publicationVersion);
        TryScheduleDrain();
    }

    private void ApplyAck()
    {
        var ack = Volatile.Read(ref _ack);
        var receipt = Volatile.Read(ref _receipt);
        if (ack is null || receipt is null || !ReferenceEquals(ack.Receipt, receipt) || ack.Epoch != receipt.Epoch ||
            ack.Sequence != receipt.Sequence || ack.Version != Volatile.Read(ref _publicationVersion) ||
            !receipt.IsEndConsumed) return;
        // Do not retire a receipt while its evidence callback can still publish.
        // The callback schedules this acknowledgement again when it finishes.
        _watchdog.Stop();
        if (Interlocked.CompareExchange(ref _watchdogRunning, -1, 0) != 0) return;
        try
        {
            if (!ReferenceEquals(Interlocked.CompareExchange(ref _receipt, null, receipt), receipt)) return;
            Volatile.Write(ref _pressDelivered, 0);
            Volatile.Write(ref _evidenceConfirmed, 0);
            Volatile.Write(ref _watchdogWakeOutstanding, 0);
            Volatile.Write(ref _ack, null);
            Interlocked.Increment(ref _publicationVersion);
            if (_policy.State == RightCtrlHoldState.Ready && Volatile.Read(ref _admissionRequested) != 0)
                SetStatus(RightCtrlInputStatus.Ready);
        }
        finally { Volatile.Write(ref _watchdogRunning, 0); }
        ReconcileStartsPause();
    }

    private void WatchdogTick(RightCtrlHoldReceipt expectedReceipt)
    {
        if (Interlocked.CompareExchange(ref _watchdogRunning, 1, 0) != 0) return;
        try
        {
            var receipt = expectedReceipt;
            if (!ReferenceEquals(Volatile.Read(ref _receipt), receipt)) return;
            if (!receipt.IsActive) { TryScheduleDrain(); return; }
            var now = _clock();
            var prior = Volatile.Read(ref _lastWatchdogTime);
            if (prior != long.MinValue && now < prior)
            {
                SetStickyFault(receipt, RightCtrlCancelReason.EvidenceLost);
                return;
            }
            Volatile.Write(ref _lastWatchdogTime, now);
            if (now < receipt.StartTimestampMilliseconds ||
                unchecked((ulong)now - (ulong)receipt.StartTimestampMilliseconds) >= (ulong)GestureLimitMilliseconds)
            {
                SetStickyFault(receipt, now < receipt.StartTimestampMilliseconds
                    ? RightCtrlCancelReason.EvidenceLost : RightCtrlCancelReason.Deadline);
                return;
            }
            if (Volatile.Read(ref _ownerExited) != 0 || _native.IsInputDesktop(_desktop) != NativeTriState.Yes ||
                (_native.SampleKey(0xA3) & unchecked((short)0x8000)) == 0)
            {
                SetStickyFault(receipt, RightCtrlCancelReason.EvidenceLost);
                return;
            }
            if (Interlocked.Exchange(ref _watchdogWakeOutstanding, 1) != 0)
            {
                SetStickyFault(receipt, RightCtrlCancelReason.EvidenceLost);
                return;
            }
            Volatile.Write(ref _evidenceConfirmed, 1);
            Signal(CommandEvidence);
        }
        catch { SetStickyFault(expectedReceipt, RightCtrlCancelReason.EvidenceLost); }
        finally
        {
            Volatile.Write(ref _watchdogRunning, 0);
            if (ReferenceEquals(Volatile.Read(ref _receipt), expectedReceipt) && expectedReceipt.IsEndConsumed)
                Signal(CommandAck);
        }
    }

    private void PublishEffect(RightCtrlHoldEffect effect)
    {
        if (effect.Receipt is not { } receipt) return;
        if (effect.Kind == RightCtrlHoldEffectKind.Press)
        {
            if (Interlocked.CompareExchange(ref _receipt, receipt, null) is not null)
            {
                receipt.Cancel(RightCtrlCancelReason.Lifecycle);
                return;
            }
            Volatile.Write(ref _pressDelivered, 0);
            Volatile.Write(ref _evidenceConfirmed, 0);
            Volatile.Write(ref _lastWatchdogTime, receipt.StartTimestampMilliseconds);
            Interlocked.Increment(ref _publicationVersion);
            SetStatus(RightCtrlInputStatus.PendingEvidence);
            // No periodic watchdog exists while ready/idle. A gesture needs
            // evidence before delivery and retains it until its end is settled.
            try
            {
                if (Volatile.Read(ref _stopRequested) == 0)
                    _watchdog.Start(TimeSpan.FromMilliseconds(50), () => WatchdogTick(receipt));
                if (Volatile.Read(ref _stopRequested) != 0) _watchdog.Stop();
            }
            catch { SetStickyFault(receipt, RightCtrlCancelReason.EvidenceLost); }
        }
        else if (effect.Kind == RightCtrlHoldEffectKind.End)
        {
            Interlocked.Increment(ref _publicationVersion);
            TryScheduleDrain();
        }
    }

    private void Revoke(RightCtrlCancelReason reason)
    {
        var receipt = Volatile.Read(ref _receipt);
        if (receipt is not null && receipt.Cancel(reason))
        {
            Interlocked.Increment(ref _publicationVersion);
            TryScheduleDrain();
        }
    }

    private void LoseEvidence()
    {
        var effect = _policy.Cancel(RightCtrlCancelReason.EvidenceLost);
        Volatile.Write(ref _awaitingWitness, 0);
        SetStatus(RightCtrlInputStatus.Unavailable);
        PublishEffect(effect);
        if (effect.Kind != RightCtrlHoldEffectKind.End)
            SetStickyFault(Volatile.Read(ref _receipt), RightCtrlCancelReason.EvidenceLost);
    }

    private void RejectArmAttempt()
    {
        Volatile.Write(ref _witnessVersion, -1);
        Volatile.Write(ref _seedCandidate, null);
        Volatile.Write(ref _awaitingWitness, Volatile.Read(ref _admissionRequested));
        SetStatus(RightCtrlInputStatus.Unavailable);
    }

    private void SetStickyFault(RightCtrlHoldReceipt? receipt, RightCtrlCancelReason reason)
    {
        LatchRecoverableFault(receipt, reason);
        TryScheduleDrain();
    }

    private void LatchRecoverableFault(RightCtrlHoldReceipt? receipt, RightCtrlCancelReason reason)
    {
        Interlocked.Increment(ref _faultVersion);
        Volatile.Write(ref _stickyFault, 1);
        if (receipt is not null && receipt.Cancel(reason)) Interlocked.Increment(ref _publicationVersion);
        SetStatus(RightCtrlInputStatus.Unavailable);
    }

    private bool TryClearRecoverableFault(long expectedVersion)
    {
        if (expectedVersion != Volatile.Read(ref _faultVersion)) return false;
        Volatile.Write(ref _stickyFault, 0);
        if (expectedVersion != Volatile.Read(ref _faultVersion))
        {
            Volatile.Write(ref _stickyFault, 1);
            return false;
        }
        Volatile.Write(ref _faultReported, 0);
        return true;
    }

    private void TryScheduleDrain()
    {
        if (Interlocked.CompareExchange(ref _drainScheduled, 1, 0) != 0) return;
        var accepted = false;
        try { accepted = _dispatcher.TryEnqueue(DrainOnUiThread); }
        catch { }
        if (accepted) return;
        Interlocked.Exchange(ref _drainScheduled, 0);
        var receipt = Volatile.Read(ref _receipt);
        LatchRecoverableFault(receipt, RightCtrlCancelReason.Lifecycle);
    }

    private void Signal(int command)
    {
        if (Completion.IsCompleted) return;
        Interlocked.Or(ref _commands, command);
        Interlocked.Increment(ref _controlPublicationVersion);
        _retryWake.Set();
        EnsureControlWake();
    }

    private void EnsureControlWake()
    {
        var hwnd = Volatile.Read(ref _window);
        if (hwnd == 0) return;
        if (Interlocked.CompareExchange(ref _controlWakeOutstanding, 1, 0) != 0) return;
        var result = _native.PostControl(hwnd);
        if (!result.Succeeded)
        {
            Volatile.Write(ref _controlWakeOutstanding, 0);
            LatchRecoverableFault(Volatile.Read(ref _receipt), RightCtrlCancelReason.Lifecycle);
            SetStatus(RightCtrlInputStatus.CleanupPending);
        }
    }

    private void ProcessSessionBoundary(int change)
    {
        var mayRearm = change is 0x1 or 0x3 or 0x8;
        if (change is 0x1 or 0x2 or 0x3 or 0x4 or 0x6 or 0x7 or 0x8 or 0x9)
            AdvanceBoundary(mayRearm);
    }

    private void ProcessPowerBoundary(int change)
    {
        if (change is 0x4 or 0x7 or 0x12) AdvanceBoundary(change is 0x7 or 0x12);
    }

    private void AdvanceBoundary(bool mayRearm)
    {
        Revoke(RightCtrlCancelReason.Lifecycle);
        Interlocked.Increment(ref _sourceEpoch);
        Volatile.Write(ref _awaitingWitness, 0);
        SetStatus(RightCtrlInputStatus.Unavailable);
        if (mayRearm && Volatile.Read(ref _admissionRequested) != 0) BeginArming();
    }

    private bool CleanupOwned()
    {
        Revoke(RightCtrlCancelReason.Lifecycle);
        try { _watchdog.Stop(); }
        catch { return false; }
        if (_hook != 0)
        {
            if (!CleanupCall(() => _native.Unhook(_hook))) return false;
            _hook = 0;
        }
        if (_sessionRegistered)
        {
            if (!CleanupCall(() => _native.UnregisterSessionNotifications(_window))) return false;
            _sessionRegistered = false;
        }
        if (_window != 0)
        {
            if (!CleanupCall(() => _native.DestroyWindow(_window))) return false;
            _window = 0;
        }
        if (_classAcquired)
        {
            if (!CleanupCall(_native.UnregisterWindowClass)) return false;
            _classAcquired = false;
        }
        if (!_watchdogDisposed)
        {
            try
            {
                if (!_watchdog.Drain(ResponsivenessBudget)) return false;
                _watchdog.Dispose();
            }
            catch { return false; }
            _watchdogDisposed = true;
        }
        return true;
    }

    private static bool CleanupCall(Func<NativeCall> cleanup)
    {
        try { return cleanup().Succeeded; }
        catch { return false; }
    }

    private bool ProgressTerminalCleanup()
    {
        Revoke(RightCtrlCancelReason.Lifecycle);
        var cleaned = CleanupOwned();
        if (Volatile.Read(ref _receipt) is not null) TryScheduleDrain();
        ApplyAck();
        if (!cleaned || Volatile.Read(ref _receipt) is not null || Volatile.Read(ref _uiDrains) != 0)
        {
            SetStatus(RightCtrlInputStatus.CleanupPending);
            return false;
        }
        try { _native.PostQuit(); }
        catch { return false; }
        _exitRequested = true;
        return true;
    }

    private bool NativeCleanupComplete() => _hook == 0 && !_sessionRegistered && _window == 0 && !_classAcquired;

    private void ReleaseOwnership()
    {
        if (!_ownsProcessSlot) return;
        _ownership.Release(this);
        _ownsProcessSlot = false;
    }

    private bool AdmissionStillMatches(RightCtrlHoldReceipt receipt)
    {
        var current = _admission();
        return current.CanStart && current.Generation == receipt.AdmissionGeneration && receipt.Epoch == SourceEpoch;
    }

    private bool OnlySelectedIsDown()
    {
        for (var slot = 0; slot < _down.Length; slot++)
            if (_down[slot] && slot != 0xA3) return false;
        return _down[0xA3];
    }

    private static bool HasAnyDown(KeyOccupancy occupancy)
    {
        for (var slot = 0; slot < KeyOccupancy.SlotCount; slot++) if (occupancy.IsDown(slot)) return true;
        return false;
    }

    private static bool SameSample(KeyOccupancy left, KeyOccupancy right)
    {
        if (!left.IsValid || !right.IsValid) return false;
        for (var slot = 0; slot < KeyOccupancy.SlotCount; slot++)
            if (left.IsDown(slot) != right.IsDown(slot)) return false;
        return true;
    }

    private bool TryNormalize(RightCtrlNativeKeyboardEvent input, uint message, out RightCtrlKeyTransition transition)
    {
        transition = default;
        var isDownMessage = message is 0x0100 or 0x0104;
        var isUpMessage = message is 0x0101 or 0x0105;
        var upFlag = (input.Flags & 0x80) != 0;
        if ((!isDownMessage && !isUpMessage) || upFlag != isUpMessage || input.ScanCode == 0 || input.ScanCode > 0xFF ||
            (input.Flags & ~0xB3u) != 0) return false;
        var extended = (input.Flags & 0x01) != 0;
        var injected = (input.Flags & 0x12) != 0;
        var direction = isUpMessage ? RightCtrlKeyDirection.Up : RightCtrlKeyDirection.Down;
        var identity = RightCtrlKeyIdentity.Other;
        int slot;

        if (input.VirtualKey is 0x11 or 0xA2 or 0xA3)
        {
            if (input.ScanCode != 0x1D) return false;
            if (extended && input.VirtualKey is 0x11 or 0xA3) { slot = 0xA3; identity = RightCtrlKeyIdentity.Selected; }
            else if (!extended && input.VirtualKey is 0x11 or 0xA2) slot = 0xA2;
            else return false;
        }
        else if (input.VirtualKey is 0x10 or 0xA0 or 0xA1)
        {
            if (extended || input.ScanCode is not (0x2A or 0x36)) return false;
            slot = input.ScanCode == 0x2A ? 0xA0 : 0xA1;
            if (input.VirtualKey != 0x10 && input.VirtualKey != slot) return false;
        }
        else if (input.VirtualKey is 0x12 or 0xA4 or 0xA5)
        {
            if (input.ScanCode != 0x38) return false;
            slot = extended ? 0xA5 : 0xA4;
            if (input.VirtualKey != 0x12 && input.VirtualKey != slot) return false;
        }
        else
        {
            if (input.VirtualKey is < 1 or > 254 || input.VirtualKey <= 6) return false;
            slot = (int)input.VirtualKey;
        }
        if (identity == RightCtrlKeyIdentity.Selected && injected) return false;

        if (direction == RightCtrlKeyDirection.Down)
        {
            if (_down[slot] && (_scan[slot] != input.ScanCode || _extended[slot] != extended)) return false;
            _down[slot] = true;
            _scan[slot] = input.ScanCode;
            _extended[slot] = extended;
        }
        else if (_down[slot])
        {
            if (_scan[slot] != input.ScanCode || _extended[slot] != extended) return false;
            _down[slot] = false;
        }
        else if (!(identity == RightCtrlKeyIdentity.Selected && Volatile.Read(ref _awaitingWitness) != 0))
        {
            return false;
        }

        transition = new(SourceEpoch, slot, direction, identity, injected);
        return true;
    }

    private void SetStatus(RightCtrlInputStatus status)
    {
        if (Interlocked.Exchange(ref _status, (int)status) == (int)status || _statusChanged is null) return;
        try
        {
            _ = _dispatcher.TryEnqueue(() =>
            {
                try { _statusChanged(); }
                catch { } // Presentation is advisory; it cannot fail input ownership.
            });
        }
        catch { }
    }

    private sealed record MailboxAck(RightCtrlHoldReceipt Receipt, long Epoch, long Sequence, long Version);
    private sealed record SeedCandidate(long Epoch, long TransitionVersion, KeyOccupancy Occupancy, long FaultVersion);

    private sealed class StaticRightCtrlOwnership : IRightCtrlOwnership
    {
        private readonly object _gate = new();
        private object? _owner;
        public bool TryAcquire(object owner)
        {
            lock (_gate)
            {
                if (_owner is not null) return false;
                _owner = owner;
                return true;
            }
        }
        public void Release(object owner)
        {
            lock (_gate) if (ReferenceEquals(_owner, owner)) _owner = null;
        }
    }

    private sealed class SystemRightCtrlWatchdog : IRightCtrlWatchdog
    {
        private readonly object _timerGate = new();
        private Timer? _timer;
        private Action? _tick;
        private readonly ManualResetEventSlim _idle = new(true);
        private readonly ManualResetEvent _drained = new(false);
        private int _running;
        private int _disposeStarted;
        private int _disposed;
        public void Start(TimeSpan interval, Action tick)
        {
            lock (_timerGate)
            {
                if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _disposeStarted) != 0)
                    throw new ObjectDisposedException(nameof(SystemRightCtrlWatchdog));
                Volatile.Write(ref _tick, tick);
                _timer ??= new Timer(Invoke, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _ = _timer.Change(interval, interval);
            }
        }
        private void Invoke(object? _)
        {
            if (Interlocked.Exchange(ref _running, 1) != 0) return;
            _idle.Reset();
            try { Volatile.Read(ref _tick)?.Invoke(); }
            finally { Volatile.Write(ref _running, 0); _idle.Set(); }
        }
        public void Stop()
        {
            lock (_timerGate)
            {
                Volatile.Write(ref _tick, null);
                var timer = _timer;
                if (timer is null || Volatile.Read(ref _disposeStarted) != 0) return;
                _ = timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }
        public bool Drain(TimeSpan timeout)
        {
            if (Volatile.Read(ref _disposed) != 0) return true;
            lock (_timerGate)
            {
                var timer = _timer;
                if (timer is null) return true;
                if (Interlocked.CompareExchange(ref _disposeStarted, 1, 0) == 0 && !timer.Dispose(_drained))
                    return false;
            }
            return _drained.WaitOne(timeout) && _idle.IsSet;
        }
        public void Dispose()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            Stop();
            if (!Drain(TimeSpan.Zero)) return;
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Volatile.Write(ref _timer, null);
            _tick = null;
            _idle.Dispose();
            _drained.Dispose();
        }
    }
}
