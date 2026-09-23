using WhisperDesk.Core;
using WhisperDesk.Windows;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class ResidentInputHostTests
{
    [Fact]
    public void ConstructionAndBridgeInstallationDoNotRegisterUntilExplicitActivation()
    {
        var fixture = new Fixture();
        using var host = fixture.Create();

        Assert.Empty(fixture.Native.RegisterAttempts);
        Assert.False(host.Service.Activate(RecordingShortcutSettings.Default));
        Assert.True(host.AttachCommands(fixture.Actions.Add, fixture.Errors.Add));
        Assert.Equal(fixture.Window.Handle, fixture.Native.InstalledHandle);
        Assert.Empty(fixture.Native.RegisterAttempts);

        Assert.True(host.Service.Activate(RecordingShortcutSettings.Default));
        Assert.Equal(fixture.Window.Handle, Assert.Single(fixture.Native.RegisterAttempts).Handle);
        Assert.Throws<InvalidOperationException>(() => host.AttachCommands(_ => { }, _ => { }));
    }

    [Fact]
    public void ShortcutRemainsInertUntilReadinessExplicitlyAdmitsIt()
    {
        var fixture = new Fixture();
        using var host = fixture.Create();
        Assert.True(host.AttachCommands(fixture.Actions.Add, fixture.Errors.Add));
        Assert.True(host.Service.Activate(RecordingShortcutSettings.Default));

        fixture.QueueHotkey(host);
        fixture.Dispatcher.Drain();
        Assert.Empty(fixture.Actions);

        host.Service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        fixture.QueueHotkey(host);
        fixture.Dispatcher.Drain();
        Assert.Equal(HotkeyActionKind.Toggle, Assert.Single(fixture.Actions).Kind);
    }

    [Fact]
    public void QueuedShortcutCannotCrossClosingOrStopBoundary()
    {
        var fixture = new Fixture();
        using var host = fixture.Create();
        Assert.True(host.AttachCommands(fixture.Actions.Add, fixture.Errors.Add));
        Assert.True(host.Service.Activate(RecordingShortcutSettings.Default));
        host.Service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);

        fixture.QueueHotkey(host);
        fixture.Closing = true;
        fixture.Dispatcher.Drain();
        Assert.Empty(fixture.Actions);

        fixture.Closing = false;
        fixture.QueueHotkey(host);
        host.StopShortcuts();
        fixture.Dispatcher.Drain();
        Assert.Empty(fixture.Actions);
        Assert.True(host.ShortcutsStopped);
        Assert.Equal(0, fixture.Window.DisposeCalls);
    }

    [Fact]
    public void DisposeStopsServiceBeforeDestroyingWindow()
    {
        var events = new List<string>();
        var fixture = new Fixture(events);
        var host = fixture.Create();
        Assert.True(host.AttachCommands(fixture.Actions.Add, fixture.Errors.Add));
        Assert.True(host.Service.Activate(RecordingShortcutSettings.Default));

        host.Dispose();

        Assert.True(host.ShortcutsStopped);
        Assert.Equal(new[] { "unregister", "remove-subclass", "destroy-window" }, events);
        Assert.Equal(0, fixture.Window.Handle);
    }

    [Fact]
    public void FailedWindowDestructionPreservesHandleAndCanBeRetried()
    {
        var fixture = new Fixture();
        var host = fixture.Create();
        fixture.Window.FailDisposals = 1;

        Assert.Throws<InvalidOperationException>(host.Dispose);
        Assert.True(host.ShortcutsStopped);
        Assert.NotEqual(0, fixture.Window.Handle);
        Assert.Equal(1, fixture.Window.DisposeCalls);

        host.Dispose();
        Assert.Equal(0, fixture.Window.Handle);
        Assert.Equal(2, fixture.Window.DisposeCalls);
    }

    [Fact]
    public void FailedHandlerInstallationCannotActivateOrRegister()
    {
        var fixture = new Fixture();
        fixture.Native.InstallSucceeds = false;
        using var host = fixture.Create();

        Assert.False(host.AttachCommands(fixture.Actions.Add, fixture.Errors.Add));
        Assert.False(host.HandlerInstalled);
        Assert.False(host.Service.Activate(RecordingShortcutSettings.Default));
        Assert.Empty(fixture.Native.RegisterAttempts);
        Assert.Contains(fixture.Errors, error => error.Contains("handler", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void UnexpectedWindowDestructionBeforeBridgePermanentlyRejectsAttachment()
    {
        var fixture = new Fixture();
        using var host = fixture.Create();

        fixture.Window.DestroyUnexpectedly();

        Assert.Equal(0, host.Handle);
        Assert.True(host.ShortcutsStopped);
        Assert.False(host.HandlerInstalled);
        Assert.Throws<InvalidOperationException>(() => host.AttachCommands(fixture.Actions.Add, fixture.Errors.Add));
        Assert.Empty(fixture.Native.RegisterAttempts);
    }

    [Fact]
    public void UnexpectedWindowDestructionStopsActiveShortcutAndRejectsQueuedCommand()
    {
        var fixture = new Fixture();
        using var host = fixture.Create();
        Assert.True(host.AttachCommands(fixture.Actions.Add, fixture.Errors.Add));
        Assert.True(host.Service.Activate(RecordingShortcutSettings.Default));
        host.Service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        fixture.QueueHotkey(host);

        fixture.Window.DestroyUnexpectedly();
        fixture.Dispatcher.Drain();

        Assert.True(host.ShortcutsStopped);
        Assert.False(host.HandlerInstalled);
        Assert.Empty(fixture.Actions);
        Assert.Contains(fixture.Errors, error => error.Contains("resident input window closed", StringComparison.OrdinalIgnoreCase));
        Assert.Throws<InvalidOperationException>(() => host.AttachCommands(_ => { }, _ => { }));
    }

    [Fact]
    public void WindowLossWithUnboundHoldTicketDoesNotAuthorizeArbitraryRecorderAction()
    {
        var fixture = new Fixture();
        using var host = fixture.Create();
        var losses = new List<HotkeyInputLoss>();
        Assert.True(host.AttachCommands(fixture.Actions.Add, fixture.Errors.Add, losses.Add));
        fixture.ActivateHold(host);
        var ticket = Assert.Single(fixture.Actions).Ticket;

        fixture.DestroyThroughNative(host);

        var loss = Assert.Single(losses);
        Assert.Same(ticket, loss.Ticket);
        Assert.Null(loss.RecordingId);
        Assert.Null(loss.AttemptId);
        Assert.Equal(HoldRecorderAction.None, loss.ActionFor(
            new(Guid.NewGuid(), Guid.NewGuid(), SessionState.Recording, 1)));
    }

    [Fact]
    public void WindowLossPreservesExactBoundRecorderAndDeliversOnce()
    {
        var fixture = new Fixture();
        using var host = fixture.Create();
        var losses = new List<HotkeyInputLoss>();
        Assert.True(host.AttachCommands(fixture.Actions.Add, fixture.Errors.Add, losses.Add));
        fixture.ActivateHold(host);
        var ticket = Assert.Single(fixture.Actions).Ticket!;
        var starting = new RecorderSnapshot(Guid.NewGuid(), Guid.NewGuid(), SessionState.Starting, 1);
        Assert.True(host.Service.BindRecorder(ticket, starting));

        fixture.DestroyThroughNative(host);
        fixture.Window.DestroyUnexpectedly();

        var loss = Assert.Single(losses);
        Assert.Same(ticket, loss.Ticket);
        Assert.Equal(starting.RecordingId, loss.RecordingId);
        Assert.Equal(starting.AttemptId, loss.AttemptId);
        Assert.Equal(HoldRecorderAction.Cancel, loss.ActionFor(starting));
        Assert.Equal(HoldRecorderAction.Stop, loss.ActionFor(starting with { State = SessionState.Recording }));
    }

    [Fact]
    public void InputLossRequiresExactActiveRecorderIdentityAndNeverActsForManualOrCompletedSession()
    {
        var fixture = new Fixture();
        using var host = fixture.Create();
        Assert.True(host.AttachCommands(fixture.Actions.Add, fixture.Errors.Add));
        fixture.ActivateHold(host);
        var ticket = Assert.Single(fixture.Actions).Ticket!;
        var recordingId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var loss = new HotkeyInputLoss(ticket, recordingId, attemptId);
        var exact = new RecorderSnapshot(recordingId, attemptId, SessionState.Recording, 1);

        Assert.Equal(HoldRecorderAction.None, loss.ActionFor(exact with { RecordingId = Guid.NewGuid() }));
        Assert.Equal(HoldRecorderAction.None, loss.ActionFor(exact with { AttemptId = Guid.NewGuid() }));
        Assert.Equal(HoldRecorderAction.None, loss.ActionFor(exact with { State = SessionState.Completed }));
        Assert.Equal(HoldRecorderAction.None, new HotkeyInputLoss(null, recordingId, attemptId).ActionFor(exact));
    }

    [Fact]
    public void NormalDisposeDoesNotReportInputLoss()
    {
        var fixture = new Fixture();
        var host = fixture.Create();
        var losses = new List<HotkeyInputLoss>();
        Assert.True(host.AttachCommands(fixture.Actions.Add, fixture.Errors.Add, losses.Add));

        host.Dispose();

        Assert.Empty(losses);
    }

    private sealed class Fixture
    {
        internal const nint Handle = 0x4567;
        internal readonly FakeNative Native;
        internal readonly FakeDispatcher Dispatcher = new();
        internal readonly FakeTimer Timer = new();
        internal readonly FakeWindow Window;
        internal readonly List<HotkeyAction> Actions = [];
        internal readonly List<string> Errors = [];
        internal bool Closing;

        internal Fixture(List<string>? events = null)
        {
            var sequence = events ?? [];
            Native = new(sequence);
            Window = new(sequence);
        }

        internal ResidentInputHost Create() => new(
            Dispatcher, Timer, () => Closing, () => Window, Native, () => 0);

        internal void QueueHotkey(ResidentInputHost host)
        {
            Native.Tick++;
            Native.MessageTime = Native.Tick;
            var settings = host.Service.CurrentSettings!;
            var payload = (nint)(((long)settings.Chord.VirtualKey << 16) | (uint)settings.Chord.Modifiers);
            Native.Callback!(Window.Handle, HotkeyService.WmHotkey, host.Service.ActiveRegistrationId!.Value, payload);
        }

        internal void ActivateHold(ResidentInputHost host)
        {
            var settings = RecordingShortcutSettings.Default with { Mode = RecordingShortcutMode.Hold };
            Assert.True(host.Service.Activate(settings));
            host.Service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
            Native.KeysDown = true;
            QueueHotkey(host);
            Dispatcher.Drain();
        }

        internal void DestroyThroughNative(ResidentInputHost host)
        {
            Native.Callback!(Window.Handle, HotkeyService.WmNcDestroy, 0, 0);
            Window.DestroyUnexpectedly();
        }
    }

    private sealed class FakeWindow(List<string> events) : IResidentMessageWindow
    {
        public nint Handle { get; private set; } = Fixture.Handle;
        public event Action? Destroyed;
        internal int DisposeCalls;
        internal int FailDisposals;

        public void Dispose()
        {
            DisposeCalls++;
            if (FailDisposals-- > 0) throw new InvalidOperationException("destroy failed");
            events.Add("destroy-window");
            DestroyUnexpectedly();
        }

        internal void DestroyUnexpectedly()
        {
            if (Handle == 0) return;
            Handle = 0;
            Destroyed?.Invoke();
        }
    }

    private sealed class FakeNative(List<string> events) : IHotkeyNative
    {
        internal bool InstallSucceeds = true;
        internal nint InstalledHandle;
        internal HotkeySubclassCallback? Callback;
        internal uint Tick = 100;
        internal uint MessageTime;
        internal bool KeysDown;
        internal readonly List<(nint Handle, int Id)> RegisterAttempts = [];

        public bool InstallSubclass(nint hwnd, HotkeySubclassCallback callback, nuint subclassId)
        {
            InstalledHandle = hwnd;
            Callback = callback;
            return InstallSucceeds;
        }

        public bool RemoveSubclass(nint hwnd, HotkeySubclassCallback callback, nuint subclassId)
        {
            events.Add("remove-subclass");
            return true;
        }

        public bool RegisterHotKey(nint hwnd, int id, uint modifiers, int virtualKey)
        {
            RegisterAttempts.Add((hwnd, id));
            return true;
        }

        public bool UnregisterHotKey(nint hwnd, int id)
        {
            events.Add("unregister");
            return true;
        }

        public nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam) => 0;
        public uint GetMessageTime() => MessageTime;
        public uint GetTickCount() => Tick;
        public short GetAsyncKeyState(int virtualKey) => KeysDown ? unchecked((short)0x8000) : (short)0;
    }

    private sealed class FakeDispatcher : IHotkeyDispatcher
    {
        private readonly Queue<Action> _queued = new();
        public bool TryEnqueue(Action action) { _queued.Enqueue(action); return true; }
        internal void Drain() { while (_queued.TryDequeue(out var action)) action(); }
    }

    private sealed class FakeTimer : IHotkeyTimer
    {
        public void Start(TimeSpan interval, Action tick) { }
        public void Stop() { }
    }

}
