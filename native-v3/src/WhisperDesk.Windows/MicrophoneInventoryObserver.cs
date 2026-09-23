using Windows.Devices.Enumeration;
using Windows.Media.Devices;

namespace WhisperDesk.Windows;

public sealed record MicrophoneInventorySnapshot(
    IReadOnlyList<MicrophoneChoice> Devices, string? DefaultId, bool CheckSucceeded);

internal interface IMicrophoneInventoryNotifications
{
    bool IsWatching { get; }
    void Start(Action changed);
    void Stop();
}

/// <summary>Event-driven, single-flight device enumeration. Never opens audio capture.</summary>
public sealed class MicrophoneInventoryObserver
{
    private readonly object _gate = new();
    private readonly IHotkeyDispatcher _dispatcher;
    private readonly IMicrophoneInventoryNotifications _notifications;
    private readonly Func<CancellationToken, Task<MicrophoneInventorySnapshot>> _enumerate;
    private readonly Action<MicrophoneInventorySnapshot> _publish;
    private readonly CancellationTokenSource _closed = new();
    private Task _worker = Task.CompletedTask;
    private bool _running;
    private bool _stopped;
    private bool _watching;
    private bool _retryNotifications;
    private Task? _stopCompletion;
    private long _revision;

    public static MicrophoneInventoryObserver Create(IHotkeyDispatcher dispatcher,
        Action<MicrophoneInventorySnapshot> publish) =>
        new(dispatcher, new WindowsNotifications(), EnumerateAsync, publish);

    internal MicrophoneInventoryObserver(IHotkeyDispatcher dispatcher, IMicrophoneInventoryNotifications notifications,
        Func<CancellationToken, Task<MicrophoneInventorySnapshot>> enumerate, Action<MicrophoneInventorySnapshot> publish)
    {
        _dispatcher = dispatcher;
        _notifications = notifications;
        _enumerate = enumerate;
        _publish = publish;
    }

    public Task RefreshAsync() => RequestRefresh(retryNotifications: true);

    private Task RequestRefresh(bool retryNotifications)
    {
        lock (_gate)
        {
            if (_stopped) return Task.CompletedTask;
            _retryNotifications |= retryNotifications;
            ++_revision;
            if (_running) return _worker;
            _running = true;
            // Publish the task before native callbacks can request another refresh.
            return _worker = Task.Run(RunAsync);
        }
    }

    private async Task RunAsync()
    {
        var released = false;
        try
        {
            while (true)
            {
                long revision;
                lock (_gate)
                {
                    if (_stopped) return;
                    revision = _revision;
                }
                MicrophoneInventorySnapshot snapshot;
                try
                {
                    lock (_gate)
                    {
                        if (_stopped) return;
                        var retry = _retryNotifications;
                        _retryNotifications = false;
                        if ((!_watching || !_notifications.IsWatching) && retry)
                        {
                            _notifications.Stop();
                            _watching = false;
                            _notifications.Start(() => { _ = RequestRefresh(retryNotifications: false); });
                            _watching = true;
                        }
                        if (!_watching || !_notifications.IsWatching)
                            throw new InvalidOperationException("Microphone notifications are unavailable; refresh to retry.");
                    }
                    snapshot = await _enumerate(_closed.Token).ConfigureAwait(false);
                    snapshot = snapshot with { Devices = Array.AsReadOnly(snapshot.Devices.ToArray()) };
                }
                catch (OperationCanceledException) when (_closed.IsCancellationRequested) { return; }
                catch { snapshot = new(Array.Empty<MicrophoneChoice>(), null, false); }

                var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!_dispatcher.TryEnqueue(() =>
                {
                    try
                    {
                        lock (_gate)
                        {
                            if (!_stopped && revision == _revision) _publish(snapshot);
                        }
                        delivered.TrySetResult();
                    }
                    catch (Exception error) { delivered.TrySetException(error); }
                })) return;
                await delivered.Task.WaitAsync(_closed.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_stopped || revision == _revision)
                    {
                        _running = false;
                        released = true;
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        finally
        {
            if (!released) lock (_gate) _running = false;
        }
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            if (_stopped) return _stopCompletion!;
            _stopped = true;
            ++_revision;
            Exception? failure = null;
            try { _closed.Cancel(); }
            catch (Exception error) { failure = error; }
            // Windows stops callbacks asynchronously; detached callbacks and queued
            // publications still check the terminal flag before touching state.
            try { _notifications.Stop(); }
            catch (Exception error) { failure ??= error; }
            return _stopCompletion = FinishStopAsync(_worker, failure);
        }
    }

    private async Task FinishStopAsync(Task worker, Exception? failure)
    {
        try
        {
            await worker.ConfigureAwait(false);
            if (failure is not null) throw new InvalidOperationException("Microphone notification cleanup failed.", failure);
        }
        finally { _closed.Dispose(); }
    }

    private static async Task<MicrophoneInventorySnapshot> EnumerateAsync(CancellationToken token)
    {
        var devices = await DeviceInformation.FindAllAsync(MediaDevice.GetAudioCaptureSelector()).AsTask(token);
        token.ThrowIfCancellationRequested();
        string? defaultId = null;
        try { defaultId = MediaDevice.GetDefaultAudioCaptureId(AudioDeviceRole.Default); }
        catch { }
        return new(devices.Where(device => device.IsEnabled)
            .Select(device => new MicrophoneChoice(device.Id, device.Name)).ToArray(), defaultId, true);
    }

    private sealed class WindowsNotifications : IMicrophoneInventoryNotifications
    {
        private DeviceWatcher? _watcher;
        private Action? _changed;
        public bool IsWatching => _watcher?.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted;

        public void Start(Action changed)
        {
            _changed = changed;
            _watcher = DeviceInformation.CreateWatcher(MediaDevice.GetAudioCaptureSelector());
            _watcher.Added += Added;
            _watcher.Removed += Updated;
            _watcher.Updated += Updated;
            _watcher.EnumerationCompleted += Completed;
            _watcher.Stopped += Completed;
            try { _watcher.Start(); }
            catch { Stop(); throw; }
        }

        public void Stop()
        {
            _changed = null;
            if (_watcher is not { } watcher) return;
            _watcher = null;
            watcher.Added -= Added;
            watcher.Removed -= Updated;
            watcher.Updated -= Updated;
            watcher.EnumerationCompleted -= Completed;
            watcher.Stopped -= Completed;
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) watcher.Stop();
        }

        private void Added(DeviceWatcher sender, DeviceInformation args) => _changed?.Invoke();
        private void Updated(DeviceWatcher sender, DeviceInformationUpdate args) => _changed?.Invoke();
        private void Completed(DeviceWatcher sender, object args) => _changed?.Invoke();
    }
}
