namespace WhisperDesk_App;

/// <summary>Coalesces launch notifications until the existing UI owner is ready.</summary>
internal sealed class ResidentActivationFlow
{
    private readonly object _gate = new();
    private Func<Action, bool>? _enqueue;
    private Action? _activate;
    private bool _pending;
    private bool _queued;
    private bool _closed;

    internal void Request()
    {
        lock (_gate)
        {
            if (_closed) return;
            _pending = true;
        }
        Schedule();
    }

    internal void Attach(Func<Action, bool> enqueue, Action activate)
    {
        ArgumentNullException.ThrowIfNull(enqueue);
        ArgumentNullException.ThrowIfNull(activate);
        lock (_gate)
        {
            if (_closed) return;
            if (_enqueue is not null) throw new InvalidOperationException("An activation owner is already attached.");
            _enqueue = enqueue;
            _activate = activate;
        }
        Schedule();
    }

    internal void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _pending = false;
            _activate = null;
            _enqueue = null;
        }
    }

    private void Schedule()
    {
        Func<Action, bool>? enqueue;
        lock (_gate)
        {
            if (_closed || !_pending || _queued || _enqueue is null) return;
            _queued = true;
            enqueue = _enqueue;
        }
        var accepted = false;
        try { accepted = enqueue(Deliver); }
        finally
        {
            if (!accepted) lock (_gate) _queued = false;
        }
    }

    private void Deliver()
    {
        Action? activate;
        lock (_gate)
        {
            _queued = false;
            if (_closed || !_pending) return;
            _pending = false;
            activate = _activate;
        }
        activate?.Invoke();
    }
}
