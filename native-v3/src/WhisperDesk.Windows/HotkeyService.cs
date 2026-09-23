using WhisperDesk.Core;

namespace WhisperDesk.Windows;

public delegate nint HotkeySubclassCallback(nint hwnd, uint message, nint wParam, nint lParam);

public interface IHotkeyNative
{
    bool InstallSubclass(nint hwnd, HotkeySubclassCallback callback, nuint subclassId);
    bool RemoveSubclass(nint hwnd, HotkeySubclassCallback callback, nuint subclassId);
    bool RegisterHotKey(nint hwnd, int id, uint modifiers, int virtualKey);
    bool UnregisterHotKey(nint hwnd, int id);
    nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam);
    uint GetMessageTime();
    uint GetTickCount();
    short GetAsyncKeyState(int virtualKey);
}

public interface IHotkeyDispatcher
{
    bool TryEnqueue(Action action);
}

public interface IHotkeyTimer
{
    void Start(TimeSpan interval, Action tick);
    void Stop();
}

public enum HotkeyActionKind { Toggle, HoldPressed, HoldReleased, HoldCancelled }
public enum HoldRecorderAction { None, Cancel, Stop }
public enum HotkeyRecorderActionAdmission { Unavailable, CanStart, CanStop }
public enum HotkeyRegistrationScope { Recording, Palette }

public sealed record ExternalHoldAdmissionSnapshot(long Generation, bool CanStart);

public sealed class HotkeyHoldTicket
{
    internal HotkeyHoldTicket(long sequence, RightCtrlHoldReceipt? externalReceipt = null)
    {
        Sequence = sequence;
        ExternalReceipt = externalReceipt;
    }
    internal long Sequence { get; }
    internal RightCtrlHoldReceipt? ExternalReceipt { get; }
    internal bool Admitted { get; set; }
    internal bool AdmissionValid { get; set; } = true;
}

public sealed record HotkeyAction(HotkeyActionKind Kind, HotkeyHoldTicket? Ticket = null);
public sealed record HotkeySaveResult(bool Saved, bool Changed, string? Error = null);
public sealed record HotkeyInputLoss(HotkeyHoldTicket? Ticket, Guid? RecordingId, Guid? AttemptId)
{
    public HoldRecorderAction ActionFor(RecorderSnapshot snapshot)
    {
        if (Ticket is null || RecordingId is null || AttemptId is null ||
            snapshot.RecordingId != RecordingId || snapshot.AttemptId != AttemptId) return HoldRecorderAction.None;
        return snapshot.State switch
        {
            SessionState.Starting => HoldRecorderAction.Cancel,
            SessionState.Recording => HoldRecorderAction.Stop,
            _ => HoldRecorderAction.None
        };
    }
}

public sealed class HotkeyService : IDisposable
{
    public const uint WmHotkey = 0x0312;
    internal const uint WmNcDestroy = 0x0082;
    private readonly int _lastId;
    private const uint ModNoRepeat = 0x4000;
    private readonly nuint _subclassId;
    private readonly HotkeyRegistrationScope _scope;
    private readonly Func<RecordingShortcutSettings, bool>? _conflicts;
    private string ShortcutLabel => _scope == HotkeyRegistrationScope.Palette ? "palette shortcut" : "recording shortcut";
    private static readonly object RootGate = new();
    private static readonly Dictionary<(nint Hwnd, nuint Id), HotkeyService> DormantRoots = [];

    private readonly nint _hwnd;
    private readonly IHotkeyNative _native;
    private readonly IHotkeyDispatcher _dispatcher;
    private readonly IHotkeyTimer _timer;
    private readonly Func<long> _monotonicMilliseconds;
    private readonly Action<HotkeyAction> _action;
    private readonly Action<string> _reportError;
    private readonly HotkeySubclassCallback _callback;
    private readonly int _uiThreadId;
    private readonly Dictionary<int, Binding> _owned = [];
    private int _nextId;
    private long _generation;
    private uint _cutoff;
    private bool _installed;
    private bool _terminal;
    private bool _startsPaused;
    private Action<RecordingShortcutChord>? _shortcutCapture;
    private int? _resumeKey;
    private HotkeyHoldTicket? _gesture;
    private RecorderTarget? _recorderTarget;
    private HotkeyRecorderActionAdmission _recorderActionAdmission = HotkeyRecorderActionAdmission.CanStart;
    private long _ticketSequence;
    private long _lastSampleAt = long.MinValue;
    private ExternalHoldAdmissionSnapshot _externalAdmission = new(0, false);

    public HotkeyService(nint hwnd, IHotkeyNative native, IHotkeyDispatcher dispatcher, IHotkeyTimer timer,
        Func<long> monotonicMilliseconds, Action<HotkeyAction> action, Action<string> reportError,
        HotkeyRegistrationScope scope = HotkeyRegistrationScope.Recording,
        Func<RecordingShortcutSettings, bool>? conflicts = null)
    {
        if (hwnd == 0) throw new ArgumentException("A window handle is required.", nameof(hwnd));
        if (!Enum.IsDefined(scope)) throw new ArgumentOutOfRangeException(nameof(scope));
        _scope = scope;
        _conflicts = conflicts;
        _nextId = scope == HotkeyRegistrationScope.Recording ? 0x5744 : 0x3000;
        _lastId = scope == HotkeyRegistrationScope.Recording ? 0xBFFF : 0x3fff;
        _subclassId = scope == HotkeyRegistrationScope.Recording ? 0x5744u : 0x574450u;
        _hwnd = hwnd;
        _native = native ?? throw new ArgumentNullException(nameof(native));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _timer = timer ?? throw new ArgumentNullException(nameof(timer));
        _monotonicMilliseconds = monotonicMilliseconds ?? throw new ArgumentNullException(nameof(monotonicMilliseconds));
        _action = action ?? throw new ArgumentNullException(nameof(action));
        _reportError = reportError ?? throw new ArgumentNullException(nameof(reportError));
        _callback = SubclassCallback;
        _uiThreadId = Environment.CurrentManagedThreadId;
    }

    public RecordingShortcutSettings? CurrentSettings { get; private set; }
    public int? ActiveRegistrationId { get; private set; }
    public bool HasActiveGesture => _gesture is not null;
    private HotkeyInputLoss? _windowInputLoss;
    internal int ActiveTicketCount => _gesture is null ? 0 : 1;

    internal HotkeyInputLoss CaptureInputLoss()
    {
        AssertUiThread();
        return _windowInputLoss ?? new(_recorderTarget?.Ticket ?? _gesture,
            _recorderTarget?.RecordingId, _recorderTarget?.AttemptId);
    }

    public bool Install()
    {
        AssertUiThread();
        if (_terminal) return false;
        if (_installed) return true;
        if (!_native.InstallSubclass(_hwnd, _callback, _subclassId))
        {
            Report($"The {ShortcutLabel} message handler could not be installed.");
            return false;
        }
        _installed = true;
        _cutoff = _native.GetTickCount();
        lock (RootGate) DormantRoots[(_hwnd, _subclassId)] = this;
        PublishExternalAdmission();
        return true;
    }

    public bool Activate(RecordingShortcutSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AssertUiThread();
        if (_terminal || !_installed) return false;
        if (!ScopeAllows(settings)) return false;
        CurrentSettings = settings;
        AdvanceGenerationAndCutoff();
        if (!settings.Enabled) return true;
        var binding = RegisterCandidate(settings);
        if (binding is null)
        {
            CurrentSettings = null;
            Report($"Global shortcut {settings.Chord.Display} is unavailable; another application may already own it.");
            return false;
        }
        Promote(binding);
        return true;
    }

    public async Task<HotkeySaveResult> SaveAsync(RecordingShortcutSettings settings,
        Func<RecordingShortcutSettings, Task> persist, Func<bool> isTerminal)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(persist);
        ArgumentNullException.ThrowIfNull(isTerminal);
        AssertUiThread();
        if (_terminal || !_installed || isTerminal()) return new(false, false, "Shortcut settings are unavailable while closing.");
        if (!ScopeAllows(settings)) return new(false, false, "Choose a different shortcut; this combination is assigned to another WhisperDesk action, or its behavior is unsupported.");
        if (settings == CurrentSettings) return new(true, false);

        var previous = CurrentSettings;
        var previousId = ActiveRegistrationId;
        SuspendAdmission();
        Binding? candidate = null;
        var needsCandidate = settings.Enabled && (previous is null || !previous.Enabled || previous.Chord != settings.Chord);
        if (needsCandidate)
        {
            candidate = RegisterCandidate(settings);
            if (candidate is null)
            {
                Resume(previous, previousId);
                var message = $"Global shortcut {settings.Chord.Display} is unavailable; the previous shortcut remains active.";
                Report(message);
                return new(false, true, message);
            }
        }

        try
        {
            await persist(settings);
        }
        catch (Exception)
        {
            if (candidate is not null) Retire(candidate.Id, "The unused shortcut registration could not be removed and remains inert.");
            Resume(previous, previousId);
            const string message = "Shortcut settings could not be saved; the previous shortcut remains active.";
            Report(message);
            return new(false, true, message);
        }

        AssertUiThread();
        CurrentSettings = settings;
        if (_terminal || isTerminal())
        {
            if (candidate is not null) Retire(candidate.Id, "A closing shortcut registration could not be removed and remains inert.");
            if (previousId is int closingOld) Retire(closingOld, "A closing shortcut registration could not be removed and remains inert.");
            ActiveRegistrationId = null;
            AdvanceGenerationAndCutoff();
            return new(true, true);
        }

        if (!settings.Enabled)
        {
            ActiveRegistrationId = null;
            AdvanceGenerationAndCutoff();
            if (previousId is int oldId) Retire(oldId, "The disabled shortcut could not be removed and remains inert.");
        }
        else if (candidate is not null)
        {
            Promote(candidate);
            if (previousId is int oldId) Retire(oldId, "The previous shortcut could not be removed and remains inert.");
        }
        else
        {
            ActiveRegistrationId = previousId;
            if (previousId is int retained && _owned.TryGetValue(retained, out var binding))
            {
                binding.Settings = settings;
                binding.Active = true;
            }
            AdvanceGenerationAndCutoff();
        }
        return new(true, true);
    }

    public bool IsGestureActive(HotkeyHoldTicket? ticket)
    {
        AssertUiThread();
        return ticket is { AdmissionValid: true } && ReferenceEquals(ticket, _gesture) && !_terminal &&
            (ticket.ExternalReceipt is null || ticket.ExternalReceipt.IsActive);
    }

    public ExternalHoldAdmissionSnapshot CaptureExternalAdmission() => Volatile.Read(ref _externalAdmission);

    public bool TryBeginExternalHold(RightCtrlHoldReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        AssertUiThread();
        var admission = CaptureExternalAdmission();
        if (_terminal || !_installed || !receipt.IsActive || !admission.CanStart ||
            receipt.AdmissionGeneration != admission.Generation || _gesture is not null || _recorderTarget is not null)
        {
            receipt.Cancel(RightCtrlCancelReason.Lifecycle);
            return false;
        }

        var ticket = new HotkeyHoldTicket(++_ticketSequence, receipt) { Admitted = true };
        _gesture = ticket;
        try
        {
            _action(new(HotkeyActionKind.HoldPressed, ticket));
            return true;
        }
        catch (Exception)
        {
            ticket.AdmissionValid = false;
            _gesture = null;
            receipt.Cancel(RightCtrlCancelReason.Lifecycle);
            Report("The external recording hold action failed safely.");
            return false;
        }
    }

    public bool EndExternalHold(RightCtrlHoldReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        AssertUiThread();
        if (receipt.IsActive || !receipt.TryConsumeEnd(out var end)) return false;
        if (_gesture is not { ExternalReceipt: { } owned } ticket || !ReferenceEquals(receipt, owned)) return true;

        _gesture = null;
        ticket.AdmissionValid = false;
        AdvanceGenerationAndCutoff();
        var kind = end.Kind == RightCtrlHoldEndKind.Released
            ? HotkeyActionKind.HoldReleased
            : HotkeyActionKind.HoldCancelled;
        try { _action(new(kind, ticket)); }
        catch (Exception) { Report("The external recording hold terminal action failed safely."); }
        return true;
    }

    public void InvalidateTicket(HotkeyHoldTicket? ticket)
    {
        AssertUiThread();
        if (ticket is null) return;
        ticket.AdmissionValid = false;
        ticket.ExternalReceipt?.Cancel(RightCtrlCancelReason.Lifecycle);
        if (ticket.ExternalReceipt is null && ReferenceEquals(ticket, _recorderTarget?.Ticket)) _recorderTarget = null;
    }

    public bool BindRecorder(HotkeyHoldTicket ticket, RecorderSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(snapshot);
        AssertUiThread();
        if (!IsGestureActive(ticket) || snapshot.RecordingId is not Guid recordingId || snapshot.AttemptId is not Guid attemptId ||
            snapshot.State != SessionState.Starting) return false;
        _recorderTarget = new(ticket, recordingId, attemptId);
        return true;
    }

    public HoldRecorderAction ReleaseRecorder(HotkeyHoldTicket? ticket, RecorderSnapshot snapshot, bool cancel = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        AssertUiThread();
        if (ticket is null || _recorderTarget is not { } target || !ReferenceEquals(ticket, target.Ticket)) return HoldRecorderAction.None;
        if (snapshot.RecordingId != target.RecordingId || snapshot.AttemptId != target.AttemptId) return HoldRecorderAction.None;
        _recorderTarget = null;
        return snapshot.State switch
        {
            SessionState.Starting => HoldRecorderAction.Cancel,
            SessionState.Recording => cancel ? HoldRecorderAction.Cancel : HoldRecorderAction.Stop,
            _ => HoldRecorderAction.None
        };
    }

    public bool RefreshRecorderTarget(RecorderSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        AssertUiThread();
        if (_recorderTarget is not { } target ||
            (snapshot.RecordingId == target.RecordingId && snapshot.AttemptId == target.AttemptId &&
             snapshot.State is SessionState.Starting or SessionState.Recording)) return false;
        if (target.Ticket.ExternalReceipt is { } externalReceipt)
        {
            target.Ticket.AdmissionValid = false;
            externalReceipt.Cancel(RightCtrlCancelReason.Lifecycle);
        }
        _recorderTarget = null;
        return true;
    }

    public void AdvanceActionBoundary()
    {
        AssertUiThread();
        if (!_terminal) AdvanceGenerationAndCutoff();
    }

    public void SetRecorderActionAdmission(HotkeyRecorderActionAdmission admission)
    {
        AssertUiThread();
        if (_terminal || admission == _recorderActionAdmission) return;
        _recorderActionAdmission = admission;
        AdvanceGenerationAndCutoff();
    }

    // Capture keeps registrations owned, but diverts their messages to the editor.
    // Other combinations arrive through the focused editor's normal key events.
    public void SetShortcutCapture(Action<RecordingShortcutChord>? capture)
    {
        AssertUiThread();
        if (_terminal) return;
        if (capture is not null && (_gesture is not null || _recorderTarget is not null ||
            _recorderActionAdmission == HotkeyRecorderActionAdmission.CanStop))
            throw new InvalidOperationException("Finish the active shortcut gesture before assigning a shortcut.");
        _shortcutCapture = capture;
        _resumeKey = capture is null && CurrentSettings is { Enabled: true } settings && IsDown(settings.Chord.VirtualKey)
            ? settings.Chord.VirtualKey : null;
        AdvanceGenerationAndCutoff();
        RefreshGestureTimer();
    }

    // A session pause revokes new starts, never an already-owned hold/release.
    public void SetStartsPaused(bool paused)
    {
        AssertUiThread();
        if (_terminal || paused == _startsPaused) return;
        _startsPaused = paused;
        if (paused && _gesture is { Admitted: false, ExternalReceipt: null })
            EndStandardGesture(notifyRelease: false);
        _resumeKey = !paused && CurrentSettings is { Enabled: true } settings && IsDown(settings.Chord.VirtualKey)
            ? settings.Chord.VirtualKey : null;
        AdvanceGenerationAndCutoff();
        RefreshGestureTimer();
    }

    public void Dispose()
    {
        AssertUiThread();
        if (_terminal) return;
        BecomeTerminal();
        foreach (var id in _owned.Keys.ToArray()) Retire(id, "A shortcut registration could not be removed during shutdown and remains inert.");
        if (!_installed) return;
        if (_native.RemoveSubclass(_hwnd, _callback, _subclassId))
        {
            _installed = false;
            lock (RootGate) DormantRoots.Remove((_hwnd, _subclassId));
        }
        else
        {
            Report("The shortcut window hook could not be removed; a dormant callback will remain rooted until the window is destroyed.");
        }
    }

    private bool ScopeAllows(RecordingShortcutSettings settings)
    {
        if (_scope == HotkeyRegistrationScope.Palette && settings.Mode != RecordingShortcutMode.Toggle)
        {
            Report("The clipboard palette uses a press-to-open shortcut.");
            return false;
        }
        if (settings.Enabled && _conflicts?.Invoke(settings) == true)
        {
            Report("That shortcut is already assigned to another WhisperDesk action. Choose a different combination.");
            return false;
        }
        return true;
    }

    private Binding? RegisterCandidate(RecordingShortcutSettings settings)
    {
        if (_nextId > _lastId)
        {
            Report($"The {ShortcutLabel} identifiers are exhausted. Restart WhisperDesk before changing it again.");
            return null;
        }
        var id = _nextId++;
        var modifiers = (uint)settings.Chord.Modifiers | ModNoRepeat;
        if (!_native.RegisterHotKey(_hwnd, id, modifiers, settings.Chord.VirtualKey)) return null;
        var binding = new Binding(id, settings, false);
        _owned.Add(id, binding);
        return binding;
    }

    private void Promote(Binding binding)
    {
        foreach (var owned in _owned.Values) owned.Active = false;
        binding.Active = true;
        ActiveRegistrationId = binding.Id;
        // A chord can be saved with its keys still physically down. Registration
        // and a new cutoff alone do not prove a fresh user press.
        _resumeKey = IsDown(binding.Settings.Chord.VirtualKey) ? binding.Settings.Chord.VirtualKey : null;
        AdvanceGenerationAndCutoff();
        RefreshGestureTimer();
    }

    private void SuspendAdmission()
    {
        EndStandardGesture(notifyRelease: false);
        foreach (var binding in _owned.Values) binding.Active = false;
        IncrementGenerationAndPublish();
    }

    private void Resume(RecordingShortcutSettings? settings, int? id)
    {
        CurrentSettings = settings;
        ActiveRegistrationId = id;
        if (id is int oldId && _owned.TryGetValue(oldId, out var old)) old.Active = true;
        AdvanceGenerationAndCutoff();
    }

    private void Retire(int id, string failureMessage, bool deferFailureReport = false)
    {
        if (!_owned.TryGetValue(id, out var binding)) return;
        binding.Active = false;
        if (_native.UnregisterHotKey(_hwnd, id)) _owned.Remove(id);
        else if (deferFailureReport) QueueCallbackError(failureMessage);
        else Report(failureMessage);
    }

    private nint SubclassCallback(nint hwnd, uint message, nint wParam, nint lParam)
    {
        try
        {
            AssertUiThread();
            if (message == WmNcDestroy)
            {
                // The resident lifetime observer runs further down the subclass
                // chain. Preserve the exact held target before terminal retirement.
                if (!_terminal) _windowInputLoss = CaptureInputLoss();
                BecomeTerminal();
                foreach (var ownedId in _owned.Keys.ToArray())
                    Retire(ownedId, "A shortcut registration could not be removed while the window was closing.", deferFailureReport: true);
                var forwarded = SafeForward(hwnd, message, wParam, lParam);
                _installed = false;
                lock (RootGate) DormantRoots.Remove((_hwnd, _subclassId));
                return forwarded;
            }
            if (message != WmHotkey) return _native.DefSubclassProc(hwnd, message, wParam, lParam);
            var id = unchecked((int)wParam);
            if (!_owned.TryGetValue(id, out var binding)) return _native.DefSubclassProc(hwnd, message, wParam, lParam);
            var expectedPayload = ((long)binding.Settings.Chord.VirtualKey << 16) | (uint)binding.Settings.Chord.Modifiers;
            var payload = unchecked((uint)(long)lParam);
            var generation = Volatile.Read(ref _generation);
            var messageTime = _native.GetMessageTime();
            if (payload != expectedPayload || !binding.Active || id != ActiveRegistrationId) return 0;
            try
            {
                if (!_dispatcher.TryEnqueue(() => Deliver(generation, id, payload, messageTime)))
                    QueueCallbackError($"The {ShortcutLabel} could not be dispatched to the application thread.");
            }
            catch (Exception) { QueueCallbackError($"The {ShortcutLabel} could not be dispatched to the application thread."); }
            return 0;
        }
        catch (Exception)
        {
            QueueCallbackError($"A {ShortcutLabel} message failed safely.");
            return message == WmHotkey ? 0 : SafeForward(hwnd, message, wParam, lParam);
        }
    }

    private void Deliver(long generation, int id, uint payload, uint messageTime)
    {
        AssertUiThread();
        if (_terminal || generation != Volatile.Read(ref _generation) || ActiveRegistrationId != id ||
            !_owned.TryGetValue(id, out var binding) || !binding.Active) return;
        var expectedPayload = ((long)binding.Settings.Chord.VirtualKey << 16) | (uint)binding.Settings.Chord.Modifiers;
        if (payload != expectedPayload || !StrictlyAfterCutoff(messageTime)) return;
        if (_shortcutCapture is { } capture)
        {
            try { capture(binding.Settings.Chord); }
            catch { Report("The shortcut editor could not accept this combination."); }
            return;
        }
        if (_resumeKey is not null || (_startsPaused &&
            (_scope == HotkeyRegistrationScope.Palette || _recorderActionAdmission != HotkeyRecorderActionAdmission.CanStop))) return;
        if (_recorderActionAdmission == HotkeyRecorderActionAdmission.Unavailable ||
            (binding.Settings.Mode == RecordingShortcutMode.Hold && _recorderActionAdmission != HotkeyRecorderActionAdmission.CanStart)) return;
        try
        {
            if (binding.Settings.Mode == RecordingShortcutMode.Toggle) _action(new(HotkeyActionKind.Toggle));
            else BeginHold(binding.Settings.Chord);
        }
        catch (Exception) { Report($"The {ShortcutLabel} action failed safely."); }
    }

    private bool StrictlyAfterCutoff(uint messageTime)
    {
        var currentTime = _native.GetTickCount();
        if (unchecked(currentTime - _cutoff) >= 0x80000000u)
        {
            _cutoff = currentTime;
            IncrementGenerationAndPublish();
            return false;
        }
        var difference = unchecked((int)(messageTime - _cutoff));
        return difference > 0;
    }

    private void BeginHold(RecordingShortcutChord chord)
    {
        if (_gesture is not null) return;
        _gesture = new(++_ticketSequence);
        RefreshGestureTimer();
        SampleHold(chord);
    }

    private void HoldTimerTick()
    {
        AssertUiThread();
        if (_terminal) { _timer.Stop(); return; }
        if (_resumeKey is int key && !IsDown(key))
        {
            _resumeKey = null;
            // Messages queued during the held key are not a fresh press.
            AdvanceGenerationAndCutoff();
        }
        if (_gesture is null || _gesture.ExternalReceipt is not null)
        {
            RefreshGestureTimer();
            return;
        }
        if (CurrentSettings is not { Enabled: true, Mode: RecordingShortcutMode.Hold } settings)
        {
            EndStandardGesture(notifyRelease: false);
            return;
        }
        SampleHold(settings.Chord);
    }

    private void RefreshGestureTimer()
    {
        if (!_terminal && (_resumeKey is not null || _gesture is { ExternalReceipt: null }))
            _timer.Start(TimeSpan.FromMilliseconds(50), HoldTimerTick);
        else _timer.Stop();
    }

    private void SampleHold(RecordingShortcutChord chord)
    {
        var now = _monotonicMilliseconds();
        if (_lastSampleAt != long.MinValue && now - _lastSampleAt < 50) return;
        _lastSampleAt = now;
        var down = IsDown(chord.VirtualKey);
        if (down && chord.Modifiers.HasFlag(RecordingShortcutModifiers.Control)) down = IsDown(0x11);
        if (down && chord.Modifiers.HasFlag(RecordingShortcutModifiers.Alt)) down = IsDown(0x12);
        if (down && chord.Modifiers.HasFlag(RecordingShortcutModifiers.Shift)) down = IsDown(0x10);
        if (!down)
        {
            EndStandardGesture(notifyRelease: true);
            return;
        }
        if (_gesture is { Admitted: false } ticket)
        {
            ticket.Admitted = true;
            _action(new(HotkeyActionKind.HoldPressed, ticket));
        }
    }

    private bool IsDown(int virtualKey) => (_native.GetAsyncKeyState(virtualKey) & unchecked((short)0x8000)) != 0;

    private void EndStandardGesture(bool notifyRelease)
    {
        if (_gesture?.ExternalReceipt is not null) return;
        var ticket = _gesture;
        _gesture = null;
        RefreshGestureTimer();
        if (ticket is not null && ticket.Admitted && notifyRelease)
        {
            AdvanceGenerationAndCutoff();
            try { _action(new(HotkeyActionKind.HoldReleased, ticket)); }
            catch (Exception) { Report("The recording shortcut release failed safely."); }
        }
    }

    private void BecomeTerminal()
    {
        _terminal = true;
        _shortcutCapture = null;
        IncrementGenerationAndPublish();
        var ticket = _gesture;
        ticket?.ExternalReceipt?.Cancel(RightCtrlCancelReason.Lifecycle);
        if (ticket is not null) ticket.AdmissionValid = false;
        _gesture = null;
        _timer.Stop();
        ActiveRegistrationId = null;
        _recorderTarget?.Ticket.ExternalReceipt?.Cancel(RightCtrlCancelReason.Lifecycle);
        _recorderTarget = null;
        foreach (var binding in _owned.Values) binding.Active = false;
    }

    private void AdvanceGenerationAndCutoff()
    {
        Interlocked.Increment(ref _generation);
        _cutoff = _native.GetTickCount();
        PublishExternalAdmission();
    }

    private void IncrementGenerationAndPublish()
    {
        Interlocked.Increment(ref _generation);
        PublishExternalAdmission();
    }

    private void PublishExternalAdmission()
    {
        var snapshot = new ExternalHoldAdmissionSnapshot(
            Volatile.Read(ref _generation),
            _scope == HotkeyRegistrationScope.Recording && _installed && !_terminal &&
            !_startsPaused && _shortcutCapture is null && _recorderActionAdmission == HotkeyRecorderActionAdmission.CanStart);
        Volatile.Write(ref _externalAdmission, snapshot);
    }

    private nint SafeForward(nint hwnd, uint message, nint wParam, nint lParam)
    {
        try { return _native.DefSubclassProc(hwnd, message, wParam, lParam); }
        catch { return 0; }
    }

    private void Report(string message)
    {
        try { _reportError(message); }
        catch { }
    }

    private void QueueCallbackError(string message)
    {
        try { _dispatcher.TryEnqueue(() => Report(message)); }
        catch { }
    }

    private void AssertUiThread()
    {
        if (Environment.CurrentManagedThreadId != _uiThreadId)
            throw new InvalidOperationException("Recording shortcut operations must run on the HWND-owning UI thread.");
    }

    private sealed class Binding(int id, RecordingShortcutSettings settings, bool active)
    {
        internal int Id { get; } = id;
        internal RecordingShortcutSettings Settings { get; set; } = settings;
        internal bool Active { get; set; } = active;
    }

    private sealed record RecorderTarget(HotkeyHoldTicket Ticket, Guid RecordingId, Guid AttemptId);
}
