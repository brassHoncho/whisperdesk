namespace WhisperDesk.Core.Tests;

internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _utcNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private long _timestamp;
    private Action? _nextRead;

    public override DateTimeOffset GetUtcNow()
    {
        Action? callback;
        DateTimeOffset value;
        lock (_gate)
        {
            value = _utcNow;
            callback = TakeReadCallbackLocked();
        }
        callback?.Invoke();
        return value;
    }

    public override long GetTimestamp()
    {
        Action? callback;
        long value;
        lock (_gate)
        {
            value = _timestamp;
            callback = TakeReadCallbackLocked();
        }
        callback?.Invoke();
        return value;
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(TimerCallback callback, object? state,
        TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan amount)
    {
        AdvanceCore(amount, adjustUtc: true, fireTimers: true);
    }

    public void AdvanceMonotonic(TimeSpan amount) =>
        AdvanceCore(amount, adjustUtc: false, fireTimers: true);

    public void AdvanceMonotonicWithoutFiring(TimeSpan amount) =>
        AdvanceCore(amount, adjustUtc: false, fireTimers: false);

    public void AdjustUtc(TimeSpan amount)
    {
        lock (_gate)
        {
            _utcNow += amount;
        }
    }

    public void FireDueTimers()
    {
        List<(TimerCallback Callback, object? State)> callbacks = [];
        lock (_gate)
            foreach (var timer in _timers.ToArray()) timer.CollectDue(_timestamp, callbacks);

        foreach (var (callback, state) in callbacks) callback(state);
    }

    public int PendingTimerCount
    {
        get
        {
            lock (_gate) return _timers.Count(timer => timer.IsPending);
        }
    }

    public void OnNextClockRead(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_gate)
        {
            if (_nextRead is not null) throw new InvalidOperationException("A clock callback is already armed.");
            _nextRead = callback;
        }
    }

    private void AdvanceCore(TimeSpan amount, bool adjustUtc, bool fireTimers)
    {
        if (amount < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(amount));
        lock (_gate)
        {
            if (adjustUtc) _utcNow += amount;
            _timestamp += amount.Ticks;
        }
        if (fireTimers) FireDueTimers();
    }

    private Action? TakeReadCallbackLocked()
    {
        var callback = _nextRead;
        _nextRead = null;
        return callback;
    }

    private sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private bool _disposed;
        private long _next = long.MaxValue;
        private long _period;

        internal ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
            lock (_owner._gate) _owner._timers.Add(this);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (_owner._gate)
            {
                if (_disposed) return false;
                _next = dueTime == Timeout.InfiniteTimeSpan
                    ? long.MaxValue
                    : checked(_owner._timestamp + Math.Max(0, dueTime.Ticks));
                _period = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
                return true;
            }
        }

        internal void CollectDue(long now, List<(TimerCallback, object?)> callbacks)
        {
            if (_disposed || _next > now) return;
            callbacks.Add((_callback, _state));
            _next = _period > 0 ? checked(now + _period) : long.MaxValue;
        }

        internal bool IsPending => !_disposed && _next != long.MaxValue;

        public void Dispose()
        {
            lock (_owner._gate)
            {
                if (_disposed) return;
                _disposed = true;
                _owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
