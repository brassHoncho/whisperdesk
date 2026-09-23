using WhisperDesk.Core;
using WhisperDesk.Windows;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class PaletteHotkeyTests
{
    private static readonly nint Handle = (nint)731;

    [Fact]
    public void SameWindowUsesSeparateScopesAndEachCallbackDispatchesOnlyItsOwnRegistration()
    {
        var events = new List<string>();
        var registry = new SharedRegistry();
        var recordingNative = new FakeNative(registry, events, "recording");
        var paletteNative = new FakeNative(registry, events, "palette");
        var dispatcher = new QueuedDispatcher();
        var window = new FakeWindow(events);
        var recordingActions = new List<HotkeyAction>();
        var paletteActions = 0;
        using var host = new ResidentInputHost(dispatcher, new FakeTimer(), () => false,
            () => window, recordingNative, () => 0);

        Assert.True(host.AttachCommands(recordingActions.Add, _ => { }));
        Assert.True(host.AttachPaletteCommands(new FakeTimer(), () => paletteActions++, _ => { }, paletteNative, () => 0));
        host.Service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        host.PaletteService!.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        var recording = Toggle("Ctrl+Alt+Space");
        var palette = Toggle("Ctrl+P");
        Assert.True(host.Service.Activate(recording));
        Assert.True(host.PaletteService.Activate(palette));

        Assert.Equal((nuint)0x5744, recordingNative.SubclassId);
        Assert.Equal((nuint)0x574450, paletteNative.SubclassId);
        Assert.InRange(host.Service.ActiveRegistrationId!.Value, 0x5744, 0xBFFF);
        Assert.InRange(host.PaletteService.ActiveRegistrationId!.Value, 0x3000, 0x3FFF);
        Assert.Equal(Handle, recordingNative.InstalledHandle);
        Assert.Equal(Handle, paletteNative.InstalledHandle);

        recordingNative.Send(host.PaletteService.ActiveRegistrationId.Value, palette.Chord);
        paletteNative.Send(host.Service.ActiveRegistrationId.Value, recording.Chord);
        dispatcher.Drain();
        Assert.Empty(recordingActions);
        Assert.Equal(0, paletteActions);

        recordingNative.Send(host.Service.ActiveRegistrationId.Value, recording.Chord);
        paletteNative.Send(host.PaletteService.ActiveRegistrationId.Value, palette.Chord);
        dispatcher.Drain();
        Assert.Equal(HotkeyActionKind.Toggle, Assert.Single(recordingActions).Kind);
        Assert.Equal(1, paletteActions);
    }

    [Fact]
    public async Task QueuedPaletteCommandIsInvalidatedByDisableAndShutdown()
    {
        var fixture = new ServiceFixture();
        var actions = 0;
        using var service = fixture.Create(_ => actions++);
        Assert.True(service.Install());
        service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        var enabled = Toggle("Ctrl+P");
        Assert.True(service.Activate(enabled));

        fixture.Native.Send(service.ActiveRegistrationId!.Value, enabled.Chord);
        var disabled = enabled with { Enabled = false };
        Assert.True((await service.SaveAsync(disabled, _ => Task.CompletedTask, () => false)).Saved);
        fixture.Dispatcher.Drain();
        Assert.Equal(0, actions);

        Assert.True((await service.SaveAsync(enabled, _ => Task.CompletedTask, () => false)).Saved);
        fixture.Native.Send(service.ActiveRegistrationId!.Value, enabled.Chord);
        service.Dispose();
        fixture.Dispatcher.Drain();
        Assert.Equal(0, actions);
    }

    [Fact]
    public async Task CandidateRegistrationOrPersistenceFailureKeepsPreviousPaletteBinding()
    {
        var fixture = new ServiceFixture();
        var actions = 0;
        using var service = fixture.Create(_ => actions++);
        Assert.True(service.Install());
        service.SetRecorderActionAdmission(HotkeyRecorderActionAdmission.CanStart);
        var previous = Toggle("Ctrl+P");
        Assert.True(service.Activate(previous));
        var previousId = service.ActiveRegistrationId;

        fixture.Registry.Reserve(Toggle("Ctrl+K"));
        var registrationFailure = await service.SaveAsync(Toggle("Ctrl+K"), _ => Task.CompletedTask, () => false);
        Assert.False(registrationFailure.Saved);
        Assert.Equal(previous, service.CurrentSettings);
        Assert.Equal(previousId, service.ActiveRegistrationId);

        var persistenceFailure = await service.SaveAsync(Toggle("Ctrl+L"),
            _ => Task.FromException(new IOException("write failed")), () => false);
        Assert.False(persistenceFailure.Saved);
        Assert.Equal(previous, service.CurrentSettings);
        Assert.Equal(previousId, service.ActiveRegistrationId);

        fixture.Native.Send(previousId!.Value, previous.Chord);
        fixture.Dispatcher.Drain();
        Assert.Equal(1, actions);
    }

    [Fact]
    public async Task PaletteRejectsHoldAndHostRejectsEnabledCrossScopeConflictsBeforePersistence()
    {
        var events = new List<string>();
        var registry = new SharedRegistry();
        var recordingNative = new FakeNative(registry, events, "recording");
        var paletteNative = new FakeNative(registry, events, "palette");
        using var host = new ResidentInputHost(new QueuedDispatcher(), new FakeTimer(), () => false,
            () => new FakeWindow(events), recordingNative, () => 0);
        Assert.True(host.AttachCommands(_ => { }, _ => { }));
        Assert.True(host.AttachPaletteCommands(new FakeTimer(), () => { }, _ => { }, paletteNative, () => 0));
        var shared = Toggle("Ctrl+P");
        Assert.True(host.Service.Activate(shared));

        var attemptsBeforeConflict = paletteNative.RegisterAttempts;
        var palettePersists = 0;
        var conflict = await host.PaletteService!.SaveAsync(shared,
            _ => { palettePersists++; return Task.CompletedTask; }, () => false);
        Assert.False(conflict.Saved);
        Assert.Equal(0, palettePersists);
        Assert.Equal(attemptsBeforeConflict, paletteNative.RegisterAttempts);
        var disabled = await host.PaletteService.SaveAsync(shared with { Enabled = false },
            _ => { palettePersists++; return Task.CompletedTask; }, () => false);
        Assert.True(disabled.Saved);
        Assert.Equal(1, palettePersists);
        var hold = await host.PaletteService.SaveAsync(shared with { Mode = RecordingShortcutMode.Hold },
            _ => { palettePersists++; return Task.CompletedTask; }, () => false);
        Assert.False(hold.Saved);
        Assert.Equal(1, palettePersists);
        Assert.Equal(attemptsBeforeConflict, paletteNative.RegisterAttempts);

        Assert.True((await host.PaletteService.SaveAsync(Toggle("Ctrl+K"),
            _ => { palettePersists++; return Task.CompletedTask; }, () => false)).Saved);
        var recordingAttempts = recordingNative.RegisterAttempts;
        var recordingPersists = 0;
        var reverseConflict = await host.Service.SaveAsync(Toggle("Ctrl+K"),
            _ => { recordingPersists++; return Task.CompletedTask; }, () => false);
        Assert.False(reverseConflict.Saved);
        Assert.Equal(0, recordingPersists);
        Assert.Equal(recordingAttempts, recordingNative.RegisterAttempts);
    }

    [Fact]
    public void HostStopsBothShortcutScopesBeforeDestroyingResidentWindow()
    {
        var events = new List<string>();
        var registry = new SharedRegistry();
        var recordingNative = new FakeNative(registry, events, "recording");
        var paletteNative = new FakeNative(registry, events, "palette");
        var window = new FakeWindow(events);
        var host = new ResidentInputHost(new QueuedDispatcher(), new FakeTimer(), () => false,
            () => window, recordingNative, () => 0);
        Assert.True(host.AttachCommands(_ => { }, _ => { }));
        Assert.True(host.AttachPaletteCommands(new FakeTimer(), () => { }, _ => { }, paletteNative, () => 0));
        Assert.True(host.Service.Activate(Toggle("Ctrl+P")));
        Assert.True(host.PaletteService!.Activate(Toggle("Ctrl+K")));

        host.Dispose();

        var destroy = Assert.Single(events.Select((value, index) => (value, index)),
            entry => entry.value == "destroy-window").index;
        Assert.Contains(events.Take(destroy), entry => entry == "recording-unregister");
        Assert.Contains(events.Take(destroy), entry => entry == "palette-unregister");
        Assert.Contains(events.Take(destroy), entry => entry == "recording-remove-subclass");
        Assert.Contains(events.Take(destroy), entry => entry == "palette-remove-subclass");
        Assert.DoesNotContain(events.Skip(destroy + 1), entry => entry.Contains("unregister", StringComparison.Ordinal));
    }

    private static RecordingShortcutSettings Toggle(string chord) =>
        new(true, RecordingShortcutChord.Parse(chord), RecordingShortcutMode.Toggle);

    private sealed class ServiceFixture
    {
        internal readonly List<string> Events = [];
        internal readonly SharedRegistry Registry = new();
        internal readonly QueuedDispatcher Dispatcher = new();
        internal FakeNative Native { get; }
        internal ServiceFixture() => Native = new(Registry, Events, "palette");
        internal HotkeyService Create(Action<HotkeyAction> action) => new(
            Handle, Native, Dispatcher, new FakeTimer(), () => 0, action, _ => { },
            HotkeyRegistrationScope.Palette);
    }

    private sealed class SharedRegistry
    {
        private readonly HashSet<(uint Modifiers, int VirtualKey)> _bindings = [];
        private readonly Dictionary<(nint Handle, int Id), (uint Modifiers, int VirtualKey)> _owned = [];

        internal bool Register(nint handle, int id, uint modifiers, int virtualKey)
        {
            var chord = (modifiers, virtualKey);
            if (!_bindings.Add(chord)) return false;
            _owned.Add((handle, id), chord);
            return true;
        }

        internal bool Unregister(nint handle, int id)
        {
            if (!_owned.Remove((handle, id), out var chord)) return false;
            return _bindings.Remove(chord);
        }

        internal void Reserve(RecordingShortcutSettings settings) =>
            _bindings.Add(((uint)settings.Chord.Modifiers | 0x4000u, settings.Chord.VirtualKey));
    }

    private sealed class FakeNative(SharedRegistry registry, List<string> events, string name) : IHotkeyNative
    {
        internal HotkeySubclassCallback? Callback;
        internal nuint SubclassId;
        internal nint InstalledHandle;
        internal int RegisterAttempts;
        internal uint Tick = 100;

        public bool InstallSubclass(nint hwnd, HotkeySubclassCallback callback, nuint subclassId)
        {
            InstalledHandle = hwnd;
            Callback = callback;
            SubclassId = subclassId;
            events.Add($"{name}-install-subclass");
            return true;
        }

        public bool RemoveSubclass(nint hwnd, HotkeySubclassCallback callback, nuint subclassId)
        {
            events.Add($"{name}-remove-subclass");
            return true;
        }

        public bool RegisterHotKey(nint hwnd, int id, uint modifiers, int virtualKey)
        {
            RegisterAttempts++;
            return registry.Register(hwnd, id, modifiers, virtualKey);
        }

        public bool UnregisterHotKey(nint hwnd, int id)
        {
            events.Add($"{name}-unregister");
            return registry.Unregister(hwnd, id);
        }

        public nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam) => 19;
        public uint GetMessageTime() => Tick + 1;
        public uint GetTickCount() => Tick;
        public short GetAsyncKeyState(int virtualKey) => 0;

        internal void Send(int id, RecordingShortcutChord chord)
        {
            var payload = ((long)chord.VirtualKey << 16) | (uint)chord.Modifiers;
            _ = Callback!(Handle, HotkeyService.WmHotkey, id, (nint)payload);
        }
    }

    private sealed class QueuedDispatcher : IHotkeyDispatcher
    {
        private readonly Queue<Action> _queue = new();
        public bool TryEnqueue(Action action) { _queue.Enqueue(action); return true; }
        internal void Drain() { while (_queue.TryDequeue(out var action)) action(); }
    }

    private sealed class FakeTimer : IHotkeyTimer
    {
        public void Start(TimeSpan interval, Action tick) { }
        public void Stop() { }
    }

    private sealed class FakeWindow(List<string> events) : IResidentMessageWindow
    {
        public nint Handle { get; private set; } = PaletteHotkeyTests.Handle;
        public event Action? Destroyed;

        public void Dispose()
        {
            events.Add("destroy-window");
            Handle = 0;
            Destroyed?.Invoke();
        }
    }
}
