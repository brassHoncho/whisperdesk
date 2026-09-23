namespace WhisperDesk.Windows;

/// <summary>Frame admission ends at Stop; faults remain observable until native teardown finishes.</summary>
internal sealed class AudioGraphCallbackState
{
    private readonly object _gate = new();
    private Action? _fault;
    private bool _framesOpen, _notificationsOpen, _faulted;

    internal void Monitor(Action fault)
    {
        lock (_gate) { _fault = fault; _notificationsOpen = true; _faulted = false; _framesOpen = false; }
    }
    internal void OpenFrameAdmission() { lock (_gate) _framesOpen = _notificationsOpen && !_faulted; }
    internal void CloseFrameAdmission() { lock (_gate) _framesOpen = false; }
    internal void ProcessFrame(Action readFrame)
    {
        lock (_gate)
        {
            if (!_framesOpen) return;
            try { readFrame(); }
            catch { SignalFault(); }
        }
    }
    internal void SignalFault()
    {
        lock (_gate)
        {
            if (!_notificationsOpen || _faulted) return;
            _faulted = true; _framesOpen = false;
            _fault?.Invoke();
        }
    }
    internal void CompleteTeardown()
    {
        // Same gate drains admitted synchronous frame/fault callbacks before ending this lifetime.
        lock (_gate) { _framesOpen = false; _notificationsOpen = false; _fault = null; }
    }
}
