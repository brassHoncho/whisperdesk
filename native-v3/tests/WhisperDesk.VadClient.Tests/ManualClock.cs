using System.Threading.Channels;
using Xunit;

namespace WhisperDesk.VadClient.Tests;

internal sealed class ManualClock : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<Timer> _timers = [];
    private readonly Channel<TimeSpan> _created = Channel.CreateUnbounded<TimeSpan>();
    private TimeSpan _now;
    public override DateTimeOffset GetUtcNow() { lock (_gate) return DateTimeOffset.UnixEpoch + _now; }
    internal async Task TimerCreated(TimeSpan expected)
    {
        Assert.Equal(expected, await _created.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
    }
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        lock (_gate)
        {
            var timer = new Timer(this, callback, state, _now + dueTime);
            _timers.Add(timer); _created.Writer.TryWrite(dueTime); return timer;
        }
    }
    internal void Advance(TimeSpan amount)
    {
        Timer[] due;
        lock (_gate) { _now += amount; due = _timers.Where(t => !t.Disposed && t.Due <= _now).ToArray(); foreach (var timer in due) timer.Disposed = true; }
        foreach (var timer in due) timer.Callback(timer.State);
    }
    private sealed class Timer(ManualClock owner, TimerCallback callback, object? state, TimeSpan due) : ITimer
    {
        internal readonly TimerCallback Callback = callback;
        internal readonly object? State = state;
        internal TimeSpan Due = due;
        internal bool Disposed;
        public bool Change(TimeSpan dueTime, TimeSpan newPeriod) { lock (owner._gate) { if (Disposed) return false; Due = owner._now + dueTime; return true; } }
        public void Dispose() { lock (owner._gate) Disposed = true; }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
