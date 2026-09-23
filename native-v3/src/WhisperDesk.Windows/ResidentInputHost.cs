namespace WhisperDesk.Windows;

/// <summary>
/// Owns shortcut resources on the resident UI thread. A single temporary command
/// bridge allows the settings controller to migrate without owning the native HWND.
/// </summary>
public sealed class ResidentInputHost : IDisposable
{
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private readonly IResidentMessageWindow _window;
    private readonly Func<bool> _isClosing;
    private Action<HotkeyAction>? _command;
    private Action<string>? _report;
    private Action<HotkeyInputLoss>? _inputLost;
    private bool _bridgeAttached;

    public HotkeyService Service { get; }
    public HotkeyService? PaletteService { get; private set; }
    public IHotkeyDispatcher Dispatcher { get; }
    public bool HandlerInstalled { get; private set; }
    public bool ShortcutsStopped { get; private set; }
    public nint Handle => _window.Handle;

    public ResidentInputHost(IHotkeyDispatcher dispatcher, IHotkeyTimer timer, Func<bool> isClosing,
        Func<IResidentMessageWindow>? windowFactory = null, IHotkeyNative? native = null,
        Func<long>? monotonicMilliseconds = null)
    {
        Dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        ArgumentNullException.ThrowIfNull(timer);
        _isClosing = isClosing ?? throw new ArgumentNullException(nameof(isClosing));
        _window = (windowFactory ?? (() => new Win32ResidentMessageWindow()))();
        try
        {
            Service = new HotkeyService(_window.Handle, native ?? new Win32HotkeyNative(), dispatcher,
                timer, monotonicMilliseconds ?? Win32HotkeyNative.MonotonicMilliseconds,
                ForwardCommand, ForwardError, conflicts: settings => SameEnabledChord(settings, PaletteService?.CurrentSettings));
            // Nothing can begin before a command owner is attached and readiness
            // explicitly admits it. Construction does not register a shortcut.
            Service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.Unavailable);
            _window.Destroyed += WindowDestroyed;
        }
        catch
        {
            _window.Dispose();
            throw;
        }
    }

    public bool AttachCommands(Action<HotkeyAction> command, Action<string> report,
        Action<HotkeyInputLoss>? inputLost = null)
    {
        AssertOwnerThread();
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(report);
        if (_isClosing() || ShortcutsStopped || Handle == 0) throw new InvalidOperationException("Resident input is unavailable or closing.");
        if (_bridgeAttached) throw new InvalidOperationException("Resident input already has a command owner.");
        _bridgeAttached = true;
        _command = command;
        _report = report;
        _inputLost = inputLost;
        return HandlerInstalled = Service.Install();
    }

    public void StopShortcuts()
    {
        AssertOwnerThread();
        if (ShortcutsStopped) return;
        ShortcutsStopped = true;
        HandlerInstalled = false;
        // Service invalidates generations/tickets, stops its timer and unregisters.
        // If subclass removal fails, it stays inert/rooted until HWND destruction.
        try { Service.Dispose(); }
        finally
        {
            try { PaletteService?.Dispose(); }
            finally { _command = null; _report = null; _inputLost = null; }
        }
    }

    public bool AttachPaletteCommands(IHotkeyTimer timer, Action openPalette, Action<string> report,
        IHotkeyNative? native = null, Func<long>? monotonicMilliseconds = null)
    {
        AssertOwnerThread();
        ArgumentNullException.ThrowIfNull(openPalette);
        ArgumentNullException.ThrowIfNull(report);
        if (_isClosing() || ShortcutsStopped || Handle == 0) return false;
        if (PaletteService is not null) throw new InvalidOperationException("The palette shortcut already has an owner.");
        PaletteService = new(Handle, native ?? new Win32HotkeyNative(), Dispatcher, timer,
            monotonicMilliseconds ?? Win32HotkeyNative.MonotonicMilliseconds,
            action => { if (action.Kind == HotkeyActionKind.Toggle && !ShortcutsStopped && !_isClosing()) openPalette(); },
            error => { if (!ShortcutsStopped && !_isClosing()) report(error); },
            HotkeyRegistrationScope.Palette, settings => SameEnabledChord(settings, Service.CurrentSettings));
        PaletteService.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.Unavailable);
        return PaletteService.Install();
    }

    private static bool SameEnabledChord(WhisperDesk.Core.RecordingShortcutSettings first,
        WhisperDesk.Core.RecordingShortcutSettings? second) => first.Enabled && second is { Enabled: true } && first.Chord == second.Chord;

    public void Dispose()
    {
        AssertOwnerThread();
        StopShortcuts();
        // The session invokes this only after outstanding input observers settle.
        _window.Dispose();
        _window.Destroyed -= WindowDestroyed;
    }

    private void ForwardCommand(HotkeyAction action)
    {
        if (!ShortcutsStopped && Handle != 0 && !_isClosing()) _command?.Invoke(action);
    }

    private void ForwardError(string error)
    {
        if (!ShortcutsStopped && !_isClosing()) _report?.Invoke(error);
    }

    private void WindowDestroyed()
    {
        var report = _report;
        var inputLost = _inputLost;
        var unexpected = !ShortcutsStopped && !_isClosing();
        var loss = unexpected ? Service.CaptureInputLoss() : null;
        StopShortcuts();
        if (unexpected)
        {
            try { inputLost?.Invoke(loss!); }
            finally { report?.Invoke("Global shortcuts are unavailable because the resident input window closed. Restart WhisperDesk to restore them."); }
        }
    }

    private void AssertOwnerThread()
    {
        if (Environment.CurrentManagedThreadId != _ownerThread)
            throw new InvalidOperationException("Resident input must be accessed on its owning thread.");
    }
}
