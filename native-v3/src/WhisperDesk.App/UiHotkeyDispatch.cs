using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WhisperDesk.Windows;

namespace WhisperDesk_App;

internal sealed class UiHotkeyDispatcher(DispatcherQueue queue) : IHotkeyDispatcher
{
    private Action? _afterDispatch;
    internal void SetAfterDispatch(Action afterDispatch) => _afterDispatch = afterDispatch;
    public bool TryEnqueue(Action action) => queue.TryEnqueue(() =>
    {
        try { action(); }
        finally { _afterDispatch?.Invoke(); }
    });
}

internal sealed class UiHotkeyTimer : IHotkeyTimer
{
    private readonly DispatcherTimer _timer = new();
    private Action? _tick;
    internal UiHotkeyTimer() => _timer.Tick += (_, _) => _tick?.Invoke();
    public void Start(TimeSpan interval, Action tick) { _tick = tick; _timer.Interval = interval; _timer.Start(); }
    public void Stop() { _timer.Stop(); _tick = null; }
}
