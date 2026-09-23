using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using WhisperDesk.Core;
using WhisperDesk.Windows;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class MicrophoneInventoryObserverTests
{
    [Fact]
    public async Task Device_event_burst_keeps_only_one_enumeration_in_flight()
    {
        var dispatcher = new QueuedDispatcher();
        var notifications = new FakeNotifications();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<MicrophoneInventorySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var active = 0;
        var maximumActive = 0;
        var observer = new MicrophoneInventoryObserver(dispatcher, notifications, async token =>
        {
            var nowActive = Interlocked.Increment(ref active);
            Interlocked.CompareExchange(ref maximumActive, nowActive, 0);
            Interlocked.Increment(ref calls);
            entered.TrySetResult(true);
            try { return await release.Task.WaitAsync(token); }
            finally { Interlocked.Decrement(ref active); }
        }, _ => { });

        _ = observer.RefreshAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        notifications.Trigger();
        notifications.Trigger();
        notifications.Trigger();

        Assert.Equal(1, calls);
        Assert.Equal(1, maximumActive);

        release.SetResult(Snapshot("first"));
        await dispatcher.WaitForItemAsync();
        await observer.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Superseded_result_is_ignored_and_latest_result_publishes_on_dispatcher()
    {
        var dispatcher = new QueuedDispatcher();
        var notifications = new FakeNotifications();
        var entered = new ConcurrentQueue<TaskCompletionSource<MicrophoneInventorySnapshot>>();
        var published = new List<MicrophoneInventorySnapshot>();
        var observer = new MicrophoneInventoryObserver(dispatcher, notifications, token =>
        {
            var release = new TaskCompletionSource<MicrophoneInventorySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            entered.Enqueue(release);
            return release.Task.WaitAsync(token);
        }, snapshot => published.Add(snapshot));

        _ = observer.RefreshAsync();
        var first = await WaitForEnumerationAsync(entered);
        _ = observer.RefreshAsync();
        first.SetResult(Snapshot("stale"));
        await dispatcher.WaitForItemAsync();
        dispatcher.RunOne();
        Assert.Empty(published);

        var second = await WaitForEnumerationAsync(entered);
        second.SetResult(Snapshot("latest"));
        await dispatcher.WaitForItemAsync();
        Assert.Empty(published);
        dispatcher.RunOne();
        Assert.Single(published);
        Assert.Equal("latest", published[0].Devices[0].Id);

        await observer.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Enumeration_failure_publishes_failure_then_later_refresh_succeeds()
    {
        var dispatcher = new QueuedDispatcher();
        var notifications = new FakeNotifications();
        var releases = new ConcurrentQueue<TaskCompletionSource<MicrophoneInventorySnapshot>>();
        var published = new List<MicrophoneInventorySnapshot>();
        var observer = new MicrophoneInventoryObserver(dispatcher, notifications, token =>
        {
            var release = new TaskCompletionSource<MicrophoneInventorySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            releases.Enqueue(release);
            return release.Task.WaitAsync(token);
        }, snapshot => published.Add(snapshot));

        _ = observer.RefreshAsync();
        var failed = await WaitForEnumerationAsync(releases);
        failed.SetException(new InvalidOperationException("synthetic enumeration failure"));
        await dispatcher.WaitForItemAsync();
        dispatcher.RunOne();
        Assert.False(published[0].CheckSucceeded);

        _ = observer.RefreshAsync();
        var recovered = await WaitForEnumerationAsync(releases);
        recovered.SetResult(Snapshot("recovered"));
        await dispatcher.WaitForItemAsync();
        dispatcher.RunOne();
        Assert.Equal(2, published.Count);
        Assert.True(published[1].CheckSucceeded);
        Assert.Equal("recovered", published[1].Devices[0].Id);

        await observer.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Aborted_watcher_publishes_failure_and_explicit_refresh_restarts_it()
    {
        var dispatcher = new QueuedDispatcher();
        var notifications = new FakeNotifications();
        var releases = new ConcurrentQueue<TaskCompletionSource<MicrophoneInventorySnapshot>>();
        var published = new List<MicrophoneInventorySnapshot>();
        var observer = new MicrophoneInventoryObserver(dispatcher, notifications, token =>
        {
            var release = new TaskCompletionSource<MicrophoneInventorySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            releases.Enqueue(release);
            return release.Task.WaitAsync(token);
        }, snapshot => published.Add(snapshot));

        _ = observer.RefreshAsync();
        var initial = await WaitForEnumerationAsync(releases);
        initial.SetResult(Snapshot("initial"));
        await dispatcher.WaitForItemAsync();
        dispatcher.RunOne();

        notifications.AbortWatching();
        notifications.Trigger();
        await dispatcher.WaitForItemAsync();
        dispatcher.RunOne();
        Assert.False(published[1].CheckSucceeded);

        _ = observer.RefreshAsync();
        var recovered = await WaitForEnumerationAsync(releases);
        recovered.SetResult(Snapshot("restarted"));
        await dispatcher.WaitForItemAsync();
        dispatcher.RunOne();
        Assert.True(published[2].CheckSucceeded);
        Assert.Equal("restarted", published[2].Devices[0].Id);
        Assert.Equal(2, notifications.StartCount);

        await observer.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Stop_during_pending_enumeration_cancels_and_prevents_late_publication()
    {
        var dispatcher = new QueuedDispatcher();
        var notifications = new FakeNotifications();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = 0;
        var observer = new MicrophoneInventoryObserver(dispatcher, notifications, async token =>
        {
            entered.SetResult(true);
            try { return await Task.Delay(Timeout.InfiniteTimeSpan, token).ContinueWith(_ => Snapshot("late")); }
            finally { if (token.IsCancellationRequested) cancelled.TrySetResult(true); }
        }, _ => Interlocked.Increment(ref published));

        _ = observer.RefreshAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await observer.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, published);
        Assert.True(notifications.StopCount >= 1);
    }

    [Fact]
    public async Task Queued_publication_is_suppressed_after_stop()
    {
        var dispatcher = new QueuedDispatcher();
        var notifications = new FakeNotifications();
        var published = 0;
        var observer = new MicrophoneInventoryObserver(
            dispatcher,
            notifications,
            _ => Task.FromResult(Snapshot("queued")),
            _ => Interlocked.Increment(ref published));

        _ = observer.RefreshAsync();
        await dispatcher.WaitForItemAsync();
        await observer.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        dispatcher.RunOne();

        Assert.Equal(0, published);
    }

    [Fact]
    public async Task Session_keeps_saved_microphone_and_captured_inputs_stable_across_reconnect()
    {
        using var root = new TemporaryRoot();
        var seed = new NativeStore(new AppPaths(root.Path));
        await seed.InitializeAsync();
        var saved = new RecorderConfiguration(
            "WhisperCpp", "synthetic-cli.exe", "synthetic-model.gguf", new string('b', 64))
            .Settings("saved-microphone");
        foreach (var setting in saved) await seed.SetSettingAsync(setting.Key, setting.Value);

        var sourceCreations = 0;
        var session = new NativeAppSession(root.Path, false, null, () =>
        {
            sourceCreations++;
            return new NoopRecorderSource();
        });
        await session.InitializeAsync();

        var dispatcher = new QueuedDispatcher();
        var notifications = new FakeNotifications();
        var snapshots = new ConcurrentQueue<MicrophoneInventorySnapshot>();
        var observer = session.CreateMicrophoneInventory(publish => new MicrophoneInventoryObserver(
            dispatcher, notifications, _ => Task.FromResult(snapshots.TryDequeue(out var next)
                ? next
                : throw new InvalidOperationException("No microphone snapshot queued.")), publish));

        snapshots.Enqueue(Snapshot("saved-microphone", "other-microphone"));
        var first = observer.RefreshAsync();
        await dispatcher.WaitForItemAsync();
        dispatcher.RunOne();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("saved-microphone", session.RecordingState.SelectedMicrophone!.Id);
        Assert.Equal("saved-microphone", session.RecordingState.RuntimeDraft!.Raw["microphone"]);
        Assert.True(session.RecordingState.TryCaptureInputs(out var captured, out _));
        Assert.Equal("saved-microphone", captured!.MicrophoneId);

        snapshots.Enqueue(Snapshot("other-microphone"));
        var removed = observer.RefreshAsync();
        await dispatcher.WaitForItemAsync();
        dispatcher.RunOne();
        await removed.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(session.RecordingState.SelectedMicrophone);
        Assert.Equal("saved-microphone", session.RecordingState.RuntimeDraft.Raw["microphone"]);

        snapshots.Enqueue(Snapshot("saved-microphone", "other-microphone"));
        var reconnected = observer.RefreshAsync();
        await dispatcher.WaitForItemAsync();
        dispatcher.RunOne();
        await reconnected.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("saved-microphone", session.RecordingState.SelectedMicrophone!.Id);
        Assert.True(session.RecordingState.TryCaptureInputs(out var recaptured, out _));
        Assert.Equal("saved-microphone", recaptured!.MicrophoneId);
        Assert.Equal(0, sourceCreations);

        await session.RetireResourcesAsync();
    }

    [Fact]
    public async Task Stop_failure_is_faulted_asynchronously_and_queued_result_stays_suppressed()
    {
        var dispatcher = new QueuedDispatcher();
        var notifications = new FakeNotifications { ThrowOnStop = true };
        var published = 0;
        var observer = new MicrophoneInventoryObserver(
            dispatcher, notifications, _ => Task.FromResult(Snapshot("late")),
            _ => Interlocked.Increment(ref published));

        _ = observer.RefreshAsync();
        await dispatcher.WaitForItemAsync();
        var stop = observer.StopAsync();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => stop.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("cleanup failed", failure.Message, StringComparison.OrdinalIgnoreCase);
        dispatcher.RunOne();
        Assert.Equal(0, published);
    }

    private static MicrophoneInventorySnapshot Snapshot(params string[] ids) =>
        new(ids.Select(id => new MicrophoneChoice(id, $"Microphone {id}")).ToArray(), ids[0], true);

    private static async Task<TaskCompletionSource<MicrophoneInventorySnapshot>> WaitForEnumerationAsync(
        ConcurrentQueue<TaskCompletionSource<MicrophoneInventorySnapshot>> queue)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (queue.TryDequeue(out var release)) return release;
            await Task.Delay(10);
            if (DateTime.UtcNow >= deadline) break;
        }
        throw new TimeoutException("Enumeration did not start.");
    }

    private sealed class FakeNotifications : IMicrophoneInventoryNotifications
    {
        private Action? _changed;
        public bool IsWatching { get; private set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public bool ThrowOnStop { get; init; }

        public void Start(Action changed) { _changed = changed; IsWatching = true; StartCount++; }
        public void Stop()
        {
            StopCount++;
            _changed = null;
            IsWatching = false;
            if (ThrowOnStop) throw new InvalidOperationException("synthetic notification stop failure");
        }
        public void AbortWatching() => IsWatching = false;
        public void Trigger() => _changed?.Invoke();
    }

    private sealed class QueuedDispatcher : IHotkeyDispatcher
    {
        private readonly ConcurrentQueue<Action> _queue = new();
        private readonly SemaphoreSlim _items = new(0);

        public bool TryEnqueue(Action action)
        {
            _queue.Enqueue(action);
            _items.Release();
            return true;
        }

        public async Task WaitForItemAsync() => await _items.WaitAsync(TimeSpan.FromSeconds(5));
        public void RunOne()
        {
            if (!_queue.TryDequeue(out var action)) throw new InvalidOperationException("No queued action.");
            action();
        }
    }

    private sealed class NoopRecorderSource : IRecorderSource
    {
        public Task StartAsync(string selectedDevice, CaptureSamples samples, Action fault,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Recorder source must not be created or started.");
        public Task StopAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TemporaryRoot : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "WhisperDeskMicrophoneObserverTests", Guid.NewGuid().ToString("N"));

        internal TemporaryRoot() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
