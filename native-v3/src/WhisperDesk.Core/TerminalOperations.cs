namespace WhisperDesk.Core;

/// <summary>UI handlers acquire a lease before their first await. Closing rejects late work and drains admitted handlers.</summary>
public sealed class TerminalOperations
{
    private readonly object _gate = new();
    private int _active;
    private bool _closing;
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool IsClosing { get { lock (_gate) return _closing; } }
    public IDisposable? Enter()
    {
        lock (_gate) { if (_closing) return null; _active++; return new Lease(this); }
    }
    public Task CloseAsync()
    {
        lock (_gate) { _closing = true; if (_active == 0) _drained.TrySetResult(); return _drained.Task; }
    }
    private sealed class Lease(TerminalOperations owner) : IDisposable
    {
        private TerminalOperations? _owner = owner;
        public void Dispose()
        {
            var current = Interlocked.Exchange(ref _owner, null); if (current is null) return;
            lock (current._gate) { current._active--; if (current._closing && current._active == 0) current._drained.TrySetResult(); }
        }
    }
}
