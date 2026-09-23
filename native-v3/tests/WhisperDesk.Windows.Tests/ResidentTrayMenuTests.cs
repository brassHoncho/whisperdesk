using WhisperDesk.Windows;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class ResidentTrayMenuTests
{
    [Fact]
    public void InstallAddsVersionFourIconWithStableIdentity()
    {
        var fixture = new Fixture();
        using var tray = fixture.Create();

        Assert.True(tray.Install());
        Assert.True(tray.Available);
        Assert.Equal((Fixture.Hwnd, ResidentTrayMenu.IconId, ResidentTrayMenu.CallbackMessage, fixture.Native.Icon),
            Assert.Single(fixture.Native.Adds));
        Assert.Equal((Fixture.Hwnd, ResidentTrayMenu.IconId), Assert.Single(fixture.Native.Versions));
    }

    [Theory]
    [InlineData(0x007b, -1, -1)]
    [InlineData(0x0400, -12, 345)]
    [InlineData(0x0401, -12, 345)]
    public void VersionFourCallbacksUsePackedIconIdentityAndCoordinates(uint notification, int expectedX, int expectedY)
    {
        var fixture = new Fixture { State = new(TrayCommand.StartRecording, true) };
        using var tray = fixture.Create();
        Assert.True(tray.Install());
        fixture.Native.Selection = TrayCommand.Settings;

        fixture.SendCallback(notification, ResidentTrayMenu.IconId, x: -12, y: 345);

        Assert.Equal((expectedX, expectedY), Assert.Single(fixture.Native.Points));
        Assert.Empty(fixture.Executed);
        fixture.Dispatcher.Drain();
        Assert.Equal(TrayCommand.Settings, Assert.Single(fixture.Executed));
    }

    [Fact]
    public void CallbackForAnotherIconIsIgnored()
    {
        var fixture = new Fixture();
        using var tray = fixture.Create();
        Assert.True(tray.Install());

        fixture.SendCallback(0x007b, ResidentTrayMenu.IconId + 1, 1, 2);

        Assert.Empty(fixture.Native.Points);
        Assert.Empty(fixture.Executed);
    }

    [Fact]
    public void MenuContainsOnlyRealCommandsSeparatorAndSanitizedDisabledReason()
    {
        var state = new TrayMenuState(TrayCommand.StartRecording, false, "Ctrl+Alt+Space",
            "Model\tmissing & unavailable\r\nChoose Settings");
        var items = state.Items();

        Assert.Equal("Start recording\tCtrl+Alt+Space", items[0].Text);
        Assert.False(items[0].Enabled);
        var reason = items[1];
        Assert.Equal(TrayCommand.None, reason.Command);
        Assert.False(reason.Enabled);
        Assert.False(reason.Separator);
        Assert.DoesNotContain('\t', reason.Text);
        Assert.DoesNotContain('\r', reason.Text);
        Assert.DoesNotContain('\n', reason.Text);
        Assert.Contains("&&", reason.Text);
        Assert.Equal(new[] { TrayCommand.Settings, TrayCommand.Exit },
            items.Where(item => item.Enabled && !item.Separator).Select(item => item.Command));
        Assert.Equal(2, items.Count(item => item.Separator && item.Command == TrayCommand.None));
    }

    [Fact]
    public void ClipboardCommandItemAndAdmissionFollowExplicitEnabledState()
    {
        var enabled = new TrayMenuState(TrayCommand.StartRecording, true, ClipboardEnabled: true);
        var disabled = enabled with { ClipboardEnabled = false };

        var enabledItem = Assert.Single(enabled.Items(), item => item.Command == TrayCommand.Clipboard);
        Assert.True(enabledItem.Enabled);
        Assert.Equal("Clipboard\u2026", enabledItem.Text);
        Assert.True(enabled.Allows(TrayCommand.Clipboard));

        var disabledItem = Assert.Single(disabled.Items(), item => item.Command == TrayCommand.Clipboard);
        Assert.False(disabledItem.Enabled);
        Assert.False(disabled.Allows(TrayCommand.Clipboard));
        Assert.True(disabled.Allows(TrayCommand.Settings));
        Assert.True(disabled.Allows(TrayCommand.Exit));
    }

    [Fact]
    public void PauseShortcutRowUsesExplicitCommandAndCheckedState()
    {
        var active = new TrayMenuState(TrayCommand.StartRecording, true, ClipboardEnabled: true,
            ShortcutsPaused: false, ShortcutPauseEnabled: true);
        var paused = active with { ShortcutsPaused = true };
        var activeItems = active.Items();
        var pausedItems = paused.Items();
        var activeRow = Assert.Single(activeItems, item => item.Command == TrayCommand.PauseShortcuts);
        var pausedRow = Assert.Single(pausedItems, item => item.Command == TrayCommand.ResumeShortcuts);

        Assert.Equal("Pause keyboard shortcuts", activeRow.Text);
        Assert.Equal(activeRow.Text, pausedRow.Text);
        Assert.False(activeRow.Checked);
        Assert.True(pausedRow.Checked);
        Assert.True(active.Allows(TrayCommand.PauseShortcuts));
        Assert.False(active.Allows(TrayCommand.ResumeShortcuts));
        Assert.False(paused.Allows(TrayCommand.PauseShortcuts));
        Assert.True(paused.Allows(TrayCommand.ResumeShortcuts));
        var clipboardIndex = Array.FindIndex(activeItems.ToArray(), item => item.Command == TrayCommand.Clipboard);
        Assert.True(activeItems[clipboardIndex + 1].Separator);
        Assert.Equal(TrayCommand.PauseShortcuts, activeItems[clipboardIndex + 2].Command);
        Assert.Equal(TrayCommand.Settings, activeItems[clipboardIndex + 3].Command);
    }

    [Theory]
    [InlineData(TrayCommand.PauseShortcuts, false, true)]
    [InlineData(TrayCommand.ResumeShortcuts, true, false)]
    public void QueuedShortcutPauseCommandIsRejectedWhenCurrentIntentChanges(
        TrayCommand selected, bool initiallyPaused, bool currentlyPaused)
    {
        var fixture = new Fixture
        {
            State = new(TrayCommand.StartRecording, true, ShortcutsPaused: initiallyPaused, ShortcutPauseEnabled: true)
        };
        using var tray = fixture.Create();
        Assert.True(tray.Install());
        fixture.Native.Selection = selected;
        fixture.SendCallback(0x007b, ResidentTrayMenu.IconId, 0, 0);
        fixture.State = fixture.State with { ShortcutsPaused = currentlyPaused };

        fixture.Dispatcher.Drain();

        Assert.Empty(fixture.Executed);
    }

    [Fact]
    public void NestedPopupIsIgnoredAndCommandDispatchStartsAfterPopupReturns()
    {
        var fixture = new Fixture();
        using var tray = fixture.Create();
        Assert.True(tray.Install());
        fixture.Native.Selection = TrayCommand.Settings;
        fixture.Native.DuringMenu = () => fixture.SendCallback(0x007b, ResidentTrayMenu.IconId, 7, 8);

        fixture.SendCallback(0x007b, ResidentTrayMenu.IconId, 3, 4);

        Assert.Single(fixture.Native.Points);
        Assert.False(fixture.Native.CommandRanInsidePopup);
        Assert.Empty(fixture.Executed);
        fixture.Dispatcher.Drain();
        Assert.Equal(TrayCommand.Settings, Assert.Single(fixture.Executed));
    }

    [Theory]
    [InlineData(TrayCommand.StartRecording, TrayCommand.StopRecording)]
    [InlineData(TrayCommand.StopRecording, TrayCommand.StartRecording)]
    public void QueuedRecordingCommandIsRejectedWhenCurrentIntentChanges(TrayCommand selected, TrayCommand current)
    {
        var fixture = new Fixture { State = new(selected, true) };
        using var tray = fixture.Create();
        Assert.True(tray.Install());
        fixture.Native.Selection = selected;
        fixture.SendCallback(0x007b, ResidentTrayMenu.IconId, 0, 0);
        fixture.State = new(current, true);

        fixture.Dispatcher.Drain();

        Assert.Empty(fixture.Executed);
    }

    [Fact]
    public void ForgedDisabledSelectionIsIgnoredBeforeDispatch()
    {
        var fixture = new Fixture { State = new(TrayCommand.StartRecording, false, UnavailableReason: "Not ready") };
        using var tray = fixture.Create();
        Assert.True(tray.Install());
        fixture.Native.Selection = TrayCommand.StartRecording;

        fixture.SendCallback(0x007b, ResidentTrayMenu.IconId, 0, 0);
        fixture.Dispatcher.Drain();

        Assert.Empty(fixture.Executed);
        Assert.Equal(0, fixture.Dispatcher.Pending);
    }

    [Fact]
    public void ExplorerRestartReaddsSameIdentityAndRenegotiatesVersion()
    {
        var fixture = new Fixture();
        using var tray = fixture.Create();
        Assert.True(tray.Install());

        fixture.Messages.Callback!(Fixture.Hwnd, fixture.Native.TaskbarCreated, 0, 0);

        Assert.Equal(2, fixture.Native.Adds.Count);
        Assert.All(fixture.Native.Adds, add =>
        {
            Assert.Equal(Fixture.Hwnd, add.Hwnd);
            Assert.Equal(ResidentTrayMenu.IconId, add.Id);
        });
        Assert.Equal(2, fixture.Native.Versions.Count);
    }

    [Fact]
    public void QueuedCommandIsInvalidatedByExplorerRestartOrShutdown()
    {
        var fixture = new Fixture();
        using var tray = fixture.Create();
        Assert.True(tray.Install());
        fixture.Native.Selection = TrayCommand.Settings;
        fixture.SendCallback(0x007b, ResidentTrayMenu.IconId, 0, 0);
        fixture.Messages.Callback!(Fixture.Hwnd, fixture.Native.TaskbarCreated, 0, 0);
        fixture.Dispatcher.Drain();
        Assert.Empty(fixture.Executed);

        fixture.SendCallback(0x007b, ResidentTrayMenu.IconId, 0, 0);
        fixture.Closing = true;
        fixture.Dispatcher.Drain();
        Assert.Empty(fixture.Executed);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void AddOrVersionFailureLeavesTrayUnavailableAndReports(bool addSucceeds, bool versionSucceeds)
    {
        var fixture = new Fixture();
        fixture.Native.AddSucceeds = addSucceeds;
        fixture.Native.VersionSucceeds = versionSucceeds;
        using var tray = fixture.Create();

        Assert.False(tray.Install());
        Assert.False(tray.Available);
        fixture.Dispatcher.Drain();
        Assert.NotEmpty(fixture.Attention);
    }

    [Fact]
    public void DisposeDeletesShellIconBeforeCallbackAndImageRelease()
    {
        var events = new List<string>();
        var fixture = new Fixture(events);
        var tray = fixture.Create();
        Assert.True(tray.Install());

        tray.Dispose();

        Assert.Equal(new[] { "delete", "remove-subclass", "destroy-icon" }, events);
        Assert.False(tray.Available);
    }

    [Fact]
    public void HostDestructionMakesTrayTerminalAndPreventsExplorerReadd()
    {
        var fixture = new Fixture();
        using var tray = fixture.Create();
        Assert.True(tray.Install());
        var addCount = fixture.Native.Adds.Count;

        fixture.Messages.Callback!(Fixture.Hwnd, 0x0082, 0, 0);
        fixture.Messages.Callback!(Fixture.Hwnd, fixture.Native.TaskbarCreated, 0, 0);

        Assert.False(tray.Available);
        Assert.Equal(addCount, fixture.Native.Adds.Count);
    }

    [Fact]
    public void FailedCleanupRemainsRootedUntilNativeDestructionRetriesOwnedHandles()
    {
        var fixture = new Fixture();
        var tray = fixture.Create();
        Assert.True(tray.Install());
        fixture.Native.DeleteSucceeds = false;
        fixture.Native.DestroySucceeds = false;
        fixture.Messages.RemoveSucceeds = false;

        Assert.Throws<IOException>(tray.Dispose);
        Assert.Equal(0, fixture.Messages.RemoveCalls);
        Assert.Equal(1, fixture.Native.DeleteCalls);
        Assert.Equal(1, fixture.Native.DestroyCalls);

        fixture.Native.DeleteSucceeds = true;
        fixture.Native.DestroySucceeds = true;
        fixture.Messages.Callback!(Fixture.Hwnd, 0x0082, 0, 0);

        Assert.Equal(2, fixture.Native.DeleteCalls);
        Assert.Equal(2, fixture.Native.DestroyCalls);
        Assert.False(tray.Available);
    }

    [Fact]
    public void DeleteFailureSkipsEvenSuccessfulSubclassRemovalUntilNcDestroyThenRetryIsInert()
    {
        var fixture = new Fixture();
        var tray = fixture.Create();
        Assert.True(tray.Install());
        fixture.Native.DeleteSucceeds = false;

        Assert.Throws<IOException>(tray.Dispose);
        Assert.Equal(0, fixture.Messages.RemoveCalls);
        Assert.Equal(1, fixture.Native.DeleteCalls);
        Assert.Equal(1, fixture.Native.DestroyCalls);

        fixture.Native.DeleteSucceeds = true;
        fixture.Messages.Callback!(Fixture.Hwnd, 0x0082, 0, 0);
        var deleteCalls = fixture.Native.DeleteCalls;
        var destroyCalls = fixture.Native.DestroyCalls;
        var removeCalls = fixture.Messages.RemoveCalls;

        tray.Dispose();

        Assert.Equal(deleteCalls, fixture.Native.DeleteCalls);
        Assert.Equal(destroyCalls, fixture.Native.DestroyCalls);
        Assert.Equal(removeCalls, fixture.Messages.RemoveCalls);
        Assert.False(tray.Available);
    }

    [Fact]
    public void ThrowingIconLoadReportsUnavailableAndKeepsInstalledOwnerUntilDispose()
    {
        var fixture = new Fixture();
        fixture.Native.ThrowOnLoad = true;
        var tray = fixture.Create();

        Assert.False(tray.Install());
        Assert.False(tray.Available);
        Assert.Equal(0, fixture.Messages.RemoveCalls);
        fixture.Dispatcher.Drain();
        Assert.NotEmpty(fixture.Attention);

        tray.Dispose();

        Assert.Equal(1, fixture.Messages.RemoveCalls);
        Assert.Equal(0, fixture.Native.DestroyCalls);
    }

    private sealed class Fixture
    {
        internal const nint Hwnd = 0x3579;
        internal readonly FakeTrayNative Native;
        internal readonly FakeMessages Messages;
        internal readonly QueuedDispatcher Dispatcher = new();
        internal readonly List<TrayCommand> Executed = [];
        internal readonly List<string> Attention = [];
        internal TrayMenuState State = new(TrayCommand.StartRecording, true);
        internal bool Closing;

        internal Fixture(List<string>? events = null)
        {
            var order = events ?? [];
            Native = new(order, () => Executed.Count != 0);
            Messages = new(order);
        }

        internal ResidentTrayMenu Create() => new(Hwnd, "synthetic.ico", Dispatcher,
            () => State, Executed.Add, Attention.Add, () => Closing, Native, Messages);

        internal void SendCallback(uint notification, uint iconId, short x, short y)
        {
            var point = (nint)(uint)((ushort)x | ((uint)(ushort)y << 16));
            var packed = (nint)(uint)(notification | (iconId << 16));
            Messages.Callback!(Hwnd, ResidentTrayMenu.CallbackMessage, point, packed);
        }
    }

    private sealed class FakeTrayNative(List<string> events, Func<bool> commandRan) : ITrayNative
    {
        internal readonly nint Icon = 0x2468;
        internal readonly uint TaskbarCreated = 0xC123;
        internal bool AddSucceeds = true, VersionSucceeds = true, DeleteSucceeds = true, DestroySucceeds = true;
        internal bool ThrowOnLoad;
        internal int DeleteCalls, DestroyCalls;
        internal TrayCommand Selection = TrayCommand.None;
        internal Action? DuringMenu;
        internal bool CommandRanInsidePopup;
        internal readonly List<(nint Hwnd, uint Id, uint Callback, nint Icon)> Adds = [];
        internal readonly List<(nint Hwnd, uint Id)> Versions = [];
        internal readonly List<(int X, int Y)> Points = [];

        public uint RegisterTaskbarCreatedMessage() => TaskbarCreated;
        public nint LoadIcon(string path) => ThrowOnLoad ? throw new InvalidOperationException("load failed") : Icon;
        public bool DestroyIcon(nint icon) { DestroyCalls++; events.Add("destroy-icon"); return DestroySucceeds; }
        public bool AddIcon(nint hwnd, uint iconId, uint callbackMessage, nint icon)
        { Adds.Add((hwnd, iconId, callbackMessage, icon)); return AddSucceeds; }
        public bool SetIconVersion4(nint hwnd, uint iconId)
        { Versions.Add((hwnd, iconId)); return VersionSucceeds; }
        public bool DeleteIcon(nint hwnd, uint iconId)
        { DeleteCalls++; events.Add("delete"); return DeleteSucceeds; }
        public void ReturnFocus(nint hwnd, uint iconId) { }
        public TrayCommand ShowMenu(nint hwnd, uint iconId, IReadOnlyList<TrayMenuItem> items, int x, int y)
        {
            Points.Add((x, y));
            DuringMenu?.Invoke();
            CommandRanInsidePopup |= commandRan();
            return Selection;
        }
    }

    private sealed class FakeMessages(List<string> events) : IHotkeyNative
    {
        internal HotkeySubclassCallback? Callback;
        internal bool RemoveSucceeds = true;
        internal int RemoveCalls;
        public bool InstallSubclass(nint hwnd, HotkeySubclassCallback callback, nuint subclassId)
        { Callback = callback; return true; }
        public bool RemoveSubclass(nint hwnd, HotkeySubclassCallback callback, nuint subclassId)
        { RemoveCalls++; events.Add("remove-subclass"); return RemoveSucceeds; }
        public bool RegisterHotKey(nint hwnd, int id, uint modifiers, int virtualKey) => throw new NotSupportedException();
        public bool UnregisterHotKey(nint hwnd, int id) => throw new NotSupportedException();
        public nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam) => 91;
        public uint GetMessageTime() => 0;
        public uint GetTickCount() => 0;
        public short GetAsyncKeyState(int virtualKey) => 0;
    }

    private sealed class QueuedDispatcher : IHotkeyDispatcher
    {
        private readonly Queue<Action> _work = new();
        internal int Pending => _work.Count;
        public bool TryEnqueue(Action action) { _work.Enqueue(action); return true; }
        internal void Drain() { while (_work.TryDequeue(out var action)) action(); }
    }
}
