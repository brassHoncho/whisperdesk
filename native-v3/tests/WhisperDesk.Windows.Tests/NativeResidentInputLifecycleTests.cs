using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using WhisperDesk.Core;
using WhisperDesk.Windows;
using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class NativeResidentInputLifecycleTests
{
    [Fact]
    public void ResidentInputRetiresOnOwnerThreadAfterRecorderAndLifetimeDrain()
    {
        SingleThreadPump.Run(async () =>
        {
            using var root = new TemporaryRoot();
            var session = new NativeAppSession(root.Path, false, null,
                () => throw new InvalidOperationException("Capture source must not be created."));
            IDisposable? lease = null;
            Task? retirement = null;
            try
            {
                await session.InitializeAsync();
                var dispatcher = new InlineDispatcher();
                var timer = new InertTimer();
                var factoryCalls = 0;
                var host = session.CreateResidentInput(() =>
                {
                    factoryCalls++;
                    return new ResidentInputHost(dispatcher, timer, () => session.Lifetime.IsClosing);
                });
                var ownerThread = Environment.CurrentManagedThreadId;
                Assert.NotEqual(0, host.Handle);
                Assert.True(host.AttachCommands(_ => { }, _ => { }));

                var trayNative = new FakeTrayNative { ReadInputHandle = () => host.Handle };
                var trayFactoryCalls = 0;
                var tray = session.CreateTrayMenu(() =>
                {
                    trayFactoryCalls++;
                    var menu = new ResidentTrayMenu(host.Handle, "fake.ico", dispatcher,
                        () => new TrayMenuState(TrayCommand.StartRecording, true), _ => { }, _ => { },
                        () => session.Lifetime.IsClosing, trayNative, new Win32HotkeyNative());
                    Assert.True(menu.Install());
                    return menu;
                });
                Assert.Equal(1, trayFactoryCalls);
                Assert.True(tray.Available);
                Assert.Equal(1, trayNative.LoadIconCalls);
                Assert.Equal(1, trayNative.AddIconCalls);
                Assert.Equal(1, trayNative.SetVersionCalls);

                var duplicateTrayFactoryCalls = 0;
                Assert.Throws<InvalidOperationException>(() => session.CreateTrayMenu(() =>
                {
                    duplicateTrayFactoryCalls++;
                    throw new InvalidOperationException("A duplicate tray factory must not run.");
                }));
                Assert.Equal(0, duplicateTrayFactoryCalls);

                var settingsVisible = true;
                var visibilityAttention = new List<string>();
                Action reopenSettings = () => settingsVisible = true;
                var settingsVisibility = new NativeSettingsVisibility(
                    () => settingsVisible = false, reopenSettings, visibilityAttention.Add);
                Assert.True(settingsVisibility.TryHide(new(false, true, tray.Available)));
                Assert.False(settingsVisible);
                Assert.False(session.Lifetime.IsClosing);
                Assert.False(session.Recorder.ShutdownCompletion.IsCompleted);
                Assert.Same(host, session.InputHost);
                Assert.Same(tray, session.TrayMenu);
                Assert.True(tray.Available);
                Assert.False(host.ShortcutsStopped);
                Assert.Empty(visibilityAttention);

                reopenSettings();
                Assert.True(settingsVisible);
                Assert.False(session.Lifetime.IsClosing);
                Assert.False(session.Recorder.ShutdownCompletion.IsCompleted);
                Assert.Same(host, session.InputHost);
                Assert.Same(tray, session.TrayMenu);
                Assert.True(tray.Available);
                Assert.False(host.ShortcutsStopped);

                Assert.Throws<InvalidOperationException>(() => session.CreateResidentInput(() =>
                {
                    factoryCalls++;
                    return new ResidentInputHost(dispatcher, timer, () => false);
                }));
                Assert.Equal(1, factoryCalls);

                lease = session.Lifetime.Enter();
                Assert.NotNull(lease);
                retirement = session.RetireResourcesAsync();
                await session.Recorder.ShutdownCompletion.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Equal(ownerThread, Environment.CurrentManagedThreadId);
                Assert.True(host.ShortcutsStopped);
                Assert.NotEqual(0, host.Handle);
                Assert.False(retirement.IsCompleted);

                lease.Dispose();
                lease = null;
                await retirement.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Equal(ownerThread, Environment.CurrentManagedThreadId);
                Assert.Equal(0, host.Handle);
                Assert.Equal(1, trayNative.DeleteIconCalls);
                Assert.NotEqual((nint)0, trayNative.InputHandleAtDelete);
                Assert.Equal(1, trayNative.DestroyIconCalls);
                Assert.Throws<InvalidOperationException>(() => session.CreateResidentInput(() =>
                {
                    factoryCalls++;
                    return new ResidentInputHost(dispatcher, timer, () => false);
                }));
                Assert.Equal(1, factoryCalls);
            }
            finally
            {
                lease?.Dispose();
                retirement ??= session.RetireResourcesAsync();
                await retirement.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }, TimeSpan.FromSeconds(5));
    }

    private sealed class InlineDispatcher : IHotkeyDispatcher
    {
        public bool TryEnqueue(Action action) { action(); return true; }
    }

    private sealed class InertTimer : IHotkeyTimer
    {
        public void Start(TimeSpan interval, Action tick) { }
        public void Stop() { }
    }

    private sealed class FakeTrayNative : ITrayNative
    {
        internal Func<nint>? ReadInputHandle { get; init; }
        internal int LoadIconCalls { get; private set; }
        internal int AddIconCalls { get; private set; }
        internal int SetVersionCalls { get; private set; }
        internal int DeleteIconCalls { get; private set; }
        internal int DestroyIconCalls { get; private set; }
        internal nint InputHandleAtDelete { get; private set; }

        public uint RegisterTaskbarCreatedMessage() => 0xC001;
        public nint LoadIcon(string path) { LoadIconCalls++; return (nint)1; }
        public bool DestroyIcon(nint icon) { DestroyIconCalls++; return true; }
        public bool AddIcon(nint hwnd, uint iconId, uint callbackMessage, nint icon) { AddIconCalls++; return true; }
        public bool SetIconVersion4(nint hwnd, uint iconId) { SetVersionCalls++; return true; }
        public bool DeleteIcon(nint hwnd, uint iconId)
        {
            DeleteIconCalls++;
            InputHandleAtDelete = ReadInputHandle?.Invoke() ?? 0;
            return true;
        }
        public void ReturnFocus(nint hwnd, uint iconId) { }
        public TrayCommand ShowMenu(nint hwnd, uint iconId, IReadOnlyList<TrayMenuItem> items, int x, int y) =>
            throw new InvalidOperationException("The native tray popup must not be called by this lifecycle test.");
    }

    private sealed class TemporaryRoot : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "WhisperDeskNativeResidentInputTests", Guid.NewGuid().ToString("N"));

        internal TemporaryRoot() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }

    private sealed class SingleThreadPump : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

        public override void Post(SendOrPostCallback callback, object? state) => _queue.Add((callback, state));

        internal static void Run(Func<Task> action, TimeSpan timeout)
        {
            ArgumentNullException.ThrowIfNull(action);
            var previous = Current;
            var pump = new SingleThreadPump();
            SetSynchronizationContext(pump);
            var stopwatch = Stopwatch.StartNew();
            try
            {
                var task = action();
                while (!task.IsCompleted)
                {
                    var remaining = timeout - stopwatch.Elapsed;
                    if (remaining <= TimeSpan.Zero || !pump._queue.TryTake(out var work, remaining))
                        throw new TimeoutException("The resident input lifecycle did not settle within the test deadline.");
                    work.Callback(work.State);
                }
                task.GetAwaiter().GetResult();
            }
            finally
            {
                SetSynchronizationContext(previous);
                pump._queue.Dispose();
            }
        }
    }
}
